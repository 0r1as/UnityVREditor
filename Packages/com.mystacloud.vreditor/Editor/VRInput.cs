using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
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
        public bool StickTap;          // this frame: the stick was clicked and let go quickly, without tilting it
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
        // Each hand's real controller (device path, 0: none), and hand-tracking devices (any driver; Steam
        // Link's pretend to be Quest 2 controllers), which are ignored. Rescanned every second.
        readonly ulong[] m_Controller = new ulong[2];
        readonly uint[] m_ControllerDevice = { OpenVR.k_unTrackedDeviceIndexInvalid, OpenVR.k_unTrackedDeviceIndexInvalid };
        readonly HashSet<uint> m_HandTrackers = new HashSet<uint>();
        readonly bool[] m_HandTracked = new bool[2]; // a hand-tracking device claims this hand
        bool m_LoggedOriginsError;
        readonly ulong[] m_Origins = new ulong[16];
        double m_NextScan;
        readonly VRActiveActionSet_t[] m_ActiveSets = new VRActiveActionSet_t[1];
        readonly VRActiveActionSet_t[] m_PlaySets = new VRActiveActionSet_t[2];
        ulong m_GripPose, m_AimPose, m_PadLg, m_PadRg;
        ulong m_DevicePose; // optional: /pose/raw, for when SteamVR marks the device's own pose invalid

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
        /// <summary>Left trigger held: fly 4x faster. Pulled while already flying, it doesn't also select.</summary>
        public bool FlyBoost => m_LeftTrigger;
        bool m_LeftTrigger, m_TriggerBoosting;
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
            if (input.GetActionHandle(k_ActionSet + "/in/device_pose", ref m_DevicePose) != EVRInputError.None) m_DevicePose = 0;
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

            ScanControllers(input);
            // With a real controller per hand, the buttons not tied to a hand come from that hand's controller too (left:
            // fly, map, save point; right: turn/teleport, undo, redo), so hand tracking can't press them.
            ulong left = m_Controller[0], right = m_Controller[1];
            bool ignoreLeft = HandIgnored(0), ignoreRight = HandIgnored(1);
            Fly = ignoreLeft ? Vector2.zero : ReadAnalog(input, m_Fly, left);
            TeleportTurn = ignoreRight ? Vector2.zero : ReadAnalog(input, m_TeleportTurn, right);
            Undo.Set(!ignoreRight && ReadDigital(input, m_Undo, right));
            Redo.Set(!ignoreRight && ReadDigital(input, m_Redo, right));
            Map.Set(!ignoreLeft && ReadDigital(input, m_Map, left));
            SavePoint.Set(!ignoreLeft && ReadDigital(input, m_SavePoint, left));

            for (int h = 0; h < 2; h++)
            {
                ulong source = m_Controller[h] != 0 ? m_Controller[h] : m_HandSource[h];
                // Hand tracking (last frame's device) is ignored: the hand counts as not there.
                bool ignored = HandIgnored(h);
                bool trigger = !ignored && ReadDigital(input, m_Select, source);
                if (h == 0)
                {
                    // Pulled while flying (left stick tilted): it's the speed boost, not a click, until let go.
                    if (trigger && !m_LeftTrigger && Fly.magnitude > k_FlyTilt) m_TriggerBoosting = true;
                    if (!trigger) m_TriggerBoosting = false;
                    m_LeftTrigger = trigger;
                    if (m_TriggerBoosting) trigger = false;
                }
                Hands[h].Select.Set(trigger);
                Hands[h].Grab.Set(!ignored && ReadDigital(input, m_Grab, source));
                Hands[h].StickClick.Set(!ignored && ReadDigital(input, m_StickClick, source));
                UpdateStickTap(h, h == 0 ? Fly : TeleportTurn);

                var pose = new InputPoseActionData_t();
                err = input.GetPoseActionDataRelativeToNow(m_Pose, ETrackingUniverseOrigin.TrackingUniverseStanding, predictSeconds,
                    ref pose, (uint)Marshal.SizeOf(typeof(InputPoseActionData_t)), source);
                if (ignored && err == EVRInputError.None && pose.bActive) DeviceOf(input, pose.activeOrigin, h); // notice when it's back to a controller
                if (ignored) continue;
                if (err == EVRInputError.None && pose.bActive && pose.pose.bPoseIsValid)
                {
                    Hands[h].PoseValid = true;
                    Hands[h].TrackingPose = VRCameraRig.ToUnity(pose.pose.mDeviceToAbsoluteTracking);
                }
                if (play)
                {
                    Hands[h].GripValid = ReadPose(input, m_GripPose, predictSeconds, source, out Hands[h].GripPose);
                    Hands[h].AimValid = ReadPose(input, m_AimPose, predictSeconds, source, out Hands[h].AimPose);
                }
                Hands[h].Source = source;
                // The controller we read from is the device (its model, its raw pose); otherwise ask SteamVR.
                Hands[h].DeviceIndex = m_Controller[h] != 0 ? m_ControllerDevice[h]
                    : err == EVRInputError.None && pose.bActive ? DeviceOf(input, pose.activeOrigin, h) : OpenVR.k_unTrackedDeviceIndexInvalid;
                if (m_Controller[h] != 0 && m_DeviceCache[h] != m_ControllerDevice[h])
                {
                    m_OriginCache[h] = 0;
                    m_DeviceCache[h] = m_ControllerDevice[h];
                    LogDevice(h, m_ControllerDevice[h], "");
                }
                uint d = Hands[h].DeviceIndex;
                if (d < devicePoses.Length && devicePoses[d].bPoseIsValid)
                {
                    Hands[h].DevicePoseValid = true;
                    Hands[h].DevicePose = VRCameraRig.ToUnity(devicePoses[d].mDeviceToAbsoluteTracking);
                }
                else
                {
                    // Some runtimes (SteamVR beta with Steam Link on Quest) mark the controller's device pose invalid
                    // while its input poses work: the raw pose action is the same pose.
                    Hands[h].DevicePoseValid = ReadPose(input, m_DevicePose, predictSeconds, source, out Hands[h].DevicePose);
                }
            }
        }

        const float k_FlyTilt = 0.1f; // the fly stick's deadzone (VRLocomotion)
        const double k_TapSeconds = 0.35;
        const float k_TapMaxTilt = 0.3f;
        readonly double[] m_StickDownTime = new double[2];
        readonly float[] m_StickTilt = new float[2];
        readonly bool[] m_StickWasHeld = new bool[2];

        void UpdateStickTap(int h, Vector2 stick)
        {
            ref var hand = ref Hands[h];
            double now = EditorApplication.timeSinceStartup;
            if (hand.StickClick.Pressed) { m_StickDownTime[h] = now; m_StickTilt[h] = 0f; }
            if (hand.StickClick.Held) m_StickTilt[h] = Mathf.Max(m_StickTilt[h], stick.magnitude);
            hand.StickTap = m_StickWasHeld[h] && !hand.StickClick.Held && now - m_StickDownTime[h] < k_TapSeconds && m_StickTilt[h] < k_TapMaxTilt;
            m_StickWasHeld[h] = hand.StickClick.Held;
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
            LogDevice(hand, m_DeviceCache[hand], info.rchRenderModelComponentName);
            return m_DeviceCache[hand];
        }

        /// <summary>
        /// Sorts the devices SteamVR routes our pose action from: real controllers (input
        /// is read from them only, whatever else claims the hand) and its hand tracking (ignored).
        /// </summary>
        void ScanControllers(CVRInput input)
        {
            double now = EditorApplication.timeSinceStartup;
            if (now < m_NextScan) return;
            m_NextScan = now + 0.25;
            var sys = OpenVR.System;
            if (sys == null) return;
            ListDevicesIfChanged(sys);
            Array.Clear(m_Origins, 0, m_Origins.Length);
            var originsErr = input.GetActionOrigins(m_ActionSet, m_Pose, m_Origins);
            if (originsErr != EVRInputError.None)
            {
                if (!m_LoggedOriginsError) VRLog.Warn($"SteamVR Input: GetActionOrigins failed ({originsErr}); can't tell controllers from hand tracking");
                m_LoggedOriginsError = true;
                return;
            }
            ulong[] controller = new ulong[2];
            uint[] controllerDevice = { OpenVR.k_unTrackedDeviceIndexInvalid, OpenVR.k_unTrackedDeviceIndexInvalid };
            m_HandTrackers.Clear();
            m_HandTracked[0] = m_HandTracked[1] = false;
            foreach (ulong origin in m_Origins)
            {
                if (origin == OpenVR.k_ulInvalidInputValueHandle) continue;
                var info = new InputOriginInfo_t();
                if (input.GetOriginTrackedDeviceInfo(origin, ref info, (uint)Marshal.SizeOf(typeof(InputOriginInfo_t))) != EVRInputError.None) continue;
                uint d = info.trackedDeviceIndex;
                if (d == OpenVR.k_unTrackedDeviceIndexInvalid || !sys.IsTrackedDeviceConnected(d)) continue;
                // e.g. "oculus/VRLINKQ3_Controller_Left" (controller), "vrlink/VRLINKQ_Hand_Left" (hand tracking)
                string type = StringProp(sys, d, ETrackedDeviceProperty.Prop_RegisteredDeviceType_String);
                string model = StringProp(sys, d, ETrackedDeviceProperty.Prop_ModelNumber_String);
                // SteamVR shows hand tracking with a hand icon: that's the most reliable sign across drivers.
                string icon = StringProp(sys, d, ETrackedDeviceProperty.Prop_NamedIconPathDeviceReady_String);
                if (icon.IndexOf("hand", StringComparison.OrdinalIgnoreCase) >= 0) model += " Hand Tracker (icon)";
                // Hand tracking from any driver is ignored (Steam Link: "vrlink/VRLINKQ_Hand_Left", "Hand Tracker" models).
                var role = sys.GetControllerRoleForTrackedDeviceIndex(d);
                int h = role == ETrackedControllerRole.LeftHand ? 0 : role == ETrackedControllerRole.RightHand ? 1 : -1;
                if (type.IndexOf("_Hand_", StringComparison.OrdinalIgnoreCase) >= 0 || model.IndexOf("Hand Track", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    m_HandTrackers.Add(d);
                    if (h < 0) h = type.IndexOf("Left", StringComparison.OrdinalIgnoreCase) >= 0 || model.IndexOf("Left", StringComparison.OrdinalIgnoreCase) >= 0 ? 0
                        : type.IndexOf("Right", StringComparison.OrdinalIgnoreCase) >= 0 || model.IndexOf("Right", StringComparison.OrdinalIgnoreCase) >= 0 ? 1 : -1;
                    if (h >= 0) m_HandTracked[h] = true;
                    else m_HandTracked[0] = m_HandTracked[1] = true;
                    continue;
                }
                if (h >= 0 && controller[h] == 0) { controller[h] = info.devicePath; controllerDevice[h] = d; }
            }
            for (int h = 0; h < 2; h++)
            {
                m_ControllerDevice[h] = controllerDevice[h];
                if (controller[h] == m_Controller[h]) continue;
                m_Controller[h] = controller[h];
                VRLog.Info(controller[h] != 0
                    ? $"{(h == 0 ? "Left" : "Right")} hand: input only from its controller (device {controllerDevice[h]}); hand tracking ignored"
                    : $"{(h == 0 ? "Left" : "Right")} hand: no controller{(m_HandTracked[h] ? "; hand tracking ignored, so this hand does nothing until a controller is back" : ", using what SteamVR assigns")}");
            }
        }

        /// <summary>
        /// No real controller for this hand, and hand tracking claims it (or drove it last frame): its input
        /// is ignored. Pinches arrive as button presses even when the hand's pose isn't routed to us.
        /// </summary>
        bool HandIgnored(int h) => m_Controller[h] == 0 && (m_HandTracked[h] || m_HandTrackers.Contains(m_DeviceCache[h]));

        string m_DeviceList;

        /// <summary>Logs every connected tracked device when the set changes (to see what each driver reports).</summary>
        void ListDevicesIfChanged(CVRSystem sys)
        {
            var sb = new System.Text.StringBuilder();
            for (uint i = 0; i < OpenVR.k_unMaxTrackedDeviceCount; i++)
            {
                if (!sys.IsTrackedDeviceConnected(i)) continue;
                sb.Append($"\n  {i}: {sys.GetTrackedDeviceClass(i)} {sys.GetControllerRoleForTrackedDeviceIndex(i)}, registered '{StringProp(sys, i, ETrackedDeviceProperty.Prop_RegisteredDeviceType_String)}', " +
                          $"model '{StringProp(sys, i, ETrackedDeviceProperty.Prop_ModelNumber_String)}', icon '{StringProp(sys, i, ETrackedDeviceProperty.Prop_NamedIconPathDeviceReady_String)}'");
            }
            string list = sb.ToString();
            if (list == m_DeviceList) return;
            m_DeviceList = list;
            VRLog.Info("SteamVR devices:" + list);
        }

        static string StringProp(CVRSystem sys, uint device, ETrackedDeviceProperty p)
        {
            var e = ETrackedPropertyError.TrackedProp_Success;
            uint n = sys.GetStringTrackedDeviceProperty(device, p, null, 0, ref e);
            if (n <= 1) return "";
            var sb = new System.Text.StringBuilder((int)n);
            sys.GetStringTrackedDeviceProperty(device, p, sb, n, ref e);
            return sb.ToString();
        }

        static void LogDevice(int hand, uint device, string component)
        {
            var sys = OpenVR.System;
            if (sys == null || device == OpenVR.k_unTrackedDeviceIndexInvalid) return;
            string Prop(ETrackedDeviceProperty p)
            {
                var e = ETrackedPropertyError.TrackedProp_Success;
                uint n = sys.GetStringTrackedDeviceProperty(device, p, null, 0, ref e);
                if (n <= 1) return "-";
                var sb = new System.Text.StringBuilder((int)n);
                sys.GetStringTrackedDeviceProperty(device, p, sb, n, ref e);
                return sb.ToString();
            }
            VRLog.Info($"{(hand == 0 ? "Left" : "Right")} hand input now from device {device}: class {sys.GetTrackedDeviceClass(device)}, " +
                       $"controller type '{Prop(ETrackedDeviceProperty.Prop_ControllerType_String)}', model '{Prop(ETrackedDeviceProperty.Prop_ModelNumber_String)}', " +
                       $"render model '{Prop(ETrackedDeviceProperty.Prop_RenderModelName_String)}', registered '{Prop(ETrackedDeviceProperty.Prop_RegisteredDeviceType_String)}', serial '{Prop(ETrackedDeviceProperty.Prop_SerialNumber_String)}', component '{component}'");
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
            ulong steamLink = m_Controller[(int)hand];
            OpenVR.Input.TriggerHapticVibrationAction(m_Haptic, 0f, seconds, 160f, amplitude, steamLink != 0 ? steamLink : m_HandSource[(int)hand]);
        }

        static Vector2 ReadAnalog(CVRInput input, ulong action, ulong source = OpenVR.k_ulInvalidInputValueHandle)
        {
            var d = new InputAnalogActionData_t();
            var err = input.GetAnalogActionData(action, ref d, (uint)Marshal.SizeOf(typeof(InputAnalogActionData_t)), source);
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
