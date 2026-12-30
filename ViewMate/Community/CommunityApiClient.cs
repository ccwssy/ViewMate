using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Common.Net;
using MediaBrowser.Model.Logging;

namespace ViewMate.Community
{
    /// <summary>
    /// 社区片头片尾查询客户端。只走 <see cref="IHttpClient"/>（Emby 的连接池），
    /// 10 秒超时、ThrowOnErrorResponse=false、整段 try/catch —— 失败一律返回未命中结果，
    /// 绝不上抛到 Emby 的元数据刷新管线。
    /// 出站域名写死：api.theintrodb.org / api.introdb.app。
    /// TheIntroDB 走 v4：v2/v3 已冻结（只剩 GET /media 且不再扩展），v3 于 2027-01-18 00:00:00 GMT 关停。
    ///
    /// 失败语义（P0-2）：成功解析与 404 未命中才写 6h 负缓存；429/5xx/超时/异常只返回本次结果、
    /// 不毒化缓存。某源收到 429 后按源熔断 <see cref="RateLimitPause"/>（响应带 Retry-After 则取之），
    /// 窗口内直接跳过该源（不发请求、不写缓存、不逐条刷日志），到期自动恢复。
    /// 同 cacheKey 并发查询合并为一次 HTTP；全模块 HTTP 并发受 <see cref="HttpConcurrencyGate"/> 限制。
    /// </summary>
    internal static class CommunityApiClient
    {
        internal const string TheIntroDbBase = "https://api.theintrodb.org/v4";
        internal const string IntroDbBase = "https://api.introdb.app";

        private const int TimeoutMs = 10000;

        /// <summary>全模块同时在飞的 HTTP 请求上限（两源共用同一把闸）。</summary>
        internal const int MaxConcurrentHttpRequests = 2;

        /// <summary>某源收到 429 后的默认熔断时长（响应带 Retry-After 时以 Retry-After 为准）。</summary>
        internal static readonly TimeSpan RateLimitPause = TimeSpan.FromMinutes(10);

        /// <summary>同一源的异常 Warn 最短间隔（429 熔断 Warn 另有「每周期 1 条」规则）。</summary>
        internal static readonly TimeSpan FailureWarnInterval = TimeSpan.FromMinutes(10);

        private static readonly SemaphoreSlim HttpConcurrencyGate =
            new SemaphoreSlim(MaxConcurrentHttpRequests, MaxConcurrentHttpRequests);

        private static readonly ConcurrentDictionary<string, Lazy<Task<QueryOutcome>>> InFlight =
            new ConcurrentDictionary<string, Lazy<Task<QueryOutcome>>>(StringComparer.Ordinal);

        private static readonly ConcurrentDictionary<string, SourceCircuitState> Circuits =
            new ConcurrentDictionary<string, SourceCircuitState>(StringComparer.Ordinal);

        private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
        };

        // 1 ms = 10000 ticks。
        private const long TicksPerMs = 10000L;

        // ── TheIntroDB v4 协议参数名 ──
        private const string ParamTvdbId = "tvdb_id";
        private const string ParamTmdbId = "tmdb_id";
        private const string ParamImdbId = "imdb_id";
        private const string ParamSeason = "season";
        private const string ParamEpisode = "episode";
        private const string ParamMapping = "mapping";
        private const string ParamTvdbEpisodeId = "tvdb_episode_id";
        private const string ParamDurationMs = "duration_ms";
        private const string ParamAniListId = "anilist_id";
        private const string ParamAniDbId = "anidb_id";
        private const string ParamMalId = "mal_id";

        // ── TheIntroDB 回应模型 ──
        private class TheIntroDbSegment
        {
            public long? start_ms { get; set; }

            public long? end_ms { get; set; }
        }

        private class TheIntroDbMedia
        {
            public int? tvdb_id { get; set; }

            public int? season { get; set; }

            public List<TheIntroDbSegment> intro { get; set; }

            public List<TheIntroDbSegment> credits { get; set; }
        }

        /// <summary>一次 TheIntroDB 查询候选（来源源名 + 是否动漫候选 + query 串）。</summary>
        internal sealed class TheIntroDbCandidate
        {
            internal string Source { get; set; }

            internal bool IsAnime { get; set; }

            internal string Query { get; set; }
        }

        // ── IntroDB 回应模型（单对象、非数组）──
        private class IntroDbSegment
        {
            public long? start_ms { get; set; }

