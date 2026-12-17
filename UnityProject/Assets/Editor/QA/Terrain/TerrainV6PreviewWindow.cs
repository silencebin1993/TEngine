using BinGames.Sim.TerrainGenV6;
using GameLogic.Terrain;
using UnityEditor;
using UnityEngine;

namespace BinGames.Editor.QA.Terrain
{
    /// <summary>
    /// GenV6 同源白盒与语义热力图预览窗（独立目录 Assets/Editor/QA/Terrain/）。
    /// 直接调用 Main/Sim 的 TerrainV6Kernel，终结 TerrainLab 与正式战役双轨割裂。
    /// </summary>
    public sealed class TerrainV6PreviewWindow : EditorWindow
    {
        private enum PreviewLayer
        {
            Terrain = 0,
            Biome = 1,
            HeightTier = 2,
            EdgeMask = 3,
            TacticalFlags = 4,
            NavPassability = 5,
        }

        private string _planetId = "earth";
        private int _seed = 12345;
        private int _centerChunkX;
        private int _centerChunkY;
        private bool _activateWhiteTide;
        private PreviewLayer _layer = PreviewLayer.Terrain;
        private Texture2D _previewTex;
        private string _summaryLine = string.Empty;

        [MenuItem("QA/Terrain/GenV6 语义热力图预览窗", false, 311)]
        public static void Open()
        {
            GetWindow<TerrainV6PreviewWindow>("GenV6 地形同源预览");
        }

        private void OnDisable()
        {
            if (_previewTex != null)
            {
                DestroyImmediate(_previewTex);
                _previewTex = null;
            }
        }

        private void OnGUI()
        {
            EditorGUILayout.LabelField("GenV6 同源生成与语义调试", EditorStyles.boldLabel);
            _planetId = EditorGUILayout.TextField("Planet ID (earth / vulcan_forge)", _planetId);
            _seed = EditorGUILayout.IntField("World Seed", _seed);
            _centerChunkX = EditorGUILayout.IntField("Center Chunk X", _centerChunkX);
            _centerChunkY = EditorGUILayout.IntField("Center Chunk Y", _centerChunkY);
            _activateWhiteTide = EditorGUILayout.Toggle("Simulate Act3 White Tide", _activateWhiteTide);
            _layer = (PreviewLayer)EditorGUILayout.EnumPopup("Semantic Layer", _layer);

            if (GUILayout.Button("生成并刷新 4x4 Chunk 预览 (128x128m)") || _previewTex == null)
            {
                RebuildPreview();
            }

            if (!string.IsNullOrEmpty(_summaryLine))
            {
                EditorGUILayout.HelpBox(_summaryLine, MessageType.Info);
            }

            if (_previewTex != null)
            {
                Rect rect = GUILayoutUtility.GetRect(256, 256, GUILayout.ExpandWidth(false), GUILayout.ExpandHeight(false));
                EditorGUI.DrawPreviewTexture(rect, _previewTex, null, ScaleMode.ScaleToFit);
            }
        }

        private void RebuildPreview()
        {
            const int span = 4; // 4x4 chunks = 128x128
            const int px = span * TerrainV6Const.ChunkSize;
            if (_previewTex == null)
            {
                _previewTex = new Texture2D(px, px, TextureFormat.RGBA32, false) { filterMode = FilterMode.Point };
            }

            CompiledPlanetGenData data = TerrainV6Config.LoadOrBuildDefault(_planetId, unchecked((uint)_seed));
            using var src = new TerrainV6GridSource(data);
            if (_activateWhiteTide && src.Plan.TryGetWhiteTideReserve(out int wtX, out int wtY, out int r))
            {
                src.Plan.SetWhiteTideActive(true, wtX, wtY, r);
                src.ClearChunkCache();
            }

            var colors = new Color32[px * px];
            for (int cy = 0; cy < span; cy++)
            {
                for (int cx = 0; cx < span; cx++)
                {
                    int wcx = _centerChunkX - span / 2 + cx;
                    int wcy = _centerChunkY - span / 2 + cy;
                    TerrainV6GridSource.ChunkData chunk = src.GetOrGenerateChunk(wcx, wcy);
                    for (int ly = 0; ly < TerrainV6Const.ChunkSize; ly++)
                    {
                        for (int lx = 0; lx < TerrainV6Const.ChunkSize; lx++)
                        {
                            int sIdx = ly * TerrainV6Const.ChunkSize + lx;
                            int pIdx = (cy * TerrainV6Const.ChunkSize + ly) * px + (cx * TerrainV6Const.ChunkSize + lx);
                            colors[pIdx] = ColorForCell(chunk.Terrain[sIdx], chunk.Semantic[sIdx]);
                        }
                    }
                }
            }
            _previewTex.SetPixels32(colors);
            _previewTex.Apply(false, false);

            MacroPlanSummary s = src.Plan.Summary;
            _summaryLine = $"Planet={_planetId} | Zones={s.ZoneCount} | Landmarks={s.LandmarkCount} | Buckets={s.BucketCount} | Macro={s.ElapsedMs:F2}ms | L1={s.L1CarveCount} L2={s.L2RerollCount} L3={s.L3FallbackCount}";
        }

