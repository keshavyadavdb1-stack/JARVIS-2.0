using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using JARVIS.BrowserBridge.Protocol;
using JARVIS.Contracts.Interfaces;
using Microsoft.Extensions.Logging;

namespace JARVIS.BrowserBridge;

/// <summary>
/// PHASE 3: WebSocket server for browser extension connections.
/// Listens on localhost:8765 for browser extension connections.
///
/// Security:
/// - Accepts TCP connections only from loopback (checked, not merely documented)
/// - Requires the shared auth token, compared in constant time
/// - Rejects browser origins other than the extension itself, so a web page cannot dial in
/// - Session ids are minted by the server and bound to the connection that authenticated
/// </summary>
public sealed class BrowserBridgeServer : IDisposable, JARVIS.Contracts.Interfaces.IBrowserFormBridge
{
    private readonly ILogger<BrowserBridgeServer> _logger;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ConcurrentDictionary<string, BrowserSession> _sessions = new();
    private readonly HttpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly byte[] _authTokenHash;
    private readonly object _lifecycleGate = new();
    private Task? _stopTask;
    private string? _pairedOrigin;
    private const string BridgeProtocol = "jarvis-bridge-v1";
    private bool _disposed;

    public const int DefaultPort = 8765;

    /// <summary>The extension sends a keepalive every 20 seconds; three missed ones mean it is gone.</summary>
    internal TimeSpan SilenceLimit { get; init; } = TimeSpan.FromSeconds(65);

    public bool IsRunning { get; private set; }
    /// <summary>The token the user pastes into the extension. Never logged.</summary>
    public string AuthToken { get; }
    public int Port { get; }
    public string? PairingToken => IsRunning ? AuthToken : null;
    public bool IsPaired => GetActiveSessions().Count > 0;

    private const string TooManyBrowsers = "More than one browser is paired. Disconnect the others first.";

    public async Task<BrowserFormFill?> FillVisibleFieldsAsync(Uri expectedPage, Dictionary<string, string> fields, CancellationToken ct)
    {
        var sessions = GetActiveSessions();
        if (sessions.Count == 0) return null;
        if (sessions.Count != 1) return new(false, TooManyBrowsers);

        var response = await sessions[0].SendCommandAsync(new JARVIS.BrowserBridge.Protocol.FillFormCommand
        {
            Id = Guid.NewGuid().ToString("N"),
            Method = "fillForm",
            ExpectedUrl = expectedPage.AbsoluteUri,
            Fields = fields,
            TimeoutMs = 4000
        }, ct);
        if (!response.Success) return new(false, response.ErrorCode == "readiness_timeout"
            ? "The requested form fields did not become available in time."
            : "The browser could not fill the form. Check the fields on the active page.");
        return response.Result is System.Text.Json.JsonElement result &&
            result.ValueKind == System.Text.Json.JsonValueKind.Object &&
            result.TryGetProperty("verifiedCount", out var count) && count.TryGetInt32(out var verified) &&
            verified == fields.Count
            ? new(true)
            : new(false, "The browser extension did not confirm the values. Reload it on the browser's extensions page, then pair it again.");
    }

    public async Task<BrowserPageText?> ReadPageAsync(Uri expectedPage, int maxChars, CancellationToken ct)
    {
        var sessions = GetActiveSessions();
        if (sessions.Count == 0) return null;
        if (sessions.Count != 1) return new(null, Error: TooManyBrowsers);

        var response = await sessions[0].SendCommandAsync(new JARVIS.BrowserBridge.Protocol.ReadPageCommand
        {
            Id = Guid.NewGuid().ToString("N"),
            Method = "readPage",
            ExpectedUrl = expectedPage.AbsoluteUri,
            MaxChars = maxChars,
            TimeoutMs = 4000
        }, ct);
        // The extension's own error can quote the page, so it is not passed on.
        if (!response.Success ||
            response.Result is not System.Text.Json.JsonElement { ValueKind: System.Text.Json.JsonValueKind.Object } result ||
            !result.TryGetProperty("text", out var text) || text.ValueKind != System.Text.Json.JsonValueKind.String)
            return new(null, Error: "The browser couldn't read it. Keep that page in front, and reload the JARVIS extension if it is an older version.");

        var shown = text.GetString()!;
        var truncated = result.TryGetProperty("truncated", out var cut) && cut.ValueKind == System.Text.Json.JsonValueKind.True;
        return shown.Length <= maxChars ? new(shown, truncated) : new(shown[..maxChars], true);
    }

