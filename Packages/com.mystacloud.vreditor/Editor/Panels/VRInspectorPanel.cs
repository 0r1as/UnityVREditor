using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;
using Object = UnityEngine.Object;

namespace MystaCloud.VREditor
{
    /// <summary>
    /// The selected object's components, with VR-sized controls built from its serialized data,
    /// so it works for any component. Every change goes through undo; a drag is one undo step.
    /// </summary>
    sealed partial class VRInspectorPanel : VRPanel
    {
        const double k_RefreshSeconds = 0.2;
        const int k_MaxProperties = 200, k_MaxArrayElements = 50, k_MaxDepth = 6;

        static readonly Dictionary<Type, bool> s_Folded = new Dictionary<Type, bool>(); // per component type, this session

        readonly ScrollView m_Scroll;
        readonly List<IVRField> m_Fields = new List<IVRField>();
        readonly List<SerializedObject> m_Objects = new List<SerializedObject>();
        GameObject m_Target;
        Component[] m_Components = Array.Empty<Component>();
        double m_NextRefresh;
        bool m_Dirty = true;
        int m_PropertyCount;
        VisualElement m_Overlay;

        public VRInspectorPanel() : base(VRPanelManager.Inspector, new Vector2(0.6f, 0.9f))
        {
            if (Root == null) return;
            Root.Add(BuildTitleBar("Inspector"));
            m_Scroll = new ScrollView();
            m_Scroll.style.flexGrow = 1;
            Root.Add(m_Scroll);
            Selection.selectionChanged += MarkDirty;
        }

        public override void Dispose()
        {
            Selection.selectionChanged -= MarkDirty;
            VRUndoGroup.End();
            DisposeObjects();
            base.Dispose();
        }

        void MarkDirty() => m_Dirty = true;

        void DisposeObjects()
        {
            foreach (var so in m_Objects) so.Dispose();
            m_Objects.Clear();
        }

        public override void Tick()
        {
            if (VRUndoGroup.Active) { RefreshValues(); return; } // never rebuild under a drag

            double now = EditorApplication.timeSinceStartup;
            if (!m_Dirty && now < m_NextRefresh) return;
            m_NextRefresh = now + k_RefreshSeconds;

            if (m_Dirty || ComponentsChanged()) Rebuild();
            else RefreshValues();
        }

        bool ComponentsChanged()
        {
            if (m_Target == null) return Selection.activeGameObject != null || m_Components.Length > 0;
            var now = m_Target.GetComponents<Component>();
            return !now.SequenceEqual(m_Components) || MaterialsChanged();
        }

        void RefreshValues()
        {
            foreach (var so in m_Objects)
            {
                if (so.targetObject == null) { m_Dirty = true; return; }
                so.UpdateIfRequiredOrScript();
            }
            foreach (var f in m_Fields) f.Refresh();
        }

        // --- Building

        void Rebuild()
        {
            m_Dirty = false;
            var scroll = m_Scroll.scrollOffset;
            CloseOverlay();
            m_Scroll.Clear();
            m_Fields.Clear();
            DisposeObjects();

            var go = Selection.activeGameObject;
            var previous = m_Target;
            m_Target = go != null && go.scene.IsValid() ? go : null;
            if (m_Target != previous) CancelText(); // the field being typed into belongs to the old object
            m_Components = m_Target != null ? m_Target.GetComponents<Component>() : Array.Empty<Component>();
            if (m_Target == null)
            {
                var hint = new Label("Select an object in the scene or the Hierarchy.");
                hint.AddToClassList("vre-hint");
                m_Scroll.Add(hint);
                return;
            }

            BuildHeader(m_Target);
            foreach (var c in m_Components)
            {
                if (c == null) { m_Scroll.Add(SectionTitleOnly("Missing script")); continue; }
                if (c is Transform t) BuildTransform(t);
                else BuildComponent(c);
            }
            BuildMaterials();
            m_Scroll.schedule.Execute(() => m_Scroll.scrollOffset = scroll);
        }

