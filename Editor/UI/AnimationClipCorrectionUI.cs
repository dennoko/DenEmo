using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEditor.UIElements;
using UnityEngine;
using UnityEngine.UIElements;
using DenEmo.Models;
using DenEmo.Core;

namespace DenEmo.UI
{
    /// <summary>
    /// クリップ内の各シェイプキー値レンジを再マップする折りたたみセクション（UI Toolkit）。
    /// カード全体を .dennoko-details（DennokoBlockUI.BindDetails）にし、閉じている間は補正中の件数を要約チップで出す。
    ///
    /// 各キーフレーム値 v に対して: new_v = v * (max - min) / 100 + min
    ///
    /// max=100 / min=0（既定値）のシェイプは変更されない。
    /// max=80 にすると全値が [0, 80] にスケールされる。
    /// min=20 にすると全値が [20, 100] にスケールされる。
    /// </summary>
    public class AnimationClipCorrectionUI
    {
        private const float ROW_HEIGHT = 23f;

        private class CorrectionRowWidget
        {
            public VisualElement Root;
            public Label         Label;
            public FloatField    MinField;
            public FloatField    MaxField;
            public string        ShapeName;
            public int           BoundIndex = -1;
        }

        private bool _expanded = false;
        private readonly Dictionary<string, float> _minValues = new Dictionary<string, float>();
        private readonly Dictionary<string, float> _maxValues = new Dictionary<string, float>();

        // Bind で配線される参照
        private AnimationClipModel         _clipModel;
        private AnimationClipEditor        _editor;
        private AnimationPreviewController _preview;
        private Func<bool>                 _hasTarget;
        private Action<string, int>        _setStatus;
        private EditorWindow               _window;

        // UI 要素
        private VisualElement _card;
        private VisualElement _details;
        private VisualElement _chips;
        private Label         _title;
        private Button        _apply;
        private int           _chipCount = -1;
        private Label         _desc, _empty, _colShape, _colMin, _colMax;
        private ScrollView    _rows;
        private VisualElement _virtualHost;

        // 仮想化行プール
        private readonly List<CorrectionRowWidget> _rowPool     = new List<CorrectionRowWidget>();
        private readonly HashSet<int>              _keptIndices = new HashSet<int>();
        private readonly List<CorrectionRowWidget> _freeRows    = new List<CorrectionRowWidget>();
        private int _lastFirstVisible = -1;
        private int _lastVisibleCount = -1;

        // 行リストの再構築判定
        private int           _rowsRevision = -1;
        private AnimationClip _rowsClip;

        // ─── Bind ─────────────────────────────────────────────────────────────

        public void Bind(
            VisualElement card,
            AnimationClipModel clipModel,
            AnimationClipEditor editor,
            AnimationPreviewController preview,
            Func<bool> hasTarget,
            Action<string, int> setStatus,
            EditorWindow window)
        {
            _card      = card;
            _clipModel = clipModel;
            _editor    = editor;
            _preview   = preview;
            _hasTarget = hasTarget;
            _setStatus = setStatus;
            _window    = window;

            _details  = card.Q<VisualElement>("correction-details");
            _title    = card.Q<Label>("correction-title");
            _chips    = card.Q<VisualElement>("correction-chips");
            _desc     = card.Q<Label>("correction-desc");
            _empty    = card.Q<Label>("correction-empty");
            _colShape = card.Q<Label>("correction-col-shape");
            _colMin   = card.Q<Label>("correction-col-min");
            _colMax   = card.Q<Label>("correction-col-max");
            _rows     = card.Q<ScrollView>("correction-rows");
            _apply    = card.Q<Button>("correction-apply");

            _virtualHost = new VisualElement();
            _virtualHost.AddToClassList("dennoko-list-virtual-host");
            _rows.Add(_virtualHost);
            _rows.verticalScroller.valueChanged += _ => UpdateVisibleRows(forceRebind: false);
            _rows.RegisterCallback<GeometryChangedEvent>(_ => UpdateVisibleRows(forceRebind: false));

            _apply.clicked += ApplyCorrection;
            DennokoBlockUI.BindDetails(_details, _expanded, open =>
            {
                if (_expanded == open) return;
                _expanded = open;
                Refresh();
            });

            // クリップの差し替え・キーフレーム編集・ターゲット変更を反映する
            card.schedule.Execute(Refresh).Every(250);

            RefreshLabels();
            Refresh();
        }

