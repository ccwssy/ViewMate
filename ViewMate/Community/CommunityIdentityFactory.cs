using System;
using System.Collections.Generic;
using System.Globalization;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Model.Entities;

namespace ViewMate.Community
{
    /// <summary>
    /// BaseItem → 社区库定位参数。
    /// id 读取一律走 Emby 的 <c>GetProviderId</c> 扩展方法（ProviderIdDictionary 大小写不敏感），
    /// 不手解析字符串；剧集用所属剧（Series）的 id，片长取集自身的 RunTimeTicks。
    /// </summary>
    internal static class CommunityIdentityFactory
    {
        internal static CommunityIdentity ForEpisode(Episode episode, string source)
        {
            if (episode == null)
            {
                return null;
            }

            var series = episode.Series;
            var season = episode.ParentIndexNumber;
            var number = episode.IndexNumber;

            var identity = new CommunityIdentity
            {
                Source = source,
                IsMovie = false,
                Season = season,
                Episode = number,
                RuntimeTicks = episode.RunTimeTicks ?? 0,
                Title = string.Format(
                    CultureInfo.InvariantCulture,
                    "{0} S{1:00}E{2:00}",
                    series?.Name ?? episode.SeriesName ?? "<unknown>",
                    season ?? 0,
                    number ?? 0),
            };

            ApplyIds(identity, series, episode);
            // 动漫编号：剧集先读所属 Season 的 ProviderIds，再退回 Series；不读 Episode 自身。
            ApplyAnimeIds(identity, episode.Season?.ProviderIds, series?.ProviderIds);

            // v4 的集序与钉集参数：必须在 ApplyIds 之后（剧 tvdb id 用来判定「集 id 是否与剧相同」），
            // 且在 BuildCacheKey 之前（两者都要进缓存键）。
            identity.DisplayOrder = GetDisplayOrder(series);
            var episodeTvdbId = ParseId(episode.GetProviderId(MetadataProviders.Tvdb));
            if (episodeTvdbId.HasValue && (!identity.TvdbId.HasValue || identity.TvdbId.Value != episodeTvdbId.Value))
            {
                identity.TvdbEpisodeId = episodeTvdbId;
            }

            identity.CacheKey = BuildCacheKey(identity, "tv", CommunityOptions.EnabledScrapeSources());
            return identity;
        }

        internal static CommunityIdentity ForMovie(Movie movie, string source)
        {
            if (movie == null)
            {
                return null;
            }

            var identity = new CommunityIdentity
            {
                Source = source,
                IsMovie = true,
                RuntimeTicks = movie.RunTimeTicks ?? 0,
                Title = movie.Name ?? "<unknown>",
            };

            ApplyIds(identity, movie, movie);
            ApplyAnimeIds(identity, movie.ProviderIds, null);
            identity.CacheKey = BuildCacheKey(identity, "movie", CommunityOptions.EnabledScrapeSources());
            return identity;
        }

        private static void ApplyIds(CommunityIdentity identity, BaseItem primary, BaseItem fallback)
        {
            identity.TmdbId = ParseId(primary?.GetProviderId(MetadataProviders.Tmdb))
                              ?? ParseId(fallback?.GetProviderId(MetadataProviders.Tmdb));
            identity.TvdbId = ParseId(primary?.GetProviderId(MetadataProviders.Tvdb))
                              ?? ParseId(fallback?.GetProviderId(MetadataProviders.Tvdb));

            var imdb = primary?.GetProviderId(MetadataProviders.Imdb);
            if (string.IsNullOrWhiteSpace(imdb))
            {
                imdb = fallback?.GetProviderId(MetadataProviders.Imdb);
            }

            identity.ImdbId = string.IsNullOrWhiteSpace(imdb) ? null : imdb.Trim();
        }

        private static int? ParseId(string value)
        {
            return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) && id > 0
                ? id
                : (int?)null;
        }

        /// <summary>
        /// 动漫编号：主字典（剧集为所属 Season，电影为自身）优先，没有再取备字典（所属 Series）；
        /// 键名按别名依次尝试，非法/0 当 null。
        /// </summary>
        private static void ApplyAnimeIds(
            CommunityIdentity identity,
            IDictionary<string, string> primary,
            IDictionary<string, string> fallback)
        {
            identity.AniListId = ResolveAnimeId(primary, fallback, CommunityAnimeProviderKeys.AniList);
            identity.AniDbId = ResolveAnimeId(primary, fallback, CommunityAnimeProviderKeys.AniDb);
            identity.MyAnimeListId = ResolveAnimeId(primary, fallback, CommunityAnimeProviderKeys.MyAnimeList);
        }

        /// <summary>从两级 ProviderIds 字典按别名读一个动漫编号（纯函数，便于离线断言）。</summary>
        internal static int? ResolveAnimeId(
            IDictionary<string, string> primary,
            IDictionary<string, string> fallback,
            string[] keys)
        {
            var id = ReadAnimeId(primary, keys);
            return id ?? ReadAnimeId(fallback, keys);
        }

        private static int? ReadAnimeId(IDictionary<string, string> providerIds, string[] keys)
        {
            if (providerIds == null || keys == null)
            {
                return null;
            }

            foreach (var key in keys)
            {
                if (providerIds.TryGetValue(key, out var value))
                {
                    var id = ParseId(value);
                    if (id.HasValue)
                    {
                        return id;
                    }
                }
            }

            return null;
        }

