using System.IO.Compression;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DshControl;

public sealed class ConfigExportOptions
{
    /// <summary>Include profiles\&lt;profile&gt;\node_modules so plugins can be restored offline.</summary>
    public bool IncludePlugins { get; set; } = true;

    /// <summary>Include the controller's dsh-control.json in the package.</summary>
    public bool IncludeControllerConfig { get; set; } = true;
}

public sealed class ConfigExportResult
{
    public required string Path { get; init; }

    public required long Bytes { get; init; }

    public required int FileCount { get; init; }

    public required bool IncludesPlugins { get; init; }

    public required bool IncludesControllerConfig { get; init; }

    public required string Profile { get; init; }

    public List<string> Warnings { get; init; } = new();
}

public sealed class ConfigImportPlan
{
    public required string ArchivePath { get; init; }

    public required string Profile { get; init; }

    public required bool IncludesPlugins { get; init; }

    public required bool IncludesControllerConfig { get; init; }

    public required string Layout { get; init; }

    /// <summary>DSH home the package will target; null when the package has no controller config.</summary>
    public string? DshHome { get; init; }

    public string? ExportedAt { get; init; }

    public string? DshVersion { get; init; }

    public int PluginCount { get; init; }

    public int FileCount { get; init; }

    public int EntryCount { get; init; }

    public long UncompressedBytes { get; init; }
}

public sealed class ConfigImportResult
{
    public required string ArchivePath { get; init; }

    public required string Profile { get; init; }

    public required string DshHome { get; init; }

    public required bool RestoredPlugins { get; init; }

    public required bool ControllerConfigApplied { get; init; }

    public required string? BackupPath { get; init; }

    public required int FilesRestored { get; init; }

    public List<string> Warnings { get; init; } = new();
}

/// <summary>
/// Exports and imports the DSH configuration as a portable .zip package.
/// Only configuration files are handled; sessions, attachments and secret files
/// (.env, .credentials.yaml, openai-gateway/api-key) are never exported or imported.
/// </summary>
public static class ConfigTransfer
{
    private const int MaxEntries = 250_000;
    private const long MaxUncompressedBytes = 8L * 1024 * 1024 * 1024;

    private static readonly string[] ProfileConfigFiles =
    {
        "package.json",
        "cordis.yml",
        "cordis.patch.yml",
        "pnpm-workspace.yaml",
        "pnpm-lock.yaml",
    };

    private static readonly string[] PluginConfigFiles =
    {
        "dsh-pet/main-config.jsonc",
        "our-free-model/settings.json",
        "dsh-windows-mcp.settings.json",
        "dsh-windows-mcp.versions.json",
        "storages/ssh_ops_settings.json",
        "storages/workspace.json",
    };

    private static readonly string[] PluginConfigDirectories =
    {
        "dsh-ssh-workspace",
    };

