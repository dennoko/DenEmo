using System.Collections.Generic;
using UnityEditor;
using UnityEngine;
using DenEmo.Models;

namespace DenEmo.Core
{
    /// <summary>
    /// クリップへのすべてのキーフレーム変更操作を一手に引き受けるクラス。
    /// 各操作は「Undo.RecordObject → カーブ変更 → SetEditorCurve → SetDirty → model.MarkDirty()」
    /// を必ずこの順で行い、UI 側のトラックキャッシュとプレビューを自動的に追従させる。
    /// </summary>
    public class AnimationClipEditor
    {
        private readonly AnimationClipModel _model;

        public AnimationClipEditor(AnimationClipModel model)
        {
            _model = model;
        }

        private AnimationClip Clip => _model.Clip;

        // ─── Clip settings ───────────────────────────────────────────────────

        public void SetFrameRate(float fps)
        {
            if (Clip == null || fps <= 0f) return;
            Undo.RecordObject(Clip, "Change FPS");
            Clip.frameRate = fps;
            _model.FPS = fps;
            Commit();
        }

        // ─── Keyframe write ──────────────────────────────────────────────────

        /// <summary>
        /// 指定時刻にキーを記録（既存キーは上書き）。
        /// recordUndo=false でドラッグジェスチャ中の 2 回目以降の Undo スナップショットを省略できる
        /// （Undo.RecordObject はクリップ全体をシリアライズするため、同一 Undo グループ内では 1 回で十分）。
        /// </summary>
        public void RecordKey(string shapeName, float time, float value, InterpolationType interp, bool recordUndo = true)
        {
            if (Clip == null) return;

            var binding = MakeBinding(shapeName);
            if (recordUndo) Undo.RecordObject(Clip, "Record Keyframe");

            var curve = AnimationUtility.GetEditorCurve(Clip, binding) ?? new AnimationCurve();
            WriteKey(curve, time, value, interp, _model.FrameTolerance);

            AnimationUtility.SetEditorCurve(Clip, binding, curve);
            CommitTrack(shapeName, curve);
        }

        /// <summary>複数シェイプのキーを 1 回の Undo 操作でまとめて記録する。</summary>
        public void RecordKeys(
            IEnumerable<(string shapeName, float value)> entries,
            float time,
            InterpolationType interp,
            string undoLabel = "Insert Keyframe (All)")
        {
            if (Clip == null) return;

            Undo.RecordObject(Clip, undoLabel);
            float tol = _model.FrameTolerance;
            var bindings = new List<EditorCurveBinding>();
            var curves   = new List<AnimationCurve>();

            foreach (var (shapeName, value) in entries)
            {
                var binding = MakeBinding(shapeName);
                var curve = AnimationUtility.GetEditorCurve(Clip, binding) ?? new AnimationCurve();
                WriteKey(curve, time, value, interp, tol);
                bindings.Add(binding);
                curves.Add(curve);
            }

            if (bindings.Count > 0)
            {
                SetEditorCurvesBatch(bindings, curves);
                Commit();
            }
        }

        /// <summary>複数シェイプ・複数時刻のキー（複数フレームペースト等）を 1 回の Undo / バッチで記録する。</summary>
        public void RecordKeysAtTimes(
            IReadOnlyList<(string shapeName, float time, float value, InterpolationType interp)> entries,
            string undoLabel = "Paste Keyframes")
        {
            if (Clip == null || entries == null || entries.Count == 0) return;

            Undo.RecordObject(Clip, undoLabel);
            float tol = _model.FrameTolerance;

            var byShape = new Dictionary<string, (EditorCurveBinding binding, AnimationCurve curve)>(System.StringComparer.Ordinal);
            var bindings = new List<EditorCurveBinding>();
            var curves   = new List<AnimationCurve>();

            for (int i = 0; i < entries.Count; i++)
            {
                var (shapeName, time, value, interp) = entries[i];
                if (!byShape.TryGetValue(shapeName, out var entry))
                {
                    var binding = MakeBinding(shapeName);
                    var curve   = AnimationUtility.GetEditorCurve(Clip, binding) ?? new AnimationCurve();
                    entry = (binding, curve);
                    byShape[shapeName] = entry;
                    bindings.Add(binding);
                    curves.Add(curve);
                }
                WriteKey(entry.curve, time, value, interp, tol);
            }

            if (bindings.Count > 0)
            {
                SetEditorCurvesBatch(bindings, curves);
                Commit();
            }
        }

