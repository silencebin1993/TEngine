using System;
using System.Collections.Generic;
using BinGames.Sim.Nav;
using GameLogic.Campaign.Regions;
using GameLogic.Localization;
using TEngine;
using UnityEngine;

namespace GameLogic.Campaign.Content
{
    /// <summary>玩家底盘内容目录（ER4-CONTENT-01 扩展至 fg.TbChassis 8+1 车体矩阵）。
    /// 与 <see cref="Regions.HomeValleyLayout"/> 的具体机型 ID（erc_001/002/003）通过 <see cref="ResolveArchetype"/> 映射。</summary>
    public static class ChassisCatalog
    {
        public const string ChassisWheelId = "chassis_wheel";
        public const string ChassisTrackId = "chassis_track";
        public const string ChassisHoverId = "chassis_hover";
        public const string ChassisFixedId = "chassis_fixed";
        public const string ChassisLeggedId = "chassis_legged";
        public const string ChassisAirId = "chassis_air";
        public const string ChassisColossusId = "chassis_colossus";
        public const string ChassisBurrowId = "chassis_burrow";
        public const string ChassisHullId = "chassis_hull";

        private static GameConfig.fg.TbChassis _tableCache;

        private static GameConfig.fg.TbChassis Table()
        {
            if (_tableCache != null)
            {
                return _tableCache;
            }
            try
            {
                _tableCache = ConfigSystem.Instance?.Tables?.TbChassis;
            }
            catch (Exception)
            {
                // 纯单元测试未初始化 ConfigSystem 时静默回退内置兜底数据
            }
            return _tableCache;
        }

        /// <summary>尝试按底盘 ID 或机型 ID（erc_001/002/003）取 fg.TbChassis 行。</summary>
        public static bool TryGetRow(string chassisOrMachineId, out GameConfig.fg.Chassis row, bool includeReserved = false)
        {
            row = null;
            if (string.IsNullOrEmpty(chassisOrMachineId))
            {
                return false;
            }
            string arch = ResolveArchetype(chassisOrMachineId) ?? chassisOrMachineId;
            GameConfig.fg.TbChassis tb = Table();
            if (tb == null)
            {
                return false;
            }
            row = tb.GetOrDefault(arch);
            if (row == null)
            {
                return false;
            }
            if (!includeReserved && row.Reserved != 0)
            {
                row = null;
                return false;
            }
            return true;
        }

        public static float GetCombatSpeed(string chassisOrMachineId)
        {
            if (TryGetRow(chassisOrMachineId, out GameConfig.fg.Chassis row, includeReserved: true))
            {
                return row.CombatSpeed;
            }
            string arch = ResolveArchetype(chassisOrMachineId) ?? chassisOrMachineId;
            return arch switch
            {
                ChassisWheelId => 7.8f,
                ChassisTrackId => 5.0f,
                ChassisHoverId => 6.4f,
                ChassisFixedId => 0f,
                _ => HomeValleyMachineMarker.MoveSpeed,
            };
        }

        public static float GetSimRadius(string chassisOrMachineId)
        {
            if (TryGetRow(chassisOrMachineId, out GameConfig.fg.Chassis row, includeReserved: true) && row.SimRadius > 0f)
            {
                return row.SimRadius;
            }
            string arch = ResolveArchetype(chassisOrMachineId) ?? chassisOrMachineId;
            return arch switch
            {
                ChassisWheelId => 0.75f,
                ChassisHoverId => 0.85f,
                ChassisFixedId => 1.20f,
                _ => 0.90f,
            };
        }

        public static float GetMaxHealth(string chassisOrMachineId, float baseShippedHealth)
        {
            float baseHp = Math.Max(1f, baseShippedHealth);
            if (TryGetRow(chassisOrMachineId, out GameConfig.fg.Chassis row, includeReserved: true) && row.HpScale > 0f)
            {
                return Mathf.Max(1f, Mathf.Round(baseHp * row.HpScale));
            }
            string arch = ResolveArchetype(chassisOrMachineId) ?? chassisOrMachineId;
            float scale = arch switch
            {
                ChassisWheelId => 0.75f,
                ChassisHoverId => 0.85f,
                ChassisFixedId => 1.40f,
                _ => 1.0f,
            };
            return Mathf.Max(1f, Mathf.Round(baseHp * scale));
        }

