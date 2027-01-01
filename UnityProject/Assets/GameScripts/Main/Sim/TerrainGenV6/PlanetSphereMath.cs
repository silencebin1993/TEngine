using System.Runtime.CompilerServices;
using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

namespace BinGames.Sim.TerrainGenV6
{
    /// <summary>
    /// 真 3D 球面动态细分星球 AOT + Burst 球面数学内核（零托管 GC、1:1 真实米制双射、6 面等角 Spherified Cube）。
    /// 坐标系约定：
    /// - 球心 C = (coreX, -R, coreZ)，默认半径 R = 1600m（支持 800..3000m 调参）；
    /// - 北极球顶 u = (0, +1, 0) 精确落在主大陆核心 (coreX, 0, coreZ)，海拔 y = 0 贴合地表；
    /// - 6 面立方体基标架 (AxisN, AxisU, AxisV) 全部满足 cross(AxisV, AxisU) == AxisN，
    ///   保证 Unity 左手系下 (v00, v01, v11) / (v00, v11, v10) 缠绕法线严格朝向球外无背面剔除镂空。
    /// </summary>
    public static class PlanetSphereMath
    {
        public const float DefaultRadiusM = 1600.0f;
        public const float MinRadiusM = 200.0f;
        public const float MaxRadiusM = 10000.0f;
        public const int CubeFaceCount = 6;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float ClampRadius(float radiusM)
        {
            return math.isfinite(radiusM) && radiusM > 0.0f
                ? math.clamp(radiusM, MinRadiusM, MaxRadiusM)
                : DefaultRadiusM;
        }

        /// <summary>获取真 3D 星球球心世界坐标 C = (coreX, -R, coreZ)。</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float3 GetSphereCenter(float coreX, float coreZ, float radiusM)
        {
            return new float3(coreX, -radiusM, coreZ);
        }

        /// <summary>
        /// 1:1 真实米制方位等距投影（平面偏置 dx, dz -> 单位球面方向 u）：
        /// 切平面 1 米严格对应球面大圆弧长 1 米，(0, 0) 精确映射到北极球顶 (0, 1, 0)。
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float3 FlatToSphereDir(float dx, float dz, float radiusM)
        {
            float r = math.sqrt(dx * dx + dz * dz);
            if (r < 1e-6f)
            {
                return new float3(0.0f, 1.0f, 0.0f);
            }
            float theta = r / math.max(radiusM, 1.0f);
            math.sincos(theta, out float sinT, out float cosT);
            float invR = 1.0f / r;
            return new float3(dx * invR * sinT, cosT, dz * invR * sinT);
        }

        /// <summary>将平面世界坐标 (wx, y, wz) 精确映射到球面 3D 世界坐标（沿径向 u 抬高 y 米）。</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float3 FlatToSpherePos(float wx, float y, float wz, float coreX, float coreZ, float radiusM)
        {
            float3 u = FlatToSphereDir(wx - coreX, wz - coreZ, radiusM);
            return GetSphereCenter(coreX, coreZ, radiusM) + u * (radiusM + y);
        }

        /// <summary>将平面世界坐标 (wx, y, wz) 映射到球面 3D 世界坐标并同时返回单位球面方向 u。</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float3 FlatToSpherePos(
            float wx,
            float y,
            float wz,
            float coreX,
            float coreZ,
            float radiusM,
            out float3 sphereDir)
        {
            sphereDir = FlatToSphereDir(wx - coreX, wz - coreZ, radiusM);
            return GetSphereCenter(coreX, coreZ, radiusM) + sphereDir * (radiusM + y);
        }

        /// <summary>
        /// 精确逆投影（单位球面方向 u -> 切平面世界坐标 wx, wz 与极角 polarAngleRad [0..PI]）：
        /// 使用 atan2(horizLen, u.y) 避免 acos 在北极点附近的浮点精度丢失。
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void SphereDirToFlat(
            float3 u,
            float coreX,
            float coreZ,
            float radiusM,
            out float wx,
            out float wz,
            out float polarAngleRad)
        {
            float3 n = math.normalizesafe(u, new float3(0.0f, 1.0f, 0.0f));
            float horizLen = math.sqrt(n.x * n.x + n.z * n.z);
            polarAngleRad = math.atan2(horizLen, n.y);
            if (horizLen < 1e-7f)
            {
                wx = coreX;
                wz = coreZ;
                return;
            }
            float scale = (polarAngleRad * radiusM) / horizLen;
            wx = coreX + n.x * scale;
            wz = coreZ + n.z * scale;
        }

