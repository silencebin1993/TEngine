using System;
using System.Collections.Generic;
using BinGames.Presentation;
using BinGames.Sim;
using GameLogic.Campaign.Blueprint;
using GameLogic.Campaign.Feedback;
using UnityEngine;

namespace GameLogic.View.Presentation.Morph
{
    /// <summary>
    /// Pre-registered weapon variant mesh slots for hot-swapping once derived meshes are ready.
    /// </summary>
    public readonly struct WeaponVariantMeshes
    {
        public readonly Mesh Morph;
        public readonly Mesh Nozzle;
        public readonly Mesh Coil;

        public WeaponVariantMeshes(Mesh morph, Mesh nozzle, Mesh coil)
        {
            Morph = morph;
            Nozzle = nozzle;
            Coil = coil;
        }
    }

    /// <summary>
    /// M4 morph showcase presentation layer (pure visuals; never changes gameplay timing or state).
    /// Hooks into <see cref="MachineMorphView"/> via its default-null presentation delegates and
    /// strictly tracks <see cref="MachineMorph.TransitionSeconds"/>.
    /// </summary>
    public static class MorphShowcase
    {
        public const float AnticipationEnd = 0.2f;
        public const float AnticipationScale = 0.04f;
        public const float ExpandPeakProgress = 0.8f;
        public const float ExpandPeakScale = 1.15f;
        public const float CollapseOvershootC1 = 1.165f; // Produces peak ~1.050 around p=0.36
        public const float LockSparkProgress = 0.85f;
        public const int MaxSparksPerLock = 16;
        public const int SparksPerLock = 14;
        public const int SteamPuffsPerCollapse = 6;
        public const float SparkMaxLifetimeSeconds = 0.25f;
        public const float SteamLifetimeSeconds = 0.24f;
        public const float UplinkCooldownSeconds = 1.5f;
        public const float SquatPitchDeg = 3f;
        public const float SquatYOffset = -0.05f;
        public const float SquatDurationSeconds = 0.18f;
        public const float UplinkNudgeSeconds = 0.25f;
        public const float UplinkNudgeFraction = 0.04f;
        public const float UplinkShakeTrauma = 0.12f;

        private const int MaxPooledParticles = 128;
        private const float MinVisualScale = 0.02f;
        private const string ParticleRootName = "[MorphParticles]";

        private struct ActiveTransition
        {
            public int LogicId;
            public bool Expanding;
            public float Prev0;
            public float Prev1;
            public float Prev2;
            public bool Sparked0;
            public bool Sparked1;
            public bool Sparked2;
            public bool Steamed0;
            public bool Steamed1;
            public bool Steamed2;

            public float GetPrev(int i) => i == 0 ? Prev0 : (i == 1 ? Prev1 : Prev2);
            public void SetPrev(int i, float v) { if (i == 0) Prev0 = v; else if (i == 1) Prev1 = v; else Prev2 = v; }
            public bool GetSparked(int i) => i == 0 ? Sparked0 : (i == 1 ? Sparked1 : Sparked2);
            public void SetSparked(int i, bool v) { if (i == 0) Sparked0 = v; else if (i == 1) Sparked1 = v; else Sparked2 = v; }
            public bool GetSteamed(int i) => i == 0 ? Steamed0 : (i == 1 ? Steamed1 : Steamed2);
            public void SetSteamed(int i, bool v) { if (i == 0) Steamed0 = v; else if (i == 1) Steamed1 = v; else Steamed2 = v; }
        }

        private struct BurstParticle
        {
            public bool Active;
            public bool IsSteam;
            public Vector3 Position;
            public Vector3 Velocity;
            public float Age;
            public float Lifetime;
            public float StartScale;
            public Transform Visual;
        }

        private static readonly List<ActiveTransition> ActiveTransitions = new List<ActiveTransition>(16);
        private static readonly BurstParticle[] Particles = new BurstParticle[MaxPooledParticles];
        private static readonly Dictionary<int, bool> PrevUplinked = new Dictionary<int, bool>(32);
        private static readonly Dictionary<int, double> LastUplinkTime = new Dictionary<int, double>(32);
        private static readonly Dictionary<string, WeaponVariantMeshes> VariantMeshes =
            new Dictionary<string, WeaponVariantMeshes>(64, StringComparer.Ordinal);