        /// <summary>
        /// REC スロットルフラッシュ用: 保留中の複数シェイプを 1 回の SetEditorCurves コミットでまとめて記録する。
        /// キャッシュは全無効化（MarkDirty）せず該当トラックのみ増分更新するため、プレビューのサンプル対象マップ
        /// （Revision + Mesh キャッシュ）が毎フラッシュ再構築されない。recordUndo=false でジェスチャ内の
        /// 2 回目以降の Undo スナップショットを省略する。未知シェイプ（新規トラック）が含まれる場合のみ全再構築へフォールバック。
        /// </summary>
        public void RecordKeysThrottled(IReadOnlyList<(string shapeName, float value)> entries, float time, InterpolationType interp, bool recordUndo)
        {
            if (Clip == null || entries.Count == 0) return;

            if (recordUndo) Undo.RecordObject(Clip, "Record Keyframe");
            float tol = _model.FrameTolerance;

            var bindings = new List<EditorCurveBinding>(entries.Count);
            var curves   = new List<AnimationCurve>(entries.Count);
            var updates  = new List<(string, AnimationCurve)>(entries.Count);

            foreach (var (shapeName, value) in entries)
            {
                var binding = MakeBinding(shapeName);
                var curve = AnimationUtility.GetEditorCurve(Clip, binding) ?? new AnimationCurve();
                WriteKey(curve, time, value, interp, tol);
                bindings.Add(binding);
                curves.Add(curve);
                updates.Add((shapeName, curve));
            }

            SetEditorCurvesBatch(bindings, curves);
            EditorUtility.SetDirty(Clip);
            if (!_model.UpdateTrackCurvesBatch(updates))
                _model.MarkDirty();
        }

        // ─── Gesture undo ────────────────────────────────────────────────────

        /// <summary>指定シェイプの現在のカーブのコピーを返す（トラックが無ければ null）。</summary>
        public AnimationCurve GetCurveCopy(string shapeName)
        {
            if (Clip == null) return null;
            return AnimationUtility.GetEditorCurve(Clip, MakeBinding(shapeName)); // GetEditorCurve は常に新しいインスタンスを返す
        }

        /// <summary>
        /// スロットル記録（recordUndo=false）で変更されたカーブ群を 1 つの Undo 操作として確定する。
        /// Undo.RecordObject は呼び出し後〜同一フレーム内の変更しか記録しないため、複数フレームにまたがる
        /// ドラッグや LR 同期の後追いフラッシュは記録から漏れる。そこで「最終カーブを退避 → ジェスチャ開始前の
        /// カーブへ戻す → RecordObject → 最終カーブを再適用」を同一呼び出し内で行い、差分を確実に記録させる。
        /// originals の値が null のシェイプはジェスチャ前にトラックが無かったことを表す。
        /// </summary>
        public void CommitGestureUndo(IReadOnlyDictionary<string, AnimationCurve> originals, string label)
        {
            if (Clip == null || originals.Count == 0) return;

            var bindings    = new List<EditorCurveBinding>(originals.Count);
            var origCurves  = new List<AnimationCurve>(originals.Count);
            var finalCurves = new List<AnimationCurve>(originals.Count);
            foreach (var kv in originals)
            {
                var binding = MakeBinding(kv.Key);
                bindings.Add(binding);
                origCurves.Add(kv.Value);
                finalCurves.Add(AnimationUtility.GetEditorCurve(Clip, binding));
            }

            SetEditorCurvesBatch(bindings, origCurves);

            Undo.RecordObject(Clip, label);

            SetEditorCurvesBatch(bindings, finalCurves);

            Commit();
        }

        // ─── Keyframe delete ─────────────────────────────────────────────────

