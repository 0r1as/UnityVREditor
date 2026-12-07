using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;

namespace MystaCloud.VREditor
{
    /// <summary>Text a panel wants typed: shown on the keyboard, handed to Commit on Done.</summary>
    sealed class VRTextRequest
    {
        public string Title;
        public string Text;
        public Action<string> Commit;
        /// <summary>Optional: called on every edit (live search); Cancel calls it with the original text.</summary>
        public Action<string> Changed;
    }

    /// <summary>
    /// The VR keyboard. Unlike other panels it reads each hand separately (UI Toolkit has a single
    /// mouse pointer, which two hands typing at once would confuse): every hand highlights its own
    /// key, a key types the moment the trigger goes down, and Back and the arrows repeat while held.
    /// Done hands the text to the request's Commit; Cancel just closes.
    /// A real keyboard works too while it's open: the first key pressed on it shrinks the VR keyboard
    /// to its text line (tap the line to bring the keys back); Enter is Done, Esc is Cancel.
    /// </summary>
    sealed class VRKeyboardPanel : VRPanel
    {
        public const string KeyboardId = "keyboard";
        public static readonly Vector2 PanelSize = new Vector2(0.72f, 0.3f);

        const float k_RepeatDelay = 0.45f, k_RepeatInterval = 0.06f, k_CapsDoubleTap = 0.4f;
        const float k_UnitPixels = 78f, k_RowPixels = 68f;
        const int k_VisibleChars = 46;
        const float k_TextLinePixels = 92f; // padding + text line: what stays visible when collapsed

        enum Kind { Char, Back, Shift, Left, Right, Space, Clear, Cancel, Done }

        sealed class Key
        {
            public Kind Kind;
            public string Normal, Shifted;
            public float Units = 1f;
            public Label Element;
            public bool Repeats => Kind == Kind.Back || Kind == Kind.Left || Kind == Kind.Right;
        }

        struct HandState
        {
            public Key Hover, Held;
            public bool WasDown;
            public float RepeatTimer;
        }

        // US layout; each pair is normal/shifted.
        static readonly string[][] s_CharRows =
        {
            new[] { "`~", "1!", "2@", "3#", "4$", "5%", "6^", "7&", "8*", "9(", "0)", "-_", "=+" },
            new[] { "qQ", "wW", "eE", "rR", "tT", "yY", "uU", "iI", "oO", "pP", "[{", "]}", "\\|" },
            new[] { "aA", "sS", "dD", "fF", "gG", "hH", "jJ", "kK", "lL", ";:", "'\"" },
            new[] { "zZ", "xX", "cC", "vV", "bB", "nN", "mM", ",<", ".>", "/?" },
        };

        readonly VRTextRequest m_Request;
        readonly List<Key> m_Keys = new List<Key>();
        readonly HandState[] m_Hands = new HandState[2];
        readonly Label m_Text, m_Hint;
        string m_Value;
        int m_Caret;
        bool m_Shift, m_Caps;
        double m_LastShiftTap = -10;
        Key m_ShiftKey;

        /// <summary>Done or Cancel was pressed; the manager closes the keyboard.</summary>
        public event Action Finished;

        public VRKeyboardPanel(VRTextRequest request) : base(KeyboardId, PanelSize)
        {
            m_Request = request;
            m_Value = request.Text ?? "";
            m_Caret = m_Value.Length;
            if (Root == null) return;

            var body = new NudgeArea(MoveCaret);
            body.AddToClassList("vre-kb");
            Root.Add(body);

            var display = new VisualElement();
            display.AddToClassList("vre-kb-display");
            var title = new Label(request.Title ?? "");
            title.AddToClassList("vre-kb-title");
            display.Add(title);
            m_Text = new Label { enableRichText = false };
            m_Text.AddToClassList("vre-kb-text");
            display.Add(m_Text);
            m_Hint = new Label("Enter: done    Esc: cancel");
            m_Hint.AddToClassList("vre-kb-hint");
            m_Hint.style.display = DisplayStyle.None;
            display.Add(m_Hint);
            body.Add(display);

            AddRow(body, s_CharRows[0], new Key { Kind = Kind.Back, Normal = "Back", Units = 1.5f });
            AddRow(body, s_CharRows[1]);
            AddRow(body, s_CharRows[2]);
            m_ShiftKey = new Key { Kind = Kind.Shift, Normal = "Shift", Units = 2f };
            AddRow(body, s_CharRows[3], new Key { Kind = Kind.Left, Normal = "◀" }, new Key { Kind = Kind.Right, Normal = "▶" }, m_ShiftKey);
            var bottom = Row(body);
            AddKey(bottom, new Key { Kind = Kind.Clear, Normal = "Clear", Units = 2f });
            AddKey(bottom, new Key { Kind = Kind.Cancel, Normal = "Cancel", Units = 2.5f });
            AddKey(bottom, new Key { Kind = Kind.Space, Normal = " ", Units = 6f });
            AddKey(bottom, new Key { Kind = Kind.Done, Normal = "Done", Units = 3f });

            UpdateLabels();
            UpdateText();
            VRKeyCapture.Begin(this);
        }

