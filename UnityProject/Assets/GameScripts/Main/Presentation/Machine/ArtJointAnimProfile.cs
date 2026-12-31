// Per-asset & per-joint explicit motion profile table (AOT, zero-GC at runtime).
// Shared by ArtSecondaryJointRig, BuildingWorkAnimSystem, and ArtPreviewStageController so
// runtime gameplay and ArtPreview obey identical physical axes, strokes, and static exclusions.
using System;
using UnityEngine;

namespace BinGames.Presentation
{
    /// <summary>Explicit override parameters for a single <c>j_*</c> joint.</summary>
    public struct ArtJointMotionRule
    {
        public SecondaryJointMotionKind Kind;
        public Vector3 Axis;
        public float Speed;
        public float Amplitude;
        public float Phase;
        public float Sign;
        public bool UseExplicitAxis;
        public bool UseExplicitPhase;
        public bool Unidirectional;
    }

    /// <summary>Explicit pitch-axis safety limits for a single turret <c>j_turret_pitch</c> joint (degrees).</summary>
    public struct ArtTurretPitchLimits
    {
        public float MinDeg;
        public float MaxDeg;
        public bool HasLimits;
    }

    /// <summary>
    /// Ground-truth per-asset joint overrides derived from multi-frame Unity URP visual audits
    /// (buildings, player machines/weapons/variants, enemies, and bosses).
    /// Replaces blind substring guessing with physically verified local axes, clamped strokes,
    /// unidirectional punches, and intentional-static markers.
    /// </summary>
    public static class ArtJointAnimProfile
    {
        private static readonly string[] CanonicalAssetPrefixes =
        {
            "bld_", "lgs_", "mch_", "bos_", "enm_", "tur_", "env_",
        };

        /// <summary>
        /// Walks up from <paramref name="joint"/> toward <paramref name="stopAtRoot"/> and returns
        /// the nearest owning canonical asset ID (stripped of Clone/Preview/Audit wrappers).
        /// Called once during Bind/Register; never per frame.
        /// </summary>
        public static string ResolveAssetIdForJoint(Transform joint, Transform stopAtRoot)
        {
            Transform cur = joint != null ? joint.parent : stopAtRoot;
            while (cur != null)
            {
                string norm = NormalizeAssetName(cur.name);
                if (IsCanonicalAssetId(norm))
                {
                    return norm;
                }
                if (cur == stopAtRoot)
                {
                    break;
                }
                cur = cur.parent;
            }

            if (stopAtRoot != null)
            {
                string rootNorm = NormalizeAssetName(stopAtRoot.name);
                if (IsCanonicalAssetId(rootNorm))
                {
                    return rootNorm;
                }
                if (stopAtRoot.childCount > 0)
                {
                    Transform child0 = stopAtRoot.GetChild(0);
                    if (child0 != null)
                    {
                        string childNorm = NormalizeAssetName(child0.name);
                        if (IsCanonicalAssetId(childNorm))
                        {
                            return childNorm;
                        }
                    }
                }
            }

            return string.Empty;
        }

        /// <summary>Returns true when this joint is deliberately held static per visual audit.</summary>
        public static bool IsIntentionalStatic(Transform joint, Transform stopAtRoot)
        {
            if (joint == null)
            {
                return false;
            }

            string assetId = ResolveAssetIdForJoint(joint, stopAtRoot);
            if (TryResolve(assetId, joint.name, joint.localPosition, joint.localPosition, 0, out ArtJointMotionRule rule))
            {
                return rule.Kind == SecondaryJointMotionKind.StaticIntentional;
            }
            return false;
        }

