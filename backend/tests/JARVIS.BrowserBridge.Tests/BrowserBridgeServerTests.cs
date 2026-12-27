using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using JARVIS.BrowserBridge;
using JARVIS.Contracts.Interfaces;
using Microsoft.Extensions.Logging;
using JARVIS.BrowserBridge.Protocol;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace JARVIS.BrowserBridge.Tests;

/// <summary>
/// PHASE 3: Tests for browser bridge WebSocket server.
/// </summary>
public class BrowserBridgeServerTests
{
    private const string ExtensionOrigin = "chrome-extension://aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string OtherExtension = "chrome-extension://bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

    private static Task PairSocketAsync(ClientWebSocket socket, BrowserBridgeServer server, CancellationToken ct,
        string origin = ExtensionOrigin)
    {
        socket.Options.SetRequestHeader("Origin", origin);
        socket.Options.AddSubProtocol("jarvis-bridge-v1");
        socket.Options.AddSubProtocol($"jarvis-token.{server.AuthToken}");
        return socket.ConnectAsync(new Uri($"ws://localhost:{server.Port}/"), ct);
    }

    [Fact]
    public async Task PairingRequiresSubprotocolTokenAndPinsAnAuthenticatedExtensionOrigin()
    {
        using var server = new BrowserBridgeServer(NullLogger<BrowserBridgeServer>.Instance,
            NullLoggerFactory.Instance, port: 18770);
        await server.StartAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct = deadline.Token;

        await RejectAsync(null, server.AuthToken);
        await RejectAsync("https://example.test", server.AuthToken);
        await RejectAsync(ExtensionOrigin + "/path", server.AuthToken);
        await RejectAsync(OtherExtension, "synthetic-invalid-token");
        await RejectAsync(ExtensionOrigin, null, $"?token={server.AuthToken}");
        Assert.Empty(server.GetActiveSessions());

        using var first = new ClientWebSocket();
        await PairSocketAsync(first, server, ct);
        Assert.Equal("jarvis-bridge-v1", first.SubProtocol);
        await HelloAsync(first);
        await RejectAsync(OtherExtension, server.AuthToken);
        first.Abort();

        using var reconnected = new ClientWebSocket();
        await PairSocketAsync(reconnected, server, ct);
        await HelloAsync(reconnected);
        reconnected.Abort();
        await Task.WhenAll(server.StopAsync(), server.StopAsync()).WaitAsync(ct);
        Assert.Empty(server.GetActiveSessions());

        async Task RejectAsync(string? origin, string? token, string query = "")
        {
            using var denied = new ClientWebSocket();
            if (origin is not null) denied.Options.SetRequestHeader("Origin", origin);
            denied.Options.AddSubProtocol("jarvis-bridge-v1");
            if (token is not null) denied.Options.AddSubProtocol($"jarvis-token.{token}");
            await Assert.ThrowsAsync<WebSocketException>(() =>
                denied.ConnectAsync(new Uri($"ws://localhost:{server.Port}/{query}"), ct));
        }

        async Task HelloAsync(ClientWebSocket socket)
        {
            var hello = Encoding.UTF8.GetBytes("""{"browserName":"Fixture","browserVersion":"1","extensionVersion":"1","sessionId":"fixture"}""");
            await socket.SendAsync(new ArraySegment<byte>(hello), WebSocketMessageType.Text, true, ct);
            var buffer = new byte[4096];
            var received = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), ct);
            using var ack = JsonDocument.Parse(buffer.AsMemory(0, received.Count));
            Assert.Equal("ack", ack.RootElement.GetProperty("type").GetString());
        }
    }

    [Fact]
    public async Task StopRacingBrowserDisconnectReleasesOwnedSessions()
    {
        using var server = new BrowserBridgeServer(NullLogger<BrowserBridgeServer>.Instance,
            NullLoggerFactory.Instance, port: 18769);
        await server.StartAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        using var socket = new ClientWebSocket();
        var ct = deadline.Token;
        await PairSocketAsync(socket, server, ct);
        var hello = Encoding.UTF8.GetBytes("""{"browserName":"Fixture","browserVersion":"1","extensionVersion":"1","sessionId":"fixture"}""");
        await socket.SendAsync(new ArraySegment<byte>(hello), WebSocketMessageType.Text, true, ct);
        await socket.ReceiveAsync(new ArraySegment<byte>(new byte[4096]), ct);
        Assert.Single(server.GetActiveSessions());

        var disconnect = Task.Run(socket.Abort, ct);
        var stop = server.StopAsync();
        await Task.WhenAll(disconnect, stop, server.StopAsync()).WaitAsync(ct);
        Assert.False(server.IsRunning);
        Assert.Empty(server.GetActiveSessions());
    }

    [Fact]
    public async Task OccupiedPrefix_FailedStartCanBeDisposedWithoutStoppingTheActiveServer()
    {
        using var active = new BrowserBridgeServer(NullLogger<BrowserBridgeServer>.Instance, NullLoggerFactory.Instance, port: 18766);
        using var duplicate = new BrowserBridgeServer(NullLogger<BrowserBridgeServer>.Instance, NullLoggerFactory.Instance, port: 18766);
        await active.StartAsync();

        await Assert.ThrowsAsync<System.Net.HttpListenerException>(() => duplicate.StartAsync());
        duplicate.Dispose();

        Assert.True(active.IsRunning);
        Assert.False(duplicate.IsRunning);
    }

    [Fact]
    public void Constructor_CreatesServer()
    {
        // Arrange & Act
        using var server = new BrowserBridgeServer(
            NullLogger<BrowserBridgeServer>.Instance,
            NullLoggerFactory.Instance,
            port: 0); // Port 0 = random available port

        // Assert
        Assert.NotNull(server);
        Assert.False(server.IsRunning);
        Assert.NotNull(server.AuthToken);
        Assert.NotEmpty(server.AuthToken);
    }

    [Fact]
    public void AuthToken_IsSecure()
    {
        // Arrange
        using var server = new BrowserBridgeServer(
            NullLogger<BrowserBridgeServer>.Instance,
            NullLoggerFactory.Instance);

        // Act
        var token = server.AuthToken;

        // Assert - Token should be at least 32 characters (base64 of 32 bytes)
        Assert.True(token.Length >= 32);
        
        // Should not contain problematic characters
        Assert.DoesNotContain("+", token);
        Assert.DoesNotContain("/", token);
        Assert.DoesNotContain("=", token);
    }

    [Fact]
    public void GetActiveSessions_InitiallyEmpty()
    {
        // Arrange
        using var server = new BrowserBridgeServer(
            NullLogger<BrowserBridgeServer>.Instance,
            NullLoggerFactory.Instance);

        // Act
        var sessions = server.GetActiveSessions();

        // Assert
        Assert.Empty(sessions);
    }

    [Fact]
    public void GetSession_NonExistent_ReturnsNull()
    {
        // Arrange
        using var server = new BrowserBridgeServer(
            NullLogger<BrowserBridgeServer>.Instance,
            NullLoggerFactory.Instance);

        // Act
        var session = server.GetSession("non-existent-session");

        // Assert
        Assert.Null(session);
    }

    [Fact]
    public async Task SilentBrowser_IsDropped_WhileOneThatSendsKeepalivesStays()   // V7
    {
        using var server = new BrowserBridgeServer(NullLogger<BrowserBridgeServer>.Instance,
            NullLoggerFactory.Instance, port: 18768) { SilenceLimit = TimeSpan.FromSeconds(3) };
        await server.StartAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var socket = new ClientWebSocket();
        await PairSocketAsync(socket, server, deadline.Token);
        await SendAsync("{\"browserName\":\"Fixture\",\"browserVersion\":\"1\",\"extensionVersion\":\"1\",\"sessionId\":\"fixture\"}");
        await socket.ReceiveAsync(new ArraySegment<byte>(new byte[4096]), deadline.Token);   // ack

        for (var i = 0; i < 12; i++)   // 6 s, twice the limit
        {
            await SendAsync("keepalive");
            await Task.Delay(500, deadline.Token);
        }
        var session = Assert.Single(server.GetActiveSessions());

        // The socket stays open on this side, as when the browser process hangs.
        var waiting = session.SendCommandAsync(new FillFormCommand
        {
            Id = "1", Method = "fillForm", ExpectedUrl = "https://example.test/", Fields = new(), TimeoutMs = 25000
        }, deadline.Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => waiting);
        while (server.GetActiveSessions().Count > 0) await Task.Delay(50, deadline.Token);

        Task SendAsync(string text) =>
            socket.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, deadline.Token);
    }

    [Fact]
    public async Task FillTargetsTheExpectedUrlAndRequiresANonceBoundVerificationCount()
    {
        using var server = new BrowserBridgeServer(NullLogger<BrowserBridgeServer>.Instance,
            NullLoggerFactory.Instance, port: 18767);
        await server.StartAsync();
        using var socket = new ClientWebSocket();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = deadline.Token;
        await PairSocketAsync(socket, server, ct);
        try
        {
            await SendAsync(new { browserName = "Fixture", browserVersion = "1", extensionVersion = "1", sessionId = "fixture" });
            using var ack = await ReceiveAsync();
            Assert.Equal("ack", ack.RootElement.GetProperty("type").GetString());

            var page = new Uri("https://example.test/form");
            var fill = server.FillVisibleFieldsAsync(page, new() { ["label"] = "fixture" }, ct);
            using var request = await ReceiveAsync();
            Assert.Equal("fillForm", request.RootElement.GetProperty("method").GetString());
            Assert.Equal(page.AbsoluteUri, request.RootElement.GetProperty("expectedUrl").GetString());
            Assert.False(request.RootElement.TryGetProperty("submit", out _));
            await socket.SendAsync(Encoding.UTF8.GetBytes("keepalive"), WebSocketMessageType.Text, true, ct);
            Assert.False(fill.IsCompleted);
            await SendAsync(new
            {
                id = request.RootElement.GetProperty("id").GetString(),
                nonce = request.RootElement.GetProperty("nonce").GetString(),
                success = true,
                result = new { verifiedCount = 1 }
            });
            Assert.Equal(new(true), await fill);

            Assert.Equal(new(BrowserFormOutcome.Answered, HttpStatus: 200),
                await SubmitAsync(true, new { navigated = true, url = "https://example.test/done", title = "Thanks", status = 200 }, null));
            Assert.Equal(new(BrowserFormOutcome.Unknown), await SubmitAsync(true, new { navigated = false }, null));
            Assert.Equal(new(BrowserFormOutcome.NotSent, "The browser refused to submit the form. Check the active page."),
                await SubmitAsync(false, null, "Fixture webpage text that must not reach a capability."));

            Assert.Equal(new BrowserPageText("Rendered text"), await ReadPageAsync(true, new { text = "Rendered text", truncated = false }, null));
            Assert.Equal(new BrowserPageText("12345678", true), await ReadPageAsync(true, new { text = "1234567890" }, null));
            foreach (var refused in new[] { await ReadPageAsync(true, new { }, null), await ReadPageAsync(false, null, "Fixture webpage text") })
            {
                Assert.Null(refused!.Text);
                Assert.DoesNotContain("Fixture", refused.Error);
            }

            async Task<BrowserPageText?> ReadPageAsync(bool success, object? result, string? error)
            {
                var reading = server.ReadPageAsync(page, 8 + (result?.ToString()?.Contains("Rendered") == true ? 100 : 0), ct);
                using var command = await ReceiveAsync();
                Assert.Equal("readPage", command.RootElement.GetProperty("method").GetString());
                Assert.Equal(page.AbsoluteUri, command.RootElement.GetProperty("expectedUrl").GetString());
                await SendAsync(new
                {
                    id = command.RootElement.GetProperty("id").GetString(),
                    nonce = command.RootElement.GetProperty("nonce").GetString(),
                    success, result, error
                });
                return await reading;
            }

            async Task<BrowserFormSubmission?> SubmitAsync(bool success, object? result, string? error)
            {
                var submit = server.SubmitFormAsync(page, new() { ["label"] = "fixture" }, null, ct);
                using var command = await ReceiveAsync();
                Assert.Equal("submitForm", command.RootElement.GetProperty("method").GetString());
                Assert.Equal(page.AbsoluteUri, command.RootElement.GetProperty("expectedUrl").GetString());
                await SendAsync(new
                {
                    id = command.RootElement.GetProperty("id").GetString(),
                    nonce = command.RootElement.GetProperty("nonce").GetString(),
                    success, result, error
                });
                return await submit;
            }
        }
        finally
        {
            socket.Abort();
        }

        async Task SendAsync(object payload) =>
            await socket.SendAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload)),
                WebSocketMessageType.Text, true, ct);

        async Task<JsonDocument> ReceiveAsync()
        {
            var buffer = new byte[4096];
            var read = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), ct);
            Assert.True(read.EndOfMessage);
            return JsonDocument.Parse(buffer.AsMemory(0, read.Count));
        }
    }

}

