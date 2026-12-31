// PL-CMB-01 / PL-VFX-02 → production/design/presentation-track/handoff/PL-CMB-01.md
using System;
using System.Collections.Generic;
using BinGames.Presentation;
using BinGames.Sim;
using BinGames.Sim.Combat;
using GameLogic.Campaign.Combat;
using GameLogic.Campaign.Feedback;
using GameLogic.View.Presentation.Art;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Rendering;

namespace GameLogic.View.Presentation.Combat
{
    /// <summary>
    /// PL-CMB-01 / PL-VFX-02 真实运行宿主模块：
    /// 1) 经 PresentationCombatBridge 只读访问当前观察地点非全息战斗视图；
    /// 2) 同步全部存活单位到 CombatFormRenderer，按 FormId 分批 Graphics.RenderMeshInstanced 绘制立体低模；
    /// 3) 同步全部飞行弹体，绘制拉长弹体并喂入 CombatVfxTracker 生成炮口焰/命中/爆炸/震屏。
    /// 开关关闭时立即复位 CombatRenderer.PresentationHide* = false 并释放缓冲。
    /// </summary>
    [PresentationTime(TimeDomain.Game)]
    public sealed class CombatFormModule : IPresentationModule
    {
        private const int MaxBatchSize = 1023;
        private const int MaxProjectilesDrawn = 1536;
        private const string TracerMeshAssetPath = "Assets/GameRes/Raw/Effects/Meshes/vfx_mesh_tracer_bolt.fbx";
        private static readonly Color AllyColor = new Color(0.25f, 0.85f, 0.95f, 1f);
        private static readonly Color EnemyColor = new Color(0.98f, 0.45f, 0.18f, 1f);
        private static readonly Color ProjColor = new Color(1.0f, 0.88f, 0.52f, 1f);
        private static readonly int FlashAlphaScalePropId = Shader.PropertyToID("_FlashAlphaScale");
        private static readonly int BaseColorPropId = Shader.PropertyToID("_BaseColor");
        private static readonly int CoreIntensityPropId = Shader.PropertyToID("_CoreIntensity");

        private CombatFormRenderer _renderer;
        private int _lastRevision = int.MinValue;
        private int _lastProjRevision = int.MinValue;
        private bool _lastUnitsGenV6Active;
        private bool _lastProjGenV6Active;
        private int _cachedProjCount = -1;
        private readonly Dictionary<int, float> _prevHealth = new Dictionary<int, float>(256);
        private readonly Dictionary<int, FormInstance> _prevAlive = new Dictionary<int, FormInstance>(256);
        private readonly Dictionary<int, int> _projOwnerMap = new Dictionary<int, int>(256);
        private readonly HashSet<int> _seenAlive = new HashSet<int>(256);
        private readonly List<int> _toRemove = new List<int>(64);
        private readonly Matrix4x4[] _batchMatrices = new Matrix4x4[MaxBatchSize];
        private readonly Matrix4x4[] _projMatrices = new Matrix4x4[MaxProjectilesDrawn];
        private readonly Plane[] _frustumPlanes = new Plane[6];
        private List<Matrix4x4>[] _allyBuckets;
        private List<Matrix4x4>[] _enemyBuckets;
        private Material _allyMat;
        private Material _enemyMat;
        private Material _projMat;
        private bool _projMatOwned;
        private float _lastProjFlashScale = -1f;
        private Mesh _projMesh;
        private bool _projMeshOwned;

        public string Id => PresentationFeatureRegistry.CmbFormsId;

        public CombatFormRenderer Renderer => _renderer;

        public void OnEnable()
        {
            _renderer ??= new CombatFormRenderer();
            FormLibrary.EnsureInitialized();
            EnsureProjMesh();
            EnsureMaterials();
            _lastRevision = int.MinValue;
            _lastProjRevision = int.MinValue;
            _cachedProjCount = -1;
            CombatRenderer.PresentationHideUnits = true;
            CombatRenderer.PresentationHideProjectiles = true;
        }

