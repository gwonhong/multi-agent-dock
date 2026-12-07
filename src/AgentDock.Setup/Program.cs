using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace AgentDock.Setup;

/// <summary>
/// AgentDock-Setup.exe — per-user installer, no admin rights.
///   (no args)          ask, install or update into %LOCALAPPDATA%\Programs\AgentDock, offer to start the app
///   /quiet, --quiet    no questions, no app start
/// The install folder is fixed so workspace shortcuts keep working across updates (2.7). ~/.agent-dock is never touched.
/// Start menu and "Apps &amp; features" entries are written by the installed launcher (AgentDock.exe register).
/// Exit codes: 0 installed · 1 cancelled or failed · 2 no payload · 3 install folder stayed locked.
/// A log of every run goes to %TEMP%\AgentDock-Setup.log.
/// </summary>
internal static class Program
{
    internal const string Title = "AgentDock 설치";
    private const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\AgentDock";

    [STAThread]
    private static int Main(string[] args)
    {
        var quiet = args.Any(a => a is "/quiet" or "--quiet" or "/S" or "/s");
        using var single = new Mutex(true, @"Local\AgentDock.Setup", out var first);
        if (!first)
        {
            if (!quiet) Native.Message(Title, "설치 프로그램이 이미 실행 중입니다.", error: true);
            return 1;
        }

        Log.Write($"---- setup start (quiet={quiet}, args={string.Join(' ', args)})");
        try
        {
            return Run(quiet);
        }
        catch (InstallCancelledException)
        {
            Log.Write("cancelled by the user");
            return 1;
        }
        catch (FolderLockedException e)
        {
            Log.Write("failed: " + e);
            if (!quiet) Native.Message(Title, Describe(e) + $"\n\n로그: {Log.FilePath}", error: true);
            else Console.Error.WriteLine(Describe(e));
            return 3;
        }
        catch (Exception e)
        {
            Log.Write("failed: " + e);
            if (!quiet) Native.Message(Title, "설치하지 못했습니다.\n\n" + Describe(e) + $"\n\n로그: {Log.FilePath}", error: true);
            else Console.Error.WriteLine(e);
            return 1;
        }
    }

    private static int Run(bool quiet)
    {
        var version = Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "?";
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify);
        var dest = Path.Combine(localAppData, "Programs", "AgentDock");

        using var payload = Assembly.GetExecutingAssembly().GetManifestResourceStream("payload.zip");
        if (payload is null)
        {
            if (!quiet) Native.Message(Title, "이 설치 파일에는 프로그램이 들어 있지 않습니다. scripts/build-installer.ps1로 다시 만드세요.", error: true);
            return 2;
        }

        var installed = Registry.CurrentUser.OpenSubKey(UninstallKey)?.GetValue("DisplayVersion") as string;
        Log.Write($"version {version}, installed {installed ?? "none"}, dest {dest}");
        if (!quiet)
        {
            var what = installed is null ? $"AgentDock {version}을(를) 설치합니다." : $"AgentDock {installed} → {version}(으)로 업데이트합니다.";
            var ok = Native.Confirm(Title,
                $"{what}\n\n설치 위치: {dest}\n관리자 권한은 필요하지 않습니다.\n\n" +
                "워크스페이스 데이터(~/.agent-dock)와 바로가기는 그대로 유지됩니다.\n" +
                "실행 중인 AgentDock 앱과 게이트웨이는 잠시 종료됩니다. 열려 있는 워크스페이스 Desktop 창은 그대로 두어도 되며, 게이트웨이는 설치 후 다시 시작합니다.\n\n계속할까요?");
            if (!ok) return 1;
        }

        var running = new RunningInstances(dest);
        StopOrAsk(running, quiet);

        // An earlier run that died mid-update left the previous version aside: put it back before touching anything.
        Folders.Recover(dest);
        Folders.SweepLeftovers(dest);
        var staging = Folders.FreshSibling(dest, ".new");
        try
        {
            Log.Write($"extracting to {staging}");
            Folders.RetryIo("extract", () =>
            {
                Folders.DeleteDir(staging);
                payload.Position = 0;
                ZipFile.ExtractToDirectory(payload, staging, overwriteFiles: true);
            }, attempts: 4);

            new Replacer(dest, staging, running, quiet).Run();
        }
        finally
        {
            Folders.DeleteDir(staging); // already gone on success; on failure or cancel, don't leave 100 MB behind
        }