/// <summary>
/// Tests for browser command/response protocol.
/// </summary>
public class BrowserProtocolTests
{
    [Fact]
    public void NavigateCommand_SerializesCorrectly()
    {
        // Arrange
        var command = new NavigateCommand
        {
            Id = "cmd_123",
            Method = "navigate",
            Url = "https://example.com",
            WaitUntil = "load"
        };

        // Act
        var json = System.Text.Json.JsonSerializer.Serialize<BrowserCommand>(command);

        // Assert
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        var method = Assert.Single(doc.RootElement.EnumerateObject(), property => property.Name == "method");
        Assert.Equal("navigate", method.Value.GetString());
        Assert.Contains("example.com", json);
        Assert.Contains("cmd_123", json);
    }

    [Fact]
    public void ClickCommand_HasCorrectDefaults()
    {
        // Arrange & Act
        var command = new ClickCommand
        {
            Id = "cmd_456",
            Method = "click",
            Selector = ".login-button"
        };

        // Assert
        Assert.Equal("cmd_456", command.Id);
        Assert.Equal("click", command.Method);
        Assert.Equal(".login-button", command.Selector);
        Assert.True(command.WaitForSelector); // Default is true
        Assert.Equal("left", command.Button); // Default is "left"
    }

    [Fact]
    public void ExtractDataCommand_MultipleSelectorsSupported()
    {
        // Arrange & Act
        var command = new ExtractDataCommand
        {
            Id = "cmd_789",
            Method = "extractData",
            Selectors = new Dictionary<string, string>
            {
                ["title"] = "h1",
                ["price"] = ".price",
                ["description"] = "p.description"
            },
            ExtractAs = "text",
            Multiple = false
        };

        // Assert
        Assert.Equal(3, command.Selectors.Count);
        Assert.Equal("text", command.ExtractAs);
        Assert.False(command.Multiple);
    }

