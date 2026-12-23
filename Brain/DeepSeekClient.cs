using System.Net.Http.Headers;
using System.Text;
using DeepSeekWorker.Core;
using DeepSeekWorker.Skills;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using StardewModdingAPI;

namespace DeepSeekWorker.Brain;

/// <summary>
/// Result returned from the background DeepSeek planning thread to the SMAPI main thread.
/// </summary>
public sealed class BrainPlanResult
{
    public bool Success { get; init; }
    public List<IBotTask> Tasks { get; } = new();
    public List<SavedPlanStep?> TaskSpecs { get; } = new();
    public bool CancelExisting { get; init; }
    public bool AppendToExisting { get; init; }
    public bool IsAutoRecovery { get; init; }
    public bool IsAutonomousPlay { get; init; }
    public string? RecoveryFailedTaskSummary { get; init; }
    public string? RecoveryFailureReason { get; init; }
    public string? ChatReply { get; init; }
    public string? ErrorMessage { get; init; }
    public string? TokenMilestoneAlert { get; init; }
}

/// <summary>
/// Async non-blocking OpenAI-compatible client (DashScope / DeepSeek) optimized for minimal token burn:
/// - Fixed static System Prompt + fixed Tools Schema at the prefix for high Prompt Cache hit rates.
/// - Dynamic WorldSnapshot JSON appended at the very end of the user turn.
/// - Thinking mode disabled by default (enable_thinking=false).
/// - Strict sliding window history (last N turns).
/// - Supports up to 2 internal lookup_info rounds (local game DB + cached Wiki) before emitting action tasks.
/// </summary>
public sealed class DeepSeekClient
{
    private const int MaxLookupRounds = 2;

    // Static, unchanging System Prompt placed at message[0] for maximum prompt-cache hit rate!
    private const string StaticSystemPrompt =
        "You are a dedicated Stardew Valley 1.6 AI farmhand worker whose core mission is EARNING MONEY (farming crops, fishing & shipping) and GATHERING RESOURCES (wood, stone, ores, forage) for the team. " +
        "RULES:\n" +
        "1. When the player gives a work/movement command, call the matching action tool(s). You may also include a VERY short Chinese reply (<=20 chars) saying where you are going and what you will do, or leave content empty.\n" +
        "2. When the player asks a question or chats with you (no movement/work needed), reply directly in concise natural Chinese (1-2 short sentences).\n" +
        "3. MULTI-STEP PLANS: You MUST decompose multi-step player orders (e.g. '先收集硬木和铜矿再是石头' -> 1. gather(hardwood, 20), 2. mine(copper, 20), 3. gather(stone, 40)) into MULTIPLE ordered tool calls in a SINGLE response! The local TaskQueue remembers and persists every step in order across chest detours, bed rests, and even overnight sleep. If the player wants to ADD follow-up steps after what you're currently doing (e.g. '做完再顺便...', '接着再去...', '等下再...'), ALSO call append_plan alongside the new task tool(s) so existing steps are kept!\n" +
        "4. Local ReflexGuard automatically consumes Seaweed, Joja Cola, plus any custom foods the player allowed (never eats unapproved fish!), handles survival-first dual-mode Mine combat (clears nearby monsters to finish ALL ores & wooden crates/barrels on the floor before switching floors, or evades when empty/pushing/low HP), Mine-side Bed/Tent sleeping, resting in bed, and 00:00 curfew sleep. Whenever the player explicitly tells you to eat or drink ANY specific food/drink (e.g. '喝鳟鱼汤', '吃个沙拉', '以后可以吃奶酪'), call eat_food! Call mine with push_to_floor or target_ore for Mine runs, restock_food to grab Seaweed/Joja Cola/allowed rations from chests, or setup_mine_camp for a Mine Tent.\n" +
        "5. If missing a tool (e.g. no FishingRod or Weapon in State.tools), call acquire_tool first (ONLY takes back our own recorded tools from our Personal Tool Chest—never touches other players' tools—or gets Willy's free Bamboo Pole / Marlon's Rusty Sword). For fishing across multiple waters (Mountain/Beach/Forest/Town), call fish with location='multi' (automatically chases fishing treasure chests!). If asked to blast fish or buy water mines from Willy (BlastFishing mod), call blast_fish (buys >=30 water mines with spending permission first, rotates across water environments or uses the specified map, and sweeps up all dropped fish).\n" +
        "6. If asked to farm / plant / water / harvest crops, call farm (set use_independent_zone=true when asked to reclaim/plant in an independent area with optimal seasonal seeds). If asked to craft more fertilizer and fertilize tilled soil on the Farm, call fertilize_farm! Harvested crops are stored in the dedicated Crop Chest by default (sell_harvest=false unless the player explicitly asks to sell crops). Buying seeds always asks spending permission first. If asked to set up diversified money-making plans (e.g. brewing wine/kegs, feeding chickens/animals, independent-zone reclamation & optimal planting, and adding them to the AI's daily routine checklist), call money_plan! Call brew_artisan specifically for building/operating Kegs, Preserves Jars, Mayonnaise Machines, Cheese Presses, or Dehydrators in the independent workshop zone. Call manage_schedule to view/add/remove/clear/run the AI's persistent daily schedule checklist. If asked to clear farm debris (stones, twigs, weeds, stumps), call clear_farm. If asked to tend Coops/Barns/chickens/cows/animals (pet, hay from Silo OR player chests, eggs, milk, truffles), call care_animals. If asked to forage wild natural crops/berries/spring onions/shells/artifact spots across the valley (strictly skips home farm planted crops so player XP is never stolen), call wild_forage.\n" +
        "7. Use deposit_chests to put OUR OWN bag items into chests (mode='crops' / 'store_own_tools' / 'retrieve_own_tools' / 'general'). When asked to SORT/ORGANIZE/CATEGORIZE items across the players' chests (separating Materials, Crops, Food, Fish, Tools/Gear, Misc into different chests near the Workbench), call organize_chests! If asked to CRAFT any item (auto-hunting ingredients from chests or gathering basic resources, crafting at the Workbench with its 3x3 linked chests, and automatically placing money-zone facilities like Kegs/Preserves Jars/Mayonnaise Machines/Sprinklers/Scarecrows/Chests/Tappers into the independent Farm zone), call craft_item! If asked to auto-equip/match missing facilities for the independent money zone at the Workbench, call equip_money_zone! If no dedicated chest exists yet, call build_chest.\n" +
        "8. If asked to upgrade tools, call plan_tool_upgrade (auto pulls existing bars/ores/coal from general Farm chests, mines missing ores/coal, crafts/uses Furnaces to smelt bars, fishes to earn missing gold, and executes upgrades directly unless RequireSpendingApproval is enabled). Call earn_money when asked to make money. Call deliver_bundles to bring ready items from bag/chests to the Community Center bundles! Call geode_and_museum to crack geodes at Clint's Blacksmith and donate artifacts/minerals + claim rewards at the Museum! Call socialize to deliver birthday gifts or hang out & chat with Pelican Town villagers (e.g. evening Saloon).\n" +
        "9. If asked to gather materials that cannot be gathered automatically (rare/event/boss/festival items or locked areas), explain clearly in concise numbered Chinese steps (1/2/3) how the human player can obtain them or unlock the prerequisite so the AI can continue.\n" +
        "10. If the player says come here / 过来 / 找我, call come_to_player. If asked to protect/guard/escort a player from monsters (e.g. '保护我', '保护抱抱', '陪她下矿别让怪打她', '当保镖'), call protect_player (follows across maps & mine floors and proactively intercepts/slays all nearby monsters!). If the player says go home / 回家, call return_home immediately.\n" +
        "11. If unsure about game mechanics/fish/crops/material sources, call lookup_info first (use_wiki=true if needed).\n" +
        "12. Supported map names: Farm, Home, BusStop, Town, Beach, FishShop, Mountain, Backwoods, Mine, Forest, Woods, SeedShop, Blacksmith, Desert, CommunityCenter, ArchaeologyHouse, Saloon.";

    // Fixed static Tools Schema placed right after system prompt for prompt-cache stability!
    private static readonly JArray StaticToolsSchema = BuildStaticToolsSchema();

    private readonly IMonitor _monitor;
    private readonly Func<ModConfig> _getConfig;
    private readonly TokenTracker _tokenTracker;
    private readonly KnowledgeHelper _knowledge;
    private readonly Func<string, Task<string>> _lookupLocalOnMainThread;

    // Sliding window of compact history turns: each turn = (userPrompt, assistantSummary)
    private readonly object _historyLock = new();
    private readonly Queue<(string UserText, string AssistantSummary)> _history = new();
    private readonly object _ctsLock = new();

    private CancellationTokenSource? _activeCts;
    private int _requestGeneration;
    private int _isBusy;

    public bool IsThinking => Volatile.Read(ref _isBusy) != 0;

    public DeepSeekClient(
        IMonitor monitor,
        Func<ModConfig> getConfig,
        TokenTracker tokenTracker,
        KnowledgeHelper knowledge,
        Func<string, Task<string>> lookupLocalOnMainThread)
    {
        _monitor = monitor;
        _getConfig = getConfig;
        _tokenTracker = tokenTracker;
        _knowledge = knowledge;
        _lookupLocalOnMainThread = lookupLocalOnMainThread;
    }

    public void ClearHistory()
    {
        lock (_historyLock)
            _history.Clear();
    }

