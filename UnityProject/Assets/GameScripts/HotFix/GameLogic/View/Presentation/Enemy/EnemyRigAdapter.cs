// PL-VEH-08 → production/design/presentation-track/handoff/PL-VEH-08.md
using BinGames.Presentation;
using GameLogic.Campaign.Content;
using UnityEngine;

namespace GameLogic.View.Presentation
{
    /// <summary>
    /// PL-VEH-08 敌方 GameObject 剪影接缝适配：挂载 PlaceholderSilhouette.PlEnemyOverride（S-34），
    /// 让 oc_* 与 fleet_* 敌人与实例化路径共用 FormLibrary 专形而非落回铸造通用方块。
    /// </summary>
    public static class EnemyRigAdapter
    {
        public const string PartsName = PlaceholderSilhouette.PartsName;

        public static void Attach()
        {
            PlaceholderSilhouette.PlEnemyOverride = TryApplyEnemyForm;
        }

        public static void Detach()
        {
            PlaceholderSilhouette.PlEnemyOverride = null;
        }

        public static bool IsAttached => PlaceholderSilhouette.PlEnemyOverride != null;

        private static bool TryApplyEnemyForm(GameObject hitbox, Renderer hitboxRenderer, string enemyTypeId)
        {
            if (hitbox == null || hitboxRenderer == null || string.IsNullOrEmpty(enemyTypeId))
            {
                return false;
            }
            string silhouette = EnemyDefs.TryGet(enemyTypeId, out GameConfig.fg.MechEnemy row) ? row.Silhouette : enemyTypeId;
            if (string.IsNullOrEmpty(silhouette))
            {
                return false;
            }
            // 仅接管原版缺失专形的 oc_* 与 fleet_*，其余保留原剪影路径或按需覆盖
            if (!silhouette.StartsWith("oc_", System.StringComparison.Ordinal)
                && !silhouette.StartsWith("fleet_", System.StringComparison.Ordinal))
            {
                return false;
            }

            Transform existing = hitbox.transform.Find(PartsName);
            if (existing != null)
            {
                Object.DestroyImmediate(existing.gameObject);
            }
            hitboxRenderer.enabled = false;

            var partsGo = new GameObject(PartsName);
            partsGo.transform.SetParent(hitbox.transform, false);
            partsGo.transform.localPosition = Vector3.zero;
            partsGo.transform.localRotation = Quaternion.identity;
            partsGo.transform.localScale = Vector3.one;

            string formKey = EnemyRigSystem.ResolveFormKey(silhouette);
            Mesh mesh = FormLibrary.GetMesh(formKey);
            var mf = partsGo.AddComponent<MeshFilter>();
            mf.sharedMesh = mesh;
            var mr = partsGo.AddComponent<MeshRenderer>();
            mr.sharedMaterial = hitboxRenderer.sharedMaterial;
            return true;
        }
    }
}
