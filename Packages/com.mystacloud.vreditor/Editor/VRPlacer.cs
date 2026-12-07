using System;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace MystaCloud.VREditor
{
    /// <summary>
    /// Places a new instance of a prefab or model, chosen in the Project panel. It rests on whatever
    /// the hand's ray points at, facing you; that hand's stick left/right turns it in 15° steps.
    /// Trigger puts it down (one undo step) and selects it; grip cancels.
    /// </summary>
    sealed class VRPlacer : IDisposable
    {
        const float k_MaxDistance = 100f;
        const float k_FreeDistance = 2f;   // pointing at nothing: hold it this far along the ray
        const float k_StepDegrees = 15f;

        readonly VRPicking m_Picking;
        GameObject m_Instance;
        int m_Hand, m_UndoGroup;
        Quaternion m_BaseRotation;
        float m_Yaw, m_BottomOffset;
        bool m_WaitForRelease, m_StickArmed;

        public bool Active => m_Instance != null;
        public bool UsesHand(Hand hand) => Active && (int)hand == m_Hand;

        /// <summary>Where the ray meets the surface it rests on (for drawing), and whether there is one.</summary>
        public Vector3 RayStart { get; private set; }
        public Vector3 Point { get; private set; }
        public Vector3 Normal { get; private set; }
        public bool OnSurface { get; private set; }

        public VRPlacer(VRPicking picking)
        {
            m_Picking = picking;
        }

        public void Dispose() => Cancel();

        public void Begin(GameObject asset, int hand, VRCameraRig rig)
        {
            Cancel();
            if (asset == null || rig == null) return;
            var scene = SceneManager.GetActiveScene();
            if (!scene.IsValid() || !scene.isLoaded) return;

            Undo.IncrementCurrentGroup();
            m_UndoGroup = Undo.GetCurrentGroup();
            var go = PrefabUtility.InstantiatePrefab(asset, scene) as GameObject;
            if (go == null)
            {
                VRLog.Warn($"Could not place {asset.name}");
                return;
            }
            Undo.RegisterCreatedObjectUndo(go, $"VR Place {go.name}");
            Undo.SetCurrentGroupName($"VR Place {go.name}");

            m_Instance = go;
            m_Hand = hand;
            m_BaseRotation = go.transform.rotation;
            m_Yaw = Mathf.Round((rig.HeadYaw + 180f) / k_StepDegrees) * k_StepDegrees; // front faces you
            m_WaitForRelease = true;
            m_StickArmed = false;
            ApplyRotation();
            VRLog.Info($"Placing {go.name}: trigger to put it down, grip to cancel");
        }

        /// <summary>Removes the instance being placed, as if it was never made.</summary>
        public void Cancel()
        {
            if (m_Instance == null) { m_Instance = null; return; }
            var go = m_Instance;
            m_Instance = null;
            Undo.RevertAllDownToGroup(m_UndoGroup);
            if (go != null) Object.DestroyImmediate(go);
        }

        public void Update(VRInput input, VRCameraRig rig)
        {
            if (m_Instance == null)
            {
                m_Instance = null; // destroyed by an undo or a scene change
                return;
            }
            var hand = input.Hands[m_Hand];
            if (!hand.PoseValid) return;

            if (hand.Grab.Pressed)
            {
                Cancel();
                input.Pulse((Hand)m_Hand, 0.02f, 0.3f);
                return;
            }

            // That hand's stick turns it.
            float x = m_Hand == (int)Hand.Left ? input.Fly.x : input.TeleportTurn.x;
            if (Mathf.Abs(x) < 0.3f) m_StickArmed = true;
            else if (m_StickArmed && Mathf.Abs(x) > 0.7f)
            {
                m_StickArmed = false;
                m_Yaw += Mathf.Sign(x) * k_StepDegrees;
                ApplyRotation();
                input.Pulse((Hand)m_Hand, 0.008f, 0.2f);
            }

            Matrix4x4 pose = rig.TrackingToWorld(hand.TrackingPose);
            var ray = new Ray(pose.GetColumn(3), ((Vector3)pose.GetColumn(2)).normalized);
            RayStart = ray.origin;
            var t = m_Instance.transform;
            if (m_Picking.Raycast(ray, k_MaxDistance, out var hit, t))
            {
                OnSurface = true;
                Point = hit.Point;
                Normal = hit.Normal;
                t.position = hit.Point + Vector3.up * m_BottomOffset;
            }
            else
            {
                OnSurface = false;
                Point = ray.GetPoint(k_FreeDistance);
                Normal = Vector3.up;
                t.position = Point;
            }

            // The click on the panel ends with the trigger let go; the next pull puts it down.
            if (!hand.Select.Held) m_WaitForRelease = false;
            else if (!m_WaitForRelease && hand.Select.Pressed) Place(input);
        }

        void ApplyRotation()
        {
            var t = m_Instance.transform;
            t.rotation = Quaternion.Euler(0f, m_Yaw, 0f) * m_BaseRotation;
            // How far the pivot sits above the object's lowest point, so it rests on surfaces.
            bool any = false;
            var bounds = new Bounds();
            foreach (var r in m_Instance.GetComponentsInChildren<Renderer>())
            {
                if (!r.enabled || r is ParticleSystemRenderer) continue;
                if (any) bounds.Encapsulate(r.bounds);
                else { bounds = r.bounds; any = true; }
            }
            m_BottomOffset = any ? t.position.y - bounds.min.y : 0f;
        }

        void Place(VRInput input)
        {
            var go = m_Instance;
            m_Instance = null;
            var t = go.transform;
            Vector3 position = t.position;
            Quaternion rotation = t.rotation;
            Undo.RecordObject(t, Undo.GetCurrentGroupName());
            t.SetPositionAndRotation(position, rotation);
            Undo.CollapseUndoOperations(m_UndoGroup);
            Selection.activeGameObject = go;
            Undo.CollapseUndoOperations(m_UndoGroup); // the selection change too
            Undo.IncrementCurrentGroup();
            input.Pulse((Hand)m_Hand, 0.02f, 0.5f);
        }
    }
}
