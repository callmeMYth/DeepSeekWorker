using DeepSeekWorker.Core;
using DeepSeekWorker.Movement;
using Microsoft.Xna.Framework;
using StardewModdingAPI;
using StardewValley;
using StardewValley.Locations;
using StardewValley.Menus;
using StardewValley.Objects;
using StardewValley.TerrainFeatures;
using SObject = StardewValley.Object;

namespace DeepSeekWorker.Skills;

/// <summary>
/// A* move to a specific tile inside the current map.
/// </summary>
public sealed class MoveToTileTask : IBotTask
{
    private readonly Point _target;
    private readonly bool _adjacentOnly;
    private bool _started;

    public string Name => "MoveToTile";
    public string Summary => $"寻路到 ({_target.X},{_target.Y})";

    public MoveToTileTask(Point target, bool adjacentOnly = false)
    {
        _target = target;
        _adjacentOnly = adjacentOnly;
    }

    public TaskTickResult Tick(BotContext ctx)
    {
        if (Game1.player == null || Game1.currentLocation == null || Game1.isWarping || Game1.globalFade || Game1.eventUp)
            return TaskTickResult.Running();

        if (!_started || !ctx.Pathfinder.IsActive)
        {
            _started = true;
            if (!ctx.Pathfinder.StartPath(Game1.currentLocation, _target, _adjacentOnly, allowGoalTileBlocked: !_adjacentOnly))
                return TaskTickResult.Failed($"无法找到通往 ({_target.X},{_target.Y}) 的路径");
        }

        return ctx.Pathfinder.TickFollow(ctx.Player) switch
        {
            PathFollowStatus.Arrived => TaskTickResult.Completed($"已到达 ({_target.X},{_target.Y})"),
            PathFollowStatus.StuckOrUnreachable => TaskTickResult.Failed($"前往 ({_target.X},{_target.Y}) 被阻挡"),
            _ => TaskTickResult.Running()
        };
    }

    public void OnSuspend(BotContext ctx)
    {
        _started = false;
        ctx.Pathfinder.Clear(ctx.Player);
    }
}

/// <summary>
/// Cross-location navigation task powered by <see cref="LocationGraph"/> BFS and multi-goal <see cref="TilePathfinder"/> A*.
/// Properly handles:
/// - Out-of-bounds border warps (e.g. BusStop->Town X=65, Farm->BusStop, Town->Beach)
/// - LockedDoorWarp shops (Blacksmith, SeedShop, FishShop)
/// - Waiting patiently during warp fade/loading frames without failing
/// - Exiting UndergroundMine ladders cleanly
/// </summary>
public sealed class TravelToLocationTask : IBotTask
{
    private readonly string _rawTarget;
    private string _resolvedTarget = string.Empty;
    private List<LocationTransition>? _route;
    private int _stepIndex;
    private bool _stepPathStarted;
    private Point _matchedRawWarpTile;
    private int _interactCooldown;
    private int _transitionWaitTicks;
    private int _nudgeTicks;
    private int _stuckRetryCount;

    public string Name => "TravelToLocation";
    public string Summary => $"前往{LocationGraph.FormatDisplayName(_rawTarget)}";

    public TravelToLocationTask(string targetLocation)
    {
        _rawTarget = targetLocation;
    }

