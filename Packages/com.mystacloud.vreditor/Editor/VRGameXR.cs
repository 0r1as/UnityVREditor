using System;
using System.Reflection;
using UnityEngine;

namespace MystaCloud.VREditor
{
    /// <summary>
    /// Play Mode, VR game, when its own XR can't run here (Unity's OpenXR plug-in has no Linux editor version):
    /// the VR Editor plays the part of the XR runtime. The headset and controllers become Input System XR devices
    /// (an XR HMD and two XR controllers, the same paths OpenXR's devices answer to, e.g. &lt;XRController&gt;{LeftHand}/trigger),
    /// so the game's XR Origin, TrackedPoseDrivers and XR Interaction Toolkit move and react as usual, and the
    /// eyes are rendered from the game's XR rig.
    /// </summary>
    sealed class VRGameXR : IDisposable
    {
        public struct HeadFrame
        {
            public bool Tracked;
            public Vector3 Position, LeftEyePosition, RightEyePosition;
            public Quaternion Rotation;
        }

        public struct ControllerFrame
        {
            public bool Tracked;
            public Vector3 DevicePosition, PointerPosition;   // grip and aim poses, tracking space
            public Quaternion DeviceRotation, PointerRotation;
            public Vector2 Stick;
            public float Trigger, Grip;
            public bool Primary, Secondary, Menu, StickClick;
        }

        /// <summary>Feeds the virtual XR devices; Set is called every VR frame.</summary>
        public interface IBackend : IDisposable
        {
            void Set(in HeadFrame head, in ControllerFrame left, in ControllerFrame right);
        }

        /// <summary>Set by the Input System bridge when that package (and the XR module) is installed.</summary>
        public static Func<IBackend> InputSystemBackend;

        static readonly Type s_Origin = Type.GetType("Unity.XR.CoreUtils.XROrigin, Unity.XR.CoreUtils");

        readonly IBackend m_Backend;
        Camera m_Camera;
        double m_NextFind;
        bool m_LoggedCamera;

        /// <summary>Why the game can't see the headset and controllers (null if it can).</summary>
        public string Problem { get; }

        /// <summary>The game's XR camera (its XR Origin's, else the main camera); null until the scene has one.</summary>
        public Camera Camera => m_Camera;

        /// <summary>The game's tracking space: its camera's parent (the XR Origin's Camera Offset).</summary>
        public Transform Space => m_Camera != null ? m_Camera.transform.parent : null;

        public VRGameXR()
        {
            try { m_Backend = InputSystemBackend?.Invoke(); }
            catch (Exception e) { VRLog.Warn($"Play: XR devices for the game: {e.Message}"); }
            Problem = m_Backend == null
                ? "The game can't see the VR controllers: it needs Unity's Input System package (with the XR module) for that. You can still look around."
                : null;
            if (m_Backend != null) VRLog.Info("Play: the headset and controllers are Input System XR devices for the game");
            else VRLog.Warn(Problem);
        }

        /// <summary>Looks for the game's camera now and then (scenes load, rigs get spawned).</summary>
        public void Update(double now)
        {
            if (m_Camera != null && m_Camera.isActiveAndEnabled) return;
            if (now < m_NextFind) return;
            m_NextFind = now + 0.5;
            m_Camera = FindCamera(out string how);
            if (m_Camera != null)
            {
                VRLog.Info($"Play: showing the game through '{m_Camera.name}' ({how})");
                m_LoggedCamera = false;
            }
            else if (!m_LoggedCamera)
            {
                VRLog.Warn("Play: the game has no camera yet; showing nothing until it does");
                m_LoggedCamera = true;
            }
        }

        static Camera FindCamera(out string how)
        {
            how = null;
            if (s_Origin != null)
            {
#if UNITY_2023_1_OR_NEWER
                var origin = UnityEngine.Object.FindAnyObjectByType(s_Origin) as Component;
#else
                var origin = UnityEngine.Object.FindObjectOfType(s_Origin) as Component;
#endif
                if (origin != null)
                {
                    var cam = s_Origin.GetProperty("Camera", BindingFlags.Instance | BindingFlags.Public)?.GetValue(origin) as Camera;
                    if (cam != null && cam.isActiveAndEnabled)
                    {
                        // Our tracking is standing (floor) space, as OpenXR's floor mode: the Camera Offset sits on
                        // the floor. With no XR running, the XR Origin leaves it at its default height instead.
                        var offset = s_Origin.GetProperty("CameraFloorOffsetObject", BindingFlags.Instance | BindingFlags.Public)?.GetValue(origin) as GameObject;
                        if (offset != null && offset.transform == cam.transform.parent)
                        {
                            var p = offset.transform.localPosition;
                            offset.transform.localPosition = new Vector3(p.x, 0f, p.z);
                        }
                        how = $"the XR Origin '{origin.name}'";
                        return cam;
                    }
                }
            }
            var main = Camera.main;
            if (main != null) how = "the main camera";
            return main;
        }

        public void Set(in HeadFrame head, in ControllerFrame left, in ControllerFrame right) => m_Backend?.Set(head, left, right);

        public void Dispose() => m_Backend?.Dispose();
    }
}
