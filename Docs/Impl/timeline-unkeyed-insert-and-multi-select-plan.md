# タイムライン拡張 実装計画：未登録シェイプへの初期値キー一括追加 ＆ キーフレーム複数選択・同時移動

作成日: 2026-12-29（同日レビュー反映）  
対象バージョン: DenEmo v3.7.0（予定）  
背景: Write Defaults OFF（以下 WD OFF）環境での表情アニメーション制作（全 BlendShape への初期値キー配置）および、まばたき等の複数フレームにまたがるタイミング調整の作業効率を大幅に向上させる。

---

## 1. 全体方針と設計上の前提

- **1,000〜2,000 BlendShape / トラック規模（v3.6.0 の仮想化前提）を壊さないこと**
  - 仮想化プール外の画面外トラックも含めて一貫した選択状態・編集結果を保つ。
  - 一括編集は必ず `SetEditorCurvesBatch` で 1 回のコミットにまとめ、1 操作（ドラッグは 1 ジェスチャ）を 1 回の `Undo` で戻せるようにする。
- **デザインシステム準拠（UI Toolkit / USS 変数のみ）**
  - 選択色・矩形選択枠は `--dennoko-selection-border` / `--dennoko-selection-bg` を `CustomStyleProperty<Color>` および USS クラス経由で参照する。USS セレクタには必ず `.dennoko-root` を前置する。
- **既存操作との互換性維持**
  - 単クリックでのシーク（4px ドラッグ閾値）、単一キーの移動、`↔` ハンドルによる 1 フレーム移動、1 フレームの `Ctrl+C` / `Ctrl+V` / `Delete` の挙動を変えない。
  - 新しい挙動は、`Ctrl` / `Shift` / マーキー / `Ctrl+A` で**明示的に選択したとき**だけ働く。

---

## 2. 機能 A：未登録シェイプへの初期値キー一括追加

### 2-1. ユーザー課題と要件
- WD OFF アバターでは、表情アニメーションに「動かさない BlendShape もすべて通常時の値で含める」必要がある。他の表情で動いた値を通常時へ戻すためである。
- 既存の「現在フレームにキーを一括追加」は、既存キーを補間タイプごと上書きし、途中フレームにだけキーがあるシェイプにもキーを足してしまう。
- **要件**: トラックが既にあるシェイプには一切触れず、**クリップに未登録のシェイプだけ**に、0F・通常時の値のキーを追加する。

### 2-2. 決定事項
- **時刻は 0F 固定**。再生ヘッドの位置には依存しない。途中フレームにキーが散らばるのを防ぐ。
- **値は一律 0 ではなく「通常時の値」を基本とする**。体型調整などで常時 0 以外のシェイプに 0 を書くと、その表情の再生中だけ形が崩れるため。
- 通常時の値に 0 以外があるときだけ確認ダイアログを出し、「すべて 0」も選べるようにする。

### 2-3. 通常時の値の取得元
`DenEmoWindow.CaptureAnimEntryWeights()` が控える `_animEntryWeights`（Animation モード突入時の SMR ウェイト）を使う。

| 候補 | 判断 |
|---|---|
| Animation モード突入時の値 | **採用**。プレビュー中の値や未記録の調整が混ざらない |
| 現在の SMR 値 / スライダー値 | 不採用。プレビュー中の表情や未記録の調整が混ざる |
| 手動スナップショット | 不採用。作成が任意で、通常時の値とは限らない |
| Prefab の元の値 | 不採用。シーン側の体型調整が反映されない |

- メインメッシュの変更時は `SetMainTargetFromUI()` が控えを取り直すため、追加の対応は不要。
- **起動時の自動選択経路**: `OnEnable()` 時点では `_targetMainField == null` のため、`TryAutoSelectBodyMesh()` は `SetMainTargetFromUI()` ではなく `else` ブロックを通る。ここでも Animation モード時は `CaptureAnimEntryWeights()` を呼ぶ。
- **Play Mode 遷移時**: `OnEnable()` での `CaptureAnimEntryWeights()` には `!EditorApplication.isPlayingOrWillChangePlaymode` ガードを付け、`OnPlayModeStateChanged(EnteredEditMode)` で `StartPreview()` の直前に控えを取り直す。
- **既知の弱点**: Pose モードで作りかけの表情を残したまま Animation モードに入ると、その値を通常時の値とみなす。確認ダイアログに名前と値を出して気づけるようにする。
- **参照口**: `AnimationModeUI` に `Func<ShapeKeyItem, float?> BaseWeightProvider` を追加し、`DenEmoWindow` が配線する。`TimelineUITKView` は `_mode` 経由で参照するため、埋め込み表示と別ウィンドウで同じ値になる。
- 控えが無い場合や Play Mode 中は `null` を返し、メニュー項目を無効にする。0 で代用しない。