        /// <summary>指定時刻に最も近いキー（同一フレーム許容誤差内の重複キーを含む）を削除する。</summary>
        public void DeleteKey(string shapeName, float time)
        {
            if (Clip == null) return;

            var binding = MakeBinding(shapeName);
            var curve   = AnimationUtility.GetEditorCurve(Clip, binding);
            if (curve == null) return;

            float tol = _model.FrameTolerance;
            if (AnimationClipModel.FindKeyIndex(curve, time, tol) < 0) return;

            Undo.RecordObject(Clip, "Delete Keyframe");
            AnimationClipModel.RemoveKeysInTolerance(curve, time, tol);
            bool hasKeys = curve.length > 0;
            AnimationUtility.SetEditorCurve(Clip, binding, hasKeys ? curve : null);
            if (hasKeys) CommitTrack(shapeName, curve);
            else         Commit();
        }

        /// <summary>指定時刻にある全トラックのキー（同一フレーム許容誤差内の重複キーを含む）を 1 回の Undo 操作で削除する。</summary>
        public void DeleteKeysAtTime(float time)
        {
            if (Clip == null) return;

            float tol = _model.FrameTolerance;
            Undo.RecordObject(Clip, "Delete Frame Keys");
            var bindings = new List<EditorCurveBinding>();
            var curves   = new List<AnimationCurve>();

            foreach (var track in _model.Tracks)
            {
                if (AnimationClipModel.RemoveKeysInTolerance(track.Curve, time, tol) == 0) continue;
                bindings.Add(track.Binding);
                curves.Add(track.Curve.length > 0 ? track.Curve : null);
            }

            if (bindings.Count > 0)
            {
                SetEditorCurvesBatch(bindings, curves);
                Commit();
            }
        }

        /// <summary>
        /// 指定時刻より後ろにある全キーを削除する（クリップ長短縮時の整理用）。
        /// 削除したキー数を返す。
        /// </summary>
        public int DeleteKeysAfter(float time)
        {
            if (Clip == null) return 0;

            float tol = _model.FrameTolerance;
            Undo.RecordObject(Clip, "Delete Keys Beyond Length");
            var bindings = new List<EditorCurveBinding>();
            var curves   = new List<AnimationCurve>();
            int deleted  = 0;

            foreach (var track in _model.Tracks)
            {
                var keys = track.Curve.keys;
                int removeCount = 0;
                for (int i = keys.Length - 1; i >= 0; i--)
                {
                    if (keys[i].time <= time + tol) break;
                    track.Curve.RemoveKey(i);
                    removeCount++;
                }
                if (removeCount == 0) continue;

                deleted += removeCount;
                bindings.Add(track.Binding);
                curves.Add(track.Curve.length > 0 ? track.Curve : null);
            }

            if (deleted > 0)
            {
                SetEditorCurvesBatch(bindings, curves);
                Commit();
            }
            return deleted;
        }

        /// <summary>選択中のキー集合を 1 回の Undo / バッチで一括削除する。全キーが消えたトラックも削除する。</summary>
        public void DeleteKeySelection(TimelineKeySelection selection)
        {
            if (Clip == null || selection == null || selection.IsEmpty) return;

            float tol = _model.FrameTolerance;
            Undo.RecordObject(Clip, "Delete Keyframes");
            var bindings = new List<EditorCurveBinding>();
            var curves   = new List<AnimationCurve>();

            foreach (var kv in selection.ByShape)
            {
                if (!_model.TryGetTrack(kv.Key, out var track)) continue;
                int removed = 0;
                foreach (int frame in kv.Value)
                    removed += AnimationClipModel.RemoveKeysInTolerance(track.Curve, _model.FrameToTime(frame), tol);

                if (removed == 0) continue;
                bindings.Add(track.Binding);
                curves.Add(track.Curve.length > 0 ? track.Curve : null);
            }

            if (bindings.Count > 0)
            {
                SetEditorCurvesBatch(bindings, curves);
                Commit();
            }
        }

