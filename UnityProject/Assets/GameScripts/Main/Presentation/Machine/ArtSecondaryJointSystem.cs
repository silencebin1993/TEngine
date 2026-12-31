// Generic secondary functional joint rig & zero-GC runtime registry (AOT).
// Covers all 13 Bosses, 30 enemy non-locomotion assets, 13 player machine/weapon/module auxiliary joints,
// and optionally building/logistics joints for ArtPreview & standalone world-event formal prefabs.
using System;
using System.Collections.Generic;
using UnityEngine;

namespace BinGames.Presentation
{
    public enum SecondaryJointMotionKind
    {
        None = 0,
        SpinY = 1,
        SpinX = 2,
        ReciprocateY = 3,
        SlideOutward = 4,
        HingeRadial = 5,
        HingePitch = 6,
        SwingYaw = 7,
        SwingPitch = 8,
        ReciprocateX = 9,
        ReciprocateZ = 10,
        PunchDownY = 11,
        SpinZ = 12,
        StaticIntentional = 13,
    }

    /// <summary>
    /// Reusable per-instance secondary joint rig shared by <see cref="ArtSecondaryJointSystem"/> (runtime),
    /// world-event Boss/megastructure prefabs, and <c>ArtPreviewStageController</c> (editor preview).
    /// Writes ONLY <see cref="Transform.localRotation"/> for rotational joints and ONLY <see cref="Transform.localPosition"/>
    /// for positional joints so concurrent drivers (e.g. TurretRigSystem barrel recoil position + rotary barrel spin rotation)
    /// never interfere. Strictly zero GC during <see cref="Update(float, bool)"/>.
    /// </summary>
    public sealed class ArtSecondaryJointRig
    {
        private struct JointSlot
        {
            public Transform Target;
            public SecondaryJointMotionKind Kind;
            public Vector3 BaseLocalPos;
            public Quaternion BaseLocalRot;
            public Vector3 Axis;
            public float Speed;
            public float Amplitude;
            public float Phase;
            public float AngleDeg;
            public float Sign;
            public bool WritesPosition;
            public bool HasExplicitAxis;
        }

        private static readonly List<Transform> ScratchTransforms = new List<Transform>(64);
        private static readonly List<JointSlot> ScratchSlots = new List<JointSlot>(16);

        private JointSlot[] _slots = Array.Empty<JointSlot>();

        public int JointCount => _slots.Length;

        public SecondaryJointMotionKind GetJointKind(int index)
        {
            return index >= 0 && index < _slots.Length ? _slots[index].Kind : SecondaryJointMotionKind.None;
        }

        public Transform GetJointTransform(int index)
        {
            return index >= 0 && index < _slots.Length ? _slots[index].Target : null;
        }

        public Vector3 GetJointAxis(int index)
        {
            return index >= 0 && index < _slots.Length ? _slots[index].Axis : Vector3.zero;
        }

        public bool GetJointWritesPosition(int index)
        {
            return index >= 0 && index < _slots.Length && _slots[index].WritesPosition;
        }

