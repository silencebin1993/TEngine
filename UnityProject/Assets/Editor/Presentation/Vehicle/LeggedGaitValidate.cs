// 六足步态定量验收（滑步 mm / 跨距 / 抬脚 / 邻脚间隙 / 帧跳变 / 零 GC / 离屏标尺连拍）。纯命令行入口，无 [MenuItem]。
// 数值探针同时挂进 VehicleDynamicsValidate.Run（PresentationValidate 的 VehDynamics 段，-nographics 可跑）；
// 连拍图只在 VerifyLeggedGaitFromCommandLine（需显卡）里出，输出 production/qa/evidence/legged_gait_qa/。
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using BinGames.Presentation;
using GameLogic.View.Presentation.Vehicle;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using Unity.Mathematics;
using UnityEngine.Rendering;
using Debug = UnityEngine.Debug;
using Object = UnityEngine.Object;

namespace GameLogic.EditorTools
{
    public static class LeggedGaitValidate
    {
        public const string EvidenceDir = "f:/Project/BinGames/production/qa/evidence/legged_gait_qa";
        public const string VatTexPath = "Assets/GameRes/Raw/Actor/Machine/Textures/mch_player_legged_vat_position.png";
        public const string VatMetaPath = "Assets/GameRes/Raw/Actor/Machine/Textures/mch_player_legged_vat_meta.json";

        // 验收红线（coordinator #11）
        public const float VatMaxDriftMm = 12f;
        public const float VatMaxSlipRatio = 0.03f;
        public const float VatSweepMin = 0.65f;
        public const float VatSweepMax = 0.74f;
        public const float VatSweepConsistency = 1.05f;
        public const float MinNeighborGapM = 0.06f;
        private const float GroundedEpsM = 0.008f;   // 关键帧着地判定：比该腿最低点高不超过 8 mm（RGBA8 Y 量化 2.3 mm，摆动首帧已抬 ≥ 2 cm）
        private const float SoleBandM = 0.012f;       // 脚底控制点：比静止脚掌最低点高不超过 12 mm
        private const float FixedDt = 1f / 60f;

        public static readonly string[] LegIds = { "fl", "ml", "rl", "fr", "mr", "rr" };
        private static readonly int VatPhaseId = Shader.PropertyToID("_VatPhase");
        private static readonly int VatSpeedId = Shader.PropertyToID("_VatSpeed");

        // ───────────────────────── 报告结构 ─────────────────────────

        [Serializable]
        public sealed class LegTextureStat
        {
            public string leg;
            public int stanceFrames;
            public float stanceSweepX;
            public float strideFromStance;
            public float linearityMaxDev;
            public float lateralZDev;
            public float liftHeight;
            public float seamStepRatio;
        }

        [Serializable]
        public sealed class ScenarioStat
        {
            public string chain;
            public string name;
            public int frames;
            public int stanceSegments;
            public float maxDriftMm;
            public float rmsDriftMm;
            public float maxSlipRatio;
            public float maxPhaseJump;
            public float pauseMaxMoveMm;
            public float meanStepLength;
            public float meanLocalSweep;
            public float maxLift;
            public float minNeighborGap;
            public bool passed;
            public string note;
        }

        [Serializable]
        public sealed class GaitReport
        {
            public string timestampUtc;
            public string device;
            public float metaStride;
            public float measuredStride;
            public bool periodicWrap;
            public int frameCount;
            public float minNeighborGapTexture;
            public List<LegTextureStat> legs = new List<LegTextureStat>();
            public List<ScenarioStat> scenarios = new List<ScenarioStat>();
            public List<string> shots = new List<string>();
            public int passed;
            public int failed;
        }

        // ───────────────────────── VAT 贴图 CPU 复刻 ─────────────────────────

        [Serializable]
        private sealed class VatMetaPart
        {
            public string name;
            public int vertexOffset;
            public int vertexCount;
        }

        [Serializable]
        private sealed class VatMeta
        {
            public int vertexCount;
            public int frameCount;
            public float fps;
            public int vertsPerRow;
            public int rowsPerFrame;
            public int texWidth;
            public int texHeight;
            public float[] posMin;
            public float[] posMax;
            public float strideMetersPerCycle;
            public float stanceSweepXMeters;
            public float liftHeightMeters;
            public bool periodicWrap;
            public VatMetaPart[] partOrder;
        }

        /// <summary>按 UrpLeggedVatInstanced 的采样规则在 CPU 上复刻 6 只脚掌底面质心（模型局部空间，已做 X 镜像）。</summary>
        public sealed class VatModel
        {
            public int FrameCount;
            public bool Periodic;
            public float MetaStride;
            public Vector3[,] SoleKey;        // [leg, frame]
            public bool[,] Grounded;          // [leg, frame]
            public Vector2[,] FootMinXZ;      // [leg, frame] 脚掌控制点 XZ 包围盒
            public Vector2[,] FootMaxXZ;

            public void FrameAt(float phase, out int f0, out int f1, out float blend)
            {
                float p = phase - Mathf.Floor(phase);
                if (Periodic)
                {
                    float ff = p * FrameCount;
                    f0 = Mathf.FloorToInt(ff) % FrameCount;
                    f1 = (f0 + 1) % FrameCount;
                    blend = ff - Mathf.Floor(ff);
                }
                else
                {
                    int maxFrame = Mathf.Max(1, FrameCount - 1);
                    float ff = p * maxFrame;
                    f0 = Mathf.Min(Mathf.FloorToInt(ff), maxFrame);
                    f1 = f0 >= maxFrame ? 0 : f0 + 1;
                    blend = ff - Mathf.Floor(ff);
                }
            }

            public Vector3 SoleAt(int leg, float phase, out bool inStance)
            {
                FrameAt(phase, out int f0, out int f1, out float b);
                inStance = Grounded[leg, f0] && Grounded[leg, f1];
                return Vector3.LerpUnclamped(SoleKey[leg, f0], SoleKey[leg, f1], b);
            }
        }

        public static VatModel LoadVatModel(out string error)
        {
            error = null;
            string root = Directory.GetParent(Application.dataPath).FullName;
            string metaAbs = Path.Combine(root, VatMetaPath);
            string texAbs = Path.Combine(root, VatTexPath);
            if (!File.Exists(metaAbs) || !File.Exists(texAbs))
            {
                error = $"缺 VAT 资产：meta={File.Exists(metaAbs)} tex={File.Exists(texAbs)}";
                return null;
            }
            VatMeta meta = JsonUtility.FromJson<VatMeta>(File.ReadAllText(metaAbs));
            Mesh merged = AssetDatabase.LoadAssetAtPath<Mesh>(LeggedVatDriver.MergedMeshAssetPath);
            if (meta == null || meta.partOrder == null || meta.posMin == null || meta.posMax == null || merged == null)
            {
                error = $"VAT meta / 合并网格无效（meta={meta != null}, merged={merged != null}）";
                return null;
            }

            // VAT 贴图导入为 isReadable=0：直接解码 PNG 原始字节到 DontSave 线性纹理（不改 .meta）
            var tex = new Texture2D(2, 2, TextureFormat.RGBA32, false, true) { hideFlags = HideFlags.HideAndDontSave };
            Color32[] px;
            try
            {
                if (!ImageConversion.LoadImage(tex, File.ReadAllBytes(texAbs), false))
                {
                    error = "PNG 解码失败";
                    return null;
                }
                px = tex.GetPixels32();
            }
            finally
            {
                Object.DestroyImmediate(tex);
            }

            int texW = meta.texWidth > 0 ? meta.texWidth : 1024;
            int vpr = Mathf.Max(1, meta.vertsPerRow);
            int rpf = Mathf.Max(1, meta.rowsPerFrame);
            int n = Mathf.Max(2, meta.frameCount);
            var pMin = new Vector3(meta.posMin[0], meta.posMin[1], meta.posMin[2]);
            var pMax = new Vector3(meta.posMax[0], meta.posMax[1], meta.posMax[2]);

            // 合并网格：UV2.x = vid + 0.5 → 每个控制点的静止位置（模型根空间）
            Vector3[] verts = merged.vertices;
            Vector2[] uv2 = merged.uv2;
            var rest = new Vector3[Mathf.Max(meta.vertexCount, 1)];
            var seen = new bool[rest.Length];
            for (int i = 0; i < verts.Length && i < uv2.Length; i++)
            {
                int vid = Mathf.FloorToInt(uv2[i].x);
                if (vid >= 0 && vid < rest.Length && !seen[vid])
                {
                    seen[vid] = true;
                    rest[vid] = verts[i];
                }
            }

            var model = new VatModel
            {
                FrameCount = n,
                Periodic = meta.periodicWrap,
                MetaStride = meta.strideMetersPerCycle,
                SoleKey = new Vector3[LegIds.Length, n],
                Grounded = new bool[LegIds.Length, n],
                FootMinXZ = new Vector2[LegIds.Length, n],
                FootMaxXZ = new Vector2[LegIds.Length, n],
            };

            for (int leg = 0; leg < LegIds.Length; leg++)
            {
                VatMetaPart part = Array.Find(meta.partOrder, p => p != null && p.name == "p_leg_foot_" + LegIds[leg]);
                if (part == null)
                {
                    error = "meta.partOrder 缺 p_leg_foot_" + LegIds[leg];
                    return null;
                }
                float restMinY = float.MaxValue;
                for (int v = part.vertexOffset; v < part.vertexOffset + part.vertexCount; v++)
                {
                    if (seen[v]) restMinY = Mathf.Min(restMinY, rest[v].y);
                }
                var sole = new List<int>(128);
                var all = new List<int>(part.vertexCount);
                for (int v = part.vertexOffset; v < part.vertexOffset + part.vertexCount; v++)
                {
                    if (!seen[v]) continue;
                    all.Add(v);
                    if (rest[v].y <= restMinY + SoleBandM) sole.Add(v);
                }

                float minSoleY = float.MaxValue;
                for (int f = 0; f < n; f++)
                {
                    Vector3 acc = Vector3.zero;
                    for (int s = 0; s < sole.Count; s++)
                    {
                        acc += rest[sole[s]] + Decode(px, texW, vpr, rpf, pMin, pMax, sole[s], f);
                    }
                    Vector3 c = acc / Mathf.Max(1, sole.Count);
                    model.SoleKey[leg, f] = c;
                    minSoleY = Mathf.Min(minSoleY, c.y);

                    var mn = new Vector2(float.MaxValue, float.MaxValue);
                    var mx = new Vector2(float.MinValue, float.MinValue);
                    for (int a = 0; a < all.Count; a += 3)
                    {
                        Vector3 p = rest[all[a]] + Decode(px, texW, vpr, rpf, pMin, pMax, all[a], f);
                        mn = Vector2.Min(mn, new Vector2(p.x, p.z));
                        mx = Vector2.Max(mx, new Vector2(p.x, p.z));
                    }
                    model.FootMinXZ[leg, f] = mn;
                    model.FootMaxXZ[leg, f] = mx;
                }
                for (int f = 0; f < n; f++)
                {
                    model.Grounded[leg, f] = model.SoleKey[leg, f].y <= minSoleY + GroundedEpsM;
                }
            }
            return model;
        }

