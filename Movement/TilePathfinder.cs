using System.Diagnostics;
using DeepSeekWorker.Core;
using DeepSeekWorker.Input;
using Microsoft.Xna.Framework;
using StardewValley;
using StardewValley.Monsters;
using StardewValley.Objects;
using StardewValley.TerrainFeatures;
using StardewValley.Tools;
using xTile.Dimensions;
using Rectangle = Microsoft.Xna.Framework.Rectangle;
using SObject = StardewValley.Object;

namespace DeepSeekWorker.Movement;

public enum PathFollowStatus
{
    Idle,
    Moving,
    Arrived,
    StuckOrUnreachable
}

/// <summary>
/// Intra-map A* tile pathfinder + smooth pixel-center path follower with:
/// - Out-of-bounds warp clamping (handles Stardew border warps like X=-1 or X=LayerWidth)
/// - Multi-candidate goal selection (picks best reachable tile along wide map exits)
/// - Realistic player foot bounding box (32x24)
/// - SMART OBSTACLE-BREAKING FALLBACK:
///   1) If a clean path is blocked by debris (stones/twigs/weeds/trees), plans a weighted
///      obstacle-clearing A* path using tools the player actually carries.
///   2) While walking, if the next waypoint is breakable debris OR the player gets stuck for ~1.2s,
///      automatically equips the right tool (Pickaxe/Axe/Scythe) and breaks the blocking obstacle!
/// </summary>
public sealed class TilePathfinder
{
    private const int TileSize = Game1.tileSize;
    private const int WaypointTolerancePx = 14;
    private const int FinalTolerancePx = 10;
    private const int StrafeCheckTicks = 28;       // ~0.46s stuck -> short perpendicular sidestep to slip past corners/trees!
    private const int StrafeDurationTicks = 12;    // ~0.20s sidestep burst
    private const int BreakStuckCheckTicks = 55;   // ~0.92s stuck -> try breaking blocking debris first!
    private const int StuckTimeoutTicks = 105;     // ~1.75s stuck -> blacklist stuck tile & replan an ALTERNATE route!
    private const float StuckMoveThresholdPx = 8f;
    private const int MaxReplanAttempts = 5;
    private const int DefaultMaxNodes = 8500;
    private const int BreakFallbackMaxNodes = 3200;
    private const double MaxSearchMilliseconds = 14.0;

    private static readonly Point[] CardinalDirs =
    {
        new(0, -1), // Up
        new(1, 0),  // Right
        new(0, 1),  // Down
        new(-1, 0)  // Left
    };

    private readonly HashSet<Point> _tempAvoidTiles = new();
    private List<Point> _path = new();
    private int _waypointIndex;
    private Point _goalTile;
    private bool _adjacentGoal;
    private bool _allowGoalTileBlocked;
    private bool _avoidMonsters;
    private string? _locationKey;
    private Vector2 _stuckAnchorPos;
    private int _stuckTicks;
    private int _strafeTicks;
    private int _strafeSign = 1;
    private int _replanAttempts;
    private int _breakCooldownTicks;
    private bool _active;

    public bool IsActive => _active;
    public Point GoalTile => _goalTile;

    public void Clear(VirtualPlayer? vp = null)
    {
        _path.Clear();
        _tempAvoidTiles.Clear();
        _waypointIndex = 0;
        _active = false;
        _stuckTicks = 0;
        _strafeTicks = 0;
        _replanAttempts = 0;
        _breakCooldownTicks = 0;
        _avoidMonsters = false;
        vp?.StopMovement();
    }

    public static (int Width, int Height) GetMapSize(GameLocation loc)
    {
        if (loc?.Map == null || loc.Map.Layers.Count == 0)
            return (0, 0);

        var back = loc.Map.GetLayer("Back") ?? loc.Map.Layers[0];
        return (back.LayerWidth, back.LayerHeight);
    }

    public static Point ClampToMapBounds(GameLocation loc, Point tile)
    {
        var (w, h) = GetMapSize(loc);
        if (w <= 0 || h <= 0)
            return tile;

        return new Point(Math.Clamp(tile.X, 0, w - 1), Math.Clamp(tile.Y, 0, h - 1));
    }

    public bool StartPath(GameLocation location, Point goalTile, bool adjacentOnly = false, bool allowGoalTileBlocked = false, bool avoidMonsters = false)
    {
        if (Game1.player == null || location?.Map == null)
            return false;

        Point clampedGoal = ClampToMapBounds(location, goalTile);
        Point start = Game1.player.TilePoint;

        if (adjacentOnly && IsAdjacent(start, clampedGoal))
        {
            SetResolvedPath(location, new List<Point> { start }, clampedGoal, adjacentOnly: true, allowGoalTileBlocked, avoidMonsters);
            return true;
        }

        if (!adjacentOnly && start == clampedGoal)
        {
            SetResolvedPath(location, new List<Point> { start }, clampedGoal, adjacentOnly: false, allowGoalTileBlocked, avoidMonsters);
            return true;
        }

        // Pass 1: clean path avoiding all obstacles (and soft-avoiding monsters when enabled)
        List<Point>? computed = adjacentOnly
            ? FindPathToAdjacent(location, start, clampedGoal, allowBreakObstacles: false, avoidMonsters: avoidMonsters)
            : FindPath(location, start, clampedGoal, allowGoalTileBlocked, allowBreakObstacles: false, avoidMonsters: avoidMonsters);

        // Pass 2: obstacle-breaking A* fallback when debris blocks the way (tighter node budget to never hitch FPS)!
        if (computed == null || computed.Count == 0)
        {
            computed = adjacentOnly
                ? FindPathToAdjacent(location, start, clampedGoal, allowBreakObstacles: true, maxNodes: BreakFallbackMaxNodes, avoidMonsters: avoidMonsters)
                : FindPath(location, start, clampedGoal, allowGoalTileBlocked, allowBreakObstacles: true, maxNodes: BreakFallbackMaxNodes, avoidMonsters: avoidMonsters);
        }

        if (computed == null || computed.Count == 0)
        {
            _active = false;
            return false;
        }

        SetResolvedPath(location, computed, clampedGoal, adjacentOnly, allowGoalTileBlocked, avoidMonsters);
        return true;
    }