        public bool ContainsTransform(Transform t)
        {
            if (t == null)
            {
                return false;
            }

            for (int i = 0; i < _slots.Length; i++)
            {
                if (ReferenceEquals(_slots[i].Target, t))
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Classifies a <c>j_*</c> joint name into a <see cref="SecondaryJointMotionKind"/>.
        /// Reserved primary locomotion/turret/hexapod joints return <see cref="SecondaryJointMotionKind.None"/>
        /// unless <paramref name="includeBuildingJoints"/> is enabled (used for building/preview mode).
        /// </summary>
        public static SecondaryJointMotionKind ClassifyJointName(
            string jointName,
            bool allowLandingLegJoints = false,
            bool includeBuildingJoints = false,
            bool isBuildingRoot = false)
        {
            if (string.IsNullOrEmpty(jointName)
                || !jointName.StartsWith("j_", StringComparison.OrdinalIgnoreCase))
            {
                return SecondaryJointMotionKind.None;
            }

            // Always exclude 18-joint hexapod IK bones.
            if (jointName.StartsWith("j_leg_", StringComparison.OrdinalIgnoreCase)
                && (ContainsIgnoreCase(jointName, "_hip")
                    || ContainsIgnoreCase(jointName, "_knee")
                    || ContainsIgnoreCase(jointName, "_ankle")))
            {
                return SecondaryJointMotionKind.None;
            }

            if (!includeBuildingJoints)
            {
                // Reserve primary turret, wheel, track, drill, cutter, rotor, thruster, and walking leg joints
                // for their dedicated drivers to prevent cross-driver contention.
                if (string.Equals(jointName, "j_turret_yaw", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(jointName, "j_turret_pitch", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(jointName, "j_gun_pitch", StringComparison.OrdinalIgnoreCase)
                    || jointName.StartsWith("j_barrel_slide", StringComparison.OrdinalIgnoreCase)
                    || jointName.StartsWith("j_wheel", StringComparison.OrdinalIgnoreCase)
                    || jointName.StartsWith("j_track", StringComparison.OrdinalIgnoreCase)
                    || jointName.StartsWith("j_drill", StringComparison.OrdinalIgnoreCase)
                    || jointName.StartsWith("j_cutter", StringComparison.OrdinalIgnoreCase)
                    || jointName.StartsWith("j_rotor", StringComparison.OrdinalIgnoreCase)
                    || jointName.StartsWith("j_thruster", StringComparison.OrdinalIgnoreCase))
                {
                    return SecondaryJointMotionKind.None;
                }

                if (jointName.StartsWith("j_leg_", StringComparison.OrdinalIgnoreCase))
                {
                    return allowLandingLegJoints ? SecondaryJointMotionKind.HingeRadial : SecondaryJointMotionKind.None;
                }
            }
            else
            {
                if (jointName.StartsWith("j_leg_", StringComparison.OrdinalIgnoreCase))
                {
                    return allowLandingLegJoints ? SecondaryJointMotionKind.HingeRadial : SecondaryJointMotionKind.None;
                }
            }

            // 1. Rotary barrels (gatling / repeater) spin rapidly around forward +X axis.
            if (ContainsIgnoreCase(jointName, "barrel") && ContainsIgnoreCase(jointName, "spin"))
            {
                return SecondaryJointMotionKind.SpinX;
            }

            // 2. Dual-axis boss core inner ring spins around orthogonal +X while outer gimbal spins around +Y.
            if (string.Equals(jointName, "j_core_spin", StringComparison.OrdinalIgnoreCase))
            {
                return SecondaryJointMotionKind.SpinX;
            }

            // 3. Crusher rollers spin around local X axis (counter-rotating left/right).
            if (ContainsIgnoreCase(jointName, "roller") && ContainsIgnoreCase(jointName, "spin"))
            {
                return SecondaryJointMotionKind.SpinX;
            }

            // 4. Drills / cutters: vertical (+Y) on buildings, horizontal forward (+X) on vehicles/worms.
            if (ContainsIgnoreCase(jointName, "drill") || ContainsIgnoreCase(jointName, "cutter"))
            {
                return isBuildingRoot ? SecondaryJointMotionKind.SpinY : SecondaryJointMotionKind.SpinX;
            }

            // 5. General continuous vertical spinners (_spin, sprinkler, harmonic, valve, crown, dish, fan, rotor, etc.).
            if (ContainsIgnoreCase(jointName, "_spin")
                || ContainsIgnoreCase(jointName, "spin_")
                || ContainsIgnoreCase(jointName, "sprinkler")
                || ContainsIgnoreCase(jointName, "harmonic")
                || ContainsIgnoreCase(jointName, "valve")
                || ContainsIgnoreCase(jointName, "crown")
                || ContainsIgnoreCase(jointName, "emitter")
                || ContainsIgnoreCase(jointName, "agitator")
                || ContainsIgnoreCase(jointName, "carousel")
                || ContainsIgnoreCase(jointName, "purifier")
                || ContainsIgnoreCase(jointName, "fan")
                || ContainsIgnoreCase(jointName, "rotor")
                || ContainsIgnoreCase(jointName, "turbine")
                || ContainsIgnoreCase(jointName, "radar")
                || ContainsIgnoreCase(jointName, "mixer")
                || ContainsIgnoreCase(jointName, "dish"))
            {
                return SecondaryJointMotionKind.SpinY;
            }

            // 6. Doors (folding doors hinge radially; _slide doors reciprocate vertically; paired blast/shield doors slide apart).
            if (ContainsIgnoreCase(jointName, "door") || ContainsIgnoreCase(jointName, "gate"))
            {
                if (ContainsIgnoreCase(jointName, "_fold"))
                {
                    return SecondaryJointMotionKind.HingeRadial;
                }
                if (ContainsIgnoreCase(jointName, "_slide"))
                {
                    return SecondaryJointMotionKind.ReciprocateY;
                }
                return SecondaryJointMotionKind.SlideOutward;
            }

            // 7. Pistons, lifts, and linear slides reciprocate along local +Y.
            if (ContainsIgnoreCase(jointName, "piston")
                || ContainsIgnoreCase(jointName, "pump")
                || ContainsIgnoreCase(jointName, "_lift")
                || ContainsIgnoreCase(jointName, "_slide")
                || ContainsIgnoreCase(jointName, "press")
                || ContainsIgnoreCase(jointName, "stamp")
                || ContainsIgnoreCase(jointName, "gantry")
                || ContainsIgnoreCase(jointName, "carriage")
                || ContainsIgnoreCase(jointName, "bridge"))
            {
                return SecondaryJointMotionKind.ReciprocateY;
            }

            // 8. Yaw-swinging manipulators, secondary boss turrets, waterjets, prongs, pincers, sprayer booms, gimbals.
            if (ContainsIgnoreCase(jointName, "_yaw")
                || ContainsIgnoreCase(jointName, "waterjet")
                || ContainsIgnoreCase(jointName, "prong")
                || ContainsIgnoreCase(jointName, "claw")
                || (ContainsIgnoreCase(jointName, "clamp") && !ContainsIgnoreCase(jointName, "_pitch"))
                || (ContainsIgnoreCase(jointName, "boom") && !ContainsIgnoreCase(jointName, "_fold")))
            {
                return SecondaryJointMotionKind.SwingYaw;
            }

            // 9. Pitching secondary gun pods and sprayer nozzles.
            if (ContainsIgnoreCase(jointName, "gun") || ContainsIgnoreCase(jointName, "spray"))
            {
                return SecondaryJointMotionKind.SwingPitch;
            }

            // 10. Radial petals, shutters, cowls, wings, fins, hatches, vanes, anchors, jaws, shields, chutes, pylons, towers.
            if (ContainsIgnoreCase(jointName, "petal")
                || ContainsIgnoreCase(jointName, "shutter")
                || ContainsIgnoreCase(jointName, "cowl")
                || ContainsIgnoreCase(jointName, "hatch")
                || ContainsIgnoreCase(jointName, "vane")
                || ContainsIgnoreCase(jointName, "anchor")
                || ContainsIgnoreCase(jointName, "jaw")
                || ContainsIgnoreCase(jointName, "wing")
                || ContainsIgnoreCase(jointName, "fin")
                || ContainsIgnoreCase(jointName, "chute")
                || ContainsIgnoreCase(jointName, "shield")
                || ContainsIgnoreCase(jointName, "pylon")
                || ContainsIgnoreCase(jointName, "tower")
                || ContainsIgnoreCase(jointName, "clamp"))
            {
                return SecondaryJointMotionKind.HingeRadial;
            }

            // 11. Braces, folding booms, folding masts, solar panels, core pitch, and generic _fold/_pitch.
            if (ContainsIgnoreCase(jointName, "brace")
                || ContainsIgnoreCase(jointName, "mast")
                || ContainsIgnoreCase(jointName, "panel")
                || ContainsIgnoreCase(jointName, "_fold")
                || ContainsIgnoreCase(jointName, "_pitch"))
            {
                return SecondaryJointMotionKind.HingePitch;
            }

            return SecondaryJointMotionKind.None;
        }

        public int Bind(
            Transform root,
            HashSet<Transform> excludedTransforms = null,
            bool allowLandingLegJoints = false,
            bool includeBuildingJoints = false,
            bool isBuildingRoot = false)
        {
            Reset();
            _slots = Array.Empty<JointSlot>();
            if (root == null)
            {
                return 0;
            }

            ScratchTransforms.Clear();
            ScratchSlots.Clear();
            root.GetComponentsInChildren(true, ScratchTransforms);

            Transform modelSpace = ResolveModelSpaceRoot(root);
            int slotIdx = 0;

            for (int i = 0; i < ScratchTransforms.Count; i++)
            {
                Transform t = ScratchTransforms[i];
                if (t == null || t == root)
                {
                    continue;
                }

                if (excludedTransforms != null && excludedTransforms.Contains(t))
                {
                    continue;
                }

                string assetId = ArtJointAnimProfile.ResolveAssetIdForJoint(t, root);
                Vector3 localPos = t.localPosition;
                Vector3 modelPos = modelSpace != null ? modelSpace.InverseTransformPoint(t.position) : localPos;

                bool hasOverride = ArtJointAnimProfile.TryResolve(
                    assetId,
                    t.name,
                    localPos,
                    modelPos,
                    slotIdx,
                    out ArtJointMotionRule overrideRule);
                if (hasOverride && overrideRule.Kind == SecondaryJointMotionKind.StaticIntentional)
                {
                    continue;
                }

                SecondaryJointMotionKind kind = hasOverride
                    ? overrideRule.Kind
                    : ClassifyJointName(t.name, allowLandingLegJoints, includeBuildingJoints, isBuildingRoot);
                if (kind == SecondaryJointMotionKind.None || kind == SecondaryJointMotionKind.StaticIntentional)
                {
                    continue;
                }

                JointSlot slot = BuildSlot(t, modelSpace, kind, slotIdx, hasOverride, in overrideRule);
                ScratchSlots.Add(slot);
                slotIdx++;
            }

            if (ScratchSlots.Count > 0)
            {
                RecomputeSiblingRadialRingAxes(ScratchSlots);
                _slots = ScratchSlots.ToArray();
            }

            ScratchTransforms.Clear();
            ScratchSlots.Clear();
            return _slots.Length;
        }

        public int Update(float dt, bool applyTransforms = true)
        {
            int count = _slots.Length;
            if (count == 0 || dt <= 0f)
            {
                return 0;
            }

            int writes = 0;
            for (int i = 0; i < count; i++)
            {
                ref JointSlot slot = ref _slots[i];
                if (slot.Target == null)
                {
                    continue;
                }

                switch (slot.Kind)
                {
                    case SecondaryJointMotionKind.SpinY:
                    case SecondaryJointMotionKind.SpinX:
                    case SecondaryJointMotionKind.SpinZ:
                        slot.AngleDeg = Mathf.Repeat(slot.AngleDeg + slot.Speed * slot.Sign * dt, 360f);
                        if (applyTransforms)
                        {
                            slot.Target.localRotation = slot.BaseLocalRot * Quaternion.AngleAxis(slot.AngleDeg, slot.Axis);
                            writes++;
                        }
                        break;

                    case SecondaryJointMotionKind.ReciprocateY:
                    case SecondaryJointMotionKind.ReciprocateX:
                    case SecondaryJointMotionKind.ReciprocateZ:
                        slot.Phase = Mathf.Repeat(slot.Phase + slot.Speed * dt, Mathf.PI * 2f);
                        if (applyTransforms)
                        {
                            float offset = Mathf.Sin(slot.Phase) * slot.Amplitude;
                            slot.Target.localPosition = slot.BaseLocalPos + slot.Axis * offset;
                            writes++;
                        }
                        break;

                    case SecondaryJointMotionKind.PunchDownY:
                        slot.Phase = Mathf.Repeat(slot.Phase + slot.Speed * dt, Mathf.PI * 2f);
                        if (applyTransforms)
                        {
                            float down01 = 0.5f - 0.5f * Mathf.Cos(slot.Phase);
                            slot.Target.localPosition = slot.BaseLocalPos - slot.Axis * (down01 * slot.Amplitude);
                            writes++;
                        }
                        break;

                    case SecondaryJointMotionKind.SlideOutward:
                        slot.Phase = Mathf.Repeat(slot.Phase + slot.Speed * dt, Mathf.PI * 2f);
                        if (applyTransforms)
                        {
                            float open01 = 0.5f - 0.5f * Mathf.Cos(slot.Phase);
                            slot.Target.localPosition = slot.BaseLocalPos + slot.Axis * (open01 * slot.Amplitude);
                            writes++;
                        }
                        break;

                    case SecondaryJointMotionKind.HingeRadial:
                        slot.Phase = Mathf.Repeat(slot.Phase + slot.Speed * dt, Mathf.PI * 2f);
                        if (applyTransforms)
                        {
                            float breath01 = 0.5f - 0.5f * Mathf.Cos(slot.Phase);
                            float deg = breath01 * slot.Amplitude;
                            slot.Target.localRotation = slot.BaseLocalRot * Quaternion.AngleAxis(deg, slot.Axis);
                            writes++;
                        }
                        break;

                    case SecondaryJointMotionKind.HingePitch:
                    case SecondaryJointMotionKind.SwingYaw:
                    case SecondaryJointMotionKind.SwingPitch:
                        slot.Phase = Mathf.Repeat(slot.Phase + slot.Speed * dt, Mathf.PI * 2f);
                        if (applyTransforms)
                        {
                            float deg = Mathf.Sin(slot.Phase) * slot.Amplitude * slot.Sign;
                            slot.Target.localRotation = slot.BaseLocalRot * Quaternion.AngleAxis(deg, slot.Axis);
                            writes++;
                        }
                        break;
                }
            }

            return writes;
        }

        public void Reset()
        {
            for (int i = 0; i < _slots.Length; i++)
            {
                ref JointSlot slot = ref _slots[i];
                slot.AngleDeg = 0f;
                if (slot.Target == null)
                {
                    continue;
                }

                if (slot.WritesPosition)
                {
                    slot.Target.localPosition = slot.BaseLocalPos;
                }
                else
                {
                    slot.Target.localRotation = slot.BaseLocalRot;
                }
            }
        }

        private static JointSlot BuildSlot(
            Transform t,
            Transform modelSpace,
            SecondaryJointMotionKind kind,
            int slotIdx,
            bool hasOverride,
            in ArtJointMotionRule overrideRule)
        {
            string name = t.name;
            Vector3 localPos = t.localPosition;
            Vector3 modelPos = modelSpace != null ? modelSpace.InverseTransformPoint(t.position) : localPos;
            bool isRight = IsRightSideName(name, modelPos.z);

            Vector3 axis = Vector3.up;
            float speed = 1.6f;
            float amplitude = 18f;
            float phase = slotIdx * 0.65f;
            float sign = 1f;
            bool writesPos = false;

            switch (kind)
            {
                case SecondaryJointMotionKind.SpinY:
                    axis = Vector3.up;
                    if (ContainsIgnoreCase(name, "spin_ring"))
                    {
                        speed = 320f;
                    }
                    else if (ContainsIgnoreCase(name, "dish"))
                    {
                        speed = 55f;
                    }
                    else if (ContainsIgnoreCase(name, "gimbal") || ContainsIgnoreCase(name, "harmonic") || ContainsIgnoreCase(name, "sprinkler"))
                    {
                        speed = 78f;
                    }
                    else if (ContainsIgnoreCase(name, "valve"))
                    {
                        speed = 110f;
                    }
                    else
                    {
                        speed = 125f;
                    }
                    break;

                case SecondaryJointMotionKind.SpinX:
                    axis = Vector3.right;
                    if (ContainsIgnoreCase(name, "barrel"))
                    {
                        speed = 360f;
                    }
                    else if (ContainsIgnoreCase(name, "roller"))
                    {
                        speed = 150f;
                        sign = isRight ? -1f : 1f;
                    }
                    else if (ContainsIgnoreCase(name, "core"))
                    {
                        speed = 135f;
                    }
                    else
                    {
                        speed = 240f;
                    }
                    break;

                case SecondaryJointMotionKind.SpinZ:
                    axis = Vector3.forward;
                    speed = 120f;
                    break;

                case SecondaryJointMotionKind.ReciprocateY:
                    axis = Vector3.up;
                    speed = 3.2f;
                    amplitude = ContainsIgnoreCase(name, "lift") ? 0.18f : 0.14f;
                    writesPos = true;
                    break;

                case SecondaryJointMotionKind.ReciprocateX:
                    axis = Vector3.right;
                    speed = 2.0f;
                    amplitude = 0.20f;
                    writesPos = true;
                    break;

                case SecondaryJointMotionKind.ReciprocateZ:
                    axis = Vector3.forward;
                    speed = 2.4f;
                    amplitude = 0.18f;
                    writesPos = true;
                    break;

                case SecondaryJointMotionKind.PunchDownY:
                    axis = Vector3.up;
                    speed = 3.6f;
                    amplitude = 0.08f;
                    writesPos = true;
                    break;

                case SecondaryJointMotionKind.SlideOutward:
                    axis = isRight ? Vector3.back : Vector3.forward;
                    speed = 1.25f;
                    amplitude = 0.22f;
                    phase = 0f; // Paired doors open and close in sync.
                    writesPos = true;
                    break;

                case SecondaryJointMotionKind.HingeRadial:
                    axis = ComputeRadialTangentAxis(localPos, modelPos);
                    speed = 1.35f;
                    if (ContainsIgnoreCase(name, "cowl"))
                    {
                        amplitude = 18f;
                        phase = slotIdx * 0.42f;
                    }
                    else if (ContainsIgnoreCase(name, "jaw") || ContainsIgnoreCase(name, "hatch"))
                    {
                        amplitude = 26f;
                        phase = 0f;
                    }
                    else if (ContainsIgnoreCase(name, "wing") || ContainsIgnoreCase(name, "shield"))
                    {
                        amplitude = 16f;
                        phase = 0f;
                    }
                    else if (ContainsIgnoreCase(name, "leg"))
                    {
                        amplitude = 18f;
                        phase = 0f;
                    }
                    else
                    {
                        amplitude = 22f;
                        phase = 0f;
                    }
                    break;

                case SecondaryJointMotionKind.HingePitch:
                    axis = Vector3.forward;
                    speed = 1.45f;
                    amplitude = ContainsIgnoreCase(name, "brace") ? 10f : 15f;
                    phase = ContainsIgnoreCase(name, "brace") ? 0f : slotIdx * 0.5f;
                    break;

                case SecondaryJointMotionKind.SwingYaw:
                    axis = Vector3.up;
                    if (ContainsIgnoreCase(name, "clamp") || ContainsIgnoreCase(name, "prong") || ContainsIgnoreCase(name, "boom"))
                    {
                        speed = 2.0f;
                        amplitude = 18f;
                        phase = 0f;
                        sign = isRight ? -1f : 1f;
                    }
                    else if (ContainsIgnoreCase(name, "waterjet"))
                    {
                        speed = 2.1f;
                        amplitude = 18f;
                        phase = 0f;
                        sign = 1f;
                    }
                    else if (ContainsIgnoreCase(name, "turret"))
                    {
                        speed = 1.15f;
                        amplitude = 34f;
                        phase = slotIdx * 1.15f;
                    }
                    else
                    {
                        speed = 1.65f;
                        amplitude = 26f;
                        phase = slotIdx * 1.15f;
                    }
                    break;

                case SecondaryJointMotionKind.SwingPitch:
                    axis = Vector3.forward;
                    speed = 1.85f;
                    amplitude = 14f;
                    phase = slotIdx * 1.1f;
                    break;
            }

            if (hasOverride)
            {
                if (overrideRule.UseExplicitAxis)
                {
                    axis = overrideRule.Axis.normalized;
                }
                if (overrideRule.Speed > 0f)
                {
                    speed = overrideRule.Speed;
                }
                if (overrideRule.Amplitude > 0f)
                {
                    amplitude = overrideRule.Amplitude;
                }
                if (overrideRule.UseExplicitPhase)
                {
                    phase = overrideRule.Phase;
                }
                if (Mathf.Abs(overrideRule.Sign) > 0.5f)
                {
                    sign = overrideRule.Sign;
                }
            }

            return new JointSlot
            {
                Target = t,
                Kind = kind,
                BaseLocalPos = localPos,
                BaseLocalRot = t.localRotation,
                Axis = axis,
                Speed = speed,
                Amplitude = amplitude,
                Phase = phase,
                AngleDeg = 0f,
                Sign = sign,
                WritesPosition = writesPos,
                HasExplicitAxis = hasOverride && overrideRule.UseExplicitAxis,
            };
        }

        /// <summary>
        /// For multi-petal radial rings sharing a parent (e.g. 4 petals centered on an off-origin tower shaft),
        /// computes each joint's outward tangent relative to the XZ centroid of its sibling ring instead of (0,0).
        /// </summary>
        private static void RecomputeSiblingRadialRingAxes(List<JointSlot> slots)
        {
            int count = slots.Count;
            if (count < 2)
            {
                return;
            }

            for (int i = 0; i < count; i++)
            {
                JointSlot si = slots[i];
                if (si.Kind != SecondaryJointMotionKind.HingeRadial || si.HasExplicitAxis || si.Target == null)
                {
                    continue;
                }

                Transform parent = si.Target.parent;
                Vector3 sum = Vector3.zero;
                int members = 0;
                for (int j = 0; j < count; j++)
                {
                    JointSlot sj = slots[j];
                    if (sj.Kind == SecondaryJointMotionKind.HingeRadial
                        && !sj.HasExplicitAxis
                        && sj.Target != null
                        && ReferenceEquals(sj.Target.parent, parent))
                    {
                        sum += sj.BaseLocalPos;
                        members++;
                    }
                }

                if (members < 2)
                {
                    continue;
                }

                Vector3 centroid = sum / members;
                Vector3 radial = new Vector3(si.BaseLocalPos.x - centroid.x, 0f, si.BaseLocalPos.z - centroid.z);
                if (radial.sqrMagnitude < 1e-4f)
                {
                    continue;
                }

                Vector3 tangent = Vector3.Cross(Vector3.up, radial.normalized);
                if (tangent.sqrMagnitude > 1e-5f)
                {
                    si.Axis = tangent.normalized;
                    slots[i] = si;
                }
            }
        }

        private static Vector3 ComputeRadialTangentAxis(Vector3 localPos, Vector3 modelPos)
        {
            Vector3 radial = new Vector3(localPos.x, 0f, localPos.z);
            if (radial.sqrMagnitude < 1e-4f)
            {
                radial = new Vector3(modelPos.x, 0f, modelPos.z);
            }
            if (radial.sqrMagnitude < 1e-4f)
            {
                return Vector3.forward;
            }

            // Unity left-hand rule: Cross(Vector3.up, radial) tilts local +Y radially outward for positive angles.
            Vector3 tangent = Vector3.Cross(Vector3.up, radial.normalized);
            return tangent.sqrMagnitude > 1e-5f ? tangent.normalized : Vector3.forward;
        }

        private static Transform ResolveModelSpaceRoot(Transform root)
        {
            if (root != null && string.Equals(root.name, "ArtAnchor", StringComparison.Ordinal) && root.childCount > 0)
            {
                return root.GetChild(0);
            }

            return root;
        }

        private static bool IsRightSideName(string name, float modelZ)
        {
            if (name.EndsWith("_r", StringComparison.OrdinalIgnoreCase)
                || name.IndexOf("_r_", StringComparison.OrdinalIgnoreCase) >= 0
                || name.IndexOf("_fr", StringComparison.OrdinalIgnoreCase) >= 0
                || name.IndexOf("_rr", StringComparison.OrdinalIgnoreCase) >= 0
                || ContainsIgnoreCase(name, "right"))
            {
                return true;
            }

            if (name.EndsWith("_l", StringComparison.OrdinalIgnoreCase)
                || name.IndexOf("_l_", StringComparison.OrdinalIgnoreCase) >= 0
                || name.IndexOf("_fl", StringComparison.OrdinalIgnoreCase) >= 0
                || name.IndexOf("_rl", StringComparison.OrdinalIgnoreCase) >= 0
                || ContainsIgnoreCase(name, "left"))
            {
                return false;
            }

            return modelZ < -0.01f;
        }

        private static bool ContainsIgnoreCase(string text, string token)
        {
            return text.IndexOf(token, StringComparison.OrdinalIgnoreCase) >= 0;
        }
    }

    /// <summary>
    /// Runtime static registry driving all secondary functional joints across dressed Bosses, enemies,
    /// player machines, mounted weapons/modules, and props with frustum culling and zero per-frame GC.
    /// </summary>
    public static class ArtSecondaryJointSystem
    {
        private const float CullRadius = 10f;

        private sealed class Entry
        {
            public int Key;
            public Transform Root;
            public ArtSecondaryJointRig Rig;
        }

        private static readonly List<Entry> Entries = new List<Entry>(64);
        private static readonly Dictionary<int, int> IndexOfKey = new Dictionary<int, int>(64);
        private static readonly Plane[] FrustumPlanes = new Plane[6];
        private static bool _hasFrustum;
        private static Camera _cachedCamera;

        public static bool IsEnabled { get; set; }
        public static int RegisteredCount => Entries.Count;
        public static int TotalJointCount { get; private set; }
        public static int TotalWriteCount { get; private set; }

        public static int Register(
            int key,
            Transform root,
            HashSet<Transform> excludedTransforms = null,
            bool allowLandingLegJoints = false,
            bool includeBuildingJoints = false,
            bool isBuildingRoot = false)
        {
            if (key == 0 || root == null)
            {
                return 0;
            }

            Unregister(key);

            var rig = new ArtSecondaryJointRig();
            int count = rig.Bind(root, excludedTransforms, allowLandingLegJoints, includeBuildingJoints, isBuildingRoot);
            if (count <= 0)
            {
                return 0;
            }

            var entry = new Entry
            {
                Key = key,
                Root = root,
                Rig = rig,
            };
            IndexOfKey[key] = Entries.Count;
            Entries.Add(entry);
            TotalJointCount += count;
            return count;
        }

        public static bool Unregister(int key)
        {
            if (!IndexOfKey.TryGetValue(key, out int idx))
            {
                return false;
            }

            Entry removed = Entries[idx];
            if (removed.Rig != null)
            {
                TotalJointCount = Mathf.Max(0, TotalJointCount - removed.Rig.JointCount);
                removed.Rig.Reset();
            }

            int last = Entries.Count - 1;
            if (idx != last)
            {
                Entry tail = Entries[last];
                Entries[idx] = tail;
                IndexOfKey[tail.Key] = idx;
            }
            Entries.RemoveAt(last);
            IndexOfKey.Remove(key);
            return true;
        }

        public static bool ContainsKey(int key) => IndexOfKey.ContainsKey(key);

        public static int JointCountOf(int key)
        {
            return IndexOfKey.TryGetValue(key, out int idx) && Entries[idx].Rig != null
                ? Entries[idx].Rig.JointCount
                : 0;
        }

        public static void UpdateFrustum(Camera cam)
        {
            if (cam == null)
            {
                _hasFrustum = false;
                _cachedCamera = null;
                return;
            }
            _cachedCamera = cam;
            GeometryUtility.CalculateFrustumPlanes(cam, FrustumPlanes);
            _hasFrustum = true;
        }

        public static void Tick(float dt)
        {
            if (!IsEnabled || Entries.Count == 0 || dt <= 0f)
            {
                return;
            }

            for (int i = Entries.Count - 1; i >= 0; i--)
            {
                Entry entry = Entries[i];
                if (entry.Root == null || entry.Rig == null)
                {
                    Unregister(entry.Key);
                    continue;
                }

                bool visible = IsVisible(entry.Root.position, CullRadius);
                TotalWriteCount += entry.Rig.Update(dt, visible);
            }
        }

        public static void RestoreAll()
        {
            for (int i = 0; i < Entries.Count; i++)
            {
                Entries[i].Rig?.Reset();
            }
        }

        public static void Clear()
        {
            RestoreAll();
            Entries.Clear();
            IndexOfKey.Clear();
            TotalJointCount = 0;
            _hasFrustum = false;
            _cachedCamera = null;
        }

        public static void ResetStatsForTests()
        {
            TotalWriteCount = 0;
        }

        private static bool IsVisible(Vector3 worldPos, float radius)
        {
            if (!_hasFrustum || _cachedCamera == null)
            {
                return true;
            }
            for (int p = 0; p < 6; p++)
            {
                if (FrustumPlanes[p].GetDistanceToPoint(worldPos) < -radius)
                {
                    return false;
                }
            }
            return true;
        }
    }
}
