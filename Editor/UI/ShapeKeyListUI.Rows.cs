using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;
using DenEmo.Models;

namespace DenEmo.UI
{
    public partial class ShapeKeyListUI
    {
        // ─── バインディング（仮想化プールで再利用する） ────────────────────────

        private class MeshHeaderBinding
        {
            public Label Label;
            public int   BoundPlanIndex = -1;
        }

        private class RowBinding
        {
            public VisualElement Root;
            public VisualElement Indent;
            public ShapeKeyItem  Left;
            public ShapeKeyItem  Right; // Merged 行のみ非 null
            public Slider Slider;
            public Toggle Include;
            public Button Fav, Zero, Key;
            public Label  Name;
            public bool   Dragging;
            public bool   DragUndoDone;
            public float  DragStartLeft;
            public float  DragStartRight;
            public int    BoundPlanIndex = -1;
        }

        private class GroupBinding
        {
            public VisualElement Root;
            public int    Start, End;
            public string CollapseKey;
            public Button Fold;
            public Label  Label;
            public Label  Count;
            public Toggle Toggle;
            public int    BoundPlanIndex = -1;
        }

        // ─── 仮想化レイアウト更新 ─────────────────────────────────────────────

        private void RebuildRows()
        {
            if (_virtualHost == null) return;
            _anyDragging = false;
            for (int i = 0; i < _rowPool.Count; i++)
            {
                // 入力中の行がある場合は元のシェイプへ確定させてからフォーカスを外す
                BlurIfFocused(_rowPool[i].Root);
                _rowPool[i].Dragging       = false;
                _rowPool[i].Left           = null;
                _rowPool[i].Right          = null;
                _rowPool[i].BoundPlanIndex = -1;
            }
            for (int i = 0; i < _groupPool.Count; i++)
            {
                BlurIfFocused(_groupPool[i].Root);
                _groupPool[i].CollapseKey    = null;
                _groupPool[i].BoundPlanIndex = -1;
            }
            for (int i = 0; i < _meshHeaderPool.Count; i++)
                _meshHeaderPool[i].BoundPlanIndex = -1;

            _virtualHost.style.height = _plan.Count * VIRTUAL_ROW_HEIGHT;
            _lastFirstVisible = -1;
            _lastVisibleCount = -1;
            UpdateVisibleRows(forceRebind: true);
        }

