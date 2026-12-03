using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEngine;

namespace AgaViewer.Core
{
    /// <summary>
    /// Optional runtime debug logger capturing all Unity warnings/errors/exceptions plus
    /// detailed AgaViewer diagnostics (folder scanning, AssetBundle decryption/loading,
    /// catalog classification, mirror reflections, rendering quality, and 3D export).
    /// Persists toggle in PlayerPrefs and writes live to AgaViewer_debug.log when enabled.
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
        private static readonly List<LogEntry> Entries = new List<LogEntry>(MaxBufferedEntries);
        private static bool _initialized;
        private static bool _enabled;
        private static string _logFilePath;
        private static int _warnCount;
        private static int _errorCount;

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
        public static int EntryCount { get { lock (LockObj) return Entries.Count; } }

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
                if (Entries.Count >= MaxBufferedEntries)
                    Entries.RemoveAt(0);
                Entries.Add(entry);

                if (type == LogType.Warning) _warnCount++;
                else if (type == LogType.Error || type == LogType.Exception || type == LogType.Assert) _errorCount++;

                if (_enabled)
                {
                    try
                    {
                        string level = type == LogType.Warning ? "WARN"
                                     : (type == LogType.Error || type == LogType.Exception || type == LogType.Assert) ? "ERR "
                                     : "INFO";
                        string line = $"[{ts}] [{level}] [{entry.Category}] {entry.Message}{Environment.NewLine}";
                        File.AppendAllText(LogFilePath, line, Encoding.UTF8);
                    }
                    catch { }
                }
            }
        }

        private static void WriteHeaderToFile()
        {
            try
            {
                string hdr = $"{Environment.NewLine}========== AgaViewer Debug Log ({DateTime.Now:yyyy-MM-dd HH:mm:ss}) =========={Environment.NewLine}";
                File.AppendAllText(LogFilePath, hdr, Encoding.UTF8);
            }
            catch { }
        }

        public static LogEntry[] GetSnapshot()
        {
            lock (LockObj)
                return Entries.ToArray();
        }

        public static void Clear()
        {
            lock (LockObj)
            {
                Entries.Clear();
                _warnCount = 0;
                _errorCount = 0;
            }
        }

        public static string BuildFullText()
        {
            var sb = new StringBuilder();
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
