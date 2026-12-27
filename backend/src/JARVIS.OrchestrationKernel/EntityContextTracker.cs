using System.Text.Json;
using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using Microsoft.Extensions.Logging;

namespace JARVIS.OrchestrationKernel;

/// <summary>
/// Extracts entity references from CapabilityResult.OutputPayload and pushes to EntityContextStack.
/// Implements IFC-ET-01 (IEntityContextTracker).
/// </summary>
internal sealed class EntityContextTracker : IEntityContextTracker, IEntityContextAging
{
    private readonly EntityContextStack _stack;
    private readonly ILogger<EntityContextTracker> _logger;
    
    public EntityContextTracker(EntityContextStack stack, ILogger<EntityContextTracker> logger)
    {
        _stack = stack;
        _logger = logger;
    }
    
    public Task TrackEntityAsync(
        Guid sessionId,
        CapabilityId capabilityId,
        object? outputPayload,
        CorrelationId correlationId,
        CancellationToken ct = default)
    {
        if (outputPayload is null)
            return Task.CompletedTask;

        if (capabilityId.Value == "CAP-FILE-010")              // RenameFile
        {
            TrackRenamedFile(sessionId, capabilityId, outputPayload, correlationId);
            return Task.CompletedTask;
        }

        if (capabilityId.Value == "CAP-SCHED-002")             // CancelSchedule
        {
            RemoveCancelledReminder(sessionId, outputPayload);
            return Task.CompletedTask;
        }
        
        // Extract entity based on capability type
        var entities = capabilityId.Value switch
        {
            "CAP-PROC-001" => ExtractApplication(sessionId, capabilityId, outputPayload, correlationId),  // LaunchApplication
            "CAP-FILE-009" => ExtractFile(sessionId, capabilityId, outputPayload, correlationId),          // CreateFile
            "CAP-FILE-005" => ExtractFolder(sessionId, capabilityId, outputPayload, correlationId),        // CreateFolder
            "CAP-BROW-001" => ExtractBrowser(sessionId, capabilityId, outputPayload, correlationId),       // NavigateBrowser
            "CAP-SCHED-001" => ExtractReminder(sessionId, capabilityId, outputPayload, correlationId),     // CreateReminder
            "CAP-SCHED-004" => ExtractReminder(sessionId, capabilityId, outputPayload, correlationId),     // GetReminder
            "CAP-SCHED-005" => ExtractReminder(sessionId, capabilityId, outputPayload, correlationId),     // ModifyReminder
            "CAP-SCHED-006" => ExtractReminder(sessionId, capabilityId, outputPayload, correlationId),     // SnoozeReminder
            _ => Array.Empty<EntityReference>()
        };
        
        foreach (var entity in entities)
        {
            _stack.Push(entity);
            _logger.LogDebug("[EntityTracker] Tracked {Type}: {Identifier} for session {SessionId}",
                entity.Type, entity.Identifier, sessionId);
        }
        
        return Task.CompletedTask;
    }
    
    public IReadOnlyList<EntityReference> Query(Guid sessionId, EntityType? typeFilter = null, int limit = 5)
    {
        return _stack.Query(sessionId, typeFilter, limit);
    }

    public IReadOnlyList<EntityReference> QueryIncludingStale(
        Guid sessionId, EntityType? typeFilter = null, int limit = 5)
    {
        return _stack.QueryIncludingStale(sessionId, typeFilter, limit);
    }
    
    public void ClearSession(Guid sessionId)
    {
        _stack.ClearSession(sessionId);
    }
    
    // ── Entity Extraction Methods ───────────────────────────────────────────

    /// <summary>
    /// A completed rename moves the tracked reference to the new path and drops the old one.
    /// Failed or denied renames never reach this tracker, so the previous path stays valid.
    /// </summary>
    private void TrackRenamedFile(
        Guid sessionId, CapabilityId capabilityId, object payload, CorrelationId correlationId)
    {
        var dict = PayloadToDictionary(payload);
        if (dict is null) return;

        var newPath = GetStringValue(dict, "newPath");
        if (string.IsNullOrWhiteSpace(newPath)) return;

        var oldPath = GetStringValue(dict, "oldPath");
        if (!string.IsNullOrWhiteSpace(oldPath) &&
            !string.Equals(oldPath, newPath, StringComparison.OrdinalIgnoreCase))
        {
            _stack.Remove(sessionId, EntityType.File, oldPath);
            _stack.Remove(sessionId, EntityType.Folder, oldPath);
        }

        var typeStr = GetStringValue(dict, "type");
        var isFolder = string.Equals(typeStr, "directory", StringComparison.OrdinalIgnoreCase)
            || string.Equals(typeStr, "folder", StringComparison.OrdinalIgnoreCase);
        _stack.Push(new EntityReference
        {
            SessionId = sessionId,
            Type = isFolder ? EntityType.Folder : EntityType.File,
            Identifier = newPath,
            CapabilityId = capabilityId,
            PrivacyTier = DerivePrivacyTierForPath(newPath),
            TrackedAt = DateTimeOffset.UtcNow,
            CorrelationId = correlationId
        });
    }

