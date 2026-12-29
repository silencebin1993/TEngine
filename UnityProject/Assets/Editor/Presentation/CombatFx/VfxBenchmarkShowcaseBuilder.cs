using System;
using System.Collections.Generic;
using System.IO;
using BinGames.Presentation;
using BinGames.PresentationLab;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using UnityEngine.SceneManagement;

namespace BinGames.Editor.Presentation.CombatFx
{
    /// <summary>
    /// 一键新建并保存「特效多向光照验收场景」，自动复刻 main.unity 暖金落日斜光 + 冷暗玄武岩环境光 +
    /// ACES 色调映射 + 泛光后处理，摆放真实冷雾瓷白玩家机甲与铸造/静默敌方靶机，
    /// 并将正式标杆特效预制体与材质直接序列化绑定至 VfxBenchmarkShowcaseController。
    /// </summary>
    public static class VfxBenchmarkShowcaseBuilder
    {
        public const string ScenePath = "Assets/PresentationLab/Scenes/VfxBenchmarkShowcase.unity";
        private const string AssetDir = "Assets/PresentationLab/Scenes/VfxBenchmarkShowcase";
        private const string VolumeProfilePath = AssetDir + "/VfxShowcaseVolumeProfile.asset";
        private const string GroundMatPath = AssetDir + "/VfxShowcaseGround.mat";
        private const string GroundScarMatPath = AssetDir + "/VfxShowcaseGroundScar.mat";
        private const string RockMatPath = AssetDir + "/VfxShowcaseRock.mat";

        private const string GroundAlbedoPath = "Assets/GameRes/Raw/Scenes/Environment/Textures/env_ground_buildable_texture.png";
        private const string CliffAlbedoPath = "Assets/GameRes/Raw/Scenes/Environment/Textures/env_ground_cliff_texture.png";
        private const string GroundScarTexPath = "Assets/GameRes/Raw/Scenes/Environment/Textures/env_ground_scorched.png";
        private const string PerimeterBoulderPath = "Assets/GameRes/Raw/Terrain/Planets/earth/Cliffs/env_earth_cliff_boulder_01.fbx";

        private const string EffectsRoot = "Assets/GameRes/Raw/Effects";
        private const string BenchmarkMatRoot = EffectsRoot + "/Materials/Benchmark";
        private const string MeshesRoot = EffectsRoot + "/Meshes";
        private const string SixWayTexRoot = EffectsRoot + "/Textures/SixWay";

        private const string PlayerTrackedPrefab = "Assets/GameRes/Raw/Actor/Machine/mch_player_tracked_base/mch_player_tracked_base.prefab";
        private const string PlayerWheeledPrefab = "Assets/GameRes/Raw/Actor/Machine/mch_player_wheeled_base/mch_player_wheeled_base.prefab";
        private const string TurretHeavyCannonPrefab = "Assets/GameRes/Raw/Actor/Machine/Components/mch_player_heavy_cannon_base/mch_player_heavy_cannon_base.prefab";
        private const string TurretRepeaterPrefab = "Assets/GameRes/Raw/Actor/Machine/Components/mch_player_repeater_base/mch_player_repeater_base.prefab";
        private const string TurretCuttingBeamPrefab = "Assets/GameRes/Raw/Actor/Machine/Components/mch_player_cutting_beam_base/mch_player_cutting_beam_base.prefab";

        private const string EnemyFoundrySiegePrefab = "Assets/GameRes/Raw/Actor/Enemy/enm_foundry_siege_elite_base/enm_foundry_siege_elite_base.prefab";
        private const string EnemyFoundryStepCannonPrefab = "Assets/GameRes/Raw/Actor/Enemy/enm_foundry_step_cannon_base/enm_foundry_step_cannon_base.prefab";
        private const string EnemySilentHunterPrefab = "Assets/GameRes/Raw/Actor/Enemy/enm_silent_echo_hunter_base/enm_silent_echo_hunter_base.prefab";

