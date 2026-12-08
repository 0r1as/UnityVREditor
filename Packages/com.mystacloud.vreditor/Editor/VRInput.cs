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
        // Play Mode only: OpenXR-style grip and aim poses (tracking space), for VR games.
        public bool GripValid, AimValid;
        public Matrix4x4 GripPose, AimPose;
    }

    /// <summary>
    /// SteamVR Input: loads SteamVRInput/actions.json and reads the VR Editor actions each frame.
    /// If anything fails the view keeps running; only the controls are disabled.
    /// </summary>
    sealed class VRInput
    {
        const string k_ManifestFolder = "SteamVRInput";
        const string k_ActionSet = "/actions/vreditor";
        const string k_PlaySet = "/actions/vreditor_play";
        static readonly string[] k_PadButtons = { "a", "b", "x", "y", "lb", "rb", "back", "start", "guide", "ls_click", "rs_click" };

        ulong m_ActionSet, m_Pose, m_Fly, m_StickClick, m_TeleportTurn, m_Select, m_Grab, m_Undo, m_Redo, m_Map, m_SavePoint, m_Haptic;
        readonly ulong[] m_HandSource = new ulong[2];
        readonly VRActiveActionSet_t[] m_ActiveSets = new VRActiveActionSet_t[1];
        readonly VRActiveActionSet_t[] m_PlaySets = new VRActiveActionSet_t[2];
        ulong m_GripPose, m_AimPose, m_PadLg, m_PadRg;

        /// <summary>Play Mode: analog grip per hand (0..1), for VR games; -1 if the bindings have none.</summary>
        public readonly float[] Grip = { -1f, -1f };
        ulong m_PlaySet, m_PadLs, m_PadRs, m_PadLt, m_PadRt, m_PadUp, m_PadDown, m_PadLeft, m_PadRight;
        readonly ulong[] m_PadButtonActions = new ulong[k_PadButtons.Length];
        bool m_PlayReady;

        /// <summary>Play Mode: the controllers are also a gamepad (read into <see cref="Pad"/>).</summary>
        public bool PlayMode;
        public VREditorNative.PadState Pad;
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
            m_PlaySets[0] = m_ActiveSets[0];
            m_PlayReady = InitPlay(input);
            VRLog.Info($"SteamVR Input ready (manifest {manifest})");
            return true;
        }

        bool InitPlay(CVRInput input)
        {
            string a = k_PlaySet + "/in/";
            bool ok = Handle(input.GetActionSetHandle(k_PlaySet, ref m_PlaySet), k_PlaySet)
                    & Handle(input.GetActionHandle(a + "ls", ref m_PadLs), "ls")
                    & Handle(input.GetActionHandle(a + "rs", ref m_PadRs), "rs")
                    & Handle(input.GetActionHandle(a + "lt", ref m_PadLt), "lt")
                    & Handle(input.GetActionHandle(a + "rt", ref m_PadRt), "rt")
                    & Handle(input.GetActionHandle(a + "dpad_up", ref m_PadUp), "dpad_up")
                    & Handle(input.GetActionHandle(a + "dpad_down", ref m_PadDown), "dpad_down")
                    & Handle(input.GetActionHandle(a + "dpad_left", ref m_PadLeft), "dpad_left")
                    & Handle(input.GetActionHandle(a + "dpad_right", ref m_PadRight), "dpad_right");
            for (int i = 0; i < k_PadButtons.Length; i++)
                if (k_PadButtons[i] != "guide") ok &= Handle(input.GetActionHandle(a + k_PadButtons[i], ref m_PadButtonActions[i]), k_PadButtons[i]);
            m_PlaySets[1] = new VRActiveActionSet_t { ulActionSet = m_PlaySet };
            // Optional: older manifests (or bindings) without them fall back to the tip pose.
            if (input.GetActionHandle(a + "grip_pose", ref m_GripPose) != EVRInputError.None) m_GripPose = 0;
            if (input.GetActionHandle(a + "aim_pose", ref m_AimPose) != EVRInputError.None) m_AimPose = 0;
            if (input.GetActionHandle(a + "lg", ref m_PadLg) != EVRInputError.None) m_PadLg = 0;
            if (input.GetActionHandle(a + "rg", ref m_PadRg) != EVRInputError.None) m_PadRg = 0;
            return ok;
        }

        void ReadPad(CVRInput input)
        {
            Vector2 ls = ReadAnalog(input, m_PadLs), rs = ReadAnalog(input, m_PadRs);
            Pad.lx = Axis(ls.x); Pad.ly = Axis(ls.y);
            Pad.rx = Axis(rs.x); Pad.ry = Axis(rs.y);
            Pad.lt = (byte)Mathf.RoundToInt(Mathf.Clamp01(ReadAnalog(input, m_PadLt).x) * 255f);
            Pad.rt = (byte)Mathf.RoundToInt(Mathf.Clamp01(ReadAnalog(input, m_PadRt).x) * 255f);
            Pad.dpadX = (sbyte)((ReadDigital(input, m_PadRight) ? 1 : 0) - (ReadDigital(input, m_PadLeft) ? 1 : 0));
            Pad.dpadY = (sbyte)((ReadDigital(input, m_PadUp) ? 1 : 0) - (ReadDigital(input, m_PadDown) ? 1 : 0));
            uint buttons = 0;
            for (int i = 0; i < k_PadButtons.Length; i++)
                if (m_PadButtonActions[i] != 0 && ReadDigital(input, m_PadButtonActions[i])) buttons |= 1u << i;
            Pad.buttons = buttons;
            Grip[0] = m_PadLg != 0 ? Mathf.Clamp01(ReadAnalog(input, m_PadLg).x) : -1f;
            Grip[1] = m_PadRg != 0 ? Mathf.Clamp01(ReadAnalog(input, m_PadRg).x) : -1f;
        }

        static short Axis(float v) => (short)Mathf.RoundToInt(Mathf.Clamp(v, -1f, 1f) * 32767f);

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
            Hands[0].GripValid = Hands[1].GripValid = Hands[0].AimValid = Hands[1].AimValid = false;
            Fly = TeleportTurn = Vector2.zero;
            if (!Ready) return;

            var input = OpenVR.Input;
            bool play = PlayMode && m_PlayReady;
            var err = input.UpdateActionState(play ? m_PlaySets : m_ActiveSets, (uint)Marshal.SizeOf(typeof(VRActiveActionSet_t)));
            if (err != EVRInputError.None)
            {
                if (!m_LoggedUpdateError) VRLog.Error($"SteamVR Input: UpdateActionState failed: {err}");
                m_LoggedUpdateError = true;
                ReleaseButtons();
                Pad = default;
                return;
            }
            m_LoggedUpdateError = false;
            if (play) ReadPad(input);
            else Pad = default;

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
                if (play)
                {
                    Hands[h].GripValid = ReadPose(input, m_GripPose, predictSeconds, m_HandSource[h], out Hands[h].GripPose);
                    Hands[h].AimValid = ReadPose(input, m_AimPose, predictSeconds, m_HandSource[h], out Hands[h].AimPose);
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

        static bool ReadPose(CVRInput input, ulong action, float predictSeconds, ulong source, out Matrix4x4 pose)
        {
            pose = Matrix4x4.identity;
            if (action == 0) return false;
            var data = new InputPoseActionData_t();
            var err = input.GetPoseActionDataRelativeToNow(action, ETrackingUniverseOrigin.TrackingUniverseStanding, predictSeconds,
                ref data, (uint)Marshal.SizeOf(typeof(InputPoseActionData_t)), source);
            if (err != EVRInputError.None || !data.bActive || !data.pose.bPoseIsValid) return false;
            pose = VRCameraRig.ToUnity(data.pose.mDeviceToAbsoluteTracking);
            return true;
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