        var launcher = Path.Combine(dest, "AgentDock.exe");
        using (var reg = Process.Start(new ProcessStartInfo(launcher, "register") { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetTempPath() }))
        {
            if (!reg!.WaitForExit(30_000)) throw new InvalidOperationException("시작 메뉴·앱 목록 등록이 끝나지 않습니다 (AgentDock.exe register).");
            if (reg.ExitCode != 0) throw new InvalidOperationException($"시작 메뉴·앱 목록 등록에 실패했습니다 (AgentDock.exe register, 코드 {reg.ExitCode}).");
        }

        // Desktop windows opened from workspaces talk to the gateway; bring it back right away.
        if (running.GatewayStopped)
        {
            Log.Write("restarting the gateway");
            Process.Start(new ProcessStartInfo(launcher, "serve") { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = dest })?.Dispose();
        }

        Log.Write("installed");
        // The app always runs (tray); asking only decides whether its window opens now.
        var open = !quiet && Native.Confirm(Title, $"AgentDock {version} 설치를 마쳤습니다.\n\n지금 AgentDock 창을 열까요? (AgentDock은 알림 영역에서 계속 실행됩니다)");
        Process.Start(new ProcessStartInfo(Path.Combine(dest, "AgentDock.App.exe"), open ? "" : "--background") { UseShellExecute = true, WorkingDirectory = dest })?.Dispose();
        return 0;
    }

    /// <summary>
    /// Every AgentDock process of this install must be gone before files change: replacing files under a running
    /// process can crash it or leave it loading a mix of versions. One that will not stop blocks the install.
    /// </summary>
    internal static void StopOrAsk(RunningInstances running, bool quiet)
    {
        while (true)
        {
            var left = running.StopAll();
            if (left.Count == 0) return;
            var message = "실행 중인 AgentDock을 종료하지 못했습니다.\n\n" + string.Join("\n", left.Select(l => " • " + l)) +
                          "\n\n관리자 권한으로 실행했다면 작업 관리자에서 직접 종료하세요.";
            if (quiet) throw new FolderLockedException(message);
            if (!Native.RetryOrCancel(Title, message + "\n\n[다시 시도]를 누르면 다시 종료해 봅니다. [취소]를 누르면 설치를 중단합니다."))
                throw new InstallCancelledException();
        }
    }

    /// <summary>Some exceptions (e.g. FileNotFoundException for an assembly) carry an empty Message.</summary>
    internal static string Describe(Exception e) => string.IsNullOrWhiteSpace(e.Message) ? e.ToString() : e.Message;
}

internal sealed class InstallCancelledException : Exception;

internal sealed class FolderLockedException(string message, Exception? inner = null) : IOException(message, inner);

internal static class Log
{
    public static string FilePath { get; } = Path.Combine(Path.GetTempPath(), "AgentDock-Setup.log");

    public static void Write(string line)
    {
        try
        {
            var fi = new FileInfo(FilePath);
            if (fi.Exists && fi.Length > 1024 * 1024) File.Move(FilePath, FilePath + ".1", overwrite: true);
            File.AppendAllText(FilePath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {line}{Environment.NewLine}");
        }
        catch { /* never fail on logging */ }
    }
}

internal static class Native
{
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int MessageBoxW(IntPtr hWnd, string text, string caption, uint type);

    private const uint MbYesNo = 0x04, MbRetryCancel = 0x05, MbIconError = 0x10, MbIconQuestion = 0x20, MbIconWarning = 0x30, MbIconInfo = 0x40;
    private const int IdYes = 6, IdRetry = 4;

    public static void Message(string caption, string text, bool error) =>
        MessageBoxW(IntPtr.Zero, text, caption, error ? MbIconError : MbIconInfo);

    public static bool Confirm(string caption, string text) =>
        MessageBoxW(IntPtr.Zero, text, caption, MbYesNo | MbIconQuestion) == IdYes;

    /// <summary>Retry / Cancel; true on Retry.</summary>
    public static bool RetryOrCancel(string caption, string text) =>
        MessageBoxW(IntPtr.Zero, text, caption, MbRetryCancel | MbIconWarning) == IdRetry;
}
