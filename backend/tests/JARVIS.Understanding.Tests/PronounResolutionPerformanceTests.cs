using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using JARVIS.Understanding;
using Microsoft.Extensions.Logging.Abstractions;
using System.Diagnostics;

namespace JARVIS.Understanding.Tests;

/// <summary>
/// Performance tests for pronoun resolution overhead (NFR-1: ≤10ms p95).
/// </summary>
public sealed class PronounResolutionPerformanceTests
{
    [Fact]
    public void AC9_PronounResolution_P95Latency_Under10ms()
    {
        // Setup: 100 sessions, 5 entities each
        const int SessionCount = 100;
        const int EntitiesPerSession = 5;
        const int IterationCount = 1000;
        const double P95ThresholdMs = 10.0;

        var resolver = new PronounResolver(NullLogger<PronounResolver>.Instance);
        var tracker = new BulkEntityTracker(SessionCount, EntitiesPerSession);

        var sessions = tracker.Sessions;
        var latencies = new List<double>(IterationCount);

        // Warm up
        for (int i = 0; i < 50; i++)
        {
            var warmupSid = sessions[i % sessions.Length];
            resolver.TryResolve("close it", warmupSid, tracker);
        }

        // Measure 1000 Classify calls with pronoun-based input
        var rng = new Random(42);
        for (int i = 0; i < IterationCount; i++)
        {
            var sid = sessions[rng.Next(sessions.Length)];
            var sw = Stopwatch.StartNew();
            resolver.TryResolve("close it", sid, tracker);
            sw.Stop();
            latencies.Add(sw.Elapsed.TotalMilliseconds);
        }

        // Calculate p95
        latencies.Sort();
        var p95Index = (int)Math.Ceiling(IterationCount * 0.95) - 1;
        var p95Latency = latencies[p95Index];

        Assert.True(p95Latency <= P95ThresholdMs,
            $"P95 latency {p95Latency:F2}ms exceeds {P95ThresholdMs}ms threshold. " +
            $"Min={latencies[0]:F2}ms, Median={latencies[IterationCount / 2]:F2}ms, " +
            $"P99={latencies[(int)Math.Ceiling(IterationCount * 0.99) - 1]:F2}ms");
    }

    /// <summary>
    /// Pre-populated entity tracker for performance testing.
    /// 100 sessions × 5 entities each.
    /// </summary>
    private sealed class BulkEntityTracker : IEntityContextTracker
    {
        private readonly Dictionary<Guid, List<EntityReference>> _sessionEntities = new();

        public Guid[] Sessions { get; }

        public BulkEntityTracker(int sessionCount, int entitiesPerSession)
        {
            Sessions = new Guid[sessionCount];
            var apps = new[] { "notepad.exe", "chrome.exe", "calc.exe", "explorer.exe", "code.exe" };

            for (int s = 0; s < sessionCount; s++)
            {
                var sid = Guid.NewGuid();
                Sessions[s] = sid;
                _sessionEntities[sid] = [];

                for (int e = 0; e < entitiesPerSession; e++)
                {
                    _sessionEntities[sid].Add(new EntityReference
                    {
                        SessionId     = sid,
                        Type          = EntityType.Window,
                        Identifier    = apps[e % apps.Length],
                        CapabilityId  = CapabilityId.LaunchApplication,
                        PrivacyTier   = PrivacyTier.Internal,
                        TrackedAt     = DateTimeOffset.UtcNow,
                        CorrelationId = CorrelationId.New()
                    });
                }
            }
        }

        public Task TrackEntityAsync(
            Guid sessionId, CapabilityId capabilityId,
            object? outputPayload, CorrelationId correlationId,
            CancellationToken ct = default) => Task.CompletedTask;

        public IReadOnlyList<EntityReference> Query(
            Guid sessionId, EntityType? typeFilter = null, int limit = 5)
        {
            if (!_sessionEntities.TryGetValue(sessionId, out var entities))
                return Array.Empty<EntityReference>();

            return entities
                .Where(e => typeFilter is null || e.Type == typeFilter)
                .Take(limit)
                .ToList();
        }

        public void ClearSession(Guid sessionId) { }
    }
}
