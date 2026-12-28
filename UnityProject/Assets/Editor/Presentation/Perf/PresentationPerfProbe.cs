// PL-PERF-02 → production/design/presentation-track/handoff/PL-PERF-02.md
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Unity.Profiling;
using UnityEditor;
using UnityEngine;

namespace GameLogic.EditorTools
{
    /// <summary>
    /// PL-PERF-02 渲染预算探针与静态 Shader 清单扫描器。
    /// 优先使用 ProfilerRecorder，读数为 0 时回退 UnityStats。
    /// </summary>
    public static class PresentationPerfProbe
    {
        public struct Snapshot
        {
            public long DrawCalls;
            public long SetPassCalls;
            public long Triangles;
            public long Vertices;
            public string Source;
        }

        public static Snapshot CaptureStats()
        {
            long dc = ReadRecorder("Draw Calls Count");
            long sp = ReadRecorder("SetPass Calls Count");
            long tris = ReadRecorder("Triangles Count");
            long verts = ReadRecorder("Vertices Count");
            if (dc > 0 || sp > 0)
            {
                return new Snapshot { DrawCalls = dc, SetPassCalls = sp, Triangles = tris, Vertices = verts, Source = "ProfilerRecorder" };
            }
            return new Snapshot
            {
                DrawCalls = UnityStats.drawCalls,
                SetPassCalls = UnityStats.setPassCalls,
                Triangles = UnityStats.triangles,
                Vertices = UnityStats.vertices,
                Source = "UnityStats",
            };
        }

        private static long ReadRecorder(string counterName)
        {
            try
            {
                using var rec = ProfilerRecorder.StartNew(ProfilerCategory.Render, counterName);
                return rec.Valid ? rec.LastValue : 0;
            }
            catch
            {
                return 0;
            }
        }

        public static List<string> ScanProjectShaders()
        {
            string[] roots = { "Assets/GameScripts", "Assets/GameRes/Raw/Effects/Shaders" };
            var list = new List<string>();
            foreach (string root in roots)
            {
                if (!Directory.Exists(root)) continue;
                foreach (string f in Directory.GetFiles(root, "*.shader", SearchOption.AllDirectories))
                {
                    list.Add(f.Replace('\\', '/'));
                }
            }
            list.Sort(StringComparer.Ordinal);
            return list;
        }

        public static int CountShaderFindCalls()
        {
            string root = "Assets/GameScripts";
            if (!Directory.Exists(root)) return 0;
            int hits = 0;
            foreach (string f in Directory.GetFiles(root, "*.cs", SearchOption.AllDirectories))
            {
                string txt = File.ReadAllText(f);
                int idx = 0;
                while ((idx = txt.IndexOf("Shader.Find(", idx, StringComparison.Ordinal)) >= 0)
                {
                    hits++;
                    idx += 12;
                }
            }
            return hits;
        }

        public static void WriteShaderInventoryDoc(string outPath)
        {
            List<string> shaders = ScanProjectShaders();
            int findCount = CountShaderFindCalls();
            var sb = new StringBuilder();
            sb.AppendLine("# SHADER-INVENTORY — 自写 Shader 与 Shader.Find 静态清单");
            sb.AppendLine();
            sb.AppendLine($"- 自写 Shader 总数：**{shaders.Count}**");
            sb.AppendLine($"- `GameScripts` 内 `Shader.Find(` 调用数：**{findCount}**");
            sb.AppendLine();
            sb.AppendLine("| # | Shader 路径 |");
            sb.AppendLine("|---:|---|");
            for (int i = 0; i < shaders.Count; i++)
            {
                sb.AppendLine($"| {i + 1} | `{shaders[i]}` |");
            }
            Directory.CreateDirectory(Path.GetDirectoryName(outPath));
            File.WriteAllText(outPath, sb.ToString(), Encoding.UTF8);
        }
    }
}
