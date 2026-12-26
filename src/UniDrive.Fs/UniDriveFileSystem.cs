using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Fsp;
using Fsp.Interop;
using UniDrive.Core;
using FileInfo = Fsp.Interop.FileInfo;
using NetFileAttributes = System.IO.FileAttributes;

namespace UniDrive.Fs;

/// <summary>Read-only WinFsp file system exposing each cloud account as a top-level folder.</summary>
public sealed class UniDriveFileSystem : FileSystemBase
{
    private const string SecuritySddl = "O:BAG:BAD:P(A;;FA;;;SY)(A;;FA;;;BA)(A;;FA;;;WD)";
    private const uint AllocationUnit = 4096;
    private const uint FileDirectoryFile = 0x00000001;
    private const uint FileNonDirectoryFile = 0x00000040;
    private const uint FileDeleteOnClose = 0x00001000;

    private enum NodeKind { Root, Account, Item }

    private sealed class Node
    {
        public NodeKind Kind;
        public string AccountId = "";
        public RemoteItem? Item;
        public string? AccountRootId;
        public DateTime Stamp = DateTime.UtcNow;
        public bool IsDirectory => Kind != NodeKind.Item || Item!.IsFolder;
    }

    private readonly MetadataIndex _index;
    private readonly BlockCache _cache;
    private readonly ConcurrentDictionary<string, ICloudProvider> _providers;
    private readonly byte[] _security;
    private readonly ulong _volumeCreated = (ulong)DateTime.UtcNow.ToFileTimeUtc();

    public UniDriveFileSystem(MetadataIndex index, BlockCache cache, IReadOnlyDictionary<string, ICloudProvider> providers)
    {
        _index = index;
        _cache = cache;
        _providers = new ConcurrentDictionary<string, ICloudProvider>(providers);
        var sd = new System.Security.AccessControl.RawSecurityDescriptor(SecuritySddl);
        _security = new byte[sd.BinaryLength];
        sd.GetBinaryForm(_security, 0);
    }

    /// <summary>Make an account's provider available to reads (and show its folder).</summary>
    public void AddProvider(string accountId, ICloudProvider provider) => _providers[accountId] = provider;

    public void RemoveProvider(string accountId) => _providers.TryRemove(accountId, out _);

    // ---- naming -------------------------------------------------------------------------

    private static string Sanitize(string name)
    {
        var invalid = new HashSet<char>(Path.GetInvalidFileNameChars()) { '\\', '/', ':', '*', '?', '"', '<', '>', '|' };
        var chars = name.Select(c => invalid.Contains(c) || c < 32 ? '_' : c).ToArray();
        var s = new string(chars).TrimEnd(' ', '.');
        return s.Length == 0 ? "_" : s;
    }

    private static string WithSuffix(string name, int n)
    {
        var ext = Path.GetExtension(name);
        var stem = ext.Length > 0 && ext.Length < name.Length ? name[..^ext.Length] : name;
        if (ext.Length == name.Length) { stem = name; ext = ""; }
        return $"{stem} ({n}){ext}";
    }

    /// <summary>Deterministically assign unique display names (case-insensitive) to (key, name) pairs.</summary>
    private static List<(string Key, string Display)> Disambiguate(IEnumerable<(string Key, string Name)> entries)
    {
        var ordered = entries
            .Select(e => (e.Key, Name: Sanitize(e.Name)))
            .OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(e => e.Key, StringComparer.Ordinal)
            .ToList();
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<(string, string)>(ordered.Count);
        // Names that are unique as-is keep their name; duplicates get suffixes after the first.
        foreach (var e in ordered)
        {
            var display = e.Name;
            var n = 2;
            while (!used.Add(display)) display = WithSuffix(e.Name, n++);
            result.Add((e.Key, display));
        }
        return result;
    }

    private List<(Account Account, string Display)> VisibleAccounts()
    {
        var accounts = _index.GetAccounts().Where(a => _providers.ContainsKey(a.Id)).ToList();
        var map = accounts.ToDictionary(a => a.Id);
        return Disambiguate(accounts.Select(a => (a.Id, a.DisplayName)))
            .Select(d => (map[d.Key], d.Display)).ToList();
    }

