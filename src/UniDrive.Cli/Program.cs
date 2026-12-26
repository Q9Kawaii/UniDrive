using UniDrive.Core;
using UniDrive.Engine;
using UniDrive.Providers.Google;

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
catch (InvalidOperationException ex) when (ex.Message.Contains("Google OAuth client", StringComparison.Ordinal))
{
    Console.Error.WriteLine(ex.Message);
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

    using var cts = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

    await using var engine = new DriveEngine { DriveLetterOverride = drive, ManageStartup = false };
    engine.Log += Console.WriteLine;

    // Print each account's state when it changes.
    var printed = new Dictionary<string, string>();
    engine.StateChanged += () =>
    {
        lock (printed)
        {
            foreach (var a in engine.Accounts)
            {
                var line = a.State + (a.Message is null ? "" : $": {a.Message}");
                if (printed.GetValueOrDefault(a.Account.Id) == line) continue;
                printed[a.Account.Id] = line;
                Console.WriteLine($"[{a.Account.DisplayName}] {line} ({a.ItemCount} items)");
            }
        }
    };

    await engine.StartAsync(cts.Token);
    if (!engine.IsMounted)
    {
        Console.Error.WriteLine(engine.MountError ?? "Mount failed.");
        return 1;
    }
    if (engine.Accounts.Count == 0)
        Console.WriteLine("No accounts; mounting an empty drive. Run: unidrive login-google");

    Console.WriteLine($"Mounted on {drive}  (Ctrl+C to unmount)");
    try { await Task.Delay(Timeout.Infinite, cts.Token); }
    catch (OperationCanceledException) { }

    Console.WriteLine("Unmounting...");
    await engine.StopAsync();
    Console.WriteLine("Done.");
    return 0;
}
