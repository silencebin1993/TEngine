// PL-VFX-03 → production/design/presentation-track/handoff/PL-VFX-03.md
using System;
using System.Collections.Generic;
using Unity.Mathematics;

namespace BinGames.Presentation
{
    public enum MatterShapeSignature : byte
    {
        None = 0,
        SlickRipple = 1,      // Oil
        ConcentricWave = 2,   // Water
        CoolantHex = 3,       // Coolant
        CryoFrostMist = 4,    // Cryo
        AcidBubbleEtch = 5,   // Acid
        PolymerThread = 6,    // Polymer
        CuredBlock = 7,       // Cured (solid)
        MoltenGlowCrack = 8,  // Molten
        SlagCrust = 9,        // Slag (solid)
        FireFlameTongue = 10, // Fire
        SmokePlume = 11,      // Smoke (gas)
        SteamCloud = 12,      // Steam (gas)
        DebrisChunks = 13,    // Debris (solid)
        DustHaze = 14,        // Dust (gas)
        IceShardPrism = 15,   // Ice (solid)
        GlassFacet = 16,      // Glass (solid)
        SludgeBlobs = 17,     // Sludge
    }

    public readonly struct MatterVisualDef
    {
        public readonly byte MatterCode;
        public readonly MatterShapeSignature Shape;
        public readonly bool IsGas;
        public readonly bool IsSolid;

        public MatterVisualDef(byte code, MatterShapeSignature shape, bool isGas, bool isSolid)
        {
            MatterCode = code;
            Shape = shape;
            IsGas = isGas;
            IsSolid = isSolid;
        }
    }

    public struct SolidShellState
    {
        public int PatchId;
        public byte MatterCode;
        public float3 Position;
        public float Radius;
        public float CrackRatio; // Kinetic / Hp
    }

    /// <summary>
    /// PL-VFX-03 17 种物质形状签名 + 18 条具名反应到真实 catalog 键映射（B15 色盲可分，AOT 零 GC）。
    /// </summary>
    public sealed class MatterVfxJob : IDisposable
    {
        public static readonly MatterVisualDef[] MatterTable =
        {
            new MatterVisualDef(1, MatterShapeSignature.SlickRipple, false, false),
            new MatterVisualDef(2, MatterShapeSignature.ConcentricWave, false, false),
            new MatterVisualDef(3, MatterShapeSignature.CoolantHex, false, false),
            new MatterVisualDef(4, MatterShapeSignature.CryoFrostMist, false, false),
            new MatterVisualDef(5, MatterShapeSignature.AcidBubbleEtch, false, false),
            new MatterVisualDef(6, MatterShapeSignature.PolymerThread, false, false),
            new MatterVisualDef(7, MatterShapeSignature.CuredBlock, false, true),
            new MatterVisualDef(8, MatterShapeSignature.MoltenGlowCrack, false, false),
            new MatterVisualDef(9, MatterShapeSignature.SlagCrust, false, true),
            new MatterVisualDef(10, MatterShapeSignature.FireFlameTongue, false, false),
            new MatterVisualDef(11, MatterShapeSignature.SmokePlume, true, false),
            new MatterVisualDef(12, MatterShapeSignature.SteamCloud, true, false),
            new MatterVisualDef(13, MatterShapeSignature.DebrisChunks, false, true),
            new MatterVisualDef(14, MatterShapeSignature.DustHaze, true, false),
            new MatterVisualDef(15, MatterShapeSignature.IceShardPrism, false, true),
            new MatterVisualDef(16, MatterShapeSignature.GlassFacet, false, true),
            new MatterVisualDef(17, MatterShapeSignature.SludgeBlobs, false, false),
        };

