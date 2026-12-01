using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace faketuna.spoitable_color_changer.editor
{
    /// <summary>色の比較のライトのプリセット(ディレクショナルライトの色・強さと、環境光の色)。色は sRGB。</summary>
    [Serializable]
    internal sealed class CompareLight
    {
        public string name = "ライト";
        public Color color = Color.white;
        [Range(0f, 2f)] public float intensity = 1f;
        public Color ambient = new Color(0.3f, 0.3f, 0.3f, 1f);

        /// <summary>グリッドの行として表示する。</summary>
        public bool enabled = true;

        public CompareLight Clone()
        {
            return (CompareLight)MemberwiseClone();
        }
    }

    /// <summary>ライトのプリセットの読み書き。ユーザーごとの設定なので EditorPrefs に置く(プロジェクトをまたいで使える)。</summary>
    internal static class CompareLights
    {
        private const string PrefsKey = "faketuna.SpoitableColorChanger.Compare.Lights";

        [Serializable]
        private sealed class Store
        {
            public List<CompareLight> lights = new List<CompareLight>();
        }

        private static Color Hex(string hex)
        {
            return ColorUtility.TryParseHtmlString(hex, out var c) ? c : Color.white;
        }

        /// <summary>初期のプリセット(色は色温度からの近似)。</summary>
        public static List<CompareLight> Defaults()
        {
            return new List<CompareLight>
            {
                new CompareLight { name = "暖色", color = Hex("#FFB46B"), intensity = 0.85f, ambient = Hex("#5A4535") },
                new CompareLight { name = "ニュートラル", color = Hex("#FFEDDE"), intensity = 0.85f, ambient = Hex("#4D4A47") },
                new CompareLight { name = "寒色", color = Hex("#E3E9FF"), intensity = 0.85f, ambient = Hex("#45495A") },
                new CompareLight { name = "暗め", color = Hex("#FFEDDE"), intensity = 0.3f, ambient = Hex("#24262C") },
            };
        }

        public static List<CompareLight> Load()
        {
            var json = EditorPrefs.GetString(PrefsKey, "");
            if (!string.IsNullOrEmpty(json))
            {
                try
                {
                    var store = JsonUtility.FromJson<Store>(json);
                    if (store?.lights != null && store.lights.Count > 0) return store.lights;
                }
                catch (Exception e)
                {
                    Debug.LogWarning($"[SpoitableColorChanger] 色の比較のライトの設定を読めなかったので、初期値に戻します: {e.Message}");
                }
            }

            return Defaults();
        }

        public static void Save(List<CompareLight> lights)
        {
            EditorPrefs.SetString(PrefsKey, JsonUtility.ToJson(new Store { lights = lights }));
        }

        /// <summary>行として表示するライト。1 つも選ばれていなければ先頭のライト。</summary>
        public static List<CompareLight> Enabled(List<CompareLight> lights)
        {
            var result = lights.FindAll(l => l != null && l.enabled);
            if (result.Count == 0 && lights.Count > 0) result.Add(lights[0]);
            return result;
        }
    }

    /// <summary>ライトのプリセットの一覧と編集(ツールバーのボタンから開く)。</summary>
    internal sealed class CompareLightsPopup : PopupWindowContent
    {
        private const float Width = 430f;
        private const float RowHeight = 22f;

        private readonly List<CompareLight> _lights;
        private readonly Action _changed;
        private Vector2 _scroll;

        public CompareLightsPopup(List<CompareLight> lights, Action changed)
        {
            _lights = lights;
            _changed = changed;
        }

        public override Vector2 GetWindowSize()
        {
            var rows = Mathf.Clamp(_lights.Count, 1, 10);
            return new Vector2(Width, 74f + rows * RowHeight + 26f);
        }

        public override void OnGUI(Rect rect)
        {
            GUILayout.Label("ライト(チェックしたものを行として並べる)", EditorStyles.boldLabel);
            using (new EditorGUILayout.HorizontalScope())
            {
                GUILayout.Space(22f);
                GUILayout.Label("名前", EditorStyles.miniLabel, GUILayout.Width(98f));
                GUILayout.Label("ライトの色", EditorStyles.miniLabel, GUILayout.Width(64f));
                GUILayout.Label("強さ", EditorStyles.miniLabel, GUILayout.Width(96f));
                GUILayout.Label("環境光", EditorStyles.miniLabel, GUILayout.Width(64f));
            }

            EditorGUI.BeginChangeCheck();
            var remove = -1;
            using (var scroll = new EditorGUILayout.ScrollViewScope(_scroll))
            {
                _scroll = scroll.scrollPosition;
                for (var i = 0; i < _lights.Count; i++)
                {
                    var l = _lights[i];
                    using (new EditorGUILayout.HorizontalScope(GUILayout.Height(RowHeight)))
                    {
                        l.enabled = EditorGUILayout.Toggle(l.enabled, GUILayout.Width(18f));
                        l.name = EditorGUILayout.TextField(l.name, GUILayout.Width(98f));
                        l.color = EditorGUILayout.ColorField(GUIContent.none, l.color, true, false, false, GUILayout.Width(64f));
                        l.intensity = EditorGUILayout.Slider(l.intensity, 0f, 2f, GUILayout.Width(96f));
                        l.ambient = EditorGUILayout.ColorField(GUIContent.none, l.ambient, true, false, false, GUILayout.Width(64f));
                        using (new EditorGUI.DisabledScope(_lights.Count <= 1))
                        {
                            if (GUILayout.Button(new GUIContent("−", "このライトを消す"), GUILayout.Width(22f))) remove = i;
                        }
                    }
                }
            }

            if (remove >= 0) _lights.RemoveAt(remove);

            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button(new GUIContent("ライトを追加", "いちばん下のライトを複製して足す"), GUILayout.Width(100f)))
                {
                    var copy = _lights.Count > 0 ? _lights[_lights.Count - 1].Clone() : new CompareLight();
                    copy.name += " のコピー";
                    _lights.Add(copy);
                    GUI.changed = true;
                }

                GUILayout.FlexibleSpace();
                if (GUILayout.Button(new GUIContent("初期値に戻す", "暖色・ニュートラル・寒色・暗めの 4 つに戻す"), GUILayout.Width(100f)))
                {
                    _lights.Clear();
                    _lights.AddRange(CompareLights.Defaults());
                    GUI.changed = true;
                }
            }

            if (EditorGUI.EndChangeCheck() || remove >= 0)
            {
                CompareLights.Save(_lights);
                _changed?.Invoke();
            }
        }
    }
}
