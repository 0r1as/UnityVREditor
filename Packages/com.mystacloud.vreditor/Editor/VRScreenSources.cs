using System;
using System.Reflection;
using Unity.Collections.LowLevel.Unsafe;
using UnityEditor;
using UnityEngine;

namespace MystaCloud.VREditor
{
    /// <summary>Something a VR screen shows: a desktop monitor or window, or the Game view.</summary>
    interface IVRScreenSource : IDisposable
    {
        string Title { get; }
        /// <summary>Null until the first image arrives.</summary>
        Texture Texture { get; }
        /// <summary>Waiting for the first image (e.g. for you to choose on the desktop).</summary>
        bool Waiting { get; }
        /// <summary>Gone for good (closed, cancelled, failed); <see cref="Message"/> says why.</summary>
        bool Ended { get; }
        string Message { get; }
        /// <summary>Called every VR frame, on the main thread.</summary>
        void Update();
        /// <summary>The texture's rows are stored top-down (draw it flipped).</summary>
        bool FlipY { get; }
    }

    /// <summary>
    /// A desktop monitor or window, captured by the native plugin (PipeWire through the desktop's screen-sharing
    /// portal on Linux, GDI on Windows) and copied into a Texture2D when a new frame arrives.
    /// </summary>
    sealed class VRDesktopCapture : IVRScreenSource
    {
        readonly int m_Id;
        Texture2D m_Texture;
        ulong m_Serial;
        VREditorNative.CaptureState m_State = VREditorNative.CaptureState.Waiting;
        string m_Message, m_Title = "Screen";

        /// <param name="source">Linux: "" (choose on the desktop) or "token:..."; Windows: a source id from the list.</param>
        public VRDesktopCapture(string source, string title = null)
        {
            m_Id = VREditorNative.VRE_CaptureStart(source ?? "");
            if (!string.IsNullOrEmpty(title)) m_Title = title;
        }

        public string Title => m_Title;
        public Texture Texture => m_Texture;
        public bool Waiting => m_State == VREditorNative.CaptureState.Waiting;
        public bool Ended => m_State == VREditorNative.CaptureState.Ended || m_State == VREditorNative.CaptureState.Failed || m_State == VREditorNative.CaptureState.Unknown;
        public string Message => m_Message;
        public bool FlipY => false; // copied bottom-up already

        /// <summary>Linux: lets the same monitor or window be shared again without the desktop asking (once streaming).</summary>
        public string RestoreToken { get; private set; }

        /// <summary>The token last written to the saved screen list (set by the panel manager).</summary>
        public string SavedToken;

        public unsafe void Update()
        {
            if (Ended) return;
            var state = (VREditorNative.CaptureState)VREditorNative.VRE_CaptureInfo(m_Id, out int w, out int h, out ulong serial);
            if (state != m_State)
            {
                m_State = state;
                if (Ended) m_Message = VREditorNative.CaptureMessage(m_Id);
                if (state == VREditorNative.CaptureState.Streaming)
                {
                    string t = VREditorNative.CaptureTitle(m_Id);
                    if (!string.IsNullOrEmpty(t) && m_Title == "Screen") m_Title = t;
                    string token = VREditorNative.CaptureToken(m_Id);
                    if (!string.IsNullOrEmpty(token)) RestoreToken = token;
                }
            }
            if (state != VREditorNative.CaptureState.Streaming || serial == m_Serial || w <= 0 || h <= 0) return;

            if (m_Texture == null || m_Texture.width != w || m_Texture.height != h)
            {
                if (m_Texture) UnityEngine.Object.DestroyImmediate(m_Texture);
                // Desktop pixels are sRGB, so the texture is too (linear: false).
                m_Texture = new Texture2D(w, h, TextureFormat.BGRA32, false, false)
                {
                    name = "VREditorScreen",
                    hideFlags = HideFlags.HideAndDontSave,
                    filterMode = FilterMode.Bilinear,
                    wrapMode = TextureWrapMode.Clamp,
                    anisoLevel = 4,
                };
            }
            var data = m_Texture.GetRawTextureData<byte>();
            ulong copied = VREditorNative.VRE_CaptureCopyFrame(m_Id, (IntPtr)NativeArrayUnsafeUtility.GetUnsafePtr(data), data.Length, w, h, 1);
            if (copied == 0) return;
            m_Serial = copied;
            m_Texture.Apply(false);
        }

        public void Dispose()
        {
            VREditorNative.VRE_CaptureStop(m_Id);
            if (m_Texture) UnityEngine.Object.DestroyImmediate(m_Texture);
            m_Texture = null;
            m_State = VREditorNative.CaptureState.Unknown;
        }
    }

    /// <summary>
    /// The Game view's picture (Play Mode): Unity renders the game into the main play mode view's own
    /// render texture, which we show as is. Internal API (PlayModeView.GetMainPlayModeView / m_TargetTexture,
    /// the same from 2021.3 to 6.6), found by reflection.
    /// </summary>
    sealed class VRGameViewSource : IVRScreenSource
    {
        static readonly Type s_PlayModeView = typeof(EditorWindow).Assembly.GetType("UnityEditor.PlayModeView");
        static readonly Type s_GameView = typeof(EditorWindow).Assembly.GetType("UnityEditor.GameView");
        static readonly MethodInfo s_GetMain = s_PlayModeView?.GetMethod("GetMainPlayModeView", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
        static readonly FieldInfo s_Target = s_PlayModeView?.GetField("m_TargetTexture", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

        EditorWindow m_View;
        RenderTexture m_Texture;
        bool m_Shown;

        public string Title => "Game";
        public Texture Texture => m_Texture;
        public bool Waiting => m_Texture == null;
        public bool Ended => false;
        // The Game view renders its target like the screen: top-down on Vulkan / D3D (UV starts at top).
        public bool FlipY => SystemInfo.graphicsUVStartsAtTop;
        public string Message => s_GetMain == null || s_Target == null ? "This Unity version's Game view can't be shown in VR" : null;

        /// <summary>The Game view, opened if there is none (it only draws the game while it exists and is visible).</summary>
        public static EditorWindow MainView(bool open)
        {
            var view = s_GetMain?.Invoke(null, null) as EditorWindow;
            if (view == null && open && s_GameView != null) view = EditorWindow.GetWindow(s_GameView, false, "Game", false);
            return view;
        }

        public void Update()
        {
            if (m_View == null)
            {
                m_View = MainView(true);
                m_Shown = false;
            }
            if (m_View == null) return;
            if (!m_Shown)
            {
                // A Game view tab hidden behind another tab doesn't render: bring it to the front once.
                m_View.Show();
                m_View.Focus();
                m_Shown = true;
            }
            m_Texture = s_Target?.GetValue(m_View) as RenderTexture;
            if (m_Texture != null && !m_Texture.IsCreated()) m_Texture = null;
        }

        public void Dispose() { }
    }
}