### 2-4. メニューと対象判定
- **メニュー項目**（`AddCurrentFrameItems()` の「現在フレームにキーを一括追加」の直下）:
  - JA: `表示中の未登録シェイプに初期値キーを追加 (0F・{0} 個)`
  - EN: `Add Default Keys for Visible Unkeyed Shapes (Frame 0, {0})`
  - 対象 0 件、または控えが無いときは `AddDisabledItem` で無効表示。
- **対象判定（`IsUnkeyedInsertTarget`）**: 次をすべて満たすもの
  1. `item.IsVisible`
  2. `!item.IsVrcShape && !item.IsLipSyncShape`（既存の `IsInsertTarget` と同じ）。`IsVrcExcluded(true)` はまばたきキャンセル用に Blink シェイプを除外しないため使わない。使うと自動まばたきを意図せず止める恐れがある。
  3. `(item.OwnerSmr ?? _model.TargetSkinnedMesh) == _model.TargetSkinnedMesh`（別 SMR の混入防止。Unity オブジェクトなので実装では `!= null` で比較する）
  4. `!_mode.ClipModel.TryGetTrack(item.Name, out _)`
- **「キー有りのみ」フィルターとの関係**: このフィルターは `IsVisible` に反映されない。有効中は一覧に未登録シェイプが出ないため、対象を 0 件として扱う。

### 2-5. 実行フロー（`InsertDefaultKeysForUnkeyed()`）
1. 対象と通常時の値を集める。
2. すべて 0（`Mathf.Approximately`）なら確認なしで続行する。
3. 0 以外があれば `EditorUtility.DisplayDialogComplex` を出す。名前と値は先頭 10 個まで表示し、残りは「他 N 個」とする。

   > 0 以外の値が設定されているシェイプが 3 個あります。
   > `Breast_Big` (80)、`Hip_Wide` (40)、`Smile` (100)
   >
   > 体型調整などの値なら「現在の設定値」を選んでください。作りかけの表情が残っている場合は「すべて 0」を選んでください。
   >
   > [現在の設定値で追加] [キャンセル] [すべて 0 で追加]

   両者が混在する場合は、キャンセルして Pose モードで表情を戻してからやり直す。シェイプごとの選択 UI は今回は作らない。
4. `_mode.NotifyBeforeSeek()` を呼ぶ。保留中のキー記録を確定し、未記録のスライダー調整が破棄されることをステータスに出す。この処理でトラックが増える場合があるため、**書き込み直前に条件 4 を再判定し、0 件になった場合は `RecordKeys` を呼ばずに終了する**。
5. `RecordKeys(entries, 0f, _mode.CurrentInterp, undoLabel: "Add Default Keys (Unkeyed)")` で一括記録する。
6. `Preview.SampleAt(現在時刻)` → `RefreshStructure()`。再生ヘッドは動かさない。

### 2-6. 任意対応：「キー無しのみ」チップ
- 「◆ キー有りのみ」の隣に「◇ キー無しのみ」（`chip-unkeyed`）を追加し、両者を排他にする。
- 機能 A の必須範囲には含めない。採用時は `TrackFilterEnabled` を `TrackFilterMode`（None / KeyedOnly / UnkeyedOnly）へ拡張し、一覧の件数表示・行プラン・グループ・フィルター解除の各分岐も対応させる。

