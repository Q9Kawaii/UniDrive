using System.Runtime.CompilerServices;
using UniDrive.Core;
using UniDrive.Fs;
using UniDrive.Providers.Google;

const long CacheMaxBytes = 10L * 1024 * 1024 * 1024;

if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
{
    Usage();
    return 0;
}

try
{
    AppPaths.Ensure();
    switch (args[0].ToLowerInvariant())
    {
        case "login-google": return await LoginGoogle();
        case "accounts": return Accounts();
        case "logout":
            if (args.Length < 2) { Console.Error.WriteLine("Usage: unidrive logout <accountId>"); return 2; }
            return await Logout(args[1]);
        case "mount": return await Mount(args.Length > 1 ? args[1] : "U:");
        default:
            Console.Error.WriteLine($"Unknown command: {args[0]}");
            Usage();
            return 2;
    }
}
catch (FileNotFoundException ex) when (ex.FileName?.Contains("winfsp", StringComparison.OrdinalIgnoreCase) == true
                                       || ex.Message.Contains("winfsp", StringComparison.OrdinalIgnoreCase))
{
    Console.Error.WriteLine("WinFsp is not installed (winfsp-msil.dll / winfsp-x64.dll not found). Install it from https://winfsp.dev and try again.");
    return 1;
}
catch (FileNotFoundException ex) when (ex.Message.Contains("google_client", StringComparison.OrdinalIgnoreCase))
{
    Console.Error.WriteLine($"Google client configuration is missing: {ex.Message}");
    return 1;
}
catch (Exception ex)
{
    Console.Error.WriteLine($"Error: {ex.Message}");
    return 1;
}

static void Usage()
{
    Console.WriteLine("""
        UniDrive
          unidrive login-google        Sign in to a Google account and add it
          unidrive accounts            List connected accounts
          unidrive logout <accountId>  Remove stored credentials for an account
          unidrive mount [U:]          Mount all accounts on a drive letter (default U:)
        """);
}

static async Task<int> LoginGoogle()
{
    var cfg = GoogleClientConfig.Load();
    var store = new DpapiTokenStore(AppPaths.Tokens);
    var index = new MetadataIndex(AppPaths.IndexDb);
    Console.WriteLine("Opening browser for Google sign-in...");
    var provider = await GoogleAuth.SignInAsync(cfg, store, CancellationToken.None);
    index.UpsertAccount(provider.Account);
    var a = provider.Account;
    Console.WriteLine($"Signed in: {a.DisplayName} <{a.Email}>  (id {a.Id})");
    return 0;
}

static int Accounts()
{
    var index = new MetadataIndex(AppPaths.IndexDb);
    var accounts = index.GetAccounts();
    if (accounts.Count == 0) { Console.WriteLine("No accounts. Run: unidrive login-google"); return 0; }
    foreach (var a in accounts)
        Console.WriteLine($"{a.Id}\t{a.Kind}\t{a.DisplayName}\t{a.Email}");
    return 0;
}

static async Task<int> Logout(string accountId)
{
    var store = new DpapiTokenStore(AppPaths.Tokens);
    await store.DeleteAsync(accountId);
    using (var index = new MetadataIndex(AppPaths.IndexDb))
        index.RemoveAccount(accountId);
    Console.WriteLine($"Removed account {accountId} and its credentials.");
    return 0;
}

static async Task<int> Mount(string drive)
{
    drive = drive.TrimEnd('\\');
    if (drive.Length == 1) drive += ":";
    if (drive.Length != 2 || !char.IsLetter(drive[0]) || drive[1] != ':')
    {
        Console.Error.WriteLine("Drive must look like U:");
        return 2;
    }
    drive = char.ToUpperInvariant(drive[0]) + ":";

    var store = new DpapiTokenStore(AppPaths.Tokens);
    var index = new MetadataIndex(AppPaths.IndexDb);
    GoogleClientConfig? cfg = null;
    var cache = new BlockCache(AppPaths.Cache, CacheMaxBytes);

    using var cts = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

    var providers = new Dictionary<string, ICloudProvider>();
    var indexers = new List<RemoteIndexer>();
    foreach (var account in index.GetAccounts())
    {
        if (account.Kind != ProviderKind.GoogleDrive) continue;
        try
        {
            cfg ??= GoogleClientConfig.Load();
            var provider = await GoogleAuth.LoadAsync(account, cfg, store, cts.Token);
            providers[account.Id] = provider;
            var indexer = new RemoteIndexer(index, provider);
            var name = account.DisplayName;
            indexer.Log += m => Console.WriteLine($"[{name}] {m}");
            Console.WriteLine($"Indexing {name}...");
            await indexer.EnsureIndexedAsync(cts.Token);
            indexers.Add(indexer);
        }
        catch (OperationCanceledException) { return 0; }
        catch (Exception ex)
        {
            providers.Remove(account.Id);
            Console.Error.WriteLine($"Skipping {account.DisplayName}: {ex.Message}");
        }
    }
    if (providers.Count == 0)
    {
        Console.WriteLine("No usable accounts; mounting an empty drive. Run: unidrive login-google");
    }

    DriveHost host;
    try { host = MountHost(index, cache, providers, drive); }
    catch (Exception ex) when (ex is FileNotFoundException or DllNotFoundException or TypeInitializationException)
    {
        Console.Error.WriteLine("WinFsp is not installed or could not be loaded. Install it from https://winfsp.dev and try again.");
        Console.Error.WriteLine($"({ex.Message})");
        return 1;
    }

    Console.WriteLine($"Mounted on {drive}  (Ctrl+C to unmount)");
    var pollers = indexers.Select(i => Task.Run(() => i.RunAsync(TimeSpan.FromSeconds(30), cts.Token))).ToList();
    try { await Task.Delay(Timeout.Infinite, cts.Token); }
    catch (OperationCanceledException) { }

    Console.WriteLine("Unmounting...");
    host.Unmount();
    try { await Task.WhenAll(pollers); } catch (OperationCanceledException) { } catch { }
    Console.WriteLine("Done.");
    return 0;
}

[MethodImpl(MethodImplOptions.NoInlining)]
static DriveHost MountHost(MetadataIndex index, BlockCache cache, IReadOnlyDictionary<string, ICloudProvider> providers, string drive)
{
    var host = new DriveHost(index, cache, providers);
    host.Mount(drive);
    return host;
}
