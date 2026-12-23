using DeepSeekWorker.Core;
using DeepSeekWorker.Movement;
using Microsoft.Xna.Framework;
using StardewModdingAPI;
using StardewValley;
using StardewValley.Locations;
using StardewValley.Objects;
using StardewValley.TerrainFeatures;
using SObject = StardewValley.Object;

namespace DeepSeekWorker.Skills;

public enum MineSleepSpotKind
{
    MineBedFurniture, // A BedFurniture inside Mine lobby (e.g. if a mod permits placing beds in Mine!)
    MountainTent      // A native Stardew 1.6 Tent placed outside the Mine entrance on Mountain!
}

public readonly record struct MineSleepSpot(string LocationName, Point Tile, MineSleepSpotKind Kind);

/// <summary>
/// Mine-side sleeping helper & camp setup skill:
/// - In vanilla Stardew Valley 1.6, regular BedFurniture can only be placed indoors in FarmHouse/Cabin,
///   while the native outdoor sleeping item is the **Tent Kit (`(O)TentKit`)**, which can be pitched right
///   outside the Mine entrance on `Mountain` (waking up 2 seconds from the Mines next morning!).
/// - Also supports detecting any `BedFurniture` placed inside `Mine` lobby (if the user has a bed-anywhere mod)!
/// - When sleeping near the Mines (`ReturnHomeTask` / `SetupMineCampSkill`), automatically checks:
///   1) Existing Bed inside `Mine` lobby
///   2) Existing `Tent` outside Mine entrance on `Mountain`
///   3) Carrying `(O)TentKit` in inventory -> automatically pitches it outside the Mine entrance and sleeps in it!
/// </summary>
public static class MineCampHelper
{
    public const string TentKitQualifiedId = "(O)TentKit";
    public const string TentKitItemId = "TentKit";

    // Mine entrance on Mountain is around (54, 6); flat open camping strip nearby is around (45..58, 7..13)
    public static readonly Point MountainMineEntranceTile = new(54, 6);

