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
    /// Snapping while grabbing, the prefab brush and the terrain brush. Settings are kept per user
    /// (<see cref="VRToolSettings"/>); a brush is turned on here and off here or with the right grip.
    /// </summary>
    sealed class VRToolsPanel : VRPanel
    {
        public new const string Id = "tools";
        const double k_RefreshSeconds = 0.2;

        readonly List<IVRField> m_Fields = new List<IVRField>();
        readonly ScrollView m_Scroll;
        double m_NextRefresh;
        bool m_Dirty;
        string m_LayerKey;

        public VRToolsPanel() : base(Id, new Vector2(0.55f, 0.85f))
        {
            if (Root == null) return;
            Root.Add(BuildTitleBar("Tools"));
            m_Scroll = new ScrollView();
            m_Scroll.style.flexGrow = 1;
            Root.Add(m_Scroll);
            Build();
            VRToolSettings.Changed += MarkDirty;
        }

        public override void Dispose()
        {
            VRToolSettings.Changed -= MarkDirty;
            base.Dispose();
        }

        void MarkDirty() => m_Dirty = true;

        public override void Tick()
        {
            double now = EditorApplication.timeSinceStartup;
            if (!m_Dirty && now < m_NextRefresh) return;
            m_NextRefresh = now + k_RefreshSeconds;
            // Terrain layers come from the scene: rebuild when they change.
            if (LayerKey() != m_LayerKey && !OverlayOpen && !VRUndoGroup.Active) Build();
            m_Dirty = false;
            foreach (var f in m_Fields) f.Refresh();
        }

        void Build()
        {
            var scroll = m_Scroll.scrollOffset;
            m_Scroll.Clear();
            m_Fields.Clear();
            m_LayerKey = LayerKey();
            BuildSnapping();
            BuildPrefabBrush();
            BuildTerrain();
            m_Scroll.schedule.Execute(() => m_Scroll.scrollOffset = scroll);
        }

        // --- Snapping

        void BuildSnapping()
        {
            var body = Section("Snapping", "While you hold something with one hand.");
            body.Add(CheckRow("Surface snap", () => VRToolSettings.SurfaceSnap, v => VRToolSettings.SurfaceSnap = v));
            body.Add(Hint("It rests on whatever that hand points at."));
            body.Add(CheckRow("Align to surface", () => VRToolSettings.AlignToSurface, v => VRToolSettings.AlignToSurface = v));
            body.Add(CheckRow("Grid snap", () => VRToolSettings.GridSnap, v => VRToolSettings.GridSnap = v,
                Number("Grid", () => VRToolSettings.GridSize, v => VRToolSettings.GridSize = (float)v, 0.001)));
            body.Add(CheckRow("Rotation snap", () => VRToolSettings.RotationSnap, v => VRToolSettings.RotationSnap = v,
                Number("Degrees", () => VRToolSettings.RotationStep, v => VRToolSettings.RotationStep = (float)v, 1.0)));
        }

        // --- Prefab brush

        void BuildPrefabBrush()
        {
            var body = Section("Prefab brush", "Right trigger paints where you point, right grip stops.");
            var prefab = Track(new VRObjectField(() => VRToolSettings.BrushPrefab, typeof(GameObject), ChoosePrefab));
            body.Add(Row("Prefab", prefab));
            body.Add(Row("Brush", Choice(new[] { "Paint", "Erase" }, () => VRToolSettings.BrushErase ? 1 : 0, i => VRToolSettings.BrushErase = i == 1)));
            body.Add(Row("Radius (m)", Number(null, () => VRToolSettings.BrushRadius, v => VRToolSettings.BrushRadius = (float)v, 0.05)));
            body.Add(Row("Per dab", Number(null, () => VRToolSettings.BrushCount, v => VRToolSettings.BrushCount = (int)v, 1, true)));
            body.Add(Row("Spacing (m)", Number(null, () => VRToolSettings.BrushSpacing, v => VRToolSettings.BrushSpacing = (float)v, 0.05)));
            var scale = new VisualElement();
            scale.AddToClassList("vre-numbers");
            scale.Add(Number("Min", () => VRToolSettings.BrushScaleMin, v => VRToolSettings.BrushScaleMin = (float)v, 0.05));
            scale.Add(Number("Max", () => VRToolSettings.BrushScaleMax, v => VRToolSettings.BrushScaleMax = (float)v, 0.05));
            body.Add(Row("Size", scale));
            body.Add(CheckRow("Random turn", () => VRToolSettings.BrushRandomYaw, v => VRToolSettings.BrushRandomYaw = v));
            body.Add(CheckRow("Align to surface", () => VRToolSettings.BrushAlign, v => VRToolSettings.BrushAlign = v));
            body.Add(Hint("While the brush is on, the trigger on a prefab in the Project panel picks it for the brush."));
            body.Add(ModeButton(VRToolMode.PrefabBrush, "Start painting", "Stop painting"));
        }

        void ChoosePrefab()
        {
            // Prefabs and models in the project.
            OpenPicker("Brush prefab", typeof(GameObject), () => VRToolSettings.BrushPrefab, o =>
            {
                VRToolSettings.BrushPrefab = o as GameObject;
                m_Dirty = true;
            }, c => !string.IsNullOrEmpty(c.Path) && c.Object == null, allowNone: false);
        }

        // --- Terrain

        void BuildTerrain()
        {
            var body = Section("Terrain", "Right trigger sculpts where you point, right grip stops.");
#if VRE_TERRAIN
            body.Add(Row("Tool", Choice(new[] { "Raise", "Lower", "Smooth", "Flatten", "Paint" },
                () => (int)VRToolSettings.TerrainTool, i => VRToolSettings.TerrainTool = (VRTerrainTool)i)));
            body.Add(Row("Radius (m)", Number(null, () => VRToolSettings.TerrainRadius, v => VRToolSettings.TerrainRadius = (float)v, 0.1)));
            body.Add(Row("Strength", Number(null, () => VRToolSettings.TerrainStrength, v => VRToolSettings.TerrainStrength = (float)v, 0.01, min: 0.01, max: 1)));
            var layers = TerrainLayerNames();
            if (layers.Length > 0)
                body.Add(Row("Paint layer", Choice(layers, () => Mathf.Clamp(VRToolSettings.TerrainLayer, 0, layers.Length - 1), i => VRToolSettings.TerrainLayer = i, wrap: true)));
            else body.Add(Hint("The terrain has no layers to paint yet: add Terrain Layers to it on the desktop."));
            if (Terrain.activeTerrains.Length == 0) body.Add(Hint("There is no terrain in the open scenes."));
            body.Add(Hint("Flatten levels to the height where the stroke started."));
            body.Add(ModeButton(VRToolMode.Terrain, "Start sculpting", "Stop sculpting"));
#else
            body.Add(Hint("The Terrain module is turned off in this project (Package Manager > Built-in > Terrain)."));
#endif
        }

#if VRE_TERRAIN
        static string[] TerrainLayerNames()
        {
            var terrain = Selection.activeGameObject != null ? Selection.activeGameObject.GetComponent<Terrain>() : null;
            if (terrain == null) terrain = Terrain.activeTerrain;
            var layers = terrain != null && terrain.terrainData != null ? terrain.terrainData.terrainLayers : null;
            return layers == null ? Array.Empty<string>() : layers.Select((l, i) => l != null ? l.name : $"Layer {i + 1}").ToArray();
        }

        static string LayerKey() => string.Join("|", TerrainLayerNames()) + "#" + Terrain.activeTerrains.Length;
#else
        static string LayerKey() => "";
#endif

        // --- Controls

        VisualElement Section(string title, string subtitle)
        {
            var header = new VisualElement();
            header.AddToClassList("vre-section-header");
            var label = new Label(title) { pickingMode = PickingMode.Ignore };
            label.AddToClassList("vre-section-title");
            header.Add(label);
            m_Scroll.Add(header);
            var body = new VisualElement();
            body.AddToClassList("vre-section-body");
            if (!string.IsNullOrEmpty(subtitle)) body.Add(Hint(subtitle));
            m_Scroll.Add(body);
            return body;
        }

        T Track<T>(T field) where T : IVRField
        {
            m_Fields.Add(field);
            return field;
        }

        static Label Hint(string text)
        {
            var l = new Label(text);
            l.AddToClassList("vre-dim");
            l.AddToClassList("vre-tools-hint");
            return l;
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
            if (control is VRDragNumber n && string.IsNullOrEmpty(n.Title)) n.Title = label;
            return row;
        }

        VisualElement CheckRow(string label, Func<bool> get, Action<bool> set, VisualElement extra = null)
        {
            var row = new VisualElement();
            row.AddToClassList("vre-field");
            row.Add(Track(new VRCheck(get, set, "VR Tool Setting")));
            var l = new Label(label);
            l.AddToClassList("vre-tools-check-label");
            l.RegisterCallback<ClickEvent>(_ => set(!get())); // the label toggles too
            row.Add(l);
            if (extra != null)
            {
                extra.AddToClassList("vre-tools-extra");
                row.Add(extra);
            }
            return row;
        }

        VRDragNumber Number(string axis, Func<double> get, Action<double> set, double minStep, bool integer = false, double min = 0.0, double max = double.PositiveInfinity)
        {
            var n = Track(new VRDragNumber(axis, get, set, integer, "VR Tool Setting", minStep) { Min = min, Max = max });
            if (!string.IsNullOrEmpty(axis)) n.Title = axis;
            return n;
        }

        /// <summary>A row of buttons, one lit.</summary>
        VisualElement Choice(string[] names, Func<int> get, Action<int> set, bool wrap = false)
        {
            var row = Track(new VRChoice(names, get, set));
            if (wrap) row.style.flexWrap = Wrap.Wrap;
            return row;
        }

        VisualElement ModeButton(VRToolMode mode, string start, string stop)
        {
            var button = Track(new VRModeButton(mode, start, stop));
            var wrap = new VisualElement();
            wrap.AddToClassList("vre-field-buttons");
            wrap.Add(button);
            return wrap;
        }

        sealed class VRChoice : VisualElement, IVRField
        {
            readonly Func<int> m_Get;
            readonly List<Button> m_Buttons = new List<Button>();

            public VRChoice(string[] names, Func<int> get, Action<int> set)
            {
                m_Get = get;
                AddToClassList("vre-choice");
                for (int i = 0; i < names.Length; i++)
                {
                    int index = i;
                    var b = new Button(() => { set(index); Refresh(); }) { text = names[i] };
                    b.AddToClassList("vre-button");
                    b.AddToClassList("vre-choice-item");
                    m_Buttons.Add(b);
                    Add(b);
                }
                Refresh();
            }

            public void Refresh()
            {
                int on = m_Get();
                for (int i = 0; i < m_Buttons.Count; i++) m_Buttons[i].EnableInClassList("vre-on", i == on);
            }
        }

        sealed class VRModeButton : Button, IVRField
        {
            readonly VRToolMode m_Mode;
            readonly string m_Start, m_Stop;

            public VRModeButton(VRToolMode mode, string start, string stop)
            {
                m_Mode = mode;
                m_Start = start;
                m_Stop = stop;
                AddToClassList("vre-button");
                AddToClassList("vre-tools-mode");
                clicked += () =>
                {
                    VRToolSettings.Mode = VRToolSettings.Mode == m_Mode ? VRToolMode.None : m_Mode;
                    VRLog.Info(VRToolSettings.Mode == VRToolMode.None ? "Brush off" : $"Brush on: {VRToolSettings.Mode}");
                    Refresh();
                };
                Refresh();
            }

            public void Refresh()
            {
                bool on = VRToolSettings.Mode == m_Mode;
                text = on ? m_Stop : m_Start;
                EnableInClassList("vre-on", on);
            }
        }
    }
}
