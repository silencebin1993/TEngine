#if UNITY_EDITOR || DEVELOPMENT_BUILD || BINGAMES_GM_ENABLED
using System;
using System.IO;
using BinGames.Sim.Combat;
using GameLogic.Campaign;
using GameLogic.Campaign.Combat;
using GameLogic.Campaign.Regions;
using GameLogic.Campaign.Signal;
using GameLogic.Campaign.WorldSim;
using GameLogic.Core;
using GameLogic.Stage;
using TEngine;
using UnityEngine;

namespace GameLogic.GM
{
    /// <summary>
    /// 全流程体验 GM 会话状态与存档安全隔离服务（纯内存态，绝不向 CampaignState 增加持久化字段）。
    /// - 首次写入前自动备份原存档到独立文件 gm_backup_slot{N}.json，不占用玩家正式槽位；
    /// - 默认开启“保护正式存档”，拦截自动存档覆写原槽；
    /// - 动用过 GM 后自动拦截成就解锁，避免污染正式成就账本；
    /// - 离开世界 / 切换战役时自动 ResetSession，零跨局残留。
    /// </summary>
    public static class GmSessionService
    {
        /// <summary>默认开启：暂停自动存档覆写正式槽位，防止体验魔改把原档写坏。</summary>
        public static bool ProtectSave { get; set; } = true;

        /// <summary>本会话是否执行过 GM 改写（true 时成就系统不计入本局）。</summary>
        public static bool DirtyThisSession { get; private set; }

        /// <summary>会话级创造覆盖：即使在普通剧情档，也可享受全建筑解锁、无限资源、瞬间竣工。</summary>
        public static bool FreeCreativeOverride { get; private set; }

        /// <summary>己方全体机体无敌（经真实战斗内核 CombatUnitFlags.Invulnerable 生效）。</summary>
        public static bool PlayerGodMode { get; private set; }

        /// <summary>武器与信号核零冷却、不积热（经真实 CombatKernel.SetWeaponState 与信号冷却跳过生效）。</summary>
        public static bool ZeroCooldown { get; private set; }

        /// <summary>无限电力供应（电网结算时所有建成用电建筑直接通电）。</summary>
        public static bool InfinitePower { get; private set; }

        /// <summary>信号核全 5 槽开启（无视超控阵列建造等级）。</summary>
        public static bool UnlockAllSignalSlots { get; private set; }

        /// <summary>无视距离/干扰/静默夜/屏蔽塔强制信号接入。</summary>
        public static bool BypassUplinkLimits { get; private set; }

        /// <summary>视野区块半径覆盖（null = 恢复默认）。</summary>
        public static int? ViewRadiusOverride { get; set; }

        /// <summary>地形白盒对比开关。</summary>
        public static bool WhiteboxTerrain { get; set; }

        /// <summary>地形各表现层显隐开关（均默认显示）。</summary>
        public static bool GrassVisible { get; set; } = true;
        public static bool WaterInteractVisible { get; set; } = true;
        public static bool EcoPropsVisible { get; set; } = true;
        public static bool WindFxVisible { get; set; } = true;
        public static bool RoofsVisible { get; set; } = true;

        /// <summary>底部回执栏最新中文提示。</summary>
        public static string LastFeedback { get; private set; } = "就绪：当前已开启存档保护，可放心体验全部模块。";

        /// <summary>状态版本号，驱动控制台按需刷新。</summary>
        public static int Revision { get; private set; } = 1;

        private static string _backedUpCampaignId;
        private static int _backedUpSlot = -1;

        public static void SetFeedback(string message)
        {
            LastFeedback = string.IsNullOrEmpty(message) ? string.Empty : message;
            Revision++;
        }

        /// <summary>在执行任何 GM 修改前调用：确保先热备原档、标记本局已使用 GM。</summary>
        public static void BeginMutation()
        {
            EnsureBackupOnce();
            if (!DirtyThisSession)
            {
                DirtyThisSession = true;
                Revision++;
            }
        }

        public static void MarkDone(string message)
        {
            SetFeedback(message);
            Log.Info($"[GM] {message}");
        }

        // ── 自动存档保护与原档热备 / 恢复 ────────────────────────────────────────

        public static string BackupPathForSlot(int slotIndex) =>
            Path.Combine(CampaignSaveService.SaveDirectory, $"gm_backup_slot{slotIndex}.json");

        public static bool ShouldBlockAutoSave() => ProtectSave && DirtyThisSession;

        public static bool HasBackup()
        {
            if (!CampaignSession.HasActiveCampaign)
            {
                return false;
            }
            string path = BackupPathForSlot(CampaignSession.ActiveSlotIndex);
            return File.Exists(path);
        }