        /// <summary>
        /// ビューポートに表示中の行だけを維持・再利用して配置する。
        /// 画面内に残っている行は同じ VisualElement を保ち（スクロール中に数値入力欄のフォーカスが
        /// 別シェイプへ移らない）、画面外へ出た行だけは再割り当て前に入力を確定してフォーカスを外す。
        /// </summary>
        private void UpdateVisibleRows(bool forceRebind)
        {
            if (_virtualHost == null || _rowsScroll == null) return;
            // スライダードラッグ中はキャプチャ中の要素を再利用しない
            if (!forceRebind && _anyDragging) return;

            int total = _plan.Count;
            float viewH = _rowsScroll.contentViewport != null ? _rowsScroll.contentViewport.layout.height : 0f;
            if (float.IsNaN(viewH) || viewH <= 1f) viewH = 450f;

            float scrollY = _rowsScroll.scrollOffset.y;
            if (float.IsNaN(scrollY) || scrollY < 0f) scrollY = 0f;
            float maxScroll = Mathf.Max(0f, total * VIRTUAL_ROW_HEIGHT - viewH);
            if (scrollY > maxScroll) scrollY = maxScroll;

            int first = total > 0 ? Mathf.Clamp(Mathf.FloorToInt(scrollY / VIRTUAL_ROW_HEIGHT) - 2, 0, total - 1) : 0;
            int visibleCount = total > 0 ? Mathf.Min(total - first, Mathf.CeilToInt(viewH / VIRTUAL_ROW_HEIGHT) + 5) : 0;

            if (!forceRebind && first == _lastFirstVisible && visibleCount == _lastVisibleCount)
                return;

            _lastFirstVisible = first;
            _lastVisibleCount = visibleCount;

            int last = first + visibleCount;
            _keptPlanIndices.Clear();
            _freeMeshHeaders.Clear();
            _freeGroups.Clear();
            _freeRows.Clear();
            _activeGroups.Clear();
            _activeRows.Clear();

            // Pass 1: 引き続き表示範囲内にあり項目も一致する行はそのまま維持し、範囲外は解放する
            for (int i = 0; i < _meshHeaderPool.Count; i++)
            {
                var mh  = _meshHeaderPool[i];
                int idx = mh.BoundPlanIndex;
                if (!forceRebind && idx >= first && idx < last
                    && _plan[idx].Kind == RowKind.MeshHeader
                    && _plan[idx].Text == mh.Label.text)
                {
                    _keptPlanIndices.Add(idx);
                    mh.Label.style.top = idx * VIRTUAL_ROW_HEIGHT;
                }
                else
                {
                    mh.BoundPlanIndex      = -1;
                    mh.Label.style.display = DisplayStyle.None;
                    _freeMeshHeaders.Add(mh);
                }
            }

            for (int i = 0; i < _groupPool.Count; i++)
            {
                var g   = _groupPool[i];
                int idx = g.BoundPlanIndex;
                if (!forceRebind && idx >= first && idx < last
                    && _plan[idx].Kind == RowKind.GroupHeader
                    && _plan[idx].CollapseKey == g.CollapseKey)
                {
                    var e = _plan[idx];
                    g.Start          = e.SegStart;
                    g.End            = e.SegEnd;
                    g.Root.style.top = idx * VIRTUAL_ROW_HEIGHT;
                    _keptPlanIndices.Add(idx);
                    _activeGroups.Add(g);
                }
                else
                {
                    BlurIfFocused(g.Root);
                    g.BoundPlanIndex      = -1;
                    g.CollapseKey         = null;
                    g.Root.style.display  = DisplayStyle.None;
                    _freeGroups.Add(g);
                }
            }

            for (int i = 0; i < _rowPool.Count; i++)
            {
                var b   = _rowPool[i];
                int idx = b.BoundPlanIndex;
                bool keep = false;
                if (!forceRebind && idx >= first && idx < last)
                {
                    var e = _plan[idx];
                    keep = (e.Kind == RowKind.Single && ReferenceEquals(b.Left, e.Item) && b.Right == null)
                        || (e.Kind == RowKind.Merged && ReferenceEquals(b.Left, e.Item) && ReferenceEquals(b.Right, e.Right));
                }

                if (keep)
                {
                    b.Root.style.top = idx * VIRTUAL_ROW_HEIGHT;
                    _keptPlanIndices.Add(idx);
                    _activeRows.Add(b);
                }
                else
                {
                    // 再割り当て前に、フォーカス中の入力を元のシェイプへ確定させてから解除する
                    BlurIfFocused(b.Root);
                    b.BoundPlanIndex     = -1;
                    b.Left               = null;
                    b.Right              = null;
                    b.Root.style.display = DisplayStyle.None;
                    _freeRows.Add(b);
                }
            }

            // Pass 2: 新たに表示範囲へ入った行に空きプール（不足分は新規生成）を割り当てる
            for (int planIndex = first; planIndex < last; planIndex++)
            {
                if (_keptPlanIndices.Contains(planIndex)) continue;

                var e     = _plan[planIndex];
                float top = planIndex * VIRTUAL_ROW_HEIGHT;

                switch (e.Kind)
                {
                    case RowKind.MeshHeader:
                        BindMeshHeader(AcquireMeshHeader(), e.Text, planIndex, top);
                        break;
                    case RowKind.GroupHeader:
                    {
                        var g = AcquireGroupHeader();
                        BindGroupHeader(g, e, planIndex, top);
                        _activeGroups.Add(g);
                        break;
                    }
                    case RowKind.Single:
                    {
                        var b = AcquireShapeRow();
                        BindShapeRow(b, e.Item, null, e.Item.Name, e.Indent, planIndex, top);
                        _activeRows.Add(b);
                        break;
                    }
                    case RowKind.Merged:
                    {
                        var b = AcquireShapeRow();
                        BindShapeRow(b, e.Item, e.Right, e.Text + "_LR", e.Indent, planIndex, top);
                        _activeRows.Add(b);
                        break;
                    }
                }
            }

            // スクロール直後に新規バインドされた行の動的状態（アイコン・件数・値等）を即座に同期する
            if (!forceRebind) SyncDynamicState();
        }

