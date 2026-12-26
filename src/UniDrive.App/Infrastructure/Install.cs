using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace UniDrive.App.Infrastructure;

/// <summary>
/// Keeps one copy of the app in a fixed per-user folder, so the startup entry, the Start menu
/// shortcut and updates don't depend on where the download was saved.
/// </summary>
internal static class Install
{
    private static readonly string InstalledExe = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Programs", "UniDrive", "UniDrive.exe");

    /// <summary>
    /// True for the published one-file exe, the only form that can be copied or replaced on its own.
    /// A bundled assembly has no file location.
    /// </summary>
#pragma warning disable IL3000
    public static bool IsSingleFile { get; } = typeof(Install).Assembly.Location.Length == 0;
#pragma warning restore IL3000

    public static bool IsRunningInstalled =>
        string.Equals(Environment.ProcessPath, InstalledExe, StringComparison.OrdinalIgnoreCase);

    /// <summary>Copies the running exe into place, unless a newer version is already there.</summary>
    /// <returns>False if there is no usable installed copy, so the app should carry on from here.</returns>
    public static bool TryInstall()
    {
        try
        {
            if (!File.Exists(InstalledExe) || InstalledVersion() <= Version.Parse(AppVersion.Current + ".0"))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(InstalledExe)!);
                // Copy beside it first so a failure can't leave half an exe behind.
                var copy = InstalledExe + ".new";
                File.Copy(Environment.ProcessPath!, copy, true);
                File.Move(copy, InstalledExe, true);
            }
        }
        catch (Exception ex)
        {
            Log.Error("Installing UniDrive failed", ex);
            return false;
        }

        try
        {
            CreateStartMenuShortcut();
        }
        catch (Exception ex)
        {
            Log.Error("Creating the Start menu shortcut failed", ex);
        }
        return true;
    }

    public static bool TryLaunchInstalled(IEnumerable<string> args)
    {
        try
        {
            var start = new ProcessStartInfo(InstalledExe) { UseShellExecute = false };
            foreach (var arg in args) start.ArgumentList.Add(arg);
            Process.Start(start)?.Dispose();
            return true;
        }
        catch (Exception ex)
        {
            Log.Error("Starting the installed copy failed", ex);
            return false;
        }
    }

    private static Version InstalledVersion() =>
        Version.TryParse(FileVersionInfo.GetVersionInfo(InstalledExe).FileVersion, out var v) ? v : new Version(0, 0);

    private static void CreateStartMenuShortcut()
    {
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "UniDrive.lnk");
        var shellType = Type.GetTypeFromProgID("WScript.Shell", throwOnError: true)!;
        dynamic shell = Activator.CreateInstance(shellType)!;
        try
        {
            dynamic shortcut = shell.CreateShortcut(path);
            shortcut.TargetPath = InstalledExe;
            shortcut.WorkingDirectory = Path.GetDirectoryName(InstalledExe);
            shortcut.Description = "UniDrive";
            shortcut.Save();
            Marshal.FinalReleaseComObject(shortcut);
        }
        finally
        {
            Marshal.FinalReleaseComObject(shell);
        }
    }
}
