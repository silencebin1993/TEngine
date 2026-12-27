using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BinGames.EditorTools.FeatureArt;
using BinGames.Presentation;
using BinGames.PresentationLab.ArtPreview;
using GameLogic.ArtBinding;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;

namespace BinGames.EditorTools.QA
{
    /// <summary>
    /// 全槽位运行期契约自检与真机离屏 ArtPreview 拍照工具（纯命令行 -executeMethod 入口，不注册菜单项）。
    /// </summary>
    public static class FeatureArtFullCatalogSmokeCheck
    {
        const string RawRoot = "Assets/GameRes/Raw";
        const string DefaultReportPath = "f:/Project/BinGames/production/qa/evidence/art_landing_m1/full_catalog_smoke_report.json";
        const string PreviewScenePath = "Assets/PresentationLab/Scenes/ArtPreview.unity";
        const int ShotSize = 1024;

        [Serializable]
        sealed class SmokeReport
        {
            public string generatedAtUtc;
            public bool ok;
            public bool onlyBound;
            public bool onlyRequired;
            public bool requireAll659;
            public int totalActiveSlots;
            public int totalBoundSlots;
            public int checkedSlots;
            public int passedSlots;
            public int failedSlots;
            public List<string> missingRequiredKeys = new List<string>();
            public List<SlotResult> results = new List<SlotResult>();
        }

        [Serializable]
        sealed class SlotResult
        {
            public string id;
            public string key;
            public string bindKind;
            public string location;
            public bool ok;
            public string assetPath;
            public int parts;
            public int triangles;
            public int auxMaterials;
            public float unitScaleMul;
            public string boundsSize;
            public string boundsMin;
            public List<string> sockets = new List<string>();
            public List<string> joints = new List<string>();
            public List<string> errors = new List<string>();
        }

        /// <summary>
        /// 命令行入口：支持 <c>-onlyBound</c>、<c>-onlyRequired</c>、<c>-requireKeys "k1;k2;..."</c>、<c>-requireAll659</c>、<c>-reportPath &lt;path&gt;</c>。
        /// 全部通过打印 <c>[FULL_CATALOG_SMOKE_OK]</c> 并退出 0，否则打印 <c>[FULL_CATALOG_SMOKE_FAIL]</c> 并退出 1。
        /// </summary>
        public static void RunFromCommandLine()
        {
            var onlyBound = HasFlag("-onlyBound");
            var onlyRequired = HasFlag("-onlyRequired");
            var requireAll659 = HasFlag("-requireAll659");
            var requireKeysArg = ReadCommandLineValue("-requireKeys");
            var reportPath = ReadCommandLineValue("-reportPath");
            if (string.IsNullOrWhiteSpace(reportPath))
            {
                reportPath = DefaultReportPath;
            }

            var requiredKeys = new List<string>();
            if (!string.IsNullOrWhiteSpace(requireKeysArg))
            {
                foreach (var k in requireKeysArg.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    var t = k.Trim();
                    if (!string.IsNullOrEmpty(t) && !requiredKeys.Contains(t, StringComparer.OrdinalIgnoreCase))
                    {
                        requiredKeys.Add(t);
                    }
                }
            }

            if (onlyRequired && requiredKeys.Count == 0)
            {
                Debug.LogError("[FULL_CATALOG_SMOKE_FAIL] 使用 -onlyRequired 时必须同时指定非空的 -requireKeys。");
                ExitBatch(1);
                return;
            }

            AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);

            var catalog = FeatureArtCatalogIO.Load();
            var activeSlots = (catalog?.slots ?? new List<FeatureArtSlot>())
                .Where(s => s != null && !s.retired)
                .ToList();
            var rawIndex = BuildRawAssetIndex();

            var report = new SmokeReport
            {
                generatedAtUtc = DateTime.UtcNow.ToString("o"),
                onlyBound = onlyBound,
                onlyRequired = onlyRequired,
                requireAll659 = requireAll659,
                totalActiveSlots = activeSlots.Count,
                totalBoundSlots = activeSlots.Count(s => !string.IsNullOrEmpty(s.location)),
            };