    private static readonly HashSet<string> IgnoredProfileFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "composed-config.yml",
        "dump-config.stderr.log",
    };

    private static readonly HashSet<string> SensitiveDshHomePaths = new(StringComparer.OrdinalIgnoreCase)
    {
        ".env",
        ".credentials.yaml",
        "openai-gateway/api-key",
    };

    private static readonly HashSet<string> KnownTopLevelDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        "profile",
        "home",
        "plugin-configs",
        "secrets",
    };

    private static readonly JsonSerializerOptions ManifestJsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private static readonly UTF8Encoding Utf8NoBom = new(false);

    /// <summary>Returns the DSH home directory used by the given controller configuration.</summary>
    public static string GetDshHome(DshConfig config)
    {
        string configured = (config.DshHome ?? "").Trim();
        if (configured.Length > 0)
        {
            return Path.GetFullPath(configured);
        }

        string? env = Environment.GetEnvironmentVariable("DSH_HOME");
        if (!string.IsNullOrWhiteSpace(env))
        {
            return Path.GetFullPath(env.Trim());
        }

        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dsh");
    }

    /// <summary>Best-effort profile name from DshArgs (--profile &lt;name&gt;, --profile=&lt;name&gt;, or the first positional argument).</summary>
    public static string GetProfileName(DshConfig config)
    {
        List<string> args = config.DshArgs ?? new List<string>();
        for (int i = 0; i < args.Count; i++)
        {
            string arg = args[i] ?? "";
            if (arg.Equals("--profile", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Count)
            {
                return SanitizeProfile(args[i + 1]);
            }
            if (arg.StartsWith("--profile=", StringComparison.OrdinalIgnoreCase))
            {
                return SanitizeProfile(arg["--profile=".Length..]);
            }
        }

        string? first = args.FirstOrDefault(a => !string.IsNullOrWhiteSpace(a) && !a.TrimStart().StartsWith("-", StringComparison.Ordinal));
        return SanitizeProfile(first ?? "web");
    }

    public static string GetBackupDirectory()
    {
        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DshControl",
            "backups");
    }

    public static ConfigExportResult Export(
        DshConfig config,
        string controllerConfigPath,
        string zipPath,
        ConfigExportOptions options,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        return ExportCore(
            config,
            controllerConfigPath,
            zipPath,
            options,
            requireProfileDirectory: true,
            progress,
            cancellationToken);
    }

    /// <summary>Reads the package metadata without modifying any files.</summary>
    public static ConfigImportPlan Inspect(string archivePath, string fallbackProfile = "web")
    {
        string fullPath = Path.GetFullPath(archivePath);
        using ZipArchive archive = OpenArchive(fullPath);
        ArchiveAnalysis analysis = AnalyzeArchive(archive, fallbackProfile, readControllerConfig: true);
        return analysis.ToPlan(fullPath);
    }

    /// <summary>
    /// Imports a configuration package. The current configuration is backed up to
    /// <paramref name="backupDirectory"/> before any file is overwritten.
    /// </summary>
    public static ConfigImportResult Import(
        DshConfig currentConfig,
        string controllerConfigPath,
        string archivePath,
        string backupDirectory,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        string fullPath = Path.GetFullPath(archivePath);
        using ZipArchive archive = OpenArchive(fullPath);

        progress?.Report("正在校验配置包…");
        ArchiveAnalysis analysis = AnalyzeArchive(archive, GetProfileName(currentConfig), readControllerConfig: true);
        List<string> warnings = new();

        DshConfig targetConfig = analysis.ImportedController ?? CloneConfig(currentConfig);
        string targetHome = GetDshHome(targetConfig);
        string profile = analysis.Profile;
        string targetProfileDir = Path.Combine(targetHome, "profiles", profile);

        if (analysis.ImportedController is null && !string.Equals(profile, GetProfileName(currentConfig), StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException(
                $"配置包的 profile 为 \"{profile}\"，与当前控制器使用的 profile \"{GetProfileName(currentConfig)}\" 不一致。" +
                "请先调整 dsh-control.json 的 DshArgs，或使用包含控制器配置的配置包。");
        }

        if (analysis.ImportedController is not null)
        {
            string configuredProfile = GetProfileName(analysis.ImportedController);
            if (!string.Equals(configuredProfile, profile, StringComparison.OrdinalIgnoreCase))
            {
                warnings.Add($"控制器配置使用的 profile 为 \"{configuredProfile}\"，与配置包中的 profile \"{profile}\" 不一致。");
            }
        }

        if (!analysis.IncludesPlugins)
        {
            warnings.Add("配置包不含插件文件（node_modules），已安装的插件目录保持不变；如插件清单有变化，请在导入后重新安装插件。");
        }

        // Back up before changing anything on disk. A fresh machine without a profile
        // directory is fine: the backup then contains only the controller config.
        string? backupPath = null;
        if (!string.IsNullOrWhiteSpace(backupDirectory))
        {
            progress?.Report("正在备份当前配置…");
            Directory.CreateDirectory(backupDirectory);
            backupPath = MakeUniquePath(Path.Combine(backupDirectory, $"pre-import-{DateTime.Now:yyyyMMdd-HHmmss}.zip"));
            ExportCore(
                currentConfig,
                controllerConfigPath,
                backupPath,
                new ConfigExportOptions { IncludePlugins = false, IncludeControllerConfig = true },
                requireProfileDirectory: false,
                progress: null,
                cancellationToken: CancellationToken.None);
        }

        Directory.CreateDirectory(targetHome);
        string stagingRoot = Path.Combine(targetHome, ".dshcontrol-import-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stagingRoot);
        string stagingProfile = Path.Combine(stagingRoot, "profile");
        string stagingHome = Path.Combine(stagingRoot, "home");
        string stagingPluginConfigs = Path.Combine(stagingRoot, "plugin-configs");

        try
        {
            // 1. Extract into a staging directory first, so path/zip errors do not touch live files.
            int totalFiles = analysis.Entries.Count(e => !e.IsDirectory);
            int extractedFiles = 0;
            int processedEntries = 0;
            foreach (PlannedEntry item in analysis.Entries)
            {
                if ((processedEntries & 0x3F) == 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }
                processedEntries++;

                string dest = item.Kind switch
                {
                    EntryKind.Profile => SafeCombine(stagingProfile, item.RelativePath),
                    EntryKind.HomeSettings => SafeCombine(stagingHome, "settings.yaml"),
                    EntryKind.PluginConfig => SafeCombine(stagingPluginConfigs, item.RelativePath),
                    _ => throw new InvalidOperationException("未知的配置项类型。"),
                };

                if (item.IsDirectory)
                {
                    Directory.CreateDirectory(dest);
                }
                else
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                    item.Entry.ExtractToFile(dest, overwrite: true);
                    extractedFiles++;
                }

                if (totalFiles > 0 && (processedEntries % 500 == 0 || extractedFiles == totalFiles))
                {
                    progress?.Report($"正在解压：{extractedFiles} / {totalFiles} 个文件…");
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report("正在应用配置…");

            // 2. Apply the profile configuration and installed plugins.
            bool restoredPlugins = false;
            if (Directory.Exists(stagingProfile))
            {
                Directory.CreateDirectory(targetProfileDir);
                CopyDirectory(stagingProfile, targetProfileDir, path => !IsTopLevelNodeModules(path));

                string stagedNodeModules = Path.Combine(stagingProfile, "node_modules");
                if (Directory.Exists(stagedNodeModules))
                {
                    string targetNodeModules = Path.Combine(targetProfileDir, "node_modules");
                    string oldNodeModules = targetNodeModules + ".dshcontrol-old-" + Guid.NewGuid().ToString("N")[..8];
                    bool movedOld = false;
                    try
                    {
                        if (Directory.Exists(targetNodeModules))
                        {
                            Directory.Move(targetNodeModules, oldNodeModules);
                            movedOld = true;
                        }
                        Directory.Move(stagedNodeModules, targetNodeModules);
                        restoredPlugins = true;
                    }
                    catch
                    {
                        if (movedOld && !Directory.Exists(targetNodeModules) && Directory.Exists(oldNodeModules))
                        {
                            try
                            {
                                Directory.Move(oldNodeModules, targetNodeModules);
                            }
                            catch
                            {
                                // Best effort; the original error is more important.
                            }
                        }
                        throw;
                    }

                    if (movedOld)
                    {
                        progress?.Report("正在清理旧插件文件…");
                        try
                        {
                            Directory.Delete(oldNodeModules, recursive: true);
                        }
                        catch (Exception ex)
                        {
                            warnings.Add($"旧插件目录未能删除，可稍后手动清理：{oldNodeModules}（{ex.Message}）");
                        }
                    }
                }
            }

            // 3. Global settings and plugin-owned configuration files.
            string stagedSettings = Path.Combine(stagingHome, "settings.yaml");
            if (File.Exists(stagedSettings))
            {
                File.Copy(stagedSettings, Path.Combine(targetHome, "settings.yaml"), overwrite: true);
            }

            if (Directory.Exists(stagingPluginConfigs))
            {
                CopyDirectory(stagingPluginConfigs, targetHome, _ => true);
            }

            // 4. Apply the controller configuration last, once all DSH files are in place.
            bool controllerApplied = false;
            if (analysis.ImportedController is not null)
            {
                currentConfig.CopyFrom(analysis.ImportedController);
                currentConfig.Save(controllerConfigPath);
                controllerApplied = true;
            }

            progress?.Report("导入完成。");
            return new ConfigImportResult
            {
                ArchivePath = fullPath,
                Profile = profile,
                DshHome = targetHome,
                RestoredPlugins = restoredPlugins,
                ControllerConfigApplied = controllerApplied,
                BackupPath = backupPath,
                FilesRestored = extractedFiles,
                Warnings = warnings,
            };
        }
        finally
        {
            TryDeleteDirectory(stagingRoot);
        }
    }

    private static ConfigExportResult ExportCore(
        DshConfig config,
        string controllerConfigPath,
        string zipPath,
        ConfigExportOptions options,
        bool requireProfileDirectory,
        IProgress<string>? progress,
        CancellationToken cancellationToken)
    {
        string fullZipPath = Path.GetFullPath(zipPath);
        string? directory = Path.GetDirectoryName(fullZipPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        string dshHome = GetDshHome(config);
        string profile = GetProfileName(config);
        string profileDir = Path.Combine(dshHome, "profiles", profile);
        bool profileExists = Directory.Exists(profileDir);
        if (!profileExists && requireProfileDirectory)
        {
            throw new DirectoryNotFoundException(
                $"未找到 DSH profile 配置目录：{profileDir}。请确认 DSH 已初始化，并检查 dsh-control.json 的 DshArgs 与 DshHome。");
        }

        progress?.Report("正在扫描配置…");
        List<string> warnings = new();
        List<ZipItem> items = new();

        if (profileExists)
        {
            foreach (string file in ProfileConfigFiles)
            {
                string source = Path.Combine(profileDir, file);
                if (File.Exists(source))
                {
                    items.Add(new ZipItem(source, $"profile/{profile}/{file}", Large: false));
                }
            }
        }

        string nodeModulesDir = Path.Combine(profileDir, "node_modules");
        bool includesPlugins = options.IncludePlugins && Directory.Exists(nodeModulesDir);
        if (includesPlugins)
        {
            foreach (string file in EnumerateFilesSafely(nodeModulesDir))
            {
                string relative = Path.GetRelativePath(nodeModulesDir, file).Replace('\\', '/');
                items.Add(new ZipItem(file, $"profile/{profile}/node_modules/{relative}", Large: true));
            }
        }
        else if (options.IncludePlugins)
        {
            warnings.Add($"未找到已安装插件目录（{nodeModulesDir}），配置包仅包含配置文件。");
        }

        string settingsPath = Path.Combine(dshHome, "settings.yaml");
        if (File.Exists(settingsPath))
        {
            items.Add(new ZipItem(settingsPath, "home/settings.yaml", Large: false));
        }

        foreach (string relative in PluginConfigFiles)
        {
            string source = Path.Combine(dshHome, relative.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(source))
            {
                items.Add(new ZipItem(source, "plugin-configs/" + relative, Large: false));
            }
        }

        string storagesDir = Path.Combine(dshHome, "storages");
        if (Directory.Exists(storagesDir))
        {
            foreach (string file in Directory.EnumerateFiles(storagesDir, "cua_permissions_*.json", SearchOption.TopDirectoryOnly))
            {
                items.Add(new ZipItem(file, "plugin-configs/storages/" + Path.GetFileName(file), Large: false));
            }
        }

        List<EmptyDirectoryItem> emptyDirectories = new();
        foreach (string relativeDir in PluginConfigDirectories)
        {
            string sourceDir = Path.Combine(dshHome, relativeDir);
            if (!Directory.Exists(sourceDir))
            {
                continue;
            }

            bool any = false;
            foreach (string file in EnumerateFilesSafely(sourceDir))
            {
                any = true;
                string relative = Path.GetRelativePath(sourceDir, file).Replace('\\', '/');
                items.Add(new ZipItem(file, $"plugin-configs/{relativeDir}/{relative}", Large: false));
            }
            if (!any)
            {
                emptyDirectories.Add(new EmptyDirectoryItem($"plugin-configs/{relativeDir}"));
            }
        }

        bool includesController = options.IncludeControllerConfig && File.Exists(controllerConfigPath);
        if (options.IncludeControllerConfig && !includesController)
        {
            warnings.Add($"未找到控制器配置文件：{controllerConfigPath}");
        }

        List<PluginManifestEntry> plugins = profileExists ? ReadPlugins(profileDir) : new List<PluginManifestEntry>();
        ConfigManifest manifest = new()
        {
            FormatVersion = 1,
            Generator = "DshControl",
            ExportedAt = DateTimeOffset.Now,
            Profile = profile,
            DshVersion = TryGetDshVersion(config),
            IncludesPlugins = includesPlugins,
            IncludesControllerConfig = includesController,
            FileCount = items.Count + (includesController ? 1 : 0) + 2,
            PluginCount = plugins.Count(p => p.Source == "dependency"),
            Plugins = plugins,
        };

        string tempPath = fullZipPath + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            using (var fileStream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            using (var archive = new ZipArchive(fileStream, ZipArchiveMode.Create))
            {
                AddTextEntry(archive, "manifest.json", JsonSerializer.Serialize(manifest, ManifestJsonOptions));
                AddTextEntry(archive, "README.txt", BuildReadme(profile, includesPlugins, includesController));

                int written = 0;
                int total = items.Count + (includesController ? 1 : 0);
                if (includesController)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    archive.CreateEntryFromFile(controllerConfigPath, "dsh-control.json", CompressionLevel.Optimal);
                    written++;
                    ReportExportProgress(progress, written, total);
                }

                foreach (ZipItem item in items)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    archive.CreateEntryFromFile(
                        item.SourcePath,
                        item.EntryName,
                        item.Large ? CompressionLevel.Fastest : CompressionLevel.Optimal);
                    written++;
                    ReportExportProgress(progress, written, total);
                }

                foreach (EmptyDirectoryItem item in emptyDirectories)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    ZipArchiveEntry entry = archive.CreateEntry(item.EntryName.TrimEnd('/') + "/");
                    entry.LastWriteTime = DateTimeOffset.Now;
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(tempPath, fullZipPath, overwrite: true);
            progress?.Report("导出完成。");

            return new ConfigExportResult
            {
                Path = fullZipPath,
                Bytes = new FileInfo(fullZipPath).Length,
                FileCount = manifest.FileCount,
                IncludesPlugins = includesPlugins,
                IncludesControllerConfig = includesController,
                Profile = profile,
                Warnings = warnings,
            };
        }
        catch
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch
            {
                // Preserve the original exception.
            }
            throw;
        }
    }

    private static void ReportExportProgress(IProgress<string>? progress, int written, int total)
    {
        if (total > 0 && (written % 500 == 0 || written == total))
        {
            progress?.Report($"正在写入配置包：{written} / {total} 个文件…");
        }
    }

    private static void AddTextEntry(ZipArchive archive, string entryName, string content)
    {
        ZipArchiveEntry entry = archive.CreateEntry(entryName, CompressionLevel.Optimal);
        entry.LastWriteTime = DateTimeOffset.Now;
        using Stream stream = entry.Open();
        byte[] bytes = Utf8NoBom.GetBytes(content);
        stream.Write(bytes, 0, bytes.Length);
    }

    private static string BuildReadme(string profile, bool includesPlugins, bool includesController)
    {
        var sb = new StringBuilder();
        sb.AppendLine("DSH 配置包（由 DSHControl 导出）");
        sb.AppendLine();
        sb.AppendLine($"Profile：{profile}");
        sb.AppendLine($"包含已安装插件文件（node_modules）：{(includesPlugins ? "是" : "否")}");
        sb.AppendLine($"包含控制器配置（dsh-control.json）：{(includesController ? "是" : "否")}");
        sb.AppendLine();
        sb.AppendLine("恢复方法：打开 DSHControl，点击“导入配置…”，选择本 zip 文件。");
        sb.AppendLine("导入前程序会备份当前配置；DSH 正在运行时，会先停止并在导入完成后重新启动。");
        sb.AppendLine();
        sb.AppendLine("包含内容：");
        sb.AppendLine("  profile/<profile>/         profile 配置（package.json、cordis*.yml、pnpm 配置与锁文件）");
        sb.AppendLine("  profile/<profile>/node_modules/  已安装插件文件（仅当导出时勾选且存在）");
        sb.AppendLine("  home/settings.yaml         全局设置");
        sb.AppendLine("  plugin-configs/            插件各自的配置文件（按 DSH_HOME 下的相对路径存放）");
        sb.AppendLine("  dsh-control.json           控制器配置（仅当导出时勾选）");
        sb.AppendLine("  manifest.json              导出清单");
        sb.AppendLine();
        sb.AppendLine("不包含：会话记录（sessions/）、附件（attachments/）、缓存/日志，以及密钥文件");
        sb.AppendLine("（.env、.credentials.yaml、openai-gateway/api-key 等）。迁移到其他机器后需要重新填写密钥。");
        return sb.ToString();
    }

    private static ArchiveAnalysis AnalyzeArchive(ZipArchive archive, string fallbackProfile, bool readControllerConfig)
    {
        if (archive.Entries.Count > MaxEntries)
        {
            throw new InvalidDataException($"配置包包含过多文件（{archive.Entries.Count} 个），已拒绝导入。");
        }

        long totalBytes = 0;
        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            if (entry.Length > 0)
            {
                totalBytes += entry.Length;
                if (totalBytes > MaxUncompressedBytes)
                {
                    throw new InvalidDataException("配置包解压后的体积超过 8 GB 限制，已拒绝导入。");
                }
            }
        }

        using JsonDocument? manifest = ReadManifest(archive);
        string? manifestProfile = null;
        bool? manifestIncludesPlugins = null;
        string? exportedAt = null;
        string? dshVersion = null;
        int? manifestPluginCount = null;
        int manifestFormat = 1;

        if (manifest is not null)
        {
            JsonElement root = manifest.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                throw new InvalidDataException("配置包中的 manifest.json 格式无效。");
            }

            if (TryGetProperty(root, "formatVersion", out JsonElement formatElement) &&
                formatElement.ValueKind == JsonValueKind.Number &&
                formatElement.TryGetInt32(out int format))
            {
                manifestFormat = format;
                if (manifestFormat > 1)
                {
                    throw new InvalidDataException($"配置包格式版本 {manifestFormat} 高于本程序支持的版本（1），请升级 DSHControl。");
                }
            }

            if (TryGetProperty(root, "profile", out JsonElement profileElement) &&
                profileElement.ValueKind == JsonValueKind.String)
            {
                manifestProfile = profileElement.GetString();
            }
            else if (TryGetProperty(root, "dsh", out JsonElement dshElement) &&
                     dshElement.ValueKind == JsonValueKind.Object)
            {
                if (TryGetProperty(dshElement, "profile", out JsonElement legacyProfile) &&
                    legacyProfile.ValueKind == JsonValueKind.String)
                {
                    manifestProfile = legacyProfile.GetString();
                }
                if (TryGetProperty(dshElement, "version", out JsonElement legacyVersion) &&
                    legacyVersion.ValueKind == JsonValueKind.String)
                {
                    dshVersion = legacyVersion.GetString();
                }
            }

            if (TryGetProperty(root, "includesPlugins", out JsonElement pluginsElement) &&
                pluginsElement.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                manifestIncludesPlugins = pluginsElement.GetBoolean();
            }

            if (TryGetProperty(root, "dshVersion", out JsonElement versionElement) &&
                versionElement.ValueKind == JsonValueKind.String)
            {
                dshVersion = versionElement.GetString();
            }

            if (TryGetProperty(root, "exportedAt", out JsonElement exportedElement) &&
                exportedElement.ValueKind == JsonValueKind.String)
            {
                exportedAt = exportedElement.GetString();
            }

            if (TryGetProperty(root, "pluginCount", out JsonElement pluginCountElement) &&
                pluginCountElement.ValueKind == JsonValueKind.Number &&
                pluginCountElement.TryGetInt32(out int manifestPluginCountValue))
            {
                manifestPluginCount = manifestPluginCountValue;
            }
            else if (TryGetProperty(root, "plugins", out JsonElement pluginArray) &&
                     pluginArray.ValueKind == JsonValueKind.Array)
            {
                manifestPluginCount = pluginArray.GetArrayLength();
            }
        }

        var normalizedEntries = new List<(ZipArchiveEntry Entry, string Name, bool IsDirectory)>();
        var configProfiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var legacyProfiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            string normalized = NormalizeEntryName(entry.FullName);
            bool isDirectory = IsDirectoryEntry(entry);
            normalizedEntries.Add((entry, normalized, isDirectory));

            string[] parts = normalized.Split('/');
            if (parts.Length >= 3 && parts[0].Equals("profile", StringComparison.OrdinalIgnoreCase))
            {
                configProfiles.Add(parts[1]);
            }
            else if (parts.Length >= 2 &&
                     !KnownTopLevelDirectories.Contains(parts[0]) &&
                     (parts[1].Equals("package.json", StringComparison.OrdinalIgnoreCase) ||
                      parts[1].Equals("cordis.yml", StringComparison.OrdinalIgnoreCase) ||
                      parts[1].Equals("cordis.patch.yml", StringComparison.OrdinalIgnoreCase) ||
                      parts[1].Equals("node_modules", StringComparison.OrdinalIgnoreCase)))
            {
                legacyProfiles.Add(parts[0]);
            }
        }

        string? manifestProfileSanitized = null;
        if (!string.IsNullOrWhiteSpace(manifestProfile))
        {
            if (!IsSafeSegment(manifestProfile))
            {
                throw new InvalidDataException($"配置包中的 profile 名称无效：{manifestProfile}");
            }
            manifestProfileSanitized = manifestProfile;
        }

        string profile;
        if (manifestProfileSanitized is not null &&
            (configProfiles.Contains(manifestProfileSanitized) || legacyProfiles.Contains(manifestProfileSanitized) ||
             (configProfiles.Count == 0 && legacyProfiles.Count == 0)))
        {
            profile = manifestProfileSanitized;
        }
        else if (configProfiles.Count == 1)
        {
            profile = configProfiles.First();
        }
        else if (legacyProfiles.Count == 1)
        {
            profile = legacyProfiles.First();
        }
        else if (configProfiles.Count > 1)
        {
            throw new InvalidDataException("配置包中包含多个 profile：" + string.Join("、", configProfiles) + "，无法确定要导入哪一个。");
        }
        else if (legacyProfiles.Count > 1)
        {
            throw new InvalidDataException("配置包中包含多个 profile 目录：" + string.Join("、", legacyProfiles) + "，无法确定要导入哪一个。");
        }
        else if (manifestProfileSanitized is not null)
        {
            profile = manifestProfileSanitized;
        }
        else
        {
            profile = SanitizeProfile(fallbackProfile);
        }

        if (!IsSafeSegment(profile))
        {
            throw new InvalidDataException($"配置包中的 profile 名称无效：{profile}");
        }

        bool configLayout = normalizedEntries.Any(e =>
            e.Name.StartsWith("profile/" + profile + "/", StringComparison.OrdinalIgnoreCase));
        string layout = configLayout || legacyProfiles.Count == 0 ? "config" : "legacy-profile";

        List<PlannedEntry> planned = new();
        bool hasNodeModules = false;
        bool includesController = false;
        string? profilePackageJsonEntry = null;

        foreach ((ZipArchiveEntry entry, string normalized, bool isDirectory) in normalizedEntries)
        {
            if (normalized.Equals("manifest.json", StringComparison.OrdinalIgnoreCase) ||
                normalized.Equals("README.txt", StringComparison.OrdinalIgnoreCase) ||
                normalized.Equals("README.md", StringComparison.OrdinalIgnoreCase) ||
                normalized.Equals("secrets/README.txt", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (normalized.Equals("dsh-control.json", StringComparison.OrdinalIgnoreCase))
            {
                includesController = true;
                continue;
            }

            EntryKind kind;
            string relative;

            if (layout == "config")
            {
                string profilePrefix = "profile/" + profile + "/";
                if (normalized.StartsWith(profilePrefix, StringComparison.OrdinalIgnoreCase))
                {
                    relative = normalized[profilePrefix.Length..];
                    if (relative.Length == 0 || IsIgnoredProfileRelativePath(relative))
                    {
                        continue;
                    }
                    kind = EntryKind.Profile;
                }
                else if (normalized.Equals("home/settings.yaml", StringComparison.OrdinalIgnoreCase))
                {
                    relative = "settings.yaml";
                    kind = EntryKind.HomeSettings;
                }
                else if (normalized.StartsWith("plugin-configs/", StringComparison.OrdinalIgnoreCase))
                {
                    relative = normalized["plugin-configs/".Length..];
                    if (relative.Length == 0 || IsSensitiveDshHomePath(relative))
                    {
                        continue;
                    }
                    kind = EntryKind.PluginConfig;
                }
                else
                {
                    continue;
                }
            }
            else
            {
                string legacyPrefix = profile + "/";
                if (normalized.StartsWith(legacyPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    relative = normalized[legacyPrefix.Length..];
                    if (relative.Length == 0 || IsIgnoredProfileRelativePath(relative))
                    {
                        continue;
                    }
                    kind = EntryKind.Profile;
                }
                else
                {
                    continue;
                }
            }

            if (kind == EntryKind.Profile)
            {
                if (relative.Equals("node_modules", StringComparison.OrdinalIgnoreCase) ||
                    relative.StartsWith("node_modules/", StringComparison.OrdinalIgnoreCase))
                {
                    hasNodeModules = true;
                }
                if (relative.Equals("package.json", StringComparison.OrdinalIgnoreCase))
                {
                    profilePackageJsonEntry = normalized;
                }
            }

            planned.Add(new PlannedEntry
            {
                Entry = entry,
                Kind = kind,
                RelativePath = relative,
                IsDirectory = isDirectory,
            });
        }

        DshConfig? importedController = null;
        if (readControllerConfig)
        {
            ZipArchiveEntry? controllerEntry = archive.Entries.FirstOrDefault(e =>
                NormalizeEntryName(e.FullName).Equals("dsh-control.json", StringComparison.OrdinalIgnoreCase));
            if (controllerEntry is not null)
            {
                try
                {
                    using Stream stream = controllerEntry.Open();
                    using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                    importedController = DshConfig.Parse(reader.ReadToEnd());
                }
                catch (Exception ex) when (ex is not InvalidDataException)
                {
                    throw new InvalidDataException("配置包中的控制器配置（dsh-control.json）无法解析：" + ex.Message, ex);
                }
            }
        }

        bool includesPlugins = manifestIncludesPlugins ?? hasNodeModules;
        if (!includesPlugins && hasNodeModules)
        {
            includesPlugins = true;
        }

        int pluginCount = manifestPluginCount ?? 0;
        if (pluginCount == 0 && profilePackageJsonEntry is not null)
        {
            pluginCount = TryCountDependencies(archive, profilePackageJsonEntry);
        }

        int fileCount = planned.Count(e => !e.IsDirectory);
        return new ArchiveAnalysis
        {
            Profile = profile,
            Layout = layout,
            IncludesPlugins = includesPlugins,
            IncludesControllerConfig = includesController,
            ExportedAt = exportedAt,
            DshVersion = dshVersion,
            PluginCount = pluginCount,
            FileCount = fileCount,
            EntryCount = archive.Entries.Count,
            UncompressedBytes = totalBytes,
            ImportedController = importedController,
            DshHome = importedController is null ? null : GetDshHome(importedController),
            Entries = planned,
            FormatVersion = manifestFormat,
        };
    }

    private static ZipArchive OpenArchive(string path)
    {
        if (!File.Exists(path))
        {
            throw new FileNotFoundException("找不到配置包文件。", path);
        }
        try
        {
            return ZipFile.OpenRead(path);
        }
        catch (InvalidDataException ex)
        {
            throw new InvalidDataException("所选文件不是有效的 zip 配置包：" + ex.Message, ex);
        }
    }

    private static JsonDocument? ReadManifest(ZipArchive archive)
    {
        ZipArchiveEntry? entry = archive.Entries.FirstOrDefault(e =>
            NormalizeEntryName(e.FullName).Equals("manifest.json", StringComparison.OrdinalIgnoreCase));
        if (entry is null)
        {
            return null;
        }

        try
        {
            using Stream stream = entry.Open();
            return JsonDocument.Parse(stream, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip,
            });
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("配置包中的 manifest.json 无法解析：" + ex.Message, ex);
        }
    }

    private static bool TryGetProperty(JsonElement element, string name, out JsonElement value)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty property in element.EnumerateObject())
            {
                if (property.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                {
                    value = property.Value;
                    return true;
                }
            }
        }
        value = default;
        return false;
    }

    private static int TryCountDependencies(ZipArchive archive, string entryName)
    {
        try
        {
            ZipArchiveEntry? entry = archive.Entries.FirstOrDefault(e =>
                NormalizeEntryName(e.FullName).Equals(entryName, StringComparison.OrdinalIgnoreCase));
            if (entry is null)
            {
                return 0;
            }

            using Stream stream = entry.Open();
            using JsonDocument document = JsonDocument.Parse(stream);
            if (TryGetProperty(document.RootElement, "dependencies", out JsonElement dependencies) &&
                dependencies.ValueKind == JsonValueKind.Object)
            {
                return dependencies.EnumerateObject().Count();
            }
        }
        catch
        {
            // A malformed package.json is reported by DSH itself; the preview simply shows 0.
        }
        return 0;
    }

    private static string NormalizeEntryName(string name)
    {
        string normalized = (name ?? "").Replace('\\', '/');
        if (normalized.Length == 0)
        {
            throw new InvalidDataException("配置包中包含空路径。");
        }
        if (normalized.StartsWith("/", StringComparison.Ordinal) || normalized.Contains(':'))
        {
            throw new InvalidDataException($"配置包中包含不安全的绝对路径：{name}");
        }

        string[] parts = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
        {
            throw new InvalidDataException("配置包中包含无效路径。");
        }
        if (parts.Any(part => part == ".." || part == "."))
        {
            throw new InvalidDataException($"配置包中包含不安全的路径：{name}");
        }
        return string.Join('/', parts);
    }

    private static bool IsDirectoryEntry(ZipArchiveEntry entry)
    {
        return entry.FullName.EndsWith("/", StringComparison.Ordinal) ||
               entry.FullName.EndsWith("\\", StringComparison.Ordinal) ||
               entry.Name.Length == 0;
    }

    private static bool IsIgnoredProfileRelativePath(string relative)
    {
        if (IgnoredProfileFiles.Contains(relative))
        {
            return true;
        }
        if (relative.Equals(".plugin-manager", StringComparison.OrdinalIgnoreCase) ||
            relative.StartsWith(".plugin-manager/", StringComparison.OrdinalIgnoreCase) ||
            relative.Equals(".dsh-market", StringComparison.OrdinalIgnoreCase) ||
            relative.StartsWith(".dsh-market/", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        return false;
    }

    private static bool IsSensitiveDshHomePath(string relative)
    {
        string normalized = relative.Replace('\\', '/').TrimStart('/');
        return SensitiveDshHomePaths.Contains(normalized);
    }

    private static bool IsTopLevelNodeModules(string relativePath)
    {
        string normalized = relativePath.Replace('\\', '/');
        return normalized.Equals("node_modules", StringComparison.OrdinalIgnoreCase) ||
               normalized.StartsWith("node_modules/", StringComparison.OrdinalIgnoreCase);
    }

    private static string SafeCombine(string root, string relative)
    {
        string rootFull = Path.GetFullPath(root);
        string combined = Path.GetFullPath(Path.Combine(rootFull, relative.Replace('/', Path.DirectorySeparatorChar)));
        string prefix = rootFull.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal)
            ? rootFull
            : rootFull + Path.DirectorySeparatorChar;
        if (!combined.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
            !combined.Equals(rootFull, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"配置包中的路径越出了目标目录：{relative}");
        }
        return combined;
    }

    private static void CopyDirectory(string source, string destination, Func<string, bool> include)
    {
        Directory.CreateDirectory(destination);
        foreach (string dir in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
        {
            string relative = Path.GetRelativePath(source, dir);
            if (!include(relative))
            {
                continue;
            }
            Directory.CreateDirectory(Path.Combine(destination, relative));
        }

        foreach (string file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            string relative = Path.GetRelativePath(source, file);
            if (!include(relative))
            {
                continue;
            }
            string target = Path.Combine(destination, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite: true);
        }
    }

    private static IEnumerable<string> EnumerateFilesSafely(string directory)
    {
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = true,
            ReturnSpecialDirectories = false,
        };
        return Directory.EnumerateFiles(directory, "*", options);
    }

    private static List<PluginManifestEntry> ReadPlugins(string profileDir)
    {
        var plugins = new List<PluginManifestEntry>();
        string packagePath = Path.Combine(profileDir, "package.json");
        if (!File.Exists(packagePath))
        {
            return plugins;
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(File.ReadAllText(packagePath));
            JsonElement root = document.RootElement;
            var bundles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (TryGetProperty(root, "dsh", out JsonElement dsh) &&
                TryGetProperty(dsh, "profile", out JsonElement profile) &&
                TryGetProperty(profile, "bundles", out JsonElement bundleArray) &&
                bundleArray.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement bundle in bundleArray.EnumerateArray())
                {
                    if (bundle.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(bundle.GetString()))
                    {
                        bundles.Add(bundle.GetString()!);
                    }
                }
            }

            if (TryGetProperty(root, "dependencies", out JsonElement dependencies) &&
                dependencies.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty dependency in dependencies.EnumerateObject())
                {
                    plugins.Add(new PluginManifestEntry
                    {
                        Name = dependency.Name,
                        Specifier = dependency.Value.ValueKind == JsonValueKind.String ? dependency.Value.GetString() : null,
                        InstalledVersion = TryReadInstalledVersion(profileDir, dependency.Name),
                        EnabledInProfile = bundles.Contains(dependency.Name),
                        Source = "dependency",
                    });
                }
            }

            foreach (string bundle in bundles)
            {
                if (!plugins.Any(p => p.Name.Equals(bundle, StringComparison.OrdinalIgnoreCase)))
                {
                    plugins.Add(new PluginManifestEntry
                    {
                        Name = bundle,
                        EnabledInProfile = true,
                        Source = "builtin",
                    });
                }
            }
        }
        catch
        {
            // The manifest is informational; an invalid package.json must not break export.
        }

        return plugins;
    }

    private static string? TryReadInstalledVersion(string profileDir, string packageName)
    {
        try
        {
            string packageJson = Path.Combine(
                profileDir,
                "node_modules",
                packageName.Replace('/', Path.DirectorySeparatorChar),
                "package.json");
            if (!File.Exists(packageJson))
            {
                return null;
            }
            using JsonDocument document = JsonDocument.Parse(File.ReadAllText(packageJson));
            return TryGetProperty(document.RootElement, "version", out JsonElement version) &&
                   version.ValueKind == JsonValueKind.String
                ? version.GetString()
                : null;
        }
        catch
        {
            return null;
        }
    }

    private static string? TryGetDshVersion(DshConfig config)
    {
        try
        {
            var candidates = new List<string>();
            if (!string.IsNullOrWhiteSpace(config.DshScriptPath))
            {
                string script = Path.GetFullPath(config.DshScriptPath);
                string? dir = Path.GetDirectoryName(script);
                for (int i = 0; i < 5 && !string.IsNullOrEmpty(dir); i++)
                {
                    candidates.Add(Path.Combine(dir, "package.json"));
                    dir = Path.GetDirectoryName(dir);
                }
            }

            string npmPrefix = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "npm");
            candidates.Add(Path.Combine(npmPrefix, "node_modules", "@deepseek-ai", "dsh", "package.json"));
            string? dshCmd = FindInPath("dsh.cmd");
            if (dshCmd is not null)
            {
                candidates.Add(Path.Combine(Path.GetDirectoryName(dshCmd)!, "node_modules", "@deepseek-ai", "dsh", "package.json"));
            }

            foreach (string candidate in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (!File.Exists(candidate))
                {
                    continue;
                }
                using JsonDocument document = JsonDocument.Parse(File.ReadAllText(candidate));
                if (TryGetProperty(document.RootElement, "name", out JsonElement name) &&
                    name.ValueKind == JsonValueKind.String &&
                    string.Equals(name.GetString(), "@deepseek-ai/dsh", StringComparison.OrdinalIgnoreCase) &&
                    TryGetProperty(document.RootElement, "version", out JsonElement version) &&
                    version.ValueKind == JsonValueKind.String)
                {
                    return version.GetString();
                }
            }
        }
        catch
        {
            // Version information is optional.
        }
        return null;
    }

    private static string? FindInPath(string fileName)
    {
        string? path = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrEmpty(path))
        {
            return null;
        }
        foreach (string rawDirectory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            string directory = rawDirectory.Trim().Trim('"');
            if (directory.Length == 0)
            {
                continue;
            }
            try
            {
                string candidate = Path.Combine(directory, fileName);
                if (File.Exists(candidate))
                {
                    return Path.GetFullPath(candidate);
                }
            }
            catch
            {
                // Ignore malformed PATH entries.
            }
        }
        return null;
    }

    private static string MakeUniquePath(string path)
    {
        if (!File.Exists(path))
        {
            return path;
        }
        string directory = Path.GetDirectoryName(path)!;
        string stem = Path.GetFileNameWithoutExtension(path);
        string extension = Path.GetExtension(path);
        for (int i = 1; ; i++)
        {
            string candidate = Path.Combine(directory, $"{stem}-{i}{extension}");
            if (!File.Exists(candidate))
            {
                return candidate;
            }
        }
    }

    private static DshConfig CloneConfig(DshConfig source)
    {
        var clone = new DshConfig();
        clone.CopyFrom(source);
        return clone;
    }

    private static string SanitizeProfile(string? value)
    {
        string profile = (value ?? "").Trim();
        if (!IsSafeSegment(profile))
        {
            return "web";
        }
        return profile;
    }

    private static bool IsSafeSegment(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value == "." || value == "..")
        {
            return false;
        }
        if (value.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            value.Contains('/') || value.Contains('\\') || value.Contains(':'))
        {
            return false;
        }
        return true;
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
            // Leftover staging directories are harmless and can be cleaned up manually.
        }
    }

    private enum EntryKind
    {
        Profile,
        HomeSettings,
        PluginConfig,
    }

    private sealed class PlannedEntry
    {
        public required ZipArchiveEntry Entry { get; init; }

        public required EntryKind Kind { get; init; }

        public required string RelativePath { get; init; }

        public required bool IsDirectory { get; init; }
    }

    private sealed class ZipItem
    {
        public ZipItem(string sourcePath, string entryName, bool Large)
        {
            SourcePath = sourcePath;
            EntryName = entryName;
            this.Large = Large;
        }

        public string SourcePath { get; }

        public string EntryName { get; }

        public bool Large { get; }
    }

    private sealed class EmptyDirectoryItem
    {
        public EmptyDirectoryItem(string entryName)
        {
            EntryName = entryName;
        }

        public string EntryName { get; }
    }

    private sealed class ArchiveAnalysis
    {
        public required string Profile { get; init; }

        public required string Layout { get; init; }

        public required bool IncludesPlugins { get; init; }

        public required bool IncludesControllerConfig { get; init; }

        public string? ExportedAt { get; init; }

        public string? DshVersion { get; init; }

        public int PluginCount { get; init; }

        public int FileCount { get; init; }

        public int EntryCount { get; init; }

        public long UncompressedBytes { get; init; }

        public int FormatVersion { get; init; }

        public DshConfig? ImportedController { get; init; }

        public string? DshHome { get; init; }

        public required List<PlannedEntry> Entries { get; init; }

        public ConfigImportPlan ToPlan(string archivePath)
        {
            return new ConfigImportPlan
            {
                ArchivePath = archivePath,
                Profile = Profile,
                IncludesPlugins = IncludesPlugins,
                IncludesControllerConfig = IncludesControllerConfig,
                Layout = Layout,
                DshHome = DshHome,
                ExportedAt = ExportedAt,
                DshVersion = DshVersion,
                PluginCount = PluginCount,
                FileCount = FileCount,
                EntryCount = EntryCount,
                UncompressedBytes = UncompressedBytes,
            };
        }
    }

    private sealed class ConfigManifest
    {
        public int FormatVersion { get; set; }

        public string Generator { get; set; } = "";

        public DateTimeOffset ExportedAt { get; set; }

        public string Profile { get; set; } = "";

        public string? DshVersion { get; set; }

        public bool IncludesPlugins { get; set; }

        public bool IncludesControllerConfig { get; set; }

        public int FileCount { get; set; }

        public int PluginCount { get; set; }

        public List<PluginManifestEntry> Plugins { get; set; } = new();
    }

    private sealed class PluginManifestEntry
    {
        public string Name { get; set; } = "";

        public string? Specifier { get; set; }

        public string? InstalledVersion { get; set; }

        public bool EnabledInProfile { get; set; }

        public string Source { get; set; } = "";
    }
}
