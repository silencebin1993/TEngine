// M5 / PL-EVT-01 Event 7: Endgame Vanguard Flagship silhouette, shadow, bombardment, and disintegration.
using System.Collections.Generic;
using BinGames.Presentation;
using BinGames.Sim;
using GameLogic.View.Presentation.Vfx;
using UnityEngine;

namespace GameLogic.View.Presentation.Events
{
    /// <summary>
    /// Endgame vanguard flagship world visual (strictly never touches HUD or Camera):
    /// - Phase 1: high-altitude hovering giant silhouette + cast ground shadow disc;
    /// - Phase 2+: lowers altitude progressively with phase-shift shockwave ring;
    /// - Bombardment: ground warning circle (&gt;= 0.8 s) + orbital beam strike + shockwave;
    /// - Retreat disintegration: deterministic hull debris scatter + expanding ring, then full cleanup to 0 objects.
    /// Zero colliders, zero cloned materials, zero GC when idle.
    /// </summary>
    public sealed class FlagshipEventVisual : IWorldEventVisual
    {
        public const float Phase1Altitude = 14.0f;
        public const float Phase2Altitude = 6.8f;
        public const float Phase3Altitude = 4.2f;
        public const float Phase4Altitude = 2.6f;
        public const float DefaultBombardmentTelegraphSeconds = 1.0f;
        public const float BombardmentImpactSeconds = 0.65f;
        public const float PhaseShockwaveSeconds = 0.85f;
        public const float DisintegrateSeconds = 1.4f;
        public const float BombardPulseHz = 2.6f;
        public const float GroundShadowY = 0.08f;
        public const int DisintegrateShardCount = 6;

        private static readonly Color HullColor = new Color(0.86f, 0.90f, 0.96f, 0.92f);
        private static readonly Color WingColor = new Color(0.70f, 0.78f, 0.88f, 0.90f);
        private static readonly Color CoreColor = new Color(0.42f, 0.88f, 1.0f, 0.95f);
        private static readonly Color ShadowColor = new Color(0.03f, 0.05f, 0.08f, 0.48f);
        private static readonly Color PhaseRingColor = new Color(0.76f, 0.92f, 1.0f, 0.92f);
        private static readonly Color BombWarnColor = new Color(1.0f, 0.34f, 0.14f, 0.88f);
        private static readonly Color BombBeamColor = new Color(0.95f, 0.98f, 1.0f, 0.85f);
        private static readonly Color DisintegrateRingColor = new Color(1.0f, 0.68f, 0.28f, 0.92f);

        private struct BombardEntry
        {
            public Vector3 TargetWorldPos;
            public double StartSeconds;
            public float TelegraphSeconds;
            public float TotalDuration;
            public bool ImpactFired;
            public GameObject RingGo;
            public Renderer RingRenderer;
            public GameObject BeamGo;
            public Renderer BeamRenderer;
        }

        private struct ShockwaveEntry
        {
            public double StartSeconds;
            public float Duration;
            public float StartRadius;
            public float EndRadius;
            public Color BaseColor;
            public GameObject RingGo;
            public Renderer RingRenderer;
        }

        private struct DebrisShard
        {
            public GameObject Go;
            public Renderer Renderer;
            public Vector3 StartWorldPos;
            public Vector3 Velocity;
        }

        private readonly List<BombardEntry> _bombards = new List<BombardEntry>(6);
        private readonly List<ShockwaveEntry> _shockwaves = new List<ShockwaveEntry>(4);
        private readonly List<DebrisShard> _debris = new List<DebrisShard>(DisintegrateShardCount);

        private GameObject _hullGo;
        private Renderer _hullRenderer;
        private ArtSecondaryJointRig _formalJointRig;
        private bool _usingFormalFlagship;
        private GameObject _leftWingGo;
        private Renderer _leftWingRenderer;
        private GameObject _rightWingGo;
        private Renderer _rightWingRenderer;
        private GameObject _coreGo;
        private Renderer _coreRenderer;
        private GameObject _shadowGo;
        private Renderer _shadowRenderer;

