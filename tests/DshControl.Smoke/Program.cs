using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Windows.Forms;
using DshControl;

Console.OutputEncoding = new UTF8Encoding(false);
int failures = 0;

void Check(bool condition, string message)
{
    Console.WriteLine((condition ? "PASS  " : "FAIL  ") + message);
    if (!condition)
    {
        failures++;
    }
}

async Task<bool> WaitForState(
    DshController controller,
    DshState target,
    TimeSpan timeout,
    DshState? abortOn = null)
{
    var watch = Stopwatch.StartNew();
    while (watch.Elapsed < timeout)
    {
        if (controller.State == target)
        {
            return true;
        }
        if (abortOn is not null && controller.State == abortOn)
        {
            return false;
        }
        await Task.Delay(100);
    }
    return controller.State == target;
}

bool IsPortOpen(int port)
{
    try
    {
        using var client = new TcpClient();
        Task connect = client.ConnectAsync("127.0.0.1", port);
        return connect.Wait(TimeSpan.FromMilliseconds(600)) && client.Connected;
    }
    catch
    {
        return false;
    }
}

string workspace = @"D:\doc\deepseek-harness\default-workspace";
string? testHomeOverride = Environment.GetEnvironmentVariable("DSH_CONTROL_TEST_HOME");
string tempRoot = string.IsNullOrWhiteSpace(testHomeOverride)
    ? Path.Combine(Path.GetTempPath(), "dsh-control-smoke")
    : testHomeOverride;
string dshHome = Path.Combine(tempRoot, "dsh-home");
Directory.CreateDirectory(dshHome);
Environment.SetEnvironmentVariable("DSH_HOME", dshHome);
Environment.SetEnvironmentVariable("DSH_PROFILE_DIR", Path.Combine(dshHome, "profiles", "web"));
Console.WriteLine($"DSH_HOME = {dshHome}");

const int testPort = 3199;
var config = new DshConfig
{
    WorkingDirectory = workspace,
    DshArgs = new List<string> { "web", "--no-open", "--port", testPort.ToString() },
    DshUrl = $"http://127.0.0.1:{testPort}",
};

var controller = new DshController(config);
var logLines = new List<string>();
controller.LogReceived += entry =>
{
    string line = $"[{entry.Time:HH:mm:ss}] [{entry.Level}] {entry.Message}";
    lock (logLines)
    {
        logLines.Add(line);
    }
    Console.WriteLine("LOG   " + line);
};
controller.StateChanged += state => Console.WriteLine("STATE " + state);
controller.StartMonitoring();

await controller.StartAsync();
Check(await WaitForState(controller, DshState.Running, TimeSpan.FromSeconds(90), abortOn: DshState.Stopped),
    "DSH reaches Running state");
Check(controller.CurrentProcessId is not null, "controller owns a DSH process");
Check(controller.ActiveUrl is not null && controller.ActiveUrl.Contains("token=", StringComparison.Ordinal),
    "tokenized DSH Web URL is captured from output");

int? firstPid = controller.CurrentProcessId;
if (firstPid is int pid)
{
    try
    {
        var process = Process.GetProcessById(pid);
        process.Refresh();
        Check(process.MainWindowHandle == IntPtr.Zero, "DSH main process has no visible console window");
    }
    catch (Exception ex)
    {
        Check(false, "can inspect DSH process: " + ex.Message);
    }
}

using (var http = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(3) })
{
    try
    {
        using HttpResponseMessage response = await http.GetAsync(config.DshUrl);
        Check((int)response.StatusCode < 500, $"HTTP endpoint responds ({(int)response.StatusCode})");
    }
    catch (Exception ex)
    {
        Check(false, "HTTP endpoint responds: " + ex.Message);
    }
}

await controller.RestartAsync();
Check(await WaitForState(controller, DshState.Running, TimeSpan.FromSeconds(90), abortOn: DshState.Stopped),
    "DSH reaches Running state after restart");
int? secondPid = controller.CurrentProcessId;
Check(secondPid is not null && secondPid != firstPid, "restart replaces the DSH process");

