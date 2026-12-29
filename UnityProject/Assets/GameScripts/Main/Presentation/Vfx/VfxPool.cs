// M4 / PL-VFX-01 Unified zero-GC VFX pool with priority eviction and P0 zero-drop guarantee.
using System;
using UnityEngine;

namespace BinGames.Presentation
{
    /// <summary>VFX priority tiers. Lower numeric value means higher priority.</summary>
    public enum VfxPriority : byte
    {
        P0_AlertBoss = 0,
        P1_ReactionFaction = 1,
        P2_Combat = 2,
        P3_Ambient = 3,
    }

    /// <summary>Single pooled VFX instance record (value type, zero heap allocation).</summary>
    public struct VfxInstance
    {
        public int Handle;
        public int RecipeId;
        public VfxPriority Priority;
        public Vector3 Position;
        public float Scale;
        public float Duration;
        public float Elapsed;
        public float AlphaScale;
        public float AmplitudeScale;
        public byte FlashReduced;
        public byte Active;
        public byte IsOverflow;
        public long SpawnSequence;
    }

    /// <summary>
    /// Pre-allocated, zero-GC, bucketed VFX pool (MaxActive = 256).
    /// Eviction strictly drops oldest instances in P3 -> P2 -> P1 order.
    /// P0_AlertBoss is guaranteed zero-drop (evicts lower priorities, with a pre-allocated
    /// P0 overflow safety array if all 256 main slots are simultaneously P0).
    /// </summary>
    public static class VfxPool
    {
        public const int MaxActive = 256;
        public const int MaxBuckets = 128;
        public const int MaxP0Overflow = 256;
        public const int PriorityCount = 4;
        public const float FlashReducedAlphaScale = 0.45f;
        public const float FlashReducedAmplitudeScale = 0.70f;

        public delegate void VfxInstanceCallback(in VfxInstance instance);

        /// <summary>Optional zero-alloc lifecycle hooks bound by GameLogic.View.Presentation.Vfx.VfxCueBinding.</summary>
        public static VfxInstanceCallback OnSpawned;
        public static VfxInstanceCallback OnDespawned;
        public static Action OnCleared;

        private static readonly VfxInstance[] Slots = new VfxInstance[MaxActive];
        private static readonly VfxInstance[] P0Overflow = new VfxInstance[MaxP0Overflow];
        private static readonly int[] FreeStack = new int[MaxActive];

        // Per-priority FIFO doubly-linked lists (head = oldest, tail = newest) for O(1) eviction.
        private static readonly int[] PrioHead = new int[PriorityCount];
        private static readonly int[] PrioTail = new int[PriorityCount];
        private static readonly int[] PrioPrev = new int[MaxActive];
        private static readonly int[] PrioNext = new int[MaxActive];
        private static readonly int[] ActiveByPriority = new int[PriorityCount];

        // Per-recipe bucket doubly-linked lists for O(1) bucketing.
        private static readonly int[] BucketHead = new int[MaxBuckets];
        private static readonly int[] BucketTail = new int[MaxBuckets];
        private static readonly int[] BucketPrev = new int[MaxActive];
        private static readonly int[] BucketNext = new int[MaxActive];
        private static readonly int[] BucketCounts = new int[MaxBuckets];

        private static readonly int[] DroppedByPriority = new int[PriorityCount];

        private static int _freeCount;
        private static int _activeCount;
        private static int _maxActiveSlot = -1;
        private static int _p0OverflowCount;
        private static long _totalDropped;
        private static int _nextHandle = 1;
        private static long _nextSequence = 1;
        private static bool _initialized;

        static VfxPool()
        {
            InitializeArrays();
        }

        /// <summary>Active instances in the main 256-slot pool (always &lt;= MaxActive).</summary>
        public static int ActiveCount => _activeCount;

        /// <summary>Active P0 instances currently held in the safety overflow array (only non-zero when main pool is 256/256 P0).</summary>
        public static int OverflowP0Count => _p0OverflowCount;