        /// <summary>首次动用 GM 时自动热备原档；同一战役只备一次，确保永远能回到未魔改前的状态。</summary>
        public static bool EnsureBackupOnce()
        {
            CampaignState state = CampaignSession.Current;
            if (state == null || !CampaignSession.HasActiveCampaign)
            {
                return false;
            }
            int slot = CampaignSession.ActiveSlotIndex;
            string cid = state.CampaignId ?? string.Empty;
            if (_backedUpSlot == slot && string.Equals(_backedUpCampaignId, cid, StringComparison.Ordinal) && File.Exists(BackupPathForSlot(slot)))
            {
                return true;
            }

            try
            {
                string dir = CampaignSaveService.SaveDirectory;
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }
                string backupPath = BackupPathForSlot(slot);
                string slotPath = CampaignSaveService.SlotPath(slot);
                if (File.Exists(slotPath))
                {
                    File.Copy(slotPath, backupPath, overwrite: true);
                }
                else
                {
                    // 若开局尚未落盘，先用正式格式写出一份干净快照作为原档备份
                    string json = JsonUtility.ToJson(state, prettyPrint: false);
                    File.WriteAllText(backupPath, json);
                }
                _backedUpSlot = slot;
                _backedUpCampaignId = cid;
                Revision++;
                return true;
            }
            catch (Exception e)
            {
                Log.Warning($"[GM] 自动热备原档失败：{e.Message}");
                return false;
            }
        }

        /// <summary>一键恢复到首次打开 GM 工具修改前的原始存档。</summary>
        public static bool TryRestoreBackup(out string message)
        {
            if (!CampaignSession.HasActiveCampaign)
            {
                message = "当前没有进行中的战役，无法恢复原档。";
                SetFeedback(message);
                return false;
            }
            int slot = CampaignSession.ActiveSlotIndex;
            string backupPath = BackupPathForSlot(slot);
            if (!File.Exists(backupPath))
            {
                message = "尚未产生修改记录或未找到原档备份。";
                SetFeedback(message);
                return false;
            }

            try
            {
                string text = File.ReadAllText(backupPath);
                bool isEnvelope = text.IndexOf("\"PayloadJson\"", StringComparison.Ordinal) >= 0;
                if (isEnvelope)
                {
                    CampaignSaveService.WaitForPendingWrites();
                    string slotPath = CampaignSaveService.SlotPath(slot);
                    File.Copy(backupPath, slotPath, overwrite: true);
                    ResetTogglesOnly();
                    DirtyThisSession = false;
                    if (Application.isPlaying)
                    {
                        RestoreResult res = GameRoot.ReloadActiveSlot();
                        message = res.Success
                            ? "已完整恢复到使用体验工具前的原始存档！"
                            : $"恢复原档失败：{res.Message}";
                        SetFeedback(message);
                        return res.Success;
                    }
                    LoadResult loaded = CampaignSaveService.Load(slot);
                    if (loaded.Success && loaded.State != null)
                    {
                        CampaignSession.Set(slot, loaded.State);
                        message = "已恢复原始存档内容。";
                        SetFeedback(message);
                        return true;
                    }
                    message = $"读取备份存档失败：{loaded.Message}";
                    SetFeedback(message);
                    return false;
                }
                else
                {
                    CampaignState restored = JsonUtility.FromJson<CampaignState>(text);
                    if (restored == null)
                    {
                        message = "备份文件解析失败。";
                        SetFeedback(message);
                        return false;
                    }
                    ResetTogglesOnly();
                    DirtyThisSession = false;
                    CampaignSession.Set(slot, restored);
                    if (Application.isPlaying)
                    {
                        GameRoot.ResumeCampaign();
                    }
                    message = "已从内存快照恢复到使用体验工具前的状态！";
                    SetFeedback(message);
                    return true;
                }
            }
            catch (Exception e)
            {
                message = $"恢复原档出错：{e.Message}";
                SetFeedback(message);
                return false;
            }
        }

        // ── 开关控制 ──────────────────────────────────────────────────────────────

        public static void SetProtectSave(bool on)
        {
            ProtectSave = on;
            SetFeedback(on
                ? "已开启存档保护：体验期间暂停自动覆写正式存档。"
                : "已关闭存档保护：游戏将按正常规则自动存档。");
        }

        public static void SetFreeCreative(bool on)
        {
            if (on)
            {
                BeginMutation();
            }
            FreeCreativeOverride = on;
            MarkDone(on
                ? "已开启免费建造与无限资源（剧情档与沙盒档均生效，放置即刻完工）。"
                : "已关闭免费建造与无限资源，恢复正常消耗与施工。");
        }

        public static void SetPlayerGodMode(bool on)
        {
            if (on)
            {
                BeginMutation();
            }
            PlayerGodMode = on;
            ApplyInvulnerableToAllPlayerUnits(on);
            MarkDone(on
                ? "已开启己方全体机体无敌（通过真实战斗内核无敌标志生效）。"
                : "已关闭己方全体机体无敌，恢复正常受伤。");
        }

