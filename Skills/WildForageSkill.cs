using DeepSeekWorker.Core;
using DeepSeekWorker.Movement;
using Microsoft.Xna.Framework;
using StardewModdingAPI;
using StardewValley;
using StardewValley.TerrainFeatures;
using StardewValley.Tools;
using SObject = StardewValley.Object;

namespace DeepSeekWorker.Skills;

/// <summary>
/// Full-valley (or single-map) natural forage & wild crop gathering skill:
/// Collects all naturally spawned environment goodies:
/// 1. Wild seasonal forage & beach shells (IsSpawnedObject: Leeks, Daffodils, Berries, Mushrooms, Clams, Coral, etc.)
/// 2. Naturally growing wild crops like Spring Onions in Cindersap Forest (HoeDirt.crop.forageCrop == true)
/// 3. In-bloom berry bushes (Salmonberry Spring 15-18, Blackberry Fall 8-11, Tea Bushes) via native Bush.performUseAction
/// 4. Artifact Spots ("(O)590") & 1.6 Green Seed Spots ("(O)SeedSpot") if carrying a Hoe!
/// Auto-deposits to Farm chests when inventory fills up, then resumes touring.
/// </summary>
public sealed class WildForageSkill : IBotTask
{
    private enum TargetKind
    {
        GroundForage,
        WildForageCrop,
        BerryBush,
        DigSpot
    }

    private const int ActionCooldownTicks = 16;
    private const int MaxTicksPerTarget = 320;

    // Strictly exclude Farm & Greenhouse from wild valley touring so we NEVER harvest home crops/seasonal wild seeds
    // planted by the host or friends (which would steal their Farming/Foraging XP)!
    private static readonly string[] DefaultTourMaps =
    {
        "Forest",
        "Beach",
        "Town",
        "Mountain",
        "Backwoods",
        "BusStop"
    };

    private readonly Queue<string> _mapsToVisit = new();
    private readonly HashSet<Point> _skippedTiles = new();
    private readonly string? _singleMap;

    private TravelToLocationTask? _travel;
    private string? _activeMap;
    private Point? _currentTile;
    private TargetKind _currentKind;
    private bool _pathStarted;
    private int _cooldownTicks;
    private int _targetTicks;
    private int _collectedCount;
    private bool _chestDetourAttempted;

    public string Name => "WildForage";
    public string Summary => string.IsNullOrWhiteSpace(_singleMap)
        ? "全图巡游采集野生作物/浆果/贝壳/种子斑点"
        : $"去{LocationGraph.FormatDisplayName(_singleMap)}采集自然生成采集物与浆果";

    public WildForageSkill(string? location = null)
    {
        _singleMap = string.IsNullOrWhiteSpace(location) ? null : location.Trim();
        if (!string.IsNullOrWhiteSpace(_singleMap))
        {
            _mapsToVisit.Enqueue(LocationGraph.ResolveLocationName(_singleMap));
        }
        else
        {
            string? current = Game1.currentLocation?.NameOrUniqueName;
            // Start with current outdoor map if it's on the tour list to avoid unnecessary backtracking
            if (!string.IsNullOrEmpty(current) && DefaultTourMaps.Contains(current, StringComparer.OrdinalIgnoreCase))
                _mapsToVisit.Enqueue(current);

            foreach (string m in DefaultTourMaps)
            {
                if (!string.Equals(m, current, StringComparison.OrdinalIgnoreCase))
                    _mapsToVisit.Enqueue(m);
            }
        }
    }