        private Vector3 _anchorWorldPos;
        private float _targetAltitude;
        private double _disintegrateStart;
        private bool _isDisintegrating;
        private bool _enabled = true;

        public string EventId => WorldEventIds.Flagship;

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
        public int CurrentPhase { get; private set; }
        public float SilhouetteAltitude { get; private set; }
        public bool IsDisintegrating => _isDisintegrating;
        public float LastTelegraphSeconds { get; private set; }
        public float LastPulseHz { get; private set; }
        public int BombardmentCount { get; private set; }
        public int ActiveBombardmentCount => _bombards.Count;

        /// <summary>Sets the flagship phase (1 = high hover + shadow, 2+ = descent + phase shockwave, 0 = clear).</summary>
        public void SetPhase(int phase, Vector3 pos, double nowSeconds)
        {
            if (!_enabled)
            {
                return;
            }
            if (phase <= 0)
            {
                Clear();
                return;
            }

            _isDisintegrating = false;
            ClearDebris();

            int previousPhase = CurrentPhase;
            CurrentPhase = phase;
            _anchorWorldPos = pos;
            _targetAltitude = AltitudeForPhase(phase);

            EnsureSilhouetteObjects();
            if (previousPhase == 0)
            {
                SilhouetteAltitude = _targetAltitude;
            }
            UpdateSilhouetteTransforms(nowSeconds, flashReduced: false);

            if (previousPhase > 0 && phase != previousPhase)
            {
                SpawnShockwave(pos, nowSeconds, PhaseShockwaveSeconds, 3.0f, 12.0f, PhaseRingColor);
                VfxCueBinding.SpawnByPrefab(
                    "vfx_attack_explosion",
                    VfxPriority.P0_AlertBoss,
                    pos + Vector3.up * GroundShadowY,
                    4.2f,
                    PhaseShockwaveSeconds,
                    ProceduralVfxRecipe.Ring);
            }
        }

        /// <summary>Triggers a flagship bombardment strike with ground warning circle clamped &gt;= 0.8 s.</summary>
        public void TriggerBombardment(Vector3 targetPos, double nowSeconds, float telegraphSeconds = DefaultBombardmentTelegraphSeconds)
        {
            if (!_enabled)
            {
                return;
            }

            float safeTelegraph = WorldEventVisualBase.ClampTelegraphSeconds(telegraphSeconds);
            LastTelegraphSeconds = safeTelegraph;
            LastPulseHz = WorldEventVisualBase.ClampPulseHz(BombardPulseHz);
            BombardmentCount++;

            VfxCueBinding.SpawnByPrefab(
                "vfx_warning_orbital",
                VfxPriority.P0_AlertBoss,
                targetPos + Vector3.up * GroundShadowY,
                1.0f,
                safeTelegraph,
                ProceduralVfxRecipe.WarningCircle);

            GameObject ringGo = WorldEventVisualBase.CreateVisualObject(
                "FlagshipBombWarnRing",
                WorldEventVisualBase.GetRingMesh(32, 0.56f, 1.0f),
                WorldEventVisualBase.SharedRingMaterial,
                BombWarnColor);
            ringGo.transform.position = ViewOrigin.ToView(targetPos + Vector3.up * GroundShadowY);
            ringGo.transform.localScale = new Vector3(3.6f, 1f, 3.6f);

            GameObject beamGo = WorldEventVisualBase.CreateVisualObject(
                "FlagshipBombBeam",
                WorldEventVisualBase.GetCylinderMesh(),
                WorldEventVisualBase.SharedBeamMaterial,
                BombBeamColor);
            beamGo.transform.position = ViewOrigin.ToView(targetPos + Vector3.up * GroundShadowY);
            beamGo.transform.localScale = new Vector3(0.65f, Mathf.Max(8f, SilhouetteAltitude > 0f ? SilhouetteAltitude : Phase1Altitude), 0.65f);
            beamGo.SetActive(false);

            _bombards.Add(new BombardEntry
            {
                TargetWorldPos = targetPos,
                StartSeconds = nowSeconds,
                TelegraphSeconds = safeTelegraph,
                TotalDuration = safeTelegraph + BombardmentImpactSeconds,
                ImpactFired = false,
                RingGo = ringGo,
                RingRenderer = ringGo.GetComponent<Renderer>(),
                BeamGo = beamGo,
                BeamRenderer = beamGo.GetComponent<Renderer>(),
            });
            ActiveObjectCount += 2;
        }

