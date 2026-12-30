using Emby.Web.GenericEdit;
using Emby.Web.GenericEdit.Elements;
using System.ComponentModel;
using ViewMate.Properties;

namespace ViewMate.Options.View
{
    /// <summary>
    /// 弹窗 2「社区数据配置」：共享子开关 + 两把 API key + 说明文字。
    /// 「获取」已在主 tab 直挂（文案「自动补打」，同一个 EnableCommunityFetch 字段），本弹窗不再重复放置。
    /// API 基址不做用户可配（代码常量两域）。
    /// </summary>
    public class CommunityDataDialogOptions : EditableOptionsBase
    {
        public override string EditorTitle => Resources.Community_Dialog_Title;

        public override string EditorDescription =>
            Resources.Community_Dialog_Intro
            + "\n刮削源按 TVDB → TMDB → IMDb → AniList → AniDB → MyAnimeList 顺序逐个尝试，未勾选不参与；全部未勾 = 不查询。";

        /// <summary>刮削源勾选（顺序 = TheIntroDB 查询优先序）。</summary>
        [DisplayName("TVDB")]
        [Description("剧集主编号；支持分季、集序与单集编号")]
        public bool EnableTvdbSource { get; set; } = true;

        [DisplayName("TMDB")]
        [Description("电影与剧集通用编号")]
        public bool EnableTmdbSource { get; set; } = true;

        [DisplayName("IMDb")]
        [Description("兜底通用编号")]
        public bool EnableImdbSource { get; set; } = true;

        [DisplayName("AniList")]
        [Description("动漫条目编号；需 Emby 条目带 AniList 编号；只按条目内集号查询，不带季号或集序")]
        public bool EnableAniListSource { get; set; } = false;

        [DisplayName("AniDB")]
        [Description("动漫条目编号；需 Emby 条目带 AniDB 编号；只按条目内集号查询，不带季号或集序")]
        public bool EnableAniDbSource { get; set; } = false;

        [DisplayName("MyAnimeList")]
        [Description("动漫条目编号；需 Emby 条目带 MyAnimeList 编号；只按条目内集号查询，不带季号或集序")]
        public bool EnableMyAnimeListSource { get; set; } = false;

        /// <summary>共享子开关：把本地检测结果提交回社区（计划任务，12h 一趟，本版 dry-run）。</summary>
        [DisplayName("共享本机检测结果")]
        [Description("每 12 小时把本地检测到的片头/片尾（不含手动锁定值与内嵌章节映射值）提交回社区库")]
        public bool EnableCommunityShare { get; set; } = false;

        [DisplayName("TheIntroDB API Key")]
        [Description("在 theintrodb.org 官网申请。留空 = 匿名查询（额度较低），且无法提交")]
        public string TheIntroDbApiKey { get; set; } = string.Empty;

        [DisplayName("IntroDB API Key")]
        [Description("在 introdb.app 官网申请。留空 = 匿名查询，且无法提交")]
        public string IntroDbApiKey { get; set; } = string.Empty;

        /// <summary>弹窗内状态条（非 null，避免客户端 spinner 永不结束）。</summary>
        public StatusItem MessageStatus { get; set; } = new StatusItem();
    }
}
