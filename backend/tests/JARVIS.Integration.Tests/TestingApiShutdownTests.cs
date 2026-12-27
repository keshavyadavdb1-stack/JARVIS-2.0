using System.Net;
using System.Net.Sockets;
using System.Net.Http.Json;
using JARVIS.Host;
using JARVIS.Contracts.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace JARVIS.Integration.Tests;

public sealed class TestingApiShutdownTests
{
    private const string Token = "testing-only-fixture-token-xxxxxxxxxxxxxxxx";
    private const string PrivateExceptionText = "synthetic-private-exception-detail";

    [Fact]
    public void HostRequiresExplicitOptInAndToken()
    {
        var defaults = new ConfigurationBuilder().Build();
        var optedIn = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["Testing:HttpApiEnabled"] = "true" }).Build();
        Assert.False(TestingApi.CanEnable(defaults, ["--testing"], Token));
        Assert.False(TestingApi.CanEnable(optedIn, [], Token));
        Assert.False(TestingApi.CanEnable(optedIn, ["--testing"], null));
        Assert.False(TestingApi.CanEnable(optedIn, ["--testing", "--setup"], Token));
        Assert.True(TestingApi.CanEnable(optedIn, ["--testing"], Token));
    }

    [Fact]
    public async Task StopAsync_ReleasesIdleHttpListener()
    {
        using var reservation = new TcpListener(IPAddress.Loopback, 0);
        reservation.Start();
        var port = ((IPEndPoint)reservation.LocalEndpoint).Port;
        reservation.Stop();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["Testing:HttpApiPort"] = port.ToString() }).Build();
        using var api = new TestingApi(new FailingTurn(), new TestSessions(), NullLogger<TestingApi>.Instance, configuration, Token);
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        await api.StartAsync(CancellationToken.None);
        var health = new Uri($"http://127.0.0.1:{port}/api/test/health");
        using var missingToken = await client.GetAsync(health);
        Assert.Equal(HttpStatusCode.Unauthorized, missingToken.StatusCode);
        client.DefaultRequestHeaders.Authorization = new("Bearer", "wrong");
        using var wrongToken = await client.GetAsync(health);
        Assert.Equal(HttpStatusCode.Unauthorized, wrongToken.StatusCode);
        client.DefaultRequestHeaders.Authorization = new("Bearer", Token);
        Assert.Contains("healthy", await client.GetStringAsync(health));

        await api.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

        await Assert.ThrowsAsync<HttpRequestException>(() => client.GetStringAsync(health));
    }

    [Fact]
    public async Task CommandFailureDoesNotExposeExceptionDetails()
    {
        using var reservation = new TcpListener(IPAddress.Loopback, 0);
        reservation.Start();
        var port = ((IPEndPoint)reservation.LocalEndpoint).Port;
        reservation.Stop();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["Testing:HttpApiPort"] = port.ToString() }).Build();
        using var api = new TestingApi(new FailingTurn(), new TestSessions(), NullLogger<TestingApi>.Instance, configuration, Token);
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        client.DefaultRequestHeaders.Authorization = new("Bearer", Token);
        await api.StartAsync(CancellationToken.None);
        try
        {
            using var response = await client.PostAsJsonAsync($"http://127.0.0.1:{port}/api/test/command",
                new { command = "synthetic fixture" });
            Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
            var body = await response.Content.ReadAsStringAsync();
            Assert.Contains("The test command could not be executed.", body);
            Assert.Contains("correlationId", body);
            Assert.DoesNotContain(PrivateExceptionText, body);
        }
        finally { await api.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30)); }
    }

    private sealed class FailingTurn : ITurnLifecycle
    {
        public IAsyncEnumerable<TurnStateUpdate> ExecuteTurnAsync(TurnInput input, TurnIngress ingress,
            CancellationToken cancellationToken = default) => throw new InvalidOperationException(PrivateExceptionText);
    }

    private sealed class TestSessions : ISessionManager
    {
        public Task<SessionHandle> CreateSessionAsync(InputModality modality, CancellationToken ct = default)
            => Task.FromResult(new SessionHandle(Guid.NewGuid(), modality, DateTimeOffset.UtcNow));
        public Task<SessionHandle> ResumeSessionAsync(Guid priorSessionId, CancellationToken ct = default)
            => throw new NotSupportedException();
        public Task CloseSessionAsync(Guid sessionId, SessionCloseReason reason, CancellationToken ct = default)
            => Task.CompletedTask;
        public SessionState? GetSessionState(Guid sessionId) => null;
    }
}
