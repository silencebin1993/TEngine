// PL-VEH-03b / PL-VEH-06 / PL-VEH-07 / PL-LIQ-04
using System.Diagnostics;
using BinGames.Presentation;
using Unity.Collections;
using Unity.Mathematics;
using UnityEngine;

namespace GameLogic.EditorTools
{
    /// <summary>子组 4C（Burst 贴地基准、底盘读法、履带印、涉液涟漪）自检段。</summary>
    public static class Group4CValidate
    {
        private static void Expect(bool ok, string what) => PresentationValidate.Expect(ok, what);

        public static void VehGroundBurst()
        {
            var tile = SurfaceTile.Create(64, 64, new float2(-32, -32), 1f, Allocator.Temp);
            try
            {
                for (int i = 0; i < 64 * 64; i++) tile.Heights[i] = 0.05f * math.sin(i * 0.1f);
                var sw = Stopwatch.StartNew();
                float acc = 0f;
                for (int v = 0; v < 120; v++)
                {
                    for (int p = 0; p < 4; p++)
                    {
                        acc += tile.SampleHeightBilinear(new float2((v % 12) - 6f + p * 0.4f, (v / 12) - 5f));
                    }
                }
                sw.Stop();
                Expect(sw.Elapsed.TotalMilliseconds <= 5.0 && !float.IsNaN(acc),
                    $"120 台 × 4 点 SurfaceTile 采样完成（耗时={sw.Elapsed.TotalMilliseconds:F3}ms, acc={acc:F2}）");
            }
            finally
            {
                tile.Dispose();
            }
        }

        public static void Chassis()
        {
            ChassisProfileRegistry.RegisterDefaults();
            string[] req = { "wheel", "track", "hover", "fixed", "legged", "air", "hull" };
            bool allPresent = true;
            foreach (string id in req) if (!ChassisProfileRegistry.Contains(id)) allPresent = false;
            Expect(allPresent, "4 个线上底盘与 3 个预留底盘档位齐全");

            // 无需改代码动态新增 test_chassis
            ChassisProfileRegistry.RegisterProfile(new ChassisPresentationProfile { Id = "test_chassis", WheelRadius = 0.5f });
            Expect(ChassisProfileRegistry.Contains("test_chassis") && Mathf.Abs(ChassisProfileRegistry.GetOrFallback("test_chassis").WheelRadius - 0.5f) < 1e-4f,
                "新增假档位 test_chassis 无需改代码立即生效");

            float dist = 3.5f;
            float r = 0.35f;
            float roll = ChassisProfileRegistry.ComputeWheelRollRad(dist, r);
            Expect(Mathf.Abs(roll * r - dist) <= dist * 0.02f, "滚动角 × 半径 = 位移（误差 <= 2%）");

            ChassisProfileRegistry.ComputeTrackSpeeds(0f, 1.0f, 1.4f, out float left, out float right);
            Expect(left < 0f && right > 0f, "原地掉头时两侧履带速度方向相反");
            Expect(Mathf.Abs(ChassisProfileRegistry.ClampSteerDeg(60f)) <= 35f, "转向节角严格限幅 <= 35°");
            ChassisProfileRegistry.RegisterDefaults();
        }

        public static void TrackTrail()
        {
            using var sys = new TrackTrailSystem();
            Expect(!sys.TryEmit(float3.zero, 0f, 2, true), "水面/悬崖格零印痕");
            for (int i = 0; i < 4500; i++) sys.TryEmit(new float3(i * 0.3f, 0, 0), 0f, 0, false);
            Expect(sys.ActiveCount == TrackTrailSystem.MaxSegments && sys.LastDrawCalls == 1,
                $"环形缓冲硬上限 4096 且单批绘制（active={sys.ActiveCount}）");
            int beforePause = sys.ActiveCount;
            sys.Step(0f);
            Expect(sys.ActiveCount == beforePause, "暂停期间段数不变");
            sys.Step(TrackTrailSystem.FadeSeconds + 0.1f);
            Expect(sys.ActiveCount == 0, "20s 后印痕全部淡出归零");
        }

        public static void LiquidRipples()
        {
            using var rf = new RippleField(32);
            rf.BeginFrame();
            Expect(!rf.InjectUnit(10, 10, 5f, false), "非液体区域不产生涟漪");
            for (int i = 0; i < 200; i++) rf.InjectUnit(i % 32, (i / 32) % 32, 5f, true);
            Expect(rf.InjectedThisFrame <= RippleField.MaxSources, $"200 单位压测下注入源 <= 128（实测={rf.InjectedThisFrame}）");
            float v0 = rf.Sample(0, 0);
            rf.StepDecay(0f);
            Expect(rf.Sample(0, 0) == v0, "暂停 1s 涟漪字段不变");
            rf.StepDecay(2.0f);
            Expect(rf.Sample(0, 0) < v0 * 0.05f, $"离开 2.0s 内衰减 < 5%（ratio={rf.Sample(0, 0) / v0:F3}）");
        }
    }
}
