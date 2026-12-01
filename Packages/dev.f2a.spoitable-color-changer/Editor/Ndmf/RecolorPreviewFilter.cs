using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading.Tasks;
using nadena.dev.ndmf.preview;
using UnityEngine;

namespace faketuna.spoitable_color_changer.editor
{
    /// <summary>
    /// NDMF のプレビュー。表示用のマテリアル複製を作り、再配色コアの RenderTexture を差し込む。
    /// RenderTexture は (元テクスチャ, 設定) ごとに共有するので、同じマテリアルを使う Renderer が
    /// 複数あっても描くのは 1 回で済む。
    /// </summary>
    internal sealed class RecolorPreviewFilter : IRenderFilter
    {
        internal static readonly TogglablePreviewNode EnableNode = TogglablePreviewNode.Create(
            () => "Spoitable Color Changer",
            qualifiedName: "faketuna.spoitable-color-changer/Recolor",
            initialState: true
        );

        /// <summary>
        /// 「素の状態」で表示する(明るさだけのテクスチャ + 中立の値にしたマテリアル)。素材の問題か色の設定の問題かを
        /// 切り分けるための表示で、ビルドには関係しない。
        /// </summary>
        internal static readonly PublishedValue<bool> NeutralPreview =
            new PublishedValue<bool>(false, "SpoitableColorChanger/NeutralPreview");

        public IEnumerable<TogglablePreviewNode> GetPreviewControlNodes()
        {
            yield return EnableNode;
        }

        public bool IsEnabled(ComputeContext context)
        {
            return context.Observe(EnableNode.IsEnabled);
        }

        public ImmutableList<RenderGroup> GetTargetGroups(ComputeContext context)
        {
            var byRenderer = new Dictionary<Renderer, List<SpoitableColorChanger>>();
            var order = new List<Renderer>();

            void Add(Renderer renderer, SpoitableColorChanger component)
            {
                if (!byRenderer.TryGetValue(renderer, out var list))
                {
                    list = new List<SpoitableColorChanger>();
                    byRenderer[renderer] = list;
                    order.Add(renderer);
                }

                if (!list.Contains(component)) list.Add(component);
            }

            foreach (var root in context.GetAvatarRoots())
            {
                if (!context.ActiveInHierarchy(root)) continue;

                Renderer[] avatarRenderers = null;
                foreach (var component in context.GetComponentsInChildren<SpoitableColorChanger>(root, true))
                {
                    var mode = context.Observe(component, c => c.targetMode);
                    if (mode == TargetMode.Material)
                    {
                        var material = context.Observe(component, c => c.targetMaterial);
                        if (material == null) continue;

                        avatarRenderers ??= context.GetComponentsInChildren<Renderer>(root, true)
                            .Where(TargetResolver.IsSupported)
                            .ToArray();
                        foreach (var renderer in avatarRenderers)
                        {
                            var materials = context.Observe(renderer, r => r.sharedMaterials,
                                (a, b) => a.SequenceEqual(b));
                            if (materials.Contains(material)) Add(renderer, component);
                        }
                    }
                    else
                    {
                        var renderer = context.Observe(component, c => c.targetRenderer);
                        if (renderer == null) renderer = context.GetComponent<Renderer>(component.gameObject);
                        if (renderer == null || !TargetResolver.IsSupported(renderer)) continue;
                        // ビルドと同じく、アバターの外の Renderer は対象にしない
                        if (!renderer.transform.IsChildOf(root.transform)) continue;
                        Add(renderer, component);
                    }
                }
            }

            return order
                .Select(r => RenderGroup.For(r).WithData(byRenderer[r].ToImmutableList(), SameComponents))
                .ToImmutableList();
        }

        private static bool SameComponents(ImmutableList<SpoitableColorChanger> a, ImmutableList<SpoitableColorChanger> b)
        {
            return a.SequenceEqual(b);
        }

        public Task<IRenderFilterNode> Instantiate(RenderGroup group, IEnumerable<(Renderer, Renderer)> proxyPairs,
            ComputeContext context)
        {
            var components = group.GetData<ImmutableList<SpoitableColorChanger>>();
            var (_, proxy) = proxyPairs.First();

            var node = new Node(components);
            try
            {
                node.Build(proxy, context);
            }
            catch
            {
                // 返さなかったノードは NDMF が Dispose しないので、ここで片付ける
                node.Dispose();
                throw;
            }

            return Task.FromResult<IRenderFilterNode>(node);
        }