    public TaskTickResult Tick(BotContext ctx)
    {
        if (Game1.player == null || Game1.currentLocation == null || Game1.isWarping || Game1.globalFade || Game1.eventUp)
            return TaskTickResult.Running();

        if (ctx.Player.IsActionBusy || Game1.activeClickableMenu != null)
            return TaskTickResult.Running();

        // Smart stack-aware check: if bag has no free slot, only detour when current target (or remaining map targets) cannot stack!
        if (!InventoryHelper.HasFreeSlot())
        {
            bool canStillStackHere = _currentTile.HasValue
                ? CanAcceptWildTarget(Game1.currentLocation, _currentTile.Value, _currentKind)
                : HasAnyStackableWildTarget(Game1.currentLocation);

            if (!canStillStackHere)
            {
                if (!_chestDetourAttempted)
                {
                    _chestDetourAttempted = true;
                    ctx.Notify("采集野生资源背包满了且新采集物无法堆叠，先回农场存一下箱子再继续扫图！", false);
                    ctx.Tasks.PushInterrupt(new ChestSkill("Farm", ChestDepositMode.General), ctx);
                    return TaskTickResult.Running();
                }
                return TaskTickResult.Completed($"背包已满，本轮共采集了 {_collectedCount} 处自然采集物/浆果");
            }
        }
        else
        {
            _chestDetourAttempted = false;
        }

        if (_cooldownTicks > 0)
        {
            _cooldownTicks--;
            return TaskTickResult.Running();
        }

        // Pick next map to tour
        if (string.IsNullOrEmpty(_activeMap))
        {
            if (_mapsToVisit.Count == 0)
            {
                return TaskTickResult.Completed(_collectedCount > 0
                    ? $"全图野生采集巡游完成！共收获了 {_collectedCount} 处采集物/浆果/斑点"
                    : "巡游完毕，当前地图暂时没有刷新新的野生采集物或浆果");
            }

            _activeMap = _mapsToVisit.Dequeue();
            _skippedTiles.Clear();
            _currentTile = null;
            _pathStarted = false;
            _travel = null;
        }

        // Travel to active tour map
        if (!string.Equals(Game1.currentLocation.NameOrUniqueName, _activeMap, StringComparison.OrdinalIgnoreCase))
        {
            _travel ??= new TravelToLocationTask(_activeMap);
            TaskTickResult nav = _travel.Tick(ctx);
            if (nav.State == TaskTickState.Failed)
            {
                // Skip unreachable map (e.g. locked) and continue to next map on tour!
                _travel = null;
                _activeMap = null;
                return TaskTickResult.Running();
            }
            return TaskTickResult.Running();
        }
        _travel = null;

        GameLocation loc = Game1.currentLocation;

        // Validate current target still exists
        if (_currentTile.HasValue && !IsTargetStillValid(loc, _currentTile.Value, _currentKind))
        {
            _currentTile = null;
            _pathStarted = false;
            _targetTicks = 0;
        }

        if (!_currentTile.HasValue)
        {
            var next = FindNearestWildTarget(loc, Game1.player.TilePoint);
            if (!next.HasValue)
            {
                // Finished this map! Move to next map in the tour
                ctx.Monitor.Log($"[WildForage] Cleared {_activeMap}, advancing to next map.", LogLevel.Info);
                _activeMap = null;
                return TaskTickResult.Running();
            }

            _currentTile = next.Value.Tile;
            _currentKind = next.Value.Kind;
            _pathStarted = false;
            _targetTicks = 0;
        }

        Point target = _currentTile.Value;
        _targetTicks++;
        if (_targetTicks > MaxTicksPerTarget)
        {
            _skippedTiles.Add(target);
            _currentTile = null;
            _pathStarted = false;
            ctx.Pathfinder.Clear(ctx.Player);
            return TaskTickResult.Running();
        }

        if (!TilePathfinder.IsAdjacent(Game1.player.TilePoint, target) && Game1.player.TilePoint != target)
        {
            if (!_pathStarted || !ctx.Pathfinder.IsActive)
            {
                _pathStarted = true;
                if (!ctx.Pathfinder.StartPath(loc, target, adjacentOnly: true))
                {
                    _skippedTiles.Add(target);
                    _currentTile = null;
                    _pathStarted = false;
                    return TaskTickResult.Running();
                }
            }

            if (ctx.Pathfinder.TickFollow(ctx.Player) == PathFollowStatus.StuckOrUnreachable)
            {
                _skippedTiles.Add(target);
                _currentTile = null;
                _pathStarted = false;
            }
            return TaskTickResult.Running();
        }

        ctx.Pathfinder.Clear(ctx.Player);

        switch (_currentKind)
        {
            case TargetKind.GroundForage:
            case TargetKind.WildForageCrop:
                ctx.Player.TryInteractTile(target);
                _collectedCount++;
                _cooldownTicks = ActionCooldownTicks;
                break;

            case TargetKind.BerryBush:
                ctx.Player.FaceTile(target);
                ShakeBushAt(loc, target);
                _collectedCount++;
                _skippedTiles.Add(target);
                _cooldownTicks = ActionCooldownTicks;
                break;

            case TargetKind.DigSpot:
                int hoeSlot = FindHoeSlot();
                if (hoeSlot >= 0)
                {
                    ctx.Player.SelectToolSlot(hoeSlot);
                    ctx.Player.UseToolTowards(target);
                    _collectedCount++;
                    _cooldownTicks = 20;
                }
                else
                {
                    _skippedTiles.Add(target);
                }
                break;
        }

        _currentTile = null;
        _pathStarted = false;
        return TaskTickResult.Running();
    }

