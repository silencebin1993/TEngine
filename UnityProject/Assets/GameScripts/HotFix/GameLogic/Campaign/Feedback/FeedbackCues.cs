using System.Collections.Generic;
using GameLogic.Campaign.Content;
using GameLogic.Settings;
using TEngine;
using UnityEngine;
using GameLogic.Localization;
using AudioType = TEngine.AudioType;

namespace GameLogic.Campaign.Feedback
{
    /// <summary>字幕条上的一行（<see cref="FeedbackCues.ActiveCaptions"/>）。</summary>
    public sealed class FeedbackCaption
    {
        public FeedbackCueId Cue;
        public string Tag;
        public string Text;
        public FeedbackTone Tone;

        /// <summary>同一行在显示期间被重复触发的次数（≥1），字幕条显示为“×N”而不是刷屏。</summary>
        public int Count;

        public float ExpiresAtRealtime;
        internal string Key;
    }

    /// <summary>ER8-CONTENT-01 / AC-AUD-001：玩家反馈时刻的**唯一**出口——一次调用同时产出
    /// 声音（<c>GameModule.Audio</c>）与非声音反馈（字幕条，<c>FeedbackCaptionHudUIToolkit</c> 只读
    /// <see cref="ActiveCaptions"/> 渲染）。玩法代码在状态真正变化的那一刻调用 <see cref="Raise"/>，
    /// 不自己播声音、不自己拼提示条。
    ///
    /// 性能纪律（热更层每帧与敌人数无关）：本类只在“事件发生”时被调用，每次 O(1)；
    /// 高频战斗音按 <see cref="FeedbackCueDef.MinIntervalSeconds"/> 节流，每秒发声数是常数级，
    /// 与单位数量无关。<see cref="Tick"/> 每帧 O(字幕条行数≤5)。
    ///
    /// 可测性：编辑器非 Play（自检/测试）下不碰音频模块，只记录“本应发声”的 sfx id 与字幕，
    /// 供断言 <see cref="LastSfxId"/>/<see cref="CountOf"/>/<see cref="ActiveCaptions"/>；
    /// 这与 <c>WhiteboxComposeProjectileFeedback.LastVfxPrefabName</c> 是同一种做法。</summary>
    public static class FeedbackCues
    {
        public const int MaxVisibleCaptions = 5;

        // 战斗音按与镜头落点的水平距离衰减：近处满音量，远处保底，不会完全听不见自己的部队。
        private const float FullVolumeDistance = 25f;
        private const float FloorVolumeDistance = 70f;
        private const float FloorVolume = 0.3f;

        private static readonly float[] LastPlayRealtime = CreateTimes();
        private static readonly int[] RaiseCounts = new int[(int)FeedbackCueId.Max];
        private static readonly List<FeedbackCaption> Captions = new List<FeedbackCaption>(MaxVisibleCaptions);

        private static int _appliedSettingsRevision = -1;
        private static bool _appliedWhilePlaying;
        private static bool _clipsPreloaded;

        /// <summary>最近一次被触发的时刻（不论是否因节流而没有真正发声）。</summary>
        public static FeedbackCueId LastCue { get; private set; }

        /// <summary>最近一次真正请求播放的音效资源名（节流挡掉的不算）。</summary>
        public static string LastSfxId { get; private set; }

        /// <summary>最近一次写进字幕条的完整文字（含“【标签】”）。</summary>
        public static string LastCaptionText { get; private set; }

        /// <summary>本进程累计的发声请求数。</summary>
        public static int SfxRequestCount { get; private set; }

        /// <summary>字幕条内容每变化一次 +1；HUD 只在它变化时重建显示，平时零开销。</summary>
        public static int CaptionRevision { get; private set; }

        public static IReadOnlyList<FeedbackCaption> ActiveCaptions => Captions;

