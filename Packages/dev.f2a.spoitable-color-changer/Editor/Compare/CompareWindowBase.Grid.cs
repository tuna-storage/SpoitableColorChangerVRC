using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace faketuna.spoitable_color_changer.editor
{
    /// <summary>候補のグリッド(ライト × 候補)の表示と、カメラの操作・クリック。</summary>
    internal abstract partial class CompareWindowBase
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

        // ドラッグの状態(左: 回転、中: 平行移動。動かさずに離した左クリックは OnCellClicked)
        private int _dragButton = -1;
        private Vector2 _dragStart;
        private bool _dragged;
        private int _downColumn = -1;

        private static GUIStyle s_columnLabel;
        private static GUIStyle s_columnLabelBold;
        private static GUIStyle s_rowLabel;

        private static GUIStyle ColumnLabelStyle => s_columnLabel ??= new GUIStyle(EditorStyles.label)
        {
            alignment = TextAnchor.MiddleCenter,
            clipping = TextClipping.Clip,
        };

        private static GUIStyle ColumnLabelBoldStyle => s_columnLabelBold ??= new GUIStyle(ColumnLabelStyle)
        {
            fontStyle = FontStyle.Bold,
        };

        private static GUIStyle RowLabelStyle => s_rowLabel ??= new GUIStyle(EditorStyles.miniLabel)
        {
            alignment = TextAnchor.MiddleLeft,
            wordWrap = true,
        };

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
            var cols = _offsets.Length;
            if (cols == 0) return;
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
            for (var c = 0; c < cols; c++)
            {
                var top = cellRect(0, c);
                var labelRect = new Rect(top.x, top.y - Gap - ColumnLabelHeight, top.width, ColumnLabelHeight);
                GUI.Label(labelRect, ColumnLabel(c) ?? "", ColumnMarked(c) ? ColumnLabelBoldStyle : ColumnLabelStyle);
            }

            for (var r = 0; r < rows; r++)
            {
                var light = lights[Mathf.Min(r, lights.Count - 1)];
                var first = cellRect(r, 0);
                var header = new Rect(first.x - Gap - RowHeaderWidth, first.y, RowHeaderWidth, first.height);
                var swatch = new Rect(header.x + 2f, header.center.y - 6f, 12f, 12f);
                EditorGUI.DrawRect(swatch, light.color);
                EditorGUI.DrawRect(new Rect(swatch.x, swatch.yMax, swatch.width, 3f), light.ambient);
                GUI.Label(new Rect(swatch.xMax + 4f, header.y, header.width - 18f, header.height), light.name,
                    RowLabelStyle);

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

                    if (ColumnMarked(c)) DrawFrame(rect, SccGui.AccentColor, 2f);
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
                    if (!_dragged && _dragButton == 0 && _downColumn >= 0 && _downColumn < _offsets.Length)
                    {
                        OnCellClicked(_downColumn);
                        Repaint();
                    }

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

        // 続けて呼んでも同じ並びにならないよう、1 つを使い回す
        private static readonly System.Random s_random = new System.Random();

        /// <summary>0〜count-1 をばらばらに並べ替えた順番(目隠しの並び)。</summary>
        protected static int[] Shuffled(int count)
        {
            var order = new int[count];
            for (var i = 0; i < count; i++) order[i] = i;
            for (var i = count - 1; i > 0; i--)
            {
                var j = s_random.Next(i + 1);
                (order[i], order[j]) = (order[j], order[i]);
            }

            return order;
        }
    }
}
