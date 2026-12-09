using System.Collections.Concurrent;
using System.Text;

namespace VideoCreator.App;

/// <summary>
/// Writes the app log to <c>{DataDir}/logs/app-YYYYMMDD.log</c>. The resident (tray) app has no console, so this is where its log lives;
/// files older than <see cref="KeepDays"/> days are removed at startup.
/// </summary>
public sealed class FileLogProvider : ILoggerProvider
{
    public const int KeepDays = 7;
    readonly string _dir;
    readonly Lock _gate = new();
    readonly ConcurrentDictionary<string, FileLogger> _loggers = new();
    StreamWriter? _writer;
    DateOnly _day;

    public FileLogProvider(string dataDir)
    {
        _dir = LogDirectory(dataDir);
        try
        {
            Directory.CreateDirectory(_dir);
            var cutoff = DateTime.Now.AddDays(-KeepDays);
            foreach (var f in Directory.EnumerateFiles(_dir, "app-*.log"))
                if (File.GetLastWriteTime(f) < cutoff) File.Delete(f);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public static string LogDirectory(string dataDir) => Path.Combine(dataDir, "logs");

    public ILogger CreateLogger(string categoryName) => _loggers.GetOrAdd(categoryName, name => new FileLogger(this, name));

    void Write(string category, LogLevel level, string message, Exception? ex)
    {
        var now = DateTime.Now;
        var line = new StringBuilder()
            .Append(now.ToString("yyyy-MM-dd HH:mm:ss.fff")).Append(' ').Append(Short(level)).Append(' ').Append(category).Append(": ").Append(message);
        if (ex != null) line.AppendLine().Append(ex);
        lock (_gate)
        {
            try
            {
                var day = DateOnly.FromDateTime(now);
                if (_writer == null || day != _day)
                {
                    _writer?.Dispose();
                    _day = day;
                    var stream = new FileStream(Path.Combine(_dir, $"app-{now:yyyyMMdd}.log"), FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                    _writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true };
                }
                _writer.WriteLine(line.ToString());
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { _writer?.Dispose(); _writer = null; }
        }
    }

    static string Short(LogLevel level) => level switch
    {
        LogLevel.Trace => "trce", LogLevel.Debug => "dbug", LogLevel.Information => "info",
        LogLevel.Warning => "warn", LogLevel.Error => "fail", LogLevel.Critical => "crit", _ => "none",
    };

    public void Dispose() { lock (_gate) { _writer?.Dispose(); _writer = null; } }

    sealed class FileLogger(FileLogProvider owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel)) owner.Write(category, logLevel, formatter(state, exception), exception);
        }
    }
}
