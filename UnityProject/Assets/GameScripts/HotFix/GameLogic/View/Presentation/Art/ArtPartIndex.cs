using System;
using System.Collections.Generic;
using UnityEngine;

namespace GameLogic.View.Presentation.Art
{
    /// <summary>三段键 (socketId, assetId, partId)（PL-ART-01）。</summary>
    public readonly struct ArtPartKey : IEquatable<ArtPartKey>
    {
        public readonly string SocketId;
        public readonly string AssetId;
        public readonly string PartId;

        public ArtPartKey(string socketId, string assetId, string partId)
        {
            SocketId = socketId ?? string.Empty;
            AssetId = assetId ?? string.Empty;
            PartId = partId ?? string.Empty;
        }

        public bool Equals(ArtPartKey other)
        {
            return string.Equals(SocketId, other.SocketId, StringComparison.Ordinal)
                   && string.Equals(AssetId, other.AssetId, StringComparison.Ordinal)
                   && string.Equals(PartId, other.PartId, StringComparison.Ordinal);
        }

        public override bool Equals(object obj) => obj is ArtPartKey other && Equals(other);

        public override int GetHashCode()
        {
            unchecked
            {
                int h = 17;
                h = h * 31 + StringComparer.Ordinal.GetHashCode(SocketId);
                h = h * 31 + StringComparer.Ordinal.GetHashCode(AssetId);
                h = h * 31 + StringComparer.Ordinal.GetHashCode(PartId);
                return h;
            }
        }

        public override string ToString() => $"({SocketId}, {AssetId}, {PartId})";
    }

    /// <summary>
    /// 部件三段键索引：(socketId, assetId, partId) -> Transform。
    /// 主体固定 socketId = "root"，武器固定 "skt_weapon"，结构模块固定 "skt_mod_*"。
    /// 明确拒绝裸 part_id 查询并返回 ART_BARE_PART_KEY_REJECTED。
    /// </summary>
    public sealed class ArtPartIndex
    {
        public const string RootSocketId = "root";
        public const string WeaponSocketId = "skt_weapon";

        private readonly Dictionary<ArtPartKey, Transform> _map = new Dictionary<ArtPartKey, Transform>();

        public int Count => _map.Count;
        public IReadOnlyDictionary<ArtPartKey, Transform> Entries => _map;

        public void Clear()
        {
            _map.Clear();
        }

        public void Register(string socketId, string assetId, string partId, Transform transform)
        {
            if (transform == null || string.IsNullOrEmpty(socketId) || string.IsNullOrEmpty(assetId) || string.IsNullOrEmpty(partId))
            {
                return;
            }

            _map[new ArtPartKey(socketId, assetId, partId)] = transform;
        }

        /// <summary>递归索引实例下所有包含 MeshFilter 的节点（含实例根自身）。</summary>
        public int IndexHierarchy(string socketId, string assetId, Transform instanceRoot)
        {
            if (instanceRoot == null)
            {
                return 0;
            }

            int added = 0;
            MeshFilter[] filters = instanceRoot.GetComponentsInChildren<MeshFilter>(true);
            for (int i = 0; i < filters.Length; i++)
            {
                MeshFilter mf = filters[i];
                if (mf == null)
                {
                    continue;
                }

                string partId = mf.gameObject.name;
                if (string.IsNullOrEmpty(partId))
                {
                    continue;
                }

                _map[new ArtPartKey(socketId, assetId, partId)] = mf.transform;
                added++;
            }

            return added;
        }

        public bool TryGet(string socketId, string assetId, string partId, out Transform transform)
        {
            if (string.IsNullOrEmpty(socketId) || string.IsNullOrEmpty(assetId) || string.IsNullOrEmpty(partId))
            {
                transform = null;
                return false;
            }

            return _map.TryGetValue(new ArtPartKey(socketId, assetId, partId), out transform) && transform != null;
        }

        /// <summary>严禁裸 part_id 查找：一律拒绝并返回 ART_BARE_PART_KEY_REJECTED。</summary>
        public bool TryGetByBarePartId(string barePartId, out Transform transform, out string reason)
        {
            transform = null;
            reason = ArtResolveReason.BarePartKeyRejected;
            return false;
        }
    }
}