        private static Vector3 Decode(Color32[] px, int texW, int vpr, int rpf, Vector3 pMin, Vector3 pMax, int vid, int frame)
        {
            int col = vid % vpr;
            int row = frame * rpf + vid / vpr;
            int idx = row * texW + col;
            if (idx < 0 || idx >= px.Length) return Vector3.zero;
            Color32 c = px[idx];
            var o = new Vector3(
                Mathf.Lerp(pMin.x, pMax.x, c.r / 255f),
                Mathf.Lerp(pMin.y, pMax.y, c.g / 255f),
                Mathf.Lerp(pMin.z, pMax.z, c.b / 255f));
            o.x = -o.x; // 与 shader 一致：uv1.y > 0.5 时 X 镜像
            return o;
        }

        // ───────────────────────── 贴图层面的几何指标 ─────────────────────────

        public static void AnalyzeVatTexture(VatModel m, GaitReport rep, Action<bool, string> check)
        {
            int n = m.FrameCount;
            float minSweep = float.MaxValue, maxSweep = 0f, strideSum = 0f;
            var sb = new StringBuilder();
            for (int leg = 0; leg < LegIds.Length; leg++)
            {
                // 找一段循环意义上连续的支撑帧（起点 = 前一帧不着地）
                int start = -1;
                for (int f = 0; f < n; f++)
                {
                    if (m.Grounded[leg, f] && !m.Grounded[leg, (f - 1 + n) % n]) { start = f; break; }
                }
                var st = new LegTextureStat { leg = LegIds[leg] };
                if (start < 0)
                {
                    rep.legs.Add(st);
                    continue;
                }
                int len = 0;
                while (len < n && m.Grounded[leg, (start + len) % n]) len++;
                st.stanceFrames = len;
                Vector3 a = m.SoleKey[leg, start];
                Vector3 b = m.SoleKey[leg, (start + len - 1) % n];
                st.stanceSweepX = Mathf.Abs(a.x - b.x);
                float meanDx = len > 1 ? (b.x - a.x) / (len - 1) : 0f;
                float maxDev = 0f, zMin = float.MaxValue, zMax = float.MinValue;
                for (int k = 0; k < len; k++)
                {
                    Vector3 p = m.SoleKey[leg, (start + k) % n];
                    zMin = Mathf.Min(zMin, p.z);
                    zMax = Mathf.Max(zMax, p.z);
                    if (k > 0)
                    {
                        float dx = p.x - m.SoleKey[leg, (start + k - 1) % n].x;
                        if (Mathf.Abs(meanDx) > 1e-6f) maxDev = Mathf.Max(maxDev, Mathf.Abs(dx - meanDx) / Mathf.Abs(meanDx));
                    }
                }
                st.linearityMaxDev = maxDev;
                st.lateralZDev = zMax - zMin;
                st.strideFromStance = Mathf.Abs(meanDx) * n;
                float yMin = float.MaxValue, yMax = float.MinValue;
                for (int f = 0; f < n; f++)
                {
                    yMin = Mathf.Min(yMin, m.SoleKey[leg, f].y);
                    yMax = Mathf.Max(yMax, m.SoleKey[leg, f].y);
                }
                st.liftHeight = yMax - yMin;
                // 接缝：末帧 → 首帧位移与平均相邻位移之比（0 = 首尾重复帧卡顿）
                float seam = (m.SoleKey[leg, 0] - m.SoleKey[leg, n - 1]).magnitude;
                float avg = 0f;
                for (int f = 1; f < n; f++) avg += (m.SoleKey[leg, f] - m.SoleKey[leg, f - 1]).magnitude;
                avg /= (n - 1);
                st.seamStepRatio = avg > 1e-6f ? seam / avg : 0f;
                rep.legs.Add(st);
                minSweep = Mathf.Min(minSweep, st.stanceSweepX);
                maxSweep = Mathf.Max(maxSweep, st.stanceSweepX);
                strideSum += st.strideFromStance;
                sb.Append($"{st.leg}:扫掠{st.stanceSweepX:F3}m/支撑{len}帧/线性{st.linearityMaxDev:P1}/横移{st.lateralZDev * 1000f:F1}mm/抬脚{st.liftHeight:F3}m/接缝{st.seamStepRatio:F2}；");
            }
            rep.measuredStride = strideSum / LegIds.Length;
            rep.metaStride = m.MetaStride;
            rep.periodicWrap = m.Periodic;
            rep.frameCount = n;

            // 同侧相邻脚掌 XZ 包围盒在 X 方向的最小净空（fl-ml、ml-rl、fr-mr、mr-rr）
            int[,] pairs = { { 0, 1 }, { 1, 2 }, { 3, 4 }, { 4, 5 } };
            float minGap = float.MaxValue;
            for (int pi = 0; pi < pairs.GetLength(0); pi++)
            {
                for (int f = 0; f < n; f++)
                {
                    int a = pairs[pi, 0], b = pairs[pi, 1];
                    float gapX = Mathf.Max(m.FootMinXZ[a, f].x - m.FootMaxXZ[b, f].x, m.FootMinXZ[b, f].x - m.FootMaxXZ[a, f].x);
                    float gapZ = Mathf.Max(m.FootMinXZ[a, f].y - m.FootMaxXZ[b, f].y, m.FootMinXZ[b, f].y - m.FootMaxXZ[a, f].y);
                    minGap = Mathf.Min(minGap, Mathf.Max(gapX, gapZ)); // 两脚 XZ 包围盒在任一轴上分离即不重叠
                }
            }
            rep.minNeighborGapTexture = minGap;

            bool allSweepOk = true, allLinear = true, allLateral = true, allLift = true, allSeam = true;
            foreach (LegTextureStat s in rep.legs)
            {
                allSweepOk &= s.stanceSweepX >= VatSweepMin && s.stanceSweepX <= VatSweepMax;
                allLinear &= s.linearityMaxDev <= 0.15f;
                allLateral &= s.lateralZDev <= 0.006f;
                allLift &= s.liftHeight >= 0.20f;
                allSeam &= s.seamStepRatio >= 0.5f;
            }
            check(true, "（信息）VAT 贴图逐腿：" + sb);
            check(allSweepOk && minSweep > 0f && maxSweep / minSweep <= VatSweepConsistency,
                $"VAT 6 腿支撑期扫掠 {minSweep:F3}~{maxSweep:F3} m（限 {VatSweepMin}~{VatSweepMax}），一致性 max/min={(minSweep > 0f ? maxSweep / minSweep : 0f):F3}（≤ {VatSweepConsistency}）");
            check(allLinear && allLateral, $"VAT 支撑期匀速直线：每帧 ΔX 偏离均值 ≤ 15%={allLinear}、横移 ≤ 6 mm={allLateral}");
            check(allLift, $"VAT 摆动期抬脚高度全部 ≥ 0.20 m：{allLift}");
            check(allSeam && m.Periodic, $"VAT 首尾无重复帧（31→0 步长 ≥ 相邻均值 50%={allSeam}，meta.periodicWrap={m.Periodic}）");
            check(m.MetaStride > 0f && Mathf.Abs(m.MetaStride - rep.measuredStride) <= 0.02f,
                $"meta.strideMetersPerCycle={m.MetaStride:F3} 与贴图实测 {rep.measuredStride:F3} m 一致（≤ 2 cm）");
            check(minGap >= MinNeighborGapM, $"VAT 同侧邻脚脚掌 XZ 包围盒最小净空 {minGap:F3} m（≥ {MinNeighborGapM}）");
        }