    public async Task<BrowserFormSubmission?> SubmitFormAsync(Uri expectedPage, Dictionary<string, string> fields,
        Uri? expectedAction, CancellationToken ct)
    {
        var sessions = GetActiveSessions();
        if (sessions.Count == 0) return null;
        if (sessions.Count != 1)
            return new(BrowserFormOutcome.NotSent, TooManyBrowsers);

        JARVIS.BrowserBridge.Protocol.BrowserResponse response;
        try
        {
            response = await sessions[0].SendCommandAsync(new JARVIS.BrowserBridge.Protocol.SubmitFormCommand
            {
                Id = Guid.NewGuid().ToString("N"),
                Method = "submitForm",
                ExpectedUrl = expectedPage.AbsoluteUri,
                ExpectedAction = expectedAction?.AbsoluteUri,
                Fields = fields,
                TimeoutMs = 15000
            }, ct);
        }
        catch (Exception ex) when (ex is TimeoutException or InvalidOperationException or WebSocketException or OperationCanceledException)
        {
            // The command may already have reached the page.
            _logger.LogWarning(ex, "[BrowserBridge] No answer to the form submission");
            return new(BrowserFormOutcome.Unknown);
        }

        if (!response.Success)
            return new(BrowserFormOutcome.NotSent, "The browser refused to submit the form. Check the active page.");
        if (response.Result is not System.Text.Json.JsonElement { ValueKind: System.Text.Json.JsonValueKind.Object } result ||
            !result.TryGetProperty("navigated", out var navigated) || navigated.ValueKind != System.Text.Json.JsonValueKind.True)
            return new(BrowserFormOutcome.Unknown);

        // Page titles, URLs and refusal text are page-controlled. The capability needs
        // only the structured outcome and status, never website prose in model context.
        return new(BrowserFormOutcome.Answered,
            HttpStatus: result.TryGetProperty("status", out var status) && status.TryGetInt32(out var code) &&
                code is >= 100 and <= 599 ? code : 0);
    }

    public BrowserBridgeServer(
        ILogger<BrowserBridgeServer> logger,
        ILoggerFactory loggerFactory,
        int port = DefaultPort)
    {
        _logger = logger;
        _loggerFactory = loggerFactory;
        Port = port;
        AuthToken = GenerateAuthToken();
        // Only the hash is kept for comparison, so the live secret is not held a second place
        // and the comparison cannot leak length or prefix timing.
        _authTokenHash = SHA256.HashData(Encoding.UTF8.GetBytes(AuthToken));

        _listener = new HttpListener();
        _listener.Prefixes.Add($"http://localhost:{port}/");
    }

    /// <summary>
    /// Start the WebSocket server.
    /// </summary>
    public Task StartAsync(CancellationToken ct = default)
    {
        lock (_lifecycleGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (IsRunning || _stopTask is not null)
                throw new InvalidOperationException("Bridge server instances can only be started once.");

            _listener.Start();
            IsRunning = true;
            _logger.LogInformation("[BrowserBridge] Server started on port {Port}", Port);
            _ = AcceptLoopAsync(_cts.Token);
        }

        return Task.CompletedTask;
    }

    /// <summary>Stop accepting sessions and close the sessions owned by this shutdown.</summary>
    public Task StopAsync()
    {
        lock (_lifecycleGate)
        {
            if (_stopTask is not null) return _stopTask;
            if (!IsRunning) return Task.CompletedTask;

            IsRunning = false;
            // Claim sessions before cancellation wakes the connection cleanup. Only the caller
            // that removes a session may dispose it.
            var sessions = TakeSessions();
            _cts.Cancel();
            _listener.Stop();
            return _stopTask = CloseSessionsAsync(sessions);
        }
    }

    private List<BrowserSession> TakeSessions()
    {
        var sessions = new List<BrowserSession>();
        foreach (var id in _sessions.Keys)
        {
            if (_sessions.TryRemove(id, out var session))
                sessions.Add(session);
        }
        return sessions;
    }

    private async Task CloseSessionsAsync(List<BrowserSession> sessions)
    {
        await Task.WhenAll(sessions.Select(async session =>
        {
            using (session)
                await session.CloseAsync("Server shutdown");
        }));
        _logger.LogInformation("[BrowserBridge] Server stopped");
    }

    /// <summary>
    /// Get all active browser sessions.
    /// </summary>
    public IReadOnlyList<BrowserSession> GetActiveSessions()
    {
        return _sessions.Values.Where(s => s.IsConnected).ToList();
    }

    /// <summary>
    /// Get a specific session by ID.
    /// </summary>
    public BrowserSession? GetSession(string sessionId)
    {
        return _sessions.TryGetValue(sessionId, out var session) ? session : null;
    }

