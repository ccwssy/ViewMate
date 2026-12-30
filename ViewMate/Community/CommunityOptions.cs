using System;
using System.Collections.Generic;
using ViewMate.Options;

namespace ViewMate.Community
{
    /// <summary>
    /// 社区数据三开关与两把 key 的统一读取口。
    /// 唯一配置真源是 <see cref="PluginOptions"/>（观影助手.json）：
    /// 总开关/自动补打在 <see cref="IntroSkipOptions"/>，共享开关与两把 key 在 <see cref="CommunityShareOptions"/>。
    /// 旧 PluginConfiguration（XML）只在启动时做一次性迁移，之后只读、不再被本模块读取。
    /// </summary>
    internal static class CommunityOptions
    {
        private static PluginOptions Options => Plugin.Instance?.MainOptionsStore?.GetOptions();

        private static IntroSkipOptions IntroSkip => Options?.IntroSkipOptions;

        private static CommunityShareOptions Share => Options?.CommunityShareOptions;

        /// <summary>总开关：关 = 查询与共享全部静默。</summary>
        internal static bool DataEnabled => IntroSkip?.EnableCommunityData == true;

        /// <summary>「自动补打」（获取侧）：总开关 + 本开关都开才会查询。</summary>
        internal static bool FetchEnabled => DataEnabled && IntroSkip?.EnableCommunityFetch == true;

        /// <summary>「共享本机检测结果」（提交侧）。</summary>
        internal static bool ShareEnabled => DataEnabled && Share?.EnableCommunityShare == true;

        /// <summary>TheIntroDB key（可为空：无 key 低额度）。</summary>
        internal static string TheIntroDbKey => (Share?.TheIntroDbApiKey ?? string.Empty).Trim();

        /// <summary>IntroDB key（可为空：查询免 key，仅提交需要）。</summary>
        internal static string IntroDbKey => (Share?.IntroDbApiKey ?? string.Empty).Trim();

        /// <summary>
        /// 启用的刮削源（固定优先序 = TheIntroDB 查询候选顺序）。
        /// 缺字段的旧 JSON 按默认值：tvdb/tmdb/imdb 开，动漫三项关。
        /// </summary>
        internal static List<string> EnabledScrapeSources()
        {
            var share = Share;
            if (share == null)
            {
                return CommunityScrapeSources.Enabled(true, true, true, false, false, false);
            }

            return CommunityScrapeSources.Enabled(
                share.EnableTvdbSource,
                share.EnableTmdbSource,
                share.EnableImdbSource,
                share.EnableAniListSource,
                share.EnableAniDbSource,
                share.EnableMyAnimeListSource);
        }
    }
}
