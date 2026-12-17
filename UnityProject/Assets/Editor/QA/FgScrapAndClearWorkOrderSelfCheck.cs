using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using BinGames.Sim.Combat;
using BinGames.Sim.Logistics;
using GameLogic.Campaign;
using GameLogic.Campaign.Blueprint;
using GameLogic.Campaign.Combat;
using GameLogic.Campaign.Content;
using GameLogic.Campaign.Economy;
using GameLogic.Campaign.Emergence;
using GameLogic.Campaign.Feedback;
using GameLogic.Campaign.Grid;
using GameLogic.Campaign.Logistics;
using GameLogic.Campaign.Primitive;
using GameLogic.Campaign.Regions;
using GameLogic.Campaign.Signal;
using GameLogic.Campaign.WorldGen;
using GameLogic.Campaign.WorldSim;
using GameLogic.Core;
using GameLogic.Localization;
using GameLogic.Notifications;
using GameLogic.Progression;
using GameLogic.Settings;
using GameLogic.Stage;
using GameLogic.UI.Kit;
using GameLogic.UI.WorkOrder;
using GameLogic.View;
using Unity.Mathematics;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;
using Debug = UnityEngine.Debug;
using Object = UnityEngine.Object;

namespace GameLogic.EditorTools
{
    /// <summary>
    /// 家园运营专项自检：覆盖 FG-GAP-100（主动报废/拆解机器）、FG-GAP-246（内核残骸/固态场地物清除工作单右键入口与按比例回收废料）、
    /// FG-GAP-270（传送带施工遇固态斑块/残骸挂起不静默作废、联动清除与自动恢复）。
    /// 全部走真实世界模拟、真实存档文件读写、真实名册 UXML 与 UiConfirmDialog。
    /// </summary>
    public static class FgScrapAndClearWorkOrderSelfCheck
    {
        private const int Slot = 0;
        private const string SettingsPrefsKey = "BinGames.GameSettings.v1";
        private const string UiKitFolder = "Assets/GameRes/Raw/UI/UiKit/";

        private static StringBuilder _report;
        private static int _fail;
        private static int _pass;
        private static string _dir;

        [MenuItem("QA/自检/FG 机器报废与场地物清除")]
        public static void RunFromMenu()
        {
            var report = new StringBuilder();
            bool gates = ResearchGate.LegacyGatesOpenForTests;
            ResearchGate.LegacyGatesOpenForTests = true;
            int fail;
            try
            {
                fail = Run(report);
            }
            finally
            {
                ResearchGate.LegacyGatesOpenForTests = gates;
            }
            report.AppendLine(fail == 0 ? "全部通过" : $"失败 {fail} 项");
            Debug.Log(report.ToString());
            if (Application.isBatchMode)
            {
                EditorApplication.Exit(fail == 0 ? 0 : 1);
            }
        }

        public static int Run(StringBuilder report)
        {
            _report = report;
            _fail = 0;
            _pass = 0;
            Line("\n[家园运营] 机器主动报废(FG-GAP-100)、场地物右键清除与回收(FG-GAP-246)、传送带遇固态斑块挂起恢复(FG-GAP-270)");
            if (Application.isPlaying)
            {
                Line("  - Play 模式下跳过（会改写存档目录与世界）");
                return 0;
            }

            GameLanguage originalLanguage = GameSettings.Language;
            CampaignState originalSession = CampaignSession.Current;
            int originalSlot = CampaignSession.ActiveSlotIndex;
            string savedPrefs = PlayerPrefs.GetString(SettingsPrefsKey, null);
            bool hadPrefs = PlayerPrefs.HasKey(SettingsPrefsKey);
            bool hadCamera = Camera.main != null;
            Func<float> originalDelta = CameraDirector.RealDeltaTime;
            Func<bool> originalAutoPause = NotificationCenter.AutoPauseHandler;
            string originalCodexPath = MechanicCodex.FilePathOverrideForTests;
            bool originalAutoQueue = HomeValleyConstruction.AutoQueueClearOnBeltBlocked;
            _dir = Path.Combine(Path.GetTempPath(), "bingames-fgscrap-selfcheck-" + Guid.NewGuid().ToString("N"));

            try
            {
                ConfigSystem.Instance.Load();
                GameText.Reload();
                GridContent.Reload();
                WorldGenContent.Reload();
                FgContentTables.Reload();
                ItemCatalog.Reload();
                ProducerCatalog.Reload();
                BuildingOps.Reload();
                MachineRoster.ResetForTests();
                GameClock.ReloadTuning();
                GameSettings.SetLanguage(GameLanguage.ZhCn);
                CampaignSaveService.SaveDirectoryOverrideForTests = _dir;
                Directory.CreateDirectory(_dir);
                MechanicCodex.FilePathOverrideForTests = Path.Combine(_dir, "codex.json");
                MechanicCodex.Reload();
                CameraDirector.RealDeltaTime = () => 0.05f;
                NotificationCenter.AutoPauseHandler = null;
                GameRoot.BindWorldProviders();

                Step(CheckScrapPositiveAndSaveLoad);
                Step(CheckScrapRefusals);
                Step(CheckScrapRosterUi);
                Step(CheckSiteClearRightClickAndSalvage);
                Step(CheckBeltBlockedByPersistPauseResumeAndSaveLoad);
            }
            catch (Exception e)
            {
                Fail($"家园运营专项自检抛异常：{e}");
            }
            finally
            {
                HomeValleyConstruction.AutoQueueClearOnBeltBlocked = originalAutoQueue;
                try
                {
                    WorldSimulation.UnloadAll();
                }
                catch (Exception e)
                {
                    Fail("收尾 UnloadAll 抛异常：" + e.Message);
                }
                RosterPanelUIToolkit.InWorldOverrideForTests = false;
                RosterPanelUIToolkit.Close();
                UiConfirmDialog.DiscardAll();
                UiEscapeStack.Clear();
                GameClock.ResetSession();
                StrategyClock.Reset();
                CameraDirector.RealDeltaTime = originalDelta;
                NotificationCenter.AutoPauseHandler = originalAutoPause;
                InputRouter.DebugSetReader(null);
                InputRouter.Reset();
                GridContent.ResetForTests();
                WorldGenContent.ResetForTests();
                ProducerCatalog.ResetForTests();
                ItemCatalog.ResetForTests();
                ProductionService.ResetForTests();
                HomeGridService.Invalidate();
                BinGames.Sim.WorldGen.WorldGenKernel.ReleaseAll();
                CampaignSaveService.SaveDirectoryOverrideForTests = null;
                MechanicCodex.FilePathOverrideForTests = originalCodexPath;
                MechanicCodex.Reload();
                MachineRegistry.ResetForNewCampaign();
                HomeValleyWorkOrders.ResetSessionState();
                SoftlockService.ResetSessionState();
                if (!hadCamera && Camera.main != null)
                {
                    Object.DestroyImmediate(Camera.main.gameObject);
                }
                if (hadPrefs)
                {
                    PlayerPrefs.SetString(SettingsPrefsKey, savedPrefs);
                }
                else
                {
                    PlayerPrefs.DeleteKey(SettingsPrefsKey);
                }
                GameSettings.Load();
                GameSettings.SetLanguage(originalLanguage);
                if (originalSession != null)
                {
                    CampaignSession.Set(originalSlot, originalSession);
                }
                else
                {
                    CampaignSession.Clear();
                }
                try
                {
                    Directory.Delete(_dir, true);
                }
                catch
                {
                    // 临时目录清理失败不影响断言结论。
                }
            }

            Line($"  · [家园运营] 断言通过 {_pass}，失败 {_fail}");
            return _fail;
        }

