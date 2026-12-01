using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace faketuna.spoitable_color_changer.editor
{
    /// <summary>色の比較のグリッド(ライト × 候補)の表示と操作、目隠しモード。</summary>
    internal sealed partial class ColorCompareWindow
    {
        private const float RowHeaderWidth = 78f;
        private const float ColumnLabelHeight = 20f;
        private const float Gap = 6f;

        /// <summary>サムネイルの解像度の上限(画素)。</summary>
        private const int MaxCellPixels = 448;

        private const float DragThreshold = 3f;

        private static readonly int GridControlHint = "SccCompareGrid".GetHashCode();

        private RenderTexture[] _cells = Array.Empty<RenderTexture>();
        private int _cellRows;
        private int _cellCols;
        private int _cellPixels;

        // ドラッグの状態(左: 回転、中: 平行移動。動かさずに離した左クリックは採用)
        private int _dragButton = -1;
        private Vector2 _dragStart;
        private bool _dragged;
        private int _downColumn = -1;

        private static GUIStyle s_columnLabel;
        private static GUIStyle s_columnLabelBold;
        private static GUIStyle s_rowLabel;

        private static GUIStyle ColumnLabel => s_columnLabel ??= new GUIStyle(EditorStyles.label)
        {
            alignment = TextAnchor.MiddleCenter,
            clipping = TextClipping.Clip,
        };

        private static GUIStyle ColumnLabelBold => s_columnLabelBold ??= new GUIStyle(ColumnLabel)
        {
            fontStyle = FontStyle.Bold,
        };

        private static GUIStyle RowLabel => s_rowLabel ??= new GUIStyle(EditorStyles.miniLabel)
        {
            alignment = TextAnchor.MiddleLeft,
            wordWrap = true,
        };

        /// <summary>表示の列 column に並べる候補の番号(目隠しなら並びを入れ替える)。</summary>
        private int CandidateAt(int column)
        {
            if (blind && blindOrder != null && blindOrder.Length == count && column >= 0 && column < count)
            {
                return blindOrder[column];
            }

            return column;
        }

        private void ReleaseCells()
        {
            foreach (var rt in _cells)
            {
                if (rt == null) continue;
                rt.Release();
                Object.DestroyImmediate(rt);
            }

            _cells = Array.Empty<RenderTexture>();
            _cellRows = _cellCols = _cellPixels = 0;
            _cellsDirty = true;
        }

        private void EnsureCells(int rows, int cols, int pixels)
        {
            if (rows == _cellRows && cols == _cellCols && pixels == _cellPixels && _cells.Length == rows * cols &&
                Array.TrueForAll(_cells, c => c != null && c.IsCreated()))
            {
                return;
            }

            ReleaseCells();
            _cells = new RenderTexture[rows * cols];
            for (var i = 0; i < _cells.Length; i++)
            {
                // PreviewRenderUtility の出力と同じく linear の値で持つ(表示は DrawCells で GL.sRGBWrite を立てて描く)
                _cells[i] = new RenderTexture(pixels, pixels, 0, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear)
                {
                    name = "Spoitable Compare Cell",
                    hideFlags = HideFlags.HideAndDontSave,
                    filterMode = FilterMode.Bilinear,
                };
                _cells[i].Create();
            }

            _cellRows = rows;
            _cellCols = cols;
            _cellPixels = pixels;
            _cellsDirty = true;
        }

        private void DrawGrid(Rect area)
        {
            // Layout と Repaint で制御 ID の数がずれないよう、途中で抜ける前に取る
            var id = GUIUtility.GetControlID(GridControlHint, FocusType.Passive, area);
            var lights = CompareLights.Enabled(_lights);
            var rows = Mathf.Max(1, lights.Count);
            var cols = count;
            var cell = Mathf.Floor(Mathf.Min(
                (area.width - RowHeaderWidth - Gap * (cols + 1)) / cols,
                (area.height - ColumnLabelHeight - Gap * (rows + 1)) / rows));
            if (cell < 24f)
            {
                GUI.Label(area, "ウィンドウが小さすぎます", SccGui.EmptyBody);
                return;
            }

            var width = RowHeaderWidth + cols * cell + (cols + 1) * Gap;
            var height = ColumnLabelHeight + rows * cell + (rows + 1) * Gap;
            var origin = new Vector2(area.x + Mathf.Floor((area.width - width) * 0.5f),
                area.y + Mathf.Floor((area.height - height) * 0.5f));

            Rect CellRect(int r, int c)
            {
                return new Rect(origin.x + RowHeaderWidth + Gap + c * (cell + Gap),
                    origin.y + ColumnLabelHeight + Gap + r * (cell + Gap), cell, cell);
            }

            var pixels = Mathf.Clamp(Mathf.RoundToInt(cell * EditorGUIUtility.pixelsPerPoint), 32, MaxCellPixels);
            var e = Event.current;
            if (e.type == EventType.Repaint)
            {
                EditorGUI.DrawRect(area, SccGui.CanvasColor);
                EnsureCells(rows, cols, pixels);
                if (_cellsDirty)
                {
                    // 最初の 1 枚はシェーダーの準備で数秒かかることがあるので、先に「準備中」を見せてから描く
                    if (_stage.Cold && !_preparingShown)
                    {
                        _preparingShown = true;
                        GUI.Label(area, "準備中…(最初の 1 回はシェーダーの準備に数秒かかることがあります)", SccGui.EmptyBody);
                        Repaint();
                        return;
                    }

                    RenderCells(lights);
                }

                DrawCells(lights, rows, cols, CellRect);
            }

            HandleGridInput(id, area, rows, cols, CellRect, cell);
        }

        private void RenderCells(List<CompareLight> lights)
        {
            try
            {
                for (var r = 0; r < _cellRows; r++)
                {
                    var light = lights[Mathf.Min(r, lights.Count - 1)];
                    for (var c = 0; c < _cellCols; c++)
                    {
                        _stage.Render(CandidateAt(c), light, orbit, _cells[r * _cellCols + c], gray, Background);
                    }
                }

                _cellsDirty = false;
            }
            catch (Exception ex)
            {
                _cellsDirty = false; // 描けなかったものを毎フレーム描き直さない(設定が変わればまた描く)
                if (_loggedError != ex.Message) Debug.LogException(ex);
                _loggedError = ex.Message;
                // Repaint の途中でステータスバーの中身を変えると Layout とずれるので、次のフレームで出す
                var message = "描けませんでした: " + ex.Message;
                EditorApplication.delayCall += () =>
                {
                    if (this == null) return;
                    SetMessage(message);
                    Repaint();
                };
            }
        }

        private void DrawCells(List<CompareLight> lights, int rows, int cols, Func<int, int, Rect> cellRect)
        {
            // 列の見出し(中心からの差)。目隠しで選ぶ前は隠す
            for (var c = 0; c < cols; c++)
            {
                var candidate = CandidateAt(c);
                var top = cellRect(0, c);
                var labelRect = new Rect(top.x, top.y - Gap - ColumnLabelHeight, top.width, ColumnLabelHeight);
                var hidden = blind && blindChosen < 0;
                var text = hidden ? "?" : DiffLabel(candidate);
                var bold = !hidden && (blind ? c == blindChosen : candidate == CenterIndex);
                GUI.Label(labelRect, text, bold ? ColumnLabelBold : ColumnLabel);
            }

            for (var r = 0; r < rows; r++)
            {
                var light = lights[Mathf.Min(r, lights.Count - 1)];
                var first = cellRect(r, 0);
                var header = new Rect(first.x - Gap - RowHeaderWidth, first.y, RowHeaderWidth, first.height);
                var swatch = new Rect(header.x + 2f, header.center.y - 6f, 12f, 12f);
                EditorGUI.DrawRect(swatch, light.color);
                EditorGUI.DrawRect(new Rect(swatch.x, swatch.yMax, swatch.width, 3f), light.ambient);
                GUI.Label(new Rect(swatch.xMax + 4f, header.y, header.width - 18f, header.height), light.name, RowLabel);

                for (var c = 0; c < cols; c++)
                {
                    var rect = cellRect(r, c);
                    var index = r * _cellCols + c;
                    if (index < _cells.Length && _cells[index] != null)
                    {
                        // linear の値の RenderTexture は、Linear の色空間では sRGB に直して書かないと白っぽく見える
                        // (PreviewRenderUtility.EndAndDrawPreview と同じ描き方)
                        GL.sRGBWrite = QualitySettings.activeColorSpace == ColorSpace.Linear;
                        GUI.DrawTexture(rect, _cells[index], ScaleMode.StretchToFill, false);
                        GL.sRGBWrite = false;
                    }

                    // 普段は中心の列を、目隠しの答え合わせでは選んだ列を枠で示す
                    var mark = blind ? blindChosen >= 0 && c == blindChosen : CandidateAt(c) == CenterIndex;
                    if (mark) DrawFrame(rect, SccGui.AccentColor, 2f);
                }
            }
        }

        private static void DrawFrame(Rect r, Color color, float width)
        {
            EditorGUI.DrawRect(new Rect(r.x - width, r.y - width, r.width + width * 2f, width), color);
            EditorGUI.DrawRect(new Rect(r.x - width, r.yMax, r.width + width * 2f, width), color);
            EditorGUI.DrawRect(new Rect(r.x - width, r.y, width, r.height), color);
            EditorGUI.DrawRect(new Rect(r.xMax, r.y, width, r.height), color);
        }

        /// <summary>候補の、中心からの差の表示。中心なら「中心」。</summary>
        private string DiffLabel(int candidate)
        {
            if (candidate < 0 || candidate >= _offsets.Length || CenterIndex >= _offsets.Length) return "";
            var diff = CompareVariation.Component(_offsets[candidate] - _offsets[CenterIndex], axis);
            return CompareVariation.Label(axis, diff) ?? "中心";
        }

        private void HandleGridInput(int id, Rect area, int rows, int cols, Func<int, int, Rect> cellRect, float cell)
        {
            var e = Event.current;

            int ColumnAt(Vector2 p, out Rect hit)
            {
                for (var r = 0; r < rows; r++)
                {
                    for (var c = 0; c < cols; c++)
                    {
                        var rect = cellRect(r, c);
                        if (!rect.Contains(p)) continue;
                        hit = rect;
                        return c;
                    }
                }

                hit = default;
                return -1;
            }

            if (GUIUtility.hotControl == id)
            {
                EditorGUIUtility.AddCursorRect(area, _dragButton == 2 ? MouseCursor.Pan : MouseCursor.Orbit);
            }

            switch (e.GetTypeForControl(id))
            {
                case EventType.MouseDown:
                {
                    if (!area.Contains(e.mousePosition)) break;
                    var column = ColumnAt(e.mousePosition, out var hit);
                    if (e.button == 0 && e.alt)
                    {
                        // Alt+クリック: クリックした位置を新しい注視点にする
                        if (column >= 0) PivotAt(hit, e.mousePosition);
                        e.Use();
                        break;
                    }

                    if (e.button != 0 && e.button != 2) break;
                    GUIUtility.hotControl = id;
                    _dragButton = e.button;
                    _dragStart = e.mousePosition;
                    _dragged = false;
                    _downColumn = column;
                    e.Use();
                    break;
                }
                case EventType.MouseDrag:
                {
                    if (GUIUtility.hotControl != id) break;
                    if (!_dragged && (e.mousePosition - _dragStart).magnitude > DragThreshold) _dragged = true;
                    if (_dragged)
                    {
                        if (_dragButton == 2) orbit.Pan(e.delta, cell);
                        else orbit.Rotate(e.delta);
                        _cellsDirty = true;
                        Repaint();
                    }

                    e.Use();
                    break;
                }
                case EventType.MouseUp:
                {
                    if (GUIUtility.hotControl != id) break;
                    GUIUtility.hotControl = 0;
                    if (!_dragged && _dragButton == 0 && _downColumn >= 0) Click(_downColumn);
                    _dragButton = -1;
                    e.Use();
                    break;
                }
                case EventType.ScrollWheel:
                {
                    if (!area.Contains(e.mousePosition)) break;
                    orbit.Zoom(e.delta.y);
                    _cellsDirty = true;
                    Repaint();
                    e.Use();
                    break;
                }
            }
        }

        private void PivotAt(Rect cellRect, Vector2 mouse)
        {
            var normalized = new Vector2((mouse.x - cellRect.x) / cellRect.width, (mouse.y - cellRect.y) / cellRect.height);
            if (_stage != null && _stage.Raycast(orbit.RayAt(normalized), out var point))
            {
                orbit.PivotTo(point);
                _cellsDirty = true;
                Repaint();
            }
            else
            {
                SetMessage("その位置にはメッシュがありません");
            }
        }

        private void Click(int column)
        {
            var candidate = CandidateAt(column);
            if (!blind)
            {
                Adopt(candidate);
                return;
            }

            if (blindChosen < 0)
            {
                // 答え合わせ: 差を見せて、選んだ向きを記録する
                blindChosen = column;
                var diff = candidate < _offsets.Length && CenterIndex < _offsets.Length
                    ? CompareVariation.Component(_offsets[candidate] - _offsets[CenterIndex], axis)
                    : 0f;
                CompareBlindRecord.Add(axis, diff, CompareVariation.Epsilon(axis));
                SetMessage("選んだのは「" + DiffLabel(candidate) + "」でした");
                Repaint();
                return;
            }

            // 答え合わせのあとにクリックした候補を採用して、次の組に進む
            Adopt(candidate);
            NewBlindRound();
        }

        // ------------------------------------------------------------------ 目隠し

        /// <summary>目隠しの新しい組(候補の並びを入れ替え、差の表示を隠す)。</summary>
        private void NewBlindRound()
        {
            blindChosen = -1;
            blindOrder = null;
            EnsureBlindOrder();
            _cellsDirty = true;
        }

        private void EnsureBlindOrder()
        {
            if (!blind)
            {
                blindOrder = null;
                blindChosen = -1;
                return;
            }

            if (blindOrder != null && blindOrder.Length == count) return;
            var order = new int[count];
            for (var i = 0; i < count; i++) order[i] = i;
            var random = new System.Random(Environment.TickCount);
            for (var i = count - 1; i > 0; i--)
            {
                var j = random.Next(i + 1);
                (order[i], order[j]) = (order[j], order[i]);
            }

            blindOrder = order;
            blindChosen = -1;
            _cellsDirty = true;
        }

        private void DrawBlindBar()
        {
            using (new EditorGUILayout.HorizontalScope(SccGui.StatusBar))
            {
                if (blindChosen < 0)
                {
                    GUILayout.Label("目隠し: いちばん好きなものをクリックしてください(差は選んだあとに表示します)", SccGui.ToolbarLabel);
                }
                else
                {
                    GUILayout.Label("答え合わせ中: 採用するものをクリックすると次の組に進みます", SccGui.ToolbarLabel,
                        GUILayout.ExpandWidth(false));
                    if (GUILayout.Button(new GUIContent("採用せずに次へ", "今の中心のまま、並びを入れ替えてもう一度選ぶ"),
                            EditorStyles.toolbarButton, GUILayout.ExpandWidth(false)))
                    {
                        NewBlindRound();
                    }
                }

                GUILayout.FlexibleSpace();
                GUILayout.Label(new GUIContent(CompareBlindRecord.Summary(axis), CompareBlindRecord.Tooltip()),
                    SccGui.ToolbarLabel, GUILayout.ExpandWidth(false));
                if (GUILayout.Button(new GUIContent("記録を消す", "目隠しで選んだ記録(傾向)を消す"), EditorStyles.toolbarButton,
                        GUILayout.ExpandWidth(false)))
                {
                    CompareBlindRecord.Clear();
                }
            }
        }
    }

    /// <summary>目隠しモードで選んだ向きの記録(要素ごとに、マイナス側・中心・プラス側を何回選んだか)。EditorPrefs に置く。</summary>
    internal static class CompareBlindRecord
    {
        private const string PrefsKey = "faketuna.SpoitableColorChanger.Compare.BlindRecord";

        [Serializable]
        private sealed class Store
        {
            public int[] counts = new int[9]; // [要素 × 3 + (0: マイナス, 1: 中心, 2: プラス)]
        }

        private static Store s_store;

        private static Store Data
        {
            get
            {
                if (s_store != null) return s_store;
                try
                {
                    s_store = JsonUtility.FromJson<Store>(EditorPrefs.GetString(PrefsKey, "")) ?? new Store();
                }
                catch (Exception)
                {
                    s_store = new Store();
                }

                if (s_store.counts == null || s_store.counts.Length != 9) s_store.counts = new int[9];
                return s_store;
            }
        }

        public static void Add(CompareAxis axis, float diff, float epsilon)
        {
            var side = diff < -epsilon ? 0 : diff > epsilon ? 2 : 1;
            Data.counts[(int)axis * 3 + side]++;
            EditorPrefs.SetString(PrefsKey, JsonUtility.ToJson(Data));
        }

        public static void Clear()
        {
            s_store = new Store();
            EditorPrefs.DeleteKey(PrefsKey);
        }

        public static string Summary(CompareAxis axis)
        {
            var c = Data.counts;
            var i = (int)axis * 3;
            var name = CompareVariation.AxisLabels[(int)axis];
            var total = c[i] + c[i + 1] + c[i + 2];
            if (total == 0) return $"記録({name}): まだありません";
            return $"記録({name}): −側 {c[i]} 回・中心 {c[i + 1]} 回・+側 {c[i + 2]} 回 {Tendency(c[i], c[i + 1], c[i + 2])}";
        }

        public static string Tooltip()
        {
            var lines = new List<string>();
            foreach (CompareAxis axis in Enum.GetValues(typeof(CompareAxis))) lines.Add(Summary(axis));
            return string.Join("\n", lines);
        }

        /// <summary>選び方の傾向(5 回以上選んだら出す)。</summary>
        private static string Tendency(int minus, int center, int plus)
        {
            if (minus + center + plus < 5) return "";
            if (minus >= 3 && minus >= plus * 2) return "→ マイナス方向を選びがち";
            if (plus >= 3 && plus >= minus * 2) return "→ プラス方向を選びがち";
            if (center * 2 >= minus + center + plus) return "→ 今の色を選びがち";
            return "→ 偏りは見られません";
        }
    }
}
