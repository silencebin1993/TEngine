// M5 / PL-EVT-01 Event 5: Decoy Terminal flaw glint and ambush shockwave visual.
using System.Collections.Generic;
using BinGames.Presentation;
using BinGames.Sim;
using GameLogic.View.Presentation.Vfx;
using UnityEngine;

namespace GameLogic.View.Presentation.Events
{
    /// <summary>
    /// Decoy terminal presentation visual:
    /// 1) Subtle pulsing flaw glint at the decoy terminal (pulse strictly &lt;= 2.0 Hz);
    /// 2) Ambush warning ring (telegraph &gt;= 0.8 s) followed by P0 ambush shockwave burst.
    /// Zero colliders, zero cloned materials, zero GC when idle, cleans to 0 objects.
    /// </summary>
    public sealed class DecoyTerminalVisual : IWorldEventVisual
    {
        public const float DecoyGlintPulseHz = 1.8f;
        public const float MaxDecoyPulseHz = 2.0f;
        public const float DefaultDecoyDuration = 6.0f;
        public const float DefaultAmbushTelegraphSeconds = 0.8f;
        public const float AmbushShockwaveSeconds = 0.65f;
        public const float GroundY = 0.09f;

        private static readonly Color GlintCoreColor = new Color(1.0f, 0.78f, 0.26f, 0.86f);
        private static readonly Color GlintRingColor = new Color(1.0f, 0.66f, 0.20f, 0.76f);
        private static readonly Color AmbushWarnColor = new Color(1.0f, 0.28f, 0.14f, 0.92f);
        private static readonly Color AmbushShockColor = new Color(1.0f, 0.46f, 0.16f, 0.90f);

        private struct DecoyEntry
        {
            public Vector3 WorldPos;
            public double StartSeconds;
            public float Duration;
            public GameObject CoreGo;
            public Renderer CoreRenderer;
            public GameObject RingGo;
            public Renderer RingRenderer;
            public GameObject TerminalModelGo;
        }

        private struct AmbushEntry
        {
            public Vector3 WorldPos;
            public double StartSeconds;
            public float TelegraphSeconds;
            public float TotalDuration;
            public bool ShockwaveFired;
            public GameObject RingGo;
            public Renderer RingRenderer;
            public GameObject ColumnGo;
            public Renderer ColumnRenderer;
            public GameObject TerminalModelGo;
        }

        private readonly List<DecoyEntry> _decoys = new List<DecoyEntry>(4);
        private readonly List<AmbushEntry> _ambushes = new List<AmbushEntry>(4);
        private bool _enabled = true;

        public string EventId => WorldEventIds.Decoy;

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
        public int DecoyCount => _decoys.Count;
        public int AmbushCount => _ambushes.Count;
        public int AmbushShockwaveCount { get; private set; }
        public float LastTelegraphSeconds { get; private set; }
        public float LastPulseHz { get; private set; }

        /// <summary>Spawns a subtle flaw glint beacon at a decoy terminal (pulse capped &lt;= 2.0 Hz).</summary>
        public void TriggerDecoy(Vector3 pos, double nowSeconds)
        {
            TriggerDecoy(pos, nowSeconds, DefaultDecoyDuration);
        }

        /// <summary>Spawns a subtle flaw glint beacon at a decoy terminal with explicit duration.</summary>
        public void TriggerDecoy(Vector3 pos, double nowSeconds, float duration)
        {
            if (!_enabled)
            {
                return;
            }

            float safeDuration = duration > 0.2f ? duration : DefaultDecoyDuration;
            float clampedHz = Mathf.Min(WorldEventVisualBase.ClampPulseHz(DecoyGlintPulseHz), MaxDecoyPulseHz);
            LastPulseHz = clampedHz;

            // 使用 Additive 径向柔边星芒微光位于终端顶部（y=1.62m，正式模型高 1.56m），精致克制不糊顶
            GameObject coreGo = WorldEventVisualBase.CreateVisualObject(
                "DecoyFlawCore",
                WorldEventVisualBase.GetDiscMesh(),
                WorldEventVisualBase.SharedRadialGlowMaterial,
                GlintCoreColor);
            coreGo.transform.position = ViewOrigin.ToView(pos + Vector3.up * 1.62f);
            coreGo.transform.rotation = Quaternion.Euler(-35f, 0f, 0f);
            coreGo.transform.localScale = Vector3.one * 0.48f;

            GameObject ringGo = WorldEventVisualBase.CreateVisualObject(
                "DecoyFlawRing",
                WorldEventVisualBase.GetRingMesh(32, 0.54f, 1.0f),
                WorldEventVisualBase.SharedRingMaterial,
                GlintRingColor);
            ringGo.transform.position = ViewOrigin.ToView(pos + Vector3.up * GroundY);
            ringGo.transform.localScale = new Vector3(1.65f, 1f, 1.65f);

            GameObject termGo = WorldEventVisualBase.TryInstantiateFormalPrefab(
                WorldEventVisualBase.DecoyTerminalPrefabPath,
                "DecoyTerminalFormalModel");
            if (termGo != null)
            {
                termGo.transform.position = ViewOrigin.ToView(pos);
                ActiveObjectCount++;
            }

            _decoys.Add(new DecoyEntry
            {
                WorldPos = pos,
                StartSeconds = nowSeconds,
                Duration = safeDuration,
                CoreGo = coreGo,
                CoreRenderer = coreGo.GetComponent<Renderer>(),
                RingGo = ringGo,
                RingRenderer = ringGo.GetComponent<Renderer>(),
                TerminalModelGo = termGo,
            });
            ActiveObjectCount += 2;
        }

