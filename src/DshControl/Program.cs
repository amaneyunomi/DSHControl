using System.Windows.Forms;

namespace DshControl;

internal static class Program
{
    private const string MutexName = @"Local\DshControl.SingleInstance";
    private const string ActivateEventName = @"Local\DshControl.Activate";

    [STAThread]
    private static int Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) => ReportCrash("UI thread", e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            ReportCrash("AppDomain", e.ExceptionObject as Exception);

        try
        {
            return Run(args);
        }
        catch (Exception ex)
        {
            ReportCrash("Main", ex);
            MessageBox.Show(
                "控制程序启动失败：\n" + ex.Message + "\n\n详细信息已写入 dsh-control-crash.log。",
                "DSH 控制器",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
            return 1;
        }
    }

    private static int Run(string[] args)
    {

        bool autoStart = false;
        string? configArg = null;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i].Equals("--autostart", StringComparison.OrdinalIgnoreCase))
            {
                autoStart = true;
            }
            else if (args[i].Equals("--config", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                configArg = args[++i];
            }
        }

        using var mutex = new Mutex(initiallyOwned: true, MutexName, out bool createdNew);
        if (!createdNew)
        {
            SignalExistingInstance();
            return 0;
        }

        string defaultConfigPath = DshConfig.DefaultPath;
        string configPath;
        try
        {
            configPath = string.IsNullOrWhiteSpace(configArg)
                ? defaultConfigPath
                : Path.GetFullPath(configArg);
        }
        catch (Exception ex)
        {
            MessageBox.Show("配置文件路径无效：\n" + configArg + "\n\n" + ex.Message,
                "DSH 控制器", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }

        DshConfig config;
        try
        {
            config = DshConfig.LoadOrCreate(configPath);
        }
        catch (Exception ex)
        {
            MessageBox.Show("无法读取配置文件：\n" + configPath + "\n\n" + ex.Message,
                "DSH 控制器", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }

        using var activateEvent = new EventWaitHandle(
            initialState: false,
            EventResetMode.AutoReset,
            ActivateEventName);

        var form = new MainForm(config, configPath, defaultConfigPath, autoStart, activateEvent);
        var context = new TrayApplicationContext(form);
        if (!autoStart)
        {
            form.Show();
        }
        Application.Run(context);
        return 0;
    }

    private static void ReportCrash(string source, Exception? exception)
    {
        try
        {
            string text =
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {source}{Environment.NewLine}" +
                (exception?.ToString() ?? "(no exception object)") +
                Environment.NewLine + Environment.NewLine;
            string path = Path.Combine(AppContext.BaseDirectory, "dsh-control-crash.log");
            File.AppendAllText(path, text);
        }
        catch
        {
            // Crash reporting must never mask the original failure.
        }
    }

    private static void SignalExistingInstance()
    {
        for (int attempt = 0; attempt < 10; attempt++)
        {
            try
            {
                using var activate = EventWaitHandle.OpenExisting(ActivateEventName);
                activate.Set();
                return;
            }
            catch (WaitHandleCannotBeOpenedException)
            {
                Thread.Sleep(50);
            }
            catch
            {
                return;
            }
        }
    }

    private sealed class TrayApplicationContext : ApplicationContext
    {
        public TrayApplicationContext(MainForm form)
        {
            form.FormClosed += (_, _) => ExitThread();
        }
    }
}