        /// <summary>带位置的反馈时刻（世界坐标，地面高度 0），供世界特效层（<c>View/FeedbackVfxPresenter</c>）逐条读取——
        /// 玩法代码只报时刻，不直接调特效。</summary>
        public readonly struct PositionalMoment
        {
            public readonly long Sequence;
            public readonly FeedbackCueId Cue;
            public readonly Vector3 Position;
            /// <summary>FG0-ARCH-01：发生在哪个地点（区域 ID）。特效层只画镜头正在观察的地点的时刻——Demo 的远征地点与家园
            /// 坐标重叠，不过滤的话远征里的命中会画在家园画面上。</summary>
            public readonly string SiteId;

            public PositionalMoment(long sequence, FeedbackCueId cue, Vector3 position, string siteId = null)
            {
                Sequence = sequence;
                Cue = cue;
                Position = position;
                SiteId = siteId;
            }
        }

        /// <summary>FG0-ARCH-01：时刻发生的地点（GameRoot 注入：模拟步期间是正在推进的地点，否则是观察中的地点）。</summary>
        public static System.Func<string> SiteProvider;
        /// <summary>FG0-ARCH-01：镜头正在观察的地点（GameRoot 注入）。不在世界里为 null。</summary>
        public static System.Func<string> ObservedSiteProvider;
        public static System.Action<FeedbackCueId, Vector3, string> OnLocatedCue;

        /// <summary>时刻是否发生在镜头正在观察的地点（任一方未知时视为是，保持 Demo 行为）。</summary>
        public static bool IsInObservedSite(string siteId)
        {
            string observed = ObservedSiteProvider?.Invoke();
            return string.IsNullOrEmpty(siteId) || string.IsNullOrEmpty(observed) || siteId == observed;
        }

        private const int MomentCapacity = 64;
        private static readonly PositionalMoment[] Moments = new PositionalMoment[MomentCapacity];
        private static long _momentSequence;

        /// <summary>至今记录过的带位置时刻总数（单调递增，读方据此追；测试重置也不回退）。</summary>
        public static long MomentSequence => _momentSequence;

        /// <summary>把序号大于 <paramref name="afterSequence"/> 的时刻按先后追加到 <paramref name="into"/>。读方落后超过
        /// 缓冲容量时更早的已被覆盖，只给最近一批。返回当前最新序号，下次从这里接着读。</summary>
        public static long ReadMoments(long afterSequence, List<PositionalMoment> into)
        {
            long first = System.Math.Max(afterSequence + 1, _momentSequence - MomentCapacity + 1);
            for (long s = first; s <= _momentSequence; s++)
            {
                into.Add(Moments[(int)(s % MomentCapacity)]);
            }
            return _momentSequence;
        }

        private static void LogMoment(FeedbackCueId cue, Vector3 position)
        {
            _momentSequence++;
            Moments[(int)(_momentSequence % MomentCapacity)] = new PositionalMoment(_momentSequence, cue, position, SiteProvider?.Invoke());
            OnLocatedCue?.Invoke(cue, position, SiteProvider?.Invoke());
        }

        /// <summary>本进程内某个时刻被触发的累计次数（含被节流的）。</summary>
        public static int CountOf(FeedbackCueId id)
        {
            int index = (int)id;
            return index > 0 && index < RaiseCounts.Length ? RaiseCounts[index] : 0;
        }

        public static void Raise(FeedbackCueId cue)
        {
            RaiseInternal(cue, null, null, 1f);
        }

        /// <param name="detail">补充说明（机器编号、失败原因、内容名……），拼在默认正文后。</param>
        public static void Raise(FeedbackCueId cue, string detail)
        {
            RaiseInternal(cue, detail, null, 1f);
        }

        /// <param name="sfxOverride">内容专属音色（通常是 <c>MechanicalContentDef.SfxId</c>）；空则用默认音。</param>
        public static void Raise(FeedbackCueId cue, string detail, string sfxOverride)
        {
            RaiseInternal(cue, detail, sfxOverride, 1f);
        }

        /// <summary>带世界坐标的战斗时刻：音量按与镜头落点的距离衰减（保底 30%）。</summary>
        public static void RaiseAt(FeedbackCueId cue, Vector3 worldPosition, string detail = null, string sfxOverride = null)
        {
            LogMoment(cue, worldPosition);
            RaiseInternal(cue, detail, sfxOverride, DistanceAttenuation(worldPosition), worldPosition);
        }