    public bool StartPathToAnyWarpTile(
        GameLocation location,
        IReadOnlyList<Point> rawWarpTiles,
        bool requiresActionPress,
        out Point matchedRawTarget,
        bool avoidMonsters = false)
    {
        matchedRawTarget = rawWarpTiles.Count > 0 ? rawWarpTiles[0] : Point.Zero;
        if (Game1.player == null || location?.Map == null || rawWarpTiles.Count == 0)
            return false;

        Point start = Game1.player.TilePoint;
        var (w, h) = GetMapSize(location);

        var goalToRaw = new Dictionary<Point, Point>();
        var candidateGoals = new List<Point>();

        void TryAddGoal(Point candidate, Point rawWarp, bool allowBreakable)
        {
            if (candidate.X < 0 || candidate.Y < 0 || candidate.X >= w || candidate.Y >= h)
                return;
            if (goalToRaw.ContainsKey(candidate))
                return;

            bool ok = IsTileWalkable(location, candidate, allowSpecialGoal: requiresActionPress ? null : candidate);
            if (!ok && allowBreakable)
                ok = GetBreakableObstacleCost(location, candidate, out _) > 0;

            if (!ok)
                return;

            goalToRaw[candidate] = rawWarp;
            candidateGoals.Add(candidate);
        }

        foreach (Point raw in rawWarpTiles)
        {
            Point clamped = ClampToMapBounds(location, raw);
            if (requiresActionPress)
            {
                foreach (Point d in CardinalDirs)
                    TryAddGoal(new Point(clamped.X + d.X, clamped.Y + d.Y), raw, allowBreakable: false);
            }
            else
            {
                TryAddGoal(clamped, raw, allowBreakable: false);
                foreach (Point d in CardinalDirs)
                    TryAddGoal(new Point(clamped.X + d.X, clamped.Y + d.Y), raw, allowBreakable: false);
            }
        }

        if (candidateGoals.Count == 0)
        {
            foreach (Point raw in rawWarpTiles)
            {
                Point clamped = ClampToMapBounds(location, raw);
                for (int dx = -2; dx <= 2; dx++)
                {
                    for (int dy = -2; dy <= 2; dy++)
                    {
                        if (Math.Abs(dx) + Math.Abs(dy) <= 2)
                            TryAddGoal(new Point(clamped.X + dx, clamped.Y + dy), raw, allowBreakable: true);
                    }
                }
            }
        }

        if (candidateGoals.Count == 0)
        {
            _active = false;
            return false;
        }

        if (goalToRaw.TryGetValue(start, out Point alreadyRaw))
        {
            matchedRawTarget = alreadyRaw;
            SetResolvedPath(location, new List<Point> { start }, start, adjacentOnly: false, allowGoalTileBlocked: true, avoidMonsters: avoidMonsters);
            return true;
        }

        // Try clean path first, then obstacle-breaking fallback!
        List<Point>? path = FindPathToNearestGoal(location, start, candidateGoals, DefaultMaxNodes, allowBreakObstacles: false, avoidMonsters: avoidMonsters)
            ?? FindPathToNearestGoal(location, start, candidateGoals, BreakFallbackMaxNodes, allowBreakObstacles: true, avoidMonsters: avoidMonsters);

        // Extra road/border resilience: if immediate warp strip tiles failed (e.g. tight BusStop/Backwoods/Town edge),
        // widen candidate landing tiles to radius 2-3 around each raw warp and path to the closest walkable road tile!
        if (path == null || path.Count == 0)
        {
            foreach (Point raw in rawWarpTiles)
            {
                Point clamped = ClampToMapBounds(location, raw);
                for (int dx = -3; dx <= 3; dx++)
                {
                    for (int dy = -3; dy <= 3; dy++)
                    {
                        int manh = Math.Abs(dx) + Math.Abs(dy);
                        if (manh >= 2 && manh <= 3)
                            TryAddGoal(new Point(clamped.X + dx, clamped.Y + dy), raw, allowBreakable: false);
                    }
                }
            }

            if (candidateGoals.Count > 0)
            {
                path = FindPathToNearestGoal(location, start, candidateGoals, DefaultMaxNodes, allowBreakObstacles: false, avoidMonsters: avoidMonsters)
                    ?? FindPathToNearestGoal(location, start, candidateGoals, BreakFallbackMaxNodes, allowBreakObstacles: true, avoidMonsters: avoidMonsters);
            }
        }

        if (path == null || path.Count == 0)
        {
            _active = false;
            return false;
        }

        Point chosenEnd = path[^1];
        matchedRawTarget = goalToRaw.GetValueOrDefault(chosenEnd, rawWarpTiles[0]);
        SetResolvedPath(location, path, chosenEnd, adjacentOnly: false, allowGoalTileBlocked: true, avoidMonsters: avoidMonsters);
        return true;
    }

