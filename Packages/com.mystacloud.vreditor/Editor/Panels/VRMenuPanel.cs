using System;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;

namespace MystaCloud.VREditor
{
    /// <summary>
    /// The radial menu: hold the left grip (not on a panel) and it opens on the left controller. Tilt the left
    /// stick towards an item and let the stick go to choose it; let go of the grip to cancel.
    /// Translucent pie slices with thin gaps around a centre disc; the slice the stick points at lights up.
    /// </summary>
    sealed class VRMenuPanel : VRPanel
    {
        public const float Diameter = 0.36f;

        // Fractions of the panel's half size.
        const float k_Outer = 0.98f, k_Inner = 0.42f, k_Centre = 0.37f, k_Accent = 0.06f;
        const float k_GapPixels = 7f;

        static readonly Color32 k_Slice = new Color32(24, 26, 32, 200);
        static readonly Color32 k_SliceHot = new Color32(222, 152, 32, 235);
        static readonly Color32 k_AccentOn = new Color32(110, 175, 240, 235);
        static readonly Color32 k_CentreFill = new Color32(16, 17, 21, 225);

        public readonly struct Item
        {
            public readonly string Label;
            public readonly Action Run;
            public readonly Func<bool> IsOn;
            public readonly string Icon; // a built-in editor icon name (pro skin), e.g. "d_Project"
            public Item(string label, string icon, Action run, Func<bool> isOn = null) { Label = label; Icon = icon; Run = run; IsOn = isOn; }
        }

        readonly Item[] m_Items;
        readonly bool[] m_On;
        readonly Label[] m_Labels;
        readonly VisualElement m_Ring;
        readonly Label m_Detail;
        int m_Hot = -1;

        public VRMenuPanel(Item[] items) : base("menu", new Vector2(Diameter, Diameter))
        {
            m_Items = items;
            m_On = new bool[items.Length];
            m_Labels = new Label[items.Length];
            if (Root == null) return;
            MakeTranslucent();
            Root.AddToClassList("vre-radial");

            float half = Pixels.x * 0.5f;
            m_Ring = new VisualElement { pickingMode = PickingMode.Ignore };
            m_Ring.AddToClassList("vre-radial-ring");
            m_Ring.generateVisualContent += Draw;
            Root.Add(m_Ring);

            float labelRadius = half * (k_Outer + k_Inner) * 0.5f;
            // As wide as a slice allows (more items: narrower), as tall as the ring.
            float labelWidth = Mathf.Min(half * 0.62f, 2f * Mathf.PI * labelRadius / items.Length * 0.9f);
            float labelHeight = half * 0.62f;
            for (int i = 0; i < items.Length; i++)
            {
                var cell = new VisualElement { pickingMode = PickingMode.Ignore };
                cell.AddToClassList("vre-radial-cell");
                Vector2 dir = Direction(i);
                cell.style.left = half + dir.x * labelRadius - labelWidth * 0.5f;
                cell.style.top = half - dir.y * labelRadius - labelHeight * 0.5f;
                cell.style.width = labelWidth;
                cell.style.height = labelHeight;
                var icon = LoadIcon(items[i].Icon);
                if (icon != null)
                {
                    var image = new Image { image = icon, scaleMode = ScaleMode.ScaleToFit, pickingMode = PickingMode.Ignore };
                    image.AddToClassList("vre-radial-icon");
                    cell.Add(image);
                }
                var label = new Label(items[i].Label);
                label.AddToClassList("vre-radial-label");
                cell.Add(label);
                Root.Add(cell);
                m_Labels[i] = label;
            }

            float c = half * k_Centre * 2f;
            var centre = new VisualElement();
            centre.AddToClassList("vre-radial-centre");
            centre.style.left = half - c * 0.5f;
            centre.style.top = half - c * 0.5f;
            centre.style.width = c;
            centre.style.height = c;
            var title = new Label("Menu");
            title.AddToClassList("vre-radial-title");
            centre.Add(title);
            m_Detail = new Label("");
            m_Detail.AddToClassList("vre-radial-detail");
            centre.Add(m_Detail);
            Root.Add(centre);
        }

        // Built-in icons, the sharper @2x version if there is one. FindTexture is quiet about missing names.
        static Texture LoadIcon(string name)
        {
            if (string.IsNullOrEmpty(name)) return null;
            return EditorGUIUtility.FindTexture(name + "@2x") ?? EditorGUIUtility.FindTexture(name);
        }

