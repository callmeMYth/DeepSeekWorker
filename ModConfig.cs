namespace DeepSeekWorker;

/// <summary>
/// Configuration for DeepSeekWorker (saved to config.json).
/// Keep ApiKey empty in source; place actual key in deployed config.json.
/// </summary>
public sealed class ModConfig
{
    /// <summary>Master switch for the AI worker.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// When true (recommended for dual-instance play sharing the same Mods folder),
    /// DeepSeekWorker only activates when launched with environment variable DEEPSEEK_AI_WORKER=1
    /// (via Launch-AI-Client.bat). Your normal main window skips all Harmony patches and stays untouched.
    /// </summary>
    public bool RequireLaunchEnvVar { get; set; } = true;

    /// <summary>OpenAI-compatible API key (e.g., DashScope / DeepSeek).</summary>
    public string ApiKey { get; set; } = string.Empty;

    /// <summary>
    /// OpenAI-compatible base URL or full chat/completions endpoint.
    /// If it ends with "/v1", "/chat/completions" is appended automatically.
    /// </summary>
    public string BaseUrl { get; set; } = "https://maas-api.antdigital.com/v1";

    /// <summary>Model name (default fast non-thinking model).</summary>
    public string Model { get; set; } = "deepseek-v4.1-flash-1214";

    /// <summary>
    /// Optional explicit proxy URL (e.g. "http://127.0.0.1:7897").
    /// Leave empty to auto-detect live Windows system proxy and auto-fallback to direct connection.
    /// Set to "direct" to disable proxy.
    /// </summary>
    public string ProxyUrl { get; set; } = string.Empty;

    /// <summary>Optional fallback OpenAI-compatible base URL used automatically if primary API is unreachable.</summary>
    public string FallbackBaseUrl { get; set; } = string.Empty;

    /// <summary>Optional API key for FallbackBaseUrl.</summary>
    public string FallbackApiKey { get; set; } = string.Empty;

    /// <summary>Optional model name for FallbackBaseUrl.</summary>
    public string FallbackModel { get; set; } = string.Empty;

    /// <summary>Whether to enable thinking mode on providers that support enable_thinking (false saves tokens).</summary>
    public bool EnableThinking { get; set; } = false;

    /// <summary>Chat prefix required to trigger the AI (default single letter "a"); all other chatter is ignored.</summary>
    public string TriggerPrefix { get; set; } = "a";

    /// <summary>Prefix prepended to outgoing AI chat messages (when speaking is required).</summary>
    public string ReplyPrefix { get; set; } = "[AI] ";

    /// <summary>
    /// Silent mode (default false): when false, the AI replies briefly in chat to confirm where it is going
    /// and what it is doing (generated locally at 0 extra output tokens). Toggle anytime via "@ai silent on/off".
    /// </summary>
    public bool SilentMode { get; set; } = false;

    /// <summary>Cumulative token consumption milestone interval for chat reminders (default 1,000,000 = 1M tokens).</summary>
    public long TokenAlertInterval { get; set; } = 1_000_000;

    /// <summary>Maximum number of conversation turns kept in the sliding window to save prompt tokens.</summary>
    public int MaxHistoryTurns { get; set; } = 5;

    /// <summary>Allow the AI to query Stardew Valley Wiki (cached locally) when local game data is insufficient.</summary>
    public bool EnableWikiLookup { get; set; } = true;

    /// <summary>
    /// Enable autonomous failure recovery &amp; replanning via DeepSeek:
    /// when a local skill fails or gets blocked, automatically analyze the failure reason + live WorldSnapshot
    /// and plan prerequisite/alternative actions instead of giving up immediately (capped to prevent loops).
    /// </summary>
    public bool EnableAutoFailureRecovery { get; set; } = true;

    /// <summary>Maximum consecutive autonomous failure-recovery replans before stopping and asking the player (default 2).</summary>
    public int MaxAutoRecoveryAttempts { get; set; } = 2;

    /// <summary>
    /// Proactive advisor briefing verbosity:
    /// 0 = Quiet (no morning/evening briefings),
    /// 1 = Normal (concise practical birthday/stock/quest/bundle/crop-profit tips, default),
    /// 2 = Detailed (includes full crop profit ranking and extra bundle progress).
    /// </summary>
    public int ChatterLevel { get; set; } = 1;