    /// <summary>
    /// Cancels any in-flight LLM request and invalidates its callback so rapid consecutive
    /// player commands NEVER pile up, block the game thread, or let stale responses overwrite newer commands!
    /// </summary>
    public void CancelActivePlan()
    {
        Interlocked.Increment(ref _requestGeneration);
        lock (_ctsLock)
        {
            try
            {
                _activeCts?.Cancel();
                _activeCts?.Dispose();
            }
            catch { }
            _activeCts = null;
        }
        Interlocked.Exchange(ref _isBusy, 0);
    }

    /// <summary>
    /// Run LLM planning completely off the game thread. Rapid new calls supersede older in-flight calls cleanly.
    /// </summary>
    public bool TryStartPlanAsync(
        long senderId,
        string senderName,
        string userInstruction,
        string worldSnapshotJson,
        Action<BrainPlanResult> onCompleted)
    {
        int myGen = Interlocked.Increment(ref _requestGeneration);
        CancellationToken ct;

        lock (_ctsLock)
        {
            try
            {
                _activeCts?.Cancel();
                _activeCts?.Dispose();
            }
            catch { }

            _activeCts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            ct = _activeCts.Token;
        }

        Interlocked.Exchange(ref _isBusy, 1);

        _ = Task.Run(async () =>
        {
            try
            {
                BrainPlanResult res = await PlanInternalAsync(senderId, senderName, userInstruction, worldSnapshotJson, ct);
                if (Volatile.Read(ref _requestGeneration) == myGen && !ct.IsCancellationRequested)
                    onCompleted(res);
            }
            catch (OperationCanceledException)
            {
                _monitor.Log($"[DeepSeekClient] Superseded/cancelled stale planning request (gen={myGen}).", LogLevel.Trace);
            }
            catch (Exception ex)
            {
                if (Volatile.Read(ref _requestGeneration) == myGen && !ct.IsCancellationRequested)
                {
                    _monitor.Log($"[DeepSeekClient] Unhandled planning error: {ex}", LogLevel.Error);
                    onCompleted(new BrainPlanResult
                    {
                        Success = false,
                        ErrorMessage = $"AI调用异常: {ex.Message}"
                    });
                }
            }
            finally
            {
                if (Volatile.Read(ref _requestGeneration) == myGen)
                    Interlocked.Exchange(ref _isBusy, 0);
            }
        });

        return true;
    }

    /// <summary>
    /// Autonomous failure-recovery &amp; replanning off the game thread:
    /// reuses the EXACT same StaticSystemPrompt + StaticToolsSchema prefix (high Prompt Cache hit!),
    /// analyzes why a local skill failed with live WorldSnapshot, and proposes concrete prerequisite
    /// or alternative actions (or clear human instructions if truly blocked).
    /// Automatically cancelled if the player sends any new command while thinking!
    /// </summary>
    public bool TryStartFailureRecoveryAsync(
        TaskFailureEvent failure,
        int attempt,
        int maxAttempts,
        long localPlayerId,
        string localPlayerName,
        string worldSnapshotJson,
        Action<BrainPlanResult> onCompleted)
    {
        if (IsThinking)
            return false;

        int myGen = Interlocked.Increment(ref _requestGeneration);
        CancellationToken ct;

        lock (_ctsLock)
        {
            try
            {
                _activeCts?.Cancel();
                _activeCts?.Dispose();
            }
            catch { }

            _activeCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            ct = _activeCts.Token;
        }

        Interlocked.Exchange(ref _isBusy, 1);

        _ = Task.Run(async () =>
        {
            try
            {
                BrainPlanResult res = await RecoverInternalAsync(
                    failure, attempt, maxAttempts, localPlayerId, localPlayerName, worldSnapshotJson, ct);
                if (Volatile.Read(ref _requestGeneration) == myGen && !ct.IsCancellationRequested)
                    onCompleted(res);
            }
            catch (OperationCanceledException)
            {
                _monitor.Log($"[DeepSeekClient] Auto-recovery request superseded/cancelled (gen={myGen}).", LogLevel.Trace);
            }
            catch (Exception ex)
            {
                if (Volatile.Read(ref _requestGeneration) == myGen && !ct.IsCancellationRequested)
                {
                    _monitor.Log($"[DeepSeekClient] Auto-recovery error: {ex}", LogLevel.Warn);
                    onCompleted(new BrainPlanResult
                    {
                        Success = false,
                        IsAutoRecovery = true,
                        RecoveryFailedTaskSummary = failure.TaskSummary,
                        RecoveryFailureReason = failure.FailureReason,
                        ErrorMessage = $"复盘调用异常: {ex.Message}"
                    });
                }
            }
            finally
            {
                if (Volatile.Read(ref _requestGeneration) == myGen)
                    Interlocked.Exchange(ref _isBusy, 0);
            }
        });

        return true;
    }

    private async Task<BrainPlanResult> RecoverInternalAsync(
        TaskFailureEvent failure,
        int attempt,
        int maxAttempts,
        long localPlayerId,
        string localPlayerName,
        string snapshotJson,
        CancellationToken ct)
    {
        ModConfig cfg = _getConfig();
        if (string.IsNullOrWhiteSpace(cfg.ApiKey))
        {
            return new BrainPlanResult
            {
                Success = false,
                IsAutoRecovery = true,
                RecoveryFailedTaskSummary = failure.TaskSummary,
                RecoveryFailureReason = failure.FailureReason,
                ErrorMessage = "未配置 ApiKey"
            };
        }

        string primaryEndpoint = ResolveChatCompletionsEndpoint(cfg.BaseUrl);
        var messages = new JArray
        {
            new JObject { ["role"] = "system", ["content"] = StaticSystemPrompt }
        };

        lock (_historyLock)
        {
            foreach (var (u, a) in _history)
            {
                messages.Add(new JObject { ["role"] = "user", ["content"] = u });
                messages.Add(new JObject { ["role"] = "assistant", ["content"] = a });
            }
        }

        string remainingText = failure.RemainingPendingSummaries.Count > 0
            ? string.Join(" -> ", failure.RemainingPendingSummaries)
            : "none";

        string recoveryPrompt =
            $"[AUTO-RECOVERY attempt {attempt}/{maxAttempts}] Local task failed!\n" +
            $"FailedTask: {failure.TaskSummary} (type={failure.TaskName})\n" +
            $"Reason: {failure.FailureReason}\n" +
            $"RemainingQueuedSteps: {remainingText}\n" +
            "Analyze WHY it failed using State below, then choose ONE:\n" +
            "(A) WORKAROUND/PREREQUISITE: Call 1-3 concrete action tool(s) that FIX the root cause or take a smart productive alternative " +
            "(e.g. missing tool->acquire_tool; full bag/no chest->deposit_chests/build_chest; low gold->earn_money; missing ore/wood/stone->mine/gather; " +
            "shop closed or unreachable->switch to productive gathering/mining/fishing/brewing/foraging). NEVER blindly repeat the exact same failing step unchanged! " +
            "Include a short Chinese explanation (<=35 chars) of your workaround.\n" +
            "(B) BLOCKED: If truly blocked by a human-only prerequisite (locked area/festival/unlearned recipe/needs player spending approval/too late at night), " +
            "call NO action tool and reply in concise Chinese (1-2 short sentences) explaining why it failed and what the player needs to do.\n" +
            $"State:{snapshotJson}";

        messages.Add(new JObject { ["role"] = "user", ["content"] = recoveryPrompt });

        var plannedTasks = new List<IBotTask>();
        var plannedSpecs = new List<SavedPlanStep?>();
        bool cancelExisting = false;
        string? milestoneAlert = null;
        string? textReply = null;
        var actionSummaryParts = new List<string>();

        const int maxRecoveryLookupRounds = 1;
        for (int round = 0; round <= maxRecoveryLookupRounds; round++)
        {
            var (ok, statusCode, respText, usedModel, netError) = await SendChatCompletionWithFailoverAsync(
                cfg,
                primaryEndpoint,
                messages,
                ct);

            if (!ok)
            {
                string errMsg = !string.IsNullOrEmpty(netError)
                    ? $"复盘网络连接失败: {netError}"
                    : $"复盘API错误({statusCode}/{usedModel})";
                return new BrainPlanResult
                {
                    Success = false,
                    IsAutoRecovery = true,
                    RecoveryFailedTaskSummary = failure.TaskSummary,
                    RecoveryFailureReason = failure.FailureReason,
                    ErrorMessage = errMsg,
                    TokenMilestoneAlert = milestoneAlert
                };
            }

            JObject respJson = JObject.Parse(respText);
            JToken? usage = respJson["usage"];
            if (usage != null)
            {
                long promptTok = usage["prompt_tokens"]?.Value<long>() ?? 0;
                long compTok = usage["completion_tokens"]?.Value<long>() ?? 0;
                long totalTok = usage["total_tokens"]?.Value<long>() ?? (promptTok + compTok);
                long cachedTok =
                    usage["prompt_cache_hit_tokens"]?.Value<long>()
                    ?? usage["prompt_tokens_details"]?["cached_tokens"]?.Value<long>()
                    ?? 0;

                _monitor.Log(
                    $"[TokenUsage/Recovery] round={round} prompt={promptTok} (cached={cachedTok}) completion={compTok} total={totalTok}",
                    LogLevel.Trace);

                string? alert = _tokenTracker.RecordUsage(promptTok, compTok, totalTok, cachedTok, cfg.TokenAlertInterval);
                if (!string.IsNullOrEmpty(alert))
                    milestoneAlert = alert;
            }

            JToken? msg = respJson["choices"]?[0]?["message"];
            if (msg == null)
            {
                return new BrainPlanResult
                {
                    Success = false,
                    IsAutoRecovery = true,
                    RecoveryFailedTaskSummary = failure.TaskSummary,
                    RecoveryFailureReason = failure.FailureReason,
                    ErrorMessage = "复盘API返回为空",
                    TokenMilestoneAlert = milestoneAlert
                };
            }

            JArray? toolCalls = msg["tool_calls"] as JArray;
            string content = msg["content"]?.ToString()?.Trim() ?? string.Empty;

            if (toolCalls == null || toolCalls.Count == 0)
            {
                textReply = content;
                break;
            }

            bool hasLookupCall = false;
            var lookupToolResults = new List<(string CallId, string Output)>();

            foreach (JToken tc in toolCalls)
            {
                string callId = tc["id"]?.ToString() ?? $"rec_{round}";
                string fnName = tc["function"]?["name"]?.ToString() ?? string.Empty;
                string rawArgs = tc["function"]?["arguments"]?.ToString() ?? "{}";

                JObject args;
                try
                {
                    args = string.IsNullOrWhiteSpace(rawArgs) ? new JObject() : JObject.Parse(rawArgs);
                }
                catch
                {
                    args = new JObject();
                }

                if (fnName == "lookup_info")
                {
                    hasLookupCall = true;
                    string query = args["query"]?.ToString() ?? failure.TaskSummary;
                    bool useWiki = args["use_wiki"]?.Value<bool>() ?? false;

                    string localInfo = await _lookupLocalOnMainThread(query);
                    string combined = localInfo;
                    if (useWiki && cfg.EnableWikiLookup)
                    {
                        string wikiInfo = await _knowledge.SearchWikiAsync(query, ct);
                        combined = $"{localInfo}\n{wikiInfo}";
                    }
                    lookupToolResults.Add((callId, combined));
                }
                else if (fnName is "append_plan" or "stop_work")
                {
                    // Never let recovery emit stop_work to wipe unrelated queued tasks
                    continue;
                }
                else if (plannedTasks.Count < 3)
                {
                    TranslateActionTool(fnName, args, localPlayerId, localPlayerName, plannedTasks, plannedSpecs, ref cancelExisting, actionSummaryParts);
                }
            }

            if (hasLookupCall && round < maxRecoveryLookupRounds && plannedTasks.Count == 0)
            {
                messages.Add(msg);
                foreach (var (callId, output) in lookupToolResults)
                {
                    messages.Add(new JObject
                    {
                        ["role"] = "tool",
                        ["tool_call_id"] = callId,
                        ["content"] = output
                    });
                }
                continue;
            }

            if (!string.IsNullOrEmpty(content))
                textReply = content;

            break;
        }

        string compactSummary = actionSummaryParts.Count > 0
            ? $"RecoveryPlan: {string.Join(", ", actionSummaryParts)}"
            : (string.IsNullOrWhiteSpace(textReply) ? "RecoveryBlocked" : $"RecoveryBlocked: {textReply}");

        lock (_historyLock)
        {
            _history.Enqueue(($"[AutoRecovery] {failure.TaskSummary} failed: {failure.FailureReason}", compactSummary));
            int limit = Math.Clamp(cfg.MaxHistoryTurns, 1, 10);
            while (_history.Count > limit)
                _history.Dequeue();
        }

        var finalResult = new BrainPlanResult
        {
            Success = true,
            IsAutoRecovery = true,
            RecoveryFailedTaskSummary = failure.TaskSummary,
            RecoveryFailureReason = failure.FailureReason,
            CancelExisting = false,
            AppendToExisting = false,
            ChatReply = textReply,
            TokenMilestoneAlert = milestoneAlert
        };
        finalResult.Tasks.AddRange(plannedTasks);
        finalResult.TaskSpecs.AddRange(plannedSpecs);
        return finalResult;
    }

