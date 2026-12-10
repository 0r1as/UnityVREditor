using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEditorInternal;
using UnityEngine;
using UnityEngine.UIElements;
using Object = UnityEngine.Object;

namespace MystaCloud.VREditor
{
    // Adding, removing, copying, pasting and reordering components.
    sealed partial class VRInspectorPanel
    {
        // What was last copied here (Unity's own clipboard holds the values; this is only for the labels).
        static Type s_CopiedType;
        static string s_CopiedName;

        /// <summary>The "⋯" on a component's title bar.</summary>
        void OpenComponentMenu(Component c, string title)
        {
            var go = c.gameObject;
            bool isTransform = c is Transform;
            var list = new VisualElement();
            list.AddToClassList("vre-overlay-list");
            var heading = new Label(title);
            heading.AddToClassList("vre-overlay-heading");
            list.Add(heading);

            void Item(string text, Action run, bool enabled = true, bool danger = false)
            {
                var b = MakeButton(text, () =>
                {
                    CloseOverlay();
                    run();
                    m_Dirty = true;
                });
                b.AddToClassList("vre-overlay-item");
                if (danger) b.AddToClassList("vre-danger");
                b.SetEnabled(enabled);
                list.Add(b);
            }

            Item("Copy Component", () => CopyComponent(c, title));
            bool fits = s_CopiedType == null || s_CopiedType == c.GetType();
            Item(s_CopiedType != null ? $"Paste Values ({s_CopiedName})" : "Paste Values", () => PasteValues(c, title), fits);
            if (!isTransform)
            {
                Item(s_CopiedType != null ? $"Paste As New ({s_CopiedName})" : "Paste As New", () => PasteAsNew(go));
                var all = go.GetComponents<Component>();
                int index = Array.IndexOf(all, c);
                Item("Move Up", () => Reorder(c, title, true), index > 1);
                Item("Move Down", () => Reorder(c, title, false), index >= 0 && index < all.Length - 1);
                Item("Remove Component", () => RemoveComponent(c, title), true, true);
            }
            var cancel = MakeButton("Cancel", CloseOverlay);
            cancel.AddToClassList("vre-overlay-item");
            list.Add(cancel);
            ShowOverlay(list);
        }

        static void CopyComponent(Component c, string title)
        {
            if (!ComponentUtility.CopyComponent(c)) { VRLog.Warn($"Could not copy {title}"); return; }
            s_CopiedType = c.GetType();
            s_CopiedName = title;
            VRLog.Info($"Copied {title}");
        }

        void PasteValues(Component c, string title)
        {
            bool ok = false;
            VRUndoGroup.Once($"VR Paste {title} Values", () =>
            {
                Undo.RecordObject(c, $"VR Paste {title} Values");
                ok = ComponentUtility.PasteComponentValues(c);
                if (ok && PrefabUtility.IsPartOfPrefabInstance(c)) PrefabUtility.RecordPrefabInstancePropertyModifications(c);
            });
            if (!ok) ShowMessage("Nothing to paste here: copy a component of the same kind first (its ⋯ > Copy Component).");
        }

        void PasteAsNew(GameObject go)
        {
            int before = go.GetComponents<Component>().Length;
            VRUndoGroup.Once("VR Paste Component", () => ComponentUtility.PasteComponentAsNew(go));
            if (go.GetComponents<Component>().Length == before)
                ShowMessage("Nothing was pasted: copy a component first (its ⋯ > Copy Component). Some components can only be on an object once.");
        }

        void Reorder(Component c, string title, bool up)
        {
            VRUndoGroup.Once($"VR Move {title}", () =>
            {
                if (up) ComponentUtility.MoveComponentUp(c);
                else ComponentUtility.MoveComponentDown(c);
            });
        }

        void RemoveComponent(Component c, string title)
        {
            var needs = RequiredBy(c);
            if (needs != null)
            {
                ShowMessage($"{title} can't be removed: {ObjectNames.GetInspectorTitle(needs)} needs it. Remove that one first.");
                return;
            }
            VRUndoGroup.Once($"VR Remove {title}", () => Undo.DestroyObjectImmediate(c));
            if (c != null) ShowMessage($"Unity didn't remove {title} (see the Console for why).");
            else VRLog.Info($"Removed {title} (undo brings it back)");
        }

