using DeepSeekWorker.Core;
using DeepSeekWorker.Movement;
using Microsoft.Xna.Framework;
using StardewModdingAPI;
using StardewValley;
using StardewValley.Locations;
using StardewValley.Menus;
using StardewValley.Monsters;
using StardewValley.Tools;

namespace DeepSeekWorker.Skills;

/// <summary>
/// Dedicated Bodyguard / Player Protection Skill:
/// - Accompanies a specific player (host or friend) across maps AND follows them up/down Mine floors
///   (via Mine Elevator and Mine Ladders)!
/// - Designed specifically for monster-heavy environments (Mines, Skull Cavern, Volcano, Wilderness Farm, etc.):
///   1. Equips best weapon proactively whenever entering monster zones (auto-retrieves own weapon if missing).
///   2. Actively scans a wide guard radius (8.5 tiles around the protected player + 6 tiles around self),
///      prioritizing threats closest to the protected player, flying chasers, and ranged casters.
///   3. Actively intercepts BETWEEN the monster and the protected player, pursuing and slaying threats
///      using MonsterCatalog's full 28-species combat tactics (walk-A kiting, pickaxe vs Rock Crabs,
///      dodging exploding HotHeads / Dino fire / Armored Bugs, early intercept on Bats/Ghosts/Serpents)!
///   4. When safe, stays smoothly 1.6-2.5 tiles beside the protected player without blocking their path.
/// </summary>
public sealed class ProtectPlayerSkill : IBotTask
{
    private const float GuardRadiusAroundPlayerTiles = 8.5f;
    private const float GuardRadiusAroundSelfTiles = 6.0f;
    private const float FollowStartDistanceTiles = 2.7f;
    private const float FollowStopDistanceTiles = 1.8f;
    private const int AttackCooldownTicks = 16;
    private const float PointBlankEmergencyKnockbackTiles = 1.65f;

    private static readonly Vector2[] KiteDirs =
    {
        new(0, -1),
        new(1, -1),
        new(1, 0),
        new(1, 1),
        new(0, 1),
        new(-1, 1),
        new(-1, 0),
        new(-1, -1)
    };

    private readonly long _targetPlayerId;
    private readonly string _targetPlayerName;
    private readonly Dictionary<Point, DateTime> _tempSkippedObstacles = new();

    private TravelToLocationTask? _travel;
    private Monster? _currentTargetMonster;
    private Point _lastFollowTile;
    private Point? _mineTransitTile;
    private bool _pathStarted;
    private bool _climbingUpMineLadder;
    private bool _breakingObstacle;
    private Point _breakingObstacleTile;
    private int _breakingObstacleSwings;
    private int _breakingObstacleLastHp = int.MinValue;
    private int _attackCooldown;
    private int _kiteRetreatTicks;
    private int _lastKiteDirIndex = -1;
    private int _actionCooldown;
    private int _repathTicks;
    private int _emoteTicks;
    private int _killsWhileGuarding;
    private int _unreachableWarnCooldown;
    private bool _weaponAcquireAttempted;
    private int _desiredMineElevatorFloor = 1;

    public string Name => "ProtectPlayer";
    public string Summary => _killsWhileGuarding > 0
        ? $"贴身保护 {_targetPlayerName}（已护卫击杀 {_killsWhileGuarding} 只怪）"
        : $"贴身保护 {_targetPlayerName} 并主动击杀怪物";

    public ProtectPlayerSkill(long targetPlayerId, string targetPlayerName)
    {
        _targetPlayerId = targetPlayerId;
        _targetPlayerName = string.IsNullOrWhiteSpace(targetPlayerName) ? "玩家" : targetPlayerName.Trim();
    }

