using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using System.Text;

namespace JARVIS.Host;

/// <summary>
/// One-time API key setup utility.
/// Stores provider API keys into the DPAPI-encrypted vault so JARVIS can use them.
/// Called when JARVIS starts and detects no keys are configured.
/// Also exposed as a standalone console mode via --setup flag.
/// </summary>
internal sealed class ApiKeySetup(ISecretsAdapter secrets, ICheckApiKey? checker = null)
{
    private static readonly Dictionary<string, (string Label, string HelpUrl)> _providers = new()
    {
        ["AI:GroqApiKey"]       = ("Groq",       "https://console.groq.com/keys"),
        ["AI:GeminiApiKey"]     = ("Gemini",      "https://aistudio.google.com/app/apikey"),
        ["AI:OpenRouterApiKey"] = ("OpenRouter",  "https://openrouter.ai/settings/keys")
    };

    /// <summary>
    /// Returns true if at least one provider API key is stored in the vault.
    /// </summary>
    public bool HasAnyKey() => _providers.Keys.Any(HasKey);

    private bool HasKey(string name)
    {
        try { return !string.IsNullOrWhiteSpace(secrets.GetSecretAsync(name, ModuleIdentity.AIGateway).GetAwaiter().GetResult()); }
        catch (Exception ex) when (ex is SecretNotFoundException or SecretAccessDeniedException) { return false; }
    }

    /// <summary>
    /// Run the interactive key setup in the current console.
    /// Works in both the setup console window and the host console.
    /// </summary>
    public void RunInteractive()
    {
        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.WriteLine();
        Console.WriteLine("╔══════════════════════════════════════════════════╗");
        Console.WriteLine("║         JARVIS API Key Setup                     ║");
        Console.WriteLine("║  Keys are encrypted with Windows DPAPI and       ║");
        Console.WriteLine("║  stored locally. Each key goes only to its own    ║");
        Console.WriteLine("║  provider, to check it and to answer requests.   ║");
        Console.WriteLine("╚══════════════════════════════════════════════════╝");
        Console.ResetColor();
        Console.WriteLine();

        bool anyEntered = false;

        foreach (var (keyName, (label, url)) in _providers)
        {
            bool hasKey = HasKey(keyName);

            Console.ForegroundColor = ConsoleColor.Yellow;
            Console.Write($"  {label} API Key");
            Console.ResetColor();

            if (hasKey)
            {
                Console.ForegroundColor = ConsoleColor.Green;
                Console.Write(" [already set]");
                Console.ResetColor();
                Console.Write(" — press Enter to skip, or type a new key to replace: ");
            }
            else
            {
                Console.ForegroundColor = ConsoleColor.DarkGray;
                Console.WriteLine($"\n  Get key at: {url}");
                Console.ResetColor();
                Console.Write("  Enter key (or press Enter to skip): ");
            }

            var key = ReadPasswordLine();
            Console.WriteLine();

            if (!string.IsNullOrWhiteSpace(key))
            {
                var check = SaveIfUsableAsync(keyName, key).GetAwaiter().GetResult();
                Console.ForegroundColor = check switch
                {
                    ApiKeyCheck.Accepted => ConsoleColor.Green, ApiKeyCheck.Rejected => ConsoleColor.Red, _ => ConsoleColor.Yellow
                };
                Console.WriteLine(check switch
                {
                    ApiKeyCheck.Accepted => $"  ✓ {label} accepted the key. Saved.",
                    ApiKeyCheck.Rejected => $"  ✗ {label} rejected this key, so it was not saved." +
                                            (hasKey ? " The key you had before is unchanged." : ""),
                    _ => $"  ✓ {label} key saved. It couldn't be checked right now (no connection, or {label} is busy)."
                });
                Console.ResetColor();
                anyEntered |= hasKey || check != ApiKeyCheck.Rejected;
            }
            else if (hasKey)
            {
                Console.ForegroundColor = ConsoleColor.DarkGray;
                Console.WriteLine($"  → {label} key unchanged.");
                Console.ResetColor();
                anyEntered = true;
            }
            else
            {
                Console.ForegroundColor = ConsoleColor.DarkGray;
                Console.WriteLine($"  → {label} skipped.");
                Console.ResetColor();
            }

            Console.WriteLine();
        }

        if (!anyEntered)
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine("  No keys entered. JARVIS will still work for");
            Console.WriteLine("  local commands (volume, apps, files) but AI");
            Console.WriteLine("  responses will not work.");
            Console.ResetColor();
        }
        else
        {
            Console.ForegroundColor = ConsoleColor.Cyan;
            Console.WriteLine("  All done! JARVIS will use these keys on next start.");
            Console.ResetColor();
        }

        Console.WriteLine();
    }

    /// <summary>
    /// Asks the provider about a new key first. Only a definite refusal stops it from being saved;
    /// a key that could not be checked is kept, and a stored key is never removed here.
    /// </summary>
    internal async Task<ApiKeyCheck> SaveIfUsableAsync(string keyName, string key)
    {
        key = key.Trim();
        var provider = _providers[keyName].Label.ToLowerInvariant();
        var check = checker is null ? ApiKeyCheck.NotChecked : await checker.CheckAsync(provider, key);
        if (check != ApiKeyCheck.Rejected)
            await secrets.SetSecretAsync(keyName, key, ModuleIdentity.AIGateway);
        return check;
    }

    /// <summary>
    /// Show current key status without prompting.
    /// </summary>
    public void ShowStatus()
    {
        Console.WriteLine();
        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.WriteLine("  JARVIS API Key Status:");
        Console.ResetColor();
        foreach (var (keyName, (label, _)) in _providers)
        {
            bool has = HasKey(keyName);
            Console.Write($"    {label,-15}");
            if (has)
            {
                Console.ForegroundColor = ConsoleColor.Green;
                Console.WriteLine("  ✓ configured");
            }
            else
            {
                Console.ForegroundColor = ConsoleColor.DarkGray;
                Console.WriteLine("  ✗ not set");
            }
            Console.ResetColor();
        }
        Console.WriteLine();
    }

    // ── Secure input (masks key characters) ──────────────────────────────────

    private static string ReadPasswordLine()
    {
        var sb = new StringBuilder();
        try
        {
            while (true)
            {
                var key = Console.ReadKey(intercept: true);
                if (key.Key == ConsoleKey.Enter)   break;
                if (key.Key == ConsoleKey.Backspace)
                {
                    if (sb.Length > 0) { sb.Remove(sb.Length - 1, 1); Console.Write("\b \b"); }
                    continue;
                }
                if (key.Key == ConsoleKey.Escape) { sb.Clear(); break; }
                sb.Append(key.KeyChar);
                Console.Write('*');
            }
        }
        catch (InvalidOperationException)
        {
            // No console available (e.g. launched from IDE without console) — use ReadLine
            return Console.ReadLine() ?? string.Empty;
        }
        return sb.ToString();
    }
}

