using System.Collections.Generic;
using UnityEditor;
using UnityEditor.UIElements;
using UnityEngine;
using UnityEngine.UIElements;
using DenEmo.Models;

namespace DenEmo.UI
{
    /// <summary>
    /// マルチフレームタイムライン（UI Toolkit）。Animation モード内と別ウィンドウの両方で使う。
    /// 状態・ロジックは AnimationModeUI（ClipModel / Editor / Preview / Playback）を共有し、
    /// このクラスはビュー状態（ズーム・ドラッグ・クリップボード）のみを持つ。
    ///
    /// 描画方針:
    ///  - トランスポート・数値入力・トグルは UITK ネイティブコントロール
    ///  - ルーラー / スクラバー / トラックレーンのグラフィックは VisualElement.generateVisualContent
    ///    （Painter2D）で描画し、色は USS 変数（CustomStyleProperty）から解決する
    ///  - キーフレームのドラッグ・シーク・ズームは PointerEvent + ポインタキャプチャ
    /// </summary>
    public partial class TimelineUITKView
    {
        // ─── Layout constants（IMGUI 版と揃える） ────────────────────────────
        private const float RULER_HEIGHT     = 38f;
        private const float SCRUBBER_HEIGHT  = 14f;
        private const float SCROLLBAR_HEIGHT = 10f;
        private const float TRACK_ROW_HEIGHT = 24f;
        private const float RIGHT_PADDING    = 16f;
        private const float LANE_PAD_X       = 8f;
        private const float DIAMOND_SIZE     = 5f;
        private const float MAX_TRACKS_HEIGHT = 160f;
        private const float ACTION_ROW_HEIGHT = 14f;
        private const float ACTION_KEY_WIDTH = 20f;
        private const float MIN_VIEW_RANGE   = 1f / 50f;
        private const float KEY_DRAG_THRESHOLD_PX = 4f;

        // ─── Context ──────────────────────────────────────────────────────────
        private AnimationModeUI _mode;
        private ShapeKeyModel   _model;
        private EditorWindow    _window;

        // ─── View state（0〜1 正規化） ────────────────────────────────────────
        private float _viewStart = 0f;
        private float _viewEnd   = 1f;
        private float _labelWidth = 150f;
        private float ViewRange => Mathf.Max(0.01f, _viewEnd - _viewStart);

        // ─── Interaction state ────────────────────────────────────────────────
        private bool   _draggingScrubber;
        private bool   _draggingViewScroll;
        private float  _viewScrollGrabOffset;
        private bool   _draggingLabelWidth;

        private bool   _draggingKey;
        private bool   _dragKeyMoved;
        private float  _dragStartX;
        private int    _dragFrame = -1;
        private string _dragShape;
        private int    _blockFlashFrame = -1;
        private double _blockFlashUntil;

        private int    _lastRevision     = -1;
        private int    _lastCurveVersion = -1;
        private float  _lastViewStart    = -1f;
        private float  _lastViewEnd      = -1f;
        private float  _lastCurrentTime  = -1f;
        private bool   _active; // このタブが表示中か（Tick の無駄打ち防止）

        // ─── Clipboard（1 フレームまたは複数フレームの相対コピー） ────────────
        private struct KeyClip { public string Shape; public float Value; public InterpolationType Interp; public int RelativeFrame; }
        private readonly List<KeyClip> _clipboard = new List<KeyClip>();
        private bool _clipboardMultiFrame;

        // ─── Elements ─────────────────────────────────────────────────────────
        private VisualElement _root;
        private Label         _titleLabel;
        private Label         _selectionBadge;
        private ObjectField   _clipField;
        private Label         _noClipLabel;
        private VisualElement _body;

        private FloatField   _fpsField, _lenField, _speedField;
        private IntegerField _frameField;
        private Label        _fpsLabel, _lenLabel, _interpLabel, _frameLabel, _speedLabel;
        private Button       _interpStep, _interpLinear, _interpEase, _applyAllButton;
        private Button       _btnStart, _btnPrevKey, _btnPrevFrame, _btnPlay, _btnNextFrame, _btnNextKey, _btnEnd;
        private Toggle       _loopToggle;
        private Button       _recButton;

        private Label         _zoomLabel;
        private Button        _zoomOutBtn, _zoomInBtn, _zoomReset;
        private VisualElement _rulerLane, _scrubLane, _scrollbarLane;
        private ScrollView    _tracksScroll;
        private VisualElement _trackVirtualContainer;
        private VisualElement _fillerRow;
        private VisualElement _fillerLane;
        private Label         _fillerNoticeLabel;
        private Label         _noTracksLabel;

        // 仮想化トラック行プール（ビューポートに表示中の数十行のみ VisualElement を生成・再利用）
        private class TrackRowWidget
        {
            public VisualElement  Row;
            public VisualElement  Left;
            public Label          NameLabel;
            public Button         AddBtn;
            public Button         DelBtn;
            public VisualElement  Lane;
            public AnimationTrack BoundTrack;
        }
        private readonly List<TrackRowWidget> _trackPool = new List<TrackRowWidget>();
        private int _visibleTrackPoolCount;
        private int _lastFirstVisibleTrack = -1;
        private int _lastVisibleTrackCount = -1;

        // フレーム移動ハンドル行（トラック下部）
        private VisualElement _actionLane;
        private readonly List<ActionKeyWidget> _actionKeys = new List<ActionKeyWidget>();

        /// <summary>フレーム移動ハンドル行の 1 キー分（↔ ドラッグでフレーム内の全キーを移動）。</summary>
        private class ActionKeyWidget
        {
            public Label Handle;
            public float Time;
        }

        // ルーラーの目盛りラベルプール
        private readonly List<Label> _frameLabels = new List<Label>();
        private readonly List<Label> _secLabels   = new List<Label>();

        // 再描画対象レーン（現在時刻・ビュー変化時にまとめて dirty）
        private readonly List<VisualElement> _lanes = new List<VisualElement>();
        // トラック行の左パネル（ラベル幅スプリッタ操作時に一括更新）
        private readonly List<VisualElement> _leftPanels = new List<VisualElement>();

        // ─── 解決済みテーマ色（USS 変数から取得） ────────────────────────────
        private static readonly CustomStyleProperty<Color> OutlineProp = new CustomStyleProperty<Color>("--dennoko-outline");
        private static readonly CustomStyleProperty<Color> TextPrimaryProp = new CustomStyleProperty<Color>("--dennoko-text-primary");
        private static readonly CustomStyleProperty<Color> TextSecondaryProp = new CustomStyleProperty<Color>("--dennoko-text-secondary");
        private static readonly CustomStyleProperty<Color> Surface2Prop = new CustomStyleProperty<Color>("--dennoko-surface-2");
        private static readonly CustomStyleProperty<Color> WarningProp = new CustomStyleProperty<Color>("--dennoko-semantic-warning");
        private static readonly CustomStyleProperty<Color> SelectionBorderProp = new CustomStyleProperty<Color>("--dennoko-selection-border");

        private Color _cOutline         = new Color(0.23f, 0.23f, 0.23f);
        private Color _cTextPrim        = Color.white;
        private Color _cTextSecond      = new Color(0.8f, 0.8f, 0.8f);
        private Color _cSurface2        = new Color(0.17f, 0.17f, 0.17f);
        private Color _cWarning         = new Color(1f, 0.72f, 0.3f);
        private Color _cSelectionBorder = new Color(0.39f, 0.71f, 0.96f);
        private static readonly Color ScrubberWhite = new Color(1f, 1f, 1f, 0.85f);
        private static readonly Color CurrentLine   = new Color(1f, 1f, 1f, 0.4f);

        // ショートカットを登録したパネルルート（ビューがツリーから外れたら解除する）
        private VisualElement _shortcutHost;

        private bool   _showClipField;
        private bool   _isSeparateWindow;
        private bool   _requireZoomModifier = true;
        private AnimationClip _lastClip;
        private Button _detachButton;

        public AnimationModeUI Mode => _mode;

        // ─── Build ────────────────────────────────────────────────────────────

        /// <param name="showClipField">クリップ選択フィールドを表示するか（Animation モードはクリップカードがあるため false）。</param>
        /// <param name="isSeparateWindow">別ウィンドウ（DenEmoTimelineWindow）として表示するか。</param>
        /// <param name="requireZoomModifier">ホイールズームに Ctrl/Cmd を要求するか（外側スクロールとの競合回避）。</param>
        public VisualElement Build(AnimationModeUI mode, ShapeKeyModel model, EditorWindow window,
            bool showClipField = true, bool isSeparateWindow = false, bool requireZoomModifier = true)
        {
            _mode = mode; _model = model; _window = window;
            _showClipField = showClipField;
            _isSeparateWindow = isSeparateWindow;
            _requireZoomModifier = requireZoomModifier;

            _root = new VisualElement();
            _root.AddToClassList("dennoko-card");
            _root.AddToClassList("dennoko-tl-root");

            // ── ヘッダ: タイトル + 別窓化/結合ボタン（メッシュ指定と同じ形式） ──
            var headerRow = new VisualElement();
            headerRow.AddToClassList("dennoko-card-header");
            headerRow.AddToClassList("dennoko-card-header--row");

            _titleLabel = new Label();
            _titleLabel.AddToClassList("dennoko-section-title");
            _titleLabel.AddToClassList("dennoko-card-header__title");
            headerRow.Add(_titleLabel);

            _selectionBadge = new Label();
            _selectionBadge.AddToClassList("dennoko-tl-selection-badge");
            _selectionBadge.style.display = DisplayStyle.None;
            headerRow.Add(_selectionBadge);

            _detachButton = new Button(OnDetachAttach);
            // 記号だと意味が伝わりにくいため文字ボタンにする（リストカードのスナップショットと同じ見出しの文字ボタン）
            _detachButton.AddToClassList("dennoko-card-header__action");
            headerRow.Add(_detachButton);

            _root.Add(headerRow);

            // ── クリップ選択（任意） ──
            if (_showClipField)
            {
                var clipRow = Row();
                _clipField = new ObjectField { objectType = typeof(AnimationClip), allowSceneObjects = false };
                _clipField.AddToClassList("dennoko-tl-clip-field");
                _clipField.RegisterValueChangedCallback(evt =>
                {
                    _mode.ApplyClipSelection(evt.newValue as AnimationClip, _model, _window);
                    RefreshStructure();
                });
                clipRow.Add(_clipField);
                _root.Add(clipRow);
            }

            _noClipLabel = new Label();
            _noClipLabel.AddToClassList("dennoko-hint");
            _root.Add(_noClipLabel);

            // ── body（クリップがあるときのみ表示） ──
            _body = new VisualElement();
            _root.Add(_body);

            if (_isSeparateWindow)
            {
                _root.style.flexGrow   = 1f;
                _root.style.flexShrink = 1f;
                _root.style.flexBasis  = 0f;
                _root.style.minHeight  = 0f;
                _body.style.flexGrow   = 1f;
                _body.style.flexShrink = 1f;
                _body.style.flexBasis  = 0f;
                _body.style.minHeight  = 0f;
            }

            BuildTransportRow();
            BuildSettingsRow();
            BuildTimelineArea();

            _root.RegisterCallback<CustomStyleResolvedEvent>(OnCustomStyleResolved);
            _root.RegisterCallback<AttachToPanelEvent>(evt =>
            {
                HookShortcuts(evt.destinationPanel);
                HookUndoForSelection();
            });
            _root.RegisterCallback<DetachFromPanelEvent>(_ =>
            {
                FinishKeyDrag(commitUndo: true);
                CancelMarquee();
                UnhookShortcuts();
                UnhookUndoForSelection();
            });
            // 現在時刻・再生の追従（表示中のみ）
            _root.schedule.Execute(Tick).Every(33);

            RefreshLabels();
            RefreshStructure();
            return _root;
        }

        private static VisualElement Row()
        {
            var r = new VisualElement();
            r.AddToClassList("dennoko-hrow");
            return r;
        }

