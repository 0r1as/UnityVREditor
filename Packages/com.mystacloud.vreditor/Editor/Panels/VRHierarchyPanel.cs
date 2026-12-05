using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.UIElements;

namespace MystaCloud.VREditor
{
    /// <summary>
    /// The open scenes' objects as a tree, kept in sync with Unity's selection both ways.
    /// "Go to" teleports you in front of the selected object.
    /// </summary>
    sealed class VRHierarchyPanel : VRPanel
    {
        const double k_RebuildDelay = 0.3; // hierarchyChanged can fire many times in a row
        const float k_GoToMinDistance = 2f;

        readonly VRPicking m_Picking;
        readonly TreeView m_Tree;
        readonly Dictionary<Object, int> m_Ids = new Dictionary<Object, int>();
        readonly Dictionary<int, Object> m_Objects = new Dictionary<int, Object>();
        readonly HashSet<int> m_Expanded = new HashSet<int>();
        int m_NextId = 1;
        double m_RebuildAt = 0;
        bool m_SelectionDirty = true;
        bool m_Syncing;

        public VRHierarchyPanel(VRPicking picking) : base(VRPanelManager.Hierarchy, new Vector2(0.6f, 0.8f))
        {
            m_Picking = picking;
            if (Root == null) return;
            Root.Add(BuildTitleBar("Hierarchy", MakeButton("Go to", GoToSelection)));

            m_Tree = new TreeView
            {
                fixedItemHeight = 60,
                selectionType = SelectionType.Multiple,
                makeItem = () =>
                {
                    var label = new Label();
                    label.AddToClassList("vre-row-label");
                    return label;
                },
                bindItem = (element, index) =>
                {
                    var label = (Label)element;
                    var data = m_Tree.GetItemDataForIndex<Object>(index);
                    var go = data as GameObject;
                    bool isScene = ReferenceEquals(data, null);
                    // A destroyed object (scene just closed) until the next rebuild: show nothing.
                    label.text = isScene ? SceneName(m_Tree.GetIdForIndex(index)) : go != null ? go.name : "";
                    label.EnableInClassList("vre-dim", go != null && !go.activeInHierarchy);
                    label.style.unityFontStyleAndWeight = isScene ? FontStyle.Bold : FontStyle.Normal;
                },
            };
            m_Tree.style.flexGrow = 1;
            m_Tree.selectionChanged += OnTreeSelectionChanged;
            m_Tree.itemExpandedChanged += args =>
            {
                if (args.isExpanded) m_Expanded.Add(args.id);
                else m_Expanded.Remove(args.id);
            };
            Root.Add(m_Tree);

            EditorApplication.hierarchyChanged += ScheduleRebuild;
            Selection.selectionChanged += OnUnitySelectionChanged;
            EditorSceneManager.sceneOpened += OnSceneOpened;
        }

        void OnSceneOpened(Scene scene, OpenSceneMode mode) => m_RebuildAt = 0; // right away, not after the delay

        public override void Dispose()
        {
            EditorApplication.hierarchyChanged -= ScheduleRebuild;
            Selection.selectionChanged -= OnUnitySelectionChanged;
            EditorSceneManager.sceneOpened -= OnSceneOpened;
            base.Dispose();
        }

        void ScheduleRebuild()
        {
            if (m_RebuildAt <= 0) m_RebuildAt = EditorApplication.timeSinceStartup + k_RebuildDelay;
        }

        void OnUnitySelectionChanged() => m_SelectionDirty = true;

        public override void Tick()
        {
            if (m_RebuildAt >= 0 && EditorApplication.timeSinceStartup >= m_RebuildAt)
            {
                m_RebuildAt = -1;
                Rebuild();
                m_SelectionDirty = true;
            }
            if (m_SelectionDirty && m_RebuildAt < 0)
            {
                m_SelectionDirty = false;
                SyncFromUnity();
            }
        }

        // --- Tree

        int IdOf(Object o)
        {
            if (!m_Ids.TryGetValue(o, out int id))
            {
                id = m_NextId++;
                m_Ids[o] = id;
            }
            m_Objects[id] = o;
            return id;
        }

        readonly Dictionary<int, string> m_SceneNames = new Dictionary<int, string>();
        readonly Dictionary<string, int> m_SceneIds = new Dictionary<string, int>();