        public void OnDisable()
        {
            CombatRenderer.PresentationHideUnits = false;
            CombatRenderer.PresentationHideProjectiles = false;
            RaidEnemyArtPresenter.Clear();
            DroneArtPresenter.Clear();
            CombatVfxTracker.Reset();
            _prevHealth.Clear();
            _prevAlive.Clear();
            _projOwnerMap.Clear();
            _seenAlive.Clear();
            _toRemove.Clear();
            _lastRevision = int.MinValue;
            _lastProjRevision = int.MinValue;
            _cachedProjCount = -1;
            _allyMat = null;
            _enemyMat = null;
            ReleaseProjMaterial();
            if (_projMesh != null && _projMeshOwned)
            {
                UnityEngine.Object.DestroyImmediate(_projMesh);
            }
            _projMesh = null;
            _projMeshOwned = false;
            if (_renderer != null)
            {
                _renderer.Dispose();
                _renderer = null;
            }
        }

        public void Tick(in PresentationFrame frame)
        {
            if (_renderer == null || !frame.InWorld)
            {
                RaidEnemyArtPresenter.Clear();
                DroneArtPresenter.Clear();
                return;
            }
            if (!PresentationCombatBridge.TryGetObservedCombatView(out ObservedCombatView combat))
            {
                RaidEnemyArtPresenter.Clear();
                DroneArtPresenter.Clear();
                return;
            }

            bool isPlanet = PlanetGroundSampler.IsActiveForSite(combat.SiteId);
            bool genV6Changed = isPlanet != _lastUnitsGenV6Active;
            bool revisionChanged = combat.Revision != _lastRevision;
            RaidEnemyArtPresenter.Sync(in combat, frame.StepAlpha, frame.Paused, revisionChanged);
            DroneArtPresenter.Sync(in combat, frame.StepAlpha, frame.Paused, revisionChanged);

            if (revisionChanged || genV6Changed)
            {
                _lastRevision = combat.Revision;
                _lastUnitsGenV6Active = isPlanet;
                SyncUnitsFromKernel(in combat, frame.GameDt, isPlanet);
                if (revisionChanged)
                {
                    SyncProjectilesToVfx(in combat, frame.GameDt, isPlanet);
                }
            }

            if (!frame.Paused)
            {
                _renderer.StepAndBuildMatrices(frame.GameDt, frame.StepAlpha);
            }

            if (frame.Camera != null && SystemInfo.graphicsDeviceType != GraphicsDeviceType.Null)
            {
                GeometryUtility.CalculateFrustumPlanes(frame.Camera, _frustumPlanes);
                DrawUnits(in combat, frame.Camera);
                DrawProjectiles(in combat, frame.Camera, frame.StepAlpha, frame.Paused, isPlanet);
            }
        }

        public void Rebuild(RebuildReason reason)
        {
            _renderer?.Clear();
            RaidEnemyArtPresenter.Clear();
            DroneArtPresenter.Clear();
            CombatVfxTracker.Reset();
            _prevHealth.Clear();
            _prevAlive.Clear();
            _projOwnerMap.Clear();
            _seenAlive.Clear();
            _toRemove.Clear();
            _lastRevision = int.MinValue;
            _lastProjRevision = int.MinValue;
            _lastUnitsGenV6Active = false;
            _lastProjGenV6Active = false;
            _cachedProjCount = -1;
            _allyMat = null;
            _enemyMat = null;
            ReleaseProjMaterial();
        }