    private void SetResolvedPath(GameLocation location, List<Point> computed, Point goalTile, bool adjacentOnly, bool allowGoalTileBlocked = true, bool avoidMonsters = false)
    {
        Point start = Game1.player.TilePoint;
        _tempAvoidTiles.Clear();
        _path = computed;
        _waypointIndex = computed.Count > 1 && computed[0] == start ? 1 : 0;
        _goalTile = goalTile;
        _adjacentGoal = adjacentOnly;
        _allowGoalTileBlocked = allowGoalTileBlocked;
        _avoidMonsters = avoidMonsters;
        _locationKey = location.NameOrUniqueName;
        _stuckAnchorPos = Game1.player.Position;
        _stuckTicks = 0;
        _strafeTicks = 0;
        _replanAttempts = 0;
        _breakCooldownTicks = 0;
        _active = true;
    }

    /// <summary>
    /// Checks whether a live aggressive monster has moved onto or right beside the next few waypoints of the current path,
    /// allowing MineSkill to smoothly replan around moving monsters without colliding into them!
    /// </summary>
    public bool HasMonsterBlockingAhead(GameLocation loc, int lookaheadWaypoints = 2, float dangerRadiusTiles = 1.75f)
    {
        if (!_active || _path.Count == 0 || _waypointIndex >= _path.Count || loc == null)
            return false;

        int endIdx = Math.Min(_path.Count - 1, _waypointIndex + Math.Max(0, lookaheadWaypoints - 1));
        float radPxSq = (dangerRadiusTiles * TileSize) * (dangerRadiusTiles * TileSize);

        foreach (NPC npc in loc.characters)
        {
            if (npc is not Monster m || !IsPathHazardMonster(m))
                continue;
            // Dormant RockCrab hiding in shell does not actively block unless directly stepped on
            if (m is RockCrab crab && !crab.shellGone.Value && !crab.isMoving())
                continue;

            Vector2 mc = m.getStandingPosition();
            for (int i = _waypointIndex; i <= endIdx; i++)
            {
                Point wp = _path[i];
                float wx = wp.X * TileSize + TileSize / 2f;
                float wy = wp.Y * TileSize + TileSize / 2f;
                float dx = mc.X - wx;
                float dy = mc.Y - wy;
                if (dx * dx + dy * dy <= radPxSq)
                    return true;
            }
        }

        return false;
    }

