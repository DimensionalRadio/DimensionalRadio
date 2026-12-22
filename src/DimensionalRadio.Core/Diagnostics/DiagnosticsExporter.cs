using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;

namespace DimensionalRadio.Core.Diagnostics;

/// <summary>
/// 一键诊断包：把环境信息、日志、最近崩溃转储、插件目录清单和调用方给的状态摘要打成一个 zip。
/// 不打 settings.json，里面可能有插件凭证和账号信息。
/// </summary>
public static class DiagnosticsExporter
{
    private const long MaxLogBytes = 40L * 1024 * 1024;
    private const long MaxDumpBytes = 120L * 1024 * 1024;
    private const int KeepBundles = 5;

    public static string Export(string appVersion, IEnumerable<string> summaryLines)
    {
        Directory.CreateDirectory(AppPaths.DiagnosticsDirectory);
        var path = NewBundlePath();

        using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create))
        {
            AddText(zip, "info.txt", BuildInfo(appVersion, summaryLines));
            AddDirectory(zip, "logs", AppPaths.LogDirectory, MaxLogBytes, "*.log");
            AddDumps(zip);
            AddPluginList(zip);
        }

        PruneOldBundles();
        return path;
    }

    private static string NewBundlePath()
    {
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        var path = Path.Combine(AppPaths.DiagnosticsDirectory, $"DimensionalRadio-diagnostics-{stamp}.zip");
        if (!File.Exists(path)) return path;

        for (var i = 2; ; i++)
        {
            path = Path.Combine(AppPaths.DiagnosticsDirectory, $"DimensionalRadio-diagnostics-{stamp}-{i}.zip");
            if (!File.Exists(path)) return path;
        }
    }

    private static string BuildInfo(string appVersion, IEnumerable<string> summaryLines)
    {
        var text = new StringBuilder();
        text.AppendLine($"导出时间：{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}");
        text.AppendLine($"程序版本：{appVersion}");
        text.AppendLine($"系统：{RuntimeInformation.OSDescription}");
        text.AppendLine($"架构：{RuntimeInformation.ProcessArchitecture} / {RuntimeInformation.OSArchitecture}");
        text.AppendLine($"运行时：{RuntimeInformation.FrameworkDescription}");
        text.AppendLine($"语言：{System.Globalization.CultureInfo.CurrentUICulture.Name}");
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var rootDisplay = !string.IsNullOrEmpty(userProfile) &&
                          AppPaths.Root.StartsWith(userProfile, StringComparison.OrdinalIgnoreCase)
            ? "%USERPROFILE%" + AppPaths.Root[userProfile.Length..]
            : AppPaths.Root;
        text.AppendLine($"数据目录：{rootDisplay}");
        text.AppendLine();

        foreach (var line in summaryLines)
            text.AppendLine(line);

        return text.ToString();
    }

    private static void AddText(ZipArchive zip, string entryName, string text)
    {
        var entry = zip.CreateEntry(entryName, CompressionLevel.Optimal);
        using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
        writer.Write(text);
    }

    private static void AddDirectory(ZipArchive zip, string entryPrefix, string directory, long maxTotalBytes, string pattern)
    {
        if (!Directory.Exists(directory)) return;

        long total = 0;
        foreach (var file in new DirectoryInfo(directory).EnumerateFiles(pattern)
                     .OrderByDescending(item => item.LastWriteTimeUtc))
        {
            if (total + file.Length > maxTotalBytes) continue;
            if (AddFile(zip, $"{entryPrefix}/{file.Name}", file.FullName))
                total += file.Length;
        }
    }

    private static void AddDumps(ZipArchive zip)
    {
        var directory = AppPaths.CrashDirectory;
        if (!Directory.Exists(directory)) return;

        long total = 0;
        var summaries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // minidump 体积大，只带最新的两份，且总量别太离谱。
        foreach (var dump in new DirectoryInfo(directory).EnumerateFiles("crash-*.dmp")
                     .OrderByDescending(item => item.LastWriteTimeUtc).Take(2))
        {
            if (total + dump.Length > MaxDumpBytes) continue;
            if (!AddFile(zip, $"dumps/{dump.Name}", dump.FullName)) continue;
            total += dump.Length;

            var summary = Path.ChangeExtension(dump.FullName, ".txt");
            if (File.Exists(summary))
            {
                AddFile(zip, $"dumps/{Path.GetFileName(summary)}", summary);
                summaries.Add(Path.GetFileName(summary));
            }
        }

        // 文字摘要很小，最近几份都带上，哪怕对应转储已经被轮换掉了。
        foreach (var summary in new DirectoryInfo(directory).EnumerateFiles("crash-*.txt")
                     .OrderByDescending(item => item.LastWriteTimeUtc).Take(5))
        {
            if (summaries.Contains(summary.Name)) continue;
            AddFile(zip, $"dumps/{summary.Name}", summary.FullName);
        }
    }

    private static void AddPluginList(ZipArchive zip)
    {
        var directory = AppPaths.PluginDirectory;
        var text = new StringBuilder();

        if (Directory.Exists(directory))
        {
            foreach (var file in new DirectoryInfo(directory).EnumerateFiles().OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase))
                text.AppendLine($"{file.Name}\t{file.Length}\t{file.LastWriteTime:yyyy-MM-dd HH:mm:ss}");
        }

        AddText(zip, "plugins.txt", text.ToString());
    }

    private static bool AddFile(ZipArchive zip, string entryName, string sourcePath)
    {
        try
        {
            var entry = zip.CreateEntry(entryName, CompressionLevel.Fastest);
            using var input = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var output = entry.Open();
            input.CopyTo(output);
            return true;
        }
        catch (Exception exception)
        {
            RadioLog.Warn($"诊断包跳过文件 {entryName}：{exception.Message}");
            return false;
        }
    }

    private static void PruneOldBundles()
    {
        try
        {
            foreach (var old in new DirectoryInfo(AppPaths.DiagnosticsDirectory)
                         .EnumerateFiles("DimensionalRadio-diagnostics-*.zip")
                         .OrderByDescending(item => item.LastWriteTimeUtc)
                         .Skip(KeepBundles))
                old.Delete();
        }
        catch (Exception exception)
        {
            RadioLog.Warn($"清理旧诊断包失败：{exception.Message}");
        }
    }
}