using System;
using System.IO;
using System.Linq;
using System.Text;
using BepInEx.Logging;
using UnityEngine;
using DateTime = System.DateTime;

namespace DirectorJP;

// Crash forensics. BepInEx's LogOutput.log is overwritten at every start, so a crashed session's log is lost.
// This keeps one file per session in BepInEx/DirectorJP/logs, flushed line by line:
//   - every BepInEx log line (ours and other plugins')
//   - Unity's own warnings / errors / exceptions / asserts (FM logs there before its "重大なエラー")
internal sealed class SessionLog : ILogListener
{
    static StreamWriter s_w;
    static readonly object s_lock = new();
    static Application.LogCallback s_unityCb; // kept alive: Unity holds it natively

    internal static string FilePath { get; private set; }

    internal static void Start()
    {
        try
        {
            var dir = Path.Combine(BepInEx.Paths.BepInExRootPath, "DirectorJP", "logs");
            Directory.CreateDirectory(dir);
            foreach (var old in new DirectoryInfo(dir).GetFiles("session_*.log").OrderByDescending(f => f.Name).Skip(15))
                try { old.Delete(); } catch { }
            FilePath = Path.Combine(dir, $"session_{DateTime.Now:yyyyMMdd_HHmmss}.log");
            s_w = new StreamWriter(new FileStream(FilePath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite), new UTF8Encoding(false))
            { AutoFlush = true };
            BepInEx.Logging.Logger.Listeners.Add(new SessionLog());
            s_unityCb = (Application.LogCallback)(Action<string, string, LogType>)OnUnityLog;
            Application.add_logMessageReceivedThreaded(s_unityCb);
            Write("session", "started");
        }
        catch (Exception e) { Plugin.Log.LogWarning($"session log failed: {e.Message}"); }
    }

    static void OnUnityLog(string condition, string stack, LogType type)
    {
        if (type == LogType.Log) return;
        var st = string.IsNullOrEmpty(stack) ? "" : "\n    " + string.Join("\n    ", stack.Split('\n').Take(12));
        Write("unity:" + type, condition + st);
    }

    internal static void Write(string source, string text)
    {
        if (s_w == null) return;
        lock (s_lock)
        {
            try { s_w.WriteLine($"{DateTime.Now:HH:mm:ss.fff} [{source}] {text}"); } catch { }
        }
    }

    public LogLevel LogLevelFilter => LogLevel.All;

    public void LogEvent(object sender, LogEventArgs e) => Write($"{e.Level}:{e.Source.SourceName}", e.Data?.ToString());

    public void Dispose() { }
}