            public long? end_ms { get; set; }
        }

        private class IntroDbSegments
        {
            public IntroDbSegment intro { get; set; }

            public IntroDbSegment recap { get; set; }

            public IntroDbSegment outro { get; set; }

            public IntroDbSegment post_credits { get; set; }
        }

        /// <summary>单次请求的归类结果。</summary>
        private enum RequestStatus
        {
            Success,
            NotFound,
            RateLimited,
            UpstreamError,
            Timeout,
            Exception,
        }

        private sealed class HttpFetchResult
        {
            internal RequestStatus Status { get; set; }

            internal int StatusCode { get; set; }

            internal string Body { get; set; }
        }

        private sealed class QueryOutcome
        {
            internal QueryOutcome(CommunityLookupResult result, bool cacheable)
            {
                Result = result;
                Cacheable = cacheable;
            }

            internal CommunityLookupResult Result { get; }

            /// <summary>是否允许写入 6h 缓存（成功解析 / 404 未命中为 true）。</summary>
            internal bool Cacheable { get; }
        }

        /// <summary>按源熔断状态（每源一份，锁内更新）。</summary>
        private sealed class SourceCircuitState
        {
            private readonly object _gate = new object();
            private DateTime _blockedUntilUtc = DateTime.MinValue;
            private bool _warnedThisCycle;
            private int _rateLimitCount;
            private DateTime _lastFailureWarnUtc = DateTime.MinValue;

            internal bool TryGetPause(DateTime nowUtc, out DateTime resumeUtc)
            {
                lock (_gate)
                {
                    if (_blockedUntilUtc > nowUtc)
                    {
                        resumeUtc = _blockedUntilUtc;
                        return true;
                    }

                    // 熔断到期 → 自动恢复并开启新周期（下个周期第一条 429 才会再 Warn）。
                    if (_blockedUntilUtc != DateTime.MinValue)
                    {
                        _blockedUntilUtc = DateTime.MinValue;
                        _warnedThisCycle = false;
                    }

                    resumeUtc = DateTime.MinValue;
                    return false;
                }
            }

            internal void RegisterRateLimit(DateTime nowUtc, TimeSpan pause, out bool shouldWarn, out DateTime resumeUtc, out int count)
            {
                lock (_gate)
                {
                    _rateLimitCount++;
                    count = _rateLimitCount;
                    var until = nowUtc + pause;
                    if (until > _blockedUntilUtc)
                    {
                        _blockedUntilUtc = until;
                    }

                    resumeUtc = _blockedUntilUtc;
                    shouldWarn = !_warnedThisCycle;
                    _warnedThisCycle = true;
                }
            }

            internal bool TryPassFailureWarn(DateTime nowUtc, TimeSpan interval)
            {
                lock (_gate)
                {
                    if (nowUtc - _lastFailureWarnUtc < interval)
                    {
                        return false;
                    }

                    _lastFailureWarnUtc = nowUtc;
                    return true;
                }
            }
        }

        /// <summary>
        /// 带缓存查询：命中 6h 缓存（含负缓存）直接返回，不产生任何 HTTP 请求。
        /// 熔断中的源直接跳过；同 cacheKey 的并发查询合并为一次 HTTP。
        /// 取消语义：等待方取消只取消自己的等待（立即返回未命中、不写缓存），
        /// 不会打断共享请求 —— 共享请求受 10 秒超时约束，结果仍会写入缓存给其它等待方。
        /// </summary>
        internal static async Task<CommunityLookupResult> QueryAsync(
            CommunityIdentity identity,
            string apiKey,
            ILogger logger,
            CancellationToken cancellationToken)
        {
            if (identity == null || string.IsNullOrEmpty(identity.CacheKey))
            {
                return NotFound(identity, "no identity");
            }

            var cached = CommunityDiskCache.Get(identity.CacheKey, logger);
            if (cached != null)
            {
                logger?.Debug("[Community] cache hit {0}", identity.CacheKey);
                return cached;
            }

            if (CircuitState(identity.Source).TryGetPause(DateTime.UtcNow, out _))
            {
                // 熔断窗口内：不发请求、不写缓存、不逐条刷日志。
                var paused = NotFound(identity, "source paused (rate limited)");
                paused.RateLimited = true;
                return paused;
            }

            var lazy = InFlight.GetOrAdd(
                identity.CacheKey,
                key => new Lazy<Task<QueryOutcome>>(
                    () => ExecuteSharedAsync(identity, apiKey, logger),
                    LazyThreadSafetyMode.ExecutionAndPublication));

            Task<QueryOutcome> shared;
            try
            {
                shared = lazy.Value;
            }
            catch (Exception)
            {
                InFlight.TryRemove(identity.CacheKey, out _);
                throw;
            }

            try
            {
                var outcome = await shared.WaitAsync(cancellationToken).ConfigureAwait(false);
                return outcome.Result;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                logger?.Debug("[Community] 查询等待被取消（不影响共享请求）：{0}", identity.Title);
                return NotFound(identity, "canceled");
            }
        }