        /// <summary>target 配下にキーボードフォーカスがある場合、Blur して入力確定とフォーカス解除を行う。</summary>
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

        // ─── プール取得・生成・バインド ───────────────────────────────────────

        private MeshHeaderBinding AcquireMeshHeader()
        {
            int n = _freeMeshHeaders.Count;
            if (n > 0)
            {
                var reused = _freeMeshHeaders[n - 1];
                _freeMeshHeaders.RemoveAt(n - 1);
                return reused;
            }

            var label = new Label();
            label.AddToClassList("dennoko-section-title");
            label.AddToClassList("dennoko-list-mesh-header");
            label.AddToClassList("dennoko-list-virtual-row");
            _virtualHost.Add(label);

            var mh = new MeshHeaderBinding { Label = label };
            _meshHeaderPool.Add(mh);
            return mh;
        }

        private static void BindMeshHeader(MeshHeaderBinding mh, string text, int planIndex, float top)
        {
            mh.BoundPlanIndex = planIndex;
            if (mh.Label.text != text) mh.Label.text = text;
            mh.Label.style.top     = top;
            mh.Label.style.display = DisplayStyle.Flex;
        }

        private GroupBinding AcquireGroupHeader()
        {
            int n = _freeGroups.Count;
            if (n > 0)
            {
                var reused = _freeGroups[n - 1];
                _freeGroups.RemoveAt(n - 1);
                return reused;
            }

            var header = new VisualElement();
            header.AddToClassList("dennoko-list-group-header");
            header.AddToClassList("dennoko-list-virtual-row");

            var fold = new Button();
            fold.AddToClassList("dennoko-icon-button");
            fold.AddToClassList("dennoko-group-fold");
            var label = new Label();
            label.AddToClassList("dennoko-group-label");
            var count = new Label();
            count.AddToClassList("dennoko-group-count");
            var toggle = new Toggle();
            toggle.AddToClassList("dennoko-row-include");

            header.Add(fold);
            header.Add(label);
            header.Add(count);
            header.Add(toggle);

            var gb = new GroupBinding
            {
                Root   = header,
                Fold   = fold,
                Label  = label,
                Count  = count,
                Toggle = toggle,
            };

            fold.clicked += () =>
            {
                if (string.IsNullOrEmpty(gb.CollapseKey)) return;
                if (!_collapsedGroups.Remove(gb.CollapseKey))
                    _collapsedGroups.Add(gb.CollapseKey);
                _structureDirty = true;
                TickStructureAndSync(); // クリックに即応して開閉する
            };

            toggle.RegisterValueChangedCallback(evt =>
            {
                if (_model == null || gb.End > _model.Items.Count || string.IsNullOrEmpty(gb.CollapseKey)) return;
                for (int i = gb.Start; i < gb.End; i++)
                {
                    var item = _model.Items[i];
                    if (!item.IsVrcExcluded(_model.IsAnimationMode) && !item.IsLipSyncShape) item.IsIncluded = evt.newValue;
                }
                OnIncludeFlagsChanged?.Invoke();
                SyncDynamicState();
            });

            _virtualHost.Add(header);
            _groupPool.Add(gb);
            return gb;
        }