        void BuildHeader(GameObject go)
        {
            var header = new VisualElement();
            header.AddToClassList("vre-inspector-header");
            var top = new VisualElement();
            top.AddToClassList("vre-field");
            var active = Track(new VRCheck(() => go.activeSelf, v =>
            {
                Undo.RecordObject(go, "VR Set Active");
                go.SetActive(v);
            }, "VR Set Active"));
            top.Add(active);
            var name = Track(new VRTextField(() => go ? go.name : "", () =>
                RequestText("Name", go.name, v =>
                {
                    if (!go || v == go.name) return;
                    VRUndoGroup.Once("VR Rename", () =>
                    {
                        Undo.RecordObject(go, "VR Rename");
                        go.name = v;
                    });
                })));
            name.AddToClassList("vre-inspector-name");
            top.Add(name);
            header.Add(top);

            int others = Selection.gameObjects.Length - 1;
            var info = Track(new VRValueLabel(() =>
                $"Tag {go.tag}    Layer {LayerMask.LayerToName(go.layer)}" + (others > 0 ? $"    (+{others} more selected; showing this one)" : "")));
            info.AddToClassList("vre-dim");
            header.Add(info);

            var actions = new VisualElement();
            actions.AddToClassList("vre-inspector-actions");
            string what = others > 0 ? $"{others + 1} objects" : "";
            actions.Add(MakeButton(others > 0 ? $"Duplicate {what}" : "Duplicate", DuplicateSelection));
            var delete = MakeButton(others > 0 ? $"Delete {what}" : "Delete", DeleteSelection);
            delete.AddToClassList("vre-danger");
            actions.Add(delete);
            header.Add(actions);
            m_Scroll.Add(header);
        }

        // The selected scene objects, without children of other selected ones (what Unity's own
        // Duplicate/Delete act on).
        static GameObject[] SelectedSceneObjects() =>
            Selection.GetTransforms(SelectionMode.TopLevel | SelectionMode.Editable)
                .Where(t => t.gameObject.scene.IsValid()).Select(t => t.gameObject).ToArray();

        /// <summary>Like Ctrl+D on the desktop: copies keep their prefab links and get names like "Crate (1)", and become the selection.</summary>
        void DuplicateSelection()
        {
            var objects = SelectedSceneObjects();
            if (objects.Length == 0) return;
            Selection.objects = objects;
            Undo.IncrementCurrentGroup();
            Unsupported.DuplicateGameObjectsUsingPasteboard();
            Undo.IncrementCurrentGroup();
            VRLog.Info($"Duplicated {(objects.Length == 1 ? objects[0].name : objects.Length + " objects")}; grab the copy to move it");
            m_Dirty = true;
        }

        void DeleteSelection()
        {
            var objects = SelectedSceneObjects();
            // Parts of a prefab instance can't be removed in the scene (Unity's own Delete would stop
            // with a desktop dialog, out of sight in VR).
            var locked = objects.Where(go => PrefabUtility.IsPartOfPrefabInstance(go) && !PrefabUtility.IsOutermostPrefabInstanceRoot(go)
                                             && !PrefabUtility.IsAddedGameObjectOverride(go)).ToArray();
            if (locked.Length > 0)
            {
                ShowMessage(locked.Length == 1
                    ? $"{locked[0].name} is part of the prefab {PrefabUtility.GetOutermostPrefabInstanceRoot(locked[0]).name}, so it can't be deleted here. Delete the whole prefab, turn this part off (the box by its name), or remove it in the prefab itself."
                    : $"{locked.Length} of the selected objects are parts of prefabs, so they can't be deleted here. Nothing was deleted.");
                return;
            }
            if (objects.Length == 0) return;
            string name = objects.Length == 1 ? objects[0].name : objects.Length + " objects";
            VRUndoGroup.Once($"VR Delete {name}", () =>
            {
                foreach (var go in objects)
                    if (go != null) Undo.DestroyObjectImmediate(go);
            });
            VRLog.Info($"Deleted {name} (undo brings it back)");
            m_Dirty = true;
        }

        void ShowMessage(string text)
        {
            var box = new VisualElement();
            var label = new Label(text);
            label.style.whiteSpace = WhiteSpace.Normal;
            box.Add(label);
            var buttons = new VisualElement();
            buttons.AddToClassList("vre-field-buttons");
            buttons.Add(MakeButton("OK", CloseOverlay));
            box.Add(buttons);
            ShowOverlay(box);
        }