        /// <summary>FG0-UX-01（FGR-UX-020 定位）：非战斗时刻带上世界坐标——音量、震屏、字幕与 <see cref="Raise(FeedbackCueId, string, string)"/>
        /// 完全一样（不按距离衰减，缺电 / 建成这类提示不该因为镜头在远处就变小声），位置只交给通知中心做“点击定位”。</summary>
        public static void RaiseLocated(FeedbackCueId cue, Vector2 groundPosition, string detail = null, string sfxOverride = null)
        {
            OnLocatedCue?.Invoke(cue, new Vector3(groundPosition.x, 0f, groundPosition.y), SiteProvider?.Invoke());
            RaiseInternal(cue, detail, sfxOverride, 1f, new Vector3(groundPosition.x, 0f, groundPosition.y));
        }

        /// <summary>同 <see cref="RaiseLocated"/>，位置未知（例如对应建筑已不在）时退回不带位置的 <see cref="Raise(FeedbackCueId, string, string)"/>。</summary>
        public static void RaiseLocatedIfKnown(FeedbackCueId cue, Vector2? groundPosition, string detail = null, string sfxOverride = null)
        {
            if (groundPosition.HasValue)
            {
                RaiseLocated(cue, groundPosition.Value, detail, sfxOverride);
            }
            else
            {
                RaiseInternal(cue, detail, sfxOverride, 1f);
            }
        }

        /// <summary>第一座 <paramref name="buildingTypeId"/> 建筑的地面坐标（通知定位用）；没有这类建筑时返回 null。</summary>
        public static Vector2? BuildingPositionOfType(CampaignState state, string buildingTypeId)
        {
            BuildingRecord[] records = state?.BuildingRecords;
            if (records == null)
            {
                return null;
            }
            for (int i = 0; i < records.Length; i++)
            {
                if (records[i] != null && records[i].BuildingTypeId == buildingTypeId)
                {
                    return records[i].Position;
                }
            }
            return null;
        }

        /// <summary>FG0-UX-01：一次时刻涉及多处（例如同一次电网重算里三栋楼一起停机）：字幕与音效只出一次（用合并后的
        /// <paramref name="captionDetail"/>），通知中心按地点逐条记成员——同类在聚合窗口内合并成“N 处缺电”，展开后逐条可定位。</summary>
        public static void RaiseLocatedGroup(FeedbackCueId cue, string captionDetail, IReadOnlyList<string> memberDetails,
            IReadOnlyList<Vector2> memberPositions, string sfxOverride = null)
        {
            RaiseInternal(cue, captionDetail, sfxOverride, 1f, null, notify: false);
            int n = Mathf.Min(memberDetails?.Count ?? 0, memberPositions?.Count ?? 0);
            for (int i = 0; i < n; i++)
            {
                Vector2 p = memberPositions[i];
                GameLogic.Notifications.NotificationCenter.OnCue(cue, memberDetails[i], new Vector3(p.x, 0f, p.y));
            }
        }

        /// <summary>区域逻辑坐标版本：区域记录里的 <c>Vector2</c> 是地面坐标（x, z）。</summary>
        public static void RaiseAt(FeedbackCueId cue, Vector2 groundPosition, string detail = null, string sfxOverride = null)
        {
            var world = new Vector3(groundPosition.x, 0f, groundPosition.y);
            LogMoment(cue, world);
            RaiseInternal(cue, detail, sfxOverride, DistanceAttenuation(world), world);
        }

        /// <summary>字幕里的机器称呼，与各面板一致的“#编号”；找不到记录返回空串。</summary>
        public static string MachineLabel(int logicId)
        {
            return MachineRegistry.TryGetRecord(logicId, out MachineRecord rec) ? MachineNaming.Short(rec) : string.Empty; // FG4-ECO-07：名字同源
        }

        /// <summary>这台机器底盘的专属音色（ChassisCatalog.SfxId，命令确认音按底盘区分）；找不到返回 null。</summary>
        public static string MachineChassisSfx(int logicId)
        {
            // MachineRecord.ChassisId 是机型编号（erc_001 等），先归到底盘类别（chassis_wheel 等）再查音色。
            return MachineRegistry.TryGetRecord(logicId, out MachineRecord rec)
                ? ContentSfx(ChassisCatalog.ResolveArchetype(rec.ChassisId))
                : null;
        }

