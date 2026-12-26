using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;

namespace UniDrive.App.Infrastructure;

/// <summary>
/// The WinFsp .NET library reads its own file path to check the driver version, and a library
/// loaded from inside a single-file exe has none. Release builds therefore carry it as a
/// resource, which is written to disk and loaded from there.
/// </summary>
internal static class BundledLibraries
{
    private const string WinFspLibrary = "winfsp-msil";

#pragma warning disable CA2255 // Has to run before anything that refers to the library.
    [ModuleInitializer]
    public static void Register() => AssemblyLoadContext.Default.Resolving += (context, name) =>
    {
        if (name.Name != WinFspLibrary) return null;
        using var resource = typeof(BundledLibraries).Assembly.GetManifestResourceStream(WinFspLibrary + ".dll");
        if (resource is null) return null;

        var bytes = new byte[resource.Length];
        resource.ReadExactly(bytes);
        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "UniDrive", "lib", AppVersion.Current);
        var path = Path.Combine(folder, WinFspLibrary + ".dll");
        if (!File.Exists(path) || !File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes))
        {
            Directory.CreateDirectory(folder);
            File.WriteAllBytes(path, bytes);
        }
        return context.LoadFromAssemblyPath(path);
    };
#pragma warning restore CA2255
}