        /// <summary>Starts the retreat disintegration sequence (never touches HUD or Camera).</summary>
        public void TriggerRetreatDisintegrate(Vector3 pos, double nowSeconds)
        {
            if (!_enabled)
            {
                return;
            }

            _anchorWorldPos = pos;
            if (SilhouetteAltitude <= 0f)
            {
                SilhouetteAltitude = Phase2Altitude;
            }
            _isDisintegrating = true;
            _disintegrateStart = nowSeconds;

            EnsureSilhouetteObjects();
            SpawnShockwave(pos, nowSeconds, DisintegrateSeconds, 3.2f, 14.5f, DisintegrateRingColor);
            VfxCueBinding.SpawnByPrefab(
                "vfx_attack_explosion",
                VfxPriority.P0_AlertBoss,
                pos + Vector3.up * SilhouetteAltitude,
                5.0f,
                DisintegrateSeconds,
                ProceduralVfxRecipe.Burst);

            ClearDebris();
            Vector3 origin = pos + Vector3.up * SilhouetteAltitude;
            for (int i = 0; i < DisintegrateShardCount; i++)
            {
                float angle = i * (Mathf.PI * 2f / DisintegrateShardCount) + 0.25f;
                Vector3 dir = new Vector3(Mathf.Cos(angle), 0.35f + (i % 2) * 0.25f, Mathf.Sin(angle));
                GameObject shardGo = WorldEventVisualBase.CreateVisualObject(
                    "FlagshipDebrisShard",
                    WorldEventVisualBase.GetBoxMesh(),
                    WorldEventVisualBase.SharedLitMaterial,
                    i % 2 == 0 ? HullColor : WingColor);
                shardGo.transform.position = ViewOrigin.ToView(origin);
                shardGo.transform.localScale = new Vector3(1.8f, 0.45f, 1.2f);
                _debris.Add(new DebrisShard
                {
                    Go = shardGo,
                    Renderer = shardGo.GetComponent<Renderer>(),
                    StartWorldPos = origin,
                    Velocity = dir * (6.0f + (i % 3) * 1.8f),
                });
                ActiveObjectCount++;
            }
        }

