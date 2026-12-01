using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

namespace faketuna.spoitable_color_changer.editor
{
    /// <summary>マテリアルの 1 項目の今の状態(検出の結果)。</summary>
    internal sealed class MaterialItemState
    {
        public MaterialItem Item;
        public string Property;

        /// <summary>その項目を有効にするプロパティ(影なら「影を使う」)がオン。オフなら色には効いていない。</summary>
        public bool Active;

        /// <summary>今の値(テクスチャは x = 1 で設定あり)。</summary>
        public Vector4 Current;

        /// <summary>中立の値(上書きできる項目だけ)。</summary>
        public Vector4 Neutral;

        public bool IsNeutral;

        /// <summary>色を変えているときの説明。変えていなければ null。</summary>
        public string Warning;
    }

    /// <summary>
    /// シェーダーごとの違いを閉じ込める窓口。意味の単位の項目(MaterialItems)を、そのシェーダーのプロパティに読み書きする。
    /// ほかの場所にはシェーダー固有の名前を書かない。
    /// </summary>
    internal interface IShaderAdapter
    {
        string Name { get; }

        /// <summary>このシェーダーを担当できるか。</summary>
        bool CanHandle(Material material);

        /// <summary>このマテリアルで使える項目(シェーダーにプロパティがあるもの)。</summary>
        IReadOnlyList<string> Capabilities(Material material);

        /// <summary>
        /// 項目ごとの今の状態。recoloredProperties は塗り替えるテクスチャのプロパティ(塗り替えから漏れている
        /// テクスチャを知らせるのに使う)。
        /// </summary>
        IReadOnlyList<MaterialItemState> Inspect(Material material, ICollection<string> recoloredProperties);

        /// <summary>項目の中立の値。上書きできない項目なら false。</summary>
        bool TryGetNeutral(string item, out Vector4 value);

        /// <summary>上書きできる項目をすべて中立の値にする(「素の状態」のプレビュー用)。</summary>
        void Neutralize(Material material);

        /// <summary>上書きを当てる。当てられなかった項目(シェーダーにない・上書きできない)は skipped に足す。</summary>
        void Apply(Material material, MaterialOverridesConfig overrides, List<string> skipped);
    }

    /// <summary>
    /// 対応表(*.scc-shader.json)の中身。新しいシェーダーへの対応は、この形の JSON をプロジェクトに置くだけで足せる。
    /// </summary>
    [Serializable]
    internal sealed class ShaderTableData
    {
        public const string Format = "dev.f2a.spoitable-color-changer/shader-table";
        public const int Version = 1;

        public string format;
        public int version;
        public string name;

        /// <summary>マテリアルにこのプロパティがあれば担当する(なければ shaderNames で判定)。</summary>
        public string detectProperty;

        /// <summary>シェーダー名がこれらのどれかで始まれば担当する。</summary>
        public string[] shaderNames;

        public ShaderTableItem[] items;
    }

    [Serializable]
    internal sealed class ShaderTableItem
    {
        public string item;
        public string property;

        /// <summary>color / vector / float / toggle / texture。</summary>
        public string type;

        /// <summary>この値が 0 より大きいときだけ効く項目(影色なら「影を使う」)。空ならいつも効く。</summary>
        public string enabledBy;

        /// <summary>関係するテクスチャ(グラデーションマップ・アウトラインのテクスチャなど)。</summary>
        public string texture;

        /// <summary>色の RGB だけを上書きし、A はマテリアルのまま(メインカラーの A は透明度なので)。</summary>
        public bool rgbOnly;

        public bool detectOnly;
        public float[] neutral;
    }

    /// <summary>対応表で動くアダプター。</summary>
    internal sealed class TableShaderAdapter : IShaderAdapter
    {
        /// <summary>検出だけの色で「色が入っている」とみなす彩度(OKLCH の C)。</summary>
        private const float ChromaThreshold = 0.02f;

        private const float Tolerance = 0.002f;

        private sealed class Entry
        {
            public MaterialItem Item;
            public string Property;
            public MaterialValueKind Kind;
            public string EnabledBy;
            public string Texture;
            public bool RgbOnly;
            public bool DetectOnly;
            public bool HasNeutral;
            public Vector4 Neutral;
        }

        private readonly ShaderTableData _data;
        private readonly List<Entry> _entries = new List<Entry>();
        private readonly Dictionary<string, Entry> _byItem = new Dictionary<string, Entry>();