        /// <summary>家园建筑展示名（字幕用），“home_valley:generator”→“发电机”；查不到返回空串。</summary>
        public static string BuildingLabel(string buildingId)
        {
            // FG4-ECO-05（FGR-ECO-011 改名）：玩家给建筑起了名字时，通知 / 字幕 / 报告都用它。O(建筑数)，只在发通知时。
            BuildingRecord[] records = CampaignSession.Current?.BuildingRecords;
            if (records != null && buildingId != null)
            {
                foreach (BuildingRecord b in records)
                {
                    if (b != null && b.BuildingId == buildingId)
                    {
                        if (!string.IsNullOrEmpty(b.CustomName))
                        {
                            return b.CustomName;
                        }
                        break;
                    }
                }
            }
            string label = MechanicalContentFacade.ResolveWorkOrderTargetLabel(buildingId);
            return label == buildingId ? string.Empty : label;
        }

        /// <summary>建筑类型对应的专属音色（BuildingCatalog.SfxId，完工音按建筑区分）；查不到返回 null。</summary>
        public static string BuildingTypeSfx(string buildingTypeId)
        {
            return ContentSfx(BuildingCatalog.ResolveByBuildingTypeId(buildingTypeId));
        }

        /// <summary>关键物展示名（解析产出表里登记的名字）；查不到回退“关键物”。</summary>
        public static string QuestItemName(string contentId)
        {
            // 核心数据盒不进解析表（Boss 掉落、带回即启用信标配方），单独给名字，不回退成笼统的“关键物”。
            if (contentId == Regions.FoundryOutpostLayout.CoreDataContentId)
            {
                return GameText.Get("feedback.cues.core_data");
            }
            if (contentId == Economy.BlackBoxService.ContentId)
            {
                return GameLogic.Localization.GameText.Get("blackbox.item_name"); // FG5-RND-06：阵亡机器的黑匣子（拾取字幕 / 任务日志）
            }
            return !string.IsNullOrEmpty(contentId)
                   && Regions.HomeValleyAnalysis.YieldTable.TryGetValue(contentId, out Regions.HomeValleyAnalysis.YieldInfo info)
                   && !string.IsNullOrEmpty(info.DisplayName)
                ? info.DisplayName
                : GameText.Get("feedback.cues.key_item");
        }

        /// <summary>内容展示名（字幕用）；找不到返回空串，绝不回退成内部 ID。</summary>
        public static string ContentName(string contentId)
        {
            return !string.IsNullOrEmpty(contentId) && MechanicalContentFacade.TryGet(contentId, out MechanicalContentDef def)
                ? def.DisplayName
                : string.Empty;
        }

        /// <summary>取内容目录里登记的专属音色；内容不存在或刻意不发声（空串）返回 null，
        /// 调用方据此回退到时刻的默认音。</summary>
        public static string ContentSfx(string contentId)
        {
            if (string.IsNullOrEmpty(contentId))
            {
                return null;
            }
            return MechanicalContentFacade.TryGet(contentId, out MechanicalContentDef def) && !string.IsNullOrEmpty(def.SfxId)
                ? def.SfxId
                : null;
        }

        /// <summary>PL-AUD-01：表现层音频钩子（默认 null，不接管时走原 AudioModule 路径）。</summary>
        internal static System.Func<string, AudioType, float, Vector3?, bool> PresentationAudioHook;
        private static Vector3? _hookPosition;

        private static void RaiseInternal(FeedbackCueId cue, string detail, string sfxOverride, float volumeScale, Vector3? position = null,
            bool notify = true)
        {
            FeedbackCueDef def = FeedbackCueCatalog.Get(cue);
            if (def == null)
            {
                return;
            }

            int index = (int)cue;
            RaiseCounts[index]++;
            LastCue = cue;

            float now = Time.realtimeSinceStartup;
            if (def.Shake > 0f)
            {
                // 远处的爆炸震得轻（与音量同一距离衰减）；设置关闭时 ScreenShake 自己拒收。
                ScreenShake.AddTrauma(def.Shake * volumeScale);
            }
            string sfx = string.IsNullOrEmpty(sfxOverride) ? def.SfxId : sfxOverride;
            if (!string.IsNullOrEmpty(sfx) && now - LastPlayRealtime[index] >= def.MinIntervalSeconds)
            {
                LastPlayRealtime[index] = now;
                _hookPosition = position;
                PlayClip(sfx, def.Channel, def.Volume * volumeScale);
            }

            bool showCaption = def.CaptionMode == FeedbackCaptionMode.Always
                || (def.CaptionMode == FeedbackCaptionMode.SubtitlesOnly && GameSettings.SubtitlesEnabled);
            if (showCaption)
            {
                PushCaption(def, ComposeText(def.ResolvedCaption, detail), now);
            }

            // FG0-UX-01（FGR-UX-020）：表里登记过的时刻同时进通知中心（分级、聚合、定位、历史）。
            // 没有映射的高频时刻（开火、命中……）在 OnCue 里按数组下标 O(1) 直接返回。
            if (notify)
            {
                GameLogic.Notifications.NotificationCenter.OnCue(cue, detail, position);
            }
        }

