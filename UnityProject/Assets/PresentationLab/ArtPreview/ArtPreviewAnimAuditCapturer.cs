#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace BinGames.PresentationLab.ArtPreview
{
    /// <summary>
    /// Unity 批处理实机多帧动画与底盘×炮塔贴合度离屏审查拍图器（URP Offscreen RenderTexture）：
    /// - 入口：<see cref="CaptureAllFromCommandLine"/>
    /// - 参数：<c>-auditGroup &lt;mch|weapons|bld|enm_bos|chassis_turret|all&gt;</c>（支持逗号分隔多组）、
    ///         <c>-auditOutDir &lt;输出目录&gt;</c>、可选 <c>-auditFilter &lt;子串&gt;</c>、<c>-auditSkipVariants</c>
    /// - 对 mch/weapons/bld/enm_bos：使用真实 <see cref="ArtPreviewStageController"/> 灯光与动画驱动推进 t=0.00/0.35/0.70/1.15s，
    ///   输出 4 帧 × 2 视角高清拼接图 + <c>manifest_&lt;group&gt;.json</c>（全关节层级/网格/驱动器/轴向/实测位移角）。
    /// - 对 chassis_turret：对全部含 <c>skt_weapon</c> 的玩家底盘逐一挂载代表性武器，
    ///   采用精确三角形网格射线实测 <c>weapon_bottom_y - chassis_seat_top_y</c> 毫米级间隙写入 <c>chassis_turret_gap_audit.json</c>，
    ///   并输出 4 格特写（平视正侧 / 平视正前 / 炮塔偏航 35° / 枪管抬头 25°）。
    /// </summary>
    public static class ArtPreviewAnimAuditCapturer
    {
        private static readonly float[] SampleTimes = { 0.00f, 0.35f, 0.70f, 1.15f };
        private const float AnimSubstepDt = 0.05f;
        private const int DefaultCellWidth = 384;
        private const int DefaultCellHeight = 288;
        private const int SeamCellWidth = 512;
        private const int SeamCellHeight = 384;
        private const int HeaderHeight = 34;

        private static readonly string[] AuditTurretWeaponIds =
        {
            "mch_player_repeater_base",
            "mch_player_heavy_cannon_base",
            "mch_player_cutting_beam_base",
            "mch_player_brace_mortar_base",
        };

        private static readonly string[] AllGroups = { "mch", "weapons", "bld", "enm_bos", "chassis_turret" };
        private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(false);
        private static MethodInfo s_intersectRayMeshMethod;
        private static bool s_intersectRayMeshResolved;

        #region Serializable JSON DTOs

        [Serializable]
        private sealed class ManifestReport
        {
            public string group;
            public string generatedAtUtc;
            public int assetCount;
            public int totalJointCount;
            public int undrivenJointCount;
            public int doubleDrivenJointCount;
            public int hullAboveTurretYawCount;
            public List<AssetManifestItem> assets = new List<AssetManifestItem>();
        }

        [Serializable]
        private sealed class AssetManifestItem
        {
            public string assetId;
            public string assetPath;
            public string category;
            public int meshFilterCount;
            public int triangleCount;
            public float boundsX;
            public float boundsY;
            public float boundsZ;
            public float groundMinY;
            public string viewA;
            public string viewB;
            public string sheetPath;
            public bool hullMeshAboveTurretYaw;
            public List<SocketInfoDto> sockets = new List<SocketInfoDto>();
            public List<JointInfoDto> joints = new List<JointInfoDto>();
        }

        [Serializable]
        private sealed class SocketInfoDto
        {
            public string name;
            public float localX;
            public float localY;
            public float localZ;
            public float worldX;
            public float worldY;
            public float worldZ;
        }

        [Serializable]
        private sealed class JointInfoDto
        {
            public string name;
            public string parentName;
            public string hierarchyPath;
            public List<string> boundMeshNames = new List<string>();
            public string driverName;
            public string motionKind;
            public string axis;
            public bool isUndriven;
            public bool isDoubleDriven;
            public float maxRotDeltaDeg;
            public float maxPosDeltaM;
        }

        [Serializable]
        private sealed class ChassisTurretGapReport
        {
            public string generatedAtUtc;
            public int chassisCount;
            public int pairCount;
            public int floatingPairCount;
            public int missingPitchPairCount;
            public int hullStaticAboveYawPairCount;
            public List<ChassisTurretPairAudit> pairs = new List<ChassisTurretPairAudit>();
        }

        [Serializable]
        private sealed class ChassisTurretPairAudit
        {
            public string chassisId;
            public string chassisPath;
            public string weaponId;
            public string weaponPath;
            public float sktWeaponWorldX;
            public float sktWeaponWorldY;
            public float sktWeaponWorldZ;
            public float chassisBoundsMaxY;
            public int seatRayHitCount;
            public float seatTopYCenter;
            public float seatTopYMedian;
            public float seatTopYMax;
            public float weaponBoundsMinY;
            public float weaponBoundsMaxY;
            public float socketMinusSeatMedianMm;
            public float weaponBottomMinusSeatMedianMm;
            public float weaponBottomMinusSeatMaxMm;
            public float weaponBottomMinusSocketMm;
            public bool hasTurretYaw;
            public bool hasTurretPitch;
            public bool weaponHullMeshAboveTurretYaw;
            public string verdict;
            public string sheetPath;
        }

        #endregion

        public static void CaptureAllFromCommandLine()
        {
            string groupArg = ReadCmdArg("-auditGroup", "all");
            string outDir = ReadCmdArg("-auditOutDir", "G:/AI-Work/Temp/swarm_art_polish/anim_qa_v2");
            string filter = ReadCmdArg("-auditFilter", string.Empty);
            bool skipVariants = HasCmdFlag("-auditSkipVariants");
            int cellW = ParseIntArg("-auditWidth", DefaultCellWidth);
            int cellH = ParseIntArg("-auditHeight", DefaultCellHeight);

            outDir = outDir.Replace('\\', '/').TrimEnd('/');
            Directory.CreateDirectory(outDir);

            var groups = ResolveGroups(groupArg);
            Debug.Log($"[AnimAudit] Start groups=[{string.Join(",", groups)}] outDir={outDir} filter='{filter}' skipVariants={skipVariants}");

            int exitCode = 0;
            Scene prevScene = SceneManager.GetActiveScene();
            string prevScenePath = prevScene.IsValid() ? prevScene.path : string.Empty;

            try
            {
                EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                var stageGo = new GameObject("[AnimAuditStage]");
                stageGo.hideFlags = HideFlags.DontSave;
                var ctrl = stageGo.AddComponent<ArtPreviewStageController>();
                ctrl.Lighting = LightingPreset.StudioThreePoint;
                ctrl.ShowGrid = true;
                ctrl.CastShadows = true;
                ctrl.SelfReceiveShadows = false;
                ctrl.AnimateParts = true;
                ctrl.ShowSockets = false;
                ctrl.RefreshCatalog();

                List<ArtPreviewEntry> allEntries = ArtPreviewAssetCatalog.ScanAll();

                for (int g = 0; g < groups.Count; g++)
                {
                    string grp = groups[g];
                    if (string.Equals(grp, "chassis_turret", StringComparison.OrdinalIgnoreCase))
                    {
                        RunChassisTurretAudit(ctrl, allEntries, outDir, filter);
                    }
                    else
                    {
                        RunAnimGroupAudit(ctrl, allEntries, grp, outDir, filter, skipVariants, cellW, cellH);
                    }
                }

                UnityEngine.Object.DestroyImmediate(stageGo);
                Debug.Log($"[AnimAudit] Completed successfully -> {outDir}");
            }
            catch (Exception ex)
            {
                exitCode = 1;
                Debug.LogError($"[AnimAudit] Fatal error: {ex}");
            }
            finally
            {
                if (!Application.isBatchMode && !string.IsNullOrEmpty(prevScenePath) && File.Exists(prevScenePath))
                {
                    EditorSceneManager.OpenScene(prevScenePath, OpenSceneMode.Single);
                }
            }

            if (Application.isBatchMode)
            {
                EditorApplication.Exit(exitCode);
            }
        }

        private static void RunAnimGroupAudit(
            ArtPreviewStageController ctrl,
            List<ArtPreviewEntry> allEntries,
            string group,
            string outDir,
            string filter,
            bool skipVariants,
            int cellW,
            int cellH)
        {
            string groupDir = $"{outDir}/{group}";
            Directory.CreateDirectory(groupDir);

            var manifest = new ManifestReport
            {
                group = group,
                generatedAtUtc = DateTime.UtcNow.ToString("o"),
            };

            List<ArtPreviewEntry> targets = FilterEntriesForGroup(allEntries, group, filter, skipVariants);
            Debug.Log($"[AnimAudit:{group}] Matched {targets.Count} animated/multipart prefabs.");

            for (int idx = 0; idx < targets.Count; idx++)
            {
                ArtPreviewEntry entry = targets[idx];
                string assetId = Path.GetFileNameWithoutExtension(entry.AssetPath);

                GameObject root = ctrl.LoadEntryForAudit(entry, explicitTurretPrefab: null);
                if (root == null)
                {
                    continue;
                }

                ctrl.AnimateParts = true;
                ctrl.ResetSingleInspectAnimationsForAudit();

                // Measure world bounds at rest pose
                Bounds restBounds = ComputeWorldMeshBounds(root);
                ArtMeshStats stats = ArtPreviewAssetCatalog.MeasureRoot(root);
                Vector3 targetPos = restBounds.center;
                float radius = Mathf.Max(0.22f, restBounds.extents.magnitude);
                float dist = ComputeFrameDistance(radius, 38f, 0.90f);

                // Collect j_* joints & rest poses
                List<Transform> jointNodes = CollectJointNodes(root.transform);
                var restRot = new Quaternion[jointNodes.Count];
                var restPos = new Vector3[jointNodes.Count];
                var maxRotDeg = new float[jointNodes.Count];
                var maxPosM = new float[jointNodes.Count];
                for (int j = 0; j < jointNodes.Count; j++)
                {
                    restRot[j] = jointNodes[j].localRotation;
                    restPos[j] = jointNodes[j].localPosition;
                }

                // Choose View A (Iso45) & smart View B
                string lowerId = assetId.ToLowerInvariant();
                float viewAYaw = -42f, viewAPitch = 28f;
                string viewALabel = "ISO45";
                float viewBYaw = 0f, viewBPitch = 10f;
                string viewBLabel = "SIDE10";

                if (lowerId.Contains("hover"))
                {
                    viewBYaw = -145f;
                    viewBPitch = 42f;
                    viewBLabel = "REAR_TOP";
                }
                else if (lowerId.Contains("ship"))
                {
                    viewBYaw = -148f;
                    viewBPitch = 14f;
                    viewBLabel = "REAR_34";
                }
                else if (lowerId.Contains("flyer") || lowerId.Contains("drone") || HasJointContaining(jointNodes, "rotor"))
                {
                    viewBYaw = -42f;
                    viewBPitch = 68f;
                    viewBLabel = "TOP68";
                }
                else if (entry.Category == ArtAssetCategory.Building || entry.Category == ArtAssetCategory.Boss)
                {
                    viewBYaw = 0f;
                    viewBPitch = 16f;
                    viewBLabel = "SIDE16";
                }

                int sheetW = cellW * SampleTimes.Length;
                int sheetH = HeaderHeight + cellH * 2;
                var sheetTex = new Texture2D(sheetW, sheetH, TextureFormat.RGB24, false);
                FillRect(sheetTex, 0, 0, sheetW, sheetH, new Color32(24, 28, 34, 255));

                float currentT = 0f;
                for (int f = 0; f < SampleTimes.Length; f++)
                {
                    float targetT = SampleTimes[f];
                    if (f == 0)
                    {
                        ctrl.ResetSingleInspectAnimationsForAudit();
                    }
                    else
                    {
                        while (currentT + 1e-4f < targetT)
                        {
                            float step = Mathf.Min(AnimSubstepDt, targetT - currentT);
                            currentT += step;
                            ctrl.StepSingleInspectAnimationForAudit(currentT, step);
                        }
                    }

                    // Measure motion deltas
                    for (int j = 0; j < jointNodes.Count; j++)
                    {
                        float dAng = Quaternion.Angle(restRot[j], jointNodes[j].localRotation);
                        float dPos = Vector3.Distance(restPos[j], jointNodes[j].localPosition);
                        if (dAng > maxRotDeg[j]) maxRotDeg[j] = dAng;
                        if (dPos > maxPosM[j]) maxPosM[j] = dPos;
                    }

                    // Render View A (top row)
                    Camera camA = ctrl.ConfigureCameraForAudit(targetPos, viewAYaw, viewAPitch, dist, 38f);
                    Texture2D texA = RenderCameraToTexture(camA, cellW, cellH);
                    DrawCellLabel(texA, $"{viewALabel} T={targetT:F2}S", new Color32(240, 248, 255, 255));
                    BlitToSheet(texA, sheetTex, f * cellW, cellH);
                    UnityEngine.Object.DestroyImmediate(texA);

                    // Render View B (bottom row)
                    Camera camB = ctrl.ConfigureCameraForAudit(targetPos, viewBYaw, viewBPitch, dist, 38f);
                    Texture2D texB = RenderCameraToTexture(camB, cellW, cellH);
                    DrawCellLabel(texB, $"{viewBLabel} T={targetT:F2}S", new Color32(255, 236, 175, 255));
                    BlitToSheet(texB, sheetTex, f * cellW, 0);
                    UnityEngine.Object.DestroyImmediate(texB);
                }

                bool hullAboveYaw = DetectHullMeshAboveTurretYaw(root.transform);

                // Draw top header bar
                string headerText = $"{assetId} | {entry.Category} | J={jointNodes.Count} MF={stats.MeshFilterCount} TRIS={stats.TriangleCount}"
                                    + (hullAboveYaw ? " | [WARN:HULL_ABOVE_YAW]" : string.Empty);
                Color32 hdrColor = hullAboveYaw ? new Color32(255, 110, 96, 255) : new Color32(220, 240, 255, 255);
                FillRect(sheetTex, 0, sheetH - HeaderHeight, sheetW, HeaderHeight, new Color32(16, 20, 26, 255));
                DrawBitmapText(sheetTex, headerText, 10, sheetH - HeaderHeight + 10, 2, hdrColor);
                sheetTex.Apply(false, false);

                string pngPath = $"{groupDir}/{assetId}.png";
                File.WriteAllBytes(pngPath, sheetTex.EncodeToPNG());
                UnityEngine.Object.DestroyImmediate(sheetTex);

                // Populate manifest entry
                var item = new AssetManifestItem
                {
                    assetId = assetId,
                    assetPath = entry.AssetPath,
                    category = entry.Category.ToString(),
                    meshFilterCount = stats.MeshFilterCount,
                    triangleCount = stats.TriangleCount,
                    boundsX = stats.BoundsSize.x,
                    boundsY = stats.BoundsSize.y,
                    boundsZ = stats.BoundsSize.z,
                    groundMinY = stats.GroundMinY,
                    viewA = viewALabel,
                    viewB = viewBLabel,
                    sheetPath = pngPath,
                    hullMeshAboveTurretYaw = hullAboveYaw,
                };
                if (hullAboveYaw)
                {
                    manifest.hullAboveTurretYawCount++;
                }

                foreach (Transform t in root.GetComponentsInChildren<Transform>(true))
                {
                    if (t != null && t.name.StartsWith("skt_", StringComparison.OrdinalIgnoreCase))
                    {
                        item.sockets.Add(new SocketInfoDto
                        {
                            name = t.name,
                            localX = t.localPosition.x,
                            localY = t.localPosition.y,
                            localZ = t.localPosition.z,
                            worldX = t.position.x,
                            worldY = t.position.y,
                            worldZ = t.position.z,
                        });
                    }
                }

                for (int j = 0; j < jointNodes.Count; j++)
                {
                    Transform jt = jointNodes[j];
                    ctrl.DescribeAnimatedJointForAudit(jt, out string drv, out string kind, out string axis, out int hitCount);
                    bool isIntentionalStatic = string.Equals(drv, "STATIC_INTENTIONAL", StringComparison.Ordinal);
                    bool isUndriven = hitCount == 0 && !isIntentionalStatic;
                    bool isDouble = hitCount > 1;
                    manifest.totalJointCount++;
                    if (isUndriven) manifest.undrivenJointCount++;
                    if (isDouble) manifest.doubleDrivenJointCount++;

                    var jDto = new JointInfoDto
                    {
                        name = jt.name,
                        parentName = jt.parent != null ? jt.parent.name : "ROOT",
                        hierarchyPath = BuildRelativePath(jt, root.transform),
                        driverName = drv,
                        motionKind = kind,
                        axis = axis,
                        isUndriven = isUndriven,
                        isDoubleDriven = isDouble,
                        maxRotDeltaDeg = maxRotDeg[j],
                        maxPosDeltaM = maxPosM[j],
                    };
                    CollectDirectAndChildMeshes(jt, jDto.boundMeshNames);
                    item.joints.Add(jDto);
                }

                manifest.assets.Add(item);
            }

            manifest.assetCount = manifest.assets.Count;
            string jsonPath = $"{outDir}/manifest_{group}.json";
            File.WriteAllText(jsonPath, JsonUtility.ToJson(manifest, true), Utf8NoBom);
            Debug.Log($"[AnimAudit:{group}] Wrote {manifest.assetCount} sheets, joints={manifest.totalJointCount}, undriven={manifest.undrivenJointCount}, double={manifest.doubleDrivenJointCount}, hullAboveYaw={manifest.hullAboveTurretYawCount} -> {jsonPath}");
        }

        private static void RunChassisTurretAudit(
            ArtPreviewStageController ctrl,
            List<ArtPreviewEntry> allEntries,
            string outDir,
            string filter)
        {
            string pairDir = $"{outDir}/chassis_turret";
            Directory.CreateDirectory(pairDir);

            // Load representative audit weapons
            var weapons = new List<(string id, string path, GameObject prefab)>();
            for (int w = 0; w < AuditTurretWeaponIds.Length; w++)
            {
                string wid = AuditTurretWeaponIds[w];
                string wpath = $"Assets/GameRes/Raw/Actor/Machine/Components/{wid}/{wid}.prefab";
                var wp = AssetDatabase.LoadAssetAtPath<GameObject>(wpath);
                if (wp != null)
                {
                    weapons.Add((wid, wpath, wp));
                }
                else
                {
                    Debug.LogWarning($"[AnimAudit:chassis_turret] Weapon prefab not found: {wpath}");
                }
            }

            // Find all Machine prefabs with skt_weapon
            var chassisList = new List<ArtPreviewEntry>();
            for (int i = 0; i < allEntries.Count; i++)
            {
                var e = allEntries[i];
                if (e == null || e.IsCombinedMechPreset || e.Prefab == null)
                {
                    continue;
                }
                if (e.Category != ArtAssetCategory.Machine)
                {
                    continue;
                }
                string cid = Path.GetFileNameWithoutExtension(e.AssetPath);
                if (!string.IsNullOrEmpty(filter) && cid.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0)
                {
                    continue;
                }
                if (FindTransformDeep(e.Prefab.transform, "skt_weapon") != null)
                {
                    chassisList.Add(e);
                }
            }

            var report = new ChassisTurretGapReport
            {
                generatedAtUtc = DateTime.UtcNow.ToString("o"),
                chassisCount = chassisList.Count,
            };

            Debug.Log($"[AnimAudit:chassis_turret] Chassis with skt_weapon={chassisList.Count}, Weapons={weapons.Count}");

            for (int c = 0; c < chassisList.Count; c++)
            {
                ArtPreviewEntry chassisEntry = chassisList[c];
                string chassisId = Path.GetFileNameWithoutExtension(chassisEntry.AssetPath);

                for (int w = 0; w < weapons.Count; w++)
                {
                    var (weaponId, weaponPath, weaponPrefab) = weapons[w];
                    GameObject root = ctrl.LoadEntryForAudit(chassisEntry, explicitTurretPrefab: weaponPrefab);
                    if (root == null)
                    {
                        continue;
                    }
                    ctrl.ResetSingleInspectAnimationsForAudit();

                    Transform sktWeapon = FindTransformDeep(root.transform, "skt_weapon");
                    if (sktWeapon == null || sktWeapon.childCount == 0)
                    {
                        continue;
                    }
                    Transform weaponRoot = sktWeapon.GetChild(0);

                    // Collect chassis meshes (excluding weaponRoot) and weapon meshes separately
                    var chassisFilters = new List<MeshFilter>();
                    var weaponFilters = new List<MeshFilter>();
                    foreach (MeshFilter mf in root.GetComponentsInChildren<MeshFilter>(true))
                    {
                        if (mf == null || mf.sharedMesh == null)
                        {
                            continue;
                        }
                        if (IsDescendantOf(mf.transform, weaponRoot))
                        {
                            weaponFilters.Add(mf);
                        }
                        else
                        {
                            chassisFilters.Add(mf);
                        }
                    }

                    Bounds chassisBounds = ComputeExactVertexBounds(chassisFilters);
                    Bounds weaponBounds = ComputeExactVertexBounds(weaponFilters);
                    Bounds fullBounds = chassisBounds;
                    fullBounds.Encapsulate(weaponBounds);

                    // Exact ray-triangle cast downward around (sktWeapon.x, sktWeapon.z) onto chassis meshes
                    Vector3 sktWorld = sktWeapon.position;
                    MeasureChassisSeatTopY(
                        chassisFilters,
                        sktWorld,
                        out int rayHits,
                        out float seatCenterY,
                        out float seatMedianY,
                        out float seatMaxY);

                    float effectiveSeatY = rayHits > 0 ? seatMedianY : chassisBounds.max.y;
                    float effectiveSeatMaxY = rayHits > 0 ? seatMaxY : chassisBounds.max.y;

                    float sktMinusSeatMm = (sktWorld.y - effectiveSeatY) * 1000f;
                    float weaponMinusSeatMedMm = (weaponBounds.min.y - effectiveSeatY) * 1000f;
                    float weaponMinusSeatMaxMm = (weaponBounds.min.y - effectiveSeatMaxY) * 1000f;
                    float weaponMinusSktMm = (weaponBounds.min.y - sktWorld.y) * 1000f;

                    Transform yawJoint = FindTransformDeep(weaponRoot, "j_turret_yaw") ?? FindTransformDeep(weaponRoot, "p_turret");
                    Transform pitchJoint = FindTransformDeep(weaponRoot, "j_turret_pitch")
                                           ?? FindTransformDeep(weaponRoot, "j_gun_pitch")
                                           ?? FindTransformDeep(weaponRoot, "p_gun");
                    bool hasYaw = yawJoint != null;
                    bool hasPitch = pitchJoint != null;
                    bool hullAboveYaw = DetectHullMeshAboveTurretYaw(weaponRoot);

                    var verdictParts = new List<string>(3);
                    if (weaponMinusSeatMedMm > 8f)
                    {
                        verdictParts.Add($"FLOAT({weaponMinusSeatMedMm:+0.0}mm)");
                        report.floatingPairCount++;
                    }
                    else if (weaponMinusSeatMedMm < -45f)
                    {
                        verdictParts.Add($"SINK({weaponMinusSeatMedMm:0.0}mm)");
                    }
                    if (!hasPitch)
                    {
                        verdictParts.Add("NO_PITCH");
                        report.missingPitchPairCount++;
                    }
                    if (hullAboveYaw)
                    {
                        verdictParts.Add("HULL_STATIC_ABOVE_YAW");
                        report.hullStaticAboveYawPairCount++;
                    }
                    string verdict = verdictParts.Count == 0 ? "PASS" : string.Join("|", verdictParts);

                    // Render 2x2 diagnostic closeup sheet
                    int sheetW = SeamCellWidth * 2;
                    int sheetH = HeaderHeight + SeamCellHeight * 2;
                    var sheetTex = new Texture2D(sheetW, sheetH, TextureFormat.RGB24, false);
                    FillRect(sheetTex, 0, 0, sheetW, sheetH, new Color32(22, 26, 32, 255));

                    Vector3 seamTarget = new Vector3(
                        sktWorld.x,
                        Mathf.Lerp(effectiveSeatY, weaponBounds.center.y, 0.35f),
                        sktWorld.z);
                    float weaponRadius = Mathf.Max(0.25f, weaponBounds.extents.magnitude);
                    float seamDist = Mathf.Max(0.95f, ComputeFrameDistance(weaponRadius * 1.15f, 32f, 0.95f));
                    float fullDist = ComputeFrameDistance(Mathf.Max(0.45f, fullBounds.extents.magnitude), 38f, 0.92f);

                    // Panel 1 (top-left): Level Side Seam Closeup (rest pose)
                    Camera cam1 = ctrl.ConfigureCameraForAudit(seamTarget, 0f, 3f, seamDist, 32f);
                    Texture2D p1 = RenderCameraToTexture(cam1, SeamCellWidth, SeamCellHeight);
                    DrawCellLabel(p1, $"SIDE SEAM (REST) GAP={weaponMinusSeatMedMm:+0.0;-0.0}MM", new Color32(240, 248, 255, 255));
                    BlitToSheet(p1, sheetTex, 0, SeamCellHeight);
                    UnityEngine.Object.DestroyImmediate(p1);

                    // Panel 2 (top-right): Level Front Seam Closeup (rest pose)
                    Camera cam2 = ctrl.ConfigureCameraForAudit(seamTarget, 90f, 3f, seamDist, 32f);
                    Texture2D p2 = RenderCameraToTexture(cam2, SeamCellWidth, SeamCellHeight);
                    DrawCellLabel(p2, $"FRONT SEAM (REST) SKT={sktMinusSeatMm:+0.0;-0.0}MM", new Color32(240, 248, 255, 255));
                    BlitToSheet(p2, sheetTex, SeamCellWidth, SeamCellHeight);
                    UnityEngine.Object.DestroyImmediate(p2);

                    // Panel 3 (bottom-left): Turret Yaw +35 deg
                    Quaternion savedYawRot = hasYaw ? yawJoint.localRotation : Quaternion.identity;
                    if (hasYaw)
                    {
                        yawJoint.localRotation = savedYawRot * Quaternion.Euler(0f, 35f, 0f);
                    }
                    Camera cam3 = ctrl.ConfigureCameraForAudit(fullBounds.center, -36f, 22f, fullDist, 38f);
                    Texture2D p3 = RenderCameraToTexture(cam3, SeamCellWidth, SeamCellHeight);
                    DrawCellLabel(
                        p3,
                        hasYaw ? "TURRET YAW +35 DEG" : "NO YAW JOINT",
                        hasYaw ? new Color32(180, 245, 210, 255) : new Color32(255, 110, 100, 255));
                    BlitToSheet(p3, sheetTex, 0, 0);
                    UnityEngine.Object.DestroyImmediate(p3);
                    if (hasYaw)
                    {
                        yawJoint.localRotation = savedYawRot;
                    }

                    // Panel 4 (bottom-right): Barrel Pitch +25 deg
                    Quaternion savedPitchRot = hasPitch ? pitchJoint.localRotation : Quaternion.identity;
                    if (hasPitch)
                    {
                        pitchJoint.localRotation = savedPitchRot * Quaternion.AngleAxis(25f, Vector3.forward);
                    }
                    Camera cam4 = ctrl.ConfigureCameraForAudit(seamTarget, 0f, 8f, seamDist * 1.15f, 34f);
                    Texture2D p4 = RenderCameraToTexture(cam4, SeamCellWidth, SeamCellHeight);
                    DrawCellLabel(
                        p4,
                        hasPitch ? "BARREL PITCH +25 DEG" : "NO PITCH JOINT (STATIC)",
                        hasPitch ? new Color32(255, 232, 165, 255) : new Color32(255, 110, 100, 255));
                    BlitToSheet(p4, sheetTex, SeamCellWidth, 0);
                    UnityEngine.Object.DestroyImmediate(p4);
                    if (hasPitch)
                    {
                        pitchJoint.localRotation = savedPitchRot;
                    }

                    string shortWeapon = weaponId.Replace("mch_player_", string.Empty).Replace("_base", string.Empty);
                    string shortChassis = chassisId.Replace("mch_player_", string.Empty).Replace("_base", string.Empty);
                    string hdr = $"{shortChassis} + {shortWeapon} | GAP={weaponMinusSeatMedMm:+0.0;-0.0}MM | {verdict}";
                    Color32 hdrCol = verdict == "PASS" ? new Color32(145, 240, 170, 255) : new Color32(255, 130, 105, 255);
                    FillRect(sheetTex, 0, sheetH - HeaderHeight, sheetW, HeaderHeight, new Color32(16, 20, 26, 255));
                    DrawBitmapText(sheetTex, hdr, 10, sheetH - HeaderHeight + 10, 2, hdrCol);
                    sheetTex.Apply(false, false);

                    string pngPath = $"{pairDir}/{chassisId}__{weaponId}.png";
                    File.WriteAllBytes(pngPath, sheetTex.EncodeToPNG());
                    UnityEngine.Object.DestroyImmediate(sheetTex);

                    report.pairs.Add(new ChassisTurretPairAudit
                    {
                        chassisId = chassisId,
                        chassisPath = chassisEntry.AssetPath,
                        weaponId = weaponId,
                        weaponPath = weaponPath,
                        sktWeaponWorldX = sktWorld.x,
                        sktWeaponWorldY = sktWorld.y,
                        sktWeaponWorldZ = sktWorld.z,
                        chassisBoundsMaxY = chassisBounds.max.y,
                        seatRayHitCount = rayHits,
                        seatTopYCenter = seatCenterY,
                        seatTopYMedian = effectiveSeatY,
                        seatTopYMax = effectiveSeatMaxY,
                        weaponBoundsMinY = weaponBounds.min.y,
                        weaponBoundsMaxY = weaponBounds.max.y,
                        socketMinusSeatMedianMm = sktMinusSeatMm,
                        weaponBottomMinusSeatMedianMm = weaponMinusSeatMedMm,
                        weaponBottomMinusSeatMaxMm = weaponMinusSeatMaxMm,
                        weaponBottomMinusSocketMm = weaponMinusSktMm,
                        hasTurretYaw = hasYaw,
                        hasTurretPitch = hasPitch,
                        weaponHullMeshAboveTurretYaw = hullAboveYaw,
                        verdict = verdict,
                        sheetPath = pngPath,
                    });
                }
            }

            report.pairCount = report.pairs.Count;
            string json = JsonUtility.ToJson(report, true);
            string jsonRootPath = $"{outDir}/chassis_turret_gap_audit.json";
            string jsonSubPath = $"{pairDir}/chassis_turret_gap_audit.json";
            File.WriteAllText(jsonRootPath, json, Utf8NoBom);
            File.WriteAllText(jsonSubPath, json, Utf8NoBom);
            Debug.Log($"[AnimAudit:chassis_turret] Pairs={report.pairCount}, floating={report.floatingPairCount}, noPitch={report.missingPitchPairCount}, hullStatic={report.hullStaticAboveYawPairCount} -> {jsonRootPath}");
        }

        #region Mesh Geometry & Raycast Measurement

        private static Bounds ComputeWorldMeshBounds(GameObject root)
        {
            var filters = new List<MeshFilter>(root.GetComponentsInChildren<MeshFilter>(true));
            return ComputeExactVertexBounds(filters);
        }

        private static Bounds ComputeExactVertexBounds(List<MeshFilter> filters)
        {
            bool hasAny = false;
            Vector3 min = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue);
            Vector3 max = new Vector3(float.MinValue, float.MinValue, float.MinValue);

            for (int i = 0; i < filters.Count; i++)
            {
                MeshFilter mf = filters[i];
                if (mf == null || mf.sharedMesh == null)
                {
                    continue;
                }
                Mesh mesh = mf.sharedMesh;
                Matrix4x4 l2w = mf.transform.localToWorldMatrix;

                if (mesh.isReadable)
                {
                    Vector3[] verts = mesh.vertices;
                    for (int v = 0; v < verts.Length; v++)
                    {
                        Vector3 wp = l2w.MultiplyPoint3x4(verts[v]);
                        min = Vector3.Min(min, wp);
                        max = Vector3.Max(max, wp);
                        hasAny = true;
                    }
                }
                else
                {
                    Bounds b = mesh.bounds;
                    Vector3 c = b.center;
                    Vector3 e = b.extents;
                    for (int ix = -1; ix <= 1; ix += 2)
                    for (int iy = -1; iy <= 1; iy += 2)
                    for (int iz = -1; iz <= 1; iz += 2)
                    {
                        Vector3 wp = l2w.MultiplyPoint3x4(c + new Vector3(e.x * ix, e.y * iy, e.z * iz));
                        min = Vector3.Min(min, wp);
                        max = Vector3.Max(max, wp);
                        hasAny = true;
                    }
                }
            }

            if (!hasAny)
            {
                return new Bounds(Vector3.zero, Vector3.one);
            }
            var res = new Bounds();
            res.SetMinMax(min, max);
            return res;
        }

        private static void MeasureChassisSeatTopY(
            List<MeshFilter> chassisFilters,
            Vector3 sktWorld,
            out int validHitCount,
            out float centerY,
            out float medianY,
            out float maxY)
        {
            // Sample 21 points (center + r=0.08 [4] + r=0.16 [8] + r=0.24 [8]) vertically downward
            var sampleOffsets = new List<Vector2>(21) { Vector2.zero };
            AddRingSamples(sampleOffsets, 0.08f, 4);
            AddRingSamples(sampleOffsets, 0.16f, 8);
            AddRingSamples(sampleOffsets, 0.24f, 8);

            float rayStartY = sktWorld.y + 1.5f;
            float maxAcceptY = sktWorld.y + 0.35f;

            // Pre-transform readable triangles once; collect non-readable meshes for Editor HandleUtility.IntersectRayMesh / MeshCollider fallback
            var tris = new List<(Vector3 a, Vector3 b, Vector3 c, float minX, float maxX, float minZ, float maxZ)>(4096);
            var nonReadableFilters = new List<MeshFilter>(8);
            for (int f = 0; f < chassisFilters.Count; f++)
            {
                MeshFilter mf = chassisFilters[f];
                if (mf == null || mf.sharedMesh == null)
                {
                    continue;
                }
                Mesh mesh = mf.sharedMesh;
                if (!mesh.isReadable)
                {
                    nonReadableFilters.Add(mf);
                    continue;
                }
                Vector3[] verts = mesh.vertices;
                int[] indices = mesh.triangles;
                Matrix4x4 l2w = mf.transform.localToWorldMatrix;

                var wVerts = new Vector3[verts.Length];
                for (int v = 0; v < verts.Length; v++)
                {
                    wVerts[v] = l2w.MultiplyPoint3x4(verts[v]);
                }

                for (int t = 0; t + 2 < indices.Length; t += 3)
                {
                    Vector3 a = wVerts[indices[t]];
                    Vector3 b = wVerts[indices[t + 1]];
                    Vector3 c = wVerts[indices[t + 2]];
                    float minX = Mathf.Min(a.x, Mathf.Min(b.x, c.x));
                    float maxX = Mathf.Max(a.x, Mathf.Max(b.x, c.x));
                    float minZ = Mathf.Min(a.z, Mathf.Min(b.z, c.z));
                    float maxZ = Mathf.Max(a.z, Mathf.Max(b.z, c.z));
                    if (maxX < sktWorld.x - 0.32f || minX > sktWorld.x + 0.32f
                        || maxZ < sktWorld.z - 0.32f || minZ > sktWorld.z + 0.32f)
                    {
                        continue;
                    }
                    tris.Add((a, b, c, minX, maxX, minZ, maxZ));
                }
            }

            MethodInfo intersectRayMesh = nonReadableFilters.Count > 0 ? ResolveIntersectRayMesh() : null;
            List<MeshCollider> tempColliders = null;
            if (nonReadableFilters.Count > 0 && intersectRayMesh == null)
            {
                tempColliders = new List<MeshCollider>(nonReadableFilters.Count);
                for (int i = 0; i < nonReadableFilters.Count; i++)
                {
                    MeshFilter mf = nonReadableFilters[i];
                    var mc = mf.gameObject.AddComponent<MeshCollider>();
                    mc.sharedMesh = mf.sharedMesh;
                    tempColliders.Add(mc);
                }
                Physics.SyncTransforms();
            }

            var hits = new List<float>(sampleOffsets.Count);
            centerY = float.NaN;
            maxY = float.MinValue;

            try
            {
                object[] invokeArgs = intersectRayMesh != null ? new object[4] : null;
                for (int s = 0; s < sampleOffsets.Count; s++)
                {
                    float rx = sktWorld.x + sampleOffsets[s].x;
                    float rz = sktWorld.z + sampleOffsets[s].y;
                    float bestY = float.MinValue;

                    for (int t = 0; t < tris.Count; t++)
                    {
                        var tri = tris[t];
                        if (rx < tri.minX - 1e-5f || rx > tri.maxX + 1e-5f || rz < tri.minZ - 1e-5f || rz > tri.maxZ + 1e-5f)
                        {
                            continue;
                        }
                        if (RayDownIntersectTriangle(rx, rayStartY, rz, tri.a, tri.b, tri.c, out float hitY)
                            && hitY <= maxAcceptY && hitY > bestY)
                        {
                            bestY = hitY;
                        }
                    }

                    if (intersectRayMesh != null)
                    {
                        for (int m = 0; m < nonReadableFilters.Count; m++)
                        {
                            MeshFilter mf = nonReadableFilters[m];
                            Matrix4x4 l2w = mf.transform.localToWorldMatrix;
                            float curStartY = rayStartY;
                            for (int peel = 0; peel < 4; peel++)
                            {
                                invokeArgs[0] = new Ray(new Vector3(rx, curStartY, rz), Vector3.down);
                                invokeArgs[1] = mf.sharedMesh;
                                invokeArgs[2] = l2w;
                                invokeArgs[3] = default(RaycastHit);
                                bool ok = (bool)intersectRayMesh.Invoke(null, invokeArgs);
                                if (!ok)
                                {
                                    break;
                                }
                                var rh = (RaycastHit)invokeArgs[3];
                                if (rh.point.y <= maxAcceptY)
                                {
                                    if (rh.point.y > bestY)
                                    {
                                        bestY = rh.point.y;
                                    }
                                    break;
                                }
                                curStartY = rh.point.y - 0.005f;
                            }
                        }
                    }
                    else if (tempColliders != null)
                    {
                        for (int m = 0; m < tempColliders.Count; m++)
                        {
                            MeshCollider mc = tempColliders[m];
                            float curStartY = rayStartY;
                            for (int peel = 0; peel < 4; peel++)
                            {
                                var ray = new Ray(new Vector3(rx, curStartY, rz), Vector3.down);
                                if (!mc.Raycast(ray, out RaycastHit rh, 6f))
                                {
                                    break;
                                }
                                if (rh.point.y <= maxAcceptY)
                                {
                                    if (rh.point.y > bestY)
                                    {
                                        bestY = rh.point.y;
                                    }
                                    break;
                                }
                                curStartY = rh.point.y - 0.005f;
                            }
                        }
                    }

                    if (bestY > float.MinValue * 0.5f)
                    {
                        hits.Add(bestY);
                        if (s == 0) centerY = bestY;
                        if (bestY > maxY) maxY = bestY;
                    }
                }
            }
            finally
            {
                if (tempColliders != null)
                {
                    for (int i = 0; i < tempColliders.Count; i++)
                    {
                        if (tempColliders[i] != null)
                        {
                            UnityEngine.Object.DestroyImmediate(tempColliders[i]);
                        }
                    }
                }
            }

            validHitCount = hits.Count;
            if (hits.Count == 0)
            {
                centerY = 0f;
                medianY = 0f;
                maxY = 0f;
                return;
            }

            hits.Sort();
            medianY = hits[hits.Count / 2];
            if (float.IsNaN(centerY))
            {
                centerY = medianY;
            }
        }

        private static MethodInfo ResolveIntersectRayMesh()
        {
            if (!s_intersectRayMeshResolved)
            {
                s_intersectRayMeshResolved = true;
                s_intersectRayMeshMethod = typeof(HandleUtility).GetMethod(
                    "IntersectRayMesh",
                    BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public,
                    null,
                    new[] { typeof(Ray), typeof(Mesh), typeof(Matrix4x4), typeof(RaycastHit).MakeByRefType() },
                    null);
            }
            return s_intersectRayMeshMethod;
        }

        private static void AddRingSamples(List<Vector2> list, float radius, int count)
        {
            for (int i = 0; i < count; i++)
            {
                float ang = i * (Mathf.PI * 2f / count);
                list.Add(new Vector2(Mathf.Cos(ang) * radius, Mathf.Sin(ang) * radius));
            }
        }

        private static bool RayDownIntersectTriangle(
            float rx,
            float ry,
            float rz,
            Vector3 a,
            Vector3 b,
            Vector3 c,
            out float hitY)
        {
            // 2D barycentric in XZ plane for exact vertical downward ray
            float v0x = c.x - a.x, v0z = c.z - a.z;
            float v1x = b.x - a.x, v1z = b.z - a.z;
            float v2x = rx - a.x, v2z = rz - a.z;

            float dot00 = v0x * v0x + v0z * v0z;
            float dot01 = v0x * v1x + v0z * v1z;
            float dot02 = v0x * v2x + v0z * v2z;
            float dot11 = v1x * v1x + v1z * v1z;
            float dot12 = v1x * v2x + v1z * v2z;

            float denom = dot00 * dot11 - dot01 * dot01;
            if (Mathf.Abs(denom) < 1e-10f)
            {
                hitY = 0f;
                return false;
            }

            float invDenom = 1f / denom;
            float u = (dot11 * dot02 - dot01 * dot12) * invDenom;
            float v = (dot00 * dot12 - dot01 * dot02) * invDenom;
            if (u < -1e-4f || v < -1e-4f || u + v > 1f + 1e-4f)
            {
                hitY = 0f;
                return false;
            }

            hitY = a.y + u * (c.y - a.y) + v * (b.y - a.y);
            return hitY <= ry;
        }

        #endregion

        #region Rendering & Offscreen Image Utilities

        private static float ComputeFrameDistance(float radius, float fovDeg, float fillScale)
        {
            float halfRad = Mathf.Max(5f, fovDeg * 0.5f) * Mathf.Deg2Rad;
            return Mathf.Max(0.45f, (radius / Mathf.Sin(halfRad)) * fillScale);
        }

        private static Texture2D RenderCameraToTexture(Camera cam, int width, int height)
        {
            RenderTexture rt = RenderTexture.GetTemporary(width, height, 24, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
            RenderTexture prevTarget = cam.targetTexture;
            RenderTexture prevActive = RenderTexture.active;

            try
            {
                cam.targetTexture = rt;
                cam.Render();
                RenderTexture.active = rt;

                var tex = new Texture2D(width, height, TextureFormat.RGB24, false);
                tex.ReadPixels(new Rect(0, 0, width, height), 0, 0);
                tex.Apply(false, false);
                return tex;
            }
            finally
            {
                cam.targetTexture = prevTarget;
                RenderTexture.active = prevActive;
                RenderTexture.ReleaseTemporary(rt);
            }
        }

        private static void BlitToSheet(Texture2D src, Texture2D dst, int dstX, int dstY)
        {
            Color32[] srcPixels = src.GetPixels32();
            dst.SetPixels32(dstX, dstY, src.width, src.height, srcPixels);
        }

        private static void FillRect(Texture2D tex, int x, int y, int w, int h, Color32 color)
        {
            int x0 = Mathf.Clamp(x, 0, tex.width);
            int y0 = Mathf.Clamp(y, 0, tex.height);
            int x1 = Mathf.Clamp(x + w, 0, tex.width);
            int y1 = Mathf.Clamp(y + h, 0, tex.height);
            int rw = x1 - x0;
            int rh = y1 - y0;
            if (rw <= 0 || rh <= 0) return;

            var block = new Color32[rw * rh];
            for (int i = 0; i < block.Length; i++) block[i] = color;
            tex.SetPixels32(x0, y0, rw, rh, block);
        }

        private static void DrawCellLabel(Texture2D cell, string text, Color32 fg)
        {
            int scale = 2;
            int boxW = Mathf.Min(cell.width - 8, text.Length * (6 * scale) + 12);
            int boxH = 7 * scale + 8;
            int bx = 4;
            int by = cell.height - boxH - 4;
            FillRect(cell, bx, by, boxW, boxH, new Color32(12, 16, 22, 255));
            DrawBitmapText(cell, text, bx + 6, by + 4, scale, fg);
        }

        private static void DrawBitmapText(Texture2D tex, string text, int x, int y, int scale, Color32 color)
        {
            if (string.IsNullOrEmpty(text)) return;
            string upper = text.ToUpperInvariant();
            int cursorX = x;
            for (int i = 0; i < upper.Length; i++)
            {
                byte[] glyph = GetGlyph5x7(upper[i]);
                for (int row = 0; row < 7; row++)
                {
                    byte bits = glyph[row];
                    int py = y + (6 - row) * scale;
                    for (int col = 0; col < 5; col++)
                    {
                        if ((bits & (1 << (4 - col))) == 0) continue;
                        int px = cursorX + col * scale;
                        for (int sy = 0; sy < scale; sy++)
                        {
                            int yy = py + sy;
                            if (yy < 0 || yy >= tex.height) continue;
                            for (int sx = 0; sx < scale; sx++)
                            {
                                int xx = px + sx;
                                if (xx >= 0 && xx < tex.width)
                                {
                                    tex.SetPixel(xx, yy, color);
                                }
                            }
                        }
                    }
                }
                cursorX += 6 * scale;
                if (cursorX + 6 * scale > tex.width) break;
            }
        }

        private static byte[] GetGlyph5x7(char c)
        {
            switch (c)
            {
                case 'A': return new byte[] { 0x0E, 0x11, 0x11, 0x1F, 0x11, 0x11, 0x11 };
                case 'B': return new byte[] { 0x1E, 0x11, 0x11, 0x1E, 0x11, 0x11, 0x1E };
                case 'C': return new byte[] { 0x0E, 0x11, 0x10, 0x10, 0x10, 0x11, 0x0E };
                case 'D': return new byte[] { 0x1E, 0x11, 0x11, 0x11, 0x11, 0x11, 0x1E };
                case 'E': return new byte[] { 0x1F, 0x10, 0x10, 0x1E, 0x10, 0x10, 0x1F };
                case 'F': return new byte[] { 0x1F, 0x10, 0x10, 0x1E, 0x10, 0x10, 0x10 };
                case 'G': return new byte[] { 0x0E, 0x11, 0x10, 0x17, 0x11, 0x11, 0x0F };
                case 'H': return new byte[] { 0x11, 0x11, 0x11, 0x1F, 0x11, 0x11, 0x11 };
                case 'I': return new byte[] { 0x0E, 0x04, 0x04, 0x04, 0x04, 0x04, 0x0E };
                case 'J': return new byte[] { 0x07, 0x02, 0x02, 0x02, 0x02, 0x12, 0x0C };
                case 'K': return new byte[] { 0x11, 0x12, 0x14, 0x18, 0x14, 0x12, 0x11 };
                case 'L': return new byte[] { 0x10, 0x10, 0x10, 0x10, 0x10, 0x10, 0x1F };
                case 'M': return new byte[] { 0x11, 0x1B, 0x15, 0x15, 0x11, 0x11, 0x11 };
                case 'N': return new byte[] { 0x11, 0x19, 0x15, 0x13, 0x11, 0x11, 0x11 };
                case 'O': return new byte[] { 0x0E, 0x11, 0x11, 0x11, 0x11, 0x11, 0x0E };
                case 'P': return new byte[] { 0x1E, 0x11, 0x11, 0x1E, 0x10, 0x10, 0x10 };
                case 'Q': return new byte[] { 0x0E, 0x11, 0x11, 0x11, 0x15, 0x12, 0x0D };
                case 'R': return new byte[] { 0x1E, 0x11, 0x11, 0x1E, 0x14, 0x12, 0x11 };
                case 'S': return new byte[] { 0x0F, 0x10, 0x10, 0x0E, 0x01, 0x01, 0x1E };
                case 'T': return new byte[] { 0x1F, 0x04, 0x04, 0x04, 0x04, 0x04, 0x04 };
                case 'U': return new byte[] { 0x11, 0x11, 0x11, 0x11, 0x11, 0x11, 0x0E };
                case 'V': return new byte[] { 0x11, 0x11, 0x11, 0x11, 0x11, 0x0A, 0x04 };
                case 'W': return new byte[] { 0x11, 0x11, 0x11, 0x15, 0x15, 0x1B, 0x11 };
                case 'X': return new byte[] { 0x11, 0x11, 0x0A, 0x04, 0x0A, 0x11, 0x11 };
                case 'Y': return new byte[] { 0x11, 0x11, 0x0A, 0x04, 0x04, 0x04, 0x04 };
                case 'Z': return new byte[] { 0x1F, 0x01, 0x02, 0x04, 0x08, 0x10, 0x1F };
                case '0': return new byte[] { 0x0E, 0x11, 0x13, 0x15, 0x19, 0x11, 0x0E };
                case '1': return new byte[] { 0x04, 0x0C, 0x04, 0x04, 0x04, 0x04, 0x0E };
                case '2': return new byte[] { 0x0E, 0x11, 0x01, 0x06, 0x08, 0x10, 0x1F };
                case '3': return new byte[] { 0x1E, 0x01, 0x01, 0x0E, 0x01, 0x01, 0x1E };
                case '4': return new byte[] { 0x02, 0x06, 0x0A, 0x12, 0x1F, 0x02, 0x02 };
                case '5': return new byte[] { 0x1F, 0x10, 0x1E, 0x01, 0x01, 0x11, 0x0E };
                case '6': return new byte[] { 0x06, 0x08, 0x10, 0x1E, 0x11, 0x11, 0x0E };
                case '7': return new byte[] { 0x1F, 0x01, 0x02, 0x04, 0x08, 0x08, 0x08 };
                case '8': return new byte[] { 0x0E, 0x11, 0x11, 0x0E, 0x11, 0x11, 0x0E };
                case '9': return new byte[] { 0x0E, 0x11, 0x11, 0x0F, 0x01, 0x02, 0x0C };
                case '.': return new byte[] { 0x00, 0x00, 0x00, 0x00, 0x00, 0x0C, 0x0C };
                case ',': return new byte[] { 0x00, 0x00, 0x00, 0x00, 0x04, 0x04, 0x08 };
                case ':': return new byte[] { 0x00, 0x0C, 0x0C, 0x00, 0x0C, 0x0C, 0x00 };
                case '-': return new byte[] { 0x00, 0x00, 0x00, 0x1F, 0x00, 0x00, 0x00 };
                case '+': return new byte[] { 0x00, 0x04, 0x04, 0x1F, 0x04, 0x04, 0x00 };
                case '=': return new byte[] { 0x00, 0x00, 0x1F, 0x00, 0x1F, 0x00, 0x00 };
                case '_': return new byte[] { 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x1F };
                case '|': return new byte[] { 0x04, 0x04, 0x04, 0x04, 0x04, 0x04, 0x04 };
                case '/': return new byte[] { 0x01, 0x02, 0x02, 0x04, 0x08, 0x08, 0x10 };
                case '(': return new byte[] { 0x02, 0x04, 0x08, 0x08, 0x08, 0x04, 0x02 };
                case ')': return new byte[] { 0x08, 0x04, 0x02, 0x02, 0x02, 0x04, 0x08 };
                case '[': return new byte[] { 0x0E, 0x08, 0x08, 0x08, 0x08, 0x08, 0x0E };
                case ']': return new byte[] { 0x0E, 0x02, 0x02, 0x02, 0x02, 0x02, 0x0E };
                default: return new byte[] { 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00 };
            }
        }

        #endregion

        #region Hierarchy & CLI Helpers

        private static List<ArtPreviewEntry> FilterEntriesForGroup(
            List<ArtPreviewEntry> allEntries,
            string group,
            string filter,
            bool skipVariants)
        {
            var result = new List<ArtPreviewEntry>();
            for (int i = 0; i < allEntries.Count; i++)
            {
                ArtPreviewEntry e = allEntries[i];
                if (e == null || e.IsCombinedMechPreset || e.Prefab == null)
                {
                    continue;
                }
                if (e.Category == ArtAssetCategory.Combined
                    || e.Category == ArtAssetCategory.StepPreview
                    || e.Category == ArtAssetCategory.EnvironmentLandmark)
                {
                    continue;
                }

                bool groupMatch = false;
                if (string.Equals(group, "mch", StringComparison.OrdinalIgnoreCase))
                {
                    groupMatch = e.Category == ArtAssetCategory.Machine;
                }
                else if (string.Equals(group, "weapons", StringComparison.OrdinalIgnoreCase))
                {
                    groupMatch = e.Category == ArtAssetCategory.WeaponModule;
                }
                else if (string.Equals(group, "bld", StringComparison.OrdinalIgnoreCase))
                {
                    groupMatch = e.Category == ArtAssetCategory.Building || e.Category == ArtAssetCategory.LogisticsItem;
                }
                else if (string.Equals(group, "enm_bos", StringComparison.OrdinalIgnoreCase))
                {
                    groupMatch = e.Category == ArtAssetCategory.Enemy || e.Category == ArtAssetCategory.Boss;
                }

                if (!groupMatch)
                {
                    continue;
                }

                string assetId = Path.GetFileNameWithoutExtension(e.AssetPath);
                if (skipVariants && (assetId.EndsWith("_morph", StringComparison.OrdinalIgnoreCase)
                                     || assetId.EndsWith("_nozzle", StringComparison.OrdinalIgnoreCase)
                                     || assetId.EndsWith("_coil", StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                if (!string.IsNullOrEmpty(filter) && assetId.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0)
                {
                    continue;
                }

                if (!HasJointOrMultipart(e.Prefab))
                {
                    continue;
                }

                result.Add(e);
            }

            result.Sort((a, b) => string.Compare(
                Path.GetFileNameWithoutExtension(a.AssetPath),
                Path.GetFileNameWithoutExtension(b.AssetPath),
                StringComparison.OrdinalIgnoreCase));
            return result;
        }

        private static bool HasJointOrMultipart(GameObject prefab)
        {
            if (prefab == null) return false;
            int mfCount = 0;
            foreach (Transform t in prefab.GetComponentsInChildren<Transform>(true))
            {
                if (t == null) continue;
                if (t.name.StartsWith("j_", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
                MeshFilter mf = t.GetComponent<MeshFilter>();
                if (mf != null && mf.sharedMesh != null)
                {
                    mfCount++;
                }
            }
            return mfCount >= 2;
        }

        private static List<Transform> CollectJointNodes(Transform root)
        {
            var list = new List<Transform>();
            foreach (Transform t in root.GetComponentsInChildren<Transform>(true))
            {
                if (t != null && t != root && t.name.StartsWith("j_", StringComparison.OrdinalIgnoreCase))
                {
                    list.Add(t);
                }
            }
            return list;
        }

        private static bool HasJointContaining(List<Transform> joints, string token)
        {
            for (int i = 0; i < joints.Count; i++)
            {
                if (joints[i].name.IndexOf(token, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return true;
                }
            }
            return false;
        }

        private static bool DetectHullMeshAboveTurretYaw(Transform root)
        {
            Transform yaw = FindTransformDeep(root, "j_turret_yaw");
            if (yaw == null)
            {
                return false;
            }
            Transform cur = yaw.parent;
            while (cur != null && cur != root)
            {
                if (string.Equals(cur.name, "p_hull", StringComparison.OrdinalIgnoreCase))
                {
                    MeshFilter mf = cur.GetComponent<MeshFilter>();
                    if (mf != null && mf.sharedMesh != null)
                    {
                        return true;
                    }
                }
                cur = cur.parent;
            }
            return false;
        }

        private static void CollectDirectAndChildMeshes(Transform joint, List<string> outNames)
        {
            foreach (MeshFilter mf in joint.GetComponentsInChildren<MeshFilter>(true))
            {
                if (mf != null && mf.sharedMesh != null)
                {
                    outNames.Add(mf.gameObject.name);
                }
            }
        }

        private static string BuildRelativePath(Transform node, Transform root)
        {
            var parts = new List<string>(6);
            Transform cur = node;
            while (cur != null && cur != root)
            {
                parts.Add(cur.name);
                cur = cur.parent;
            }
            parts.Reverse();
            return string.Join("/", parts);
        }

        private static Transform FindTransformDeep(Transform root, string exactName)
        {
            if (root == null) return null;
            foreach (Transform t in root.GetComponentsInChildren<Transform>(true))
            {
                if (t != null && string.Equals(t.name, exactName, StringComparison.OrdinalIgnoreCase))
                {
                    return t;
                }
            }
            return null;
        }

        private static bool IsDescendantOf(Transform child, Transform ancestor)
        {
            Transform cur = child;
            while (cur != null)
            {
                if (ReferenceEquals(cur, ancestor)) return true;
                cur = cur.parent;
            }
            return false;
        }

        private static List<string> ResolveGroups(string arg)
        {
            var outList = new List<string>();
            if (string.IsNullOrWhiteSpace(arg) || string.Equals(arg.Trim(), "all", StringComparison.OrdinalIgnoreCase))
            {
                outList.AddRange(AllGroups);
                return outList;
            }
            string[] tokens = arg.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < tokens.Length; i++)
            {
                string t = tokens[i].Trim().ToLowerInvariant();
                if (!outList.Contains(t))
                {
                    outList.Add(t);
                }
            }
            return outList;
        }

        private static string ReadCmdArg(string key, string fallback)
        {
            string[] args = Environment.GetCommandLineArgs();
            for (int i = 0; i < args.Length - 1; i++)
            {
                if (string.Equals(args[i], key, StringComparison.OrdinalIgnoreCase))
                {
                    return args[i + 1];
                }
            }
            return fallback;
        }

        private static bool HasCmdFlag(string key)
        {
            string[] args = Environment.GetCommandLineArgs();
            for (int i = 0; i < args.Length; i++)
            {
                if (string.Equals(args[i], key, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            return false;
        }

        private static int ParseIntArg(string key, int fallback)
        {
            string raw = ReadCmdArg(key, string.Empty);
            return int.TryParse(raw, out int v) && v > 0 ? v : fallback;
        }

        #endregion
    }
}
#endif
