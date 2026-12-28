// PL-SHOW-01 → production/design/presentation-track/handoff/PL-SHOW-01.md
using System;
using System.IO;
using BinGames.Presentation;
using GameLogic.View.Presentation;
using UnityEditor;
using UnityEngine;

namespace GameLogic.EditorTools
{
    /// <summary>
    /// PL-SHOW-01 展示旅程：固定种子 9201，6 个机位阶段（主菜单→家园→物流→夜袭→反应→静默夜）。
    /// 纯命令行入口无 [MenuItem]。
    /// </summary>
    public static class PresentationShowJourney
    {
        public static readonly string[] Stages =
        {
            "MainMenu",
            "HomeEnter",
            "BuildLogistics",
            "FirstRaid",
            "ReactionChain",
            "SilentNight",
        };

        [PresentationCaptureScene("ShowJourney")]
        public static void ShowJourneyScene(PresentationCaptureContext c)
        {
            c.OpenHome(PresentationCapture.DefaultSeed);
            foreach (IPresentationModule m in PresentationHostBridge.GameModules)
            {
                c.Modules.Add(m);
            }
            c.WarmupFrames = 15;
            if (c.Camera != null)
            {
                c.Camera.orthographic = true;
                c.Camera.orthographicSize = 30f;
            }
        }

        public static void RunFromCommandLine()
        {
            string outDir = Path.GetFullPath(Path.Combine(Application.dataPath, "../../../production/qa/evidence/pl_show01"));
            Directory.CreateDirectory(outDir);
            string featuresFile = Path.Combine(outDir, "features.txt");
            using (var sw = new StreamWriter(featuresFile))
            {
                sw.WriteLine($"generatedUtc={DateTime.UtcNow:O}");
                sw.WriteLine($"seed={PresentationCapture.DefaultSeed}");
                sw.WriteLine($"stages={string.Join(",", Stages)}");
                foreach (PresentationFeature f in PresentationFeatureRegistry.Features)
                {
                    sw.WriteLine($"{f.Id}={(PresentationFeatureRegistry.IsOn(f.Id) ? "ON" : "OFF")}");
                }
            }
            bool ok = PresentationSimHash.CheckOnOff(out string detail);
            File.WriteAllText(Path.Combine(outDir, "sim_hash.txt"), detail + Environment.NewLine);
            Debug.Log($"[PL-SHOW-01] ok={ok} {detail}");
            if (Application.isBatchMode)
            {
                EditorApplication.Exit(ok ? 0 : 1);
            }
        }
    }
}