        void BuildTransform(Transform t)
        {
            var body = Section("Transform", typeof(Transform), null);
            if (body == null) return;

            void Record(string what)
            {
                Undo.RecordObject(t, what);
            }
            void AfterChange()
            {
                if (PrefabUtility.IsPartOfPrefabInstance(t)) PrefabUtility.RecordPrefabInstancePropertyModifications(t);
            }

            body.Add(Row("Position", Numbers(new[] { "X", "Y", "Z" }, i => t.localPosition[i], (i, v) =>
            {
                Record("VR Position");
                var p = t.localPosition; p[i] = (float)v; t.localPosition = p;
                AfterChange();
            }, false, "VR Position")));
            body.Add(Row("Rotation", Numbers(new[] { "X", "Y", "Z" }, i => TransformUtils.GetInspectorRotation(t)[i], (i, v) =>
            {
                Record("VR Rotation");
                var r = TransformUtils.GetInspectorRotation(t); r[i] = (float)v; TransformUtils.SetInspectorRotation(t, r);
                AfterChange();
            }, false, "VR Rotation", 1.0)));
            body.Add(Row("Scale", Numbers(new[] { "X", "Y", "Z" }, i => t.localScale[i], (i, v) =>
            {
                Record("VR Scale");
                var s = t.localScale; s[i] = (float)v; t.localScale = s;
                AfterChange();
            }, false, "VR Scale")));

            var reset = MakeButton("Reset", () => VRUndoGroup.Once("VR Reset Transform", () =>
            {
                Record("VR Reset Transform");
                t.localPosition = Vector3.zero;
                t.localRotation = Quaternion.identity;
                t.localScale = Vector3.one;
                AfterChange();
            }));
            var buttons = new VisualElement();
            buttons.AddToClassList("vre-field-buttons");
            buttons.Add(reset);
            body.Add(buttons);
        }

        void BuildComponent(Component c)
        {
            var body = Section(ObjectNames.GetInspectorTitle(c), c.GetType(), c);
            if (body == null) return;

            var so = new SerializedObject(c);
            m_Objects.Add(so);
            m_PropertyCount = 0;
            BuildChildren(body, so, null, 0);
        }

        /// <summary>Section title bar (fold arrow, enable box, name). Returns the body, or null while folded.</summary>
        VisualElement Section(string title, Type type, Component c)
        {
            bool folded = s_Folded.TryGetValue(type, out var f) && f;
            var section = new VisualElement();
            section.AddToClassList("vre-section");
            var bar = new VisualElement();
            bar.AddToClassList("vre-section-header");
            var arrow = new Label(folded ? "▶" : "▼") { pickingMode = PickingMode.Ignore };
            arrow.AddToClassList("vre-arrow");
            bar.Add(arrow);

            VRCheck enable = null;
            if (c != null && EditorUtility.GetObjectEnabled(c) >= 0)
            {
                enable = Track(new VRCheck(() => EditorUtility.GetObjectEnabled(c) == 1, v =>
                {
                    Undo.RecordObject(c, "VR Enable " + title);
                    EditorUtility.SetObjectEnabled(c, v);
                }, "VR Enable " + title));
                bar.Add(enable);
            }
            var label = new Label(title) { pickingMode = PickingMode.Ignore };
            label.AddToClassList("vre-section-title");
            bar.Add(label);
            bar.RegisterCallback<ClickEvent>(e =>
            {
                if (enable != null && e.target is VisualElement t && (t == enable || enable.Contains(t))) return;
                s_Folded[type] = !folded;
                m_Dirty = true;
            });
            section.Add(bar);
            m_Scroll.Add(section);
            if (folded) return null;

            var body = new VisualElement();
            body.AddToClassList("vre-section-body");
            section.Add(body);
            return body;
        }

        VisualElement SectionTitleOnly(string title)
        {
            var bar = new VisualElement();
            bar.AddToClassList("vre-section-header");
            bar.Add(new Label(title));
            return bar;
        }

        // --- Serialized properties

