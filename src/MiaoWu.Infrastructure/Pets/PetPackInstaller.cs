using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MiaoWu.Core.Updates;
using MiaoWu.Infrastructure.Json;
using MiaoWu.Infrastructure.Providers;

namespace MiaoWu.Infrastructure.Pets
{
    /// <summary>
    /// 拉索引的结果；失败时 <see cref="Packs"/> 为空。<see cref="Message"/> 只用于日志与
    /// 命令行诊断，设置页只在成功时显示。
    /// </summary>
    public sealed class PetPackFetchResult
    {
        public bool Succeeded { get; set; }

        public string Message { get; set; }

        public IList<PetPackInfo> Packs { get; set; }

        /// <summary>true 表示这次用的是上次缓存的索引（网络不可达）。</summary>
        public bool FromCache { get; set; }

        public static PetPackFetchResult Failure(string message)
        {
            return new PetPackFetchResult
            {
                Succeeded = false,
                Message = message,
                Packs = new List<PetPackInfo>()
            };
        }
    }

    /// <summary>单个动作包的安装结果。</summary>
    public sealed class PetPackInstallResult
    {
        public bool Succeeded { get; set; }

        public string Message { get; set; }

        /// <summary>装好之后的包目录；失败时为 null。</summary>
        public string Directory { get; set; }

        public static PetPackInstallResult Failure(string message)
        {
            return new PetPackInstallResult { Succeeded = false, Message = message };
        }
    }

    /// <summary>
    /// 远程动作包的下载与落地：索引和包体都从网上取，校验字节数与 SHA-256 之后
    /// 解到 <c>用户目录\.miaowu\pets\{id}</c>，再交给 <see cref="PetAssetLoader"/> 并进 manifest。
    ///
    /// 安装是「先解到暂存目录、验过 pack.json 再整体换名」：中途失败最多留下一个
    /// <c>.staging-*</c> 目录，不会让桌宠读到半个包。程序目录在安装后不可写，
    /// 所以包只能落在用户目录里。
    /// </summary>
    public sealed class PetPackInstaller
    {
        private const int BufferSize = 81920;
        private const int IndexMaxBytes = 512 * 1024;
        private const int DownloadTimeoutSeconds = 600;

        private readonly Func<HttpTransport> _transport;
        private readonly string _petsDirectory;
        private readonly string _cacheDirectory;
        private readonly Action<string> _log;
        private readonly string _domesticBase;

        public PetPackInstaller(
            Func<HttpTransport> transport,
            string petsDirectory,
            string cacheDirectory,
            Action<string> log = null,
            string domesticBase = null)
        {
            _transport = transport ?? throw new ArgumentNullException(nameof(transport));
            if (string.IsNullOrWhiteSpace(petsDirectory))
            {
                throw new ArgumentException("动作包目录不能为空。", nameof(petsDirectory));
            }

            _petsDirectory = petsDirectory;
            _cacheDirectory = cacheDirectory ?? Path.Combine(petsDirectory, ".cache");
            _log = log;
            _domesticBase = ReleaseSources.DomesticBase(domesticBase);
        }

        public string PetsDirectory
        {
            get { return _petsDirectory; }
        }

        /// <summary>已装动作包的根目录；路径不存在时返回 null。</summary>
        public string InstalledDirectory(string packId)
        {
            if (!PetPackCatalog.IsSafeId(packId))
            {
                return null;
            }

            string path = Path.Combine(_petsDirectory, packId);
            return Directory.Exists(path) ? path : null;
        }

        public bool IsInstalled(string packId)
        {
            return InstalledDirectory(packId) != null;
        }

        /// <summary>已装动作包的目录名；顺序不保证，调用方按需排序。</summary>
        public IList<string> InstalledIds()
        {
            var ids = new List<string>();
            try
            {
                if (!Directory.Exists(_petsDirectory))
                {
                    return ids;
                }

                foreach (string path in Directory.GetDirectories(_petsDirectory))
                {
                    string name = Path.GetFileName(path);
                    if (PetPackCatalog.IsSafeId(name))
                    {
                        ids.Add(name);
                    }
                }
            }
            catch (Exception exception)
            {
                Log("枚举动作包目录失败：" + exception.Message);
            }

            return ids;
        }

