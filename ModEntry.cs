using System.Collections.Concurrent;
using DeepSeekWorker.Brain;
using DeepSeekWorker.Core;
using DeepSeekWorker.Input;
using DeepSeekWorker.Movement;
using DeepSeekWorker.Skills;
using HarmonyLib;
using Microsoft.Xna.Framework;
using StardewModdingAPI;
using StardewModdingAPI.Events;
using StardewValley;
using StardewValley.TerrainFeatures;

namespace DeepSeekWorker;

/// <summary>
/// SMAPI entry point for DeepSeekWorker.
/// Coordinates VirtualPlayer, ChatListener, TaskQueue, ReflexGuard, TokenTracker,
/// KnowledgeHelper, and async DeepSeekClient with strict silent-mode & low-token discipline.
/// </summary>
public sealed class ModEntry : Mod
{
    private const string ActivationEnvVar = "DEEPSEEK_AI_WORKER";
    private readonly ConcurrentQueue<Action> _mainThreadQueue = new();

    private ModConfig _config = new();
    private bool _isActivatedInstance;
    private int _startupInitDelayTicks = -1;
    private int _morningAutoWaterDelayTicks = -1;
    private int _lastAutoWaterDayKey = -1;
    private Harmony? _harmony;
    private VirtualPlayer? _virtualPlayer;
    private ChatListener? _chatListener;
    private TilePathfinder? _pathfinder;
    private LocationGraph? _locationGraph;
    private TaskQueue? _taskQueue;
    private SpendingGuard? _spendingGuard;
    private WorkerMemory? _workerMemory;
    private ReflexGuard? _reflexGuard;
    private TokenTracker? _tokenTracker;
    private KnowledgeHelper? _knowledge;
    private SessionLogger? _sessionLogger;
    private DeepSeekClient? _brain;
    private BotContext? _botContext;

    // Morning briefing, concise evening summary, idle auto-accompany-mine & autonomous self-play trackers
    private int _lastMorningBriefingDayKey = -1;
    private int _lastEveningSummaryDayKey = -1;
    private int _mineAccompanyCheckTicks;
    private DateTime _lastAutoMineAccompanyUtc = DateTime.MinValue;
    private bool _userExplicitlyStoppedMineFollow;
    private int _idleAutonomousTicks;
    private int _autonomousDecisionsToday;
    private DateTime _lastAutonomousDecisionUtc = DateTime.MinValue;
    private const int MaxAutonomousDecisionsPerDay = 4;

    // Autonomous failure-recovery circuit breaker state (prevents loops & runaway token burn)
    private const double RecoveryCooldownSeconds = 20.0;
    private int _consecutiveRecoveryAttempts;
    private DateTime _lastRecoveryUtc = DateTime.MinValue;
    private string? _lastRecoveryFailureSignature;

    // Real-time inventory change tracker (lightweight 0.5s fingerprint poll + 5s debounced disk persist)
    private int _inventoryPollTicks;
    private int _lastInventoryFingerprint;
    private bool _inventoryDirtyForDisk;
    private int _inventoryPersistCooldownTicks;

    public override void Entry(IModHelper helper)
    {
        _config = helper.ReadConfig<ModConfig>();

        // Dual-instance safety gate: when sharing the main Mods folder (Predictor, BlastFishing, etc.),
        // only activate inside the AI client window launched with DEEPSEEK_AI_WORKER=1.
        // The user's normal main window remains 100% untouched (zero Harmony patches, zero hooks).
        string? envFlag = Environment.GetEnvironmentVariable(ActivationEnvVar);
        bool hasEnvFlag = string.Equals(envFlag, "1", StringComparison.OrdinalIgnoreCase)
            || string.Equals(envFlag, "true", StringComparison.OrdinalIgnoreCase);

        if (_config.RequireLaunchEnvVar && !hasEnvFlag)
        {
            _isActivatedInstance = false;
            Monitor.Log(
                $"DeepSeekWorker standby in this window ({ActivationEnvVar} not set). Use Launch-AI-Client.bat to activate on the AI farmhand window.",
                LogLevel.Info);
            return;
        }

        _isActivatedInstance = true;
        _virtualPlayer = new VirtualPlayer(Monitor, () => _config);
        _chatListener = new ChatListener(Monitor, () => _config);
        _pathfinder = new TilePathfinder();
        _locationGraph = new LocationGraph();
        _taskQueue = new TaskQueue();
        _spendingGuard = new SpendingGuard();
        _workerMemory = new WorkerMemory(helper.DirectoryPath, Monitor);
        _reflexGuard = new ReflexGuard();
        _tokenTracker = new TokenTracker(helper.DirectoryPath, Monitor);
        _knowledge = new KnowledgeHelper(helper.DirectoryPath, Monitor, () => _config);
        _sessionLogger = new SessionLogger(helper.DirectoryPath, Monitor);

        _brain = new DeepSeekClient(
            monitor: Monitor,
            getConfig: () => _config,
            tokenTracker: _tokenTracker,
            knowledge: _knowledge,
            lookupLocalOnMainThread: LookupLocalGameDataAsync);

        _botContext = new BotContext
        {
            Monitor = Monitor,
            GetConfig = () => _config,
            Player = _virtualPlayer,
            Pathfinder = _pathfinder,
            Graph = _locationGraph,
            Tasks = _taskQueue,
            Spending = _spendingGuard,
            Memory = _workerMemory,
            Logger = _sessionLogger,
            Notify = NotifyUser,
            OnTaskCompleted = HandleTaskCompleted,
            OnTaskFailed = TryHandleTaskFailureRecovery
        };

        _harmony = new Harmony(ModManifest.UniqueID);
        _virtualPlayer.ApplyPatches(_harmony);
        _chatListener.ApplyPatches(_harmony);

        helper.Events.GameLoop.GameLaunched += OnGameLaunched;
        helper.Events.GameLoop.UpdateTicked += OnUpdateTicked;
        helper.Events.GameLoop.SaveLoaded += OnSaveLoaded;
        helper.Events.GameLoop.DayStarted += OnDayStarted;
        helper.Events.GameLoop.DayEnding += OnDayEnding;
        helper.Events.GameLoop.ReturnedToTitle += OnReturnedToTitle;

        helper.ConsoleCommands.Add(
            name: "ai",
            documentation: "Send a command directly to DeepSeekWorker (e.g. 'ai ping', 'ai #gather wood 30', 'ai 回家', 'ai token').",
            callback: OnConsoleCommand);

        Monitor.Log(
            $"DeepSeekWorker v{ModManifest.Version} loaded. Prefix='{_config.TriggerPrefix}', Model='{_config.Model}', SilentMode={_config.SilentMode}, TokenAlert={_config.TokenAlertInterval:N0}.",
            LogLevel.Info);
    }

    private void OnGameLaunched(object? sender, GameLaunchedEventArgs e)
    {
        // Hook optional companion mods (BlastFishing & Predictor) after all mods have completed Entry()
        BlastFishingBridge.Initialize(Helper.ModRegistry, Monitor);
        MinePredictorHelper.Initialize(Helper.ModRegistry, Monitor);
    }

    public void EnqueueMainThread(Action action) => _mainThreadQueue.Enqueue(action);

    private Task<string> LookupLocalGameDataAsync(string query)
    {
        var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        EnqueueMainThread(() =>
        {
            try
            {
                string info = _knowledge?.LookupLocalGameDataOnMainThread(query) ?? "知识库未就绪";
                tcs.TrySetResult(info);
            }
            catch (Exception ex)
            {
                tcs.TrySetResult($"本地查询异常: {ex.Message}");
            }
        });
        return tcs.Task;
    }

    private void OnSaveLoaded(object? sender, SaveLoadedEventArgs e)
    {
        ResetRuntimeState();
        _lastAutoWaterDayKey = -1;
        _lastMorningBriefingDayKey = -1;
        _lastEveningSummaryDayKey = -1;
        _userExplicitlyStoppedMineFollow = false;
        _idleAutonomousTicks = 0;
        _autonomousDecisionsToday = 0;
        _morningAutoWaterDelayTicks = -1;
        _sessionLogger?.ResetDailyCounters();
        _sessionLogger?.Log("Session", "SaveLoaded", $"Role={(Context.IsMainPlayer ? "Host" : "Farmhand")}");
        _lastInventoryFingerprint = 0;
        _inventoryDirtyForDisk = false;
        if (_workerMemory != null)
        {
            RestockFoodSkill.SyncCustomAllowedFoods(_workerMemory.GetCustomAllowedFoods());
            _workerMemory.SyncOwnedToolsFromInventory();
            _workerMemory.SyncLiveInventorySnapshot(persistToDisk: true);
            _workerMemory.SaveCharacterSnapshot();
        }
        _startupInitDelayTicks = 90; // Wait ~1.5s for cabin spawn fade-in, then auto-claim starter giftbox & check morning watering

        string role = Context.IsMainPlayer ? "房主/单人" : "联机客机(Farmhand)";
        Monitor.Log(
            $"World loaded as {role}. Home={LocationGraph.GetPlayerHomeLocationName()}, Loc={Game1.currentLocation?.NameOrUniqueName}, Tile={Game1.player?.TilePoint}. {_workerMemory?.FormatSummaryText()}",
            LogLevel.Info);
    }

    private void OnDayStarted(object? sender, DayStartedEventArgs e)
    {
        _reflexGuard?.Reset();
        ResetAutoRecoveryState();
        _userExplicitlyStoppedMineFollow = false;
        _idleAutonomousTicks = 0;
        _autonomousDecisionsToday = 0;
        _sessionLogger?.ResetDailyCounters();
        _sessionLogger?.Log("Session", "DayStarted", WorldSnapshot.FormatDateSummary());
        if (_workerMemory != null)
        {
            RestockFoodSkill.SyncCustomAllowedFoods(_workerMemory.GetCustomAllowedFoods());
            _workerMemory.SyncOwnedToolsFromInventory();
            _workerMemory.SyncLiveInventorySnapshot(persistToDisk: true);
            _workerMemory.SaveCharacterSnapshot();
        }
        if (_botContext != null)
            _taskQueue?.CancelAll(_botContext, preserveSavedPlan: true);

        // Remind players if an upgraded tool is ready for free pickup at Clint's
        if (Game1.player?.toolBeingUpgraded.Value != null && Game1.player.daysLeftForToolUpgrade.Value <= 0)
        {
            string toolName = Game1.player.toolBeingUpgraded.Value.DisplayName;
            NotifyUser($"早上好！我在铁匠铺升级的【{toolName}】做好了，9点后发 {_config.TriggerPrefix} 升级工具 我免费去领回来", forceSpeak: true);
        }

        // Remind players if we still remember an unfinished multi-step plan from yesterday!
        var savedPlan = _workerMemory?.GetSavedPlan();
        if (savedPlan is { Count: > 0 })
        {
            string planText = string.Join(" -> ", savedPlan.Select((s, idx) => $"[{idx + 1}] {s.Summary}"));
            NotifyUser($"早上好！我还记得上次未完成的多步计划：{planText}（发 {_config.TriggerPrefix} 继续 我接着干，发 {_config.TriggerPrefix} 清空计划 取消）", forceSpeak: true);
        }

        // Schedule automatic morning daily routine & crop watering check (~2s after wake-up so multiplayer farm state is synced)
        _morningAutoWaterDelayTicks = (_config.AutoRunDailySchedule || _config.AutoWaterEveryMorning) ? 120 : -1;
    }

    private void OnDayEnding(object? sender, DayEndingEventArgs e)
    {
        _workerMemory?.SyncOwnedToolsFromInventory();
        _workerMemory?.SaveCharacterSnapshot();
        Monitor.Log("[ModEntry] Saved character profile snapshot at DayEnding.", LogLevel.Info);
    }

    private void OnReturnedToTitle(object? sender, ReturnedToTitleEventArgs e)
    {
        ResetRuntimeState();
        _startupInitDelayTicks = -1;
        _morningAutoWaterDelayTicks = -1;
        _lastAutoWaterDayKey = -1;
        _brain?.ClearHistory();
        while (_mainThreadQueue.TryDequeue(out _)) { }
    }

    private void ResetRuntimeState()
    {
        if (_botContext != null)
            _taskQueue?.CancelAll(_botContext, preserveSavedPlan: true);
        else
            _virtualPlayer?.StopAll();

        _reflexGuard?.Reset();
        _spendingGuard?.Clear();
        _chatListener?.ClearQueues();
        ResetAutoRecoveryState();
    }

    private void ResetAutoRecoveryState()
    {
        _consecutiveRecoveryAttempts = 0;
        _lastRecoveryFailureSignature = null;
        _taskQueue?.ReleaseRecoveryHold();
    }

