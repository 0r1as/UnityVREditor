using System.IO;
using System.Runtime.InteropServices;
using UnityEngine;
using Valve.VR;

namespace MystaCloud.VREditor
{
    enum Hand { Left = 0, Right = 1 }

    struct ButtonState
    {
        public bool Held;
        public bool Pressed; // went down this frame

        public void Set(bool held)
        {
            Pressed = held && !Held;
            Held = held;
        }
    }

    struct HandState
    {
        public bool PoseValid;
        public Matrix4x4 TrackingPose; // tip pose in tracking space, Unity coordinates
        public ButtonState Select, Grab, StickClick;
        // The tracked device driving this hand's pose, and its raw pose (render models are placed
        // in this space, not the tip's). DeviceIndex is k_unTrackedDeviceIndexInvalid if unknown.
        public uint DeviceIndex;
        public bool DevicePoseValid;
        public Matrix4x4 DevicePose;   // tracking space, Unity coordinates
        public ulong Source;           // /user/hand/left or right input source handle
    }

    /// <summary>
    /// SteamVR Input: loads SteamVRInput/actions.json and reads the VR Editor actions each frame.
    /// If anything fails the view keeps running; only the controls are disabled.
    /// </summary>
    sealed class VRInput
    {
        const string k_ManifestFolder = "SteamVRInput";
        const string k_ActionSet = "/actions/vreditor";

        ulong m_ActionSet, m_Pose, m_Fly, m_StickClick, m_TeleportTurn, m_Select, m_Grab, m_Undo, m_Redo, m_Map, m_SavePoint, m_Haptic;
        readonly ulong[] m_HandSource = new ulong[2];
        readonly VRActiveActionSet_t[] m_ActiveSets = new VRActiveActionSet_t[1];
        bool m_LoggedUpdateError;

        public bool Ready { get; private set; }
        public readonly HandState[] Hands = new HandState[2];
        public Vector2 Fly;
        public bool FlyBoost => Hands[(int)Hand.Left].StickClick.Held;
        public Vector2 TeleportTurn;
        public ButtonState Undo, Redo, Map, SavePoint;

        /// <summary>Must be called after OpenVR.Init and before the first PollNextEvent.</summary>
        public static VRInput Create()
        {
            var input = new VRInput();
            input.Ready = input.Init();
            return input;
        }

        bool Init()
        {
            string manifest = VRPaths.Full(Path.Combine(k_ManifestFolder, "actions.json"));
            if (!File.Exists(manifest))
            {
                VRLog.Error($"SteamVR Input: action manifest missing at {manifest}; controls disabled");
                return false;
            }

            var input = OpenVR.Input;
            if (input == null)
            {
                VRLog.Error("SteamVR Input: IVRInput unavailable; controls disabled");
                return false;
            }

            var err = input.SetActionManifestPath(manifest);
            if (err != EVRInputError.None)
            {
                VRLog.Error($"SteamVR Input: SetActionManifestPath({manifest}) failed: {err}; controls disabled");
                return false;
            }

            bool ok = Handle(input.GetActionSetHandle(k_ActionSet, ref m_ActionSet), k_ActionSet)
                    & Handle(input.GetActionHandle(k_ActionSet + "/in/pose", ref m_Pose), "in/pose")
                    & Handle(input.GetActionHandle(k_ActionSet + "/in/fly", ref m_Fly), "in/fly")
                    & Handle(input.GetActionHandle(k_ActionSet + "/in/stick_click", ref m_StickClick), "in/stick_click")
                    & Handle(input.GetActionHandle(k_ActionSet + "/in/teleport_turn", ref m_TeleportTurn), "in/teleport_turn")
                    & Handle(input.GetActionHandle(k_ActionSet + "/in/select", ref m_Select), "in/select")
                    & Handle(input.GetActionHandle(k_ActionSet + "/in/grab", ref m_Grab), "in/grab")
                    & Handle(input.GetActionHandle(k_ActionSet + "/in/undo", ref m_Undo), "in/undo")
                    & Handle(input.GetActionHandle(k_ActionSet + "/in/redo", ref m_Redo), "in/redo")
                    & Handle(input.GetActionHandle(k_ActionSet + "/in/map", ref m_Map), "in/map")
                    & Handle(input.GetActionHandle(k_ActionSet + "/in/save_point", ref m_SavePoint), "in/save_point")
                    & Handle(input.GetActionHandle(k_ActionSet + "/out/haptic", ref m_Haptic), "out/haptic")
                    & Handle(input.GetInputSourceHandle("/user/hand/left", ref m_HandSource[0]), "/user/hand/left")
                    & Handle(input.GetInputSourceHandle("/user/hand/right", ref m_HandSource[1]), "/user/hand/right");
            if (!ok) return false;

            m_ActiveSets[0] = new VRActiveActionSet_t { ulActionSet = m_ActionSet };
            VRLog.Info($"SteamVR Input ready (manifest {manifest})");
            return true;
        }

        static bool Handle(EVRInputError err, string what)
        {
            if (err == EVRInputError.None) return true;
            VRLog.Error($"SteamVR Input: handle for {what} failed: {err}");
            return false;
        }

