// M5 / PL-EVT-01 Central world events presentation module coordinating all 8 event visuals.
using System;
using System.Collections.Generic;
using BinGames.Presentation;
using Cysharp.Threading.Tasks;
using GameLogic.Campaign;
using GameLogic.Settings;

namespace GameLogic.View.Presentation.Events
{
    /// <summary>
    /// PresentationHost module managing all 8 M5 world event visuals (feature switch: <see cref="PresentationFeatureRegistry.EventsId"/>).
    /// Runs on Game time domain. Zero GC allocations when idle (no active events).
    /// </summary>
    [PresentationTime(TimeDomain.Game)]
    public sealed class WorldEventsPresentationModule : IPresentationModule
    {
        private readonly List<IWorldEventVisual> _visuals = new List<IWorldEventVisual>(8);
        private readonly WorldEventSubFlags _subFlags;
        private readonly CampaignWorldEventsSync _campaignSync = new CampaignWorldEventsSync();
        private double _lastSmoothSeconds = double.NaN;
        private bool _enabled;
        private bool _prefabsPreloadStarted;

        public WorldEventsPresentationModule()
        {
            _subFlags = new WorldEventSubFlags(HandleSubFlagChanged);

            Worm = new WormEventVisual();
            Ghost = new SignalGhostVisual();
            Orbital = new OrbitalDropVisual();
            Caravan = new CaravanEventVisual();

            RegisterVisual(Worm);
            RegisterVisual(Ghost);
            RegisterVisual(Orbital);
            RegisterVisual(Caravan);

            EventsBRegistry.RegisterAll(this);
        }

        public static WorldEventsPresentationModule ActiveInstance { get; private set; }

        public static int TotalActiveObjectCount => ActiveInstance != null ? ActiveInstance.ActiveObjectCount : 0;

        public string Id => PresentationFeatureRegistry.EventsId;

        public WorldEventSubFlags SubFlags => _subFlags;
        public WormEventVisual Worm { get; }
        public SignalGhostVisual Ghost { get; }
        public OrbitalDropVisual Orbital { get; }
        public CaravanEventVisual Caravan { get; }

        public IReadOnlyList<IWorldEventVisual> Visuals => _visuals;
        public int RegisteredVisualCount => _visuals.Count;

        public int ActiveObjectCount
        {
            get
            {
                int sum = 0;
                int count = _visuals.Count;
                for (int i = 0; i < count; i++)
                {
                    sum += _visuals[i].ActiveObjectCount;
                }
                return sum;
            }
        }

        /// <summary>Static toggle for any of the 8 event sub-switches; turning off clears residual objects immediately.</summary>
        public static void SetSubEnabled(string eventId, bool enabled)
        {
            ActiveInstance?.SetVisualEnabled(eventId, enabled);
        }

        /// <summary>Static query for any of the 8 event sub-switches.</summary>
        public static bool IsSubEnabled(string eventId)
        {
            return ActiveInstance != null && ActiveInstance.IsVisualEnabled(eventId);
        }

        /// <summary>Static lookup for a registered visual by concrete type on the active module instance.</summary>
        public static T GetVisual<T>() where T : class, IWorldEventVisual
        {
            return ActiveInstance != null ? ActiveInstance.FindVisual<T>() : null;
        }

        /// <summary>Registers an event visual (idempotent by EventId) and syncs its enabled state with SubFlags.</summary>
        public void RegisterVisual(IWorldEventVisual visual)
        {
            if (visual == null || string.IsNullOrEmpty(visual.EventId))
            {
                return;
            }
            for (int i = 0; i < _visuals.Count; i++)
            {
                if (string.Equals(_visuals[i].EventId, visual.EventId, StringComparison.Ordinal))
                {
                    return;
                }
            }
            visual.Enabled = _enabled && _subFlags.IsEnabled(visual.EventId);
            _visuals.Add(visual);
        }

        public T FindVisual<T>() where T : class, IWorldEventVisual
        {
            int count = _visuals.Count;
            for (int i = 0; i < count; i++)
            {
                if (_visuals[i] is T typed)
                {
                    return typed;
                }
            }
            return null;
        }