    private void OnUpdateTicked(object? sender, UpdateTickedEventArgs e)
    {
        if (!_isActivatedInstance)
            return;

        // 1. Drain actions queued by background HTTP/LLM tasks safely on the SMAPI main thread
        int processed = 0;
        while (processed < 32 && _mainThreadQueue.TryDequeue(out Action? action))
        {
            processed++;
            try
            {
                action();
            }
            catch (Exception ex)
            {
                Monitor.Log($"Main-thread action failed: {ex}", LogLevel.Error);
            }
        }

        if (!Context.IsWorldReady || !_config.Enabled || _botContext == null)
            return;

        // 2. Keep virtual input & chat outgoing queue alive
        _virtualPlayer?.OnUpdateTicked();
        _chatListener?.OnUpdateTicked();

        // 2.1 Real-time inventory tracker: detects any bag/tool change within 0.5s and debounces disk sync (5s)
        _inventoryPollTicks++;
        if (_inventoryPollTicks >= 30 && _workerMemory != null)
        {
            _inventoryPollTicks = 0;
            int fp = InventoryHelper.ComputeInventoryFingerprint();
            if (fp != _lastInventoryFingerprint)
            {
                _lastInventoryFingerprint = fp;
                _workerMemory.SyncLiveInventorySnapshot(persistToDisk: false);
                _inventoryDirtyForDisk = true;
            }
        }
        if (_inventoryPersistCooldownTicks > 0)
        {
            _inventoryPersistCooldownTicks--;
        }
        else if (_inventoryDirtyForDisk && _workerMemory != null)
        {
            _inventoryDirtyForDisk = false;
            _inventoryPersistCooldownTicks = 300; // Debounce writes to at most once per 5s
            _workerMemory.SyncLiveInventorySnapshot(persistToDisk: true);
        }

        // 2.5 First-join auto check: claim starter giftbox in Cabin, save character profile, and check morning watering
        if (_startupInitDelayTicks > 0)
        {
            _startupInitDelayTicks--;
            if (_startupInitDelayTicks == 0 && _taskQueue != null)
            {
                _workerMemory?.SyncOwnedToolsFromInventory();
                _workerMemory?.SaveCharacterSnapshot();
                if (_taskQueue.IsIdle && ClaimStarterGiftTask.HasUnclaimedStarterGift())
                {
                    Monitor.Log("[ModEntry] Detected unopened starter giftbox in Cabin! Auto-claiming and saving character profile.", LogLevel.Info);
                    _taskQueue.Enqueue(new ClaimStarterGiftTask());
                }

                // If joining in the morning (before 11:00 AM), also run the daily morning schedule / briefing check
                if ((_config.AutoRunDailySchedule || _config.AutoWaterEveryMorning) && Game1.timeOfDay <= 1100)
                {
                    TryScheduleMorningAutoWater();
                }
                if (Game1.timeOfDay <= 1400)
                {
                    TrySendMorningBriefing();
                }
            }
        }

        // 2.6 Daily morning auto-watering check (fires once per clear morning after DayStarted)
        if (_morningAutoWaterDelayTicks > 0)
        {
            _morningAutoWaterDelayTicks--;
            if (_morningAutoWaterDelayTicks == 0)
            {
                TryScheduleMorningAutoWater();
                TrySendMorningBriefing();
            }
        }

        // 2.7 Concise evening summary (~22:30 once per day, only when ChatterLevel > 0)
        if (_config.ChatterLevel > 0 && Game1.timeOfDay >= 2230 && Game1.timeOfDay < 2400 && !Game1.eventUp && !Game1.globalFade)
        {
            int todayKey = Game1.year * 1000 + Game1.seasonIndex * 100 + Game1.dayOfMonth;
            if (_lastEveningSummaryDayKey != todayKey)
            {
                _lastEveningSummaryDayKey = todayKey;
                string summary = _sessionLogger?.FormatEveningSummary() ?? string.Empty;
                if (!string.IsNullOrEmpty(summary))
                    NotifyUser(summary, forceSpeak: false);
            }
        }

        // 2.8 Lightweight idle auto-accompany into Mines: if AI is idle & healthy and host/friend enters MineShaft, auto-escort!
        _mineAccompanyCheckTicks++;
        if (_mineAccompanyCheckTicks >= 180) // Every 3s
        {
            _mineAccompanyCheckTicks = 0;
            TryAutoAccompanyMinerIfIdle();
        }

        // 2.9 Autonomous self-play when idle: instead of standing idle forever, pick a fun goal-driven activity!
        TickAutonomousIdlePlay();

        // 3. Process incoming chat commands with per-tick flood guard so rapid bursts NEVER freeze the game thread!
        int handledCommandsThisTick = 0;
        IncomingChatCommand? latestCmd = null;
        while (_chatListener != null && _chatListener.TryDequeueCommand(out IncomingChatCommand? cmd) && cmd != null)
        {
            latestCmd = cmd;
            handledCommandsThisTick++;
            if (handledCommandsThisTick >= 8)
                break;
        }
        if (latestCmd != null)
        {
            HandleCommand(latestCmd);
        }

        // 4. ReflexGuard (eating, close monster self-defense, curfew sleep) takes top priority
        bool reflexActive = _reflexGuard?.Tick(_botContext) ?? false;
        if (!reflexActive)
        {
            // 5. Run local C# task state machine (0 token cost!)
            _taskQueue?.Tick(_botContext);
        }
    }

    private void OnConsoleCommand(string command, string[] args)
    {
        if (!Context.IsWorldReady)
        {
            Monitor.Log("Please load a save or join a multiplayer session first.", LogLevel.Warn);
            return;
        }

        string body = string.Join(' ', args).Trim();
        HandleCommand(new IncomingChatCommand(
            SenderId: Game1.player?.UniqueMultiplayerID ?? 0,
            SenderName: "Console",
            RawMessage: $"{_config.TriggerPrefix} {body}",
            CommandText: body,
            IsPrivate: false));
    }

    private void HandleCommand(IncomingChatCommand cmd)
    {
        if (_botContext == null || _taskQueue == null)
            return;

        string body = cmd.CommandText.Trim();
        if (string.IsNullOrEmpty(body))
        {
            NotifyUser("待命中 (可用: 回家 / 停 / #gather / #mine / #fish / #chest / token / 或直接说自然语言)", forceSpeak: true);
            return;
        }

        // Any fresh player command resets the autonomous failure-recovery counter & releases recovery holds
        ResetAutoRecoveryState();
        _idleAutonomousTicks = 0;

        // === ZERO-TOKEN LOCAL FAST PATHS (saves API tokens & responds instantaneously) ===
        if (TryHandleZeroTokenCommand(body, cmd.SenderId, cmd.SenderName))
        {
            // Cancel any stale in-flight LLM call so its delayed response can NEVER overwrite this newer command!
            _brain?.CancelActivePlan();
            return;
        }

        // === NATURAL LANGUAGE -> ASYNC DEEPSEEK BRAIN ===
        if (_brain == null)
            return;

        string snapshotJson = WorldSnapshot.BuildCompactJson(
            _taskQueue.GetStatusDescription(),
            _spendingGuard?.CurrentPending,
            _workerMemory,
            _taskQueue.GetOrderedStepSummaries());
        Monitor.Log($"[Brain] Dispatching async plan for '{cmd.SenderName}': {body}", LogLevel.Info);

        // TryStartPlanAsync cleanly supersedes & cancels any previous in-flight request via CancellationTokenSource!
        _brain.TryStartPlanAsync(cmd.SenderId, cmd.SenderName, body, snapshotJson, result =>
        {
            EnqueueMainThread(() => ApplyBrainPlanResult(result));
        });
    }

