using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;

namespace JARVIS.Infrastructure.Updates;

/// <summary>
/// WinVerifyTrust + certificate thumbprint check (ADR-036).
/// Fail-closed: unsigned or thumbprint-mismatch payloads are rejected.
/// </summary>
public sealed class WindowsAuthenticodeVerifier : IAuthenticodeVerifier
{
    public AuthenticodeVerdict Verify(string filePath, string expectedThumbprint)
    {
        if (!File.Exists(filePath))
            return new AuthenticodeVerdict(false, "File not found.", null);

        try
        {
            var cert = X509Certificate.CreateFromSignedFile(filePath);
            using var x509 = new X509Certificate2(cert);
            var thumb = x509.Thumbprint;
            if (string.IsNullOrWhiteSpace(thumb))
                return new AuthenticodeVerdict(false, "Signed file has empty thumbprint.", null);

            if (!thumb.Equals(expectedThumbprint.Replace(" ", ""), StringComparison.OrdinalIgnoreCase))
                return new AuthenticodeVerdict(false, "Authenticode thumbprint mismatch.", thumb);

            var trust = WinVerifyTrustFile(filePath);
            return trust
                ? new AuthenticodeVerdict(true, "WinVerifyTrust + thumbprint OK.", thumb)
                : new AuthenticodeVerdict(false, "WinVerifyTrust rejected the signature.", thumb);
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            return new AuthenticodeVerdict(false, "File is not Authenticode-signed.", null);
        }
        catch (Exception ex)
        {
            return new AuthenticodeVerdict(false, ex.Message, null);
        }
    }

    private static bool WinVerifyTrustFile(string filePath)
    {
        var fileName = new WINTRUST_FILE_INFO
        {
            cbStruct = (uint)Marshal.SizeOf<WINTRUST_FILE_INFO>(),
            pcwszFilePath = filePath
        };
        var filePtr = Marshal.AllocHGlobal(Marshal.SizeOf(fileName));
        try
        {
            Marshal.StructureToPtr(fileName, filePtr, false);
            var data = new WINTRUST_DATA
            {
                cbStruct = (uint)Marshal.SizeOf<WINTRUST_DATA>(),
                dwUIChoice = 2,          // WTD_UI_NONE
                fdwRevocationChecks = 0, // WTD_REVOKE_NONE
                dwUnionChoice = 1,       // WTD_CHOICE_FILE
                pFile = filePtr,
                dwStateAction = 1,       // WTD_STATEACTION_VERIFY
                dwProvFlags = 0x00000080 // WTD_CACHE_ONLY_URL_RETRIEVAL — no network
            };
            var guid = WINTRUST_ACTION_GENERIC_VERIFY_V2;
            var hr = WinVerifyTrust(IntPtr.Zero, ref guid, ref data);
            data.dwStateAction = 2; // CLOSE
            WinVerifyTrust(IntPtr.Zero, ref guid, ref data);
            return hr == 0;
        }
        finally
        {
            Marshal.FreeHGlobal(filePtr);
        }
    }

    private static readonly Guid WINTRUST_ACTION_GENERIC_VERIFY_V2 =
        new("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");

    [DllImport("wintrust.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern int WinVerifyTrust(IntPtr hwnd, ref Guid pgActionID, ref WINTRUST_DATA pWVTData);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WINTRUST_FILE_INFO
    {
        public uint cbStruct;
        public string pcwszFilePath;
        public IntPtr hFile;
        public IntPtr pgKnownSubject;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WINTRUST_DATA
    {
        public uint cbStruct;
        public IntPtr pPolicyCallbackData;
        public IntPtr pSIPClientData;
        public uint dwUIChoice;
        public uint fdwRevocationChecks;
        public uint dwUnionChoice;
        public IntPtr pFile;
        public uint dwStateAction;
        public IntPtr hWVTStateData;
        public IntPtr pwszURLReference;
        public uint dwProvFlags;
        public uint dwUIContext;
        public IntPtr pSignatureSettings;
    }
}
