// Development only (test project, not part of the package): when files in the VR Editor package change on disk,
// refresh the AssetDatabase even if Unity isn't the focused window (Unity only checks on focus). Scripts then
// recompile and the VR Editor starts again by itself after the reload.
using System.IO;
using UnityEditor;
using UnityEngine;

[InitializeOnLoad]
static class DevAutoRefresh
{
    const double k_Quiet = 1.0; // seconds without changes before refreshing (an edit may touch several files)
    static FileSystemWatcher s_Watcher;
    static volatile bool s_Changed;
    static double s_LastChange;

    static DevAutoRefresh()
    {
        string dir = Path.GetFullPath("Packages/com.mystacloud.vreditor");
        if (!Directory.Exists(dir)) return;
        s_Watcher = new FileSystemWatcher(dir) { IncludeSubdirectories = true, NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName };
        FileSystemEventHandler on = (_, e) =>
        {
            if (e.FullPath.Contains("/Native/") || e.FullPath.Contains("/.")) return;
            s_Changed = true;
        };
        s_Watcher.Changed += on;
        s_Watcher.Created += on;
        s_Watcher.Deleted += on;
        s_Watcher.Renamed += (_, e) => s_Changed = true;
        s_Watcher.EnableRaisingEvents = true;
        AssemblyReloadEvents.beforeAssemblyReload += () => s_Watcher?.Dispose();
        EditorApplication.update += Tick;
    }

    static void Tick()
    {
        double now = EditorApplication.timeSinceStartup;
        if (s_Changed) { s_Changed = false; s_LastChange = now; return; }
        if (s_LastChange <= 0 || now - s_LastChange < k_Quiet) return;
        if (EditorApplication.isCompiling || EditorApplication.isUpdating || EditorApplication.isPlayingOrWillChangePlaymode) return;
        s_LastChange = 0;
        Debug.Log("[DevAutoRefresh] Package files changed: refreshing");
        AssetDatabase.Refresh();
    }
}
