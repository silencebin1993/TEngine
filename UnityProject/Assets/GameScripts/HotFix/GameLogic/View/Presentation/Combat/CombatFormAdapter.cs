// PL-CMB-01 / PL-VFX-02 → production/design/presentation-track/handoff/PL-CMB-01.md
using System;
using System.Collections.Generic;
using BinGames.Presentation;
using BinGames.Sim;
using BinGames.Sim.Combat;
using GameLogic.Campaign.Combat;
using GameLogic.Campaign.Feedback;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Rendering;

namespace GameLogic.View.Presentation.Combat
{
    /// <summary>
    /// PL-CMB-01 / PL-VFX-02 真实运行宿主模块：
    /// 1) 经 PresentationCombatBridge 只读访问当前观察地点非全息 CombatKernel；
    /// 2) 同步全部存活单位到 CombatFormRenderer，按 FormId 分批 Graphics.RenderMeshInstanced 绘制立体低模；
    /// 3) 同步全部飞行弹体，绘制拉长弹体并喂入 CombatVfxTracker 生成炮口焰/命中/爆炸/震屏。
    /// 开关关闭时立即复位 CombatRenderer.PresentationHide* = false 并释放缓冲。
    /// </summary>
    [PresentationTime(TimeDomain.Game)]
    public sealed class CombatFormModule : IPresentationModule
    {
        private const int MaxBatchSize = 1023;
        private const int MaxProjectilesDrawn = 1024;
        private static readonly Color AllyColor = new Color(0.25f, 0.85f, 0.95f, 1f);
        private static readonly Color EnemyColor = new Color(0.98f, 0.45f, 0.18f, 1f);
        private static readonly Color ProjColor = new Color(1.0f, 0.88f, 0.52f, 1f);

        private CombatFormRenderer _renderer;
        private int _lastRevision = int.MinValue;
        private readonly Dictionary<int, float> _prevHealth = new Dictionary<int, float>(256);
        private readonly Dictionary<int, FormInstance> _prevAlive = new Dictionary<int, FormInstance>(256);
        private readonly HashSet<int> _seenAlive = new HashSet<int>(256);
        private readonly Matrix4x4[] _batchMatrices = new Matrix4x4[MaxBatchSize];
        private readonly Matrix4x4[] _projMatrices = new Matrix4x4[MaxProjectilesDrawn];
        private Mesh _projMesh;

        public string Id => PresentationFeatureRegistry.CmbFormsId;

        public CombatFormRenderer Renderer => _renderer;

        public void OnEnable()
        {
            _renderer ??= new CombatFormRenderer();
            FormLibrary.EnsureInitialized();
            EnsureProjMesh();
            _lastRevision = int.MinValue;
            CombatRenderer.PresentationHideUnits = true;
            CombatRenderer.PresentationHideProjectiles = true;
        }

        public void OnDisable()
        {
            CombatRenderer.PresentationHideUnits = false;
            CombatRenderer.PresentationHideProjectiles = false;
            CombatVfxTracker.Reset();
            _prevHealth.Clear();
            _prevAlive.Clear();
            _seenAlive.Clear();
            _lastRevision = int.MinValue;
            if (_projMesh != null)
            {
                UnityEngine.Object.DestroyImmediate(_projMesh);
                _projMesh = null;
            }
            if (_renderer != null)
            {
                _renderer.Dispose();
                _renderer = null;
            }
        }

        public void Tick(in PresentationFrame frame)
        {
            if (_renderer == null)
            {
                return;
            }
            if (!PresentationCombatBridge.TryGetObservedCombat(out CombatKernel kernel, out CombatRenderer combatRenderer) || combatRenderer.Hologram)
            {
                return;
            }

            if (kernel.Revision != _lastRevision)
            {
                _lastRevision = kernel.Revision;
                SyncUnitsFromKernel(kernel, frame.GameDt);
                SyncProjectilesToVfx(kernel, frame.GameDt);
            }

            if (!frame.Paused)
            {
                _renderer.StepAndBuildMatrices(frame.GameDt, frame.StepAlpha);
            }

            if (frame.Camera != null && SystemInfo.graphicsDeviceType != GraphicsDeviceType.Null)
            {
                DrawUnits(frame.Camera);
                DrawProjectiles(kernel, frame.Camera, frame.StepAlpha);
            }
        }

        public void Rebuild(RebuildReason reason)
        {
            _renderer?.Clear();
            CombatVfxTracker.Reset();
            _prevHealth.Clear();
            _prevAlive.Clear();
            _seenAlive.Clear();
            _lastRevision = int.MinValue;
        }

