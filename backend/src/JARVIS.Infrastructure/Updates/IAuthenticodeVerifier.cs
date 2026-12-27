namespace JARVIS.Infrastructure.Updates;

public interface IAuthenticodeVerifier
{
    AuthenticodeVerdict Verify(string filePath, string expectedThumbprint);
}

public sealed record AuthenticodeVerdict(bool Trusted, string Detail, string? Thumbprint);
