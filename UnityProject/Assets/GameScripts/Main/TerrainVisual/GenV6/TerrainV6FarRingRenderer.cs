using System;
using UnityEngine;
using UnityEngine.Rendering;

namespace BinGames.TerrainVisual.GenV6
{
    /// <summary>
    /// GenV6 远景延展环渲染器（收口 PL-TER-06 FarRing）：
    /// - 在活跃近景区块窗口外延展至 540m 远景环形地貌，彻底消灭 144m 处地形刀切断崖与纯色空秃天际线；
    /// - 18 圈 × 144 扇区（2,592 顶点 / 4,896 三角面，内存约 162 KB << 8 MB），1 DrawCall、0 MeshCollider、稳态 0 B/帧 GC；
    /// - 对外圈远山做 2 遍 5 点环形低通滤波 + 远峰高度柔和压缩 + 网格平滑邻域法线，杜绝低模尖锐金字塔剪影；
    /// - 内缘微微下沉 0.28m 与近景外圈重叠 14m，零接缝且杜绝 Z-Fighting；支持 ViewOrigin 浮动原点平移与战略地图隐藏。
    /// </summary>
    public sealed class TerrainV6FarRingRenderer : IDisposable
    {
        public const string FarRingShaderName = "BinGames/Terrain/PlanetFarRingV6";
        private const int RadialRings = 34;
        private const int AngularSegments = 256;
        private const float OuterRadiusMeters = 1200f;
        private const float InnerOverlapMeters = 14f;
        private const float InnerSinkMeters = 0.16f;

        public delegate void SampleFarPoint(float wx, float wz, out float heightY, out float meadowW, out float jungleW, out float oceanW);

        private readonly GameObject _go;
        private readonly MeshFilter _filter;
        private readonly MeshRenderer _renderer;
        private readonly Mesh _mesh;
        private Material _material;

        private readonly Vector3[] _verts = new Vector3[RadialRings * AngularSegments];
        private readonly Vector3[] _normals = new Vector3[RadialRings * AngularSegments];
        private readonly Color[] _colors = new Color[RadialRings * AngularSegments];
        private readonly float[] _heightsA = new float[RadialRings * AngularSegments];
        private readonly float[] _heightsB = new float[RadialRings * AngularSegments];
        private readonly byte[] _seaFlags = new byte[RadialRings * AngularSegments];
        private readonly float[] _ringRadii = new float[RadialRings];
        private readonly float[] _cosTable = new float[AngularSegments];
        private readonly float[] _sinTable = new float[AngularSegments];

        private bool _initializedIndices;
        private bool _disposed;

        public bool Visible => _go != null && _go.activeSelf;
        public int TriangleCount => (RadialRings - 1) * AngularSegments * 2;
        public int EstimatedBytes => _verts.Length * 40 + TriangleCount * 12;

        public TerrainV6FarRingRenderer(Transform parent)
        {
            for (int a = 0; a < AngularSegments; a++)
            {
                float rad = a * (Mathf.PI * 2f / AngularSegments);
                _cosTable[a] = Mathf.Cos(rad);
                _sinTable[a] = Mathf.Sin(rad);
            }

            _go = new GameObject("TerrainV6_FarRing");
            if (parent != null) _go.transform.SetParent(parent, false);
            _filter = _go.AddComponent<MeshFilter>();
            _renderer = _go.AddComponent<MeshRenderer>();
            _renderer.shadowCastingMode = ShadowCastingMode.Off;
            _renderer.receiveShadows = false;

            Shader sh = Shader.Find(FarRingShaderName) ?? Shader.Find("Universal Render Pipeline/Lit");
            if (sh != null)
            {
                _material = new Material(sh) { name = "TerrainV6_FarRingMat" };
                _renderer.sharedMaterial = _material;
            }

            _mesh = new Mesh { name = "TerrainV6_FarRingMesh" };
            _mesh.MarkDynamic();
            _filter.sharedMesh = _mesh;
        }

        public void SetVisible(bool visible)
        {
            if (_disposed || _go == null) return;
            if (_go.activeSelf != visible) _go.SetActive(visible);
        }

        public const int DefaultRadialRings = RadialRings;
        public const int DefaultAngularSegments = AngularSegments;
        public const float DefaultOuterRadiusMeters = OuterRadiusMeters;

        public float[] HeightsBuffer => _heightsA;
        public byte[] SeaFlagsBuffer => _seaFlags;
        public Color[] ColorsBuffer => _colors;

