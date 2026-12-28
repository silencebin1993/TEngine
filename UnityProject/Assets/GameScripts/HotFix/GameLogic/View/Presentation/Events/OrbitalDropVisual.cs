// M5 / PL-EVT-01 Event 3: Orbital Drop three-stage presentation visual.
using System.Collections.Generic;
using BinGames.Presentation;
using BinGames.Sim;
using GameLogic.Campaign.Feedback;
using GameLogic.View.Presentation.Vfx;
using UnityEngine;

namespace GameLogic.View.Presentation.Events
{
    /// <summary>
    /// Three-stage orbital drop sequence:
    /// 1) Telegraph warning ring on ground (>= 0.8 s) + P0 VfxPool alert;
    /// 2) Meteor shell with stretched procedural trail descending from orbit;
    /// 3) Impact shockwave ring + P1 VfxPool burst + light trauma.
    /// Zero colliders, zero cloned materials, auto-cleans to 0 objects.
    /// </summary>
    public sealed class OrbitalDropVisual : IWorldEventVisual
    {
        public const float DefaultTelegraphSeconds = 1.0f;
        public const float DescentSeconds = 0.45f;
        public const float ShockwaveSeconds = 0.55f;
        public const float TelegraphPulseHz = 2.8f;
        public const float SpawnAltitude = 24.0f;
        public const float RingGroundY = 0.09f;
        public const float ImpactShakeTrauma = 0.22f;

        private static readonly Color WarnRingColor = new Color(1.0f, 0.32f, 0.16f, 0.86f);
        private static readonly Color MeteorColor = new Color(1.0f, 0.78f, 0.34f, 0.96f);
        private static readonly Color TrailColor = new Color(1.0f, 0.46f, 0.18f, 0.60f);
        private static readonly Color ShockwaveColor = new Color(1.0f, 0.62f, 0.24f, 0.90f);

        private struct Entry
        {
            public Vector3 ImpactWorldPos;
            public double StartSeconds;
            public float TelegraphSeconds;
            public float TotalDuration;
            public int Stage; // 0 = telegraph, 1 = descent, 2 = impact
            public bool ImpactFired;
            public GameObject RingGo;
            public Renderer RingRenderer;
            public GameObject MeteorGo;
            public Renderer MeteorRenderer;
            public bool UsingFormalPod;
            public GameObject TrailGo;
            public Renderer TrailRenderer;
        }

        private readonly List<Entry> _entries = new List<Entry>(8);
        private bool _enabled = true;

        public string EventId => WorldEventIds.Orbital;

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
        public int ActiveDropCount => _entries.Count;
        public float LastTelegraphSeconds { get; private set; }
        public float LastPulseHz { get; private set; }
        public int ImpactCount { get; private set; }

        public int GetStage(int index)
        {
            return index >= 0 && index < _entries.Count ? _entries[index].Stage : -1;
        }

