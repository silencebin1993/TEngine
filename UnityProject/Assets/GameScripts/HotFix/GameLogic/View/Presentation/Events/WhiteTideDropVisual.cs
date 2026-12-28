// M5 / PL-EVT-01 Event 6: White Tide Invasion sky fleet dots, landing light columns, and shockwaves.
using System.Collections.Generic;
using BinGames.Presentation;
using BinGames.Sim;
using GameLogic.View.Presentation.Vfx;
using UnityEngine;

namespace GameLogic.View.Presentation.Events
{
    /// <summary>
    /// White Tide invasion presentation visual:
    /// - Strictly hides the distant high-altitude fleet light-dot layer unless <c>revealed == true</c>.
    /// - Spawns multiple vertical descent light columns with ground telegraph rings (&gt;= 0.8 s).
    /// - Fires landing shockwave rings and P0/P1 VfxPool bursts on impact, then cleans to 0 objects.
    /// Zero colliders, zero cloned materials, zero GC when idle.
    /// </summary>
    public sealed class WhiteTideDropVisual : IWorldEventVisual
    {
        public const float DefaultTelegraphSeconds = 1.1f;
        public const float ImpactShockwaveSeconds = 0.75f;
        public const float BeamPulseHz = 2.2f;
        public const float FleetDotPulseHz = 1.2f;
        public const float FleetAltitude = 18.5f;
        public const float BeamHeight = 20.0f;
        public const float GroundY = 0.09f;
        public const int MaxFleetDots = 7;

        private static readonly Color FleetDotColor = new Color(0.92f, 0.97f, 1.0f, 0.95f);
        private static readonly Color BeamColor = new Color(0.84f, 0.95f, 1.0f, 0.72f);
        private static readonly Color WarnRingColor = new Color(0.88f, 0.96f, 1.0f, 0.86f);
        private static readonly Color ShockwaveColor = new Color(0.95f, 0.99f, 1.0f, 0.92f);

        private struct FleetDot
        {
            public GameObject Go;
            public Renderer Renderer;
            public Vector3 BaseWorldPos;
            public float PhaseOffset;
        }

        private struct DropColumn
        {
            public Vector3 ImpactWorldPos;
            public double StartSeconds;
            public float TelegraphSeconds;
            public float TotalDuration;
            public bool ImpactFired;
            public GameObject BeamGo;
            public Renderer BeamRenderer;
            public GameObject RingGo;
            public Renderer RingRenderer;
            public GameObject PodModelGo;
        }

        private readonly List<FleetDot> _fleetDots = new List<FleetDot>(MaxFleetDots);
        private readonly List<DropColumn> _columns = new List<DropColumn>(8);
        private double _fleetEndSeconds;
        private bool _enabled = true;

        public string EventId => WorldEventIds.WhiteTide;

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
        public bool FleetLayerVisible => _fleetDots.Count > 0;
        public int FleetDotCount => _fleetDots.Count;
        public int DropColumnCount => _columns.Count;
        public int ImpactCount { get; private set; }
        public float LastTelegraphSeconds { get; private set; }
        public float LastPulseHz { get; private set; }