    private List<(RemoteItem Item, string Display)> ListFolder(string accountId, string folderRemoteId)
    {
        var children = _index.GetChildren(accountId, folderRemoteId).ToList();
        var map = children.ToDictionary(c => c.RemoteId);
        return Disambiguate(children.Select(c => (c.RemoteId, c.Name)))
            .Select(d => (map[d.Key], d.Display)).ToList();
    }

    // ---- resolution ---------------------------------------------------------------------

    private static readonly char[] Sep = { '\\' };

    /// <summary>Resolve a path. Returns null node with the NTSTATUS to report on failure.</summary>
    private (Node? Node, int Status) Resolve(string path)
    {
        var parts = path.Split(Sep, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return (new Node { Kind = NodeKind.Root }, STATUS_SUCCESS);

        var acct = VisibleAccounts().FirstOrDefault(a => string.Equals(a.Display, parts[0], StringComparison.OrdinalIgnoreCase));
        if (acct.Account is null)
            return (null, parts.Length == 1 ? STATUS_OBJECT_NAME_NOT_FOUND : STATUS_OBJECT_PATH_NOT_FOUND);

        var rootId = _index.GetRootId(acct.Account.Id);
        var node = new Node { Kind = NodeKind.Account, AccountId = acct.Account.Id, AccountRootId = rootId };
        if (parts.Length == 1) return (node, STATUS_SUCCESS);
        if (rootId is null) return (null, STATUS_OBJECT_PATH_NOT_FOUND);

        var currentId = rootId;
        for (var i = 1; i < parts.Length; i++)
        {
            var last = i == parts.Length - 1;
            var match = ListFolder(acct.Account.Id, currentId)
                .FirstOrDefault(c => string.Equals(c.Display, parts[i], StringComparison.OrdinalIgnoreCase));
            if (match.Item is null) return (null, last ? STATUS_OBJECT_NAME_NOT_FOUND : STATUS_OBJECT_PATH_NOT_FOUND);
            if (last)
                return (new Node { Kind = NodeKind.Item, AccountId = acct.Account.Id, Item = match.Item, AccountRootId = rootId }, STATUS_SUCCESS);
            if (!match.Item.IsFolder) return (null, STATUS_OBJECT_PATH_NOT_FOUND);
            currentId = match.Item.RemoteId;
        }
        return (null, STATUS_OBJECT_NAME_NOT_FOUND);
    }

    // ---- info ---------------------------------------------------------------------------

    private static ulong Ft(DateTimeOffset t) => t.Year < 1601 ? 0UL : (ulong)t.UtcDateTime.ToFileTimeUtc();

    private FileInfo InfoOf(Node n)
    {
        var fi = new FileInfo();
        if (n.Kind != NodeKind.Item)
        {
            fi.FileAttributes = (uint)(NetFileAttributes.Directory | NetFileAttributes.ReadOnly);
            fi.CreationTime = fi.LastAccessTime = fi.LastWriteTime = fi.ChangeTime = _volumeCreated;
            return fi;
        }
        var it = n.Item!;
        fi.FileAttributes = (uint)(NetFileAttributes.ReadOnly | (it.IsFolder ? NetFileAttributes.Directory : 0));
        if (!it.IsFolder)
        {
            fi.FileSize = (ulong)Math.Max(0, it.Size);
            fi.AllocationSize = (fi.FileSize + AllocationUnit - 1) / AllocationUnit * AllocationUnit;
        }
        fi.CreationTime = Ft(it.Created);
        fi.LastWriteTime = fi.ChangeTime = fi.LastAccessTime = Ft(it.Modified);
        return fi;
    }

    private static int MapError(Exception ex) => ex switch
    {
        OperationCanceledException => STATUS_CANCELLED,
        _ => STATUS_IO_DEVICE_ERROR,
    };

    // ---- WinFsp callbacks ---------------------------------------------------------------

    public override Int32 Init(Object Host0)
    {
        var host = (FileSystemHost)Host0;
        host.SectorSize = 4096;
        host.SectorsPerAllocationUnit = 1;
        host.MaxComponentLength = 255;
        host.FileInfoTimeout = 1000;
        host.CaseSensitiveSearch = false;
        host.CasePreservedNames = true;
        host.UnicodeOnDisk = true;
        host.PersistentAcls = false;
        host.ReparsePoints = false;
        host.PostCleanupWhenModifiedOnly = true;
        host.VolumeCreationTime = _volumeCreated;
        host.VolumeSerialNumber = 0x554E4944; // "UNID"
        host.FileSystemName = "UniDrive";
        return STATUS_SUCCESS;
    }

    public override Int32 GetVolumeInfo(out VolumeInfo VolumeInfo)
    {
        VolumeInfo = default;
        VolumeInfo.TotalSize = 1UL << 50;  // 1 PiB
        VolumeInfo.FreeSize = 1UL << 49;
        VolumeInfo.SetVolumeLabel("UniDrive");
        return STATUS_SUCCESS;
    }

    public override Int32 GetSecurityByName(String FileName, out UInt32 FileAttributes, ref Byte[] SecurityDescriptor)
    {
        FileAttributes = 0;
        try
        {
            var (node, status) = Resolve(FileName);
            if (node is null) return status;
            FileAttributes = InfoOf(node).FileAttributes;
            SecurityDescriptor = _security;
            return STATUS_SUCCESS;
        }
        catch (Exception ex) { return MapError(ex); }
    }

    public override Int32 Open(String FileName, UInt32 CreateOptions, UInt32 GrantedAccess,
        out Object FileNode, out Object FileDesc, out FileInfo FileInfo, out String NormalizedName)
    {
        FileNode = default!; FileDesc = default!; FileInfo = default; NormalizedName = default!;
        try
        {
            var (node, status) = Resolve(FileName);
            if (node is null) return status;
            if ((CreateOptions & FileDeleteOnClose) != 0) return STATUS_MEDIA_WRITE_PROTECTED;
            if (node.IsDirectory && (CreateOptions & FileNonDirectoryFile) != 0) return STATUS_FILE_IS_A_DIRECTORY;
            if (!node.IsDirectory && (CreateOptions & FileDirectoryFile) != 0) return STATUS_NOT_A_DIRECTORY;
            FileNode = node;
            FileInfo = InfoOf(node);
            return STATUS_SUCCESS;
        }
        catch (Exception ex) { return MapError(ex); }
    }

    public override void Close(Object FileNode, Object FileDesc) { }

    public override void Cleanup(Object FileNode, Object FileDesc, String FileName, UInt32 Flags) { }

    public override Int32 GetFileInfo(Object FileNode, Object FileDesc, out FileInfo FileInfo)
    {
        FileInfo = InfoOf((Node)FileNode);
        return STATUS_SUCCESS;
    }

    public override Int32 Read(Object FileNode, Object FileDesc, IntPtr Buffer, UInt64 Offset, UInt32 Length, out UInt32 BytesTransferred)
    {
        BytesTransferred = 0;
        var node = (Node)FileNode;
        if (node.Kind != NodeKind.Item || node.Item!.IsFolder) return STATUS_INVALID_DEVICE_REQUEST;
        var item = node.Item;
        var size = (ulong)Math.Max(0, item.Size);
        if (Offset >= size) return STATUS_END_OF_FILE;
        if (!_providers.TryGetValue(node.AccountId, out var provider)) return STATUS_IO_DEVICE_ERROR;

        var count = (int)Math.Min((ulong)Length, size - Offset);
        var data = new byte[count];
        try
        {
            var total = 0;
            while (total < count)
            {
                var n = _cache.ReadAsync(provider, item, (long)Offset + total, data.AsMemory(total, count - total), CancellationToken.None)
                    .GetAwaiter().GetResult();
                if (n <= 0) break;
                total += n;
            }
            if (total == 0) return STATUS_END_OF_FILE;
            Marshal.Copy(data, 0, Buffer, total);
            BytesTransferred = (uint)total;
            return STATUS_SUCCESS;
        }
        catch (Exception ex) { return MapError(ex); }
    }

    public override Boolean ReadDirectoryEntry(Object FileNode, Object FileDesc, String Pattern, String Marker,
        ref Object Context, out String FileName, out FileInfo FileInfo)
    {
        FileName = default!; FileInfo = default;
        var node = (Node)FileNode;
        if (!node.IsDirectory) return false;

        if (Context is null)
        {
            var list = new List<(string Name, FileInfo Info)>();
            try
            {
                if (node.Kind != NodeKind.Root)
                {
                    list.Add((".", InfoOf(node)));
                    list.Add(("..", ParentInfo(node)));
                }
                if (node.Kind == NodeKind.Root)
                {
                    foreach (var (acct, display) in VisibleAccounts())
                        list.Add((display, InfoOf(new Node { Kind = NodeKind.Account, AccountId = acct.Id })));
                }
                else
                {
                    var folderId = node.Kind == NodeKind.Account ? node.AccountRootId : node.Item!.RemoteId;
                    if (folderId is not null)
                        foreach (var (item, display) in ListFolder(node.AccountId, folderId))
                            list.Add((display, InfoOf(new Node { Kind = NodeKind.Item, AccountId = node.AccountId, Item = item })));
                }
            }
            catch { return false; }

            list.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));
            var start = 0;
            if (Marker is not null)
            {
                start = list.Count;
                for (var i = 0; i < list.Count; i++)
                    if (StringComparer.OrdinalIgnoreCase.Compare(list[i].Name, Marker) > 0) { start = i; break; }
            }
            Context = new DirCursor { Entries = list, Pos = start };
        }