        private void BuildTransportRow()
        {
            var row = Row();
            row.AddToClassList("dennoko-tl-transport");

            // 再生・移動ボタン群
            var btnGroup = new VisualElement();
            btnGroup.AddToClassList("dennoko-hrow");
            btnGroup.AddToClassList("dennoko-tl-group");

            _btnStart     = Transport("|<",  () => SeekTo(0f));
            _btnPrevKey   = Transport("|◆",  GoToPrevKey);
            _btnPrevFrame = Transport("<",   () => StepFrame(-1));
            _btnPlay      = Transport("▶",   TogglePlay);
            _btnPlay.AddToClassList("dennoko-tl-play");
            _btnNextFrame = Transport(">",   () => StepFrame(+1));
            _btnNextKey   = Transport("◆|",  GoToNextKey);
            _btnEnd       = Transport(">|",  () => SeekTo(_mode.ClipModel.ClipLength));

            btnGroup.Add(_btnStart); btnGroup.Add(_btnPrevKey); btnGroup.Add(_btnPrevFrame);
            btnGroup.Add(_btnPlay);
            btnGroup.Add(_btnNextFrame); btnGroup.Add(_btnNextKey); btnGroup.Add(_btnEnd);
            row.Add(btnGroup);

            // フレーム & 速度
            var timeGroup = new VisualElement();
            timeGroup.AddToClassList("dennoko-hrow");
            timeGroup.AddToClassList("dennoko-tl-group");

            _frameLabel = Caption();
            _frameField = new IntegerField { isDelayed = true };
            _frameField.AddToClassList("dennoko-tl-num");
            _frameField.RegisterValueChangedCallback(evt =>
            {
                if (evt.newValue != _mode.ClipModel.CurrentFrame)
                    SeekTo(_mode.ClipModel.FrameToTime(evt.newValue));
            });
            timeGroup.Add(_frameLabel); timeGroup.Add(_frameField);

            _speedLabel = Caption();
            _speedField = new FloatField { isDelayed = true };
            _speedField.AddToClassList("dennoko-tl-num");
            _speedField.RegisterValueChangedCallback(evt =>
            {
                if (!Mathf.Approximately(evt.newValue, _mode.Playback.Speed))
                    _mode.Playback.Speed = evt.newValue;
            });
            timeGroup.Add(_speedLabel); timeGroup.Add(_speedField);
            row.Add(timeGroup);

            // ループ & REC
            var recGroup = new VisualElement();
            recGroup.AddToClassList("dennoko-hrow");
            recGroup.AddToClassList("dennoko-tl-group");

            _loopToggle = new Toggle();
            _loopToggle.AddToClassList("dennoko-tl-loop-toggle");
            _loopToggle.RegisterValueChangedCallback(evt =>
            {
                _mode.ClipModel.SmoothLoopEnabled = evt.newValue;
                _mode.Preview.SampleAt(_mode.ClipModel.CurrentTime);
                _window.Repaint();
            });
            recGroup.Add(_loopToggle);

            _recButton = new Button(() =>
            {
                _mode.IsRecording = !_mode.IsRecording;
                if (_mode.IsRecording && !_mode.Preview.IsActive)
                    _mode.StartPreview(_model);
                RefreshValues();
                _window.Repaint();
            }) { text = "🔴 REC" };
            _recButton.AddToClassList("dennoko-chip");
            recGroup.Add(_recButton);
            row.Add(recGroup);

            _body.Add(row);
        }

        private void BuildSettingsRow()
        {
            var row = Row();
            row.AddToClassList("dennoko-tl-settings");

            // クリップ設定 (FPS / 長さ)
            var clipGroup = new VisualElement();
            clipGroup.AddToClassList("dennoko-hrow");
            clipGroup.AddToClassList("dennoko-tl-group");

            _fpsLabel = Caption();
            _fpsField = new FloatField { isDelayed = true };
            _fpsField.AddToClassList("dennoko-tl-num");
            _fpsField.RegisterValueChangedCallback(evt =>
            {
                if (evt.newValue > 0f && !Mathf.Approximately(evt.newValue, _mode.ClipModel.FPS))
                {
                    ClearSelection();
                    _mode.Editor.SetFrameRate(evt.newValue);
                    RefreshStructure();
                }
            });
            clipGroup.Add(_fpsLabel); clipGroup.Add(_fpsField);

            _lenLabel = Caption();
            _lenField = new FloatField { isDelayed = true };
            _lenField.AddToClassList("dennoko-tl-num");
            _lenField.RegisterValueChangedCallback(evt =>
            {
                if (evt.newValue > 0f && !Mathf.Approximately(evt.newValue, _mode.ClipModel.ClipLength))
                    ApplyLength(evt.newValue);
            });
            clipGroup.Add(_lenLabel); clipGroup.Add(_lenField);
            row.Add(clipGroup);

            // 補間設定
            var interpGroup = new VisualElement();
            interpGroup.AddToClassList("dennoko-hrow");
            interpGroup.AddToClassList("dennoko-tl-group");

            _interpLabel = Caption();
            _interpStep   = InterpChip(InterpolationType.Step,   "Step");
            _interpLinear = InterpChip(InterpolationType.Linear, "Linear");
            _interpEase   = InterpChip(InterpolationType.Ease,   "Ease");
            _applyAllButton = new Button(ApplyInterpAll);
            _applyAllButton.AddToClassList("dennoko-button-secondary");
            _applyAllButton.AddToClassList("dennoko-tl-apply-all");

            var interpSeg = new VisualElement();
            interpSeg.AddToClassList("dennoko-segmented");
            interpSeg.AddToClassList("dennoko-tl-interp");
            interpSeg.Add(_interpStep);
            interpSeg.Add(_interpLinear);
            interpSeg.Add(_interpEase);

            interpGroup.Add(_interpLabel);
            interpGroup.Add(interpSeg);
            interpGroup.Add(Spacer(4));
            interpGroup.Add(_applyAllButton);
            row.Add(interpGroup);

            _body.Add(row);
        }

        private Button InterpChip(InterpolationType type, string label)
        {
            var b = new Button(() => { _mode.CurrentInterp = type; RefreshValues(); }) { text = label };
            return b;
        }

        private Button Transport(string label, System.Action action)
        {
            var b = new Button(action) { text = label };
            b.AddToClassList("dennoko-icon-button");
            b.AddToClassList("dennoko-tl-transport-btn");
            return b;
        }

        private void BuildTimelineArea()
        {
            var area = new VisualElement();
            area.AddToClassList("dennoko-card-outer");
            area.AddToClassList("dennoko-tl-area");
            if (_isSeparateWindow)
            {
                area.style.flexGrow   = 1f;
                area.style.flexShrink = 1f;
                area.style.flexBasis  = 0f;
                area.style.minHeight  = 0f;
            }

            // ── ルーラー行 ──
            var rulerRow = Strip(out var rulerLeft);
            var zoomBox = new VisualElement(); zoomBox.AddToClassList("dennoko-tl-zoombox");
            var zoomRow = new VisualElement(); zoomRow.AddToClassList("dennoko-tl-zoom-row");
            _zoomOutBtn = new Button(() => ZoomCentered(1.35f)) { text = "−" };
            _zoomOutBtn.AddToClassList("dennoko-icon-button");
            _zoomOutBtn.AddToClassList("dennoko-tl-zoom-btn");
            _zoomLabel = new Label("100%"); _zoomLabel.AddToClassList("dennoko-tl-zoom-pct");
            _zoomInBtn = new Button(() => ZoomCentered(1f / 1.35f)) { text = "+" };
            _zoomInBtn.AddToClassList("dennoko-icon-button");
            _zoomInBtn.AddToClassList("dennoko-tl-zoom-btn");
            zoomRow.Add(_zoomOutBtn); zoomRow.Add(_zoomLabel); zoomRow.Add(_zoomInBtn);
            _zoomReset = new Button(() => { _viewStart = 0f; _viewEnd = 1f; MarkAllDirty(); RefreshValues(); }) { };
            _zoomReset.AddToClassList("dennoko-icon-button");
            _zoomReset.AddToClassList("dennoko-tl-zoom-reset");
            zoomBox.Add(zoomRow); zoomBox.Add(_zoomReset);
            rulerLeft.Add(zoomBox);
            AddSplitter(rulerLeft);

            _rulerLane = Lane(RULER_HEIGHT, "dennoko-tl-ruler");
            _rulerLane.generateVisualContent += ctx => DrawRuler(ctx);
            _rulerLane.RegisterCallback<GeometryChangedEvent>(_ => LayoutRulerLabels());
            RegisterSeekAndZoom(_rulerLane);
            RegisterContextMenu(_rulerLane);
            rulerRow.Add(_rulerLane);
            area.Add(rulerRow);

            // ── スクラバー行 ──
            var scrubRow = Strip(out _);
            _scrubLane = Lane(SCRUBBER_HEIGHT, "dennoko-tl-scrub");
            _scrubLane.generateVisualContent += ctx => DrawScrubber(ctx);
            RegisterSeekAndZoom(_scrubLane);
            RegisterContextMenu(_scrubLane);
            scrubRow.Add(_scrubLane);
            area.Add(scrubRow);

            // ── スクロールバー行 ──
            var sbRow = Strip(out _);
            _scrollbarLane = Lane(SCROLLBAR_HEIGHT, "dennoko-tl-scrollbar");
            _scrollbarLane.generateVisualContent += ctx => DrawScrollbar(ctx);
            RegisterScrollbar(_scrollbarLane);
            sbRow.Add(_scrollbarLane);
            area.Add(sbRow);

            // ── トラック（仮想化プール: 数千トラックでも可視行数分のみ生成） ──
            _tracksScroll = new ScrollView();
            _tracksScroll.AddToClassList("dennoko-tl-tracks");
            if (_isSeparateWindow)
                _tracksScroll.AddToClassList("dennoko-tl-tracks--detached");

            _trackVirtualContainer = new VisualElement();
            _trackVirtualContainer.AddToClassList("dennoko-tl-virtual-host");
            _tracksScroll.Add(_trackVirtualContainer);
            BuildMarqueeSupport();

            if (_isSeparateWindow)
            {
                _fillerRow = MakeFillerRow();
                _tracksScroll.Add(_fillerRow);
            }

            _tracksScroll.verticalScroller.valueChanged += _ => UpdateVisibleTrackRows(forceRebind: false);
            _tracksScroll.RegisterCallback<GeometryChangedEvent>(_ => UpdateVisibleTrackRows(forceRebind: false));
            area.Add(_tracksScroll);

            _noTracksLabel = new Label();
            _noTracksLabel.AddToClassList("dennoko-hint");
            area.Add(_noTracksLabel);

            // ── フレーム移動ハンドル行（トラック下部） ──
            BuildActionRow(area);

            _body.Add(area);
        }

        /// <summary>左固定パネル + 右レーンの 1 行を作る。</summary>
        private VisualElement Strip(out VisualElement leftPanel)
        {
            var row = new VisualElement();
            row.AddToClassList("dennoko-tl-strip");
            leftPanel = new VisualElement();
            leftPanel.AddToClassList("dennoko-tl-left");
            leftPanel.style.width = _labelWidth;
            row.Add(leftPanel);
            _leftPanels.Add(leftPanel);
            return row;
        }

        private VisualElement Lane(float height, string cls)
        {
            var lane = new VisualElement();
            lane.AddToClassList("dennoko-tl-lane");
            if (!string.IsNullOrEmpty(cls)) lane.AddToClassList(cls);
            lane.style.height = height;
            _lanes.Add(lane);
            return lane;
        }

        private void AddSplitter(VisualElement leftPanel)
        {
            var sp = new VisualElement();
            sp.AddToClassList("dennoko-tl-splitter");
            sp.RegisterCallback<PointerDownEvent>(evt =>
            {
                if (evt.button != 0) return;
                _draggingLabelWidth = true;
                sp.CapturePointer(evt.pointerId);
                evt.StopPropagation();
            });
            sp.RegisterCallback<PointerMoveEvent>(evt =>
            {
                if (!_draggingLabelWidth) return;
                if ((evt.pressedButtons & 1) == 0)
                {
                    _draggingLabelWidth = false;
                    if (sp.HasPointerCapture(evt.pointerId)) sp.ReleasePointer(evt.pointerId);
                    return;
                }
                _labelWidth = Mathf.Clamp(_labelWidth + evt.deltaPosition.x, 80f, 400f);
                foreach (var lp in _leftPanels) lp.style.width = _labelWidth;
                MarkAllDirty();
                evt.StopPropagation();
            });
            sp.RegisterCallback<PointerUpEvent>(evt =>
            {
                if (!_draggingLabelWidth) return;
                _draggingLabelWidth = false;
                if (sp.HasPointerCapture(evt.pointerId)) sp.ReleasePointer(evt.pointerId);
                evt.StopPropagation();
            });
            sp.RegisterCallback<PointerCancelEvent>(evt =>
            {
                if (!_draggingLabelWidth) return;
                _draggingLabelWidth = false;
                if (sp.HasPointerCapture(evt.pointerId)) sp.ReleasePointer(evt.pointerId);
            });
            sp.RegisterCallback<PointerCaptureOutEvent>(_ => _draggingLabelWidth = false);
            leftPanel.Add(sp);
        }

        // ─── Localization / labels ────────────────────────────────────────────

