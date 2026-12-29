using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;
using DenEmo.Models;

namespace DenEmo
{
    public partial class DenEmoWindow
    {
        // ─── Favorites ───────────────────────────────────────────────────────

        private string GetFavoritesKeyForSmr(SkinnedMeshRenderer smr)
        {
            if (smr == null || smr.sharedMesh == null) return null;
            string meshPath = AssetDatabase.GetAssetPath(smr.sharedMesh);
            string guid = string.IsNullOrEmpty(meshPath)
                ? smr.sharedMesh.name
                : AssetDatabase.AssetPathToGUID(meshPath);
            return "DenEmo_Fav|" + guid;
        }

        private void LoadFavoritesPrefs()
        {
            var loaded = new HashSet<SkinnedMeshRenderer>();
            foreach (var item in _model.Items)
            {
                var smr = item.OwnerSmr ?? _model.TargetSkinnedMesh;
                if (smr == null || loaded.Contains(smr)) continue;

                var key = GetFavoritesKeyForSmr(smr);
                if (string.IsNullOrEmpty(key) || !EditorPrefs.HasKey(key)) { loaded.Add(smr); continue; }

                var s = EditorPrefs.GetString(key, "");
                if (!string.IsNullOrEmpty(s))
                {
                    var names = new HashSet<string>(s.Split(','));
                    foreach (var i in _model.Items)
                        if ((i.OwnerSmr ?? _model.TargetSkinnedMesh) == smr)
                            i.IsFavorite = names.Contains(i.Name);
                }
                loaded.Add(smr);
            }
        }

        private void SaveFavoritesPrefs()
        {
            var bySmr   = new Dictionary<SkinnedMeshRenderer, List<string>>();
            var allSmrs = new HashSet<SkinnedMeshRenderer>();

            foreach (var item in _model.Items)
            {
                var smr = item.OwnerSmr ?? _model.TargetSkinnedMesh;
                if (smr == null) continue;
                allSmrs.Add(smr);
                if (item.IsFavorite)
                {
                    if (!bySmr.ContainsKey(smr)) bySmr[smr] = new List<string>();
                    bySmr[smr].Add(item.Name);
                }
            }

            foreach (var smr in allSmrs)
            {
                var key = GetFavoritesKeyForSmr(smr);
                if (string.IsNullOrEmpty(key)) continue;
                EditorPrefs.SetString(key,
                    bySmr.TryGetValue(smr, out var favs) ? string.Join(",", favs) : "");
            }
        }

        private void OnFavoriteChanged(string shapeName, bool isFavorite)
        {
            SaveFavoritesPrefs();
            if (showOnlyFavorites) UpdateVisibility();
            Repaint();
        }

        // ─── Blend value prefs ────────────────────────────────────────────────

        private string GetBlendPrefsKeyForSmr(SkinnedMeshRenderer smr)
        {
            if (smr == null || smr.sharedMesh == null) return null;
            string scene    = smr.gameObject ? smr.gameObject.scene.name : "";
            string meshName = smr.sharedMesh.name;
            return $"DenEmo_Values|{scene}|{meshName}";
        }

        private void SaveBlendValuesPrefs()
        {
            var bySmr = new Dictionary<SkinnedMeshRenderer, List<ShapeKeyItem>>();
            foreach (var item in _model.Items)
            {
                var smr = item.OwnerSmr ?? _model.TargetSkinnedMesh;
                if (smr == null) continue;
                if (!bySmr.ContainsKey(smr)) bySmr[smr] = new List<ShapeKeyItem>();
                bySmr[smr].Add(item);
            }

            foreach (var kv in bySmr)
            {
                var key = GetBlendPrefsKeyForSmr(kv.Key);
                if (string.IsNullOrEmpty(key)) continue;
                var parts = new string[kv.Value.Count];
                for (int i = 0; i < kv.Value.Count; i++)
                    parts[i] = kv.Value[i].Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
                EditorPrefs.SetString(key, string.Join(",", parts));
            }
        }

        // ─── Include flag prefs ───────────────────────────────────────────────

        // v3: チェックを外したシェイプキー名の改行区切りリスト。
        //     リストに無いキー（FBX 更新で追加されたキー等）は ShapeKeyItem の既定値（チェックあり）に従う。
        // v2: チェックありのシェイプキー名リスト（開発版のみ。読み込み時に v3 へ移行）。
        private const string IncludeFlagsV3Prefix = "v3\n";
        private const string IncludeFlagsV2Prefix = "v2\n";

