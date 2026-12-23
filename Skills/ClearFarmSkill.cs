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
/// Dedicated Farm debris clearing skill:
/// Clears all weeds (harvesting Fiber reliably via native BeginUsingTool), twigs/fallen wood,
/// breakable stones, dead crops, and (when tool upgrade level suffices) stumps/logs/boulders
/// across the whole Farm or within a specified radius around the player/cabin.
/// Auto-deposits to general resource chests when inventory fills up and resumes automatically!
/// </summary>
public sealed class ClearFarmSkill : IBotTask
{
    private enum DebrisKind
    {
        Stone,
        Twig,
        Weed,
        DeadCrop,
        StumpOrLog,
        Boulder
    }

    private const int ActionCooldownTicks = 16;
    private const int MaxTicksPerTarget = 360;

    private readonly int _radius; // <= 0 means entire Farm
    private readonly HashSet<Point> _blacklisted = new();
    private readonly DebrisPickupHelper _debrisPicker = new();

    private TravelToLocationTask? _travel;
    private Point? _anchorTile;
    private Point? _currentTile;
    private DebrisKind _currentKind;
    private bool _pathStarted;
    private int _cooldownTicks;
    private int _targetTicks;
    private int _clearedCount;
    private bool _chestDetourAttempted;
    private bool _triedRetrieveTools;

    public string Name => "ClearFarm";
    public string Summary => _radius > 0
        ? $"清理农场杂物(半径{_radius}格：碎石/落木/杂草)"
        : "清理农场所有杂物(碎石/落木/杂草)";

    public ClearFarmSkill(int radius = 0)
    {
        _radius = Math.Max(0, radius);
    }