        private static Transform _particleRoot;
        private static Mesh _particleQuadMesh;
        private static int _activeParticleCount;
        private static int _particleCursor;
        private static double _clockSeconds;

        /// <summary>Optional external observer for lock spark bursts: (logicId, worldPos, count).</summary>
        public static Action<int, Vector3, int> OnLockSparksEmitted;

        /// <summary>Optional external observer for collapse steam puffs: (logicId, worldPos).</summary>
        public static Action<int, Vector3> OnCollapseSteamEmitted;

        /// <summary>Optional external observer for cooldown-gated uplink feedback: (logicId, worldPos).</summary>
        public static Action<int, Vector3> OnUplinkFeedback;

        /// <summary>Optional world-position resolver override for headless tests.</summary>
        public static Func<int, Vector3> WorldPositionResolver;

        /// <summary>Whether particle bursts also materialize lightweight visual quads in scene.</summary>
        public static bool SpawnVisualQuads = true;

        /// <summary>Strict read-through to <see cref="MachineMorph.TransitionSeconds"/>.</summary>
        public static float TransitionSeconds => MachineMorph.TransitionSeconds;

        public static int ActiveTransitionCount => ActiveTransitions.Count;
        public static int ActiveParticleCount => _activeParticleCount;
        public static int VisualParticleObjectCount => _particleRoot != null ? _particleRoot.childCount : 0;
        public static int TotalLockSparksSpawned { get; private set; }
        public static int TotalSteamPuffsSpawned { get; private set; }
        public static int UplinkFeedbackCount { get; private set; }
        public static int SquatImpulseCount { get; private set; }
        public static int RegisteredVariantCount => VariantMeshes.Count;

        // ── Pure curve functions (directly asserted by M4PresentationValidate) ──

        /// <summary>
        /// Expand scale curve:
        /// p in [0, 0.2] stays in anticipation (0 to 0.04);
        /// p in [0.2, 1.0] performs easeOutBack-style overshoot peaking at 1.15 at p = 0.80, settling to 1.0.
        /// Endpoints: p = 0 -> 0, p = 1 -> 1.
        /// </summary>
        public static float EvaluateExpandScale(float p)
        {
            if (p <= 0f)
            {
                return 0f;
            }
            if (p >= 1f)
            {
                return 1f;
            }
            if (p <= AnticipationEnd)
            {
                float a = p / AnticipationEnd;
                return AnticipationScale * (a * a * (3f - 2f * a));
            }
            if (p <= ExpandPeakProgress)
            {
                float u = (p - AnticipationEnd) / (ExpandPeakProgress - AnticipationEnd);
                float easeOut = 1f - (1f - u) * (1f - u);
                return AnticipationScale + (ExpandPeakScale - AnticipationScale) * easeOut;
            }
            float v = (p - ExpandPeakProgress) / (1f - ExpandPeakProgress);
            float settle = v * v * (3f - 2f * v);
            return ExpandPeakScale + (1f - ExpandPeakScale) * settle;
        }

        /// <summary>
        /// Non-uniform squash-and-stretch factor paired with <see cref="EvaluateExpandScale"/>.
        /// Neutral (1, 1, 1) at p <= 0 and p >= 1.
        /// </summary>
        public static Vector3 EvaluateExpandSquashStretch(float p)
        {
            if (p <= 0f || p >= 1f)
            {
                return Vector3.one;
            }
            float xz;
            float y;
            if (p <= AnticipationEnd)
            {
                float u = Smooth01(p / AnticipationEnd);
                xz = Mathf.Lerp(1f, 1.08f, u);
                y = Mathf.Lerp(1f, 0.88f, u);
            }
            else if (p <= ExpandPeakProgress)
            {
                float u = Smooth01((p - AnticipationEnd) / (ExpandPeakProgress - AnticipationEnd));
                xz = Mathf.Lerp(1.08f, 0.94f, u);
                y = Mathf.Lerp(0.88f, 1.12f, u);
            }
            else
            {
                float u = Smooth01((p - ExpandPeakProgress) / (1f - ExpandPeakProgress));
                xz = Mathf.Lerp(0.94f, 1f, u);
                y = Mathf.Lerp(1.12f, 1f, u);
            }
            return new Vector3(xz, y, xz);
        }

