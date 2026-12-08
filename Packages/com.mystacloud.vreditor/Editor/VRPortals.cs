using System;
using System.Collections.Generic;
using System.Diagnostics;
using UnityEditor;
using UnityEngine;
using Valve.VR;

namespace MystaCloud.VREditor
{
    /// <summary>
    /// Passthrough portals: rectangles you draw in the air that show the real room (your desk, your keyboard).
    /// Uses SteamVR's chroma-key Room View (Steam Frame, and Steam Link headsets that support it): wherever the
    /// streamed image has the key colour, the headset shows its passthrough camera instead. A portal is a quad in
    /// that exact colour. While any portal exists, the Unity editor's own SteamVR app settings are switched to
    /// "Key Content" with a magenta key (rare in scenes); they are put back when the last portal goes.
    /// Portals live in tracking space (relative to the rig), so they stay over your real desk when you fly.
    /// </summary>
    sealed class VRPortals : IDisposable
    {
        const string k_Pref = "MystaCloud.VREditor.Portals";
        const string k_AppliedPref = "MystaCloud.VREditor.PortalSettingsApplied"; // JSON of what to restore
        const ETrackedDeviceProperty k_SupportsChromaKey = (ETrackedDeviceProperty)2119; // Prop_Hmd_SupportsChromaKeyPassthrough_Bool
        const int k_ModeKeyContent = 2, k_ColorMagenta = 5;
        const float k_MinSize = 0.05f, k_CloseSize = 0.04f, k_MaxDistance = 10f;

        [Serializable] class Portal { public Vector3 position; public Quaternion rotation; public Vector2 size; }
        [Serializable] class Saved { public List<Portal> portals = new List<Portal>(); }
        [Serializable] class Applied { public string appKey; public bool hadMode, hadColor; public int mode, color; }

        struct HandState
        {
            public bool Armed;        // the next trigger press draws a portal
            public bool Drawing;
            public Vector3 Start;     // first corner, rig space
            public Vector3 Current;   // opposite corner, rig space
            public int Hover;         // portal under the ray, or -1
            public bool HoverClose;   // ... on its close button
            public float Distance;
            public int Dragging;      // portal being moved with the grip, or -1
            public Matrix4x4 DragOffset;
        }

        readonly List<Portal> m_Portals = new List<Portal>();
        readonly HandState[] m_Hands = { new HandState { Hover = -1, Dragging = -1 }, new HandState { Hover = -1, Dragging = -1 } };
        Material m_KeyMat;
        Applied m_Applied;
        bool? m_Supported;

        public VRPortals()
        {
            RestoreLeftoverSettings();
            Load();
        }

        public void Dispose()
        {
            RestoreSettings();
            if (m_KeyMat) UnityEngine.Object.DestroyImmediate(m_KeyMat);
        }

        public int Count => m_Portals.Count;

        /// <summary>
        /// Draw portals even if SteamVR doesn't report chroma-key passthrough: for headsets streamed by an app with its
        /// own colour-key passthrough (ALVR, Virtual Desktop, ...), set to key magenta (255, 0, 255) in that app.
        /// On a headset with neither, a portal is just a magenta rectangle.
        /// </summary>
        const bool k_DrawWithoutHeadsetKeying = true;

        /// <summary>Portals can be drawn: SteamVR does the passthrough, or (presumably) the streaming app does.</summary>
        public bool Supported => k_DrawWithoutHeadsetKeying || HeadsetKeys;

        /// <summary>SteamVR itself shows passthrough through a chroma key (Steam Frame and other Steam Link headsets).</summary>
        bool HeadsetKeys
        {
            get
            {
                if (m_Supported == null)
                {
                    var err = ETrackedPropertyError.TrackedProp_Success;
                    bool ok = OpenVR.System != null && OpenVR.System.GetBoolTrackedDeviceProperty(OpenVR.k_unTrackedDeviceIndex_Hmd, k_SupportsChromaKey, ref err);
                    m_Supported = ok && err == ETrackedPropertyError.TrackedProp_Success;
                }
                return m_Supported.Value;
            }
        }

