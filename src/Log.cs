using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;

namespace ClearTunnel
{
    public enum LogLevel { Debug = 0, Info = 1, Warn = 2, Error = 3 }

    public sealed class LogEntry
    {
        public DateTime Time;
        public LogLevel Level;
        public string Category;
        public string Message;

        public override string ToString()
        {
            return string.Format("[{0:HH:mm:ss}] [{1}] [{2}] {3}", Time, Level.ToString().ToUpperInvariant(), Category, Message);
        }
    }

    public static class Log
    {
        const int Capacity = 600;
        static readonly ConcurrentQueue<LogEntry> _recent = new ConcurrentQueue<LogEntry>();
        public static event Action<LogEntry> Added;
        public static volatile bool Verbose;

        public static void Debug(string cat, string msg) { if (Verbose) Write(LogLevel.Debug, cat, msg); }
        public static void Info(string cat, string msg) { Write(LogLevel.Info, cat, msg); }
        public static void Warn(string cat, string msg) { Write(LogLevel.Warn, cat, msg); }
        public static void Error(string cat, string msg) { Write(LogLevel.Error, cat, msg); }

        static void Write(LogLevel level, string cat, string msg)
        {
            var e = new LogEntry { Time = DateTime.Now, Level = level, Category = cat, Message = msg };
            _recent.Enqueue(e);
            LogEntry dropped;
            while (_recent.Count > Capacity && _recent.TryDequeue(out dropped)) { }
            var h = Added;
            if (h != null) { try { h(e); } catch { } }
        }

        public static List<LogEntry> Recent() { return new List<LogEntry>(_recent); }
    }

    public static class Stats
    {
        public static long Active, Total, BytesUp, BytesDown, DnsQueries, DnsCacheHits, Desynced, Errors;

        public static void Reset()
        {
            Interlocked.Exchange(ref Total, 0); Interlocked.Exchange(ref BytesUp, 0); Interlocked.Exchange(ref BytesDown, 0);
            Interlocked.Exchange(ref DnsQueries, 0); Interlocked.Exchange(ref DnsCacheHits, 0);
            Interlocked.Exchange(ref Desynced, 0); Interlocked.Exchange(ref Errors, 0);
        }

        public static string FormatBytes(long b)
        {
            if (b < 1024) return b + " B";
            if (b < 1024L * 1024) return (b / 1024.0).ToString("F1") + " KB";
            if (b < 1024L * 1024 * 1024) return (b / 1048576.0).ToString("F1") + " MB";
            return (b / 1073741824.0).ToString("F2") + " GB";
        }
    }
}