        /// <summary>
        /// Collapse scale curve using easeInBack:
        /// p = 0 -> 1.0, rises briefly to ~1.050 around p = 0.36, then collapses cleanly to 0.0 at p = 1.0.
        /// </summary>
        public static float EvaluateCollapseScale(float p)
        {
            if (p <= 0f)
            {
                return 1f;
            }
            if (p >= 1f)
            {
                return 0f;
            }
            float c1 = CollapseOvershootC1;
            float c3 = c1 + 1f;
            float easeInBack = c3 * p * p * p - c1 * p * p;
            return Mathf.Max(0f, 1f - easeInBack);
        }

        /// <summary>
        /// Delegate wired into <see cref="MachineMorphView.PresentationCurve"/>.
        /// MachineMorphView passes rawProgress in [0, 1] (0->1 expanding, 1->0 collapsing).
        /// </summary>
        public static float EvaluateCurve(float rawProgress, bool expanding)
        {
            return expanding
                ? EvaluateExpandScale(rawProgress)
                : EvaluateCollapseScale(1f - rawProgress);
        }

        // ── Weapon variant mesh hot-swap slots (_morph / _nozzle / _coil) ──

        public static void RegisterWeaponVariantMeshes(string weaponId, Mesh morphMesh, Mesh nozzleMesh, Mesh coilMesh)
        {
            if (string.IsNullOrEmpty(weaponId))
            {
                return;
            }
            VariantMeshes[weaponId] = new WeaponVariantMeshes(morphMesh, nozzleMesh, coilMesh);
        }

        public static bool TryGetWeaponVariantMeshes(string weaponId, out WeaponVariantMeshes meshes)
        {
            if (string.IsNullOrEmpty(weaponId))
            {
                meshes = default;
                return false;
            }
            return VariantMeshes.TryGetValue(weaponId, out meshes);
        }

        /// <summary>
        /// Applies the matching variant mesh for <paramref name="activeMask"/> onto <paramref name="targetFilter"/>.
        /// Priority follows <see cref="MachineMorph.OverlayPriority"/>: Limiter (_morph), Electromagnetic (_coil), Fluid (_nozzle).
        /// </summary>
        public static bool TryApplyWeaponVariantState(string weaponId, MorphMask activeMask, MeshFilter targetFilter)
        {
            if (targetFilter == null || string.IsNullOrEmpty(weaponId) || !VariantMeshes.TryGetValue(weaponId, out WeaponVariantMeshes meshes))
            {
                return false;
            }
            Mesh chosen = null;
            if ((activeMask & MorphMask.Limiter) != 0 && meshes.Morph != null)
            {
                chosen = meshes.Morph;
            }
            else if ((activeMask & MorphMask.Electromagnetic) != 0 && meshes.Coil != null)
            {
                chosen = meshes.Coil;
            }
            else if ((activeMask & MorphMask.Fluid) != 0 && meshes.Nozzle != null)
            {
                chosen = meshes.Nozzle;
            }
            if (chosen == null)
            {
                return false;
            }
            if (targetFilter.sharedMesh != chosen)
            {
                targetFilter.sharedMesh = chosen;
            }
            return true;
        }

        public static void ClearWeaponVariantMeshes()
        {
            VariantMeshes.Clear();
        }

        // ── Transition hook & cooldown-gated feedback ──

        /// <summary>Synchronizes the module clock exclusively from <see cref="PresentationFrame"/>.</summary>
        public static void UpdateClock(double frameSeconds)
        {
            if (!double.IsNaN(frameSeconds) && !double.IsInfinity(frameSeconds))
            {
                _clockSeconds = frameSeconds;
            }
        }

