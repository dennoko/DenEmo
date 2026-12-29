using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;
using DenEmo.Models;

namespace DenEmo.UI
{
    /// <summary>
    /// TimelineUITKView のキーフレーム複数選択・マーキー矩形選択・ジェスチャ Undo 統合。
    /// </summary>
    public partial class TimelineUITKView
    {
        private enum KeyDragMode { None, SingleKey, SingleFrame, Selection }

        // ─── Selection state ──────────────────────────────────────────────────
        private readonly TimelineKeySelection _selectedKeys = new TimelineKeySelection();
        private (string shapeName, int frame)? _selectionAnchor;
        private int _actionAnchorFrame = -1;

        // 選択のフレーム番号・シェイプ名が有効な前提条件。変わったら別のキーを指し得るため全解除する
        private float  _selectionFps;
        private string _selectionSmrPath;

        // フレームごとの総キー数キャッシュ（↔ ハンドルの全選択判定用・サブフレーム重複は除去）
        private readonly Dictionary<int, int> _frameKeyCounts = new Dictionary<int, int>();
        private int _frameKeyCountsCurveVersion = -1;
        private AnimationClip _frameKeyCountsClip;

        // ジェスチャ単位の Undo 用元カーブ退避（SingleKey / SingleFrame / Selection 共通）
        private KeyDragMode _dragMode = KeyDragMode.None;
        private bool _dragClickedSelectedKey;
        private bool _dragMovedAny;
        private readonly Dictionary<string, AnimationCurve> _dragOriginals
            = new Dictionary<string, AnimationCurve>(StringComparer.Ordinal);
        private VisualElement _dragCaptureElement;
        private int _dragCapturePointerId = -1;

        // ─── Marquee selection state ──────────────────────────────────────────
        private VisualElement _marqueeBox;
        private bool    _marqueePending;
        private bool    _marqueeActive;
        private bool    _marqueeAdditive;
        private Vector2 _marqueeStartLocal;
        private Vector2 _marqueeCurrentPanelPos;
        private int     _marqueePointerId = -1;
        private readonly List<(string shape, int frame)> _marqueeBaseSnapshot = new List<(string, int)>();
        private IVisualElementScheduledItem _marqueeAutoScrollTask;

        private const float MARQUEE_AUTOSCROLL_MARGIN = 20f;
        private const float MARQUEE_AUTOSCROLL_SPEED  = 10f;

        // ─── Selection lifecycle / sync ───────────────────────────────────────

        private void HookUndoForSelection()
        {
            Undo.undoRedoPerformed -= OnUndoRedoPerformed;
            Undo.undoRedoPerformed += OnUndoRedoPerformed;
        }

        private void UnhookUndoForSelection()
        {
            Undo.undoRedoPerformed -= OnUndoRedoPerformed;
        }

        private void OnUndoRedoPerformed()
        {
            // ドラッグ中に Undo が走った場合は退避カーブを破棄し、誤ったコミットを防ぐ
            FinishKeyDrag(commitUndo: false);
            CancelMarquee();
            ClearSelection();
            MarkTimeDirty();
            RefreshActionHandleSelectionVisuals();
        }

        private void ClearSelection()
        {
            _selectedKeys.Clear();
            _selectionAnchor   = null;
            _actionAnchorFrame = -1;
            UpdateSelectionBadge();
            RefreshActionHandleSelectionVisuals();
        }

        private void SanitizeSelection()
        {
            var m = _mode.ClipModel;
            if (!Mathf.Approximately(_selectionFps, m.FPS) || _selectionSmrPath != m.SmrPath)
            {
                _selectionFps     = m.FPS;
                _selectionSmrPath = m.SmrPath;
                ClearSelection();
                return;
            }
            if (_selectedKeys.IsEmpty) return;
            if (_selectedKeys.PruneInvalid(m))
            {
                if (_selectedKeys.IsEmpty)
                {
                    _selectionAnchor   = null;
                    _actionAnchorFrame = -1;
                }
                UpdateSelectionBadge();
                RefreshActionHandleSelectionVisuals();
            }
        }

