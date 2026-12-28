// PL-CMB-01 → production/design/presentation-track/handoff/PL-CMB-01.md
using System;
using System.Collections.Generic;
using UnityEngine;

namespace BinGames.Presentation
{
    /// <summary>
    /// PL-CMB-01 程序化低模形体库（38 个敌人 silhouette + 8 个通用形），每形三角 ≤ 600、顶高 ≤ 1.6m。
    /// 正式美术 659 资产就绪后可优先由 ArtMeshParts 覆盖，缺失时自动回退此处程序低模。
    /// </summary>
    public static class FormLibrary
    {
        public const int MaxTrianglesPerForm = 600;
        public const float MaxHeightMeters = 1.6f;

        public static readonly string[] GenericKeys =
        {
            "raider_generic",
            "turret_proto",
            "drone",
            "worm",
            "mine",
            "puddle",
            "structure",
            "hijacked",
        };

        public static readonly string[] SilhouetteKeys =
        {
            // Silent (7)
            "enm_silent_scout", "enm_silent_stalker", "enm_silent_jammer", "enm_silent_sniper",
            "enm_silent_relay", "enm_silent_phantom", "enm_silent_warden",
            // Foundry (8)
            "enm_foundry_crawler", "enm_foundry_step_cannon", "enm_foundry_charger", "enm_foundry_siege",
            "enm_foundry_aa", "enm_foundry_minelayer", "enm_foundry_loader", "enm_foundry_bunker",
            // Clarity (8)
            "enm_clarity_sprayer", "enm_clarity_tank", "enm_clarity_purifier", "enm_clarity_caustic",
            "enm_clarity_cryo", "enm_clarity_cement", "enm_clarity_drone", "enm_clarity_baptism",
            // Overclock (8)
            "enm_oc_runner", "enm_oc_lancer", "enm_oc_node", "enm_oc_capacitor",
            "enm_oc_spark", "enm_oc_arc", "enm_oc_thermal", "enm_oc_prism",
            // Fleet / WhiteTide (7)
            "enm_fleet_skiff", "enm_fleet_interceptor", "enm_fleet_frigate", "enm_fleet_lancer",
            "enm_fleet_drop", "enm_fleet_behemoth", "enm_fleet_flagship",
        };

        private static readonly Dictionary<string, Mesh> Cache = new Dictionary<string, Mesh>(64, StringComparer.Ordinal);
        private static readonly List<string> OrderedKeys = new List<string>(64);
        private static readonly Dictionary<string, int> KeyToId = new Dictionary<string, int>(64, StringComparer.Ordinal);

        public static int Count
        {
            get
            {
                EnsureInitialized();
                return OrderedKeys.Count;
            }
        }

        public static void EnsureInitialized()
        {
            if (OrderedKeys.Count > 0)
            {
                return;
            }
            for (int i = 0; i < GenericKeys.Length; i++)
            {
                RegisterKey(GenericKeys[i], i);
            }
            for (int i = 0; i < SilhouetteKeys.Length; i++)
            {
                RegisterKey(SilhouetteKeys[i], i + 8);
            }
        }

        public static int GetFormId(string key)
        {
            EnsureInitialized();
            if (!string.IsNullOrEmpty(key) && KeyToId.TryGetValue(key, out int id))
            {
                return id;
            }
            return 0;
        }

        public static string GetKey(int formId)
        {
            EnsureInitialized();
            return formId >= 0 && formId < OrderedKeys.Count ? OrderedKeys[formId] : OrderedKeys[0];
        }

        public static Mesh GetMesh(string key)
        {
            EnsureInitialized();
            string k = !string.IsNullOrEmpty(key) && KeyToId.ContainsKey(key) ? key : GenericKeys[0];
            if (!Cache.TryGetValue(k, out Mesh mesh) || mesh == null)
            {
                mesh = BuildFormMesh(k, KeyToId[k]);
                Cache[k] = mesh;
            }
            return mesh;
        }