        /// <summary>续期或补建同位置潜伏终端微闪（供真实战役状态持续保活，避免超过默认时长后终端凭空消失）。</summary>
        public void RefreshDecoy(Vector3 pos, double nowSeconds, float duration = DefaultDecoyDuration)
        {
            if (!_enabled)
            {
                return;
            }
            float safeDuration = duration > 0.2f ? duration : DefaultDecoyDuration;
            for (int i = 0; i < _decoys.Count; i++)
            {
                Vector3 delta = _decoys[i].WorldPos - pos;
                delta.y = 0f;
                if (delta.sqrMagnitude <= 2.25f)
                {
                    DecoyEntry e = _decoys[i];
                    e.StartSeconds = nowSeconds;
                    e.Duration = safeDuration;
                    _decoys[i] = e;
                    return;
                }
            }
            TriggerDecoy(pos, nowSeconds, safeDuration);
        }

        /// <summary>Triggers the decoy ambush sequence with warning ring clamped &gt;= 0.8 s and P0 VfxPool shockwave.</summary>
        public void TriggerAmbush(Vector3 pos, double nowSeconds)
        {
            TriggerAmbush(pos, nowSeconds, DefaultAmbushTelegraphSeconds);
        }

        /// <summary>Triggers the decoy ambush sequence with requested telegraph clamped &gt;= 0.8 s.</summary>
        public void TriggerAmbush(Vector3 pos, double nowSeconds, float telegraphSeconds)
        {
            if (!_enabled)
            {
                return;
            }

            float safeTelegraph = WorldEventVisualBase.ClampTelegraphSeconds(telegraphSeconds);
            LastTelegraphSeconds = safeTelegraph;
            LastPulseHz = Mathf.Min(WorldEventVisualBase.ClampPulseHz(DecoyGlintPulseHz), MaxDecoyPulseHz);

            // 若同位置已有潜伏诱饵终端，停止潜伏琥珀微闪并无缝接管其正式 3D 终端模型；否则实例化正式 3D 诱饵终端本体，杜绝空心环无实体
            GameObject termGo = null;
            for (int i = _decoys.Count - 1; i >= 0; i--)
            {
                Vector3 delta = _decoys[i].WorldPos - pos;
                delta.y = 0f;
                if (delta.sqrMagnitude <= 2.25f)
                {
                    DecoyEntry existing = _decoys[i];
                    if (termGo == null && existing.TerminalModelGo != null)
                    {
                        termGo = existing.TerminalModelGo;
                        existing.TerminalModelGo = null;
                    }
                    DestroyDecoyObjects(in existing);
                    _decoys.RemoveAt(i);
                }
            }
            if (termGo == null)
            {
                termGo = WorldEventVisualBase.TryInstantiateFormalPrefab(
                    WorldEventVisualBase.DecoyTerminalPrefabPath,
                    "DecoyAmbushTerminalModel");
                if (termGo != null)
                {
                    termGo.transform.position = ViewOrigin.ToView(pos);
                    ActiveObjectCount++;
                }
            }

            VfxCueBinding.SpawnByPrefab(
                "vfx_warning_ground",
                VfxPriority.P0_AlertBoss,
                pos + Vector3.up * GroundY,
                1.2f,
                safeTelegraph,
                ProceduralVfxRecipe.WarningCircle);

            GameObject ringGo = WorldEventVisualBase.CreateVisualObject(
                "DecoyAmbushRing",
                WorldEventVisualBase.GetRingMesh(32, 0.54f, 1.0f),
                WorldEventVisualBase.SharedRingMaterial,
                AmbushWarnColor);
            ringGo.transform.position = ViewOrigin.ToView(pos + Vector3.up * GroundY);
            ringGo.transform.localScale = new Vector3(2.8f, 1f, 2.8f);

            // 伏击冲击柱使用窄直渐尖能源脉冲束从终端核心向上爆发，彻底杜绝空心倒锥漏斗观感
            GameObject columnGo = WorldEventVisualBase.CreateVisualObject(
                "DecoyAmbushColumn",
                WorldEventVisualBase.GetSlenderColumnMesh(),
                WorldEventVisualBase.SharedBeamMaterial,
                AmbushShockColor);
            columnGo.transform.position = ViewOrigin.ToView(pos + Vector3.up * 0.45f);
            columnGo.transform.localScale = new Vector3(0.65f, 0.1f, 0.65f);
            columnGo.SetActive(false);

            _ambushes.Add(new AmbushEntry
            {
                WorldPos = pos,
                StartSeconds = nowSeconds,
                TelegraphSeconds = safeTelegraph,
                TotalDuration = safeTelegraph + AmbushShockwaveSeconds,
                ShockwaveFired = false,
                RingGo = ringGo,
                RingRenderer = ringGo.GetComponent<Renderer>(),
                ColumnGo = columnGo,
                ColumnRenderer = columnGo.GetComponent<Renderer>(),
                TerminalModelGo = termGo,
            });
            ActiveObjectCount += 2;
        }

