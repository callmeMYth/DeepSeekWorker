using DeepSeekWorker.Core;
using DeepSeekWorker.Movement;
using Microsoft.Xna.Framework;
using StardewModdingAPI;
using StardewValley;
using StardewValley.Menus;
using StardewValley.Tools;
using SObject = StardewValley.Object;

namespace DeepSeekWorker.Skills;

/// <summary>
/// Reliable autonomous fishing skill with multi-environment rotation & treasure-chest chasing:
/// - Auto-acquires missing FishingRod via AcquireToolSkill.
/// - Supports single-map fishing OR multi-environment rotation across Mountain / Beach / Forest / Town!
/// - Charges cast cleanly via VirtualPlayer.SetFishingCastHold(true) + BeginUsingTool(),
///   releasing at castingPower >= 0.85 so the bobber flies smoothly into deep water!
/// - Actively chases fishing treasure chests (with hysteresis + anti-snapback safety floor so it grabs
///   normal & golden treasure chests reliably without losing the fish!).
/// - Collects high-value treasure chest loot cleanly via native ItemGrabMenu.
/// </summary>
public sealed class FishSkill : IBotTask
{
    private enum FishPhase
    {
        EnsureLocation,
        MoveToShore,
        ReadyToCast,
        ChargingCast,
        WaitingForBite,
        PlayingBobberBar,
        CollectingCatch,
        ShowingCatch,
        WaitingTreasure
    }

    private static readonly string[] MultiEnvironmentMaps =
    {
        "Mountain",
        "Beach",
        "Forest",
        "Town"
    };

    private static readonly Point[] CardinalDirs =
    {
        new(0, -1), // 0 = Up
        new(1, 0),  // 1 = Right
        new(0, 1),  // 2 = Down
        new(-1, 0)  // 3 = Left
    };

    private readonly string? _preferredLocation;
    private readonly bool _multiEnvironment;
    private readonly int _targetCount;
    private readonly Queue<(string MapName, int TargetHere)> _environmentPlan = new();

    private FishPhase _phase = FishPhase.EnsureLocation;
    private TravelToLocationTask? _travel;
    private string? _activeMap;
    private int _caughtInCurrentMap;
    private int _targetInCurrentMap;
    private Point _shoreTile;
    private int _faceWaterDir = 2;
    private bool _pathStarted;
    private int _caughtCount;
    private int _treasuresCaught;
    private int _phaseTicks;
    private int _cooldownTicks;
    private int _showcaseTicks;
    private int _treasureMenuTicks;
    private bool _countedCurrentCast;
    private bool _chestDetourAttempted;
    private bool _acquireRodAttempted;

    // Treasure-chest chasing state inside active BobberBar minigame
    private bool _chasingTreasure;
    private bool _recordedCurrentBarTreasure;

    public string Name => "Fish";
    public string Summary => _multiEnvironment
        ? $"多环境轮换钓鱼(含抓宝箱) x{_targetCount}"
        : (string.IsNullOrWhiteSpace(_preferredLocation)
            ? $"去水边钓鱼(含抓宝箱) x{_targetCount}"
            : $"去{LocationGraph.FormatDisplayName(_preferredLocation)}钓鱼(含抓宝箱) x{_targetCount}");