        /// <summary>
        /// Returns BVH-verified zero-clipping pitch limits for turrets whose safe elevation range
        /// differs from the generic default. Returns false when no per-asset override is registered.
        /// </summary>
        public static bool TryGetTurretPitchLimits(string assetId, out ArtTurretPitchLimits limits)
        {
            limits = default;
            if (string.IsNullOrEmpty(assetId))
            {
                return false;
            }

            if (MatchesBase(assetId, "mch_player_brace_mortar"))
            {
                limits = new ArtTurretPitchLimits { MinDeg = 0f, MaxDeg = 18f, HasLimits = true };
                return true;
            }
            if (MatchesBase(assetId, "mch_player_dozer"))
            {
                limits = new ArtTurretPitchLimits { MinDeg = 0f, MaxDeg = 8f, HasLimits = true };
                return true;
            }
            if (MatchesBase(assetId, "mch_player_heat_repeater"))
            {
                limits = new ArtTurretPitchLimits { MinDeg = -5f, MaxDeg = 16f, HasLimits = true };
                return true;
            }
            if (MatchesBase(assetId, "mch_player_cutting_beam"))
            {
                limits = new ArtTurretPitchLimits { MinDeg = 0f, MaxDeg = 14f, HasLimits = true };
                return true;
            }
            if (MatchesBase(assetId, "mch_player_heavy_cannon"))
            {
                limits = new ArtTurretPitchLimits { MinDeg = 0f, MaxDeg = 16f, HasLimits = true };
                return true;
            }
            if (MatchesBase(assetId, "mch_player_heritage_howitzer"))
            {
                limits = new ArtTurretPitchLimits { MinDeg = 0f, MaxDeg = 18f, HasLimits = true };
                return true;
            }
            if (MatchesBase(assetId, "mch_player_heritage_railgun"))
            {
                limits = new ArtTurretPitchLimits { MinDeg = -3f, MaxDeg = 18f, HasLimits = true };
                return true;
            }
            if (MatchesBase(assetId, "mch_player_hydraulic_hammer"))
            {
                limits = new ArtTurretPitchLimits { MinDeg = -4f, MaxDeg = 16f, HasLimits = true };
                return true;
            }
            if (MatchesBase(assetId, "mch_player_repair_beam"))
            {
                limits = new ArtTurretPitchLimits { MinDeg = -3f, MaxDeg = 15f, HasLimits = true };
                return true;
            }
            if (MatchesBase(assetId, "mch_player_repeater"))
            {
                limits = new ArtTurretPitchLimits { MinDeg = -3f, MaxDeg = 16f, HasLimits = true };
                return true;
            }
            if (MatchesBase(assetId, "mch_player_spray_arm"))
            {
                limits = new ArtTurretPitchLimits { MinDeg = 0f, MaxDeg = 14f, HasLimits = true };
                return true;
            }
            if (MatchesBase(assetId, "mch_player_sprayer"))
            {
                limits = new ArtTurretPitchLimits { MinDeg = 0f, MaxDeg = 16f, HasLimits = true };
                return true;
            }
            if (MatchesBase(assetId, "mch_player_worm_drill"))
            {
                limits = new ArtTurretPitchLimits { MinDeg = 0f, MaxDeg = 15f, HasLimits = true };
                return true;
            }
            return false;
        }