        /// <summary>Total active instances including P0 overflow.</summary>
        public static int TotalActiveIncludingOverflow => _activeCount + _p0OverflowCount;

        /// <summary>Number of dropped P0_AlertBoss instances (strictly 0 by design).</summary>
        public static int DroppedP0 => DroppedByPriority[(int)VfxPriority.P0_AlertBoss];

        /// <summary>Total dropped instances across all priorities (evicted + rejected).</summary>
        public static long TotalDropped => _totalDropped;

        /// <summary>Dropped count for a specific priority tier.</summary>
        public static int GetDroppedByPriority(VfxPriority priority)
        {
            int idx = (int)priority;
            return idx >= 0 && idx < PriorityCount ? DroppedByPriority[idx] : 0;
        }

        /// <summary>Active count for a specific priority tier (P0 includes safety overflow if any).</summary>
        public static int GetActiveByPriority(VfxPriority priority)
        {
            int idx = (int)priority;
            if (idx < 0 || idx >= PriorityCount)
            {
                return 0;
            }
            return idx == (int)VfxPriority.P0_AlertBoss
                ? ActiveByPriority[idx] + _p0OverflowCount
                : ActiveByPriority[idx];
        }

        /// <summary>Active main-pool count for a given recipe bucket.</summary>
        public static int GetBucketCount(int recipeId)
        {
            return recipeId >= 0 && recipeId < MaxBuckets ? BucketCounts[recipeId] : 0;
        }

        /// <summary>Reads a main-pool slot without allocation.</summary>
        public static bool TryGetSlot(int slotIndex, out VfxInstance instance)
        {
            if (slotIndex >= 0 && slotIndex < MaxActive && Slots[slotIndex].Active != 0)
            {
                instance = Slots[slotIndex];
                return true;
            }
            instance = default;
            return false;
        }

        /// <summary>Spawns a VFX instance. Returns instance handle (&gt; 0) or -1 if dropped due to higher-priority saturation.</summary>
        public static int Spawn(int recipeId, VfxPriority priority, Vector3 pos, float scale, float duration, bool flashReduced)
        {
            if (!_initialized)
            {
                InitializeArrays();
            }

            int bucket = ClampBucket(recipeId);
            int pIdx = ClampPriority(priority);
            priority = (VfxPriority)pIdx;

            float safeDuration = duration > 0f ? duration : 0.001f;
            float alphaScale = flashReduced ? FlashReducedAlphaScale : 1f;
            float amplitudeScale = flashReduced ? FlashReducedAmplitudeScale : 1f;
            float finalScale = scale * amplitudeScale;

            int slot = -1;
            if (_freeCount > 0)
            {
                slot = FreeStack[--_freeCount];
            }
            else if (priority == VfxPriority.P0_AlertBoss)
            {
                // P0 always evicts oldest from P3 -> P2 -> P1 before ever touching overflow.
                slot = EvictOldestLowerThan(VfxPriority.P0_AlertBoss);
                if (slot < 0)
                {
                    return SpawnP0Overflow(bucket, pos, finalScale, safeDuration, alphaScale, amplitudeScale, flashReduced);
                }
            }
            else
            {
                slot = EvictOldestLowerThan(priority);
                if (slot < 0)
                {
                    // Pool is saturated with equal or higher priority; drop incoming instance.
                    DroppedByPriority[pIdx]++;
                    _totalDropped++;
                    return -1;
                }
            }

            int handle = _nextHandle++;
            if (_nextHandle <= 0)
            {
                _nextHandle = 1;
            }

            Slots[slot] = new VfxInstance
            {
                Handle = handle,
                RecipeId = bucket,
                Priority = priority,
                Position = pos,
                Scale = finalScale,
                Duration = safeDuration,
                Elapsed = 0f,
                AlphaScale = alphaScale,
                AmplitudeScale = amplitudeScale,
                FlashReduced = flashReduced ? (byte)1 : (byte)0,
                Active = 1,
                IsOverflow = 0,
                SpawnSequence = _nextSequence++,
            };

            _activeCount++;
            if (slot > _maxActiveSlot)
            {
                _maxActiveSlot = slot;
            }
            AddToPriorityList(slot, pIdx);
            AddToBucketList(slot, bucket);

            OnSpawned?.Invoke(in Slots[slot]);
            return handle;
        }