    public TaskTickResult Tick(BotContext ctx)
    {
        if (Game1.player == null || Game1.currentLocation == null || Game1.isWarping || Game1.globalFade || Game1.eventUp)
            return TaskTickResult.Running();

        if (_attackCooldown > 0) _attackCooldown--;
        if (_kiteRetreatTicks > 0) _kiteRetreatTicks--;
        if (_actionCooldown > 0) _actionCooldown--;
        if (_unreachableWarnCooldown > 0) _unreachableWarnCooldown--;

        // Handle Mine Elevator menu when following the protected player to their mine floor
        if (Game1.activeClickableMenu is MineElevatorMenu elevMenu)
        {
            HandleFollowElevatorMenu(elevMenu, ctx);
            return TaskTickResult.Running();
        }

        // Handle "Leave the mine?" dialogue when climbing UP the entrance ladder to follow the player
        if (Game1.activeClickableMenu is DialogueBox db && db.isQuestion)
        {
            if (_climbingUpMineLadder && _actionCooldown == 0 && TravelToLocationTask.TryClickFirstDialogueOption(db))
            {
                _actionCooldown = 35;
                _mineTransitTile = null;
                _pathStarted = false;
            }
            return TaskTickResult.Running();
        }

        if (Game1.activeClickableMenu != null)
            return TaskTickResult.Running();

        // CRITICAL FIX: Wait for any in-flight sword/pickaxe swing + recovery buffer to complete cleanly
        // BEFORE switching tool slots, moving, or breaking obstacles (eliminates mid-swing pickaxe freeze/twitching!).
        if (ctx.Player.IsActionBusy)
        {
            ctx.Player.StopMovement();
            return TaskTickResult.Running();
        }

        // Complete or cleanly exit an obstacle-breaking step once the pickaxe swing finishes!
        if (_breakingObstacle)
        {
            _breakingObstacle = false;
            int restoreWeapon = FindBestMeleeWeaponSlot();
            if (restoreWeapon >= 0)
                ctx.Player.SelectToolSlot(restoreWeapon);
        }

        // Ensure we have a real weapon (auto-retrieve from our personal tool chest or get Rusty Sword once)
        if (!_weaponAcquireAttempted && FindBestMeleeWeaponSlot() < 0)
        {
            _weaponAcquireAttempted = true;
            if (ctx.Memory.HasRecordedStoredTool("weapon"))
            {
                ctx.Notify($"保护 {_targetPlayerName} 前我先去工具箱拿回我的武器！", false);
                ctx.Tasks.PushInterrupt(new AcquireToolSkill("weapon"), ctx);
                return TaskTickResult.Running();
            }
        }

        // Resolve live protected farmer
        Farmer? protectedFarmer = FindProtectedFarmer();
        if (protectedFarmer == null || protectedFarmer.currentLocation == null)
        {
            ctx.Player.StopMovement();
            return TaskTickResult.Failed($"找不到需要保护的玩家 {_targetPlayerName}（可能已离线）");
        }

        if (protectedFarmer.UniqueMultiplayerID == Game1.player.UniqueMultiplayerID)
        {
            ctx.Player.StopMovement();
            return TaskTickResult.Completed("目标是我自己，护卫待命中");
        }

        // Check if protected player is in a different map / mine floor -> follow across maps & mine floors!
        string myLocName = Game1.currentLocation.NameOrUniqueName;
        string targetLocName = protectedFarmer.currentLocation.NameOrUniqueName;
        if (!string.Equals(myLocName, targetLocName, StringComparison.OrdinalIgnoreCase))
        {
            _currentTargetMonster = null;
            return TickFollowAcrossLocations(ctx, protectedFarmer);
        }

        // === SAME LOCATION AS PROTECTED PLAYER! ===
        _travel = null;
        _mineTransitTile = null;
        _climbingUpMineLadder = false;

        // Track if our previously locked monster just died!
        if (_currentTargetMonster != null &&
            (_currentTargetMonster.Health <= 0 || !Game1.currentLocation.characters.Contains(_currentTargetMonster)))
        {
            _killsWhileGuarding++;
            _currentTargetMonster = null;
        }

        // 1. Scan for threats around the protected player (wide guard radius!) and self
        List<Monster> threats = ScanThreatsForBodyguard(Game1.currentLocation, protectedFarmer, Game1.player);

        if (threats.Count > 0)
        {
            _emoteTicks = 0;
            Monster primary = ChooseHighestPriorityThreat(threats, protectedFarmer, Game1.player);
            _currentTargetMonster = primary;
            TickProactiveInterceptAndKill(ctx, Game1.currentLocation, protectedFarmer, primary, threats);
            return TaskTickResult.Running();
        }

        // 2. No active monster threats -> stay ready with best weapon in monster zones & accompany player smoothly!
        _currentTargetMonster = null;
        if (IsDangerousMonsterZone(Game1.currentLocation))
        {
            int weaponSlot = FindBestMeleeWeaponSlot();
            if (weaponSlot >= 0 && Game1.player.CurrentToolIndex != weaponSlot && !Game1.player.UsingTool)
                ctx.Player.SelectToolSlot(weaponSlot);
        }

        TickAccompanyPlayer(ctx, Game1.currentLocation, protectedFarmer);
        return TaskTickResult.Running();
    }

    public void OnSuspend(BotContext ctx)
    {
        _pathStarted = false;
        _travel?.OnSuspend(ctx);
        ctx.Pathfinder.Clear(ctx.Player);
    }

