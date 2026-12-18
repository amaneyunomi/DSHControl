using System.Diagnostics;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace DshControl;

public enum DshState
{
    Stopped,
    Starting,
    Running,
    Stopping,
    Restarting,
    External,
}

public enum LogLevel
{
    App,
    Success,
    Warning,
    Error,
    Output,
    ErrorOutput,
}

public sealed class DshLogEntry
{
    public DshLogEntry(LogLevel level, string message)
    {
        Time = DateTime.Now;
        Level = level;
        Message = message;
    }

    public DateTime Time { get; }

    public LogLevel Level { get; }

    public string Message { get; }
}

/// <summary>
/// Owns the DSH child process: hidden start, output capture, graceful tree termination,
/// restart and detection of an independently started DSH on the configured URL.
/// </summary>
public sealed class DshController : IDisposable
{
    private static readonly Regex AnsiRegex = new(
        @"\x1B(?:\[[0-?]*[ -/]*[@-~]|\][^\x07]*(?:\x07|\x1B\\))",
        RegexOptions.Compiled);
    private static readonly Regex WebUrlRegex = new(
        @"dsh web:\s*(https?://\S+)",
        RegexOptions.Compiled);

    private readonly DshConfig _config;
    private readonly object _sync = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly HttpClient _http;

    private Session? _session;
    private string? _activeUrl;
    private DshState _state = DshState.Stopped;
    private CancellationTokenSource? _monitorCts;
    private bool _disposed;

