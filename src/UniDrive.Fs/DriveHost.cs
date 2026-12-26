using Fsp;
using UniDrive.Core;

namespace UniDrive.Fs;

/// <summary>Mounts a <see cref="UniDriveFileSystem"/> on a drive letter via WinFsp.</summary>
public sealed class DriveHost : IDisposable
{
    private FileSystemHost? _host;

    public UniDriveFileSystem FileSystem { get; }

    public DriveHost(MetadataIndex index, BlockCache cache, IReadOnlyDictionary<string, ICloudProvider> providers)
    {
        FileSystem = new UniDriveFileSystem(index, cache, providers);
    }

    /// <summary>Mount on a drive letter such as "U:". Throws on failure.</summary>
    public void Mount(string driveLetter)
    {
        if (_host is not null) throw new InvalidOperationException("Already mounted.");
        var host = new FileSystemHost(FileSystem)
        {
            Prefix = null,
        };
        var status = host.Mount(driveLetter, null, false, 0);
        if (status < 0)
        {
            host.Dispose();
            throw new InvalidOperationException($"WinFsp mount failed with NTSTATUS 0x{status:X8}.");
        }
        _host = host;
    }

    public void Unmount()
    {
        var host = _host;
        _host = null;
        if (host is null) return;
        host.Unmount();
        host.Dispose();
    }

    public void Dispose() => Unmount();
}