    private void RemoveCancelledReminder(Guid sessionId, object payload)
    {
        var dict = PayloadToDictionary(payload);
        if (dict is null) return;

        var scheduleId = GetStringValue(dict, "scheduleId") ?? GetStringValue(dict, "id");
        if (string.IsNullOrWhiteSpace(scheduleId) || !Guid.TryParse(scheduleId, out _)) return;

        _stack.Remove(sessionId, EntityType.Reminder, scheduleId);
        _logger.LogDebug("[EntityTracker] Removed cancelled reminder {Identifier} for session {SessionId}",
            scheduleId, sessionId);
    }
    
    /// <summary>
    /// DECISION 3 & 4: LaunchApplication tracks Application AND Window entities.
    /// Handles 'type' key polymorphism: folder/file/app.
    /// </summary>
    private IReadOnlyList<EntityReference> ExtractApplication(
        Guid sessionId, CapabilityId capabilityId, object payload, CorrelationId correlationId)
    {
        // LaunchApplicationHandler OutputPayload: { appIdentifier, target, pid?, type? }
        var dict = PayloadToDictionary(payload);
        if (dict is null) return Array.Empty<EntityReference>();
        
        var target = GetStringValue(dict, "target");
        if (string.IsNullOrWhiteSpace(target))
        {
            _logger.LogWarning("[EntityTracker] LaunchApplication missing 'target' in OutputPayload");
            return Array.Empty<EntityReference>();
        }
        
        // DECISION 3: Check 'type' key to distinguish folder/file/app
        var typeStr = GetStringValue(dict, "type");
        
        if (typeStr == "folder")
        {
            return [new EntityReference
            {
                SessionId = sessionId,
                Type = EntityType.Folder,
                Identifier = target,
                CapabilityId = capabilityId,
                PrivacyTier = DerivePrivacyTierForPath(target),
                TrackedAt = DateTimeOffset.UtcNow,
                CorrelationId = correlationId
            }];
        }
        
        if (typeStr == "file")
        {
            return [new EntityReference
            {
                SessionId = sessionId,
                Type = EntityType.File,
                Identifier = target,
                CapabilityId = capabilityId,
                PrivacyTier = DerivePrivacyTierForPath(target),
                TrackedAt = DateTimeOffset.UtcNow,
                CorrelationId = correlationId
            }];
        }
        
        // DECISION 4: For applications, track BOTH Application and Window entities
        return [
            new EntityReference
            {
                SessionId = sessionId,
                Type = EntityType.Application,
                Identifier = target,
                CapabilityId = capabilityId,
                PrivacyTier = DerivePrivacyTierForApplication(target),
                TrackedAt = DateTimeOffset.UtcNow,
                CorrelationId = correlationId
            },
            new EntityReference
            {
                SessionId = sessionId,
                Type = EntityType.Window,
                Identifier = target,
                CapabilityId = capabilityId,
                PrivacyTier = DerivePrivacyTierForApplication(target),
                TrackedAt = DateTimeOffset.UtcNow,
                CorrelationId = correlationId
            }
        ];
    }
    
    private IReadOnlyList<EntityReference> ExtractFile(
        Guid sessionId, CapabilityId capabilityId, object payload, CorrelationId correlationId)
    {
        // CreateFileHandler OutputPayload: { path, size?, overwritten? }
        var dict = PayloadToDictionary(payload);
        if (dict is null) return Array.Empty<EntityReference>();
        
        var path = GetStringValue(dict, "path");
        if (string.IsNullOrWhiteSpace(path))
            return Array.Empty<EntityReference>();
        
        return [new EntityReference
        {
            SessionId = sessionId,
            Type = EntityType.File,
            Identifier = path,
            CapabilityId = capabilityId,
            PrivacyTier = DerivePrivacyTierForPath(path),
            TrackedAt = DateTimeOffset.UtcNow,
            CorrelationId = correlationId
        }];
    }
    
    private IReadOnlyList<EntityReference> ExtractFolder(
        Guid sessionId, CapabilityId capabilityId, object payload, CorrelationId correlationId)
    {
        // CreateFolderHandler OutputPayload: { path }
        var dict = PayloadToDictionary(payload);
        if (dict is null) return Array.Empty<EntityReference>();
        
        var path = GetStringValue(dict, "path");
        if (string.IsNullOrWhiteSpace(path))
            return Array.Empty<EntityReference>();
        
        return [new EntityReference
        {
            SessionId = sessionId,
            Type = EntityType.Folder,
            Identifier = path,
            CapabilityId = capabilityId,
            PrivacyTier = DerivePrivacyTierForPath(path),
            TrackedAt = DateTimeOffset.UtcNow,
            CorrelationId = correlationId
        }];
    }
    
