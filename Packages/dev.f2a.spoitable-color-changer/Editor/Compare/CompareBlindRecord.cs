using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace faketuna.spoitable_color_changer.editor
{
    /// <summary>
    /// 目隠しで選んだ向きの記録(要素ごとに、マイナス側・中心・プラス側を何回選んだか)。色の比較の目隠しモードと
    /// 色さがしの両方で足していく。ユーザーごとの記録なので EditorPrefs に置く。
    /// </summary>
    internal static class CompareBlindRecord
    {
        private const string PrefsKey = "faketuna.SpoitableColorChanger.Compare.BlindRecord";

        [Serializable]
        private sealed class Store
        {
            public int[] counts = new int[9]; // [要素 × 3 + (0: マイナス, 1: 中心, 2: プラス)]
        }

        private static Store s_store;

        private static Store Data
        {
            get
            {
                if (s_store != null) return s_store;
                try
                {
                    s_store = JsonUtility.FromJson<Store>(EditorPrefs.GetString(PrefsKey, "")) ?? new Store();
                }
                catch (Exception)
                {
                    s_store = new Store();
                }

                if (s_store.counts == null || s_store.counts.Length != 9) s_store.counts = new int[9];
                return s_store;
            }
        }

        public static void Add(CompareAxis axis, float diff, float epsilon)
        {
            Data.counts[Index(axis, diff, epsilon)]++;
            EditorPrefs.SetString(PrefsKey, JsonUtility.ToJson(Data));
        }

        /// <summary>Add で足した 1 回を取り消す(選んだのを「1 つ前に戻る」で戻したとき)。</summary>
        public static void Remove(CompareAxis axis, float diff, float epsilon)
        {
            var i = Index(axis, diff, epsilon);
            if (Data.counts[i] <= 0) return;
            Data.counts[i]--;
            EditorPrefs.SetString(PrefsKey, JsonUtility.ToJson(Data));
        }

        private static int Index(CompareAxis axis, float diff, float epsilon)
        {
            var side = diff < -epsilon ? 0 : diff > epsilon ? 2 : 1;
            return (int)axis * 3 + side;
        }

        public static void Clear()
        {
            s_store = new Store();
            EditorPrefs.DeleteKey(PrefsKey);
        }

        public static string Summary(CompareAxis axis)
        {
            var c = Data.counts;
            var i = (int)axis * 3;
            var name = CompareVariation.AxisLabels[(int)axis];
            var total = c[i] + c[i + 1] + c[i + 2];
            if (total == 0) return $"記録({name}): まだありません";
            return $"記録({name}): −側 {c[i]} 回・中心 {c[i + 1]} 回・+側 {c[i + 2]} 回 {Tendency(c[i], c[i + 1], c[i + 2])}";
        }

        public static string Tooltip()
        {
            var lines = new List<string>();
            foreach (CompareAxis axis in Enum.GetValues(typeof(CompareAxis))) lines.Add(Summary(axis));
            return string.Join("\n", lines);
        }

        /// <summary>選び方の傾向(5 回以上選んだら出す)。</summary>
        private static string Tendency(int minus, int center, int plus)
        {
            if (minus + center + plus < 5) return "";
            if (minus >= 3 && minus >= plus * 2) return "→ マイナス方向を選びがち";
            if (plus >= 3 && plus >= minus * 2) return "→ プラス方向を選びがち";
            if (center * 2 >= minus + center + plus) return "→ 今の色を選びがち";
            return "→ 偏りは見られません";
        }
    }
}