        [MenuItem("BinGames/功能美术/特效管线/重建并打开特效多向光照验收场景")]
        public static void BuildAndOpen()
        {
            EnsureAssetFolder();

            Scene scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            ConfigureRenderSettings();

            Light sunLight = CreateMainSunLight();
            Camera mainCam = CreateMainCamera();
            CreateGlobalPostProcessVolume();
            Transform ground = CreateWastelandGround();
            CreatePerimeterBoulders();

            var controllerGo = new GameObject("VfxBenchmarkShowcaseController");
            var controller = controllerGo.AddComponent<VfxBenchmarkShowcaseController>();
            controller.ShowcaseCamera = mainCam;
            controller.SunLight = sunLight;
            controller.GroundPlane = ground;

            // 摆放真实对照单位（左侧玩家冷雾瓷白机甲，右侧铸造与静默敌方靶机）
            Transform unitsRoot = new GameObject("ShowcaseUnits").transform;
            var playerList = new List<Transform>();
            var enemyList = new List<Transform>();
            var muzzleList = new List<Transform>();
            var hitList = new List<Transform>();

            // 玩家 1：前排近爆点冷雾瓷白履带重炮（直观观察爆炸火光在冷雾白装甲上的暖橙反光）
            Transform p1 = SpawnUnitWithTurret(
                "Player_Tracked_HeavyCannon_Front",
                PlayerTrackedPrefab,
                TurretHeavyCannonPrefab,
                new Vector3(-2.6f, 0f, -2.9f),
                Quaternion.Euler(0f, 18f, 0f),
                unitsRoot,
                out Transform p1Muzzle);
            if (p1 != null) playerList.Add(p1);
            if (p1Muzzle != null) muzzleList.Add(p1Muzzle);

            // 玩家 2：左翼履带连射机
            Transform p2 = SpawnUnitWithTurret(
                "Player_Tracked_Repeater",
                PlayerTrackedPrefab,
                TurretRepeaterPrefab,
                new Vector3(-7.6f, 0f, 2.2f),
                Quaternion.Euler(0f, -8f, 0f),
                unitsRoot,
                out Transform p2Muzzle);
            if (p2 != null) playerList.Add(p2);
            if (p2Muzzle != null) muzzleList.Add(p2Muzzle);

            // 玩家 3：中后轮式切割束机
            Transform p3 = SpawnUnitWithTurret(
                "Player_Wheeled_CuttingBeam",
                PlayerWheeledPrefab,
                TurretCuttingBeamPrefab,
                new Vector3(-9.2f, 0f, -0.4f),
                Quaternion.Euler(0f, 4f, 0f),
                unitsRoot,
                out Transform p3Muzzle);
            if (p3 != null) playerList.Add(p3);
            if (p3Muzzle != null) muzzleList.Add(p3Muzzle);

            // 敌方 1：铸造重甲攻城精英
            Transform e1 = SpawnUnit(
                "Enemy_Foundry_SiegeElite",
                EnemyFoundrySiegePrefab,
                new Vector3(6.4f, 0f, -2.4f),
                Quaternion.Euler(0f, 170f, 0f),
                unitsRoot,
                out Transform e1Hit);
            if (e1 != null) enemyList.Add(e1);
            if (e1Hit != null) hitList.Add(e1Hit);

            // 敌方 2：铸造步进重炮
            Transform e2 = SpawnUnit(
                "Enemy_Foundry_StepCannon",
                EnemyFoundryStepCannonPrefab,
                new Vector3(7.8f, 0f, 2.1f),
                Quaternion.Euler(0f, -168f, 0f),
                unitsRoot,
                out Transform e2Hit);
            if (e2 != null) enemyList.Add(e2);
            if (e2Hit != null) hitList.Add(e2Hit);

            // 敌方 3：静默回声猎手
            Transform e3 = SpawnUnit(
                "Enemy_Silent_EchoHunter",
                EnemySilentHunterPrefab,
                new Vector3(4.3f, 0f, 3.3f),
                Quaternion.Euler(0f, -152f, 0f),
                unitsRoot,
                out Transform e3Hit);
            if (e3 != null) enemyList.Add(e3);
            if (e3Hit != null) hitList.Add(e3Hit);

            controller.PlayerUnits = playerList.ToArray();
            controller.EnemyUnits = enemyList.ToArray();
            controller.PlayerMuzzlePoints = muzzleList.ToArray();
            controller.EnemyHitPoints = hitList.ToArray();

            // 绑定正式标杆特效预制体
            var missing = new List<string>();
            controller.PrefabCarrierProjectile = LoadRequired<GameObject>($"{EffectsRoot}/vfx_carrier_projectile/vfx_carrier_projectile.prefab", missing);
            controller.PrefabAttackMuzzle = LoadRequired<GameObject>($"{EffectsRoot}/vfx_attack_muzzle/vfx_attack_muzzle.prefab", missing);
            controller.PrefabAttackHit = LoadRequired<GameObject>($"{EffectsRoot}/vfx_attack_hit/vfx_attack_hit.prefab", missing);
            controller.PrefabCarrierHeavy = LoadRequired<GameObject>($"{EffectsRoot}/vfx_carrier_heavy/vfx_carrier_heavy.prefab", missing);
            controller.PrefabAttackExplosion = LoadRequired<GameObject>($"{EffectsRoot}/vfx_attack_explosion/vfx_attack_explosion.prefab", missing);
            controller.PrefabWarningGround = LoadRequired<GameObject>($"{EffectsRoot}/vfx_warning_ground/vfx_warning_ground.prefab", missing);
            controller.PrefabReactionFuelBlast = LoadRequired<GameObject>($"{EffectsRoot}/vfx_reaction_fuel_blast/vfx_reaction_fuel_blast.prefab", missing);
            controller.PrefabReactionDeflagrate = LoadRequired<GameObject>($"{EffectsRoot}/vfx_reaction_deflagrate/vfx_reaction_deflagrate.prefab", missing);
            controller.PrefabReactionShortCircuit = LoadRequired<GameObject>($"{EffectsRoot}/vfx_reaction_short_circuit/vfx_reaction_short_circuit.prefab", missing);
            controller.PrefabCarrierBeam = AssetDatabase.LoadAssetAtPath<GameObject>($"{EffectsRoot}/vfx_carrier_beam/vfx_carrier_beam.prefab");

            // 绑定直绘低模与标准化材质
            controller.TracerMesh = LoadFirstMesh($"{MeshesRoot}/vfx_mesh_tracer_bolt.fbx", missing);
            controller.TracerCyanMaterial = LoadOptional<Material>($"{BenchmarkMatRoot}/m_vfx_tracer_cyan.mat", missing);
            controller.TracerFoundryMaterial = LoadOptional<Material>($"{BenchmarkMatRoot}/m_vfx_tracer_foundry.mat", missing);
            controller.BeamCyanMaterial = LoadOptional<Material>($"{BenchmarkMatRoot}/m_vfx_beam_cyan.mat", missing);
            controller.ArcYellowMaterial = LoadOptional<Material>($"{BenchmarkMatRoot}/m_vfx_arc_yellow.mat", missing);
            controller.WarningDecalMaterial = LoadOptional<Material>($"{BenchmarkMatRoot}/m_vfx_warning_ground.mat", missing);
            controller.OilSlickMaterial = LoadOptional<Material>($"{BenchmarkMatRoot}/m_vfx_oil_slick.mat", missing);
            controller.BeamFlareCyanMaterial = LoadOptional<Material>($"{BenchmarkMatRoot}/m_vfx_beam_flare_cyan.mat", missing);
            controller.MoltenSpotMaterial = LoadOptional<Material>($"{BenchmarkMatRoot}/m_vfx_molten_spot.mat", missing);
            controller.MuzzleFlashPhysMaterial = LoadOptional<Material>($"{BenchmarkMatRoot}/m_vfx_muzzle_flash_phys.mat", missing);
            controller.DustShockwaveMaterial = LoadOptional<Material>($"{BenchmarkMatRoot}/m_vfx_dust_shockwave.mat", missing);
            controller.SmokeTrail6WayMaterial = LoadOptional<Material>($"{BenchmarkMatRoot}/m_vfx_smoke_trail_6way.mat", missing);
            controller.SparkHotMaterial = LoadOptional<Material>($"{BenchmarkMatRoot}/m_vfx_spark_hot.mat", missing);
            controller.SparkCyanMaterial = LoadOptional<Material>($"{BenchmarkMatRoot}/m_vfx_spark_cyan.mat", missing);
            controller.SparkElectricMaterial = LoadOptional<Material>($"{BenchmarkMatRoot}/m_vfx_spark_electric.mat", missing);
            controller.OilSlickMask = LoadOptional<Texture2D>($"{SixWayTexRoot}/vfx_oil_slick_mask.png", missing);

            controller.GroundScarTexture = AssetDatabase.LoadAssetAtPath<Texture2D>(GroundScarTexPath);
            controller.GroundScarMaterial = BuildOrUpdateGroundScarMaterial(controller.GroundScarTexture);

            EditorUtility.SetDirty(controller);
            AssetDatabase.SaveAssets();
            EditorSceneManager.SaveScene(scene, ScenePath);
            EditorSceneManager.OpenScene(ScenePath, OpenSceneMode.Single);

            Debug.Log(
                $"[VfxBenchmarkShowcaseBuilder] 已重建并打开场景：{ScenePath}\n" +
                $"玩家对照单位={playerList.Count}，敌方对照单位={enemyList.Count}，缺省资源数={missing.Count}" +
                (missing.Count > 0 ? $"\n缺失清单（待烘培/预制体生成后可再次重建）：\n - {string.Join("\n - ", missing)}" : string.Empty));
        }

