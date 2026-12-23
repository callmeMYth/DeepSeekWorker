using DeepSeekWorker.Core;
using DeepSeekWorker.Movement;
using Microsoft.Xna.Framework;
using StardewModdingAPI;
using StardewValley;
using StardewValley.Locations;
using StardewValley.Menus;
using StardewValley.Monsters;
using StardewValley.Objects;
using StardewValley.Tools;
using SObject = StardewValley.Object;

namespace DeepSeekWorker.Skills;

/// <summary>
/// Hardened Multi-floor Mines Expedition & Strategy skill:
/// - Always prioritizes the Mine Elevator using shared multiplayer depth (`MineShaft.lowestLevelReached`)
///   so farmhands immediately ride unlocked elevators instead of starting from floor 1!
/// - Optimized downward ladder search:
///   1) Never permanently blacklists a downward or entrance ladder (breaks blocking stones via A* instead!).
///   2) Detects Infested / Monster-locked floors (`mustKillAllMonstersToAdvance()`) and hunts remaining monsters to spawn the ladder!
///   3) Prefers nearby fragile rocks when searching for a ladder to minimize stamina waste & maximize speed.
/// - Hard low-stamina gate (Stamina <= 12): stops swinging immediately & triggers RestInBedTask / ReturnHomeTask
///   so the bot NEVER freezes or passes out swinging a pickaxe with no stamina!
/// - Floor-progress watchdog: if a floor makes zero progress for ~10s, cleanly climbs up to Mine lobby and resets via elevator.
/// - Background-safe DialogueHelper confirmation for leaving the mine even when window is unfocused/minimized!
/// </summary>
public sealed class MineSkill : IBotTask
{
    private enum TargetKind
    {
        None,
        RewardChest,
        OreOrPickup,
        BreakableCrate,
        InfestedMonster,
        LadderDown,
        LadderUpToLobby,
        BreakStone
    }

    private const int ActionCooldownTicks = 14;
    private const int MaxTicksPerRock = 420;         // ~7s allows crossing large mine floors to finish every ore & crate
    private const int MaxTicksPerLadder = 360;       // ~6s before replanning path to ladder (NEVER blacklisted!)
    private const int FloorNoProgressWatchdog = 1500; // ~25s truly zero progress -> climb up & refresh

    public string TargetOre { get; }
    public int RequestedFloor { get; }
    public int TargetCount { get; }
    public int PushToFloor { get; }

    private readonly HashSet<Point> _blacklistedTiles = new();
    private readonly Dictionary<Point, DateTime> _tempDangerousTiles = new();
    private readonly HashSet<int> _announcedFloors = new();
    private readonly DebrisPickupHelper _debrisPicker = new();

    private int _startItemCount = -1;
    private int _highestFloorReachedThisRun;
    private int _chestsClaimedThisRun;
    private TravelToLocationTask? _travelToMine;
    private Point? _currentTargetTile;
    private TargetKind _targetKind = TargetKind.None;
    private bool _targetIsPickup;
    private bool _pathStarted;
    private int _actionCooldown;
    private int _nodeTicks;
    private int _swingsWithoutProgress;
    private int _lastTargetRockHp = int.MinValue;
    private int _floorIdleTicks;
    private int _lastStonesCountOnFloor = -1;
    private int _lastObjectsCountOnFloor = -1;
    private int _lastMineLevel = -1;
    private bool _chestDetourAttempted;
    private bool _pickRetrieveAttempted;
    private bool _restockFoodAttempted;
    private bool _climbingUpToLobby;
    private bool _escapingDangerToLadder;
    private bool _floorHasValuableOre;
    private int _oreScanCounter;
    private int _postBreakLootWaitTicks;
    private int _avoidRepathCooldown;
    private bool _finishedPushTarget;
    private int _lowStaminaCooldown;

    /// <summary>True only when MineSkill is actively clearing a mandatory Infested floor in push mode.</summary>
    public bool IsInfestedClearMode => _targetKind == TargetKind.InfestedMonster;

    /// <summary>True when actively sprinting for a ladder/elevator to change floors without lingering.</summary>
    public bool IsEscapingFloor => _climbingUpToLobby || _escapingDangerToLadder || _targetKind == TargetKind.LadderDown;

    /// <summary>
    /// Dual-mode combat policy read by ReflexGuard every tick:
    /// - Floor HAS valuable ore (and HP/food is healthy) -> allow full tactical kiting combat to clear nearby monsters & mine ALL ores!
    /// - Floor has NO ore left (or Push mode / sprinting to ladder / low survival margin) -> evade monsters & change floors immediately!
    /// </summary>
    public bool ShouldAvoidCombatNow
    {
        get
        {
            if (IsInfestedClearMode)
                return false;
            if (PushToFloor > 0 || _climbingUpToLobby || _escapingDangerToLadder || _targetKind == TargetKind.LadderDown)
                return true;
            if (IsLowSurvivalMargin())
                return true;
            return !_floorHasValuableOre;
        }
    }

    public string Name => PushToFloor > 0 ? "MinePush" : "Mine";
    public string Summary => PushToFloor > 0
        ? $"多层矿洞攻略推层至第 {PushToFloor} 层(领宝箱/开电梯)"
        : (RequestedFloor > 0
            ? $"去矿洞({RequestedFloor}层起)多层挖 {TargetOre} x{TargetCount}"
            : $"去矿洞多层挖 {TargetOre} x{TargetCount}");

    public MineSkill(string targetOre = "any", int targetLevel = 0, int targetCount = 20, int pushToFloor = 0)
    {
        TargetOre = string.IsNullOrWhiteSpace(targetOre) ? "any" : targetOre.Trim().ToLowerInvariant();
        RequestedFloor = Math.Max(0, targetLevel);
        TargetCount = Math.Max(1, targetCount);
        PushToFloor = Math.Clamp(pushToFloor, 0, 120);
    }

    /// <summary>
    /// Returns the true unlocked Mine depth in BOTH singleplayer and multiplayer (shared farm progress!).
    /// Fixes farmhands ignoring unlocked elevators when their personal `deepestMineLevel` lags behind the host!
    /// </summary>
    public static int GetUnlockedMineDepth()
    {
        int shared = MineShaft.lowestLevelReached;
        int personal = Game1.player?.deepestMineLevel ?? 0;
        return Math.Max(shared, personal);
    }

