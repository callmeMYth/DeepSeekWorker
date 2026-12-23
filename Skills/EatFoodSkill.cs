using DeepSeekWorker.Core;
using DeepSeekWorker.Movement;
using Microsoft.Xna.Framework;
using StardewModdingAPI;
using StardewValley;
using StardewValley.Locations;
using StardewValley.Objects;
using SObject = StardewValley.Object;

namespace DeepSeekWorker.Skills;

/// <summary>
/// Player-directed consumption skill: eats or drinks WHATEVER specific food/drink the player asks for
/// (e.g. "喝鳟鱼汤", "吃沙拉", "喝咖啡", "吃海草", "吃奶酪")—immediately from inventory OR fetched via NetMutex
/// from Farm/Home chests &amp; fridge! Optionally registers that food into the AI's persistent auto-diet whitelist.
/// </summary>
public sealed class EatFoodSkill : IBotTask
{
    private static readonly Dictionary<string, string> FoodAliasToItemId = new(StringComparer.OrdinalIgnoreCase)
    {
        // Drinks & Soups & Buff foods
        ["鳟鱼汤"] = "219",
        ["trout soup"] = "219",
        ["海草"] = "152",
        ["seaweed"] = "152",
        ["可乐"] = "167",
        ["joja可乐"] = "167",
        ["joja cola"] = "167",
        ["cola"] = "167",
        ["绿藻"] = "153",
        ["green algae"] = "153",
        ["白藻"] = "157",
        ["white algae"] = "157",
        ["咖啡"] = "395",
        ["coffee"] = "395",
        ["三倍浓缩咖啡"] = "253",
        ["浓缩咖啡"] = "253",
        ["triple shot espresso"] = "253",
        ["espresso"] = "253",
        ["沙拉"] = "196",
        ["salad"] = "196",
        ["奶酪"] = "424",
        ["cheese"] = "424",
        ["山羊奶酪"] = "426",
        ["羊奶酪"] = "426",
        ["goat cheese"] = "426",
        ["生鱼片"] = "227",
        ["sashimi"] = "227",
        ["海之菜肴"] = "242",
        ["dish o' the sea"] = "242",
        ["香辣鳗鱼"] = "226",
        ["spicy eel"] = "226",
        ["幸运午餐"] = "204",
        ["lucky lunch"] = "204",
        ["南瓜汤"] = "236",
        ["pumpkin soup"] = "236",
        ["矿工特供"] = "243",
        ["miner's treat"] = "243",
        ["蟹黄糕"] = "732",
        ["crab cakes"] = "732",
        ["海泡布丁"] = "265",
        ["seafoam pudding"] = "265",
        ["田园小吃"] = "206",
        ["field snack"] = "206",
        ["生命药水"] = "773",
        ["life elixir"] = "773",
        ["能量滋补水"] = "349",
        ["energy tonic"] = "349",
        ["绿茶"] = "614",
        ["green tea"] = "614",
        ["啤酒"] = "346",
        ["beer"] = "346",
        ["淡啤酒"] = "303",
        ["pale ale"] = "303",
        ["姜汁汽水"] = "903",
        ["ginger ale"] = "903",
        ["树莓"] = "296",
        ["美洲大树莓"] = "296",
        ["salmonberry"] = "296",
        ["黑莓"] = "410",
        ["blackberry"] = "410",
        ["大葱"] = "399",
        ["spring onion"] = "399",
        ["洞穴胡萝卜"] = "78",
        ["cave carrot"] = "78",
        ["紫蘑菇"] = "422",
        ["purple mushroom"] = "422",
        ["普通蘑菇"] = "404",
        ["common mushroom"] = "404"
    };

    private readonly string _foodQuery;
    private readonly int _targetCount;
    private readonly bool _addToAutoDiet;

    private TravelToLocationTask? _travel;
    private (string LocName, Point Tile)? _chestTarget;
    private bool _pathStarted;
    private bool _waitingMutex;
    private int _mutexTicks;
    private bool _searchedChests;
    private int _eatenCount;
    private string? _lastEatenDisplayName;
    private int _cooldownTicks;
    private bool _dietRegistered;

    public string Name => "EatFood";
    public string Summary => _targetCount > 1
        ? $"吃/喝【{_foodQuery}】x{_targetCount}"
        : $"吃/喝【{_foodQuery}】";

    public EatFoodSkill(string foodQuery, int count = 1, bool addToAutoDiet = false)
    {
        _foodQuery = string.IsNullOrWhiteSpace(foodQuery) ? "海草" : foodQuery.Trim();
        _targetCount = Math.Clamp(count, 1, 20);
        _addToAutoDiet = addToAutoDiet;
    }

