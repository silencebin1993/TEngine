using System;
using System.Collections.Generic;
using BinGames.Presentation;
using Cysharp.Threading.Tasks;
using GameLogic.Campaign;
using UnityEngine;

namespace GameLogic.View.Presentation.Art
{
    /// <summary>
    /// 冻结的公共静态接缝入口（PL-ART-01）。
    /// 所有入口首行严格检查 IsEnabled（要求 pl.host 与 pl.art 同时开启）；开关关时零分配、零写入、不改层级。
    /// </summary>
    public static class PresentationArt
    {
        public const string TurretLightAssetId = "tur_player_light_base";
        public const string TurretHeavyAssetId = "tur_player_heavy_base";

        private static readonly Dictionary<string, Texture2D> GroundScarCache =
            new Dictionary<string, Texture2D>(3, StringComparer.Ordinal);
        private static readonly HashSet<string> GroundScarInFlight =
            new HashSet<string>(3, StringComparer.Ordinal);
        private static int _groundScarGeneration = 1;

        /// <summary>战痕贴图缓存每次完成加载或清空时递增（供 GroundScarVisuals O(1) 零 GC 判定是否需要重同步）。</summary>
        public static int GroundScarTextureVersion { get; private set; }

        public static bool IsEnabled =>
            PresentationFeatureRegistry.IsOn(PresentationFeatureRegistry.HostId)
            && PresentationFeatureRegistry.IsOn(PresentationFeatureRegistry.ArtId);

        public static string ResolveBuildingContentId(BuildingRecord building, CampaignState state = null)
        {
            if (building == null || string.IsNullOrEmpty(building.BuildingTypeId))
            {
                return string.Empty;
            }

            if (string.Equals(building.BuildingTypeId, GameLogic.Campaign.Endgame.MegastructureService.TypeId, StringComparison.Ordinal))
            {
                CampaignState s = state ?? CampaignSession.Current;
                if (GameLogic.Campaign.Endgame.MegastructureService.AllDone(s))
                {
                    return "mega_stage_ignition";
                }
                GameLogic.Campaign.Endgame.MegaStageDef stage = GameLogic.Campaign.Endgame.MegastructureService.Current(s);
                if (stage != null && !string.IsNullOrEmpty(stage.Id))
                {
                    return "mega_stage_" + stage.Id;
                }
                return GameLogic.Campaign.Endgame.MegastructureService.TypeId;
            }

            return building.BuildingTypeId;
        }

        public static void DressBuilding(GameObject hitbox, BuildingRecord building)
        {
            if (!IsEnabled) return;
            if (hitbox == null || building == null) return;

            ArtViewFactory.DressAsync(
                hitbox,
                "building",
                ResolveBuildingContentId(building),
                ArtAnchorLayout.BuildingCube).Forget();
        }

        public static void DressMachine(GameObject hitbox, MachineRecord machine)
        {
            if (!IsEnabled) return;
            if (hitbox == null || machine == null) return;

            ArtViewFactory.ResolveMachineLoadout(
                machine,
                out string weaponContentId,
                out string structureContentId,
                out string utilityContentId);

            ArtViewFactory.DressAsync(
                hitbox,
                "machine",
                machine.ChassisId,
                ArtAnchorLayout.UnitCapsule,
                weaponContentId,
                structureContentId,
                utilityContentId).Forget();
        }

        public static void DressEnemy(GameObject hitbox, string enemyTypeId)
        {
            if (!IsEnabled) return;
            if (hitbox == null) return;

            ArtViewFactory.DressAsync(
                hitbox,
                "enemy",
                enemyTypeId,
                ArtAnchorLayout.UnitCapsule).Forget();
        }

        public static void DressTurret(GameObject headRoot, string buildingId, string weaponContentId, bool isHeavy)
        {
            if (!IsEnabled) return;
            if (headRoot == null) return;

            if (string.IsNullOrEmpty(weaponContentId))
            {
                // 空武器槽：卸载旧武器并隐藏占位炮头，绝不叠加第二个炮塔底座
                ArtViewFactory.Undress(headRoot);
                Renderer[] renderers = headRoot.GetComponentsInChildren<Renderer>(true);
                for (int i = 0; i < renderers.Length; i++)
                {
                    if (renderers[i] != null && renderers[i].enabled)
                    {
                        renderers[i].enabled = false;
                    }
                }
                return;
            }

            // 地面建筑已绘制固定底座（轻 0.62m / 重 0.84m），炮塔头直接以武器 Prefab 为主体并下移贴合底座顶面
            float anchorYOffset = (isHeavy ? 0.82f : 0.60f) - 1.7f;
            ArtViewFactory.DressAsync(
                headRoot,
                "turret",
                weaponContentId,
                ArtAnchorLayout.TurretHead,
                anchorYOffset: anchorYOffset).Forget();
        }

