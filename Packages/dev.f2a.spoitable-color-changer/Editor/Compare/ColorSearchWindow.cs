using System;
using System.Collections.Generic;
using System.Globalization;
using UnityEditor;
using UnityEngine;

namespace faketuna.spoitable_color_changer.editor
{
    /// <summary>
    /// 色さがし。まず色相環をひと回り並べて「何色系にするか」を決め、そこから目隠しで候補を選んでいき、
    /// 色相 → 彩度 → 明度の順に好みの色へ寄せていく。
    /// 色の系統の段階は、今の色を真ん中に 45° ずつ回した 8 色を色相環の順に並べる(差が大きいので目隠しにしない)。
    /// それ以降の段階は、候補 5 つの並びを毎回ばらばらにし、差も中心も見せない。内側の候補を選んだら間隔を半分にし
    /// (好みはこの近く)、端を選んだら同じ間隔のままその向きへ進む(好みはもっと先)。いちばん細かい間隔まで
    /// 狭まるか「次へ」を押すと次の段階に進み、明度まで終わったら元の色と選んだ色を並べて、「適用」で本体に書き込む。
    /// </summary>
    internal sealed class ColorSearchWindow : CompareWindowBase
    {
        private const int Count = 5;

        /// <summary>段階: 0 色の系統、1 色相、2 彩度、3 明度、4 さがし終わり。</summary>
        private const int StageBase = 0;

        private const int StageDone = 4;

        private static readonly string[] StageLabels = { "色の系統", "色相", "彩度", "明度" };

        /// <summary>色の系統の段階で並べる数と間隔(今の色を真ん中に、色相環をひと回り)。</summary>
        private const int BaseCount = 8;

        private const int BaseCenter = 3;
        private const float BaseSpacing = 45f;

        /// <summary>
        /// 色の系統の段階で、いちばん鮮やかなストップの彩度(OKLCH の C)がこれより低い(灰色に近い)ときは、
        /// 色相を回しても差が出ないので、BaseShowChroma まで全ストップに彩度を足して見せる。
        /// </summary>
        private const float BaseMinChroma = 0.06f;

        private const float BaseShowChroma = 0.08f;

        /// <summary>要素ごとの、始めの間隔といちばん細かい間隔(色相は度、彩度は C、明度は L)。</summary>
        private static readonly float[] StartStep = { 20f, 0.04f, 0.08f };

        private static readonly float[] EndStep = { 2f, 0.005f, 0.01f };

        /// <summary>「1 つ前に戻る」で戻すための、選ぶ前の状態。</summary>
        [Serializable]
        private struct Step
        {
            public Vector3 offset;
            public float interval;
            public int stage;
            public int picks;

            // この回に目隠しの記録へ足した向き(戻したときに取り消す)。色の系統と「次へ」では足さない
            public bool recorded;
            public float recordedDiff;
        }

        /// <summary>保存する状態の版。段階の数え方などを変えたら上げる(前の版の途中の状態は意味が変わるので捨てる)。</summary>
        private const int StateVersion = 2;

        [SerializeField] private int stateVersion;
        [SerializeField] private int stage;           // StageLabels の番号。StageDone ならさがし終わり
        [SerializeField] private Vector3 offset;      // 今いちばん好みの色(本体の色からのずれ)
        [SerializeField] private float interval = 20f;
        [SerializeField] private int picks;           // この段階で選んだ回数(表示用)
        [SerializeField] private int[] order;         // 候補の並び(毎回ばらばら)
        [SerializeField] private List<Step> history = new List<Step>();

        private bool _boosted; // 色の系統の段階で、灰色に近いので彩度を足して見せている

        protected override string Title => "色さがし";

        protected override string NoTargetHint =>
            "Spoitable Color Changer のエディタの「色さがし」ボタンか、インスペクタの「色さがし」から開いてください。";

        private bool Done => stage >= StageDone;

        /// <summary>今の段階で変える要素(色の系統と色相はどちらも色相)。</summary>
        private CompareAxis Axis => stage <= 1 ? CompareAxis.Hue : stage == 2 ? CompareAxis.Chroma : CompareAxis.Lightness;

        [MenuItem("Tools/faketuna/Spoitable Color Changer (色さがし)")]
        private static void OpenFromMenu()
        {
            var (component, layer) = MenuTarget();
            Open(component, layer);
        }

        /// <summary>色さがしのウィンドウを開く(本体のウィンドウのタブにはせず、別のウィンドウにする)。</summary>
        public static void Open(SpoitableColorChanger component, string layer)
        {
            OpenWindow<ColorSearchWindow>(component, layer, "色さがし");
        }

        protected override void OnEnable()
        {
            base.OnEnable();
            // 前の版で保存された途中の状態(ずれ・間隔・履歴)は、段階の意味が違うので最初からにする
            if (stateVersion == StateVersion) return;
            stateVersion = StateVersion;
            Restart();
        }

        protected override void OnTargetChanged()
        {
            Restart();
        }

