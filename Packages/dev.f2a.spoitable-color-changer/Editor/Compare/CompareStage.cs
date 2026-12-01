using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;
using VRC.SDKBase;
using Object = UnityEngine.Object;

namespace faketuna.spoitable_color_changer.editor
{
    /// <summary>色の比較の構図。シリアライズするので、足すときは末尾に足す。</summary>
    internal enum CompareComposition
    {
        Body = 0,
        Head = 1,
        Target = 2,
    }

    /// <summary>
    /// 色の比較のプレビュー用シーン。ユーザーのシーンには何も足さず、PreviewRenderUtility の専用シーンで描く。
    /// アバターは複製せず、Renderer の今の形を BakeMesh で写し取り(最初に 1 回だけ)、マテリアルは塗り替えるスロットだけ複製する。
    /// 候補のテクスチャは、元の解像度で描いてから 1/2〜1/4 に縮めて持つ(明るさの範囲を元のテクスチャから求めるため)。
    /// 作ったもの(メッシュ・マテリアル・RenderTexture・プレビュー用シーン)は Dispose ですべて破棄する。
    /// </summary>
    internal sealed class CompareStage : IDisposable
    {
        public const string GrayShaderName = "Hidden/faketuna/SpoitableColorChanger/CompareGray";

        /// <summary>候補のテクスチャの長い辺の目安(これを超える分だけ 1/2、1/4 に縮める)。</summary>
        private const int ReducedSize = 1024;

        /// <summary>頭まわりの半径(首からヘッドボーンまでの長さの何倍か)。</summary>
        private const float HeadRadiusScale = 4f;

        private sealed class Item
        {
            public Renderer Renderer;
            public Mesh Mesh;
            public bool OwnsMesh;
            public Matrix4x4 Matrix;     // メッシュ → ルートから見た空間
            public Material[] Materials; // 元のマテリアル(書き換えない)
            public Vector3[] Vertices;   // ルートから見た空間の頂点(読めないメッシュなら null)
            public int[] Triangles;      // 注視点のレイ判定で初めて要るときに読む
            public Bounds Bounds;
            public bool InFrame;         // 全身の範囲に入れる
        }

        /// <summary>1 つのスロットの 1 つのプロパティを、1 つのコンポーネントで塗り替える単位(重ねがけは順に並ぶ)。</summary>
        private sealed class Job
        {
            public int Item;
            public int Slot;
            public string Property;
            public SpoitableColorChanger Component;
            public bool Edited;
            public Texture Original; // 元のマテリアルのテクスチャ(位置マップに使う)
        }

        private readonly struct TextureKey : IEquatable<TextureKey>
        {
            private readonly Texture _source;
            private readonly Hash128 _hash;
            private readonly RecolorSettings _settings;
            private readonly Texture _positions;

            public TextureKey(Texture source, RecolorSettings settings, Texture positions)
            {
                _source = source;
                _hash = source is RenderTexture ? default : source.imageContentsHash;
                _settings = settings;
                _positions = positions;
            }

            public bool Equals(TextureKey other)
            {
                return ReferenceEquals(_source, other._source) && _hash == other._hash &&
                       _settings.Equals(other._settings) && ReferenceEquals(_positions, other._positions);
            }

            public override bool Equals(object obj)
            {
                return obj is TextureKey other && Equals(other);
            }

            public override int GetHashCode()
            {
                return HashCode.Combine(_source != null ? _source.GetInstanceID() : 0, _hash, _settings);
            }
        }

        private readonly List<Item> _items = new List<Item>();
        private readonly List<Job> _jobs = new List<Job>();

