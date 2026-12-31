// M5 / PL-EVT-01 Event 8: Faction Boss phase shifts and 5-stage return megastructure visual.
using System;
using System.Collections.Generic;
using BinGames.Presentation;
using BinGames.Sim;
using GameLogic.View.Presentation.Vfx;
using UnityEngine;

namespace GameLogic.View.Presentation.Events
{
    /// <summary>
    /// Faction boss phase shift + 5-stage return megastructure visual:
    /// - Boss phase shift: faction-colored telegraph ring (&gt;= 0.8 s, pulse &lt;= 2.5 Hz),
    ///   expanding shockwave ring, and deterministic ejecting detachable armor debris chunks;
    /// - Megastructure stages 1..5: progressive tier beacon lighting, orbital rings, and rising core column
    ///   using exclusively shared materials + shared MaterialPropertyBlock (zero cloned materials).
    /// Zero colliders, zero cloned materials, zero GC when idle.
    /// </summary>
    public sealed class BossMegaEventVisual : IWorldEventVisual
    {
        public const float DefaultTelegraphSeconds = 0.9f;
        public const float PhaseShockwaveSeconds = 0.9f;
        public const float MaxBossPulseHz = 2.5f;
        public const float PhasePulseHz = 2.4f;
        public const float MegaPulseHz = 1.6f;
        public const float GroundY = 0.10f;
        public const int DetachChunkCount = 6;
        public const int MaxMegastructureStages = 5;

        private static readonly Color SilentColor = new Color(0.56f, 0.36f, 1.0f, 0.92f);
        private static readonly Color FoundryColor = new Color(1.0f, 0.48f, 0.14f, 0.92f);
        private static readonly Color ClarityColor = new Color(0.28f, 0.92f, 0.56f, 0.92f);
        private static readonly Color OverclockColor = new Color(1.0f, 0.24f, 0.46f, 0.92f);
        private static readonly Color FleetColor = new Color(0.88f, 0.96f, 1.0f, 0.94f);
        private static readonly Color NeutralBossColor = new Color(0.95f, 0.72f, 0.24f, 0.92f);

        private static readonly Color MegaBaseColor = new Color(0.32f, 0.36f, 0.42f, 1.0f);
        private static readonly Color MegaLitColor = new Color(0.26f, 0.92f, 1.0f, 0.96f);
        private static readonly Color MegaApexColor = new Color(1.0f, 0.86f, 0.44f, 0.96f);
        private static readonly Color MegaDimColor = new Color(0.20f, 0.24f, 0.30f, 0.65f);

        private struct DetachedChunk
        {
            public GameObject Go;
            public Renderer Renderer;
            public Vector3 StartWorldPos;
            public Vector3 Velocity;
        }

        private struct BossShiftEntry
        {
            public string BossId;
            public string Faction;
            public int Phase;
            public Color FactionColor;
            public Vector3 WorldPos;
            public double StartSeconds;
            public float TelegraphSeconds;
            public float TotalDuration;
            public bool ImpactFired;
            public GameObject BossModelGo;
            public ArtSecondaryJointRig BossJointRig;
            public GameObject RingGo;
            public Renderer RingRenderer;
            public DetachedChunk[] Chunks;
        }

        private readonly List<BossShiftEntry> _shifts = new List<BossShiftEntry>(4);

        private GameObject _megaFormalGo;
        private ArtSecondaryJointRig _megaJointRig;
        private int _megaFormalBuiltStage;
        private GameObject _megaPlinthGo;
        private readonly GameObject[] _megaPylons = new GameObject[MaxMegastructureStages];
        private readonly Renderer[] _megaPylonRenderers = new Renderer[MaxMegastructureStages];
        private readonly GameObject[] _megaRings = new GameObject[3];
        private readonly Renderer[] _megaRingRenderers = new Renderer[3];
        private GameObject _megaCoreColumnGo;
        private Renderer _megaCoreColumnRenderer;

