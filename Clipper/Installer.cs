using System.Diagnostics;
using System.Reflection;
using Microsoft.Win32;

namespace Clipper;

/// <summary>
/// Installs Clipper for the current user without any outside tool: the program copies itself
/// to a folder under the user's profile, adds a Start menu shortcut and an entry under
/// "installed apps" (so it can be removed there), and can take all of that away again.
/// Settings, the log and the clips live elsewhere and are never touched, so installing a
/// newer version over an older one keeps them.
/// </summary>
public static class Installer
{
    /// <summary>A running Clipper quits when this named event is set (so its files can be replaced).</summary>
    public const string QuitEventName = "Clipper.Quit";

    private const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\Clipper";

    /// <summary>For the automated check: install under this folder instead, and leave the registry, running copies and autostart alone.</summary>
    private static string? TestRoot => Environment.GetEnvironmentVariable("CLIPPER_INSTALL_TEST_ROOT") is { Length: > 0 } root ? root : null;

    public static string InstallDir => TestRoot is { } root
        ? Path.Combine(root, "app")
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Clipper");

    private static string MenuDir => TestRoot is { } root ? Path.Combine(root, "menu") : Environment.GetFolderPath(Environment.SpecialFolder.Programs);

    public static string InstalledExe => Path.Combine(InstallDir, "Clipper.exe");

    private static string Shortcut => Path.Combine(MenuDir, "Clipper.lnk");

    public static string Version => Assembly.GetExecutingAssembly().GetName().Version is { } v ? $"{v.Major}.{v.Minor}.{v.Build}" : "1.0.0";

    /// <summary>The program file is the installer ("ClipperSetup….exe"): started with nothing else asked, it offers to install.</summary>
    public static bool IsSetupExe => Path.GetFileNameWithoutExtension(Environment.ProcessPath ?? "").StartsWith("ClipperSetup", StringComparison.OrdinalIgnoreCase);

    /// <summary>This copy is the installed one.</summary>
    public static bool RunningInstalled => SamePath(Path.GetDirectoryName(Environment.ProcessPath ?? "") ?? "", InstallDir);

    public static bool IsInstalled => File.Exists(InstalledExe);