        /// <summary>1 枚のテクスチャを再配色する単位。</summary>
        private sealed class Job
        {
            public int Slot;
            public string Property;
            public Texture Source;          // 元のテクスチャ(前のジョブの出力なら null)
            public int SourceJob = -1;      // 同じスロット・プロパティに重ねる場合、前のジョブの番号
            public RecolorSettings Settings;
            public Texture Positions;       // モデル上のグラデーションマスクの位置マップ(要らなければ null)
            public Texture AcquiredFrom;    // Target を描いたときの入力
            public RenderTexture Target;    // SharedRenderCache から借りたもの
        }

        /// <summary>
        /// 複製するスロット 1 つ。テクスチャのジョブがあるか、マテリアルの上書きがあるスロットを複製する
        /// (ビルドと同じ条件。上書きだけのスロットも複製しないと、プレビューとビルドの見た目が食い違う)。
        /// </summary>
        private sealed class SlotPlan
        {
            public int Slot;
            public Material BaseMaterial;   // 複製元のマテリアル
            public int BaseMaterialCrc;     // 複製元のプロパティが変わったら複製し直すため
            public readonly List<MaterialOverridesConfig> Overrides = new List<MaterialOverridesConfig>(); // 重ねる順

            public bool SameAs(SlotPlan other)
            {
                return other != null && Slot == other.Slot && BaseMaterial == other.BaseMaterial &&
                       BaseMaterialCrc == other.BaseMaterialCrc && Overrides.SequenceEqual(other.Overrides);
            }
        }

        private sealed class Plan
        {
            public readonly List<Job> Jobs = new List<Job>();
            public readonly List<SlotPlan> Slots = new List<SlotPlan>();

            public SlotPlan SlotOf(int slot)
            {
                return Slots.Find(s => s.Slot == slot);
            }
        }

        /// <summary>「素の状態」のテクスチャ: 元の明るさ(OKLab の L)をそのまま灰色にする設定。</summary>
        private static RecolorSettings s_neutralSettings;

        private static RecolorSettings NeutralSettings
        {
            get
            {
                if (s_neutralSettings != null) return s_neutralSettings;
                var preset = ScriptableObject.CreateInstance<SpoitableColorPreset>();
                try
                {
                    preset.rangeMode = LuminanceRangeMode.Manual;
                    preset.blackPoint = 0f;
                    preset.whitePoint = 1f;
                    preset.rangeCurve = LuminanceRangeCurve.Clip;
                    preset.midtone = 0f;
                    // バーは線形の色空間で補間されるので、灰色の OKLab の L(線形の値の 3 乗根)が元の L と同じに
                    // なるよう、線形の値が t³ になる灰色を並べる
                    var layer = new ColorLayer { name = "neutral" };
                    var count = SpoitableColorPreset.MaxStops;
                    for (var i = 0; i < count; i++)
                    {
                        var t = (float)i / (count - 1);
                        var gray = Mathf.LinearToGammaSpace(t * t * t);
                        layer.stops.Add(new ColorStop(t, new Color(gray, gray, gray, 1f)));
                    }

                    preset.layers.Add(layer);
                    s_neutralSettings = RecolorSettings.Create(PresetConfig.Capture(preset), null);
                }
                finally
                {
                    Object.DestroyImmediate(preset);
                }

                return s_neutralSettings;
            }
        }

        private sealed class Node : IRenderFilterNode
        {
            private readonly ImmutableList<SpoitableColorChanger> _components;
            private readonly List<Job> _jobs = new List<Job>();
            private List<SlotPlan> _slots = new List<SlotPlan>();
            private readonly Dictionary<int, Material> _replacements = new Dictionary<int, Material>();
            private readonly HashSet<Material> _ownMaterials = new HashSet<Material>();

            public RenderAspects WhatChanged { get; private set; } = RenderAspects.Material | RenderAspects.Texture;

            public Node(ImmutableList<SpoitableColorChanger> components)
            {
                _components = components;
            }