        void BuildChildren(VisualElement into, SerializedObject so, SerializedProperty parent, int depth)
        {
            SerializedProperty it = parent == null ? so.GetIterator() : parent.Copy();
            SerializedProperty end = parent?.GetEndProperty();
            bool enter = true;
            while (it.NextVisible(enter))
            {
                enter = false;
                if (end != null && SerializedProperty.EqualContents(it, end)) break;
                if (++m_PropertyCount > k_MaxProperties)
                {
                    into.Add(Dim("… more fields (not shown)"));
                    return;
                }
                BuildProperty(into, so, it.Copy(), depth);
            }
        }

        void BuildProperty(VisualElement into, SerializedObject so, SerializedProperty prop, int depth)
        {
            string path = prop.propertyPath;
            string label = prop.displayName;
            string undo = "VR Change " + label;
            SerializedProperty P() => so.FindProperty(path);
            void Apply() => so.ApplyModifiedProperties();

            if (path == "m_Script" || !prop.editable)
            {
                into.Add(Row(label, Track(new VRValueLabel(() => ReadOnlyText(P())))));
                return;
            }

            switch (prop.propertyType)
            {
                case SerializedPropertyType.String:
                    into.Add(Row(label, Track(new VRTextField(() => P()?.stringValue, () =>
                        RequestText(label, P()?.stringValue, v => SetString(so.targetObject, path, v, undo))))));
                    return;
                case SerializedPropertyType.Integer:
                    into.Add(Row(label, Track(new VRDragNumber(null, () => P().longValue, v => { P().longValue = (long)v; Apply(); }, true, undo))));
                    return;
                case SerializedPropertyType.Float:
                    into.Add(Row(label, Track(new VRDragNumber(null, () => P().doubleValue, v => { P().doubleValue = v; Apply(); }, false, undo))));
                    return;
                case SerializedPropertyType.Boolean:
                    into.Add(Row(label, Track(new VRCheck(() => P().boolValue, v => { P().boolValue = v; Apply(); }, undo))));
                    return;
                case SerializedPropertyType.Enum:
                    into.Add(Row(label, EnumButton(P, Apply, undo)));
                    return;
                case SerializedPropertyType.Color:
                    into.Add(Row(label, ColorButton(label, () => P().colorValue, c => { P().colorValue = c; Apply(); }, undo)));
                    return;
                case SerializedPropertyType.ObjectReference:
                    into.Add(Row(label, ObjectButton(label, P, Apply, undo)));
                    return;
                case SerializedPropertyType.Vector2:
                    into.Add(Row(label, Numbers(new[] { "X", "Y" }, i => P().vector2Value[i], (i, v) => { var x = P().vector2Value; x[i] = (float)v; P().vector2Value = x; Apply(); }, false, undo)));
                    return;
                case SerializedPropertyType.Vector3:
                    into.Add(Row(label, Numbers(new[] { "X", "Y", "Z" }, i => P().vector3Value[i], (i, v) => { var x = P().vector3Value; x[i] = (float)v; P().vector3Value = x; Apply(); }, false, undo)));
                    return;
                case SerializedPropertyType.Vector4:
                    into.Add(Row(label, Numbers(new[] { "X", "Y", "Z", "W" }, i => P().vector4Value[i], (i, v) => { var x = P().vector4Value; x[i] = (float)v; P().vector4Value = x; Apply(); }, false, undo)));
                    return;
                case SerializedPropertyType.Vector2Int:
                    into.Add(Row(label, Numbers(new[] { "X", "Y" }, i => P().vector2IntValue[i], (i, v) => { var x = P().vector2IntValue; x[i] = (int)v; P().vector2IntValue = x; Apply(); }, true, undo)));
                    return;
                case SerializedPropertyType.Vector3Int:
                    into.Add(Row(label, Numbers(new[] { "X", "Y", "Z" }, i => P().vector3IntValue[i], (i, v) => { var x = P().vector3IntValue; x[i] = (int)v; P().vector3IntValue = x; Apply(); }, true, undo)));
                    return;
                case SerializedPropertyType.Rect:
                    into.Add(Row(label, Numbers(new[] { "X", "Y", "W", "H" }, i => RectGet(P().rectValue, i), (i, v) => { P().rectValue = RectSet(P().rectValue, i, (float)v); Apply(); }, false, undo)));
                    return;
                case SerializedPropertyType.Bounds:
                    into.Add(Row(label + " centre", Numbers(new[] { "X", "Y", "Z" }, i => P().boundsValue.center[i], (i, v) => { var b = P().boundsValue; var c = b.center; c[i] = (float)v; b.center = c; P().boundsValue = b; Apply(); }, false, undo)));
                    into.Add(Row(label + " extent", Numbers(new[] { "X", "Y", "Z" }, i => P().boundsValue.extents[i], (i, v) => { var b = P().boundsValue; var e = b.extents; e[i] = (float)v; b.extents = e; P().boundsValue = b; Apply(); }, false, undo)));
                    return;
                case SerializedPropertyType.ArraySize:
                    return;
                case SerializedPropertyType.Generic when prop.isArray:
                    BuildArray(into, so, prop, depth);
                    return;
                case SerializedPropertyType.Generic when prop.hasVisibleChildren && depth < k_MaxDepth:
                    Foldout(into, label, prop.isExpanded, () => { var p = P(); p.isExpanded = !p.isExpanded; },
                        body => BuildChildren(body, so, P(), depth + 1));
                    return;
                default:
                    into.Add(Row(label, Track(new VRValueLabel(() => ReadOnlyText(P())))));
                    return;
            }
        }