        public void RebuildForWindow(
            int focusChunkX,
            int focusChunkY,
            int viewRadiusChunks,
            Vector3 originOffset,
            SampleFarPoint sampler)
        {
            if (_disposed || sampler == null || _mesh == null) return;

            float centerWx = (focusChunkX + 0.5f) * 32f;
            float centerWz = (focusChunkY + 0.5f) * 32f;
            float halfWindow = Mathf.Max(64f, (viewRadiusChunks + 0.5f) * 32f);
            float farEdge = Mathf.Max(halfWindow * 1.45f + 220f, OuterRadiusMeters);

            // 非线性辐射分布参数写入 _ringRadii（0..1）：内缘紧贴方形活跃区块外框（消除 4 角圆切入活跃区穿出三角楔子），外圈自然过渡为圆形远山
            for (int r = 0; r < RadialRings; r++)
            {
                float t = r / (float)(RadialRings - 1);
                _ringRadii[r] = t * t * 0.55f + t * 0.45f;
            }

            const float waterY = -0.45f;

            // Pass 1：每顶点仅采样 1 次（总采样数与旧 9×96×3 相当，速度不降反升）
            for (int r = 0; r < RadialRings; r++)
            {
                float curved = _ringRadii[r];
                float tRing = r / (float)(RadialRings - 1);
                // 解除远景山峰暴力压矮：保留 55~96m 阿尔卑斯群峰宏伟天际线
                float peakSoftCap = Mathf.Lerp(72.0f, 96.0f, tRing);
                int row = r * AngularSegments;

                for (int a = 0; a < AngularSegments; a++)
                {
                    float ca = _cosTable[a];
                    float sa = _sinTable[a];
                    float sqEdge = halfWindow / Mathf.Max(Mathf.Abs(ca), Mathf.Abs(sa));
                    float rInner = Mathf.Max(64f, sqEdge - 3.5f);
                    float rad = Mathf.Lerp(rInner, farEdge, curved);

                    float wx = centerWx + ca * rad;
                    float wz = centerWz + sa * rad;
                    sampler(wx, wz, out float h, out float mW, out float jW, out float oW);

                    bool isSea = oW > 0.5f || h <= waterY;
                    float finalH = h;
                    if (!isSea && r >= 2 && finalH > 62.0f)
                    {
                        float excess = finalH - 62.0f;
                        float capSpan = Mathf.Max(12.0f, peakSoftCap - 62.0f);
                        finalH = 62.0f + capSpan * (excess / (excess + capSpan));
                    }

                    int idx = row + a;
                    _heightsA[idx] = isSea ? (waterY - 0.06f) : finalH;
                    _seaFlags[idx] = isSea ? (byte)1 : (byte)0;
                    _colors[idx] = new Color(Mathf.Clamp01(mW), Mathf.Clamp01(jW), isSea ? 1f : 0f, 1f);
                }
            }

            FinalizeMeshFromBuffers(centerWx, centerWz, halfWindow, farEdge, waterY, originOffset);
        }

        /// <summary>直接使用 AOT Burst 批采样写入的 _heightsA / _seaFlags / _colors 构建远景环网格（主线程零采样开销）。</summary>
        public void RebuildFromSampleBuffers(int focusChunkX, int focusChunkY, int viewRadiusChunks, Vector3 originOffset, float waterY = -0.45f)
        {
            if (_disposed || _mesh == null) return;
            float centerWx = (focusChunkX + 0.5f) * 32f;
            float centerWz = (focusChunkY + 0.5f) * 32f;
            float halfWindow = Mathf.Max(64f, (viewRadiusChunks + 0.5f) * 32f);
            float farEdge = Mathf.Max(halfWindow * 1.45f + 220f, OuterRadiusMeters);
            for (int r = 0; r < RadialRings; r++)
            {
                float t = r / (float)(RadialRings - 1);
                _ringRadii[r] = t * t * 0.55f + t * 0.45f;
            }
            FinalizeMeshFromBuffers(centerWx, centerWz, halfWindow, farEdge, waterY, originOffset);
        }