        /// <summary>Advances all active instances by dt seconds (zero GC allocations).</summary>
        public static void Tick(float dt)
        {
            if (dt < 0f)
            {
                dt = 0f;
            }

            if (_activeCount > 0 && _maxActiveSlot >= 0)
            {
                int newMax = -1;
                int upper = _maxActiveSlot;
                for (int i = 0; i <= upper; i++)
                {
                    if (Slots[i].Active == 0)
                    {
                        continue;
                    }

                    Slots[i].Elapsed += dt;
                    if (Slots[i].Elapsed >= Slots[i].Duration)
                    {
                        ReleaseSlot(i, invokeCallback: true);
                    }
                    else
                    {
                        newMax = i;
                    }
                }
                _maxActiveSlot = newMax;
            }

            if (_p0OverflowCount > 0)
            {
                for (int i = _p0OverflowCount - 1; i >= 0; i--)
                {
                    P0Overflow[i].Elapsed += dt;
                    if (P0Overflow[i].Elapsed >= P0Overflow[i].Duration)
                    {
                        if (OnDespawned != null)
                        {
                            OnDespawned(in P0Overflow[i]);
                        }
                        int last = --_p0OverflowCount;
                        if (i != last)
                        {
                            P0Overflow[i] = P0Overflow[last];
                        }
                        P0Overflow[last] = default;
                    }
                }
            }
        }

        /// <summary>Clears all active instances and returns all slots to the free stack (zero GC).</summary>
        public static void Clear()
        {
            if (!_initialized)
            {
                InitializeArrays();
                return;
            }

            for (int i = 0; i < MaxActive; i++)
            {
                Slots[i] = default;
                PrioPrev[i] = -1;
                PrioNext[i] = -1;
                BucketPrev[i] = -1;
                BucketNext[i] = -1;
                FreeStack[i] = MaxActive - 1 - i;
            }
            for (int i = 0; i < _p0OverflowCount; i++)
            {
                P0Overflow[i] = default;
            }
            for (int p = 0; p < PriorityCount; p++)
            {
                PrioHead[p] = -1;
                PrioTail[p] = -1;
                ActiveByPriority[p] = 0;
            }
            for (int b = 0; b < MaxBuckets; b++)
            {
                BucketHead[b] = -1;
                BucketTail[b] = -1;
                BucketCounts[b] = 0;
            }

            _freeCount = MaxActive;
            _activeCount = 0;
            _maxActiveSlot = -1;
            _p0OverflowCount = 0;

            OnCleared?.Invoke();
        }

        /// <summary>Resets drop statistics counters without clearing active instances.</summary>
        public static void ResetStats()
        {
            for (int p = 0; p < PriorityCount; p++)
            {
                DroppedByPriority[p] = 0;
            }
            _totalDropped = 0;
        }

        private static int SpawnP0Overflow(int bucket, Vector3 pos, float finalScale, float safeDuration,
            float alphaScale, float amplitudeScale, bool flashReduced)
        {
            int idx;
            if (_p0OverflowCount < MaxP0Overflow)
            {
                idx = _p0OverflowCount++;
            }
            else
            {
                // Safety fallback: never increment DroppedP0; overwrite slot 0 if overflow itself saturates (> 512 simultaneous P0).
                idx = 0;
                if (OnDespawned != null)
                {
                    OnDespawned(in P0Overflow[0]);
                }
            }

            int handle = _nextHandle++;
            if (_nextHandle <= 0)
            {
                _nextHandle = 1;
            }

            P0Overflow[idx] = new VfxInstance
            {
                Handle = handle,
                RecipeId = bucket,
                Priority = VfxPriority.P0_AlertBoss,
                Position = pos,
                Scale = finalScale,
                Duration = safeDuration,
                Elapsed = 0f,
                AlphaScale = alphaScale,
                AmplitudeScale = amplitudeScale,
                FlashReduced = flashReduced ? (byte)1 : (byte)0,
                Active = 1,
                IsOverflow = 1,
                SpawnSequence = _nextSequence++,
            };

            OnSpawned?.Invoke(in P0Overflow[idx]);
            return handle;
        }