    public PathFollowStatus TickFollow(VirtualPlayer vp)
    {
        if (!_active || Game1.player == null)
            return PathFollowStatus.Idle;

        if (Game1.currentLocation == null || Game1.isWarping || Game1.globalFade || Game1.eventUp ||
            Game1.activeClickableMenu != null)
        {
            vp.StopMovement();
            return PathFollowStatus.Moving;
        }

        // While swinging a tool / charging / recovering, wait cleanly so every action completes without jitter!
        if (vp.IsActionBusy)
        {
            vp.StopMovement();
            return PathFollowStatus.Moving;
        }

        if (!Game1.player.CanMove)
        {
            vp.StopMovement();
            return PathFollowStatus.Moving;
        }

        if (_breakCooldownTicks > 0)
            _breakCooldownTicks--;

        if (_locationKey != null && Game1.currentLocation.NameOrUniqueName != _locationKey)
        {
            Clear(vp);
            return PathFollowStatus.Arrived;
        }

        if (_adjacentGoal && IsAdjacent(Game1.player.TilePoint, _goalTile))
        {
            // Center smoothly inside the adjacent tile (within 18px) so tool swings & interactions align cleanly!
            Point myPt = Game1.player.TilePoint;
            Point curPx = Game1.player.StandingPixel;
            int centerX = myPt.X * TileSize + TileSize / 2;
            int centerY = myPt.Y * TileSize + TileSize / 2;
            if (Math.Abs(centerX - curPx.X) <= 18 && Math.Abs(centerY - curPx.Y) <= 18)
            {
                Clear(vp);
                return PathFollowStatus.Arrived;
            }
        }

        if (_waypointIndex >= _path.Count)
        {
            Clear(vp);
            return PathFollowStatus.Arrived;
        }

        Point standing = Game1.player.StandingPixel;
        while (_waypointIndex < _path.Count)
        {
            Point wp = _path[_waypointIndex];
            int wx = wp.X * TileSize + TileSize / 2;
            int wy = wp.Y * TileSize + TileSize / 2;
            int tol = (_waypointIndex == _path.Count - 1) ? FinalTolerancePx : WaypointTolerancePx;

            if (Math.Abs(wx - standing.X) <= tol && Math.Abs(wy - standing.Y) <= tol)
                _waypointIndex++;
            else
                break;
        }

        if (_waypointIndex >= _path.Count)
        {
            Clear(vp);
            return PathFollowStatus.Arrived;
        }

        Point targetWp = _path[_waypointIndex];
        Point myTile = Game1.player.TilePoint;

        // PROACTIVE OBSTACLE BREAKING: if the immediate next waypoint has breakable debris (planned by obstacle-breaking A*), break it!
        if (IsAdjacent(myTile, targetWp) && GetBreakableObstacleCost(Game1.currentLocation, targetWp, out int toolSlot) > 0)
        {
            vp.StopMovement();
            if (_breakCooldownTicks == 0)
            {
                vp.SelectToolSlot(toolSlot);
                vp.UseToolTowards(targetWp);
                _breakCooldownTicks = 18;
                _stuckTicks = 0;
            }
            return PathFollowStatus.Moving;
        }

        // Stuck detection + perpendicular corner sidestep + obstacle breaking + ALTERNATE-ROUTE A* replanning!
        float dist = Vector2.Distance(Game1.player.Position, _stuckAnchorPos);
        if (dist >= StuckMoveThresholdPx)
        {
            _stuckAnchorPos = Game1.player.Position;
            _stuckTicks = 0;
            _strafeTicks = 0;
        }
        else
        {
            _stuckTicks++;

            // Stage 1 (~0.46s): quick perpendicular sidestep burst to slip cleanly past tree trunks, fences, or rock corners!
            if (_stuckTicks == StrafeCheckTicks)
            {
                _strafeTicks = StrafeDurationTicks;
                _strafeSign = -_strafeSign;
            }

            if (_strafeTicks > 0)
            {
                _strafeTicks--;
                int wx = targetWp.X * TileSize + TileSize / 2;
                int wy = targetWp.Y * TileSize + TileSize / 2;
                int sdx = wx - standing.X;
                int sdy = wy - standing.Y;

                // Push perpendicular to blocked movement axis (plus slight forward bias)
                if (Math.Abs(sdx) >= Math.Abs(sdy))
                {
                    vp.SetMovement(
                        up: _strafeSign < 0,
                        down: _strafeSign > 0,
                        left: sdx < -16,
                        right: sdx > 16);
                }
                else
                {
                    vp.SetMovement(
                        up: sdy < -16,
                        down: sdy > 16,
                        left: _strafeSign < 0,
                        right: _strafeSign > 0);
                }
                return PathFollowStatus.Moving;
            }

            // Stage 2 (~0.92s): check adjacent tiles toward our movement direction for breakable debris/rocks!
            if (_stuckTicks >= BreakStuckCheckTicks && _breakCooldownTicks == 0)
            {
                if (TryBreakAnyBlockingObstacle(Game1.currentLocation, myTile, targetWp, vp))
                {
                    _breakCooldownTicks = 20;
                    _stuckTicks = Math.Max(0, _stuckTicks - 40);
                    return PathFollowStatus.Moving;
                }
            }

            // Stage 3 (~1.75s): blacklist the blocked tile/approach and actively try ALTERNATE routes!
            if (_stuckTicks >= StuckTimeoutTicks)
            {
                _stuckTicks = 0;
                _strafeTicks = 0;
                _replanAttempts++;

                if (_replanAttempts <= MaxReplanAttempts)
                {
                    // Remember the jammed waypoint (and if stuck approaching an adjacent target, also avoid that side!)
                    if (targetWp != myTile && (_adjacentGoal || targetWp != _goalTile))
                        _tempAvoidTiles.Add(targetWp);
                    if (_adjacentGoal && _path.Count > 0 && _path[^1] != myTile)
                        _tempAvoidTiles.Add(_path[^1]);

                    // Replan A: try a CLEAN alternate detour avoiding all previously jammed tiles!
                    List<Point>? replanned = _adjacentGoal
                        ? FindPathToAdjacent(Game1.currentLocation, myTile, _goalTile, allowBreakObstacles: false, avoidTiles: _tempAvoidTiles, avoidMonsters: _avoidMonsters)
                        : FindPath(Game1.currentLocation, myTile, _goalTile, allowGoalTileBlocked: _allowGoalTileBlocked, allowBreakObstacles: false, avoidTiles: _tempAvoidTiles, avoidMonsters: _avoidMonsters);

                    // Replan B: try an OBSTACLE-BREAKING alternate detour avoiding jammed tiles!
                    if (replanned == null || replanned.Count == 0)
                    {
                        replanned = _adjacentGoal
                            ? FindPathToAdjacent(Game1.currentLocation, myTile, _goalTile, allowBreakObstacles: true, avoidTiles: _tempAvoidTiles, avoidMonsters: _avoidMonsters)
                            : FindPath(Game1.currentLocation, myTile, _goalTile, allowGoalTileBlocked: _allowGoalTileBlocked, allowBreakObstacles: true, avoidTiles: _tempAvoidTiles, avoidMonsters: _avoidMonsters);
                    }

                    // Replan C (last resort): clear temporary avoid set and attempt full-map obstacle-breaking path
                    if ((replanned == null || replanned.Count == 0) && _tempAvoidTiles.Count > 0)
                    {
                        _tempAvoidTiles.Clear();
                        replanned = _adjacentGoal
                            ? FindPathToAdjacent(Game1.currentLocation, myTile, _goalTile, allowBreakObstacles: true, avoidMonsters: _avoidMonsters)
                            : FindPath(Game1.currentLocation, myTile, _goalTile, allowGoalTileBlocked: true, allowBreakObstacles: true, avoidMonsters: _avoidMonsters);
                    }

                    if (replanned != null && replanned.Count > 0)
                    {
                        _path = replanned;
                        _waypointIndex = replanned.Count > 1 && replanned[0] == myTile ? 1 : 0;
                        _stuckAnchorPos = Game1.player.Position;
                        return PathFollowStatus.Moving;
                    }
                }

                Clear(vp);
                return PathFollowStatus.StuckOrUnreachable;
            }
        }

        int tx = targetWp.X * TileSize + TileSize / 2;
        int ty = targetWp.Y * TileSize + TileSize / 2;
        int dx = tx - standing.X;
        int dy = ty - standing.Y;

        int dead = (_waypointIndex == _path.Count - 1) ? FinalTolerancePx : 8;
        bool wantUp = dy < -dead;
        bool wantDown = dy > dead;
        bool wantLeft = dx < -dead;
        bool wantRight = dx > dead;

        // Bridge & narrow-plank alignment: if current or next tile is a bridge over water,
        // avoid diagonal clipping into bridge rails by aligning strictly along the perpendicular axis first!
        bool onOrEnteringBridge =
            (Game1.currentLocation.isWaterTile(myTile.X, myTile.Y) && !Game1.currentLocation.isOpenWater(myTile.X, myTile.Y)) ||
            (Game1.currentLocation.isWaterTile(targetWp.X, targetWp.Y) && !Game1.currentLocation.isOpenWater(targetWp.X, targetWp.Y));

        if (onOrEnteringBridge && (wantUp || wantDown) && (wantLeft || wantRight))
        {
            if (Math.Abs(dx) >= Math.Abs(dy))
            {
                wantUp = false;
                wantDown = false;
            }
            else
            {
                wantLeft = false;
                wantRight = false;
            }
        }

        // Corner-snag prevention on roads/bridges/fences: if trying to move diagonally,
        // verify BOTH orthogonal neighbor tiles are walkable; if either is blocked, move strictly along the open axis!
        if ((wantUp || wantDown) && (wantLeft || wantRight))
        {
            int stepX = wantRight ? 1 : -1;
            int stepY = wantDown ? 1 : -1;
            bool openX = IsTileWalkable(Game1.currentLocation, new Point(myTile.X + stepX, myTile.Y), _goalTile);
            bool openY = IsTileWalkable(Game1.currentLocation, new Point(myTile.X, myTile.Y + stepY), _goalTile);
            if (!openX && openY)
            {
                wantLeft = false;
                wantRight = false;
            }
            else if (openX && !openY)
            {
                wantUp = false;
                wantDown = false;
            }
            else if (!openX && !openY)
            {
                // Move along whichever axis has larger remaining pixel delta to align cleanly into the corridor
                if (Math.Abs(dx) >= Math.Abs(dy))
                {
                    wantUp = false;
                    wantDown = false;
                }
                else
                {
                    wantLeft = false;
                    wantRight = false;
                }
            }
        }

        vp.SetMovement(
            up: wantUp,
            down: wantDown,
            left: wantLeft,
            right: wantRight);

        return PathFollowStatus.Moving;
    }

