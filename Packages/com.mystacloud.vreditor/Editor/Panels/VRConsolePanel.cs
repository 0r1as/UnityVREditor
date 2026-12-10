using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;

namespace MystaCloud.VREditor
{
    /// <summary>
    /// Unity's Console in VR: the same messages (compile errors included), newest at the bottom, with
    /// Errors / Warnings / Messages filters and Clear. The trigger on a message shows all of it.
    /// Reads the editor's own log entries (internal LogEntries, by reflection); if those can't be read it
    /// shows what was logged since the panel opened.
    /// </summary>
    sealed class VRConsolePanel : VRPanel
    {
        public new const string Id = "console";
        const double k_RefreshSeconds = 0.5;
        const int k_MaxEntries = 1000;

        enum Kind { Log, Warning, Error }

        sealed class Entry
        {
            public string Message;
            public Kind Kind;
        }

        // ConsoleWindow.Mode bits (UnityEditor): which entries are errors or warnings.
        const int k_ErrorModes = 1 | 2 | 16 | 64 | 256 | 2048 | 8192 | 131072 | 1048576 | 2097152 | 4194304;
        const int k_WarningModes = 128 | 512 | 4096;

        static bool s_ShowLog = true, s_ShowWarnings = true, s_ShowErrors = true; // this session

        readonly List<Entry> m_All = new List<Entry>();
        readonly List<Entry> m_Shown = new List<Entry>();
        readonly ListView m_List;
        readonly Button m_Errors, m_Warnings, m_Logs;
        readonly Texture m_ErrorIcon, m_WarningIcon, m_InfoIcon;
        double m_NextRefresh;
        int m_LastCount = -1;
        string m_LastFirst;

        // Fallback: messages since the panel opened.
        readonly bool m_Reflection;
        readonly object m_Lock = new object();
        readonly List<Entry> m_Received = new List<Entry>();
        bool m_ReceivedChanged;

        public VRConsolePanel() : base(Id, new Vector2(0.8f, 0.6f))
        {
            if (Root == null) return;
            m_ErrorIcon = Icon("console.erroricon.sml");
            m_WarningIcon = Icon("console.warnicon.sml");
            m_InfoIcon = Icon("console.infoicon.sml");

            m_Errors = Filter(() => s_ShowErrors = !s_ShowErrors);
            m_Warnings = Filter(() => s_ShowWarnings = !s_ShowWarnings);
            m_Logs = Filter(() => s_ShowLog = !s_ShowLog);
            var clear = MakeButton("Clear", Clear);
            Root.Add(BuildTitleBar("Console", clear, m_Errors, m_Warnings, m_Logs));

            m_List = new ListView
            {
                fixedItemHeight = 56,
                selectionType = SelectionType.None,
                itemsSource = m_Shown,
                makeItem = () =>
                {
                    var row = new VisualElement();
                    row.AddToClassList("vre-row");
                    row.AddToClassList("vre-console-row");
                    var icon = new Image { pickingMode = PickingMode.Ignore };
                    icon.AddToClassList("vre-row-icon");
                    var text = new Label { pickingMode = PickingMode.Ignore };
                    text.AddToClassList("vre-row-label");
                    row.Add(icon);
                    row.Add(text);
                    row.RegisterCallback<ClickEvent>(_ =>
                    {
                        if (row.userData is int i && i < m_Shown.Count) ShowEntry(m_Shown[i]);
                    });
                    return row;
                },
                bindItem = (row, i) =>
                {
                    var e = m_Shown[i];
                    row.userData = i;
                    row.Q<Image>().image = e.Kind == Kind.Error ? m_ErrorIcon : e.Kind == Kind.Warning ? m_WarningIcon : m_InfoIcon;
                    row.Q<Label>().text = FirstLine(e.Message);
                    row.EnableInClassList("vre-console-error", e.Kind == Kind.Error);
                },
            };
            m_List.style.flexGrow = 1;
            Root.Add(m_List);

            m_Reflection = LogReader.Available;
            if (!m_Reflection)
            {
                VRLog.Warn("Couldn't read Unity's Console entries in this version; the VR Console shows messages from now on");
                Application.logMessageReceivedThreaded += OnLog;
            }
            Refresh(true);
        }

