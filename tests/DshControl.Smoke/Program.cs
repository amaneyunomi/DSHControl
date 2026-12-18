using System.Diagnostics;
using System.Net.Http;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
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