        private Color32 ColorForCell(byte code, ChunkSemanticCell sem)
        {
            switch (_layer)
            {
                case PreviewLayer.Biome:
                    return new Color32((byte)(40 + (sem.BiomeId * 37) % 200), (byte)(70 + (sem.BiomeId * 67) % 160), (byte)(90 + (sem.BiomeId * 97) % 150), 255);
                case PreviewLayer.HeightTier:
                {
                    int t = (sem.HeightTierAndRelief >> 5) & 0x7;
                    byte v = (byte)Mathf.Clamp(t * 50, 0, 255);
                    return new Color32(v, v, v, 255);
                }
                case PreviewLayer.EdgeMask:
                {
                    byte e = (byte)((sem.EdgeMask >> 4) * 17);
                    return new Color32(e, (byte)((sem.EdgeMask & 0x0F) * 17), 40, 255);
                }
                case PreviewLayer.TacticalFlags:
                    return new Color32(
                        (byte)((sem.TacticalFlags & TacticalFlagBits.MainCorridor) != 0 ? 230 : 30),
                        (byte)((sem.TacticalFlags & TacticalFlagBits.ArenaFloor) != 0 ? 220 : 30),
                        (byte)((sem.TacticalFlags & TacticalFlagBits.CoverEdge) != 0 ? 230 : 40),
                        255);
                case PreviewLayer.NavPassability:
                    if (code == TerrainCodeV6.Cliff) return new Color32(45, 40, 38, 255);
                    if (code == TerrainCodeV6.LowCliff || code == TerrainCodeV6.CoverWall) return new Color32(210, 140, 40, 255);
                    if (code == TerrainCodeV6.DeepWater) return new Color32(20, 50, 110, 255);
                    if (code == TerrainCodeV6.Water) return new Color32(60, 120, 190, 255);
                    return new Color32(100, 165, 110, 255);
                default:
                    return ColorForTerrainCode(code);
            }
        }

        private static Color32 ColorForTerrainCode(byte code)
        {
            switch (code)
            {
                case TerrainCodeV6.Water: return new Color32(60, 120, 180, 255);
                case TerrainCodeV6.DeepWater: return new Color32(29, 74, 120, 255);
                case TerrainCodeV6.Coast: return new Color32(138, 131, 107, 255);
                case TerrainCodeV6.AcidMarsh: return new Color32(110, 142, 46, 255);
                case TerrainCodeV6.Oil: return new Color32(46, 42, 54, 255);
                case TerrainCodeV6.OreMetal: return new Color32(154, 111, 74, 255);
                case TerrainCodeV6.OreRare: return new Color32(138, 90, 168, 255);
                case TerrainCodeV6.Ruin: return new Color32(122, 122, 114, 255);
                case TerrainCodeV6.Cliff: return new Color32(58, 52, 48, 255);
                case TerrainCodeV6.LowCliff: return new Color32(86, 77, 69, 255);
                case TerrainCodeV6.Ramp: return new Color32(139, 129, 117, 255);
                case TerrainCodeV6.Road: return new Color32(95, 99, 104, 255);
                case TerrainCodeV6.CoverWall: return new Color32(104, 110, 120, 255);
                default: return new Color32(110, 127, 90, 255);
            }
        }
    }
}