        public static Mesh GetMesh(int formId) => GetMesh(GetKey(formId));

        public static void ReleaseAll()
        {
            foreach (KeyValuePair<string, Mesh> kv in Cache)
            {
                if (kv.Value != null)
                {
                    UnityEngine.Object.DestroyImmediate(kv.Value);
                }
            }
            Cache.Clear();
        }

        private static void RegisterKey(string key, int shapeSeed)
        {
            if (KeyToId.ContainsKey(key)) return;
            KeyToId[key] = OrderedKeys.Count;
            OrderedKeys.Add(key);
        }

        private static Mesh BuildFormMesh(string key, int seed)
        {
            // 根据阵营和职能生成不同剪影比例，严控高度 <= 1.55m、三角 <= 64
            float sx = 0.72f, sy = 0.55f, sz = 0.90f;
            bool tapered = false;
            bool wide = false;
            if (key.Contains("silent")) { sx = 0.58f; sy = 0.36f; sz = 1.05f; tapered = true; }
            else if (key.Contains("foundry")) { sx = 0.95f; sy = 0.85f; sz = 1.05f; wide = true; }
            else if (key.Contains("clarity")) { sx = 0.78f; sy = 0.72f; sz = 0.82f; }
            else if (key.Contains("oc_")) { sx = 0.50f; sy = 0.92f; sz = 1.15f; tapered = true; }
            else if (key.Contains("fleet")) { sx = 0.88f; sy = 0.62f; sz = 1.25f; wide = true; }
            else if (key == "mine") { sx = 0.45f; sy = 0.24f; sz = 0.45f; }
            else if (key == "drone") { sx = 0.42f; sy = 0.22f; sz = 0.48f; tapered = true; }
            else if (key == "worm") { sx = 0.90f; sy = 0.95f; sz = 1.40f; }

            // 略微加入按键哈希确定的体量微差
            float h = ((seed * 2654435761u) & 0xFFu) / 255f;
            sx *= 0.92f + h * 0.16f;
            sy = Mathf.Min(MaxHeightMeters - 0.08f, sy * (0.90f + h * 0.22f));

            return BuildBoxOrWedgeMesh(key, sx, sy, sz, tapered, wide);
        }

        private static Mesh BuildBoxOrWedgeMesh(string name, float sx, float sy, float sz, bool tapered, bool wide)
        {
            float hx = sx * 0.5f;
            float hz = sz * 0.5f;
            float topScale = tapered ? 0.55f : (wide ? 0.88f : 0.78f);
            float tx = hx * topScale;
            float tz = hz * topScale;

            Vector3[] v =
            {
                // bottom
                new Vector3(-hx, 0f, -hz), new Vector3(hx, 0f, -hz), new Vector3(hx, 0f, hz), new Vector3(-hx, 0f, hz),
                // top
                new Vector3(-tx, sy, -tz), new Vector3(tx, sy, -tz), new Vector3(tx, sy, tz), new Vector3(-tx, sy, tz),
                // nose peak for directional silhouette
                new Vector3(0f, sy * 0.55f, hz + (tapered ? 0.28f : 0.12f)),
            };
            int[] tris =
            {
                // bottom
                0, 1, 2, 0, 2, 3,
                // top
                4, 6, 5, 4, 7, 6,
                // back
                0, 4, 5, 0, 5, 1,
                // left
                3, 7, 4, 3, 4, 0,
                // right
                1, 5, 6, 1, 6, 2,
                // front wedge
                3, 2, 8, 2, 6, 8, 6, 7, 8, 7, 3, 8,
            };

            var m = new Mesh { name = "PLForm_" + name, hideFlags = HideFlags.DontSave };
            m.vertices = v;
            m.triangles = tris;
            m.RecalculateNormals();
            m.RecalculateBounds();
            return m;
        }
    }
}
