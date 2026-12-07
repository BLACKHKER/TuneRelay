using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace PodRelay
{
    internal sealed class AvailableUpdate
    {
        internal string Version, DownloadUrl, Digest, FileName;
        internal long Size;
    }

    internal sealed class Updates : IDisposable
    {
        internal const string Repository = "BLACKHKER/PodRelay";
        internal const long MaxSize = 256 * 1024 * 1024;
        private readonly HttpClient client;

        internal Updates(HttpMessageHandler handler = null)
        {
            ServicePointManager.SecurityProtocol = SecurityProtocolType.SystemDefault;
            client = handler == null ? new HttpClient() : new HttpClient(handler);
            client.Timeout = TimeSpan.FromSeconds(20);
            client.MaxResponseContentBufferSize = 1024 * 1024;
            client.DefaultRequestHeaders.UserAgent.ParseAdd("PodRelay/" + Release.Version);
            client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
            client.DefaultRequestHeaders.Add("X-GitHub-Api-Version", "2022-11-28");
        }

        internal async Task<AvailableUpdate> Check(CancellationToken cancel)
        {
            using (var response = await client.GetAsync("https://api.github.com/repos/" + Repository +
                                                        "/releases/latest", cancel).ConfigureAwait(false))
            {
                if (response.StatusCode == HttpStatusCode.NotFound) return null;
                if ((int)response.StatusCode == 403 || (int)response.StatusCode == 429)
                    throw new IOException("检查更新过于频繁或 GitHub 暂时不可用，请稍后重试。");
                response.EnsureSuccessStatusCode();
                return Parse(await response.Content.ReadAsStringAsync().ConfigureAwait(false), Release.Version);
            }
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
            string name = "PodRelay-Setup-" + number + "-x64.exe";
            Asset asset = (release.assets ?? new List<Asset>()).FirstOrDefault(a => a.name == name && a.state == "uploaded");
            if (asset == null) throw new IOException("新版本尚未上传安装包，请稍后重试。");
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
