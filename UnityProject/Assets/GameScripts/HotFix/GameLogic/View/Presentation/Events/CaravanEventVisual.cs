// M5 / PL-EVT-01 Event 4: Wandering Caravan dust trail and soft cyan dock marker visual.
using System.Collections.Generic;
using BinGames.Presentation;
using BinGames.Sim;
using GameLogic.View.Presentation.Vfx;
using UnityEngine;

namespace GameLogic.View.Presentation.Events
{
    /// <summary>
    /// Renders arrival/departure dust trails and a non-threatening soft cyan dock beacon
    /// (pulse strictly <= 1.5 Hz) for wandering caravan events.
    /// Zero colliders, zero cloned materials, auto-cleans to 0 objects.
    /// </summary>
    public sealed class CaravanEventVisual : IWorldEventVisual
    {
        public const float DefaultTravelSeconds = 2.2f;
        public const float DefaultDockHoldSeconds = 10.0f;
        public const float DockPulseHz = 1.2f;
        public const float MaxDockPulseHz = 1.5f;
        public const float GroundY = 0.08f;

        private static readonly Color DockCyanColor = new Color(0.32f, 0.90f, 0.96f, 0.80f);
        private static readonly Color DustTrailColor = new Color(0.74f, 0.66f, 0.52f, 0.48f);

        private struct Entry
        {
            public bool IsArrive;
            public Vector3 StartWorldPos;
            public Vector3 EndWorldPos;
            public Vector3 DockWorldPos;
            public double StartSeconds;
            public float TravelSeconds;
            public float TotalDuration;
            public GameObject DockRingGo;
            public Renderer DockRingRenderer;
            public GameObject Dust0Go;
            public Renderer Dust0Renderer;
            public GameObject Dust1Go;
            public Renderer Dust1Renderer;
            public GameObject Dust2Go;
            public Renderer Dust2Renderer;
            public GameObject CaravanModelGo;
        }

        private readonly List<Entry> _entries = new List<Entry>(4);
        private bool _enabled = true;

        public string EventId => WorldEventIds.Caravan;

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
        public float LastPulseHz { get; private set; }

        /// <summary>Triggers caravan arrival dust trail from startPos to dockPos plus soft cyan dock marker.</summary>
        public void TriggerArrive(Vector3 startPos, Vector3 dockPos, double nowSeconds,
            float travelSeconds = DefaultTravelSeconds, float dockHoldSeconds = DefaultDockHoldSeconds)
        {
            if (!_enabled)
            {
                return;
            }
            float safeTravel = travelSeconds > 0.2f ? travelSeconds : 0.2f;
            float safeHold = dockHoldSeconds >= 0f ? dockHoldSeconds : 0f;
            SpawnEntry(true, startPos, dockPos, dockPos, nowSeconds, safeTravel, safeTravel + safeHold);
        }

        /// <summary>Triggers caravan departure dust trail from dockPos to exitPos and fades out the dock marker.</summary>
        public void TriggerDepart(Vector3 dockPos, Vector3 exitPos, double nowSeconds,
            float travelSeconds = DefaultTravelSeconds)
        {
            if (!_enabled)
            {
                return;
            }
            float safeTravel = travelSeconds > 0.2f ? travelSeconds : 0.2f;
            SpawnEntry(false, dockPos, exitPos, dockPos, nowSeconds, safeTravel, safeTravel);
        }