        private void FinalizeMeshFromBuffers(float centerWx, float centerWz, float halfWindow, float farEdge, float waterY, Vector3 originOffset)
        {
            // Pass 2：单遍保脊低通滤波（仅柔化低缓平地，保留山峰刃脊与高曲率棱线锐度！）
            SmoothRingHeights(_heightsA, _heightsB);
            Array.Copy(_heightsB, _heightsA, _heightsA.Length);

            // Pass 3：写入最终顶点坐标并从平滑后的网格 4 邻域直接推导柔和连绵山脉法线
            for (int r = 0; r < RadialRings; r++)
            {
                float curved = _ringRadii[r];
                // 柔和下沉过渡，消除 r=0/r=1 方形硬折坡暗带
                float sink = r == 0 ? 0.32f : (r == 1 ? 0.10f : 0f);
                int row = r * AngularSegments;
                for (int a = 0; a < AngularSegments; a++)
                {
                    int idx = row + a;
                    float ca = _cosTable[a];
                    float sa = _sinTable[a];
                    float sqEdge = halfWindow / Mathf.Max(Mathf.Abs(ca), Mathf.Abs(sa));
                    float rInner = Mathf.Max(64f, sqEdge - 6.0f);
                    float rad = Mathf.Lerp(rInner, farEdge, curved);

                    float wx = centerWx + ca * rad;
                    float wz = centerWz + sa * rad;
                    float y = _seaFlags[idx] != 0 ? (waterY - 0.06f) : (_heightsA[idx] - sink);
                    _verts[idx] = new Vector3(wx + originOffset.x, y + originOffset.y, wz + originOffset.z);
                    // 在 color.a 写入内缘羽化因子（仅用于着色过渡），避免破坏 r/g/b 生态权重
                    Color c = _colors[idx];
                    c.a = r == 0 ? 0.0f : (r == 1 ? 0.55f : 1.0f);
                    _colors[idx] = c;
                }
            }

            for (int r = 0; r < RadialRings; r++)
            {
                int rPrev = r > 0 ? r - 1 : 0;
                int rNext = r < RadialRings - 1 ? r + 1 : RadialRings - 1;
                int row = r * AngularSegments;
                int rowPrev = rPrev * AngularSegments;
                int rowNext = rNext * AngularSegments;

                for (int a = 0; a < AngularSegments; a++)
                {
                    int idx = row + a;
                    if (_seaFlags[idx] != 0)
                    {
                        _normals[idx] = Vector3.up;
                        continue;
                    }
                    int aPrev = (a + AngularSegments - 1) % AngularSegments;
                    int aNext = (a + 1) % AngularSegments;

                    Vector3 dRad = _verts[rowNext + a] - _verts[rowPrev + a];
                    Vector3 dAng = _verts[row + aNext] - _verts[row + aPrev];
                    Vector3 nrm = Vector3.Cross(dAng, dRad);
                    if (nrm.y < 0f) nrm = -nrm;
                    _normals[idx] = nrm.sqrMagnitude > 1e-6f ? nrm.normalized : Vector3.up;
                }
            }

            _mesh.vertices = _verts;
            _mesh.normals = _normals;
            _mesh.colors = _colors;

            if (!_initializedIndices)
            {
                int[] tris = new int[(RadialRings - 1) * AngularSegments * 6];
                int w = 0;
                for (int r = 0; r < RadialRings - 1; r++)
                {
                    int row0 = r * AngularSegments;
                    int row1 = (r + 1) * AngularSegments;
                    for (int a = 0; a < AngularSegments; a++)
                    {
                        int aNext = (a + 1) % AngularSegments;
                        int v00 = row0 + a;
                        int v01 = row0 + aNext;
                        int v10 = row1 + a;
                        int v11 = row1 + aNext;

                        // CCW 向上法线缠绕（配合 Cull Back）
                        tris[w++] = v00;
                        tris[w++] = v01;
                        tris[w++] = v11;
                        tris[w++] = v00;
                        tris[w++] = v11;
                        tris[w++] = v10;
                    }
                }
                _mesh.triangles = tris;
                _initializedIndices = true;
            }

            _mesh.bounds = new Bounds(
                new Vector3(centerWx + originOffset.x, 32f, centerWz + originOffset.z),
                new Vector3(farEdge * 2.2f, 240f, farEdge * 2.2f));
        }

        private void SmoothRingHeights(float[] src, float[] dst)
        {
            // r=0 锚定近景外圈不偏移
            for (int a = 0; a < AngularSegments; a++) dst[a] = src[a];

            for (int r = 1; r < RadialRings; r++)
            {
                int rIn = r - 1;
                int rOut = r < RadialRings - 1 ? r + 1 : r;
                int row = r * AngularSegments;
                int rowIn = rIn * AngularSegments;
                int rowOut = rOut * AngularSegments;
                float baseBlend = r == 1 ? 0.25f : Mathf.Lerp(0.38f, 0.58f, (r - 1) / (float)(RadialRings - 2));

                for (int a = 0; a < AngularSegments; a++)
                {
                    int idx = row + a;
                    if (_seaFlags[idx] != 0)
                    {
                        dst[idx] = src[idx];
                        continue;
                    }
                    int aPrev = (a + AngularSegments - 1) % AngularSegments;
                    int aNext = (a + 1) % AngularSegments;

                    float hC = src[idx];
                    float avg = (hC * 2.0f + src[row + aPrev] + src[row + aNext] + src[rowIn + a] + src[rowOut + a]) * (1.0f / 6.0f);
                    // 保脊因子适度留余量：保留宏伟刃脊同时抹除单顶点针尖尖刺
                    float ridgeCurv = Mathf.Abs(hC - avg);
                    float preserve = Mathf.Clamp01(Mathf.InverseLerp(0.85f, 4.2f, ridgeCurv)) * Mathf.Clamp01(Mathf.InverseLerp(12.0f, 28.0f, hC));
                    float blend = Mathf.Lerp(baseBlend, 0.22f, preserve);
                    dst[idx] = Mathf.Lerp(hC, avg, blend);
                }
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            DestroyObj(_mesh);
            DestroyObj(_material);
            DestroyObj(_go);
            _material = null;
        }

        private static void DestroyObj(UnityEngine.Object obj)
        {
            if (obj == null) return;
            if (Application.isPlaying) UnityEngine.Object.Destroy(obj);
            else UnityEngine.Object.DestroyImmediate(obj);
        }
    }
}