    public TaskTickResult Tick(BotContext ctx)
    {
        if (Game1.player == null || Game1.currentLocation == null || Game1.isWarping || Game1.globalFade || Game1.eventUp)
            return TaskTickResult.Running();

        if (_lowStaminaCooldown > 0)
            _lowStaminaCooldown--;

        // Prerequisites check: Mine landslide clears on Spring Day 5 (TotalDays >= 4)
        if (Game1.Date.TotalDays < 4)
        {
            string pfx = ctx.Config.TriggerPrefix;
            return TaskTickResult.Failed(
                $"今天才第 {Game1.Date.TotalDays + 1} 天，矿洞山体滑坡还没清理（第 5 天开通）。人工介入步骤：" +
                $"① 等第 5 天后再发 {pfx} #mine 或 {pfx} 推矿；② 之前可先去钓鱼、种地或收集木头/石头。");
        }

        if (_startItemCount < 0)
            _startItemCount = CountTargetOreInInventory();

        // Check completion condition for ore-farming mode
        if (PushToFloor <= 0)
        {
            int gained = Math.Max(0, CountTargetOreInInventory() - _startItemCount);
            if (gained >= TargetCount)
            {
                ctx.Player.StopMovement();
                string extra = _chestsClaimedThisRun > 0 ? $"，顺手领了 {_chestsClaimedThisRun} 个矿洞宝箱！" : string.Empty;
                return TaskTickResult.Completed($"多层挖矿完成: 已获得 {TargetOre} {gained}/{TargetCount}{extra}");
            }
        }

        // Handle Mine Reward Chest ItemGrabMenu popup cleanly (auto-loot & auto-equip upgrades!)
        // NEVER touch player-opened storage chests (e.g. a player chest placed in the Mine lobby)!
        if (Game1.activeClickableMenu is ItemGrabMenu grabMenu && !ReflexGuard.IsPlayerStorageGrabMenu(grabMenu))
        {
            HandleMineChestMenu(grabMenu, ctx);
            return TaskTickResult.Running();
        }

        // Background-safe "Leave the mine?" (115) AND "Jump down shaft?" (174) confirmation dialog handler!
        if (Game1.activeClickableMenu is DialogueBox db && db.isQuestion)
        {
            if ((_climbingUpToLobby || _targetKind == TargetKind.LadderDown) && _actionCooldown == 0 && DialogueHelper.TrySelectFirstOption(db))
            {
                _actionCooldown = 35;
                _currentTargetTile = null;
                _targetKind = TargetKind.None;
                _pathStarted = false;
            }
            return TaskTickResult.Running();
        }

        // Handle MineElevatorMenu cleanly when open
        if (Game1.activeClickableMenu is MineElevatorMenu elevMenu)
        {
            HandleElevatorMenu(elevMenu, ctx);
            return TaskTickResult.Running();
        }

        if (Game1.globalFade || Game1.activeClickableMenu != null || ctx.Player.IsActionBusy)
            return TaskTickResult.Running();

        if (_actionCooldown > 0)
            _actionCooldown--;

        // HARD LOW-STAMINA SAFETY GATE: never freeze swinging pickaxe at 0 stamina!
        if (Game1.player.Stamina <= 12f || Game1.player.exhausted.Value)
        {
            ctx.Pathfinder.Clear(ctx.Player);
            ctx.Player.StopMovement();

            // If we have edible food, yield cleanly so ReflexGuard eats on next tick
            if (HasAnyEdibleStaminaFood())
                return TaskTickResult.Running();

            if (_lowStaminaCooldown == 0)
            {
                _lowStaminaCooldown = 240;
                if (ctx.Config.AutoRestockFoodForMining &&
                    Game1.timeOfDay < ctx.Config.CurfewTime - 120 &&
                    !RestInBedTask.IsAnyOtherPlayerSleeping() &&
                    RestockFoodSkill.HasFoodAvailableAtHome(ctx.Memory))
                {
                    ctx.Notify("挖矿体力不足且背包口粮吃完了，先回家里箱子拿海草/绿藻补给再回来继续挖！", false);
                    ctx.Tasks.PushInterrupt(new RestockFoodSkill(), ctx);
                }
                else if (!Game1.IsMultiplayer || Game1.timeOfDay >= ctx.Config.CurfewTime || RestInBedTask.IsAnyOtherPlayerSleeping())
                {
                    ctx.Notify("挖矿体力耗尽且暂无可用食物，我先安全退出矿洞睡觉！", false);
                    ctx.Tasks.CancelAll(ctx, new ReturnHomeTask(goToSleep: true), preserveSavedPlan: true);
                }
                else
                {
                    ctx.Notify("挖矿体力不足且暂无食物，先回小屋躺床回满体力再回来继续挖！", false);
                    ctx.Tasks.PushInterrupt(new RestInBedTask(), ctx);
                }
            }
            return TaskTickResult.Running();
        }

        // Smart stack-aware inventory check: only detour to deposit when we truly cannot accept more ore/loot!
        if (!CanAcceptMineLoot())
        {
            if (!_chestDetourAttempted)
            {
                _chestDetourAttempted = true;
                ctx.Monitor.Log($"[MineSkill] Inventory full and cannot stack '{TargetOre}', pushing ChestSkill detour.", LogLevel.Info);
                ctx.Notify($"背包满了且目标矿石({TargetOre})无法继续堆叠，先回{LocationGraph.FormatDisplayName(ctx.Config.PreferredChestMap)}存箱子再继续下矿", false);
                ctx.Tasks.PushInterrupt(new ChestSkill(ctx.Config.PreferredChestMap), ctx);
                return TaskTickResult.Running();
            }

            return TaskTickResult.Failed("背包已满且无法存入箱子，停止挖矿");
        }
        else
        {
            _chestDetourAttempted = false;
        }

        // Verify player has a pickaxe; if stored in our own personal tool chest, retrieve it first!
        int pickSlot = FindPickaxeSlot();
        if (pickSlot < 0)
        {
            if (!_pickRetrieveAttempted && ctx.Memory.HasRecordedStoredTool("pickaxe"))
            {
                _pickRetrieveAttempted = true;
                ctx.Tasks.PushInterrupt(new AcquireToolSkill("pickaxe"), ctx);
                return TaskTickResult.Running();
            }
            return TaskTickResult.Failed("背包里没有我的镐子，无法挖矿");
        }
        _pickRetrieveAttempted = false;

        // Pre-expedition food check: grab Seaweed/Green Algae/cheap rations from Farm/Home chests before heading into the Mines!
        if (!_restockFoodAttempted && Game1.currentLocation is not MineShaft &&
            ctx.Config.AutoRestockFoodForMining &&
            !RestockFoodSkill.HasEnoughFoodInBag(minItems: 8, minStaminaTotal: 150) &&
            RestockFoodSkill.HasFoodAvailableAtHome(ctx.Memory))
        {
            _restockFoodAttempted = true;
            ctx.Notify("下矿前我先顺路去家里箱子拿些海草/绿藻当口粮，打怪不断档！", false);
            ctx.Tasks.PushInterrupt(new RestockFoodSkill(), ctx);
            return TaskTickResult.Running();
        }

        // Case 1: Inside a MineShaft floor!
        if (Game1.currentLocation is MineShaft shaft)
        {
            if (shaft.mineLevel != _lastMineLevel)
                OnEnteredMineFloor(shaft, ctx);

            return TickInsideMineShaft(shaft, pickSlot, ctx);
        }

        // Case 2: In Mine lobby ("Mine")
        if (string.Equals(Game1.currentLocation.NameOrUniqueName, "Mine", StringComparison.OrdinalIgnoreCase))
        {
            _travelToMine = null;
            _climbingUpToLobby = false;

            if (_finishedPushTarget)
            {
                ctx.Player.StopMovement();
                string chestStr = _chestsClaimedThisRun > 0 ? $"，领了 {_chestsClaimedThisRun} 个奖励宝箱" : string.Empty;
                return TaskTickResult.Completed(
                    $"多层矿洞攻略完成！已推至第 {_highestFloorReachedThisRun} 层（当前最深解锁 {GetUnlockedMineDepth()} 层）{chestStr}，并安全返回矿洞大厅！");
            }

            return TickMineLobby(Game1.currentLocation, ctx);
        }

        // Case 3: Somewhere else -> travel to Mine lobby first
        _travelToMine ??= new TravelToLocationTask("Mine");
        TaskTickResult nav = _travelToMine.Tick(ctx);
        if (nav.State == TaskTickState.Failed)
            return TaskTickResult.Failed($"无法前往矿洞: {nav.Message}");

        return TaskTickResult.Running();
    }

    public void OnSuspend(BotContext ctx)
    {
        _pathStarted = false;
        _debrisPicker.ClearActiveOnly();
        _travelToMine?.OnSuspend(ctx);
        ctx.Pathfinder.Clear(ctx.Player);
    }

    private void OnEnteredMineFloor(MineShaft shaft, BotContext ctx)
    {
        _lastMineLevel = shaft.mineLevel;
        _blacklistedTiles.Clear();
        _tempDangerousTiles.Clear();
        _debrisPicker.Reset();
        _currentTargetTile = null;
        _targetKind = TargetKind.None;
        _pathStarted = false;
        _nodeTicks = 0;
        _floorIdleTicks = 0;
        _lastStonesCountOnFloor = shaft.stonesLeftOnThisLevel;
        _lastObjectsCountOnFloor = shaft.objects.Count();
        _climbingUpToLobby = false;
        _escapingDangerToLadder = false;
        _oreScanCounter = 0;
        _postBreakLootWaitTicks = 0;
        _avoidRepathCooldown = 0;
        _floorHasValuableOre = CheckFloorHasValuableOre(shaft, ctx, strictlySafeOnly: IsLowSurvivalMargin());

        if (shaft.mineLevel > _highestFloorReachedThisRun)
            _highestFloorReachedThisRun = shaft.mineLevel;

        string predictorTag = string.Empty;
        if (MinePredictorHelper.IsActive(ctx.Config))
        {
            Point? ladderRock = MinePredictorHelper.FindNearestGuaranteedLadderStone(
                shaft, Game1.player, Game1.player.TilePoint, _blacklistedTiles, out int ladderCount, preferSafeFromMonsters: true);
            predictorTag = ladderRock.HasValue
                ? $" | Predictor矿透: 锁定 {ladderCount} 处必出梯石(最近安全 {ladderRock.Value.X},{ladderRock.Value.Y})"
                : " | Predictor矿透: 已开启";
        }

        string modeTag = PushToFloor > 0
            ? "推层避战速切"
            : (_floorHasValuableOre ? "本层有矿(清怪全挖)" : "本层无矿(避战秒切层)");

        ctx.Monitor.Log($"[MineSkill] Entered Mine floor {shaft.mineLevel} [{modeTag}] (sharedDepth={GetUnlockedMineDepth()}, infested={shaft.mustKillAllMonstersToAdvance()}){predictorTag}.", LogLevel.Info);

        if (shaft.mineLevel % 5 == 0 && shaft.mineLevel <= 120 && _announcedFloors.Add(shaft.mineLevel))
        {
            if (PushToFloor > 0)
                ctx.Notify($"矿洞推进到第 {shaft.mineLevel} 层啦（电梯节点已激活）！", false);
        }
    }