        protected override void OnLayerChanged(string previous, bool renamed)
        {
            base.OnLayerChanged(previous, renamed);
            // 名前を変えただけなら続ける。別のレイヤーに移ったら、そのレイヤーの色で最初からさがす
            if (renamed) return;
            var wasSearching = stage > 0 || picks > 0 || offset != Vector3.zero;
            Restart();
            if (wasSearching && !string.IsNullOrEmpty(previous)) SetMessage("レイヤーが変わったので、最初からにしました");
        }

        // ------------------------------------------------------------------ 候補

        protected override Vector3[] CandidateOffsets()
        {
            _boosted = false;
            // さがし終わったら、元の色と選んだ色の 2 つを並べる
            if (Done) return new[] { Vector3.zero, offset };
            if (stage == StageBase) return BaseOffsets();
            if (order == null || order.Length != Count) order = Shuffled(Count);
            return CompareVariation.Candidates(offset, Axis, Count, interval);
        }

        /// <summary>色の系統の候補。今の色を真ん中(BaseCenter)に、45° ずつ回した色を色相環の順に並べる。</summary>
        private Vector3[] BaseOffsets()
        {
            var chroma = 0f;
            foreach (var c in LayerColors())
            {
                chroma = Mathf.Max(chroma, ColorMath.Chroma(new ColorMath.Rgb(c.r, c.g, c.b), out _));
            }

            var boost = chroma < BaseMinChroma ? BaseShowChroma - chroma : 0f;
            _boosted = boost > 0f;
            var result = new Vector3[BaseCount];
            for (var i = 0; i < BaseCount; i++)
            {
                result[i] = offset + new Vector3((i - BaseCenter) * BaseSpacing, boost, 0f);
            }

            return result;
        }

        protected override int CandidateAt(int column)
        {
            if (stage != StageBase && !Done && order != null && order.Length == Count && column >= 0 && column < Count)
            {
                return order[column];
            }

            return column;
        }

        protected override string ColumnLabel(int column)
        {
            if (Done) return column == 0 ? "元の色" : "選んだ色";
            if (stage != StageBase) return "?";
            return column == BaseCenter
                ? _boosted ? "今の色(彩度↑)" : "今の色"
                : CompareVariation.Label(CompareAxis.Hue, (column - BaseCenter) * BaseSpacing);
        }

        protected override bool ColumnMarked(int column)
        {
            // 色の系統では今の色を、終わったら選んだ色を示す。目隠しの段階では、どれが今の色かが分からないよう示さない
            if (Done) return column == 1;
            return stage == StageBase && column == BaseCenter;
        }

        protected override void OnCellClicked(int column)
        {
            if (Done) return;
            if (stage == StageBase) PickBase(column);
            else Pick(CandidateAt(column));
        }

        private Step Current()
        {
            return new Step { offset = offset, interval = interval, stage = stage, picks = picks };
        }

        /// <summary>色の系統を選んだ。その色(足した彩度も含めて)を中心に、細かい色相へ進む。</summary>
        private void PickBase(int column)
        {
            if (column < 0 || column >= Offsets.Count) return;
            history.Add(Current());
            offset = Offsets[column];
            NextStage();
        }

        private void Pick(int candidate)
        {
            if (candidate < 0 || candidate >= Offsets.Count) return;
            var half = Count / 2;
            var relative = candidate - half;
            var diff = relative * interval;
            CompareBlindRecord.Add(Axis, diff, CompareVariation.Epsilon(Axis));
            var before = Current();
            before.recorded = true;
            before.recordedDiff = diff;
            history.Add(before);
            offset = Offsets[candidate];
            picks++;

            if (Mathf.Abs(relative) < half)
            {
                // 内側を選んだ: 好みはこの近くにあるので、間隔を半分にして細かく見る
                interval *= 0.5f;
                if (interval < EndStep[(int)Axis] * 0.999f)
                {
                    NextStage();
                    return;
                }
            }

            // 端を選んだときは、好みはもっと先にありそうなので、同じ間隔でその向きへ進む
            NewRound();
        }

        private void NewRound()
        {
            order = Shuffled(Count);
            MarkCandidatesDirty();
        }

        private void NextStage()
        {
            stage = Mathf.Min(stage + 1, StageDone);
            picks = 0;
            if (!Done) interval = StartStep[(int)Axis];
            NewRound();
            SetMessage(Done
                ? "さがし終わりました。元の色と見比べて、よければ「適用」を押してください"
                : $"{StageLabels[stage]}に進みました");
        }

        /// <summary>今の段階をここで終えて、次の段階に進む。</summary>
        private void Skip()
        {
            if (Done) return;
            history.Add(Current());
            NextStage();
        }

        private void Back()
        {
            if (history.Count == 0) return;
            var step = history[history.Count - 1];
            history.RemoveAt(history.Count - 1);
            if (step.recorded)
            {
                var axis = step.stage <= 1 ? CompareAxis.Hue : step.stage == 2 ? CompareAxis.Chroma : CompareAxis.Lightness;
                CompareBlindRecord.Remove(axis, step.recordedDiff, CompareVariation.Epsilon(axis));
            }

            offset = step.offset;
            interval = step.interval;
            stage = step.stage;
            picks = step.picks;
            NewRound();
            SetMessage("1 つ前に戻しました");
        }