        private Vector3 _megaWorldPos;
        private int _megaStage;
        private bool _enabled = true;

        public string EventId => WorldEventIds.BossMega;

        public bool Enabled
        {
            get => _enabled;
            set
            {
                if (_enabled == value)
                {
                    return;
                }
                _enabled = value;
                if (!_enabled)
                {
                    Clear();
                }
            }
        }

        public int ActiveObjectCount { get; private set; }
        public int MegastructureStage => _megaStage;
        public float MegastructureElevation { get; private set; }
        public float LastTelegraphSeconds { get; private set; }
        public float LastPulseHz { get; private set; }
        public int PhaseShiftCount { get; private set; }
        public int ActiveShiftCount => _shifts.Count;
        public Color LastFactionColor { get; private set; }

        /// <summary>Returns the canonical faction accent color token (shared across all boss visuals).</summary>
        public static Color GetFactionColor(string faction)
        {
            if (string.IsNullOrEmpty(faction))
            {
                return NeutralBossColor;
            }
            string lower = faction.ToLowerInvariant();
            if (lower.Contains("silent")) return SilentColor;
            if (lower.Contains("foundry") || lower.Contains("ember")) return FoundryColor;
            if (lower.Contains("clarity") || lower.Contains("chemical")) return ClarityColor;
            if (lower.Contains("overclock")) return OverclockColor;
            if (lower.Contains("fleet") || lower.Contains("whitetide") || lower.Contains("baptism")) return FleetColor;
            return NeutralBossColor;
        }

        /// <summary>Triggers a faction boss phase shift with telegraph &gt;= 0.8 s, pulse &lt;= 2.5 Hz, and ejected debris.</summary>
        public void TriggerBossPhaseShift(
            string bossId,
            string faction,
            Vector3 pos,
            int phase,
            double nowSeconds,
            float telegraphSeconds = DefaultTelegraphSeconds,
            bool spawnStandaloneModel = true)
        {
            if (!_enabled)
            {
                return;
            }

            float safeTelegraph = WorldEventVisualBase.ClampTelegraphSeconds(telegraphSeconds);
            float safeHz = Mathf.Min(WorldEventVisualBase.ClampPulseHz(PhasePulseHz), MaxBossPulseHz);
            Color factionColor = GetFactionColor(faction);

            LastTelegraphSeconds = safeTelegraph;
            LastPulseHz = safeHz;
            LastFactionColor = factionColor;
            PhaseShiftCount++;

            VfxCueBinding.SpawnByPrefab(
                "vfx_warning_ground",
                VfxPriority.P0_AlertBoss,
                pos + Vector3.up * GroundY,
                3.4f,
                safeTelegraph,
                ProceduralVfxRecipe.WarningCircle);

            GameObject ringGo = WorldEventVisualBase.CreateVisualObject(
                "BossPhaseWarnRing",
                WorldEventVisualBase.GetRingMesh(32, 0.62f, 1.0f),
                WorldEventVisualBase.SharedRingMaterial,
                factionColor);
            ringGo.transform.position = ViewOrigin.ToView(pos + Vector3.up * GroundY);
            ringGo.transform.localScale = new Vector3(4.9f, 1f, 4.9f);

            var chunks = new DetachedChunk[DetachChunkCount];
            for (int i = 0; i < DetachChunkCount; i++)
            {
                float angle = i * (Mathf.PI * 2f / DetachChunkCount) + phase * 0.4f;
                Vector3 dir = new Vector3(Mathf.Cos(angle), 0.75f + (i % 2) * 0.35f, Mathf.Sin(angle));
                GameObject chunkGo = WorldEventVisualBase.CreateVisualObject(
                    "BossDetachChunk",
                    WorldEventVisualBase.GetBoxMesh(),
                    WorldEventVisualBase.SharedLitMaterial,
                    factionColor);
                chunkGo.transform.position = ViewOrigin.ToView(pos + Vector3.up * 1.4f);
                chunkGo.transform.localScale = new Vector3(0.7f, 0.45f, 0.55f);
                chunkGo.SetActive(false);

                chunks[i] = new DetachedChunk
                {
                    Go = chunkGo,
                    Renderer = chunkGo.GetComponent<Renderer>(),
                    StartWorldPos = pos + Vector3.up * 1.4f,
                    Velocity = dir * (4.8f + (i % 3) * 1.4f),
                };
            }

            GameObject bossModelGo = spawnStandaloneModel
                ? WorldEventVisualBase.TryInstantiateFormalPrefab(
                    WorldEventVisualBase.BossPrefabPathForFaction(faction),
                    $"BossFormal_{faction}")
                : null;
            ArtSecondaryJointRig bossJointRig = null;
            if (bossModelGo != null)
            {
                bossModelGo.transform.position = ViewOrigin.ToView(pos);
                bossJointRig = new ArtSecondaryJointRig();
                if (bossJointRig.Bind(bossModelGo.transform) == 0)
                {
                    bossJointRig = null;
                }
                ActiveObjectCount++;
            }

            _shifts.Add(new BossShiftEntry
            {
                BossId = bossId ?? string.Empty,
                Faction = faction ?? string.Empty,
                Phase = phase,
                FactionColor = factionColor,
                WorldPos = pos,
                StartSeconds = nowSeconds,
                TelegraphSeconds = safeTelegraph,
                TotalDuration = safeTelegraph + PhaseShockwaveSeconds,
                ImpactFired = false,
                BossModelGo = bossModelGo,
                BossJointRig = bossJointRig,
                RingGo = ringGo,
                RingRenderer = ringGo.GetComponent<Renderer>(),
                Chunks = chunks,
            });
            ActiveObjectCount += 1 + DetachChunkCount;
        }