        /// <summary>
        /// 集序 → v4 <c>mapping</c> 的取值。只认 Dvd / Absolute 两种，值写死；
        /// 不做别名猜测（v4 对未知拼写返回 400），其它（含 Aired / default）一律 null（= 不传 mapping）。
        /// </summary>
        private static string GetDisplayOrder(Series series)
        {
            if (series == null)
            {
                return null;
            }

            switch (series.DisplayOrder)
            {
                case SeriesDisplayOrder.Dvd:
                    return "dvd";
                case SeriesDisplayOrder.Absolute:
                    return "absolute";
                default:
                    return null;
            }
        }

        /// <summary>
        /// 缓存键：{site}_{id 类型}:{值}_{movie|tv}[_s{季}_e{集}][_o{集序}][_ep{集 tvdb id}]_src{启用源集合}。
        /// id 段取启用集合内按优先序第一个有值的源：tvdb → tmdb → imdb → anilist → anidb → mal。
        /// 启用集合段保证改勾选后不复用旧缓存；始终存在（空集合为 _srcnone），与旧版无 _src 段的键不同。
        /// 剧集额外带集序与钉集 id —— 同一集的不同发行版/不同编号必须落在不同键上。
        /// </summary>
        internal static string BuildCacheKey(
            CommunityIdentity identity,
            string type,
            IEnumerable<string> enabledSources)
        {
            var enabled = CommunityScrapeSources.Normalize(enabledSources);
            var key = identity.Source + "_" + BuildIdentityKeyPart(identity, enabled) + "_" + type;
            if (!identity.IsMovie && identity.Season.HasValue && identity.Episode.HasValue)
            {
                key += "_s" + identity.Season.Value.ToString(CultureInfo.InvariantCulture)
                       + "_e" + identity.Episode.Value.ToString(CultureInfo.InvariantCulture);
            }

            if (!identity.IsMovie)
            {
                if (!string.IsNullOrEmpty(identity.DisplayOrder))
                {
                    key += "_o" + identity.DisplayOrder;
                }

                if (identity.TvdbEpisodeId.HasValue)
                {
                    key += "_ep" + identity.TvdbEpisodeId.Value.ToString(CultureInfo.InvariantCulture);
                }
            }

            return key + "_src" + BuildEnabledSourcesSegment(enabled);
        }

        /// <summary>启用刮削源集合 → 缓存键片段（固定优先序；空集合为 "none"）。</summary>
        internal static string BuildEnabledSourcesSegment(IEnumerable<string> enabledSources)
        {
            var enabled = CommunityScrapeSources.Normalize(enabledSources);
            return enabled.Count == 0 ? "none" : string.Join("+", enabled);
        }

        private static string BuildIdentityKeyPart(CommunityIdentity identity, List<string> enabled)
        {
            foreach (var source in enabled)
            {
                if (source == CommunityScrapeSources.Tvdb && identity.TvdbId.HasValue)
                {
                    return "tvdb:" + identity.TvdbId.Value.ToString(CultureInfo.InvariantCulture);
                }

                if (source == CommunityScrapeSources.Tmdb && identity.TmdbId.HasValue)
                {
                    return "tmdb:" + identity.TmdbId.Value.ToString(CultureInfo.InvariantCulture);
                }

                if (source == CommunityScrapeSources.Imdb && !string.IsNullOrWhiteSpace(identity.ImdbId))
                {
                    return "imdb:" + identity.ImdbId;
                }

                if (source == CommunityScrapeSources.AniList && identity.AniListId.HasValue)
                {
                    return "anilist:" + identity.AniListId.Value.ToString(CultureInfo.InvariantCulture);
                }

                if (source == CommunityScrapeSources.AniDb && identity.AniDbId.HasValue)
                {
                    return "anidb:" + identity.AniDbId.Value.ToString(CultureInfo.InvariantCulture);
                }

                if (source == CommunityScrapeSources.MyAnimeList && identity.MyAnimeListId.HasValue)
                {
                    return "mal:" + identity.MyAnimeListId.Value.ToString(CultureInfo.InvariantCulture);
                }
            }

            return "none";
        }

        /// <summary>
        /// 闸门 3：本地缺哪个片段（缺 IntroStart 或缺 CreditsStart 之一才算缺；
        /// 有标记但值不完整时按缺处理）。
        /// 只认**本地检测值**（#ECS）：社区值（#VMDB）与内嵌章节映射值（#VMCH）不算
        /// 「本地已有」—— 否则同一次刷新里先写入的 #VMCH 会把社区查询永久挡掉，
        /// 「社区值 &gt; 本地检测值」的优先级也就无从体现。
        /// </summary>
        internal static (bool NeedIntro, bool NeedCredits) GetMissingSegments(BaseItem item)
        {
            var api = Plugin.ChapterMarkerApi;
            if (api == null || item == null)
            {
                return (false, false);
            }

            var values = api.GetEcsMarkerValues(item);
            var needIntro = !values.IntroStart.HasValue || !values.IntroEnd.HasValue;
            var needCredits = !values.CreditsStart.HasValue;
            return (needIntro, needCredits);
        }
    }
}
