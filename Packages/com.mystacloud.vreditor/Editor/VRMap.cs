using System.Linq;
using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace MystaCloud.VREditor
{
    /// <summary>
    /// A live minimap above the left hand that tilts and turns with it. By default it fits the whole
    /// scene plus you; the right hand points at it to teleport (or to a saved point), zooms with the
    /// right stick (zooming back out returns to the whole scene) and pans by gripping it.
    /// Map meshes are drawn into the eye cameras only, clipped to the map box by MapClip.shader.
    /// </summary>
    sealed class VRMap : IDisposable
    {
        static string k_ShaderPath => VRPaths.Asset("Editor/Shaders/MapClip.shader");
        const string k_ShaderName = "Hidden/VREditor/MapClip";

        const float k_BoxWidth = 0.4f;                        // metres in your hand, longest side
        const float k_MinBoxHeight = 0.02f, k_MaxBoxHeight = 0.3f;
        const float k_HandGap = 0.04f, k_HandForward = 0.05f;
        const float k_LocalWidth = 20f;                       // reset button: metres around you across the map
        const float k_MinWidth = 2f;                          // metres of scene across the map, fully zoomed in
        const float k_FitMargin = 1.05f, k_MinFitWidth = 4f, k_MinFitHeight = 2f;
        const float k_FitRefreshSeconds = 0.5f;               // objects move without the hierarchy changing
        const float k_ZoomSpeed = 1.5f, k_StickDeadzone = 0.15f;
        const float k_PointPickRadius = 0.015f;               // metres on the map
        const float k_MapFlagHeight = 0.025f;
        const float k_MinGroundNormalY = 0.7f;
        const int k_MaxDraws = 3000;

        static readonly int k_ColorId = Shader.PropertyToID("_Color");
        static readonly int k_BaseColorId = Shader.PropertyToID("_BaseColor");
        static readonly int k_WorldToBoxId = Shader.PropertyToID("_VREMapWorldToBox");
        static readonly Color k_DefaultColor = new Color(0.75f, 0.75f, 0.75f);

        readonly VRPicking m_Picking;
        readonly VRTeleportPoints m_Points = new VRTeleportPoints();
        readonly Material m_Material;
        readonly MaterialPropertyBlock m_Props = new MaterialPropertyBlock();
        readonly List<(float size, Renderer renderer)> m_Draws = new List<(float, Renderer)>();
        readonly List<Material> m_Materials = new List<Material>();
        bool m_WarnedCap;

        Bounds m_SceneBounds;     // every visible mesh, refreshed now and then (stragglers left out)
        double m_NextFit;
        float m_Width;            // metres of scene across the map's longest side
        Vector3 m_Focus;          // scene point at the centre of the box
        Vector3 m_BoxSize;        // metres in your hand
        bool m_Zoomed;            // zoomed or panned; otherwise the map shows everything
        bool m_Panning;
        Vector3 m_PanGrab;        // scene point under the right hand when the grip went down

        Matrix4x4 m_BoxToWorld;   // box frame (metres, centred, turns with the hand) -> world
        Matrix4x4 m_WorldToMap;   // scene -> miniature
        Matrix4x4 m_MapToWorld;

        // Right hand pointing at the map
        bool m_Pointing;
        Vector3 m_RayStart, m_RayEnd; // in map (display) space
        bool m_HasTarget, m_TargetValid;
        Vector3 m_Target;              // scene point
        int m_HoverPoint = -1;

        public bool Open { get; private set; }

        /// <summary>The scene changed: recompute what "everything" is.</summary>
        public void InvalidateFit() => m_NextFit = 0;

        /// <summary>The right hand is pointing at or panning the map, so nothing else may use it.</summary>
        public bool UsesRightHand { get; private set; }

        public IReadOnlyList<VRTeleportPoints.Point> Points => m_Points.Points;

        public VRMap(VRPicking picking)
        {
            m_Picking = picking;
            var shader = AssetDatabase.LoadAssetAtPath<Shader>(k_ShaderPath);
            if (shader == null) shader = Shader.Find(k_ShaderName);
            if (shader == null || !shader.isSupported || ShaderUtil.ShaderHasError(shader))
            {
                VRLog.Error($"Map shader {k_ShaderName} missing or failed to compile; the map will show only its outline");
                return;
            }
            m_Material = new Material(shader) { name = "VREditorMap", hideFlags = HideFlags.HideAndDontSave };
        }

        public void Dispose()
        {
            if (m_Material) UnityEngine.Object.DestroyImmediate(m_Material);
        }

        // --- Input

        public void Update(float dt, VRInput input, VRCameraRig rig, bool rightAvailable)
        {
            m_Points.Refresh();
            UsesRightHand = false;
            m_Pointing = false;
            m_HoverPoint = -1;

            // Map button, or a quick left stick click (every controller has one; holding it to fly faster doesn't count).
            if (input.Map.Pressed || input.Hands[(int)Hand.Left].StickTap)
            {
                Open = !Open;
                m_Zoomed = m_Panning = false;
                input.Pulse(Hand.Left, 0.02f, 0.3f);
            }

            if (Open && UpdatePose(rig, input))
            {
                var right = input.Hands[(int)Hand.Right];
                if (!rightAvailable || !right.PoseValid) m_Panning = false;
                else UpdateRightHand(dt, input, rig, rig.TrackingToWorld(right.TrackingPose));
            }
            else
            {
                m_Panning = false;
            }

            if (input.SavePoint.Pressed)
            {
                if (m_HoverPoint >= 0)
                {
                    m_Points.RemoveAt(m_HoverPoint);
                    m_HoverPoint = -1;
                    input.Pulse(Hand.Left, 0.05f, 0.5f);
                }
                else
                {
                    SaveHere(input, rig);
                }
            }
        }

        void UpdateRightHand(float dt, VRInput input, VRCameraRig rig, Matrix4x4 hand)
        {
            Vector3 origin = hand.GetColumn(3);
            Vector3 forward = ((Vector3)hand.GetColumn(2)).normalized;
            var right = input.Hands[(int)Hand.Right];

            if (m_Panning)
            {
                UsesRightHand = true;
                if (!right.Grab.Held) { m_Panning = false; return; }
                // Keep the scene point that was grabbed under the hand.
                Vector3 delta = m_PanGrab - m_MapToWorld.MultiplyPoint3x4(origin);
                delta.y = 0f; // the map always shows the scene's full height
                m_Focus += delta;
                UpdateMatrices();
                return;
            }

            PointAt(origin, forward);
            if (!m_Pointing) return;
            UsesRightHand = true;

            float y = input.TeleportTurn.y;
            if (Mathf.Abs(y) > k_StickDeadzone)
            {
                m_Width = Mathf.Max(k_MinWidth, m_Width * Mathf.Exp(-y * k_ZoomSpeed * dt));
                m_Zoomed = true;
                if (m_Width >= FitWidth) m_Zoomed = false; // zoomed back out: whole scene again
                Layout(rig);
            }

            if (right.Grab.Pressed)
            {
                m_Panning = m_Zoomed = true;
                m_PanGrab = m_MapToWorld.MultiplyPoint3x4(origin);
            }
            else if (right.Select.Pressed)
            {
                if (m_HoverPoint >= 0)
                {
                    var p = m_Points.Points[m_HoverPoint];
                    rig.TeleportHeadTo(p.position);
                    rig.SetHeadYaw(p.yaw);
                    input.Pulse(Hand.Right);
                }
                else if (m_HasTarget && m_TargetValid)
                {
                    rig.TeleportHeadTo(m_Target);
                    input.Pulse(Hand.Right);
                }
            }
        }

        void SaveHere(VRInput input, VRCameraRig rig)
        {
            if (!m_Points.CanSave)
            {
                VRLog.Warn("Save the scene first: teleport points are stored per saved scene");
                input.Pulse(Hand.Left, 0.25f, 0.2f);
                return;
            }
            Vector3 head = rig.HeadWorldPosition;
            m_Points.Add(new Vector3(head.x, rig.Root.position.y, head.z), rig.HeadYaw);
            input.Pulse(Hand.Left, 0.05f, 0.6f);
        }

        // --- Map placement

        float FitWidth => Mathf.Max(m_SceneBounds.size.x, m_SceneBounds.size.z);

        /// <summary>Whole scene plus where you are, so you're always on the map.</summary>
        readonly List<(Bounds bounds, string name)> m_FitItems = new List<(Bounds, string)>();
        string m_FitLeftOut = "";

        float Median(Func<(Bounds bounds, string name), float> axis)
        {
            var v = m_FitItems.Select(axis).OrderBy(x => x).ToList();
            return v[v.Count / 2];
        }

        void RefreshFit(VRCameraRig rig)
        {
            double now = EditorApplication.timeSinceStartup;
            if (now < m_NextFit && m_SceneBounds.size != Vector3.zero) return;
            m_NextFit = now + k_FitRefreshSeconds;

            Vector3 head = rig.HeadWorldPosition;
            var b = new Bounds(new Vector3(head.x, rig.Root.position.y, head.z), Vector3.zero);
            b.Encapsulate(head);
            // Everything visible and the teleport points, except stragglers far from the rest (one object pushed
            // hundreds of metres away would otherwise shrink the whole scene to a speck on the map).
            m_FitItems.Clear();
            foreach (var r in m_Picking.Renderers)
                if (r != null && r.enabled && r.gameObject.activeInHierarchy)
                    m_FitItems.Add((r.bounds, r.name));
            foreach (var p in m_Points.Points) m_FitItems.Add((new Bounds(p.position, Vector3.zero), "teleport point"));
            var left = new List<string>();
            if (m_FitItems.Count > 0)
            {
                Vector3 median = new Vector3(Median(i => i.bounds.center.x), Median(i => i.bounds.center.y), Median(i => i.bounds.center.z));
                var dist = m_FitItems.Select(i => Vector3.Distance(i.bounds.center, median)).OrderBy(d => d).ToList();
                // 4x the typical (median) distance from the middle: a level spread out evenly stays whole, while a
                // group of points or objects far off can't drag the cutoff out to themselves.
                float cutoff = Mathf.Max(k_MinFitWidth, dist[dist.Count / 2] * 4f);
                foreach (var (bounds, name) in m_FitItems)
                {
                    if (Vector3.Distance(bounds.center, median) <= cutoff) b.Encapsulate(bounds);
                    else if (left.Count < 5) left.Add($"{name} at {bounds.center:F0}");
                }
            }
            string leftOut = string.Join(", ", left);
            if (leftOut != m_FitLeftOut)
            {
                m_FitLeftOut = leftOut;
                if (left.Count > 0) VRLog.Info($"Map: left out of the overview, far from everything else: {leftOut}");
            }

            m_SceneBounds = Fit(b);
        }

        static Bounds Fit(Bounds b)
        {
            Vector3 size = b.size * k_FitMargin;
            size.x = size.z = Mathf.Max(k_MinFitWidth, size.x, size.z); // square footprint
            size.y = Mathf.Max(k_MinFitHeight, size.y);
            return new Bounds(b.center, size);
        }


        bool UpdatePose(VRCameraRig rig, VRInput input)
        {
            var left = input.Hands[(int)Hand.Left];
            if (left.PoseValid)
            {
                // Tilts and turns with the hand, floating just above it.
                Matrix4x4 hand = rig.TrackingToWorld(left.TrackingPose);
                var rotation = VRCameraRig.RotationOf(hand);
                m_HandPos = hand.GetColumn(3);
                m_HandRot = rotation;
            }
            else if (!m_HavePose)
            {
                return false;
            }
            m_HavePose = true;
            RefreshFit(rig);
            Layout(rig);
            return true;
        }

        Vector3 m_HandPos;
        Quaternion m_HandRot = Quaternion.identity;
        bool m_HavePose;

        void Layout(VRCameraRig rig)
        {
            if (!m_Zoomed)
            {
                m_Width = FitWidth;
                m_Focus = m_SceneBounds.center;
            }
            m_Focus.y = m_SceneBounds.center.y;
            float scale = k_BoxWidth / m_Width;
            m_BoxSize = new Vector3(k_BoxWidth, Mathf.Clamp(m_SceneBounds.size.y * scale, k_MinBoxHeight, k_MaxBoxHeight), k_BoxWidth);

            Vector3 center = m_HandPos + m_HandRot * new Vector3(0f, k_HandGap + m_BoxSize.y * 0.5f, k_HandForward);
            m_BoxToWorld = Matrix4x4.TRS(center, m_HandRot, Vector3.one);
            UpdateMatrices();
        }

        void UpdateMatrices()
        {
            m_WorldToMap = m_BoxToWorld * Matrix4x4.Scale(Vector3.one * (k_BoxWidth / m_Width)) * Matrix4x4.Translate(-m_Focus);
            m_MapToWorld = m_WorldToMap.inverse;
        }

        /// <summary>What the box shows, in the scene.</summary>
        Bounds Region => new Bounds(m_Focus, m_BoxSize * (m_Width / k_BoxWidth));

        /// <summary>Scene "up" as it appears on the (tilted) map.</summary>
        Vector3 MapUp => m_WorldToMap.MultiplyVector(Vector3.up).normalized;

        // --- Pointing

        /// <summary>Centres the map on where you stand (the Recenter button), about <see cref="k_LocalWidth"/> across (the whole scene if smaller).</summary>
        public void Recenter(VRCameraRig rig)
        {
            Vector3 head = rig.HeadWorldPosition;
            m_Width = Mathf.Max(k_MinWidth, Mathf.Min(FitWidth, k_LocalWidth));
            m_Zoomed = m_Width < FitWidth;
            m_Focus = m_Zoomed ? new Vector3(head.x, m_SceneBounds.center.y, head.z) : m_SceneBounds.center;
            Layout(rig);
            VRLog.Info("Map recentred on you");
        }

        /// <summary>Where the Recenter button goes (under the map's front edge, facing you), or null while the map is closed.</summary>
        public Matrix4x4? RecenterButtonPose(VRCameraRig rig)
        {
            if (!Open || !m_HavePose) return null;
            Vector3 position = m_BoxToWorld.MultiplyPoint3x4(new Vector3(0f, -m_BoxSize.y * 0.5f - 0.01f, -m_BoxSize.z * 0.5f - 0.035f));
            Vector3 forward = position - rig.HeadWorldPosition;
            if (forward.sqrMagnitude < 1e-6f) forward = m_HandRot * Vector3.forward;
            return Matrix4x4.TRS(position, Quaternion.LookRotation(forward.normalized, Vector3.up), Vector3.one);
        }

        void PointAt(Vector3 origin, Vector3 forward)
        {
            m_HasTarget = m_TargetValid = false;
            var toBox = m_BoxToWorld.inverse;
            var localRay = new Ray(toBox.MultiplyPoint3x4(origin), toBox.MultiplyVector(forward));
            var box = new Bounds(Vector3.zero, m_BoxSize);
            m_RayStart = origin;

            // Saved points first: they're small, so they win over the ground behind them. Tested
            // before the box, because on a thin (zoomed-out) map the flags stick out of it.
            float bestAlong = float.MaxValue;
            for (int i = 0; i < m_Points.Points.Count; i++)
            {
                Vector3 foot = m_WorldToMap.MultiplyPoint3x4(m_Points.Points[i].position);
                if (!box.Contains(toBox.MultiplyPoint3x4(foot))) continue; // same rule as drawing the flag
                Vector3 flag = foot + MapUp * (k_MapFlagHeight * 0.5f);
                float along = Vector3.Dot(flag - origin, forward);
                if (along < 0f || along > bestAlong) continue;
                if (Vector3.Distance(origin + forward * along, flag) > k_PointPickRadius) continue;
                bestAlong = along;
                m_HoverPoint = i;
                m_RayEnd = flag;
            }
            if (m_HoverPoint >= 0)
            {
                m_Pointing = true;
                return;
            }

            float enter = 0f;
            if (!box.Contains(localRay.origin) && !box.IntersectRay(localRay, out enter)) return;
            m_Pointing = true;
            Vector3 entry = origin + forward * Mathf.Max(0f, enter);
            m_RayEnd = entry;

            // The same ray in the real scene, starting where it enters the map.
            var region = Region;
            var sceneRay = new Ray(m_MapToWorld.MultiplyPoint3x4(entry), m_MapToWorld.MultiplyVector(forward));
            if (m_Picking.Raycast(sceneRay, m_Width * 2f, out var hit) && region.Contains(hit.Point))
            {
                SetTarget(hit.Point, hit.Normal);
            }
            else if (sceneRay.direction.y < 0f && sceneRay.origin.y > 0f)
            {
                // Ground plane fallback (y = 0), like the teleport arc.
                Vector3 g = sceneRay.GetPoint(-sceneRay.origin.y / sceneRay.direction.y);
                if (region.Contains(g)) SetTarget(g, Vector3.up);
            }
            if (m_HasTarget) m_RayEnd = m_WorldToMap.MultiplyPoint3x4(m_Target);
        }

        void SetTarget(Vector3 point, Vector3 normal)
        {
            m_HasTarget = true;
            m_Target = point;
            m_TargetValid = normal.y > k_MinGroundNormalY;
        }

        // --- Drawing

        public void Draw(VRVisuals visuals, VRCameraRig rig, VRInput input)
        {
            if (!Open || !UpdatePose(rig, input)) return; // placement again: the rig may have moved since Update
            var cams = rig.Cameras;

            DrawScene(cams);

            // Box outline: only when the map shader is unavailable, so there's something to see
            var box = new Bounds(Vector3.zero, m_BoxSize);
            if (m_Material == null)
            for (int i = 0; i < 8; i++)
            for (int bit = 1; bit < 8; bit <<= 1)
                if ((i & bit) == 0)
                    visuals.Line(m_BoxToWorld.MultiplyPoint3x4(VRPicking.Corner(box, i)), m_BoxToWorld.MultiplyPoint3x4(VRPicking.Corner(box, i | bit)),
                        0.002f, VRVisuals.Paint.Controller, cams);

            // You
            Vector3 head = rig.HeadWorldPosition;
            Vector3 you = m_WorldToMap.MultiplyPoint3x4(new Vector3(head.x, rig.Root.position.y, head.z));
            if (InBox(you))
            {
                Vector3 facing = m_WorldToMap.MultiplyVector(Quaternion.Euler(0f, rig.HeadYaw, 0f) * Vector3.forward).normalized;
                Vector3 lift = you + MapUp * 0.004f;
                visuals.Cube(lift, Quaternion.LookRotation(facing, MapUp), Vector3.one * 0.008f, VRVisuals.Paint.Selected, cams);
                visuals.Line(lift, lift + facing * 0.02f, 0.003f, VRVisuals.Paint.Selected, cams);
            }

            // Saved points
            for (int i = 0; i < m_Points.Points.Count; i++)
            {
                var p = m_Points.Points[i];
                Vector3 foot = m_WorldToMap.MultiplyPoint3x4(p.position);
                if (!InBox(foot)) continue;
                var paint = i == m_HoverPoint ? VRVisuals.Paint.Hover : VRVisuals.Paint.Point;
                Vector3 top = foot + MapUp * k_MapFlagHeight;
                Vector3 facing = m_WorldToMap.MultiplyVector(Quaternion.Euler(0f, p.yaw, 0f) * Vector3.forward).normalized;
                visuals.Line(foot, top, 0.002f, paint, cams);
                visuals.Cube(top, Quaternion.LookRotation(facing, MapUp), Vector3.one * (i == m_HoverPoint ? 0.009f : 0.006f), paint, cams);
                visuals.Line(top, top + facing * 0.012f, 0.002f, paint, cams);
            }

            // Right-hand pointer and teleport target
            if (m_Pointing)
            {
                visuals.Line(m_RayStart, m_RayEnd, 0.002f, VRVisuals.Paint.Hover, cams);
                if (m_HasTarget && m_HoverPoint < 0)
                    visuals.Disc(m_RayEnd, MapUp, 0.02f, m_TargetValid ? VRVisuals.Paint.Valid : VRVisuals.Paint.Invalid, cams);
            }
        }

        bool InBox(Vector3 mapPoint)
        {
            Vector3 p = m_BoxToWorld.inverse.MultiplyPoint3x4(mapPoint);
            return Mathf.Abs(p.x) <= m_BoxSize.x * 0.5f && Mathf.Abs(p.y) <= m_BoxSize.y * 0.5f && Mathf.Abs(p.z) <= m_BoxSize.z * 0.5f;
        }

        void DrawScene(Camera[] cams)
        {
            if (m_Material == null) return;
            m_Material.SetMatrix(k_WorldToBoxId, (m_BoxToWorld * Matrix4x4.Scale(m_BoxSize)).inverse);

            var region = Region;
            m_Draws.Clear();
            foreach (var r in m_Picking.Renderers)
                if (r != null && r.enabled && r.gameObject.activeInHierarchy && r.bounds.Intersects(region))
                    m_Draws.Add((r.bounds.size.sqrMagnitude, r));

            int count = m_Draws.Count;
            if (count > k_MaxDraws)
            {
                m_Draws.Sort((a, b) => b.size.CompareTo(a.size)); // biggest first
                count = k_MaxDraws;
                if (!m_WarnedCap) VRLog.Warn($"Map: {m_Draws.Count} objects in view, drawing the largest {k_MaxDraws}");
                m_WarnedCap = true;
            }

            for (int i = 0; i < count; i++)
            {
                var r = m_Draws[i].renderer;
                Mesh mesh = r is SkinnedMeshRenderer skinned ? skinned.sharedMesh
                          : r.TryGetComponent<MeshFilter>(out var filter) ? filter.sharedMesh : null;
                if (mesh == null) continue;

                Matrix4x4 matrix = m_WorldToMap * r.localToWorldMatrix;
                r.GetSharedMaterials(m_Materials);
                for (int sub = 0; sub < mesh.subMeshCount; sub++)
                {
                    m_Props.SetColor(k_ColorId, ColorOf(sub < m_Materials.Count ? m_Materials[sub] : null));
                    foreach (var cam in cams)
                        Graphics.DrawMesh(mesh, matrix, m_Material, VRCameraRig.Layer, cam, sub, m_Props, false, false);
                }
            }
        }

        static Color ColorOf(Material m)
        {
            if (m == null) return k_DefaultColor;
            if (m.HasProperty(k_BaseColorId)) return m.GetColor(k_BaseColorId);
            if (m.HasProperty(k_ColorId)) return m.GetColor(k_ColorId);
            return k_DefaultColor;
        }
    }
}
