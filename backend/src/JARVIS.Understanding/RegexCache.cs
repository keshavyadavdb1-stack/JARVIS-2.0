using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

namespace JARVIS.Understanding;

internal static class RegexCache
{
    /// <summary>
    /// Command matching uses a few hundred patterns. .NET keeps only 15 by default, so most of them were
    /// parsed again for every command.
    /// </summary>
#pragma warning disable CA2255 // Every caller needs it, whether or not it goes through dependency injection.
    [ModuleInitializer]
#pragma warning restore CA2255
    internal static void Enlarge() => Regex.CacheSize = Math.Max(Regex.CacheSize, 1024);
}