        // ── 工具 ─────────────────────────────────────────────────────────────

        private static void Line(string s) => _report.AppendLine(s);

        private static void Expect(bool ok, string what)
        {
            if (ok)
            {
                _pass++;
                Line("    ✓ " + what);
            }
            else
            {
                Fail(what);
            }
        }

        private static void Fail(string what)
        {
            _fail++;
            Line("    ✗ " + what);
        }

        private static void Step(Action fn)
        {
            try
            {
                fn();
            }
            catch (Exception e)
            {
                Fail($"{fn.Method.Name} 抛异常：{e}");
            }
        }

        private static CampaignState NewWorld(int seed, int scrap = 300)
        {
            CampaignState s = FgProductionSelfCheck.NewWorld(seed, observe: true, scrap: scrap);
            NotificationCenter.ResetForTests();
            NotificationCenter.Bind(s);
            FeedbackCues.ResetForTests();
            return s;
        }

        private static CombatKernel HomeKernel => CombatSites.Get(HomeValleyLayout.RegionId).Kernel;

        private static int AddWreck(CombatKernel k, double2 at, float mass = 20f, float radius = 0.8f)
        {
            k.TryAddWreck(new EmgWreck
            {
                Pos = at, Radius = radius, Hp = 80f, MaxHp = 80f, Mass = mass,
                Born = k.Time, Until = double.MaxValue, Profile = -1,
            }, out int id);
            return id;
        }

        private static int TotalInventoryUnits(CampaignState state, ItemStackRecord[] items)
        {
            int sum = 0;
            foreach (ItemStackRecord s in items ?? Array.Empty<ItemStackRecord>())
            {
                if (s != null && ItemCatalog.TryGet(s.ItemId, out ItemDef def))
                {
                    sum += HomeInventory.Stock(state, def);
                }
            }
            return sum;
        }

        private static int TotalGroundedAmount(CampaignState state, string salvagePrefix)
        {
            int sum = 0;
            foreach (GroundItemRecord g in state?.GroundItems ?? Array.Empty<GroundItemRecord>())
            {
                if (g != null && g.SalvageInstanceId != null && g.SalvageInstanceId.StartsWith(salvagePrefix, StringComparison.Ordinal))
                {
                    sum += g.Amount;
                }
            }
            return sum;
        }

        // ── A. FG-GAP-100 正向报废、回收材料、返还固件芯片（含仓满）、带宽释放与存读档 ──