        public void RefreshLabels()
        {
            if (_root == null) return;
            _titleLabel.text  = DenEmoLoc.T("ui.timeline.title");
            _noClipLabel.text = DenEmoLoc.T("ui.timeline.noClip");
            _detachButton.text    = DenEmoLoc.T(_isSeparateWindow ? "ui.timeline.attach" : "ui.timeline.detach");
            _detachButton.tooltip = DenEmoLoc.T(_isSeparateWindow ? "ui.timeline.attach.tip" : "ui.timeline.detach.tip");
            _fpsLabel.text    = DenEmoLoc.T("ui.timeline.fps");
            _lenLabel.text    = DenEmoLoc.T("ui.timeline.length");
            _interpLabel.text    = DenEmoLoc.T("ui.timeline.interp");
            _interpLabel.tooltip = DenEmoLoc.T("ui.timeline.interp.tip");
            _applyAllButton.text = DenEmoLoc.T("ui.timeline.applyInterpAll");
            _applyAllButton.tooltip = DenEmoLoc.T("ui.timeline.applyInterpAll.tip");
            _frameLabel.text  = DenEmoLoc.T("ui.timeline.frame");
            _speedLabel.text  = DenEmoLoc.T("ui.timeline.speed");
            _loopToggle.text  = DenEmoLoc.T("ui.timeline.loop");
            _loopToggle.tooltip = DenEmoLoc.T("ui.timeline.loop.tip");
            _recButton.tooltip  = DenEmoLoc.T("ui.timeline.rec.tip");
            _zoomReset.text     = DenEmoLoc.T("ui.timeline.zoomReset");
            _zoomReset.tooltip  = DenEmoLoc.T("ui.timeline.zoomReset.tip");
            _zoomInBtn.tooltip  = DenEmoLoc.T("ui.timeline.zoomIn.tip");
            _zoomOutBtn.tooltip = DenEmoLoc.T("ui.timeline.zoomOut.tip");
            _noTracksLabel.text = DenEmoLoc.T("ui.timeline.noKeys");
            if (_fillerNoticeLabel != null) _fillerNoticeLabel.text = DenEmoLoc.T("ui.timeline.noKeys");
            string addKeyTip = DenEmoLoc.T("ui.timeline.addKey.tip");
            string delTrackTip = DenEmoLoc.T("ui.timeline.deleteTrack.tip");
            for (int i = 0; i < _trackPool.Count; i++)
            {
                _trackPool[i].AddBtn.tooltip = addKeyTip;
                _trackPool[i].DelBtn.tooltip = delTrackTip;
            }
            _btnStart.tooltip     = DenEmoLoc.T("ui.timeline.goStart.tip");
            _btnPrevKey.tooltip   = DenEmoLoc.T("ui.timeline.prevKey.tip");
            _btnPrevFrame.tooltip = DenEmoLoc.T("ui.timeline.prevFrame.tip");
            _btnNextFrame.tooltip = DenEmoLoc.T("ui.timeline.nextFrame.tip");
            _btnNextKey.tooltip   = DenEmoLoc.T("ui.timeline.nextKey.tip");
            _btnEnd.tooltip       = DenEmoLoc.T("ui.timeline.goEnd.tip");
            foreach (var w in _actionKeys)
                w.Handle.tooltip = DenEmoLoc.T("ui.timeline.moveFrame.tip");
            UpdateSelectionBadge();
        }

        // ─── State refresh ────────────────────────────────────────────────────

        /// <summary>クリップ有無・トラック集合が変わったときの再構築。</summary>
        public void RefreshStructure()
        {
            if (_root == null) return;

            bool clipChanged = !ReferenceEquals(_lastClip, _mode.ClipModel.Clip);
            _lastClip = _mode.ClipModel.Clip;
            if (clipChanged)
            {
                FinishKeyDrag(commitUndo: false);
                CancelMarquee();
                ClearSelection();
            }
            if (_clipField != null && !ReferenceEquals(_clipField.value, _mode.ClipModel.Clip))
                _clipField.SetValueWithoutNotify(_mode.ClipModel.Clip);

            bool hasClip = _mode.ClipModel.Clip != null;
            _noClipLabel.style.display = hasClip ? DisplayStyle.None : DisplayStyle.Flex;
            _body.style.display        = hasClip ? DisplayStyle.Flex : DisplayStyle.None;
            if (!hasClip) return;

            RebuildTrackRows();
            SanitizeSelection();
            RefreshValues();
            MarkAllDirty();
        }

        private void RebuildTrackRows()
        {
            FinishKeyDrag(commitUndo: false);
            CancelMarquee();

            var tracks = _mode.ClipModel.Tracks;
            int count  = tracks.Count;

            if (_isSeparateWindow)
            {
                _noTracksLabel.style.display  = DisplayStyle.None;
                _tracksScroll.style.display   = DisplayStyle.Flex;
                _tracksScroll.style.maxHeight = StyleKeyword.Null;
                _tracksScroll.style.flexGrow   = 1f;
                _tracksScroll.style.flexShrink = 1f;
                _tracksScroll.style.flexBasis  = 0f;
                _tracksScroll.style.minHeight  = 0f;
                if (_fillerNoticeLabel != null)
                    _fillerNoticeLabel.style.display = count == 0 ? DisplayStyle.Flex : DisplayStyle.None;
            }
            else
            {
                _noTracksLabel.style.display = count == 0 ? DisplayStyle.Flex : DisplayStyle.None;
                _tracksScroll.style.display  = count == 0 ? DisplayStyle.None : DisplayStyle.Flex;
                float maxH = Mathf.Min(count * TRACK_ROW_HEIGHT, MAX_TRACKS_HEIGHT);
                _tracksScroll.style.maxHeight = maxH;
                _tracksScroll.style.flexGrow = 0f;
            }

            _trackVirtualContainer.style.height = count * TRACK_ROW_HEIGHT;
            _lastFirstVisibleTrack = -1;
            _lastVisibleTrackCount = -1;
            UpdateVisibleTrackRows(forceRebind: true);

            LayoutActionRow();
            _lastRevision     = _mode.ClipModel.Revision;
            _lastCurveVersion = _mode.ClipModel.CurveVersion;
        }

        private void UpdateVisibleTrackRows(bool forceRebind)
        {
            if (_tracksScroll == null || _mode?.ClipModel?.Clip == null) return;
            // 単一キーのドラッグ中に仮想行が再利用されるとポインタキャプチャが途切れるため保留する
            if (!forceRebind && _draggingKey && _dragShape != null) return;

            var tracks = _mode.ClipModel.Tracks;
            int total  = tracks.Count;

            float viewH = _tracksScroll.contentViewport != null ? _tracksScroll.contentViewport.layout.height : 0f;
            if (float.IsNaN(viewH) || viewH <= 1f)
                viewH = _isSeparateWindow ? 400f : MAX_TRACKS_HEIGHT;

            float scrollY = _tracksScroll.scrollOffset.y;
            if (float.IsNaN(scrollY) || scrollY < 0f) scrollY = 0f;
            float maxScroll = Mathf.Max(0f, total * TRACK_ROW_HEIGHT - viewH);
            if (scrollY > maxScroll) scrollY = maxScroll;

            int first = total > 0 ? Mathf.Clamp(Mathf.FloorToInt(scrollY / TRACK_ROW_HEIGHT) - 1, 0, total - 1) : 0;
            int visibleNeeded = total > 0 ? Mathf.Min(total - first, Mathf.CeilToInt(viewH / TRACK_ROW_HEIGHT) + 3) : 0;

            if (!forceRebind && first == _lastFirstVisibleTrack && visibleNeeded == _lastVisibleTrackCount)
                return;

            _lastFirstVisibleTrack = first;
            _lastVisibleTrackCount = visibleNeeded;
            _visibleTrackPoolCount = visibleNeeded;

            while (_trackPool.Count < visibleNeeded)
                _trackPool.Add(CreatePooledTrackRow());

            for (int i = 0; i < visibleNeeded; i++)
            {
                var w     = _trackPool[i];
                var track = tracks[first + i];
                w.BoundTrack = track;
                w.Row.style.display = DisplayStyle.Flex;
                w.Row.style.top     = (first + i) * TRACK_ROW_HEIGHT;
                if (w.NameLabel.text != track.ShapeName)
                {
                    w.NameLabel.text    = track.ShapeName;
                    w.NameLabel.tooltip = track.ShapeName;
                }
                w.Lane.MarkDirtyRepaint();
            }

            for (int i = visibleNeeded; i < _trackPool.Count; i++)
            {
                var w = _trackPool[i];
                w.BoundTrack = null;
                w.Row.style.display = DisplayStyle.None;
            }
        }

        private TrackRowWidget CreatePooledTrackRow()
        {
            var widget = new TrackRowWidget();

            var row = new VisualElement();
            row.AddToClassList("dennoko-tl-strip");
            row.AddToClassList("dennoko-tl-track-row");
            row.AddToClassList("dennoko-tl-track-row--virtual");

            var left = new VisualElement();
            left.AddToClassList("dennoko-tl-left");
            left.AddToClassList("dennoko-tl-track-left");
            left.style.width = _labelWidth;

            var nameLabel = new Label();
            nameLabel.AddToClassList("dennoko-tl-track-name");
            left.Add(nameLabel);

            var addBtn = new Button(() =>
            {
                if (widget.BoundTrack != null) AddOrUpdateKey(widget.BoundTrack.ShapeName);
            }) { text = "◆", tooltip = DenEmoLoc.T("ui.timeline.addKey.tip") };
            addBtn.AddToClassList("dennoko-icon-button");
            addBtn.AddToClassList("dennoko-tl-key-btn");
            left.Add(addBtn);

            var delBtn = new Button(() =>
            {
                if (widget.BoundTrack != null) DeleteTrack(widget.BoundTrack.ShapeName);
            }) { text = "✕", tooltip = DenEmoLoc.T("ui.timeline.deleteTrack.tip") };
            delBtn.AddToClassList("dennoko-icon-button");
            delBtn.AddToClassList("dennoko-tl-del-btn");
            left.Add(delBtn);

            row.Add(left);
            _leftPanels.Add(left);

            var lane = new VisualElement();
            lane.AddToClassList("dennoko-tl-lane");
            lane.AddToClassList("dennoko-tl-track-lane");
            lane.style.height = TRACK_ROW_HEIGHT;
            lane.generateVisualContent += ctx =>
            {
                if (widget.BoundTrack != null) DrawTrackLane(ctx, widget.BoundTrack);
            };
            RegisterTrackLane(lane, widget);
            row.Add(lane);

            widget.Row       = row;
            widget.Left      = left;
            widget.NameLabel = nameLabel;
            widget.AddBtn    = addBtn;
            widget.DelBtn    = delBtn;
            widget.Lane      = lane;

            _trackVirtualContainer.Add(row);
            return widget;
        }

        private VisualElement MakeFillerRow()
        {
            var row = new VisualElement();
            row.AddToClassList("dennoko-tl-strip");
            row.AddToClassList("dennoko-tl-tracks-filler");

            var left = new VisualElement();
            left.AddToClassList("dennoko-tl-left");
            left.AddToClassList("dennoko-tl-track-left");
            left.style.width = _labelWidth;
            row.Add(left);
            _leftPanels.Add(left);

            _fillerLane = new VisualElement();
            _fillerLane.AddToClassList("dennoko-tl-lane");
            _fillerLane.AddToClassList("dennoko-tl-track-lane");
            _fillerLane.AddToClassList("dennoko-tl-filler-lane");
            _fillerLane.generateVisualContent += ctx => DrawFillerLane(ctx);
            RegisterSeekAndZoom(_fillerLane);
            RegisterContextMenu(_fillerLane);

            _fillerNoticeLabel = new Label(DenEmoLoc.T("ui.timeline.noKeys"));
            _fillerNoticeLabel.AddToClassList("dennoko-hint");
            _fillerNoticeLabel.AddToClassList("dennoko-tl-lane-notice");
            _fillerNoticeLabel.style.display = DisplayStyle.None;
            _fillerLane.Add(_fillerNoticeLabel);

            row.Add(_fillerLane);
            return row;
        }

        /// <summary>数値フィールド・ボタン状態を現在の状態に同期する。</summary>
        private void RefreshValues()
        {
            if (_mode.ClipModel.Clip == null) return;
            var m = _mode.ClipModel;

            SetIfChanged(_fpsField, m.FPS);
            SetIfChanged(_lenField, m.ClipLength);
            SetIfChanged(_speedField, _mode.Playback.Speed);
            if (_frameField.value != m.CurrentFrame && _frameField.focusController?.focusedElement != _frameField)
                _frameField.SetValueWithoutNotify(m.CurrentFrame);
            if (_loopToggle.value != m.SmoothLoopEnabled)
                _loopToggle.SetValueWithoutNotify(m.SmoothLoopEnabled);

            _btnPlay.text = _mode.Playback.IsPlaying ? "■" : "▶";
            _btnPlay.tooltip = _mode.Playback.IsPlaying ? DenEmoLoc.T("ui.timeline.stop.tip") : DenEmoLoc.T("ui.timeline.play.tip");

            SetChip(_interpStep,   _mode.CurrentInterp == InterpolationType.Step);
            SetChip(_interpLinear, _mode.CurrentInterp == InterpolationType.Linear);
            SetChip(_interpEase,   _mode.CurrentInterp == InterpolationType.Ease);
            SetChip(_recButton,    _mode.IsRecording);

            _zoomLabel.text = Mathf.RoundToInt(1f / ViewRange * 100f) + "%";
            _zoomReset.style.display = ViewRange < 1f - 0.001f ? DisplayStyle.Flex : DisplayStyle.None;
        }

