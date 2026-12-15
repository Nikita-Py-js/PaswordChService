using System;
using System.Diagnostics;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;

namespace PaswordChService
{
    /// <summary>Логирование: текстовый файл + журнал событий Windows.</summary>
    public static class Logger
    {
        private static readonly object _lock = new object();
        private const string EventSource = "PaswordChService";
        private const string EventLogName = "Application";

        private static string _logDir = @"C:\PaswordCh\Logs";
        private static string _logFile;

        /// <summary>Если true — сообщения также выводятся в Console.Out.</summary>
        public static bool ConsoleEcho { get; set; } = false;

        public static void Initialize(string logDir)
        {
            _logDir = logDir;
            Directory.CreateDirectory(_logDir);
            _logFile = Path.Combine(_logDir, "service.log");
            EnsureEventSource();
        }

        private static void EnsureEventSource()
        {
            try
            {
                if (!EventLog.SourceExists(EventSource))
                    EventLog.CreateEventSource(EventSource, EventLogName);
            }
            catch { /* нет прав — пишем только в файл */ }
        }

        public static void Info(string msg) => Write("INFO", msg);
        public static void Warn(string msg) => Write("WARN", msg);
        public static void Error(string msg) => Write("ERROR", msg);
        public static void Error(string msg, Exception ex) => Write("ERROR", msg + " :: " + ex);

        private static void Write(string level, string message)
        {
            var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} [{level}] {message}";

            lock (_lock)
            {
                try
                {
                    Directory.CreateDirectory(_logDir);
                    File.AppendAllText(_logFile, line + Environment.NewLine);
                }
                catch { }
            }

            if (ConsoleEcho)
            {
                try { Console.WriteLine(line); } catch { }
            }

            try
            {
                var type = level == "ERROR" ? EventLogEntryType.Error
                         : level == "WARN" ? EventLogEntryType.Warning
                         : EventLogEntryType.Information;
                EventLog.WriteEntry(EventSource, message, type);
            }
            catch { }
        }

        // Один файл на цикл. Ссылки нельзя передавать в Write (Event Log и консоль).
        internal sealed class LinkJournal : IDisposable
        {
            private StreamWriter _writer;
            private bool _failed;

            internal void Append(string username, string url, int views, int minutes)
            {
                lock (this)
                {
                    if (_failed) return;
                    try
                    {
                        if (_writer == null)
                        {
                            var security = new FileSecurity();
                            security.SetAccessRuleProtection(true, false);
                            foreach (var sid in new[] { WellKnownSidType.LocalSystemSid, WellKnownSidType.BuiltinAdministratorsSid })
                                security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(sid, null),
                                    FileSystemRights.FullControl, AccessControlType.Allow));

                            var dir = Path.Combine(_logDir, "Private");
                            Directory.CreateDirectory(dir);
                            var path = Path.Combine(dir, $"links_{DateTime.Now:yyyyMMdd_HHmmss}_{Guid.NewGuid():N}.txt");
                            // ACL задаётся при создании. Не открываем существующие файлы.
                            var stream = new FileStream(path, FileMode.CreateNew,
                                FileSystemRights.Write | FileSystemRights.ReadPermissions, FileShare.Read, 4096,
                                FileOptions.None, security);
                            try
                            {
                                if (!stream.GetAccessControl().AreAccessRulesProtected)
                                    throw new UnauthorizedAccessException();
                                _writer = new StreamWriter(stream, Encoding.UTF8) { AutoFlush = true };
                            }
                            catch { stream.Dispose(); throw; }
                            Info("Закрытый журнал ссылок: " + path);
                        }
                        _writer.WriteLine($"{DateTimeOffset.Now:o}\t{username}\t{views}\t{minutes}\t{url}");
                    }
                    catch (Exception ex)
                    {
                        _failed = true;
                        Error("Запись закрытого журнала отключена до конца цикла: " + ex.GetType().Name);
                    }
                }
            }

            public void Dispose()
            {
                try { _writer?.Dispose(); }
                catch (IOException) { Error("Не удалось закрыть журнал ссылок."); }
            }
        }

        public static void ArchiveOldLogs(string logDir, int olderThanHours = 24)
        {
            try
            {
                if (!Directory.Exists(logDir)) return;
                foreach (var f in Directory.GetFiles(logDir, "*.log"))
                {
                    if (File.GetLastWriteTime(f) < DateTime.Now.AddHours(-olderThanHours))
                    {
                        var newName = Path.Combine(logDir,
                            Path.GetFileNameWithoutExtension(f) + "_" +
                            DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".log.bak");
                        File.Move(f, newName);
                    }
                }
                Info("Ротация логов выполнена.");
            }
            catch (Exception ex) { Error("Ошибка ротации логов", ex); }
        }
    }
}
