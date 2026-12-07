// SPDX-License-Identifier: GPL-3.0-only
// Copyright (C) 2026 blackhker and contributors

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace TuneRelay
{
    internal sealed class AvailableUpdate
    {
        internal string Version, DownloadUrl, Digest, FileName;
        internal long Size;
    }

    internal sealed class Updates : IDisposable
    {
        internal const string Repository = "BLACKHKER/TuneRelay";
        internal const long MaxSize = 256 * 1024 * 1024;
        private readonly HttpClient client;
        private DateTimeOffset apiRetryAt = DateTimeOffset.MinValue;

        internal Updates(HttpMessageHandler handler = null)
        {
            ServicePointManager.SecurityProtocol = SecurityProtocolType.SystemDefault;
            client = handler == null ? new HttpClient() : new HttpClient(handler);
            client.Timeout = TimeSpan.FromSeconds(20);
            client.MaxResponseContentBufferSize = 1024 * 1024;
            client.DefaultRequestHeaders.UserAgent.ParseAdd("TuneRelay/" + Release.Version);
            client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
            client.DefaultRequestHeaders.Add("X-GitHub-Api-Version", "2022-11-28");
        }

        internal async Task<AvailableUpdate> Check(CancellationToken cancel)
        {
            // Release assets use GitHub's download hosting rather than the REST API quota.
            using (var manifest = await client.GetAsync("https://github.com/" + Repository +
                        "/releases/latest/download/update.json", cancel).ConfigureAwait(false)) {
                if (manifest.IsSuccessStatusCode) return await ParseResponse(manifest).ConfigureAwait(false);
                if (manifest.StatusCode != HttpStatusCode.NotFound)
                    throw new IOException("更新清单返回 HTTP " + (int)manifest.StatusCode + "，请稍后重试。");
            }
            // Older releases may not have a manifest. Respect the API reset time on fallback.
            if (DateTimeOffset.UtcNow < apiRetryAt) throw RateLimitError();
            using (var response = await client.GetAsync("https://api.github.com/repos/" + Repository +
                                                        "/releases/latest", cancel).ConfigureAwait(false))
            {
                if (response.StatusCode == HttpStatusCode.NotFound) return null;
                if ((int)response.StatusCode == 429 || ((int)response.StatusCode == 403 &&
                    (response.Headers.RetryAfter != null || (response.Headers.Contains("X-RateLimit-Remaining") &&
                    response.Headers.GetValues("X-RateLimit-Remaining").Contains("0")))))
                {
                    apiRetryAt = DateTimeOffset.UtcNow.AddMinutes(1);
                    if (response.Headers.Contains("X-RateLimit-Reset")) {
                        long seconds;
                        if (Int64.TryParse(response.Headers.GetValues("X-RateLimit-Reset").FirstOrDefault(), out seconds)) {
                            try {
                                var reset = DateTimeOffset.FromUnixTimeSeconds(seconds).AddSeconds(1);
                                if (reset > apiRetryAt) apiRetryAt = reset;
                            } catch (ArgumentOutOfRangeException) { }
                        }
                    }
                    var retry = response.Headers.RetryAfter;
                    if (retry != null) {
                        var until = retry.Date ?? DateTimeOffset.UtcNow.Add(retry.Delta ?? TimeSpan.Zero);
                        if (until > apiRetryAt) apiRetryAt = until;
                    }
                    throw RateLimitError();
                }
                if (!response.IsSuccessStatusCode)
                    throw new IOException("GitHub 返回 HTTP " + (int)response.StatusCode + "，请稍后重试。");
                return await ParseResponse(response).ConfigureAwait(false);
            }
        }

        private IOException RateLimitError()
        {
            return new IOException("GitHub API 已限流，请于 " + apiRetryAt.ToLocalTime().ToString("HH:mm:ss") + " 后重试。");
        }
        private static async Task<AvailableUpdate> ParseResponse(HttpResponseMessage response)
        {
            if (response.RequestMessage.RequestUri.Scheme != Uri.UriSchemeHttps)
                throw new IOException("更新信息下载连接不安全。");
            try {
                return Parse(await response.Content.ReadAsStringAsync().ConfigureAwait(false), Release.Version);
            } catch (ArgumentException ex) {
                throw new IOException("GitHub 返回的更新信息无法解析。", ex);
            } catch (InvalidOperationException ex) {
                throw new IOException("GitHub 返回的更新信息无法解析。", ex);
            }
        }

        internal static string Explain(Exception error)
        {
            if (error is IOException) return error.Message;
            if (error is OperationCanceledException) return "连接 GitHub 超时，请检查网络或系统代理后重试。";
            for (Exception item = error; item != null; item = item.InnerException) {
                var argument = item as ArgumentException;
                if (argument != null && argument.ParamName == "sslProtocolType")
                    return "应用的 TLS 设置不兼容，请安装修复后的 TuneRelay。";
                var web = item as WebException;
                if (web != null) {
                    if (web.Status == WebExceptionStatus.TrustFailure || web.Status == WebExceptionStatus.SecureChannelFailure)
                        return "无法建立 GitHub 安全连接，请检查系统时间和代理证书。";
                    if (web.Status == WebExceptionStatus.ProxyNameResolutionFailure)
                        return "无法解析系统代理地址，请检查代理设置。";
                }
                var socket = item as SocketException;
                if (socket != null) {
                    if (socket.SocketErrorCode == SocketError.AccessDenied)
                        return "Windows 阻止了更新连接，请检查应用的网络权限或代理设置。";
                    if (socket.SocketErrorCode == SocketError.HostNotFound || socket.SocketErrorCode == SocketError.TryAgain)
                        return "无法解析 GitHub 地址，请检查 DNS 或系统代理。";
                    if (socket.SocketErrorCode == SocketError.ConnectionRefused)
                        return "更新连接被拒绝，请检查系统代理是否正在运行。";
                }
            }
            return error is HttpRequestException ? "无法连接 GitHub，请检查网络或系统代理后重试。" : error.Message;
        }

        internal static AvailableUpdate Parse(string json, string current)
        {
            var release = new JavaScriptSerializer().Deserialize<ReleaseInfo>(json);
            if (release == null) throw new IOException("无法读取更新信息。");
            if (release.draft || release.prerelease) return null;
            string tag = release.tag_name ?? "";
            string number = tag.StartsWith("v", StringComparison.OrdinalIgnoreCase) ? tag.Substring(1) : tag;
            Version latest;
            if (!Regex.IsMatch(number, @"^\d+\.\d+\.\d+$") || !Version.TryParse(number, out latest))
                throw new IOException("发布版本号格式不正确。");
            if (latest <= new Version(current)) return null;
            string stem = "TuneRelay-Setup-" + number + "-x64";
            var assets = release.assets ?? new List<Asset>();
            // Prefer the interactive EXE wizard; standalone MSI releases can also update.
            Asset asset = new[] { stem + ".exe", stem + ".msi" }
                .Select(candidate => assets.FirstOrDefault(a => a != null && a.name == candidate && a.state == "uploaded"))
                .FirstOrDefault(a => a != null);
            if (asset == null) {
                bool portableOnly = assets.Any(a => a != null && a.state == "uploaded" &&
                    (a.name ?? "").EndsWith(".zip", StringComparison.OrdinalIgnoreCase));
                throw new IOException("发现新版本 " + number + "，但发布信息中缺少匹配的安装包。" +
                    (portableOnly ? "便携 ZIP 不用于自动安装。" : "") +
                    "需要 " + stem + ".exe 或 " + stem + ".msi；请确认附件名称、标签版本及 update.json 一致，或前往发布页手动下载。");
            }
            string name = asset.name;
            string expected = "https://github.com/" + Repository + "/releases/download/" + tag + "/" + name;
            if (!String.Equals(asset.browser_download_url, expected, StringComparison.Ordinal))
                throw new IOException("安装包下载地址不属于官方发布仓库。");
            if (asset.size <= 0 || asset.size > MaxSize ||
                !Regex.IsMatch(asset.digest ?? "", @"^sha256:[0-9a-fA-F]{64}$"))
                throw new IOException("安装包缺少有效的大小或 SHA-256 校验信息。");
            return new AvailableUpdate { Version=number, DownloadUrl=expected, FileName=name,
                                         Size=asset.size, Digest=asset.digest.Substring(7) };
        }

        internal async Task<string> Download(AvailableUpdate update, string directory,
                                             IProgress<int> progress, CancellationToken cancel)
        {
            // A unique directory prevents one download from replacing another installer in use.
            string work = Path.Combine(directory, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(work);
            string partial = Path.Combine(work, "download.partial");
            string installer = Path.Combine(work, update.FileName);
            try
            {
                using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel))
                {
                    timeout.CancelAfter(TimeSpan.FromMinutes(5));
                    using (var response = await client.GetAsync(update.DownloadUrl,
                               HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false))
                    using (timeout.Token.Register(() => response.Dispose()))
                    {
                        response.EnsureSuccessStatusCode();
                        if (response.RequestMessage.RequestUri.Scheme != Uri.UriSchemeHttps)
                            throw new IOException("安装包下载连接不安全。");
                        long? length = response.Content.Headers.ContentLength;
                        if (length.HasValue && length.Value != update.Size)
                            throw new IOException("安装包大小与发布信息不一致。");
                        using (var input = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                        using (var output = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                        using (var sha = SHA256.Create())
                        {
                            byte[] buffer = new byte[65536];
                            long total = 0;
                            int count, previous = -1;
                            while ((count = await input.ReadAsync(buffer, 0, buffer.Length, timeout.Token).ConfigureAwait(false)) > 0)
                            {
                                total += count;
                                if (total > update.Size || total > MaxSize) throw new IOException("安装包超过预期大小。");
                                await output.WriteAsync(buffer, 0, count, timeout.Token).ConfigureAwait(false);
                                sha.TransformBlock(buffer, 0, count, buffer, 0);
                                int percent = (int)(total * 100 / update.Size);
                                if (percent != previous) { progress?.Report(percent); previous = percent; }
                            }
                            timeout.Token.ThrowIfCancellationRequested();
                            sha.TransformFinalBlock(new byte[0], 0, 0);
                            string digest = BitConverter.ToString(sha.Hash).Replace("-", "");
                            if (total != update.Size || !String.Equals(digest, update.Digest, StringComparison.OrdinalIgnoreCase))
                                throw new IOException("安装包校验失败，请重新下载。");
                        }
                    }
                }
                cancel.ThrowIfCancellationRequested();
                File.Move(partial, installer);
                return installer;
            }
            catch
            {
                try { Directory.Delete(work, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                throw;
            }
        }

        internal static ProcessStartInfo InstallerCommand(string installer)
        {
            if (String.Equals(Path.GetExtension(installer), ".msi", StringComparison.OrdinalIgnoreCase))
                return new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "msiexec.exe"),
                    "/i \"" + installer + "\"") { UseShellExecute=true, WorkingDirectory=Path.GetDirectoryName(installer) };
            return new ProcessStartInfo(installer) { UseShellExecute=true, WorkingDirectory=Path.GetDirectoryName(installer) };
        }

        public void Dispose() { client.Dispose(); }

        public sealed class ReleaseInfo
        {
            public string tag_name { get; set; }
            public bool draft { get; set; }
            public bool prerelease { get; set; }
            public List<Asset> assets { get; set; }
        }
        public sealed class Asset
        {
            public string name { get; set; }
            public string state { get; set; }
            public string browser_download_url { get; set; }
            public string digest { get; set; }
            public long size { get; set; }
        }
    }
}
