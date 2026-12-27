using System.IO.Compression;
using System.Security.Cryptography;

namespace DimensionalRadio.Core.Plugins;

/// <summary>下载或校验失败。消息直接给用户看。</summary>
public sealed class PluginInstallException(string message) : Exception(message);

/// <summary>
/// 插件包下载。
///
/// 清单里必须带 SHA-256，没有就不下 —— 宁可装不上，也不能装一个没核对过的包。
/// 下载完先算 SHA-256 再落盘，对不上直接丢弃，不覆盖任何已有文件。
/// </summary>
public sealed class PluginInstaller
{
    private const long MaxBytes = 80 * 1024 * 1024;
    private static readonly HttpClient Http = CreateClient();

    /// <summary>
    /// 下载安装包，边下边算 SHA-256，校验过了把 zip 留在临时目录并返回路径。
    /// 用完由调用方删。样式包要自己走解压流程，所以单独留这一步。
    /// </summary>
    public async Task<string> DownloadArchiveAsync(PluginEntry entry,
        IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        if (!entry.CanDownload) throw new PluginInstallException("这个插件没有提供安装包");
        if (string.IsNullOrWhiteSpace(entry.Sha256)) throw new PluginInstallException("清单里没有安装包的 SHA-256，拒绝安装");

        var archivePath = Path.Combine(Path.GetTempPath(), $"{SanitizeId(entry.Id)}-{Guid.NewGuid():N}.zip");

        try
        {
            // 边下边算 SHA-256、边报进度，别等整包读进内存 —— 几十 MB 的包要有可见进度。
            string actual;
            try
            {
                using var response = await Http.GetAsync(entry.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                if (!response.IsSuccessStatusCode)
                    throw new PluginInstallException($"下载失败：HTTP {(int)response.StatusCode} {response.ReasonPhrase}");

                if (response.Content.Headers.ContentLength is > MaxBytes)
                    throw new PluginInstallException($"安装包超过 {MaxBytes / 1024 / 1024} MB，拒绝下载");

                await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
                await using var file = File.Create(archivePath);

                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buffer = new byte[81920];
                long total = 0;
                int read;

                while ((read = await stream.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    total += read;
                    if (total > MaxBytes) throw new PluginInstallException($"安装包超过 {MaxBytes / 1024 / 1024} MB，拒绝下载");

                    hash.AppendData(buffer, 0, read);
                    await file.WriteAsync(buffer.AsMemory(0, read), cancellationToken);

                    if (response.Content.Headers.ContentLength is > 0)
                        progress?.Report((double)total / response.Content.Headers.ContentLength.Value * 0.9);
                }

                actual = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
            }
            catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new PluginInstallException("下载超时");
            }
            catch (HttpRequestException exception)
            {
                throw new PluginInstallException($"连不上下载地址：{exception.Message}");
            }

            if (!string.Equals(actual, entry.Sha256.Trim(), StringComparison.OrdinalIgnoreCase))
                throw new PluginInstallException("核验错误，请重新下载");

            return archivePath;
        }
        catch
        {
            // 下到一半失败、或者校验没过，临时文件别留在盘上。
            if (File.Exists(archivePath)) File.Delete(archivePath);
            throw;
        }
    }

    /// <summary>
    /// 安装插件：下载包 → 校验 SHA-256 → 解压到指定目录。
    /// 包是 zip，里面是插件 DLL、依赖和 deps.json。
    ///
    /// 先整包解到临时目录、逐项对清单核 SHA-256，全过了才往插件目录搬，
    /// 并且内容已经一致的文件直接跳过。原因是插件目录里有一批跟别的插件共享、
    /// 程序运行中就被锁住的依赖（Microsoft.Windows.SDK.NET 这种），
    /// 硬覆盖会在中途抛 IO 异常，留下半新半旧的目录，下次启动 SHA-256 对不上直接被拒。
    /// </summary>
    public async Task InstallAsync(PluginEntry entry, string targetDirectory,
        IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        var archivePath = await DownloadArchiveAsync(entry, progress, cancellationToken);

        var staging = Path.Combine(Path.GetTempPath(), $"dradio-install-{Guid.NewGuid():N}");

        try
        {
            Directory.CreateDirectory(targetDirectory);
            Directory.CreateDirectory(staging);

            var root = Path.GetFullPath(targetDirectory);
            var stageRoot = Path.GetFullPath(staging);
            var stagePrefix = Path.GetFullPath(stageRoot + Path.DirectorySeparatorChar);
            var targetPrefix = Path.GetFullPath(root + Path.DirectorySeparatorChar);

            // 每一项：解到哪、搬到哪、目标是否已经一模一样。
            var plan = new List<(string Source, string Destination, bool Skip)>();

            try
            {
                using var archive = ZipFile.OpenRead(archivePath);

                long totalExtracted = 0;

                foreach (var item in archive.Entries)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (string.IsNullOrEmpty(item.Name)) continue;

                    var staged = Path.GetFullPath(Path.Combine(staging, item.FullName));
                    if (!staged.StartsWith(stagePrefix, StringComparison.OrdinalIgnoreCase) ||
                        !AppPaths.IsInside(stageRoot, staged))
                        throw new PluginInstallException($"安装包里有越界路径：{item.FullName}");

                    // 先查白名单与解压上限，再落盘，避免夹带文件或炸弹包写满磁盘。
                    var expected = ExpectedSha256(entry, item.FullName);
                    if (expected is null && !IsDepsJson(entry, item.FullName))
                        throw new PluginInstallException($"安装包里有未登记的文件「{item.FullName}」，拒绝安装");

                    Directory.CreateDirectory(Path.GetDirectoryName(staged)!);
                    ExtractEntryWithLimit(item, staged, ref totalExtracted, 256L * 1024 * 1024);

                    var sourceHash = Sha256OfFile(staged);
                    if (expected is not null && !string.Equals(expected, sourceHash, StringComparison.OrdinalIgnoreCase))
                        throw new PluginInstallException($"「{item.FullName}」和清单登记的对不上，这个包不能装");

                    var target = Path.GetFullPath(Path.Combine(targetDirectory, item.FullName));
                    if (!target.StartsWith(targetPrefix, StringComparison.OrdinalIgnoreCase) ||
                        !AppPaths.IsInside(root, target))
                        throw new PluginInstallException($"安装包里有越界路径：{item.FullName}");

                    plan.Add((staged, target, File.Exists(target) && Sha256OfFile(target) == sourceHash));
                }
            }
            catch (InvalidDataException exception)
            {
                throw new PluginInstallException($"安装包不是有效的 zip：{exception.Message}");
            }

            // 刚卸完上下文的文件句柄是 GC 异步放开的，个别慢半拍的等一轮就好；
            // 还占着就给旧文件改名腾位：加载中的程序集不锁改名，挪到旁边登记待删，
            // 原路径空出来照样写新文件，重启后待删清单把旧文件清掉。
            var shelved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var item in plan)
            {
                if (item.Skip) continue;

                Directory.CreateDirectory(Path.GetDirectoryName(item.Destination)!);

                for (var attempt = 0; ; attempt++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    try
                    {
                        File.Copy(item.Source, item.Destination, overwrite: true);
                        break;
                    }
                    catch (Exception exception) when (attempt < 4 && exception is IOException or UnauthorizedAccessException)
                    {
                        await Task.Delay(200, cancellationToken);
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                    {
                        if (shelved.Add(item.Destination) && TryShelveLockedFile(item.Destination))
                        {
                            continue;
                        }

                        throw new PluginInstallException($"{Path.GetFileName(item.Destination)} 正被程序占用，退出程序后再装");
                    }
                }
            }

            progress?.Report(1);
            RadioLog.Info($"插件「{entry.Name}」安装完成 → {targetDirectory}");
        }
        finally
        {
            if (File.Exists(archivePath)) File.Delete(archivePath);

            try
            {
                if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                RadioLog.Warn($"临时目录没删干净：{staging}");
            }
        }
    }