    /// <summary>
    /// Actively intercepts between the threat monster and the protected player, chasing down threats
    /// and executing full 28-species MonsterCatalog tactics (walk-A kiting, pickaxe vs Rock Crabs,
    /// explosion/fire dodging, flying intercept) so monsters NEVER reach the protected player!
    /// </summary>
    private void TickProactiveInterceptAndKill(
        BotContext ctx,
        GameLocation loc,
        Farmer protectedFarmer,
        Monster target,
        List<Monster> allThreats)
    {
        Farmer me = Game1.player;
        Vector2 myCenter = me.getStandingPosition();
        Vector2 monsterCenter = target.getStandingPosition();
        Vector2 playerCenter = protectedFarmer.getStandingPosition();

        float distToTargetTiles = Vector2.Distance(myCenter, monsterCenter) / Game1.tileSize;
        LiveMonsterTactic tactic = MonsterCatalog.AnalyzeLiveTactic(target);

        // Compute repulsion vector away from all close monsters
        Vector2 repelSum = Vector2.Zero;
        foreach (Monster m in allThreats)
        {
            Vector2 away = myCenter - m.getStandingPosition();
            float dPx = away.Length();
            if (dPx > 1f && dPx < Game1.tileSize * 4.5f)
            {
                float dTiles = dPx / Game1.tileSize;
                repelSum += Vector2.Normalize(away) * (1f / Math.Max(0.35f, dTiles * dTiles));
            }
        }

        // 1. Invincible / exploding / actively firing monsters -> dodge cleanly!
        if (tactic.SkipAttacking)
        {
            if (distToTargetTiles < tactic.SafeSpacingTiles)
            {
                TryApplyGuardKiteStep(ctx, loc, myCenter, repelSum, playerCenter, allThreats);
                return;
            }
            ctx.Player.StopMovement();
            return;
        }

        // 2. Equip Pickaxe for shelled Rock Crabs, else strongest melee weapon!
        int weaponSlot = tactic.NeedPickaxe ? FindPickaxeSlot() : FindBestMeleeWeaponSlot();
        if (weaponSlot < 0)
            weaponSlot = InventoryHelper.FindBestWeaponSlot(allowScytheFallback: true, allowPickaxeFallback: true);
        if (ctx.Player.IsActionBusy)
        {
            ctx.Player.StopMovement();
            return;
        }
        if (weaponSlot >= 0 && me.CurrentToolIndex != weaponSlot)
        {
            if (!ctx.Player.SelectToolSlot(weaponSlot))
                return;
        }

        // 3. Slime winding up lunge jump just outside strike range -> sidestep!
        bool slimeLunging = target is GreenSlime sl && (sl.readyToJump > 0 || sl.wagTimer > 0);
        if (slimeLunging && distToTargetTiles > tactic.StrikeReachTiles && distToTargetTiles < 3.2f)
        {
            TryApplyGuardKiteStep(ctx, loc, myCenter, repelSum, playerCenter, allThreats);
            return;
        }

        // 4. STRIKE (A) pre-emptively when in reach, OR instantly snap-turn knockback if a monster closes to point-blank <= 1.65 tiles!
        bool pointBlank = distToTargetTiles <= PointBlankEmergencyKnockbackTiles;
        if (distToTargetTiles <= tactic.StrikeReachTiles && _attackCooldown == 0 && (_kiteRetreatTicks == 0 || pointBlank))
        {
            ctx.Pathfinder.Clear(ctx.Player);
            ctx.Player.StopMovement();
            FaceTowardPixel(ctx, myCenter, monsterCenter);
            if (ctx.Player.UseToolTowards(target.TilePoint))
            {
                _attackCooldown = AttackCooldownTicks;
                _kiteRetreatTicks = pointBlank ? Math.Max(tactic.RetreatTicks, 14) : tactic.RetreatTicks;
            }
            return;
        }

        // 5. KITE / SPACE (Walk) right after swinging or if monster gets too close!
        if (distToTargetTiles < tactic.SafeSpacingTiles || _kiteRetreatTicks > 0)
        {
            ctx.Pathfinder.Clear(ctx.Player);
            if (!TryApplyGuardKiteStep(ctx, loc, myCenter, repelSum, playerCenter, allThreats))
            {
                ctx.Player.StopMovement();
                FaceTowardPixel(ctx, myCenter, monsterCenter);
            }
            return;
        }

        // 6. PROACTIVE PURSUIT & INTERCEPT (including safely breaking rocks trapping the monster in the Mines!)
        // Only switch to Pickaxe when NO threat is in point-blank range, our weapon swing is 100% finished,
        // and the obstacle isn't temporarily skipped after failing to take damage!
        if (distToTargetTiles > 1.85f && distToTargetTiles <= 3.2f && _actionCooldown == 0 && _attackCooldown == 0 &&
            TilePathfinder.FindBlockingBreakableTileBetween(loc, me.TilePoint, target.TilePoint, out Point rockTile, out int breakSlot))
        {
            bool rockSkipped = _tempSkippedObstacles.TryGetValue(rockTile, out DateTime skipUntil) && skipUntil > DateTime.UtcNow;
            if (!rockSkipped && loc.objects.TryGetValue(new Vector2(rockTile.X, rockTile.Y), out StardewValley.Object? rockObj) && rockObj != null)
            {
                if (_breakingObstacleTile == rockTile)
                {
                    if (rockObj.MinutesUntilReady == _breakingObstacleLastHp)
                    {
                        _breakingObstacleSwings++;
                        if (_breakingObstacleSwings >= 3)
                        {
                            _tempSkippedObstacles[rockTile] = DateTime.UtcNow.AddSeconds(10.0);
                            _breakingObstacleSwings = 0;
                            _breakingObstacleLastHp = int.MinValue;
                            rockSkipped = true;
                        }
                    }
                    else
                    {
                        _breakingObstacleLastHp = rockObj.MinutesUntilReady;
                        _breakingObstacleSwings = 0;
                    }
                }
                else
                {
                    _breakingObstacleTile = rockTile;
                    _breakingObstacleLastHp = rockObj.MinutesUntilReady;
                    _breakingObstacleSwings = 0;
                }

                if (!rockSkipped)
                {
                    ctx.Pathfinder.Clear(ctx.Player);
                    ctx.Player.StopMovement();
                    if (ctx.Player.SelectToolSlot(breakSlot) && ctx.Player.UseToolTowards(rockTile))
                    {
                        _breakingObstacle = true;
                        _actionCooldown = 22;
                        _pathStarted = false;
                        return;
                    }
                }
            }
        }

        // Calculate intercept point slightly on the protected-player side of the monster so we shield the player!
        Vector2 toPlayer = playerCenter - monsterCenter;
        Vector2 interceptWorld = monsterCenter;
        if (toPlayer.Length() > Game1.tileSize * 1.4f)
            interceptWorld = monsterCenter + Vector2.Normalize(toPlayer) * (Game1.tileSize * 1.0f);

        Point interceptTile = new((int)(interceptWorld.X / Game1.tileSize), (int)(interceptWorld.Y / Game1.tileSize));
        if (!TilePathfinder.IsTileWalkable(loc, interceptTile, null))
            interceptTile = target.TilePoint;

        // Close range (<= 3.6 tiles) with clear line -> responsive direct steering feels super snappy against moving monsters!
        if (distToTargetTiles <= 3.6f && TrySteerDirectlyToward(ctx, loc, myCenter, interceptWorld))
        {
            _pathStarted = false;
            return;
        }

        // Medium/longer range -> A* pursuit with fast re-tracking
        _repathTicks++;
        if (!_pathStarted || _repathTicks >= 20)
        {
            _repathTicks = 0;
            _pathStarted = true;
            if (!ctx.Pathfinder.StartPath(loc, interceptTile, adjacentOnly: true))
            {
                if (!ctx.Pathfinder.StartPath(loc, target.TilePoint, adjacentOnly: true))
                {
                    _pathStarted = false;
                    // Fallback direct steer toward monster (e.g. flying Bat hovering over rocks/void)
                    TrySteerDirectlyToward(ctx, loc, myCenter, monsterCenter);
                    return;
                }
            }
        }

        if (ctx.Pathfinder.TickFollow(ctx.Player) == PathFollowStatus.StuckOrUnreachable)
        {
            _pathStarted = false;
            TrySteerDirectlyToward(ctx, loc, myCenter, monsterCenter);
        }
    }