        /// <summary>FG0-UX-01：通知等级提示音（FGR-UX-022）。冷却由通知中心按等级管理，这里只负责走界面音量通道播放。</summary>
        public static void PlayNotificationSound(string sfxId)
        {
            if (!string.IsNullOrEmpty(sfxId))
            {
                PlayClip(sfxId, AudioType.UISound, 1f);
            }
        }

        private static string ComposeText(string caption, string detail)
        {
            if (string.IsNullOrEmpty(detail))
            {
                return caption ?? string.Empty;
            }
            return string.IsNullOrEmpty(caption) ? detail : caption + GameText.Get("emg.enemy.program.sep") + detail;
        }

        private static void PushCaption(FeedbackCueDef def, string text, float now)
        {
            string tag = def.ResolvedTag;
            string key = tag + "|" + text;
            LastCaptionText = string.IsNullOrEmpty(text) ? GameText.Get("feedback.caption.text") + tag + GameText.Get("feedback.caption.text_2") : GameText.Get("feedback.caption.text") + tag + GameText.Get("feedback.caption.text_2") + text;

            for (int i = 0; i < Captions.Count; i++)
            {
                FeedbackCaption existing = Captions[i];
                if (existing.Key == key)
                {
                    existing.Count++;
                    existing.ExpiresAtRealtime = now + def.CaptionSeconds;
                    CaptionRevision++;
                    return;
                }
            }

            if (Captions.Count >= MaxVisibleCaptions)
            {
                Captions.RemoveAt(0);
            }
            Captions.Add(new FeedbackCaption
            {
                Cue = def.Id,
                Tag = tag,
                Text = text,
                Tone = def.Tone,
                Count = 1,
                ExpiresAtRealtime = now + def.CaptionSeconds,
                Key = key,
            });
            CaptionRevision++;
        }

        private static void PlayClip(string sfxId, AudioType channel, float volume)
        {
            LastSfxId = sfxId;
            SfxRequestCount++;
            System.Func<string, AudioType, float, Vector3?, bool> hook = PresentationAudioHook;
            Vector3? pos = _hookPosition;
            _hookPosition = null;
            if (hook != null && hook(sfxId, channel, Mathf.Clamp01(volume), pos))
            {
                return;
            }
            if (!Application.isPlaying)
            {
                return;
            }
            IAudioModule audio = GameModule.Audio;
            audio?.Play(channel, sfxId, false, Mathf.Clamp01(volume), true, true);
        }

        /// <summary>每帧由 <c>GameRoot.OnUpdate</c> 调用：设置变了就把音量推给音频模块、首帧预加载全部音效、
        /// 清掉过期字幕。</summary>
        public static void Tick()
        {
            // 同时比较“当时是否在 Play”：关闭域重载进 Play 时静态字段会从编辑器态带过来，
            // 编辑器里（自检）记下的版本号不代表音频模块真的被设置过。
            if (_appliedSettingsRevision != GameSettings.Revision || _appliedWhilePlaying != Application.isPlaying
                || _appliedFocusRevision != FocusPolicy.Revision)
            {
                ApplyAudioSettings();
            }
            if (!_clipsPreloaded)
            {
                PreloadClips();
            }

            if (Captions.Count == 0)
            {
                return;
            }
            float now = Time.realtimeSinceStartup;
            for (int i = Captions.Count - 1; i >= 0; i--)
            {
                if (Captions[i].ExpiresAtRealtime <= now)
                {
                    Captions.RemoveAt(i);
                    CaptionRevision++;
                }
            }
        }

