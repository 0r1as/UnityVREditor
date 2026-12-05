using UnityEditor;

namespace MystaCloud.VREditor
{
    static class VREditorMenu
    {
        [MenuItem("VR Editor/Start", priority = 0)]
        static void Start() => VREditorSession.Start();

        [MenuItem("VR Editor/Start", true)]
        static bool CanStart() => !VREditorSession.IsRunning && !EditorApplication.isPlayingOrWillChangePlaymode;

        [MenuItem("VR Editor/Stop", priority = 1)]
        static void Stop()
        {
            VREditorLauncher.CancelAutoStart();
            VREditorSession.Stop();
        }

        [MenuItem("VR Editor/Stop", true)]
        static bool CanStop() => VREditorSession.IsRunning;
    }
}
