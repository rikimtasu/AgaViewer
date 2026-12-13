using System;
using System.IO;
using System.Text;
using UnityEngine;

namespace AgaViewer.Core
{
    /// <summary>
    /// Optional runtime debug logger capturing all Unity warnings/errors/exceptions plus
    /// detailed AgaViewer diagnostics (folder scanning, AssetBundle decryption/loading,
    /// catalog classification, mirror reflections, rendering quality, and 3D export).
    /// Uses an O(1) circular ring buffer, monotonic Version counter, and a persistent buffered
    /// StreamWriter instead of opening/closing the log file on every log call.
    /// </summary>
    public static class AgaDebugLog
    {
        private const string PrefKey = "AgaDebugLogging";
        private const int MaxBufferedEntries = 400;

        public struct LogEntry
        {
            public string Timestamp;
            public LogType Type;
            public string Category;
            public string Message;
        }

        private static readonly object LockObj = new object();
        private static readonly LogEntry[] Ring = new LogEntry[MaxBufferedEntries];
        private static int _ringHead;
        private static int _ringCount;
        private static int _version;
        private static bool _initialized;
        private static bool _enabled;
        private static string _logFilePath;
        private static StreamWriter _fileWriter;
        private static int _pendingFlushLines;
        private static int _warnCount;
        private static int _errorCount;

        public static int Version { get { lock (LockObj) return _version; } }

        public static bool Enabled
        {
            get => _enabled;
            set
            {
                if (_enabled == value) return;
                _enabled = value;
                PlayerPrefs.SetInt(PrefKey, value ? 1 : 0);
                PlayerPrefs.Save();
                if (value)
                {
                    WriteHeaderToFile();
                    Info("Debug", $"Debug logging ENABLED. Writing live log to: {LogFilePath}");
                }
                else
                {
                    CloseWriter();
                }
            }
        }

        public static string LogFilePath
        {
            get
            {
                if (string.IsNullOrEmpty(_logFilePath))
                {
#if !UNITY_EDITOR
                    try
                    {
                        string exeDir = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
                        _logFilePath = Path.Combine(exeDir, "AgaViewer_debug.log");
                    }
                    catch
                    {
                        _logFilePath = Path.Combine(Application.persistentDataPath, "AgaViewer_debug.log");
                    }
#else
                    _logFilePath = Path.Combine(Application.persistentDataPath, "AgaViewer_debug.log");
#endif
                }
                return _logFilePath;
            }
        }

        public static int WarnCount { get { lock (LockObj) return _warnCount; } }
        public static int ErrorCount { get { lock (LockObj) return _errorCount; } }
        public static int EntryCount { get { lock (LockObj) return _ringCount; } }

        public static void Initialize()
        {
            if (_initialized) return;
            _initialized = true;
            _enabled = PlayerPrefs.GetInt(PrefKey, 0) != 0;
            Application.logMessageReceivedThreaded += OnUnityLog;

            if (_enabled)
            {
                WriteHeaderToFile();
                Info("System", $"AgaViewer started | GPU: {SystemInfo.graphicsDeviceName} ({SystemInfo.graphicsDeviceType}) | MaxTex: {SystemInfo.maxTextureSize} | VRAM: {SystemInfo.graphicsMemorySize} MB");
            }
        }

        public static void Info(string category, string message)
        {
            if (!_enabled) return;
            Append(LogType.Log, category, message);
        }

        public static void Warn(string category, string message)
        {
            Append(LogType.Warning, category, message);
        }

        public static void Error(string category, string message)
        {
            Append(LogType.Error, category, message);
        }

        private static void OnUnityLog(string condition, string stackTrace, LogType type)
        {
            // Always buffer errors/exceptions/warnings even if verbose info logging is off;
            // capture normal Debug.Log messages when debug logging is enabled.
            if (!_enabled && type == LogType.Log)
                return;

            string msg = (type == LogType.Exception && !string.IsNullOrEmpty(stackTrace))
                ? $"{condition}\n{stackTrace}"
                : condition;
            Append(type, "Unity", msg);
        }

