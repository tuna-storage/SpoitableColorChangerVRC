using System.Linq;
using UnityEditor;
using UnityEngine;

namespace faketuna.spoitable_color_changer.editor
{
    internal sealed partial class MaskEditorWindow
    {
        // ------------------------------------------------------------------ 右: マテリアルのタブ

        /// <summary>
        /// 対象のマテリアルの設定。色を変えている設定の検出と「既定に戻す」(プリセットに中立の値の上書きを足す)、
        /// プリセットの上書きの編集、素の状態の表示の切り替え。元のマテリアルは書き換えない。
        /// </summary>
        private void DrawMaterialTab(SpoitableColorPreset preset)
        {
            var presetObject = _presetGui.SerializedObject;
            if (target == null || preset == null || presetObject == null) return;

            SccGui.Section("表示");
            using (SccGui.Body())
            {
                EditorGUI.BeginChangeCheck();
                var neutral = EditorGUILayout.ToggleLeft(new GUIContent("シーンを素の状態で表示",
                        "明るさだけのテクスチャと、中立の値にしたマテリアルで表示する(プレビューだけで、ビルドには関係しない)。\n" +
                        "見た目の問題が素材(テクスチャ・マテリアル)にあるのか、色の設定にあるのかを切り分けるとき用"),
                    RecolorPreviewFilter.NeutralPreview.Value);
                if (EditorGUI.EndChangeCheck()) RecolorPreviewFilter.NeutralPreview.Value = neutral;
            }

            SccGui.Section("対象のマテリアル", note: "色を変えている設定");
            using (SccGui.Body())
            {
                MaterialOverridesGui.DrawDetection(target, presetObject);
            }

            SccGui.Section("マテリアルの上書き", note: "プリセットに保存");
            using (SccGui.Body())
            {
                GUILayout.Label("プリセット: " + preset.name, SccGui.Hint);
                MaterialOverridesGui.DrawScope(target, preset);
                GUILayout.Space(2f);
                MaterialOverridesGui.DrawOverrides(presetObject, TargetResolver.TargetMaterials(target).FirstOrDefault(),
                    message =>
                    {
                        SetMessage(message);
                        Repaint();
                    });
            }
        }
    }
}