    /// <summary>
    /// 卸载：删掉插件本体、它的依赖和 deps.json。
    /// 返回 false 表示有文件正在被占用删不掉 —— 那种情况调用方会改记待删，下次启动补删。
    /// </summary>
    public bool Uninstall(PluginEntry entry, string targetDirectory)
    {
        var allDeleted = true;

        var root = Path.GetFullPath(targetDirectory);

        foreach (var file in FilesOf(entry))
        {
            var fullPath = Path.GetFullPath(Path.Combine(root, file));
            if (!AppPaths.IsInside(root, fullPath)) continue;
            allDeleted &= DeleteFile(fullPath);
        }

        if (!string.IsNullOrWhiteSpace(entry.File))
        {
            var depsJson = Path.GetFullPath(Path.Combine(root,
                entry.File.Replace(".dll", ".deps.json", StringComparison.OrdinalIgnoreCase)));
            if (AppPaths.IsInside(root, depsJson)) allDeleted &= DeleteFile(depsJson);
        }

        return allDeleted;
    }

    /// <summary>整目录卸载，样式包这种一装一整个目录的用它。</summary>
    public bool UninstallDirectory(string directory)
    {
        if (!Directory.Exists(directory)) return true;

        var clean = true;

        foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
        {
            clean &= DeleteFile(file);
        }

        if (!clean) return false;

        try
        {
            Directory.Delete(directory, recursive: true);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            RadioLog.Warn($"目录没删干净，稍后补删：{directory}");
            return false;
        }
    }

