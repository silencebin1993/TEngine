// M5 / PL-EVT-01 Event 2: Signal Ghost possession presentation visual.
using System;
using System.Collections.Generic;
using BinGames.Presentation;
using BinGames.Sim;
using GameLogic.View.Presentation.Vfx;
using UnityEngine;

namespace GameLogic.View.Presentation.Events
{
    /// <summary>
    /// Renders a slightly offset translucent glitch silhouette shell around a possessed target.
    /// Flicker/jitter frequency is strictly capped at <= 3.0 Hz (default 2.4 Hz).
    /// When flash reduction is enabled, switches completely to a static indicator (zero flicker, zero jitter amplitude).
    /// </summary>
    public sealed class SignalGhostVisual : IWorldEventVisual
    {
        public const float DefaultPulseHz = 2.4f;
        public const float MaxGlitchOffset = 0.22f;
        public const float ShellAlphaNormal = 0.48f;
        public const float ShellAlphaReduced = 0.36f;

        private static readonly Color GhostColor = new Color(0.56f, 0.34f, 0.96f, ShellAlphaNormal);
        private static readonly Color GhostStaticColor = new Color(0.46f, 0.62f, 0.95f, ShellAlphaReduced);
        private static readonly Vector3 DefaultShellScale = new Vector3(1.28f, 1.45f, 1.28f);

        private struct Entry
        {
            public int TargetId;
            public Transform TargetRoot;
            public Vector3 FallbackWorldPos;
            public double StartSeconds;
            public double EndSeconds;
            public GameObject ShellGo;
            public Renderer ShellRenderer;
        }

        private readonly List<Entry> _entries = new List<Entry>(8);
        private bool _enabled = true;

        public string EventId => WorldEventIds.Ghost;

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
        public int PossessedCount => _entries.Count;
        public float ActivePulseHz { get; private set; }
        public float CurrentGlitchAmplitude { get; private set; }
        public bool LastFlashReduced { get; private set; }