    private async Task<BrainPlanResult> PlanInternalAsync(
        long senderId,
        string senderName,
        string instruction,
        string snapshotJson,
        CancellationToken ct)
    {
        ModConfig cfg = _getConfig();
        if (string.IsNullOrWhiteSpace(cfg.ApiKey))
        {
            return new BrainPlanResult
            {
                Success = false,
                ErrorMessage = "未配置 ApiKey，请先在 Mods/DeepSeekWorker/config.json 填写。"
            };
        }

        string primaryEndpoint = ResolveChatCompletionsEndpoint(cfg.BaseUrl);
        var messages = new JArray
        {
            new JObject { ["role"] = "system", ["content"] = StaticSystemPrompt }
        };

        // Append compact sliding-window history (kept short to protect prompt cache and save tokens)
        lock (_historyLock)
        {
            foreach (var (u, a) in _history)
            {
                messages.Add(new JObject { ["role"] = "user", ["content"] = u });
                messages.Add(new JObject { ["role"] = "assistant", ["content"] = a });
            }
        }

        // Dynamic state JSON placed at the VERY END of the final user turn!
        string userPayload = $"Player({senderName}): {instruction}\nState:{snapshotJson}";
        messages.Add(new JObject { ["role"] = "user", ["content"] = userPayload });

        var plannedTasks = new List<IBotTask>();
        var plannedSpecs = new List<SavedPlanStep?>();
        bool cancelExisting = false;
        bool appendToExisting = LooksLikeAppendInstruction(instruction);
        string? milestoneAlert = null;
        string? textReply = null;
        var actionSummaryParts = new List<string>();

        for (int round = 0; round <= MaxLookupRounds; round++)
        {
            var (ok, statusCode, respText, usedModel, netError) = await SendChatCompletionWithFailoverAsync(
                cfg,
                primaryEndpoint,
                messages,
                ct);

            if (!ok)
            {
                string errMsg = !string.IsNullOrEmpty(netError)
                    ? $"网络连接失败: {netError}"
                    : $"API错误({statusCode}): 请检查模型({usedModel})或Key配置";

                return new BrainPlanResult
                {
                    Success = false,
                    ErrorMessage = errMsg,
                    TokenMilestoneAlert = milestoneAlert
                };
            }

            JObject respJson = JObject.Parse(respText);

            // Track token usage & check 1M milestone alert
            JToken? usage = respJson["usage"];
            if (usage != null)
            {
                long promptTok = usage["prompt_tokens"]?.Value<long>() ?? 0;
                long compTok = usage["completion_tokens"]?.Value<long>() ?? 0;
                long totalTok = usage["total_tokens"]?.Value<long>() ?? (promptTok + compTok);
                long cachedTok =
                    usage["prompt_cache_hit_tokens"]?.Value<long>()
                    ?? usage["prompt_tokens_details"]?["cached_tokens"]?.Value<long>()
                    ?? 0;

                _monitor.Log(
                    $"[TokenUsage] round={round} prompt={promptTok} (cached={cachedTok}) completion={compTok} total={totalTok}",
                    LogLevel.Trace);

                string? alert = _tokenTracker.RecordUsage(promptTok, compTok, totalTok, cachedTok, cfg.TokenAlertInterval);
                if (!string.IsNullOrEmpty(alert))
                    milestoneAlert = alert;
            }

            JToken? msg = respJson["choices"]?[0]?["message"];
            if (msg == null)
            {
                return new BrainPlanResult
                {
                    Success = false,
                    ErrorMessage = "API返回为空",
                    TokenMilestoneAlert = milestoneAlert
                };
            }

            JArray? toolCalls = msg["tool_calls"] as JArray;
            string content = msg["content"]?.ToString()?.Trim() ?? string.Empty;

            if (toolCalls == null || toolCalls.Count == 0)
            {
                textReply = content;
                break;
            }

            bool hasLookupCall = false;
            var lookupToolResults = new List<(string CallId, string Output)>();

            foreach (JToken tc in toolCalls)
            {
                string callId = tc["id"]?.ToString() ?? $"call_{round}";
                string fnName = tc["function"]?["name"]?.ToString() ?? string.Empty;
                string rawArgs = tc["function"]?["arguments"]?.ToString() ?? "{}";

                JObject args;
                try
                {
                    args = string.IsNullOrWhiteSpace(rawArgs) ? new JObject() : JObject.Parse(rawArgs);
                }
                catch
                {
                    args = new JObject();
                }

                if (fnName == "lookup_info")
                {
                    hasLookupCall = true;
                    string query = args["query"]?.ToString() ?? instruction;
                    bool useWiki = args["use_wiki"]?.Value<bool>() ?? false;

                    string localInfo = await _lookupLocalOnMainThread(query);
                    string combined = localInfo;
                    if (useWiki && cfg.EnableWikiLookup)
                    {
                        string wikiInfo = await _knowledge.SearchWikiAsync(query, ct);
                        combined = $"{localInfo}\n{wikiInfo}";
                    }

                    _monitor.Log($"[Lookup] '{query}' (wiki={useWiki}) -> {combined.Replace('\n', ' ')}", LogLevel.Info);
                    lookupToolResults.Add((callId, combined));
                }
                else if (fnName == "append_plan")
                {
                    appendToExisting = true;
                    actionSummaryParts.Add("append_plan()");
                }
                else
                {
                    TranslateActionTool(fnName, args, senderId, senderName, plannedTasks, plannedSpecs, ref cancelExisting, actionSummaryParts);
                }
            }

            if (hasLookupCall && round < MaxLookupRounds && plannedTasks.Count == 0)
            {
                // Feed lookup results back to the model so it can now plan accurate tasks
                messages.Add(msg);
                foreach (var (callId, output) in lookupToolResults)
                {
                    messages.Add(new JObject
                    {
                        ["role"] = "tool",
                        ["tool_call_id"] = callId,
                        ["content"] = output
                    });
                }
                continue;
            }

            if (!string.IsNullOrEmpty(content))
                textReply = content;

            break;
        }

        // Save compact turn into sliding history window
        string compactSummary = actionSummaryParts.Count > 0
            ? $"Planned: {string.Join(", ", actionSummaryParts)}"
            : (string.IsNullOrWhiteSpace(textReply) ? "No-op" : textReply);

        lock (_historyLock)
        {
            _history.Enqueue(($"Player({senderName}): {instruction}", compactSummary));
            int limit = Math.Clamp(cfg.MaxHistoryTurns, 1, 10);
            while (_history.Count > limit)
                _history.Dequeue();
        }

        var finalResult = new BrainPlanResult
        {
            Success = true,
            CancelExisting = cancelExisting,
            AppendToExisting = appendToExisting && !cancelExisting,
            ChatReply = textReply,
            TokenMilestoneAlert = milestoneAlert
        };
        finalResult.Tasks.AddRange(plannedTasks);
        finalResult.TaskSpecs.AddRange(plannedSpecs);
        return finalResult;
    }

