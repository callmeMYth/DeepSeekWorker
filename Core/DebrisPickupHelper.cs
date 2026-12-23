using DeepSeekWorker.Movement;
using Microsoft.Xna.Framework;
using StardewValley;
using StardewValley.Locations;

namespace DeepSeekWorker.Core;

/// <summary>
/// Shared native ground-debris pickup helper for Mining, Woodcutting, Rock-breaking, and Farm Clearing:
/// - Recognizes ALL collectible Stardew 1.6 Debris drops (both `d.item != null` AND resource drops where
///   `d.item == null` with `d.itemId.Value` under `DebrisType.OBJECT / RESOURCE / ARCHAEOLOGY`, e.g. Copper/Iron/Gold ore,
///   Coal, Stone, Wood, Hardwood, Sap, Geodes, Gems!).
/// - Strictly filters out visual particle chunks (`CHUNKS` / `SPRITECHUNKS` / `LETTERS` / `NUMBERS`) and sinking drops.
/// - Checks bag capacity/stackability so it NEVER walks toward drops that cannot fit.
/// - Retries unreachable drops up to 2 times then skips cleanly so the bot NEVER gets stuck on wall-wedged debris!
/// </summary>
public sealed class DebrisPickupHelper
{
    private const int MaxRetriesPerDebris = 2;
    private const int MaxApproachTicks = 150;
    private const int AdjacentPullTimeoutTicks = 42;

    private readonly HashSet<Debris> _skipped = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<Debris, int> _retries = new(ReferenceEqualityComparer.Instance);

    private Debris? _activeDebris;
    private Point _activeTile;
    private bool _pathStarted;
    private int _approachTicks;
    private string? _lastMapName;

    public bool IsPickingUp => _activeDebris != null;

    public void Reset()
    {
        _skipped.Clear();
        _retries.Clear();
        _activeDebris = null;
        _pathStarted = false;
        _approachTicks = 0;
        _lastMapName = null;
    }

    public void ClearActiveOnly()
    {
        _activeDebris = null;
        _pathStarted = false;
        _approachTicks = 0;
    }

    /// <summary>
    /// Scans <paramref name="loc"/> for nearby collectible resource debris within <paramref name="scanRadiusTiles"/>
    /// and walks over to pick them up natively. Returns <c>true</c> while actively walking to collect a drop.
    /// </summary>
    public bool TryTickPickup(
        BotContext ctx,
        GameLocation loc,
        float scanRadiusTiles = 7.5f,
        bool avoidMonsters = false,
        bool skipMonsterGuardedDrops = false)
    {
        if (Game1.player == null || loc == null || ctx.Player.IsActionBusy)
            return false;

        string mapKey = loc.NameOrUniqueName;
        if (!string.Equals(_lastMapName, mapKey, StringComparison.OrdinalIgnoreCase))
        {
            Reset();
            _lastMapName = mapKey;
        }

        // Validate currently tracked debris still exists in location
        if (_activeDebris != null)
        {
            if (!loc.debris.Contains(_activeDebris) || !IsCollectibleDebris(_activeDebris) || !CanInventoryAcceptDebris(_activeDebris))
            {
                _activeDebris = null;
                _pathStarted = false;
                _approachTicks = 0;
                ctx.Pathfinder.Clear(ctx.Player);
            }
        }

        if (_activeDebris == null)
        {
            var found = FindNearestCollectible(loc, Game1.player.TilePoint, scanRadiusTiles, skipMonsterGuardedDrops);
            if (!found.HasValue)
                return false;

            _activeDebris = found.Value.Debris;
            _activeTile = found.Value.Tile;
            _pathStarted = false;
            _approachTicks = 0;
        }

        // Track live debris position (freshly popped ore/wood bounces briefly before settling)
        Point liveTile = GetDebrisTile(_activeDebris);
        if (Math.Abs(liveTile.X - _activeTile.X) + Math.Abs(liveTile.Y - _activeTile.Y) >= 2)
        {
            _activeTile = liveTile;
            _pathStarted = false;
        }

        _approachTicks++;
        Point myTile = Game1.player.TilePoint;
        int manh = Math.Abs(myTile.X - _activeTile.X) + Math.Abs(myTile.Y - _activeTile.Y);

        // Close enough -> step directly onto the drop tile so magnetic pickup collects it smoothly!
        if (manh <= 1)
        {
            ctx.Pathfinder.Clear(ctx.Player);
            Vector2 dropPx = GetDebrisPixel(_activeDebris);
            Vector2 myPx = Game1.player.getStandingPosition();
            float dx = dropPx.X - myPx.X;
            float dy = dropPx.Y - myPx.Y;

            if ((Math.Abs(dx) > 10f || Math.Abs(dy) > 10f) &&
                (myTile == _activeTile || TilePathfinder.IsTileWalkable(loc, _activeTile, null)))
            {
                ctx.Player.SetMovement(
                    up: dy < -10f,
                    down: dy > 10f,
                    left: dx < -10f,
                    right: dx > 10f);
            }
            else
            {
                ctx.Player.StopMovement();
            }

            if (_approachTicks >= AdjacentPullTimeoutTicks)
                RecordPickupFailure(ctx);

            return true;
        }

        if (!_pathStarted || !ctx.Pathfinder.IsActive)
        {
            _pathStarted = true;
            int attempt = _retries.GetValueOrDefault(_activeDebris, 0);
            bool started = attempt == 0
                ? (ctx.Pathfinder.StartPath(loc, _activeTile, adjacentOnly: false, avoidMonsters: avoidMonsters) ||
                   ctx.Pathfinder.StartPath(loc, _activeTile, adjacentOnly: true, avoidMonsters: avoidMonsters))
                : ctx.Pathfinder.StartPath(loc, _activeTile, adjacentOnly: true, avoidMonsters: avoidMonsters);

            if (!started)
            {
                RecordPickupFailure(ctx);
                return false;
            }
        }

        PathFollowStatus status = ctx.Pathfinder.TickFollow(ctx.Player);
        if (status == PathFollowStatus.StuckOrUnreachable || _approachTicks >= MaxApproachTicks)
        {
            RecordPickupFailure(ctx);
            return false;
        }

        if (status == PathFollowStatus.Arrived && _approachTicks >= AdjacentPullTimeoutTicks)
        {
            RecordPickupFailure(ctx);
            return false;
        }

        return true;
    }