    /// <summary>
    /// Handles common fixed commands and local debug commands with ZERO LLM token cost.
    /// </summary>
    private bool TryHandleZeroTokenCommand(string body, long senderId, string senderName)
    {
        if (_botContext == null || _taskQueue == null)
            return true;

        string lower = body.ToLowerInvariant();

        // 0. Spending Approval / Rejection (0 token hard gate!)
        if (lower is "同意" or "批准" or "可以" or "准了" or "买" or "升吧" or "升级吧" or "yes" or "ok" or "approve")
        {
            if (_spendingGuard != null && _spendingGuard.TryApprove(out PendingSpendRequest? approved) && approved != null)
            {
                IBotTask approvedTask = approved.CreateApprovedTask();
                _taskQueue.CancelAll(_botContext, approvedTask);
                NotifyUser($"收到批准！准备执行：{approved.Purpose}（预计花费 {approved.CostGold:N0}g）", forceSpeak: true);
            }
            else
            {
                NotifyUser("目前没有等待批准的花钱申请。", forceSpeak: true);
            }
            return true;
        }

        if (lower is "拒绝" or "不行" or "不同意" or "别买" or "别花" or "算了" or "不升" or "no" or "reject" or "deny")
        {
            if (_spendingGuard != null && _spendingGuard.TryReject(out PendingSpendRequest? rejected) && rejected != null)
            {
                NotifyUser($"好的，已取消本次花钱计划（{rejected.Purpose}，{rejected.CostGold:N0}g）。", forceSpeak: true);
            }
            else
            {
                NotifyUser("目前没有等待批准的花钱申请。", forceSpeak: true);
            }
            return true;
        }

        // 1. Instant "Go Home" (stop everything and walk back to farmhand's cabin!)
        if (lower is "回家" or "回家一趟" or "回去" or "停下回家" or "先回家" or "回屋" or "回小屋" or "home" or "go home" or "return home")
        {
            _userExplicitlyStoppedMineFollow = true;
            Monitor.Log($"[FastCmd] '{senderName}' ordered return home -> cancelling all work.", LogLevel.Info);
            _sessionLogger?.Log("Cmd", "Fast", $"回家 ({senderName})");
            _taskQueue.CancelAll(_botContext, new ReturnHomeTask(goToSleep: false));
            NotifyUser("收到，已停下手头工作，现在回小屋待命", forceSpeak: false);
            return true;
        }

        // 2. Instant "Go Home and Sleep" / "Rest in Bed"
        if (lower is "睡觉" or "回家睡觉" or "去睡觉" or "sleep" or "go sleep")
        {
            Monitor.Log($"[FastCmd] '{senderName}' ordered sleep -> cancelling all work.", LogLevel.Info);
            _taskQueue.CancelAll(_botContext, new ReturnHomeTask(goToSleep: true));
            NotifyUser("收到，现在回小屋上床睡觉", forceSpeak: false);
            return true;
        }

        if (lower is "休息" or "躺床" or "回体力" or "rest")
        {
            Monitor.Log($"[FastCmd] '{senderName}' ordered bed rest.", LogLevel.Info);
            _taskQueue.PushInterrupt(new RestInBedTask(), _botContext);
            NotifyUser("收到，先回小屋躺床回体力；若大家没睡，回满我就下床继续干活！", forceSpeak: false);
            return true;
        }

        // 3. Instant Stop
        if (lower is "stop" or "停" or "停下" or "停止" or "别动" or "待命")
        {
            _userExplicitlyStoppedMineFollow = true;
            Monitor.Log($"[FastCmd] '{senderName}' ordered stop.", LogLevel.Info);
            _sessionLogger?.Log("Cmd", "Fast", $"停 ({senderName})");
            _taskQueue.CancelAll(_botContext);
            NotifyUser("收到，已停下原地待命", forceSpeak: false);
            return true;
        }

        // 3.5 Multi-step Plan Memory & Game Quests Commands (0 token!)
        if (lower is "计划" or "队列" or "多步计划" or "我的计划" or "plan" or "queue")
        {
            NotifyUser(_taskQueue.FormatPlanChecklist(_workerMemory), forceSpeak: true);
            return true;
        }

        if (lower is "任务" or "游戏任务" or "订单" or "悬赏" or "quests" or "quest")
        {
            string gameQuests = GameAdvisor.BuildQuestsQueryReport();
            string botPlan = _taskQueue.IsIdle ? string.Empty : $" | AI队列:{_taskQueue.GetStatusDescription()}";
            NotifyUser($"{gameQuests}{botPlan}", forceSpeak: true);
            return true;
        }

        // 3.6 Practical Gameplay Advisor & Bug Report Commands (0 token!)
        if (lower is "建议" or "攻略" or "玩法" or "玩法建议" or "今天干嘛" or "早报" or "tips" or "advice")
        {
            NotifyUser(GameAdvisor.BuildFullGameplayAdvice(_workerMemory), forceSpeak: true);
            return true;
        }

        if (lower is "种什么" or "最赚钱" or "赚钱作物" or "作物推荐" or "crops")
        {
            string cropMsg = GameAdvisor.BuildProfitableCropsAdvice(topN: 3);
            NotifyUser(string.IsNullOrEmpty(cropMsg) ? "当前季节暂无推荐露天作物" : cropMsg, forceSpeak: true);
            return true;
        }

        if (lower is "生日" or "谁生日" or "礼物" or "birthday" or "birthdays")
        {
            NotifyUser(GameAdvisor.BuildBirthdayQueryReport(_workerMemory), forceSpeak: true);
            return true;
        }

        if (lower is "收集包" or "社区中心" or "bundles" or "bundle")
        {
            NotifyUser(GameAdvisor.BuildBundlesQueryReport(_workerMemory), forceSpeak: true);
            return true;
        }

        if (lower is "交收集包" or "收集包献祭" or "献祭" or "去社区中心" or "deliverbundles")
        {
            var bundleTask = new DeliverBundlesSkill();
            _taskQueue.CancelAll(_botContext, bundleTask);
            NotifyUser($"收到，{bundleTask.Summary}", forceSpeak: false);
            return true;
        }

        if (lower is "敲晶球" or "砸晶球" or "捐博物馆" or "博物馆" or "去博物馆" or "geode" or "museum")
        {
            var museumTask = new GeodeAndMuseumSkill();
            _taskQueue.CancelAll(_botContext, museumTask);
            NotifyUser($"收到，{museumTask.Summary}", forceSpeak: false);
            return true;
        }

        if (lower is "送礼" or "生日送礼" or "送礼物" or "gift")
        {
            var giftTask = new SocializeSkill(SocialMode.BirthdayGift);
            _taskQueue.CancelAll(_botContext, giftTask);
            NotifyUser($"收到，{giftTask.Summary}", forceSpeak: false);
            return true;
        }

        if (lower is "逛酒吧" or "去酒吧" or "社交" or "逛街" or "聊天" or "social" or "saloon")
        {
            var socialTask = new SocializeSkill(SocialMode.TownHangout);
            _taskQueue.CancelAll(_botContext, socialTask);
            NotifyUser($"收到，{socialTask.Summary}", forceSpeak: false);
            return true;
        }

        if (lower is "目标" or "小目标" or "我的目标" or "goals")
        {
            NotifyUser(_workerMemory?.FormatPersonalGoalsSummary() ?? "目标未就绪", forceSpeak: true);
            return true;
        }

        if (lower is "继续" or "继续计划" or "继续任务" or "续做" or "resume")
        {
            var saved = _workerMemory?.GetSavedPlan();
            if (saved == null || saved.Count == 0)
            {
                NotifyUser("目前没有待恢复的未完成多步计划。", forceSpeak: true);
                return true;
            }

            var rebuilt = new List<(IBotTask Task, SavedPlanStep? Spec)>();
            foreach (SavedPlanStep step in saved)
            {
                IBotTask? t = DeepSeekClient.CreateTaskFromSavedStep(step, senderId, senderName);
                if (t != null)
                    rebuilt.Add((t, step));
            }

            if (rebuilt.Count == 0)
            {
                _workerMemory?.ClearSavedPlan();
                NotifyUser("保存的多步计划无法恢复，已清空。", forceSpeak: true);
                return true;
            }

            _taskQueue.CancelAll(_botContext, rebuilt[0].Task, rebuilt[0].Spec, preserveSavedPlan: false);
            if (rebuilt.Count > 1)
                _taskQueue.EnqueueRange(rebuilt.Skip(1), _botContext);
            else
                _taskQueue.SyncPersistentPlan(_botContext);

            string summary = string.Join(" -> ", rebuilt.Select((x, i) => $"[{i + 1}] {x.Task.Summary}"));
            NotifyUser($"收到！继续执行记住的多步计划：{summary}", forceSpeak: false);
            return true;
        }

        if (lower is "清空计划" or "忘掉计划" or "取消计划" or "clearplan")
        {
            _taskQueue.CancelAll(_botContext, preserveSavedPlan: false);
            _workerMemory?.ClearSavedPlan();
            NotifyUser("好的，已清空所有多步任务计划并原地待命。", forceSpeak: true);
            return true;
        }

        // 4. Instant Date / Game Days Query (0 token)
        if (lower is "day" or "date" or "天数" or "第几天" or "今天第几天" or "今天几号" or "日期" or "时间")
        {
            NotifyUser(WorldSnapshot.FormatDateSummary(), forceSpeak: true);
            return true;
        }

        // 5. Instant Come To Player ("@ai 过来") & Protect Player ("a 保护我")
        if (lower is "过来" or "来我这" or "来我这边" or "找我" or "来找我" or "跟我来" or "come" or "come here")
        {
            var comeTask = new ComeToPlayerTask(senderId, senderName);
            _taskQueue.CancelAll(_botContext, comeTask);
            NotifyUser($"收到，我现在跑去找 {senderName}！", forceSpeak: false);
            return true;
        }

        if (lower is "保护我" or "保护" or "护卫" or "保镖" or "当保镖" or "陪我" or "陪我下矿" or "陪我挖矿" or "protect")
        {
            var protectTask = new ProtectPlayerSkill(senderId, senderName);
            _taskQueue.CancelAll(_botContext, protectTask);
            NotifyUser($"收到！我将贴身保护 {senderName}，主动拦截击杀所有靠近的怪物！", forceSpeak: false);
            return true;
        }

        // 6. Instant Acquire Tool ("@ai 领鱼竿")
        if (lower is "领鱼竿" or "拿鱼竿" or "找鱼竿" or "去领鱼竿" or "获取鱼竿")
        {
            var toolTask = new AcquireToolSkill("fishingrod");
            _taskQueue.CancelAll(_botContext, toolTask);
            NotifyUser($"收到，{toolTask.Summary}", forceSpeak: false);
            return true;
        }

        // 7. Instant Farming shortcuts
        if (lower is "种地" or "去种地" or "种菜" or "农场干活")
        {
            var farmTask = new FarmSkill(FarmMode.All, 15);
            _taskQueue.CancelAll(_botContext, farmTask);
            NotifyUser($"收到，{farmTask.Summary}", forceSpeak: false);
            return true;
        }

        if (lower is "浇水" or "去浇水")
        {
            var waterTask = new FarmSkill(FarmMode.Water);
            _taskQueue.CancelAll(_botContext, waterTask);
            NotifyUser($"收到，{waterTask.Summary}", forceSpeak: false);
            return true;
        }

        if (lower is "鸡舍" or "维护鸡舍" or "喂鸡" or "照料动物" or "收蛋" or "畜棚" or "animals" or "coop")
        {
            var animalTask = new AnimalCareSkill();
            _taskQueue.CancelAll(_botContext, animalTask);
            NotifyUser($"收到，{animalTask.Summary}", forceSpeak: false);
            return true;
        }

        if (lower is "采野果" or "捡采集" or "巡游采集" or "野生采集" or "摇浆果" or "全图采集" or "forage")
        {
            var wildTask = new WildForageSkill();
            _taskQueue.CancelAll(_botContext, wildTask);
            NotifyUser($"收到，{wildTask.Summary}", forceSpeak: false);
            return true;
        }

        if (lower is "清理农场" or "清杂物" or "清理杂物" or "清农场" or "开荒" or "clearfarm")
        {
            var clearTask = new ClearFarmSkill(radius: 0);
            _taskQueue.CancelAll(_botContext, clearTask);
            NotifyUser($"收到，{clearTask.Summary}", forceSpeak: false);
            return true;
        }

        if (lower is "收菜" or "去收菜" or "收割")
        {
            var harvestTask = new FarmSkill(FarmMode.Harvest);
            _taskQueue.CancelAll(_botContext, harvestTask);
            NotifyUser($"收到，{harvestTask.Summary}", forceSpeak: false);
            return true;
        }

        // 7.5 Diversified Money-Making Plan, Independent Zone, Brewing & Persistent Daily Schedule (0 token!)
        if (lower is "赚钱计划" or "多样赚钱" or "多样赚钱计划" or "致富计划" or "moneyplan")
        {
            var planTask = new MoneyPlanSkill(activities: null, plantCount: 20, targetMachines: 4, addToSchedule: true);
            _taskQueue.CancelAll(_botContext, planTask);
            NotifyUser($"收到，{planTask.Summary}", forceSpeak: false);
            return true;
        }

        if (lower is "酿酒" or "晾酒" or "收酒" or "小桶" or "工匠" or "brew" or "brewing")
        {
            var brewTask = new BrewingSkill(setupMachines: true, targetMachines: 4, sellProducts: true, registerInSchedule: true);
            _taskQueue.CancelAll(_botContext, brewTask);
            NotifyUser($"收到，{brewTask.Summary}（并自动加入每日日程清单）", forceSpeak: false);
            return true;
        }

        if (lower is "独立种地" or "独立区种地" or "独立区开垦" or "独立开垦" or "自动选种" or "独立种植")
        {
            bool hasBrew = _workerMemory?.GetDailySchedule().Any(s => s.ActionType == DailyScheduleHelper.IdBrewing && s.Enabled) ?? false;
            if (_workerMemory != null)
                DailyScheduleHelper.AddPresetToSchedule(_workerMemory, DailyScheduleHelper.IdFarmZone, out _, plantCount: 20);
            var indepFarm = new FarmSkill(FarmMode.All, plantCount: 20, sellHarvest: false, useIndependentZone: true, preferBrewingCrops: hasBrew);
            _taskQueue.CancelAll(_botContext, indepFarm);
            NotifyUser($"收到，{indepFarm.Summary}（已自动加入每日日程清单，买种子前会先请示你）", forceSpeak: false);
            return true;
        }

        if (lower is "赚钱区配齐" or "赚钱区合成" or "独立区配齐" or "配齐设施" or "赚钱区设施" or "equipzone")
        {
            var equipTask = new EquipMoneyZoneSkill(targetMachines: 4, targetSprinklers: 4);
            _taskQueue.CancelAll(_botContext, equipTask);
            NotifyUser($"收到，{equipTask.Summary}", forceSpeak: false);
            return true;
        }

        if (lower is "独立区" or "作业区" or "我的独立区" or "zone")
        {
            var z = _workerMemory?.GetIndependentZone();
            if (z != null)
            {
                NotifyUser($"我的独立赚钱作业区：{z.FormatSummary()}（发 {_config.TriggerPrefix} 设独立区 可改到你当前站立位置）", forceSpeak: true);
            }
            else if (Game1.getFarm() is Farm f && _workerMemory != null)
            {
                var allocated = IndependentZoneHelper.EnsureIndependentZone(f, _workerMemory, Monitor);
                NotifyUser(allocated != null
                    ? $"已为你自动规划远离主屋的独立赚钱作业区：{allocated.FormatSummary()}"
                    : "暂未在农场找到足够大的空旷独立区，可站到心仪空地发 设独立区 手动指定！", forceSpeak: true);
            }
            return true;
        }

        if (lower is "设独立区" or "定独立区" or "指定独立区" or "setzone")
        {
            Farmer? sender = Game1.GetPlayer(senderId) ?? Game1.player;
            if (Game1.getFarm() is Farm f && _workerMemory != null && sender != null &&
                string.Equals(sender.currentLocation?.NameOrUniqueName, "Farm", StringComparison.OrdinalIgnoreCase))
            {
                var pinned = IndependentZoneHelper.PinZoneNearTile(f, sender.TilePoint, _workerMemory);
                if (pinned != null)
                    NotifyUser($"已将你脚下附近设为我的独立赚钱作业区：{pinned.FormatSummary()}", forceSpeak: true);
            }
            else
            {
                NotifyUser($"请先站在农场(Farm)的空地上再发 {_config.TriggerPrefix} 设独立区", forceSpeak: true);
            }
            return true;
        }

        if (lower is "日程" or "日程清单" or "每日日程" or "我的日程" or "schedule")
        {
            string autoFlag = _config.AutoRunDailySchedule ? "早起自动执行:开" : "早起自动执行:关";
            NotifyUser($"{_workerMemory?.FormatDailyScheduleText() ?? "日程为空"} | {autoFlag}", forceSpeak: true);
            return true;
        }

        if (lower is "清空日程" or "清除日程" or "clearschedule")
        {
            _workerMemory?.ClearDailySchedule();
            NotifyUser("已清空我的每日日程清单。", forceSpeak: true);
            return true;
        }

        if (lower is "跑日程" or "执行日程" or "开始日程" or "runschedule")
        {
            if (_workerMemory != null)
            {
                var tasks = DailyScheduleHelper.BuildExecutableTasksForToday(_workerMemory, includeAutoWaterFallback: false, allowAutoWater: _config.AutoWaterEveryMorning);
                if (tasks.Count == 0)
                {
                    NotifyUser($"今日日程暂无可执行项目。{_workerMemory.FormatDailyScheduleText()}", forceSpeak: true);
                }
                else
                {
                    _taskQueue.CancelAll(_botContext, tasks[0].Task);
                    for (int i = 1; i < tasks.Count; i++)
                        _taskQueue.Enqueue(tasks[i].Task, null, _botContext);
                    string desc = string.Join(" -> ", tasks.Select((t, i) => $"[{i + 1}]{t.Label}"));
                    NotifyUser($"收到！立即按顺序执行今日日程：{desc}", forceSpeak: false);
                }
            }
            return true;
        }

        // 8. Dedicated Chest Binding & Personal Tool Ownership Commands (0 token!)
        if (lower is "设作物箱" or "绑定作物箱" or "指定作物箱" or "作物箱" or "setcropchest")
        {
            Farmer? sender = Game1.GetPlayer(senderId) ?? Game1.player;
            var found = WorkerMemory.FindChestNearPlayer(sender) ?? WorkerMemory.FindChestNearPlayer(Game1.player);
            if (found.HasValue && _workerMemory != null)
            {
                _workerMemory.SetCropChest(found.Value.LocationName, found.Value.Tile);
                NotifyUser($"已绑定专门放作物的箱子：{LocationGraph.FormatDisplayName(found.Value.LocationName)} ({found.Value.Tile.X},{found.Value.Tile.Y})，以后熟了的作物都放这里！", forceSpeak: true);
            }
            else
            {
                NotifyUser($"你面前 2 格内没找到玩家箱子，请站到专门放作物的箱子旁边再发 {_config.TriggerPrefix} 设作物箱", forceSpeak: true);
            }
            return true;
        }

        if (lower is "设工具箱" or "绑定工具箱" or "指定工具箱" or "工具箱" or "settoolchest")
        {
            Farmer? sender = Game1.GetPlayer(senderId) ?? Game1.player;
            var found = WorkerMemory.FindChestNearPlayer(sender) ?? WorkerMemory.FindChestNearPlayer(Game1.player);
            if (found.HasValue && _workerMemory != null)
            {
                _workerMemory.SetPersonalToolChest(found.Value.LocationName, found.Value.Tile);
                NotifyUser($"已绑定我的专属工具箱：{LocationGraph.FormatDisplayName(found.Value.LocationName)} ({found.Value.Tile.X},{found.Value.Tile.Y})，我只在这里存取我自己的工具，绝不拿别人的！", forceSpeak: true);
            }
            else
            {
                NotifyUser($"你面前 2 格内没找到玩家箱子，请站到给我的工具箱旁再发 {_config.TriggerPrefix} 设工具箱（不设则默认用我小屋里的箱子）", forceSpeak: true);
            }
            return true;
        }

        if (lower is "做作物箱" or "造作物箱" or "建作物箱")
        {
            var t = new BuildOwnChestSkill(OwnChestRole.CropChest);
            _taskQueue.CancelAll(_botContext, t);
            NotifyUser($"收到，{t.Summary}", forceSpeak: false);
            return true;
        }

        if (lower is "做工具箱" or "造工具箱" or "建工具箱")
        {
            var t = new BuildOwnChestSkill(OwnChestRole.PersonalToolChest);
            _taskQueue.CancelAll(_botContext, t);
            NotifyUser($"收到，{t.Summary}", forceSpeak: false);
            return true;
        }

        if (lower is "做箱子" or "造箱子" or "建箱子")
        {
            var t = new BuildOwnChestSkill(OwnChestRole.GeneralResourceChest);
            _taskQueue.CancelAll(_botContext, t);
            NotifyUser($"收到，{t.Summary}", forceSpeak: false);
            return true;
        }

        if (lower is "存工具" or "放工具" or "收工具" or "storetools")
        {
            var storeTask = new ChestSkill(null, ChestDepositMode.StoreOwnTools);
            _taskQueue.CancelAll(_botContext, storeTask);
            NotifyUser($"收到，{storeTask.Summary}", forceSpeak: false);
            return true;
        }

        if (lower is "取工具" or "拿工具" or "取回工具" or "retrievetools")
        {
            var retTask = new ChestSkill(null, ChestDepositMode.RetrieveOwnTools);
            _taskQueue.CancelAll(_botContext, retTask);
            NotifyUser($"收到，{retTask.Summary}", forceSpeak: false);
            return true;
        }

        if (lower is "存作物" or "放作物")
        {
            var cropChestTask = new ChestSkill("Farm", ChestDepositMode.CropsOnly);
            _taskQueue.CancelAll(_botContext, cropChestTask);
            NotifyUser($"收到，{cropChestTask.Summary}", forceSpeak: false);
            return true;
        }

        if (lower is "领礼包" or "拆礼包" or "新手礼包" or "claimgift")
        {
            var giftTask = new ClaimStarterGiftTask();
            _taskQueue.CancelAll(_botContext, giftTask);
            NotifyUser($"收到，{giftTask.Summary}", forceSpeak: false);
            return true;
        }

        if (lower is "怪物统计" or "杀怪统计" or "杀怪进度" or "公会任务" or "怪物图鉴" or "怪物列表" or "monsters" or "slayer")
        {
            string report = MonsterCatalog.BuildMonsterStatsReport(_workerMemory, Monitor);
            NotifyUser(report, forceSpeak: true);
            return true;
        }

        if (lower is "人物" or "人物信息" or "人物档案" or "保存人物" or "保存档案" or "profile")
        {
            _workerMemory?.SyncOwnedToolsFromInventory();
            string profileTxt = _workerMemory?.FormatCharacterProfileText() ?? "无档案";
            NotifyUser($"已保存人物档案 | {profileTxt}", forceSpeak: true);
            return true;
        }

        if (lower is "我的工具" or "工具账本" or "工具记录" or "mytools")
        {
            _workerMemory?.SyncOwnedToolsFromInventory();
            NotifyUser(_workerMemory?.FormatSummaryText() ?? "无记录", forceSpeak: true);
            return true;
        }

        // 9. Instant Organize / Sort Player Chests near Workbench (0 token!)
        if (lower is "整理箱子" or "分类箱子" or "理箱子" or "整理仓库" or "帮我整理箱子" or "sort" or "organize")
        {
            var sortTask = new OrganizeChestsSkill(location: null, senderPlayerId: senderId);
            _taskQueue.CancelAll(_botContext, sortTask);
            NotifyUser($"收到，{sortTask.Summary}", forceSpeak: false);
            return true;
        }

        // 10. Instant Deposit General Chests (AI's own bag -> chests)
        if (lower is "存箱子" or "放箱子" or "存东西" or "chest" or "deposit")
        {
            var chestTask = new ChestSkill(_config.PreferredChestMap);
            _taskQueue.CancelAll(_botContext, chestTask);
            NotifyUser($"收到，{chestTask.Summary}", forceSpeak: false);
            return true;
        }

        // 11. Instant Restock Food (Seaweed / Joja Cola / player-allowed foods from Farm/Home chests) & Mine Camp Tent setup!
        if (lower is "拿食物" or "补食物" or "补给" or "拿海草" or "拿可乐" or "拿绿藻" or "restock" or "food")
        {
            var foodTask = new RestockFoodSkill();
            _taskQueue.CancelAll(_botContext, foodTask);
            NotifyUser($"收到，{foodTask.Summary}", forceSpeak: false);
            return true;
        }

        // 11b. Instant live inventory & best-tool query, diet list query, and no-space eat/drink shortcuts (e.g. "a 喝鳟鱼汤", "a 吃海草")!
        if (lower is "背包" or "我的背包" or "最强工具" or "我的装备" or "bag" or "inventory" or "tools")
        {
            NotifyUser(_workerMemory?.FormatLiveInventorySummary() ?? "背包未就绪", forceSpeak: true);
            return true;
        }

        if (lower is "饮食" or "饮食清单" or "菜单" or "口粮" or "diet")
        {
            NotifyUser(_workerMemory?.FormatDietSummary() ?? "饮食清单未就绪", forceSpeak: true);
            return true;
        }

        if (lower is "清空食物" or "重置饮食" or "只吃海草" or "cleardiet")
        {
            _workerMemory?.ClearCustomAllowedFoods();
            RestockFoodSkill.SyncCustomAllowedFoods(_workerMemory?.GetCustomAllowedFoods());
            NotifyUser("已重置自动饮食清单为默认（海草、Joja可乐；随时可发 a 吃/喝 <食物名> 吃指定食物）", forceSpeak: true);
            return true;
        }

        if (lower is "施肥" or "给地施肥" or "做肥料" or "制作肥料" or "肥料" or "fertilize")
        {
            var fertTask = new FertilizeFarmSkill(preferredFertilizer: null, independentZoneOnly: false, autoCraftMore: true);
            _taskQueue.CancelAll(_botContext, fertTask);
            NotifyUser($"收到，{fertTask.Summary}", forceSpeak: false);
            return true;
        }

        if (lower is "独立区施肥" or "给独立区施肥")
        {
            var fertTask = new FertilizeFarmSkill(preferredFertilizer: null, independentZoneOnly: true, autoCraftMore: true);
            _taskQueue.CancelAll(_botContext, fertTask);
            NotifyUser($"收到，{fertTask.Summary}", forceSpeak: false);
            return true;
        }

        // No-space direct eat/drink shortcuts: "a 喝鳟鱼汤", "a 吃沙拉", "a 吃海草", "a 喝可乐"
        if ((body.StartsWith("吃") || body.StartsWith("喝")) && body.Length >= 2 && !body.Contains(' '))
        {
            string foodTarget = body.Substring(1).Trim();
            if (!string.IsNullOrEmpty(foodTarget) && foodTarget is not "东西" and not "饭" and not "点东西")
            {
                var eatTask = new EatFoodSkill(foodTarget, count: 1, addToAutoDiet: false);
                _taskQueue.CancelAll(_botContext, eatTask);
                NotifyUser($"收到，马上{eatTask.Summary}！", forceSpeak: false);
                return true;
            }
        }

        if (lower is "矿洞搭帐篷" or "矿洞放床" or "矿洞露营" or "矿洞睡觉点" or "搭帐篷" or "minecamp" or "tent")
        {
            var campTask = new SetupMineCampSkill();
            _taskQueue.CancelAll(_botContext, campTask);
            NotifyUser($"收到，{campTask.Summary}", forceSpeak: false);
            return true;
        }

        string[] parts = body.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        string verb = parts[0].ToLowerInvariant();

        switch (verb)
        {
            case "ping":
            {
                string map = Game1.currentLocation?.NameOrUniqueName ?? "Unknown";
                Point tile = Game1.player?.TilePoint ?? Point.Zero;
                string mode = Context.IsMainPlayer ? "主机/单人" : "客机";
                string focus = VirtualPlayer.IsWindowActive ? "前台" : "后台运行";
                NotifyUser($"pong! {map}({tile.X},{tile.Y}) | {mode} | {focus} | 任务:{_taskQueue.GetStatusDescription()}", forceSpeak: true);
                return true;
            }

            case "status":
            case "状态":
            {
                var p = Game1.player;
                string map = Game1.currentLocation?.NameOrUniqueName ?? "Unknown";
                Point tile = p?.TilePoint ?? Point.Zero;
                int totalDays = Game1.Date.TotalDays + 1;
                string dateTag = $"Y{Game1.year}{WorldSnapshot.GetSeasonZh(Game1.currentSeason)}{Game1.dayOfMonth}日(第{totalDays}天)";
                NotifyUser(
                    $"{dateTag} | {map}({tile.X},{tile.Y}) 血:{p?.health}/{p?.maxHealth} 体:{(int)(p?.Stamina ?? 0)}/{p?.MaxStamina} 钱:{p?.Money:N0}g 空位:{p?.freeSpotsInInventory()} | {_taskQueue.GetStatusDescription()}",
                    forceSpeak: true);
                return true;
            }

            case "token":
            case "tokens":
            case "用量":
            {
                NotifyUser(_tokenTracker?.GetSummaryText() ?? "无统计数据", forceSpeak: true);
                return true;
            }

            case "silent":
            case "静音":
            case "静默":
            {
                if (parts.Length >= 2)
                {
                    string v = parts[1].ToLowerInvariant();
                    _config.SilentMode = v is "on" or "true" or "1" or "开";
                    Helper.WriteConfig(_config);
                }
                else
                {
                    _config.SilentMode = !_config.SilentMode;
                    Helper.WriteConfig(_config);
                }
                NotifyUser($"静默模式已{(_config.SilentMode ? "开启(干活不说话)" : "关闭(会播报进度)")}", forceSpeak: true);
                return true;
            }

            case "自动浇水":
            case "早起浇水":
            case "autowater":
            {
                if (parts.Length >= 2)
                {
                    string v = parts[1].ToLowerInvariant();
                    _config.AutoWaterEveryMorning = v is "on" or "true" or "1" or "开" or "开启";
                }
                else
                {
                    _config.AutoWaterEveryMorning = !_config.AutoWaterEveryMorning;
                }
                Helper.WriteConfig(_config);
                NotifyUser($"每天早上自动浇水已{(_config.AutoWaterEveryMorning ? "开启" : "关闭")}", forceSpeak: true);
                return true;
            }

            case "emoji":
            case "表情":
            case "emote":
            {
                if (parts.Length >= 2)
                {
                    string v = parts[1].ToLowerInvariant();
                    _config.EnableSocialEmotes = v is "on" or "true" or "1" or "开" or "开启";
                }
                else
                {
                    _config.EnableSocialEmotes = !_config.EnableSocialEmotes;
                }
                Helper.WriteConfig(_config);
                NotifyUser($"互动 Emoji 表情已{(_config.EnableSocialEmotes ? "开启(浇水/遇人会发表情)" : "关闭")}", forceSpeak: true);
                return true;
            }

            case "矿透":
            case "透视":
            case "predictor":
            {
                if (parts.Length >= 2)
                {
                    string v = parts[1].ToLowerInvariant();
                    _config.EnableMinePredictor = v is "on" or "true" or "1" or "开" or "开启";
                    Helper.WriteConfig(_config);
                }
                else
                {
                    _config.EnableMinePredictor = !_config.EnableMinePredictor;
                    Helper.WriteConfig(_config);
                }
                string modTag = MinePredictorHelper.IsPredictorModInstalled ? "已联动 Predictor 模组" : "内置确定性预测引擎";
                NotifyUser($"矿洞 Predictor 矿透预测已{(_config.EnableMinePredictor ? $"开启({modTag}，一镐破梯速刷层+精准挖资源)" : "关闭")}", forceSpeak: true);
                return true;
            }

            case "避怪":
            case "避战":
            case "挖矿避怪":
            case "avoidcombat":
            {
                if (parts.Length >= 2)
                {
                    string v = parts[1].ToLowerInvariant();
                    _config.MineAvoidCombat = v is "on" or "true" or "1" or "开" or "开启";
                }
                else
                {
                    _config.MineAvoidCombat = !_config.MineAvoidCombat;
                }
                Helper.WriteConfig(_config);
                NotifyUser($"挖矿智能避战模式已{(_config.MineAvoidCombat ? "开启(有矿尽量清怪全挖，没矿/低血/推层直接避战切层保命)" : "关闭(全程常规遇怪走A)")}", forceSpeak: true);
                return true;
            }

            case "复盘":
            case "异常复盘":
            case "自主变通":
            case "自动变通":
            case "recovery":
            {
                if (parts.Length >= 2)
                {
                    string v = parts[1].ToLowerInvariant();
                    _config.EnableAutoFailureRecovery = v is "on" or "true" or "1" or "开" or "开启";
                }
                else
                {
                    _config.EnableAutoFailureRecovery = !_config.EnableAutoFailureRecovery;
                }
                Helper.WriteConfig(_config);
                NotifyUser(
                    $"异常复盘与自主变通已{(_config.EnableAutoFailureRecovery ? $"开启(遇任务失败将调用 DeepSeek 分析根因并尝试替代方案，连续上限 {Math.Clamp(_config.MaxAutoRecoveryAttempts, 1, 5)} 次)" : "关闭(失败后直接汇报停止)")}",
                    forceSpeak: true);
                return true;
            }

            case "吃":
            case "喝":
            case "eat":
            case "drink":
            {
                if (parts.Length < 2)
                {
                    NotifyUser($"用法：{_config.TriggerPrefix} 吃/喝 <食物名> [数量]（如：{_config.TriggerPrefix} 喝 鳟鱼汤 / {_config.TriggerPrefix} 吃 沙拉 2）", forceSpeak: true);
                    return true;
                }

                int eatQty = 1;
                var nameParts = new List<string>();
                for (int i = 1; i < parts.Length; i++)
                {
                    if (i == parts.Length - 1 && int.TryParse(parts[i], out int q) && q >= 1 && q <= 20)
                    {
                        eatQty = q;
                        continue;
                    }
                    nameParts.Add(parts[i]);
                }
                string foodName = string.Join(' ', nameParts).Trim();
                if (string.IsNullOrEmpty(foodName))
                {
                    NotifyUser($"请指定要吃/喝的食物名，例如：{_config.TriggerPrefix} 喝 鳟鱼汤", forceSpeak: true);
                    return true;
                }

                var eatTask = new EatFoodSkill(foodName, eatQty, addToAutoDiet: false);
                _taskQueue.CancelAll(_botContext, eatTask);
                NotifyUser($"收到，马上{eatTask.Summary}！", forceSpeak: false);
                return true;
            }

            case "允许吃":
            case "可以吃":
            case "加食物":
            case "addfood":
            {
                if (parts.Length < 2 || _workerMemory == null)
                {
                    NotifyUser($"用法：{_config.TriggerPrefix} 允许吃 <食物名>（如：{_config.TriggerPrefix} 允许吃 鳟鱼汤）", forceSpeak: true);
                    return true;
                }
                string foodName = string.Join(' ', parts.Skip(1)).Trim();
                bool added = _workerMemory.AddCustomAllowedFood(foodName);
                RestockFoodSkill.SyncCustomAllowedFoods(_workerMemory.GetCustomAllowedFoods());
                NotifyUser(added
                    ? $"已把【{foodName}】加入自动饮食清单！以后掉血/掉体力也会自动吃它并从箱子补给。{_workerMemory.FormatDietSummary()}"
                    : $"【{foodName}】已经在自动饮食清单里啦！{_workerMemory.FormatDietSummary()}", forceSpeak: true);
                return true;
            }

            case "删食物":
            case "不吃":
            case "禁止吃":
            case "removefood":
            {
                if (parts.Length < 2 || _workerMemory == null)
                {
                    NotifyUser($"用法：{_config.TriggerPrefix} 删食物 <食物名>", forceSpeak: true);
                    return true;
                }
                string foodName = string.Join(' ', parts.Skip(1)).Trim();
                bool removed = _workerMemory.RemoveCustomAllowedFood(foodName);
                RestockFoodSkill.SyncCustomAllowedFoods(_workerMemory.GetCustomAllowedFoods());
                NotifyUser(removed
                    ? $"已从自动饮食清单移除【{foodName}】！{_workerMemory.FormatDietSummary()}"
                    : $"自定义饮食清单里没找到【{foodName}】。{_workerMemory.FormatDietSummary()}", forceSpeak: true);
                return true;
            }

            case "施肥":
            case "制作肥料":
            case "做肥料":
            case "肥料":
            case "fertilize":
            {
                string? fertName = null;
                int minCraft = 0;
                bool zoneOnly = false;
                var nameToks = new List<string>();
                for (int i = 1; i < parts.Length; i++)
                {
                    string tok = parts[i].Trim();
                    if (tok is "独立区" or "zone")
                    {
                        zoneOnly = true;
                        continue;
                    }
                    if (int.TryParse(tok, out int q) && q >= 1 && q <= 200)
                    {
                        minCraft = q;
                        continue;
                    }
                    nameToks.Add(tok);
                }
                if (nameToks.Count > 0)
                    fertName = string.Join(' ', nameToks);

                var fertTask = new FertilizeFarmSkill(fertName, zoneOnly, autoCraftMore: true, minCraft);
                _taskQueue.CancelAll(_botContext, fertTask);
                NotifyUser($"收到，{fertTask.Summary}", forceSpeak: false);
                return true;
            }

            case "报bug":
            case "bug":
            case "导出日志":
            case "日志":
            case "bugreport":
            {
                string desc = parts.Length >= 2 ? string.Join(' ', parts.Skip(1)) : "玩家手动导出诊断现场";
                string? reportPath = _sessionLogger?.ExportBugReport(desc, _botContext);
                if (!string.IsNullOrEmpty(reportPath))
                {
                    string fileName = Path.GetFileName(reportPath);
                    NotifyUser($"已生成脱敏 Bug 诊断报告：Mods/DeepSeekWorker/logs/{fileName}（发给开发者可直接对照现场日志修复）", forceSpeak: true);
                }
                else
                {
                    NotifyUser("导出 Bug 诊断报告失败，请查看 SMAPI 控制台日志。", forceSpeak: true);
                }
                return true;
            }

            case "话量":
            case "话痨":
            case "播报":
            case "chatter":
            {
                if (parts.Length >= 2)
                {
                    string v = parts[1].ToLowerInvariant();
                    _config.ChatterLevel = v switch
                    {
                        "0" or "静" or "安静" or "关" or "off" or "quiet" => 0,
                        "2" or "多" or "详细" or "话多" or "high" or "verbose" => 2,
                        _ => 1
                    };
                }
                else
                {
                    _config.ChatterLevel = (_config.ChatterLevel + 1) % 3;
                }
                Helper.WriteConfig(_config);
                string lvlName = _config.ChatterLevel switch
                {
                    0 => "安静(关闭主动早晚播报)",
                    2 => "详细(早报附完整赚钱作物榜与收集包缺口)",
                    _ => "正常(简洁实用的生日查库存/任务/玩法提醒)"
                };
                NotifyUser($"主动播报话量已设为：{lvlName}", forceSpeak: true);
                return true;
            }

            case "自动陪矿":
            case "陪矿":
            case "automine":
            {
                if (parts.Length >= 2)
                {
                    string v = parts[1].ToLowerInvariant();
                    _config.AutoAccompanyMine = v is "on" or "true" or "1" or "开" or "开启";
                }
                else
                {
                    _config.AutoAccompanyMine = !_config.AutoAccompanyMine;
                }
                _userExplicitlyStoppedMineFollow = false;
                Helper.WriteConfig(_config);
                NotifyUser($"空闲自动陪下矿护航已{(_config.AutoAccompanyMine ? "开启(我空闲时看到你进矿洞会自动来护航)" : "关闭")}", forceSpeak: true);
                return true;
            }

            case "花钱审批":
            case "花钱审核":
            case "审批":
            case "spendapproval":
            {
                if (parts.Length >= 2)
                {
                    string v = parts[1].ToLowerInvariant();
                    _config.RequireSpendingApproval = v is "on" or "true" or "1" or "开" or "开启";
                }
                else
                {
                    _config.RequireSpendingApproval = !_config.RequireSpendingApproval;
                }
                Helper.WriteConfig(_config);
                NotifyUser($"花钱前人工审批已{(_config.RequireSpendingApproval ? "开启(花钱前先发请示等 a 同意)" : "关闭(升级工具/买种子/买鱼竿/敲晶球直接办理并报备花销)")}", forceSpeak: true);
                return true;
            }

            case "自主游玩":
            case "自己玩":
            case "自由活动":
            case "autoplay":
            {
                if (parts.Length >= 2)
                {
                    string v = parts[1].ToLowerInvariant();
                    _config.EnableAutonomousPlay = v is "on" or "true" or "1" or "开" or "开启";
                }
                else
                {
                    _config.EnableAutonomousPlay = !_config.EnableAutonomousPlay;
                }
                _userExplicitlyStoppedMineFollow = false;
                _idleAutonomousTicks = 0;
                Helper.WriteConfig(_config);
                NotifyUser($"空闲自主游玩已{(_config.EnableAutonomousPlay ? "开启(空闲时会结合小目标和天气自己找事玩)" : "关闭(干完活原地待命)")}", forceSpeak: true);
                return true;
            }

            case "help":
            case "帮助":
            {
                string p = _config.TriggerPrefix;
                NotifyUser(
                    $"前缀[{p}] 0Token指令: 建议 / 种什么 / 生日 / 任务 / 收集包 / 交收集包 / 敲晶球 / 捐博物馆 / 送礼 / 逛酒吧 / 目标 / 自主游玩 / 花钱审批 / 自动陪矿 / 报bug / 话量 / 吃/喝 <食物> / 施肥 / 背包 / 合成 <物品> / 赚钱计划 / 酿酒 / 日程 / 复盘 / 过来 / 保护我 / 回家 / 停 / 推矿 / 多环境钓鱼 / 整理箱子 / 鸡舍 / 巡游采集 / 升级工具 / token",
                    forceSpeak: true);
                return true;
            }

            case "合成":
            case "制作":
            case "工作台合成":
            case "craft":
            case "#craft":
            {
                if (parts.Length < 2)
                {
                    NotifyUser($"用法：{_config.TriggerPrefix} 合成 <物品名> [数量]（如：{_config.TriggerPrefix} 合成 小桶 3 / {_config.TriggerPrefix} 合成 优质洒水器 2 / {_config.TriggerPrefix} 合成 稻草人），或发 {_config.TriggerPrefix} 赚钱区配齐 一键在工作台配齐独立赚钱区设施！", forceSpeak: true);
                    return true;
                }

                bool deploy = true;
                int qty = 1;
                var nameTokens = new List<string>();
                for (int i = 1; i < parts.Length; i++)
                {
                    string tok = parts[i].Trim();
                    if (tok is "不放" or "放包里" or "不摆放" or "bag")
                    {
                        deploy = false;
                        continue;
                    }
                    if (int.TryParse(tok, out int parsedQty) && parsedQty >= 1 && parsedQty <= 30 && i == parts.Length - 1)
                    {
                        qty = parsedQty;
                        continue;
                    }
                    nameTokens.Add(tok);
                }

                string itemQuery = string.Join(' ', nameTokens).Trim();
                if (string.IsNullOrEmpty(itemQuery))
                {
                    NotifyUser($"请提供要合成的物品名称，例如：{_config.TriggerPrefix} 合成 小桶 2", forceSpeak: true);
                    return true;
                }

                var craftTask = new CraftItemSkill(itemQuery, qty, deployToMoneyZone: deploy, autoGatherMissing: true);
                _taskQueue.CancelAll(_botContext, craftTask);
                NotifyUser($"收到，{craftTask.Summary}", forceSpeak: false);
                return true;
            }

            case "赚钱计划":
            case "多样赚钱":
            case "致富计划":
            case "#moneyplan":
            {
                var acts = parts.Skip(1).ToList();
                var planTask = new MoneyPlanSkill(acts, plantCount: 20, targetMachines: 4, addToSchedule: true);
                _taskQueue.CancelAll(_botContext, planTask);
                NotifyUser($"收到，{planTask.Summary}", forceSpeak: false);
                return true;
            }

            case "独立种地":
            case "独立区种地":
            case "独立开垦":
            {
                int cnt = parts.Length >= 2 && int.TryParse(parts[1], out int n) ? Math.Clamp(n, 4, 40) : 20;
                bool hasBrew = _workerMemory?.GetDailySchedule().Any(s => s.ActionType == DailyScheduleHelper.IdBrewing && s.Enabled) ?? false;
                if (_workerMemory != null)
                    DailyScheduleHelper.AddPresetToSchedule(_workerMemory, DailyScheduleHelper.IdFarmZone, out _, plantCount: cnt);
                var indepFarm = new FarmSkill(FarmMode.All, plantCount: cnt, sellHarvest: false, useIndependentZone: true, preferBrewingCrops: hasBrew);
                _taskQueue.CancelAll(_botContext, indepFarm);
                NotifyUser($"收到，{indepFarm.Summary}（已加入每日日程）", forceSpeak: false);
                return true;
            }

            case "加日程":
            case "添加日程":
            case "addschedule":
            {
                if (parts.Length >= 2 && _workerMemory != null)
                {
                    var added = new List<string>();
                    foreach (string tok in parts.Skip(1))
                    {
                        if (DailyScheduleHelper.AddPresetToSchedule(_workerMemory, tok, out DailyScheduleItem? created) && created != null)
                            added.Add(created.TitleZh);
                    }
                    if (added.Count > 0)
                        NotifyUser($"已加入每日日程：{string.Join("、", added)} | {_workerMemory.FormatDailyScheduleText()}", forceSpeak: true);
                    else
                        NotifyUser($"未识别项目，可添加：酿酒 / 喂鸡 / 种地 / 浇水 / 采集 / 钓鱼（例：{_config.TriggerPrefix} 加日程 酿酒 喂鸡 种地）", forceSpeak: true);
                }
                else
                {
                    NotifyUser($"用法：{_config.TriggerPrefix} 加日程 <酿酒|喂鸡|种地|浇水|采集|钓鱼>", forceSpeak: true);
                }
                return true;
            }

            case "删日程":
            case "删除日程":
            case "移除日程":
            case "delschedule":
            {
                if (parts.Length >= 2 && _workerMemory != null)
                {
                    string q = string.Join(' ', parts.Skip(1));
                    if (_workerMemory.RemoveScheduleItem(q, out string title))
                        NotifyUser($"已从每日日程删除【{title}】 | {_workerMemory.FormatDailyScheduleText()}", forceSpeak: true);
                    else
                        NotifyUser($"未找到日程【{q}】 | {_workerMemory.FormatDailyScheduleText()}", forceSpeak: true);
                }
                else
                {
                    NotifyUser($"用法：{_config.TriggerPrefix} 删日程 <序号或名称>", forceSpeak: true);
                }
                return true;
            }

            case "自动日程":
            case "autoschedule":
            {
                if (parts.Length >= 2)
                {
                    string v = parts[1].ToLowerInvariant();
                    _config.AutoRunDailySchedule = v is "on" or "true" or "1" or "开" or "开启";
                }
                else
                {
                    _config.AutoRunDailySchedule = !_config.AutoRunDailySchedule;
                }
                Helper.WriteConfig(_config);
                NotifyUser($"每日早起自动执行日程清单已{(_config.AutoRunDailySchedule ? "开启" : "关闭")}", forceSpeak: true);
                return true;
            }

            case "#forage":
            case "巡游":
            {
                string? map = parts.Length >= 2 ? parts[1] : null;
                var task = new WildForageSkill(map);
                _taskQueue.CancelAll(_botContext, task);
                NotifyUser($"收到，{task.Summary}", forceSpeak: false);
                return true;
            }

            case "#animals":
            case "#coop":
            {
                var task = new AnimalCareSkill();
                _taskQueue.CancelAll(_botContext, task);
                NotifyUser($"收到，{task.Summary}", forceSpeak: false);
                return true;
            }

            case "#tool":
            {
                string tool = parts.Length >= 2 ? parts[1] : "fishingrod";
                var task = new AcquireToolSkill(tool);
                _taskQueue.CancelAll(_botContext, task);
                NotifyUser($"收到，{task.Summary}", forceSpeak: false);
                return true;
            }

            case "清理":
            case "清理农场":
            case "#clear":
            {
                int radius = parts.Length >= 2 && int.TryParse(parts[1], out int r) ? r : 0;
                var task = new ClearFarmSkill(radius);
                _taskQueue.CancelAll(_botContext, task);
                NotifyUser($"收到，{task.Summary}", forceSpeak: false);
                return true;
            }

            case "#farm":
            {
                string modeStr = parts.Length >= 2 ? parts[1].ToLowerInvariant() : "all";
                FarmMode mode = modeStr switch
                {
                    "harvest" => FarmMode.Harvest,
                    "water" => FarmMode.Water,
                    "plant" => FarmMode.Plant,
                    _ => FarmMode.All
                };
                int count = parts.Length >= 3 && int.TryParse(parts[2], out int c) ? c : 15;
                var task = new FarmSkill(mode, count);
                _taskQueue.CancelAll(_botContext, task);
                NotifyUser($"收到，{task.Summary}", forceSpeak: false);
                return true;
            }

            case "升级工具":
            case "升级":
            case "#upgrade":
            {
                string tool = parts.Length >= 2 ? parts[1] : "auto";
                var task = new UpgradeToolSkill(tool, approvedToSpend: false);
                _taskQueue.CancelAll(_botContext, task);
                NotifyUser($"收到，{task.Summary}（需花钱前会先问你）", forceSpeak: false);
                return true;
            }

            case "赚钱":
            case "#earn":
            {
                int targetGold = parts.Length >= 2 && int.TryParse(parts[1], out int g) ? g : (Game1.player?.Money ?? 0) + 2000;
                var task = new EarnMoneySkill(targetGold, "攒钱");
                _taskQueue.CancelAll(_botContext, task);
                NotifyUser($"收到，{task.Summary}", forceSpeak: false);
                return true;
            }

            case "move":
            case "走":
            {
                if (parts.Length >= 3 && Game1.player != null)
                {
                    Point cur = Game1.player.TilePoint;
                    if (TryParseCoordToken(parts[1], cur.X, out int tx) && TryParseCoordToken(parts[2], cur.Y, out int ty))
                    {
                        var task = new MoveToTileTask(new Point(tx, ty));
                        _taskQueue.CancelAll(_botContext, task);
                        NotifyUser($"收到，{task.Summary}", forceSpeak: false);
                        return true;
                    }
                }
                NotifyUser($"用法: {_config.TriggerPrefix} move <x> <y> 或 move +3 -2", forceSpeak: true);
                return true;
            }

            case "goto":
            case "去":
            {
                if (parts.Length >= 2)
                {
                    var task = new TravelToLocationTask(parts[1]);
                    _taskQueue.CancelAll(_botContext, task);
                    NotifyUser($"收到，{task.Summary}", forceSpeak: false);
                    return true;
                }
                return false;
            }

            case "#gather":
            {
                string target = parts.Length >= 2 ? parts[1] : "wood";
                int amount = parts.Length >= 3 && int.TryParse(parts[2], out int a) ? a : 20;
                string? map = parts.Length >= 4 ? parts[3] : null;
                var task = new GatherSkill(target, amount, map);
                _taskQueue.CancelAll(_botContext, task);
                NotifyUser($"收到，{task.Summary}", forceSpeak: false);
                return true;
            }

            case "保护":
            case "护卫":
            case "陪伴":
            case "protect":
            {
                string who = parts.Length >= 2 ? string.Join(' ', parts.Skip(1)).Trim() : senderName;
                bool isSelf = string.IsNullOrEmpty(who) || who is "我" or "me" || string.Equals(who, senderName, StringComparison.OrdinalIgnoreCase);
                long targetId = isSelf ? senderId : 0;
                string displayName = isSelf ? senderName : who;
                var task = new ProtectPlayerSkill(targetId, displayName);
                _taskQueue.CancelAll(_botContext, task);
                NotifyUser($"收到！我将贴身保护 {displayName}，主动拦截击杀所有靠近的怪物！", forceSpeak: false);
                return true;
            }

            case "推矿":
            case "多层挖矿":
            case "挖矿攻略":
            case "#push":
            {
                int deepest = MineSkill.GetUnlockedMineDepth();
                int defaultGoal = Math.Min(120, ((deepest / 10) + 1) * 10);
                if (defaultGoal <= deepest) defaultGoal = Math.Min(120, defaultGoal + 10);
                int pushTarget = parts.Length >= 2 && int.TryParse(parts[1], out int pt) ? Math.Clamp(pt, 5, 120) : defaultGoal;
                var task = new MineSkill("any", 0, 50, pushToFloor: pushTarget);
                var spec = new SavedPlanStep
                {
                    ToolName = "mine",
                    ArgsJson = $"{{\"target_ore\":\"any\",\"push_to_floor\":{pushTarget}}}",
                    Summary = task.Summary
                };
                _taskQueue.CancelAll(_botContext, task, spec);
                NotifyUser($"收到，{task.Summary}（自动开电梯/领每10层宝箱/避战保命速推）", forceSpeak: false);
                return true;
            }

            case "#mine":
            {
                string ore = parts.Length >= 2 ? parts[1] : "any";
                int level = parts.Length >= 3 && int.TryParse(parts[2], out int lv) ? lv : 0;
                int count = parts.Length >= 4 && int.TryParse(parts[3], out int cnt) ? cnt : 20;
                var task = new MineSkill(ore, level, count);
                _taskQueue.CancelAll(_botContext, task);
                NotifyUser($"收到，{task.Summary}", forceSpeak: false);
                return true;
            }

            case "炸鱼":
            case "多环境炸鱼":
            case "买水雷炸鱼":
            case "#blast":
            {
                int count = parts.Length >= 2 && int.TryParse(parts[1], out int cnt) ? cnt : 4;
                string? map = parts.Length >= 3 ? parts[2] : (parts.Length == 2 && !int.TryParse(parts[1], out _) ? parts[1] : "multi");
                var task = new BlastFishSkill(location: map, blastCount: count, buyQuantity: BlastFishSkill.MinimumWaterMinePurchase);
                _taskQueue.CancelAll(_botContext, task);
                NotifyUser($"收到，{task.Summary}", forceSpeak: false);
                return true;
            }

            case "买水雷":
            case "买炸鱼水雷":
            case "#buymine":
            {
                int qty = parts.Length >= 2 && int.TryParse(parts[1], out int q) ? Math.Max(BlastFishSkill.MinimumWaterMinePurchase, q) : BlastFishSkill.MinimumWaterMinePurchase;
                var task = new BlastFishSkill(location: "multi", blastCount: 4, buyQuantity: qty, buyOnly: true);
                _taskQueue.CancelAll(_botContext, task);
                NotifyUser($"收到，{task.Summary}（30个起步，花钱前会先问你）", forceSpeak: false);
                return true;
            }

            case "多环境钓鱼":
            case "巡游钓鱼":
            {
                int count = parts.Length >= 2 && int.TryParse(parts[1], out int cnt) ? cnt : 8;
                var task = new FishSkill(location: "multi", count: count);
                _taskQueue.CancelAll(_botContext, task);
                NotifyUser($"收到，{task.Summary}", forceSpeak: false);
                return true;
            }

            case "#fish":
            {
                int count = parts.Length >= 2 && int.TryParse(parts[1], out int cnt) ? cnt : 5;
                string? map = parts.Length >= 3 ? parts[2] : null;
                var task = new FishSkill(map, count);
                _taskQueue.CancelAll(_botContext, task);
                NotifyUser($"收到，{task.Summary}", forceSpeak: false);
                return true;
            }

            case "整理箱子":
            case "分类箱子":
            case "#sort":
            case "#organize":
            {
                string? map = parts.Length >= 2 ? parts[1] : null;
                var task = new OrganizeChestsSkill(map, senderPlayerId: senderId);
                _taskQueue.CancelAll(_botContext, task);
                NotifyUser($"收到，{task.Summary}", forceSpeak: false);
                return true;
            }

            case "#chest":
            {
                string map = parts.Length >= 2 ? parts[1] : _config.PreferredChestMap;
                var task = new ChestSkill(map);
                _taskQueue.CancelAll(_botContext, task);
                NotifyUser($"收到，{task.Summary}", forceSpeak: false);
                return true;
            }

            case "查怪物":
            case "怪物":
            case "#monster":
            {
                if (parts.Length >= 2)
                {
                    string q = string.Join(' ', parts.Skip(1));
                    string? guide = MonsterCatalog.LookupMonsterGuide(q);
                    if (!string.IsNullOrEmpty(guide))
                    {
                        NotifyUser(guide, forceSpeak: true);
                    }
                    else
                    {
                        string sampleNames = string.Join("、", MonsterCatalog.AllMonsters.Take(10).Select(m => m.NameZh));
                        NotifyUser($"未匹配到怪物【{q}】，支持查询全部 {MonsterCatalog.AllMonsters.Count} 类矿洞怪物（如：{sampleNames}等）或发 {_config.TriggerPrefix} 怪物统计 查看总表", forceSpeak: true);
                    }
                }
                else
                {
                    NotifyUser(MonsterCatalog.BuildMonsterStatsReport(_workerMemory, Monitor), forceSpeak: true);
                }
                return true;
            }

            case "#lookup":
            {
                if (parts.Length >= 2 && _knowledge != null)
                {
                    string q = string.Join(' ', parts.Skip(1));
                    string local = _knowledge.LookupLocalGameDataOnMainThread(q);
                    Monitor.Log($"[LocalLookup] {local}", LogLevel.Info);
                    NotifyUser(local.Replace('\n', ' '), forceSpeak: true);
                    return true;
                }
                return true;
            }
        }

        return false;
    }