    private TaskTickResult TickMineLobby(GameLocation mineLobby, BotContext ctx)
    {
        int desiredElevFloor = ChooseBestElevatorFloor();
        // STRICT PRIORITY: whenever ANY elevator floor (>=5) is unlocked (unless explicitly asked for floor 1), ALWAYS ride the Mine Elevator!
        Point targetInteract = desiredElevFloor >= 5
            ? FindMineElevatorTile(mineLobby) ?? new Point(17, 3)
            : FindMineLadderTile(mineLobby) ?? new Point(18, 13);

        if (!TilePathfinder.IsAdjacent(Game1.player.TilePoint, targetInteract))
        {
            if (!_pathStarted || _currentTargetTile != targetInteract)
            {
                _currentTargetTile = targetInteract;
                _pathStarted = true;
                if (!ctx.Pathfinder.StartPath(mineLobby, targetInteract, adjacentOnly: true))
                    return TaskTickResult.Failed("矿洞大厅无法到达入口/电梯");
            }

            PathFollowStatus move = ctx.Pathfinder.TickFollow(ctx.Player);
            if (move == PathFollowStatus.StuckOrUnreachable)
            {
                _pathStarted = false;
                return TaskTickResult.Failed("前往矿洞入口受阻");
            }
            return TaskTickResult.Running();
        }

        ctx.Pathfinder.Clear(ctx.Player);
        if (_actionCooldown == 0)
        {
            ctx.Player.TryInteractTile(targetInteract);
            _actionCooldown = 30;
        }

        return TaskTickResult.Running();
    }

    private void HandleElevatorMenu(MineElevatorMenu menu, BotContext ctx)
    {
        // If we clicked the floor elevator (tile 112) inside a MineShaft to return to Mine lobby -> click floor "0"!
        if (_climbingUpToLobby && Game1.currentLocation is MineShaft)
        {
            ClickableComponent? lobbyBtn = menu.elevators.FirstOrDefault(cc => cc.name == "0");
            if (lobbyBtn != null)
            {
                ctx.Monitor.Log("[MineSkill] Taking floor elevator (0) back to Mine lobby.", LogLevel.Info);
                menu.receiveLeftClick(lobbyBtn.bounds.Center.X, lobbyBtn.bounds.Center.Y, playSound: false);
                _actionCooldown = 40;
                _pathStarted = false;
                _currentTargetTile = null;
                return;
            }
            menu.exitThisMenu(playSound: false);
            return;
        }

        int desiredFloor = ChooseBestElevatorFloor();
        ClickableComponent? bestBtn = null;
        int bestDiff = int.MaxValue;

        foreach (ClickableComponent cc in menu.elevators)
        {
            // Strictly ignore floor 0 (Mine lobby button)! Only pick unlocked floors >= 5!
            if (int.TryParse(cc.name, out int floorNum) && floorNum >= 5)
            {
                if (PushToFloor > 0 && floorNum > PushToFloor)
                    continue;

                int diff = Math.Abs(floorNum - desiredFloor);
                if (diff < bestDiff)
                {
                    bestDiff = diff;
                    bestBtn = cc;
                }
            }
        }

        if (bestBtn != null)
        {
            ctx.Monitor.Log($"[MineSkill] Riding MineElevator to floor {bestBtn.name} (desired {desiredFloor}, unlockedDepth={GetUnlockedMineDepth()}).", LogLevel.Info);
            menu.receiveLeftClick(bestBtn.bounds.Center.X, bestBtn.bounds.Center.Y, playSound: false);
            _actionCooldown = 40;
            _pathStarted = false;
            _currentTargetTile = null;
        }
        else
        {
            menu.exitThisMenu(playSound: false);
        }
    }