    public TaskTickResult Tick(BotContext ctx)
    {
        // Patiently wait during map warps, fades, cutscenes, or loading frames!
        if (Game1.player == null || Game1.currentLocation == null || Game1.isWarping || Game1.globalFade || Game1.eventUp)
        {
            ctx.Player.StopMovement();
            return TaskTickResult.Running();
        }

        if (string.IsNullOrEmpty(_resolvedTarget))
            _resolvedTarget = LocationGraph.ResolveLocationName(_rawTarget);

        string currentName = Game1.currentLocation.NameOrUniqueName;
        if (string.Equals(currentName, _resolvedTarget, StringComparison.OrdinalIgnoreCase))
        {
            ctx.Pathfinder.Clear(ctx.Player);
            return TaskTickResult.Completed($"已到达 {LocationGraph.FormatDisplayName(_resolvedTarget)}");
        }

        // Handle Mine exit confirmation dialogue ("ExitMine") when exiting UndergroundMine
        if (Game1.activeClickableMenu is DialogueBox db && db.isQuestion)
        {
            if (_interactCooldown == 0 && TryClickFirstDialogueOption(db))
            {
                _interactCooldown = 30;
                _transitionWaitTicks = 40;
                return TaskTickResult.Running();
            }
            return TaskTickResult.Running();
        }

        // Handle MineElevatorMenu opened via floor elevator (tile 112) -> click floor "0" to exit directly to Mine lobby!
        if (Game1.activeClickableMenu is MineElevatorMenu elevMenu && Game1.currentLocation is MineShaft)
        {
            ClickableComponent? lobbyBtn = elevMenu.elevators.FirstOrDefault(cc => cc.name == "0");
            if (lobbyBtn != null)
            {
                elevMenu.receiveLeftClick(lobbyBtn.bounds.Center.X, lobbyBtn.bounds.Center.Y, playSound: false);
                _transitionWaitTicks = 45;
                return TaskTickResult.Running();
            }
            elevMenu.exitThisMenu(playSound: false);
        }

        if (Game1.activeClickableMenu != null || !Game1.player.CanMove)
        {
            ctx.Player.StopMovement();
            return TaskTickResult.Running();
        }

        if (_transitionWaitTicks > 0)
        {
            _transitionWaitTicks--;
            return TaskTickResult.Running();
        }

        if (_interactCooldown > 0)
            _interactCooldown--;

        // Compute or re-compute BFS route whenever we enter a new map
        if (_route == null || _stepIndex >= _route.Count ||
            !string.Equals(_route[_stepIndex].FromLocation, currentName, StringComparison.OrdinalIgnoreCase))
        {
            _route = ctx.Graph.FindRoute(currentName, _resolvedTarget);
            _stepIndex = 0;
            _stepPathStarted = false;
            _nudgeTicks = 0;
            ctx.Pathfinder.Clear(ctx.Player);

            if (_route == null)
                return TaskTickResult.Failed($"无法规划从 {LocationGraph.FormatDisplayName(currentName)} 到 {LocationGraph.FormatDisplayName(_resolvedTarget)} 的路线");

            if (_route.Count == 0)
                return TaskTickResult.Completed($"已到达 {LocationGraph.FormatDisplayName(_resolvedTarget)}");

            ctx.Monitor.Log($"[Travel] Planned {_route.Count} hops: {string.Join(" -> ", _route.Select(r => r.ToLocation))}", LogLevel.Info);
        }

        LocationTransition hop = _route[_stepIndex];

        // Check whether we are genuinely near the target warp/door before allowing border-nudge or door interaction!
        // Fixes the classic "stopped in middle of BusStop/Town road" bug where ReflexGuard cleared Pathfinder and
        // TravelToLocationTask mistook PathFollowStatus.Idle for having arrived at the border!
        bool nearTargetWarp = _stepPathStarted && IsCloseToAnyTrigger(Game1.currentLocation, Game1.player.TilePoint, hop, _matchedRawWarpTile);

        if (!_stepPathStarted || (!ctx.Pathfinder.IsActive && !nearTargetWarp))
        {
            _stepPathStarted = true;
            _nudgeTicks = 0;

            bool started = ctx.Pathfinder.StartPathToAnyWarpTile(
                Game1.currentLocation,
                hop.TriggerTiles,
                hop.RequiresActionPress,
                out _matchedRawWarpTile);

            if (!started)
            {
                _stuckRetryCount++;
                if (_stuckRetryCount <= 3)
                {
                    ctx.Monitor.Log($"[Travel] Path attempt {_stuckRetryCount}/3 failed for {hop.Description}; waiting briefly to retry.", LogLevel.Trace);
                    _stepPathStarted = false;
                    _transitionWaitTicks = 24;
                    return TaskTickResult.Running();
                }

                ctx.Monitor.Log($"[Travel] Failed to path to any trigger tile for {hop.Description} (count={hop.TriggerTiles.Count}).", LogLevel.Warn);
                return TaskTickResult.Failed($"在 {LocationGraph.FormatDisplayName(currentName)} 暂时找不到通往 {LocationGraph.FormatDisplayName(hop.ToLocation)} 的路");
            }
        }

        if (ctx.Pathfinder.IsActive)
        {
            PathFollowStatus status = ctx.Pathfinder.TickFollow(ctx.Player);
            if (status == PathFollowStatus.Moving)
                return TaskTickResult.Running();

            if (status == PathFollowStatus.StuckOrUnreachable)
            {
                _stuckRetryCount++;
                _stepPathStarted = false;
                if (_stuckRetryCount <= 3)
                {
                    // Road NPCs (Pam/villagers) or brief corner snags clear quickly — wait & replan before giving up!
                    ctx.Monitor.Log($"[Travel] Temporarily blocked on road toward {hop.ToLocation} (retry {_stuckRetryCount}/3); replanning.", LogLevel.Info);
                    _transitionWaitTicks = 24;
                    return TaskTickResult.Running();
                }

                _route = null;
                return TaskTickResult.Failed($"前往 {LocationGraph.FormatDisplayName(hop.ToLocation)} 的出口受阻");
            }
        }

        // Map may have already changed right as we reached the warp!
        if (!string.Equals(Game1.currentLocation.NameOrUniqueName, hop.FromLocation, StringComparison.OrdinalIgnoreCase))
        {
            _stepIndex++;
            _stepPathStarted = false;
            _nudgeTicks = 0;
            _stuckRetryCount = 0;
            return TaskTickResult.Running();
        }

        // Safety check: if we still aren't actually close to the border/door, replan immediately instead of blindly nudging in the middle of the road!
        if (!IsCloseToAnyTrigger(Game1.currentLocation, Game1.player.TilePoint, hop, _matchedRawWarpTile))
        {
            _stepPathStarted = false;
            return TaskTickResult.Running();
        }

        // Arrived at the landing tile right next to / on top of the warp or door:
        if (hop.RequiresActionPress)
        {
            if (_interactCooldown == 0)
            {
                ctx.Player.TryInteractTile(_matchedRawWarpTile);

                // When exiting a MineShaft, if the primary tile didn't open the menu/warp, also try other adjacent exit tiles (115/112)
                if (Game1.currentLocation is MineShaft && Game1.activeClickableMenu == null && !Game1.isWarping)
                {
                    foreach (Point alt in hop.TriggerTiles)
                    {
                        if (alt != _matchedRawWarpTile && Math.Abs(alt.X - Game1.player.TilePoint.X) + Math.Abs(alt.Y - Game1.player.TilePoint.Y) <= 2)
                        {
                            ctx.Player.TryInteractTile(alt);
                            if (Game1.activeClickableMenu != null || Game1.isWarping)
                                break;
                        }
                    }
                }

                _interactCooldown = 26;
                _transitionWaitTicks = 22;
                _nudgeTicks++;
                int maxAttempts = Game1.currentLocation is MineShaft ? 12 : 6;
                if (_nudgeTicks > maxAttempts)
                {
                    return TaskTickResult.Failed($"无法打开前往 {LocationGraph.FormatDisplayName(hop.ToLocation)} 的门（可能未到营业时间或门锁着）");
                }
            }
        }
        else
        {
            // Push cleanly into the actual raw warp coordinate (which may be at X=-1, X=LayerWidth, Y=-1, or Y=LayerHeight)
            _nudgeTicks++;
            Point cur = Game1.player.TilePoint;
            var (w, h) = TilePathfinder.GetMapSize(Game1.currentLocation);

            int dx = _matchedRawWarpTile.X - cur.X;
            int dy = _matchedRawWarpTile.Y - cur.Y;

            bool goLeft = dx < 0 || (_matchedRawWarpTile.X <= 0 && cur.X <= 1);
            bool goRight = dx > 0 || (_matchedRawWarpTile.X >= w - 1 && cur.X >= w - 2);
            bool goUp = dy < 0 || (_matchedRawWarpTile.Y <= 0 && cur.Y <= 1);
            bool goDown = dy > 0 || (_matchedRawWarpTile.Y >= h - 1 && cur.Y >= h - 2);

            if (!goLeft && !goRight && !goUp && !goDown)
            {
                // Standing right on an interior floor warp without triggering yet -> nudge toward warp pixel center
                int wx = _matchedRawWarpTile.X * Game1.tileSize + 32;
                int wy = _matchedRawWarpTile.Y * Game1.tileSize + 32;
                Point sp = Game1.player.StandingPixel;
                goLeft = wx < sp.X - 4;
                goRight = wx > sp.X + 4;
                goUp = wy < sp.Y - 4;
                goDown = wy > sp.Y + 4;
            }

            ctx.Player.SetMovement(goUp, goDown, goLeft, goRight);

            if (_nudgeTicks > 150) // ~2.5s nudging without warp firing -> replan
            {
                ctx.Player.StopMovement();
                _stepPathStarted = false;
                _nudgeTicks = 0;
                return TaskTickResult.Failed($"走到 {LocationGraph.FormatDisplayName(hop.ToLocation)} 边界但未触发过图");
            }
        }

        return TaskTickResult.Running();
    }