        /// <summary>言語切替時に呼ぶ。</summary>
        public void RefreshLabels()
        {
            if (_title == null) return;
            _title.text      = DenEmoLoc.T("ui.correction.title");
            _desc.text       = DenEmoLoc.T("ui.correction.desc");
            _empty.text      = DenEmoLoc.T("ui.correction.noTracks");
            _colShape.text   = DenEmoLoc.T("ui.correction.col.shape");
            _colMin.text     = DenEmoLoc.T("ui.correction.col.min");
            _colMax.text     = DenEmoLoc.T("ui.correction.col.max");
            _colMin.tooltip  = DenEmoLoc.T("ui.correction.col.min.tip");
            _colMax.tooltip  = DenEmoLoc.T("ui.correction.col.max.tip");
            _apply.text      = DenEmoLoc.T("ui.correction.apply");
            _chipCount       = -1; // チップの文言を次の Refresh で更新する
        }

        // ─── Refresh ──────────────────────────────────────────────────────────

        private void Refresh()
        {
            if (_card == null) return;

            bool visible = _clipModel.Clip != null && (_hasTarget == null || _hasTarget());
            _card.style.display = visible ? DisplayStyle.Flex : DisplayStyle.None;
            if (!visible) return;

            UpdateChips();
            if (!_expanded) return;

            if (_rowsRevision != _clipModel.Revision || !ReferenceEquals(_rowsClip, _clipModel.Clip))
                RebuildRows();
        }

        private void RebuildRows()
        {
            _rowsRevision = _clipModel.Revision;
            _rowsClip     = _clipModel.Clip;

            for (int i = 0; i < _rowPool.Count; i++)
            {
                BlurIfFocused(_rowPool[i].Root);
                _rowPool[i].ShapeName  = null;
                _rowPool[i].BoundIndex = -1;
            }

            var tracks = _clipModel.Tracks;
            bool hasTracks = tracks.Count > 0;
            _empty.style.display = hasTracks ? DisplayStyle.None : DisplayStyle.Flex;
            _rows.style.display  = hasTracks ? DisplayStyle.Flex : DisplayStyle.None;
            _apply.style.display = hasTracks ? DisplayStyle.Flex : DisplayStyle.None;

            _virtualHost.style.height = tracks.Count * ROW_HEIGHT;
            _lastFirstVisible = -1;
            _lastVisibleCount = -1;
            UpdateVisibleRows(forceRebind: true);
        }

        private void UpdateVisibleRows(bool forceRebind)
        {
            if (_virtualHost == null || _clipModel?.Clip == null || !_expanded) return;

            var tracks = _clipModel.Tracks;
            int total  = tracks.Count;

            float viewH = _rows.contentViewport != null ? _rows.contentViewport.layout.height : 0f;
            if (float.IsNaN(viewH) || viewH <= 1f) viewH = 240f;

            float scrollY = _rows.scrollOffset.y;
            if (float.IsNaN(scrollY) || scrollY < 0f) scrollY = 0f;
            float maxScroll = Mathf.Max(0f, total * ROW_HEIGHT - viewH);
            if (scrollY > maxScroll) scrollY = maxScroll;

            int first = total > 0 ? Mathf.Clamp(Mathf.FloorToInt(scrollY / ROW_HEIGHT) - 1, 0, total - 1) : 0;
            int visibleCount = total > 0 ? Mathf.Min(total - first, Mathf.CeilToInt(viewH / ROW_HEIGHT) + 3) : 0;

            if (!forceRebind && first == _lastFirstVisible && visibleCount == _lastVisibleCount)
                return;

            _lastFirstVisible = first;
            _lastVisibleCount = visibleCount;

            int last = first + visibleCount;
            _keptIndices.Clear();
            _freeRows.Clear();

            // Pass 1: 画面内に残っている行はそのまま保持し、画面外へ出た行は入力確定・フォーカス解除してから解放
            for (int i = 0; i < _rowPool.Count; i++)
            {
                var w   = _rowPool[i];
                int idx = w.BoundIndex;
                if (!forceRebind && idx >= first && idx < last && tracks[idx].ShapeName == w.ShapeName)
                {
                    _keptIndices.Add(idx);
                    w.Root.style.top = idx * ROW_HEIGHT;
                }
                else
                {
                    BlurIfFocused(w.Root);
                    w.BoundIndex         = -1;
                    w.ShapeName          = null;
                    w.Root.style.display = DisplayStyle.None;
                    _freeRows.Add(w);
                }
            }

            // Pass 2: 新たに表示範囲へ入った行に空きプール（不足分は新規生成）を割り当てる
            for (int idx = first; idx < last; idx++)
            {
                if (_keptIndices.Contains(idx)) continue;

                var w    = AcquireRowWidget();
                var name = tracks[idx].ShapeName;
                if (!_minValues.TryGetValue(name, out float min)) min = 0f;
                if (!_maxValues.TryGetValue(name, out float max)) max = 100f;

                w.BoundIndex = idx;
                w.ShapeName  = name;
                if (w.Label.text != name) w.Label.text = name;
                w.MinField.SetValueWithoutNotify(min);
                w.MaxField.SetValueWithoutNotify(max);
                w.Root.style.top     = idx * ROW_HEIGHT;
                w.Root.style.display = DisplayStyle.Flex;
            }
        }