    private void ApplyBrainPlanResult(BrainPlanResult result)
    {
        if (_botContext == null || _taskQueue == null)
            return;

        // 1M Token milestone alert ALWAYS notifies chat (even in SilentMode!)
        if (!string.IsNullOrEmpty(result.TokenMilestoneAlert))
        {
            NotifyUser(result.TokenMilestoneAlert, forceSpeak: true);
        }

        if (!result.Success)
        {
            string err = result.ErrorMessage ?? "AI 规划失败";
            Monitor.Log($"[Brain] Failed: {err}", LogLevel.Warn);
            NotifyUser(err, forceSpeak: true);
            return;
        }

        if (result.CancelExisting)
        {
            IBotTask? first = result.Tasks.Count > 0 ? result.Tasks[0] : null;
            SavedPlanStep? firstSpec = result.TaskSpecs.Count > 0 ? result.TaskSpecs[0] : null;
            _taskQueue.CancelAll(_botContext, first, firstSpec, preserveSavedPlan: false);
            for (int i = 1; i < result.Tasks.Count; i++)
            {
                SavedPlanStep? spec = i < result.TaskSpecs.Count ? result.TaskSpecs[i] : null;
                _taskQueue.Enqueue(result.Tasks[i], spec, _botContext);
            }
        }
        else if (result.Tasks.Count > 0)
        {
            if (result.AppendToExisting && !_taskQueue.IsIdle)
            {
                var pairs = new List<(IBotTask, SavedPlanStep?)>();
                for (int i = 0; i < result.Tasks.Count; i++)
                {
                    SavedPlanStep? spec = i < result.TaskSpecs.Count ? result.TaskSpecs[i] : null;
                    pairs.Add((result.Tasks[i], spec));
                }
                _taskQueue.EnqueueRange(pairs, _botContext);
            }
            else
            {
                SavedPlanStep? firstSpec = result.TaskSpecs.Count > 0 ? result.TaskSpecs[0] : null;
                _taskQueue.CancelAll(_botContext, result.Tasks[0], firstSpec, preserveSavedPlan: false);
                for (int i = 1; i < result.Tasks.Count; i++)
                {
                    SavedPlanStep? spec = i < result.TaskSpecs.Count ? result.TaskSpecs[i] : null;
                    _taskQueue.Enqueue(result.Tasks[i], spec, _botContext);
                }
            }
        }

        Monitor.Log($"[Brain] Queued {result.Tasks.Count} task(s) (append={result.AppendToExisting}). Active={_taskQueue.GetStatusDescription()}", LogLevel.Info);

        // Always report clearly where we are going and the FULL ordered multi-step plan (unless SilentMode is on)
        if (result.Tasks.Count > 0)
        {
            string planText = result.Tasks.Count > 1
                ? string.Join(" -> ", result.Tasks.Select((t, i) => $"[{i + 1}]{t.Summary}"))
                : result.Tasks[0].Summary;
            string prefix = result.AppendToExisting && !_taskQueue.IsIdle ? "好的，已追加到多步计划后面：" : "好的，我记住顺序啦：";
            string announcement = !string.IsNullOrWhiteSpace(result.ChatReply)
                ? $"{result.ChatReply} ({planText})"
                : $"{prefix}{planText}";
            NotifyUser(announcement, forceSpeak: false);
        }
        else if (result.CancelExisting)
        {
            string reply = !string.IsNullOrWhiteSpace(result.ChatReply) ? result.ChatReply : "好的，已停下待命";
            NotifyUser(reply, forceSpeak: false);
        }
        else if (!string.IsNullOrWhiteSpace(result.ChatReply))
        {
            // Pure Q&A / chat reply without work tasks -> speak so players always get an answer
            NotifyUser(result.ChatReply, forceSpeak: true);
        }
    }