await controller.StopAsync();
Check(controller.State == DshState.Stopped, "controller reports Stopped after StopAsync");
await Task.Delay(300);
Check(controller.CurrentProcessId is null, "controller releases the DSH process");
Check(!IsPortOpen(testPort), "DSH port is closed after stop");

bool sawReady;
bool sawClosed;
lock (logLines)
{
    sawReady = logLines.Any(l => l.Contains("DSH Web 服务已就绪", StringComparison.Ordinal));
    sawClosed = logLines.Any(l => l.Contains("DSH 已关闭", StringComparison.Ordinal));
}
Check(sawReady, "logs contain web-ready message");
Check(sawClosed, "logs contain stop message");

controller.Dispose();

// Auto-start registry command (uses a throw-away value name and removes it again).
string testValueName = "DshControlTest_" + Guid.NewGuid().ToString("N");
string exe = Environment.ProcessPath!;
string defaultConfig = Path.Combine(tempRoot, "default.json");
string customConfig = Path.Combine(tempRoot, "custom config.json");
string builtCommand = AutoStartManager.BuildCommand(exe, customConfig, defaultConfig);
Check(builtCommand.Contains("--autostart", StringComparison.Ordinal) &&
      builtCommand.Contains("--config", StringComparison.Ordinal) &&
      builtCommand.Contains("custom config.json", StringComparison.Ordinal),
    "auto-start command includes --autostart and quoted custom --config");
try
{
    AutoStartManager.SetEnabled(true, exe, customConfig, defaultConfig, testValueName);
    Check(AutoStartManager.IsEnabled(testValueName), "auto-start registry value can be created");
    string? command = AutoStartManager.GetCommand(testValueName);
    Check(command is not null && command.Contains("--autostart", StringComparison.Ordinal) &&
          command.Contains("--config", StringComparison.Ordinal),
        "auto-start command includes --autostart and custom --config");
    AutoStartManager.SetEnabled(false, exe, customConfig, defaultConfig, testValueName);
    Check(!AutoStartManager.IsEnabled(testValueName), "auto-start registry value can be removed");
}
catch (UnauthorizedAccessException ex)
{
    Console.WriteLine("SKIP  auto-start registry write is denied in this test environment: " + ex.Message);
}
catch (System.Security.SecurityException ex)
{
    Console.WriteLine("SKIP  auto-start registry write is denied in this test environment: " + ex.Message);
}
catch (Exception ex)
{
    Check(false, "auto-start registry test: " + ex.Message);
}

// Detect an independently running DSH without taking ownership of it.
var externalConfig = new DshConfig
{
    WorkingDirectory = workspace,
    DshArgs = new List<string> { "web", "--no-open" },
    DshUrl = "http://127.0.0.1:3080",
};
var externalController = new DshController(externalConfig);
externalController.LogReceived += entry => Console.WriteLine($"[external] [{entry.Level}] {entry.Message}");
externalController.StartMonitoring();
bool externalDetected = await WaitForState(externalController, DshState.External, TimeSpan.FromSeconds(12));
if (externalDetected)
{
    Check(true, "externally running DSH is detected as External");
    await externalController.StopAsync();
    Check(externalController.State == DshState.External, "StopAsync does not take over or kill an external DSH");
}
else
{
    Console.WriteLine("SKIP  no external DSH on port 3080; external detection not exercised");
}
externalController.Dispose();

// ---------------------------------------------------------------------------
// Config export / import
// ---------------------------------------------------------------------------
string transferRoot = Path.Combine(tempRoot, "config-transfer");
if (Directory.Exists(transferRoot))
{
    Directory.Delete(transferRoot, recursive: true);
}
Directory.CreateDirectory(transferRoot);

void WriteText(string path, string content)
{
    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
    File.WriteAllText(path, content);
}

string fakeHome = Path.Combine(transferRoot, "home-a");
string fakeProfile = Path.Combine(fakeHome, "profiles", "web");
WriteText(Path.Combine(fakeProfile, "package.json"),
    """
    {
      "name": "dsh-profile-web",
      "dependencies": {
        "@test/plugin": "1.0.0",
        "dsh-ssh-workspace": "0.4.5"
      },
      "dsh": { "profile": { "bundles": ["@test/plugin", "dsh-ssh-workspace"] } }
    }
    """);