### 2-7. 変更対象ファイル（機能 A）
| ファイル | 変更内容 |
|---|---|
| `Editor/Core/AnimationClipEditor.cs` | `RecordKeys` に任意引数 `undoLabel` を追加（既定値 `"Insert Keyframe (All)"`） |
| `Editor/UI/AnimationModeUI.cs` | `BaseWeightProvider` を追加 |
| `Editor/DenEmoWindow.cs` / `Editor/DenEmoWindow.Preferences.cs` | `_animEntryWeights` から通常時の値を引く関数の追加と配線、自動選択経路・Play Mode 遷移時の取得漏れ対策 |
| `Editor/UI/TimelineUITKView.cs` | 対象判定・件数・実行処理・メニュー項目の追加 |
| `Editor/Utils/DenEmoLocalization.cs` | メニュー・ダイアログ文言（JA / EN） |
| （任意）`ShapeKeyList.uxml` / `DenEmoWindow.Sections.cs` / `ShapeKeyListUI*.cs` / `DennokoUIFont.cs` | 「キー無しのみ」チップ。新出文字は `WarmupJapanese` に追加 |

---

## 3. 機能 B：キーフレームの複数選択・同時移動

### 3-1. ユーザー課題と要件
- まばたき（例：`0 → 100 → 0` の 3〜4 フレーム構成）のタイミングをずらすだけでも、1 フレームずつ順番に移動する必要がある。
- 複数フレーム・複数トラックのキーをまとめて選択し、**相対間隔を保ったまま一括で左右移動**（および一括削除・コピー＆ペースト・補間変更）できるようにする。

### 3-2. データモデル
- 選択状態は `(ShapeName, Frame)` で識別し、**`Dictionary<string, HashSet<int>>`（シェイプ名 → フレーム集合）** で保持する。描画時の判定がトラックごとに 1 回の辞書引きで済み、移動時のグルーピングも不要になる。
- 追加・削除・件数・列挙・フレーム単位の件数を `TimelineKeySelection` クラスにまとめる。
- `TimelineUITKView` は次も保持する。
  - `_selectionAnchor`：直前に通常クリックしたキー。`Shift` / `Ctrl` クリックの起点。
  - `_actionAnchorFrame`：`↔` ハンドルの `Shift` クリックの起点。

#### 選択状態の同期
| 契機 | 処理 |
|---|---|
| `Undo` / `Redo`、FPS 変更、クリップ・対象メッシュの切替 | **全解除**（`_selectionAnchor` / `_actionAnchorFrame` もリセット）。同じフレーム番号の別キーを誤選択しないため |
| それ以外の `Revision` または `CurveVersion` の変化 | 存在しないキーだけを選択から除去 |

- キー移動は `CurveVersion` しか増やさないため、`Revision` だけの監視では不足する。
- Undo の検知には、ビューの Attach / Detach に合わせて `Undo.undoRedoPerformed` を購読・解除する。

### 3-3. 選択インタラクション

| 操作 | 対象 | 挙動 |
|---|---|---|
| 左クリック | 未選択の `◆` | 選択を解除し、起点だけを記録してシークする。**1 件選択にはしない**（`Ctrl+C` / `Delete` は従来どおりフレーム全体に効く） |
| 左ドラッグ | 未選択の `◆` | 従来どおりその 1 キーを移動 |
| 左ドラッグ | 選択済みの `◆` | 選択全体を移動。ドラッグせずに離した場合は選択を解除し、そのキーを起点にする |
| `Ctrl/Cmd` + クリック | `◆` | 選択をトグル。選択が空で起点がある場合は、起点のキーも選択に含める。シークはしない |
| `Shift` + クリック | `◆` | 起点からクリック位置までの矩形範囲（トラック × フレーム）を選択。起点が無ければその 1 件を選択 |
| ドラッグ（マーキー） | レーンの余白 | 範囲内を選択。`Ctrl/Cmd` または `Shift` 併用で既存の選択に追加 |
| 通常クリック / ドラッグ | 未選択の `↔` | 従来どおり、その 1 フレームの全トラックを移動 |
| `Ctrl` / `Shift` + クリック | `↔` | フレームの全キーをトグル / 起点からの範囲のフレームを選択 |
| ドラッグ | 選択済みの `↔` | 選択全体を移動 |
| クリック | レーンの余白、ルーラー、スクラバー | 選択を解除（ルーラー等は従来どおりシークも行う） |
| `Esc` | 選択があるとき | 選択を解除（選択が無ければイベントを消費しない） |
| `Ctrl + A` | テキスト未フォーカス時 | クリップ内の全キーを選択 |