        private static HashSet<string> ParseNameList(string s, string prefix)
            => new HashSet<string>(
                s.Substring(prefix.Length).Split(new[] { '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries),
                StringComparer.Ordinal);

        private void LoadIncludeFlagsPrefs()
        {
            var bySmr = BuildItemsBySmr();
            bool migrated = false;

            foreach (var kv in bySmr)
            {
                var key = GetBlendPrefsKeyForSmr(kv.Key);
                if (string.IsNullOrEmpty(key)) continue;
                key += "|IncludeFlags";
                if (!EditorPrefs.HasKey(key)) continue;
                var s = EditorPrefs.GetString(key);
                if (string.IsNullOrEmpty(s)) continue;

                var items = kv.Value;
                if (s.StartsWith(IncludeFlagsV3Prefix, StringComparison.Ordinal))
                {
                    var excludedNames = ParseNameList(s, IncludeFlagsV3Prefix);
                    foreach (var item in items)
                        item.IsIncluded = !excludedNames.Contains(item.Name);
                }
                else if (s.StartsWith(IncludeFlagsV2Prefix, StringComparison.Ordinal))
                {
                    var includedNames = ParseNameList(s, IncludeFlagsV2Prefix);
                    foreach (var item in items)
                        item.IsIncluded = includedNames.Contains(item.Name);
                    migrated = true;
                }
                else
                {
                    // 旧フォーマット ("1,0,1,...") からの移行:
                    // シェイプキー数が一致する場合のみインデックスで復元し、直ちに v3 形式へ変換保存する。
                    // FBX 更新等でシェイプキー数が変化している場合は位置ずれを防ぐためインデックス復元を行わない。
                    var parts = s.Split(',');
                    if (parts.Length == items.Count)
                    {
                        for (int i = 0; i < items.Count; i++)
                            items[i].IsIncluded = parts[i] == "1" || parts[i].Equals("true", StringComparison.OrdinalIgnoreCase);
                    }
                    migrated = true;
                }
            }

            if (migrated)
                SaveIncludeFlagsPrefsImmediate();
        }

        private void SaveIncludeFlagsPrefsImmediate()
        {
            var bySmr = BuildItemsBySmr();
            var sb = new System.Text.StringBuilder();

            foreach (var kv in bySmr)
            {
                var key = GetBlendPrefsKeyForSmr(kv.Key);
                if (string.IsNullOrEmpty(key)) continue;
                key += "|IncludeFlags";

                sb.Clear();
                sb.Append(IncludeFlagsV3Prefix);
                var items = kv.Value;
                for (int i = 0; i < items.Count; i++)
                {
                    if (!items[i].IsIncluded)
                        sb.Append(items[i].Name).Append('\n');
                }
                EditorPrefs.SetString(key, sb.ToString());
            }
            includeFlagsDirty = false;
        }

        private Dictionary<SkinnedMeshRenderer, List<ShapeKeyItem>> BuildItemsBySmr()
        {
            var bySmr = new Dictionary<SkinnedMeshRenderer, List<ShapeKeyItem>>();
            foreach (var item in _model.Items)
            {
                var smr = item.OwnerSmr ?? _model.TargetSkinnedMesh;
                if (smr == null) continue;
                if (!bySmr.ContainsKey(smr)) bySmr[smr] = new List<ShapeKeyItem>();
                bySmr[smr].Add(item);
            }
            return bySmr;
        }

        // ─── Collapsed groups prefs ───────────────────────────────────────────

        private void LoadCollapsedGroupsPrefs()
        {
            collapsedGroups.Clear();
            var s = DenEmoProjectPrefs.GetString("DenEmo_GroupsCollapsed", "");
            if (string.IsNullOrEmpty(s)) return;
            foreach (var p in s.Split(new char[] { '\n', '\r', ',' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var k = p.Trim();
                if (k.Length > 0) collapsedGroups.Add(k);
            }
        }

        private void SaveCollapsedGroupsPrefs()
        {
            DenEmoProjectPrefs.SetString("DenEmo_GroupsCollapsed",
                collapsedGroups.Count == 0 ? "" : string.Join(",", collapsedGroups));
        }

        // ─── Snapshot（ユーザー手動スナップショット。一覧更新やモード切替では上書きしない） ──

        private const string SnapshotV2Prefix = "v2\n";

        // snapshotValues がどの対象メッシュのものか（InstanceID）。別アバターの値を復元しないために照合する
        private int _snapshotTargetId;

        private int CurrentTargetId()
            => _model.TargetSkinnedMesh != null ? _model.TargetSkinnedMesh.GetInstanceID() : 0;

        private static string MakeSnapshotKey(ShapeKeyItem item)
            => (item.SmrPath ?? "") + "\t" + item.Name;

        private void CreateSnapshot()
        {
            if (_model.Items.Count == 0) return;
            snapshotValues = new Dictionary<string, float>(_model.Items.Count, StringComparer.Ordinal);
            foreach (var item in _model.Items)
                snapshotValues[MakeSnapshotKey(item)] = item.Value;
            _snapshotTargetId = CurrentTargetId();
            SaveSnapshotPrefs();
        }

        private void SaveSnapshotPrefs()
        {
            if (snapshotValues == null || snapshotValues.Count == 0) return;
            var ic = System.Globalization.CultureInfo.InvariantCulture;
            var sb = new System.Text.StringBuilder();
            sb.Append(SnapshotV2Prefix);
            foreach (var kv in snapshotValues)
                sb.Append(kv.Key).Append('\t').Append(kv.Value.ToString(ic)).Append('\n');

            // 対象ごとに保存する。永続 ID が無い未保存シーンでは同一セッション内だけ保持する
            var gid = DenEmoProjectPrefs.ToGlobalIdString(_model.TargetSkinnedMesh);
            if (!string.IsNullOrEmpty(gid)) DenEmoProjectPrefs.SetString(PrefSnapshotPrefix + gid, sb.ToString());
            SessionState.SetString(PrefSnapshotPrefix + CurrentTargetId(), sb.ToString());
        }

        private const string PrefSnapshotPrefix = "DenEmo_Snapshot|";

        /// <summary>現在の対象のスナップショットがメモリ上に無ければ、保存済みのものを読み込む。</summary>
        private void EnsureSnapshotLoaded()
        {
            int targetId = CurrentTargetId();
            if (snapshotValues != null && _snapshotTargetId == targetId) return;
            snapshotValues    = null;
            _snapshotTargetId = targetId;
            if (targetId == 0) return;

            var gid = DenEmoProjectPrefs.ToGlobalIdString(_model.TargetSkinnedMesh);
            var s   = string.IsNullOrEmpty(gid) ? "" : DenEmoProjectPrefs.GetString(PrefSnapshotPrefix + gid);
            if (string.IsNullOrEmpty(s)) s = SessionState.GetString(PrefSnapshotPrefix + targetId, "");
            if (!s.StartsWith(SnapshotV2Prefix, StringComparison.Ordinal)) return;

            var ic = System.Globalization.CultureInfo.InvariantCulture;
            snapshotValues = new Dictionary<string, float>(StringComparer.Ordinal);
            foreach (var line in s.Substring(SnapshotV2Prefix.Length).Split(new[] { '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries))
            {
                int sep = line.LastIndexOf('\t');
                if (sep <= 0) continue;
                if (float.TryParse(line.Substring(sep + 1), System.Globalization.NumberStyles.Float, ic, out var f))
                    snapshotValues[line.Substring(0, sep)] = f;
            }
        }

        private void RestoreSnapshot()
        {
            EnsureSnapshotLoaded();
            if (snapshotValues == null || snapshotValues.Count == 0) return;

            var recordedSmrs = new HashSet<SkinnedMeshRenderer>();
            foreach (var item in _model.Items)
            {
                // 撮影後に追加されたメッシュ・シェイプは対象外（0 で上書きしない）
                if (!snapshotValues.TryGetValue(MakeSnapshotKey(item), out var val)) continue;

                var smr = item.OwnerSmr ?? _model.TargetSkinnedMesh;
                if (smr != null && recordedSmrs.Add(smr))
                    Undo.RecordObject(smr, "Restore Snapshot");

                item.Value = val;
                if (smr != null) smr.SetBlendShapeWeight(item.Index, val);
            }
            // Animation プレビューのキャッシュと SMR 実値がずれるため、次回サンプルで全トラックを再同期させる
            _animModeUI.Preview.ForceNextFullSample();
            SaveBlendValuesPrefs();
        }

        /// <summary>
        /// スナップショットとの差分判定を返す。シェイプキー名ベースで比較し、
        /// スナップショット未収録の新規シェイプは初期値 0 と比較する。
        /// スナップショット未作成時は null。
        /// </summary>
        private Func<ShapeKeyItem, bool> BuildSnapshotDiffChecker()
        {
            EnsureSnapshotLoaded();
            if (snapshotValues == null || snapshotValues.Count == 0) return null;

            return item =>
            {
                snapshotValues.TryGetValue(MakeSnapshotKey(item), out float baseVal);
                return !Mathf.Approximately(item.Value, baseVal);
            };
        }

        // ─── Animation モード突入時の元ウェイト控え（手動スナップショットと分離） ──

        private void CaptureAnimEntryWeights()
        {
            // Play Mode 中の値（Animator が動かした表情）を編集シーンへ書き戻さないよう、控えない
            _animEntryWeights = null;
            if (EditorApplication.isPlayingOrWillChangePlaymode) return;

            _animEntryWeights = new Dictionary<SkinnedMeshRenderer, float[]>();
            foreach (var smr in GetAllTargetMeshes())
            {
                if (smr == null || smr.sharedMesh == null) continue;
                int count = smr.sharedMesh.blendShapeCount;
                var weights = new float[count];
                for (int i = 0; i < count; i++)
                    weights[i] = smr.GetBlendShapeWeight(i);
                _animEntryWeights[smr] = weights;
            }
        }

        private void RestoreAnimEntryWeights()
        {
            if (_animEntryWeights == null) return;
            foreach (var kv in _animEntryWeights)
            {
                var smr = kv.Key;
                if (smr == null || smr.sharedMesh == null || kv.Value == null) continue;
                int count = Mathf.Min(kv.Value.Length, smr.sharedMesh.blendShapeCount);
                for (int i = 0; i < count; i++)
                    smr.SetBlendShapeWeight(i, kv.Value[i]);
            }
            _animEntryWeights = null;
            _model.SyncValuesFromMesh();
        }

        /// <summary>Animation モード突入時の通常ウェイトを返す。控えが無い場合や Play Mode 中は null。</summary>
        private float? GetAnimBaseWeight(ShapeKeyItem item)
        {
            if (item == null || EditorApplication.isPlayingOrWillChangePlaymode) return null;
            if (_animEntryWeights == null) return null;
            var smr = item.OwnerSmr ?? _model.TargetSkinnedMesh;
            if (smr == null || !_animEntryWeights.TryGetValue(smr, out var weights) || weights == null)
                return null;
            if (item.Index < 0 || item.Index >= weights.Length) return null;
            return weights[item.Index];
        }

        // ─── Target mesh persistence (GlobalObjectId + SessionState fallback) ──

        private const string PrefMainTargetGid        = "DenEmo_LastTargetGlobalId";
        private const string PrefAddTargetsGids       = "DenEmo_AdditionalTargetGlobalIds";
        private const string SessionMainTargetIdKey   = "DenEmo_Session_MainTargetInstanceId";
        private const string SessionAddTargetIdsKey   = "DenEmo_Session_AddTargetInstanceIds";
        private const string SessionTimelineClipKey   = "DenEmo_Session_TimelineClipGuid";
        private const string SessionTimelineTimeKey   = "DenEmo_Session_TimelineTime";
        private const string SessionTimelineLoopKey   = "DenEmo_Session_TimelineLoop";
        private const string SessionTimelineLengthKey = "DenEmo_Session_TimelineLength";

        private static SkinnedMeshRenderer ResolveSmrFromGlobalId(string gidStr)
        {
            if (string.IsNullOrEmpty(gidStr)) return null;
            if (!GlobalObjectId.TryParse(gidStr, out var gid) || gid.identifierType == 0) return null;
            return GlobalObjectId.GlobalObjectIdentifierToObjectSlow(gid) as SkinnedMeshRenderer;
        }

        /// <summary>
        /// 対象メッシュを保存する。Play Mode 中の変更は保存せず、終了後に編集時の対象へ戻す。
        /// シーン未読込などで対象が無いだけのときは、保存済みの対象を消さない（✕ で外したときのみ空にする）。
        /// </summary>
        private void SaveTargetPrefs()
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode) return;
            var main = _model.TargetSkinnedMesh;
            if (main == null && !_hasManuallyCleared) return;

            DenEmoProjectPrefs.SetString(PrefMainTargetGid, DenEmoProjectPrefs.ToGlobalIdString(main));
            SessionState.SetInt(SessionMainTargetIdKey, main != null ? main.GetInstanceID() : 0);

            var gids = new List<string>();
            var sessionIds = new List<string>();
            foreach (var smr in _additionalTargets)
            {
                if (smr == null) continue;
                var g = DenEmoProjectPrefs.ToGlobalIdString(smr);
                if (!string.IsNullOrEmpty(g)) gids.Add(g);
                sessionIds.Add(smr.GetInstanceID().ToString());
            }
            DenEmoProjectPrefs.SetString(PrefAddTargetsGids, string.Join("\n", gids));
            SessionState.SetString(SessionAddTargetIdsKey, string.Join(",", sessionIds));
        }

        /// <summary>保存済みのメイン対象を解決する。シーン未読込などで見つからなければ null。</summary>
        private static SkinnedMeshRenderer ResolveSavedMainTarget()
        {
            var main = ResolveSmrFromGlobalId(DenEmoProjectPrefs.GetString(PrefMainTargetGid, ""));
            if (main != null) return main;
            // 未保存シーン用フォールバック（同一 Unity セッション内限定）
            int sessionId = SessionState.GetInt(SessionMainTargetIdKey, 0);
            return sessionId != 0 ? EditorUtility.InstanceIDToObject(sessionId) as SkinnedMeshRenderer : null;
        }

        private void LoadAdditionalTargets()
        {
            _additionalTargets.Clear();
            var lineSep = new[] { '\n', '\r' };
            foreach (var line in DenEmoProjectPrefs.GetString(PrefAddTargetsGids, "").Split(lineSep, StringSplitOptions.RemoveEmptyEntries))
            {
                var smr = ResolveSmrFromGlobalId(line);
                if (smr != null && !_additionalTargets.Contains(smr)) _additionalTargets.Add(smr);
            }
            // 未保存シーンのメッシュは永続 ID を持たないため、同一セッション内の InstanceID で補う
            foreach (var part in SessionState.GetString(SessionAddTargetIdsKey, "").Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (!int.TryParse(part, out int id)) continue;
                var smr = EditorUtility.InstanceIDToObject(id) as SkinnedMeshRenderer;
                if (smr != null && !_additionalTargets.Contains(smr)) _additionalTargets.Add(smr);
            }
        }

        private void LoadTargetPrefs()
        {
            LoadAdditionalTargets();
            var main = ResolveSavedMainTarget();
            if (main == null) return;
            _model.SetTarget(main);
            RefreshListAndCache();
        }

        // ─── Timeline session state（ドメインリロードを跨いで現在時刻・ループ・長さを保持） ──

        private void SaveTimelineSessionState()
        {
            var clip = _animModeUI?.ClipModel?.Clip;
            if (clip == null)
            {
                SessionState.SetString(SessionTimelineClipKey, "");
                return;
            }
            SessionState.SetString(SessionTimelineClipKey, DenEmoProjectPrefs.ToGlobalIdString(clip));
            SessionState.SetFloat(SessionTimelineTimeKey, _animModeUI.ClipModel.CurrentTime);
            SessionState.SetBool(SessionTimelineLoopKey, _animModeUI.ClipModel.SmoothLoopEnabled);
            SessionState.SetFloat(SessionTimelineLengthKey, _animModeUI.ClipModel.ClipLength);
        }

        private void RestoreTimelineSessionState(AnimationClip clip)
        {
            var clipId = DenEmoProjectPrefs.ToGlobalIdString(clip);
            if (string.IsNullOrEmpty(clipId)) return;
            if (SessionState.GetString(SessionTimelineClipKey, "") != clipId) return;

            var m = _animModeUI.ClipModel;
            float savedLen = SessionState.GetFloat(SessionTimelineLengthKey, 0f);
            if (savedLen > 0f) m.ClipLength = savedLen;

            m.SmoothLoopEnabled = SessionState.GetBool(SessionTimelineLoopKey, false);

            float savedTime = SessionState.GetFloat(SessionTimelineTimeKey, 0f);
            m.CurrentTime = Mathf.Clamp(savedTime, 0f, m.ClipLength);
        }
    }
}