    public void OnSuspend(BotContext ctx)
    {
        _stepPathStarted = false;
        ctx.Pathfinder.Clear(ctx.Player);
    }

    private static bool IsCloseToAnyTrigger(GameLocation loc, Point myTile, LocationTransition hop, Point matchedRaw)
    {
        int maxDist = hop.RequiresActionPress ? 2 : 3;
        Point clampedMatched = TilePathfinder.ClampToMapBounds(loc, matchedRaw);
        if (Math.Abs(myTile.X - clampedMatched.X) + Math.Abs(myTile.Y - clampedMatched.Y) <= maxDist)
            return true;

        foreach (Point raw in hop.TriggerTiles)
        {
            Point c = TilePathfinder.ClampToMapBounds(loc, raw);
            if (Math.Abs(myTile.X - c.X) + Math.Abs(myTile.Y - c.Y) <= maxDist)
                return true;
        }
        return false;
    }

    public static bool TryClickFirstDialogueOption(DialogueBox db)
    {
        return DialogueHelper.TrySelectFirstOption(db);
    }
}

/// <summary>
/// Travel to another player (host or friend) across maps and stop right next to them.
/// </summary>
public sealed class ComeToPlayerTask : IBotTask
{
    private readonly long _targetPlayerId;
    private readonly string _targetPlayerName;
    private TravelToLocationTask? _travel;
    private Point _lastTrackedTile;
    private bool _pathStarted;
    private int _retrackTicks;

