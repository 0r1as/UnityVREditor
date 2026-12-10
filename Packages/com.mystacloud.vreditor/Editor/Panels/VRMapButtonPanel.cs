using System;
using UnityEngine;
using UnityEngine.UIElements;

namespace MystaCloud.VREditor
{
    /// <summary>
    /// The map's Recenter button: a small translucent pill (styled like the radial menu) under the front edge of the
    /// map, facing you. Point at it with the right hand and pull the trigger.
    /// </summary>
    sealed class VRMapButtonPanel : VRPanel
    {
        public new const string Id = "mapbutton";
        public static readonly Vector2 PanelSize = new Vector2(0.11f, 0.034f);

        public event Action Clicked;

        public VRMapButtonPanel() : base(Id, PanelSize)
        {
            if (Root == null) return;
            MakeTranslucent();
            Root.AddToClassList("vre-radial");
            var button = new Button(() => Clicked?.Invoke()) { text = "Recenter" };
            button.AddToClassList("vre-map-button");
            Root.Add(button);
        }
    }
}
