using System.Collections.Concurrent;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Events;
using JARVIS.Contracts.Interfaces;
using Microsoft.Extensions.Logging;

namespace JARVIS.InteractionAndSession;

/// <summary>
/// IFC-IS-01 — ISessionManager
/// Create / resume / close conversation sessions.
/// Interface Spec §2.2.
///
/// INVARIANT: Exactly one Active session per session handle at any time.
/// INVARIANT: Resume of a non-existent/expired session → SessionNotFoundException, never a silent new session.
/// 
/// LOW-7: Session Archive Implementation
/// - Sessions older than 7 days are auto-archived
/// - Archived sessions remain queryable but cannot be resumed
/// - Sessions older than 30 days are permanently deleted
/// </summary>
internal sealed class SessionManager : ISessionManager
{
    private readonly ConcurrentDictionary<Guid, SessionRecord> _sessions = new();
    private readonly IEventBus _eventBus;
    private readonly ILogger<SessionManager> _logger;
    private readonly System.Threading.Timer _archivalTimer;

    // LOW-7: Archive policy configuration
    private static readonly TimeSpan SessionArchiveAge = TimeSpan.FromDays(7);  // Archive after 7 days
    private static readonly TimeSpan SessionExpiryAge = TimeSpan.FromDays(30);  // Delete after 30 days
    private static readonly TimeSpan ArchivalCheckInterval = TimeSpan.FromHours(1); // Check every hour

    public SessionManager(IEventBus eventBus, ILogger<SessionManager> logger)
    {
        _eventBus = eventBus;
        _logger   = logger;

        // LOW-7: Start periodic archival/expiry check
        _archivalTimer = new System.Threading.Timer(
            _ => ArchiveAndExpireOldSessions(),
            null,
            TimeSpan.FromMinutes(5),  // First check after 5 minutes
            ArchivalCheckInterval);    // Then every hour
    }

    public Task<SessionHandle> CreateSessionAsync(InputModality modality, CancellationToken ct = default)
    {
        var sessionId = Guid.NewGuid();
        var handle    = new SessionHandle(sessionId, modality, DateTimeOffset.UtcNow);
        _sessions[sessionId] = new SessionRecord(handle);

        _eventBus.Publish(new SessionOpened
        {
            CorrelationId = CorrelationId.New(),
            SessionId     = sessionId,
            Modality      = modality.ToString()
        });

        _logger.LogInformation("Session created: {SessionId} modality={Modality}", sessionId, modality);
        return Task.FromResult(handle);
    }

    public Task<SessionHandle> ResumeSessionAsync(Guid priorSessionId, CancellationToken ct = default)
    {
        if (!_sessions.TryGetValue(priorSessionId, out var record))
            throw new SessionNotFoundException(priorSessionId);

        // LOW-7: Cannot resume archived sessions
        if (record.IsArchived)
        {
            _logger.LogWarning("Cannot resume archived session: {SessionId}", priorSessionId);
            throw new SessionArchivedException(priorSessionId);
        }

        _logger.LogInformation("Session resumed: {SessionId}", priorSessionId);
        return Task.FromResult(record.Handle);
    }

    public Task CloseSessionAsync(Guid sessionId, SessionCloseReason reason, CancellationToken ct = default)
    {
        if (_sessions.TryRemove(sessionId, out var record))
        {
            var duration = DateTimeOffset.UtcNow - record.Handle.CreatedAt;
            _eventBus.Publish(new SessionClosed
            {
                CorrelationId = CorrelationId.New(),
                SessionId     = sessionId,
                CloseReason   = reason.ToString(),
                Duration      = duration
            });
            _logger.LogInformation("Session closed: {SessionId} reason={Reason}", sessionId, reason);
        }
        return Task.CompletedTask;
    }

    public SessionState? GetSessionState(Guid sessionId)
    {
        if (!_sessions.TryGetValue(sessionId, out var record)) return null;
        // LOW-7: Archived sessions are still queryable but marked as inactive
        return new SessionState(sessionId, !record.IsArchived, record.ActiveTurnCorrelationId);
    }

    internal void SetActiveTurn(Guid sessionId, CorrelationId? correlationId)
    {
        if (_sessions.TryGetValue(sessionId, out var record))
            record.ActiveTurnCorrelationId = correlationId;
    }

    // ── LOW-7: Session Archive & Expiry Implementation ───────────────────────

    /// <summary>
    /// Archives sessions older than 7 days, deletes sessions older than 30 days.
    /// Called every hour by the archival timer.
    /// </summary>
    private void ArchiveAndExpireOldSessions()
    {
        try
        {
            var now = DateTimeOffset.UtcNow;
            var archivedCount = 0;
            var expiredCount = 0;

            foreach (var kvp in _sessions)
            {
                var sessionId = kvp.Key;
                var record = kvp.Value;
                var age = now - record.Handle.CreatedAt;

                // Expire: Delete sessions older than 30 days
                if (age >= SessionExpiryAge)
                {
                    if (_sessions.TryRemove(sessionId, out _))
                    {
                        _logger.LogInformation(
                            "[SessionArchive] Expired session {SessionId} (age: {Days} days)",
                            sessionId, age.TotalDays);
                        expiredCount++;

                        _eventBus.Publish(new SessionExpired
                        {
                            CorrelationId = CorrelationId.New(),
                            SessionId = sessionId,
                            Age = age
                        });
                    }
                }
                // Archive: Mark sessions older than 7 days as archived
                else if (age >= SessionArchiveAge && !record.IsArchived)
                {
                    record.IsArchived = true;
                    _logger.LogInformation(
                        "[SessionArchive] Archived session {SessionId} (age: {Days} days)",
                        sessionId, age.TotalDays);
                    archivedCount++;

                    _eventBus.Publish(new SessionArchived
                    {
                        CorrelationId = CorrelationId.New(),
                        SessionId = sessionId,
                        Age = age
                    });
                }
            }

            if (archivedCount > 0 || expiredCount > 0)
            {
                _logger.LogInformation(
                    "[SessionArchive] Cleanup complete: {Archived} archived, {Expired} expired",
                    archivedCount, expiredCount);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[SessionArchive] Error during archival/expiry check");
        }
    }

    public void Dispose()
    {
        _archivalTimer?.Dispose();
    }
}

internal sealed class SessionRecord(SessionHandle handle)
{
    public SessionHandle Handle { get; } = handle;
    public CorrelationId? ActiveTurnCorrelationId { get; set; }
    public bool IsArchived { get; set; } // LOW-7: Track if session is archived
}

public sealed class SessionNotFoundException(Guid sessionId)
    : Exception($"Session '{sessionId}' does not exist or has expired.");

/// <summary>
/// LOW-7: Thrown when attempting to resume an archived session.
/// Archived sessions cannot be resumed, only queried.
/// </summary>
public sealed class SessionArchivedException(Guid sessionId)
    : Exception($"Session '{sessionId}' is archived and cannot be resumed. Create a new session instead.");