        /// <summary>删掉一个已装动作包；没装也算成功（幂等）。</summary>
        public bool Remove(string packId)
        {
            string directory = InstalledDirectory(packId);
            if (directory == null)
            {
                return true;
            }

            try
            {
                Directory.Delete(directory, true);
                Log("动作包已删除：" + packId);
                return true;
            }
            catch (Exception exception)
            {
                Log("删除动作包失败：" + packId + "，" + exception.Message);
                return false;
            }
        }

        /// <summary>清理上次安装中断留下的暂存目录。</summary>
        public void CleanStaging()
        {
            try
            {
                if (!Directory.Exists(_petsDirectory))
                {
                    return;
                }

                foreach (string path in Directory.GetDirectories(_petsDirectory, ".staging-*"))
                {
                    Directory.Delete(path, true);
                }
            }
            catch (Exception exception)
            {
                Log("清理动作包暂存目录失败：" + exception.Message);
            }
        }

        /// <summary>
        /// 拉索引：按候选地址依次尝试（GitHub 两次、国内镜像两次）。全部失败时回退到上次缓存的
        /// 索引（标记 <see cref="PetPackFetchResult.FromCache"/>），这样离线也能在设置页看到已装包、
        /// 删包，不会因为断网整块空掉。
        /// </summary>
        public Task<PetPackFetchResult> FetchCatalogAsync(
            string indexUrl,
            CancellationToken cancellationToken)
        {
            return FetchCatalogAsync(
                indexUrl == null ? null : new[] { indexUrl },
                cancellationToken);
        }

        /// <summary>
        /// 拉索引的候选版本：按顺序逐个地址、每个地址最多两次；任何一个成功就返回。
        /// </summary>
        public async Task<PetPackFetchResult> FetchCatalogAsync(
            IList<string> indexUrls,
            CancellationToken cancellationToken)
        {
            if (indexUrls == null || indexUrls.Count == 0)
            {
                Log("动作包索引地址为空");
                return ReadCachedCatalog("没有配置动作包索引地址");
            }

            if (_transport() == null)
            {
                return ReadCachedCatalog("网络服务尚未就绪");
            }

            string lastReason = null;
            foreach (string indexUrl in indexUrls)
            {
                Uri uri;
                if (!Uri.TryCreate((indexUrl ?? string.Empty).Trim(), UriKind.Absolute, out uri)
                    || !PetPackCatalog.IsAllowedSource(uri))
                {
                    Log("动作包索引地址不合法：" + (indexUrl ?? string.Empty));
                    lastReason = "动作包地址必须是以 https 开头的地址。";
                    continue;
                }

                for (int attempt = 0; attempt < ReleaseSources.AttemptsPerSource; attempt++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    PetPackFetchResult result = await FetchCatalogOnceAsync(uri, cancellationToken)
                        .ConfigureAwait(false);
                    if (result.Succeeded)
                    {
                        return result;
                    }

                    lastReason = result.Message;
                }
            }

            return ReadCachedCatalog(lastReason ?? "读取动作包索引失败");
        }