    public string Name => "ComeToPlayer";
    public string Summary => $"去找 {_targetPlayerName}";

    public ComeToPlayerTask(long targetPlayerId, string targetPlayerName)
    {
        _targetPlayerId = targetPlayerId;
        _targetPlayerName = targetPlayerName;
    }

    public TaskTickResult Tick(BotContext ctx)
    {
        if (Game1.player == null || Game1.currentLocation == null || Game1.isWarping || Game1.globalFade || Game1.eventUp)
            return TaskTickResult.Running();

        Farmer? target = FindTargetFarmer();
        if (target == null || target.currentLocation == null)
            return TaskTickResult.Failed($"找不到玩家 {_targetPlayerName} 的位置");

        if (target.UniqueMultiplayerID == Game1.player.UniqueMultiplayerID)
            return TaskTickResult.Completed("我就在原地呢");

        string targetLocName = target.currentLocation.NameOrUniqueName;
        if (!string.Equals(Game1.currentLocation.NameOrUniqueName, targetLocName, StringComparison.OrdinalIgnoreCase))
        {
            _pathStarted = false;
            if (_travel == null || !string.Equals(_travel.Summary, $"前往{LocationGraph.FormatDisplayName(targetLocName)}", StringComparison.Ordinal))
                _travel = new TravelToLocationTask(targetLocName);

            TaskTickResult nav = _travel.Tick(ctx);
            if (nav.State == TaskTickState.Failed)
                return TaskTickResult.Failed($"前往 {_targetPlayerName} 所在地图失败: {nav.Message}");

            return TaskTickResult.Running();
        }

        _travel = null;
        Point targetTile = target.TilePoint;
        Point myTile = Game1.player.TilePoint;

        if (Math.Abs(myTile.X - targetTile.X) + Math.Abs(myTile.Y - targetTile.Y) <= 2)
        {
            ctx.Pathfinder.Clear(ctx.Player);
            ctx.Player.FaceTile(targetTile);
            ctx.Player.TrySendEmote("hi", minCooldownSeconds: 1.5);
            return TaskTickResult.Completed($"我到 {_targetPlayerName} 身边啦！");
        }

        _retrackTicks++;
        if (!_pathStarted || !ctx.Pathfinder.IsActive || (_retrackTicks >= 45 && Math.Abs(targetTile.X - _lastTrackedTile.X) + Math.Abs(targetTile.Y - _lastTrackedTile.Y) >= 3))
        {
            _retrackTicks = 0;
            _lastTrackedTile = targetTile;
            _pathStarted = true;
            if (!ctx.Pathfinder.StartPath(Game1.currentLocation, targetTile, adjacentOnly: true))
                return TaskTickResult.Failed($"同地图内无法走到 {_targetPlayerName} 身边");
        }

        PathFollowStatus move = ctx.Pathfinder.TickFollow(ctx.Player);
        if (move == PathFollowStatus.StuckOrUnreachable)
        {
            _pathStarted = false;
            return TaskTickResult.Failed($"走向 {_targetPlayerName} 时被挡住了");
        }

        return TaskTickResult.Running();
    }

