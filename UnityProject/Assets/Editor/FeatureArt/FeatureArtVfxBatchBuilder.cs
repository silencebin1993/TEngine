using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using GameLogic.ArtBinding;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

namespace BinGames.EditorTools.FeatureArt
{
    /// <summary>
    /// 批量生成 63 个 URP 池化 VFX Prefab（纯命令行 -executeMethod 入口，严禁注册菜单项）。
    /// 严格对齐 <see cref="FeatureArtVfxPool"/> 池化契约：playOnAwake=true、stopAction=None、零 Missing、enableInstancing=true。
    /// 幂等覆写以保留既有 .meta GUID，并输出绑定 manifest 供 BatchBindSlotsFromCommandLine 使用。
    /// </summary>
    public static class FeatureArtVfxBatchBuilder
    {
        const string SharedTexDir = "Assets/GameRes/Raw/Effects/Textures";
        const string SoftGlowPath = SharedTexDir + "/vfx_soft_glow.png";
        const string RingMaskPath = SharedTexDir + "/vfx_ring_mask.png";
        const string SparkStreakPath = SharedTexDir + "/vfx_spark_streak.png";
        const string ManifestOutPath = "G:/AI-Work/Temp/rodin_batch_landing/m6_non3d/bind_vfx_63.json";
        const string ParticlesUnlitShaderName = "Universal Render Pipeline/Particles/Unlit";
        const string FallbackUnlitShaderName = "Universal Render Pipeline/Unlit";

        enum VfxArchetype
        {
            RingPulse,
            BeamStreak,
            ProjectileTracer,
            BurstExplosion,
            PlumeColumn,
            WeatherCurtain,
            GroundArea,
            ElectricArc,
        }

        readonly struct VfxPreset
        {
            public readonly VfxArchetype Archetype;
            public readonly Color Primary;
            public readonly Color Secondary;
            public readonly float Scale;
            public readonly float Duration;
            public readonly bool Looping;
            public readonly bool Additive;

            public VfxPreset(VfxArchetype archetype, Color primary, Color secondary, float scale, float duration, bool looping, bool additive)
            {
                Archetype = archetype;
                Primary = primary;
                Secondary = secondary;
                Scale = scale;
                Duration = duration;
                Looping = looping;
                Additive = additive;
            }
        }

        [Serializable]
        sealed class BindManifest
        {
            public List<BindManifestEntry> bindings = new List<BindManifestEntry>();
        }

        [Serializable]
        sealed class BindManifestEntry
        {
            public string slotId;
            public string assetPath;
            public string location;
        }

        public static void BuildFromCommandLine()
        {
            try
            {
                var shader = Shader.Find(ParticlesUnlitShaderName) ?? Shader.Find(FallbackUnlitShaderName);
                if (shader == null)
                {
                    Debug.LogError($"[VFX_BATCH_FAIL] 找不到有效 URP 粒子着色器：{ParticlesUnlitShaderName}");
                    ExitBatch(1);
                    return;
                }

                EnsureAssetFolder(SharedTexDir);
                var softGlow = EnsureProceduralTexture(SoftGlowPath, 128, 128, DrawSoftGlow);
                var ringMask = EnsureProceduralTexture(RingMaskPath, 128, 128, DrawRingMask);
                var sparkStreak = EnsureProceduralTexture(SparkStreakPath, 128, 64, DrawSparkStreak);
                AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);

                softGlow = AssetDatabase.LoadAssetAtPath<Texture2D>(SoftGlowPath) ?? softGlow;
                ringMask = AssetDatabase.LoadAssetAtPath<Texture2D>(RingMaskPath) ?? ringMask;
                sparkStreak = AssetDatabase.LoadAssetAtPath<Texture2D>(SparkStreakPath) ?? sparkStreak;

                var catalog = FeatureArtCatalogIO.Load();
                var pooledSlots = (catalog?.slots ?? new List<FeatureArtSlot>())
                    .Where(s => s != null && !s.retired && string.Equals(s.bindKind, "PooledPrefab", StringComparison.Ordinal))
                    .OrderBy(s => s.key, StringComparer.Ordinal)
                    .ToList();

                if (pooledSlots.Count == 0)
                {
                    Debug.LogError("[VFX_BATCH_FAIL] catalog 中未找到任何 PooledPrefab 槽位。");
                    ExitBatch(1);
                    return;
                }

                var manifest = new BindManifest();
                var builtCount = 0;
                foreach (var slot in pooledSlots)
                {
                    var key = slot.key;
                    var folderHint = string.IsNullOrWhiteSpace(slot.folderHint) ? "Assets/GameRes/Raw/Effects" : slot.folderHint.Replace('\\', '/').TrimEnd('/');
                    var pkgDir = $"{folderHint}/{key}";
                    EnsureAssetFolder(pkgDir);

                    var preset = ResolvePreset(key);
                    var mainTex = PickTextureForArchetype(preset.Archetype, softGlow, ringMask, sparkStreak);
                    var matPath = $"{pkgDir}/{key}_mat.mat";
                    var mat = EnsureParticleMaterial(matPath, $"{key}_mat", shader, mainTex, preset.Primary, preset.Additive);

                    var ringMatPath = $"{pkgDir}/{key}_ring_mat.mat";
                    Material ringMat = null;
                    if (NeedsSecondaryRing(preset.Archetype))
                    {
                        ringMat = EnsureParticleMaterial(ringMatPath, $"{key}_ring_mat", shader, ringMask, preset.Secondary, preset.Additive);
                    }

                    var prefabPath = $"{pkgDir}/{key}.prefab";
                    var root = new GameObject(key);
                    try
                    {
                        ConfigureRootParticle(root, preset, mat);
                        if (ringMat != null)
                        {
                            var child = new GameObject("RingLayer");
                            child.transform.SetParent(root.transform, false);
                            ConfigureRingParticle(child, preset, ringMat);
                        }

                        var saved = PrefabUtility.SaveAsPrefabAsset(root, prefabPath);
                        if (saved == null)
                        {
                            Debug.LogError($"[VFX_BATCH_FAIL] SaveAsPrefabAsset 失败：{prefabPath}");
                            ExitBatch(1);
                            return;
                        }
                    }
                    finally
                    {
                        UnityEngine.Object.DestroyImmediate(root);
                    }

                    manifest.bindings.Add(new BindManifestEntry
                    {
                        slotId = slot.id,
                        assetPath = prefabPath,
                        location = key,
                    });
                    builtCount++;
                }

                AssetDatabase.SaveAssets();
                AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);

