using System.Reflection;
using System.Runtime.Loader;
using JARVIS.Infrastructure.Updates;

namespace JARVIS.PluginPlatform;

/// <summary>
/// Interface for plugin sandbox operations.
/// </summary>
public interface IPluginSandbox : IDisposable
{
    Assembly? PluginAssembly { get; }
    bool IsUnloaded { get; }
    Assembly LoadPlugin();
    void Unload();
}

/// <summary>
/// Collectible assembly load context for trusted plugins and hot reload.
/// Plugin code has the host process's permissions. This is not a security boundary.
/// </summary>
public sealed class PluginSandbox : IPluginSandbox
{
    private PluginLoadContext? _loadContext;
    internal string? VerifiedThumbprint { get; private set; }
    public Assembly? PluginAssembly { get; private set; }
    public bool IsUnloaded { get; private set; }
    
    private readonly string _pluginId;
    private readonly string _pluginPath;
    private readonly PluginBinaryTrust _trust;

    public PluginSandbox(string pluginId, string pluginPath, IAuthenticodeVerifier verifier,
        string signerThumbprint = PluginBinaryTrust.UnconfiguredSigner)
    {
        _pluginId = pluginId;
        _pluginPath = Path.GetFullPath(pluginPath);
        _trust = new PluginBinaryTrust(verifier, signerThumbprint);
    }

    /// <summary>
    /// Loads the plugin assembly into the isolated context.
    /// </summary>
    public Assembly LoadPlugin()
    {
        if (IsUnloaded)
            throw new InvalidOperationException($"Cannot load plugin '{_pluginId}': sandbox is unloaded.");

        if (PluginAssembly is not null) return PluginAssembly;
        using var verified = _trust.OpenVerified(_pluginPath, out var verdict);
        _loadContext = new PluginLoadContext(_pluginPath, _trust);
        PluginAssembly = _loadContext.LoadFromAssemblyPath(_pluginPath);
        VerifiedThumbprint = verdict.Thumbprint;
        return PluginAssembly;
    }

    /// <summary>
    /// Unloads the plugin assembly context for hot reload.
    /// After unload, the sandbox is disposed and cannot be reused.
    /// </summary>
    public void Unload()
    {
        if (IsUnloaded) return;

        _loadContext?.Unload();
        _loadContext = null;
        IsUnloaded = true;
        PluginAssembly = null;

        // Encourage GC to collect unloaded assemblies
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }

    public void Dispose()
    {
        Unload();
    }
}

/// <summary>
/// Custom AssemblyLoadContext for plugin isolation.
/// Collectible contexts allow proper unloading for hot reload.
/// </summary>
internal sealed class PluginLoadContext : AssemblyLoadContext
{
    private readonly AssemblyDependencyResolver _resolver;

    private readonly PluginBinaryTrust _trust;

    internal PluginLoadContext(string pluginPath, PluginBinaryTrust trust)
        : base(isCollectible: true)
    {
        _trust = trust;
        _resolver = new AssemblyDependencyResolver(pluginPath);
    }

    protected override Assembly? Load(AssemblyName assemblyName)
    {
        // Resolve plugin dependencies from the plugin directory
        var assemblyPath = _resolver.ResolveAssemblyToPath(assemblyName);
        if (assemblyPath != null)
        {
            using var verified = _trust.OpenVerified(assemblyPath, out _);
            return LoadFromAssemblyPath(assemblyPath);
        }

        // Fall back to default load context (shared runtime assemblies)
        return null;
    }

    protected override IntPtr LoadUnmanagedDll(string unmanagedDllName)
    {
        var libraryPath = _resolver.ResolveUnmanagedDllToPath(unmanagedDllName);
        if (libraryPath != null)
        {
            using var verified = _trust.OpenVerified(libraryPath, out _);
            return LoadUnmanagedDllFromPath(libraryPath);
        }

        return IntPtr.Zero;
    }
}