        public void Tick(double nowSeconds, float dt, bool flashReduced)
        {
            if (_decoys.Count == 0 && _ambushes.Count == 0)
            {
                return;
            }

            float hz = Mathf.Min(WorldEventVisualBase.ClampPulseHz(DecoyGlintPulseHz), MaxDecoyPulseHz);
            bool anyRemoved = false;

            for (int i = _decoys.Count - 1; i >= 0; i--)
            {
                DecoyEntry entry = _decoys[i];
                double elapsed = nowSeconds - entry.StartSeconds;
                if (elapsed >= entry.Duration)
                {
                    DestroyDecoyObjects(in entry);
                    _decoys.RemoveAt(i);
                    anyRemoved = true;
                    continue;
                }

                float pulse = WorldEventVisualBase.EvaluatePulse01(nowSeconds, hz, flashReduced);
                float coreScale = 0.42f + 0.18f * pulse;
                if (entry.CoreGo != null)
                {
                    entry.CoreGo.transform.localScale = Vector3.one * coreScale;
                }
                if (entry.CoreRenderer != null)
                {
                    Color c = GlintCoreColor;
                    c.a = WorldEventVisualBase.ApplyFlashAlpha(0.55f + 0.35f * pulse, flashReduced);
                    WorldEventVisualBase.ApplyColor(entry.CoreRenderer, c, c * 1.4f);
                }

                float ringScale = 1.48f + 0.42f * pulse;
                if (entry.RingGo != null)
                {
                    entry.RingGo.transform.localScale = new Vector3(ringScale, 1f, ringScale);
                }
                if (entry.RingRenderer != null)
                {
                    Color rc = GlintRingColor;
                    rc.a = WorldEventVisualBase.ApplyFlashAlpha(0.42f + 0.36f * (1f - pulse), flashReduced);
                    WorldEventVisualBase.ApplyColor(entry.RingRenderer, rc);
                }
            }

            for (int i = _ambushes.Count - 1; i >= 0; i--)
            {
                AmbushEntry entry = _ambushes[i];
                double elapsed = nowSeconds - entry.StartSeconds;
                if (elapsed >= entry.TotalDuration)
                {
                    DestroyAmbushObjects(in entry);
                    _ambushes.RemoveAt(i);
                    anyRemoved = true;
                    continue;
                }

                if (elapsed < entry.TelegraphSeconds)
                {
                    float pulse = WorldEventVisualBase.EvaluatePulse01(nowSeconds, hz, flashReduced);
                    float progress = Mathf.Clamp01((float)(elapsed / entry.TelegraphSeconds));
                    float ringRadius = Mathf.Lerp(1.8f, 3.6f, progress);
                    if (entry.RingGo != null)
                    {
                        entry.RingGo.transform.localScale = new Vector3(ringRadius, 1f, ringRadius);
                    }
                    if (entry.RingRenderer != null)
                    {
                        Color wc = AmbushWarnColor;
                        wc.a = WorldEventVisualBase.ApplyFlashAlpha(0.45f + 0.45f * pulse, flashReduced);
                        WorldEventVisualBase.ApplyColor(entry.RingRenderer, wc);
                    }
                }
                else
                {
                    if (!entry.ShockwaveFired)
                    {
                        entry.ShockwaveFired = true;
                        AmbushShockwaveCount++;
                        VfxCueBinding.SpawnByPrefab(
                            "vfx_attack_explosion",
                            VfxPriority.P0_AlertBoss,
                            entry.WorldPos + Vector3.up * GroundY,
                            3.0f,
                            AmbushShockwaveSeconds,
                            ProceduralVfxRecipe.Burst);
                        if (entry.ColumnGo != null)
                        {
                            entry.ColumnGo.SetActive(true);
                        }
                    }

                    float t = Mathf.Clamp01((float)((elapsed - entry.TelegraphSeconds) / AmbushShockwaveSeconds));
                    float fade = 1f - t;
                    float ringRadius = Mathf.Lerp(1.6f, 6.2f, t);
                    if (entry.RingGo != null)
                    {
                        entry.RingGo.transform.localScale = new Vector3(ringRadius, 1f, ringRadius);
                    }
                    if (entry.RingRenderer != null)
                    {
                        Color sc = AmbushShockColor;
                        sc.a = WorldEventVisualBase.ApplyFlashAlpha(0.92f * fade, flashReduced);
                        WorldEventVisualBase.ApplyColor(entry.RingRenderer, sc, sc * 1.2f);
                    }
                    if (entry.ColumnGo != null)
                    {
                        float colW = Mathf.Lerp(1.05f, 0.32f, t);
                        float colH = Mathf.Lerp(4.6f, 0.4f, t);
                        entry.ColumnGo.transform.localScale = new Vector3(colW, colH, colW);
                    }
                    if (entry.ColumnRenderer != null)
                    {
                        Color cc = AmbushShockColor;
                        cc.a = WorldEventVisualBase.ApplyFlashAlpha(0.75f * fade, flashReduced);
                        WorldEventVisualBase.ApplyColor(entry.ColumnRenderer, cc, cc * 1.3f);
                    }
                    _ambushes[i] = entry;
                }
            }

            if (anyRemoved && _decoys.Count == 0 && _ambushes.Count == 0)
            {
                WorldEventVisualBase.DestroyEventsRootIfEmpty();
            }
        }