    public TaskTickResult Tick(BotContext ctx)
    {
        if (Game1.player == null || Game1.currentLocation == null || Game1.isWarping || Game1.globalFade || Game1.eventUp)
            return TaskTickResult.Running();

        if (ctx.Player.IsActionBusy || Game1.activeClickableMenu != null)
            return TaskTickResult.Running();

        // Smart stack-aware inventory check: only detour to chests when bag has NO free slot
        // AND cannot stack the drops (wood/stone/fiber/hardwood) of the debris we are clearing!
        bool canAcceptCurrent = _currentTile.HasValue
            ? CanAcceptDebrisDrop(_currentKind)
            : CanAcceptAnyCommonDebrisDrop();

        if (!canAcceptCurrent)
        {
            if (!_chestDetourAttempted)
            {
                _chestDetourAttempted = true;
                ctx.Notify("清理农场背包满了且产物无法堆叠，先存一下箱子再继续清！", false);
                ctx.Tasks.PushInterrupt(new ChestSkill("Farm", ChestDepositMode.General), ctx);
                return TaskTickResult.Running();
            }
            return TaskTickResult.Failed($"背包已满且无法继续存箱，已清理 {_clearedCount} 处杂物");
        }
        else
        {
            _chestDetourAttempted = false;
        }

        // Travel to Farm first
        if (!string.Equals(Game1.currentLocation.NameOrUniqueName, "Farm", StringComparison.OrdinalIgnoreCase))
        {
            _travel ??= new TravelToLocationTask("Farm");
            TaskTickResult nav = _travel.Tick(ctx);
            if (nav.State == TaskTickState.Failed)
                return TaskTickResult.Failed($"前往农场清理杂物失败: {nav.Message}");
            return TaskTickResult.Running();
        }
        _travel = null;

        Farm? farm = Game1.getFarm();
        if (farm == null)
            return TaskTickResult.Failed("农场地图不可用");

        if (!_anchorTile.HasValue)
            _anchorTile = Game1.player.TilePoint;

        // If any of our basic clearing tools (axe/pickaxe/scythe) is stored in our own personal chest, retrieve them once!
        if (!_triedRetrieveTools &&
            ((FindToolSlot<Axe>() < 0 && ctx.Memory.HasRecordedStoredTool("axe")) ||
             (FindToolSlot<Pickaxe>() < 0 && ctx.Memory.HasRecordedStoredTool("pickaxe")) ||
             (FindScytheOrWeaponSlot() < 0 && ctx.Memory.HasRecordedStoredTool("scythe"))))
        {
            _triedRetrieveTools = true;
            ctx.Notify("清理杂物前，我先回专属工具箱拿回自己的工具", false);
            ctx.Tasks.PushInterrupt(new ChestSkill(null, ChestDepositMode.RetrieveOwnTools), ctx);
            return TaskTickResult.Running();
        }

        if (_cooldownTicks > 0)
        {
            _cooldownTicks--;
            return TaskTickResult.Running();
        }

        // Validate current target still exists
        if (_currentTile.HasValue && !IsDebrisStillAt(farm, _currentTile.Value, _currentKind))
        {
            _clearedCount++;
            _currentTile = null;
            _pathStarted = false;
            _targetTicks = 0;
        }

        // Actively sweep up popped Wood / Stone / Fiber / Hardwood debris right after clearing a tile!
        if ((_debrisPicker.IsPickingUp || !_currentTile.HasValue) &&
            _debrisPicker.TryTickPickup(ctx, farm, scanRadiusTiles: 8.5f))
        {
            return TaskTickResult.Running();
        }

        // Pick nearest clearable debris we have the right tool for
        if (!_currentTile.HasValue)
        {
            var next = FindNearestClearableDebris(farm, Game1.player.TilePoint);
            if (!next.HasValue)
            {
                ctx.Pathfinder.Clear(ctx.Player);
                return TaskTickResult.Completed(_clearedCount > 0
                    ? $"农场杂物清理完毕！共清理了 {_clearedCount} 处碎石/落木/杂草"
                    : "农场已经很干净了，没有找到需要清理的杂物");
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
            _blacklisted.Add(target);
            _currentTile = null;
            _pathStarted = false;
            ctx.Pathfinder.Clear(ctx.Player);
            return TaskTickResult.Running();
        }

        // Walk adjacent to debris
        if (!TilePathfinder.IsAdjacent(Game1.player.TilePoint, target))
        {
            if (!_pathStarted || !ctx.Pathfinder.IsActive)
            {
                _pathStarted = true;
                if (!ctx.Pathfinder.StartPath(farm, target, adjacentOnly: true))
                {
                    _blacklisted.Add(target);
                    _currentTile = null;
                    _pathStarted = false;
                    return TaskTickResult.Running();
                }
            }

            if (ctx.Pathfinder.TickFollow(ctx.Player) == PathFollowStatus.StuckOrUnreachable)
            {
                _blacklisted.Add(target);
                _currentTile = null;
                _pathStarted = false;
            }
            return TaskTickResult.Running();
        }

        // Equip appropriate tool and strike using reliable native BeginUsingTool!
        ctx.Pathfinder.Clear(ctx.Player);
        int toolSlot = GetToolSlotForKind(_currentKind);
        if (toolSlot < 0)
        {
            _blacklisted.Add(target);
            _currentTile = null;
            return TaskTickResult.Running();
        }

        ctx.Player.SelectToolSlot(toolSlot);
        ctx.Player.UseToolTowards(target);
        _cooldownTicks = ActionCooldownTicks;
        return TaskTickResult.Running();
    }

    public void OnSuspend(BotContext ctx)
    {
        _pathStarted = false;
        _debrisPicker.ClearActiveOnly();
        _travel?.OnSuspend(ctx);
        ctx.Pathfinder.Clear(ctx.Player);
    }

    private (Point Tile, DebrisKind Kind)? FindNearestClearableDebris(Farm farm, Point origin)
    {
        int axeSlot = FindToolSlot<Axe>();
        int pickSlot = FindToolSlot<Pickaxe>();
        int scytheSlot = FindScytheOrWeaponSlot();

        int axeLevel = axeSlot >= 0 ? ((Tool)Game1.player.Items[axeSlot]!).UpgradeLevel : -1;
        int pickLevel = pickSlot >= 0 ? ((Tool)Game1.player.Items[pickSlot]!).UpgradeLevel : -1;

        Point? bestTile = null;
        DebrisKind bestKind = DebrisKind.Weed;
        int bestDist = int.MaxValue;

        void Consider(Point p, DebrisKind kind)
        {
            if (_blacklisted.Contains(p))
                return;
            if (_radius > 0 && _anchorTile.HasValue)
            {
                if (Math.Abs(p.X - _anchorTile.Value.X) > _radius || Math.Abs(p.Y - _anchorTile.Value.Y) > _radius)
                    return;
            }

            int dist = Math.Abs(p.X - origin.X) + Math.Abs(p.Y - origin.Y);
            if (dist < bestDist)
            {
                bestDist = dist;
                bestTile = p;
                bestKind = kind;
            }
        }

        // 1. Objects: Stones, Twigs, Weeds
        foreach (var kv in farm.objects.Pairs)
        {
            SObject? obj = kv.Value;
            if (obj == null)
                continue;

            Point p = kv.Key.ToPoint();
            if (obj.IsWeeds() && scytheSlot >= 0)
                Consider(p, DebrisKind.Weed);
            else if (obj.IsTwig() && axeSlot >= 0)
                Consider(p, DebrisKind.Twig);
            else if (obj.IsBreakableStone() && pickSlot >= 0)
                Consider(p, DebrisKind.Stone);
        }

        // 2. Dead crops on HoeDirt
        if (scytheSlot >= 0)
        {
            foreach (var kv in farm.terrainFeatures.Pairs)
            {
                if (kv.Value is HoeDirt hd && hd.crop != null && hd.crop.dead.Value)
                    Consider(kv.Key.ToPoint(), DebrisKind.DeadCrop);
            }
        }

        // 3. ResourceClumps (Large Stump = 600 needs Copper Axe Lv1, Hollow Log = 602 needs Steel Axe Lv2, Boulder = 672 needs Steel Pickaxe Lv2)
        foreach (var clump in farm.resourceClumps)
        {
            if (clump == null)
                continue;
            Point p = clump.Tile.ToPoint();
            int idx = clump.parentSheetIndex.Value;

            if (idx == ResourceClump.stumpIndex && axeLevel >= 1)
                Consider(p, DebrisKind.StumpOrLog);
            else if (idx == ResourceClump.hollowLogIndex && axeLevel >= 2)
                Consider(p, DebrisKind.StumpOrLog);
            else if (idx == ResourceClump.boulderIndex && pickLevel >= 2)
                Consider(p, DebrisKind.Boulder);
        }

        return bestTile.HasValue ? (bestTile.Value, bestKind) : null;
    }

    private static bool IsDebrisStillAt(Farm farm, Point tile, DebrisKind kind)
    {
        Vector2 v = new(tile.X, tile.Y);
        return kind switch
        {
            DebrisKind.Weed => farm.objects.TryGetValue(v, out var o) && o != null && o.IsWeeds(),
            DebrisKind.Twig => farm.objects.TryGetValue(v, out var o) && o != null && o.IsTwig(),
            DebrisKind.Stone => farm.objects.TryGetValue(v, out var o) && o != null && o.IsBreakableStone(),
            DebrisKind.DeadCrop => farm.terrainFeatures.TryGetValue(v, out var tf) && tf is HoeDirt hd && hd.crop != null && hd.crop.dead.Value,
            DebrisKind.StumpOrLog or DebrisKind.Boulder => farm.resourceClumps.Any(c => c != null && c.occupiesTile(tile.X, tile.Y)),
            _ => false
        };
    }

    private static bool CanAcceptDebrisDrop(DebrisKind kind)
    {
        if (InventoryHelper.HasFreeSlot())
            return true;

        return kind switch
        {
            DebrisKind.DeadCrop => true, // Drops nothing
            DebrisKind.Stone or DebrisKind.Boulder => InventoryHelper.CanAcceptItemId("390"),
            DebrisKind.Twig => InventoryHelper.CanAcceptItemId("388"),
            DebrisKind.StumpOrLog => InventoryHelper.CanAcceptItemId("709"),
            DebrisKind.Weed => InventoryHelper.CanAcceptItemId("771"),
            _ => false
        };
    }

    private static bool CanAcceptAnyCommonDebrisDrop()
    {
        return InventoryHelper.CanAcceptAnyItemId(0, "388", "390", "771", "709");
    }

    private static int GetToolSlotForKind(DebrisKind kind) => kind switch
    {
        DebrisKind.Stone or DebrisKind.Boulder => FindToolSlot<Pickaxe>(),
        DebrisKind.Twig or DebrisKind.StumpOrLog => FindToolSlot<Axe>(),
        DebrisKind.Weed or DebrisKind.DeadCrop => FindScytheOrWeaponSlot(),
        _ => -1
    };

    private static int FindToolSlot<TTool>() where TTool : Tool => InventoryHelper.FindBestToolSlot<TTool>();

    private static int FindScytheOrWeaponSlot() => InventoryHelper.FindBestScytheOrWeaponSlot();
}