        private static void CheckScrapPositiveAndSaveLoad()
        {
            Line("  · A. FG-GAP-100 正向报废：材料按比例回收、固件芯片安全返还（正常/仓满转待领取）、释放带宽、内核移除、真文件存读档");
            CampaignState s = NewWorld(27101, scrap: 120);
            HomeValleyFactory.EnsureBlueprintsSeeded(s);
            Vector2 core = SignalUplinkService.CorePosition(s);

            // 造一份独占蓝图并装入一枚物理芯片，验证报废后芯片安全返还到固件库。
            string customBpId = "bp_scrap_custom_1";
            string chipPartId = "pchip_scrap_test_1";
            var chip = new PrimitiveChipRecord
            {
                PartId = chipPartId,
                CardDefId = PrimitiveInventory.DefaultChipContentId,
                State = PrimitiveChipState.Draft,
                DraftBlueprintId = customBpId,
                DraftSlot = 1,
                Origin = PrimitiveInventory.OriginSeed,
            };
            s.PrimitiveChips = (s.PrimitiveChips ?? Array.Empty<PrimitiveChipRecord>()).Append(chip).ToArray();
            var customVer = new BlueprintVersionRecord
            {
                Version = 1,
                ChassisId = HomeValleyLayout.Erc003ChassisId,
                PrimaryId = ComponentCatalog.CompBeamId,
                StructureId = ComponentCatalog.StructRelayId,
                ScrapCost = 60,
                BandwidthCost = 1,
                CompileSignature = customBpId + ":v1",
                CircuitSlotPartIds = new[] { null, chipPartId, null, null, null, null, null, null, null },
                CircuitSlotContentIds = new[] { null, PrimitiveInventory.DefaultChipContentId, null, null, null, null, null, null, null },
            };
            s.BlueprintRecords = (s.BlueprintRecords ?? Array.Empty<BlueprintRecord>()).Append(new BlueprintRecord
            {
                BlueprintId = customBpId,
                DisplayName = "TestScrapErc003",
                ActiveVersion = 1,
                Versions = new[] { customVer },
            }).ToArray();

            MachineOpResult spawned = MachineRegistry.SpawnMachine(HomeValleyLayout.Erc003ChassisId, customBpId, HomeValleyLayout.RegionId,
                core + new Vector2(4f, 4f), 100f, 100f);
            WorldSimulation.StepMany(2);
            int targetId = spawned.LogicId;
            CombatSite homeSite = CombatSites.Get(HomeValleyLayout.RegionId);
            bool inKernelBefore = homeSite.TryGetMachineUnit(targetId, out _);
            float bwBefore = MachineScrapService.TotalAliveBandwidth(s);
            MachineScrapService.ScrapPreview preview = MachineScrapService.PreviewScrap(s, targetId);
            int expectedMats = preview.Materials.Sum(m => m.Amount);
            int stockBefore = TotalInventoryUnits(s, preview.Materials);
            int deadBefore = BlackBoxService.DeadCount();

            bool ok = MachineScrapService.TryScrap(s, targetId, out MachineScrapService.ScrapResult res);
            WorldSimulation.StepMany(2);
            int stockAfter = TotalInventoryUnits(s, preview.Materials);
            int groundedScrap = TotalGroundedAmount(s, $"scrap:{targetId}:mat:");
            float bwAfter = MachineScrapService.TotalAliveBandwidth(s);
            PrimitiveChipRecord returnedChip = PrimitiveInventory.Find(s, chipPartId);
            bool goneFromRegistry = !MachineRegistry.TryGetRecord(targetId, out _);
            bool goneFromKernel = !homeSite.TryGetMachineUnit(targetId, out _);
            bool notInMemorial = BlackBoxService.DeadCount() == deadBefore;

            Expect(ok && res.Success && inKernelBefore && goneFromRegistry && goneFromKernel && notInMemorial
                   && Mathf.Approximately(bwBefore - bwAfter, preview.FreedBandwidth) && preview.FreedBandwidth >= 3f
                   && (stockAfter - stockBefore) + groundedScrap == expectedMats && expectedMats > 0
                   && returnedChip != null && returnedChip.State == PrimitiveChipState.Bag && res.ReturnedChipsToBag == 1,
                $"A1 正常报废：从名册/内核移除且不进纪念墙；释放带宽 {bwBefore:0.#}→{bwAfter:0.#}（-{preview.FreedBandwidth:0.#}）；" +
                $"回收材料入仓 {stockAfter - stockBefore} + 落地 {groundedScrap} = 预期 {expectedMats}；物理芯片返还入仓（Bag）");

            // A2 仓满测试：填满固件仓与仓库，验证报废不丢芯片（转 Pending）且溢出材料落地排搬运单（不丢料）。
            int cap = PrimitiveInventory.CapacityOf(s);
            int needFill = Math.Max(0, cap - PrimitiveInventory.BagCount(s));
            var fillers = new List<PrimitiveChipRecord>(s.PrimitiveChips ?? Array.Empty<PrimitiveChipRecord>());
            for (int i = 0; i < needFill; i++)
            {
                fillers.Add(new PrimitiveChipRecord
                {
                    PartId = "pchip_filler_" + i,
                    CardDefId = PrimitiveInventory.DefaultChipContentId,
                    State = PrimitiveChipState.Bag,
                    DraftSlot = -1,
                    Origin = PrimitiveInventory.OriginSeed,
                });
            }
            string customBp2 = "bp_scrap_full_2";
            string chipPartId2 = "pchip_scrap_full_2";
            fillers.Add(new PrimitiveChipRecord
            {
                PartId = chipPartId2,
                CardDefId = PrimitiveInventory.DefaultChipContentId,
                State = PrimitiveChipState.Draft,
                DraftBlueprintId = customBp2,
                DraftSlot = 2,
                Origin = PrimitiveInventory.OriginSeed,
            });
            s.PrimitiveChips = fillers.ToArray();
            s.BlueprintRecords = s.BlueprintRecords.Append(new BlueprintRecord
            {
                BlueprintId = customBp2,
                DisplayName = "TestScrapFull",
                ActiveVersion = 1,
                Versions = new[]
                {
                    new BlueprintVersionRecord
                    {
                        Version = 1,
                        ChassisId = HomeValleyLayout.Erc002ChassisId,
                        ScrapCost = 35,
                        CompileSignature = customBp2 + ":v1",
                        CircuitSlotPartIds = new[] { null, null, chipPartId2, null, null, null, null, null, null },
                    }
                },
            }).ToArray();
            MachineOpResult spawned2 = MachineRegistry.SpawnMachine(HomeValleyLayout.Erc002ChassisId, customBp2, HomeValleyLayout.RegionId,
                core + new Vector2(-4f, 4f), 100f, 100f);
            WorldSimulation.StepMany(2);
            int fullTargetId = spawned2.LogicId;
            MachineScrapService.ScrapPreview preview2 = MachineScrapService.PreviewScrap(s, fullTargetId);
            // 把仓库填满到没有剩余空间，测试溢出落地与返还搬运单。
            int freeScrap = HomeValleyCargo.GetAvailableSpace(s, CampaignEconomyLedger.ResourceScrap);
            if (freeScrap > 0)
            {
                HomeInventory.Add(s, ItemCatalog.Find(ItemCatalog.ScrapId), freeScrap);
            }
            foreach (ItemStackRecord mat in preview2.Materials)
            {
                if (ItemCatalog.TryGet(mat.ItemId, out ItemDef def))
                {
                    int space = HomeValleyCargo.GetAvailableSpace(s, ItemCatalog.ResourceTypeOf(mat.ItemId));
                    if (space > 0)
                    {
                        HomeInventory.Add(s, def, space);
                    }
                }
            }
            bool ok2 = MachineScrapService.TryScrap(s, fullTargetId, out MachineScrapService.ScrapResult res2);
            PrimitiveChipRecord chip2 = PrimitiveInventory.Find(s, chipPartId2);
            int grounded2 = TotalGroundedAmount(s, $"scrap:{fullTargetId}:mat:");
            int expected2 = preview2.Materials.Sum(m => m.Amount);
            Expect(ok2 && res2.Success && chip2 != null && chip2.State == PrimitiveChipState.Pending && res2.ReturnedChipsToPending == 1
                   && grounded2 > 0 && grounded2 <= expected2,
                $"A2 仓满报废不丢件：固件芯片安全转入 Pending（待领取），溢出材料落地 {grounded2} 件并自动挂返还搬运单");

            // A3 真文件存读档一致性：已报废机器不复活、芯片与材料状态保留、新造机器不复用旧 LogicId。
            WorldSimulation.SyncAllForSave();
            SaveResult saved = CampaignSaveService.Save(Slot, s, SaveReason.Manual);
            WorldSimulation.UnloadAll();
            RestoreResult restored = CampaignRestoreOrchestrator.Restore(Slot);
            bool loadOk = saved.Success && restored.Success && restored.State != null;
            bool stillGone = loadOk && !MachineRegistry.TryGetRecord(targetId, out _) && !MachineRegistry.TryGetRecord(fullTargetId, out _);
            PrimitiveChipRecord restoredChip1 = loadOk ? PrimitiveInventory.Find(restored.State, chipPartId) : null;
            PrimitiveChipRecord restoredChip2 = loadOk ? PrimitiveInventory.Find(restored.State, chipPartId2) : null;
            MachineOpResult nextSpawn = MachineRegistry.SpawnMachine(HomeValleyLayout.Erc002ChassisId, HomeValleyLayout.BlueprintHaulerId,
                HomeValleyLayout.RegionId, core, 100f, 100f);
            Expect(loadOk && stillGone
                   && restoredChip1 != null && restoredChip1.State == PrimitiveChipState.Bag
                   && restoredChip2 != null && restoredChip2.State == PrimitiveChipState.Pending
                   && nextSpawn.Success && nextSpawn.LogicId != targetId && nextSpawn.LogicId != fullTargetId,
                $"A3 存读档一致：已报废机器（#{targetId}/#{fullTargetId}）读档后仍不存在，芯片状态 Bag/Pending 保持，新分配 LogicId=#{nextSpawn.LogicId} 永不复用");
        }