        private void UpdateSelectionBadge()
        {
            if (_selectionBadge == null) return;
            int count = _selectedKeys.TotalCount;
            if (count > 0)
            {
                _selectionBadge.text = DenEmoLoc.Tf("ui.timeline.selectedCount", count);
                _selectionBadge.style.display = DisplayStyle.Flex;
            }
            else
            {
                _selectionBadge.style.display = DisplayStyle.None;
            }
        }

        private void SelectAllKeys()
        {
            var m = _mode.ClipModel;
            if (m.Clip == null) return;
            _selectedKeys.Clear();
            var tracks = m.Tracks;
            for (int i = 0; i < tracks.Count; i++)
            {
                var track = tracks[i];
                var times = track.KeyTimes;
                for (int k = 0; k < times.Length; k++)
                    _selectedKeys.Add(track.ShapeName, m.TimeToFrame(times[k]));
            }
            UpdateSelectionBadge();
            RefreshActionHandleSelectionVisuals();
            MarkTimeDirty();
        }

        // ─── Frame total key counts cache (for ↔ handle selection) ────────────

        private void EnsureFrameKeyCounts()
        {
            var m = _mode.ClipModel;
            if (m.Clip == null)
            {
                _frameKeyCounts.Clear();
                _frameKeyCountsClip = null;
                _frameKeyCountsCurveVersion = -1;
                return;
            }
            if (ReferenceEquals(_frameKeyCountsClip, m.Clip) && _frameKeyCountsCurveVersion == m.CurveVersion)
                return;

            _frameKeyCounts.Clear();
            _frameKeyCountsClip = m.Clip;
            _frameKeyCountsCurveVersion = m.CurveVersion;

            var tracks = m.Tracks;
            for (int i = 0; i < tracks.Count; i++)
            {
                var times = tracks[i].KeyTimes;
                int lastFrame = int.MinValue;
                for (int k = 0; k < times.Length; k++)
                {
                    int f = m.TimeToFrame(times[k]);
                    if (f == lastFrame) continue; // サブフレーム重複を除去して 1 トラック 1 フレーム 1 件として数える
                    lastFrame = f;
                    _frameKeyCounts[f] = _frameKeyCounts.TryGetValue(f, out int c) ? c + 1 : 1;
                }
            }
        }

        private bool IsFrameFullySelected(int frame)
        {
            if (_selectedKeys.IsEmpty) return false;
            EnsureFrameKeyCounts();
            return _frameKeyCounts.TryGetValue(frame, out int total)
                && total > 0
                && _selectedKeys.CountAtFrame(frame) == total;
        }

        private void RefreshActionHandleSelectionVisuals()
        {
            if (_mode?.ClipModel?.Clip == null) return;
            var m = _mode.ClipModel;
            for (int i = 0; i < _actionKeys.Count; i++)
            {
                var w = _actionKeys[i];
                if (w.Handle.style.display == DisplayStyle.None) continue;
                int frame = m.TimeToFrame(w.Time);
                w.Handle.EnableInClassList("dennoko-tl-action-handle--selected", IsFrameFullySelected(frame));
            }
        }

        // ─── Click selection helpers ──────────────────────────────────────────

        private void HandleKeyCtrlClick(string shapeName, int frame)
        {
            // 直前に通常クリックしたキーも選択に含める。同じキーなら直後の Toggle で打ち消されるため除外し、
            // 削除・移動で既に存在しないキーも加えない
            if (_selectedKeys.IsEmpty && _selectionAnchor.HasValue)
            {
                var (anchorShape, anchorFrame) = _selectionAnchor.Value;
                bool isClickedKey = anchorShape == shapeName && anchorFrame == frame;
                var m = _mode.ClipModel;
                if (!isClickedKey && m.HasKeyframeAt(anchorShape, m.FrameToTime(anchorFrame)))
                    _selectedKeys.Add(anchorShape, anchorFrame);
            }

            _selectedKeys.Toggle(shapeName, frame);
            // 最後の 1 件を解除した場合は起点も消す（次の Ctrl+クリックで解除したキーが復活しないように）
            if (_selectedKeys.IsEmpty) _selectionAnchor = null;
            else                       _selectionAnchor = (shapeName, frame);
            UpdateSelectionBadge();
            RefreshActionHandleSelectionVisuals();
            MarkTimeDirty();
            _window.Repaint();
        }

