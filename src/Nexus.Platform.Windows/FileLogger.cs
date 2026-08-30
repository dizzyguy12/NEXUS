namespace Nexus.Platform.Windows;

using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using Microsoft.Extensions.Logging;
using Nexus.Core;

/// <summary>Configuration for the rolling file log.</summary>
public sealed class FileLoggerOptions
{
    /// <summary>Directory that holds log files.</summary>
    public string Directory { get; set; } = NexusPaths.LogDirectory;

    /// <summary>Minimum level written to disk.</summary>
    public LogLevel MinimumLevel { get; set; } = LogLevel.Information;

    /// <summary>Number of daily files retained.</summary>
    public int RetainedDays { get; set; } = 7;

    /// <summary>Maximum size of a single file before it rolls, in bytes.</summary>
    public long MaxFileBytes { get; set; } = 8 * 1024 * 1024;
}

/// <summary>
/// A small rolling file logger.
///
/// Writes are queued and drained on a background thread so logging never blocks a search
/// or an index pass, and the writer is deliberately conservative: if the log cannot be
/// written, the application carries on silently rather than failing.
/// </summary>
public sealed class FileLoggerProvider : ILoggerProvider
{
    private readonly FileLoggerOptions _options;
    private readonly BlockingCollection<string> _queue = new(new ConcurrentQueue<string>(), 8192);
    private readonly Thread _writer;
    private readonly CancellationTokenSource _shutdown = new();
    private bool _disposed;

    /// <summary>Creates the provider and starts its writer thread.</summary>
    public FileLoggerProvider(FileLoggerOptions options)
    {
        _options = options;
        System.IO.Directory.CreateDirectory(_options.Directory);
        TryPruneOldLogs();

        _writer = new Thread(WriteLoop)
        {
            IsBackground = true,
            Name = "NEXUS log writer",
            Priority = ThreadPriority.BelowNormal,
        };
        _writer.Start();
    }

    /// <summary>Path of the file currently being written.</summary>
    public string CurrentFile => Path.Combine(
        _options.Directory,
        $"nexus-{DateTime.Now.ToString("yyyyMMdd", CultureInfo.InvariantCulture)}.log");

    /// <inheritdoc />
    public ILogger CreateLogger(string categoryName) => new FileLogger(this, categoryName, _options.MinimumLevel);

    internal void Enqueue(string line)
    {
        // Never block the caller: dropping a log line under extreme pressure is strictly
        // better than stalling an index pass.
        _queue.TryAdd(line);
    }

    private void WriteLoop()
    {
        var buffer = new StringBuilder(8192);

        try
        {
            foreach (var line in _queue.GetConsumingEnumerable(_shutdown.Token))
            {
                buffer.AppendLine(line);

                // Coalesce whatever else is already queued into one write.
                while (buffer.Length < 32 * 1024 && _queue.TryTake(out var extra))
                {
                    buffer.AppendLine(extra);
                }

                Flush(buffer);
                buffer.Clear();
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }
        catch (InvalidOperationException)
        {
            // The collection was completed while enumerating.
        }

        while (_queue.TryTake(out var remaining))
        {
            buffer.AppendLine(remaining);
        }

        if (buffer.Length > 0)
        {
            Flush(buffer);
        }
    }

    private void Flush(StringBuilder buffer)
    {
        try
        {
            var path = CurrentFile;
            var info = new FileInfo(path);
            if (info.Exists && info.Length > _options.MaxFileBytes)
            {
                var rolled = Path.Combine(
                    _options.Directory,
                    $"nexus-{DateTime.Now:yyyyMMdd-HHmmss}.log");
                File.Move(path, rolled);
            }

            File.AppendAllText(path, buffer.ToString(), Encoding.UTF8);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // Diagnostics must never take the application down.
        }
    }

    private void TryPruneOldLogs()
    {
        try
        {
            var cutoff = DateTime.UtcNow.AddDays(-Math.Max(1, _options.RetainedDays));
            foreach (var file in System.IO.Directory.GetFiles(_options.Directory, "nexus-*.log"))
            {
                if (File.GetLastWriteTimeUtc(file) < cutoff)
                {
                    File.Delete(file);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Retention is best-effort.
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _queue.CompleteAdding();
        _writer.Join(TimeSpan.FromSeconds(2));
        _shutdown.Cancel();
        _shutdown.Dispose();
        _queue.Dispose();
    }

    /// <summary>The logger handed to each category.</summary>
    private sealed class FileLogger(FileLoggerProvider provider, string category, LogLevel minimum) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= minimum && logLevel != LogLevel.None;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel))
            {
                return;
            }

            ArgumentNullException.ThrowIfNull(formatter);

            var message = formatter(state, exception);
            if (string.IsNullOrEmpty(message) && exception is null)
            {
                return;
            }

            var shortCategory = category.LastIndexOf('.') is var dot && dot >= 0 && dot < category.Length - 1
                ? category[(dot + 1)..]
                : category;

            var builder = new StringBuilder(160)
                .Append(DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss.fff zzz", CultureInfo.InvariantCulture))
                .Append(" [").Append(Abbreviate(logLevel)).Append("] ")
                .Append(shortCategory).Append(": ")
                .Append(message);

            if (exception is not null)
            {
                builder.AppendLine().Append(exception);
            }

            provider.Enqueue(builder.ToString());
        }

        private static string Abbreviate(LogLevel level) => level switch
        {
            LogLevel.Trace => "TRC",
            LogLevel.Debug => "DBG",
            LogLevel.Information => "INF",
            LogLevel.Warning => "WRN",
            LogLevel.Error => "ERR",
            LogLevel.Critical => "CRT",
            _ => "___",
        };
    }
}