            /// <summary>現在の設定からジョブとスロットを組み立てる。ComputeContext への Observe もここで行う。</summary>
            private Plan MakePlan(Renderer proxy, ComputeContext context)
            {
                var plan = new Plan();
                var materials = proxy.sharedMaterials;

                // マスクエディタで塗るたびに描き直す
                context.Observe(PaintSession.Version);
                var neutral = context.Observe(NeutralPreview);

                foreach (var component in _components)
                {
                    if (component == null) continue;

                    var config = context.Observe(component, ComponentConfig.Capture, ComponentConfig.AreEqual);
                    if (config == null || !config.PreviewEnabled || config.Preset == null) continue;

                    var presetConfig = context.Observe(config.Preset, PresetConfig.Capture, PresetConfig.AreEqual);
                    // 素の状態では、どのプリセットでも明るさだけの灰色と中立のマテリアルにする
                    var settings = neutral ? NeutralSettings : RecolorSettings.Create(presetConfig, config);
                    var recolor = settings != null && !settings.IsNoop;
                    var overrides = neutral ? MaterialOverridesConfig.NeutralAll : presetConfig.Overrides;
                    if (!recolor && overrides.IsEmpty) continue;

                    for (var slot = 0; slot < materials.Length; slot++)
                    {
                        var baseMaterial = BaseMaterialFor(slot, materials, plan);
                        if (baseMaterial == null || !Targets(config, slot, baseMaterial)) continue;

                        // 元のマテリアルの変更(テクスチャの差し替えや色の変更など)にも追従する
                        var crc = context.Observe(baseMaterial, m => m.ComputeCRC());
                        var jobsBefore = plan.Jobs.Count;

                        if (recolor) AddJobs(plan, component, config, settings, slot, baseMaterial, neutral);

                        var slotPlan = plan.SlotOf(slot);
                        if (slotPlan == null && (plan.Jobs.Count > jobsBefore || !overrides.IsEmpty))
                        {
                            slotPlan = new SlotPlan { Slot = slot, BaseMaterial = baseMaterial, BaseMaterialCrc = crc };
                            plan.Slots.Add(slotPlan);
                        }

                        // 素の状態の中立化は 1 回で足りる
                        if (slotPlan != null && !overrides.IsEmpty && !(neutral && slotPlan.Overrides.Count > 0))
                        {
                            slotPlan.Overrides.Add(overrides);
                        }
                    }
                }

                return plan;
            }

            private static void AddJobs(Plan plan, SpoitableColorChanger component, ComponentConfig config,
                RecolorSettings settings, int slot, Material baseMaterial, bool neutral)
            {
                var jobs = plan.Jobs;
                foreach (var prop in config.TextureProperties)
                {
                    if (!baseMaterial.HasTexture(prop)) continue;

                    var previous = jobs.FindLastIndex(j => j.Slot == slot && j.Property == prop);
                    // 素の状態では重ねがけせず、元のテクスチャの明るさを 1 回だけ灰色にする
                    if (neutral && previous >= 0) continue;
                    var original = baseMaterial.GetTexture(prop);
                    var source = previous >= 0 ? null : original;
                    if (previous < 0 && source == null) continue;

                    // 位置マップは元のテクスチャの UV の並びで求める(重ねがけでも同じ)。キャッシュされるので、
                    // 塗るたびの Refresh でもメッシュの形を焼き直さない
                    Texture positions = null;
                    if (settings.NeedsPositions && original != null)
                    {
                        try
                        {
                            positions = PositionMap.Get(component, original);
                        }
                        catch (System.Exception e)
                        {
                            Debug.LogException(e);
                        }
                    }

                    jobs.Add(new Job
                    {
                        Slot = slot,
                        Property = prop,
                        Source = source,
                        SourceJob = previous,
                        Settings = settings,
                        Positions = positions,
                    });
                }
            }

            private static bool Targets(ComponentConfig config, int slot, Material baseMaterial)
            {
                if (config.TargetMode == TargetMode.Material)
                {
                    return config.TargetMaterial != null && baseMaterial == config.TargetMaterial;
                }

                return config.MaterialSlot < 0 || config.MaterialSlot == slot;
            }

            private Material BaseMaterialFor(int slot, Material[] proxyMaterials, Plan plan)
            {
                var planned = plan.SlotOf(slot);
                if (planned != null) return planned.BaseMaterial;

                var material = proxyMaterials[slot];
                // proxy に自分の複製が残っていた場合は、記録してある複製元を使う
                if (material != null && _ownMaterials.Contains(material))
                {
                    return _slots.Find(s => s.Slot == slot)?.BaseMaterial;
                }

                return material;
            }