        // ───────────────────────── VAT 运行时驱动（位移锁相）世界坐标滑步 ─────────────────────────

        private sealed class LegTrack
        {
            public bool InStance;
            public Vector3 Touch;
            public Vector3 BodyAtTouch;
            public Vector3 LastBody;
            public float SegDrift;
            public int Segments;
            public float MaxDrift;
            public double SumSq;
            public int Samples;
            public float MaxSlip;
        }

        public delegate float SpeedProfile(int frame, out float dt);

        /// <summary>
        /// 驱动一台合并网格 VAT 六足：每帧沿模型 +X（车头）平移 v·dt，调 LeggedVatDriver.Update，再从渲染器 MPB 读回 _VatPhase/_VatSpeed，
        /// 按 shader 规则复刻 6 只脚底世界坐标，统计支撑期漂移、打滑率、帧跳变与暂停冻结。
        /// </summary>
        public static ScenarioStat ProbeVatDriver(VatModel m, string name, int frames, SpeedProfile profile, Mesh merged, Material[] mats)
        {
            var stat = new ScenarioStat { chain = "VAT", name = name, frames = frames, minNeighborGap = float.NaN };
            var go = new GameObject("gait_vat_probe") { hideFlags = HideFlags.HideAndDontSave };
            var mpb = new MaterialPropertyBlock();
            try
            {
                var mf = go.AddComponent<MeshFilter>();
                var mr = go.AddComponent<MeshRenderer>();
                var driver = new LeggedVatDriver();
                driver.BindWithAssets(mf, mr, merged, mats, 0.0f);
                var tracks = new LegTrack[LegIds.Length];
                for (int i = 0; i < tracks.Length; i++) tracks[i] = new LegTrack();
                float stride = m.MetaStride > 0f ? m.MetaStride : 1f;
                float prevPhase = ReadPhase(mr, mpb, out float speed0);
                bool legacyTimeMode = Mathf.Abs(speed0) > 1e-5f;
                var prevSoles = new Vector3[LegIds.Length];
                for (int leg = 0; leg < LegIds.Length; leg++) prevSoles[leg] = go.transform.TransformPoint(m.SoleAt(leg, prevPhase, out _));

                for (int f = 0; f < frames; f++)
                {
                    float v = profile(f, out float dt);
                    go.transform.position += go.transform.right * (v * dt);
                    driver.Update(dt, new VehicleRigSignals { MoveSpeed = v });
                    float phase = ReadPhase(mr, mpb, out float spd);
                    legacyTimeMode |= Mathf.Abs(spd) > 1e-5f;
                    float dPhase = Mathf.DeltaAngle(prevPhase * 360f, phase * 360f) / 360f;
                    float expect = v * dt / stride;
                    // 帧跳变 = 相位增量偏离“位移/步距”超过 2%（步距常数微差由滑步指标兜底）
                    stat.maxPhaseJump = Mathf.Max(stat.maxPhaseJump, Mathf.Max(0f, Mathf.Abs(dPhase - expect) - 0.02f * Mathf.Abs(expect)));
                    prevPhase = phase;

                    Vector3 body = go.transform.position;
                    for (int leg = 0; leg < LegIds.Length; leg++)
                    {
                        Vector3 sole = go.transform.TransformPoint(m.SoleAt(leg, phase, out bool inStance));
                        if (dt <= 0f)
                        {
                            stat.pauseMaxMoveMm = Mathf.Max(stat.pauseMaxMoveMm, (sole - prevSoles[leg]).magnitude * 1000f);
                        }
                        prevSoles[leg] = sole;
                        AccumulateStance(tracks[leg], inStance, sole, body, stat);
                    }
                }
                double sumSq = 0; int samples = 0;
                foreach (LegTrack t in tracks)
                {
                    if (t.InStance) CloseSegment(t);
                    stat.stanceSegments += t.Segments;
                    stat.maxDriftMm = Mathf.Max(stat.maxDriftMm, t.MaxDrift * 1000f);
                    stat.maxSlipRatio = Mathf.Max(stat.maxSlipRatio, t.MaxSlip);
                    sumSq += t.SumSq; samples += t.Samples;
                }
                stat.rmsDriftMm = samples > 0 ? (float)Math.Sqrt(sumSq / samples) * 1000f : 0f;
                if (legacyTimeMode)
                {
                    stat.note = "_VatSpeed≠0：仍走 shader 的 _Time 兼容模式（未切到位移锁相）";
                }
                stat.passed = !legacyTimeMode && stat.stanceSegments > 0
                              && stat.maxDriftMm <= VatMaxDriftMm && stat.maxSlipRatio <= VatMaxSlipRatio
                              && stat.maxPhaseJump <= 1e-5f && stat.pauseMaxMoveMm <= 1e-3f;
            }
            finally
            {
                Object.DestroyImmediate(go);
            }
            return stat;
        }

        // 打滑率 = 整段支撑期最大水平漂移 / 该段车身水平位移（仅统计车身移动 ≥ 0.2 m 的完整支撑段，避免落地瞬间量化噪声被小分母放大）
        private static void AccumulateStance(LegTrack t, bool inStance, Vector3 sole, Vector3 body, ScenarioStat stat)
        {
            if (inStance)
            {
                if (!t.InStance)
                {
                    t.InStance = true;
                    t.Touch = sole;
                    t.BodyAtTouch = body;
                    t.SegDrift = 0f;
                    t.Segments++;
                }
                var d = new Vector2(sole.x - t.Touch.x, sole.z - t.Touch.z).magnitude;
                t.MaxDrift = Mathf.Max(t.MaxDrift, d);
                t.SegDrift = Mathf.Max(t.SegDrift, d);
                t.SumSq += d * (double)d;
                t.Samples++;
                t.LastBody = body;
            }
            else
            {
                if (t.InStance) CloseSegment(t);
                t.InStance = false;
            }
        }

        private static void CloseSegment(LegTrack t)
        {
            float bodyMove = new Vector2(t.LastBody.x - t.BodyAtTouch.x, t.LastBody.z - t.BodyAtTouch.z).magnitude;
            if (bodyMove >= 0.2f) t.MaxSlip = Mathf.Max(t.MaxSlip, t.SegDrift / bodyMove);
        }

        private static float ReadPhase(Renderer r, MaterialPropertyBlock mpb, out float speed)
        {
            r.GetPropertyBlock(mpb);
            speed = mpb.GetFloat(VatSpeedId);
            return mpb.GetFloat(VatPhaseId);
        }

        // ───────────────────────── 数值探针总入口 ─────────────────────────