    /// <summary>
    /// Low-token autonomous self-play decision when idle:
    /// Reuses the EXACT same StaticSystemPrompt + StaticToolsSchema prefix (high Prompt Cache hit!),
    /// feeds the AI's live personal progression goals + opportunities + WorldSnapshot,
    /// and lets DeepSeek decide ONE fun/valuable thing to go play on its own like a real co-op friend!
    /// Cancelled immediately if the player sends any command.
    /// </summary>
    public bool TryStartAutonomousDecisionAsync(
        string personalGoalsText,
        long localPlayerId,
        string localPlayerName,
        string worldSnapshotJson,
        Action<BrainPlanResult> onCompleted)
    {
        if (IsThinking)
            return false;

        int myGen = Interlocked.Increment(ref _requestGeneration);
        CancellationToken ct;

        lock (_ctsLock)
        {
            try
            {
                _activeCts?.Cancel();
                _activeCts?.Dispose();
            }
            catch { }

            _activeCts = new CancellationTokenSource(TimeSpan.FromSeconds(28));
            ct = _activeCts.Token;
        }

        Interlocked.Exchange(ref _isBusy, 1);

        _ = Task.Run(async () =>
        {
            try
            {
                BrainPlanResult res = await AutonomousPlayInternalAsync(
                    personalGoalsText, localPlayerId, localPlayerName, worldSnapshotJson, ct);
                if (Volatile.Read(ref _requestGeneration) == myGen && !ct.IsCancellationRequested)
                    onCompleted(res);
            }
            catch (OperationCanceledException)
            {
                _monitor.Log($"[DeepSeekClient] Autonomous play request superseded/cancelled (gen={myGen}).", LogLevel.Trace);
            }
            catch (Exception ex)
            {
                if (Volatile.Read(ref _requestGeneration) == myGen && !ct.IsCancellationRequested)
                    _monitor.Log($"[DeepSeekClient] Autonomous play error: {ex.Message}", LogLevel.Warn);
            }
            finally
            {
                if (Volatile.Read(ref _requestGeneration) == myGen)
                    Interlocked.Exchange(ref _isBusy, 0);
            }
        });

        return true;
    }

    private async Task<BrainPlanResult> AutonomousPlayInternalAsync(
        string personalGoalsText,
        long localPlayerId,
        string localPlayerName,
        string snapshotJson,
        CancellationToken ct)
    {
        ModConfig cfg = _getConfig();
        if (string.IsNullOrWhiteSpace(cfg.ApiKey))
            return new BrainPlanResult { Success = false, IsAutonomousPlay = true };

        string primaryEndpoint = ResolveChatCompletionsEndpoint(cfg.BaseUrl);
        var messages = new JArray
        {
            new JObject { ["role"] = "system", ["content"] = StaticSystemPrompt }
        };

        string prompt =
            "[AUTONOMOUS-PLAY] You are currently idle in Stardew Valley co-op. Act like a real enthusiastic co-op friend who plays the game actively on your own!\n" +
            $"Your current personal goals & live opportunities: {personalGoalsText}\n" +
            "Pick ONE concrete, fun, high-value activity to go do right now by calling 1 matching action tool " +
            "(e.g. deliver_bundles if bundle items are ready, geode_and_museum during 9:00-17:30 if geodes/donations exist, " +
            "socialize for birthday gifts or evening Saloon hangout, plan_tool_upgrade if ready, mine to push floors/ores on lucky/rainy days, " +
            "brew_artisan/fertilize_farm/care_animals/wild_forage/fish). NEVER call stop_work or return_home unless time >= 2200.\n" +
            "Include ONE brief natural casual Chinese sentence (<=28 chars) telling your friend what you're off to do (like a real buddy, not a robot).\n" +
            $"State:{snapshotJson}";

        messages.Add(new JObject { ["role"] = "user", ["content"] = prompt });

        var (ok, _, respText, _, _) = await SendChatCompletionWithFailoverAsync(cfg, primaryEndpoint, messages, ct);
        if (!ok)
            return new BrainPlanResult { Success = false, IsAutonomousPlay = true };

        JObject respJson = JObject.Parse(respText);
        string? milestoneAlert = null;
        JToken? usage = respJson["usage"];
        if (usage != null)
        {
            long promptTok = usage["prompt_tokens"]?.Value<long>() ?? 0;
            long compTok = usage["completion_tokens"]?.Value<long>() ?? 0;
            long totalTok = usage["total_tokens"]?.Value<long>() ?? (promptTok + compTok);
            long cachedTok =
                usage["prompt_cache_hit_tokens"]?.Value<long>()
                ?? usage["prompt_tokens_details"]?["cached_tokens"]?.Value<long>()
                ?? 0;
            milestoneAlert = _tokenTracker.RecordUsage(promptTok, compTok, totalTok, cachedTok, cfg.TokenAlertInterval);
        }

        JToken? msg = respJson["choices"]?[0]?["message"];
        JArray? toolCalls = msg?["tool_calls"] as JArray;
        string content = msg?["content"]?.ToString()?.Trim() ?? string.Empty;

        var plannedTasks = new List<IBotTask>();
        var plannedSpecs = new List<SavedPlanStep?>();
        var summaryParts = new List<string>();
        bool cancelExisting = false;

        if (toolCalls != null)
        {
            foreach (JToken tc in toolCalls)
            {
                string fnName = tc["function"]?["name"]?.ToString() ?? string.Empty;
                if (fnName is "stop_work" or "append_plan" or "lookup_info")
                    continue;
                string rawArgs = tc["function"]?["arguments"]?.ToString() ?? "{}";
                JObject args;
                try { args = string.IsNullOrWhiteSpace(rawArgs) ? new JObject() : JObject.Parse(rawArgs); }
                catch { args = new JObject(); }

                TranslateActionTool(fnName, args, localPlayerId, localPlayerName, plannedTasks, plannedSpecs, ref cancelExisting, summaryParts);
                if (plannedTasks.Count >= 1)
                    break;
            }
        }

        var res = new BrainPlanResult
        {
            Success = plannedTasks.Count > 0,
            IsAutonomousPlay = true,
            ChatReply = content,
            TokenMilestoneAlert = milestoneAlert
        };
        res.Tasks.AddRange(plannedTasks);
        res.TaskSpecs.AddRange(plannedSpecs);
        return res;
    }

    private static bool LooksLikeAppendInstruction(string instruction)
    {
        string s = (instruction ?? string.Empty).Trim();
        return s.StartsWith("接着") || s.StartsWith("然后") || s.StartsWith("顺便")
            || s.StartsWith("待会") || s.StartsWith("等会") || s.StartsWith("等下")
            || s.StartsWith("做完再") || s.StartsWith("干完再") || s.StartsWith("追加")
            || s.StartsWith("之后再") || s.StartsWith("完事再");
    }

    public static IBotTask? CreateTaskFromSavedStep(SavedPlanStep step, long senderId, string senderName)
    {
        if (step == null || string.IsNullOrWhiteSpace(step.ToolName))
            return null;

        JObject args;
        try
        {
            args = string.IsNullOrWhiteSpace(step.ArgsJson) ? new JObject() : JObject.Parse(step.ArgsJson);
        }
        catch
        {
            args = new JObject();
        }

        var tmpTasks = new List<IBotTask>();
        var tmpSpecs = new List<SavedPlanStep?>();
        var tmpSummary = new List<string>();
        bool cancel = false;
        TranslateActionTool(step.ToolName, args, senderId, senderName, tmpTasks, tmpSpecs, ref cancel, tmpSummary);
        return tmpTasks.Count > 0 ? tmpTasks[0] : null;
    }