        /// <summary>一次共享查询：发请求 → 按失败语义决定是否写缓存 → 从 in-flight 表摘除。</summary>
        private static async Task<QueryOutcome> ExecuteSharedAsync(
            CommunityIdentity identity,
            string apiKey,
            ILogger logger)
        {
            try
            {
                // 共享请求不属于单个等待方：不绑定任何等待方的取消令牌（由 10 秒超时兜底）。
                var outcome = string.Equals(identity.Source, CommunitySources.IntroDb, StringComparison.Ordinal)
                    ? await QueryIntroDbAsync(identity, logger, CancellationToken.None).ConfigureAwait(false)
                    : await QueryTheIntroDbAsync(identity, apiKey, logger, CancellationToken.None).ConfigureAwait(false);

                if (outcome.Cacheable)
                {
                    CommunityDiskCache.Set(identity.CacheKey, outcome.Result, logger);
                }

                return outcome;
            }
            finally
            {
                InFlight.TryRemove(identity.CacheKey, out _);
            }
        }

        /// <summary>
        /// TheIntroDB：GET {base}/media，候选按固定顺序逐个尝试（TVDB → TMDB → IMDb → AniList → AniDB → MyAnimeList）。
        /// 候选与响应校验均由纯函数构造/判定，此处只负责发请求与解析。
        /// 确定性未命中换下一候选；非确定性失败立即停止且不写缓存；全部未命中才以最后一个原因返回未命中。
        /// </summary>
        private static async Task<QueryOutcome> QueryTheIntroDbAsync(
            CommunityIdentity identity,
            string apiKey,
            ILogger logger,
            CancellationToken cancellationToken)
        {
            var candidates = BuildTheIntroDbCandidates(identity, CommunityOptions.EnabledScrapeSources());
            if (candidates.Count == 0)
            {
                logger?.Debug("[Community] TheIntroDB 未命中（no enabled source with id）：{0}", identity?.Title);
                return new QueryOutcome(NotFound(identity, "no enabled source with id"), false);
            }

            var headers = string.IsNullOrWhiteSpace(apiKey)
                ? null
                : new Dictionary<string, string> { ["Authorization"] = "Bearer " + apiKey.Trim() };

            var lastReason = "no usable segment";
            foreach (var candidate in candidates)
            {
                var url = TheIntroDbBase + "/media" + candidate.Query;
                var fetched = await GetStringAsync(url, headers, CommunitySources.TheIntroDb, identity, logger, cancellationToken)
                    .ConfigureAwait(false);

                var httpMissReason = DescribeDeterministicHttpMiss(candidate.IsAnime, fetched.StatusCode);
                if (httpMissReason != null)
                {
                    // 404 与动漫候选的 400 是确定性未命中（集号越界等），换下一候选；
                    // 常规候选的 400 不在其中，落到下面按失败处理（不写缓存）。
                    lastReason = httpMissReason;
                    logger?.Debug("[Community] TheIntroDB {0} 候选未命中（{1}）：{2}", candidate.Source, httpMissReason, identity.Title);
                    continue;
                }

                if (fetched.Status != RequestStatus.Success)
                {
                    return Failed(identity, fetched.Status);
                }

                TheIntroDbMedia media;
                try
                {
                    // v4 /media 除片头片尾数据外还有 versions[] / episodes[] 两种形态
                    // （官方 parseMediaResponse 先判 versions 再判 episodes），这里只识别、不消费。
                    using (var document = JsonDocument.Parse(fetched.Body))
                    {
                        var root = document.RootElement;
                        if (HasArrayPayload(root, "versions") || HasArrayPayload(root, "episodes"))
                        {
                            lastReason = "unexpected /media shape";
                            logger?.Debug(
                                "[Community] TheIntroDB {0} 候选为 versions/episodes 形态（非片头片尾数据）：{1}",
                                candidate.Source,
                                identity.Title);
                            continue;
                        }
                    }

                    media = JsonSerializer.Deserialize<TheIntroDbMedia>(fetched.Body, JsonOptions);
                }
                catch (JsonException ex)
                {
                    logger?.Debug("[Community] TheIntroDB 回应无法解析：{0}（{1}）", ex.Message, identity.Title);
                    return new QueryOutcome(NotFound(identity, "bad json"), false);
                }

                if (candidate.IsAnime && !IsAnimeResponseAccepted(media?.season, media?.tvdb_id, identity))
                {
                    lastReason = "anime response rejected";
                    logger?.Debug(
                        "[Community] TheIntroDB 动漫候选响应校验不符（响应 season={0}，Emby season={1}；响应 tvdb_id={2}，Emby tvdb_id={3}）：{4}",
                        media?.season?.ToString(CultureInfo.InvariantCulture) ?? "null",
                        identity.Season?.ToString(CultureInfo.InvariantCulture) ?? "null",
                        media?.tvdb_id?.ToString(CultureInfo.InvariantCulture) ?? "null",
                        identity.TvdbId?.ToString(CultureInfo.InvariantCulture) ?? "null",
                        identity.Title);
                    continue;
                }

                var result = BaseResult(identity);
                var introSegment = SelectIntro(media?.intro);
                if (introSegment != null)
                {
                    result.IntroStartTicks = introSegment.Item1;
                    result.IntroEndTicks = introSegment.Item2;
                }

                var creditsStart = SelectCreditsStart(media?.credits, identity.RuntimeTicks);
                if (creditsStart.HasValue)
                {
                    result.CreditsStartTicks = creditsStart.Value;
                }

                result.Found = result.IntroStartTicks.HasValue || result.CreditsStartTicks.HasValue;
                if (!result.Found)
                {
                    lastReason = "no usable segment";
                    logger?.Debug("[Community] TheIntroDB {0} 候选无可用片段：{1}", candidate.Source, identity.Title);
                    continue;
                }

                result.Reason = null;
                return new QueryOutcome(result, true);
            }

            logger?.Debug("[Community] TheIntroDB 全部候选未命中（{0}）：{1}", lastReason, identity.Title);
            return new QueryOutcome(NotFound(identity, lastReason), true);
        }