    private TaskTickResult TickInsideMineShaft(MineShaft shaft, int pickSlot, BotContext ctx)
    {
        if (_postBreakLootWaitTicks > 0)
            _postBreakLootWaitTicks--;
        if (_avoidRepathCooldown > 0)
            _avoidRepathCooldown--;

        // Periodically refresh whether this floor still has valuable ores so ReflexGuard switches instantaneously
        // between "clear monsters to harvest ores" and "no ore left -> evade & switch floor"!
        _oreScanCounter++;
        if (_oreScanCounter >= 12 || !_currentTargetTile.HasValue)
        {
            _oreScanCounter = 0;
            bool lowSurvival = IsLowSurvivalMargin();
            _floorHasValuableOre = CheckFloorHasValuableOre(shaft, ctx, strictlySafeOnly: lowSurvival);
        }

        // Floor progress watchdog: reset whenever stones OR crates/objects drop (we broke a rock/ore/crate!)
        int curObjCount = shaft.objects.Count();
        if (shaft.stonesLeftOnThisLevel != _lastStonesCountOnFloor || curObjCount != _lastObjectsCountOnFloor)
        {
            _lastStonesCountOnFloor = shaft.stonesLeftOnThisLevel;
            _lastObjectsCountOnFloor = curObjCount;
            _floorIdleTicks = 0;
        }
        else
        {
            _floorIdleTicks++;
        }

        // If stuck on a weird floor with zero progress for ~25s -> climb up to Mine lobby and take elevator to refresh!
        if (_floorIdleTicks >= FloorNoProgressWatchdog && _targetKind != TargetKind.LadderUpToLobby)
        {
            ctx.Monitor.Log($"[MineSkill] Watchdog triggered on floor {shaft.mineLevel} (no progress for 25s) -> climbing UP to lobby to refresh.", LogLevel.Warn);
            _floorIdleTicks = 0;
            _climbingUpToLobby = true;
            _escapingDangerToLadder = true;
            SetFloorTarget(GetEntranceLadderUpTile(shaft), TargetKind.LadderUpToLobby, isPickup: true);
        }

        // Validate existing target
        if (_currentTargetTile.HasValue)
        {
            _nodeTicks++;
            bool stillValid = _targetKind switch
            {
                TargetKind.RewardChest => IsUnclaimedRewardChest(shaft, _currentTargetTile.Value),
                TargetKind.LadderDown => IsDownwardLadder(shaft, _currentTargetTile.Value),
                TargetKind.LadderUpToLobby => true,
                TargetKind.InfestedMonster => HasLivingNonInvincibleMonster(shaft),
                TargetKind.BreakableCrate => IsBreakableCrateAt(shaft, _currentTargetTile.Value),
                TargetKind.OreOrPickup or TargetKind.BreakStone => IsValidMineNode(shaft, _currentTargetTile.Value),
                _ => false
            };

            int maxTicks = _targetKind is TargetKind.LadderDown or TargetKind.LadderUpToLobby
                ? MaxTicksPerLadder
                : MaxTicksPerRock;

            if (!stillValid || _nodeTicks > maxTicks)
            {
                if (!stillValid && _targetKind is TargetKind.OreOrPickup or TargetKind.BreakableCrate or TargetKind.BreakStone or TargetKind.RewardChest)
                {
                    _floorIdleTicks = 0; // Progress made!
                    if (_targetKind is TargetKind.OreOrPickup or TargetKind.BreakableCrate)
                        _postBreakLootWaitTicks = 20; // Brief magnet window so popped ore/crate drops enter bag cleanly!
                }

                // CRITICAL: NEVER permanently blacklist downward ladders, entrance ladders, or reward chests!
                if (_nodeTicks > maxTicks && _targetKind is TargetKind.OreOrPickup or TargetKind.BreakableCrate or TargetKind.BreakStone)
                    _blacklistedTiles.Add(_currentTargetTile.Value);

                _currentTargetTile = null;
                _targetKind = TargetKind.None;
                _pathStarted = false;
                _nodeTicks = 0;
                _oreScanCounter = 12; // Force immediate re-scan of floor ore & crate presence!
            }
            else if (ShouldAvoidCombatNow &&
                     _targetKind is TargetKind.BreakStone or TargetKind.OreOrPickup or TargetKind.BreakableCrate &&
                     !TilePathfinder.IsAdjacent(Game1.player.TilePoint, _currentTargetTile.Value) &&
                     _nodeTicks % 15 == 0)
            {
                // While in evasive mode (no-ore floor skip, push blitz, or low-HP survival),
                // if a monster walks right on top of the rock we were walking toward, temporarily skip it and pick a safer one!
                int targetDanger = MinePredictorHelper.ComputeTileMonsterDanger(shaft, _currentTargetTile.Value, out float nearestM);
                if (targetDanger >= 100 && nearestM <= 2.15f)
                {
                    _tempDangerousTiles[_currentTargetTile.Value] = DateTime.UtcNow.AddSeconds(6.0);
                    _currentTargetTile = null;
                    _targetKind = TargetKind.None;
                    _pathStarted = false;
                    _nodeTicks = 0;
                    ctx.Pathfinder.Clear(ctx.Player);
                }
            }
        }

        // Proactive ground-debris pickup!
        // Sweep ALL popped ores/coal/gems/geodes/crate drops across the floor BEFORE leaving via ladder!
        bool canSweepDropsNow = !_climbingUpToLobby && !IsLowSurvivalMargin() && PushToFloor <= 0
            && (_debrisPicker.IsPickingUp || !_currentTargetTile.HasValue || _targetKind == TargetKind.LadderDown);

        if (canSweepDropsNow &&
            _debrisPicker.TryTickPickup(
                ctx, shaft,
                scanRadiusTiles: 12.0f,
                avoidMonsters: ctx.Config.MineAvoidCombat && ShouldAvoidCombatNow,
                skipMonsterGuardedDrops: ShouldAvoidCombatNow))
        {
            _floorIdleTicks = 0;
            return TaskTickResult.Running();
        }

        // Select next strategic target inside this mine floor
        if (!_currentTargetTile.HasValue)
        {
            Point origin = Game1.player.TilePoint;
            bool predictorOn = MinePredictorHelper.IsActive(ctx.Config);
            bool lowSurvival = IsLowSurvivalMargin();
            HashSet<Point>? tempSkipped = GetActiveTempDangerousTiles();
            _floorHasValuableOre = CheckFloorHasValuableOre(shaft, ctx, strictlySafeOnly: lowSurvival);
            bool evadeForLadder = ctx.Config.MineAvoidCombat && (PushToFloor > 0 || lowSurvival || !_floorHasValuableOre);
            _escapingDangerToLadder = false;

            // PRIORITY 1: Claim unclaimed 10/20/30.../120 Mine Reward Chest!
            Point? rewardChest = FindNearestRewardChest(shaft, origin);
            if (rewardChest.HasValue)
            {
                SetFloorTarget(rewardChest.Value, TargetKind.RewardChest, isPickup: true);
            }
            // PRIORITY 2: Reached push target OR went past optimal ore band -> climb UP entrance ladder to lobby!
            else if (ShouldClimbUpToLobby(shaft))
            {
                _climbingUpToLobby = true;
                _escapingDangerToLadder = true;
                if (PushToFloor > 0 && shaft.mineLevel >= PushToFloor)
                    _finishedPushTarget = true;

                Point upLadder = GetEntranceLadderUpTile(shaft);
                ctx.Monitor.Log($"[MineSkill] Climbing UP entrance ladder at ({upLadder.X},{upLadder.Y}) from floor {shaft.mineLevel} to Mine lobby.", LogLevel.Info);
                SetFloorTarget(upLadder, TargetKind.LadderUpToLobby, isPickup: true);
            }
            // PRIORITY 3 (Push Mode): Downward ladder already visible -> descend immediately!
            else if (PushToFloor > 0 && FindDownwardLadder(shaft, origin, preferSafeFromMonsters: true) is Point fastLadder)
            {
                _escapingDangerToLadder = true;
                SetFloorTarget(fastLadder, TargetKind.LadderDown, isPickup: true);
            }
            // PRIORITY 4 (Infested / Monster-locked floor!):
            // - Resource mining mode with NO valuable ore left -> NEVER waste HP/time clearing 20 slimes; climb UP to lobby & refresh!
            // - Push mode right after elevator (floor % 5 == 1) or low HP -> refresh cleanly; otherwise clear monsters to keep push progress!
            else if (shaft.mustKillAllMonstersToAdvance() && (PushToFloor > 0 || !_floorHasValuableOre))
            {
                bool shouldSkipInfested = PushToFloor <= 0
                    || lowSurvival
                    || (shaft.mineLevel % 5 == 1 && GetUnlockedMineDepth() >= 5);

                if (shouldSkipInfested)
                {
                    _climbingUpToLobby = true;
                    _escapingDangerToLadder = true;
                    Point upLadder = GetEntranceLadderUpTile(shaft);
                    ctx.Monitor.Log($"[MineSkill] Infested floor {shaft.mineLevel} has no ore (or low HP/fresh elevator) -> evading UP to lobby to refresh!", LogLevel.Info);
                    SetFloorTarget(upLadder, TargetKind.LadderUpToLobby, isPickup: true);
                }
                else if (FindNearestMonsterTile(shaft, origin) is Point monsterTile)
                {
                    SetFloorTarget(monsterTile, TargetKind.InfestedMonster, isPickup: false);
                }
                else
                {
                    _climbingUpToLobby = true;
                    _escapingDangerToLadder = true;
                    SetFloorTarget(GetEntranceLadderUpTile(shaft), TargetKind.LadderUpToLobby, isPickup: true);
                }
            }
            // PRIORITY 4.5 (Push Mode + Predictor X-Ray!): Smash the safest guaranteed-ladder stone in ONE hit to blitz floors!
            else if (PushToFloor > 0 && predictorOn &&
                (MinePredictorHelper.FindNearestGuaranteedLadderStone(shaft, Game1.player, origin, _blacklistedTiles, out _, preferSafeFromMonsters: true, tempSkipped: tempSkipped)
                 ?? MinePredictorHelper.FindNearestGuaranteedLadderStone(shaft, Game1.player, origin, _blacklistedTiles, out _, preferSafeFromMonsters: true)) is Point pushXrayLadderRock)
            {
                SetFloorTarget(pushXrayLadderRock, TargetKind.BreakStone, isPickup: false);
            }
            // PRIORITY 5 (Resource Mode + Predictor X-Ray!): Mine high-value ore / gem / coal / geode stones!
            // Safe monster-free ores are mined FIRST; guarded ores follow cleanly when HP is healthy!
            else if (PushToFloor <= 0 && predictorOn &&
                MinePredictorHelper.FindBestPredictedResourceStone(
                    shaft, Game1.player, origin, TargetOre, _blacklistedTiles,
                    preferSafeOrder: true, strictlyAvoidDanger: lowSurvival, tempSkipped: lowSurvival ? tempSkipped : null) is Point predictedResTile)
            {
                SetFloorTarget(predictedResTile, TargetKind.OreOrPickup, isPickup: false);
            }
            // PRIORITY 5.5: Target ore nodes / valuable mineral ground pickups (safe-first ordering)
            else if (FindNearestOreOrMineral(shaft, origin, out bool isPickup, preferSafeOrder: true, strictlyAvoidDanger: lowSurvival, tempSkipped: lowSurvival ? tempSkipped : null) is Point oreTile)
            {
                SetFloorTarget(oreTile, TargetKind.OreOrPickup, isPickup);
            }
            // PRIORITY 5.8: Break ALL wooden crates & barrels (BreakableContainer) on this floor BEFORE descending!
            else if (PushToFloor <= 0 &&
                FindNearestBreakableCrate(shaft, origin, preferSafeOrder: true, strictlyAvoidDanger: lowSurvival, tempSkipped: lowSurvival ? tempSkipped : null) is Point crateTile)
            {
                SetFloorTarget(crateTile, TargetKind.BreakableCrate, isPickup: false);
            }
            // PRIORITY 6: Floor ores & crates ALL cleared (or low HP) -> descend downward ladder IMMEDIATELY in evasive mode!
            else if (FindDownwardLadder(shaft, origin, preferSafeFromMonsters: evadeForLadder) is Point ladderDown)
            {
                _floorHasValuableOre = false;
                _escapingDangerToLadder = true;
                SetFloorTarget(ladderDown, TargetKind.LadderDown, isPickup: true);
            }
            // PRIORITY 6.5 (Predictor X-Ray!): Floor resources done -> smash the safest 1-hit guaranteed-ladder stone to switch floor!
            else if (predictorOn &&
                (MinePredictorHelper.FindNearestGuaranteedLadderStone(shaft, Game1.player, origin, _blacklistedTiles, out _, preferSafeFromMonsters: evadeForLadder, tempSkipped: tempSkipped)
                 ?? MinePredictorHelper.FindNearestGuaranteedLadderStone(shaft, Game1.player, origin, _blacklistedTiles, out _, preferSafeFromMonsters: evadeForLadder)) is Point xrayLadderRock)
            {
                _floorHasValuableOre = false;
                SetFloorTarget(xrayLadderRock, TargetKind.BreakStone, isPickup: false);
            }
            // PRIORITY 7: Fallback (non-predictor or transitional rock) -> break safest nearby fragile rock to uncover downward ladder!
            else if ((FindBestRockForLadder(shaft, origin, preferSafeFromMonsters: evadeForLadder, tempSkipped: tempSkipped)
                      ?? FindBestRockForLadder(shaft, origin, preferSafeFromMonsters: evadeForLadder)) is Point stone)
            {
                _floorHasValuableOre = false;
                SetFloorTarget(stone, TargetKind.BreakStone, isPickup: false);
            }
            // PRIORITY 8: Floor cleared with no downward ladder (e.g. floor 120) -> climb UP to lobby!
            else
            {
                _floorHasValuableOre = false;
                _climbingUpToLobby = true;
                _escapingDangerToLadder = true;
                Point upLadder = GetEntranceLadderUpTile(shaft);
                ctx.Monitor.Log($"[MineSkill] Floor {shaft.mineLevel} cleared with no downward ladder; climbing UP to Mine lobby.", LogLevel.Info);
                SetFloorTarget(upLadder, TargetKind.LadderUpToLobby, isPickup: true);
            }
        }

        Point target = _currentTargetTile!.Value;

        // Special case: hunting down remaining monsters on an Infested floor (walk close so ReflexGuard engages cleanly!)
        if (_targetKind == TargetKind.InfestedMonster)
        {
            Point? liveM = FindNearestMonsterTile(shaft, Game1.player.TilePoint);
            if (!liveM.HasValue)
            {
                _currentTargetTile = null;
                _targetKind = TargetKind.None;
                return TaskTickResult.Running();
            }
            target = liveM.Value;
            if (!_pathStarted || !ctx.Pathfinder.IsActive || _nodeTicks % 30 == 0)
            {
                _pathStarted = true;
                ctx.Pathfinder.StartPath(shaft, target, adjacentOnly: true, avoidMonsters: false);
            }
            ctx.Pathfinder.TickFollow(ctx.Player);
            return TaskTickResult.Running();
        }

        bool isCloseEnough = _targetKind == TargetKind.LadderUpToLobby
            ? (TilePathfinder.IsAdjacent(Game1.player.TilePoint, target)
                || (shaft.tileBeneathLadder != Vector2.Zero && Game1.player.TilePoint == shaft.tileBeneathLadder.ToPoint())
                || (shaft.tileBeneathElevator != Vector2.Zero && Game1.player.TilePoint == shaft.tileBeneathElevator.ToPoint()))
            : TilePathfinder.IsAdjacent(Game1.player.TilePoint, target);

        if (!isCloseEnough)
        {
            // Only apply monster-detour A* when actively evading (no-ore floor skip, push blitz, escaping, or low HP);
            // when the floor HAS ore and HP is healthy, walk directly to harvest & let ReflexGuard finish nearby monsters!
            bool useMonsterAvoidPath = ctx.Config.MineAvoidCombat && ShouldAvoidCombatNow;

            // Dynamic monster detour: while moving in evasive mode, if a moving monster walks onto the next 1-2 waypoints, replan around it!
            if (useMonsterAvoidPath && ShouldAvoidCombatNow && ctx.Pathfinder.IsActive && _avoidRepathCooldown == 0 &&
                ctx.Pathfinder.HasMonsterBlockingAhead(shaft, lookaheadWaypoints: 2, dangerRadiusTiles: 1.80f))
            {
                _avoidRepathCooldown = 18;
                _pathStarted = false;
            }

            // CRITICAL FIX: Also restart path immediately when !ctx.Pathfinder.IsActive (e.g., right after ReflexGuard finishes a quick dodge/knockback!)
            if (!_pathStarted || !ctx.Pathfinder.IsActive)
            {
                _pathStarted = true;
                bool ok;
                if (_targetKind == TargetKind.LadderUpToLobby)
                {
                    var exits = LocationGraph.FindMineShaftExitTiles(shaft);
                    Point matchedExit = target;
                    ok = exits.Count > 0 && ctx.Pathfinder.StartPathToAnyWarpTile(shaft, exits, requiresActionPress: true, out matchedExit, avoidMonsters: useMonsterAvoidPath);
                    if (ok)
                        _currentTargetTile = matchedExit;
                    else
                        ok = ctx.Pathfinder.StartPath(shaft, target, adjacentOnly: true, avoidMonsters: useMonsterAvoidPath);
                }
                else
                {
                    ok = ctx.Pathfinder.StartPath(shaft, target, adjacentOnly: true, avoidMonsters: useMonsterAvoidPath);
                }

                if (!ok)
                {
                    if (_targetKind == TargetKind.LadderUpToLobby)
                    {
                        _travelToMine = new TravelToLocationTask("Mine");
                        return _travelToMine.Tick(ctx);
                    }
                    // If ladder is temporarily blocked, break nearest rock toward it instead of blacklisting the ladder!
                    if (_targetKind == TargetKind.LadderDown &&
                        TilePathfinder.FindBlockingBreakableTileBetween(shaft, Game1.player.TilePoint, target, out Point rockBlock, out int slot))
                    {
                        ctx.Player.SelectToolSlot(slot);
                        ctx.Player.UseToolTowards(rockBlock);
                        _actionCooldown = ActionCooldownTicks;
                        _pathStarted = false;
                        return TaskTickResult.Running();
                    }
                    if (_targetKind is TargetKind.OreOrPickup or TargetKind.BreakableCrate or TargetKind.BreakStone)
                        _blacklistedTiles.Add(target);

                    _currentTargetTile = null;
                    _targetKind = TargetKind.None;
                    _pathStarted = false;
                    return TaskTickResult.Running();
                }
            }

            PathFollowStatus status = ctx.Pathfinder.TickFollow(ctx.Player);
            if (status == PathFollowStatus.StuckOrUnreachable)
            {
                if (_targetKind == TargetKind.LadderUpToLobby)
                {
                    _travelToMine = new TravelToLocationTask("Mine");
                    return _travelToMine.Tick(ctx);
                }
                if (_targetKind is TargetKind.OreOrPickup or TargetKind.BreakableCrate or TargetKind.BreakStone)
                    _blacklistedTiles.Add(target);

                _currentTargetTile = null;
                _targetKind = TargetKind.None;
                _pathStarted = false;
            }
            return TaskTickResult.Running();
        }

        ctx.Pathfinder.Clear(ctx.Player);
        if (_actionCooldown > 0)
            return TaskTickResult.Running();

        switch (_targetKind)
        {
            case TargetKind.RewardChest:
                InteractRewardChest(shaft, target, ctx);
                _floorIdleTicks = 0;
                _actionCooldown = 35;
                break;

            case TargetKind.LadderUpToLobby:
                // Let freshly mined flying ore finish magnetizing into our bag before warping out (unless low HP!)
                if (_postBreakLootWaitTicks > 0 && shaft.debris.Count > 0 && !IsLowSurvivalMargin())
                    return TaskTickResult.Running();
                _climbingUpToLobby = true;
                ctx.Player.TryInteractTile(target);
                _actionCooldown = 28;
                break;

            case TargetKind.LadderDown:
                if (_postBreakLootWaitTicks > 0 && shaft.debris.Count > 0 && !IsLowSurvivalMargin())
                    return TaskTickResult.Running();
                ctx.Player.TryInteractTile(target);
                _actionCooldown = 24;
                break;

            case TargetKind.OreOrPickup when _targetIsPickup:
                ctx.Player.TryInteractTile(target);
                _floorIdleTicks = 0;
                _actionCooldown = 20;
                break;

            case TargetKind.BreakableCrate:
            {
                // Smash mine crates/barrels with strongest Weapon or Scythe (0 stamina!), falling back to Pickaxe!
                int crateSlot = InventoryHelper.FindBestWeaponSlot(allowScytheFallback: true, allowPickaxeFallback: false);
                if (crateSlot < 0)
                    crateSlot = pickSlot;

                if (ctx.Player.SelectToolSlot(crateSlot) && ctx.Player.UseToolTowards(target))
                {
                    _floorIdleTicks = 0;
                    _actionCooldown = ActionCooldownTicks;
                }
                break;
            }

            default:
                // Anti-empty-swing guard: track target rock durability; if 5 consecutive swings cause zero damage, skip!
                if (shaft.objects.TryGetValue(new Vector2(target.X, target.Y), out SObject? rockObj) && rockObj != null)
                {
                    int curHp = rockObj.MinutesUntilReady;
                    if (curHp == _lastTargetRockHp)
                    {
                        _swingsWithoutProgress++;
                        if (_swingsWithoutProgress >= 5)
                        {
                            ctx.Monitor.Log($"[MineSkill] Target rock at ({target.X},{target.Y}) took no damage after 5 swings; blacklisting & switching.", LogLevel.Trace);
                            _blacklistedTiles.Add(target);
                            _currentTargetTile = null;
                            _targetKind = TargetKind.None;
                            _pathStarted = false;
                            _swingsWithoutProgress = 0;
                            _lastTargetRockHp = int.MinValue;
                            return TaskTickResult.Running();
                        }
                    }
                    else
                    {
                        _lastTargetRockHp = curHp;
                        _swingsWithoutProgress = 0;
                    }
                }
                else
                {
                    // Object already gone -> clear immediately without wasting an empty swing on air!
                    _currentTargetTile = null;
                    _targetKind = TargetKind.None;
                    _pathStarted = false;
                    return TaskTickResult.Running();
                }

                ctx.Player.SelectToolSlot(pickSlot);
                ctx.Player.UseToolTowards(target);
                _actionCooldown = ActionCooldownTicks;
                break;
        }

        return TaskTickResult.Running();
    }