        public override void Dispose()
        {
            if (!m_Reflection) Application.logMessageReceivedThreaded -= OnLog;
            base.Dispose();
        }

        static Texture Icon(string name) => EditorGUIUtility.FindTexture("d_" + name) ?? EditorGUIUtility.FindTexture(name);

        Button Filter(Action toggle)
        {
            var b = MakeButton("", () =>
            {
                toggle();
                ApplyFilter(false);
            });
            b.AddToClassList("vre-console-filter");
            return b;
        }

        void OnLog(string condition, string stackTrace, LogType type)
        {
            var kind = type == LogType.Warning ? Kind.Warning : type == LogType.Log ? Kind.Log : Kind.Error;
            lock (m_Lock)
            {
                m_Received.Add(new Entry { Message = string.IsNullOrEmpty(stackTrace) ? condition : condition + "\n" + stackTrace, Kind = kind });
                if (m_Received.Count > k_MaxEntries) m_Received.RemoveAt(0);
                m_ReceivedChanged = true;
            }
        }

        public override void Tick()
        {
            double now = EditorApplication.timeSinceStartup;
            if (now < m_NextRefresh) return;
            m_NextRefresh = now + k_RefreshSeconds;
            Refresh(false);
        }

        void Refresh(bool force)
        {
            if (m_Reflection)
            {
                // Re-read only when the console changed (count or first entry: cleared and refilled).
                int count = LogReader.Count();
                string first = count > 0 ? LogReader.FirstMessage() : null;
                if (!force && count == m_LastCount && first == m_LastFirst) return;
                m_LastCount = count;
                m_LastFirst = first;
                m_All.Clear();
                foreach (var (message, mode) in LogReader.Read(k_MaxEntries))
                    m_All.Add(new Entry { Message = message, Kind = (mode & k_ErrorModes) != 0 ? Kind.Error : (mode & k_WarningModes) != 0 ? Kind.Warning : Kind.Log });
            }
            else
            {
                lock (m_Lock)
                {
                    if (!force && !m_ReceivedChanged) return;
                    m_ReceivedChanged = false;
                    m_All.Clear();
                    m_All.AddRange(m_Received);
                }
            }
            ApplyFilter(true);
        }

        void ApplyFilter(bool scrollToEnd)
        {
            int errors = 0, warnings = 0, logs = 0;
            m_Shown.Clear();
            foreach (var e in m_All)
            {
                if (e.Kind == Kind.Error) errors++;
                else if (e.Kind == Kind.Warning) warnings++;
                else logs++;
                if (e.Kind == Kind.Error ? s_ShowErrors : e.Kind == Kind.Warning ? s_ShowWarnings : s_ShowLog) m_Shown.Add(e);
            }
            m_Errors.text = $"Errors {errors}";
            m_Warnings.text = $"Warnings {warnings}";
            m_Logs.text = $"Messages {logs}";
            m_Errors.EnableInClassList("vre-on", s_ShowErrors);
            m_Warnings.EnableInClassList("vre-on", s_ShowWarnings);
            m_Logs.EnableInClassList("vre-on", s_ShowLog);
            m_List.RefreshItems();
            if (scrollToEnd && m_Shown.Count > 0) m_List.schedule.Execute(() => m_List.ScrollToItem(m_Shown.Count - 1));
        }

        void Clear()
        {
            if (m_Reflection) LogReader.Clear();
            else lock (m_Lock) { m_Received.Clear(); m_ReceivedChanged = true; }
            Refresh(true);
        }

        static string FirstLine(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            int n = s.IndexOf('\n');
            return n < 0 ? s : s.Substring(0, n);
        }