        // ── v4 查询候选构造（纯函数，便于离线断言）──

        /// <summary>
        /// 生成 TheIntroDB v4 <c>GET /media</c> 查询候选，顺序固定：
        /// TVDB → TMDB → IMDb → AniList → AniDB → MyAnimeList；只对「已勾选且该身份有值」的源生成候选。
        /// 常规候选与旧单源 query 逐段一致（身份 → season → episode → 仅 TVDB 的 mapping/tvdb_episode_id → duration_ms；
        /// 电影只有身份段；非默认集序仍要求 TVDB 身份）。
        /// 动漫候选只发 id + episode（电影只发 id），绝不发 season / mapping / tvdb_episode_id；TV 缺 Episode 不生成。
        /// </summary>
        internal static List<TheIntroDbCandidate> BuildTheIntroDbCandidates(
            CommunityIdentity identity,
            IEnumerable<string> enabledSources)
        {
            var candidates = new List<TheIntroDbCandidate>();
            if (identity == null)
            {
                return candidates;
            }

            foreach (var source in CommunityScrapeSources.Normalize(enabledSources))
            {
                var isAnime = IsAnimeSource(source);
                var query = isAnime
                    ? BuildAnimeQuery(identity, source)
                    : BuildClassicQuery(identity, source);
                if (query == null)
                {
                    continue;
                }

                candidates.Add(new TheIntroDbCandidate
                {
                    Source = source,
                    IsAnime = isAnime,
                    Query = query,
                });
            }

            return candidates;
        }

        private static bool IsAnimeSource(string source)
        {
            return source == CommunityScrapeSources.AniList
                   || source == CommunityScrapeSources.AniDb
                   || source == CommunityScrapeSources.MyAnimeList;
        }

