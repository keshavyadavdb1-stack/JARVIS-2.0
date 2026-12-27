using JARVIS.Infrastructure.Configuration;
using Microsoft.Extensions.Configuration;

namespace JARVIS.Host;

/// <summary>The startup configuration layers and resolved paths for one profile.</summary>
internal sealed class HostConfiguration
{
    internal const string FileName = "userconfig.json";

    public string DataDirectory { get; }
    public string LogDirectory { get; }
    public string VaultDirectory { get; }
    public IConfigurationRoot UserValues { get; }
    public IConfigurationRoot TrustedOverrides { get; }
    public IConfigurationRoot Effective { get; }
    public IReadOnlyList<string> Warnings { get; }

    public HostConfiguration(IConfiguration defaults, IConfigurationRoot trustedOverrides, string? testingProfile = null)
    {
        var startup = new ConfigurationBuilder().AddConfiguration(defaults)
            .AddConfiguration(trustedOverrides).Build();
        var standard = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "JARVIS");
        DataDirectory = Resolve(testingProfile ?? startup["JARVIS:DataDirectory"] ?? standard);
        var isolated = testingProfile is not null || !DataDirectory.Equals(Resolve(standard), StringComparison.OrdinalIgnoreCase);
        LogDirectory = Resolve((testingProfile is null ? startup["JARVIS:LogDirectory"] : null)
            ?? Path.Combine(DataDirectory, "logs"));
        VaultDirectory = Resolve((testingProfile is null ? startup["JARVIS:VaultDirectory"] : null)
            ?? Path.Combine(DataDirectory, "vault"));

        var warnings = new List<string>();
        UserValues = UserConfigOverlay.Load(Path.Combine(DataDirectory, FileName), warnings.Add);
        Warnings = warnings;
        TrustedOverrides = trustedOverrides;
        var paths = new Dictionary<string, string?>
        {
            ["JARVIS:DataDirectory"] = DataDirectory,
            ["JARVIS:LogDirectory"] = LogDirectory,
            ["JARVIS:VaultDirectory"] = VaultDirectory
        };
        if (isolated)
        {
            paths["JARVIS:PlanDirectory"] = Path.Combine(DataDirectory, "Plans");
            paths["JARVIS:CircuitBreakerDirectory"] = Path.Combine(DataDirectory, "circuit_breakers");
            paths["JARVIS:EmbeddingModelDirectory"] = Path.Combine(DataDirectory, "models", "bge-small-en-v1.5");
        }

        Effective = new ConfigurationBuilder().AddConfiguration(defaults)
            .AddConfiguration(UserValues).AddConfiguration(TrustedOverrides)
            .AddInMemoryCollection(paths).Build();
    }

    private static string Resolve(string path) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(Environment.ExpandEnvironmentVariables(path)));
}