        var cur = (DirCursor)Context;
        if (cur.Pos >= cur.Entries.Count) return false;
        var e = cur.Entries[cur.Pos++];
        FileName = e.Name;
        FileInfo = e.Info;
        return true;
    }

    private sealed class DirCursor
    {
        public List<(string Name, FileInfo Info)> Entries = new();
        public int Pos;
    }

    private FileInfo ParentInfo(Node n)
    {
        if (n.Kind == NodeKind.Account) return InfoOf(new Node { Kind = NodeKind.Root });
        var parentId = n.Item!.ParentRemoteId;
        if (parentId is null || parentId == n.AccountRootId)
            return InfoOf(new Node { Kind = NodeKind.Account, AccountId = n.AccountId });
        var parent = _index.GetItem(n.AccountId, parentId);
        return parent is null
            ? InfoOf(new Node { Kind = NodeKind.Account, AccountId = n.AccountId })
            : InfoOf(new Node { Kind = NodeKind.Item, AccountId = n.AccountId, Item = parent });
    }

    // ---- write operations: all refused (read-only) --------------------------------------

    public override Int32 Create(String FileName, UInt32 CreateOptions, UInt32 GrantedAccess, UInt32 FileAttributes,
        Byte[] SecurityDescriptor, UInt64 AllocationSize, out Object FileNode, out Object FileDesc,
        out FileInfo FileInfo, out String NormalizedName)
    {
        FileNode = default!; FileDesc = default!; FileInfo = default; NormalizedName = default!;
        return STATUS_MEDIA_WRITE_PROTECTED;
    }

    public override Int32 Overwrite(Object FileNode, Object FileDesc, UInt32 FileAttributes, Boolean ReplaceFileAttributes,
        UInt64 AllocationSize, out FileInfo FileInfo)
    {
        FileInfo = default;
        return STATUS_MEDIA_WRITE_PROTECTED;
    }

    public override Int32 Write(Object FileNode, Object FileDesc, IntPtr Buffer, UInt64 Offset, UInt32 Length,
        Boolean WriteToEndOfFile, Boolean ConstrainedIo, out UInt32 BytesTransferred, out FileInfo FileInfo)
    {
        BytesTransferred = 0; FileInfo = default;
        return STATUS_MEDIA_WRITE_PROTECTED;
    }

    public override Int32 SetBasicInfo(Object FileNode, Object FileDesc, UInt32 FileAttributes, UInt64 CreationTime,
        UInt64 LastAccessTime, UInt64 LastWriteTime, UInt64 ChangeTime, out FileInfo FileInfo)
    {
        FileInfo = default;
        return STATUS_MEDIA_WRITE_PROTECTED;
    }

    public override Int32 SetFileSize(Object FileNode, Object FileDesc, UInt64 NewSize, Boolean SetAllocationSize, out FileInfo FileInfo)
    {
        FileInfo = default;
        return STATUS_MEDIA_WRITE_PROTECTED;
    }

    public override Int32 CanDelete(Object FileNode, Object FileDesc, String FileName) => STATUS_ACCESS_DENIED;

    public override Int32 Rename(Object FileNode, Object FileDesc, String FileName, String NewFileName, Boolean ReplaceIfExists)
        => STATUS_ACCESS_DENIED;
}
