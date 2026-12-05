using System;
using System.Collections.Generic;
using UnityEngine;

namespace MystaCloud.VREditor
{
    /// <summary>
    /// Fly (left stick, along the left controller), snap turn (right stick X) and teleport
    /// (right stick forward to aim, release to go). Only moves the hidden rig; never touches the scene.
    /// </summary>
    sealed class VRLocomotion
    {
        const float k_FlySpeed = 3f;          // m/s at full deflection
        const float k_FlyBoost = 4f;
        const float k_StickDeadzone = 0.1f;
        const float k_SnapAngle = 45f;
        const float k_SnapOn = 0.7f, k_SnapOff = 0.3f;
        const float k_TeleportAimOn = 0.6f, k_TeleportRelease = 0.2f;
        const float k_ArcSpeed = 8f, k_Gravity = 9.81f, k_ArcStep = 0.04f;
        const int k_ArcMaxSegments = 60;
        const float k_MinGroundNormalY = 0.7f;

        readonly VRPicking m_Picking;
        readonly Func<Transform, bool> m_IsHeld; // the arc passes through whatever the user is holding
        readonly RaycastHit[] m_Hits = new RaycastHit[32];
        bool m_SnapArmed = true;

        public bool Aiming { get; private set; }
        public bool TargetValid { get; private set; }
        public Vector3 Target { get; private set; }
        public Vector3 TargetNormal { get; private set; } = Vector3.up;
        public readonly List<Vector3> ArcPoints = new List<Vector3>(k_ArcMaxSegments + 1);

        public VRLocomotion(VRPicking picking, Func<Transform, bool> isHeld)
        {
            m_Picking = picking;
            m_IsHeld = isHeld;
        }

        /// <param name="leftStickBusy">/<paramref name="rightStickBusy"/>: the stick is rotating a held object.</param>
        public void Update(float dt, VRInput input, VRCameraRig rig, bool leftStickBusy, bool rightStickBusy)
        {
            if (!leftStickBusy) Fly(dt, input, rig);
            if (rightStickBusy)
            {
                CancelTeleport();
                return;
            }
            SnapTurn(input, rig);
            Teleport(input, rig);
        }

        void CancelTeleport()
        {
            Aiming = false;
            TargetValid = false;
            ArcPoints.Clear();
            m_SnapArmed = false; // don't turn when the stick is let go mid-deflection
        }

        void Fly(float dt, VRInput input, VRCameraRig rig)
        {
            var left = input.Hands[(int)Hand.Left];
            float mag = input.Fly.magnitude;
            if (!left.PoseValid || mag < k_StickDeadzone) return;

            Matrix4x4 world = rig.TrackingToWorld(left.TrackingPose);
            Vector3 forward = ((Vector3)world.GetColumn(2)).normalized;
            Vector3 right = ((Vector3)world.GetColumn(0)).normalized;
            Vector3 dir = (forward * input.Fly.y + right * input.Fly.x) / Mathf.Max(mag, 1e-4f);

            float speed = k_FlySpeed * Mathf.Min(1f, mag * mag) * (input.FlyBoost ? k_FlyBoost : 1f);
            rig.Translate(dir * speed * dt);
        }

        void SnapTurn(VRInput input, VRCameraRig rig)
        {
            if (Aiming) return; // right stick is busy teleporting
            float x = input.TeleportTurn.x;
            if (m_SnapArmed && Mathf.Abs(x) > k_SnapOn && Mathf.Abs(x) > Mathf.Abs(input.TeleportTurn.y))
            {
                rig.RotateAroundHead(Mathf.Sign(x) * k_SnapAngle);
                m_SnapArmed = false;
            }
            else if (Mathf.Abs(x) < k_SnapOff)
            {
                m_SnapArmed = true;
            }
        }

        void Teleport(VRInput input, VRCameraRig rig)
        {
            float y = input.TeleportTurn.y;
            var right = input.Hands[(int)Hand.Right];

            if (!Aiming)
            {
                if (y > k_TeleportAimOn && right.PoseValid) Aiming = true;
                else return;
            }

            if (right.PoseValid) ComputeArc(rig.TrackingToWorld(right.TrackingPose));

            if (y < k_TeleportRelease)
            {
                if (TargetValid)
                {
                    rig.TeleportHeadTo(Target);
                    input.Pulse(Hand.Right);
                }
                Aiming = false;
                TargetValid = false;
                ArcPoints.Clear();
            }
        }

        void ComputeArc(Matrix4x4 controllerWorld)
        {
            ComputePhysicsArc(controllerWorld);

            // A mesh without a collider may be in the way first.
            if (!m_Picking.PathHitsColliderlessMesh(ArcPoints, m_IsHeld, out int start, out var mesh)) return;
            ArcPoints.RemoveRange(start + 1, ArcPoints.Count - start - 1);
            ArcPoints.Add(mesh.Point);
            SetTarget(mesh.Point, mesh.Normal);
        }

        bool RaycastSegment(Vector3 from, Vector3 segment, out RaycastHit best)
        {
            best = default;
            bool any = false;
            int n = Physics.RaycastNonAlloc(from, segment.normalized, m_Hits, segment.magnitude, ~0, QueryTriggerInteraction.Ignore);
            for (int i = 0; i < n; i++)
            {
                if ((any && m_Hits[i].distance >= best.distance) || m_IsHeld(m_Hits[i].collider.transform)) continue;
                best = m_Hits[i];
                any = true;
            }
            return any;
        }

        void ComputePhysicsArc(Matrix4x4 controllerWorld)
        {
            ArcPoints.Clear();
            TargetValid = false;

            Vector3 p = controllerWorld.GetColumn(3);
            Vector3 v = ((Vector3)controllerWorld.GetColumn(2)).normalized * k_ArcSpeed;
            ArcPoints.Add(p);
            Physics.SyncTransforms(); // edit-mode colliders may be out of sync with transforms

            for (int i = 0; i < k_ArcMaxSegments; i++)
            {
                Vector3 next = p + v * k_ArcStep + 0.5f * k_Gravity * k_ArcStep * k_ArcStep * Vector3.down;
                v += k_Gravity * k_ArcStep * Vector3.down;
                Vector3 seg = next - p;

                if (RaycastSegment(p, seg, out var hit))
                {
                    ArcPoints.Add(hit.point);
                    SetTarget(hit.point, hit.normal);
                    return;
                }
                // Ground plane fallback (y = 0) for scenes without colliders underfoot.
                if (p.y >= 0f && next.y < 0f)
                {
                    Vector3 g = Vector3.Lerp(p, next, p.y / (p.y - next.y));
                    ArcPoints.Add(g);
                    SetTarget(g, Vector3.up);
                    return;
                }
                ArcPoints.Add(next);
                p = next;
            }
        }

        void SetTarget(Vector3 point, Vector3 normal)
        {
            Target = point;
            TargetNormal = normal;
            TargetValid = normal.y > k_MinGroundNormalY;
        }
    }
}