        public IWorldEventVisual FindVisualById(string eventId)
        {
            if (string.IsNullOrEmpty(eventId))
            {
                return null;
            }
            int count = _visuals.Count;
            for (int i = 0; i < count; i++)
            {
                if (string.Equals(_visuals[i].EventId, eventId, StringComparison.Ordinal))
                {
                    return _visuals[i];
                }
            }
            return null;
        }

        public void SetVisualEnabled(string eventId, bool enabled)
        {
            _subFlags.SetEnabled(eventId, enabled);
            ApplySubFlag(eventId, enabled);
        }

        public bool IsVisualEnabled(string eventId)
        {
            return _subFlags.IsEnabled(eventId);
        }

        public void OnEnable()
        {
            _enabled = true;
            _prefabsPreloadStarted = false;
            _lastSmoothSeconds = double.NaN;
            ActiveInstance = this;
            _campaignSync.Reset();
            SyncAllVisualEnabledStates();
        }

        public void OnDisable()
        {
            _enabled = false;
            _prefabsPreloadStarted = false;
            _lastSmoothSeconds = double.NaN;
            ClearAll();
            if (ReferenceEquals(ActiveInstance, this))
            {
                ActiveInstance = null;
            }
        }

        public void Rebuild(RebuildReason reason)
        {
            _lastSmoothSeconds = double.NaN;
            if (reason == RebuildReason.Settings)
            {
                SyncAllVisualEnabledStates();
                return;
            }
            ClearAll();
            if (_enabled)
            {
                SyncAllVisualEnabledStates();
            }
        }

        public void Tick(in PresentationFrame frame)
        {
            if (!_enabled || !frame.InWorld || frame.Paused)
            {
                _lastSmoothSeconds = frame.SmoothGameSeconds;
                return;
            }

            if (!_prefabsPreloadStarted && UnityEngine.Application.isPlaying)
            {
                _prefabsPreloadStarted = true;
                WorldEventVisualBase.PreloadFormalPrefabsAsync().Forget();
            }

            double now = frame.SmoothGameSeconds;
            float dt;
            if (!double.IsNaN(_lastSmoothSeconds) && now > _lastSmoothSeconds)
            {
                dt = (float)(now - _lastSmoothSeconds);
            }
            else
            {
                dt = frame.GameDt > 0f ? frame.GameDt : 0f;
            }
            _lastSmoothSeconds = now;

            if (CampaignSession.Current != null)
            {
                _campaignSync.Sync(this, CampaignSession.Current, now);
            }

            PresentationAccessBridge.Sync();
            bool flashReduced = PresentationAccess.FlashReduction;
            int count = _visuals.Count;
            for (int i = 0; i < count; i++)
            {
                IWorldEventVisual v = _visuals[i];
                if (v.ActiveObjectCount > 0)
                {
                    v.Tick(now, dt, flashReduced);
                }
            }
        }

        /// <summary>Clears all 8 registered visuals and destroys the shared [WorldEvents] root and resources.</summary>
        public void ClearAll()
        {
            _campaignSync.Reset();
            int count = _visuals.Count;
            for (int i = 0; i < count; i++)
            {
                _visuals[i].Clear();
            }
            WorldEventVisualBase.DestroyEventsRoot();
            WorldEventVisualBase.ReleaseSharedResources();
        }

        private void HandleSubFlagChanged(string eventId, bool enabled)
        {
            ApplySubFlag(eventId, enabled);
        }

        private void ApplySubFlag(string eventId, bool enabled)
        {
            IWorldEventVisual v = FindVisualById(eventId);
            if (v == null)
            {
                return;
            }
            bool want = _enabled && enabled;
            v.Enabled = want;
            if (!want)
            {
                v.Clear();
            }
        }

        private void SyncAllVisualEnabledStates()
        {
            int count = _visuals.Count;
            for (int i = 0; i < count; i++)
            {
                IWorldEventVisual v = _visuals[i];
                bool want = _enabled && _subFlags.IsEnabled(v.EventId);
                v.Enabled = want;
                if (!want)
                {
                    v.Clear();
                }
            }
        }
    }
}
