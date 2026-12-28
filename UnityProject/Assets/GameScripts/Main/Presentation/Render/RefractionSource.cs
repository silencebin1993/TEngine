// PL-LIQ-00 → production/design/presentation-track/handoff/PL-LIQ-00.md
using UnityEngine;

namespace BinGames.Presentation
{
    public enum RefractionTier : byte
    {
        Off = 0,
        HalfRes = 1,
        FullRes = 2,
    }

    /// <summary>
    /// PL-LIQ-00 液体折射源（URP Opaque Texture 别名 _PL_RefractTex / _PL_RefractOn，零 GrabPass）。
    /// 无可见液体时抓屏次数 = 0；有可见液体时每帧至多抓屏 1 次。
    /// </summary>
    public sealed class RefractionSource
    {
        public static readonly int RefractOnId = Shader.PropertyToID("_PL_RefractOn");
        public RefractionTier Tier { get; set; } = RefractionTier.HalfRes;
        public int CapturesThisFrame { get; private set; }

        public int ExecuteFrame(int visibleLiquidCount)
        {
            if (Tier == RefractionTier.Off || visibleLiquidCount <= 0)
            {
                CapturesThisFrame = 0;
                Shader.SetGlobalFloat(RefractOnId, 0f);
                return 0;
            }
            CapturesThisFrame = 1;
            Shader.SetGlobalFloat(RefractOnId, 1f);
            return 1;
        }
    }
}