        public static void HandleTransitionStarted(int logicId, bool expanding, bool uplinked)
        {
            NotifyTransition(logicId, expanding, uplinked, _clockSeconds);
        }

        /// <summary>Deterministic transition entry (accepts explicit timestamp for cooldown testing).</summary>
        public static void NotifyTransition(int logicId, bool expanding, bool uplinked, double nowSeconds)
        {
            if (expanding)
            {
                VehicleRigSystem.AddImpulse(logicId, SquatPitchDeg, SquatYOffset, SquatDurationSeconds);
                SquatImpulseCount++;
            }

            bool wasUplinked = PrevUplinked.TryGetValue(logicId, out bool prev) && prev;
            PrevUplinked[logicId] = uplinked;

            if (!wasUplinked && uplinked)
            {
                bool cooledDown = !LastUplinkTime.TryGetValue(logicId, out double lastTime)
                                  || (nowSeconds - lastTime) >= UplinkCooldownSeconds;
                if (cooledDown)
                {
                    LastUplinkTime[logicId] = nowSeconds;
                    UplinkFeedbackCount++;
                    Vector3 worldPos = ResolveWorldPosition(logicId);
                    CameraNudge.Begin(worldPos, UplinkNudgeSeconds, UplinkNudgeFraction);
                    ScreenShake.AddTrauma(UplinkShakeTrauma);
                    OnUplinkFeedback?.Invoke(logicId, worldPos);
                }
            }

            UpsertActiveTransition(logicId, expanding);
        }

        /// <summary>Emits lock sparks (clamped to [0, MaxSparksPerLock], lifetime <= 0.25s).</summary>
        public static int EmitLockSparks(int logicId, Vector3 worldPos, int count = SparksPerLock)
        {
            int clamped = Mathf.Clamp(count, 0, MaxSparksPerLock);
            for (int i = 0; i < clamped; i++)
            {
                float angle = (i / (float)Mathf.Max(1, clamped)) * Mathf.PI * 2f;
                float speed = 1.6f + (i % 3) * 0.55f;
                Vector3 vel = new Vector3(Mathf.Cos(angle) * speed, 1.2f + (i % 2) * 0.7f, Mathf.Sin(angle) * speed);
                float lifetime = Mathf.Min(SparkMaxLifetimeSeconds, 0.16f + (i % 4) * 0.025f);
                SpawnParticle(false, worldPos + Vector3.up * 0.55f, vel, lifetime, 0.11f);
            }
            TotalLockSparksSpawned += clamped;
            OnLockSparksEmitted?.Invoke(logicId, worldPos, clamped);
            return clamped;
        }

        /// <summary>Emits a short steam puff when collapse finishes.</summary>
        public static int EmitCollapseSteam(int logicId, Vector3 worldPos)
        {
            for (int i = 0; i < SteamPuffsPerCollapse; i++)
            {
                float angle = (i / (float)SteamPuffsPerCollapse) * Mathf.PI * 2f;
                Vector3 vel = new Vector3(Mathf.Cos(angle) * 0.45f, 0.9f + (i % 2) * 0.3f, Mathf.Sin(angle) * 0.45f);
                SpawnParticle(true, worldPos + Vector3.up * 0.35f, vel, SteamLifetimeSeconds, 0.24f);
            }
            TotalSteamPuffsSpawned++;
            OnCollapseSteamEmitted?.Invoke(logicId, worldPos);
            return SteamPuffsPerCollapse;
        }

