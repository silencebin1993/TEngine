namespace GameLogic.View.Presentation.Art
{
    /// <summary>运行时美术装配与解析的规范原因码（PL-ART-01）。</summary>
    public static class ArtResolveReason
    {
        public const string None = "";
        public const string MapMissing = "ART_MAP_MISSING";
        public const string MapInvalid = "ART_MAP_INVALID";
        public const string SlotUnbound = "ART_SLOT_UNBOUND";
        public const string AssetNotFound = "ART_ASSET_NOT_FOUND";
        public const string MechMismatch = "ART_MECH_MISMATCH";
        public const string BarePartKeyRejected = "ART_BARE_PART_KEY_REJECTED";
    }
}