        private static void SetIfChanged(FloatField f, float v)
        {
            if (f.focusController?.focusedElement == f) return; // 入力中は上書きしない
            if (!Mathf.Approximately(f.value, v)) f.SetValueWithoutNotify(v);
        }

        private static void SetChip(Button b, bool on)
        {
            b.EnableInClassList("dennoko-button-active", on);
        }

        /// <summary>タブ/ウィンドウの表示切替。非表示時は Tick を止め、表示開始時に一度だけ再構築する。</summary>
        public void SetActive(bool active)
        {
            if (_active == active) return;
            _active = active;
            if (active)
            {
                RefreshStructure();
            }
            else
            {
                // 非表示の間に別ウィンドウ側で編集されると選択が別のキーを指し得るため、持ち越さない
                FinishKeyDrag(commitUndo: true);
                CancelMarquee();
                ClearSelection();
            }
        }

        // 別窓化（埋め込み時）/ 結合（別ウィンドウ時）
        private void OnDetachAttach()
        {
            if (_isSeparateWindow) _window.Close();
            else DenEmoTimelineWindow.ShowWindow();
        }

        /// <summary>毎フレーム相当の追従（表示中のみ）。現在時刻・再生の反映と再描画。</summary>
        public void Tick()
        {
            if (!_active || _root == null) return;

            // クリップが外部（クリップカード等）で差し替わったら作り直す
            if (!ReferenceEquals(_mode.ClipModel.Clip, _lastClip))
            {
                RefreshStructure();
                return;
            }
            if (_mode.ClipModel.Clip == null) return;

            var m = _mode.ClipModel;
            if (m.Revision != _lastRevision)
            {
                RebuildTrackRows();
                SanitizeSelection();
                MarkAllDirty();
            }
            else if (m.CurveVersion != _lastCurveVersion)
            {
                _lastCurveVersion = m.CurveVersion;
                SanitizeSelection();
                MarkTimeDirty();
                LayoutActionRow();
            }

            RefreshValues();
            UpdateVisibleTrackRows(forceRebind: false);

            bool viewChanged = !Mathf.Approximately(_viewStart, _lastViewStart)
                            || !Mathf.Approximately(_viewEnd, _lastViewEnd);
            bool timeChanged = !Mathf.Approximately(m.CurrentTime, _lastCurrentTime);
            bool blockFlash  = _blockFlashFrame >= 0 && EditorApplication.timeSinceStartup < _blockFlashUntil;

            if (viewChanged)
            {
                _lastViewStart   = _viewStart;
                _lastViewEnd     = _viewEnd;
                _lastCurrentTime = m.CurrentTime;
                MarkAllDirty();
            }
            else if (timeChanged || blockFlash || _draggingKey || _mode.Playback.IsPlaying)
            {
                _lastCurrentTime = m.CurrentTime;
                MarkTimeDirty();
            }
        }

        /// <summary>現在時刻・ブロックフラッシュのみ変わった際の軽量再描画（可視トラックレーン＋スクラバーのみ）。</summary>
        private void MarkTimeDirty()
        {
            _scrubLane?.MarkDirtyRepaint();
            _fillerLane?.MarkDirtyRepaint();
            for (int i = 0; i < _visibleTrackPoolCount && i < _trackPool.Count; i++)
                _trackPool[i].Lane.MarkDirtyRepaint();
        }

        private void MarkAllDirty()
        {
            foreach (var lane in _lanes) lane.MarkDirtyRepaint();
            _fillerLane?.MarkDirtyRepaint();
            for (int i = 0; i < _visibleTrackPoolCount && i < _trackPool.Count; i++)
                _trackPool[i].Lane.MarkDirtyRepaint();
            LayoutRulerLabels();
            LayoutActionRow();
        }

        // ─── Coordinate helpers ───────────────────────────────────────────────

        private float ClipLen => _mode.ClipModel.ClipLength;

        private float TimeToX(float time, float laneW)
        {
            if (ClipLen <= 0f) return LANE_PAD_X;
            float usableW = Mathf.Max(1f, laneW - LANE_PAD_X * 2f);
            return LANE_PAD_X + (((time / ClipLen) - _viewStart) / ViewRange) * usableW;
        }

        private float XToTime(float x, float laneW)
        {
            if (laneW <= 0f || ClipLen <= 0f) return 0f;
            float usableW = Mathf.Max(1f, laneW - LANE_PAD_X * 2f);
            float norm = _viewStart + ((x - LANE_PAD_X) / usableW) * ViewRange;
            return Mathf.Clamp01(norm) * ClipLen;
        }

        // ─── Drawing ──────────────────────────────────────────────────────────

        private static void Line(Painter2D p, float x0, float y0, float x1, float y1, Color c, float w = 1f)
        {
            p.strokeColor = c; p.lineWidth = w;
            p.BeginPath(); p.MoveTo(new Vector2(x0, y0)); p.LineTo(new Vector2(x1, y1)); p.Stroke();
        }

        private static void FillRect(Painter2D p, float x, float y, float w, float h, Color c)
        {
            p.fillColor = c;
            p.BeginPath();
            p.MoveTo(new Vector2(x, y)); p.LineTo(new Vector2(x + w, y));
            p.LineTo(new Vector2(x + w, y + h)); p.LineTo(new Vector2(x, y + h));
            p.ClosePath(); p.Fill();
        }

        // ルーラーの目盛り線のみを描画する（ラベルは LayoutRulerLabels で配置）。
        private void DrawRuler(MeshGenerationContext ctx)
        {
            var lane = ctx.visualElement;
            float w = lane.contentRect.width, h = lane.contentRect.height;
            if (w <= 0f) return;
            var p = ctx.painter2D;
            var m = _mode.ClipModel;
            int total = m.TotalFrames;
            if (total <= 0) return;

            float sepY = h * 0.5f;
            Line(p, 0, sepY, w, sepY, _cOutline);

            int step = CalcRulerStep(total, w / ViewRange);
            int fStart = Mathf.FloorToInt(_viewStart * total);
            int fEnd   = Mathf.CeilToInt(_viewEnd * total);
            fStart -= fStart % step;
            for (int f = fStart; f <= fEnd; f += step)
            {
                if (f < 0) continue;
                float x = TimeToX(m.FrameToTime(f), w);
                if (x < 0 || x > w) continue;
                Line(p, x, sepY - 5f, x, sepY, _cOutline);
            }

            const float SEC = 0.1f;
            float visStartSec = _viewStart * m.ClipLength;
            float visEndSec   = _viewEnd * m.ClipLength;
            int startIdx = Mathf.Max(0, Mathf.FloorToInt(visStartSec / SEC) - 1);
            int endIdx   = Mathf.CeilToInt(visEndSec / SEC) + 1;
            for (int i = startIdx; i <= endIdx; i++)
            {
                float t = i * SEC;
                if (t > m.ClipLength + 0.001f) break;
                float x = TimeToX(t, w);
                if (x < 0 || x > w) continue;
                Line(p, x, h - 5f, x, h, _cOutline);
            }
        }

        // ルーラーの数値ラベルをプールで配置する（描画外＝ツリー変更が許される文脈で呼ぶ）。
        private void LayoutRulerLabels()
        {
            if (_rulerLane == null || _mode?.ClipModel?.Clip == null) return;
            float w = _rulerLane.contentRect.width;
            float h = _rulerLane.contentRect.height;
            var m = _mode.ClipModel;
            int total = m.TotalFrames;
            if (w <= 0f || total <= 0) { HideExtra(_frameLabels, 0); HideExtra(_secLabels, 0); return; }

            float sepY = h * 0.5f;

            int step = CalcRulerStep(total, w / ViewRange);
            int fStart = Mathf.FloorToInt(_viewStart * total);
            int fEnd   = Mathf.CeilToInt(_viewEnd * total);
            fStart -= fStart % step;
            int fi = 0;
            for (int f = fStart; f <= fEnd; f += step)
            {
                if (f < 0) continue;
                float x = TimeToX(m.FrameToTime(f), w);
                if (x < 0 || x + 24 > w) continue;
                PlaceLabel(_frameLabels, fi++, _rulerLane, f.ToString(), x + 2, 1, false);
            }
            HideExtra(_frameLabels, fi);

            const float SEC = 0.1f;
            float pxPer01 = (w * SEC) / (m.ClipLength * ViewRange);
            int labelSkip = Mathf.Max(1, Mathf.CeilToInt(26f / Mathf.Max(0.001f, pxPer01)));
            float visStartSec = _viewStart * m.ClipLength;
            float visEndSec   = _viewEnd * m.ClipLength;
            int startIdx = Mathf.Max(0, Mathf.FloorToInt(visStartSec / SEC) - 1);
            int endIdx   = Mathf.CeilToInt(visEndSec / SEC) + 1;
            int si = 0;
            for (int i = startIdx; i <= endIdx; i++)
            {
                float t = i * SEC;
                if (t > m.ClipLength + 0.001f) break;
                float x = TimeToX(t, w);
                if (x < 0 || x + 30 > w) continue;
                if (i % labelSkip == 0)
                    PlaceLabel(_secLabels, si++, _rulerLane, t.ToString("0.0"), x + 2, sepY + 1, true);
            }
            HideExtra(_secLabels, si);
        }

        private void DrawScrubber(MeshGenerationContext ctx)
        {
            var lane = ctx.visualElement;
            float w = lane.contentRect.width, h = lane.contentRect.height;
            if (w <= 0f) return;
            var p = ctx.painter2D;
            var m = _mode.ClipModel;
            float sx = TimeToX(m.CurrentTime, w);
            FillRect(p, sx - 5f, 0, 10f, h, _cTextPrim);
            Line(p, sx, 0, sx, h, ScrubberWhite, 2f);
        }

        private void DrawScrollbar(MeshGenerationContext ctx)
        {
            var lane = ctx.visualElement;
            float w = lane.contentRect.width, h = lane.contentRect.height;
            if (w <= 0f) return;
            if (ViewRange >= 1f - 0.001f) return; // ズームなし時は非表示
            var p = ctx.painter2D;
            float thumbX = _viewStart * w;
            float thumbW = Mathf.Max(12f, ViewRange * w);
            FillRect(p, thumbX, 1, thumbW, h - 2, _cSurface2);
            Line(p, thumbX, 1, thumbX + thumbW, 1, _cOutline);
            Line(p, thumbX, h - 1, thumbX + thumbW, h - 1, _cOutline);
        }

        private void DrawTrackLane(MeshGenerationContext ctx, AnimationTrack track)
        {
            var lane = ctx.visualElement;
            float w = lane.contentRect.width, h = lane.contentRect.height;
            if (w <= 0f) return;
            var p = ctx.painter2D;
            var m = _mode.ClipModel;

            float cy = h * 0.5f;
            Line(p, 0, cy, w, cy, _cOutline);

            // 現在時刻ライン
            float sx = TimeToX(m.CurrentTime, w);
            if (sx >= 0 && sx <= w) Line(p, sx, 0, sx, h, CurrentLine, 2f);

            // ブロックフラッシュ
            if (_blockFlashFrame >= 0 && EditorApplication.timeSinceStartup < _blockFlashUntil)
            {
                float bx = TimeToX(m.FrameToTime(_blockFlashFrame), w);
                if (bx >= 0 && bx <= w) Line(p, bx, 0, bx, h, _cWarning, 2f);
            }

            // キーフレームダイヤ（トラック単位で 1 回だけ選択集合を引く）
            float tol = m.FrameTolerance;
            bool hasSel = _selectedKeys.TryGetFrames(track.ShapeName, out var selFrames);
            foreach (float kt in track.KeyTimes)
            {
                float kx = TimeToX(kt, w);
                if (kx < -DIAMOND_SIZE - 2f || kx > w + DIAMOND_SIZE + 2f) continue;
                bool current  = Mathf.Abs(kt - m.CurrentTime) <= tol;
                bool selected = hasSel && selFrames.Contains(m.TimeToFrame(kt));
                if (selected)
                {
                    Diamond(p, kx, cy, DIAMOND_SIZE + 1.5f, _cSelectionBorder);
                    if (current)
                        Diamond(p, kx, cy, DIAMOND_SIZE - 1.5f, _cTextPrim);
                }
                else
                {
                    Diamond(p, kx, cy, DIAMOND_SIZE + (current ? 1f : 0f), current ? _cTextPrim : _cTextSecond);
                }
            }
        }