        /// <summary>Updates the 5-stage return megastructure visual (stage 0 clears, stages 1..5 light up/elevate).</summary>
        public void SetMegastructureStage(int stage, Vector3 pos, double nowSeconds)
        {
            if (!_enabled)
            {
                return;
            }
            if (stage <= 0)
            {
                DestroyMegastructureObjects();
                _megaStage = 0;
                MegastructureElevation = 0f;
                WorldEventVisualBase.DestroyEventsRootIfEmpty();
                return;
            }

            _megaStage = Mathf.Clamp(stage, 1, MaxMegastructureStages);
            _megaWorldPos = pos;
            LastPulseHz = Mathf.Min(WorldEventVisualBase.ClampPulseHz(MegaPulseHz), MaxBossPulseHz);

            EnsureMegastructureObjects();
            UpdateMegastructureTransforms(nowSeconds, flashReduced: false);
        }

        public void Tick(double nowSeconds, float dt, bool flashReduced)
        {
            if (_shifts.Count == 0 && _megaStage <= 0)
            {
                return;
            }

            bool anyRemoved = false;
            float bossHz = Mathf.Min(WorldEventVisualBase.ClampPulseHz(PhasePulseHz), MaxBossPulseHz);

            for (int i = _shifts.Count - 1; i >= 0; i--)
            {
                BossShiftEntry entry = _shifts[i];
                double elapsed = nowSeconds - entry.StartSeconds;
                if (elapsed >= entry.TotalDuration)
                {
                    DestroyShiftObjects(in entry);
                    _shifts.RemoveAt(i);
                    anyRemoved = true;
                    continue;
                }

                if (entry.BossJointRig != null && dt > 0f)
                {
                    entry.BossJointRig.Update(dt, applyTransforms: true);
                }

                if (elapsed < entry.TelegraphSeconds)
                {
                    float pulse = WorldEventVisualBase.EvaluatePulse01(nowSeconds, bossHz, flashReduced);
                    float progress = Mathf.Clamp01((float)(elapsed / entry.TelegraphSeconds));
                    float radius = Mathf.Lerp(4.8f, 5.8f, progress);
                    if (entry.RingGo != null)
                    {
                        entry.RingGo.transform.localScale = new Vector3(radius, 1f, radius);
                    }
                    if (entry.RingRenderer != null)
                    {
                        Color wc = entry.FactionColor;
                        wc.a = WorldEventVisualBase.ApplyFlashAlpha(0.45f + 0.45f * pulse, flashReduced);
                        WorldEventVisualBase.ApplyColor(entry.RingRenderer, wc, wc * 1.15f);
                    }
                }
                else
                {
                    if (!entry.ImpactFired)
                    {
                        entry.ImpactFired = true;
                        VfxCueBinding.SpawnByPrefab(
                            "vfx_attack_explosion",
                            VfxPriority.P0_AlertBoss,
                            entry.WorldPos + Vector3.up * GroundY,
                            3.8f,
                            PhaseShockwaveSeconds,
                            ProceduralVfxRecipe.Ring);
                        for (int c = 0; c < entry.Chunks.Length; c++)
                        {
                            if (entry.Chunks[c].Go != null)
                            {
                                entry.Chunks[c].Go.SetActive(true);
                            }
                        }
                    }

                    float post = (float)(elapsed - entry.TelegraphSeconds);
                    float t = Mathf.Clamp01(post / PhaseShockwaveSeconds);
                    float fade = 1f - t;

                    if (entry.RingGo != null)
                    {
                        float shockRadius = Mathf.Lerp(5.0f, 7.6f, t);
                        entry.RingGo.transform.localScale = new Vector3(shockRadius, 1f, shockRadius);
                    }
                    if (entry.RingRenderer != null)
                    {
                        Color sc = entry.FactionColor;
                        sc.a = WorldEventVisualBase.ApplyFlashAlpha(0.95f * fade, flashReduced);
                        WorldEventVisualBase.ApplyColor(entry.RingRenderer, sc, sc * 1.35f);
                    }

                    for (int c = 0; c < entry.Chunks.Length; c++)
                    {
                        DetachedChunk chunk = entry.Chunks[c];
                        if (chunk.Go == null)
                        {
                            continue;
                        }
                        Vector3 cp = chunk.StartWorldPos + chunk.Velocity * post + Vector3.down * (6.2f * post * post);
                        if (cp.y < GroundY)
                        {
                            cp.y = GroundY;
                        }
                        chunk.Go.transform.position = ViewOrigin.ToView(cp);
                        chunk.Go.transform.localRotation = Quaternion.Euler(post * 160f, c * 60f + post * 120f, post * 90f);
                        if (chunk.Renderer != null)
                        {
                            Color dc = entry.FactionColor;
                            dc.a = WorldEventVisualBase.ApplyFlashAlpha(fade, flashReduced);
                            WorldEventVisualBase.ApplyColor(chunk.Renderer, dc);
                        }
                    }
                    _shifts[i] = entry;
                }
            }

            if (_megaStage > 0 && (_megaFormalGo != null || _megaPlinthGo != null))
            {
                if (_megaJointRig != null && dt > 0f)
                {
                    _megaJointRig.Update(dt, applyTransforms: true);
                }
                UpdateMegastructureTransforms(nowSeconds, flashReduced);
            }

            if (anyRemoved && _shifts.Count == 0 && _megaStage <= 0)
            {
                WorldEventVisualBase.DestroyEventsRootIfEmpty();
            }
        }