    public DshController(DshConfig config)
    {
        _config = config;
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            ConnectTimeout = TimeSpan.FromSeconds(1),
        };
        _http = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(1.5),
        };
    }

    public DshConfig Config => _config;

    public DshState State
    {
        get
        {
            lock (_sync)
            {
                return _state;
            }
        }
    }

    public int? CurrentProcessId
    {
        get
        {
            lock (_sync)
            {
                return _session?.Process.Id;
            }
        }
    }

    /// <summary>
    /// The tokenized Web UI URL printed by DSH for the current managed process, if known.
    /// </summary>
    public string? ActiveUrl
    {
        get
        {
            lock (_sync)
            {
                return _activeUrl;
            }
        }
    }

    public event Action<DshState>? StateChanged;

    public event Action<DshLogEntry>? LogReceived;

    public void StartMonitoring()
    {
        lock (_sync)
        {
            if (_disposed || _monitorCts is not null)
            {
                return;
            }
            _monitorCts = new CancellationTokenSource();
            CancellationToken token = _monitorCts.Token;
            _ = Task.Run(() => MonitorAsync(token));
        }
    }

    public async Task StartAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed)
            {
                return;
            }

            if (State != DshState.Stopped)
            {
                return;
            }

            // Do not launch a second server when an independently started DSH already owns the URL.
            if (await IsUrlReachableAsync(CancellationToken.None).ConfigureAwait(false))
            {
                bool changed;
                lock (_sync)
                {
                    changed = _state == DshState.Stopped;
                    if (changed)
                    {
                        _state = DshState.External;
                    }
                }
                if (changed)
                {
                    Log(LogLevel.Warning,
                        $"检测到 {_config.DshUrl} 已有 DSH 在运行（不是由本程序启动），本程序不会接管它。请先关闭该 DSH。");
                    RaiseState(DshState.External);
                }
                return;
            }

            await StartCoreAsync(fromRestart: false).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task StopAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed)
            {
                return;
            }

            Session? session;
            lock (_sync)
            {
                session = _session;
            }

            if (session is null)
            {
                // Never terminate an independently started DSH; just refresh the idle state.
                if (State != DshState.External)
                {
                    SetState(DshState.Stopped);
                }
                return;
            }

            await StopCoreAsync(restarting: false).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task RestartAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed)
            {
                return;
            }

            DshState state = State;
            if (state == DshState.External)
            {
                Log(LogLevel.Warning, "当前运行的是外部启动的 DSH，无法由本程序重启。请先关闭它。");
                return;
            }

            if (state == DshState.Stopped)
            {
                await StartCoreAsync(fromRestart: false).ConfigureAwait(false);
                return;
            }

            if (state is DshState.Stopping or DshState.Restarting)
            {
                return;
            }

            await StopCoreAsync(restarting: true).ConfigureAwait(false);
            await StartCoreAsync(fromRestart: true).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task StartCoreAsync(bool fromRestart)
    {
        lock (_sync)
        {
            if (fromRestart)
            {
                if (_state != DshState.Restarting)
                {
                    return;
                }
            }
            else if (_state != DshState.Stopped)
            {
                return;
            }
            _state = DshState.Starting;
            _activeUrl = null;
        }
        RaiseState(DshState.Starting);
        Log(LogLevel.App, fromRestart ? "正在重新启动 DSH..." : "正在启动 DSH...");

        LaunchPlan plan;
        try
        {
            plan = LaunchPlan.Resolve(_config);
        }
        catch (Exception ex)
        {
            Log(LogLevel.Error, $"无法启动 DSH：{ex.Message}");
            SetState(DshState.Stopped);
            return;
        }

        Process process;
        try
        {
            ProcessStartInfo psi = plan.CreateStartInfo();
            if (!string.IsNullOrWhiteSpace(_config.DshHome))
            {
                psi.Environment["DSH_HOME"] = _config.DshHome;
            }
            process = Process.Start(psi) ?? throw new InvalidOperationException("Process.Start 返回了空值。");
        }
        catch (Exception ex)
        {
            Log(LogLevel.Error, $"启动 DSH 进程失败：{ex.Message}");
            SetState(DshState.Stopped);
            return;
        }

        JobObject? job = JobObject.TryCreateFor(process, message => Log(LogLevel.Warning, message));
        var session = new Session(process, job);

        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is not null)
            {
                HandleOutput(e.Data, isError: false, session);
            }
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is not null)
            {
                HandleOutput(e.Data, isError: true, session);
            }
        };
        process.Exited += (_, _) => HandleProcessExited(session);
        process.EnableRaisingEvents = true;

        lock (_sync)
        {
            if (_disposed || _state != DshState.Starting)
            {
                // The controller was disposed while the process was starting.
                session.Dispose();
                return;
            }
            _session = session;
        }

        Log(LogLevel.Success, $"DSH 进程已启动（PID {process.Id}）。");
        Log(LogLevel.App, $"启动命令：{plan.DisplayCommand}");
        Log(LogLevel.App, $"工作目录：{plan.WorkingDirectory}");

        try
        {
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
        }
        catch (Exception ex)
        {
            Log(LogLevel.Warning, $"无法读取 DSH 输出：{ex.Message}");
        }

        _ = WaitForReadyAsync(session);
    }

    private async Task StopCoreAsync(bool restarting)
    {
        Session? session;
        DshState workingState = restarting ? DshState.Restarting : DshState.Stopping;
        lock (_sync)
        {
            session = _session;
            _session = null;
            _activeUrl = null;
            _state = workingState;
        }
        RaiseState(workingState);

        if (session is null)
        {
            if (!restarting)
            {
                SetState(DshState.Stopped);
            }
            return;
        }

        session.ReadinessCts.Cancel();
        Log(LogLevel.App, restarting ? "正在重启 DSH..." : "正在关闭 DSH...");

        try
        {
            bool terminatedWithJob = false;
            if (session.Job is not null)
            {
                session.Job.Terminate();
                terminatedWithJob = true;
            }

            if (!terminatedWithJob)
            {
                try
                {
                    session.Process.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException)
                {
                    // Already exited.
                }
            }

            bool exited;
            using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8)))
            {
                try
                {
                    await session.Process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
                    exited = true;
                }
                catch (OperationCanceledException)
                {
                    exited = false;
                }
            }

            if (!exited)
            {
                Log(LogLevel.Warning, "等待 DSH 退出超时，正在强制终止进程树...");
                try
                {
                    session.Job?.Terminate();
                    session.Process.Kill(entireProcessTree: true);
                }
                catch
                {
                    // Best effort.
                }

                using var finalTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                try
                {
                    await session.Process.WaitForExitAsync(finalTimeout.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    Log(LogLevel.Warning, "DSH 进程未能在限定时间内退出。");
                }
            }
            else
            {
                // Drain asynchronous stdout/stderr callbacks before releasing the process.
                session.Process.WaitForExit();
            }
        }
        catch (Exception ex)
        {
            Log(LogLevel.Warning, $"关闭 DSH 时出现问题：{ex.Message}");
        }
        finally
        {
            session.Dispose();
        }

        Log(LogLevel.Success, restarting ? "DSH 已停止，准备重新启动。" : "DSH 已关闭。");
        if (!restarting)
        {
            SetState(DshState.Stopped);
        }
    }

    private void HandleProcessExited(Session session)
    {
        int exitCode;
        try
        {
            exitCode = session.Process.ExitCode;
        }
        catch
        {
            exitCode = -1;
        }

        lock (_sync)
        {
            if (!ReferenceEquals(_session, session))
            {
                // StopCoreAsync already removed this session and will report the stop.
                return;
            }
            _session = null;
            _activeUrl = null;
            _state = DshState.Stopped;
        }

        session.ReadinessCts.Cancel();
        try
        {
            session.Process.WaitForExit();
        }
        catch
        {
            // Best effort.
        }

        Log(exitCode == 0 ? LogLevel.Warning : LogLevel.Error,
            $"DSH 进程已退出（退出码 {exitCode}）。");
        session.Dispose();
        RaiseState(DshState.Stopped);
    }

    private async Task WaitForReadyAsync(Session session)
    {
        CancellationToken token = session.ReadinessCts.Token;
        DateTime deadline = DateTime.UtcNow + TimeSpan.FromSeconds(45);

        while (!token.IsCancellationRequested && DateTime.UtcNow < deadline)
        {
            lock (_sync)
            {
                if (!ReferenceEquals(_session, session))
                {
                    return;
                }
            }

            if (await IsUrlReachableAsync(token).ConfigureAwait(false))
            {
                bool current;
                lock (_sync)
                {
                    current = ReferenceEquals(_session, session) && _state == DshState.Starting;
                    if (current)
                    {
                        _state = DshState.Running;
                    }
                }
                if (current)
                {
                    Log(LogLevel.Success, $"DSH Web 服务已就绪：{_config.DshUrl}");
                    RaiseState(DshState.Running);
                }
                return;
            }

            try
            {
                await Task.Delay(400, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }

        if (token.IsCancellationRequested)
        {
            return;
        }

        bool stillCurrent;
        lock (_sync)
        {
            stillCurrent = ReferenceEquals(_session, session) && _state == DshState.Starting;
            if (stillCurrent)
            {
                _state = DshState.Running;
            }
        }
        if (stillCurrent)
        {
            Log(LogLevel.Warning,
                $"DSH 进程仍在运行，但 45 秒内未能确认 {_config.DshUrl} 已就绪。请查看上方日志。");
            RaiseState(DshState.Running);
        }
    }

    private async Task MonitorAsync(CancellationToken token)
    {
        // Give the UI time to attach its handlers before the first probe.
        try
        {
            await Task.Delay(500, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        while (!token.IsCancellationRequested)
        {
            DshState state = State;
            if (state is DshState.Stopped or DshState.External)
            {
                bool reachable = await IsUrlReachableAsync(token).ConfigureAwait(false);
                if (token.IsCancellationRequested)
                {
                    return;
                }

                bool changed = false;
                DshState newState = state;
                lock (_sync)
                {
                    if (_session is null)
                    {
                        if (_state == DshState.Stopped && reachable)
                        {
                            _state = DshState.External;
                            newState = DshState.External;
                            changed = true;
                        }
                        else if (_state == DshState.External && !reachable)
                        {
                            _state = DshState.Stopped;
                            newState = DshState.Stopped;
                            changed = true;
                        }
                    }
                }

                if (changed)
                {
                    if (newState == DshState.External)
                    {
                        Log(LogLevel.Warning,
                            $"检测到 DSH 已在 {_config.DshUrl} 运行（不是由本程序启动），本程序不会接管它。");
                    }
                    else
                    {
                        Log(LogLevel.App, "外部启动的 DSH 已停止。");
                    }
                    RaiseState(newState);
                }
            }

            try
            {
                await Task.Delay(2000, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private async Task<bool> IsUrlReachableAsync(CancellationToken token)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, _config.DshUrl);
            using HttpResponseMessage response = await _http
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token)
                .ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return false;
        }
        catch
        {
            return false;
        }
    }

    private void HandleOutput(string line, bool isError, Session session)
    {
        string cleaned = AnsiRegex.Replace(line, "").TrimEnd();
        if (cleaned.Length == 0)
        {
            return;
        }
        Match match = WebUrlRegex.Match(cleaned);
        if (match.Success)
        {
            lock (_sync)
            {
                if (ReferenceEquals(_session, session))
                {
                    _activeUrl = match.Groups[1].Value;
                }
            }
        }
        Log(isError ? LogLevel.ErrorOutput : LogLevel.Output, cleaned);
    }

    private void Log(LogLevel level, string message)
    {
        try
        {
            LogReceived?.Invoke(new DshLogEntry(level, message));
        }
        catch
        {
            // Logging must never take down the process manager.
        }
    }

    private void SetState(DshState state)
    {
        bool changed;
        lock (_sync)
        {
            changed = _state != state;
            if (changed)
            {
                _state = state;
            }
        }
        if (changed)
        {
            RaiseState(state);
        }
    }

    private void RaiseState(DshState state)
    {
        try
        {
            StateChanged?.Invoke(state);
        }
        catch
        {
            // UI errors must not take down the process manager.
        }
    }

    public void Dispose()
    {
        Session? session;
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            _monitorCts?.Cancel();
            _monitorCts?.Dispose();
            _monitorCts = null;
            session = _session;
            _session = null;
            _activeUrl = null;
        }

        if (session is not null)
        {
            session.ReadinessCts.Cancel();
            try
            {
                session.Job?.Terminate();
                session.Process.Kill(entireProcessTree: true);
            }
            catch
            {
                // Best effort.
            }
            session.Dispose();
        }

        _http.Dispose();
        _gate.Dispose();
    }

    private sealed class Session : IDisposable
    {
        public Session(Process process, JobObject? job)
        {
            Process = process;
            Job = job;
        }

        public Process Process { get; }

        public JobObject? Job { get; }

        public CancellationTokenSource ReadinessCts { get; } = new();

        public void Dispose()
        {
            try
            {
                ReadinessCts.Cancel();
            }
            catch
            {
                // Ignore.
            }
            ReadinessCts.Dispose();
            Job?.Dispose();
            Process.Dispose();
        }
    }
}
