using System.Diagnostics;
using System.Reflection;
using AgentDock.Core;
using AgentDock.Core.Ipc;
using AgentDock.Core.Shell;
using Microsoft.Win32;

namespace AgentDock.Host;

/// <summary>
/// Per-user install bookkeeping, shared by the setup exe and scripts/install.ps1:
///   register            Start menu entry for the app, start at sign-in (tray) + "Apps &amp; features" entry (HKCU)
///   uninstall [--quiet] stop everything, remove both, delete the install folder after this process exits
/// ~/.agent-dock and workspace shortcuts are never touched, so a reinstall continues where it left off.
/// </summary>
internal static class Installation
{
    private const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\AgentDock";
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run", RunValue = "AgentDock";

    private static string InstallDir => AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
    private static string AppExe => Path.Combine(InstallDir, "AgentDock.App.exe");
    private static string LauncherExe => Path.Combine(InstallDir, "AgentDock.exe");
    private static string StartMenuLink => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "AgentDock.lnk");

    private static string Version =>
        typeof(Installation).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0]
        ?? "0.0.0";

    public static int Register()
    {
        Shortcuts.Write(StartMenuLink, AppExe, "", AppExe, "AgentDock — Claude Desktop 3P 워크스페이스");

        // The app sits in the tray for the whole session: start it (hidden) at sign-in.
        using (var run = Registry.CurrentUser.CreateSubKey(RunKey))
            run.SetValue(RunValue, $"\"{AppExe}\" --background");

        using var key = Registry.CurrentUser.CreateSubKey(UninstallKey);
        key.SetValue("DisplayName", "AgentDock");
        key.SetValue("DisplayVersion", Version);
        key.SetValue("Publisher", "AgentDock");
        key.SetValue("DisplayIcon", AppExe + ",0");
        key.SetValue("InstallLocation", InstallDir);
        key.SetValue("UninstallString", $"\"{LauncherExe}\" uninstall");
        key.SetValue("QuietUninstallString", $"\"{LauncherExe}\" uninstall --quiet");
        key.SetValue("NoModify", 1, RegistryValueKind.DWord);
        key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
        key.SetValue("EstimatedSize", (int)Math.Min(int.MaxValue, DirectorySize(InstallDir) / 1024), RegistryValueKind.DWord);
        return 0;
    }

    public static int Uninstall(AgentDockPaths paths, bool quiet)
    {
        // Only ever delete a real installation: the registered folder or the fixed default one, never a build output.
        var registered = Registry.CurrentUser.OpenSubKey(UninstallKey)?.GetValue("InstallLocation") as string;
        var isInstall = SamePath(InstallDir, paths.InstallDir) || (registered is not null && SamePath(InstallDir, registered));
        if (!isInstall)
        {
            if (!quiet) Native.Message("AgentDock", $"설치된 AgentDock이 아닙니다: {InstallDir}", error: true);
            return 6;
        }

        if (!quiet && !Native.Confirm("AgentDock 제거",
                $"AgentDock 프로그램을 제거합니다.\n{InstallDir}\n\n" +
                "워크스페이스 데이터(~/.agent-dock)와 워크스페이스 바로가기는 남겨 둡니다. 다시 설치하면 그대로 이어서 쓸 수 있습니다.\n" +
                "실행 중인 게이트웨이를 멈추므로, 워크스페이스 Desktop 창의 대화 요청은 다시 실행할 때까지 실패합니다.\n\n계속할까요?"))
            return 1;

        GatewayPipe.Send("stop");
        AppSignals.Signal(AppSignals.QuitEventName); // lets the app remove its tray icon before anything is killed
        StopProcessesIn(InstallDir);

        try { File.Delete(StartMenuLink); } catch (IOException) { }
        using (var run = Registry.CurrentUser.OpenSubKey(RunKey, writable: true))
            run?.DeleteValue(RunValue, throwOnMissingValue: false);
        Registry.CurrentUser.DeleteSubKeyTree(UninstallKey, throwOnMissingSubKey: false);

        // This exe lives in the folder, so a detached cmd removes it once we have exited.
        Process.Start(new ProcessStartInfo("cmd.exe", $"/c ping -n 3 127.0.0.1 >nul & rmdir /s /q \"{InstallDir}\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetTempPath(),
        });
        if (!quiet) Native.Message("AgentDock", "제거했습니다.", error: false);
        return 0;
    }

    private static void StopProcessesIn(string dir)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        foreach (var name in new[] { "AgentDock", "AgentDock.App" })
        {
            foreach (var p in Process.GetProcessesByName(name))
            {
                using (p)
                {
                    try
                    {
                        if (p.Id == Environment.ProcessId) continue;
                        var path = p.MainModule?.FileName;
                        if (path is null || !path.StartsWith(dir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) continue;
                        var left = deadline - DateTime.UtcNow;
                        if (name == "AgentDock" && left > TimeSpan.Zero && p.WaitForExit(left)) continue; // the gateway exits on "stop"
                        p.Kill();
                        p.WaitForExit(2000);
                    }
                    catch (Exception) { /* exited meanwhile or not ours */ }
                }
            }
        }
    }

    private static bool SamePath(string a, string b) =>
        string.Equals(Path.GetFullPath(a).TrimEnd(Path.DirectorySeparatorChar), Path.GetFullPath(b).TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase);

    private static long DirectorySize(string dir)
    {
        try { return new DirectoryInfo(dir).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length); }
        catch (Exception) { return 0; }
    }
}
