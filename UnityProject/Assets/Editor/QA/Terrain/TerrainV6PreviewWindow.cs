using BinGames.Sim.TerrainGenV6;
using BinGames.TerrainVisual.GenV6;
using GameLogic.Terrain;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;

namespace BinGames.Editor.QA.Terrain
{
    /// <summary>
    /// GenV6 同源白盒热力图与 3D 实时场景预览窗（独立目录 Assets/Editor/QA/Terrain/）。
    /// 直接调用 Main/Sim 的 TerrainV6Kernel 与 URP PlanetGroundV6/PlanetWaterV6，支持一键在 Scene 视图实时漫游。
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
        private int _sceneRadiusChunks = 3;
        private float _timeOfDay01 = 0.35f;
        private bool _useFormalArtPack = true;
        private bool _activateWhiteTide;
        private PreviewLayer _layer = PreviewLayer.Terrain;
        private Texture2D _previewTex;
        private string _summaryLine = string.Empty;

        private GameObject _scenePreviewRoot;
        private TerrainV6WorldPresenter _scenePresenter;
        private bool _hookedRender;

        [MenuItem("QA/Terrain/GenV6 语义热力图预览窗", false, 311)]
        public static void Open()
        {
            GetWindow<TerrainV6PreviewWindow>("GenV6 地形同源预览");
        }

