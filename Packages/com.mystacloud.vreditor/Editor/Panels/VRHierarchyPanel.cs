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
    /// Built on a flat ListView (indent + arrow drawn here) rather than UI Toolkit's TreeView, which
    /// doesn't exist at runtime before Unity 2022.2 and changed its API after that.
    /// </summary>
    sealed class VRHierarchyPanel : VRPanel
    {
        const double k_RebuildDelay = 0.3; // hierarchyChanged can fire many times in a row
        const float k_GoToMinDistance = 2f;
        const float k_Indent = 34f;

        sealed class Row
        {
            public int Id;
            public GameObject Go;      // null for a scene header
            public string SceneName;
            public int Depth;
            public bool HasChildren;
        }

        readonly VRPicking m_Picking;
        readonly ListView m_List;
        readonly List<Row> m_Rows = new List<Row>();
        readonly Dictionary<Object, int> m_Ids = new Dictionary<Object, int>();
        readonly Dictionary<string, int> m_SceneIds = new Dictionary<string, int>();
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

            m_List = new ListView
            {
                fixedItemHeight = 60,
                selectionType = SelectionType.Multiple,
                itemsSource = m_Rows,
                makeItem = MakeRow,
                bindItem = BindRow,
            };
            m_List.style.flexGrow = 1;
#if UNITY_2022_2_OR_NEWER
            m_List.selectionChanged += OnListSelectionChanged;
#else
            m_List.onSelectionChange += OnListSelectionChanged;
#endif
            Root.Add(m_List);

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

        // --- Rows

        VisualElement MakeRow()
        {
            var row = new VisualElement();
            row.AddToClassList("vre-tree-row");
            var arrow = new Label();
            arrow.AddToClassList("vre-tree-arrow");
            // The arrow opens/closes without selecting the row.
            arrow.RegisterCallback<PointerDownEvent>(e =>
            {
                if (arrow.userData is int id) Toggle(id);
                e.StopPropagation();
            });
            arrow.RegisterCallback<PointerUpEvent>(e => e.StopPropagation());
            row.Add(arrow);
            var label = new Label();
            label.AddToClassList("vre-row-label");
            row.Add(label);
            return row;
        }

        void BindRow(VisualElement element, int index)
        {
            if (index < 0 || index >= m_Rows.Count) return;
            var r = m_Rows[index];
            var arrow = (Label)element[0];
            var label = (Label)element[1];
            element.style.paddingLeft = r.Depth * k_Indent;
            arrow.text = r.HasChildren ? (m_Expanded.Contains(r.Id) ? "▼" : "▶") : "";
            arrow.userData = r.HasChildren ? (object)r.Id : null;
            bool isScene = r.Go is null;
            // A destroyed object (scene just closed) until the next rebuild: show nothing.
            label.text = isScene ? r.SceneName : r.Go != null ? r.Go.name : "";
            label.EnableInClassList("vre-dim", r.Go != null && !r.Go.activeInHierarchy);
            label.style.unityFontStyleAndWeight = isScene ? FontStyle.Bold : FontStyle.Normal;
        }

        void Toggle(int id)
        {
            if (!m_Expanded.Remove(id)) m_Expanded.Add(id);
            Rebuild();
            m_SelectionDirty = true;
        }

        int IdOf(Object o)
        {
            if (!m_Ids.TryGetValue(o, out int id))
            {
                id = m_NextId++;
                m_Ids[o] = id;
            }
            return id;
        }

        void Rebuild()
        {
            foreach (var dead in m_Ids.Keys.Where(o => o == null).ToList()) m_Ids.Remove(dead);
            m_Rows.Clear();
            for (int i = 0; i < SceneManager.sceneCount; i++)
            {
                var scene = SceneManager.GetSceneAt(i);
                if (!scene.isLoaded) continue;
                string key = string.IsNullOrEmpty(scene.path) ? "untitled:" + i : scene.path;
                if (!m_SceneIds.TryGetValue(key, out int sceneId))
                {
                    sceneId = m_NextId++;
                    m_SceneIds[key] = sceneId;
                    m_Expanded.Add(sceneId); // scenes start open
                }
                var roots = scene.GetRootGameObjects().Where(Visible).ToList();
                m_Rows.Add(new Row
                {
                    Id = sceneId,
                    SceneName = string.IsNullOrEmpty(scene.name) ? "Untitled" : scene.name,
                    HasChildren = roots.Count > 0,
                });
                if (m_Expanded.Contains(sceneId))
                    foreach (var go in roots) AddRows(go, 1);
            }
            m_List.RefreshItems();
        }

        void AddRows(GameObject go, int depth)
        {
            int id = IdOf(go);
            bool hasChildren = false;
            foreach (Transform child in go.transform)
                if (Visible(child.gameObject)) { hasChildren = true; break; }
            m_Rows.Add(new Row { Id = id, Go = go, Depth = depth, HasChildren = hasChildren });
            if (!hasChildren || !m_Expanded.Contains(id)) return;
            foreach (Transform child in go.transform)
                if (Visible(child.gameObject)) AddRows(child.gameObject, depth + 1);
        }

        static bool Visible(GameObject go) => (go.hideFlags & HideFlags.HideInHierarchy) == 0;

        // --- Selection

        void OnListSelectionChanged(IEnumerable<object> items)
        {
            if (m_Syncing) return;
            var gos = items.OfType<Row>().Select(r => r.Go).Where(g => g != null).ToArray();
            Undo.IncrementCurrentGroup();
            Selection.objects = gos;
        }

        void SyncFromUnity()
        {
            // Open the parents so the selection is visible.
            bool opened = false;
            foreach (var go in Selection.gameObjects)
            {
                if (!go.scene.IsValid()) continue;
                for (var t = go.transform.parent; t != null; t = t.parent)
                    opened |= m_Expanded.Add(IdOf(t.gameObject));
            }
            if (opened) Rebuild();

            var selected = new HashSet<GameObject>(Selection.gameObjects);
            var indices = new List<int>();
            for (int i = 0; i < m_Rows.Count; i++)
                if (m_Rows[i].Go != null && selected.Contains(m_Rows[i].Go)) indices.Add(i);
            m_Syncing = true;
            m_List.SetSelectionWithoutNotify(indices);
            if (indices.Count > 0) m_List.ScrollToItem(indices[0]);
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
