using Emby.Web.GenericEdit;
using Emby.Web.GenericEdit.Elements;
using MediaBrowser.Model.Attributes;
using System.ComponentModel;

namespace ViewMate.Options
{
    public class PluginOptions : EditableOptionsBase
    {
        public override string EditorTitle => "观影助手";

        public override string EditorDescription => string.Empty;

        [DisplayName("拼音搜索")]
        public Pinyin.PinyinOptions PinyinOptions { get; set; } = new Pinyin.PinyinOptions();

        [DisplayName("片头尾跳过")]
        public IntroSkipOptions IntroSkipOptions { get; set; } = new IntroSkipOptions();

        [DisplayName("版本更新")]
        public VersionCheckSubOptions VersionCheckOptions { get; set; } = new VersionCheckSubOptions();

        [DisplayName("STRM 媒体信息")]
        public StrmProbeOptions StrmProbeOptions { get; set; } = new StrmProbeOptions();

        [DisplayName("社区数据配置")]
        public CommunityShareOptions CommunityShareOptions { get; set; } = new CommunityShareOptions();

        /// <summary>
        /// 旧 PluginConfiguration（XML）一次性迁移完成标记：置位后迁移规则不再执行，
        /// 避免把用户之后在 Options 里改回默认的值又被旧 XML 非默认值覆盖。
        /// </summary>
        public bool LegacyConfigurationMigrated { get; set; } = false;

        [DisplayName("关于")]
        public AboutOptions AboutOptions { get; set; } = new AboutOptions();
    }

    /// <summary>
    /// 社区数据「共享本机检测结果」与两把 API key（唯一配置真源 = 观影助手.json 本段）。
    /// 社区总开关与「自动补打」仍属 <see cref="IntroSkipOptions"/>（片头尾跳过 tab）；本段只承载社区配置弹窗的字段。
    /// </summary>
    public class CommunityShareOptions
    {
        public bool EnableCommunityShare { get; set; } = false;

        public string TheIntroDbApiKey { get; set; } = string.Empty;

        public string IntroDbApiKey { get; set; } = string.Empty;

        /// <summary>刮削源勾选（缺字段的旧 JSON 走属性初始值；默认只走 tvdb/tmdb/imdb）。</summary>
        public bool EnableTvdbSource { get; set; } = true;

        public bool EnableTmdbSource { get; set; } = true;

        public bool EnableImdbSource { get; set; } = true;

        public bool EnableAniListSource { get; set; } = false;

        public bool EnableAniDbSource { get; set; } = false;

        public bool EnableMyAnimeListSource { get; set; } = false;
    }
}
