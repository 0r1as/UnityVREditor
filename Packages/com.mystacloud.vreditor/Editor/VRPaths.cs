using System.IO;
using UnityEditor;

namespace MystaCloud.VREditor
{
    /// <summary>
    /// Where the VR Editor's files are. It may be imported anywhere (an Asset Store import under Assets/,
    /// an embedded or git package under Packages/), so everything is found relative to our assembly
    /// definition, by its GUID, which stays the same wherever the folder ends up.
    /// </summary>
    static class VRPaths
    {
        const string k_AsmdefGuid = "c03f18822b72f6cc49c80fe06422d32a"; // MystaCloud.VREditor.Editor.asmdef

        static string s_Root;

        /// <summary>Project-relative root folder, e.g. "Assets/MystaCloud/VR Scene Editor" or "Packages/com.mystacloud.vreditor".</summary>
        public static string Root
        {
            get
            {
                if (s_Root != null) return s_Root;
                string asmdef = AssetDatabase.GUIDToAssetPath(k_AsmdefGuid);
                if (string.IsNullOrEmpty(asmdef))
                {
                    VRLog.Error("Could not find MystaCloud.VREditor.Editor.asmdef; was its .meta file changed?");
                    return s_Root = "Packages/com.mystacloud.vreditor";
                }
                // <root>/Editor/MystaCloud.VREditor.Editor.asmdef
                s_Root = Path.GetDirectoryName(Path.GetDirectoryName(asmdef)).Replace('\\', '/');
                return s_Root;
            }
        }

        /// <summary>Project-relative path of a file in our folder, for AssetDatabase.</summary>
        public static string Asset(string relative) => Root + "/" + relative;

        /// <summary>Absolute file-system path (packages may live outside the project, e.g. in Library/PackageCache).</summary>
        public static string Full(string relative)
        {
            string root = Root;
            if (root.StartsWith("Packages/"))
            {
                var info = UnityEditor.PackageManager.PackageInfo.FindForAssetPath(root);
                if (info != null) root = info.resolvedPath;
            }
            return Path.GetFullPath(Path.Combine(root, relative));
        }
    }
}
