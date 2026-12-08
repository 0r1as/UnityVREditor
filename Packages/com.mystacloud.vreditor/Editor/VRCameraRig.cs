using UnityEditor;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using Valve.VR;

namespace MystaCloud.VREditor
{
    /// <summary>
    /// Hidden (HideAndDontSave) rig with one disabled camera per eye. Cameras are posed and
    /// rendered manually from the editor tick, so nothing is added to or dirties the user's scene.
    /// </summary>
    sealed class VRCameraRig
    {
        const float k_Near = 0.05f;
        const float k_Far = 1000f;
        float m_Near = k_Near, m_Far = k_Far;

        /// <summary>Layer for everything the VR Editor draws itself; in Play Mode the eyes see only this layer.</summary>
        public const int Layer = 31;
        static readonly Color k_VoidColor = new Color(0.012f, 0.012f, 0.016f);

        /// <summary>Set before Start to put the rig back where it was (after Play Mode) instead of at the Scene View camera.</summary>
        public static Matrix4x4? StartPose;

        readonly GameObject m_Root;
        readonly Camera[] m_Cameras = new Camera[2];
        readonly RenderTexture[] m_Targets = new RenderTexture[2];
        bool m_OriginPlaced;

        Matrix4x4 m_HeadLocal = Matrix4x4.identity; // head pose in tracking space (Unity coords)

        public RenderTexture LeftTexture => m_Targets[0];
        public RenderTexture RightTexture => m_Targets[1];
        public Transform Root => m_Root.transform;
        public Camera[] Cameras => m_Cameras;
        /// <summary>This frame's head pose in tracking space (standing, Unity coordinates).</summary>
        public Matrix4x4 HeadLocal => m_HeadLocal;
        public Vector3 HeadWorldPosition => Root.TransformPoint(m_HeadLocal.GetColumn(3));

        /// <summary>Tracking-space pose (Unity coords) → world.</summary>
        public Matrix4x4 TrackingToWorld(Matrix4x4 tracking) => Root.localToWorldMatrix * tracking;

        /// <summary>Compass direction the head faces, in degrees (0 = +Z).</summary>
        public float HeadYaw
        {
            get
            {
                Vector3 f = Root.rotation * RotationOf(m_HeadLocal) * Vector3.forward;
                return Mathf.Atan2(f.x, f.z) * Mathf.Rad2Deg;
            }
        }

        /// <summary>Turns the rig around the head so the head faces <paramref name="yaw"/>.</summary>
        public void SetHeadYaw(float yaw) => RotateAroundHead(Mathf.DeltaAngle(HeadYaw, yaw));

        public void Translate(Vector3 worldDelta) => Root.position += worldDelta;

        /// <summary>Turns the rig about the vertical axis through the head, so the user stays in place.</summary>
        public void RotateAroundHead(float yawDegrees) => Root.RotateAround(HeadWorldPosition, Vector3.up, yawDegrees);

        /// <summary>Moves the rig so the head is horizontally above <paramref name="floorPoint"/> and the physical floor is at its height.</summary>
        public void TeleportHeadTo(Vector3 floorPoint)
        {
            Vector3 head = HeadWorldPosition;
            Root.position += new Vector3(floorPoint.x - head.x, 0f, floorPoint.z - head.z);
            Root.position = new Vector3(Root.position.x, floorPoint.y, Root.position.z);
        }

        /// <summary>Play Mode in a flat screen: a dark, empty room with only our own things in it.</summary>
        public void SetVoid(bool on)
        {
            foreach (var cam in m_Cameras)
            {
                cam.clearFlags = on ? CameraClearFlags.SolidColor : CameraClearFlags.Skybox;
                cam.backgroundColor = k_VoidColor;
                cam.cullingMask = on ? 1 << Layer : ~0;
            }
        }

        /// <summary>
        /// Play Mode, VR game: the eyes see what the game's camera sees (its layers, background and clip planes),
        /// plus our own layer while <paramref name="ours"/> (a message is showing).
        /// </summary>
        public void MatchGameCamera(Camera game, bool ours)
        {
            int mask = game.cullingMask & ~(1 << Layer);
            if (ours) mask |= 1 << Layer;
            m_Near = Mathf.Max(0.01f, game.nearClipPlane);
            m_Far = Mathf.Max(m_Near + 1f, game.farClipPlane);
            foreach (var cam in m_Cameras)
            {
                cam.cullingMask = mask;
                cam.clearFlags = game.clearFlags;
                cam.backgroundColor = game.backgroundColor;
                cam.nearClipPlane = m_Near;
                cam.farClipPlane = m_Far;
            }
        }