        // ── B. FG-GAP-100 拒绝原因与负向边界 ─────────────────────────────────

        private static void CheckScrapRefusals()
        {
            Line("  · B. FG-GAP-100 拒绝校验：未知/阵亡/应急救援机保护/接入中/远征中/厂内/最后一台可用机器均拒绝并给明确原因");
            CampaignState s = NewWorld(27102, scrap: 120);
            Vector2 core = SignalUplinkService.CorePosition(s);

            // 1. 未知机器
            MachineScrapService.ScrapCheckResult cUnknown = MachineScrapService.CheckCanScrap(s, 999999);
            Expect(!cUnknown.CanScrap && cUnknown.Code == MachineScrapService.CodeUnknown && !string.IsNullOrEmpty(cUnknown.Reason),
                $"B1 未知机器拒绝（{cUnknown.Code}：{cUnknown.Reason}）");

            // 2. 应急救援机（不可报废保护）
            MachineOpResult rescue = MachineRegistry.SpawnMachine(HomeValleyLayout.ErcRescueChassisId, HomeValleyLayout.BlueprintHaulerId,
                HomeValleyLayout.RegionId, core + new Vector2(2f, 2f), 50f, 50f);
            MachineScrapService.ScrapCheckResult cProt = MachineScrapService.CheckCanScrap(s, rescue.LogicId);
            Expect(!cProt.CanScrap && cProt.Code == MachineScrapService.CodeProtected && !string.IsNullOrEmpty(cProt.Reason),
                $"B2 应急救援机受保护拒绝（{cProt.Code}：{cProt.Reason}）");

            // 额外生成一台可用来做状态分支测试的机器
            MachineOpResult extra = MachineRegistry.SpawnMachine(HomeValleyLayout.Erc002ChassisId, HomeValleyLayout.BlueprintHaulerId,
                HomeValleyLayout.RegionId, core + new Vector2(3f, 0f), 100f, 100f);
            int id = extra.LogicId;
            MachineRegistry.TryGetRecord(id, out MachineRecord rec);

            // 3. 接入中
            s.ControlHandoff ??= new ControlHandoffRecord();
            int prevCtl = s.ControlHandoff.ControlledLogicId;
            s.ControlHandoff.ControlledLogicId = id;
            MachineScrapService.ScrapCheckResult cUplink = MachineScrapService.CheckCanScrap(s, id);
            s.ControlHandoff.ControlledLogicId = prevCtl;
            Expect(!cUplink.CanScrap && cUplink.Code == MachineScrapService.CodeUplinked && !string.IsNullOrEmpty(cUplink.Reason),
                $"B3 接入中拒绝（{cUplink.Code}：{cUplink.Reason}）");

            // 4. 远征中（不在家园）
            MachineRegistry.MoveToRegion(rec, FracturedCityLayout.RegionId);
            MachineScrapService.ScrapCheckResult cAway = MachineScrapService.CheckCanScrap(s, id);
            MachineRegistry.MoveToRegion(rec, HomeValleyLayout.RegionId);
            Expect(!cAway.CanScrap && cAway.Code == MachineScrapService.CodeOnExpedition && !string.IsNullOrEmpty(cAway.Reason),
                $"B4 远征中拒绝（{cAway.Code}：{cAway.Reason}）");

            // 5. 装配站出口内
            rec.IsInFactory = true;
            MachineScrapService.ScrapCheckResult cFac = MachineScrapService.CheckCanScrap(s, id);
            rec.IsInFactory = false;
            Expect(!cFac.CanScrap && cFac.Code == MachineScrapService.CodeInFactory && !string.IsNullOrEmpty(cFac.Reason),
                $"B5 装配站出口内拒绝（{cFac.Code}：{cFac.Reason}）");

            // 6. 已阵亡
            MachineRegistry.MarkDeadByLogicId(id);
            MachineScrapService.ScrapCheckResult cDead = MachineScrapService.CheckCanScrap(s, id);
            Expect(!cDead.CanScrap && cDead.Code == MachineScrapService.CodeDead && !string.IsNullOrEmpty(cDead.Reason),
                $"B6 已阵亡机器拒绝（{cDead.Code}：{cDead.Reason}）");

            // 7. 最后一台家园可用机器（其余家用可用机都报废到只剩 1 台时，最后一台必须拒绝）
            List<int> homeUsable = MachineRegistry.AllRecords
                .Where(m => m != null && m.IsAlive && !MachineScrapService.IsProtected(m) && MachineRoster.IsHome(m))
                .Select(m => m.LogicId).ToList();
            for (int i = 0; i < homeUsable.Count - 1; i++)
            {
                MachineScrapService.TryScrap(s, homeUsable[i], out string _);
            }
            int lastId = homeUsable[homeUsable.Count - 1];
            bool lastTried = MachineScrapService.TryScrap(s, lastId, out MachineScrapService.ScrapResult lastRes);
            Expect(!lastTried && lastRes.Code == MachineScrapService.CodeLastMachine && MachineRegistry.TryGetRecord(lastId, out _),
                $"B7 最后一台可用机器受保护拒绝且零副作用（{lastRes.Code}：{lastRes.Message}）");
        }