    private static bool SamePath(string a, string b) =>
        string.Equals(Path.GetFullPath(a).TrimEnd('\\'), Path.GetFullPath(b).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Copies this program to the install folder (over an older copy, if there is one), adds the
    /// shortcut and the "installed apps" entry, and points start-with-Windows at the new place if
    /// that was on. Returns what was done, one line each.
    /// </summary>
    public static List<string> Install()
    {
        string exe = Environment.ProcessPath ?? throw new InvalidOperationException("프로그램 파일의 위치를 알 수 없습니다.");
        string source = AppContext.BaseDirectory;
        if (RunningInstalled) throw new InvalidOperationException("이미 설치된 위치에서 실행 중입니다.");
        var done = new List<string>();

        if (TestRoot == null) StopRunning();
        Directory.CreateDirectory(InstallDir);

        // Published as one file there is only the program file; otherwise everything beside it belongs to it.
        bool oneFile = !File.Exists(Path.Combine(source, "Clipper.dll"));
        if (oneFile)
        {
            File.Copy(exe, InstalledExe, overwrite: true);
            done.Add("copied 1 file");
        }
        else
        {
            int count = 0;
            foreach (string file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
            {
                if (file.EndsWith(".pdb", StringComparison.OrdinalIgnoreCase)) continue;
                string target = Path.Combine(InstallDir, Path.GetRelativePath(source, file));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(file, target, overwrite: true);
                count++;
            }
            string named = Path.Combine(InstallDir, Path.GetFileName(exe));
            if (!SamePath(named, InstalledExe)) File.Copy(named, InstalledExe, overwrite: true);
            done.Add($"copied {count} files");
        }

        Directory.CreateDirectory(MenuDir);
        MakeShortcut(Shortcut, InstalledExe);
        done.Add($"shortcut {(File.Exists(Shortcut) ? "made" : "missing")}");

        if (TestRoot == null)
        {
            using var key = Registry.CurrentUser.CreateSubKey(UninstallKey);
            key.SetValue("DisplayName", "Clipper");
            key.SetValue("DisplayVersion", Version);
            key.SetValue("Publisher", "Clipper");
            key.SetValue("InstallLocation", InstallDir);
            key.SetValue("DisplayIcon", InstalledExe);
            key.SetValue("UninstallString", $"\"{InstalledExe}\" --uninstall");
            key.SetValue("NoModify", 1, RegistryValueKind.DWord);
            key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
            key.SetValue("EstimatedSize", (int)(FolderBytes(InstallDir) / 1024), RegistryValueKind.DWord);
            done.Add("listed under installed apps");

            // Start-with-Windows names a program file: keep it on, at the installed copy.
            if (AutoStart.IsEnabled)
            {
                AutoStart.Set(true, InstalledExe);
                done.Add("start with Windows now runs the installed copy");
            }
        }
        Log.Write($"installed {Version} to {InstallDir}: {string.Join(", ", done)}");
        return done;
    }

    /// <summary>Removes the installed copy, its shortcut, its "installed apps" entry and start-with-Windows. Settings and clips stay.</summary>
    public static List<string> Uninstall()
    {
        var done = new List<string>();
        if (TestRoot == null) StopRunning();

        try { File.Delete(Shortcut); done.Add("shortcut removed"); }
        catch (Exception ex) { done.Add($"shortcut not removed: {ex.Message}"); }

        if (TestRoot == null)
        {
            try { if (AutoStart.IsEnabled) AutoStart.Set(false); } catch { /* nothing to switch off */ }
            Registry.CurrentUser.DeleteSubKeyTree(UninstallKey, throwOnMissingSubKey: false);
            done.Add("removed from installed apps");
        }

        if (Directory.Exists(InstallDir))
        {
            if (RunningInstalled)
            {
                // A running program cannot delete itself: a hidden command does it a moment after this exits.
                var remove = new ProcessStartInfo("cmd.exe", $"/c ping -n 4 127.0.0.1 >nul & rmdir /s /q \"{InstallDir}\"") { CreateNoWindow = true, UseShellExecute = false };
                Process.Start(remove);
                done.Add("program folder is removed as this closes");
            }
            else
            {
                Directory.Delete(InstallDir, recursive: true);
                done.Add("program folder removed");
            }
        }
        Log.Write($"uninstalled: {string.Join(", ", done)}");
        return done;
    }

    /// <summary>Asks a running Clipper to quit, waits for it, and ends what is still there after a few seconds.</summary>
    private static void StopRunning()
    {
        if (EventWaitHandle.TryOpenExisting(QuitEventName, out var quit))
        {
            using (quit) quit.Set();
        }
        int self = Environment.ProcessId;
        for (int i = 0; i < 40; i++)
        {
            if (!Others().Any()) return;
            Thread.Sleep(200);
        }
        foreach (var other in Others())
        {
            try { other.Kill(); other.WaitForExit(3000); } catch { /* already gone */ }
        }

        IEnumerable<Process> Others() => Process.GetProcessesByName("Clipper").Concat(Process.GetProcessesByName("ClipperSetup")).Where(p => p.Id != self);
    }

    private static void MakeShortcut(string path, string target)
    {
        // The Windows scripting shell is what writes .lnk files; it is part of every Windows.
        var type = Type.GetTypeFromProgID("WScript.Shell") ?? throw new InvalidOperationException("바로 가기를 만들 수 없습니다 (WScript.Shell 없음).");
        dynamic shell = Activator.CreateInstance(type)!;
        dynamic link = shell.CreateShortcut(path);
        link.TargetPath = target;
        link.WorkingDirectory = Path.GetDirectoryName(target);
        link.Description = "Clipper";
        link.Save();
    }

    private static long FolderBytes(string folder) =>
        Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length);
}
