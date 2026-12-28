// PL-ART-02 / PL-INF-05 → production/design/presentation-track/handoff/PL-ART-02.md
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace GameLogic.EditorTools
{
    /// <summary>子组 2B（PL-ART-02 3 金样资产 + PL-INF-05 资产导入校验器）自检段。</summary>
    public static class Group2BValidate
    {
        private static readonly string[] GoldPrefabs =
        {
            "Assets/GameRes/Raw/Actor/Machine/mch_player_wheeled_base/mch_player_wheeled_base.prefab",
            "Assets/GameRes/Raw/Actor/Building/bld_player_basic_generator_base/bld_player_basic_generator_base.prefab",
            "Assets/GameRes/Raw/Actor/Enemy/enm_silent_scout_base/enm_silent_scout_base.prefab",
        };

        private static void Expect(bool ok, string what) => PresentationValidate.Expect(ok, what);

        public static void ArtGold()
        {
            int loaded = 0;
            foreach (string p in GoldPrefabs)
            {
                GameObject go = AssetDatabase.LoadAssetAtPath<GameObject>(p);
                if (go != null) loaded++;
            }
            Expect(loaded == 3, $"3 个正式代表金样 Prefab 均已入库且可加载（{loaded}/3）");
        }

        public static void AssetValidatorGolden()
        {
            int hardFail = 0;
            foreach (string p in GoldPrefabs)
            {
                GameObject go = AssetDatabase.LoadAssetAtPath<GameObject>(p);
                List<string> issues = PresentationAssetValidator.ValidateGameObject(go);
                bool hasFatal = issues.Exists(s => s == "ASSET_HAS_SKINNED_MESH" || s == "ASSET_HAS_ANIMATOR" || s == "ASSET_HAS_COLLIDER" || s.StartsWith("NODE_DUP_SUFFIX"));
                if (hasFatal) hardFail++;
                PresentationValidate.Line($"  · {System.IO.Path.GetFileNameWithoutExtension(p)}: issues={issues.Count}");
            }
            Expect(hardFail == 0, $"3 个真实金样资产通过硬红灯校验（零骨骼/零碰撞/零 .001；fatal={hardFail}）");
        }

        public static void AssetValidatorNegative()
        {
            var root = new GameObject("neg_test_root");
            try
            {
                var dup = new GameObject("p_part.001");
                dup.transform.SetParent(root.transform, false);
                root.AddComponent<BoxCollider>();
                root.AddComponent<Animator>();

                List<string> issues = PresentationAssetValidator.ValidateGameObject(root);
                bool caughtDup = issues.Exists(s => s.StartsWith("NODE_DUP_SUFFIX:"));
                bool caughtCol = issues.Contains("ASSET_HAS_COLLIDER");
                bool caughtAnim = issues.Contains("ASSET_HAS_ANIMATOR");
                Expect(caughtDup && caughtCol && caughtAnim,
                    $"负向违规样本精确检出（.001={caughtDup}, Collider={caughtCol}, Animator={caughtAnim}）");
            }
            finally
            {
                Object.DestroyImmediate(root);
            }
        }
    }
}