    private void SetFloorTarget(Point tile, TargetKind kind, bool isPickup)
    {
        _currentTargetTile = tile;
        _targetKind = kind;
        _targetIsPickup = isPickup;
        _pathStarted = false;
        _nodeTicks = 0;
        _swingsWithoutProgress = 0;
        _lastTargetRockHp = int.MinValue;
    }

    private void InteractRewardChest(MineShaft shaft, Point tile, BotContext ctx)
    {
        string lootPreview = string.Empty;
        if (shaft.objects.TryGetValue(new Vector2(tile.X, tile.Y), out SObject? obj) && obj is Chest c)
        {
            var names = c.Items.Where(it => it != null).Select(it => it!.DisplayName).ToList();
            if (names.Count > 0)
                lootPreview = string.Join("、", names);
        }

        ctx.Player.TryInteractTile(tile);

        if (!IsUnclaimedRewardChest(shaft, tile))
        {
            _chestsClaimedThisRun++;
            AutoEquipBetterBootsAndSyncTools(ctx);
            string rewardMsg = string.IsNullOrEmpty(lootPreview)
                ? $"在矿洞第 {shaft.mineLevel} 层领取了奖励宝箱！"
                : $"在矿洞第 {shaft.mineLevel} 层领取了奖励宝箱：【{lootPreview}】！";
            ctx.Monitor.Log($"[MineSkill] {rewardMsg}", LogLevel.Info);
            ctx.Notify(rewardMsg, false);
            ctx.Player.TrySendEmote("happy", minCooldownSeconds: 2.0);
        }
    }

