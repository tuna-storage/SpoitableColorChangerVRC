// 色の比較の白黒表示。人の目が感じる明るさ(OKLab の L)が同じ色は、同じ灰色になる。
// 灰色の OKLab の L は linear の値の 3 乗根なので、出力は L の 3 乗(linear)にする。
Shader "Hidden/faketuna/SpoitableColorChanger/CompareGray"
{
    Properties
    {
        _MainTex ("Texture", 2D) = "white" {}
    }

    SubShader
    {
        Cull Off
        ZWrite Off
        ZTest Always

        Pass
        {
            CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment frag
            #include "UnityCG.cginc"

            sampler2D _MainTex;

            float Cbrt(float x)
            {
                return x < 0.0 ? -pow(-x, 1.0 / 3.0) : pow(x, 1.0 / 3.0);
            }

            float4 frag(v2f_img i) : SV_Target
            {
                float4 c = tex2D(_MainTex, i.uv);
                float3 lin = c.rgb;
            #ifdef UNITY_COLORSPACE_GAMMA
                lin = GammaToLinearSpace(lin);
            #endif
                float l = 0.4122214708 * lin.r + 0.5363325363 * lin.g + 0.0514459929 * lin.b;
                float m = 0.2119034982 * lin.r + 0.6806995451 * lin.g + 0.1073969566 * lin.b;
                float s = 0.0883024619 * lin.r + 0.2817188376 * lin.g + 0.6299787005 * lin.b;
                float L = 0.2104542553 * Cbrt(l) + 0.7936177850 * Cbrt(m) - 0.0040720468 * Cbrt(s);
                float g = saturate(L * L * L);
                float3 gray = float3(g, g, g);
            #ifdef UNITY_COLORSPACE_GAMMA
                gray = LinearToGammaSpace(gray);
            #endif
                return float4(gray, 1.0);
            }
            ENDCG
        }
    }
}