        private void OnDisable()
        {
            ClearScenePreview();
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
            _layer = (PreviewLayer)EditorGUILayout.EnumPopup("2D Heatmap Layer", _layer);

            if (GUILayout.Button("生成并刷新 4x4 Chunk 2D 语义热力图 (128x128m)") || _previewTex == null)
            {
                RebuildPreview();
            }

            EditorGUILayout.Space(8);
            EditorGUILayout.LabelField("3D URP 实时场景预览 (PlanetGroundV6 + PlanetWaterV6 + 3-LOD)", EditorStyles.boldLabel);
            _useFormalArtPack = EditorGUILayout.Toggle("使用正式高清美术总包 (earth)", _useFormalArtPack);
            _sceneRadiusChunks = EditorGUILayout.IntSlider("Scene Radius (Chunks)", _sceneRadiusChunks, 1, 6);
            _timeOfDay01 = EditorGUILayout.Slider("Time Of Day (0..1)", _timeOfDay01, 0f, 1f);

            EditorGUILayout.BeginHorizontal();
            if (GUILayout.Button("在 Scene 中生成 / 刷新 3D 地形"))
            {
                RebuildScenePreview();
            }
            if (GUILayout.Button("清理 3D 预览"))
            {
                ClearScenePreview();
            }
            EditorGUILayout.EndHorizontal();

            EditorGUILayout.BeginHorizontal();
            if (GUILayout.Button("打开 TerrainLab 自由验收场景"))
            {
                if (EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo())
                {
                    EditorSceneManager.OpenScene("Assets/GameRes/Raw/TerrainLab/Scenes/TerrainLab.unity", OpenSceneMode.Single);
                }
            }
            if (GUILayout.Button("定位荒漠废墟镇"))
            {
                FocusTownInPreview(0);
            }
            if (GUILayout.Button("定位丛林废墟镇"))
            {
                FocusTownInPreview(1);
            }
            EditorGUILayout.EndHorizontal();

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

        private void RebuildScenePreview()
        {
            ClearScenePreview();
            _scenePreviewRoot = new GameObject($"_TerrainV6ScenePreview_{_planetId}_{_seed}");
            PlanetRuntimeContext ctx = PlanetRuntimeRegistry.GetOrCreate(_planetId, unchecked((uint)_seed));
            if (_activateWhiteTide)
            {
                ctx.ActivateWhiteTideBeachhead();
            }

            if (_useFormalArtPack && string.Equals(_planetId, "earth", System.StringComparison.OrdinalIgnoreCase))
            {
                PlanetArtPack pack = AssetDatabase.LoadAssetAtPath<PlanetArtPack>(
                    BinGames.Editor.TerrainVisual.TerrainEarthArtPackBuilder.ArtPackPath);
                if (pack != null)
                {
                    ctx.BindVisualTheme(new TerrainVisualThemeResolver(_planetId, pack, TerrainVisualMode.Formal));
                }
                else
                {
                    ctx.BindVisualTheme(new TerrainVisualThemeResolver(_planetId, null, TerrainVisualMode.Whitebox));
                }
            }
            else
            {
                ctx.BindVisualTheme(new TerrainVisualThemeResolver(_planetId, null, TerrainVisualMode.Whitebox));
            }

            _scenePresenter = new TerrainV6WorldPresenter(ctx, _scenePreviewRoot.transform, 256);
            Vector3 focusPos = new Vector3(_centerChunkX * 32f + 16f, 0f, _centerChunkY * 32f + 16f);
            _scenePresenter.SyncWindow(focusPos, _sceneRadiusChunks, _timeOfDay01, 0.016f, buildAllImmediate: true);
            if (!_hookedRender)
            {
                RenderPipelineManager.beginCameraRendering += OnBeginCameraRendering;
                _hookedRender = true;
            }
            SceneView.RepaintAll();
            _summaryLine = $"3D Scene Preview Active: Planet={_planetId}, Mode={(_useFormalArtPack && _planetId == "earth" ? "Formal" : "Whitebox")}, Chunks={_scenePresenter.Renderer.ActiveChunkCount}, Buckets={_scenePresenter.Renderer.ActiveBucketCount}, Shader={_scenePresenter.Renderer.ActiveGroundMaterial?.shader?.name}";
        }

        private void FocusTownInPreview(int townId)
        {
            if (_scenePresenter == null)
            {
                RebuildScenePreview();
            }
            if (_scenePresenter == null) return;

            Vector3 targetPos = townId == 0 ? new Vector3(68f, 0f, 12f) : new Vector3(-24f, 0f, 76f);
            var lms = _scenePresenter.Context.Source.Plan.Landmarks;
            if (lms.IsCreated)
            {
                for (int i = 0; i < lms.Length; i++)
                {
                    if (lms[i].Category == LandmarkCategoryV6.RuinTownCenter && lms[i].ParentTownId == townId)
                    {
                        targetPos = new Vector3(lms[i].OriginX, 0f, lms[i].OriginY);
                        break;
                    }
                }
            }

            _centerChunkX = TerrainV6Math.FloorDiv(Mathf.FloorToInt(targetPos.x), TerrainV6Const.ChunkSize);
            _centerChunkY = TerrainV6Math.FloorDiv(Mathf.FloorToInt(targetPos.z), TerrainV6Const.ChunkSize);
            _scenePresenter.SyncWindow(targetPos, _sceneRadiusChunks, _timeOfDay01, 0.016f, buildAllImmediate: true);
            if (SceneView.lastActiveSceneView != null)
            {
                SceneView.lastActiveSceneView.LookAt(targetPos, Quaternion.Euler(38f, 42f, 0f), 48f);
                SceneView.lastActiveSceneView.Repaint();
            }
            SceneView.RepaintAll();
        }

        private void OnBeginCameraRendering(ScriptableRenderContext context, Camera cam)
        {
            if (_scenePresenter != null)
            {
                _scenePresenter.Renderer.SubmitAllIndirectBuckets(cam);
            }
        }

        private void ClearScenePreview()
        {
            if (_hookedRender)
            {
                RenderPipelineManager.beginCameraRendering -= OnBeginCameraRendering;
                _hookedRender = false;
            }
            _scenePresenter?.Dispose();
            _scenePresenter = null;
            if (_scenePreviewRoot != null)
            {
                DestroyImmediate(_scenePreviewRoot);
                _scenePreviewRoot = null;
            }
        }

        private void RebuildPreview()
        {
            const int span = 4;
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