        private void SyncUnitsFromKernel(in ObservedCombatView combat, float dt, bool isPlanet)
        {
            _renderer.BeginFrame();
            _seenAlive.Clear();
            int slots = combat.SlotCount;
            for (int i = 0; i < slots; i++)
            {
                CombatUnitView v = combat.ViewAt(i);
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
                float gy = isPlanet ? PlanetGroundSampler.SampleY((float)v.Position.x, (float)v.Position.y, true) : 0f;
                float prevGy = isPlanet ? PlanetGroundSampler.SampleY((float)v.PrevPosition.x, (float)v.PrevPosition.y, true) : 0f;

                var inst = new FormInstance
                {
                    UnitId = v.Id,
                    FormId = MapUnitToFormId(in v),
                    Faction = (int)v.Faction,
                    Position = new float3((float)v.Position.x, gy + 0.25f, (float)v.Position.y),
                    PrevPosition = new float3((float)v.PrevPosition.x, prevGy + 0.25f, (float)v.PrevPosition.y),
                    YawRad = _prevAlive.TryGetValue(v.Id, out FormInstance old) ? old.YawRad : yaw,
                    TargetYawRad = yaw,
                    Scale = 1f,
                    HealthRatio = v.MaxHealth > 0f ? Mathf.Clamp01(v.Health / v.MaxHealth) : 1f,
                    FlashTimer = flash,
                    SpawnRiseTimer = _prevAlive.ContainsKey(v.Id) ? 0f : CombatFormRenderer.RiseDurationSeconds,
                };
                _prevAlive[v.Id] = inst;

                // 已装配正式 3D 模型的战斗单位跳过提交低模渲染桶，仅保留生命追踪/死亡事件/弹体 VFX
                if (IsDressedUnit(in combat, v.Id))
                {
                    continue;
                }
                _renderer.SetInstance(in inst);
            }

            if (_prevAlive.Count != _seenAlive.Count)
            {
                _toRemove.Clear();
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
                        _toRemove.Add(kv.Key);
                    }
                }
                for (int i = 0; i < _toRemove.Count; i++)
                {
                    int key = _toRemove[i];
                    _prevAlive.Remove(key);
                    _prevHealth.Remove(key);
                }
            }
        }

        private void SyncProjectilesToVfx(in ObservedCombatView combat, float dt, bool isPlanet)
        {
            CombatVfxTracker.BeginStep(dt);
            _projOwnerMap.Clear();
            int pc = combat.ProjectileCount;
            for (int i = 0; i < pc; i++)
            {
                if (!combat.TryGetProjectile(i, out CombatProjectile p))
                {
                    continue;
                }
                if (p.Owner > 0)
                {
                    _projOwnerMap[p.Id] = p.Owner;
                }
                float gy = isPlanet ? PlanetGroundSampler.SampleY((float)p.Pos.x, (float)p.Pos.y, true) : 0f;
                float prevGy = isPlanet ? PlanetGroundSampler.SampleY((float)p.Prev.x, (float)p.Prev.y, true) : 0f;
                CombatVfxTracker.ObserveProjectile(
                    p.Id,
                    new float3((float)p.Prev.x, prevGy + 0.6f, (float)p.Prev.y),
                    new float3((float)p.Pos.x, gy + 0.6f, (float)p.Pos.y),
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
                    if (TryResolveMuzzleWorldPosition(in combat, ev.EntityId, pos, out Vector3 muzzlePos))
                    {
                        // 真实 3D 挂点已含世界 Y（含地形高度），不重复叠加 gy
                        pos = muzzlePos;
                    }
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

        private static bool IsDressedUnit(in ObservedCombatView combat, int unitId)
        {
            return DroneArtPresenter.IsDressedUnit(unitId)
                   || (combat.TryGetBoundView(unitId, out Transform view)
                       && view != null
                       && PresentationArt.HasActiveVisual(view.gameObject));
        }

        private bool TryResolveMuzzleWorldPosition(in ObservedCombatView combat, int projId, Vector3 fallbackPos, out Vector3 muzzlePos)
        {
            if (_projOwnerMap.TryGetValue(projId, out int ownerUnitId)
                && ownerUnitId > 0
                && combat.TryGetBoundView(ownerUnitId, out Transform ownerView)
                && ownerView != null
                && PresentationArt.HasActiveVisual(ownerView.gameObject)
                && ArtViewFactory.TryGetMuzzleWorldPosition(ownerView.gameObject, out Vector3 ownerViewMuzzle))
            {
                // ArtViewFactory 返回 Unity 场景 View 坐标，VfxPool.Spawn 接收世界模拟坐标（VfxCueBinding 会再做 ViewOrigin.ToView）
                muzzlePos = ViewOrigin.ToWorld(ownerViewMuzzle);
                return true;
            }

            // 兜底：若弹体未记录开火者或该单位无枪口挂点，匹配近距离（<=2.5m）已装配正式 3D 模型的最近单位枪口
            const float maxDistSq = 2.5f * 2.5f;
            float bestDistSq = maxDistSq;
            bool found = false;
            Vector3 bestViewPos = default;
            int slots = combat.SlotCount;
            for (int i = 0; i < slots; i++)
            {
                CombatUnitView v = combat.ViewAt(i);
                if (!v.Alive) continue;
                float dx = (float)v.Position.x - fallbackPos.x;
                float dz = (float)v.Position.y - fallbackPos.z;
                float distSq = dx * dx + dz * dz;
                if (distSq > bestDistSq) continue;
                if (!combat.TryGetBoundView(v.Id, out Transform view) || view == null || !PresentationArt.HasActiveVisual(view.gameObject)) continue;
                if (ArtViewFactory.TryGetMuzzleWorldPosition(view.gameObject, out Vector3 candidate))
                {
                    bestDistSq = distSq;
                    bestViewPos = candidate;
                    found = true;
                }
            }

            muzzlePos = found ? ViewOrigin.ToWorld(bestViewPos) : default;
            return found;
        }

        private void EnsureMaterials()
        {
            if (_allyMat == null) _allyMat = PresentationMaterials.Get(PresentationMaterialUse.Lit, AllyColor);
            if (_enemyMat == null) _enemyMat = PresentationMaterials.Get(PresentationMaterialUse.Lit, EnemyColor);
            if (_projMat == null)
            {
                Shader tracerShader = PresentationMaterials.FindProjectileTracerShader();
                if (tracerShader != null && string.Equals(tracerShader.name, PresentationMaterials.ProjectileTracerShader, StringComparison.Ordinal))
                {
                    _projMat = new Material(tracerShader)
                    {
                        name = "PL_ProjectileTracer_Runtime",
                        hideFlags = HideFlags.DontSave,
                        enableInstancing = true,
                    };
                    if (_projMat.HasProperty(BaseColorPropId)) _projMat.SetColor(BaseColorPropId, ProjColor);
                    if (_projMat.HasProperty(CoreIntensityPropId)) _projMat.SetFloat(CoreIntensityPropId, 3.0f);
                    _projMatOwned = true;
                    _lastProjFlashScale = -1f;
                }
                else
                {
                    _projMat = PresentationMaterials.Get(PresentationMaterialUse.Glow, ProjColor);
                    _projMatOwned = false;
                }
            }
            if (_projMatOwned && _projMat != null && _projMat.HasProperty(FlashAlphaScalePropId))
            {
                float flashScale = PresentationAccess.FlashReduction ? VfxPool.FlashReducedAlphaScale : 1f;
                if (!Mathf.Approximately(_lastProjFlashScale, flashScale))
                {
                    _projMat.SetFloat(FlashAlphaScalePropId, flashScale);
                    _lastProjFlashScale = flashScale;
                }
            }
        }

        private void ReleaseProjMaterial()
        {
            if (_projMat != null && _projMatOwned)
            {
                UnityEngine.Object.DestroyImmediate(_projMat);
            }
            _projMat = null;
            _projMatOwned = false;
            _lastProjFlashScale = -1f;
        }

        private void EnsureBuckets(int formCount)
        {
            if (_allyBuckets != null && _allyBuckets.Length >= formCount)
            {
                return;
            }
            int oldLen = _allyBuckets?.Length ?? 0;
            Array.Resize(ref _allyBuckets, formCount);
            Array.Resize(ref _enemyBuckets, formCount);
            for (int i = oldLen; i < formCount; i++)
            {
                _allyBuckets[i] = new List<Matrix4x4>(64);
                _enemyBuckets[i] = new List<Matrix4x4>(64);
            }
        }

        private bool IsSphereVisible(Vector3 center, float radius)
        {
            for (int p = 0; p < 6; p++)
            {
                if (_frustumPlanes[p].GetDistanceToPoint(center) < -radius)
                {
                    return false;
                }
            }
            return true;
        }

        private void FlushBucket(List<Matrix4x4> bucket, Mesh mesh, Material mat, Camera cam)
        {
            int count = bucket.Count;
            if (count == 0 || mesh == null || mat == null)
            {
                return;
            }
            var rp = new RenderParams(mat)
            {
                camera = cam,
                shadowCastingMode = ShadowCastingMode.Off,
                receiveShadows = false,
            };
            for (int offset = 0; offset < count; offset += MaxBatchSize)
            {
                int batchCount = Mathf.Min(MaxBatchSize, count - offset);
                bucket.CopyTo(offset, _batchMatrices, 0, batchCount);
                Graphics.RenderMeshInstanced(rp, mesh, 0, _batchMatrices, batchCount);
            }
        }

        private void DrawUnits(in ObservedCombatView combat, Camera cam)
        {
            int total = _renderer.InstanceCount;
            if (total <= 0) return;

            EnsureMaterials();
            int formCount = FormLibrary.Count;
            if (formCount <= 0) return;
            EnsureBuckets(formCount);

            for (int f = 0; f < formCount; f++)
            {
                _allyBuckets[f].Clear();
                _enemyBuckets[f].Clear();
            }

            // 单次 O(N) 按 FormId 分桶并执行视锥球剔除，替代原先 O(F × N) 嵌套扫描
            for (int i = 0; i < total; i++)
            {
                if (!_renderer.TryGetInstance(i, out FormInstance inst)) continue;
                // 双重守卫：若某单位在两次模拟步之间刚完成异步 3D 装配，当帧立即跳过简模防叠影
                if (IsDressedUnit(in combat, inst.UnitId)) continue;
                int f = inst.FormId;
                if (f < 0 || f >= formCount) continue;
                if (!IsSphereVisible(new Vector3(inst.Position.x, inst.Position.y, inst.Position.z), 3.0f)) continue;
                Matrix4x4 mat = _renderer.GetMatrix(i);
                if (inst.Faction == 0)
                {
                    _allyBuckets[f].Add(mat);
                }
                else
                {
                    _enemyBuckets[f].Add(mat);
                }
            }

            for (int f = 0; f < formCount; f++)
            {
                List<Matrix4x4> ally = _allyBuckets[f];
                List<Matrix4x4> enemy = _enemyBuckets[f];
                if (ally.Count == 0 && enemy.Count == 0) continue;
                Mesh mesh = FormLibrary.GetMesh(f);
                FlushBucket(ally, mesh, _allyMat, cam);
                FlushBucket(enemy, mesh, _enemyMat, cam);
            }
        }

        private void DrawProjectiles(in ObservedCombatView combat, Camera cam, float alpha, bool paused, bool isPlanet)
        {
            if (_projMesh == null) return;
            EnsureMaterials();

            int drawn;
            if (paused && _cachedProjCount >= 0 && _lastProjRevision == combat.Revision && _lastProjGenV6Active == isPlanet)
            {
                drawn = _cachedProjCount;
            }
            else
            {
                int pc = math.min(combat.ProjectileCount, MaxProjectilesDrawn);
                if (pc <= 0)
                {
                    _lastProjRevision = combat.Revision;
                    _lastProjGenV6Active = isPlanet;
                    _cachedProjCount = 0;
                    return;
                }
                float a = Mathf.Clamp01(alpha);
                drawn = 0;
                for (int i = 0; i < pc; i++)
                {
                    if (!combat.TryGetProjectile(i, out CombatProjectile p)) continue;
                    float2 pos = math.lerp(new float2((float)p.Prev.x, (float)p.Prev.y), new float2((float)p.Pos.x, (float)p.Pos.y), a);
                    float gy = isPlanet ? PlanetGroundSampler.SampleY(pos.x, pos.y, true) : 0f;
                    var worldPos = new Vector3(pos.x, gy + 0.65f, pos.y);
                    if (!IsSphereVisible(worldPos, 1.5f)) continue;
                    float yaw = math.lengthsq(p.Vel) > 1e-4f ? math.atan2(p.Vel.x, p.Vel.y) : 0f;
                    float len = Mathf.Clamp(0.28f + math.length(p.Vel) * 0.025f, 0.28f, 1.1f);
                    _projMatrices[drawn++] = Matrix4x4.TRS(worldPos, Quaternion.Euler(0f, yaw * Mathf.Rad2Deg, 0f), new Vector3(0.14f, 0.14f, len));
                }
                _lastProjRevision = combat.Revision;
                _lastProjGenV6Active = isPlanet;
                _cachedProjCount = drawn;
            }

            if (drawn > 0)
            {
                var rp = new RenderParams(_projMat)
                {
                    camera = cam,
                    shadowCastingMode = ShadowCastingMode.Off,
                    receiveShadows = false,
                };
                for (int offset = 0; offset < drawn; offset += MaxBatchSize)
                {
                    int batchCount = Mathf.Min(MaxBatchSize, drawn - offset);
                    Array.Copy(_projMatrices, offset, _batchMatrices, 0, batchCount);
                    Graphics.RenderMeshInstanced(rp, _projMesh, 0, _batchMatrices, batchCount);
                }
            }
        }

        private void EnsureProjMesh()
        {
            if (_projMesh != null) return;
#if UNITY_EDITOR
            GameObject fbxGo = UnityEditor.AssetDatabase.LoadAssetAtPath<GameObject>(TracerMeshAssetPath);
            if (fbxGo != null)
            {
                MeshFilter mf = fbxGo.GetComponentInChildren<MeshFilter>(true);
                if (mf != null && mf.sharedMesh != null)
                {
                    _projMesh = mf.sharedMesh;
                    _projMeshOwned = false;
                    return;
                }
            }
#endif
            _projMesh = new Mesh { name = "PL_ProjectileSlug", hideFlags = HideFlags.DontSave };
            _projMeshOwned = true;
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
