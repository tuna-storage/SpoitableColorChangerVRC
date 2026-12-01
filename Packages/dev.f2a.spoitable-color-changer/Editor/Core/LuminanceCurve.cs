using UnityEngine;

namespace faketuna.spoitable_color_changer.editor
{
    /// <summary>
    /// 元の明るさ(OKLab の L)からバーの位置(0〜1)への写し方。黒点・白点の外側の扱い(クリップ・ソフトニー・圧縮)と中間調。
    /// 描くのはシェーダー(Recolor.shader の RangeCurve)で、ここは同じ式の C# 版(分布のグラフに線を引くのに使う)。
    /// </summary>
    internal static class LuminanceCurve
    {
        public const float MaxKnee = 0.25f;

        /// <summary>
        /// シェーダーに渡す値。x: 種類, y: 黒点側の幅, z: 白点側の幅(どちらも黒点〜白点を 1 としたときの幅), w: 中間調。
        /// 2 つの幅の和が 1 を超えないように縮める(超えると両端のつなぎ目が入れ替わる)。
        /// </summary>
        public static Vector4 Params(LuminanceRangeCurve kind, float blackKnee, float whiteKnee, float midtone, float black,
            float white)
        {
            var span = Mathf.Max(white - black, 1e-3f);
            var kb = 0f;
            var kw = 0f;
            if (kind != LuminanceRangeCurve.Clip)
            {
                kb = Mathf.Clamp(blackKnee, 0f, MaxKnee) / span;
                kw = Mathf.Clamp(whiteKnee, 0f, MaxKnee) / span;
                var sum = kb + kw;
                if (sum > 1f)
                {
                    kb /= sum;
                    kw /= sum;
                }
            }

            return new Vector4((float)kind, kb, kw, Mathf.Clamp(midtone, -1f, 1f));
        }

        public static Vector4 Params(RecolorSettings settings, Vector2 range)
        {
            return settings == null
                ? Vector4.zero
                : Params(settings.RangeCurve, settings.BlackKnee, settings.WhiteKnee, settings.Midtone, range.x, range.y);
        }

        /// <summary>明るさ lum のバーの位置(シェーダーの RangeCurve と同じ式)。</summary>
        public static float Evaluate(float lum, float black, float white, Vector4 p)
        {
            var span = Mathf.Max(white - black, 1e-3f);
            var x = (lum - black) / span;
            var kind = (int)(p.x + 0.5f);
            var kb = p.y;
            var kw = p.z;
            float t;
            if (kind == (int)LuminanceRangeCurve.SoftKnee)
            {
                if (kb > 1e-5f && x < kb)
                {
                    var s = Mathf.Clamp01((x + kb) / (2f * kb));
                    t = kb * s * s;
                }
                else if (kw > 1e-5f && x > 1f - kw)
                {
                    var s = Mathf.Clamp01((1f - x + kw) / (2f * kw));
                    t = 1f - kw * s * s;
                }
                else
                {
                    t = Mathf.Clamp01(x);
                }
            }
            else if (kind == (int)LuminanceRangeCurve.Compress)
            {
                // 黒点より暗いところ(明るさ 0 まで)を 0〜幅 に、つなぎ目で傾きが 1 になるべき乗で押し込む
                var x0 = -black / span;
                var x1 = (1f - black) / span;
                if (kb > 1e-5f && x < kb)
                {
                    var d = kb - x0;
                    t = kb * Mathf.Pow(Mathf.Clamp01((x - x0) / d), d / kb);
                }
                else if (kw > 1e-5f && x > 1f - kw)
                {
                    var d = x1 - (1f - kw);
                    t = 1f - kw * Mathf.Pow(Mathf.Clamp01((x1 - x) / d), d / kw);
                }
                else
                {
                    t = Mathf.Clamp01(x);
                }
            }
            else
            {
                t = Mathf.Clamp01(x);
            }

            if (Mathf.Abs(p.w) > 1e-4f) t = Mathf.Pow(t, Mathf.Pow(2f, -2f * p.w));
            return t;
        }
    }
}