    private void TickAccompanyPlayer(BotContext ctx, GameLocation loc, Farmer protectedFarmer)
    {
        Vector2 myPos = Game1.player.getStandingPosition();
        Vector2 targetPos = protectedFarmer.getStandingPosition();
        float distTiles = Vector2.Distance(myPos, targetPos) / Game1.tileSize;

        if (distTiles <= FollowStopDistanceTiles)
        {
            ctx.Pathfinder.Clear(ctx.Player);
            ctx.Player.StopMovement();
            _pathStarted = false;

            // Face the same direction the protected player faces (watching ahead for monsters!)
            ctx.Player.FaceDirection(protectedFarmer.FacingDirection);

            // Friendly periodic heart/happy emote while accompanying safely
            _emoteTicks++;
            if (_emoteTicks >= 3600) // ~60s
            {
                _emoteTicks = 0;
                ctx.Player.TrySendEmote("heart", minCooldownSeconds: 10.0);
            }
            return;
        }

        if (distTiles < FollowStartDistanceTiles && !_pathStarted)
        {
            ctx.Player.StopMovement();
            return;
        }

        // Pick a nearby escort tile ~1-2 tiles behind/beside the player so we don't block what they're swinging at!
        Point escortTile = PickEscortTileNearPlayer(loc, protectedFarmer);
        _repathTicks++;

        if (!_pathStarted || (_repathTicks >= 30 && Math.Abs(escortTile.X - _lastFollowTile.X) + Math.Abs(escortTile.Y - _lastFollowTile.Y) >= 2))
        {
            _repathTicks = 0;
            _lastFollowTile = escortTile;
            _pathStarted = true;
            if (!ctx.Pathfinder.StartPath(loc, escortTile, adjacentOnly: false) &&
                !ctx.Pathfinder.StartPath(loc, protectedFarmer.TilePoint, adjacentOnly: true))
            {
                _pathStarted = false;
                TrySteerDirectlyToward(ctx, loc, myPos, targetPos);
                return;
            }
        }

        PathFollowStatus move = ctx.Pathfinder.TickFollow(ctx.Player);
        if (move == PathFollowStatus.Arrived || move == PathFollowStatus.StuckOrUnreachable)
        {
            _pathStarted = false;
        }
    }

