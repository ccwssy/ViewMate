using Emby.Web.GenericEdit.Elements;
using MediaBrowser.Model.Plugins.UI.Views;
using System;
using System.Text.Json;
using System.Threading.Tasks;
using ViewMate.Options.Store;
using ViewMate.Options.UIBaseClasses.Views;
using ViewMate.Properties;

namespace ViewMate.Options.View
{
    /// <summary>
    /// 弹窗 2「社区数据配置」。命令链：EditCommunityData（页面打开）→
    /// SaveCommunityData / CancelCommunityData（保存 / 关闭）。
    /// 保存只写 Options（观影助手.json 的 CommunityShareOptions 段，唯一配置真源），
    /// 不再双写旧 PluginConfiguration XML；回主 tab 时重建页面视图以刷新状态行。
    /// </summary>
    internal class CommunityDataDialogView : PluginDialogView
    {
        private readonly PluginOptionsStore _store;
        private readonly IntroSkipPageView _pageView;

        public CommunityDataDialogView(string pluginId, PluginOptionsStore store, IntroSkipPageView pageView)
            : base(pluginId)
        {
            _store = store;
            _pageView = pageView;

            var share = Plugin.Instance?.MainOptionsStore?.GetOptions()?.CommunityShareOptions ?? new CommunityShareOptions();
            ContentData = new CommunityDataDialogOptions
            {
                EnableTvdbSource = share.EnableTvdbSource,
                EnableTmdbSource = share.EnableTmdbSource,
                EnableImdbSource = share.EnableImdbSource,
                EnableAniListSource = share.EnableAniListSource,
                EnableAniDbSource = share.EnableAniDbSource,
                EnableMyAnimeListSource = share.EnableMyAnimeListSource,
                EnableCommunityShare = share.EnableCommunityShare,
                TheIntroDbApiKey = share.TheIntroDbApiKey ?? string.Empty,
                IntroDbApiKey = share.IntroDbApiKey ?? string.Empty,
                MessageStatus = new StatusItem(
                    Resources.Community_StatusTitle,
                    Resources.Community_Dialog_StatusHint,
                    ItemStatus.None),
            };

            OKButtonCaption = Resources.Community_SaveButton;
        }

        private CommunityDataDialogOptions Options => (CommunityDataDialogOptions)ContentData;

        public override Task<IPluginUIView> RunCommand(string itemId, string commandId, string data)
        {
            ApplyFormData(data);

            if (string.Equals(commandId, "DialogOk", StringComparison.Ordinal))
            {
                return Task.FromResult(Save());
            }

            if (string.Equals(commandId, "CancelCommunityData", StringComparison.Ordinal)
                || string.Equals(commandId, "CancelEdit", StringComparison.Ordinal)
                || string.Equals(commandId, "DialogCancel", StringComparison.Ordinal))
            {
                // 取消：不写盘、不改任何配置，直接回页面。
                return Task.FromResult<IPluginUIView>(_pageView);
            }

            return base.RunCommand(itemId, commandId, data);
        }

        private IPluginUIView Save()
        {
            var share = new CommunityShareOptions
            {
                EnableTvdbSource = Options.EnableTvdbSource,
                EnableTmdbSource = Options.EnableTmdbSource,
                EnableImdbSource = Options.EnableImdbSource,
                EnableAniListSource = Options.EnableAniListSource,
                EnableAniDbSource = Options.EnableAniDbSource,
                EnableMyAnimeListSource = Options.EnableMyAnimeListSource,
                EnableCommunityShare = Options.EnableCommunityShare,
                TheIntroDbApiKey = (Options.TheIntroDbApiKey ?? string.Empty).Trim(),
                IntroDbApiKey = (Options.IntroDbApiKey ?? string.Empty).Trim(),
            };

            // 维护者 2026-10-15 拍板：保存前自动关共享 ——
            // 两把 key trim 后都为空时，共享开关置 false 后再走写盘（不弹额外提示框，
            // 回主 tab 状态行显示「共享 关」即为用户可见反馈）。
            // 依据：CommunityShareTask 在两把 key 都空时本就跳过（不提交），
            // 旧行为会让状态行显示「共享 开」而实际无效（假开状态）。
            // 边界（本版取「都为空才关」）：只配其中一把时共享保持开着。
            if (string.IsNullOrWhiteSpace(share.TheIntroDbApiKey)
                && string.IsNullOrWhiteSpace(share.IntroDbApiKey)
                && share.EnableCommunityShare)
            {
                share.EnableCommunityShare = false;
                Plugin.Instance.Logger?.Info("[Community] 两把 key 未配置，共享开关已自动关闭（保存时前置检查）");
            }

            // 只改 CommunityShareOptions 段（观影助手.json 是唯一配置真源），其它段原样保留。
            var options = _store.ReloadOptions();
            options.CommunityShareOptions = share;
            _store.SetOptions(options);

            Plugin.Instance.Logger?.Info(
                "[Community] 社区配置已保存：共享={0}，TheIntroDB key={1}，IntroDB key={2}",
                share.EnableCommunityShare,
                string.IsNullOrWhiteSpace(share.TheIntroDbApiKey) ? "未配置" : "已配置",
                string.IsNullOrWhiteSpace(share.IntroDbApiKey) ? "未配置" : "已配置");

            return _pageView.CreateConfigSavedView(Resources.Community_SavedHint);
        }

        private void ApplyFormData(string data)
        {
            if (string.IsNullOrWhiteSpace(data)) return;

            try
            {
                using (var document = JsonDocument.Parse(data))
                {
                    var root = document.RootElement;
                    if (root.ValueKind != JsonValueKind.Object) return;

                    Options.EnableCommunityShare = FormDataReader.ReadBool(
                        root, nameof(Options.EnableCommunityShare), Options.EnableCommunityShare);
                    Options.EnableTvdbSource = FormDataReader.ReadBool(
                        root, nameof(Options.EnableTvdbSource), Options.EnableTvdbSource);
                    Options.EnableTmdbSource = FormDataReader.ReadBool(
                        root, nameof(Options.EnableTmdbSource), Options.EnableTmdbSource);
                    Options.EnableImdbSource = FormDataReader.ReadBool(
                        root, nameof(Options.EnableImdbSource), Options.EnableImdbSource);
                    Options.EnableAniListSource = FormDataReader.ReadBool(
                        root, nameof(Options.EnableAniListSource), Options.EnableAniListSource);
                    Options.EnableAniDbSource = FormDataReader.ReadBool(
                        root, nameof(Options.EnableAniDbSource), Options.EnableAniDbSource);
                    Options.EnableMyAnimeListSource = FormDataReader.ReadBool(
                        root, nameof(Options.EnableMyAnimeListSource), Options.EnableMyAnimeListSource);
                    Options.TheIntroDbApiKey = FormDataReader.ReadString(
                        root, nameof(Options.TheIntroDbApiKey), Options.TheIntroDbApiKey);
                    Options.IntroDbApiKey = FormDataReader.ReadString(
                        root, nameof(Options.IntroDbApiKey), Options.IntroDbApiKey);
                }
            }
            catch (JsonException)
            {
                // 提交内容不是 JSON：保持当前值，不阻断命令。
            }
        }
    }
}
