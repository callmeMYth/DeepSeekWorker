using DeepSeekWorker.Input;
using DeepSeekWorker.Movement;
using StardewModdingAPI;

namespace DeepSeekWorker.Core;

public enum TaskTickState
{
    Running,
    Completed,
    Failed
}

public readonly record struct TaskTickResult(TaskTickState State, string? Message = null)
{
    public static TaskTickResult Running() => new(TaskTickState.Running);
    public static TaskTickResult Completed(string? msg = null) => new(TaskTickState.Completed, msg);
    public static TaskTickResult Failed(string? msg = null) => new(TaskTickState.Failed, msg);
}

public sealed class TaskFailureEvent
{
    public IBotTask FailedTask { get; init; } = null!;
    public string TaskName { get; init; } = string.Empty;
    public string TaskSummary { get; init; } = string.Empty;
    public string FailureReason { get; init; } = string.Empty;
    public bool HasSuspendedParent { get; init; }
    public IReadOnlyList<string> RemainingPendingSummaries { get; init; } = Array.Empty<string>();
}

/// <summary>
/// Shared runtime context passed into tasks and skills on the main game thread.
/// </summary>
public sealed class BotContext
{
    public IMonitor Monitor { get; init; } = null!;
    public Func<ModConfig> GetConfig { get; init; } = null!;
    public VirtualPlayer Player { get; init; } = null!;
    public TilePathfinder Pathfinder { get; init; } = null!;
    public LocationGraph Graph { get; init; } = null!;
    public TaskQueue Tasks { get; init; } = null!;
    public SpendingGuard Spending { get; init; } = null!;
    public WorkerMemory Memory { get; init; } = null!;
    public SessionLogger? Logger { get; init; }

    /// <summary>Log a status message; only sent to multiplayer chat when <paramref name="forceSpeak"/> is true or SilentMode is off.</summary>
    public Action<string, bool> Notify { get; init; } = null!;

    /// <summary>Optional callback invoked when all queued tasks finish or a blocking error occurs.</summary>
    public Action<string, bool>? OnTaskEvent { get; set; }

    /// <summary>Optional callback invoked when a task finishes successfully (used to reset recovery counters).</summary>
    public Action<IBotTask, string>? OnTaskCompleted { get; set; }

    /// <summary>
    /// Optional hook invoked when a task fails. Return <c>true</c> if autonomous DeepSeek failure recovery
    /// has taken over handling/notifying this failure so TaskQueue should not emit a duplicate error right away.
    /// </summary>
    public Func<TaskFailureEvent, bool>? OnTaskFailed { get; set; }

    public ModConfig Config => GetConfig();
}

/// <summary>
/// Common contract for all local C# state-machine skills/tasks.
/// </summary>
public interface IBotTask
{
    string Name { get; }
    string Summary { get; }
    TaskTickResult Tick(BotContext ctx);
    void OnSuspend(BotContext ctx) { }
    void OnResume(BotContext ctx) { }
    void OnCancel(BotContext ctx) { }
}

/// <summary>
/// Multi-step task state machine with:
/// - Sequential ordered execution (e.g., Hardwood -> Copper Ore -> Stone).
/// - High-priority interrupt/resume stack (e.g., temporary Chest deposit or RestInBed stamina regen without forgetting later steps!).
/// - Persistent multi-step plan memory synced to WorkerMemory so unfinished multi-step plans survive curfew sleep / day change!
/// - Append support so players can add follow-up steps without cancelling current work.
/// </summary>
public sealed class TaskQueue
{
    private readonly Queue<IBotTask> _pending = new();
    private readonly Stack<IBotTask> _suspended = new();
    private readonly Dictionary<IBotTask, SavedPlanStep> _stepSpecs = new(ReferenceEqualityComparer.Instance);
    private IBotTask? _current;
    private bool _announceNextPending;
    private int _recoveryHoldTicks;

    public IBotTask? CurrentTask => _current;
    public int PendingCount => _pending.Count;
    public int SuspendedCount => _suspended.Count;
    public bool IsIdle => _current == null && _pending.Count == 0 && _suspended.Count == 0;
    public bool IsHoldingForRecovery => _recoveryHoldTicks > 0;

    public string GetStatusDescription()
    {
        if (_current == null)
            return "待机";

        string suffix = _pending.Count > 0 ? $" (+{_pending.Count}步待办)" : string.Empty;
        return $"{_current.Summary}{suffix}";
    }