    /// <summary>
    /// Background loop to accept WebSocket connections.
    /// </summary>
    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var context = await _listener.GetContextAsync();
                
                // Handle connection in background
                _ = HandleConnectionAsync(context, ct);
            }
        }
        catch (Exception ex) when (ct.IsCancellationRequested && ex is HttpListenerException or ObjectDisposedException)
        {
            // Normal shutdown
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[BrowserBridge] Error in accept loop");
        }
    }

    /// <summary>
    /// Handle a single WebSocket connection.
    /// </summary>
    private async Task HandleConnectionAsync(HttpListenerContext context, CancellationToken ct)
    {
        try
        {
            // Peer identity: the listener is bound to localhost, but the check is enforced here
            // as well so a mis-set prefix can never widen the surface silently.
            if (!IsLoopback(context.Request.RemoteEndPoint))
            {
                _logger.LogWarning("[BrowserBridge] Rejected non-loopback connection from {RemoteEndPoint}",
                    context.Request.RemoteEndPoint);
                context.Response.StatusCode = 403;
                context.Response.Close();
                return;
            }

            var origin = context.Request.Headers["Origin"];
            if (!IsExtensionOrigin(origin))
            {
                context.Response.StatusCode = 403;
                context.Response.Close();
                return;
            }

            if (!context.Request.IsWebSocketRequest)
            {
                context.Response.StatusCode = 400;
                context.Response.Close();
                return;
            }

            if (context.Request.Url?.Query.Length != 0 || !AuthTokenMatches(SubProtocolToken(context.Request)))
            {
                _logger.LogWarning("[BrowserBridge] Connection rejected: invalid authentication");
                context.Response.StatusCode = 401;
                context.Response.Close();
                return;
            }

            lock (_lifecycleGate)
            {
                // Bind this server's pairing token to the first authenticated installation.
                // Unpacked Chromium installations can have different extension IDs.
                _pairedOrigin ??= origin;
                if (!string.Equals(_pairedOrigin, origin, StringComparison.Ordinal))
                {
                    context.Response.StatusCode = 403;
                    context.Response.Close();
                    return;
                }
            }

            var wsContext = await context.AcceptWebSocketAsync(BridgeProtocol);
            var webSocket = wsContext.WebSocket;

            // Wait for connection info message
            var connectionInfo = await ReceiveConnectionInfoAsync(webSocket, ct);
            if (connectionInfo is null)
            {
                _logger.LogWarning("[BrowserBridge] Connection rejected: no connection info received");
                await webSocket.CloseAsync(
                    WebSocketCloseStatus.PolicyViolation,
                    "No connection info",
                    ct);
                return;
            }

            // Create session. The id is minted HERE and bound to this authenticated connection;
            // the client can no longer choose or overwrite a session id.
            var sessionId = Guid.NewGuid().ToString("N");
            BrowserSession session;
            lock (_lifecycleGate)
            {
                if (!IsRunning || ct.IsCancellationRequested)
                {
                    webSocket.Dispose();
                    return;
                }
                session = new BrowserSession(
                    sessionId,
                    webSocket,
                    connectionInfo,
                    _loggerFactory.CreateLogger<BrowserSession>());
                _sessions[sessionId] = session;
            }

            _logger.LogInformation("[BrowserBridge] Browser connected: {Browser} v{Version} (session {SessionId})",
                connectionInfo.BrowserName,
                connectionInfo.BrowserVersion,
                sessionId);

            try
            {
                // Send acknowledgment
                await SendAckAsync(webSocket, ct);

                // Wait for session to close. V7: a browser that dies without closing leaves the socket
                // "open". Silence is counted in ticks, so time the PC spends asleep does not count.
                var tick = TimeSpan.FromSeconds(1);
                var silence = TimeSpan.Zero;
                var heard = session.MessagesReceived;
                while (session.IsConnected && !ct.IsCancellationRequested)
                {
                    await Task.Delay(tick, ct);
                    if (session.MessagesReceived != heard)
                    {
                        heard = session.MessagesReceived;
                        silence = TimeSpan.Zero;
                    }
                    else if ((silence += tick) >= SilenceLimit)
                    {
                        _logger.LogWarning("[BrowserBridge] Nothing heard from the browser; dropping session {SessionId}", sessionId);
                        break;
                    }
                }
            }
            finally
            {
                if (_sessions.TryRemove(sessionId, out _))
                    session.Dispose();
            }

            _logger.LogInformation("[BrowserBridge] Browser disconnected (session {SessionId})", sessionId);
        }
        catch (Exception ex) when (ct.IsCancellationRequested && ex is OperationCanceledException or WebSocketException or ObjectDisposedException)
        {
            // Shutdown interrupted the connection loop.
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[BrowserBridge] Error handling connection");
        }
    }

    /// <summary>
    /// Receive connection info from browser extension on connect.
    /// </summary>
    private async Task<BrowserConnectionInfo?> ReceiveConnectionInfoAsync(
        WebSocket webSocket,
        CancellationToken ct)
    {
        var buffer = new byte[4096];
        var segment = new ArraySegment<byte>(buffer);
        
        // Bounded read: a client cannot make the server buffer an unbounded frame.
        using var frameCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        frameCts.CancelAfter(TimeSpan.FromSeconds(10));
        var result = await webSocket.ReceiveAsync(segment, frameCts.Token);
        if (result.MessageType != WebSocketMessageType.Text || !result.EndOfMessage || result.Count <= 0)
            return null;

        var json = Encoding.UTF8.GetString(buffer, 0, result.Count);
        
        BrowserConnectionInfo? info;
        try
        {
            info = JsonSerializer.Deserialize<BrowserConnectionInfo>(json, new JsonSerializerOptions
            {
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase
            });
        }
        catch (JsonException ex)
        {
            _logger.LogError(ex, "[BrowserBridge] Failed to parse connection info");
            return null;
        }

        // Input validation: only bounded, printable client-asserted metadata is accepted.
        return info is not null && IsWellFormedMetadata(info) ? info : null;
    }

    private static bool IsWellFormedMetadata(BrowserConnectionInfo info)
    {
        static bool Plausible(string? value, int maxLength) =>
            value is null || (value.Length <= maxLength && value.All(c => !char.IsControl(c)));

        return Plausible(info.BrowserName, 64)
            && Plausible(info.BrowserVersion, 32)
            && Plausible(info.CurrentUrl, 2048)
            && Plausible(info.CurrentTitle, 512);
    }

    /// <summary>
    /// Send acknowledgment to browser after successful connection.
    /// </summary>
    private async Task SendAckAsync(WebSocket webSocket, CancellationToken ct)
    {
        var ack = new
        {
            type = "ack",
            message = "Connected to JARVIS",
            timestamp = DateTimeOffset.UtcNow
        };

        var json = JsonSerializer.Serialize(ack);
        var bytes = Encoding.UTF8.GetBytes(json);
        
        await webSocket.SendAsync(
            new ArraySegment<byte>(bytes),
            WebSocketMessageType.Text,
            endOfMessage: true,
            ct);
    }

    /// <summary>Constant-time check of a presented token against the configured one.</summary>
    private bool AuthTokenMatches(string? presented)
    {
        if (string.IsNullOrEmpty(presented)) return false;
        var presentedHash = SHA256.HashData(Encoding.UTF8.GetBytes(presented));
        return CryptographicOperations.FixedTimeEquals(presentedHash, _authTokenHash);
    }

    private static bool IsLoopback(IPEndPoint? remote) =>
        remote is not null && IPAddress.IsLoopback(remote.Address);

    private static bool IsExtensionOrigin(string? origin)
    {
        const string prefix = "chrome-extension://";
        return origin is not null && origin.Length == prefix.Length + 32 &&
            origin.StartsWith(prefix, StringComparison.Ordinal) &&
            origin[prefix.Length..].All(c => c is >= 'a' and <= 'p');
    }

    private static string? SubProtocolToken(HttpListenerRequest request)
    {
        const string prefix = "jarvis-token.";
        var parts = request.Headers["Sec-WebSocket-Protocol"]?.Split(',', StringSplitOptions.TrimEntries);
        return parts is [BridgeProtocol, var credential] && credential.StartsWith(prefix, StringComparison.Ordinal)
            ? credential[prefix.Length..]
            : null;
    }

    /// <summary>
    /// Generate a secure random auth token for browser connection.
    /// </summary>
    private static string GenerateAuthToken()
    {
        var bytes = new byte[32];
        using var rng = RandomNumberGenerator.Create();
        rng.GetBytes(bytes);
        return Convert.ToBase64String(bytes).Replace("+", "-").Replace("/", "_").TrimEnd('=');
    }

    public void Dispose()
    {
        List<BrowserSession> sessions;
        lock (_lifecycleGate)
        {
            if (_disposed) return;
            _disposed = true;
            IsRunning = false;
            sessions = TakeSessions();
            _cts.Cancel();
            _cts.Dispose();
            _listener.Close();
        }

        foreach (var session in sessions)
            session.Dispose();
    }
}