        public static void DressProp(GameObject hitbox, string propContentId, ArtAnchorLayout layout = ArtAnchorLayout.BuildingCube, float visualScale = 1f, float visualYawDeg = 0f)
        {
            if (!IsEnabled) return;
            if (hitbox == null || string.IsNullOrEmpty(propContentId)) return;

            ArtViewFactory.DressAsync(
                hitbox,
                "env",
                propContentId,
                layout,
                visualScale: visualScale,
                visualYawDeg: visualYawDeg).Forget();
        }

        public static void DressBuildSite(GameObject hitbox, float width, float depth)
        {
            if (!IsEnabled) return;
            if (hitbox == null) return;

            ArtViewFactory.DressBuildSiteVisual(hitbox, width, depth);
        }

        public static void DressItem(GameObject hitbox, string itemContentId)
        {
            if (!IsEnabled) return;
            if (hitbox == null || string.IsNullOrEmpty(itemContentId)) return;

            ArtViewFactory.DressAsync(
                hitbox,
                "item",
                itemContentId,
                ArtAnchorLayout.BuildingCube).Forget();
        }

        public static void Undress(GameObject hitbox)
        {
            if (hitbox == null) return;
            // 即使运行期先开后关 pl.art / pl.host，只要先前为该命中盒装配过正式资产，仍须成对释放句柄与还原渲染器
            if (!IsEnabled && !ArtViewFactory.HasAnyRecord(hitbox)) return;

            ArtViewFactory.Undress(hitbox);
        }

        /// <summary>供 RefreshBuildingVisual 等热轮询守卫使用：该命中盒当前是否已有激活的正式美术表现。</summary>
        public static bool HasActiveVisual(GameObject hitbox)
        {
            if (!IsEnabled) return false;
            return ArtViewFactory.HasActiveVisual(hitbox);
        }

        /// <summary>
        /// 获取战痕无缝地面贴图（仅接收 "glazed" / "frozen" / "meltpit"）。
        /// 缓存命中同步返回，首次未命中异步加载后缓存供下帧使用；开关关闭时零分配直接返回 null。
        /// </summary>
        public static Texture2D TryGetGroundScarTexture(string scarKind)
        {
            if (!IsEnabled) return null;

            string location = ResolveGroundScarLocation(scarKind);
            if (location == null) return null;

            if (GroundScarCache.TryGetValue(location, out Texture2D cached))
            {
                return cached;
            }

            if (GroundScarInFlight.Add(location))
            {
                LoadGroundScarInternalAsync(location, _groundScarGeneration).Forget();
            }

            return null;
        }

        /// <summary>供编辑器自检与离屏拍图显式等待战痕贴图加载完成。</summary>
        public static async UniTask<Texture2D> PreloadGroundScarTextureAsync(string scarKind)
        {
            if (!IsEnabled) return null;

            string location = ResolveGroundScarLocation(scarKind);
            if (location == null) return null;

            if (GroundScarCache.TryGetValue(location, out Texture2D cached) && cached != null)
            {
                return cached;
            }

            return await LoadGroundScarInternalAsync(location, _groundScarGeneration);
        }

        public static void ReleaseGroundScarTextures()
        {
            _groundScarGeneration++;
            IArtAssetSource source = ArtViewFactory.ActiveSource;
            foreach (Texture2D tex in GroundScarCache.Values)
            {
                if (tex != null)
                {
                    source.Release(tex);
                }
            }

            GroundScarCache.Clear();
            GroundScarInFlight.Clear();
            GroundScarTextureVersion++;
        }

        private static string ResolveGroundScarLocation(string scarKind)
        {
            switch (scarKind)
            {
                case "glazed":
                    return "env_ground_glazed_texture";
                case "frozen":
                    return "env_ground_frozen_texture";
                case "meltpit":
                    return "env_ground_meltpit_texture";
                default:
                    return null;
            }
        }

        private static async UniTask<Texture2D> LoadGroundScarInternalAsync(string location, int generation)
        {
            IArtAssetSource source = ArtViewFactory.ActiveSource;
            Texture2D tex = null;
            try
            {
                tex = await source.LoadTextureAsync(location);
            }
            catch (Exception)
            {
                tex = null;
            }
            finally
            {
                if (generation == _groundScarGeneration)
                {
                    GroundScarInFlight.Remove(location);
                }
            }

            if (tex == null)
            {
                return null;
            }

            if (generation != _groundScarGeneration || !IsEnabled)
            {
                source.Release(tex);
                return null;
            }

            if (GroundScarCache.TryGetValue(location, out Texture2D existing) && existing != null)
            {
                source.Release(tex);
                return existing;
            }

            GroundScarCache[location] = tex;
            GroundScarTextureVersion++;
            return tex;
        }
    }
}
