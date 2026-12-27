using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using JARVIS.BrowserBridge.Protocol;
using Microsoft.Extensions.Logging;

namespace JARVIS.BrowserBridge;

/// <summary>
/// PHASE 3: Represents an active WebSocket connection to a browser extension.
/// Manages command/response correlation and session lifecycle.
/// </summary>
public sealed class BrowserSession : IDisposable
{
    private readonly WebSocket _webSocket;
    private readonly ILogger<BrowserSession> _logger;
    private readonly SemaphoreSlim _sendGate = new(1);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<BrowserResponse>> _pendingCommands = new();
    private readonly ConcurrentDictionary<string, string> _pendingNonces = new();

    /// <summary>Maximum size of one inbound frame from the browser.</summary>
    public const int MaxFrameBytes = 8192;

    /// <summary>How far in the future a response timestamp may be before it is treated as forged.</summary>
    private static readonly TimeSpan ResponseClockSkew = TimeSpan.FromMinutes(1);
    private readonly CancellationTokenSource _cts = new();

    public string SessionId { get; }
    public BrowserConnectionInfo ConnectionInfo { get; }
    public DateTimeOffset ConnectedAt { get; }
    public bool IsConnected => _webSocket.State == WebSocketState.Open;

    /// <summary>Counts every message from the browser, keepalives included.</summary>
    internal long MessagesReceived => Interlocked.Read(ref _messagesReceived);
    private long _messagesReceived;

    public BrowserSession(
        string sessionId,
        WebSocket webSocket,
        BrowserConnectionInfo connectionInfo,
        ILogger<BrowserSession> logger)
    {
        SessionId = sessionId;
        _webSocket = webSocket;
        ConnectionInfo = connectionInfo;
        _logger = logger;
        ConnectedAt = DateTimeOffset.UtcNow;

        // Start background receive loop
        _ = ReceiveLoopAsync(_cts.Token);
    }

