using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace MystaCloud.VREditor
{
    /// <summary>
    /// Controllers, pointer rays, hover/selection boxes and the teleport arc, drawn with Graphics.DrawMesh into the eye cameras
    /// only: no GameObjects, so nothing shows in the Scene View, Hierarchy or saved scenes.
    /// </summary>
    sealed class VRVisuals
    {
        const float k_ArcWidth = 0.02f;
        const float k_RayWidth = 0.002f, k_RayIdleLength = 3f;
        const float k_LineWidthPerMeter = 0.002f, k_MinLineWidth = 0.001f; // constant apparent width
        const int k_MaxSelectionBoxes = 50;
        static readonly Color k_HoverColor = Color.white;
        static readonly Color k_SelectedColor = new Color(1f, 0.45f, 0.05f);
        static readonly Color k_PointColor = new Color(1f, 0.85f, 0.1f);
        const float k_FlagHeight = 0.6f, k_FlagHideRadius = 0.6f;

        public enum Paint { Controller, Hover, Selected, Valid, Invalid, Point }
        static readonly Color k_ControllerColor = new Color(0.85f, 0.85f, 0.9f);
        static readonly Color k_ValidColor = new Color(0.1f, 0.85f, 1f);
        static readonly Color k_InvalidColor = new Color(1f, 0.2f, 0.2f);

        readonly Mesh m_Cube = Resources.GetBuiltinResource<Mesh>("Cube.fbx");
        readonly Mesh m_Cylinder = Resources.GetBuiltinResource<Mesh>("Cylinder.fbx");
        readonly Mesh m_Arc;
        readonly Material m_ControllerMat, m_ValidMat, m_InvalidMat, m_HoverMat, m_SelectedMat, m_PointMat;
        readonly List<Vector3> m_Verts = new List<Vector3>();
        readonly List<int> m_Tris = new List<int>();
        readonly VRControllerModels m_ControllerModels = new VRControllerModels();
        readonly List<VRControllerModels.DrawPart> m_Parts = new List<VRControllerModels.DrawPart>();

        public VRVisuals()
        {
            m_Arc = new Mesh { name = "VREditorTeleportArc", hideFlags = HideFlags.HideAndDontSave };
            m_Arc.MarkDynamic();
            m_ControllerMat = CreateMaterial(k_ControllerColor);
            m_ValidMat = CreateMaterial(k_ValidColor);
            m_InvalidMat = CreateMaterial(k_InvalidColor);
            m_HoverMat = CreateMaterial(k_HoverColor);
            m_SelectedMat = CreateMaterial(k_SelectedColor);
            m_PointMat = CreateMaterial(k_PointColor);
        }

        static Material CreateMaterial(Color color)
        {
            var shader = Shader.Find("Hidden/Internal-Colored");
            if (shader == null)
            {
                VRLog.Error("Shader Hidden/Internal-Colored not found; controller visuals disabled");
                return null;
            }
            var m = new Material(shader) { name = "VREditorVisual", hideFlags = HideFlags.HideAndDontSave };
            m.SetColor("_Color", color);
            m.SetInt("_Cull", (int)UnityEngine.Rendering.CullMode.Off);
            m.SetInt("_ZWrite", 1);
            return m;
        }

        /// <summary>Play Mode in a flat screen: just the controllers and the screen.</summary>
        public void DrawPlay(VRCameraRig rig, VRInput input, VRPanelManager panels)
        {
            if (m_ControllerMat == null) return;
            m_ControllerModels.Update(input);
            for (int h = 0; h < 2; h++)
                if (input.Hands[h].PoseValid) DrawController(rig, input, h);
            panels.Draw(this, rig, input);
        }

        readonly string[] m_FallbackWhy = new string[2];

        void DrawController(VRCameraRig rig, VRInput input, int h)
        {
            var cams = rig.Cameras;
            if (input.Hands[h].DevicePoseValid && m_ControllerModels.GetParts(h, input, m_Parts))
            {
                // The controller's own SteamVR model, placed at the device's raw pose.
                Matrix4x4 device = rig.TrackingToWorld(input.Hands[h].DevicePose);
                foreach (var part in m_Parts)
                    DrawToEyes(part.Mesh, device * part.Local, part.Material, cams);
            }
            else
            {
                string why = !input.Hands[h].DevicePoseValid ? $"no device pose (device index {input.Hands[h].DeviceIndex})" : m_ControllerModels.WhyNot;
                if (why != m_FallbackWhy[h])
                {
                    m_FallbackWhy[h] = why;
                    VRLog.Info($"{(h == 0 ? "Left" : "Right")} controller drawn as a box: {why}");
                }
                // Fallback until the model has loaded: box behind the tip pose, 3 x 3 x 12 cm.
                Matrix4x4 m = rig.TrackingToWorld(input.Hands[h].TrackingPose)
                              * Matrix4x4.TRS(new Vector3(0f, 0f, -0.06f), Quaternion.identity, new Vector3(0.03f, 0.03f, 0.12f));
                DrawToEyes(m_Cube, m, m_ControllerMat, cams);
            }
        }

        public void Draw(VRCameraRig rig, VRInput input, VRLocomotion locomotion, VRManipulator manipulator, VRPicking picking, VRMap map, VRPanelManager panels, VRPlacer placer, VRScenePicker scenePicker, VRPortals portals, VRSceneBrush brush)
        {
            if (m_ControllerMat == null) return;
            var cams = rig.Cameras;
            m_ControllerModels.Update(input);

            for (int h = 0; h < 2; h++)
            {
                if (!input.Hands[h].PoseValid) continue;
                DrawController(rig, input, h);

                if (scenePicker.UsesHand((Hand)h))
                {
                    // Picking for an object field: green over something it accepts, red otherwise.
                    bool ok = scenePicker.Target != null;
                    Line(scenePicker.RayStart, scenePicker.RayEnd, k_RayWidth, ok ? Paint.Valid : scenePicker.Hit ? Paint.Invalid : Paint.Controller, cams);
                    if (ok && scenePicker.TargetObject != null) DrawBox(rig, picking, scenePicker.TargetObject, m_ValidMat);
                }
                else if (h == (int)Hand.Right && brush.OwnsRight)
                {
                    // A brush: its ray, and its size on the surface (red where it removes, grey where it can't work).
                    Line(brush.RayStart, brush.Point, k_RayWidth, brush.HasHit ? Paint.Hover : Paint.Controller, cams);
                    if (brush.HasHit)
                        Disc(brush.Point + brush.Normal * 0.01f, brush.Normal, brush.Radius * 2f, !brush.CanPaint ? Paint.Controller : brush.Erasing ? Paint.Invalid : Paint.Valid, cams);
                }
                else if (placer.UsesHand((Hand)h))
                {
                    // Placing: a ray to where it rests, and a ring on the surface.
                    var paint = placer.OnSurface ? Paint.Valid : Paint.Controller;
                    Line(placer.RayStart, placer.Point, k_RayWidth, paint, cams);
                    if (placer.OnSurface) Disc(placer.Point + placer.Normal * 0.003f, placer.Normal, 0.12f, Paint.Valid, cams);
                }
                else if (!manipulator.Holding && !panels.UsesHand((Hand)h) && !portals.UsesHand((Hand)h) && !(h == (int)Hand.Right && (locomotion.Aiming || map.UsesRightHand)))
                    DrawPointer(rig, rig.TrackingToWorld(input.Hands[h].TrackingPose), (Hand)h, manipulator, picking);
            }
            // Surface snap: where the held objects rest.
            if (manipulator.TryGetSnapHit(out var snap)) Disc(snap.Point + snap.Normal * 0.003f, snap.Normal, 0.12f, Paint.Valid, cams);
            DrawSelection(rig, picking);
            DrawPoints(rig, map);
            map.Draw(this, rig, input);
            panels.Draw(this, rig, input);
            portals.Draw(this, rig, input);

            if (locomotion.Aiming && locomotion.ArcPoints.Count >= 2)
            {
                var mat = locomotion.TargetValid ? m_ValidMat : m_InvalidMat;
                BuildRibbon(locomotion.ArcPoints);
                DrawToEyes(m_Arc, Matrix4x4.identity, mat, cams);

                if (locomotion.TargetValid)
                {
                    // Built-in cylinder is 2 units tall, 1 wide: 30 cm disc, 1 cm thick.
                    var rot = Quaternion.FromToRotation(Vector3.up, locomotion.TargetNormal);
                    var disc = Matrix4x4.TRS(locomotion.Target + locomotion.TargetNormal * 0.005f, rot, new Vector3(0.3f, 0.005f, 0.3f));
                    DrawToEyes(m_Cylinder, disc, mat, cams);
                }
            }
        }

        void DrawPointer(VRCameraRig rig, Matrix4x4 hand, Hand which, VRManipulator manipulator, VRPicking picking)
        {
            Vector3 tip = hand.GetColumn(3);
            Vector3 forward = ((Vector3)hand.GetColumn(2)).normalized;
            bool hovering = manipulator.TryGetHover(which, out var hit);
            float length = hovering ? hit.Distance : k_RayIdleLength;
            DrawLine(tip, tip + forward * length, k_RayWidth, hovering ? m_HoverMat : m_ControllerMat, rig.Cameras);
            if (!hovering) return;

            Vector3 end = tip + forward * length;
            float dot = Mathf.Max(0.005f, 0.008f * Vector3.Distance(end, rig.HeadWorldPosition));
            DrawToEyes(m_Cube, Matrix4x4.TRS(end, Quaternion.LookRotation(forward), Vector3.one * dot), m_HoverMat, rig.Cameras);

            // Outline what a grip would grab: the selection (already outlined) or the best guess.
            if (!VRManipulator.IsInSelection(hit.Object)) DrawBox(rig, picking, VRManipulator.SelectionTarget(hit.Object), m_HoverMat);
        }

        // Saved teleport points in the scene: a short post with a cube showing the facing direction.
        void DrawPoints(VRCameraRig rig, VRMap map)
        {
            Vector3 head = rig.HeadWorldPosition;
            foreach (var p in map.Points)
            {
                Vector3 d = p.position - head;
                d.y = 0f;
                if (d.magnitude < k_FlagHideRadius) continue; // the one you're standing on
                Vector3 top = p.position + Vector3.up * k_FlagHeight;
                var facing = Quaternion.Euler(0f, p.yaw, 0f);
                Line(p.position, top, 0.025f, Paint.Point, rig.Cameras);
                Cube(top, facing, Vector3.one * 0.08f, Paint.Point, rig.Cameras);
                Line(top, top + facing * Vector3.forward * 0.25f, 0.02f, Paint.Point, rig.Cameras);
            }
        }

        Material MaterialOf(Paint paint) => paint switch
        {
            Paint.Hover => m_HoverMat,
            Paint.Selected => m_SelectedMat,
            Paint.Valid => m_ValidMat,
            Paint.Invalid => m_InvalidMat,
            Paint.Point => m_PointMat,
            _ => m_ControllerMat,
        };

        static Mesh s_Quad;

        /// <summary>A unit quad (front faces the viewer looking along +Z).</summary>
        public void Quad(Matrix4x4 matrix, Material mat, Camera[] cams)
        {
            if (s_Quad == null) s_Quad = Resources.GetBuiltinResource<Mesh>("Quad.fbx");
            DrawToEyes(s_Quad, matrix, mat, cams);
        }

        public void Line(Vector3 a, Vector3 b, float width, Paint paint, Camera[] cams) => DrawLine(a, b, width, MaterialOf(paint), cams);

        public void Cube(Vector3 center, Quaternion rotation, Vector3 size, Paint paint, Camera[] cams) =>
            DrawToEyes(m_Cube, Matrix4x4.TRS(center, rotation, size), MaterialOf(paint), cams);

        /// <summary>Flat disc; the built-in cylinder is 2 units tall and 1 wide.</summary>
        public void Disc(Vector3 center, Vector3 normal, float diameter, Paint paint, Camera[] cams) =>
            DrawToEyes(m_Cylinder, Matrix4x4.TRS(center + normal * diameter * 0.02f, Quaternion.FromToRotation(Vector3.up, normal),
                new Vector3(diameter, diameter * 0.02f, diameter)), MaterialOf(paint), cams);

        void DrawSelection(VRCameraRig rig, VRPicking picking)
        {
            int drawn = 0;
            foreach (var go in Selection.gameObjects)
            {
                if (!go.scene.IsValid()) continue; // an asset selected in the Project window
                DrawBox(rig, picking, go, m_SelectedMat);
                if (++drawn == k_MaxSelectionBoxes) break;
            }
        }

        void DrawBox(VRCameraRig rig, VRPicking picking, GameObject go, Material mat)
        {
            if (!picking.TryGetLocalBounds(go, out var bounds)) return;
            var toWorld = go.transform.localToWorldMatrix;
            for (int i = 0; i < 8; i++)
            for (int bit = 1; bit < 8; bit <<= 1)
            {
                if ((i & bit) != 0) continue; // each of the 12 edges once
                Vector3 a = toWorld.MultiplyPoint3x4(VRPicking.Corner(bounds, i));
                Vector3 b = toWorld.MultiplyPoint3x4(VRPicking.Corner(bounds, i | bit));
                float distance = Vector3.Distance((a + b) * 0.5f, rig.HeadWorldPosition);
                DrawLine(a, b, Mathf.Max(k_MinLineWidth, k_LineWidthPerMeter * distance), mat, rig.Cameras);
            }
        }

        void DrawLine(Vector3 a, Vector3 b, float width, Material mat, Camera[] cams)
        {
            Vector3 d = b - a;
            if (d.sqrMagnitude < 1e-10f) return;
            DrawToEyes(m_Cube, Matrix4x4.TRS((a + b) * 0.5f, Quaternion.LookRotation(d), new Vector3(width, width, d.magnitude)), mat, cams);
        }

        static void DrawToEyes(Mesh mesh, Matrix4x4 matrix, Material mat, Camera[] cams)
        {
            foreach (var cam in cams)
                Graphics.DrawMesh(mesh, matrix, mat, VRCameraRig.Layer, cam, 0, null, false, false);
        }

        // Flat ribbon along the arc, widened sideways (perpendicular to travel, horizontal).
        void BuildRibbon(List<Vector3> pts)
        {
            m_Verts.Clear();
            m_Tris.Clear();
            for (int i = 0; i < pts.Count; i++)
            {
                Vector3 dir = i + 1 < pts.Count ? pts[i + 1] - pts[i] : pts[i] - pts[i - 1];
                Vector3 side = Vector3.Cross(dir, Vector3.up);
                if (side.sqrMagnitude < 1e-8f) side = Vector3.right;
                side = side.normalized * (k_ArcWidth * 0.5f);
                m_Verts.Add(pts[i] - side);
                m_Verts.Add(pts[i] + side);
                if (i > 0)
                {
                    int b = (i - 1) * 2;
                    m_Tris.Add(b); m_Tris.Add(b + 2); m_Tris.Add(b + 1);
                    m_Tris.Add(b + 1); m_Tris.Add(b + 2); m_Tris.Add(b + 3);
                }
            }
            m_Arc.Clear();
            m_Arc.SetVertices(m_Verts);
            m_Arc.SetTriangles(m_Tris, 0);
            m_Arc.RecalculateBounds();
        }

        public void Destroy()
        {
            m_ControllerModels.Destroy();
            Object.DestroyImmediate(m_Arc);
            if (m_ControllerMat) Object.DestroyImmediate(m_ControllerMat);
            if (m_ValidMat) Object.DestroyImmediate(m_ValidMat);
            if (m_InvalidMat) Object.DestroyImmediate(m_InvalidMat);
            if (m_HoverMat) Object.DestroyImmediate(m_HoverMat);
            if (m_SelectedMat) Object.DestroyImmediate(m_SelectedMat);
            if (m_PointMat) Object.DestroyImmediate(m_PointMat);
        }
    }
}