    public static bool IsNearMines(GameLocation? loc)
    {
        if (loc == null) return false;
        return loc is MineShaft
            || string.Equals(loc.NameOrUniqueName, "Mine", StringComparison.OrdinalIgnoreCase)
            || string.Equals(loc.NameOrUniqueName, "Mountain", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Searches `Mine` lobby for a BedFurniture and `Mountain` near the Mine entrance for an existing Tent.
    /// </summary>
    public static MineSleepSpot? FindExistingMineSleepSpot()
    {
        // 1. Check Mine lobby for any BedFurniture (supports bed-anywhere mods!)
        GameLocation? mine = Game1.getLocationFromName("Mine");
        if (mine != null)
        {
            foreach (Furniture furn in mine.furniture)
            {
                if (furn is BedFurniture bed)
                    return new MineSleepSpot("Mine", bed.GetBedSpot(), MineSleepSpotKind.MineBedFurniture);
            }
        }

        // 2. Check Mountain for a pitched native 1.6 Tent near the Mine entrance!
        GameLocation? mountain = Game1.getLocationFromName("Mountain");
        if (mountain != null)
        {
            Point? bestTent = null;
            int bestDist = int.MaxValue;
            foreach (var kv in mountain.terrainFeatures.Pairs)
            {
                if (kv.Value is Tent)
                {
                    Point t = kv.Key.ToPoint();
                    int dist = Math.Abs(t.X - MountainMineEntranceTile.X) + Math.Abs(t.Y - MountainMineEntranceTile.Y);
                    if (dist < bestDist)
                    {
                        bestDist = dist;
                        bestTent = t;
                    }
                }
            }

            if (bestTent.HasValue)
                return new MineSleepSpot("Mountain", bestTent.Value, MineSleepSpotKind.MountainTent);
        }

        return null;
    }

    public static int FindTentKitSlot(Farmer? p)
    {
        if (p == null) return -1;
        for (int i = 0; i < p.Items.Count; i++)
        {
            Item? it = p.Items[i];
            if (it != null &&
                (string.Equals(it.QualifiedItemId, TentKitQualifiedId, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(it.ItemId, TentKitItemId, StringComparison.OrdinalIgnoreCase)))
            {
                return i;
            }
        }
        return -1;
    }

    public static Point? FindCampSpotOutsideMine(GameLocation mountain, SObject tentKit)
    {
        var (w, h) = TilePathfinder.GetMapSize(mountain);
        Point? best = null;
        int bestDist = int.MaxValue;

        for (int dx = -12; dx <= 12; dx++)
        {
            for (int dy = 1; dy <= 10; dy++)
            {
                Point p = new(MountainMineEntranceTile.X + dx, MountainMineEntranceTile.Y + dy);
                if (p.X < 2 || p.Y < 2 || p.X >= w - 2 || p.Y >= h - 2)
                    continue;

                // Don't block the exact mine door tile (54, 6) and immediately in front (54, 7)
                if (Math.Abs(p.X - MountainMineEntranceTile.X) <= 1 && p.Y <= MountainMineEntranceTile.Y + 1)
                    continue;

                Vector2 v = new(p.X, p.Y);
                if (tentKit.canBePlacedHere(mountain, v))
                {
                    int dist = Math.Abs(dx) + Math.Abs(dy);
                    if (dist < bestDist)
                    {
                        bestDist = dist;
                        best = p;
                    }
                }
            }
        }

        return best;
    }
}

/// <summary>
/// Dedicated task to set up a native 1.6 Tent Kit outside the Mine entrance (Mountain) so the AI
/// can sleep right at the Mines! Checks bag -> Farm chests -> CraftingRecipe("Tent Kit") (Foraging Lv8),
/// or provides clear multi-step instructions if Tent Kit isn't unlocked/available yet.
/// </summary>
public sealed class SetupMineCampSkill : IBotTask
{
    private enum Phase
    {
        CheckExistingOrSupplies,
        FetchTentKitFromFarm,
        TravelToMountain,
        MoveAndPitchTent
    }

    private Phase _phase = Phase.CheckExistingOrSupplies;
    private TravelToLocationTask? _travel;
    private Point? _sourceChestTile;
    private Point? _pitchTile;
    private bool _pathStarted;
    private bool _waitingForMutex;
    private int _mutexWaitTicks;

    public string Name => "SetupMineCamp";
    public string Summary => "去矿洞门口搭帐篷(矿洞就近睡觉点)";

    public TaskTickResult Tick(BotContext ctx)
    {
        if (Game1.player == null || Game1.currentLocation == null || Game1.isWarping || Game1.globalFade || Game1.eventUp)
            return TaskTickResult.Running();

        if (_waitingForMutex)
        {
            _mutexWaitTicks++;
            if (_mutexWaitTicks > 180)
                _waitingForMutex = false;
            return TaskTickResult.Running();
        }

        switch (_phase)
        {
            case Phase.CheckExistingOrSupplies:
                return TickCheckSupplies(ctx);

            case Phase.FetchTentKitFromFarm:
                return TickFetchFromFarm(ctx);

            case Phase.TravelToMountain:
                return TickTravelToMountain(ctx);

            case Phase.MoveAndPitchTent:
                return TickMoveAndPitchTent(ctx);
        }

        return TaskTickResult.Running();
    }

    public void OnSuspend(BotContext ctx)
    {
        _pathStarted = false;
        _waitingForMutex = false;
        _travel?.OnSuspend(ctx);
        ctx.Pathfinder.Clear(ctx.Player);
    }

    private TaskTickResult TickCheckSupplies(BotContext ctx)
    {
        MineSleepSpot? existing = MineCampHelper.FindExistingMineSleepSpot();
        if (existing.HasValue)
        {
            string kindZh = existing.Value.Kind == MineSleepSpotKind.MineBedFurniture ? "矿洞床铺" : "矿洞门口帐篷";
            return TaskTickResult.Completed($"矿洞附近已经有可用的{kindZh}（{LocationGraph.FormatDisplayName(existing.Value.LocationName)} ({existing.Value.Tile.X},{existing.Value.Tile.Y})），以后晚上在矿洞直接就能睡在那里！");
        }

        // 1. Already carrying TentKit?
        if (MineCampHelper.FindTentKitSlot(Game1.player) >= 0)
        {
            _phase = Phase.TravelToMountain;
            return TaskTickResult.Running();
        }

        // 2. Check if any Farm chest already has a TentKit!
        Farm? farm = Game1.getFarm();
        if (farm != null)
        {
            foreach (var kv in farm.objects.Pairs)
            {
                if (kv.Value is Chest c && c.playerChest.Value &&
                    c.GetItemsForPlayer().Any(it => it != null &&
                        (string.Equals(it.QualifiedItemId, MineCampHelper.TentKitQualifiedId, StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(it.ItemId, MineCampHelper.TentKitItemId, StringComparison.OrdinalIgnoreCase))))
                {
                    _sourceChestTile = kv.Key.ToPoint();
                    _phase = Phase.FetchTentKitFromFarm;
                    return TaskTickResult.Running();
                }
            }
        }

        // 3. Try native CraftingRecipe("Tent Kit") if unlocked (Foraging Lv 8: 10 Hardwood + 25 Fiber + 10 Cloth)
        if (Game1.player.craftingRecipes.ContainsKey("Tent Kit"))
        {
            var recipe = new CraftingRecipe("Tent Kit", isCookingRecipe: false);
            if (recipe.doesFarmerHaveIngredientsInInventory(null))
            {
                Item crafted = recipe.createItem();
                if (Game1.player.addItemToInventoryBool(crafted))
                {
                    recipe.consumeIngredients(null);
                    ctx.Notify("已用背包材料合成了【帐篷工具包】，现在去矿洞门口搭帐篷！", false);
                    _phase = Phase.TravelToMountain;
                    return TaskTickResult.Running();
                }
            }
        }

        // 4. Explain Stardew 1.6 rules clearly with multi-step options!
        string pfx = ctx.Config.TriggerPrefix;
        bool hasRecipe = Game1.player.craftingRecipes.ContainsKey("Tent Kit");
        return TaskTickResult.Failed(
            $"星露谷原版不能把普通床放进矿洞里，但支持在矿洞门口搭 1.6 原生【帐篷工具包(Tent Kit)】睡过夜（醒来就在矿洞口！）。" +
            $"人工介入方案：① {(hasRecipe ? "给我备好 10硬木+25纤维+10布料 放背包/箱子" : "采集8级解锁帐篷配方，或从奖券机/姜岛拿到【帐篷工具包】放进农场箱子")}，再发 {pfx} 矿洞搭帐篷 我就会自动去矿洞门口支好帐篷睡觉；" +
            $"② 或者找罗宾把我的联机小屋搬到农场最右上角靠近后山小路出口，5秒直达矿洞；" +
            $"③ 如果你们装了任意地点放床 Mod 在矿洞大厅放了床，我也会自动识别直接去矿洞床睡！");
    }

    private TaskTickResult TickFetchFromFarm(BotContext ctx)
    {
        if (!_sourceChestTile.HasValue)
        {
            _phase = Phase.CheckExistingOrSupplies;
            return TaskTickResult.Running();
        }

        if (!string.Equals(Game1.currentLocation.NameOrUniqueName, "Farm", StringComparison.OrdinalIgnoreCase))
        {
            _travel ??= new TravelToLocationTask("Farm");
            TaskTickResult nav = _travel.Tick(ctx);
            if (nav.State == TaskTickState.Failed)
                return TaskTickResult.Failed($"回农场拿帐篷工具包失败: {nav.Message}");
            return TaskTickResult.Running();
        }
        _travel = null;

        Point tile = _sourceChestTile.Value;
        if (!TilePathfinder.IsAdjacent(Game1.player.TilePoint, tile))
        {
            if (!_pathStarted)
            {
                _pathStarted = true;
                if (!ctx.Pathfinder.StartPath(Game1.currentLocation, tile, adjacentOnly: true))
                    return TaskTickResult.Failed("无法走到存放帐篷工具包的箱子旁");
            }
            if (ctx.Pathfinder.TickFollow(ctx.Player) == PathFollowStatus.StuckOrUnreachable)
                return TaskTickResult.Failed("前往帐篷箱子受阻");
            return TaskTickResult.Running();
        }

        ctx.Pathfinder.Clear(ctx.Player);
        if (Game1.currentLocation.objects.TryGetValue(new Vector2(tile.X, tile.Y), out SObject? o) && o is Chest chest)
        {
            _waitingForMutex = true;
            _mutexWaitTicks = 0;
            chest.GetMutex().RequestLock(
                acquired: () =>
                {
                    try
                    {
                        var items = chest.GetItemsForPlayer();
                        for (int i = 0; i < items.Count; i++)
                        {
                            Item? it = items[i];
                            if (it != null &&
                                (string.Equals(it.QualifiedItemId, MineCampHelper.TentKitQualifiedId, StringComparison.OrdinalIgnoreCase) ||
                                 string.Equals(it.ItemId, MineCampHelper.TentKitItemId, StringComparison.OrdinalIgnoreCase)))
                            {
                                Item one = it.getOne();
                                if (Game1.player.addItemToInventoryBool(one))
                                {
                                    it.Stack--;
                                    if (it.Stack <= 0) items[i] = null;
                                }
                                break;
                            }
                        }
                        chest.clearNulls();
                    }
                    finally
                    {
                        chest.GetMutex().ReleaseLock();
                        _waitingForMutex = false;
                        _phase = MineCampHelper.FindTentKitSlot(Game1.player) >= 0 ? Phase.TravelToMountain : Phase.CheckExistingOrSupplies;
                    }
                },
                failed: () => { _waitingForMutex = false; });
        }

        return TaskTickResult.Running();
    }

    private TaskTickResult TickTravelToMountain(BotContext ctx)
    {
        if (!string.Equals(Game1.currentLocation.NameOrUniqueName, "Mountain", StringComparison.OrdinalIgnoreCase))
        {
            _travel ??= new TravelToLocationTask("Mountain");
            TaskTickResult nav = _travel.Tick(ctx);
            if (nav.State == TaskTickState.Failed)
                return TaskTickResult.Failed($"前往矿洞门口(山脉)失败: {nav.Message}");
            return TaskTickResult.Running();
        }

        _travel = null;
        int slot = MineCampHelper.FindTentKitSlot(Game1.player);
        if (slot < 0 || Game1.player.Items[slot] is not SObject tentObj)
            return TaskTickResult.Failed("背包里没有帐篷工具包");

        _pitchTile = MineCampHelper.FindCampSpotOutsideMine(Game1.currentLocation, tentObj);
        if (!_pitchTile.HasValue)
            return TaskTickResult.Failed("矿洞门口附近没有找到可以支帐篷的空地（需要 3x2 干净草地/平地）");

        _pathStarted = false;
        _phase = Phase.MoveAndPitchTent;
        return TaskTickResult.Running();
    }

    private TaskTickResult TickMoveAndPitchTent(BotContext ctx)
    {
        if (!_pitchTile.HasValue)
        {
            _phase = Phase.TravelToMountain;
            return TaskTickResult.Running();
        }

        Point spot = _pitchTile.Value;
        if (!TilePathfinder.IsAdjacent(Game1.player.TilePoint, spot))
        {
            if (!_pathStarted)
            {
                _pathStarted = true;
                if (!ctx.Pathfinder.StartPath(Game1.currentLocation, spot, adjacentOnly: true))
                    return TaskTickResult.Failed("无法走到矿洞门口的搭帐篷空地");
            }
            if (ctx.Pathfinder.TickFollow(ctx.Player) == PathFollowStatus.StuckOrUnreachable)
                return TaskTickResult.Failed("前往矿洞门口搭帐篷点受阻");
            return TaskTickResult.Running();
        }

        ctx.Pathfinder.Clear(ctx.Player);
        int slot = MineCampHelper.FindTentKitSlot(Game1.player);
        if (slot < 0)
            return TaskTickResult.Failed("背包里的帐篷工具包不见了");

        ctx.Player.SelectToolSlot(slot);
        ctx.Player.FaceTile(spot);

        if (Game1.player.ActiveObject is SObject tentKit &&
            tentKit.placementAction(Game1.currentLocation, spot.X * Game1.tileSize, spot.Y * Game1.tileSize, Game1.player))
        {
            Game1.player.reduceActiveItemByOne();
            ctx.Player.TrySendEmote("happy", minCooldownSeconds: 2.0);
            return TaskTickResult.Completed($"已在矿洞门口 山脉(Mountain)({spot.X},{spot.Y}) 支好露营帐篷！晚上在矿洞可以直接睡帐篷，明早醒来秒进矿洞~");
        }

        return TaskTickResult.Failed("在矿洞门口支帐篷失败（可能是节日当天或地面被遮挡）");
    }
}
