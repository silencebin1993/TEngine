// PL-VEH-06 → production/design/presentation-track/handoff/PL-VEH-06.md
using System;
using System.Collections.Generic;
using Unity.Mathematics;

namespace BinGames.Presentation
{
    public sealed class ChassisPresentationProfile
    {
        public string Id;
        public string ContactKind;
        public float WheelRadius = 0.35f;
        public float WheelBase = 1.6f;
        public float TrackWidth = 1.4f;
        public float MaxSteerDeg = 35f;
        public float HoverHeight = 0.25f;
        public float HoverFreqHz = 0.6f;
        public bool Reserved;
    }

    /// <summary>
    /// PL-VEH-06 底盘读法档位注册表与纯数学驱动核（4 线上 + 3 预留 + 数据驱动可扩展 RegisterProfile）。
    /// </summary>
    public static class ChassisProfileRegistry
    {
        private static readonly Dictionary<string, ChassisPresentationProfile> Profiles =
            new Dictionary<string, ChassisPresentationProfile>(StringComparer.OrdinalIgnoreCase);

        static ChassisProfileRegistry()
        {
            RegisterDefaults();
        }

        public static void RegisterDefaults()
        {
            Profiles.Clear();
            RegisterProfile(new ChassisPresentationProfile { Id = "wheel", ContactKind = "wheel", WheelRadius = 0.35f, MaxSteerDeg = 35f });
            RegisterProfile(new ChassisPresentationProfile { Id = "track", ContactKind = "track", WheelRadius = 0.30f, TrackWidth = 1.4f, MaxSteerDeg = 0f });
            RegisterProfile(new ChassisPresentationProfile { Id = "hover", ContactKind = "hover", HoverHeight = 0.25f, HoverFreqHz = 0.6f });
            RegisterProfile(new ChassisPresentationProfile { Id = "fixed", ContactKind = "fixed", WheelRadius = 0f, MaxSteerDeg = 0f });
            RegisterProfile(new ChassisPresentationProfile { Id = "legged", ContactKind = "legged", Reserved = true });
            RegisterProfile(new ChassisPresentationProfile { Id = "air", ContactKind = "air", HoverHeight = 1.2f, Reserved = true });
            RegisterProfile(new ChassisPresentationProfile { Id = "hull", ContactKind = "hull", Reserved = true });
        }

        public static void RegisterProfile(ChassisPresentationProfile profile)
        {
            if (profile != null && !string.IsNullOrEmpty(profile.Id))
            {
                Profiles[profile.Id] = profile;
            }
        }

        public static ChassisPresentationProfile GetOrFallback(string id)
        {
            if (!string.IsNullOrEmpty(id) && Profiles.TryGetValue(id, out ChassisPresentationProfile p)) return p;
            return Profiles["wheel"];
        }

        public static bool Contains(string id) => !string.IsNullOrEmpty(id) && Profiles.ContainsKey(id);

        public static float ComputeWheelRollRad(float travelDist, float radius) =>
            radius > 1e-4f ? travelDist / radius : 0f;

        public static float ClampSteerDeg(float steerDeg, float maxSteerDeg = 35f) =>
            math.clamp(steerDeg, -maxSteerDeg, maxSteerDeg);

        public static void ComputeTrackSpeeds(float moveSpeed, float turnRateRad, float trackWidth, out float left, out float right)
        {
            float diff = turnRateRad * trackWidth * 0.5f;
            left = moveSpeed - diff;
            right = moveSpeed + diff;
        }
    }
}
