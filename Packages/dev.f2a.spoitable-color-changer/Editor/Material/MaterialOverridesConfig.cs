using System;
using System.Collections.Generic;
using System.Text;
using UnityEngine;

namespace faketuna.spoitable_color_changer.editor
{
    /// <summary>
    /// プリセットのマテリアルの上書きのスナップショット(有効な項目だけ)。プレビューの変更検知と、
    /// 比較ウィンドウのマテリアルの使い回しのキーに使う。
    /// </summary>
    internal sealed class MaterialOverridesConfig : IEquatable<MaterialOverridesConfig>
    {
        public static readonly MaterialOverridesConfig Empty =
            new MaterialOverridesConfig(Array.Empty<(string, Vector4)>(), false);

        /// <summary>「素の状態」のプレビュー用: すべての項目を中立の値にする(項目の一覧は使わない)。</summary>
        public static readonly MaterialOverridesConfig NeutralAll =
            new MaterialOverridesConfig(Array.Empty<(string, Vector4)>(), true);

        /// <summary>上書きする項目と値(同じ項目が 2 回あれば後のものだけ残す。並びは最初に出てきた順)。</summary>
        public readonly (string item, Vector4 value)[] Items;

        public readonly bool NeutralizeAll;

        private string _key;

        private MaterialOverridesConfig((string, Vector4)[] items, bool neutralizeAll)
        {
            Items = items;
            NeutralizeAll = neutralizeAll;
        }

        public bool IsEmpty => !NeutralizeAll && Items.Length == 0;

        public static MaterialOverridesConfig Capture(List<MaterialOverride> list)
        {
            if (list == null || list.Count == 0) return Empty;
            var order = new List<string>();
            var values = new Dictionary<string, Vector4>();
            foreach (var o in list)
            {
                if (!o.enabled || string.IsNullOrEmpty(o.item)) continue;
                if (!values.ContainsKey(o.item)) order.Add(o.item);
                values[o.item] = o.value;
            }

            if (order.Count == 0) return Empty;
            var items = new (string, Vector4)[order.Count];
            for (var i = 0; i < items.Length; i++) items[i] = (order[i], values[order[i]]);
            return new MaterialOverridesConfig(items, false);
        }

        public bool TryGet(string item, out Vector4 value)
        {
            foreach (var (id, v) in Items)
            {
                if (id != item) continue;
                value = v;
                return true;
            }

            value = default;
            return false;
        }

        /// <summary>中身を表す文字列(キャッシュのキー用)。</summary>
        public string Key
        {
            get
            {
                if (_key != null) return _key;
                if (NeutralizeAll) return _key = "*neutral";
                var sb = new StringBuilder();
                foreach (var (item, v) in Items)
                {
                    sb.Append(item).Append('=').Append(v.x.ToString("R")).Append(',').Append(v.y.ToString("R"))
                        .Append(',').Append(v.z.ToString("R")).Append(',').Append(v.w.ToString("R")).Append(';');
                }

                return _key = sb.ToString();
            }
        }

        public bool Equals(MaterialOverridesConfig other)
        {
            if (other is null) return false;
            if (ReferenceEquals(this, other)) return true;
            if (NeutralizeAll != other.NeutralizeAll || Items.Length != other.Items.Length) return false;
            for (var i = 0; i < Items.Length; i++)
            {
                // Vector4 の == は近い値も等しいとみなすので、Equals で厳密に比べる
                if (Items[i].item != other.Items[i].item || !Items[i].value.Equals(other.Items[i].value)) return false;
            }

            return true;
        }

        public override bool Equals(object obj)
        {
            return obj is MaterialOverridesConfig other && Equals(other);
        }

        public override int GetHashCode()
        {
            var h = NeutralizeAll ? 1 : 0;
            foreach (var (item, value) in Items) h = HashCode.Combine(h, item, value);
            return h;
        }
    }
}