    private void HandleMineChestMenu(ItemGrabMenu menu, BotContext ctx)
    {
        var takenNames = new List<string>();
        if (menu.ItemsToGrabMenu?.actualInventory != null)
        {
            for (int i = menu.ItemsToGrabMenu.actualInventory.Count - 1; i >= 0; i--)
            {
                Item? item = menu.ItemsToGrabMenu.actualInventory[i];
                if (item != null && Game1.player.addItemToInventoryBool(item))
                {
                    takenNames.Add(item.DisplayName);
                    menu.ItemsToGrabMenu.actualInventory[i] = null;
                }
            }
        }

        menu.exitThisMenu(playSound: false);
        if (takenNames.Count > 0)
        {
            _chestsClaimedThisRun++;
            AutoEquipBetterBootsAndSyncTools(ctx);
            int lv = Game1.currentLocation is MineShaft ms ? ms.mineLevel : 0;
            ctx.Notify($"在矿洞第 {lv} 层宝箱拿到了：【{string.Join("、", takenNames)}】！", false);
        }
        _actionCooldown = 20;
    }

    private static void AutoEquipBetterBootsAndSyncTools(BotContext ctx)
    {
        Farmer? p = Game1.player;
        if (p == null)
            return;

        int curScore = p.boots.Value != null
            ? p.boots.Value.defenseBonus.Value * 2 + p.boots.Value.immunityBonus.Value
            : -1;

        for (int i = 0; i < p.Items.Count; i++)
        {
            if (p.Items[i] is Boots candidate)
            {
                int score = candidate.defenseBonus.Value * 2 + candidate.immunityBonus.Value;
                if (score > curScore)
                {
                    Boots? oldBoots = p.boots.Value;
                    p.boots.Value = candidate;
                    candidate.onEquip(p);
                    p.Items[i] = oldBoots;
                    curScore = score;
                    ctx.Monitor.Log($"[MineSkill] Auto-equipped stronger boots: {candidate.DisplayName} (DEF+{candidate.defenseBonus.Value}, IMM+{candidate.immunityBonus.Value}).", LogLevel.Info);
                }
            }
        }

        ctx.Memory.SyncOwnedToolsFromInventory();
    }

    private bool ShouldClimbUpToLobby(MineShaft shaft)
    {
        int lv = shaft.mineLevel;

        if (PushToFloor > 0 && lv >= PushToFloor)
            return true;

        if (lv >= 120)
            return true;

        if (PushToFloor <= 0 && GetUnlockedMineDepth() >= 15)
        {
            if (TargetOre is "copper" or "铜" or "铜矿" && lv >= 40)
                return true;
            if (TargetOre is "iron" or "铁" or "铁矿" && lv >= 80)
                return true;
            if (TargetOre is "coal" or "煤" or "煤炭" && lv >= 70)
                return true;
        }

        return false;
    }

    private int ChooseBestElevatorFloor()
    {
        int unlockedDepth = GetUnlockedMineDepth();
        int maxElevator = Math.Min(115, (Math.Min(120, unlockedDepth) / 5) * 5);

        // No elevator floors unlocked yet -> must climb down floor 1 ladder
        if (maxElevator < 5)
            return 1;

        // Explicit request for floor 1 only -> use ladder
        if (PushToFloor <= 0 && RequestedFloor == 1)
            return 1;

        // Floor-pushing expedition: ride elevator to highest unlocked 5-floor stop < PushToFloor!
        if (PushToFloor > 0)
        {
            if (maxElevator >= PushToFloor)
                return Math.Max(5, ((PushToFloor - 1) / 5) * 5);
            return maxElevator;
        }

        if (RequestedFloor > 1)
        {
            int clamped = Math.Min(RequestedFloor, maxElevator);
            return Math.Max(5, (clamped / 5) * 5);
        }

        // Priority elevator floor by ore type (ALWAYS >= 5 when elevators exist!)
        int preferred = TargetOre switch
        {
            "copper" or "铜" or "铜矿" => 20, // Floors 21-29: abundant copper, bright visibility, weaker monsters than dark 31-39!
            "iron" or "铁" or "铁矿" => 40,
            "coal" or "煤" or "煤炭" => 45,
            "gold" or "金" or "金矿" => 80,
            "quartz" or "石英" => 5,
            "stone" or "石头" => 5,
            _ => maxElevator
        };

        int chosen = Math.Min(preferred, maxElevator);
        return Math.Max(5, (chosen / 5) * 5);
    }

    private Point? FindNearestRewardChest(MineShaft shaft, Point origin)
    {
        Point? best = null;
        int bestDist = int.MaxValue;

        foreach (var kv in shaft.objects.Pairs)
        {
            Point tile = kv.Key.ToPoint();
            if (kv.Value is Chest c && !c.playerChest.Value && c.Items.Count > 0)
            {
                int dist = Math.Abs(tile.X - origin.X) + Math.Abs(tile.Y - origin.Y);
                if (dist < bestDist)
                {
                    bestDist = dist;
                    best = tile;
                }
            }
        }

        return best;
    }

    private static bool IsUnclaimedRewardChest(MineShaft shaft, Point tile)
    {
        return shaft.objects.TryGetValue(new Vector2(tile.X, tile.Y), out SObject? obj) &&
            obj is Chest c && !c.playerChest.Value && c.Items.Count > 0;
    }

    internal static Point GetEntranceLadderUpTile(MineShaft shaft)
    {
        var exits = LocationGraph.FindMineShaftExitTiles(shaft);
        if (exits.Count > 0)
            return exits[0];
        return new Point((int)shaft.tileBeneathLadder.X, Math.Max(0, (int)shaft.tileBeneathLadder.Y - 1));
    }

