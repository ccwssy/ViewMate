using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace ViewMate.StrmProbe
{
    internal sealed class StrmOriginIdentity
    {
        internal string Origin { get; set; } = string.Empty;
        internal string Display { get; set; } = string.Empty;
        internal string Scheme { get; set; } = string.Empty;
        internal string Host { get; set; } = string.Empty;
        internal int Port { get; set; }
    }

    /// <summary>
    /// .strm 首行解析、URL SHA256、origin 自动提取与日志脱敏。
    /// 不写死任何主机/端口/服务名；所有 origin 都从 .strm 内容运行时提取。
    /// </summary>
    internal static class StrmProbeUrl
    {
        private static readonly Regex UrlInTextPattern =
            new Regex(@"https?://[^\s""'<>]+", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        internal static string ReadAllTextSafe(string path)
        {
            try
            {
                if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
                var text = File.ReadAllText(path, Encoding.UTF8);
                if (text.Length > 0 && text[0] == '\uFEFF')
                {
                    text = text.Substring(1);
                }

                return text;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// 路径本身是符号链接且链最终指向不存在的目标（悬空链）。
        /// 纯文件系统判定，不读内容；非链接、目标存在、判定异常一律返回 false。
        /// </summary>
        internal static bool IsDanglingSymlink(string path)
        {
            try
            {
                if (string.IsNullOrEmpty(path)) return false;
                var info = new FileInfo(path);
                if (string.IsNullOrEmpty(info.LinkTarget)) return false;

                var target = File.ResolveLinkTarget(path, returnFinalTarget: true);
                return target == null || !target.Exists;
            }
            catch
            {
                return false;
            }
        }

        internal static string FirstNonEmptyLine(string text)
        {
            if (string.IsNullOrEmpty(text)) return string.Empty;
            using (var reader = new StringReader(text))
            {
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    if (!string.IsNullOrWhiteSpace(line))
                    {
                        return line.Trim();
                    }
                }
            }

            return string.Empty;
        }

        internal static string Sha256Hex(string value)
        {
            using (var sha = SHA256.Create())
            {
                var bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(value ?? string.Empty));
                var sb = new StringBuilder(bytes.Length * 2);
                foreach (var b in bytes)
                {
                    sb.Append(b.ToString("x2"));
                }

                return sb.ToString();
            }
        }

        internal static StrmProbeTarget Analyze(string firstLine)
        {
            var line = firstLine ?? string.Empty;
            var target = new StrmProbeTarget
            {
                FirstLine = line,
                UrlHash = Sha256Hex(line),
                Valid = false,
            };

            if (string.IsNullOrEmpty(line))
            {
                return target;
            }

            var isHttp = line.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                || line.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

            if (isHttp)
            {
                if (Uri.TryCreate(line, UriKind.Absolute, out var uri)
                    && (string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
                    && !string.IsNullOrEmpty(uri.Host))
                {
                    target.Valid = true;
                    target.IsHttp = true;
                    target.IsRemote = true;
                    // 原样交给探测 API：不做任何编码/解码/改写
                    target.TargetValue = line;
                }

                return target;
            }

            // §2.9-11：首行是非 http(s) 且为存在的本地绝对路径时视为有效探测对象
            try
            {
                if (Path.IsPathRooted(line) && File.Exists(line))
                {
                    target.Valid = true;
                    target.IsHttp = false;
                    target.IsRemote = false;
                    target.TargetValue = line;
                }
            }
            catch
            {
                target.Valid = false;
            }

            return target;
        }

        internal static bool TryParseOrigin(string url, out StrmOriginIdentity origin)
        {
            origin = null;
            if (string.IsNullOrEmpty(url)) return false;

            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
            if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (string.IsNullOrEmpty(uri.Host)) return false;

            var scheme = uri.Scheme.ToLowerInvariant();
            var host = uri.Host;
            var port = uri.Port;
            if (port <= 0)
            {
                port = scheme == "https" ? 443 : 80;
            }

            var displayHost = host.IndexOf(':') >= 0 && !host.StartsWith("[", StringComparison.Ordinal)
                ? "[" + host + "]"
                : host;

            origin = new StrmOriginIdentity
            {
                Scheme = scheme,
                Host = host,
                Port = port,
                Display = displayHost + ":" + port,
                Origin = scheme + "://" + displayHost + ":" + port,
            };
            return true;
        }

        /// <summary>日志脱敏：去掉 query/fragment 并把路径截短，避免把 token/签名写进日志。</summary>
        internal static string SanitizeForLog(string text)
        {
            if (string.IsNullOrEmpty(text)) return text;
            try
            {
                var sanitized = UrlInTextPattern.Replace(text, match =>
                {
                    return "<url>";
                });

                if (sanitized.Length > 240)
                {
                    sanitized = sanitized.Substring(0, 240) + "…";
                }

                return sanitized;
            }
            catch
            {
                return "***";
            }
        }
    }
}