- `↔` を選択済みとみなすのは、**そのフレームの全キーが選択されているときだけ**とする。一部だけの場合は未選択扱いで、ドラッグするとフレーム全体が動く。
- 空き領域クリック・`Esc`・Undo・クリップ切替で全解除する際は、`_selectionAnchor` と `_actionAnchorFrame` も確実にリセットし、前の操作の起点が後から `Ctrl+クリック` に巻き込まれないようにする。
- 矢印キーや再生ボタンでの移動では選択を保持する。選択数は `TimelineUITKView` のヘッダー行（タイトルの横）などに小さなラベル／バッジ（例: `3 キー選択中`）で常時表示し、別ウィンドウ作業中でも画面外の選択に気づけるようにする（ペースト時のスキップ件数など一過性の通知は `StatusSink` を使用する）。
- `OnShortcutKeyDown` の修飾キー判定は維持し、`Ctrl+A` と `Esc` を追加する。

#### マーキー選択の実装
- **入力**: `_trackVirtualContainer` に `PointerDown` を登録し、同要素でポインタをキャプチャする。レーンはキー以外の左押下を伝播させるため、行の再利用中もドラッグが途切れない。左パネル（ラベル・ボタン）上では開始しない。
- **表示**: 枠は `_trackVirtualContainer` の子要素 `.dennoko-tl-marquee` とし、`PickingMode.Ignore` を設定する。ドラッグ中にカーソルが左パネル（`localX < _labelWidth`）へ入った場合は、枠の左端を `_labelWidth` でクランプしてトラック名やボタンに被せない。
- **座標**: `_trackVirtualContainer` のローカル座標を使う。
  - `trackIndex = floor(localY / TRACK_ROW_HEIGHT)`。`localY` はスクロール込みなので、`scrollOffset.y` を足さない。
  - `time = XToTime(localX - _labelWidth, laneW)`。左パネルの幅を必ず引く。`laneW` は実際のレーン幅を使う。
- **自動スクロール**: 埋め込み表示は最大 160px（約 6 行）のため、ビューポートの上下端で自動スクロールする。ポインタが止まっていても `schedule` で継続する。始点は仮想座標で保持する。
- **判定**: `[minTrack..maxTrack]` のみを走査し、各トラックは `Array.BinarySearch` で時刻範囲を絞る。
- **下部余白（別ウィンドウの filler）**: 現行のシーク操作を維持し、マーキーは開始しない。
- 4px 未満の移動はクリックとして扱う。

### 3-4. 複数キー同時移動

```csharp
// 戻り値: 実際に移動したフレーム数
public int MoveKeySelection(TimelineKeySelection selection, int deltaFrames, out int blockingFrame)
```

#### 衝突ルール
1. トラックごとに、移動対象フレーム `M` と非選択の静止キー `S` に分ける。
2. 全トラックで最も厳しい制約を `allowedDelta` とする。
   - クリップ範囲: `0 <= f + d <= TotalFrames`
   - 右移動: `s > f` の最小の `s` に対して `d <= (s - 1) - f`
   - 左移動: `s < f` の最大の `s` に対して `d >= (s + 1) - f`
   - `M` 同士は一緒に動くため、互いにブロックしない。
3. **`allowedDelta` は必ず 0 と `deltaFrames` の間に収める**。クリップ短縮時に「キーを残す」を選ぶと `TotalFrames` より後ろにキーが残り、`Ctrl+A` で含めて右へ動かすと上限が負になって逆方向へ動くため。
4. 要求どおり動けなかった場合は、一部だけ動いた場合も含めて `blockingFrame` を返し、ハイライトする。

#### 移動の実行
- 同一フレーム内のサブフレーム重複キーを先に除去する。除去でキーのインデックスがずれる点に注意する。
- 右移動は後ろから、左移動は前から `MoveKey` する。
- 全トラックを `SetEditorCurvesBatch` で 1 回コミットし、`SetDirty` → `UpdateTrackCurvesBatch`（失敗時は `MarkDirty`）の順に反映する。
- 呼び出し側は、戻り値の分だけ選択と起点のフレームをずらす。