        public override void Dispose()
        {
            ReleaseKeys();
            base.Dispose();
        }

        /// <summary>Stop taking the real keyboard's keys.</summary>
        public void ReleaseKeys() => VRKeyCapture.End(this);

        /// <summary>Only the text line shows (someone is typing on a real keyboard).</summary>
        public bool Collapsed
        {
            get => VisibleFraction < 1f;
            set
            {
                if (value == Collapsed) return;
                VisibleFraction = value ? k_TextLinePixels / Pixels.y : 1f;
                m_Hint.style.display = value ? DisplayStyle.Flex : DisplayStyle.None;
                if (value)
                    for (int h = 0; h < 2; h++) SetHand(h, null, false, 0f);
            }
        }

        // --- Building

        static VisualElement Row(VisualElement body)
        {
            var row = new VisualElement();
            row.AddToClassList("vre-kb-row");
            body.Add(row);
            return row;
        }

        // Shift goes first in the bottom letter row, the other specials last.
        void AddRow(VisualElement body, string[] chars, params Key[] specials)
        {
            var row = Row(body);
            foreach (var k in specials)
                if (k.Kind == Kind.Shift) AddKey(row, k);
            foreach (var pair in chars)
                AddKey(row, new Key { Kind = Kind.Char, Normal = pair.Substring(0, 1), Shifted = pair.Substring(1, 1) });
            foreach (var k in specials)
                if (k.Kind != Kind.Shift) AddKey(row, k);
        }

        void AddKey(VisualElement row, Key key)
        {
            key.Element = new Label { enableRichText = false, userData = key };
            key.Element.AddToClassList("vre-kb-key");
            if (key.Kind != Kind.Char && key.Kind != Kind.Space) key.Element.AddToClassList("vre-kb-key--special");
            if (key.Kind == Kind.Done) key.Element.AddToClassList("vre-kb-key--done");
            key.Element.style.width = key.Units * k_UnitPixels - 6f;
            key.Element.style.height = k_RowPixels;
            row.Add(key.Element);
            m_Keys.Add(key);
        }

        void UpdateLabels()
        {
            bool upper = m_Shift || m_Caps;
            foreach (var k in m_Keys)
                k.Element.text = k.Kind == Kind.Char ? (upper ? k.Shifted : k.Normal) : k.Normal;
            m_ShiftKey.Element.EnableInClassList("vre-on", upper);
            m_ShiftKey.Element.text = m_Caps ? "Caps" : "Shift";
        }

        // Text with a caret; long text shows a window around the caret.
        string m_LastReported;

        void UpdateText()
        {
            if (m_Request.Changed != null && m_Value != m_LastReported)
            {
                bool first = m_LastReported == null;
                m_LastReported = m_Value;
                if (!first)
                {
                    try { m_Request.Changed(m_Value); }
                    catch (Exception e) { VRLog.Error($"Live text update failed: {e.Message}"); }
                }
            }
            string before = m_Value.Substring(0, m_Caret), after = m_Value.Substring(m_Caret);
            int half = k_VisibleChars / 2;
            if (m_Value.Length > k_VisibleChars)
            {
                int start = Mathf.Clamp(m_Caret - half, 0, m_Value.Length - k_VisibleChars);
                int end = Mathf.Min(m_Value.Length, start + k_VisibleChars);
                before = (start > 0 ? "…" : "") + m_Value.Substring(start, m_Caret - start);
                after = m_Value.Substring(m_Caret, end - m_Caret) + (end < m_Value.Length ? "…" : "");
            }
            m_Text.text = before + "|" + after;
        }

        // --- Hands (called by the panel manager every frame for each hand)