        private static void BindGroupHeader(GroupBinding gb, RowEntry entry, int planIndex, float top)
        {
            gb.BoundPlanIndex = planIndex;
            gb.Start          = entry.SegStart;
            gb.End            = entry.SegEnd;
            gb.CollapseKey    = entry.CollapseKey;
            if (gb.Label.text != entry.Text) gb.Label.text = entry.Text;
            gb.Root.style.top     = top;
            gb.Root.style.display = DisplayStyle.Flex;
        }

        private RowBinding AcquireShapeRow()
        {
            int n = _freeRows.Count;
            if (n > 0)
            {
                var reused = _freeRows[n - 1];
                _freeRows.RemoveAt(n - 1);
                return reused;
            }

            var container = _rowTemplate != null ? (VisualElement)_rowTemplate.CloneTree() : new VisualElement();
            container.AddToClassList("dennoko-list-virtual-row");
            var row = container.Q<VisualElement>("shape-row") ?? container;

            var b = new RowBinding
            {
                Root    = container,
                Indent  = row.Q<VisualElement>("row-indent"),
                Fav     = row.Q<Button>("row-fav"),
                Include = row.Q<Toggle>("row-include"),
                Name    = row.Q<Label>("row-name"),
                Zero    = row.Q<Button>("row-zero"),
                Slider  = row.Q<Slider>("row-slider"),
                Key     = row.Q<Button>("row-key"),
            };

            b.Fav.clicked += () =>
            {
                if (b.Left == null) return;
                b.Left.IsFavorite = !b.Left.IsFavorite;
                OnFavoriteChanged?.Invoke(b.Left.Name, b.Left.IsFavorite);
                b.Fav.tooltip = DenEmoLoc.T(b.Left.IsFavorite ? "ui.fav.remove" : "ui.fav.add");
                SyncDynamicState();
            };

            b.Include.RegisterValueChangedCallback(evt =>
            {
                if (b.Left == null) return;
                b.Left.IsIncluded = evt.newValue;
                if (b.Right != null) b.Right.IsIncluded = evt.newValue;
                OnIncludeFlagsChanged?.Invoke();
                SyncDynamicState();
            });

            b.Zero.clicked += () => { if (b.Left != null) OnZeroClicked(b); };

            b.Slider.showInputField = true;
            b.Slider.RegisterValueChangedCallback(evt => { if (b.Left != null) OnRowSliderChanged(b, evt.newValue); });

            // ドラッグジェスチャの検出（Undo を 1 回に抑え、SMR 反映をスロットルする）
            var dragArea = b.Slider.Q(className: "unity-base-slider__drag-container") ?? (VisualElement)b.Slider;
            dragArea.RegisterCallback<PointerDownEvent>(_ => { if (b.Left != null) BeginRowDrag(b); }, TrickleDown.TrickleDown);
            b.Slider.RegisterCallback<PointerUpEvent>(_ => EndRowDrag(b), TrickleDown.TrickleDown);
            b.Slider.RegisterCallback<PointerCaptureOutEvent>(_ => EndRowDrag(b), TrickleDown.TrickleDown);

            b.Key.clicked += () => { if (b.Left != null) OnKeyframeClicked(b); };

            _virtualHost.Add(container);
            _rowPool.Add(b);
            return b;
        }