        /// <summary>由 3D 球面世界坐标反算切平面坐标、真实径向海拔、球面单位方向与极角。</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void SpherePosToFlat(
            float3 posWS,
            float coreX,
            float coreZ,
            float radiusM,
            out float wx,
            out float wz,
            out float elevationY,
            out float3 sphereDir,
            out float polarAngleRad)
        {
            float3 rel = posWS - GetSphereCenter(coreX, coreZ, radiusM);
            float dist = math.length(rel);
            elevationY = dist - radiusM;
            sphereDir = dist > 1e-5f ? (rel / dist) : new float3(0.0f, 1.0f, 0.0f);
            SphereDirToFlat(sphereDir, coreX, coreZ, radiusM, out wx, out wz, out polarAngleRad);
        }

        /// <summary>
        /// 最短弧四元数：将世界 +Y 轴对齐至球面单位法线 u（安全处理南极 u.y &lt; -0.9999f 奇异点）。
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static quaternion SphereUpRotation(float3 u)
        {
            float3 n = math.normalizesafe(u, new float3(0.0f, 1.0f, 0.0f));
            if (n.y > 0.999999f)
            {
                return quaternion.identity;
            }
            if (n.y < -0.9999f)
            {
                // 南极奇异点：绕 +X 旋转 180° 将 (0,1,0) 确定性翻至 (0,-1,0)
                return new quaternion(1.0f, 0.0f, 0.0f, 0.0f);
            }
            // cross((0,1,0), n) = (n.z, 0, -n.x), dot = n.y
            float4 q = new float4(n.z, 0.0f, -n.x, 1.0f + n.y);
            return new quaternion(math.normalize(q));
        }

        /// <summary>
        /// 获取 6 面立方体的正交基 (AxisN, AxisU, AxisV)，严格满足 cross(AxisV, AxisU) == AxisN：
        /// - 0: +Y (北极/主大陆顶面), 1: -Y (南极底面)
        /// - 2: +X (东), 3: -X (西), 4: +Z (北侧赤道), 5: -Z (南侧赤道)
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void GetCubeFaceBasis(int faceIdx, out float3 axisN, out float3 axisU, out float3 axisV)
        {
            switch (faceIdx)
            {
                case 0: // +Y (Playable Continent Top)
                    axisN = new float3(0.0f, 1.0f, 0.0f);
                    axisU = new float3(1.0f, 0.0f, 0.0f);
                    axisV = new float3(0.0f, 0.0f, 1.0f);
                    return;
                case 1: // -Y (Antipode Bottom)
                    axisN = new float3(0.0f, -1.0f, 0.0f);
                    axisU = new float3(1.0f, 0.0f, 0.0f);
                    axisV = new float3(0.0f, 0.0f, -1.0f);
                    return;
                case 2: // +X
                    axisN = new float3(1.0f, 0.0f, 0.0f);
                    axisU = new float3(0.0f, 0.0f, 1.0f);
                    axisV = new float3(0.0f, 1.0f, 0.0f);
                    return;
                case 3: // -X
                    axisN = new float3(-1.0f, 0.0f, 0.0f);
                    axisU = new float3(0.0f, 0.0f, -1.0f);
                    axisV = new float3(0.0f, 1.0f, 0.0f);
                    return;
                case 4: // +Z
                    axisN = new float3(0.0f, 0.0f, 1.0f);
                    axisU = new float3(-1.0f, 0.0f, 0.0f);
                    axisV = new float3(0.0f, 1.0f, 0.0f);
                    return;
                default: // 5: -Z
                    axisN = new float3(0.0f, 0.0f, -1.0f);
                    axisU = new float3(1.0f, 0.0f, 0.0f);
                    axisV = new float3(0.0f, 1.0f, 0.0f);
                    return;
            }
        }

        /// <summary>
        /// 6 面等角 Spherified Cube 映射（faceIdx ∈ [0..5], uv01 ∈ [0..1]² -> 单位球面方向）：
        /// 使用 tan(s * PI/4) 等角投影消除立方体角部面积拉伸，6 面接缝处逐比特严丝合缝。
        /// 允许 uv01 轻微越界（例如 [-0.1..1.1]）供边界 1 格法线差分 Halo 平滑跨面求导。
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float3 CubeFaceUvToSphereDir(int faceIdx, float2 uv01)
        {
            GetCubeFaceBasis(faceIdx, out float3 axisN, out float3 axisU, out float3 axisV);
            float sx = math.clamp(uv01.x * 2.0f - 1.0f, -1.45f, 1.45f);
            float sy = math.clamp(uv01.y * 2.0f - 1.0f, -1.45f, 1.45f);
            const float quarterPi = 0.7853981633974483f;
            float tx = math.tan(sx * quarterPi);
            float ty = math.tan(sy * quarterPi);
            return math.normalize(axisN + axisU * tx + axisV * ty);
        }

        /// <summary>
        /// 计算球面上某单位方向处的右手正交切线标架 (tangent, bitangent)，满足 cross(bitangent, tangent) == n。
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void GetSphereTangentFrame(float3 sphereDir, out float3 tangent, out float3 bitangent)
        {
            float3 n = math.normalizesafe(sphereDir, new float3(0.0f, 1.0f, 0.0f));
            float3 refAxis = math.abs(n.z) < 0.99f
                ? new float3(0.0f, 0.0f, 1.0f)
                : new float3(1.0f, 0.0f, 0.0f);
            tangent = math.normalize(math.cross(refAxis, n));
            bitangent = math.normalize(math.cross(n, tangent));
        }

        /// <summary>解包与 TerrainPropPackV6.PackSmallest3 逐比特互逆的 smallest-3 旋转四元数。</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static quaternion UnpackSmallest3(uint packed)
        {
            const float halfSqrt2 = 0.7071067811865475f;
            const float inv1023 = 1.0f / 1023.0f;

            uint maxIdx = (packed >> 30) & 3u;
            float a = (((packed >> 20) & 1023u) * inv1023 * 2.0f - 1.0f) * halfSqrt2;
            float b = (((packed >> 10) & 1023u) * inv1023 * 2.0f - 1.0f) * halfSqrt2;
            float c = ((packed & 1023u) * inv1023 * 2.0f - 1.0f) * halfSqrt2;
            float m = math.sqrt(math.max(0.0f, 1.0f - (a * a + b * b + c * c)));

            float4 v;
            if (maxIdx == 0u) v = new float4(m, a, b, c);
            else if (maxIdx == 1u) v = new float4(a, m, b, c);
            else if (maxIdx == 2u) v = new float4(a, b, m, c);
            else v = new float4(a, b, c, m);
            return new quaternion(math.normalizesafe(v, new float4(0.0f, 0.0f, 0.0f, 1.0f)));
        }

        /// <summary>将单个平面 TerrainPropInstance 精确投影到真 3D 球面（位置沿 u 抬高、姿态左乘 SphereUpRotation）。</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static TerrainPropInstance ProjectPropInstanceToSphere(
            in TerrainPropInstance src,
            float coreX,
            float coreZ,
            float radiusM,
            float3 originOffset)
        {
            TerrainPropInstance dst = src;
            float3 trueFlat = src.PositionWS - originOffset;
            float3 spherePos = FlatToSpherePos(trueFlat.x, trueFlat.y, trueFlat.z, coreX, coreZ, radiusM, out float3 u);
            dst.PositionWS = spherePos + originOffset;

            quaternion qLocal = UnpackSmallest3(src.RotQuatPacked);
            quaternion qUp = SphereUpRotation(u);
            quaternion qFinal = math.normalize(math.mul(qUp, qLocal));
            dst.RotQuatPacked = TerrainPropPackV6.PackSmallest3(qFinal);
            return dst;
        }
    }

    /// <summary>
    /// Burst 并行作业：将平面坐标系下的 TerrainPropInstance 数组原地精确投影到真 3D 球面
    /// （位置沿球面径向 u 抬高、smallest-3 旋转四元数左乘 SphereUpRotation(u) 重打包，支持 ViewOrigin 偏移补偿）。
    /// </summary>
    [BurstCompile(CompileSynchronously = true)]
    public struct JobProjectPropInstancesToSphere : IJobParallelFor
    {
        public float CoreX;
        public float CoreZ;
        public float RadiusM;
        public float3 OriginOffset;
        public NativeArray<TerrainPropInstance> Instances;

        public void Execute(int index)
        {
            TerrainPropInstance src = Instances[index];
            Instances[index] = PlanetSphereMath.ProjectPropInstanceToSphere(in src, CoreX, CoreZ, RadiusM, OriginOffset);
        }
    }
}