    public TaskTickResult Tick(BotContext ctx)
    {
        if (Game1.player == null || Game1.currentLocation == null || Game1.isWarping || Game1.globalFade || Game1.eventUp)
            return TaskTickResult.Running();

        if (!_dietRegistered && _addToAutoDiet)
        {
            _dietRegistered = true;
            ctx.Memory.AddCustomAllowedFood(_foodQuery);
            RestockFoodSkill.SyncCustomAllowedFoods(ctx.Memory.GetCustomAllowedFoods());
        }

        if (_waitingMutex)
        {
            _mutexTicks++;
            if (_mutexTicks > 180)
            {
                _waitingMutex = false;
                _chestTarget = null;
                _pathStarted = false;
            }
            return TaskTickResult.Running();
        }

        if (Game1.player.isEating || ctx.Player.IsActionBusy || Game1.activeClickableMenu != null)
        {
            ctx.Player.StopMovement();
            return TaskTickResult.Running();
        }

        if (_cooldownTicks > 0)
        {
            _cooldownTicks--;
            return TaskTickResult.Running();
        }

        if (_eatenCount >= _targetCount)
        {
            string display = _lastEatenDisplayName ?? _foodQuery;
            string dietNote = _addToAutoDiet ? "（已加入自动饮食清单）" : string.Empty;
            return TaskTickResult.Completed(
                $"已吃/喝完【{display}】x{_eatenCount}{dietNote}（当前血量 {Game1.player.health}/{Game1.player.maxHealth}，体力 {(int)Game1.player.Stamina}/{Game1.player.MaxStamina}）");
        }

        // 1. Check inventory first -> eat/drink immediately on the spot!
        int bagSlot = FindMatchingEdibleSlotInBag(_foodQuery);
        if (bagSlot >= 0)
        {
            ctx.Pathfinder.Clear(ctx.Player);
            ctx.Player.StopMovement();
            if (!ctx.Player.SelectToolSlot(bagSlot))
                return TaskTickResult.Running();

            if (Game1.player.ActiveObject is SObject food && food.Edibility > 0)
            {
                _lastEatenDisplayName = food.DisplayName;
                Game1.player.mostRecentlyGrabbedItem = food;
                Game1.player.eatHeldObject();
                _eatenCount++;
                _cooldownTicks = 30;
                ctx.Monitor.Log($"[EatFoodSkill] Consumed requested '{food.DisplayName}' ({_eatenCount}/{_targetCount}).", LogLevel.Info);
                return TaskTickResult.Running();
            }
            return TaskTickResult.Running();
        }

        // 2. Not in bag -> search Farm/Home chests & fridges once to fetch it!
        if (!_chestTarget.HasValue)
        {
            if (!_searchedChests)
            {
                _searchedChests = true;
                _chestTarget = FindChestHoldingFood(_foodQuery, ctx.Memory);
            }

            if (!_chestTarget.HasValue)
            {
                if (_eatenCount > 0)
                {
                    return TaskTickResult.Completed($"已吃/喝【{_lastEatenDisplayName ?? _foodQuery}】x{_eatenCount}（背包和家里箱子已没有更多了）");
                }
                return TaskTickResult.Failed($"背包和家里箱子/冰箱里暂时没有找到可食用的【{_foodQuery}】");
            }
        }

        var (locName, tile) = _chestTarget.Value;
        if (!string.Equals(Game1.currentLocation.NameOrUniqueName, locName, StringComparison.OrdinalIgnoreCase))
        {
            _travel ??= new TravelToLocationTask(locName);
            TaskTickResult nav = _travel.Tick(ctx);
            if (nav.State == TaskTickState.Failed)
                return TaskTickResult.Failed($"去箱子拿【{_foodQuery}】失败: {nav.Message}");
            return TaskTickResult.Running();
        }
        _travel = null;

        GameLocation loc = Game1.currentLocation;
        if (!TilePathfinder.IsAdjacent(Game1.player.TilePoint, tile))
        {
            if (!_pathStarted || !ctx.Pathfinder.IsActive)
            {
                _pathStarted = true;
                if (!ctx.Pathfinder.StartPath(loc, tile, adjacentOnly: true))
                {
                    _chestTarget = null;
                    _pathStarted = false;
                    return TaskTickResult.Failed($"无法走到存放【{_foodQuery}】的箱子旁");
                }
            }

            if (ctx.Pathfinder.TickFollow(ctx.Player) == PathFollowStatus.StuckOrUnreachable)
            {
                _chestTarget = null;
                _pathStarted = false;
                return TaskTickResult.Failed($"前往存放【{_foodQuery}】的箱子被阻挡");
            }
            return TaskTickResult.Running();
        }

        ctx.Pathfinder.Clear(ctx.Player);
        ctx.Player.FaceTile(tile);

        Chest? chest = ResolveChestOrFridgeAt(loc, tile);
        if (chest == null)
        {
            _chestTarget = null;
            return TaskTickResult.Running();
        }

        int need = Math.Max(1, _targetCount - _eatenCount);
        _waitingMutex = true;
        _mutexTicks = 0;

        chest.GetMutex().RequestLock(
            acquired: () =>
            {
                try
                {
                    TakeMatchingFoodFromChest(chest, _foodQuery, need);
                }
                finally
                {
                    chest.GetMutex().ReleaseLock();
                    _waitingMutex = false;
                    _chestTarget = null;
                    _pathStarted = false;
                }
            },
            failed: () =>
            {
                _waitingMutex = false;
                _chestTarget = null;
                _pathStarted = false;
            });

        return TaskTickResult.Running();
    }