        public void Tick(double nowSeconds, float dt, bool flashReduced)
        {
            if (_entries.Count == 0)
            {
                return;
            }

            float safeHz = Mathf.Min(MaxDockPulseHz, WorldEventVisualBase.ClampPulseHz(DockPulseHz));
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

                float travelT = Mathf.Clamp01(elapsed / e.TravelSeconds);
                float pulse = WorldEventVisualBase.EvaluatePulse01(nowSeconds, safeHz, flashReduced);

                // Soft cyan dock ring (non-threatening, <= 1.5 Hz)
                if (e.DockRingGo != null)
                {
                    e.DockRingGo.transform.position = ViewOrigin.ToView(e.DockWorldPos + Vector3.up * GroundY);
                    float radius = Mathf.Lerp(2.35f, 2.75f, pulse);
                    e.DockRingGo.transform.localScale = new Vector3(radius, 1f, radius);
                    float baseAlpha = e.IsArrive
                        ? Mathf.Lerp(0.45f, DockCyanColor.a, 0.35f + 0.65f * pulse)
                        : DockCyanColor.a * (1f - travelT);
                    float alpha = WorldEventVisualBase.ApplyFlashAlpha(baseAlpha, flashReduced);
                    WorldEventVisualBase.ApplyColor(e.DockRingRenderer, new Color(DockCyanColor.r, DockCyanColor.g, DockCyanColor.b, alpha));
                }

                // Trailing feathered dust clouds behind moving caravan
                float dustFade = elapsed <= e.TravelSeconds ? 1f : Mathf.Clamp01(1f - (elapsed - e.TravelSeconds) / 0.65f);
                UpdateDustDisc(e.Dust0Go, e.Dust0Renderer, in e, travelT, 0.04f, -0.32f, dustFade, flashReduced);
                UpdateDustDisc(e.Dust1Go, e.Dust1Renderer, in e, travelT, 0.14f, 0.35f, dustFade * 0.82f, flashReduced);
                UpdateDustDisc(e.Dust2Go, e.Dust2Renderer, in e, travelT, 0.26f, -0.18f, dustFade * 0.62f, flashReduced);
                if (e.CaravanModelGo != null)
                {
                    Vector3 curPos = Vector3.Lerp(e.StartWorldPos, e.EndWorldPos, travelT);
                    e.CaravanModelGo.transform.position = ViewOrigin.ToView(curPos);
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

        private void SpawnEntry(bool isArrive, Vector3 startPos, Vector3 endPos, Vector3 dockPos,
            double nowSeconds, float travelSeconds, float totalDuration)
        {
            LastPulseHz = Mathf.Min(MaxDockPulseHz, WorldEventVisualBase.ClampPulseHz(DockPulseHz));

            GameObject ringGo = WorldEventVisualBase.CreateVisualObject(
                "CaravanDockRing",
                WorldEventVisualBase.GetRingMesh(32, 0.56f, 1.0f),
                WorldEventVisualBase.SharedRingMaterial,
                DockCyanColor);
            ringGo.transform.position = ViewOrigin.ToView(dockPos + Vector3.up * GroundY);
            ringGo.transform.localScale = new Vector3(2.55f, 1f, 2.55f);

            Mesh discMesh = WorldEventVisualBase.GetDiscMesh();
            GameObject d0 = WorldEventVisualBase.CreateVisualObject("CaravanDust_0", discMesh, WorldEventVisualBase.SharedRadialMaterial, DustTrailColor);
            GameObject d1 = WorldEventVisualBase.CreateVisualObject("CaravanDust_1", discMesh, WorldEventVisualBase.SharedRadialMaterial, DustTrailColor);
            GameObject d2 = WorldEventVisualBase.CreateVisualObject("CaravanDust_2", discMesh, WorldEventVisualBase.SharedRadialMaterial, DustTrailColor);
            Vector3 startView = ViewOrigin.ToView(startPos + Vector3.up * 0.05f);
            d0.transform.position = startView;
            d1.transform.position = startView;
            d2.transform.position = startView;

            VfxCueBinding.SpawnByPrefab(
                "vfx_reaction_silt",
                VfxPriority.P3_Ambient,
                Vector3.Lerp(startPos, endPos, 0.35f) + Vector3.up * 0.12f,
                1.35f,
                Mathf.Min(1.6f, travelSeconds),
                ProceduralVfxRecipe.SteamPuff);

            GameObject caravanGo = WorldEventVisualBase.TryInstantiateFormalPrefab(
                WorldEventVisualBase.CaravanPrefabPath,
                "CaravanFormalModel");
            if (caravanGo != null)
            {
                caravanGo.transform.position = ViewOrigin.ToView(startPos);
                Vector3 moveDir = endPos - startPos;
                moveDir.y = 0f;
                if (moveDir.sqrMagnitude > 1e-4f)
                {
                    // 正式商队资产原生朝向 +X，先绕 Y 转 -90° 对齐 +Z 后再对准行进方向
                    caravanGo.transform.rotation = Quaternion.LookRotation(moveDir.normalized, Vector3.up) * Quaternion.Euler(0f, -90f, 0f);
                }
                ActiveObjectCount++;
            }

            _entries.Add(new Entry
            {
                IsArrive = isArrive,
                StartWorldPos = startPos,
                EndWorldPos = endPos,
                DockWorldPos = dockPos,
                StartSeconds = nowSeconds,
                TravelSeconds = travelSeconds,
                TotalDuration = totalDuration,
                DockRingGo = ringGo,
                DockRingRenderer = ringGo.GetComponent<Renderer>(),
                Dust0Go = d0,
                Dust0Renderer = d0.GetComponent<Renderer>(),
                Dust1Go = d1,
                Dust1Renderer = d1.GetComponent<Renderer>(),
                Dust2Go = d2,
                Dust2Renderer = d2.GetComponent<Renderer>(),
                CaravanModelGo = caravanGo,
            });
            ActiveObjectCount += 4;
        }

        private static void UpdateDustDisc(GameObject go, Renderer r, in Entry e, float travelT, float lag, float lateralOffset, float fade, bool flashReduced)
        {
            if (go == null)
            {
                return;
            }
            float t = Mathf.Clamp01(travelT - lag);
            Vector3 dir = e.EndWorldPos - e.StartWorldPos;
            dir.y = 0f;
            Vector3 side = dir.sqrMagnitude > 1e-4f
                ? Vector3.Cross(Vector3.up, dir.normalized)
                : Vector3.right;
            Vector3 worldPos = Vector3.Lerp(e.StartWorldPos, e.EndWorldPos, t) + side * lateralOffset;
            go.transform.position = ViewOrigin.ToView(worldPos + Vector3.up * 0.055f);
            float scale = Mathf.Lerp(1.35f, 2.75f, lag * 3.0f);
            go.transform.localScale = new Vector3(scale, 1f, scale);
            float alpha = WorldEventVisualBase.ApplyFlashAlpha(DustTrailColor.a * fade, flashReduced);
            WorldEventVisualBase.ApplyColor(r, new Color(DustTrailColor.r, DustTrailColor.g, DustTrailColor.b, alpha));
        }

        private void DestroyEntry(ref Entry e)
        {
            DestroySingle(ref e.DockRingGo, ref e.DockRingRenderer);
            DestroySingle(ref e.Dust0Go, ref e.Dust0Renderer);
            DestroySingle(ref e.Dust1Go, ref e.Dust1Renderer);
            DestroySingle(ref e.Dust2Go, ref e.Dust2Renderer);
            if (e.CaravanModelGo != null)
            {
                WorldEventVisualBase.DestroyObjectSafe(e.CaravanModelGo);
                e.CaravanModelGo = null;
                ActiveObjectCount = Mathf.Max(0, ActiveObjectCount - 1);
            }
        }

        private void DestroySingle(ref GameObject go, ref Renderer r)
        {
            if (go != null)
            {
                WorldEventVisualBase.DestroyObjectSafe(go);
                go = null;
                r = null;
                ActiveObjectCount = Mathf.Max(0, ActiveObjectCount - 1);
            }
        }
    }
}