        /// <summary>Advances active morph squash-stretch tracking and pooled particles (zero GC).</summary>
        public static void Tick(float dt)
        {
            if (dt <= 0f)
            {
                return;
            }
            _clockSeconds += dt;

            for (int k = ActiveTransitions.Count - 1; k >= 0; k--)
            {
                ActiveTransition tr = ActiveTransitions[k];
                if (!MachineMorphView.IsRegistered(tr.LogicId))
                {
                    ActiveTransitions.RemoveAt(k);
                    continue;
                }

                MorphMask target = MachineMorphView.TargetOf(tr.LogicId);
                bool anyRunning = false;
                for (int i = 0; i < 3; i++)
                {
                    MorphMask cat = MachineMorph.Categories[i];
                    float goal = (target & cat) != 0 ? 1f : 0f;
                    float p = MachineMorphView.ProgressOf(tr.LogicId, cat);
                    float prev = tr.GetPrev(i);

                    if (goal > 0.5f)
                    {
                        if (!tr.GetSparked(i) && prev < LockSparkProgress && p >= LockSparkProgress)
                        {
                            tr.SetSparked(i, true);
                            EmitLockSparks(tr.LogicId, ResolveWorldPosition(tr.LogicId), SparksPerLock);
                        }
                        if (p > 0f && p < 1f)
                        {
                            ApplySquashStretch(tr.LogicId, cat, p);
                            anyRunning = true;
                        }
                        else if (p >= 1f)
                        {
                            Transform g = MachineMorphView.GroupOf(tr.LogicId, cat);
                            if (g != null && g.localScale != Vector3.one)
                            {
                                g.localScale = Vector3.one;
                            }
                        }
                    }
                    else
                    {
                        if (!tr.GetSteamed(i) && prev > 0f && p <= 0f)
                        {
                            tr.SetSteamed(i, true);
                            EmitCollapseSteam(tr.LogicId, ResolveWorldPosition(tr.LogicId));
                        }
                        if (p > 0f)
                        {
                            anyRunning = true;
                        }
                    }

                    tr.SetPrev(i, p);
                }

                if (anyRunning)
                {
                    ActiveTransitions[k] = tr;
                }
                else
                {
                    ActiveTransitions.RemoveAt(k);
                }
            }

            TickParticles(dt);
        }

        /// <summary>Clears all transient transitions, cooldowns, and pooled particles with zero leftover objects.</summary>
        public static void Clear(bool resetVariantMeshes = false)
        {
            ActiveTransitions.Clear();
            PrevUplinked.Clear();
            LastUplinkTime.Clear();
            ClearParticles();
            if (resetVariantMeshes)
            {
                VariantMeshes.Clear();
            }
            _clockSeconds = 0.0;
        }

        public static void ResetStatsForTests()
        {
            TotalLockSparksSpawned = 0;
            TotalSteamPuffsSpawned = 0;
            UplinkFeedbackCount = 0;
            SquatImpulseCount = 0;
        }

        private static void UpsertActiveTransition(int logicId, bool expanding)
        {
            float p0 = MachineMorphView.ProgressOf(logicId, MorphMask.Limiter);
            float p1 = MachineMorphView.ProgressOf(logicId, MorphMask.Fluid);
            float p2 = MachineMorphView.ProgressOf(logicId, MorphMask.Electromagnetic);

            for (int i = 0; i < ActiveTransitions.Count; i++)
            {
                if (ActiveTransitions[i].LogicId == logicId)
                {
                    ActiveTransition existing = ActiveTransitions[i];
                    existing.Expanding = expanding;
                    existing.Prev0 = p0;
                    existing.Prev1 = p1;
                    existing.Prev2 = p2;
                    if (expanding)
                    {
                        existing.Sparked0 = p0 >= LockSparkProgress;
                        existing.Sparked1 = p1 >= LockSparkProgress;
                        existing.Sparked2 = p2 >= LockSparkProgress;
                    }
                    else
                    {
                        existing.Steamed0 = p0 <= 0f;
                        existing.Steamed1 = p1 <= 0f;
                        existing.Steamed2 = p2 <= 0f;
                    }
                    ActiveTransitions[i] = existing;
                    return;
                }
            }

            ActiveTransitions.Add(new ActiveTransition
            {
                LogicId = logicId,
                Expanding = expanding,
                Prev0 = p0,
                Prev1 = p1,
                Prev2 = p2,
                Sparked0 = p0 >= LockSparkProgress,
                Sparked1 = p1 >= LockSparkProgress,
                Sparked2 = p2 >= LockSparkProgress,
                Steamed0 = p0 <= 0f,
                Steamed1 = p1 <= 0f,
                Steamed2 = p2 <= 0f,
            });
        }