    public static bool IsAdjacent(Point a, Point b) => Math.Abs(a.X - b.X) + Math.Abs(a.Y - b.Y) == 1;

    /// <summary>
    /// Checks if <paramref name="tile"/> contains a safely breakable natural obstacle (weeds, twig,
    /// stone, or non-fruit tree) AND the player currently carries the matching tool to break it.
    /// Never breaks chests, machines, fences, or live crops!
    /// Returns positive traversal cost penalty if breakable, or -1 if unbreakable.
    /// </summary>
    public static int GetBreakableObstacleCost(GameLocation loc, Point tile, out int matchingToolSlot)
    {
        matchingToolSlot = -1;
        if (Game1.player == null)
            return -1;

        Vector2 v = new(tile.X, tile.Y);

        // Objects: weeds, twigs, stones, mine breakable barrels/crates
        if (loc.objects.TryGetValue(v, out SObject? obj) && obj != null)
        {
            if (obj.IsWeeds())
            {
                matchingToolSlot = FindScytheOrWeaponSlot();
                return matchingToolSlot >= 0 ? 6 : -1;
            }
            if (obj is BreakableContainer)
            {
                // Mine barrels/crates break with sword/scythe (0 stamina!) or pickaxe
                matchingToolSlot = FindScytheOrWeaponSlot();
                if (matchingToolSlot < 0 && Game1.player.Stamina > 14f)
                    matchingToolSlot = FindToolSlot<Pickaxe>();
                return matchingToolSlot >= 0 ? 7 : -1;
            }
            // Do NOT keep swinging stamina-consuming Axe/Pickaxe to break obstacles when exhausted/low stamina!
            if (Game1.player.Stamina <= 14f || Game1.player.exhausted.Value)
                return -1;

            if (obj.IsTwig())
            {
                matchingToolSlot = FindToolSlot<Axe>();
                return matchingToolSlot >= 0 ? 8 : -1;
            }
            if (obj.IsBreakableStone())
            {
                matchingToolSlot = FindToolSlot<Pickaxe>();
                return matchingToolSlot >= 0 ? 10 : -1;
            }
            return -1; // Chest / machine / fence / etc. -> NEVER break!
        }

        // Wild trees (never FruitTree or live HoeDirt crop!)
        if (loc.terrainFeatures.TryGetValue(v, out TerrainFeature? tf) && tf is Tree)
        {
            if (Game1.player.Stamina <= 14f || Game1.player.exhausted.Value)
                return -1;

            matchingToolSlot = FindToolSlot<Axe>();
            return matchingToolSlot >= 0 ? 28 : -1;
        }

        return -1;
    }