        /// <summary>指定シェイプの全キー（トラックごと）を削除する。</summary>
        public void DeleteTrack(string shapeName)
        {
            if (Clip == null) return;
            if (!_model.TryGetTrack(shapeName, out var track)) return;

            Undo.RecordObject(Clip, "Delete Track");
            AnimationUtility.SetEditorCurve(Clip, track.Binding, null);
            Commit();
        }

        // ─── Keyframe move ───────────────────────────────────────────────────

        /// <summary>
        /// oldFrame にあるキーを newFrame 方向へ移動する。途中に他のキーがある場合は
        /// その手前で停止する（ブロッキング）。shapeName が null なら全トラックを同時移動。
        /// 実際に到達したフレームを返す。
        /// recordUndo はドラッグジェスチャの最初の移動でのみ true を渡せば十分。
        /// </summary>
        public int MoveKeys(int oldFrame, int newFrame, string shapeName = null, bool recordUndo = true)
        {
            if (Clip == null || oldFrame == newFrame) return oldFrame;

            float fps = _model.FPS > 0f ? _model.FPS : 60f;
            newFrame = Mathf.Clamp(newFrame, 0, _model.TotalFrames);
            int dir = newFrame > oldFrame ? 1 : -1;

            // 移動対象（oldFrame にキーを持つトラック）と、各トラックの到達限界を求める。
            // 限界計算はキャッシュ済み KeyTimes（float[]）だけで足りるため、ドラッグ中の毎イベントで
            // curve.keys（配列フルコピー）を触らない。
            var moving = new List<(AnimationTrack track, int keyIndex, bool hasDuplicates)>();
            int reached = newFrame;

            foreach (var track in _model.Tracks)
            {
                if (shapeName != null && track.ShapeName != shapeName) continue;

                int  keyIndex      = -1;
                bool hasDuplicates = false;
                int  limit         = newFrame;
                var  times         = track.KeyTimes;
                for (int i = 0; i < times.Length; i++)
                {
                    int f = Mathf.RoundToInt(times[i] * fps);
                    if (f == oldFrame)
                    {
                        if (keyIndex < 0) keyIndex = i;
                        else              hasDuplicates = true;
                        continue;
                    }
                    // 移動方向にある最初の他キーの 1 フレーム手前まで
                    if (dir > 0 && f > oldFrame && f - 1 < limit) limit = f - 1;
                    if (dir < 0 && f < oldFrame && f + 1 > limit) limit = f + 1;
                }

                if (keyIndex < 0) continue;
                moving.Add((track, keyIndex, hasDuplicates));
                if (dir > 0) reached = Mathf.Min(reached, limit);
                else         reached = Mathf.Max(reached, limit);
            }

            if (moving.Count == 0 || reached == oldFrame) return oldFrame;

            if (recordUndo)
                Undo.RecordObject(Clip, shapeName == null ? "Move All Keyframes" : "Move Keyframe");
            float newTime = reached / fps;

            // 全トラックの変更を集めて 1 回でコミットする（T 回のクリップ内部再構築を回避）。
            var bindings = new List<EditorCurveBinding>(moving.Count);
            var curves   = new List<AnimationCurve>(moving.Count);
            var updates  = new List<(string, AnimationCurve)>(moving.Count);
            foreach (var (track, keyIndex, hasDuplicates) in moving)
            {
                // 同一フレームにサブフレーム重複キー（旧 Pose 保存の 0.0001s 等）があれば取り残さないよう先に除去する
                if (hasDuplicates)
                {
                    for (int i = track.Curve.length - 1; i > keyIndex; i--)
                    {
                        if (Mathf.RoundToInt(track.Curve[i].time * fps) == oldFrame)
                            track.Curve.RemoveKey(i);
                    }
                }
                var k = track.Curve[keyIndex];   // インデクサは配列全体をコピーしない
                k.time = newTime;
                int movedIdx = track.Curve.MoveKey(keyIndex, k);
                RefreshNeighborTangents(track.Curve, movedIdx);
                bindings.Add(track.Binding);
                curves.Add(track.Curve);
                updates.Add((track.ShapeName, track.Curve));
            }

            SetEditorCurvesBatch(bindings, curves);
            EditorUtility.SetDirty(Clip);
            // キャッシュは全再構築せず、移動したトラックのみ更新する（AllKeyTimes は 1 回だけ遅延再構築）。
            if (!_model.UpdateTrackCurvesBatch(updates))
                _model.MarkDirty();

            return reached;
        }