        public void Clear()
        {
            for (int i = 0; i < _shifts.Count; i++)
            {
                BossShiftEntry entry = _shifts[i];
                DestroyShiftObjects(in entry);
            }
            _shifts.Clear();

            DestroyMegastructureObjects();
            _megaStage = 0;
            MegastructureElevation = 0f;
            ActiveObjectCount = 0;
            WorldEventVisualBase.DestroyEventsRootIfEmpty();
        }

        private void EnsureMegastructureObjects()
        {
            // 按阶段 1..5 切换对应的正式 3D 返航巨构模型（bld_player_megastructure_{foundation,energy,antenna,calibration,ignition}）
            int stageIdx = Mathf.Clamp(_megaStage - 1, 0, WorldEventVisualBase.MegastructureStagePrefabPaths.Length - 1);
            if (_megaFormalBuiltStage != _megaStage)
            {
                if (_megaFormalGo != null)
                {
                    _megaJointRig?.Reset();
                    _megaJointRig = null;
                    WorldEventVisualBase.DestroyObjectSafe(_megaFormalGo);
                    _megaFormalGo = null;
                    ActiveObjectCount = Mathf.Max(0, ActiveObjectCount - 1);
                }

                GameObject formal = WorldEventVisualBase.TryInstantiateFormalPrefab(
                    WorldEventVisualBase.MegastructureStagePrefabPaths[stageIdx],
                    $"MegaFormal_Stage{_megaStage}");
                if (formal != null)
                {
                    _megaFormalGo = formal;
                    var megaRig = new ArtSecondaryJointRig();
                    if (megaRig.Bind(formal.transform, includeBuildingJoints: true, isBuildingRoot: true) > 0)
                    {
                        _megaJointRig = megaRig;
                    }
                    _megaFormalBuiltStage = _megaStage;
                    ActiveObjectCount++;
                }
                else
                {
                    _megaFormalBuiltStage = 0;
                }
            }

            if (_megaFormalGo != null)
            {
                // 正式巨构已加载时，叠加顶部渐隐柔光能量束表达阶段能量上升，不生成硬边塑料圆柱
                if (_megaCoreColumnGo == null)
                {
                    _megaCoreColumnGo = WorldEventVisualBase.CreateVisualObject(
                        "MegaCoreColumn",
                        WorldEventVisualBase.GetCylinderMesh(),
                        WorldEventVisualBase.SharedBeamMaterial,
                        MegaLitColor);
                    _megaCoreColumnRenderer = _megaCoreColumnGo.GetComponent<Renderer>();
                    ActiveObjectCount++;
                }
                return;
            }

            if (_megaPlinthGo != null)
            {
                return;
            }

            _megaPlinthGo = WorldEventVisualBase.CreateVisualObject(
                "MegaBasePlinth",
                WorldEventVisualBase.GetCylinderMesh(),
                WorldEventVisualBase.SharedLitMaterial,
                MegaBaseColor);
            ActiveObjectCount++;

            for (int i = 0; i < MaxMegastructureStages; i++)
            {
                GameObject pylonGo = WorldEventVisualBase.CreateVisualObject(
                    "MegaStagePylon",
                    WorldEventVisualBase.GetBoxMesh(),
                    WorldEventVisualBase.SharedGlowMaterial,
                    MegaDimColor);
                _megaPylons[i] = pylonGo;
                _megaPylonRenderers[i] = pylonGo.GetComponent<Renderer>();
                ActiveObjectCount++;
            }

            for (int r = 0; r < _megaRings.Length; r++)
            {
                GameObject ringGo = WorldEventVisualBase.CreateVisualObject(
                    "MegaOrbitalRing",
                    WorldEventVisualBase.GetRingMesh(32, 0.80f, 1.0f),
                    WorldEventVisualBase.SharedGlowMaterial,
                    MegaDimColor);
                _megaRings[r] = ringGo;
                _megaRingRenderers[r] = ringGo.GetComponent<Renderer>();
                ActiveObjectCount++;
            }

            _megaCoreColumnGo = WorldEventVisualBase.CreateVisualObject(
                "MegaCoreColumn",
                WorldEventVisualBase.GetCylinderMesh(),
                WorldEventVisualBase.SharedGlowMaterial,
                MegaLitColor);
            _megaCoreColumnRenderer = _megaCoreColumnGo.GetComponent<Renderer>();
            ActiveObjectCount++;
        }