    private void HandleTaskCompleted(IBotTask finished, string message)
    {
        if (finished is not ReturnHomeTask and not RestInBedTask)
        {
            _consecutiveRecoveryAttempts = 0;
            _lastRecoveryFailureSignature = null;
        }
    }

    /// <summary>
    /// Autonomous Failure Recovery &amp; Replanning hook invoked by TaskQueue when a local skill fails.
    /// Returns true when DeepSeek asynchronously takes over analyzing &amp; replanning a workaround.
    /// Protected by strict circuit breakers (max consecutive attempts, cooldown, signature dedup,
    /// curfew gate, SpendingGuard gate, and immediate cancellation if the player sends a new order).
    /// </summary>
    private bool TryHandleTaskFailureRecovery(TaskFailureEvent failure)
    {
        if (!_config.EnableAutoFailureRecovery || string.IsNullOrWhiteSpace(_config.ApiKey))
            return false;

        if (_brain == null || _taskQueue == null || _botContext == null || _brain.IsThinking)
            return false;

        if (!Context.IsWorldReady || Game1.player == null || Game1.player.isInBed.Value || Game1.eventUp)
            return false;

        // Near curfew -> never start recovery replans; let ReflexGuard put the AI to sleep cleanly
        if (Game1.timeOfDay >= _config.CurfewTime - 50)
            return false;

        // If a SpendingGuard approval is already pending for the player, wait for player approval instead of bypassing
        if (_spendingGuard?.HasPending == true)
            return false;

        // If a parent task is suspended waiting on this sub-interrupt, let the parent handle its own fallback first
        if (failure.HasSuspendedParent)
            return false;

        // Base navigation/sleep/starter tasks have their own deterministic retries; no LLM recovery needed
        if (failure.FailedTask is ReturnHomeTask or RestInBedTask or ClaimStarterGiftTask)
            return false;

        // If the skill already output a detailed multi-step manual guide for human intervention, show it directly!
        if (LooksLikeManualStepGuide(failure.FailureReason))
            return false;

        int maxAttempts = Math.Clamp(_config.MaxAutoRecoveryAttempts, 1, 5);
        if (_consecutiveRecoveryAttempts >= maxAttempts)
        {
            Monitor.Log($"[AutoRecovery] Reached max consecutive attempts ({_consecutiveRecoveryAttempts}/{maxAttempts}); reporting failure directly.", LogLevel.Info);
            return false;
        }

        DateTime now = DateTime.UtcNow;
        if ((now - _lastRecoveryUtc).TotalSeconds < RecoveryCooldownSeconds)
        {
            Monitor.Log("[AutoRecovery] Skipped due to recovery cooldown.", LogLevel.Trace);
            return false;
        }

        string sig = $"{failure.TaskName}|{failure.FailureReason}";
        if (string.Equals(_lastRecoveryFailureSignature, sig, StringComparison.OrdinalIgnoreCase) &&
            (now - _lastRecoveryUtc).TotalSeconds < 120.0)
        {
            Monitor.Log($"[AutoRecovery] Identical failure signature repeated within 120s ({sig}); breaking loop.", LogLevel.Info);
            return false;
        }

        int attempt = _consecutiveRecoveryAttempts + 1;
        string snapshotJson = WorldSnapshot.BuildCompactJson(
            $"刚失败:{failure.TaskSummary}",
            _spendingGuard?.CurrentPending,
            _workerMemory,
            failure.RemainingPendingSummaries);

        bool started = _brain.TryStartFailureRecoveryAsync(
            failure,
            attempt,
            maxAttempts,
            Game1.player.UniqueMultiplayerID,
            Game1.player.Name ?? "AI",
            snapshotJson,
            result => EnqueueMainThread(() => ApplyAutoRecoveryResult(result)));

        if (!started)
            return false;

        _consecutiveRecoveryAttempts = attempt;
        _lastRecoveryUtc = now;
        _lastRecoveryFailureSignature = sig;

        // Briefly hold remaining pending queue steps (~4s max) so DeepSeek can prepend prerequisites cleanly
        if (_taskQueue.PendingCount > 0)
            _taskQueue.HoldPendingForRecovery(240);

        _sessionLogger?.Log("Recovery", "Triggered", $"Attempt {attempt}/{maxAttempts}: {failure.FailureReason}", failure.TaskSummary);
        Monitor.Log($"[AutoRecovery] Triggered DeepSeek failure recovery ({attempt}/{maxAttempts}) for '{failure.TaskSummary}': {failure.FailureReason}", LogLevel.Info);
        NotifyUser($"遇到阻碍({failure.FailureReason})，正在复盘找替代方案({attempt}/{maxAttempts})...", forceSpeak: false);
        return true;
    }