    public void OnSuspend(BotContext ctx)
    {
        _pathStarted = false;
        _travel?.OnSuspend(ctx);
        ctx.Pathfinder.Clear(ctx.Player);
    }

    private Farmer? FindTargetFarmer()
    {
        if (_targetPlayerId != 0)
        {
            Farmer? f = Game1.GetPlayer(_targetPlayerId);
            if (f != null)
                return f;
        }

        foreach (Farmer f in Game1.getOnlineFarmers())
        {
            if (f != null && !string.IsNullOrEmpty(_targetPlayerName) &&
                f.Name.Contains(_targetPlayerName, StringComparison.OrdinalIgnoreCase))
            {
                return f;
            }
        }

        return Game1.MasterPlayer;
    }
}

/// <summary>
/// Stop all work, travel back to this farmhand's own Cabin (or FarmHouse),
/// OR when sleeping near the Mines (`PreferMineCampSleep`), sleep directly in a Mine lobby Bed
/// or a native 1.6 Tent outside the Mine entrance on Mountain (auto-pitching a carried TentKit if present!).
/// </summary>
public sealed class ReturnHomeTask : IBotTask
{
    public bool GoToSleep { get; }

    private TravelToLocationTask? _travel;
    private bool _bedPathStarted;
    private int _sleepDialogueCooldown;
    private int _travelRetryCount;
    private int _travelRetryCooldown;
    private bool _doneSleeping;
    private bool _mineCampChecked;
    private bool _mineCampFailed;
    private MineSleepSpot? _mineSleepSpot;
    private bool _pitchingCarriedTentKit;
    private Point? _tentPitchTile;
    private int _campInteractAttempts;

    public string Name => GoToSleep ? "ReturnHomeAndSleep" : "ReturnHome";
    public string Summary => GoToSleep
        ? (_mineSleepSpot.HasValue || _pitchingCarriedTentKit ? "去矿洞旁床/帐篷睡觉" : "回小屋睡觉")
        : "回小屋待命";

    public ReturnHomeTask(bool goToSleep = false)
    {
        GoToSleep = goToSleep;
    }

