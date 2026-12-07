using System;
using UnityEngine;
using Object = UnityEngine.Object;

namespace MystaCloud.VREditor
{
    /// <summary>A request to pick something in the scene by pointing at it (an object field's value).</summary>
    sealed class VRScenePickRequest
    {
        public string Title;
        public Func<GameObject, Object> Resolve; // what pointing at this object gives (null: nothing usable)
        public Action<Object> Commit;
    }

    /// <summary>
    /// Point at an object in the scene and pull the trigger to pick it; grip cancels. The ray is
    /// green over something the field accepts, red otherwise.
    /// </summary>
    sealed class VRScenePicker
    {
        const float k_MaxDistance = 100f;

        readonly VRPicking m_Picking;
        VRScenePickRequest m_Request;
        int m_Hand;
        bool m_WaitForRelease;

        public bool Active => m_Request != null;
        public bool UsesHand(Hand hand) => Active && (int)hand == m_Hand;

        public Vector3 RayStart { get; private set; }
        public Vector3 RayEnd { get; private set; }
        public bool Hit { get; private set; }
        public Object Target { get; private set; }       // what a trigger pull would pick now
        public GameObject TargetObject { get; private set; }

        public VRScenePicker(VRPicking picking)
        {
            m_Picking = picking;
        }

        public void Begin(VRScenePickRequest request, int hand)
        {
            m_Request = request;
            m_Hand = hand;
            m_WaitForRelease = true;
            Target = null;
            TargetObject = null;
            VRLog.Info($"Pick {request.Title}: point at it and pull the trigger, grip to cancel");
        }

        public void Cancel()
        {
            m_Request = null;
            Target = null;
            TargetObject = null;
        }

        public void Update(VRInput input, VRCameraRig rig)
        {
            if (m_Request == null) return;
            var hand = input.Hands[m_Hand];
            if (!hand.PoseValid) return;
            if (hand.Grab.Pressed)
            {
                Cancel();
                input.Pulse((Hand)m_Hand, 0.02f, 0.3f);
                return;
            }

            Matrix4x4 pose = rig.TrackingToWorld(hand.TrackingPose);
            var ray = new Ray(pose.GetColumn(3), ((Vector3)pose.GetColumn(2)).normalized);
            RayStart = ray.origin;
            Hit = m_Picking.Raycast(ray, k_MaxDistance, out var hit);
            RayEnd = Hit ? hit.Point : ray.GetPoint(1f);
            Target = Hit ? m_Request.Resolve(hit.Object) : null;
            TargetObject = Target is Component c ? c.gameObject : Target as GameObject;

            if (!hand.Select.Held) m_WaitForRelease = false;
            else if (!m_WaitForRelease && hand.Select.Pressed)
            {
                if (Target == null) { input.Pulse((Hand)m_Hand, 0.03f, 0.15f); return; } // nothing usable here
                var request = m_Request;
                var picked = Target;
                Cancel();
                try { request.Commit(picked); }
                catch (Exception e) { VRLog.Error($"Setting {request.Title} failed: {e.Message}"); }
                input.Pulse((Hand)m_Hand, 0.02f, 0.5f);
            }
        }
    }
}