        private static void EnsureAssetFolder()
        {
            if (!AssetDatabase.IsValidFolder("Assets/PresentationLab/Scenes"))
            {
                AssetDatabase.CreateFolder("Assets/PresentationLab", "Scenes");
            }
            if (!AssetDatabase.IsValidFolder(AssetDir))
            {
                AssetDatabase.CreateFolder("Assets/PresentationLab/Scenes", "VfxBenchmarkShowcase");
            }
        }

        private static void ConfigureRenderSettings()
        {
            // 复刻 Assets/Scenes/main.unity 的冷暗玄武岩三色环境光基调
            RenderSettings.ambientMode = AmbientMode.Trilight;
            RenderSettings.ambientSkyColor = new Color(0.427f, 0.490f, 0.549f);
            RenderSettings.ambientEquatorColor = new Color(0.478f, 0.416f, 0.337f);
            RenderSettings.ambientGroundColor = new Color(0.220f, 0.184f, 0.153f);
            RenderSettings.ambientIntensity = 1.0f;
            RenderSettings.fog = true;
            RenderSettings.fogMode = FogMode.Linear;
            RenderSettings.fogColor = new Color(0.19f, 0.20f, 0.22f);
            RenderSettings.fogStartDistance = 42f;
            RenderSettings.fogEndDistance = 125f;
        }