        public static void SetZeroCooldown(bool on)
        {
            if (on)
            {
                BeginMutation();
            }
            ZeroCooldown = on;
            if (on)
            {
                TickRuntimeOverrides(CampaignSession.Current);
            }
            MarkDone(on
                ? "已开启武器与信号零冷却（无积热、无远跳与核心固件冷却）。"
                : "已关闭零冷却，恢复正常积热与冷却。");
        }

        public static void SetInfinitePower(bool on)
        {
            if (on)
            {
                BeginMutation();
            }
            InfinitePower = on;
            CampaignState state = CampaignSession.Current;
            if (state != null)
            {
                HomeValleyPowerGrid.Recompute(state);
            }
            MarkDone(on
                ? "已开启基地无限供电：全部建成建筑自动满电运行。"
                : "已关闭基地无限供电，已按真实电网重新核算。");
        }

        public static void SetUnlockAllSignalSlots(bool on)
        {
            if (on)
            {
                BeginMutation();
            }
            UnlockAllSignalSlots = on;
            SignalCoreService.NotifyOverrideChanged();
            MarkDone(on
                ? "已临时解锁信号核全部 5 个超控槽（无需建造超控阵列 T3）。"
                : "已恢复信号核真实槽位数量。");
        }

        public static void SetBypassUplinkLimits(bool on)
        {
            if (on)
            {
                BeginMutation();
            }
            BypassUplinkLimits = on;
            MarkDone(on
                ? "已开启无视限制信号接入（忽略距离、干扰场、静默夜与屏蔽塔）。"
                : "已恢复正常信号接入限制。");
        }

        /// <summary>每帧由 GM 控制台宿主驱动（两个开关都关时 O(1) 直接返回，零额外开销）。</summary>
        public static void TickRuntimeOverrides(CampaignState state)
        {
            if (state == null || (!PlayerGodMode && !ZeroCooldown))
            {
                return;
            }
            if (ZeroCooldown && state.SignalCore != null)
            {
                state.SignalCore.JumpCooldownReadyTick = 0;
                if (state.SignalCore.CoreCooldowns != null && state.SignalCore.CoreCooldowns.Length > 0)
                {
                    state.SignalCore.CoreCooldowns = Array.Empty<SignalCoreCooldownRecord>();
                }
            }
            foreach (CombatSite site in CombatSites.All)
            {
                if (site == null || site.IsDisposed)
                {
                    continue;
                }
                foreach (int logicId in site.MachineLogicIds)
                {
                    if (!site.TryGetMachineUnit(logicId, out int unitId) || !site.IsUnitAlive(unitId))
                    {
                        continue;
                    }
                    if (PlayerGodMode && !site.UnitHasFlag(unitId, CombatUnitFlags.Invulnerable))
                    {
                        site.SetUnitFlag(unitId, CombatUnitFlags.Invulnerable, true);
                    }
                    if (ZeroCooldown)
                    {
                        site.Kernel.SetWeaponState(unitId, 0f, false, 0.0, 0.0);
                    }
                }
            }
        }

        private static void ApplyInvulnerableToAllPlayerUnits(bool on)
        {
            foreach (CombatSite site in CombatSites.All)
            {
                if (site == null || site.IsDisposed)
                {
                    continue;
                }
                foreach (int logicId in site.MachineLogicIds)
                {
                    if (site.TryGetMachineUnit(logicId, out int unitId) && site.IsUnitAlive(unitId))
                    {
                        site.SetUnitFlag(unitId, CombatUnitFlags.Invulnerable, on);
                    }
                }
            }
        }

        private static void ResetTogglesOnly()
        {
            FreeCreativeOverride = false;
            PlayerGodMode = false;
            ZeroCooldown = false;
            InfinitePower = false;
            UnlockAllSignalSlots = false;
            BypassUplinkLimits = false;
            ViewRadiusOverride = null;
            WhiteboxTerrain = false;
            GrassVisible = true;
            WaterInteractVisible = true;
            EcoPropsVisible = true;
            WindFxVisible = true;
            RoofsVisible = true;
            try
            {
                WorldPlanetView.SetViewRadiusChunksOverride(null);
                WorldPlanetView.SetVisualModeForGm(false);
                WorldPlanetView.SetFeatureVisibilityOverride(null, null, null, null, null);
            }
            catch (Exception)
            {
                // 世界已卸载时忽略视觉覆写清理
            }
            Revision++;
        }

        /// <summary>离开世界 / 切换战役会话时复位全部 GM 状态，绝不跨局污染。</summary>
        public static void ResetSession()
        {
            ResetTogglesOnly();
            DirtyThisSession = false;
            ProtectSave = true;
            _backedUpCampaignId = null;
            _backedUpSlot = -1;
            LastFeedback = "就绪：当前已开启存档保护，可放心体验全部模块。";
            Revision++;
        }
    }
}
#endif
