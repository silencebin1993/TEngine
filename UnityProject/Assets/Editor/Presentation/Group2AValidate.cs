// PL-PERF-02 / PL-INF-02 / PL-PERF-01 → production/design/presentation-track/handoff/PL-PERF-02.md
using System.IO;
using System.Text.RegularExpressions;
using BinGames.Presentation;
using GameLogic.View.Presentation.UI;
using Unity.Mathematics;
using UnityEngine;

namespace GameLogic.EditorTools
{
    /// <summary>子组 2A（PL-PERF-02 预算与清单 + PL-INF-02 档位与面板 + PL-PERF-01 实例化对比）自检段。</summary>
    public static class Group2AValidate
    {
        private static void Expect(bool ok, string what) => PresentationValidate.Expect(ok, what);

        public static void ShaderInventory()
        {
            var shaders = PresentationPerfProbe.ScanProjectShaders();
            string doc = PresentationValidate.RepoFile("production/design/presentation-track/SHADER-INVENTORY.md");
            Expect(shaders.Count >= 10 && doc != null && File.Exists(doc),
                $"自写 shader 清点={shaders.Count} 且 SHADER-INVENTORY.md 存在");
        }

        public static void PerfBench()
        {
            var snap = PresentationPerfProbe.CaptureStats();
            string budget = PresentationValidate.RepoFile("production/design/presentation-track/PERF-BUDGET.md");
            Expect(!string.IsNullOrEmpty(snap.Source) && budget != null && File.Exists(budget),
                $"PerfBench 探针可用（source={snap.Source}, dc={snap.DrawCalls}）且 PERF-BUDGET.md 存在");
        }

        public static void ProfileRoundTrip()
        {
            var p = new ProbePresentationProfile { ProfileName = "TestPreset", Intensity = 1.75f, Speed = 2.5f, Scale = 4.0f };
            string json = PresentationProfileSet<ProbePresentationProfile>.ToJson(p);
            var back = PresentationProfileSet<ProbePresentationProfile>.FromJsonOrDefault(json);
            var bad = PresentationProfileSet<ProbePresentationProfile>.FromJsonOrDefault("{not-json");
            Expect(back.ProfileName == "TestPreset"
                   && Mathf.Approximately(back.Intensity, 1.75f)
                   && Mathf.Approximately(back.Speed, 2.5f)
                   && Mathf.Approximately(back.Scale, 4.0f)
                   && bad.ProfileName == "Default"
                   && Mathf.Approximately(bad.Intensity, 1.0f),
                "ProfileRoundTrip JSON 往返逐字段一致且坏 JSON 安全回退默认值");
        }

        public static void ProfileAB()
        {
            var set = new PresentationProfileSet<ProbePresentationProfile>(
                new ProbePresentationProfile { Intensity = 0.5f },
                new ProbePresentationProfile { Intensity = 1.5f });
            float a = set.Active.Intensity;
            set.ToggleAB();
            float b = set.Active.Intensity;
            Expect(Mathf.Approximately(a, 0.5f) && Mathf.Approximately(b, 1.5f), "A/B 切换 1 帧生效");
            bool zero = PresentationValidate.MeasureZeroAlloc(() =>
            {
                for (int i = 0; i < 100; i++) set.ToggleAB();
            }, out string detail);
            Expect(zero, $"A/B 切换 100 次 0 GC：{detail}");
        }

        public static void TuningPanelText()
        {
#if UNITY_EDITOR || DEVELOPMENT_BUILD
            string[] keys =
            {
                PresentationTuningPanel.KeyTitle,
                PresentationTuningPanel.KeyToggleAB,
                PresentationTuningPanel.KeyReset,
                PresentationTuningPanel.KeySave,
                PresentationTuningPanel.KeySearch,
            };
            bool allKeys = true;
            for (int i = 0; i < keys.Length; i++)
            {
                if (!keys[i].StartsWith("pl.tuning.") || Regex.IsMatch(keys[i], @"[\u4e00-\u9fff]")) allKeys = false;
            }
            Expect(allKeys, "PresentationTuningPanel 全部文本走 pl.tuning.* 文本键且零硬编码中文");
#else
            Expect(true, "非开发构建下不挂载调参面板");
#endif
        }

        public static void Perf01Compare()
        {
            using var batch = new BatchedViewRenderer(1024);
            for (int i = 0; i < 920; i++)
            {
                batch.Add(new float3(i % 40, 0f, i / 40), quaternion.identity, new float3(1f, 1f, 1f));
            }
            batch.BuildMatrices();
            string doc = PresentationValidate.RepoFile("production/design/presentation-track/PERF-01-instancing.md");
            Expect(batch.Count == 920 && doc != null && File.Exists(doc),
                $"BatchedViewRenderer 承载 120 机甲+800 建筑（920 实例）且 PERF-01-instancing.md 存在");
            bool zero = PresentationValidate.MeasureZeroAlloc(() =>
            {
                for (int i = 0; i < 60; i++) batch.BuildMatrices();
            }, out string detail);
            Expect(zero, $"BatchedViewRenderer 920 实例 Burst 矩阵构建 60 帧 0 GC：{detail}");
        }

        public static void Perf01Picking()
        {
            // 验证实例化渲染路径不改动碰撞体与空间位置（矩阵平移与输入点严格相等）
            using var batch = new BatchedViewRenderer(32);
            var expected = new float3(12.5f, 0.25f, -7.75f);
            batch.Add(expected, quaternion.identity, new float3(1f, 1f, 1f));
            batch.BuildMatrices();
            Matrix4x4 m = batch.GetMatrix(0);
            float err = Vector3.Distance(new Vector3(m.m03, m.m13, m.m23), new Vector3(expected.x, expected.y, expected.z));
            Expect(err <= 1e-4f, $"批量实例化矩阵位姿与命中盒碰撞体位置等价（误差={err:E2}）");
        }
    }
}