        private void HandleKeyShiftClick(string shapeName, int frame)
        {
            var m = _mode.ClipModel;
            if (!_selectionAnchor.HasValue)
            {
                _selectedKeys.Clear();
                _selectedKeys.Add(shapeName, frame);
                _selectionAnchor = (shapeName, frame);
            }
            else
            {
                var anchor = _selectionAnchor.Value;
                var tracks = m.Tracks;
                int idxA = FindTrackIndex(tracks, anchor.shapeName);
                int idxB = FindTrackIndex(tracks, shapeName);
                if (idxA < 0) idxA = idxB;
                if (idxB < 0) idxB = idxA;
                if (idxA >= 0)
                {
                    int minT = Mathf.Min(idxA, idxB);
                    int maxT = Mathf.Max(idxA, idxB);
                    int minF = Mathf.Min(anchor.frame, frame);
                    int maxF = Mathf.Max(anchor.frame, frame);

                    _selectedKeys.Clear();
                    for (int ti = minT; ti <= maxT; ti++)
                    {
                        var tr = tracks[ti];
                        var times = tr.KeyTimes;
                        for (int k = 0; k < times.Length; k++)
                        {
                            int f = m.TimeToFrame(times[k]);
                            if (f >= minF && f <= maxF)
                                _selectedKeys.Add(tr.ShapeName, f);
                        }
                    }
                }
            }
            UpdateSelectionBadge();
            RefreshActionHandleSelectionVisuals();
            MarkTimeDirty();
            _window.Repaint();
        }

        private void HandleActionCtrlClick(int frame)
        {
            var m = _mode.ClipModel;
            bool full = IsFrameFullySelected(frame);
            var tracks = m.Tracks;
            float t = m.FrameToTime(frame);
            for (int i = 0; i < tracks.Count; i++)
            {
                var tr = tracks[i];
                if (!m.HasKeyframeAt(tr.ShapeName, t)) continue;
                if (full) _selectedKeys.Remove(tr.ShapeName, frame);
                else      _selectedKeys.Add(tr.ShapeName, frame);
            }
            _actionAnchorFrame = frame;
            UpdateSelectionBadge();
            RefreshActionHandleSelectionVisuals();
            MarkTimeDirty();
            _window.Repaint();
        }

        private void HandleActionShiftClick(int frame)
        {
            var m = _mode.ClipModel;
            int startF = _actionAnchorFrame >= 0 ? Mathf.Min(_actionAnchorFrame, frame) : frame;
            int endF   = _actionAnchorFrame >= 0 ? Mathf.Max(_actionAnchorFrame, frame) : frame;
            if (_actionAnchorFrame < 0) _actionAnchorFrame = frame;

            _selectedKeys.Clear();
            var tracks = m.Tracks;
            for (int i = 0; i < tracks.Count; i++)
            {
                var tr = tracks[i];
                var times = tr.KeyTimes;
                for (int k = 0; k < times.Length; k++)
                {
                    int f = m.TimeToFrame(times[k]);
                    if (f >= startF && f <= endF)
                        _selectedKeys.Add(tr.ShapeName, f);
                }
            }
            UpdateSelectionBadge();
            RefreshActionHandleSelectionVisuals();
            MarkTimeDirty();
            _window.Repaint();
        }

        private static int FindTrackIndex(IReadOnlyList<AnimationTrack> tracks, string shapeName)
        {
            for (int i = 0; i < tracks.Count; i++)
                if (tracks[i].ShapeName == shapeName) return i;
            return -1;
        }

        // ─── Unified gesture undo for key drags ───────────────────────────────