WriteText(Path.Combine(fakeProfile, "cordis.yml"), "plugins: {}");
WriteText(Path.Combine(fakeProfile, "node_modules", "@test", "plugin", "package.json"),
    """{"name":"@test/plugin","version":"1.0.0"}""");
WriteText(Path.Combine(fakeProfile, "node_modules", "@test", "plugin", "index.js"), "module.exports = {};");
WriteText(Path.Combine(fakeProfile, ".plugin-manager", "state.json"), """{"state":"should-not-export"}""");
WriteText(Path.Combine(fakeProfile, ".dsh-market", "state.json"), """{"state":"should-not-export"}""");
WriteText(Path.Combine(fakeHome, "settings.yaml"), "theme: dark");
WriteText(Path.Combine(fakeHome, "dsh-pet", "main-config.jsonc"), """{"pet":"cat"}""");
WriteText(Path.Combine(fakeHome, "storages", "workspace.json"), """{"workspace":"a"}""");
WriteText(Path.Combine(fakeHome, "storages", "cua_permissions_123.json"), """{"allow":true}""");
Directory.CreateDirectory(Path.Combine(fakeHome, "dsh-ssh-workspace"));
WriteText(Path.Combine(fakeHome, ".env"), "SECRET=should-not-export");
WriteText(Path.Combine(fakeHome, ".credentials.yaml"), "token: should-not-export");
WriteText(Path.Combine(fakeHome, "openai-gateway", "api-key"), "sk-should-not-export");
WriteText(Path.Combine(fakeHome, "sessions", "session.jsonl"), "session");
WriteText(Path.Combine(fakeHome, "attachments", "image.png"), "attachment");
WriteText(Path.Combine(fakeHome, "dsh-video-skin.theme.json"), "runtime-state");

string originalDshHomeEnv = Environment.GetEnvironmentVariable("DSH_HOME") ?? "";
Environment.SetEnvironmentVariable("DSH_HOME", fakeHome);

var exportConfig = new DshConfig
{
    WorkingDirectory = workspace,
    DshArgs = new List<string> { "web", "--no-open", "--port", "3201" },
    DshUrl = "http://127.0.0.1:3201",
};
string exportConfigPath = Path.Combine(transferRoot, "controller-a.json");
exportConfig.Save(exportConfigPath);

string exportZip = Path.Combine(transferRoot, "out", "config.zip");
ConfigExportResult exportResult = ConfigTransfer.Export(
    exportConfig,
    exportConfigPath,
    exportZip,
    new ConfigExportOptions { IncludePlugins = true, IncludeControllerConfig = true });
Check(File.Exists(exportZip) && exportResult.Bytes > 0, "config export creates a non-empty zip");
Check(exportResult.IncludesPlugins, "config export includes node_modules when present");
Check(exportResult.IncludesControllerConfig, "config export includes dsh-control.json when requested");
Check(exportResult.FileCount >= 6, "config export reports the exported file count");

using (ZipArchive exported = ZipFile.OpenRead(exportZip))
{
    List<string> names = exported.Entries.Select(e => e.FullName.Replace('\\', '/')).ToList();
    Check(names.Contains("profile/web/package.json"), "export contains profile package.json");
    Check(names.Contains("profile/web/node_modules/@test/plugin/package.json"), "export contains plugin files");
    Check(names.Contains("home/settings.yaml"), "export contains global settings");
    Check(names.Contains("plugin-configs/dsh-pet/main-config.jsonc"), "export contains plugin configuration files");
    Check(names.Contains("plugin-configs/dsh-ssh-workspace/"), "export preserves empty plugin config directories");
    Check(names.Contains("dsh-control.json"), "export contains controller configuration");
    Check(!names.Any(n => n.StartsWith("sessions/", StringComparison.Ordinal) ||
                          n.StartsWith("attachments/", StringComparison.Ordinal)),
        "export excludes sessions and attachments");
    Check(!names.Any(n => n.EndsWith(".env", StringComparison.OrdinalIgnoreCase) ||
                          n.EndsWith(".credentials.yaml", StringComparison.OrdinalIgnoreCase) ||
                          n.EndsWith("openai-gateway/api-key", StringComparison.OrdinalIgnoreCase)),
        "export excludes secret files");
    Check(!names.Any(n => n.Contains(".plugin-manager", StringComparison.Ordinal) ||
                          n.Contains(".dsh-market", StringComparison.Ordinal) ||
                          n.EndsWith("dsh-video-skin.theme.json", StringComparison.OrdinalIgnoreCase)),
        "export excludes plugin-manager, market and runtime state files");
}

