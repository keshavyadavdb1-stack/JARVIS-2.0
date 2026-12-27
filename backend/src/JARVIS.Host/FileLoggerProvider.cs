using System.Collections.Concurrent;
using System.Text;
using Microsoft.Extensions.Logging;

namespace JARVIS.Host;

/// <summary>
/// Writes log lines to %APPDATA%\JARVIS\logs\jarvis-YYYYMMDD.log, so the log exists however
/// JARVIS is started (START_JARVIS.ps1 runs it hidden, and console output was lost).
/// One file per day, Information and above, kept 7 days, at most 20 MB per day.
/// What the user said or typed is left out (see PrivateLogText).
/// Lines are queued and written by one background thread: logging never blocks a command.
/// </summary>
internal sealed class FileLoggerProvider : ILoggerProvider
{
    private const long MaxBytesPerDay = 20L * 1024 * 1024;
    private const int KeepDays = 7;

    private readonly string _directory;
    private readonly LogLevel _minLevel;
    private readonly BlockingCollection<string> _queue = new(boundedCapacity: 10_000);
    private readonly Thread _writer;

    public FileLoggerProvider(string directory, LogLevel minLevel = LogLevel.Information)
    {
        _directory = directory;
        _minLevel = minLevel;
        Directory.CreateDirectory(directory);
        DeleteOldFiles();
        _writer = new Thread(WriteLoop) { IsBackground = true, Name = "JARVIS file logger" };
        _writer.Start();
    }

    public ILogger CreateLogger(string categoryName) => new FileLogger(this, categoryName);

    private void Enqueue(string line) => _queue.TryAdd(line);   // drop rather than block when flooded

    private void WriteLoop()
    {
        StreamWriter? writer = null;
        var day = DateTime.MinValue;
        try
        {
            foreach (var line in _queue.GetConsumingEnumerable())
            {
                try
                {
                    var today = DateTime.Now.Date;
                    if (writer is null || today != day)
                    {
                        writer?.Dispose();
                        day = today;
                        var path = Path.Combine(_directory, $"jarvis-{today:yyyyMMdd}.log");
                        writer = new StreamWriter(new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite),
                            new UTF8Encoding(false)) { AutoFlush = _queue.Count == 0 };
                    }
                    if (writer.BaseStream.Length > MaxBytesPerDay) continue;
                    writer.WriteLine(line);
                    if (_queue.Count == 0) writer.Flush();
                }
                catch (IOException) { writer?.Dispose(); writer = null; }   // reopen on next line
            }
        }
        finally { writer?.Dispose(); }
    }

    private void DeleteOldFiles()
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(_directory, "jarvis-*.log"))
                if (File.GetLastWriteTime(file) < DateTime.Now.AddDays(-KeepDays))
                    File.Delete(file);
        }
        catch { /* best effort */ }
    }

    public void Dispose()
    {
        _queue.CompleteAdding();
        _writer.Join(TimeSpan.FromSeconds(2));
    }

    private sealed class FileLogger(FileLoggerProvider provider, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= provider._minLevel && logLevel != LogLevel.None;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel)) return;
            var level = logLevel switch
            {
                LogLevel.Information => "INF", LogLevel.Warning => "WRN", LogLevel.Error => "ERR",
                LogLevel.Critical => "CRT", LogLevel.Debug => "DBG", _ => "TRC"
            };
            var shortCategory = category[(category.LastIndexOf('.') + 1)..];
            var line = $"{DateTime.Now:HH:mm:ss.fff} {level} {shortCategory}: {PrivateLogText.Remove(formatter(state, exception), state)}";
            if (exception is not null) line += Environment.NewLine + exception;
            provider.Enqueue(line);
        }
    }
}