        /// <summary>Another component on the object that needs <paramref name="c"/> ([RequireComponent]), if it's the only one of its kind.</summary>
        static Component RequiredBy(Component c)
        {
            var go = c.gameObject;
            var type = c.GetType();
            foreach (var other in go.GetComponents<Component>())
            {
                if (other == null || other == c) continue;
                foreach (RequireComponent rc in other.GetType().GetCustomAttributes(typeof(RequireComponent), true))
                    foreach (var t in new[] { rc.m_Type0, rc.m_Type1, rc.m_Type2 })
                        if (t != null && t.IsAssignableFrom(type) && go.GetComponents(t).Length <= 1) return other;
            }
            return null;
        }

        // --- Add Component

        /// <summary>One addable component: Unity's own Component menu item, or a script that isn't in it.</summary>
        sealed class AddEntry
        {
            public string Name, Group, MenuPath, Search;
            public Type Script;
            public Texture Icon;
        }

        static List<AddEntry> s_AddEntries;

        static VRInspectorPanel()
        {
            // New or removed scripts change the list.
            AssemblyReloadEvents.afterAssemblyReload += () => s_AddEntries = null;
        }

        static List<AddEntry> AddEntries()
        {
            if (s_AddEntries != null) return s_AddEntries;
            var entries = new List<AddEntry>();
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // Unity's Component menu (the same names and groups as the desktop's Add Component).
            string[] menu = Array.Empty<string>();
            try { menu = Unsupported.GetSubmenus("Component"); }
            catch (Exception e) { VRLog.Warn($"Could not read the Component menu: {e.Message}"); }
            foreach (var path in menu)
            {
                var parts = path.Split('/');
                if (parts.Length < 3) continue; // "Component/Add..." and the like
                string name = parts[parts.Length - 1];
                if (name.EndsWith("...")) continue;
                entries.Add(new AddEntry { Name = name, Group = string.Join(" / ", parts, 1, parts.Length - 2), MenuPath = path });
                names.Add(name);
            }

            // Scripts the menu doesn't list.
            foreach (var script in MonoImporter.GetAllRuntimeMonoScripts())
            {
                var type = script != null ? script.GetClass() : null;
                if (type == null || type.IsAbstract || type.IsGenericType || !typeof(MonoBehaviour).IsAssignableFrom(type)) continue;
                var attribute = (AddComponentMenu)Attribute.GetCustomAttribute(type, typeof(AddComponentMenu));
                if (attribute != null && string.IsNullOrEmpty(attribute.componentMenu)) continue; // hidden on purpose
                string menuPath = attribute?.componentMenu;
                string menuName = menuPath?.Split('/').Last().Trim();
                if (!string.IsNullOrEmpty(menuName) && names.Contains(menuName)) continue; // listed under its own menu path
                string name = !string.IsNullOrEmpty(menuName) ? menuName : ObjectNames.NicifyVariableName(type.Name);
                if (names.Contains(name) || names.Contains(type.Name)) continue;
                string scriptPath = AssetDatabase.GetAssetPath(script);
                var folders = (menuPath ?? "").Split('/').Select(p => p.Trim()).Where(p => p.Length > 0).ToArray();
                string group;
                if (folders.Length > 1) group = string.Join(" / ", folders.Take(folders.Length - 1));
                else
                {
                    group = scriptPath.StartsWith("Packages/") ? "Scripts (packages)" : "Scripts";
                    if (!string.IsNullOrEmpty(type.Namespace)) group += " / " + type.Namespace;
                }
                entries.Add(new AddEntry { Name = name, Group = group, Script = type });
                names.Add(name);
            }

            foreach (var e in entries) e.Search = (e.Name + " " + e.Group).ToLowerInvariant();
            // Scripts of the project first (what you're most likely to add), then the rest by name.
            s_AddEntries = entries.OrderBy(e => e.Script != null && !e.Group.StartsWith("Scripts (packages)") ? 0 : 1)
                .ThenBy(e => e.Group, StringComparer.OrdinalIgnoreCase).ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase).ToList();
            return s_AddEntries;
        }

