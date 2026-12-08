using System;

namespace MystaCloud.VREditor
{
    /// <summary>
    /// Play Mode: the VR controllers as an Xbox 360 controller for the game.
    /// Linux: a virtual pad through /dev/uinput (native plugin), seen by every input system like a real one.
    /// Elsewhere (or if uinput isn't allowed): a virtual Gamepad in Unity's Input System, if the project uses it
    /// (Editor/InputSystem, compiled only when the Input System package is installed).
    /// </summary>
    sealed class VRGamepad : IDisposable
    {
        /// <summary>Bits of PadState.buttons, in the order VRInput reads them.</summary>
        [Flags]
        public enum Button : uint { A = 1, B = 2, X = 4, Y = 8, LB = 16, RB = 32, Back = 64, Start = 128, Guide = 256, LS = 512, RS = 1024 }

        /// <summary>Feeds a virtual device somewhere; Set is called every VR frame.</summary>
        public interface IBackend : IDisposable
        {
            string Name { get; }
            void Set(in VREditorNative.PadState state);
        }

        /// <summary>Set by the Input System bridge when that package is installed.</summary>
        public static Func<IBackend> InputSystemBackend;

        sealed class Uinput : IBackend
        {
            public string Name => "a virtual Xbox 360 controller";
            public void Set(in VREditorNative.PadState state) { var s = state; VREditorNative.VRE_PadSet(ref s); }
            public void Dispose() => VREditorNative.VRE_PadDestroy();
        }

        readonly IBackend m_Backend;

        public string Problem { get; }
        public bool Active => m_Backend != null;

        public VRGamepad()
        {
            int r = VREditorNative.VRE_PadCreate();
            if (r > 0)
            {
                m_Backend = new Uinput();
            }
            else
            {
                string uinput = r < 0 ? (r == -13 ? "no permission to use /dev/uinput (installing Steam's udev rules, steam-devices, allows it)" : $"/dev/uinput failed (error {-r})") : null;
                try { m_Backend = InputSystemBackend?.Invoke(); }
                catch (Exception e) { VRLog.Warn($"Input System gamepad: {e.Message}"); }
                if (m_Backend == null)
                    Problem = "The VR controllers can't act as a gamepad here: " +
                              (uinput ?? "this project doesn't use the Input System package") +
                              ". Use a real controller, or mouse and keyboard.";
                else if (uinput != null)
                    VRLog.Info($"Gamepad: {uinput}; using the Input System instead");
            }
            if (m_Backend != null) VRLog.Info($"Play Mode: the VR controllers are {m_Backend.Name}");
            else VRLog.Warn(Problem);
        }

        public void Set(in VREditorNative.PadState state) => m_Backend?.Set(state);

        public void Dispose() => m_Backend?.Dispose();
    }
}
