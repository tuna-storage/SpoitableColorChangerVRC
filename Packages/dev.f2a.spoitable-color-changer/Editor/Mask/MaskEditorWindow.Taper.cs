using System;
using UnityEditor;
using UnityEngine;

namespace faketuna.spoitable_color_changer.editor
{
    /// <summary>
    /// ストロークの道具(ペン・ブラシ・消しゴム・ペン選択)の入り・抜き(先細り)。描いている間は一定の太さで描き、
    /// 離したら線の長さの中での位置で太さを変えて描き直す(同じ 1 回の Undo に入る)。描いた直後に値を変えたら、
    /// 最後の 1 本を描き直す。
    /// </summary>
    internal sealed partial class MaskEditorWindow
    {
        /// <summary>スライダーをドラッグしている間に、最後の線を描き直す間隔(秒)。離したときは必ず描き直す。</summary>
        private const double TaperReapplyInterval = 0.1;

        [SerializeField] private float taperIn;
        [SerializeField] private float taperOut = 0.35f;
        [SerializeField] private float taperMin = 0.25f;
        [SerializeField] private bool taperAutoTip = true;

        private TaperStroke _taperStroke; // 描いている途中のストローク
        private TaperStroke _lastTaperStroke; // 描き終えた最後の 1 本(入り・抜きを変えたら描き直す)
        private bool _taperReapplyPending; // 値を変えたが、まだ最後の線を描き直していない
        private double _taperReappliedAt = double.NegativeInfinity;
        private byte[] _taperAlpha; // 描き直しに使う作業用の配列(使い回す)

        private StrokeTaper CurrentTaper => new StrokeTaper(taperIn, taperOut, taperMin, taperAutoTip);

        /// <summary>
        /// ストロークの記録を始める(最初の Stamp と同じ値で)。selection なら選択範囲、そうでなければ session のマスクに描く。
        /// before は描く前の中身(履歴と共有の配列で書き換えないもの。マスクなら session.Snapshot、選択範囲なら
        /// それまでの選択範囲。選択がなければ null = 空)。あとからの描き直しの土台にする(ストロークごとに複製しない)。
        /// </summary>
        private void BeginTaperStroke(PaintSession session, Texture source, bool selection, byte target, float strength,
            byte[] clip, byte[] before)
        {
            _taperStroke = new TaperStroke
            {
                Selection = selection,
                Session = session,
                Source = source,
                Width = session.Width,
                Height = session.Height,
                Radius = brushRadius,
                Hardness = CurrentHardness(),
                Strength = strength,
                Target = target,
                Clip = clip,
                Base = before != null && before.Length == session.Width * session.Height ? before : null,
            };
        }

        /// <summary>
        /// 描き終えたストロークを、入り・抜きを付けて描き直す。MaskHistory.End の前に呼ぶ(描き直した結果が、
        /// ストロークと同じ 1 回の Undo に入る)。入り・抜きが付かない線(値が 0、短い線、クリックだけ)はそのまま。
        /// </summary>
        private void ApplyTaperOnFinish()
        {
            var stroke = _taperStroke;
            if (stroke == null) return;
            var taper = CurrentTaper;
            if (!stroke.CanTaper(taper)) return;

            byte[] data;
            if (stroke.Selection) data = MaskSelection.Current.Data;
            else data = stroke.Session != null && !stroke.Session.IsClosed ? stroke.Session.Data : null;
            if (data == null || _strokeBase == null || data.Length != _strokeBase.Length ||
                data.Length != stroke.Width * stroke.Height) return;

            Buffer.BlockCopy(_strokeBase, 0, data, 0, data.Length);
            Array.Clear(_strokeAlpha, 0, data.Length);
            stroke.Rasterize(data, _strokeBase, _strokeAlpha, taper, ReverseTaper(stroke, taper));
            if (stroke.Selection) MaskSelection.Changed();
            else stroke.Session.Changed();
        }

        /// <summary>MaskHistory.End のあとに呼ぶ。履歴に積めたら、そのストロークを最後の 1 本として覚える。</summary>
        private void KeepLastTaperStroke(bool recorded)
        {
            var stroke = _taperStroke;
            _taperStroke = null;
            _lastTaperStroke = null;
            _taperReapplyPending = false;
            if (!recorded || stroke == null || stroke.Count == 0) return;
            // マスクの線は、描く前の中身(Snapshot)がなければ描き直せない
            if (!stroke.Selection && stroke.Base == null) return;

            stroke.Version = MaskHistory.AppliedVersion;
            _lastTaperStroke = stroke;
        }

