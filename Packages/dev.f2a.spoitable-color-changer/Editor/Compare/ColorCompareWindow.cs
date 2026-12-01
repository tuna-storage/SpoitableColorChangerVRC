using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace faketuna.spoitable_color_changer.editor
{
    /// <summary>
    /// 色の比較。編集中のレイヤーの色を、色相・彩度・明度のどれか 1 つだけ少しずつずらした候補を
    /// 「ライト(行)× 候補(列)」に並べる。クリックで採用(新しい中心にする)し、「適用」で本体に書き込む。
    /// 目隠しモードでは並びをばらばらにして差を隠し、選んだあとに答え合わせをする。
    /// </summary>
    internal sealed class ColorCompareWindow : CompareWindowBase
    {
        /// <summary>レイヤーごとの採用の状態(本体からのずれと、1 つ前に戻るための履歴)。</summary>
        [Serializable]
        private sealed class LayerState
        {
            public string layer = "";
            public Vector3 offset;
            public List<Vector3> history = new List<Vector3>();
        }

        [SerializeField] private CompareAxis axis = CompareAxis.Hue;
        [SerializeField] private int count = 5;
        [SerializeField] private float[] steps = (float[])CompareVariation.DefaultStep.Clone();
        [SerializeField] private bool blind;
        [SerializeField] private List<LayerState> layerStates = new List<LayerState>();
        [SerializeField] private int[] blindOrder;
        [SerializeField] private int blindChosen = -1; // 目隠しで選んだ列(選ぶ前は -1)

        protected override string Title => "色の比較";

        protected override string NoTargetHint =>
            "Spoitable Color Changer のエディタの「比較」ボタンか、インスペクタの「色の比較」から開いてください。";

        [MenuItem("Tools/faketuna/Spoitable Color Changer (色の比較)")]
        private static void OpenFromMenu()
        {
            var (component, layer) = MenuTarget();
            Open(component, layer);
        }

        /// <summary>比較ウィンドウを開く(本体のウィンドウのタブにはせず、別のウィンドウにする)。</summary>
        public static void Open(SpoitableColorChanger component, string layer)
        {
            OpenWindow<ColorCompareWindow>(component, layer, "色の比較");
        }

        protected override void OnEnable()
        {
            base.OnEnable();
            if (steps == null || steps.Length != CompareVariation.DefaultStep.Length)
            {
                steps = (float[])CompareVariation.DefaultStep.Clone();
            }
        }

        protected override void OnTargetChanged()
        {
            layerStates.Clear();
            NewBlindRound();
        }

        protected override void OnLayerChanged(string previous, bool renamed)
        {
            // 名前を変えただけなら、採用した差と履歴を新しい名前に引き継ぐ
            if (renamed && !layerStates.Exists(s => s.layer == layerName))
            {
                var state = layerStates.Find(s => s.layer == previous);
                if (state != null) state.layer = layerName;
            }

            base.OnLayerChanged(previous, renamed);
            NewBlindRound();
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

        private int CenterIndex => count / 2;

        // ------------------------------------------------------------------ 候補

        protected override Vector3[] CandidateOffsets()
        {
            EnsureBlindOrder();
            return CompareVariation.Candidates(State().offset, axis, count, Step);
        }

        protected override int CandidateAt(int column)
        {
            if (blind && blindOrder != null && blindOrder.Length == count && column >= 0 && column < count)
            {
                return blindOrder[column];
            }

            return column;
        }

        protected override string ColumnLabel(int column)
        {
            // 目隠しで選ぶ前は差を隠す
            return blind && blindChosen < 0 ? "?" : DiffLabel(CandidateAt(column));
        }

        protected override bool ColumnMarked(int column)
        {
            // 普段は中心の列を、目隠しの答え合わせでは選んだ列を示す
            return blind ? blindChosen >= 0 && column == blindChosen : CandidateAt(column) == CenterIndex;
        }

        /// <summary>候補の、中心からの差の表示。中心なら「中心」。</summary>
        private string DiffLabel(int candidate)
        {
            if (candidate < 0 || candidate >= Offsets.Count || CenterIndex >= Offsets.Count) return "";
            var diff = CompareVariation.Component(Offsets[candidate] - Offsets[CenterIndex], axis);
            return CompareVariation.Label(axis, diff) ?? "中心";
        }

        protected override void OnCellClicked(int column)
        {
            var candidate = CandidateAt(column);
            if (!blind)
            {
                Adopt(candidate);
                return;
            }

            if (blindChosen < 0)
            {
                // 答え合わせ: 差を見せて、選んだ向きを記録する
                blindChosen = column;
                var diff = candidate < Offsets.Count && CenterIndex < Offsets.Count
                    ? CompareVariation.Component(Offsets[candidate] - Offsets[CenterIndex], axis)
                    : 0f;
                CompareBlindRecord.Add(axis, diff, CompareVariation.Epsilon(axis));
                SetMessage("選んだのは「" + DiffLabel(candidate) + "」でした");
                return;
            }

            // 答え合わせのあとにクリックした候補を採用して、次の組に進む
            Adopt(candidate);
            NewBlindRound();
        }

        // ------------------------------------------------------------------ 採用・適用

        /// <summary>candidate 番目の候補を新しい中心にする(履歴に今の中心を積む)。</summary>
        private void Adopt(int candidate)
        {
            if (candidate < 0 || candidate >= Offsets.Count) return;
            if (candidate == CenterIndex)
            {
                SetMessage("今の中心です");
                return;
            }

            var state = State();
            state.history.Add(state.offset);
            state.offset = Offsets[candidate];
            MarkCandidatesDirty();
            var diff = CompareVariation.Component(Offsets[candidate] - Offsets[CenterIndex], axis);
            SetMessage("採用しました: " + (CompareVariation.Label(axis, diff) ?? ""));
        }

        private void Back()
        {
            var state = State();
            if (state.history.Count == 0) return;
            state.offset = state.history[state.history.Count - 1];
            state.history.RemoveAt(state.history.Count - 1);
            MarkCandidatesDirty();
            NewBlindRound();
        }

        /// <summary>今の中心の色を、本体のプリセット(編集中のレイヤーのストップ)に書き込む。Undo で戻せる。</summary>
        private void Apply()
        {
            var state = State();
            var applied = ApplyOffset(state.offset, "色の比較の候補を適用");
            if (applied == null) return;
            state.offset = Vector3.zero;
            state.history.Clear();
            NewBlindRound();
            SetMessage($"本体のグラデーションに反映しました({applied})。Ctrl+Z で戻せます");
        }

        // ------------------------------------------------------------------ 目隠し

        /// <summary>目隠しの新しい組(候補の並びを入れ替え、差の表示を隠す)。</summary>
        private void NewBlindRound()
        {
            blindChosen = -1;
            blindOrder = null;
            EnsureBlindOrder();
            MarkCellsDirty();
        }

        private void EnsureBlindOrder()
        {
            if (!blind)
            {
                blindOrder = null;
                blindChosen = -1;
                return;
            }

            if (blindOrder != null && blindOrder.Length == count) return;
            blindOrder = Shuffled(count);
            blindChosen = -1;
            MarkCellsDirty();
        }

        // ------------------------------------------------------------------ 画面

        private static readonly int[] CountOptions = { 3, 5 };

        protected override void DrawControls()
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
                        MarkCandidatesDirty();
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
                        MarkCandidatesDirty();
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
                    MarkCandidatesDirty();
                }

                var stepLabel = axis == CompareAxis.Hue ? $"{Step:0}°" : Step.ToString("0.000");
                GUILayout.Label(stepLabel, SccGui.ToolbarLabel, GUILayout.Width(40f));

                GUILayout.FlexibleSpace();
                DrawViewControls();

                EditorGUI.BeginChangeCheck();
                blind = GUILayout.Toggle(blind, new GUIContent("目隠し", "候補の順番をばらばらにして、差の表示を隠す。選ぶと答え合わせをする"),
                    EditorStyles.toolbarButton);
                if (EditorGUI.EndChangeCheck()) NewBlindRound();
            }
        }

        protected override void DrawFooter()
        {
            if (blind) DrawBlindBar();
            using (new EditorGUILayout.HorizontalScope(SccGui.StatusBar))
            {
                var state = State();
                var label = CompareVariation.Label(state.offset);
                GUILayout.Label(new GUIContent("本体との差: " + (label ?? "なし"), "採用した候補と、本体の今の色との差。「適用」で本体に書き込む"),
                    label != null ? SccGui.ToolbarBoldLabel : SccGui.ToolbarLabel, GUILayout.ExpandWidth(false));
                DrawMessages();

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

        private void DrawBlindBar()
        {
            using (new EditorGUILayout.HorizontalScope(SccGui.StatusBar))
            {
                if (blindChosen < 0)
                {
                    GUILayout.Label("目隠し: いちばん好きなものをクリックしてください(差は選んだあとに表示します)", SccGui.ToolbarLabel);
                }
                else
                {
                    GUILayout.Label("答え合わせ中: 採用するものをクリックすると次の組に進みます", SccGui.ToolbarLabel,
                        GUILayout.ExpandWidth(false));
                    if (GUILayout.Button(new GUIContent("採用せずに次へ", "今の中心のまま、並びを入れ替えてもう一度選ぶ"),
                            EditorStyles.toolbarButton, GUILayout.ExpandWidth(false)))
                    {
                        NewBlindRound();
                    }
                }

                GUILayout.FlexibleSpace();
                GUILayout.Label(new GUIContent(CompareBlindRecord.Summary(axis), CompareBlindRecord.Tooltip()),
                    SccGui.ToolbarLabel, GUILayout.ExpandWidth(false));
                if (GUILayout.Button(new GUIContent("記録を消す", "目隠しで選んだ記録(傾向)を消す"), EditorStyles.toolbarButton,
                        GUILayout.ExpandWidth(false)))
                {
                    CompareBlindRecord.Clear();
                }
            }
        }
    }
}
