using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace DshControl;

public sealed class DeployOptions
{
    public bool InstallPluginMarket { get; set; } = true;
}

public sealed class DeployResult
{
    public required string RuntimeRoot { get; init; }

    public required string NodePath { get; init; }

    public required string NodeVersion { get; init; }

    public required string DshPath { get; init; }

    public required string DshVersion { get; init; }

    public required string PnpmPath { get; init; }

    public bool PluginMarketInstalled { get; init; }

    public IReadOnlyList<string> Warnings { get; init; } = Array.Empty<string>();
}

public sealed class PluginInstallResult
{
    public required string DshPath { get; init; }

    public required string Profile { get; init; }

    public required string PnpmPath { get; init; }

    public required string MarketPackage { get; init; }
}

/// <summary>
/// One-click deployment of a self-contained DSH runtime (Node.js + @deepseek-ai/dsh + pnpm)
/// and installation of the DSH plugin market (dshmarket).
/// </summary>
public static class DshDeployer
{
    public const string MarketPackage = "dshmarket";

    public static string GetRuntimeRoot()
    {
        string? overrideRoot = Environment.GetEnvironmentVariable("DSH_CONTROL_RUNTIME_ROOT");
        if (!string.IsNullOrWhiteSpace(overrideRoot))
        {
            return Path.GetFullPath(overrideRoot);
        }

        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DshControl",
            "runtime");
    }

    /// <summary>Checks a Node.js version (e.g. "v24.22.3") against an npm engines range.</summary>
    public static bool IsNodeVersionCompatible(string nodeVersion, string? range)
    {
        return SemVer.TryParse(nodeVersion, out SemVer version) && NodeSatisfies(version, range);
    }

    /// <summary>Runs the full deployment. Blocking; call from a background thread.</summary>
    public static DeployResult Deploy(
        DshConfig config,
        DeployOptions options,
        IProgress<string>? progress,
        CancellationToken cancellationToken = default,
        string? runtimeRoot = null)
    {
        string root = runtimeRoot ?? GetRuntimeRoot();
        Directory.CreateDirectory(root);
        using HttpClient client = CreateHttpClient(TimeSpan.FromSeconds(90));

        progress?.Report("正在读取 DSH 最新版本信息…");
        DshPackageInfo dshInfo = FetchDshInfo(client, cancellationToken);
        progress?.Report(
            $"DSH 最新版本：{dshInfo.Version}（要求 Node：{dshInfo.NodeRange ?? "无限制"}）");

        string nodeExe;
        string nodeVersion;
        string? managedNode = FindManagedSatisfyingNode(root, dshInfo.NodeRange);
        if (managedNode is not null)
        {
            nodeExe = managedNode;
            nodeVersion = GetNodeVersion(managedNode) ?? "未知版本";
            progress?.Report($"复用已部署的 Node.js {nodeVersion}：{nodeExe}");
        }
        else
        {
            string? existingNode = FindSatisfyingNode(config.NodePath, dshInfo.NodeRange);
            if (existingNode is not null)
            {
                nodeExe = existingNode;
                nodeVersion = GetNodeVersion(existingNode) ?? "未知版本";
                progress?.Report($"使用已安装的 Node.js {nodeVersion}：{nodeExe}");
            }
            else
            {
                progress?.Report("本机未找到满足要求的 Node.js，正在读取 Node.js 版本列表…");
                NodeTarget nodeTarget = SelectNodeTarget(client, dshInfo.NodeRange, cancellationToken);
                progress?.Report(
                    $"已选择 Node.js {nodeTarget.Version}（{(nodeTarget.IsLts ? "LTS" : "Current")}）");
                nodeExe = DownloadAndExtractNode(client, root, nodeTarget, progress, cancellationToken);
                nodeVersion = nodeTarget.Version;
            }
        }

        string nodeDir = Path.GetDirectoryName(nodeExe)!;
        progress?.Report($"Node.js {nodeVersion} 就绪：{nodeExe}");

        string dshPrefix = Path.Combine(root, "dsh");
        string dshBin = Path.Combine(dshPrefix, "node_modules", "@deepseek-ai", "dsh", "lib", "bin.js");
        string? installedDsh = ReadInstalledVersion(
            Path.Combine(dshPrefix, "node_modules", "@deepseek-ai", "dsh", "package.json"));
        if (File.Exists(dshBin) && installedDsh == dshInfo.Version)
        {
            progress?.Report($"DSH {dshInfo.Version} 已安装，跳过安装。");
        }
        else
        {
            progress?.Report($"正在安装 DSH {dshInfo.Version} 到托管运行时…");
            Directory.CreateDirectory(dshPrefix);
            RunNpm(
                nodeExe,
                dshPrefix,
                new[]
                {
                    "install",
                    "--prefix",
                    dshPrefix,
                    "--no-audit",
                    "--no-fund",
                    "--loglevel=error",
                    $"@deepseek-ai/dsh@{dshInfo.Version}",
                },
                progress,
                cancellationToken,
                "安装 DSH",
                timeoutMinutes: 30);

            if (!File.Exists(dshBin))
            {
                throw new InvalidOperationException("DSH 安装完成但未找到 lib\\bin.js：" + dshBin);
            }
        }

        string pnpmBin = EnsurePnpm(nodeExe, root, progress, cancellationToken);
        progress?.Report($"pnpm 就绪：{pnpmBin}");

        bool marketInstalled = false;
        if (options.InstallPluginMarket)
        {
            InstallMarketWith(
                nodeExe,
                dshBin,
                root,
                Path.GetDirectoryName(pnpmBin)!,
                config,
                progress,
                cancellationToken);
            marketInstalled = true;
        }

        return new DeployResult
        {
            RuntimeRoot = root,
            NodePath = nodeExe,
            NodeVersion = nodeVersion,
            DshPath = dshBin,
            DshVersion = dshInfo.Version,
            PnpmPath = pnpmBin,
            PluginMarketInstalled = marketInstalled,
        };
    }

    /// <summary>Installs dshmarket into the profile used by the controller. Blocking.</summary>
    public static PluginInstallResult InstallPluginMarket(
        DshConfig config,
        IProgress<string>? progress,
        CancellationToken cancellationToken = default,
        string? runtimeRoot = null)
    {
        string root = runtimeRoot ?? GetRuntimeRoot();
        Directory.CreateDirectory(root);
        progress?.Report("正在定位 DSH 与 Node.js…");
        DshCommandTarget target = ResolveDshCommand(config);
        progress?.Report("DSH：" + target.Display);

        string nodeDir = Path.GetDirectoryName(target.NodeExe)!;
        string pnpmBin = ResolvePnpmForPlugin(target.NodeExe, root, progress, cancellationToken);
        progress?.Report($"pnpm 就绪：{pnpmBin}");

        string profile = ConfigTransfer.GetProfileName(config);
        string dshHome = ConfigTransfer.GetDshHome(config);
        string pathPrefix = nodeDir + Path.PathSeparator + Path.GetDirectoryName(pnpmBin)!;
        string workingDirectory = !string.IsNullOrWhiteSpace(config.WorkingDirectory) &&
                                  Directory.Exists(config.WorkingDirectory)
            ? Path.GetFullPath(config.WorkingDirectory)
            : root;

        var pluginArgs = new List<string> { "plugin", "--profile", profile, "add", MarketPackage };
        progress?.Report($"正在安装 DSH 插件市场 {MarketPackage}（profile：{profile}）…");
        if (target.ShimPath is not null)
        {
            string commandLine = Quote(target.ShimPath) + " " + string.Join(" ", pluginArgs.Select(Quote));
            RunCmd(commandLine, workingDirectory, pathPrefix, dshHome, progress, cancellationToken,
                "安装插件市场 dshmarket", timeoutMinutes: 30);
        }
        else
        {
            var args = new List<string>(target.PrefixArguments);
            args.AddRange(pluginArgs);
            RunProcess(target.FileName, args, workingDirectory, pathPrefix, dshHome, progress,
                cancellationToken, "安装插件市场 dshmarket", timeoutMinutes: 30);
        }

        progress?.Report($"DSH 插件市场 {MarketPackage} 安装完成。");
        return new PluginInstallResult
        {
            DshPath = target.ScriptPath ?? target.Display,
            Profile = profile,
            PnpmPath = pnpmBin,
            MarketPackage = MarketPackage,
        };
    }

    // ---------------------------------------------------------------------
    // Deployment helpers
    // ---------------------------------------------------------------------

    private sealed record DshPackageInfo(string Version, string? NodeRange);

    private sealed record NodeTarget(string Version, bool IsLts);

    private static DshPackageInfo FetchDshInfo(HttpClient client, CancellationToken ct)
    {
        string json = GetString(client, "https://registry.npmjs.org/@deepseek-ai%2Fdsh/latest", ct);
        using JsonDocument document = JsonDocument.Parse(json);
        JsonElement root = document.RootElement;
        string version = root.TryGetProperty("version", out JsonElement versionElement)
            ? versionElement.GetString() ?? ""
            : "";
        if (string.IsNullOrWhiteSpace(version))
        {
            throw new InvalidOperationException("npm registry 未返回 DSH 的版本号。");
        }

        string? nodeRange = null;
        if (root.TryGetProperty("engines", out JsonElement engines) &&
            engines.ValueKind == JsonValueKind.Object &&
            engines.TryGetProperty("node", out JsonElement nodeRangeElement) &&
            nodeRangeElement.ValueKind == JsonValueKind.String)
        {
            nodeRange = nodeRangeElement.GetString();
        }

        return new DshPackageInfo(version, nodeRange);
    }

    private static NodeTarget SelectNodeTarget(HttpClient client, string? nodeRange, CancellationToken ct)
    {
        string json = GetString(client, "https://nodejs.org/dist/index.json", ct);
        using JsonDocument document = JsonDocument.Parse(json);
        NodeTarget? bestLts = null;
        NodeTarget? bestAny = null;
        SemVer bestLtsVersion = default;
        SemVer bestAnyVersion = default;

        foreach (JsonElement item in document.RootElement.EnumerateArray())
        {
            if (!item.TryGetProperty("version", out JsonElement versionElement) ||
                versionElement.ValueKind != JsonValueKind.String)
            {
                continue;
            }

            string version = versionElement.GetString() ?? "";
            if (!SemVer.TryParse(version, out SemVer parsed))
            {
                continue;
            }

            if (!item.TryGetProperty("files", out JsonElement files) ||
                files.ValueKind != JsonValueKind.Array ||
                !files.EnumerateArray().Any(file =>
                    file.ValueKind == JsonValueKind.String && file.GetString() == "win-x64-zip"))
            {
                continue;
            }

            if (!NodeSatisfies(parsed, nodeRange))
            {
                continue;
            }

            bool isLts = item.TryGetProperty("lts", out JsonElement ltsElement) &&
                         ltsElement.ValueKind == JsonValueKind.String;
            if (isLts && (bestLts is null || parsed.CompareTo(bestLtsVersion) > 0))
            {
                bestLts = new NodeTarget(version, true);
                bestLtsVersion = parsed;
            }

            if (bestAny is null || parsed.CompareTo(bestAnyVersion) > 0)
            {
                bestAny = new NodeTarget(version, isLts);
                bestAnyVersion = parsed;
            }
        }

        if (bestLts is not null)
        {
            return bestLts;
        }

        if (bestAny is not null)
        {
            return bestAny;
        }

        throw new InvalidOperationException(
            $"未找到满足 Node 要求（{nodeRange ?? "任意版本"}）的 Windows x64 Node.js 版本。");
    }

    private static string? FindSatisfyingNode(string? configuredNodePath, string? nodeRange)
    {
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(configuredNodePath))
        {
            candidates.Add(configuredNodePath.Trim());
        }

        string? pathNode = FindInPath("node.exe") ?? FindInPath("node");
        if (!string.IsNullOrWhiteSpace(pathNode))
        {
            candidates.Add(pathNode);
        }

        foreach (string candidate in candidates)
        {
            if (!File.Exists(candidate))
            {
                continue;
            }

            string? version = GetNodeVersion(candidate);
            if (version is not null && IsNodeVersionCompatible(version, nodeRange))
            {
                return Path.GetFullPath(candidate);
            }
        }

        return null;
    }

    private static string? FindManagedSatisfyingNode(string runtimeRoot, string? nodeRange)
    {
        string nodeRoot = Path.Combine(runtimeRoot, "node");
        if (!Directory.Exists(nodeRoot))
        {
            return null;
        }

        string? bestPath = null;
        SemVer bestVersion = default;
        foreach (string directory in Directory.EnumerateDirectories(nodeRoot))
        {
            string candidate = Path.Combine(directory, "node.exe");
            if (!File.Exists(candidate))
            {
                continue;
            }

            string? version = GetNodeVersion(candidate);
            if (version is null ||
                !SemVer.TryParse(version, out SemVer parsed) ||
                !NodeSatisfies(parsed, nodeRange))
            {
                continue;
            }

            if (bestPath is null || parsed.CompareTo(bestVersion) > 0)
            {
                bestPath = candidate;
                bestVersion = parsed;
            }
        }

        return bestPath;
    }

    private static string DownloadAndExtractNode(
        HttpClient client,
        string runtimeRoot,
        NodeTarget target,
        IProgress<string>? progress,
        CancellationToken ct)
    {
        string nodeRoot = Path.Combine(runtimeRoot, "node");
        Directory.CreateDirectory(nodeRoot);
        string targetDir = Path.Combine(nodeRoot, target.Version);
        if (File.Exists(Path.Combine(targetDir, "node.exe")))
        {
            return Path.Combine(targetDir, "node.exe");
        }

        string downloadsDir = Path.Combine(runtimeRoot, "downloads");
        Directory.CreateDirectory(downloadsDir);
        string zipPath = Path.Combine(downloadsDir, $"node-{target.Version}-win-x64-{Guid.NewGuid():N}.zip");
        var mirrors = new List<string>();
        string? customMirror = Environment.GetEnvironmentVariable("DSH_CONTROL_NODE_MIRROR");
        if (!string.IsNullOrWhiteSpace(customMirror))
        {
            mirrors.Add(customMirror.Trim().TrimEnd('/'));
        }

        mirrors.Add("https://nodejs.org/dist");
        mirrors.Add("https://npmmirror.com/mirrors/node");
        mirrors.Add("https://mirrors.ustc.edu.cn/node");
        mirrors.Add("https://mirrors.tuna.tsinghua.edu.cn/nodejs-release");

        Exception? lastError = null;
        bool downloaded = false;
        foreach (string mirror in mirrors.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            string url = $"{mirror}/{target.Version}/node-{target.Version}-win-x64.zip";
            progress?.Report($"正在下载 Node.js {target.Version}：{url}");
            try
            {
                if (File.Exists(zipPath))
                {
                    File.Delete(zipPath);
                }

                DownloadFile(client, url, zipPath, progress, ct, $"Node.js {target.Version}");
                downloaded = true;
                break;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                lastError = ex;
                progress?.Report($"该下载源不可用（{ex.Message}），尝试下一个下载源…");
            }
        }

        if (!downloaded)
        {
            throw new InvalidOperationException(
                $"无法下载 Node.js {target.Version}，所有下载源均不可用。" +
                (lastError is null ? "" : " 最后一个错误：" + lastError.Message),
                lastError);
        }

        string staging = Path.Combine(nodeRoot, ".staging-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        try
        {
            progress?.Report("正在解压 Node.js…");
            ZipFile.ExtractToDirectory(zipPath, staging, overwriteFiles: true);
            string? nodeExe = Directory
                .EnumerateFiles(staging, "node.exe", SearchOption.AllDirectories)
                .FirstOrDefault();
            if (nodeExe is null)
            {
                throw new InvalidOperationException("Node.js 压缩包中未找到 node.exe。");
            }

            string sourceDir = Path.GetDirectoryName(nodeExe)!;
            string tempTarget = targetDir + ".tmp-" + Guid.NewGuid().ToString("N");
            if (string.Equals(Path.GetFullPath(sourceDir), Path.GetFullPath(staging),
                    StringComparison.OrdinalIgnoreCase))
            {
                Directory.Move(staging, tempTarget);
                staging = "";
            }
            else
            {
                Directory.Move(sourceDir, tempTarget);
            }

            if (Directory.Exists(targetDir))
            {
                Directory.Delete(targetDir, recursive: true);
            }

            Directory.Move(tempTarget, targetDir);
            progress?.Report($"Node.js 已解压到：{targetDir}");
            return Path.Combine(targetDir, "node.exe");
        }
        finally
        {
            if (staging.Length > 0 && Directory.Exists(staging))
            {
                try
                {
                    Directory.Delete(staging, recursive: true);
                }
                catch
                {
                    // Cleanup is best effort.
                }
            }

            try
            {
                if (File.Exists(zipPath))
                {
                    File.Delete(zipPath);
                }
            }
            catch
            {
                // Cleanup is best effort.
            }
        }
    }

    private static string EnsurePnpm(
        string nodeExe,
        string runtimeRoot,
        IProgress<string>? progress,
        CancellationToken ct)
    {
        string toolsDir = Path.Combine(runtimeRoot, "tools");
        string managed = Path.Combine(toolsDir, "node_modules", ".bin", "pnpm.cmd");
        if (File.Exists(managed))
        {
            return managed;
        }

        string? systemPnpm = FindInPath("pnpm.cmd") ?? FindInPath("pnpm");
        if (systemPnpm is not null)
        {
            progress?.Report("使用已安装的 pnpm：" + systemPnpm);
            return systemPnpm;
        }

        progress?.Report("未找到 pnpm，正在安装 pnpm 到托管运行时…");
        using HttpClient client = CreateHttpClient(TimeSpan.FromSeconds(60));
        string version = FetchPnpmVersion(client, ct);
        Directory.CreateDirectory(toolsDir);
        RunNpm(
            nodeExe,
            toolsDir,
            new[]
            {
                "install",
                "--prefix",
                toolsDir,
                "--no-audit",
                "--no-fund",
                "--loglevel=error",
                $"pnpm@{version}",
            },
            progress,
            ct,
            "安装 pnpm",
            timeoutMinutes: 20);

        if (File.Exists(managed))
        {
            return managed;
        }

        string fallback = Path.Combine(toolsDir, "node_modules", "pnpm", "bin", "pnpm.cmd");
        if (File.Exists(fallback))
        {
            return fallback;
        }

        throw new InvalidOperationException("pnpm 安装完成但未找到可执行文件：" + managed);
    }

    private static string ResolvePnpmForPlugin(
        string nodeExe,
        string runtimeRoot,
        IProgress<string>? progress,
        CancellationToken ct)
    {
        string managed = Path.Combine(runtimeRoot, "tools", "node_modules", ".bin", "pnpm.cmd");
        if (File.Exists(managed))
        {
            return managed;
        }

        string? systemPnpm = FindInPath("pnpm.cmd") ?? FindInPath("pnpm");
        if (systemPnpm is not null)
        {
            progress?.Report("使用已安装的 pnpm：" + systemPnpm);
            return systemPnpm;
        }

        return EnsurePnpm(nodeExe, runtimeRoot, progress, ct);
    }

    private static string FetchPnpmVersion(HttpClient client, CancellationToken ct)
    {
        string json = GetString(client, "https://registry.npmjs.org/pnpm/latest", ct);
        using JsonDocument document = JsonDocument.Parse(json);
        string version = document.RootElement.TryGetProperty("version", out JsonElement element)
            ? element.GetString() ?? ""
            : "";
        if (string.IsNullOrWhiteSpace(version))
        {
            throw new InvalidOperationException("npm registry 未返回 pnpm 的版本号。");
        }

        return version;
    }

    private static void InstallMarketWith(
        string nodeExe,
        string dshBin,
        string workingDirectory,
        string pnpmBinDir,
        DshConfig config,
        IProgress<string>? progress,
        CancellationToken ct)
    {
        string profile = ConfigTransfer.GetProfileName(config);
        string dshHome = ConfigTransfer.GetDshHome(config);
        string nodeDir = Path.GetDirectoryName(nodeExe)!;
        string pathPrefix = nodeDir + Path.PathSeparator + pnpmBinDir;

        progress?.Report($"正在安装 DSH 插件市场 {MarketPackage}（profile：{profile}）…");
        RunProcess(
            nodeExe,
            new[] { dshBin, "plugin", "--profile", profile, "add", MarketPackage },
            workingDirectory,
            pathPrefix,
            dshHome,
            progress,
            ct,
            "安装插件市场 dshmarket",
            timeoutMinutes: 30);
        progress?.Report($"DSH 插件市场 {MarketPackage} 安装完成。");
    }

    private static string? ReadInstalledVersion(string packageJsonPath)
    {
        try
        {
            if (!File.Exists(packageJsonPath))
            {
                return null;
            }

            using JsonDocument document = JsonDocument.Parse(File.ReadAllText(packageJsonPath));
            return document.RootElement.TryGetProperty("version", out JsonElement element)
                ? element.GetString()
                : null;
        }
        catch
        {
            return null;
        }
    }

    private static string? GetNodeVersion(string nodeExe)
    {
        try
        {
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = nodeExe,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = new UTF8Encoding(false),
                    StandardErrorEncoding = new UTF8Encoding(false),
                },
            };
            process.StartInfo.ArgumentList.Add("--version");
            process.Start();
            string output = process.StandardOutput.ReadToEnd().Trim();
            process.WaitForExit(10_000);
            return process.HasExited && process.ExitCode == 0 && output.Length > 0 ? output : null;
        }
        catch
        {
            return null;
        }
    }

    // ---------------------------------------------------------------------
    // Locating an already installed DSH (for plugin-only installation)
    // ---------------------------------------------------------------------

    private sealed class DshCommandTarget
    {
        public required string FileName { get; init; }

        public List<string> PrefixArguments { get; init; } = new();

        public string? ShimPath { get; init; }

        public string? ScriptPath { get; init; }

        public required string NodeExe { get; init; }

        public required string Display { get; init; }
    }

    private static DshCommandTarget ResolveDshCommand(DshConfig config)
    {
        string? configuredScript = (config.DshScriptPath ?? "").Trim();
        if (configuredScript.Length > 0)
        {
            string script = configuredScript;
            if (!Path.IsPathRooted(script))
            {
                script = Path.GetFullPath(script);
            }

            if (!File.Exists(script))
            {
                throw new FileNotFoundException("配置的 DSH 脚本不存在：" + script);
            }

            return BuildTargetForScript(script, config);
        }

        string? shim = FindInPath("dsh.cmd") ?? FindInPath("dsh.bat");
        if (shim is not null)
        {
            string prefix = Path.GetDirectoryName(shim)!;
            string js = Path.Combine(prefix, "node_modules", "@deepseek-ai", "dsh", "lib", "bin.js");
            if (File.Exists(js))
            {
                string? localNode = File.Exists(Path.Combine(prefix, "node.exe"))
                    ? Path.Combine(prefix, "node.exe")
                    : null;
                return BuildJavaScriptTarget(js, config, localNode);
            }

            string node = ResolveNodeExe(config.NodePath, localNode: null);
            return new DshCommandTarget
            {
                FileName = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe",
                ShimPath = shim,
                NodeExe = node,
                Display = shim,
            };
        }

        string? exe = FindInPath("dsh.exe");
        if (exe is not null)
        {
            string node = ResolveNodeExe(config.NodePath, localNode: null);
            return new DshCommandTarget
            {
                FileName = exe,
                NodeExe = node,
                Display = exe,
            };
        }

        string npmPrefix = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "npm");
        string npmJs = Path.Combine(npmPrefix, "node_modules", "@deepseek-ai", "dsh", "lib", "bin.js");
        if (File.Exists(npmJs))
        {
            string? localNode = File.Exists(Path.Combine(npmPrefix, "node.exe"))
                ? Path.Combine(npmPrefix, "node.exe")
                : null;
            return BuildJavaScriptTarget(npmJs, config, localNode);
        }

        string? ps1 = FindInPath("dsh.ps1");
        if (ps1 is not null)
        {
            return BuildTargetForScript(ps1, config);
        }

        throw new FileNotFoundException(
            "未找到 DSH。请先使用“一键部署 DSH”，或在 dsh-control.json 中配置 DshScriptPath。");
    }

    private static DshCommandTarget BuildTargetForScript(string script, DshConfig config)
    {
        string extension = Path.GetExtension(script).ToLowerInvariant();
        return extension switch
        {
            ".js" or ".mjs" or ".cjs" => BuildJavaScriptTarget(script, config, localNode: null),
            ".cmd" or ".bat" => new DshCommandTarget
            {
                FileName = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe",
                ShimPath = script,
                NodeExe = ResolveNodeExe(config.NodePath, localNode: null),
                Display = script,
            },
            ".ps1" => new DshCommandTarget
            {
                FileName = FindInPath("powershell.exe") ?? "powershell.exe",
                PrefixArguments = new List<string>
                {
                    "-NoLogo", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", script,
                },
                NodeExe = ResolveNodeExe(config.NodePath, localNode: null),
                Display = script,
            },
            _ => new DshCommandTarget
            {
                FileName = script,
                NodeExe = ResolveNodeExe(config.NodePath, localNode: null),
                Display = script,
            },
        };
    }

    private static DshCommandTarget BuildJavaScriptTarget(string script, DshConfig config, string? localNode)
    {
        string node = ResolveNodeExe(config.NodePath, localNode);
        return new DshCommandTarget
        {
            FileName = node,
            PrefixArguments = new List<string> { script },
            ScriptPath = script,
            NodeExe = node,
            Display = Quote(node) + " " + Quote(script),
        };
    }

    private static string ResolveNodeExe(string? configuredNodePath, string? localNode)
    {
        if (!string.IsNullOrWhiteSpace(configuredNodePath))
        {
            string configured = configuredNodePath.Trim();
            if (File.Exists(configured))
            {
                return Path.GetFullPath(configured);
            }

            throw new FileNotFoundException("配置的 Node 路径不存在：" + configured);
        }

        if (!string.IsNullOrWhiteSpace(localNode) && File.Exists(localNode))
        {
            return Path.GetFullPath(localNode);
        }

        return FindInPath("node.exe")
               ?? FindInPath("node")
               ?? throw new FileNotFoundException(
                   "未找到 node.exe。请先使用“一键部署 DSH”，或安装 Node.js 并在 dsh-control.json 中填写 NodePath。");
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

    // ---------------------------------------------------------------------
    // Process, network and file helpers
    // ---------------------------------------------------------------------

    private static HttpClient CreateHttpClient(TimeSpan timeout)
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            ConnectTimeout = TimeSpan.FromSeconds(30),
        };
        var client = new HttpClient(handler) { Timeout = timeout };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("DshControl/1.2");
        return client;
    }

    private static string GetString(HttpClient client, string url, CancellationToken ct)
    {
        using HttpResponseMessage response = client
            .GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct)
            .GetAwaiter()
            .GetResult();
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(
                $"请求 {url} 失败：HTTP {(int)response.StatusCode} {response.ReasonPhrase}");
        }

        return response.Content.ReadAsStringAsync(ct).GetAwaiter().GetResult();
    }

    private static void DownloadFile(
        HttpClient client,
        string url,
        string destination,
        IProgress<string>? progress,
        CancellationToken ct,
        string label)
    {
        using HttpResponseMessage response = client
            .GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct)
            .GetAwaiter()
            .GetResult();
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(
                $"下载 {label} 失败：HTTP {(int)response.StatusCode} {response.ReasonPhrase}");
        }

        long total = response.Content.Headers.ContentLength ?? -1;
        using Stream source = response.Content.ReadAsStreamAsync(ct).GetAwaiter().GetResult();
        using var destinationStream = new FileStream(
            destination,
            FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            1 << 16,
            FileOptions.SequentialScan);

        byte[] buffer = new byte[1 << 17];
        long read = 0;
        long lastReportedBytes = 0;
        int lastPercent = -1;
        while (true)
        {
            int count = source.ReadAsync(buffer, 0, buffer.Length, ct).GetAwaiter().GetResult();
            if (count <= 0)
            {
                break;
            }

            destinationStream.Write(buffer, 0, count);
            read += count;
            int percent = total > 0 ? (int)(read * 100 / total) : -1;
            bool reportByPercent = percent >= 0 && percent >= lastPercent + 10;
            bool reportByBytes = percent < 0 && read - lastReportedBytes >= 8L * 1024 * 1024;
            if (reportByPercent || reportByBytes)
            {
                lastPercent = percent;
                lastReportedBytes = read;
                progress?.Report(
                    $"  {label} 已下载 {FormatSize(read)}" +
                    (total > 0 ? $" / {FormatSize(total)}（{percent}%）" : ""));
            }
        }

        destinationStream.Flush();
        progress?.Report($"  {label} 下载完成（{FormatSize(read)}）。");
    }

    private static string FormatSize(long bytes)
    {
        if (bytes < 1024)
        {
            return $"{bytes} B";
        }

        if (bytes < 1024L * 1024)
        {
            return $"{bytes / 1024.0:0.0} KB";
        }

        if (bytes < 1024L * 1024 * 1024)
        {
            return $"{bytes / (1024.0 * 1024):0.0} MB";
        }

        return $"{bytes / (1024.0 * 1024 * 1024):0.00} GB";
    }

    private static void RunNpm(
        string nodeExe,
        string workingDirectory,
        IReadOnlyList<string> npmArguments,
        IProgress<string>? progress,
        CancellationToken ct,
        string description,
        int timeoutMinutes)
    {
        string nodeDir = Path.GetDirectoryName(nodeExe)!;
        string npmCli = Path.Combine(nodeDir, "node_modules", "npm", "bin", "npm-cli.js");
        if (File.Exists(npmCli))
        {
            var args = new List<string> { npmCli };
            args.AddRange(npmArguments);
            RunProcess(nodeExe, args, workingDirectory, nodeDir, null, progress, ct, description, timeoutMinutes);
            return;
        }

        string npmCmd = FindInPath("npm.cmd")
                        ?? throw new InvalidOperationException("未找到 npm（npm-cli.js 与 npm.cmd 均不可用）。");
        string commandLine = Quote(npmCmd) + " " + string.Join(" ", npmArguments.Select(Quote));
        RunCmd(commandLine, workingDirectory, nodeDir, null, progress, ct, description, timeoutMinutes);
    }

    private static void RunProcess(
        string fileName,
        IReadOnlyList<string> args,
        string workingDirectory,
        string? pathPrefix,
        string? dshHome,
        IProgress<string>? progress,
        CancellationToken ct,
        string description,
        int timeoutMinutes)
    {
        ProcessStartInfo psi = CreateProcessStartInfo(fileName, workingDirectory, pathPrefix, dshHome);
        foreach (string arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        RunProcessCore(psi, progress, ct, description, timeoutMinutes);
    }

    private static void RunCmd(
        string commandLine,
        string workingDirectory,
        string? pathPrefix,
        string? dshHome,
        IProgress<string>? progress,
        CancellationToken ct,
        string description,
        int timeoutMinutes)
    {
        string comspec = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe";
        ProcessStartInfo psi = CreateProcessStartInfo(comspec, workingDirectory, pathPrefix, dshHome);
        psi.Arguments = "/d /s /c \"" + commandLine + "\"";
        RunProcessCore(psi, progress, ct, description, timeoutMinutes);
    }

    private static ProcessStartInfo CreateProcessStartInfo(
        string fileName,
        string workingDirectory,
        string? pathPrefix,
        string? dshHome)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
        };

        if (!string.IsNullOrWhiteSpace(pathPrefix))
        {
            string currentPath = Environment.GetEnvironmentVariable("PATH") ?? "";
            psi.Environment["PATH"] = pathPrefix.TrimEnd(Path.PathSeparator) +
                                      Path.PathSeparator + currentPath;
        }

        if (!string.IsNullOrWhiteSpace(dshHome))
        {
            psi.Environment["DSH_HOME"] = dshHome;
        }

        return psi;
    }

    private static void RunProcessCore(
        ProcessStartInfo psi,
        IProgress<string>? progress,
        CancellationToken ct,
        string description,
        int timeoutMinutes)
    {
        var tail = new Queue<string>();
        void OnLine(string? line)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                return;
            }

            string trimmed = line.TrimEnd();
            lock (tail)
            {
                tail.Enqueue(trimmed);
                while (tail.Count > 60)
                {
                    tail.Dequeue();
                }
            }

            progress?.Report("  " + trimmed);
        }

        using var process = new Process { StartInfo = psi };
        process.OutputDataReceived += (_, e) => OnLine(e.Data);
        process.ErrorDataReceived += (_, e) => OnLine(e.Data);
        if (!process.Start())
        {
            throw new InvalidOperationException($"无法启动：{description}");
        }

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromMinutes(timeoutMinutes));
        try
        {
            process.WaitForExitAsync(timeoutCts.Token).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch
            {
                // Best effort.
            }

            throw new InvalidOperationException($"{description} 已取消或超时。");
        }

        process.WaitForExit();
        if (process.ExitCode != 0)
        {
            string[] lines;
            lock (tail)
            {
                lines = tail.ToArray();
            }

            string detail = lines.Length > 0 ? "\n" + string.Join("\n", lines) : "";
            throw new InvalidOperationException(
                $"{description} 失败（退出码 {process.ExitCode}）。{detail}");
        }
    }

    private static string Quote(string value)
    {
        return "\"" + value.Replace("\"", "\\\"") + "\"";
    }

    // ---------------------------------------------------------------------
    // Minimal semver range support for Node engines fields
    // ---------------------------------------------------------------------

    private static readonly Regex ComparatorRegex = new(
        @"^(>=|<=|>|<|=|\^|~)?v?(\d+)(?:\.(\d+|x|X|\*))?(?:\.(\d+|x|X|\*))?$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static bool NodeSatisfies(SemVer version, string? range)
    {
        if (string.IsNullOrWhiteSpace(range) || range.Trim() == "*")
        {
            return true;
        }

        foreach (string alternative in range.Split("||"))
        {
            string trimmedAlternative = alternative.Trim();
            if (trimmedAlternative.Length == 0)
            {
                continue;
            }

            bool matches = true;
            foreach (string token in trimmedAlternative.Split(
                         ' ',
                         StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (!MatchesComparator(version, token))
                {
                    matches = false;
                    break;
                }
            }

            if (matches)
            {
                return true;
            }
        }

        return false;
    }

    private static bool MatchesComparator(SemVer version, string token)
    {
        Match match = ComparatorRegex.Match(token);
        if (!match.Success)
        {
            return false;
        }

        string op = match.Groups[1].Value;
        int major = int.Parse(match.Groups[2].Value);
        bool minorWildcard = !match.Groups[3].Success || IsWildcard(match.Groups[3].Value);
        bool patchWildcard = !match.Groups[4].Success || IsWildcard(match.Groups[4].Value);
        int minor = minorWildcard ? 0 : int.Parse(match.Groups[3].Value);
        int patch = patchWildcard ? 0 : int.Parse(match.Groups[4].Value);
        var baseVersion = new SemVer(major, minor, patch);
        int comparison = version.CompareTo(baseVersion);

        switch (op)
        {
            case ">=":
                return comparison >= 0;
            case ">":
                return comparison > 0;
            case "<=":
                return comparison <= 0;
            case "<":
                return comparison < 0;
            case "=":
            case "":
                if (minorWildcard)
                {
                    return version.Major == major;
                }

                if (patchWildcard)
                {
                    return version.Major == major && version.Minor == minor;
                }

                return comparison == 0;
            case "^":
                if (comparison < 0)
                {
                    return false;
                }

                if (major > 0)
                {
                    return version.CompareTo(new SemVer(major + 1, 0, 0)) < 0;
                }

                if (minor > 0)
                {
                    return version.CompareTo(new SemVer(0, minor + 1, 0)) < 0;
                }

                return version.CompareTo(new SemVer(0, 0, patch + 1)) < 0;
            case "~":
                return comparison >= 0 &&
                       version.CompareTo(new SemVer(major, minor + 1, 0)) < 0;
            default:
                return false;
        }
    }

    private static bool IsWildcard(string value)
    {
        return value is "x" or "X" or "*";
    }

    private readonly struct SemVer : IComparable<SemVer>
    {
        public int Major { get; }

        public int Minor { get; }

        public int Patch { get; }

        public SemVer(int major, int minor, int patch)
        {
            Major = major;
            Minor = minor;
            Patch = patch;
        }

        public int CompareTo(SemVer other)
        {
            int result = Major.CompareTo(other.Major);
            if (result != 0)
            {
                return result;
            }

            result = Minor.CompareTo(other.Minor);
            return result != 0 ? result : Patch.CompareTo(other.Patch);
        }

        public static bool TryParse(string text, out SemVer version)
        {
            version = default;
            string value = text.Trim();
            if (value.StartsWith("v", StringComparison.OrdinalIgnoreCase))
            {
                value = value[1..];
            }

            int suffix = value.IndexOfAny(new[] { '-', '+' });
            if (suffix >= 0)
            {
                value = value[..suffix];
            }

            string[] parts = value.Split('.');
            if (parts.Length < 2 || parts.Length > 3)
            {
                return false;
            }

            if (!int.TryParse(parts[0], out int major) || !int.TryParse(parts[1], out int minor))
            {
                return false;
            }

            int patch = 0;
            if (parts.Length == 3 && !int.TryParse(parts[2], out patch))
            {
                return false;
            }

            version = new SemVer(major, minor, patch);
            return true;
        }
    }
}
