using UnityEditor;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.LowLevel;

namespace MystaCloud.VREditor
{
    /// <summary>
    /// The VR controllers as an Input System gamepad in Play Mode, where there's no OS-level virtual pad
    /// (Windows). Only compiled when the Input System package is installed (see the asmdef).
    /// </summary>
    [InitializeOnLoad]
    static class VRGamepadInputSystem
    {
        static VRGamepadInputSystem() => VRGamepad.InputSystemBackend = () => new Backend();

        sealed unsafe class Backend : VRGamepad.IBackend
        {
            readonly Gamepad m_Pad;
            readonly InputDeviceCommandDelegate m_Commands;

            public string Name => "an Input System gamepad";

            public Backend()
            {
                m_Pad = InputSystem.AddDevice<Gamepad>("VR Controllers");
                // Keep receiving input while Unity isn't the focused window (you're in the headset).
                m_Commands = (device, command) =>
                {
                    if (device != m_Pad || command->type != QueryCanRunInBackground.Type) return null;
                    ((QueryCanRunInBackground*)command)->canRunInBackground = true;
                    return InputDeviceCommand.GenericSuccess;
                };
                InputSystem.onDeviceCommand += m_Commands;
                m_Pad.MakeCurrent();
            }

            public void Set(in VREditorNative.PadState s)
            {
                var state = new GamepadState
                {
                    leftStick = new UnityEngine.Vector2(s.lx / 32767f, s.ly / 32767f),
                    rightStick = new UnityEngine.Vector2(s.rx / 32767f, s.ry / 32767f),
                    leftTrigger = s.lt / 255f,
                    rightTrigger = s.rt / 255f,
                };
                var b = (VRGamepad.Button)s.buttons;
                if ((b & VRGamepad.Button.A) != 0) state = state.WithButton(GamepadButton.South);
                if ((b & VRGamepad.Button.B) != 0) state = state.WithButton(GamepadButton.East);
                if ((b & VRGamepad.Button.X) != 0) state = state.WithButton(GamepadButton.West);
                if ((b & VRGamepad.Button.Y) != 0) state = state.WithButton(GamepadButton.North);
                if ((b & VRGamepad.Button.LB) != 0) state = state.WithButton(GamepadButton.LeftShoulder);
                if ((b & VRGamepad.Button.RB) != 0) state = state.WithButton(GamepadButton.RightShoulder);
                if ((b & VRGamepad.Button.Back) != 0) state = state.WithButton(GamepadButton.Select);
                if ((b & VRGamepad.Button.Start) != 0) state = state.WithButton(GamepadButton.Start);
                if ((b & VRGamepad.Button.LS) != 0) state = state.WithButton(GamepadButton.LeftStick);
                if ((b & VRGamepad.Button.RS) != 0) state = state.WithButton(GamepadButton.RightStick);
                if (s.dpadY > 0) state = state.WithButton(GamepadButton.DpadUp);
                if (s.dpadY < 0) state = state.WithButton(GamepadButton.DpadDown);
                if (s.dpadX < 0) state = state.WithButton(GamepadButton.DpadLeft);
                if (s.dpadX > 0) state = state.WithButton(GamepadButton.DpadRight);
                InputSystem.QueueStateEvent(m_Pad, state);
            }

            public void Dispose()
            {
                InputSystem.onDeviceCommand -= m_Commands;
                if (m_Pad != null && m_Pad.added) InputSystem.RemoveDevice(m_Pad);
            }
        }
    }
}
