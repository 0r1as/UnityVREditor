using System;
using System.Reflection;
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
    partial class VRPanel : IDisposable
    {
        static string k_ThemePath => VRPaths.Asset("Editor/UI/VRPanelTheme.tss");
        static string k_StylePath => VRPaths.Asset("Editor/UI/VRPanels.uss");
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
        /// <summary>Show only the top part of the panel (0..1); the keyboard shrinks to its text line this way.</summary>
        public float VisibleFraction = 1f;

        /// <summary>The panel's close button was pressed.</summary>
        public event Action<VRPanel> CloseRequested;

        /// <summary>The panel wants text typed (the manager opens the VR keyboard).</summary>
        public event Action<VRPanel, VRTextRequest> TextRequested;

        /// <summary>Open the VR keyboard for <paramref name="text"/>; <paramref name="commit"/> gets the result on Done.</summary>
        public void RequestText(string title, string text, Action<string> commit, Action<string> changed = null) =>
            TextRequested?.Invoke(this, new VRTextRequest { Title = title, Text = text, Commit = commit, Changed = changed });

        /// <summary>Raised to place a new instance of a prefab or model in the scene (from the Project panel).</summary>
        public event Action<VRPanel, GameObject> PlaceRequested;

        protected void RequestPlace(GameObject asset) => PlaceRequested?.Invoke(this, asset);

        /// <summary>Raised to pick something in the scene by pointing at it.</summary>
        public event Action<VRPanel, VRScenePickRequest> ScenePickRequested;

        protected void RequestScenePick(VRScenePickRequest request) => ScenePickRequested?.Invoke(this, request);

        /// <summary>Raised when what was being typed into is gone (another object selected): close the keyboard.</summary>
        public event Action<VRPanel> TextCancelled;

        protected void CancelText() => TextCancelled?.Invoke(this);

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
                Root.userData = this;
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

        /// <summary>See-through panel (the radial menu): clear background, drawn blended after the scene.</summary>
        public bool Translucent { get; private set; }

        protected void MakeTranslucent()
        {
            m_Settings.colorClearValue = new Color(0f, 0f, 0f, 0f);
            Translucent = true;
        }

        /// <summary>Close this panel (as its close button does).</summary>
        protected void RequestClose() => CloseRequested?.Invoke(this);

        /// <summary>A picture drawn beside the panel (VR screens), or null.</summary>
        public virtual Texture ContentTexture => null;
        /// <summary>The content texture's rows are top-down.</summary>
        public virtual bool ContentFlipY => false;

        /// <summary>World matrix of the picture's unit quad, or null if the panel has none.</summary>
        public virtual Matrix4x4? ContentMatrix(Transform rigRoot) => null;

        /// <summary>Ray against the picture (either side).</summary>
        public bool RaycastContent(Transform rigRoot, Ray ray, out float distance)
        {
            distance = 0f;
            var m = ContentMatrix(rigRoot);
            if (m == null) return false;
            Matrix4x4 world = m.Value;
            Vector3 normal = ((Vector3)world.GetColumn(2)).normalized;
            float facing = Vector3.Dot(ray.direction, normal);
            if (Mathf.Abs(facing) <= 1e-4f) return false;
            distance = Vector3.Dot((Vector3)world.GetColumn(3) - ray.origin, normal) / facing;
            if (distance < 0f) return false;
            Vector3 local = world.inverse.MultiplyPoint3x4(ray.GetPoint(distance));
            return Mathf.Abs(local.x) <= 0.5f && Mathf.Abs(local.y) <= 0.5f;
        }

        // --- Keeping texture panels updated in Edit Mode on older Unity

        static bool s_LookedForOldLoop;
        static Action s_UpdateRuntimePanels, s_RepaintOffscreenPanels;

        /// <summary>
        /// Call once per VR frame, before rendering. Unity 6's UI Toolkit updates and repaints panels that
        /// draw into a texture in Edit Mode too. Before that (2021.3, 2022.3) only the Play Mode loop does it,
        /// through internal UIElementsRuntimeUtility.UpdateRuntimePanels / RepaintOffscreenPanels, so on those
        /// versions we call them ourselves. Found by reflection, so no version #if is needed.
        /// </summary>
        public static void UpdateTexturePanels()
        {
            if (!s_LookedForOldLoop)
            {
                s_LookedForOldLoop = true;
                var type = typeof(PanelSettings).Assembly.GetType("UnityEngine.UIElements.UIElementsRuntimeUtility");
                var repaint = type?.GetMethod("RepaintOffscreenPanels", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
                var update = type?.GetMethod("UpdateRuntimePanels", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
                if (repaint != null && update != null)
                {
                    s_UpdateRuntimePanels = (Action)Delegate.CreateDelegate(typeof(Action), update);
                    s_RepaintOffscreenPanels = (Action)Delegate.CreateDelegate(typeof(Action), repaint);
                    VRLog.Info("Older UI Toolkit: VR panels are updated and repainted by the VR Editor");
                }
            }
            s_UpdateRuntimePanels?.Invoke();
            s_RepaintOffscreenPanels?.Invoke();
        }

        // The visible quad: the whole panel, or its top VisibleFraction (top edge stays where it is).
        public Matrix4x4 WorldMatrix(Transform rigRoot) =>
            (WorldPose ?? rigRoot.localToWorldMatrix * PoseInRig)
            * Matrix4x4.TRS(new Vector3(0f, Size.y * (1f - VisibleFraction) * 0.5f, 0f), Quaternion.identity, new Vector3(Size.x, Size.y * VisibleFraction, 1f));

        /// <summary>The VR panel a UI element belongs to (null if none).</summary>
        public static VRPanel Of(VisualElement e)
        {
            for (; e != null; e = e.parent)
                if (e.userData is VRPanel p) return p;
            return null;
        }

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
            pixel = new Vector2((local.x + 0.5f) * Pixels.x, (0.5f - local.y) * Pixels.y * VisibleFraction);
            return true;
        }

        public Vector3 PixelToWorld(Transform rigRoot, Vector2 pixel) =>
            WorldMatrix(rigRoot).MultiplyPoint3x4(new Vector3(pixel.x / Pixels.x - 0.5f, 0.5f - pixel.y / (Pixels.y * VisibleFraction), 0f));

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
