using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace DenEmo.Models
{
    public class GroupSegment
    {
        public string Key      { get; set; }
        public int    Start    { get; set; }
        public int    Length   { get; set; }
        public string MeshName { get; set; } // null = single-mesh mode
    }

    public class ShapeKeyModel
    {
        private const float DefaultVertexMovementThreshold = 0.000001f;
        private Vector3[] _blendShapeDeltaVertices;

        // 頂点フィルタ用マスクキャッシュ: メッシュごとに「シェイプ index → 移動頂点ビットマスク」を保持。
        // 初回ピック時に全シェイプを 1 度だけ走査してビルドし、2 回目以降のピックは O(shapeCount) のビット参照で済む。
        private int   _vertexMaskMeshId;
        private int   _vertexMaskVertexCount;
        private float _vertexMaskThreshold = -1f;
        private System.Collections.BitArray[] _vertexMaskByShape;

        public List<ShapeKeyItem>        Items            { get; private set; } = new List<ShapeKeyItem>();
        public List<GroupSegment>        GroupSegments    { get; private set; } = new List<GroupSegment>();
        public List<SkinnedMeshRenderer> DiscoveredMeshes { get; private set; } = new List<SkinnedMeshRenderer>();
        public List<SkinnedMeshRenderer> ActiveMeshes     { get; private set; } = new List<SkinnedMeshRenderer>();

        public SkinnedMeshRenderer TargetSkinnedMesh { get; private set; }
        public GameObject          TargetObject      { get; private set; }

        public void SetTarget(SkinnedMeshRenderer smr)
        {
            TargetSkinnedMesh = smr;
            TargetObject      = smr ? smr.gameObject : null;
            DiscoveredMeshes.Clear();
            ActiveMeshes.Clear();
        }

        public void DiscoverMeshes()
        {
            DiscoveredMeshes.Clear();
            if (TargetSkinnedMesh == null) return;

            var root = TargetSkinnedMesh.transform.root;
            var smrs = root.GetComponentsInChildren<SkinnedMeshRenderer>(true);
            foreach (var smr in smrs)
            {
                if (smr != null && smr.sharedMesh != null && smr.sharedMesh.blendShapeCount > 0)
                    DiscoveredMeshes.Add(smr);
            }

            // プライマリメッシュを先頭に
            if (DiscoveredMeshes.Contains(TargetSkinnedMesh))
            {
                DiscoveredMeshes.Remove(TargetSkinnedMesh);
                DiscoveredMeshes.Insert(0, TargetSkinnedMesh);
            }
        }

        public void SetActiveMeshes(List<SkinnedMeshRenderer> meshes)
        {
            ActiveMeshes.Clear();
            if (meshes != null)
                foreach (var smr in meshes)
                    if (smr != null) ActiveMeshes.Add(smr);
        }

        /// <summary>Items が作り直されるたびに増える世代番号。参照を保持する側の再取得判定に使う。</summary>
        public int ItemsGeneration { get; private set; }

        /// <summary>可視状態やグループ構成が変わるたびに増えるバージョン番号。UI 側の無駄な行プラン再構築を省く。</summary>
        public int VisibilityVersion { get; private set; }

        /// <summary>現在のエディタモードがアニメーションモードであるかどうか。</summary>
        public bool IsAnimationMode { get; set; }

        public void RefreshList(string searchText, bool showOnlyIncluded)
        {
            ItemsGeneration++;
            VisibilityVersion++;
            Items.Clear();
            GroupSegments.Clear();

            foreach (var smr in ActiveMeshes)
            {
                if (smr == null || smr.sharedMesh == null) continue;
                var    mesh    = smr.sharedMesh;
                int    count   = mesh.blendShapeCount;
                string smrPath = ComputeSmrPath(smr);

                for (int i = 0; i < count; i++)
                {
                    string name  = mesh.GetBlendShapeName(i);
                    float  value = smr.GetBlendShapeWeight(i);
                    var item = new ShapeKeyItem(i, name, value)
                    {
                        OwnerSmr   = smr,
                        SmrPath    = smrPath,
                    };
                    Items.Add(item);
                }
            }
        }

        public static string ComputeSmrPath(SkinnedMeshRenderer smr)
        {
            if (smr == null) return "";
            var parts = new List<string>();
            var t    = smr.transform;
            var root = t.root;
            while (t != null && t != root) { parts.Add(t.name); t = t.parent; }
            parts.Reverse();
            return string.Join("/", parts.ToArray());
        }

        public void UpdateVisibility(string[] searchTokens, bool showOnlyIncluded, bool showOnlyNonZero = false, bool showOnlyFavorites = false)
        {
            UpdateVisibility(searchTokens, showOnlyIncluded, showOnlyNonZero, showOnlyFavorites, null, false);
        }

        public void UpdateVisibility(string[] searchTokens, bool showOnlyIncluded, bool showOnlyNonZero, bool showOnlyFavorites, HashSet<int> vertexMovedShapeIndices, bool symmetryMode)
        {
            VisibilityVersion++;
            foreach (var item in Items)
            {
                item.IsVisible = false;

                if (item.IsVrcExcluded(IsAnimationMode) || item.IsLipSyncShape) continue;
                if (!MatchesAllTokens(item.Name, searchTokens)) continue;
                if (showOnlyIncluded  && !item.IsIncluded) continue;
                if (showOnlyNonZero   && Mathf.Approximately(item.Value, 0f)) continue;
                if (showOnlyFavorites && !item.IsFavorite) continue;
                if (vertexMovedShapeIndices != null && !vertexMovedShapeIndices.Contains(item.Index)) continue;

                item.IsVisible = true;
            }

            if (symmetryMode)
            {
                var pairVisible = new Dictionary<string, bool>();
                foreach (var item in Items)
                {
                    if (item.IsVrcExcluded(IsAnimationMode) || item.IsLipSyncShape) continue;
                    if (Core.SymmetryParser.TryParseLRSuffix(item.Name, out var baseName, out var side) && side != Core.LRSide.None)
                    {
                        if (item.IsVisible) pairVisible[baseName] = true;
                    }
                }
                
                foreach (var item in Items)
                {
                    if (item.IsVrcExcluded(IsAnimationMode) || item.IsLipSyncShape) continue;
                    if (Core.SymmetryParser.TryParseLRSuffix(item.Name, out var baseName, out var side) && side != Core.LRSide.None)
                    {
                        if (pairVisible.ContainsKey(baseName) && pairVisible[baseName])
                            item.IsVisible = true;
                    }
                }
            }
        }

        public HashSet<int> CollectShapeIndicesMovingVertex(int vertexIndex, float movementThreshold = DefaultVertexMovementThreshold)
        {
            var result = new HashSet<int>();
            if (TargetSkinnedMesh == null || TargetSkinnedMesh.sharedMesh == null) return result;

            var mesh = TargetSkinnedMesh.sharedMesh;
            int vertexCount = mesh.vertexCount;
            if (vertexIndex < 0 || vertexIndex >= vertexCount) return result;

            int blendShapeCount = mesh.blendShapeCount;
            if (blendShapeCount <= 0) return result;

            var masks = EnsureVertexMovementMask(mesh, movementThreshold);
            for (int blendShapeIndex = 0; blendShapeIndex < masks.Length; blendShapeIndex++)
                if (masks[blendShapeIndex].Get(vertexIndex))
                    result.Add(blendShapeIndex);

            return result;
        }

        /// <summary>
        /// メッシュの「シェイプ index → 移動頂点マスク」を構築（またはキャッシュ返却）する。
        /// メッシュインスタンス・頂点数・しきい値が一致する限り再構築しない。
        /// 判定は頂点デルタのみを使うため、法線・接線バッファは取得しない（ネイティブ→マネージドのコピー量が 1/3）。
        /// </summary>
        private System.Collections.BitArray[] EnsureVertexMovementMask(Mesh mesh, float movementThreshold)
        {
            int meshId          = mesh.GetInstanceID();
            int vertexCount     = mesh.vertexCount;
            int blendShapeCount = mesh.blendShapeCount;

            if (_vertexMaskByShape != null
                && _vertexMaskMeshId == meshId
                && _vertexMaskVertexCount == vertexCount
                && _vertexMaskByShape.Length == blendShapeCount
                && Mathf.Approximately(_vertexMaskThreshold, movementThreshold))
                return _vertexMaskByShape;

            if (_blendShapeDeltaVertices == null || _blendShapeDeltaVertices.Length != vertexCount)
                _blendShapeDeltaVertices = new Vector3[vertexCount];

            float thresholdSquared = movementThreshold * movementThreshold;
            var masks = new System.Collections.BitArray[blendShapeCount];

            for (int blendShapeIndex = 0; blendShapeIndex < blendShapeCount; blendShapeIndex++)
            {
                var mask = new System.Collections.BitArray(vertexCount);
                int frameCount = mesh.GetBlendShapeFrameCount(blendShapeIndex);
                for (int frameIndex = 0; frameIndex < frameCount; frameIndex++)
                {
                    mesh.GetBlendShapeFrameVertices(blendShapeIndex, frameIndex, _blendShapeDeltaVertices, null, null);
                    for (int v = 0; v < vertexCount; v++)
                        if (_blendShapeDeltaVertices[v].sqrMagnitude > thresholdSquared)
                            mask.Set(v, true);
                }
                masks[blendShapeIndex] = mask;
            }

            _vertexMaskByShape     = masks;
            _vertexMaskMeshId      = meshId;
            _vertexMaskVertexCount = vertexCount;
            _vertexMaskThreshold   = movementThreshold;
            return masks;
        }

        public void BuildGroups()
        {
            VisibilityVersion++;
            if (Items.Count == 0)
            {
                GroupSegments.Clear();
                return;
            }

            // 1. 各アイテムのグループキーとメッシュ順序を事前に計算してキャッシュ（Sort 内の IndexOf を回避）
            var meshOrder = new Dictionary<SkinnedMeshRenderer, int>(ActiveMeshes.Count);
            for (int i = 0; i < ActiveMeshes.Count; i++)
                if (ActiveMeshes[i] != null && !meshOrder.ContainsKey(ActiveMeshes[i]))
                    meshOrder[ActiveMeshes[i]] = i;

            var itemKeys = new Dictionary<ShapeKeyItem, string>(Items.Count);
            foreach (var item in Items)
            {
                string key = GetGroupKey(item.Name);
                itemKeys[item] = string.IsNullOrEmpty(key) ? "Other" : key;
            }

            // 2. グループの出現順序を記録（安定した並び替えのため）
            // (SMR, GroupKey) のペアで順序を管理
            var groupOrder = new Dictionary<(SkinnedMeshRenderer, string), int>();
            int orderCounter = 0;
            foreach (var item in Items)
            {
                if (item.IsVrcExcluded(IsAnimationMode)) continue;
                var compositeKey = (item.OwnerSmr, itemKeys[item]);
                if (!groupOrder.ContainsKey(compositeKey))
                {
                    groupOrder[compositeKey] = orderCounter++;
                }
            }

            // 3. Items を並び替え
            //   - メッシュ (ActiveMeshesでの順序)
            //   - グループの出現順
            //   - 元のインデックス
            Items.Sort((a, b) =>
            {
                // VRC Shapeは常に最後（または特定の位置）に置くか、元の順序を維持
                if (a.IsVrcExcluded(IsAnimationMode) != b.IsVrcExcluded(IsAnimationMode))
                    return a.IsVrcExcluded(IsAnimationMode).CompareTo(b.IsVrcExcluded(IsAnimationMode));
                if (a.IsVrcExcluded(IsAnimationMode)) return a.Index.CompareTo(b.Index);

                if (a.OwnerSmr != b.OwnerSmr)
                {
                    int idxA = a.OwnerSmr != null && meshOrder.TryGetValue(a.OwnerSmr, out int ia) ? ia : int.MaxValue;
                    int idxB = b.OwnerSmr != null && meshOrder.TryGetValue(b.OwnerSmr, out int ib) ? ib : int.MaxValue;
                    return idxA.CompareTo(idxB);
                }

                var keyA = (a.OwnerSmr, itemKeys[a]);
                var keyB = (b.OwnerSmr, itemKeys[b]);

                if (keyA != keyB)
                    return groupOrder[keyA].CompareTo(groupOrder[keyB]);

                return a.Index.CompareTo(b.Index);
            });

            // 4. 並び替えたリストに基づいて GroupSegments を作成
            GroupSegments.Clear();
            bool multiMesh = HasMultipleMeshes();

            string              curKey   = null;
            int                 segStart = -1;
            int                 segLen   = 0;
            SkinnedMeshRenderer curSmr   = null;

            Action flush = () =>
            {
                if (segLen > 0)
                {
                    GroupSegments.Add(new GroupSegment
                    {
                        Key      = curKey ?? "Other",
                        Start    = segStart,
                        Length   = segLen,
                        MeshName = multiMesh ? curSmr?.name : null,
                    });
                }
                curKey = null; segStart = -1; segLen = 0;
            };

            for (int i = 0; i < Items.Count; i++)
            {
                var item = Items[i];
                if (item.IsVrcExcluded(IsAnimationMode)) { flush(); continue; } // VRC Shapeはセグメントに含めない（現状維持）

                if (curSmr != item.OwnerSmr)
                {
                    flush();
                    curSmr = item.OwnerSmr;
                }

                string key = itemKeys[item];

                if (curKey == null)
                {
                    curKey = key; segStart = i; segLen = 1;
                }
                else if (key == curKey)
                {
                    segLen++;
                }
                else
                {
                    flush();
                    curKey = key; segStart = i; segLen = 1;
                }
            }
            flush();
        }

        private bool HasMultipleMeshes()
        {
            SkinnedMeshRenderer first = null;
            foreach (var item in Items)
            {
                if (item.OwnerSmr == null) continue;
                if (first == null) { first = item.OwnerSmr; continue; }
                if (item.OwnerSmr != first) return true;
            }
            return false;
        }

        public void SyncValuesFromMesh()
        {
            SyncValuesFromMesh(null);
        }

        /// <summary>onlyNames が非 null の場合、そのシェイプ名のアイテムだけメッシュから値を同期する（プレビュー高頻度更新用）。</summary>
        public void SyncValuesFromMesh(HashSet<string> onlyNames)
        {
            foreach (var item in Items)
            {
                if (onlyNames != null && !onlyNames.Contains(item.Name)) continue;
                var smr = item.OwnerSmr;
                if (smr == null || smr.sharedMesh == null) continue;
                if (item.Index >= 0 && item.Index < smr.sharedMesh.blendShapeCount)
                    item.Value = smr.GetBlendShapeWeight(item.Index);
            }
        }

        /// <summary>指定名に一致するアイテムを into に収集する（呼び出し側で使い回すバッファに書き込む）。</summary>
        public void CollectItemsByName(HashSet<string> names, List<ShapeKeyItem> into)
        {
            into.Clear();
            if (names == null) return;
            foreach (var item in Items)
                if (names.Contains(item.Name)) into.Add(item);
        }

        /// <summary>あらかじめ収集済みのアイテム参照だけをメッシュ値と同期する（再生中の高頻度呼び出し用。全 Items 走査を避ける）。</summary>
        public void SyncValues(IReadOnlyList<ShapeKeyItem> items)
        {
            for (int i = 0; i < items.Count; i++)
            {
                var item = items[i];
                var smr  = item.OwnerSmr;
                if (smr == null || smr.sharedMesh == null) continue;
                if (item.Index >= 0 && item.Index < smr.sharedMesh.blendShapeCount)
                    item.Value = smr.GetBlendShapeWeight(item.Index);
            }
        }

        // --- Helpers ---
        /// <summary>グループ名の見た目を整えるため VRC 系プレフィックスだけを取り除く（除外判定には使わない）。</summary>
        private static string StripVrcPrefix(string name)
        {
            if (string.IsNullOrEmpty(name)) return name;
            name = name.Trim();
            if (name.StartsWith("vrc.", StringComparison.OrdinalIgnoreCase))       name = name.Substring(4);
            else if (name.StartsWith(".vrc", StringComparison.OrdinalIgnoreCase))  name = name.Substring(4);
            return name.TrimStart('.', '_');
        }

        private static readonly char[] GroupKeyDelimiters = { ' ', '_', '-', '/', '.', '0', '1', '2', '3', '4', '5', '6', '7', '8', '9' };
        private static readonly char[] SearchDelimiters   = { ' ', '\t', '　' };

        private static string GetGroupKey(string name)
        {
            if (string.IsNullOrEmpty(name)) return "Other";
            name = name.Trim();

            // vrc.* は除外せず、プレフィックスを外した実体名でグループ化する。
            // （FaceTracking 対応アバターでは編集対象の表情シェイプにも vrc. が付くため）
            name = StripVrcPrefix(name);
            if (string.IsNullOrEmpty(name)) return "VRC";

            int idx = name.IndexOfAny(GroupKeyDelimiters);
            string token;
            if (idx > 0)
            {
                token = name.Substring(0, idx);
                
                // 数字のみ、または非常に短い場合は次を試すか調整する余地があるが、
                // 現状のユーザーのケース（Pupil2など）ではこれで "Pupil" が取れる。
            }
            else
            {
                int cut = -1;
                for (int i = 1; i < name.Length; i++)
                {
                    if (char.IsUpper(name[i]) && char.IsLetter(name[i - 1]) && char.IsLower(name[i - 1]))
                    {
                        cut = i; break;
                    }
                }
                token = cut > 0 ? name.Substring(0, cut) : name;
            }

            token = token.Trim();
            if (token.Length == 0) return "Other";
            
            // 全て大文字の短いトークン（LRなど）が単独で来た場合のガード
            if (token.Length <= 2 && token.ToUpperInvariant() == token) return "Other";

            return token;
        }

        public static string[] BuildSearchTokens(string text)
        {
            if (string.IsNullOrEmpty(text)) return Array.Empty<string>();
            return text.Split(SearchDelimiters, StringSplitOptions.RemoveEmptyEntries);
        }

        private static bool MatchesAllTokens(string name, string[] tokens)
        {
            if (tokens == null || tokens.Length == 0) return true;
            if (string.IsNullOrEmpty(name)) return false;
            for (int i = 0; i < tokens.Length; i++)
            {
                var t = tokens[i];
                if (string.IsNullOrEmpty(t)) continue;
                // OrdinalIgnoreCase で大文字小文字を無視するため ToLowerInvariant のアロケーションが不要。
                if (name.IndexOf(t, StringComparison.OrdinalIgnoreCase) < 0) return false;
            }
            return true;
        }
    }
}