    /// <summary>
    /// When idle and healthy, automatically accompany the host or a friend into the Mines for monster protection
    /// (can be stopped anytime with "a 停" or toggled with "a 自动陪矿 开/关").
    /// </summary>
    public bool AutoAccompanyMine { get; set; } = true;

    /// <summary>Automatically export a sanitized Markdown bug diagnostic report to Mods/DeepSeekWorker/logs/ on unrecovered failures.</summary>
    public bool AutoExportBugReportOnFailure { get; set; } = true;

    /// <summary>
    /// Whether gold-spending actions (tool upgrades, buying seeds/rods/water mines) require explicit "a 同意" approval.
    /// Default false (auto-execute directly &amp; announce cost in chat). Toggle anytime via "a 花钱审批 开/关".
    /// </summary>
    public bool RequireSpendingApproval { get; set; } = false;

    /// <summary>
    /// Enable autonomous play when idle: AI maintains personal progression goals (bundles, museum, tool upgrades,
    /// mine push, fishing, socializing) and picks what to play on its own instead of standing idle.
    /// Toggle anytime via "a 自主游玩 开/关".
    /// </summary>
    public bool EnableAutonomousPlay { get; set; } = true;

    /// <summary>Automatically water all dry crops on the Farm every sunny morning after waking up.</summary>
    public bool AutoWaterEveryMorning { get; set; } = true;

    /// <summary>Automatically run the AI's persistent DailySchedule checklist every morning after waking up.</summary>
    public bool AutoRunDailySchedule { get; set; } = true;

    /// <summary>Show native multiplayer overhead Emote bubbles when watering crops or meeting players.</summary>
    public bool EnableSocialEmotes { get; set; } = true;

    /// <summary>Minimum stamina ratio (0.0 - 1.0) before ReflexGuard eats food.</summary>
    public float MinStaminaRatio { get; set; } = 0.25f;

    /// <summary>Minimum health ratio (0.0 - 1.0) before ReflexGuard eats food (proactively stays healthy in mines).</summary>
    public float MinHealthRatio { get; set; } = 0.50f;

    /// <summary>Enable Mine X-Ray prediction integrated with JoXW.Predictor for 1-hit ladder rushing and fast resource mining.</summary>
    public bool EnableMinePredictor { get; set; } = true;

    /// <summary>Allow built-in Stardew 1.6 deterministic mine RNG prediction even if JoXW.Predictor is temporarily absent.</summary>
    public bool AllowBuiltInMinePredictor { get; set; } = true;

    /// <summary>
    /// Survival-first mining mode (default true): avoid unnecessary combat while mining,
    /// route around monsters, only perform quick self-defense knockback/sidestep when in immediate danger,
    /// and maximize safe ore throughput! (Bodyguard mode & mandatory Infested-floor clearing still fight normally.)
    /// </summary>
    public bool MineAvoidCombat { get; set; } = true;

    /// <summary>Automatically grab Seaweed, Green Algae, White Algae and cheap rations from Farm/Home chests before mining or when running dry.</summary>
    public bool AutoRestockFoodForMining { get; set; } = true;

    /// <summary>Prefer sleeping in a Mine lobby Bed or a native 1.6 Tent outside the Mine entrance when near the Mines.</summary>
    public bool PreferMineCampSleep { get; set; } = true;

    /// <summary>In-game 24h time (e.g., 2400 = 00:00 Midnight) to automatically return home and sleep.</summary>
    public int CurfewTime { get; set; } = 2400;

    /// <summary>Preferred map name for chest deposit when inventory is full.</summary>
    public string PreferredChestMap { get; set; } = "Farm";

    /// <summary>Minimum edible food stacks to keep in inventory when depositing to chests.</summary>
    public int FoodReserveStacks { get; set; } = 2;

    /// <summary>
    /// Whether commands typed manually in the AI client's own chatbox are accepted.
    /// Bot-generated replies are always ignored to prevent self-trigger loops.
    /// </summary>
    public bool AllowSelfChatCommands { get; set; } = true;

    /// <summary>Prevent the game from pausing or throttling FPS when the window loses focus.</summary>
    public bool DisableBackgroundPause { get; set; } = true;

    /// <summary>
    /// Suppress physical keyboard/mouse/gamepad polling while the AI window is unfocused,
    /// so playing in the main window never leaks inputs into the background AI window.
    /// </summary>
    public bool IsolateUnfocusedInput { get; set; } = true;
}