    /// <summary>
    /// Checks whether a breakable obstacle (mine stone, barrel, weed) adjacent to <paramref name="myTile"/>
    /// lies between <paramref name="myTile"/> and <paramref name="targetTile"/> (used when a monster is trapped
    /// behind rocks in the Mines so the AI actively mines through rocks to reach & attack it!).
    /// </summary>
    public static bool FindBlockingBreakableTileBetween(
        GameLocation loc,
        Point myTile,
        Point targetTile,
        out Point blockingTile,
        out int toolSlot)
    {
        blockingTile = Point.Zero;
        toolSlot = -1;

        int baseDist = Heuristic(myTile, targetTile);
        int bestScore = int.MaxValue;

        foreach (Point d in CardinalDirs)
        {
            Point adj = new(myTile.X + d.X, myTile.Y + d.Y);
            int cost = GetBreakableObstacleCost(loc, adj, out int slot);
            if (cost <= 0 || slot < 0)
                continue;

            int adjDist = Heuristic(adj, targetTile);
            // Only consider obstacles that actually get us closer to (or flank directly toward) the trapped target
            if (adjDist <= baseDist)
            {
                int score = adjDist * 12 + cost;
                if (score < bestScore)
                {
                    bestScore = score;
                    blockingTile = adj;
                    toolSlot = slot;
                }
            }
        }

        return toolSlot >= 0;
    }

    private static bool TryBreakAnyBlockingObstacle(GameLocation loc, Point myTile, Point targetWp, VirtualPlayer vp)
    {
        // Sort adjacent tiles by alignment with targetWp so we hit the exact blocking obstacle in front first!
        var candidates = new List<(Point Tile, int Priority, int ToolSlot)>();

        foreach (Point d in CardinalDirs)
        {
            Point adj = new(myTile.X + d.X, myTile.Y + d.Y);
            int cost = GetBreakableObstacleCost(loc, adj, out int toolSlot);
            if (cost > 0 && toolSlot >= 0)
            {
                int distToTarget = Heuristic(adj, targetWp);
                candidates.Add((adj, distToTarget * 10 + cost, toolSlot));
            }
        }

        if (candidates.Count == 0)
            return false;

        candidates.Sort((a, b) => a.Priority.CompareTo(b.Priority));
        var chosen = candidates[0];
        vp.StopMovement();
        vp.SelectToolSlot(chosen.ToolSlot);
        return vp.UseToolTowards(chosen.Tile);
    }

    public static List<Point>? FindPathToAdjacent(
        GameLocation loc,
        Point start,
        Point target,
        bool allowBreakObstacles = false,
        int maxNodes = DefaultMaxNodes,
        HashSet<Point>? avoidTiles = null,
        bool avoidMonsters = false)
    {
        if (IsAdjacent(start, target) && (avoidTiles == null || !avoidTiles.Contains(start)))
            return new List<Point> { start };

        var goals = new List<Point>(4);
        foreach (var d in CardinalDirs)
        {
            Point adj = new(target.X + d.X, target.Y + d.Y);
            if (avoidTiles != null && avoidTiles.Contains(adj))
                continue;
            if (IsTileWalkable(loc, adj, null) || (allowBreakObstacles && GetBreakableObstacleCost(loc, adj, out _) > 0))
                goals.Add(adj);
        }

        if (goals.Count == 0)
            return null;

        return FindPathToNearestGoal(loc, start, goals, maxNodes, allowBreakObstacles, avoidTiles, avoidMonsters);
    }

    public static List<Point>? FindPathToNearestGoal(
        GameLocation loc,
        Point start,
        IReadOnlyList<Point> goals,
        int maxNodes = DefaultMaxNodes,
        bool allowBreakObstacles = false,
        HashSet<Point>? avoidTiles = null,
        bool avoidMonsters = false)
    {
        var (width, height) = GetMapSize(loc);
        if (width <= 0 || height <= 0 || goals.Count == 0)
            return null;

        var goalSet = new HashSet<Point>(goals);
        if (goalSet.Contains(start))
            return new List<Point> { start };

        Dictionary<Point, int>? monsterDanger = avoidMonsters ? BuildMonsterDangerMap(loc) : null;

        int MinHeuristic(Point p)
        {
            int best = int.MaxValue;
            for (int i = 0; i < goals.Count; i++)
            {
                int h = Heuristic(p, goals[i]);
                if (h < best) best = h;
            }
            return best;
        }

        var openSet = new PriorityQueue<Point, int>();
        var cameFrom = new Dictionary<Point, Point>(512);
        var gScore = new Dictionary<Point, int>(512) { [start] = 0 };
        var closed = new HashSet<Point>();

        openSet.Enqueue(start, MinHeuristic(start));
        int expanded = 0;
        var sw = Stopwatch.StartNew();

        while (openSet.Count > 0 && expanded < maxNodes)
        {
            if ((expanded & 127) == 127 && sw.Elapsed.TotalMilliseconds > MaxSearchMilliseconds)
                break;

            Point current = openSet.Dequeue();
            if (goalSet.Contains(current))
                return ReconstructPath(cameFrom, current);

            if (!closed.Add(current))
                continue;

            expanded++;
            int currentG = gScore[current];

            foreach (Point dir in CardinalDirs)
            {
                Point next = new(current.X + dir.X, current.Y + dir.Y);
                if (next.X < 0 || next.Y < 0 || next.X >= width || next.Y >= height)
                    continue;
                if (closed.Contains(next))
                    continue;
                if (avoidTiles != null && avoidTiles.Contains(next))
                    continue;

                int stepCost = 1;
                bool isGoal = goalSet.Contains(next);
                if (!isGoal)
                {
                    if (!IsTileWalkable(loc, next, null))
                    {
                        if (!allowBreakObstacles)
                            continue;
                        int breakCost = GetBreakableObstacleCost(loc, next, out _);
                        if (breakCost <= 0 || !loc.isTilePassable(new Vector2(next.X, next.Y)))
                            continue;
                        stepCost = 1 + breakCost;
                    }
                }

                if (monsterDanger != null && monsterDanger.TryGetValue(next, out int hazardCost))
                    stepCost += hazardCost;

                int tentativeG = currentG + stepCost;
                if (!gScore.TryGetValue(next, out int oldG) || tentativeG < oldG)
                {
                    cameFrom[next] = current;
                    gScore[next] = tentativeG;
                    openSet.Enqueue(next, tentativeG + MinHeuristic(next));
                }
            }
        }

        return null;
    }