#### Undo（ジェスチャ単位）
- 「初回移動だけ `Undo.RecordObject`」は使わない。`CommitGestureUndo` のコメントにあるとおり、複数フレームにまたがる変更が記録から漏れるため。
- ドラッグ開始時（閾値を超えた時点）に、対象トラックの元カーブを `GetCurveCopy` で退避する。移動中は Undo を記録しない。
- 終了時に、実際に動いていれば `CommitGestureUndo(originals, "Move Keyframes")` で 1 操作として確定する。
- `PointerUp` だけでなく、`PointerCancel`・`PointerCaptureOut`・ボタン解放の検知・ビューの Detach でも確定する。二重確定を防ぐため、終了処理は 1 か所にまとめる。ドラッグ中に Undo が実行された場合は、退避したカーブを破棄する。
- `CommitGestureUndo` は 1 カーブずつ `SetEditorCurve` を呼んでいるため、**`SetEditorCurvesBatch` を使うよう変更する**。
- 既存の `MoveKeys`（単一キー・`↔`）も同じ問題を抱える可能性があるため、同じ終了処理に統一する。

#### 接線（要実機確認）
- 現行の `MoveKeys` は移動後に接線を再計算していない。Linear / Ease のキーを動かした際、移動したキーと隣の静止キーのカーブが崩れないかを Phase 2 で確認する。
- 崩れる場合は、移動したキーと両隣について、現在の `TangentMode` を設定し直す。`Free` の接線と `Broken` 状態は変えない。

### 3-5. 選択に対する派生操作
**選択があるときは選択、無いときは従来どおり現在フレーム**を対象にする。

1. **一括削除（`DeleteKeySelection`）**: `Delete` / `Backspace` と右クリックメニュー。全キーが消えるトラックは `null` カーブを渡して削除し、`Commit()`（`MarkDirty`）でキャッシュを再構築する。
2. **一括補間変更（`SetKeysInterpolation`）**: 選択済みの `◆` を右クリックしたときに全選択キーへ適用する。メニューのチェックは、全選択キーが同じ補間ならその項目にチェック、混在している場合はチェックなしにする。未選択の `◆` では従来どおりその 1 キーのみ。
3. **複数フレームのコピー＆ペースト**
   - `KeyClip` に `RelativeFrame`（コピー範囲の最小フレームからの差分）を追加する。
   - `Ctrl+V` は現在フレーム + `RelativeFrame` へ `RecordKeysAtTimes()` で一括記録する。補間タイプはキーごとに指定できるようにする。
   - クリップ長を超えるキーは**スキップ**し、件数をステータスに出す。クランプすると複数のキーが末尾で重なるため。
   - ペースト後は、複数フレームのコピーだった場合に限り、貼り付けたキーを選択状態にする。

### 3-6. 描画とフィードバック
- 通常 `_cTextSecond`（5f）/ 現在時刻 `_cTextPrim`（6f）/ **選択中 `_cSelectionBorder`（6.5f）**。選択中かつ現在時刻のキーは、内側に `_cTextPrim` の小さいダイヤを重ねる。
- 選択済みの `↔` に `.dennoko-tl-action-handle--selected` を付ける。フレームごとの総キー数はカーブの変更時だけ再計算してキャッシュし、サブフレーム重複キー（同一トラック・同一フレーム）は `lastFrame` で重複除去してからカウントする。
- 複数キーの移動中は、掴んだキーの現在フレームに再生ヘッドを追従させる。

### 3-7. 変更対象ファイル（機能 B）
| ファイル | 変更内容 |
|---|---|
| `Editor/Models/TimelineKeySelection.cs`（新規） | 選択集合 |
| `Editor/Core/AnimationClipEditor.cs` | `MoveKeySelection` / `DeleteKeySelection` / `SetKeysInterpolation` / `RecordKeysAtTimes` の追加、`CommitGestureUndo` のバッチ化 |
| `Editor/UI/TimelineUITKView.cs` | `partial` 化、ドラッグ・描画・ショートカット・メニューの接続 |
| `Editor/UI/TimelineUITKView.Selection.cs`（新規） | 選択状態の同期、クリック選択、マーキー、自動スクロール |
| `Editor/UI/DenEmoStyles.uss` | `.dennoko-tl-marquee` / `.dennoko-tl-action-handle--selected` |
| `Editor/Utils/DenEmoLocalization.cs` | 選択操作のメニュー・ステータス文言（JA / EN） |
| `Docs/user_manual_{ja,en}.md` と `.pdf` | 操作説明・ショートカット表・FAQ。`?` ボタンは PDF を開くため、PDF も再生成する |

---

## 4. 実装ステップ

各フェーズの終わりに Unity 上で動作を確認し、コミットする。

