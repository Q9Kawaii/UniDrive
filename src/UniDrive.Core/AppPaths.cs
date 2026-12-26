namespace UniDrive.Core;

public static class AppPaths
{
    public static string Root { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "UniDrive");
    public static string IndexDb => Path.Combine(Root, "index.db");
    public static string Tokens => Path.Combine(Root, "tokens");
    public static string Cache => Path.Combine(Root, "cache");
    public static string Config => Path.Combine(Root, "config.json");

    public static void Ensure()
    {
        Directory.CreateDirectory(Root);
        Directory.CreateDirectory(Tokens);
        Directory.CreateDirectory(Cache);
    }
}