    /// <summary>
    /// Returns the ordered summaries of all currently active/queued user plan steps (for WorldSnapshot & chat status).
    /// </summary>
    public List<string> GetOrderedStepSummaries()
    {
        var list = new List<string>();
        foreach (IBotTask t in EnumerateOrderedPlanTasks(onlySpecTracked: false))
            list.Add(t.Summary);
        return list;
    }

    /// <summary>
    /// Formats a clear human-readable checklist of the live multi-step plan (or saved unfinished plan if idle).
    /// </summary>
    public string FormatPlanChecklist(WorkerMemory? memory)
    {
        var live = EnumerateOrderedPlanTasks(onlySpecTracked: false).ToList();
        if (live.Count > 0)
        {
            var parts = new List<string>();
            for (int i = 0; i < live.Count; i++)
            {
                string tag = i == 0 ? "进行中" : "待办";
                parts.Add($"[{i + 1}/{live.Count} {tag}] {live[i].Summary}");
            }
            return $"当前记住的多步计划：{string.Join(" -> ", parts)}";
        }

        if (memory != null)
        {
            var saved = memory.GetSavedPlan();
            if (saved.Count > 0)
            {
                var parts = saved.Select((s, idx) => $"[{idx + 1}] {s.Summary}");
                return $"上次未完成的多步计划（待恢复）：{string.Join(" -> ", parts)}";
            }
        }

        return "当前没有正在执行或待办的多步计划。";
    }

    public void RegisterStepSpec(IBotTask task, SavedPlanStep spec)
    {
        _stepSpecs[task] = spec;
    }

    /// <summary>
    /// Temporarily pause auto-popping remaining pending tasks for up to <paramref name="maxTicks"/>
    /// while DeepSeek plans an autonomous failure-recovery workaround.
    /// </summary>
    public void HoldPendingForRecovery(int maxTicks = 240)
    {
        _recoveryHoldTicks = Math.Max(0, maxTicks);
    }

    public void ReleaseRecoveryHold()
    {
        _recoveryHoldTicks = 0;
    }

    /// <summary>
    /// Insert recovery/prerequisite tasks at the VERY FRONT of the pending queue while preserving
    /// any remaining user-ordered multi-step tasks right behind them!
    /// </summary>
    public void PrependTasks(IEnumerable<(IBotTask Task, SavedPlanStep? Spec)> items, BotContext ctx)
    {
        _recoveryHoldTicks = 0;
        var existing = new List<IBotTask>(_pending);
        _pending.Clear();

        foreach (var (task, spec) in items)
        {
            if (spec != null)
                _stepSpecs[task] = spec;
            _pending.Enqueue(task);
        }

        foreach (IBotTask old in existing)
            _pending.Enqueue(old);

        _announceNextPending = false;
        SyncPersistentPlan(ctx);
    }

    public void Enqueue(IBotTask task, SavedPlanStep? spec = null, BotContext? ctx = null)
    {
        _recoveryHoldTicks = 0;
        if (spec != null)
            _stepSpecs[task] = spec;

        _pending.Enqueue(task);

        if (ctx != null)
            SyncPersistentPlan(ctx);
    }

    /// <summary>
    /// Append a sequence of tasks to the end of the current plan without interrupting active work.
    /// </summary>
    public void EnqueueRange(IEnumerable<(IBotTask Task, SavedPlanStep? Spec)> items, BotContext ctx)
    {
        _recoveryHoldTicks = 0;
        foreach (var (task, spec) in items)
        {
            if (spec != null)
                _stepSpecs[task] = spec;
            _pending.Enqueue(task);
        }

        SyncPersistentPlan(ctx);
    }

    /// <summary>
    /// Suspend the current task and run <paramref name="interruptTask"/> immediately.
    /// Once <paramref name="interruptTask"/> completes, the suspended task resumes automatically,
    /// while all queued multi-step tasks stay intact!
    /// </summary>
    public void PushInterrupt(IBotTask interruptTask, BotContext ctx)
    {
        _recoveryHoldTicks = 0;
        if (_current != null)
        {
            _current.OnSuspend(ctx);
            ctx.Pathfinder.Clear(ctx.Player);
            _suspended.Push(_current);
        }

        _current = interruptTask;
        ctx.Monitor.Log($"[TaskQueue] Interrupt pushed: {interruptTask.Summary}", LogLevel.Info);
        ctx.Logger?.Log("Task", "Interrupt", $"Pushed interrupt over {_suspended.Count} suspended task(s)", interruptTask.Summary);
    }