        private static Light CreateMainSunLight()
        {
            var go = new GameObject("MainSunLight");
            var light = go.AddComponent<Light>();
            light.type = LightType.Directional;
            light.color = new Color(1.0f, 0.847f, 0.659f);
            light.intensity = 1.6f;
            light.shadows = LightShadows.Soft;
            light.shadowStrength = 0.88f;
            light.shadowBias = 0.03f;
            light.shadowNormalBias = 0.25f;
            go.transform.rotation = Quaternion.Euler(33f, 136f, 0f);
            RenderSettings.sun = light;
            return light;
        }

        private static Camera CreateMainCamera()
        {
            var go = new GameObject("Main Camera");
            go.tag = "MainCamera";
            var cam = go.AddComponent<Camera>();
            cam.clearFlags = CameraClearFlags.SolidColor;
            cam.backgroundColor = new Color(0.11f, 0.13f, 0.16f, 1f);
            cam.fieldOfView = 42f;
            cam.nearClipPlane = 0.2f;
            cam.farClipPlane = 220f;
            cam.allowHDR = true;

            var urpData = go.AddComponent<UniversalAdditionalCameraData>();
            urpData.renderPostProcessing = true;
            urpData.antialiasing = AntialiasingMode.FastApproximateAntialiasing;

            Quaternion rot = Quaternion.Euler(55f, 0f, 0f);
            go.transform.position = new Vector3(-0.4f, 0.8f, 0.0f) + rot * (Vector3.back * 21.5f);
            go.transform.rotation = rot;
            go.AddComponent<AudioListener>();
            return cam;
        }