        private void DrawFillerLane(MeshGenerationContext ctx)
        {
            var lane = ctx.visualElement;
            float w = lane.contentRect.width, h = lane.contentRect.height;
            if (w <= 0f || h <= 0f || _mode?.ClipModel?.Clip == null) return;
            var p = ctx.painter2D;
            var m = _mode.ClipModel;

            // 現在時刻ライン
            float sx = TimeToX(m.CurrentTime, w);
            if (sx >= 0 && sx <= w) Line(p, sx, 0, sx, h, CurrentLine, 2f);

            // ブロックフラッシュ
            if (_blockFlashFrame >= 0 && EditorApplication.timeSinceStartup < _blockFlashUntil)
            {
                float bx = TimeToX(m.FrameToTime(_blockFlashFrame), w);
                if (bx >= 0 && bx <= w) Line(p, bx, 0, bx, h, _cWarning, 2f);
            }
        }

        private static void Diamond(Painter2D p, float cx, float cy, float d, Color c)
        {
            p.fillColor = c;
            p.BeginPath();
            p.MoveTo(new Vector2(cx, cy - d));
            p.LineTo(new Vector2(cx + d, cy));
            p.LineTo(new Vector2(cx, cy + d));
            p.LineTo(new Vector2(cx - d, cy));
            p.ClosePath(); p.Fill();
        }

        // ルーラーラベルのプール配置
        private void PlaceLabel(List<Label> pool, int idx, VisualElement parent, string text, float x, float y, bool tiny)
        {
            Label lbl;
            if (idx < pool.Count) lbl = pool[idx];
            else
            {
                lbl = new Label();
                lbl.AddToClassList(tiny ? "dennoko-tl-tick-tiny" : "dennoko-tl-tick");
                lbl.pickingMode = PickingMode.Ignore;
                parent.Add(lbl);
                pool.Add(lbl);
            }
            lbl.style.display = DisplayStyle.Flex;
            lbl.text = text;
            // ラベルはレーン基準の絶対座標（レーンは左パネルの右にあるため親はレーン）
            lbl.style.left = x;
            lbl.style.top  = y;
        }

        private static void HideExtra(List<Label> pool, int usedCount)
        {
            for (int i = usedCount; i < pool.Count; i++)
                pool[i].style.display = DisplayStyle.None;
        }

        private static int CalcRulerStep(int totalFrames, float pixelWidth)
        {
            if (totalFrames <= 0 || pixelWidth <= 0) return 1;
            float pxPerFrame = pixelWidth / totalFrames;
            int step = Mathf.Max(1, Mathf.RoundToInt(40f / pxPerFrame));
            int[] nice = { 1, 2, 5, 10, 15, 20, 30, 60, 120 };
            foreach (int n in nice) if (n >= step) return n;
            return step;
        }

        // ─── Pointer: seek / zoom ─────────────────────────────────────────────

        private void RegisterSeekAndZoom(VisualElement lane)
        {
            lane.RegisterCallback<PointerDownEvent>(evt =>
            {
                if (evt.button != 0) return;
                if (!_selectedKeys.IsEmpty || _selectionAnchor.HasValue)
                    ClearSelection();
                _draggingScrubber = true;
                lane.CapturePointer(evt.pointerId);
                SeekFromX(evt.localPosition.x, lane.contentRect.width);
                evt.StopPropagation();
            });
            lane.RegisterCallback<PointerMoveEvent>(evt =>
            {
                if (!_draggingScrubber) return;
                if ((evt.pressedButtons & 1) == 0)
                {
                    _draggingScrubber = false;
                    if (lane.HasPointerCapture(evt.pointerId)) lane.ReleasePointer(evt.pointerId);
                    return;
                }
                SeekFromX(evt.localPosition.x, lane.contentRect.width);
                evt.StopPropagation();
            });
            lane.RegisterCallback<PointerUpEvent>(evt =>
            {
                if (!_draggingScrubber) return;
                _draggingScrubber = false;
                if (lane.HasPointerCapture(evt.pointerId)) lane.ReleasePointer(evt.pointerId);
                evt.StopPropagation();
            });
            lane.RegisterCallback<PointerCancelEvent>(evt =>
            {
                if (!_draggingScrubber) return;
                _draggingScrubber = false;
                if (lane.HasPointerCapture(evt.pointerId)) lane.ReleasePointer(evt.pointerId);
            });
            lane.RegisterCallback<PointerCaptureOutEvent>(_ => _draggingScrubber = false);
            lane.RegisterCallback<WheelEvent>(evt =>
            {
                // 外側 ScrollView との競合を避けるため、埋め込み時は Ctrl/Cmd 必須
                if (_requireZoomModifier && !evt.ctrlKey && !evt.commandKey) return;
                ZoomAt(evt.localMousePosition.x, lane.contentRect.width, evt.delta.y);
                evt.StopPropagation();
            });
        }

        private void SeekFromX(float x, float laneW)
        {
            var m = _mode.ClipModel;
            float t = XToTime(x, laneW);
            SeekTo(m.SnapToFrame(t));
        }

        private void ZoomAt(float x, float laneW, float deltaY)
        {
            if (laneW <= 0f) return;
            float usableW = Mathf.Max(1f, laneW - LANE_PAD_X * 2f);
            float mouseNorm = Mathf.Clamp01(_viewStart + ((x - LANE_PAD_X) / usableW) * ViewRange);
            float zoom = deltaY > 0f ? 1.15f : (1f / 1.15f);
            ApplyZoom(mouseNorm, zoom);
        }

        private void ZoomCentered(float zoomFactor)
        {
            float anchor = (_viewStart + _viewEnd) * 0.5f;
            if (ClipLen > 0f)
            {
                float curNorm = Mathf.Clamp01(_mode.ClipModel.CurrentTime / ClipLen);
                if (curNorm >= _viewStart && curNorm <= _viewEnd)
                    anchor = curNorm;
            }
            ApplyZoom(anchor, zoomFactor);
        }

        private void ApplyZoom(float anchorNorm, float zoomFactor)
        {
            float newRange = Mathf.Clamp(ViewRange * zoomFactor, MIN_VIEW_RANGE, 1f);
            _viewStart = anchorNorm - (anchorNorm - _viewStart) * (newRange / ViewRange);
            _viewEnd = _viewStart + newRange;
            if (_viewStart < 0f) { _viewEnd -= _viewStart; _viewStart = 0f; }
            if (_viewEnd > 1f) { _viewStart -= (_viewEnd - 1f); _viewEnd = 1f; }
            _viewStart = Mathf.Clamp01(_viewStart);
            _viewEnd = Mathf.Clamp01(_viewEnd);
            MarkAllDirty();
            RefreshValues();
        }

        private void RegisterScrollbar(VisualElement lane)
        {
            lane.RegisterCallback<PointerDownEvent>(evt =>
            {
                if (evt.button != 0 || ViewRange >= 1f - 0.001f) return;
                float w = lane.contentRect.width;
                float thumbX = _viewStart * w;
                float thumbW = Mathf.Max(12f, ViewRange * w);
                _draggingViewScroll = true;
                _viewScrollGrabOffset = (evt.localPosition.x >= thumbX && evt.localPosition.x <= thumbX + thumbW)
                    ? evt.localPosition.x - thumbX : thumbW * 0.5f;
                lane.CapturePointer(evt.pointerId);
                MoveViewScroll(evt.localPosition.x, w);
                evt.StopPropagation();
            });
            lane.RegisterCallback<PointerMoveEvent>(evt =>
            {
                if (!_draggingViewScroll) return;
                if ((evt.pressedButtons & 1) == 0)
                {
                    _draggingViewScroll = false;
                    if (lane.HasPointerCapture(evt.pointerId)) lane.ReleasePointer(evt.pointerId);
                    return;
                }
                MoveViewScroll(evt.localPosition.x, lane.contentRect.width);
                evt.StopPropagation();
            });
            lane.RegisterCallback<PointerUpEvent>(evt =>
            {
                if (!_draggingViewScroll) return;
                _draggingViewScroll = false;
                if (lane.HasPointerCapture(evt.pointerId)) lane.ReleasePointer(evt.pointerId);
                evt.StopPropagation();
            });
            lane.RegisterCallback<PointerCancelEvent>(evt =>
            {
                if (!_draggingViewScroll) return;
                _draggingViewScroll = false;
                if (lane.HasPointerCapture(evt.pointerId)) lane.ReleasePointer(evt.pointerId);
            });
            lane.RegisterCallback<PointerCaptureOutEvent>(_ => _draggingViewScroll = false);
        }

        private void MoveViewScroll(float mouseX, float w)
        {
            if (w <= 0f) return;
            float range = ViewRange;
            float newStart = (mouseX - _viewScrollGrabOffset) / w;
            _viewStart = Mathf.Clamp(newStart, 0f, 1f - range);
            _viewEnd = _viewStart + range;
            MarkAllDirty();
            RefreshValues();
        }

        // ─── Pointer: keyframe drag / context ─────────────────────────────────

        private void RegisterTrackLane(VisualElement lane, TrackRowWidget widget)
        {
            lane.RegisterCallback<PointerDownEvent>(evt =>
            {
                var track = widget.BoundTrack;
                if (track == null) return;
                float w = lane.contentRect.width;
                var m = _mode.ClipModel;
                int hit = HitKey(track, evt.localPosition.x, w);
                if (evt.button == 1)
                {
                    if (hit >= 0) ShowKeyContextMenu(track.ShapeName, track.KeyTimes[hit]);
                    else ShowTimelineContextMenu();
                    evt.StopPropagation();
                    return;
                }
                if (evt.button != 0 || hit < 0) return;

                float kt = track.KeyTimes[hit];
                int clickedFrame = m.TimeToFrame(kt);
                bool ctrl  = evt.ctrlKey || evt.commandKey;
                bool shift = evt.shiftKey;

                if (ctrl)
                {
                    HandleKeyCtrlClick(track.ShapeName, clickedFrame);
                    evt.StopPropagation();
                    return;
                }
                if (shift)
                {
                    HandleKeyShiftClick(track.ShapeName, clickedFrame);
                    evt.StopPropagation();
                    return;
                }

                bool alreadySelected = _selectedKeys.Contains(track.ShapeName, clickedFrame);
                _draggingKey            = true;
                _dragKeyMoved           = false;
                _dragMovedAny           = false;
                _dragStartX             = evt.localPosition.x;
                _dragFrame              = clickedFrame;
                _dragShape              = track.ShapeName;
                _dragClickedSelectedKey = alreadySelected;
                _dragMode               = alreadySelected ? KeyDragMode.Selection : KeyDragMode.SingleKey;
                _dragCaptureElement     = lane;
                _dragCapturePointerId   = evt.pointerId;
                _dragOriginals.Clear();
                lane.CapturePointer(evt.pointerId);

                if (!alreadySelected)
                {
                    // 未選択キーの単クリック: 選択を全解除し起点のみ記録してシーク（1件選択にはしない）
                    if (!_selectedKeys.IsEmpty) ClearSelection();
                    _selectionAnchor = (track.ShapeName, clickedFrame);
                    _mode.Playback.Stop();
                    m.CurrentTime = kt;
                    _mode.Preview.SampleAt(kt);
                    RefreshValues();
                    MarkTimeDirty();
                    _window.Repaint();
                }
                evt.StopPropagation();
            });
            lane.RegisterCallback<PointerMoveEvent>(evt =>
            {
                var track = widget.BoundTrack;
                if (track == null) return;
                bool isThisDrag = _draggingKey
                    && (_dragMode == KeyDragMode.SingleKey || _dragMode == KeyDragMode.Selection)
                    && _dragShape == track.ShapeName;
                if (!isThisDrag) { UpdateHoverTip(lane, track, evt.localPosition.x); return; }
                if ((evt.pressedButtons & 1) == 0)
                {
                    FinishKeyDrag(commitUndo: true);
                    return;
                }
                if (!_dragKeyMoved)
                {
                    if (Mathf.Abs(evt.localPosition.x - _dragStartX) < KEY_DRAG_THRESHOLD_PX) return;
                    _dragKeyMoved = true;
                    CaptureDragOriginals();
                }
                MoveDraggedKeys(evt.localPosition.x, lane.contentRect.width);
                evt.StopPropagation();
            });
            lane.RegisterCallback<PointerUpEvent>(evt =>
            {
                if (!_draggingKey) return;
                bool clickedSelWithoutMove = _dragClickedSelectedKey && !_dragKeyMoved;
                string clickedShape = _dragShape;
                int    clickedFrame = _dragFrame;
                FinishKeyDrag(commitUndo: true);

                // 選択済みキーをドラッグせず離した場合は選択を解除してそのキーを起点・シークする
                if (clickedSelWithoutMove && !string.IsNullOrEmpty(clickedShape))
                {
                    ClearSelection();
                    _selectionAnchor = (clickedShape, clickedFrame);
                    var m = _mode.ClipModel;
                    _mode.Playback.Stop();
                    m.CurrentTime = m.FrameToTime(clickedFrame);
                    _mode.Preview.SampleAt(m.CurrentTime);
                    RefreshValues();
                    MarkTimeDirty();
                    _window.Repaint();
                }
                evt.StopPropagation();
            });
            lane.RegisterCallback<PointerCancelEvent>(evt =>
            {
                if (!_draggingKey) return;
                FinishKeyDrag(commitUndo: true);
            });
            lane.RegisterCallback<PointerCaptureOutEvent>(_ =>
            {
                if (!_draggingKey || _dragCaptureElement != lane) return;
                FinishKeyDrag(commitUndo: true);
            });
            lane.RegisterCallback<WheelEvent>(evt =>
            {
                // トラック領域は縦スクロールと競合するため、Ctrl/Cmd + ホイールでズームする
                if (!evt.ctrlKey && !evt.commandKey) return;
                ZoomAt(evt.localMousePosition.x, lane.contentRect.width, evt.delta.y);
                evt.StopPropagation();
            });
        }

