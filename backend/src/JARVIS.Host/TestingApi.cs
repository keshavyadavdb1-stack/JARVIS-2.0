using System.Net;
using System.Security.Cryptography;
using Microsoft.Extensions.Configuration;
using System.Text;
using System.Text.Json;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace JARVIS.Host;

/// <summary>
/// HTTP API for automated testing.
/// Provides programmatic command injection for test automation.
/// 
/// Endpoints:
///   POST /api/test/command - Execute a text command
///   GET  /api/test/health  - Health check
/// 
/// Requires an authorization header with the isolated development host's bearer token.
/// Port is configurable via appsettings.json: Testing:HttpApiPort (default 5000)
/// </summary>
public sealed class TestingApi : IHostedService, IDisposable
{
    private readonly ITurnLifecycle _turns;
    private readonly ISessionManager _sessions;
    private readonly ILogger<TestingApi> _logger;
    private readonly int _port;
    private readonly byte[] _tokenHash;
    private HttpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _listenerTask;
    private Guid _testSessionId;

    public TestingApi(
        ITurnLifecycle turns,
        ISessionManager sessions,
        ILogger<TestingApi> logger,
        IConfiguration configuration,
        string token)
    {
        _turns = turns;
        _sessions = sessions;
        _logger = logger;
        if (string.IsNullOrWhiteSpace(token) || token.Length < 32)
            throw new ArgumentException("A development Testing API token of at least 32 characters is required.", nameof(token));
        _tokenHash = SHA256.HashData(Encoding.UTF8.GetBytes(token));
        
        // NEXT-2 FIX: Read port from configuration instead of hardcoding
        // Try to read from config, default to 5000 if not found or invalid
        if (!int.TryParse(configuration["Testing:HttpApiPort"], out _port) || _port <= 0)
        {
            _port = 5000;
        }
    }