        /// <summary>
        /// Attempts to resolve an explicit per-asset/per-joint motion rule.
        /// Returns false when generic heuristic classification should be used.
        /// </summary>
        public static bool TryResolve(
            string assetId,
            string jointName,
            Vector3 localPos,
            Vector3 modelPos,
            int slotIdx,
            out ArtJointMotionRule rule)
        {
            rule = default;
            if (string.IsNullOrEmpty(assetId) || string.IsNullOrEmpty(jointName))
            {
                return false;
            }

            bool isRight = IsRightSide(jointName, modelPos.z);

            // =========================================================================
            // 1. Buildings (15 visual-audit C_code_axis_amp fixes + firing range clamp)
            // =========================================================================

            if (MatchesBase(assetId, "bld_player_basic_generator")
                && EqualsIgnoreCase(jointName, "j_rotor_spin"))
            {
                rule = MakeRule(SecondaryJointMotionKind.SpinX, Vector3.right, speed: 160f, amplitude: 0f, sign: 1f);
                return true;
            }

            if (MatchesBase(assetId, "bld_player_circuit_fusion")
                && StartsWithIgnoreCase(jointName, "j_carriage_"))
            {
                rule = MakeRule(
                    SecondaryJointMotionKind.ReciprocateZ,
                    Vector3.forward,
                    speed: 2.6f,
                    amplitude: 0.20f,
                    phase: isRight ? Mathf.PI : 0f,
                    useExplicitPhase: true);
                return true;
            }

            if (MatchesBase(assetId, "bld_player_component_workshop")
                && EqualsIgnoreCase(jointName, "j_gantry_slide"))
            {
                rule = MakeRule(SecondaryJointMotionKind.ReciprocateX, Vector3.right, speed: 1.6f, amplitude: 0.45f);
                return true;
            }

            if (MatchesBase(assetId, "bld_player_firmware_writer")
                && EqualsIgnoreCase(jointName, "j_bridge_slide"))
            {
                rule = MakeRule(SecondaryJointMotionKind.ReciprocateX, Vector3.right, speed: 1.8f, amplitude: 0.32f);
                return true;
            }

            if (MatchesBase(assetId, "bld_player_megastructure_factory")
                && EqualsIgnoreCase(jointName, "j_crane_slide"))
            {
                rule = MakeRule(SecondaryJointMotionKind.ReciprocateX, Vector3.right, speed: 0.85f, amplitude: 1.60f);
                return true;
            }

            if (MatchesBase(assetId, "bld_player_fluid_pump")
                && EqualsIgnoreCase(jointName, "j_pump_slide"))
            {
                rule = MakeRule(SecondaryJointMotionKind.ReciprocateZ, Vector3.forward, speed: 4.2f, amplitude: 0.040f);
                return true;
            }

            if (MatchesBase(assetId, "bld_player_gate")
                && StartsWithIgnoreCase(jointName, "j_door_"))
            {
                // Derive outward sign from actual Unity localPos.x (l at -0.22 -> -X, r at +0.22 -> +X).
                Vector3 outX = Mathf.Abs(localPos.x) > 1e-4f
                    ? (localPos.x >= 0f ? Vector3.right : Vector3.left)
                    : (isRight ? Vector3.right : Vector3.left);
                rule = MakeRule(
                    SecondaryJointMotionKind.SlideOutward,
                    outX,
                    speed: 1.4f,
                    amplitude: 0.18f,
                    phase: 0f,
                    useExplicitPhase: true,
                    unidirectional: true);
                return true;
            }

            if (MatchesBase(assetId, "bld_player_roof")
                && StartsWithIgnoreCase(jointName, "j_door_"))
            {
                // Derive outward sign from actual Unity localPos.z (l at +0.58 -> +Z, r at -0.58 -> -Z).
                Vector3 outZ = Mathf.Abs(localPos.z) > 1e-4f
                    ? (localPos.z >= 0f ? Vector3.forward : Vector3.back)
                    : (isRight ? Vector3.back : Vector3.forward);
                rule = MakeRule(
                    SecondaryJointMotionKind.SlideOutward,
                    outZ,
                    speed: 1.4f,
                    amplitude: 0.16f,
                    phase: 0f,
                    useExplicitPhase: true,
                    unidirectional: true);
                return true;
            }

            if (MatchesBase(assetId, "bld_player_analyzer")
                && EqualsIgnoreCase(jointName, "j_scanner_slide"))
            {
                rule = MakeRule(SecondaryJointMotionKind.ReciprocateX, Vector3.right, speed: 2.0f, amplitude: 0.18f);
                return true;
            }

            if (MatchesBase(assetId, "bld_player_electronics")
                && EqualsIgnoreCase(jointName, "j_head_slide"))
            {
                rule = MakeRule(SecondaryJointMotionKind.ReciprocateX, Vector3.right, speed: 2.2f, amplitude: 0.18f);
                return true;
            }

            if (MatchesBase(assetId, "bld_player_battery_station")
                && StartsWithIgnoreCase(jointName, "j_piston_"))
            {
                rule = MakeRule(SecondaryJointMotionKind.ReciprocateY, Vector3.up, speed: 3.2f, amplitude: 0.020f);
                return true;
            }

            if (MatchesBase(assetId, "bld_player_damping_base")
                && StartsWithIgnoreCase(jointName, "j_piston_"))
            {
                // Downward-only damping compression [-0.025m, 0m]; never lifts above rest seat.
                rule = MakeRule(
                    SecondaryJointMotionKind.PunchDownY,
                    Vector3.up,
                    speed: 2.8f,
                    amplitude: 0.025f,
                    unidirectional: true);
                return true;
            }

            if (MatchesBase(assetId, "bld_player_parts_workshop")
                && EqualsIgnoreCase(jointName, "j_press_slide"))
            {
                // Downward-only press stamp [-0.10m, 0m]; stays strictly below overhead beam at y=1.315m.
                rule = MakeRule(
                    SecondaryJointMotionKind.PunchDownY,
                    Vector3.up,
                    speed: 4.2f,
                    amplitude: 0.10f,
                    phase: 0f,
                    useExplicitPhase: true,
                    unidirectional: true);
                return true;
            }

            if (MatchesBase(assetId, "bld_player_tank")
                && EqualsIgnoreCase(jointName, "j_pump_slide"))
            {
                rule = MakeRule(SecondaryJointMotionKind.ReciprocateY, Vector3.up, speed: 3.2f, amplitude: 0.045f);
                return true;
            }

            if (MatchesBase(assetId, "bld_player_waste_pool")
                && EqualsIgnoreCase(jointName, "j_pump_slide"))
            {
                rule = MakeRule(SecondaryJointMotionKind.ReciprocateY, Vector3.up, speed: 3.0f, amplitude: 0.055f);
                return true;
            }

            if (MatchesBase(assetId, "bld_player_firing_range")
                && StartsWithIgnoreCase(jointName, "j_target_"))
            {
                rule = MakeRule(SecondaryJointMotionKind.ReciprocateY, Vector3.up, speed: 2.8f, amplitude: 0.11f);
                return true;
            }

            // =========================================================================
            // 2. Player Machines, Weapons & Variants (audit_mch.json)
            // =========================================================================

            if (MatchesBase(assetId, "mch_player_hover")
                && StartsWithIgnoreCase(jointName, "j_thruster")
                && !ContainsIgnoreCase(jointName, "fan"))
            {
                // Legacy outer thruster housings must never rock; inner j_thruster_fan_* spin around +Y.
                rule = MakeStaticRule();
                return true;
            }

            if (MatchesBase(assetId, "mch_player_ship")
                && StartsWithIgnoreCase(jointName, "j_waterjet"))
            {
                rule = MakeStaticRule();
                return true;
            }

            if (MatchesBase(assetId, "mch_player_drop_pod")
                && StartsWithIgnoreCase(jointName, "j_leg_"))
            {
                // Grounded landing struts remain planted in idle (no floor clipping).
                rule = MakeStaticRule();
                return true;
            }

            if (StartsWithIgnoreCase(assetId, "mch_player_drone_bay")
                && StartsWithIgnoreCase(jointName, "j_hatch_"))
            {
                // Outer-edge hinges at z=+/-0.253 with mesh spanning inward toward z=0:
                // rotating l(+Z) around +X and r(-Z) around -X lifts inner edges UP & OUTWARD into a wide clamshell launch bay
                // (reversing sign would plunge both doors down inside solid p_hull; full 78 deg stroke opens center bay cleanly).
                Vector3 hingeAxis = localPos.z >= 0f ? Vector3.right : Vector3.left;
                rule = MakeRule(
                    SecondaryJointMotionKind.HingeRadial,
                    hingeAxis,
                    speed: 2.1f,
                    amplitude: 78f,
                    phase: 0f,
                    useExplicitPhase: true,
                    unidirectional: true);
                return true;
            }

            if (MatchesBase(assetId, "mch_player_module_signal_relay")
                && EqualsIgnoreCase(jointName, "j_mast_fold"))
            {
                // Lossless original yoke bearing center (+Z), smooth single-direction fold onto wide platform.
                rule = MakeRule(
                    SecondaryJointMotionKind.HingeRadial,
                    Vector3.forward,
                    speed: 1.5f,
                    amplitude: 10f,
                    phase: 0f,
                    useExplicitPhase: true,
                    unidirectional: true);
                return true;
            }

            if (MatchesBase(assetId, "mch_player_blade_ring")
                && EqualsIgnoreCase(jointName, "j_spin_ring"))
            {
                // Pure vertical-axis spin with 12mm magnetic levitation gap (no pitch allowed).
                rule = MakeRule(
                    SecondaryJointMotionKind.SpinY,
                    Vector3.up,
                    speed: 260f,
                    amplitude: 0f,
                    sign: 1f);
                return true;
            }

            if (MatchesBase(assetId, "mch_player_dismantling_clamp")
                && StartsWithIgnoreCase(jointName, "j_clamp_"))
            {
                // Side trunnion bearings are lateral (+Z) axes: alternate pitch up/down within BVH-verified [-6, +6] deg.
                rule = MakeRule(
                    SecondaryJointMotionKind.SwingPitch,
                    Vector3.forward,
                    speed: 1.8f,
                    amplitude: 6f,
                    phase: 0f,
                    sign: isRight ? -1f : 1f,
                    useExplicitPhase: true);
                return true;
            }

            if (MatchesBase(assetId, "mch_player_heat_repeater")
                && EqualsIgnoreCase(jointName, "j_barrel_spin"))
            {
                // Concentric CNC 6-barrel cluster spinning smoothly around local forward (+X) axis.
                rule = MakeRule(
                    SecondaryJointMotionKind.SpinX,
                    Vector3.right,
                    speed: 420f,
                    amplitude: 0f,
                    sign: 1f);
                return true;
            }

            if (MatchesBase(assetId, "mch_player_repeater")
                && EqualsIgnoreCase(jointName, "j_barrel_spin"))
            {
                rule = MakeRule(
                    SecondaryJointMotionKind.SpinX,
                    Vector3.right,
                    speed: 420f,
                    amplitude: 0f,
                    sign: 1f);
                return true;
            }

            if (MatchesBase(assetId, "mch_player_sentry_stake")
                && EqualsIgnoreCase(jointName, "j_boom_fold"))
            {
                // Compact top boom: gentle unidirectional lift [0, +6] deg prevents clipping into rear cradle.
                rule = MakeRule(
                    SecondaryJointMotionKind.HingeRadial,
                    Vector3.forward,
                    speed: 1.4f,
                    amplitude: 6f,
                    phase: 0f,
                    useExplicitPhase: true,
                    unidirectional: true);
                return true;
            }

            if (MatchesBase(assetId, "mch_player_colossus")
                && StartsWithIgnoreCase(jointName, "j_brace_"))
            {
                // Rear stabilizer spades pivot gently UPWARD only [0, +10] deg (never dip into ground/tracks).
                rule = MakeRule(
                    SecondaryJointMotionKind.HingeRadial,
                    Vector3.forward,
                    speed: 1.2f,
                    amplitude: 10f,
                    phase: 0f,
                    useExplicitPhase: true,
                    unidirectional: true);
                return true;
            }

            if (MatchesBase(assetId, "mch_player_module_fin_crown")
                && EqualsIgnoreCase(jointName, "j_fin_fold"))
            {
                // Compact heat-fin crown vents gently outward [0, +8] deg.
                rule = MakeRule(
                    SecondaryJointMotionKind.HingeRadial,
                    Vector3.forward,
                    speed: 1.4f,
                    amplitude: 8f,
                    phase: 0f,
                    useExplicitPhase: true,
                    unidirectional: true);
                return true;
            }

            // =========================================================================
            // 3. Bosses & Enemies (audit_enm_bos.json)
            // =========================================================================

            if (EqualsIgnoreCase(assetId, "bos_whitetide_homecoming_core")
                && EqualsIgnoreCase(jointName, "j_gimbal_spin"))
            {
                // Outer gimbal rocks gently around its fixed +/-Z trunnion stanchion axis; inner j_core_spin spins +X.
                rule = MakeRule(
                    SecondaryJointMotionKind.SwingPitch,
                    Vector3.forward,
                    speed: 1.1f,
                    amplitude: 10f,
                    phase: 0f,
                    sign: 1f,
                    useExplicitPhase: true);
                return true;
            }

            if (EqualsIgnoreCase(assetId, "bos_overclocked_mainframe_body"))
            {
                if (StartsWithIgnoreCase(jointName, "j_shield_door_"))
                {
                    Vector3 outZ = localPos.z >= 0f ? Vector3.forward : Vector3.back;
                    rule = MakeRule(
                        SecondaryJointMotionKind.SlideOutward,
                        outZ,
                        speed: 1.25f,
                        amplitude: 0.05f,
                        phase: 0f,
                        useExplicitPhase: true,
                        unidirectional: true);
                    return true;
                }
                if (StartsWithIgnoreCase(jointName, "j_vent_wing_"))
                {
                    rule = MakeStaticRule();
                    return true;
                }
            }

            if (EqualsIgnoreCase(assetId, "bos_pristine_baptistery_body")
                && StartsWithIgnoreCase(jointName, "j_shutter_"))
            {
                rule = MakeRadialHingeRule(amplitude: 7f, speed: 1.2f, phase: 0f);
                return true;
            }

            if (EqualsIgnoreCase(assetId, "bos_whitetide_homecoming_shield_fuse")
                && StartsWithIgnoreCase(jointName, "j_shutter_"))
            {
                rule = MakeRadialHingeRule(amplitude: 6f, speed: 1.2f, phase: 0f);
                return true;
            }

            if (EqualsIgnoreCase(assetId, "bos_whitetide_homecoming_shield_limiter")
                && StartsWithIgnoreCase(jointName, "j_cowl_"))
            {
                rule = MakeRadialHingeRule(amplitude: 10f, speed: 1.3f, phase: 0f);
                return true;
            }

            if (EqualsIgnoreCase(assetId, "bos_whitetide_homecoming_beacon")
                && EqualsIgnoreCase(jointName, "j_gimbal_spin"))
            {
                rule = MakeStaticRule();
                return true;
            }

            if (EqualsIgnoreCase(assetId, "bos_whitetide_homecoming_fortress"))
            {
                if (ContainsIgnoreCase(jointName, "turret") && ContainsIgnoreCase(jointName, "_yaw"))
                {
                    rule = MakeRule(
                        SecondaryJointMotionKind.SwingYaw,
                        Vector3.up,
                        speed: 1.15f,
                        amplitude: 25f,
                        phase: slotIdx * 1.15f,
                        sign: 1f,
                        useExplicitPhase: true);
                    return true;
                }
                if (StartsWithIgnoreCase(jointName, "j_petal_") || StartsWithIgnoreCase(jointName, "j_shield_"))
                {
                    rule = MakeRadialHingeRule(amplitude: 6f, speed: 1.3f, phase: 0f);
                    return true;
                }
            }

            if (EqualsIgnoreCase(assetId, "bos_whitetide_homecoming_hull")
                && StartsWithIgnoreCase(jointName, "j_petal_"))
            {
                rule = MakeStaticRule();
                return true;
            }

            if (EqualsIgnoreCase(assetId, "bos_silent_overmind_body")
                && StartsWithIgnoreCase(jointName, "j_petal_"))
            {
                rule = MakeRadialHingeRule(amplitude: 6f, speed: 1.2f, phase: 0f);
                return true;
            }

            if (EqualsIgnoreCase(assetId, "bos_silent_overmind_requirement_2")
                && StartsWithIgnoreCase(jointName, "j_fin_"))
            {
                rule = MakeRadialHingeRule(amplitude: 10f, speed: 1.35f, phase: 0f);
                return true;
            }

            if (EqualsIgnoreCase(assetId, "bos_pristine_baptistery_pump_oil")
                && EqualsIgnoreCase(jointName, "j_pump_piston"))
            {
                rule = MakeStaticRule();
                return true;
            }

            if (MatchesBase(assetId, "enm_silent_decoy_relay")
                && EqualsIgnoreCase(jointName, "j_mast_lift"))
            {
                // Bounded upward telescoping [0, +0.06m] so base skirt remains seated inside tripod collar.
                rule = MakeRule(
                    SecondaryJointMotionKind.SlideOutward,
                    Vector3.up,
                    speed: 1.8f,
                    amplitude: 0.06f,
                    phase: 0f,
                    useExplicitPhase: true,
                    unidirectional: true);
                return true;
            }

            if ((MatchesBase(assetId, "enm_overclocked_compute_node")
                 || MatchesBase(assetId, "enm_overclocked_runaway_compute_elite")
                 || MatchesBase(assetId, "enm_overclocked_mirror"))
                && EqualsIgnoreCase(jointName, "j_fin_fold"))
            {
                rule = MakeStaticRule();
                return true;
            }

            if (MatchesBase(assetId, "enm_foundry_mine_layer")
                && EqualsIgnoreCase(jointName, "j_chute_fold"))
            {
                rule = MakeRule(
                    SecondaryJointMotionKind.HingeRadial,
                    Vector3.forward,
                    speed: 1.25f,
                    amplitude: 5f,
                    phase: 0f,
                    useExplicitPhase: true,
                    unidirectional: true);
                return true;
            }

            if (MatchesBase(assetId, "enm_neutral_decoy_terminal")
                && StartsWithIgnoreCase(jointName, "j_jaw_"))
            {
                // Bear-trap jaws snap UPWARD off ground (l at +Z rotates around -X; r at -Z rotates around +X).
                Vector3 upwardAxis = localPos.z >= 0f ? Vector3.left : Vector3.right;
                rule = MakeRule(
                    SecondaryJointMotionKind.HingeRadial,
                    upwardAxis,
                    speed: 1.5f,
                    amplitude: 12f,
                    phase: 0f,
                    useExplicitPhase: true,
                    unidirectional: true);
                return true;
            }

            if (MatchesBase(assetId, "enm_whitetide_landing_pod")
                && StartsWithIgnoreCase(jointName, "j_petal_"))
            {
                rule = MakeRadialHingeRule(amplitude: 6f, speed: 1.25f, phase: 0f);
                return true;
            }

            if (MatchesBase(assetId, "enm_whitetide_strike_beacon")
                && StartsWithIgnoreCase(jointName, "j_petal_"))
            {
                rule = MakeRadialHingeRule(amplitude: 12f, speed: 1.3f, phase: 0f);
                return true;
            }

            if ((MatchesBase(assetId, "enm_foundry_armor_machine")
                 || MatchesBase(assetId, "enm_foundry_siege_elite"))
                && EqualsIgnoreCase(jointName, "j_shield_fold"))
            {
                // Front +X dozer blade pitches UPWARD around +Z (never dips below ground plane).
                rule = MakeRule(
                    SecondaryJointMotionKind.HingeRadial,
                    Vector3.forward,
                    speed: 1.25f,
                    amplitude: 5f,
                    phase: 0f,
                    useExplicitPhase: true,
                    unidirectional: true);
                return true;
            }

            if (MatchesBase(assetId, "enm_silent_echo_hunter")
                && StartsWithIgnoreCase(jointName, "j_prong_"))
            {
                rule = MakeRule(
                    SecondaryJointMotionKind.SwingYaw,
                    Vector3.up,
                    speed: 2.0f,
                    amplitude: 5f,
                    phase: 0f,
                    sign: isRight ? -1f : 1f,
                    useExplicitPhase: true);
                return true;
            }

            if (MatchesBase(assetId, "enm_pristine_sprayer")
                && StartsWithIgnoreCase(jointName, "j_boom_"))
            {
                rule = MakeRule(
                    SecondaryJointMotionKind.SwingYaw,
                    Vector3.up,
                    speed: 1.8f,
                    amplitude: 8f,
                    phase: 0f,
                    sign: isRight ? -1f : 1f,
                    useExplicitPhase: true);
                return true;
            }

            if (MatchesBase(assetId, "enm_whitetide_cleaner_drone")
                && StartsWithIgnoreCase(jointName, "j_wing_"))
            {
                rule = MakeRadialHingeRule(amplitude: 4f, speed: 1.4f, phase: 0f);
                return true;
            }

            if (MatchesBase(assetId, "enm_whitetide_guard_drone_elite")
                && StartsWithIgnoreCase(jointName, "j_shield_"))
            {
                rule = MakeRadialHingeRule(amplitude: 6f, speed: 1.4f, phase: 0f);
                return true;
            }

            if (MatchesBase(assetId, "enm_whitetide_orbital_anchor")
                && StartsWithIgnoreCase(jointName, "j_anchor_"))
            {
                rule = MakeStaticRule();
                return true;
            }

            return false;
        }

