using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace faketuna.spoitable_color_changer.editor
{
    /// <summary>
    /// マテリアルの設定の検出と上書きの欄(エディタの「マテリアル」タブ・プリセットとコンポーネントのインスペクタ)。
    /// 上書きはプリセットに持たせ、書き込みはプリセットの SerializedObject を通す(Undo に載る)。
    /// 元のマテリアルは書き換えない。
    /// </summary>
    internal static class MaterialOverridesGui
    {
        private const string UndoName = "マテリアルの上書き";

        // ------------------------------------------------------------------ 読み書き

        private static SerializedProperty ListOf(SerializedObject preset)
        {
            return preset.FindProperty(nameof(SpoitableColorPreset.materialOverrides));
        }

        private static int IndexOf(SerializedProperty list, string item)
        {
            for (var i = 0; i < list.arraySize; i++)
            {
                if (list.ArrayElement(i).FindPropertyRelative(nameof(MaterialOverride.item)).stringValue == item) return i;
            }

            return -1;
        }

        /// <summary>有効な上書きの項目。</summary>
        private static HashSet<string> EnabledItems(SerializedObject preset)
        {
            var set = new HashSet<string>();
            var list = ListOf(preset);
            for (var i = 0; i < list.arraySize; i++)
            {
                var e = list.ArrayElement(i);
                if (e.FindPropertyRelative(nameof(MaterialOverride.enabled)).boolValue)
                {
                    set.Add(e.FindPropertyRelative(nameof(MaterialOverride.item)).stringValue);
                }
            }

            return set;
        }

        /// <summary>上書きを足す(すでにあれば値を書き換えて有効にする)。</summary>
        public static void Set(SerializedObject preset, string item, Vector4 value)
        {
            var list = ListOf(preset);
            var index = IndexOf(list, item);
            if (index < 0)
            {
                index = list.arraySize;
                list.arraySize++;
            }

            var e = list.ArrayElement(index);
            e.FindPropertyRelative(nameof(MaterialOverride.item)).stringValue = item;
            e.FindPropertyRelative(nameof(MaterialOverride.enabled)).boolValue = true;
            e.FindPropertyRelative(nameof(MaterialOverride.value)).vector4Value = value;
            MarkSchema(preset);
        }

        /// <summary>上書きを書き込んだプリセットの形式の版を上げる。</summary>
        public static void MarkSchema(SerializedObject preset)
        {
            var version = preset.FindProperty(nameof(SpoitableColorPreset.schemaVersion));
            if (version.intValue < SpoitableColorPreset.CurrentSchemaVersion)
            {
                version.intValue = SpoitableColorPreset.CurrentSchemaVersion;
            }
        }

        private static void Commit(SerializedObject preset)
        {
            preset.ApplyModifiedProperties();
            Undo.SetCurrentGroupName(UndoName);
            // 欄の数が変わるので、このフレームはここまで
            GUIUtility.ExitGUI();
        }

        // ------------------------------------------------------------------ 検出(エディタのタブ)

        /// <summary>
        /// コンポーネントが塗り替えるマテリアルごとに、色を変えている設定を一覧にする。「既定に戻す」はプリセットに中立の値の
        /// 上書きを足す(マテリアルは書き換えない)。
        /// </summary>
        public static void DrawDetection(SpoitableColorChanger component, SerializedObject preset)
        {
            var materials = TargetResolver.TargetMaterials(component);
            if (materials.Count == 0)
            {
                GUILayout.Label("対象のマテリアルがありません。", SccGui.Hint);
                return;
            }

            var overridden = EnabledItems(preset);
            var recolored = component.textureProperties ?? new List<string>();
            foreach (var material in materials)
            {
                DrawMaterial(material, preset, overridden, recolored);
                GUILayout.Space(6f);
            }
        }

        private static void DrawMaterial(Material material, SerializedObject preset, HashSet<string> overridden,
            ICollection<string> recolored)
        {
            var adapter = ShaderAdapters.For(material);
            using (new EditorGUILayout.HorizontalScope())
            {
                EditorGUILayout.ObjectField(material, typeof(Material), false);
                GUILayout.Label(adapter != null ? adapter.Name : "未対応", SccGui.Badge, GUILayout.ExpandWidth(false));
            }

            if (adapter == null)
            {
                EditorGUILayout.HelpBox(
                    $"このシェーダー({material.shader.name})はマテリアルの上書きに未対応です。テクスチャの塗り替えだけ行います。",
                    MessageType.Warning);
                return;
            }

            var states = adapter.Inspect(material, recolored);
            var fixable = states.Where(s => !s.Item.DetectOnly && s.Warning != null && !overridden.Contains(s.Item.Id)).ToList();
            var shown = states.Where(s => !s.Item.DetectOnly && (s.Warning != null || overridden.Contains(s.Item.Id))).ToList();
            var detectOnly = states.Where(s => s.Item.DetectOnly && s.Warning != null).ToList();

            if (shown.Count == 0)
            {
                GUILayout.Label("色を変えている設定は見つかりませんでした。", SccGui.Hint);
            }

            foreach (var s in shown)
            {
                var isOverridden = overridden.Contains(s.Item.Id);
                using (new EditorGUILayout.HorizontalScope())
                {
                    var icon = EditorGUIUtility.IconContent(isOverridden ? "TestPassed" : "console.warnicon.sml");
                    GUILayout.Label(new GUIContent(icon.image), GUILayout.Width(18f), GUILayout.Height(18f));
                    GUILayout.Label(new GUIContent(s.Item.Label, s.Item.Tooltip), GUILayout.ExpandWidth(true));
                    if (isOverridden)
                    {
                        GUILayout.Label("上書き中", SccGui.Badge, GUILayout.ExpandWidth(false));
                    }
                    else if (adapter.TryGetNeutral(s.Item.Id, out var neutral) &&
                             GUILayout.Button(new GUIContent("既定に戻す", "プリセットに中立の値の上書きを足す(マテリアルは書き換えない)"),
                                 EditorStyles.miniButton, GUILayout.ExpandWidth(false)))
                    {
                        Set(preset, s.Item.Id, neutral);
                        Commit(preset);
                    }
                }

                if (!isOverridden)
                {
                    GUILayout.Label($"{s.Warning}(今: {ValueText(s.Item.Kind, s.Current)})", SccGui.Hint);
                }
            }

            if (fixable.Count > 1)
            {
                if (GUILayout.Button(new GUIContent($"すべて戻す({fixable.Count} 件)", "上の項目すべてに、中立の値の上書きを足す")))
                {
                    foreach (var s in fixable)
                    {
                        if (adapter.TryGetNeutral(s.Item.Id, out var neutral)) Set(preset, s.Item.Id, neutral);
                    }

                    Commit(preset);
                }
            }

            if (detectOnly.Count > 0)
            {
                GUILayout.Space(2f);
                GUILayout.Label("検出だけ(このツールでは変えません)", EditorStyles.miniBoldLabel);
                foreach (var s in detectOnly)
                {
                    GUILayout.Label(new GUIContent($"・{s.Item.Label}: {s.Warning}", s.Item.Tooltip), SccGui.Hint);
                }
            }

            // プリセットの上書きのうち、このシェーダーにない項目
            var capabilities = adapter.Capabilities(material);
            var skipped = overridden.Where(i => !capabilities.Contains(i)).Select(MaterialItems.LabelOf).ToList();
            if (skipped.Count > 0)
            {
                GUILayout.Label("このシェーダーにないので上書きしない項目: " + string.Join("、", skipped), SccGui.Hint);
            }
        }

        // ------------------------------------------------------------------ 上書きの一覧(プリセット)

        /// <summary>
        /// プリセットの上書きの一覧と編集。sample は「上書きを足す」の初期値と、使える項目の判定に使うマテリアル(なくてもよい)。
        /// </summary>
        public static void DrawOverrides(SerializedObject preset, Material sample, Action<string> notify)
        {
            var list = ListOf(preset);
            var selecting = IsSelecting(preset);
            if (selecting)
            {
                // 選んでいる間に Undo などで消えた項目は、コピーの数に入れない
                var ids = new HashSet<string>();
                for (var i = 0; i < list.arraySize; i++)
                {
                    ids.Add(list.ArrayElement(i).FindPropertyRelative(nameof(MaterialOverride.item)).stringValue);
                }

                s_selectedItems.RemoveWhere(id => !ids.Contains(id));
                GUILayout.Label("コピーする項目にチェックを付けてください", SccGui.Hint);
            }
            using (new EditorGUILayout.HorizontalScope())
            {
                if (!selecting)
                {
                    GUILayout.Label(list.arraySize == 0 ? "上書きはありません(マテリアルの値のまま)" : $"{list.arraySize} 項目",
                        SccGui.Hint);
                }

                GUILayout.FlexibleSpace();
                if (selecting)
                {
                    DrawSelectionButtons(preset, notify);
                }
                else
                {
                    DrawAddButton(preset, sample);
                    DrawCopyButton(preset);
                    DrawPasteButton(preset, notify);
                }
            }

            var remove = -1;
            for (var i = 0; i < list.arraySize; i++)
            {
                var e = list.ArrayElement(i);
                var id = e.FindPropertyRelative(nameof(MaterialOverride.item)).stringValue;
                var enabled = e.FindPropertyRelative(nameof(MaterialOverride.enabled));
                var value = e.FindPropertyRelative(nameof(MaterialOverride.value));
                var item = MaterialItems.Find(id);

                if (selecting)
                {
                    DrawSelectionRow(id, item, enabled.boolValue, value.vector4Value);
                    continue;
                }

                using (new EditorGUILayout.HorizontalScope())
                {
                    EditorGUI.BeginChangeCheck();
                    var on = EditorGUILayout.Toggle(enabled.boolValue, GUILayout.Width(16f));
                    if (EditorGUI.EndChangeCheck()) enabled.boolValue = on;
                    GUILayout.Label(new GUIContent(item?.Label ?? id,
                        item != null ? item.Tooltip + "\nチェックを外すと上書きしない(値は残る)" : "知らない項目(このツールの版では使わない)"));
                    if (GUILayout.Button(new GUIContent(EditorGUIUtility.IconContent("Toolbar Minus").image, "この上書きを消す"),
                            EditorStyles.miniButton, GUILayout.Width(24f)))
                    {
                        remove = i;
                    }
                }

                if (item == null || item.DetectOnly) continue;
                using (new EditorGUI.DisabledScope(!enabled.boolValue))
                using (new EditorGUI.IndentLevelScope())
                {
                    EditorGUI.BeginChangeCheck();
                    var next = DrawValue(item, value.vector4Value);
                    if (EditorGUI.EndChangeCheck()) value.vector4Value = next;
                }
            }

            if (remove >= 0)
            {
                list.DeleteArrayElementAtIndex(remove);
                Commit(preset);
            }
        }

        private static Vector4 DrawValue(MaterialItem item, Vector4 v)
        {
            switch (item.Kind)
            {
                case MaterialValueKind.Color:
                    var hdr = item.Id == "main.color";
                    var alpha = item.Id != "main.color"; // メインカラーの A は透明度なので上書きしない
                    var c = EditorGUILayout.ColorField(new GUIContent("色"), new Color(v.x, v.y, v.z, v.w), true, alpha, hdr);
                    return new Vector4(c.r, c.g, c.b, c.a);
                case MaterialValueKind.Vector:
                    // lilToon の色調補正と同じ範囲
                    v.x = EditorGUILayout.Slider("色相", v.x, -0.5f, 0.5f);
                    v.y = EditorGUILayout.Slider("彩度", v.y, 0f, 2f);
                    v.z = EditorGUILayout.Slider("明度", v.z, 0f, 2f);
                    v.w = EditorGUILayout.Slider("ガンマ", v.w, 0.01f, 2f);
                    return v;
                case MaterialValueKind.Float:
                    v.x = EditorGUILayout.Slider("値", v.x, 0f, 1f);
                    return v;
                case MaterialValueKind.Toggle:
                    v.x = EditorGUILayout.Toggle("有効", v.x >= 0.5f) ? 1f : 0f;
                    return v;
                default:
                    EditorGUILayout.LabelField("テクスチャを外す", SccGui.Hint);
                    return new Vector4(0f, 0f, 0f, 0f);
            }
        }

        private static void DrawAddButton(SerializedObject preset, Material sample)
        {
            var content = new GUIContent("足す ▾", "上書きする項目を足す(初期値は対象のマテリアルの今の値)");
            var rect = GUILayoutUtility.GetRect(content, EditorStyles.miniButton, GUILayout.ExpandWidth(false));
            if (!GUI.Button(rect, content, EditorStyles.miniButton)) return;

            var adapter = sample != null ? ShaderAdapters.For(sample) : ShaderAdapters.All.FirstOrDefault();
            var capabilities = sample != null && adapter != null ? adapter.Capabilities(sample) : null;
            var existing = new HashSet<string>();
            var list = ListOf(preset);
            for (var i = 0; i < list.arraySize; i++)
            {
                existing.Add(list.ArrayElement(i).FindPropertyRelative(nameof(MaterialOverride.item)).stringValue);
            }

            var target = preset.targetObject as SpoitableColorPreset;
            var menu = new GenericMenu();
            // 対象のマテリアルのシェーダーが未対応なら、どの項目も当たらないので足せないようにする
            var unsupported = sample != null && adapter == null;
            if (unsupported)
            {
                menu.AddDisabledItem(new GUIContent($"このシェーダー({sample.shader.name.Replace("/", "∕")})は未対応"));
            }

            foreach (var item in MaterialItems.All.Where(i => !i.DetectOnly))
            {
                var label = new GUIContent(item.Label);
                if (unsupported || existing.Contains(item.Id) || (capabilities != null && !capabilities.Contains(item.Id)))
                {
                    menu.AddDisabledItem(label);
                    continue;
                }

                var id = item.Id;
                menu.AddItem(label, false, () =>
                {
                    if (target == null) return;
                    var value = InitialValue(adapter, sample, id);
                    using (var so = new SerializedObject(target))
                    {
                        Set(so, id, value);
                        so.ApplyModifiedProperties();
                    }

                    Undo.SetCurrentGroupName(UndoName);
                });
            }

            menu.DropDown(rect);
        }

        /// <summary>
        /// 足したときの初期値: マテリアルの今の値。分からなければ中立の値、それもなければ色を変えない値。
        /// テクスチャは「外す」しかできないので、いつも外す値(x = 0)にする。
        /// </summary>
        private static Vector4 InitialValue(IShaderAdapter adapter, Material sample, string item)
        {
            var kind = MaterialItems.Find(item)?.Kind ?? MaterialValueKind.Float;
            if (kind == MaterialValueKind.Texture) return Vector4.zero;
            if (adapter != null && sample != null)
            {
                foreach (var s in adapter.Inspect(sample, null))
                {
                    if (s.Item.Id == item) return s.Current;
                }
            }

            if (adapter != null && adapter.TryGetNeutral(item, out var neutral)) return neutral;
            return SafeDefault(kind);
        }

        /// <summary>色を変えない値(中立の値が分からないとき用。0 は色調補正やガンマを壊すので使わない)。</summary>
        private static Vector4 SafeDefault(MaterialValueKind kind)
        {
            switch (kind)
            {
                case MaterialValueKind.Color: return Vector4.one;
                case MaterialValueKind.Vector: return new Vector4(0f, 1f, 1f, 1f);
                default: return Vector4.zero;
            }
        }

        // ------------------------------------------------------------------ 項目を選んでコピー・差分で貼り付け

        /// <summary>項目を選んでいるプリセット(1 つだけ)と、コピーにチェックを付けた項目。</summary>
        private static int s_selectingPreset;

        private static readonly HashSet<string> s_selectedItems = new HashSet<string>();

        private static bool IsSelecting(SerializedObject preset)
        {
            return s_selectingPreset != 0 && preset.targetObject != null &&
                   preset.targetObject.GetInstanceID() == s_selectingPreset;
        }

        private static void EndSelecting()
        {
            s_selectingPreset = 0;
            s_selectedItems.Clear();
        }

        /// <summary>「コピー」: 項目を選ぶ状態にする(はじめは全部にチェック)。</summary>
        private static void DrawCopyButton(SerializedObject preset)
        {
            var list = ListOf(preset);
            using (new EditorGUI.DisabledScope(list.arraySize == 0))
            {
                if (!GUILayout.Button(new GUIContent("コピー", "コピーする項目を選ぶ(テキストでコピーするので、別のプロジェクトにも貼れる)"),
                        EditorStyles.miniButton, GUILayout.ExpandWidth(false)))
                {
                    return;
                }
            }

            s_selectingPreset = preset.targetObject.GetInstanceID();
            s_selectedItems.Clear();
            for (var i = 0; i < list.arraySize; i++)
            {
                s_selectedItems.Add(list.ArrayElement(i).FindPropertyRelative(nameof(MaterialOverride.item)).stringValue);
            }

            // 欄の数が変わるので、このフレームはここまで
            GUIUtility.ExitGUI();
        }

        /// <summary>選んでいる間のボタン:「キャンセル」と「コピー」(チェックした項目だけ)。</summary>
        private static void DrawSelectionButtons(SerializedObject preset, Action<string> notify)
        {
            if (GUILayout.Button("キャンセル", EditorStyles.miniButton, GUILayout.ExpandWidth(false)))
            {
                EndSelecting();
                GUIUtility.ExitGUI();
            }

            using (new EditorGUI.DisabledScope(s_selectedItems.Count == 0))
            {
                if (GUILayout.Button(new GUIContent($"コピー({s_selectedItems.Count})", "チェックした項目だけをコピーする"),
                        EditorStyles.miniButton, GUILayout.ExpandWidth(false)))
                {
                    var count = PresetClipboard.CopyOverrides(preset, s_selectedItems);
                    EndSelecting();
                    Tell(notify, $"マテリアルの上書きを {count} 項目コピーしました");
                    GUIUtility.ExitGUI();
                }
            }
        }

        /// <summary>選んでいる間の 1 行: コピーするかのチェック・項目名・値(編集はしない)。</summary>
        private static void DrawSelectionRow(string id, MaterialItem item, bool enabled, Vector4 value)
        {
            using (new EditorGUILayout.HorizontalScope())
            {
                EditorGUI.BeginChangeCheck();
                var on = EditorGUILayout.ToggleLeft(new GUIContent(item?.Label ?? id, "チェックした項目をコピーする"),
                    s_selectedItems.Contains(id));
                if (EditorGUI.EndChangeCheck())
                {
                    if (on) s_selectedItems.Add(id);
                    else s_selectedItems.Remove(id);
                }

                // パネルの幅を押し広げないよう、値は短く書いて幅を抑える
                var text = item == null ? "" : ShortValueText(item.Kind, value);
                if (!enabled) text = "(オフ) " + text;
                GUILayout.Label(new GUIContent(text, text), SccGui.Badge, GUILayout.MaxWidth(110f));
            }
        }

        /// <summary>
        /// 「貼り付け」: クリップボードの上書きを差分で貼る。同じ項目は上書きし、ない項目は足し、クリップボードにない項目は残す。
        /// </summary>
        private static void DrawPasteButton(SerializedObject preset, Action<string> notify)
        {
            if (!GUILayout.Button(new GUIContent("貼り付け",
                        "コピーした上書きを貼る。同じ項目は値を上書きし、ない項目は足す。ここにだけある項目はそのまま残す"),
                    EditorStyles.miniButton, GUILayout.ExpandWidth(false)))
            {
                return;
            }

            if (!PresetClipboard.PasteOverrides(preset, out var updated, out var added))
            {
                Tell(notify, "クリップボードにマテリアルの上書きのコピーがありません");
                return;
            }

            preset.ApplyModifiedProperties();
            Undo.SetCurrentGroupName("マテリアルの上書きを貼り付け");
            Tell(notify, $"マテリアルの上書きを貼り付けました(上書き {updated}・追加 {added})");
            GUIUtility.ExitGUI();
        }

        /// <summary>結果の一言。出し先がなければ(プリセットのインスペクタ)、そのウィンドウの通知に出す。</summary>
        private static void Tell(Action<string> notify, string message)
        {
            if (notify != null)
            {
                notify(message);
                return;
            }

            var window = EditorWindow.mouseOverWindow != null ? EditorWindow.mouseOverWindow : EditorWindow.focusedWindow;
            if (window != null) window.ShowNotification(new GUIContent(message), 2.0);
        }

        // ------------------------------------------------------------------ 効く範囲

        /// <summary>
        /// このプリセットの上書きが効くところ(同じアバターで同じプリセットを使うコンポーネントと、その対象のマテリアル)。
        /// 上書きはマテリアル全体に効くので、目のコンポーネントが体のマテリアルを塗っているときなどの波及が見えるようにする。
        /// </summary>
        public static void DrawScope(SpoitableColorChanger component, SpoitableColorPreset preset)
        {
            if (component == null || preset == null) return;
            var root = TargetResolver.AvatarRootOf(component);
            var users = root.GetComponentsInChildren<SpoitableColorChanger>(true).Where(c => c.preset == preset).ToList();
            var materials = users.SelectMany(TargetResolver.TargetMaterials).Distinct().ToList();
            var renderers = materials.SelectMany(m => TargetResolver.RenderersUsing(root, m)).Distinct()
                .Select(r => r.name).ToList();
            var text = $"効く範囲: マテリアル {string.Join("、", materials.Select(m => m.name))}" +
                       (renderers.Count > 0 ? $"(使っているメッシュ: {string.Join("、", renderers)})" : "");
            if (users.Count > 1) text += $"。このプリセットを使うコンポーネントが {users.Count} 個あります";
            GUILayout.Label(text, SccGui.Hint);
        }

        // ------------------------------------------------------------------ インスペクタの要約

        /// <summary>コンポーネントのインスペクタに出す一言(色を変えている設定の数・未対応のシェーダー・上書きの数)。</summary>
        public static void DrawSummary(SpoitableColorChanger component)
        {
            var preset = component.preset;
            var overridden = new HashSet<string>();
            if (preset != null && preset.materialOverrides != null)
            {
                foreach (var o in preset.materialOverrides)
                {
                    if (o.enabled && !string.IsNullOrEmpty(o.item)) overridden.Add(o.item);
                }
            }

            var warnings = 0;
            var unsupported = new List<string>();
            foreach (var material in TargetResolver.TargetMaterials(component))
            {
                var adapter = ShaderAdapters.For(material);
                if (adapter == null)
                {
                    unsupported.Add(material.shader.name);
                    continue;
                }

                warnings += adapter.Inspect(material, component.textureProperties)
                    .Count(s => !s.Item.DetectOnly && s.Warning != null && !overridden.Contains(s.Item.Id));
            }

            if (unsupported.Count > 0)
            {
                // 上書きがなければ困ることはないので、控えめに出す
                EditorGUILayout.HelpBox(
                    $"対象のマテリアルのシェーダー({string.Join("、", unsupported.Distinct())})は、マテリアルの上書きに未対応です。" +
                    "テクスチャの塗り替えだけ行います。", overridden.Count > 0 ? MessageType.Warning : MessageType.Info);
            }

            if (warnings > 0)
            {
                EditorGUILayout.HelpBox(
                    $"対象のマテリアルに、色を変えている設定が {warnings} 件あります。エディタの「マテリアル」タブで中立に戻せます。",
                    MessageType.Info);
            }

            if (overridden.Count > 0)
            {
                GUILayout.Label($"プリセットでマテリアルの設定を {overridden.Count} 項目上書き中(元のマテリアルは変えない)", SccGui.Hint);
            }
        }

        // ------------------------------------------------------------------ 表示

        /// <summary>値の短い表示(コピーする項目を選ぶ行用)。</summary>
        private static string ShortValueText(MaterialValueKind kind, Vector4 v)
        {
            var ci = CultureInfo.InvariantCulture;
            switch (kind)
            {
                case MaterialValueKind.Vector:
                    return string.Format(ci, "({0:0.##}, {1:0.##}, {2:0.##}, {3:0.##})", v.x, v.y, v.z, v.w);
                case MaterialValueKind.Texture:
                    return "外す";
                default:
                    return ValueText(kind, v);
            }
        }

        private static string ValueText(MaterialValueKind kind, Vector4 v)
        {
            var ci = CultureInfo.InvariantCulture;
            switch (kind)
            {
                case MaterialValueKind.Color:
                    return v.x > 1f || v.y > 1f || v.z > 1f
                        ? string.Format(ci, "({0:0.##}, {1:0.##}, {2:0.##})", v.x, v.y, v.z)
                        : "#" + ColorUtility.ToHtmlStringRGB(new Color(v.x, v.y, v.z));
                case MaterialValueKind.Vector:
                    return string.Format(ci, "色相 {0:0.###}・彩度 {1:0.##}・明度 {2:0.##}・ガンマ {3:0.##}", v.x, v.y, v.z, v.w);
                case MaterialValueKind.Toggle:
                    return v.x >= 0.5f ? "有効" : "無効";
                case MaterialValueKind.Texture:
                    return v.x >= 0.5f ? "あり" : "なし";
                default:
                    return v.x.ToString("0.##", ci);
            }
        }
    }
}