ConfigImportPlan plan = ConfigTransfer.Inspect(exportZip);
Check(plan.Profile == "web", "inspect detects the profile");
Check(plan.Layout == "config", "inspect detects the new config layout");
Check(plan.IncludesPlugins, "inspect reports plugin files");
Check(plan.IncludesControllerConfig, "inspect reports controller configuration");
Check(plan.DshHome == fakeHome, "inspect reports the target DSH_HOME from controller configuration");
Check(plan.PluginCount == 2, "inspect reports the dependency count");

string targetHome = Path.Combine(transferRoot, "home-b");
string targetProfile = Path.Combine(targetHome, "profiles", "web");
WriteText(Path.Combine(targetProfile, "package.json"), """{"name":"old-profile","dependencies":{}}""");
WriteText(Path.Combine(targetProfile, "old.txt"), "old-profile-file");
WriteText(Path.Combine(targetProfile, "node_modules", "old-plugin", "package.json"), """{"name":"old-plugin"}""");
WriteText(Path.Combine(targetHome, "settings.yaml"), "theme: old");
WriteText(Path.Combine(targetHome, "dsh-pet", "main-config.jsonc"), """{"pet":"old"}""");
WriteText(Path.Combine(targetHome, "storages", "workspace.json"), """{"workspace":"old"}""");
WriteText(Path.Combine(targetHome, "storages", "keep.json"), """{"keep":true}""");
Environment.SetEnvironmentVariable("DSH_HOME", targetHome);

var importConfig = new DshConfig
{
    WorkingDirectory = workspace,
    DshArgs = new List<string> { "web", "--no-open" },
    DshUrl = "http://127.0.0.1:3080",
};
string importConfigPath = Path.Combine(transferRoot, "controller-b.json");
importConfig.Save(importConfigPath);
string backupDir = Path.Combine(transferRoot, "backups");

ConfigImportResult importResult = ConfigTransfer.Import(
    importConfig,
    importConfigPath,
    exportZip,
    backupDir);
Check(importResult.Profile == "web", "import reports the profile");
Check(importResult.DshHome == targetHome, "import resolves an empty DshHome against the current environment");
Check(importResult.ControllerConfigApplied, "import applies the packaged controller configuration");
Check(importResult.RestoredPlugins, "import restores plugin files");
Check(importConfig.DshArgs.SequenceEqual(new[] { "web", "--no-open", "--port", "3201" }),
    "import updates DshArgs from controller configuration");
Check(File.ReadAllText(Path.Combine(targetProfile, "package.json")).Contains("@test/plugin", StringComparison.Ordinal),
    "import replaces profile package.json");
Check(File.Exists(Path.Combine(targetProfile, "node_modules", "@test", "plugin", "package.json")),
    "import restores plugin package files");
Check(!Directory.Exists(Path.Combine(targetProfile, "node_modules", "old-plugin")),
    "import replaces the old node_modules directory");
Check(File.Exists(Path.Combine(targetProfile, "old.txt")),
    "import keeps unrelated existing profile files");
Check(File.ReadAllText(Path.Combine(targetHome, "settings.yaml")) == "theme: dark",
    "import restores global settings");
Check(File.ReadAllText(Path.Combine(targetHome, "dsh-pet", "main-config.jsonc")) == """{"pet":"cat"}""",
    "import restores plugin configuration");
