using Microsoft.Win32;

namespace DshControl;

public static class AutoStartManager
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    public const string DefaultValueName = "DshControl";

    public static bool IsEnabled(string valueName = DefaultValueName)
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
        return key?.GetValue(valueName) is string value && value.Length > 0;
    }

    public static string? GetCommand(string valueName = DefaultValueName)
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
        return key?.GetValue(valueName) as string;
    }

    public static void SetEnabled(
        bool enabled,
        string executablePath,
        string configPath,
        string defaultConfigPath,
        string valueName = DefaultValueName)
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true)
                        ?? Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true)
                        ?? throw new InvalidOperationException("无法打开当前用户的启动项注册表键。");

        if (!enabled)
        {
            key.DeleteValue(valueName, throwOnMissingValue: false);
            return;
        }

        if (!File.Exists(executablePath))
        {
            throw new FileNotFoundException("找不到控制程序的可执行文件。", executablePath);
        }

        key.SetValue(valueName, BuildCommand(executablePath, configPath, defaultConfigPath), RegistryValueKind.String);
    }

    public static string BuildCommand(string executablePath, string configPath, string defaultConfigPath)
    {
        string command = Quote(Path.GetFullPath(executablePath)) + " --autostart";
        if (!string.Equals(Path.GetFullPath(configPath), Path.GetFullPath(defaultConfigPath), StringComparison.OrdinalIgnoreCase))
        {
            command += " --config " + Quote(Path.GetFullPath(configPath));
        }
        return command;
    }

    private static string Quote(string value) => "\"" + value + "\"";
}
