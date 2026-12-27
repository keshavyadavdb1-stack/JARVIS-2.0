using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace JARVIS.AIGateway.Vision;

/// <summary>
/// Manages vision API quota tracking with automatic daily reset.
/// Tracks usage, detects quota exhaustion, and resets at midnight.
/// </summary>
public sealed class VisionQuotaManager
{
    private readonly string _quotaFilePath;
    private readonly ILogger<VisionQuotaManager> _logger;
    private readonly int _dailyLimit;
    private QuotaState _currentState;
    private readonly object _lock = new();

    public VisionQuotaManager(
        string dataDirectory,
        int dailyLimit,
        ILogger<VisionQuotaManager> logger)
    {
        _dailyLimit = dailyLimit;
        _logger = logger;
        
        var quotaDir = Path.Combine(dataDirectory, "vision_quota");
        Directory.CreateDirectory(quotaDir);
        _quotaFilePath = Path.Combine(quotaDir, "quota_state.json");

        _currentState = LoadQuotaState();
        CheckAndResetIfNewDay();
    }

    /// <summary>
    /// Check if cloud vision is available (under quota)
    /// </summary>
    public bool IsCloudVisionAvailable()
    {
        lock (_lock)
        {
            CheckAndResetIfNewDay();
            return _currentState.UsedToday < _dailyLimit;
        }
    }

    /// <summary>
    /// Record successful cloud vision usage
    /// </summary>
    public void RecordCloudUsage()
    {
        lock (_lock)
        {
            CheckAndResetIfNewDay();
            _currentState.UsedToday++;
            _currentState.TotalUsed++;
            _currentState.LastUsed = DateTime.UtcNow;
            SaveQuotaState();

            var remaining = _dailyLimit - _currentState.UsedToday;
            _logger.LogInformation(
                "Cloud vision used: {Used}/{Limit} today, {Remaining} remaining",
                _currentState.UsedToday, _dailyLimit, remaining);

            if (remaining <= 10 && remaining > 0)
            {
                _logger.LogWarning(
                    "⚠️ Cloud vision quota running low: {Remaining} requests remaining today",
                    remaining);
            }
            else if (remaining == 0)
            {
                _logger.LogWarning(
                    "❌ Cloud vision quota exhausted for today. Switching to offline OCR until midnight UTC.");
            }
        }
    }

    /// <summary>
    /// Record when quota limit is hit (from API error)
    /// </summary>
    public void RecordQuotaExhausted()
    {
        lock (_lock)
        {
            _currentState.UsedToday = _dailyLimit; // Mark as exhausted
            _currentState.LastQuotaHit = DateTime.UtcNow;
            SaveQuotaState();

            _logger.LogWarning(
                "🚫 Cloud vision quota limit hit. Falling back to offline OCR.");
        }
    }

    /// <summary>
    /// Get current quota status for display
    /// </summary>
    public QuotaStatus GetStatus()
    {
        lock (_lock)
        {
            CheckAndResetIfNewDay();

            var remaining = Math.Max(0, _dailyLimit - _currentState.UsedToday);
            var resetTime = GetNextResetTime();
            var hoursUntilReset = (resetTime - DateTime.UtcNow).TotalHours;

            return new QuotaStatus
            {
                Used = _currentState.UsedToday,
                Limit = _dailyLimit,
                Remaining = remaining,
                IsAvailable = remaining > 0,
                ResetTime = resetTime,
                HoursUntilReset = hoursUntilReset,
                TotalLifetimeUsed = _currentState.TotalUsed
            };
        }
    }

    private void CheckAndResetIfNewDay()
    {
        var today = DateTime.UtcNow.Date;
        if (_currentState.CurrentDay != today)
        {
            var wasExhausted = _currentState.UsedToday >= _dailyLimit;
            
            _currentState.CurrentDay = today;
            _currentState.UsedToday = 0;
            SaveQuotaState();

            if (wasExhausted)
            {
                _logger.LogInformation(
                    "✅ New day! Cloud vision quota reset. {Limit} requests available.",
                    _dailyLimit);
            }
            else
            {
                _logger.LogDebug("Quota reset for new day: {Date}", today);
            }
        }
    }

    private DateTime GetNextResetTime()
    {
        var now = DateTime.UtcNow;
        var tomorrow = now.Date.AddDays(1);
        return tomorrow;
    }

    private QuotaState LoadQuotaState()
    {
        try
        {
            if (File.Exists(_quotaFilePath))
            {
                var json = File.ReadAllText(_quotaFilePath);
                var state = JsonSerializer.Deserialize<QuotaState>(json);
                if (state != null)
                {
                    _logger.LogDebug("Loaded quota state: {Used}/{Limit} used today",
                        state.UsedToday, _dailyLimit);
                    return state;
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to load quota state, starting fresh");
        }

        return new QuotaState
        {
            CurrentDay = DateTime.UtcNow.Date,
            UsedToday = 0,
            TotalUsed = 0
        };
    }

    private void SaveQuotaState()
    {
        try
        {
            var json = JsonSerializer.Serialize(_currentState, new JsonSerializerOptions
            {
                WriteIndented = true
            });
            File.WriteAllText(_quotaFilePath, json);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to save quota state");
        }
    }

    private class QuotaState
    {
        public DateTime CurrentDay { get; set; }
        public int UsedToday { get; set; }
        public long TotalUsed { get; set; }
        public DateTime? LastUsed { get; set; }
        public DateTime? LastQuotaHit { get; set; }
    }
}

public sealed class QuotaStatus
{
    public int Used { get; init; }
    public int Limit { get; init; }
    public int Remaining { get; init; }
    public bool IsAvailable { get; init; }
    public DateTime ResetTime { get; init; }
    public double HoursUntilReset { get; init; }
    public long TotalLifetimeUsed { get; init; }
}
