using Emby.Web.GenericEdit.Elements;
using Emby.Web.GenericEdit.Elements.List;
using MediaBrowser.Model.Plugins.UI.Views;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ViewMate.Options.UIBaseClasses.Views;
using ViewMate.Properties;
using ViewMate.StrmProbe;

namespace ViewMate.Options.View
{
    /// <summary>
    /// 「STRM 失效列表」弹窗：只有两个标签（已确认失效（默认）/ 失败（未确认））、搜索、
    /// 分页 50、跨页勾选、单行删除、批量删除、导出 CSV、两个临时选项。
    /// 「失败（未确认）」只读：无勾选、无行内删除、无批量删除，服务端也拒绝这些命令。
    /// 正常（已成功探测）的 STRM 不出现在任何列表里。
    /// 所有删除都走 StrmProbeService.CleanupPathsForDialogAsync 的同一套校验（不是绕过）。
    /// </summary>
    internal class StrmProbeInvalidListDialogView : PluginDialogView
    {
        internal const int PageSize = 50;

        private readonly StrmProbePageView _pageView;
        private readonly HashSet<string> _selected = new HashSet<string>(StringComparer.Ordinal);
        private string _activeTab = "confirmed";
        private int _pageIndex;
        private bool _deletedAny;
        private string _lastResultMessage;
        private string _lastMessage;
        private ItemStatus _lastStatus = ItemStatus.None;

        public StrmProbeInvalidListDialogView(
            string pluginId,
            StrmProbePageView pageView,
            bool defaultRemoveSiblings,
            bool defaultRemoveFolder)
            : base(pluginId)
        {
            _pageView = pageView;
            ContentData = new StrmProbeInvalidListDialogOptions
            {
                RemoveSiblingFilesTemp = defaultRemoveSiblings,
                RemoveFolderTemp = defaultRemoveFolder,
                PageInfoLabel = new LabelItem(string.Empty),
                Rows = new GenericItemList(),
                MessageStatus = new StatusItem(Resources.StrmProbe_DialogTitle, Resources.StrmProbe_DialogHint, ItemStatus.None),
            };

            OKButtonCaption = Resources.StrmProbe_DialogClose;
            DialogSize = MediaBrowser.Model.Plugins.UI.Views.Enums.DialogSize.FullScreenBorder;
            Rebuild(Resources.StrmProbe_DialogHint, ItemStatus.None);
        }

        private StrmProbeInvalidListDialogOptions Options => (StrmProbeInvalidListDialogOptions)ContentData;

        public override async Task<IPluginUIView> RunCommand(string itemId, string commandId, string data)
        {
            if (string.Equals(commandId, "DialogOk", StringComparison.Ordinal)
                || string.Equals(commandId, "DialogCancel", StringComparison.Ordinal)
                || string.Equals(commandId, "StrmClose", StringComparison.Ordinal)
                || string.Equals(commandId, "CancelEdit", StringComparison.Ordinal))
            {
                if (_deletedAny && !string.IsNullOrEmpty(_lastResultMessage))
                {
                    return _pageView.CreateRefreshedView(_lastResultMessage);
                }

                return _pageView;
            }

            ApplyFormData(data);

            if (string.Equals(commandId, "StrmRefreshStatus", StringComparison.Ordinal))
            {
                // 配置页 5 秒后台刷新（注入脚本点击隐藏刷新按钮）在弹窗打开时仍会把弹窗表单
                // 数据发到当前视图；框架会先用表单数据回填字段（LabelItem 提交为空），所以这里
                // 按当前选中/分页状态重建一次，保证分页信息行始终有文本、不发生整行显隐。
                Rebuild(_lastMessage, _lastStatus);
                return this;
            }

            if (string.IsNullOrEmpty(commandId))
            {
                Rebuild(null, ItemStatus.None);
                return this;
            }

            if (commandId.StartsWith("StrmTab:", StringComparison.Ordinal))
            {
                var tab = commandId.Substring("StrmTab:".Length);
                var next = string.Equals(tab, "failed", StringComparison.Ordinal) ? "failed" : "confirmed";
                if (!string.Equals(next, _activeTab, StringComparison.Ordinal))
                {
                    _selected.Clear();
                }

                _activeTab = next;
                _pageIndex = 0;
                Rebuild(null, ItemStatus.None);
                return this;
            }

            switch (commandId)
            {
                case "StrmSearch":
                    _pageIndex = 0;
                    Rebuild(null, ItemStatus.None);
                    return this;

                case "StrmPrevPage":
                    if (_pageIndex > 0) _pageIndex--;
                    Rebuild(null, ItemStatus.None);
                    return this;

                case "StrmNextPage":
                    _pageIndex++;
                    Rebuild(null, ItemStatus.None);
                    return this;

                case "StrmSelectAll":
                    if (!EnsureConfirmedTab("select-all")) return this;
                    ToggleSelectCurrentPage();
                    Rebuild(null, ItemStatus.None);
                    return this;

                case "StrmDeleteSelected":
                    if (!EnsureConfirmedTab("delete-selected")) return this;
                    await DeletePathsAsync(_selected.ToList());
                    return this;

                case "StrmExportCsv":
                    ExportCsv();
                    return this;
            }

            if (commandId.StartsWith("StrmToggleSelect:", StringComparison.Ordinal))
            {
                if (!EnsureConfirmedTab("toggle-select")) return this;
                var path = ResolvePathByToken(commandId.Substring("StrmToggleSelect:".Length));
                if (!string.IsNullOrEmpty(path))
                {
                    if (!_selected.Remove(path))
                    {
                        _selected.Add(path);
                    }
                }

                Rebuild(null, ItemStatus.None);
                return this;
            }

            if (commandId.StartsWith("StrmDeleteOne:", StringComparison.Ordinal))
            {
                if (!EnsureConfirmedTab("delete-one")) return this;
                var path = ResolvePathByToken(commandId.Substring("StrmDeleteOne:".Length));
                if (!string.IsNullOrEmpty(path))
                {
                    await DeletePathsAsync(new List<string> { path });
                }
                else
                {
                    Rebuild(Resources.StrmProbe_DialogEmpty, ItemStatus.Warning);
                }

                return this;
            }

            return this;
        }

