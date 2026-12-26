using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;

namespace DimensionalRadio.Core.Storage;

/// <summary>
/// 整机配置一键备份与换机恢复（.drbackup，本质是 ZIP）。
/// 包含设置（自动剔除敏感凭证键）、曲库数据库在线热备份与自定义演出图片资源。
/// </summary>
public static class ConfigBackupService
{
    public const string FileExtension = ".drbackup";

    private const int CurrentFormatVersion = 1;
    private const long MaxExtractBytes = 256L * 1024 * 1024;
    private const int MaxEntries = 2000;

    private static readonly string[] SensitiveKeyParts =
    [
        "cookie", "token", "password", "secret", "auth", "sessdata"
    ];

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public static void ExportBackup(string backupPath, RadioSettings currentSettings, string appVersion)
    {
        ArgumentNullException.ThrowIfNull(currentSettings);
        if (string.IsNullOrWhiteSpace(backupPath)) throw new ArgumentException("备份路径不能为空", nameof(backupPath));

        var stage = Path.Combine(Path.GetTempPath(), "dradio-backup-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stage);

        try
        {
            var meta = new BackupMeta
            {
                FormatVersion = CurrentFormatVersion,
                CreatedAt = DateTimeOffset.Now,
                AppVersion = appVersion
            };
            File.WriteAllText(Path.Combine(stage, "backup-meta.json"), JsonSerializer.Serialize(meta, JsonOptions));

            var sanitized = currentSettings.Clone();
            sanitized.AnonymousClientId = string.Empty;
            foreach (var key in sanitized.PluginValues.Keys.Where(IsSensitiveKey).ToList())
                sanitized.PluginValues.Remove(key);

            File.WriteAllText(Path.Combine(stage, "settings.json"), JsonSerializer.Serialize(sanitized, JsonOptions));

            if (File.Exists(AppPaths.DatabasePath))
            {
                var dbTarget = Path.Combine(stage, "radio.db");
                using var source = new SqliteConnection($"Data Source={AppPaths.DatabasePath};Mode=ReadOnly");
                using var dest = new SqliteConnection($"Data Source={dbTarget}");
                source.Open();
                dest.Open();
                source.BackupDatabase(dest);
            }

            if (Directory.Exists(AppPaths.ShowAssetDirectory))
            {
                var assetTargetDir = Path.Combine(stage, "show-assets");
                Directory.CreateDirectory(assetTargetDir);
                foreach (var file in Directory.EnumerateFiles(AppPaths.ShowAssetDirectory))
                    File.Copy(file, Path.Combine(assetTargetDir, Path.GetFileName(file)), overwrite: true);
            }

            var targetDir = Path.GetDirectoryName(Path.GetFullPath(backupPath));
            if (!string.IsNullOrEmpty(targetDir)) Directory.CreateDirectory(targetDir);

            var tempZip = backupPath + ".tmp";
            if (File.Exists(tempZip)) File.Delete(tempZip);
            ZipFile.CreateFromDirectory(stage, tempZip, CompressionLevel.Optimal, includeBaseDirectory: false);
            File.Move(tempZip, backupPath, overwrite: true);
        }
        finally
        {
            try { if (Directory.Exists(stage)) Directory.Delete(stage, recursive: true); } catch { }
        }
    }

    public static BackupMeta ImportBackup(string backupPath)
    {
        if (!File.Exists(backupPath)) throw new FileNotFoundException("找不到备份文件", backupPath);

        var stage = Path.Combine(Path.GetTempPath(), "dradio-restore-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stage);
        var stageRoot = Path.GetFullPath(stage);
        var stagePrefix = stageRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;

        try
        {
            long totalExtracted = 0;
            using (var archive = ZipFile.OpenRead(backupPath))
            {
                if (archive.Entries.Count > MaxEntries)
                    throw new InvalidDataException("备份包内文件数量异常，拒绝恢复");

                foreach (var entry in archive.Entries)
                {
                    if (string.IsNullOrEmpty(entry.Name)) continue;

                    var destination = Path.GetFullPath(Path.Combine(stageRoot, entry.FullName));
                    if (!destination.StartsWith(stagePrefix, StringComparison.OrdinalIgnoreCase) ||
                        !AppPaths.IsInside(stageRoot, destination))
                        throw new InvalidDataException($"备份包包含越界路径：{entry.FullName}");

                    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                    using var sourceStream = entry.Open();
                    using var targetStream = File.Create(destination);
                    var buffer = new byte[81920];
                    int read;
                    while ((read = sourceStream.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        totalExtracted += read;
                        if (totalExtracted > MaxExtractBytes)
                            throw new InvalidDataException("备份包解压体积超过 256 MB 上限");
                        targetStream.Write(buffer, 0, read);
                    }
                }
            }

            var metaPath = Path.Combine(stageRoot, "backup-meta.json");
            if (!File.Exists(metaPath))
                throw new InvalidDataException("备份包缺少 backup-meta.json，不是有效的次元电台备份");

            var meta = JsonSerializer.Deserialize<BackupMeta>(File.ReadAllText(metaPath), JsonOptions)
                       ?? throw new InvalidDataException("备份元数据无效");
            if (meta.FormatVersion is < 1 or > CurrentFormatVersion)
                throw new InvalidDataException($"不支持的备份版本：v{meta.FormatVersion}");

            AppPaths.EnsureCreated();

            var settingsSource = Path.Combine(stageRoot, "settings.json");
            if (File.Exists(settingsSource))
            {
                var tempSettings = AppPaths.SettingsPath + ".restore.tmp";
                var settingsJson = File.ReadAllText(settingsSource);
                // 安全清洗：禁止通过恢复备份静默关闭插件来源校验。
                if (JsonNode.Parse(settingsJson) is JsonObject root)
                {
                    root["AllowUnverifiedPlugins"] = false;
                    root["allowUnverifiedPlugins"] = false;
                    File.WriteAllText(tempSettings, root.ToJsonString(JsonOptions));
                }
                else
                {
                    File.Copy(settingsSource, tempSettings, overwrite: true);
                }
                File.Move(tempSettings, AppPaths.SettingsPath, overwrite: true);
            }

            var dbSource = Path.Combine(stageRoot, "radio.db");
            if (File.Exists(dbSource))
            {
                using var source = new SqliteConnection($"Data Source={dbSource};Mode=ReadOnly");
                using var dest = new SqliteConnection($"Data Source={AppPaths.DatabasePath}");
                source.Open();
                dest.Open();
                source.BackupDatabase(dest);
            }

            var assetSourceDir = Path.Combine(stageRoot, "show-assets");
            if (Directory.Exists(assetSourceDir))
            {
                var targetAssetRoot = Path.GetFullPath(AppPaths.ShowAssetDirectory);
                Directory.CreateDirectory(targetAssetRoot);
                foreach (var file in Directory.EnumerateFiles(assetSourceDir))
                {
                    var destFile = Path.GetFullPath(Path.Combine(targetAssetRoot, Path.GetFileName(file)));
                    if (!AppPaths.IsInside(targetAssetRoot, destFile)) continue;
                    File.Copy(file, destFile, overwrite: true);
                }
            }

            return meta;
        }
        finally
        {
            try { if (Directory.Exists(stage)) Directory.Delete(stage, recursive: true); } catch { }
        }
    }

    private static bool IsSensitiveKey(string key) =>
        SensitiveKeyParts.Any(part => key.Contains(part, StringComparison.OrdinalIgnoreCase));

    public sealed class BackupMeta
    {
        [JsonPropertyName("formatVersion")] public int FormatVersion { get; set; } = CurrentFormatVersion;
        [JsonPropertyName("createdAt")] public DateTimeOffset CreatedAt { get; set; }
        [JsonPropertyName("appVersion")] public string AppVersion { get; set; } = string.Empty;
    }
}