    /// <summary>装回来之后把之前记的待删路径划掉，不然下次启动会删掉刚装好的文件。</summary>
    public void ClearPending(PluginEntry entry, string targetDirectory)
    {
        var path = AppPaths.PendingDeletePath;
        if (!File.Exists(path)) return;

        var root = Path.GetFullPath(targetDirectory);
        var files = FilesOf(entry)
            .Select(file => Path.GetFullPath(Path.Combine(root, file)))
            .Where(full => AppPaths.IsInside(root, full))
            .ToList();

        if (!string.IsNullOrWhiteSpace(entry.File))
        {
            var depsJson = Path.GetFullPath(Path.Combine(root,
                entry.File.Replace(".dll", ".deps.json", StringComparison.OrdinalIgnoreCase)));
            if (AppPaths.IsInside(root, depsJson)) files.Add(depsJson);
        }

        try
        {
            var remaining = File.ReadAllLines(path)
                .Where(line => !files.Contains(line, StringComparer.OrdinalIgnoreCase))
                .ToArray();

            if (remaining.Length == 0) File.Delete(path);
            else File.WriteAllLines(path, remaining);
        }
        catch (IOException exception)
        {
            RadioLog.Warn("更新待删清单失败", exception);
        }
    }

    /// <summary>把删不掉的文件记进待删清单，等下次启动补删。</summary>
    public void MarkForDelete(PluginEntry entry, string targetDirectory)
    {
        var root = Path.GetFullPath(targetDirectory);
        var paths = FilesOf(entry)
            .Select(file => Path.GetFullPath(Path.Combine(root, file)))
            .Where(full => AppPaths.IsInside(root, full))
            .ToList();

        if (!string.IsNullOrWhiteSpace(entry.File))
        {
            var depsJson = Path.GetFullPath(Path.Combine(root,
                entry.File.Replace(".dll", ".deps.json", StringComparison.OrdinalIgnoreCase)));
            if (AppPaths.IsInside(root, depsJson)) paths.Add(depsJson);
        }

        MarkForDelete(paths);
    }

    /// <summary>记一批删不掉的路径，下次启动补删。</summary>
    public void MarkForDelete(IEnumerable<string> paths)
    {
        try
        {
            File.AppendAllLines(AppPaths.PendingDeletePath, paths.Where(File.Exists));
        }
        catch (IOException exception)
        {
            RadioLog.Warn("写待删清单失败", exception);
        }
    }

    /// <summary>
    /// 被锁的旧文件改名挪到旁边，登记进待删清单。
    /// 名字不用 .dll 结尾，插件目录扫描不会把它当成插件候选。
    /// </summary>
    private bool TryShelveLockedFile(string path)
    {
        if (!File.Exists(path)) return false;

        var shelved = $"{path}.pending-{DateTime.Now:HHmmssfff}";

        try
        {
            File.Move(path, shelved);
            MarkForDelete([shelved]);
            RadioLog.Info($"旧文件改名腾位，待下次启动删除：{Path.GetFileName(shelved)}");
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            RadioLog.Warn($"旧文件改名失败：{path}", exception);
            return false;
        }
    }

    /// <summary>清单里登记了 SHA-256 的文件才有期望值；deps.json 这种不登记，返回 null 表示不用核。</summary>
    private static string? ExpectedSha256(PluginEntry entry, string name)
    {
        if (string.Equals(entry.File, name, StringComparison.OrdinalIgnoreCase))
            return entry.FileSha256?.Trim();

        if (entry.Deps is null) return null;

        foreach (var dep in entry.Deps)
        {
            if (string.Equals(dep.File, name, StringComparison.OrdinalIgnoreCase)) return dep.Sha256?.Trim();
        }

        return null;
    }

    /// <summary>跟着插件本体走的 deps.json：清单不登记它，但包里允许出现。</summary>
    private static bool IsDepsJson(PluginEntry entry, string name) =>
        !string.IsNullOrEmpty(entry.File) &&
        string.Equals(name, entry.File.Replace(".dll", ".deps.json", StringComparison.OrdinalIgnoreCase),
            StringComparison.OrdinalIgnoreCase);

    private static void ExtractEntryWithLimit(
        ZipArchiveEntry entry,
        string destination,
        ref long totalExtracted,
        long maxTotalBytes)
    {
        if (entry.Length > maxTotalBytes || totalExtracted + Math.Max(0, entry.Length) > maxTotalBytes)
            throw new PluginInstallException("安装包解压后体积异常，拒绝安装");

        using var source = entry.Open();
        using var target = File.Create(destination);
        var buffer = new byte[81920];
        int read;
        while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
        {
            totalExtracted += read;
            if (totalExtracted > maxTotalBytes)
                throw new PluginInstallException("安装包解压后体积异常，拒绝安装");

            target.Write(buffer, 0, read);
        }
    }

    private static string Sha256OfFile(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    private static bool DeleteFile(string path)
    {        if (!File.Exists(path)) return true;

        try
        {
            File.Delete(path);
            RadioLog.Info($"卸载删除：{Path.GetFileName(path)}");
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            RadioLog.Warn($"文件被占用，稍后补删：{path}");
            return false;
        }
    }

    private static IEnumerable<string> FilesOf(PluginEntry entry)
    {
        if (entry.HasFile) yield return entry.File!;

        if (entry.Deps is not null)
        {
            foreach (var dep in entry.Deps) yield return dep.File;
        }
    }

    private static string SanitizeId(string id)
    {
        var safe = new string(id.Where(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.').ToArray());
        return string.IsNullOrWhiteSpace(safe) ? "plugin" : safe;
    }

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("DimensionalRadio/0.2");
        return client;
    }
}
