// PL-VFX-04 / PL-VFX-06 / PL-VFX-05 / PL-VFX-03 / PL-VEH-08
using System;
using System.Collections.Generic;
using System.IO;
using BinGames.Presentation;
using GameLogic.View;
using GameLogic.View.Presentation;
using Unity.Mathematics;
using UnityEngine;

namespace GameLogic.EditorTools
{
    /// <summary>子组 3B（残骸、消灭瞬间、世界事件三段、物质反应视觉、敌方 Rig）自检段。</summary>
    public static class Group3BValidate
    {
        private static void Expect(bool ok, string what) => PresentationValidate.Expect(ok, what);

        public static void VfxWreck()
        {
            using var snap = new WreckSnapshot(42);
            snap.BeginFrame();
            snap.PushWreck(1, 0, new float3(1, 0, 1), 1f, 50f, 100f, 120f, 1f, 0u, 0.0, double.PositiveInfinity, 1.0, false);
            snap.PushWreck(2, 0, new float3(4, 0, 1), 0.6f, 0f, 100f, 20f, 0f, 0u, 0.0, double.PositiveInfinity, 1.0, false);
            snap.PushWreck(3, 0, new float3(8, 0, 1), 1.5f, 80f, 100f, 20f, 0f, 0u, 0.0, 1.0, 0.5, false);
            snap.PushWreck(4, 0, new float3(12, 0, 1), 1f, 80f, 100f, 20f, 0f, 0u, 0.0, double.PositiveInfinity, 1.0, true);
            snap.EndFrame(1.0);
            Expect(snap.ActiveCount == 4 && snap.SmolderCount == 1, $"WreckSnapshot 追踪 4 具残骸且烟丝=1（实测={snap.ActiveCount}/{snap.SmolderCount}）");

            // 触发三种收尾：#2 打碎、#3 到期、#4 溶解
            snap.BeginFrame();
            snap.PushWreck(1, 0, new float3(1, 0, 1), 1f, 20f, 100f, 120f, 1f, 0u, 0.0, double.PositiveInfinity, 2.0, false);
            snap.EndFrame(2.0);
            bool sawShatter = false, sawExpire = false, sawDissolve = false;
            for (int i = 0; i < snap.FinishCount; i++)
            {
                if (snap.TryGetFinish(i, out WreckFinishEvent e))
                {
                    if (e.Kind == WreckFinishKind.Shattered) sawShatter = true;
                    if (e.Kind == WreckFinishKind.Expired) sawExpire = true;
                    if (e.Kind == WreckFinishKind.Dissolved) sawDissolve = true;
                }
            }
            Expect(snap.FinishCount == 3 && sawShatter && sawExpire && sawDissolve, "残骸三种收尾（打碎/到期/溶解）各触发一次且仅一次");
        }

        public static void VfxDeath()
        {
            using var sys = new DeathFragmentSystem(42);
            int eCount = sys.SpawnSequence(DeathSourceKind.Enemy, 101, 0, new float3(0, 0.5f, 0), 10);
            int mCount = sys.SpawnSequence(DeathSourceKind.Machine, 202, 0, new float3(3, 0.5f, 0), 20);
            Expect(eCount <= DeathFragmentSystem.MaxEnemyShards && mCount <= DeathFragmentSystem.MaxMachineShards,
                $"消灭碎片硬上限生效（敌人={eCount}≤6, 机器={mCount}≤12）");

            bool belowGround = false;
            for (int i = 0; i < 60; i++)
            {
                sys.Step(1f / 60f);
                for (int s = 0; s < DeathFragmentSystem.MaxFragments; s++)
                {
                    if (sys.TryGetFragment(s, out DeathFragment f) && f.CurrentPos.y < -0.01f)
                    {
                        belowGround = true;
                    }
                }
            }
            Expect(!belowGround, "全部碎片运动全程 y >= -0.01m");
            for (int i = 0; i < 60; i++) sys.Step(1f / 60f);
            Expect(sys.ActiveCount == 0, $"碎片 2.0s 后全部结束回收（剩余={sys.ActiveCount}）");

            // 满载 50 个阵亡验证额度截断与丢弃计数
            sys.Clear();
            for (int i = 0; i < 100; i++)
            {
                sys.SpawnSequence(DeathSourceKind.Enemy, 1000 + i, 0, float3.zero, 6);
            }
            Expect(sys.ActiveCount <= DeathFragmentSystem.MaxFragments && sys.DroppedCount > 0,
                $"高并发阵亡按池上限截断并准确计数丢弃（active={sys.ActiveCount}, dropped={sys.DroppedCount}）");
        }

        public static void VfxWorldEvent()
        {
            var tl = new WorldEventTimeline();
            bool prevFlash = PresentationAccess.FlashReduction;
            try
            {
                PresentationAccess.Apply(true, true, true, true, PresentationColorblindMode.Off);
                tl.BeginWarn(1, "orbital", new Vector3(10, 0, 10), 4f, 1.0f, 3.0f);
                tl.Step(0.0f); // 暂停冻结
                Expect(tl.TryGet(1, out EventTimelineEntry e1) && e1.Stage == EventTimelineStage.Warn && e1.Elapsed == 0f,
                    "暂停（dt=0）时事件时间线完全冻结");
                Expect(e1.PeakAlpha <= WorldEventTimeline.CalmMaxAlpha + 0.001f && e1.PulseHz <= WorldEventTimeline.MaxPulseHz + 0.001f,
                    "降低闪光档下预警脉动<=3Hz 且透明度<=45%");
                tl.Step(0.5f);
                Expect(tl.TryGet(1, out e1) && e1.Stage == EventTimelineStage.Warn, "预警在 0.5s 仍未结束（>=0.8s）");
                tl.Step(0.6f);
                Expect(tl.TryGet(1, out e1) && e1.Stage == EventTimelineStage.Impact, "预警结束进入冲击阶段");
                tl.Step(0.3f);
                Expect(tl.TryGet(1, out e1) && e1.Stage == EventTimelineStage.Aftermath, "冲击结束进入余波阶段");
                tl.Step(3.5f);
                Expect(tl.ActiveCount == 0, "余波结束 0 残留对象");
                Expect(!OrbitalDropViews.PlOverride, "S-33 OrbitalDropViews.PlOverride 默认 false");
            }
            finally
            {
                PresentationAccess.Apply(prevFlash, true, true, true, PresentationColorblindMode.Off);
            }
        }

