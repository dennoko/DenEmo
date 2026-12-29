using System.Collections.Generic;
using UnityEditor;
using UnityEngine;
using DenEmo.Models;

namespace DenEmo.Core
{
    /// <summary>
    /// AnimationMode を使わないブレンドシェイプ専用のエディタプレビュー。
    /// （AnimationMode.StartAnimationMode はボーントランスフォームまでリセットするため使わない）
    /// blendShape.* カーブのみを評価して SMR にウェイトを直接書き込む。
    ///
    /// 大規模シェイプ（1000〜2000 個、Write Defaults OFF で大半が固定 0 キー）への最適化:
    ///  - Mesh のシェイプ名→インデックスを辞書キャッシュ（O(N²) GetBlendShapeIndex 連打を回避）
    ///  - 値が時間変化しない定数トラックを分離し、初回反映後の再生／スクラブ中は変化するトラックのみ評価
    ///  - 前回書き込み値と同一なら SetBlendShapeWeight をスキップ
    ///  - 評価値をそのまま ShapeKeyItem.Value へ書き戻し、毎フレームの GetBlendShapeWeight 読み戻しを全廃
    /// </summary>
    public class AnimationPreviewController
    {
        private struct SampleTarget
        {
            public int            BlendShapeIndex;
            public AnimationTrack Track;
            public ShapeKeyItem   Item;
            public float          LastWeight;
            public bool           HasWritten;
        }

        private AnimationClipModel  _clipModel;
        private ShapeKeyModel       _shapeModel;
        private bool                _isActive;
        private SkinnedMeshRenderer _savedSmr;
        private float[]             _savedWeights;

        // Mesh のシェイプ名 → インデックス辞書（メッシュ単位でキャッシュ）
        private Mesh                          _indexedMesh;
        private int                           _indexedShapeCount = -1;
        private readonly Dictionary<string, int> _meshShapeIndices = new Dictionary<string, int>();

        // 全トラック対象と、そのうち時間変化するトラックのみのインデックス一覧
        private readonly List<SampleTarget> _sampleTargets   = new List<SampleTarget>();
        private readonly List<int>          _animatedIndices = new List<int>();
        private readonly Dictionary<string, ShapeKeyItem> _itemLookup = new Dictionary<string, ShapeKeyItem>();

        private int  _mappedRevision        = -1;
        private int  _mappedCurveVersion    = -1;
        private int  _sampleItemsGeneration = -1;
        private Mesh _mappedMesh;
        private bool _needsFullSample = true;

        public bool IsActive => _isActive;

        /// <summary>次回の SampleAt で定数トラックも含めて全トラックを強制再反映する。</summary>
        public void ForceNextFullSample() => _needsFullSample = true;

        // ─── Preview lifecycle ────────────────────────────────────────────────

        public void Start(AnimationClipModel clipModel, ShapeKeyModel shapeModel)
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode) return;
            // 既存のプレビューが残っている場合は必ず退避元の SMR へ復元してから開始する
            if (_isActive) Stop();

            _clipModel          = clipModel;
            _shapeModel         = shapeModel;
            _mappedRevision     = -1;
            _mappedCurveVersion = -1;
            _needsFullSample    = true;

