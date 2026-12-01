using System.Collections.Generic;
using UnityEngine;

namespace faketuna.spoitable_color_changer.editor
{
    /// <summary>ストロークの入り・抜き(先細り)の設定。筆圧の代わりに、線の長さの中での位置で太さを変える。</summary>
    internal readonly struct StrokeTaper
    {
        /// <summary>始点の側で細くする長さ(全長に対する割合)。0 なら細くしない。</summary>
        public readonly float In;

        /// <summary>終点の側で細くする長さ(全長に対する割合)。0 なら細くしない。</summary>
        public readonly float Out;

        /// <summary>いちばん細いところの太さ(元の太さに対する割合)。</summary>
        public readonly float MinRatio;

        /// <summary>描いた向きにかかわらず、毛先の側に抜きを付ける。</summary>
        public readonly bool AutoTip;

        public StrokeTaper(float taperIn, float taperOut, float minRatio, bool autoTip)
        {
            In = Mathf.Clamp01(taperIn);
            Out = Mathf.Clamp01(taperOut);
            MinRatio = Mathf.Clamp01(minRatio);
            AutoTip = autoTip;
        }

        /// <summary>入りか抜きがあるか。どちらも 0 なら今までどおり一定の太さ。</summary>
        public bool Active => In > 0f || Out > 0f;

        /// <summary>線の上の位置 u(0 = 始点、1 = 終点)での太さの倍率。</summary>
        public float Factor(float u)
        {
            var kIn = In > 0f ? Mathf.Clamp01(u / In) : 1f;
            var kOut = Out > 0f ? Mathf.Clamp01((1f - u) / Out) : 1f;
            var k = Mathf.Min(kIn, kOut);
            k = k * k * (3f - 2f * k); // 太さの変わり方をなめらかにする
            return Mathf.Lerp(MinRatio, 1f, k);
        }
    }

    /// <summary>
    /// 1 本のストロークの記録(点列と、描いたときの太さ・硬さなど)。描いている間は一定の太さで描き、
    /// 離したらこの記録から入り・抜きを付けて描き直す。描いた直後に入り・抜きの値を変えたら、最後の 1 本を
    /// この記録から描き直す。
    /// </summary>
    internal sealed class TaperStroke
    {
        /// <summary>選択範囲を書き換えたストローク(ペン選択)か。false ならマスクを塗った(消した)ストローク。</summary>
        public bool Selection;

        /// <summary>描いたときのセッション(マスクのストロークなら塗ったマスク)。</summary>
        public PaintSession Session;

        public Texture Source;
        public int Width;
        public int Height;
        public float Radius;
        public float Hardness;
        public float Strength;
        public byte Target;

        /// <summary>マスクを塗ったときの選択範囲(この中だけに効かせる)。履歴と共有の配列なので書き換えない。</summary>
        public byte[] Clip;

        /// <summary>
        /// 描く前の中身(あとからの描き直しの土台)。履歴と共有の配列なので書き換えない。null なら空(選択範囲がなかった)。
        /// </summary>
        public byte[] Base;

        /// <summary>このストロークを積んだ履歴の番号。</summary>
        public int Version;

        private readonly List<Vector2> _pixels = new List<Vector2>();
        private readonly List<float> _lengths = new List<float>();
        private readonly List<bool> _connected = new List<bool>();
        private bool _world;
        private Vector3 _lastPoint;
        private double _worldPerPixelSum;
        private int _worldCount;
        private bool? _startsAtTip;

        public int Count => _pixels.Count;

        /// <summary>始点からの全長(キャンバスなら画素、シーンビューならモデルの上の距離)。</summary>
        public float Length => _lengths.Count > 0 ? _lengths[_lengths.Count - 1] : 0f;

        /// <summary>キャンバスで描いた点。長さは画素で測る。connected なら前の点と線でつないで描いた。</summary>
        public void Add(Vector2 pixel, bool connected)
        {
            var length = Count > 0 ? Length + Vector2.Distance(_pixels[Count - 1], pixel) : 0f;
            Append(pixel, length, connected);
        }

        /// <summary>
        /// シーンビューで描いた点。長さはモデルの上の距離で測る(UV では島の伸び縮みや継ぎ目で、
        /// 細くなる位置が見た目とずれるため)。
        /// </summary>
        public void Add(Vector2 pixel, Vector3 point, float worldPerPixel, bool connected)
        {
            var length = Count > 0 ? Length + Vector3.Distance(_lastPoint, point) : 0f;
            _world = true;
            _lastPoint = point;
            if (worldPerPixel > 0f)
            {
                _worldPerPixelSum += worldPerPixel;
                _worldCount++;
            }

            Append(pixel, length, connected);
        }

        private void Append(Vector2 pixel, float length, bool connected)
        {
            _pixels.Add(pixel);
            _lengths.Add(length);
            _connected.Add(connected && _pixels.Count > 1);
        }