Check(File.ReadAllText(Path.Combine(targetHome, "storages", "keep.json")) == """{"keep":true}""",
    "import keeps unrelated DSH_HOME files");
Check(importResult.BackupPath is not null && File.Exists(importResult.BackupPath),
    "import creates a pre-import backup");
if (importResult.BackupPath is not null)
{
    using ZipArchive backup = ZipFile.OpenRead(importResult.BackupPath);
    List<string> backupNames = backup.Entries.Select(e => e.FullName.Replace('\\', '/')).ToList();
    Check(backupNames.Contains("home/settings.yaml"), "backup contains the previous global settings");
    Check(backupNames.Contains("profile/web/package.json"), "backup contains the previous profile configuration");
    Check(backupNames.Contains("dsh-control.json"), "backup contains the previous controller configuration");
    using Stream settingsStream = backup.GetEntry("home/settings.yaml")!.Open();
    using var settingsReader = new StreamReader(settingsStream);
    Check(settingsReader.ReadToEnd() == "theme: old", "backup preserves previous settings content");
}

// Config-only package: existing node_modules must be left untouched.
string configOnlyZip = Path.Combine(transferRoot, "out", "config-only.zip");
ConfigExportResult configOnlyResult = ConfigTransfer.Export(
    exportConfig,
    exportConfigPath,
    configOnlyZip,
    new ConfigExportOptions { IncludePlugins = false, IncludeControllerConfig = false });
Check(!configOnlyResult.IncludesPlugins && !configOnlyResult.IncludesControllerConfig,
    "config-only export omits plugins and controller configuration");
ConfigImportResult configOnlyImport = ConfigTransfer.Import(
    importConfig,
    importConfigPath,
    configOnlyZip,
    backupDir);
Check(!configOnlyImport.RestoredPlugins, "config-only import does not touch plugin files");
Check(!configOnlyImport.ControllerConfigApplied, "config-only import keeps controller configuration");
Check(File.Exists(Path.Combine(targetProfile, "node_modules", "@test", "plugin", "package.json")),
    "config-only import leaves installed plugins in place");
Check(configOnlyImport.Warnings.Any(w => w.Contains("不含插件文件", StringComparison.Ordinal)),
    "config-only import warns about missing plugin files");

// Legacy profile zip (web/package.json, web/node_modules/...) still imports.
string legacyZip = Path.Combine(transferRoot, "out", "legacy.zip");
using (ZipArchive legacy = ZipFile.Open(legacyZip, ZipArchiveMode.Create))
{
    void AddLegacy(string name, string content)
    {
        ZipArchiveEntry entry = legacy.CreateEntry(name);
        using Stream stream = entry.Open();
        byte[] bytes = Encoding.UTF8.GetBytes(content);
        stream.Write(bytes, 0, bytes.Length);
    }
    AddLegacy("manifest.json", """{"exportedAt":"2026-01-01T00:00:00Z","dsh":{"profile":"web","version":"0.0.0"}}""");
    AddLegacy("web/package.json", """{"name":"legacy","dependencies":{"legacy-plugin":"1.0.0"}}""");
    AddLegacy("web/cordis.yml", "plugins: {legacy: {}}");
    AddLegacy("web/node_modules/legacy-plugin/package.json", """{"name":"legacy-plugin"}""");
}
ConfigImportPlan legacyPlan = ConfigTransfer.Inspect(legacyZip);
Check(legacyPlan.Layout == "legacy-profile", "inspect detects the legacy profile layout");
Check(legacyPlan.Profile == "web", "inspect reads the legacy manifest profile");
Check(legacyPlan.IncludesPlugins, "legacy plan includes plugin files");
string legacyHome = Path.Combine(transferRoot, "home-c");
Directory.CreateDirectory(legacyHome);
Environment.SetEnvironmentVariable("DSH_HOME", legacyHome);
ConfigImportResult legacyImport = ConfigTransfer.Import(
    importConfig,
    importConfigPath,
    legacyZip,
    backupDir);
Check(File.Exists(Path.Combine(legacyHome, "profiles", "web", "package.json")),
    "legacy import restores profile package.json");
