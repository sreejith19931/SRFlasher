using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace SRFlasher.Services
{
    /// <summary>
    /// Structured logging service for consistent, leveled logging throughout the application.
    /// This is a simplified version that doesn't depend on external libraries to ensure compatibility.
    /// </summary>
    public class LoggingService
    {
        private static LoggingService _instance;
        private readonly string _logFilePath;
        private readonly bool _enableFileLogging;

        public enum LogLevel
        {
            Verbose,
            Debug,
            Information,
            Warning,
            Error,
            Fatal
        }

        private LoggingService()
        {
            _logFilePath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "SRFlasher",
                "Logs",
                $"app-{DateTime.Now:yyyy-MM-dd}.log"
            );

            _enableFileLogging = true;
            EnsureLogDirectoryExists();
        }

        /// <summary>
        /// Gets the singleton instance of the logging service.
        /// </summary>
        public static LoggingService Instance
        {
            get
            {
                if (_instance == null)
                {
                    lock (typeof(LoggingService))
                    {
                        if (_instance == null)
                        {
                            _instance = new LoggingService();
                        }
                    }
                }
                return _instance;
            }
        }

        private void EnsureLogDirectoryExists()
        {
            try
            {
                string directory = Path.GetDirectoryName(_logFilePath);
                if (!Directory.Exists(directory))
                {
                    Directory.CreateDirectory(directory);
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Failed to create log directory: {ex.Message}");
            }
        }

        private void WriteLog(LogLevel level, string messageTemplate, params object[] propertyValues)
        {
            try
            {
                string timestamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff");
                string levelStr = level.ToString().ToUpper().PadRight(4);

                string message = messageTemplate;
                if (propertyValues != null && propertyValues.Length > 0)
                {
                    message = FillPlaceholders(messageTemplate, propertyValues);
                }

                string logEntry = $"{timestamp} [{levelStr}] {message}";

                // Write to debug output
                System.Diagnostics.Debug.WriteLine(logEntry);

                // Write to file if enabled. One open writer per log file: a
                // flash writes hundreds of lines, and an open/close per line
                // ran on the UI thread.
                if (_enableFileLogging)
                    AppendToFile(logEntry);
            }
            catch { /* Silently fail */ }
        }

        private StreamWriter _writer;
        private string _writerPath;
        private readonly object _writerLock = new object();

        private void AppendToFile(string line)
        {
            lock (_writerLock)
            {
                try
                {
                    var path = _logFilePath;
                    if (_writer == null || !string.Equals(_writerPath, path, StringComparison.OrdinalIgnoreCase))
                    {
                        try { _writer?.Dispose(); } catch { }
                        var dir = Path.GetDirectoryName(path);
                        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                        var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
                        _writer = new StreamWriter(stream, System.Text.Encoding.UTF8) { AutoFlush = true };
                        _writerPath = path;
                    }
                    _writer.WriteLine(line);
                }
                catch
                {
                    // A failed write must not lose the log for good: drop the
                    // writer and try again on the next line.
                    try { _writer?.Dispose(); } catch { }
                    _writer = null;
                    _writerPath = null;
                }
            }
        }

        /// <summary>
        /// Log a verbose message.
        /// </summary>
        /// <summary>
        /// Replace {Name} placeholders with their values, in order. The logging
        /// templates use semantic names ({FileName}, {Message}, {FilePath} …)
        /// that string.Format cannot fill (literal braces throw), which used to
        /// leave raw templates in the log file.
        /// </summary>
        private static string FillPlaceholders(string template, object[] values)
        {
            int vi = 0;
            var sb = new System.Text.StringBuilder(template.Length + 64);
            for (int i = 0; i < template.Length; i++)
            {
                char c = template[i];
                if (c == '{' && vi < values.Length)
                {
                    int close = template.IndexOf('}', i + 1);
                    if (close > i)
                    {
                        sb.Append(values[vi]?.ToString() ?? "null");
                        vi++;
                        i = close;
                        continue;
                    }
                }
                sb.Append(c);
            }
            // More values than holes: append the rest so nothing is lost.
            for (; vi < values.Length; vi++)
                sb.Append(" [").Append(values[vi]?.ToString() ?? "null").Append(']');
            return sb.ToString();
        }

        public void Verbose(string messageTemplate, params object[] propertyValues)
        {
            WriteLog(LogLevel.Verbose, messageTemplate, propertyValues);
        }

        /// <summary>
        /// Log a debug message.
        /// </summary>
        public void Debug(string messageTemplate, params object[] propertyValues)
        {
            WriteLog(LogLevel.Debug, messageTemplate, propertyValues);
        }

        /// <summary>
        /// Log an informational message.
        /// </summary>
        public void Information(string messageTemplate, params object[] propertyValues)
        {
            WriteLog(LogLevel.Information, messageTemplate, propertyValues);
        }

        /// <summary>
        /// Log a warning message.
        /// </summary>
        public void Warning(string messageTemplate, params object[] propertyValues)
        {
            WriteLog(LogLevel.Warning, messageTemplate, propertyValues);
        }

        /// <summary>
        /// Log an error message.
        /// </summary>
        public void Error(string messageTemplate, params object[] propertyValues)
        {
            WriteLog(LogLevel.Error, messageTemplate, propertyValues);
        }

        /// <summary>
        /// Log a fatal error message.
        /// </summary>
        public void Fatal(string messageTemplate, params object[] propertyValues)
        {
            WriteLog(LogLevel.Fatal, messageTemplate, propertyValues);
        }

        /// <summary>
        /// Get the path to the current log file.
        /// </summary>
        public string GetLogFilePath()
        {
            return _logFilePath;
        }

        /// <summary>
        /// Get the directory path where logs are stored.
        /// </summary>
        public string GetLogDirectory()
        {
            return Path.GetDirectoryName(_logFilePath);
        }

        /// <summary>
        /// Flush any pending log entries.
        /// </summary>
        public void Flush()
        {
            // No-op for file-based logging
        }

        /// <summary>
        /// Deletes daily app logs older than <paramref name="keepDays"/> so
        /// the log folder does not grow forever. Crash logs (crash-*.log) are
        /// never pruned by this.
        /// </summary>
        public void PruneOldLogs(int keepDays = 30)
        {
            try
            {
                var dir = GetLogDirectory();
                if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return;
                var cutoff = DateTime.Now.AddDays(-keepDays);
                foreach (var file in Directory.GetFiles(dir, "app-*.log"))
                {
                    if (File.GetLastWriteTime(file) < cutoff)
                    {
                        try { File.Delete(file); }
                        catch { /* in use or permission — keep it, retry next startup */ }
                    }
                }
            }
            catch
            {
                // Pruning is housekeeping — a failure here must never block startup.
            }
        }
    }
}