    private void ApplyAutoRecoveryResult(BrainPlanResult result)
    {
        if (_botContext == null || _taskQueue == null)
            return;

        _taskQueue.ReleaseRecoveryHold();

        if (!string.IsNullOrEmpty(result.TokenMilestoneAlert))
            NotifyUser(result.TokenMilestoneAlert, forceSpeak: true);

        // If curfew hit or player already went to bed while waiting for recovery, abort quietly
        if (!Context.IsWorldReady || Game1.player == null || Game1.player.isInBed.Value || Game1.timeOfDay >= _config.CurfewTime - 20)
            return;

        if (!result.Success)
        {
            Monitor.Log($"[AutoRecovery] Brain recovery failed: {result.ErrorMessage}", LogLevel.Warn);
            string fallbackMsg = !string.IsNullOrWhiteSpace(result.RecoveryFailureReason)
                ? result.RecoveryFailureReason
                : (result.ErrorMessage ?? "任务未能完成");
            NotifyUser($"{fallbackMsg}（自动复盘暂不可用）", forceSpeak: _taskQueue.IsIdle);
            return;
        }

        if (result.Tasks.Count > 0)
        {
            var pairs = new List<(IBotTask Task, SavedPlanStep? Spec)>();
            for (int i = 0; i < result.Tasks.Count; i++)
            {
                SavedPlanStep? spec = i < result.TaskSpecs.Count ? result.TaskSpecs[i] : null;
                pairs.Add((result.Tasks[i], spec));
            }

            bool hadRemainingSteps = _taskQueue.PendingCount > 0;
            _taskQueue.PrependTasks(pairs, _botContext);

            string planText = result.Tasks.Count > 1
                ? string.Join(" -> ", result.Tasks.Select((t, i) => $"[{i + 1}]{t.Summary}"))
                : result.Tasks[0].Summary;
            string reasonPrefix = !string.IsNullOrWhiteSpace(result.ChatReply) ? result.ChatReply : "已重新规划替代方案";
            string tailNote = hadRemainingSteps ? "（完成后继续原后续计划）" : string.Empty;

            Monitor.Log($"[AutoRecovery] Prepended {result.Tasks.Count} recovery step(s): {planText}", LogLevel.Info);
            NotifyUser($"【自主变通】{reasonPrefix} -> {planText}{tailNote}", forceSpeak: false);
            return;
        }

        // DeepSeek judged that a human prerequisite is genuinely required -> report clearly to the player!
        string diagnosis = !string.IsNullOrWhiteSpace(result.ChatReply)
            ? result.ChatReply
            : (result.RecoveryFailureReason ?? "当前任务受前置条件限制暂无法自动完成");
        Monitor.Log($"[AutoRecovery] Blocked (human guidance): {diagnosis}", LogLevel.Info);
        NotifyUser($"【异常复盘】{diagnosis}", forceSpeak: true);
    }