                var manifestDir = Path.GetDirectoryName(ManifestOutPath);
                if (!string.IsNullOrEmpty(manifestDir))
                {
                    Directory.CreateDirectory(manifestDir);
                }
                File.WriteAllText(ManifestOutPath, JsonUtility.ToJson(manifest, true) + "\n");

                Debug.Log($"[VFX_BATCH_OK] built={builtCount} shader={shader.name} manifest={ManifestOutPath}");
                ExitBatch(0);
            }
            catch (Exception e)
            {
                Debug.LogError($"[VFX_BATCH_FAIL] {e}");
                ExitBatch(1);
            }
        }

        static bool NeedsSecondaryRing(VfxArchetype a) =>
            a == VfxArchetype.BurstExplosion || a == VfxArchetype.ElectricArc || a == VfxArchetype.RingPulse;

        static Texture2D PickTextureForArchetype(VfxArchetype a, Texture2D glow, Texture2D ring, Texture2D streak)
        {
            switch (a)
            {
                case VfxArchetype.RingPulse:
                    return ring;
                case VfxArchetype.BeamStreak:
                case VfxArchetype.ProjectileTracer:
                case VfxArchetype.WeatherCurtain:
                    return streak;
                default:
                    return glow;
            }
        }

        static void ConfigureRootParticle(GameObject go, VfxPreset p, Material mat)
        {
            var ps = go.AddComponent<ParticleSystem>();
            var main = ps.main;
            main.playOnAwake = true;
            main.loop = p.Looping;
            main.duration = p.Duration;
            main.stopAction = ParticleSystemStopAction.None;
            main.simulationSpace = ParticleSystemSimulationSpace.Local;
            main.startColor = new ParticleSystem.MinMaxGradient(p.Primary, p.Secondary);
            main.maxParticles = 64;

            var emission = ps.emission;
            var shape = ps.shape;
            var col = ps.colorOverLifetime;
            col.enabled = true;
            var grad = new Gradient();
            grad.SetKeys(
                new[] { new GradientColorKey(p.Primary, 0f), new GradientColorKey(p.Secondary, 1f) },
                new[] { new GradientAlphaKey(0f, 0f), new GradientAlphaKey(0.95f, 0.15f), new GradientAlphaKey(0f, 1f) });
            col.color = grad;

            var sizeOverLife = ps.sizeOverLifetime;
            sizeOverLife.enabled = true;

            var renderer = go.GetComponent<ParticleSystemRenderer>();
            renderer.sharedMaterial = mat;
            renderer.shadowCastingMode = ShadowCastingMode.Off;
            renderer.receiveShadows = false;
            renderer.enableGPUInstancing = true;

            switch (p.Archetype)
            {
                case VfxArchetype.RingPulse:
                    main.startLifetime = p.Duration;
                    main.startSpeed = 0f;
                    main.startSize = p.Scale;
                    emission.rateOverTime = p.Looping ? 2f : 0f;
                    if (!p.Looping) emission.SetBursts(new[] { new ParticleSystem.Burst(0f, 1) });
                    shape.shapeType = ParticleSystemShapeType.Circle;
                    shape.radius = 0.05f * p.Scale;
                    sizeOverLife.size = new ParticleSystem.MinMaxCurve(1f, AnimationCurve.EaseInOut(0f, 0.25f, 1f, 1.35f));
                    renderer.renderMode = ParticleSystemRenderMode.HorizontalBillboard;
                    break;

                case VfxArchetype.BeamStreak:
                    main.startLifetime = Mathf.Min(p.Duration, 0.45f);
                    main.startSpeed = 0.1f;
                    main.startSize = 0.35f * p.Scale;
                    emission.rateOverTime = p.Looping ? 18f : 0f;
                    if (!p.Looping) emission.SetBursts(new[] { new ParticleSystem.Burst(0f, 6) });
                    shape.shapeType = ParticleSystemShapeType.Box;
                    shape.scale = new Vector3(0.08f, 0.08f, 2.2f * p.Scale);
                    sizeOverLife.size = new ParticleSystem.MinMaxCurve(1f, AnimationCurve.EaseInOut(0f, 1.1f, 1f, 0.4f));
                    renderer.renderMode = ParticleSystemRenderMode.Stretch;
                    renderer.lengthScale = 3.2f;
                    renderer.velocityScale = 0.4f;
                    break;

                case VfxArchetype.ProjectileTracer:
                    main.startLifetime = 0.32f;
                    main.startSpeed = 2.8f * p.Scale;
                    main.startSize = 0.28f * p.Scale;
                    emission.rateOverTime = p.Looping ? 24f : 0f;
                    if (!p.Looping) emission.SetBursts(new[] { new ParticleSystem.Burst(0f, 5) });
                    shape.shapeType = ParticleSystemShapeType.Cone;
                    shape.angle = 8f;
                    shape.radius = 0.06f;
                    sizeOverLife.size = new ParticleSystem.MinMaxCurve(1f, AnimationCurve.EaseInOut(0f, 1f, 1f, 0.15f));
                    renderer.renderMode = ParticleSystemRenderMode.Stretch;
                    renderer.lengthScale = 2.6f;
                    renderer.velocityScale = 0.25f;
                    break;

                case VfxArchetype.BurstExplosion:
                    main.startLifetime = new ParticleSystem.MinMaxCurve(0.25f, 0.65f);
                    main.startSpeed = new ParticleSystem.MinMaxCurve(1.4f * p.Scale, 3.8f * p.Scale);
                    main.startSize = new ParticleSystem.MinMaxCurve(0.22f * p.Scale, 0.58f * p.Scale);
                    emission.rateOverTime = 0f;
                    emission.SetBursts(new[] { new ParticleSystem.Burst(0f, 18) });
                    shape.shapeType = ParticleSystemShapeType.Sphere;
                    shape.radius = 0.12f * p.Scale;
                    sizeOverLife.size = new ParticleSystem.MinMaxCurve(1f, AnimationCurve.EaseInOut(0f, 1f, 1f, 0.05f));
                    renderer.renderMode = ParticleSystemRenderMode.Billboard;
                    break;

                case VfxArchetype.PlumeColumn:
                    main.startLifetime = new ParticleSystem.MinMaxCurve(0.6f, 1.3f);
                    main.startSpeed = new ParticleSystem.MinMaxCurve(0.6f * p.Scale, 1.6f * p.Scale);
                    main.startSize = new ParticleSystem.MinMaxCurve(0.28f * p.Scale, 0.68f * p.Scale);
                    main.gravityModifier = -0.18f;
                    emission.rateOverTime = 16f;
                    shape.shapeType = ParticleSystemShapeType.Cone;
                    shape.angle = 18f;
                    shape.radius = 0.25f * p.Scale;
                    sizeOverLife.size = new ParticleSystem.MinMaxCurve(1f, AnimationCurve.EaseInOut(0f, 0.5f, 1f, 1.4f));
                    renderer.renderMode = ParticleSystemRenderMode.Billboard;
                    break;

                case VfxArchetype.WeatherCurtain:
                    main.startLifetime = new ParticleSystem.MinMaxCurve(0.8f, 1.6f);
                    main.startSpeed = 4.5f;
                    main.startSize = new ParticleSystem.MinMaxCurve(0.18f * p.Scale, 0.42f * p.Scale);
                    main.maxParticles = 96;
                    emission.rateOverTime = 42f;
                    shape.shapeType = ParticleSystemShapeType.Box;
                    shape.scale = new Vector3(12f, 0.5f, 12f);
                    go.transform.localPosition = new Vector3(0f, 6f, 0f);
                    sizeOverLife.size = new ParticleSystem.MinMaxCurve(1f, AnimationCurve.Linear(0f, 1f, 1f, 0.8f));
                    renderer.renderMode = ParticleSystemRenderMode.Stretch;
                    renderer.lengthScale = 2.8f;
                    renderer.velocityScale = 0.15f;
                    break;

                case VfxArchetype.GroundArea:
                    main.startLifetime = p.Duration;
                    main.startSpeed = 0.05f;
                    main.startSize = p.Scale;
                    emission.rateOverTime = p.Looping ? 4f : 0f;
                    if (!p.Looping) emission.SetBursts(new[] { new ParticleSystem.Burst(0f, 2) });
                    shape.shapeType = ParticleSystemShapeType.Circle;
                    shape.radius = 0.2f * p.Scale;
                    sizeOverLife.size = new ParticleSystem.MinMaxCurve(1f, AnimationCurve.EaseInOut(0f, 0.8f, 1f, 1.1f));
                    renderer.renderMode = ParticleSystemRenderMode.HorizontalBillboard;
                    break;

                case VfxArchetype.ElectricArc:
                    main.startLifetime = new ParticleSystem.MinMaxCurve(0.18f, 0.42f);
                    main.startSpeed = new ParticleSystem.MinMaxCurve(1.2f * p.Scale, 2.8f * p.Scale);
                    main.startSize = new ParticleSystem.MinMaxCurve(0.18f * p.Scale, 0.46f * p.Scale);
                    emission.rateOverTime = p.Looping ? 20f : 0f;
                    if (!p.Looping) emission.SetBursts(new[] { new ParticleSystem.Burst(0f, 12) });
                    shape.shapeType = ParticleSystemShapeType.Sphere;
                    shape.radius = 0.35f * p.Scale;
                    sizeOverLife.size = new ParticleSystem.MinMaxCurve(1f, AnimationCurve.EaseInOut(0f, 1f, 1f, 0.1f));
                    renderer.renderMode = ParticleSystemRenderMode.Stretch;
                    renderer.lengthScale = 2.2f;
                    renderer.velocityScale = 0.2f;
                    break;
            }
        }

        static void ConfigureRingParticle(GameObject go, VfxPreset p, Material ringMat)
        {
            var ps = go.AddComponent<ParticleSystem>();
            var main = ps.main;
            main.playOnAwake = true;
            main.loop = p.Looping;
            main.duration = p.Duration;
            main.startLifetime = Mathf.Max(0.35f, p.Duration * 0.85f);
            main.startSpeed = 0f;
            main.startSize = p.Scale * 1.4f;
            main.stopAction = ParticleSystemStopAction.None;
            main.startColor = p.Secondary;
            main.maxParticles = 8;

            var emission = ps.emission;
            emission.rateOverTime = p.Looping ? 1.5f : 0f;
            if (!p.Looping) emission.SetBursts(new[] { new ParticleSystem.Burst(0f, 1) });

            var col = ps.colorOverLifetime;
            col.enabled = true;
            var grad = new Gradient();
            grad.SetKeys(
                new[] { new GradientColorKey(p.Secondary, 0f), new GradientColorKey(p.Primary, 1f) },
                new[] { new GradientAlphaKey(0.9f, 0f), new GradientAlphaKey(0f, 1f) });
            col.color = grad;

            var size = ps.sizeOverLifetime;
            size.enabled = true;
            size.size = new ParticleSystem.MinMaxCurve(1f, AnimationCurve.EaseInOut(0f, 0.3f, 1f, 1.5f));

            var renderer = go.GetComponent<ParticleSystemRenderer>();
            renderer.sharedMaterial = ringMat;
            renderer.renderMode = ParticleSystemRenderMode.HorizontalBillboard;
            renderer.shadowCastingMode = ShadowCastingMode.Off;
            renderer.receiveShadows = false;
            renderer.enableGPUInstancing = true;
        }

        static VfxPreset ResolvePreset(string key)
        {
            var k = (key ?? "").ToLowerInvariant();
            Color Hex(string h) => ColorUtility.TryParseHtmlString(h, out var c) ? c : Color.white;

            // Logistics
            if (k == "vfx_logistics_block_marker") return new VfxPreset(VfxArchetype.RingPulse, Hex("#F59E0B"), Hex("#EF4444"), 0.9f, 1.0f, true, false);
            if (k == "vfx_logistics_frozen") return new VfxPreset(VfxArchetype.GroundArea, Hex("#7DD3FC"), Hex("#E0F2FE"), 0.9f, 1.2f, true, false);
            if (k == "vfx_logistics_leak") return new VfxPreset(VfxArchetype.PlumeColumn, Hex("#F97316"), Hex("#78350F"), 0.7f, 1.0f, true, false);

            // Weather
            if (k == "vfx_weather_acid_rain") return new VfxPreset(VfxArchetype.WeatherCurtain, Hex("#A3E635"), Hex("#4D7C0F"), 0.9f, 1.5f, true, false);
            if (k == "vfx_weather_sandstorm") return new VfxPreset(VfxArchetype.WeatherCurtain, Hex("#D9A05B"), Hex("#92400E"), 1.3f, 1.8f, true, false);
            if (k == "vfx_weather_cold_wave") return new VfxPreset(VfxArchetype.WeatherCurtain, Hex("#BAE6FD"), Hex("#38BDF8"), 1.0f, 1.6f, true, false);

            // Signal & faction captures
            if (k == "vfx_signal_uplink") return new VfxPreset(VfxArchetype.ElectricArc, Hex("#38BDF8"), Hex("#E0F2FE"), 1.0f, 0.7f, false, true);
            if (k == "vfx_signal_leave") return new VfxPreset(VfxArchetype.RingPulse, Hex("#94A3B8"), Hex("#38BDF8"), 0.9f, 0.55f, false, true);
            if (k == "vfx_signal_coverage") return new VfxPreset(VfxArchetype.RingPulse, Hex("#22D3EE"), Hex("#0284C7"), 2.4f, 1.6f, true, true);
            if (k == "vfx_signal_disconnect") return new VfxPreset(VfxArchetype.ElectricArc, Hex("#F87171"), Hex("#7F1D1D"), 0.9f, 0.5f, false, true);
            if (k == "vfx_signal_hop") return new VfxPreset(VfxArchetype.BeamStreak, Hex("#67E8F9"), Hex("#3B82F6"), 1.2f, 0.6f, false, true);
            if (k == "vfx_signal_blackout") return new VfxPreset(VfxArchetype.ElectricArc, Hex("#A855F7"), Hex("#312E81"), 1.8f, 1.2f, false, false);
            if (k == "vfx_signal_ghost_capture") return new VfxPreset(VfxArchetype.ElectricArc, Hex("#C084FC"), Hex("#6366F1"), 1.3f, 1.0f, true, true);
            if (k == "vfx_signal_root_capture") return new VfxPreset(VfxArchetype.ElectricArc, Hex("#FDE68A"), Hex("#F8FAFC"), 1.6f, 1.2f, true, true);
            if (k == "vfx_signal_recapture") return new VfxPreset(VfxArchetype.RingPulse, Hex("#2DD4BF"), Hex("#38BDF8"), 1.3f, 0.8f, false, true);

            // Warnings
            if (k == "vfx_warning_ground") return new VfxPreset(VfxArchetype.RingPulse, Hex("#E5484D"), Hex("#FCA5A5"), 2.2f, 0.9f, true, true);
            if (k == "vfx_warning_line") return new VfxPreset(VfxArchetype.BeamStreak, Hex("#E5484D"), Hex("#FB7185"), 1.1f, 0.8f, true, true);
            if (k == "vfx_warning_orbital") return new VfxPreset(VfxArchetype.RingPulse, Hex("#F5E1A4"), Hex("#E5484D"), 3.0f, 1.2f, true, true);
            if (k == "vfx_warning_worm") return new VfxPreset(VfxArchetype.PlumeColumn, Hex("#A8A29E"), Hex("#E5484D"), 1.4f, 0.9f, true, false);

            // Carriers & Attacks
            if (k == "vfx_carrier_projectile") return new VfxPreset(VfxArchetype.ProjectileTracer, Hex("#FDE047"), Hex("#F97316"), 0.8f, 0.4f, false, true);
            if (k == "vfx_carrier_beam") return new VfxPreset(VfxArchetype.BeamStreak, Hex("#FB923C"), Hex("#FEF08A"), 1.0f, 0.5f, true, true);
            if (k == "vfx_carrier_heavy") return new VfxPreset(VfxArchetype.ProjectileTracer, Hex("#F97316"), Hex("#DC2626"), 1.4f, 0.6f, false, true);
            if (k == "vfx_carrier_repair") return new VfxPreset(VfxArchetype.BeamStreak, Hex("#6FE3B0"), Hex("#A7F3D0"), 0.9f, 0.6f, true, true);
            if (k == "vfx_carrier_melee") return new VfxPreset(VfxArchetype.ElectricArc, Hex("#E2E8F0"), Hex("#38BDF8"), 1.2f, 0.35f, false, true);
            if (k == "vfx_carrier_drone") return new VfxPreset(VfxArchetype.ProjectileTracer, Hex("#38BDF8"), Hex("#BAE6FD"), 0.7f, 0.5f, true, true);
            if (k == "vfx_carrier_field") return new VfxPreset(VfxArchetype.RingPulse, Hex("#38BDF8"), Hex("#A5F3FC"), 1.9f, 1.4f, true, true);
            if (k == "vfx_carrier_area") return new VfxPreset(VfxArchetype.GroundArea, Hex("#84CC16"), Hex("#14B8A6"), 2.0f, 1.5f, true, false);
            if (k == "vfx_attack_muzzle") return new VfxPreset(VfxArchetype.ProjectileTracer, Hex("#FEF08A"), Hex("#FB923C"), 0.75f, 0.25f, false, true);
            if (k == "vfx_attack_hit") return new VfxPreset(VfxArchetype.BurstExplosion, Hex("#FDBA74"), Hex("#FFFFFF"), 0.65f, 0.35f, false, true);
            if (k == "vfx_attack_explosion") return new VfxPreset(VfxArchetype.BurstExplosion, Hex("#F97316"), Hex("#EF4444"), 1.4f, 0.7f, false, true);
            if (k == "vfx_attack_overheat") return new VfxPreset(VfxArchetype.PlumeColumn, Hex("#EF4444"), Hex("#6B7280"), 0.8f, 0.9f, true, false);
            if (k == "vfx_attack_fuse_trace") return new VfxPreset(VfxArchetype.BeamStreak, Hex("#FACC15"), Hex("#F97316"), 0.85f, 0.2f, false, true);

            // Statuses
            if (k == "vfx_status_burning") return new VfxPreset(VfxArchetype.PlumeColumn, Hex("#F97316"), Hex("#FDE047"), 0.85f, 0.9f, true, true);
            if (k == "vfx_status_oiled") return new VfxPreset(VfxArchetype.GroundArea, Hex("#27272A"), Hex("#52525B"), 1.0f, 1.2f, true, false);
            if (k == "vfx_status_wet") return new VfxPreset(VfxArchetype.GroundArea, Hex("#38BDF8"), Hex("#0284C7"), 1.0f, 1.2f, true, false);
            if (k == "vfx_status_frozen") return new VfxPreset(VfxArchetype.GroundArea, Hex("#BAE6FD"), Hex("#7DD3FC"), 1.0f, 1.2f, true, false);
            if (k == "vfx_status_shocked") return new VfxPreset(VfxArchetype.ElectricArc, Hex("#C084FC"), Hex("#67E8F9"), 0.95f, 0.7f, true, true);
            if (k == "vfx_status_slow") return new VfxPreset(VfxArchetype.GroundArea, Hex("#94A3B8"), Hex("#64748B"), 1.0f, 1.2f, true, false);
            if (k == "vfx_status_acid") return new VfxPreset(VfxArchetype.PlumeColumn, Hex("#A3E635"), Hex("#4D7C0F"), 0.85f, 1.0f, true, false);
            if (k == "vfx_status_charged") return new VfxPreset(VfxArchetype.ElectricArc, Hex("#38BDF8"), Hex("#FDE047"), 0.95f, 0.8f, true, true);
            if (k == "vfx_status_magnetized") return new VfxPreset(VfxArchetype.ElectricArc, Hex("#818CF8"), Hex("#38BDF8"), 1.0f, 0.9f, true, true);
            if (k == "vfx_status_reclaim") return new VfxPreset(VfxArchetype.PlumeColumn, Hex("#34D399"), Hex("#A7F3D0"), 0.85f, 0.9f, true, true);
            if (k == "vfx_status_execute") return new VfxPreset(VfxArchetype.BurstExplosion, Hex("#EF4444"), Hex("#FDE047"), 1.15f, 0.55f, false, true);
            if (k == "vfx_status_deflect") return new VfxPreset(VfxArchetype.ElectricArc, Hex("#F8FAFC"), Hex("#67E8F9"), 0.95f, 0.4f, false, true);

            // Reactions
            if (k == "vfx_reaction_steam") return new VfxPreset(VfxArchetype.PlumeColumn, Hex("#E2E8F0"), Hex("#94A3B8"), 1.2f, 1.0f, false, false);
            if (k == "vfx_reaction_deflagrate") return new VfxPreset(VfxArchetype.BurstExplosion, Hex("#FB923C"), Hex("#FACC15"), 1.5f, 0.65f, false, true);
            if (k == "vfx_reaction_short_circuit") return new VfxPreset(VfxArchetype.ElectricArc, Hex("#A855F7"), Hex("#38BDF8"), 1.1f, 0.55f, false, true);
            if (k == "vfx_reaction_brittle") return new VfxPreset(VfxArchetype.ElectricArc, Hex("#BAE6FD"), Hex("#E2E8F0"), 1.0f, 0.5f, false, true);
            if (k == "vfx_reaction_sticky") return new VfxPreset(VfxArchetype.GroundArea, Hex("#A16207"), Hex("#451A03"), 1.2f, 1.1f, false, false);
            if (k == "vfx_reaction_electrolysis") return new VfxPreset(VfxArchetype.ElectricArc, Hex("#22D3EE"), Hex("#A3E635"), 1.15f, 0.65f, false, true);
            if (k == "vfx_reaction_insulate") return new VfxPreset(VfxArchetype.GroundArea, Hex("#CBD5E1"), Hex("#64748B"), 1.1f, 0.9f, false, false);
            if (k == "vfx_reaction_thermal_shock") return new VfxPreset(VfxArchetype.BurstExplosion, Hex("#38BDF8"), Hex("#F97316"), 1.3f, 0.6f, false, true);
            if (k == "vfx_reaction_acid_burn") return new VfxPreset(VfxArchetype.PlumeColumn, Hex("#A3E635"), Hex("#F97316"), 1.1f, 0.85f, false, true);
            if (k == "vfx_reaction_circuit_fuse") return new VfxPreset(VfxArchetype.ElectricArc, Hex("#FB7185"), Hex("#C084FC"), 1.25f, 0.6f, false, true);
            if (k == "vfx_reaction_cement") return new VfxPreset(VfxArchetype.GroundArea, Hex("#A8A29E"), Hex("#57534E"), 1.2f, 1.0f, false, false);
            if (k == "vfx_reaction_dissolve") return new VfxPreset(VfxArchetype.PlumeColumn, Hex("#84CC16"), Hex("#10B981"), 1.05f, 0.85f, false, false);
            if (k == "vfx_reaction_annihilate") return new VfxPreset(VfxArchetype.BurstExplosion, Hex("#FFFFFF"), Hex("#A855F7"), 1.7f, 0.75f, false, true);
            if (k == "vfx_reaction_vitrify") return new VfxPreset(VfxArchetype.GroundArea, Hex("#FDE68A"), Hex("#7DD3FC"), 1.2f, 0.95f, false, true);
            if (k == "vfx_reaction_silt") return new VfxPreset(VfxArchetype.GroundArea, Hex("#78716C"), Hex("#44403C"), 1.2f, 1.0f, false, false);
            if (k == "vfx_reaction_chain_rust") return new VfxPreset(VfxArchetype.ElectricArc, Hex("#B45309"), Hex("#D97706"), 1.2f, 0.7f, false, false);
            if (k == "vfx_reaction_marked_hop") return new VfxPreset(VfxArchetype.ElectricArc, Hex("#38BDF8"), Hex("#F472B6"), 1.1f, 0.5f, false, true);
            if (k == "vfx_reaction_molten_overload") return new VfxPreset(VfxArchetype.BurstExplosion, Hex("#EF4444"), Hex("#FDE047"), 1.55f, 0.7f, false, true);
            if (k == "vfx_reaction_fuel_blast") return new VfxPreset(VfxArchetype.BurstExplosion, Hex("#F97316"), Hex("#DC2626"), 1.8f, 0.8f, false, true);

            return new VfxPreset(VfxArchetype.BurstExplosion, Hex("#38BDF8"), Hex("#FFFFFF"), 1.0f, 0.6f, false, true);
        }

        static Material EnsureParticleMaterial(string matPath, string matName, Shader shader, Texture2D tex, Color color, bool additive)
        {
            var mat = AssetDatabase.LoadAssetAtPath<Material>(matPath);
            if (mat == null)
            {
                mat = new Material(shader) { name = matName };
                AssetDatabase.CreateAsset(mat, matPath);
                mat = AssetDatabase.LoadAssetAtPath<Material>(matPath);
            }
            else if (mat.shader != shader)
            {
                mat.shader = shader;
            }

            mat.enableInstancing = true;
            mat.renderQueue = (int)RenderQueue.Transparent;
            mat.SetOverrideTag("RenderType", "Transparent");

            if (mat.HasProperty("_BaseMap")) mat.SetTexture("_BaseMap", tex);
            if (mat.HasProperty("_MainTex")) mat.SetTexture("_MainTex", tex);
            if (mat.HasProperty("_BaseColor")) mat.SetColor("_BaseColor", color);
            if (mat.HasProperty("_Color")) mat.SetColor("_Color", color);
            if (mat.HasProperty("_Surface")) mat.SetFloat("_Surface", 1f);
            if (mat.HasProperty("_Blend")) mat.SetFloat("_Blend", additive ? 2f : 0f);
            if (mat.HasProperty("_ZWrite")) mat.SetFloat("_ZWrite", 0f);
            if (mat.HasProperty("_Cull")) mat.SetFloat("_Cull", 0f);
            if (mat.HasProperty("_SrcBlend")) mat.SetFloat("_SrcBlend", (float)BlendMode.SrcAlpha);
            if (mat.HasProperty("_DstBlend")) mat.SetFloat("_DstBlend", (float)(additive ? BlendMode.One : BlendMode.OneMinusSrcAlpha));

            mat.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
            if (additive)
            {
                mat.EnableKeyword("_BLENDMODE_ADD");
                mat.DisableKeyword("_BLENDMODE_ALPHA");
            }
            else
            {
                mat.EnableKeyword("_BLENDMODE_ALPHA");
                mat.DisableKeyword("_BLENDMODE_ADD");
            }

            EditorUtility.SetDirty(mat);
            return mat;
        }

        static Texture2D EnsureProceduralTexture(string assetPath, int w, int h, Func<float, float, Color> pixelFunc)
        {
            var abs = AbsFromAsset(assetPath);
            var tex = new Texture2D(w, h, TextureFormat.RGBA32, false, false);
            var pixels = new Color[w * h];
            for (var y = 0; y < h; y++)
            {
                var v = (y + 0.5f) / h;
                for (var x = 0; x < w; x++)
                {
                    var u = (x + 0.5f) / w;
                    pixels[y * w + x] = pixelFunc(u, v);
                }
            }
            tex.SetPixels(pixels);
            tex.Apply();
            File.WriteAllBytes(abs, tex.EncodeToPNG());
            UnityEngine.Object.DestroyImmediate(tex);

            AssetDatabase.ImportAsset(assetPath, ImportAssetOptions.ForceUpdate);
            if (AssetImporter.GetAtPath(assetPath) is TextureImporter ti)
            {
                ti.textureType = TextureImporterType.Default;
                ti.sRGBTexture = true;
                ti.alphaIsTransparency = true;
                ti.wrapMode = TextureWrapMode.Clamp;
                ti.mipmapEnabled = true;
                ti.SaveAndReimport();
            }

            return AssetDatabase.LoadAssetAtPath<Texture2D>(assetPath);
        }

        static Color DrawSoftGlow(float u, float v)
        {
            var dx = (u - 0.5f) * 2f;
            var dy = (v - 0.5f) * 2f;
            var r = Mathf.Sqrt(dx * dx + dy * dy);
            var a = Mathf.Clamp01(1f - r);
            a = a * a * (1.25f - 0.25f * a);
            return new Color(1f, 1f, 1f, Mathf.Clamp01(a));
        }

        static Color DrawRingMask(float u, float v)
        {
            var dx = (u - 0.5f) * 2f;
            var dy = (v - 0.5f) * 2f;
            var r = Mathf.Sqrt(dx * dx + dy * dy);
            var dist = Mathf.Abs(r - 0.78f);
            var a = Mathf.Clamp01(1f - dist / 0.14f);
            a = a * a;
            return new Color(1f, 1f, 1f, a);
        }

        static Color DrawSparkStreak(float u, float v)
        {
            var dx = (u - 0.5f) * 2f;
            var dy = (v - 0.5f) * 2f;
            var d = Mathf.Sqrt(dx * dx * 1.1f + dy * dy * 5.2f);
            var a = Mathf.Clamp01(1f - d);
            a = Mathf.Pow(a, 1.8f);
            return new Color(1f, 1f, 1f, a);
        }

        static void EnsureAssetFolder(string assetFolder)
        {
            assetFolder = assetFolder.Replace('\\', '/').TrimEnd('/');
            if (AssetDatabase.IsValidFolder(assetFolder))
            {
                return;
            }

            var parts = assetFolder.Split('/');
            var cur = parts[0];
            for (var i = 1; i < parts.Length; i++)
            {
                var next = cur + "/" + parts[i];
                if (!AssetDatabase.IsValidFolder(next))
                {
                    AssetDatabase.CreateFolder(cur, parts[i]);
                }

                cur = next;
            }
        }

        static string AbsFromAsset(string assetPath)
        {
            var p = (assetPath ?? "").Replace('\\', '/');
            var proj = Directory.GetParent(Application.dataPath)?.FullName ?? "";
            return Path.GetFullPath(Path.Combine(proj, p));
        }

        static void ExitBatch(int code)
        {
            if (Application.isBatchMode)
            {
                EditorApplication.Exit(code);
            }
        }
    }
}