        // ── C. FG-GAP-100 名册 UI + UiConfirmDialog 二次确认 ─────────────────

        private static void CheckScrapRosterUi()
        {
            Line("  · C. FG-GAP-100 名册详情 UI：报废按钮绑定、UiConfirmDialog 取消无副作用、确认后真实报废、受阻写原因");
            CampaignState s = NewWorld(27103, scrap: 120);
            Vector2 core = SignalUplinkService.CorePosition(s);
            MachineOpResult extra = MachineRegistry.SpawnMachine(HomeValleyLayout.Erc002ChassisId, HomeValleyLayout.BlueprintHaulerId,
                HomeValleyLayout.RegionId, core + new Vector2(5f, 2f), 100f, 100f);
            int targetId = extra.LogicId;
            WorldSimulation.StepMany(2);

            VisualElement root = FgProductionSelfCheck.MountUxml(UiKitFolder + "RosterPanel.uxml", out GameObject go);
            RosterPanelUIToolkit.InWorldOverrideForTests = true;
            try
            {
                RosterPanelUIToolkit panel = go.AddComponent<RosterPanelUIToolkit>();
                panel.BindView(root);
                panel.SetRowTemplateForTests(AssetDatabase.LoadAssetAtPath<VisualTreeAsset>(UiKitFolder + "RosterRow.uxml"));
                RosterPanelUIToolkit.Open();
                panel.ShowDetail(targetId);
                bool hasBtn = panel.DetailScrapButton != null && !panel.DetailScrapButton.ClassListContains("uk-hidden");

                // 第一次点报废 → 弹出确认框 → 点取消 → 机器仍在
                panel.RequestScrapDetail();
                bool asked = UiConfirmDialog.IsOpen;
                UiConfirmDialog.Cancel();
                bool keptAfterCancel = MachineRegistry.TryGetRecord(targetId, out _);

                // 第二次点报废 → 弹出确认框 → 点确认 → 机器移除并退出详情页
                panel.RequestScrapDetail();
                bool asked2 = UiConfirmDialog.IsOpen;
                UiConfirmDialog.Confirm();
                bool goneAfterConfirm = !MachineRegistry.TryGetRecord(targetId, out _) && !panel.ShowingDetail;

                // 报废到只剩 1 台 → 详情页点报废不弹确认框，直接显示拒绝原因
                List<int> rest = MachineRegistry.AllRecords
                    .Where(m => m != null && m.IsAlive && !MachineScrapService.IsProtected(m) && MachineRoster.IsHome(m))
                    .Select(m => m.LogicId).ToList();
                for (int i = 0; i < rest.Count - 1; i++)
                {
                    MachineScrapService.TryScrap(s, rest[i], out string _);
                }
                panel.ShowDetail(rest[rest.Count - 1]);
                panel.RequestScrapDetail();
                bool refusedNoDialog = !UiConfirmDialog.IsOpen && !string.IsNullOrEmpty(panel.DetailMessageText);

                Expect(hasBtn && asked && keptAfterCancel && asked2 && goneAfterConfirm && refusedNoDialog,
                    $"C1 名册 UI 报废闭环：按钮可见={hasBtn}，二次确认取消保留={keptAfterCancel}，确认后移除={goneAfterConfirm}，末机拒绝无弹窗并提示“{panel.DetailMessageText}”");
            }
            finally
            {
                UiConfirmDialog.DiscardAll();
                RosterPanelUIToolkit.Close();
                RosterPanelUIToolkit.InWorldOverrideForTests = false;
                Object.DestroyImmediate(go);
            }
        }

