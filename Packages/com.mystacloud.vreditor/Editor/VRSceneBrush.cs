using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace MystaCloud.VREditor
{
    /// <summary>
    /// The brushes of the Tools panel, on the right hand: hold the trigger and sweep where you point.
    /// Prefab brush: scatters instances of a prefab on the surface (random turn and size), or erases them.
    /// Terrain brush: raise, lower, smooth, flatten, or paint a terrain layer. One undo step per stroke.
    /// The right grip (not on a panel) turns the brush off.
    /// </summary>
    sealed class VRSceneBrush : IDisposable
    {
        const float k_MaxDistance = 1000f;
        const float k_RaiseMetresPerSecond = 2f;   // at full strength, middle of the brush
        const float k_BlendPerSecond = 6f;         // smooth / flatten / paint speed at full strength

        readonly VRPicking m_Picking;
        readonly System.Random m_Random = new System.Random();

        bool m_Stroke;
        int m_UndoGroup;
        string m_UndoName;
        bool m_Dabbed;
        Vector3 m_LastDab;
        readonly List<Vector3> m_Placed = new List<Vector3>();
        GameObject m_Container;
        List<GameObject> m_EraseCandidates;
        float m_FlattenHeight;
        readonly HashSet<Object> m_Recorded = new HashSet<Object>();

        /// <summary>The brush has the right hand this frame (its trigger paints, its grip ends the brush).</summary>
        public bool OwnsRight { get; private set; }
        public bool HasHit { get; private set; }
        /// <summary>The brush can work where it points (a terrain for the terrain brush).</summary>
        public bool CanPaint { get; private set; }
        public Vector3 RayStart { get; private set; }
        public Vector3 Point { get; private set; }
        public Vector3 Normal { get; private set; }
        public float Radius => VRToolSettings.Mode == VRToolMode.Terrain ? VRToolSettings.TerrainRadius : VRToolSettings.BrushRadius;
        public bool Erasing => VRToolSettings.Mode == VRToolMode.PrefabBrush && VRToolSettings.BrushErase
                               || VRToolSettings.Mode == VRToolMode.Terrain && VRToolSettings.TerrainTool == VRTerrainTool.Lower;

        /// <summary>Something to tell the user (shown in VR).</summary>
        public event Action<string> Message;

        public VRSceneBrush(VRPicking picking)
        {
            m_Picking = picking;
            Undo.undoRedoPerformed += OnUndoRedo;
        }

        public void Dispose()
        {
            EndStroke();
            Undo.undoRedoPerformed -= OnUndoRedo;
        }

        void OnUndoRedo()
        {
            // Undone mid-stroke: stop; the next pull starts a new step.
            m_Stroke = false;
            m_Recorded.Clear();
        }

        /// <param name="rightAvailable">The right hand isn't on a panel, the map, or busy with something else.</param>
        /// <returns>Whether the brush has the right hand this frame.</returns>
        public bool Update(float dt, VRInput input, VRCameraRig rig, bool rightAvailable)
        {
            OwnsRight = HasHit = CanPaint = false;
            var hand = input.Hands[(int)Hand.Right];
            if (VRToolSettings.Mode == VRToolMode.None || !rightAvailable || !hand.PoseValid)
            {
                EndStroke();
                return false;
            }
            OwnsRight = true;

            if (hand.Grab.Pressed)
            {
                EndStroke();
                VRToolSettings.Mode = VRToolMode.None;
                input.Pulse(Hand.Right, 0.02f, 0.3f);
                VRLog.Info("Brush off");
                return true;
            }

            Matrix4x4 pose = rig.TrackingToWorld(hand.TrackingPose);
            var ray = new Ray(pose.GetColumn(3), ((Vector3)pose.GetColumn(2)).normalized);
            RayStart = ray.origin;
            if (m_Picking.Raycast(ray, k_MaxDistance, out var hit, IsIgnored))
            {
                HasHit = true;
                Point = hit.Point;
                Normal = hit.Normal.sqrMagnitude > 1e-6f ? hit.Normal.normalized : Vector3.up;
                CanPaint = VRToolSettings.Mode == VRToolMode.PrefabBrush || TerrainOf(hit.Object) != null;
            }
            else
            {
                Point = ray.GetPoint(3f);
                Normal = Vector3.up;
            }

            if (!hand.Select.Held || !HasHit)
            {
                EndStroke();
                return true;
            }
            if (!m_Stroke && !BeginStroke()) return true;
            if (!CanPaint) return true;

            if (VRToolSettings.Mode == VRToolMode.PrefabBrush)
            {
                if (VRToolSettings.BrushErase) Erase(Point, Normal);
                else if (!m_Dabbed || (Point - m_LastDab).magnitude >= Mathf.Max(0.02f, VRToolSettings.BrushSpacing))
                {
                    Dab(Point, Normal);
                    if (m_Dabbed) input.Pulse(Hand.Right, 0.004f, 0.15f);
                }
            }
            else Sculpt(hit.Object, Point, dt);
            return true;
        }

        bool IsIgnored(Transform t) => m_Container != null && t.IsChildOf(m_Container.transform);

        // --- Strokes: one undo step each

        bool BeginStroke()
        {
            if (VRToolSettings.Mode == VRToolMode.PrefabBrush && VRToolSettings.BrushPrefab == null)
            {
                Message?.Invoke("Choose a prefab for the brush first: in the Tools panel (Prefab), or point at one in the Project panel and pull the trigger while the brush is on.");
                VRToolSettings.Mode = VRToolMode.None;
                return false;
            }
            Undo.IncrementCurrentGroup();
            m_UndoGroup = Undo.GetCurrentGroup();
            m_UndoName = VRToolSettings.Mode == VRToolMode.PrefabBrush
                ? (VRToolSettings.BrushErase ? "VR Erase " : "VR Paint ") + VRToolSettings.BrushPrefab.name
                : "VR Terrain " + VRToolSettings.TerrainTool;
            Undo.SetCurrentGroupName(m_UndoName);
            m_Stroke = true;
            m_Dabbed = false;
            m_Placed.Clear();
            m_Recorded.Clear();
            m_EraseCandidates = null;
            m_FlattenHeight = Point.y;
            return true;
        }

        /// <summary>Finishes a stroke in progress (its undo step), e.g. before the scene closes.</summary>
        public void EndStroke()
        {
            if (!m_Stroke) return;
            m_Stroke = false;
            m_Recorded.Clear();
            m_EraseCandidates = null;
            Undo.FlushUndoRecordObjects();
            Undo.CollapseUndoOperations(m_UndoGroup);
            Undo.IncrementCurrentGroup();
        }

        // --- Prefab brush

        void Dab(Vector3 point, Vector3 normal)
        {
            var prefab = VRToolSettings.BrushPrefab;
            var scene = SceneManager.GetActiveScene();
            if (prefab == null || !scene.IsValid() || !scene.isLoaded) return;
            m_Dabbed = true;
            m_LastDab = point;

            float radius = VRToolSettings.BrushRadius;
            int count = VRToolSettings.BrushCount;
            // Instances of one stroke keep some room between them.
            float minGap = radius / Mathf.Sqrt(count) * 0.6f;
            Vector3 t1 = Vector3.Cross(normal, Mathf.Abs(normal.y) < 0.9f ? Vector3.up : Vector3.forward).normalized;
            Vector3 t2 = Vector3.Cross(normal, t1);
            for (int i = 0; i < count; i++)
            {
                // A random spot in the brush (the middle one exactly where you point if there's just one).
                float r = count == 1 ? 0f : radius * Mathf.Sqrt(Random01()), a = Random01() * Mathf.PI * 2f;
                Vector3 spot = point + (t1 * Mathf.Cos(a) + t2 * Mathf.Sin(a)) * r;
                float lift = radius + 1f;
                if (!m_Picking.Raycast(new Ray(spot + normal * lift, -normal), lift * 2f, out var hit, IsIgnored)) continue;
                if (m_Placed.Any(p => (p - hit.Point).sqrMagnitude < minGap * minGap)) continue;
                Place(prefab, scene, hit.Point, hit.Normal.sqrMagnitude > 1e-6f ? hit.Normal.normalized : normal);
                m_Placed.Add(hit.Point);
            }
        }

        void Place(GameObject prefab, Scene scene, Vector3 point, Vector3 normal)
        {
            var container = Container(prefab, scene);
            var go = PrefabUtility.InstantiatePrefab(prefab, container.transform) as GameObject;
            if (go == null) return;
            Undo.RegisterCreatedObjectUndo(go, m_UndoName);
            var t = go.transform;
            Quaternion up = VRToolSettings.BrushAlign ? Quaternion.FromToRotation(Vector3.up, normal) : Quaternion.identity;
            float yaw = VRToolSettings.BrushRandomYaw ? Random01() * 360f : 0f;
            float min = VRToolSettings.BrushScaleMin, max = Mathf.Max(min, VRToolSettings.BrushScaleMax);
            t.rotation = up * Quaternion.Euler(0f, yaw, 0f) * prefab.transform.rotation;
            t.localScale = prefab.transform.localScale * Mathf.Lerp(min, max, Random01());
            t.position = point;
            // Resting on the surface: its lowest point (along the normal) on it.
            Vector3 n = VRToolSettings.BrushAlign ? normal : Vector3.up;
            bool any = false;
            float lowest = 0f;
            foreach (var r in go.GetComponentsInChildren<Renderer>())
            {
                if (!r.enabled || r is ParticleSystemRenderer) continue;
                var b = r.bounds;
                for (int c = 0; c < 8; c++)
                {
                    float d = Vector3.Dot(VRPicking.Corner(b, c), n);
                    if (!any || d < lowest) { lowest = d; any = true; }
                }
            }
            if (any) t.position += n * (Vector3.Dot(point, n) - lowest);
        }

        /// <summary>"Rock (Painted)" at the root of the scene: painted instances go in it, so the Hierarchy stays tidy.</summary>
        GameObject Container(GameObject prefab, Scene scene)
        {
            string name = $"{prefab.name} (Painted)";
            if (m_Container != null && m_Container.scene == scene && m_Container.name == name) return m_Container;
            m_Container = scene.GetRootGameObjects().FirstOrDefault(g => g.name == name);
            if (m_Container == null)
            {
                m_Container = new GameObject(name);
                SceneManager.MoveGameObjectToScene(m_Container, scene);
                Undo.RegisterCreatedObjectUndo(m_Container, m_UndoName);
            }
            return m_Container;
        }

        void Erase(Vector3 point, Vector3 normal)
        {
            var prefab = VRToolSettings.BrushPrefab;
            if (prefab == null) return;
            if (m_EraseCandidates == null)
            {
                m_EraseCandidates = new List<GameObject>();
                for (int i = 0; i < SceneManager.sceneCount; i++)
                {
                    var scene = SceneManager.GetSceneAt(i);
                    if (scene.isLoaded) m_EraseCandidates.AddRange(PrefabUtility.FindAllInstancesOfPrefab(prefab, scene));
                }
            }
            float r2 = VRToolSettings.BrushRadius * VRToolSettings.BrushRadius;
            for (int i = m_EraseCandidates.Count - 1; i >= 0; i--)
            {
                var go = m_EraseCandidates[i];
                if (go == null) { m_EraseCandidates.RemoveAt(i); continue; }
                // Measured along the surface (an instance's pivot may sit above or below the point).
                Vector3 d = go.transform.position - point;
                d -= normal * Vector3.Dot(d, normal);
                if (d.sqrMagnitude > r2) continue;
                // Only whole instances that aren't part of another prefab.
                if (!PrefabUtility.IsOutermostPrefabInstanceRoot(go)) continue;
                m_EraseCandidates.RemoveAt(i);
                Undo.DestroyObjectImmediate(go);
            }
        }

        float Random01() => (float)m_Random.NextDouble();

        // --- Terrain brush

#if VRE_TERRAIN
        static Terrain TerrainOf(GameObject go) => go != null ? go.GetComponent<Terrain>() : null;

        void Sculpt(GameObject hitObject, Vector3 point, float dt)
        {
            var terrain = TerrainOf(hitObject);
            if (terrain == null || terrain.terrainData == null || dt <= 0f) return;
            var data = terrain.terrainData;
            float strength = VRToolSettings.TerrainStrength;
            var tool = VRToolSettings.TerrainTool;
            if (tool == VRTerrainTool.Paint) PaintLayer(terrain, data, point, strength * dt);
            else ChangeHeights(terrain, data, tool, point, strength * dt);
        }

        // The brush's area in a grid over the terrain (heightmap samples or alphamap texels).
        static bool Region(Terrain terrain, Vector3 point, float radius, int resolution, bool samplesOnCorners,
            out int x0, out int z0, out int w, out int h, out float cx, out float cz, out float rx, out float rz)
        {
            var size = terrain.terrainData.size;
            Vector3 local = point - terrain.GetPosition();
            float cells = samplesOnCorners ? resolution - 1 : resolution;
            cx = local.x / size.x * cells - (samplesOnCorners ? 0f : 0.5f);
            cz = local.z / size.z * cells - (samplesOnCorners ? 0f : 0.5f);
            rx = Mathf.Max(0.5f, radius / size.x * cells);
            rz = Mathf.Max(0.5f, radius / size.z * cells);
            x0 = Mathf.Clamp(Mathf.FloorToInt(cx - rx), 0, resolution - 1);
            z0 = Mathf.Clamp(Mathf.FloorToInt(cz - rz), 0, resolution - 1);
            int x1 = Mathf.Clamp(Mathf.CeilToInt(cx + rx), 0, resolution - 1);
            int z1 = Mathf.Clamp(Mathf.CeilToInt(cz + rz), 0, resolution - 1);
            w = x1 - x0 + 1;
            h = z1 - z0 + 1;
            return w > 0 && h > 0;
        }

        // Soft round brush: 1 in the middle, 0 at the edge.
        static float Falloff(float dx, float dz)
        {
            float d = Mathf.Sqrt(dx * dx + dz * dz);
            return d >= 1f ? 0f : 0.5f * (1f + Mathf.Cos(Mathf.PI * d));
        }

        void Record(Object o)
        {
            if (o == null || !m_Recorded.Add(o)) return;
            Undo.RegisterCompleteObjectUndo(o, m_UndoName);
        }

        void ChangeHeights(Terrain terrain, TerrainData data, VRTerrainTool tool, Vector3 point, float amount)
        {
            int res = data.heightmapResolution;
            if (!Region(terrain, point, VRToolSettings.TerrainRadius, res, true, out int x0, out int z0, out int w, out int h, out float cx, out float cz, out float rx, out float rz)) return;
            Record(data);
            float[,] heights = data.GetHeights(x0, z0, w, h);
            float[,] before = tool == VRTerrainTool.Smooth ? (float[,])heights.Clone() : null;
            float height = data.size.y;
            float flatten = Mathf.Clamp01((m_FlattenHeight - terrain.GetPosition().y) / height);
            for (int z = 0; z < h; z++)
                for (int x = 0; x < w; x++)
                {
                    float f = Falloff((x0 + x - cx) / rx, (z0 + z - cz) / rz);
                    if (f <= 0f) continue;
                    float v = heights[z, x];
                    switch (tool)
                    {
                        case VRTerrainTool.Raise: v += f * amount * k_RaiseMetresPerSecond / height; break;
                        case VRTerrainTool.Lower: v -= f * amount * k_RaiseMetresPerSecond / height; break;
                        case VRTerrainTool.Flatten: v = Mathf.Lerp(v, flatten, Mathf.Clamp01(f * amount * k_BlendPerSecond)); break;
                        case VRTerrainTool.Smooth:
                            float sum = 0f;
                            int n = 0;
                            for (int dz = -1; dz <= 1; dz++)
                                for (int dx = -1; dx <= 1; dx++)
                                {
                                    int sx = x + dx, sz = z + dz;
                                    if (sx < 0 || sz < 0 || sx >= w || sz >= h) continue;
                                    sum += before[sz, sx];
                                    n++;
                                }
                            v = Mathf.Lerp(v, sum / n, Mathf.Clamp01(f * amount * k_BlendPerSecond));
                            break;
                    }
                    heights[z, x] = Mathf.Clamp01(v);
                }
            data.SetHeights(x0, z0, heights);
        }

        void PaintLayer(Terrain terrain, TerrainData data, Vector3 point, float amount)
        {
            int layers = data.alphamapLayers;
            if (layers == 0 || data.terrainLayers == null || data.terrainLayers.Length == 0)
            {
                if (m_Recorded.Count == 0)
                {
                    m_Recorded.Add(data); // say it once per stroke
                    Message?.Invoke($"{terrain.name} has no layers to paint yet. Add Terrain Layers to it on the desktop (Paint Texture in its Terrain settings).");
                }
                return;
            }
            int layer = Mathf.Clamp(VRToolSettings.TerrainLayer, 0, layers - 1);
            int res = data.alphamapResolution;
            if (!Region(terrain, point, VRToolSettings.TerrainRadius, res, false, out int x0, out int z0, out int w, out int h, out float cx, out float cz, out float rx, out float rz)) return;
            if (m_Recorded.Add(data)) Undo.RegisterCompleteObjectUndo(data.alphamapTextures.Cast<Object>().Append(data).ToArray(), m_UndoName);
            float[,,] maps = data.GetAlphamaps(x0, z0, w, h);
            for (int z = 0; z < h; z++)
                for (int x = 0; x < w; x++)
                {
                    float f = Falloff((x0 + x - cx) / rx, (z0 + z - cz) / rz);
                    if (f <= 0f) continue;
                    float old = maps[z, x, layer];
                    float now = Mathf.Min(1f, old + f * amount * k_BlendPerSecond * 0.5f);
                    float rest = 1f - old;
                    float scale = rest > 1e-5f ? (1f - now) / rest : 0f;
                    for (int l = 0; l < layers; l++)
                        maps[z, x, l] = l == layer ? now : maps[z, x, l] * scale;
                }
            data.SetAlphamaps(x0, z0, maps);
        }
#else
        static Object TerrainOf(GameObject go) => null;
        void Sculpt(GameObject hitObject, Vector3 point, float dt) { }
#endif
    }
}
