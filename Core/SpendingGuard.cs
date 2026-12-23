using StardewValley;

namespace DeepSeekWorker.Core;

/// <summary>
/// Represents a pending money-spending action waiting for explicit player confirmation in chat.
/// </summary>
public sealed class PendingSpendRequest
{
    public string Id { get; init; } = string.Empty;
    public string Purpose { get; init; } = string.Empty;
    public int CostGold { get; init; }
    public Func<IBotTask> CreateApprovedTask { get; init; } = null!;
    public DateTime CreatedAtUtc { get; init; } = DateTime.UtcNow;
}

/// <summary>
/// Hard safety gate: the AI NEVER spends gold on its own.
/// Before any gold-spending operation (tool upgrades, shop purchases, etc.),
/// it asks the player in multiplayer chat and waits for "@ai 同意" or "@ai 拒绝".
/// </summary>
public sealed class SpendingGuard
{
    private PendingSpendRequest? _pending;

    public PendingSpendRequest? CurrentPending => _pending;
    public bool HasPending => _pending != null;

    /// <summary>
    /// Register a spending request and broadcast a clear approval prompt to the players.
    /// </summary>
    public void RequestApproval(
        string purpose,
        int costGold,
        string resourceStatus,
        Func<IBotTask> createApprovedTask,
        BotContext ctx)
    {
        _pending = new PendingSpendRequest
        {
            Id = Guid.NewGuid().ToString("N")[..6],
            Purpose = purpose,
            CostGold = costGold,
            CreateApprovedTask = createApprovedTask,
            CreatedAtUtc = DateTime.UtcNow
        };

        int balance = Game1.player?.Money ?? 0;
        string prefix = ctx.Config.TriggerPrefix;
        string msg =
            $"请示花钱：{purpose}，需要花费 {costGold:N0}g（当前余额 {balance:N0}g，{resourceStatus}）。" +
            $"同意请发 {prefix} 同意，拒绝请发 {prefix} 拒绝";

        // Always speak in chat when asking permission to spend money!
        ctx.Notify(msg, true);
    }

    /// <summary>Approve the current pending spending request and return the task to execute.</summary>
    public bool TryApprove(out PendingSpendRequest? approved)
    {
        approved = _pending;
        if (_pending == null)
            return false;

        _pending = null;
        return true;
    }

    /// <summary>Reject and clear the current pending spending request.</summary>
    public bool TryReject(out PendingSpendRequest? rejected)
    {
        rejected = _pending;
        if (_pending == null)
            return false;

        _pending = null;
        return true;
    }

    public void Clear() => _pending = null;
}
