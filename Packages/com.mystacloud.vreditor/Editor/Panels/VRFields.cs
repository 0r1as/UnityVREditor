using System;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;

namespace MystaCloud.VREditor
{
    /// <summary>A control whose value comes from the scene and is refreshed now and then.</summary>
    interface IVRField
    {
        void Refresh();
    }

    /// <summary>A control the stick can step left/right while it's pointed at.</summary>
    interface IVRNudge
    {
        void Nudge(int direction);
    }

    /// <summary>One undo step per drag: everything between Begin and End collapses into one.</summary>
    static class VRUndoGroup
    {
        static int s_Group = -1;

        public static bool Active => s_Group >= 0;

        public static void Begin(string name)
        {
            End();
            Undo.IncrementCurrentGroup();
            s_Group = Undo.GetCurrentGroup();
            Undo.SetCurrentGroupName(name);
        }

        public static void End()
        {
            if (s_Group < 0) return;
            Undo.FlushUndoRecordObjects();
            Undo.CollapseUndoOperations(s_Group);
            Undo.IncrementCurrentGroup();
            s_Group = -1;
        }

        /// <summary>A single change (toggle, pick) as its own undo step.</summary>
        public static void Once(string name, Action change)
        {
            Begin(name);
            try { change(); }
            finally { End(); }
        }
    }

    /// <summary>
    /// A number you change by holding the trigger on it and moving the ray left/right.
    /// The step grows with the value, so both 0.01 and 10000 are comfortable; integers snap.
    /// </summary>
    sealed class VRDragNumber : VisualElement, IVRField, IVRNudge
    {
        const float k_PixelsPerStep = VRPanel.PixelsPerMetre / 100f; // one step per centimetre of ray movement

        readonly Func<double> m_Get;
        readonly Action<double> m_Set;
        readonly bool m_Integer;
        readonly double m_MinStep;
        readonly string m_UndoName;
        readonly Label m_Value;
        double m_StartValue, m_Step;
        float m_StartX;
        bool m_Dragging;

        public bool Dragging => m_Dragging;

        public VRDragNumber(string axis, Func<double> get, Action<double> set, bool integer, string undoName, double minStep = 0.01)
        {
            m_MinStep = minStep;
            m_Get = get;
            m_Set = set;
            m_Integer = integer;
            m_UndoName = undoName;
            AddToClassList("vre-number");
            if (!string.IsNullOrEmpty(axis))
            {
                var label = new Label(axis) { pickingMode = PickingMode.Ignore };
                label.AddToClassList("vre-number-axis");
                Add(label);
            }
            m_Value = new Label { pickingMode = PickingMode.Ignore };
            m_Value.AddToClassList("vre-number-value");
            Add(m_Value);

            RegisterCallback<PointerDownEvent>(OnDown);
            RegisterCallback<PointerMoveEvent>(OnMove);
            RegisterCallback<PointerUpEvent>(OnUp);
            RegisterCallback<PointerCaptureOutEvent>(_ => StopDrag());
            Refresh();
        }

        double StepFor(double value) => m_Integer ? 1.0 : Math.Max(Math.Abs(value) * 0.01, m_MinStep);

        void OnDown(PointerDownEvent e)
        {
            m_StartValue = m_Get();
            m_Step = StepFor(m_StartValue);
            m_StartX = e.position.x;
            m_Dragging = true;
            this.CapturePointer(e.pointerId);
            AddToClassList("vre-number--active");
            VRUndoGroup.Begin(m_UndoName);
            e.StopPropagation();
        }

        void OnMove(PointerMoveEvent e)
        {
            if (!m_Dragging) return;
            double delta = (e.position.x - m_StartX) / k_PixelsPerStep * m_Step;
            double value = m_StartValue + delta;
            if (m_Integer) value = Math.Round(value);
            else value = Math.Round(value / (m_Step * 0.1)) * (m_Step * 0.1); // no long tails of digits
            m_Set(value);
            Show(value);
        }

