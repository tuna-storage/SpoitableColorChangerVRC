using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace faketuna.spoitable_color_changer.editor
{
    /// <summary>
    /// プリセット単位の設定(明るさのレンジ・マテリアルの上書き)のコピーと貼り付け。レイヤーのコピー(LayerClipboard)と
    /// 同じく、システムのクリップボードに JSON のテキストで入れる。書き込みはプリセットの SerializedObject を通す(Undo に載る)。
    /// </summary>
    internal static class PresetClipboard
    {
        private const string RangeFormat = "dev.f2a.spoitable-color-changer/range";
        private const string OverridesFormat = "dev.f2a.spoitable-color-changer/material-overrides";
        private const int Version = 1;
        private const int MaxLength = 64 * 1024;

        [Serializable]
        private sealed class RangeData
        {
            public string format;
            public int version;
            public int rangeMode;
            public float blackPoint;
            public float whitePoint = 1f;
            public int rangeCurve;
            public float blackKnee;
            public float whiteKnee;
            public float midtone;
        }

        [Serializable]
        private sealed class OverridesData
        {
            public string format;
            public int version;
            public List<MaterialOverride> overrides = new List<MaterialOverride>();
        }

        // ------------------------------------------------------------------ 明るさのレンジ

        public static void CopyRange(SerializedObject preset)
        {
            var data = new RangeData
            {
                format = RangeFormat,
                version = Version,
                rangeMode = preset.FindProperty(nameof(SpoitableColorPreset.rangeMode)).enumValueIndex,
                blackPoint = preset.FindProperty(nameof(SpoitableColorPreset.blackPoint)).floatValue,
                whitePoint = preset.FindProperty(nameof(SpoitableColorPreset.whitePoint)).floatValue,
                rangeCurve = preset.FindProperty(nameof(SpoitableColorPreset.rangeCurve)).enumValueIndex,
                blackKnee = preset.FindProperty(nameof(SpoitableColorPreset.blackKnee)).floatValue,
                whiteKnee = preset.FindProperty(nameof(SpoitableColorPreset.whiteKnee)).floatValue,
                midtone = preset.FindProperty(nameof(SpoitableColorPreset.midtone)).floatValue,
            };
            GUIUtility.systemCopyBuffer = JsonUtility.ToJson(data, true);
        }

        public static bool HasRange => ReadRange() != null;

        /// <summary>クリップボードの明るさのレンジを書き込む。手動の黒点・白点を貼ったら manual = true。</summary>
        public static bool PasteRange(SerializedObject preset, out bool manual)
        {
            manual = false;
            var data = ReadRange();
            if (data == null) return false;
            manual = data.rangeMode == (int)LuminanceRangeMode.Manual;
            preset.FindProperty(nameof(SpoitableColorPreset.rangeMode)).enumValueIndex = data.rangeMode;
            preset.FindProperty(nameof(SpoitableColorPreset.blackPoint)).floatValue = data.blackPoint;
            preset.FindProperty(nameof(SpoitableColorPreset.whitePoint)).floatValue = data.whitePoint;
            preset.FindProperty(nameof(SpoitableColorPreset.rangeCurve)).enumValueIndex = data.rangeCurve;
            preset.FindProperty(nameof(SpoitableColorPreset.blackKnee)).floatValue = data.blackKnee;
            preset.FindProperty(nameof(SpoitableColorPreset.whiteKnee)).floatValue = data.whiteKnee;
            preset.FindProperty(nameof(SpoitableColorPreset.midtone)).floatValue = data.midtone;
            return true;
        }

        private static RangeData ReadRange()
        {
            var data = Read<RangeData>(RangeFormat);
            if (data == null || data.version < 1 || data.version > Version) return null;
            if (!Finite(data.blackPoint) || !Finite(data.whitePoint) || !Finite(data.blackKnee) || !Finite(data.whiteKnee) ||
                !Finite(data.midtone))
            {
                return null;
            }

            if (data.rangeMode < 0 || data.rangeMode > (int)LuminanceRangeMode.Manual) return null;
            if (data.rangeCurve < 0 || data.rangeCurve > (int)LuminanceRangeCurve.Compress) return null;
            data.blackPoint = Mathf.Clamp01(data.blackPoint);
            data.whitePoint = Mathf.Clamp01(data.whitePoint);
            if (data.whitePoint < data.blackPoint + 0.01f) data.whitePoint = Mathf.Min(1f, data.blackPoint + 0.01f);
            data.blackKnee = Mathf.Clamp(data.blackKnee, 0f, LuminanceCurve.MaxKnee);
            data.whiteKnee = Mathf.Clamp(data.whiteKnee, 0f, LuminanceCurve.MaxKnee);
            data.midtone = Mathf.Clamp(data.midtone, -1f, 1f);
            return data;
        }

        // ------------------------------------------------------------------ マテリアルの上書き

        /// <summary>上書きのうち、items に入っている項目だけをコピーする(null ならすべて)。コピーした数を返す。</summary>
        public static int CopyOverrides(SerializedObject preset, ICollection<string> items)
        {
            var list = preset.FindProperty(nameof(SpoitableColorPreset.materialOverrides));
            var data = new OverridesData { format = OverridesFormat, version = Version };
            for (var i = 0; i < list.arraySize; i++)
            {
                var e = list.ArrayElement(i);
                var item = e.FindPropertyRelative(nameof(MaterialOverride.item)).stringValue;
                if (items != null && !items.Contains(item)) continue;
                data.overrides.Add(new MaterialOverride(item,
                    e.FindPropertyRelative(nameof(MaterialOverride.value)).vector4Value,
                    e.FindPropertyRelative(nameof(MaterialOverride.enabled)).boolValue));
            }

            GUIUtility.systemCopyBuffer = JsonUtility.ToJson(data, true);
            return data.overrides.Count;
        }

        /// <summary>
        /// クリップボードの上書きを、プリセットの上書きに差分で貼る。同じ項目があれば値と有効/無効を書き換え、なければ末尾に足す。
        /// クリップボードにない項目はそのまま残す。読めなければ false。
        /// </summary>
        public static bool PasteOverrides(SerializedObject preset, out int updated, out int added)
        {
            updated = 0;
            added = 0;
            var items = ReadOverrides();
            if (items == null) return false;
            var list = preset.FindProperty(nameof(SpoitableColorPreset.materialOverrides));
            foreach (var o in items)
            {
                var index = -1;
                for (var i = 0; i < list.arraySize; i++)
                {
                    if (list.ArrayElement(i).FindPropertyRelative(nameof(MaterialOverride.item)).stringValue != o.item) continue;
                    index = i;
                    break;
                }

                if (index >= 0)
                {
                    updated++;
                }
                else
                {
                    index = list.arraySize;
                    list.arraySize++;
                    added++;
                }

                var e = list.ArrayElement(index);
                e.FindPropertyRelative(nameof(MaterialOverride.item)).stringValue = o.item;
                e.FindPropertyRelative(nameof(MaterialOverride.enabled)).boolValue = o.enabled;
                e.FindPropertyRelative(nameof(MaterialOverride.value)).vector4Value = o.value;
            }

            MaterialOverridesGui.MarkSchema(preset);
            return true;
        }

        private static List<MaterialOverride> ReadOverrides()
        {
            var data = Read<OverridesData>(OverridesFormat);
            if (data?.overrides == null || data.version < 1 || data.version > Version) return null;
            var result = new List<MaterialOverride>();
            var seen = new HashSet<string>();
            foreach (var o in data.overrides)
            {
                // 知らない項目・検出だけの項目は読み飛ばす(新しい版で足した項目を古い版に貼ったときなど)
                var item = MaterialItems.Find(o.item);
                if (item == null || item.DetectOnly || !seen.Add(o.item)) continue;
                var v = o.value;
                if (!Finite(v.x) || !Finite(v.y) || !Finite(v.z) || !Finite(v.w)) continue;
                // テクスチャは「外す」しかできないので、外す値にそろえる
                result.Add(item.Kind == MaterialValueKind.Texture ? new MaterialOverride(o.item, Vector4.zero, o.enabled) : o);
            }

            return result;
        }

        // ------------------------------------------------------------------ 共通

        private static T Read<T>(string format) where T : class
        {
            var text = GUIUtility.systemCopyBuffer;
            if (string.IsNullOrEmpty(text) || text.Length > MaxLength || text.IndexOf(format, StringComparison.Ordinal) < 0)
            {
                return null;
            }

            try
            {
                var data = JsonUtility.FromJson<T>(text);
                var field = typeof(T).GetField("format");
                return data != null && (string)field.GetValue(data) == format ? data : null;
            }
            catch (ArgumentException)
            {
                return null;
            }
        }

        private static bool Finite(float value)
        {
            return !float.IsNaN(value) && !float.IsInfinity(value);
        }
    }
}
