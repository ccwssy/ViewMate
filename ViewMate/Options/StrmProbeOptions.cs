using Emby.Web.GenericEdit;
using Emby.Web.GenericEdit.Elements;
using Emby.Web.GenericEdit.Elements.List;
using MediaBrowser.Model.Attributes;
using MediaBrowser.Model.LocalizationAttributes;
using System.ComponentModel;
using ViewMate.Properties;

namespace ViewMate.Options
{
    /// <summary>
    /// 「STRM 媒体信息」配置段（唯一数据源为插件配置文件 JSON 的 StrmProbeOptions 段）。
    /// 所有开关默认安全：总开关默认 false，老配置升级后不会自动开跑。
    /// 只读状态字段只由页面构造时填充，保存链写回前一律清空，不落盘。
    /// </summary>
    public class StrmProbeOptions : EditableOptionsBase
    {
        [DisplayNameL("StrmProbe_EditorTitle", typeof(Resources))]
        public override string EditorTitle => Resources.StrmProbe_EditorTitle;

        public override string EditorDescription => Resources.StrmProbe_EditorDescription + "\n\u00a0";

        [DisplayNameL("StrmProbe_Field_EnableStrmProbe", typeof(Resources))]
        [DescriptionL("StrmProbe_Desc_EnableStrmProbe", typeof(Resources))]
        [Required]
        public bool EnableStrmProbe { get; set; } = false;

        [DisplayNameL("StrmProbe_Field_AutoProbeOnItemAdded", typeof(Resources))]
        [DescriptionL("StrmProbe_Desc_AutoProbeOnItemAdded", typeof(Resources))]
        [Required]
        [VisibleCondition("EnableStrmProbe", SimpleCondition.IsTrue)]
        public bool AutoProbeOnItemAdded { get; set; } = true;

        [DisplayNameL("StrmProbe_Field_EnableScheduledBackfill", typeof(Resources))]
        [DescriptionL("StrmProbe_Desc_EnableScheduledBackfill", typeof(Resources))]
        [Required]
        [VisibleCondition("EnableStrmProbe", SimpleCondition.IsTrue)]
        public bool EnableScheduledBackfill { get; set; } = true;

        [DisplayNameL("StrmProbe_Field_ScheduleTime", typeof(Resources))]
        [DescriptionL("StrmProbe_Desc_ScheduleTime", typeof(Resources))]
        [VisibleCondition("EnableScheduledBackfill", SimpleCondition.IsTrue)]
        public string ScheduleTime { get; set; } = "03:30";

        [DisplayNameL("StrmProbe_Field_ShowAdvancedSettings", typeof(Resources))]
        [DescriptionL("StrmProbe_Desc_ShowAdvancedSettings", typeof(Resources))]
        [Required]
        [VisibleCondition("EnableStrmProbe", SimpleCondition.IsTrue)]
        public bool ShowAdvancedSettings { get; set; } = false;

        [DisplayNameL("StrmProbe_Field_ProbeConcurrency", typeof(Resources))]
        [DescriptionL("StrmProbe_Desc_ProbeConcurrency", typeof(Resources))]
        [MinValue(1), MaxValue(4)]
        [VisibleCondition("ShowAdvancedSettings", SimpleCondition.IsTrue)]
        public int ProbeConcurrency { get; set; } = 2;

        [DisplayNameL("StrmProbe_Field_FailureCooldownHours", typeof(Resources))]
        [DescriptionL("StrmProbe_Desc_FailureCooldownHours", typeof(Resources))]
        [MinValue(1), MaxValue(168)]
        [VisibleCondition("ShowAdvancedSettings", SimpleCondition.IsTrue)]
        public int FailureCooldownHours { get; set; } = 24;

        [DisplayNameL("StrmProbe_Field_ProbeTimeoutSeconds", typeof(Resources))]
        [DescriptionL("StrmProbe_Desc_ProbeTimeoutSeconds", typeof(Resources))]
        [MinValue(1), MaxValue(60)]
        [VisibleCondition("ShowAdvancedSettings", SimpleCondition.IsTrue)]
        public int ProbeTimeoutSeconds { get; set; } = 5;