    private TaskTickResult TickFollowAcrossLocations(BotContext ctx, Farmer protectedFarmer)
    {
        GameLocation myLoc = Game1.currentLocation;
        GameLocation targetLoc = protectedFarmer.currentLocation;

        // Special smart handling when protected player is INSIDE a MineShaft floor!
        if (targetLoc is MineShaft targetShaft)
        {
            int targetFloor = targetShaft.mineLevel;

            // Skull Cavern (mineLevel >= 121) requires Desert bus -> travel to SkullCave entrance if possible
            if (targetFloor >= 121)
            {
                if (!string.Equals(myLoc.NameOrUniqueName, "SkullCave", StringComparison.OrdinalIgnoreCase))
                {
                    return TravelOrWait(ctx, "SkullCave", $"正赶往沙漠骷髅洞穴追随 {_targetPlayerName}（{targetFloor}层）");
                }
                return TaskTickResult.Running();
            }

            // Case A: We are ALSO inside a MineShaft!
            if (myLoc is MineShaft myShaft)
            {
                if (myShaft.mineLevel > targetFloor || (targetFloor - myShaft.mineLevel >= 5 && (Math.Min(120, MineSkill.GetUnlockedMineDepth()) / 5) * 5 > myShaft.mineLevel))
                {
                    // Player went UP or jumped ahead via elevator -> climb UP our entrance ladder to Mine lobby to sync!
                    return ClimbUpMineLadder(ctx, myShaft);
                }

                // Player just went DOWN 1-4 floors -> take any downward ladder on this floor (or break stones to uncover one)!
                Point? downLadder = FindDownwardLadder(myShaft, Game1.player.TilePoint);
                if (downLadder.HasValue)
                    return WalkAndInteractMineTile(ctx, myShaft, downLadder.Value, climbingUp: false);

                // No downward ladder yet -> break nearest rock to uncover ladder and catch up!
                Point? rock = FindNearestRock(myShaft, Game1.player.TilePoint);
                if (rock.HasValue)
                    return BreakMineRockToFollow(ctx, myShaft, rock.Value);

                return ClimbUpMineLadder(ctx, myShaft);
            }

        // Case B: We are in Mine lobby ("Mine") -> take Elevator to nearest unlocked floor <= targetFloor, or climb ladder to floor 1!
            if (string.Equals(myLoc.NameOrUniqueName, "Mine", StringComparison.OrdinalIgnoreCase))
            {
                _travel = null;
                int unlockedDepth = MineSkill.GetUnlockedMineDepth();
                int deepestElev = Math.Min(115, (Math.Min(120, unlockedDepth) / 5) * 5);
                int desiredElev = Math.Min(deepestElev, (targetFloor / 5) * 5);
                _desiredMineElevatorFloor = desiredElev >= 5 ? desiredElev : 1;

                Point interactTile = _desiredMineElevatorFloor >= 5
                    ? MineSkill.FindMineElevatorTile(myLoc) ?? new Point(17, 3)
                    : MineSkill.FindMineLadderTile(myLoc) ?? new Point(18, 13);

                return WalkAndInteractMineTile(ctx, myLoc, interactTile, climbingUp: false);
            }

            // Case C: Outside Mine -> travel to Mine lobby first!
            return TravelOrWait(ctx, "Mine", $"正赶往矿洞陪 {_targetPlayerName} 下矿（TA 在 {targetFloor} 层）");
        }

        // Protected player is NOT in a MineShaft, but we are currently inside one -> climb UP to Mine lobby first!
        if (myLoc is MineShaft currentShaft)
            return ClimbUpMineLadder(ctx, currentShaft);

        // Normal cross-map follow via LocationGraph BFS!
        string destName = targetLoc.NameOrUniqueName;
        return TravelOrWait(ctx, destName, $"正跟去 {LocationGraph.FormatDisplayName(destName)} 保护 {_targetPlayerName}");
    }

    private TaskTickResult TravelOrWait(BotContext ctx, string destMap, string statusHint)
    {
        if (_travel == null || !string.Equals(_travel.Summary, $"前往{LocationGraph.FormatDisplayName(destMap)}", StringComparison.Ordinal))
        {
            _travel = new TravelToLocationTask(destMap);
            ctx.Monitor.Log($"[ProtectPlayer] {statusHint}", LogLevel.Info);
        }

        TaskTickResult nav = _travel.Tick(ctx);
        if (nav.State == TaskTickState.Failed)
        {
            // Target might be in an area temporarily unreachable (e.g. locked room / island) -> stay patient instead of cancelling protection!
            _travel = null;
            ctx.Player.StopMovement();
            if (_unreachableWarnCooldown == 0)
            {
                _unreachableWarnCooldown = 600; // 10s
                ctx.Notify($"暂时进不去 {_targetPlayerName} 所在的 {LocationGraph.FormatDisplayName(destMap)}（{nav.Message}），我在附近等你出来立刻继续护卫！", false);
            }
        }
        return TaskTickResult.Running();
    }

    private TaskTickResult ClimbUpMineLadder(BotContext ctx, MineShaft shaft)
    {
        _climbingUpMineLadder = true;
        Point upLadder = MineSkill.GetEntranceLadderUpTile(shaft);
        Point beneath = shaft.tileBeneathLadder.ToPoint();

        if (Game1.player.TilePoint == beneath || TilePathfinder.IsAdjacent(Game1.player.TilePoint, upLadder))
        {
            ctx.Pathfinder.Clear(ctx.Player);
            if (_actionCooldown == 0)
            {
                ctx.Player.TryInteractTile(upLadder);
                _actionCooldown = 28;
            }
            return TaskTickResult.Running();
        }

        if (!_pathStarted || _mineTransitTile != beneath)
        {
            _mineTransitTile = beneath;
            _pathStarted = true;
            if (!ctx.Pathfinder.StartPath(shaft, beneath, adjacentOnly: false))
                ctx.Pathfinder.StartPath(shaft, upLadder, adjacentOnly: true);
        }

        if (ctx.Pathfinder.TickFollow(ctx.Player) == PathFollowStatus.StuckOrUnreachable)
            _pathStarted = false;

        return TaskTickResult.Running();
    }