        /// <summary>
        /// ドラッグ中のキー（単一キー／↔ 1フレーム／複数選択）をレーン内 X 座標が指すフレームへ移動する。
        /// 移動中は Undo を記録せず、FinishKeyDrag にてジェスチャ全体を 1 つの Undo として確定する。
        /// </summary>
        private void MoveDraggedKeys(float localX, float laneW)
        {
            var m = _mode.ClipModel;
            float t = XToTime(localX, laneW);
            int targetFrame = Mathf.RoundToInt(Mathf.Clamp(t * m.FPS, 0f, m.TotalFrames));
            int delta = targetFrame - _dragFrame;
            if (delta == 0) return;

            CaptureDragOriginals();

            if (_dragMode == KeyDragMode.Selection)
            {
                int moved = _mode.Editor.MoveKeySelection(_selectedKeys, delta, out int blockFrame);
                if (moved != 0)
                {
                    _dragMovedAny = true;
                    _dragFrame += moved;
                    _selectedKeys.ShiftFrames(moved);
                    if (_selectionAnchor.HasValue)
                        _selectionAnchor = (_selectionAnchor.Value.shapeName, _selectionAnchor.Value.frame + moved);
                    if (_actionAnchorFrame >= 0)
                        _actionAnchorFrame += moved;
                    m.CurrentTime = m.FrameToTime(_dragFrame);
                    _mode.Preview.SampleAt(m.CurrentTime);
                    _window.Repaint();
                }
                if (moved != delta && blockFrame >= 0)
                {
                    _blockFlashFrame = blockFrame;
                    _blockFlashUntil = EditorApplication.timeSinceStartup + 0.4;
                }
            }
            else
            {
                string targetShape = _dragMode == KeyDragMode.SingleKey ? _dragShape : null;
                int reached = _mode.Editor.MoveKeys(_dragFrame, targetFrame, targetShape, recordUndo: false);
                if (reached != _dragFrame)
                {
                    _dragMovedAny = true;
                    _dragFrame = reached;
                    if (targetShape != null && _selectionAnchor.HasValue && _selectionAnchor.Value.shapeName == targetShape)
                        _selectionAnchor = (targetShape, reached);
                    if (targetShape == null)
                        _actionAnchorFrame = reached;
                    m.CurrentTime = m.FrameToTime(reached);
                    _mode.Preview.SampleAt(m.CurrentTime);
                    _window.Repaint();
                }
                if (reached != targetFrame)
                {
                    // 他キーにブロックされた: 停止位置の隣にあるブロック元キーを一瞬ハイライトする
                    _blockFlashFrame = reached + (targetFrame > reached ? 1 : -1);
                    _blockFlashUntil = EditorApplication.timeSinceStartup + 0.4;
                }
            }

            RefreshValues();
            MarkTimeDirty();
            LayoutActionRow();
        }

        private int HitKey(AnimationTrack track, float x, float laneW)
        {
            var times = track.KeyTimes;
            for (int i = 0; i < times.Length; i++)
            {
                float kx = TimeToX(times[i], laneW);
                if (Mathf.Abs(kx - x) <= DIAMOND_SIZE + 3f) return i;
            }
            return -1;
        }

        private void UpdateHoverTip(VisualElement lane, AnimationTrack track, float x)
        {
            int hit = HitKey(track, x, lane.contentRect.width);
            if (hit < 0) { if (!string.IsNullOrEmpty(lane.tooltip)) lane.tooltip = string.Empty; return; }
            float kt = track.KeyTimes[hit];
            lane.tooltip = $"F:{_mode.ClipModel.TimeToFrame(kt)}  V:{track.Curve.Evaluate(kt):F1}";
        }

        // ─── Transport / edit operations（ロジックへ接続） ────────────────────

        private void SeekTo(float time)
        {
            var m = _mode.ClipModel;
            _mode.NotifyBeforeSeek();
            _mode.Playback.Stop();
            m.CurrentTime = Mathf.Clamp(time, 0f, m.ClipLength);
            _mode.Preview.SampleAt(m.CurrentTime);
            bool viewShifted = EnsureScrubberVisible();
            RefreshValues();
            if (viewShifted) MarkAllDirty();
            else             MarkTimeDirty();
            _window.Repaint();
        }

        private void StepFrame(int dir)
        {
            var m = _mode.ClipModel;
            SeekTo(m.CurrentTime + dir / Mathf.Max(1f, m.FPS));
        }

        private void GoToPrevKey()
        {
            float prev = _mode.ClipModel.PrevKeyTime(_mode.ClipModel.CurrentTime);
            if (prev >= 0f) SeekTo(prev);
        }

        private void GoToNextKey()
        {
            float next = _mode.ClipModel.NextKeyTime(_mode.ClipModel.CurrentTime);
            if (next >= 0f) SeekTo(next);
        }

        private void TogglePlay()
        {
            if (!_mode.Playback.IsPlaying)
                _mode.NotifyBeforeSeek();
            _mode.Playback.Toggle();
            RefreshValues();
            _window.Repaint();
        }

        private bool EnsureScrubberVisible()
        {
            var m = _mode.ClipModel;
            if (m.ClipLength <= 0f) return false;
            float norm = m.CurrentTime / m.ClipLength;
            if (norm < _viewStart || norm > _viewEnd)
            {
                float half = ViewRange * 0.5f;
                _viewStart = Mathf.Clamp01(norm - half);
                _viewEnd = Mathf.Clamp01(_viewStart + ViewRange);
                return true;
            }
            return false;
        }

        private void AddOrUpdateKey(string shapeName)
        {
            var smr = _model?.TargetSkinnedMesh;
            if (smr == null || smr.sharedMesh == null) return;
            int index = smr.sharedMesh.GetBlendShapeIndex(shapeName);
            if (index < 0) return;
            _mode.Editor.RecordKey(shapeName, _mode.ClipModel.CurrentTime, smr.GetBlendShapeWeight(index), _mode.CurrentInterp);
            _mode.Preview.SampleAt(_mode.ClipModel.CurrentTime);
            RefreshStructure();
            _window.Repaint();
        }

        private void DeleteTrack(string shapeName)
        {
            if (!EditorUtility.DisplayDialog(
                DenEmoLoc.T("dlg.timeline.deleteTrack.title"),
                DenEmoLoc.Tf("dlg.timeline.deleteTrack.msg", shapeName),
                DenEmoLoc.T("dlg.yes"), DenEmoLoc.T("dlg.no"))) return;
            _mode.Editor.DeleteTrack(shapeName);
            RefreshStructure();
            _window.Repaint();
        }

        private void ApplyLength(float newLen)
        {
            var m = _mode.ClipModel;
            int outside = 0;
            foreach (float t in m.AllKeyTimes)
                if (t > newLen + m.FrameTolerance) outside++;
            if (outside > 0)
            {
                int choice = EditorUtility.DisplayDialogComplex(
                    DenEmoLoc.T("dlg.timeline.shorten.title"),
                    DenEmoLoc.Tf("dlg.timeline.shorten.msg", outside),
                    DenEmoLoc.T("dlg.timeline.shorten.keep"),
                    DenEmoLoc.T("dlg.cancel"),
                    DenEmoLoc.T("dlg.timeline.shorten.delete"));
                if (choice == 1) { RefreshValues(); return; }
                if (choice == 2) _mode.Editor.DeleteKeysAfter(newLen);
            }
            m.ClipLength = newLen;
            if (m.CurrentTime > newLen) m.CurrentTime = newLen;
            _mode.Preview.SampleAt(m.CurrentTime);
            RefreshStructure();
            _window.Repaint();
        }

        private void ApplyInterpAll()
        {
            string interpName = new[] { "Step", "Linear", "Ease" }[(int)_mode.CurrentInterp];
            if (!EditorUtility.DisplayDialog(
                DenEmoLoc.T("dlg.timeline.applyInterpAll.title"),
                DenEmoLoc.Tf("dlg.timeline.applyInterpAll.msg", interpName),
                DenEmoLoc.T("dlg.yes"), DenEmoLoc.T("dlg.no"))) return;
            _mode.Editor.SetAllKeysInterpolation(_mode.CurrentInterp);
            _mode.Preview.SampleAt(_mode.ClipModel.CurrentTime);
            RefreshStructure();
            _window.Repaint();
        }

        // ─── Action row（フレーム単位のドラッグ移動ハンドル） ─────────────────

        /// <summary>
        /// トラック下部のフレーム移動ハンドル行を作る。キーのある各時刻に ↔ ハンドルを置き、
        /// ドラッグでそのフレームの全トラックのキーをまとめて移動する。
        /// キーの一括追加・削除はレーンの右クリックメニュー（ShowTimelineContextMenu）から行う。
        /// </summary>
        private void BuildActionRow(VisualElement area)
        {
            var row = Strip(out _);

            _actionLane = new VisualElement();
            _actionLane.AddToClassList("dennoko-tl-lane");
            _actionLane.AddToClassList("dennoko-tl-action-lane");
            _actionLane.style.height = ACTION_ROW_HEIGHT;
            _actionLane.RegisterCallback<GeometryChangedEvent>(_ => LayoutActionRow());
            RegisterContextMenu(_actionLane);
            row.Add(_actionLane);

            area.Add(row);
        }

        /// <summary>
        /// ハンドル行のキー単位ウィジェットを、現在のキー時刻とビュー範囲に合わせて配置する。
        /// ルーラーラベルと同じくプール再利用で、描画外（ツリー変更が許される文脈）から呼ぶ。
        /// </summary>
        private void LayoutActionRow()
        {
            if (_actionLane == null || _mode?.ClipModel?.Clip == null) return;
            var m = _mode.ClipModel;
            float w = _actionLane.contentRect.width;
            if (w <= 0f || m.ClipLength <= 0f) { HideExtraActionKeys(0); return; }

            int used = 0;
            int lastFrame = int.MinValue;
            foreach (float kTime in m.AllKeyTimes)
            {
                // 同一フレームにサブフレーム重複キー（旧 Pose 保存の 0.0001s 等）がある場合、↔ ハンドルの重複配置を防ぐ
                int frame = m.TimeToFrame(kTime);
                if (frame == lastFrame) continue;
                lastFrame = frame;

                float kx = TimeToX(kTime, w);
                if (kx < -ACTION_KEY_WIDTH || kx > w + ACTION_KEY_WIDTH) continue;
                var widget = GetActionKey(used++);
                widget.Time = kTime;
                widget.Handle.style.display = DisplayStyle.Flex;
                widget.Handle.style.left = kx - ACTION_KEY_WIDTH * 0.5f;
                widget.Handle.EnableInClassList("dennoko-tl-action-handle--selected", IsFrameFullySelected(frame));
            }
            HideExtraActionKeys(used);
        }

        private ActionKeyWidget GetActionKey(int idx)
        {
            if (idx < _actionKeys.Count) return _actionKeys[idx];

            var widget = new ActionKeyWidget();
            widget.Handle = new Label("↔") { tooltip = DenEmoLoc.T("ui.timeline.moveFrame.tip") };
            widget.Handle.AddToClassList("dennoko-tl-action-handle");
            RegisterFrameDrag(widget);

            _actionLane.Add(widget.Handle);
            _actionKeys.Add(widget);
            return widget;
        }

        private void HideExtraActionKeys(int usedCount)
        {
            for (int i = usedCount; i < _actionKeys.Count; i++)
                _actionKeys[i].Handle.style.display = DisplayStyle.None;
        }

