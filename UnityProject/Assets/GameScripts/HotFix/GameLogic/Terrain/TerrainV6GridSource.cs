using System;
using System.Collections.Generic;
using BinGames.Sim.Nav;
using BinGames.Sim.TerrainGenV6;
using GameLogic.Campaign.Grid;
using UnityEngine;

namespace GameLogic.Terrain
{
    /// <summary>
    /// GenV6 对既有 IGridTerrainSource 的解耦实现（SourceId = "worldgen-v6"）。
    /// 不修改旧 WorldTerrainSource / WorldGenMath，保证 v1~v5 零回归风险；同时向上提供 4B 语义层与 34x34 控制图数据。
    /// </summary>
    public sealed class TerrainV6GridSource : IGridTerrainSource, IDisposable
    {
        public const string Id = "worldgen-v6";

        public sealed class ChunkData
        {
            public readonly byte[] Terrain = new byte[TerrainV6Const.ChunkCells];
            public readonly byte[] Hazard = new byte[TerrainV6Const.ChunkCells];
            public readonly ChunkSemanticCell[] Semantic = new ChunkSemanticCell[TerrainV6Const.ChunkCells];
            public readonly Color32[] ControlPixels34 = new Color32[TerrainV6Const.ControlCells];
            public readonly Color32[] BlendPixels34 = new Color32[TerrainV6Const.ControlCells];
        }

        private readonly CompiledPlanetGenData _planetData;
        private readonly TerrainV6MacroPlan _plan;
        private readonly TerrainV6Kernel _kernel;
        private readonly Dictionary<long, ChunkData> _cache = new Dictionary<long, ChunkData>();
        private bool _disposed;

        public string SourceId => Id;
        public string SourceKey { get; }
        public TerrainV6MacroPlan Plan => _plan;
        public CompiledPlanetGenData PlanetData => _planetData;

        public TerrainV6GridSource(CompiledPlanetGenData planetData)
        {
            _planetData = planetData ?? throw new ArgumentNullException(nameof(planetData));
            _plan = TerrainV6MacroPlanner.Build(_planetData.Config, _planetData.Biomes, _planetData.Passes);
            _kernel = new TerrainV6Kernel(TerrainV6Const.JobRingSlots);
            SourceKey = $"{Id}|{_planetData.PlanetId}|{_planetData.Config.WorldSeed}|{_planetData.Config.GenVersion}|{_planetData.PipelineId}";
        }

        public bool ChunkExists(int chunkX, int chunkY, int size)
        {
            if (_disposed || size != TerrainV6Const.ChunkSize) return false;
            int maxChunks = _planetData.Config.CoordLimit / size;
            return chunkX >= -maxChunks && chunkX <= maxChunks && chunkY >= -maxChunks && chunkY <= maxChunks;
        }

        public ChunkData GetOrGenerateChunk(int chunkX, int chunkY)
        {
            long key = TerrainV6Math.PackChunkKey(chunkX, chunkY);
            if (_cache.TryGetValue(key, out ChunkData existing))
            {
                return existing;
            }
            var data = new ChunkData();
            _kernel.GenerateChunkImmediate(_plan, chunkX, chunkY, data.Terrain, data.Hazard, data.Semantic, data.ControlPixels34, data.BlendPixels34);
            _cache[key] = data;
            return data;
        }

        public void FillChunk(int chunkX, int chunkY, int size, byte[] terrain, byte[] pollution)
        {
            if (size != TerrainV6Const.ChunkSize)
            {
                throw new ArgumentException($"GenV6 requires frozen chunk size {TerrainV6Const.ChunkSize}, got {size}.");
            }
            ChunkData data = GetOrGenerateChunk(chunkX, chunkY);
            if (terrain != null) Array.Copy(data.Terrain, terrain, TerrainV6Const.ChunkCells);
            if (pollution != null) Array.Copy(data.Hazard, pollution, TerrainV6Const.ChunkCells);
        }

        public void Sample(int x, int y, out byte terrain, out byte pollution)
        {
            int cx = TerrainV6Math.FloorDiv(x, TerrainV6Const.ChunkSize);
            int cy = TerrainV6Math.FloorDiv(y, TerrainV6Const.ChunkSize);
            int lx = x - cx * TerrainV6Const.ChunkSize;
            int ly = y - cy * TerrainV6Const.ChunkSize;
            int idx = ly * TerrainV6Const.ChunkSize + lx;
            ChunkData data = GetOrGenerateChunk(cx, cy);
            terrain = data.Terrain[idx];
            pollution = data.Hazard[idx];
        }

        public bool SampleSemantic(int x, int y, out byte terrainCode, out ChunkSemanticCell semantic)
        {
            int cx = TerrainV6Math.FloorDiv(x, TerrainV6Const.ChunkSize);
            int cy = TerrainV6Math.FloorDiv(y, TerrainV6Const.ChunkSize);
            int lx = x - cx * TerrainV6Const.ChunkSize;
            int ly = y - cy * TerrainV6Const.ChunkSize;
            int idx = ly * TerrainV6Const.ChunkSize + lx;
            ChunkData data = GetOrGenerateChunk(cx, cy);
            terrainCode = data.Terrain[idx];
            semantic = data.Semantic[idx];
            return true;
        }

        public void ClearChunkCache()
        {
            _cache.Clear();
        }

        /// <summary>生成 256 项 NavGrid 8 类别掩码对照表（0..18 精确对齐 FG17A 矩阵）。</summary>
        public static ushort[] BuildNavTerrainCellTable()
        {
            var table = new ushort[256];
            for (int i = 0; i < 256; i++)
            {
                table[i] = i <= TerrainCodeV6.MaxCode
                    ? TerrainV6NavMeta.GetNavCellEncoding((byte)i)
                    : NavConst.Solid;
            }
            return table;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _cache.Clear();
            _kernel.Dispose();
            _plan.Dispose();
        }
    }
}