        private CorrectionRowWidget AcquireRowWidget()
        {
            int n = _freeRows.Count;
            if (n > 0)
            {
                var reused = _freeRows[n - 1];
                _freeRows.RemoveAt(n - 1);
                return reused;
            }
            var created = CreateRowWidget();
            _rowPool.Add(created);
            return created;
        }

        private static void BlurIfFocused(VisualElement target)
        {
            if (target == null) return;
            var focused = target.panel?.focusController?.focusedElement as VisualElement;
            if (focused == null) return;
            for (var e = focused; e != null; e = e.parent)
            {
                if (e == target)
                {
                    focused.Blur();
                    return;
                }
            }
        }

        private CorrectionRowWidget CreateRowWidget()
        {
            var row = new VisualElement();
            row.AddToClassList("dennoko-correction-row");
            row.AddToClassList("dennoko-list-virtual-row");

            var label = new Label();
            label.AddToClassList("dennoko-col-grow");
            row.Add(label);

            var widget = new CorrectionRowWidget
            {
                Root  = row,
                Label = label,
            };

            widget.MinField = MakeRangeField(widget, _minValues);
            widget.MaxField = MakeRangeField(widget, _maxValues);
            row.Add(widget.MinField);
            row.Add(widget.MaxField);

            _virtualHost.Add(row);
            return widget;
        }

        /// <summary>既定値（min 0 / max 100）から変えたシェイプの件数を要約チップで出す。0 件ならチップを出さない。</summary>
        private void UpdateChips()
        {
            if (_chips == null) return;
            int count = 0;
            // 補正値が 1 件も入力されていなければ O(1) で終了（2000 トラックの全走査を回避）
            if (_minValues.Count > 0 || _maxValues.Count > 0)
            {
                var tracks = _clipModel.Tracks;
                for (int i = 0; i < tracks.Count; i++)
                {
                    string name = tracks[i].ShapeName;
                    bool minChanged = _minValues.TryGetValue(name, out float min) && !Mathf.Approximately(min, 0f);
                    bool maxChanged = _maxValues.TryGetValue(name, out float max) && !Mathf.Approximately(max, 100f);
                    if (minChanged || maxChanged) count++;
                }
            }
            if (count == _chipCount) return;
            _chipCount = count;
            _chips.Clear();
            if (count > 0)
                _chips.Add(DennokoBlockUI.Chip(null, DenEmoLoc.Tf("ui.correction.chip", count)));
        }

        private FloatField MakeRangeField(CorrectionRowWidget widget, Dictionary<string, float> store)
        {
            var field = new FloatField();
            field.RegisterValueChangedCallback(evt =>
            {
                if (string.IsNullOrEmpty(widget.ShapeName)) return;
                float clamped = Mathf.Clamp(evt.newValue, 0f, 100f);
                store[widget.ShapeName] = clamped;
                if (!Mathf.Approximately(clamped, evt.newValue))
                    field.SetValueWithoutNotify(clamped);
            });
            return field;
        }

        // ─── Apply ────────────────────────────────────────────────────────────

        private void ApplyCorrection()
        {
            if (_clipModel.Clip == null) return;

            bool changed = _editor.ApplyValueCorrection(_minValues, _maxValues);
            if (changed)
            {
                if (_preview.IsActive)
                    _preview.SampleAt(_clipModel.CurrentTime);
                _setStatus?.Invoke(DenEmoLoc.T("status.correction.applied"), 1);
            }
            else
            {
                _setStatus?.Invoke(DenEmoLoc.T("status.correction.none"), 0);
            }
            _window?.Repaint();
        }
    }
}