        string SceneName(int id) => m_SceneNames.TryGetValue(id, out var n) ? n : "";

        void Rebuild()
        {
            m_Objects.Clear();
            foreach (var dead in m_Ids.Keys.Where(o => o == null).ToList()) m_Ids.Remove(dead);
            var roots = new List<TreeViewItemData<Object>>();
            for (int i = 0; i < SceneManager.sceneCount; i++)
            {
                var scene = SceneManager.GetSceneAt(i);
                if (!scene.isLoaded) continue;
                var children = scene.GetRootGameObjects().Where(Visible).Select(Item).ToList();
                string key = string.IsNullOrEmpty(scene.path) ? "untitled:" + i : scene.path;
                if (!m_SceneIds.TryGetValue(key, out int sceneId))
                {
                    sceneId = m_NextId++;
                    m_SceneIds[key] = sceneId;
                    m_Expanded.Add(sceneId); // scenes start open
                }
                m_SceneNames[sceneId] = string.IsNullOrEmpty(scene.name) ? "Untitled" : scene.name;
                roots.Add(new TreeViewItemData<Object>(sceneId, null, children));
            }
            m_Tree.SetRootItems(roots);
            m_Tree.Rebuild();
            foreach (int id in m_Expanded.ToList())
                if (m_Objects.ContainsKey(id) || m_SceneNames.ContainsKey(id))
                    m_Tree.ExpandItem(id, false, false);
            m_Tree.RefreshItems();
        }

        static bool Visible(GameObject go) => (go.hideFlags & HideFlags.HideInHierarchy) == 0;

        TreeViewItemData<Object> Item(GameObject go)
        {
            var children = new List<TreeViewItemData<Object>>();
            foreach (Transform child in go.transform)
                if (Visible(child.gameObject)) children.Add(Item(child.gameObject));
            return new TreeViewItemData<Object>(IdOf(go), go, children);
        }

        // --- Selection

        void OnTreeSelectionChanged(IEnumerable<object> items)
        {
            if (m_Syncing) return;
            var gos = items.OfType<GameObject>().ToArray();
            Undo.IncrementCurrentGroup();
            Selection.objects = gos;
        }

        void SyncFromUnity()
        {
            var ids = new List<int>();
            foreach (var go in Selection.gameObjects)
            {
                if (!go.scene.IsValid() || !m_Ids.TryGetValue(go, out int id)) continue;
                ids.Add(id);
                // Open the parents so the selection is visible.
                for (var t = go.transform.parent; t != null; t = t.parent)
                    if (m_Ids.TryGetValue(t.gameObject, out int pid) && m_Expanded.Add(pid))
                        m_Tree.ExpandItem(pid, false, false);
            }
            m_Syncing = true;
            m_Tree.RefreshItems();
            m_Tree.SetSelectionByIdWithoutNotify(ids);
            if (ids.Count > 0) m_Tree.ScrollToItemById(ids[0]);
            m_Syncing = false;
        }

        // --- Go to

        void GoToSelection()
        {
            var go = Selection.activeGameObject;
            if (go == null || !go.scene.IsValid() || Rig == null) return;

            Vector3 center = go.transform.position;
            float radius = 0.5f;
            float floor = center.y;
            if (m_Picking.TryGetLocalBounds(go, out var local))
            {
                var m = go.transform.localToWorldMatrix;
                var world = new Bounds(m.MultiplyPoint3x4(VRPicking.Corner(local, 0)), Vector3.zero);
                for (int i = 1; i < 8; i++) world.Encapsulate(m.MultiplyPoint3x4(VRPicking.Corner(local, i)));
                center = world.center;
                radius = world.extents.magnitude;
                floor = world.min.y;
            }

            Vector3 from = Rig.HeadWorldPosition - center;
            from.y = 0f;
            if (from.sqrMagnitude < 1e-4f) from = Vector3.back;
            Vector3 stand = center + from.normalized * Mathf.Max(k_GoToMinDistance, radius * 1.5f);
            Rig.TeleportHeadTo(new Vector3(stand.x, floor, stand.z));
            Vector3 look = center - Rig.HeadWorldPosition;
            Rig.SetHeadYaw(Mathf.Atan2(look.x, look.z) * Mathf.Rad2Deg);
        }
    }
}