        public void Tick(double nowSeconds, float dt, bool flashReduced)
        {
            if (ActiveObjectCount == 0 && _bombards.Count == 0 && _shockwaves.Count == 0 && _debris.Count == 0)
            {
                return;
            }

            bool anyRemoved = false;

            if (_isDisintegrating)
            {
                double elapsed = nowSeconds - _disintegrateStart;
                if (elapsed >= DisintegrateSeconds)
                {
                    DestroySilhouetteObjects();
                    ClearDebris();
                    _isDisintegrating = false;
                    CurrentPhase = 0;
                    SilhouetteAltitude = 0f;
                    anyRemoved = true;
                }
                else
                {
                    float t = Mathf.Clamp01((float)(elapsed / DisintegrateSeconds));
                    float fade = 1f - t;
                    float shrink = Mathf.Lerp(1f, 0.25f, t);
                    ApplySilhouetteFade(fade, shrink, flashReduced);
                    UpdateDebris((float)elapsed, fade, flashReduced);
                }
            }
            else if (_hullGo != null)
            {
                float step = Mathf.Max(0.001f, dt > 0f ? dt * 4.5f : 0.25f);
                SilhouetteAltitude = Mathf.Lerp(SilhouetteAltitude, _targetAltitude, Mathf.Clamp01(step));
                if (_formalJointRig != null && dt > 0f)
                {
                    _formalJointRig.Update(dt, applyTransforms: true);
                }
                UpdateSilhouetteTransforms(nowSeconds, flashReduced);
            }

            float bombHz = WorldEventVisualBase.ClampPulseHz(BombardPulseHz);
            for (int i = _bombards.Count - 1; i >= 0; i--)
            {
                BombardEntry entry = _bombards[i];
                double elapsed = nowSeconds - entry.StartSeconds;
                if (elapsed >= entry.TotalDuration)
                {
                    DestroyBombardObjects(in entry);
                    _bombards.RemoveAt(i);
                    anyRemoved = true;
                    continue;
                }

                if (elapsed < entry.TelegraphSeconds)
                {
                    float pulse = WorldEventVisualBase.EvaluatePulse01(nowSeconds, bombHz, flashReduced);
                    float progress = Mathf.Clamp01((float)(elapsed / entry.TelegraphSeconds));
                    float radius = Mathf.Lerp(2.4f, 4.0f, progress);
                    if (entry.RingGo != null)
                    {
                        entry.RingGo.transform.localScale = new Vector3(radius, 1f, radius);
                    }
                    if (entry.RingRenderer != null)
                    {
                        Color rc = BombWarnColor;
                        rc.a = WorldEventVisualBase.ApplyFlashAlpha(0.45f + 0.45f * pulse, flashReduced);
                        WorldEventVisualBase.ApplyColor(entry.RingRenderer, rc);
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
                            entry.TargetWorldPos + Vector3.up * GroundShadowY,
                            3.6f,
                            BombardmentImpactSeconds,
                            ProceduralVfxRecipe.Burst);
                        if (entry.BeamGo != null)
                        {
                            entry.BeamGo.SetActive(true);
                        }
                    }

                    float t = Mathf.Clamp01((float)((elapsed - entry.TelegraphSeconds) / BombardmentImpactSeconds));
                    float fade = 1f - t;
                    float beamH = Mathf.Max(8f, SilhouetteAltitude > 0f ? SilhouetteAltitude : Phase1Altitude);
                    if (entry.BeamGo != null)
                    {
                        float bw = Mathf.Lerp(1.5f, 0.25f, t);
                        entry.BeamGo.transform.localScale = new Vector3(bw, beamH, bw);
                    }
                    if (entry.BeamRenderer != null)
                    {
                        Color bc = BombBeamColor;
                        bc.a = WorldEventVisualBase.ApplyFlashAlpha(0.90f * fade, flashReduced);
                        WorldEventVisualBase.ApplyColor(entry.BeamRenderer, bc, bc * 1.3f);
                    }
                    if (entry.RingGo != null)
                    {
                        float rr = Mathf.Lerp(2.8f, 7.2f, t);
                        entry.RingGo.transform.localScale = new Vector3(rr, 1f, rr);
                    }
                    if (entry.RingRenderer != null)
                    {
                        Color rc = BombWarnColor;
                        rc.a = WorldEventVisualBase.ApplyFlashAlpha(0.92f * fade, flashReduced);
                        WorldEventVisualBase.ApplyColor(entry.RingRenderer, rc);
                    }
                    _bombards[i] = entry;
                }
            }

            for (int i = _shockwaves.Count - 1; i >= 0; i--)
            {
                ShockwaveEntry entry = _shockwaves[i];
                double elapsed = nowSeconds - entry.StartSeconds;
                if (elapsed >= entry.Duration)
                {
                    if (entry.RingGo != null)
                    {
                        WorldEventVisualBase.DestroyObjectSafe(entry.RingGo);
                        ActiveObjectCount = Mathf.Max(0, ActiveObjectCount - 1);
                    }
                    _shockwaves.RemoveAt(i);
                    anyRemoved = true;
                    continue;
                }

                float t = Mathf.Clamp01((float)(elapsed / entry.Duration));
                float radius = Mathf.Lerp(entry.StartRadius, entry.EndRadius, t);
                if (entry.RingGo != null)
                {
                    entry.RingGo.transform.localScale = new Vector3(radius, 1f, radius);
                }
                if (entry.RingRenderer != null)
                {
                    Color sc = entry.BaseColor;
                    sc.a = WorldEventVisualBase.ApplyFlashAlpha(entry.BaseColor.a * (1f - t), flashReduced);
                    WorldEventVisualBase.ApplyColor(entry.RingRenderer, sc, sc * 1.15f);
                }
            }