            var reqSet = new HashSet<string>(requiredKeys, StringComparer.OrdinalIgnoreCase);
            var passedKeyHits = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var slot in activeSlots)
            {
                var isBound = !string.IsNullOrEmpty(slot.location);
                var isRequired = reqSet.Contains(slot.key ?? "")
                                 || reqSet.Contains(slot.id ?? "")
                                 || (isBound && reqSet.Contains(slot.location));

                if (onlyRequired && !isRequired && !requireAll659)
                {
                    continue;
                }

                if (onlyBound && !isBound && !isRequired && !requireAll659)
                {
                    continue;
                }

                if (!isBound)
                {
                    if (requireAll659 || isRequired)
                    {
                        var miss = new SlotResult
                        {
                            id = slot.id,
                            key = slot.key,
                            bindKind = slot.bindKind,
                            location = slot.location ?? "",
                            ok = false,
                        };
                        miss.errors.Add("槽位未绑定（location 为空）。");
                        report.results.Add(miss);
                        report.checkedSlots++;
                        report.failedSlots++;
                    }
                    continue;
                }

                var result = ValidateSlot(slot, rawIndex);
                report.results.Add(result);
                report.checkedSlots++;
                if (result.ok)
                {
                    report.passedSlots++;
                    if (!string.IsNullOrEmpty(slot.key)) passedKeyHits.Add(slot.key);
                    if (!string.IsNullOrEmpty(slot.id)) passedKeyHits.Add(slot.id);
                    if (!string.IsNullOrEmpty(slot.location)) passedKeyHits.Add(slot.location);
                }
                else
                {
                    report.failedSlots++;
                }
            }

            if (requireAll659 && activeSlots.Count < 659)
            {
                report.missingRequiredKeys.Add($"[TOTAL_ACTIVE_SLOTS={activeSlots.Count} < 659]");
            }

            foreach (var rk in requiredKeys)
            {
                if (!passedKeyHits.Contains(rk))
                {
                    report.missingRequiredKeys.Add(rk);
                }
            }

            report.ok = report.failedSlots == 0 && report.missingRequiredKeys.Count == 0 && (!requireAll659 || report.checkedSlots >= 659);

            try
            {
                var parent = Path.GetDirectoryName(reportPath);
                if (!string.IsNullOrEmpty(parent))
                {
                    Directory.CreateDirectory(parent);
                }
                File.WriteAllText(reportPath, JsonUtility.ToJson(report, true));
            }
            catch (Exception e)
            {
                Debug.LogError($"[FULL_CATALOG_SMOKE_FAIL] 写入报告失败（{reportPath}）：{e.Message}");
                ExitBatch(1);
                return;
            }