    private static bool LooksLikeManualStepGuide(string reason)
    {
        if (string.IsNullOrWhiteSpace(reason))
            return false;

        return (reason.Contains("1.") && reason.Contains("2."))
            || reason.Contains("人工步骤")
            || reason.Contains("需先由玩家")
            || reason.Contains("等待你发送");
    }

    private void TrySendMorningBriefing()
    {
        if (_config.ChatterLevel <= 0 || !Context.IsWorldReady || Game1.player == null)
            return;

        int dayKey = Game1.year * 1000 + Game1.seasonIndex * 100 + Game1.dayOfMonth;
        if (_lastMorningBriefingDayKey == dayKey)
            return;

        if (Game1.globalFade || Game1.eventUp || Game1.isWarping)
            return;

        _lastMorningBriefingDayKey = dayKey;
        var lines = GameAdvisor.BuildMorningBriefing(_workerMemory, _config.ChatterLevel);
        foreach (string line in lines)
            NotifyUser(line, forceSpeak: false);
    }

    private void TryAutoAccompanyMinerIfIdle()
    {
        if (!_config.AutoAccompanyMine || _userExplicitlyStoppedMineFollow || _taskQueue == null || _botContext == null)
            return;
        if (!_taskQueue.IsIdle || !Context.IsWorldReady || Game1.player == null || Game1.eventUp || Game1.globalFade || Game1.player.isInBed.Value)
            return;
        if (Game1.timeOfDay >= _config.CurfewTime - 150)
            return;
        if (Game1.player.maxHealth > 0 && (float)Game1.player.health / Game1.player.maxHealth < 0.55f)
            return;
        if (InventoryHelper.FindBestWeaponSlot() < 0)
            return;
        if ((DateTime.UtcNow - _lastAutoMineAccompanyUtc).TotalSeconds < 180.0)
            return;

        long myId = Game1.player.UniqueMultiplayerID;
        Farmer? minerMate = null;
        foreach (Farmer f in Game1.getOnlineFarmers())
        {
            if (f == null || f.UniqueMultiplayerID == myId || !f.isActive())
                continue;
            if (f.currentLocation is StardewValley.Locations.MineShaft ms && ms.mineLevel < 121)
            {
                minerMate = f;
                break;
            }
        }

        if (minerMate == null)
            return;

        _lastAutoMineAccompanyUtc = DateTime.UtcNow;
        var escort = new ProtectPlayerSkill(minerMate.UniqueMultiplayerID, minerMate.Name);
        _taskQueue.Enqueue(escort, null, _botContext);
        _sessionLogger?.Log("Companion", "AutoMineEscort", $"Auto-accompanying {minerMate.Name} in Mine", escort.Summary);
        NotifyUser($"看到 {minerMate.Name} 下矿洞啦，我自动过去陪你打怪护航（不用我就发 {_config.TriggerPrefix} 停）~", forceSpeak: false);
    }