    private TaskTickResult WalkAndInteractMineTile(BotContext ctx, GameLocation loc, Point tile, bool climbingUp)
    {
        _climbingUpMineLadder = climbingUp;
        if (TilePathfinder.IsAdjacent(Game1.player.TilePoint, tile))
        {
            ctx.Pathfinder.Clear(ctx.Player);
            if (_actionCooldown == 0)
            {
                ctx.Player.TryInteractTile(tile);
                _actionCooldown = 28;
            }
            return TaskTickResult.Running();
        }

        if (!_pathStarted || _mineTransitTile != tile)
        {
            _mineTransitTile = tile;
            _pathStarted = true;
            ctx.Pathfinder.StartPath(loc, tile, adjacentOnly: true);
        }

        if (ctx.Pathfinder.TickFollow(ctx.Player) == PathFollowStatus.StuckOrUnreachable)
            _pathStarted = false;

        return TaskTickResult.Running();
    }

    private TaskTickResult BreakMineRockToFollow(BotContext ctx, MineShaft shaft, Point rock)
    {
        int pickSlot = FindPickaxeSlot();
        if (pickSlot < 0)
            return TaskTickResult.Running();

        if (TilePathfinder.IsAdjacent(Game1.player.TilePoint, rock))
        {
            ctx.Pathfinder.Clear(ctx.Player);
            if (_actionCooldown == 0 && !ctx.Player.IsActionBusy)
            {
                if (ctx.Player.SelectToolSlot(pickSlot) && ctx.Player.UseToolTowards(rock))
                {
                    _breakingObstacle = true;
                    _actionCooldown = 18;
                }
            }
            return TaskTickResult.Running();
        }

        if (!_pathStarted || !ctx.Pathfinder.IsActive || _mineTransitTile != rock)
        {
            _mineTransitTile = rock;
            _pathStarted = true;
            ctx.Pathfinder.StartPath(shaft, rock, adjacentOnly: true);
        }

        if (ctx.Pathfinder.TickFollow(ctx.Player) == PathFollowStatus.StuckOrUnreachable)
            _pathStarted = false;

        return TaskTickResult.Running();
    }

    private void HandleFollowElevatorMenu(MineElevatorMenu menu, BotContext ctx)
    {
        ClickableComponent? bestBtn = null;
        int bestDiff = int.MaxValue;

        foreach (ClickableComponent cc in menu.elevators)
        {
            if (int.TryParse(cc.name, out int floorNum) && floorNum >= 5 && floorNum <= _desiredMineElevatorFloor + 4)
            {
                int diff = Math.Abs(floorNum - _desiredMineElevatorFloor);
                if (diff < bestDiff)
                {
                    bestDiff = diff;
                    bestBtn = cc;
                }
            }
        }

        if (bestBtn != null)
        {
            ctx.Monitor.Log($"[ProtectPlayer] Taking MineElevator to floor {bestBtn.name} to catch up with {_targetPlayerName}.", LogLevel.Info);
            menu.receiveLeftClick(bestBtn.bounds.Center.X, bestBtn.bounds.Center.Y, playSound: false);
            _actionCooldown = 40;
            _pathStarted = false;
            _mineTransitTile = null;
        }
        else
        {
            menu.exitThisMenu(playSound: false);
        }
    }

    private bool TryApplyGuardKiteStep(
        BotContext ctx,
        GameLocation loc,
        Vector2 myCenter,
        Vector2 repelSum,
        Vector2 protectedPlayerCenter,
        List<Monster> threats)
    {
        Vector2 desiredDir = repelSum.LengthSquared() > 0.0001f
            ? Vector2.Normalize(repelSum)
            : new Vector2(0, 1);

        int bestIdx = -1;
        float bestScore = float.MinValue;

        for (int i = 0; i < KiteDirs.Length; i++)
        {
            Vector2 dir = Vector2.Normalize(KiteDirs[i]);
            Vector2 probeNear = myCenter + dir * (Game1.tileSize * 0.85f);
            Vector2 probeFar = myCenter + dir * (Game1.tileSize * 1.45f);

            Point nearTile = new((int)(probeNear.X / Game1.tileSize), (int)(probeNear.Y / Game1.tileSize));
            Point farTile = new((int)(probeFar.X / Game1.tileSize), (int)(probeFar.Y / Game1.tileSize));

            if (!TilePathfinder.IsTileWalkable(loc, nearTile, null))
                continue;

            if (KiteDirs[i].X != 0 && KiteDirs[i].Y != 0)
            {
                Point curTile = Game1.player.TilePoint;
                bool cardX = TilePathfinder.IsTileWalkable(loc, new Point(curTile.X + (int)KiteDirs[i].X, curTile.Y), null);
                bool cardY = TilePathfinder.IsTileWalkable(loc, new Point(curTile.X, curTile.Y + (int)KiteDirs[i].Y), null);
                if (!cardX && !cardY)
                    continue;
            }

            float minMonsterDist = float.MaxValue;
            foreach (Monster m in threats)
            {
                float d = Vector2.Distance(probeNear, m.getStandingPosition()) / Game1.tileSize;
                if (d < minMonsterDist) minMonsterDist = d;
            }

            // Slight preference to avoid backing TOO far away from the protected player (> 5 tiles) so we keep guarding them!
            float distToPlayer = Vector2.Distance(probeNear, protectedPlayerCenter) / Game1.tileSize;
            float tetherScore = distToPlayer <= 4.5f ? 0.4f : -0.35f * (distToPlayer - 4.5f);

            bool farWalkable = TilePathfinder.IsTileWalkable(loc, farTile, null);
            float score = Vector2.Dot(dir, desiredDir) * 2.3f
                + Math.Min(minMonsterDist, 4.5f) * 1.8f
                + (farWalkable ? 1.0f : -0.7f)
                + tetherScore
                + (i == _lastKiteDirIndex ? 0.35f : 0f);

            if (score > bestScore)
            {
                bestScore = score;
                bestIdx = i;
            }
        }

        if (bestIdx < 0)
            return false;

        _lastKiteDirIndex = bestIdx;
        Vector2 chosen = KiteDirs[bestIdx];
        ctx.Player.SetMovement(chosen.Y < 0, chosen.Y > 0, chosen.X < 0, chosen.X > 0);
        return true;
    }