        /// <summary>
        /// 選択中の複数キーを deltaFrames だけ剛体移動する（Undo は呼び出し側がジェスチャ単位で確定する）。
        /// 選択集合内のキー同士は互いにブロックせず、非選択の静止キーと [0, TotalFrames] の境界で停止する。
        /// 実際に移動したフレーム数を返す。要求どおり動けなかった場合は blockingFrame に衝突元のフレームを返す。
        /// </summary>
        public int MoveKeySelection(TimelineKeySelection selection, int deltaFrames, out int blockingFrame)
        {
            blockingFrame = -1;
            if (Clip == null || selection == null || selection.IsEmpty || deltaFrames == 0)
                return 0;

            float fps = _model.FPS > 0f ? _model.FPS : 60f;
            int totalFrames = _model.TotalFrames;
            int dir = deltaFrames > 0 ? 1 : -1;

            int allowedDelta = deltaFrames;
            int candidateBlock = -1;
            var movingTracks = new List<(AnimationTrack track, HashSet<int> movingFrames)>();

            foreach (var kv in selection.ByShape)
            {
                if (kv.Value.Count == 0) continue;
                if (!_model.TryGetTrack(kv.Key, out var track)) continue;

                var movingSet = kv.Value;
                var times = track.KeyTimes;
                bool hasAny = false;

                // このトラック上の移動対象フレーム M と静止フレーム S を走査し、最も厳しい移動上限を求める
                for (int i = 0; i < times.Length; i++)
                {
                    int f = Mathf.RoundToInt(times[i] * fps);
                    if (!movingSet.Contains(f)) continue;
                    hasAny = true;

                    // 1. クリップ範囲 [0, totalFrames] による制約
                    if (dir > 0)
                    {
                        int bound = totalFrames - f;
                        if (bound < allowedDelta)
                        {
                            allowedDelta = bound;
                            candidateBlock = -1; // クリップ端での停止はキー衝突ハイライトを出さない
                        }
                    }
                    else
                    {
                        int bound = -f;
                        if (bound > allowedDelta)
                        {
                            allowedDelta = bound;
                            candidateBlock = -1;
                        }
                    }

                    // 2. 進行方向にある最も近い非選択（静止）キー S による制約
                    if (dir > 0)
                    {
                        for (int j = i + 1; j < times.Length; j++)
                        {
                            int s = Mathf.RoundToInt(times[j] * fps);
                            if (s == f || movingSet.Contains(s)) continue;
                            int limit = (s - 1) - f;
                            if (limit < allowedDelta)
                            {
                                allowedDelta = limit;
                                candidateBlock = s;
                            }
                            break; // times は昇順なので最初の静止キーが最寄り
                        }
                    }
                    else
                    {
                        for (int j = i - 1; j >= 0; j--)
                        {
                            int s = Mathf.RoundToInt(times[j] * fps);
                            if (s == f || movingSet.Contains(s)) continue;
                            int limit = (s + 1) - f;
                            if (limit > allowedDelta)
                            {
                                allowedDelta = limit;
                                candidateBlock = s;
                            }
                            break;
                        }
                    }
                }

                if (hasAny) movingTracks.Add((track, movingSet));
            }

            // クリップ短縮時に TotalFrames を超えて残ったキーがあっても逆方向へ動かないよう [0, deltaFrames] にクランプ
            if (dir > 0) allowedDelta = Mathf.Clamp(allowedDelta, 0, deltaFrames);
            else         allowedDelta = Mathf.Clamp(allowedDelta, deltaFrames, 0);

            if (allowedDelta != deltaFrames)
                blockingFrame = candidateBlock;

            if (movingTracks.Count == 0 || allowedDelta == 0)
                return 0;

            var bindings = new List<EditorCurveBinding>(movingTracks.Count);
            var curves   = new List<AnimationCurve>(movingTracks.Count);
            var updates  = new List<(string, AnimationCurve)>(movingTracks.Count);
            var movedIndices = new List<int>();

            foreach (var (track, movingSet) in movingTracks)
            {
                var curve = track.Curve;

                // 同一フレーム内のサブフレーム重複キーを先に除去（後ろから走査してインデックスずれを回避）
                int prevFrame = int.MinValue;
                for (int i = curve.length - 1; i >= 0; i--)
                {
                    int f = Mathf.RoundToInt(curve[i].time * fps);
                    if (movingSet.Contains(f))
                    {
                        if (f == prevFrame) curve.RemoveKey(i);
                        else                prevFrame = f;
                    }
                    else
                    {
                        prevFrame = int.MinValue;
                    }
                }

                movedIndices.Clear();
                if (dir > 0)
                {
                    // 右移動は後ろから前へ MoveKey する
                    for (int i = curve.length - 1; i >= 0; i--)
                    {
                        int f = Mathf.RoundToInt(curve[i].time * fps);
                        if (!movingSet.Contains(f)) continue;
                        var k = curve[i];
                        k.time = (f + allowedDelta) / fps;
                        int newIdx = curve.MoveKey(i, k);
                        movedIndices.Add(newIdx);
                    }
                }
                else
                {
                    // 左移動は前から後ろへ MoveKey する
                    for (int i = 0; i < curve.length; i++)
                    {
                        int f = Mathf.RoundToInt(curve[i].time * fps);
                        if (!movingSet.Contains(f)) continue;
                        var k = curve[i];
                        k.time = (f + allowedDelta) / fps;
                        int newIdx = curve.MoveKey(i, k);
                        movedIndices.Add(newIdx);
                    }
                }

                for (int m = 0; m < movedIndices.Count; m++)
                    RefreshNeighborTangents(curve, movedIndices[m]);

                bindings.Add(track.Binding);
                curves.Add(curve);
                updates.Add((track.ShapeName, curve));
            }

            SetEditorCurvesBatch(bindings, curves);
            EditorUtility.SetDirty(Clip);
            if (!_model.UpdateTrackCurvesBatch(updates))
                _model.MarkDirty();

            return allowedDelta;
        }