        /// <summary>Triggers a three-stage orbital drop sequence with telegraph strictly clamped >= 0.8 s.</summary>
        public void TriggerDrop(Vector3 impactPos, double nowSeconds, float telegraphSeconds = DefaultTelegraphSeconds)
        {
            if (!_enabled)
            {
                return;
            }

            float safeTelegraph = WorldEventVisualBase.ClampTelegraphSeconds(telegraphSeconds);
            LastTelegraphSeconds = safeTelegraph;
            LastPulseHz = WorldEventVisualBase.ClampPulseHz(TelegraphPulseHz);

            VfxCueBinding.SpawnByPrefab(
                "vfx_warning_orbital",
                VfxPriority.P0_AlertBoss,
                impactPos + Vector3.up * RingGroundY,
                2.8f,
                safeTelegraph,
                ProceduralVfxRecipe.WarningCircle);

            GameObject ringGo = WorldEventVisualBase.CreateVisualObject(
                "OrbitalWarnRing",
                WorldEventVisualBase.GetRingMesh(32, 0.78f, 1.0f),
                WorldEventVisualBase.SharedTransparentMaterial,
                WarnRingColor);
            ringGo.transform.position = ViewOrigin.ToView(impactPos + Vector3.up * RingGroundY);
            ringGo.transform.localScale = new Vector3(3.4f, 1f, 3.4f);

            GameObject formalPod = WorldEventVisualBase.TryInstantiateFormalPrefab(
                WorldEventVisualBase.DropPodPrefabPath,
                "OrbitalDropPodFormal");
            bool usingFormalPod = formalPod != null;
            GameObject meteorGo = usingFormalPod
                ? formalPod
                : WorldEventVisualBase.CreateVisualObject(
                    "OrbitalMeteorShell",
                    WorldEventVisualBase.GetSphereShellMesh(),
                    WorldEventVisualBase.SharedGlowMaterial,
                    MeteorColor);
            meteorGo.transform.position = ViewOrigin.ToView(impactPos + Vector3.up * SpawnAltitude);
            meteorGo.transform.localScale = usingFormalPod ? Vector3.one * 1.15f : Vector3.one * 1.1f;
            meteorGo.SetActive(false);

            GameObject trailGo = WorldEventVisualBase.CreateVisualObject(
                "OrbitalMeteorTrail",
                WorldEventVisualBase.GetCylinderMesh(),
                WorldEventVisualBase.SharedTransparentMaterial,
                TrailColor);
            trailGo.transform.position = ViewOrigin.ToView(impactPos + Vector3.up * SpawnAltitude);
            trailGo.transform.localScale = new Vector3(0.42f, 6.0f, 0.42f);
            trailGo.SetActive(false);

            _entries.Add(new Entry
            {
                ImpactWorldPos = impactPos,
                StartSeconds = nowSeconds,
                TelegraphSeconds = safeTelegraph,
                TotalDuration = safeTelegraph + DescentSeconds + ShockwaveSeconds,
                Stage = 0,
                ImpactFired = false,
                RingGo = ringGo,
                RingRenderer = ringGo.GetComponent<Renderer>(),
                MeteorGo = meteorGo,
                MeteorRenderer = usingFormalPod ? null : meteorGo.GetComponent<Renderer>(),
                UsingFormalPod = usingFormalPod,
                TrailGo = trailGo,
                TrailRenderer = trailGo.GetComponent<Renderer>(),
            });
            ActiveObjectCount += 3;
        }

