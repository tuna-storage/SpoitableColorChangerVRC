using System.Collections.Generic;

namespace faketuna.spoitable_color_changer.editor
{
    /// <summary>上書きの値の種類。対応表の type と同じ。</summary>
    internal enum MaterialValueKind
    {
        Color,
        Vector,
        Float,
        Toggle,
        Texture,
    }

    /// <summary>マテリアルの設定の 1 項目(意味の単位)。どのプロパティに当たるかはシェーダーの対応表で決める。</summary>
    internal sealed class MaterialItem
    {
        public readonly string Id;
        public readonly string Label;
        public readonly MaterialValueKind Kind;

        /// <summary>検出と警告だけ(上書きはしない)。</summary>
        public readonly bool DetectOnly;

        public readonly string Tooltip;

        public MaterialItem(string id, string label, MaterialValueKind kind, bool detectOnly, string tooltip)
        {
            Id = id;
            Label = label;
            Kind = kind;
            DetectOnly = detectOnly;
            Tooltip = tooltip;
        }
    }

    /// <summary>
    /// 扱う項目の一覧(表示の順)。ここにあるのは意味と表示名だけで、シェーダーのプロパティ名は書かない
    /// (シェーダーごとの対応表 *.scc-shader.json に書く)。
    /// </summary>
    internal static class MaterialItems
    {
        public static readonly IReadOnlyList<MaterialItem> All = new[]
        {
            new MaterialItem("main.color", "メインカラー", MaterialValueKind.Color, false,
                "テクスチャに掛ける色。白以外だと、塗り替えた色に色が掛かる"),
            new MaterialItem("main.adjust", "色調補正", MaterialValueKind.Vector, false,
                "色相・彩度・明度・ガンマ。初期値 (0, 1, 1, 1) 以外だと、塗り替えた色の色相や鮮やかさが変わる"),
            new MaterialItem("main.gradation", "グラデーションマップ", MaterialValueKind.Float, false,
                "シェーダー側のグラデーションマップの強さ。0 より大きいと、塗り替えた色がさらに別の色に置き換わる"),
            new MaterialItem("main2nd.enabled", "メインカラー 2nd", MaterialValueKind.Toggle, false,
                "2 枚目のメインカラー。有効だと、塗り替えた色の上に別の色が重なる"),
            new MaterialItem("main3rd.enabled", "メインカラー 3rd", MaterialValueKind.Toggle, false,
                "3 枚目のメインカラー。有効だと、塗り替えた色の上に別の色が重なる"),
            new MaterialItem("shadow.strength", "影の強度", MaterialValueKind.Float, false,
                "影の濃さ"),
            new MaterialItem("shadow.mainStrength", "影へのメインカラーの乗算", MaterialValueKind.Float, false,
                "影の色にもう一度テクスチャの色を掛ける量。大きいほど影が鮮やかで暗くなる"),
            new MaterialItem("shadow1.color", "影色 1", MaterialValueKind.Color, false,
                "影の色(テクスチャの色に掛ける)。色みがあると、影の色相がずれる"),
            new MaterialItem("shadow1.texture", "影色 1 のテクスチャ", MaterialValueKind.Texture, false,
                "影の色をテクスチャで決める。元の色で描かれた影が残る"),
            new MaterialItem("shadow2.color", "影色 2", MaterialValueKind.Color, false,
                "2 段目の影の色(A は不透明度)"),
            new MaterialItem("shadow2.texture", "影色 2 のテクスチャ", MaterialValueKind.Texture, false,
                "2 段目の影の色をテクスチャで決める"),
            new MaterialItem("shadow3.color", "影色 3", MaterialValueKind.Color, false,
                "3 段目の影の色(A は不透明度)"),
            new MaterialItem("shadow3.texture", "影色 3 のテクスチャ", MaterialValueKind.Texture, false,
                "3 段目の影の色をテクスチャで決める"),
            new MaterialItem("shadow.borderColor", "影の境界の色", MaterialValueKind.Color, false,
                "影の境目に乗せる色。色みがあると、境目だけ色相がずれる"),

            new MaterialItem("emission", "発光", MaterialValueKind.Color, true, "発光の色"),
            new MaterialItem("emission2nd", "発光 2nd", MaterialValueKind.Color, true, "2 つ目の発光の色"),
            new MaterialItem("rim", "リムライト", MaterialValueKind.Color, true, "輪郭に乗せる光の色"),
            new MaterialItem("rimShade", "リムシェード", MaterialValueKind.Color, true, "輪郭の影の色"),
            new MaterialItem("backlight", "逆光ライト", MaterialValueKind.Color, true, "逆光で透ける光の色"),
            new MaterialItem("matcap", "マットキャップ", MaterialValueKind.Color, true, "マットキャップの色"),
            new MaterialItem("matcap2nd", "マットキャップ 2nd", MaterialValueKind.Color, true, "2 つ目のマットキャップの色"),
            new MaterialItem("outline", "アウトライン", MaterialValueKind.Color, true, "輪郭線の色"),
        };

        private static Dictionary<string, MaterialItem> s_byId;

        public static MaterialItem Find(string id)
        {
            if (s_byId == null)
            {
                s_byId = new Dictionary<string, MaterialItem>();
                foreach (var item in All) s_byId[item.Id] = item;
            }

            return id != null && s_byId.TryGetValue(id, out var found) ? found : null;
        }

        public static string LabelOf(string id)
        {
            return Find(id)?.Label ?? id;
        }
    }
}
