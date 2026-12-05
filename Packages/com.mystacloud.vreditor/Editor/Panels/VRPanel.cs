using System;
using UnityEditor;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.UIElements;

namespace MystaCloud.VREditor
{
    /// <summary>
    /// One floating VR panel: a UI Toolkit panel rendered into a RenderTexture, shown on a quad in
    /// the eye cameras only. Controller rays become pointer events sent straight to the panel.
    /// Its pose is relative to the camera rig, so it comes along when you fly or teleport.
    /// </summary>
    class VRPanel : IDisposable
    {
        const string k_ThemePath = "Packages/com.mystacloud.vreditor/Editor/UI/VRPanelTheme.tss";
        const string k_StylePath = "Packages/com.mystacloud.vreditor/Editor/UI/VRPanels.uss";
        public const float PixelsPerMetre = 1600f;

        readonly GameObject m_Go;
        readonly UIDocument m_Document;
        readonly PanelSettings m_Settings;
        readonly RenderTexture m_Texture;
        bool m_PointerDown;
        Vector2 m_LastPointer = new Vector2(-1f, -1f);

        public readonly string Id;
        public readonly Vector2 Size;          // metres
        public readonly Vector2Int Pixels;
        public Matrix4x4 PoseInRig = Matrix4x4.identity; // centre and rotation, relative to the rig root
        public Matrix4x4? WorldPose;                      // set instead for panels attached to something (the map menu)

        /// <summary>The panel's close button was pressed.</summary>
        public event Action<VRPanel> CloseRequested;

        /// <summary>Set by the manager: the camera rig, for panels that move you (Go to).</summary>
        public VRCameraRig Rig { get; set; }

        public RenderTexture Texture => m_Texture;
        public VisualElement Root => m_Document != null ? m_Document.rootVisualElement : null;
        public bool Valid => m_Go != null && Root != null;

        public VRPanel(string id, Vector2 size)
        {
            Id = id;
            Size = size;
            Pixels = new Vector2Int(Mathf.RoundToInt(size.x * PixelsPerMetre), Mathf.RoundToInt(size.y * PixelsPerMetre));

            m_Texture = new RenderTexture(new RenderTextureDescriptor(Pixels.x, Pixels.y, GraphicsFormat.R8G8B8A8_SRGB, GraphicsFormat.D24_UNorm_S8_UInt))
            {
                name = $"VREditorPanel_{id}",
                hideFlags = HideFlags.HideAndDontSave,
            };
            m_Texture.Create();

            m_Settings = ScriptableObject.CreateInstance<PanelSettings>();
            m_Settings.name = $"VREditorPanelSettings_{id}";
            m_Settings.hideFlags = HideFlags.HideAndDontSave;
            m_Settings.targetTexture = m_Texture;
            m_Settings.scaleMode = PanelScaleMode.ConstantPixelSize;
            m_Settings.scale = 1f;
            m_Settings.clearColor = true;
            m_Settings.colorClearValue = new Color(0.16f, 0.16f, 0.16f, 1f);
            m_Settings.themeStyleSheet = AssetDatabase.LoadAssetAtPath<ThemeStyleSheet>(k_ThemePath);
            if (m_Settings.themeStyleSheet == null) VRLog.Error($"Panel theme missing at {k_ThemePath}");
            // Our events already carry panel coordinates.
            m_Settings.SetScreenToPanelSpaceFunction(p => p);

            m_Go = new GameObject($"VREditorPanel_{id}") { hideFlags = HideFlags.HideAndDontSave };
            m_Go.SetActive(false);
            m_Document = m_Go.AddComponent<UIDocument>();
            m_Document.panelSettings = m_Settings;
            m_Go.SetActive(true);

            var style = AssetDatabase.LoadAssetAtPath<StyleSheet>(k_StylePath);
            if (Root != null)
            {
                if (style != null) Root.styleSheets.Add(style);
                Root.AddToClassList("vre-panel");
            }
            else
            {
                VRLog.Error($"Panel '{id}': UIDocument has no root element");
            }
        }

        public virtual void Dispose()
        {
            if (m_Go) UnityEngine.Object.DestroyImmediate(m_Go);
            if (m_Settings) UnityEngine.Object.DestroyImmediate(m_Settings);
            if (m_Texture)
            {
                m_Texture.Release();
                UnityEngine.Object.DestroyImmediate(m_Texture);
            }
        }

        /// <summary>Called every VR frame while open.</summary>
        public virtual void Tick() { }

        public Matrix4x4 WorldMatrix(Transform rigRoot) =>
            (WorldPose ?? rigRoot.localToWorldMatrix * PoseInRig) * Matrix4x4.Scale(new Vector3(Size.x, Size.y, 1f));