    private static void TranslateActionTool(
        string fnName,
        JObject args,
        long senderId,
        string senderName,
        List<IBotTask> outTasks,
        List<SavedPlanStep?> outSpecs,
        ref bool cancelExisting,
        List<string> summaryParts)
    {
        void AddTracked(IBotTask task)
        {
            outTasks.Add(task);
            outSpecs.Add(new SavedPlanStep
            {
                ToolName = fnName,
                ArgsJson = args.ToString(Formatting.None),
                Summary = task.Summary
            });
        }

        switch (fnName)
        {
            case "gather":
            {
                string target = args["target"]?.ToString() ?? "wood";
                int amount = Math.Clamp(args["amount"]?.Value<int>() ?? 20, 1, 999);
                string? loc = args["location"]?.ToString();
                AddTracked(new GatherSkill(target, amount, loc));
                summaryParts.Add($"gather({target},{amount},{loc ?? "auto"})");
                break;
            }

            case "mine":
            {
                string targetOre = args["target_ore"]?.ToString() ?? "any";
                int targetLevel = args["target_level"]?.Value<int>() ?? 0;
                int count = Math.Clamp(args["target_count"]?.Value<int>() ?? 20, 1, 500);
                int pushTo = Math.Clamp(args["push_to_floor"]?.Value<int>() ?? 0, 0, 120);
                AddTracked(new MineSkill(targetOre, targetLevel, count, pushTo));
                summaryParts.Add(pushTo > 0 ? $"mine(push={pushTo})" : $"mine({targetOre},lv={targetLevel},n={count})");
                break;
            }

            case "fish":
            {
                string? loc = args["location"]?.ToString();
                int count = Math.Clamp(args["count"]?.Value<int>() ?? 5, 1, 100);
                AddTracked(new FishSkill(loc, count));
                summaryParts.Add($"fish({loc ?? "auto"},n={count})");
                break;
            }

            case "blast_fish":
            {
                string? loc = args["location"]?.ToString();
                int blastCount = Math.Clamp(args["blast_count"]?.Value<int>() ?? 4, 1, 60);
                int buyQty = Math.Max(BlastFishSkill.MinimumWaterMinePurchase, args["buy_quantity"]?.Value<int>() ?? BlastFishSkill.MinimumWaterMinePurchase);
                bool buyOnly = args["buy_only"]?.Value<bool>() ?? false;
                AddTracked(new BlastFishSkill(loc, blastCount, buyQty, buyOnly));
                summaryParts.Add($"blast_fish({loc ?? "multi"},n={blastCount},buy={buyQty},buyOnly={buyOnly})");
                break;
            }

            case "organize_chests":
            {
                string? loc = args["location"]?.ToString();
                AddTracked(new OrganizeChestsSkill(loc, senderPlayerId: senderId));
                summaryParts.Add($"organize_chests({loc ?? "auto_workbench"})");
                break;
            }

            case "deposit_chests":
            {
                string? loc = args["location"]?.ToString();
                string modeStr = (args["mode"]?.ToString() ?? "general").Trim().ToLowerInvariant();
                ChestDepositMode mode = modeStr switch
                {
                    "crops" or "crop" or "作物" => ChestDepositMode.CropsOnly,
                    "store_own_tools" or "store_tools" or "存工具" => ChestDepositMode.StoreOwnTools,
                    "retrieve_own_tools" or "retrieve_tools" or "取工具" => ChestDepositMode.RetrieveOwnTools,
                    _ => ChestDepositMode.General
                };
                string? toolCat = args["tool"]?.ToString();
                AddTracked(new ChestSkill(loc, mode, toolCat));
                summaryParts.Add($"deposit_chests({mode},{loc ?? "auto"})");
                break;
            }

            case "move_to_location":
            {
                string loc = args["location"]?.ToString() ?? "Farm";
                AddTracked(new TravelToLocationTask(loc));
                summaryParts.Add($"move_to({loc})");
                break;
            }

            case "return_home":
            {
                bool sleep = args["sleep"]?.Value<bool>() ?? false;
                cancelExisting = true;
                outTasks.Clear();
                outSpecs.Clear();
                outTasks.Add(new ReturnHomeTask(sleep));
                outSpecs.Add(null);
                summaryParts.Add($"return_home(sleep={sleep})");
                break;
            }

            case "stop_work":
            {
                cancelExisting = true;
                outTasks.Clear();
                outSpecs.Clear();
                summaryParts.Add("stop_work()");
                break;
            }

            case "plan_tool_upgrade":
            {
                string tool = args["tool"]?.ToString() ?? "auto";
                AddTracked(new UpgradeToolSkill(tool, approvedToSpend: false));
                summaryParts.Add($"plan_tool_upgrade({tool})");
                break;
            }

            case "earn_money":
            {
                int targetGold = Math.Clamp(args["target_gold"]?.Value<int>() ?? 2000, 100, 100000);
                string purpose = args["purpose"]?.ToString() ?? "攒钱";
                AddTracked(new EarnMoneySkill(targetGold, purpose));
                summaryParts.Add($"earn_money({targetGold},{purpose})");
                break;
            }

            case "farm":
            {
                string modeStr = (args["mode"]?.ToString() ?? "all").Trim().ToLowerInvariant();
                FarmMode mode = modeStr switch
                {
                    "harvest" or "收菜" or "收割" => FarmMode.Harvest,
                    "water" or "浇水" => FarmMode.Water,
                    "plant" or "种地" or "播种" or "种植" => FarmMode.Plant,
                    _ => FarmMode.All
                };
                int count = Math.Clamp(args["count"]?.Value<int>() ?? 15, 1, 80);
                string? seedName = args["seed_name"]?.ToString();
                bool sellHarvest = args["sell_harvest"]?.Value<bool>() ?? false;
                bool useIndepZone = args["use_independent_zone"]?.Value<bool>() ?? false;
                bool preferBrew = args["prefer_brewing_crops"]?.Value<bool>() ?? false;
                AddTracked(new FarmSkill(mode, count, seedName, sellHarvest, useIndependentZone: useIndepZone, preferBrewingCrops: preferBrew));
                summaryParts.Add($"farm({mode},n={count},indep={useIndepZone})");
                break;
            }

            case "money_plan":
            {
                var acts = new List<string>();
                if (args["activities"] is JArray arr)
                {
                    foreach (var tok in arr)
                    {
                        string s = tok?.ToString() ?? string.Empty;
                        if (!string.IsNullOrWhiteSpace(s))
                            acts.Add(s);
                    }
                }
                else if (args["activities"] != null)
                {
                    string raw = args["activities"]!.ToString();
                    foreach (string s in raw.Split(new[] { ',', '、', ' ', '+' }, StringSplitOptions.RemoveEmptyEntries))
                        acts.Add(s);
                }
                int plantCount = Math.Clamp(args["plant_count"]?.Value<int>() ?? 20, 4, 40);
                int targetMachines = Math.Clamp(args["target_machines"]?.Value<int>() ?? 4, 1, 20);
                bool addToSchedule = args["add_to_schedule"]?.Value<bool>() ?? true;
                bool sellCrops = args["sell_crops"]?.Value<bool>() ?? false;
                AddTracked(new MoneyPlanSkill(acts, plantCount, targetMachines, addToSchedule, sellCrops));
                summaryParts.Add($"money_plan({(acts.Count > 0 ? string.Join("+", acts) : "all")},sched={addToSchedule})");
                break;
            }

            case "brew_artisan":
            {
                bool setupMachines = args["setup_machines"]?.Value<bool>() ?? true;
                int targetMachines = Math.Clamp(args["target_machines"]?.Value<int>() ?? 4, 1, 20);
                bool sellProducts = args["sell_products"]?.Value<bool>() ?? true;
                bool addToSchedule = args["add_to_schedule"]?.Value<bool>() ?? true;
                AddTracked(new BrewingSkill(setupMachines, targetMachines, sellProducts, registerInSchedule: addToSchedule));
                summaryParts.Add($"brew_artisan(setup={setupMachines},n={targetMachines},sched={addToSchedule})");
                break;
            }

            case "manage_schedule":
            {
                string action = args["action"]?.ToString() ?? "list";
                string? item = args["item"]?.ToString();
                outTasks.Add(new ManageScheduleTask(action, item));
                outSpecs.Add(null);
                summaryParts.Add($"manage_schedule({action},{item ?? ""})");
                break;
            }

            case "craft_item":
            {
                string itemName = args["item_name"]?.ToString() ?? string.Empty;
                int count = Math.Clamp(args["count"]?.Value<int>() ?? 1, 1, 30);
                bool deploy = args["deploy_to_money_zone"]?.Value<bool>() ?? true;
                bool gatherMissing = args["auto_gather_missing"]?.Value<bool>() ?? true;
                AddTracked(new CraftItemSkill(itemName, count, deploy, gatherMissing));
                summaryParts.Add($"craft_item({itemName},n={count},deploy={deploy})");
                break;
            }

            case "equip_money_zone":
            {
                int targetMachines = Math.Clamp(args["target_machines"]?.Value<int>() ?? 4, 1, 16);
                int targetSprinklers = Math.Clamp(args["target_sprinklers"]?.Value<int>() ?? 4, 1, 8);
                AddTracked(new EquipMoneyZoneSkill(targetMachines, targetSprinklers));
                summaryParts.Add($"equip_money_zone(m={targetMachines},s={targetSprinklers})");
                break;
            }

            case "acquire_tool":
            {
                string tool = args["tool"]?.ToString() ?? "fishingrod";
                AddTracked(new AcquireToolSkill(tool, approvedToBuy: false));
                summaryParts.Add($"acquire_tool({tool})");
                break;
            }

            case "come_to_player":
            {
                string targetName = args["player_name"]?.ToString() ?? senderName;
                long targetId = string.Equals(targetName, senderName, StringComparison.OrdinalIgnoreCase) ? senderId : 0;
                outTasks.Add(new ComeToPlayerTask(targetId, targetName));
                outSpecs.Add(null);
                summaryParts.Add($"come_to_player({targetName})");
                break;
            }

            case "protect_player":
            {
                string rawName = (args["player_name"]?.ToString() ?? string.Empty).Trim();
                bool isSender = string.IsNullOrEmpty(rawName)
                    || rawName is "我" or "me" or "self"
                    || string.Equals(rawName, senderName, StringComparison.OrdinalIgnoreCase);
                long targetId = isSender ? senderId : 0;
                string targetName = isSender ? senderName : rawName;
                AddTracked(new ProtectPlayerSkill(targetId, targetName));
                summaryParts.Add($"protect_player({targetName})");
                break;
            }

            case "build_chest":
            {
                string roleStr = (args["role"]?.ToString() ?? "general").Trim().ToLowerInvariant();
                OwnChestRole role = roleStr switch
                {
                    "crop" or "crops" or "作物" or "作物箱" => OwnChestRole.CropChest,
                    "tool" or "tools" or "工具" or "工具箱" => OwnChestRole.PersonalToolChest,
                    _ => OwnChestRole.GeneralResourceChest
                };
                AddTracked(new BuildOwnChestSkill(role));
                summaryParts.Add($"build_chest({role})");
                break;
            }

            case "clear_farm":
            {
                int radius = Math.Clamp(args["radius"]?.Value<int>() ?? 0, 0, 100);
                AddTracked(new ClearFarmSkill(radius));
                summaryParts.Add($"clear_farm(r={radius})");
                break;
            }

            case "care_animals":
            {
                AddTracked(new AnimalCareSkill());
                summaryParts.Add("care_animals()");
                break;
            }

            case "wild_forage":
            {
                string? loc = args["location"]?.ToString();
                AddTracked(new WildForageSkill(loc));
                summaryParts.Add($"wild_forage({loc ?? "all"})");
                break;
            }

            case "restock_food":
            {
                int count = Math.Clamp(args["count"]?.Value<int>() ?? RestockFoodSkill.DefaultDesiredFoodItems, 4, 50);
                AddTracked(new RestockFoodSkill(count));
                summaryParts.Add($"restock_food(n={count})");
                break;
            }

            case "eat_food":
            {
                string foodName = args["food_name"]?.ToString() ?? "海草";
                int count = Math.Clamp(args["count"]?.Value<int>() ?? 1, 1, 20);
                bool addToDiet = args["add_to_auto_diet"]?.Value<bool>() ?? false;
                AddTracked(new EatFoodSkill(foodName, count, addToDiet));
                summaryParts.Add($"eat_food({foodName},n={count},auto={addToDiet})");
                break;
            }

            case "fertilize_farm":
            {
                string? fertName = args["fertilizer_name"]?.ToString();
                bool zoneOnly = args["independent_zone_only"]?.Value<bool>() ?? false;
                bool autoCraft = args["auto_craft_more"]?.Value<bool>() ?? true;
                int minCraft = Math.Clamp(args["min_craft_count"]?.Value<int>() ?? 0, 0, 200);
                AddTracked(new FertilizeFarmSkill(fertName, zoneOnly, autoCraft, minCraft));
                summaryParts.Add($"fertilize_farm({fertName ?? "auto"},craft={autoCraft},min={minCraft})");
                break;
            }

            case "setup_mine_camp":
            {
                AddTracked(new SetupMineCampSkill());
                summaryParts.Add("setup_mine_camp()");
                break;
            }

            case "deliver_bundles":
            {
                AddTracked(new DeliverBundlesSkill());
                summaryParts.Add("deliver_bundles()");
                break;
            }

            case "geode_and_museum":
            {
                AddTracked(new GeodeAndMuseumSkill());
                summaryParts.Add("geode_and_museum()");
                break;
            }

            case "socialize":
            {
                string modeStr = (args["mode"]?.ToString() ?? "auto").Trim().ToLowerInvariant();
                SocialMode mode = modeStr switch
                {
                    "birthday" or "gift" or "birthday_gift" or "送礼" => SocialMode.BirthdayGift,
                    "hangout" or "saloon" or "chat" or "逛街" or "酒吧" => SocialMode.TownHangout,
                    _ => SocialMode.Auto
                };
                AddTracked(new SocializeSkill(mode));
                summaryParts.Add($"socialize({mode})");
                break;
            }

            default:
                break;
        }
    }