    public void OnSuspend(BotContext ctx)
    {
        _pathStarted = false;
        _waitingMutex = false;
        _travel?.OnSuspend(ctx);
        ctx.Pathfinder.Clear(ctx.Player);
    }

    public static bool MatchesFoodQuery(SObject? obj, string query)
    {
        if (obj == null || obj.Edibility <= 0 || string.IsNullOrWhiteSpace(query))
            return false;

        string q = query.Trim();

        if (FoodAliasToItemId.TryGetValue(q, out string? mappedId))
        {
            if (string.Equals(obj.ItemId, mappedId, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(obj.QualifiedItemId, $"(O){mappedId}", StringComparison.OrdinalIgnoreCase))
                return true;
        }

        if (string.Equals(obj.ItemId, q, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(obj.QualifiedItemId, q, StringComparison.OrdinalIgnoreCase))
            return true;

        if (!string.IsNullOrWhiteSpace(obj.DisplayName) &&
            obj.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase))
            return true;

        if (!string.IsNullOrWhiteSpace(obj.Name) &&
            obj.Name.Contains(q, StringComparison.OrdinalIgnoreCase))
            return true;

        return false;
    }

    private static int FindMatchingEdibleSlotInBag(string query)
    {
        Farmer? p = Game1.player;
        if (p == null)
            return -1;

        for (int i = 0; i < p.Items.Count; i++)
        {
            if (p.Items[i] is SObject obj && MatchesFoodQuery(obj, query))
                return i;
        }
        return -1;
    }

    private static (string LocName, Point Tile)? FindChestHoldingFood(string query, WorkerMemory? memory)
    {
        ChestRef? personalTool = memory?.GetPersonalToolChest();
        foreach (GameLocation loc in EnumerateStorageLocations())
        {
            string locName = loc.NameOrUniqueName;
            foreach (var kv in loc.objects.Pairs)
            {
                if (kv.Value is not Chest c || !c.playerChest.Value)
                    continue;
                Point tile = kv.Key.ToPoint();
                if (personalTool != null && personalTool.Matches(locName, tile))
                    continue;

                if (c.GetItemsForPlayer().Any(it => it is SObject o && MatchesFoodQuery(o, query)))
                    return (locName, tile);
            }

            if (loc is FarmHouse fh && fh.fridge.Value != null && fh.fridgePosition != Point.Zero &&
                fh.fridge.Value.GetItemsForPlayer().Any(it => it is SObject o && MatchesFoodQuery(o, query)))
            {
                return (locName, fh.fridgePosition);
            }
        }
        return null;
    }

    private static void TakeMatchingFoodFromChest(Chest chest, string query, int maxNeed)
    {
        Farmer? p = Game1.player;
        if (p == null)
            return;

        var items = chest.GetItemsForPlayer();
        int taken = 0;

        for (int i = 0; i < items.Count && taken < maxNeed; i++)
        {
            if (items[i] is not SObject obj || !MatchesFoodQuery(obj, query))
                continue;
            if (!InventoryHelper.CanAcceptItem(obj))
                continue;

            int qty = Math.Min(obj.Stack, maxNeed - taken);
            if (qty <= 0)
                break;

            if (qty >= obj.Stack)
            {
                if (p.addItemToInventoryBool(obj))
                {
                    items[i] = null;
                    taken += qty;
                }
            }
            else
            {
                Item split = obj.getOne();
                split.Stack = qty;
                if (split is SObject so)
                    so.Quality = obj.Quality;

                if (p.addItemToInventoryBool(split))
                {
                    obj.Stack -= qty;
                    taken += qty;
                }
            }
        }

        chest.clearNulls();
    }

    private static Chest? ResolveChestOrFridgeAt(GameLocation loc, Point tile)
    {
        if (loc.objects.TryGetValue(new Vector2(tile.X, tile.Y), out SObject? obj) && obj is Chest c && c.playerChest.Value)
            return c;
        if (loc is FarmHouse fh && fh.fridge.Value != null && fh.fridgePosition == tile)
            return fh.fridge.Value;
        return null;
    }

    private static IEnumerable<GameLocation> EnumerateStorageLocations()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (Game1.currentLocation != null && seen.Add(Game1.currentLocation.NameOrUniqueName))
            yield return Game1.currentLocation;

        Farm? farm = Game1.getFarm();
        if (farm != null && seen.Add(farm.NameOrUniqueName))
            yield return farm;

        string homeName = LocationGraph.GetPlayerHomeLocationName();
        GameLocation? home = Game1.getLocationFromName(homeName);
        if (home != null && seen.Add(home.NameOrUniqueName))
            yield return home;

        GameLocation? mainHouse = Game1.getLocationFromName("FarmHouse");
        if (mainHouse != null && seen.Add(mainHouse.NameOrUniqueName))
            yield return mainHouse;
    }
}
