using System;
using System.Collections.Generic;
using UnityEngine;

namespace faketuna.spoitable_color_changer.editor
{
    /// <summary>
    /// レイヤーの色の設定(グラデーション・不透明度・彩度・表示)のコピーと貼り付けに使うクリップボード。
    /// システムのクリップボードに JSON のテキストで入れるので、別のプリセットにも別のプロジェクトにも貼れる。
    /// マスク(画像・塗り・グラデーション・色の経路)はメッシュ(UV)ごとのものなので入れない。
    /// </summary>
    internal static class LayerClipboard
    {
        private const string Format = "dev.f2a.spoitable-color-changer/layer";
        private const int Version = 1;

        /// <summary>これより長いテキストは読まない(関係のない大きなテキストを毎回 JSON として読まないため)。</summary>
        private const int MaxLength = 64 * 1024;

        /// <summary>貼り付けるレイヤー名の長さの上限(クリップボードは手で書き換えられるので)。</summary>
        private const int MaxNameLength = 64;

        [Serializable]
        private sealed class Data
        {
            public string format;
            public int version;
            public ColorLayer layer;
        }

        /// <summary>レイヤーの色の設定をクリップボードに入れる。stops は位置と色(表示している位置を渡してよい)。</summary>
        public static void Copy(ColorLayer source, IReadOnlyList<ColorStop> stops)
        {
            var layer = new ColorLayer
            {
                name = source.name ?? "",
                visible = source.visible,
                opacity = source.opacity,
                saturation = source.saturation,
                stops = new List<ColorStop>(stops),
            };
            GUIUtility.systemCopyBuffer = JsonUtility.ToJson(new Data { format = Format, version = Version, layer = layer }, true);
        }

        /// <summary>クリップボードのレイヤー(値は範囲に収めたもの)。レイヤーのコピーでなければ null。</summary>
        public static ColorLayer Read()
        {
            var text = GUIUtility.systemCopyBuffer;
            if (string.IsNullOrEmpty(text) || text.Length > MaxLength || text.IndexOf(Format, StringComparison.Ordinal) < 0)
            {
                return null;
            }

            Data data;
            try
            {
                data = JsonUtility.FromJson<Data>(text);
            }
            catch (ArgumentException)
            {
                return null;
            }

            var layer = data?.layer;
            if (data == null || data.format != Format || data.version < 1 || data.version > Version || layer?.stops == null)
            {
                return null;
            }

            if (layer.stops.Count < SpoitableColorPreset.MinStops || layer.stops.Count > SpoitableColorPreset.MaxStops) return null;
            if (!Finite(layer.opacity) || !Finite(layer.saturation)) return null;

            var stops = new List<ColorStop>(layer.stops.Count);
            foreach (var s in layer.stops)
            {
                var c = s.color;
                if (!Finite(s.position) || !Finite(c.r) || !Finite(c.g) || !Finite(c.b) || !Finite(c.a)) return null;
                stops.Add(new ColorStop(Mathf.Clamp01(s.position),
                    new Color(Mathf.Clamp01(c.r), Mathf.Clamp01(c.g), Mathf.Clamp01(c.b), Mathf.Clamp01(c.a))));
            }

            return new ColorLayer
            {
                name = CleanName(layer.name),
                visible = layer.visible,
                opacity = Mathf.Clamp01(layer.opacity),
                saturation = Mathf.Clamp(layer.saturation, -1f, 1f),
                stops = stops,
            };
        }

        /// <summary>レイヤー名に使える形にする(改行などの制御文字は空白にし、長すぎる名前は切る)。</summary>
        private static string CleanName(string name)
        {
            var chars = (name ?? "").ToCharArray();
            for (var i = 0; i < chars.Length; i++)
            {
                if (char.IsControl(chars[i])) chars[i] = ' ';
            }

            var cleaned = new string(chars).Trim();
            return cleaned.Length > MaxNameLength ? cleaned.Substring(0, MaxNameLength).TrimEnd() : cleaned;
        }

        private static bool Finite(float value)
        {
            return !float.IsNaN(value) && !float.IsInfinity(value);
        }
    }
}
