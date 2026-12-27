using System;
using System.Diagnostics;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;

namespace ViewMate.StrmProbe
{
    /// <summary>
    /// 单个 origin 的三态连通性检测：正常 / 证书异常 / 不可达。
    /// TCP（≤2s）→ https 时 TLS 握手（记录证书校验错误）→ HTTP GET /（≤2s）。
    /// 任何 HTTP 状态码都算存活；origin 完全来自 .strm 首行，无任何硬编码。
    /// </summary>
    internal static class StrmConnectivityChecker
    {
        private const int TcpTimeoutMs = 2000;
        private const int HttpTimeoutMs = 2000;

        internal static async Task<OriginConnectivityRecord> CheckAsync(
            StrmOriginIdentity origin,
            int strmCount,
            CancellationToken cancellationToken)
        {
            var record = new OriginConnectivityRecord
            {
                Origin = origin.Origin,
                Display = origin.Display,
                Scheme = origin.Scheme,
                Host = origin.Host,
                Port = origin.Port,
                StrmCount = strmCount,
                State = StrmConnectivityStates.Unreachable,
                Ok = false,
                LatencyMs = 0,
                LastCheckedUtc = DateTime.UtcNow,
            };

            var sw = Stopwatch.StartNew();
            var certError = false;

            try
            {
                using (var tcp = new TcpClient())
                {
                    using (var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                    {
                        timeoutCts.CancelAfter(TcpTimeoutMs);
                        await tcp.ConnectAsync(origin.Host, origin.Port).WaitAsync(timeoutCts.Token).ConfigureAwait(false);
                    }

                    if (string.Equals(origin.Scheme, "https", StringComparison.OrdinalIgnoreCase))
                    {
                        var capturedErrors = SslPolicyErrors.None;
                        using (var ssl = new SslStream(
                            tcp.GetStream(),
                            false,
                            (sender, cert, chain, errors) =>
                            {
                                capturedErrors |= errors;
                                return true;
                            }))
                        {
                            using (var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                            {
                                timeoutCts.CancelAfter(TcpTimeoutMs);
                                await ssl.AuthenticateAsClientAsync(
                                    new SslClientAuthenticationOptions
                                    {
                                        TargetHost = origin.Host,
                                        EnabledSslProtocols = SslProtocols.None,
                                    },
                                    timeoutCts.Token).ConfigureAwait(false);
                            }
                        }

                        if (capturedErrors != SslPolicyErrors.None)
                        {
                            certError = true;
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                record.State = StrmConnectivityStates.Unreachable;
                record.Ok = false;
                record.LatencyMs = (int)Math.Min(sw.ElapsedMilliseconds, int.MaxValue);
                record.LastCheckedUtc = DateTime.UtcNow;
                return record;
            }

            // HTTP GET /：任何 HTTP 状态码都算存活
            try
            {
                using (var handler = new HttpClientHandler())
                {
                    if (certError)
                    {
                        // 证书异常只提示不判死：用放宽校验的 handler 做 HTTP 存活确认
                        handler.ServerCertificateCustomValidationCallback = (request, cert, chain, errors) => true;
                    }

                    using (var client = new HttpClient(handler)
                    {
                        Timeout = Timeout.InfiniteTimeSpan,
                    })
                    {
                        client.DefaultRequestHeaders.ExpectContinue = false;
                        using (var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                        {
                            timeoutCts.CancelAfter(HttpTimeoutMs);
                            using (var request = new HttpRequestMessage(HttpMethod.Get, origin.Origin + "/"))
                            using (var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token).ConfigureAwait(false))
                            {
                                // 任何 HTTP 状态码 = 存活
                            }
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                if (!certError)
                {
                    record.State = StrmConnectivityStates.Unreachable;
                    record.Ok = false;
                    record.LatencyMs = (int)Math.Min(sw.ElapsedMilliseconds, int.MaxValue);
                    record.LastCheckedUtc = DateTime.UtcNow;
                    return record;
                }
            }

            record.State = certError ? StrmConnectivityStates.CertError : StrmConnectivityStates.Ok;
            record.Ok = true;
            record.LatencyMs = (int)Math.Min(sw.ElapsedMilliseconds, int.MaxValue);
            record.LastCheckedUtc = DateTime.UtcNow;
            return record;
        }
    }
}
