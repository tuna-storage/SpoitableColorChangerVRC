using System;
using System.Collections.Generic;
using UnityEngine;

namespace faketuna.spoitable_color_changer
{
    /// <summary>元テクスチャの明るさを 0〜1 に正規化するときの範囲の決め方。</summary>
    public enum LuminanceRangeMode
    {
        /// <summary>元テクスチャの明るさの分布から自動で決める。</summary>
        Auto = 0,

        /// <summary>黒点と白点を手で指定する。</summary>
        Manual = 1,
    }

    /// <summary>黒点・白点の外側とその近くの明るさを、グラデーションの端へどう寄せるか。</summary>
    public enum LuminanceRangeCurve
    {
        /// <summary>黒点より暗いところはすべて左端、白点より明るいところはすべて右端にする(ハードクリップ。今までの動き)。</summary>
        Clip = 0,

        /// <summary>黒点・白点の前後(幅の分)をなめらかにつなぐ(ソフトニー)。幅より外はクリップと同じ。</summary>
        SoftKnee = 1,

        /// <summary>黒点より暗いところを切り捨てず、黒点〜黒点 + 幅 の間に押し込む。白点の側も同じ。</summary>
        Compress = 2,
    }

    /// <summary>グラデーションのストップ。色は sRGB(カラーピッカーや HEX と同じ値)で持つ。</summary>
    [Serializable]
    public struct ColorStop
    {
        [Range(0f, 1f)] public float position;
        public Color color;

        public ColorStop(float position, Color color)
        {
            this.position = position;
            this.color = color;
        }
    }

    /// <summary>1 つのグラデーションマップ。マスクはアバターごとに違うので、コンポーネント側でレイヤー名に割り当てる。</summary>
    [Serializable]
    public class ColorLayer
    {
        public string name = "Layer";
        public bool visible = true;
        [Range(0f, 1f)] public float opacity = 1f;

        /// <summary>
        /// バーの色の彩度の調整。0 でそのまま、-1 で灰色、+1 で 2 倍の鮮やかさ(OKLab の a, b を 1 + 値 倍する)。
        /// 0 を「変えない」にしてあるので、この欄がない古いプリセットもそのまま読める。
        /// </summary>
        [Range(-1f, 1f)] public float saturation = 0f;

        public List<ColorStop> stops = new List<ColorStop>();
    }

    /// <summary>
    /// マテリアルの設定の上書き 1 項目。シェーダーのプロパティ名ではなく、意味の名前(item)で持つ
    /// (どのプロパティに当たるかはシェーダーごとの対応表で決める)。元のマテリアルは書き換えず、
    /// プレビューとビルドで複製したマテリアルにだけ当てる。
    /// </summary>
    [Serializable]
    public struct MaterialOverride
    {
        /// <summary>意味の名前(例: "main.color"、"shadow1.color")。</summary>
        public string item;

        /// <summary>false なら上書きしない(値は残しておき、入れ直すと戻る)。</summary>
        public bool enabled;

        /// <summary>
        /// 値。色は RGBA(マテリアルのインスペクタと同じ値)、色調補正は (色相, 彩度, 明度, ガンマ)、
        /// 数値とオン/オフは x、テクスチャは x = 0 で外す(外すだけで、別のテクスチャには差し替えない)。
        /// </summary>
        public Vector4 value;

        public MaterialOverride(string item, Vector4 value, bool enabled = true)
        {
            this.item = item;
            this.value = value;
            this.enabled = enabled;
        }
    }

    /// <summary>使い回す配色(明るさのレンジとレイヤー)。</summary>
    [CreateAssetMenu(menuName = "faketuna/Spoitable Color Preset", fileName = "SpoitableColorPreset")]
    public class SpoitableColorPreset : ScriptableObject
    {
        public const int MinStops = 2;
        public const int MaxStops = 8;

        /// <summary>今の形式の版。1 でマテリアルの上書きを足した。</summary>
        public const int CurrentSchemaVersion = 1;

        /// <summary>
        /// 形式の版。この欄がない古いアセットは 0 になる(初期値を 0 にしているのはそのため)。
        /// 上書きを書き込んだときに CurrentSchemaVersion に上げる。
        /// </summary>
        public int schemaVersion;

        public LuminanceRangeMode rangeMode = LuminanceRangeMode.Auto;
        [Range(0f, 1f)] public float blackPoint = 0f;
        [Range(0f, 1f)] public float whitePoint = 1f;

        /// <summary>黒点・白点のまわりの扱い。既定のクリップが今までの動きなので、この欄がない古いプリセットもそのまま読める。</summary>
        public LuminanceRangeCurve rangeCurve = LuminanceRangeCurve.Clip;

        /// <summary>黒点の側をなめらかにする幅(明るさの単位)。0 なら黒点で切る。</summary>
        [Range(0f, 0.25f)] public float blackKnee = 0.08f;

        /// <summary>白点の側をなめらかにする幅(明るさの単位)。0 なら白点で切る。</summary>
        [Range(0f, 0.25f)] public float whiteKnee = 0f;

        /// <summary>中間調。0 でそのまま、- で暗い側(バーの左寄り)、+ で明るい側(右寄り)へ寄せる(t の 4^(-値) 乗)。</summary>
        [Range(-1f, 1f)] public float midtone = 0f;

        public List<ColorLayer> layers = new List<ColorLayer>();

        /// <summary>
        /// 対象のマテリアルの設定の上書き(影色・メインカラーなど)。このプリセットを使うコンポーネントが塗り替える
        /// マテリアルすべてに当たる。空なら何もしない(古いプリセットはこれまでどおりの見た目のまま)。
        /// </summary>
        public List<MaterialOverride> materialOverrides = new List<MaterialOverride>();

        public static ColorLayer CreateDefaultLayer(string name)
        {
            return new ColorLayer
            {
                name = name,
                stops = new List<ColorStop>
                {
                    new ColorStop(0f, Color.black),
                    new ColorStop(1f, Color.white),
                },
            };
        }
    }
}