        /// <summary>Title bar with the title, optional extra buttons and a close button.</summary>
        protected VisualElement BuildTitleBar(string title, params Button[] extra)
        {
            var bar = new VisualElement();
            bar.AddToClassList("vre-titlebar");
            var label = new Label(title);
            label.AddToClassList("vre-title");
            bar.Add(label);
            foreach (var b in extra) bar.Add(b);
            var close = MakeButton("×", () => CloseRequested?.Invoke(this));
            close.AddToClassList("vre-close");
            bar.Add(close);
            return bar;
        }

        protected static Button MakeButton(string text, Action onClick)
        {
            var b = new Button(onClick) { text = text };
            b.AddToClassList("vre-button");
            return b;
        }

        /// <summary>Ray against the panel's front face; panel pixel coordinates, (0,0) at the top left.</summary>
        public bool Raycast(Transform rigRoot, Ray ray, out float distance, out Vector2 pixel)
        {
            distance = 0f;
            pixel = default;
            Matrix4x4 world = WorldMatrix(rigRoot);
            Vector3 normal = ((Vector3)world.GetColumn(2)).normalized; // faces away from the viewer
            Vector3 center = world.GetColumn(3);
            float facing = Vector3.Dot(ray.direction, normal);
            if (facing <= 1e-4f) return false; // parallel, or looking at its back
            distance = Vector3.Dot(center - ray.origin, normal) / facing;
            if (distance < 0f) return false;

            Vector3 local = world.inverse.MultiplyPoint3x4(ray.GetPoint(distance));
            if (Mathf.Abs(local.x) > 0.5f || Mathf.Abs(local.y) > 0.5f) return false;
            pixel = new Vector2((local.x + 0.5f) * Pixels.x, (0.5f - local.y) * Pixels.y);
            return true;
        }

        public Vector3 PixelToWorld(Transform rigRoot, Vector2 pixel) =>
            WorldMatrix(rigRoot).MultiplyPoint3x4(new Vector3(pixel.x / Pixels.x - 0.5f, 0.5f - pixel.y / Pixels.y, 0f));

        // --- Pointer events

        /// <summary>The element under a panel pixel (or null).</summary>
        public VisualElement Pick(Vector2 pixel) => Root?.panel?.Pick(pixel);

        public void PointerMove(Vector2 pixel)
        {
            if (pixel == m_LastPointer) return;
            m_LastPointer = pixel;
            Send(EventType.MouseMove, pixel, Vector2.zero);
        }

        public void PointerDown(Vector2 pixel)
        {
            m_PointerDown = true;
            m_LastPointer = pixel;
            Send(EventType.MouseDown, pixel, Vector2.zero);
        }

        public void PointerUp(Vector2 pixel)
        {
            if (!m_PointerDown) return;
            m_PointerDown = false;
            Send(EventType.MouseUp, pixel, Vector2.zero);
        }

        /// <summary>Pointer left the panel: release a press and clear hover.</summary>
        public void PointerExit()
        {
            if (m_PointerDown) PointerUp(m_LastPointer);
            if (m_LastPointer.x >= 0f) Send(EventType.MouseMove, new Vector2(-10000f, -10000f), Vector2.zero);
            m_LastPointer = new Vector2(-1f, -1f);
        }

        /// <summary>Stick left/right while pointing: steps the control under the ray, if it takes steps.</summary>
        public bool Nudge(Vector2 pixel, int direction)
        {
            for (var e = Pick(pixel); e != null; e = e.parent)
                if (e is IVRNudge n)
                {
                    n.Nudge(direction);
                    return true;
                }
            return false;
        }

        /// <summary>Scroll by <paramref name="lines"/> (positive = content moves up, like scrolling down).</summary>
        public void Scroll(Vector2 pixel, float lines) => Send(EventType.ScrollWheel, pixel, new Vector2(0f, lines));

        void Send(EventType type, Vector2 pixel, Vector2 delta)
        {
            var panel = Root?.panel;
            if (panel == null) return;
            var e = new Event
            {
                type = type,
                mousePosition = pixel,
                delta = delta,
                button = 0,
                clickCount = type == EventType.MouseDown || type == EventType.MouseUp ? 1 : 0,
            };
            EventBase evt = type switch
            {
                EventType.MouseDown => PointerDownEvent.GetPooled(e),
                EventType.MouseUp => PointerUpEvent.GetPooled(e),
                EventType.ScrollWheel => WheelEvent.GetPooled(e),
                _ => PointerMoveEvent.GetPooled(e),
            };
            using (evt) panel.visualTree.SendEvent(evt);
        }

        /// <summary>Debug: writes the panel texture to a PNG.</summary>
        public void DumpPng(string path)
        {
            var previous = RenderTexture.active;
            RenderTexture.active = m_Texture;
            var tex = new Texture2D(Pixels.x, Pixels.y, TextureFormat.RGBA32, false);
            tex.ReadPixels(new Rect(0, 0, Pixels.x, Pixels.y), 0, 0);
            tex.Apply();
            RenderTexture.active = previous;
            System.IO.File.WriteAllBytes(path, tex.EncodeToPNG());
            UnityEngine.Object.DestroyImmediate(tex);
        }
    }
}