        /// <summary>↔ ハンドル: 通常ドラッグでフレーム全体移動、Ctrl/Shift で複数フレーム選択、選択済みハンドルドラッグで選択全体移動。</summary>
        private void RegisterFrameDrag(ActionKeyWidget widget)
        {
            var handle = widget.Handle;
            handle.RegisterCallback<PointerDownEvent>(evt =>
            {
                if (evt.button != 0) return;
                int frame = _mode.ClipModel.TimeToFrame(widget.Time);
                bool ctrl  = evt.ctrlKey || evt.commandKey;
                bool shift = evt.shiftKey;

                if (ctrl)
                {
                    HandleActionCtrlClick(frame);
                    evt.StopPropagation();
                    return;
                }
                if (shift)
                {
                    HandleActionShiftClick(frame);
                    evt.StopPropagation();
                    return;
                }

                bool fullSelected = IsFrameFullySelected(frame);
                if (!fullSelected) ClearSelection();
                _actionAnchorFrame = frame; // 次の Shift+クリックの起点
                _draggingKey          = true;
                _dragKeyMoved         = true;
                _dragMovedAny         = false;
                _dragStartX           = evt.position.x;
                _dragFrame            = frame;
                _dragShape            = null;
                _dragMode             = fullSelected ? KeyDragMode.Selection : KeyDragMode.SingleFrame;
                _dragCaptureElement   = handle;
                _dragCapturePointerId = evt.pointerId;
                _dragOriginals.Clear();
                handle.CapturePointer(evt.pointerId);
                evt.StopPropagation();
            });
            handle.RegisterCallback<PointerMoveEvent>(evt =>
            {
                if (!_draggingKey || _dragCaptureElement != handle) return;
                if ((evt.pressedButtons & 1) == 0)
                {
                    FinishKeyDrag(commitUndo: true);
                    return;
                }
                float w = _actionLane.contentRect.width;
                float x = _actionLane.WorldToLocal(new Vector2(evt.position.x, evt.position.y)).x;
                MoveDraggedKeys(x, w);
                evt.StopPropagation();
            });
            handle.RegisterCallback<PointerUpEvent>(evt =>
            {
                if (!_draggingKey || _dragCaptureElement != handle) return;
                bool clickedSelWithoutMove = _dragMode == KeyDragMode.Selection && !_dragMovedAny
                    && Mathf.Abs(evt.position.x - _dragStartX) < KEY_DRAG_THRESHOLD_PX; // 他キーに阻まれただけなら選択を残す
                int  clickedFrame          = _dragFrame;
                FinishKeyDrag(commitUndo: true);
                // 選択済みハンドルを動かさずに離した場合は、◆ と同じく選択を解除して起点だけ残す
                if (clickedSelWithoutMove)
                {
                    ClearSelection();
                    _actionAnchorFrame = clickedFrame;
                    MarkTimeDirty();
                    _window.Repaint();
                }
                evt.StopPropagation();
            });
            handle.RegisterCallback<PointerCancelEvent>(evt =>
            {
                if (!_draggingKey || _dragCaptureElement != handle) return;
                FinishKeyDrag(commitUndo: true);
            });
            handle.RegisterCallback<PointerCaptureOutEvent>(_ =>
            {
                if (!_draggingKey || _dragCaptureElement != handle) return;
                FinishKeyDrag(commitUndo: true);
            });
        }

        /// <summary>
        /// リスト表示中（検索・フィルター後）の全シェイプのキーを、現在時刻へ一括挿入する。
        /// Undo は AnimationClipEditor.RecordKeys が 1 スナップショットにまとめる。
        /// </summary>
        private void InsertKeysAtCurrentFrame()
        {
            if (_model == null || _mode.ClipModel.Clip == null) return;
            var m = _mode.ClipModel;

            var entries = new List<(string, float)>();
            foreach (var item in _model.Items)
            {
                if (!IsInsertTarget(item)) continue;
                var smr = item.OwnerSmr != null ? item.OwnerSmr : _model.TargetSkinnedMesh;
                if (smr == null || smr.sharedMesh == null) continue;
                if (item.Index < 0 || item.Index >= smr.sharedMesh.blendShapeCount) continue;
                entries.Add((item.Name, smr.GetBlendShapeWeight(item.Index)));
            }
            if (entries.Count == 0) return;

            _mode.Editor.RecordKeys(entries, m.CurrentTime, _mode.CurrentInterp);
            _mode.ClearUnrecordedTweaks();
            _mode.Preview.SampleAt(m.CurrentTime);
            RefreshStructure();
            _window.Repaint();
        }

        private static bool IsInsertTarget(ShapeKeyItem item)
            => item.IsVisible && !item.IsVrcShape && !item.IsLipSyncShape;

        private int CountInsertTargets()
        {
            if (_model == null) return 0;
            int n = 0;
            foreach (var item in _model.Items)
                if (IsInsertTarget(item)) n++;
            return n;
        }

        // ─── 未登録シェイプへの初期値キー一括追加（0F 固定） ──────────────────

        private bool IsUnkeyedInsertTarget(ShapeKeyItem item)
        {
            if (item == null || !item.IsVisible) return false;
            if (item.IsVrcShape || item.IsLipSyncShape) return false;
            var targetSmr = _model != null ? _model.TargetSkinnedMesh : null;
            if (targetSmr == null) return false;
            var owner = item.OwnerSmr != null ? item.OwnerSmr : targetSmr;
            if (owner != targetSmr) return false;
            return !_mode.ClipModel.TryGetTrack(item.Name, out _);
        }

        /// <summary>
        /// 未登録シェイプの追加対象件数を返す。
        /// 控えが無い（Play Mode 中等）場合は -1、キー有りのみフィルター有効中は 0 を返す。
        /// </summary>
        private int CountUnkeyedInsertTargets()
        {
            if (_model == null || _mode.ClipModel.Clip == null) return 0;
            if (_mode.TrackFilterEnabled) return 0;
            var provider = _mode.BaseWeightProvider;
            if (provider == null) return -1;

            int count = 0;
            bool anyChecked = false;
            foreach (var item in _model.Items)
            {
                if (!IsUnkeyedInsertTarget(item)) continue;
                anyChecked = true;
                if (!provider(item).HasValue) return -1;
                count++;
            }
            // 対象 0 件でも控え自体が無い状態なら無効化（0 で代用しない）
            if (!anyChecked && _model.Items.Count > 0 && !provider(_model.Items[0]).HasValue)
                return -1;
            return count;
        }

        private void InsertDefaultKeysForUnkeyed()
        {
            if (_model == null || _mode.ClipModel.Clip == null) return;
            if (_mode.TrackFilterEnabled) return;
            var provider = _mode.BaseWeightProvider;
            if (provider == null) return;

            var candidates = new List<(ShapeKeyItem item, float baseWeight)>();
            var nonZero    = new List<(string name, float weight)>();
            foreach (var item in _model.Items)
            {
                if (!IsUnkeyedInsertTarget(item)) continue;
                float? bw = provider(item);
                if (!bw.HasValue) return;
                candidates.Add((item, bw.Value));
                if (!Mathf.Approximately(bw.Value, 0f))
                    nonZero.Add((item.Name, bw.Value));
            }
            if (candidates.Count == 0) return;

            bool useZero = false;
            if (nonZero.Count > 0)
            {
                const int maxPreview = 10;
                int show = Mathf.Min(nonZero.Count, maxPreview);
                var sb = new System.Text.StringBuilder();
                string sep = DenEmoLoc.EnglishMode ? ", " : "、";
                for (int i = 0; i < show; i++)
                {
                    if (i > 0) sb.Append(sep);
                    sb.Append(nonZero[i].name).Append(" (").Append(nonZero[i].weight.ToString("0.#")).Append(')');
                }
                if (nonZero.Count > maxPreview)
                    sb.Append(DenEmoLoc.Tf("dlg.timeline.defaultKeys.more", nonZero.Count - maxPreview));

                int choice = EditorUtility.DisplayDialogComplex(
                    DenEmoLoc.T("dlg.timeline.defaultKeys.title"),
                    DenEmoLoc.Tf("dlg.timeline.defaultKeys.msg", nonZero.Count, sb.ToString()),
                    DenEmoLoc.T("dlg.timeline.defaultKeys.useBase"),
                    DenEmoLoc.T("dlg.cancel"),
                    DenEmoLoc.T("dlg.timeline.defaultKeys.useZero"));
                if (choice == 1) return; // キャンセル
                useZero = choice == 2;
            }

            // 保留中レコードを確定（未記録調整は破棄通知）。これでトラックが増え得るため直前に条件4を再判定する
            _mode.NotifyBeforeSeek();

            var entries = new List<(string, float)>(candidates.Count);
            for (int i = 0; i < candidates.Count; i++)
            {
                var (item, baseWeight) = candidates[i];
                if (_mode.ClipModel.TryGetTrack(item.Name, out _)) continue;
                entries.Add((item.Name, useZero ? 0f : baseWeight));
            }
            if (entries.Count == 0) return;

            _mode.Editor.RecordKeys(entries, 0f, _mode.CurrentInterp, undoLabel: "Add Default Keys (Unkeyed)");
            _mode.Preview.SampleAt(_mode.ClipModel.CurrentTime);
            RefreshStructure();
            _window.Repaint();
        }

        /// <summary>
        /// 指定時刻にある全トラックのキーを削除する（Undo は 1 スナップショット）。
        /// confirm=false はショートカット用（ダイアログを出さず Undo で戻す前提）。
        /// </summary>
        private void DeleteFrameKeys(float kTime, bool confirm = true)
        {
            if (!_mode.ClipModel.HasAnyKeyframeAt(kTime)) return;
            if (confirm && !EditorUtility.DisplayDialog(
                DenEmoLoc.T("dlg.timeline.deleteFrame.title"),
                DenEmoLoc.Tf("dlg.timeline.deleteFrame.msg", kTime.ToString("F2")),
                DenEmoLoc.T("dlg.yes"), DenEmoLoc.T("dlg.no"))) return;
            _mode.Editor.DeleteKeysAtTime(kTime);
            _mode.Preview.SampleAt(_mode.ClipModel.CurrentTime);
            RefreshStructure();
            _window.Repaint();
        }

        private void DeleteSelectedKeys()
        {
            if (_selectedKeys.IsEmpty) return;
            _mode.Editor.DeleteKeySelection(_selectedKeys);
            ClearSelection();
            _mode.Preview.SampleAt(_mode.ClipModel.CurrentTime);
            RefreshStructure();
            _window.Repaint();
        }

        // ─── Clipboard / context menus ────────────────────────────────────────

        private void CopyFrame(float time)
        {
            var m = _mode.ClipModel;
            _clipboard.Clear();
            _clipboardMultiFrame = false;
            foreach (var track in m.Tracks)
            {
                int idx = AnimationClipModel.FindKeyIndex(track.Curve, time, m.FrameTolerance);
                if (idx < 0) continue;
                _clipboard.Add(new KeyClip
                {
                    Shape         = track.ShapeName,
                    // Evaluate だと、キー時刻の僅かな誤差で Step キーの直前の値を拾うことがある
                    Value         = track.Curve[idx].value,
                    Interp        = m.GetKeyInterpolation(track.ShapeName, time),
                    RelativeFrame = 0,
                });
            }
        }

        private void CopySelection()
        {
            if (_selectedKeys.IsEmpty) return;
            var m = _mode.ClipModel;
            _clipboard.Clear();

            int minFrame = int.MaxValue;
            int maxFrame = int.MinValue;
            foreach (var kv in _selectedKeys.ByShape)
            {
                foreach (int f in kv.Value)
                {
                    if (f < minFrame) minFrame = f;
                    if (f > maxFrame) maxFrame = f;
                }
            }
            if (minFrame == int.MaxValue) return;

            _clipboardMultiFrame = maxFrame > minFrame;
            foreach (var kv in _selectedKeys.ByShape)
            {
                if (!m.TryGetTrack(kv.Key, out var track)) continue;
                // KeyTimes のインデックスはカーブのキーインデックスと一致する
                var times     = track.KeyTimes;
                int lastFrame = int.MinValue;
                for (int i = 0; i < times.Length; i++)
                {
                    int f = m.TimeToFrame(times[i]);
                    if (f == lastFrame || !kv.Value.Contains(f)) continue;
                    lastFrame = f;
                    _clipboard.Add(new KeyClip
                    {
                        Shape         = kv.Key,
                        Value         = track.Curve[i].value,
                        Interp        = m.GetKeyInterpolation(kv.Key, times[i]),
                        RelativeFrame = f - minFrame,
                    });
                }
            }
        }