        /// <summary>只跑数值探针（不需要显卡）。由 VehicleDynamicsValidate.Run 与命令行入口共用。</summary>
        public static GaitReport RunNumericProbes(Action<bool, string> check, Action<string> line)
        {
            var rep = new GaitReport { timestampUtc = DateTime.UtcNow.ToString("o"), device = SystemInfo.graphicsDeviceName };
            VatModel m = LoadVatModel(out string err);
            check(m != null, "VAT 位置贴图 + meta + 合并网格可解码" + (err != null ? "：" + err : string.Empty));
            if (m == null) return rep;
            AnalyzeVatTexture(m, rep, check);

            Mesh merged = AssetDatabase.LoadAssetAtPath<Mesh>(LeggedVatDriver.MergedMeshAssetPath);
            var mats = new Material[LeggedVatDriver.VatMaterialAssetPaths.Length];
            for (int i = 0; i < mats.Length; i++) mats[i] = AssetDatabase.LoadAssetAtPath<Material>(LeggedVatDriver.VatMaterialAssetPaths[i]);

            var scenarios = new (string Name, int Frames, SpeedProfile P)[]
            {
                ("直行 1.6 m/s", 240, (int f, out float dt) => { dt = FixedDt; return 1.6f; }),
                ("直行 2.2 m/s", 240, (int f, out float dt) => { dt = FixedDt; return 2.2f; }),
                ("直行 5.6 m/s", 240, (int f, out float dt) => { dt = FixedDt; return 5.6f; }),
                ("启停 0→5.6→0", 300, (int f, out float dt) => { dt = FixedDt; return f < 100 ? 5.6f * f / 100f : f < 200 ? 5.6f : Mathf.Max(0f, 5.6f * (300 - f) / 100f); }),
                ("倒车 -2.0 m/s", 240, (int f, out float dt) => { dt = FixedDt; return -2.0f; }),
                ("暂停冻结（2.2 m/s 中途 dt=0 × 30 帧）", 150, (int f, out float dt) => { dt = f >= 60 && f < 90 ? 0f : FixedDt; return 2.2f; }),
                ("2× 倍速（dt=1/30，2.2 m/s）", 120, (int f, out float dt) => { dt = 2f * FixedDt; return 2.2f; }),
            };
            foreach (var s in scenarios)
            {
                ScenarioStat st = ProbeVatDriver(m, s.Name, s.Frames, s.P, merged, mats);
                rep.scenarios.Add(st);
                check(st.passed,
                    $"VAT 位移锁相「{st.name}」：支撑段 {st.stanceSegments}、最大漂移 {st.maxDriftMm:F2} mm（≤ {VatMaxDriftMm}）、RMS {st.rmsDriftMm:F2} mm、打滑率 {st.maxSlipRatio:P2}（≤ {VatMaxSlipRatio:P0}）、相位跳变 {st.maxPhaseJump:E1}、暂停位移 {st.pauseMaxMoveMm:F3} mm" +
                    (string.IsNullOrEmpty(st.note) ? string.Empty : "；" + st.note));
            }

            // 100 台 VAT 驱动 60 帧零 GC
            var gos = new List<GameObject>(100);
            try
            {
                var drivers = new LeggedVatDriver[100];
                for (int i = 0; i < drivers.Length; i++)
                {
                    var go = new GameObject("gait_vat_gc_" + i) { hideFlags = HideFlags.HideAndDontSave };
                    gos.Add(go);
                    drivers[i] = new LeggedVatDriver();
                    drivers[i].BindWithAssets(go.AddComponent<MeshFilter>(), go.AddComponent<MeshRenderer>(), merged, mats, LeggedVatDriver.DeterministicPhase(i));
                }
                int frame = 0;
                bool zero = PresentationValidate.MeasureZeroAlloc(() =>
                {
                    for (int f = 0; f < 60; f++, frame++)
                    {
                        float v = 1.5f + (frame % 50) * 0.08f;
                        for (int i = 0; i < drivers.Length; i++) drivers[i].Update(FixedDt, new VehicleRigSignals { MoveSpeed = v });
                    }
                }, out string gc);
                check(zero, "100 台 LeggedVatDriver 位移锁相 60 帧零 GC：" + gc);
                bool noClone = true;
                foreach (GameObject go in gos)
                {
                    Material[] sm = go.GetComponent<MeshRenderer>().sharedMaterials;
                    for (int s = 0; s < sm.Length; s++) noClone &= ReferenceEquals(sm[s], mats[s]);
                }
                check(noClone, "100 台 VAT 共享 4 材质零克隆");
            }
            finally
            {
                foreach (GameObject go in gos) if (go != null) Object.DestroyImmediate(go);
            }

            RunIkProbes(rep, check);
            return rep;
        }

        // ───────────────────────── 实战六足：世界空间锁脚 2-Link IK ─────────────────────────

        public const string LeggedPrefabPath = "Assets/GameRes/Raw/Actor/Machine/mch_player_legged_base/mch_player_legged_base.prefab";
        public const float IkMaxDriftMm = 2f;
        public const float IkMaxSlipRatio = 0.01f;
        public const float IkSweepMin = 0.62f;
        public const float IkSweepMax = 0.74f;
        public const float IkMinLift = 0.20f;
        private const int IkKeyBase = 0x5A1E0000;

        public delegate float IkProfile(int frame, out float dt, out float yawDegPerSec);

        /// <summary>一台探针用实战六足：根节点（玩法位姿） + 正式 Prefab 实例（+X 车头）。</summary>
        public sealed class IkRig
        {
            public int Key;
            public GameObject Root;
            public Transform Model;
            public Renderer[] FootRenderers = new Renderer[6];   // 按 IK 腿序 fl, mr, rl, fr, ml, rr
            public Transform[] Hips = new Transform[6];
            public Transform[] Knees = new Transform[6];
            public Transform[] Ankles = new Transform[6];
            public Vector3[] RestBendLocal = new Vector3[6];
            public Material[][] SharedMats;
            public Renderer[] AllRenderers;
        }

        public static IkRig CreateIkRig(int key, GameObject prefab, Vector3 pos, object owner)
        {
            var rig = new IkRig { Key = key, Root = new GameObject("gait_ik_probe_" + key) { hideFlags = HideFlags.DontSave } };
            rig.Root.transform.position = pos;
            GameObject model = Object.Instantiate(prefab, rig.Root.transform, false);
            model.hideFlags = HideFlags.DontSave;
            rig.Model = model.transform;
            rig.AllRenderers = model.GetComponentsInChildren<Renderer>(true);
            rig.SharedMats = new Material[rig.AllRenderers.Length][];
            for (int i = 0; i < rig.AllRenderers.Length; i++) rig.SharedMats[i] = rig.AllRenderers[i].sharedMaterials;
            Transform[] all = model.GetComponentsInChildren<Transform>(true);
            for (int leg = 0; leg < 6; leg++)
            {
                string n = LeggedIkGaitSystem.GetLegName(leg);
                foreach (Transform t in all)
                {
                    if (t.name == "j_leg_" + n + "_hip") rig.Hips[leg] = t;
                    else if (t.name == "j_leg_" + n + "_knee") rig.Knees[leg] = t;
                    else if (t.name == "j_leg_" + n + "_ankle") rig.Ankles[leg] = t;
                    else if (t.name == "p_leg_foot_" + n) rig.FootRenderers[leg] = t.GetComponent<Renderer>();
                }
                if (rig.Hips[leg] != null && rig.Knees[leg] != null && rig.Ankles[leg] != null)
                {
                    rig.RestBendLocal[leg] = BendNormalLocal(rig, leg);
                }
            }
            if (!LeggedIkGaitSystem.Register(key, rig.Root.transform, rig.Model, owner))
            {
                Object.DestroyImmediate(rig.Root);
                return null;
            }
            return rig;
        }

        private static Vector3 BendNormalLocal(IkRig rig, int leg)
        {
            Vector3 h = rig.Model.InverseTransformPoint(rig.Hips[leg].position);
            Vector3 k = rig.Model.InverseTransformPoint(rig.Knees[leg].position);
            Vector3 a = rig.Model.InverseTransformPoint(rig.Ankles[leg].position);
            return Vector3.Cross(k - h, a - k);
        }

        private static float FootGap(Renderer a, Renderer b)
        {
            if (a == null || b == null) return float.NaN;
            MeshFilter mfa = a.GetComponent<MeshFilter>();
            MeshFilter mfb = b.GetComponent<MeshFilter>();
            if (mfa == null || mfb == null || mfa.sharedMesh == null || mfb.sharedMesh == null)
            {
                Bounds ba = a.bounds, bb = b.bounds;
                return Mathf.Max(Mathf.Max(ba.min.x - bb.max.x, bb.min.x - ba.max.x),
                                 Mathf.Max(ba.min.z - bb.max.z, bb.min.z - ba.max.z));
            }
            // 旋转不变 2D XZ 分离轴（OBB SAT）：用每个脚掌自身网格局部包围盒 8 角点变换到世界 XZ，避免车体转向时世界 AABB 对角线膨胀误报
            Bounds la = mfa.sharedMesh.bounds, lb = mfb.sharedMesh.bounds;
            Matrix4x4 ma = a.transform.localToWorldMatrix, mb = b.transform.localToWorldMatrix;
            Vector3 ca = ma.MultiplyPoint3x4(la.center), cb = mb.MultiplyPoint3x4(lb.center);
            Vector2 d = new Vector2(cb.x - ca.x, cb.z - ca.z);
            Vector2 axA0 = ProjectAxisXZ(a.transform.right);
            Vector2 axA1 = ProjectAxisXZ(a.transform.forward);
            Vector2 axB0 = ProjectAxisXZ(b.transform.right);
            Vector2 axB1 = ProjectAxisXZ(b.transform.forward);
            Vector2 axD = d.sqrMagnitude > 1e-6f ? d.normalized : Vector2.right;
            float best = float.NegativeInfinity;
            best = Mathf.Max(best, SatAxisGapXZ(la, ma, lb, mb, axA0));
            best = Mathf.Max(best, SatAxisGapXZ(la, ma, lb, mb, axA1));
            best = Mathf.Max(best, SatAxisGapXZ(la, ma, lb, mb, axB0));
            best = Mathf.Max(best, SatAxisGapXZ(la, ma, lb, mb, axB1));
            best = Mathf.Max(best, SatAxisGapXZ(la, ma, lb, mb, axD));
            return best;
        }

        private static Vector2 ProjectAxisXZ(Vector3 v)
        {
            var u = new Vector2(v.x, v.z);
            return u.sqrMagnitude > 1e-6f ? u.normalized : Vector2.right;
        }

