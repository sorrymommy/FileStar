using System.Diagnostics;
using System.IO;

namespace FileStar.Platform;

/// <summary>
/// Timing log for finding slow spots, plus WPF binding errors. Off unless the environment variable
/// FILESTAR_TRACE=1 is set; then lines go to %TEMP%\FileStar-trace.log.
/// </summary>
internal static class Perf
{
    public static readonly bool Enabled = Environment.GetEnvironmentVariable("FILESTAR_TRACE") == "1";
    static readonly string LogPath = Path.Combine(Path.GetTempPath(), "FileStar-trace.log");
    // Times count from the process start, not from the first log line: on a cold start after boot most of the wait
    // can come before Main (loading the runtime and its DLLs while the disk cache is empty or Defender scans them).
    // Declared before Clock so the time spent asking for the process start isn't counted twice.
    static readonly long ProcessAge = Enabled ? SinceProcessStart() : 0;
    static readonly Stopwatch Clock = Stopwatch.StartNew();

    public static long Now => ProcessAge + Clock.ElapsedMilliseconds;

    public static void Log(string message)
    {
        if (!Enabled)
            return;
        // One event per line: a path or setting carrying a line break must not be able to forge a line.
        string line = message.Replace("\r", "\\r").Replace("\n", "\\n");
        try { File.AppendAllText(LogPath, $"{Now,8} ms  {line}{Environment.NewLine}"); }
        catch { }
    }

    /// <summary>
    /// Logs how long a block took: <c>using (Perf.Step("tree sync")) { … }</c>. With <paramref name="minMs"/>, only a
    /// block that took at least that long, for steps that also run on every navigation.
    /// </summary>
    public static StepTimer Step(string name, long minMs = 0) => new(Enabled ? name : null, minMs);

    public readonly struct StepTimer : IDisposable
    {
        readonly string? _name;
        readonly long _started;
        readonly long _minMs;

        internal StepTimer(string? name, long minMs)
        {
            _name = name;
            _minMs = minMs;
            _started = name == null ? 0 : Now;
        }

        public void Dispose()
        {
            if (_name == null)
                return;
            long elapsed = Now - _started;
            if (elapsed >= _minMs)
                Log($"{_name}: {elapsed} ms");
        }
    }

    static long SinceProcessStart()
    {
        try
        {
            using var process = Process.GetCurrentProcess();
            return Math.Max(0, (long)(DateTime.UtcNow - process.StartTime.ToUniversalTime()).TotalMilliseconds);
        }
        catch (Exception)
        {
            return 0;   // a failure here would break every later Perf call (type initializer): just count from now
        }
    }

    /// <summary>Sends WPF's binding warnings (a misspelled path, a wrong type) to the log too.</summary>
    public static void TraceBindings()
    {
        if (!Enabled)
            return;
        PresentationTraceSources.Refresh();
        PresentationTraceSources.DataBindingSource.Listeners.Add(new LogListener());
        PresentationTraceSources.DataBindingSource.Switch.Level = SourceLevels.Warning;
    }

    sealed class LogListener : TraceListener
    {
        public override void Write(string? message) { }

        public override void WriteLine(string? message) => Log("binding: " + message);
    }
}