    private static bool TrySteerDirectlyToward(BotContext ctx, GameLocation loc, Vector2 myCenter, Vector2 targetWorld)
    {
        Vector2 delta = targetWorld - myCenter;
        if (delta.Length() < 12f)
            return false;

        Vector2 dir = Vector2.Normalize(delta);
        Vector2 probe = myCenter + dir * (Game1.tileSize * 0.75f);
        Point probeTile = new((int)(probe.X / Game1.tileSize), (int)(probe.Y / Game1.tileSize));
        if (!TilePathfinder.IsTileWalkable(loc, probeTile, null))
            return false;

        ctx.Player.SetMovement(
            up: delta.Y < -14f,
            down: delta.Y > 14f,
            left: delta.X < -14f,
            right: delta.X > 14f);
        return true;
    }

    private static List<Monster> ScanThreatsForBodyguard(GameLocation loc, Farmer protectedFarmer, Farmer me)
    {
        var list = new List<Monster>();
        Vector2 pPos = protectedFarmer.getStandingPosition();
        Vector2 myPos = me.getStandingPosition();
        float pRadiusSq = (GuardRadiusAroundPlayerTiles * Game1.tileSize) * (GuardRadiusAroundPlayerTiles * Game1.tileSize);
        float mRadiusSq = (GuardRadiusAroundSelfTiles * Game1.tileSize) * (GuardRadiusAroundSelfTiles * Game1.tileSize);

        foreach (NPC npc in loc.characters)
        {
            if (npc is not Monster m || m.Health <= 0 || m.IsInvisible || m.DamageToFarmer <= 0)
                continue;

            // Ignore knocked-down mummies & hidden underground Duggies
            if (m is Mummy mummy && mummy.reviveTimer.Value > 0)
                continue;
            if (m is Duggy && !m.isMoving() && m.Sprite.currentFrame == 0)
                continue;

            // Ignore unkillable Armored Bugs & Spikers unless dangerously close to us
            LiveMonsterTactic tactic = MonsterCatalog.AnalyzeLiveTactic(m);
            Vector2 mc = m.getStandingPosition();
            float dMeSq = Vector2.DistanceSquared(mc, myPos);
            float dPlayerSq = Vector2.DistanceSquared(mc, pPos);

            if (tactic.Behavior == MonsterCombatBehavior.AvoidInvincible)
            {
                if (dMeSq <= (2.5f * Game1.tileSize) * (2.5f * Game1.tileSize))
                    list.Add(m);
                continue;
            }

            if (dPlayerSq <= pRadiusSq || dMeSq <= mRadiusSq)
                list.Add(m);
        }

        return list;
    }

    private static Monster ChooseHighestPriorityThreat(List<Monster> threats, Farmer protectedFarmer, Farmer me)
    {
        Vector2 pPos = protectedFarmer.getStandingPosition();
        Vector2 myPos = me.getStandingPosition();

        Monster best = threats[0];
        float bestScore = float.MinValue;

        foreach (Monster m in threats)
        {
            Vector2 mc = m.getStandingPosition();
            float distPlayerTiles = Vector2.Distance(mc, pPos) / Game1.tileSize;
            float distMeTiles = Vector2.Distance(mc, myPos) / Game1.tileSize;
            LiveMonsterTactic tactic = MonsterCatalog.AnalyzeLiveTactic(m);

            // Protect the player above all else: monsters rushing the protected player get massive priority!
            float urgency = (12f - Math.Min(12f, distPlayerTiles)) * 45f;
            if (distPlayerTiles <= 4.0f)
                urgency += 350f;

            // Prioritize flying wall-ignoring chasers & ranged casters (especially Shadow Shaman!)
            float typeBonus = tactic.Behavior switch
            {
                MonsterCombatBehavior.FlyingIntercept => 120f,
                MonsterCombatBehavior.RangedDodgeAndClose => m is ShadowShaman ? 160f : 100f,
                MonsterCombatBehavior.FleeExplosion => 200f,
                _ => 0f
            };

            // Slight bonus for monsters right next to us so we don't ignore a point-blank slime while running past
            float selfBonus = distMeTiles <= 2.3f ? 140f : (8f - Math.Min(8f, distMeTiles)) * 12f;

            float total = urgency + typeBonus + selfBonus;
            if (total > bestScore)
            {
                bestScore = total;
                best = m;
            }
        }

        return best;
    }