        private static void CreateGlobalPostProcessVolume()
        {
            VolumeProfile profile = AssetDatabase.LoadAssetAtPath<VolumeProfile>(VolumeProfilePath);
            if (profile == null)
            {
                profile = ScriptableObject.CreateInstance<VolumeProfile>();
                AssetDatabase.CreateAsset(profile, VolumeProfilePath);
            }

            if (!profile.TryGet(out Tonemapping tonemapping))
            {
                tonemapping = profile.Add<Tonemapping>(true);
            }
            tonemapping.mode.Override(TonemappingMode.ACES);

            if (!profile.TryGet(out Bloom bloom))
            {
                bloom = profile.Add<Bloom>(true);
            }
            bloom.threshold.Override(1.0f);
            bloom.intensity.Override(0.6f);
            bloom.scatter.Override(0.65f);

            if (!profile.TryGet(out Vignette vignette))
            {
                vignette = profile.Add<Vignette>(true);
            }
            vignette.intensity.Override(0.2f);

            EditorUtility.SetDirty(profile);

            var go = new GameObject("GlobalPostProcessVolume");
            var volume = go.AddComponent<Volume>();
            volume.isGlobal = true;
            volume.priority = 1f;
            volume.sharedProfile = profile;
        }

        private static Transform CreateWastelandGround()
        {
            Material mat = AssetDatabase.LoadAssetAtPath<Material>(GroundMatPath);
            Shader litShader = Shader.Find("Universal Render Pipeline/Lit") ?? PresentationMaterials.FindShader(PresentationMaterialUse.Lit);
            if (mat == null)
            {
                mat = new Material(litShader) { name = "VfxShowcaseGround" };
                AssetDatabase.CreateAsset(mat, GroundMatPath);
            }
            else
            {
                mat.shader = litShader;
            }

            var albedo = AssetDatabase.LoadAssetAtPath<Texture2D>(GroundAlbedoPath);
            if (albedo != null)
            {
                mat.SetTexture("_BaseMap", albedo);
                mat.SetTextureScale("_BaseMap", new Vector2(18f, 18f));
            }
            else
            {
                Debug.LogWarning($"[VfxBenchmarkShowcaseBuilder] 未找到地面裂纹贴图：{GroundAlbedoPath}");
            }
            mat.SetTexture("_BumpMap", null);
            mat.DisableKeyword("_NORMALMAP");
            mat.SetColor("_BaseColor", new Color(0.58f, 0.55f, 0.51f, 1f));
            mat.SetFloat("_Metallic", 0f);
            mat.SetFloat("_Smoothness", 0.14f);
            EditorUtility.SetDirty(mat);

            GameObject ground = GameObject.CreatePrimitive(PrimitiveType.Plane);
            ground.name = "WastelandGround";
            ground.transform.position = Vector3.zero;
            ground.transform.localScale = new Vector3(12f, 1f, 12f); // 120m x 120m
            var mr = ground.GetComponent<MeshRenderer>();
            if (mr != null)
            {
                mr.sharedMaterial = mat;
                mr.receiveShadows = true;
                mr.shadowCastingMode = ShadowCastingMode.Off;
            }
            return ground.transform;
        }