        /// <summary>单个地址拉一次索引；失败只返回原因，不碰缓存。</summary>
        private async Task<PetPackFetchResult> FetchCatalogOnceAsync(
            Uri uri,
            CancellationToken cancellationToken)
        {
            HttpTransport transport = _transport();
            if (transport == null)
            {
                return PetPackFetchResult.Failure("网络服务尚未就绪。");
            }

            string body;
            try
            {
                using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                {
                    timeout.CancelAfter(TimeSpan.FromSeconds(30));
                    using (var request = new HttpRequestMessage(HttpMethod.Get, uri))
                    using (HttpResponseMessage response = await transport
                        .SendAsync(request, timeout.Token)
                        .ConfigureAwait(false))
                    {
                        if (!response.IsSuccessStatusCode)
                        {
                            return PetPackFetchResult.Failure(
                                "读取动作包索引失败（HTTP " + (int)response.StatusCode + "）");
                        }

                        using (Stream stream = await response.Content
                            .ReadAsStreamAsync()
                            .ConfigureAwait(false))
                        using (var reader = new StreamReader(stream, Encoding.UTF8, true))
                        {
                            var buffer = new char[8192];
                            var text = new StringBuilder();
                            while (text.Length < IndexMaxBytes)
                            {
                                int read = await reader
                                    .ReadAsync(buffer, 0, buffer.Length)
                                    .ConfigureAwait(false);
                                if (read <= 0)
                                {
                                    break;
                                }

                                text.Append(buffer, 0, read);
                            }

                            body = text.ToString();
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                return PetPackFetchResult.Failure("读取动作包索引失败：" + exception.Message);
            }

            IList<PetPackInfo> packs = PetPackCatalog.Parse(body);
            if (packs.Count == 0)
            {
                return PetPackFetchResult.Failure("动作包索引里没有可用的包");
            }

            TryWriteCache(body);
            return new PetPackFetchResult
            {
                Succeeded = true,
                Packs = packs,
                Message = "已读取 " + packs.Count + " 个动作包。"
            };
        }

        /// <summary>
        /// 网络失败时回退到上次缓存的索引。设置页不显示“读取失败”这类提示，
        /// 失败原因只写日志；返回的 Message 仅供命令行诊断使用。
        /// </summary>
        private PetPackFetchResult ReadCachedCatalog(string reason)
        {
            Log(reason);
            string path = Path.Combine(_cacheDirectory, "index.json");
            try
            {
                if (File.Exists(path))
                {
                    IList<PetPackInfo> cached = PetPackCatalog.Parse(File.ReadAllText(path));
                    if (cached.Count > 0)
                    {
                        return new PetPackFetchResult
                        {
                            Succeeded = true,
                            FromCache = true,
                            Packs = cached,
                            Message = reason + "，显示上次的列表。"
                        };
                    }
                }
            }
            catch (Exception exception)
            {
                Log("读取动作包索引缓存失败：" + exception.Message);
            }

            return PetPackFetchResult.Failure(reason);
        }

        private void TryWriteCache(string body)
        {
            try
            {
                Directory.CreateDirectory(_cacheDirectory);
                string path = Path.Combine(_cacheDirectory, "index.json");
                string temp = path + ".tmp";
                File.WriteAllText(temp, body, new UTF8Encoding(false));
                if (File.Exists(path))
                {
                    File.Delete(path);
                }

                File.Move(temp, path);
            }
            catch (Exception exception)
            {
                Log("写入动作包索引缓存失败：" + exception.Message);
            }
        }

        /// <summary>下载并安装一个动作包：先原地址（GitHub）两次，再国内镜像两次。</summary>
        public async Task<PetPackInstallResult> InstallAsync(
            PetPackInfo pack,
            IProgress<double> progress,
            CancellationToken cancellationToken)
        {
            if (pack == null || !PetPackCatalog.IsSafeId(pack.Id))
            {
                return PetPackInstallResult.Failure("动作包标识不合法。");
            }

            if (string.IsNullOrWhiteSpace(pack.Sha256))
            {
                return PetPackInstallResult.Failure("索引里没有这个包的校验值，已拒绝下载。");
            }

            if (_transport() == null)
            {
                return PetPackInstallResult.Failure("网络服务尚未就绪。");
            }

            IList<string> urls = ReleaseSources.Candidates(pack.Url, _domesticBase);
            if (urls.Count == 0)
            {
                return PetPackInstallResult.Failure("动作包地址为空。");
            }

            PetPackInstallResult last = null;
            foreach (string url in urls)
            {
                Uri uri;
                if (!Uri.TryCreate((url ?? string.Empty).Trim(), UriKind.Absolute, out uri)
                    || !PetPackCatalog.IsAllowedSource(uri))
                {
                    last = PetPackInstallResult.Failure("动作包地址不是 HTTPS，已拒绝下载。");
                    continue;
                }

                for (int attempt = 0; attempt < ReleaseSources.AttemptsPerSource; attempt++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    PetPackInstallResult result = await DownloadAndInstallOnceAsync(
                        pack,
                        uri,
                        progress,
                        cancellationToken).ConfigureAwait(false);
                    if (result.Succeeded)
                    {
                        return result;
                    }

                    last = result;
                }
            }

            return last ?? PetPackInstallResult.Failure("下载动作包失败。");
        }

        /// <summary>从一个地址下载一次并安装；失败只清掉临时文件，不留下半个包。</summary>
        private async Task<PetPackInstallResult> DownloadAndInstallOnceAsync(
            PetPackInfo pack,
            Uri uri,
            IProgress<double> progress,
            CancellationToken cancellationToken)
        {
            HttpTransport transport = _transport();
            if (transport == null)
            {
                return PetPackInstallResult.Failure("网络服务尚未就绪。");
            }

            string archivePath;
            try
            {
                Directory.CreateDirectory(_cacheDirectory);
                archivePath = Path.Combine(_cacheDirectory, SafeArchiveName(pack));
                if (File.Exists(archivePath))
                {
                    File.Delete(archivePath);
                }
            }
            catch (Exception exception)
            {
                return PetPackInstallResult.Failure("无法准备动作包缓存目录：" + exception.Message);
            }

            string tempPath = archivePath + ".download";
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(DownloadTimeoutSeconds));
                try
                {
                    using (var request = new HttpRequestMessage(HttpMethod.Get, uri))
                    using (HttpResponseMessage response = await transport
                        .SendAsync(request, timeout.Token)
                        .ConfigureAwait(false))
                    {
                        if (!response.IsSuccessStatusCode)
                        {
                            return PetPackInstallResult.Failure(
                                "下载动作包失败（HTTP " + (int)response.StatusCode + "）。");
                        }

                        long total = response.Content.Headers.ContentLength ?? pack.Bytes;
                        long written = 0;
                        using (Stream source = await response.Content
                            .ReadAsStreamAsync()
                            .ConfigureAwait(false))
                        using (var target = new FileStream(
                            tempPath, FileMode.Create, FileAccess.Write, FileShare.None, BufferSize, true))
                        {
                            var buffer = new byte[BufferSize];
                            while (true)
                            {
                                int read = await source
                                    .ReadAsync(buffer, 0, buffer.Length, timeout.Token)
                                    .ConfigureAwait(false);
                                if (read <= 0)
                                {
                                    break;
                                }

                                await target.WriteAsync(buffer, 0, read, timeout.Token)
                                    .ConfigureAwait(false);
                                written += read;
                                if (progress != null && total > 0)
                                {
                                    progress.Report(Math.Min(1d, (double)written / total));
                                }
                            }
                        }

                        if (written == 0)
                        {
                            TryDelete(tempPath);
                            return PetPackInstallResult.Failure("下载到的动作包是空文件。");
                        }

                        if (File.Exists(archivePath))
                        {
                            File.Delete(archivePath);
                        }

                        File.Move(tempPath, archivePath);
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    TryDelete(tempPath);
                    throw;
                }
                catch (OperationCanceledException)
                {
                    TryDelete(tempPath);
                    return PetPackInstallResult.Failure("下载动作包超时，请稍后重试。");
                }
                catch (TimeoutException)
                {
                    TryDelete(tempPath);
                    return PetPackInstallResult.Failure("下载动作包超时，请稍后重试。");
                }
                catch (Exception exception)
                {
                    TryDelete(tempPath);
                    return PetPackInstallResult.Failure("下载动作包失败：" + exception.Message);
                }
            }

            progress?.Report(1d);
            return InstallArchive(archivePath, pack);
        }

        /// <summary>
        /// 安装一个本地压缩包。先校验字节数与 SHA-256，再解到暂存目录、确认
        /// <c>pack.json</c> 的 id 与包一致，最后整体换名到 <c>pets\{id}</c>。
        /// </summary>
        public PetPackInstallResult InstallArchive(string archivePath, PetPackInfo pack)
        {
            if (pack == null || !PetPackCatalog.IsSafeId(pack.Id))
            {
                return PetPackInstallResult.Failure("动作包标识不合法。");
            }

            if (!File.Exists(archivePath))
            {
                return PetPackInstallResult.Failure("动作包文件不存在。");
            }

            try
            {
                var info = new FileInfo(archivePath);
                if (pack.Bytes > 0 && info.Length != pack.Bytes)
                {
                    return PetPackInstallResult.Failure(
                        "动作包不完整：应有 " + pack.Bytes + " 字节，实际 " + info.Length + " 字节。");
                }

                if (!string.IsNullOrWhiteSpace(pack.Sha256))
                {
                    string actual = ComputeSha256(archivePath);
                    if (!string.Equals(actual, pack.Sha256, StringComparison.OrdinalIgnoreCase))
                    {
                        return PetPackInstallResult.Failure("动作包校验失败（SHA-256 不匹配），已丢弃。");
                    }
                }

                Directory.CreateDirectory(_petsDirectory);
                string staging = Path.Combine(_petsDirectory, ".staging-" + pack.Id);
                if (Directory.Exists(staging))
                {
                    Directory.Delete(staging, true);
                }

                Directory.CreateDirectory(staging);
                ExtractSafely(archivePath, staging);

                string packManifest = Path.Combine(staging, PetAssetLoader.PackFileName);
                if (!File.Exists(packManifest))
                {
                    Directory.Delete(staging, true);
                    return PetPackInstallResult.Failure("动作包里没有 pack.json。");
                }

                string declaredId = ReadId(packManifest);
                if (!string.Equals(declaredId, pack.Id, StringComparison.OrdinalIgnoreCase))
                {
                    Directory.Delete(staging, true);
                    return PetPackInstallResult.Failure(
                        "动作包标识不一致：索引是 " + pack.Id + "，包里是 " + declaredId + "。");
                }

                string final = Path.Combine(_petsDirectory, pack.Id);
                if (Directory.Exists(final))
                {
                    Directory.Delete(final, true);
                }

                Directory.Move(staging, final);
                Log("动作包已安装：" + pack.Id + "（v" + pack.Version + "，"
                    + info.Length + " 字节）");
                return new PetPackInstallResult
                {
                    Succeeded = true,
                    Directory = final,
                    Message = "已安装 " + pack.Title + "。"
                };
            }
            catch (Exception exception)
            {
                return PetPackInstallResult.Failure("安装动作包失败：" + exception.Message);
            }
        }

        /// <summary>
        /// 解压并逐个条目校验落点：拒绝根路径、盘符与 <c>..</c>，任何越界条目整包放弃。
        /// </summary>
        private static void ExtractSafely(string archivePath, string targetDirectory)
        {
            string root = Path.GetFullPath(targetDirectory)
                .TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;

            using (ZipArchive archive = ZipFile.OpenRead(archivePath))
            {
                foreach (ZipArchiveEntry entry in archive.Entries)
                {
                    if (string.IsNullOrEmpty(entry.Name) && entry.FullName.EndsWith("/", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    string destination = Path.GetFullPath(Path.Combine(root, entry.FullName));
                    if (!destination.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidDataException("动作包里的条目越界：" + entry.FullName);
                    }

                    string parent = Path.GetDirectoryName(destination);
                    if (!string.IsNullOrEmpty(parent))
                    {
                        Directory.CreateDirectory(parent);
                    }

                    entry.ExtractToFile(destination, true);
                }
            }
        }

        private static string ReadId(string packManifestPath)
        {
            JsonValue root = JsonParser.Parse(File.ReadAllText(packManifestPath));
            JsonValue id = root == null ? null : root.Get("id");
            return id == null ? null : id.AsString();
        }

        private static string SafeArchiveName(PetPackInfo pack)
        {
            string name = pack.FileName;
            if (string.IsNullOrWhiteSpace(name))
            {
                name = pack.Id + ".zip";
            }

            name = Path.GetFileName(name);
            if (string.IsNullOrWhiteSpace(name) || !name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                name = pack.Id + ".zip";
            }

            return name;
        }

        private static string ComputeSha256(string path)
        {
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize))
            using (SHA256 sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(stream);
                var text = new StringBuilder(hash.Length * 2);
                foreach (byte b in hash)
                {
                    text.Append(b.ToString("x2"));
                }

                return text.ToString();
            }
        }

        private static void TryDelete(string path)
        {
            try
            {
                if (!string.IsNullOrEmpty(path) && File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch (Exception)
            {
            }
        }

        private void Log(string message)
        {
            Action<string> log = _log;
            if (log != null)
            {
                log(message);
            }
        }
    }
}