    /// <summary>
    /// Clear all suspended and pending tasks without touching the currently running task
    /// (used e.g. when RestInBedTask switches to overnight sleep and must never resume old work tonight).
    /// Preserves saved plan in WorkerMemory if <paramref name="preserveSavedPlan"/> is true so we remember it next morning!
    /// </summary>
    public void ClearSuspendedAndPending(BotContext ctx, bool preserveSavedPlan = true)
    {
        if (preserveSavedPlan)
            SyncPersistentPlan(ctx);

        while (_suspended.Count > 0)
        {
            IBotTask t = _suspended.Pop();
            _stepSpecs.Remove(t);
            t.OnCancel(ctx);
        }

        while (_pending.Count > 0)
        {
            IBotTask t = _pending.Dequeue();
            _stepSpecs.Remove(t);
            t.OnCancel(ctx);
        }

        if (!preserveSavedPlan)
            ctx.Memory.ClearSavedPlan();
    }

    /// <summary>
    /// Cancel everything immediately and optionally start a single replacement task (e.g. ReturnHome).
    /// When <paramref name="preserveSavedPlan"/> is true (e.g. 00:00 curfew sleep or day start reset),
    /// unfinished multi-step tasks remain remembered in WorkerMemory for the next day!
    /// </summary>
    public void CancelAll(BotContext ctx, IBotTask? replacement = null, SavedPlanStep? replacementSpec = null, bool preserveSavedPlan = false)
    {
        _recoveryHoldTicks = 0;
        if (preserveSavedPlan)
            SyncPersistentPlan(ctx);

        if (_current != null)
        {
            _current.OnCancel(ctx);
            _stepSpecs.Remove(_current);
            _current = null;
        }

        while (_suspended.Count > 0)
        {
            IBotTask t = _suspended.Pop();
            _stepSpecs.Remove(t);
            t.OnCancel(ctx);
        }

        while (_pending.Count > 0)
        {
            IBotTask t = _pending.Dequeue();
            _stepSpecs.Remove(t);
            t.OnCancel(ctx);
        }

        ctx.Pathfinder.Clear(ctx.Player);
        ctx.Player.StopAll();

        if (replacement != null)
        {
            if (replacementSpec != null)
                _stepSpecs[replacement] = replacementSpec;
            _current = replacement;
            ctx.Monitor.Log($"[TaskQueue] Replaced queue with: {replacement.Summary}", LogLevel.Info);
        }

        if (!preserveSavedPlan)
            SyncPersistentPlan(ctx);
    }

