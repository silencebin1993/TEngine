using UnityEngine;

namespace BinGames.TerrainVisual.GenV6
{
    /// <summary>
    /// GenV6 全尺度五档缩放与俯视梯形视锥只读快照（零托管分配）。
    /// 由 HotFix 侧 TerrainV6ZoomLodController 每帧发布至 <see cref="TerrainV6ZoomLodBus.Current"/>；
    /// 当 <see cref="IsValid"/> 为 false（例如独立离线自检单测未驱动 Controller）时，所有下游消费者必须回退默认行为。
    /// </summary>
    public struct TerrainV6ZoomLodSnapshot
    {
        public bool IsValid;
        public int Tier; // 0=贴地(8~28m), 1=俯视(28~85m), 2=高空(85~260m), 3=穿云(260~680m), 4=星球(>680m)
        public float AltitudeAGL;
        public float PixelFootprint; // m/px at focus plane
        public float VerticalSpeedMps;
        public bool IsFastZooming;   // |dAGL/dt| > 40 m/s
        public bool IsCameraStatic;  // 位移<0.25m 且转角<0.5°
        public float PitchDeg;

        // 地面视锥梯形（安全外扩 [-4m, +32m] 高程 + 身后缓冲）
        public bool HasGroundFrustum;
        public Vector2 QuadMinXZ;
        public Vector2 QuadMaxXZ;
        public Vector2 QuadC0, QuadC1, QuadC2, QuadC3; // 顺/逆时针 4 角

        // 子系统开关/参数
        public float GrassDensityScale;      // 1.0 -> 0.0 (42~72m 平滑退场)
        public bool GrassDisabled;           // AGL >= 72m
        public bool AquaticDisabled;         // AGL >= 60m
        public bool TrampleSuspended;        // AGL >= 55m
        public int WaterComputeTier;         // 0=60Hz, 1=30Hz, 2=休眠/停Compute
        public bool WaterOpaqueCopyEnabled;  // T2+ 或高空关闭
        public bool HideMinorProps;          // AGL >= 65m 隐藏灌木/碎石/故事摆件
        public bool UseTreeImpostor;         // AGL >= 85m 切远树交叉面片代理
        public bool HideAllTrees;            // AGL >= 180m 交地表冠层遮罩
        public bool HideAllEcoProps;         // AGL >= 260m 穿云全关
        public float ShadowDistanceOverride; // T0:100m, T1:135m, T2+:0m(关闭实时阴影)
        public int DynamicLod0Cheb;          // T0:2, T1:1, T2+:0(全LOD2)
        public bool DisableSkybox;           // topRay.y < -0.02
        public bool HideFarRing;             // pitch>=68 && AGL<95 满屏被 Chunk 填满
        public float AdaptiveBudgetScale;    // 30 帧滑动平均帧率油门阀 [0.65, 1.0]

        // 平滑过渡权重与连续曲率参数（零瞬切）
        public float AquaticFade01;        // 1=显示 -> 0=淡出
        public float MinorPropFade01;      // 1=显示 -> 0=淡出
        public float TreeImpostorBlend01;  // 0=纯3D树, (0..1)=3D与远树互补交叉溶解, 1=纯远树
        public float TreeFinalFade01;      // 1=显示 -> 0=终隐融地
        public float MajorPropFade01;      // 1=显示 -> 0=淡出（巨岩/陡坎/山岩）
        public float WaterFarBlend01;      // 0=全精水面 -> 1=远景柔和水面
        public float AmbientFxFade01;      // 1=满量 -> 0=隐没（低空光尘/飘叶）
        public float CurvatureWeight01;    // 0=平面 -> 1=贴合星球球面曲率
        public float GroundToGlobeBlend01; // 0=纯地面 -> 1=纯3D星球
        public Vector3 CurvatureAnchorWS;  // 球面切点锚点（焦点位置）

        /// <summary>
        /// 2D 凸梯形与世界 XZ 轴对齐包围盒（Chunk/瓦片）精确相交判定（零 GC，AABB 快速拒接 + SAT 分离轴）。
        /// 未构建有效地面视锥时安全返回 true。
        /// </summary>
        public bool IntersectsAabbXZ(float minX, float minZ, float maxX, float maxZ)
        {
            if (!HasGroundFrustum)
            {
                return true;
            }
            if (maxX < QuadMinXZ.x || minX > QuadMaxXZ.x || maxZ < QuadMinXZ.y || minZ > QuadMaxXZ.y)
            {
                return false;
            }

            float twiceArea = Cross2(QuadC1 - QuadC0, QuadC2 - QuadC0) + Cross2(QuadC2 - QuadC0, QuadC3 - QuadC0);
            if (Mathf.Abs(twiceArea) < 1e-4f)
            {
                return true;
            }
            float sign = twiceArea > 0f ? 1f : -1f;

            if (IsSeparatedByEdge(QuadC0, QuadC1, sign, minX, minZ, maxX, maxZ)) return false;
            if (IsSeparatedByEdge(QuadC1, QuadC2, sign, minX, minZ, maxX, maxZ)) return false;
            if (IsSeparatedByEdge(QuadC2, QuadC3, sign, minX, minZ, maxX, maxZ)) return false;
            if (IsSeparatedByEdge(QuadC3, QuadC0, sign, minX, minZ, maxX, maxZ)) return false;
            return true;
        }