        /// <summary>
        /// キー移動後に Linear / ClampedAuto の接線が古い時刻の傾きのまま残らないよう、
        /// 移動したキーと両隣の自動接線モードを再適用する（Free の接線と Broken 状態は変えない）。
        /// </summary>
        private static void RefreshNeighborTangents(AnimationCurve curve, int centerIndex)
        {
            if (curve == null || centerIndex < 0) return;
            int len = curve.length;
            if (len < 2) return; // 単独キー（WD OFF の固定キー等）は傾きを持たない
            int from = Mathf.Max(0, centerIndex - 1);
            int to   = Mathf.Min(len - 1, centerIndex + 1);
            for (int i = from; i <= to; i++)
            {
                var lm = AnimationUtility.GetKeyLeftTangentMode(curve, i);
                var rm = AnimationUtility.GetKeyRightTangentMode(curve, i);
                bool refreshLeft  = IsAutoComputedTangent(lm);
                bool refreshRight = IsAutoComputedTangent(rm);
                if (!refreshLeft && !refreshRight) continue;

                // SetKey*TangentMode はキーを Broken にするため、元の状態を控えて戻す
                bool broken = AnimationUtility.GetKeyBroken(curve, i);
                if (refreshLeft)  AnimationUtility.SetKeyLeftTangentMode(curve, i, lm);
                if (refreshRight) AnimationUtility.SetKeyRightTangentMode(curve, i, rm);
                if (AnimationUtility.GetKeyBroken(curve, i) != broken)
                    AnimationUtility.SetKeyBroken(curve, i, broken);
            }
        }

        private static bool IsAutoComputedTangent(AnimationUtility.TangentMode mode)
            => mode == AnimationUtility.TangentMode.Linear
            || mode == AnimationUtility.TangentMode.Auto
            || mode == AnimationUtility.TangentMode.ClampedAuto;

        // ─── Interpolation ───────────────────────────────────────────────────

