using System;
using UnityEngine;

namespace BinGames.TerrainVisual.GenV6
{
    /// <summary>地形表现模式（切换前后 Sim 哈希必须逐字节一致）。</summary>
    public enum TerrainVisualMode : byte
    {
        Whitebox = 0,
        Hybrid = 1,
        Formal = 2,
    }

    [Serializable]
    public struct GroundSplatRuntimeData
    {
        public Texture2DArray AlbedoHeightArray;
        public Texture2DArray NormalSmoothAoArray;
        public Texture2D BiomeTerrainLut; // 256x16 RGBA32
        public Material GroundMaterial;
        public Material WaterMaterial;
    }

    [Serializable]
    public struct TrimRenderEntry
    {
        public Mesh Mesh;
        public Material Material;
        public float SinkOffsetY;
        public float MaxScaleJitter;
        public bool IsWhiteboxFallback;
    }

    [Serializable]
    public struct ScatterPoolBlob
    {
        public Mesh[] Meshes;
        public Material Material;
        public float MinSpacingMeters;
        public float MinScale;
        public float MaxScale;
        public bool IsWhiteboxFallback;
    }

    [Serializable]
    public struct LandmarkVisualEntry
    {
        public GameObject Prefab;
        public string YooAssetLocation;
        public byte FallbackWhiteboxKind;
        public bool IsWhiteboxFallback;
    }

    [Serializable]
    public struct DecalRenderEntry
    {
        public Material Material;
        public float FeatherWidthMeters;
        public float DurationSeconds;
        public bool IsWhiteboxFallback;
    }

    [Serializable]
    public struct BiomeAtmosphereOverride
    {
        public Color FogTint;
        public float FogDensityBias;
        public float SunTempShift;
        public float ContrastBoost;
        public float BlendDurationSeconds;
    }

    [Serializable]
    public struct PlanetAtmosphereProfile
    {
        public Color DayFogColor;
        public Color NightFogColor;
        public float SunriseAngleDeg;
        public float NoonAngleDeg;
        public float SunsetAngleDeg;
        public float MinEmissionRatioAtNight; // >= 0.90（红线：严禁压暗单位与地标 Emission）
    }

    /// <summary>
    /// 地形视觉主题只读契约（程序仅面向此接口编程，彻底解耦星球差异与美术加载状态）。
    /// </summary>
    public interface ITerrainVisualTheme
    {
        string PlanetId { get; }
        TerrainVisualMode Mode { get; }
        GroundSplatRuntimeData GroundSplat { get; }
        PlanetAtmosphereProfile Atmosphere { get; }
        bool TryResolveBiomeTint(byte biomeId, out Color tint, out BiomeAtmosphereOverride atmosphereOverride);
        bool TryResolveTrim(byte edgeClass, byte mask16, uint seedHash, out TrimRenderEntry entry);
        bool TryResolveScatterPool(byte biomeId, byte terrainCode, byte hazard, out ScatterPoolBlob blob);
        bool TryResolveLandmark(string semanticTag, byte biomeId, out LandmarkVisualEntry entry);
        bool TryResolveDecal(byte markKind, out DecalRenderEntry entry);
    }
}