        private bool EnsureConfirmedTab(string action)
        {
            if (string.Equals(_activeTab, "confirmed", StringComparison.Ordinal)) return true;

            Plugin.Instance?.Logger?.Warn(
                "[StrmProbe] dialog {0} rejected: active tab is '{1}' (read-only, cannot select or delete)",
                action, _activeTab);
            Rebuild(Resources.StrmProbe_DialogRejectNotConfirmed, ItemStatus.Warning);
            return false;
        }

        private async Task DeletePathsAsync(List<string> paths)
        {
            if (paths == null || paths.Count == 0)
            {
                Rebuild(Resources.StrmProbe_DialogSelectHint.Replace("{0}", "0"), ItemStatus.Warning);
                return;
            }

            var service = Plugin.StrmProbe;
            if (service == null)
            {
                Rebuild(Resources.StrmProbe_Notice_ServiceNotEnabled, ItemStatus.Warning);
                return;
            }

            StrmCleanupOutcome outcome;
            try
            {
                outcome = await service.CleanupPathsForDialogAsync(
                    paths,
                    Options.RemoveSiblingFilesTemp,
                    Options.RemoveFolderTemp,
                    CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Plugin.Instance?.Logger?.Warn("[StrmProbe] dialog cleanup failed: {0}",
                    StrmProbeUrl.SanitizeForLog(ex.Message));
                Rebuild(Resources.StrmProbe_DialogResult.Replace("{0}", "0").Replace("{1}", paths.Count.ToString()), ItemStatus.Failed);
                return;
            }

            if (outcome.Busy)
            {
                Rebuild(Resources.StrmProbe_DialogBusy, ItemStatus.Warning);
                return;
            }

            if (outcome.Deleted > 0)
            {
                _deletedAny = true;
            }

            foreach (var path in paths)
            {
                try
                {
                    if (!File.Exists(path))
                    {
                        _selected.Remove(path);
                    }
                }
                catch
                {
                    // 保留勾选
                }
            }

            var message = string.Format(
                CultureInfo.CurrentCulture,
                Resources.StrmProbe_DialogResult,
                outcome.Deleted,
                outcome.Skipped);
            if (outcome.Rejected > 0)
            {
                message += "；" + string.Format(
                    CultureInfo.CurrentCulture,
                    Resources.StrmProbe_DialogRejected,
                    outcome.Rejected);
            }

            _lastResultMessage = message;
            Rebuild(message, outcome.Deleted > 0 ? ItemStatus.Succeeded : ItemStatus.Warning);
        }

        private void ExportCsv()
        {
            var service = Plugin.StrmProbe;
            if (service == null)
            {
                Rebuild(Resources.StrmProbe_Notice_ServiceNotEnabled, ItemStatus.Warning);
                return;
            }

            List<StrmDialogRow> rows;
            try
            {
                rows = service.GetDialogData(_activeTab, Options.SearchText, out _, out _);
            }
            catch (Exception ex)
            {
                Plugin.Instance?.Logger?.Warn("[StrmProbe] dialog list failed: {0}", StrmProbeUrl.SanitizeForLog(ex.Message));
                Rebuild(Resources.StrmProbe_DialogEmpty, ItemStatus.Warning);
                return;
            }

            var path = service.ExportCsv(rows);
            if (string.IsNullOrEmpty(path))
            {
                Rebuild(Resources.StrmProbe_DialogEmpty, ItemStatus.Failed);
                return;
            }

            Rebuild(string.Format(CultureInfo.CurrentCulture, Resources.StrmProbe_DialogExportDone, path), ItemStatus.Succeeded);
        }

        private void ToggleSelectCurrentPage()
        {
            var rows = LoadRows(out _, out _);
            var pageRows = rows.Skip(_pageIndex * PageSize).Take(PageSize).ToList();
            if (pageRows.Count == 0) return;

            var allSelected = pageRows.All(r => _selected.Contains(r.Path));
            foreach (var row in pageRows)
            {
                if (allSelected) _selected.Remove(row.Path);
                else _selected.Add(row.Path);
            }
        }

        private List<StrmDialogRow> LoadRows(out int confirmedCount, out int failedCount)
        {
            var service = Plugin.StrmProbe;
            if (service != null)
            {
                return service.GetDialogData(_activeTab, Options.SearchText, out confirmedCount, out failedCount);
            }

            // 服务未启用时仍可查看状态里记录的失效数据（不执行删除）
            var entries = StrmProbeStateStore.GetEntriesSnapshot();
            confirmedCount = entries.Count(e => e.ConfirmedInvalid);
            failedCount = entries.Count(e => !e.ConfirmedInvalid && e.FailCount > 0);

            IEnumerable<StrmPathState> filtered;
            if (_activeTab == "failed")
            {
                filtered = entries.Where(e => !e.ConfirmedInvalid && e.FailCount > 0);
            }
            else
            {
                filtered = entries.Where(e => e.ConfirmedInvalid);
            }

            var q = (Options.SearchText ?? string.Empty).Trim();
            if (q.Length > 0)
            {
                filtered = filtered.Where(e =>
                    (e.Path ?? string.Empty).IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0);
            }

            return filtered.OrderBy(e => e.Path, StringComparer.Ordinal).Select(e => new StrmDialogRow
            {
                Path = e.Path,
                FailKind = e.FailKind ?? string.Empty,
                ConfirmedAtUtc = e.ConfirmedAtUtc,
                HasOtherVersionSibling = false,
            }).ToList();
        }

        private void Rebuild(string message, ItemStatus status)
        {
            var rows = LoadRows(out var confirmedCount, out var failedCount);
            var pageCount = Math.Max(1, (rows.Count + PageSize - 1) / PageSize);
            if (_pageIndex < 0) _pageIndex = 0;
            if (_pageIndex >= pageCount) _pageIndex = pageCount - 1;

            var pageRows = rows.Skip(_pageIndex * PageSize).Take(PageSize).ToList();

            Options.TabConfirmedButton = new ButtonItem(
                (_activeTab == "confirmed" ? "▶ " : string.Empty)
                + string.Format(CultureInfo.CurrentCulture, Resources.StrmProbe_DialogTabConfirmed, confirmedCount))
            {
                CommandId = "StrmTab:confirmed",
            };
            Options.TabFailedButton = new ButtonItem(
                (_activeTab == "failed" ? "▶ " : string.Empty)
                + string.Format(CultureInfo.CurrentCulture, Resources.StrmProbe_DialogTabFailed, failedCount))
            {
                CommandId = "StrmTab:failed",
            };

            Options.PageInfoLabel = new LabelItem(string.Format(
                CultureInfo.CurrentCulture,
                Resources.StrmProbe_DialogPageInfo,
                _pageIndex + 1,
                pageCount,
                PageSize,
                rows.Count,
                _selected.Count));

            var confirmedTab = string.Equals(_activeTab, "confirmed", StringComparison.Ordinal);
            if (!confirmedTab)
            {
                _selected.Clear();
            }

            var allPageSelected = pageRows.Count > 0 && pageRows.All(r => _selected.Contains(r.Path));
            Options.SelectAllButton = new ButtonItem(allPageSelected
                ? Resources.StrmProbe_DialogUnselectPage
                : Resources.StrmProbe_DialogSelectPage)
            {
                CommandId = "StrmSelectAll",
                IsEnabled = confirmedTab && pageRows.Count > 0,
            };
            Options.PrevPageButton = new ButtonItem(Resources.StrmProbe_DialogPrevPage)
            {
                CommandId = "StrmPrevPage",
                IsEnabled = _pageIndex > 0,
            };
            Options.NextPageButton = new ButtonItem(Resources.StrmProbe_DialogNextPage)
            {
                CommandId = "StrmNextPage",
                IsEnabled = _pageIndex < pageCount - 1,
            };
            Options.DeleteSelectedButton = new ButtonItem(string.Format(
                CultureInfo.CurrentCulture,
                Resources.StrmProbe_DialogDeleteSelected,
                _selected.Count))
            {
                CommandId = "StrmDeleteSelected",
                IsEnabled = confirmedTab && _selected.Count > 0,
            };
            Options.ExportCsvButton = new ButtonItem(Resources.StrmProbe_DialogExportCsv)
            {
                CommandId = "StrmExportCsv",
            };

            var list = new GenericItemList();
            if (pageRows.Count == 0)
            {
                list.Add(new GenericListItem
                {
                    PrimaryText = Resources.StrmProbe_DialogEmpty,
                    Status = ItemStatus.None,
                });
            }
            else
            {
                foreach (var row in pageRows)
                {
                    var selected = _selected.Contains(row.Path);
                    var token = RowToken(row.Path);
                    var failKind = string.IsNullOrEmpty(row.FailKind) ? Resources.StrmProbe_DialogNoItems : row.FailKind;
                    var confirmed = row.ConfirmedAtUtc.HasValue
                        ? row.ConfirmedAtUtc.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)
                        : Resources.StrmProbe_DialogNoItems;
                    var secondary = failKind + " ｜ " + confirmed;
                    if (row.HasOtherVersionSibling)
                    {
                        secondary += " ｜ " + Resources.StrmProbe_DialogOtherVersionsSuffix;
                    }

                    list.Add(new GenericListItem
                    {
                        PrimaryText = row.Path,
                        SecondaryText = secondary,
                        Status = row.ConfirmedAtUtc.HasValue ? ItemStatus.Warning : ItemStatus.None,
                        Toggle = confirmedTab
                            ? new ToggleButtonItem(string.Empty)
                            {
                                IsChecked = selected,
                                CommandId = "StrmToggleSelect:" + token,
                            }
                            : null,
                        Button1 = confirmedTab
                            ? new ButtonItem(Resources.StrmProbe_DialogDelete)
                            {
                                CommandId = "StrmDeleteOne:" + token,
                            }
                            : null,
                    });
                }
            }

            Options.Rows = list;
            var text = message ?? Resources.StrmProbe_DialogHint;
            _lastMessage = text;
            _lastStatus = status;
            Options.MessageStatus = new StatusItem(Resources.StrmProbe_DialogTitle, text, status);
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

                    Options.SearchText = FormDataReader.ReadString(root, nameof(Options.SearchText), Options.SearchText);
                    Options.RemoveSiblingFilesTemp = FormDataReader.ReadBool(
                        root, nameof(Options.RemoveSiblingFilesTemp), Options.RemoveSiblingFilesTemp);
                    Options.RemoveFolderTemp = FormDataReader.ReadBool(
                        root, nameof(Options.RemoveFolderTemp), Options.RemoveFolderTemp);
                }
            }
            catch (JsonException)
            {
                // 提交内容不是 JSON：保持当前值
            }
        }

        private static string RowToken(string path)
        {
            return StrmProbeUrl.Sha256Hex(path ?? string.Empty).Substring(0, 16);
        }

        private static string ResolvePathByToken(string token)
        {
            if (string.IsNullOrEmpty(token)) return null;
            foreach (var e in StrmProbeStateStore.GetEntriesSnapshot())
            {
                if (e == null || string.IsNullOrEmpty(e.Path)) continue;
                if (string.Equals(RowToken(e.Path), token, StringComparison.OrdinalIgnoreCase))
                {
                    return e.Path;
                }
            }

            return null;
        }
    }
}
