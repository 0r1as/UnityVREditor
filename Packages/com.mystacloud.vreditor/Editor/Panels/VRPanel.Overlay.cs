using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;
using Object = UnityEngine.Object;

namespace MystaCloud.VREditor
{
    // Overlays shared by panels: a box over the panel (lists, pickers, messages), and the object picker.
    partial class VRPanel
    {
        VisualElement m_Overlay;

        /// <summary>
        /// A searchable list of everything that fits <paramref name="type"/> (None first), shown over the panel;
        /// for objects and components also "Point in scene". <paramref name="filter"/> narrows the list.
        /// </summary>
        protected void OpenPicker(string label, Type type, Func<Object> get, Action<Object> assign, Func<VRPickCandidate, bool> filter = null, bool allowNone = true)
        {
            var all = VRObjectPicker.Gather(type);
            if (filter != null) all = all.Where(filter).ToList();
            var shown = new List<VRPickCandidate>();
            string query = "";
            Object current = get();

            var box = new VisualElement();
            box.AddToClassList("vre-objectpicker");
            string typeLabel = VRObjectPicker.TypeLabel(type);
            box.Add(new Label(string.Equals(label, typeLabel, StringComparison.OrdinalIgnoreCase) ? label : $"{label}  ({typeLabel})"));

            var bar = new VisualElement();
            bar.AddToClassList("vre-toolbar");
            var search = new Button();
            search.AddToClassList("vre-search");
            bar.Add(search);
            if (VRObjectPicker.AllowsSceneObjects(type) && filter == null)
            {
                var point = MakeButton("Point in scene", () =>
                {
                    CloseOverlay();
                    CancelText();
                    RequestScenePick(new VRScenePickRequest
                    {
                        Title = label,
                        Resolve = go => VRObjectPicker.FromSceneObject(go, type),
                        Commit = assign,
                    });
                });
                bar.Add(point);
            }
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
                    var icon = new Image { pickingMode = PickingMode.Ignore };
                    icon.AddToClassList("vre-row-icon");
                    var name = new Label { pickingMode = PickingMode.Ignore };
                    name.AddToClassList("vre-row-label");
                    var where = new Label { pickingMode = PickingMode.Ignore };
                    where.AddToClassList("vre-row-path");
                    row.Add(icon);
                    row.Add(name);
                    row.Add(where);
                    row.RegisterCallback<ClickEvent>(_ =>
                    {
                        if (!(row.userData is int i) || i >= shown.Count) return;
                        var c = shown[i];
                        Object value = c == null ? null : c.Load(type);
                        if (c != null && value == null) { VRLog.Warn($"{c.Name} can't go in {label}"); return; }
                        CloseOverlay();
                        CancelText();
                        assign(value);
                    });
                    return row;
                },
                bindItem = (row, i) =>
                {
                    var c = shown[i];
                    row.userData = i;
                    var icon = row.Q<Image>();
                    icon.image = c?.Icon;
                    row.Q<Label>(className: "vre-row-label").text = c == null ? "None" : c.Name;
                    row.Q<Label>(className: "vre-row-label").EnableInClassList("vre-dim", c == null);
                    var where = row.Q<Label>(className: "vre-row-path");
                    where.text = c?.Where ?? "";
                    bool on = c == null ? current == null : current != null && (c.Object == current || (c.Path != null && AssetDatabase.GetAssetPath(current) == c.Path && c.Object == null && AssetDatabase.IsMainAsset(current)));
                    row.EnableInClassList("vre-on", on);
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
                shown.Clear();
                if (allowNone) shown.Add(null); // None
                shown.AddRange(VRObjectPicker.Filter(all, query, type));
                search.text = query.Length > 0 ? $"Search: {query}" : "Search…";
                search.EnableInClassList("vre-dim", query.Length == 0);
                int n = shown.Count - (allowNone ? 1 : 0);
                bool componentPrefabs = typeof(Component).IsAssignableFrom(type) && query.Length == 0;
                status.text = (n == 1 ? "1 match" : $"{n} matches") + (componentPrefabs ? "  (search to include prefabs)" : "");
                list.RefreshItems();
                list.ScrollToItem(0);
            }
            search.clicked += () => RequestText("Search " + VRObjectPicker.TypeLabel(type), query, Apply, Apply);
            Apply("");
            ShowOverlay(box);
        }

        /// <summary>Shows <paramref name="content"/> in a box over the panel; a click outside the box closes it.</summary>
        protected void ShowOverlay(VisualElement content)
        {
            CloseOverlay();
            m_Overlay = new VisualElement();
            m_Overlay.AddToClassList("vre-dialog");
            var box = new VisualElement();
            box.AddToClassList("vre-dialog-box");
            box.Add(content);
            m_Overlay.Add(box);
            // Click outside the box closes it.
            m_Overlay.RegisterCallback<ClickEvent>(e => { if (e.target == m_Overlay) { CloseOverlay(); CancelText(); } });
            Root.Add(m_Overlay);
        }

        protected void CloseOverlay()
        {
            m_Overlay?.RemoveFromHierarchy();
            m_Overlay = null;
            OnOverlayClosed();
        }

        protected bool OverlayOpen => m_Overlay != null;

        /// <summary>After the overlay closes (the Inspector refreshes its values).</summary>
        protected virtual void OnOverlayClosed() { }
    }
}