        private static string BuildClassicQuery(CommunityIdentity identity, string source)
        {
            string idPart;
            if (source == CommunityScrapeSources.Tvdb && identity.TvdbId.HasValue)
            {
                idPart = ParamTvdbId + "=" + identity.TvdbId.Value.ToString(CultureInfo.InvariantCulture);
            }
            else if (source == CommunityScrapeSources.Tmdb && identity.TmdbId.HasValue)
            {
                idPart = ParamTmdbId + "=" + identity.TmdbId.Value.ToString(CultureInfo.InvariantCulture);
            }
            else if (source == CommunityScrapeSources.Imdb && !string.IsNullOrWhiteSpace(identity.ImdbId))
            {
                idPart = ParamImdbId + "=" + Uri.EscapeDataString(identity.ImdbId);
            }
            else
            {
                return null;
            }

            var parts = new List<string> { idPart };
            if (identity.IsMovie)
            {
                return "?" + string.Join("&", parts);
            }

            if (!identity.Season.HasValue || !identity.Episode.HasValue)
            {
                return null;
            }

            var hasDisplayOrder = !string.IsNullOrEmpty(identity.DisplayOrder);
            if (hasDisplayOrder && source != CommunityScrapeSources.Tvdb)
            {
                return null;
            }

            parts.Add(ParamSeason + "=" + identity.Season.Value.ToString(CultureInfo.InvariantCulture));
            parts.Add(ParamEpisode + "=" + identity.Episode.Value.ToString(CultureInfo.InvariantCulture));

            var isTvdb = source == CommunityScrapeSources.Tvdb;
            if (isTvdb && hasDisplayOrder)
            {
                parts.Add(ParamMapping + "=" + Uri.EscapeDataString(identity.DisplayOrder));
            }

            if (isTvdb && identity.TvdbEpisodeId.HasValue && identity.TvdbEpisodeId.Value > 0)
            {
                parts.Add(ParamTvdbEpisodeId + "=" + identity.TvdbEpisodeId.Value.ToString(CultureInfo.InvariantCulture));
            }

            if (identity.RuntimeTicks > 0)
            {
                parts.Add(ParamDurationMs + "=" + (identity.RuntimeTicks / TicksPerMs).ToString(CultureInfo.InvariantCulture));
            }

            return "?" + string.Join("&", parts);
        }

        private static string BuildAnimeQuery(CommunityIdentity identity, string source)
        {
            int? id;
            string parameter;
            if (source == CommunityScrapeSources.AniList)
            {
                id = identity.AniListId;
                parameter = ParamAniListId;
            }
            else if (source == CommunityScrapeSources.AniDb)
            {
                id = identity.AniDbId;
                parameter = ParamAniDbId;
            }
            else if (source == CommunityScrapeSources.MyAnimeList)
            {
                id = identity.MyAnimeListId;
                parameter = ParamMalId;
            }
            else
            {
                return null;
            }

            if (!id.HasValue)
            {
                return null;
            }

            var parts = new List<string>
            {
                parameter + "=" + id.Value.ToString(CultureInfo.InvariantCulture),
            };

            if (identity.IsMovie)
            {
                return "?" + string.Join("&", parts);
            }

            if (!identity.Episode.HasValue)
            {
                return null;
            }

            parts.Add(ParamEpisode + "=" + identity.Episode.Value.ToString(CultureInfo.InvariantCulture));
            if (identity.RuntimeTicks > 0)
            {
                parts.Add(ParamDurationMs + "=" + (identity.RuntimeTicks / TicksPerMs).ToString(CultureInfo.InvariantCulture));
            }

            return "?" + string.Join("&", parts);
        }

        /// <summary>
        /// HTTP 状态码 → 候选确定性未命中原因（纯函数；null = 不是确定性未命中，由调用方按成功/失败处理）。
        /// 404 对全部候选都是确定性未命中；400 只对动漫候选是确定性未命中，常规候选的 400 仍是失败。
        /// </summary>
        internal static string DescribeDeterministicHttpMiss(bool isAnime, int statusCode)
        {
            if (statusCode == 404)
            {
                return "404 not found";
            }

            if (statusCode == 400 && isAnime)
            {
                return "anime candidate status 400";
            }

            return null;
        }