    private static Point PickEscortTileNearPlayer(GameLocation loc, Farmer target)
    {
        Point pt = target.TilePoint;
        // Prefer standing slightly behind or to the side of the player's facing direction (non-blocking!)
        Point[] offsets = target.FacingDirection switch
        {
            0 => new Point[] { new(0, 2), new(-1, 1), new(1, 1), new(-2, 0), new(2, 0) },
            1 => new Point[] { new(-2, 0), new(-1, -1), new(-1, 1), new(0, -2), new(0, 2) },
            2 => new Point[] { new(0, -2), new(-1, -1), new(1, -1), new(-2, 0), new(2, 0) },
            _ => new Point[] { new(2, 0), new(1, -1), new(1, 1), new(0, -2), new(0, 2) }
        };

        foreach (Point off in offsets)
        {
            Point cand = new(pt.X + off.X, pt.Y + off.Y);
            if (TilePathfinder.IsTileWalkable(loc, cand, null))
                return cand;
        }

        return pt;
    }

    private static bool IsDangerousMonsterZone(GameLocation loc)
    {
        return loc is MineShaft or VolcanoDungeon
            || loc.NameOrUniqueName.Contains("BugLand", StringComparison.OrdinalIgnoreCase)
            || loc.characters.Any(c => c is Monster m && m.Health > 0);
    }

    private static Point? FindDownwardLadder(MineShaft shaft, Point origin)
    {
        var layer = shaft.Map?.GetLayer("Buildings");
        if (layer == null) return null;

        Point entrance = MineSkill.GetEntranceLadderUpTile(shaft);
        Point? best = null;
        int bestDist = int.MaxValue;

        for (int x = 0; x < layer.LayerWidth; x++)
        {
            for (int y = 0; y < layer.LayerHeight; y++)
            {
                var tile = layer.Tiles[x, y];
                if (tile != null && tile.TileIndex is 173 or 174)
                {
                    Point p = new(x, y);
                    if (p == entrance) continue;
                    int d = Math.Abs(x - origin.X) + Math.Abs(y - origin.Y);
                    if (d < bestDist) { bestDist = d; best = p; }
                }
            }
        }
        return best;
    }

    private static Point? FindNearestRock(MineShaft shaft, Point origin)
    {
        Point? best = null;
        int bestDist = int.MaxValue;
        foreach (var kv in shaft.objects.Pairs)
        {
            if (kv.Value == null || !kv.Value.IsBreakableStone()) continue;
            Point p = kv.Key.ToPoint();
            int d = Math.Abs(p.X - origin.X) + Math.Abs(p.Y - origin.Y);
            if (d < bestDist) { bestDist = d; best = p; }
        }
        return best;
    }

    private Farmer? FindProtectedFarmer()
    {
        long myId = Game1.player?.UniqueMultiplayerID ?? 0;

        // 1. Exact ID match if not self
        if (_targetPlayerId != 0 && _targetPlayerId != myId)
        {
            Farmer? byId = Game1.GetPlayer(_targetPlayerId);
            if (byId != null && byId.isActive())
                return byId;
        }

        // 2. Name match among other online farmers
        if (!string.IsNullOrWhiteSpace(_targetPlayerName) && _targetPlayerName != "玩家")
        {
            foreach (Farmer f in Game1.getOnlineFarmers())
            {
                if (f != null && f.UniqueMultiplayerID != myId &&
                    f.Name.Contains(_targetPlayerName, StringComparison.OrdinalIgnoreCase))
                {
                    return f;
                }
            }
        }

        // 3. Fallback: first other online farmer (or MasterPlayer if we are farmhand)
        foreach (Farmer f in Game1.getOnlineFarmers())
        {
            if (f != null && f.UniqueMultiplayerID != myId)
                return f;
        }

        return Game1.MasterPlayer;
    }

    private static void FaceTowardPixel(BotContext ctx, Vector2 from, Vector2 to)
    {
        float dx = to.X - from.X;
        float dy = to.Y - from.Y;
        if (Math.Abs(dx) > Math.Abs(dy))
            ctx.Player.FaceDirection(dx >= 0 ? 1 : 3);
        else
            ctx.Player.FaceDirection(dy >= 0 ? 2 : 0);
    }

    private static int FindBestMeleeWeaponSlot() =>
        InventoryHelper.FindBestWeaponSlot(allowScytheFallback: false, allowPickaxeFallback: false);

    private static int FindPickaxeSlot() => InventoryHelper.FindBestPickaxeSlot();
}
