// PL-NS-01 → production/design/presentation-track/handoff/PL-NS-01.md
using BinGames.Presentation;
using GameLogic.View.Presentation;
using UnityEngine;

namespace GameLogic.EditorTools
{
    /// <summary>
    /// PL-NS-01 北极星 8 个英雄时刻固定种子采集场景（经 [PresentationCaptureScene] 注册至 PresentationCapture）。
    /// 每个场景复用正式 main.unity + Home 入口并挂载全部正式 PL 模块，供批次 A/B 盲测与换模对照。
    /// </summary>
    public static class NorthStarCapture
    {
        private static void SetupBase(PresentationCaptureContext c, float orthoSize, Vector3 focusOffset)
        {
            c.OpenHome(PresentationCapture.DefaultSeed);
            foreach (IPresentationModule m in PresentationHostBridge.GameModules)
            {
                c.Modules.Add(m);
            }
            c.WarmupFrames = 12;
            if (c.Camera != null)
            {
                c.Camera.orthographic = true;
                c.Camera.orthographicSize = orthoSize;
                c.Camera.transform.position += focusOffset;
            }
        }

        [PresentationCaptureScene("Ns01FirstRaid")]
        public static void Ns01FirstRaid(PresentationCaptureContext c) => SetupBase(c, 30f, new Vector3(0f, 0f, 0f));

        [PresentationCaptureScene("Ns02Uplink")]
        public static void Ns02Uplink(PresentationCaptureContext c) => SetupBase(c, 18f, new Vector3(2f, 0f, 1f));

        [PresentationCaptureScene("Ns03ChainBurst")]
        public static void Ns03ChainBurst(PresentationCaptureContext c) => SetupBase(c, 24f, new Vector3(-2f, 0f, 2f));

        [PresentationCaptureScene("Ns04SilentNight")]
        public static void Ns04SilentNight(PresentationCaptureContext c) => SetupBase(c, 30f, new Vector3(0f, 0f, 0f));

        [PresentationCaptureScene("Ns05BossEntry")]
        public static void Ns05BossEntry(PresentationCaptureContext c) => SetupBase(c, 26f, new Vector3(4f, 0f, -2f));

        [PresentationCaptureScene("Ns06WhiteTide")]
        public static void Ns06WhiteTide(PresentationCaptureContext c) => SetupBase(c, 32f, new Vector3(-4f, 0f, 4f));

        [PresentationCaptureScene("Ns07FactoryPanorama")]
        public static void Ns07FactoryPanorama(PresentationCaptureContext c) => SetupBase(c, 42f, new Vector3(0f, 0f, 0f));

        [PresentationCaptureScene("Ns08ExpeditionDepart")]
        public static void Ns08ExpeditionDepart(PresentationCaptureContext c) => SetupBase(c, 34f, new Vector3(3f, 0f, 3f));
    }
}
