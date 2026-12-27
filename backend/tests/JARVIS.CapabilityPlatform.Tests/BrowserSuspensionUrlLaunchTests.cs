using System.Net;
using System.Net.Sockets;
using System.Text;
using JARVIS.CapabilityPlatform.Browser;
using JARVIS.CapabilityPlatform.Handlers;
using JARVIS.Contracts.Capabilities;
using Microsoft.Extensions.Logging.Abstractions;

namespace JARVIS.CapabilityPlatform.Tests;

public sealed class BrowserSuspensionUrlLaunchTests
{
    [Fact]
    public async Task OrdinaryUrlLaunchAndFixtureFetch_WorkWithBridgeDisabled()
    {
        var availability = new BrowserBridgeCapabilityAvailability(false);
        Assert.True(availability.IsAvailable(CapabilityId.NavigateBrowser));
        Assert.True(availability.IsAvailable(CapabilityId.OpenUrl));

        const string body = "<html><body><h1>JARVIS_L7F4B_FIXTURE_OK</h1></body></html>";
        using var fixture = new LocalHttpFixture(body);
        var session = new BrowserSessionStore();
        Uri? launched = null;
        var handler = new NavigateBrowserHandler(session,
            NullLogger<NavigateBrowserHandler>.Instance,
            new HttpClient(),
            uri => { launched = uri; return true; });

        var result = await handler.ExecuteAsync(
            new NavigateBrowserArgs { Url = fixture.Url }, CancellationToken.None);

        Assert.Equal(CapabilityResultOutcome.Success, result.Outcome);
        Assert.Equal(fixture.Url, launched?.ToString());
        var page = await session.WaitForCurrentAsync(CancellationToken.None);
        Assert.NotNull(page);
        Assert.Contains("JARVIS_L7F4B_FIXTURE_OK", page!.TextContent);
        Assert.Equal(fixture.Url, page.Url.ToString());
    }

    private sealed class LocalHttpFixture : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly Task _serve;
        public string Url { get; }

        public LocalHttpFixture(string body)
        {
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            var port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            Url = $"http://127.0.0.1:{port}/fixture";
            _serve = ServeOnceAsync(body);
        }

        private async Task ServeOnceAsync(string body)
        {
            try
            {
                using var client = await _listener.AcceptTcpClientAsync();
                using var stream = client.GetStream();
                var buffer = new byte[2048];
                _ = await stream.ReadAsync(buffer);
                var payload = Encoding.UTF8.GetBytes(body);
                var head = Encoding.ASCII.GetBytes(
                    $"HTTP/1.1 200 OK\r\nContent-Type: text/html\r\nContent-Length: {payload.Length}\r\nConnection: close\r\n\r\n");
                await stream.WriteAsync(head);
                await stream.WriteAsync(payload);
                await stream.FlushAsync();
            }
            catch (Exception ex) when (ex is SocketException or IOException or ObjectDisposedException) { }
        }

        public void Dispose()
        {
            _listener.Stop();
            try { _serve.Wait(TimeSpan.FromSeconds(2)); } catch { }
        }
    }
}
