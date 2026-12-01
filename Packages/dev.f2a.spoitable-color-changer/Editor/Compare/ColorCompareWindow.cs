using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace faketuna.spoitable_color_changer.editor
{
    /// <summary>
    /// 色の比較(本体のエディタと連動する別ウィンドウ)。編集中のレイヤーの色を、色相・彩度・明度のどれか 1 つだけ
    /// 少しずつずらした候補を、アバターに当てた状態で「ライト(行)× 候補(列)」に並べる。
    /// 候補は「本体の色からのずれ」で持つので、本体で色を変えると中心の候補もそのまま追従する。
    /// 「適用」を押したときだけ、本体のプリセット(グラデーションのストップ)に書き込む。
    /// 描くのはプレビュー用のシーン(CompareStage)で、ユーザーのシーンには何も足さない。
    /// </summary>
    internal sealed partial class ColorCompareWindow : EditorWindow
    {
        /// <summary>レイヤーごとの採用の状態(本体からのずれと、1 つ前に戻るための履歴)。</summary>
        [Serializable]
        private sealed class LayerState
        {
            public string layer = "";
            public Vector3 offset;
            public List<Vector3> history = new List<Vector3>();
        }

        /// <summary>見た目の判断がぶれないよう、背景は無彩色の中間の灰色にする。</summary>
        private static readonly Color Background = new Color(0.38f, 0.38f, 0.38f, 1f);

        private const double PollInterval = 0.1;
        private const double MessageSeconds = 5.0;

        [SerializeField] private SpoitableColorChanger target;
        [SerializeField] private string layerName = "";
        [SerializeField] private bool locked = true;
        [SerializeField] private CompareAxis axis = CompareAxis.Hue;
        [SerializeField] private int count = 5;
        [SerializeField] private float[] steps = (float[])CompareVariation.DefaultStep.Clone();
        [SerializeField] private CompareComposition composition = CompareComposition.Target;
        [SerializeField] private bool gray;
        [SerializeField] private bool blind;
        [SerializeField] private List<LayerState> layerStates = new List<LayerState>();
        [SerializeField] private CompareOrbit orbit = CompareOrbit.Front;
        [SerializeField] private bool framed;
        [SerializeField] private int[] blindOrder;
        [SerializeField] private int blindChosen = -1; // 目隠しで選んだ列(選ぶ前は -1)

        private CompareStage _stage;
        private Snapshot _snapshot; // 最後に見た設定
        private Snapshot _planned;  // 塗り替える場所を決めたときの設定
        private List<CompareLight> _lights;
        private Vector3[] _offsets = Array.Empty<Vector3>();
        private bool _texturesDirty = true;
        private bool _cellsDirty = true;
        private bool _preparingShown;
        private double _nextPoll;
        private string _error;
        private string _loggedError;
        private string _message;
        private double _messageTime;
        private string _notice; // 候補を作ったときに気づいた注意(ステータスバーに出す)
        private GUIStyle _lockStyle;

        // 最後に見た本体のエディタの対象とレイヤー。本体で「変わったとき」だけ合わせる
        // (インスペクタから明示的に開いた対象を、本体の対象で上書きしないため)
        private SpoitableColorChanger _seenEditorTarget;
        private string _seenEditorLayer;

        [MenuItem("Tools/faketuna/Spoitable Color Changer (色の比較)")]
        private static void OpenFromMenu()
        {
            var editor = MaskEditorWindow.Active;
            var component = editor != null ? editor.Target : null;
            if (component == null && Selection.activeGameObject != null)
            {
                component = Selection.activeGameObject.GetComponent<SpoitableColorChanger>();
            }

            Open(component, editor != null && editor.Target == component ? editor.LayerName : null);
        }

        /// <summary>比較ウィンドウを開く(本体のウィンドウのタブにはせず、別のウィンドウにする)。</summary>
        public static void Open(SpoitableColorChanger component, string layer)
        {
            var window = HasOpenInstances<ColorCompareWindow>()
                ? GetWindow<ColorCompareWindow>()
                : CreateWindow<ColorCompareWindow>("色の比較");
            window.minSize = new Vector2(560f, 380f);
            window.MarkEditorSeen();
            if (component != null) window.SetTarget(component);
            if (!string.IsNullOrEmpty(layer) && component == window.target && layer != window.layerName)
            {
                window.layerName = layer;
                window.OnLayerChanged();
            }

            window.Show();
            window.Focus();
        }

        private void OnEnable()
        {
            titleContent = new GUIContent("色の比較");
            _lights = CompareLights.Load();
            if (steps == null || steps.Length != CompareVariation.DefaultStep.Length)
            {
                steps = (float[])CompareVariation.DefaultStep.Clone();
            }

            MarkEditorSeen();
            EditorApplication.playModeStateChanged += OnPlayModeChanged;
            AssemblyReloadEvents.beforeAssemblyReload += ReleaseAll;
        }

        /// <summary>本体のエディタの今の対象とレイヤーを「見た」ことにする(これより後の変化だけに合わせる)。</summary>
        private void MarkEditorSeen()
        {
            var editor = MaskEditorWindow.Active;
            _seenEditorTarget = editor != null ? editor.Target : null;
            _seenEditorLayer = editor != null ? editor.LayerName : null;
        }

        private void OnDisable()
        {
            EditorApplication.playModeStateChanged -= OnPlayModeChanged;
            AssemblyReloadEvents.beforeAssemblyReload -= ReleaseAll;
            ReleaseAll();
        }

        private void OnPlayModeChanged(PlayModeStateChange change)
        {
            // プレイモードの前後でシーンの中身が入れ替わるので、作ったものはいったんすべて捨てる
            ReleaseAll();
            Repaint();
        }

        /// <summary>プレビュー用のシーン・メッシュ・マテリアル・テクスチャ・RenderTexture をすべて破棄する。</summary>
        private void ReleaseAll()
        {
            ReleaseStage();
            ReleaseCells();
        }

        private void ReleaseStage()
        {
            _stage?.Dispose();
            _stage = null;
            _snapshot = null;
            _planned = null;
            _texturesDirty = true;
            _cellsDirty = true;
            _preparingShown = false;
        }

        private void SetTarget(SpoitableColorChanger component)
        {
            if (component == target) return;
            target = component;
            layerName = "";
            layerStates.Clear();
            framed = false;
            ReleaseStage();
            NewBlindRound();
        }

        private void OnLayerChanged()
        {
            _texturesDirty = true;
            NewBlindRound();
        }

        private void SetMessage(string message)
        {
            _message = message;
            _messageTime = EditorApplication.timeSinceStartup;
        }

        /// <summary>ウィンドウのタブの鍵(インスペクタと同じ形)。固定中は、本体で別の対象を開いてもこのウィンドウの対象を変えない。</summary>
        private void ShowButton(Rect rect)
        {
            _lockStyle ??= new GUIStyle("IN LockButton");
            EditorGUI.BeginChangeCheck();
            var value = GUI.Toggle(rect, locked, new GUIContent("", "対象のアバターを固定する"), _lockStyle);
            if (!EditorGUI.EndChangeCheck()) return;
            locked = value;
            if (!locked)
            {
                // 解除したら、本体のエディタで今開いている対象にすぐ合わせる
                _seenEditorTarget = null;
                _seenEditorLayer = null;
                Follow();
            }

            Repaint();
        }

        // ------------------------------------------------------------------ 本体との連動

        private void Update()
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode) return;
            var now = EditorApplication.timeSinceStartup;
            if (now < _nextPoll) return;
            _nextPoll = now + PollInterval;

            var changed = Follow();
            if (_stage != null)
            {
                if (_stage.Root == null || target == null)
                {
                    ReleaseStage();
                    changed = true;
                }
                else
                {
                    // 本体の色・マスク・塗りマスクの変更を拾う(0.1 秒ごとに比べる)
                    var snapshot = Snapshot.Capture(_stage.Root);
                    if (!snapshot.Equals(_snapshot))
                    {
                        _snapshot = snapshot;
                        _texturesDirty = true;
                        changed = true;
                    }
                }
            }

            if (_message != null && now - _messageTime > MessageSeconds)
            {
                _message = null;
                changed = true;
            }

            if (changed) Repaint();
        }

        /// <summary>
        /// 本体のエディタで対象(固定していないとき)か、編集中のレイヤーが変わったら合わせる。変わったら true。
        /// 本体の状態そのものではなく「変化」に合わせるので、インスペクタから別の対象を開いても上書きしない。
        /// </summary>
        private bool Follow()
        {
            var editor = MaskEditorWindow.Active;
            if (editor == null) return false;
            var editing = editor.Target;
            var layer = editor.LayerName;
            var changed = false;
            if (editing != _seenEditorTarget)
            {
                _seenEditorTarget = editing;
                _seenEditorLayer = null; // 対象が変わったら、レイヤーも合わせ直す
                if (!locked && editing != null && editing != target)
                {
                    SetTarget(editing);
                    changed = true;
                }
            }

            if (editing != null && editing == target && layer != _seenEditorLayer)
            {
                _seenEditorLayer = layer;
                if (!string.IsNullOrEmpty(layer) && layer != layerName)
                {
                    SwitchLayer(layer);
                    changed = true;
                }
            }

            return changed;
        }

        private void SwitchLayer(string layer)
        {
            // 名前を変えただけなら(前の名前がプリセットからなくなり、新しい名前の状態がまだない)、採用した差と履歴を引き継ぐ
            var previous = layerStates.Find(s => s.layer == layerName);
            if (previous != null && !layerStates.Exists(s => s.layer == layer) && !PresetHasLayer(layerName))
            {
                previous.layer = layer;
            }

            layerName = layer;
            OnLayerChanged();
        }

        private bool PresetHasLayer(string name)
        {
            var preset = target != null ? target.preset : null;
            return preset != null && preset.layers.Exists(l => l != null && l.name == name);
        }

        private LayerState State()
        {
            var state = layerStates.Find(s => s.layer == layerName);
            if (state != null) return state;
            state = new LayerState { layer = layerName };
            layerStates.Add(state);
            return state;
        }

        private float Step
        {
            get
            {
                var i = (int)axis;
                return Mathf.Clamp(steps[i], CompareVariation.MinStep[i], CompareVariation.MaxStep[i]);
            }
        }

        /// <summary>
        /// プレビュー用のシーンと候補を用意する。失敗したら false(理由は _error)。
        /// 対象が変わったら作り直し、塗り替える場所の設定が変わったら決め直し、色が変わったら候補を描き直す。
        /// </summary>
        private bool Prepare()
        {
            try
            {
                if (_stage == null)
                {
                    _stage = new CompareStage(target);
                    if (!framed)
                    {
                        framed = true;
                        orbit = CompareOrbit.Front;
                        _snapshot = Snapshot.Capture(_stage.Root);
                        _stage.Plan(_snapshot.Components, _snapshot.Configs);
                        _planned = _snapshot;
                        Frame();
                    }
                }

                _snapshot ??= Snapshot.Capture(_stage.Root);
                if (!_snapshot.SameTargets(_planned))
                {
                    _stage.Plan(_snapshot.Components, _snapshot.Configs);
                    _planned = _snapshot;
                    _texturesDirty = true;
                }

                if (_texturesDirty)
                {
                    BuildCandidates();
                    _texturesDirty = false;
                    _cellsDirty = true;
                }

                _error = null;
                return true;
            }
            catch (CompareException e)
            {
                _error = e.Message;
                return false;
            }
            catch (Exception e)
            {
                _error = "プレビューを用意できませんでした: " + e.Message;
                if (_loggedError != e.Message) Debug.LogException(e);
                _loggedError = e.Message;
                return false;
            }
        }

        /// <summary>使う人に見せる理由付きの失敗(ログには出さない)。</summary>
        private sealed class CompareException : Exception
        {
            public CompareException(string message) : base(message)
            {
            }
        }

        private void BuildCandidates()
        {
            var snapshot = _snapshot;
            var index = Array.IndexOf(snapshot.Components, target);
            if (index < 0) throw new CompareException("対象のコンポーネントがアバターの中に見つかりません。");
            var preset = snapshot.Presets[index];
            if (preset == null) throw new CompareException("対象のコンポーネントにプリセットが指定されていません。");
            if (preset.Layers.Length == 0) throw new CompareException("プリセットにレイヤーがありません。");
            if (preset.IndexOfLayer(layerName) < 0)
            {
                layerName = preset.Layers[0].Name;
                NewBlindRound();
            }

            if (!_stage.HasEditedTargets)
            {
                throw new CompareException("対象のコンポーネントが塗り替えるメッシュが、表示中の Renderer に見つかりません。");
            }

            // 候補に差が出ない設定は、同じ絵を並べる(目隠しの記録も狂う)ので、比べずに理由を出す
            var layer = preset.Layers[preset.IndexOfLayer(layerName)];
            if (!layer.Visible || layer.Opacity <= 0f)
            {
                throw new CompareException($"レイヤー「{layerName}」が非表示か不透明度が 0 なので、色をずらしても候補に差が出ません。");
            }

            var config = snapshot.Configs[index];
            _notice = null;
            var path = config.FindMask(layerName)?.Path;
            if (path != null && path.IsActive)
            {
                var lines = path.ActiveLines.ToList();
                var own = lines.Count(i => i < path.OwnStops.Length && path.OwnStops[i] != null);
                if (own == lines.Count)
                {
                    throw new CompareException("このレイヤーの色の経路は、どの線も「この経路だけの色」を使っているので、" +
                                               "バーの色をずらしても候補に差が出ません。");
                }

                if (own > 0) _notice = "「この経路だけの色」の線は候補で変わりません";
            }

            var state = State();
            _offsets = CompareVariation.Candidates(state.offset, axis, count, Step);
            var shifted = _offsets
                .Select(o => preset.WithLayerStops(layerName, s => CompareVariation.Shift(s, o)))
                .ToArray();

            // 同じプリセットを使うほかのコンポーネント(髪を 2 つのマテリアルに分けたときなど)は、「適用」で一緒に色が
            // 変わるので、候補でも同じようにずらす。ほかのコンポーネントは今の設定のまま
            var candidates = new Dictionary<SpoitableColorChanger, RecolorSettings>[_offsets.Length];
            for (var j = 0; j < candidates.Length; j++)
            {
                var map = new Dictionary<SpoitableColorChanger, RecolorSettings>();
                for (var i = 0; i < snapshot.Components.Length; i++)
                {
                    var component = snapshot.Components[i];
                    if (component == null) continue;
                    var shares = snapshot.Configs[i]?.Preset != null && snapshot.Configs[i].Preset == config.Preset;
                    map[component] = shares ? RecolorSettings.Create(shifted[j], snapshot.Configs[i]) : snapshot.Settings[i];
                }

                candidates[j] = map;
            }

            _stage.SetCandidates(candidates);
            EnsureBlindOrder();
        }

        private void Frame()
        {
            if (_stage == null) return;
            var (center, radius) = _stage.FrameOf(composition);
            orbit.Frame(center, radius);
            _cellsDirty = true;
        }

        // ------------------------------------------------------------------ 採用・適用

        private int CenterIndex => count / 2;

        /// <summary>candidate 番目の候補を新しい中心にする(履歴に今の中心を積む)。</summary>
        private void Adopt(int candidate)
        {
            if (candidate < 0 || candidate >= _offsets.Length) return;
            if (candidate == CenterIndex)
            {
                SetMessage("今の中心です");
                return;
            }

            var state = State();
            state.history.Add(state.offset);
            state.offset = _offsets[candidate];
            _texturesDirty = true;
            SetMessage("採用しました: " + (CompareVariation.Label(axis, CompareVariation.Component(_offsets[candidate] - _offsets[CenterIndex], axis)) ?? ""));
        }

        private void Back()
        {
            var state = State();
            if (state.history.Count == 0) return;
            state.offset = state.history[state.history.Count - 1];
            state.history.RemoveAt(state.history.Count - 1);
            _texturesDirty = true;
            NewBlindRound();
        }

        /// <summary>今の中心の色を、本体のプリセット(編集中のレイヤーのストップ)に書き込む。Undo で戻せる。</summary>
        private void Apply()
        {
            var preset = target != null ? target.preset : null;
            if (preset == null) return;
            var layer = preset.layers.Find(l => l != null && l.name == layerName);
            if (layer == null || layer.stops == null)
            {
                SetMessage($"レイヤー「{layerName}」が見つかりません");
                return;
            }

            var state = State();
            Undo.RecordObject(preset, "色の比較の候補を適用");
            var colors = CompareVariation.ShiftColors(layer.stops.Select(s => s.color).ToList(), state.offset);
            for (var i = 0; i < layer.stops.Count; i++)
            {
                layer.stops[i] = new ColorStop(layer.stops[i].position, colors[i]);
            }

            EditorUtility.SetDirty(preset);
            var applied = CompareVariation.Label(state.offset);
            state.offset = Vector3.zero;
            state.history.Clear();
            // 書き換えたプリセットをすぐ読み直す(0.1 秒ごとの見張りを待つと、その間だけ古い色で描き直してしまう)
            _snapshot = null;
            _texturesDirty = true;
            NewBlindRound();
            SetMessage($"本体のグラデーションに反映しました({applied})。Ctrl+Z で戻せます");
        }

        // ------------------------------------------------------------------ 画面

        private void OnGUI()
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode)
            {
                DrawEmpty("プレイモード中は止めています", "エディットモードに戻ると、もう一度描きます。");
                return;
            }

            _lights ??= CompareLights.Load();
            var e = Event.current;
            if (e.type == EventType.KeyDown && e.keyCode == KeyCode.F && !EditorGUIUtility.editingTextField &&
                !e.control && !e.alt && !e.command)
            {
                Frame();
                Repaint();
                e.Use();
            }

            DrawTargetBar();
            DrawVariationBar();

            if (target == null)
            {
                DrawEmpty("対象がありません",
                    "Spoitable Color Changer のエディタの「比較」ボタンか、インスペクタの「色の比較」から開いてください。");
                return;
            }

            if (!Prepare())
            {
                DrawEmpty("比較できません", _error);
                return;
            }

            var grid = GUILayoutUtility.GetRect(100f, 100f, GUILayout.ExpandWidth(true), GUILayout.ExpandHeight(true));
            DrawGrid(grid);
            if (blind) DrawBlindBar();
            DrawStatusBar();
        }

        private void DrawEmpty(string title, string body)
        {
            GUILayout.FlexibleSpace();
            GUILayout.Label(title, SccGui.EmptyTitle);
            if (!string.IsNullOrEmpty(body)) GUILayout.Label(body, SccGui.EmptyBody);
            GUILayout.FlexibleSpace();
        }

        private static readonly string[] CompositionLabels = { "全身", "頭まわり", "編集中の対象" };

        private static readonly string[] CompositionTooltips =
        {
            "アバター全体(非表示のもの・EditorOnly・極端に離れたものは除く)",
            "ヘッドボーンと目の高さを基準にした範囲",
            "今色を変えているマテリアルを使うメッシュだけ(髪なら髪、服なら服)",
        };

        private void DrawTargetBar()
        {
            using (new EditorGUILayout.HorizontalScope(EditorStyles.toolbar))
            {
                var avatar = target != null ? TargetResolver.AvatarRootOf(target) : null;
                var name = target == null ? "対象なし" : $"{(avatar != null ? avatar.name : "-")} / {target.name}";
                GUILayout.Label(new GUIContent(name, locked
                        ? "固定中(タブの鍵で解除すると、本体のエディタで開いている対象に合わせる)"
                        : "本体のエディタで開いている対象に合わせる(タブの鍵で固定できる)"),
                    SccGui.ToolbarBoldLabel, GUILayout.ExpandWidth(false));
                if (!string.IsNullOrEmpty(layerName))
                {
                    GUILayout.Label(new GUIContent("・ " + layerName, "比べているレイヤー(本体のエディタで選んでいるレイヤーに合わせる)"),
                        SccGui.ToolbarLabel, GUILayout.ExpandWidth(false));
                }

                if (locked) GUILayout.Label("(固定中)", SccGui.ToolbarLabel, GUILayout.ExpandWidth(false));

                GUILayout.FlexibleSpace();
                GUILayout.Label("構図", SccGui.ToolbarLabel, GUILayout.ExpandWidth(false));
                for (var i = 0; i < CompositionLabels.Length; i++)
                {
                    var on = (int)composition == i;
                    if (GUILayout.Toggle(on, new GUIContent(CompositionLabels[i], CompositionTooltips[i] + "\nF キーでこの構図に戻す"),
                            EditorStyles.toolbarButton) && !on)
                    {
                        composition = (CompareComposition)i;
                        Frame();
                    }
                }

                SccGui.VerticalSeparator();
                using (new EditorGUI.DisabledScope(target == null))
                {
                    if (GUILayout.Button(new GUIContent("姿勢を取り直す", "アバターの今の姿勢・シェイプキー・マテリアルを写し直す"),
                            EditorStyles.toolbarButton))
                    {
                        ReleaseStage();
                        GUIUtility.ExitGUI();
                    }
                }
            }
        }

        private static readonly int[] CountOptions = { 3, 5 };

        private void DrawVariationBar()
        {
            using (new EditorGUILayout.HorizontalScope(EditorStyles.toolbar))
            {
                GUILayout.Label("変える要素", SccGui.ToolbarLabel, GUILayout.ExpandWidth(false));
                for (var i = 0; i < CompareVariation.AxisLabels.Length; i++)
                {
                    var on = (int)axis == i;
                    if (GUILayout.Toggle(on, CompareVariation.AxisLabels[i], EditorStyles.toolbarButton) && !on)
                    {
                        axis = (CompareAxis)i;
                        _texturesDirty = true;
                        NewBlindRound();
                    }
                }

                SccGui.VerticalSeparator();
                GUILayout.Label("候補", SccGui.ToolbarLabel, GUILayout.ExpandWidth(false));
                foreach (var option in CountOptions)
                {
                    var on = count == option;
                    if (GUILayout.Toggle(on, option.ToString(), EditorStyles.toolbarButton, GUILayout.Width(24f)) && !on)
                    {
                        count = option;
                        _texturesDirty = true;
                        NewBlindRound();
                    }
                }

                SccGui.VerticalSeparator();
                var a = (int)axis;
                GUILayout.Label(new GUIContent("間隔", "候補どうしの差(OKLCH の値。色相は度)"), SccGui.ToolbarLabel,
                    GUILayout.ExpandWidth(false));
                EditorGUI.BeginChangeCheck();
                var rect = GUILayoutUtility.GetRect(60f, 120f, 18f, 18f, GUILayout.MinWidth(60f), GUILayout.MaxWidth(140f));
                var value = GUI.HorizontalSlider(new Rect(rect.x, rect.y + 1f, rect.width, rect.height), Step,
                    CompareVariation.MinStep[a], CompareVariation.MaxStep[a]);
                if (EditorGUI.EndChangeCheck())
                {
                    steps[a] = axis == CompareAxis.Hue ? Mathf.Round(value) : Mathf.Round(value * 1000f) / 1000f;
                    _texturesDirty = true;
                }

                var stepLabel = axis == CompareAxis.Hue ? $"{Step:0}°" : Step.ToString("0.000");
                GUILayout.Label(stepLabel, SccGui.ToolbarLabel, GUILayout.Width(40f));

                GUILayout.FlexibleSpace();
                var lightsContent = new GUIContent($"ライト: {CompareLights.Enabled(_lights).Count} ▾",
                    "行に並べるライトを選ぶ・編集する");
                var lightsRect = GUILayoutUtility.GetRect(lightsContent, EditorStyles.toolbarButton, GUILayout.Width(74f));
                if (GUI.Button(lightsRect, lightsContent, EditorStyles.toolbarButton))
                {
                    PopupWindow.Show(lightsRect, new CompareLightsPopup(_lights, () =>
                    {
                        if (this == null) return;
                        _cellsDirty = true;
                        Repaint();
                    }));
                }

                EditorGUI.BeginChangeCheck();
                gray = GUILayout.Toggle(gray, new GUIContent("白黒", "人の目が感じる明るさ(OKLab の L)で白黒にする。明暗のバランスだけを見るとき用"),
                    EditorStyles.toolbarButton);
                if (EditorGUI.EndChangeCheck()) _cellsDirty = true;

                EditorGUI.BeginChangeCheck();
                blind = GUILayout.Toggle(blind, new GUIContent("目隠し", "候補の順番をばらばらにして、差の表示を隠す。選ぶと答え合わせをする"),
                    EditorStyles.toolbarButton);
                if (EditorGUI.EndChangeCheck())
                {
                    NewBlindRound();
                    _cellsDirty = true;
                }
            }
        }

        private static GUIStyle s_noticeLabel;

        private static GUIStyle NoticeLabel => s_noticeLabel ??= new GUIStyle(SccGui.ToolbarLabel)
        {
            normal = { textColor = SccGui.WarningColor },
        };

        private void DrawStatusBar()
        {
            using (new EditorGUILayout.HorizontalScope(SccGui.StatusBar))
            {
                var state = State();
                var label = CompareVariation.Label(state.offset);
                GUILayout.Label(new GUIContent("本体との差: " + (label ?? "なし"), "採用した候補と、本体の今の色との差。「適用」で本体に書き込む"),
                    label != null ? SccGui.ToolbarBoldLabel : SccGui.ToolbarLabel, GUILayout.ExpandWidth(false));
                if (_message != null)
                {
                    SccGui.VerticalSeparator();
                    GUILayout.Label(_message, SccGui.ToolbarLabel, GUILayout.ExpandWidth(false));
                }

                if (_notice != null)
                {
                    SccGui.VerticalSeparator();
                    GUILayout.Label(_notice, NoticeLabel, GUILayout.ExpandWidth(false));
                }

                GUILayout.FlexibleSpace();
                using (new EditorGUI.DisabledScope(state.history.Count == 0))
                {
                    if (GUILayout.Button(new GUIContent("1 つ前に戻る", "採用する前の中心に戻す"), EditorStyles.toolbarButton))
                    {
                        Back();
                    }
                }

                using (new EditorGUI.DisabledScope(label == null))
                {
                    if (GUILayout.Button(new GUIContent("適用", "今の中心の色を、本体のグラデーション(全ストップ)に書き込む"),
                            EditorStyles.toolbarButton, GUILayout.Width(48f)))
                    {
                        Apply();
                        GUIUtility.ExitGUI();
                    }
                }
            }
        }

        // ------------------------------------------------------------------ 設定のスナップショット

        /// <summary>アバターの中のすべての Spoitable Color Changer の設定。本体の変更を 0.1 秒ごとに比べて拾うのに使う。</summary>
        private sealed class Snapshot : IEquatable<Snapshot>
        {
            public readonly SpoitableColorChanger[] Components;
            public readonly ComponentConfig[] Configs;
            public readonly PresetConfig[] Presets;
            public readonly RecolorSettings[] Settings; // 塗りマスクの書き換えも拾う(作業用テクスチャの版を持つ)

            private Snapshot(SpoitableColorChanger[] components)
            {
                Components = components;
                Configs = components.Select(c => ComponentConfig.Capture(c)).ToArray();
                Presets = components.Select(c => PresetConfig.Capture(c.preset)).ToArray();
                Settings = new RecolorSettings[components.Length];
                for (var i = 0; i < components.Length; i++) Settings[i] = RecolorSettings.Create(Presets[i], Configs[i]);
            }

            public static Snapshot Capture(Transform root)
            {
                return new Snapshot(root.GetComponentsInChildren<SpoitableColorChanger>(true));
            }

            /// <summary>どこを塗り替えるか(コンポーネントの並びと設定)が同じ。</summary>
            public bool SameTargets(Snapshot other)
            {
                return other != null && Components.SequenceEqual(other.Components) && Configs.SequenceEqual(other.Configs);
            }

            public bool Equals(Snapshot other)
            {
                return SameTargets(other) && Presets.SequenceEqual(other.Presets) && Settings.SequenceEqual(other.Settings);
            }

            public override bool Equals(object obj)
            {
                return obj is Snapshot other && Equals(other);
            }

            public override int GetHashCode()
            {
                return Components.Length;
            }
        }
    }
}