        /// <summary>Play Mode, VR game: tracking space is the game's XR rig (the parent of its camera).</summary>
        public void SetTrackingSpace(Transform space)
        {
            if (space == null) Root.SetPositionAndRotation(Vector3.zero, Quaternion.identity);
            else Root.SetPositionAndRotation(space.position, space.rotation);
            Root.localScale = space == null ? Vector3.one : space.lossyScale;
            m_OriginPlaced = true;
        }

        public static VRCameraRig Create(CVRSystem system)
        {
            uint w = 0, h = 0;
            system.GetRecommendedRenderTargetSize(ref w, ref h);
            if (w == 0 || h == 0)
            {
                VRLog.Error($"OpenVR returned an invalid recommended render target size ({w}x{h})");
                return null;
            }
            var rig = new VRCameraRig((int)w, (int)h);
            if (!rig.m_Targets[0].IsCreated() || !rig.m_Targets[1].IsCreated())
            {
                VRLog.Error($"Failed to create {w}x{h} eye RenderTextures");
                rig.Destroy();
                return null;
            }
            VRLog.Info($"Eye render targets {w}x{h} (R8G8B8A8_SRGB, no MSAA)");
            return rig;
        }

        VRCameraRig(int width, int height)
        {
            m_Root = EditorUtility.CreateGameObjectWithHideFlags("VREditorRig", HideFlags.HideAndDontSave);
            for (int eye = 0; eye < 2; eye++)
            {
                var go = EditorUtility.CreateGameObjectWithHideFlags(eye == 0 ? "VREditorEyeLeft" : "VREditorEyeRight",
                    HideFlags.HideAndDontSave, typeof(Camera));
                go.transform.SetParent(m_Root.transform, false);

                var cam = go.GetComponent<Camera>();
                cam.enabled = false; // rendered manually, never by the editor loop
                cam.cameraType = CameraType.Game;
                cam.nearClipPlane = k_Near;
                cam.farClipPlane = k_Far;
                cam.clearFlags = CameraClearFlags.Skybox;
                cam.allowHDR = true;
                cam.allowMSAA = false;
                cam.stereoTargetEye = StereoTargetEyeMask.None;
                m_Cameras[eye] = cam;

                var desc = new RenderTextureDescriptor(width, height, GraphicsFormat.R8G8B8A8_SRGB, 24)
                {
                    msaaSamples = 1,
                    useMipMap = false,
                };
                var rt = new RenderTexture(desc)
                {
                    name = go.name + "RT",
                    hideFlags = HideFlags.HideAndDontSave,
                };
                rt.Create();
                m_Targets[eye] = rt;
                cam.targetTexture = rt;
            }
        }

        /// <summary>Stores this frame's head pose; on the first one, places the rig at the Scene View camera.</summary>
        public void SetHeadPose(in TrackedDevicePose_t hmd)
        {
            m_HeadLocal = ToUnity(hmd.mDeviceToAbsoluteTracking);
            if (!m_OriginPlaced)
            {
                if (StartPose is Matrix4x4 start)
                {
                    m_Root.transform.SetPositionAndRotation(start.GetColumn(3), start.rotation);
                    StartPose = null;
                }
                else PlaceOrigin(m_HeadLocal.GetColumn(3), RotationOf(m_HeadLocal));
                m_OriginPlaced = true;
            }
        }

        /// <summary>Stored head pose + per-eye offsets/projections → eye cameras (children of the rig root).</summary>
        public void UpdateCameras(CVRSystem system)
        {
            var head = m_HeadLocal;
            for (int eye = 0; eye < 2; eye++)
            {
                var vrEye = eye == 0 ? EVREye.Eye_Left : EVREye.Eye_Right;
                var eyeToHead = ToUnity(system.GetEyeToHeadTransform(vrEye));
                var local = head * eyeToHead;

                var t = m_Cameras[eye].transform;
                t.localPosition = local.GetColumn(3);
                t.localRotation = RotationOf(local);

                float l = 0, r = 0, top = 0, bottom = 0;
                system.GetProjectionRaw(vrEye, ref l, ref r, ref top, ref bottom);
                // OpenVR's raw tangents are y-down: its "top" is the GL bottom edge and vice versa
                // (same mapping as hellovr's ComposeProjection).
                var proj = Matrix4x4.Frustum(l * m_Near, r * m_Near, top * m_Near, bottom * m_Near, m_Near, m_Far);
                m_Cameras[eye].projectionMatrix = proj;
                m_Cameras[eye].nonJitteredProjectionMatrix = proj;
            }
        }