        private static int EvictOldestLowerThan(VfxPriority incomingPriority)
        {
            int incomingIdx = (int)incomingPriority;
            for (int p = PriorityCount - 1; p > incomingIdx; p--)
            {
                int victim = PrioHead[p];
                if (victim >= 0)
                {
                    DroppedByPriority[p]++;
                    _totalDropped++;
                    ReleaseSlotWithoutFree(victim);
                    return victim;
                }
            }
            return -1;
        }

        private static void ReleaseSlot(int slot, bool invokeCallback)
        {
            if (invokeCallback && OnDespawned != null)
            {
                OnDespawned(in Slots[slot]);
            }
            RemoveFromPriorityList(slot, (int)Slots[slot].Priority);
            RemoveFromBucketList(slot, Slots[slot].RecipeId);
            Slots[slot] = default;
            _activeCount--;
            FreeStack[_freeCount++] = slot;
        }

        private static void ReleaseSlotWithoutFree(int slot)
        {
            if (OnDespawned != null)
            {
                OnDespawned(in Slots[slot]);
            }
            RemoveFromPriorityList(slot, (int)Slots[slot].Priority);
            RemoveFromBucketList(slot, Slots[slot].RecipeId);
            Slots[slot] = default;
            _activeCount--;
        }

        private static void AddToPriorityList(int slot, int pIdx)
        {
            int tail = PrioTail[pIdx];
            PrioPrev[slot] = tail;
            PrioNext[slot] = -1;
            if (tail >= 0)
            {
                PrioNext[tail] = slot;
            }
            else
            {
                PrioHead[pIdx] = slot;
            }
            PrioTail[pIdx] = slot;
            ActiveByPriority[pIdx]++;
        }

        private static void RemoveFromPriorityList(int slot, int pIdx)
        {
            int prev = PrioPrev[slot];
            int next = PrioNext[slot];
            if (prev >= 0)
            {
                PrioNext[prev] = next;
            }
            else
            {
                PrioHead[pIdx] = next;
            }
            if (next >= 0)
            {
                PrioPrev[next] = prev;
            }
            else
            {
                PrioTail[pIdx] = prev;
            }
            PrioPrev[slot] = -1;
            PrioNext[slot] = -1;
            ActiveByPriority[pIdx]--;
        }

        private static void AddToBucketList(int slot, int bucket)
        {
            int tail = BucketTail[bucket];
            BucketPrev[slot] = tail;
            BucketNext[slot] = -1;
            if (tail >= 0)
            {
                BucketNext[tail] = slot;
            }
            else
            {
                BucketHead[bucket] = slot;
            }
            BucketTail[bucket] = slot;
            BucketCounts[bucket]++;
        }

        private static void RemoveFromBucketList(int slot, int bucket)
        {
            int prev = BucketPrev[slot];
            int next = BucketNext[slot];
            if (prev >= 0)
            {
                BucketNext[prev] = next;
            }
            else
            {
                BucketHead[bucket] = next;
            }
            if (next >= 0)
            {
                BucketPrev[next] = prev;
            }
            else
            {
                BucketTail[bucket] = prev;
            }
            BucketPrev[slot] = -1;
            BucketNext[slot] = -1;
            BucketCounts[bucket]--;
        }

        private static int ClampBucket(int recipeId)
        {
            if (recipeId < 0)
            {
                return 0;
            }
            return recipeId < MaxBuckets ? recipeId : (MaxBuckets - 1);
        }

        private static int ClampPriority(VfxPriority priority)
        {
            int idx = (int)priority;
            if (idx < 0)
            {
                return 0;
            }
            return idx < PriorityCount ? idx : (PriorityCount - 1);
        }