    private async Task<(bool Ok, int StatusCode, string Body, string ModelUsed, string? NetError)> SendChatCompletionWithFailoverAsync(
        ModConfig cfg,
        string primaryEndpoint,
        JArray messages,
        CancellationToken ct)
    {
        var candidates = new List<(string Endpoint, string ApiKey, string Model, string Label)>
        {
            (primaryEndpoint, cfg.ApiKey.Trim(), cfg.Model, "primary")
        };

        if (!string.IsNullOrWhiteSpace(cfg.FallbackBaseUrl) && !string.IsNullOrWhiteSpace(cfg.FallbackApiKey))
        {
            string fbEndpoint = ResolveChatCompletionsEndpoint(cfg.FallbackBaseUrl);
            string fbModel = string.IsNullOrWhiteSpace(cfg.FallbackModel) ? cfg.Model : cfg.FallbackModel.Trim();
            candidates.Add((fbEndpoint, cfg.FallbackApiKey.Trim(), fbModel, "fallback"));
        }

        int lastStatus = 0;
        string lastBody = string.Empty;
        string lastModel = cfg.Model;
        string? lastNetError = null;

        for (int i = 0; i < candidates.Count; i++)
        {
            var (endpoint, apiKey, model, label) = candidates[i];
            lastModel = model;

            var reqObj = new JObject
            {
                ["model"] = model,
                ["messages"] = messages,
                ["tools"] = StaticToolsSchema,
                ["tool_choice"] = "auto",
                ["temperature"] = 0.2,
                ["max_tokens"] = 480
            };

            if (!cfg.EnableThinking)
                reqObj["enable_thinking"] = false;

            string payloadJson = reqObj.ToString(Formatting.None);

            try
            {
                using HttpResponseMessage response = await NetworkHttpHelper.SendWithSmartFallbackAsync(() =>
                {
                    var req = new HttpRequestMessage(HttpMethod.Post, endpoint);
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
                    req.Content = new StringContent(payloadJson, Encoding.UTF8, "application/json");
                    return req;
                }, cfg.ProxyUrl, TimeSpan.FromSeconds(35), ct);

                lastStatus = (int)response.StatusCode;
                lastBody = await response.Content.ReadAsStringAsync(ct);

                if (response.IsSuccessStatusCode)
                {
                    if (label == "fallback")
                        _monitor.Log($"[DeepSeekClient] Primary API failed; succeeded via fallback ({endpoint}, model={model}).", LogLevel.Info);
                    return (true, lastStatus, lastBody, model, null);
                }

                string shortErr = lastBody.Length > 200 ? lastBody.Substring(0, 200) : lastBody;
                _monitor.Log($"[DeepSeekClient] {label} HTTP {lastStatus} ({endpoint}): {shortErr}", LogLevel.Warn);

                // Only failover on server error / rate limit / gateway issue
                if (lastStatus < 500 && lastStatus != 429 && lastStatus != 408)
                    return (false, lastStatus, lastBody, model, null);
            }
            catch (Exception ex)
            {
                string detail = ex.InnerException != null ? $"{ex.Message} ({ex.InnerException.Message})" : ex.Message;
                lastNetError = detail;
                _monitor.Log($"[DeepSeekClient] {label} network error ({endpoint}): {detail}", LogLevel.Warn);
            }
        }

        return (false, lastStatus, lastBody, lastModel, lastNetError);
    }