        void BuildArray(VisualElement into, SerializedObject so, SerializedProperty prop, int depth)
        {
            string path = prop.propertyPath;
            SerializedProperty P() => so.FindProperty(path);
            string title = $"{prop.displayName} ({prop.arraySize})";
            Foldout(into, title, prop.isExpanded, () => { var p = P(); p.isExpanded = !p.isExpanded; }, body =>
            {
                var p = P();
                int n = Mathf.Min(p.arraySize, k_MaxArrayElements);
                for (int i = 0; i < n && depth < k_MaxDepth; i++)
                    BuildProperty(body, so, p.GetArrayElementAtIndex(i), depth + 1);
                if (p.arraySize > n) body.Add(Dim($"… {p.arraySize - n} more"));
            });
        }

        void Foldout(VisualElement into, string title, bool expanded, Action toggle, Action<VisualElement> buildBody)
        {
            var bar = new VisualElement();
            bar.AddToClassList("vre-foldout");
            var arrow = new Label(expanded ? "▼" : "▶") { pickingMode = PickingMode.Ignore };
            arrow.AddToClassList("vre-arrow");
            bar.Add(arrow);
            bar.Add(new Label(title) { pickingMode = PickingMode.Ignore });
            bar.RegisterCallback<ClickEvent>(_ =>
            {
                toggle();
                m_Dirty = true;
            });
            into.Add(bar);
            if (!expanded) return;
            var body = new VisualElement();
            body.AddToClassList("vre-indent");
            into.Add(body);
            buildBody(body);
        }

        static float RectGet(Rect r, int i) => i switch { 0 => r.x, 1 => r.y, 2 => r.width, _ => r.height };

        static Rect RectSet(Rect r, int i, float v)
        {
            switch (i)
            {
                case 0: r.x = v; break;
                case 1: r.y = v; break;
                case 2: r.width = v; break;
                default: r.height = v; break;
            }
            return r;
        }

        // Through a fresh SerializedObject: the panel may have rebuilt while the keyboard was open.
        static void SetString(Object target, string path, string value, string undo)
        {
            if (!target) return;
            VRUndoGroup.Once(undo, () =>
            {
                using (var so = new SerializedObject(target))
                {
                    var p = so.FindProperty(path);
                    if (p == null || p.propertyType != SerializedPropertyType.String || p.stringValue == value) return;
                    p.stringValue = value;
                    so.ApplyModifiedProperties();
                }
            });
        }