        /// <summary>Direction of item i from the middle (x right, y up): the first at the top, then clockwise.</summary>
        public Vector2 Direction(int i)
        {
            float a = Mathf.PI * 0.5f - i * Mathf.PI * 2f / m_Items.Length;
            return new Vector2(Mathf.Cos(a), Mathf.Sin(a));
        }

        /// <summary>The item in this direction (x right, y up), or -1 if it's too short.</summary>
        public int ItemAt(Vector2 v, float minLength)
        {
            if (v.magnitude < minLength) return -1;
            int best = -1;
            float bestDot = -2f;
            for (int i = 0; i < m_Items.Length; i++)
            {
                float d = Vector2.Dot(v.normalized, Direction(i));
                if (d > bestDot) { bestDot = d; best = i; }
            }
            return best;
        }

        public int Hot
        {
            get => m_Hot;
            set
            {
                if (value == m_Hot) return;
                m_Hot = value;
                for (int i = 0; i < m_Labels.Length; i++) m_Labels[i]?.EnableInClassList("vre-radial-hot", i == m_Hot);
                m_Ring?.MarkDirtyRepaint();
            }
        }

        public Action ActionOf(int i) => m_Items[i].Run;

        public override void Tick()
        {
            bool changed = false;
            for (int i = 0; i < m_Items.Length; i++)
            {
                bool on = m_Items[i].IsOn?.Invoke() ?? false;
                if (on != m_On[i]) { m_On[i] = on; changed = true; }
            }
            if (changed) m_Ring?.MarkDirtyRepaint();
            if (m_Detail == null) return;
            string text = m_Hot >= 0 ? m_Items[m_Hot].Label : "Tilt the stick";
            if (m_Detail.text != text) m_Detail.text = text;
        }

        // --- Drawing: annular slices as triangles (plain mesh API, so it works from Unity 2021.3 on)

        void Draw(MeshGenerationContext mgc)
        {
            float half = Pixels.x * 0.5f;
            var centre = new Vector2(half, half);
            int n = m_Items.Length;
            float step = Mathf.PI * 2f / n;
            for (int i = 0; i < n; i++)
            {
                Vector2 dir = Direction(i);
                float mid = Mathf.Atan2(dir.y, dir.x);
                float a0 = mid - step * 0.5f, a1 = mid + step * 0.5f;
                Sector(mgc, centre, half * k_Inner, half * k_Outer, a0, a1, i == m_Hot ? k_SliceHot : k_Slice);
                // An open panel (or the armed portal tool): a blue band along the slice's outer edge.
                if (m_On[i] && i != m_Hot) Sector(mgc, centre, half * (k_Outer - k_Accent), half * k_Outer, a0, a1, k_AccentOn);
            }
            Sector(mgc, centre, 0f, half * k_Centre, 0f, Mathf.PI * 2f, k_CentreFill, gap: false);
        }

        // Ring sector between radii r0..r1 and angles a0..a1 (radians, y up), with a constant-width gap on its
        // straight edges. Panel pixels have y down.
        static void Sector(MeshGenerationContext mgc, Vector2 c, float r0, float r1, float a0, float a1, Color32 color, bool gap = true)
        {
            const int k_Segments = 24;
            var mesh = mgc.Allocate((k_Segments + 1) * 2, k_Segments * 6);
            for (int s = 0; s <= k_Segments; s++)
            {
                float t = (float)s / k_Segments;
                for (int ring = 0; ring < 2; ring++)
                {
                    float r = ring == 0 ? Mathf.Max(r0, 0.001f) : r1;
                    float inset = gap ? Mathf.Min(k_GapPixels * 0.5f / r, (a1 - a0) * 0.45f) : 0f;
                    float a = Mathf.Lerp(a0 + inset, a1 - inset, t);
                    var p = new Vector3(c.x + Mathf.Cos(a) * r, c.y - Mathf.Sin(a) * r, Vertex.nearZ);
                    mesh.SetNextVertex(new Vertex { position = p, tint = color });
                }
            }
            for (int s = 0; s < k_Segments; s++)
            {
                ushort i0 = (ushort)(s * 2), o0 = (ushort)(s * 2 + 1), i1 = (ushort)(s * 2 + 2), o1 = (ushort)(s * 2 + 3);
                mesh.SetNextIndex(i0); mesh.SetNextIndex(o1); mesh.SetNextIndex(o0);
                mesh.SetNextIndex(i0); mesh.SetNextIndex(i1); mesh.SetNextIndex(o1);
            }
        }
    }
}
