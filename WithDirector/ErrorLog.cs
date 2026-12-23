using System.Diagnostics;
using System.Net.Sockets;
using System.Reflection;
using System.Text;

namespace WithDirector;

// The error record a fix or an update is made from: every error whole, with the version of the app
// and the build of FM it happened on. One file for all saves, errors.log. Nothing is sent anywhere: 「エラー報告を作る」
// on the log page puts it together with the plugin's errors in one text file, which the user passes on himself.
internal static class ErrorLog
{
    const long MaxBytes = 1 << 20;
    static readonly object Gate = new();
    static readonly Dictionary<string, int> Seen = new(); // this session: the same error → how often
    static string PathOf => Path.Combine(SaveFiles.Root, "errors.log");
    static string PreviousPath => Path.Combine(SaveFiles.Root, "errors.previous.log");
    internal static string ReportPath => Path.Combine(SaveFiles.Root, "error-report.txt");

    internal static string AppVersion => typeof(ErrorLog).Assembly.GetName().Version?.ToString(3) ?? "?";

    // what nobody caught: recorded, and the app stays (a resident app must not stand behind an error dialog)
    internal static void WatchUnhandled()
    {
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) => Log.Error("想定外のエラー：", e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Write("想定外のエラーで終了：", e.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, e) => { Write("裏の処理のエラー：", e.Exception); e.SetObserved(); };
    }

    // error: null = something FM did not answer as expected, with no exception
    internal static void Write(string what, Exception error)
    {
        if (FmIsClosed(error)) return;
        try
        {
            lock (Gate)
            {
                string place = error?.StackTrace?.Split('\n')[0].Trim();
                string key = $"{what}|{error?.GetType().Name}|{place ?? error?.Message}";
                int times = Seen[key] = Seen.GetValueOrDefault(key) + 1;
                if (times is not (1 or 10 or 100 or 1000)) return; // a repeated one must not fill the file
                var text = new StringBuilder()
                    .AppendLine($"=== {DateTime.Now:yyyy-MM-dd HH:mm:ss}{(times > 1 ? AppText.Out($"　同じエラー{times}回目") : "")}")
                    .AppendLine(AppText.Out($"with Director {AppVersion}／FM {FmBuild()}／ゲーム内 {Ctx.CurrentGameDay?.ToString("yyyy-MM-dd") ?? "不明"}"))
                    .AppendLine(AppText.Out(what.TrimEnd('：', ' ')));
                if (error != null) text.AppendLine(error.ToString());
                Directory.CreateDirectory(SaveFiles.Root);
                if (File.Exists(PathOf) && new FileInfo(PathOf).Length > MaxBytes) File.Move(PathOf, PreviousPath, overwrite: true);
                File.AppendAllText(PathOf, Log.Hide(text.AppendLine().ToString()));
            }
        }
        catch (Exception unsaved) when (unsaved is IOException or UnauthorizedAccessException) { }
    }

    // FM not running is not an error of the app, and the app asks every few seconds
    static bool FmIsClosed(Exception error)
    {
        for (var e = error; e != null; e = e.InnerException)
            if (e is SocketException { SocketErrorCode: SocketError.ConnectionRefused }) return true;
        return false;
    }

    static (int Pid, string Build) s_fm;

    // The build the memory layout depends on, as the game_plugin.dll's own link time and size name it. Also keeps where
    // FM is, so that a report can be made after FM has crashed.
    internal static string FmBuild()
    {
        try
        {
            if (Process.GetProcessesByName("fm").FirstOrDefault() is not { } fm) return "停止中";
            if (s_fm.Pid == fm.Id) return s_fm.Build;
            string build = null, folder = Path.GetDirectoryName(fm.MainModule.FileName);
            foreach (ProcessModule module in fm.Modules)
                if (string.Equals(module.ModuleName, "game_plugin.dll", StringComparison.OrdinalIgnoreCase))
                {
                    using var reader = new BinaryReader(File.Open(module.FileName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
                    reader.BaseStream.Position = 0x3C;
                    reader.BaseStream.Position = reader.ReadInt32() + 8;
                    build = $"PE-{reader.ReadUInt32():X8}-{module.ModuleMemorySize:X8}";
                }
            if (Settings.Current.fmFolder != folder) { Settings.Current.fmFolder = folder; Settings.Save(); }
            if (build == null) return "起動中";
            s_fm = (fm.Id, build);
            return build;
        }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception or IOException
            or UnauthorizedAccessException or NotSupportedException) { return "不明"; }
    }

    // everything an update needs, in one file the user can read before passing it on
    internal static string MakeReport()
    {
        string fm = FmBuild();
        var text = new StringBuilder()
            .AppendLine(AppText.Out($"with Director エラー報告　{DateTime.Now:yyyy-MM-dd HH:mm}"))
            .AppendLine(AppText.Out($"アプリ {AppVersion}　FM {fm}　{System.Runtime.InteropServices.RuntimeInformation.OSDescription}"))
            .AppendLine().AppendLine(AppText.Out("---- アプリ ----"));
        lock (Gate)
        {
            string errors = string.Concat(new[] { PreviousPath, PathOf }.Where(File.Exists).Select(File.ReadAllText));
            const int Most = 200_000;
            text.AppendLine(errors.Length == 0 ? AppText.Out("記録なし") : errors.Length > Most ? errors[^Most..] : errors);
        }
        text.AppendLine(AppText.Out("---- FM のプラグイン ----"));
        var lines = PluginErrors();
        text.AppendLine(lines.Count == 0 ? AppText.Out("記録なし") : string.Join(Environment.NewLine, lines));
        Directory.CreateDirectory(SaveFiles.Root);
        File.WriteAllText(ReportPath, Log.Hide(text.ToString()), new UTF8Encoding(true));
        return ReportPath;
    }

    // the plugin's own session logs (DirectorJP's SessionLog): the warnings and errors of the last two
    static List<string> PluginErrors()
    {
        var found = new List<string>();
        if (Settings.Current.fmFolder is not string folder) return found;
        var logs = new DirectoryInfo(Path.Combine(folder, "BepInEx", "DirectorJP", "logs"));
        if (!logs.Exists) return found;
        foreach (var file in logs.GetFiles("session_*.log").OrderByDescending(file => file.Name).Take(2).Reverse())
        {
            found.Add(file.Name);
            using var reader = new StreamReader(new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
            var lines = new List<string>();
            bool within = false;
            while (reader.ReadLine() is string line)
            {
                if (!line.StartsWith("    ")) // else: the rest of the entry above (its stack)
                    within = line.Contains("[unity:Exception]") || line.Contains("[Fatal:")
                        || (line.Contains("[Error:") || line.Contains("[Warning:")) && line.Contains("with Director");
                if (within) lines.Add(line);
            }
            found.AddRange(lines.TakeLast(150));
        }
        return found;
    }
}