        /// <summary>
        /// 动漫候选响应校验（最后一道闸）：响应含 season 时必须等于 Emby 季号（剧集），
        /// 身份上有 TvdbId 时响应 tvdb_id 必须相等；不满足则该候选作废，试下一候选。
        /// </summary>
        internal static bool IsAnimeResponseAccepted(int? responseSeason, int? responseTvdbId, CommunityIdentity identity)
        {
            if (identity == null)
            {
                return false;
            }

            if (!identity.IsMovie && responseSeason.HasValue && responseSeason.Value != identity.Season)
            {
                return false;
            }

            if (identity.TvdbId.HasValue && responseTvdbId != identity.TvdbId)
            {
                return false;
            }

            return true;
        }

        /// <summary>IntroDB：GET {base}/segments，imdb_id 硬门（国产剧无 IMDB 直接跳过）。</summary>
        private static async Task<QueryOutcome> QueryIntroDbAsync(
            CommunityIdentity identity,
            ILogger logger,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(identity.ImdbId) || !identity.Season.HasValue || !identity.Episode.HasValue)
            {
                return new QueryOutcome(NotFound(identity, "introdb requires imdb_id+season+episode"), false);
            }

            var url = IntroDbBase + "/segments?imdb_id=" + Uri.EscapeDataString(identity.ImdbId)
                      + "&season=" + identity.Season.Value.ToString(CultureInfo.InvariantCulture)
                      + "&episode=" + identity.Episode.Value.ToString(CultureInfo.InvariantCulture);

            var fetched = await GetStringAsync(url, null, CommunitySources.IntroDb, identity, logger, cancellationToken)
                .ConfigureAwait(false);
            if (fetched.Status != RequestStatus.Success)
            {
                return Failed(identity, fetched.Status);
            }

            IntroDbSegments segments;
            try
            {
                segments = JsonSerializer.Deserialize<IntroDbSegments>(fetched.Body, JsonOptions);
            }
            catch (JsonException ex)
            {
                logger?.Debug("[Community] IntroDB 回应无法解析：{0}（{1}）", ex.Message, identity.Title);
                return new QueryOutcome(NotFound(identity, "bad json"), false);
            }

            var result = BaseResult(identity);
            var intro = Normalize(segments?.intro, identity.RuntimeTicks, requireEnd: true);
            if (intro != null)
            {
                result.IntroStartTicks = intro.Item1;
                result.IntroEndTicks = intro.Item2;
            }

            var outro = Normalize(segments?.outro, identity.RuntimeTicks, requireEnd: false);
            if (outro != null)
            {
                result.CreditsStartTicks = outro.Item1;
            }