        /// <summary>Puts the user's eyes where the Scene View camera is (including its height), facing the same way.</summary>
        void PlaceOrigin(Vector3 headPos, Quaternion headRot)
        {
            var sv = SceneView.lastActiveSceneView;
            if (sv == null && SceneView.sceneViews.Count > 0) sv = SceneView.sceneViews[0] as SceneView;
            Vector3 target = sv != null && sv.camera != null ? sv.camera.transform.position : new Vector3(0f, headPos.y, 0f);
            float targetYaw = sv != null && sv.camera != null ? sv.camera.transform.eulerAngles.y : 0f;

            var rigRot = Quaternion.Euler(0f, targetYaw - headRot.eulerAngles.y, 0f);
            var rigPos = target - rigRot * headPos; // the head (tracking space) lands exactly on the camera

            m_Root.transform.SetPositionAndRotation(rigPos, rigRot);
            VRLog.Info($"Rig placed: eyes at {target} yaw {targetYaw:F0} ({(sv != null ? "Scene View camera" : "no Scene View open")}), floor at world y {rigPos.y:F2}");
        }

        public void Render()
        {
            for (int eye = 0; eye < 2; eye++)
            {
                var cam = m_Cameras[eye];
#if UNITY_2022_2_OR_NEWER
                var req = new RenderPipeline.StandardRequest { destination = m_Targets[eye] };
                if (RenderPipeline.SupportsRenderRequest(cam, req))
                {
                    RenderPipeline.SubmitRenderRequest(cam, req);
                    continue;
                }
#endif
                cam.Render(); // renders into cam.targetTexture (the eye target)
            }
        }

        public void Destroy()
        {
            for (int eye = 0; eye < 2; eye++)
            {
                if (m_Cameras[eye] != null) m_Cameras[eye].targetTexture = null;
                if (m_Targets[eye] != null)
                {
                    m_Targets[eye].Release();
                    Object.DestroyImmediate(m_Targets[eye]);
                    m_Targets[eye] = null;
                }
            }
            if (m_Root != null) Object.DestroyImmediate(m_Root);
        }

        /// <summary>Destroys rigs left behind by a previous domain (their C# owner is gone).</summary>
        /// <summary>Hidden objects of ours left by a previous domain (e.g. after a failed Stop).</summary>
        public static void DestroyOrphans()
        {
            static bool Ours(Object o, params string[] prefixes) =>
                o != null && (o.hideFlags & HideFlags.DontSave) != 0 && System.Array.Exists(prefixes, o.name.StartsWith);

            foreach (var go in Resources.FindObjectsOfTypeAll<GameObject>())
                if (go != null && go.transform.parent == null && Ours(go, "VREditorRig", "VREditorPanel_"))
                    Object.DestroyImmediate(go);
            foreach (var ps in Resources.FindObjectsOfTypeAll<UnityEngine.UIElements.PanelSettings>())
                if (Ours(ps, "VREditorPanelSettings_")) Object.DestroyImmediate(ps);
            foreach (var m in Resources.FindObjectsOfTypeAll<Material>())
                if (Ours(m, "VREditorVisual", "VREditorPanel", "VREditorMap")) Object.DestroyImmediate(m);
            foreach (var mesh in Resources.FindObjectsOfTypeAll<Mesh>())
                if (Ours(mesh, "VREditorTeleportArc", "VREditorBakedSkin")) Object.DestroyImmediate(mesh);
            foreach (var rt in Resources.FindObjectsOfTypeAll<RenderTexture>())
                if (Ours(rt, "VREditorEye", "VREditorPanel_"))
                {
                    rt.Release();
                    Object.DestroyImmediate(rt);
                }
        }

        // OpenVR is right-handed (−Z forward), Unity left-handed (+Z forward): negate Z.
        internal static Matrix4x4 ToUnity(HmdMatrix34_t p)
        {
            var m = Matrix4x4.identity;
            m.m00 = p.m0;  m.m01 = p.m1;  m.m02 = -p.m2;  m.m03 = p.m3;
            m.m10 = p.m4;  m.m11 = p.m5;  m.m12 = -p.m6;  m.m13 = p.m7;
            m.m20 = -p.m8; m.m21 = -p.m9; m.m22 = p.m10;  m.m23 = -p.m11;
            return m;
        }

        internal static Quaternion RotationOf(Matrix4x4 m) => Quaternion.LookRotation(m.GetColumn(2), m.GetColumn(1));
    }
}