        /// <summary>
        /// Triggers a White Tide drop invasion wave.
        /// When <paramref name="revealed"/> is false, no fleet dots or landing visuals are created.
        /// </summary>
        public void TriggerInvasion(
            IReadOnlyList<Vector3> impactPositions,
            double nowSeconds,
            bool revealed,
            float telegraphSeconds = DefaultTelegraphSeconds)
        {
            if (!_enabled || !revealed || impactPositions == null || impactPositions.Count == 0)
            {
                return;
            }

            float safeTelegraph = WorldEventVisualBase.ClampTelegraphSeconds(telegraphSeconds);
            LastTelegraphSeconds = safeTelegraph;
            LastPulseHz = WorldEventVisualBase.ClampPulseHz(BeamPulseHz);

            Vector3 centroid = Vector3.zero;
            int validCount = 0;
            for (int i = 0; i < impactPositions.Count; i++)
            {
                centroid += impactPositions[i];
                validCount++;
            }
            centroid /= validCount;

            EnsureFleetDots(centroid, nowSeconds + safeTelegraph + ImpactShockwaveSeconds + 0.5);

            for (int i = 0; i < impactPositions.Count; i++)
            {
                Vector3 impactPos = impactPositions[i];
                VfxCueBinding.SpawnByPrefab(
                    "vfx_warning_orbital",
                    VfxPriority.P0_AlertBoss,
                    impactPos + Vector3.up * GroundY,
                    0.95f,
                    safeTelegraph,
                    ProceduralVfxRecipe.WarningCircle);

                GameObject ringGo = WorldEventVisualBase.CreateVisualObject(
                    "WhiteTideWarnRing",
                    WorldEventVisualBase.GetRingMesh(32, 0.56f, 1.0f),
                    WorldEventVisualBase.SharedRingMaterial,
                    WarnRingColor);
                ringGo.transform.position = ViewOrigin.ToView(impactPos + Vector3.up * GroundY);
                ringGo.transform.localScale = new Vector3(3.2f, 1f, 3.2f);

                GameObject beamGo = WorldEventVisualBase.CreateVisualObject(
                    "WhiteTideDropBeam",
                    WorldEventVisualBase.GetCylinderMesh(),
                    WorldEventVisualBase.SharedBeamMaterial,
                    BeamColor);
                beamGo.transform.position = ViewOrigin.ToView(impactPos + Vector3.up * GroundY);
                beamGo.transform.localScale = new Vector3(0.42f, BeamHeight, 0.42f);

                GameObject podGo = WorldEventVisualBase.TryInstantiateFormalPrefab(
                    WorldEventVisualBase.WhiteTideLandingPodPrefabPath,
                    "WhiteTideLandingPodFormal");
                if (podGo != null)
                {
                    podGo.transform.position = ViewOrigin.ToView(impactPos + Vector3.up * (BeamHeight * 0.75f));
                    ActiveObjectCount++;
                }

                _columns.Add(new DropColumn
                {
                    ImpactWorldPos = impactPos,
                    StartSeconds = nowSeconds,
                    TelegraphSeconds = safeTelegraph,
                    TotalDuration = safeTelegraph + ImpactShockwaveSeconds,
                    ImpactFired = false,
                    BeamGo = beamGo,
                    BeamRenderer = beamGo.GetComponent<Renderer>(),
                    RingGo = ringGo,
                    RingRenderer = ringGo.GetComponent<Renderer>(),
                    PodModelGo = podGo,
                });
                ActiveObjectCount += 2;
            }
        }

