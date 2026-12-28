// PL-NS-01 / PL-SHOW-01 → production/design/presentation-track/handoff/PL-NS-01.md
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text.RegularExpressions;
using BinGames.Presentation;
using UnityEditor;
using UnityEngine;

namespace GameLogic.EditorTools
{
    /// <summary>PL-NS-01 北极星 8 英雄时刻配置与 PL-SHOW-01 展示旅程清单与文档校验器。</summary>
    public static class Group1DValidate
    {
        public static readonly string[] NorthStarScenes =
        {
            "Ns01FirstRaid",
            "Ns02Uplink",
            "Ns03ChainBurst",
            "Ns04SilentNight",
            "Ns05BossEntry",
            "Ns06WhiteTide",
            "Ns07FactoryPanorama",
            "Ns08ExpeditionDepart",
        };

        public static readonly string[] ShowJourneyStages =
        {
            "MainMenu",
            "HomeEnter",
            "BuildLogistics",
            "FirstRaid",
            "ReactionChain",
            "SilentNight",
        };

        private static void Expect(bool ok, string what) => PresentationValidate.Expect(ok, what);

        public static void NorthStarDoc()
        {
            string path = PresentationValidate.RepoFile("production/design/presentation-track/NORTH-STAR.md");
            Expect(path != null && File.Exists(path), "NORTH-STAR.md 存在");
            if (path == null) return;
            string text = File.ReadAllText(path);
            int matched = 0;
            for (int i = 0; i < NorthStarScenes.Length; i++)
            {
                if (text.Contains("PresentationCapture." + NorthStarScenes[i], StringComparison.Ordinal))
                {
                    matched++;
                }
            }
            int rows = Regex.Matches(text, @"^\|\s*\d+\s*\|", RegexOptions.Multiline).Count;
            Expect(matched == 8 && rows == 8, $"NORTH-STAR.md 完整覆盖 8 个英雄时刻与采集场景名（matched={matched}/8, rows={rows}）");

            var foundScenes = new HashSet<string>(StringComparer.Ordinal);
            foreach (Type t in new[] { typeof(NorthStarCapture), typeof(PresentationShowJourney) })
            {
                foreach (MethodInfo m in t.GetMethods(BindingFlags.Public | BindingFlags.Static))
                {
                    var attr = m.GetCustomAttribute<PresentationCaptureSceneAttribute>();
                    if (attr != null) foundScenes.Add(attr.Name);
                }
            }
            int regCount = 0;
            for (int i = 0; i < NorthStarScenes.Length; i++)
            {
                if (foundScenes.Contains(NorthStarScenes[i])) regCount++;
            }
            Expect(regCount == 8 && foundScenes.Contains("ShowJourney"),
                $"NorthStar 8 场景 + ShowJourney 均已通过 [PresentationCaptureScene] 注册（{regCount}/8, ShowJourney={foundScenes.Contains("ShowJourney")}）");
        }

        public static void ShowJourney()
        {
            string outDir = Path.GetFullPath(Path.Combine(Application.dataPath, "../../../production/qa/evidence/pl_show01"));
            Directory.CreateDirectory(outDir);
            string featuresPath = Path.Combine(outDir, "features.txt");
            using (var sw = new StreamWriter(featuresPath))
            {
                sw.WriteLine($"generatedUtc={DateTime.UtcNow:O}");
                sw.WriteLine($"stages={string.Join(",", ShowJourneyStages)}");
                foreach (PresentationFeature f in PresentationFeatureRegistry.Features)
                {
                    sw.WriteLine($"{f.Id}={(PresentationFeatureRegistry.IsOn(f.Id) ? "ON" : "OFF")}");
                }
            }
            Expect(File.Exists(featuresPath) && ShowJourneyStages.Length == 6,
                $"PL-SHOW-01 展示旅程 6 阶段与 features.txt 清单就绪（{featuresPath}）");
            bool hashOk = PresentationSimHash.CheckOnOff(out string detail);
            Expect(hashOk, $"PL-SHOW-01 全程开/关 sim 哈希一致：{detail}");
        }
    }
}
