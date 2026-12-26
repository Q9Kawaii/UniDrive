using System.Reflection;

namespace UniDrive.App.Infrastructure;

internal static class AppVersion
{
    public static string Current { get; } =
        typeof(AppVersion).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0";

    /// <summary>The app's name with its version, for places that identify the running copy.</summary>
    public static string Title => "UniDrive " + Current;
}
