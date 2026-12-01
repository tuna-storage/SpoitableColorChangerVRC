using System;
using System.Collections.Generic;
using System.Globalization;
using UnityEngine;

namespace faketuna.spoitable_color_changer.editor
{
    /// <summary>色の比較で、候補ごとに変える要素。シリアライズするので、足すときは末尾に足す。</summary>
    internal enum CompareAxis
    {
        Hue = 0,
        Chroma = 1,
        Lightness = 2,
    }

    /// <summary>
    /// 色の比較の候補の作り方。候補は「本体の色からのずれ」(x = 色相の度、y = OKLCH の C、z = OKLab の L)で表す。
    /// 候補の色はいつも本体の今の色から計算する(ずらした色をさらにずらすと、色域に収めたぶんの誤差がたまるため)。
    /// </summary>
    internal static class CompareVariation
    {
        public static readonly string[] AxisLabels = { "色相", "彩度", "明度" };
        public static readonly float[] MinStep = { 1f, 0.005f, 0.01f };
        public static readonly float[] MaxStep = { 30f, 0.05f, 0.10f };
        public static readonly float[] DefaultStep = { 10f, 0.02f, 0.04f };

        private static readonly string[] Letters = { "H", "C", "L" };

        /// <summary>すべて灰色のグラデーションに彩度を足すときの色相(OKLab の a 軸の向き。赤みのピンク)。</summary>
        private const float NeutralHue = 0f;

        /// <summary>ずれのうち axis の成分。</summary>
        public static float Component(Vector3 offset, CompareAxis axis)
        {
            switch (axis)
            {
                case CompareAxis.Hue: return offset.x;
                case CompareAxis.Chroma: return offset.y;
                default: return offset.z;
            }
        }

        private static Vector3 Unit(CompareAxis axis)
        {
            switch (axis)
            {
                case CompareAxis.Hue: return Vector3.right;
                case CompareAxis.Chroma: return Vector3.up;
                default: return Vector3.forward;
            }
        }

        /// <summary>中心(center)と、その左右に step ずつずらした候補。count は奇数(真ん中が中心)。</summary>
        public static Vector3[] Candidates(Vector3 center, CompareAxis axis, int count, float step)
        {
            var half = count / 2;
            var result = new Vector3[count];
            for (var i = 0; i < count; i++) result[i] = center + Unit(axis) * ((i - half) * step);
            return result;
        }

        /// <summary>
        /// グラデーションの全ストップに同じずれを与える(位置とアルファは変えない)。ずれが 0 ならそのまま返す。
        /// 灰色のストップに彩度を足すときは、いちばん鮮やかなストップの色相の向きに足す。すべて灰色なら、
        /// 色相の手がかりがないので NeutralHue を基準にする(色相のずれはそこから回す)。
        /// </summary>
        public static (float position, Color color)[] Shift((float position, Color color)[] stops, Vector3 offset)
        {
            if (stops == null || offset == Vector3.zero) return stops;
            var fallback = FallbackHue(stops);
            if (float.IsNaN(fallback) && offset.y > 0f) fallback = NeutralHue;
            var result = new (float position, Color color)[stops.Length];
            for (var i = 0; i < stops.Length; i++) result[i] = (stops[i].position, Shift(stops[i].color, offset, fallback));
            return result;
        }

        /// <summary>ストップの色の並びに同じずれを与える(「適用」でプリセットに書き込む色)。</summary>
        public static List<Color> ShiftColors(IReadOnlyList<Color> colors, Vector3 offset)
        {
            var stops = new (float position, Color color)[colors.Count];
            for (var i = 0; i < colors.Count; i++) stops[i] = (0f, colors[i]);
            var shifted = Shift(stops, offset);
            var result = new List<Color>(colors.Count);
            foreach (var s in shifted) result.Add(s.color);
            return result;
        }

        private static Color Shift(Color color, Vector3 offset, float fallbackHue)
        {
            var rgb = ColorMath.ShiftOklch(new ColorMath.Rgb(color.r, color.g, color.b), offset.x, offset.y, offset.z,
                fallbackHue);
            return new Color(rgb.R, rgb.G, rgb.B, color.a);
        }

        /// <summary>いちばん鮮やかなストップの色相(ラジアン)。すべて灰色なら NaN。</summary>
        private static float FallbackHue((float position, Color color)[] stops)
        {
            var best = ColorMath.AchromaticChroma;
            var hue = float.NaN;
            foreach (var s in stops)
            {
                var c = ColorMath.Chroma(new ColorMath.Rgb(s.color.r, s.color.g, s.color.b), out var h);
                if (c < best) continue;
                best = c;
                hue = h;
            }

            return hue;
        }

        /// <summary>ずれの 1 成分の表示(例: 「H +10°」「C −0.02」)。0 なら null。</summary>
        public static string Label(CompareAxis axis, float value)
        {
            if (Mathf.Abs(value) < Epsilon(axis)) return null;
            var sign = value > 0f ? "+" : "−"; // 仕様どおり、マイナスは U+2212
            var abs = Mathf.Abs(value);
            var text = axis == CompareAxis.Hue
                ? abs.ToString("0.#", CultureInfo.InvariantCulture) + "°"
                : abs.ToString("0.###", CultureInfo.InvariantCulture);
            return $"{Letters[(int)axis]} {sign}{text}";
        }

        /// <summary>ずれ全体の表示(0 でない成分を並べる)。すべて 0 なら null。</summary>
        public static string Label(Vector3 offset)
        {
            var parts = new List<string>(3);
            foreach (CompareAxis axis in Enum.GetValues(typeof(CompareAxis)))
            {
                var label = Label(axis, Component(offset, axis));
                if (label != null) parts.Add(label);
            }

            return parts.Count > 0 ? string.Join("  ", parts) : null;
        }

        /// <summary>0 とみなす大きさ(スライダーの端数で 0.0000001 のように残ったずれを 0 として扱う)。</summary>
        public static float Epsilon(CompareAxis axis)
        {
            return axis == CompareAxis.Hue ? 0.05f : 0.0005f;
        }
    }
}
