using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using QuickTranslate.Services;

namespace QuickTranslate.Launcher;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        var background = args.Contains("--background", StringComparer.OrdinalIgnoreCase);
        try
        {
            if (!string.Equals(Environment.ProcessPath, UpdatePaths.Launcher, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"请先将启动器保存到以下位置再运行：\n{UpdatePaths.Launcher}");
            using var identity = WindowsIdentity.GetCurrent();
            if (new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
                throw new InvalidOperationException("请以普通用户身份运行自动更新启动器。");

            // Serialize logon, unlock and desktop launches. A second invocation
            // can forward to the existing single instance without checking GitHub.
            using var gate = new Mutex(false, @"Local\QuickTranslate.Launcher");
            try
            {
                if (!gate.WaitOne(TimeSpan.FromSeconds(110))) throw new TimeoutException("更新仍在进行中。");
            }
            catch (AbandonedMutexException) { }
            try
            {
                var running = RunningInstance();
                if (running != null)
                {
                    if (!background) Start(running, args);
                    return 0;
                }

                using var client = new HttpClient { MaxResponseContentBufferSize = 1024 * 1024 };
                client.DefaultRequestHeaders.UserAgent.ParseAdd("QuickTranslate-Launcher/1.0");
                var store = new ReleaseStore(UpdatePaths.Root, client);
                var local = store.FindInstalled();
                var target = store.SelectAsync(local, Log).GetAwaiter().GetResult();
                try
                {
                    Start(target.Executable, args);
                }
                catch (Exception ex) when (local != null && local != target)
                {
                    Log(ex);
                    Start(local.Executable, args);
                }
                return 0;
            }
            finally
            {
                gate.ReleaseMutex();
            }
        }
        catch (Exception ex)
        {
            Log(ex);
            if (!background) MessageBox(IntPtr.Zero, ex.Message, "QuickTranslate 启动失败", 0x10);
            return 1;
        }
    }

    private static string? RunningInstance()
    {
        using var current = Process.GetCurrentProcess();
        foreach (var process in Process.GetProcessesByName("QuickTranslate"))
        {
            using (process)
            {
                try
                {
                    if (process.SessionId == current.SessionId &&
                        process.MainModule?.FileName is { } path &&
                        path.StartsWith(Path.Combine(UpdatePaths.Root, "versions") + Path.DirectorySeparatorChar,
                            StringComparison.OrdinalIgnoreCase))
                        return path;
                }
                catch (InvalidOperationException) { }
                catch (System.ComponentModel.Win32Exception) { }
            }
        }
        return null;
    }

    private static void Start(string path, string[] args)
    {
        var info = new ProcessStartInfo(path) { WorkingDirectory = Path.GetDirectoryName(path)! };
        foreach (var arg in args)
        {
            if (arg is "--background" or "--ask") info.ArgumentList.Add(arg);
        }
        using var process = Process.Start(info) ?? throw new InvalidOperationException("无法启动 QuickTranslate。");
        if (process.WaitForExit(2000) && process.ExitCode != 0)
            throw new InvalidOperationException($"QuickTranslate 启动失败（{process.ExitCode}）。");
    }

    private static void Log(Exception error)
    {
        try
        {
            File.WriteAllText(Path.Combine(UpdatePaths.Root, "last-launch-error.log"),
                $"{DateTimeOffset.Now:u} {error.GetType().Name}: {error.Message}");
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    [DllImport("user32.dll", EntryPoint = "MessageBoxW", CharSet = CharSet.Unicode)]
    private static extern int MessageBox(IntPtr owner, string text, string title, uint style);
}