    internal static bool CanEnable(IConfiguration configuration, string[] args, string? token)
    {
#if JARVIS_PRODUCTION_PACKAGE
        return false;
#else
        return args.Contains("--testing", StringComparer.OrdinalIgnoreCase)
            && !args.Contains("--setup", StringComparer.OrdinalIgnoreCase)
            && configuration.GetValue<bool>("Testing:HttpApiEnabled")
            && !string.IsNullOrWhiteSpace(token) && token.Length >= 32;
#endif
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("[TestingApi] Starting on port {Port}...", _port);
        
        try
        {
            // Create a test session
            _logger.LogDebug("[TestingApi] Creating test session...");
            var sessionHandle = await _sessions.CreateSessionAsync(InputModality.Text);
            _testSessionId = sessionHandle.SessionId;
            _logger.LogDebug("[TestingApi] Test session created: {SessionId}", _testSessionId);

            _listener = new HttpListener();
            var prefix = $"http://127.0.0.1:{_port}/api/test/";
            _logger.LogDebug("[TestingApi] Adding prefix: {Prefix}", prefix);
            _listener.Prefixes.Add(prefix);
            
            _logger.LogDebug("[TestingApi] Starting HttpListener...");
            _listener.Start();

            _logger.LogInformation("[TestingApi] ✅ STARTED on {Prefix} (Session: {SessionId})", prefix, _testSessionId);
            _logger.LogWarning("[TestingApi] Authenticated local development endpoint active");

            _cts = new CancellationTokenSource();
            _listenerTask = Task.Run(() => ListenAsync(_cts.Token), cancellationToken);
            _logger.LogDebug("[TestingApi] Listener task started");
        }
        catch (HttpListenerException ex) when (ex.ErrorCode == 5)
        {
            _logger.LogError("[TestingApi] ❌ Access Denied (Error Code 5) - Run as Administrator or use netsh to reserve URL: netsh http add urlacl url=http://+:{Port}/api/test/ user=Everyone", _port);
            _logger.LogError("[TestingApi] Exception details: {Message}", ex.Message);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[TestingApi] ❌ Failed to start on port {Port}", _port);
            _logger.LogError("[TestingApi] Exception type: {Type}", ex.GetType().FullName);
            if (ex.InnerException != null)
            {
                _logger.LogError("[TestingApi] Inner exception: {InnerMessage}", ex.InnerException.Message);
            }
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("[TestingApi] Stopping...");

        _cts?.Cancel();

        // Closing the listener releases a pending GetContextAsync.
        _listener?.Close();

        if (_listenerTask != null)
            await _listenerTask.ConfigureAwait(false);

        _logger.LogInformation("[TestingApi] Stopped");
    }

    private async Task ListenAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _listener != null && _listener.IsListening)
        {
            try
            {
                var context = await _listener.GetContextAsync().ConfigureAwait(false);
                _ = Task.Run(() => HandleRequestAsync(context, ct), ct); // Handle concurrently
            }
            catch (Exception ex) when (ct.IsCancellationRequested && ex is HttpListenerException or ObjectDisposedException)
            {
                break; // Expected when stopping
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[TestingApi] Listener error");
            }
        }
    }

    private async Task HandleRequestAsync(HttpListenerContext context, CancellationToken ct)
    {
        var request = context.Request;
        var response = context.Response;


        try
        {
            // Handle CORS preflight
            if (request.HttpMethod == "OPTIONS")
            {
                response.StatusCode = 204;
                response.Close();
                return;
            }

            const string bearer = "Bearer ";
            var authorization = request.Headers["Authorization"];
            if (authorization is null || !authorization.StartsWith(bearer, StringComparison.OrdinalIgnoreCase) ||
                !CryptographicOperations.FixedTimeEquals(_tokenHash,
                    SHA256.HashData(Encoding.UTF8.GetBytes(authorization[bearer.Length..]))))
            {
                await SendJsonResponseAsync(response, 401, new { error = "Unauthorized" });
                return;
            }

            var path = request.Url?.AbsolutePath ?? "";

            if (path == "/api/test/health" && request.HttpMethod == "GET")
            {
                await HandleHealthAsync(response, ct);
            }
            else if (path == "/api/test/command" && request.HttpMethod == "POST")
            {
                await HandleCommandAsync(request, response, ct);
            }
            else
            {
                await SendJsonResponseAsync(response, 404, new
                {
                    error = "Not Found",
                    message = $"Unknown endpoint: {request.HttpMethod} {path}",
                    availableEndpoints = new[]
                    {
                        "GET  /api/test/health",
                        "POST /api/test/command"
                    }
                });
            }
        }
        catch (Exception ex)
        {
            _logger.LogError("[TestingApi] Request handling error ({ExceptionType})", ex.GetType().Name);
            await SendJsonResponseAsync(response, 500, new
            {
                error = "Internal Server Error",
                message = "The test request failed."
            });
        }
    }

    private async Task HandleHealthAsync(HttpListenerResponse response, CancellationToken ct)
    {
        await SendJsonResponseAsync(response, 200, new
        {
            status = "healthy",
            service = "JARVIS Testing API",
            version = "1.0.0",
            sessionId = _testSessionId.ToString(),
            timestamp = DateTimeOffset.UtcNow
        });
    }

    private async Task HandleCommandAsync(HttpListenerRequest request, HttpListenerResponse response, CancellationToken ct)
    {
        string commandText;

        // Read request body
        using (var reader = new StreamReader(request.InputStream, request.ContentEncoding))
        {
            var body = await reader.ReadToEndAsync();
            
            try
            {
                var json = JsonDocument.Parse(body);
                if (!json.RootElement.TryGetProperty("command", out var commandProp) || 
                    commandProp.ValueKind != JsonValueKind.String)
                {
                    await SendJsonResponseAsync(response, 400, new
                    {
                        error = "Bad Request",
                        message = "Missing 'command' field in JSON body",
                        example = new { command = "show desktop" }
                    });
                    return;
                }

                commandText = commandProp.GetString() ?? "";
            }
            catch (JsonException)
            {
                await SendJsonResponseAsync(response, 400, new
                {
                    error = "Bad Request",
                    message = "Invalid JSON"
                });
                return;
            }
        }

        if (string.IsNullOrWhiteSpace(commandText))
        {
            await SendJsonResponseAsync(response, 400, new
            {
                error = "Bad Request",
                message = "Command cannot be empty"
            });
            return;
        }

        _logger.LogInformation("[TestingApi] Executing command: '{Command}'", commandText);

        // Execute command through TurnOrchestrator
        var correlationId = CorrelationId.New();
        var input = new TurnInput
        {
            SessionId = _testSessionId,
            CorrelationId = correlationId,
            Text = commandText,
            Modality = InputModality.Text,
            SubmittedAt = DateTimeOffset.UtcNow
        };

        var responseText = new StringBuilder();
        var statusMessages = new List<string>();
        TurnOutcome? finalOutcome = null;

        try
        {
            using var commandCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            commandCts.CancelAfter(TimeSpan.FromSeconds(30));
            
            await foreach (var update in _turns.ExecuteTurnAsync(input, TurnIngress.Programmatic, commandCts.Token))
            {
                if (update.StatusMessage is not null)
                {
                    statusMessages.Add(update.StatusMessage);
                }

                if (update.AssistantTextFragment is not null)
                {
                    responseText.Append(update.AssistantTextFragment);
                }

                if (update.FinalOutcome is not null)
                {
                    finalOutcome = update.FinalOutcome;
                    
                    // Fallback if no fragments
                    if (responseText.Length == 0 && !string.IsNullOrWhiteSpace(finalOutcome.AssistantText))
                    {
                        responseText.Append(finalOutcome.AssistantText);
                    }
                    break;
                }
            }

            var resultText = TurnOutcome.ResolveResponseText(responseText.ToString(), finalOutcome);

            var isSuccess = finalOutcome?.Kind == TurnOutcomeKind.Success;
            var isPartialSuccess = finalOutcome?.Kind == TurnOutcomeKind.PartialSuccess;
            var isCancelled = finalOutcome?.Kind == TurnOutcomeKind.Cancelled;
            var isDenied = finalOutcome?.Kind == TurnOutcomeKind.Denied;
            
            // HTTP status mapping:
            // - Success → 200 OK
            // - PartialSuccess → 206 Partial Content (some steps succeeded, some failed)
            // - Denied → 403 Forbidden
            // - Cancelled → 408 Request Timeout (or 499 Client Closed Request)
            // - Failed → 500 Internal Server Error
            int statusCode = isSuccess ? 200
                : isPartialSuccess ? 206
                : isDenied ? 403
                : finalOutcome?.Kind == TurnOutcomeKind.Clarify ? 422
                : finalOutcome?.Kind == TurnOutcomeKind.Unsupported ? 501
                : finalOutcome?.Kind == TurnOutcomeKind.Indeterminate ? 409
                : isCancelled ? 408
                : 500;

            await SendJsonResponseAsync(response, statusCode, new
            {
                success = isSuccess,
                partialSuccess = isPartialSuccess,
                command = commandText,
                response = resultText,
                sessionId = _testSessionId.ToString(),
                correlationId = correlationId.Value,
                statusMessages = statusMessages.ToArray(),
                outcome = finalOutcome != null ? new
                {
                    kind = finalOutcome.Kind.ToString(),
                    completion = finalOutcome.Completion.ToString(),
                    segments = finalOutcome.Segments?.Select(segment => new
                    {
                        index = segment.Index,
                        intent = segment.IntentName,
                        status = segment.Status.ToString(),
                        message = segment.Message
                    })
                } : null,
                timestamp = DateTimeOffset.UtcNow
            });

            _logger.LogInformation("[TestingApi] Command completed: '{Command}' -> '{Response}'", 
                commandText, resultText.Length > 50 ? resultText.Substring(0, 50) + "..." : resultText);
        }
        catch (OperationCanceledException)
        {
            await SendJsonResponseAsync(response, 408, new
            {
                success = false,
                error = "Timeout",
                message = "Command execution timed out after 30 seconds",
                command = commandText
            });
        }
        catch (Exception ex)
        {
            _logger.LogError("[TestingApi] Command execution failed ({ExceptionType}); correlation={CorrelationId}",
                ex.GetType().Name, correlationId.Value);
            
            await SendJsonResponseAsync(response, 500, new
            {
                success = false,
                error = "Execution Error",
                message = "The test command could not be executed.",
                correlationId = correlationId.Value
            });
        }
    }

    private async Task SendJsonResponseAsync(HttpListenerResponse response, int statusCode, object data)
    {
        response.StatusCode = statusCode;
        response.ContentType = "application/json";

        var json = JsonSerializer.Serialize(data, new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        });

        var buffer = Encoding.UTF8.GetBytes(json);
        response.ContentLength64 = buffer.Length;

        await response.OutputStream.WriteAsync(buffer, 0, buffer.Length);
        response.Close();
    }

    public void Dispose()
    {
        _cts?.Dispose();
        _listener?.Close();
    }
}