        private static void BindShapeRow(RowBinding b, ShapeKeyItem left, ShapeKeyItem right, string displayName, bool indent, int planIndex, float top)
        {
            bool changedItem = !ReferenceEquals(b.Left, left) || !ReferenceEquals(b.Right, right);
            b.BoundPlanIndex = planIndex;
            b.Left           = left;
            b.Right          = right;

            if (b.Indent != null)
                b.Indent.style.display = indent ? DisplayStyle.Flex : DisplayStyle.None;

            if (b.Name.text != displayName)
            {
                b.Name.text    = displayName;
                b.Name.tooltip = displayName;
            }

            if (changedItem)
            {
                b.Fav.tooltip  = DenEmoLoc.T(left.IsFavorite ? "ui.fav.remove" : "ui.fav.add");
                b.Zero.tooltip = DenEmoLoc.T(right != null ? "ui.row.zeroLR.tip" : "ui.row.zero.tip");
                // キーボタンのツールチップを次回の SyncDynamicState で確実に更新させる
                b.Key.text     = string.Empty;
                b.Slider.SetValueWithoutNotify(left.Value);
            }

            b.Root.style.top     = top;
            b.Root.style.display = DisplayStyle.Flex;
        }

        // ─── 行操作ハンドラ ───────────────────────────────────────────────────

        private void OnZeroClicked(RowBinding b)
        {
            var smr = b.Left.OwnerSmr ?? _model.TargetSkinnedMesh;

            if (_animContext != null)
            {
                ApplyAnimValueEdit(b, 0f, "Reset Shape Key");
            }
            else if (b.Right != null)
            {
                if (smr != null) Undo.RecordObject(smr, "Reset Shape Key");
                b.Left.Value = 0f;
                b.Right.Value = 0f;
                if (smr != null)
                {
                    smr.SetBlendShapeWeight(b.Left.Index, 0f);
                    smr.SetBlendShapeWeight(b.Right.Index, 0f);
                }
            }
            else if (b.Left.Value != 0f)
            {
                if (smr != null) Undo.RecordObject(smr, "Reset Shape Key");
                b.Left.Value = 0f;
                if (smr != null) smr.SetBlendShapeWeight(b.Left.Index, 0f);
            }

            b.Slider.SetValueWithoutNotify(b.Left.Value);
        }

        private void BeginRowDrag(RowBinding b)
        {
            b.Dragging     = true;
            b.DragUndoDone = false;
            var smr        = b.Left.OwnerSmr ?? _model.TargetSkinnedMesh;
            b.DragStartLeft = (smr != null && smr.sharedMesh != null && b.Left.Index >= 0 && b.Left.Index < smr.sharedMesh.blendShapeCount)
                ? smr.GetBlendShapeWeight(b.Left.Index)
                : b.Left.Value;
            b.DragStartRight = b.Right != null
                ? ((smr != null && smr.sharedMesh != null && b.Right.Index >= 0 && b.Right.Index < smr.sharedMesh.blendShapeCount)
                    ? smr.GetBlendShapeWeight(b.Right.Index)
                    : b.Right.Value)
                : 0f;
            _anyDragging   = true;
            _animContext?.OnSliderDragStateChanged?.Invoke(true);
        }