        public static float GetMarchSpeed(string chassisOrMachineId, float fallback = 3.5f)
        {
            if (TryGetRow(chassisOrMachineId, out GameConfig.fg.Chassis row, includeReserved: true))
            {
                return row.MarchSpeed;
            }
            return fallback;
        }

        public static int GetCargoCapacity(string chassisOrMachineId, int fallback = 4)
        {
            if (TryGetRow(chassisOrMachineId, out GameConfig.fg.Chassis row, includeReserved: true))
            {
                return row.CargoCap;
            }
            return fallback;
        }

        public static byte GetNavClass(string chassisOrMachineId)
        {
            string nav = null;
            if (TryGetRow(chassisOrMachineId, out GameConfig.fg.Chassis row, includeReserved: true))
            {
                nav = row.NavClass;
            }
            else
            {
                string arch = ResolveArchetype(chassisOrMachineId) ?? chassisOrMachineId;
                if (arch == ChassisHoverId) nav = "amphibious";
                else if (arch == ChassisLeggedId) nav = "climb";
                else if (arch == ChassisHullId) nav = "naval";
                else if (arch == ChassisAirId) nav = "air";
            }
            return nav switch
            {
                "amphibious" => NavConst.ClassAmphibious,
                "climb" => NavConst.ClassClimb,
                "naval" => NavConst.ClassNaval,
                _ => NavConst.ClassPlayer,
            };
        }

        public static bool IsAirChassis(string chassisOrMachineId)
        {
            if (TryGetRow(chassisOrMachineId, out GameConfig.fg.Chassis row, includeReserved: true))
            {
                return row.NavClass == "air";
            }
            return (ResolveArchetype(chassisOrMachineId) ?? chassisOrMachineId) == ChassisAirId;
        }

        /// <summary>Demo 最小回退字典（仅在 ConfigSystem 未初始化的极早期纯测试环境下使用）。</summary>
        private static Dictionary<string, MechanicalContentDef> DemoDefs() => new Dictionary<string, MechanicalContentDef>
        {
            [ChassisWheelId] = new MechanicalContentDef
            {
                Id = ChassisWheelId,
                Category = MechanicalContentCategory.Chassis,
                DisplayName = GameText.Get("chassis.demo.hauler_wheels"),
                Description = GameText.Get("chassis.demo.wheeled_chassis_fast_with"),
                Source = MechanicalContentSource.BaseBlueprint,
                SourceDetail = "基础蓝图库；ERC-001/ERC-002 开局即以本底盘登记（DEMO-CONTENT-LOCK.md §2.1）。",
                Slot = "底盘",
                ScrapCost = 15,
                Load = 4, // 容量（负载上限）
                ValuesSummary = GameText.Get("chassis.demo.hp_100_bandwidth_1"),
                AiPermission = MechanicalContentAiPermission.PlayerAndAllyAi,
                IconId = "icon_chassis_wheel",
                ModelId = "primitive:capsule",
                ActionId = "MachineRegistry.SpawnMachine(chassisId: HomeValleyLayout.Erc001ChassisId/Erc002ChassisId) — HomeValleyController.cs:532",
                VfxId = "vfx_none_placeholder",
                SfxId = "sfx_move_wheel",
                PreviewId = "preview_chassis_wheel",
                SaveCompatible = true,
                LockedHintText = GameText.Get("chassis.demo.already_in_the_base"),
                SilhouetteNote = "轮式：矮宽剪影，四角有轮廓凸起（占位阶段与其它底盘共用胶囊体，无法靠轮廓区分，登记 DEBT）。",
                LegacyFacadeId = null,
                DebtId = "DEBT-ER4CONTENT01-14",
            },
            [ChassisTrackId] = new MechanicalContentDef
            {
                Id = ChassisTrackId,
                Category = MechanicalContentCategory.Chassis,
                DisplayName = GameText.Get("chassis.demo.combat_tracks"),
                Description = GameText.Get("chassis.demo.tracked_chassis_with_the"),
                Source = MechanicalContentSource.BaseBlueprint,
                SourceDetail = "基础蓝图库；由装配站生产（DEMO-CONTENT-LOCK.md 第53行），归还谷地本身不出生这台机器。",
                Slot = "底盘",
                ScrapCost = 20,
                Load = 7,
                ValuesSummary = GameText.Get("chassis.demo.hp_140_bandwidth_2"),
                AiPermission = MechanicalContentAiPermission.PlayerAndAllyAi,
                IconId = "icon_chassis_track",
                ModelId = "primitive:capsule",
                ActionId = "MachineRegistry.SpawnMachine(chassisId: HomeValleyLayout.Erc003ChassisId) — 生产队列待 ER4-FAC-01",
                VfxId = "vfx_none_placeholder",
                SfxId = "sfx_move_track",
                PreviewId = "preview_chassis_track",
                SaveCompatible = true,
                LockedHintText = GameText.Get("chassis.demo.already_in_the_base_2"),
                SilhouetteNote = "履带：更高更重的剪影（占位阶段几何体与轮式相同，登记 DEBT）。",
                LegacyFacadeId = null,
                DebtId = "DEBT-ER4CONTENT01-02",
            },
            [ChassisHoverId] = new MechanicalContentDef
            {
                Id = ChassisHoverId,
                Category = MechanicalContentCategory.Chassis,
                DisplayName = GameText.Get("chassis.demo.hover_repair"),
                Description = GameText.Get("chassis.demo.hover_chassis_with_a"),
                Source = MechanicalContentSource.BaseBlueprint,
                SourceDetail = "基础蓝图库；解析台（AnalysisBench）转为 Operational 后可在装配站生产（DEMO-CONTENT-LOCK.md §3）。",
                Slot = "底盘",
                ScrapCost = 30,
                Load = 6,
                ValuesSummary = GameText.Get("chassis.demo.hp_80_bandwidth_1"),
                AiPermission = MechanicalContentAiPermission.PlayerAndAllyAi,
                IconId = "icon_chassis_hover",
                ModelId = "primitive:capsule",
                ActionId = "MachineRegistry.SpawnMachine(chassisId: ChassisCatalog.ChassisHoverId) — 已用 execute_code 真实调用验证登记/HP/货位；生产队列待 ER4-FAC-01",
                VfxId = "vfx_hover_placeholder",
                SfxId = "sfx_move_hover",
                PreviewId = "preview_chassis_hover",
                SaveCompatible = true,
                LockedHintText = GameText.Get("chassis.demo.repair_and_power_the"),
                SilhouetteNote = "悬浮：离地间隙+外倾裙板剪影（占位阶段几何体与其它底盘相同，登记 DEBT）。",
                LegacyFacadeId = null,
                DebtId = "DEBT-ER4CONTENT01-02",
            },
        };