        private void UpdateMegastructureTransforms(double nowSeconds, bool flashReduced)
        {
            float pulseHz = Mathf.Min(WorldEventVisualBase.ClampPulseHz(MegaPulseHz), MaxBossPulseHz);
            float pulse = WorldEventVisualBase.EvaluatePulse01(nowSeconds, pulseHz, flashReduced);
            float stage01 = (_megaStage - 1) / (float)(MaxMegastructureStages - 1);
            MegastructureElevation = Mathf.Lerp(0.8f, 6.2f, stage01);

            if (_megaFormalGo != null)
            {
                _megaFormalGo.transform.position = ViewOrigin.ToView(_megaWorldPos);
            }

            if (_megaPlinthGo != null)
            {
                _megaPlinthGo.transform.position = ViewOrigin.ToView(_megaWorldPos);
                _megaPlinthGo.transform.localScale = new Vector3(4.6f, 0.9f + _megaStage * 0.25f, 4.6f);
            }

            for (int i = 0; i < MaxMegastructureStages; i++)
            {
                GameObject pylonGo = _megaPylons[i];
                if (pylonGo == null)
                {
                    continue;
                }
                bool lit = i < _megaStage;
                float angle = i * (Mathf.PI * 2f / MaxMegastructureStages);
                float height = lit ? (1.8f + (i + 1) * 0.55f) : 1.1f;
                Vector3 pos = _megaWorldPos + new Vector3(Mathf.Cos(angle) * 3.8f, height * 0.5f, Mathf.Sin(angle) * 3.8f);
                pylonGo.transform.position = ViewOrigin.ToView(pos);
                pylonGo.transform.localScale = new Vector3(0.65f, height, 0.65f);

                Renderer mr = _megaPylonRenderers[i];
                if (mr != null)
                {
                    if (lit)
                    {
                        Color c = _megaStage >= MaxMegastructureStages ? MegaApexColor : MegaLitColor;
                        c.a = WorldEventVisualBase.ApplyFlashAlpha(0.75f + 0.22f * pulse, flashReduced);
                        WorldEventVisualBase.ApplyColor(mr, c, c * 1.35f);
                    }
                    else
                    {
                        WorldEventVisualBase.ApplyColor(mr, MegaDimColor);
                    }
                }
            }

            for (int r = 0; r < _megaRings.Length; r++)
            {
                GameObject ringGo = _megaRings[r];
                if (ringGo == null)
                {
                    continue;
                }
                int requiredStage = r == 0 ? 1 : (r == 1 ? 3 : 4);
                bool active = _megaStage >= requiredStage;
                float ringY = 1.4f + r * 2.1f + MegastructureElevation * 0.35f + (active ? Mathf.Sin((float)(nowSeconds * 1.1) + r) * 0.16f : 0f);
                float ringRadius = 3.2f + r * 0.9f;
                ringGo.transform.position = ViewOrigin.ToView(_megaWorldPos + Vector3.up * ringY);
                ringGo.transform.localRotation = Quaternion.Euler(0f, (float)(nowSeconds * (active ? 18.0 + r * 10.0 : 0.0)), 0f);
                ringGo.transform.localScale = new Vector3(ringRadius, 1f, ringRadius);

                Renderer mr = _megaRingRenderers[r];
                if (mr != null)
                {
                    if (active)
                    {
                        Color c = _megaStage >= MaxMegastructureStages ? MegaApexColor : MegaLitColor;
                        c.a = WorldEventVisualBase.ApplyFlashAlpha(0.68f + 0.26f * pulse, flashReduced);
                        WorldEventVisualBase.ApplyColor(mr, c, c * 1.4f);
                    }
                    else
                    {
                        WorldEventVisualBase.ApplyColor(mr, MegaDimColor);
                    }
                }
            }

            if (_megaCoreColumnGo != null)
            {
                float colHeight = Mathf.Lerp(1.6f, 14.0f, stage01);
                float colWidth = Mathf.Lerp(0.45f, 1.35f, stage01) * (0.94f + 0.12f * pulse);
                _megaCoreColumnGo.transform.position = ViewOrigin.ToView(_megaWorldPos + Vector3.up * 0.6f);
                _megaCoreColumnGo.transform.localScale = new Vector3(colWidth, colHeight, colWidth);
                if (_megaCoreColumnRenderer != null)
                {
                    Color cc = _megaStage >= MaxMegastructureStages ? MegaApexColor : MegaLitColor;
                    cc.a = WorldEventVisualBase.ApplyFlashAlpha(Mathf.Lerp(0.35f, 0.88f, stage01), flashReduced);
                    WorldEventVisualBase.ApplyColor(_megaCoreColumnRenderer, cc, cc * (1.1f + 0.6f * stage01));
                }
            }
        }

