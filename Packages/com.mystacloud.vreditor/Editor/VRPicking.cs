using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEditor;
using UnityEngine;

namespace MystaCloud.VREditor
{
    struct PickHit
    {
        public GameObject Object;
        public Vector3 Point;
        public Vector3 Normal;
        public float Distance;
    }

    /// <summary>
    /// Ray → scene object, with or without colliders. Tests renderer bounds, then exact triangles
    /// with the editor's internal HandleUtility.IntersectRayMesh. Terrain goes through physics.
    /// </summary>
    sealed class VRPicking : IDisposable
    {
        delegate bool IntersectRayMeshFn(Ray ray, Mesh mesh, Matrix4x4 matrix, out RaycastHit hit);

        static readonly IntersectRayMeshFn s_IntersectRayMesh = FindIntersectRayMesh();

        readonly List<Renderer> m_Renderers = new List<Renderer>();
        readonly List<(float distance, Renderer renderer)> m_Candidates = new List<(float, Renderer)>();
        readonly List<Renderer> m_PathRenderers = new List<Renderer>();
        readonly Dictionary<GameObject, Bounds> m_LocalBounds = new Dictionary<GameObject, Bounds>();
        readonly RaycastHit[] m_PhysicsHits = new RaycastHit[64];
        readonly Mesh m_Baked;
        bool m_Dirty = true;

        public VRPicking()
        {
            m_Baked = new Mesh { name = "VREditorBakedSkin", hideFlags = HideFlags.HideAndDontSave };
            EditorApplication.hierarchyChanged += OnHierarchyChanged;
            Selection.selectionChanged += m_LocalBounds.Clear;
            Undo.undoRedoPerformed += OnHierarchyChanged;
            if (s_IntersectRayMesh == null)
                VRLog.Warn("HandleUtility.IntersectRayMesh not found in this Unity version; only objects with colliders can be picked");
        }

        public void Dispose()
        {
            EditorApplication.hierarchyChanged -= OnHierarchyChanged;
            Selection.selectionChanged -= m_LocalBounds.Clear;
            Undo.undoRedoPerformed -= OnHierarchyChanged;
            UnityEngine.Object.DestroyImmediate(m_Baked);
        }

        /// <summary>Forget cached scene data (a different scene was opened).</summary>
        public void Invalidate() => OnHierarchyChanged();

        void OnHierarchyChanged()
        {
            m_Dirty = true;
            m_LocalBounds.Clear();
        }

        static IntersectRayMeshFn FindIntersectRayMesh()
        {
            var m = typeof(HandleUtility).GetMethod("IntersectRayMesh", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic,
                null, new[] { typeof(Ray), typeof(Mesh), typeof(Matrix4x4), typeof(RaycastHit).MakeByRefType() }, null);
            return m == null ? null : (IntersectRayMeshFn)Delegate.CreateDelegate(typeof(IntersectRayMeshFn), m, false);
        }

        /// <summary>Mesh and skinned mesh renderers in the open scenes (cached; may contain destroyed ones).</summary>
        public IReadOnlyList<Renderer> Renderers
        {
            get
            {
                RefreshRenderers();
                return m_Renderers;
            }
        }

        /// <summary>Nearest selectable object along the ray, skipping anything under <paramref name="ignore"/>.</summary>
        public bool Raycast(Ray ray, float maxDistance, out PickHit best, Transform ignore = null) =>
            Raycast(ray, maxDistance, out best, ignore == null ? (Func<Transform, bool>)null : t => t.IsChildOf(ignore));

        /// <summary>Nearest selectable object along the ray, skipping objects <paramref name="ignore"/> says yes to.</summary>
        public bool Raycast(Ray ray, float maxDistance, out PickHit best, Func<Transform, bool> ignore)
        {
            best = new PickHit { Distance = maxDistance };
            RefreshRenderers();

            m_Candidates.Clear();
            foreach (var r in m_Renderers)
                if (IsActive(r) && r.bounds.IntersectRay(ray, out float d) && d < maxDistance && (ignore == null || !ignore(r.transform)))
                    m_Candidates.Add((d, r));
            m_Candidates.Sort((a, b) => a.distance.CompareTo(b.distance));

            foreach (var (distance, r) in m_Candidates)
            {
                if (distance > best.Distance) break; // everything further starts behind the best hit
                if (IsSelectable(r.gameObject)) TestMesh(ray, r, ref best);
            }
            TestPhysics(ray, ref best, ignore);
            return best.Object != null;
        }

