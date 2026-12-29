using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using BinGames.PresentationLab.ArtPreview;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace BinGames.EditorTools.FeatureArt
{
    /// <summary>
    /// Art-Hub 与运行中桌面 Unity Editor 之间的无锁在线热桥接器：
    ///   - 通过 Library/ArtHubBridge/ 心跳与请求队列文件通讯，无需关闭 Unity 即可执行入库烘焙与步骤预览；
    ///   - 支持 "ingest"（正式整包入库 + 绑定）与 "preview"（管线各步临时导出至 _StepPreview 并在 ArtPreview 原地切模）。
    /// </summary>
    [InitializeOnLoad]
    public static class FeatureArtLiveBridge
    {
        const double EditPollIntervalSec = 0.25;
        const double PlayPollIntervalSec = 1.0;
        const double HeartbeatIntervalSec = 2.5;
        const string StepPreviewAssetRoot = "Assets/PresentationLab/ArtPreview/_StepPreview";

        static double s_nextUpdateTime;
        static double s_nextHeartbeatTime;
        static bool s_isProcessing;
        static int s_pid;
        static string s_projectPathSlash;
        static string s_bridgeRootAbs;
        static string s_requestsDirAbs;
        static string s_responsesDirAbs;
        static string s_heartbeatFileAbs;
        static string s_heartbeatTmpAbs;

        [Serializable]
        sealed class HeartbeatPayload
        {
            public int pid;
            public string updatedUtc;
            public long updatedUnixMs;
            public string projectPath;
            public string scenePath;
            public bool isPlaying;
            public int bridgeVersion = 1;
        }

        [Serializable]
        sealed class BridgeRequest
        {
            public string requestId;
            public string mode; // "ingest" | "preview"
            public string[] packages;
            public string packageDir;
            public string canonical;
            public bool selectInPreview = true;
            public bool reframeCamera;
        }

        [Serializable]
        sealed class BridgeResponse
        {
            public string requestId;
            public bool ok;
            public string mode;
            public string message;
            public string[] logs;
            public string[] prefabs;
            public bool previewSelected;
            public string finishedUtc;
        }

        static FeatureArtLiveBridge()
        {
            if (Application.isBatchMode)
            {
                return;
            }

            EnsurePathsCached();
            // 保持后台响应，避免用户切到 Art-Hub 网页点击同步时 Unity 挂起不处理桥接队列
            Application.runInBackground = true;
            EditorApplication.update -= OnEditorUpdate;
            EditorApplication.update += OnEditorUpdate;
            WriteHeartbeat();
        }

        static void EnsurePathsCached()
        {
            if (s_bridgeRootAbs != null)
            {
                return;
            }

            s_pid = Process.GetCurrentProcess().Id;
            var proj = Directory.GetParent(Application.dataPath)?.FullName ?? "";
            s_projectPathSlash = proj.Replace('\\', '/');
            s_bridgeRootAbs = Path.Combine(proj, "Library", "ArtHubBridge");
            s_requestsDirAbs = Path.Combine(s_bridgeRootAbs, "requests");
            s_responsesDirAbs = Path.Combine(s_bridgeRootAbs, "responses");
            s_heartbeatFileAbs = Path.Combine(s_bridgeRootAbs, "unity_alive.json");
            s_heartbeatTmpAbs = s_heartbeatFileAbs + ".tmp";
        }

        static string BridgeRootAbs
        {
            get
            {
                EnsurePathsCached();
                return s_bridgeRootAbs;
            }
        }

        static string RequestsDirAbs
        {
            get
            {
                EnsurePathsCached();
                return s_requestsDirAbs;
            }
        }

        static string ResponsesDirAbs
        {
            get
            {
                EnsurePathsCached();
                return s_responsesDirAbs;
            }
        }

        static string HeartbeatFileAbs
        {
            get
            {
                EnsurePathsCached();
                return s_heartbeatFileAbs;
            }
        }

        static void OnEditorUpdate()
        {
            if (Application.isBatchMode || s_isProcessing)
            {
                return;
            }

            double now = EditorApplication.timeSinceStartup;
            if (now < s_nextUpdateTime)
            {
                return;
            }

            s_nextUpdateTime = now + (EditorApplication.isPlaying ? PlayPollIntervalSec : EditPollIntervalSec);
            if (now >= s_nextHeartbeatTime)
            {
                s_nextHeartbeatTime = now + HeartbeatIntervalSec;
                WriteHeartbeat();
            }

            ProcessPendingRequests();
        }

        static void WriteHeartbeat()
        {
            try
            {
                EnsurePathsCached();
                Directory.CreateDirectory(s_bridgeRootAbs);
                var nowUtc = DateTimeOffset.UtcNow;
                var hb = new HeartbeatPayload
                {
                    pid = s_pid,
                    updatedUtc = nowUtc.ToString("O"),
                    updatedUnixMs = nowUtc.ToUnixTimeMilliseconds(),
                    projectPath = s_projectPathSlash,
                    scenePath = EditorSceneManager.GetActiveScene().path ?? "",
                    isPlaying = EditorApplication.isPlaying,
                    bridgeVersion = 1,
                };
                File.WriteAllText(s_heartbeatTmpAbs, JsonUtility.ToJson(hb, true));
                if (File.Exists(s_heartbeatFileAbs))
                {
                    File.Delete(s_heartbeatFileAbs);
                }

                File.Move(s_heartbeatTmpAbs, s_heartbeatFileAbs);
            }
            catch
            {
                // 心跳写盘失败不干扰 Editor 主线程
            }
        }

        static void ProcessPendingRequests()
        {
            var reqDir = RequestsDirAbs;
            if (!Directory.Exists(reqDir))
            {
                return;
            }

            string[] files;
            try
            {
                files = Directory.GetFiles(reqDir, "*.json");
            }
            catch
            {
                return;
            }

            if (files.Length == 0)
            {
                return;
            }

            Array.Sort(files, StringComparer.OrdinalIgnoreCase);
            s_isProcessing = true;
            try
            {
                foreach (var reqFile in files)
                {
                    HandleOneRequestFile(reqFile);
                }
            }
            finally
            {
                s_isProcessing = false;
                WriteHeartbeat();
            }
        }

        static void HandleOneRequestFile(string reqFile)
        {
            var fallbackId = Path.GetFileNameWithoutExtension(reqFile);
            BridgeRequest req = null;
            try
            {
                var raw = File.ReadAllText(reqFile);
                req = JsonUtility.FromJson<BridgeRequest>(raw);
            }
            catch (Exception e)
            {
                WriteResponse(new BridgeResponse
                {
                    requestId = fallbackId,
                    ok = false,
                    mode = "unknown",
                    message = $"解析桥接请求失败：{e.Message}",
                    logs = new[] { e.ToString() },
                    prefabs = Array.Empty<string>(),
                    finishedUtc = DateTimeOffset.UtcNow.ToString("O"),
                });
                TryDeleteFile(reqFile);
                return;
            }

            if (req == null)
            {
                TryDeleteFile(reqFile);
                return;
            }

            if (string.IsNullOrWhiteSpace(req.requestId))
            {
                req.requestId = fallbackId;
            }

            var logs = new List<string>();
            var prefabs = new List<string>();
            var ok = false;
            var msg = "";
            var previewSelected = false;

            try
            {
                AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);
                var mode = (req.mode ?? "ingest").Trim().ToLowerInvariant();
                if (mode == "preview")
                {
                    ok = ExecutePreviewRequest(req, logs, prefabs, out msg);
                }
                else if (mode == "hipoly")
                {
                    ok = ExecuteHighPolyPreviewRequest(req, logs, prefabs, out msg);
                }
                else
                {
                    ok = ExecuteIngestRequest(req, logs, prefabs, out msg);
                }

                if (ok && req.selectInPreview && prefabs.Count > 0)
                {
                    previewSelected = TryRefreshPreviewStage(prefabs[prefabs.Count - 1], req.reframeCamera);
                    if (previewSelected)
                    {
                        logs.Add($"[ArtPreview] 已原地热切换预览模型：{prefabs[prefabs.Count - 1]}");
                    }
                }
            }
            catch (Exception e)
            {
                ok = false;
                msg = e.Message;
                logs.Add("[LIVE_BRIDGE_ERROR] " + e);
                Debug.LogError("[FeatureArtLiveBridge] " + e);
            }
            finally
            {
                WriteResponse(new BridgeResponse
                {
                    requestId = req.requestId,
                    ok = ok,
                    mode = req.mode ?? "ingest",
                    message = msg,
                    logs = logs.ToArray(),
                    prefabs = prefabs.ToArray(),
                    previewSelected = previewSelected,
                    finishedUtc = DateTimeOffset.UtcNow.ToString("O"),
                });
                TryDeleteFile(reqFile);
            }
        }

        static bool ExecuteIngestRequest(BridgeRequest req, List<string> logs, List<string> prefabs, out string msg)
        {
            var pkgs = req.packages ?? Array.Empty<string>();
            if (pkgs.Length == 0 && !string.IsNullOrWhiteSpace(req.packageDir))
            {
                pkgs = new[] { req.packageDir };
            }

            if (pkgs.Length == 0)
            {
                msg = "桥接请求缺少 packages 参数。";
                return false;
            }

            var allOk = true;
            var msgs = new List<string>();
            foreach (var rawPkg in pkgs)
            {
                var pkg = (rawPkg ?? "").Replace('\\', '/').Trim().TrimEnd('/');
                if (string.IsNullOrEmpty(pkg))
                {
                    continue;
                }

                if (FeatureArtPackageIngest.TryIngestPackage(pkg, out var ingestLog))
                {
                    logs.Add($"[INGEST_OK] {pkg}: {ingestLog}");
                    msgs.Add(ingestLog);
                    if (FeatureArtPackageIngest.LastBoundPrefab != null)
                    {
                        var pPath = AssetDatabase.GetAssetPath(FeatureArtPackageIngest.LastBoundPrefab);
                        if (!string.IsNullOrEmpty(pPath))
                        {
                            prefabs.Add(pPath.Replace('\\', '/'));
                        }
                    }
                }
                else
                {
                    allOk = false;
                    logs.Add($"[INGEST_FAIL] {pkg}: {ingestLog}");
                    msgs.Add(ingestLog);
                }
            }

            msg = string.Join("；", msgs);
            return allOk && prefabs.Count > 0;
        }

        static bool ExecutePreviewRequest(BridgeRequest req, List<string> logs, List<string> prefabs, out string msg)
        {
            var pkgDir = (req.packageDir ?? "").Replace('\\', '/').Trim().TrimEnd('/');
            var canonical = (req.canonical ?? "").Trim();
            if (string.IsNullOrEmpty(pkgDir) || string.IsNullOrEmpty(canonical))
            {
                msg = "preview 请求缺少 packageDir 或 canonical。";
                return false;
            }

            if (FeatureArtGamePrefabBaker.TryBakePreviewPackage(pkgDir, canonical, out var prefab, out var err) && prefab != null)
            {
                var pPath = AssetDatabase.GetAssetPath(prefab).Replace('\\', '/');
                prefabs.Add(pPath);
                msg = $"步骤预览烘焙成功：{pPath}";
                logs.Add($"[PREVIEW_OK] {pPath}");
                return true;
            }

            msg = err ?? "步骤预览烘焙失败。";
            logs.Add($"[PREVIEW_FAIL] {pkgDir}: {msg}");
            return false;
        }

        static bool ExecuteHighPolyPreviewRequest(BridgeRequest req, List<string> logs, List<string> prefabs, out string msg)
        {
            var pkgDir = (req.packageDir ?? "").Replace('\\', '/').TrimEnd('/');
            var canonical = (req.canonical ?? "").Trim();
            if (string.IsNullOrEmpty(pkgDir) || string.IsNullOrEmpty(canonical))
            {
                msg = "hipoly 请求缺少 packageDir 或 canonical。";
                return false;
            }

            if (FeatureArtGamePrefabBaker.TryBakeHighPolyPreview(pkgDir, canonical, out var prefab, out var err) && prefab != null)
            {
                var pPath = AssetDatabase.GetAssetPath(prefab).Replace('\\', '/');
                prefabs.Add(pPath);
                msg = $"高模对照烘焙成功：{pPath}";
                logs.Add($"[HIPOLY_OK] {pPath}");
                return true;
            }

            msg = err ?? "高模对照烘焙失败。";
            logs.Add($"[HIPOLY_FAIL] {pkgDir}: {msg}");
            return false;
        }

        static bool TryRefreshPreviewStage(string prefabAssetPath, bool reframeCamera)
        {
            var stage = UnityEngine.Object.FindAnyObjectByType<ArtPreviewStageController>();
            if (stage == null)
            {
                return false;
            }

            var ok = stage.RefreshCatalogAndSelect(prefabAssetPath, reframeCamera);
            SceneView.RepaintAll();
            EditorApplication.QueuePlayerLoopUpdate();
            return ok;
        }

        static void WriteResponse(BridgeResponse resp)
        {
            try
            {
                Directory.CreateDirectory(ResponsesDirAbs);
                var target = Path.Combine(ResponsesDirAbs, resp.requestId + ".json");
                var tmp = target + ".tmp";
                File.WriteAllText(tmp, JsonUtility.ToJson(resp, true));
                if (File.Exists(target))
                {
                    File.Delete(target);
                }

                File.Move(tmp, target);
            }
            catch (Exception e)
            {
                Debug.LogError("[FeatureArtLiveBridge] 写回响应失败：" + e);
            }
        }

        static void TryDeleteFile(string path)
        {
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch
            {
                // 忽略清理失败
            }
        }

        /// <summary>命令行批处理入口：离线（Unity 未启动）对 <c>-previewDir</c> / <c>-hipolyDir</c> 执行预览烘焙，
        /// 成功打印 <c>[BATCH_PREVIEW_OK]</c> 并退出 0，失败打印 <c>[BATCH_PREVIEW_FAIL]</c> 并退出 1。</summary>
        public static void BatchPreviewFromCommandLine()
        {
            var previewDir = (ReadCommandLineValue("-previewDir") ?? "").Replace('\\', '/').Trim().TrimEnd('/');
            var hipolyDir = (ReadCommandLineValue("-hipolyDir") ?? "").Replace('\\', '/').Trim().TrimEnd('/');
            var canonical = (ReadCommandLineValue("-canonical") ?? "").Trim();
            if (string.IsNullOrEmpty(canonical) || (string.IsNullOrEmpty(previewDir) && string.IsNullOrEmpty(hipolyDir)))
            {
                Debug.LogError("[BATCH_PREVIEW_FAIL] 缺少必需参数 -canonical 以及 -previewDir / -hipolyDir 至少其一。");
                ExitBatch(1);
                return;
            }

            try
            {
                AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);
                var prefabs = new List<string>();
                if (!string.IsNullOrEmpty(previewDir))
                {
                    if (!FeatureArtGamePrefabBaker.TryBakePreviewPackage(previewDir, canonical, out var loPrefab, out var loErr) || loPrefab == null)
                    {
                        Debug.LogError($"[BATCH_PREVIEW_FAIL] preview 烘焙失败 {previewDir}: {loErr}");
                        ExitBatch(1);
                        return;
                    }

                    prefabs.Add(AssetDatabase.GetAssetPath(loPrefab).Replace('\\', '/'));
                }

                if (!string.IsNullOrEmpty(hipolyDir))
                {
                    if (!FeatureArtGamePrefabBaker.TryBakeHighPolyPreview(hipolyDir, canonical, out var hiPrefab, out var hiErr) || hiPrefab == null)
                    {
                        Debug.LogError($"[BATCH_PREVIEW_FAIL] hipoly 烘焙失败 {hipolyDir}: {hiErr}");
                        ExitBatch(1);
                        return;
                    }

                    prefabs.Add(AssetDatabase.GetAssetPath(hiPrefab).Replace('\\', '/'));
                }

                AssetDatabase.SaveAssets();
                Debug.Log($"[BATCH_PREVIEW_OK] canonical={canonical} prefabs={string.Join(";", prefabs)}");
                ExitBatch(0);
            }
            catch (Exception e)
            {
                Debug.LogError("[BATCH_PREVIEW_FAIL] " + e);
                ExitBatch(1);
            }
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

        [MenuItem("BinGames/功能美术/清空管线步骤预览缓存", false, 57)]
        public static void ClearStepPreviewCache()
        {
            if (AssetDatabase.IsValidFolder(StepPreviewAssetRoot))
            {
                AssetDatabase.DeleteAsset(StepPreviewAssetRoot);
                AssetDatabase.Refresh();
            }

            var stage = UnityEngine.Object.FindAnyObjectByType<ArtPreviewStageController>();
            if (stage != null)
            {
                stage.RefreshCatalog();
            }

            Debug.Log("[FeatureArtLiveBridge] 已清空管线步骤预览缓存：" + StepPreviewAssetRoot);
        }
    }
}