            if (anyRemoved && ActiveObjectCount == 0)
            {
                WorldEventVisualBase.DestroyEventsRootIfEmpty();
            }
        }

        public void Clear()
        {
            DestroySilhouetteObjects();
            ClearDebris();

            for (int i = 0; i < _bombards.Count; i++)
            {
                BombardEntry entry = _bombards[i];
                DestroyBombardObjects(in entry);
            }
            _bombards.Clear();

            for (int i = 0; i < _shockwaves.Count; i++)
            {
                if (_shockwaves[i].RingGo != null)
                {
                    WorldEventVisualBase.DestroyObjectSafe(_shockwaves[i].RingGo);
                }
            }
            _shockwaves.Clear();

            CurrentPhase = 0;
            SilhouetteAltitude = 0f;
            _isDisintegrating = false;
            ActiveObjectCount = 0;
            WorldEventVisualBase.DestroyEventsRootIfEmpty();
        }

        private static float AltitudeForPhase(int phase)
        {
            if (phase <= 1) return Phase1Altitude;
            if (phase == 2) return Phase2Altitude;
            if (phase == 3) return Phase3Altitude;
            return Phase4Altitude;
        }

        private void EnsureSilhouetteObjects()
        {
            if (_hullGo != null)
            {
                return;
            }

            // 优先加载正式 3D 旗舰模型 bos_whitetide_homecoming_hull.prefab（仅在无资源环境回退剪影块）
            GameObject formalHull = WorldEventVisualBase.TryInstantiateFormalPrefab(
                WorldEventVisualBase.FlagshipHullPrefabPath,
                "FlagshipFormalHull");
            if (formalHull != null)
            {
                _usingFormalFlagship = true;
                _hullGo = formalHull;
                _hullRenderer = null;
                var rig = new ArtSecondaryJointRig();
                if (rig.Bind(formalHull.transform) > 0)
                {
                    _formalJointRig = rig;
                }

                _shadowGo = WorldEventVisualBase.CreateVisualObject(
                    "FlagshipGroundShadow",
                    WorldEventVisualBase.GetDiscMesh(),
                    WorldEventVisualBase.SharedRadialMaterial,
                    ShadowColor);
                _shadowRenderer = _shadowGo.GetComponent<Renderer>();

                ActiveObjectCount += 2;
                return;
            }

            _usingFormalFlagship = false;
            _hullGo = WorldEventVisualBase.CreateVisualObject(
                "FlagshipHullSilhouette",
                WorldEventVisualBase.GetBoxMesh(),
                WorldEventVisualBase.SharedLitMaterial,
                HullColor);
            _hullRenderer = _hullGo.GetComponent<Renderer>();

            _leftWingGo = WorldEventVisualBase.CreateVisualObject(
                "FlagshipWingLeft",
                WorldEventVisualBase.GetBoxMesh(),
                WorldEventVisualBase.SharedLitMaterial,
                WingColor);
            _leftWingRenderer = _leftWingGo.GetComponent<Renderer>();

            _rightWingGo = WorldEventVisualBase.CreateVisualObject(
                "FlagshipWingRight",
                WorldEventVisualBase.GetBoxMesh(),
                WorldEventVisualBase.SharedLitMaterial,
                WingColor);
            _rightWingRenderer = _rightWingGo.GetComponent<Renderer>();

            _coreGo = WorldEventVisualBase.CreateVisualObject(
                "FlagshipCoreBeacon",
                WorldEventVisualBase.GetSphereShellMesh(),
                WorldEventVisualBase.SharedGlowMaterial,
                CoreColor);
            _coreRenderer = _coreGo.GetComponent<Renderer>();

            _shadowGo = WorldEventVisualBase.CreateVisualObject(
                "FlagshipGroundShadow",
                WorldEventVisualBase.GetDiscMesh(),
                WorldEventVisualBase.SharedTransparentMaterial,
                ShadowColor);
            _shadowRenderer = _shadowGo.GetComponent<Renderer>();

            ActiveObjectCount += 5;
        }