        private static Dictionary<string, MechanicalContentDef> _merged;
        private static GameLanguage _mergedLanguage;
        private static int _mergedTextRevision = -1;
        private static int _buildCount;

        /// <summary>所有已开放底盘（优先来自 fg.TbChassis reserved=0；按语言缓存）。</summary>
        public static IReadOnlyDictionary<string, MechanicalContentDef> All
        {
            get
            {
                EnsureBuilt();
                return _merged;
            }
        }

        public static int Revision
        {
            get
            {
                EnsureBuilt();
                return _buildCount;
            }
        }

        public static bool TryGet(string id, out MechanicalContentDef def)
        {
            if (string.IsNullOrEmpty(id))
            {
                def = null;
                return false;
            }
            EnsureBuilt();
            return _merged.TryGetValue(id, out def);
        }

        private static void EnsureBuilt()
        {
            GameLanguage lang = GameText.Language;
            int textRev = GameText.Revision;
            if (_merged != null && _mergedLanguage == lang && _mergedTextRevision == textRev)
            {
                return;
            }
            Dictionary<string, MechanicalContentDef> fallback = DemoDefs();
            fallback[ChassisFixedId] = new MechanicalContentDef
            {
                Id = ChassisFixedId,
                Category = MechanicalContentCategory.Chassis,
                DisplayName = GameText.Get("chassis.fixed.name"),
                Description = GameText.Get("chassis.fixed.desc"),
                Source = MechanicalContentSource.BaseBlueprint,
                SourceDetail = GameText.Get("chassis.fixed.locked"),
                Slot = "底盘",
                ScrapCost = 0,
                Load = 6,
                ValuesSummary = GameText.Get("chassis.fixed.desc"),
                AiPermission = MechanicalContentAiPermission.PlayerAndAllyAi,
                IconId = "icon_chassis_fixed",
                ModelId = "primitive:capsule",
                ActionId = "CarrierReadings.CanMount（固定底盘兼容表 fg.TbCombatComponent.turret）；炮塔放置 / 施工 / 目标模式 / 补给 = Defense.TurretService（FG6-DEF-01）",
                VfxId = "vfx_none_placeholder",
                SfxId = "sfx_move_track",
                PreviewId = "preview_chassis_fixed",
                SaveCompatible = true,
                LockedHintText = GameText.Get("chassis.fixed.locked"),
                SilhouetteNote = "炮塔基座（占位：炮塔座方块 + 炮口，美术阶段换正式模型，DEBT-FG6DEF01-01）。",
                LegacyFacadeId = null,
                DebtId = "DEBT-FG6DEF01-01",
            };

            GameConfig.fg.TbChassis tb = Table();
            Dictionary<string, MechanicalContentDef> merged;
            if (tb != null && tb.DataList != null && tb.DataList.Count > 0)
            {
                merged = new Dictionary<string, MechanicalContentDef>(StringComparer.Ordinal);
                foreach (GameConfig.fg.Chassis row in tb.DataList)
                {
                    if (row == null || row.Reserved != 0)
                    {
                        continue;
                    }
                    if (fallback.TryGetValue(row.Id, out MechanicalContentDef fb))
                    {
                        fb.DisplayName = GameText.Get(row.NameKey);
                        fb.Description = GameText.Get(row.DescKey);
                        fb.LockedHintText = GameText.Get(row.LockedHintKey);
                        fb.ScrapCost = row.ScrapCost;
                        fb.Load = row.CircuitLoad;
                        fb.IconId = row.IconId;
                        fb.SfxId = row.SfxMove;
                        merged[row.Id] = fb;
                    }
                    else
                    {
                        merged[row.Id] = new MechanicalContentDef
                        {
                            Id = row.Id,
                            Category = MechanicalContentCategory.Chassis,
                            DisplayName = GameText.Get(row.NameKey),
                            Description = GameText.Get(row.DescKey),
                            Source = MechanicalContentSource.BaseBlueprint,
                            SourceDetail = GameText.Get(row.LockedHintKey),
                            Slot = "底盘",
                            ScrapCost = row.ScrapCost,
                            Load = row.CircuitLoad,
                            ValuesSummary = GameText.Get(row.DescKey),
                            AiPermission = MechanicalContentAiPermission.PlayerAndAllyAi,
                            IconId = row.IconId,
                            ModelId = "primitive:capsule",
                            ActionId = "fg.TbChassis",
                            VfxId = row.NavClass == "amphibious" ? "vfx_hover_placeholder" : "vfx_none_placeholder",
                            SfxId = row.SfxMove,
                            PreviewId = "preview_" + row.Id,
                            SaveCompatible = true,
                            LockedHintText = GameText.Get(row.LockedHintKey),
                        };
                    }
                }
            }
            else
            {
                merged = fallback;
            }
            _merged = merged;
            _mergedLanguage = lang;
            _mergedTextRevision = textRev;
            _buildCount++;
        }

        /// <summary>把 <see cref="MachineRecord.ChassisId"/> 实际取值（erc_001/002/003/chassis_*）
        /// 翻译成本类的底盘内容 ID。</summary>
        public static string ResolveArchetype(string machineChassisId)
        {
            switch (machineChassisId)
            {
                case HomeValleyLayout.Erc001ChassisId:
                case HomeValleyLayout.Erc002ChassisId:
                case ChassisWheelId:
                    return ChassisWheelId;
                case HomeValleyLayout.Erc003ChassisId:
                case ChassisTrackId:
                    return ChassisTrackId;
                case ChassisHoverId:
                    return ChassisHoverId;
                case ChassisFixedId:
                    return ChassisFixedId;
                case ChassisLeggedId:
                    return ChassisLeggedId;
                case ChassisAirId:
                    return ChassisAirId;
                case ChassisColossusId:
                    return ChassisColossusId;
                case ChassisBurrowId:
                    return ChassisBurrowId;
                case ChassisHullId:
                    return ChassisHullId;
                default:
                    return null; // erc_rescue 等系统占位机不是玩家可见内容目录条目，返回 null 由调用方决定回退文案。
            }
        }
    }
}