        private static void CreatePerimeterBoulders()
        {
            var boulderAsset = AssetDatabase.LoadAssetAtPath<GameObject>(PerimeterBoulderPath);
            if (boulderAsset == null)
            {
                return;
            }
            Material rockMat = BuildOrUpdateRockMaterial();
            Transform root = new GameObject("PerimeterRocks").transform;
            var placements = new[]
            {
                (new Vector3(-13.5f, 0f, 10.5f), 25f, 1.35f),
                (new Vector3(  0.5f, 0f, 13.0f), 110f, 1.55f),
                (new Vector3( 13.5f, 0f,  9.5f), 215f, 1.40f),
            };
            for (int i = 0; i < placements.Length; i++)
            {
                var go = PrefabUtility.InstantiatePrefab(boulderAsset, root) as GameObject;
                if (go == null) continue;
                go.name = $"PerimeterBoulder_{i}";
                go.transform.position = placements[i].Item1;
                go.transform.rotation = Quaternion.Euler(0f, placements[i].Item2, 0f);
                go.transform.localScale = Vector3.one * placements[i].Item3;
                var renderers = go.GetComponentsInChildren<MeshRenderer>(true);
                for (int r = 0; r < renderers.Length; r++)
                {
                    renderers[r].sharedMaterial = rockMat;
                }
            }
        }

        private static Material BuildOrUpdateRockMaterial()
        {
            Shader litShader = Shader.Find("Universal Render Pipeline/Lit") ?? PresentationMaterials.FindShader(PresentationMaterialUse.Lit);
            Material mat = AssetDatabase.LoadAssetAtPath<Material>(RockMatPath);
            if (mat == null)
            {
                mat = new Material(litShader) { name = "VfxShowcaseRock" };
                AssetDatabase.CreateAsset(mat, RockMatPath);
            }
            else
            {
                mat.shader = litShader;
            }
            var cliffTex = AssetDatabase.LoadAssetAtPath<Texture2D>(CliffAlbedoPath)
                ?? AssetDatabase.LoadAssetAtPath<Texture2D>(GroundAlbedoPath);
            if (cliffTex != null)
            {
                mat.SetTexture("_BaseMap", cliffTex);
                mat.SetTextureScale("_BaseMap", new Vector2(3f, 3f));
            }
            mat.SetTexture("_BumpMap", null);
            mat.DisableKeyword("_NORMALMAP");
            mat.SetColor("_BaseColor", new Color(0.38f, 0.36f, 0.34f, 1f));
            mat.SetFloat("_Metallic", 0f);
            mat.SetFloat("_Smoothness", 0.12f);
            EditorUtility.SetDirty(mat);
            return mat;
        }

        private static Material BuildOrUpdateGroundScarMaterial(Texture2D scarTex)
        {
            Shader s = Shader.Find("BinGames/UrpGroundScarLit") ?? PresentationMaterials.FindGroundScarShader();
            Material mat = AssetDatabase.LoadAssetAtPath<Material>(GroundScarMatPath);
            if (mat == null)
            {
                mat = new Material(s) { name = "VfxShowcaseGroundScar" };
                AssetDatabase.CreateAsset(mat, GroundScarMatPath);
            }
            else
            {
                mat.shader = s;
            }
            if (scarTex != null)
            {
                mat.SetTexture("_BaseMap", scarTex);
            }
            mat.SetColor("_BaseColor", Color.white);
            EditorUtility.SetDirty(mat);
            return mat;
        }