        public bool IsPossessing(int targetId)
        {
            for (int i = 0; i < _entries.Count; i++)
            {
                if (_entries[i].TargetId == targetId)
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>Starts or refreshes possession shell visuals for a target.</summary>
        public void TriggerPossess(int targetId, Transform targetRoot, float duration, double nowSeconds)
        {
            if (!_enabled)
            {
                return;
            }

            EndPossess(targetId);

            float safeDuration = duration > 0.1f ? duration : 0.1f;
            Vector3 worldPos = targetRoot != null ? ViewOrigin.ToWorld(targetRoot.position) : Vector3.zero;

            VfxCueBinding.SpawnByPrefab(
                "vfx_signal_ghost_capture",
                VfxPriority.P1_ReactionFaction,
                worldPos + Vector3.up * 0.6f,
                1.4f,
                Mathf.Min(1.2f, safeDuration),
                ProceduralVfxRecipe.SignalPulse);

            GameObject shellGo = WorldEventVisualBase.CreateVisualObject(
                "SignalGhostShell",
                WorldEventVisualBase.GetBoxMesh(),
                WorldEventVisualBase.SharedTransparentMaterial,
                GhostStaticColor);
            shellGo.transform.position = ViewOrigin.ToView(worldPos) + Vector3.up * 0.72f;
            shellGo.transform.rotation = targetRoot != null ? targetRoot.rotation : Quaternion.identity;
            shellGo.transform.localScale = DefaultShellScale;

            _entries.Add(new Entry
            {
                TargetId = targetId,
                TargetRoot = targetRoot,
                FallbackWorldPos = worldPos,
                StartSeconds = nowSeconds,
                EndSeconds = nowSeconds + safeDuration,
                ShellGo = shellGo,
                ShellRenderer = shellGo.GetComponent<Renderer>(),
            });
            ActiveObjectCount++;
            ActivePulseHz = WorldEventVisualBase.ClampPulseHz(DefaultPulseHz);
        }

        /// <summary>Ends possession visual immediately and destroys its silhouette shell.</summary>
        public void EndPossess(int targetId)
        {
            for (int i = _entries.Count - 1; i >= 0; i--)
            {
                if (_entries[i].TargetId == targetId)
                {
                    Entry e = _entries[i];
                    DestroyEntry(ref e);
                    _entries.RemoveAt(i);
                }
            }
            if (_entries.Count == 0)
            {
                ActivePulseHz = 0f;
                CurrentGlitchAmplitude = 0f;
                WorldEventVisualBase.DestroyEventsRootIfEmpty();
            }
        }

        public void Tick(double nowSeconds, float dt, bool flashReduced)
        {
            if (_entries.Count == 0)
            {
                return;
            }

            LastFlashReduced = flashReduced;
            float clampedHz = WorldEventVisualBase.ClampPulseHz(DefaultPulseHz);
            float maxAmp = 0f;
            ActivePulseHz = flashReduced ? 0f : clampedHz;

            for (int i = _entries.Count - 1; i >= 0; i--)
            {
                Entry e = _entries[i];
                if (nowSeconds >= e.EndSeconds)
                {
                    DestroyEntry(ref e);
                    _entries.RemoveAt(i);
                    continue;
                }

                Vector3 baseViewPos;
                Quaternion rot;
                if (e.TargetRoot != null)
                {
                    baseViewPos = e.TargetRoot.position;
                    rot = e.TargetRoot.rotation;
                    e.FallbackWorldPos = ViewOrigin.ToWorld(baseViewPos);
                }
                else
                {
                    baseViewPos = ViewOrigin.ToView(e.FallbackWorldPos);
                    rot = Quaternion.identity;
                }

                if (e.ShellGo != null)
                {
                    if (flashReduced)
                    {
                        // Strict static indicator: zero flicker, zero jitter offset.
                        e.ShellGo.transform.position = baseViewPos + Vector3.up * 0.72f;
                        e.ShellGo.transform.rotation = rot;
                        e.ShellGo.transform.localScale = DefaultShellScale;
                        WorldEventVisualBase.ApplyColor(e.ShellRenderer, GhostStaticColor);
                    }
                    else
                    {
                        float phase = (float)(nowSeconds * clampedHz * 2.0 * Math.PI) + e.TargetId * 1.17f;
                        float pulse01 = 0.5f + 0.5f * Mathf.Sin(phase);
                        float offsetX = Mathf.Sin(phase) * MaxGlitchOffset;
                        float offsetZ = Mathf.Cos(phase * 0.5f) * (MaxGlitchOffset * 0.5f);
                        float amp = Mathf.Sqrt(offsetX * offsetX + offsetZ * offsetZ);
                        if (amp > maxAmp)
                        {
                            maxAmp = amp;
                        }

                        e.ShellGo.transform.position = baseViewPos + new Vector3(offsetX, 0.72f, offsetZ);
                        e.ShellGo.transform.rotation = rot;
                        float s = 1.0f + 0.06f * pulse01;
                        e.ShellGo.transform.localScale = DefaultShellScale * s;

                        float alpha = Mathf.Lerp(0.24f, GhostColor.a, pulse01);
                        WorldEventVisualBase.ApplyColor(e.ShellRenderer, new Color(GhostColor.r, GhostColor.g, GhostColor.b, alpha));
                    }
                }

                _entries[i] = e;
            }

            CurrentGlitchAmplitude = flashReduced ? 0f : maxAmp;
            if (_entries.Count == 0)
            {
                ActivePulseHz = 0f;
                CurrentGlitchAmplitude = 0f;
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
            ActivePulseHz = 0f;
            CurrentGlitchAmplitude = 0f;
            WorldEventVisualBase.DestroyEventsRootIfEmpty();
        }

        private void DestroyEntry(ref Entry e)
        {
            if (e.ShellGo != null)
            {
                WorldEventVisualBase.DestroyObjectSafe(e.ShellGo);
                e.ShellGo = null;
                e.ShellRenderer = null;
                ActiveObjectCount = Mathf.Max(0, ActiveObjectCount - 1);
            }
        }
    }
}