        /// <summary>Why portals can't be used here (or null if they can).</summary>
        public string Problem => Supported ? null :
            "Passthrough portals need a headset that streams through Steam Link with chroma-key Room View (Steam Frame). " +
            "This headset doesn't report it. On a Steam Frame, update SteamVR and the headset, and set the headset's " +
            "Room View Style to Video Opaque. Streaming with your own colour-key passthrough (ALVR, Virtual Desktop)? " +
            "Set that app to key magenta.";

        /// <summary>The next trigger press of <paramref name="hand"/> draws a portal.</summary>
        public void Arm(int hand)
        {
            for (int h = 0; h < 2; h++) { m_Hands[h].Armed = h == hand; m_Hands[h].Drawing = false; }
        }

        public bool Armed => m_Hands[0].Armed || m_Hands[1].Armed;
        public void Disarm() { for (int h = 0; h < 2; h++) { m_Hands[h].Armed = false; m_Hands[h].Drawing = false; } }

        /// <summary>The hand is drawing a portal: nothing else may use it.</summary>
        public bool Owns(Hand hand) => m_Hands[(int)hand].Armed || m_Hands[(int)hand].Drawing;

        /// <summary>The hand is pointing at or moving a portal.</summary>
        public bool UsesHand(Hand hand) => Owns(hand) || m_Hands[(int)hand].Hover >= 0 || m_Hands[(int)hand].Dragging >= 0;

        public void RemoveAll()
        {
            m_Portals.Clear();
            Changed();
        }

        // --- Per frame

        /// <summary>Drawing a new portal. Call before the panels: an armed hand belongs to the portal tool.</summary>
        public void UpdateDrawing(VRInput input, VRCameraRig rig)
        {
            for (int h = 0; h < 2; h++)
            {
                ref var s = ref m_Hands[h];
                if (!s.Armed && !s.Drawing) continue;
                var hand = input.Hands[h];
                if (!hand.PoseValid) continue;
                Vector3 tip = hand.TrackingPose.GetColumn(3); // tracking space = rig space
                if (hand.Grab.Pressed) { s.Armed = s.Drawing = false; continue; } // grip cancels
                if (s.Armed && hand.Select.Pressed)
                {
                    s.Armed = false;
                    s.Drawing = true;
                    s.Start = s.Current = tip;
                    input.Pulse((Hand)h, 0.02f, 0.3f);
                }
                else if (s.Drawing)
                {
                    s.Current = tip;
                    if (!hand.Select.Held)
                    {
                        s.Drawing = false;
                        var p = Rect(rig, s.Start, s.Current);
                        if (p.size.x >= k_MinSize && p.size.y >= k_MinSize)
                        {
                            m_Portals.Add(p);
                            Changed();
                            input.Pulse((Hand)h, 0.04f, 0.5f);
                        }
                    }
                }
            }
        }

        /// <summary>Pointing at, moving and closing portals, with hands nothing else is using.</summary>
        public void UpdateHands(VRInput input, VRCameraRig rig, bool[] handAvailable)
        {
            for (int h = 0; h < 2; h++)
            {
                ref var s = ref m_Hands[h];
                var hand = input.Hands[h];
                if (s.Armed || s.Drawing) continue;
                if (!handAvailable[h] || !hand.PoseValid || m_Portals.Count == 0)
                {
                    if (s.Dragging >= 0) Save();
                    s.Hover = s.Dragging = -1;
                    continue;
                }
                Matrix4x4 handRig = hand.TrackingPose;
                if (s.Dragging >= 0)
                {
                    if (!hand.Grab.Held || s.Dragging >= m_Portals.Count) { s.Dragging = -1; Save(); continue; }
                    Matrix4x4 pose = handRig * s.DragOffset;
                    m_Portals[s.Dragging].position = pose.GetColumn(3);
                    m_Portals[s.Dragging].rotation = pose.rotation;
                    continue;
                }

                var ray = new Ray(handRig.GetColumn(3), handRig.GetColumn(2));
                s.Hover = -1;
                s.HoverClose = false;
                s.Distance = k_MaxDistance;
                for (int i = 0; i < m_Portals.Count; i++)
                {
                    if (Hit(m_Portals[i], CloseButton(m_Portals[i]), ray, out float dc) && dc < s.Distance) { s.Hover = i; s.HoverClose = true; s.Distance = dc; }
                    if (Hit(m_Portals[i], Matrix4x4.TRS(m_Portals[i].position, m_Portals[i].rotation, new Vector3(m_Portals[i].size.x, m_Portals[i].size.y, 1f)), ray, out float d) && d < s.Distance)
                    { s.Hover = i; s.HoverClose = false; s.Distance = d; }
                }
                if (s.Hover < 0) continue;

                if (s.HoverClose && hand.Select.Pressed)
                {
                    m_Portals.RemoveAt(s.Hover);
                    s.Hover = -1;
                    Changed();
                    input.Pulse((Hand)h, 0.03f, 0.4f);
                }
                else if (hand.Grab.Pressed)
                {
                    s.Dragging = s.Hover;
                    var p = m_Portals[s.Hover];
                    s.DragOffset = handRig.inverse * Matrix4x4.TRS(p.position, p.rotation, Vector3.one);
                    input.Pulse((Hand)h, 0.02f, 0.3f);
                }
            }
        }