        // ── D. FG-GAP-246 内核残骸/固态场地物右键派工、清除与按比例回收废料 ──

        private static void CheckSiteClearRightClickAndSalvage()
        {
            Line("  · D. FG-GAP-246 内核残骸/固态斑块清除工作单：右键派工、非施工底盘拒绝、完工清格并按比例回收废料");
            CampaignState s = NewWorld(27104, scrap: 80);
            GridCell? area = FgProductionSelfCheck.FindArea(s, 9, 9, 14f, 28f);
            if (area == null)
            {
                Fail("D 找不到空地");
                return;
            }
            GridCell o = area.Value;
            CombatKernel k = HomeKernel;
            Vector2 wreckPos = new Vector2(o.X + 2, o.Y + 2);
            Vector2 patchPos = new Vector2(o.X + 5, o.Y + 2);
            int wreckId = AddWreck(k, new double2(wreckPos.x, wreckPos.y), mass: 40f, radius: 0.9f);
            k.SpawnPatch(EmgMatterConst.Slag, new double2(patchPos.x, patchPos.y), 1.2f, 1f, 60f);
            WorldSimulation.StepMany(2);

            string wreckTarget = SitePersistService.TargetOf(EmgPersistItem.KindWreck, wreckId);
            bool pickedWreck = SitePersistService.TryPickClearableAt(s, wreckPos, out EmgPersistItem pickedItem)
                               && pickedItem.Kind == EmgPersistItem.KindWreck && pickedItem.Id == wreckId;
            bool pickedPatch = SitePersistService.TryPickClearableAt(s, patchPos, out EmgPersistItem patchItem)
                               && patchItem.Kind == EmgPersistItem.KindPatch;
            string patchTarget = pickedPatch ? SitePersistService.TargetOf(EmgPersistItem.KindPatch, patchItem.Id) : null;

            // 负向：无拆解能力的 ERC-003 战斗履带拒绝指派清除单
            MachineOpResult tank = MachineRegistry.SpawnMachine(HomeValleyLayout.Erc003ChassisId, HomeValleyLayout.BlueprintErc003Id,
                HomeValleyLayout.RegionId, wreckPos + new Vector2(2f, 0f), 100f, 100f);
            WorldSimulation.StepMany(2);
            HomeValleyWorkOrders.WorkOrderOpResult tankTry = SitePersistService.OrderClearAssigned(s, wreckTarget, tank.LogicId);
            Expect(pickedWreck && pickedPatch && !tankTry.Success && tankTry.FailureReason.StartsWith("machine-not-capable:", StringComparison.Ordinal),
                $"D1 拾取残骸/固态斑块命中且无拆解能力的战斗履带被拒（{tankTry.FailureReason}）");

            // 正向：选一台家园搬运机通过右键情境入口指派清除残骸
            HomeValleyController hv = GameRoot.HomeValley;
            HomeValleyMachineMarker hauler = hv.MachineMarkersForTests.FirstOrDefault(m =>
                m != null && HomeValleyWorkOrders.CanDoKind(m.ChassisId, WorkOrderKind.Salvage));
            bool rcOk = hauler != null && hv.ContextSitePersistForTests(hauler, wreckPos);
            WorkOrderRecord wreckOrder = SitePersistService.ActiveOrder(s, wreckTarget);
            bool assignedToHauler = rcOk && wreckOrder != null && wreckOrder.AssignedMachineLogicId == hauler.LogicId;

            // 给固态斑块也通过正式工具入口下单
            HomeValleyWorkOrders.WorkOrderOpResult patchOrd = patchTarget != null ? SitePersistService.OrderClear(s, patchTarget) : default;
            int expectedWreckYield = 0;
            SitePersistService.ComputeSalvageYield(s, wreckTarget, out _, out expectedWreckYield);
            int stockAfterReserve = HomeInventory.Stock(s, ItemCatalog.Find(ItemCatalog.ScrapId));

            bool clearedBoth = FgProductionSelfCheck.StepUntil(() =>
                !k.TryGetPersist(EmgPersistItem.KindWreck, wreckId, out _)
                && (!pickedPatch || !k.TryGetPersist(EmgPersistItem.KindPatch, patchItem.Id, out _)), 300);
            bool cellUnblocked = !SitePersistService.PersistAtCell(Mathf.RoundToInt(wreckPos.x), Mathf.RoundToInt(wreckPos.y))
                                 && !SitePersistService.PersistAtCell(Mathf.RoundToInt(patchPos.x), Mathf.RoundToInt(patchPos.y));

            // 推进等待系统返还搬运单把清除拆解掉落的废料从地面/搬运机货舱完整送回核心入仓
            bool hauledIn = FgProductionSelfCheck.StepUntil(() =>
                HomeInventory.Stock(s, ItemCatalog.Find(ItemCatalog.ScrapId)) >= stockAfterReserve + expectedWreckYield, 300);
            int stockAfterHaul = HomeInventory.Stock(s, ItemCatalog.Find(ItemCatalog.ScrapId));

            Expect(assignedToHauler && patchOrd.Success && clearedBoth && cellUnblocked && expectedWreckYield >= 2
                   && hauledIn && stockAfterHaul >= stockAfterReserve + expectedWreckYield,
                $"D2 右键残骸指派搬运机({hauler?.LogicId})与清除固态斑块均完工，障碍格放行；残骸按比例回收废料 {expectedWreckYield} 件并搬运入仓（{stockAfterReserve}→{stockAfterHaul}）");
        }