            public void Build(Renderer proxy, ComputeContext context)
            {
                var plan = MakePlan(proxy, context);

                foreach (var slot in plan.Slots)
                {
                    var material = new Material(slot.BaseMaterial)
                    {
                        name = slot.BaseMaterial.name + " (Spoitable)",
                        hideFlags = HideFlags.DontSave,
                    };
                    _replacements[slot.Slot] = material;
                    _ownMaterials.Add(material);
                }

                foreach (var job in plan.Jobs)
                {
                    var source = SourceOf(job, _jobs);
                    job.Target = SharedRenderCache.Acquire(source, job.Settings, job.Positions);
                    job.AcquiredFrom = source;
                    _jobs.Add(job);
                    _replacements[job.Slot].SetTexture(job.Property, job.Target);
                }

                // ビルド・比較と同じ処理で当てる(重ねる順に。同じ項目は後のコンポーネントが勝つ)
                foreach (var slot in plan.Slots) ShaderAdapters.ApplyOverrides(_replacements[slot.Slot], slot.Overrides);

                _slots = plan.Slots;
                WhatChanged = RenderAspects.Material | RenderAspects.Texture;
            }

            private static Texture SourceOf(Job job, List<Job> jobs)
            {
                return job.SourceJob >= 0 ? jobs[job.SourceJob].Target : job.Source;
            }

            public Task<IRenderFilterNode> Refresh(IEnumerable<(Renderer, Renderer)> proxyPairs,
                ComputeContext context, RenderAspects updatedAspects)
            {
                // 上流でマテリアルかテクスチャが変わったら、複製し直す
                if ((updatedAspects & (RenderAspects.Material | RenderAspects.Texture)) != 0)
                {
                    return Task.FromResult<IRenderFilterNode>(null);
                }

                var (_, proxy) = proxyPairs.First();
                var plan = MakePlan(proxy, context);
                // 複製元・上書きが変わったら作り直す(上書きを外したときに、元の値へ戻す手間を省く)
                if (!SameStructure(plan))
                {
                    return Task.FromResult<IRenderFilterNode>(null);
                }

                var changed = false;
                for (var i = 0; i < _jobs.Count; i++)
                {
                    var job = _jobs[i];
                    var source = SourceOf(job, _jobs); // 前のジョブはこのループで更新済み
                    var settings = plan.Jobs[i].Settings;
                    var positions = plan.Jobs[i].Positions;
                    if (job.Settings.Equals(settings) && ReferenceEquals(source, job.AcquiredFrom) &&
                        ReferenceEquals(positions, job.Positions))
                    {
                        continue;
                    }

                    try
                    {
                        var target = SharedRenderCache.Acquire(source, settings, positions);
                        SharedRenderCache.Release(job.Target);
                        job.Target = target;
                        job.AcquiredFrom = source;
                        job.Settings = settings;
                        job.Positions = positions;
                        _replacements[job.Slot].SetTexture(job.Property, target);
                        changed = true;
                    }
                    catch (System.Exception e)
                    {
                        Debug.LogException(e);
                    }
                }

                // テクスチャを差し替えたら、上書きを当て直す(上書きで外したテクスチャを戻さないよう、ビルドと同じく上書きを最後にする)
                if (changed)
                {
                    foreach (var slot in _slots) ShaderAdapters.ApplyOverrides(_replacements[slot.Slot], slot.Overrides);
                }

                WhatChanged = changed ? RenderAspects.Texture : 0;
                return Task.FromResult<IRenderFilterNode>(this);
            }

            private bool SameStructure(Plan plan)
            {
                if (plan.Jobs.Count != _jobs.Count || plan.Slots.Count != _slots.Count) return false;
                for (var i = 0; i < plan.Slots.Count; i++)
                {
                    if (!plan.Slots[i].SameAs(_slots[i])) return false;
                }

                for (var i = 0; i < plan.Jobs.Count; i++)
                {
                    var a = plan.Jobs[i];
                    var b = _jobs[i];
                    if (a.Slot != b.Slot || a.Property != b.Property || a.Source != b.Source ||
                        a.SourceJob != b.SourceJob)
                    {
                        return false;
                    }
                }

                return true;
            }

            public void OnFrame(Renderer original, Renderer proxy)
            {
                if (proxy == null || _replacements.Count == 0) return;

                var materials = proxy.sharedMaterials;
                var dirty = false;
                foreach (var kv in _replacements)
                {
                    if (kv.Key >= materials.Length || materials[kv.Key] == kv.Value) continue;
                    materials[kv.Key] = kv.Value;
                    dirty = true;
                }

                if (dirty) proxy.sharedMaterials = materials;
            }

            public void Dispose()
            {
                foreach (var job in _jobs) SharedRenderCache.Release(job.Target);
                foreach (var material in _ownMaterials)
                {
                    if (material != null) Object.DestroyImmediate(material);
                }

                _jobs.Clear();
                _slots = new List<SlotPlan>();
                _ownMaterials.Clear();
                _replacements.Clear();
            }
        }
    }
}