        /// <param name="devicePoses">This frame's GetDeviceToAbsoluteTrackingPose result (same prediction).</param>
        public void Update(float predictSeconds, TrackedDevicePose_t[] devicePoses)
        {
            Hands[0].PoseValid = Hands[1].PoseValid = false;
            Hands[0].DevicePoseValid = Hands[1].DevicePoseValid = false;
            Fly = TeleportTurn = Vector2.zero;
            if (!Ready) return;

            var input = OpenVR.Input;
            var err = input.UpdateActionState(m_ActiveSets, (uint)Marshal.SizeOf(typeof(VRActiveActionSet_t)));
            if (err != EVRInputError.None)
            {
                if (!m_LoggedUpdateError) VRLog.Error($"SteamVR Input: UpdateActionState failed: {err}");
                m_LoggedUpdateError = true;
                ReleaseButtons();
                return;
            }
            m_LoggedUpdateError = false;

            Fly = ReadAnalog(input, m_Fly);
            TeleportTurn = ReadAnalog(input, m_TeleportTurn);
            Undo.Set(ReadDigital(input, m_Undo));
            Redo.Set(ReadDigital(input, m_Redo));
            Map.Set(ReadDigital(input, m_Map));
            SavePoint.Set(ReadDigital(input, m_SavePoint));

            for (int h = 0; h < 2; h++)
            {
                Hands[h].Select.Set(ReadDigital(input, m_Select, m_HandSource[h]));
                Hands[h].Grab.Set(ReadDigital(input, m_Grab, m_HandSource[h]));
                Hands[h].StickClick.Set(ReadDigital(input, m_StickClick, m_HandSource[h]));

                var pose = new InputPoseActionData_t();
                err = input.GetPoseActionDataRelativeToNow(m_Pose, ETrackingUniverseOrigin.TrackingUniverseStanding, predictSeconds,
                    ref pose, (uint)Marshal.SizeOf(typeof(InputPoseActionData_t)), m_HandSource[h]);
                if (err == EVRInputError.None && pose.bActive && pose.pose.bPoseIsValid)
                {
                    Hands[h].PoseValid = true;
                    Hands[h].TrackingPose = VRCameraRig.ToUnity(pose.pose.mDeviceToAbsoluteTracking);
                }
                Hands[h].Source = m_HandSource[h];
                Hands[h].DeviceIndex = err == EVRInputError.None && pose.bActive ? DeviceOf(input, pose.activeOrigin, h) : OpenVR.k_unTrackedDeviceIndexInvalid;
                uint d = Hands[h].DeviceIndex;
                if (d < devicePoses.Length && devicePoses[d].bPoseIsValid)
                {
                    Hands[h].DevicePoseValid = true;
                    Hands[h].DevicePose = VRCameraRig.ToUnity(devicePoses[d].mDeviceToAbsoluteTracking);
                }
            }
        }

        readonly ulong[] m_OriginCache = new ulong[2];
        readonly uint[] m_DeviceCache = { OpenVR.k_unTrackedDeviceIndexInvalid, OpenVR.k_unTrackedDeviceIndexInvalid };

        uint DeviceOf(CVRInput input, ulong origin, int hand)
        {
            if (origin == OpenVR.k_ulInvalidInputValueHandle) return OpenVR.k_unTrackedDeviceIndexInvalid;
            if (origin == m_OriginCache[hand]) return m_DeviceCache[hand];
            var info = new InputOriginInfo_t();
            var err = input.GetOriginTrackedDeviceInfo(origin, ref info, (uint)Marshal.SizeOf(typeof(InputOriginInfo_t)));
            m_OriginCache[hand] = origin;
            m_DeviceCache[hand] = err == EVRInputError.None ? info.trackedDeviceIndex : OpenVR.k_unTrackedDeviceIndexInvalid;
            return m_DeviceCache[hand];
        }

        void ReleaseButtons()
        {
            Undo.Set(false);
            Redo.Set(false);
            Map.Set(false);
            SavePoint.Set(false);
            for (int h = 0; h < 2; h++)
            {
                Hands[h].Select.Set(false);
                Hands[h].Grab.Set(false);
                Hands[h].StickClick.Set(false);
            }
        }

        public void Pulse(Hand hand, float seconds = 0.05f, float amplitude = 0.6f)
        {
            if (!Ready) return;
            OpenVR.Input.TriggerHapticVibrationAction(m_Haptic, 0f, seconds, 160f, amplitude, m_HandSource[(int)hand]);
        }

        static Vector2 ReadAnalog(CVRInput input, ulong action)
        {
            var d = new InputAnalogActionData_t();
            var err = input.GetAnalogActionData(action, ref d, (uint)Marshal.SizeOf(typeof(InputAnalogActionData_t)), OpenVR.k_ulInvalidInputValueHandle);
            return err == EVRInputError.None && d.bActive ? new Vector2(d.x, d.y) : Vector2.zero;
        }

        static bool ReadDigital(CVRInput input, ulong action, ulong source = OpenVR.k_ulInvalidInputValueHandle)
        {
            var d = new InputDigitalActionData_t();
            var err = input.GetDigitalActionData(action, ref d, (uint)Marshal.SizeOf(typeof(InputDigitalActionData_t)), source);
            return err == EVRInputError.None && d.bActive && d.bState;
        }
    }
}