        private void DestroyShiftObjects(in BossShiftEntry entry)
        {
            entry.BossJointRig?.Reset();
            if (entry.BossModelGo != null)
            {
                WorldEventVisualBase.DestroyObjectSafe(entry.BossModelGo);
                ActiveObjectCount = Mathf.Max(0, ActiveObjectCount - 1);
            }
            if (entry.RingGo != null)
            {
                WorldEventVisualBase.DestroyObjectSafe(entry.RingGo);
                ActiveObjectCount = Mathf.Max(0, ActiveObjectCount - 1);
            }
            if (entry.Chunks != null)
            {
                for (int i = 0; i < entry.Chunks.Length; i++)
                {
                    if (entry.Chunks[i].Go != null)
                    {
                        WorldEventVisualBase.DestroyObjectSafe(entry.Chunks[i].Go);
                        ActiveObjectCount = Mathf.Max(0, ActiveObjectCount - 1);
                    }
                }
            }
        }

        private void DestroyMegastructureObjects()
        {
            if (_megaFormalGo != null)
            {
                _megaJointRig?.Reset();
                _megaJointRig = null;
                WorldEventVisualBase.DestroyObjectSafe(_megaFormalGo);
                _megaFormalGo = null;
                _megaFormalBuiltStage = 0;
                ActiveObjectCount = Mathf.Max(0, ActiveObjectCount - 1);
            }
            if (_megaPlinthGo != null)
            {
                WorldEventVisualBase.DestroyObjectSafe(_megaPlinthGo);
                _megaPlinthGo = null;
                ActiveObjectCount = Mathf.Max(0, ActiveObjectCount - 1);
            }
            for (int i = 0; i < _megaPylons.Length; i++)
            {
                if (_megaPylons[i] != null)
                {
                    WorldEventVisualBase.DestroyObjectSafe(_megaPylons[i]);
                    _megaPylons[i] = null;
                    _megaPylonRenderers[i] = null;
                    ActiveObjectCount = Mathf.Max(0, ActiveObjectCount - 1);
                }
            }
            for (int r = 0; r < _megaRings.Length; r++)
            {
                if (_megaRings[r] != null)
                {
                    WorldEventVisualBase.DestroyObjectSafe(_megaRings[r]);
                    _megaRings[r] = null;
                    _megaRingRenderers[r] = null;
                    ActiveObjectCount = Mathf.Max(0, ActiveObjectCount - 1);
                }
            }
            if (_megaCoreColumnGo != null)
            {
                WorldEventVisualBase.DestroyObjectSafe(_megaCoreColumnGo);
                _megaCoreColumnGo = null;
                _megaCoreColumnRenderer = null;
                ActiveObjectCount = Mathf.Max(0, ActiveObjectCount - 1);
            }
        }
    }
}