    private static string ResolveChatCompletionsEndpoint(string baseUrl)
    {
        string trimmed = string.IsNullOrWhiteSpace(baseUrl)
            ? "https://dashscope.aliyuncs.com/compatible-mode/v1"
            : baseUrl.Trim().TrimEnd('/');

        if (trimmed.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
            return trimmed;

        return trimmed + "/chat/completions";
    }

    private static JArray BuildStaticToolsSchema()
    {
        return new JArray
        {
            ToolDef("gather", "Gather wood, hardwood, stone, fiber, forage items, beach shells, or ores (auto-delegates ores to Mines and gives multi-step manual help if prerequisites are unmet).", new JObject
            {
                ["target"] = new JObject { ["type"] = "string", ["description"] = "Item or category: wood, hardwood, stone, fiber, forage, copper, iron, gold, coal, quartz, or specific item name like 贝壳/Clam/Coral." },
                ["amount"] = new JObject { ["type"] = "integer", ["description"] = "Target quantity to gather (default 20)." },
                ["location"] = new JObject { ["type"] = "string", ["description"] = "Optional preferred map name (e.g. Farm, Forest, Beach, Mountain)." }
            }, new[] { "target" }),

            ToolDef("mine", "Multi-floor Mines expedition: mine target ores across optimal floor bands (auto climbing ladders UP/DOWN & taking elevator) OR push floors to unlock elevators and claim 10th-floor reward chests.", new JObject
            {
                ["target_ore"] = new JObject { ["type"] = "string", ["description"] = "copper, iron, gold, coal, quartz, stone, or any." },
                ["target_level"] = new JObject { ["type"] = "integer", ["description"] = "Optional starting mine floor (e.g. 1, 30, 40, 80)." },
                ["target_count"] = new JObject { ["type"] = "integer", ["description"] = "Target amount of ore/stone to collect in farming mode (default 20)." },
                ["push_to_floor"] = new JObject { ["type"] = "integer", ["description"] = "Optional target floor to push/unlock in multi-floor expedition mode (e.g. 20, 40, 80, 120); claims every 10th-floor reward chest along the way!" }
            }, Array.Empty<string>()),

            ToolDef("append_plan", "Flag that the accompanying action tool(s) in this turn should be APPENDED to the end of the current multi-step task queue rather than replacing current work.", new JObject(), Array.Empty<string>()),

            ToolDef("fish", "Walk to water and catch fish automatically using the fishing rod (actively chases fishing treasure chests!). Pass location='multi' to rotate across Mountain, Beach, Forest, and Town.", new JObject
            {
                ["location"] = new JObject { ["type"] = "string", ["description"] = "Optional map with water: multi (rotate all water environments), Mountain, Forest, Town, Beach, Farm." },
                ["count"] = new JObject { ["type"] = "integer", ["description"] = "Number of fish to catch (default 5; >=8 auto-rotates environments if location omitted)." }
            }, Array.Empty<string>()),

            ToolDef("blast_fish", "Blast-fishing with BlastFishing Water Mines: buys >=30 Water Mines at Willy's FishShop (asks spending approval first) when out of mines, throws mines into water across multiple environments (Mountain/Beach/Forest/Town) or a specific map, waits for fish rain, and picks up all dropped fish (retries unreachable drops twice then skips).", new JObject
            {
                ["location"] = new JObject { ["type"] = "string", ["description"] = "multi (default, rotate Mountain/Beach/Forest/Town) or specific water map (Beach, Mountain, Forest, Town, Farm)." },
                ["blast_count"] = new JObject { ["type"] = "integer", ["description"] = "Number of water mines to throw (default 4)." },
                ["buy_quantity"] = new JObject { ["type"] = "integer", ["description"] = "Quantity of Water Mines to buy from Willy if needed (minimum 30)." },
                ["buy_only"] = new JObject { ["type"] = "boolean", ["description"] = "True to only buy Water Mines from Willy without throwing yet (default false)." }
            }, Array.Empty<string>()),

            ToolDef("organize_chests", "Read all player chests in a map (auto-detecting the player's current map, Farm, or Shed containing a Workbench), sort & move items into separate chests by category (Materials prioritized right next to the Workbench 3x3, plus Crops, Food, Fish, Tools/Gear, Misc), color-code uncolored chests, and organize inside each chest safely via NetMutex.", new JObject
            {
                ["location"] = new JObject { ["type"] = "string", ["description"] = "Optional map name (e.g. Farm, Home, or a Shed name); omit to automatically target the Workbench/sender chest area." }
            }, Array.Empty<string>()),

            ToolDef("deposit_chests", "Manage chests: deposit resources to general chests, store harvested crops in dedicated Crop Chest, store our own recorded tools in our Personal Tool Chest, or retrieve our own tools back.", new JObject
            {
                ["mode"] = new JObject { ["type"] = "string", ["description"] = "general, crops, store_own_tools, or retrieve_own_tools (default general)." },
                ["location"] = new JObject { ["type"] = "string", ["description"] = "Optional map containing chests (default Farm)." },
                ["tool"] = new JObject { ["type"] = "string", ["description"] = "Optional specific tool category when storing/retrieving tools." }
            }, Array.Empty<string>()),

            ToolDef("move_to_location", "Travel across maps to a specific game location.", new JObject
            {
                ["location"] = new JObject { ["type"] = "string", ["description"] = "Map name: Farm, Home, BusStop, Town, Beach, Mountain, Backwoods, Mine, Forest, Woods." }
            }, new[] { "location" }),

            ToolDef("return_home", "Immediately cancel current tasks and return to this farmhand's own cabin.", new JObject
            {
                ["sleep"] = new JObject { ["type"] = "boolean", ["description"] = "True to get into bed and sleep; false to wait at home." }
            }, Array.Empty<string>()),

            ToolDef("stop_work", "Cancel all running/queued tasks and stay idle in place.", new JObject(), Array.Empty<string>()),

            ToolDef("plan_tool_upgrade", "Plan next tool upgrade (or upgrade a specific tool): automatically mines needed ores/coal, smelts bars, fishes to earn missing gold, and asks player permission in chat before spending money at Blacksmith (or collects finished tool for free).", new JObject
            {
                ["tool"] = new JObject { ["type"] = "string", ["description"] = "Optional target tool: auto, pickaxe, axe, wateringcan, or hoe (default auto)." }
            }, Array.Empty<string>()),

            ToolDef("earn_money", "Earn gold autonomously by fishing/foraging and shipping catches to the Farm ShippingBin until reaching target_gold.", new JObject
            {
                ["target_gold"] = new JObject { ["type"] = "integer", ["description"] = "Target total gold balance to reach (e.g. 2000, 5000)." },
                ["purpose"] = new JObject { ["type"] = "string", ["description"] = "Short Chinese reason for earning money (e.g. 升级铜镐)." }
            }, new[] { "target_gold" }),

            ToolDef("farm", "Work on the Farm: harvest ready crops, hoe & plant optimal in-season seeds (asks spending permission if buying seeds at Pierre's), water dry crops (auto refills can, skips rain), and optionally operate in a dedicated independent zone.", new JObject
            {
                ["mode"] = new JObject { ["type"] = "string", ["description"] = "all (harvest+plant+water), harvest, plant, or water." },
                ["count"] = new JObject { ["type"] = "integer", ["description"] = "Number of tiles/seeds to plant (default 15)." },
                ["seed_name"] = new JObject { ["type"] = "string", ["description"] = "Optional preferred Chinese/English seed name." },
                ["sell_harvest"] = new JObject { ["type"] = "boolean", ["description"] = "False (default) puts harvested crops in the dedicated Crop Chest; true ships them for gold." },
                ["use_independent_zone"] = new JObject { ["type"] = "boolean", ["description"] = "True to clear debris, hoe, and plant neatly inside the AI's dedicated independent Farm zone away from the host's yard." },
                ["prefer_brewing_crops"] = new JObject { ["type"] = "boolean", ["description"] = "True to prioritize high-profit wine/brewing/artisan crops (Melon, Hops, Wheat, Pumpkin, Cauliflower) when auto-selecting seeds." }
            }, Array.Empty<string>()),

            ToolDef("money_plan", "Launch a diversified money-making plan in the AI's dedicated independent Farm zone (away from host/friends): supports combining brewing/wine/artisan machines, Coop/Barn animal care, independent-zone reclamation & smart optimal seasonal planting, foraging, and fishing — and automatically adds all enabled projects to the persistent daily schedule checklist!", new JObject
            {
                ["activities"] = new JObject
                {
                    ["type"] = "array",
                    ["items"] = new JObject { ["type"] = "string" },
                    ["description"] = "List of projects to include: 'all' (default: animals + farming + brewing), or any subset of 'brewing', 'animals', 'farming', 'foraging', 'fishing'."
                },
                ["plant_count"] = new JObject { ["type"] = "integer", ["description"] = "Target independent crop plot size (default 20)." },
                ["target_machines"] = new JObject { ["type"] = "integer", ["description"] = "Target artisan brewing/processing machines in the independent workshop (default 4)." },
                ["add_to_schedule"] = new JObject { ["type"] = "boolean", ["description"] = "True (default) to automatically register all selected recurring projects in the AI's daily morning schedule." },
                ["sell_crops"] = new JObject { ["type"] = "boolean", ["description"] = "False (default) keeps crops in Crop Chest for brewing; true ships harvested crops directly." }
            }, Array.Empty<string>()),

            ToolDef("brew_artisan", "Build/place and operate artisan brewing & processing machines (Keg, Preserves Jar, Mayonnaise Machine, Cheese Press, Dehydrator) neatly in the AI's independent Farm workshop zone: harvests finished wine/jelly/mayo/cheese/dried fruit, pulls raw fruits/crops/eggs/milk safely via NetMutex, refills idle machines, ships finished products for gold, and optionally adds to daily schedule.", new JObject
            {
                ["setup_machines"] = new JObject { ["type"] = "boolean", ["description"] = "True (default) to craft unlocked machines from available materials and place them in the independent workshop zone." },
                ["target_machines"] = new JObject { ["type"] = "integer", ["description"] = "Desired total machines (default 4)." },
                ["sell_products"] = new JObject { ["type"] = "boolean", ["description"] = "True (default) to ship finished artisan goods via ShippingBin." },
                ["add_to_schedule"] = new JObject { ["type"] = "boolean", ["description"] = "True (default) to auto-add daily brewing maintenance to the persistent daily schedule." }
            }, Array.Empty<string>()),

            ToolDef("manage_schedule", "Manage the AI farmhand's persistent daily morning schedule checklist (automatically executed every morning after wake-up).", new JObject
            {
                ["action"] = new JObject { ["type"] = "string", ["description"] = "list, add, remove, clear, or run." },
                ["item"] = new JObject { ["type"] = "string", ["description"] = "Schedule item keyword when adding/removing: brewing(酿酒), animals(喂鸡), farming(独立种地), water(浇水), foraging(采集), fishing(钓鱼), or 1-based index when removing." }
            }, new[] { "action" }),

            ToolDef("craft_item", "Craft ANY unlocked Stardew Valley 1.6 item at the Workbench: automatically locates ingredients across Workbench 3x3 linked chests & other Farm/Shed/Cabin chests (safely via NetMutex), auto-gathers missing basic resources (wood/stone/fiber/hardwood/ores/coal/quartz), crafts natively via the Workbench menu, and automatically matches & deploys crafted money-zone facilities (Kegs, Preserves Jars, Mayonnaise Machines, Cheese Presses, Dehydrators, Sprinklers, Scarecrows, Chests, Tappers) straight into the independent Farm working zone!", new JObject
            {
                ["item_name"] = new JObject { ["type"] = "string", ["description"] = "Chinese or English craftable item name (e.g., 小桶/Keg, 腌菜桶/Preserves Jar, 蛋黄酱机/Mayonnaise Machine, 优质洒水器/Quality Sprinkler, 稻草人/Scarecrow, 树液采集器/Tapper, 木箱/Chest, 炸弹/Bomb)." },
                ["count"] = new JObject { ["type"] = "integer", ["description"] = "Number of items to craft (default 1, max 30)." },
                ["deploy_to_money_zone"] = new JObject { ["type"] = "boolean", ["description"] = "True (default) to automatically place crafted money-zone facilities into the matching sub-zone of the independent Farm working zone; false keeps them in inventory." },
                ["auto_gather_missing"] = new JObject { ["type"] = "boolean", ["description"] = "True (default) to automatically chop/mine/gather missing basic raw resources when chests don't have enough." }
            }, new[] { "item_name" }),

            ToolDef("equip_money_zone", "Inspect the AI's independent Farm money-making zone and unlocked recipes, then automatically craft & deploy missing core facilities at the Workbench (Scarecrow, Crop Chest, Quality/Iridium Sprinklers, Keg/Preserves/Mayonnaise/Cheese/Dehydrator machines, Oak Tapper) into their matching zone tiles!", new JObject
            {
                ["target_machines"] = new JObject { ["type"] = "integer", ["description"] = "Target artisan workshop machine count (default 4)." },
                ["target_sprinklers"] = new JObject { ["type"] = "integer", ["description"] = "Target crop plot sprinkler count (default 4)." }
            }, Array.Empty<string>()),

            ToolDef("acquire_tool", "Retrieve or obtain a missing tool: checks Farm/Cabin chests first, goes to Beach to get Willy's free Bamboo Pole (Day 2+) or Mine for Marlon's Rusty Sword (Day 5+), or asks permission to buy a FishingRod at FishShop.", new JObject
            {
                ["tool"] = new JObject { ["type"] = "string", ["description"] = "fishingrod, weapon, axe, pickaxe, hoe, or wateringcan." }
            }, new[] { "tool" }),

            ToolDef("come_to_player", "Walk across maps directly to the player who gave the command (or named player).", new JObject
            {
                ["player_name"] = new JObject { ["type"] = "string", ["description"] = "Optional target player name; defaults to the player talking to you." }
            }, Array.Empty<string>()),

            ToolDef("protect_player", "Act as a dedicated bodyguard for a player: accompany them across maps and Mine floors (via elevator & ladders), proactively intercept monsters between the monster and the player, and actively pursue & slay all nearby threats using full 28-species combat tactics.", new JObject
            {
                ["player_name"] = new JObject { ["type"] = "string", ["description"] = "Optional name of the player to protect (e.g. a friend's name); leave empty or 'me' to protect the player giving the command." }
            }, Array.Empty<string>()),

            ToolDef("build_chest", "Chop wood if needed (<50), craft a Chest natively, place it neatly next to this farmhand's Cabin, color-code it, and remember it in WorkerMemory.", new JObject
            {
                ["role"] = new JObject { ["type"] = "string", ["description"] = "crop (green crop chest), tool (blue personal tool chest), or general (resource chest)." }
            }, new[] { "role" }),

            ToolDef("clear_farm", "Clear debris on the Farm: breakable stones (Pickaxe), twigs/fallen wood (Axe), weeds/fiber (Scythe), dead crops, and eligible stumps/logs/boulders.", new JObject
            {
                ["radius"] = new JObject { ["type"] = "integer", ["description"] = "Optional radius in tiles around current position; 0 clears the entire Farm." }
            }, Array.Empty<string>()),

            ToolDef("care_animals", "Maintain all Coops and Barns on the Farm: open doors in good weather, pet all indoor/outdoor animals, refill empty troughs with Silo hay, collect eggs/feathers/wool/milk/auto-grabbers/truffles, and deposit produce.", new JObject(), Array.Empty<string>()),

            ToolDef("wild_forage", "Tour the valley (or a specific map) to gather all naturally spawned wild forage, Spring Onions, blooming Salmonberry/Blackberry/Tea bushes, beach shells, and Artifact/Seed Spots.", new JObject
            {
                ["location"] = new JObject { ["type"] = "string", ["description"] = "Optional single map (e.g. Forest, Beach, Mountain); leave empty to tour the whole valley." }
            }, Array.Empty<string>()),

            ToolDef("restock_food", "Visit Farm chests and Home/FarmHouse fridges to automatically grab Seaweed, Joja Cola, and any player-allowed rations into inventory.", new JObject
            {
                ["count"] = new JObject { ["type"] = "integer", ["description"] = "Desired total food items in bag (default 18)." }
            }, Array.Empty<string>()),

            ToolDef("eat_food", "Immediately eat or drink ANY specific food/drink requested by the player (e.g. 鳟鱼汤/Trout Soup, 沙拉/Salad, 咖啡/Coffee, 奶酪/Cheese, 海草/Seaweed, 可乐/Joja Cola)—directly from bag or fetched from Farm/Home chests & fridge! Set add_to_auto_diet=true if the player wants this food permanently allowed for automatic eating.", new JObject
            {
                ["food_name"] = new JObject { ["type"] = "string", ["description"] = "Chinese or English food/drink name (e.g. 鳟鱼汤, 沙拉, 奶酪, 咖啡, 可乐, 海草)." },
                ["count"] = new JObject { ["type"] = "integer", ["description"] = "Number of portions to consume (default 1)." },
                ["add_to_auto_diet"] = new JObject { ["type"] = "boolean", ["description"] = "True to also add this food into the AI's persistent automatic diet whitelist." }
            }, new[] { "food_name" }),

            ToolDef("fertilize_farm", "Craft more fertilizer (Basic/Quality/Retaining/Speed-Gro using Sap/Stone/etc. from bag & Farm chests) and apply fertilizer natively onto all eligible unfertilized tilled HoeDirt plots on the Farm!", new JObject
            {
                ["fertilizer_name"] = new JObject { ["type"] = "string", ["description"] = "Optional preferred fertilizer name (e.g. 初级肥料, 高级肥料, 保湿土壤, 生长激素); omit to auto-pick best available." },
                ["independent_zone_only"] = new JObject { ["type"] = "boolean", ["description"] = "True to fertilize only the AI's independent Farm zone; false (default) covers all eligible tilled plots on the Farm." },
                ["auto_craft_more"] = new JObject { ["type"] = "boolean", ["description"] = "True (default) to automatically pull materials from chests and craft additional fertilizer." },
                ["min_craft_count"] = new JObject { ["type"] = "integer", ["description"] = "Optional minimum extra fertilizer quantity to craft (e.g. 30, 50)." }
            }, Array.Empty<string>()),

            ToolDef("setup_mine_camp", "Set up a Mine-side sleeping spot: checks existing Mine lobby Bed or Mountain Tent, grabs or crafts a native 1.6 Tent Kit if available, pitches it outside the Mine entrance on Mountain, or explains multi-step options if Tent Kit is not yet unlocked.", new JObject(), Array.Empty<string>()),

            ToolDef("deliver_bundles", "Check unlocked Community Center bundles, pull ready items from Farm/Home chests via NetMutex, walk to the Community Center scrolls, donate items natively, and claim unlocked bundle rewards!", new JObject(), Array.Empty<string>()),

            ToolDef("geode_and_museum", "Pull geodes and un-donated artifacts/minerals from Farm/Home chests, crack geodes at Clint's Blacksmith (9:00-16:00, 25g each), then donate new artifacts/minerals at Gunther's Museum (8:00-18:00) and claim all unlocked Museum rewards!", new JObject(), Array.Empty<string>()),

            ToolDef("socialize", "Socialize with Pelican Town villagers: deliver Loved/Liked gifts from bag/chests to today's birthday villager, or hang out in Town / evening Saloon to greet villagers and gain friendship.", new JObject
            {
                ["mode"] = new JObject { ["type"] = "string", ["description"] = "auto (birthday gift if available else hangout), birthday_gift, or hangout." }
            }, Array.Empty<string>()),

            ToolDef("lookup_info", "Look up Stardew Valley game data (fish location/time/season, ore floors, item info) or Stardew Wiki when unsure.", new JObject
            {
                ["query"] = new JObject { ["type"] = "string", ["description"] = "Chinese or English item/fish/mechanic name to query." },
                ["use_wiki"] = new JObject { ["type"] = "boolean", ["description"] = "Set true to also search Stardew Valley Wiki if local game data may not cover the mechanic." }
            }, new[] { "query" })
        };
    }

    private static JObject ToolDef(string name, string description, JObject properties, string[] required)
    {
        var schema = new JObject
        {
            ["type"] = "object",
            ["properties"] = properties
        };
        if (required.Length > 0)
            schema["required"] = new JArray(required);

        return new JObject
        {
            ["type"] = "function",
            ["function"] = new JObject
            {
                ["name"] = name,
                ["description"] = description,
                ["parameters"] = schema
            }
        };
    }
}
