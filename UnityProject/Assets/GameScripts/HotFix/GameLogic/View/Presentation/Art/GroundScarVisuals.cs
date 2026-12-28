using System.Collections.Generic;
using BinGames.Presentation;
using BinGames.Sim;
using BinGames.Sim.Combat;
using GameLogic.Campaign;
using GameLogic.Campaign.Emergence;
using UnityEngine;

namespace GameLogic.View.Presentation.Art
{
    /// <summary>
    /// 纯表现层战痕地面贴图渲染器（PL-ART-01）：不改动 WorldTerrainOverlay.cs。
    /// 仅在 GroundMarkService.Revision 或贴图版本变化时同步一次，无变化时零 GC 早退。
    /// 所有 Quad 挂在 [PresentationRoot]/[GroundScars] 下，无碰撞体不挡射线。
    /// </summary>
    public static class GroundScarVisuals
    {
        public const string RootName = "[GroundScars]";
        public const float HeightY = 0.045f;

        private static readonly int BaseMapId = Shader.PropertyToID("_BaseMap");
        private static readonly int MainTexId = Shader.PropertyToID("_MainTex");
        private static readonly int ScarSeedId = Shader.PropertyToID("_ScarSeed");

        private static GameObject _root;
        private static Material _sharedMaterial;
        private static MaterialPropertyBlock _mpb;
        private static readonly List<MeshRenderer> Pool = new List<MeshRenderer>(16);

        public static int ActiveCount { get; private set; }
        public static Transform Root => _root != null ? _root.transform : null;

        public static string ScarKindOf(int kind)
        {
            switch (kind)
            {
                case EmgGroundMarkConst.KindGlazed:
                    return "glazed";
                case EmgGroundMarkConst.KindFrozen:
                    return "frozen";
                case EmgGroundMarkConst.KindPit:
                    return "meltpit";
                default:
                    return null;
            }
        }

        public static void SyncFromCampaign()
        {
            GroundMarkRecord[] marks = CampaignSession.Current?.World?.GroundMarks;
            SyncRecords(marks);
        }

        public static void SyncRecords(IReadOnlyList<GroundMarkRecord> records)
        {
            if (records == null || records.Count == 0 || !PresentationArt.IsEnabled)
            {
                DeactivateAll();
                return;
            }

            int used = 0;
            for (int i = 0; i < records.Count; i++)
            {
                GroundMarkRecord r = records[i];
                if (r == null)
                {
                    continue;
                }

                string scarKind = ScarKindOf(r.Kind);
                if (scarKind == null)
                {
                    continue;
                }

                Texture2D tex = PresentationArt.TryGetGroundScarTexture(scarKind);
                if (tex == null)
                {
                    // 贴图尚在异步加载中；加载完成后 GroundScarTextureVersion 递增会触发下次同步。
                    continue;
                }

                EnsureRootAndMaterial();
                MeshRenderer renderer = AcquireSlot(used);
                used++;

                Transform t = renderer.transform;
                t.position = ViewOrigin.ToView(new Vector3(r.X, HeightY, r.Y));
                float deterministicYaw = Mathf.Repeat(Mathf.Abs(r.X * 37.13f + r.Y * 73.71f + r.Kind * 59.3f), 360f);
                t.rotation = Quaternion.Euler(90f, deterministicYaw, 0f);
                // 软羽化外沿从 0.46→0.92 淡出，适度放大绘制尺寸以保持核心可视直径与 r.Radius*2 一致
                float diameter = Mathf.Max(0.2f, r.Radius * 2.45f);
                t.localScale = new Vector3(diameter, diameter, 1f);

                _mpb ??= new MaterialPropertyBlock();
                _mpb.Clear();
                _mpb.SetTexture(BaseMapId, tex);
                _mpb.SetTexture(MainTexId, tex);
                _mpb.SetFloat(ScarSeedId, r.Kind * 3.17f + r.X * 0.41f - r.Y * 0.29f);
                renderer.SetPropertyBlock(_mpb);

                if (!renderer.gameObject.activeSelf)
                {
                    renderer.gameObject.SetActive(true);
                }
            }

            for (int i = used; i < Pool.Count; i++)
            {
                MeshRenderer extra = Pool[i];
                if (extra != null && extra.gameObject.activeSelf)
                {
                    extra.gameObject.SetActive(false);
                }
            }

            ActiveCount = used;
        }

        public static void Clear()
        {
            ActiveCount = 0;
            Pool.Clear();

            if (_root != null)
            {
                DestroyObject(_root);
                _root = null;
            }

            if (_sharedMaterial != null)
            {
                DestroyObject(_sharedMaterial);
                _sharedMaterial = null;
            }

            _mpb = null;
        }

        private static void DeactivateAll()
        {
            for (int i = 0; i < Pool.Count; i++)
            {
                MeshRenderer r = Pool[i];
                if (r != null && r.gameObject.activeSelf)
                {
                    r.gameObject.SetActive(false);
                }
            }

            ActiveCount = 0;
        }

        private static void EnsureRootAndMaterial()
        {
            if (_root == null)
            {
                _root = new GameObject(RootName);
                _root.transform.SetParent(PresentationHost.Root, false);
                if (!Application.isPlaying)
                {
                    _root.hideFlags = HideFlags.DontSave;
                }
            }

            if (_sharedMaterial == null)
            {
                Shader shader = PresentationMaterials.FindGroundScarShader();
                _sharedMaterial = new Material(shader)
                {
                    name = "PL_GroundScarShared",
                    hideFlags = HideFlags.DontSave,
                    enableInstancing = true,
                };
            }
        }

        private static MeshRenderer AcquireSlot(int index)
        {
            while (Pool.Count <= index)
            {
                GameObject quad = GameObject.CreatePrimitive(PrimitiveType.Quad);
                quad.name = $"GroundScar_{Pool.Count}";
                if (!Application.isPlaying)
                {
                    quad.hideFlags = HideFlags.DontSave;
                }

                Collider col = quad.GetComponent<Collider>();
                if (col != null)
                {
                    DestroyObject(col);
                }

                quad.transform.SetParent(_root.transform, false);
                MeshRenderer renderer = quad.GetComponent<MeshRenderer>();
                renderer.sharedMaterial = _sharedMaterial;
                renderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                renderer.receiveShadows = true;
                Pool.Add(renderer);
            }

            MeshRenderer existing = Pool[index];
            if (existing == null)
            {
                GameObject quad = GameObject.CreatePrimitive(PrimitiveType.Quad);
                quad.name = $"GroundScar_{index}";
                if (!Application.isPlaying)
                {
                    quad.hideFlags = HideFlags.DontSave;
                }

                Collider col = quad.GetComponent<Collider>();
                if (col != null)
                {
                    DestroyObject(col);
                }

                quad.transform.SetParent(_root.transform, false);
                existing = quad.GetComponent<MeshRenderer>();
                existing.sharedMaterial = _sharedMaterial;
                existing.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                existing.receiveShadows = true;
                Pool[index] = existing;
            }

            return existing;
        }

        private static void DestroyObject(UnityEngine.Object obj)
        {
            if (obj == null)
            {
                return;
            }

            if (Application.isPlaying)
            {
                Object.Destroy(obj);
            }
            else
            {
                Object.DestroyImmediate(obj);
            }
        }
    }
}