        private static float SatAxisGapXZ(Bounds la, Matrix4x4 ma, Bounds lb, Matrix4x4 mb, Vector2 axis)
        {
            ProjectBoundsXZ(la, ma, axis, out float minA, out float maxA);
            ProjectBoundsXZ(lb, mb, axis, out float minB, out float maxB);
            return Mathf.Max(minA - maxB, minB - maxA);
        }

        private static void ProjectBoundsXZ(Bounds b, Matrix4x4 m, Vector2 axis, out float minP, out float maxP)
        {
            minP = float.PositiveInfinity;
            maxP = float.NegativeInfinity;
            Vector3 c = b.center, e = b.extents;
            for (int i = 0; i < 8; i++)
            {
                var corner = new Vector3(
                    c.x + ((i & 1) == 0 ? -e.x : e.x),
                    c.y + ((i & 2) == 0 ? -e.y : e.y),
                    c.z + ((i & 4) == 0 ? -e.z : e.z));
                Vector3 w = m.MultiplyPoint3x4(corner);
                float p = w.x * axis.x + w.z * axis.y;
                if (p < minP) minP = p;
                if (p > maxP) maxP = p;
            }
        }

        private sealed class IkLegTrack
        {
            public bool Grounded;
            public bool HasPlant;
            public Vector3 Touch;
            public Vector3 BodyAtTouch;
            public Vector3 LastBody;
            public Vector3 LastPlant;
            public float LocalXAtTouch;
            public float SwingPeak;
            public float SegDrift;
        }

        /// <summary>
        /// 驱动一台实战六足：每帧按剖面移动/转向根节点、喂 SetBodySignals、StepAll(dt)，再用 TryGetFootWorldPositions（真实写入后的 ankle 变换）统计：
        /// 支撑期水平漂移 / 打滑率 / 世界步长 / 车身局部扫掠 / 抬脚高度 / 邻脚间距 / 膝盖反折 / 暂停冻结。
        /// </summary>
        public static ScenarioStat ProbeIk(IkRig rig, string name, int frames, IkProfile profile, MicroReliefSurfaceSampler sampler, bool followTerrain, int warmFrames = 30)
        {
            var stat = new ScenarioStat { chain = "IK", name = name, frames = frames, minNeighborGap = float.MaxValue };
            var soles = new float3[6];
            var grounded = new byte[6];
            var tracks = new IkLegTrack[6];
            for (int i = 0; i < 6; i++) tracks[i] = new IkLegTrack();
            var jointSnap = new Quaternion[18];
            double sumSq = 0; int samples = 0;
            float sumStep = 0f; int nStep = 0; float sumSweep = 0f; int nSweep = 0;
            float minLift = float.MaxValue; int swings = 0;
            bool kneeOk = true, finite = true;
            Transform root = rig.Root.transform;

            for (int f = -warmFrames; f < frames; f++)
            {
                float v, yaw, dt;
                if (f < 0) { v = 0f; yaw = 0f; dt = FixedDt; }
                else v = profile(f, out dt, out yaw);
                bool paused = dt <= 0f;
                if (paused) SnapshotJoints(rig, jointSnap);
                if (!paused)
                {
                    root.rotation = Quaternion.Euler(0f, yaw * dt, 0f) * root.rotation;
                    Vector3 p = root.position + root.right * (v * dt);
                    if (followTerrain)
                    {
                        sampler.SampleSurface(new float2(p.x, p.z), out float h, out _);
                        p.y = h;
                    }
                    root.position = p;
                }
                LeggedIkGaitSystem.SetBodySignals(rig.Key, v, yaw);
                LeggedIkGaitSystem.StepAll(dt);
                if (!LeggedIkGaitSystem.TryGetFootWorldPositions(rig.Key, soles, grounded))
                {
                    stat.note = "TryGetFootWorldPositions 返回 false";
                    return stat;
                }
                if (paused)
                {
                    stat.pauseMaxMoveMm = Mathf.Max(stat.pauseMaxMoveMm, JointDeltaDeg(rig, jointSnap));
                }
                if (f < 0) continue;

                Vector3 body = root.position;
                for (int leg = 0; leg < 6; leg++)
                {
                    var sole = new Vector3(soles[leg].x, soles[leg].y, soles[leg].z);
                    finite &= float.IsFinite(sole.x) && float.IsFinite(sole.y) && float.IsFinite(sole.z);
                    IkLegTrack t = tracks[leg];
                    bool g = grounded[leg] != 0;
                    if (g)
                    {
                        if (!t.Grounded)
                        {
                            if (t.HasPlant)
                            {
                                sumStep += new Vector2(sole.x - t.LastPlant.x, sole.z - t.LastPlant.z).magnitude;
                                nStep++;
                                if (t.SwingPeak > 0f) { minLift = Mathf.Min(minLift, t.SwingPeak); swings++; }
                            }
                            t.Touch = sole;
                            t.BodyAtTouch = body;
                            t.SegDrift = 0f;
                            t.LocalXAtTouch = rig.Model.InverseTransformPoint(sole).x;
                            t.HasPlant = true;
                            t.LastPlant = sole;
                            stat.stanceSegments++;
                        }
                        float d = new Vector2(sole.x - t.Touch.x, sole.z - t.Touch.z).magnitude;
                        stat.maxDriftMm = Mathf.Max(stat.maxDriftMm, d * 1000f);
                        sumSq += d * (double)d; samples++;
                        t.SegDrift = Mathf.Max(t.SegDrift, d);
                        t.LastBody = body;
                    }
                    else
                    {
                        if (t.Grounded && t.HasPlant)
                        {
                            float segMove = new Vector2(t.LastBody.x - t.BodyAtTouch.x, t.LastBody.z - t.BodyAtTouch.z).magnitude;
                            if (segMove >= 0.2f) stat.maxSlipRatio = Mathf.Max(stat.maxSlipRatio, t.SegDrift / segMove);
                            // 车身系扫掠 = 离地时脚在车身系的 X 与落地时之差（世界点不动、车身前移）
                            sumSweep += Mathf.Abs(rig.Model.InverseTransformPoint(t.Touch).x - t.LocalXAtTouch);
                            nSweep++;
                            t.SwingPeak = 0f;
                        }
                        sampler.SampleSurface(new float2(sole.x, sole.z), out float gh, out _);
                        t.SwingPeak = Mathf.Max(t.SwingPeak, sole.y - gh);
                    }
                    t.Grounded = g;

                    if (rig.Hips[leg] != null)
                    {
                        Vector3 bend = BendNormalLocal(rig, leg);
                        if (Vector3.Dot(bend.normalized, rig.RestBendLocal[leg].normalized) < 0.2f) kneeOk = false;
                    }
                }
                stat.minNeighborGap = Mathf.Min(stat.minNeighborGap,
                    Mathf.Min(Mathf.Min(FootGap(rig.FootRenderers[0], rig.FootRenderers[4]), FootGap(rig.FootRenderers[4], rig.FootRenderers[2])),
                              Mathf.Min(FootGap(rig.FootRenderers[3], rig.FootRenderers[1]), FootGap(rig.FootRenderers[1], rig.FootRenderers[5]))));
            }
            for (int leg = 0; leg < 6; leg++)
            {
                if (tracks[leg].Grounded && tracks[leg].HasPlant)
                {
                    float segMove = new Vector2(tracks[leg].LastBody.x - tracks[leg].BodyAtTouch.x, tracks[leg].LastBody.z - tracks[leg].BodyAtTouch.z).magnitude;
                    if (segMove >= 0.2f) stat.maxSlipRatio = Mathf.Max(stat.maxSlipRatio, tracks[leg].SegDrift / segMove);
                }
            }
            stat.rmsDriftMm = samples > 0 ? (float)Math.Sqrt(sumSq / samples) * 1000f : 0f;
            stat.meanStepLength = nStep > 0 ? sumStep / nStep : 0f;
            stat.meanLocalSweep = nSweep > 0 ? sumSweep / nSweep : 0f;
            stat.maxLift = swings > 0 ? minLift : 0f; // 记录「最低的一次摆动峰值」
            bool noClone = true;
            for (int i = 0; i < rig.AllRenderers.Length; i++)
            {
                Material[] now = rig.AllRenderers[i].sharedMaterials;
                for (int m = 0; m < now.Length; m++) noClone &= ReferenceEquals(now[m], rig.SharedMats[i][m]);
            }
            if (!kneeOk) stat.note += "膝盖弯曲方向与 Rest 相反（反折）；";
            if (!finite) stat.note += "脚底坐标出现 NaN/Inf；";
            if (!noClone) stat.note += "共享材质被克隆；";
            stat.passed = kneeOk && finite && noClone && stat.stanceSegments > 0
                          && stat.maxDriftMm <= IkMaxDriftMm && stat.maxSlipRatio <= IkMaxSlipRatio
                          && stat.pauseMaxMoveMm <= 1e-4f && stat.minNeighborGap >= MinNeighborGapM;
            return stat;
        }