        void OnUp(PointerUpEvent e)
        {
            if (!m_Dragging) return;
            this.ReleasePointer(e.pointerId);
            StopDrag();
        }

        void StopDrag()
        {
            if (!m_Dragging) return;
            m_Dragging = false;
            RemoveFromClassList("vre-number--active");
            VRUndoGroup.End();
            Refresh();
        }

        public void Nudge(int direction)
        {
            double value = m_Get();
            double next = value + direction * StepFor(value);
            if (m_Integer) next = Math.Round(next);
            VRUndoGroup.Once(m_UndoName, () => m_Set(next));
            Refresh();
        }

        public void Refresh()
        {
            if (!m_Dragging) Show(m_Get());
        }

        void Show(double v)
        {
            if (m_Integer) m_Value.text = ((long)Math.Round(v)).ToString();
            else
            {
                string s = v.ToString(Math.Abs(v) >= 1000 ? "0.#" : "0.###");
                m_Value.text = s == "-0" ? "0" : s;
            }
        }
    }

    /// <summary>A 0..1 bar set by where you point on it (colour picker channels).</summary>
    sealed class VRSlider : VisualElement, IVRField
    {
        readonly Func<float> m_Get;
        readonly Action<float> m_Set;
        readonly string m_UndoName;
        readonly VisualElement m_Fill;
        readonly Label m_Text;
        bool m_Dragging;

        public VRSlider(string label, Func<float> get, Action<float> set, string undoName)
        {
            m_Get = get;
            m_Set = set;
            m_UndoName = undoName;
            AddToClassList("vre-slider");
            m_Fill = new VisualElement { pickingMode = PickingMode.Ignore };
            m_Fill.AddToClassList("vre-slider-fill");
            Add(m_Fill);
            m_Text = new Label { pickingMode = PickingMode.Ignore, text = label };
            m_Text.AddToClassList("vre-slider-text");
            Add(m_Text);
            RegisterCallback<PointerDownEvent>(e =>
            {
                m_Dragging = true;
                this.CapturePointer(e.pointerId);
                VRUndoGroup.Begin(m_UndoName);
                SetFrom(e.localPosition.x);
                e.StopPropagation();
            });
            RegisterCallback<PointerMoveEvent>(e => { if (m_Dragging) SetFrom(e.localPosition.x); });
            RegisterCallback<PointerUpEvent>(e =>
            {
                if (!m_Dragging) return;
                this.ReleasePointer(e.pointerId);
                End();
            });
            RegisterCallback<PointerCaptureOutEvent>(_ => End());
            Refresh();
        }

        void SetFrom(float x)
        {
            float w = Mathf.Max(1f, resolvedStyle.width);
            float v = Mathf.Clamp01(x / w);
            m_Set(v);
            m_Fill.style.width = Length.Percent(v * 100f);
        }

        void End()
        {
            if (!m_Dragging) return;
            m_Dragging = false;
            VRUndoGroup.End();
        }

        public void Refresh()
        {
            if (!m_Dragging) m_Fill.style.width = Length.Percent(Mathf.Clamp01(m_Get()) * 100f);
        }
    }

    /// <summary>Text that tracks a value (read-only fields).</summary>
    sealed class VRValueLabel : Label, IVRField
    {
        readonly Func<string> m_Get;

        public VRValueLabel(Func<string> get)
        {
            m_Get = get;
            AddToClassList("vre-readonly");
            Refresh();
        }

        public void Refresh() => text = m_Get();
    }

    /// <summary>A checkbox bound to a getter/setter; each click is one undo step.</summary>
    sealed class VRCheck : Toggle, IVRField
    {
        readonly Func<bool> m_Get;

        public VRCheck(Func<bool> get, Action<bool> set, string undoName)
        {
            m_Get = get;
            AddToClassList("vre-check");
            this.RegisterValueChangedCallback(e => VRUndoGroup.Once(undoName, () => set(e.newValue)));
            Refresh();
        }

        public void Refresh() => SetValueWithoutNotify(m_Get());
    }
}
