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

    /// <summary>使い回す配色(明るさのレンジとレイヤー)。</summary>
    [CreateAssetMenu(menuName = "faketuna/Spoitable Color Preset", fileName = "SpoitableColorPreset")]
    public class SpoitableColorPreset : ScriptableObject
    {
        public const int MinStops = 2;
        public const int MaxStops = 8;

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