        /// <summary>指定時刻の許容誤差内にあるキーの補間タイプを変更する。</summary>
        public void SetKeyInterpolation(string shapeName, float time, InterpolationType interp)
        {
            if (Clip == null) return;
            if (!_model.TryGetTrack(shapeName, out var track)) return;

            float tol = _model.FrameTolerance;
            if (AnimationClipModel.FindKeyIndex(track.Curve, time, tol) < 0) return;

            Undo.RecordObject(Clip, "Change Interpolation");
            int keyCount = track.Curve.length;
            for (int i = 0; i < keyCount; i++)
            {
                if (Mathf.Abs(track.Curve[i].time - time) <= tol)
                    ApplyTangentMode(track.Curve, i, interp);
            }
            AnimationUtility.SetEditorCurve(Clip, track.Binding, track.Curve);
            CommitTrack(shapeName, track.Curve);
        }

        /// <summary>選択中のキー集合の補間タイプを 1 回の Undo / バッチで一括変更する。</summary>
        public void SetKeysInterpolation(TimelineKeySelection selection, InterpolationType interp)
        {
            if (Clip == null || selection == null || selection.IsEmpty) return;

            float tol = _model.FrameTolerance;
            Undo.RecordObject(Clip, "Change Interpolation");
            var bindings = new List<EditorCurveBinding>();
            var curves   = new List<AnimationCurve>();
            var updates  = new List<(string, AnimationCurve)>();

            foreach (var kv in selection.ByShape)
            {
                if (!_model.TryGetTrack(kv.Key, out var track)) continue;
                bool touched = false;
                int keyCount = track.Curve.length;
                foreach (int frame in kv.Value)
                {
                    float time = _model.FrameToTime(frame);
                    for (int i = 0; i < keyCount; i++)
                    {
                        if (Mathf.Abs(track.Curve[i].time - time) <= tol)
                        {
                            ApplyTangentMode(track.Curve, i, interp);
                            touched = true;
                        }
                    }
                }
                if (!touched) continue;
                bindings.Add(track.Binding);
                curves.Add(track.Curve);
                updates.Add((track.ShapeName, track.Curve));
            }

            if (bindings.Count > 0)
            {
                SetEditorCurvesBatch(bindings, curves);
                EditorUtility.SetDirty(Clip);
                if (!_model.UpdateTrackCurvesBatch(updates))
                    _model.MarkDirty();
            }
        }

        /// <summary>全トラックの全キーの補間タイプを一括変更する。</summary>
        public void SetAllKeysInterpolation(InterpolationType interp)
        {
            if (Clip == null) return;

            Undo.RecordObject(Clip, "Change All Interpolation");
            var bindings = new List<EditorCurveBinding>();
            var curves   = new List<AnimationCurve>();

            foreach (var track in _model.Tracks)
            {
                int keyCount = track.Curve.length;   // ループ条件で毎回 keys 配列をコピーしない
                for (int i = 0; i < keyCount; i++)
                    ApplyTangentMode(track.Curve, i, interp);
                bindings.Add(track.Binding);
                curves.Add(track.Curve);
            }

            if (bindings.Count > 0)
            {
                SetEditorCurvesBatch(bindings, curves);
                Commit();
            }
        }

        // ─── Value correction ────────────────────────────────────────────────