        // --- Drawing

        public void Draw(VRVisuals visuals, VRCameraRig rig, VRInput input)
        {
            var cams = rig.Cameras;
            if (m_Portals.Count > 0 || Armed || m_Hands[0].Drawing || m_Hands[1].Drawing) EnsureMaterial();
            var rigToWorld = rig.Root.localToWorldMatrix;

            for (int i = 0; i < m_Portals.Count; i++)
            {
                var p = m_Portals[i];
                bool hovered = m_Hands[0].Hover == i || m_Hands[1].Hover == i || m_Hands[0].Dragging == i || m_Hands[1].Dragging == i;
                if (m_KeyMat) visuals.Quad(rigToWorld * Matrix4x4.TRS(p.position, p.rotation, new Vector3(p.size.x, p.size.y, 1f)), m_KeyMat, cams);
                if (hovered)
                {
                    Outline(visuals, rigToWorld, p, VRVisuals.Paint.Hover, cams);
                    bool onClose = (m_Hands[0].Hover == i && m_Hands[0].HoverClose) || (m_Hands[1].Hover == i && m_Hands[1].HoverClose);
                    DrawClose(visuals, rigToWorld * CloseButton(p), onClose, cams);
                }
            }

            for (int h = 0; h < 2; h++)
            {
                var s = m_Hands[h];
                var hand = input.Hands[h];
                if (!hand.PoseValid) continue;
                Matrix4x4 pose = rig.TrackingToWorld(hand.TrackingPose);
                Vector3 tip = pose.GetColumn(3);
                if (s.Drawing)
                {
                    var p = Rect(rig, s.Start, s.Current);
                    if (m_KeyMat && p.size.x > 0.005f && p.size.y > 0.005f)
                        visuals.Quad(rigToWorld * Matrix4x4.TRS(p.position, p.rotation, new Vector3(p.size.x, p.size.y, 1f)), m_KeyMat, cams);
                    Outline(visuals, rigToWorld, p, VRVisuals.Paint.Valid, cams);
                }
                else if (s.Armed)
                {
                    visuals.Cube(tip, pose.rotation, Vector3.one * 0.015f, VRVisuals.Paint.Valid, cams);
                }
                else if (s.Hover >= 0 && s.Dragging < 0)
                {
                    Vector3 end = tip + (Vector3)pose.GetColumn(2).normalized * (s.Distance - 0.002f);
                    visuals.Line(tip, end, 0.002f, VRVisuals.Paint.Hover, cams);
                }
            }
        }

        static void Outline(VRVisuals visuals, Matrix4x4 rigToWorld, Portal p, VRVisuals.Paint paint, Camera[] cams)
        {
            var m = rigToWorld * Matrix4x4.TRS(p.position, p.rotation, Vector3.one);
            float x = p.size.x * 0.5f, y = p.size.y * 0.5f;
            Vector3 a = m.MultiplyPoint3x4(new Vector3(-x, -y, 0f)), b = m.MultiplyPoint3x4(new Vector3(x, -y, 0f));
            Vector3 c = m.MultiplyPoint3x4(new Vector3(x, y, 0f)), d = m.MultiplyPoint3x4(new Vector3(-x, y, 0f));
            const float w = 0.004f;
            visuals.Line(a, b, w, paint, cams);
            visuals.Line(b, c, w, paint, cams);
            visuals.Line(c, d, w, paint, cams);
            visuals.Line(d, a, w, paint, cams);
        }

