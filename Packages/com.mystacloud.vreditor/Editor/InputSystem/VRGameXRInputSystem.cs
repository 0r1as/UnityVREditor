#if VRE_XR_MODULE && ENABLE_VR
using System.Runtime.InteropServices;
using UnityEditor;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.Layouts;
using UnityEngine.InputSystem.LowLevel;
using UnityEngine.InputSystem.Utilities;
using UnityEngine.InputSystem.XR;

namespace MystaCloud.VREditor
{
    /// <summary>
    /// The headset and controllers as Input System XR devices for a VR game in Play Mode (see VRGameXR):
    /// an XRHMD and two XRControllers (LeftHand / RightHand) with the usual OpenXR control names and usages,
    /// so bindings such as &lt;XRHMD&gt;/centerEyePosition and &lt;XRController&gt;{RightHand}/{TriggerButton} work.
    /// </summary>
    [InitializeOnLoad]
    static class VRGameXRInputSystem
    {
        static VRGameXRInputSystem()
        {
            InputSystem.RegisterLayout<VREditorXRHMD>();
            InputSystem.RegisterLayout<VREditorXRController>();
            VRGameXR.InputSystemBackend = () => new Backend();
        }

        sealed unsafe class Backend : VRGameXR.IBackend
        {
            readonly VREditorXRHMD m_Head;
            readonly VREditorXRController m_Left, m_Right;
            readonly InputDeviceCommandDelegate m_Commands;

            public Backend()
            {
                m_Head = InputSystem.AddDevice<VREditorXRHMD>("VR Editor Headset");
                m_Left = InputSystem.AddDevice<VREditorXRController>("VR Editor Left Controller");
                m_Right = InputSystem.AddDevice<VREditorXRController>("VR Editor Right Controller");
                InputSystem.SetDeviceUsage(m_Left, UnityEngine.InputSystem.CommonUsages.LeftHand);
                InputSystem.SetDeviceUsage(m_Right, UnityEngine.InputSystem.CommonUsages.RightHand);
                // Keep working while Unity isn't the focused window (you're in the headset), and don't get
                // reset on focus changes: the state is ours.
                m_Commands = (device, command) =>
                {
                    if (device != m_Head && device != m_Left && device != m_Right) return null;
                    if (command->type == QueryCanRunInBackground.Type)
                    {
                        ((QueryCanRunInBackground*)command)->canRunInBackground = true;
                        return InputDeviceCommand.GenericSuccess;
                    }
                    if (command->type == RequestSyncCommand.Type) return InputDeviceCommand.GenericSuccess;
                    return null;
                };
                InputSystem.onDeviceCommand += m_Commands;
            }

            public void Set(in VRGameXR.HeadFrame head, in VRGameXR.ControllerFrame left, in VRGameXR.ControllerFrame right)
            {
                int tracking = head.Tracked ? 3 : 0; // InputTrackingState.Position | Rotation
                var h = new VREditorXRHMDState
                {
                    isTracked = head.Tracked,
                    trackingState = tracking,
                    devicePosition = head.Position,
                    deviceRotation = head.Rotation,
                    centerEyePosition = head.Position,
                    centerEyeRotation = head.Rotation,
                    leftEyePosition = head.LeftEyePosition,
                    leftEyeRotation = head.Rotation,
                    rightEyePosition = head.RightEyePosition,
                    rightEyeRotation = head.Rotation,
                };
                InputSystem.QueueStateEvent(m_Head, h);
                InputSystem.QueueStateEvent(m_Left, ToState(left));
                InputSystem.QueueStateEvent(m_Right, ToState(right));
            }

            static VREditorXRControllerState ToState(in VRGameXR.ControllerFrame c)
            {
                ushort b = 0;
                if (c.Primary) b |= 1 << 0;
                if (c.Secondary) b |= 1 << 1;
                if (c.Grip > 0.5f) b |= 1 << 2;
                if (c.Trigger > 0.5f) b |= 1 << 3;
                if (c.Menu) b |= 1 << 4;
                if (c.StickClick) b |= 1 << 5;
                if (c.Stick.sqrMagnitude > 0.0025f || c.StickClick) b |= 1 << 6;
                if (c.Trigger > 0.05f) b |= 1 << 7;
                return new VREditorXRControllerState
                {
                    primary2DAxis = c.Stick,
                    trigger = c.Trigger,
                    grip = c.Grip,
                    buttons = b,
                    isTracked = c.Tracked,
                    trackingState = c.Tracked ? 3 : 0,
                    devicePosition = c.DevicePosition,
                    deviceRotation = c.DeviceRotation,
                    pointerPosition = c.PointerPosition,
                    pointerRotation = c.PointerRotation,
                };
            }

            public void Dispose()
            {
                InputSystem.onDeviceCommand -= m_Commands;
                foreach (var d in new InputDevice[] { m_Head, m_Left, m_Right })
                    if (d != null && d.added) InputSystem.RemoveDevice(d);
            }
        }
    }

