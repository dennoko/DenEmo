using UnityEditor;
using UnityEngine;
using System.IO;

public static class DenEmoProjectPrefs
{
    // Use absolute project path (Assets folder path) as project key to scope prefs per project.
    // Application.dataPath はセッション中不変なので、アクセスごとの GetFullPath + 文字列連結を避けて一度だけ解決する。
    public static readonly string ProjectKey =
        Path.GetFullPath(Application.dataPath).Replace('\\', '/');

    static string Scoped(string key) => $"DenEmo|{ProjectKey}|{key}";

    public static bool HasKey(string key) => EditorPrefs.HasKey(Scoped(key));
    public static void DeleteKey(string key) => EditorPrefs.DeleteKey(Scoped(key));

    public static void SetString(string key, string value) => EditorPrefs.SetString(Scoped(key), value);
    public static string GetString(string key, string defaultValue = "") => EditorPrefs.GetString(Scoped(key), defaultValue);

    public static void SetInt(string key, int value) => EditorPrefs.SetInt(Scoped(key), value);
    public static int GetInt(string key, int defaultValue = 0) => EditorPrefs.GetInt(Scoped(key), defaultValue);

    public static void SetBool(string key, bool value) => EditorPrefs.SetBool(Scoped(key), value);
    public static bool GetBool(string key, bool defaultValue = false) => EditorPrefs.GetBool(Scoped(key), defaultValue);

    /// <summary>
    /// アセット参照を GlobalObjectId で保存する。GUID はファイル単位のため、
    /// 複数クリップを含む FBX ではサブアセットを区別できない。
    /// </summary>
    public static void SetClip(string key, AnimationClip clip) => SetString(key, ToGlobalIdString(clip));

    /// <summary>SetClip で保存したクリップを読み込む（旧バージョンの GUID 形式にも対応）。</summary>
    public static AnimationClip GetClip(string key)
    {
        var s = GetString(key);
        if (string.IsNullOrEmpty(s)) return null;
        if (GlobalObjectId.TryParse(s, out var gid))
            return GlobalObjectId.GlobalObjectIdentifierToObjectSlow(gid) as AnimationClip;
        var path = AssetDatabase.GUIDToAssetPath(s);
        return string.IsNullOrEmpty(path) ? null : AssetDatabase.LoadAssetAtPath<AnimationClip>(path);
    }

    /// <summary>永続 ID の文字列。未保存シーンのオブジェクト等、ID を確定できない場合は空文字。</summary>
    public static string ToGlobalIdString(Object obj)
    {
        if (obj == null) return "";
        var gid = GlobalObjectId.GetGlobalObjectIdSlow(obj);
        return gid.identifierType == 0 || gid.targetObjectId == 0 || gid.assetGUID.Empty() ? "" : gid.ToString();
    }
}
