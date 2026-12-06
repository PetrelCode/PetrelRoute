using System.Text;

namespace PetrelRoute.Services;

/// <summary>极简文件日志。服务模式下没有控制台，日志是这个工具唯一的可观测入口。</summary>
public sealed class FileLoggerProvider : ILoggerProvider
{
    private readonly string _dir;
    private readonly object _lock = new();
    private const long MaxBytes = 5 * 1024 * 1024;

    public FileLoggerProvider(string? dir = null)
    {
        _dir = dir ?? Path.Combine(AppPaths.DataDir, "logs");
    }

    public ILogger CreateLogger(string categoryName) => new FileLogger(this, categoryName);

    internal void Write(string line)
    {
        try
        {
            lock (_lock)
            {
                Directory.CreateDirectory(_dir);
                var file = Path.Combine(_dir, $"petrelroute-{DateTime.Now:yyyyMMdd}.log");
                var info = new FileInfo(file);
                if (info.Exists && info.Length > MaxBytes) return;
                File.AppendAllText(file, line + Environment.NewLine, Encoding.UTF8);
            }
        }
        catch { /* 日志失败不能影响主流程 */ }
    }

    public void Dispose() { }

    private sealed class FileLogger : ILogger
    {
        private readonly FileLoggerProvider _provider;
        private readonly string _category;
        private readonly string _short;

        public FileLogger(FileLoggerProvider provider, string category)
        {
            _provider = provider;
            _category = category;
            var dot = category.LastIndexOf('.');
            _short = dot >= 0 ? category[(dot + 1)..] : category;
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel)) return;

            var level = logLevel switch
            {
                LogLevel.Trace => "TRC",
                LogLevel.Debug => "DBG",
                LogLevel.Information => "INF",
                LogLevel.Warning => "WRN",
                LogLevel.Error => "ERR",
                _ => "CRT"
            };

            var sb = new StringBuilder();
            sb.Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff")).Append(" [").Append(level).Append("] ");
            sb.Append(_short).Append(": ").Append(formatter(state, exception));
            if (exception is not null)
                sb.Append(" | ").Append(exception.GetType().Name).Append(": ").Append(exception.Message);

            _provider.Write(sb.ToString());
        }
    }
}