        static string ReadOnlyText(SerializedProperty p)
        {
            if (p == null) return "";
            switch (p.propertyType)
            {
                case SerializedPropertyType.String:
                    var s = p.stringValue ?? "";
                    return s.Length > 60 ? s.Substring(0, 57) + "…" : s;
                case SerializedPropertyType.ObjectReference:
                    var o = p.objectReferenceValue;
                    return o == null ? "None" : $"{o.name} ({o.GetType().Name})";
                case SerializedPropertyType.LayerMask:
                    int m = p.intValue;
                    if (m == 0) return "Nothing";
                    if (m == ~0) return "Everything";
                    return string.Join(", ", Enumerable.Range(0, 32).Where(b => (m & (1 << b)) != 0)
                        .Select(b => LayerMask.LayerToName(b)).Where(n => !string.IsNullOrEmpty(n)));
                case SerializedPropertyType.Quaternion:
                    var e = p.quaternionValue.eulerAngles;
                    return $"{e.x:0.#}, {e.y:0.#}, {e.z:0.#}";
                case SerializedPropertyType.Character:
                    return ((char)p.intValue).ToString();
                case SerializedPropertyType.Integer:
                    return p.longValue.ToString();
                case SerializedPropertyType.Float:
                    return p.doubleValue.ToString("0.###");
                case SerializedPropertyType.Boolean:
                    return p.boolValue ? "On" : "Off";
                case SerializedPropertyType.Enum:
                    return p.enumValueIndex >= 0 && p.enumValueIndex < p.enumDisplayNames.Length ? p.enumDisplayNames[p.enumValueIndex] : p.intValue.ToString();
                case SerializedPropertyType.ManagedReference:
                    return string.IsNullOrEmpty(p.managedReferenceFullTypename) ? "None" : p.managedReferenceFullTypename.Split(' ').Last();
                default:
                    return p.propertyType.ToString();
            }
        }

        // --- Controls

        T Track<T>(T field) where T : IVRField
        {
            m_Fields.Add(field);
            return field;
        }

        static VisualElement Row(string label, VisualElement control)
        {
            var row = new VisualElement();
            row.AddToClassList("vre-field");
            var l = new Label(label) { pickingMode = PickingMode.Ignore };
            l.AddToClassList("vre-field-label");
            row.Add(l);
            control.AddToClassList("vre-field-control");
            row.Add(control);
            // Numbers in the row show "Position X" etc. on the keyboard when typed into.
            control.Query<VRDragNumber>().ForEach(n => { if (string.IsNullOrEmpty(n.Title)) n.Title = label; });
            if (control is VRDragNumber single && string.IsNullOrEmpty(single.Title)) single.Title = label;
            return row;
        }

        static Label Dim(string text)
        {
            var l = new Label(text);
            l.AddToClassList("vre-dim");
            l.AddToClassList("vre-field");
            return l;
        }

        VisualElement Numbers(string[] axes, Func<int, double> get, Action<int, double> set, bool integer, string undo, double minStep = 0.01)
        {
            var row = new VisualElement();
            row.AddToClassList("vre-numbers");
            for (int i = 0; i < axes.Length; i++)
            {
                int axis = i;
                row.Add(Track(new VRDragNumber(axes[i], () => get(axis), v => set(axis, v), integer, undo, minStep)));
            }
            return row;
        }

        sealed class VREnumButton : Button, IVRField
        {
            readonly Func<string> m_Text;
            public VREnumButton(Func<string> text, Action click) : base(click)
            {
                m_Text = text;
                AddToClassList("vre-button");
                AddToClassList("vre-enum");
                Refresh();
            }
            public void Refresh() => text = m_Text() + "  ▾";
        }

        VisualElement EnumButton(Func<SerializedProperty> P, Action apply, string undo)
        {
            return Track(new VREnumButton(() =>
            {
                var p = P();
                var names = p.enumDisplayNames;
                return p.enumValueIndex >= 0 && p.enumValueIndex < names.Length ? names[p.enumValueIndex] : "Mixed…";
            }, () =>
            {
                var names = P().enumDisplayNames;
                var list = new ScrollView();
                list.AddToClassList("vre-overlay-list");
                for (int i = 0; i < names.Length; i++)
                {
                    int index = i;
                    var b = MakeButton(names[i], () =>
                    {
                        VRUndoGroup.Once(undo, () => { P().enumValueIndex = index; apply(); });
                        CloseOverlay();
                        RefreshValues();
                    });
                    b.AddToClassList("vre-overlay-item");
                    b.EnableInClassList("vre-on", i == P().enumValueIndex);
                    list.Add(b);
                }
                ShowOverlay(list);
            }));
        }