        public string Name => _data.name;

        public TableShaderAdapter(ShaderTableData data)
        {
            _data = data;
            foreach (var i in data.items ?? Array.Empty<ShaderTableItem>())
            {
                var item = MaterialItems.Find(i?.item);
                if (item == null || string.IsNullOrEmpty(i.property) || !TryParseKind(i.type, out var kind)) continue;
                var entry = new Entry
                {
                    Item = item,
                    Property = i.property,
                    Kind = kind,
                    EnabledBy = i.enabledBy,
                    Texture = i.texture,
                    RgbOnly = i.rgbOnly,
                    DetectOnly = i.detectOnly || item.DetectOnly,
                    HasNeutral = i.neutral != null && i.neutral.Length > 0,
                };
                if (entry.HasNeutral)
                {
                    var n = i.neutral;
                    entry.Neutral = new Vector4(n[0], n.Length > 1 ? n[1] : 0f, n.Length > 2 ? n[2] : 0f, n.Length > 3 ? n[3] : 0f);
                }

                if (_byItem.ContainsKey(item.Id)) continue; // 同じ項目は最初のものだけ
                _entries.Add(entry);
                _byItem[item.Id] = entry;
            }
        }

        private static bool TryParseKind(string type, out MaterialValueKind kind)
        {
            switch (type)
            {
                case "color": kind = MaterialValueKind.Color; return true;
                case "vector": kind = MaterialValueKind.Vector; return true;
                case "float": kind = MaterialValueKind.Float; return true;
                case "toggle": kind = MaterialValueKind.Toggle; return true;
                case "texture": kind = MaterialValueKind.Texture; return true;
                default: kind = default; return false;
            }
        }

        public bool CanHandle(Material material)
        {
            if (material == null || material.shader == null) return false;
            if (!string.IsNullOrEmpty(_data.detectProperty) && material.HasProperty(_data.detectProperty)) return true;
            var name = material.shader.name;
            return _data.shaderNames != null && _data.shaderNames.Any(n => !string.IsNullOrEmpty(n) &&
                                                                         name.StartsWith(n, StringComparison.Ordinal));
        }

        public IReadOnlyList<string> Capabilities(Material material)
        {
            return _entries.Where(e => Has(material, e.Property)).Select(e => e.Item.Id).ToList();
        }

        public bool TryGetNeutral(string item, out Vector4 value)
        {
            if (_byItem.TryGetValue(item, out var e) && !e.DetectOnly && e.HasNeutral)
            {
                value = e.Neutral;
                return true;
            }

            value = default;
            return false;
        }

        public IReadOnlyList<MaterialItemState> Inspect(Material material, ICollection<string> recoloredProperties)
        {
            var result = new List<MaterialItemState>();
            foreach (var e in _entries)
            {
                if (!Has(material, e.Property)) continue;
                var state = new MaterialItemState
                {
                    Item = e.Item,
                    Property = e.Property,
                    Active = IsActive(material, e),
                    Current = Read(material, e),
                    Neutral = e.Neutral,
                };

                if (e.DetectOnly)
                {
                    state.IsNeutral = true;
                    if (state.Active) state.Warning = DetectOnlyWarning(material, e, state.Current, recoloredProperties);
                    if (state.Warning != null) state.IsNeutral = false;
                }
                else
                {
                    state.IsNeutral = !e.HasNeutral || Same(e, state.Current, e.Neutral);
                    if (state.Active && !state.IsNeutral) state.Warning = OverridableWarning(material, e, state.Current);
                }

                result.Add(state);
            }

            return result;
        }

        private static string OverridableWarning(Material material, Entry e, Vector4 current)
        {
            switch (e.Kind)
            {
                case MaterialValueKind.Toggle:
                    return "有効になっている";
                case MaterialValueKind.Texture:
                    return "テクスチャが設定されている";
                case MaterialValueKind.Float when !string.IsNullOrEmpty(e.Texture) && Has(material, e.Texture) &&
                                                  material.GetTexture(e.Texture) == null:
                    // テクスチャがなくても、シェーダーは既定のテクスチャ(白など)をサンプルするので色は変わる
                    return "中立の値と違う(テクスチャは未設定だが、強さが効いている)";
                default:
                    return "中立の値と違う";
            }
        }

