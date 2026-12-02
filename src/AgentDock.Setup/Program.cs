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
/// </summary>
internal static class Program
{
    private const string Title = "AgentDock 설치";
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

        try
        {
            return Run(quiet);
        }
        catch (Exception e)
        {
            if (!quiet) Native.Message(Title, "설치하지 못했습니다.\n\n" + e.Message, error: true);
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
        if (!quiet)
        {
            var what = installed is null ? $"AgentDock {version}을(를) 설치합니다." : $"AgentDock {installed} → {version}(으)로 업데이트합니다.";
            var ok = Native.Confirm(Title,
                $"{what}\n\n설치 위치: {dest}\n관리자 권한은 필요하지 않습니다.\n\n" +
                "워크스페이스 데이터(~/.agent-dock)와 바로가기는 그대로 유지됩니다.\n" +
                "실행 중인 AgentDock 앱과 게이트웨이는 잠시 종료됩니다. 열려 있는 워크스페이스 Desktop 창은 그대로 두어도 되며, 게이트웨이는 설치 후 다시 시작합니다.\n\n계속할까요?");
            if (!ok) return 1;
        }

        var gatewayWasRunning = StopRunning(dest);

        var staging = dest + ".new";
        var old = dest + ".old";
        DeleteDir(staging);
        DeleteDir(old);
        ZipFile.ExtractToDirectory(payload, staging, overwriteFiles: true);

        if (Directory.Exists(dest)) Retry(() => Directory.Move(dest, old),
            $"{dest} 폴더의 파일이 사용 중입니다. AgentDock 앱과 탐색기 창을 닫고 다시 실행하세요.");
        Directory.Move(staging, dest);
        DeleteDir(old);

        var launcher = Path.Combine(dest, "AgentDock.exe");
        using (var reg = Process.Start(new ProcessStartInfo(launcher, "register") { UseShellExecute = false, CreateNoWindow = true }))
        {
            reg!.WaitForExit(30_000);
            if (reg.ExitCode != 0) throw new InvalidOperationException("시작 메뉴·앱 목록 등록에 실패했습니다 (AgentDock.exe register).");
        }

        // Desktop windows opened from workspaces talk to the gateway; bring it back right away.
        if (gatewayWasRunning)
            Process.Start(new ProcessStartInfo(launcher, "serve") { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = dest })?.Dispose();

        if (!quiet && Native.Confirm(Title, $"AgentDock {version} 설치를 마쳤습니다.\n\n지금 AgentDock을 실행할까요?"))
            Process.Start(new ProcessStartInfo(Path.Combine(dest, "AgentDock.App.exe")) { UseShellExecute = true, WorkingDirectory = dest })?.Dispose();
        return 0;
    }

    /// <summary>Stops the gateway and the app that run from the install folder. Returns whether a gateway was running.</summary>
    private static bool StopRunning(string dest)
    {
        var mine = (Process p) =>
        {
            try { return p.MainModule?.FileName?.StartsWith(dest + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) == true; }
            catch (Exception) { return false; }
        };

        var gateways = Process.GetProcessesByName("AgentDock").Where(mine).ToList();
        var launcher = Path.Combine(dest, "AgentDock.exe");
        if (gateways.Count > 0 && File.Exists(launcher))
        {
            using var stop = Process.Start(new ProcessStartInfo(launcher, "stop") { UseShellExecute = false, CreateNoWindow = true });
            stop?.WaitForExit(10_000);
        }

        foreach (var p in gateways.Concat(Process.GetProcessesByName("AgentDock.App").Where(mine)))
        {
            using (p)
            {
                try
                {
                    if (p.ProcessName == "AgentDock" && p.WaitForExit(5_000)) continue;
                    p.Kill();
                    p.WaitForExit(5_000);
                }
                catch (Exception) { /* already gone */ }
            }
        }
        return gateways.Count > 0;
    }

    private static void Retry(Action action, string failure)
    {
        for (var i = 0; ; i++)
        {
            try
            {
                action();
                return;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                if (i >= 20) throw new IOException(failure, e);
                Thread.Sleep(300);
            }
        }
    }

    private static void DeleteDir(string dir)
    {
        if (!Directory.Exists(dir)) return;
        try { Directory.Delete(dir, recursive: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* leftover; replaced next time */ }
    }
}

internal static class Native
{
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int MessageBoxW(IntPtr hWnd, string text, string caption, uint type);

    public static void Message(string caption, string text, bool error) =>
        MessageBoxW(IntPtr.Zero, text, caption, error ? 0x10u : 0x40u);

    public static bool Confirm(string caption, string text) =>
        MessageBoxW(IntPtr.Zero, text, caption, 0x04u | 0x20u) == 6;
}
