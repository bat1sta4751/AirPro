using System.Collections.Concurrent;
using System.Text;
using System.Threading.Channels;
using AirPro.Core.Config;

namespace AirPro.Core.Diagnostics;

public enum LogLevel
{
    Debug,
    Info,
    Warning,
    Error
}

public sealed record LogEntry(DateTime Timestamp, LogLevel Level, string Category, string Message)
{
    public override string ToString() =>
        $"[{Timestamp:HH:mm:ss.fff}] [{Level,-7}] [{Category}] {Message}";
}

public static class AirProLogger
{
    private const int MaxEntries = 800;
    private static readonly ConcurrentQueue<LogEntry> Entries = new();
    private static readonly string LogFilePath = Path.Combine(AirProSettings.SettingsDirectory, "airpro.log");
    private static readonly Channel<string> DiskQueue = Channel.CreateBounded<string>(new BoundedChannelOptions(2048)
    {
        SingleReader = true,
        SingleWriter = false,
        FullMode = BoundedChannelFullMode.DropOldest
    });
    private static readonly object WriterInitLock = new();
    private static bool _writerStarted;
    private static StreamWriter? _writer;

    public static event Action<LogEntry>? EntryAdded;

    static AirProLogger()
    {
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Flush();
    }

    public static void Debug(string category, string message) => Log(LogLevel.Debug, category, message);
    public static void Info(string category, string message) => Log(LogLevel.Info, category, message);
    public static void Warn(string category, string message) => Log(LogLevel.Warning, category, message);
    public static void Error(string category, string message) => Log(LogLevel.Error, category, message);

    public static void Log(LogLevel level, string category, string message)
    {
        var entry = new LogEntry(DateTime.Now, level, category, message);
        Entries.Enqueue(entry);
        while (Entries.Count > MaxEntries)
            Entries.TryDequeue(out _);

        EnsureWriterStarted();
        DiskQueue.Writer.TryWrite(entry.ToString());
        EntryAdded?.Invoke(entry);
    }

    private static void EnsureWriterStarted()
    {
        if (_writerStarted) return;
        lock (WriterInitLock)
        {
            if (_writerStarted) return;
            _writerStarted = true;
            _ = Task.Run(DiskWriterLoopAsync);
        }
    }

    private static async Task DiskWriterLoopAsync()
    {
        try
        {
            Directory.CreateDirectory(AirProSettings.SettingsDirectory);
            _writer = new StreamWriter(
                new FileStream(LogFilePath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite, 4096),
                Encoding.UTF8)
            {
                AutoFlush = false
            };
            await _writer.WriteLineAsync($"=== AirPro Log Started {DateTime.Now:yyyy-MM-dd HH:mm:ss} ===");
            await _writer.FlushAsync();

            var reader = DiskQueue.Reader;
            while (await reader.WaitToReadAsync().ConfigureAwait(false))
            {
                while (reader.TryRead(out string? line))
                {
                    await _writer.WriteLineAsync(line).ConfigureAwait(false);
                }
                await _writer.FlushAsync().ConfigureAwait(false);
            }
        }
        catch { }
    }

    public static void Flush()
    {
        try
        {
            while (DiskQueue.Reader.TryRead(out string? line))
                _writer?.WriteLine(line);
            _writer?.Flush();
        }
        catch { }
    }

    public static IReadOnlyList<LogEntry> GetSnapshot() => Entries.ToArray();

    public static void Clear()
    {
        while (Entries.TryDequeue(out _)) { }
    }
}