        private static void SnapshotJoints(IkRig rig, Quaternion[] snap)
        {
            for (int leg = 0; leg < 6; leg++)
            {
                snap[leg * 3] = rig.Hips[leg] != null ? rig.Hips[leg].localRotation : Quaternion.identity;
                snap[leg * 3 + 1] = rig.Knees[leg] != null ? rig.Knees[leg].localRotation : Quaternion.identity;
                snap[leg * 3 + 2] = rig.Ankles[leg] != null ? rig.Ankles[leg].localRotation : Quaternion.identity;
            }
        }

        private static float JointDeltaDeg(IkRig rig, Quaternion[] snap)
        {
            float m = 0f;
            for (int leg = 0; leg < 6; leg++)
            {
                if (rig.Hips[leg] == null) continue;
                m = Mathf.Max(m, Quaternion.Angle(snap[leg * 3], rig.Hips[leg].localRotation));
                m = Mathf.Max(m, Quaternion.Angle(snap[leg * 3 + 1], rig.Knees[leg].localRotation));
                m = Mathf.Max(m, Quaternion.Angle(snap[leg * 3 + 2], rig.Ankles[leg].localRotation));
            }
            return m;
        }

        public static void RunIkProbes(GaitReport rep, Action<bool, string> check)
        {
            GameObject prefab = AssetDatabase.LoadAssetAtPath<GameObject>(LeggedPrefabPath);
            check(prefab != null && LeggedIkGaitSystem.HasValidHexapodRig(prefab.transform), "正式六足 Prefab 具备完整 6 腿 × 3 关节（hip/knee/ankle）");
            if (prefab == null) return;
            var owner = new object();
            MicroReliefSurfaceSampler flat = MicroReliefSurfaceSampler.Flat;
            MicroReliefSurfaceSampler wave = MicroReliefSurfaceSampler.CreateWave(0.06f, 3.2f);
            var scenarios = new (string Name, int Frames, IkProfile P, bool Terrain, bool CheckSweep, bool CheckLift)[]
            {
                ("直行 1.6 m/s", 300, (int f, out float dt, out float y) => { dt = FixedDt; y = 0f; return 1.6f; }, false, false, true),
                ("直行 2.2 m/s", 300, (int f, out float dt, out float y) => { dt = FixedDt; y = 0f; return 2.2f; }, false, false, true),
                ("直行 5.6 m/s", 300, (int f, out float dt, out float y) => { dt = FixedDt; y = 0f; return 5.6f; }, false, true, true),
                ("启停 0→5.6→0", 360, (int f, out float dt, out float y) => { dt = FixedDt; y = 0f; return f < 120 ? 5.6f * f / 120f : f < 240 ? 5.6f : Mathf.Max(0f, 5.6f * (330 - f) / 90f); }, false, false, false),
                ("倒车 -2.0 m/s", 300, (int f, out float dt, out float y) => { dt = FixedDt; y = 0f; return -2.0f; }, false, false, false),
                ("原地转向 90°/s", 300, (int f, out float dt, out float y) => { dt = FixedDt; y = 90f; return 0f; }, false, false, false),
                ("行进转向 2.2 m/s + 90°/s", 300, (int f, out float dt, out float y) => { dt = FixedDt; y = 90f; return 2.2f; }, false, false, false),
                ("暂停冻结（2.2 m/s 中途 dt=0 × 30 帧）", 180, (int f, out float dt, out float y) => { dt = f >= 90 && f < 120 ? 0f : FixedDt; y = 0f; return 2.2f; }, false, false, false),
                ("2× 倍速（dt=1/30，2.2 m/s）", 150, (int f, out float dt, out float y) => { dt = 2f * FixedDt; y = 0f; return 2.2f; }, false, false, false),
                ("起伏地形（波浪 ±0.06 m，2.2 m/s）", 300, (int f, out float dt, out float y) => { dt = FixedDt; y = 0f; return 2.2f; }, true, false, false),
            };
            int k = 0;
            foreach (var s in scenarios)
            {
                IkRig rig = null;
                try
                {
                    MicroReliefSurfaceSampler smp = s.Terrain ? wave : flat;
                    LeggedIkGaitSystem.SetSurfaceSampler(smp);
                    rig = CreateIkRig(IkKeyBase + k++, prefab, Vector3.zero, owner);
                    if (rig == null)
                    {
                        check(false, $"IK「{s.Name}」：LeggedIkGaitSystem.Register 失败");
                        continue;
                    }
                    ScenarioStat st = ProbeIk(rig, s.Name, s.Frames, s.P, smp, s.Terrain);
                    bool sweepOk = !s.CheckSweep || (st.meanLocalSweep >= IkSweepMin && st.meanLocalSweep <= IkSweepMax);
                    bool liftOk = !s.CheckLift || st.maxLift >= IkMinLift;
                    st.passed &= sweepOk && liftOk;
                    rep.scenarios.Add(st);
                    check(st.passed,
                        $"IK 锁脚「{st.name}」：落脚 {st.stanceSegments} 次、支撑期最大漂移 {st.maxDriftMm:F3} mm（≤ {IkMaxDriftMm}）、RMS {st.rmsDriftMm:F3} mm、打滑率 {st.maxSlipRatio:P2}（≤ {IkMaxSlipRatio:P0}）、" +
                        $"世界步长 {st.meanStepLength:F3} m、车身系扫掠 {st.meanLocalSweep:F3} m{(s.CheckSweep ? $"（限 {IkSweepMin}~{IkSweepMax}）" : string.Empty)}、" +
                        $"最低摆动抬脚 {st.maxLift:F3} m{(s.CheckLift ? $"（≥ {IkMinLift}）" : string.Empty)}、邻脚最小间距 {st.minNeighborGap:F3} m（≥ {MinNeighborGapM}）、暂停关节变化 {st.pauseMaxMoveMm:F4}°" +
                        (string.IsNullOrEmpty(st.note) ? string.Empty : "；" + st.note));
                }
                finally
                {
                    if (rig != null)
                    {
                        LeggedIkGaitSystem.Unregister(rig.Key);
                        Object.DestroyImmediate(rig.Root);
                    }
                    LeggedIkGaitSystem.ClearSurfaceSamplerOverride();
                }
            }

            // 120 台全六足：60 帧零 GC + CPU p50
            var rigs = new List<IkRig>(120);
            try
            {
                LeggedIkGaitSystem.SetSurfaceSampler(flat);
                for (int i = 0; i < 120; i++)
                {
                    IkRig r = CreateIkRig(IkKeyBase + 1000 + i, prefab, new Vector3((i % 12) * 4f, 0f, (i / 12) * 4f + 100f), owner);
                    if (r != null) rigs.Add(r);
                }
                int frame = 0;
                void Step()
                {
                    float v = 1.0f + (frame % 90) * 0.05f;
                    float yaw = (frame / 90) % 2 == 0 ? 0f : 45f;
                    for (int i = 0; i < rigs.Count; i++)
                    {
                        Transform t = rigs[i].Root.transform;
                        t.rotation = Quaternion.Euler(0f, yaw * FixedDt, 0f) * t.rotation;
                        t.position += t.right * (v * FixedDt);
                        LeggedIkGaitSystem.SetBodySignals(rigs[i].Key, v, yaw);
                    }
                    LeggedIkGaitSystem.StepAll(FixedDt);
                    frame++;
                }
                for (int w = 0; w < 30; w++) Step();
                bool zero = PresentationValidate.MeasureZeroAlloc(() => { for (int f = 0; f < 60; f++) Step(); }, out string gc);
                var times = new List<double>(240);
                var sw = new Stopwatch();
                for (int f = 0; f < 240; f++)
                {
                    for (int i = 0; i < rigs.Count; i++)
                    {
                        Transform t = rigs[i].Root.transform;
                        t.position += t.right * (2.2f * FixedDt);
                        LeggedIkGaitSystem.SetBodySignals(rigs[i].Key, 2.2f, 0f);
                    }
                    sw.Restart();
                    LeggedIkGaitSystem.StepAll(FixedDt);
                    sw.Stop();
                    times.Add(sw.Elapsed.TotalMilliseconds);
                }
                times.Sort();
                double p50 = times[times.Count / 2], p95 = times[(int)(times.Count * 0.95)];
                check(rigs.Count == 120 && zero, $"120 台实战 IK 六足 60 帧（变速 + 转向）零 GC：登记 {rigs.Count}/120；{gc}");
                check(true, $"（信息）120 台 LeggedIkGaitSystem.StepAll CPU（Editor，含 3 次作业调度 + Complete）：p50 {p50:F3} ms、p95 {p95:F3} ms（目标 p50 ≤ 0.15 ms）");
                rep.scenarios.Add(new ScenarioStat { chain = "IK", name = "120 台 CPU p50/p95 ms", meanStepLength = (float)p50, meanLocalSweep = (float)p95, passed = zero });
            }
            finally
            {
                foreach (IkRig r in rigs)
                {
                    LeggedIkGaitSystem.Unregister(r.Key);
                    Object.DestroyImmediate(r.Root);
                }
                LeggedIkGaitSystem.ClearSurfaceSamplerOverride();
            }
        }