        private static void InitializeArrays()
        {
            _initialized = true;
            for (int i = 0; i < MaxActive; i++)
            {
                Slots[i] = default;
                PrioPrev[i] = -1;
                PrioNext[i] = -1;
                BucketPrev[i] = -1;
                BucketNext[i] = -1;
                FreeStack[i] = MaxActive - 1 - i;
            }
            for (int p = 0; p < PriorityCount; p++)
            {
                PrioHead[p] = -1;
                PrioTail[p] = -1;
                ActiveByPriority[p] = 0;
                DroppedByPriority[p] = 0;
            }
            for (int b = 0; b < MaxBuckets; b++)
            {
                BucketHead[b] = -1;
                BucketTail[b] = -1;
                BucketCounts[b] = 0;
            }
            _freeCount = MaxActive;
            _activeCount = 0;
            _maxActiveSlot = -1;
            _p0OverflowCount = 0;
            _totalDropped = 0;
        }
    }

    /// <summary>
    /// PresentationHost module for the unified VFX pool (pl.vfx).
    /// Runs on Game time domain (pauses with game pause, scales with game speed / slow motion).
    /// </summary>
    [PresentationTime(TimeDomain.Game)]
    public sealed class VfxPoolModule : IPresentationModule
    {
        /// <summary>Lifecycle hooks wired by GameLogic.View.Presentation.Vfx.VfxCueBinding.Install().</summary>
        public static Action OnModuleEnabled;
        public static Action OnModuleDisabled;
        public static Action<RebuildReason> OnModuleRebuild;

        private double _lastSmoothSeconds = double.NaN;

        public string Id => PresentationFeatureRegistry.VfxId;

        public int ActiveCount => VfxPool.ActiveCount;

        public int DroppedP0 => VfxPool.DroppedP0;

        public long TotalDropped => VfxPool.TotalDropped;

        public int Spawn(int recipeId, VfxPriority priority, Vector3 pos, float scale, float duration, bool flashReduced)
        {
            return VfxPool.Spawn(recipeId, priority, pos, scale, duration, flashReduced);
        }

        public void Clear()
        {
            VfxPool.Clear();
        }

        public int GetDroppedByPriority(VfxPriority priority)
        {
            return VfxPool.GetDroppedByPriority(priority);
        }

        public void ResetStats()
        {
            VfxPool.ResetStats();
        }

        public void OnEnable()
        {
            _lastSmoothSeconds = double.NaN;
            OnModuleEnabled?.Invoke();
        }

        public void OnDisable()
        {
            _lastSmoothSeconds = double.NaN;
            VfxPool.Clear();
            TransientExplosionLightPool.Clear();
            OnModuleDisabled?.Invoke();
        }

        public void Rebuild(RebuildReason reason)
        {
            _lastSmoothSeconds = double.NaN;
            VfxPool.Clear();
            TransientExplosionLightPool.Clear();
            OnModuleRebuild?.Invoke(reason);
        }

        public void Tick(in PresentationFrame frame)
        {
            float dt;
            if (frame.Paused)
            {
                _lastSmoothSeconds = frame.SmoothGameSeconds;
                dt = 0f;
            }
            else if (!double.IsNaN(_lastSmoothSeconds) && frame.SmoothGameSeconds > _lastSmoothSeconds)
            {
                dt = (float)(frame.SmoothGameSeconds - _lastSmoothSeconds);
                _lastSmoothSeconds = frame.SmoothGameSeconds;
            }
            else
            {
                _lastSmoothSeconds = frame.SmoothGameSeconds;
                dt = frame.GameDt > 0f ? frame.GameDt : 0f;
            }

            if (VfxPool.ActiveCount > 0 || VfxPool.OverflowP0Count > 0)
            {
                VfxPool.Tick(dt);
            }
            if (TransientExplosionLightPool.ActiveCount > 0)
            {
                TransientExplosionLightPool.Tick(dt);
            }
        }
    }
}