        private static void EnsureWriterLocked()
        {
            if (_fileWriter != null) return;
            try
            {
                var fs = new FileStream(LogFilePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite, 16384);
                _fileWriter = new StreamWriter(fs, Encoding.UTF8, 16384) { AutoFlush = false };
            }
            catch { }
        }

        private static void CloseWriter()
        {
            lock (LockObj)
            {
                if (_fileWriter != null)
                {
                    try { _fileWriter.Flush(); _fileWriter.Dispose(); } catch { }
                    _fileWriter = null;
                    _pendingFlushLines = 0;
                }
            }
        }

        private static void Append(LogType type, string category, string message)
        {
            string ts = DateTime.Now.ToString("HH:mm:ss.fff");
            var entry = new LogEntry
            {
                Timestamp = ts,
                Type = type,
                Category = category ?? "App",
                Message = message ?? string.Empty
            };

            lock (LockObj)
            {
                int writeIdx;
                if (_ringCount < MaxBufferedEntries)
                {
                    writeIdx = (_ringHead + _ringCount) % MaxBufferedEntries;
                    _ringCount++;
                }
                else
                {
                    writeIdx = _ringHead;
                    _ringHead = (_ringHead + 1) % MaxBufferedEntries;
                }
                Ring[writeIdx] = entry;
                _version++;

                if (type == LogType.Warning) _warnCount++;
                else if (type == LogType.Error || type == LogType.Exception || type == LogType.Assert) _errorCount++;

                if (_enabled)
                {
                    try
                    {
                        EnsureWriterLocked();
                        if (_fileWriter != null)
                        {
                            string level = type == LogType.Warning ? "WARN"
                                         : (type == LogType.Error || type == LogType.Exception || type == LogType.Assert) ? "ERR "
                                         : "INFO";
                            _fileWriter.Write('[');
                            _fileWriter.Write(ts);
                            _fileWriter.Write("] [");
                            _fileWriter.Write(level);
                            _fileWriter.Write("] [");
                            _fileWriter.Write(entry.Category);
                            _fileWriter.Write("] ");
                            _fileWriter.WriteLine(entry.Message);

                            _pendingFlushLines++;
                            if (type != LogType.Log || _pendingFlushLines >= 16)
                            {
                                _fileWriter.Flush();
                                _pendingFlushLines = 0;
                            }
                        }
                    }
                    catch { }
                }
            }
        }

        private static void WriteHeaderToFile()
        {
            lock (LockObj)
            {
                try
                {
                    EnsureWriterLocked();
                    if (_fileWriter != null)
                    {
                        _fileWriter.WriteLine();
                        _fileWriter.Write("========== AgaViewer Debug Log (");
                        _fileWriter.Write(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
                        _fileWriter.WriteLine(") ==========");
                        _fileWriter.Flush();
                        _pendingFlushLines = 0;
                    }
                }
                catch { }
            }
        }

        public static LogEntry[] GetSnapshot()
        {
            lock (LockObj)
            {
                if (_ringCount == 0) return Array.Empty<LogEntry>();
                var arr = new LogEntry[_ringCount];
                int first = Math.Min(_ringCount, MaxBufferedEntries - _ringHead);
                Array.Copy(Ring, _ringHead, arr, 0, first);
                int second = _ringCount - first;
                if (second > 0)
                    Array.Copy(Ring, 0, arr, first, second);
                return arr;
            }
        }

        public static void Clear()
        {
            lock (LockObj)
            {
                Array.Clear(Ring, 0, Ring.Length);
                _ringHead = 0;
                _ringCount = 0;
                _warnCount = 0;
                _errorCount = 0;
                _version++;
            }
        }

        public static string BuildFullText()
        {
            var sb = new StringBuilder(4096);
            var snap = GetSnapshot();
            for (int i = 0; i < snap.Length; i++)
            {
                var e = snap[i];
                sb.Append('[').Append(e.Timestamp).Append("] [").Append(e.Type).Append("] [").Append(e.Category).Append("] ").AppendLine(e.Message);
            }
            return sb.ToString();
        }
    }
}