        public void Tick(double nowSeconds, float dt, bool flashReduced)
        {
            if (_fleetDots.Count == 0 && _columns.Count == 0)
            {
                return;
            }

            bool anyRemoved = false;
            float beamHz = WorldEventVisualBase.ClampPulseHz(BeamPulseHz);
            float dotHz = WorldEventVisualBase.ClampPulseHz(FleetDotPulseHz);

            if (_fleetDots.Count > 0)
            {
                if (_columns.Count == 0 && nowSeconds >= _fleetEndSeconds)
                {
                    ClearFleetDots();
                    anyRemoved = true;
                }
                else
                {
                    for (int i = 0; i < _fleetDots.Count; i++)
                    {
                        FleetDot dot = _fleetDots[i];
                        float pulse = WorldEventVisualBase.EvaluatePulse01(nowSeconds + dot.PhaseOffset, dotHz, flashReduced);
                        if (dot.Go != null)
                        {
                            float scale = 0.36f + 0.18f * pulse;
                            dot.Go.transform.localScale = Vector3.one * scale;
                        }
                        if (dot.Renderer != null)
                        {
                            Color dc = FleetDotColor;
                            dc.a = WorldEventVisualBase.ApplyFlashAlpha(0.50f + 0.35f * pulse, flashReduced);
                            WorldEventVisualBase.ApplyColor(dot.Renderer, dc, dc * 1.4f);
                        }
                    }
                }
            }

            for (int i = _columns.Count - 1; i >= 0; i--)
            {
                DropColumn col = _columns[i];
                double elapsed = nowSeconds - col.StartSeconds;
                if (elapsed >= col.TotalDuration)
                {
                    DestroyColumnObjects(in col);
                    _columns.RemoveAt(i);
                    anyRemoved = true;
                    continue;
                }

                if (elapsed < col.TelegraphSeconds)
                {
                    float progress = Mathf.Clamp01((float)(elapsed / col.TelegraphSeconds));
                    float pulse = WorldEventVisualBase.EvaluatePulse01(nowSeconds, beamHz, flashReduced);

                    float ringRadius = Mathf.Lerp(2.2f, 3.6f, progress);
                    if (col.RingGo != null)
                    {
                        col.RingGo.transform.localScale = new Vector3(ringRadius, 1f, ringRadius);
                    }
                    if (col.RingRenderer != null)
                    {
                        Color rc = WarnRingColor;
                        rc.a = WorldEventVisualBase.ApplyFlashAlpha(0.42f + 0.44f * pulse, flashReduced);
                        WorldEventVisualBase.ApplyColor(col.RingRenderer, rc);
                    }

                    if (col.BeamGo != null)
                    {
                        float width = Mathf.Lerp(0.22f, 1.05f, progress);
                        col.BeamGo.transform.localScale = new Vector3(width, BeamHeight, width);
                    }
                    if (col.BeamRenderer != null)
                    {
                        Color bc = BeamColor;
                        bc.a = WorldEventVisualBase.ApplyFlashAlpha(0.26f + 0.48f * progress, flashReduced);
                        WorldEventVisualBase.ApplyColor(col.BeamRenderer, bc, bc * 1.25f);
                    }
                    if (col.PodModelGo != null)
                    {
                        float podY = Mathf.Lerp(BeamHeight * 0.65f, 0.35f, progress * progress);
                        col.PodModelGo.transform.position = ViewOrigin.ToView(col.ImpactWorldPos + Vector3.up * podY);
                    }
                }
                else
                {
                    if (!col.ImpactFired)
                    {
                        col.ImpactFired = true;
                        ImpactCount++;
                        VfxCueBinding.SpawnByPrefab(
                            "vfx_attack_explosion",
                            VfxPriority.P1_ReactionFaction,
                            col.ImpactWorldPos + Vector3.up * GroundY,
                            3.2f,
                            ImpactShockwaveSeconds,
                            ProceduralVfxRecipe.Ring);
                    }
                    if (col.PodModelGo != null)
                    {
                        col.PodModelGo.transform.position = ViewOrigin.ToView(col.ImpactWorldPos);
                    }

                    float t = Mathf.Clamp01((float)((elapsed - col.TelegraphSeconds) / ImpactShockwaveSeconds));
                    float fade = 1f - t;

                    if (col.RingGo != null)
                    {
                        float shockRadius = Mathf.Lerp(2.4f, 6.8f, t);
                        col.RingGo.transform.localScale = new Vector3(shockRadius, 1f, shockRadius);
                    }
                    if (col.RingRenderer != null)
                    {
                        Color sc = ShockwaveColor;
                        sc.a = WorldEventVisualBase.ApplyFlashAlpha(0.92f * fade, flashReduced);
                        WorldEventVisualBase.ApplyColor(col.RingRenderer, sc, sc * 1.15f);
                    }

                    if (col.BeamGo != null)
                    {
                        float beamW = Mathf.Lerp(1.25f, 0.15f, t);
                        col.BeamGo.transform.localScale = new Vector3(beamW, BeamHeight * Mathf.Lerp(1f, 0.55f, t), beamW);
                    }
                    if (col.BeamRenderer != null)
                    {
                        Color bc = BeamColor;
                        bc.a = WorldEventVisualBase.ApplyFlashAlpha(0.75f * fade, flashReduced);
                        WorldEventVisualBase.ApplyColor(col.BeamRenderer, bc, bc * 1.2f);
                    }
                    _columns[i] = col;
                }
            }

            if (anyRemoved && _fleetDots.Count == 0 && _columns.Count == 0)
            {
                WorldEventVisualBase.DestroyEventsRootIfEmpty();
            }
        }