        public void Tick(double nowSeconds, float dt, bool flashReduced)
        {
            if (_entries.Count == 0)
            {
                return;
            }

            for (int i = _entries.Count - 1; i >= 0; i--)
            {
                Entry e = _entries[i];
                float elapsed = (float)(nowSeconds - e.StartSeconds);
                if (elapsed < 0f)
                {
                    elapsed = 0f;
                }

                if (elapsed >= e.TotalDuration)
                {
                    DestroyEntry(ref e);
                    _entries.RemoveAt(i);
                    continue;
                }

                Vector3 viewPos = ViewOrigin.ToView(e.ImpactWorldPos);
                float descentEnd = e.TelegraphSeconds + DescentSeconds;

                if (elapsed < e.TelegraphSeconds)
                {
                    // Stage 0: Telegraph warning ring
                    e.Stage = 0;
                    float t = Mathf.Clamp01(elapsed / e.TelegraphSeconds);
                    float pulse = WorldEventVisualBase.EvaluatePulse01(nowSeconds, TelegraphPulseHz, flashReduced);
                    float radius = Mathf.Lerp(3.8f, 2.2f, t);
                    if (e.RingGo != null)
                    {
                        e.RingGo.transform.position = viewPos + Vector3.up * RingGroundY;
                        e.RingGo.transform.localScale = new Vector3(radius, 1f, radius);
                        float alpha = WorldEventVisualBase.ApplyFlashAlpha(Mathf.Lerp(0.42f, 0.92f, 0.35f + 0.65f * pulse), flashReduced);
                        WorldEventVisualBase.ApplyColor(e.RingRenderer, new Color(WarnRingColor.r, WarnRingColor.g, WarnRingColor.b, alpha));
                    }
                    if (e.MeteorGo != null && e.MeteorGo.activeSelf) e.MeteorGo.SetActive(false);
                    if (e.TrailGo != null && e.TrailGo.activeSelf) e.TrailGo.SetActive(false);
                }
                else if (elapsed < descentEnd)
                {
                    // Stage 1: Meteor shell + procedural tail streak descent
                    e.Stage = 1;
                    float d = Mathf.Clamp01((elapsed - e.TelegraphSeconds) / DescentSeconds);
                    float y = Mathf.Lerp(SpawnAltitude, 0.25f, d * d);
                    Vector3 meteorView = viewPos + Vector3.up * y;
                    if (e.MeteorGo != null)
                    {
                        if (!e.MeteorGo.activeSelf) e.MeteorGo.SetActive(true);
                        e.MeteorGo.transform.position = meteorView;
                        if (e.UsingFormalPod)
                        {
                            e.MeteorGo.transform.localScale = Vector3.one * Mathf.Lerp(1.05f, 1.25f, d);
                        }
                        else
                        {
                            e.MeteorGo.transform.localScale = Vector3.one * Mathf.Lerp(0.9f, 1.35f, d);
                            float mAlpha = WorldEventVisualBase.ApplyFlashAlpha(MeteorColor.a, flashReduced);
                            WorldEventVisualBase.ApplyColor(e.MeteorRenderer, new Color(MeteorColor.r, MeteorColor.g, MeteorColor.b, mAlpha));
                        }
                    }
                    if (e.TrailGo != null)
                    {
                        if (!e.TrailGo.activeSelf) e.TrailGo.SetActive(true);
                        e.TrailGo.transform.position = meteorView;
                        e.TrailGo.transform.localScale = new Vector3(0.46f, Mathf.Lerp(5.5f, 9.0f, d), 0.46f);
                        float tAlpha = WorldEventVisualBase.ApplyFlashAlpha(TrailColor.a, flashReduced);
                        WorldEventVisualBase.ApplyColor(e.TrailRenderer, new Color(TrailColor.r, TrailColor.g, TrailColor.b, tAlpha));
                    }
                    if (e.RingGo != null)
                    {
                        float r = Mathf.Lerp(2.2f, 1.6f, d);
                        e.RingGo.transform.position = viewPos + Vector3.up * RingGroundY;
                        e.RingGo.transform.localScale = new Vector3(r, 1f, r);
                        float alpha = WorldEventVisualBase.ApplyFlashAlpha(0.92f, flashReduced);
                        WorldEventVisualBase.ApplyColor(e.RingRenderer, new Color(WarnRingColor.r, WarnRingColor.g, WarnRingColor.b, alpha));
                    }
                }
                else
                {
                    // Stage 2: Impact shockwave
                    e.Stage = 2;
                    if (!e.ImpactFired)
                    {
                        e.ImpactFired = true;
                        ImpactCount++;
                        VfxCueBinding.SpawnByPrefab(
                            "vfx_attack_explosion",
                            VfxPriority.P1_ReactionFaction,
                            e.ImpactWorldPos + Vector3.up * 0.2f,
                            3.0f,
                            ShockwaveSeconds,
                            ProceduralVfxRecipe.Burst);
                        ScreenShake.AddTrauma(ImpactShakeTrauma);
                    }
                    if (e.MeteorGo != null && e.MeteorGo.activeSelf) e.MeteorGo.SetActive(false);
                    if (e.TrailGo != null && e.TrailGo.activeSelf) e.TrailGo.SetActive(false);

                    float s = Mathf.Clamp01((elapsed - descentEnd) / ShockwaveSeconds);
                    float fade = 1f - s;
                    if (e.RingGo != null)
                    {
                        float radius = Mathf.Lerp(1.6f, 6.2f, Mathf.Sqrt(s));
                        e.RingGo.transform.position = viewPos + Vector3.up * RingGroundY;
                        e.RingGo.transform.localScale = new Vector3(radius, 1f, radius);
                        float alpha = WorldEventVisualBase.ApplyFlashAlpha(ShockwaveColor.a * fade, flashReduced);
                        WorldEventVisualBase.ApplyColor(e.RingRenderer, new Color(ShockwaveColor.r, ShockwaveColor.g, ShockwaveColor.b, alpha));
                    }
                }

                _entries[i] = e;
            }

            if (_entries.Count == 0)
            {
                WorldEventVisualBase.DestroyEventsRootIfEmpty();
            }
        }

        public void Clear()
        {
            for (int i = 0; i < _entries.Count; i++)
            {
                Entry e = _entries[i];
                DestroyEntry(ref e);
            }
            _entries.Clear();
            ActiveObjectCount = 0;
            WorldEventVisualBase.DestroyEventsRootIfEmpty();
        }

        private void DestroyEntry(ref Entry e)
        {
            if (e.RingGo != null)
            {
                WorldEventVisualBase.DestroyObjectSafe(e.RingGo);
                e.RingGo = null;
                e.RingRenderer = null;
                ActiveObjectCount = Mathf.Max(0, ActiveObjectCount - 1);
            }
            if (e.MeteorGo != null)
            {
                WorldEventVisualBase.DestroyObjectSafe(e.MeteorGo);
                e.MeteorGo = null;
                e.MeteorRenderer = null;
                ActiveObjectCount = Mathf.Max(0, ActiveObjectCount - 1);
            }
            if (e.TrailGo != null)
            {
                WorldEventVisualBase.DestroyObjectSafe(e.TrailGo);
                e.TrailGo = null;
                e.TrailRenderer = null;
                ActiveObjectCount = Mathf.Max(0, ActiveObjectCount - 1);
            }
        }
    }
}