        /// <summary>毛先の側に抜きを付けるために、終点を始点として扱うか(毛先を自動判定するときだけ)。</summary>
        private bool ReverseTaper(TaperStroke stroke, StrokeTaper taper)
        {
            if (!taper.AutoTip || !stroke.CanTaper(taper)) return false;
            // 毛束マップは、まだ判定していないときだけ求める(判定はストロークごとに覚えている)
            return stroke.StartsAtTip(() => PositionMap.StrandsOf(Positions(stroke.Source)));
        }

        /// <summary>最後に描いた線を、今の入り・抜きの値で描き直せるか(そのあとに編集も Undo もしていないか)。</summary>
        private bool CanReapplyTaper(PaintSession session)
        {
            var stroke = _lastTaperStroke;
            if (stroke == null || !MaskHistory.IsLatest(stroke.Version)) return false;
            // マスクの線は、そのマスクのレイヤーを開いているときだけ(見えていないレイヤーを書き換えないように)
            return stroke.Selection || (stroke.Session == session && session != null && !session.IsClosed);
        }

        /// <summary>最後に描いた線を、今の入り・抜きの値で描き直す。Undo の印は増やさない(Undo 1 回で線の前に戻る)。</summary>
        private void ReapplyTaper(PaintSession session)
        {
            if (!CanReapplyTaper(session))
            {
                if (_lastTaperStroke != null && !MaskHistory.IsLatest(_lastTaperStroke.Version)) _lastTaperStroke = null;
                return;
            }

            var stroke = _lastTaperStroke;
            var taper = CurrentTaper;
            var length = stroke.Width * stroke.Height;
            // 描く前の中身は履歴と共有なので書き換えない。描いた結果は新しい配列にする(履歴の「あと」になる)
            var before = stroke.Base ?? new byte[length];
            var data = (byte[])before.Clone();
            if (_taperAlpha == null || _taperAlpha.Length != length) _taperAlpha = new byte[length];
            else Array.Clear(_taperAlpha, 0, length);
            stroke.Rasterize(data, before, _taperAlpha, taper, ReverseTaper(stroke, taper));
            if (stroke.Selection)
            {
                var state = MaskOps.IsEmpty(data) ? default : new SelectionState(data, stroke.Width, stroke.Height);
                MaskHistory.AmendLatest(stroke.Version, null, state);
            }
            else
            {
                MaskHistory.AmendLatest(stroke.Version, data, MaskSelection.Current);
            }

            Repaint();
            SceneView.RepaintAll();
        }

        /// <summary>
        /// 道具の欄の入り・抜きの設定。値を変えたら、描いた直後の線にも効かせる。スライダーをドラッグしている間は
        /// 0.1 秒に 1 回だけ描き直し(1 回ごとにマスクの複製とプレビューの描き直しが走るため)、離したら必ず描き直す。
        /// </summary>
        private void DrawTaperSettings(PaintSession session)
        {
            EditorGUI.BeginChangeCheck();
            taperIn = ToolSlider("入り", "始点の側を細くする長さ(線の全長に対する割合)。0 なら細くしない", taperIn, 0f, 1f);
            taperOut = ToolSlider("抜き", "終点の側を細くする長さ(線の全長に対する割合)。0 なら細くしない", taperOut, 0f, 1f);
            taperMin = ToolSlider("最小太さ", "いちばん細いところの太さ(太さに対する割合)", taperMin, 0f, 1f);
            taperAutoTip = EditorGUILayout.ToggleLeft(new GUIContent("毛先を自動判定",
                "描いた向きにかかわらず、毛先の側に「抜き」を付ける(髪のボーンから求めた根元→毛先で判定。分からなければ描いた向きのまま)"),
                taperAutoTip);
            if (EditorGUI.EndChangeCheck() && _lastTaperStroke != null) _taperReapplyPending = true;

            if (!_taperReapplyPending) return;
            var now = EditorApplication.timeSinceStartup;
            if (GUIUtility.hotControl != 0 && now - _taperReappliedAt < TaperReapplyInterval) return;
            _taperReapplyPending = false;
            _taperReappliedAt = now;
            ReapplyTaper(session);
        }
    }
}