        private static string DetectOnlyWarning(Material material, Entry e, Vector4 current,
            ICollection<string> recoloredProperties)
        {
            var messages = new List<string>();
            if (e.Kind == MaterialValueKind.Color)
            {
                // HDR の色は明るさを除いてから色みを見る(1.7 倍の白を「色が入っている」としない)
                var max = Mathf.Max(current.x, Mathf.Max(current.y, current.z));
                var scale = max > 1f ? 1f / max : 1f;
                var chroma = ColorMath.Chroma(new ColorMath.Rgb(current.x * scale, current.y * scale, current.z * scale), out _);
                if (chroma >= ChromaThreshold) messages.Add("色が入っている");
            }

            if (!string.IsNullOrEmpty(e.Texture) && Has(material, e.Texture) && material.GetTexture(e.Texture) != null &&
                recoloredProperties != null && !recoloredProperties.Contains(e.Texture))
            {
                messages.Add($"テクスチャ({e.Texture})が塗り替えの対象外で、元の色のまま。塗り替えるプロパティに足すとそろう");
            }

            return messages.Count > 0 ? string.Join("。", messages) : null;
        }

        public void Neutralize(Material material)
        {
            foreach (var e in _entries)
            {
                if (e.DetectOnly || !e.HasNeutral || !Has(material, e.Property)) continue;
                Write(material, e, e.Neutral);
            }
        }

        public void Apply(Material material, MaterialOverridesConfig overrides, List<string> skipped)
        {
            if (overrides == null || overrides.IsEmpty) return;
            if (overrides.NeutralizeAll)
            {
                Neutralize(material);
                return;
            }

            foreach (var (item, value) in overrides.Items)
            {
                if (!_byItem.TryGetValue(item, out var e) || e.DetectOnly || !Has(material, e.Property))
                {
                    skipped?.Add(item);
                    continue;
                }

                Write(material, e, value);
            }
        }

        private static bool Has(Material material, string property)
        {
            return !string.IsNullOrEmpty(property) && material.HasProperty(property);
        }

        private static bool IsActive(Material material, Entry e)
        {
            // 有効にするプロパティがシェーダーになければ、いつも効いているとみなす
            if (string.IsNullOrEmpty(e.EnabledBy) || !material.HasProperty(e.EnabledBy)) return true;
            return ReadFloat(material, e.EnabledBy) > 0f;
        }

        private static Vector4 Read(Material material, Entry e)
        {
            switch (e.Kind)
            {
                case MaterialValueKind.Color:
                    return material.GetColor(e.Property);
                case MaterialValueKind.Vector:
                    return material.GetVector(e.Property);
                case MaterialValueKind.Texture:
                    return new Vector4(material.GetTexture(e.Property) != null ? 1f : 0f, 0f, 0f, 0f);
                default:
                    return new Vector4(ReadFloat(material, e.Property), 0f, 0f, 0f);
            }
        }

        private static float ReadFloat(Material material, string property)
        {
            var shader = material.shader;
            var index = shader.FindPropertyIndex(property);
            if (index >= 0 && shader.GetPropertyType(index) == ShaderPropertyType.Int) return material.GetInteger(property);
            return material.GetFloat(property);
        }

        private static void Write(Material material, Entry e, Vector4 value)
        {
            switch (e.Kind)
            {
                case MaterialValueKind.Color:
                    var color = new Color(value.x, value.y, value.z, value.w);
                    if (e.RgbOnly) color.a = material.GetColor(e.Property).a;
                    material.SetColor(e.Property, color);
                    break;
                case MaterialValueKind.Vector:
                    material.SetVector(e.Property, value);
                    break;
                case MaterialValueKind.Texture:
                    if (value.x < 0.5f) material.SetTexture(e.Property, null);
                    break;
                case MaterialValueKind.Toggle:
                    WriteFloat(material, e.Property, value.x >= 0.5f ? 1f : 0f);
                    break;
                default:
                    WriteFloat(material, e.Property, value.x);
                    break;
            }
        }

        private static void WriteFloat(Material material, string property, float value)
        {
            var shader = material.shader;
            var index = shader.FindPropertyIndex(property);
            if (index >= 0 && shader.GetPropertyType(index) == ShaderPropertyType.Int)
            {
                material.SetInteger(property, Mathf.RoundToInt(value));
            }
            else
            {
                material.SetFloat(property, value);
            }
        }