### Phase 1：機能 A
1. `RecordKeys` に `undoLabel` を追加する。
2. `BaseWeightProvider` を追加し、`DenEmoWindow` で配線する。
3. メニュー・対象判定・確認ダイアログ・書き込み処理と文言を追加する。
4. （任意）「キー無しのみ」チップを追加する。

### Phase 2：機能 B コアロジック
1. `TimelineKeySelection` を追加する。
2. `CommitGestureUndo` をバッチ化し、既存の `MoveKeys` ドラッグの Undo を統一する。
3. 接線の挙動を実機で確認し、必要なら修正する。
4. `MoveKeySelection` / `DeleteKeySelection` / `SetKeysInterpolation` / `RecordKeysAtTimes` を実装する。

### Phase 3：機能 B タイムライン UI
1. 選択状態の同期・描画・クリック選択を追加する。
2. 選択キーと `↔` の一括ドラッグを接続する。
3. マーキー選択と自動スクロールを実装する。
4. 削除・補間変更・コピー＆ペースト・`Ctrl+A` / `Esc` を接続する。

### Phase 4：ドキュメント更新・総合検証
1. マニュアルの `.md` を更新し、PDF を再生成する。
2. 下記の項目を通常規模と 1,000〜2,000 シェイプ規模で確認する。

---

## 5. 検証チェックリスト

### 機能 A
- [ ] 既存トラックの値・キー・補間タイプが一切変わらないこと
- [ ] 再生ヘッドが途中フレームにあっても 0F に追加され、`Ctrl+Z` 1 回で全取り消しできること
- [ ] 通常時の値がすべて 0 なら、確認なしで 0 が書き込まれること
- [ ] 通常時の値が 0 以外のシェイプで確認が出て、3 つの選択肢がそれぞれ正しく動くこと
- [ ] 表情を残したままモードを切り替えた場合、その値がダイアログに表示されること
- [ ] プレビュー中の値や未記録のスライダー調整が書き込まれないこと
- [ ] 対象メッシュの変更後や起動時の自動選択・Play Mode 復帰後は、正しい通常時の値が使われること
- [ ] 検索・フィルター適用時に件数と対象が一致し、「キー有りのみ」有効時は無効表示になること
- [ ] まばたき（Blink を含む）・LipSync・別 SMR のシェイプが混入しないこと
- [ ] 別ウィンドウのタイムラインでも同じ結果になること
- [ ] 1,000〜2,000 シェイプでもフリーズせず、再生性能を維持できること

### 機能 B
- [ ] 通常クリック後の `Ctrl+C` / `Delete` が、従来どおりフレーム全体に効くこと
- [ ] `Ctrl` / `Shift` クリック、マーキー（スクロール済み・自動スクロール中・ラベル幅変更後・ズーム中）で正しく選択できること
- [ ] まばたき 1 回分を移動しても、内部のフレーム間隔が崩れないこと
- [ ] 静止キーの 1 フレーム手前で全選択キーが揃って停止し、ブロック箇所がハイライトされること
- [ ] 0F と `TotalFrames` を超えず、範囲外に残ったキーを含めても逆方向へ動かないこと
- [ ] Linear / Ease のキーを移動しても、前後のカーブが崩れないこと
- [ ] 長いドラッグでも `Ctrl+Z` 1 回で開始前に戻り、`Ctrl+Y` で最終位置に戻ること（単一キー・`↔` も含む）
- [ ] 削除・補間変更・ペーストも `Ctrl+Z` 1 回で戻り、プレビューが即時一致すること
- [ ] トラックの全キーを削除したとき、トラック行が正しく消えること
- [ ] クリップ末尾をまたぐペーストで、範囲外がスキップされて件数が通知されること
- [ ] Undo・FPS 変更・クリップ切替・一覧側でのキー削除の後に、誤った選択が残らないこと
- [ ] ウィンドウ外でのマウスリリースやフォーカス喪失後も、ドラッグ状態が残らず Undo が確定すること
- [ ] 1,000 トラック以上でもマーキー選択・一括移動が滑らかに動作すること
- [ ] 空き領域クリック／`Esc`／Undo 後に起点が残らず、次の `Ctrl+クリック` で意図しないキーが巻き込まれないこと
- [ ] 別ウィンドウ作業中でもヘッダー等の選択数表示で選択状態を確認できること
- [ ] 複数選択の右クリック補間メニューで、補間が一致しているときだけチェックが付くこと
