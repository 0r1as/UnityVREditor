using System.Collections.Generic;
using UnityEngine;

namespace James.VREditor
{
    /// <summary>
    /// Controller boxes and the teleport arc, drawn with Graphics.DrawMesh into the eye cameras
    /// only: no GameObjects, so nothing shows in the Scene View, Hierarchy or saved scenes.
    /// </summary>
    sealed class VRVisuals
    {
        const float k_ArcWidth = 0.02f;
        static readonly Color k_ControllerColor = new Color(0.85f, 0.85f, 0.9f);
        static readonly Color k_ValidColor = new Color(0.1f, 0.85f, 1f);
        static readonly Color k_InvalidColor = new Color(1f, 0.2f, 0.2f);

        readonly Mesh m_Cube = Resources.GetBuiltinResource<Mesh>("Cube.fbx");
        readonly Mesh m_Cylinder = Resources.GetBuiltinResource<Mesh>("Cylinder.fbx");
        readonly Mesh m_Arc;
        readonly Material m_ControllerMat, m_ValidMat, m_InvalidMat;
        readonly List<Vector3> m_Verts = new List<Vector3>();
        readonly List<int> m_Tris = new List<int>();

        public VRVisuals()
        {
            m_Arc = new Mesh { name = "VREditorTeleportArc", hideFlags = HideFlags.HideAndDontSave };
            m_Arc.MarkDynamic();
            m_ControllerMat = CreateMaterial(k_ControllerColor);
            m_ValidMat = CreateMaterial(k_ValidColor);
            m_InvalidMat = CreateMaterial(k_InvalidColor);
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

        public void Draw(VRCameraRig rig, VRInput input, VRLocomotion locomotion)
        {
            if (m_ControllerMat == null) return;
            var cams = rig.Cameras;

            for (int h = 0; h < 2; h++)
            {
                if (!input.Hands[h].PoseValid) continue;
                // Box behind the tip pose: 3 x 3 x 12 cm, front face at the tip.
                Matrix4x4 m = rig.TrackingToWorld(input.Hands[h].TrackingPose)
                              * Matrix4x4.TRS(new Vector3(0f, 0f, -0.06f), Quaternion.identity, new Vector3(0.03f, 0.03f, 0.12f));
                DrawToEyes(m_Cube, m, m_ControllerMat, cams);
            }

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

        static void DrawToEyes(Mesh mesh, Matrix4x4 matrix, Material mat, Camera[] cams)
        {
            foreach (var cam in cams)
                Graphics.DrawMesh(mesh, matrix, mat, 0, cam, 0, null, false, false);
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
            Object.DestroyImmediate(m_Arc);
            if (m_ControllerMat) Object.DestroyImmediate(m_ControllerMat);
            if (m_ValidMat) Object.DestroyImmediate(m_ValidMat);
            if (m_InvalidMat) Object.DestroyImmediate(m_InvalidMat);
        }
    }
}