        private void EndRowDrag(RowBinding b)
        {
            if (!b.Dragging) return;
            b.Dragging = false;

            _anyDragging = false;
            for (int i = 0; i < _activeRows.Count; i++)
                if (_activeRows[i].Dragging) { _anyDragging = true; break; }

            if (b.Left == null)
            {
                b.DragUndoDone = false;
                _animContext?.OnSliderDragStateChanged?.Invoke(false);
                return;
            }

            if (_animContext != null)
            {
                // SMR ウェイト（キー無しの一時変更を含む）とクリップのキー記録を 1 つの Undo 操作にまとめる
                int group = Undo.GetCurrentGroup();
                var animSmr = b.Left.OwnerSmr ?? _model.TargetSkinnedMesh;
                if (b.DragUndoDone && animSmr != null)
                {
                    float finalLeft  = animSmr.GetBlendShapeWeight(b.Left.Index);
                    float finalRight = b.Right != null ? animSmr.GetBlendShapeWeight(b.Right.Index) : 0f;
                    animSmr.SetBlendShapeWeight(b.Left.Index, b.DragStartLeft);
                    if (b.Right != null) animSmr.SetBlendShapeWeight(b.Right.Index, b.DragStartRight);
                    Undo.RecordObject(animSmr, "Change Shape Key");
                    animSmr.SetBlendShapeWeight(b.Left.Index, finalLeft);
                    if (b.Right != null) animSmr.SetBlendShapeWeight(b.Right.Index, finalRight);
                }
                b.DragUndoDone = false;
                _animContext.OnSliderDragStateChanged?.Invoke(false);
                Undo.CollapseUndoOperations(group);
                return;
            }

            // ドラッグ終了時にスロットルを破棄し、変更前→最終値の差分を 1 回の Undo として確定反映する。
            // ドラッグ中は Undo.RecordObject を呼ばず、ここで一時的に開始値を戻してから RecordObject → 最終値適用
            // とすることで、同一イベント内で確実に PropertyModification を記録させつつドラッグ中の負荷をゼロに保つ。
            StopThrottle();
            var smr = b.Left.OwnerSmr ?? _model.TargetSkinnedMesh;
            if (smr != null)
            {
                if (b.DragUndoDone)
                {
                    smr.SetBlendShapeWeight(b.Left.Index, b.DragStartLeft);
                    if (b.Right != null) smr.SetBlendShapeWeight(b.Right.Index, b.DragStartRight);
                    Undo.RecordObject(smr, "Change Shape Key");
                }
                smr.SetBlendShapeWeight(b.Left.Index, b.Left.Value);
                if (b.Right != null) smr.SetBlendShapeWeight(b.Right.Index, b.Right.Value);
            }
            b.DragUndoDone = false;
        }

        private void OnRowSliderChanged(RowBinding b, float newValue)
        {
            if (_animContext != null)
            {
                if (b.Dragging)
                {
                    // ドラッグ中は Undo を取らず、EndRowDrag でジェスチャ全体を 1 回の Undo として確定する
                    b.DragUndoDone = true;
                    _animContext.OnValueChanged?.Invoke(b.Left, _model, newValue);
                    if (b.Right != null) _animContext.OnValueChanged?.Invoke(b.Right, _model, newValue);
                }
                else
                {
                    // 入力欄への直接入力など、ドラッグ外の変更
                    ApplyAnimValueEdit(b, newValue, "Change Shape Key");
                }
                return;
            }

            var smr = b.Left.OwnerSmr ?? _model.TargetSkinnedMesh;

            if (b.Dragging)
            {
                b.DragUndoDone = true;
                b.Left.Value = newValue;
                QueuePendingApply(b.Left, newValue);
                if (b.Right != null)
                {
                    b.Right.Value = newValue;
                    QueuePendingApply(b.Right, newValue);
                }
            }
            else
            {
                // 入力欄への直接入力など、ドラッグ外の変更
                if (smr != null) Undo.RecordObject(smr, "Change Shape Key");
                b.Left.Value = newValue;
                if (smr != null) smr.SetBlendShapeWeight(b.Left.Index, newValue);
                if (b.Right != null)
                {
                    b.Right.Value = newValue;
                    if (smr != null) smr.SetBlendShapeWeight(b.Right.Index, newValue);
                }
            }
        }

        /// <summary>
        /// Animation モードでの単発の値変更（ドラッグ外）。SMR ウェイトの Undo を記録してから
        /// L(/R) の値を流し込み、キー記録を即座に確定して 1 つの Undo 操作にまとめる。
        /// キーが無い（クリップに記録されない）一時変更も SMR 側の Undo で取り消せる。
        /// </summary>
        private void ApplyAnimValueEdit(RowBinding b, float value, string undoLabel)
        {
            var ctx = _animContext;
            int group = Undo.GetCurrentGroup();
            var smr = b.Left.OwnerSmr ?? _model.TargetSkinnedMesh;
            if (smr != null) Undo.RecordObject(smr, undoLabel);

            ctx.OnValueChanged?.Invoke(b.Left, _model, value);
            if (b.Right != null) ctx.OnValueChanged?.Invoke(b.Right, _model, value);
            ctx.OnValueEditCommitted?.Invoke();

            Undo.CollapseUndoOperations(group);
        }