        void OpenAddComponent()
        {
            var go = m_Target;
            if (go == null) return;
            var all = AddEntries();
            var shown = new List<AddEntry>();
            string query = "";

            var box = new VisualElement();
            box.AddToClassList("vre-objectpicker");
            box.Add(new Label($"Add Component to {go.name}"));
            var bar = new VisualElement();
            bar.AddToClassList("vre-toolbar");
            var search = new Button();
            search.AddToClassList("vre-search");
            bar.Add(search);
            bar.Add(MakeButton(s_CopiedType != null ? $"Paste {s_CopiedName}" : "Paste", () =>
            {
                CloseOverlay();
                CancelText();
                PasteAsNew(go);
                m_Dirty = true;
            }));
            box.Add(bar);
            var status = new Label();
            status.AddToClassList("vre-dim");
            box.Add(status);

            var list = new ListView
            {
                fixedItemHeight = 60,
                selectionType = SelectionType.None,
                itemsSource = shown,
                makeItem = () =>
                {
                    var row = new VisualElement();
                    row.AddToClassList("vre-row");
                    var name = new Label { pickingMode = PickingMode.Ignore };
                    name.AddToClassList("vre-row-label");
                    var where = new Label { pickingMode = PickingMode.Ignore };
                    where.AddToClassList("vre-row-path");
                    row.Add(name);
                    row.Add(where);
                    row.RegisterCallback<ClickEvent>(_ =>
                    {
                        if (!(row.userData is int i) || i >= shown.Count) return;
                        var entry = shown[i];
                        CloseOverlay();
                        CancelText();
                        AddComponent(go, entry);
                    });
                    return row;
                },
                bindItem = (row, i) =>
                {
                    row.userData = i;
                    row.Q<Label>(className: "vre-row-label").text = shown[i].Name;
                    row.Q<Label>(className: "vre-row-path").text = shown[i].Group;
                },
            };
            list.AddToClassList("vre-objectpicker-list");
            box.Add(list);
            var buttons = new VisualElement();
            buttons.AddToClassList("vre-field-buttons");
            buttons.Add(MakeButton("Cancel", () => { CloseOverlay(); CancelText(); }));
            box.Add(buttons);

            void Apply(string q)
            {
                query = (q ?? "").Trim();
                var words = query.ToLowerInvariant().Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                shown.Clear();
                IEnumerable<AddEntry> matches = all.Where(e => words.All(w => e.Search.Contains(w)));
                // Searching: names that start with what you typed first.
                if (words.Length > 0) matches = matches.OrderBy(e => e.Name.StartsWith(words[0], StringComparison.OrdinalIgnoreCase) ? 0 : 1);
                shown.AddRange(matches);
                search.text = query.Length > 0 ? $"Search: {query}" : "Search…";
                search.EnableInClassList("vre-dim", query.Length == 0);
                status.text = shown.Count == 1 ? "1 component" : $"{shown.Count} components";
                list.RefreshItems();
                list.ScrollToItem(0);
            }
            search.clicked += () => RequestText("Search components", query, Apply, Apply);
            Apply("");
            ShowOverlay(box);
        }

        void AddComponent(GameObject go, AddEntry entry)
        {
            if (go == null) return;
            var before = go.GetComponents<Component>();
            VRUndoGroup.Once($"VR Add {entry.Name}", () =>
            {
                if (entry.Script != null) Undo.AddComponent(go, entry.Script);
                else
                {
                    // The menu item adds to the selection: make that just this object first.
                    if (Selection.activeGameObject != go || Selection.objects.Length != 1) Selection.activeGameObject = go;
                    EditorApplication.ExecuteMenuItem(entry.MenuPath);
                }
            });
            var added = go.GetComponents<Component>().Except(before).FirstOrDefault();
            if (added == null)
            {
                ShowMessage($"{entry.Name} wasn't added. It may already be on {go.name} and allowed only once, or not fit with what's there (see the Console).");
                return;
            }
            VRLog.Info($"Added {entry.Name} to {go.name}");
            s_Folded[added.GetType()] = false;
            m_Dirty = true;
        }
    }
}