        void ShowEntry(Entry e)
        {
            var box = new VisualElement();
            box.AddToClassList("vre-console-detail");
            var scroll = new ScrollView();
            scroll.AddToClassList("vre-console-detail-scroll");
            var text = new Label(e.Message) { enableRichText = false };
            text.style.whiteSpace = WhiteSpace.Normal;
            scroll.Add(text);
            box.Add(scroll);
            var buttons = new VisualElement();
            buttons.AddToClassList("vre-field-buttons");
            buttons.Add(MakeButton("Close", CloseOverlay));
            box.Add(buttons);
            ShowOverlay(box);
        }

        /// <summary>UnityEditor.LogEntries / LogEntry (internal; the same from 2021.3 to Unity 6).</summary>
        static class LogReader
        {
            static readonly Type s_Entries = typeof(Editor).Assembly.GetType("UnityEditor.LogEntries");
            static readonly Type s_Entry = typeof(Editor).Assembly.GetType("UnityEditor.LogEntry");
            const BindingFlags k_Static = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            static readonly MethodInfo s_Start = s_Entries?.GetMethod("StartGettingEntries", k_Static);
            static readonly MethodInfo s_End = s_Entries?.GetMethod("EndGettingEntries", k_Static);
            static readonly MethodInfo s_GetCount = s_Entries?.GetMethod("GetCount", k_Static);
            static readonly MethodInfo s_Get = s_Entries?.GetMethod("GetEntryInternal", k_Static);
            static readonly MethodInfo s_Clear = s_Entries?.GetMethod("Clear", k_Static);
            static readonly PropertyInfo s_Flags = s_Entries?.GetProperty("consoleFlags", k_Static);
            // ConsoleWindow.ConsoleFlags: Collapse, and the Messages / Warnings / Errors toggles.
            const int k_Collapse = 1, k_ShowAll = (1 << 7) | (1 << 8) | (1 << 9);
            static readonly FieldInfo s_Message = s_Entry?.GetField("message", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            static readonly FieldInfo s_Mode = s_Entry?.GetField("mode", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

            public static bool Available => s_Start != null && s_End != null && s_GetCount != null && s_Get != null && s_Message != null && s_Mode != null;

            public static int Count()
            {
                int saved = ShowAll();
                try { return (int)s_GetCount.Invoke(null, null); }
                finally { Restore(saved); }
            }

            // The desktop Console's filters (and collapse) apply to what LogEntries returns: show everything
            // while we read, then put them back. Returns the previous flags (-1 if they can't be changed).
            static int ShowAll()
            {
                if (s_Flags == null) return -1;
                int flags = (int)s_Flags.GetValue(null);
                int all = (flags | k_ShowAll) & ~k_Collapse;
                if (all != flags) s_Flags.SetValue(null, all);
                return flags;
            }

            static void Restore(int flags)
            {
                if (flags >= 0 && (int)s_Flags.GetValue(null) != flags) s_Flags.SetValue(null, flags);
            }

            public static string FirstMessage()
            {
                foreach (var (m, _) in Read(1, fromStart: true)) return m;
                return null;
            }

            /// <summary>The last <paramref name="max"/> entries (or the first, <paramref name="fromStart"/>), oldest first.</summary>
            public static List<(string, int)> Read(int max, bool fromStart = false)
            {
                var result = new List<(string, int)>();
                var entry = Activator.CreateInstance(s_Entry);
                var args = new object[2];
                int saved = ShowAll();
                s_Start.Invoke(null, null);
                try
                {
                    int count = (int)s_GetCount.Invoke(null, null);
                    int first = fromStart ? 0 : Math.Max(0, count - max);
                    int last = fromStart ? Math.Min(count, max) : count;
                    for (int i = first; i < last; i++)
                    {
                        args[0] = i;
                        args[1] = entry;
                        if (!(bool)s_Get.Invoke(null, args)) continue;
                        result.Add(((string)s_Message.GetValue(entry) ?? "", (int)s_Mode.GetValue(entry)));
                    }
                }
                finally
                {
                    s_End.Invoke(null, null);
                    Restore(saved);
                }
                return result;
            }

            public static void Clear() => s_Clear?.Invoke(null, null);
        }
    }
}