        // コンポーネントが当たるスロット(重ねる順)。テクスチャがなくても、マテリアルの上書きはここに当てる
        private readonly List<(int item, int slot, SpoitableColorChanger component)> _slotComponents =
            new List<(int, int, SpoitableColorChanger)>();
        private readonly Dictionary<TextureKey, RenderTexture> _textures = new Dictionary<TextureKey, RenderTexture>();
        private readonly HashSet<TextureKey> _usedTextures = new HashSet<TextureKey>();
        private readonly Dictionary<string, Material> _clones = new Dictionary<string, Material>();
        private readonly HashSet<string> _usedClones = new HashSet<string>();
        private readonly Dictionary<(int item, int sub), (Bounds bounds, int[] indices)> _subBounds =
            new Dictionary<(int, int), (Bounds, int[])>();
        private Material[][][] _candidateMaterials; // [候補][Item] → マテリアル(null なら元のまま)
        private PreviewRenderUtility _pru;
        private Material _gray;
        private Bounds _drawBounds;
        private Bounds _bodyBounds;
        private bool _hasBody;
        private Vector3 _headCenter;
        private float _headRadius;
        private bool _warnedPositions;

        public Transform Root { get; }
        public SpoitableColorChanger Edited { get; }

        /// <summary>アバターの身長の目安(目の高さ)。</summary>
        public float Height { get; private set; }

        /// <summary>まだ 1 枚も描いていない(最初の 1 枚はシェーダーの準備で数秒かかることがある)。</summary>
        public bool Cold { get; private set; } = true;

        public int ItemCount => _items.Count;

