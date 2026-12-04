using System.IO;
using System.Runtime.InteropServices;
using UnityEngine;
using Valve.VR;

namespace James.VREditor
{
    enum Hand { Left = 0, Right = 1 }

    struct HandState
    {
        public bool PoseValid;
        public Matrix4x4 TrackingPose; // tip pose in tracking space, Unity coordinates
    }

    /// <summary>
    /// SteamVR Input: loads SteamVRInput~/actions.json and reads the VR Editor actions each frame.
    /// If anything fails the view keeps running; only the controls are disabled.
    /// </summary>
    sealed class VRInput
    {
        const string k_ManifestFolder = "SteamVRInput~";
        const string k_ActionSet = "/actions/vreditor";

        ulong m_ActionSet, m_Pose, m_Fly, m_FlyBoost, m_TeleportTurn, m_Haptic;
        readonly ulong[] m_HandSource = new ulong[2];
        readonly VRActiveActionSet_t[] m_ActiveSets = new VRActiveActionSet_t[1];
        bool m_LoggedUpdateError;

        public bool Ready { get; private set; }
        public readonly HandState[] Hands = new HandState[2];
        public Vector2 Fly;
        public bool FlyBoost;
        public Vector2 TeleportTurn;

        /// <summary>Must be called after OpenVR.Init and before the first PollNextEvent.</summary>
        public static VRInput Create()
        {
            var input = new VRInput();
            input.Ready = input.Init();
            return input;
        }

        bool Init()
        {
            var pkg = UnityEditor.PackageManager.PackageInfo.FindForAssembly(typeof(VRInput).Assembly);
            if (pkg == null)
            {
                VRLog.Error("SteamVR Input: could not find the com.james.vreditor package path; controls disabled");
                return false;
            }
            string manifest = Path.Combine(pkg.resolvedPath, k_ManifestFolder, "actions.json");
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
                    & Handle(input.GetActionHandle(k_ActionSet + "/in/fly_boost", ref m_FlyBoost), "in/fly_boost")
                    & Handle(input.GetActionHandle(k_ActionSet + "/in/teleport_turn", ref m_TeleportTurn), "in/teleport_turn")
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

        public void Update(float predictSeconds)
        {
            Hands[0].PoseValid = Hands[1].PoseValid = false;
            Fly = TeleportTurn = Vector2.zero;
            FlyBoost = false;
            if (!Ready) return;

            var input = OpenVR.Input;
            var err = input.UpdateActionState(m_ActiveSets, (uint)Marshal.SizeOf(typeof(VRActiveActionSet_t)));
            if (err != EVRInputError.None)
            {
                if (!m_LoggedUpdateError) VRLog.Error($"SteamVR Input: UpdateActionState failed: {err}");
                m_LoggedUpdateError = true;
                return;
            }
            m_LoggedUpdateError = false;

            Fly = ReadAnalog(input, m_Fly);
            TeleportTurn = ReadAnalog(input, m_TeleportTurn);
            FlyBoost = ReadDigital(input, m_FlyBoost);

            for (int h = 0; h < 2; h++)
            {
                var pose = new InputPoseActionData_t();
                err = input.GetPoseActionDataRelativeToNow(m_Pose, ETrackingUniverseOrigin.TrackingUniverseStanding, predictSeconds,
                    ref pose, (uint)Marshal.SizeOf(typeof(InputPoseActionData_t)), m_HandSource[h]);
                if (err == EVRInputError.None && pose.bActive && pose.pose.bPoseIsValid)
                {
                    Hands[h].PoseValid = true;
                    Hands[h].TrackingPose = VRCameraRig.ToUnity(pose.pose.mDeviceToAbsoluteTracking);
                }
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

        static bool ReadDigital(CVRInput input, ulong action)
        {
            var d = new InputDigitalActionData_t();
            var err = input.GetDigitalActionData(action, ref d, (uint)Marshal.SizeOf(typeof(InputDigitalActionData_t)), OpenVR.k_ulInvalidInputValueHandle);
            return err == EVRInputError.None && d.bActive && d.bState;
        }
    }
}