Check(File.Exists(Path.Combine(legacyHome, "profiles", "web", "node_modules", "legacy-plugin", "package.json")),
    "legacy import restores node_modules");

// Path traversal entries are rejected without extracting anything.
string evilZip = Path.Combine(transferRoot, "out", "evil.zip");
using (ZipArchive evil = ZipFile.Open(evilZip, ZipArchiveMode.Create))
{
    ZipArchiveEntry entry = evil.CreateEntry("../evil.txt");
    using Stream stream = entry.Open();
    byte[] bytes = Encoding.UTF8.GetBytes("evil");
    stream.Write(bytes, 0, bytes.Length);
}
bool rejected = false;
try
{
    ConfigTransfer.Inspect(evilZip);
}
catch (InvalidDataException)
{
    rejected = true;
}
Check(rejected, "path traversal entries are rejected");
Check(!File.Exists(Path.Combine(transferRoot, "evil.txt")), "rejected archive writes nothing");

// Invalid controller configuration in a package is rejected during inspect.
string badConfigZip = Path.Combine(transferRoot, "out", "bad-config.zip");
using (ZipArchive bad = ZipFile.Open(badConfigZip, ZipArchiveMode.Create))
{
    ZipArchiveEntry entry = bad.CreateEntry("dsh-control.json");
    using Stream stream = entry.Open();
    byte[] bytes = Encoding.UTF8.GetBytes("{ not valid json");
    stream.Write(bytes, 0, bytes.Length);
}
bool badConfigRejected = false;
try
{
    ConfigTransfer.Inspect(badConfigZip);
}
catch (InvalidDataException)
{
    badConfigRejected = true;
}
Check(badConfigRejected, "invalid dsh-control.json is rejected during inspect");

// Deployer helpers: runtime root override and Node engine semver checks.
string? originalRuntimeRootEnv = Environment.GetEnvironmentVariable("DSH_CONTROL_RUNTIME_ROOT");
string customRuntimeRoot = Path.Combine(tempRoot, "deploy-runtime");
try
{
    Environment.SetEnvironmentVariable("DSH_CONTROL_RUNTIME_ROOT", customRuntimeRoot);
    Check(
        string.Equals(DshDeployer.GetRuntimeRoot(), Path.GetFullPath(customRuntimeRoot), StringComparison.OrdinalIgnoreCase),
        "deploy runtime root honours DSH_CONTROL_RUNTIME_ROOT");
}
finally
{
    Environment.SetEnvironmentVariable("DSH_CONTROL_RUNTIME_ROOT", originalRuntimeRootEnv);
}
const string supportedNodeRange = "^24.22.3 || >=26.13.1";
Check(DshDeployer.IsNodeVersionCompatible("24.22.3", supportedNodeRange), "Node 24.22.3 satisfies DSH engines");
Check(DshDeployer.IsNodeVersionCompatible("v24.30.1", supportedNodeRange), "Node v24.30.1 satisfies DSH engines");
Check(DshDeployer.IsNodeVersionCompatible("26.13.1", supportedNodeRange), "Node 26.13.1 satisfies DSH engines");
Check(DshDeployer.IsNodeVersionCompatible("27.0.0", supportedNodeRange), "Node 27.0.0 satisfies DSH engines");
Check(!DshDeployer.IsNodeVersionCompatible("24.22.2", supportedNodeRange), "Node 24.22.2 is rejected by DSH engines");
Check(!DshDeployer.IsNodeVersionCompatible("25.4.0", supportedNodeRange), "Node 25.4.0 is rejected by DSH engines");
Check(!DshDeployer.IsNodeVersionCompatible("26.12.9", supportedNodeRange), "Node 26.12.9 is rejected by DSH engines");
Check(DshDeployer.IsNodeVersionCompatible("24.0.0", "^24.0.0"), "caret range accepts same major");
Check(!DshDeployer.IsNodeVersionCompatible("25.0.0", "^24.0.0"), "caret range rejects next major");
Check(DshDeployer.IsNodeVersionCompatible("1.2.3", null), "empty engines range accepts any Node version");
Check(!DshDeployer.IsNodeVersionCompatible("not-a-version", supportedNodeRange),
    "invalid Node version is rejected");