        private void CaptureDragOriginals()
        {
            if (_dragOriginals.Count > 0) return;
            var m = _mode.ClipModel;
            if (m.Clip == null) return;

            if (_dragMode == KeyDragMode.SingleKey && !string.IsNullOrEmpty(_dragShape))
            {
                _dragOriginals[_dragShape] = _mode.Editor.GetCurveCopy(_dragShape);
            }
            else if (_dragMode == KeyDragMode.SingleFrame)
            {
                float t = m.FrameToTime(_dragFrame);
                var tracks = m.Tracks;
                for (int i = 0; i < tracks.Count; i++)
                {
                    var tr = tracks[i];
                    if (m.HasKeyframeAt(tr.ShapeName, t))
                        _dragOriginals[tr.ShapeName] = _mode.Editor.GetCurveCopy(tr.ShapeName);
                }
            }
            else if (_dragMode == KeyDragMode.Selection)
            {
                foreach (var kv in _selectedKeys.ByShape)
                {
                    if (kv.Value.Count > 0)
                        _dragOriginals[kv.Key] = _mode.Editor.GetCurveCopy(kv.Key);
                }
            }
        }

        /// <summary>
        /// 単一キー・↔ ハンドル・複数選択ドラッグ共通の終了処理。
        /// 二重確定を防ぎつつ、実移動があった場合のみ CommitGestureUndo で 1 回の Undo 操作にまとめる。
        /// </summary>
        private void FinishKeyDrag(bool commitUndo)
        {
            if (!_draggingKey) return;

            var mode      = _dragMode;
            bool movedAny = _dragMovedAny;
            var captureEl = _dragCaptureElement;
            int pointerId = _dragCapturePointerId;

            _draggingKey            = false;
            _dragKeyMoved           = false;
            _dragMovedAny           = false;
            _dragClickedSelectedKey = false;
            _dragMode               = KeyDragMode.None;
            _dragShape              = null;
            _dragCaptureElement     = null;
            _dragCapturePointerId   = -1;

            if (captureEl != null && pointerId >= 0 && captureEl.HasPointerCapture(pointerId))
                captureEl.ReleasePointer(pointerId);

            if (commitUndo && movedAny && _dragOriginals.Count > 0)
            {
                string label = mode == KeyDragMode.SingleKey   ? "Move Keyframe"
                             : mode == KeyDragMode.SingleFrame ? "Move All Keyframes"
                             : "Move Keyframes";
                _mode.Editor.CommitGestureUndo(_dragOriginals, label);
                _mode.Preview.SampleAt(_mode.ClipModel.CurrentTime);
                _lastCurveVersion = _mode.ClipModel.CurveVersion;
                RefreshActionHandleSelectionVisuals();
                MarkTimeDirty();
                LayoutActionRow();
                _window?.Repaint();
            }

            _dragOriginals.Clear();
        }

        // ─── Marquee selection（仮想化トラック領域上の矩形選択） ────────────────

        private void BuildMarqueeSupport()
        {
            _marqueeBox = new VisualElement();
            _marqueeBox.AddToClassList("dennoko-tl-marquee");
            _marqueeBox.pickingMode = PickingMode.Ignore;
            _marqueeBox.style.display = DisplayStyle.None;
            _trackVirtualContainer.Add(_marqueeBox);

            _trackVirtualContainer.RegisterCallback<PointerDownEvent>(OnMarqueePointerDown);
            _trackVirtualContainer.RegisterCallback<PointerMoveEvent>(OnMarqueePointerMove);
            _trackVirtualContainer.RegisterCallback<PointerUpEvent>(OnMarqueePointerUp);
            _trackVirtualContainer.RegisterCallback<PointerCancelEvent>(_ => CancelMarquee());
            _trackVirtualContainer.RegisterCallback<PointerCaptureOutEvent>(_ => CancelMarquee());
        }

        private void OnMarqueePointerDown(PointerDownEvent evt)
        {
            if (evt.button != 0) return;
            if (_mode?.ClipModel?.Clip == null) return;
            // 左パネル（ラベル・ボタン）上ではマーキーを開始しない
            if (evt.localPosition.x < _labelWidth) return;

            _marqueePending         = true;
            _marqueeActive          = false;
            _marqueeAdditive        = evt.ctrlKey || evt.commandKey || evt.shiftKey;
            _marqueeStartLocal      = new Vector2(evt.localPosition.x, evt.localPosition.y);
            _marqueeCurrentPanelPos = new Vector2(evt.position.x, evt.position.y);
            _marqueePointerId       = evt.pointerId;

            _marqueeBaseSnapshot.Clear();
            if (_marqueeAdditive)
            {
                foreach (var kv in _selectedKeys.ByShape)
                    foreach (int f in kv.Value)
                        _marqueeBaseSnapshot.Add((kv.Key, f));
            }

            _trackVirtualContainer.CapturePointer(evt.pointerId);
            evt.StopPropagation();
        }