    public TaskTickResult Tick(BotContext ctx)
    {
        if (Game1.player == null || Game1.currentLocation == null || Game1.isWarping || Game1.globalFade || Game1.eventUp)
            return TaskTickResult.Running();

        if (_sleepDialogueCooldown > 0)
            _sleepDialogueCooldown--;

        // Handle ANY sleep / tent confirmation DialogueBox cleanly in background!
        if (GoToSleep && Game1.activeClickableMenu is DialogueBox sleepDb && sleepDb.isQuestion)
        {
            if (_sleepDialogueCooldown == 0 && DialogueHelper.TrySelectFirstOption(sleepDb))
            {
                _sleepDialogueCooldown = 40;
                _doneSleeping = true;
            }
            return TaskTickResult.Running();
        }

        if (GoToSleep && ((_doneSleeping && Game1.player.isInBed.Value) || Game1.activeClickableMenu is ReadyCheckDialog))
        {
            ctx.Player.StopMovement();
            ctx.Player.TrySendEmote("sleep", minCooldownSeconds: 2.0);
            return TaskTickResult.Completed(_mineSleepSpot.HasValue ? "已在矿洞附近床/帐篷睡下，明早秒进矿洞！" : "已上床等待睡觉");
        }

        // === MINE-SIDE SLEEP OPTION (Mine lobby Bed OR native 1.6 Tent outside Mine entrance!) ===
        if (GoToSleep && !_mineCampChecked && !_mineCampFailed && ctx.Config.PreferMineCampSleep && MineCampHelper.IsNearMines(Game1.currentLocation))
        {
            _mineCampChecked = true;
            _mineSleepSpot = MineCampHelper.FindExistingMineSleepSpot();
            if (_mineSleepSpot.HasValue)
            {
                string kindZh = _mineSleepSpot.Value.Kind == MineSleepSpotKind.MineBedFurniture ? "矿洞大厅床铺" : "矿洞门口帐篷";
                ctx.Monitor.Log($"[ReturnHome] Found {kindZh} at {_mineSleepSpot.Value.LocationName}({_mineSleepSpot.Value.Tile.X},{_mineSleepSpot.Value.Tile.Y}); sleeping right at the Mines!", LogLevel.Info);
                ctx.Notify($"发现{kindZh}，今晚直接睡在矿洞这儿，明早省去跑图！", false);
            }
            else if (MineCampHelper.FindTentKitSlot(Game1.player) >= 0)
            {
                _pitchingCarriedTentKit = true;
                ctx.Monitor.Log("[ReturnHome] Carrying TentKit near Mines -> will pitch outside Mine entrance on Mountain and sleep!", LogLevel.Info);
                ctx.Notify("身上带着帐篷工具包，我现在去矿洞门口支起帐篷直接原地过夜！", false);
            }
        }

        if (GoToSleep && !_mineCampFailed && (_mineSleepSpot.HasValue || _pitchingCarriedTentKit))
        {
            TaskTickResult? campRes = TickMineCampSleep(ctx);
            if (campRes.HasValue)
                return campRes.Value;
            // If campRes == null, camp sleep failed safely -> fall through to normal Cabin sleep!
        }

        string homeName = LocationGraph.GetPlayerHomeLocationName();

        if (!string.Equals(Game1.currentLocation.NameOrUniqueName, homeName, StringComparison.OrdinalIgnoreCase))
        {
            if (_travelRetryCooldown > 0)
            {
                _travelRetryCooldown--;
                return TaskTickResult.Running();
            }

            _travel ??= new TravelToLocationTask(homeName);
            TaskTickResult nav = _travel.Tick(ctx);
            if (nav.State == TaskTickState.Failed)
            {
                // When returning home to SLEEP (especially late at night from the Mines!), NEVER give up on a single obstacle!
                if (GoToSleep && _travelRetryCount < 12)
                {
                    _travelRetryCount++;
                    _travel = null;
                    _travelRetryCooldown = 25;
                    ctx.Pathfinder.Clear(ctx.Player);
                    ctx.Monitor.Log($"[ReturnHome] Sleep-return attempt {_travelRetryCount}/12 hit obstacle ({nav.Message}); retrying cleanly!", LogLevel.Warn);
                    return TaskTickResult.Running();
                }
                return TaskTickResult.Failed($"回家失败: {nav.Message}");
            }

            return TaskTickResult.Running();
        }

        if (!GoToSleep)
        {
            ctx.Player.StopMovement();
            return TaskTickResult.Completed("已回到小屋待命");
        }

        if (Game1.currentLocation is not FarmHouse home)
            return TaskTickResult.Completed("已到家");

        Point bedSpot = home.GetPlayerBedSpot();
        if (bedSpot == Point.Zero)
        {
            BedFurniture? bed = home.GetPlayerBed();
            if (bed != null)
                bedSpot = bed.GetBedSpot();
        }

        if (bedSpot == Point.Zero)
            return TaskTickResult.Failed("小屋里未找到床");

        if (!_bedPathStarted)
        {
            _bedPathStarted = true;
            if (!ctx.Pathfinder.StartPath(home, bedSpot, adjacentOnly: false, allowGoalTileBlocked: true))
                return TaskTickResult.Failed("无法寻路到床边");
        }

        PathFollowStatus status = ctx.Pathfinder.TickFollow(ctx.Player);
        if (status == PathFollowStatus.StuckOrUnreachable)
            return TaskTickResult.Failed("前往床铺受阻");

        if (status == PathFollowStatus.Arrived)
        {
            if (Game1.player.isInBed.Value)
            {
                // If already standing on bed without dialog (e.g. stepped in while menu closed), invoke native Sleep_Yes!
                ctx.Player.StopMovement();
                if (Game1.activeClickableMenu == null && !_doneSleeping)
                {
                    _doneSleeping = true;
                    try
                    {
                        home.answerDialogueAction("Sleep_Yes", Array.Empty<string>());
                    }
                    catch { }
                }
                ctx.Player.TrySendEmote("sleep", minCooldownSeconds: 2.0);
                return TaskTickResult.Completed("已上床等待睡觉");
            }

            Point cur = Game1.player.TilePoint;
            if (cur != bedSpot)
                ctx.Player.SetMovement(bedSpot.Y < cur.Y, bedSpot.Y > cur.Y, bedSpot.X < cur.X, bedSpot.X > cur.X);
            else
                ctx.Player.StopMovement();
        }

        return TaskTickResult.Running();
    }

