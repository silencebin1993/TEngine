// M5 / PL-EVT-01 Event 1: Burrowing Worm breach and dive presentation visual.
using System.Collections.Generic;
using BinGames.Presentation;
using BinGames.Sim;
using GameLogic.Campaign.Feedback;
using GameLogic.View.Presentation.Vfx;
using UnityEngine;

namespace GameLogic.View.Presentation.Events
{
    /// <summary>
    /// Renders procedural crack rings, rising dust plumes, and a small breach screen shake
    /// for burrowing worm breach and dive world events.
    /// Zero colliders, zero cloned materials, auto-cleans to 0 objects when finished.
    /// </summary>
    public sealed class WormEventVisual : IWorldEventVisual
    {
        public const float DefaultTelegraphSeconds = 1.0f;
        public const float BreachBurstSeconds = 0.75f;
        public const float DiveSeconds = 0.85f;
        public const float BreachShakeTrauma = 0.18f;
        public const float TelegraphPulseHz = 2.5f;
        public const float RingGroundY = 0.08f;

        private static readonly Color CrackWarnColor = new Color(0.95f, 0.56f, 0.18f, 0.82f);
        private static readonly Color CrackEruptColor = new Color(0.88f, 0.36f, 0.12f, 0.90f);
        private static readonly Color DustColor = new Color(0.68f, 0.56f, 0.42f, 0.62f);

        private struct Entry
        {
            public bool IsBreach;
            public Vector3 WorldPos;
            public double StartSeconds;
            public float TelegraphSeconds;
            public float TotalDuration;
            public bool ShakeFired;
            public GameObject RingGo;
            public Renderer RingRenderer;
            public GameObject DustGo;
            public Renderer DustRenderer;
            public GameObject WormModelGo;
            public Transform CutterSpinNode;
        }

        private readonly List<Entry> _entries = new List<Entry>(8);
        private bool _enabled = true;

        public string EventId => WorldEventIds.Worm;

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
        public int ActiveEntryCount => _entries.Count;
        public float LastTelegraphSeconds { get; private set; }
        public float LastPulseHz { get; private set; }
        public int BreachShakeCount { get; private set; }

        /// <summary>Triggers a worm breach: crack ring telegraph (>= 0.8 s) followed by dust plume and small screen shake.</summary>
        public void TriggerBreach(Vector3 pos, double nowSeconds, float telegraphSeconds = DefaultTelegraphSeconds)
        {
            if (!_enabled)
            {
                return;
            }

            float safeTelegraph = WorldEventVisualBase.ClampTelegraphSeconds(telegraphSeconds);
            LastTelegraphSeconds = safeTelegraph;
            LastPulseHz = WorldEventVisualBase.ClampPulseHz(TelegraphPulseHz);

            VfxCueBinding.SpawnByPrefab(
                "vfx_warning_worm",
                VfxPriority.P0_AlertBoss,
                pos + Vector3.up * RingGroundY,
                2.2f,
                safeTelegraph,
                ProceduralVfxRecipe.WarningCircle);

            GameObject ringGo = WorldEventVisualBase.CreateVisualObject(
                "WormBreachRing",
                WorldEventVisualBase.GetRingMesh(32, 0.72f, 1.0f),
                WorldEventVisualBase.SharedTransparentMaterial,
                CrackWarnColor);
            ringGo.transform.position = ViewOrigin.ToView(pos + Vector3.up * RingGroundY);
            ringGo.transform.localScale = new Vector3(1.8f, 1f, 1.8f);

            GameObject dustGo = WorldEventVisualBase.CreateVisualObject(
                "WormDustPlume",
                WorldEventVisualBase.GetCylinderMesh(),
                WorldEventVisualBase.SharedTransparentMaterial,
                new Color(DustColor.r, DustColor.g, DustColor.b, 0.15f));
            dustGo.transform.position = ViewOrigin.ToView(pos);
            dustGo.transform.localScale = new Vector3(0.6f, 0.2f, 0.6f);

            GameObject wormGo = WorldEventVisualBase.TryInstantiateFormalPrefab(
                WorldEventVisualBase.WormHeadPrefabPath,
                "WormBreachFormalModel");
            Transform cutterSpin = null;
            if (wormGo != null)
            {
                wormGo.transform.position = ViewOrigin.ToView(pos + Vector3.down * 1.4f);
                wormGo.transform.localRotation = Quaternion.Euler(0f, -90f, 65f); // 钻头斜向上破土
                wormGo.SetActive(false);
                cutterSpin = WorldEventVisualBase.FindDeepChild(wormGo.transform, "j_cutter_spin");
                ActiveObjectCount++;
            }

            _entries.Add(new Entry
            {
                IsBreach = true,
                WorldPos = pos,
                StartSeconds = nowSeconds,
                TelegraphSeconds = safeTelegraph,
                TotalDuration = safeTelegraph + BreachBurstSeconds,
                ShakeFired = false,
                RingGo = ringGo,
                RingRenderer = ringGo.GetComponent<Renderer>(),
                DustGo = dustGo,
                DustRenderer = dustGo.GetComponent<Renderer>(),
                WormModelGo = wormGo,
                CutterSpinNode = cutterSpin,
            });
            ActiveObjectCount += 2;
        }

