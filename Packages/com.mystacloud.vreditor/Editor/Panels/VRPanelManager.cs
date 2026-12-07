using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace MystaCloud.VREditor
{
    /// <summary>
    /// Owns the VR panels: opening/closing, which hand points at which panel, trigger = click,
    /// stick = scroll, grip = move, drawing them, and remembering the layout between sessions.
    /// Runs first each frame, so a hand pointing at a panel is left alone by everything else.
    /// </summary>
    sealed class VRPanelManager : IDisposable
    {
        public const string Project = "project", Hierarchy = "hierarchy", Inspector = "inspector";

        static string k_ShaderPath => VRPaths.Asset("Editor/Shaders/Panel.shader");
        const string k_LayoutPref = "MystaCloud.VREditor.PanelLayout";
        const float k_MaxDistance = 20f;
        const float k_ScrollLinesPerSecond = 14f, k_StickDeadzone = 0.15f;
        const float k_OpenDistance = 0.8f, k_OpenSideAngle = 45f;
        const float k_NudgeOn = 0.7f, k_NudgeOff = 0.3f, k_NudgeRepeatDelay = 0.4f, k_NudgeRepeat = 0.12f;
        const float k_KeyboardTilt = 35f, k_KeyboardGap = 0.03f;

        [Serializable] class LayoutEntry { public string id; public Vector3 position; public Quaternion rotation; }
        [Serializable] class Layout { public List<LayoutEntry> panels = new List<LayoutEntry>(); }

        struct HandState
        {
            public VRPanel Hover;
            public Vector2 Pixel;
            public float Distance;
            public VRPanel Pressed;      // trigger went down on this panel
            public VRPanel Dragging;     // grip went down on this panel
            public Matrix4x4 DragOffset; // panel pose relative to the hand
            public float ScrollCarry;
            public float NudgeTimer;     // < 0: stick centred
        }

        readonly VRPicking m_Picking;
        readonly Dictionary<string, VRPanel> m_Open = new Dictionary<string, VRPanel>();
        readonly Dictionary<VRPanel, Material> m_Materials = new Dictionary<VRPanel, Material>();
        readonly HandState[] m_Hands = new HandState[2];
        readonly Shader m_Shader;
        VRMenuPanel m_Menu;
        VRKeyboardPanel m_Keyboard;
        VRPanel m_KeyboardOwner; // the panel whose field is being typed into
        int m_LastClickHand = (int)Hand.Right; // the hand whose trigger release made the latest click

        /// <summary>A panel asked to place a prefab or model; the int is the hand that clicked.</summary>
        public event Action<GameObject, int> PlaceRequested;
        /// <summary>A panel asked to pick something in the scene; the int is the hand that clicked.</summary>
        public event Action<VRScenePickRequest, int> ScenePickRequested;
        VRCameraRig m_Rig;
        bool m_Restored;

        public VRPanelManager(VRPicking picking)
        {
            m_Picking = picking;
            m_Shader = AssetDatabase.LoadAssetAtPath<Shader>(k_ShaderPath);
            if (m_Shader == null || ShaderUtil.ShaderHasError(m_Shader))
                VRLog.Error($"Panel shader missing or broken at {k_ShaderPath}; panels won't be visible");
        }

        public void Dispose()
        {
            foreach (var p in m_Open.Values) DisposePanel(p);
            m_Open.Clear();
            if (m_Menu != null) DisposePanel(m_Menu);
            m_Menu = null;
            if (m_Keyboard != null) DisposePanel(m_Keyboard);
            m_Keyboard = null;
        }

        /// <summary>This hand is pointing at, clicking or moving a panel.</summary>
        public bool UsesHand(Hand hand)
        {
            var h = m_Hands[(int)hand];
            return h.Hover != null || h.Pressed != null || h.Dragging != null;
        }

        public bool IsOpen(string id) => m_Open.ContainsKey(id);

        public void Toggle(string id)
        {
            if (IsOpen(id)) Close(m_Open[id]);
            else Open(id, null);
        }

        // --- Opening and closing

        VRPanel Create(string id) => id switch
        {
            Project => new VRProjectPanel(),
            Hierarchy => new VRHierarchyPanel(m_Picking),
            Inspector => new VRInspectorPanel(),
            _ => null,
        };

        void Open(string id, LayoutEntry saved)
        {
            if (m_Rig == null || IsOpen(id)) return;
            var panel = Create(id);
            if (panel == null || !panel.Valid)
            {
                panel?.Dispose();
                VRLog.Error($"Could not open the {id} panel");
                return;
            }
            panel.Rig = m_Rig;
            panel.CloseRequested += Close;
            panel.TextRequested += OpenKeyboard;
            panel.PlaceRequested += (p, asset) => PlaceRequested?.Invoke(asset, m_LastClickHand);
            panel.ScenePickRequested += (p, request) => ScenePickRequested?.Invoke(request, m_LastClickHand);
            panel.TextCancelled += p => { if (p == m_KeyboardOwner) CloseKeyboard(); };
            panel.PoseInRig = saved != null ? Matrix4x4.TRS(saved.position, saved.rotation, Vector3.one) : DefaultPose(id);
            m_Open[id] = panel;
            SaveLayout();
        }

        // --- The keyboard

        /// <summary>Opens the keyboard just below <paramref name="from"/>, tilted like a laptop keyboard.</summary>
        void OpenKeyboard(VRPanel from, VRTextRequest request)
        {
            if (m_Rig == null) return;
            CloseKeyboard(); // a new request replaces (cancels) an open one
            var kb = new VRKeyboardPanel(request);
            if (!kb.Valid)
            {
                kb.Dispose();
                VRLog.Error("Could not open the VR keyboard");
                return;
            }
            kb.Rig = m_Rig;
            kb.Finished += CloseKeyboard;

            Vector2 size = VRKeyboardPanel.PanelSize;
            float tilt = k_KeyboardTilt * Mathf.Deg2Rad;
            // Top edge just under the panel's bottom edge; the keyboard leans back (top away from you).
            var offset = new Vector3(0f, -from.Size.y * 0.5f - k_KeyboardGap - size.y * 0.5f * Mathf.Cos(tilt), -size.y * 0.5f * Mathf.Sin(tilt));
            Matrix4x4 fromPose = from.WorldPose.HasValue ? m_Rig.Root.worldToLocalMatrix * from.WorldPose.Value : from.PoseInRig;
            kb.PoseInRig = fromPose * Matrix4x4.TRS(offset, Quaternion.Euler(k_KeyboardTilt, 0f, 0f), Vector3.one);
            m_Keyboard = kb;
            m_KeyboardOwner = from;
        }

        void CloseKeyboard()
        {
            if (m_Keyboard == null) return;
            var kb = m_Keyboard;
            m_Keyboard = null;
            m_KeyboardOwner = null;
            kb.ReleaseKeys(); // give the real keyboard back now, not after the delayed dispose
            for (int h = 0; h < 2; h++)
                if (m_Hands[h].Hover == kb || m_Hands[h].Pressed == kb || m_Hands[h].Dragging == kb)
                    m_Hands[h] = default;
            // Usually closed from the keyboard's own key handling: dispose after it returns.
            EditorApplication.delayCall += () => DisposePanel(kb);
        }

        public bool KeyboardOpen => m_Keyboard != null;

        void Close(VRPanel panel)
        {
            if (panel == m_KeyboardOwner) CloseKeyboard();
            for (int h = 0; h < 2; h++)
                if (m_Hands[h].Hover == panel || m_Hands[h].Pressed == panel || m_Hands[h].Dragging == panel)
                    m_Hands[h] = default;
            m_Open.Remove(panel.Id);
            // Closing from inside the panel's own click handler: dispose after the event finishes.
            EditorApplication.delayCall += () => DisposePanel(panel);
            SaveLayout();
        }

        void DisposePanel(VRPanel panel)
        {
            if (m_Materials.TryGetValue(panel, out var m)) UnityEngine.Object.DestroyImmediate(m);
            m_Materials.Remove(panel);
            panel.Dispose();
        }

        /// <summary>In front of your head at eye height, facing you: project left, inspector ahead, hierarchy right.</summary>
        Matrix4x4 DefaultPose(string id)
        {
            float side = id == Project ? -k_OpenSideAngle : id == Hierarchy ? k_OpenSideAngle : 0f;
            var yaw = Quaternion.Euler(0f, m_Rig.HeadYaw + side, 0f);
            Vector3 world = m_Rig.HeadWorldPosition + yaw * Vector3.forward * k_OpenDistance;
            var worldPose = Matrix4x4.TRS(world, yaw, Vector3.one); // +Z faces away from you
            return m_Rig.Root.worldToLocalMatrix * worldPose;
        }

        void SaveLayout()
        {
            var layout = new Layout();
            foreach (var p in m_Open.Values)
                layout.panels.Add(new LayoutEntry { id = p.Id, position = p.PoseInRig.GetColumn(3), rotation = p.PoseInRig.rotation });
            EditorPrefs.SetString(k_LayoutPref, JsonUtility.ToJson(layout));
        }

        void RestoreLayout()
        {
            m_Restored = true;
            var json = EditorPrefs.GetString(k_LayoutPref, "");
            if (string.IsNullOrEmpty(json)) return;
            try
            {
                var layout = JsonUtility.FromJson<Layout>(json);
                foreach (var e in layout.panels) Open(e.id, e);
            }
            catch (Exception e)
            {
                VRLog.Warn($"Could not restore the panel layout: {e.Message}");
            }
        }

        // --- Per frame

        /// <param name="handAvailable">Hands not busy holding objects or aiming a teleport.</param>
        /// <param name="menuPose">World pose for the map's button row, or null while the map is closed.</param>
        public void Update(float dt, VRInput input, VRCameraRig rig, bool[] handAvailable, Matrix4x4? menuPose)
        {
            m_Rig = rig;
            if (!m_Restored) RestoreLayout();

            UpdateMenu(menuPose);
            foreach (var p in m_Open.Values) p.Tick();
            VRPanel.UpdateTexturePanels();

            for (int h = 0; h < 2; h++)
            {
                var hand = input.Hands[h];
                if (!handAvailable[h] || !hand.PoseValid)
                {
                    ReleaseHand(h);
                    continue;
                }
                Matrix4x4 pose = rig.TrackingToWorld(hand.TrackingPose);
                UpdateHand(h, dt, input, rig, pose);
            }
        }

        void UpdateMenu(Matrix4x4? pose)
        {
            if (pose == null)
            {
                if (m_Menu != null) m_Menu.WorldPose = null;
                return;
            }
            if (m_Menu == null)
            {
                m_Menu = new VRMenuPanel(this);
                if (!m_Menu.Valid) { m_Menu.Dispose(); m_Menu = null; return; }
            }
            m_Menu.WorldPose = pose;
            m_Menu.Refresh();
        }

        IEnumerable<VRPanel> Visible()
        {
            if (m_Menu != null && m_Menu.WorldPose != null) yield return m_Menu;
            foreach (var p in m_Open.Values) yield return p;
            if (m_Keyboard != null) yield return m_Keyboard;
        }

        void UpdateHand(int h, float dt, VRInput input, VRCameraRig rig, Matrix4x4 handPose)
        {
            ref var state = ref m_Hands[h];
            var hand = input.Hands[h];
            var ray = new Ray(handPose.GetColumn(3), handPose.GetColumn(2));

            // Moving a panel: it follows the hand until the grip is let go.
            if (state.Dragging != null)
            {
                m_Keyboard?.SetHand(h, null, false, dt);
                if (!hand.Grab.Held)
                {
                    state.Dragging = null;
                    SaveLayout();
                    return;
                }
                state.Dragging.PoseInRig = rig.Root.worldToLocalMatrix * handPose * state.DragOffset;
                state.Hover = null;
                return;
            }

            // Nearest panel under the ray.
            VRPanel hover = null;
            Vector2 pixel = default;
            float best = k_MaxDistance;
            foreach (var p in Visible())
                if (p.Raycast(rig.Root, ray, out float d, out var px) && d < best)
                {
                    best = d;
                    hover = p;
                    pixel = px;
                }

            if (state.Hover != null && state.Hover != hover && state.Pressed == null) state.Hover.PointerExit();
            state.Hover = hover;
            state.Pixel = pixel;
            state.Distance = best;

            // The keyboard reads each hand itself (both hands type at once).
            bool onKeyboard = hover != null && hover == m_Keyboard;
            if (m_Keyboard != null && m_Keyboard.SetHand(h, onKeyboard ? pixel : (Vector2?)null, hand.Select.Held, dt))
                input.Pulse((Hand)h, 0.012f, 0.35f);

            // A press keeps going to the panel it started on, even if the ray slides off.
            var target = state.Pressed ?? (onKeyboard ? null : hover);
            if (target != null && (hover == target)) target.PointerMove(pixel);

            if (hover != null && !onKeyboard && hand.Select.Pressed)
            {
                state.Pressed = hover;
                hover.PointerDown(pixel);
                input.Pulse((Hand)h, 0.01f, 0.2f);
            }
            if (state.Pressed != null && !hand.Select.Held)
            {
                m_LastClickHand = h;
                state.Pressed.PointerUp(state.Pressed == hover ? pixel : new Vector2(-10000f, -10000f));
                state.Pressed = null;
            }

            if (hover == null) return;

            // Grip anywhere on a panel (not the map menu) moves it.
            if (hand.Grab.Pressed && hover != m_Menu)
            {
                if (state.Pressed != null) { state.Pressed.PointerUp(pixel); state.Pressed = null; }
                state.Dragging = hover;
                state.DragOffset = handPose.inverse * (rig.Root.localToWorldMatrix * hover.PoseInRig);
                hover.PointerExit();
                input.Pulse((Hand)h, 0.02f, 0.3f);
                return;
            }

            // That hand's stick: left/right steps a number under the ray, up/down scrolls.
            Vector2 stick = h == (int)Hand.Left ? input.Fly : input.TeleportTurn;
            if (Mathf.Abs(stick.x) > Mathf.Abs(stick.y) && Mathf.Abs(stick.x) > k_NudgeOn)
            {
                if (state.NudgeTimer < 0f)
                {
                    hover.Nudge(pixel, stick.x > 0f ? 1 : -1);
                    state.NudgeTimer = k_NudgeRepeatDelay;
                }
                else if ((state.NudgeTimer -= dt) <= 0f)
                {
                    hover.Nudge(pixel, stick.x > 0f ? 1 : -1);
                    state.NudgeTimer = k_NudgeRepeat;
                }
                return;
            }
            if (Mathf.Abs(stick.x) < k_NudgeOff) state.NudgeTimer = -1f;

            float y = stick.y;
            if (Mathf.Abs(y) > k_StickDeadzone)
            {
                state.ScrollCarry += -y * Mathf.Abs(y) * k_ScrollLinesPerSecond * dt;
                if (Mathf.Abs(state.ScrollCarry) >= 0.25f)
                {
                    hover.Scroll(pixel, state.ScrollCarry);
                    state.ScrollCarry = 0f;
                }
            }
            else
            {
                state.ScrollCarry = 0f;
            }
        }

        void ReleaseHand(int h)
        {
            ref var state = ref m_Hands[h];
            m_Keyboard?.SetHand(h, null, false, 0f);
            state.Pressed?.PointerUp(new Vector2(-10000f, -10000f));
            state.Hover?.PointerExit();
            if (state.Dragging != null) SaveLayout();
            state = default;
        }

        // --- Drawing

        public void Draw(VRVisuals visuals, VRCameraRig rig, VRInput input)
        {
            if (m_Shader == null) return;
            foreach (var p in Visible())
            {
                if (!m_Materials.TryGetValue(p, out var mat))
                {
                    mat = new Material(m_Shader) { name = "VREditorPanel", hideFlags = HideFlags.HideAndDontSave, mainTexture = p.Texture };
                    m_Materials[p] = mat;
                }
                mat.SetFloat("_Visible", p.VisibleFraction);
                visuals.Quad(p.WorldMatrix(rig.Root), mat, rig.Cameras);
            }

            for (int h = 0; h < 2; h++)
            {
                var state = m_Hands[h];
                if (state.Hover == null || state.Dragging != null || !input.Hands[h].PoseValid) continue;
                Matrix4x4 pose = rig.TrackingToWorld(input.Hands[h].TrackingPose);
                Vector3 start = pose.GetColumn(3);
                Vector3 end = start + (Vector3)pose.GetColumn(2).normalized * (state.Distance - 0.002f);
                visuals.Line(start, end, 0.002f, VRVisuals.Paint.Hover, rig.Cameras);
                visuals.Cube(end, Quaternion.LookRotation(pose.GetColumn(2)), Vector3.one * 0.008f, VRVisuals.Paint.Hover, rig.Cameras);
            }
        }
    }
}