        private static bool Same(Entry e, Vector4 a, Vector4 b)
        {
            switch (e.Kind)
            {
                case MaterialValueKind.Toggle:
                case MaterialValueKind.Texture:
                    return a.x >= 0.5f == b.x >= 0.5f;
                case MaterialValueKind.Float:
                    return Mathf.Abs(a.x - b.x) <= Tolerance;
                case MaterialValueKind.Color when e.RgbOnly:
                    return Mathf.Abs(a.x - b.x) <= Tolerance && Mathf.Abs(a.y - b.y) <= Tolerance &&
                           Mathf.Abs(a.z - b.z) <= Tolerance;
                default:
                    return Mathf.Abs(a.x - b.x) <= Tolerance && Mathf.Abs(a.y - b.y) <= Tolerance &&
                           Mathf.Abs(a.z - b.z) <= Tolerance && Mathf.Abs(a.w - b.w) <= Tolerance;
            }
        }
    }

    /// <summary>対応表の読み込みと、マテリアルに合うアダプターの選び方。上書きを当てる処理の入口。</summary>
    internal static class ShaderAdapters
    {
        /// <summary>対応表のファイル名の終わり(拡張子 .json の前)。</summary>
        public const string TableSuffix = ".scc-shader";

        private static List<IShaderAdapter> s_adapters;

        [InitializeOnLoadMethod]
        private static void Init()
        {
            // 対応表を足したり書き換えたりしたら読み直す
            EditorApplication.projectChanged += () => s_adapters = null;
        }

        public static IReadOnlyList<IShaderAdapter> All
        {
            get
            {
                if (s_adapters == null) Load();
                return s_adapters;
            }
        }

        private static void Load()
        {
            s_adapters = new List<IShaderAdapter>();
            var paths = AssetDatabase.FindAssets("t:TextAsset")
                .Select(AssetDatabase.GUIDToAssetPath)
                .Where(p => p.EndsWith(TableSuffix + ".json", StringComparison.OrdinalIgnoreCase))
                .OrderBy(p => p, StringComparer.Ordinal);
            foreach (var path in paths)
            {
                var asset = AssetDatabase.LoadAssetAtPath<TextAsset>(path);
                if (asset == null) continue;
                try
                {
                    var data = JsonUtility.FromJson<ShaderTableData>(asset.text);
                    if (data == null || data.format != ShaderTableData.Format || data.version < 1 ||
                        data.version > ShaderTableData.Version)
                    {
                        Debug.LogWarning($"[SpoitableColorChanger] シェーダーの対応表として読めません: {path}", asset);
                        continue;
                    }

                    s_adapters.Add(new TableShaderAdapter(data));
                }
                catch (ArgumentException e)
                {
                    Debug.LogWarning($"[SpoitableColorChanger] シェーダーの対応表の JSON が壊れています: {path}\n{e.Message}", asset);
                }
            }
        }

        /// <summary>material を担当するアダプター。なければ null(マテリアルの上書きに未対応のシェーダー)。</summary>
        public static IShaderAdapter For(Material material)
        {
            if (material == null || material.shader == null) return null;
            foreach (var adapter in All)
            {
                if (adapter.CanHandle(material)) return adapter;
            }

            return null;
        }

        /// <summary>
        /// 複製したマテリアル clone に上書きを当てる(プレビュー・ビルド・比較の 3 か所が同じこれを呼ぶ)。
        /// 当てられなかった項目は skipped に足す。シェーダーが未対応なら何もせず false。
        /// </summary>
        public static bool ApplyOverrides(Material clone, MaterialOverridesConfig overrides, List<string> skipped = null)
        {
            if (clone == null || overrides == null || overrides.IsEmpty) return true;
            var adapter = For(clone);
            if (adapter == null)
            {
                if (skipped != null) skipped.AddRange(overrides.Items.Select(i => i.item));
                return false;
            }

            adapter.Apply(clone, overrides, skipped);
            return true;
        }

        /// <summary>
        /// 上書きの一覧(順に重ねる)を clone に当てる。同じ項目は後の上書きが勝つ。
        /// </summary>
        public static void ApplyOverrides(Material clone, IEnumerable<MaterialOverridesConfig> overrides)
        {
            foreach (var o in overrides) ApplyOverrides(clone, o);
        }
    }
}