        private void OnMarqueePointerMove(PointerMoveEvent evt)
        {
            if (!_marqueePending && !_marqueeActive) return;
            if ((evt.pressedButtons & 1) == 0)
            {
                FinishMarquee();
                return;
            }

            _marqueeCurrentPanelPos = new Vector2(evt.position.x, evt.position.y);
            var curLocal = new Vector2(evt.localPosition.x, evt.localPosition.y);

            if (!_marqueeActive)
            {
                if (Vector2.Distance(curLocal, _marqueeStartLocal) < KEY_DRAG_THRESHOLD_PX)
                    return;
                _marqueeActive = true;
                _marqueeBox.style.display = DisplayStyle.Flex;
                StartMarqueeAutoScroll();
            }

            UpdateMarqueeSelection(curLocal);
            evt.StopPropagation();
        }

        private void OnMarqueePointerUp(PointerUpEvent evt)
        {
            if (!_marqueePending && !_marqueeActive) return;
            bool wasActive = _marqueeActive;
            FinishMarquee();

            // 4px 未満の単クリック（余白クリック）は選択を全解除する
            if (!wasActive && !_marqueeAdditive)
            {
                ClearSelection();
                MarkTimeDirty();
                _window.Repaint();
            }
            evt.StopPropagation();
        }

        private void FinishMarquee()
        {
            StopMarqueeAutoScroll();
            // ReleasePointer が PointerCaptureOut → CancelMarquee を呼ぶため、先に状態を落として再入を防ぐ
            int pointerId = _marqueePointerId;
            _marqueePending   = false;
            _marqueeActive    = false;
            _marqueePointerId = -1;
            if (pointerId >= 0 && _trackVirtualContainer.HasPointerCapture(pointerId))
                _trackVirtualContainer.ReleasePointer(pointerId);
            if (_marqueeBox != null) _marqueeBox.style.display = DisplayStyle.None;
        }

        private void CancelMarquee()
        {
            if (!_marqueePending && !_marqueeActive) return;
            FinishMarquee();
        }

        private void StartMarqueeAutoScroll()
        {
            StopMarqueeAutoScroll();
            _marqueeAutoScrollTask = _root.schedule.Execute(TickMarqueeAutoScroll).Every(16);
        }

        private void StopMarqueeAutoScroll()
        {
            _marqueeAutoScrollTask?.Pause();
            _marqueeAutoScrollTask = null;
        }

        private void TickMarqueeAutoScroll()
        {
            if (!_marqueeActive || _tracksScroll?.contentViewport == null)
            {
                StopMarqueeAutoScroll();
                return;
            }

            var vpRect = _tracksScroll.contentViewport.worldBound;
            float deltaY = 0f;
            if (_marqueeCurrentPanelPos.y < vpRect.yMin + MARQUEE_AUTOSCROLL_MARGIN)
                deltaY = -MARQUEE_AUTOSCROLL_SPEED;
            else if (_marqueeCurrentPanelPos.y > vpRect.yMax - MARQUEE_AUTOSCROLL_MARGIN)
                deltaY = MARQUEE_AUTOSCROLL_SPEED;

            if (Mathf.Approximately(deltaY, 0f)) return;

            var offset = _tracksScroll.scrollOffset;
            float maxScroll = Mathf.Max(0f, _trackVirtualContainer.layout.height - vpRect.height);
            float nextY = Mathf.Clamp(offset.y + deltaY, 0f, maxScroll);
            if (Mathf.Approximately(nextY, offset.y)) return;

            _tracksScroll.scrollOffset = new Vector2(offset.x, nextY);
            UpdateVisibleTrackRows(forceRebind: false);

            Vector2 curLocal = _trackVirtualContainer.WorldToLocal(_marqueeCurrentPanelPos);
            UpdateMarqueeSelection(curLocal);
        }