    public static List<Point>? FindPath(
        GameLocation loc,
        Point start,
        Point goal,
        bool allowGoalTileBlocked = false,
        bool allowBreakObstacles = false,
        int maxNodes = DefaultMaxNodes,
        HashSet<Point>? avoidTiles = null,
        bool avoidMonsters = false)
    {
        var (width, height) = GetMapSize(loc);
        if (width <= 0 || height <= 0)
            return null;

        goal = ClampToMapBounds(loc, goal);

        if (!allowGoalTileBlocked && !IsTileWalkable(loc, goal, goal))
        {
            if (!allowBreakObstacles || GetBreakableObstacleCost(loc, goal, out _) <= 0)
                return null;
        }

        Dictionary<Point, int>? monsterDanger = avoidMonsters ? BuildMonsterDangerMap(loc) : null;

        var openSet = new PriorityQueue<Point, int>();
        var cameFrom = new Dictionary<Point, Point>(512);
        var gScore = new Dictionary<Point, int>(512) { [start] = 0 };
        var closed = new HashSet<Point>();

        openSet.Enqueue(start, Heuristic(start, goal));
        int expanded = 0;
        var sw = Stopwatch.StartNew();

        while (openSet.Count > 0 && expanded < maxNodes)
        {
            if ((expanded & 127) == 127 && sw.Elapsed.TotalMilliseconds > MaxSearchMilliseconds)
                break;

            Point current = openSet.Dequeue();
            if (current == goal)
                return ReconstructPath(cameFrom, current);

            if (!closed.Add(current))
                continue;

            expanded++;
            int currentG = gScore[current];

            foreach (Point dir in CardinalDirs)
            {
                Point next = new(current.X + dir.X, current.Y + dir.Y);
                if (next.X < 0 || next.Y < 0 || next.X >= width || next.Y >= height)
                    continue;
                if (closed.Contains(next))
                    continue;

                bool isGoal = next == goal;
                if (!isGoal && avoidTiles != null && avoidTiles.Contains(next))
                    continue;

                int stepCost = 1;
                if (!isGoal || !allowGoalTileBlocked)
                {
                    if (!IsTileWalkable(loc, next, isGoal ? goal : null))
                    {
                        if (!allowBreakObstacles)
                            continue;
                        int breakCost = GetBreakableObstacleCost(loc, next, out _);
                        if (breakCost <= 0 || !loc.isTilePassable(new Vector2(next.X, next.Y)))
                            continue;
                        stepCost = 1 + breakCost;
                    }
                }

                if (monsterDanger != null && monsterDanger.TryGetValue(next, out int hazardCost))
                    stepCost += hazardCost;

                int tentativeG = currentG + stepCost;
                if (!gScore.TryGetValue(next, out int oldG) || tentativeG < oldG)
                {
                    cameFrom[next] = current;
                    gScore[next] = tentativeG;
                    openSet.Enqueue(next, tentativeG + Heuristic(next, goal));
                }
            }
        }

        return null;
    }

    private static bool IsPathHazardMonster(Monster m)
    {
        if (m.Health <= 0 || m.IsInvisible || m.DamageToFarmer <= 0)
            return false;
        if (m is Mummy mummy && mummy.reviveTimer.Value > 0)
            return false;
        if (m is Duggy && !m.isMoving() && m.Sprite.currentFrame == 0)
            return false;
        return true;
    }

