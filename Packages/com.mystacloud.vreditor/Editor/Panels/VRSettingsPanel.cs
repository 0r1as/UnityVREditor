using UnityEngine;
using UnityEngine.UIElements;

namespace MystaCloud.VREditor
{
    /// <summary>
    /// Settings (radial menu). For now: Help, with Controls, a page over the panel listing every control and the
    /// buttons per controller, with Back. More sections go in <see cref="Build"/>.
    /// </summary>
    sealed class VRSettingsPanel : VRPanel
    {
        public new const string Id = "settings";

        readonly ScrollView m_Scroll;

        public VRSettingsPanel() : base(Id, new Vector2(0.55f, 0.85f))
        {
            if (Root == null) return;
            Root.Add(BuildTitleBar("Settings"));
            m_Scroll = new ScrollView();
            m_Scroll.style.flexGrow = 1;
            Root.Add(m_Scroll);
            Build();
        }

        void Build()
        {
            var help = Section("Help", null);
            var controls = new Button(ShowControls) { text = "Controls" };
            controls.AddToClassList("vre-button");
            controls.AddToClassList("vre-settings-button");
            help.Add(controls);
            help.Add(Hint("What every button does, and the button names per controller."));
        }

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

        static Label Hint(string text)
        {
            var l = new Label(text);
            l.AddToClassList("vre-dim");
            l.AddToClassList("vre-tools-hint");
            return l;
        }

        // --- Controls: every control, over the whole panel, with Back

        VisualElement m_ControlsPage;

        void ShowControls()
        {
            if (m_ControlsPage != null) return;
            m_ControlsPage = new VisualElement();
            m_ControlsPage.AddToClassList("vre-controls-page");

            var header = new VisualElement();
            header.AddToClassList("vre-controls-header");
            var back = new Button(HideControls) { text = "‹ Back" };
            back.AddToClassList("vre-button");
            header.Add(back);
            var title = new Label("Controls");
            title.AddToClassList("vre-controls-title");
            header.Add(title);
            // × closes the whole Settings panel, like its title bar's.
            var close = MakeButton("×", RequestClose);
            close.AddToClassList("vre-close");
            header.Add(close);
            m_ControlsPage.Add(header);

            var scroll = new ScrollView();
            scroll.style.flexGrow = 1;
            m_ControlsPage.Add(scroll);
            foreach (var (heading, rows) in k_Controls)
            {
                var h = new Label(heading);
                h.AddToClassList("vre-controls-heading");
                scroll.Add(h);
                foreach (var (input, action) in rows) scroll.Add(ControlRow(input, action, false));
            }
            var per = new Label("Buttons per controller");
            per.AddToClassList("vre-controls-heading");
            scroll.Add(per);
            scroll.Add(ControlRow("Controller", "Map  ·  Save point  ·  Undo / Redo", true));
            foreach (var (controller, buttons) in k_PerController) scroll.Add(ControlRow(controller, buttons, false));
            var note = Hint("Change any of these in SteamVR's controller bindings for the Unity editor.");
            note.style.marginTop = 16;
            scroll.Add(note);

            Root.Add(m_ControlsPage);
        }

        void HideControls()
        {
            m_ControlsPage?.RemoveFromHierarchy();
            m_ControlsPage = null;
        }

        static VisualElement ControlRow(string input, string action, bool header)
        {
            var row = new VisualElement();
            row.AddToClassList("vre-controls-row");
            if (header) row.AddToClassList("vre-controls-row-header");
            var i = new Label(input);
            i.AddToClassList("vre-controls-input");
            var a = new Label(action);
            a.AddToClassList("vre-controls-action");
            row.Add(i);
            row.Add(a);
            return row;
        }

        static readonly (string heading, (string input, string action)[] rows)[] k_Controls =
        {
            ("Moving", new[]
            {
                ("Left stick", "Fly where the left controller points"),
                ("Left trigger while flying", "Fly 4x faster"),
                ("Right stick left / right", "Turn 45°"),
                ("Right stick forward, let go", "Teleport"),
            }),
            ("Selecting and moving objects", new[]
            {
                ("Trigger", "Select what you point at. Again: its parent, and on up; past the top, the exact part"),
                ("Hold grip", "Grab what you point at and move it (the left grip only as the second hand)"),
                ("Holding: move the controller in / out", "Far objects come closer / go farther, faster than your hand"),
                ("Holding: stick forward / back", "Push it away / pull it in"),
                ("Hold grip + that hand's trigger", "It stays put; the stick turns it in 15° steps. Click the stick in for smooth turning"),
                ("Hold both grips", "Scale and rotate with both hands"),
                ("Hold right trigger", "Fine move: right stick along the world axes, left stick up / down. Click a stick for 5x"),
                ("Undo / Redo buttons", "Undo / redo (see below)"),
            }),
            ("Map", new[]
            {
                ("Map button, or a quick left stick click", "Open / close the map above your left hand"),
                ("Right trigger on the map", "Teleport there, or to a saved point (yellow flag)"),
                ("Right stick up / down on the map", "Zoom"),
                ("Right grip on the map, drag", "Move the map around"),
                ("Recenter (under the map)", "Center the map on where you stand"),
                ("Save point button", "Save where you stand and face. On a flag: delete it"),
            }),
            ("Menu and panels", new[]
            {
                ("Hold left grip", "Radial menu. Tilt the left stick to an item, let the stick go to choose; let go of the grip to cancel"),
                ("Point at a panel + trigger", "Click"),
                ("Point at a panel + stick", "Scroll; on a number: step it"),
                ("Grip on a panel", "Move it"),
            }),
            ("Play", new[]
            {
                ("Hold both sticks in (1 s)", "Stop playing"),
            }),
        };

        static readonly (string controller, string buttons)[] k_PerController =
        {
            ("Steam Frame", "D-pad up  ·  D-pad down  ·  Right A / B"),
            ("Meta Touch", "Left Y  ·  Left X  ·  Right A / B"),
            ("Valve Index", "Left B  ·  Left A  ·  Right A / B"),
            ("Vive wand", "Left menu  ·  none  ·  Right menu / none"),
        };
    }
}