        /// <summary>
        /// 各シェイプのキー値を new_v = v * (max - min) / 100 + min で再スケールする。
        /// min=0 / max=100（既定値）のシェイプはスキップ。変更があれば true。
        /// </summary>
        public bool ApplyValueCorrection(
            IReadOnlyDictionary<string, float> minValues,
            IReadOnlyDictionary<string, float> maxValues)
        {
            if (Clip == null) return false;

            Undo.RecordObject(Clip, "Apply Shape Key Correction");
            var bindings = new List<EditorCurveBinding>();
            var curves   = new List<AnimationCurve>();

            foreach (var track in _model.Tracks)
            {
                float min = minValues.TryGetValue(track.ShapeName, out var storedMin) ? storedMin : 0f;
                float max = maxValues.TryGetValue(track.ShapeName, out var storedMax) ? storedMax : 100f;
                if (Mathf.Approximately(min, 0f) && Mathf.Approximately(max, 100f)) continue;

                float scale  = (max - min) / 100f;
                float offset = min;

                var keys = track.Curve.keys;
                for (int i = 0; i < keys.Length; i++)
                {
                    var k = keys[i];
                    var newKey = new Keyframe(
                        k.time,
                        Mathf.Clamp(k.value * scale + offset, 0f, 100f),
                        k.inTangent  * scale,
                        k.outTangent * scale)
                    {
                        weightedMode = k.weightedMode,
                        inWeight     = k.inWeight,
                        outWeight    = k.outWeight,
                    };
                    keys[i] = newKey;
                }

                track.Curve.keys = keys;
                bindings.Add(track.Binding);
                curves.Add(track.Curve);
            }

            if (bindings.Count > 0)
            {
                SetEditorCurvesBatch(bindings, curves);
                Commit();
                return true;
            }
            return false;
        }

        // ─── Private helpers ─────────────────────────────────────────────────

        private void Commit()
        {
            EditorUtility.SetDirty(Clip);
            _model.MarkDirty();
        }

        /// <summary>単一トラック変更用のコミット。キャッシュ全体を無効化せず該当トラックのみ更新する。</summary>
        private void CommitTrack(string shapeName, AnimationCurve curve)
        {
            EditorUtility.SetDirty(Clip);
            _model.UpdateTrackCurve(shapeName, curve);
        }

        /// <summary>
        /// 複数カーブの一括書き込み。SetEditorCurve はクリップ全体の再構築を伴うため、
        /// 対応バージョンでは複数形 API でまとめてコミットする（A-4 対策）。
        /// curves の要素に null を渡すとそのバインディングのカーブを削除する。
        /// </summary>
        private void SetEditorCurvesBatch(List<EditorCurveBinding> bindings, List<AnimationCurve> curves)
        {
#if UNITY_2022_1_OR_NEWER
            AnimationUtility.SetEditorCurves(Clip, bindings.ToArray(), curves.ToArray());
#else
            for (int i = 0; i < bindings.Count; i++)
                AnimationUtility.SetEditorCurve(Clip, bindings[i], curves[i]);
#endif
        }

        private EditorCurveBinding MakeBinding(string shapeName)
        {
            return new EditorCurveBinding
            {
                type         = typeof(SkinnedMeshRenderer),
                path         = _model.SmrPath ?? "",
                propertyName = "blendShape." + shapeName,
            };
        }

        private static void WriteKey(AnimationCurve curve, float time, float value, InterpolationType interp, float tol)
        {
            // 同一フレーム許容誤差内のサブフレーム重複キー（旧 Pose 保存の 0.0001s 等）もまとめて除去する
            AnimationClipModel.RemoveKeysInTolerance(curve, time, tol);

            int idx = curve.AddKey(new Keyframe(time, value));
            if (idx < 0)
            {
                idx = AnimationClipModel.FindKeyIndex(curve, time, 0f);
                if (idx < 0) return;
            }
            ApplyTangentMode(curve, idx, interp);
        }

        internal static void ApplyTangentMode(AnimationCurve curve, int idx, InterpolationType interp)
        {
            switch (interp)
            {
                case InterpolationType.Step:
                    AnimationUtility.SetKeyLeftTangentMode(curve,  idx, AnimationUtility.TangentMode.Constant);
                    AnimationUtility.SetKeyRightTangentMode(curve, idx, AnimationUtility.TangentMode.Constant);
                    break;
                case InterpolationType.Linear:
                    AnimationUtility.SetKeyLeftTangentMode(curve,  idx, AnimationUtility.TangentMode.Linear);
                    AnimationUtility.SetKeyRightTangentMode(curve, idx, AnimationUtility.TangentMode.Linear);
                    break;
                case InterpolationType.Ease:
                    AnimationUtility.SetKeyLeftTangentMode(curve,  idx, AnimationUtility.TangentMode.ClampedAuto);
                    AnimationUtility.SetKeyRightTangentMode(curve, idx, AnimationUtility.TangentMode.ClampedAuto);
                    break;
            }
        }
    }
}