    public void Tick(BotContext ctx)
    {
        if (_current == null)
        {
            if (_suspended.Count > 0)
            {
                _recoveryHoldTicks = 0;
                _current = _suspended.Pop();
                _current.OnResume(ctx);
                ctx.Monitor.Log($"[TaskQueue] Resumed task: {_current.Summary}", LogLevel.Info);
            }
            else if (_recoveryHoldTicks > 0)
            {
                _recoveryHoldTicks--;
                ctx.Player.StopMovement();
                return;
            }
            else if (_pending.Count > 0)
            {
                _current = _pending.Dequeue();
                ctx.Monitor.Log($"[TaskQueue] Started task: {_current.Summary}", LogLevel.Info);
                ctx.Logger?.Log("Task", "Started", $"Pending remaining={_pending.Count}", _current.Summary);
                if (_announceNextPending)
                {
                    _announceNextPending = false;
                    string tail = _pending.Count > 0
                        ? $"（后面还记着 {_pending.Count} 步：{string.Join(" -> ", _pending.Select(p => p.Summary))}）"
                        : string.Empty;
                    ctx.Notify($"接下来执行下一步：{_current.Summary}{tail}", false);
                }
            }
            else
            {
                return;
            }
        }

        IBotTask activeTask = _current;
        TaskTickResult result;
        try
        {
            result = activeTask.Tick(ctx);
        }
        catch (Exception ex)
        {
            ctx.Monitor.Log($"[TaskQueue] Task '{activeTask.Name}' threw exception: {ex}", LogLevel.Error);
            ctx.Logger?.Log("Task", "Exception", $"{ex.GetType().Name}: {ex.Message}", activeTask.Summary);
            if (ctx.Config.AutoExportBugReportOnFailure)
                ctx.Logger?.TryExportAutoBugReport($"EX|{activeTask.Name}|{ex.GetType().Name}", $"任务异常抛出: {activeTask.Summary} -> {ex.Message}", ctx);
            result = TaskTickResult.Failed($"任务异常: {ex.Message}");
        }

        // CRITICAL GUARD: If activeTask pushed an interrupt or called CancelAll during Tick(),
        // `_current` now points to a DIFFERENT task — NEVER wipe the newly pushed task or loop-complete!
        if (!ReferenceEquals(_current, activeTask))
        {
            if (result.State != TaskTickState.Running)
            {
                ctx.Monitor.Log(
                    $"[TaskQueue] Task '{activeTask.Name}' changed queue head via PushInterrupt/CancelAll while returning {result.State}; preserving new active task '{_current?.Name ?? "null"}'.",
                    LogLevel.Trace);
            }
            return;
        }

        if (result.State == TaskTickState.Running)
            return;

        IBotTask finished = activeTask;
        _current = null;
        ctx.Pathfinder.Clear(ctx.Player);

        bool wasTrackedPlanStep = _stepSpecs.Remove(finished);

        // Update persisted multi-step plan once this step finishes (don't wipe saved plan if an overnight sleep task ended!)
        if (wasTrackedPlanStep || (_pending.Count == 0 && _suspended.Count == 0 && finished is not Skills.ReturnHomeTask and not Skills.RestInBedTask))
        {
            SyncPersistentPlan(ctx);
        }

        if (result.State == TaskTickState.Completed)
        {
            string msg = result.Message ?? $"{finished.Summary} 完成";
            ctx.Monitor.Log($"[TaskQueue] Completed: {msg}", LogLevel.Info);
            ctx.Logger?.Log("Task", "Completed", msg, finished.Summary);
            ctx.Notify(msg, false);
            if (_pending.Count > 0 && _suspended.Count == 0)
                _announceNextPending = true;
            ctx.OnTaskCompleted?.Invoke(finished, msg);
            ctx.OnTaskEvent?.Invoke(msg, true);
        }
        else
        {
            string msg = result.Message ?? $"{finished.Summary} 未能完成";
            ctx.Monitor.Log($"[TaskQueue] Failed: {msg}", LogLevel.Warn);
            ctx.Logger?.Log("Task", "Failed", msg, finished.Summary);

            var failureInfo = new TaskFailureEvent
            {
                FailedTask = finished,
                TaskName = finished.Name,
                TaskSummary = finished.Summary,
                FailureReason = msg,
                HasSuspendedParent = _suspended.Count > 0,
                RemainingPendingSummaries = _pending.Select(p => p.Summary).ToList()
            };

            bool recoveryTookOver = ctx.OnTaskFailed?.Invoke(failureInfo) ?? false;
            if (!recoveryTookOver)
            {
                if (ctx.Config.AutoExportBugReportOnFailure &&
                    finished is not Skills.ReturnHomeTask and not Skills.RestInBedTask and not Skills.ClaimStarterGiftTask)
                {
                    ctx.Logger?.TryExportAutoBugReport($"FAIL|{finished.Name}|{msg}", $"任务失败: {finished.Summary} -> {msg}", ctx);
                }

                bool hasMore = _suspended.Count > 0 || _pending.Count > 0;
                ctx.Notify(msg, !hasMore);
                if (_pending.Count > 0 && _suspended.Count == 0)
                    _announceNextPending = true;
            }

            ctx.OnTaskEvent?.Invoke(msg, false);
        }
    }

    public void SyncPersistentPlan(BotContext ctx)
    {
        var specs = new List<SavedPlanStep>();
        foreach (IBotTask t in EnumerateOrderedPlanTasks(onlySpecTracked: true))
        {
            if (_stepSpecs.TryGetValue(t, out SavedPlanStep? spec) && spec != null)
                specs.Add(spec);
        }

        if (specs.Count > 0)
            ctx.Memory.SavePlan(specs);
        else
            ctx.Memory.ClearSavedPlan();
    }

    private IEnumerable<IBotTask> EnumerateOrderedPlanTasks(bool onlySpecTracked)
    {
        // Stack enumerates LIFO, so reverse suspended stack to preserve outer->inner chronological order
        if (_suspended.Count > 0)
        {
            foreach (IBotTask s in _suspended.Reverse())
            {
                if (!onlySpecTracked || _stepSpecs.ContainsKey(s))
                    yield return s;
            }
        }

        if (_current != null && (!onlySpecTracked || _stepSpecs.ContainsKey(_current)))
            yield return _current;

        foreach (IBotTask p in _pending)
        {
            if (!onlySpecTracked || _stepSpecs.ContainsKey(p))
                yield return p;
        }
    }
}