        // ── E. FG-GAP-270 传送带规划格被固态斑块/残骸占据不静默作废 + 挂起恢复 + 存读档 ──

        private static void CheckBeltBlockedByPersistPauseResumeAndSaveLoad()
        {
            Line("  · E. FG-GAP-270 传送带施工遇固态斑块/残骸：挂起不作废、明确阻塞原因、存读档保挂起、联动清除后自动恢复施工");
            CampaignState s = NewWorld(27105, scrap: 200);
            GridCell? area = FgProductionSelfCheck.FindArea(s, 9, 9, 14f, 28f);
            if (area == null)
            {
                Fail("E 找不到空地");
                return;
            }
            GridCell o = area.Value;
            GridCell c0 = new GridCell(o.X + 2, o.Y + 4);
            GridCell c1 = new GridCell(o.X + 3, o.Y + 4);
            GridCell c2 = new GridCell(o.X + 4, o.Y + 4);

            // 路径 1：先关闭自动联动清除，精确验证挂起状态、原因文本与真文件存读档，再手动清除并自动恢复完工。
            HomeValleyConstruction.AutoQueueClearOnBeltBlocked = false;
            var plan = new BeltPathPlan { Tier = 0, Kind = BeltNodeKind.Belt, ScrapPerCell = 2 };
            plan.Cells.Add(c0);
            plan.Cells.Add(c1);
            plan.Cells.Add(c2);
            plan.Dirs.Add(BeltDir.East);
            plan.Dirs.Add(BeltDir.East);
            plan.Dirs.Add(BeltDir.East);
            string planId = HomeValleyConstruction.PlanBelts(s, plan);
            string targetId = HomeValleyConstruction.BeltPlanPrefix + planId;
            WorkOrderRecord buildOrder = HomeValleyWorkOrders.FindActiveBuild(s, targetId);

            // 往规划中格 c1 落一块固态冷渣（模拟规划后落渣），确保不会静默作废。
            HomeKernel.SpawnPatch(EmgMatterConst.Slag, new double2(c1.X, c1.Y), 0.7f, 1f, 60f);
            WorldSimulation.StepMany(2);

            bool pausedOnPersist = FgProductionSelfCheck.StepUntil(() =>
                buildOrder.State == WorkOrderState.Waiting && buildOrder.FailureReason == HomeValleyConstruction.PersistBlockedReason, 300);
            PlannedBeltRecord rec = s.Grid.PlannedBelts.FirstOrDefault(p => p != null && p.PlanId == planId);
            bool notDiscarded = rec != null && rec.CellState[1] == 0 && buildOrder.State == WorkOrderState.Waiting;
            string statusText = HomeValleyConstruction.DescribeStatus(s, buildOrder);
            string woReasonText = WorkOrderPanelUIToolkit.ReasonText(s, buildOrder);
            string expectedKeyText = GameText.Get("build.status.blocked_persist");

            Expect(pausedOnPersist && notDiscarded && statusText == expectedKeyText && woReasonText == expectedKeyText,
                $"E1 规划格落熔渣后不静默作废（CellState[1]={rec?.CellState[1]}，State={buildOrder.State}），显示原因“{statusText}”");

            // 真文件存读档：挂起态与规划格保留不丢。
            WorldSimulation.SyncAllForSave();
            SaveResult saved = CampaignSaveService.Save(Slot, s, SaveReason.Manual);
            WorldSimulation.UnloadAll();
            RestoreResult restored = CampaignRestoreOrchestrator.Restore(Slot);
            bool reloaded = saved.Success && restored.Success && restored.State != null;
            if (!reloaded)
            {
                Fail("E2 挂起态存读档失败");
                return;
            }
            CampaignSession.Set(Slot, restored.State);
            WorldSimulation.LoadHome(resume: true);
            WorldSimulation.StepMany(2);
            WorkOrderRecord restoredOrder = HomeValleyWorkOrders.FindActiveBuild(restored.State, targetId);
            PlannedBeltRecord restoredPlan = restored.State.Grid.PlannedBelts.FirstOrDefault(p => p != null && p.PlanId == planId);
            Expect(restoredOrder != null && restoredOrder.State == WorkOrderState.Waiting
                   && restoredOrder.FailureReason == HomeValleyConstruction.PersistBlockedReason
                   && restoredPlan != null && restoredPlan.CellState[1] == 0,
                $"E2 挂起态真文件存读档一致：读回仍为 Waiting/{restoredOrder?.FailureReason} 且未作废 c1");

            // 清除 c1 的固态冷渣后，施工单自动恢复并把全部 3 格传送带建成！
            var blockers = new List<EmgPersistItem>();
            SitePersistService.CollectInBox(restored.State, c1, c1, blockers);
            foreach (EmgPersistItem b in blockers)
            {
                SitePersistService.TryClearTarget(restored.State, SitePersistService.TargetOf(b.Kind, b.Id));
            }
            bool resumedAndCompleted = FgProductionSelfCheck.StepUntil(() => restoredOrder.State == WorkOrderState.Completed, 360);
            bool allThreeBuilt = BeltNetworkService.TryGetPiece(c0, out _, out _)
                                 && BeltNetworkService.TryGetPiece(c1, out _, out _)
                                 && BeltNetworkService.TryGetPiece(c2, out _, out _);
            Expect(resumedAndCompleted && allThreeBuilt,
                $"E3 场地物清除后施工自动恢复并完工，三格传送带（{c0}/{c1}/{c2}）全部建成无缺口");

            // 路径 2：开启自动联动清除（默认），规划格落残骸 → 自动排队清除单 → 机器先清残骸再自动把传送带建完！
            HomeValleyConstruction.AutoQueueClearOnBeltBlocked = true;
            GridCell d0 = new GridCell(o.X + 2, o.Y + 6);
            GridCell d1 = new GridCell(o.X + 3, o.Y + 6);
            var plan2 = new BeltPathPlan { Tier = 0, Kind = BeltNodeKind.Belt, ScrapPerCell = 2 };
            plan2.Cells.Add(d0);
            plan2.Cells.Add(d1);
            plan2.Dirs.Add(BeltDir.East);
            plan2.Dirs.Add(BeltDir.East);
            string planId2 = HomeValleyConstruction.PlanBelts(restored.State, plan2);
            WorkOrderRecord order2 = HomeValleyWorkOrders.FindActiveBuild(restored.State, HomeValleyConstruction.BeltPlanPrefix + planId2);
            int wreckOnBelt = AddWreck(HomeKernel, new double2(d0.X, d0.Y), mass: 20f, radius: 0.7f);
            string wreckOnBeltTarget = SitePersistService.TargetOf(EmgPersistItem.KindWreck, wreckOnBelt);
            WorldSimulation.StepMany(2);

            bool autoQueued = FgProductionSelfCheck.StepUntil(() => SitePersistService.ActiveOrder(restored.State, wreckOnBeltTarget) != null, 240);
            bool autoClearedAndBuilt = FgProductionSelfCheck.StepUntil(() =>
                !HomeKernel.TryGetPersist(EmgPersistItem.KindWreck, wreckOnBelt, out _)
                && order2.State == WorkOrderState.Completed, 480);
            bool bothBuilt = BeltNetworkService.TryGetPiece(d0, out _, out _) && BeltNetworkService.TryGetPiece(d1, out _, out _);
            Expect(autoQueued && autoClearedAndBuilt && bothBuilt,
                $"E4 自动联动闭环：规划格落残骸 → 自动排队清除工单({autoQueued}) → 残骸清除并自动续建完工({autoClearedAndBuilt})，两格均建成");
        }
    }
}
