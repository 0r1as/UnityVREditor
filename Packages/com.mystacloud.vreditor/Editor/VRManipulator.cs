using System;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace MystaCloud.VREditor
{
    /// <summary>
    /// Point, select (trigger), grab (grip), two-hand scale (both grips), undo/redo (right A/B).
    /// Holding with one hand + that hand's trigger: the object stays put and the hand's stick rotates it.
    /// Every grab is a single undo step.
    /// </summary>
    sealed class VRManipulator : IDisposable
    {
        const float k_MaxDistance = 1000f;
        const float k_MinScale = 0.01f, k_MaxScale = 100f;
        const float k_MinHandDistance = 0.03f;
        const float k_RotateStep = 15f;        // snap grid, counted from the rotation when the trigger went down
        const float k_FineSpeed = 45f;         // degrees/s at full stick, stick clicked in
        const float k_FineDeadzone = 0.1f;
        const float k_StepOn = 0.7f, k_StepOff = 0.3f;
        const float k_StepRepeatDelay = 0.4f, k_StepRepeatInterval = 0.2f; // holding the stick keeps stepping

        struct TargetPose
        {
            public Vector3 Position;
            public Quaternion Rotation;
            public Vector3 Scale;
        }

        readonly VRPicking m_Picking;
        readonly PickHit[] m_Hover = new PickHit[2];
        readonly Vector3[] m_HandPos = new Vector3[2];
        readonly Quaternion[] m_HandRot = { Quaternion.identity, Quaternion.identity };
        readonly bool[] m_Gripping = new bool[2];

        Transform[] m_Targets;       // null when nothing is held
        TargetPose[] m_Start;        // one hand: relative to the hand; two hands: world
        Vector3 m_Pivot;             // point first grabbed; one hand: relative to the hand, two hands: world
        Vector3 m_StartMid, m_LastAxis;
        float m_StartHandDistance;
        Quaternion m_TwoHandRotation;
        int m_UndoGroup;
        string m_UndoName;
        int m_HoverHand;
        bool m_StepFeedback;         // a step happened this frame: tick the controller
        bool m_Rotating;             // trigger held while holding with one hand
        float m_StepTimer = -1f;     // < 0: stick centred, next push steps at once
        float m_YawFromStart, m_PitchFromStart; // degrees turned since rotating started
        Vector3 m_PivotWorld;        // grabbed point while rotating (moves with the object)

        public bool Holding => m_Targets != null;

        public VRManipulator(VRPicking picking)
        {
            m_Picking = picking;
            Undo.undoRedoPerformed += OnUndoRedo;
        }

        public void Dispose()
        {
            EndGrab();
            Undo.undoRedoPerformed -= OnUndoRedo;
        }

        /// <summary>True while this hand's stick rotates a held object (locomotion must leave it alone).</summary>
        public bool UsesStick(VRInput input, Hand hand)
        {
            int h = (int)hand;
            return Holding && m_Gripping[h] && !m_Gripping[1 - h] && input.Hands[h].Select.Held;
        }

        public bool IsHeld(Transform t)
        {
            if (!Holding) return false;
            foreach (var target in m_Targets)
                if (target != null && t.IsChildOf(target)) return true;
            return false;
        }

        public bool TryGetHover(Hand hand, out PickHit hit)
        {
            hit = m_Hover[(int)hand];
            return hit.Object != null;
        }

        public void Update(float dt, VRInput input, VRCameraRig rig, bool[] handBusy)
        {
            for (int h = 0; h < 2; h++)
            {
                if (!input.Hands[h].PoseValid) continue; // keep the last pose through short tracking losses
                var world = rig.TrackingToWorld(input.Hands[h].TrackingPose);
                m_HandPos[h] = world.GetColumn(3);
                m_HandRot[h] = VRCameraRig.RotationOf(world);
            }

            if (!Holding)
            {
                UpdateHover(input, handBusy);
                if (input.Undo.Pressed) { Undo.PerformUndo(); return; }
                if (input.Redo.Pressed) { Undo.PerformRedo(); return; }

                for (int h = 0; h < 2; h++)
                {
                    if (!input.Hands[h].PoseValid || handBusy[h]) continue;
                    if (input.Hands[h].Select.Pressed) Select(h);
                    if (input.Hands[h].Grab.Pressed && BeginGrab(h))
                    {
                        input.Pulse((Hand)h, 0.03f, 0.4f);
                        break;
                    }
                }
                return;
            }

            UpdateGrips(input);
            if (!Holding) return;
            UpdateRotateMode(input);
            MoveTargets(dt, input, rig);
        }

        void UpdateRotateMode(VRInput input)
        {
            int hand = m_Gripping[0] ? 0 : 1;
            bool rotate = UsesStick(input, (Hand)hand);
            if (rotate == m_Rotating) return;
            m_Rotating = rotate;
            if (rotate)
            {
                m_PivotWorld = m_HandPos[hand] + m_HandRot[hand] * m_Pivot;
                m_YawFromStart = m_PitchFromStart = 0f;
                m_StepTimer = float.MaxValue; // ignore a stick already pushed when the trigger went down, until it's centred
                input.Pulse((Hand)hand, 0.02f, 0.3f);
            }
            else
            {
                StartOneHand(hand, m_PivotWorld); // follow the hand again from here, without a jump
            }
        }

        // --- Pointing and selecting

        void UpdateHover(VRInput input, bool[] handBusy)
        {
            // One hand per frame halves the cost of ray tests in big scenes.
            m_HoverHand = 1 - m_HoverHand;
            if (input.Hands[m_HoverHand].PoseValid) m_Picking.Raycast(HandRay(m_HoverHand), k_MaxDistance, out m_Hover[m_HoverHand]);
            for (int h = 0; h < 2; h++)
                if (!input.Hands[h].PoseValid || handBusy[h])
                    m_Hover[h] = default;
        }

        Ray HandRay(int hand) => new Ray(m_HandPos[hand], m_HandRot[hand] * Vector3.forward);

        void Select(int hand)
        {
            m_Picking.Raycast(HandRay(hand), k_MaxDistance, out m_Hover[hand]);
            var go = m_Hover[hand].Object;
            Undo.IncrementCurrentGroup();
            Selection.activeGameObject = go != null ? SelectionTarget(go) : null;
        }

        /// <summary>Like the Scene View: the outermost prefab first, then the exact object.</summary>
        public static GameObject SelectionTarget(GameObject hit)
        {
            var root = PrefabUtility.GetOutermostPrefabInstanceRoot(hit);
            return root == null || Selection.Contains(root) ? hit : root;
        }

        static bool IsInSelection(GameObject go)
        {
            for (var t = go.transform; t != null; t = t.parent)
                if (Selection.Contains(t.gameObject)) return true;
            return false;
        }

        // --- Grabbing

        bool BeginGrab(int hand)
        {
            if (!m_Picking.Raycast(HandRay(hand), k_MaxDistance, out var hit)) return false;

            // New group first, so a selection change is part of the same undo step.
            Undo.IncrementCurrentGroup();
            m_UndoGroup = Undo.GetCurrentGroup();
            if (!IsInSelection(hit.Object)) Selection.activeGameObject = SelectionTarget(hit.Object);

            var targets = Selection.GetTransforms(SelectionMode.TopLevel | SelectionMode.Editable)
                .Where(t => t.gameObject.scene.IsValid()).ToArray();
            if (targets.Length == 0) return false; // locked or not editable

            m_Targets = targets;
            m_UndoName = targets.Length == 1 ? $"VR Move {targets[0].name}" : $"VR Move {targets.Length} Objects";
            Undo.SetCurrentGroupName(m_UndoName);
            m_Gripping[0] = m_Gripping[1] = false;
            m_Gripping[hand] = true;
            m_Rotating = false;
            m_Hover[0] = m_Hover[1] = default;
            StartOneHand(hand, hit.Point);
            return true;
        }

        void UpdateGrips(VRInput input)
        {
            bool wasTwoHanded = m_Gripping[0] && m_Gripping[1];
            for (int h = 0; h < 2; h++)
            {
                var grab = input.Hands[h].Grab;
                if (!grab.Held) m_Gripping[h] = false;
                else if (grab.Pressed) m_Gripping[h] = true;
            }
            bool twoHanded = m_Gripping[0] && m_Gripping[1];
            if (m_Rotating && twoHanded && !wasTwoHanded)
            {
                // The object isn't where the first hand's offset says: re-anchor to it before scaling.
                int first = input.Hands[0].Grab.Pressed ? 1 : 0;
                StartOneHand(first, m_PivotWorld);
                m_Rotating = false;
            }

            if (!m_Gripping[0] && !m_Gripping[1])
            {
                EndGrab();
            }
            else if (twoHanded && !wasTwoHanded)
            {
                // The hand that was already holding knows where the grabbed point is now.
                int first = input.Hands[0].Grab.Pressed ? 1 : 0;
                StartTwoHands(m_HandPos[first] + m_HandRot[first] * m_Pivot);
            }
            else if (!twoHanded && wasTwoHanded)
            {
                StartOneHand(m_Gripping[0] ? 0 : 1, TwoHandPivot());
            }
        }

        void StartOneHand(int hand, Vector3 pivotWorld)
        {
            var inverse = Quaternion.Inverse(m_HandRot[hand]);
            m_Pivot = inverse * (pivotWorld - m_HandPos[hand]);
            m_Start = m_Targets.Select(t => t == null ? default : new TargetPose
            {
                Position = inverse * (t.position - m_HandPos[hand]),
                Rotation = inverse * t.rotation,
                Scale = t.localScale,
            }).ToArray();
        }

        void StartTwoHands(Vector3 pivotWorld)
        {
            m_Pivot = pivotWorld;
            m_StartMid = (m_HandPos[0] + m_HandPos[1]) * 0.5f;
            m_LastAxis = m_HandPos[1] - m_HandPos[0];
            m_StartHandDistance = Mathf.Max(m_LastAxis.magnitude, k_MinHandDistance);
            m_TwoHandRotation = Quaternion.identity;
            m_Start = m_Targets.Select(t => t == null ? default : new TargetPose
            {
                Position = t.position - pivotWorld,
                Rotation = t.rotation,
                Scale = t.localScale,
            }).ToArray();
        }

        Vector3 TwoHandPivot() => m_Pivot + (m_HandPos[0] + m_HandPos[1]) * 0.5f - m_StartMid;

        void MoveTargets(float dt, VRInput input, VRCameraRig rig)
        {
            if (m_Targets.Any(t => t == null))
            {
                VRLog.Info("A held object was deleted; letting go");
                EndGrab();
                return;
            }

            Undo.RecordObjects(m_Targets, m_UndoName);

            if (m_Rotating)
            {
                int hand = m_Gripping[0] ? 0 : 1;
                m_StepFeedback = false;
                RotateInPlace(dt, hand == 0 ? input.Fly : input.TeleportTurn, input.Hands[hand].StickClick.Held, rig.HeadWorldPosition);
                if (m_StepFeedback) input.Pulse((Hand)hand, 0.01f, 0.25f);
            }
            else if (m_Gripping[0] && m_Gripping[1])
            {
                Vector3 axis = m_HandPos[1] - m_HandPos[0];
                // Accumulated in small steps, so turning past 180 degrees doesn't flip.
                m_TwoHandRotation = Quaternion.FromToRotation(m_LastAxis, axis) * m_TwoHandRotation;
                m_LastAxis = axis;
                float scale = Mathf.Clamp(Mathf.Max(axis.magnitude, k_MinHandDistance) / m_StartHandDistance, k_MinScale, k_MaxScale);
                Vector3 pivot = TwoHandPivot();
                for (int i = 0; i < m_Targets.Length; i++)
                {
                    m_Targets[i].SetPositionAndRotation(pivot + m_TwoHandRotation * (m_Start[i].Position * scale), m_TwoHandRotation * m_Start[i].Rotation);
                    m_Targets[i].localScale = m_Start[i].Scale * scale;
                }
            }
            else
            {
                int hand = m_Gripping[0] ? 0 : 1;
                for (int i = 0; i < m_Targets.Length; i++)
                    m_Targets[i].SetPositionAndRotation(m_HandPos[hand] + m_HandRot[hand] * m_Start[i].Position, m_HandRot[hand] * m_Start[i].Rotation);
            }

            foreach (var t in m_Targets)
                if (PrefabUtility.IsPartOfPrefabInstance(t))
                    PrefabUtility.RecordPrefabInstancePropertyModifications(t);
        }

        void RotateInPlace(float dt, Vector2 stick, bool fine, Vector3 head)
        {
            if (fine)
            {
                // Smooth; snapping waits for the stick to be centred again afterwards.
                m_StepTimer = float.MaxValue;
                if (stick.magnitude < k_FineDeadzone) return;
                float yawFine = Mathf.Sign(stick.x) * stick.x * stick.x * k_FineSpeed * dt;
                float pitchFine = Mathf.Sign(stick.y) * stick.y * stick.y * k_FineSpeed * dt;
                ApplyRotation(yawFine, pitchFine, head);
                return;
            }

            // Steps to the next multiple of k_RotateStep (from the start rotation) along the stick's
            // main direction, so a fine-tuned angle snaps back onto the grid. Holding it repeats.
            bool x = Mathf.Abs(stick.x) >= Mathf.Abs(stick.y);
            float value = x ? stick.x : stick.y;
            if (Mathf.Abs(value) < k_StepOff) { m_StepTimer = -1f; return; }
            if (m_StepTimer < 0f)
            {
                if (Mathf.Abs(value) < k_StepOn) return;
                m_StepTimer = k_StepRepeatDelay;
            }
            else
            {
                m_StepTimer -= dt;
                if (m_StepTimer > 0f) return;
                m_StepTimer += k_StepRepeatInterval;
            }

            float from = x ? m_YawFromStart : m_PitchFromStart;
            float step = from / k_RotateStep;
            float to = (value > 0f ? Mathf.Floor(step + 1e-3f) + 1f : Mathf.Ceil(step - 1e-3f) - 1f) * k_RotateStep;
            ApplyRotation(x ? to - from : 0f, x ? 0f : to - from, head);
            m_StepFeedback = true;
        }

        void ApplyRotation(float yaw, float pitch, Vector3 head)
        {
            m_YawFromStart += yaw;
            m_PitchFromStart += pitch;
            Vector3 center = TargetsCenter();
            Vector3 toObject = center - head;
            toObject.y = 0f;
            Vector3 right = toObject.sqrMagnitude > 1e-6f ? Vector3.Cross(Vector3.up, toObject).normalized : Vector3.right;
            var delta = Quaternion.AngleAxis(yaw, Vector3.up) * Quaternion.AngleAxis(pitch, right);
            foreach (var t in m_Targets)
                t.SetPositionAndRotation(center + delta * (t.position - center), delta * t.rotation);
            m_PivotWorld = center + delta * (m_PivotWorld - center);
        }

        /// <summary>Middle of the held objects' visible bounds (their pivots if they have none).</summary>
        Vector3 TargetsCenter()
        {
            Vector3 sum = Vector3.zero;
            foreach (var t in m_Targets)
                sum += m_Picking.TryGetLocalBounds(t.gameObject, out var b) ? t.TransformPoint(b.center) : t.position;
            return sum / m_Targets.Length;
        }

        /// <summary>Let go of anything held, finishing its undo step (e.g. before the scene closes).</summary>
        public void Release()
        {
            EndGrab();
            m_Gripping[0] = m_Gripping[1] = false;
            m_Hover[0] = m_Hover[1] = default;
        }

        void EndGrab()
        {
            if (!Holding) return;
            m_Targets = null;
            m_Rotating = false;
            Undo.FlushUndoRecordObjects();
            Undo.CollapseUndoOperations(m_UndoGroup);
            Undo.IncrementCurrentGroup(); // whatever comes next is its own step
        }

        // Undo on the desktop while holding something: let go and leave the result of the undo alone.
        void OnUndoRedo()
        {
            m_Targets = null;
            m_Rotating = false;
            m_Gripping[0] = m_Gripping[1] = false;
        }
    }
}
