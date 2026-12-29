using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;
using BinGames.EditorTools.CellArt;
using GameLogic.ArtBinding;
using UnityEditor;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace BinGames.EditorTools.FeatureArt
{
    // 与素材中心（tools/art-hub）共用的数据形状；字段名对应 manifest.json / index.json，多余字段被 JsonUtility 忽略。
    [Serializable] public sealed class HubPartSlot { public string id, name; }
    [Serializable]
    public sealed class HubImage
    {
        public string id, file, session, orig, name, role, view;
        public bool picked;

        public string DisplayName => !string.IsNullOrEmpty(name) ? name : (orig ?? "");

        public string Stem
        {
            get
            {
                if (!string.IsNullOrEmpty(name)) return name;
                if (string.IsNullOrEmpty(orig)) return "";
                var ext = Path.GetExtension(orig);
                return !string.IsNullOrEmpty(ext) && FeatureArtHub.IsImageExt(ext)
                    ? orig.Substring(0, orig.Length - ext.Length)
                    : orig;
            }
        }
    }
    [Serializable] public sealed class HubModel { public string id, file, stage, orig; public int ver; public bool adopted; }
    [Serializable]
    public sealed class HubManifest
    {
        public List<HubImage> images = new List<HubImage>();
        public List<HubModel> models = new List<HubModel>();
        public List<HubPartSlot> partSlots = new List<HubPartSlot>();
    }
    [Serializable] public sealed class HubNodeSummary { public string id, adopted; public int concept, images, partImages, unsorted, models; public List<string> views = new List<string>(); }
    [Serializable] public sealed class HubIndex { public List<HubNodeSummary> nodes = new List<HubNodeSummary>(); }
    [Serializable] public sealed class HubText { public string text; }
    [Serializable] public sealed class HubStatus { public bool ok, workspace, catalog; public int version; public string hub; }

    internal sealed class HubPipelineInfo
    {
        public int TotalStages, Passed, Warn, Failed;
        public bool HasQa, QaPassed;
        public int QaErrors;
    }

    /// <summary>素材中心的编辑器端：读写 index.json / manifest.json（通过本地服务写）、启动服务、开网页、导入已采用模型。</summary>
    internal static class FeatureArtHub
    {
        public const int Port = 7870;
        public const int ExpectedApiVersion = 7;
        const string RootKey = "BinGames.ArtHub.Root";
        const string ShowAllKey = "BinGames.ArtHub.ShowAllKinds";
        static readonly HashSet<string> ImageExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { ".png", ".jpg", ".jpeg", ".webp", ".bmp", ".gif" };
        public static bool IsImageExt(string ext) => !string.IsNullOrEmpty(ext) && ImageExts.Contains(ext);
        public static bool IsImageFile(string path) => !string.IsNullOrEmpty(path) && IsImageExt(Path.GetExtension(path));

        static string DefaultHubRoot =>
            Path.GetFullPath(Path.Combine(Application.dataPath, "GameRes", "Art", "Production~", "hub"))
                .Replace('\\', '/')
                .TrimEnd('/');

        static string DefaultPipelineRoot =>
            Path.GetFullPath(Path.Combine(Application.dataPath, "GameRes", "Art", "Production~", "mech-pipeline"))
                .Replace('\\', '/')
                .TrimEnd('/');

        public static string Root
        {
            get
            {
                var cur = EditorPrefs.GetString(RootKey, DefaultHubRoot).Replace('\\', '/').TrimEnd('/');
                if (string.IsNullOrEmpty(cur) || cur.IndexOf("AIArt/projects/BinGames/hub", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    cur = DefaultHubRoot;
                    EditorPrefs.SetString(RootKey, cur);
                }
                return cur;
            }
            set => EditorPrefs.SetString(RootKey, value ?? "");
        }

        /// <summary>左侧树是否显示全部类型（默认只显示美术类节点，需求 / 状态 / 固件等说明节点收起）。</summary>
        public static bool ShowAllKinds
        {
            get => EditorPrefs.GetBool(ShowAllKey, false);
            set => EditorPrefs.SetBool(ShowAllKey, value);
        }

        public static string Url => "http://127.0.0.1:" + Port;
        static string RepoRoot => Path.GetFullPath(Path.Combine(Application.dataPath, "../../.."));
        static string ServerScript => Path.Combine(RepoRoot, "tools", "art-hub", "server.py");
        static string LauncherBat => Path.Combine(RepoRoot, "start-art-hub.bat");

        // 美术类节点（与服务端 ART_KINDS 一致）
        static readonly HashSet<string> ArtKinds = new HashSet<string> { "成品模型", "源部件", "特效", "图标", "贴图", "概念图", "模型参考" };
        public static bool IsArtKind(string kind) => kind != null && ArtKinds.Contains(kind);

        /// <summary>美术类节点及其祖先的 id 集合；用于收起说明类节点。</summary>
        public static HashSet<string> ArtNodeIds(FeatureArtWorkspace ws)
        {
            var set = new HashSet<string>();
            foreach (var n in ws.nodes)
            {
                if (n.archived || !IsArtKind(n.kind)) continue;
                for (var cur = n; cur != null && set.Add(cur.id); cur = ws.Find(cur.parentId)) { }
            }
            return set;
        }

        // ───────────── 索引与清单（按文件时间缓存） ─────────────
        static Dictionary<string, HubNodeSummary> _map = new Dictionary<string, HubNodeSummary>();
        static DateTime _indexTime;
        static double _nextIndexCheck;
        public static int Revision { get; private set; }

        static void RefreshIndex()
        {
            if (EditorApplication.timeSinceStartup < _nextIndexCheck) return;
            _nextIndexCheck = EditorApplication.timeSinceStartup + 1.0;
            try
            {
                var p = Root + "/index.json";
                if (!File.Exists(p))
                {
                    if (_map.Count > 0) { _map = new Dictionary<string, HubNodeSummary>(); Revision++; }
                    return;
                }
                var t = File.GetLastWriteTimeUtc(p);
                if (t == _indexTime) return;
                _indexTime = t;
                var idx = JsonUtility.FromJson<HubIndex>(File.ReadAllText(p, Encoding.UTF8));
                _map = idx.nodes.GroupBy(n => n.id).ToDictionary(g => g.Key, g => g.First());
                Revision++;
            }
            catch (IOException) { /* 服务正在写，下一秒再读 */ }
            catch (ArgumentException) { }
        }

        public static HubNodeSummary Summary(string nodeId)
        {
            RefreshIndex();
            return nodeId != null && _map.TryGetValue(nodeId, out var s) ? s : null;
        }

        public static IEnumerable<HubNodeSummary> AllSummaries() { RefreshIndex(); return _map.Values; }

        static readonly Dictionary<string, (DateTime time, HubManifest man)> ManCache = new Dictionary<string, (DateTime, HubManifest)>();
        static readonly Dictionary<string, (DateTime time, HubPipelineInfo info)> PipeCache = new Dictionary<string, (DateTime, HubPipelineInfo)>();

        public static HubManifest Manifest(string nodeId)
        {
            var p = Root + "/assets/" + nodeId + "/manifest.json";
            try
            {
                if (!File.Exists(p)) return null;
                var t = File.GetLastWriteTimeUtc(p);
                if (ManCache.TryGetValue(nodeId, out var e) && e.time == t) return e.man;
                var m = JsonUtility.FromJson<HubManifest>(File.ReadAllText(p, Encoding.UTF8));
                if (m != null)
                {
                    m.images ??= new List<HubImage>();
                    m.models ??= new List<HubModel>();
                    m.partSlots ??= new List<HubPartSlot>();
                }
                ManCache[nodeId] = (t, m);
                return m;
            }
            catch (Exception) { return null; }
        }

        public static HubPipelineInfo PipelineInfo(string nodeId)
        {
            if (string.IsNullOrEmpty(nodeId)) return null;
            var p = Root + "/pipeline/" + nodeId + "/run_state.json";
            try
            {
                if (!File.Exists(p)) return null;
                var t = File.GetLastWriteTimeUtc(p);
                if (PipeCache.TryGetValue(nodeId, out var e) && e.time == t) return e.info;
                var doc = CellArtJson.AsDict(CellArtJson.Deserialize(File.ReadAllText(p, Encoding.UTF8)));
                if (doc == null) return null;
                var info = new HubPipelineInfo();
                var stages = CellArtJson.AsDict(doc.TryGetValue("stages", out var sv) ? sv : null);
                if (stages != null)
                {
                    info.TotalStages = stages.Count;
                    foreach (var kv in stages)
                    {
                        var st = CellArtJson.AsDict(kv.Value);
                        var status = CellArtJson.Str(st != null && st.TryGetValue("status", out var stv) ? stv : null, "");
                        if (string.Equals(status, "passed", StringComparison.OrdinalIgnoreCase)) info.Passed++;
                        else if (string.Equals(status, "warn", StringComparison.OrdinalIgnoreCase)) info.Warn++;
                        else if (string.Equals(status, "failed", StringComparison.OrdinalIgnoreCase)) info.Failed++;
                    }
                }
                var qa = CellArtJson.AsDict(doc.TryGetValue("qa", out var qv) ? qv : null);
                if (qa != null)
                {
                    info.HasQa = true;
                    info.QaPassed = CellArtJson.Bool(qa.TryGetValue("passed", out var pv) ? pv : null, false);
                    var errs = CellArtJson.AsList(qa.TryGetValue("errors", out var ev) ? ev : null);
                    info.QaErrors = errs?.Count ?? 0;
                }
                PipeCache[nodeId] = (t, info);
                return info;
            }
            catch (Exception) { return null; }
        }

        public static void InvalidateCache(string nodeId = null)
        {
            if (!string.IsNullOrEmpty(nodeId))
            {
                ManCache.Remove(nodeId);
                PipeCache.Remove(nodeId);
            }
            else
            {
                ManCache.Clear();
                PipeCache.Clear();
            }
            _indexTime = default;
            _nextIndexCheck = 0;
            RefreshIndex();
            foreach (var w in Resources.FindObjectsOfTypeAll<FeatureArtBindingWindow>()) w.Repaint();
        }

        // ───────────── 缩略图 ─────────────
        static readonly Dictionary<string, Texture2D> Textures = new Dictionary<string, Texture2D>();

        public static Texture2D Thumb(string relFile)
        {
            var p = Root + "/" + relFile;
            if (Textures.TryGetValue(p, out var t) && t != null) return t;
            if (!File.Exists(p)) return null;
            if (Textures.Count > 40) ClearTextures(); // shortcut: 简单整体清空，只会为当前对象画几张图
            t = new Texture2D(2, 2, TextureFormat.RGBA32, false) { hideFlags = HideFlags.HideAndDontSave };
            if (!t.LoadImage(File.ReadAllBytes(p))) { UnityEngine.Object.DestroyImmediate(t); return null; }
            Textures[p] = t;
            return t;
        }

        static void ClearTextures()
        {
            foreach (var t in Textures.Values) if (t != null) UnityEngine.Object.DestroyImmediate(t);
            Textures.Clear();
        }

        // ───────────── 服务状态 / 启动 ─────────────
        static volatile bool _up;
        static volatile HubStatus _apiStatus;
        static double _nextProbe;
        static bool _probing;

        public static bool Up { get { Probe(false); return _up; } }
        public static HubStatus ApiStatus => _up ? _apiStatus : null;
        public static int ApiVersion => _up && _apiStatus != null ? _apiStatus.version : 0;
        public static bool IsOldApi => _up && _apiStatus != null && _apiStatus.version > 0 && _apiStatus.version < ExpectedApiVersion;

        static async void Probe(bool force)
        {
            if (_probing || (!force && EditorApplication.timeSinceStartup < _nextProbe)) return;
            _probing = true;
            _nextProbe = EditorApplication.timeSinceStartup + 3;
            try
            {
                using (var c = new TcpClient())
                {
                    var connect = c.ConnectAsync("127.0.0.1", Port);
                    _up = await Task.WhenAny(connect, Task.Delay(300)) == connect && c.Connected;
                }
                if (_up)
                {
                    await Task.Run(() => RefreshStatusInternal());
                }
                else
                {
                    _apiStatus = null;
                }
            }
            catch (Exception) { _up = false; _apiStatus = null; }
            finally { _probing = false; }
        }

        static void RefreshStatusInternal()
        {
            try
            {
                var req = (HttpWebRequest)WebRequest.Create(Url + "/api/status");
                req.Timeout = 1500;
                using (var r = req.GetResponse())
                using (var s = new StreamReader(r.GetResponseStream(), Encoding.UTF8))
                    _apiStatus = JsonUtility.FromJson<HubStatus>(s.ReadToEnd());
            }
            catch (Exception) { _apiStatus = null; }
        }

        public static void RefreshStatus()
        {
            Probe(true);
            if (_up) RefreshStatusInternal();
        }

        public static void StartServer()
        {
            if (Up) return;
            if (!File.Exists(ServerScript))
            {
                EditorUtility.DisplayDialog("素材中心", "找不到 tools/art-hub/server.py。", "好");
                return;
            }
            foreach (var launcher in new[] { ("python", ""), ("py", "-3 ") })
            {
                try
                {
                    var psi = new ProcessStartInfo(launcher.Item1, launcher.Item2 + "\"" + ServerScript + "\"")
                    {
                        UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(ServerScript),
                    };
                    psi.EnvironmentVariables["ART_HUB_ROOT"] = Root;
                    psi.EnvironmentVariables["MECH_PIPELINE_DIR"] = DefaultPipelineRoot;
                    Process.Start(psi);
                    _nextProbe = 0;
                    return;
                }
                catch (Exception) { /* 换下一个启动器 */ }
            }
            EditorUtility.DisplayDialog("素材中心", "启动失败：找不到 python。请先安装 Python 或手动运行根目录 start-art-hub.bat。", "好");
        }

        public static bool RestartServerViaLauncher(out string error)
        {
            error = null;
            if (File.Exists(LauncherBat))
            {
                try
                {
                    var psi = new ProcessStartInfo("cmd.exe", "/c \"\"" + LauncherBat + "\" -Restart -NoOpen\"")
                    {
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        WorkingDirectory = RepoRoot,
                        RedirectStandardError = true,
                        RedirectStandardOutput = true,
                    };
                    psi.EnvironmentVariables["ART_HUB_ROOT"] = Root;
                    psi.EnvironmentVariables["MECH_PIPELINE_DIR"] = DefaultPipelineRoot;
                    using (var proc = Process.Start(psi))
                    {
                        if (proc != null && !proc.WaitForExit(20000))
                        {
                            try { proc.Kill(); } catch (Exception) { }
                            error = "重启素材中心服务超时。";
                            return false;
                        }
                        if (proc != null && proc.ExitCode != 0)
                        {
                            error = "重启脚本返回失败码 " + proc.ExitCode;
                            return false;
                        }
                    }
                    RefreshStatus();
                    InvalidateCache();
                    return true;
                }
                catch (Exception ex)
                {
                    error = ex.Message;
                    return false;
                }
            }
            error = "找不到根目录 start-art-hub.bat，请手动重启后台服务。";
            return false;
        }

        static bool EnsureServerReady(out string error)
        {
            error = null;
            RefreshStatus();
            if (!_up)
            {
                StartServer();
                var sw = Stopwatch.StartNew();
                while (sw.ElapsedMilliseconds < 4000)
                {
                    System.Threading.Thread.Sleep(200);
                    try
                    {
                        using (var c = new TcpClient())
                        {
                            if (c.ConnectAsync("127.0.0.1", Port).Wait(250) && c.Connected)
                            {
                                _up = true;
                                RefreshStatusInternal();
                                break;
                            }
                        }
                    }
                    catch (Exception) { }
                }
                if (!_up)
                {
                    error = "素材中心服务未启动，请先点击「启动服务」或运行根目录 start-art-hub.bat。";
                    return false;
                }
            }
            if (IsOldApi)
            {
                error = $"后台服务版本偏旧（API v{ApiVersion}，需要 v{ExpectedApiVersion}），请点击绑定台顶部「升级重启」或重新双击 start-art-hub.bat。";
                return false;
            }
            return true;
        }

        /// <summary>打开网页（服务没起就先起）；nodeId 非空则直接定位到该对象。</summary>
        public static void OpenWeb(string nodeId = null)
        {
            var url = Url + (string.IsNullOrEmpty(nodeId) ? "" : "/#/node/" + nodeId);
            Probe(true);
            if (_up) { Application.OpenURL(url); return; }
            StartServer();
            var until = EditorApplication.timeSinceStartup + 10;
            EditorApplication.CallbackFunction wait = null;
            wait = () =>
            {
                Probe(true);
                if (_up) { EditorApplication.update -= wait; Application.OpenURL(url); }
                else if (EditorApplication.timeSinceStartup > until)
                {
                    EditorApplication.update -= wait;
                    Debug.LogWarning("[素材中心] 服务没有起来，请检查 python 与 tools/art-hub/server.py。");
                }
            };
            EditorApplication.update += wait;
        }

        public static void OpenFolder(string sub = "")
        {
            var p = Root + (string.IsNullOrEmpty(sub) ? "" : "/" + sub);
            if (Directory.Exists(p)) EditorUtility.RevealInFinder(p);
            else EditorUtility.DisplayDialog("素材中心", "素材库目录还不存在：" + p + "\n先启动一次服务并拖入图片。", "好");
        }

        /// <summary>向服务取"复制给出图 AI 的关键词"。服务没起返回 null。</summary>
        public static string FetchPrompt(string nodeId, bool branch) => FetchPrompt(nodeId, branch ? "branch" : "self");

        /// <summary>向服务取关键词或 Flow 拆图提示词（scope = self / branch / split）。</summary>
        public static string FetchPrompt(string nodeId, string scope)
        {
            if (!Up) return null;
            try
            {
                var req = (HttpWebRequest)WebRequest.Create(Url + "/api/prompt/" + Uri.EscapeDataString(nodeId) + "?scope=" + Uri.EscapeDataString(scope ?? "self"));
                req.Timeout = 4000;
                using (var r = req.GetResponse())
                using (var s = new StreamReader(r.GetResponseStream(), Encoding.UTF8))
                    return JsonUtility.FromJson<HubText>(s.ReadToEnd()).text;
            }
            catch (Exception) { return null; }
        }

        // ───────────── 写入接口（通过本地服务同步写入，与网页版同源） ─────────────
        static bool PostJsonDict(string path, Dictionary<string, object> payload, out Dictionary<string, object> resp, out string error)
        {
            var json = CellArtJson.Serialize(payload ?? new Dictionary<string, object>());
            return PostBytes(path, Encoding.UTF8.GetBytes(json), "application/json; charset=utf-8", out resp, out error);
        }

        static bool PostBytes(string path, byte[] bytes, string contentType, out Dictionary<string, object> resp, out string error)
        {
            resp = null;
            error = null;
            if (!EnsureServerReady(out error)) return false;
            try
            {
                var req = (HttpWebRequest)WebRequest.Create(Url + path);
                req.Method = "POST";
                req.ContentType = contentType;
                req.Timeout = 10000;
                req.ContentLength = bytes.Length;
                using (var s = req.GetRequestStream())
                    s.Write(bytes, 0, bytes.Length);
                using (var r = req.GetResponse())
                using (var sr = new StreamReader(r.GetResponseStream(), Encoding.UTF8))
                {
                    resp = CellArtJson.AsDict(CellArtJson.Deserialize(sr.ReadToEnd()));
                    return true;
                }
            }
            catch (WebException ex)
            {
                if (ex.Response is HttpWebResponse errResp)
                {
                    try
                    {
                        using (var sr = new StreamReader(errResp.GetResponseStream(), Encoding.UTF8))
                        {
                            var d = CellArtJson.AsDict(CellArtJson.Deserialize(sr.ReadToEnd()));
                            var msg = CellArtJson.Str(d != null && d.TryGetValue("error", out var ev) ? ev : null);
                            error = !string.IsNullOrEmpty(msg) ? msg : $"请求失败（HTTP {(int)errResp.StatusCode}）";
                            return false;
                        }
                    }
                    catch (Exception) { }
                }
                error = ex.Message;
                return false;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        public static (string role, string view) SlotToRoleView(string slot)
        {
            if (string.IsNullOrEmpty(slot) || slot == "unsorted") return ("unsorted", "");
            if (slot == "concept") return ("concept", "");
            if (slot.StartsWith("part:", StringComparison.Ordinal)) return ("part", slot.Substring(5));
            return ("view", slot);
        }

        public static bool UploadImageFile(string nodeId, string localFilePath, string slot, out string error)
        {
            error = null;
            if (string.IsNullOrEmpty(localFilePath) || !File.Exists(localFilePath))
            {
                error = "找不到本地图片文件。";
                return false;
            }
            if (!IsImageFile(localFilePath))
            {
                error = "仅支持 PNG / JPG / WEBP / BMP / GIF 图片。";
                return false;
            }
            byte[] data;
            try { data = File.ReadAllBytes(localFilePath); }
            catch (Exception ex) { error = "读取图片失败：" + ex.Message; return false; }

            var name = Path.GetFileName(localFilePath);
            var url = $"/api/upload?name={Uri.EscapeDataString(name)}&session=unity&node={Uri.EscapeDataString(nodeId ?? "")}";
            if (!PostBytes(url, data, "application/octet-stream", out var resp, out error)) return false;

            var status = CellArtJson.Str(resp != null && resp.TryGetValue("status", out var sv) ? sv : null, "");
            if (status == "dup")
            {
                error = "该图片内容已存在于素材库中（已自动去重）。若需挪到此格，请从原图片菜单选择「改为…」。";
                InvalidateCache(nodeId);
                return false;
            }
            var id = CellArtJson.Str(resp != null && resp.TryGetValue("id", out var iv) ? iv : null, "");
            var retRole = CellArtJson.Str(resp != null && resp.TryGetValue("role", out var rv) ? rv : null, "");
            var retView = CellArtJson.Str(resp != null && resp.TryGetValue("view", out var vv) ? vv : null, "");
            if (!string.IsNullOrEmpty(slot) && status == "assigned" && !string.IsNullOrEmpty(id))
            {
                var (targetRole, targetView) = SlotToRoleView(slot);
                if (retRole != targetRole || retView != targetView)
                {
                    if (!AssignImage(nodeId, id, targetRole, targetView, out error)) return false;
                }
            }
            InvalidateCache(nodeId);
            return true;
        }

        public static bool RenameImage(string nodeId, string imageId, string newName, out string error)
        {
            var body = new Dictionary<string, object> { ["node"] = nodeId, ["id"] = imageId, ["name"] = newName };
            if (!PostJsonDict("/api/rename-image", body, out _, out error)) return false;
            InvalidateCache(nodeId);
            return true;
        }

        public static bool AssignImage(string nodeId, string imageId, string role, string view, out string error)
        {
            var body = new Dictionary<string, object>
            {
                ["id"] = imageId, ["node"] = nodeId, ["role"] = role, ["view"] = view ?? "", ["from"] = nodeId,
            };
            if (!PostJsonDict("/api/assign", body, out _, out error)) return false;
            InvalidateCache(nodeId);
            return true;
        }

        public static bool PickImage(string nodeId, string imageId, out string error)
        {
            var body = new Dictionary<string, object> { ["node"] = nodeId, ["id"] = imageId };
            if (!PostJsonDict("/api/pick", body, out _, out error)) return false;
            InvalidateCache(nodeId);
            return true;
        }

        public static bool DeleteImage(string nodeId, string imageId, out string error)
        {
            var body = new Dictionary<string, object> { ["node"] = nodeId, ["id"] = imageId };
            if (!PostJsonDict("/api/delete-image", body, out _, out error)) return false;
            InvalidateCache(nodeId);
            return true;
        }

        public static bool FillOrder(string nodeId, out int filled, out string error)
        {
            filled = 0;
            var body = new Dictionary<string, object>
            {
                ["node"] = nodeId,
                ["order"] = new List<object> { "concept", "front", "back", "left", "right" },
            };
            if (!PostJsonDict("/api/fill-order", body, out var resp, out error)) return false;
            if (resp != null && resp.TryGetValue("filled", out var fv))
                filled = CellArtJson.IntNullable(fv) ?? 0;
            InvalidateCache(nodeId);
            return true;
        }

        public static bool PartSlotAdd(string nodeId, string name, out HubPartSlot created, out string error)
        {
            created = null;
            var body = new Dictionary<string, object> { ["node"] = nodeId, ["action"] = "add", ["name"] = name };
            if (!PostJsonDict("/api/part-slots", body, out var resp, out error)) return false;
            var sd = CellArtJson.AsDict(resp != null && resp.TryGetValue("slot", out var sv) ? sv : null);
            if (sd != null)
            {
                created = new HubPartSlot
                {
                    id = CellArtJson.Str(sd.TryGetValue("id", out var iv) ? iv : null, ""),
                    name = CellArtJson.Str(sd.TryGetValue("name", out var nv) ? nv : null, name),
                };
            }
            InvalidateCache(nodeId);
            return true;
        }

        public static bool PartSlotAddBatch(string nodeId, IEnumerable<string> names, out int addedCount, out string error)
        {
            addedCount = 0;
            var list = new List<object>();
            if (names != null) foreach (var n in names) list.Add(n);
            var body = new Dictionary<string, object> { ["node"] = nodeId, ["action"] = "add-batch", ["names"] = list };
            if (!PostJsonDict("/api/part-slots", body, out var resp, out error)) return false;
            var added = CellArtJson.AsList(resp != null && resp.TryGetValue("added", out var av) ? av : null);
            addedCount = added?.Count ?? 0;
            InvalidateCache(nodeId);
            return true;
        }

        public static bool PartSlotRename(string nodeId, string slotId, string name, out string error)
        {
            var body = new Dictionary<string, object> { ["node"] = nodeId, ["action"] = "rename", ["id"] = slotId, ["name"] = name };
            if (!PostJsonDict("/api/part-slots", body, out _, out error)) return false;
            InvalidateCache(nodeId);
            return true;
        }

        public static bool PartSlotReorder(string nodeId, List<string> ids, out string error)
        {
            var list = new List<object>();
            if (ids != null) foreach (var id in ids) list.Add(id);
            var body = new Dictionary<string, object> { ["node"] = nodeId, ["action"] = "reorder", ["ids"] = list };
            if (!PostJsonDict("/api/part-slots", body, out _, out error)) return false;
            InvalidateCache(nodeId);
            return true;
        }

        public static bool PartSlotDelete(string nodeId, string slotId, out int movedToUnsorted, out string error)
        {
            movedToUnsorted = 0;
            var body = new Dictionary<string, object> { ["node"] = nodeId, ["action"] = "delete", ["id"] = slotId };
            if (!PostJsonDict("/api/part-slots", body, out var resp, out error)) return false;
            if (resp != null && resp.TryGetValue("movedToUnsorted", out var mv))
                movedToUnsorted = CellArtJson.IntNullable(mv) ?? 0;
            InvalidateCache(nodeId);
            return true;
        }

        public static bool AdoptModel(string nodeId, string modelId, out string error)
        {
            var body = new Dictionary<string, object> { ["node"] = nodeId, ["id"] = modelId };
            if (!PostJsonDict("/api/adopt-model", body, out _, out error)) return false;
            InvalidateCache(nodeId);
            return true;
        }

        // ───────────── 编辑器里有窗口开着时，素材中心一有变动就刷新 ─────────────
        [InitializeOnLoadMethod]
        static void Init() => EditorApplication.update += Tick;

        static int _seenRevision;
        static double _nextTickTime;

        static void Tick()
        {
            double now = EditorApplication.timeSinceStartup;
            if (now < _nextTickTime) return;
            _nextTickTime = now + (EditorApplication.isPlaying ? 1.0 : 0.25);
            if (!EditorWindow.HasOpenInstances<FeatureArtBindingWindow>()) return;
            RefreshIndex();
            if (_seenRevision == Revision) return;
            _seenRevision = Revision;
            foreach (var w in Resources.FindObjectsOfTypeAll<FeatureArtBindingWindow>()) w.Repaint();
        }

        // ───────────── 导入已采用模型 → 整包入库 ─────────────
        /// <summary>把对象"采用"的 fbx/obj 放进 {folderHint}/{key}/{key}_src.*，再走既有的整包入库（烘 Prefab + 绑定）。</summary>
        public static void ImportAdopted(FeatureArtNode node, FeatureArtSlot slot)
        {
            var model = Manifest(node.id)?.models.FirstOrDefault(m => m.adopted);
            if (model == null) { EditorUtility.DisplayDialog("导入模型", "素材中心里这个对象还没有采用的模型。", "好"); return; }
            var ext = Path.GetExtension(model.file).ToLowerInvariant();
            if (ext != ".fbx" && ext != ".obj")
            {
                EditorUtility.DisplayDialog("导入模型", "整包入库目前只认 .fbx / .obj（当前是 " + ext + "）。\n请在 Tripo 导出时选 FBX，或让 Blender 转成 FBX 后再拖进素材中心。", "好");
                return;
            }
            if (!FeatureArtHunyuanGenerate.TryCanonical(slot, out var folderHint, out var canonical, out var error))
            {
                EditorUtility.DisplayDialog("导入模型", error, "好");
                return;
            }
            var pkg = FeatureArtHunyuanGenerate.PackageDir(folderHint, canonical);
            var assetPath = pkg + "/" + canonical + "_src" + ext;
            var abs = Path.GetFullPath(Path.Combine(Application.dataPath, "..", assetPath));
            if (File.Exists(abs) && !EditorUtility.DisplayDialog("覆盖母带模型", assetPath + " 已存在，用素材中心的 v" + model.ver.ToString("000") + " 覆盖？", "覆盖", "取消")) return;
            Directory.CreateDirectory(Path.GetDirectoryName(abs));
            File.Copy(Root + "/" + model.file, abs, true);
            CopyAdoptedSidecars(node.id, model, Root + "/" + model.file, Path.GetDirectoryName(abs), canonical);
            AssetDatabase.ImportAsset(assetPath, ImportAssetOptions.ForceUpdate);
            AssetDatabase.Refresh();
            Selection.activeObject = AssetDatabase.LoadMainAssetAtPath(pkg);
            var results = FeatureArtPackageIngest.RunOnSelection();
            var sb = new StringBuilder();
            foreach (var r in results) sb.AppendLine((r.Ok ? "OK  " : "FAIL ") + r.Message);
            EditorUtility.DisplayDialog("导入采用模型并绑定", sb.ToString(), "好");
            if (FeatureArtPackageIngest.LastBoundPrefab != null) Selection.activeObject = FeatureArtPackageIngest.LastBoundPrefab;
        }

        static void CopyAdoptedSidecars(string nodeId, HubModel model, string srcModelAbs, string destDirAbs, string canonical)
        {
            if (string.IsNullOrEmpty(destDirAbs) || string.IsNullOrEmpty(canonical))
            {
                return;
            }

            Directory.CreateDirectory(destDirAbs);
            var prefix = canonical + "_";
            var copied = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void CopyOne(string srcPath, string destName = null)
            {
                if (string.IsNullOrEmpty(srcPath) || !File.Exists(srcPath))
                {
                    return;
                }

                var fileName = string.IsNullOrEmpty(destName) ? Path.GetFileName(srcPath) : destName;
                if (string.IsNullOrEmpty(fileName))
                {
                    return;
                }

                if (!fileName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    fileName = prefix + fileName;
                }

                if (!copied.Add(fileName))
                {
                    return;
                }

                var dstPath = Path.Combine(destDirAbs, fileName);
                if (!string.Equals(Path.GetFullPath(srcPath), Path.GetFullPath(dstPath), StringComparison.OrdinalIgnoreCase))
                {
                    File.Copy(srcPath, dstPath, true);
                }
            }

            var srcDir = Path.GetDirectoryName(srcModelAbs);
            if (!string.IsNullOrEmpty(srcDir) && Directory.Exists(srcDir))
            {
                foreach (var png in Directory.GetFiles(srcDir, prefix + "*.png"))
                {
                    CopyOne(png);
                }

                CopyOne(Path.Combine(srcDir, prefix + "rig.json"));
            }

            var rootFull = Path.GetFullPath(Root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;
            foreach (var rel in CollectManifestSidecarPaths(nodeId, model))
            {
                var candidate = Path.GetFullPath(Path.Combine(Root, rel));
                if (!candidate.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase) || !File.Exists(candidate))
                {
                    continue;
                }

                var name = Path.GetFileName(candidate);
                if (name.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ||
                    name.EndsWith("_rig.json", StringComparison.OrdinalIgnoreCase))
                {
                    CopyOne(candidate, name);
                }
            }
        }

        static IEnumerable<string> CollectManifestSidecarPaths(string nodeId, HubModel model)
        {
            var results = new List<string>();
            if (string.IsNullOrEmpty(nodeId))
            {
                return results;
            }

            var manifestPath = Root + "/assets/" + nodeId + "/manifest.json";
            if (!File.Exists(manifestPath))
            {
                return results;
            }

            try
            {
                var doc = CellArtJson.AsDict(CellArtJson.Deserialize(File.ReadAllText(manifestPath, Encoding.UTF8)));
                var models = CellArtJson.AsList(doc != null && doc.TryGetValue("models", out var mv) ? mv : null);
                if (models == null)
                {
                    return results;
                }

                Dictionary<string, object> target = null;
                foreach (var item in models)
                {
                    var d = CellArtJson.AsDict(item);
                    if (d == null)
                    {
                        continue;
                    }

                    var id = CellArtJson.Str(d.TryGetValue("id", out var iv) ? iv : null);
                    var file = CellArtJson.Str(d.TryGetValue("file", out var fv) ? fv : null);
                    if ((model != null && !string.IsNullOrEmpty(model.id) && string.Equals(id, model.id, StringComparison.Ordinal)) ||
                        (model != null && !string.IsNullOrEmpty(model.file) && string.Equals(file, model.file, StringComparison.Ordinal)))
                    {
                        target = d;
                        break;
                    }

                    if (target == null && CellArtJson.Bool(d.TryGetValue("adopted", out var av) ? av : null))
                    {
                        target = d;
                    }
                }

                if (target != null && target.TryGetValue("sidecars", out var sv) && sv != null)
                {
                    var list = CellArtJson.AsList(sv);
                    if (list != null)
                    {
                        foreach (var s in list)
                        {
                            var rel = CellArtJson.Str(s);
                            if (!string.IsNullOrEmpty(rel))
                            {
                                results.Add(rel);
                            }
                        }
                    }
                    else
                    {
                        var dict = CellArtJson.AsDict(sv);
                        if (dict != null)
                        {
                            foreach (var kv in dict)
                            {
                                var rel = CellArtJson.Str(kv.Value);
                                if (!string.IsNullOrEmpty(rel))
                                {
                                    results.Add(rel);
                                }
                            }
                        }
                    }
                }
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[FeatureArtHub] 读取 sidecars 失败（{manifestPath}）：{e.Message}");
            }

            return results;
        }
    }
}