            SaveWeights();
            _isActive = true;
            SampleAt(clipModel.CurrentTime);
        }

        public void Stop()
        {
            if (!_isActive) return;
            RestoreWeights();
            _isActive = false;
            _sampleTargets.Clear();
            _animatedIndices.Clear();
            _sampleItemsGeneration = -1;
            _mappedRevision        = -1;
            _mappedCurveVersion    = -1;
            _needsFullSample       = true;
        }

        // ─── Sampling ─────────────────────────────────────────────────────────

        /// <summary>
        /// 指定時刻のカーブ値を SMR のウェイトに反映する。ボーンには一切触れない。
        /// </summary>
        public void SampleAt(float time)
        {
            if (!_isActive || EditorApplication.isPlayingOrWillChangePlaymode) return;
            if (_clipModel?.Clip == null) return;

            var smr = _shapeModel?.TargetSkinnedMesh;
            if (smr == null || smr.sharedMesh == null) return;

            EnsureSampleTargets(smr);

            if (_needsFullSample)
            {
                for (int i = 0; i < _sampleTargets.Count; i++)
                {
                    var t = _sampleTargets[i];
                    float val = t.Track.IsConstant
                        ? t.Track.ConstantValue
                        : t.Track.PreviewCurve.Evaluate(time);
                    smr.SetBlendShapeWeight(t.BlendShapeIndex, val);
                    t.LastWeight = val;
                    t.HasWritten = true;
                    _sampleTargets[i] = t;
                    if (t.Item != null) t.Item.Value = val;
                }
                _needsFullSample = false;
            }
            else
            {
                // 高速パス: 時間変化するトラックのみ評価し、前回値から変化した分だけ SMR へ書き込む
                for (int j = 0; j < _animatedIndices.Count; j++)
                {
                    int idx = _animatedIndices[j];
                    var t   = _sampleTargets[idx];
                    float val = t.Track.PreviewCurve.Evaluate(time);
                    if (!t.HasWritten || !Mathf.Approximately(val, t.LastWeight))
                    {
                        smr.SetBlendShapeWeight(t.BlendShapeIndex, val);
                        t.LastWeight = val;
                        t.HasWritten = true;
                        _sampleTargets[idx] = t;
                        if (t.Item != null) t.Item.Value = val;
                    }
                }
            }

            var sceneView = SceneView.lastActiveSceneView;
            if (sceneView != null) sceneView.Repaint();
        }

        private void EnsureSampleTargets(SkinnedMeshRenderer smr)
        {
            var mesh = smr.sharedMesh;
            bool structureChanged = _mappedRevision != _clipModel.Revision || _mappedMesh != mesh;

            if (structureChanged)
            {
                EnsureMeshShapeIndexMap(mesh);

                // Revision を確定させてからマップを作る（Tracks アクセスでキャッシュが再構築される）
                var tracks = _clipModel.Tracks;
                _mappedRevision        = _clipModel.Revision;
                _mappedCurveVersion    = _clipModel.CurveVersion;
                _mappedMesh            = mesh;
                _sampleItemsGeneration = -1;
                _needsFullSample       = true;

                _sampleTargets.Clear();
                _animatedIndices.Clear();
                if (_sampleTargets.Capacity < tracks.Count) _sampleTargets.Capacity = tracks.Count;

                for (int i = 0; i < tracks.Count; i++)
                {
                    var track = tracks[i];
                    if (_meshShapeIndices.TryGetValue(track.ShapeName, out int index))
                    {
                        int targetIdx = _sampleTargets.Count;
                        _sampleTargets.Add(new SampleTarget
                        {
                            BlendShapeIndex = index,
                            Track           = track,
                            Item            = null,
                            LastWeight      = 0f,
                            HasWritten      = false,
                        });
                        if (!track.IsConstant) _animatedIndices.Add(targetIdx);
                    }
                }
            }
            else if (_mappedCurveVersion != _clipModel.CurveVersion)
            {
                // 単一トラック編集などでカーブ内容が変わった: 定数/変化の分類だけ再構築する
                _mappedCurveVersion = _clipModel.CurveVersion;
                _needsFullSample    = true;
                _animatedIndices.Clear();
                for (int i = 0; i < _sampleTargets.Count; i++)
                {
                    if (!_sampleTargets[i].Track.IsConstant)
                        _animatedIndices.Add(i);
                }
            }

            if (_sampleItemsGeneration != _shapeModel.ItemsGeneration)
            {
                BindShapeKeyItems(smr);
                _sampleItemsGeneration = _shapeModel.ItemsGeneration;
            }
        }

        private void EnsureMeshShapeIndexMap(Mesh mesh)
        {
            int count = mesh.blendShapeCount;
            if (_indexedMesh == mesh && _indexedShapeCount == count) return;

            _indexedMesh       = mesh;
            _indexedShapeCount = count;
            _meshShapeIndices.Clear();
            for (int i = 0; i < count; i++)
            {
                string name = mesh.GetBlendShapeName(i);
                if (!_meshShapeIndices.ContainsKey(name))
                    _meshShapeIndices[name] = i;
            }
        }

        private void BindShapeKeyItems(SkinnedMeshRenderer smr)
        {
            _itemLookup.Clear();
            var items = _shapeModel.Items;
            for (int i = 0; i < items.Count; i++)
            {
                var it = items[i];
                if (it.OwnerSmr == smr || it.OwnerSmr == null)
                    _itemLookup[it.Name] = it;
            }

            for (int i = 0; i < _sampleTargets.Count; i++)
            {
                var t = _sampleTargets[i];
                _itemLookup.TryGetValue(t.Track.ShapeName, out t.Item);
                _sampleTargets[i] = t;
            }
        }

        // ─── Weight save / restore ────────────────────────────────────────────

        private void SaveWeights()
        {
            var smr = _shapeModel?.TargetSkinnedMesh;
            if (smr == null || smr.sharedMesh == null) { _savedSmr = null; _savedWeights = null; return; }
            int count = smr.sharedMesh.blendShapeCount;
            _savedSmr     = smr;
            _savedWeights = new float[count];
            for (int i = 0; i < count; i++)
                _savedWeights[i] = smr.GetBlendShapeWeight(i);
        }

        private void RestoreWeights()
        {
            // 対象メッシュが差し替わった後でも、必ず退避元の SMR へ書き戻す
            var smr = _savedSmr;
            if (smr == null || smr.sharedMesh == null || _savedWeights == null)
            {
                _savedSmr     = null;
                _savedWeights = null;
                return;
            }
            int count = Mathf.Min(_savedWeights.Length, smr.sharedMesh.blendShapeCount);
            for (int i = 0; i < count; i++)
                smr.SetBlendShapeWeight(i, _savedWeights[i]);
            _savedSmr     = null;
            _savedWeights = null;
        }
    }
}