        static void DrawClose(VRVisuals visuals, Matrix4x4 m, bool hot, Camera[] cams)
        {
            var paint = hot ? VRVisuals.Paint.Invalid : VRVisuals.Paint.Controller;
            visuals.Line(m.MultiplyPoint3x4(new Vector3(-0.4f, -0.4f, 0f)), m.MultiplyPoint3x4(new Vector3(0.4f, 0.4f, 0f)), 0.005f, paint, cams);
            visuals.Line(m.MultiplyPoint3x4(new Vector3(-0.4f, 0.4f, 0f)), m.MultiplyPoint3x4(new Vector3(0.4f, -0.4f, 0f)), 0.005f, paint, cams);
        }

        // Close button: a small square just outside the top right corner (rig space).
        static Matrix4x4 CloseButton(Portal p) =>
            Matrix4x4.TRS(p.position, p.rotation, Vector3.one)
            * Matrix4x4.TRS(new Vector3(p.size.x * 0.5f + k_CloseSize * 0.7f, p.size.y * 0.5f + k_CloseSize * 0.7f, 0f), Quaternion.identity, new Vector3(k_CloseSize, k_CloseSize, 1f));

        // A unit quad (−0.5..0.5) transformed by m, hit from either side.
        static bool Hit(Portal p, Matrix4x4 m, Ray ray, out float distance)
        {
            distance = 0f;
            Vector3 normal = ((Vector3)m.GetColumn(2)).normalized;
            float facing = Vector3.Dot(ray.direction, normal);
            if (Mathf.Abs(facing) < 1e-4f) return false;
            distance = Vector3.Dot((Vector3)m.GetColumn(3) - ray.origin, normal) / facing;
            if (distance < 0f || distance > k_MaxDistance) return false;
            Vector3 local = m.inverse.MultiplyPoint3x4(ray.GetPoint(distance));
            return Mathf.Abs(local.x) <= 0.5f && Mathf.Abs(local.y) <= 0.5f;
        }

        /// <summary>The rectangle with corners a and b (rig space), upright and facing the head.</summary>
        static Portal Rect(VRCameraRig rig, Vector3 a, Vector3 b)
        {
            Vector3 head = rig.Root.InverseTransformPoint(rig.HeadWorldPosition);
            Vector3 center = (a + b) * 0.5f;
            Vector3 toward = center - head; // +Z faces away from the viewer, like panels
            if (toward.sqrMagnitude < 1e-6f) toward = Vector3.forward;
            Vector3 up = Vector3.up;
            if (Mathf.Abs(Vector3.Dot(toward.normalized, up)) > 0.98f) up = Vector3.forward; // looking straight down
            var rot = Quaternion.LookRotation(toward, up);
            Vector3 d = Quaternion.Inverse(rot) * (b - a);
            return new Portal { position = center, rotation = rot, size = new Vector2(Mathf.Abs(d.x), Mathf.Abs(d.y)) };
        }

        void EnsureMaterial()
        {
            if (m_KeyMat) return;
            var shader = Shader.Find("Hidden/Internal-Colored");
            if (shader == null) return;
            m_KeyMat = new Material(shader) { name = "VREditorPortal", hideFlags = HideFlags.HideAndDontSave };
            // Exact primary: the same 8-bit value whether the eye texture is sRGB or not.
            m_KeyMat.SetColor("_Color", new Color(1f, 0f, 1f, 1f));
            m_KeyMat.SetInt("_Cull", (int)UnityEngine.Rendering.CullMode.Off);
            m_KeyMat.SetInt("_ZWrite", 1);
        }

        // --- Saving, and the SteamVR settings

        void Changed()
        {
            Save();
            if (m_Portals.Count > 0) ApplySettings();
            else RestoreSettings();
        }