        private static ArtJointMotionRule MakeStaticRule()
        {
            return new ArtJointMotionRule
            {
                Kind = SecondaryJointMotionKind.StaticIntentional,
                Axis = Vector3.up,
                Speed = 0f,
                Amplitude = 0f,
                Sign = 1f,
            };
        }

        private static ArtJointMotionRule MakeRadialHingeRule(float amplitude, float speed, float phase)
        {
            return new ArtJointMotionRule
            {
                Kind = SecondaryJointMotionKind.HingeRadial,
                Axis = Vector3.zero,
                Speed = speed,
                Amplitude = amplitude,
                Phase = phase,
                Sign = 1f,
                UseExplicitAxis = false,
                UseExplicitPhase = true,
                Unidirectional = true,
            };
        }

        private static ArtJointMotionRule MakeRule(
            SecondaryJointMotionKind kind,
            Vector3 axis,
            float speed,
            float amplitude,
            float phase = 0f,
            float sign = 1f,
            bool useExplicitPhase = false,
            bool unidirectional = false)
        {
            return new ArtJointMotionRule
            {
                Kind = kind,
                Axis = axis,
                Speed = speed,
                Amplitude = amplitude,
                Phase = phase,
                Sign = sign,
                UseExplicitAxis = axis.sqrMagnitude > 1e-5f,
                UseExplicitPhase = useExplicitPhase,
                Unidirectional = unidirectional,
            };
        }

