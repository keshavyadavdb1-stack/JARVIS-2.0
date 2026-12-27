using JARVIS.Infrastructure.Updates;

namespace JARVIS.PluginPlatform;

/// <summary>The same pinned signer applies to the entry assembly and private dependencies.</summary>
internal sealed class PluginBinaryTrust(IAuthenticodeVerifier verifier, string signerThumbprint)
{
    internal const string UnconfiguredSigner = "";

    internal FileStream OpenVerified(string path, out AuthenticodeVerdict verdict)
    {
        // On Windows, deny replacement and writes while validating and loading this file.
        var file = File.OpenRead(path);
        try
        {
            verdict = verifier.Verify(path, signerThumbprint);
            if (!verdict.Trusted) throw new PluginBinaryTrustException(verdict);
            return file;
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }
}

internal sealed class PluginBinaryTrustException(AuthenticodeVerdict verdict) : IOException(verdict.Detail)
{
    internal AuthenticodeVerdict Verdict { get; } = verdict;
}
