using Emby.Web.GenericEdit;
using Emby.Web.GenericEdit.Elements;
using Emby.Web.GenericEdit.Elements.List;
using MediaBrowser.Model.Attributes;
using MediaBrowser.Model.LocalizationAttributes;
using System.ComponentModel;
using ViewMate.Properties;

namespace ViewMate.Options.View
{
    /// <summary>
    /// 失效列表弹窗的数据容器（全是视图态，不落盘）。
    /// 只有两个语义标签：已确认失效（可勾选/删除）、失败（未确认）（只读/可导出）；
    /// 正常已探测的 STRM 不出现在任何列表里。
    /// </summary>
    public class StrmProbeInvalidListDialogOptions : EditableOptionsBase
    {
        public override string EditorTitle => Resources.StrmProbe_DialogTitle;

        public override string EditorDescription => Resources.StrmProbe_DialogDescription;

        public ButtonItem TabConfirmedButton { get; set; } = new ButtonItem(Resources.StrmProbe_DialogTabConfirmed)
        {
            CommandId = "StrmTab:confirmed",
        };

        public ButtonItem TabFailedButton { get; set; } = new ButtonItem(Resources.StrmProbe_DialogTabFailed)
        {
            CommandId = "StrmTab:failed",
        };

        [DisplayNameL("StrmProbe_DialogSearchField", typeof(Resources))]
        [DescriptionL("StrmProbe_DialogSearchDesc", typeof(Resources))]
        [AutoPostBack("StrmSearch", nameof(SearchText))]
        public string SearchText { get; set; } = string.Empty;

        public LabelItem PageInfoLabel { get; set; } = new LabelItem(string.Empty);

        public ButtonItem PrevPageButton { get; set; } = new ButtonItem(Resources.StrmProbe_DialogPrevPage)
        {
            CommandId = "StrmPrevPage",
        };

        public ButtonItem NextPageButton { get; set; } = new ButtonItem(Resources.StrmProbe_DialogNextPage)
        {
            CommandId = "StrmNextPage",
        };

        public ButtonItem SelectAllButton { get; set; } = new ButtonItem(Resources.StrmProbe_DialogSelectPage)
        {
            CommandId = "StrmSelectAll",
        };

        [DisplayName("列表")]
        public GenericItemList Rows { get; set; } = new GenericItemList();

        [DisplayNameL("StrmProbe_DialogRemoveSiblings", typeof(Resources))]
        [DescriptionL("StrmProbe_DialogRemoveSiblingsDesc", typeof(Resources))]
        public bool RemoveSiblingFilesTemp { get; set; } = true;

        [DisplayNameL("StrmProbe_DialogRemoveFolder", typeof(Resources))]
        [DescriptionL("StrmProbe_DialogRemoveFolderDesc", typeof(Resources))]
        public bool RemoveFolderTemp { get; set; } = false;

        public ButtonItem DeleteSelectedButton { get; set; } = new ButtonItem(Resources.StrmProbe_DialogDeleteSelected)
        {
            CommandId = "StrmDeleteSelected",
        };

        public ButtonItem ExportCsvButton { get; set; } = new ButtonItem(Resources.StrmProbe_DialogExportCsv)
        {
            CommandId = "StrmExportCsv",
        };

        public StatusItem MessageStatus { get; set; } = new StatusItem();
    }
}
