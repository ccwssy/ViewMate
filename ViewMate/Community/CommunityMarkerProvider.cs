using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Logging;
using ViewMate.Common;
using ViewMate.IntroSkip;
using ViewMate.Properties;

namespace ViewMate.Community
{
    /// <summary>
    /// 社区数据写入器：同一条 Emby 元数据刷新管线里的**后置** provider
    /// （<c>ICustomMetadataProvider</c>，在 ffprobe 之后、SaveItem/SaveChapters 之前被调用，
    /// 拿得到 BaseItem 与 LibraryOptions），负责：
    ///   1) 内嵌章节名映射 → 追加 <c>#VMCH</c> 标记（纯 C# 接口，不用 Harmony）；
    ///   2) 社区查询 → 追加 <c>#VMDB</c> 标记（三闸门 + 锁定集豁免）；
    ///   3) 把该集**已有的插件标记行**（#ECS / #VMDB / #VMCH）并回即将交给 SaveChapters 的列表，
    ///      避免 Emby 的「先 DELETE 再全量 INSERT」把插件标记抹掉（自愈要 10 分钟才补回）。
    /// 只有真的要新增标记时才把 Chapters 交回去并返回 MetadataImport ——
    /// 没有任何可写内容时保持原样（返回 None），绝不额外触发 SaveChapters。
    /// 日志规范：逐条写入/跳过/未命中 Debug；同库同类型的「未勾选 Provider」缺口每窗口最多汇总 1 条 Info。
    /// </summary>
    internal sealed class CommunityMarkerProvider :
        ICustomMetadataProvider<Movie>,
        ICustomMetadataProvider<Episode>,
        IHasItemChangeWithItemResultMonitor
    {
        internal const string ProviderName = "ViewMate — 社区标记";

        /// <summary>单集单轮最多追加的标记行（防御性上限）。</summary>
        private const int MaxMarkersPerItem = 8;

        /// <summary>同一库/types 的「未勾选 ViewMate Provider」缺口提示最短间隔（每窗口最多 1 条 Info）。</summary>
        private static readonly TimeSpan MissingFetcherNoticeInterval = TimeSpan.FromHours(1);

        /// <summary>库选项判断异常（版本差异兜底）的 Warn 最短间隔。</summary>
        private static readonly TimeSpan FetcherCheckWarnInterval = TimeSpan.FromHours(1);

        private static readonly object NoticeGate = new object();
        private static readonly Dictionary<string, DateTime> NoticeAtUtc = new Dictionary<string, DateTime>(StringComparer.Ordinal);

        private static ILogger Logger => Plugin.Instance?.Logger;

        public string Name => ProviderName;

        public bool HasChanged(
            BaseMetadataResult itemResult,
            LibraryOptions libraryOptions,
            MetadataRefreshOptions options,
            IDirectoryService directoryService)
        {
            // 总开关关 → 完全不参与（省掉每次刷新的空转）。
            return CommunityOptions.DataEnabled;
        }

        public Task<ItemUpdateType> FetchAsync(
            MetadataResult<Movie> itemResult,
            MetadataRefreshOptions options,
            LibraryOptions libraryOptions,
            CancellationToken cancellationToken)
        {
            return ApplyAsync(itemResult, libraryOptions, cancellationToken);
        }

        public Task<ItemUpdateType> FetchAsync(
            MetadataResult<Episode> itemResult,
            MetadataRefreshOptions options,
            LibraryOptions libraryOptions,
            CancellationToken cancellationToken)
        {
            return ApplyAsync(itemResult, libraryOptions, cancellationToken);
        }

        private static async Task<ItemUpdateType> ApplyAsync<TItem>(
            MetadataResult<TItem> itemResult,
            LibraryOptions libraryOptions,
            CancellationToken cancellationToken)
            where TItem : BaseItem
        {
            try
            {
                var item = itemResult?.Item;
                if (item == null || item.InternalId <= 0 || !CommunityOptions.DataEnabled)
                {
                    return ItemUpdateType.None;
                }

                // 锁定/抑制的集永久豁免：既不查社区，也不写 #VMCH。
                var protectedItem = IntroMarkerOverrides.IsProtected(item.InternalId);

                var chapters = itemResult.Chapters ?? new List<ChapterInfo>();
                var changed = false;

                if (!protectedItem)
                {
                    var embedded = EmbeddedChapterMap.BuildMarkers(
                        chapters,
                        item.RunTimeTicks ?? 0,
                        IntroSkipDefaults.MaxIntroDurationSeconds);

                    var appended = 0;
                    foreach (var marker in embedded)
                    {
                        if (appended >= MaxMarkersPerItem)
                        {
                            break;
                        }

                        // 同名同类型的 #VMCH 已存在则跳过（幂等）。
                        if (chapters.Any(c => c.MarkerType == marker.MarkerType
                                              && string.Equals(c.Name, marker.Name, StringComparison.Ordinal)))
                        {
                            continue;
                        }

                        chapters.Add(marker);
                        appended++;
                    }

                    if (appended > 0)
                    {
                        changed = true;
                        Logger?.Debug(
                            "[Community] 内嵌章节映射写入 {0} 行（#VMCH）：{1}",
                            appended,
                            item.Name);
                    }
                }

                if (await ApplyCommunityAsync(item, chapters, libraryOptions, cancellationToken).ConfigureAwait(false))
                {
                    changed = true;
                }

                // 已有章节并回：Emby 的 SaveChapters 是「DELETE 该 ItemId 全部行 + 全量 INSERT」，
                // 且视频条目在纯元数据刷新时 result.Chapters 里只有本 provider 追加的内容 ——
                // 必须把该集 Chapters3 里现有的**全部**章节（普通章节 + #ECS / #VMDB / #VMCH）
                // 一起交回去，否则首次写入会把普通章节整表抹掉。
                // 返回值只反映插件标记是否有新增：普通章节并回是内容修正，不单独触发写库。
                if (MergeExistingChapters(item, chapters))
                {
                    changed = true;
                }

                if (!changed)
                {
                    return ItemUpdateType.None;
                }

                chapters.Sort((a, b) => a.StartPositionTicks.CompareTo(b.StartPositionTicks));

                // Emby 4.10 的 MetadataService.SaveItem 只看 result.Chapters 是否非 null 就调
                // SaveChapters，而 SaveChapters 内对 result.MediaStreams 直接 FirstOrDefault、不判空
                // （MediaStreams 只有 ffprobe 那条 probe 路径才会填，纯元数据刷新时保持 null）。
                // 视频条目的 result.Chapters 本来恒为 null，是这里写标记把闸门打开的 ——
                // 不补媒体流，整个条目的元数据保存会被 ArgumentNullException 打断
                // （日志表现为 Error refreshing item + SaveChapters 栈）。
                if (itemResult.MediaStreams == null)
                {
                    itemResult.MediaStreams = GetStoredMediaStreams(item);
                }

                itemResult.Chapters = chapters;
                return ItemUpdateType.MetadataImport;
            }
            catch (Exception ex)
            {
                // Provider 异常绝不上抛：刷新流程必须走完。
                Logger?.Debug("[Community] provider 跳过（{0}）：{1}", typeof(TItem).Name, ex.Message);
                return ItemUpdateType.None;
            }
        }

        /// <summary>
        /// 查询侧：三闸门（Options 总开关+获取 / 库勾选 / 本地缺片段）+ 锁定集豁免。
        /// 返回是否真的写入了 #VMDB 行。
        /// </summary>
        private static async Task<bool> ApplyCommunityAsync(
            BaseItem item,
            List<ChapterInfo> chapters,
            LibraryOptions libraryOptions,
            CancellationToken cancellationToken)
        {
            if (!CommunityOptions.FetchEnabled)
            {
                return false;
            }

            if (IntroMarkerOverrides.IsProtected(item.InternalId))
            {
                return false;
            }

            var missing = CommunityIdentityFactory.GetMissingSegments(item);
            if (!missing.NeedIntro && !missing.NeedCredits)
            {
                return false;
            }

            // 闸门 2：库的「元数据下载器」勾选。两个源都没勾选 → 记一条 Info 便于诊断后直接返回。
            var enabledSources = new List<string>();
            foreach (var candidate in new[] { CommunitySources.TheIntroDb, CommunitySources.IntroDb })
            {
                if (IsFetcherEnabled(item, libraryOptions, candidate))
                {
                    enabledSources.Add(candidate);
                }
            }

            if (enabledSources.Count == 0)
            {
                ReportMissingProviderSkip(item.Name, ResolveLibraryKey(item), item.GetType().Name, libraryOptions, Logger, DateTime.UtcNow);
                return false;
            }

            var written = false;
            foreach (var source in enabledSources)
            {

                var identity = item is Episode episode
                    ? CommunityIdentityFactory.ForEpisode(episode, source)
                    : CommunityIdentityFactory.ForMovie(item as Movie, source);

                if (identity == null)
                {
                    continue;
                }

                var apiKey = string.Equals(source, CommunitySources.IntroDb, StringComparison.Ordinal)
                    ? CommunityOptions.IntroDbKey
                    : CommunityOptions.TheIntroDbKey;

                var result = await CommunityApiClient.QueryAsync(identity, apiKey, Logger, cancellationToken)
                    .ConfigureAwait(false);

                if (result == null || !result.Found)
                {
                    continue;
                }

                // 写前逐段校验（同一口径）：start ≥ 0、intro 成对且 end > start、
                // credits start < 片长；任一不满足 → 该段丢弃、不写、Info 一条日志。
                if (missing.NeedIntro && result.IntroStartTicks.HasValue && result.IntroEndTicks.HasValue)
                {
                    var start = result.IntroStartTicks.Value;
                    var end = result.IntroEndTicks.Value;
                    if (start >= 0 && end > start)
                    {
                        RemoveOurs(chapters, MarkerType.IntroStart, ChapterMarkerApi.MarkerSuffix);
                        RemoveOurs(chapters, MarkerType.IntroEnd, ChapterMarkerApi.MarkerSuffix);
                        RemoveOurs(chapters, MarkerType.IntroStart, EmbeddedChapterMap.Suffix);
                        RemoveOurs(chapters, MarkerType.IntroEnd, EmbeddedChapterMap.Suffix);
                        chapters.Add(new ChapterInfo
                        {
                            Name = MarkerType.IntroStart + CommunityMarkerSuffix,
                            MarkerType = MarkerType.IntroStart,
                            StartPositionTicks = start,
                        });
                        chapters.Add(new ChapterInfo
                        {
                            Name = MarkerType.IntroEnd + CommunityMarkerSuffix,
                            MarkerType = MarkerType.IntroEnd,
                            StartPositionTicks = end,
                        });
                        written = true;
                        Logger?.Debug("[Community] 写入社区片头（#VMDB，{0}）：{1}", source, identity.Title);
                    }
                    else
                    {
                        Logger?.Debug("[Community] 丢弃越界片头段（{0}）：{1}", source, identity.Title);
                    }
                }

                if (missing.NeedCredits && result.CreditsStartTicks.HasValue)
                {
                    var credits = result.CreditsStartTicks.Value;
                    var runtime = item.RunTimeTicks ?? 0;
                    if (credits > 0 && (runtime <= 0 || credits < runtime))
                    {
                        RemoveOurs(chapters, MarkerType.CreditsStart, ChapterMarkerApi.MarkerSuffix);
                        RemoveOurs(chapters, MarkerType.CreditsStart, EmbeddedChapterMap.Suffix);
                        chapters.Add(new ChapterInfo
                        {
                            Name = MarkerType.CreditsStart + CommunityMarkerSuffix,
                            MarkerType = MarkerType.CreditsStart,
                            StartPositionTicks = credits,
                        });
                        written = true;
                        Logger?.Debug("[Community] 写入社区片尾（#VMDB，{0}）：{1}", source, identity.Title);
                    }
                    else
                    {
                        Logger?.Debug("[Community] 丢弃越界片尾段（{0}）：{1}", source, identity.Title);
                    }
                }

                // 一侧拿到就不再问下一家（避免两库值互相覆盖）。
                if (written)
                {
                    break;
                }
            }

            return written;
        }

        internal const string CommunityMarkerSuffix = "#VMDB";

        internal static readonly string[] PluginSuffixes =
        {
            ChapterMarkerApi.MarkerSuffix,
            CommunityMarkerSuffix,
            EmbeddedChapterMap.Suffix,
        };

        /// <summary>库选项的「元数据下载器」闸门：与 Emby 自己的 IsMetadataFetcherEnabled 同源判断。</summary>
        private static bool IsFetcherEnabled(BaseItem item, LibraryOptions libraryOptions, string source)
        {
            var providerName = string.Equals(source, CommunitySources.IntroDb, StringComparison.Ordinal)
                ? IntroDbProvider.ProviderName
                : TheIntroDbProvider.ProviderName;

            try
            {
                return item.IsMetadataFetcherEnabled(libraryOptions, providerName);
            }
            catch (Exception ex)
            {
                // 版本差异兜底：保守视为未勾选（宁可不查），但把原因写出来便于诊断（同源 Warn 限频）。
                if (TryPassNotice("fetcher-check|" + providerName, FetcherCheckWarnInterval, DateTime.UtcNow))
                {
                    Logger?.Warn("[Community] 库选项判断失败（按未勾选处理）：{0} — {1}", providerName, ex.Message);
                }
                else
                {
                    Logger?.Debug("[Community] 库选项判断失败（按未勾选处理）：{0} — {1}", providerName, ex.Message);
                }

                return false;
            }
        }

        /// <summary>
        /// 「库未勾选 ViewMate Provider」的跳过提示：逐条目只打 Debug；同一库/同一类型按
        /// <see cref="MissingFetcherNoticeInterval"/> 窗口最多汇总 1 条 Info（不再每条目一条 Info）。
        /// </summary>
        internal static void ReportMissingProviderSkip(
            string itemName,
            string libraryKey,
            string typeName,
            LibraryOptions libraryOptions,
            ILogger logger,
            DateTime nowUtc)
        {
            logger?.Debug(
                "[Community] 跳过社区查询（库的「元数据下载器」未勾选 ViewMate Provider）：{0}；库={1}，typeName={2}",
                itemName,
                libraryKey,
                typeName);

            if (!TryPassNotice("missing|" + libraryKey + "|" + typeName, MissingFetcherNoticeInterval, nowUtc))
            {
                return;
            }

            var typeOptions = libraryOptions?.GetTypeOptions(typeName);
            logger?.Info(
                "[Community] 库「{0}」类型 {1} 的「元数据下载器」未勾选 ViewMate Provider（{2} / {3}）：该库本类条目的社区查询全部跳过（同库同类型 {4:0} 分钟内不再重复提示）；诊断：TypeOptions={5}，该类型 fetchers=[{6}]，全部 TypeOptions=[{7}]",
                libraryKey,
                typeName,
                TheIntroDbProvider.ProviderName,
                IntroDbProvider.ProviderName,
                MissingFetcherNoticeInterval.TotalMinutes,
                libraryOptions?.TypeOptions?.Length ?? -1,
                typeOptions == null ? "<null>" : string.Join(",", typeOptions.MetadataFetchers ?? new string[0]),
                libraryOptions?.TypeOptions == null ? "<null>" : string.Join(" | ", libraryOptions.TypeOptions.Select(t => t?.Type ?? "<null>")));
        }

        // ── 未勾选 ViewMate Provider 的库（UI 只读状态行与日志同源判断） ──

        /// <summary>
        /// 列出「元数据下载器」里没勾选任何 ViewMate Provider（TheIntroDB / IntroDB）的媒体库名。
        /// 判断与 <see cref="IsFetcherEnabled"/> 同源：按库的 LibraryOptions → TypeOptions → MetadataFetchers 查；
        /// 本 provider 只处理 Movie / Episode 两类条目，任一类勾选了任一 ViewMate Provider 即算已勾选。
        /// 不硬编码库名/数量/路径，全部运行时取自 <c>ILibraryManager.GetVirtualFolders()</c>。
        /// </summary>
        internal static List<string> FindLibrariesWithoutProvider(ILibraryManager libraryManager)
        {
            var missing = new List<string>();
            try
            {
                var folders = libraryManager?.GetVirtualFolders();
                if (folders == null)
                {
                    return missing;
                }

                foreach (var folder in folders)
                {
                    if (folder == null || string.IsNullOrWhiteSpace(folder.Name))
                    {
                        continue;
                    }

                    if (!IsProviderEnabledForLibrary(folder.LibraryOptions))
                    {
                        missing.Add(folder.Name);
                    }
                }
            }
            catch (Exception ex)
            {
                Logger?.Warn("[Community] 读取媒体库 Provider 勾选状态失败（按无缺口继续）：{0}", ex.Message);
            }

            return missing;
        }

        /// <summary>与 <c>BaseItem.IsMetadataFetcherEnabled</c> 同源（Movie / Episode 两类，不做 Person/Playlist 兜底）。</summary>
        internal static bool IsProviderEnabledForLibrary(LibraryOptions libraryOptions)
        {
            var providers = new[] { TheIntroDbProvider.ProviderName, IntroDbProvider.ProviderName };
            foreach (var typeName in new[] { nameof(Movie), nameof(Episode) })
            {
                foreach (var providerName in providers)
                {
                    if (IsFetcherEnabledForType(libraryOptions, typeName, providerName))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        private static bool IsFetcherEnabledForType(LibraryOptions libraryOptions, string typeName, string providerName)
        {
            var fetchers = libraryOptions?.GetTypeOptions(typeName)?.MetadataFetchers;
            return fetchers != null && fetchers.Any(name => string.Equals(name, providerName, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>缺口状态行文案：无缺口「全部已勾选」，否则「未勾选 ViewMate Provider 的媒体库：N 个（库名…）」。</summary>
        internal static string DescribeMissingProviderLibraries(IList<string> missingLibraryNames)
        {
            if (missingLibraryNames == null || missingLibraryNames.Count == 0)
            {
                return Resources.Community_Provider_AllChecked;
            }

            return string.Format(
                CultureInfo.CurrentCulture,
                Resources.Community_Provider_Missing,
                missingLibraryNames.Count,
                string.Join("、", missingLibraryNames));
        }

        /// <summary>同 key 的提示按 interval 节流（每个窗口只放行一次）。</summary>
        private static bool TryPassNotice(string key, TimeSpan interval, DateTime nowUtc)
        {
            lock (NoticeGate)
            {
                if (NoticeAtUtc.TryGetValue(key, out var last) && nowUtc - last < interval)
                {
                    return false;
                }

                NoticeAtUtc[key] = nowUtc;
                return true;
            }
        }

        private static string ResolveLibraryKey(BaseItem item)
        {
            var top = item?.GetTopParent();
            if (top != null && !string.IsNullOrWhiteSpace(top.Name))
            {
                return top.Name;
            }

            return "<unknown>";
        }

        /// <summary>移除同类型、指定后缀的插件标记行。</summary>
        private static void RemoveOurs(List<ChapterInfo> chapters, MarkerType type, string suffix)
        {
            chapters.RemoveAll(c => c != null
                                    && c.MarkerType == type
                                    && c.Name != null
                                    && c.Name.EndsWith(suffix, StringComparison.Ordinal));
        }

        /// <summary>
        /// 把该集现有的**全部**章节并回待写列表：Emby 的 SaveChapters 是
        /// 「DELETE 该 ItemId 全部行 + 全量 INSERT」，只并回插件标记会让普通章节
        /// （Emby / NFO 写入的章节）在每次社区写入时被抹掉。
        /// 返回值只反映插件标记是否有新增 —— 普通章节并回不单独触发写库。
        /// </summary>
        private static bool MergeExistingChapters(BaseItem item, List<ChapterInfo> chapters)
        {
            var addedPluginMarker = false;
            try
            {
                var existing = Plugin.Instance?.ItemRepository?.GetChapters(item);
                if (existing == null)
                {
                    return false;
                }

                foreach (var row in existing)
                {
                    if (row?.Name == null)
                    {
                        continue;
                    }

                    if (!PluginSuffixes.Any(s => row.Name.EndsWith(s, StringComparison.Ordinal)))
                    {
                        // 普通章节：按 (MarkerType, 起点) 去重后原样并回。
                        var duplicate = chapters.Any(c => c != null
                                                          && c.MarkerType == row.MarkerType
                                                          && c.StartPositionTicks == row.StartPositionTicks);
                        if (!duplicate)
                        {
                            chapters.Add(CloneChapter(row));
                        }

                        continue;
                    }

                    // 同一 MarkerType 只留一条：按来源优先级取舍
                    // （手动锁定 > 社区值 #VMDB(2) > 内嵌章节映射 #VMCH(1) > 本地检测值 #ECS(0)）。
                    // 手动锁定的集在前面已整体豁免，走到这里的 #ECS 都是自动检测值。
                    var clash = chapters.FirstOrDefault(c => c != null
                                                             && c.MarkerType == row.MarkerType
                                                             && c.Name != null
                                                             && PluginSuffixes.Any(s => c.Name.EndsWith(s, StringComparison.Ordinal)));
                    if (clash != null)
                    {
                        if (MarkerPriority(row.Name) <= MarkerPriority(clash.Name))
                        {
                            continue;
                        }

                        chapters.Remove(clash);
                    }

                    chapters.Add(CloneChapter(row));
                    addedPluginMarker = true;
                }
            }
            catch (Exception ex)
            {
                Logger?.Debug("[Community] 并回既有章节失败（忽略）：{0}", ex.Message);
            }

            return addedPluginMarker;
        }

        private static ChapterInfo CloneChapter(ChapterInfo row)
        {
            return new ChapterInfo
            {
                Name = row.Name,
                MarkerType = row.MarkerType,
                StartPositionTicks = row.StartPositionTicks,
                ImagePath = row.ImagePath,
                ImageDateModified = row.ImageDateModified,
            };
        }

        /// <summary>
        /// 回填该条目已存的媒体流：SaveChapters 内部对 MediaStreams 直接 FirstOrDefault、
        /// 不判空，纯元数据刷新时它保持 null；同时 RefreshThumbnailImages 需要视频流才能
        /// 提章节图。拿不到（条目尚未探测过）时退回空集合，保证 SaveChapters 走完不抛。
        /// </summary>
        private static MediaStream[] GetStoredMediaStreams(BaseItem item)
        {
            try
            {
                var repository = Plugin.Instance?.ItemRepository;
                if (repository != null && item.InternalId > 0)
                {
                    var streams = repository.GetMediaStreams(
                        new MediaStreamQuery { ItemId = item.InternalId },
                        CancellationToken.None);
                    if (streams != null && streams.Count > 0)
                    {
                        return streams.ToArray();
                    }
                }
            }
            catch (Exception ex)
            {
                Logger?.Debug("[Community] 回填媒体流失败（按空集合处理）：{0}", ex.Message);
            }

            return Array.Empty<MediaStream>();
        }

        /// <summary>标记来源优先级：社区值 &gt; 内嵌章节映射 &gt; 本地检测值。</summary>
        private static int MarkerPriority(string name)
        {
            if (name == null)
            {
                return -1;
            }

            if (name.EndsWith(CommunityMarkerSuffix, StringComparison.Ordinal))
            {
                return 2;
            }

            return name.EndsWith(EmbeddedChapterMap.Suffix, StringComparison.Ordinal) ? 1 : 0;
        }

    }
}
