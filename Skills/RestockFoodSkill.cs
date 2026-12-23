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
/// Autonomous food restocking skill:
/// Visits Farm chests (and own Cabin / FarmHouse fridge if accessible) to grab ONLY allowed rations:
/// Seaweed (152) and Joja Cola (167). NEVER eats or takes fish, crops, berries, mushrooms, or meals!
/// Strictly skips AI's Personal Tool Chest.
/// </summary>
public sealed class RestockFoodSkill : IBotTask
{
    public const int DefaultDesiredFoodItems = 18;
    public const int DefaultDesiredStaminaBudget = 220;

    public const string SeaweedItemId = "152";
    public const string JojaColaItemId = "167";

    // Default safe auto-rations: Seaweed (海草) and Joja Cola (Joja可乐).
    // Plus any player-approved custom foods synced dynamically from WorkerMemory!
    private static readonly Dictionary<string, int> PreferredFoodPriority = new(StringComparer.OrdinalIgnoreCase)
    {
        [SeaweedItemId] = 1000,  // Seaweed (海草)
        [JojaColaItemId] = 980   // Joja Cola (Joja可乐)
    };

    private static readonly object CustomDietLock = new();
    private static List<string> _customAllowedFoods = new();

    public static void SyncCustomAllowedFoods(IEnumerable<string>? items)
    {
        lock (CustomDietLock)
        {
            _customAllowedFoods = items == null
                ? new List<string>()
                : items.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }
    }

    private readonly int _targetFoodCount;
    private readonly int _targetStaminaBudget;
    private readonly Queue<(string LocationName, Point Tile)> _candidateChests = new();
    private readonly List<string> _takenSummary = new();

    private TravelToLocationTask? _travel;
    private (string LocationName, Point Tile)? _activeChest;
    private bool _pathStarted;
    private bool _waitingForMutex;
    private int _mutexWaitTicks;
    private bool _initialized;
    private int _takenCount;

    public string Name => "RestockFood";
    public string Summary => "回家里箱子补给海草/可乐";

    public RestockFoodSkill(int targetFoodCount = DefaultDesiredFoodItems, int targetStaminaBudget = DefaultDesiredStaminaBudget)
    {
        _targetFoodCount = Math.Max(4, targetFoodCount);
        _targetStaminaBudget = Math.Max(80, targetStaminaBudget);
    }

    public TaskTickResult Tick(BotContext ctx)
    {
        if (Game1.player == null || Game1.currentLocation == null || Game1.isWarping || Game1.globalFade || Game1.eventUp)
            return TaskTickResult.Running();

        if (_waitingForMutex)
        {
            _mutexWaitTicks++;
            if (_mutexWaitTicks > 180)
            {
                _waitingForMutex = false;
                _activeChest = null;
                _pathStarted = false;
            }
            return TaskTickResult.Running();
        }

        if (!_initialized)
        {
            _initialized = true;
            BuildCandidateFoodChests(ctx);
            if (_candidateChests.Count == 0)
                return TaskTickResult.Completed("家里箱子目前没有找到海草或可乐可补给");
        }

        if (HasEnoughFoodInBag(_targetFoodCount, _targetStaminaBudget))
        {
            return BuildResult();
        }

        if (!_activeChest.HasValue)
        {
            if (_candidateChests.Count == 0)
                return BuildResult();

            _activeChest = _candidateChests.Dequeue();
            _pathStarted = false;
            _travel = null;
        }

        var (locName, tile) = _activeChest.Value;

        if (!string.Equals(Game1.currentLocation.NameOrUniqueName, locName, StringComparison.OrdinalIgnoreCase))
        {
            _travel ??= new TravelToLocationTask(locName);
            TaskTickResult nav = _travel.Tick(ctx);
            if (nav.State == TaskTickState.Failed)
            {
                _travel = null;
                _activeChest = null;
                return TaskTickResult.Running();
            }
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
                    _activeChest = null;
                    _pathStarted = false;
                    return TaskTickResult.Running();
                }
            }