        public void Clear()
        {
            ClearFleetDots();
            for (int i = 0; i < _columns.Count; i++)
            {
                DropColumn col = _columns[i];
                DestroyColumnObjects(in col);
            }
            _columns.Clear();
            _fleetEndSeconds = 0.0;
            ActiveObjectCount = 0;
            WorldEventVisualBase.DestroyEventsRootIfEmpty();
        }

        private void EnsureFleetDots(Vector3 centroid, double endSeconds)
        {
            if (endSeconds > _fleetEndSeconds)
            {
                _fleetEndSeconds = endSeconds;
            }
            if (_fleetDots.Count > 0)
            {
                return;
            }

            // Deterministic high-altitude starlight formation in upper orbit arc (zero Random, crisp starlike micro-glints instead of oversized gray blobs).
            for (int i = 0; i < MaxFleetDots; i++)
            {
                float u = (i / (float)(MaxFleetDots - 1)) * 2f - 1f;
                float xOff = u * 13.5f;
                float zOff = 7.5f + Mathf.Cos(u * Mathf.PI * 0.5f) * 3.8f + ((i & 1) == 0 ? 1.2f : -0.8f);
                float altOffset = (i % 3) * 1.1f;
                Vector3 worldPos = centroid + new Vector3(xOff, FleetAltitude + altOffset, zOff);

                GameObject dotGo = WorldEventVisualBase.CreateVisualObject(
                    "WhiteTideFleetDot",
                    WorldEventVisualBase.GetDiscMesh(),
                    WorldEventVisualBase.SharedRadialGlowMaterial,
                    FleetDotColor);
                dotGo.transform.position = ViewOrigin.ToView(worldPos);
                dotGo.transform.localScale = Vector3.one * (i == 3 ? 0.56f : 0.40f);

                _fleetDots.Add(new FleetDot
                {
                    Go = dotGo,
                    Renderer = dotGo.GetComponent<Renderer>(),
                    BaseWorldPos = worldPos,
                    PhaseOffset = i * 0.17f,
                });
                ActiveObjectCount++;
            }
        }

        private void ClearFleetDots()
        {
            for (int i = 0; i < _fleetDots.Count; i++)
            {
                if (_fleetDots[i].Go != null)
                {
                    WorldEventVisualBase.DestroyObjectSafe(_fleetDots[i].Go);
                    ActiveObjectCount = Mathf.Max(0, ActiveObjectCount - 1);
                }
            }
            _fleetDots.Clear();
        }

        private void DestroyColumnObjects(in DropColumn col)
        {
            if (col.BeamGo != null)
            {
                WorldEventVisualBase.DestroyObjectSafe(col.BeamGo);
                ActiveObjectCount = Mathf.Max(0, ActiveObjectCount - 1);
            }
            if (col.RingGo != null)
            {
                WorldEventVisualBase.DestroyObjectSafe(col.RingGo);
                ActiveObjectCount = Mathf.Max(0, ActiveObjectCount - 1);
            }
            if (col.PodModelGo != null)
            {
                WorldEventVisualBase.DestroyObjectSafe(col.PodModelGo);
                ActiveObjectCount = Mathf.Max(0, ActiveObjectCount - 1);
            }
        }
    }
}
