using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;

namespace MystaCloud.VREditor
{
    /// <summary>
    /// Unity's undo history: every step, oldest at the top, the current one marked and the steps you can
    /// redo dimmed below it. The trigger on a step undoes or redoes everything up to it. Reads the list
    /// through Unity's internal Undo.GetUndoList (by reflection; what its own Undo History window shows);
    /// without it only Undo / Redo work.
    /// </summary>
    sealed class VRHistoryPanel : VRPanel
    {
        public new const string Id = "history";
        const double k_RefreshSeconds = 0.3;

        // GetUndoList(List<string> steps, out int current) up to 2022.3; Unity 6 adds a bool (false: this session's list).
        static readonly MethodInfo s_GetUndoList = FindGetUndoList();

        static MethodInfo FindGetUndoList()
        {
            foreach (var m in typeof(Undo).GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
            {
                if (m.Name != "GetUndoList") continue;
                var p = m.GetParameters();
                if ((p.Length == 2 || (p.Length == 3 && p[2].ParameterType == typeof(bool)))
                    && p[0].ParameterType == typeof(List<string>) && p[1].ParameterType == typeof(int).MakeByRefType())
                    return m;
            }
            return null;
        }

        readonly List<string> m_Steps = new List<string>();
        readonly List<string> m_Rows = new List<string>(); // "(start)", then every step, oldest first
        readonly ListView m_List;
        readonly Label m_Status;
        int m_Current; // row of the current state
        double m_NextRefresh;
        string m_Signature;

        public VRHistoryPanel() : base(Id, new Vector2(0.5f, 0.75f))
        {
            if (Root == null) return;
            Root.Add(BuildTitleBar("Undo History", MakeButton("Undo", () => Step(-1)), MakeButton("Redo", () => Step(1))));
            m_Status = new Label();
            m_Status.AddToClassList("vre-dim");
            m_Status.AddToClassList("vre-history-status");
            Root.Add(m_Status);
            m_List = new ListView
            {
                fixedItemHeight = 56,
                selectionType = SelectionType.None,
                itemsSource = m_Rows,
                makeItem = () =>
                {
                    var row = new VisualElement();
                    row.AddToClassList("vre-row");
                    var marker = new Label { pickingMode = PickingMode.Ignore };
                    marker.AddToClassList("vre-history-marker");
                    var text = new Label { pickingMode = PickingMode.Ignore };
                    text.AddToClassList("vre-row-label");
                    row.Add(marker);
                    row.Add(text);
                    row.RegisterCallback<ClickEvent>(_ => { if (row.userData is int i) GoTo(i); });
                    return row;
                },
                bindItem = (row, i) =>
                {
                    row.userData = i;
                    row.Q<Label>(className: "vre-history-marker").text = i == m_Current ? "▶" : "";
                    row.Q<Label>(className: "vre-row-label").text = m_Rows[i];
                    row.EnableInClassList("vre-history-redo", i > m_Current);
                    row.EnableInClassList("vre-on", i == m_Current);
                },
            };
            m_List.style.flexGrow = 1;
            Root.Add(m_List);
            Undo.undoRedoPerformed += Dirty;
            Refresh(true);
        }

        public override void Dispose()
        {
            Undo.undoRedoPerformed -= Dirty;
            base.Dispose();
        }

        void Dirty() => m_NextRefresh = 0;

        public override void Tick()
        {
            double now = EditorApplication.timeSinceStartup;
            if (now < m_NextRefresh || VRUndoGroup.Active) return;
            m_NextRefresh = now + k_RefreshSeconds;
            Refresh(false);
        }

        void Refresh(bool force)
        {
            if (s_GetUndoList == null)
            {
                m_Status.text = "The list isn't available in this Unity version; Undo and Redo work.";
                return;
            }
            m_Steps.Clear();
            var args = s_GetUndoList.GetParameters().Length == 3 ? new object[] { m_Steps, 0, false } : new object[] { m_Steps, 0 };
            s_GetUndoList.Invoke(null, args);
            int cursor = (int)args[1]; // the step the scene is at now (-1: before the first)
            string signature = $"{m_Steps.Count}/{cursor}/{(m_Steps.Count > 0 ? m_Steps[m_Steps.Count - 1] : "")}";
            if (!force && signature == m_Signature) return;
            m_Signature = signature;

            m_Rows.Clear();
            m_Rows.Add("(start)");
            m_Rows.AddRange(m_Steps);
            m_Current = Mathf.Clamp(cursor + 1, 0, m_Rows.Count - 1);
            int undo = m_Current, redo = m_Rows.Count - 1 - m_Current;
            m_Status.text = m_Steps.Count == 0 ? "Nothing to undo yet." : $"{undo} to undo, {redo} to redo";
            m_List.RefreshItems();
            m_List.schedule.Execute(() => m_List.ScrollToItem(Mathf.Max(0, m_Current)));
        }

        void Step(int direction)
        {
            if (direction < 0) Undo.PerformUndo();
            else Undo.PerformRedo();
            Refresh(true);
        }

        /// <summary>Undo or redo until <paramref name="row"/> is the current state.</summary>
        void GoTo(int row)
        {
            int steps = row - m_Current;
            for (int i = 0; i < Mathf.Abs(steps); i++)
            {
                if (steps < 0) Undo.PerformUndo();
                else Undo.PerformRedo();
            }
            if (steps != 0) VRLog.Info(steps < 0 ? $"Undid {-steps} step(s)" : $"Redid {steps} step(s)");
            Refresh(true);
        }
    }
}