        /// <summary>IK 连拍：直行 2.2 m/s 8 相位（正侧 + 45°）与行进转向 2.2 m/s + 60°/s 8 相位（高俯 + 45°），标桩 = 每次落地的世界钉地点。</summary>
        public static void CaptureIkStrips(GaitReport rep, Action<bool, string> check)
        {
            GameObject prefab = AssetDatabase.LoadAssetAtPath<GameObject>(LeggedPrefabPath);
            if (prefab == null) return;
            for (int mode = 0; mode < 2; mode++)
            {
                bool turning = mode == 1;
                StudioScene s = BuildStudio(new Vector3(0.8f, 0f, 0f), 14f);
                IkRig rig = null;
                try
                {
                    LeggedIkGaitSystem.SetSurfaceSampler(MicroReliefSurfaceSampler.Flat);
                    rig = CreateIkRig(IkKeyBase + 5000 + mode, prefab, Vector3.zero, s);
                    if (rig == null) { check(false, "IK 连拍：登记失败"); continue; }
                    s.Owned.Add(rig.Root);
                    var soles = new float3[6];
                    var grounded = new byte[6];
                    var was = new bool[6];
                    Transform root = rig.Root.transform;
                    const float v = 2.2f;
                    float yaw = turning ? 60f : 0f;
                    void Step(bool mark)
                    {
                        root.rotation = Quaternion.Euler(0f, yaw * FixedDt, 0f) * root.rotation;
                        root.position += root.right * (v * FixedDt);
                        LeggedIkGaitSystem.SetBodySignals(rig.Key, v, yaw);
                        LeggedIkGaitSystem.StepAll(FixedDt);
                        LeggedIkGaitSystem.TryGetFootWorldPositions(rig.Key, soles, grounded);
                        for (int leg = 0; leg < 6; leg++)
                        {
                            bool g = grounded[leg] != 0;
                            if (mark && g && !was[leg]) AddMarker(s, new Vector3(soles[leg].x, soles[leg].y, soles[leg].z), leg);
                            was[leg] = g;
                        }
                    }
                    // 预热：原地 20 帧 + 前进 40 帧进入稳态步态
                    for (int f = 0; f < 20; f++) { LeggedIkGaitSystem.SetBodySignals(rig.Key, 0f, 0f); LeggedIkGaitSystem.StepAll(FixedDt); }
                    for (int f = 0; f < 40; f++) Step(false);
                    LeggedIkGaitSystem.TryGetFootWorldPositions(rig.Key, soles, grounded);
                    for (int leg = 0; leg < 6; leg++)
                    {
                        was[leg] = grounded[leg] != 0;
                        if (was[leg]) AddMarker(s, new Vector3(soles[leg].x, soles[leg].y, soles[leg].z), leg);
                    }
                    Vector3 c = root.position + root.right * 0.7f + new Vector3(0f, 0.35f, 0f);
                    var rowA = new List<Color32[]>(8);
                    var rowB = new List<Color32[]>(8);
                    float worstMag = 0f, worstBlack = 0f;
                    for (int k = 0; k < 8; k++)
                    {
                        for (int f = 0; f < 5; f++) Step(true);
                        Vector3 camA = turning ? c + new Vector3(0.01f, 6.5f, -1.2f) : c + new Vector3(0f, 0.25f, -5.6f);
                        Vector3 camB = c + new Vector3(3.4f, 3.6f, -3.4f);
                        rowA.Add(RenderTile(s, camA, c, out float m0, out float b0));
                        rowB.Add(RenderTile(s, camB, c, out float m1, out float b1));
                        worstMag = Mathf.Max(worstMag, Mathf.Max(m0, m1));
                        worstBlack = Mathf.Max(worstBlack, Mathf.Max(b0, b1));
                    }
                    var tiles = new List<Color32[]>(16);
                    tiles.AddRange(rowA);
                    tiles.AddRange(rowB);
                    string path = SaveGrid(tiles, 4, turning ? "ik_gait_strip_turn60_top_45.png" : "ik_gait_strip_straight_side_45.png");
                    rep.shots.Add(path);
                    check(worstMag < 0.005f && worstBlack < 0.5f, $"IK 连拍（{(turning ? "行进转向 60°/s" : "直行")}）16 张：最差品红 {worstMag:P3}、黑像素 {worstBlack:P2}；{path}");
                }
                finally
                {
                    if (rig != null) LeggedIkGaitSystem.Unregister(rig.Key);
                    LeggedIkGaitSystem.ClearSurfaceSamplerOverride();
                    s.Dispose();
                }
            }
        }

        // ───────────────────────── 命令行入口（含离屏连拍） ─────────────────────────

        public static void VerifyLeggedGaitFromCommandLine()
        {
            Directory.CreateDirectory(EvidenceDir);
            var log = new StringBuilder();
            GaitReport rep = null;
            int pass = 0, fail = 0;
            void Check(bool ok, string what)
            {
                if (ok) pass++; else fail++;
                log.AppendLine((ok ? "  ✓ " : "  ✗ ") + what);
            }
            void Line(string s) => log.AppendLine(s);
            try
            {
                EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                rep = RunNumericProbes(Check, Line);
                if (SystemInfo.graphicsDeviceType != GraphicsDeviceType.Null)
                {
                    VatModel m = LoadVatModel(out _);
                    if (m != null) CaptureVatStrip(m, rep, Check);
                    CaptureIkStrips(rep, Check);
                }
                else
                {
                    Line("  - 无显卡（-nographics）：跳过离屏连拍");
                }
            }
            catch (Exception e)
            {
                Check(false, "抛异常：" + e);
            }
            if (rep != null)
            {
                rep.passed = pass;
                rep.failed = fail;
                File.WriteAllText(Path.Combine(EvidenceDir, "gait_report.json"), JsonUtility.ToJson(rep, true));
            }
            log.AppendLine($"[LeggedGait] 断言通过 {pass}，失败 {fail}；结论：{(fail == 0 ? "通过" : "失败")}");
            File.WriteAllText(Path.Combine(EvidenceDir, "gait_report.txt"), log.ToString());
            Debug.Log(log.ToString());
            if (Application.isBatchMode) EditorApplication.Exit(fail == 0 ? 0 : 1);
        }

        // ───────────────────────── 离屏标尺连拍（棋盘格 0.1 m + 世界落脚标桩） ─────────────────────────

        private const int TileW = 640;
        private const int TileH = 360;
        private static readonly Color[] LegColors =
        {
            new Color(0.95f, 0.25f, 0.20f), new Color(0.98f, 0.70f, 0.10f), new Color(0.30f, 0.85f, 0.25f),
            new Color(0.15f, 0.75f, 0.95f), new Color(0.35f, 0.35f, 0.98f), new Color(0.90f, 0.30f, 0.90f),
        };

        public sealed class StudioScene
        {
            public readonly List<Object> Owned = new List<Object>();
            public Camera Cam;
            public RenderTexture Rt;
            public Texture2D Tile;

            public void Dispose()
            {
                if (Cam != null) Cam.targetTexture = null;
                if (Rt != null) Rt.Release();
                foreach (Object o in Owned) if (o != null) Object.DestroyImmediate(o);
                Owned.Clear();
            }
        }

        public static StudioScene BuildStudio(Vector3 center, float groundSize)
        {
            var s = new StudioScene();
            var key = new GameObject("Gait_Key") { hideFlags = HideFlags.DontSave };
            var kl = key.AddComponent<Light>();
            kl.type = LightType.Directional; kl.intensity = 1.5f; kl.shadows = LightShadows.Soft;
            key.transform.rotation = Quaternion.Euler(52f, -30f, 0f);
            s.Owned.Add(key);
            var fill = new GameObject("Gait_Fill") { hideFlags = HideFlags.DontSave };
            var fl = fill.AddComponent<Light>();
            fl.type = LightType.Directional; fl.intensity = 0.5f; fl.shadows = LightShadows.None;
            fill.transform.rotation = Quaternion.Euler(28f, 150f, 0f);
            s.Owned.Add(fill);
            RenderSettings.ambientMode = AmbientMode.Flat;
            RenderSettings.ambientLight = new Color(0.36f, 0.38f, 0.42f);

            var checker = new Texture2D(2, 2, TextureFormat.RGBA32, false, true)
            {
                filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Repeat, hideFlags = HideFlags.DontSave,
            };
            var a = new Color(0.78f, 0.78f, 0.76f); var b = new Color(0.42f, 0.43f, 0.45f);
            checker.SetPixels(new[] { a, b, b, a });
            checker.Apply();
            s.Owned.Add(checker);
            var groundMat = new Material(PresentationMaterials.FindShader(PresentationMaterialUse.Lit)) { hideFlags = HideFlags.DontSave };
            groundMat.SetTexture("_BaseMap", checker);
            groundMat.SetTextureScale("_BaseMap", new Vector2(groundSize / 0.2f, groundSize / 0.2f)); // 每格 0.1 m
            if (groundMat.HasProperty("_Smoothness")) groundMat.SetFloat("_Smoothness", 0.1f);
            s.Owned.Add(groundMat);
            GameObject ground = GameObject.CreatePrimitive(PrimitiveType.Plane);
            ground.hideFlags = HideFlags.DontSave;
            Object.DestroyImmediate(ground.GetComponent<Collider>());
            ground.transform.position = new Vector3(center.x, 0f, center.z);
            ground.transform.localScale = new Vector3(groundSize / 10f, 1f, groundSize / 10f);
            ground.GetComponent<MeshRenderer>().sharedMaterial = groundMat;
            s.Owned.Add(ground);

            var camGo = new GameObject("Gait_Cam") { hideFlags = HideFlags.DontSave };
            s.Cam = camGo.AddComponent<Camera>();
            s.Cam.clearFlags = CameraClearFlags.SolidColor;
            s.Cam.backgroundColor = new Color(0.20f, 0.22f, 0.25f);
            s.Cam.fieldOfView = 30f;
            s.Cam.nearClipPlane = 0.05f;
            s.Cam.farClipPlane = 100f;
            s.Owned.Add(camGo);
            s.Rt = new RenderTexture(TileW, TileH, 24, RenderTextureFormat.ARGB32) { antiAliasing = 4, hideFlags = HideFlags.DontSave };
            s.Rt.Create();
            s.Owned.Add(s.Rt);
            s.Cam.targetTexture = s.Rt;
            s.Cam.aspect = (float)TileW / TileH;
            s.Tile = new Texture2D(TileW, TileH, TextureFormat.RGBA32, false) { hideFlags = HideFlags.DontSave };
            s.Owned.Add(s.Tile);
            return s;
        }

