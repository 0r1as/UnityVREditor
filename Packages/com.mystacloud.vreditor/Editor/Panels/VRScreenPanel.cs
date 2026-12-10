using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;

namespace MystaCloud.VREditor
{
    /// <summary>
    /// A flat screen in VR: a desktop monitor or window, or the Game view in Play Mode. The panel itself is only
    /// the bar under the picture (title, size, close); the picture is a separate quad above it, drawn straight
    /// from the source's texture at any size. Grip anywhere on it moves the whole screen.
    /// </summary>
    sealed class VRScreenPanel : VRPanel
    {
        public static readonly Vector2 BarSize = new Vector2(0.56f, 0.045f);
        const float k_Gap = 0.008f, k_MinWidth = 0.3f, k_MaxWidth = 8f;

        readonly Label m_Title;
        readonly Button m_Pause;
        float m_Aspect = 16f / 9f;
        bool m_Closed;

        public readonly IVRScreenSource Source;
        /// <summary>Picture width in metres.</summary>
        public float Width;
        public readonly bool IsGame;

        /// <summary>The source ended (cancelled, closed, failed): the manager closes the screen.</summary>
        public bool Gone => !m_Closed && Source.Ended;

        public VRScreenPanel(string id, IVRScreenSource source, float width, bool isGame) : base(id, BarSize)
        {
            Source = source;
            Width = Mathf.Clamp(width, k_MinWidth, k_MaxWidth);
            IsGame = isGame;
            if (Root == null) return;
            Root.AddToClassList("vre-screen-bar");

            m_Title = new Label(source.Title);
            m_Title.AddToClassList("vre-screen-title");
            Root.Add(m_Title);

            if (isGame)
            {
                m_Pause = MakeButton("Pause", () => EditorApplication.isPaused = !EditorApplication.isPaused);
                Root.Add(m_Pause);
                var stop = MakeButton("Stop", () => EditorApplication.isPlaying = false);
                stop.AddToClassList("vre-danger");
                Root.Add(stop);
            }
            else
            {
                Root.Add(MakeButton("−", () => Resize(0.8f)));
                Root.Add(MakeButton("+", () => Resize(1.25f)));
                var close = MakeButton("×", () => { m_Closed = true; RequestClose(); });
                close.AddToClassList("vre-close");
                Root.Add(close);
            }
        }

        void Resize(float factor) => Width = Mathf.Clamp(Width * factor, k_MinWidth, k_MaxWidth);

        public override void Tick()
        {
            Source.Update();
            var tex = Source.Texture;
            if (tex != null && tex.height > 0) m_Aspect = (float)tex.width / tex.height;
            if (m_Title == null) return;
            string title = Source.Ended ? Source.Message ?? "Ended"
                : Source.Waiting && !IsGame ? "Choose what to share on your desktop…"
                : Source.Title;
            if (IsGame) title = EditorApplication.isPaused ? "Game (paused)" : "Game   ·   hold both sticks in to stop";
            if (m_Title.text != title) m_Title.text = title;
            if (m_Pause != null) m_Pause.text = EditorApplication.isPaused ? "Resume" : "Pause";
        }

        public override Texture ContentTexture => Source.Texture;
        public override bool ContentFlipY => Source.FlipY;

        /// <summary>Picture height in metres.</summary>
        public float Height => Width / m_Aspect;

        /// <summary>The picture: a unit quad scaled to Width x Height, just above the bar.</summary>
        public override Matrix4x4? ContentMatrix(Transform rigRoot)
        {
            var bar = WorldPose ?? rigRoot.localToWorldMatrix * PoseInRig;
            return bar * Matrix4x4.TRS(new Vector3(0f, BarSize.y * 0.5f + k_Gap + Height * 0.5f, 0f), Quaternion.identity, new Vector3(Width, Height, 1f));
        }

        public override void Dispose()
        {
            Source.Dispose();
            base.Dispose();
        }
    }

    /// <summary>Choosing what a new screen shows.</summary>
    sealed class VRScreenPickerPanel : VRPanel
    {
        public static readonly Vector2 PanelSize = new Vector2(0.5f, 0.42f);
        public new const string Id = "screenpicker";

        /// <summary>A source was chosen: (source, title).</summary>
        public event Action<string, string> Chosen;

        public VRScreenPickerPanel(IReadOnlyList<(string source, string title)> recent) : base(Id, PanelSize)
        {
            if (Root == null) return;
            Root.Add(BuildTitleBar("Add a screen"));
            var scroll = new ScrollView();
            scroll.AddToClassList("vre-list");
            Root.Add(scroll);

            if (Application.platform == RuntimePlatform.LinuxEditor)
            {
                var pick = MakeButton("Choose a screen or window…", () => Chosen?.Invoke("", null));
                pick.AddToClassList("vre-screen-choose");
                scroll.Add(pick);
                var note = new Label("Your desktop asks which one. Lift the headset or look through a passthrough portal to answer. " +
                                     "Tick \"Allow … without asking next time\" and it opens straight away from Recent after that.");
                note.AddToClassList("vre-note");
                scroll.Add(note);
                if (recent.Count > 0)
                {
                    var header = new Label("Recent");
                    header.AddToClassList("vre-material-header");
                    scroll.Add(header);
                    foreach (var (source, title) in recent) scroll.Add(Row(source, title));
                }
            }
            else
            {
                string list = VREditorNative.CaptureSources();
                bool windows = false;
                foreach (var line in list.Split('\n'))
                {
                    int tab = line.IndexOf('\t');
                    if (tab <= 0) continue;
                    string source = line.Substring(0, tab), title = line.Substring(tab + 1);
                    if (!windows && source.StartsWith("window:"))
                    {
                        windows = true;
                        var header = new Label("Windows");
                        header.AddToClassList("vre-material-header");
                        scroll.Add(header);
                    }
                    scroll.Add(Row(source, title));
                }
                if (list.Length == 0) scroll.Add(new Label("Nothing to share was found"));
            }
        }

        Button Row(string source, string title)
        {
            var b = MakeButton(title, () => Chosen?.Invoke(source, title));
            b.AddToClassList("vre-row");
            return b;
        }
    }

    /// <summary>A short message with an OK button.</summary>
    sealed class VRMessagePanel : VRPanel
    {
        public static readonly Vector2 PanelSize = new Vector2(0.5f, 0.2f);
        public new const string Id = "message";

        public VRMessagePanel(string title, string text) : base(Id, PanelSize)
        {
            if (Root == null) return;
            Root.Add(BuildTitleBar(title));
            var label = new Label(text);
            label.AddToClassList("vre-message");
            Root.Add(label);
            var ok = MakeButton("OK", RequestClose);
            ok.AddToClassList("vre-message-ok");
            Root.Add(ok);
        }
    }
}