    public FishSkill(string? location = null, int count = 5)
    {
        string? trimmed = string.IsNullOrWhiteSpace(location) ? null : location.Trim();
        _targetCount = Math.Max(1, count);

        bool explicitMulti = trimmed != null && (
            trimmed.Equals("multi", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("all", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Contains("多环境") ||
            trimmed.Contains("全"));

        // Auto-enable multi-environment rotation when explicitly requested OR catching >= 8 fish with no map pinned
        _multiEnvironment = explicitMulti || (string.IsNullOrEmpty(trimmed) && _targetCount >= 8);
        _preferredLocation = (_multiEnvironment || string.IsNullOrEmpty(trimmed)) ? null : LocationGraph.ResolveLocationName(trimmed);

        BuildEnvironmentPlan();
    }

    public TaskTickResult Tick(BotContext ctx)
    {
        if (Game1.player == null || Game1.currentLocation == null || Game1.isWarping || Game1.globalFade || Game1.eventUp)
            return TaskTickResult.Running();

        // 1. Active BobberBar fishing minigame -> drive PD + Treasure Chaser immediately!
        if (Game1.activeClickableMenu is BobberBar bar)
        {
            ctx.Player.SetFishingCastHold(false);
            _phase = FishPhase.PlayingBobberBar;
            _phaseTicks = 0;
            _showcaseTicks = 0;
            _treasureMenuTicks = 0;
            ControlBobberBarWithTreasure(bar, ctx);
            return TaskTickResult.Running();
        }
        else
        {
            ctx.Player.SetFishingControl(active: false, holdButton: false);
            _chasingTreasure = false;
            _recordedCurrentBarTreasure = false;
        }

        // 2. Treasure chest / full-bag fish popup right after catching a fish (ItemGrabMenu)
        //    NEVER touch player-opened storage chests!
        if (Game1.activeClickableMenu is ItemGrabMenu grabMenu && !ReflexGuard.IsPlayerStorageGrabMenu(grabMenu))
        {
            _treasureMenuTicks++;
            if (_treasureMenuTicks < 8)
                return TaskTickResult.Running();

            CollectTreasureMenu(grabMenu, ctx);
            _treasureMenuTicks = 0;
            _phase = FishPhase.ReadyToCast;
            _phaseTicks = 0;
            _cooldownTicks = 22;
            if (Game1.player.isInventoryFull())
                _chestDetourAttempted = false;
            return TaskTickResult.Running();
        }
        else
        {
            _treasureMenuTicks = 0;
        }

        // 2b. If any other menu (e.g. LevelUpMenu / DialogueBox for first-time fish or secret note) is open,
        // wait cleanly (or advance plain text dialogue) without burning timeouts or casting prematurely!
        if (Game1.activeClickableMenu != null)
        {
            if (Game1.activeClickableMenu is DialogueBox db && !db.isQuestion && _cooldownTicks <= 0)
            {
                if (DialogueHelper.TryAdvanceTextDialogue(db))
                    _cooldownTicks = 14;
            }
            if (_cooldownTicks > 0)
                _cooldownTicks--;
            return TaskTickResult.Running();
        }

        // 2c. Holding caught fish showcase (including brand-new fish "First Catch!" / "New Record!" / algae / trash):
        //     Stardew 1.6 FishingRod.tickUpdate waits on raw mouse/oldKBState to call rod.doneHoldingFish(who),
        //     which is suppressed in unfocused background windows! Call native rod.doneHoldingFish directly once
        //     the catch animation settles, and count EACH cast AT MOST ONCE so a showcase never inflates _caughtCount!
        if (Game1.player.CurrentTool is FishingRod activeCaughtRod && activeCaughtRod.fishCaught)
        {
            ctx.Player.SetFishingCastHold(false);
            ctx.Player.StopMovement();
            _phase = FishPhase.ShowingCatch;
            _phaseTicks = 0;

            if (activeCaughtRod.pullingOutOfWater)
                return TaskTickResult.Running();

            _showcaseTicks++;
            if (_showcaseTicks < 16)
                return TaskTickResult.Running();

            bool expectsTreasure = activeCaughtRod.treasureCaught || activeCaughtRod.gotTroutDerbyTag;
            DismissFishShowcase(activeCaughtRod, ctx);

            if (!activeCaughtRod.fishCaught)
            {
                if (!_countedCurrentCast)
                {
                    _countedCurrentCast = true;
                    OnFishCaught(ctx);
                }

                _showcaseTicks = 0;
                _phaseTicks = 0;
                if (expectsTreasure || activeCaughtRod.showingTreasure || Game1.activeClickableMenu is ItemGrabMenu)
                {
                    _phase = FishPhase.WaitingTreasure;
                    _cooldownTicks = 6;
                }
                else
                {
                    _phase = FishPhase.ReadyToCast;
                    _cooldownTicks = 20;
                }
            }
            else if (_showcaseTicks >= 90)
            {
                // Extreme fallback if fishCaught somehow resisted doneHoldingFish
                ctx.Monitor.Log("[FishSkill] FishingRod.fishCaught persisted after doneHoldingFish; forcing native doneFishing cleanup.", LogLevel.Warn);
                try
                {
                    activeCaughtRod.doneFishing(Game1.player, consumeBaitAndTackle: true);
                }
                catch { }

                if (!_countedCurrentCast)
                {
                    _countedCurrentCast = true;
                    OnFishCaught(ctx);
                }
                _showcaseTicks = 0;
                _phase = FishPhase.ReadyToCast;
                _phaseTicks = 0;
                _cooldownTicks = 24;
            }

            return TaskTickResult.Running();
        }
        else
        {
            _showcaseTicks = 0;
        }

        // 2d. Wait for treasure-chest opening animation to finish before declaring task complete or recasting!
        if (Game1.player.CurrentTool is FishingRod showingRod && showingRod.showingTreasure)
        {
            _phase = FishPhase.WaitingTreasure;
            _phaseTicks++;
            if (_phaseTicks > 420)
            {
                ctx.Monitor.Log("[FishSkill] Treasure animation watchdog expired; resetting rod cleanly.", LogLevel.Warn);
                try { showingRod.doneFishing(Game1.player, consumeBaitAndTackle: false); } catch { }
                _phase = FishPhase.ReadyToCast;
                _phaseTicks = 0;
                _cooldownTicks = 20;
            }
            return TaskTickResult.Running();
        }

        // 2e. Only declare completion once ALL catch showcases, pull animations, and treasure menus are fully done!
        if (_caughtCount >= _targetCount)
        {
            bool rodStillBusy = Game1.player.CurrentTool is FishingRod finRod &&
                (finRod.fishCaught || finRod.showingTreasure || finRod.pullingOutOfWater || finRod.isReeling);
            if (!rodStillBusy && Game1.activeClickableMenu == null)
            {
                CleanupFishingState(ctx);
                string treasureSuffix = _treasuresCaught > 0 ? $"（成功争取到 {_treasuresCaught} 个钓鱼宝箱！）" : string.Empty;
                return TaskTickResult.Completed($"钓鱼完成: 共钓获 {_caughtCount}/{_targetCount} 条{treasureSuffix}");
            }
            return TaskTickResult.Running();
        }

        // 3. Inventory full between casts -> auto deposit then resume (fishing needs >=1 free slot so rare fish/treasures aren't lost!)
        if (Game1.player.isInventoryFull() && _phase is FishPhase.EnsureLocation or FishPhase.MoveToShore or FishPhase.ReadyToCast)
        {
            if (!_chestDetourAttempted)
            {
                _chestDetourAttempted = true;
                CleanupFishingState(ctx);
                ctx.Notify($"背包满了（钓鱼需留空位防丢新鱼和宝箱），先回{LocationGraph.FormatDisplayName(ctx.Config.PreferredChestMap)}存箱子再继续钓鱼", false);
                ctx.Tasks.PushInterrupt(new ChestSkill(ctx.Config.PreferredChestMap), ctx);
                return TaskTickResult.Running();
            }
            return TaskTickResult.Failed("背包已满且无法存箱，停止钓鱼");
        }
        else if (!Game1.player.isInventoryFull())
        {
            _chestDetourAttempted = false;
        }

        // 4. Ensure fishing rod exists; auto-acquire if missing
        int rodSlot = FindFishingRodSlot();
        if (rodSlot < 0)
        {
            if (!_acquireRodAttempted)
            {
                _acquireRodAttempted = true;
                CleanupFishingState(ctx);
                ctx.Notify("背包还没有鱼竿，我先自动去取或去海边找威利领鱼竿，拿到再回来钓鱼！", false);
                ctx.Tasks.PushInterrupt(new AcquireToolSkill("fishingrod"), ctx);
                return TaskTickResult.Running();
            }

            CleanupFishingState(ctx);
            return TaskTickResult.Failed("暂时未能拿到鱼竿，无法钓鱼");
        }
        _acquireRodAttempted = false;

        if (_cooldownTicks > 0)
        {
            _cooldownTicks--;
            return TaskTickResult.Running();
        }

        _phaseTicks++;

        switch (_phase)
        {
            case FishPhase.EnsureLocation:
            {
                if (_multiEnvironment)
                {
                    if (string.IsNullOrEmpty(_activeMap) || _caughtInCurrentMap >= _targetInCurrentMap)
                    {
                        if (_environmentPlan.Count > 0)
                        {
                            var next = _environmentPlan.Dequeue();
                            _activeMap = next.MapName;
                            _targetInCurrentMap = next.TargetHere;
                            _caughtInCurrentMap = 0;
                            _travel = null;

                            if (_caughtCount > 0)
                                ctx.Notify($"切换钓鱼环境：前往{LocationGraph.FormatDisplayName(_activeMap)}继续钓不同水域的鱼！", false);
                        }
                        else if (string.IsNullOrEmpty(_activeMap))
                        {
                            _activeMap = ChooseNearestWaterLocation(Game1.currentLocation);
                            _targetInCurrentMap = _targetCount - _caughtCount;
                        }
                    }
                }
                else
                {
                    _activeMap = !string.IsNullOrWhiteSpace(_preferredLocation)
                        ? _preferredLocation
                        : ChooseNearestWaterLocation(Game1.currentLocation);
                    _targetInCurrentMap = _targetCount;
                }

                string targetMap = _activeMap!;
                if (!string.Equals(Game1.currentLocation.NameOrUniqueName, targetMap, StringComparison.OrdinalIgnoreCase))
                {
                    _travel ??= new TravelToLocationTask(targetMap);
                    TaskTickResult nav = _travel.Tick(ctx);
                    if (nav.State == TaskTickState.Failed)
                    {
                        if (_multiEnvironment && _environmentPlan.Count > 0)
                        {
                            _travel = null;
                            _activeMap = null;
                            return TaskTickResult.Running();
                        }
                        return TaskTickResult.Failed($"前往钓鱼地点 {LocationGraph.FormatDisplayName(targetMap)} 失败: {nav.Message}");
                    }
                    return TaskTickResult.Running();
                }

                _travel = null;
                if (!FindBestShoreSpot(Game1.currentLocation, Game1.player.TilePoint, out _shoreTile, out _faceWaterDir))
                {
                    if (_multiEnvironment && _environmentPlan.Count > 0)
                    {
                        _activeMap = null;
                        return TaskTickResult.Running();
                    }
                    if (!string.Equals(Game1.currentLocation.NameOrUniqueName, "Mountain", StringComparison.OrdinalIgnoreCase))
                    {
                        _activeMap = "Mountain";
                        _travel = new TravelToLocationTask("Mountain");
                        return TaskTickResult.Running();
                    }
                    return TaskTickResult.Failed("当前地图未找到可达钓鱼水岸");
                }

                _pathStarted = false;
                _phase = FishPhase.MoveToShore;
                _phaseTicks = 0;
                return TaskTickResult.Running();
            }

            case FishPhase.MoveToShore:
            {
                if (Game1.player.TilePoint == _shoreTile)
                {
                    ctx.Pathfinder.Clear(ctx.Player);
                    ctx.Player.FaceDirection(_faceWaterDir);
                    ctx.Player.SelectToolSlot(rodSlot);
                    _phase = FishPhase.ReadyToCast;
                    _phaseTicks = 0;
                    _cooldownTicks = 12;
                    return TaskTickResult.Running();
                }

                if (!_pathStarted || !ctx.Pathfinder.IsActive)
                {
                    _pathStarted = true;
                    if (!ctx.Pathfinder.StartPath(Game1.currentLocation, _shoreTile, adjacentOnly: false))
                    {
                        _phase = FishPhase.EnsureLocation;
                        return TaskTickResult.Running();
                    }
                }

                if (ctx.Pathfinder.TickFollow(ctx.Player) == PathFollowStatus.StuckOrUnreachable)
                {
                    _pathStarted = false;
                    _phase = FishPhase.EnsureLocation;
                }
                return TaskTickResult.Running();
            }

            case FishPhase.ReadyToCast:
            {
                // Multi-environment rotation check between casts!
                if (_multiEnvironment && _caughtInCurrentMap >= _targetInCurrentMap && _environmentPlan.Count > 0)
                {
                    _phase = FishPhase.EnsureLocation;
                    return TaskTickResult.Running();
                }

                ctx.Player.SelectToolSlot(rodSlot);
                ctx.Player.FaceDirection(_faceWaterDir);
                ctx.Player.StopMovement();

                if (Game1.player.CurrentTool is not FishingRod rod)
                    return TaskTickResult.Running();

                if (rod.showingTreasure)
                {
                    _phase = FishPhase.WaitingTreasure;
                    _phaseTicks = 0;
                    return TaskTickResult.Running();
                }

                if (rod.isFishing || rod.isCasting || rod.castedButBobberStillInAir)
                {
                    _phase = FishPhase.WaitingForBite;
                    _phaseTicks = 0;
                    return TaskTickResult.Running();
                }

                // Wait for Stardew 1.6 recast cooldown (200ms) and full tool recovery before casting next line!
                if (rod.recastTimerMs > 0 || rod.pullingOutOfWater || rod.isReeling || rod.inUse() || ctx.Player.IsActionBusy)
                    return TaskTickResult.Running();

                _countedCurrentCast = false;
                _showcaseTicks = 0;
                ctx.Player.SetFishingCastHold(true);
                Point waterTile = GetWaterAimTile(_shoreTile, _faceWaterDir);
                if (ctx.Player.UseToolTowards(waterTile))
                {
                    _phase = FishPhase.ChargingCast;
                    _phaseTicks = 0;
                }
                else
                {
                    ctx.Player.SetFishingCastHold(false);
                }
                return TaskTickResult.Running();
            }

            case FishPhase.ChargingCast:
            {
                if (Game1.player.CurrentTool is not FishingRod rod)
                {
                    ctx.Player.SetFishingCastHold(false);
                    _phase = FishPhase.ReadyToCast;
                    return TaskTickResult.Running();
                }

                if (rod.isTimingCast && rod.castingPower >= 0.85f)
                {
                    ctx.Player.SetFishingCastHold(false);
                    _phase = FishPhase.WaitingForBite;
                    _phaseTicks = 0;
                    _cooldownTicks = 25;
                }
                else if (!rod.isTimingCast && (rod.isCasting || rod.castedButBobberStillInAir || rod.isFishing))
                {
                    ctx.Player.SetFishingCastHold(false);
                    _phase = FishPhase.WaitingForBite;
                    _phaseTicks = 0;
                }
                else if (_phaseTicks > 95)
                {
                    ctx.Player.SetFishingCastHold(false);
                    _phase = rod.inUse() ? FishPhase.WaitingForBite : FishPhase.ReadyToCast;
                    _phaseTicks = 0;
                    _cooldownTicks = 15;
                }

                return TaskTickResult.Running();
            }

            case FishPhase.WaitingForBite:
            {
                ctx.Player.SetFishingCastHold(false);
                if (Game1.player.CurrentTool is not FishingRod rod)
                {
                    _phase = FishPhase.ReadyToCast;
                    return TaskTickResult.Running();
                }

                if (rod.isCasting || rod.castedButBobberStillInAir || rod.pullingOutOfWater || rod.isReeling)
                    return TaskTickResult.Running();

                if (rod.isNibbling && !rod.hit)
                {
                    Point aim = GetWaterAimTile(_shoreTile, _faceWaterDir);
                    rod.DoFunction(Game1.currentLocation, aim.X * 64 + 32, aim.Y * 64 + 32, 1, Game1.player);
                    _phase = FishPhase.CollectingCatch;
                    _phaseTicks = 0;
                    _cooldownTicks = 6;
                    return TaskTickResult.Running();
                }

                if (!rod.inUse() && !rod.isFishing && _phaseTicks > 45)
                {
                    _phase = FishPhase.ReadyToCast;
                    _phaseTicks = 0;
                    _cooldownTicks = 20;
                }
                else if (_phaseTicks > 2400) // 40s safety recast
                {
                    Point aim = GetWaterAimTile(_shoreTile, _faceWaterDir);
                    rod.DoFunction(Game1.currentLocation, aim.X * 64 + 32, aim.Y * 64 + 32, 1, Game1.player);
                    _phase = FishPhase.ReadyToCast;
                    _phaseTicks = 0;
                    _cooldownTicks = 30;
                }

                return TaskTickResult.Running();
            }

            case FishPhase.PlayingBobberBar:
            case FishPhase.CollectingCatch:
            case FishPhase.ShowingCatch:
            case FishPhase.WaitingTreasure:
            {
                if (Game1.player.CurrentTool is FishingRod rod)
                {
                    // Still reeling / pulling fish through the air / hitting / opening treasure animation -> wait patiently
                    if (rod.hit || rod.pullingOutOfWater || rod.isReeling || rod.showingTreasure || rod.animations.Count > 0)
                    {
                        if (_phaseTicks > 600)
                        {
                            ctx.Monitor.Log($"[FishSkill] Phase {_phase} exceeded 10s safety watchdog; resetting rod.", LogLevel.Warn);
                            try { rod.doneFishing(Game1.player, consumeBaitAndTackle: false); } catch { }
                            _phase = FishPhase.ReadyToCast;
                            _phaseTicks = 0;
                            _cooldownTicks = 24;
                        }
                        return TaskTickResult.Running();
                    }

                    // Fish escaped or cast ended cleanly -> recast after a brief settle delay
                    if (!rod.inUse() && !rod.isFishing && !rod.fishCaught && _phaseTicks > 25)
                    {
                        _phase = FishPhase.ReadyToCast;
                        _phaseTicks = 0;
                        _cooldownTicks = 18;
                    }
                    else if (_phaseTicks > 480)
                    {
                        try { rod.doneFishing(Game1.player, consumeBaitAndTackle: false); } catch { }
                        _phase = FishPhase.ReadyToCast;
                        _phaseTicks = 0;
                        _cooldownTicks = 24;
                    }
                }
                else
                {
                    _phase = FishPhase.ReadyToCast;
                    _phaseTicks = 0;
                }

                return TaskTickResult.Running();
            }
        }

        return TaskTickResult.Running();
    }

    public void OnSuspend(BotContext ctx)
    {
        CleanupFishingState(ctx);
        _travel?.OnSuspend(ctx);
    }

    public void OnCancel(BotContext ctx)
    {
        CleanupFishingState(ctx);
    }

    private void BuildEnvironmentPlan()
    {
        _environmentPlan.Clear();
        if (!_multiEnvironment)
            return;

        var ordered = new List<string>();
        string? cur = Game1.currentLocation?.NameOrUniqueName;
        if (!string.IsNullOrEmpty(cur) && MultiEnvironmentMaps.Contains(cur, StringComparer.OrdinalIgnoreCase))
            ordered.Add(cur);

        foreach (string m in MultiEnvironmentMaps)
        {
            if (!ordered.Contains(m, StringComparer.OrdinalIgnoreCase))
                ordered.Add(m);
        }

        int envCount = Math.Min(ordered.Count, Math.Max(1, _targetCount / 2));
        if (envCount < 2 && _targetCount >= 2)
            envCount = Math.Min(ordered.Count, _targetCount);

        int perEnv = _targetCount / envCount;
        int extra = _targetCount % envCount;
        for (int i = 0; i < envCount; i++)
        {
            int n = perEnv + (i < extra ? 1 : 0);
            if (n > 0)
                _environmentPlan.Enqueue((ordered[i], n));
        }
    }

    private void OnFishCaught(BotContext ctx)
    {
        _caughtCount++;
        _caughtInCurrentMap++;
        ctx.Monitor.Log($"[FishSkill] Caught #{_caughtCount}/{_targetCount} in {_activeMap} (treasures={_treasuresCaught}).", LogLevel.Info);
    }

    private void CleanupFishingState(BotContext ctx)
    {
        if (Game1.player?.CurrentTool is FishingRod rod && rod.fishCaught)
        {
            DismissFishShowcase(rod, ctx);
        }

        ctx.Player.SetHoldUseTool(false);
        ctx.Player.SetFishingCastHold(false);
        ctx.Player.SetFishingControl(active: false, holdButton: false);
        ctx.Pathfinder.Clear(ctx.Player);
        _chasingTreasure = false;
        _recordedCurrentBarTreasure = false;
        _showcaseTicks = 0;
        _treasureMenuTicks = 0;
    }

    private void DismissFishShowcase(FishingRod rod, BotContext ctx)
    {
        if (Game1.player == null || !rod.fishCaught)
            return;

        try
        {
            // Native Stardew 1.6 method called by FishingRod.tickUpdate when clicking/pressing tool button during fish showcase.
            // Safely adds the caught fish to inventory (or opens ItemGrabMenu if bag full), fires multiplayer/special-order hooks,
            // clears rod.fishCaught, and transitions smoothly into treasure chest animation when treasureCaught == true!
            rod.doneHoldingFish(Game1.player, endOfNight: false);
        }
        catch (Exception ex)
        {
            ctx.Monitor.Log($"[FishSkill] doneHoldingFish failed: {ex.Message}", LogLevel.Warn);
            try { rod.doneFishing(Game1.player, consumeBaitAndTackle: true); } catch { }
        }
    }

    private static Point GetWaterAimTile(Point shore, int dir)
    {
        Point d = CardinalDirs[Math.Clamp(dir, 0, 3)];
        return new Point(shore.X + d.X * 3, shore.Y + d.Y * 3);
    }

    /// <summary>
    /// Upgraded PD controller with active, hysteresis-protected Treasure Chest chasing:
    /// 1. Dual-cover: if fish & treasure are close enough to fit in the green bar simultaneously, centers between both!
    /// 2. Committed chase: once catch progress >= 0.56 (0.48 for Golden Treasure!) OR fish is about to finish (>= 0.86),
    ///    locks onto the treasure chest until bar.treasureCaught == true.
    /// 3. Anti-loss safety floor: if fish catch progress drops dangerously low (<= 0.27, or <= 0.32 with low treasure fill),
    ///    temporarily returns to stabilize the fish so we don't lose both the fish and the chest!
    /// </summary>
    private void ControlBobberBarWithTreasure(BobberBar bar, BotContext ctx)
    {
        if (bar.fadeIn || bar.fadeOut)
        {
            ctx.Player.SetFishingControl(active: true, holdButton: false);
            return;
        }

        if (bar.treasureCaught && !_recordedCurrentBarTreasure)
        {
            _recordedCurrentBarTreasure = true;
            _treasuresCaught++;
            _chasingTreasure = false;
            ctx.Monitor.Log($"[FishSkill] Secured fishing {(bar.goldenTreasure ? "GOLDEN " : "")}treasure chest! (total={_treasuresCaught})", LogLevel.Info);
        }

        float fishCenter = bar.bobberPosition + 18f;
        float targetY = fishCenter;

        bool treasureActive = bar.treasure && !bar.treasureCaught && bar.treasureAppearTimer <= 0f;
        if (treasureActive)
        {
            float treasureCenter = bar.treasurePosition + 18f;
            float separation = Math.Abs(fishCenter - treasureCenter);

            // Case A: Fish and treasure can BOTH sit inside our green bar -> hold midpoint and fill both!
            if (separation <= bar.bobberBarHeight * 0.72f)
            {
                targetY = (fishCenter + treasureCenter) * 0.5f;
            }
            else
            {
                float startThreshold = bar.goldenTreasure ? 0.48f : 0.56f;
                float abortThreshold = bar.treasureCatchLevel >= 0.60f ? 0.24f : 0.30f;

                if (!_chasingTreasure)
                {
                    bool safeToChase = bar.distanceFromCatching >= startThreshold;
                    bool almostGotTreasure = bar.treasureCatchLevel >= 0.65f && bar.distanceFromCatching >= 0.34f;
                    bool preventPrematureCatch = bar.distanceFromCatching >= 0.86f; // Don't finish fish before grabbing chest!

                    if (safeToChase || almostGotTreasure || preventPrematureCatch)
                        _chasingTreasure = true;
                }
                else
                {
                    // Hysteresis exit: only pause chasing treasure if fish is at genuine risk of escaping
                    if (bar.distanceFromCatching <= abortThreshold)
                        _chasingTreasure = false;
                }

                if (_chasingTreasure)
                    targetY = treasureCenter;
            }
        }
        else
        {
            _chasingTreasure = false;
        }

        float barCenter = bar.bobberBarPos + bar.bobberBarHeight * 0.5f;
        float predictedCenter = barCenter + bar.bobberBarSpeed * 6.5f;

        bool holdToRise = predictedCenter > targetY + 3.0f;

        // Cushion bottom bounce cleanly
        float bottomLimit = BobberBar.bobberBarTrackHeight - bar.bobberBarHeight - 8f;
        if (bar.bobberBarPos >= bottomLimit && targetY < barCenter + 24f && bar.bobberBarSpeed > 1.4f)
            holdToRise = true;

        ctx.Player.SetFishingControl(active: true, holdButton: holdToRise);
    }

    private static void CollectTreasureMenu(ItemGrabMenu menu, BotContext ctx)
    {
        if (menu.ItemsToGrabMenu?.actualInventory != null)
        {
            var inv = menu.ItemsToGrabMenu.actualInventory;

            // Prioritize higher-value / rare treasure items & caught fish first if bag space is tight
            var indexed = new List<(int Index, Item Item, int Score)>();
            for (int i = 0; i < inv.Count; i++)
            {
                Item? item = inv[i];
                if (item != null)
                    indexed.Add((i, item, ScoreTreasureItem(item)));
            }
            indexed.Sort((a, b) => b.Score.CompareTo(a.Score));

            int taken = 0;
            int dropped = 0;
            foreach (var entry in indexed)
            {
                if (Game1.player.addItemToInventoryBool(entry.Item))
                {
                    inv[entry.Index] = null;
                    taken++;
                }
                else if (Game1.currentLocation != null)
                {
                    // Native Stardew behavior when closing an essential treasure/catch menu with a full inventory:
                    // drop overflow cleanly at feet as debris instead of trapping the AI inside the ItemGrabMenu!
                    Game1.createItemDebris(entry.Item, Game1.player.getStandingPosition(), -1, Game1.currentLocation);
                    inv[entry.Index] = null;
                    dropped++;
                }
            }

            if (taken > 0 || dropped > 0)
                ctx.Monitor.Log($"[FishSkill] Collected {taken} item(s) from fishing menu (overflow dropped at feet={dropped}).", LogLevel.Info);
        }

        menu.exitThisMenu(playSound: false);
        if (ReferenceEquals(Game1.activeClickableMenu, menu))
            Game1.activeClickableMenu = null;
    }

    private static int ScoreTreasureItem(Item item)
    {
        if (item is MeleeWeapon or StardewValley.Objects.Ring or StardewValley.Objects.Boots)
            return 10000;
        if (item is SObject obj)
            return obj.Price * Math.Max(1, obj.Stack) + (obj.Category == SObject.GemCategory ? 500 : 0);
        return item.salePrice() * Math.Max(1, item.Stack);
    }

    private static string ChooseNearestWaterLocation(GameLocation current)
    {
        string name = current.NameOrUniqueName;
        if (name is "Mountain" or "Forest" or "Town" or "Beach" or "Farm")
            return name;

        return "Mountain";
    }

    private static bool FindBestShoreSpot(GameLocation loc, Point origin, out Point bestShore, out int bestDir)
    {
        bestShore = Point.Zero;
        bestDir = 2;

        var (w, h) = TilePathfinder.GetMapSize(loc);
        if (w <= 0 || h <= 0)
            return false;

        int bestScore = int.MinValue;

        for (int x = 1; x < w - 1; x++)
        {
            for (int y = 1; y < h - 1; y++)
            {
                Point p = new(x, y);
                if (!TilePathfinder.IsTileWalkable(loc, p, null))
                    continue;

                for (int dir = 0; dir < 4; dir++)
                {
                    Point d = CardinalDirs[dir];
                    int wx1 = x + d.X;
                    int wy1 = y + d.Y;
                    int wx2 = x + d.X * 2;
                    int wy2 = y + d.Y * 2;
                    int wx3 = x + d.X * 3;
                    int wy3 = y + d.Y * 3;
                    int wx4 = x + d.X * 4;
                    int wy4 = y + d.Y * 4;

                    if (wx3 < 0 || wy3 < 0 || wx3 >= w || wy3 >= h)
                        continue;

                    if (!loc.isOpenWater(wx1, wy1) && !loc.isTileFishable(wx1, wy1))
                        continue;
                    if (!loc.isOpenWater(wx2, wy2) && !loc.isTileFishable(wx2, wy2))
                        continue;
                    if (!loc.isOpenWater(wx3, wy3) && !loc.isTileFishable(wx3, wy3))
                        continue;

                    int depthBonus = (wx4 >= 0 && wy4 >= 0 && wx4 < w && wy4 < h && loc.isOpenWater(wx4, wy4)) ? 50 : 20;
                    int dist = Math.Abs(x - origin.X) + Math.Abs(y - origin.Y);
                    int score = depthBonus - dist;

                    if (score > bestScore)
                    {
                        bestScore = score;
                        bestShore = p;
                        bestDir = dir;
                    }
                }
            }
        }

        return bestScore > int.MinValue;
    }

    private static int FindFishingRodSlot() => InventoryHelper.FindBestFishingRodSlot();
}