        /// <summary>设置层（<see cref="GameSettings"/>）是音量的唯一真相：主音量→AudioListener，
        /// 音乐/音效/界面音量→对应混音分类。框架启动流程读的是它自己的一套 PlayerPrefs 键，
        /// 这里在其之后覆盖，保证“设置面板拖滑条”真实改变听到的音量。</summary>
        private static void ApplyAudioSettings()
        {
            // 先读值（首次读会触发设置读盘并让 Revision 前进），再记下已应用的版本号，
            // 否则首帧会因为“读盘让版本号 +1”而白白多应用一次。
            float master = GameSettings.MasterVolume;
            float music = GameSettings.MusicVolume;
            float sfx = GameSettings.SfxVolume;
            float ui = GameSettings.UiVolume;
            ComputeVolumes(out master, out float ambient);
            _appliedSettingsRevision = GameSettings.Revision;
            _appliedFocusRevision = FocusPolicy.Revision;
            _appliedWhilePlaying = Application.isPlaying;
            if (!Application.isPlaying)
            {
                return;
            }
            IAudioModule audio = GameModule.Audio;
            if (audio == null)
            {
                return;
            }
            audio.Volume = master;
            audio.MusicVolume = music;
            audio.SoundVolume = sfx;
            audio.UISoundVolume = ui;
            audio.VoiceVolume = ambient; // FG15-UX-01：“环境”音量走音频模块的第四个分类（AudioType.Voice），环境类时刻在这个分类上播放。
        }

        private static int _appliedFocusRevision = -1;

        /// <summary>FG15-UX-01：实际推给音频模块的总音量与环境音量（失焦且设置了“失焦时静音”时总音量为 0，玩家的音量设置不变）。纯函数，自检直接断言。</summary>
        public static void ComputeVolumes(out float master, out float ambient)
        {
            master = FocusPolicy.AudioMuted ? 0f : GameSettings.MasterVolume;
            ambient = GameSettings.AmbientVolume;
        }

        /// <summary>自检用：当前已推给音频模块的设置版本号是否追上了设置层。</summary>
        public static bool AudioSettingsInSync =>
            _appliedSettingsRevision == GameSettings.Revision && _appliedWhilePlaying == Application.isPlaying;

        private static bool IsDefaultPackageReady()
        {
            return GameModule.Resource != null
                && YooAsset.YooAssets.Initialized
                && !string.IsNullOrEmpty(GameModule.Resource.DefaultPackageName)
                && YooAsset.YooAssets.TryGetPackage(GameModule.Resource.DefaultPackageName) is { InitializeStatus: YooAsset.EOperationStatus.Succeed };
        }

        private static void PreloadClips()
        {
            if (!Application.isPlaying)
            {
                return; // 编辑器非 Play 不置标记，进 Play 后照常预加载。
            }
            IAudioModule audio = GameModule.Audio;
            if (audio == null || !IsDefaultPackageReady())
            {
                return;
            }
            _clipsPreloaded = true;
            PreloadIntoPool(audio, CollectAllSfxIds());
        }

        /// <summary>
        /// FG-GAP-092（FG4-ECO-01 顺带修）：开局音效预热。不用框架的 <c>PutInAudioPool</c>——它在发起加载时查一次“池里没有”，
        /// 回调里却用 <c>Dictionary.Add</c> 放进池；机器忙时玩家先点了按钮，播放路径（<c>AudioAgent</c> 用 <c>TryAdd</c>）抢先把同一个音效放进池，
        /// 预热回调再 Add 就抛“An item with the same key has already been added”。这里改为回调时再查一次：池里已经有了就释放这份句柄（成对释放），
        /// 没有才放进去。Assets/TEngine 视为只读，不改框架。
        /// </summary>
        public static int PreloadIntoPool(IAudioModule audio, List<string> ids)
        {
            if (audio?.AudioClipPool == null || ids == null || GameModule.Resource == null)
            {
                return 0;
            }
            // 与框架 PutInAudioPool 的“Unity 音频已禁用就不预加载”等价：框架在 _bUnityAudioDisabled 时让 Enable 恒为 false（本工程不写 Enable）。
            if (!audio.Enable)
            {
                return 0;
            }
            int started = 0;
            foreach (string path in ids)
            {
                if (string.IsNullOrEmpty(path) || audio.AudioClipPool.ContainsKey(path))
                {
                    continue;
                }
                YooAsset.AssetHandle handle = GameModule.Resource.LoadAssetAsyncHandle<AudioClip>(path);
                if (handle == null)
                {
                    continue;
                }
                started++;
                handle.Completed += h => AddOrRelease(audio.AudioClipPool, path, h, x => x.Dispose());
            }
            return started;
        }

