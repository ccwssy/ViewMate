using Emby.Web.GenericEdit;
using Emby.Web.GenericEdit.Elements;
using Emby.Web.GenericEdit.Elements.List;
using MediaBrowser.Model.LocalizationAttributes;
using ViewMate.Properties;
using System.ComponentModel;
using System.Reflection;

namespace ViewMate.Options
{
    public class AboutOptions : EditableOptionsBase
    {
        /// <summary>「关于」页隐藏的状态刷新按钮命令 id（由注入脚本点击，只重建列表不触发检查）。</summary>
        internal const string AboutRefreshStatusCommandId = "AboutRefreshStatus";

        [DisplayNameL("AboutOptions_EditorTitle_About", typeof(Resources))]
        public override string EditorTitle => Resources.AboutOptions_EditorTitle_About;

        public GenericItemList VersionInfoList { get; set; } = new GenericItemList();

        private static string GetVersionHash()
        {
            var assembly = Assembly.GetExecutingAssembly();
            var informationalVersion = assembly
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;

            var fullVersion = assembly.GetName().Version?.ToString();

            if (informationalVersion != null)
            {
                var parts = informationalVersion.Split('+');
                if (parts.Length > 1)
                    return $"v{fullVersion}+{parts[1].Substring(0, 7)}";
                return $"v{fullVersion ?? informationalVersion}";
            }

            return fullVersion != null ? $"v{fullVersion}" : "unknown";
        }

        public void Initialize()
        {
            VersionInfoList.Clear();

            VersionInfoList.Add(
                new GenericListItem
                {
                    PrimaryText = "观影助手",
                    Icon = IconNames.title,
                    IconMode = ItemListIconMode.SmallRegular,
                    HyperLink = "https://github.com/ccwssy/ViewMate",
                });

            VersionInfoList.Add(
                new GenericListItem
                {
                    PrimaryText = GetVersionHash(),
                    Icon = IconNames.info,
                    IconMode = ItemListIconMode.SmallRegular
                });

            // ── 版本检查状态 ──
            var statusText = Plugin.VersionCheckStatus;
            string displayText;
            var icon = IconNames.info;
            if (string.IsNullOrEmpty(statusText))
            {
                displayText = "未开始检查";
                icon = IconNames.info;
            }
            else
            {
                displayText = statusText;
                icon = Plugin.VersionCheckFailed || Plugin.HasUpdate ? IconNames.warning : IconNames.check;
            }
            VersionInfoList.Add(
                new GenericListItem
                {
                    PrimaryText = $"版本检查: {displayText}",
                    Icon = icon,
                    IconMode = ItemListIconMode.SmallRegular,
                    Button1 = new ButtonItem(Resources.About_RefreshStatus)
                    {
                        CommandId = AboutRefreshStatusCommandId,
                    },
                });

            VersionInfoList.Add(
                new GenericListItem
                {
                    PrimaryText = "GitHub 仓库",
                    Icon = IconNames.code,
                    IconMode = ItemListIconMode.SmallRegular,
                    HyperLink = "https://github.com/ccwssy/ViewMate",
                });

            VersionInfoList.Add(
                new GenericListItem
                {
                    PrimaryText = "AGPL v3 许可证",
                    Icon = IconNames.code,
                    IconMode = ItemListIconMode.SmallRegular,
                    HyperLink = "https://www.gnu.org/licenses/agpl-3.0",
                });

            VersionInfoList.Add(
                new GenericListItem
                {
                    PrimaryText = "上游: StrmAssistant_less",
                    Icon = IconNames.code,
                    IconMode = ItemListIconMode.SmallRegular,
                    HyperLink = "https://github.com/xinjiawei/StrmAssistant_less",
                });
            VersionInfoList.Add(
                new GenericListItem
                {
                    PrimaryText = "上游: StrmAssistant (原始版)",
                    Icon = IconNames.code,
                    IconMode = ItemListIconMode.SmallRegular,
                    HyperLink = "https://github.com/sjtuross/StrmAssistant",
                });
        }
    }
}