        [DisplayNameL("StrmProbe_Field_LibraryScopeFilter", typeof(Resources))]
        [DescriptionL("StrmProbe_Desc_LibraryScopeFilter", typeof(Resources))]
        [VisibleCondition("ShowAdvancedSettings", SimpleCondition.IsTrue)]
        public string LibraryScopeFilter { get; set; } = string.Empty;

        [DisplayNameL("StrmProbe_Field_ReProbeOnUrlChangeDays", typeof(Resources))]
        [DescriptionL("StrmProbe_Desc_ReProbeOnUrlChangeDays", typeof(Resources))]
        [MinValue(0), MaxValue(365)]
        [VisibleCondition("ShowAdvancedSettings", SimpleCondition.IsTrue)]
        public int ReProbeOnUrlChangeDays { get; set; } = 7;

        [DisplayNameL("StrmProbe_Field_ManualBackfillLimit", typeof(Resources))]
        [DescriptionL("StrmProbe_Desc_ManualBackfillLimit", typeof(Resources))]
        [MinValue(0)]
        [VisibleCondition("EnableStrmProbe", SimpleCondition.IsTrue)]
        public int ManualBackfillLimit { get; set; } = 0;

        [DisplayNameL("StrmProbe_Field_TriggerManualBackfill", typeof(Resources))]
        [DescriptionL("StrmProbe_Desc_TriggerManualBackfill", typeof(Resources))]
        [Required]
        [VisibleCondition("EnableStrmProbe", SimpleCondition.IsTrue)]
        public bool TriggerManualBackfill { get; set; } = false;

        [DisplayNameL("StrmProbe_Field_TriggerManualReprobe", typeof(Resources))]
        [DescriptionL("StrmProbe_Desc_TriggerManualReprobe", typeof(Resources))]
        [Required]
        [VisibleCondition("EnableStrmProbe", SimpleCondition.IsTrue)]
        public bool TriggerManualReprobe { get; set; } = false;

        [DisplayNameL("StrmProbe_Field_TriggerStopBackfill", typeof(Resources))]
        [DescriptionL("StrmProbe_Desc_TriggerStopBackfill", typeof(Resources))]
        [Required]
        [VisibleCondition("EnableStrmProbe", SimpleCondition.IsTrue)]
        public bool TriggerStopBackfill { get; set; } = false;

        [DisplayNameL("StrmProbe_Field_EnableInvalidCleanup", typeof(Resources))]
        [DescriptionL("StrmProbe_Desc_EnableInvalidCleanup", typeof(Resources))]
        [Required]
        [VisibleCondition("EnableStrmProbe", SimpleCondition.IsTrue)]
        public bool EnableInvalidCleanup { get; set; } = false;

        [DisplayNameL("StrmProbe_Field_CleanupRemoveSiblingFiles", typeof(Resources))]
        [DescriptionL("StrmProbe_Desc_CleanupRemoveSiblingFiles", typeof(Resources))]
        [Required]
        [VisibleCondition("EnableInvalidCleanup", SimpleCondition.IsTrue)]
        public bool CleanupRemoveSiblingFiles { get; set; } = true;

        [DisplayNameL("StrmProbe_Field_CleanupRemoveFolder", typeof(Resources))]
        [DescriptionL("StrmProbe_Desc_CleanupRemoveFolder", typeof(Resources))]
        [Required]
        [VisibleCondition("EnableInvalidCleanup", SimpleCondition.IsTrue)]
        public bool CleanupRemoveFolder { get; set; } = false;

        [DisplayNameL("StrmProbe_Field_TriggerManualCleanup", typeof(Resources))]
        [DescriptionL("StrmProbe_Desc_TriggerManualCleanup", typeof(Resources))]
        [Required]
        [VisibleCondition("EnableInvalidCleanup", SimpleCondition.IsTrue)]
        public bool TriggerManualCleanup { get; set; } = false;

        // ── 只读状态（页面构造时填充；保存前清空，不落盘） ──

        [DisplayNameL("StrmProbe_SectionStatus", typeof(Resources))]
        public GenericItemList ReadonlyStatusList { get; set; } = new GenericItemList();

        [DisplayNameL("StrmProbe_SectionConnectivity", typeof(Resources))]
        public GenericItemList ConnectivityList { get; set; } = new GenericItemList();

        public StatusItem OperationStatus { get; set; } = new StatusItem();
    }
}