        private void OnKeyframeClicked(RowBinding b)
        {
            var ctx = _animContext;
            if (ctx == null) return;

            int group = Undo.GetCurrentGroup();
            if (b.Right != null)
            {
                float rightVal = b.Right.Value;
                ctx.OnKeyframeToggle?.Invoke(b.Left, _model);
                b.Right.Value = rightVal;
                ctx.OnKeyframeToggle?.Invoke(b.Right, _model);
            }
            else
            {
                ctx.OnKeyframeToggle?.Invoke(b.Left, _model);
            }
            Undo.CollapseUndoOperations(group); // LR の 2 回のトグルを 1 つの Undo にまとめる
            SyncDynamicState();
        }

        // ─── 動的状態の同期（可視行のみ） ─────────────────────────────────────

        private void SyncDynamicState()
        {
            var ctx = _animContext;
            bool showKey = ctx != null;

            for (int i = 0; i < _activeRows.Count; i++)
            {
                var b = _activeRows[i];
                if (b.Left == null) continue;

                if (!b.Dragging)
                {
                    float v = b.Left.Value;
                    if (!Mathf.Approximately(b.Slider.value, v))
                        b.Slider.SetValueWithoutNotify(v);
                }

                bool inc = b.Right != null ? (b.Left.IsIncluded && b.Right.IsIncluded) : b.Left.IsIncluded;
                if (b.Include.value != inc) b.Include.SetValueWithoutNotify(inc);
                b.Name.EnableInClassList("dennoko-row-name--dim", !inc);

                bool fav = b.Left.IsFavorite;
                string favIcon = fav ? "★" : "☆";
                if (b.Fav.text != favIcon) b.Fav.text = favIcon;
                b.Fav.EnableInClassList("dennoko-row-icon-button--on", fav);

                b.Key.style.display = showKey ? DisplayStyle.Flex : DisplayStyle.None;
                if (showKey)
                {
                    bool hasKey = ctx.HasKeyframeAtCurrentTime?.Invoke(b.Left.Name) ?? false;
                    string icon = hasKey ? "◆" : "◇";
                    if (b.Key.text != icon)
                    {
                        b.Key.text    = icon;
                        b.Key.tooltip = DenEmoLoc.T(hasKey ? "ui.key.remove" : "ui.key.add");
                    }
                    b.Key.EnableInClassList("dennoko-row-icon-button--on", hasKey);
                }
            }

            var trackNames = ctx?.TrackShapeNames;
            for (int gi = 0; gi < _activeGroups.Count; gi++)
            {
                var g = _activeGroups[gi];
                if (g.End > _model.Items.Count) continue;

                int enabled = 0, visible = 0;
                for (int i = g.Start; i < g.End; i++)
                {
                    var it = _model.Items[i];
                    if (!it.IsVisible || it.IsLipSyncShape) continue;
                    if (trackNames != null && !trackNames.Contains(it.Name)) continue;
                    visible++;
                    if (it.IsIncluded) enabled++;
                }

                bool allOn  = visible > 0 && enabled == visible;
                bool allOff = enabled == 0;
                string suffix = allOn ? DenEmoLoc.T("ui.group.all")
                    : allOff ? DenEmoLoc.T("ui.group.none")
                    : DenEmoLoc.T("ui.group.some");
                string text = $"{enabled}/{visible}  {suffix}";
                if (g.Count.text != text) g.Count.text = text;
                if (g.Toggle.value != allOn) g.Toggle.SetValueWithoutNotify(allOn);

                string foldIcon = _collapsedGroups.Contains(g.CollapseKey) ? "▶" : "▼";
                if (g.Fold.text != foldIcon) g.Fold.text = foldIcon;
            }
        }
    }
}
