namespace JARVIS.Contracts.Common;

/// <summary>
/// Finds the data that ships with JARVIS (models, speech helper): in <c>backend/</c> when running
/// from a source checkout, otherwise next to the program.
/// </summary>
public static class InstallPaths
{
    /// <summary>The version of the running program, e.g. "0.8.0".</summary>
    public static string Version => System.Reflection.Assembly.GetEntryAssembly()?.GetName().Version?.ToString(3) ?? "";

    public static string Find(params string[] relative) => Find(AppContext.BaseDirectory, relative);

    internal static string Find(string baseDirectory, string[] relative)
    {
        // .../backend/src/<project>/bin/<configuration>/<framework>/. The solution file proves it is
        // the checkout: an installed copy must not pick up files from unrelated parent folders.
        var backend = Path.GetFullPath(Path.Combine(baseDirectory, "..", "..", "..", "..", ".."));
        var root = File.Exists(Path.Combine(backend, "JARVIS.slnx")) ? backend : baseDirectory;
        return Path.GetFullPath(Path.Combine([root, .. relative]));
    }
}