        private static string NormalizeAssetName(string raw)
        {
            if (string.IsNullOrEmpty(raw))
            {
                return string.Empty;
            }

            string s = raw;
            if (s.EndsWith("(Clone)", StringComparison.Ordinal))
            {
                s = s.Substring(0, s.Length - 7);
            }
            if (s.StartsWith("Preview_SideBySide_", StringComparison.OrdinalIgnoreCase))
            {
                s = s.Substring(19);
            }
            else if (s.StartsWith("Preview_HiPoly_", StringComparison.OrdinalIgnoreCase))
            {
                s = s.Substring(15);
            }
            else if (s.StartsWith("Preview_", StringComparison.OrdinalIgnoreCase))
            {
                s = s.Substring(8);
            }
            else if (s.StartsWith("Audit_", StringComparison.OrdinalIgnoreCase))
            {
                s = s.Substring(6);
            }
            return s;
        }

        private static bool IsCanonicalAssetId(string name)
        {
            if (string.IsNullOrEmpty(name))
            {
                return false;
            }
            for (int i = 0; i < CanonicalAssetPrefixes.Length; i++)
            {
                if (name.StartsWith(CanonicalAssetPrefixes[i], StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            return false;
        }

        private static bool MatchesBase(string assetId, string stemWithoutBase)
        {
            if (EqualsIgnoreCase(assetId, stemWithoutBase))
            {
                return true;
            }
            if (assetId.Length == stemWithoutBase.Length + 5
                && assetId.StartsWith(stemWithoutBase, StringComparison.OrdinalIgnoreCase)
                && assetId.EndsWith("_base", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            return false;
        }

        private static bool IsRightSide(string name, float modelZ)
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

        private static bool EqualsIgnoreCase(string a, string b)
        {
            return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        }

        private static bool StartsWithIgnoreCase(string text, string prefix)
        {
            return text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        }

        private static bool ContainsIgnoreCase(string text, string token)
        {
            return text.IndexOf(token, StringComparison.OrdinalIgnoreCase) >= 0;
        }
    }
}