        /// <summary>预热回调：池里还没有这个键才放进去（返回 true）；播放路径已经先放进池（或池已清空）时释放这份句柄（返回 false），不抛异常。</summary>
        public static bool AddOrRelease<T>(Dictionary<string, T> pool, string path, T handle, System.Action<T> release)
        {
            if (pool != null && !pool.ContainsKey(path))
            {
                pool.Add(path, handle);
                PreloadAdded++;
                return true;
            }
            release?.Invoke(handle);
            PreloadDuplicatesReleased++;
            return false;
        }

        /// <summary>预热放进池的条数 / 撞上播放路径先放进池而释放的条数（自检与冒烟读点）。</summary>
        public static int PreloadAdded { get; private set; }
        public static int PreloadDuplicatesReleased { get; private set; }

        /// <summary>本表与六大内容目录里全部非空音效名（去重）。自检用它逐个核对音频文件存在。</summary>
        public static List<string> CollectAllSfxIds()
        {
            var ids = new List<string>();
            foreach (FeedbackCueDef def in FeedbackCueCatalog.All)
            {
                AddUnique(ids, def.SfxId);
            }
            foreach (MechanicalContentDef def in MechanicalContentFacade.All.Values)
            {
                AddUnique(ids, def.SfxId);
            }
            return ids;
        }

        private static void AddUnique(List<string> ids, string id)
        {
            if (!string.IsNullOrEmpty(id) && !ids.Contains(id))
            {
                ids.Add(id);
            }
        }

        private static float DistanceAttenuation(Vector3 worldPosition)
        {
            // FG0-ARCH-01：镜头不在事件所在的地点——这不是“画面里远处”的声音，按最远距离的保底音量播（字幕与通知照常）。
            if (!IsInObservedSite(SiteProvider?.Invoke()))
            {
                return FloorVolume;
            }
            Camera cam = Camera.main;
            if (cam == null)
            {
                return 1f;
            }
            Transform t = cam.transform;
            Vector3 origin = BinGames.Sim.ViewOrigin.ToWorld(t.position); // FG15-SYS-02：镜头画面坐标 → 世界坐标，再与世界坐标的提示点比距离
            Vector3 forward = t.forward;
            Vector3 focus = origin;
            if (forward.y < -0.01f)
            {
                float along = -origin.y / forward.y;
                focus = origin + forward * along;
            }
            float dx = worldPosition.x - focus.x;
            float dz = worldPosition.z - focus.z;
            float distance = Mathf.Sqrt(dx * dx + dz * dz);
            if (distance <= FullVolumeDistance)
            {
                return 1f;
            }
            float k = Mathf.Clamp01((distance - FullVolumeDistance) / (FloorVolumeDistance - FullVolumeDistance));
            return Mathf.Lerp(1f, FloorVolume, k);
        }

        private static float[] CreateTimes()
        {
            var times = new float[(int)FeedbackCueId.Max];
            for (int i = 0; i < times.Length; i++)
            {
                times[i] = -9999f;
            }
            return times;
        }

        /// <summary>测试/自检专用：清空计数、节流与字幕，保证用例之间互不影响。</summary>
        public static void ResetForTests()
        {
            for (int i = 0; i < RaiseCounts.Length; i++)
            {
                RaiseCounts[i] = 0;
                LastPlayRealtime[i] = -9999f;
            }
            Captions.Clear();
            CaptionRevision++;
            LastCue = FeedbackCueId.None;
            LastSfxId = null;
            LastCaptionText = null;
            SfxRequestCount = 0;
        }
    }
}