            result.Found = result.IntroStartTicks.HasValue || result.CreditsStartTicks.HasValue;
            result.Reason = result.Found ? null : "no usable segment";
            return new QueryOutcome(result, true);
        }

        // ── 解析与校验（同口径：start ≥ 0、end > start、credits start < 片长）──

        private static Tuple<long, long> SelectIntro(List<TheIntroDbSegment> intro)
        {
            if (intro == null)
            {
                return null;
            }

            foreach (var segment in intro)
            {
                if (segment?.end_ms == null || segment.end_ms.Value <= 0)
                {
                    continue;
                }

                var startMs = segment.start_ms ?? 0;
                if (startMs < 0 || segment.end_ms.Value <= startMs)
                {
                    continue;
                }

                return Tuple.Create(startMs * TicksPerMs, segment.end_ms.Value * TicksPerMs);
            }

            return null;
        }

        private static long? SelectCreditsStart(List<TheIntroDbSegment> credits, long runtimeTicks)
        {
            if (credits == null)
            {
                return null;
            }

            foreach (var segment in credits)
            {
                if (segment?.start_ms == null || segment.start_ms.Value <= 0)
                {
                    continue;
                }

                var ticks = segment.start_ms.Value * TicksPerMs;
                if (runtimeTicks > 0 && ticks >= runtimeTicks)
                {
                    continue;
                }

                return ticks;
            }

            return null;
        }

        /// <summary>根对象是否含指定名字的数组型属性（v4 /media 的 versions[] / episodes[] 形态判别）。</summary>
        private static bool HasArrayPayload(JsonElement root, string name)
        {
            return root.ValueKind == JsonValueKind.Object
                   && root.TryGetProperty(name, out var value)
                   && value.ValueKind == JsonValueKind.Array;
        }

        private static Tuple<long, long> Normalize(IntroDbSegment segment, long runtimeTicks, bool requireEnd)
        {
            if (segment?.start_ms == null || segment.start_ms.Value < 0)
            {
                return null;
            }

            var startTicks = segment.start_ms.Value * TicksPerMs;
            var endTicks = (segment.end_ms ?? segment.start_ms.Value) * TicksPerMs;

            if (requireEnd && (segment.end_ms == null || endTicks <= startTicks))
            {
                return null;
            }

            if (runtimeTicks > 0 && startTicks >= runtimeTicks)
            {
                return null;
            }

            return Tuple.Create(startTicks, endTicks);
        }

        // ── HTTP ──

        private static async Task<HttpFetchResult> GetStringAsync(
            string url,
            Dictionary<string, string> headers,
            string source,
            CommunityIdentity identity,
            ILogger logger,
            CancellationToken cancellationToken)
        {
            var httpClient = Plugin.SharedHttpClient;
            if (httpClient == null)
            {
                WarnThrottled(source, logger, "[Community] IHttpClient 不可用，跳过 {0} 查询：{1}", source, identity?.Title);
                return new HttpFetchResult { Status = RequestStatus.Exception };
            }

            var started = DateTime.UtcNow;
            var enteredGate = false;
            try
            {
                await HttpConcurrencyGate.WaitAsync(cancellationToken).ConfigureAwait(false);
                enteredGate = true;

                var options = new HttpRequestOptions
                {
                    Url = url,
                    CancellationToken = cancellationToken,
                    AcceptHeader = "application/json",
                    UserAgent = "ViewMate",
                    EnableDefaultUserAgent = false,
                    TimeoutMs = TimeoutMs,
                    CacheMode = CacheMode.None,
                    ThrowOnErrorResponse = false,
                };

                if (headers != null)
                {
                    foreach (var pair in headers)
                    {
                        options.RequestHeaders[pair.Key] = pair.Value;
                    }
                }

                using (var response = await httpClient.SendAsync(options, "GET").ConfigureAwait(false))
                {
                    var status = (int)response.StatusCode;
                    string body = null;
                    if (response.Content != null)
                    {
                        using (var reader = new StreamReader(response.Content))
                        {
                            body = await reader.ReadToEndAsync().ConfigureAwait(false);
                        }
                    }

                    var elapsed = (int)(DateTime.UtcNow - started).TotalMilliseconds;
                    if (status == 404)
                    {
                        logger?.Debug("[Community] {0} 404 未命中：{1}（{2}ms）", source, identity?.Title, elapsed);
                        return new HttpFetchResult { Status = RequestStatus.NotFound, StatusCode = status };
                    }

                    if (status == 429)
                    {
                        var pause = ParseRetryAfter(response.Headers) ?? RateLimitPause;
                        var now = DateTime.UtcNow;
                        CircuitState(source).RegisterRateLimit(now, pause, out var shouldWarn, out var resumeUtc, out var count);
                        if (shouldWarn)
                        {
                            logger?.Warn(
                                "[Community] {0} 达到额度限制（429{1}），暂停该源查询至 {2}（{3:0.#} 分钟后恢复，累计限流 {4} 次）",
                                source,
                                DescribeLimitCode(body),
                                resumeUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                                pause.TotalMinutes,
                                count);
                        }

                        return new HttpFetchResult { Status = RequestStatus.RateLimited, StatusCode = status };
                    }

                    if (status < 200 || status >= 300)
                    {
                        logger?.Debug("[Community] {0} 查询失败 status={1}：{2}", source, status, identity?.Title);
                        return new HttpFetchResult { Status = RequestStatus.UpstreamError, StatusCode = status };
                    }

                    logger?.Debug("[Community] {0} 查询成功：{1}（{2}ms）", source, identity?.Title, elapsed);
                    return new HttpFetchResult { Status = RequestStatus.Success, StatusCode = status, Body = body };
                }
            }
            catch (OperationCanceledException)
            {
                logger?.Debug("[Community] {0} 查询取消/超时：{1}", source, identity?.Title);
                return new HttpFetchResult { Status = RequestStatus.Timeout };
            }
            catch (Exception ex)
            {
                WarnThrottled(source, logger, "[Community] {0} 查询异常（已忽略）：{1} — {2}", source, identity?.Title, ex.Message);
                return new HttpFetchResult { Status = RequestStatus.Exception };
            }
            finally
            {
                if (enteredGate)
                {
                    HttpConcurrencyGate.Release();
                }
            }
        }

        /// <summary>429 回应体的 <c>code</c> 字段取值（提不到返回空串）；命中时前缀「，」，直接拼进日志模板。</summary>
        private static string DescribeLimitCode(string body)
        {
            if (string.IsNullOrWhiteSpace(body))
            {
                return string.Empty;
            }

            try
            {
                using (var document = JsonDocument.Parse(body))
                {
                    var root = document.RootElement;
                    if (root.ValueKind == JsonValueKind.Object
                        && root.TryGetProperty("code", out var code)
                        && code.ValueKind == JsonValueKind.String)
                    {
                        var text = code.GetString();
                        if (!string.IsNullOrWhiteSpace(text))
                        {
                            return "，" + text.Trim();
                        }
                    }
                }
            }
            catch (Exception)
            {
                // 非 JSON 回应体：不记错误码，不影响主流程。
            }

            return string.Empty;
        }

        /// <summary>读取响应头 Retry-After（秒数或 HTTP 日期）；缺失/非法/非正值返回 null（走默认熔断时长）。</summary>
        private static TimeSpan? ParseRetryAfter(IDictionary<string, string> headers)
        {
            if (headers == null)
            {
                return null;
            }

            string raw = null;
            foreach (var pair in headers)
            {
                if (string.Equals(pair.Key, "Retry-After", StringComparison.OrdinalIgnoreCase))
                {
                    raw = pair.Value;
                    break;
                }
            }

            if (string.IsNullOrWhiteSpace(raw))
            {
                return null;
            }

            raw = raw.Trim();
            if (double.TryParse(raw, NumberStyles.Number, CultureInfo.InvariantCulture, out var seconds))
            {
                return seconds > 0 ? TimeSpan.FromSeconds(seconds) : (TimeSpan?)null;
            }

            if (DateTimeOffset.TryParse(
                    raw,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AllowWhiteSpaces,
                    out var untilUtc))
            {
                var delta = untilUtc - DateTimeOffset.UtcNow;
                return delta > TimeSpan.Zero ? delta : (TimeSpan?)null;
            }

            return null;
        }

        private static SourceCircuitState CircuitState(string source)
        {
            return Circuits.GetOrAdd(source ?? string.Empty, _ => new SourceCircuitState());
        }

        /// <summary>异常类 Warn：同源 10 分钟最多 1 条 Warn，其余降 Debug（避免逐条刷屏）。</summary>
        private static void WarnThrottled(string source, ILogger logger, string message, params object[] args)
        {
            if (logger == null)
            {
                return;
            }

            if (CircuitState(source).TryPassFailureWarn(DateTime.UtcNow, FailureWarnInterval))
            {
                logger.Warn(message, args);
            }
            else
            {
                logger.Debug(message, args);
            }
        }

        /// <summary>非成功请求 → 未命中结果（一律不写缓存）；429 置 RateLimited。</summary>
        private static QueryOutcome Failed(CommunityIdentity identity, RequestStatus status)
        {
            string reason;
            switch (status)
            {
                case RequestStatus.NotFound:
                    return new QueryOutcome(NotFound(identity, "404 not found"), true);
                case RequestStatus.RateLimited:
                    var limited = NotFound(identity, "rate limited");
                    limited.RateLimited = true;
                    return new QueryOutcome(limited, false);
                case RequestStatus.UpstreamError:
                    reason = "upstream error";
                    break;
                case RequestStatus.Timeout:
                    reason = "timeout";
                    break;
                default:
                    reason = "request exception";
                    break;
            }

            return new QueryOutcome(NotFound(identity, reason), false);
        }

        // ── 结果构造 ──

        private static CommunityLookupResult BaseResult(CommunityIdentity identity)
        {
            return new CommunityLookupResult
            {
                Source = identity.Source,
                CacheKey = identity.CacheKey,
                TmdbId = identity.TmdbId,
                TvdbId = identity.TvdbId,
                ImdbId = identity.ImdbId,
                IsMovie = identity.IsMovie,
                Season = identity.Season,
                Episode = identity.Episode,
                RuntimeTicks = identity.RuntimeTicks,
                At = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            };
        }

        private static CommunityLookupResult NotFound(CommunityIdentity identity, string reason)
        {
            var result = identity != null
                ? BaseResult(identity)
                : new CommunityLookupResult { At = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") };
            result.Found = false;
            result.Reason = reason;
            return result;
        }
    }
}
