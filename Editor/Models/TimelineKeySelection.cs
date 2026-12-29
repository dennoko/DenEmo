using System.Collections.Generic;

namespace DenEmo.Models
{
    /// <summary>
    /// タイムライン上の複数選択されたキーフレーム集合を「シェイプ名 → フレーム集合」で保持する。
    /// 仮想化で画面外へ出たトラックの選択も維持し、トラック描画時の判定（辞書引き 1 回）と
    /// 一括移動時のトラック単位処理を低コストに行えるようにする。
    /// </summary>
    public class TimelineKeySelection
    {
        private readonly Dictionary<string, HashSet<int>> _byShape
            = new Dictionary<string, HashSet<int>>(System.StringComparer.Ordinal);
        // フレーム → 選択キー数（↔ ハンドルの全選択判定を、トラック数によらず O(1) で行う）
        private readonly Dictionary<int, int> _countByFrame = new Dictionary<int, int>();
        private int _totalCount;

        public int TotalCount => _totalCount;
        public bool IsEmpty   => _totalCount == 0;

        public IReadOnlyDictionary<string, HashSet<int>> ByShape => _byShape;

        public bool Contains(string shapeName, int frame)
        {
            return shapeName != null
                && _byShape.TryGetValue(shapeName, out var frames)
                && frames.Contains(frame);
        }

        public bool TryGetFrames(string shapeName, out HashSet<int> frames)
        {
            if (shapeName == null) { frames = null; return false; }
            return _byShape.TryGetValue(shapeName, out frames);
        }

        public bool Add(string shapeName, int frame)
        {
            if (string.IsNullOrEmpty(shapeName)) return false;
            if (!_byShape.TryGetValue(shapeName, out var frames))
            {
                frames = new HashSet<int>();
                _byShape[shapeName] = frames;
            }
            if (!frames.Add(frame)) return false;
            _totalCount++;
            _countByFrame[frame] = CountAtFrame(frame) + 1;
            return true;
        }

        public bool Remove(string shapeName, int frame)
        {
            if (string.IsNullOrEmpty(shapeName)) return false;
            if (!_byShape.TryGetValue(shapeName, out var frames)) return false;
            if (!frames.Remove(frame)) return false;
            if (frames.Count == 0) _byShape.Remove(shapeName);
            _totalCount--;
            DecrementFrame(frame);
            return true;
        }

        public bool Toggle(string shapeName, int frame)
        {
            if (Contains(shapeName, frame))
            {
                Remove(shapeName, frame);
                return false;
            }
            Add(shapeName, frame);
            return true;
        }

        public void Clear()
        {
            _byShape.Clear();
            _countByFrame.Clear();
            _totalCount = 0;
        }

        /// <summary>指定フレームで選択されているトラック数（＝キー数）を返す。</summary>
        public int CountAtFrame(int frame)
            => _countByFrame.TryGetValue(frame, out int count) ? count : 0;

        private void DecrementFrame(int frame)
        {
            int count = CountAtFrame(frame) - 1;
            if (count > 0) _countByFrame[frame] = count;
            else           _countByFrame.Remove(frame);
        }

        /// <summary>選択中の全キーのフレーム番号を一律に deltaFrames だけずらす。</summary>
        public void ShiftFrames(int deltaFrames)
        {
            if (deltaFrames == 0 || _totalCount == 0) return;
            var shifted = new List<int>();
            foreach (var kv in _byShape)
            {
                var set = kv.Value;
                shifted.Clear();
                foreach (int f in set) shifted.Add(f + deltaFrames);
                set.Clear();
                for (int i = 0; i < shifted.Count; i++) set.Add(shifted[i]);
            }

            var counts = new List<KeyValuePair<int, int>>(_countByFrame);
            _countByFrame.Clear();
            for (int i = 0; i < counts.Count; i++)
                _countByFrame[counts[i].Key + deltaFrames] = counts[i].Value;
        }

        /// <summary>現在のクリップモデルに存在しないキーを選択集合から除去する。変更があれば true。</summary>
        public bool PruneInvalid(AnimationClipModel model)
        {
            if (_totalCount == 0 || model == null) return false;
            if (model.Clip == null) { Clear(); return true; }

            bool changed = false;
            var emptyShapes = new List<string>();
            var invalidFrames = new List<int>();

            foreach (var kv in _byShape)
            {
                if (!model.TryGetTrack(kv.Key, out var track))
                {
                    emptyShapes.Add(kv.Key);
                    _totalCount -= kv.Value.Count;
                    foreach (int frame in kv.Value) DecrementFrame(frame);
                    changed = true;
                    continue;
                }

                invalidFrames.Clear();
                foreach (int frame in kv.Value)
                {
                    float t = model.FrameToTime(frame);
                    if (!model.HasKeyframeAt(kv.Key, t))
                        invalidFrames.Add(frame);
                }

                if (invalidFrames.Count > 0)
                {
                    for (int i = 0; i < invalidFrames.Count; i++)
                    {
                        kv.Value.Remove(invalidFrames[i]);
                        DecrementFrame(invalidFrames[i]);
                    }
                    _totalCount -= invalidFrames.Count;
                    changed = true;
                    if (kv.Value.Count == 0) emptyShapes.Add(kv.Key);
                }
            }

            for (int i = 0; i < emptyShapes.Count; i++)
                _byShape.Remove(emptyShapes[i]);

            return changed;
        }
    }
}