    public void OnSuspend(BotContext ctx)
    {
        _pathStarted = false;
        _travel?.OnSuspend(ctx);
        ctx.Pathfinder.Clear(ctx.Player);
    }

    private (Point Tile, TargetKind Kind)? FindNearestWildTarget(GameLocation loc, Point origin)
    {
        int hoeSlot = FindHoeSlot();
        Point? bestTile = null;
        TargetKind bestKind = TargetKind.GroundForage;
        int bestDist = int.MaxValue;

        void Consider(Point p, TargetKind kind)
        {
            if (_skippedTiles.Contains(p))
                return;

            if (!InventoryHelper.HasFreeSlot() && !CanAcceptWildTarget(loc, p, kind))
                return;

            int dist = Math.Abs(p.X - origin.X) + Math.Abs(p.Y - origin.Y);
            if (dist < bestDist)
            {
                bestDist = dist;
                bestTile = p;
                bestKind = kind;
            }
        }

        // 1. Spawned ground forage & artifact/seed spots (NEVER touch home farm/greenhouse planted crops or wild-seed plots!)
        bool isHomeCropMap = loc is Farm || string.Equals(loc.NameOrUniqueName, "Greenhouse", StringComparison.OrdinalIgnoreCase);

        foreach (var kv in loc.objects.Pairs)
        {
            SObject? obj = kv.Value;
            if (obj == null)
                continue;

            Point p = kv.Key.ToPoint();
            if (obj.QualifiedItemId is "(O)590" or "(O)SeedSpot")
            {
                if (hoeSlot >= 0)
                    Consider(p, TargetKind.DigSpot);
            }
            else if (obj.IsSpawnedObject && !obj.IsTwig() && !obj.IsBreakableStone() && !obj.IsWeeds())
            {
                // On Farm/Greenhouse, seasonal wild seeds (Spring/Summer/Fall/Winter Seeds) mature into IsSpawnedObject sitting on/near HoeDirt!
                // Skip ALL of them so the host/friends' home crop/forage XP is NEVER taken during patrol!
                if (isHomeCropMap && IsProtectedHomeCropTile(loc, p))
                    continue;
                Consider(p, TargetKind.GroundForage);
            }
        }

        // 2. Wild forage crops on HoeDirt ONLY in wild outdoor maps (e.g. Spring Onions in Cindersap Forest, Ginger on Island)—NEVER Farm/Greenhouse!
        if (!isHomeCropMap)
        {
            foreach (var kv in loc.terrainFeatures.Pairs)
            {
                if (kv.Value is HoeDirt dirt && dirt.crop != null && dirt.crop.forageCrop.Value)
                    Consider(kv.Key.ToPoint(), TargetKind.WildForageCrop);
            }
        }

        // 3. In-bloom wild Berry Bushes (Salmonberries, Blackberries); skip player-planted Tea Bushes on Farm/Greenhouse!
        foreach (var ltf in loc.largeTerrainFeatures)
        {
            if (ltf is Bush bush && IsHarvestableBush(bush))
            {
                if (isHomeCropMap && bush.size.Value == Bush.greenTeaBush)
                    continue;
                Consider(bush.Tile.ToPoint(), TargetKind.BerryBush);
            }
        }

        return bestTile.HasValue ? (bestTile.Value, bestKind) : null;
    }