        /// <summary>全長を画素に直したもの(シーンビューの線は、モデルの上の距離を平均の倍率で画素に直す)。</summary>
        private float LengthInPixels
        {
            get
            {
                if (!_world) return Length;
                return _worldCount > 0 ? Length / (float)(_worldPerPixelSum / _worldCount) : 0f;
            }
        }

        /// <summary>入り・抜きを付けるか。クリックだけの線と、全長が太さ × 2 より短い線には付けない。</summary>
        public bool CanTaper(StrokeTaper taper)
        {
            return taper.Active && Count >= 2 && Length > 0f && LengthInPixels >= Radius * 2f;
        }

        /// <summary>
        /// 始点のほうが毛先らしいか(毛束マップで両端の根元→毛先の値を比べる。色の経路の「根元を始点にそろえる」と
        /// 同じ判定)。分からなければ false(描いた向きのまま)。一度求めたら覚えておく(毛束マップを求めるのもそのときだけ)。
        /// </summary>
        public bool StartsAtTip(System.Func<RenderTexture> strandsOf)
        {
            if (_startsAtTip.HasValue) return _startsAtTip.Value;
            var result = false;
            var strands = Count >= 2 ? strandsOf?.Invoke() : null;
            if (strands != null && ReadStrand(strands, _pixels[0], out var a) &&
                ReadStrand(strands, _pixels[Count - 1], out var b))
            {
                // 同じくらいなら(毛束を横切る線など)描いた向きのまま
                result = a > b + 0.02f;
            }

            _startsAtTip = result;
            return result;
        }

        private bool ReadStrand(RenderTexture strands, Vector2 pixel, out float value)
        {
            const float max = 1f - 1e-6f;
            var uv = new Vector2(Mathf.Clamp(pixel.x / Width, 0f, max), Mathf.Clamp(pixel.y / Height, 0f, max));
            var ok = PositionMap.Read(strands, uv, out var v, out _);
            value = v.x;
            return ok;
        }

        /// <summary>
        /// 線を描き直す。data は strokeBase と同じ中身に、strokeAlpha は 0 にしてから呼ぶ。入り・抜きが付かない線なら
        /// 一定の太さで描く。reverse なら終点を始点として太さを決める(毛先の側に抜きを付けるため)。
        /// </summary>
        /// <returns>1 画素でも値が変わったら true</returns>
        public bool Rasterize(byte[] data, byte[] strokeBase, byte[] strokeAlpha, StrokeTaper taper, bool reverse)
        {
            var tapered = CanTaper(taper);
            var total = Length;
            var changed = false;

            float RadiusAt(float length)
            {
                if (!tapered) return Radius;
                var u = Mathf.Clamp01(length / total);
                return Radius * taper.Factor(reverse ? 1f - u : u);
            }

            // スタンプは線に沿って、その場所の太さ × 1/4(最低 0.5 画素)ごとに置く(MaskOps.StampSegment と同じ間隔)。
            // マウスの点ごとに置くと、太いブラシでは点が間隔よりずっと密になり、描き直しが重くなる
            var sinceStamp = 0f; // 前のスタンプから線に沿って進んだ画素数
            for (var i = 0; i < Count; i++)
            {
                var to = _pixels[i];
                var s1 = _lengths[i];
                if (!_connected[i])
                {
                    // 始点と、UV の継ぎ目をまたいだ点(つなぐとテクスチャを横切る線になる)は、点だけを置く
                    changed |= Stamp(data, strokeBase, strokeAlpha, to, RadiusAt(s1));
                    sinceStamp = 0f;
                    continue;
                }

                var from = _pixels[i - 1];
                var s0 = _lengths[i - 1];
                var distance = Vector2.Distance(from, to);
                if (distance <= 0f) continue;
                var at = 0f; // この区間の中の位置(画素)
                while (true)
                {
                    var spacing = Mathf.Max(0.5f, RadiusAt(Mathf.Lerp(s0, s1, at / distance)) * 0.25f);
                    var next = Mathf.Max(0f, spacing - sinceStamp);
                    if (at + next > distance)
                    {
                        sinceStamp += distance - at;
                        break;
                    }

                    at += next;
                    sinceStamp = 0f;
                    var f = at / distance;
                    changed |= Stamp(data, strokeBase, strokeAlpha, Vector2.Lerp(from, to, f),
                        RadiusAt(Mathf.Lerp(s0, s1, f)));
                }

                // 線の終わりは間隔に関係なく置く(いちばん細い先端まで描く)
                if (i == Count - 1 || !_connected[i + 1])
                {
                    if (sinceStamp > 0f) changed |= Stamp(data, strokeBase, strokeAlpha, to, RadiusAt(s1));
                    sinceStamp = 0f;
                }
            }

            return changed;
        }

        private bool Stamp(byte[] data, byte[] strokeBase, byte[] strokeAlpha, Vector2 center, float radius)
        {
            return MaskOps.Stamp(data, strokeBase, strokeAlpha, Width, Height, center, radius, Hardness, Strength,
                Target, Clip);
        }
    }
}
