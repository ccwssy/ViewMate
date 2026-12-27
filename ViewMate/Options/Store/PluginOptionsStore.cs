using MediaBrowser.Common;
using MediaBrowser.Model.Logging;
using System;
using System.Collections.Generic;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Unicode;
using ViewMate.Options.UIBaseClasses.Store;

namespace ViewMate.Options.Store
{
    /// <summary>
    /// 观影助手.json 的读写口（PluginOptions 单文件）。保存前统一清理渲染态/一次性字段：
    /// 引用型展示字段置 null（Emby 序列化器省略 null 值，键不落盘），bool 型 Trigger* 复位并在
    /// 序列化后的 JSON 里按名剔除，保证「保存后 json 无 VersionInfoList/MessageStatus/OverridesNotice/
    /// CommunityStatus/ProviderCoverageStatus/Trigger*」；返回视图前各页按既有模式重建展示值。
    /// </summary>
    public class PluginOptionsStore : SimpleFileStore<PluginOptions>
    {
        /// <summary>渲染态/一次性字段名（与 ResetTransientFields 对应；对象键层级无关）。</summary>
        private static readonly HashSet<string> TransientFieldNames = new HashSet<string>(StringComparer.Ordinal)
        {
            "VersionInfoList",
            "MessageStatus",
            "OverridesNotice",
            "CommunityStatus",
            "ProviderCoverageStatus",
        };

        private static readonly JsonSerializerOptions RewriteOptions = new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.Create(UnicodeRanges.All),
        };

        public PluginOptionsStore(IApplicationHost applicationHost, ILogger logger, string pluginFullName)
            : base(applicationHost, logger, pluginFullName)
        {
        }

        public override void SetOptions(PluginOptions newOptions)
        {
            if (newOptions == null)
            {
                throw new ArgumentNullException(nameof(newOptions));
            }

            ResetTransientFields(newOptions);
            base.SetOptions(newOptions);
        }

        /// <summary>在写盘前剔除残留的瞬时键（bool 型 Trigger* 无法置 null，只能按名剔除）。</summary>
        protected override string FilterSerializedOptions(string json)
        {
            if (string.IsNullOrWhiteSpace(json))
            {
                return json;
            }

            var root = JsonNode.Parse(json);
            if (root == null)
            {
                return json;
            }

            StripTransientKeys(root);
            return root.ToJsonString(RewriteOptions);
        }

        private static bool IsTransientKey(string name)
        {
            return name.StartsWith("Trigger", StringComparison.Ordinal) || TransientFieldNames.Contains(name);
        }

        private static void StripTransientKeys(JsonNode node)
        {
            if (node is JsonObject obj)
            {
                List<string> toRemove = null;
                foreach (var pair in obj)
                {
                    if (IsTransientKey(pair.Key))
                    {
                        (toRemove ??= new List<string>()).Add(pair.Key);
                    }
                    else
                    {
                        StripTransientKeys(pair.Value);
                    }
                }

                if (toRemove != null)
                {
                    foreach (var name in toRemove)
                    {
                        obj.Remove(name);
                    }
                }
            }
            else if (node is JsonArray array)
            {
                foreach (var item in array)
                {
                    StripTransientKeys(item);
                }
            }
        }

        /// <summary>保存前清理渲染态与一次性触发字段（各页共用，不再各自复制粘贴）。</summary>
        private static void ResetTransientFields(PluginOptions options)
        {
            var pinyin = options.PinyinOptions;
            if (pinyin != null)
            {
                pinyin.MessageStatus = null;
                pinyin.OverridesNotice = null;
            }

            var introSkip = options.IntroSkipOptions;
            if (introSkip != null)
            {
                introSkip.CommunityStatus = null;
                introSkip.ProviderCoverageStatus = null;
            }

            var about = options.AboutOptions;
            if (about != null)
            {
                about.VersionInfoList = null;
            }

            var versionCheck = options.VersionCheckOptions;
            if (versionCheck != null)
            {
                versionCheck.TriggerManualCheck = false;
            }

            var strmProbe = options.StrmProbeOptions;
            if (strmProbe != null)
            {
                strmProbe.TriggerManualBackfill = false;
                strmProbe.TriggerManualReprobe = false;
                strmProbe.TriggerStopBackfill = false;
                strmProbe.TriggerManualCleanup = false;
            }
        }
    }
}