        public static void AddMarker(StudioScene s, Vector3 worldPos, int leg)
        {
            Material mat = PresentationMaterials.Get(PresentationMaterialUse.Lit, LegColors[leg % LegColors.Length]);
            GameObject disc = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
            disc.hideFlags = HideFlags.DontSave;
            Object.DestroyImmediate(disc.GetComponent<Collider>());
            disc.transform.position = new Vector3(worldPos.x, 0.003f, worldPos.z);
            disc.transform.localScale = new Vector3(0.09f, 0.003f, 0.09f);
            disc.GetComponent<MeshRenderer>().sharedMaterial = mat;
            s.Owned.Add(disc);
            GameObject post = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
            post.hideFlags = HideFlags.DontSave;
            Object.DestroyImmediate(post.GetComponent<Collider>());
            post.transform.position = new Vector3(worldPos.x, 0.16f, worldPos.z);
            post.transform.localScale = new Vector3(0.018f, 0.16f, 0.018f);
            post.GetComponent<MeshRenderer>().sharedMaterial = mat;
            s.Owned.Add(post);
        }

        public static Color32[] RenderTile(StudioScene s, Vector3 camPos, Vector3 lookAt, out float magenta, out float black)
        {
            s.Cam.transform.position = camPos;
            s.Cam.transform.LookAt(lookAt, Vector3.up);
            s.Cam.Render();
            s.Cam.Render();
            RenderTexture prev = RenderTexture.active;
            RenderTexture.active = s.Rt;
            s.Tile.ReadPixels(new Rect(0, 0, TileW, TileH), 0, 0);
            s.Tile.Apply();
            RenderTexture.active = prev;
            Color32[] px = s.Tile.GetPixels32();
            int mg = 0, bk = 0;
            for (int i = 0; i < px.Length; i++)
            {
                Color32 c = px[i];
                if (c.r > 200 && c.b > 200 && c.g < 60) mg++;
                if (c.r < 6 && c.g < 6 && c.b < 6) bk++;
            }
            magenta = (float)mg / px.Length;
            black = (float)bk / px.Length;
            return px;
        }

        public static string SaveGrid(List<Color32[]> tiles, int cols, string fileName)
        {
            int rows = (tiles.Count + cols - 1) / cols;
            var grid = new Texture2D(TileW * cols, TileH * rows, TextureFormat.RGBA32, false) { hideFlags = HideFlags.HideAndDontSave };
            try
            {
                var fillPx = new Color32[grid.width * grid.height];
                for (int i = 0; i < fillPx.Length; i++) fillPx[i] = new Color32(16, 16, 16, 255);
                grid.SetPixels32(fillPx);
                for (int t = 0; t < tiles.Count; t++)
                {
                    int c = t % cols;
                    int r = rows - 1 - t / cols; // 第一张放左上
                    grid.SetPixels32(c * TileW, r * TileH, TileW, TileH, tiles[t]);
                }
                grid.Apply();
                string path = Path.Combine(EvidenceDir, fileName).Replace('\\', '/');
                File.WriteAllBytes(path, grid.EncodeToPNG());
                return path;
            }
            finally
            {
                Object.DestroyImmediate(grid);
            }
        }

        /// <summary>VAT 连拍：2.2 m/s 匀速前进一个完整步态周期，8 个等距相位 × 正侧低机位 / 45° 斜俯视，标桩 = 世界坐标的每次落脚点。</summary>
        public static void CaptureVatStrip(VatModel m, GaitReport rep, Action<bool, string> check)
        {
            Mesh merged = AssetDatabase.LoadAssetAtPath<Mesh>(LeggedVatDriver.MergedMeshAssetPath);
            var mats = new Material[LeggedVatDriver.VatMaterialAssetPaths.Length];
            for (int i = 0; i < mats.Length; i++) mats[i] = AssetDatabase.LoadAssetAtPath<Material>(LeggedVatDriver.VatMaterialAssetPaths[i]);
            float stride = m.MetaStride > 0f ? m.MetaStride : 1.38f;
            StudioScene s = BuildStudio(new Vector3(stride * 0.5f, 0f, 0f), 12f);
            var go = new GameObject("gait_vat_shot") { hideFlags = HideFlags.DontSave };
            s.Owned.Add(go);
            var mpb = new MaterialPropertyBlock();
            try
            {
                var mr = go.AddComponent<MeshRenderer>();
                var driver = new LeggedVatDriver();
                driver.BindWithAssets(go.AddComponent<MeshFilter>(), mr, merged, mats, 0f);
                const float v = 2.2f;
                int framesPerCycle = Mathf.CeilToInt(stride / v / FixedDt);
                // 预热 1 个周期
                for (int f = 0; f < framesPerCycle; f++)
                {
                    go.transform.position += go.transform.right * (v * FixedDt);
                    driver.Update(FixedDt, new VehicleRigSignals { MoveSpeed = v });
                }
                var wasStance = new bool[LegIds.Length];
                float ph0 = ReadPhase(mr, mpb, out _);
                for (int leg = 0; leg < LegIds.Length; leg++)
                {
                    // 拍摄起点已着地的脚立刻插标桩；之后每次落地再插（标桩 = 落地瞬间的世界坐标）
                    Vector3 w = go.transform.TransformPoint(m.SoleAt(leg, ph0, out bool st));
                    if (st) AddMarker(s, w, leg);
                    wasStance[leg] = st;
                }
                var side = new List<Color32[]>(8);
                var oblique = new List<Color32[]>(8);
                float worstMag = 0f, worstBlack = 0f;
                Vector3 c = go.transform.position + new Vector3(stride * 0.5f, 0.35f, 0f);
                int steps = Mathf.Max(1, Mathf.RoundToInt(framesPerCycle / 8f));
                for (int k = 0; k < 8; k++)
                {
                    for (int f = 0; f < steps; f++)
                    {
                        go.transform.position += go.transform.right * (v * FixedDt);
                        driver.Update(FixedDt, new VehicleRigSignals { MoveSpeed = v });
                        float ph = ReadPhase(mr, mpb, out _);
                        for (int leg = 0; leg < LegIds.Length; leg++)
                        {
                            Vector3 w = go.transform.TransformPoint(m.SoleAt(leg, ph, out bool st));
                            if (st && !wasStance[leg]) AddMarker(s, w, leg);
                            wasStance[leg] = st;
                        }
                    }
                    side.Add(RenderTile(s, c + new Vector3(0f, 0.25f, -5.2f), c, out float mg0, out float bk0));
                    oblique.Add(RenderTile(s, c + new Vector3(3.2f, 3.4f, -3.2f), c, out float mg1, out float bk1));
                    worstMag = Mathf.Max(worstMag, Mathf.Max(mg0, mg1));
                    worstBlack = Mathf.Max(worstBlack, Mathf.Max(bk0, bk1));
                }
                var tiles = new List<Color32[]>(16);
                tiles.AddRange(side);
                tiles.AddRange(oblique);
                string path = SaveGrid(tiles, 4, "vat_gait_strip_8phase_side_45.png");
                rep.shots.Add(path);
                check(worstMag < 0.005f && worstBlack < 0.5f, $"VAT 连拍 16 张：最差品红 {worstMag:P3}（< 0.5%）、黑像素 {worstBlack:P2}；{path}");
            }
            finally
            {
                s.Dispose();
            }
        }
    }
}