    private void TickAutonomousIdlePlay()
    {
        if (!_config.EnableAutonomousPlay || _userExplicitlyStoppedMineFollow || _taskQueue == null || _botContext == null || _workerMemory == null)
            return;

        if (!_taskQueue.IsIdle || !Context.IsWorldReady || Game1.player == null ||
            Game1.eventUp || Game1.globalFade || Game1.activeClickableMenu != null ||
            Game1.player.isInBed.Value || (_spendingGuard?.HasPending == true) || (_brain?.IsThinking == true))
        {
            _idleAutonomousTicks = 0;
            return;
        }

        // Only start new autonomous excursions during daytime / early evening (7:30 - 21:30)
        if (Game1.timeOfDay < 730 || Game1.timeOfDay >= 2130)
        {
            _idleAutonomousTicks = 0;
            return;
        }

        // Require healthy HP & stamina before going off on a self-chosen adventure
        if ((Game1.player.maxHealth > 0 && (float)Game1.player.health / Game1.player.maxHealth < 0.55f) ||
            Game1.player.Stamina < 35f)
        {
            _idleAutonomousTicks = 0;
            return;
        }

        _idleAutonomousTicks++;
        if (_idleAutonomousTicks < 2100) // ~35 seconds idle before self-picking an activity
            return;

        if (_autonomousDecisionsToday >= MaxAutonomousDecisionsPerDay)
            return;
        if ((DateTime.UtcNow - _lastAutonomousDecisionUtc).TotalSeconds < 150.0)
            return;

        _idleAutonomousTicks = 0;
        _lastAutonomousDecisionUtc = DateTime.UtcNow;
        _autonomousDecisionsToday++;

        // Fast 0-token high-priority personal milestones first!
        if (Game1.player.toolBeingUpgraded.Value != null &&
            Game1.player.daysLeftForToolUpgrade.Value <= 0 &&
            Game1.timeOfDay >= 900 && Game1.timeOfDay < 1550)
        {
            var pickup = new UpgradeToolSkill("auto", approvedToSpend: true);
            _taskQueue.Enqueue(pickup, null, _botContext);
            _sessionLogger?.Log("AutoPlay", "ZeroTokenPick", "Picking up finished tool at Clint's", pickup.Summary);
            NotifyUser("我升级的工具做好啦，趁着现在闲着我去铁匠铺免费领回来~", forceSpeak: false);
            return;
        }

        // Use DeepSeek (reusing cached System Prompt + Tools Schema!) to choose ONE fun goal-driven activity!
        if (_brain == null || string.IsNullOrWhiteSpace(_config.ApiKey))
            return;

        string goalsText = _workerMemory.FormatPersonalGoalsSummary();
        string snapshotJson = WorldSnapshot.BuildCompactJson(
            "空闲自主决策中",
            _spendingGuard?.CurrentPending,
            _workerMemory,
            null);

        _brain.TryStartAutonomousDecisionAsync(
            goalsText,
            Game1.player.UniqueMultiplayerID,
            Game1.player.Name ?? "AI",
            snapshotJson,
            result => EnqueueMainThread(() => ApplyAutonomousPlayResult(result)));
    }

    private void ApplyAutonomousPlayResult(BrainPlanResult result)
    {
        if (_botContext == null || _taskQueue == null)
            return;

        if (!string.IsNullOrEmpty(result.TokenMilestoneAlert))
            NotifyUser(result.TokenMilestoneAlert, forceSpeak: true);

        if (!result.Success || result.Tasks.Count == 0)
            return;

        // If player already assigned a task or curfew hit while thinking, politely yield!
        if (!_taskQueue.IsIdle || !Context.IsWorldReady || Game1.player == null || Game1.player.isInBed.Value || Game1.timeOfDay >= _config.CurfewTime - 40)
            return;

        IBotTask chosen = result.Tasks[0];
        SavedPlanStep? spec = result.TaskSpecs.Count > 0 ? result.TaskSpecs[0] : null;
        _taskQueue.Enqueue(chosen, spec, _botContext);
        _sessionLogger?.Log("AutoPlay", "Chosen", result.ChatReply ?? chosen.Summary, chosen.Summary);

        string msg = !string.IsNullOrWhiteSpace(result.ChatReply)
            ? $"{result.ChatReply} ({chosen.Summary})"
            : $"趁着现在有空，我自己先去玩：{chosen.Summary}~";
        NotifyUser(msg, forceSpeak: false);
    }

    private void TryScheduleMorningAutoWater()
    {
        if ((!_config.AutoRunDailySchedule && !_config.AutoWaterEveryMorning) || !Context.IsWorldReady || Game1.player == null || _taskQueue == null || _workerMemory == null)
            return;

        int dayKey = Game1.year * 1000 + Game1.seasonIndex * 100 + Game1.dayOfMonth;
        if (_lastAutoWaterDayKey == dayKey)
            return;

        // Wait briefly if fade/event is still active (e.g. morning cutscene)
        if (Game1.globalFade || Game1.eventUp || Game1.isWarping)
        {
            _morningAutoWaterDelayTicks = 60;
            return;
        }

        _lastAutoWaterDayKey = dayKey;

        // Only auto-enqueue when idle or right after claiming starter gift, so we never overwrite a player's morning command
        if (!_taskQueue.IsIdle && _taskQueue.CurrentTask is not ClaimStarterGiftTask)
        {
            Monitor.Log($"[MorningRoutine] Skipped because another task is already active: {_taskQueue.GetStatusDescription()}", LogLevel.Info);
            return;
        }

        var todayTasks = _config.AutoRunDailySchedule
            ? DailyScheduleHelper.BuildExecutableTasksForToday(_workerMemory, includeAutoWaterFallback: true, allowAutoWater: _config.AutoWaterEveryMorning)
            : new List<(IBotTask Task, string Label)>();

        // If AutoRunDailySchedule is off but AutoWaterEveryMorning is on, keep pure sunny-morning auto-watering
        if (!_config.AutoRunDailySchedule && _config.AutoWaterEveryMorning &&
            !Game1.isRaining && !Game1.isLightning && !Game1.isGreenRain &&
            DailyScheduleHelper.CountDryCropsOnFarm() > 0)
        {
            todayTasks.Add((new FarmSkill(FarmMode.Water), "农场晴天自动浇水"));
        }

        if (todayTasks.Count == 0)
        {
            Monitor.Log("[MorningRoutine] No scheduled morning routine tasks needed today.", LogLevel.Trace);
            return;
        }

        foreach (var (task, _) in todayTasks)
            _taskQueue.Enqueue(task);

        _virtualPlayer?.TrySendEmote("happy", minCooldownSeconds: 1.0);
        string planText = string.Join(" -> ", todayTasks.Select((t, idx) => $"[{idx + 1}]{t.Label}"));
        NotifyUser($"早上好！今日日程清单已自动排好：{planText}，我现在出发干活啦~", forceSpeak: false);
    }

    /// <summary>
    /// Always logs to SMAPI console; only broadcasts to multiplayer chat when
    /// <paramref name="forceSpeak"/> is true or <see cref="ModConfig.SilentMode"/> is false.
    /// </summary>
    private void NotifyUser(string message, bool forceSpeak)
    {
        Monitor.Log($"[AI] {message}", LogLevel.Info);
        if (forceSpeak || !_config.SilentMode)
        {
            _chatListener?.EnqueueReply(message);
        }
    }

    private static bool TryParseCoordToken(string token, int currentVal, out int result)
    {
        if (token.StartsWith('+') && int.TryParse(token.Substring(1), out int posDelta))
        {
            result = currentVal + posDelta;
            return true;
        }

        if (token.StartsWith('-') && int.TryParse(token, out int negVal))
        {
            result = currentVal + negVal;
            return true;
        }

        return int.TryParse(token, out result);
    }
}
