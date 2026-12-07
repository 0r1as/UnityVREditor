using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.UIElements;
using Object = UnityEngine.Object;

namespace MystaCloud.VREditor
{
    /// <summary>
    /// Browses the project's Assets folder. Trigger on a folder opens it, on a scene opens the scene
    /// (asking in VR about unsaved changes), on a prefab or model places a new one in the scene,
    /// on anything else selects the asset. The Search box finds assets anywhere under Assets by name
    /// (Unity's search syntax works too, e.g. "t:Prefab crate"), updating as you type.
    /// </summary>
    sealed class VRProjectPanel : VRPanel
    {
        struct Entry
        {
            public string Path;
            public string Name;
            public bool IsFolder;
            public string Folder;   // shown under search results
        }

        const int k_MaxResults = 300;
        const double k_SearchDelay = 0.25; // seconds after the last keystroke

        readonly VisualElement m_Crumbs;
        readonly ListView m_List;
        readonly List<Entry> m_Entries = new List<Entry>();
        string m_Folder;
        bool m_Dirty = true;
        VisualElement m_Dialog;
        readonly Button m_Search, m_ClearSearch;
        string m_Query = "";
        string m_PendingQuery;
        double m_PendingAt;

        public VRProjectPanel() : base(VRPanelManager.Project, new Vector2(0.6f, 0.8f))
        {
            if (Root == null) return;
            Root.Add(BuildTitleBar("Project"));

            var searchBar = new VisualElement();
            searchBar.AddToClassList("vre-toolbar");
            m_Search = new Button(EditSearch);
            m_Search.AddToClassList("vre-search");
            searchBar.Add(m_Search);
            m_ClearSearch = new Button(() => SetQuery("")) { text = "Clear" };
            m_ClearSearch.AddToClassList("vre-crumb");
            searchBar.Add(m_ClearSearch);
            Root.Add(searchBar);

            m_Crumbs = new VisualElement();
            m_Crumbs.AddToClassList("vre-toolbar");
            Root.Add(m_Crumbs);

            m_List = new ListView
            {
                fixedItemHeight = 60,
                selectionType = SelectionType.None,
                itemsSource = m_Entries,
                makeItem = MakeRow,
                bindItem = BindRow,
            };
            m_List.style.flexGrow = 1;
            Root.Add(m_List);

            m_Folder = "Assets";
            EditorApplication.projectChanged += MarkDirty;
        }

        public override void Dispose()
        {
            EditorApplication.projectChanged -= MarkDirty;
            base.Dispose();
        }

        void MarkDirty() => m_Dirty = true;

        public override void Tick()
        {
            if (m_PendingQuery != null && EditorApplication.timeSinceStartup >= m_PendingAt)
            {
                string q = m_PendingQuery;
                m_PendingQuery = null;
                SetQuery(q);
            }
            if (!m_Dirty) return;
            m_Dirty = false;
            Populate();
        }

        // --- Listing

        // --- Search

        void EditSearch()
        {
            if (m_Dialog != null) return;
            RequestText("Search assets", m_Query, SetQuery, typed =>
            {
                m_PendingQuery = typed;
                m_PendingAt = EditorApplication.timeSinceStartup + k_SearchDelay;
            });
        }

        void SetQuery(string query)
        {
            query = (query ?? "").Trim();
            m_PendingQuery = null;
            if (query == m_Query) return;
            m_Query = query;
            m_Dirty = true;
        }

        void PopulateSearch()
        {
            var seen = new HashSet<string>();
            var found = new List<Entry>();
            foreach (var guid in AssetDatabase.FindAssets(m_Query, new[] { "Assets" }))
            {
                string path = AssetDatabase.GUIDToAssetPath(guid);
                if (string.IsNullOrEmpty(path) || !seen.Add(path)) continue;
                found.Add(new Entry
                {
                    Path = path,
                    Name = Path.GetFileName(path),
                    IsFolder = AssetDatabase.IsValidFolder(path),
                    Folder = Path.GetDirectoryName(path)?.Replace('\\', '/'),
                });
            }
            // Prefabs and models first (what you search for to place), then folders, then the rest; by name.
            int Rank(Entry e) => !e.IsFolder && IsPlaceablePath(e.Path) ? 0 : e.IsFolder ? 1 : 2;
            m_Entries.AddRange(found.OrderBy(Rank).ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase).Take(k_MaxResults));

            m_Crumbs.Clear();
            string count = found.Count > k_MaxResults ? $"First {k_MaxResults} of {found.Count} results" : found.Count == 1 ? "1 result" : $"{found.Count} results";
            m_Crumbs.Add(new Label(found.Count == 0 ? "Nothing found" : count) { pickingMode = PickingMode.Ignore });
        }