        void Save()
        {
            var saved = new Saved();
            saved.portals.AddRange(m_Portals);
            EditorPrefs.SetString(k_Pref, JsonUtility.ToJson(saved));
        }

        void Load()
        {
            try
            {
                var saved = JsonUtility.FromJson<Saved>(EditorPrefs.GetString(k_Pref, ""));
                if (saved?.portals != null) m_Portals.AddRange(saved.portals);
            }
            catch (Exception e) { VRLog.Warn($"Could not restore the passthrough portals: {e.Message}"); }
            if (m_Portals.Count > 0) ApplySettings();
        }

        static string AppKey()
        {
            var apps = OpenVR.Applications;
            if (apps == null) return null;
            var sb = new System.Text.StringBuilder(256);
            var err = apps.GetApplicationKeyByProcessId((uint)Process.GetCurrentProcess().Id, sb, (uint)sb.Capacity);
            return err == EVRApplicationError.None && sb.Length > 0 ? sb.ToString() : null;
        }

        /// <summary>Key Content with a magenta key, for the Unity editor's SteamVR app only.</summary>
        void ApplySettings()
        {
            if (m_Applied != null || !HeadsetKeys) return; // otherwise the streaming app does the keying
            var settings = OpenVR.Settings;
            string key = AppKey();
            if (settings == null || key == null)
            {
                VRLog.Warn("Passthrough portals: couldn't find this app in SteamVR, so the chroma key wasn't set up");
                return;
            }
            var a = new Applied { appKey = key };
            var err = EVRSettingsError.None;
            a.mode = settings.GetInt32(key, "chromaKeyMode", ref err); a.hadMode = err == EVRSettingsError.None;
            err = EVRSettingsError.None;
            a.color = settings.GetInt32(key, "chromaKeyColor", ref err); a.hadColor = err == EVRSettingsError.None;
            EditorPrefs.SetString(k_AppliedPref, JsonUtility.ToJson(a)); // so a crash can still be undone next time

            err = EVRSettingsError.None;
            settings.SetInt32(key, "chromaKeyMode", k_ModeKeyContent, ref err);
            var err2 = EVRSettingsError.None;
            settings.SetInt32(key, "chromaKeyColor", k_ColorMagenta, ref err2);
            m_Applied = a;
            if (err != EVRSettingsError.None || err2 != EVRSettingsError.None)
                VRLog.Warn($"Passthrough portals: setting the chroma key for {key} failed ({err}, {err2})");
            else
                VRLog.Info($"Passthrough portals on: SteamVR chroma key for {key} set to Key Content, magenta (was {(a.hadMode ? a.mode.ToString() : "default")}/{(a.hadColor ? a.color.ToString() : "default")})");
        }

        void RestoreSettings()
        {
            if (m_Applied == null) return;
            Restore(m_Applied);
            m_Applied = null;
            EditorPrefs.DeleteKey(k_AppliedPref);
        }

        static void Restore(Applied a)
        {
            var settings = OpenVR.Settings;
            if (settings == null) return;
            var err = EVRSettingsError.None;
            if (a.hadMode) settings.SetInt32(a.appKey, "chromaKeyMode", a.mode, ref err);
            else settings.RemoveKeyInSection(a.appKey, "chromaKeyMode", ref err);
            err = EVRSettingsError.None;
            if (a.hadColor) settings.SetInt32(a.appKey, "chromaKeyColor", a.color, ref err);
            else settings.RemoveKeyInSection(a.appKey, "chromaKeyColor", ref err);
            VRLog.Info($"Passthrough portals off: SteamVR chroma key for {a.appKey} put back");
        }

        /// <summary>Settings a previous session changed but couldn't put back (Unity crashed).</summary>
        static void RestoreLeftoverSettings()
        {
            string json = EditorPrefs.GetString(k_AppliedPref, "");
            if (string.IsNullOrEmpty(json)) return;
            try { Restore(JsonUtility.FromJson<Applied>(json)); }
            catch (Exception e) { VRLog.Warn($"Could not put back the chroma key settings: {e.Message}"); }
            EditorPrefs.DeleteKey(k_AppliedPref);
        }
    }
}