if (Environment.GetEnvironmentVariable("DSH_CONTROL_DEPLOY_TEST") == "1")
{
    Console.WriteLine("=== Real one-click deploy test ===");
    string deployRuntime = Path.Combine(tempRoot, "real-deploy-runtime");
    string deployHome = Path.Combine(tempRoot, "real-deploy-home");
    var deployConfig = new DshConfig
    {
        WorkingDirectory = tempRoot,
        DshHome = deployHome,
        DshArgs = new List<string> { "web", "--no-open" },
    };
    try
    {
        DeployResult deployResult = DshDeployer.Deploy(
            deployConfig,
            new DeployOptions { InstallPluginMarket = true },
            new Progress<string>(message => Console.WriteLine("DEPLOY  " + message)),
            runtimeRoot: deployRuntime);
        Check(File.Exists(deployResult.NodePath), "deploy reports an existing Node executable");
        Check(File.Exists(deployResult.DshPath), "deploy installs DSH lib\\bin.js");
        Check(File.Exists(deployResult.PnpmPath), "deploy provides a pnpm executable");
        Check(deployResult.PluginMarketInstalled, "deploy installs the plugin market");
        string[] profilePackages = Directory.Exists(deployHome)
            ? Directory.GetFiles(deployHome, "package.json", SearchOption.AllDirectories)
            : Array.Empty<string>();
        Check(profilePackages.Any(file =>
                File.ReadAllText(file).Contains("dshmarket", StringComparison.Ordinal)),
            "plugin market dshmarket is recorded in a DSH profile package.json");
    }
    catch (Exception ex)
    {
        Check(false, "real one-click deploy: " + ex);
    }
}

Environment.SetEnvironmentVariable("DSH_HOME", originalDshHomeEnv);

// Verify the tray menu contains exactly the requested actions (apart from separators).
Exception? uiError = null;
var uiThread = new Thread(() =>
{
    try
    {
        string uiConfigPath = Path.Combine(tempRoot, "ui-config.json");
        string defaultConfigPath = Path.Combine(tempRoot, "default.json");
        config.Save(uiConfigPath);
        using var activate = new EventWaitHandle(
            false,
            EventResetMode.AutoReset,
            "Local\\DshControl.TestActivate_" + Guid.NewGuid().ToString("N"));
        using var form = new MainForm(config, uiConfigPath, defaultConfigPath, autoStartDsh: false, activate);
        FieldInfo? trayField = typeof(MainForm).GetField("_trayMenu", BindingFlags.Instance | BindingFlags.NonPublic);
        var menu = trayField?.GetValue(form) as ContextMenuStrip;
        var texts = menu?.Items.OfType<ToolStripMenuItem>()
            .Select(item => item.Text ?? "")
            .Where(text => !string.IsNullOrWhiteSpace(text))
            .ToList() ?? new List<string>();
        string[] required =
        {
            "开启 DSH",
            "关闭 DSH",
            "重启 DSH",
            "开机自启（同时自启本程序）",
            "导出配置…",
            "导入配置…",
            "一键部署 DSH…",
            "安装插件市场…",
            "退出控制程序并关闭 DSH",
        };
        foreach (string item in required)
        {
            Check(texts.Contains(item), "tray menu contains: " + item);
        }
        MethodInfo? cleanup = typeof(MainForm).GetMethod("Cleanup", BindingFlags.Instance | BindingFlags.NonPublic);
        cleanup?.Invoke(form, null);
    }
    catch (Exception ex)
    {
        uiError = ex;
    }
});
uiThread.SetApartmentState(ApartmentState.STA);
uiThread.Start();
uiThread.Join();
if (uiError is not null)
{
    Check(false, "tray menu test: " + uiError);
}

Console.WriteLine();
Console.WriteLine(failures == 0 ? "ALL TESTS PASSED" : $"{failures} TEST(S) FAILED");
return failures == 0 ? 0 : 1;