    private IReadOnlyList<EntityReference> ExtractBrowser(
        Guid sessionId, CapabilityId capabilityId, object payload, CorrelationId correlationId)
    {
        // NavigateBrowserHandler OutputPayload: { url, host, opened, chars, message }
        // (MEDIUM-2: documented all keys, only 'url' required for tracking)
        var dict = PayloadToDictionary(payload);
        if (dict is null) return Array.Empty<EntityReference>();
        
        var url = GetStringValue(dict, "url");
        if (string.IsNullOrWhiteSpace(url))
            return Array.Empty<EntityReference>();
        
        return [new EntityReference
        {
            SessionId = sessionId,
            Type = EntityType.Browser,
            Identifier = url,
            CapabilityId = capabilityId,
            PrivacyTier = PrivacyTier.Internal, // URLs are Internal by default
            TrackedAt = DateTimeOffset.UtcNow,
            CorrelationId = correlationId
        }];
    }
    
    /// <summary>
    /// Extracts reminder entity from scheduling capabilities.
    /// OutputPayload contains: { scheduleId, ... } or { id, ... } (GetReminder)
    /// </summary>
    private IReadOnlyList<EntityReference> ExtractReminder(
        Guid sessionId, CapabilityId capabilityId, object payload, CorrelationId correlationId)
    {
        var dict = PayloadToDictionary(payload);
        if (dict is null) return Array.Empty<EntityReference>();
        
        // Try scheduleId first (CreateReminder, CancelSchedule, SnoozeReminder, ModifyReminder)
        // Then try id (GetReminder)
        var scheduleIdStr = GetStringValue(dict, "scheduleId") ?? GetStringValue(dict, "id");
        if (string.IsNullOrWhiteSpace(scheduleIdStr))
            return Array.Empty<EntityReference>();
        
        if (!Guid.TryParse(scheduleIdStr, out var scheduleId))
            return Array.Empty<EntityReference>();
        
        return [new EntityReference
        {
            SessionId = sessionId,
            Type = EntityType.Reminder,
            Identifier = scheduleIdStr,
            CapabilityId = capabilityId,
            PrivacyTier = PrivacyTier.Internal, // Reminder IDs are internal references
            TrackedAt = DateTimeOffset.UtcNow,
            CorrelationId = correlationId
        }];
    }
    
    // ── Privacy Tier Derivation ──────────────────────────────────────────────
    
    /// <summary>
    /// MEDIUM-3 RESOLUTION: Path-based privacy tier derivation for applications.
    /// Applications in user profile directories → Sensitive.
    /// System directories → Internal.
    /// </summary>
    private PrivacyTier DerivePrivacyTierForApplication(string target)
    {
        var userProfileDir = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (target.StartsWith(userProfileDir, StringComparison.OrdinalIgnoreCase))
            return PrivacyTier.Sensitive;
        
        // System directories → Internal
        var windowsDir     = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var programFiles   = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        if (target.StartsWith(windowsDir, StringComparison.OrdinalIgnoreCase) ||
            target.StartsWith(programFiles, StringComparison.OrdinalIgnoreCase) ||
            (!string.IsNullOrEmpty(programFilesX86) &&
             target.StartsWith(programFilesX86, StringComparison.OrdinalIgnoreCase)))
            return PrivacyTier.Internal;
        
        // Default: Internal (most standard apps)
        return PrivacyTier.Internal;
    }
    
    private PrivacyTier DerivePrivacyTierForPath(string path)
    {
        // File/folder paths: align with ADR-015 path scoping
        var userProfileDir = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (path.StartsWith(userProfileDir, StringComparison.OrdinalIgnoreCase))
            return PrivacyTier.Sensitive;
        
        return PrivacyTier.Internal;
    }
    
    // ── Helper Methods ────────────────────────────────────────────────────────
    
    private Dictionary<string, object>? PayloadToDictionary(object payload)
    {
        // CapabilityResult.OutputPayload is object? (typically an anonymous type)
        // Convert to dictionary for key extraction.
        // NOTE: System.Text.Json deserializes to JsonElement values when target is Dictionary<string,object>.
        // Use GetStringValue() to safely extract string-typed keys.
        try
        {
            var json = JsonSerializer.Serialize(payload);
            return JsonSerializer.Deserialize<Dictionary<string, object>>(json);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[EntityTracker] Failed to deserialize OutputPayload");
            return null;
        }
    }
    
    /// <summary>
    /// Safely extracts a string value from a dictionary entry that may hold a <see cref="System.Text.Json.JsonElement"/>.
    /// System.Text.Json deserializes <c>Dictionary&lt;string, object&gt;</c> values as JsonElement at runtime.
    /// Calling .ToString() on a String-kind JsonElement works, but calling it on a Number-kind element would
    /// produce the numeric JSON form instead of null, so we call .GetString() explicitly for String elements.
    /// </summary>
    private static string? GetStringValue(Dictionary<string, object> dict, string key)
    {
        if (!dict.TryGetValue(key, out var raw) || raw is null)
            return null;

        if (raw is System.Text.Json.JsonElement je)
        {
            if (je.ValueKind == System.Text.Json.JsonValueKind.String)
                return je.GetString();
            // Non-string kind (Number, Boolean, etc.) — not a valid string payload value.
            return null;
        }

        // Fallback for non-JsonElement values (e.g., Dictionary<string,object> populated in tests)
        return raw.ToString();
    }
}
