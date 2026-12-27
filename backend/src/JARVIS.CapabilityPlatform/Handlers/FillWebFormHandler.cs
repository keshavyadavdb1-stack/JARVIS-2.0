using System.Text.Json;
using System.Text.Json.Serialization;
using JARVIS.CapabilityPlatform.Browser;
using JARVIS.Contracts.Capabilities;
using Microsoft.Extensions.Logging;
using JARVIS.Contracts.Interfaces;

namespace JARVIS.CapabilityPlatform.Handlers;

/// <summary>CAP-BROW-003 — FillWebForm. Stages field values; does not submit (ADR-030 split).</summary>
public sealed class FillWebFormHandler : CapabilityHandlerBase<FillWebFormArgs>
{
    private readonly BrowserSessionStore _session;
    private readonly IBrowserFormBridge? _bridge;
    internal static readonly Dictionary<string, string> Staged = new(StringComparer.OrdinalIgnoreCase);
    internal static long StagingVersion { get; private set; }

    internal static void ClearStaging(long version)
    {
        lock (Staged)
        {
            if (StagingVersion == version) Staged.Clear();
        }
    }

    public FillWebFormHandler(BrowserSessionStore session, ILogger<FillWebFormHandler> logger, IBrowserFormBridge? bridge = null)
        : base(logger)
    {
        _session = session;
        _bridge = bridge;
    }

    protected override async Task<CapabilityResult> ExecuteAsync(FillWebFormArgs args, CancellationToken ct)
    {
        var page = await _session.WaitForCurrentAsync(ct);
        if (page is null)
            return CapabilityResult.Failure(CapabilityFailureCause.SessionExpired, "No active browser session. Navigate first.");
        if (args.Fields is null || args.Fields.Count == 0)
            return CapabilityResult.Failure(CapabilityFailureCause.InvalidValue, "FillWebForm requires 'fields'.");

        BrowserFormFill? filled;
        try
        {
            filled = _bridge is null ? null : await _bridge.FillVisibleFieldsAsync(page.Url, args.Fields, ct);
        }
        catch (Exception ex) when (ex is TimeoutException or InvalidOperationException or System.Net.WebSockets.WebSocketException)
        {
            return CapabilityResult.Indeterminate("The browser did not confirm whether the fields changed. Check the active page.");
        }
        if (filled is { Filled: false })
            return CapabilityResult.Failure(CapabilityFailureCause.ClientUnavailable,
                "I didn't fill the form. " + (filled.Error ?? "The browser refused it."));
        if (!ReferenceEquals(page, _session.Current))
            return CapabilityResult.Failure(CapabilityFailureCause.SessionExpired, "The browser page changed while filling the form.");

        string[] keys;
        lock (Staged)
        {
            if (!ReferenceEquals(page, _session.Current))
                return CapabilityResult.Failure(CapabilityFailureCause.SessionExpired, "The browser page changed while filling the form.");
            Staged.Clear();
            _session.StagedFormPage = page;
            _session.StagedInBrowser = filled is not null;
            foreach (var (k, v) in args.Fields)
                Staged[k] = v ?? "";
            StagingVersion++;
            keys = Staged.Keys.ToArray();
        }

        return CapabilityResult.Success(new
        {
            url = page.Url.ToString(),
            staged = keys,
            visibleFieldsFilled = filled is not null
        });
    }

    public static CapabilityMetadata Metadata => new()
    {
        CapabilityId = CapabilityId.FillWebForm,
        Version = SemanticVersion.V1,
        DisplayName = "Fill Web Form",
        Description = "Fills text boxes, lists, radio buttons and tick boxes of the form on the current page. Does not submit. fields maps each field name or label to its value; separate several ticks with commas.",
        CategoryCode = "BROW",
        OwnerModuleIdentity = ModuleIdentity.CapabilityPlatform,
        RiskTier = RiskTier.Medium,
        PermissionScope = "BROW.Fill",
        IdempotencyClass = IdempotencyClass.Idempotent,
        DefaultTimeout = TimeSpan.FromSeconds(5),
        MaxTimeout = TimeSpan.FromSeconds(10),
        SupportsCancellation = true,
        SupportsCompensation = false,
        FullOfflineSupport = false,
        Visibility = CapabilityVisibility.UserInvocable,
        StabilityLevel = CapabilityStabilityLevel.Stable,
        RuntimeDependencies = [CapabilityId.NavigateBrowser]
    };
}

public sealed record FillWebFormArgs
{
    [JsonConverter(typeof(FormFieldsConverter))]
    public required Dictionary<string, string> Fields { get; init; }
}

/// <summary>The AI may send a tick as true, or several choices as an array.</summary>
internal sealed class FormFieldsConverter : JsonConverter<Dictionary<string, string>>
{
    public override Dictionary<string, string> Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
    {
        static string Text(JsonElement value) => value.ValueKind switch
        {
            JsonValueKind.True => "yes",
            JsonValueKind.False => "no",
            JsonValueKind.Null => "",
            JsonValueKind.Array => string.Join(", ", value.EnumerateArray().Select(Text)),
            JsonValueKind.Object => throw new JsonException("A form value must be text."),
            _ => value.ToString()
        };
        using var document = JsonDocument.ParseValue(ref reader);
        if (document.RootElement.ValueKind != JsonValueKind.Object) throw new JsonException("Form fields must be names with values.");
        var fields = new Dictionary<string, string>();
        foreach (var field in document.RootElement.EnumerateObject()) fields[field.Name] = Text(field.Value);
        return fields;
    }

    public override void Write(Utf8JsonWriter writer, Dictionary<string, string> value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        foreach (var (name, text) in value) writer.WriteString(name, text);
        writer.WriteEndObject();
    }
}
