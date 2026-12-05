using UnityEngine;
using UnityEngine.UIElements;

namespace MystaCloud.VREditor
{
    /// <summary>The button row under the map: opens and closes the other panels.</summary>
    sealed class VRMenuPanel : VRPanel
    {
        public static readonly Vector2 PanelSize = new Vector2(0.4f, 0.05f);

        readonly VRPanelManager m_Manager;
        readonly Button m_Project, m_Hierarchy, m_Inspector;

        public VRMenuPanel(VRPanelManager manager) : base("menu", PanelSize)
        {
            m_Manager = manager;
            if (Root == null) return;
            Root.AddToClassList("vre-menu");
            m_Project = MakeButton("Project", () => m_Manager.Toggle(VRPanelManager.Project));
            m_Hierarchy = MakeButton("Hierarchy", () => m_Manager.Toggle(VRPanelManager.Hierarchy));
            m_Inspector = MakeButton("Inspector", () => m_Manager.Toggle(VRPanelManager.Inspector));
            Root.Add(m_Project);
            Root.Add(m_Hierarchy);
            Root.Add(m_Inspector);
        }

        /// <summary>Highlights the buttons of open panels.</summary>
        public void Refresh()
        {
            m_Project?.EnableInClassList("vre-on", m_Manager.IsOpen(VRPanelManager.Project));
            m_Hierarchy?.EnableInClassList("vre-on", m_Manager.IsOpen(VRPanelManager.Hierarchy));
            m_Inspector?.EnableInClassList("vre-on", m_Manager.IsOpen(VRPanelManager.Inspector));
        }
    }
}