        /// <summary>
        /// One hand: the panel pixel it points at (null: not at the keyboard) and whether its trigger
        /// is held. Returns true if a key was typed, for a haptic tick.
        /// </summary>
        public bool SetHand(int hand, Vector2? pixel, bool triggerHeld, float dt)
        {
            ref var s = ref m_Hands[hand];
            if (Collapsed)
            {
                // Only the text line is showing: a trigger pull on it brings the keys back.
                bool pull = triggerHeld && pixel.HasValue && !s.WasDown;
                s.WasDown = triggerHeld && pixel.HasValue;
                if (pull) Collapsed = false;
                return pull;
            }
            Key over = pixel.HasValue ? KeyAt(pixel.Value) : null;
            if (over != s.Hover)
            {
                s.Hover?.Element.RemoveFromClassList("vre-kb-key--hover");
                s.Hover = over;
                RefreshHover();
            }

            bool typed = false;
            bool down = triggerHeld && pixel.HasValue;
            if (down && !s.WasDown && over != null)
            {
                s.Held = over;
                s.RepeatTimer = k_RepeatDelay;
                over.Element.AddToClassList("vre-kb-key--down");
                Press(over);
                typed = true;
            }
            else if (down && s.Held != null && s.Held.Repeats && s.Held == over)
            {
                if ((s.RepeatTimer -= dt) <= 0f)
                {
                    s.RepeatTimer = k_RepeatInterval;
                    Press(s.Held);
                    typed = true;
                }
            }
            if (!down && s.Held != null)
            {
                s.Held.Element.RemoveFromClassList("vre-kb-key--down");
                s.Held = null;
            }
            s.WasDown = down;
            return typed;
        }

        void RefreshHover()
        {
            foreach (var h in m_Hands)
                h.Hover?.Element.AddToClassList("vre-kb-key--hover");
        }

        Key KeyAt(Vector2 pixel)
        {
            for (var e = Pick(pixel); e != null; e = e.parent)
                if (e.userData is Key k) return k;
            return null;
        }

        // --- Typing

        void Press(Key key)
        {
            switch (key.Kind)
            {
                case Kind.Char:
                    Insert((m_Shift || m_Caps) ? key.Shifted : key.Normal);
                    if (m_Shift) { m_Shift = false; UpdateLabels(); }
                    break;
                case Kind.Space: Insert(" "); break;
                case Kind.Back:
                    if (m_Caret > 0)
                    {
                        m_Value = m_Value.Remove(m_Caret - 1, 1);
                        m_Caret--;
                        UpdateText();
                    }
                    break;
                case Kind.Left: MoveCaret(-1); break;
                case Kind.Right: MoveCaret(1); break;
                case Kind.Clear:
                    m_Value = "";
                    m_Caret = 0;
                    UpdateText();
                    break;
                case Kind.Shift:
                    double now = Time.realtimeSinceStartupAsDouble;
                    if (m_Caps) { m_Caps = false; m_Shift = false; }
                    else if (m_Shift && now - m_LastShiftTap < k_CapsDoubleTap) { m_Caps = true; m_Shift = false; }
                    else m_Shift = !m_Shift;
                    m_LastShiftTap = now;
                    UpdateLabels();
                    break;
                case Kind.Cancel:
                    try { m_Request.Changed?.Invoke(m_Request.Text ?? ""); }
                    catch (Exception e) { VRLog.Error($"Restoring text failed: {e.Message}"); }
                    Finished?.Invoke();
                    break;
                case Kind.Done:
                    try { m_Request.Commit?.Invoke(m_Value); }
                    catch (Exception e) { VRLog.Error($"Applying typed text failed: {e.Message}"); }
                    Finished?.Invoke();
                    break;
            }
        }

        // --- A real keyboard

        /// <summary>A key event from the editor while this keyboard is open.</summary>
        internal void PhysicalKey(Event e)
        {
            if (e.type != EventType.KeyDown) return;
            bool command = e.control || e.command;
            switch (e.keyCode)
            {
                case KeyCode.Return:
                case KeyCode.KeypadEnter: Press(Find(Kind.Done)); return;
                case KeyCode.Escape: Press(Find(Kind.Cancel)); return;
                case KeyCode.Backspace: Collapsed = true; Press(Find(Kind.Back)); return;
                case KeyCode.Delete:
                    Collapsed = true;
                    if (m_Caret < m_Value.Length) { m_Value = m_Value.Remove(m_Caret, 1); UpdateText(); }
                    return;
                case KeyCode.LeftArrow: Collapsed = true; MoveCaret(-1); return;
                case KeyCode.RightArrow: Collapsed = true; MoveCaret(1); return;
                case KeyCode.Home: Collapsed = true; m_Caret = 0; UpdateText(); return;
                case KeyCode.End: Collapsed = true; m_Caret = m_Value.Length; UpdateText(); return;
                case KeyCode.V when command:
                    Collapsed = true;
                    Insert((EditorGUIUtility.systemCopyBuffer ?? "").Replace("\r", "").Replace("\n", " "));
                    return;
            }
            // Unity sends the typed character as a separate KeyDown with keyCode None.
            if (!command && e.character >= ' ' && e.character != (char)127)
            {
                Collapsed = true;
                Insert(e.character.ToString());
            }
        }

        Key Find(Kind kind) => m_Keys.Find(k => k.Kind == kind);