            if (ctx.Pathfinder.TickFollow(ctx.Player) == PathFollowStatus.StuckOrUnreachable)
            {
                _activeChest = null;
                _pathStarted = false;
            }
            return TaskTickResult.Running();
        }

        ctx.Pathfinder.Clear(ctx.Player);
        ctx.Player.FaceTile(tile);

        Chest? chest = ResolveChestOrFridgeAt(loc, tile);
        if (chest == null)
        {
            _activeChest = null;
            return TaskTickResult.Running();
        }

        _waitingForMutex = true;
        _mutexWaitTicks = 0;

        chest.GetMutex().RequestLock(
            acquired: () =>
            {
                try
                {
                    TakeBestFoodFromChest(chest);
                }
                finally
                {
                    chest.GetMutex().ReleaseLock();
                    _waitingForMutex = false;
                    _activeChest = null;
                    _pathStarted = false;
                }
            },
            failed: () =>
            {
                _waitingForMutex = false;
                _activeChest = null;
                _pathStarted = false;
            });

        return TaskTickResult.Running();
    }

    public void OnSuspend(BotContext ctx)
    {
        _pathStarted = false;
        _waitingForMutex = false;
        _travel?.OnSuspend(ctx);
        ctx.Pathfinder.Clear(ctx.Player);
    }

    private TaskTickResult BuildResult()
    {
        if (_takenCount > 0)
        {
            string itemsTxt = string.Join("、", _takenSummary.Take(4));
            return TaskTickResult.Completed($"已从家里箱子补给海草/可乐共 {_takenCount} 份（{itemsTxt}）！");
        }

        return TaskTickResult.Completed("已检查家里箱子，当前背包海草/可乐已尽量备好");
    }

    /// <summary>
    /// Fast read-only check: does the player's bag already have sufficient food items & stamina budget?
    /// </summary>
    public static bool HasEnoughFoodInBag(int minItems = 8, int minStaminaTotal = 160)
    {
        Farmer? p = Game1.player;
        if (p == null) return false;

        int count = 0;
        int totalStamina = 0;
        foreach (Item? item in p.Items)
        {
            if (item is SObject obj && IsPracticalFood(obj))
            {
                count += obj.Stack;
                totalStamina += Math.Max(0, obj.staminaRecoveredOnConsumption()) * obj.Stack;
            }
        }
        return count >= minItems || totalStamina >= minStaminaTotal;
    }

    /// <summary>
    /// Fast read-only scan: does ANY accessible chest on Farm or in Home/FarmHouse hold Seaweed/Algae/practical food?
    /// </summary>
    public static bool HasFoodAvailableAtHome(WorkerMemory? memory)
    {
        foreach (var loc in EnumerateHomeStorageLocations())
        {
            string locName = loc.NameOrUniqueName;
            ChestRef? personalTool = memory?.GetPersonalToolChest();
            foreach (var kv in loc.objects.Pairs)
            {
                if (kv.Value is not Chest c || !c.playerChest.Value) continue;
                if (personalTool != null && personalTool.Matches(locName, kv.Key.ToPoint())) continue;

                if (c.GetItemsForPlayer().Any(it => it is SObject o && IsPracticalFood(o)))
                    return true;
            }

            if (loc is FarmHouse fh && fh.fridge.Value != null &&
                fh.fridge.Value.GetItemsForPlayer().Any(it => it is SObject o && IsPracticalFood(o)))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Single source of truth for what the AI is allowed to eat/drink automatically or reserve as rations:
    /// Default safe list = Seaweed (152) + Joja Cola (167), PLUS any foods explicitly allowed by the player
    /// (e.g. Trout Soup / Salad / Cheese). Never automatically eats unapproved fish!
    /// </summary>
    public static bool IsAllowedConsumptionFood(SObject? obj)
    {
        if (obj == null || obj.Edibility <= 0)
            return false;

        if (obj.ItemId is SeaweedItemId or JojaColaItemId)
            return true;

        if (string.Equals(obj.QualifiedItemId, "(O)152", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(obj.QualifiedItemId, "(O)167", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        List<string> custom;
        lock (CustomDietLock)
            custom = _customAllowedFoods;

        if (custom.Count > 0)
        {
            foreach (string entry in custom)
            {
                if (EatFoodSkill.MatchesFoodQuery(obj, entry))
                    return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Priority score for allowed consumption items (Player-approved foods = 1050, Seaweed = 1000, Joja Cola = 980, others = -1).
    /// </summary>
    public static int GetFoodPriorityScore(SObject obj)
    {
        if (!IsAllowedConsumptionFood(obj))
            return -1;

        if (PreferredFoodPriority.TryGetValue(obj.ItemId, out int fixedScore))
            return fixedScore;

        // Player explicitly added this food to allowed diet -> prioritize slightly above plain Seaweed when healing!
        return 1050 + Math.Min(150, obj.healthRecoveredOnConsumption() + obj.staminaRecoveredOnConsumption());
    }

    public static bool IsPracticalFood(SObject obj) => IsAllowedConsumptionFood(obj);

    private void BuildCandidateFoodChests(BotContext ctx)
    {
        _candidateChests.Clear();
        ChestRef? personalTool = ctx.Memory.GetPersonalToolChest();
        var scored = new List<(string Loc, Point Tile, int Score)>();

        foreach (GameLocation loc in EnumerateHomeStorageLocations())
        {
            string locName = loc.NameOrUniqueName;

            foreach (var kv in loc.objects.Pairs)
            {
                if (kv.Value is not Chest c || !c.playerChest.Value)
                    continue;
                Point tile = kv.Key.ToPoint();
                if (personalTool != null && personalTool.Matches(locName, tile))
                    continue;

                int bestFoodScore = -1;
                foreach (Item? it in c.GetItemsForPlayer())
                {
                    if (it is SObject o)
                    {
                        int sc = GetFoodPriorityScore(o);
                        if (sc > bestFoodScore) bestFoodScore = sc;
                    }
                }

                if (bestFoodScore > 0)
                {
                    // Prefer Farm outdoor chests slightly over walking indoors if equally good
                    int locBonus = string.Equals(locName, "Farm", StringComparison.OrdinalIgnoreCase) ? 60 : 0;
                    scored.Add((locName, tile, bestFoodScore + locBonus));
                }
            }

            // Also check FarmHouse / Cabin fridge!
            if (loc is FarmHouse fh && fh.fridge.Value != null && fh.fridgePosition != Point.Zero)
            {
                int bestFridgeScore = -1;
                foreach (Item? it in fh.fridge.Value.GetItemsForPlayer())
                {
                    if (it is SObject o)
                    {
                        int sc = GetFoodPriorityScore(o);
                        if (sc > bestFridgeScore) bestFridgeScore = sc;
                    }
                }
                if (bestFridgeScore > 0)
                    scored.Add((locName, fh.fridgePosition, bestFridgeScore));
            }
        }

        scored.Sort((a, b) => b.Score.CompareTo(a.Score));
        foreach (var entry in scored.Take(6))
            _candidateChests.Enqueue((entry.Loc, entry.Tile));
    }

    private void TakeBestFoodFromChest(Chest chest)
    {
        Farmer? p = Game1.player;
        if (p == null) return;

        var items = chest.GetItemsForPlayer();
        var foodIndices = new List<(int Index, SObject Obj, int Score)>();

        for (int i = 0; i < items.Count; i++)
        {
            if (items[i] is SObject o)
            {
                int sc = GetFoodPriorityScore(o);
                if (sc > 0)
                    foodIndices.Add((i, o, sc));
            }
        }

        foodIndices.Sort((a, b) => b.Score.CompareTo(a.Score));

        foreach (var (idx, obj, _) in foodIndices)
        {
            if (HasEnoughFoodInBag(_targetFoodCount, _targetStaminaBudget))
                break;

            if (!InventoryHelper.CanAcceptItem(obj))
                continue;

            int need = Math.Max(1, _targetFoodCount - CountBagFoodItems());
            int takeQty = Math.Min(obj.Stack, Math.Min(need, 20));
            if (takeQty <= 0)
                break;

            if (takeQty >= obj.Stack)
            {
                if (p.addItemToInventoryBool(obj))
                {
                    items[idx] = null;
                    _takenCount += takeQty;
                    _takenSummary.Add($"{obj.DisplayName}x{takeQty}");
                }
            }
            else
            {
                Item split = obj.getOne();
                split.Stack = takeQty;
                if (split is SObject splitObj)
                    splitObj.Quality = obj.Quality;

                if (p.addItemToInventoryBool(split))
                {
                    obj.Stack -= takeQty;
                    _takenCount += takeQty;
                    _takenSummary.Add($"{obj.DisplayName}x{takeQty}");
                }
            }
        }

        chest.clearNulls();
    }

    private static int CountBagFoodItems()
    {
        Farmer? p = Game1.player;
        if (p == null) return 0;
        int sum = 0;
        foreach (Item? it in p.Items)
        {
            if (it is SObject o && IsPracticalFood(o))
                sum += o.Stack;
        }
        return sum;
    }

    private static Chest? ResolveChestOrFridgeAt(GameLocation loc, Point tile)
    {
        if (loc.objects.TryGetValue(new Vector2(tile.X, tile.Y), out SObject? o) && o is Chest c && c.playerChest.Value)
            return c;

        if (loc is FarmHouse fh && fh.fridgePosition == tile)
            return fh.fridge.Value;

        return null;
    }

    private static IEnumerable<GameLocation> EnumerateHomeStorageLocations()
    {
        Farm? farm = Game1.getFarm();
        if (farm != null)
            yield return farm;

        string homeName = LocationGraph.GetPlayerHomeLocationName();
        GameLocation? home = Game1.getLocationFromName(homeName);
        if (home != null)
            yield return home;

        if (!string.Equals(homeName, "FarmHouse", StringComparison.OrdinalIgnoreCase))
        {
            GameLocation? mainHouse = Game1.getLocationFromName("FarmHouse");
            if (mainHouse != null)
                yield return mainHouse;
        }
    }
}