        private static void ApplySquashStretch(int logicId, MorphMask cat, float p)
        {
            Transform g = MachineMorphView.GroupOf(logicId, cat);
            if (g == null || !g.gameObject.activeSelf)
            {
                return;
            }
            float baseScale = Mathf.Max(MinVisualScale, EvaluateExpandScale(p));
            Vector3 squash = EvaluateExpandSquashStretch(p);
            g.localScale = new Vector3(squash.x * baseScale, squash.y * baseScale, squash.z * baseScale);
        }

        private static Vector3 ResolveWorldPosition(int logicId)
        {
            if (WorldPositionResolver != null)
            {
                return WorldPositionResolver(logicId);
            }
            for (int i = 0; i < 3; i++)
            {
                Transform g = MachineMorphView.GroupOf(logicId, MachineMorph.Categories[i]);
                if (g != null && g.parent != null && g.parent.parent != null)
                {
                    return ViewOrigin.ToWorld(g.parent.parent.position);
                }
            }
            return Vector3.zero;
        }

        private static void SpawnParticle(bool isSteam, Vector3 pos, Vector3 vel, float lifetime, float startScale)
        {
            int idx = _particleCursor;
            _particleCursor = (_particleCursor + 1) % MaxPooledParticles;

            ref BurstParticle pt = ref Particles[idx];
            if (!pt.Active)
            {
                _activeParticleCount++;
            }
            pt.Active = true;
            pt.IsSteam = isSteam;
            pt.Position = pos;
            pt.Velocity = vel;
            pt.Age = 0f;
            pt.Lifetime = Mathf.Max(0.01f, lifetime);
            pt.StartScale = startScale;

            if (SpawnVisualQuads)
            {
                if (pt.Visual == null)
                {
                    pt.Visual = CreateParticleVisual(isSteam);
                }
                else
                {
                    pt.Visual.gameObject.SetActive(true);
                }
                if (pt.Visual != null)
                {
                    pt.Visual.position = ViewOrigin.ToView(pos);
                    pt.Visual.localScale = Vector3.one * startScale;
                }
            }
        }

        private static void TickParticles(float dt)
        {
            if (_activeParticleCount == 0)
            {
                return;
            }
            for (int i = 0; i < MaxPooledParticles; i++)
            {
                ref BurstParticle pt = ref Particles[i];
                if (!pt.Active)
                {
                    continue;
                }
                pt.Age += dt;
                if (pt.Age >= pt.Lifetime)
                {
                    pt.Active = false;
                    _activeParticleCount--;
                    if (pt.Visual != null)
                    {
                        pt.Visual.gameObject.SetActive(false);
                    }
                    continue;
                }
                pt.Position += pt.Velocity * dt;
                if (!pt.IsSteam)
                {
                    pt.Velocity.y -= 5.2f * dt;
                }
                else
                {
                    pt.Velocity *= Mathf.Max(0f, 1f - 2.4f * dt);
                }
                if (pt.Visual != null)
                {
                    float t = pt.Age / pt.Lifetime;
                    float scale = pt.IsSteam ? pt.StartScale * (1f + 0.8f * t) : pt.StartScale * (1f - t);
                    pt.Visual.position = ViewOrigin.ToView(pt.Position);
                    pt.Visual.localScale = Vector3.one * Mathf.Max(0.005f, scale);
                }
            }
        }

        private static void ClearParticles()
        {
            for (int i = 0; i < MaxPooledParticles; i++)
            {
                Particles[i].Active = false;
                Particles[i].Visual = null;
            }
            _activeParticleCount = 0;
            _particleCursor = 0;
            if (_particleRoot != null)
            {
                DestroyObjectSafe(_particleRoot.gameObject);
                _particleRoot = null;
            }
            if (_particleQuadMesh != null)
            {
                DestroyObjectSafe(_particleQuadMesh);
                _particleQuadMesh = null;
            }
        }