    private static bool IsProtectedHomeCropTile(GameLocation loc, Point tile)
    {
        // On Farm/Greenhouse, ANY spawned forage sitting on or within 1 tile of tilled HoeDirt (player garden bed)
        // is protected as home planted produce so we never split or steal the host/friends' XP!
        for (int dx = -1; dx <= 1; dx++)
        {
            for (int dy = -1; dy <= 1; dy++)
            {
                if (loc.terrainFeatures.TryGetValue(new Vector2(tile.X + dx, tile.Y + dy), out TerrainFeature? tf) && tf is HoeDirt)
                    return true;
            }
        }
        return false;
    }

    private static bool IsTargetStillValid(GameLocation loc, Point tile, TargetKind kind)
    {
        Vector2 v = new(tile.X, tile.Y);
        return kind switch
        {
            TargetKind.GroundForage => loc.objects.TryGetValue(v, out var o) && o != null && o.IsSpawnedObject,
            TargetKind.DigSpot => loc.objects.TryGetValue(v, out var o) && o != null && o.QualifiedItemId is "(O)590" or "(O)SeedSpot",
            TargetKind.WildForageCrop => loc.terrainFeatures.TryGetValue(v, out var tf) && tf is HoeDirt hd && hd.crop != null && hd.crop.forageCrop.Value,
            TargetKind.BerryBush => loc.largeTerrainFeatures.Any(ltf => ltf is Bush b && b.Tile.ToPoint() == tile && IsHarvestableBush(b)),
            _ => false
        };
    }

    private bool HasAnyStackableWildTarget(GameLocation loc)
    {
        return FindNearestWildTarget(loc, Game1.player.TilePoint).HasValue;
    }

    private static bool CanAcceptWildTarget(GameLocation loc, Point tile, TargetKind kind)
    {
        if (InventoryHelper.HasFreeSlot())
            return true;

        return kind switch
        {
            TargetKind.GroundForage or TargetKind.WildForageCrop => InventoryHelper.CanAcceptGroundObject(loc, tile),
            TargetKind.BerryBush => CanAcceptBerryBushAt(loc, tile),
            TargetKind.DigSpot => false, // Random drops (artifacts/clay/books) require a free slot
            _ => false
        };
    }

    private static bool CanAcceptBerryBushAt(GameLocation loc, Point tile)
    {
        foreach (var ltf in loc.largeTerrainFeatures)
        {
            if (ltf is Bush bush && bush.Tile.ToPoint() == tile && IsHarvestableBush(bush))
            {
                string? id = bush.GetShakeOffItem();
                return !string.IsNullOrEmpty(id) && InventoryHelper.CanAcceptItemId(id, requiredQuality: null);
            }
        }
        return false;
    }

    private static bool IsHarvestableBush(Bush bush)
    {
        return bush.tileSheetOffset.Value == 1 && bush.inBloom() && !string.IsNullOrEmpty(bush.GetShakeOffItem());
    }

    private static void ShakeBushAt(GameLocation loc, Point tile)
    {
        foreach (var ltf in loc.largeTerrainFeatures)
        {
            if (ltf is Bush bush && bush.Tile.ToPoint() == tile && IsHarvestableBush(bush))
            {
                bush.performUseAction(bush.Tile);
                break;
            }
        }
    }

    private static int FindHoeSlot() => InventoryHelper.FindBestHoeSlot();
}