        sealed class VRSwatch : Button, IVRField
        {
            readonly Func<Color> m_Get;
            public VRSwatch(Func<Color> get, Action click) : base(click)
            {
                m_Get = get;
                AddToClassList("vre-swatch");
                Refresh();
            }
            public void Refresh()
            {
                var c = m_Get();
                style.backgroundColor = new Color(c.r, c.g, c.b, 1f);
            }
        }

        VisualElement ColorButton(string label, Func<Color> get, Action<Color> set, string undo)
        {
            return Track(new VRSwatch(get, () =>
            {
                var start = get();
                Color.RGBToHSV(start, out float h, out float s, out float v);
                float a = start.a;
                float intensity = Mathf.Max(1f, v); // HDR colours keep their brightness above 1
                v = Mathf.Clamp01(v / intensity);

                var box = new VisualElement();
                box.AddToClassList("vre-picker");
                box.Add(new Label(label));
                var preview = new VisualElement();
                preview.AddToClassList("vre-picker-preview");
                box.Add(preview);

                void Write()
                {
                    var c = Color.HSVToRGB(h, s, v * intensity, true);
                    c.a = a;
                    set(c);
                    preview.style.backgroundColor = new Color(c.r, c.g, c.b, 1f);
                }
                preview.style.backgroundColor = new Color(start.r, start.g, start.b, 1f);

                var sliders = new List<VRSlider>
                {
                    new VRSlider("Hue", () => h, x => { h = x; Write(); }, undo),
                    new VRSlider("Saturation", () => s, x => { s = x; Write(); }, undo),
                    new VRSlider("Brightness", () => v, x => { v = x; Write(); }, undo),
                    new VRSlider("Alpha", () => a, x => { a = x; Write(); }, undo),
                };
                foreach (var sl in sliders) box.Add(sl);
                var done = MakeButton("Done", CloseOverlay);
                var buttons = new VisualElement();
                buttons.AddToClassList("vre-field-buttons");
                buttons.Add(done);
                box.Add(buttons);
                ShowOverlay(box);
            }));
        }

        // --- Object fields

        VisualElement ObjectButton(string label, Func<SerializedProperty> P, Action apply, string undo)
        {
            Type type = VRObjectPicker.FieldType(P());
            var owner = m_Target;
            void Assign(Object value)
            {
                if (m_Target != owner) return; // another object got selected meanwhile
                VRUndoGroup.Once(undo, () => { P().objectReferenceValue = value; apply(); });
                RefreshValues();
            }
            return Track(new VRObjectField(() => P()?.objectReferenceValue, type, () => OpenPicker(label, type, () => P()?.objectReferenceValue, Assign)));
        }

        void OpenPicker(string label, Type type, Func<Object> get, Action<Object> assign)
        {
            var all = VRObjectPicker.Gather(type);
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
            if (VRObjectPicker.AllowsSceneObjects(type))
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
                shown.Add(null); // None
                shown.AddRange(VRObjectPicker.Filter(all, query, type));
                search.text = query.Length > 0 ? $"Search: {query}" : "Search…";
                search.EnableInClassList("vre-dim", query.Length == 0);
                int n = shown.Count - 1;
                bool componentPrefabs = typeof(Component).IsAssignableFrom(type) && query.Length == 0;
                status.text = (n == 1 ? "1 match" : $"{n} matches") + (componentPrefabs ? "  (search to include prefabs)" : "");
                list.RefreshItems();
                list.ScrollToItem(0);
            }
            search.clicked += () => RequestText("Search " + VRObjectPicker.TypeLabel(type), query, Apply, Apply);
            Apply("");
            ShowOverlay(box);
        }

        void ShowOverlay(VisualElement content)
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

        void CloseOverlay()
        {
            m_Overlay?.RemoveFromHierarchy();
            m_Overlay = null;
            RefreshValues();
        }
    }
}
