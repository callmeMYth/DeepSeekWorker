using Newtonsoft.Json;
using StardewModdingAPI;

namespace DeepSeekWorker.Brain;

public sealed class TokenUsageState
{
    public long TotalTokens { get; set; }
    public long PromptTokens { get; set; }
    public long CompletionTokens { get; set; }
    public long CachedPromptTokens { get; set; }
    public long RequestCount { get; set; }
    public long LastAlertedMilestone { get; set; }
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// Persists cumulative token consumption across restarts and fires a milestone alert
/// every time cumulative usage crosses another 1,000,000 (1M) tokens (or configured interval).
/// </summary>
public sealed class TokenTracker
{
    private readonly object _lock = new();
    private readonly string _stateFilePath;
    private readonly IMonitor _monitor;
    private TokenUsageState _state;

    public TokenTracker(string modDirectoryPath, IMonitor monitor)
    {
        _monitor = monitor;
        _stateFilePath = Path.Combine(modDirectoryPath, "token_usage.json");
        _state = LoadFromDisk();
    }

    /// <summary>
    /// Record usage from one API response. Returns a non-null milestone alert message
    /// when total tokens cross the next configured interval (default 1M tokens).
    /// </summary>
    public string? RecordUsage(long promptTokens, long completionTokens, long totalTokens, long cachedTokens, long alertInterval)
    {
        if (totalTokens <= 0)
            totalTokens = promptTokens + completionTokens;

        string? alertMessage = null;

        lock (_lock)
        {
            _state.PromptTokens += Math.Max(0, promptTokens);
            _state.CompletionTokens += Math.Max(0, completionTokens);
            _state.TotalTokens += Math.Max(0, totalTokens);
            _state.CachedPromptTokens += Math.Max(0, cachedTokens);
            _state.RequestCount++;
            _state.UpdatedAtUtc = DateTime.UtcNow;

            if (alertInterval > 0)
            {
                long milestone = _state.TotalTokens / alertInterval;
                if (milestone > _state.LastAlertedMilestone)
                {
                    _state.LastAlertedMilestone = milestone;
                    double millions = _state.TotalTokens / 1_000_000.0;
                    double cacheRate = _state.PromptTokens > 0
                        ? (_state.CachedPromptTokens * 100.0 / _state.PromptTokens)
                        : 0.0;
                    alertMessage = $"Token消耗提醒: 累计已消耗 {millions:F2}M tokens (共{_state.RequestCount}次调用, 缓存命中率{cacheRate:F0}%)";
                }
            }

            SaveToDiskLocked();
        }

        return alertMessage;
    }

    public string GetSummaryText()
    {
        lock (_lock)
        {
            double millions = _state.TotalTokens / 1_000_000.0;
            double cacheRate = _state.PromptTokens > 0
                ? (_state.CachedPromptTokens * 100.0 / _state.PromptTokens)
                : 0.0;
            return $"累计Token: {_state.TotalTokens:N0} ({millions:F3}M) | 输入:{_state.PromptTokens:N0} 输出:{_state.CompletionTokens:N0} | 缓存命中:{cacheRate:F0}% | 调用:{_state.RequestCount}次";
        }
    }

    private TokenUsageState LoadFromDisk()
    {
        try
        {
            if (File.Exists(_stateFilePath))
            {
                string json = File.ReadAllText(_stateFilePath);
                var loaded = JsonConvert.DeserializeObject<TokenUsageState>(json);
                if (loaded != null)
                    return loaded;
            }
        }
        catch (Exception ex)
        {
            _monitor.Log($"[TokenTracker] Could not read {_stateFilePath}: {ex.Message}", LogLevel.Warn);
        }

        return new TokenUsageState();
    }

    private void SaveToDiskLocked()
    {
        try
        {
            string json = JsonConvert.SerializeObject(_state, Formatting.Indented);
            File.WriteAllText(_stateFilePath, json);
        }
        catch (Exception ex)
        {
            _monitor.Log($"[TokenTracker] Could not write {_stateFilePath}: {ex.Message}", LogLevel.Warn);
        }
    }
}