        private float GetTrackLaneWidth()
        {
            for (int i = 0; i < _visibleTrackPoolCount && i < _trackPool.Count; i++)
            {
                float w = _trackPool[i].Lane.contentRect.width;
                if (w > 1f) return w;
            }
            float totalW = _trackVirtualContainer != null ? _trackVirtualContainer.contentRect.width : 0f;
            float fallback = totalW - _labelWidth - RIGHT_PADDING;
            if (fallback > 1f) return fallback;
            return _rulerLane != null ? _rulerLane.contentRect.width : 0f;
        }

        private void UpdateMarqueeSelection(Vector2 curLocal)
        {
            var m = _mode.ClipModel;
            if (m.Clip == null) return;
            var tracks = m.Tracks;
            if (tracks.Count == 0) return;

            float laneW = GetTrackLaneWidth();
            if (laneW <= 1f) return;

            // 描画枠の左端は左パネル（_labelWidth）でクランプし、名前やボタンに被らないようにする
            float clampedStartX = Mathf.Max(_labelWidth, _marqueeStartLocal.x);
            float clampedCurX   = Mathf.Max(_labelWidth, curLocal.x);
            float maxLaneRight  = _labelWidth + laneW;
            float minX = Mathf.Clamp(Mathf.Min(clampedStartX, clampedCurX), _labelWidth, maxLaneRight);
            float maxX = Mathf.Clamp(Mathf.Max(clampedStartX, clampedCurX), _labelWidth, maxLaneRight);

            float maxYLimit = tracks.Count * TRACK_ROW_HEIGHT;
            float minY = Mathf.Clamp(Mathf.Min(_marqueeStartLocal.y, curLocal.y), 0f, maxYLimit);
            float maxY = Mathf.Clamp(Mathf.Max(_marqueeStartLocal.y, curLocal.y), 0f, maxYLimit);

            _marqueeBox.style.left   = minX;
            _marqueeBox.style.top    = minY;
            _marqueeBox.style.width  = Mathf.Max(1f, maxX - minX);
            _marqueeBox.style.height = Mathf.Max(1f, maxY - minY);
            _marqueeBox.BringToFront();

            int minTrack = Mathf.Clamp(Mathf.FloorToInt(minY / TRACK_ROW_HEIGHT), 0, tracks.Count - 1);
            int maxTrack = Mathf.Clamp(Mathf.FloorToInt(Mathf.Max(0f, maxY - 0.01f) / TRACK_ROW_HEIGHT), 0, tracks.Count - 1);

            // 判定の余裕はダイヤの見た目の半径（px）とする。フレーム単位の許容誤差を使うと、
            // 拡大時に枠から大きく離れたキーまで選択されてしまう
            float tMin = XToTime(minX - _labelWidth - DIAMOND_SIZE, laneW);
            float tMax = XToTime(maxX - _labelWidth + DIAMOND_SIZE, laneW);
            const float tol = 1e-4f; // 浮動小数点誤差の吸収のみ

            _selectedKeys.Clear();
            if (_marqueeAdditive)
            {
                for (int i = 0; i < _marqueeBaseSnapshot.Count; i++)
                    _selectedKeys.Add(_marqueeBaseSnapshot[i].shape, _marqueeBaseSnapshot[i].frame);
            }

            for (int ti = minTrack; ti <= maxTrack; ti++)
            {
                var tr    = tracks[ti];
                var times = tr.KeyTimes;
                if (times.Length == 0) continue;

                int startIdx = Array.BinarySearch(times, tMin - tol);
                if (startIdx < 0) startIdx = ~startIdx;
                for (int k = startIdx; k < times.Length; k++)
                {
                    if (times[k] > tMax + tol) break;
                    if (times[k] >= tMin - tol)
                        _selectedKeys.Add(tr.ShapeName, m.TimeToFrame(times[k]));
                }
            }

            UpdateSelectionBadge();
            RefreshActionHandleSelectionVisuals();
            MarkTimeDirty();
            _window.Repaint();
        }
    }
}