    private static bool HasLivingNonInvincibleMonster(MineShaft shaft)
    {
        return FindNearestMonsterTile(shaft, Game1.player?.TilePoint ?? Point.Zero).HasValue;
    }

    private static Point? FindNearestMonsterTile(MineShaft shaft, Point origin)
    {
        Point? best = null;
        int bestDist = int.MaxValue;

        foreach (NPC npc in shaft.characters)
        {
            if (npc is not Monster m || m.Health <= 0 || m.IsInvisible)
                continue;
            if (m is Bug bug && bug.isArmoredBug.Value)
                continue;
            if (m is Spiker)
                continue;

            Point mt = m.TilePoint;
            int d = Math.Abs(mt.X - origin.X) + Math.Abs(mt.Y - origin.Y);
            if (d < bestDist)
            {
                bestDist = d;
                best = mt;
            }
        }

        return best;
    }

    private HashSet<Point>? GetActiveTempDangerousTiles()
    {
        if (_tempDangerousTiles.Count == 0)
            return null;

        DateTime now = DateTime.UtcNow;
        List<Point>? expired = null;
        HashSet<Point>? active = null;

        foreach (var kv in _tempDangerousTiles)
        {
            if (kv.Value <= now)
            {
                expired ??= new List<Point>();
                expired.Add(kv.Key);
            }
            else
            {
                active ??= new HashSet<Point>();
                active.Add(kv.Key);
            }
        }

        if (expired != null)
        {
            foreach (Point p in expired)
                _tempDangerousTiles.Remove(p);
        }

        return active;
    }

    private bool CheckFloorHasValuableOre(MineShaft shaft, BotContext ctx, bool strictlySafeOnly)
    {
        // Push-floor blitz & pure ordinary-stone farming never treat ordinary rocks as "ore worth fighting for"
        if (PushToFloor > 0 || TargetOre is "stone" or "石头")
            return false;

        Point origin = Game1.player?.TilePoint ?? Point.Zero;
        HashSet<Point>? tempSkipped = strictlySafeOnly ? GetActiveTempDangerousTiles() : null;

        if (MinePredictorHelper.IsActive(ctx.Config) && Game1.player != null)
        {
            if (MinePredictorHelper.FindBestPredictedResourceStone(
                    shaft, Game1.player, origin, TargetOre, _blacklistedTiles,
                    preferSafeOrder: true, strictlyAvoidDanger: strictlySafeOnly, tempSkipped: tempSkipped).HasValue)
            {
                return true;
            }
        }

        if (FindNearestOreOrMineral(
            shaft, origin, out _,
            preferSafeOrder: true, strictlyAvoidDanger: strictlySafeOnly, tempSkipped: tempSkipped).HasValue)
        {
            return true;
        }

        // Also keep clearing the floor while wooden crates/barrels (BreakableContainer) remain!
        return FindNearestBreakableCrate(
            shaft, origin,
            preferSafeOrder: true, strictlyAvoidDanger: strictlySafeOnly, tempSkipped: tempSkipped).HasValue;
    }

    private static bool IsLowSurvivalMargin()
    {
        Farmer? p = Game1.player;
        if (p == null || p.maxHealth <= 0)
            return false;

        float hpRatio = (float)p.health / p.maxHealth;
        if (hpRatio < 0.28f || p.health <= 26)
            return true;

        return (hpRatio < 0.48f || p.health <= 42) && !HasAnyEdibleHealthFood();
    }

    private static bool HasAnyEdibleHealthFood()
    {
        if (Game1.player == null) return false;
        foreach (Item? it in Game1.player.Items)
        {
            if (it is SObject o && RestockFoodSkill.IsAllowedConsumptionFood(o) && o.healthRecoveredOnConsumption() > 0)
                return true;
        }
        return false;
    }

    private Point? FindNearestOreOrMineral(
        MineShaft shaft,
        Point origin,
        out bool isPickup,
        bool preferSafeOrder = true,
        bool strictlyAvoidDanger = false,
        HashSet<Point>? tempSkipped = null)
    {
        isPickup = false;
        Point? best = null;
        int bestScore = int.MaxValue;
        bool bestPickup = false;

        foreach (var kv in shaft.objects.Pairs)
        {
            SObject? obj = kv.Value;
            if (obj == null)
                continue;

            Point tile = kv.Key.ToPoint();
            if (_blacklistedTiles.Contains(tile))
                continue;
            if (tempSkipped != null && tempSkipped.Contains(tile))
                continue;

            bool pickup = obj.IsSpawnedObject && !obj.IsBreakableStone();
            bool match = MatchesMineTarget(obj, pickup);
            if (!match)
                continue;

            int danger = (preferSafeOrder || strictlyAvoidDanger)
                ? MinePredictorHelper.ComputeTileMonsterDanger(shaft, tile, out _)
                : 0;

            if (strictlyAvoidDanger && danger >= 90)
                continue;

            int dist = Math.Abs(tile.X - origin.X) + Math.Abs(tile.Y - origin.Y);
            // Safe monster-free ores are harvested first; guarded ores remain eligible when HP is healthy!
            int score = dist * 4 + (preferSafeOrder ? danger : 0) - (pickup ? 4 : 0);
            if (score < bestScore)
            {
                bestScore = score;
                best = tile;
                bestPickup = pickup;
            }
        }

        isPickup = bestPickup;
        return best;
    }

    /// <summary>
    /// Chooses the fastest, lowest-stamina rock to break when uncovering a downward ladder:
    /// prefers nearby fragile single-hit rocks with walkable adjacent tiles and low monster threat!
    /// </summary>
    private Point? FindBestRockForLadder(
        MineShaft shaft,
        Point origin,
        bool preferSafeFromMonsters = false,
        HashSet<Point>? tempSkipped = null)
    {
        Point? best = null;
        int bestScore = int.MaxValue;
        Point[] dirs = { new(0, -1), new(1, 0), new(0, 1), new(-1, 0) };

        foreach (var kv in shaft.objects.Pairs)
        {
            SObject? obj = kv.Value;
            if (obj == null || !obj.IsBreakableStone())
                continue;

            Point tile = kv.Key.ToPoint();
            if (_blacklistedTiles.Contains(tile))
                continue;
            if (tempSkipped != null && tempSkipped.Contains(tile))
                continue;

            int dist = Math.Abs(tile.X - origin.X) + Math.Abs(tile.Y - origin.Y);
            int hpPenalty = Math.Min(12, Math.Max(0, obj.MinutesUntilReady)) * 2;
            int openAdj = 0;
            foreach (Point d in dirs)
            {
                if (TilePathfinder.IsTileWalkable(shaft, new Point(tile.X + d.X, tile.Y + d.Y), null))
                    openAdj++;
            }

            // Strongly prefer rocks we can immediately walk right up to without extra detours (and away from monsters)!
            int accessPenalty = openAdj == 0 ? 18 : 0;
            int dangerPenalty = preferSafeFromMonsters
                ? MinePredictorHelper.ComputeTileMonsterDanger(shaft, tile, out _) / 2
                : 0;
            int score = dist * 3 + hpPenalty + accessPenalty + dangerPenalty;

            if (score < bestScore)
            {
                bestScore = score;
                best = tile;
            }
        }

        return best;
    }

    private Point? FindDownwardLadder(MineShaft shaft, Point origin, bool preferSafeFromMonsters = false)
    {
        var buildingsLayer = shaft.Map?.GetLayer("Buildings");
        if (buildingsLayer == null)
            return null;

        var exitSet = new HashSet<Point>(LocationGraph.FindMineShaftExitTiles(shaft));
        Point? best = null;
        int bestScore = int.MaxValue;

        for (int x = 0; x < buildingsLayer.LayerWidth; x++)
        {
            for (int y = 0; y < buildingsLayer.LayerHeight; y++)
            {
                var tile = buildingsLayer.Tiles[x, y];
                if (tile == null)
                    continue;

                // Strictly distinguish: 115 = UP exit ladder, 112 = floor elevator; 173 = DOWN ladder, 174 = DOWN shaft/hole!
                if (tile.TileIndex is 115 or 112)
                    continue;

                Point p = new(x, y);
                if (exitSet.Contains(p))
                    continue;

                bool isDownLadder = tile.TileIndex is 173 or 174;
                if (!isDownLadder && tile.Properties.TryGetValue("Action", out var prop))
                {
                    string act = prop.ToString().Trim();
                    if (act.StartsWith("MineLadder", StringComparison.OrdinalIgnoreCase))
                        isDownLadder = true;
                }

                if (isDownLadder)
                {
                    int dist = Math.Abs(x - origin.X) + Math.Abs(y - origin.Y);
                    int danger = preferSafeFromMonsters
                        ? MinePredictorHelper.ComputeTileMonsterDanger(shaft, p, out _) / 3
                        : 0;
                    int score = dist * 3 + danger;
                    if (score < bestScore)
                    {
                        bestScore = score;
                        best = p;
                    }
                }
            }
        }

        return best;
    }