        public static void VfxMatter()
        {
            Expect(MatterVfxJob.MatterTable.Length == 17, "17 种物质定义齐全");
            var shapes = new HashSet<MatterShapeSignature>();
            for (int i = 0; i < MatterVfxJob.MatterTable.Length; i++)
            {
                shapes.Add(MatterVfxJob.MatterTable[i].Shape);
            }
            Expect(shapes.Count == 17, $"17 种物质形状签名两两不同（唯一={shapes.Count}）");

            string catalogPath = Path.Combine(Application.dataPath, "GameRes/Raw/Configs/ArtBinding/feature-art-catalog.json");
            Expect(File.Exists(catalogPath), "feature-art-catalog.json 存在");
            string catalogText = File.Exists(catalogPath) ? File.ReadAllText(catalogPath) : string.Empty;
            int missingKeys = 0;
            foreach ((string _, string key) in MatterVfxJob.ReactionCatalogMap)
            {
                if (catalogText.IndexOf("\"" + key + "\"", StringComparison.Ordinal) < 0)
                {
                    missingKeys++;
                    Debug.LogError($"[VfxMatter] 缺失 catalog 键: {key}");
                }
            }
            Expect(MatterVfxJob.ReactionCatalogMap.Length >= 18 && missingKeys == 0,
                $"18+ 具名反应映射的 catalog 键全部真实存在（总数={MatterVfxJob.ReactionCatalogMap.Length}, 缺失={missingKeys}）");

            // 静态断言：MatterVfx 代码禁止重做慢放/推镜/弹字
            string matterCs = Path.Combine(Application.dataPath, "GameScripts/HotFix/GameLogic/View/Presentation/Vfx/MatterVfxPresenter.cs");
            string src = File.Exists(matterCs) ? File.ReadAllText(matterCs) : string.Empty;
            bool callsForbidden = src.Contains("GameClock.BeginSlowMotion(") || src.Contains("CameraNudge.Begin(") || src.Contains("ReactionPopups.Push(");
            Expect(!callsForbidden, "MatterVfxPresenter 不重复调用慢放/推镜/弹字接口");

            using var job = new MatterVfxJob();
            job.BeginSync();
            job.PushSolid(77, 15, float3.zero, 1f, 100f, 100f);
            job.EndSync();
            job.BeginSync();
            job.EndSync();
            Expect(job.ShatteredCount == 1 && job.GetShattered(0).PatchId == 77, "固态斑块 Kinetic>=Hp 消失时恰好触发一次崩碎");
        }

        public static void EnemyRig()
        {
            FormLibrary.EnsureInitialized();
            Expect(FormLibrary.SilhouetteKeys.Length == 38, $"FormLibrary 具备全部 38 个敌方 silhouette 键（实测={FormLibrary.SilhouetteKeys.Length}）");
            string ocKey = EnemyRigSystem.ResolveFormKey("oc_runner");
            string fleetKey = EnemyRigSystem.ResolveFormKey("fleet_skiff");
            string foundryKey = EnemyRigSystem.ResolveFormKey("foundry_crawler");
            Expect(ocKey != foundryKey && fleetKey != foundryKey, $"oc_*/fleet_* 使用专属形体而非铸造通用方块（oc={ocKey}, fleet={fleetKey}）");
            float3 airPose = EnemyRigSystem.ComputePoseOffset(EnemyFactionId.Fleet, true, false, 1f, 0f, 0f);
            Expect(airPose.y >= EnemyRigSystem.AirborneMinHeight, $"空中/白潮单位离地 >= 0.6m（实测={airPose.y:F2}）");
            Expect(EnemyRigSystem.ComputeScale(true, false) >= 1.15f && EnemyRigSystem.ComputeScale(false, true) >= 1.6f,
                "精英×1.15 与首领×1.6 缩放口径正确");

            // 验证 S-34 挂载与卸载还原
            EnemyRigAdapter.Attach();
            bool attached = EnemyRigAdapter.IsAttached;
            var go = GameObject.CreatePrimitive(PrimitiveType.Capsule);
            try
            {
                PlaceholderSilhouette.ApplyEnemy(go, go.GetComponent<Renderer>(), "oc_runner");
                Transform parts = go.transform.Find(EnemyRigAdapter.PartsName);
                Expect(attached && parts != null && parts.GetComponent<MeshFilter>() != null,
                    "S-34 EnemyRigAdapter 成功接管 oc_* 敌方剪影");
            }
            finally
            {
                EnemyRigAdapter.Detach();
                UnityEngine.Object.DestroyImmediate(go);
            }
            Expect(!EnemyRigAdapter.IsAttached, "EnemyRigAdapter 卸载后 S-34 钩子干净复位为 null");
        }
    }
}