    /// <summary>
    /// Send a command to the browser and await response.
    /// </summary>
    public async Task<BrowserResponse> SendCommandAsync(
        BrowserCommand command,
        CancellationToken ct = default)
    {
        if (!IsConnected)
            throw new InvalidOperationException("Browser session is not connected");

        var tcs = new TaskCompletionSource<BrowserResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingCommands[command.Id] = tcs;
        _pendingNonces[command.Id] = command.Nonce;

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(command.TimeoutMs);
        var sent = false;
        try
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(command, new JsonSerializerOptions
            {
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase
            });
            await SendFrameAsync(bytes, deadline.Token);
            sent = true;
            _logger.LogDebug("[BrowserSession] Sent command {Id} ({Method}) to {SessionId}",
                command.Id, command.Method, SessionId);
            return await tcs.Task.WaitAsync(deadline.Token);
        }
        catch (OperationCanceledException)
        {
            if (sent) await TryCancelCommandAsync(command);
            ct.ThrowIfCancellationRequested();
            throw new TimeoutException($"Browser command {command.Method} timed out after {command.TimeoutMs}ms");
        }
        finally
        {
            _pendingCommands.TryRemove(command.Id, out _);
            _pendingNonces.TryRemove(command.Id, out _);
        }
    }

    private async Task SendFrameAsync(byte[] frame, CancellationToken ct)
    {
        await _sendGate.WaitAsync(ct);
        try
        {
            await _webSocket.SendAsync(new ArraySegment<byte>(frame), WebSocketMessageType.Text, true, ct);
        }
        finally
        {
            _sendGate.Release();
        }
    }

    private async Task TryCancelCommandAsync(BrowserCommand command)
    {
        if (!IsConnected) return;
        using var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(250));
        try
        {
            await SendFrameAsync(JsonSerializer.SerializeToUtf8Bytes(new
            {
                type = "cancel", id = command.Id, nonce = command.Nonce
            }), deadline.Token);
        }
        catch (Exception ex) when (ex is WebSocketException or ObjectDisposedException or OperationCanceledException or InvalidOperationException)
        {
            _logger.LogDebug("[BrowserSession] Browser command cancellation could not be sent");
        }
    }

    /// <summary>
    /// Close the browser session.
    /// </summary>
    public async Task CloseAsync(string reason = "Session closed by server")
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try
        {
            if (_webSocket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                // The receive loop owns reads. Send the close frame without awaiting a peer response.
                await _sendGate.WaitAsync(deadline.Token);
                try { await _webSocket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, reason, deadline.Token); }
                finally { _sendGate.Release(); }
            }
        }
        catch (Exception ex) when (ex is WebSocketException or ObjectDisposedException or OperationCanceledException)
        {
            // The listener or browser can disconnect before the close frame is sent.
            _logger.LogDebug(ex, "[BrowserSession] Transport already closing for {SessionId}", SessionId);
        }
        finally
        {
            _cts.Cancel();
        }

        _logger.LogInformation("[BrowserSession] Closed session {SessionId}: {Reason}", SessionId, reason);
    }

    /// <summary>
    /// Background loop to receive responses from browser.
    /// </summary>
    private async Task ReceiveLoopAsync(CancellationToken ct)
    {
        var buffer = new byte[8192];

        try
        {
            while (!ct.IsCancellationRequested && IsConnected)
            {
                var segment = new ArraySegment<byte>(buffer);
                var result = await _webSocket.ReceiveAsync(segment, ct);
                Interlocked.Increment(ref _messagesReceived);

                if (result.MessageType == WebSocketMessageType.Close)
                {
                    _logger.LogInformation("[BrowserSession] Browser closed connection: {Status} {Description}",
                        result.CloseStatus, result.CloseStatusDescription);
                    break;
                }

                if (result.MessageType == WebSocketMessageType.Text)
                {
                    // Oversized or fragmented frames are refused rather than truncated and parsed.
                    if (!result.EndOfMessage || result.Count <= 0 || result.Count >= buffer.Length)
                    {
                        _logger.LogWarning("[BrowserSession] Refused oversized/invalid frame ({Count} bytes) on {SessionId}",
                            result.Count, SessionId);
                        continue;
                    }

                    var json = Encoding.UTF8.GetString(buffer, 0, result.Count);
                    await ProcessMessageAsync(json);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown
        }
        catch (WebSocketException ex)
        {
            _logger.LogWarning(ex, "[BrowserSession] WebSocket error in receive loop");
        }
        finally
        {
            // Complete all pending commands with error
            foreach (var (commandId, tcs) in _pendingCommands)
            {
                tcs.TrySetException(new InvalidOperationException("Session disconnected"));
            }
            _pendingCommands.Clear();
        }
    }

    /// <summary>
    /// Process an incoming message from browser.
    /// </summary>
    private async Task ProcessMessageAsync(string json)
    {
        // Traffic keeps the Chromium extension service worker alive while paired.
        if (json == "keepalive")
            return;

        try
        {
            var response = JsonSerializer.Deserialize<BrowserResponse>(json, new JsonSerializerOptions
            {
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase
            });

            if (response is null)
            {
                _logger.LogWarning("[BrowserSession] Received null response from browser");
                return;
            }

            // Replay/staleness: a response stamped implausibly far in the future is not trusted.
            if (response.Timestamp - DateTimeOffset.UtcNow > ResponseClockSkew)
            {
                _logger.LogWarning("[BrowserSession] Dropped response {Id}: timestamp is in the future", response.Id);
                await Task.CompletedTask;
                return;
            }

            // Match response to pending command. TryRemove makes a second response for the same
            // command id a no-op, so it cannot overwrite the first result.
            if (_pendingCommands.TryRemove(response.Id, out var tcs))
            {
                _pendingNonces.TryRemove(response.Id, out var expectedNonce);
                if (!string.Equals(response.Nonce, expectedNonce, StringComparison.Ordinal))
                {
                    _logger.LogWarning("[BrowserSession] Rejected response {Id}: nonce mismatch (possible replay)", response.Id);
                    tcs.TrySetException(new InvalidOperationException("Response nonce mismatch"));
                    await Task.CompletedTask;
                    return;
                }

                tcs.SetResult(response);
                _logger.LogDebug("[BrowserSession] Received response for command {Id}: {Success}",
                    response.Id, response.Success);
            }
            else
            {
                // Unsolicited, duplicate, or already-consumed command id.
                _logger.LogWarning("[BrowserSession] Ignored response for unknown or spent command {Id}",
                    response.Id);
            }
        }
        catch (JsonException ex)
        {
            _logger.LogError(ex, "[BrowserSession] Failed to deserialize browser response: {Json}",
                json.Length > 200 ? json[..200] + "..." : json);
        }

        await Task.CompletedTask;
    }

    public void Dispose()
    {
        _cts.Cancel();
        _cts.Dispose();
        _webSocket.Dispose();
    }
}
