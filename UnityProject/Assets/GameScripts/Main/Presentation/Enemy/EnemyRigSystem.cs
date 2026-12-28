// PL-VEH-08 → production/design/presentation-track/handoff/PL-VEH-08.md
using System;
using Unity.Mathematics;

namespace BinGames.Presentation
{
    public enum EnemyFactionId : byte
    {
        Silent = 0,
        Foundry = 1,
        Clarity = 2,
        Overclock = 3,
        Fleet = 4,
    }

    public readonly struct EnemyFactionMotionProfile
    {
        public readonly EnemyFactionId Faction;
        public readonly float HoverHeight;
        public readonly float ForwardLeanDeg;
        public readonly float ChargeRecoilMeters;
        public readonly float DeploySinkMeters;
        public readonly float RevealFromScaleY;
        public readonly float AaElevationDeg;

        public EnemyFactionMotionProfile(EnemyFactionId faction, float hoverHeight, float forwardLeanDeg,
            float chargeRecoilMeters, float deploySinkMeters, float revealFromScaleY, float aaElevationDeg)
        {
            Faction = faction;
            HoverHeight = hoverHeight;
            ForwardLeanDeg = forwardLeanDeg;
            ChargeRecoilMeters = chargeRecoilMeters;
            DeploySinkMeters = deploySinkMeters;
            RevealFromScaleY = revealFromScaleY;
            AaElevationDeg = aaElevationDeg;
        }
    }

    /// <summary>
    /// PL-VEH-08 敌方五阵营动作与姿态档（AOT，共享给实例化与 GameObject 敌人路径）。
    /// </summary>
    public static class EnemyRigSystem
    {
        public const float EliteScaleMul = 1.15f;
        public const float BossScaleMul = 1.60f;
        public const float BossPhasePulseSeconds = 0.40f;
        public const float AirborneMinHeight = 0.60f;

        public static readonly EnemyFactionMotionProfile[] Profiles =
        {
            new EnemyFactionMotionProfile(EnemyFactionId.Silent,    0.00f,  0f, 0.00f, 0.00f, 0.20f,  0f),
            new EnemyFactionMotionProfile(EnemyFactionId.Foundry,   0.00f,  2f, 0.14f, 0.08f, 1.00f, 65f),
            new EnemyFactionMotionProfile(EnemyFactionId.Clarity,   0.00f,  0f, 0.05f, 0.04f, 1.00f,  0f),
            new EnemyFactionMotionProfile(EnemyFactionId.Overclock, 0.00f,  6f, 0.08f, 0.00f, 1.00f,  0f),
            new EnemyFactionMotionProfile(EnemyFactionId.Fleet,     0.75f,  0f, 0.06f, 0.00f, 1.00f,  0f),
        };

        public static EnemyFactionMotionProfile GetProfile(EnemyFactionId faction)
        {
            int idx = (int)faction;
            return idx >= 0 && idx < Profiles.Length ? Profiles[idx] : Profiles[1];
        }

        public static EnemyFactionId ParseFaction(string silhouetteOrFaction)
        {
            if (string.IsNullOrEmpty(silhouetteOrFaction)) return EnemyFactionId.Foundry;
            if (silhouetteOrFaction.StartsWith("silent", StringComparison.OrdinalIgnoreCase) || silhouetteOrFaction.Contains("_silent_"))
                return EnemyFactionId.Silent;
            if (silhouetteOrFaction.StartsWith("clarity", StringComparison.OrdinalIgnoreCase) || silhouetteOrFaction.Contains("_clarity_"))
                return EnemyFactionId.Clarity;
            if (silhouetteOrFaction.StartsWith("oc_", StringComparison.OrdinalIgnoreCase) || silhouetteOrFaction.StartsWith("overclock", StringComparison.OrdinalIgnoreCase) || silhouetteOrFaction.Contains("_oc_"))
                return EnemyFactionId.Overclock;
            if (silhouetteOrFaction.StartsWith("fleet", StringComparison.OrdinalIgnoreCase) || silhouetteOrFaction.Contains("_fleet_"))
                return EnemyFactionId.Fleet;
            return EnemyFactionId.Foundry;
        }

        public static string ResolveFormKey(string silhouetteKey)
        {
            FormLibrary.EnsureInitialized();
            if (string.IsNullOrEmpty(silhouetteKey)) return "raider_generic";
            if (silhouetteKey.StartsWith("enm_", StringComparison.Ordinal)) return silhouetteKey;
            string prefixed = "enm_" + silhouetteKey;
            if (FormLibrary.GetFormId(prefixed) != 0) return prefixed;
            // Fallback aliases for GameObject silhouette keys
            if (silhouetteKey.StartsWith("oc_", StringComparison.Ordinal)) return "enm_oc_runner";
            if (silhouetteKey.StartsWith("fleet_", StringComparison.Ordinal)) return "enm_fleet_skiff";
            if (silhouetteKey.StartsWith("silent_", StringComparison.Ordinal)) return "enm_silent_scout";
            if (silhouetteKey.StartsWith("clarity_", StringComparison.Ordinal)) return "enm_clarity_sprayer";
            return "enm_foundry_crawler";
        }

        public static float ComputeScale(bool isElite, bool isBoss) =>
            isBoss ? BossScaleMul : (isElite ? EliteScaleMul : 1.0f);

        public static float3 ComputePoseOffset(EnemyFactionId faction, bool airborne, bool deployed,
            float reveal01, float charge01, float bossPhasePulse01)
        {
            EnemyFactionMotionProfile p = GetProfile(faction);
            float y = airborne ? math.max(AirborneMinHeight, p.HoverHeight) : p.HoverHeight;
            if (deployed) y -= p.DeploySinkMeters;
            if (bossPhasePulse01 > 0f) y -= math.sin(bossPhasePulse01 * math.PI) * 0.18f;
            float z = -p.ChargeRecoilMeters * math.clamp(charge01, 0f, 1f);
            float x = 0f;
            // Reveal rise for silent stalker
            if (faction == EnemyFactionId.Silent && reveal01 < 1f)
            {
                y -= (1f - math.clamp(reveal01, 0f, 1f)) * 0.35f;
            }
            return new float3(x, y, z);
        }
    }
}