        /// <summary>
        /// First mesh without a collider hit along a path of points (physics already covers the rest).
        /// Steps several points at a time, since each test can walk a whole mesh.
        /// </summary>
        public bool PathHitsColliderlessMesh(List<Vector3> points, Func<Transform, bool> ignore, out int segmentStart, out PickHit hit)
        {
            const int k_Step = 4;
            segmentStart = 0;
            hit = default;
            if (points.Count < 2 || s_IntersectRayMesh == null) return false;
            RefreshRenderers();

            var area = new Bounds(points[0], Vector3.zero);
            foreach (var p in points) area.Encapsulate(p);
            m_PathRenderers.Clear();
            foreach (var r in m_Renderers)
                if (r is MeshRenderer && IsActive(r) && r.bounds.Intersects(area) && !r.TryGetComponent<Collider>(out _) && !ignore(r.transform))
                    m_PathRenderers.Add(r);
            if (m_PathRenderers.Count == 0) return false;

            for (int i = 0; i < points.Count - 1; i += k_Step)
            {
                Vector3 from = points[i];
                Vector3 delta = points[Mathf.Min(i + k_Step, points.Count - 1)] - from;
                float length = delta.magnitude;
                if (length < 1e-5f) continue;

                var ray = new Ray(from, delta);
                var best = new PickHit { Distance = length };
                foreach (var r in m_PathRenderers)
                    if (r.bounds.IntersectRay(ray, out float d) && d < best.Distance)
                        TestMesh(ray, r, ref best);
                if (best.Object == null) continue;
                segmentStart = i;
                hit = best;
                return true;
            }
            return false;
        }

        /// <summary>Bounds of an object and its children, in the object's local space (cached).</summary>
        public bool TryGetLocalBounds(GameObject go, out Bounds bounds)
        {
            if (m_LocalBounds.TryGetValue(go, out bounds)) return bounds.size != Vector3.zero;

            bool any = false;
            var toLocal = go.transform.worldToLocalMatrix;
            foreach (var r in go.GetComponentsInChildren<Renderer>())
            {
                if (!r.enabled || r is ParticleSystemRenderer) continue;
                var m = toLocal * r.localToWorldMatrix;
                var b = r.localBounds;
                for (int c = 0; c < 8; c++)
                {
                    Vector3 p = m.MultiplyPoint3x4(Corner(b, c));
                    if (any) bounds.Encapsulate(p);
                    else { bounds = new Bounds(p, Vector3.zero); any = true; }
                }
            }
            m_LocalBounds[go] = bounds;
            return any;
        }

        public static Vector3 Corner(Bounds b, int index) => b.center + Vector3.Scale(b.extents,
            new Vector3((index & 1) != 0 ? 1f : -1f, (index & 2) != 0 ? 1f : -1f, (index & 4) != 0 ? 1f : -1f));

        void RefreshRenderers()
        {
            if (!m_Dirty) return;
            m_Dirty = false;
            m_Renderers.Clear();
#pragma warning disable CS0618 // the sort-mode overload is deprecated in newer Unity 6, but the only one in 2021.3-6.0
            foreach (var r in UnityEngine.Object.FindObjectsByType<Renderer>(FindObjectsSortMode.None))
#pragma warning restore CS0618
                if (r is MeshRenderer || r is SkinnedMeshRenderer)
                    m_Renderers.Add(r);
        }

        static bool IsActive(Renderer r) => r != null && r.enabled && r.gameObject.activeInHierarchy;

        static bool IsSelectable(GameObject go)
        {
            var vis = SceneVisibilityManager.instance;
            return !vis.IsHidden(go) && !vis.IsPickingDisabled(go) && (Tools.lockedLayers & (1 << go.layer)) == 0;
        }

        void TestMesh(Ray ray, Renderer r, ref PickHit best)
        {
            if (s_IntersectRayMesh == null) return;

            Mesh mesh = null;
            if (r is SkinnedMeshRenderer skinned)
            {
                if (skinned.sharedMesh == null) return;
                skinned.BakeMesh(m_Baked, true);
                mesh = m_Baked;
            }
            else if (r.TryGetComponent<MeshFilter>(out var filter))
            {
                mesh = filter.sharedMesh;
            }
            if (mesh == null || !s_IntersectRayMesh(ray, mesh, r.transform.localToWorldMatrix, out var hit)) return;

            float distance = Vector3.Dot(hit.point - ray.origin, ray.direction);
            if (distance < 0f || distance >= best.Distance) return;
            best = new PickHit { Object = r.gameObject, Point = hit.point, Normal = hit.normal, Distance = distance };
        }

        // Only terrain, so invisible colliders don't block selection; everything if mesh tests are unavailable.
        void TestPhysics(Ray ray, ref PickHit best, Func<Transform, bool> ignore)
        {
            int n = Physics.RaycastNonAlloc(ray, m_PhysicsHits, best.Distance, ~0, QueryTriggerInteraction.Ignore);
            for (int i = 0; i < n; i++)
            {
                var h = m_PhysicsHits[i];
                // By name: the Terrain module may be disabled in the user's project.
                if (s_IntersectRayMesh != null && h.collider.GetType().Name != "TerrainCollider") continue;
                if (h.distance >= best.Distance || !IsSelectable(h.collider.gameObject)) continue;
                if (ignore != null && ignore(h.collider.transform)) continue;
                best = new PickHit { Object = h.collider.gameObject, Point = h.point, Normal = h.normal, Distance = h.distance };
            }
        }
    }
}
