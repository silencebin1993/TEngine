// 六足步态定量验收（滑步 mm / 跨距 / 抬脚 / 邻脚间隙 / 帧跳变 / 零 GC / 离屏标尺连拍）。纯命令行入口，无 [MenuItem]。
// 数值探针同时挂进 VehicleDynamicsValidate.Run（PresentationValidate 的 VehDynamics 段，-nographics 可跑）；
// 连拍图只在 VerifyLeggedGaitFromCommandLine（需显卡）里出，输出 production/qa/evidence/legged_gait_qa/。
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using BinGames.Presentation;
using BinGames.PresentationLab;
using GameLogic.View.Presentation;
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

        // 验收红线（coordinator #11 & #38 抖动/大步幅/降频升级；S76 前后四肢外展舒展防内蜷升级）
        public const float VatMaxDriftMm = 12f;
        public const float VatMaxSlipRatio = 0.03f;
        public const float VatSweepMin = 0.72f;
        public const float VatSweepMax = 0.82f;
        public const float VatSweepConsistency = 1.05f;
        public const float MinNeighborGapM = 0.06f;
        public const float MinRodDistM = 0.18f;
        public const float MaxFlatJointDeltaDeg = 30f;
        public const float MaxFlatJointJerkDeg = 45f;
        public const float MinCornerHorizOutreachM = 0.34f;
        public const float MinCornerStanceKneeDeg = 57f;
        public const float MaxCornerStanceShinInwardDeg = 22f;
        public const float MinCornerSwingCoreKneeDeg = 55f;
        public const float MaxCornerSwingCoreShinInwardDeg = 5f;
        public const float MinMidHorizOutreachM = 0.68f;
        public const float MinMidKneeDeg = 90f;
        public const float MaxMidShinInwardDeg = 0f;
        public const float MinVatHullFootGapM = 0.14f;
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
            public float minRodDist;
            public float stepHz;
            public int rapidReTriggers;
            public int phantomBounces;
            public float maxJointDeltaDeg;
            public float maxJointJerkDeg;
            public int stanceReversals;
            public int swingReversals;
            public float minCornerHorizM;
            public float minCornerStanceKneeDeg;
            public float maxCornerStanceShinInwardDeg;
            public float minCornerSwingCoreKneeDeg;
            public float maxCornerSwingCoreShinInwardDeg;
            public float minMidHorizM;
            public float minMidKneeDeg;
            public float maxMidShinInwardDeg;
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
            public float vatMinCornerHorizM;
            public float vatMinCornerStanceKneeDeg;
            public float vatMaxCornerStanceShinInwardDeg;
            public float vatMinCornerSwingCoreKneeDeg;
            public float vatMaxCornerSwingCoreShinInwardDeg;
            public float vatMinMidHorizM;
            public float vatMinMidKneeDeg;
            public float vatMaxMidShinInwardDeg;
            public float vatMinHullFootGapM;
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
            public Vector3[,] HipKey;         // [leg, frame] 从 VAT PNG 刚体复原的髋关节坐标
            public Vector3[,] KneeKey;        // [leg, frame] 从 VAT PNG 刚体复原的膝关节坐标
            public Vector3[,] AnkleKey;       // [leg, frame] 从 VAT PNG 复原的脚踝坐标
            public float MinHullFootGapM;     // 全 32 帧 p_hull 与 6 只脚掌 3D AABB 最小净空
            public bool HasJointRig;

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
                HipKey = new Vector3[LegIds.Length, n],
                KneeKey = new Vector3[LegIds.Length, n],
                AnkleKey = new Vector3[LegIds.Length, n],
                MinHullFootGapM = float.MaxValue,
            };

            var footMin3D = new Vector3[LegIds.Length, n];
            var footMax3D = new Vector3[LegIds.Length, n];

            // 从正式六足 Prefab 读取静止关节（模型根空间，与 merged.vertices 坐标系 1:1 一致）
            var restHips = new Vector3[LegIds.Length];
            var restKnees = new Vector3[LegIds.Length];
            var restAnkles = new Vector3[LegIds.Length];
            bool hasPrefabJoints = TryReadPrefabRestJoints(restHips, restKnees, restAnkles);

            VatMetaPart hullPart = Array.Find(meta.partOrder, p => p != null && p.name == "p_hull");
            var hullMin3D = new Vector3[n];
            var hullMax3D = new Vector3[n];
            int[][] hullClusters = null;
            Vector3 hullO0 = Vector3.zero, hullE10 = Vector3.right, hullE20 = Vector3.up, hullE30 = Vector3.forward;
            if (hullPart != null)
            {
                hullClusters = BuildThreeClusters(rest, seen, hullPart.vertexOffset, hullPart.vertexCount);
                if (hullClusters != null)
                {
                    ClusterFrame(rest, null, 0, 0, 0, Vector3.zero, Vector3.zero, 0, hullClusters, out hullO0, out hullE10, out hullE20, out hullE30);
                }
                for (int f = 0; f < n; f++)
                {
                    var hmn = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue);
                    var hmx = new Vector3(float.MinValue, float.MinValue, float.MinValue);
                    for (int v = hullPart.vertexOffset; v < hullPart.vertexOffset + hullPart.vertexCount; v += 2)
                    {
                        if (!seen[v]) continue;
                        Vector3 hp = rest[v] + Decode(px, texW, vpr, rpf, pMin, pMax, v, f);
                        hmn = Vector3.Min(hmn, hp);
                        hmx = Vector3.Max(hmx, hp);
                    }
                    hullMin3D[f] = hmn;
                    hullMax3D[f] = hmx;
                }
            }

            bool allJointsOk = hasPrefabJoints && hullClusters != null;

            for (int leg = 0; leg < LegIds.Length; leg++)
            {
                VatMetaPart part = Array.Find(meta.partOrder, p => p != null && p.name == "p_leg_foot_" + LegIds[leg]);
                if (part == null)
                {
                    error = "meta.partOrder 缺 p_leg_foot_" + LegIds[leg];
                    return null;
                }
                VatMetaPart upperPart = Array.Find(meta.partOrder, p => p != null && p.name == "p_leg_upper_" + LegIds[leg]);
                int[][] upperClusters = upperPart != null ? BuildThreeClusters(rest, seen, upperPart.vertexOffset, upperPart.vertexCount) : null;
                Vector3 hipLocalInHull = Vector3.zero;
                Vector3 upO0 = Vector3.zero, upE10 = Vector3.right, upE20 = Vector3.up, upE30 = Vector3.forward;
                Vector3 kneeLocalInUp = Vector3.zero;
                if (allJointsOk && upperClusters != null)
                {
                    Vector3 dh = restHips[leg] - hullO0;
                    hipLocalInHull = new Vector3(Vector3.Dot(dh, hullE10), Vector3.Dot(dh, hullE20), Vector3.Dot(dh, hullE30));
                    ClusterFrame(rest, null, 0, 0, 0, Vector3.zero, Vector3.zero, 0, upperClusters, out upO0, out upE10, out upE20, out upE30);
                    Vector3 dk = restKnees[leg] - upO0;
                    kneeLocalInUp = new Vector3(Vector3.Dot(dk, upE10), Vector3.Dot(dk, upE20), Vector3.Dot(dk, upE30));
                }
                else
                {
                    allJointsOk = false;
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
                    var mn3 = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue);
                    var mx3 = new Vector3(float.MinValue, float.MinValue, float.MinValue);
                    Vector3 offAcc = Vector3.zero;
                    int offCount = 0;
                    for (int a = 0; a < all.Count; a += 3)
                    {
                        Vector3 off = Decode(px, texW, vpr, rpf, pMin, pMax, all[a], f);
                        Vector3 p = rest[all[a]] + off;
                        mn = Vector2.Min(mn, new Vector2(p.x, p.z));
                        mx = Vector2.Max(mx, new Vector2(p.x, p.z));
                        mn3 = Vector3.Min(mn3, p);
                        mx3 = Vector3.Max(mx3, p);
                        offAcc += off;
                        offCount++;
                    }
                    model.FootMinXZ[leg, f] = mn;
                    model.FootMaxXZ[leg, f] = mx;
                    footMin3D[leg, f] = mn3;
                    footMax3D[leg, f] = mx3;

                    if (hullPart != null)
                    {
                        model.MinHullFootGapM = Mathf.Min(model.MinHullFootGapM, AabbGap3D(hullMin3D[f], hullMax3D[f], mn3, mx3));
                    }
                    if (allJointsOk)
                    {
                        ClusterFrame(rest, px, texW, vpr, rpf, pMin, pMax, f, hullClusters, out Vector3 ho, out Vector3 he1, out Vector3 he2, out Vector3 he3);
                        model.HipKey[leg, f] = ho + he1 * hipLocalInHull.x + he2 * hipLocalInHull.y + he3 * hipLocalInHull.z;
                        ClusterFrame(rest, px, texW, vpr, rpf, pMin, pMax, f, upperClusters, out Vector3 uo, out Vector3 ue1, out Vector3 ue2, out Vector3 ue3);
                        model.KneeKey[leg, f] = uo + ue1 * kneeLocalInUp.x + ue2 * kneeLocalInUp.y + ue3 * kneeLocalInUp.z;
                        model.AnkleKey[leg, f] = restAnkles[leg] + (offCount > 0 ? offAcc / offCount : Vector3.zero);
                    }
                }
                for (int f = 0; f < n; f++)
                {
                    model.Grounded[leg, f] = model.SoleKey[leg, f].y <= minSoleY + GroundedEpsM;
                }
            }
            model.HasJointRig = allJointsOk;
            return model;
        }

        private static bool TryReadPrefabRestJoints(Vector3[] hips, Vector3[] knees, Vector3[] ankles)
        {
            GameObject prefab = AssetDatabase.LoadAssetAtPath<GameObject>(LeggedPrefabPath);
            if (prefab == null) return false;
            Transform root = prefab.transform;
            Transform[] all = root.GetComponentsInChildren<Transform>(true);
            for (int leg = 0; leg < LegIds.Length; leg++)
            {
                string n = LegIds[leg];
                Transform h = null, k = null, a = null;
                for (int i = 0; i < all.Length; i++)
                {
                    string tn = all[i].name;
                    if (tn == "j_leg_" + n + "_hip") h = all[i];
                    else if (tn == "j_leg_" + n + "_knee") k = all[i];
                    else if (tn == "j_leg_" + n + "_ankle") a = all[i];
                }
                if (h == null || k == null || a == null) return false;
                hips[leg] = LocalMatrixToRoot(h, root).MultiplyPoint3x4(Vector3.zero);
                knees[leg] = LocalMatrixToRoot(k, root).MultiplyPoint3x4(Vector3.zero);
                ankles[leg] = LocalMatrixToRoot(a, root).MultiplyPoint3x4(Vector3.zero);
            }
            return true;
        }

        private static Matrix4x4 LocalMatrixToRoot(Transform t, Transform root)
        {
            Matrix4x4 m = Matrix4x4.identity;
            Transform cur = t;
            while (cur != null && cur != root)
            {
                m = Matrix4x4.TRS(cur.localPosition, cur.localRotation, cur.localScale) * m;
                cur = cur.parent;
            }
            return m;
        }

        private static int[][] BuildThreeClusters(Vector3[] rest, bool[] seen, int offset, int count)
        {
            var valid = new List<int>(count);
            Vector3 centroid = Vector3.zero;
            for (int v = offset; v < offset + count && v < rest.Length; v++)
            {
                if (!seen[v]) continue;
                valid.Add(v);
                centroid += rest[v];
            }
            if (valid.Count < 12) return null;
            centroid /= valid.Count;

            Vector3 s0 = rest[valid[0]];
            float bestD0 = -1f;
            for (int i = 0; i < valid.Count; i++)
            {
                float d = (rest[valid[i]] - centroid).sqrMagnitude;
                if (d > bestD0) { bestD0 = d; s0 = rest[valid[i]]; }
            }
            Vector3 s1 = s0;
            float bestD1 = -1f;
            for (int i = 0; i < valid.Count; i++)
            {
                float d = (rest[valid[i]] - s0).sqrMagnitude;
                if (d > bestD1) { bestD1 = d; s1 = rest[valid[i]]; }
            }
            Vector3 v01 = s1 - s0;
            Vector3 s2 = s0;
            float bestArea = -1f;
            for (int i = 0; i < valid.Count; i++)
            {
                float a = Vector3.Cross(rest[valid[i]] - s0, v01).sqrMagnitude;
                if (a > bestArea) { bestArea = a; s2 = rest[valid[i]]; }
            }
            if (bestArea < 1e-8f) return null;

            int kCount = Mathf.Min(32, valid.Count);
            Vector3[] seeds = { s0, s1, s2 };
            var clusters = new int[3][];
            for (int c = 0; c < 3; c++)
            {
                Vector3 seed = seeds[c];
                valid.Sort((a, b) => (rest[a] - seed).sqrMagnitude.CompareTo((rest[b] - seed).sqrMagnitude));
                clusters[c] = new int[kCount];
                for (int i = 0; i < kCount; i++) clusters[c][i] = valid[i];
            }
            return clusters;
        }

        private static void ClusterFrame(
            Vector3[] rest, Color32[] px, int texW, int vpr, int rpf, Vector3 pMin, Vector3 pMax, int frame,
            int[][] clusters, out Vector3 origin, out Vector3 e1, out Vector3 e2, out Vector3 e3)
        {
            Vector3 p0 = ClusterMean(rest, px, texW, vpr, rpf, pMin, pMax, frame, clusters[0]);
            Vector3 p1 = ClusterMean(rest, px, texW, vpr, rpf, pMin, pMax, frame, clusters[1]);
            Vector3 p2 = ClusterMean(rest, px, texW, vpr, rpf, pMin, pMax, frame, clusters[2]);
            origin = p0;
            e1 = (p1 - p0).normalized;
            e3 = Vector3.Cross(e1, p2 - p0).normalized;
            e2 = Vector3.Cross(e3, e1);
        }

        private static Vector3 ClusterMean(
            Vector3[] rest, Color32[] px, int texW, int vpr, int rpf, Vector3 pMin, Vector3 pMax, int frame, int[] vids)
        {
            Vector3 acc = Vector3.zero;
            for (int i = 0; i < vids.Length; i++)
            {
                int v = vids[i];
                acc += px != null ? (rest[v] + Decode(px, texW, vpr, rpf, pMin, pMax, v, frame)) : rest[v];
            }
            return acc / Mathf.Max(1, vids.Length);
        }

        private static float AabbGap3D(Vector3 aMin, Vector3 aMax, Vector3 bMin, Vector3 bMax)
        {
            float dx = Mathf.Max(0f, Mathf.Max(aMin.x - bMax.x, bMin.x - aMax.x));
            float dy = Mathf.Max(0f, Mathf.Max(aMin.y - bMax.y, bMin.y - aMax.y));
            float dz = Mathf.Max(0f, Mathf.Max(aMin.z - bMax.z, bMin.z - aMax.z));
            float d = Mathf.Sqrt(dx * dx + dy * dy + dz * dz);
            if (d > 0f) return d;
            float ox = Mathf.Min(aMax.x - bMin.x, bMax.x - aMin.x);
            float oy = Mathf.Min(aMax.y - bMin.y, bMax.y - aMin.y);
            float oz = Mathf.Min(aMax.z - bMin.z, bMax.z - aMin.z);
            return -Mathf.Min(ox, Mathf.Min(oy, oz));
        }

        /// <summary>计算单腿外展舒展指标：水平髋-踝距、上-下腿内夹角、小腿相对竖直 -Y 向内反折角（正=内蜷，负=外展）。</summary>
        private static void EvaluateLegOutreach(Vector3 hip, Vector3 knee, Vector3 ankle, out float horizR, out float kneeDeg, out float shinInwardDeg)
        {
            Vector3 d = ankle - hip;
            horizR = Mathf.Sqrt(d.x * d.x + d.z * d.z);
            Vector3 u = hip - knee;
            Vector3 v = ankle - knee;
            float denom = Mathf.Max(u.magnitude * v.magnitude, 1e-6f);
            kneeDeg = Mathf.Acos(Mathf.Clamp(Vector3.Dot(u, v) / denom, -1f, 1f)) * Mathf.Rad2Deg;
            Vector3 rad = horizR > 1e-5f ? new Vector3(d.x / horizR, 0f, d.z / horizR) : Vector3.zero;
            Vector3 shin = ankle - knee;
            shinInwardDeg = Mathf.Atan2(-Vector3.Dot(shin, rad), -shin.y) * Mathf.Rad2Deg;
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

            // VAT 前后四肢外展舒展防内蜷 & 中腿防退化硬断言（从实测 PNG 32 帧复原关节）
            float cMinH = float.MaxValue, cStMinK = float.MaxValue, cStMaxIn = float.MinValue;
            float cSwMinK = float.MaxValue, cSwMaxIn = float.MinValue;
            float mMinH = float.MaxValue, mMinK = float.MaxValue, mMaxIn = float.MinValue;
            int swCoreSamples = 0;
            if (m.HasJointRig)
            {
                for (int leg = 0; leg < LegIds.Length; leg++)
                {
                    bool isMid = LegIds[leg] == "ml" || LegIds[leg] == "mr";
                    int start = -1;
                    for (int f = 0; f < n; f++)
                    {
                        if (m.Grounded[leg, f] && !m.Grounded[leg, (f - 1 + n) % n]) { start = f; break; }
                    }
                    if (start < 0) continue;
                    int stLen = 0;
                    while (stLen < n && m.Grounded[leg, (start + stLen) % n]) stLen++;
                    int swLen = n - stLen;

                    for (int k = 0; k < stLen; k++)
                    {
                        int f = (start + k) % n;
                        EvaluateLegOutreach(m.HipKey[leg, f], m.KneeKey[leg, f], m.AnkleKey[leg, f], out float hr, out float kDeg, out float sIn);
                        if (isMid)
                        {
                            mMinH = Mathf.Min(mMinH, hr);
                            mMinK = Mathf.Min(mMinK, kDeg);
                            mMaxIn = Mathf.Max(mMaxIn, sIn);
                        }
                        else
                        {
                            cMinH = Mathf.Min(cMinH, hr);
                            cStMinK = Mathf.Min(cStMinK, kDeg);
                            cStMaxIn = Mathf.Max(cStMaxIn, sIn);
                        }
                    }
                    for (int k = 0; k < swLen; k++)
                    {
                        int f = (start + stLen + k) % n;
                        float s = (float)(k + 1) / (swLen + 1);
                        EvaluateLegOutreach(m.HipKey[leg, f], m.KneeKey[leg, f], m.AnkleKey[leg, f], out float hr, out float kDeg, out float sIn);
                        if (isMid)
                        {
                            mMinH = Mathf.Min(mMinH, hr);
                            mMinK = Mathf.Min(mMinK, kDeg);
                            mMaxIn = Mathf.Max(mMaxIn, sIn);
                        }
                        else if (s >= 0.25f && s <= 0.75f)
                        {
                            cSwMinK = Mathf.Min(cSwMinK, kDeg);
                            cSwMaxIn = Mathf.Max(cSwMaxIn, sIn);
                            swCoreSamples++;
                        }
                    }
                }
            }
            rep.vatMinCornerHorizM = m.HasJointRig ? cMinH : 0f;
            rep.vatMinCornerStanceKneeDeg = m.HasJointRig ? cStMinK : 0f;
            rep.vatMaxCornerStanceShinInwardDeg = m.HasJointRig ? cStMaxIn : 999f;
            rep.vatMinCornerSwingCoreKneeDeg = swCoreSamples > 0 ? cSwMinK : 0f;
            rep.vatMaxCornerSwingCoreShinInwardDeg = swCoreSamples > 0 ? cSwMaxIn : 999f;
            rep.vatMinMidHorizM = m.HasJointRig ? mMinH : 0f;
            rep.vatMinMidKneeDeg = m.HasJointRig ? mMinK : 0f;
            rep.vatMaxMidShinInwardDeg = m.HasJointRig ? mMaxIn : 999f;
            rep.vatMinHullFootGapM = m.MinHullFootGapM < float.MaxValue * 0.5f ? m.MinHullFootGapM : 0f;

            bool vatCornerStanceOk = m.HasJointRig
                && rep.vatMinCornerHorizM >= MinCornerHorizOutreachM
                && rep.vatMinCornerStanceKneeDeg >= MinCornerStanceKneeDeg
                && rep.vatMaxCornerStanceShinInwardDeg <= MaxCornerStanceShinInwardDeg;
            bool vatCornerSwingOk = swCoreSamples > 0
                && rep.vatMinCornerSwingCoreKneeDeg >= MinCornerSwingCoreKneeDeg
                && rep.vatMaxCornerSwingCoreShinInwardDeg <= MaxCornerSwingCoreShinInwardDeg;
            bool vatMidOk = m.HasJointRig
                && rep.vatMinMidHorizM >= MinMidHorizOutreachM
                && rep.vatMinMidKneeDeg >= MinMidKneeDeg
                && rep.vatMaxMidShinInwardDeg <= MaxMidShinInwardDeg;
            check(vatCornerStanceOk,
                $"VAT 角腿支撑外展防内蜷：minHoriz {rep.vatMinCornerHorizM:F3} m（≥{MinCornerHorizOutreachM:F2}）、minKnee {rep.vatMinCornerStanceKneeDeg:F1}°（≥{MinCornerStanceKneeDeg:F0}°）、maxShinIn {rep.vatMaxCornerStanceShinInwardDeg:+0.0;-0.0;0.0}°（≤{MaxCornerStanceShinInwardDeg:F0}°）");
            check(vatCornerSwingOk,
                $"VAT 角腿摆动核心[0.25,0.75]外展防内蜷：minKnee {rep.vatMinCornerSwingCoreKneeDeg:F1}°（≥{MinCornerSwingCoreKneeDeg:F0}°）、maxShinIn {rep.vatMaxCornerSwingCoreShinInwardDeg:+0.0;-0.0;0.0}°（≤{MaxCornerSwingCoreShinInwardDeg:F0}°）");
            check(vatMidOk,
                $"VAT 中腿舒展防退化：minHoriz {rep.vatMinMidHorizM:F3} m（≥{MinMidHorizOutreachM:F2}）、minKnee {rep.vatMinMidKneeDeg:F1}°（≥{MinMidKneeDeg:F0}°）、maxShinIn {rep.vatMaxMidShinInwardDeg:+0.0;-0.0;0.0}°（≤{MaxMidShinInwardDeg:F0}°）");
            check(rep.vatMinHullFootGapM >= MinVatHullFootGapM,
                $"VAT 脚掌与机身 3D AABB 最小净空 {rep.vatMinHullFootGapM:F3} m（≥{MinVatHullFootGapM:F2}）");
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
        public const float IkSweepMin = 0.70f;
        public const float IkSweepMax = 0.82f;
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
            public bool SwingDescending;
            public float SwingMinAfterDesc;
            public int FramesSincePlant = 99;
            public float SegDrift;
            public bool HasPlantTime;
            public float LastPlantTime;
        }

        private static float SegmentDistance3D(Vector3 p1, Vector3 q1, Vector3 p2, Vector3 q2)
        {
            Vector3 d1 = q1 - p1, d2 = q2 - p2, r = p1 - p2;
            float a = Vector3.Dot(d1, d1), e = Vector3.Dot(d2, d2), f = Vector3.Dot(d2, r);
            float s, t;
            if (a <= 1e-8f && e <= 1e-8f) return r.magnitude;
            if (a <= 1e-8f) { s = 0f; t = Mathf.Clamp01(f / e); }
            else
            {
                float c = Vector3.Dot(d1, r);
                if (e <= 1e-8f) { t = 0f; s = Mathf.Clamp01(-c / a); }
                else
                {
                    float b = Vector3.Dot(d1, d2);
                    float denom = a * e - b * b;
                    s = denom > 1e-8f ? Mathf.Clamp01((b * f - c * e) / denom) : 0f;
                    t = (b * s + f) / e;
                    if (t < 0f) { t = 0f; s = Mathf.Clamp01(-c / a); }
                    else if (t > 1f) { t = 1f; s = Mathf.Clamp01((b - c) / a); }
                }
            }
            return ((p1 + d1 * s) - (p2 + d2 * t)).magnitude;
        }

        private static float PairRodDistance(IkRig rig, int legA, int legB)
        {
            if (rig.Hips[legA] == null || rig.Knees[legA] == null || rig.Ankles[legA] == null
                || rig.Hips[legB] == null || rig.Knees[legB] == null || rig.Ankles[legB] == null)
                return float.MaxValue;
            Vector3 hA = rig.Hips[legA].position, kA = rig.Knees[legA].position, aA = rig.Ankles[legA].position;
            Vector3 hB = rig.Hips[legB].position, kB = rig.Knees[legB].position, aB = rig.Ankles[legB].position;
            float d0 = SegmentDistance3D(hA, kA, hB, kB);
            float d1 = SegmentDistance3D(hA, kA, kB, aB);
            float d2 = SegmentDistance3D(kA, aA, hB, kB);
            float d3 = SegmentDistance3D(kA, aA, kB, aB);
            return Mathf.Min(Mathf.Min(d0, d1), Mathf.Min(d2, d3));
        }

        private static float MinRigRodDistance(IkRig rig)
        {
            // 同侧邻腿：0=fl, 4=ml, 2=rl；3=fr, 1=mr, 5=rr
            return Mathf.Min(
                Mathf.Min(PairRodDistance(rig, 0, 4), PairRodDistance(rig, 4, 2)),
                Mathf.Min(PairRodDistance(rig, 3, 1), PairRodDistance(rig, 1, 5)));
        }

        /// <summary>
        /// 驱动一台实战六足：每帧按剖面移动/转向根节点、喂 SetBodySignals、StepAll(dt)，再用 TryGetFootWorldPositions（真实写入后的 ankle 变换）统计：
        /// 支撑期水平漂移 / 打滑率 / 步频 Hz / 世界步长 / 车身局部扫掠 / 抬脚高度 / OBB 邻脚间距 / 3D 腿杆防剪刀距 / 幽灵弹跳与关节抖动 / 膝盖反折 / 暂停冻结。
        /// </summary>
        public static ScenarioStat ProbeIk(IkRig rig, string name, int frames, IkProfile profile, MicroReliefSurfaceSampler sampler, bool followTerrain, int warmFrames = 45)
        {
            var stat = new ScenarioStat
            {
                chain = "IK",
                name = name,
                frames = frames,
                minNeighborGap = float.MaxValue,
                minRodDist = float.MaxValue,
                minCornerHorizM = float.MaxValue,
                minCornerStanceKneeDeg = float.MaxValue,
                maxCornerStanceShinInwardDeg = float.MinValue,
                minCornerSwingCoreKneeDeg = float.MaxValue,
                maxCornerSwingCoreShinInwardDeg = float.MinValue,
                minMidHorizM = float.MaxValue,
                minMidKneeDeg = float.MaxValue,
                maxMidShinInwardDeg = float.MinValue,
            };
            var soles = new float3[6];
            var grounded = new byte[6];
            var footStates = new LeggedIkFootState[6];
            var tracks = new IkLegTrack[6];
            for (int i = 0; i < 6; i++) tracks[i] = new IkLegTrack();
            var jointSnap = new Quaternion[18];
            var prevJointRot = new Quaternion[18];
            var prevJointAng = new Vector3[18];
            bool hasPrevJoint = false, hasPrevAng = false;
            double sumSq = 0; int samples = 0;
            float sumStep = 0f; int nStep = 0; float sumSweep = 0f; int nSweep = 0;
            double sumPeriod = 0; int nPeriod = 0;
            float minLift = float.MaxValue; int swings = 0;
            float totalActiveTime = 0f;
            bool kneeOk = true, finite = true;
            Transform root = rig.Root.transform;

            for (int f = -warmFrames; f < frames; f++)
            {
                float v, yaw, dt;
                if (f < 0)
                {
                    // 前 15 帧静止初始化，后 30 帧按工况初速预热进入稳态步态
                    if (f < -warmFrames + 15) { v = 0f; yaw = 0f; dt = FixedDt; }
                    else v = profile(0, out dt, out yaw);
                }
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
                if (f < 0)
                {
                    // 预热末尾同步上一帧关节与着地状态，防止跨 f=0 计入伪跳变
                    if (f == -1)
                    {
                        SnapshotJoints(rig, prevJointRot);
                        hasPrevJoint = true;
                        for (int leg = 0; leg < 6; leg++)
                        {
                            tracks[leg].Grounded = grounded[leg] != 0;
                            tracks[leg].FramesSincePlant = 99;
                        }
                    }
                    continue;
                }

                totalActiveTime += Mathf.Max(0f, dt);
                bool hasFootStates = LeggedIkGaitSystem.TryGetFootStates(rig.Key, footStates);
                Vector3 body = root.position;
                for (int leg = 0; leg < 6; leg++)
                {
                    var sole = new Vector3(soles[leg].x, soles[leg].y, soles[leg].z);
                    finite &= float.IsFinite(sole.x) && float.IsFinite(sole.y) && float.IsFinite(sole.z);
                    IkLegTrack t = tracks[leg];
                    bool g = grounded[leg] != 0;
                    bool samePhase = g == t.Grounded;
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
                            if (t.HasPlantTime && totalActiveTime > t.LastPlantTime + 1e-4f)
                            {
                                sumPeriod += (totalActiveTime - t.LastPlantTime);
                                nPeriod++;
                            }
                            t.LastPlantTime = totalActiveTime;
                            t.HasPlantTime = true;
                            t.Touch = sole;
                            t.BodyAtTouch = body;
                            t.SegDrift = 0f;
                            t.LocalXAtTouch = rig.Model.InverseTransformPoint(sole).x;
                            t.HasPlant = true;
                            t.LastPlant = sole;
                            t.FramesSincePlant = 0;
                            stat.stanceSegments++;
                        }
                        else
                        {
                            t.FramesSincePlant++;
                        }
                        if (t.HasPlant)
                        {
                            float d = new Vector2(sole.x - t.Touch.x, sole.z - t.Touch.z).magnitude;
                            stat.maxDriftMm = Mathf.Max(stat.maxDriftMm, d * 1000f);
                            sumSq += d * (double)d; samples++;
                            t.SegDrift = Mathf.Max(t.SegDrift, d);
                            t.LastBody = body;
                        }
                    }
                    else
                    {
                        if (t.Grounded)
                        {
                            if (t.HasPlant)
                            {
                                if (t.FramesSincePlant <= 4) stat.rapidReTriggers++;
                                float segMove = new Vector2(t.LastBody.x - t.BodyAtTouch.x, t.LastBody.z - t.BodyAtTouch.z).magnitude;
                                if (segMove >= 0.2f) stat.maxSlipRatio = Mathf.Max(stat.maxSlipRatio, t.SegDrift / segMove);
                                sumSweep += Mathf.Abs(rig.Model.InverseTransformPoint(t.Touch).x - t.LocalXAtTouch);
                                nSweep++;
                            }
                            t.SwingPeak = 0f;
                            t.SwingDescending = false;
                            t.SwingMinAfterDesc = float.MaxValue;
                        }
                        sampler.SampleSurface(new float2(sole.x, sole.z), out float gh, out _);
                        float h = sole.y - gh;
                        if (!t.SwingDescending)
                        {
                            if (h > t.SwingPeak) t.SwingPeak = h;
                            else if (t.SwingPeak - h > 0.015f)
                            {
                                t.SwingDescending = true;
                                t.SwingMinAfterDesc = h;
                            }
                        }
                        else
                        {
                            if (h < t.SwingMinAfterDesc) t.SwingMinAfterDesc = h;
                            else if (h - t.SwingMinAfterDesc > 0.020f)
                            {
                                // 摆动过峰下落后再弹起 > 2 cm = 幽灵二次弹跳
                                stat.phantomBounces++;
                                t.SwingDescending = false;
                                t.SwingPeak = h;
                            }
                        }
                    }

                    // 关节逐帧角度与二阶抖动统计（跳过 dt=0 暂停帧与首帧）
                    if (hasPrevJoint && !paused)
                    {
                        for (int jt = 0; jt < 3; jt++)
                        {
                            int jIdx = leg * 3 + jt;
                            Transform jTf = jt == 0 ? rig.Hips[leg] : (jt == 1 ? rig.Knees[leg] : rig.Ankles[leg]);
                            Quaternion curQ = jTf != null ? jTf.localRotation : Quaternion.identity;
                            Vector3 ang = SignedRotDeltaDeg(prevJointRot[jIdx], curQ);
                            float mag = ang.magnitude;
                            stat.maxJointDeltaDeg = Mathf.Max(stat.maxJointDeltaDeg, mag);
                            if (hasPrevAng)
                            {
                                float d2 = (ang - prevJointAng[jIdx]).magnitude;
                                stat.maxJointJerkDeg = Mathf.Max(stat.maxJointJerkDeg, d2);
                                if (samePhase && Vector3.Dot(ang, prevJointAng[jIdx]) < 0f && mag > 0.3f && prevJointAng[jIdx].magnitude > 0.3f)
                                {
                                    if (g) stat.stanceReversals++;
                                    else stat.swingReversals++;
                                }
                            }
                            prevJointRot[jIdx] = curQ;
                            prevJointAng[jIdx] = ang;
                        }
                    }
                    t.Grounded = g;

                    if (rig.Hips[leg] != null)
                    {
                        Vector3 bend = BendNormalLocal(rig, leg);
                        if (Vector3.Dot(bend.normalized, rig.RestBendLocal[leg].normalized) < 0.2f) kneeOk = false;

                        if (rig.Knees[leg] != null && rig.Ankles[leg] != null)
                        {
                            Vector3 hl = rig.Model.InverseTransformPoint(rig.Hips[leg].position);
                            Vector3 kl = rig.Model.InverseTransformPoint(rig.Knees[leg].position);
                            Vector3 al = rig.Model.InverseTransformPoint(rig.Ankles[leg].position);
                            EvaluateLegOutreach(hl, kl, al, out float hr, out float kDeg, out float sIn);
                            string ln = LeggedIkGaitSystem.GetLegName(leg);
                            bool isMid = ln == "ml" || ln == "mr";
                            if (isMid)
                            {
                                stat.minMidHorizM = Mathf.Min(stat.minMidHorizM, hr);
                                stat.minMidKneeDeg = Mathf.Min(stat.minMidKneeDeg, kDeg);
                                stat.maxMidShinInwardDeg = Mathf.Max(stat.maxMidShinInwardDeg, sIn);
                            }
                            else if (g)
                            {
                                stat.minCornerHorizM = Mathf.Min(stat.minCornerHorizM, hr);
                                stat.minCornerStanceKneeDeg = Mathf.Min(stat.minCornerStanceKneeDeg, kDeg);
                                stat.maxCornerStanceShinInwardDeg = Mathf.Max(stat.maxCornerStanceShinInwardDeg, sIn);
                            }
                            else if (hasFootStates && footStates[leg].SwingProgress >= 0.25f && footStates[leg].SwingProgress <= 0.75f)
                            {
                                stat.minCornerSwingCoreKneeDeg = Mathf.Min(stat.minCornerSwingCoreKneeDeg, kDeg);
                                stat.maxCornerSwingCoreShinInwardDeg = Mathf.Max(stat.maxCornerSwingCoreShinInwardDeg, sIn);
                            }
                        }
                    }
                }
                if (!paused)
                {
                    if (hasPrevJoint) hasPrevAng = true;
                    else { SnapshotJoints(rig, prevJointRot); hasPrevJoint = true; }
                }
                stat.minNeighborGap = Mathf.Min(stat.minNeighborGap,
                    Mathf.Min(Mathf.Min(FootGap(rig.FootRenderers[0], rig.FootRenderers[4]), FootGap(rig.FootRenderers[4], rig.FootRenderers[2])),
                              Mathf.Min(FootGap(rig.FootRenderers[3], rig.FootRenderers[1]), FootGap(rig.FootRenderers[1], rig.FootRenderers[5]))));
                stat.minRodDist = Mathf.Min(stat.minRodDist, MinRigRodDistance(rig));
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
            // 无偏稳态步频 = 相邻同脚落地平均周期的倒数（消除有限窗口整数取整误差）
            stat.stepHz = nPeriod > 0 ? (float)(nPeriod / sumPeriod) : (totalActiveTime > 1e-4f ? (stat.stanceSegments / 6f) / totalActiveTime : 0f);
            bool noClone = true;
            for (int i = 0; i < rig.AllRenderers.Length; i++)
            {
                Material[] now = rig.AllRenderers[i].sharedMaterials;
                for (int m = 0; m < now.Length; m++) noClone &= ReferenceEquals(now[m], rig.SharedMats[i][m]);
            }
            if (!kneeOk) stat.note += "膝盖弯曲方向与 Rest 相反（反折）；";
            if (!finite) stat.note += "脚底坐标出现 NaN/Inf；";
            if (!noClone) stat.note += "共享材质被克隆；";
            if (stat.rapidReTriggers > 0) stat.note += $"落地≤4帧重触发={stat.rapidReTriggers}；";
            if (stat.phantomBounces > 0) stat.note += $"空中幽灵弹跳={stat.phantomBounces}；";
            stat.passed = kneeOk && finite && noClone && stat.stanceSegments > 0
                          && stat.maxDriftMm <= IkMaxDriftMm && stat.maxSlipRatio <= IkMaxSlipRatio
                          && stat.pauseMaxMoveMm <= 1e-4f
                          && stat.minNeighborGap >= MinNeighborGapM
                          && stat.minRodDist >= MinRodDistM
                          && stat.rapidReTriggers == 0 && stat.phantomBounces == 0;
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
            var scenarios = new (string Name, int Frames, IkProfile P, bool Terrain, bool CheckSweep, bool CheckLift, float MaxHz, bool CheckSmooth60)[]
            {
                ("直行 1.6 m/s", 300, (int f, out float dt, out float y) => { dt = FixedDt; y = 0f; return 1.6f; }, false, true, true, 1.15f, true),
                ("直行 2.2 m/s", 300, (int f, out float dt, out float y) => { dt = FixedDt; y = 0f; return 2.2f; }, false, true, true, 1.55f, true),
                ("直行 5.6 m/s", 300, (int f, out float dt, out float y) => { dt = FixedDt; y = 0f; return 5.6f; }, false, true, true, 3.80f, true),
                ("启停 0→5.6→0", 360, (int f, out float dt, out float y) => { dt = FixedDt; y = 0f; return f < 120 ? 5.6f * f / 120f : f < 240 ? 5.6f : Mathf.Max(0f, 5.6f * (330 - f) / 90f); }, false, false, false, 0f, false),
                ("倒车 -2.0 m/s", 300, (int f, out float dt, out float y) => { dt = FixedDt; y = 0f; return -2.0f; }, false, false, false, 1.50f, false),
                ("原地转向 90°/s", 300, (int f, out float dt, out float y) => { dt = FixedDt; y = 90f; return 0f; }, false, false, false, 0f, false),
                ("行进转向 2.2 m/s + 90°/s", 300, (int f, out float dt, out float y) => { dt = FixedDt; y = 90f; return 2.2f; }, false, false, false, 0f, false),
                ("暂停冻结（2.2 m/s 中途 dt=0 × 30 帧）", 180, (int f, out float dt, out float y) => { dt = f >= 90 && f < 120 ? 0f : FixedDt; y = 0f; return 2.2f; }, false, false, false, 0f, false),
                ("2× 倍速（dt=1/30，2.2 m/s）", 150, (int f, out float dt, out float y) => { dt = 2f * FixedDt; y = 0f; return 2.2f; }, false, false, false, 1.55f, false),
                ("起伏地形（波浪 ±0.06 m，2.2 m/s）", 300, (int f, out float dt, out float y) => { dt = FixedDt; y = 0f; return 2.2f; }, true, false, false, 1.60f, false),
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
                    bool hzOk = s.MaxHz <= 0f || st.stepHz <= s.MaxHz;
                    bool smoothOk = !s.CheckSmooth60 || (st.maxJointDeltaDeg <= MaxFlatJointDeltaDeg && st.maxJointJerkDeg <= MaxFlatJointJerkDeg);
                    if (!hzOk) st.note += $"步频超限({st.stepHz:F2}>{s.MaxHz:F2}Hz)；";
                    if (!smoothOk) st.note += $"平地60fps关节超限(Δ={st.maxJointDeltaDeg:F1}°/Δ²={st.maxJointJerkDeg:F1}°）；";
                    st.passed &= sweepOk && liftOk && hzOk && smoothOk;
                    rep.scenarios.Add(st);
                    check(st.passed,
                        $"IK 锁脚「{st.name}」：步频 {st.stepHz:F2} Hz{(s.MaxHz > 0f ? $"（≤{s.MaxHz:F2}）" : string.Empty)}、落脚 {st.stanceSegments}、漂移 {st.maxDriftMm:F3} mm（≤{IkMaxDriftMm}）、打滑 {st.maxSlipRatio:P2}、" +
                        $"扫掠 {st.meanLocalSweep:F3} m{(s.CheckSweep ? $"（{IkSweepMin}~{IkSweepMax}）" : string.Empty)}、抬脚 {st.maxLift:F3} m、" +
                        $"OBB隙 {st.minNeighborGap:F3} m（≥{MinNeighborGapM}）、杆距 {st.minRodDist:F3} m（≥{MinRodDistM}）、" +
                        $"连点 {st.rapidReTriggers}、弹跳 {st.phantomBounces}、maxΔ {st.maxJointDeltaDeg:F1}°/Δ² {st.maxJointJerkDeg:F1}° rev[st={st.stanceReversals},sw={st.swingReversals}]" +
                        (string.IsNullOrEmpty(st.note) ? string.Empty : "；" + st.note));
                    if (s.CheckSmooth60)
                    {
                        bool cornerStOk = st.minCornerHorizM >= MinCornerHorizOutreachM
                            && st.minCornerStanceKneeDeg >= MinCornerStanceKneeDeg
                            && st.maxCornerStanceShinInwardDeg <= MaxCornerStanceShinInwardDeg;
                        bool cornerSwOk = st.minCornerSwingCoreKneeDeg < float.MaxValue * 0.5f
                            && st.minCornerSwingCoreKneeDeg >= MinCornerSwingCoreKneeDeg
                            && st.maxCornerSwingCoreShinInwardDeg <= MaxCornerSwingCoreShinInwardDeg;
                        bool midOk = st.minMidHorizM >= MinMidHorizOutreachM
                            && st.minMidKneeDeg >= MinMidKneeDeg
                            && st.maxMidShinInwardDeg <= MaxMidShinInwardDeg;
                        check(cornerStOk && cornerSwOk && midOk,
                            $"IK 外展防内蜷「{st.name}」：角腿支撑[minH={st.minCornerHorizM:F3}m(≥{MinCornerHorizOutreachM:F2}), minK={st.minCornerStanceKneeDeg:F1}°(≥{MinCornerStanceKneeDeg:F0}°), maxIn={st.maxCornerStanceShinInwardDeg:+0.0;-0.0;0.0}°(≤{MaxCornerStanceShinInwardDeg:F0}°)]、" +
                            $"角腿摆动核[minK={st.minCornerSwingCoreKneeDeg:F1}°(≥{MinCornerSwingCoreKneeDeg:F0}°), maxIn={st.maxCornerSwingCoreShinInwardDeg:+0.0;-0.0;0.0}°(≤{MaxCornerSwingCoreShinInwardDeg:F0}°)]、" +
                            $"中腿[minH={st.minMidHorizM:F3}m(≥{MinMidHorizOutreachM:F2}), minK={st.minMidKneeDeg:F1}°(≥{MinMidKneeDeg:F0}°), maxIn={st.maxMidShinInwardDeg:+0.0;-0.0;0.0}°(≤{MaxMidShinInwardDeg:F0}°)]");
                    }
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

            // 4 块沙盒大起伏地形实景抖动与步频硬门禁（SteepSlope / BigSteps / BigWave / CrossMogul）
            RunSandboxTerrainSmoothnessGate(rep, check);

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

        /// <summary>沙盒 4 条大起伏地形（SteepSlope / BigSteps / BigWave / CrossMogul）实景步频/抖动/滑步硬门禁。</summary>
        private static void RunSandboxTerrainSmoothnessGate(GaitReport rep, Action<bool, string> check)
        {
            var host = new GameObject("LabSmoothnessGateHost") { hideFlags = HideFlags.DontSave };
            VehicleDynamicsLabRig rig = host.AddComponent<VehicleDynamicsLabRig>();
            try
            {
                rig.Build();
                rig.Paused = false;
                rig.SlowMotion = 1f;
                for (int w = 0; w < 45; w++) rig.StepSimulation(FixedDt);

                var accs = new List<JitterAccumulator>(4);
                var swingDesc = new List<bool[]>(4);
                var swingPeak = new List<float[]>(4);
                var swingMinAfter = new List<float[]>(4);
                var bounces = new List<int>(4);
                var terrainNames = new List<string>(4);
                MicroReliefSurfaceSampler sampler = MicroReliefSurfaceSampler.CreateCompositeLab();

                IReadOnlyList<DemoChassisInfo> summary = rig.DemoChassisSummary;
                for (int i = 0; i < summary.Count; i++)
                {
                    DemoChassisInfo info = summary[i];
                    if (info.ChassisId != "mch_player_legged_base") continue;
                    var ankles = new Transform[6];
                    var feet = new Transform[6];
                    if (!LeggedIkGaitSystem.TryGetFootTransforms(info.Key, ankles, feet) || ankles[0] == null) continue;
                    Transform knee = ankles[0].parent;
                    Transform hip = knee != null ? knee.parent : null;
                    Transform hull = hip != null ? hip.parent : null;
                    Transform modelRoot = hull != null && hull.parent != null ? hull.parent : hull;
                    accs.Add(new JitterAccumulator("Lab_" + info.TerrainName, info.Key, hull, CollectIkJoints(modelRoot)));
                    swingDesc.Add(new bool[6]);
                    swingPeak.Add(new float[6]);
                    swingMinAfter.Add(new float[6]);
                    bounces.Add(0);
                    terrainNames.Add(info.TerrainName);
                }

                var states = new LeggedIkFootState[6];
                for (int f = 0; f < 180; f++)
                {
                    rig.StepSimulation(FixedDt);
                    for (int a = 0; a < accs.Count; a++)
                    {
                        Transform modelRoot = accs[a].Hull != null && accs[a].Hull.parent != null ? accs[a].Hull.parent : accs[a].Hull;
                        bool hadPrev = accs[a].HasPrev;
                        var prevG = new byte[6];
                        if (hadPrev) Array.Copy(accs[a].PrevGrounded, prevG, 6);
                        accs[a].Sample(f, FixedDt, modelRoot, false);
                        if (hadPrev && LeggedIkGaitSystem.TryGetFootStates(accs[a].Key, states))
                        {
                            for (int leg = 0; leg < 6; leg++)
                            {
                                if (states[leg].Grounded == 0)
                                {
                                    if (prevG[leg] != 0)
                                    {
                                        swingPeak[a][leg] = 0f;
                                        swingDesc[a][leg] = false;
                                        swingMinAfter[a][leg] = float.MaxValue;
                                    }
                                    sampler.SampleSurface(new float2(states[leg].SoleWorldPos.x, states[leg].SoleWorldPos.z), out float gh, out _);
                                    float h = states[leg].SoleWorldPos.y - gh;
                                    if (!swingDesc[a][leg])
                                    {
                                        if (h > swingPeak[a][leg]) swingPeak[a][leg] = h;
                                        else if (swingPeak[a][leg] - h > 0.015f)
                                        {
                                            swingDesc[a][leg] = true;
                                            swingMinAfter[a][leg] = h;
                                        }
                                    }
                                    else
                                    {
                                        if (h < swingMinAfter[a][leg]) swingMinAfter[a][leg] = h;
                                        else if (h - swingMinAfter[a][leg] > 0.020f)
                                        {
                                            bounces[a]++;
                                            swingDesc[a][leg] = false;
                                            swingPeak[a][leg] = h;
                                        }
                                    }
                                }
                            }
                        }
                    }
                }

                check(accs.Count == 4, $"沙盒 4 块大起伏地形六足探针绑定：{accs.Count}/4");
                for (int a = 0; a < accs.Count; a++)
                {
                    JitterAccumulator ac = accs[a];
                    float hz = ac.StepHzPerLeg;
                    float sweep = ac.SweepCount > 0 ? ac.SumSweep / ac.SweepCount : 0f;
                    bool ok = ac.RapidReTriggers == 0 && bounces[a] == 0 && hz <= 2.00f && ac.MaxSoleDriftMm <= 3.0f;
                    rep.scenarios.Add(new ScenarioStat
                    {
                        chain = "LabIK",
                        name = "Lab_" + terrainNames[a],
                        frames = ac.Frames,
                        stanceSegments = ac.TotalPlants,
                        maxDriftMm = ac.MaxSoleDriftMm,
                        meanLocalSweep = sweep,
                        stepHz = hz,
                        rapidReTriggers = ac.RapidReTriggers,
                        phantomBounces = bounces[a],
                        maxJointDeltaDeg = Mathf.Max(ac.MaxDTheta[0], Mathf.Max(ac.MaxDTheta[1], ac.MaxDTheta[2])),
                        maxJointJerkDeg = Mathf.Max(ac.MaxD2Theta[0], Mathf.Max(ac.MaxD2Theta[1], ac.MaxD2Theta[2])),
                        stanceReversals = ac.RevStance[0] + ac.RevStance[1] + ac.RevStance[2],
                        swingReversals = ac.RevSwing[0] + ac.RevSwing[1] + ac.RevSwing[2],
                        passed = ok,
                    });
                    check(ok,
                        $"沙盒实景「{terrainNames[a]}」：步频 {hz:F2} Hz（≤2.00）、扫掠 {sweep:F3} m、漂移 {ac.MaxSoleDriftMm:F3} mm（≤3.0）、" +
                        $"连点 {ac.RapidReTriggers}（=0）、弹跳 {bounces[a]}（=0）、maxΔ {Mathf.Max(ac.MaxDTheta[0], Mathf.Max(ac.MaxDTheta[1], ac.MaxDTheta[2])):F1}°、" +
                        $"rev[st={ac.RevStance[0] + ac.RevStance[1] + ac.RevStance[2]},sw={ac.RevSwing[0] + ac.RevSwing[1] + ac.RevSwing[2]}]");
                }
            }
            finally
            {
                rig.Clear();
                Object.DestroyImmediate(host);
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
                        for (int f = 0; f < 7; f++) Step(true);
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

        // ───────────────────────── 抖动与步频逐帧波形诊断（只读诊断入口，无 [MenuItem]） ─────────────────────────

        private sealed class JitterAccumulator
        {
            public readonly string Label;
            public readonly Transform Hull;
            public readonly Transform[] Joints; // 18: leg*3 + {0:hip, 1:knee, 2:ankle}
            public readonly int Key;
            public Vector3 PrevHullPos;
            public Quaternion PrevHullRot;
            public Vector3 PrevHullVel;
            public Vector3 PrevHullAng;
            public readonly Quaternion[] PrevJointRot = new Quaternion[18];
            public readonly Vector3[] PrevJointAng = new Vector3[18];
            public readonly byte[] PrevGrounded = new byte[6];
            public readonly Vector3[] PlantPos = new Vector3[6];
            public readonly float[] LocalXTouch = new float[6];
            public bool HasPrev;
            public bool HasPrevDelta;

            public int Frames;
            public float TotalTime;
            public float MaxHullPosMm;
            public float MaxHullJerkMm;
            public float MaxHullRotDeg;
            public float MaxHullAngJerkDeg;
            public int HullRotReversals;

            // 按关节类型分：0=hip, 1=knee, 2=ankle
            public readonly float[] MaxDTheta = new float[3];
            public readonly float[] MaxD2Theta = new float[3];
            public readonly int[] RevStance = new int[3];
            public readonly int[] RevSwing = new int[3];
            public readonly int[] RevTrans = new int[3]; // 着地↔摆动切换那 1 帧的转向
            public readonly float[] MaxDThetaStance = new float[3];
            public readonly float[] MaxD2ThetaStance = new float[3];
            public int TotalPlants;
            public int RapidReTriggers; // 落地后 <= 4 帧内立刻又起脚
            public readonly int[] FramesSincePlant = new int[6];
            public readonly bool[] HasPlantTime = new bool[6];
            public readonly float[] LastPlantTime = new float[6];
            public double SumStepPeriod;
            public int StepPeriodCount;
            public float SumSweep;
            public int SweepCount;
            public float MaxSoleDriftMm;
            public readonly List<string> Trace = new List<string>(40);

            public float StepHzPerLeg => StepPeriodCount > 0 ? (float)(StepPeriodCount / SumStepPeriod) : (TotalTime > 1e-4f ? (TotalPlants / 6f) / TotalTime : 0f);

            public JitterAccumulator(string label, int key, Transform hull, Transform[] joints)
            {
                Label = label;
                Key = key;
                Hull = hull;
                Joints = joints;
            }

            public void Sample(int frameIdx, float dt, Transform modelSpace, bool captureTrace)
            {
                var states = new LeggedIkFootState[6];
                bool hasState = LeggedIkGaitSystem.TryGetFootStates(Key, states);
                Vector3 hp = Hull != null ? Hull.position : Vector3.zero;
                Quaternion hr = Hull != null ? Hull.rotation : Quaternion.identity;

                if (!HasPrev)
                {
                    PrevHullPos = hp;
                    PrevHullRot = hr;
                    for (int j = 0; j < 18; j++) PrevJointRot[j] = Joints[j] != null ? Joints[j].localRotation : Quaternion.identity;
                    if (hasState)
                    {
                        for (int l = 0; l < 6; l++)
                        {
                            PrevGrounded[l] = states[l].Grounded;
                            PlantPos[l] = new Vector3(states[l].SoleWorldPos.x, states[l].SoleWorldPos.y, states[l].SoleWorldPos.z);
                            LocalXTouch[l] = modelSpace != null ? modelSpace.InverseTransformPoint(PlantPos[l]).x : 0f;
                            FramesSincePlant[l] = 99;
                        }
                    }
                    HasPrev = true;
                    return;
                }

                Frames++;
                TotalTime += Mathf.Max(0f, dt);

                Vector3 dp = hp - PrevHullPos;
                Vector3 dHullAng = SignedRotDeltaDeg(PrevHullRot, hr);
                float hullRotDeg = dHullAng.magnitude;
                MaxHullPosMm = Mathf.Max(MaxHullPosMm, dp.magnitude * 1000f);
                MaxHullRotDeg = Mathf.Max(MaxHullRotDeg, hullRotDeg);

                if (HasPrevDelta)
                {
                    MaxHullJerkMm = Mathf.Max(MaxHullJerkMm, (dp - PrevHullVel).magnitude * 1000f);
                    MaxHullAngJerkDeg = Mathf.Max(MaxHullAngJerkDeg, (dHullAng - PrevHullAng).magnitude);
                    if (Vector3.Dot(dHullAng, PrevHullAng) < 0f && hullRotDeg > 0.3f && PrevHullAng.magnitude > 0.3f)
                    {
                        HullRotReversals++;
                    }
                }

                float traceHipD = 0f, traceKneeD = 0f, traceAnkD = 0f;
                int traceHipR = 0, traceKneeR = 0, traceAnkR = 0;
                float traceDrift = 0f;
                for (int leg = 0; leg < 6; leg++)
                {
                    byte g = hasState ? states[leg].Grounded : (byte)1;
                    bool samePhase = hasState && g == PrevGrounded[leg];
                    if (hasState)
                    {
                        var sole = new Vector3(states[leg].SoleWorldPos.x, states[leg].SoleWorldPos.y, states[leg].SoleWorldPos.z);
                        if (g != 0)
                        {
                            if (PrevGrounded[leg] == 0)
                            {
                                TotalPlants++;
                                if (HasPlantTime[leg] && TotalTime > LastPlantTime[leg] + 1e-4f)
                                {
                                    SumStepPeriod += (TotalTime - LastPlantTime[leg]);
                                    StepPeriodCount++;
                                }
                                LastPlantTime[leg] = TotalTime;
                                HasPlantTime[leg] = true;
                                PlantPos[leg] = sole;
                                LocalXTouch[leg] = modelSpace != null ? modelSpace.InverseTransformPoint(sole).x : 0f;
                                FramesSincePlant[leg] = 0;
                            }
                            else
                            {
                                FramesSincePlant[leg]++;
                                float dr = new Vector2(sole.x - PlantPos[leg].x, sole.z - PlantPos[leg].z).magnitude * 1000f;
                                MaxSoleDriftMm = Mathf.Max(MaxSoleDriftMm, dr);
                                if (leg == 0) traceDrift = dr;
                            }
                        }
                        else if (PrevGrounded[leg] != 0)
                        {
                            if (FramesSincePlant[leg] <= 4) RapidReTriggers++;
                            if (modelSpace != null)
                            {
                                SumSweep += Mathf.Abs(modelSpace.InverseTransformPoint(PlantPos[leg]).x - LocalXTouch[leg]);
                                SweepCount++;
                            }
                        }
                    }

                    for (int jt = 0; jt < 3; jt++)
                    {
                        int idx = leg * 3 + jt;
                        Quaternion curQ = Joints[idx] != null ? Joints[idx].localRotation : Quaternion.identity;
                        Vector3 ang = SignedRotDeltaDeg(PrevJointRot[idx], curQ);
                        float mag = ang.magnitude;
                        MaxDTheta[jt] = Mathf.Max(MaxDTheta[jt], mag);
                        if (samePhase && g != 0) MaxDThetaStance[jt] = Mathf.Max(MaxDThetaStance[jt], mag);

                        int rev = 0;
                        if (HasPrevDelta)
                        {
                            float d2 = (ang - PrevJointAng[idx]).magnitude;
                            MaxD2Theta[jt] = Mathf.Max(MaxD2Theta[jt], d2);
                            if (samePhase && g != 0) MaxD2ThetaStance[jt] = Mathf.Max(MaxD2ThetaStance[jt], d2);
                            if (Vector3.Dot(ang, PrevJointAng[idx]) < 0f && mag > 0.3f && PrevJointAng[idx].magnitude > 0.3f)
                            {
                                rev = 1;
                                if (!samePhase) RevTrans[jt]++;
                                else if (g != 0) RevStance[jt]++;
                                else RevSwing[jt]++;
                            }
                        }
                        if (leg == 0)
                        {
                            if (jt == 0) { traceHipD = mag; traceHipR = rev; }
                            else if (jt == 1) { traceKneeD = mag; traceKneeR = rev; }
                            else { traceAnkD = mag; traceAnkR = rev; }
                        }
                        PrevJointRot[idx] = curQ;
                        PrevJointAng[idx] = ang;
                    }
                    if (hasState) PrevGrounded[leg] = g;
                }

                if (captureTrace && Trace.Count < 36)
                {
                    float st0 = hasState ? states[0].StretchRatio : 0f;
                    byte g0 = hasState ? states[0].Grounded : (byte)0;
                    float sy0 = hasState ? states[0].SoleWorldPos.y : 0f;
                    Trace.Add($"  f{frameIdx:D3} dt={dt * 1000f:F1}ms g0={g0} hullΔy={dp.y * 1000f:+0.0;-0.0}mm hullΔr={hullRotDeg:F2}° | FL hipΔ={traceHipD:F2}°(r{traceHipR}) kneeΔ={traceKneeD:F2}°(r{traceKneeR}) ankΔ={traceAnkD:F2}°(r{traceAnkR}) str={st0:F3} y={sy0:F3} dr={traceDrift:F2}mm");
                }

                PrevHullPos = hp;
                PrevHullRot = hr;
                PrevHullVel = dp;
                PrevHullAng = dHullAng;
                HasPrevDelta = true;
            }

            public string FormatSummary()
            {
                float hzPerLeg = StepHzPerLeg;
                float sweep = SweepCount > 0 ? SumSweep / SweepCount : 0f;
                return $"[{Label}] frames={Frames} t={TotalTime:F2}s | stepHz={hzPerLeg:F2}Hz/leg (plants={TotalPlants}, rapid<=4f={RapidReTriggers}) sweep={sweep:F3}m soleDrift={MaxSoleDriftMm:F3}mm\n" +
                       $"  hull: maxΔpos={MaxHullPosMm:F1}mm maxΔ²pos={MaxHullJerkMm:F1}mm maxΔrot={MaxHullRotDeg:F2}° maxΔ²rot={MaxHullAngJerkDeg:F2}° rotRev={HullRotReversals}\n" +
                       $"  hip  : maxΔ={MaxDTheta[0]:F2}°(st:{MaxDThetaStance[0]:F2}°) maxΔ²={MaxD2Theta[0]:F2}°(st:{MaxD2ThetaStance[0]:F2}°) rev[st={RevStance[0]}, sw={RevSwing[0]}, tr={RevTrans[0]}]\n" +
                       $"  knee : maxΔ={MaxDTheta[1]:F2}°(st:{MaxDThetaStance[1]:F2}°) maxΔ²={MaxD2Theta[1]:F2}°(st:{MaxD2ThetaStance[1]:F2}°) rev[st={RevStance[1]}, sw={RevSwing[1]}, tr={RevTrans[1]}]\n" +
                       $"  ankle: maxΔ={MaxDTheta[2]:F2}°(st:{MaxDThetaStance[2]:F2}°) maxΔ²={MaxD2Theta[2]:F2}°(st:{MaxD2ThetaStance[2]:F2}°) rev[st={RevStance[2]}, sw={RevSwing[2]}, tr={RevTrans[2]}]";
            }
        }

        private static Vector3 SignedRotDeltaDeg(Quaternion a, Quaternion b)
        {
            Quaternion dq = Quaternion.Inverse(a) * b;
            if (dq.w < 0f) dq = new Quaternion(-dq.x, -dq.y, -dq.z, -dq.w);
            dq.ToAngleAxis(out float angleDeg, out Vector3 axis);
            if (!float.IsFinite(angleDeg) || angleDeg < 1e-5f || axis.sqrMagnitude < 1e-6f) return Vector3.zero;
            return axis.normalized * angleDeg;
        }

        private static Transform[] CollectIkJoints(Transform searchRoot)
        {
            var joints = new Transform[18];
            Transform[] all = searchRoot.GetComponentsInChildren<Transform>(true);
            for (int leg = 0; leg < 6; leg++)
            {
                string n = LeggedIkGaitSystem.GetLegName(leg);
                foreach (Transform t in all)
                {
                    if (t.name == "j_leg_" + n + "_hip") joints[leg * 3] = t;
                    else if (t.name == "j_leg_" + n + "_knee") joints[leg * 3 + 1] = t;
                    else if (t.name == "j_leg_" + n + "_ankle") joints[leg * 3 + 2] = t;
                }
            }
            return joints;
        }

        /// <summary>只读抖动与步频诊断（-nographics 可跑，输出 production/qa/evidence/legged_gait_qa/jitter_diag.txt）。</summary>
        public static void DiagnoseJitterFromCommandLine()
        {
            Directory.CreateDirectory(EvidenceDir);
            var sb = new StringBuilder();
            sb.AppendLine("=== LEGGED IK JITTER & FREQUENCY DIAGNOSTIC ===");
            GameObject prefab = AssetDatabase.LoadAssetAtPath<GameObject>(LeggedPrefabPath);
            if (prefab == null)
            {
                Debug.LogError("[JitterDiag] Missing legged prefab");
                if (Application.isBatchMode) EditorApplication.Exit(1);
                return;
            }

            try
            {
                EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);

                // 1. 纯 IK 基准（平地恒定 60fps：1.6 / 2.2 / 5.6 m/s + 波浪 2.2 m/s + 变帧率 dt 抖动）
                sb.AppendLine("\n--- SECTION 1: PURE IK BASELINE ---");
                var pureCases = new (string Label, float Speed, float Yaw, bool Wave, bool VarDt)[]
                {
                    ("PureIK_Flat_1.6_60fps", 1.6f, 0f, false, false),
                    ("PureIK_Flat_2.2_60fps", 2.2f, 0f, false, false),
                    ("PureIK_Flat_5.6_60fps", 5.6f, 0f, false, false),
                    ("PureIK_Wave06_2.2_60fps", 2.2f, 0f, true, false),
                    ("PureIK_Flat_5.6_VarDt(8-22ms)", 5.6f, 0f, false, true),
                    ("PureIK_Turn_2.2+60deg_60fps", 2.2f, 60f, false, false),
                };
                var owner = new object();
                for (int c = 0; c < pureCases.Length; c++)
                {
                    var cs = pureCases[c];
                    MicroReliefSurfaceSampler smp = cs.Wave ? MicroReliefSurfaceSampler.CreateWave(0.06f, 3.2f) : MicroReliefSurfaceSampler.Flat;
                    LeggedIkGaitSystem.SetSurfaceSampler(smp);
                    IkRig rig = CreateIkRig(IkKeyBase + 9000 + c, prefab, Vector3.zero, owner);
                    try
                    {
                        Transform hull = rig.Hips[0] != null ? rig.Hips[0].parent : rig.Model;
                        var acc = new JitterAccumulator(cs.Label, rig.Key, hull, CollectIkJoints(rig.Model));
                        for (int f = -40; f < 180; f++)
                        {
                            float dt = cs.VarDt ? (0.008f + ((f * 37) & 15) * (0.014f / 15f)) : FixedDt;
                            if (f >= 0)
                            {
                                rig.Root.transform.rotation = Quaternion.Euler(0f, cs.Yaw * dt, 0f) * rig.Root.transform.rotation;
                                Vector3 p = rig.Root.transform.position + rig.Root.transform.right * (cs.Speed * dt);
                                if (cs.Wave) { smp.SampleSurface(new float2(p.x, p.z), out float h, out _); p.y = h; }
                                rig.Root.transform.position = p;
                                LeggedIkGaitSystem.SetBodySignals(rig.Key, cs.Speed, cs.Yaw);
                            }
                            else
                            {
                                LeggedIkGaitSystem.SetBodySignals(rig.Key, 0f, 0f);
                            }
                            LeggedIkGaitSystem.StepAll(dt);
                            if (f >= 0) acc.Sample(f, dt, rig.Model, cs.Label.Contains("5.6_60fps") && f >= 60 && f < 96);
                        }
                        sb.AppendLine(acc.FormatSummary());
                        foreach (string line in acc.Trace) sb.AppendLine(line);
                    }
                    finally
                    {
                        if (rig != null) { LeggedIkGaitSystem.Unregister(rig.Key); Object.DestroyImmediate(rig.Root); }
                        LeggedIkGaitSystem.ClearSurfaceSamplerOverride();
                    }
                }

                // 2. 战斗真实链（VehicleRigModule[Wheel vs Track] + LocomotionDriverModule，对比：1帧 FrameRender 错位 + 90fps/60Hz 交错 vs 同步）
                sb.AppendLine("\n--- SECTION 2: BATTLE CHAIN (VehicleRigModule + LocomotionDriverModule) ---");
                var battleCases = new (string Label, VehicleArchetype Arch, bool OneFrameLag, bool Interleave90Hz, float Speed)[]
                {
                    ("Battle_Wheel_1FrameLag_90fps_5.6ms", VehicleArchetype.Wheel, true, true, 5.6f),
                    ("Battle_Wheel_1FrameLag_60fps_5.6ms", VehicleArchetype.Wheel, true, false, 5.6f),
                    ("Battle_Wheel_Synced_90fps_5.6ms", VehicleArchetype.Wheel, false, true, 5.6f),
                    ("Battle_Track_Synced_90fps_5.6ms", VehicleArchetype.Track, false, true, 5.6f),
                    ("Battle_Wheel_1FrameLag_90fps_AccelStop", VehicleArchetype.Wheel, true, true, -1f),
                };
                for (int c = 0; c < battleCases.Length; c++)
                {
                    var bc = battleCases[c];
                    PresentationFeatureRegistry.Set(PresentationFeatureRegistry.HostId, true);
                    PresentationFeatureRegistry.Set(PresentationFeatureRegistry.VehRigId, true);
                    PresentationFeatureRegistry.Set(PresentationFeatureRegistry.VehGroundId, true);
                    VehicleRigSystem.Clear();
                    LeggedIkGaitSystem.Clear();
                    var rigMod = new VehicleRigModule();
                    var locoMod = new LocomotionDriverModule();
                    var root = new GameObject("battle_diag_" + c) { hideFlags = HideFlags.DontSave };
                    var sil = new GameObject("Silhouette") { hideFlags = HideFlags.DontSave };
                    sil.transform.SetParent(root.transform, false);
                    var anchor = new GameObject("ArtAnchor") { hideFlags = HideFlags.DontSave };
                    anchor.transform.SetParent(root.transform, false);
                    GameObject model = Object.Instantiate(prefab, anchor.transform, false);
                    model.transform.localRotation = Quaternion.Euler(0f, -90f, 0f); // 同正式战斗 ArtViewFactory (+X 车头映到 +Z)
                    try
                    {
                        PresentationHost.Register(rigMod);
                        PresentationHost.Register(locoMod);
                        const int key = 88001;
                        VehicleRigSystem.Register(key, root, null, -1, bc.Arch, sil.transform, null);
                        VehicleRigSystem.ReplaceNode(key, 2, anchor.transform);
                        locoMod.RegisterLeggedIk(key, anchor.transform, model.transform);
                        Transform[] joints = CollectIkJoints(model.transform);
                        Transform hull = joints[0] != null ? joints[0].parent : model.transform;
                        var acc = new JitterAccumulator(bc.Label, key, hull, joints);

                        double simSec = 0.0;
                        double simZ = 0.0, prevSimZ = 0.0;
                        double accum = 0.0;
                        float renderDt = bc.Interleave90Hz ? (1f / 90f) : FixedDt;
                        Vector3 laggedPos = Vector3.zero;
                        int totalFrames = bc.Interleave90Hz ? 270 : 180;
                        for (int f = -40; f < totalFrames; f++)
                        {
                            float spd = bc.Speed > 0f ? bc.Speed : (f < 40 ? 0f : f < 100 ? 5.6f : f < 160 ? 2.0f : 5.6f);
                            // 模拟 GameRoot: 先用旧 StepAlpha 写 root.position（若 OneFrameLag）
                            if (bc.OneFrameLag) root.transform.position = laggedPos;

                            // WorldSimulation.Frame 按 60Hz 推进 0/1/2 步
                            if (f >= 0)
                            {
                                accum += renderDt;
                                while (accum >= FixedDt)
                                {
                                    accum -= FixedDt;
                                    prevSimZ = simZ;
                                    simZ += spd * FixedDt;
                                }
                            }
                            float alpha = (float)(accum / FixedDt);
                            double interpZ = prevSimZ + (simZ - prevSimZ) * alpha;
                            Vector3 currentPos = new Vector3(0f, 0f, (float)interpZ);
                            if (!bc.OneFrameLag) root.transform.position = currentPos;
                            laggedPos = currentPos;

                            VehicleRigSystem.SetSyntheticInput(key, new double2(0.0, prevSimZ), new double2(0.0, simZ), new float2(0f, 1f), false);
                            simSec += renderDt;
                            PresentationHost.Tick(new PresentationFrame(renderDt, renderDt, simSec, (long)(simSec * 60.0), alpha, false, true, "diag", null, 1f, 1f, simSec));

                            if (f >= 0) acc.Sample(f, renderDt, model.transform, c == 0 && f >= 80 && f < 116);
                        }
                        sb.AppendLine(acc.FormatSummary());
                        foreach (string line in acc.Trace) sb.AppendLine(line);
                    }
                    finally
                    {
                        PresentationHost.Unregister(locoMod);
                        PresentationHost.Unregister(rigMod);
                        locoMod.Clear();
                        LeggedIkGaitSystem.Clear();
                        VehicleRigSystem.Clear();
                        PresentationFeatureRegistry.ResetToDefaults();
                        Object.DestroyImmediate(root);
                    }
                }

                // 3. 真实沙盒 VehicleDynamicsLabRig（4 条地形跑道 × Demo_Legged，含真实 VehicleGroundModule 贴地弹簧）
                sb.AppendLine("\n--- SECTION 3: SANDBOX VehicleDynamicsLabRig (4 TERRAINS, 60fps & VarDt) ---");
                for (int varMode = 0; varMode < 2; varMode++)
                {
                    bool varDt = varMode == 1;
                    var host = new GameObject("LabJitterHost") { hideFlags = HideFlags.DontSave };
                    VehicleDynamicsLabRig rig = host.AddComponent<VehicleDynamicsLabRig>();
                    try
                    {
                        rig.Build();
                        rig.Paused = false;
                        rig.SlowMotion = 1f;
                        // 先预热 40 帧
                        for (int w = 0; w < 40; w++) rig.StepSimulation(FixedDt);

                        var accs = new List<JitterAccumulator>(4);
                        IReadOnlyList<DemoChassisInfo> summary = rig.DemoChassisSummary;
                        for (int i = 0; i < summary.Count; i++)
                        {
                            DemoChassisInfo info = summary[i];
                            if (info.ChassisId != "mch_player_legged_base") continue;
                            var ankles = new Transform[6];
                            var feet = new Transform[6];
                            if (!LeggedIkGaitSystem.TryGetFootTransforms(info.Key, ankles, feet) || ankles[0] == null) continue;
                            // 从 ankle 往上找 Model 节点（hipParent 即 p_hull）
                            Transform knee = ankles[0].parent;
                            Transform hip = knee != null ? knee.parent : null;
                            Transform hull = hip != null ? hip.parent : null;
                            Transform modelRoot = hull != null && hull.parent != null ? hull.parent : hull;
                            accs.Add(new JitterAccumulator($"Lab_{info.TerrainName}_{(varDt ? "VarDt" : "60fps")}", info.Key, hull, CollectIkJoints(modelRoot)));
                        }

                        for (int f = 0; f < 180; f++)
                        {
                            float dt = varDt ? (0.008f + ((f * 37) & 15) * (0.014f / 15f)) : FixedDt;
                            rig.StepSimulation(dt);
                            for (int a = 0; a < accs.Count; a++)
                            {
                                Transform modelRoot = accs[a].Hull != null && accs[a].Hull.parent != null ? accs[a].Hull.parent : accs[a].Hull;
                                accs[a].Sample(f, dt, modelRoot, !varDt && a == 1 && f >= 40 && f < 76); // BigSteps 逐帧波形
                            }
                        }
                        for (int a = 0; a < accs.Count; a++)
                        {
                            sb.AppendLine(accs[a].FormatSummary());
                            foreach (string line in accs[a].Trace) sb.AppendLine(line);
                        }
                    }
                    finally
                    {
                        rig.Clear();
                        Object.DestroyImmediate(host);
                    }
                }
            }
            catch (Exception e)
            {
                sb.AppendLine("EXCEPTION: " + e);
            }

            string outPath = Path.Combine(EvidenceDir, "jitter_diag.txt");
            File.WriteAllText(outPath, sb.ToString());
            Debug.Log(sb.ToString());
            if (Application.isBatchMode) EditorApplication.Exit(0);
        }
    }
}
