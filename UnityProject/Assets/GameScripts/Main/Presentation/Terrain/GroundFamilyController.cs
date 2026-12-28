// PL-TER-04 → production/design/presentation-track/handoff/PL-TER-04.md
namespace BinGames.Presentation
{
    /// <summary>PL-TER-04 地形家族控制器（11 地形码槽 0..10，开启时互斥停用独立 PL-CAM-02 pass）。</summary>
    public sealed class GroundFamilyController
    {
        public const int TerrainCodeSlots = 11; // 0..10
        public const int MaxShaderVariants = 16;

        public bool Enabled { get; set; }
        public bool SuppressStandaloneFogPass => Enabled;
    }
}