        private void UpdateSilhouetteTransforms(double nowSeconds, bool flashReduced)
        {
            float hoverBob = Mathf.Sin((float)(nowSeconds * 1.1)) * 0.25f;
            Vector3 center = _anchorWorldPos + Vector3.up * (SilhouetteAltitude + hoverBob);

            if (_hullGo != null)
            {
                _hullGo.transform.position = ViewOrigin.ToView(center);
                if (_usingFormalFlagship)
                {
                    _hullGo.transform.localScale = Vector3.one;
                }
                else
                {
                    _hullGo.transform.localScale = new Vector3(4.2f, 1.3f, 9.6f);
                }
            }
            if (!_usingFormalFlagship)
            {
                if (_leftWingGo != null)
                {
                    _leftWingGo.transform.position = ViewOrigin.ToView(center + new Vector3(-4.2f, -0.15f, -0.8f));
                    _leftWingGo.transform.localScale = new Vector3(4.4f, 0.55f, 5.2f);
                }
                if (_rightWingGo != null)
                {
                    _rightWingGo.transform.position = ViewOrigin.ToView(center + new Vector3(4.2f, -0.15f, -0.8f));
                    _rightWingGo.transform.localScale = new Vector3(4.4f, 0.55f, 5.2f);
                }
                if (_coreGo != null)
                {
                    _coreGo.transform.position = ViewOrigin.ToView(center + new Vector3(0f, -0.55f, 0.8f));
                    float pulse = WorldEventVisualBase.EvaluatePulse01(nowSeconds, 1.5f, flashReduced);
                    _coreGo.transform.localScale = Vector3.one * (1.8f + 0.3f * pulse);
                    if (_coreRenderer != null)
                    {
                        Color cc = CoreColor;
                        cc.a = WorldEventVisualBase.ApplyFlashAlpha(0.70f + 0.25f * pulse, flashReduced);
                        WorldEventVisualBase.ApplyColor(_coreRenderer, cc, cc * 1.4f);
                    }
                }
            }
            if (_shadowGo != null)
            {
                float altFactor = Mathf.Clamp01(SilhouetteAltitude / Phase1Altitude);
                float radius = Mathf.Lerp(5.8f, 8.6f, altFactor);
                _shadowGo.transform.position = ViewOrigin.ToView(_anchorWorldPos + Vector3.up * GroundShadowY);
                _shadowGo.transform.localScale = new Vector3(radius, 1f, radius * 1.25f);
                if (_shadowRenderer != null)
                {
                    Color sc = ShadowColor;
                    // 正式旗舰自身已投射 URP 实时软阴影，地面柔边暗盘仅作柔和正下方锚定晕，避免叠成死黑块
                    sc.a = _usingFormalFlagship
                        ? Mathf.Lerp(0.30f, 0.18f, altFactor)
                        : Mathf.Lerp(0.62f, 0.38f, altFactor);
                    WorldEventVisualBase.ApplyColor(_shadowRenderer, sc);
                }
            }
        }

        private void ApplySilhouetteFade(float fade, float shrink, bool flashReduced)
        {
            if (_hullGo != null)
            {
                _hullGo.transform.localScale = (_usingFormalFlagship ? Vector3.one : new Vector3(4.2f, 1.3f, 9.6f)) * shrink;
            }
            if (!_usingFormalFlagship && _hullRenderer != null)
            {
                Color c = HullColor;
                c.a = fade;
                WorldEventVisualBase.ApplyColor(_hullRenderer, c);
            }
            if (_leftWingGo != null)
            {
                _leftWingGo.transform.localScale = new Vector3(4.4f, 0.55f, 5.2f) * shrink;
            }
            if (_leftWingRenderer != null)
            {
                Color c = WingColor;
                c.a = fade;
                WorldEventVisualBase.ApplyColor(_leftWingRenderer, c);
            }
            if (_rightWingGo != null)
            {
                _rightWingGo.transform.localScale = new Vector3(4.4f, 0.55f, 5.2f) * shrink;
            }
            if (_rightWingRenderer != null)
            {
                Color c = WingColor;
                c.a = fade;
                WorldEventVisualBase.ApplyColor(_rightWingRenderer, c);
            }
            if (_coreRenderer != null)
            {
                Color cc = CoreColor;
                cc.a = WorldEventVisualBase.ApplyFlashAlpha(fade, flashReduced);
                WorldEventVisualBase.ApplyColor(_coreRenderer, cc, cc * fade);
            }
            if (_shadowRenderer != null)
            {
                Color sc = ShadowColor;
                sc.a = ShadowColor.a * fade;
                WorldEventVisualBase.ApplyColor(_shadowRenderer, sc);
            }
        }