        /// <summary>18+ 条具名反应 → feature-art-catalog.json 真实存在的 key（去 custom. 前缀）。</summary>
        public static readonly (string ReactionId, string CatalogKey)[] ReactionCatalogMap =
        {
            ("reaction_conduct", "vfx_reaction_short_circuit"),
            ("reaction_shatter", "vfx_reaction_brittle"),
            ("reaction_causticburn", "vfx_reaction_acid_burn"),
            ("reaction_hemolysis", "vfx_reaction_circuit_fuse"),
            ("reaction_syrup", "vfx_reaction_cement"),
            ("reaction_mudify", "vfx_reaction_silt"),
            ("reaction_sepsis", "vfx_reaction_chain_rust"),
            ("reaction_marktag", "vfx_reaction_marked_hop"),
            ("reaction_meltoverload", "vfx_reaction_molten_overload"),
            ("reaction_deflagrate", "vfx_reaction_deflagrate"),
            ("reaction_fuelblast", "vfx_reaction_fuel_blast"),
            ("reaction_steam", "vfx_reaction_steam"),
            ("reaction_thermalshock", "vfx_reaction_thermal_shock"),
            ("reaction_vitrify", "vfx_reaction_vitrify"),
            ("reaction_electrolysis", "vfx_reaction_electrolysis"),
            ("reaction_dissolve", "vfx_reaction_dissolve"),
            ("reaction_sticky", "vfx_reaction_sticky"),
            ("reaction_insulate", "vfx_reaction_insulate"),
            ("reaction_annihilate", "vfx_reaction_annihilate"),
        };

        private readonly Dictionary<int, SolidShellState> _prevSolids = new Dictionary<int, SolidShellState>(64);
        private readonly List<SolidShellState> _activeSolids = new List<SolidShellState>(64);
        private readonly List<SolidShellState> _shattered = new List<SolidShellState>(16);
        private readonly HashSet<int> _seenIds = new HashSet<int>();

        public int SolidShellCount => _activeSolids.Count;
        public int ShatteredCount => _shattered.Count;

        public void BeginSync()
        {
            _activeSolids.Clear();
            _shattered.Clear();
            _seenIds.Clear();
        }

        public void PushSolid(int patchId, byte matterCode, float3 pos, float radius, float hp, float kinetic)
        {
            float crack = hp > 0.001f ? math.clamp(kinetic / hp, 0f, 1f) : 1f;
            var s = new SolidShellState
            {
                PatchId = patchId,
                MatterCode = matterCode,
                Position = pos,
                Radius = radius,
                CrackRatio = crack,
            };
            _activeSolids.Add(s);
            _prevSolids[patchId] = s;
            _seenIds.Add(patchId);
        }

        public void EndSync()
        {
            var toRemove = new List<int>();
            foreach (KeyValuePair<int, SolidShellState> kv in _prevSolids)
            {
                if (!_seenIds.Contains(kv.Key))
                {
                    if (kv.Value.CrackRatio >= 0.99f)
                    {
                        _shattered.Add(kv.Value);
                    }
                    toRemove.Add(kv.Key);
                }
            }
            for (int i = 0; i < toRemove.Count; i++)
            {
                _prevSolids.Remove(toRemove[i]);
            }
        }

        public SolidShellState GetShattered(int index) => _shattered[index];

        public static bool TryGetCatalogKey(string reactionId, out string catalogKey)
        {
            if (!string.IsNullOrEmpty(reactionId))
            {
                for (int i = 0; i < ReactionCatalogMap.Length; i++)
                {
                    if (string.Equals(ReactionCatalogMap[i].ReactionId, reactionId, StringComparison.OrdinalIgnoreCase))
                    {
                        catalogKey = ReactionCatalogMap[i].CatalogKey;
                        return true;
                    }
                }
            }
            catalogKey = null;
            return false;
        }

        public static MatterShapeSignature ShapeOf(byte matterCode) =>
            matterCode >= 1 && matterCode <= MatterTable.Length ? MatterTable[matterCode - 1].Shape : MatterShapeSignature.None;

        public void Dispose()
        {
            _prevSolids.Clear();
            _activeSolids.Clear();
            _shattered.Clear();
            _seenIds.Clear();
        }
    }
}
