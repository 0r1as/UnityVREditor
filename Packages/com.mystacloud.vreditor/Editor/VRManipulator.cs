using System;
using System.Collections.Generic;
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
        const float k_ReachGain = 2.5f;        // far objects: distance ~ (arm reach ratio)^2.5, so arm 60 -> 30 cm brings 10 m to under 2 m
        const float k_GainStart = 0.5f, k_GainFull = 2f; // hand-to-object distance where the gain starts / is full
        const float k_PushPullRate = 1.6f;     // full stick: distance x e^1.6 (about 5x) per second
        const float k_MinPullDistance = 0.05f; // pulled in no closer than this to the hand
        const float k_RotateStep = 15f;        // snap grid, counted from the rotation when the trigger went down
        const float k_FineSpeed = 45f;         // degrees/s at full stick, stick clicked in
        const float k_FineDeadzone = 0.1f;
        const float k_StepOn = 0.7f, k_StepOff = 0.3f;
        const float k_StepRepeatDelay = 0.4f, k_StepRepeatInterval = 0.2f; // holding the stick keeps stepping
        const float k_NudgeSpeed = 0.3f;       // m/s at full stick while holding the right trigger (squared curve)
        const float k_NudgeBoost = 5f;         // stick clicked in
        const float k_NudgeDeadzone = 0.12f;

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
        float m_LastReach = -1f;     // one hand: last head-to-hand distance, for the reach gain
        Vector3 m_PivotWorld;        // grabbed point while rotating (moves with the object)

        // Snapping (Tools panel), one hand: the poses when this hand took over, in world space.
        TargetPose[] m_StartWorld;
        Vector3 m_StartPivotWorld;
        Quaternion m_StartHandRot;
        bool m_SnapHitValid;
        PickHit m_SnapHit;

        /// <summary>Surface snap is putting the held objects on this surface (for drawing).</summary>
        public bool TryGetSnapHit(out PickHit hit)
        {
            hit = m_SnapHit;
            return Holding && m_SnapHitValid;
        }

        // Fine move: right trigger held (not holding anything); right stick moves horizontally, left stick up/down.
        bool m_NudgeArmed;           // right trigger is held and something is selected
        bool m_Nudged;               // the sticks moved it during this hold (then the release doesn't select)
        bool m_PendingSelect;        // the press was on the selection or on nothing: select/climb on release unless moved
        GameObject m_PendingHit;
        Transform[] m_NudgeTargets;
        int m_NudgeGroup;

        public bool Holding => m_Targets != null;

        /// <summary>Right trigger held to fine-move the selection: both sticks belong to the manipulator.</summary>
        public bool Nudging => m_NudgeArmed;

        public VRManipulator(VRPicking picking)
        {
            m_Picking = picking;
            Undo.undoRedoPerformed += OnUndoRedo;
        }

        public void Dispose()
        {
            EndNudge();
            EndGrab();
            Undo.undoRedoPerformed -= OnUndoRedo;
        }

        /// <summary>True while this hand's stick rotates a held object (locomotion must leave it alone).</summary>
        public bool UsesStick(VRInput input, Hand hand)
        {
            int h = (int)hand;
            if (m_NudgeArmed) return true;
            return Holding && m_Gripping[h] && !m_Gripping[1 - h] && input.Hands[h].Select.Held;
        }

        /// <summary>Holding with this hand only: its stick pushes/pulls (or, with the trigger, turns) what it holds.</summary>
        public bool StickBusy(VRInput input, Hand hand)
        {
            int h = (int)hand;
            return UsesStick(input, hand) || (Holding && m_Gripping[h] && !m_Gripping[1 - h]);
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
                    if (input.Hands[h].Select.Pressed)
                    {
                        if (h == (int)Hand.Right) PressRightTrigger();
                        else Select(h);
                    }
                    if (input.Hands[h].Grab.Pressed)
                    {
                        EndNudge();
                        if (BeginGrab(h))
                        {
                            input.Pulse((Hand)h, 0.03f, 0.4f);
                            break;
                        }
                    }
                }
                UpdateNudge(dt, input, rig);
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
            SelectHit(m_Hover[hand].Object);
        }

        void SelectHit(GameObject go)
        {
            Undo.IncrementCurrentGroup();
            if (go == null) { Selection.activeGameObject = null; return; }

            // Trigger again on what's selected (or something inside it) climbs one level. Past the top of
            // the hierarchy it goes to the exact part you point at, and from there back to the best guess.
            var target = SelectionTarget(go);
            var active = Selection.activeGameObject;
            if (active != null && Selection.objects.Length == 1 && target.transform.IsChildOf(active.transform))
            {
                var parent = active.transform.parent;
                Selection.activeGameObject = parent != null ? parent.gameObject : go;
                VRLog.Info($"Select: {PathOf(go.transform)} -> up to {Selection.activeGameObject.name}");
                return;
            }
            Selection.activeGameObject = target;
            VRLog.Info($"Select: {PathOf(go.transform)} -> {target.name}");
        }

        // --- Fine move with the sticks (right trigger held)

        /// <summary>
        /// Right trigger down: pointing at something new selects it straight away (so you can fine-move it
        /// while still holding). On the selection or on nothing, the usual select/climb/deselect waits for
        /// the release, and is skipped if the sticks moved the selection in between.
        /// </summary>
        void PressRightTrigger()
        {
            int h = (int)Hand.Right;
            m_Picking.Raycast(HandRay(h), k_MaxDistance, out m_Hover[h]);
            var go = m_Hover[h].Object;
            m_PendingSelect = false;
            if (go != null && !IsInSelection(go)) SelectHit(go);
            else
            {
                m_PendingSelect = true;
                m_PendingHit = go;
            }
            m_Nudged = false;
            m_NudgeArmed = Selection.GetTransforms(SelectionMode.TopLevel | SelectionMode.Editable).Length > 0;
        }

        void UpdateNudge(float dt, VRInput input, VRCameraRig rig)
        {
            var trigger = input.Hands[(int)Hand.Right].Select;
            if (!trigger.Held)
            {
                bool select = m_PendingSelect && !m_Nudged;
                var hit = m_PendingHit;
                EndNudge();
                if (select) SelectHit(hit);
                return;
            }
            if (!m_NudgeArmed) return;

            Vector2 right = Curve(input.TeleportTurn), left = Curve(input.Fly);
            if (right == Vector2.zero && left.y == 0f) return;

            if (m_NudgeTargets == null)
            {
                m_NudgeTargets = Selection.GetTransforms(SelectionMode.TopLevel | SelectionMode.Editable)
                    .Where(t => t.gameObject.scene.IsValid()).ToArray();
                if (m_NudgeTargets.Length == 0) { m_NudgeArmed = false; m_NudgeTargets = null; return; }
                Undo.IncrementCurrentGroup();
                m_NudgeGroup = Undo.GetCurrentGroup();
                Undo.SetCurrentGroupName(m_NudgeTargets.Length == 1 ? $"VR Nudge {m_NudgeTargets[0].name}" : $"VR Nudge {m_NudgeTargets.Length} Objects");
                m_Nudged = true;
                input.Pulse(Hand.Right, 0.02f, 0.3f);
            }

            // Forward is where you face, snapped to the nearest world axis, so one push changes one coordinate.
            float yaw = Mathf.Round(rig.HeadYaw / 90f) * 90f;
            Vector3 forward = Quaternion.Euler(0f, yaw, 0f) * Vector3.forward;
            Vector3 sideways = Quaternion.Euler(0f, yaw, 0f) * Vector3.right;
            bool boost = input.Hands[0].StickClick.Held || input.Hands[1].StickClick.Held;
            float speed = k_NudgeSpeed * (boost ? k_NudgeBoost : 1f) * dt;
            Vector3 delta = (forward * right.y + sideways * right.x + Vector3.up * left.y) * speed;

            Undo.RecordObjects(m_NudgeTargets, Undo.GetCurrentGroupName());
            foreach (var t in m_NudgeTargets)
                if (t != null) t.position += delta;
        }

        /// <summary>Deadzone, then squared, so small pushes are very slow.</summary>
        static Vector2 Curve(Vector2 stick)
        {
            float m = stick.magnitude;
            if (m < k_NudgeDeadzone) return Vector2.zero;
            float t = Mathf.Clamp01((m - k_NudgeDeadzone) / (1f - k_NudgeDeadzone));
            return stick / m * (t * t);
        }

        /// <summary>Ends a fine move (one undo step) and forgets the pending select.</summary>
        void EndNudge()
        {
            if (m_NudgeTargets != null)
            {
                Undo.FlushUndoRecordObjects();
                Undo.CollapseUndoOperations(m_NudgeGroup);
                Undo.IncrementCurrentGroup();
            }
            m_NudgeTargets = null;
            m_NudgeArmed = false;
            m_PendingSelect = false;
            m_PendingHit = null;
        }

        // --- What "the object" is when you point at a part of something

        const float k_PrefabReach = 3f; // tighter for prefabs: whole level sections are often prefabs too
        const int k_PrefabMaxMeshes = 32; // a prop, not a level section
        const float k_OwnerReach = 8f;  // a parent that does something counts if it's at most this much bigger than the hit
        const float k_GroupGrowth = 2f; // climb into a parent while it's at most this much bigger than what we have so far
        const double k_TargetCacheSeconds = 1.0;

        static readonly Dictionary<Type, bool> s_SelectionBase = new Dictionary<Type, bool>();
        static readonly Dictionary<Transform, float> s_SizeCache = new Dictionary<Transform, float>();
        static readonly Dictionary<Transform, int> s_MeshCountCache = new Dictionary<Transform, int>();
        static GameObject s_CachedHit, s_CachedTarget;
        static double s_CacheTime = double.MinValue;

        static VRManipulator()
        {
            EditorApplication.hierarchyChanged += ClearTargetCache;
            Undo.undoRedoPerformed += ClearTargetCache;
        }

        static void ClearTargetCache()
        {
            s_CachedHit = null;
            s_SizeCache.Clear();
            s_MeshCountCache.Clear();
        }

        /// <summary>
        /// The best guess at the object you mean when you point at <paramref name="hit"/>. Walking up from
        /// the hit:
        ///  1. a LOD group or a [SelectionBase] object above it wins (the author said what the object is);
        ///  2. otherwise the highest parent that "does something" (a script, collider, light, rigidbody...,
        ///     or a prefab instance) and is at most <see cref="k_OwnerReach"/>x the hit's size (prefabs:
        ///     <see cref="k_PrefabReach"/>x and few meshes). Empty
        ///     folders inside the object are passed through; whole-level prefabs and managers are too big
        ///     to count (e.g. Floor 1/Breakables/CrystalBarrier/BreakableBarrier/CrystalPowerUP gives
        ///     CrystalBarrier, not the Floor 1 prefab);
        ///  3. if nothing above does anything (plain meshes), climb plain parents with more than one child while each is at most
        ///     <see cref="k_GroupGrowth"/>x bigger (a hand-built crate made of a lid and sides).
        /// </summary>
        public static GameObject SelectionTarget(GameObject hit)
        {
            double now = EditorApplication.timeSinceStartup;
            if (hit == s_CachedHit && s_CachedTarget != null && now - s_CacheTime < k_TargetCacheSeconds) return s_CachedTarget;
            if (now - s_CacheTime >= k_TargetCacheSeconds) { s_SizeCache.Clear(); s_MeshCountCache.Clear(); } // objects move; re-measure now and then

            var result = FindTarget(hit);
            s_CachedHit = hit;
            s_CachedTarget = result;
            s_CacheTime = now;
            return result;
        }

        static GameObject FindTarget(GameObject hit)
        {
            for (var t = hit.transform; t != null; t = t.parent)
                if (t.TryGetComponent<LODGroup>(out _) || HasSelectionBase(t)) return t.gameObject;

            // 2. The highest nearby parent that does something.
            float hitSize = Size(hit.transform);
            float reach = hitSize > 0f ? hitSize * k_OwnerReach : float.MaxValue;
            Transform owner = null;
            for (var t = hit.transform.parent; t != null; t = t.parent)
            {
                if (hitSize > 0f && Size(t) > reach) break;
                if (HasBehaviour(t) || (IsPrefabRoot(t) && Size(t) <= hitSize * k_PrefabReach && MeshCount(t) <= k_PrefabMaxMeshes)) owner = t;
            }
            if (owner != null) return owner.gameObject;
            if (HasBehaviour(hit.transform) || IsPrefabRoot(hit.transform)) return hit;

            // 3. Plain meshes: climb while it's still the same size of thing.
            var current = hit.transform;
            while (current.parent != null && current.parent.childCount > 1 && !HasBehaviour(current.parent) && !IsPrefabRoot(current.parent) && IsSameThing(current, current.parent))
                current = current.parent;
            return current.gameObject;
        }

        static bool IsPrefabRoot(Transform t) => PrefabUtility.IsAnyPrefabInstanceRoot(t.gameObject);

        /// <summary>Has a component beyond its transform and mesh: a script, collider, light, rigidbody...</summary>
        static bool HasBehaviour(Transform t)
        {
            foreach (var c in t.GetComponents<Component>())
            {
                if (c == null) return true; // missing script: still a script
                if (c is Transform || c is MeshFilter || c is MeshRenderer || c is SkinnedMeshRenderer) continue;
                return true;
            }
            return false;
        }

        /// <summary>Whether <paramref name="parent"/> is still the same thing as <paramref name="current"/>, just with more parts.</summary>
        static bool IsSameThing(Transform current, Transform parent)
        {
            float part = Size(current), whole = Size(parent);
            if (part <= 0f) return true;   // nothing visible yet (an empty pivot): keep climbing
            return whole <= part * k_GroupGrowth;
        }

        /// <summary>For the log: the path from the scene root to <paramref name="t"/>.</summary>
        static string PathOf(Transform t) => t.parent == null ? t.name : PathOf(t.parent) + "/" + t.name;

        static int MeshCount(Transform t)
        {
            if (!s_MeshCountCache.TryGetValue(t, out int n))
                s_MeshCountCache[t] = n = t.GetComponentsInChildren<MeshRenderer>().Length + t.GetComponentsInChildren<SkinnedMeshRenderer>().Length;
            return n;
        }

        /// <summary>Diagonal of the world bounds of everything rendered under <paramref name="t"/> (0 if nothing).</summary>
        static float Size(Transform t)
        {
            if (s_SizeCache.TryGetValue(t, out float size)) return size;
            bool any = false;
            var bounds = new Bounds();
            foreach (var r in t.GetComponentsInChildren<Renderer>())
            {
                if (!r.enabled || r is ParticleSystemRenderer || r is TrailRenderer || r is LineRenderer) continue;
                if (!any) { bounds = r.bounds; any = true; }
                else bounds.Encapsulate(r.bounds);
            }
            size = any ? bounds.size.magnitude : 0f;
            s_SizeCache[t] = size;
            return size;
        }

        static bool HasSelectionBase(Transform t)
        {
            foreach (var c in t.GetComponents<MonoBehaviour>())
            {
                if (c == null) continue;
                var type = c.GetType();
                if (!s_SelectionBase.TryGetValue(type, out bool marked))
                    s_SelectionBase[type] = marked = Attribute.IsDefined(type, typeof(SelectionBaseAttribute), true);
                if (marked) return true;
            }
            return false;
        }

        /// <summary>The object or one of its parents is selected (a grip there grabs the selection).</summary>
        public static bool IsInSelection(GameObject go)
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
            m_LastReach = -1f;
            var inverse = Quaternion.Inverse(m_HandRot[hand]);
            m_Pivot = inverse * (pivotWorld - m_HandPos[hand]);
            m_StartPivotWorld = pivotWorld;
            m_StartHandRot = m_HandRot[hand];
            m_StartWorld = m_Targets.Select(t => t == null ? default : new TargetPose { Position = t.position, Rotation = t.rotation, Scale = t.localScale }).ToArray();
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
            m_SnapHitValid = false; // set again below if surface snap places them this frame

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
                PushPull(dt, hand == 0 ? input.Fly : input.TeleportTurn);
                ReachGain(hand, rig.HeadWorldPosition);
                if (!MoveSnapped(hand))
                    for (int i = 0; i < m_Targets.Length; i++)
                        m_Targets[i].SetPositionAndRotation(m_HandPos[hand] + m_HandRot[hand] * m_Start[i].Position, m_HandRot[hand] * m_Start[i].Rotation);
            }

            foreach (var t in m_Targets)
                if (PrefabUtility.IsPartOfPrefabInstance(t))
                    PrefabUtility.RecordPrefabInstancePropertyModifications(t);
        }

        /// <summary>
        /// One hand: that hand's stick forward pushes what it holds away along the line from the hand to the grabbed
        /// point, back pulls it in. Proportional to the distance, so it feels the same near and far.
        /// </summary>
        void PushPull(float dt, Vector2 stick)
        {
            Vector2 c = Curve(stick);
            if (c.y == 0f || Mathf.Abs(stick.y) < Mathf.Abs(stick.x)) return;
            float dist = m_Pivot.magnitude;
            if (dist < 1e-4f) return;
            float next = Mathf.Clamp(dist * Mathf.Exp(c.y * k_PushPullRate * dt), k_MinPullDistance, k_MaxDistance);
            Vector3 shift = m_Pivot * (next / dist - 1f); // hand-local
            m_Pivot += shift;
            for (int i = 0; i < m_Start.Length; i++) m_Start[i].Position += shift;
        }

        /// <summary>
        /// Pulling the controller in towards you (or out) brings a far object proportionally closer (or farther):
        /// the distance from the hand to the grabbed point scales with the change in arm reach, to the power
        /// <see cref="k_ReachGain"/>. Objects within <see cref="k_GainStart"/> of the hand move 1:1 as before; the
        /// gain fades in up to <see cref="k_GainFull"/>.
        /// </summary>
        void ReachGain(int hand, Vector3 head)
        {
            float reach = Vector3.Distance(head, m_HandPos[hand]);
            float last = m_LastReach;
            m_LastReach = reach;
            if (last <= 0.05f || reach <= 0.05f) return;
            float dist = m_Pivot.magnitude;
            float power = k_ReachGain * Mathf.Clamp01((dist - k_GainStart) / (k_GainFull - k_GainStart));
            if (power <= 0f) return;
            float next = Mathf.Clamp(dist * Mathf.Pow(reach / last, power), k_GainStart, k_MaxDistance);
            if (next >= dist && dist <= k_GainStart) return;
            Vector3 shift = m_Pivot * (next / dist - 1f); // hand-local
            m_Pivot += shift;
            for (int i = 0; i < m_Start.Length; i++) m_Start[i].Position += shift;
        }

        // --- Snapping (Tools panel): one hand only; scaling with two hands and turning with the stick are as usual.

        /// <summary>
        /// Moves the held objects with <paramref name="hand"/>, snapped as the Tools panel says. Rotation snap:
        /// the turn since the grab, in steps per axis. Surface snap: they rest on what the hand points at (their
        /// bounds touching it), optionally turned upright on it. Grid snap: positions on the grid (on a surface,
        /// along it). Returns false if nothing is snapped (move them as usual).
        /// </summary>
        bool MoveSnapped(int hand)
        {
            m_SnapHitValid = false;
            bool surface = VRToolSettings.SurfaceSnap, grid = VRToolSettings.GridSnap, rotation = VRToolSettings.RotationSnap;
            if (!surface && !grid && !rotation) return false;
            if (m_StartWorld == null || m_StartWorld.Length != m_Targets.Length) return false;

            // The turn since the grab (about the grabbed point), snapped per axis.
            Quaternion turn = m_HandRot[hand] * Quaternion.Inverse(m_StartHandRot);
            if (surface)
            {
                // Sliding along surfaces: only the hand's turn about the vertical counts. Tilting the controller up to
                // point farther away would otherwise tip the object over as it goes.
                Vector3 from = Vector3.ProjectOnPlane(m_StartHandRot * Vector3.forward, Vector3.up);
                Vector3 to = Vector3.ProjectOnPlane(m_HandRot[hand] * Vector3.forward, Vector3.up);
                float yaw = from.sqrMagnitude > 1e-6f && to.sqrMagnitude > 1e-6f ? Vector3.SignedAngle(from, to, Vector3.up) : 0f;
                if (rotation) yaw = Mathf.Round(yaw / VRToolSettings.RotationStep) * VRToolSettings.RotationStep;
                turn = Quaternion.AngleAxis(yaw, Vector3.up);
            }
            else if (rotation) turn = SnapEuler(turn, VRToolSettings.RotationStep);
            Vector3 pivot = m_HandPos[hand] + m_HandRot[hand] * m_Pivot;
            for (int i = 0; i < m_Targets.Length; i++)
                m_Targets[i].SetPositionAndRotation(pivot + turn * (m_StartWorld[i].Position - m_StartPivotWorld), turn * m_StartWorld[i].Rotation);

            if (surface && m_Picking.Raycast(HandRay(hand), k_MaxDistance, out var hit, t => IsHeld(t)))
            {
                m_SnapHit = hit;
                m_SnapHitValid = true;
                Vector3 n = hit.Normal.sqrMagnitude > 1e-6f ? hit.Normal.normalized : Vector3.up;
                if (VRToolSettings.AlignToSurface)
                {
                    // Upright on the surface: the first object's up turns onto the normal.
                    var align = Quaternion.FromToRotation(m_Targets[0].up, n);
                    Vector3 c = TargetsCenter();
                    foreach (var t in m_Targets) t.SetPositionAndRotation(c + align * (t.position - c), align * t.rotation);
                }
                Vector3 point = hit.Point;
                if (grid) point = SnapAlong(point, n, VRToolSettings.GridSize);
                // Bounds centre over the point, lowest corner (along the normal) on the surface.
                Vector3 centre = TargetsCenter();
                float lowest = float.MaxValue;
                foreach (var t in m_Targets)
                {
                    if (!m_Picking.TryGetLocalBounds(t.gameObject, out var b)) { lowest = Mathf.Min(lowest, Vector3.Dot(t.position, n)); continue; }
                    var m = t.localToWorldMatrix;
                    for (int c = 0; c < 8; c++) lowest = Mathf.Min(lowest, Vector3.Dot(m.MultiplyPoint3x4(VRPicking.Corner(b, c)), n));
                }
                Vector3 lateral = (point - centre) - n * Vector3.Dot(point - centre, n);
                Vector3 delta = lateral + n * (Vector3.Dot(point, n) - lowest);
                foreach (var t in m_Targets) t.position += delta;
                return true;
            }

            if (grid)
            {
                // The first object's pivot on the grid; the others keep their offsets.
                float size = VRToolSettings.GridSize;
                Vector3 p = m_Targets[0].position;
                Vector3 delta = new Vector3(Mathf.Round(p.x / size) * size, Mathf.Round(p.y / size) * size, Mathf.Round(p.z / size) * size) - p;
                foreach (var t in m_Targets) t.position += delta;
            }
            return true;
        }

        static Quaternion SnapEuler(Quaternion q, float step)
        {
            Vector3 e = q.eulerAngles;
            return Quaternion.Euler(Mathf.Round(e.x / step) * step, Mathf.Round(e.y / step) * step, Mathf.Round(e.z / step) * step);
        }

        /// <summary>Grid snap along a surface: the axis closest to the normal is left alone.</summary>
        static Vector3 SnapAlong(Vector3 p, Vector3 normal, float size)
        {
            Vector3 a = new Vector3(Mathf.Abs(normal.x), Mathf.Abs(normal.y), Mathf.Abs(normal.z));
            int keep = a.x >= a.y && a.x >= a.z ? 0 : a.y >= a.z ? 1 : 2;
            for (int i = 0; i < 3; i++)
                if (i != keep) p[i] = Mathf.Round(p[i] / size) * size;
            return p;
        }

        void RotateInPlace(float dt, Vector2 stick, bool fine, Vector3 head)
        {
            stick.x = -stick.x; // stick right turns the side facing you to the right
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
            m_SnapHitValid = false;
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
            m_NudgeTargets = null; // undone mid-move: stop; the next push starts a new step
            m_NudgeArmed = false;
            m_PendingSelect = false;
        }
    }
}