        private void UpdateDebris(float elapsed, float fade, bool flashReduced)
        {
            for (int i = 0; i < _debris.Count; i++)
            {
                DebrisShard shard = _debris[i];
                if (shard.Go == null)
                {
                    continue;
                }
                Vector3 pos = shard.StartWorldPos + shard.Velocity * elapsed + Vector3.down * (3.2f * elapsed * elapsed);
                if (pos.y < GroundShadowY)
                {
                    pos.y = GroundShadowY;
                }
                shard.Go.transform.position = ViewOrigin.ToView(pos);
                shard.Go.transform.localRotation = Quaternion.Euler(elapsed * 85f, i * 60f + elapsed * 110f, elapsed * 45f);
                if (shard.Renderer != null)
                {
                    Color dc = HullColor;
                    dc.a = WorldEventVisualBase.ApplyFlashAlpha(fade, flashReduced);
                    WorldEventVisualBase.ApplyColor(shard.Renderer, dc);
                }
            }
        }

        private void SpawnShockwave(Vector3 worldPos, double nowSeconds, float duration, float startRadius, float endRadius, Color color)
        {
            GameObject ringGo = WorldEventVisualBase.CreateVisualObject(
                "FlagshipShockwaveRing",
                WorldEventVisualBase.GetRingMesh(32, 0.56f, 1.0f),
                WorldEventVisualBase.SharedRingMaterial,
                color);
            ringGo.transform.position = ViewOrigin.ToView(worldPos + Vector3.up * GroundShadowY);
            ringGo.transform.localScale = new Vector3(startRadius, 1f, startRadius);
            _shockwaves.Add(new ShockwaveEntry
            {
                StartSeconds = nowSeconds,
                Duration = duration,
                StartRadius = startRadius,
                EndRadius = endRadius,
                BaseColor = color,
                RingGo = ringGo,
                RingRenderer = ringGo.GetComponent<Renderer>(),
            });
            ActiveObjectCount++;
        }

        private void DestroySilhouetteObjects()
        {
            _formalJointRig?.Reset();
            _formalJointRig = null;
            DestroyTracked(ref _hullGo);
            DestroyTracked(ref _leftWingGo);
            DestroyTracked(ref _rightWingGo);
            DestroyTracked(ref _coreGo);
            DestroyTracked(ref _shadowGo);
            _usingFormalFlagship = false;
            _hullRenderer = null;
            _leftWingRenderer = null;
            _rightWingRenderer = null;
            _coreRenderer = null;
            _shadowRenderer = null;
        }

        private void ClearDebris()
        {
            for (int i = 0; i < _debris.Count; i++)
            {
                if (_debris[i].Go != null)
                {
                    WorldEventVisualBase.DestroyObjectSafe(_debris[i].Go);
                    ActiveObjectCount = Mathf.Max(0, ActiveObjectCount - 1);
                }
            }
            _debris.Clear();
        }

        private void DestroyBombardObjects(in BombardEntry entry)
        {
            if (entry.RingGo != null)
            {
                WorldEventVisualBase.DestroyObjectSafe(entry.RingGo);
                ActiveObjectCount = Mathf.Max(0, ActiveObjectCount - 1);
            }
            if (entry.BeamGo != null)
            {
                WorldEventVisualBase.DestroyObjectSafe(entry.BeamGo);
                ActiveObjectCount = Mathf.Max(0, ActiveObjectCount - 1);
            }
        }

        private void DestroyTracked(ref GameObject go)
        {
            if (go != null)
            {
                WorldEventVisualBase.DestroyObjectSafe(go);
                go = null;
                ActiveObjectCount = Mathf.Max(0, ActiveObjectCount - 1);
            }
        }
    }
}