        void Populate()
        {
            if (!AssetDatabase.IsValidFolder(m_Folder)) m_Folder = "Assets";

            bool searching = m_Query.Length > 0;
            m_Search.text = searching ? $"Search: {m_Query}" : "Search…";
            m_Search.EnableInClassList("vre-dim", !searching);
            m_ClearSearch.style.display = searching ? DisplayStyle.Flex : DisplayStyle.None;

            m_Entries.Clear();
            if (searching)
            {
                PopulateSearch();
                m_List.RefreshItems();
                m_List.ScrollToItem(0);
                return;
            }
            foreach (var sub in AssetDatabase.GetSubFolders(m_Folder).OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
                m_Entries.Add(new Entry { Path = sub, Name = Path.GetFileName(sub), IsFolder = true });

            string full = Path.Combine(Directory.GetParent(Application.dataPath).FullName, m_Folder);
            if (Directory.Exists(full))
                foreach (var file in Directory.GetFiles(full).OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
                {
                    string name = Path.GetFileName(file);
                    if (name.EndsWith(".meta") || name.StartsWith(".")) continue;
                    m_Entries.Add(new Entry { Path = m_Folder + "/" + name, Name = name, IsFolder = false });
                }
            m_List.RefreshItems();
            m_List.ScrollToItem(0);

            // Breadcrumbs: Assets > Scenes > ...
            m_Crumbs.Clear();
            string path = "";
            foreach (var part in m_Folder.Split('/'))
            {
                path = path.Length == 0 ? part : path + "/" + part;
                string target = path;
                if (m_Crumbs.childCount > 0) m_Crumbs.Add(new Label("›") { pickingMode = PickingMode.Ignore });
                var crumb = new Button(() => Navigate(target)) { text = part };
                crumb.AddToClassList("vre-crumb");
                m_Crumbs.Add(crumb);
            }
        }

        VisualElement MakeRow()
        {
            var row = new VisualElement();
            row.AddToClassList("vre-row");
            var icon = new Image { pickingMode = PickingMode.Ignore };
            icon.AddToClassList("vre-row-icon");
            var label = new Label { pickingMode = PickingMode.Ignore };
            label.AddToClassList("vre-row-label");
            var folder = new Label { pickingMode = PickingMode.Ignore };
            folder.AddToClassList("vre-row-path");
            row.Add(icon);
            row.Add(label);
            row.Add(folder);
            row.RegisterCallback<ClickEvent>(_ =>
            {
                if (row.userData is int i && i < m_Entries.Count) Activate(m_Entries[i]);
            });
            return row;
        }

        void BindRow(VisualElement row, int index)
        {
            var e = m_Entries[index];
            row.userData = index;
            row.Q<Image>().image = AssetDatabase.GetCachedIcon(e.Path);
            var label = row.Q<Label>(className: "vre-row-label");
            label.text = e.IsFolder ? e.Name : Path.GetFileNameWithoutExtension(e.Name);
            label.EnableInClassList("vre-dim", !e.IsFolder && !e.Name.EndsWith(".unity") && !IsPlaceablePath(e.Path));
            var folder = row.Q<Label>(className: "vre-row-path");
            folder.text = e.Folder ?? "";
            folder.style.display = string.IsNullOrEmpty(e.Folder) ? DisplayStyle.None : DisplayStyle.Flex;
        }

        static bool IsPlaceable(Object asset) =>
            asset is GameObject && PrefabUtility.GetPrefabAssetType(asset) != PrefabAssetType.NotAPrefab;

        static bool IsPlaceablePath(string path) =>
            path.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase) || AssetDatabase.GetMainAssetTypeAtPath(path) == typeof(GameObject);

        void Navigate(string folder)
        {
            m_Folder = folder;
            m_Dirty = true;
        }

        void Activate(Entry e)
        {
            if (m_Dialog != null) return;
            if (e.IsFolder) { m_Query = ""; Navigate(e.Path); return; }
            if (e.Path.EndsWith(".unity", StringComparison.OrdinalIgnoreCase)) { OpenScene(e.Path); return; }

            var asset = AssetDatabase.LoadMainAssetAtPath(e.Path);
            if (asset == null) return;
            if (IsPlaceable(asset)) { RequestPlace((GameObject)asset); return; }
            Selection.activeObject = asset;
            EditorGUIUtility.PingObject(asset);
        }

        // --- Opening scenes

        void OpenScene(string path)
        {
            var dirty = new List<Scene>();
            for (int i = 0; i < SceneManager.sceneCount; i++)
            {
                var s = SceneManager.GetSceneAt(i);
                if (s.isDirty) dirty.Add(s);
            }
            if (dirty.Count == 0) { LoadScene(path); return; }

            string names = string.Join(", ", dirty.Select(s => string.IsNullOrEmpty(s.name) ? "Untitled" : s.name));
            bool untitled = dirty.Any(s => string.IsNullOrEmpty(s.path));
            string message = untitled
                ? $"{names} has never been saved. Save it on the desktop first, or open {Path.GetFileNameWithoutExtension(path)} without saving?"
                : $"Save changes to {names} before opening {Path.GetFileNameWithoutExtension(path)}?";

            var buttons = new List<Button>();
            if (!untitled)
                buttons.Add(MakeButton("Save", () =>
                {
                    CloseDialog();
                    foreach (var s in dirty)
                        if (!EditorSceneManager.SaveScene(s)) { VRLog.Error($"Saving {s.name} failed; not opening {path}"); return; }
                    LoadScene(path);
                }));
            buttons.Add(MakeButton("Don't save", () => { CloseDialog(); LoadScene(path); }));
            buttons.Add(MakeButton("Cancel", CloseDialog));
            ShowDialog(message, buttons);
        }

        static void LoadScene(string path)
        {
            // Not from inside the click event: opening a scene tears down a lot.
            EditorApplication.delayCall += () =>
            {
                VRLog.Info($"Opening scene {path}");
                EditorSceneManager.OpenScene(path, OpenSceneMode.Single);
            };
        }

        void ShowDialog(string message, List<Button> buttons)
        {
            m_Dialog = new VisualElement();
            m_Dialog.AddToClassList("vre-dialog");
            var box = new VisualElement();
            box.AddToClassList("vre-dialog-box");
            box.Add(new Label(message) { style = { whiteSpace = WhiteSpace.Normal } });
            var row = new VisualElement();
            row.AddToClassList("vre-dialog-buttons");
            foreach (var b in buttons) row.Add(b);
            box.Add(row);
            m_Dialog.Add(box);
            Root.Add(m_Dialog);
        }

        void CloseDialog()
        {
            m_Dialog?.RemoveFromHierarchy();
            m_Dialog = null;
        }
    }
}