        private void SyncUnitsFromKernel(CombatKernel kernel, float dt)
        {
            _renderer.BeginFrame();
            _seenAlive.Clear();
            int slots = kernel.SlotCount;
            for (int i = 0; i < slots; i++)
            {
                CombatUnitView v = kernel.ViewAt(i);
                if (!v.Alive)
                {
                    continue;
                }
                _seenAlive.Add(v.Id);
                float prevHp = _prevHealth.TryGetValue(v.Id, out float hp) ? hp : v.Health;
                _prevHealth[v.Id] = v.Health;
                float flash = v.Health < prevHp ? CombatFormRenderer.FlashDurationSeconds : 0f;
                float yaw = math.lengthsq(v.Facing) > 1e-4f
                    ? math.atan2(v.Facing.x, v.Facing.y)
                    : math.atan2((float)(v.Position.x - v.PrevPosition.x), (float)(v.Position.y - v.PrevPosition.y));

                var inst = new FormInstance
                {
                    UnitId = v.Id,
                    FormId = MapUnitToFormId(in v),
                    Faction = (int)v.Faction,
                    Position = new float3((float)v.Position.x, 0.25f, (float)v.Position.y),
                    PrevPosition = new float3((float)v.PrevPosition.x, 0.25f, (float)v.PrevPosition.y),
                    YawRad = _prevAlive.TryGetValue(v.Id, out FormInstance old) ? old.YawRad : yaw,
                    TargetYawRad = yaw,
                    Scale = 1f,
                    HealthRatio = v.MaxHealth > 0f ? Mathf.Clamp01(v.Health / v.MaxHealth) : 1f,
                    FlashTimer = flash,
                    SpawnRiseTimer = _prevAlive.ContainsKey(v.Id) ? 0f : CombatFormRenderer.RiseDurationSeconds,
                };
                _renderer.SetInstance(in inst);
                _prevAlive[v.Id] = inst;
            }

            if (_prevAlive.Count != _seenAlive.Count)
            {
                var toRemove = new List<int>();
                foreach (KeyValuePair<int, FormInstance> kv in _prevAlive)
                {
                    if (!_seenAlive.Contains(kv.Key))
                    {
                        _renderer.PushDeathEvent(new CombatFormDeathEvent
                        {
                            UnitId = kv.Key,
                            FormId = kv.Value.FormId,
                            Faction = kv.Value.Faction,
                            Position = kv.Value.Position,
                            YawRad = kv.Value.YawRad,
                        });
                        toRemove.Add(kv.Key);
                    }
                }
                for (int i = 0; i < toRemove.Count; i++)
                {
                    _prevAlive.Remove(toRemove[i]);
                    _prevHealth.Remove(toRemove[i]);
                }
            }
        }

        private void SyncProjectilesToVfx(CombatKernel kernel, float dt)
        {
            CombatVfxTracker.BeginStep(dt);
            int pc = kernel.ProjectileCount;
            for (int i = 0; i < pc; i++)
            {
                if (!kernel.TryGetProjectile(i, out CombatProjectile p))
                {
                    continue;
                }
                CombatVfxTracker.ObserveProjectile(
                    p.Id,
                    new float3((float)p.Prev.x, 0.6f, (float)p.Prev.y),
                    new float3((float)p.Pos.x, 0.6f, (float)p.Pos.y),
                    p.Damage,
                    p.Radius,
                    p.Life);
            }
            CombatVfxTracker.EndStep();

            int evCount = CombatVfxTracker.LastEventCount;
            bool flashReduced = PresentationAccess.FlashReduction;
            for (int i = 0; i < evCount; i++)
            {
                if (!CombatVfxTracker.TryGetEvent(i, out CombatVfxEvent ev)) continue;
                var pos = new Vector3(ev.Position.x, ev.Position.y, ev.Position.z);
                if (ev.Kind == 1)
                {
                    VfxPool.Spawn(3, VfxPriority.P2_Combat, pos, 0.55f + (int)ev.Tier * 0.2f, 0.16f, flashReduced);
                }
                else if (ev.Kind == 2)
                {
                    int recipe = ev.Tier >= CombatVfxTier.T2_Heavy ? 0 : 2;
                    VfxPool.Spawn(recipe, VfxPriority.P2_Combat, pos, 0.8f + (int)ev.Tier * 0.3f, 0.35f, flashReduced);
                    if (CombatVfxTracker.TryConsumeTrauma(pos, ev.Tier, 1f, out float trauma))
                    {
                        ScreenShake.AddTrauma(trauma);
                    }
                }
            }
        }

