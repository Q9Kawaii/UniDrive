using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using Microsoft.Win32;
using UniDrive.App.Views;

namespace UniDrive.App.Infrastructure;

/// <summary>Detects the WinFsp driver the drive depends on, and installs it if the user agrees.</summary>
internal static class WinFsp
{
    private const string InstallerName = "winfsp-2.2.26323.msi";
    private const string InstallerUrl = "https://github.com/winfsp/winfsp/releases/download/v2.2/" + InstallerName;
    private const long InstallerSize = 2_220_032;
    private const string InstallerSha256 = "36CE01F9EEDBBE6842B7FB4BEDC79D7D4F71983E8ACEB6877B46A07B331C7E19";
    private const string ManualDownloadPage = "https://winfsp.dev/rel/";

    /// <summary>True if WinFsp is present and at least as new as the library this app was built with.</summary>
    public static bool IsInstalled()
    {
        using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry32);
        using var key = machine.OpenSubKey(@"SOFTWARE\WinFsp");
        if (key?.GetValue("InstallDir") is not string folder) return false;
        var library = Path.Combine(folder, "bin", "winfsp-x64.dll");
        if (!File.Exists(library)) return false;
        var version = FileVersionInfo.GetVersionInfo(library);
        return version.FileMajorPart > 2 || (version.FileMajorPart == 2 && version.FileMinorPart >= 2);
    }

    /// <returns>True once WinFsp is installed; false if the app should quit.</returns>
    public static bool EnsureInstalled()
    {
        if (IsInstalled()) return true;

        var finished = MessageDialog.ConfirmAndRun(null, "UniDrive needs WinFsp",
            "WinFsp is a free open-source driver that lets apps show a drive in File Explorer. Install it now?\n\n" +
            "About 2 MB, from the official WinFsp GitHub release.",
            "Install", "Quit", "WinFsp couldn't be installed.",
            async (progress, ct) =>
            {
                try
                {
                    await InstallAsync(progress, ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    Log.Error("Installing WinFsp failed", ex);
                }
            });
        if (!finished) return false;
        if (IsInstalled()) return true;

        if (MessageDialog.Confirm(null, "WinFsp wasn't installed",
                "You can install it yourself from " + ManualDownloadPage + " and then start UniDrive again.",
                "Open download page", "Close"))
        {
            try
            {
                Process.Start(new ProcessStartInfo(ManualDownloadPage) { UseShellExecute = true })?.Dispose();
            }
            catch (Exception ex)
            {
                Log.Error("Opening the WinFsp download page failed", ex);
            }
        }
        return false;
    }

    private static async Task InstallAsync(IProgress<double> progress, CancellationToken ct)
    {
        var folder = Path.Combine(Path.GetTempPath(), "UniDrive");
        Directory.CreateDirectory(folder);
        var installer = Path.Combine(folder, InstallerName);
        await Updater.DownloadAsync(InstallerUrl, installer, InstallerSize, progress, ct);

        // Held open until the installer is done, so the checked file can't be swapped for another.
        await using var file = new FileStream(installer, FileMode.Open, FileAccess.Read, FileShare.Read);
        var hash = Convert.ToHexString(await SHA256.HashDataAsync(file, ct));
        if (hash != InstallerSha256)
            throw new InvalidDataException("The WinFsp installer didn't match its expected checksum.");

        progress.Report(-1);
        var msiexec = Path.Combine(Environment.SystemDirectory, "msiexec.exe");
        // "runas" shows the Windows permission prompt; declining it throws Win32Exception.
        using var process = Process.Start(new ProcessStartInfo(msiexec, $"/i \"{installer}\" /passive /norestart")
        {
            UseShellExecute = true,
            Verb = "runas",
        }) ?? throw new Win32Exception("The installer didn't start.");
        await process.WaitForExitAsync(CancellationToken.None);
    }
}
