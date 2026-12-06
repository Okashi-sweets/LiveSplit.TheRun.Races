#if RACE_DIAGNOSTIC
using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Http.Headers;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;
using LiveSplit.Model;
using LiveSplit.Updates;

namespace LiveSplit.TheRun.Races;

internal static class RaceDiagnosticLog
{
    private const long MaxBytes = 10 * 1024 * 1024;
    private static readonly object Gate = new();
    private static readonly Stopwatch Elapsed = Stopwatch.StartNew();
    private static FileStream file;
    private static long sequence;
    private static bool stopped;

    static RaceDiagnosticLog()
    {
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            lock (Gate)
            {
                if (file == null) { return; }
                Write("Lifecycle", "ProcessExit");
                Stop();
            }
        };
    }

    internal static void Write(string category, string name, FormattableString values = null)
    {
        lock (Gate)
        {
            if (stopped) { return; }
            try
            {
                if (file == null)
                {
                    using var process = Process.GetCurrentProcess();
                    var data = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                    if (string.IsNullOrEmpty(data)) { stopped = true; return; }
                    var directory = Path.Combine(data, "LiveSplit.TheRun.Races", "Logs");
                    Directory.CreateDirectory(directory);
                    var started = process.StartTime.ToUniversalTime();
                    var nameOnDisk = FormattableString.Invariant($"diagnostic-{started:yyyyMMdd-HHmmss-fff}-{process.Id}.log");
                    file = new FileStream(Path.Combine(directory, nameOnDisk), FileMode.CreateNew, FileAccess.Write, FileShare.Read);
                    var version = typeof(TheRunFactory).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>().InformationalVersion;
                    Append("Lifecycle", "Startup", $"version={version} configuration=Diagnostic livesplit={UpdateHelper.Version} arch={RuntimeInformation.ProcessArchitecture} pid={process.Id}");
                }
                if (!stopped) { Append(category, name, values); }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException or ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
            {
                Stop();
            }
        }
    }

    private static void Append(string category, string name, FormattableString values)
    {
        var line = FormattableString.Invariant($"{DateTime.UtcNow:yyyy-MM-dd'T'HH:mm:ss.fff'Z'} #{++sequence} +{Elapsed.Elapsed.TotalMilliseconds:F3}ms {category} {name}");
        if (values != null) { line += " " + values.ToString(CultureInfo.InvariantCulture); }
        var bytes = Encoding.UTF8.GetBytes(line + Environment.NewLine);
        if (file.Position + bytes.Length > MaxBytes) { Stop(); return; }
        file.Write(bytes, 0, bytes.Length);
        file.Flush();
    }

    private static void Stop()
    {
        stopped = true;
        try { file?.Dispose(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException) { }
        finally { file = null; }
    }

    internal static void Error(string area, Exception error, double? elapsedMs = null) =>
        Write("Error", area, $"type={error.GetType().Name} hresult=0x{error.HResult:X8} timeout={error is OperationCanceledException} elapsed_ms={elapsedMs:F3}");

    internal static string Id(string id) => RaceSession.HasRaceId(id) ? id : "-";

    internal static double? RetryAfterMs(RetryConditionHeaderValue header) =>
        (header?.Delta ?? (header?.Date - DateTimeOffset.UtcNow))?.TotalMilliseconds;

    internal static string Clock(DateTimeOffset? scheduled, AtomicDateTime? corrected = null, DateTime? systemUtc = null)
    {
        var utc = systemUtc ?? DateTime.UtcNow;
        var clock = corrected ?? TimeStamp.CurrentDateTime;
        return FormattableString.Invariant($"system_utc={utc:O} livesplit_utc={clock.Time:O} ntp={clock.SyncedWithAtomicClock} correction_ms={(clock.Time - utc).TotalMilliseconds:F3} deadline_delta_ms={(new DateTimeOffset(clock.Time) - scheduled)?.TotalMilliseconds:F3}");
    }
}
#endif