        private static Transform SpawnUnitWithTurret(
            string name,
            string chassisPath,
            string turretPath,
            Vector3 pos,
            Quaternion rot,
            Transform parent,
            out Transform muzzlePoint)
        {
            muzzlePoint = null;
            Transform chassis = SpawnUnit(name, chassisPath, pos, rot, parent, out _);
            if (chassis == null)
            {
                return null;
            }

            Transform weaponSocket = FindChildRecursive(chassis, "skt_weapon");
            if (weaponSocket == null)
            {
                weaponSocket = chassis;
            }

            var turretAsset = AssetDatabase.LoadAssetAtPath<GameObject>(turretPath);
            if (turretAsset != null)
            {
                var turret = PrefabUtility.InstantiatePrefab(turretAsset, weaponSocket) as GameObject;
                if (turret != null)
                {
                    turret.name = Path.GetFileNameWithoutExtension(turretPath);
                    turret.transform.localPosition = Vector3.zero;
                    turret.transform.localRotation = Quaternion.identity;
                    turret.transform.localScale = Vector3.one;
                    muzzlePoint = FindChildRecursive(turret.transform, "skt_muzzle");
                }
            }

            if (muzzlePoint == null)
            {
                var fallback = new GameObject("skt_muzzle_fallback").transform;
                fallback.SetParent(chassis, false);
                fallback.localPosition = new Vector3(1.1f, 1.0f, 0f);
                muzzlePoint = fallback;
            }
            return chassis;
        }

        private static Transform SpawnUnit(
            string name,
            string prefabPath,
            Vector3 pos,
            Quaternion rot,
            Transform parent,
            out Transform hitPoint)
        {
            hitPoint = null;
            var asset = AssetDatabase.LoadAssetAtPath<GameObject>(prefabPath);
            if (asset == null)
            {
                Debug.LogWarning($"[VfxBenchmarkShowcaseBuilder] 未找到单位预制体：{prefabPath}");
                return null;
            }

            var go = PrefabUtility.InstantiatePrefab(asset, parent) as GameObject;
            if (go == null)
            {
                return null;
            }
            go.name = name;
            go.transform.position = pos;
            go.transform.rotation = rot;
            hitPoint = FindChildRecursive(go.transform, "skt_hit");
            if (hitPoint == null)
            {
                var fallback = new GameObject("skt_hit_fallback").transform;
                fallback.SetParent(go.transform, false);
                fallback.localPosition = new Vector3(0f, 0.7f, 0f);
                hitPoint = fallback;
            }
            return go.transform;
        }

        private static Transform FindChildRecursive(Transform root, string targetName)
        {
            if (root == null) return null;
            if (string.Equals(root.name, targetName, StringComparison.Ordinal)) return root;
            for (int i = 0; i < root.childCount; i++)
            {
                Transform hit = FindChildRecursive(root.GetChild(i), targetName);
                if (hit != null) return hit;
            }
            return null;
        }

        private static T LoadRequired<T>(string path, List<string> missing) where T : UnityEngine.Object
        {
            T asset = AssetDatabase.LoadAssetAtPath<T>(path);
            if (asset == null)
            {
                missing.Add(path);
            }
            return asset;
        }

        private static T LoadOptional<T>(string path, List<string> missing) where T : UnityEngine.Object
        {
            T asset = AssetDatabase.LoadAssetAtPath<T>(path);
            if (asset == null)
            {
                missing.Add(path);
            }
            return asset;
        }

        private static Mesh LoadFirstMesh(string fbxPath, List<string> missing)
        {
            UnityEngine.Object[] objs = AssetDatabase.LoadAllAssetsAtPath(fbxPath);
            for (int i = 0; i < objs.Length; i++)
            {
                if (objs[i] is Mesh mesh)
                {
                    return mesh;
                }
            }
            missing.Add(fbxPath);
            return null;
        }
    }
}
