using System;
using System.Collections.Generic;
using System.Globalization;
using UnityEditor;
using UnityEngine;

namespace faketuna.spoitable_color_changer.editor
{
    /// <summary>
    /// 色さがし。目隠しで候補を選んでいき、色相 → 彩度 → 明度の順に好みの色へ寄せていく。
    /// 候補 5 つの並びは毎回ばらばらで、差も中心も見せない。内側の候補を選んだら間隔を半分にし(好みはこの近く)、
    /// 端を選んだら同じ間隔のままその向きへ進む(好みはもっと先)。いちばん細かい間隔まで狭まるか「次へ」を押すと
    /// 次の要素に進み、明度まで終わったら元の色と選んだ色を並べて、「適用」で本体に書き込む。
    /// </summary>
    internal sealed class ColorSearchWindow : CompareWindowBase
    {
        private const int Count = 5;
        private const int Finished = 3; // phase がこの値なら、さがし終わり

        /// <summary>要素ごとの、始めの間隔といちばん細かい間隔(色相は度、彩度は C、明度は L)。</summary>
        private static readonly float[] StartStep = { 20f, 0.04f, 0.08f };

        private static readonly float[] EndStep = { 2f, 0.005f, 0.01f };

        /// <summary>「1 つ前に戻る」で戻すための、選ぶ前の状態。</summary>
        [Serializable]
        private struct Step
        {
            public Vector3 offset;
            public float interval;
            public int phase;
            public int picks;

            // この回に目隠しの記録へ足した向き(戻したときに取り消す)。「次へ」では足さない
            public bool recorded;
            public float recordedDiff;
        }

        [SerializeField] private int phase;           // 0: 色相、1: 彩度、2: 明度、3: さがし終わり
        [SerializeField] private Vector3 offset;      // 今いちばん好みの色(本体の色からのずれ)
        [SerializeField] private float interval = 20f;
        [SerializeField] private int picks;           // この要素で選んだ回数(表示用)
        [SerializeField] private int[] order;         // 候補の並び(毎回ばらばら)
        [SerializeField] private List<Step> history = new List<Step>();

        protected override string Title => "色さがし";

        protected override string NoTargetHint =>
            "Spoitable Color Changer のエディタの「色さがし」ボタンか、インスペクタの「色さがし」から開いてください。";

        private bool Done => phase >= Finished;

        private CompareAxis Axis => (CompareAxis)Mathf.Clamp(phase, 0, 2);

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

        protected override void OnTargetChanged()
        {
            Restart();
        }

        protected override void OnLayerChanged(string previous, bool renamed)
        {
            base.OnLayerChanged(previous, renamed);
            // 名前を変えただけなら続ける。別のレイヤーに移ったら、そのレイヤーの色で最初からさがす
            if (renamed) return;
            var wasSearching = phase > 0 || picks > 0 || offset != Vector3.zero;
            Restart();
            if (wasSearching && !string.IsNullOrEmpty(previous)) SetMessage("レイヤーが変わったので、最初からにしました");
        }

        // ------------------------------------------------------------------ 候補

        protected override Vector3[] CandidateOffsets()
        {
            // さがし終わったら、元の色と選んだ色の 2 つを並べる
            if (Done) return new[] { Vector3.zero, offset };
            if (order == null || order.Length != Count) order = Shuffled(Count);
            return CompareVariation.Candidates(offset, Axis, Count, interval);
        }

        protected override int CandidateAt(int column)
        {
            if (!Done && order != null && order.Length == Count && column >= 0 && column < Count) return order[column];
            return column;
        }

        protected override string ColumnLabel(int column)
        {
            if (!Done) return "?";
            return column == 0 ? "元の色" : "選んだ色";
        }

        protected override bool ColumnMarked(int column)
        {
            // さがしている間は、どれが今の色かが分からないよう、どの列も示さない
            return Done && column == 1;
        }

        protected override void OnCellClicked(int column)
        {
            if (!Done) Pick(CandidateAt(column));
        }

        private Step Current()
        {
            return new Step { offset = offset, interval = interval, phase = phase, picks = picks };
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
                    NextPhase();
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

        private void NextPhase()
        {
            phase = Mathf.Min(phase + 1, Finished);
            picks = 0;
            if (!Done) interval = StartStep[phase];
            NewRound();
            SetMessage(Done
                ? "さがし終わりました。元の色と見比べて、よければ「適用」を押してください"
                : $"{CompareVariation.AxisLabels[phase]}に進みました");
        }

        /// <summary>今の要素をここで終えて、次の要素に進む。</summary>
        private void Skip()
        {
            if (Done) return;
            history.Add(Current());
            NextPhase();
        }

        private void Back()
        {
            if (history.Count == 0) return;
            var step = history[history.Count - 1];
            history.RemoveAt(history.Count - 1);
            if (step.recorded)
            {
                var axis = (CompareAxis)Mathf.Clamp(step.phase, 0, 2);
                CompareBlindRecord.Remove(axis, step.recordedDiff, CompareVariation.Epsilon(axis));
            }

            offset = step.offset;
            interval = step.interval;
            phase = step.phase;
            picks = step.picks;
            NewRound();
            SetMessage("1 つ前に戻しました");
        }

        private void Restart()
        {
            phase = 0;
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
                // 進み具合: 済んだ要素は薄く、今の要素は太字
                for (var i = 0; i < CompareVariation.AxisLabels.Length; i++)
                {
                    if (i > 0) GUILayout.Label("→", SccGui.ToolbarLabel, GUILayout.ExpandWidth(false));
                    var style = i == phase ? SccGui.ToolbarBoldLabel : i < phase ? DoneLabel : SccGui.ToolbarLabel;
                    GUILayout.Label($"{i + 1}. {CompareVariation.AxisLabels[i]}", style, GUILayout.ExpandWidth(false));
                }

                if (!Done)
                {
                    SccGui.VerticalSeparator();
                    GUILayout.Label(new GUIContent($"間隔 {IntervalLabel()}・{picks + 1} 組目",
                            "内側を選ぶと間隔が半分になり、いちばん細かくなったら次の要素に進む。端を選ぶと同じ間隔でその向きへ進む"),
                        SccGui.ToolbarLabel, GUILayout.ExpandWidth(false));
                }
                else
                {
                    SccGui.VerticalSeparator();
                    GUILayout.Label("さがし終わり", SccGui.ToolbarBoldLabel, GUILayout.ExpandWidth(false));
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
                    if (GUILayout.Button(new GUIContent("次へ", "この要素はここまでにして、次の要素に進む(明度なら結果へ)"),
                            EditorStyles.toolbarButton))
                    {
                        Skip();
                    }
                }

                if (GUILayout.Button(new GUIContent("最初から", "色相からさがし直す(選んだ色は捨てる)"), EditorStyles.toolbarButton))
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
                if (!Done)
                {
                    GUILayout.Label("いちばん好きなものをクリックしてください(並びは毎回ばらばら。差は最後に見せます)",
                        SccGui.ToolbarLabel, GUILayout.ExpandWidth(false));
                }
                else
                {
                    GUILayout.Label("選んだ色: " + (label ?? "元の色と同じ"), SccGui.ToolbarBoldLabel,
                        GUILayout.ExpandWidth(false));
                }

                DrawMessages();
                GUILayout.FlexibleSpace();
                if (!Done) return;

                if (GUILayout.Button(new GUIContent("やり直す", "選んだ色を捨てて、色相からさがし直す"), EditorStyles.toolbarButton))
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