    /// <summary>
    /// Handles sleeping in an existing Mine lobby Bed or Mountain Tent (or pitching a carried TentKit first).
    /// Returns <c>null</c> if mine-side sleep fails so caller cleanly falls back to Cabin bed!
    /// </summary>
    private TaskTickResult? TickMineCampSleep(BotContext ctx)
    {
        void FallbackToHome(string reason)
        {
            ctx.Monitor.Log($"[ReturnHome] Mine-camp sleep fallback ({reason}) -> returning to Cabin bed.", LogLevel.Warn);
            _mineCampFailed = true;
            _mineSleepSpot = null;
            _pitchingCarriedTentKit = false;
            _tentPitchTile = null;
            _travel = null;
            _bedPathStarted = false;
            ctx.Pathfinder.Clear(ctx.Player);
        }

        // Case A: Pitch carried TentKit outside Mine entrance on Mountain first!
        if (_pitchingCarriedTentKit)
        {
            if (!string.Equals(Game1.currentLocation.NameOrUniqueName, "Mountain", StringComparison.OrdinalIgnoreCase))
            {
                _travel ??= new TravelToLocationTask("Mountain");
                TaskTickResult nav = _travel.Tick(ctx);
                if (nav.State == TaskTickState.Failed)
                {
                    FallbackToHome(nav.Message ?? "无法前往山脉搭帐篷");
                    return null;
                }
                return TaskTickResult.Running();
            }
            _travel = null;

            int kitSlot = MineCampHelper.FindTentKitSlot(Game1.player);
            if (kitSlot < 0 || Game1.player.Items[kitSlot] is not SObject tentKit)
            {
                FallbackToHome("帐篷工具包不存在");
                return null;
            }

            if (!_tentPitchTile.HasValue)
            {
                _tentPitchTile = MineCampHelper.FindCampSpotOutsideMine(Game1.currentLocation, tentKit);
                if (!_tentPitchTile.HasValue)
                {
                    FallbackToHome("矿洞门口无空地搭帐篷");
                    return null;
                }
                _bedPathStarted = false;
            }

            Point spot = _tentPitchTile.Value;
            if (!TilePathfinder.IsAdjacent(Game1.player.TilePoint, spot))
            {
                if (!_bedPathStarted)
                {
                    _bedPathStarted = true;
                    if (!ctx.Pathfinder.StartPath(Game1.currentLocation, spot, adjacentOnly: true))
                    {
                        FallbackToHome("无法走到搭帐篷空地");
                        return null;
                    }
                }
                if (ctx.Pathfinder.TickFollow(ctx.Player) == PathFollowStatus.StuckOrUnreachable)
                {
                    FallbackToHome("前往搭帐篷空地受阻");
                    return null;
                }
                return TaskTickResult.Running();
            }

            ctx.Pathfinder.Clear(ctx.Player);
            ctx.Player.SelectToolSlot(kitSlot);
            ctx.Player.FaceTile(spot);
            if (Game1.player.ActiveObject is SObject heldKit &&
                heldKit.placementAction(Game1.currentLocation, spot.X * Game1.tileSize, spot.Y * Game1.tileSize, Game1.player))
            {
                Game1.player.reduceActiveItemByOne();
                _pitchingCarriedTentKit = false;
                _tentPitchTile = null;
                _bedPathStarted = false;
                _mineSleepSpot = MineCampHelper.FindExistingMineSleepSpot() ?? new MineSleepSpot("Mountain", spot, MineSleepSpotKind.MountainTent);
                return TaskTickResult.Running();
            }

            FallbackToHome("放置帐篷失败");
            return null;
        }

        // Case B: Navigate to and sleep in Mine lobby Bed OR Mountain Tent!
        if (!_mineSleepSpot.HasValue)
            return null;

        MineSleepSpot camp = _mineSleepSpot.Value;
        if (!string.Equals(Game1.currentLocation.NameOrUniqueName, camp.LocationName, StringComparison.OrdinalIgnoreCase))
        {
            _travel ??= new TravelToLocationTask(camp.LocationName);
            TaskTickResult nav = _travel.Tick(ctx);
            if (nav.State == TaskTickState.Failed)
            {
                if (_travelRetryCount < 6)
                {
                    _travelRetryCount++;
                    _travel = null;
                    ctx.Pathfinder.Clear(ctx.Player);
                    return TaskTickResult.Running();
                }
                FallbackToHome(nav.Message ?? "前往矿洞床/帐篷失败");
                return null;
            }
            return TaskTickResult.Running();
        }
        _travel = null;

        if (camp.Kind == MineSleepSpotKind.MineBedFurniture)
        {
            if (!_bedPathStarted)
            {
                _bedPathStarted = true;
                if (!ctx.Pathfinder.StartPath(Game1.currentLocation, camp.Tile, adjacentOnly: false, allowGoalTileBlocked: true))
                {
                    FallbackToHome("矿洞床铺无法寻路");
                    return null;
                }
            }

            PathFollowStatus st = ctx.Pathfinder.TickFollow(ctx.Player);
            if (st == PathFollowStatus.StuckOrUnreachable)
            {
                FallbackToHome("前往矿洞床铺受阻");
                return null;
            }
            if (st == PathFollowStatus.Arrived)
            {
                if (Game1.player.isInBed.Value)
                {
                    ctx.Player.StopMovement();
                    if (Game1.activeClickableMenu == null && !_doneSleeping)
                    {
                        _doneSleeping = true;
                        try { Game1.currentLocation.answerDialogueAction("Sleep_Yes", Array.Empty<string>()); } catch { }
                    }
                    return TaskTickResult.Completed("已在矿洞大厅床铺睡下！");
                }
                Point cur = Game1.player.TilePoint;
                ctx.Player.SetMovement(camp.Tile.Y < cur.Y, camp.Tile.Y > cur.Y, camp.Tile.X < cur.X, camp.Tile.X > cur.X);
            }
            return TaskTickResult.Running();
        }
        else
        {
            // Mountain Tent: walk directly in front of the tent (tile below tent, or adjacent) so Tent.performUseAction opens SleepTent dialog!
            Point standTile = new(camp.Tile.X, camp.Tile.Y + 1);
            bool inPosition = Game1.player.TilePoint == standTile || TilePathfinder.IsAdjacent(Game1.player.TilePoint, camp.Tile);

            if (!inPosition)
            {
                if (!_bedPathStarted)
                {
                    _bedPathStarted = true;
                    if (!ctx.Pathfinder.StartPath(Game1.currentLocation, standTile, adjacentOnly: false) &&
                        !ctx.Pathfinder.StartPath(Game1.currentLocation, camp.Tile, adjacentOnly: true))
                    {
                        FallbackToHome("无法走到矿洞门口帐篷前");
                        return null;
                    }
                }
                if (ctx.Pathfinder.TickFollow(ctx.Player) == PathFollowStatus.StuckOrUnreachable)
                {
                    FallbackToHome("前往矿洞门口帐篷受阻");
                    return null;
                }
                return TaskTickResult.Running();
            }

            ctx.Pathfinder.Clear(ctx.Player);
            ctx.Player.FaceTile(camp.Tile);

            if (_sleepDialogueCooldown == 0)
            {
                _campInteractAttempts++;
                Vector2 tentVec = new(camp.Tile.X, camp.Tile.Y);
                bool opened = ctx.Player.TryInteractTile(camp.Tile);
                if (!opened && Game1.activeClickableMenu == null &&
                    Game1.currentLocation.terrainFeatures.TryGetValue(tentVec, out TerrainFeature? tf) && tf is Tent tent)
                {
                    try { tent.performUseAction(tentVec); } catch { }
                }

                _sleepDialogueCooldown = 25;
                if (_campInteractAttempts > 6 && Game1.activeClickableMenu == null)
                {
                    FallbackToHome("帐篷交互未弹出睡觉确认");
                    return null;
                }
            }
            return TaskTickResult.Running();
        }
    }

    public void OnSuspend(BotContext ctx)
    {
        _bedPathStarted = false;
        _travel?.OnSuspend(ctx);
        ctx.Pathfinder.Clear(ctx.Player);
    }
}