        private void Restart()
        {
            stage = StageBase;
            offset = Vector3.zero;
            interval = StartStep[0];
            picks = 0;
            history.Clear();
            NewRound();
        }

        private void Apply()
        {
            var applied = ApplyOffset(offset, "色さがしの結果を適用");
            if (applied == null) return;
            Restart();
            SetMessage($"本体のグラデーションに反映しました({applied})。Ctrl+Z で戻せます。今の色からもう一度さがせます");
        }

        // ------------------------------------------------------------------ 画面

        private static GUIStyle s_doneLabel;

        private static GUIStyle DoneLabel => s_doneLabel ??= new GUIStyle(SccGui.ToolbarLabel)
        {
            normal = { textColor = SccGui.Pro ? new Color(0.55f, 0.55f, 0.55f) : new Color(0.45f, 0.45f, 0.45f) },
        };

        private string IntervalLabel()
        {
            return Axis == CompareAxis.Hue
                ? interval.ToString("0.#", CultureInfo.InvariantCulture) + "°"
                : interval.ToString("0.###", CultureInfo.InvariantCulture);
        }

        protected override void DrawControls()
        {
            using (new EditorGUILayout.HorizontalScope(EditorStyles.toolbar))
            {
                // 進み具合: 済んだ段階は薄く、今の段階は太字
                for (var i = 0; i < StageLabels.Length; i++)
                {
                    if (i > 0) GUILayout.Label("→", SccGui.ToolbarLabel, GUILayout.ExpandWidth(false));
                    var style = i == stage ? SccGui.ToolbarBoldLabel : i < stage ? DoneLabel : SccGui.ToolbarLabel;
                    GUILayout.Label($"{i + 1}. {StageLabels[i]}", style, GUILayout.ExpandWidth(false));
                }

                SccGui.VerticalSeparator();
                if (Done)
                {
                    GUILayout.Label("さがし終わり", SccGui.ToolbarBoldLabel, GUILayout.ExpandWidth(false));
                }
                else if (stage == StageBase)
                {
                    GUILayout.Label(new GUIContent($"{BaseCount} 色", "今の色を真ん中に、色相を 45° ずつ回した色を並べる"),
                        SccGui.ToolbarLabel, GUILayout.ExpandWidth(false));
                }
                else
                {
                    GUILayout.Label(new GUIContent($"間隔 {IntervalLabel()}・{picks + 1} 組目",
                            "内側を選ぶと間隔が半分になり、いちばん細かくなったら次の段階に進む。端を選ぶと同じ間隔でその向きへ進む"),
                        SccGui.ToolbarLabel, GUILayout.ExpandWidth(false));
                }

                GUILayout.FlexibleSpace();
                using (new EditorGUI.DisabledScope(history.Count == 0))
                {
                    if (GUILayout.Button(new GUIContent("1 つ前に戻る", "直前に選ぶ前の状態に戻す"), EditorStyles.toolbarButton))
                    {
                        Back();
                    }
                }

                using (new EditorGUI.DisabledScope(Done))
                {
                    if (GUILayout.Button(new GUIContent("次へ", "この段階はここまでにして、次の段階に進む(明度なら結果へ)"),
                            EditorStyles.toolbarButton))
                    {
                        Skip();
                    }
                }

                if (GUILayout.Button(new GUIContent("最初から", "色の系統からさがし直す(選んだ色は捨てる)"), EditorStyles.toolbarButton))
                {
                    Restart();
                }

                SccGui.VerticalSeparator();
                DrawViewControls();
            }
        }

        protected override void DrawFooter()
        {
            using (new EditorGUILayout.HorizontalScope(SccGui.StatusBar))
            {
                var label = CompareVariation.Label(offset);
                if (Done)
                {
                    GUILayout.Label("選んだ色: " + (label ?? "元の色と同じ"), SccGui.ToolbarBoldLabel,
                        GUILayout.ExpandWidth(false));
                }
                else if (stage == StageBase)
                {
                    GUILayout.Label("何色系にするか、いちばん近いものをクリックしてください" +
                                    (_boosted ? "(今の色は灰色に近いので、彩度を上げて見せています)" : ""),
                        SccGui.ToolbarLabel, GUILayout.ExpandWidth(false));
                }
                else
                {
                    GUILayout.Label("いちばん好きなものをクリックしてください(並びは毎回ばらばら。差は最後に見せます)",
                        SccGui.ToolbarLabel, GUILayout.ExpandWidth(false));
                }

                DrawMessages();
                GUILayout.FlexibleSpace();
                if (!Done) return;

                if (GUILayout.Button(new GUIContent("やり直す", "選んだ色を捨てて、色の系統からさがし直す"), EditorStyles.toolbarButton))
                {
                    Restart();
                }

                using (new EditorGUI.DisabledScope(label == null))
                {
                    if (GUILayout.Button(new GUIContent("適用", "選んだ色を、本体のグラデーション(全ストップ)に書き込む"),
                            EditorStyles.toolbarButton, GUILayout.Width(48f)))
                    {
                        Apply();
                        GUIUtility.ExitGUI();
                    }
                }
            }
        }
    }
}