        public void Clear()
        {
            for (int i = 0; i < _decoys.Count; i++)
            {
                DecoyEntry entry = _decoys[i];
                DestroyDecoyObjects(in entry);
            }
            _decoys.Clear();

            for (int i = 0; i < _ambushes.Count; i++)
            {
                AmbushEntry entry = _ambushes[i];
                DestroyAmbushObjects(in entry);
            }
            _ambushes.Clear();

            ActiveObjectCount = 0;
            WorldEventVisualBase.DestroyEventsRootIfEmpty();
        }

        private void DestroyDecoyObjects(in DecoyEntry entry)
        {
            if (entry.CoreGo != null)
            {
                WorldEventVisualBase.DestroyObjectSafe(entry.CoreGo);
                ActiveObjectCount = Mathf.Max(0, ActiveObjectCount - 1);
            }
            if (entry.RingGo != null)
            {
                WorldEventVisualBase.DestroyObjectSafe(entry.RingGo);
                ActiveObjectCount = Mathf.Max(0, ActiveObjectCount - 1);
            }
            if (entry.TerminalModelGo != null)
            {
                WorldEventVisualBase.DestroyObjectSafe(entry.TerminalModelGo);
                ActiveObjectCount = Mathf.Max(0, ActiveObjectCount - 1);
            }
        }

        private void DestroyAmbushObjects(in AmbushEntry entry)
        {
            if (entry.RingGo != null)
            {
                WorldEventVisualBase.DestroyObjectSafe(entry.RingGo);
                ActiveObjectCount = Mathf.Max(0, ActiveObjectCount - 1);
            }
            if (entry.ColumnGo != null)
            {
                WorldEventVisualBase.DestroyObjectSafe(entry.ColumnGo);
                ActiveObjectCount = Mathf.Max(0, ActiveObjectCount - 1);
            }
            if (entry.TerminalModelGo != null)
            {
                WorldEventVisualBase.DestroyObjectSafe(entry.TerminalModelGo);
                ActiveObjectCount = Mathf.Max(0, ActiveObjectCount - 1);
            }
        }
    }
}