        private void DrawUnits(Camera cam)
        {
            int total = _renderer.InstanceCount;
            if (total <= 0) return;

            int formCount = FormLibrary.Count;
            Material allyMat = PresentationMaterials.Get(PresentationMaterialUse.Lit, AllyColor);
            Material enemyMat = PresentationMaterials.Get(PresentationMaterialUse.Lit, EnemyColor);

            for (int f = 0; f < formCount; f++)
            {
                int nAlly = 0;
                int nEnemy = 0;
                for (int i = 0; i < total; i++)
                {
                    if (!_renderer.TryGetInstance(i, out FormInstance inst) || inst.FormId != f) continue;
                    Matrix4x4 mat = _renderer.GetMatrix(i);
                    if (inst.Faction == 0)
                    {
                        if (nAlly < MaxBatchSize) _batchMatrices[nAlly++] = mat;
                    }
                    else
                    {
                        if (nEnemy < MaxBatchSize) _batchMatrices[nEnemy++] = mat;
                    }
                }
                Mesh mesh = FormLibrary.GetMesh(f);
                if (nAlly > 0)
                {
                    Graphics.RenderMeshInstanced(new RenderParams(allyMat) { camera = cam, shadowCastingMode = ShadowCastingMode.Off, receiveShadows = false }, mesh, 0, _batchMatrices, nAlly);
                }
                if (nEnemy > 0)
                {
                    Graphics.RenderMeshInstanced(new RenderParams(enemyMat) { camera = cam, shadowCastingMode = ShadowCastingMode.Off, receiveShadows = false }, mesh, 0, _batchMatrices, nEnemy);
                }
            }
        }

        private void DrawProjectiles(CombatKernel kernel, Camera cam, float alpha)
        {
            int pc = math.min(kernel.ProjectileCount, MaxProjectilesDrawn);
            if (pc <= 0 || _projMesh == null) return;
            float a = Mathf.Clamp01(alpha);
            int drawn = 0;
            for (int i = 0; i < pc; i++)
            {
                if (!kernel.TryGetProjectile(i, out CombatProjectile p)) continue;
                float2 pos = math.lerp(new float2((float)p.Prev.x, (float)p.Prev.y), new float2((float)p.Pos.x, (float)p.Pos.y), a);
                float yaw = math.lengthsq(p.Vel) > 1e-4f ? math.atan2(p.Vel.x, p.Vel.y) : 0f;
                float len = Mathf.Clamp(0.28f + math.length(p.Vel) * 0.025f, 0.28f, 1.1f);
                _projMatrices[drawn++] = Matrix4x4.TRS(new Vector3(pos.x, 0.65f, pos.y), Quaternion.Euler(0f, yaw * Mathf.Rad2Deg, 0f), new Vector3(0.14f, 0.14f, len));
            }
            if (drawn > 0)
            {
                Material pMat = PresentationMaterials.Get(PresentationMaterialUse.Glow, ProjColor);
                Graphics.RenderMeshInstanced(new RenderParams(pMat) { camera = cam, shadowCastingMode = ShadowCastingMode.Off, receiveShadows = false }, _projMesh, 0, _projMatrices, drawn);
            }
        }

        private void EnsureProjMesh()
        {
            if (_projMesh != null) return;
            _projMesh = new Mesh { name = "PL_ProjectileSlug", hideFlags = HideFlags.DontSave };
            _projMesh.vertices = new[]
            {
                new Vector3(0f, 0f, 0.5f), new Vector3(0.5f, 0f, 0f), new Vector3(-0.5f, 0f, 0f),
                new Vector3(0f, 0.5f, 0f), new Vector3(0f, -0.5f, 0f), new Vector3(0f, 0f, -0.5f),
            };
            _projMesh.triangles = new[]
            {
                0, 3, 1, 0, 2, 3, 0, 1, 4, 0, 4, 2,
                5, 1, 3, 5, 3, 2, 5, 4, 1, 5, 2, 4,
            };
            _projMesh.RecalculateNormals();
            _projMesh.RecalculateBounds();
        }

        private static int MapUnitToFormId(in CombatUnitView v)
        {
            if (v.Behavior == CombatBehavior.MineLayer) return FormLibrary.GetFormId("enm_foundry_minelayer");
            if (v.Behavior == CombatBehavior.Charger) return FormLibrary.GetFormId("enm_foundry_charger");
            if (v.Behavior == CombatBehavior.Salvo) return FormLibrary.GetFormId("enm_foundry_step_cannon");
            if (v.Behavior == CombatBehavior.Stalker) return FormLibrary.GetFormId("enm_silent_stalker");
            return v.Kind == CombatUnitKind.Structure
                ? FormLibrary.GetFormId("structure")
                : FormLibrary.GetFormId("raider_generic");
        }
    }
}