        private void PasteAtCurrent()
        {
            if (_clipboard.Count == 0) return;
            var m = _mode.ClipModel;
            int baseFrame   = m.TimeToFrame(m.SnapToFrame(m.CurrentTime));
            int totalFrames = m.TotalFrames;

            var batch   = new List<(string shapeName, float time, float value, InterpolationType interp)>(_clipboard.Count);
            var pasted  = _clipboardMultiFrame ? new List<(string shape, int frame)>(_clipboard.Count) : null;
            int skipped = 0;

            for (int i = 0; i < _clipboard.Count; i++)
            {
                var e = _clipboard[i];
                int targetFrame = baseFrame + e.RelativeFrame;
                if (targetFrame < 0 || targetFrame > totalFrames)
                {
                    skipped++;
                    continue;
                }
                batch.Add((e.Shape, m.FrameToTime(targetFrame), e.Value, e.Interp));
                pasted?.Add((e.Shape, targetFrame));
            }

            if (batch.Count > 0)
                _mode.Editor.RecordKeysAtTimes(batch, "Paste Keyframes");

            if (skipped > 0)
                _mode.StatusSink?.Invoke(DenEmoLoc.Tf("status.timeline.pasteSkipped", skipped), 2);

            if (_clipboardMultiFrame && pasted != null && pasted.Count > 0)
            {
                ClearSelection();
                for (int i = 0; i < pasted.Count; i++)
                    _selectedKeys.Add(pasted[i].shape, pasted[i].frame);
                UpdateSelectionBadge();
            }

            _mode.Preview.SampleAt(m.CurrentTime);
            RefreshStructure();
            _window.Repaint();
        }

        private InterpolationType? GetUniformSelectionInterp()
        {
            var m = _mode.ClipModel;
            InterpolationType? first = null;
            foreach (var kv in _selectedKeys.ByShape)
            {
                foreach (int f in kv.Value)
                {
                    var interp = m.GetKeyInterpolation(kv.Key, m.FrameToTime(f));
                    if (!first.HasValue) first = interp;
                    else if (first.Value != interp) return null;
                }
            }
            return first;
        }

        private void ShowKeyContextMenu(string shapeName, float kTime)
        {
            var m = _mode.ClipModel;
            int frame = m.TimeToFrame(kTime);
            bool useSelection = _selectedKeys.Contains(shapeName, frame) && _selectedKeys.TotalCount > 0;

            var menu = new GenericMenu();
            AddCurrentFrameItems(menu);
            menu.AddSeparator("");

            if (useSelection)
            {
                menu.AddItem(new GUIContent(DenEmoLoc.Tf("ui.timeline.menu.deleteSelectedN", _selectedKeys.TotalCount)),
                    false, DeleteSelectedKeys);
                menu.AddSeparator("");
                menu.AddItem(new GUIContent(DenEmoLoc.Tf("ui.timeline.menu.copySelectedN", _selectedKeys.TotalCount)),
                    false, CopySelection);
                AddPasteItem(menu);
                menu.AddSeparator("");
                var uniform = GetUniformSelectionInterp();
                void AddSelInterp(string label, InterpolationType interp)
                {
                    bool cur = uniform.HasValue && uniform.Value == interp;
                    menu.AddItem(new GUIContent(label), cur, () =>
                    {
                        _mode.Editor.SetKeysInterpolation(_selectedKeys, interp);
                        _mode.Preview.SampleAt(m.CurrentTime);
                        RefreshStructure();
                        _window.Repaint();
                    });
                }
                AddSelInterp("Step", InterpolationType.Step);
                AddSelInterp("Linear", InterpolationType.Linear);
                AddSelInterp("Ease", InterpolationType.Ease);
            }
            else
            {
                menu.AddItem(new GUIContent(DenEmoLoc.T("ui.timeline.menu.delete")), false, () =>
                {
                    _mode.Editor.DeleteKey(shapeName, kTime);
                    _mode.Preview.SampleAt(m.CurrentTime);
                    RefreshStructure();
                    _window.Repaint();
                });
                menu.AddSeparator("");
                menu.AddItem(new GUIContent(DenEmoLoc.T("ui.timeline.menu.copyFrame")), false, () => CopyFrame(kTime));
                AddPasteItem(menu);
                menu.AddSeparator("");
                void AddInterp(string label, InterpolationType interp)
                {
                    bool cur = m.GetKeyInterpolation(shapeName, kTime) == interp;
                    menu.AddItem(new GUIContent(label), cur, () =>
                    {
                        _mode.Editor.SetKeyInterpolation(shapeName, kTime, interp);
                        _mode.Preview.SampleAt(m.CurrentTime);
                        RefreshStructure();
                        _window.Repaint();
                    });
                }
                AddInterp("Step", InterpolationType.Step);
                AddInterp("Linear", InterpolationType.Linear);
                AddInterp("Ease", InterpolationType.Ease);
            }
            menu.ShowAsContext();
        }

        /// <summary>ダイヤ以外（ルーラー / スクラバー / ハンドル行 / トラックの余白）の右クリックメニュー。</summary>
        private void ShowTimelineContextMenu()
        {
            if (_mode.ClipModel.Clip == null) return;
            var menu = new GenericMenu();
            AddCurrentFrameItems(menu);
            if (!_selectedKeys.IsEmpty)
            {
                menu.AddSeparator("");
                menu.AddItem(new GUIContent(DenEmoLoc.Tf("ui.timeline.menu.deleteSelectedN", _selectedKeys.TotalCount)),
                    false, DeleteSelectedKeys);
                menu.AddItem(new GUIContent(DenEmoLoc.Tf("ui.timeline.menu.copySelectedN", _selectedKeys.TotalCount)),
                    false, CopySelection);
            }
            menu.AddSeparator("");
            AddPasteItem(menu);
            menu.ShowAsContext();
        }

        /// <summary>現在フレームへのキー一括追加・未登録初期値追加・一括削除。すべての右クリックメニューの先頭に置く。</summary>
        private void AddCurrentFrameItems(GenericMenu menu)
        {
            var m = _mode.ClipModel;
            menu.AddItem(new GUIContent(DenEmoLoc.Tf("ui.timeline.menu.insertAllN", CountInsertTargets())),
                false, InsertKeysAtCurrentFrame);

            int unkeyedCount = CountUnkeyedInsertTargets();
            var unkeyedLabel = new GUIContent(DenEmoLoc.Tf("ui.timeline.menu.insertDefaultUnkeyedN", Mathf.Max(0, unkeyedCount)));
            if (unkeyedCount > 0)
                menu.AddItem(unkeyedLabel, false, InsertDefaultKeysForUnkeyed);
            else
                menu.AddDisabledItem(unkeyedLabel);

            var deleteLabel = new GUIContent(DenEmoLoc.T("ui.timeline.menu.deleteFrame"));
            if (m.HasAnyKeyframeAt(m.CurrentTime))
                menu.AddItem(deleteLabel, false, () => DeleteFrameKeys(m.SnapToFrame(m.CurrentTime)));
            else
                menu.AddDisabledItem(deleteLabel);
        }

        private void AddPasteItem(GenericMenu menu)
        {
            var paste = new GUIContent(DenEmoLoc.T("ui.timeline.menu.paste"));
            if (_clipboard.Count > 0) menu.AddItem(paste, false, PasteAtCurrent);
            else                      menu.AddDisabledItem(paste);
        }

        /// <summary>レーンの右クリックで共通メニューを開く。</summary>
        private void RegisterContextMenu(VisualElement lane)
        {
            lane.RegisterCallback<PointerDownEvent>(evt =>
            {
                if (evt.button != 1) return;
                ShowTimelineContextMenu();
                evt.StopPropagation();
            });
        }

        // ─── Keyboard shortcuts ───────────────────────────────────────────────
        // Space: 再生/停止  ← / →: 1 フレーム移動  , / .: 前後のキーへ
        // Delete / Backspace: 現在フレームの全キー削除（確認なし・Undo 可）
        // Ctrl+C / Ctrl+V: 現在フレームのコピー / ペースト

        /// <summary>
        /// パネルのルートに TrickleDown で登録し、フォーカス中の子コントロールより先にキーを受け取る。
        /// フォーカスが無いときのキーもパネルルートへ届くため、ウィンドウ全体で効く。
        /// </summary>
        private void HookShortcuts(IPanel panel)
        {
            UnhookShortcuts();
            _shortcutHost = panel?.visualTree;
            _shortcutHost?.RegisterCallback<KeyDownEvent>(OnShortcutKeyDown, TrickleDown.TrickleDown);
        }

        private void UnhookShortcuts()
        {
            if (_shortcutHost == null) return;
            _shortcutHost.UnregisterCallback<KeyDownEvent>(OnShortcutKeyDown, TrickleDown.TrickleDown);
            _shortcutHost = null;
        }

        private void OnShortcutKeyDown(KeyDownEvent evt)
        {
            // 非表示のタブ／クリップ未設定のときは何もしない（_active はホスト側が更新する）
            if (!_active || _root == null || _mode?.ClipModel?.Clip == null) return;
            if (evt.altKey || evt.shiftKey) return;
            if (IsTextInputFocused()) return;
            // ドラッグ中の削除・ペースト・シークは、移動の Undo 確定と競合するため受け付けない
            if (_draggingKey || _marqueePending || _marqueeActive) return;

            var m = _mode.ClipModel;
            bool ctrl = evt.ctrlKey || evt.commandKey;
            bool handled = true;

            switch (evt.keyCode)
            {
                case KeyCode.Space  when !ctrl: TogglePlay();  break;
                case KeyCode.Comma  when !ctrl: GoToPrevKey(); break;
                case KeyCode.Period when !ctrl: GoToNextKey(); break;

                // 矢印はフォーカス中のスライダーの値調整を優先する（該当時は default へ落ちて素通し）
                case KeyCode.LeftArrow  when !ctrl && !IsSliderFocused(): StepFrame(-1); break;
                case KeyCode.RightArrow when !ctrl && !IsSliderFocused(): StepFrame(+1); break;

                case KeyCode.Delete    when !ctrl:
                case KeyCode.Backspace when !ctrl:
                    // 選択があれば選択キーを削除、無ければ従来どおり現在フレームの全キーを削除（Undo 可）
                    if (!_selectedKeys.IsEmpty)
                    {
                        DeleteSelectedKeys();
                    }
                    else
                    {
                        handled = m.HasAnyKeyframeAt(m.CurrentTime);
                        if (handled) DeleteFrameKeys(m.SnapToFrame(m.CurrentTime), confirm: false);
                    }
                    break;

                case KeyCode.C when ctrl:
                    if (!_selectedKeys.IsEmpty) CopySelection();
                    else                        CopyFrame(m.SnapToFrame(m.CurrentTime));
                    break;

                case KeyCode.V when ctrl:
                    handled = _clipboard.Count > 0;
                    if (handled) PasteAtCurrent();
                    break;

                case KeyCode.A when ctrl:
                    SelectAllKeys();
                    break;

                case KeyCode.Escape when !ctrl:
                    handled = !_selectedKeys.IsEmpty;
                    if (handled)
                    {
                        ClearSelection();
                        MarkTimeDirty();
                    }
                    break;

                default: handled = false; break;
            }

            if (!handled) return;
            evt.StopPropagation();
            evt.PreventDefault();
            _window.Repaint();
        }

        /// <summary>テキスト入力（検索欄・フレーム番号・FPS / 長さ / 速度）にフォーカスがあるか。</summary>
        private bool IsTextInputFocused()
        {
            for (var e = FocusedElement(); e != null; e = e.parent)
                if (e is TextField || e is IntegerField || e is FloatField ||
                    e is DoubleField || e is LongField) return true;
            return false;
        }

        /// <summary>シェイプキーのスライダーにフォーカスがあるか（矢印キーは値調整に譲る）。</summary>
        private bool IsSliderFocused()
        {
            for (var e = FocusedElement(); e != null; e = e.parent)
                if (e is Slider || e is SliderInt || e is MinMaxSlider) return true;
            return false;
        }

        private VisualElement FocusedElement()
            => _root.panel?.focusController?.focusedElement as VisualElement;

        // ─── Theme color resolution ───────────────────────────────────────────

        private void OnCustomStyleResolved(CustomStyleResolvedEvent evt)
        {
            var cs = evt.customStyle;
            if (cs.TryGetValue(OutlineProp, out var o)) _cOutline = o;
            if (cs.TryGetValue(TextPrimaryProp, out var tp)) _cTextPrim = tp;
            if (cs.TryGetValue(TextSecondaryProp, out var ts)) _cTextSecond = ts;
            if (cs.TryGetValue(Surface2Prop, out var s2)) _cSurface2 = s2;
            if (cs.TryGetValue(WarningProp, out var wn)) _cWarning = wn;
            if (cs.TryGetValue(SelectionBorderProp, out var sb)) _cSelectionBorder = sb;
            MarkAllDirty();
        }

        // ─── small builders ───────────────────────────────────────────────────

        private static Label Caption()
        {
            var l = new Label();
            l.AddToClassList("dennoko-text-tertiary");
            l.AddToClassList("dennoko-tl-caption");
            return l;
        }

        private static VisualElement Spacer(float w)
        {
            var s = new VisualElement();
            s.style.width = w;
            s.style.flexShrink = 0;
            return s;
        }
    }
}