        /// <summary>Triggers a worm dive: shrinking crack ring and settling silt/dust plume.</summary>
        public void TriggerDive(Vector3 pos, double nowSeconds)
        {
            if (!_enabled)
            {
                return;
            }

            LastPulseHz = WorldEventVisualBase.ClampPulseHz(TelegraphPulseHz);

            VfxCueBinding.SpawnByPrefab(
                "vfx_reaction_silt",
                VfxPriority.P1_ReactionFaction,
                pos + Vector3.up * RingGroundY,
                1.6f,
                DiveSeconds,
                ProceduralVfxRecipe.SteamPuff);

            GameObject ringGo = WorldEventVisualBase.CreateVisualObject(
                "WormDiveRing",
                WorldEventVisualBase.GetRingMesh(32, 0.68f, 1.0f),
                WorldEventVisualBase.SharedTransparentMaterial,
                CrackWarnColor);
            ringGo.transform.position = ViewOrigin.ToView(pos + Vector3.up * RingGroundY);
            ringGo.transform.localScale = new Vector3(2.8f, 1f, 2.8f);

            GameObject dustGo = WorldEventVisualBase.CreateVisualObject(
                "WormDiveDust",
                WorldEventVisualBase.GetCylinderMesh(),
                WorldEventVisualBase.SharedTransparentMaterial,
                DustColor);
            dustGo.transform.position = ViewOrigin.ToView(pos);
            dustGo.transform.localScale = new Vector3(1.5f, 2.2f, 1.5f);

            _entries.Add(new Entry
            {
                IsBreach = false,
                WorldPos = pos,
                StartSeconds = nowSeconds,
                TelegraphSeconds = 0f,
                TotalDuration = DiveSeconds,
                ShakeFired = true,
                RingGo = ringGo,
                RingRenderer = ringGo.GetComponent<Renderer>(),
                DustGo = dustGo,
                DustRenderer = dustGo.GetComponent<Renderer>(),
            });
            ActiveObjectCount += 2;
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

                Vector3 viewPos = ViewOrigin.ToView(e.WorldPos);
                if (e.IsBreach)
                {
                    UpdateBreach(ref e, viewPos, elapsed, nowSeconds, flashReduced);
                }
                else
                {
                    UpdateDive(ref e, viewPos, elapsed, flashReduced);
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

        private void UpdateBreach(ref Entry e, Vector3 viewPos, float elapsed, double nowSeconds, bool flashReduced)
        {
            if (elapsed < e.TelegraphSeconds)
            {
                float t = Mathf.Clamp01(elapsed / e.TelegraphSeconds);
                float pulse = WorldEventVisualBase.EvaluatePulse01(nowSeconds, TelegraphPulseHz, flashReduced);
                float radius = Mathf.Lerp(1.6f, 3.2f, t);
                if (e.RingGo != null)
                {
                    e.RingGo.transform.position = viewPos + Vector3.up * RingGroundY;
                    e.RingGo.transform.localScale = new Vector3(radius, 1f, radius);
                    float alpha = WorldEventVisualBase.ApplyFlashAlpha(Mathf.Lerp(0.45f, 0.92f, 0.5f + 0.5f * pulse), flashReduced);
                    WorldEventVisualBase.ApplyColor(e.RingRenderer, new Color(CrackWarnColor.r, CrackWarnColor.g, CrackWarnColor.b, alpha));
                }
                if (e.DustGo != null)
                {
                    e.DustGo.transform.position = viewPos;
                    float h = Mathf.Lerp(0.15f, 0.85f, t);
                    float r = Mathf.Lerp(0.6f, 1.35f, t);
                    e.DustGo.transform.localScale = new Vector3(r, h, r);
                    float dAlpha = WorldEventVisualBase.ApplyFlashAlpha(Mathf.Lerp(0.12f, 0.36f, t), flashReduced);
                    WorldEventVisualBase.ApplyColor(e.DustRenderer, new Color(DustColor.r, DustColor.g, DustColor.b, dAlpha));
                }
            }
            else
            {
                if (!e.ShakeFired)
                {
                    e.ShakeFired = true;
                    BreachShakeCount++;
                    ScreenShake.AddTrauma(BreachShakeTrauma);
                }

                float b = Mathf.Clamp01((elapsed - e.TelegraphSeconds) / BreachBurstSeconds);
                float fade = 1f - b;
                if (e.RingGo != null)
                {
                    float radius = Mathf.Lerp(3.2f, 4.4f, b);
                    e.RingGo.transform.position = viewPos + Vector3.up * RingGroundY;
                    e.RingGo.transform.localScale = new Vector3(radius, 1f, radius);
                    float alpha = WorldEventVisualBase.ApplyFlashAlpha(CrackEruptColor.a * fade, flashReduced);
                    WorldEventVisualBase.ApplyColor(e.RingRenderer, new Color(CrackEruptColor.r, CrackEruptColor.g, CrackEruptColor.b, alpha));
                }
                if (e.DustGo != null)
                {
                    e.DustGo.transform.position = viewPos + Vector3.up * (b * 1.4f);
                    float h = Mathf.Lerp(1.2f, 4.6f, Mathf.Sqrt(b));
                    float r = Mathf.Lerp(1.3f, 2.5f, b);
                    e.DustGo.transform.localScale = new Vector3(r, h, r);
                    float dAlpha = WorldEventVisualBase.ApplyFlashAlpha(DustColor.a * fade, flashReduced);
                    WorldEventVisualBase.ApplyColor(e.DustRenderer, new Color(DustColor.r, DustColor.g, DustColor.b, dAlpha));
                }
                if (e.WormModelGo != null)
                {
                    if (!e.WormModelGo.activeSelf) e.WormModelGo.SetActive(true);
                    float emergeY = Mathf.Lerp(-0.6f, 0.9f, Mathf.Sin(b * Mathf.PI));
                    e.WormModelGo.transform.position = viewPos + Vector3.up * emergeY;
                    if (e.CutterSpinNode != null)
                    {
                        e.CutterSpinNode.localRotation = Quaternion.Euler(elapsed * 540f, 0f, 0f);
                    }
                }
            }
        }

        private static void UpdateDive(ref Entry e, Vector3 viewPos, float elapsed, bool flashReduced)
        {
            float t = Mathf.Clamp01(elapsed / DiveSeconds);
            float fade = 1f - t;
            if (e.RingGo != null)
            {
                float radius = Mathf.Lerp(2.8f, 0.9f, t);
                e.RingGo.transform.position = viewPos + Vector3.up * RingGroundY;
                e.RingGo.transform.localScale = new Vector3(radius, 1f, radius);
                float alpha = WorldEventVisualBase.ApplyFlashAlpha(CrackWarnColor.a * fade, flashReduced);
                WorldEventVisualBase.ApplyColor(e.RingRenderer, new Color(CrackWarnColor.r, CrackWarnColor.g, CrackWarnColor.b, alpha));
            }
            if (e.DustGo != null)
            {
                e.DustGo.transform.position = viewPos;
                float h = Mathf.Lerp(2.4f, 0.25f, t);
                float r = Mathf.Lerp(1.5f, 2.3f, t);
                e.DustGo.transform.localScale = new Vector3(r, h, r);
                float dAlpha = WorldEventVisualBase.ApplyFlashAlpha(DustColor.a * fade, flashReduced);
                WorldEventVisualBase.ApplyColor(e.DustRenderer, new Color(DustColor.r, DustColor.g, DustColor.b, dAlpha));
            }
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
            if (e.DustGo != null)
            {
                WorldEventVisualBase.DestroyObjectSafe(e.DustGo);
                e.DustGo = null;
                e.DustRenderer = null;
                ActiveObjectCount = Mathf.Max(0, ActiveObjectCount - 1);
            }
            if (e.WormModelGo != null)
            {
                WorldEventVisualBase.DestroyObjectSafe(e.WormModelGo);
                e.WormModelGo = null;
                e.CutterSpinNode = null;
                ActiveObjectCount = Mathf.Max(0, ActiveObjectCount - 1);
            }
        }
    }
}