        public CompareStage(SpoitableColorChanger edited)
        {
            Edited = edited;
            Root = TargetResolver.AvatarRootOf(edited);
            try
            {
                Bake();
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        // ------------------------------------------------------------------ 形

        private Matrix4x4 RootInverse => Matrix4x4.TRS(Root.position, Root.rotation, Vector3.one).inverse;

        private Vector3 ToRoot(Vector3 world)
        {
            return RootInverse.MultiplyPoint3x4(world);
        }

        /// <summary>EditorOnly のタグが自分か親(ルートまで)に付いている。ビルドでは丸ごと消える。</summary>
        private bool IsEditorOnly(Transform t)
        {
            for (; t != null; t = t.parent)
            {
                if (t.CompareTag("EditorOnly")) return true;
                if (t == Root) break;
            }

            return false;
        }

        private void Bake()
        {
            var toRoot = RootInverse;
            foreach (var r in Root.GetComponentsInChildren<Renderer>(true))
            {
                // パーティクルなどのエフェクトは描かない(SkinnedMeshRenderer と MeshRenderer だけ)
                if (!TargetResolver.IsSupported(r) || !r.enabled || !r.gameObject.activeInHierarchy) continue;
                if (IsEditorOnly(r.transform)) continue;

                Mesh mesh;
                var owns = false;
                if (r is SkinnedMeshRenderer skinned)
                {
                    if (skinned.sharedMesh == null) continue;
                    mesh = new Mesh { name = skinned.sharedMesh.name + " (比較)", hideFlags = HideFlags.HideAndDontSave };
                    try
                    {
                        // 今の姿勢・シェイプキーの形を写し取る(スケールはメッシュに入れず、行列で掛ける)
                        skinned.BakeMesh(mesh, false);
                    }
                    catch
                    {
                        Object.DestroyImmediate(mesh);
                        throw;
                    }

                    owns = true;
                }
                else
                {
                    mesh = TargetResolver.MeshOf(r);
                    if (mesh == null) continue;
                }

                if (mesh.subMeshCount == 0)
                {
                    if (owns) Object.DestroyImmediate(mesh);
                    continue;
                }

                var item = new Item
                {
                    Renderer = r,
                    Mesh = mesh,
                    OwnsMesh = owns,
                    Matrix = toRoot * r.transform.localToWorldMatrix,
                    Materials = r.sharedMaterials,
                };
                // 先に一覧に入れておく(このあとで例外が出ても、Dispose で写したメッシュを破棄できるように)
                _items.Add(item);

                // 範囲は写し取った形から求める(SkinnedMeshRenderer.bounds はエディタ上でずれていることがある)
                if (owns || mesh.isReadable)
                {
                    var local = mesh.vertices;
                    item.Vertices = new Vector3[local.Length];
                    for (var i = 0; i < local.Length; i++) item.Vertices[i] = item.Matrix.MultiplyPoint3x4(local[i]);
                    item.Bounds = BoundsOf(item.Vertices, null);
                }
                else
                {
                    item.Bounds = TransformBounds(mesh.bounds, item.Matrix);
                }
            }

            // 目の高さ(View Position)を身長の目安にする
            var descriptor = Root.GetComponent<VRC_AvatarDescriptor>();
            var eye = descriptor != null ? ToRoot(Root.TransformPoint(descriptor.ViewPosition)) : (Vector3?)null;
            var any = false;
            foreach (var item in _items)
            {
                if (!any) _drawBounds = item.Bounds;
                else _drawBounds.Encapsulate(item.Bounds);
                any = true;
            }

            Height = eye.HasValue && eye.Value.y > 0.1f ? eye.Value.y : any ? Mathf.Max(_drawBounds.max.y, 0.3f) : 1.2f;

            // 本体から極端に離れたもの(身長の 2 倍以上)は全身の範囲に入れない
            var bodyCenter = new Vector3(0f, Height * 0.5f, 0f);
            foreach (var item in _items)
            {
                item.InFrame = Vector3.Distance(item.Bounds.center, bodyCenter) < Height * 2f;
                if (!item.InFrame) continue;
                if (!_hasBody) _bodyBounds = item.Bounds;
                else _bodyBounds.Encapsulate(item.Bounds);
                _hasBody = true;
            }

            ComputeHead(eye);
        }

        /// <summary>頭まわり: ヘッドボーンと目の高さを基準に、首からヘッドボーンまでの長さで大きさを決める。</summary>
        private void ComputeHead(Vector3? eye)
        {
            var animator = Root.GetComponent<Animator>();
            Transform head = null, neck = null;
            if (animator != null && animator.avatar != null && animator.isHuman)
            {
                head = animator.GetBoneTransform(HumanBodyBones.Head);
                neck = animator.GetBoneTransform(HumanBodyBones.Neck);
            }

            if (head == null)
            {
                _headCenter = eye ?? new Vector3(0f, Height, 0f);
                _headRadius = Height * 0.13f;
                return;
            }

            var h = ToRoot(head.position);
            var length = neck != null ? Vector3.Distance(h, ToRoot(neck.position)) : Height * 0.04f;
            length = Mathf.Max(length, Height * 0.02f);
            // ヘッドボーンは頭の付け根にあるので、目の高さの差の 1.5 倍だけ上を中心にする(目が分からなければ首の長さで)
            var rise = eye.HasValue && eye.Value.y > h.y + 0.005f ? (eye.Value.y - h.y) * 1.5f : length * 1.5f;
            _headCenter = h + Vector3.up * rise;
            _headRadius = length * HeadRadiusScale;
        }

        private static Bounds BoundsOf(Vector3[] vertices, int[] indices)
        {
            var min = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue);
            var max = new Vector3(float.MinValue, float.MinValue, float.MinValue);
            var n = indices?.Length ?? vertices.Length;
            if (n == 0) return default;
            for (var i = 0; i < n; i++)
            {
                var v = vertices[indices != null ? indices[i] : i];
                min = Vector3.Min(min, v);
                max = Vector3.Max(max, v);
            }

            var b = new Bounds();
            b.SetMinMax(min, max);
            return b;
        }

        private static Bounds TransformBounds(Bounds b, Matrix4x4 m)
        {
            var result = new Bounds(m.MultiplyPoint3x4(b.center), Vector3.zero);
            for (var i = 0; i < 8; i++)
            {
                var corner = b.center + Vector3.Scale(b.extents,
                    new Vector3((i & 1) == 0 ? -1f : 1f, (i & 2) == 0 ? -1f : 1f, (i & 4) == 0 ? -1f : 1f));
                result.Encapsulate(m.MultiplyPoint3x4(corner));
            }

            return result;
        }

        /// <summary>
        /// 構図の範囲を包む球(中心と半径)。中心は範囲(AABB)の中心で、半径はそこから実際の頂点までのいちばん遠い距離
        /// (AABB の対角線より小さく、四隅の空いたところの分だけ大きく写せる)。
        /// </summary>
        public (Vector3 center, float radius) FrameOf(CompareComposition composition)
        {
            switch (composition)
            {
                case CompareComposition.Head:
                    return (_headCenter, _headRadius);
                case CompareComposition.Target:
                    var parts = TargetParts();
                    if (parts.Count > 0) return SphereOf(parts);
                    goto default;
                default:
                    var all = new List<(Item item, int[] indices, Bounds bounds)>();
                    foreach (var item in _items)
                    {
                        if (item.InFrame || !_hasBody) all.Add((item, null, item.Bounds));
                    }

                    return all.Count > 0 ? SphereOf(all) : (Vector3.up, 1f);
            }
        }

        private static (Vector3 center, float radius) SphereOf(List<(Item item, int[] indices, Bounds bounds)> parts)
        {
            var bounds = parts[0].bounds;
            foreach (var p in parts) bounds.Encapsulate(p.bounds);
            var center = bounds.center;
            var farthestSq = 0f; // 頂点を読めた Item(距離の 2 乗)
            var farthest = 0f;   // 頂点を読めない Item(範囲の箱の角までの距離)
            foreach (var (item, indices, b) in parts)
            {
                if (item.Vertices == null)
                {
                    farthest = Mathf.Max(farthest, Vector3.Distance(center, b.center) + b.extents.magnitude);
                    continue;
                }

                var v = item.Vertices;
                var n = indices?.Length ?? v.Length;
                for (var i = 0; i < n; i++)
                {
                    farthestSq = Mathf.Max(farthestSq, (v[indices != null ? indices[i] : i] - center).sqrMagnitude);
                }
            }

            return (center, Mathf.Max(Mathf.Max(Mathf.Sqrt(farthestSq), farthest), 0.05f));
        }

        /// <summary>編集中のコンポーネントが塗り替えるサブメッシュ(同じメッシュのほかのサブメッシュは入れない)。</summary>
        private List<(Item item, int[] indices, Bounds bounds)> TargetParts()
        {
            var parts = new List<(Item, int[], Bounds)>();
            var seen = new HashSet<(int, int)>();
            foreach (var job in _jobs)
            {
                if (!job.Edited) continue;
                var item = _items[job.Item];
                var sub = Mathf.Min(job.Slot, item.Mesh.subMeshCount - 1);
                if (!seen.Add((job.Item, sub))) continue;
                if (!_subBounds.TryGetValue((job.Item, sub), out var part))
                {
                    var indices = item.Vertices != null ? item.Mesh.GetIndices(sub) : null;
                    part = (indices != null ? BoundsOf(item.Vertices, indices) : item.Bounds, indices);
                    _subBounds[(job.Item, sub)] = part;
                }

                if (part.indices != null && part.indices.Length == 0) continue;
                parts.Add((item, part.indices, part.bounds));
            }

            return parts;
        }

        /// <summary>ルートから見た空間のレイが、最初に当たる面の位置。</summary>
        public bool Raycast(Ray ray, out Vector3 point)
        {
            point = default;
            var best = float.MaxValue;
            foreach (var item in _items)
            {
                if (item.Vertices == null || !item.Bounds.IntersectRay(ray)) continue;
                item.Triangles ??= item.Mesh.triangles;
                var v = item.Vertices;
                var t = item.Triangles;
                for (var i = 0; i + 2 < t.Length; i += 3)
                {
                    if (RayTriangle(ray, v[t[i]], v[t[i + 1]], v[t[i + 2]], out var d) && d < best) best = d;
                }
            }

            if (best == float.MaxValue) return false;
            point = ray.GetPoint(best);
            return true;
        }

        // Möller–Trumbore(裏面にも当てる)
        private static bool RayTriangle(Ray ray, Vector3 a, Vector3 b, Vector3 c, out float distance)
        {
            distance = 0f;
            var e1 = b - a;
            var e2 = c - a;
            var p = Vector3.Cross(ray.direction, e2);
            var det = Vector3.Dot(e1, p);
            if (Mathf.Abs(det) < 1e-12f) return false;
            var inv = 1f / det;
            var s = ray.origin - a;
            var u = Vector3.Dot(s, p) * inv;
            if (u < 0f || u > 1f) return false;
            var q = Vector3.Cross(s, e1);
            var v = Vector3.Dot(ray.direction, q) * inv;
            if (v < 0f || u + v > 1f) return false;
            distance = Vector3.Dot(e2, q) * inv;
            return distance > 1e-5f;
        }

        // ------------------------------------------------------------------ 塗り替え

        /// <summary>
        /// どのスロットのどのプロパティを、どのコンポーネントで塗り替えるかを決める(ビルドと同じ当て方)。
        /// マテリアル指定は、アバター内でそのマテリアルを使うすべてのスロット。Renderer 指定は、その Renderer のスロット。
        /// 同じスロット・プロパティに複数のコンポーネントが当たるときは、上から順に重ねる。
        /// </summary>
        public void Plan(IReadOnlyList<SpoitableColorChanger> components, IReadOnlyList<ComponentConfig> configs)
        {
            _jobs.Clear();
            _slotComponents.Clear();
            _subBounds.Clear();
            for (var c = 0; c < components.Count; c++)
            {
                var component = components[c];
                var config = configs[c];
                if (component == null || config == null || config.Preset == null) continue;
                var edited = component == Edited;
                // プレビューを切っているコンポーネントは、シーンの見た目に合わせて塗らない(編集中のものは候補なので塗る)
                if (!edited && !config.PreviewEnabled) continue;

                foreach (var (item, slot) in TargetsOf(component, config))
                {
                    var material = _items[item].Materials[slot];
                    if (material == null) continue;
                    _slotComponents.Add((item, slot, component));
                    foreach (var prop in config.TextureProperties)
                    {
                        if (!material.HasTexture(prop)) continue;
                        var original = material.GetTexture(prop);
                        var stacked = _jobs.Exists(j => j.Item == item && j.Slot == slot && j.Property == prop);
                        if (!stacked && original == null) continue;
                        _jobs.Add(new Job
                        {
                            Item = item, Slot = slot, Property = prop, Component = component, Edited = edited,
                            Original = original,
                        });
                    }
                }
            }
        }

        private IEnumerable<(int item, int slot)> TargetsOf(SpoitableColorChanger component, ComponentConfig config)
        {
            if (config.TargetMode == TargetMode.Material)
            {
                if (config.TargetMaterial == null) yield break;
                for (var i = 0; i < _items.Count; i++)
                {
                    var materials = _items[i].Materials;
                    for (var s = 0; s < materials.Length; s++)
                    {
                        if (materials[s] == config.TargetMaterial) yield return (i, s);
                    }
                }

                yield break;
            }

            var renderer = config.TargetRenderer != null ? config.TargetRenderer : component.GetComponent<Renderer>();
            if (renderer == null || !renderer.transform.IsChildOf(Root)) yield break;
            var index = _items.FindIndex(x => x.Renderer == renderer);
            if (index < 0) yield break;
            foreach (var s in RecolorPass.TargetSlots(config.MaterialSlot, _items[index].Materials.Length))
            {
                yield return (index, s);
            }
        }

        /// <summary>編集中のコンポーネントが塗り替えるスロットがあるか。</summary>
        public bool HasEditedTargets => _jobs.Exists(j => j.Edited);

        /// <summary>
        /// 候補ごとのマテリアルを用意する。candidates[i] は i 番目の候補での、コンポーネントごとの設定
        /// (塗らないものは null か含めない)。候補で変わらないコンポーネントは、どの候補にも同じ設定を渡す
        /// (同じ設定なら同じテクスチャを共有する)。overrides はコンポーネントごとのマテリアルの上書きで、
        /// 候補では変えない(プレビュー・ビルドと同じく、複製したマテリアルに重ねる順で当てる)。
        /// 変わらなかったテクスチャとマテリアルは使い回し、使わなくなったものは破棄する。
        /// </summary>
        public void SetCandidates(IReadOnlyList<IReadOnlyDictionary<SpoitableColorChanger, RecolorSettings>> candidates,
            IReadOnlyDictionary<SpoitableColorChanger, MaterialOverridesConfig> overrides)
        {
            _usedTextures.Clear();
            _usedClones.Clear();
            var jobsBySlot = _jobs.GroupBy(j => (j.Item, j.Slot)).ToDictionary(g => g.Key, g => g.ToList());
            var slots = jobsBySlot.Keys.ToList();
            // テクスチャのないスロットでも、上書きがあれば複製する(プレビュー・ビルドと同じ条件)
            var overridesBySlot = new Dictionary<(int, int), List<MaterialOverridesConfig>>();
            foreach (var (item, slot, component) in _slotComponents)
            {
                if (overrides == null || !overrides.TryGetValue(component, out var o) || o == null || o.IsEmpty) continue;
                if (!overridesBySlot.TryGetValue((item, slot), out var list))
                {
                    list = new List<MaterialOverridesConfig>();
                    overridesBySlot[(item, slot)] = list;
                    if (!jobsBySlot.ContainsKey((item, slot))) slots.Add((item, slot));
                }

                list.Add(o);
            }

            var result = new Material[candidates.Count][][];
            for (var candidate = 0; candidate < candidates.Count; candidate++)
            {
                var materials = new Material[_items.Count][];
                foreach (var key in slots)
                {
                    var current = new Dictionary<string, Texture>();
                    if (jobsBySlot.TryGetValue(key, out var group))
                    {
                        foreach (var job in group)
                        {
                            candidates[candidate].TryGetValue(job.Component, out var settings);
                            if (settings == null || settings.IsNoop) continue;

                            var source = current.TryGetValue(job.Property, out var previous) ? previous : job.Original;
                            if (source == null) continue;
                            current[job.Property] = TextureFor(source, settings, PositionsOf(job, settings));
                        }
                    }

                    overridesBySlot.TryGetValue(key, out var slotOverrides);
                    if (current.Count == 0 && slotOverrides == null) continue;
                    var (item, slot) = key;
                    var original = _items[item].Materials[slot];
                    materials[item] ??= (Material[])_items[item].Materials.Clone();
                    materials[item][slot] = CloneFor(original, current, slotOverrides);
                }

                result[candidate] = materials;
            }

            _candidateMaterials = result;

            // 使わなくなったものを片付ける(マテリアルが先。テクスチャを参照しているため)
            foreach (var key in _clones.Keys.Where(k => !_usedClones.Contains(k)).ToList())
            {
                if (_clones[key] != null) Object.DestroyImmediate(_clones[key]);
                _clones.Remove(key);
            }

            foreach (var key in _textures.Keys.Where(k => !_usedTextures.Contains(k)).ToList())
            {
                ReleaseTexture(_textures[key]);
                _textures.Remove(key);
            }
        }

        private Texture PositionsOf(Job job, RecolorSettings settings)
        {
            if (!settings.NeedsPositions || job.Original == null) return null;
            try
            {
                return PositionMap.Get(job.Component, job.Original);
            }
            catch (Exception e)
            {
                if (!_warnedPositions) Debug.LogException(e);
                _warnedPositions = true;
                return null;
            }
        }

        private RenderTexture TextureFor(Texture source, RecolorSettings settings, Texture positions)
        {
            var key = new TextureKey(source, settings, positions);
            _usedTextures.Add(key);
            if (_textures.TryGetValue(key, out var rt) && rt != null) return rt;
            rt = RenderReduced(source, settings, positions);
            _textures[key] = rt;
            return rt;
        }

        /// <summary>source を元の解像度で塗り替えてから、長い辺が ReducedSize 前後になるまで半分ずつ縮める。</summary>
        private static RenderTexture RenderReduced(Texture source, RecolorSettings settings, Texture positions)
        {
            var srgb = RecolorCore.IsSrgb(source);
            var longest = Mathf.Max(source.width, source.height);
            var divisor = longest <= ReducedSize / 2 ? 1 : longest / 2 > ReducedSize ? 4 : 2;
            var width = Mathf.Max(1, source.width / divisor);
            var height = Mathf.Max(1, source.height / divisor);

            var full = RenderTexture.GetTemporary(new RenderTextureDescriptor(source.width, source.height,
                RenderTextureFormat.ARGB32, 0) { sRGB = srgb, msaaSamples = 1 });
            full.filterMode = FilterMode.Bilinear;
            var temps = new List<RenderTexture>();
            var previous = RenderTexture.active;
            RenderTexture dest = null;
            try
            {
                RecolorCore.Render(source, settings, full, positions);

                dest = new RenderTexture(new RenderTextureDescriptor(width, height, RenderTextureFormat.ARGB32, 0)
                {
                    sRGB = srgb, useMipMap = true, autoGenerateMips = true, msaaSamples = 1,
                })
                {
                    name = source.name + " (比較)",
                    hideFlags = HideFlags.HideAndDontSave,
                    wrapModeU = source.wrapModeU,
                    wrapModeV = source.wrapModeV,
                    filterMode = FilterMode.Trilinear,
                    anisoLevel = Mathf.Max(1, source.anisoLevel),
                };
                dest.Create();

                // 一度に大きく縮めると間引きになって荒れるので、半分ずつ縮める
                var current = full;
                while (current.width / 2 >= width && current.height / 2 >= height &&
                       (current.width > width || current.height > height))
                {
                    var half = RenderTexture.GetTemporary(new RenderTextureDescriptor(current.width / 2,
                        current.height / 2, RenderTextureFormat.ARGB32, 0) { sRGB = srgb, msaaSamples = 1 });
                    half.filterMode = FilterMode.Bilinear;
                    temps.Add(half);
                    Graphics.Blit(current, half);
                    current = half;
                }

                Graphics.Blit(current, dest);
                return dest;
            }
            catch
            {
                ReleaseTexture(dest);
                throw;
            }
            finally
            {
                RenderTexture.active = previous;
                RenderTexture.ReleaseTemporary(full);
                foreach (var t in temps) RenderTexture.ReleaseTemporary(t);
            }
        }

        private Material CloneFor(Material original, Dictionary<string, Texture> textures,
            List<MaterialOverridesConfig> overrides)
        {
            // 上書きの値もキーに入れる(入れないと、上書きを変えても前の複製を使い回してしまう)
            var key = original.GetInstanceID() + "|" +
                      string.Join("|", textures.OrderBy(t => t.Key, StringComparer.Ordinal)
                          .Select(t => t.Key + "=" + t.Value.GetInstanceID())) +
                      (overrides != null ? "|#" + string.Join("|#", overrides.Select(o => o.Key)) : "");
            _usedClones.Add(key);
            if (_clones.TryGetValue(key, out var clone) && clone != null) return clone;
            clone = new Material(original) { name = original.name + " (比較)", hideFlags = HideFlags.HideAndDontSave };
            foreach (var t in textures) clone.SetTexture(t.Key, t.Value);
            if (overrides != null) ShaderAdapters.ApplyOverrides(clone, overrides);
            _clones[key] = clone;
            return clone;
        }

        private static void ReleaseTexture(RenderTexture rt)
        {
            if (rt == null) return;
            rt.Release();
            Object.DestroyImmediate(rt);
        }

        // ------------------------------------------------------------------ 描画

        private PreviewRenderUtility Pru
        {
            get
            {
                if (_pru != null) return _pru;
                _pru = new PreviewRenderUtility();
                _pru.camera.fieldOfView = CompareOrbit.FieldOfView;
                _pru.camera.clearFlags = CameraClearFlags.SolidColor;
                return _pru;
            }
        }

        private Material GrayMaterial
        {
            get
            {
                if (_gray != null) return _gray;
                var shader = Shader.Find(GrayShaderName);
                if (shader == null) throw new InvalidOperationException($"[SpoitableColorChanger] シェーダー {GrayShaderName} が見つかりません。");
                _gray = new Material(shader) { hideFlags = HideFlags.HideAndDontSave };
                return _gray;
            }
        }

        /// <summary>
        /// candidate 番目の候補を light で照らして target に描く。カメラは orbit、背景は background。
        /// gray なら描いたあとに白黒(OKLab の L)にする。target の大きさで描く(内部では 2 倍で描いて縮める)。
        /// target は linear の値を持つ(PreviewRenderUtility と同じ)ので、表示するときは GL.sRGBWrite を立てて描く。
        /// </summary>
        public void Render(int candidate, CompareLight light, CompareOrbit orbit, RenderTexture target, bool gray,
            Color background)
        {
            var pru = Pru;
            var cam = pru.camera;
            var rotation = orbit.Rotation;
            var position = orbit.Position;
            cam.transform.SetPositionAndRotation(position, rotation);
            cam.fieldOfView = CompareOrbit.FieldOfView;
            cam.clearFlags = CameraClearFlags.SolidColor;
            cam.backgroundColor = background;

            // 寄ったときに形が欠けないよう、描くものの範囲に合わせて手前と奥を決める
            var sceneRadius = Mathf.Max(_drawBounds.extents.magnitude, 0.01f);
            var toCenter = Vector3.Distance(position, _drawBounds.center);
            var near = Mathf.Max(toCenter - sceneRadius, orbit.distance * 0.02f, 0.0005f);
            cam.nearClipPlane = near;
            cam.farClipPlane = Mathf.Max(toCenter + sceneRadius * 1.05f + 0.01f, near * 2f);

            // ライトはカメラから見て左上の前から当てる(どの向きから見ても同じように照らす)
            var key = pru.lights[0];
            key.type = LightType.Directional;
            key.color = light.color;
            key.intensity = light.intensity;
            key.transform.rotation = rotation * Quaternion.Euler(30f, 25f, 0f);
            pru.lights[1].intensity = 0f;
            pru.ambientColor = light.ambient;

            var materials = _candidateMaterials != null && candidate >= 0 && candidate < _candidateMaterials.Length
                ? _candidateMaterials[candidate]
                : null;
            // 縁のギザギザを抑えるため、2 倍の大きさで描いてから縮める(BeginPreview は渡した大きさ × pixelsPerPoint で描く)
            var size = target.width * 2f / EditorGUIUtility.pixelsPerPoint;
            pru.BeginPreview(new Rect(0f, 0f, size, size), GUIStyle.none);
            Texture result;
            try
            {
                for (var i = 0; i < _items.Count; i++)
                {
                    var item = _items[i];
                    var list = materials?[i] ?? item.Materials;
                    var last = item.Mesh.subMeshCount - 1;
                    for (var s = 0; s < list.Length; s++)
                    {
                        // マテリアルがサブメッシュより多いと、余ったマテリアルは最後のサブメッシュを描く(Renderer と同じ)
                        if (list[s] != null) pru.DrawMesh(item.Mesh, item.Matrix, list[s], Mathf.Min(s, last));
                    }
                }

                pru.Render(false, false);
            }
            finally
            {
                result = pru.EndPreview();
            }

            var previous = RenderTexture.active;
            if (gray) Graphics.Blit(result, target, GrayMaterial);
            else Graphics.Blit(result, target);
            RenderTexture.active = previous;
            Cold = false;
        }

        public void Dispose()
        {
            _pru?.Cleanup();
            _pru = null;
            foreach (var clone in _clones.Values)
            {
                if (clone != null) Object.DestroyImmediate(clone);
            }

            _clones.Clear();
            foreach (var rt in _textures.Values) ReleaseTexture(rt);
            _textures.Clear();
            foreach (var item in _items)
            {
                if (item.OwnsMesh && item.Mesh != null) Object.DestroyImmediate(item.Mesh);
            }

            _items.Clear();
            _jobs.Clear();
            _slotComponents.Clear();
            _candidateMaterials = null;
            if (_gray != null) Object.DestroyImmediate(_gray);
            _gray = null;
        }
    }
}
