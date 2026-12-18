using System.Diagnostics;
using System.Text;

namespace DshControl;

/// <summary>Resolves how to start the installed DSH CLI without opening a console window.</summary>
public sealed class LaunchPlan
{
    public required string FileName { get; init; }

    public List<string> Arguments { get; init; } = new();

    /// <summary>Used for cmd.exe wrappers where ArgumentList quoting is not suitable.</summary>
    public string? RawArguments { get; init; }

    public required string WorkingDirectory { get; init; }

    public required string DisplayCommand { get; init; }

    public ProcessStartInfo CreateStartInfo()
    {
        var psi = new ProcessStartInfo
        {
            FileName = FileName,
            WorkingDirectory = WorkingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
        };

        if (RawArguments is not null)
        {
            psi.Arguments = RawArguments;
        }
        else
        {
            foreach (string argument in Arguments)
            {
                psi.ArgumentList.Add(argument);
            }
        }

        return psi;
    }

    public static LaunchPlan Resolve(DshConfig config)
    {
        string workingDirectory;
        try
        {
            workingDirectory = Path.GetFullPath(config.WorkingDirectory);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"工作目录无效：{config.WorkingDirectory}（{ex.Message}）");
        }

        if (!Directory.Exists(workingDirectory))
        {
            throw new DirectoryNotFoundException($"工作目录不存在：{workingDirectory}");
        }

        List<string> dshArgs = config.DshArgs.Count > 0
            ? config.DshArgs
            : new List<string> { "web", "--no-open" };

        if (!string.IsNullOrWhiteSpace(config.DshScriptPath))
        {
            string script = config.DshScriptPath;
            if (!Path.IsPathRooted(script))
            {
                script = Path.GetFullPath(script);
            }
            if (!File.Exists(script))
            {
                throw new FileNotFoundException($"配置的 DSH 脚本不存在：{script}");
            }
            return PlanForScript(script, dshArgs, workingDirectory, config.NodePath);
        }

        // Standard npm global layout on Windows: <prefix>\dsh.cmd + <prefix>\node_modules\@deepseek-ai\dsh\lib\bin.js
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
                return PlanForJavaScript(js, dshArgs, workingDirectory, config.NodePath, localNode);
            }

            // If the shim exists but the standard layout is not found, let cmd.exe resolve it.
            return PlanForCmd(shim, dshArgs, workingDirectory);
        }

        string? exe = FindInPath("dsh.exe");
        if (exe is not null)
        {
            return PlanForExecutable(exe, dshArgs, workingDirectory);
        }

        // PATH may omit the npm prefix in some shells; still look in the default per-user npm root.
        string npmPrefix = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "npm");
        string npmJs = Path.Combine(npmPrefix, "node_modules", "@deepseek-ai", "dsh", "lib", "bin.js");
        if (File.Exists(npmJs))
        {
            string? localNode = File.Exists(Path.Combine(npmPrefix, "node.exe"))
                ? Path.Combine(npmPrefix, "node.exe")
                : null;
            return PlanForJavaScript(npmJs, dshArgs, workingDirectory, config.NodePath, localNode);
        }

        string? ps1 = FindInPath("dsh.ps1");
        if (ps1 is not null)
        {
            return PlanForPowerShell(ps1, dshArgs, workingDirectory);
        }

        throw new FileNotFoundException(
            "未找到 DSH。请确认已全局安装 @deepseek-ai/dsh 且 dsh 在 PATH 中，或在 dsh-control.json 中填写 DshScriptPath。");
    }

    private static LaunchPlan PlanForScript(
        string script,
        List<string> dshArgs,
        string workingDirectory,
        string configuredNodePath)
    {
        string extension = Path.GetExtension(script).ToLowerInvariant();
        return extension switch
        {
            ".js" or ".mjs" or ".cjs" => PlanForJavaScript(
                script,
                dshArgs,
                workingDirectory,
                configuredNodePath,
                localNode: null),
            ".cmd" or ".bat" => PlanForCmd(script, dshArgs, workingDirectory),
            ".ps1" => PlanForPowerShell(script, dshArgs, workingDirectory),
            _ => PlanForExecutable(script, dshArgs, workingDirectory),
        };
    }

    private static LaunchPlan PlanForJavaScript(
        string script,
        List<string> dshArgs,
        string workingDirectory,
        string configuredNodePath,
        string? localNode)
    {
        string node = ResolveNode(configuredNodePath, localNode);
        var args = new List<string> { script };
        args.AddRange(dshArgs);
        return new LaunchPlan
        {
            FileName = node,
            Arguments = args,
            WorkingDirectory = workingDirectory,
            DisplayCommand = Quote(node) + " " + Quote(script) + " " + JoinForDisplay(dshArgs),
        };
    }

    private static LaunchPlan PlanForCmd(string shim, List<string> dshArgs, string workingDirectory)
    {
        string comspec = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe";
        string command = Quote(shim) + (dshArgs.Count > 0 ? " " + JoinForDisplay(dshArgs) : "");
        return new LaunchPlan
        {
            FileName = comspec,
            RawArguments = "/d /s /c \"" + command + "\"",
            WorkingDirectory = workingDirectory,
            DisplayCommand = Quote(shim) + " " + JoinForDisplay(dshArgs),
        };
    }

    private static LaunchPlan PlanForPowerShell(string script, List<string> dshArgs, string workingDirectory)
    {
        string powershell = FindInPath("powershell.exe") ?? "powershell.exe";
        var args = new List<string>
        {
            "-NoLogo",
            "-NoProfile",
            "-ExecutionPolicy",
            "Bypass",
            "-File",
            script,
        };
        args.AddRange(dshArgs);
        return new LaunchPlan
        {
            FileName = powershell,
            Arguments = args,
            WorkingDirectory = workingDirectory,
            DisplayCommand = Quote(powershell) + " " + Quote(script) + " " + JoinForDisplay(dshArgs),
        };
    }

    private static LaunchPlan PlanForExecutable(string executable, List<string> dshArgs, string workingDirectory)
    {
        return new LaunchPlan
        {
            FileName = executable,
            Arguments = new List<string>(dshArgs),
            WorkingDirectory = workingDirectory,
            DisplayCommand = Quote(executable) + " " + JoinForDisplay(dshArgs),
        };
    }

    private static string ResolveNode(string configuredNodePath, string? localNode)
    {
        if (!string.IsNullOrWhiteSpace(configuredNodePath))
        {
            if (!File.Exists(configuredNodePath))
            {
                throw new FileNotFoundException($"配置的 Node 路径不存在：{configuredNodePath}");
            }
            return configuredNodePath;
        }

        if (localNode is not null && File.Exists(localNode))
        {
            return localNode;
        }

        return FindInPath("node.exe")
               ?? FindInPath("node")
               ?? throw new FileNotFoundException("未找到 node.exe，请安装 Node.js 或在 dsh-control.json 中填写 NodePath。");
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

    private static string JoinForDisplay(IEnumerable<string> args)
    {
        return string.Join(" ", args.Select(QuoteForCmdIfNeeded));
    }

    private static string QuoteForCmdIfNeeded(string value)
    {
        if (value.Length == 0 || value.Any(char.IsWhiteSpace) || value.Contains('"'))
        {
            return Quote(value.Replace("\"", "\\\""));
        }
        return value;
    }

    private static string Quote(string value) => "\"" + value + "\"";
}
