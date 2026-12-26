namespace UniDrive.App.Infrastructure;

internal static class Install
{
    /// <summary>
    /// True for the published one-file exe, the only form that can be copied or replaced on its own.
    /// A bundled assembly has no file location.
    /// </summary>
#pragma warning disable IL3000
    public static bool IsSingleFile { get; } = typeof(Install).Assembly.Location.Length == 0;
#pragma warning restore IL3000
}
