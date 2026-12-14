using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using KMHServerAddon.Diagnostics;

namespace KMHServerAddon.Features.Media
{
    internal static class KmhMediaFetch
    {
        internal sealed class Result
        {
            public bool   Ok;
            public string Error = "";
            public byte[] Bytes;
            public string ContentType = "";
            public int    Hops;
        }

        internal static async Task<Result> GetAsync(string url, MediaConfig cfg, CancellationToken outer)
        {
            var result = new Result();
            if (cfg == null) { result.Error = "no config"; return result; }

            using var budget = CancellationTokenSource.CreateLinkedTokenSource(outer);
            budget.CancelAfter(TimeSpan.FromSeconds(cfg.Fetch.TimeoutSeconds));
            CancellationToken ct = budget.Token;

            string current = url;
            for (int hop = 0; hop <= cfg.Fetch.MaxRedirects; hop++)
            {
                // Every hop is re-judged: passing and then redirecting elsewhere is how a host rule gets bypassed.
                if (!Allowed(current, cfg, out string why))
                {
                    result.Error = hop == 0 ? $"refused: {why}" : $"redirect refused: {why}";
                    return result;
                }

                Uri uri;
                try { uri = new Uri(current); }
                catch { result.Error = "unparseable url"; return result; }

                if (!KmhMediaGuard.ResolveAndCheck(uri.Host, out List<IPAddress> addresses, out string addrWhy))
                {
                    result.Error = $"destination refused: {addrWhy}";
                    return result;
                }

                using HttpClient http = BuildClient(addresses, cfg);
                using var req = new HttpRequestMessage(HttpMethod.Get, uri);
                // Nothing here may identify the operator or carry authority from elsewhere in KMH.
                req.Headers.TryAddWithoutValidation("User-Agent", "KMH-Server-Addon media resolver");
                req.Headers.TryAddWithoutValidation("Accept", "image/*");

                HttpResponseMessage res;
                try { res = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { result.Error = "timed out"; return result; }
                catch (Exception ex) { result.Error = "fetch failed: " + ex.GetBaseException().Message; return result; }

                using (res)
                {
                    int code = (int)res.StatusCode;
                    if (code >= 300 && code < 400)
                    {
                        string location = res.Headers.Location?.ToString();
                        if (string.IsNullOrEmpty(location)) { result.Error = $"redirect {code} with no target"; return result; }
                        try { current = new Uri(uri, location).ToString(); }
                        catch { result.Error = "unfollowable redirect"; return result; }
                        result.Hops = hop + 1;
                        continue;
                    }

                    if (code != 200) { result.Error = $"HTTP {code}"; return result; }

                    byte[] body;
                    KMHServerAddon.Util.KmhBodyFailure failure;
                    // The fetch budget bounds the time; the shared reader bounds the size, declared or read.
                    try { (body, failure) = await KMHServerAddon.Util.KmhBoundedHttp.ReadBytesAsync(res, cfg.Images.MaxSourceBytes, Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false); }
                    catch (OperationCanceledException) { result.Error = "timed out reading"; return result; }
                    if (failure == KMHServerAddon.Util.KmhBodyFailure.TooLarge) { result.Error = $"source too large: over the {cfg.Images.MaxSourceBytes} byte limit"; return result; }
                    if (failure != KMHServerAddon.Util.KmhBodyFailure.None) { result.Error = "read failed: " + KMHServerAddon.Util.KmhBoundedHttp.Describe(failure); return result; }

                    result.Ok = true;
                    result.Bytes = body;
                    result.ContentType = res.Content.Headers.ContentType?.MediaType ?? "";
                    return result;
                }
            }

            result.Error = $"too many redirects (over {cfg.Fetch.MaxRedirects})";
            return result;
        }

        internal sealed class FileResult
        {
            public bool   Ok;
            public string Error = "";
            public int    Status;
            public long   Bytes;
        }

        // A video is too big for memory: streamed to a part-file under the same per-hop rules, a size cap and a stall limit.
        internal static async Task<FileResult> GetToFileAsync(string url, MediaConfig cfg, string target, long maxBytes,
                                                              TimeSpan budget, Action<long, long> progress, CancellationToken outer)
        {
            var result = new FileResult();
            using var whole = CancellationTokenSource.CreateLinkedTokenSource(outer);
            whole.CancelAfter(budget);
            CancellationToken ct = whole.Token;

            string current = url;
            for (int hop = 0; hop <= cfg.Fetch.MaxRedirects; hop++)
            {
                if (!Allowed(current, cfg, out string why)) { result.Error = hop == 0 ? $"refused: {why}" : $"redirect refused: {why}"; return result; }
                Uri uri;
                try { uri = new Uri(current); }
                catch { result.Error = "unparseable url"; return result; }
                if (!KmhMediaGuard.ResolveAndCheck(uri.Host, out List<IPAddress> addresses, out string addrWhy))
                { result.Error = $"destination refused: {addrWhy}"; return result; }

                using HttpClient http = BuildClient(addresses, cfg);
                http.Timeout = Timeout.InfiniteTimeSpan;
                using var req = new HttpRequestMessage(HttpMethod.Get, uri);
                req.Headers.TryAddWithoutValidation("User-Agent", "KMH-Server-Addon media resolver");
                req.Headers.TryAddWithoutValidation("Accept", "video/*, */*;q=0.5");

                HttpResponseMessage res;
                try { res = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { result.Error = "timed out"; return result; }
                catch (Exception ex) { result.Error = "fetch failed: " + ex.GetBaseException().Message; return result; }

                using (res)
                {
                    int code = (int)res.StatusCode;
                    result.Status = code;
                    if (code >= 300 && code < 400)
                    {
                        string location = res.Headers.Location?.ToString();
                        if (string.IsNullOrEmpty(location)) { result.Error = $"redirect {code} with no target"; return result; }
                        try { current = new Uri(uri, location).ToString(); }
                        catch { result.Error = "unfollowable redirect"; return result; }
                        continue;
                    }
                    if (code != 200) { result.Error = $"HTTP {code}"; return result; }

                    // A page is not a file: refused before its bytes are kept, whatever ffprobe would say later.
                    string type = res.Content.Headers.ContentType?.MediaType ?? "";
                    if (type.StartsWith("text/", StringComparison.OrdinalIgnoreCase)) { result.Error = "that link is a web page, not a video file"; return result; }

                    long declared = res.Content.Headers.ContentLength ?? -1;
                    if (declared > maxBytes) { result.Error = $"that video is over this server's {maxBytes / (1024 * 1024)} MB limit"; return result; }

                    try
                    {
                        using Stream body = await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                        using var file = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024);
                        var buffer = new byte[64 * 1024];
                        long written = 0;
                        while (true)
                        {
                            using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
                            stall.CancelAfter(TimeSpan.FromSeconds(60));
                            int n = await body.ReadAsync(buffer.AsMemory(0, buffer.Length), stall.Token).ConfigureAwait(false);
                            if (n <= 0) break;
                            written += n;
                            if (written > maxBytes) { result.Error = $"that video is over this server's {maxBytes / (1024 * 1024)} MB limit"; return result; }
                            await file.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
                            progress?.Invoke(written, declared);
                        }
                        result.Bytes = written;
                    }
                    catch (OperationCanceledException) { result.Error = "the download stalled or took too long"; return result; }
                    catch (Exception ex) { result.Error = "read failed: " + ex.GetBaseException().Message; return result; }

                    if (result.Bytes == 0) { result.Error = "that link returned an empty file"; return result; }
                    result.Ok = true;
                    return result;
                }
            }
            result.Error = $"too many redirects (over {cfg.Fetch.MaxRedirects})";
            return result;
        }

        internal static bool AllowedForTest(string url, MediaConfig cfg, out string why) => Allowed(url, cfg, out why);

        // An empty allow-list is not "no control" - the address guard still refuses every private range.
        private static bool Allowed(string url, MediaConfig cfg, out string why)
        {
            why = "";
            Uri uri;
            if (!Uri.TryCreate(url ?? "", UriKind.Absolute, out uri) || uri == null) { why = "unparseable url"; return false; }
            if (uri.Scheme != Uri.UriSchemeHttps) { why = "https only"; return false; }

            string[] allowed = cfg?.Fetch.SourceHostAllowList;
            if (allowed == null || allowed.Length == 0) return true;
            if (Chat.ChatImagePolicy.IsAllowedHost(uri.Host, allowed)) return true;

            why = $"host '{uri.Host}' is not in Media.json SourceHostAllowList";
            return false;
        }

        // Connects to an already-validated IP, so no second name lookup can move the target after the check.
        private static HttpClient BuildClient(List<IPAddress> validated, MediaConfig cfg)
        {
            var handler = new SocketsHttpHandler
            {
                AllowAutoRedirect       = false,   // every hop is judged by the policy above, never by HttpClient
                UseCookies              = false,
                UseProxy                = false,
                Credentials             = null,
                AutomaticDecompression  = DecompressionMethods.All,
                ConnectTimeout          = TimeSpan.FromSeconds(Math.Min(10, cfg.Fetch.TimeoutSeconds)),
                PooledConnectionLifetime = TimeSpan.FromSeconds(30),
            };

            handler.ConnectCallback = async (context, token) =>
            {
                Exception last = null;
                foreach (IPAddress ip in validated)
                {
                    // Re-checked at the moment of connecting, not just when it was resolved.
                    if (!KmhMediaGuard.IsPublicAddress(ip, out string why))
                    {
                        last = new IOException($"refused {ip}: {why}");
                        continue;
                    }
                    var socket = new Socket(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                    try
                    {
                        await socket.ConnectAsync(new IPEndPoint(ip, context.DnsEndPoint.Port), token).ConfigureAwait(false);
                        return new NetworkStream(socket, ownsSocket: true);
                    }
                    catch (Exception ex) { socket.Dispose(); last = ex; }
                }
                throw last ?? new IOException("no usable address");
            };

            return new HttpClient(handler, disposeHandler: true) { Timeout = TimeSpan.FromSeconds(cfg.Fetch.TimeoutSeconds) };
        }
    }
}
