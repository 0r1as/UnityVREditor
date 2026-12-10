using System;
using UnityEditor;
using UnityEngine;

namespace MystaCloud.VREditor
{
    enum VRToolMode { None, PrefabBrush, Terrain }
    enum VRTerrainTool { Raise, Lower, Smooth, Flatten, Paint }

    /// <summary>
    /// Settings of the Tools panel: snapping while grabbing, the prefab brush and the terrain brush.
    /// Kept per user in EditorPrefs; the active brush mode itself is not kept (always off at start).
    /// </summary>
    static class VRToolSettings
    {
        const string k_Prefix = "MystaCloud.VREditor.Tools.";

        /// <summary>A brush is active: the right trigger paints instead of selecting.</summary>
        public static VRToolMode Mode = VRToolMode.None;

        // --- Snapping while grabbing (one hand)
        public static bool SurfaceSnap { get => GetBool("SurfaceSnap", false); set => SetBool("SurfaceSnap", value); }
        public static bool AlignToSurface { get => GetBool("AlignToSurface", false); set => SetBool("AlignToSurface", value); }
        public static bool GridSnap { get => GetBool("GridSnap", false); set => SetBool("GridSnap", value); }
        public static float GridSize { get => GetFloat("GridSize", 0.25f, 0.001f, 1000f); set => SetFloat("GridSize", value); }
        public static bool RotationSnap { get => GetBool("RotationSnap", false); set => SetBool("RotationSnap", value); }
        public static float RotationStep { get => GetFloat("RotationStep", 15f, 0.1f, 180f); set => SetFloat("RotationStep", value); }

        // --- Prefab brush
        public static GameObject BrushPrefab
        {
            get
            {
                string guid = EditorPrefs.GetString(k_Prefix + "BrushPrefab", "");
                if (string.IsNullOrEmpty(guid)) return null;
                return AssetDatabase.LoadAssetAtPath<GameObject>(AssetDatabase.GUIDToAssetPath(guid));
            }
            set
            {
                string path = value != null ? AssetDatabase.GetAssetPath(value) : "";
                EditorPrefs.SetString(k_Prefix + "BrushPrefab", string.IsNullOrEmpty(path) ? "" : AssetDatabase.AssetPathToGUID(path));
                Changed?.Invoke();
            }
        }
        public static bool BrushErase { get => GetBool("BrushErase", false); set => SetBool("BrushErase", value); }
        public static float BrushRadius { get => GetFloat("BrushRadius", 1.5f, 0.05f, 100f); set => SetFloat("BrushRadius", value); }
        public static int BrushCount { get => Mathf.RoundToInt(GetFloat("BrushCount", 3f, 1f, 50f)); set => SetFloat("BrushCount", value); }
        public static float BrushSpacing { get => GetFloat("BrushSpacing", 1f, 0.01f, 100f); set => SetFloat("BrushSpacing", value); }
        public static bool BrushRandomYaw { get => GetBool("BrushRandomYaw", true); set => SetBool("BrushRandomYaw", value); }
        public static bool BrushAlign { get => GetBool("BrushAlign", false); set => SetBool("BrushAlign", value); }
        public static float BrushScaleMin { get => GetFloat("BrushScaleMin", 0.8f, 0.01f, 100f); set => SetFloat("BrushScaleMin", value); }
        public static float BrushScaleMax { get => GetFloat("BrushScaleMax", 1.2f, 0.01f, 100f); set => SetFloat("BrushScaleMax", value); }

        // --- Terrain brush
        public static VRTerrainTool TerrainTool { get => (VRTerrainTool)Mathf.RoundToInt(GetFloat("TerrainTool", 0f, 0f, 4f)); set => SetFloat("TerrainTool", (int)value); }
        public static float TerrainRadius { get => GetFloat("TerrainRadius", 3f, 0.1f, 500f); set => SetFloat("TerrainRadius", value); }
        public static float TerrainStrength { get => GetFloat("TerrainStrength", 0.5f, 0.01f, 1f); set => SetFloat("TerrainStrength", value); }
        public static int TerrainLayer { get => Mathf.RoundToInt(GetFloat("TerrainLayer", 0f, 0f, 255f)); set => SetFloat("TerrainLayer", value); }

        /// <summary>Raised when a setting changes (the Tools panel refreshes).</summary>
        public static event Action Changed;

        static bool GetBool(string key, bool fallback) => EditorPrefs.GetBool(k_Prefix + key, fallback);

        static void SetBool(string key, bool value)
        {
            EditorPrefs.SetBool(k_Prefix + key, value);
            Changed?.Invoke();
        }

        static float GetFloat(string key, float fallback, float min, float max) => Mathf.Clamp(EditorPrefs.GetFloat(k_Prefix + key, fallback), min, max);

        static void SetFloat(string key, float value)
        {
            EditorPrefs.SetFloat(k_Prefix + key, value);
            Changed?.Invoke();
        }
    }
}