    [StructLayout(LayoutKind.Explicit, Size = 128)]
    struct VREditorXRHMDState : IInputStateTypeInfo
    {
        public static FourCC Format => new FourCC('V', 'R', 'E', 'H');
        public FourCC format => Format;

        [InputControl(usage = "IsTracked", layout = "Button", offset = 0)]
        [FieldOffset(0)] public bool isTracked;
        [InputControl(usage = "TrackingState", layout = "Integer", offset = 4)]
        [FieldOffset(4)] public int trackingState;
        [InputControl(usage = "DevicePosition", offset = 8)]
        [FieldOffset(8)] public Vector3 devicePosition;
        [InputControl(usage = "DeviceRotation", offset = 20)]
        [FieldOffset(20)] public Quaternion deviceRotation;
        [InputControl(usage = "CenterEyePosition", offset = 36)]
        [FieldOffset(36)] public Vector3 centerEyePosition;
        [InputControl(usage = "CenterEyeRotation", offset = 48)]
        [FieldOffset(48)] public Quaternion centerEyeRotation;
        [InputControl(usage = "LeftEyePosition", offset = 64)]
        [FieldOffset(64)] public Vector3 leftEyePosition;
        [InputControl(usage = "LeftEyeRotation", offset = 76)]
        [FieldOffset(76)] public Quaternion leftEyeRotation;
        [InputControl(usage = "RightEyePosition", offset = 92)]
        [FieldOffset(92)] public Vector3 rightEyePosition;
        [InputControl(usage = "RightEyeRotation", offset = 104)]
        [FieldOffset(104)] public Quaternion rightEyeRotation;
    }

    [InputControlLayout(stateType = typeof(VREditorXRHMDState), isGenericTypeOfDevice = false, displayName = "VR Editor Headset", updateBeforeRender = true)]
    class VREditorXRHMD : XRHMD
    {
    }

    [StructLayout(LayoutKind.Explicit, Size = 96)]
    struct VREditorXRControllerState : IInputStateTypeInfo
    {
        public static FourCC Format => new FourCC('V', 'R', 'E', 'C');
        public FourCC format => Format;

        [InputControl(usage = "Primary2DAxis", aliases = new[] { "thumbstick", "joystick" }, offset = 0)]
        [FieldOffset(0)] public Vector2 primary2DAxis;
        [InputControl(usage = "Trigger", layout = "Axis", offset = 8)]
        [FieldOffset(8)] public float trigger;
        [InputControl(usage = "Grip", layout = "Axis", offset = 12)]
        [FieldOffset(12)] public float grip;

        [InputControl(name = "primaryButton", usage = "PrimaryButton", layout = "Button", bit = 0, offset = 16)]
        [InputControl(name = "secondaryButton", usage = "SecondaryButton", layout = "Button", bit = 1, offset = 16)]
        [InputControl(name = "gripButton", usage = "GripButton", layout = "Button", bit = 2, offset = 16, alias = "gripPressed")]
        [InputControl(name = "triggerButton", usage = "TriggerButton", layout = "Button", bit = 3, offset = 16, alias = "triggerPressed")]
        [InputControl(name = "menuButton", usage = "MenuButton", layout = "Button", bit = 4, offset = 16)]
        [InputControl(name = "primary2DAxisClick", usage = "Primary2DAxisClick", layout = "Button", bit = 5, offset = 16, alias = "thumbstickClicked")]
        [InputControl(name = "primary2DAxisTouch", usage = "Primary2DAxisTouch", layout = "Button", bit = 6, offset = 16, alias = "thumbstickTouched")]
        [InputControl(name = "triggerTouched", usage = "TriggerTouch", layout = "Button", bit = 7, offset = 16)]
        [FieldOffset(16)] public ushort buttons;

        [InputControl(usage = "IsTracked", layout = "Button", offset = 20)]
        [FieldOffset(20)] public bool isTracked;
        [InputControl(usage = "TrackingState", layout = "Integer", offset = 24)]
        [FieldOffset(24)] public int trackingState;
        [InputControl(usage = "DevicePosition", offset = 28)]
        [FieldOffset(28)] public Vector3 devicePosition;
        [InputControl(usage = "DeviceRotation", offset = 40)]
        [FieldOffset(40)] public Quaternion deviceRotation;
        [InputControl(usage = "PointerPosition", offset = 56)]
        [FieldOffset(56)] public Vector3 pointerPosition;
        [InputControl(usage = "PointerRotation", offset = 68)]
        [FieldOffset(68)] public Quaternion pointerRotation;
    }

    [InputControlLayout(stateType = typeof(VREditorXRControllerState), commonUsages = new[] { "LeftHand", "RightHand" }, isGenericTypeOfDevice = false,
        displayName = "VR Editor Controller", updateBeforeRender = true)]
    class VREditorXRController : XRController
    {
    }
}
#endif