        private static Transform CreateParticleVisual(bool isSteam)
        {
            if (_particleRoot == null)
            {
                var rootGo = new GameObject(ParticleRootName);
                rootGo.hideFlags = HideFlags.DontSave;
                _particleRoot = rootGo.transform;
            }
            if (_particleQuadMesh == null)
            {
                _particleQuadMesh = BuildDiamondMesh();
            }

            var go = new GameObject(isSteam ? "MorphSteam" : "MorphSpark");
            go.hideFlags = HideFlags.DontSave;
            go.transform.SetParent(_particleRoot, false);
            var mf = go.AddComponent<MeshFilter>();
            mf.sharedMesh = _particleQuadMesh;
            var mr = go.AddComponent<MeshRenderer>();
            Color c = isSteam ? new Color(0.82f, 0.86f, 0.90f, 0.55f) : new Color(1.0f, 0.78f, 0.25f, 0.95f);
            mr.sharedMaterial = PresentationMaterials.Get(isSteam ? PresentationMaterialUse.Transparent : PresentationMaterialUse.Glow, c);
            mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            mr.receiveShadows = false;
            return go.transform;
        }

        private static Mesh BuildDiamondMesh()
        {
            var mesh = new Mesh { name = "MorphParticleQuad", hideFlags = HideFlags.DontSave };
            mesh.vertices = new[]
            {
                new Vector3(-0.5f, -0.5f, 0f),
                new Vector3(0.5f, -0.5f, 0f),
                new Vector3(0.5f, 0.5f, 0f),
                new Vector3(-0.5f, 0.5f, 0f),
            };
            mesh.uv = new[]
            {
                new Vector2(0f, 0f),
                new Vector2(1f, 0f),
                new Vector2(1f, 1f),
                new Vector2(0f, 1f),
            };
            mesh.triangles = new[] { 0, 2, 1, 0, 3, 2 };
            mesh.RecalculateNormals();
            mesh.RecalculateBounds();
            return mesh;
        }

        private static void DestroyObjectSafe(UnityEngine.Object obj)
        {
            if (obj == null)
            {
                return;
            }
            if (Application.isPlaying)
            {
                UnityEngine.Object.Destroy(obj);
            }
            else
            {
                UnityEngine.Object.DestroyImmediate(obj);
            }
        }

        private static float Smooth01(float x)
        {
            float t = Mathf.Clamp01(x);
            return t * t * (3f - 2f * t);
        }
    }

    /// <summary>
    /// PresentationHost module for M4 morph showcase (feature switch: <see cref="PresentationFeatureRegistry.MorphId"/>).
    /// </summary>
    [PresentationTime(TimeDomain.Game)]
    public sealed class MorphShowcaseModule : IPresentationModule
    {
        private bool _enabled;

        public string Id => PresentationFeatureRegistry.MorphId;

        public void OnEnable()
        {
            _enabled = true;
            AttachHooks();
        }

        public void OnDisable()
        {
            _enabled = false;
            DetachHooks();
            MorphShowcase.Clear();
        }

        public void Rebuild(RebuildReason reason)
        {
            MorphShowcase.Clear();
            if (_enabled)
            {
                AttachHooks();
            }
            else
            {
                DetachHooks();
            }
        }

        public void Tick(in PresentationFrame frame)
        {
            if (!_enabled || !frame.InWorld)
            {
                return;
            }
            MorphShowcase.UpdateClock(frame.SmoothGameSeconds);
            if (frame.Paused || frame.GameDt <= 0f)
            {
                return;
            }
            AttachHooks();
            MorphShowcase.Tick(frame.RealDt > 0f ? frame.RealDt : frame.GameDt);
        }

        private static void AttachHooks()
        {
            MachineMorphView.PresentationCurve = MorphShowcase.EvaluateCurve;
            MachineMorphView.PresentationTransitionStarted = MorphShowcase.HandleTransitionStarted;
        }

        private static void DetachHooks()
        {
            if (MachineMorphView.PresentationCurve == (Func<float, bool, float>)MorphShowcase.EvaluateCurve)
            {
                MachineMorphView.PresentationCurve = null;
            }
            if (MachineMorphView.PresentationTransitionStarted == (Action<int, bool, bool>)MorphShowcase.HandleTransitionStarted)
            {
                MachineMorphView.PresentationTransitionStarted = null;
            }
        }
    }
}
