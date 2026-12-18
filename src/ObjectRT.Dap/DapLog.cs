using System;
using System.IO;

namespace ObjectRT.Dap;

/// <summary>
/// Opt-in file logger for the debug adapter. Enabled when OBJECT_RT_DAP_LOG is
/// set (path) or OBJECT_RT_DAP_LOG_ENABLED is 1/true. Writes to
/// %TEMP%\objectrt-dap-{pid}.log by default; message text is truncated so large
/// variable payloads never flood the log.
/// </summary>
public static class DapLog
{
    private const long MaxBytes = 5_000_000;
    private const int MaxMessageLength = 16_000;
    private static readonly object Gate = new();
    private static string? _path;
    private static bool _enabledChecked;
    private static bool _enabled;

    public static bool Enabled
    {
        get
        {
            if (_enabledChecked) return _enabled;
            var path = Environment.GetEnvironmentVariable("OBJECT_RT_DAP_LOG");
            var flag = Environment.GetEnvironmentVariable("OBJECT_RT_DAP_LOG_ENABLED");
            _enabled = !string.IsNullOrWhiteSpace(path)
                || string.Equals(flag, "1", StringComparison.OrdinalIgnoreCase)
                || string.Equals(flag, "true", StringComparison.OrdinalIgnoreCase);
            _enabledChecked = true;
            return _enabled;
        }
    }

    public static string FilePath
    {
        get
        {
            if (_path != null) return _path;
            var env = Environment.GetEnvironmentVariable("OBJECT_RT_DAP_LOG");
            _path = string.IsNullOrWhiteSpace(env)
                ? System.IO.Path.Combine(Path.GetTempPath(), $"objectrt-dap-{Environment.ProcessId}.log")
                : env;
            return _path;
        }
    }

    public static void Write(string message)
    {
        if (!Enabled) return;
        try
        {
            if (message.Length > MaxMessageLength)
                message = message[..MaxMessageLength] + $"... (+{message.Length - MaxMessageLength} chars)";
            lock (Gate)
            {
                var info = new FileInfo(FilePath);
                if (info.Exists && info.Length > MaxBytes)
                    info.Delete();
                File.AppendAllText(FilePath,
                    $"{DateTime.Now:HH:mm:ss.fff} [{Environment.CurrentManagedThreadId:D2}] {message}\n");
            }
        }
        catch { }
    }
}