    [Fact]
    public void BrowserResponse_Success()
    {
        // Arrange & Act
        var response = new BrowserResponse
        {
            Id = "cmd_123",
            Success = true,
            Result = new { data = "test result" },
            ExecutionTimeMs = 250
        };

        // Assert
        Assert.True(response.Success);
        Assert.Null(response.Error);
        Assert.NotNull(response.Result);
        Assert.Equal(250, response.ExecutionTimeMs);
    }

    [Fact]
    public void BrowserResponse_Failure()
    {
        // Arrange & Act
        var response = new BrowserResponse
        {
            Id = "cmd_456",
            Success = false,
            Result = null,
            Error = "Element not found: .missing-selector",
            ExecutionTimeMs = 100
        };

        // Assert
        Assert.False(response.Success);
        Assert.NotNull(response.Error);
        Assert.Contains("not found", response.Error);
        Assert.Null(response.Result);
    }
}

/// <summary>
/// RISK-006 fix validation — verifies the full auth token is not emitted at any log level during startup.
/// </summary>
public sealed class BrowserBridgeTokenLoggingTests
{
    [Fact]
    public async Task StartAsync_DoesNotLogFullAuthToken()
    {
        // Arrange: use a capturing logger that records every log message
        var capturingLogger = new CapturingLogger<BrowserBridgeServer>();

        using var server = new BrowserBridgeServer(
            capturingLogger,
            NullLoggerFactory.Instance,
            port: 18765);  // High ephemeral port unlikely to be in use

        var token = server.AuthToken;
        Assert.NotEmpty(token);

        // Act
        try
        {
            await server.StartAsync(CancellationToken.None);
        }
        finally
        {
            await server.StopAsync();
        }

        // Assert: none of the logged messages contain the full auth token
        var allMessages = capturingLogger.Messages;
        foreach (var message in allMessages)
        {
            Assert.DoesNotContain(token, message,
                StringComparison.Ordinal);
        }
    }
}

/// <summary>
/// Minimal ILogger implementation that captures formatted log messages.
/// Used to verify no sensitive values are logged.
/// </summary>
internal sealed class CapturingLogger<T> : ILogger<T>
{
    private readonly List<string> _messages = new();
    public IReadOnlyList<string> Messages => _messages;

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(
        LogLevel logLevel,
        EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        _messages.Add(formatter(state, exception));
    }
}