        /// <summary>
        /// 2D 点是否位于地面视锥梯形内（支持外扩安全边距 <paramref name="padM"/>）。
        /// 未构建有效地面视锥时安全返回 true。
        /// </summary>
        public bool ContainsXZ(float x, float z, float padM = 0f)
        {
            if (!HasGroundFrustum)
            {
                return true;
            }
            if (x < QuadMinXZ.x - padM || x > QuadMaxXZ.x + padM || z < QuadMinXZ.y - padM || z > QuadMaxXZ.y + padM)
            {
                return false;
            }

            float twiceArea = Cross2(QuadC1 - QuadC0, QuadC2 - QuadC0) + Cross2(QuadC2 - QuadC0, QuadC3 - QuadC0);
            if (Mathf.Abs(twiceArea) < 1e-4f)
            {
                return true;
            }
            float sign = twiceArea > 0f ? 1f : -1f;

            if (!IsInsideEdge(QuadC0, QuadC1, sign, x, z, padM)) return false;
            if (!IsInsideEdge(QuadC1, QuadC2, sign, x, z, padM)) return false;
            if (!IsInsideEdge(QuadC2, QuadC3, sign, x, z, padM)) return false;
            if (!IsInsideEdge(QuadC3, QuadC0, sign, x, z, padM)) return false;
            return true;
        }

        public static bool IntersectsRect(in TerrainV6ZoomLodSnapshot snapshot, float minX, float minZ, float maxX, float maxZ)
        {
            return snapshot.IntersectsAabbXZ(minX, minZ, maxX, maxZ);
        }

        public static bool Contains(in TerrainV6ZoomLodSnapshot snapshot, float x, float z, float padM = 0f)
        {
            return snapshot.ContainsXZ(x, z, padM);
        }

        private static float Cross2(Vector2 a, Vector2 b) => a.x * b.y - a.y * b.x;

        private static bool IsSeparatedByEdge(
            Vector2 a,
            Vector2 b,
            float windingSign,
            float minX,
            float minZ,
            float maxX,
            float maxZ)
        {
            float ex = b.x - a.x;
            float ez = b.y - a.y;
            if (ex * ex + ez * ez < 1e-8f)
            {
                return false;
            }
            // CCW (windingSign > 0) 外法线 = (ez, -ex)；CW (windingSign < 0) 外法线 = (-ez, ex)
            float nx = ez * windingSign;
            float nz = -ex * windingSign;
            float px = nx >= 0f ? minX : maxX;
            float pz = nz >= 0f ? minZ : maxZ;
            return (px - a.x) * nx + (pz - a.y) * nz > 0f;
        }

        private static bool IsInsideEdge(
            Vector2 a,
            Vector2 b,
            float windingSign,
            float x,
            float z,
            float padM)
        {
            float ex = b.x - a.x;
            float ez = b.y - a.y;
            float lenSq = ex * ex + ez * ez;
            if (lenSq < 1e-8f)
            {
                return true;
            }
            float invLen = 1f / Mathf.Sqrt(lenSq);
            float nx = ez * windingSign * invLen;
            float nz = -ex * windingSign * invLen;
            return (x - a.x) * nx + (z - a.y) * nz <= padM;
        }
    }

    /// <summary>
    /// 全尺度缩放快照静态发布总线（跨 Main 与 HotFix 零循环依赖通信）。
    /// </summary>
    public static class TerrainV6ZoomLodBus
    {
        public static TerrainV6ZoomLodSnapshot Current;
        public static int LastUpdatedFrame;

        public static void Reset()
        {
            Current = default;
            LastUpdatedFrame = 0;
        }

#if UNITY_EDITOR
        [UnityEditor.InitializeOnLoadMethod]
        private static void RegisterEditorCleanup()
        {
            UnityEditor.AssemblyReloadEvents.beforeAssemblyReload -= HandleBeforeAssemblyReload;
            UnityEditor.AssemblyReloadEvents.beforeAssemblyReload += HandleBeforeAssemblyReload;
        }

        private static void HandleBeforeAssemblyReload()
        {
            Reset();
        }
#endif
    }
}
