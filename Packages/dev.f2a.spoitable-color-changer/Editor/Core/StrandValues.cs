using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace faketuna.spoitable_color_changer.editor
{
    /// <summary>
    /// 毛束マップの頂点ごとの値(根元 0 → 毛先 1)。
    /// 髪のボーンは、枝分かれするボーン(Head・Hair_Root など、ボーンの子が 2 本以上)から、枝分かれしない鎖が毛束ごとに
    /// 伸びている形が多い。頂点がいちばん強く乗っている鎖について、関節を結んだ折れ線(末尾は最後の向きに伸ばす)に射影し、
    /// 鎖の付け根からの長さを、その鎖に乗る頂点の最大で割って 0〜1 にする。
    /// 鎖の深さ(何番目のボーンか)をそのまま使うと、1 本のボーンだけに乗る区間が同じ値の段になるので、長さで測る。
    /// 枝分かれするボーンにだけ乗る頂点(頭皮の近く)は 0。鎖に乗る頂点が 1 つもない UV の島(ボーンのない毛束、
    /// 頭にかぶせる部分、MeshRenderer など)は、島ごとに高さで決める(上ほど根元)。
    /// </summary>
    internal static class StrandValues
    {
        /// <summary>鎖をたどる長さの上限(ループしている階層で止まらなくならないように)。</summary>
        private const int MaxChainBones = 64;

        /// <summary>このウェイト以下のボーンは、乗っていないものとして扱う。</summary>
        private const float MinWeight = 0.001f;

        private sealed class Chain
        {
            /// <summary>関節の位置(アバターのルートから見た位置。付け根から順)。</summary>
            private readonly Vector3[] _points;

            /// <summary>付け根から各関節までの長さ。</summary>
            private readonly float[] _lengths;

            /// <summary>この鎖に乗る頂点の値の最大(正規化に使う)。</summary>
            public float Max;

            public Chain(List<Vector3> points)
            {
                _points = points.ToArray();
                _lengths = new float[_points.Length];
                for (var i = 1; i < _points.Length; i++)
                {
                    _lengths[i] = _lengths[i - 1] + Vector3.Distance(_points[i - 1], _points[i]);
                }
            }

            /// <summary>p をいちばん近い線分に射影したときの、付け根からの長さ。末尾の線分は先へ伸ばす(毛先の分)。</summary>
            public float Project(Vector3 p)
            {
                var best = float.MaxValue;
                var value = 0f;
                for (var k = 0; k + 1 < _points.Length; k++)
                {
                    var a = _points[k];
                    var d = _points[k + 1] - a;
                    var len2 = Vector3.Dot(d, d);
                    var s = len2 > 1e-12f ? Vector3.Dot(p - a, d) / len2 : 0f;
                    s = k + 2 == _points.Length ? Mathf.Max(0f, s) : Mathf.Clamp01(s);
                    var distance = (p - (a + d * s)).sqrMagnitude;
                    if (distance >= best) continue;
                    best = distance;
                    value = _lengths[k] + s * Mathf.Sqrt(len2);
                }

                return value;
            }
        }

        private sealed class Item
        {
            public Renderer Renderer;
            public Mesh Mesh;
            public Vector3[] Positions;
            public Chain[] Chains;
            public float[] Values;
        }

        /// <summary>
        /// renderers のメッシュの頂点ごとの値を求める。meshOf は描く形(今のポーズで焼いたメッシュなど)で、頂点の並びは
        /// 元のメッシュと同じであること。読めないメッシュの Renderer は結果に入れない。
        /// </summary>
        public static Dictionary<Renderer, float[]> Compute(Transform root, IEnumerable<Renderer> renderers,
            Func<Renderer, Mesh> meshOf)
        {
            var toAvatar = root != null ? root.worldToLocalMatrix : Matrix4x4.identity;
            var chains = new Dictionary<Transform, Chain>();
            var items = new List<Item>();
            var list = renderers.Where(r => r != null).Distinct().ToList();
            // 枝分かれの判定と鎖のたどり方は、すべての Renderer のボーンを合わせたもので決める
            // (Renderer ごとのボーンで決めると、同じ鎖でも先に見た Renderer のボーンの数で形が変わり、それが使い回される)
            var boneSet = new HashSet<Transform>(list.OfType<SkinnedMeshRenderer>().SelectMany(s => s.bones)
                .Where(b => b != null));
            foreach (var renderer in list)
            {
                var mesh = meshOf(renderer);
                if (mesh == null || !mesh.isReadable) continue;
                var vertices = mesh.vertices;
                var m = toAvatar * renderer.transform.localToWorldMatrix;
                var positions = new Vector3[vertices.Length];
                for (var i = 0; i < vertices.Length; i++) positions[i] = m.MultiplyPoint3x4(vertices[i]);
                var item = new Item
                {
                    Renderer = renderer,
                    Mesh = mesh,
                    Positions = positions,
                    Chains = new Chain[vertices.Length],
                    Values = new float[vertices.Length],
                };
                AssignChains(renderer as SkinnedMeshRenderer, item, toAvatar, boneSet, chains);
                items.Add(item);
            }

            foreach (var item in items)
            {
                for (var i = 0; i < item.Chains.Length; i++)
                {
                    var chain = item.Chains[i];
                    if (chain != null) chain.Max = Mathf.Max(chain.Max, item.Values[i]);
                }
            }

            var result = new Dictionary<Renderer, float[]>();
            foreach (var item in items) result[item.Renderer] = Normalize(item);
            return result;
        }

        /// <summary>島ごとに、鎖に乗る頂点があれば鎖の値を 0〜1 にしたもの、なければ高さで決めた値にする。</summary>
        private static float[] Normalize(Item item)
        {
            var n = item.Positions.Length;
            var island = Islands(item.Mesh, n);
            var hasChain = new Dictionary<int, bool>();
            var minY = new Dictionary<int, float>();
            var maxY = new Dictionary<int, float>();
            for (var i = 0; i < n; i++)
            {
                var id = island[i];
                var y = item.Positions[i].y;
                if (!minY.TryGetValue(id, out var lo) || y < lo) minY[id] = y;
                if (!maxY.TryGetValue(id, out var hi) || y > hi) maxY[id] = y;
                if (item.Chains[i] != null) hasChain[id] = true;
            }

            var t = new float[n];
            for (var i = 0; i < n; i++)
            {
                var id = island[i];
                if (hasChain.ContainsKey(id))
                {
                    var chain = item.Chains[i];
                    t[i] = chain != null && chain.Max > 1e-6f ? Mathf.Clamp01(item.Values[i] / chain.Max) : 0f;
                }
                else
                {
                    var range = maxY[id] - minY[id];
                    t[i] = range > 1e-5f ? Mathf.Clamp01((maxY[id] - item.Positions[i].y) / range) : 0f;
                }
            }

            return t;
        }

        /// <summary>
        /// 頂点ごとに、いちばん強く乗っている鎖と、その鎖の上の長さを求める。ボーンのないメッシュや、
        /// 鎖に乗らない頂点は何もしない(Chains が null のまま)。
        /// </summary>
        private static void AssignChains(SkinnedMeshRenderer skinned, Item item, Matrix4x4 toAvatar,
            HashSet<Transform> boneSet, Dictionary<Transform, Chain> chains)
        {
            if (skinned == null) return;
            var shared = skinned.sharedMesh;
            if (shared == null || !shared.isReadable || shared.vertexCount != item.Positions.Length) return;
            var bones = skinned.bones;
            var weights = shared.boneWeights;
            if (bones.Length == 0 || weights.Length != item.Positions.Length) return;

            var boneChains = new Chain[bones.Length];
            for (var b = 0; b < bones.Length; b++)
            {
                var bone = bones[b];
                if (bone == null || BoneChildren(bone, boneSet) >= 2) continue; // 枝分かれするボーンは鎖ではない
                boneChains[b] = ChainOf(bone, boneSet, toAvatar, chains);
            }

            for (var i = 0; i < weights.Length; i++)
            {
                var w = weights[i];
                Chain best = null;
                var bestWeight = MinWeight;
                Consider(w.boneIndex0, w.weight0, boneChains, ref best, ref bestWeight);
                Consider(w.boneIndex1, w.weight1, boneChains, ref best, ref bestWeight);
                Consider(w.boneIndex2, w.weight2, boneChains, ref best, ref bestWeight);
                Consider(w.boneIndex3, w.weight3, boneChains, ref best, ref bestWeight);
                if (best == null) continue;
                item.Chains[i] = best;
                item.Values[i] = best.Project(item.Positions[i]);
            }
        }

        private static void Consider(int index, float weight, Chain[] boneChains, ref Chain best, ref float bestWeight)
        {
            if (index < 0 || index >= boneChains.Length || boneChains[index] == null || weight <= bestWeight) return;
            best = boneChains[index];
            bestWeight = weight;
        }

        /// <summary>
        /// bone を含む、枝分かれしない鎖(付け根から末端まで)。関節が 1 つしかない(子のない 1 本だけの)鎖は、
        /// 向きが分からないので null。同じ鎖は chains で使い回す。
        /// </summary>
        private static Chain ChainOf(Transform bone, HashSet<Transform> boneSet, Matrix4x4 toAvatar,
            Dictionary<Transform, Chain> chains)
        {
            var start = bone;
            for (var guard = 0; guard < MaxChainBones; guard++)
            {
                var parent = start.parent;
                if (parent == null || !boneSet.Contains(parent) || BoneChildren(parent, boneSet) >= 2) break;
                start = parent;
            }

            if (chains.TryGetValue(start, out var cached)) return cached;
            var points = new List<Vector3> { toAvatar.MultiplyPoint3x4(start.position) };
            var current = start;
            for (var guard = 0; guard < MaxChainBones; guard++)
            {
                Transform next = null;
                foreach (Transform child in current)
                {
                    if (!boneSet.Contains(child)) continue;
                    next = child;
                    break;
                }

                if (next == null || BoneChildren(next, boneSet) >= 2) break;
                current = next;
                points.Add(toAvatar.MultiplyPoint3x4(current.position));
            }

            var chain = points.Count >= 2 ? new Chain(points) : null;
            chains[start] = chain;
            return chain;
        }

        private static int BoneChildren(Transform t, HashSet<Transform> boneSet)
        {
            var count = 0;
            foreach (Transform child in t)
            {
                if (boneSet.Contains(child)) count++;
            }

            return count;
        }

        /// <summary>
        /// 頂点ごとの UV の島の番号。三角形でつながっている頂点と、位置と UV が同じ頂点(法線などで分かれた頂点)を同じ島にする。
        /// UV を重ねて使い回している別の毛束は、位置が違うので別の島になる。
        /// </summary>
        private static int[] Islands(Mesh mesh, int n)
        {
            var parent = new int[n];
            for (var i = 0; i < n; i++) parent[i] = i;

            var vertices = mesh.vertices;
            var uvs = new List<Vector2>();
            mesh.GetUVs(0, uvs);
            if (uvs.Count == n && vertices.Length == n)
            {
                var weld = new Dictionary<(int, int, int, int, int), int>();
                for (var i = 0; i < n; i++)
                {
                    var p = vertices[i];
                    var key = (Mathf.RoundToInt(p.x * 1e5f), Mathf.RoundToInt(p.y * 1e5f), Mathf.RoundToInt(p.z * 1e5f),
                        Mathf.RoundToInt(uvs[i].x * 65536f), Mathf.RoundToInt(uvs[i].y * 65536f));
                    if (weld.TryGetValue(key, out var other)) Union(parent, i, other);
                    else weld[key] = i;
                }
            }

            for (var sub = 0; sub < mesh.subMeshCount; sub++)
            {
                var triangles = mesh.GetTriangles(sub);
                for (var k = 0; k + 2 < triangles.Length; k += 3)
                {
                    Union(parent, triangles[k], triangles[k + 1]);
                    Union(parent, triangles[k], triangles[k + 2]);
                }
            }

            var result = new int[n];
            for (var i = 0; i < n; i++) result[i] = Find(parent, i);
            return result;
        }

        private static int Find(int[] parent, int i)
        {
            while (parent[i] != i)
            {
                parent[i] = parent[parent[i]];
                i = parent[i];
            }

            return i;
        }

        private static void Union(int[] parent, int a, int b)
        {
            if (a < 0 || b < 0 || a >= parent.Length || b >= parent.Length) return;
            var ra = Find(parent, a);
            var rb = Find(parent, b);
            if (ra != rb) parent[ra] = rb;
        }
    }
}