    private void RecordPickupFailure(BotContext ctx)
    {
        if (_activeDebris == null)
            return;

        int used = _retries.GetValueOrDefault(_activeDebris, 0);
        if (used < MaxRetriesPerDebris)
        {
            _retries[_activeDebris] = used + 1;
        }
        else
        {
            _skipped.Add(_activeDebris);
            _retries.Remove(_activeDebris);
        }

        _activeDebris = null;
        _pathStarted = false;
        _approachTicks = 0;
        ctx.Pathfinder.Clear(ctx.Player);
    }

    private (Debris Debris, Point Tile)? FindNearestCollectible(
        GameLocation loc,
        Point origin,
        float maxRadiusTiles,
        bool skipMonsterGuardedDrops)
    {
        Debris? best = null;
        Point bestTile = Point.Zero;
        float bestDistSq = maxRadiusTiles * maxRadiusTiles;
        MineShaft? shaft = skipMonsterGuardedDrops ? loc as MineShaft : null;

        foreach (Debris d in loc.debris)
        {
            if (d == null || _skipped.Contains(d))
                continue;
            if (!IsCollectibleDebris(d))
                continue;
            if (!CanInventoryAcceptDebris(d))
                continue;

            Point tile = GetDebrisTile(d);
            float dx = tile.X - origin.X;
            float dy = tile.Y - origin.Y;
            float distSq = dx * dx + dy * dy;
            if (distSq > bestDistSq)
                continue;

            if (shaft != null)
            {
                int danger = Skills.MinePredictorHelper.ComputeTileMonsterDanger(shaft, tile, out float nearestM);
                if (danger >= 100 && nearestM <= 2.2f)
                    continue;
            }

            bestDistSq = distSq;
            best = d;
            bestTile = tile;
        }

        return best != null ? (best, bestTile) : null;
    }

    public static bool IsCollectibleDebris(Debris d)
    {
        if (d == null || d.Chunks == null || d.Chunks.Count == 0 || d.isSinking.Value)
            return false;

        if (d.item != null)
            return true;

        bool validType = d.debrisType.Value is Debris.DebrisType.OBJECT
            or Debris.DebrisType.RESOURCE
            or Debris.DebrisType.ARCHAEOLOGY;

        if (!validType)
            return false;

        return !string.IsNullOrWhiteSpace(d.itemId.Value);
    }

    private static bool CanInventoryAcceptDebris(Debris d)
    {
        if (InventoryHelper.HasFreeSlot())
            return true;

        if (d.item != null)
            return InventoryHelper.CanAcceptItem(d.item);

        string rawId = d.itemId.Value ?? string.Empty;
        if (string.IsNullOrWhiteSpace(rawId))
            return false;

        string unqualified = rawId.StartsWith("(O)", StringComparison.OrdinalIgnoreCase)
            ? rawId.Substring(3)
            : rawId;
        return InventoryHelper.CanAcceptItemId(unqualified, d.itemQuality);
    }

    private static Vector2 GetDebrisPixel(Debris d)
    {
        if (d.Chunks.Count > 0)
            return d.Chunks[0].position.Value;
        return Vector2.Zero;
    }

    private static Point GetDebrisTile(Debris d)
    {
        Vector2 px = GetDebrisPixel(d);
        return new Point((int)(px.X / Game1.tileSize), (int)(px.Y / Game1.tileSize));
    }
}