    /// <summary>
    /// Builds a soft-penalty cost map around live monsters so A* naturally detours around
    /// slimes, golems, crabs, and danger zones while mining instead of walking straight into combat!
    /// </summary>
    public static Dictionary<Point, int>? BuildMonsterDangerMap(GameLocation loc)
    {
        if (loc?.characters == null || loc.characters.Count == 0)
            return null;

        Dictionary<Point, int>? map = null;
        var (w, h) = GetMapSize(loc);

        void AddCost(int x, int y, int cost)
        {
            if (x < 0 || y < 0 || x >= w || y >= h || cost <= 0)
                return;
            Point p = new(x, y);
            map ??= new Dictionary<Point, int>(64);
            map[p] = Math.Min(180, map.GetValueOrDefault(p, 0) + cost);
        }

        foreach (NPC npc in loc.characters)
        {
            if (npc is not Monster m || !IsPathHazardMonster(m))
                continue;

            Point mt = m.TilePoint;

            // Sleeping/shelled RockCrab -> tiny ring so we skirt around without waking it!
            if (m is RockCrab crab && !crab.shellGone.Value && !crab.isMoving())
            {
                AddCost(mt.X, mt.Y, 24);
                foreach (Point d in CardinalDirs)
                    AddCost(mt.X + d.X, mt.Y + d.Y, 7);
                continue;
            }

            // Primed exploding HotHead -> wide 3-tile blast exclusion zone!
            if (m is HotHead hot && hot.timeUntilExplode.Value > 0)
            {
                for (int dx = -3; dx <= 3; dx++)
                {
                    for (int dy = -3; dy <= 3; dy++)
                    {
                        int cheb = Math.Max(Math.Abs(dx), Math.Abs(dy));
                        int c = cheb <= 1 ? 90 : (cheb == 2 ? 60 : 32);
                        AddCost(mt.X + dx, mt.Y + dy, c);
                    }
                }
                continue;
            }

            bool highThreat = m is Spiker or Serpent or Bat or Fly or Ghost or AngryRoger
                or BigSlime or ShadowBrute or RockGolem or MetalHead or HotHead or DinoMonster or Shooter or Skeleton or ShadowShaman
                || (m is Bug bug && bug.isArmoredBug.Value);

            int r0 = highThreat ? 55 : 42;
            int r1 = highThreat ? 28 : 20;
            int r2 = highThreat ? 12 : 8;

            for (int dx = -2; dx <= 2; dx++)
            {
                for (int dy = -2; dy <= 2; dy++)
                {
                    int cheb = Math.Max(Math.Abs(dx), Math.Abs(dy));
                    int cost = cheb == 0 ? r0 : (cheb == 1 ? r1 : r2);
                    AddCost(mt.X + dx, mt.Y + dy, cost);
                }
            }
        }

        return map;
    }

    public static bool IsTileWalkable(GameLocation loc, Point tile, Point? allowSpecialGoal)
    {
        var (width, height) = GetMapSize(loc);
        if (tile.X < 0 || tile.Y < 0 || tile.X >= width || tile.Y >= height)
            return false;

        if (allowSpecialGoal.HasValue && allowSpecialGoal.Value == tile)
        {
            foreach (var warp in loc.warps)
            {
                Point clamped = ClampToMapBounds(loc, new Point(warp.X, warp.Y));
                if (clamped == tile)
                    return true;
            }

            if (BedFurniture.IsBedHere(loc, tile.X, tile.Y))
                return true;
        }

        Vector2 vTile = new(tile.X, tile.Y);

        // Fast-path checks BEFORE calling expensive loc.isCollidingPosition (5x-8x faster A*!)
        if (loc.objects.TryGetValue(vTile, out SObject? obj) && obj != null && !obj.isPassable())
            return false;

        if (loc.terrainFeatures.TryGetValue(vTile, out TerrainFeature? tf) && tf != null && !tf.isPassable(Game1.player))
            return false;

        if (loc.resourceClumps.Count > 0)
        {
            foreach (var clump in loc.resourceClumps)
            {
                if (clump != null && clump.occupiesTile(tile.X, tile.Y))
                    return false;
            }
        }

        // CRITICAL: Use isOpenWater (NOT isWaterTile)! Footbridges & plank bridges (Beach tide-pool bridge,
        // Mountain mine lake bridge, Forest island bridges, Riverland Farm bridges) sit ON TOP of "Water" Back tiles,
        // so isWaterTile() returns true on bridges while isOpenWater() properly returns false!
        if (loc.isOpenWater(tile.X, tile.Y))
            return false;

        if (!loc.isTilePassable(vTile))
            return false;

        // Centered realistic foot hitbox (24x22) traverses 1-tile footbridges, bridge posts, and road curbs cleanly!
        Rectangle footBox = new(tile.X * TileSize + 20, tile.Y * TileSize + 28, 24, 22);
        if (loc.isCollidingPosition(
                footBox,
                Game1.viewport,
                isFarmer: true,
                damagesFarmer: 0,
                glider: false,
                character: Game1.player,
                pathfinding: true,
                projectile: false,
                ignoreCharacterRequirement: true,
                skipCollisionEffects: true))
        {
            return false;
        }

        return true;
    }

    private static int FindToolSlot<TTool>() where TTool : Tool => InventoryHelper.FindBestToolSlot<TTool>();

    private static int FindScytheOrWeaponSlot() => InventoryHelper.FindBestScytheOrWeaponSlot();

    private static int Heuristic(Point a, Point b) => Math.Abs(a.X - b.X) + Math.Abs(a.Y - b.Y);

    private static List<Point> ReconstructPath(Dictionary<Point, Point> cameFrom, Point current)
    {
        var result = new List<Point> { current };
        while (cameFrom.TryGetValue(current, out Point prev))
        {
            current = prev;
            result.Add(current);
        }

        result.Reverse();
        return result;
    }
}
