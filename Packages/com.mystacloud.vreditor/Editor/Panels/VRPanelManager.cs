using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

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
        // panels: open now (reopened at the next start); placed: where each panel was last, open or not (reopened there).
        [Serializable] class Layout { public List<LayoutEntry> panels = new List<LayoutEntry>(); public List<LayoutEntry> placed = new List<LayoutEntry>(); }

        // Screens shared before: reopened at the next start (if still open then), and offered under Recent.
        // Linux sources are the portal's restore tokens, which work once each: the newest one is kept.
        const string k_ScreensPref = "MystaCloud.VREditor.Screens";
        const int k_MaxScreenEntries = 8;
        [Serializable] class ScreenEntry { public string key, source, title; public bool open; public Vector3 position; public Quaternion rotation; public float width; }
        [Serializable] class ScreenList { public List<ScreenEntry> screens = new List<ScreenEntry>(); }
        const float k_ScreenWidth = 1.2f, k_ScreenDistance = 1.3f, k_GameWidth = 2.4f, k_GameDistance = 2.2f;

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
        VRMapButtonPanel m_MapButton; // the map's Recenter button, while the map is open
        Action m_MapButtonClicked;
        VRKeyboardPanel m_Keyboard;
        VRPanel m_KeyboardOwner; // the panel whose field is being typed into
        int m_LastClickHand = (int)Hand.Right; // the hand whose trigger release made the latest click

        /// <summary>A panel asked to place a prefab or model; the int is the hand that clicked.</summary>
        public event Action<GameObject, int> PlaceRequested;
        /// <summary>A panel asked to pick something in the scene; the int is the hand that clicked.</summary>
        public event Action<VRScenePickRequest, int> ScenePickRequested;
        /// <summary>The menu's Portal button: draw a passthrough portal with this hand.</summary>
        public event Action<int> PortalRequested;
        /// <summary>The menu's Play button.</summary>
        public event Action PlayRequested;

        /// <summary>The radial menu is open (it has the left hand).</summary>
        public bool MenuOpen => m_Menu != null;
        const float k_MenuStickReach = 0.5f;   // tilt this far to point at an item
        const float k_MenuStickRelease = 0.3f; // back under this: the stick was let go, choose the item
        const float k_MenuScale = 0.55f;     // drawn at this fraction of its laid-out size (0.36 m): about 20 cm
        static readonly Vector3 k_MenuOffset = new Vector3(0f, 0.09f, 0.02f); // above the left controller, its space

        /// <summary>Set by the session: the portal tool is waiting for a drawing (lights up its menu button).</summary>
        public bool PortalArmed;

        /// <summary>Play Mode in a flat screen: only the Game screen, no saved panels.</summary>
        public bool PlayMode;

        readonly Dictionary<VRScreenPanel, string> m_ScreenKeys = new Dictionary<VRScreenPanel, string>();
        readonly Dictionary<VRPanel, Material> m_ContentMaterials = new Dictionary<VRPanel, Material>();
        int m_NextScreen;

        public void RequestPortal() => PortalRequested?.Invoke(m_LastClickHand);
        public void RequestPlay() => PlayRequested?.Invoke();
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
            CloseMapButton();
        }

        /// <summary>Shows the map's Recenter button at <paramref name="worldPose"/>, or removes it (null).</summary>
        public void SetMapButton(Matrix4x4? worldPose, Action clicked)
        {
            m_MapButtonClicked = clicked;
            if (worldPose == null) { CloseMapButton(); return; }
            if (m_MapButton == null)
            {
                var button = new VRMapButtonPanel();
                if (!button.Valid) { button.Dispose(); return; }
                button.Rig = m_Rig;
                button.Clicked += () => m_MapButtonClicked?.Invoke();
                m_MapButton = button;
            }
            m_MapButton.WorldPose = worldPose;
        }

        void CloseMapButton()
        {
            if (m_MapButton == null) return;
            for (int i = 0; i < m_Hands.Length; i++)
            {
                if (m_Hands[i].Hover == m_MapButton) m_Hands[i].Hover = null;
                if (m_Hands[i].Pressed == m_MapButton) m_Hands[i].Pressed = null;
            }
            DisposePanel(m_MapButton);
            m_MapButton = null;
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
            else Open(id, LoadLayout()?.placed?.Find(e => e.id == id));
        }

        // --- Opening and closing

        VRPanel Create(string id) => id switch
        {
            Project => new VRProjectPanel(),
            Hierarchy => new VRHierarchyPanel(m_Picking),
            Inspector => new VRInspectorPanel(),
            VRToolsPanel.Id => new VRToolsPanel(),
            VRSettingsPanel.Id => new VRSettingsPanel(),
            VRConsolePanel.Id => new VRConsolePanel(),
            VRHistoryPanel.Id => new VRHistoryPanel(),
            VRScreenPickerPanel.Id => CreateScreenPicker(),
            _ => null,
        };

        static bool Saved(string id) => id == Project || id == Hierarchy || id == Inspector || id == VRToolsPanel.Id || id == VRSettingsPanel.Id || id == VRConsolePanel.Id || id == VRHistoryPanel.Id;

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

        // --- Screens

        VRPanel CreateScreenPicker()
        {
            var recent = new List<(string, string)>();
            foreach (var e in LoadScreens().screens)
                if (!string.IsNullOrEmpty(e.source) && !IsScreenOpen(e.key)) recent.Add((e.key, e.title));
            var picker = new VRScreenPickerPanel(recent);
            picker.Chosen += (source, title) =>
            {
                if (m_Open.TryGetValue(VRScreenPickerPanel.Id, out var p)) Close(p);
                // A Recent row passes its key; anything else is a new source.
                var entry = LoadScreens().screens.Find(e => e.key == source);
                if (entry != null) OpenScreen(entry.source, entry.title, entry.key, null, entry.width);
                else OpenScreen(source, title, Application.platform == RuntimePlatform.WindowsEditor ? source : Guid.NewGuid().ToString("N"), null, k_ScreenWidth);
            };
            return picker;
        }

        bool IsScreenOpen(string key) => m_ScreenKeys.ContainsValue(key);

        /// <summary>Shows a desktop monitor or window on a new screen.</summary>
        void OpenScreen(string source, string title, string key, Matrix4x4? pose, float width)
        {
            if (m_Rig == null) return;
            var screen = new VRScreenPanel($"screen{++m_NextScreen}", new VRDesktopCapture(source, title), width, false);
            if (!AddPanel(screen, pose ?? ScreenPose(k_ScreenDistance, 0.3f))) return;
            m_ScreenKeys[screen] = key;
            SaveScreens();
        }

        /// <summary>Play Mode: the Game view on a big screen in front of you.</summary>
        public bool OpenGameScreen()
        {
            if (m_Rig == null) return false;
            var screen = new VRScreenPanel("game", new VRGameViewSource(), k_GameWidth, true);
            if (!AddPanel(screen, ScreenPose(k_GameDistance, 0.72f))) return false;
            VRLog.Info("Play Mode: Game view screen opened");
            return true;
        }

        // The bar's pose for a screen ahead of you; barDrop: how far below eye height the bar sits.
        Matrix4x4 ScreenPose(float distance, float barDrop)
        {
            var yaw = Quaternion.Euler(0f, m_Rig.HeadYaw, 0f);
            Vector3 world = m_Rig.HeadWorldPosition + yaw * Vector3.forward * distance + Vector3.down * barDrop;
            return m_Rig.Root.worldToLocalMatrix * Matrix4x4.TRS(world, yaw, Vector3.one);
        }

        bool AddPanel(VRPanel panel, Matrix4x4 poseInRig)
        {
            if (!panel.Valid)
            {
                panel.Dispose();
                VRLog.Error($"Could not open the {panel.Id} panel");
                return false;
            }
            panel.Rig = m_Rig;
            panel.CloseRequested += Close;
            panel.PoseInRig = poseInRig;
            m_Open[panel.Id] = panel;
            return true;
        }

        /// <summary>A message with an OK button, in front of you (replaces an open one).</summary>
        public void ShowMessage(string title, string text)
        {
            if (m_Rig == null) return;
            if (m_Open.TryGetValue(VRMessagePanel.Id, out var old)) Close(old);
            var message = new VRMessagePanel(title, text);
            AddPanel(message, DefaultPose(VRMessagePanel.Id));
        }

        static ScreenList LoadScreens()
        {
            try { return JsonUtility.FromJson<ScreenList>(EditorPrefs.GetString(k_ScreensPref, "")) ?? new ScreenList(); }
            catch (Exception) { return new ScreenList(); }
        }

        /// <summary>Records open screens (with their newest restore token) and keeps closed ones as Recent.</summary>
        void SaveScreens()
        {
            var list = LoadScreens();
            foreach (var e in list.screens) e.open = false;
            foreach (var pair in m_ScreenKeys)
            {
                var screen = pair.Key;
                var capture = screen.Source as VRDesktopCapture;
                var e = list.screens.Find(x => x.key == pair.Value);
                if (e == null)
                {
                    e = new ScreenEntry { key = pair.Value };
                    list.screens.Insert(0, e);
                }
                if (Application.platform == RuntimePlatform.WindowsEditor) e.source = pair.Value;
                else if (capture != null && !string.IsNullOrEmpty(capture.RestoreToken)) e.source = "token:" + capture.RestoreToken;
                e.title = screen.Source.Title;
                e.open = true;
                e.position = screen.PoseInRig.GetColumn(3);
                e.rotation = screen.PoseInRig.rotation;
                e.width = screen.Width;
            }
            list.screens.RemoveAll(e => string.IsNullOrEmpty(e.source) && !e.open);
            while (list.screens.Count > k_MaxScreenEntries) list.screens.RemoveAt(list.screens.Count - 1);
            EditorPrefs.SetString(k_ScreensPref, JsonUtility.ToJson(list));
        }

        void RestoreScreens()
        {
            foreach (var e in LoadScreens().screens)
                if (e.open && !string.IsNullOrEmpty(e.source))
                    OpenScreen(e.source, e.title, e.key, Matrix4x4.TRS(e.position, e.rotation, Vector3.one), e.width);
        }

        void UpdateScreens()
        {
            List<VRScreenPanel> gone = null;
            bool tokensChanged = false;
            foreach (var pair in m_ScreenKeys)
            {
                if (pair.Key.Gone) (gone ??= new List<VRScreenPanel>()).Add(pair.Key);
                if (pair.Key.Source is VRDesktopCapture c && c.RestoreToken != null && c.RestoreToken != c.SavedToken)
                {
                    c.SavedToken = c.RestoreToken;
                    tokensChanged = true;
                }
            }
            if (gone != null)
                foreach (var screen in gone)
                {
                    string message = screen.Source.Message;
                    Close(screen);
                    // Cancelling the desktop's picker isn't worth a message; failures are.
                    if (!string.IsNullOrEmpty(message) && !message.Contains("cancelled"))
                        ShowMessage("Screen", message);
                }
            else if (tokensChanged) SaveScreens();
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
            if (panel is VRScreenPanel screen && m_ScreenKeys.ContainsKey(screen))
            {
                SaveScreens(); // still open in the list: record where it was first
                m_ScreenKeys.Remove(screen);
                SaveScreens();
            }
            SaveLayout();
        }

        void DisposePanel(VRPanel panel)
        {
            if (m_Materials.TryGetValue(panel, out var m)) UnityEngine.Object.DestroyImmediate(m);
            m_Materials.Remove(panel);
            if (m_ContentMaterials.TryGetValue(panel, out var cm)) UnityEngine.Object.DestroyImmediate(cm);
            m_ContentMaterials.Remove(panel);
            panel.Dispose();
        }

        /// <summary>
        /// In front of your head at eye height, facing you: project left, inspector ahead, hierarchy right;
        /// tools further left, console further right, undo history ahead and lower.
        /// </summary>
        Matrix4x4 DefaultPose(string id)
        {
            float side = id == Project ? -k_OpenSideAngle : id == Hierarchy ? k_OpenSideAngle
                : id == VRToolsPanel.Id ? -2f * k_OpenSideAngle : id == VRConsolePanel.Id ? 2f * k_OpenSideAngle : 0f;
            if (id == VRHistoryPanel.Id)
            {
                var ahead = Quaternion.Euler(0f, m_Rig.HeadYaw, 0f);
                var low = Matrix4x4.TRS(m_Rig.HeadWorldPosition + ahead * Vector3.forward * 0.6f + Vector3.down * 0.35f, ahead * Quaternion.Euler(25f, 0f, 0f), Vector3.one);
                return m_Rig.Root.worldToLocalMatrix * low;
            }
            var yaw = Quaternion.Euler(0f, m_Rig.HeadYaw + side, 0f);
            // Messages and the screen list: a little closer and lower, in front of whatever is open.
            bool front = id == VRMessagePanel.Id || id == VRScreenPickerPanel.Id;
            Vector3 world = m_Rig.HeadWorldPosition + yaw * Vector3.forward * (front ? 0.62f : k_OpenDistance) + (front ? Vector3.down * 0.12f : Vector3.zero);
            var worldPose = Matrix4x4.TRS(world, yaw, Vector3.one); // +Z faces away from you
            return m_Rig.Root.worldToLocalMatrix * worldPose;
        }

        void SaveLayout()
        {
            if (PlayMode) return;
            var layout = new Layout { placed = LoadLayout()?.placed ?? new List<LayoutEntry>() };
            foreach (var p in m_Open.Values)
                if (Saved(p.Id))
                {
                    var entry = new LayoutEntry { id = p.Id, position = p.PoseInRig.GetColumn(3), rotation = p.PoseInRig.rotation };
                    layout.panels.Add(entry);
                    layout.placed.RemoveAll(e => e.id == p.Id);
                    layout.placed.Add(entry);
                }
            if (m_ScreenKeys.Count > 0) SaveScreens();
            EditorPrefs.SetString(k_LayoutPref, JsonUtility.ToJson(layout));
        }

        void RestoreLayout()
        {
            m_Restored = true;
            if (PlayMode) return;
            RestoreScreens();
            var layout = LoadLayout();
            if (layout != null) foreach (var e in layout.panels) Open(e.id, e);
        }

        static Layout LoadLayout()
        {
            var json = EditorPrefs.GetString(k_LayoutPref, "");
            if (string.IsNullOrEmpty(json)) return null;
            try { return JsonUtility.FromJson<Layout>(json); }
            catch (Exception e)
            {
                VRLog.Warn($"Could not read the panel layout: {e.Message}");
                return null;
            }
        }

        // --- Per frame

        /// <param name="handAvailable">Hands not busy holding objects or aiming a teleport (or, left, the radial menu).</param>
        public void Update(float dt, VRInput input, VRCameraRig rig, bool[] handAvailable)
        {
            m_Rig = rig;
            if (!m_Restored) RestoreLayout();

            UpdateMenu(dt, input, rig);
            foreach (var p in m_Open.Values) p.Tick();
            UpdateScreens();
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

        // --- Radial menu (left grip)

        /// <summary>Opens the radial menu on the left controller.</summary>
        public void OpenMenu(VRCameraRig rig, VRInput input)
        {
            if (m_Menu != null || PlayMode) return;
            m_Rig = rig;
            var menu = new VRMenuPanel(new[]
            {
                new VRMenuPanel.Item("Project", "d_Project", () => Toggle(Project), () => IsOpen(Project)),
                new VRMenuPanel.Item("Hierarchy", "d_UnityEditor.SceneHierarchyWindow", () => Toggle(Hierarchy), () => IsOpen(Hierarchy)),
                new VRMenuPanel.Item("Inspector", "d_UnityEditor.InspectorWindow", () => Toggle(Inspector), () => IsOpen(Inspector)),
                new VRMenuPanel.Item("Tools", "d_CustomTool", () => Toggle(VRToolsPanel.Id), () => IsOpen(VRToolsPanel.Id) || VRToolSettings.Mode != VRToolMode.None),
                new VRMenuPanel.Item("Console", "d_UnityEditor.ConsoleWindow", () => Toggle(VRConsolePanel.Id), () => IsOpen(VRConsolePanel.Id)),
                new VRMenuPanel.Item("Undo History", "d_UnityEditor.AnimationWindow", () => Toggle(VRHistoryPanel.Id), () => IsOpen(VRHistoryPanel.Id)),
                new VRMenuPanel.Item("Desktop Screen", "d_BuildSettings.Standalone", () => Toggle(VRScreenPickerPanel.Id), () => IsOpen(VRScreenPickerPanel.Id)),
                new VRMenuPanel.Item("Passthrough Portal", "d_scenevis_visible", () => PortalRequested?.Invoke((int)Hand.Right), () => PortalArmed),
                new VRMenuPanel.Item("Save Scenes", "d_SaveAs", SaveScenes),
                new VRMenuPanel.Item("Play", "d_PlayButton", RequestPlay),
                new VRMenuPanel.Item("Settings", "d_Settings", () => Toggle(VRSettingsPanel.Id), () => IsOpen(VRSettingsPanel.Id)),
            });
            if (!menu.Valid) { menu.Dispose(); return; }
            m_Menu = menu;
            PlaceMenu(rig, input);
        }

        // Rides on the left controller, turned to face your eyes.
        void PlaceMenu(VRCameraRig rig, VRInput input)
        {
            var left = input.Hands[(int)Hand.Left];
            if (!left.PoseValid) return;
            Matrix4x4 hand = rig.TrackingToWorld(left.DevicePoseValid ? left.DevicePose : left.TrackingPose);
            Vector3 centre = hand.MultiplyPoint3x4(k_MenuOffset);
            Vector3 forward = centre - rig.HeadWorldPosition;
            if (forward.sqrMagnitude < 1e-4f) forward = hand.GetColumn(2);
            m_Menu.WorldPose = Matrix4x4.TRS(centre, Quaternion.LookRotation(forward.normalized, Vector3.up), Vector3.one * k_MenuScale);
        }

        public void CloseMenu()
        {
            if (m_Menu == null) return;
            for (int i = 0; i < m_Hands.Length; i++)
            {
                if (m_Hands[i].Hover == m_Menu) m_Hands[i].Hover = null;
                if (m_Hands[i].Pressed == m_Menu) m_Hands[i].Pressed = null;
            }
            DisposePanel(m_Menu);
            m_Menu = null;
        }

        // Left stick towards an item, then let the stick go to choose it. Letting go of the grip cancels,
        // whatever is highlighted (changed your mind).
        void UpdateMenu(float dt, VRInput input, VRCameraRig rig)
        {
            if (m_Menu == null) return;
            var left = input.Hands[(int)Hand.Left];
            if (!left.Grab.Held)
            {
                CloseMenu();
                return;
            }
            float tilt = input.Fly.magnitude;
            if (m_Menu.Hot >= 0 && tilt < k_MenuStickRelease)
            {
                var run = m_Menu.Hot >= 0 ? m_Menu.ActionOf(m_Menu.Hot) : null;
                CloseMenu(); // first: an item may open a panel or start Play
                if (run != null)
                {
                    input.Pulse(Hand.Left, 0.02f, 0.4f);
                    run();
                }
                return;
            }
            PlaceMenu(rig, input);
            // While tilted, the item follows the stick; on the way back to the middle it stays put.
            int item = tilt > k_MenuStickReach ? m_Menu.ItemAt(input.Fly, k_MenuStickReach) : m_Menu.Hot;
            if (item != m_Menu.Hot)
            {
                m_Menu.Hot = item;
                if (item >= 0) input.Pulse(Hand.Left, 0.008f, 0.25f);
            }
            m_Menu.Tick();
        }

        /// <summary>Saves every open scene that has changes (one that was never saved needs the desktop's Save As).</summary>
        void SaveScenes()
        {
            for (int i = 0; i < SceneManager.sceneCount; i++)
            {
                var scene = SceneManager.GetSceneAt(i);
                if (scene.isDirty && string.IsNullOrEmpty(scene.path))
                {
                    ShowMessage("Save", "This scene has never been saved, so it has no file yet. Save it once on the desktop (File > Save As) to choose where it goes.");
                    return;
                }
            }
            if (EditorSceneManager.SaveOpenScenes()) VRLog.Info("Saved the open scenes");
            else ShowMessage("Save", "Saving the scene failed (see the Console).");
        }

        IEnumerable<VRPanel> Visible()
        {
            if (m_Menu != null) yield return m_Menu;
            if (m_MapButton != null) yield return m_MapButton;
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
                    if (m_ScreenKeys.Count > 0) SaveScreens();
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
            {
                if (p == m_Menu) continue; // the radial menu is worked with the left stick only
                if (p.Raycast(rig.Root, ray, out float d, out var px) && d < best)
                {
                    best = d;
                    hover = p;
                    pixel = px;
                }
                // A screen's picture: nothing to click, but grip moves the screen.
                if (p.RaycastContent(rig.Root, ray, out float dc) && dc < best)
                {
                    best = dc;
                    hover = p;
                    pixel = new Vector2(-10000f, -10000f);
                }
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
            if (hand.Grab.Pressed && hover != m_Menu && hover != m_MapButton)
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
                    if (p.Translucent)
                    {
                        mat.SetFloat("_SrcBlend", (float)UnityEngine.Rendering.BlendMode.One);
                        mat.SetFloat("_DstBlend", (float)UnityEngine.Rendering.BlendMode.OneMinusSrcAlpha);
                        mat.SetFloat("_ZWrite", 0f);
                        mat.renderQueue = (int)UnityEngine.Rendering.RenderQueue.Transparent;
                    }
                    m_Materials[p] = mat;
                }
                mat.SetFloat("_Visible", p.VisibleFraction);
                visuals.Quad(p.WorldMatrix(rig.Root), mat, rig.Cameras);

                var content = p.ContentTexture;
                var contentMatrix = p.ContentMatrix(rig.Root);
                if (content != null && contentMatrix != null)
                {
                    if (!m_ContentMaterials.TryGetValue(p, out var cm))
                    {
                        cm = new Material(m_Shader) { name = "VREditorPanel", hideFlags = HideFlags.HideAndDontSave };
                        m_ContentMaterials[p] = cm;
                    }
                    if (cm.mainTexture != content) cm.mainTexture = content;
                    cm.SetFloat("_FlipY", p.ContentFlipY ? 1f : 0f);
                    visuals.Quad(contentMatrix.Value, cm, rig.Cameras);
                }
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