    private static bool IsDownwardLadder(MineShaft shaft, Point tile)
    {
        var layer = shaft.Map?.GetLayer("Buildings");
        if (layer == null || tile.X < 0 || tile.Y < 0 || tile.X >= layer.LayerWidth || tile.Y >= layer.LayerHeight)
            return false;
        var t = layer.Tiles[tile.X, tile.Y];
        if (t == null || t.TileIndex is 115 or 112)
            return false;
        if (t.TileIndex is 173 or 174)
            return true;
        return t.Properties.TryGetValue("Action", out var prop) && prop.ToString().Trim().StartsWith("MineLadder", StringComparison.OrdinalIgnoreCase);
    }

    private Point? FindNearestBreakableCrate(
        MineShaft shaft,
        Point origin,
        bool preferSafeOrder = true,
        bool strictlyAvoidDanger = false,
        HashSet<Point>? tempSkipped = null)
    {
        Point? best = null;
        int bestScore = int.MaxValue;

        foreach (var kv in shaft.objects.Pairs)
        {
            if (kv.Value is not BreakableContainer)
                continue;

            Point tile = kv.Key.ToPoint();
            if (_blacklistedTiles.Contains(tile))
                continue;
            if (tempSkipped != null && tempSkipped.Contains(tile))
                continue;

            int danger = (preferSafeOrder || strictlyAvoidDanger)
                ? MinePredictorHelper.ComputeTileMonsterDanger(shaft, tile, out _)
                : 0;
            if (strictlyAvoidDanger && danger >= 90)
                continue;

            int dist = Math.Abs(tile.X - origin.X) + Math.Abs(tile.Y - origin.Y);
            int score = dist * 4 + (preferSafeOrder ? danger : 0);
            if (score < bestScore)
            {
                bestScore = score;
                best = tile;
            }
        }

        return best;
    }

    private static bool IsBreakableCrateAt(MineShaft shaft, Point tile)
    {
        return shaft.objects.TryGetValue(new Vector2(tile.X, tile.Y), out SObject? obj) && obj is BreakableContainer;
    }

    private static bool IsValidMineNode(MineShaft shaft, Point tile)
    {
        return shaft.objects.TryGetValue(new Vector2(tile.X, tile.Y), out SObject? obj) && obj != null;
    }

    private bool MatchesMineTarget(SObject obj, bool isPickup)
    {
        string id = obj.ItemId;

        // Always collect bonus gems / geodes / mystic stones & ground minerals on the floor alongside target ore!
        bool isBonusGemOrMineral = isPickup || id is "2" or "4" or "6" or "8" or "10" or "12" or "14" or "44" or "46" or "75" or "76" or "77" or "819" or "95";

        if (TargetOre is "copper" or "铜" or "铜矿")
            return id is "751" or "849" || isBonusGemOrMineral;
        if (TargetOre is "iron" or "铁" or "铁矿")
            return id is "290" or "850" || isBonusGemOrMineral;
        if (TargetOre is "gold" or "金" or "金矿")
            return id is "764" || isBonusGemOrMineral;
        if (TargetOre is "iridium" or "铱" or "铱矿")
            return id is "765" || isBonusGemOrMineral;
        if (TargetOre is "quartz" or "石英")
            return (isPickup && (id is "80" or "82" or "84" or "86" || obj.DisplayName.Contains("石英") || obj.Name.Contains("Quartz", StringComparison.OrdinalIgnoreCase))) || isBonusGemOrMineral;
        if (TargetOre is "stone" or "石头")
            return obj.IsBreakableStone();

        if (isPickup)
            return true;

        return id is "751" or "849" or "290" or "850" or "764" or "765" || isBonusGemOrMineral;
    }

    private bool CanAcceptMineLoot()
    {
        if (InventoryHelper.HasFreeSlot())
            return true;

        if (Game1.currentLocation is MineShaft shaft && FindNearestRewardChest(shaft, Game1.player.TilePoint).HasValue)
            return false;

        return TargetOre switch
        {
            "copper" or "铜" or "铜矿" => InventoryHelper.CanAcceptItemId("378"),
            "iron" or "铁" or "铁矿" => InventoryHelper.CanAcceptItemId("380"),
            "gold" or "金" or "金矿" => InventoryHelper.CanAcceptItemId("384"),
            "iridium" or "铱" or "铱矿" => InventoryHelper.CanAcceptItemId("386"),
            "coal" or "煤" or "煤炭" => InventoryHelper.CanAcceptItemId("382"),
            "stone" or "石头" => InventoryHelper.CanAcceptItemId("390"),
            "quartz" or "石英" => InventoryHelper.CanAcceptAnyItemId(0, "80", "82", "84", "86"),
            _ => InventoryHelper.CanAcceptAnyItemId(0, "378", "380", "384", "386", "382", "390")
        };
    }

    private int CountTargetOreInInventory()
    {
        if (Game1.player == null)
            return 0;

        int sum = 0;
        foreach (Item? item in Game1.player.Items)
        {
            if (item == null)
                continue;

            bool match = TargetOre switch
            {
                "copper" or "铜" or "铜矿" => item.ItemId == "378",
                "iron" or "铁" or "铁矿" => item.ItemId == "380",
                "gold" or "金" or "金矿" => item.ItemId == "384",
                "iridium" or "铱" or "铱矿" => item.ItemId == "386",
                "coal" or "煤" or "煤炭" => item.ItemId == "382",
                "quartz" or "石英" => item.ItemId is "80" or "82" or "84" or "86",
                "stone" or "石头" => item.ItemId == "390",
                _ => item.ItemId is "378" or "380" or "384" or "386" or "382" or "390" or "80" or "82" or "84" or "86"
            };

            if (match)
                sum += item.Stack;
        }

        return sum;
    }

    private static bool HasAnyEdibleStaminaFood()
    {
        if (Game1.player == null) return false;
        foreach (Item? it in Game1.player.Items)
        {
            if (it is SObject o && RestockFoodSkill.IsAllowedConsumptionFood(o) && o.staminaRecoveredOnConsumption() > 0)
                return true;
        }
        return false;
    }

    internal static Point? FindMineElevatorTile(GameLocation loc)
    {
        var layer = loc.Map?.GetLayer("Buildings");
        if (layer == null) return null;

        for (int x = 0; x < layer.LayerWidth; x++)
        {
            for (int y = 0; y < layer.LayerHeight; y++)
            {
                var tile = layer.Tiles[x, y];
                if (tile != null && tile.Properties.TryGetValue("Action", out var prop))
                {
                    string act = prop.ToString().Trim();
                    if (act.StartsWith("MineElevator", StringComparison.OrdinalIgnoreCase))
                        return new Point(x, y);
                }
            }
        }
        return null;
    }

    internal static Point? FindMineLadderTile(GameLocation loc)
    {
        var layer = loc.Map?.GetLayer("Buildings");
        if (layer == null) return null;

        for (int x = 0; x < layer.LayerWidth; x++)
        {
            for (int y = 0; y < layer.LayerHeight; y++)
            {
                var tile = layer.Tiles[x, y];
                if (tile == null) continue;

                if (tile.Properties.TryGetValue("Action", out var prop))
                {
                    string act = prop.ToString().Trim();
                    if (act.Contains("Minecart", StringComparison.OrdinalIgnoreCase))
                        continue;

                    string firstToken = act.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? string.Empty;
                    if (firstToken.Equals("Mine", StringComparison.OrdinalIgnoreCase) ||
                        firstToken.Equals("EnterMine", StringComparison.OrdinalIgnoreCase))
                    {
                        return new Point(x, y);
                    }
                }
            }
        }

        for (int x = 0; x < layer.LayerWidth; x++)
        {
            for (int y = 0; y < layer.LayerHeight; y++)
            {
                var tile = layer.Tiles[x, y];
                if (tile != null && tile.TileIndex == 173)
                    return new Point(x, y);
            }
        }

        return null;
    }

    private static int FindPickaxeSlot() => InventoryHelper.FindBestPickaxeSlot();
}