            if (report.ok)
            {
                Debug.Log(
                    $"[FULL_CATALOG_SMOKE_OK] checked={report.checkedSlots} passed={report.passedSlots} " +
                    $"failed={report.failedSlots} bound={report.totalBoundSlots}/{report.totalActiveSlots} report={reportPath}");
                ExitBatch(0);
            }
            else
            {
                foreach (var r in report.results.Where(x => !x.ok))
                {
                    Debug.LogError($"[FULL_CATALOG_SMOKE_FAIL] slot={r.id} ({r.bindKind}/{r.location}): {string.Join(" | ", r.errors)}");
                }
                foreach (var mk in report.missingRequiredKeys)
                {
                    Debug.LogError($"[FULL_CATALOG_SMOKE_FAIL] 必需键缺失或未通过：{mk}");
                }
                Debug.LogError(
                    $"[FULL_CATALOG_SMOKE_FAIL] checked={report.checkedSlots} passed={report.passedSlots} " +
                    $"failed={report.failedSlots} missingRequired={report.missingRequiredKeys.Count} report={reportPath}");
                ExitBatch(1);
            }
        }

        /// <summary>
        /// 命令行离屏拍照入口：严格只读打开 <c>Assets/PresentationLab/Scenes/ArtPreview.unity</c>，
        /// 原样复用其 StudioThreePoint 灯光参数（不修改灯光亮度，不保存场景），对 <c>-packages "dir1;dir2"</c>
        /// 各渲染 045° 前左 3/4 与 225° 后右 3/4 的 1024x1024 PNG 到 <c>-outDir</c>。
        /// </summary>
        public static void RenderPreviewShotsFromCommandLine()
        {
            var packagesArg = ReadCommandLineValue("-packages");
            var outDir = ReadCommandLineValue("-outDir");
            if (string.IsNullOrWhiteSpace(packagesArg) || string.IsNullOrWhiteSpace(outDir))
            {
                Debug.LogError("[UNITY_PREVIEW_SHOTS_FAIL] 需要同时指定 -packages 和 -outDir。");
                ExitBatch(1);
                return;
            }

            if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null)
            {
                Debug.LogError("[UNITY_PREVIEW_SHOTS_FAIL] 当前为 Null 图形设备（可能误传了 -nographics），无法进行真机离屏渲染。");
                ExitBatch(1);
                return;
            }

            var packages = packagesArg
                .Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(NormalizeToAssetPath)
                .Where(p => !string.IsNullOrEmpty(p))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (packages.Count == 0)
            {
                Debug.LogError("[UNITY_PREVIEW_SHOTS_FAIL] -packages 未包含有效包路径。");
                ExitBatch(1);
                return;
            }

            if (!File.Exists(AbsFromAsset(PreviewScenePath)))
            {
                Debug.LogError($"[UNITY_PREVIEW_SHOTS_FAIL] 场景不存在：{PreviewScenePath}");
                ExitBatch(1);
                return;
            }

            Directory.CreateDirectory(outDir);

            // 只读打开现有正式预览场景，绝不 SaveScene
            EditorSceneManager.OpenScene(PreviewScenePath, OpenSceneMode.Single);

            // 原样读取 StudioThreePoint 灯光与相机配置
            var sunYaw = -35f;
            var sunPitch = 50f;
            var sunIntensity = 1.6f;
            var castShadows = true;
            var selfReceiveShadows = false;
            var fov = 38f;
            var nearClip = 0.05f;
            var farClip = 600f;
            var bgColor = new Color(0.14f, 0.155f, 0.175f, 1f);

            var stage = UnityEngine.Object.FindFirstObjectByType<ArtPreviewStageController>();
            if (stage != null)
            {
                sunYaw = stage.SunYaw;
                sunPitch = stage.SunPitch;
                sunIntensity = stage.SunIntensity;
                castShadows = stage.CastShadows;
                selfReceiveShadows = stage.SelfReceiveShadows;
                // 停用舞台控制器避免它自动加载无关预览模型或运行 OnGUI；随后按原参数 1:1 复原灯光
                stage.enabled = false;
            }

            var sceneCam = Camera.main;
            if (sceneCam != null)
            {
                fov = sceneCam.fieldOfView;
                nearClip = sceneCam.nearClipPlane;
                farClip = sceneCam.farClipPlane;
                bgColor = sceneCam.backgroundColor;
            }

            var rigRoot = new GameObject("__PreviewShotRig") { hideFlags = HideFlags.DontSave };
            var tempMaterials = new List<Material>();
            var rt = new RenderTexture(ShotSize, ShotSize, 24, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
            var tex = new Texture2D(ShotSize, ShotSize, TextureFormat.RGB24, false, false);
            var failed = false;

            try
            {
                // 1:1 复刻 ArtPreviewStageController StudioThreePoint 三点光（严禁魔改提亮）
                CreateDirectionalLight(rigRoot.transform, "KeyLight", new Color(1.0f, 0.97f, 0.93f), sunIntensity,
                    Quaternion.Euler(sunPitch, sunYaw, 0f), castShadows ? LightShadows.Soft : LightShadows.None, 0.02f, 0.2f);
                CreateDirectionalLight(rigRoot.transform, "FillLight", new Color(0.72f, 0.84f, 1.0f), 0.58f,
                    Quaternion.Euler(28f, sunYaw + 135f, 0f), LightShadows.None, 0f, 0f);
                CreateDirectionalLight(rigRoot.transform, "RimLight", new Color(0.95f, 0.97f, 1.0f), 0.45f,
                    Quaternion.Euler(22f, sunYaw + 180f, 0f), LightShadows.None, 0f, 0f);

                // 中性接影地面（与 ArtPreviewStageController.RebuildGroundAndGrid 保持一致）
                var ground = GameObject.CreatePrimitive(PrimitiveType.Cube);
                ground.name = "ShotGround";
                ground.transform.SetParent(rigRoot.transform, false);
                ground.transform.localPosition = new Vector3(0f, -0.05f, 0f);
                ground.transform.localScale = new Vector3(48f, 0.1f, 48f);
                ground.hideFlags = HideFlags.DontSave;
                var col = ground.GetComponent<Collider>();
                if (col != null) UnityEngine.Object.DestroyImmediate(col);
                var groundRenderer = ground.GetComponent<MeshRenderer>();
                var litShader = PresentationMaterials.FindShader(PresentationMaterialUse.Lit);
                var groundMat = new Material(litShader) { hideFlags = HideFlags.DontSave };
                if (groundMat.HasProperty("_BaseColor")) groundMat.SetColor("_BaseColor", new Color(0.20f, 0.215f, 0.235f, 1f));
                if (groundMat.HasProperty("_Color")) groundMat.SetColor("_Color", new Color(0.20f, 0.215f, 0.235f, 1f));
                if (groundMat.HasProperty("_Smoothness")) groundMat.SetFloat("_Smoothness", 0.15f);
                tempMaterials.Add(groundMat);
                groundRenderer.sharedMaterial = groundMat;
                groundRenderer.receiveShadows = true;
                groundRenderer.shadowCastingMode = ShadowCastingMode.Off;

                var camGo = new GameObject("ShotCamera") { hideFlags = HideFlags.DontSave };
                camGo.transform.SetParent(rigRoot.transform, false);
                var cam = camGo.AddComponent<Camera>();
                cam.fieldOfView = fov;
                cam.nearClipPlane = nearClip;
                cam.farClipPlane = farClip;
                cam.clearFlags = CameraClearFlags.SolidColor;
                cam.backgroundColor = bgColor;
                cam.targetTexture = rt;
                cam.allowHDR = false;

                var angles = new[] { (Tag: "045", AzimuthDeg: 45f), (Tag: "225", AzimuthDeg: 225f) };
                foreach (var pkgDir in packages)
                {
                    var canonical = Path.GetFileName(pkgDir);
                    var modelAssetPath = FindPreviewAssetPath(pkgDir, canonical);
                    if (string.IsNullOrEmpty(modelAssetPath))
                    {
                        Debug.LogError($"[UNITY_PREVIEW_SHOTS_FAIL] 未找到可渲染资产：{pkgDir}/{canonical}.prefab");
                        failed = true;
                        continue;
                    }

                    var srcAsset = AssetDatabase.LoadAssetAtPath<GameObject>(modelAssetPath);
                    if (srcAsset == null)
                    {
                        Debug.LogError($"[UNITY_PREVIEW_SHOTS_FAIL] 加载资产失败：{modelAssetPath}");
                        failed = true;
                        continue;
                    }

                    var instance = UnityEngine.Object.Instantiate(srcAsset);
                    instance.name = canonical + "_ShotInstance";
                    instance.hideFlags = HideFlags.DontSave;
                    instance.transform.position = Vector3.zero;
                    instance.transform.rotation = Quaternion.identity;
                    instance.transform.localScale = Vector3.one;

                    try
                    {
                        var renderers = instance.GetComponentsInChildren<MeshRenderer>(true);
                        if (renderers.Length == 0)
                        {
                            Debug.LogError($"[UNITY_PREVIEW_SHOTS_FAIL] {canonical} 无 MeshRenderer。");
                            failed = true;
                            continue;
                        }

                        var hasBounds = false;
                        var bounds = new Bounds();
                        foreach (var r in renderers)
                        {
                            r.shadowCastingMode = castShadows ? ShadowCastingMode.On : ShadowCastingMode.Off;
                            r.receiveShadows = castShadows && selfReceiveShadows;
                            if (!hasBounds)
                            {
                                bounds = r.bounds;
                                hasBounds = true;
                            }
                            else
                            {
                                bounds.Encapsulate(r.bounds);
                            }
                        }

                        var radius = Mathf.Max(0.25f, bounds.extents.magnitude);
                        var halfFovRad = Mathf.Deg2Rad * (fov * 0.5f);
                        var dist = (radius / Mathf.Max(0.1f, Mathf.Sin(halfFovRad))) * 1.18f;
                        var pitchRad = Mathf.Deg2Rad * 30f;

                        foreach (var angle in angles)
                        {
                            var azRad = Mathf.Deg2Rad * angle.AzimuthDeg;
                            var dir = new Vector3(
                                Mathf.Cos(pitchRad) * Mathf.Cos(azRad),
                                Mathf.Sin(pitchRad),
                                Mathf.Cos(pitchRad) * Mathf.Sin(azRad));
                            cam.transform.position = bounds.center + dir * dist;
                            cam.transform.LookAt(bounds.center, Vector3.up);

                            var prevActive = RenderTexture.active;
                            RenderTexture.active = rt;
                            cam.Render();
                            tex.ReadPixels(new Rect(0, 0, ShotSize, ShotSize), 0, 0);
                            tex.Apply();
                            RenderTexture.active = prevActive;

                            if (!HasNonUniformPixels(tex, out var minLuma, out var maxLuma))
                            {
                                Debug.LogError($"[UNITY_PREVIEW_SHOTS_FAIL] {canonical}_{angle.Tag} 渲染画面异常（近纯色/全黑，luma=[{minLuma:F3},{maxLuma:F3}]）。");
                                failed = true;
                                continue;
                            }

                            var outPath = Path.Combine(outDir, $"{canonical}_{angle.Tag}.png");
                            File.WriteAllBytes(outPath, tex.EncodeToPNG());
                            Debug.Log($"[UNITY_PREVIEW_SHOT] saved={outPath} size={ShotSize}x{ShotSize} luma=[{minLuma:F3},{maxLuma:F3}]");
                        }
                    }
                    finally
                    {
                        UnityEngine.Object.DestroyImmediate(instance);
                    }
                }
            }
            catch (Exception e)
            {
                Debug.LogError($"[UNITY_PREVIEW_SHOTS_FAIL] 离屏渲染异常：{e}");
                failed = true;
            }
            finally
            {
                foreach (var m in tempMaterials)
                {
                    if (m != null) UnityEngine.Object.DestroyImmediate(m);
                }
                UnityEngine.Object.DestroyImmediate(rigRoot);
                RenderTexture.active = null;
                rt.Release();
                UnityEngine.Object.DestroyImmediate(rt);
                UnityEngine.Object.DestroyImmediate(tex);
            }

            if (failed)
            {
                Debug.LogError("[UNITY_PREVIEW_SHOTS_FAIL] 离屏截图存在失败项。");
                ExitBatch(1);
                return;
            }

            Debug.Log($"[UNITY_PREVIEW_SHOTS_OK] 已输出 {packages.Count * 2} 张真机渲染图到 {outDir}");
            ExitBatch(0);
        }

        static SlotResult ValidateSlot(FeatureArtSlot slot, Dictionary<string, List<string>> rawIndex)
        {
            var res = new SlotResult
            {
                id = slot.id,
                key = slot.key,
                bindKind = slot.bindKind,
                location = slot.location,
                ok = true,
            };

            if (!rawIndex.TryGetValue(slot.location, out var candidates) || candidates.Count == 0)
            {
                res.ok = false;
                res.errors.Add($"在 {RawRoot} 下找不到 location={slot.location} 对应的资产。");
                return res;
            }

            var path = PickBestAssetPath(candidates, slot.bindKind);
            res.assetPath = path;

            switch (slot.bindKind)
            {
                case "InstancedMesh":
                    ValidateInstancedMesh(slot, path, res);
                    break;
                case "Image":
                    if (AssetDatabase.LoadAssetAtPath<Sprite>(path) == null &&
                        AssetDatabase.LoadAssetAtPath<Texture2D>(path) == null)
                    {
                        res.errors.Add($"无法作为 Sprite/Texture2D 加载：{path}");
                    }
                    break;
                case "Texture":
                    if (AssetDatabase.LoadAssetAtPath<Texture2D>(path) == null)
                    {
                        res.errors.Add($"无法作为 Texture2D 加载：{path}");
                    }
                    break;
                case "MaterialOverride":
                    var mat = AssetDatabase.LoadAssetAtPath<Material>(path);
                    if (mat == null)
                    {
                        res.errors.Add($"无法作为 Material 加载：{path}");
                    }
                    else
                    {
                        if (!IsAllowedShader(mat.shader))
                        {
                            res.errors.Add($"材质 {mat.name} 着色器不合规：{(mat.shader != null ? mat.shader.name : "null")}");
                        }
                        if (!mat.enableInstancing)
                        {
                            res.errors.Add($"材质 {mat.name} 未开启 enableInstancing。");
                        }
                    }
                    break;
                case "PooledPrefab":
                    var pooled = AssetDatabase.LoadAssetAtPath<GameObject>(path);
                    if (pooled == null)
                    {
                        res.errors.Add($"无法作为 GameObject 加载：{path}");
                    }
                    else
                    {
                        foreach (var r in pooled.GetComponentsInChildren<Renderer>(true))
                        {
                            foreach (var m in r.sharedMaterials)
                            {
                                if (m == null || !IsAllowedShader(m.shader))
                                {
                                    res.errors.Add($"节点 {r.name} 存在空材质或异常着色器。");
                                }
                            }
                        }
                    }
                    break;
            }

            res.ok = res.errors.Count == 0;
            return res;
        }

        static void ValidateInstancedMesh(FeatureArtSlot slot, string path, SlotResult res)
        {
            var go = AssetDatabase.LoadAssetAtPath<GameObject>(path);
            if (go != null)
            {
                var bp = FeatureArtPrefabBlueprint.FromPrefab(slot.location, go, IsAllowedShader, out var bpErr);
                if (bp == null)
                {
                    res.errors.Add($"Blueprint 校验失败：{bpErr}");
                    return;
                }

                res.parts = bp.Parts.Count;
                res.triangles = bp.TotalTriangles;
                res.unitScaleMul = bp.UnitScaleMul;
                res.boundsSize = bp.CombinedBounds.size.ToString("F4");
                res.boundsMin = bp.CombinedBounds.min.ToString("F4");
                foreach (var skt in bp.Sockets) res.sockets.Add(skt.Name);
                foreach (var jnt in bp.Joints) res.joints.Add(jnt.Name);

                var seenMats = new HashSet<Material>();
                var cLower = (slot.location ?? "").ToLowerInvariant();
                foreach (var p in bp.Parts)
                {
                    foreach (var m in p.Materials)
                    {
                        if (!seenMats.Add(m)) continue;
                        if (!m.enableInstancing)
                        {
                            res.errors.Add($"材质 {m.name} 未开启 enableInstancing。");
                        }
                        var mLower = (m.name ?? "").ToLowerInvariant();
                        if (mLower.StartsWith("aux_", StringComparison.Ordinal)
                            || mLower.StartsWith("kit_", StringComparison.Ordinal)
                            || mLower.StartsWith(cLower + "_aux_", StringComparison.Ordinal)
                            || mLower.StartsWith(cLower + "_kit_", StringComparison.Ordinal))
                        {
                            res.auxMaterials++;
                        }
                    }
                }

                // 核查整包贴图 meta（DefaultTexturePlatform BC7/CompressedHQ + cq>=100 + Aniso>=8 + NormalMap + 线性 sRGB=0）及禁入脏文件
                var pkgDir = Path.GetDirectoryName(path)?.Replace('\\', '/');
                if (!string.IsNullOrEmpty(pkgDir))
                {
                    ValidatePackageTextureImporters(pkgDir, Path.GetFileNameWithoutExtension(path), res);
                }

                return;
            }

            var mesh = AssetDatabase.LoadAssetAtPath<Mesh>(path);
            if (mesh != null)
            {
                res.parts = 1;
                var tris = 0;
                for (var s = 0; s < mesh.subMeshCount; s++) tris += (int)(mesh.GetIndexCount(s) / 3);
                res.triangles = tris;
                res.unitScaleMul = FeatureArtVisualBinder.ComputeUnitScaleMul(mesh);
                res.boundsSize = mesh.bounds.size.ToString("F4");
                res.boundsMin = mesh.bounds.min.ToString("F4");
                return;
            }

            res.errors.Add($"InstancedMesh 资产既不是 GameObject 也不是 Mesh：{path}");
        }

        static void ValidatePackageTextureImporters(string pkgDir, string canonical, SlotResult res)
        {
            var absDir = AbsFromAsset(pkgDir);
            if (!Directory.Exists(absDir))
            {
                return;
            }

            foreach (var anyFile in Directory.GetFiles(absDir))
            {
                var nameLower = (Path.GetFileName(anyFile) ?? "").ToLowerInvariant();
                if (nameLower.EndsWith(".meta", StringComparison.Ordinal))
                {
                    continue;
                }

                if (nameLower.Contains("__hipoly") ||
                    nameLower.EndsWith("_curvature.png", StringComparison.Ordinal) ||
                    nameLower.EndsWith("_maps_contact_sheet.png", StringComparison.Ordinal) ||
                    nameLower.EndsWith("_contact_sheet.png", StringComparison.Ordinal))
                {
                    res.errors.Add($"正式目录混入禁止文件：{Path.GetFileName(anyFile)}");
                }
            }

            var prefix = string.IsNullOrEmpty(canonical) ? null : (canonical + "_").ToLowerInvariant();
            foreach (var file in Directory.GetFiles(absDir, "*.png"))
            {
                var fileName = Path.GetFileName(file);
                var stemLower = (Path.GetFileNameWithoutExtension(file) ?? "").ToLowerInvariant();
                var check = !string.IsNullOrEmpty(prefix) && stemLower.StartsWith(prefix, StringComparison.Ordinal)
                    ? stemLower.Substring(prefix.Length - 1)
                    : stemLower;
                var assetPath = $"{pkgDir}/{fileName}";
                var ti = AssetImporter.GetAtPath(assetPath) as TextureImporter;
                if (ti == null)
                {
                    res.errors.Add($"贴图缺少 TextureImporter：{assetPath}");
                    continue;
                }

                if (check.Contains("_normal") || check.Contains("_nor"))
                {
                    if (ti.textureType != TextureImporterType.NormalMap)
                    {
                        res.errors.Add($"法线贴图未设为 NormalMap：{fileName}（当前={ti.textureType}）");
                    }
                }
                else if (check.Contains("_metallic_smoothness") || check.Contains("_metallic") ||
                         check.Contains("_metalness") || check.Contains("_roughness") ||
                         check.Contains("_ao") || check.Contains("_occlusion"))
                {
                    if (ti.sRGBTexture)
                    {
                        res.errors.Add($"线性贴图 sRGBTexture 必须为 false：{fileName}");
                    }
                }

                if (ti.anisoLevel < 8)
                {
                    res.errors.Add($"贴图 anisoLevel={ti.anisoLevel} < 8：{fileName}");
                }

                var defaultSettings = ti.GetDefaultPlatformTextureSettings();
                if (defaultSettings.textureCompression != TextureImporterCompression.CompressedHQ ||
                    defaultSettings.compressionQuality < 100)
                {
                    res.errors.Add(
                        $"贴图 DefaultTexturePlatform 未达 BC7 HQ(100)：{fileName}（compression={defaultSettings.textureCompression}, quality={defaultSettings.compressionQuality}）");
                }
            }
        }

        static bool IsAllowedShader(Shader shader)
        {
            if (shader == null)
            {
                return false;
            }

            var name = shader.name;
            if (string.Equals(name, "Hidden/InternalErrorShader", StringComparison.Ordinal))
            {
                return false;
            }

            return (name == "Standard" && PresentationMaterials.IsBuiltIn)
                   || name == "Universal Render Pipeline/Lit"
                   || name == "BinGames/SimBioGlass"
                   || name == "BinGames/SimInstancedUnlit";
        }

        static Dictionary<string, List<string>> BuildRawAssetIndex()
        {
            var index = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            var guids = AssetDatabase.FindAssets("", new[] { RawRoot });
            for (var i = 0; i < guids.Length; i++)
            {
                var path = AssetDatabase.GUIDToAssetPath(guids[i]);
                if (string.IsNullOrEmpty(path) || AssetDatabase.IsValidFolder(path))
                {
                    continue;
                }

                var key = Path.GetFileNameWithoutExtension(path);
                if (!index.TryGetValue(key, out var list))
                {
                    index[key] = list = new List<string>();
                }
                list.Add(path.Replace('\\', '/'));
            }

            return index;
        }

        static string PickBestAssetPath(List<string> candidates, string bindKind)
        {
            if (string.Equals(bindKind, "InstancedMesh", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(bindKind, "PooledPrefab", StringComparison.OrdinalIgnoreCase))
            {
                return candidates
                    .OrderBy(p =>
                    {
                        var ext = Path.GetExtension(p).ToLowerInvariant();
                        return ext == ".prefab" ? 0 : (ext == ".fbx" || ext == ".obj" ? 1 : 2);
                    })
                    .First();
            }

            return candidates[0];
        }

        static void CreateDirectionalLight(
            Transform parent,
            string name,
            Color color,
            float intensity,
            Quaternion rotation,
            LightShadows shadows,
            float shadowBias,
            float shadowNormalBias)
        {
            var go = new GameObject(name) { hideFlags = HideFlags.DontSave };
            go.transform.SetParent(parent, false);
            go.transform.rotation = rotation;
            var l = go.AddComponent<Light>();
            l.type = LightType.Directional;
            l.color = color;
            l.intensity = intensity;
            l.shadows = shadows;
            l.shadowBias = shadowBias;
            l.shadowNormalBias = shadowNormalBias;
        }

        static string FindPreviewAssetPath(string pkgDir, string canonical)
        {
            var prefab = $"{pkgDir}/{canonical}.prefab";
            if (File.Exists(AbsFromAsset(prefab)))
            {
                return prefab;
            }

            var srcFbx = $"{pkgDir}/{canonical}_src.fbx";
            if (File.Exists(AbsFromAsset(srcFbx)))
            {
                return srcFbx;
            }

            return null;
        }

        static bool HasNonUniformPixels(Texture2D tex, out float minLuma, out float maxLuma)
        {
            var pixels = tex.GetPixels32();
            minLuma = 1f;
            maxLuma = 0f;
            for (var i = 0; i < pixels.Length; i += 17)
            {
                var p = pixels[i];
                var luma = (0.2126f * p.r + 0.7152f * p.g + 0.0722f * p.b) / 255f;
                if (luma < minLuma) minLuma = luma;
                if (luma > maxLuma) maxLuma = luma;
            }

            return (maxLuma - minLuma) > 0.02f;
        }

        static string NormalizeToAssetPath(string raw)
        {
            var p = (raw ?? "").Replace('\\', '/').Trim().TrimEnd('/');
            if (string.IsNullOrEmpty(p))
            {
                return "";
            }

            if (p.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase))
            {
                return p;
            }

            var projRoot = (Directory.GetParent(Application.dataPath)?.FullName ?? "").Replace('\\', '/').TrimEnd('/') + "/";
            if (p.StartsWith(projRoot, StringComparison.OrdinalIgnoreCase))
            {
                return p.Substring(projRoot.Length);
            }

            return p;
        }

        static string AbsFromAsset(string assetPath)
        {
            var p = (assetPath ?? "").Replace('\\', '/');
            var proj = Directory.GetParent(Application.dataPath)?.FullName ?? "";
            return Path.GetFullPath(Path.Combine(proj, p));
        }

        static bool HasFlag(string flag)
        {
            var args = Environment.GetCommandLineArgs();
            for (var i = 0; i < args.Length; i++)
            {
                if (string.Equals(args[i], flag, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        static string ReadCommandLineValue(string flag)
        {
            var args = Environment.GetCommandLineArgs();
            for (var i = 0; i < args.Length - 1; i++)
            {
                if (string.Equals(args[i], flag, StringComparison.OrdinalIgnoreCase))
                {
                    return args[i + 1];
                }
            }

            return null;
        }

        static void ExitBatch(int code)
        {
            if (Application.isBatchMode)
            {
                EditorApplication.Exit(code);
            }
        }
    }
}