        void Insert(string s)
        {
            m_Value = m_Value.Insert(m_Caret, s);
            m_Caret += s.Length;
            UpdateText();
        }

        void MoveCaret(int direction)
        {
            m_Caret = Mathf.Clamp(m_Caret + direction, 0, m_Value.Length);
            UpdateText();
        }

        // --- Testing

        /// <summary>Panel pixel at the centre of the key showing <paramref name="label"/> (headless tests).</summary>
        internal bool TryGetKeyPixel(string label, out Vector2 pixel)
        {
            foreach (var k in m_Keys)
                if (k.Element.text == label)
                {
                    pixel = k.Element.worldBound.center;
                    return true;
                }
            pixel = default;
            return false;
        }

        internal string Value => m_Value;

        /// <summary>
        /// Gets the real keyboard's keys to the open VR keyboard. Unity hands a key to the focused
        /// window first, and windows use keys like Backspace and Delete themselves, so a small
        /// "VR typing" window of ours takes keyboard focus while the keyboard is open and gives it
        /// back afterwards. It uses every key, so no shortcut fires meanwhile. Unity's global event
        /// hook catches keys if focus moves elsewhere (the user clicks another window). Only keys
        /// typed while the Unity application has focus arrive.
        /// </summary>
        static class VRKeyCapture
        {
            static readonly FieldInfo s_Field = typeof(EditorApplication).GetField("globalEventHandler", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
            static VRKeyboardPanel s_Target;
            static EditorWindow s_PreviousFocus;

            public static VRKeyboardPanel Target => s_Target;

            public static void Begin(VRKeyboardPanel target)
            {
                End(s_Target);
                s_Target = target;
                if (s_Field != null)
                {
                    var current = (EditorApplication.CallbackFunction)s_Field.GetValue(null);
                    // First in the list, so we see keys before shortcut handling does.
                    s_Field.SetValue(null, (EditorApplication.CallbackFunction)Delegate.Combine((EditorApplication.CallbackFunction)OnEvent, current));
                }
                s_PreviousFocus = EditorWindow.focusedWindow;
                if (!Application.isBatchMode) VRTypingWindow.Open();
            }

            public static void End(VRKeyboardPanel target)
            {
                if (target == null || s_Target != target) return;
                s_Target = null;
                if (s_Field != null)
                {
                    var current = (EditorApplication.CallbackFunction)s_Field.GetValue(null);
                    s_Field.SetValue(null, (EditorApplication.CallbackFunction)Delegate.Remove(current, (EditorApplication.CallbackFunction)OnEvent));
                }
                bool hadFocus = VRTypingWindow.CloseAll();
                if (hadFocus && s_PreviousFocus != null) s_PreviousFocus.Focus();
                s_PreviousFocus = null;
            }

            public static void OnEvent()
            {
                var e = Event.current;
                if (s_Target == null || e == null || (e.type != EventType.KeyDown && e.type != EventType.KeyUp)) return;
                s_Target.PhysicalKey(e);
                e.Use();
            }
        }

        /// <summary>The small desktop window that holds keyboard focus while you type into VR.</summary>
        sealed class VRTypingWindow : EditorWindow
        {
            public static void Open()
            {
                CloseAll();
                var w = CreateInstance<VRTypingWindow>();
                w.titleContent = new GUIContent("VR typing");
                w.hideFlags = HideFlags.DontSave;
                var main = EditorGUIUtility.GetMainWindowPosition();
                var size = new Vector2(460f, 64f);
                w.position = new Rect(main.center - size * 0.5f, size);
                w.ShowUtility();
                w.Focus();
            }

            /// <summary>Closes it; true if it had keyboard focus.</summary>
            public static bool CloseAll()
            {
                bool focused = false;
                foreach (var w in Resources.FindObjectsOfTypeAll<VRTypingWindow>())
                {
                    focused |= EditorWindow.focusedWindow == w;
                    w.Close();
                }
                return focused;
            }

            void OnGUI()
            {
                var target = VRKeyCapture.Target;
                if (target == null)
                {
                    // Left over after a script reload: nothing to type into.
                    EditorApplication.delayCall += () => { if (this != null) Close(); };
                    return;
                }
                VRKeyCapture.OnEvent();
                GUILayout.Label($"Typing into VR: {target.m_Request.Title}", EditorStyles.boldLabel);
                GUILayout.Label(target.m_Value, EditorStyles.label);
                if (Event.current.type == EventType.KeyDown) Repaint();
            }
        }

        /// <summary>Stick left/right anywhere on the keyboard moves the caret.</summary>
        sealed class NudgeArea : VisualElement, IVRNudge
        {
            readonly Action<int> m_Move;
            public NudgeArea(Action<int> move) { m_Move = move; }
            public void Nudge(int direction) => m_Move(direction);
        }
    }
}
