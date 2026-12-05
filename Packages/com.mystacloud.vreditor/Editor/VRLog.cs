using UnityEngine;

namespace MystaCloud.VREditor
{
    static class VRLog
    {
        const string k_Prefix = "[VREditor] ";

        public static void Info(string msg) => Debug.Log(k_Prefix + msg);
        public static void Warn(string msg) => Debug.LogWarning(k_Prefix + msg);
        public static void Error(string msg) => Debug.LogError(k_Prefix + msg);
    }
}
