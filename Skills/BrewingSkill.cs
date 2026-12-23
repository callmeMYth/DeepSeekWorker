using DeepSeekWorker.Core;
using DeepSeekWorker.Movement;
using Microsoft.Xna.Framework;
using StardewModdingAPI;
using StardewValley;
using StardewValley.Buildings;
using StardewValley.Objects;
using SObject = StardewValley.Object;

namespace DeepSeekWorker.Skills;

/// <summary>
/// Full autonomous Artisan Brewing & Processing money-making skill ("晾酒/酿酒/工匠加工"):
/// 1. Allocates or reuses the AI's dedicated Independent Workshop Sub-Zone on the Farm.
/// 2. Optionally clears workshop debris, crafts unlocked artisan machines natively via <see cref="CraftingRecipe"/>
///    (Keg -> Preserves Jar -> Mayonnaise Machine -> Cheese Press -> Dehydrator, pulling materials safely from general chests
///    via <c>NetMutex</c> when available), and places them in neat walkable aisle columns inside the independent zone!
/// 3. Harvests all ready artisan goods (Wine, Pale Ale, Beer, Juice, Jelly, Pickles, Mayonnaise, Cheese, Dried Fruit)
///    via native <c>checkForAction</c>.
/// 4. Pulls eligible raw fruits/crops/hops/wheat/eggs/milk from Crop/Farm chests (safely via <c>NetMutex</c>, never touching
///    personal tool chests or rare valuables) and fills idle machines using 1.6 native <c>performObjectDropInAction</c>.
/// 5. Ships finished artisan goods via the Farm <see cref="ShippingBin"/> for high profit and optionally adds itself
///    to the AI's persistent <see cref="WorkerMemory"/> daily schedule!
/// </summary>
public sealed class BrewingSkill : IBotTask
{
    private enum Phase
    {
        TravelToFarm,
        ClearWorkshopDebris,
        CraftMachinesIfPossible,
        PlaceMachinesInZone,
        HarvestReadyMachines,
        PullInputsFromChests,
        LoadIdleMachines,
        ShipProducts,
        Done
    }

    private sealed record MachineSpec(string RecipeName, string DisplayNameZh, string QualifiedItemId);

    private static readonly MachineSpec[] SupportedMachines =
    {
        new("Keg", "小桶(酿酒)", "(BC)12"),
        new("Preserves Jar", "腌菜桶(果酱/腌菜)", "(BC)15"),
        new("Mayonnaise Machine", "蛋黄酱机", "(BC)24"),
        new("Cheese Press", "芝士压榨机", "(BC)16"),
        new("Dehydrator", "烘干机(果干)", "(BC)Dehydrator")
    };

    private static readonly HashSet<string> SupportedMachineQIds = new(StringComparer.OrdinalIgnoreCase)
    {
        "(BC)12",          // Keg
        "(BC)15",          // Preserves Jar
        "(BC)24",          // Mayonnaise Machine
        "(BC)16",          // Cheese Press
        "(BC)Dehydrator",  // Dehydrator (1.6)
        "(BC)163"          // Cask
    };

    private static readonly HashSet<string> SupportedMachineNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Keg", "Preserves Jar", "Mayonnaise Machine", "Cheese Press", "Dehydrator", "Cask"
    };

    // Never pull ultra-rare items, quest items, or cheap reserve food like Seaweed/Algae for artisan processing
    private static readonly HashSet<string> ForbiddenInputItemIds = new(StringComparer.OrdinalIgnoreCase)
    {
        "74",  // Prismatic Shard
        "152", "153", "157", // Seaweed, Green Algae, White Algae (keep as mining rations!)
        "417", // Sweet Gem Berry (cannot be kegged/jarred)
        "797", "166", "373"  // Pearl, Treasure Chest, Golden Pumpkin
    };

    private readonly bool _setupMachines;
    private readonly int _targetMachines;
    private readonly bool _sellProducts;
    private readonly bool _registerInSchedule;
    private readonly HashSet<Point> _skippedTiles = new();
    private readonly HashSet<Point> _visitedInputChests = new();
    private readonly HashSet<Point> _visitedMaterialChests = new();

    private Phase _phase = Phase.TravelToFarm;
    private TravelToLocationTask? _travel;
    private FarmZoneArea? _zone;
    private Point? _currentTile;
    private int _pendingToolSlot = -1;
    private bool _pathStarted;
    private int _cooldownTicks;
    private bool _doneWorkshopClear;
    private bool _doneCraftingCheck;
    private bool _workbenchCraftDelegated;
    private bool _donePullInputs;
    private bool _pulledMaterialsOnce;
    private int _placedCount;
    private int _craftedCount;
    private int _harvestedCount;
    private int _loadedCount;
    private int _shippedGold;
    private string? _setupAdvisoryNote;

    public string Name => "Brewing";
    public string Summary => _setupMachines
        ? $"去独立工坊区建立并运营酿酒/工匠加工(目标{_targetMachines}台机器)"
        : "去农场巡检酿酒/工匠机器(收成品/续料/出货)";

    public BrewingSkill(
        bool setupMachines = true,
        int targetMachines = 4,
        bool sellProducts = true,
        bool registerInSchedule = false)
    {
        _setupMachines = setupMachines;
        _targetMachines = Math.Clamp(targetMachines, 1, 20);
        _sellProducts = sellProducts;
        _registerInSchedule = registerInSchedule;
    }

    public TaskTickResult Tick(BotContext ctx)
    {
        if (Game1.player == null || Game1.currentLocation == null || Game1.isWarping || Game1.globalFade || Game1.eventUp)
            return TaskTickResult.Running();

        if (Game1.player.UsingTool || Game1.activeClickableMenu != null)
            return TaskTickResult.Running();

        if (_cooldownTicks > 0)
        {
            _cooldownTicks--;
            return TaskTickResult.Running();
        }

        switch (_phase)
        {
            case Phase.TravelToFarm:
                return TickTravelToFarm(ctx);
            case Phase.ClearWorkshopDebris:
                return TickClearWorkshopDebris(ctx);
            case Phase.CraftMachinesIfPossible:
                return TickCraftMachinesIfPossible(ctx);
            case Phase.PlaceMachinesInZone:
                return TickPlaceMachinesInZone(ctx);
            case Phase.HarvestReadyMachines:
                return TickHarvestReadyMachines(ctx);
            case Phase.PullInputsFromChests:
                return TickPullInputsFromChests(ctx);
            case Phase.LoadIdleMachines:
                return TickLoadIdleMachines(ctx);
            case Phase.ShipProducts:
                return TickShipProducts(ctx);
            case Phase.Done:
                return BuildFinalResult(ctx);
        }

        return TaskTickResult.Running();
    }

    public void OnSuspend(BotContext ctx)
    {
        _pathStarted = false;
        _travel?.OnSuspend(ctx);
        ctx.Pathfinder.Clear(ctx.Player);
    }

    private TaskTickResult TickTravelToFarm(BotContext ctx)
    {
        if (!string.Equals(Game1.currentLocation.NameOrUniqueName, "Farm", StringComparison.OrdinalIgnoreCase))
        {
            _travel ??= new TravelToLocationTask("Farm");
            TaskTickResult nav = _travel.Tick(ctx);
            if (nav.State == TaskTickState.Failed)
                return TaskTickResult.Failed($"回农场酿酒/加工失败: {nav.Message}");
            return TaskTickResult.Running();
        }

        _travel = null;
        Farm? farm = Game1.getFarm();
        if (farm == null)
            return TaskTickResult.Failed("农场地图不可用");

        _zone = IndependentZoneHelper.EnsureIndependentZone(farm, ctx.Memory, ctx.Monitor);
        _currentTile = null;
        _pathStarted = false;
        _skippedTiles.Clear();

        if (_setupMachines && !_doneCraftingCheck)
            _phase = Phase.CraftMachinesIfPossible;
        else if (FindMachineItemSlotInBag(Game1.player) >= 0)
            _phase = !_doneWorkshopClear ? Phase.ClearWorkshopDebris : Phase.PlaceMachinesInZone;
        else
            _phase = Phase.HarvestReadyMachines;

        return TaskTickResult.Running();
    }

    private TaskTickResult TickCraftMachinesIfPossible(BotContext ctx)
    {
        Farm? farm = Game1.getFarm();
        if (farm == null || Game1.currentLocation != farm)
        {
            _phase = Phase.TravelToFarm;
            return TaskTickResult.Running();
        }

        int existingOnFarm = CountArtisanMachinesOnFarm(farm);
        int inBag = CountArtisanMachineItemsInBag(Game1.player);

        if (existingOnFarm + inBag >= _targetMachines)
        {
            _doneCraftingCheck = true;
            _phase = inBag > 0 ? Phase.ClearWorkshopDebris : Phase.HarvestReadyMachines;
            return TaskTickResult.Running();
        }

        // Determine unlocked recipes in profitability order (prioritize Mayonnaise Machine too if Farm has Coops!)
        var unlockedSpecs = GetPrioritizedUnlockedSpecs();
        if (unlockedSpecs.Count == 0)
        {
            _doneCraftingCheck = true;
            _setupAdvisoryNote = $"当前耕种Lv{Game1.player.FarmingLevel}，尚未解锁蛋黄酱机(Lv2)/腌菜桶(Lv4)/小桶(Lv8)，先靠独立区种地升级解锁后即可自动造机器！";
            _phase = inBag > 0 ? Phase.ClearWorkshopDebris : Phase.HarvestReadyMachines;
            return TaskTickResult.Running();
        }

        // If a Workbench exists (Farm / Shed / Cabin / FarmHouse), delegate crafting to CraftItemSkill ONCE
        // so it uses the Workbench's 3x3 linked material chests natively and places the crafted machine straight into our workshop!
        if (!_workbenchCraftDelegated && CraftItemSkill.FindBestWorkbench(ctx.Memory, out _, out _, out _))
        {
            _workbenchCraftDelegated = true;
            int needNow = Math.Min(2, _targetMachines - (existingOnFarm + inBag));
            string topRecipe = unlockedSpecs[0].RecipeName;
            ctx.Monitor.Log($"[BrewingSkill] Delegating '{topRecipe}' x{needNow} to CraftItemSkill at Workbench.", LogLevel.Info);
            ctx.Tasks.PushInterrupt(new CraftItemSkill(topRecipe, needNow, deployToMoneyZone: true, autoGatherMissing: false), ctx);
            return TaskTickResult.Running();
        }

        // First try crafting directly from inventory
        int needMore = _targetMachines - (existingOnFarm + inBag);
        if (TryCraftMachinesFromInventory(unlockedSpecs, needMore, ctx) > 0)
        {
            inBag = CountArtisanMachineItemsInBag(Game1.player);
            if (existingOnFarm + inBag >= _targetMachines)
            {
                _doneCraftingCheck = true;
                _phase = Phase.ClearWorkshopDebris;
                return TaskTickResult.Running();
            }
        }

        // If still short on materials, visit general Farm chests once (via NetMutex) to pull wood/stone/bars/coal/oak resin!
        if (!_pulledMaterialsOnce)
        {
            Point? matChestTile = FindNextUsefulMaterialChest(farm, ctx.Memory, unlockedSpecs, _visitedMaterialChests);
            if (matChestTile.HasValue)
            {
                Point ct = matChestTile.Value;
                if (!TilePathfinder.IsAdjacent(Game1.player.TilePoint, ct))
                {
                    if (!_pathStarted || _currentTile != ct || !ctx.Pathfinder.IsActive)
                    {
                        _currentTile = ct;
                        _pathStarted = true;
                        if (!ctx.Pathfinder.StartPath(farm, ct, adjacentOnly: true))
                        {
                            _visitedMaterialChests.Add(ct);
                            _currentTile = null;
                            _pathStarted = false;
                            return TaskTickResult.Running();
                        }
                    }
                    if (ctx.Pathfinder.TickFollow(ctx.Player) == PathFollowStatus.StuckOrUnreachable)
                    {
                        _visitedMaterialChests.Add(ct);
                        _currentTile = null;
                        _pathStarted = false;
                    }
                    return TaskTickResult.Running();
                }

                ctx.Pathfinder.Clear(ctx.Player);
                _visitedMaterialChests.Add(ct);
                _currentTile = null;
                _pathStarted = false;

                if (farm.objects.TryGetValue(new Vector2(ct.X, ct.Y), out SObject? obj) && obj is Chest chest)
                {
                    PullMissingCraftingMaterialsSafely(chest, unlockedSpecs, Math.Max(1, _targetMachines - existingOnFarm - inBag));
                    TryCraftMachinesFromInventory(unlockedSpecs, Math.Max(1, _targetMachines - existingOnFarm - CountArtisanMachineItemsInBag(Game1.player)), ctx);
                }

                _cooldownTicks = 12;
                return TaskTickResult.Running();
            }

            _pulledMaterialsOnce = true;
        }

        _doneCraftingCheck = true;
        inBag = CountArtisanMachineItemsInBag(Game1.player);

        if (existingOnFarm + inBag == 0)
        {
            string names = string.Join("/", unlockedSpecs.Take(3).Select(s => s.DisplayNameZh));
            _setupAdvisoryNote = $"已解锁【{names}】，但当前背包与箱子材料暂不足以合成新机器（缺木头/石头/金属锭或橡树树脂）";
        }

        _phase = inBag > 0 ? Phase.ClearWorkshopDebris : Phase.HarvestReadyMachines;
        return TaskTickResult.Running();
    }

    private TaskTickResult TickClearWorkshopDebris(BotContext ctx)
    {
        Farm? farm = Game1.getFarm();
        if (farm == null || Game1.currentLocation != farm)
        {
            _phase = Phase.TravelToFarm;
            return TaskTickResult.Running();
        }

        if (_zone == null || Game1.player.Stamina <= 18f)
        {
            _doneWorkshopClear = true;
            _currentTile = null;
            _pendingToolSlot = -1;
            _pathStarted = false;
            _skippedTiles.Clear();
            _phase = Phase.PlaceMachinesInZone;
            return TaskTickResult.Running();
        }

        if (!_currentTile.HasValue || _pendingToolSlot < 0)
        {
            if (IndependentZoneHelper.FindNextDebrisInSubZone(
                    farm, _zone.BrewMinX, _zone.BrewMinY, _zone.BrewMaxX, _zone.BrewMaxY,
                    Game1.player.TilePoint, _skippedTiles, out Point debrisTile, out int slot))
            {
                _currentTile = debrisTile;
                _pendingToolSlot = slot;
                _pathStarted = false;
            }
            else
            {
                _doneWorkshopClear = true;
                _currentTile = null;
                _pendingToolSlot = -1;
                _pathStarted = false;
                _skippedTiles.Clear();
                _phase = Phase.PlaceMachinesInZone;
                return TaskTickResult.Running();
            }
        }

        Point tile = _currentTile.Value;
        if (!TilePathfinder.IsAdjacent(Game1.player.TilePoint, tile))
        {
            if (!_pathStarted || !ctx.Pathfinder.IsActive)
            {
                _pathStarted = true;
                if (!ctx.Pathfinder.StartPath(farm, tile, adjacentOnly: true))
                {
                    _skippedTiles.Add(tile);
                    _currentTile = null;
                    _pendingToolSlot = -1;
                    _pathStarted = false;
                    return TaskTickResult.Running();
                }
            }
            if (ctx.Pathfinder.TickFollow(ctx.Player) == PathFollowStatus.StuckOrUnreachable)
            {
                _skippedTiles.Add(tile);
                _currentTile = null;
                _pendingToolSlot = -1;
                _pathStarted = false;
            }
            return TaskTickResult.Running();
        }

        ctx.Pathfinder.Clear(ctx.Player);
        ctx.Player.SelectToolSlot(_pendingToolSlot);
        ctx.Player.UseToolTowards(tile);
        _cooldownTicks = 14;

        if (!farm.objects.ContainsKey(new Vector2(tile.X, tile.Y)) &&
            !farm.terrainFeatures.ContainsKey(new Vector2(tile.X, tile.Y)))
        {
            _currentTile = null;
            _pendingToolSlot = -1;
            _pathStarted = false;
        }
        return TaskTickResult.Running();
    }

    private TaskTickResult TickPlaceMachinesInZone(BotContext ctx)
    {
        Farm? farm = Game1.getFarm();
        if (farm == null || Game1.currentLocation != farm)
        {
            _phase = Phase.TravelToFarm;
            return TaskTickResult.Running();
        }

        int slot = FindMachineItemSlotInBag(Game1.player);
        if (slot < 0 || _zone == null || Game1.player.Items[slot] is not SObject machineItem)
        {
            _currentTile = null;
            _pathStarted = false;
            _skippedTiles.Clear();
            _phase = Phase.HarvestReadyMachines;
            return TaskTickResult.Running();
        }

        if (!_currentTile.HasValue)
        {
            Point? spot = IndependentZoneHelper.FindNextWorkshopMachineTile(farm, _zone, machineItem, _skippedTiles);
            if (!spot.HasValue)
            {
                _currentTile = null;
                _pathStarted = false;
                _skippedTiles.Clear();
                _phase = Phase.HarvestReadyMachines;
                return TaskTickResult.Running();
            }
            _currentTile = spot.Value;
            _pathStarted = false;
        }

        Point tile = _currentTile.Value;
        if (!TilePathfinder.IsAdjacent(Game1.player.TilePoint, tile))
        {
            if (!_pathStarted || !ctx.Pathfinder.IsActive)
            {
                _pathStarted = true;
                if (!ctx.Pathfinder.StartPath(farm, tile, adjacentOnly: true))
                {
                    _skippedTiles.Add(tile);
                    _currentTile = null;
                    _pathStarted = false;
                    return TaskTickResult.Running();
                }
            }
            if (ctx.Pathfinder.TickFollow(ctx.Player) == PathFollowStatus.StuckOrUnreachable)
            {
                _skippedTiles.Add(tile);
                _currentTile = null;
                _pathStarted = false;
            }
            return TaskTickResult.Running();
        }

        ctx.Pathfinder.Clear(ctx.Player);
        ctx.Player.SelectToolSlot(slot);
        ctx.Player.FaceTile(tile);

        if (Game1.player.ActiveObject is SObject activeMachine && IsSupportedArtisanMachine(activeMachine))
        {
            if (activeMachine.placementAction(farm, tile.X * Game1.tileSize, tile.Y * Game1.tileSize, Game1.player))
            {
                Game1.player.reduceActiveItemByOne();
                _placedCount++;
                ctx.Monitor.Log($"[BrewingSkill] Placed {activeMachine.DisplayName} in independent workshop at ({tile.X},{tile.Y}).", LogLevel.Info);
            }
            else
            {
                _skippedTiles.Add(tile);
            }
        }

        _currentTile = null;
        _pathStarted = false;
        _cooldownTicks = 14;
        return TaskTickResult.Running();
    }

    private TaskTickResult TickHarvestReadyMachines(BotContext ctx)
    {
        Farm? farm = Game1.getFarm();
        if (farm == null || Game1.currentLocation != farm)
        {
            _phase = Phase.TravelToFarm;
            return TaskTickResult.Running();
        }

        if (!_currentTile.HasValue || !IsReadyArtisanMachineAt(farm, _currentTile.Value))
        {
            _currentTile = FindNearestReadyMachine(farm, Game1.player.TilePoint);
            _pathStarted = false;
        }

        if (!_currentTile.HasValue)
        {
            _skippedTiles.Clear();
            _pathStarted = false;
            _phase = HasIdleArtisanMachine(farm)
                ? (_donePullInputs ? Phase.LoadIdleMachines : Phase.PullInputsFromChests)
                : (_sellProducts ? Phase.ShipProducts : Phase.Done);
            return TaskTickResult.Running();
        }

        if (Game1.player.isInventoryFull())
        {
            _currentTile = null;
            _pathStarted = false;
            _phase = _sellProducts ? Phase.ShipProducts : Phase.Done;
            return TaskTickResult.Running();
        }

        Point tile = _currentTile.Value;
        if (!TilePathfinder.IsAdjacent(Game1.player.TilePoint, tile))
        {
            if (!_pathStarted || !ctx.Pathfinder.IsActive)
            {
                _pathStarted = true;
                if (!ctx.Pathfinder.StartPath(farm, tile, adjacentOnly: true))
                {
                    _skippedTiles.Add(tile);
                    _currentTile = null;
                    _pathStarted = false;
                    return TaskTickResult.Running();
                }
            }
            if (ctx.Pathfinder.TickFollow(ctx.Player) == PathFollowStatus.StuckOrUnreachable)
            {
                _skippedTiles.Add(tile);
                _currentTile = null;
                _pathStarted = false;
            }
            return TaskTickResult.Running();
        }

        ctx.Pathfinder.Clear(ctx.Player);
        ctx.Player.FaceTile(tile);
        if (farm.objects.TryGetValue(new Vector2(tile.X, tile.Y), out SObject? machine) && machine != null && machine.readyForHarvest.Value)
        {
            machine.checkForAction(Game1.player, justCheckingForActivity: false);
            _harvestedCount++;
            _cooldownTicks = 16;
        }

        _currentTile = null;
        _pathStarted = false;
        return TaskTickResult.Running();
    }

    private TaskTickResult TickPullInputsFromChests(BotContext ctx)
    {
        Farm? farm = Game1.getFarm();
        if (farm == null || Game1.currentLocation != farm)
        {
            _phase = Phase.TravelToFarm;
            return TaskTickResult.Running();
        }

        var idleMachines = GetIdleMachinesOnFarm(farm);
        if (idleMachines.Count == 0)
        {
            _donePullInputs = true;
            _phase = _sellProducts ? Phase.ShipProducts : Phase.Done;
            return TaskTickResult.Running();
        }

        // If bag already holds usable raw inputs for at least one idle machine, start loading right away!
        if (idleMachines.Any(pair => FindBestInputSlotForMachine(Game1.player, pair.Machine) >= 0))
        {
            _donePullInputs = true;
            _currentTile = null;
            _pathStarted = false;
            _phase = Phase.LoadIdleMachines;
            return TaskTickResult.Running();
        }

        if (Game1.player.freeSpotsInInventory() <= 0)
        {
            _donePullInputs = true;
            _phase = Phase.LoadIdleMachines;
            return TaskTickResult.Running();
        }

        Point? chestTile = FindNextInputChest(farm, ctx.Memory, idleMachines, _visitedInputChests);
        if (!chestTile.HasValue)
        {
            _donePullInputs = true;
            _phase = Phase.LoadIdleMachines;
            return TaskTickResult.Running();
        }

        Point ct = chestTile.Value;
        if (!TilePathfinder.IsAdjacent(Game1.player.TilePoint, ct))
        {
            if (!_pathStarted || _currentTile != ct || !ctx.Pathfinder.IsActive)
            {
                _currentTile = ct;
                _pathStarted = true;
                if (!ctx.Pathfinder.StartPath(farm, ct, adjacentOnly: true))
                {
                    _visitedInputChests.Add(ct);
                    _currentTile = null;
                    _pathStarted = false;
                    return TaskTickResult.Running();
                }
            }
            if (ctx.Pathfinder.TickFollow(ctx.Player) == PathFollowStatus.StuckOrUnreachable)
            {
                _visitedInputChests.Add(ct);
                _currentTile = null;
                _pathStarted = false;
            }
            return TaskTickResult.Running();
        }

        ctx.Pathfinder.Clear(ctx.Player);
        _visitedInputChests.Add(ct);
        _currentTile = null;
        _pathStarted = false;

        if (farm.objects.TryGetValue(new Vector2(ct.X, ct.Y), out SObject? obj) && obj is Chest chest)
        {
            PullBestInputsSafely(chest, idleMachines);
        }

        _cooldownTicks = 12;
        return TaskTickResult.Running();
    }

    private TaskTickResult TickLoadIdleMachines(BotContext ctx)
    {
        Farm? farm = Game1.getFarm();
        if (farm == null || Game1.currentLocation != farm)
        {
            _phase = Phase.TravelToFarm;
            return TaskTickResult.Running();
        }

        // Find nearest idle machine that matches an input currently in our bag
        Point? chosenTile = null;
        SObject? chosenMachine = null;
        int chosenSlot = -1;
        int bestScore = int.MaxValue;
        Point origin = Game1.player.TilePoint;

        foreach (var (tile, machine) in GetIdleMachinesOnFarm(farm))
        {
            if (_skippedTiles.Contains(tile))
                continue;
            int slot = FindBestInputSlotForMachine(Game1.player, machine);
            if (slot < 0)
                continue;

            int dist = Math.Abs(tile.X - origin.X) + Math.Abs(tile.Y - origin.Y);
            int zoneBonus = (_zone != null && _zone.ContainsBrewTile(tile)) ? -400 : 0;
            int score = dist + zoneBonus;
            if (score < bestScore)
            {
                bestScore = score;
                chosenTile = tile;
                chosenMachine = machine;
                chosenSlot = slot;
            }
        }

        if (!chosenTile.HasValue || chosenMachine == null || chosenSlot < 0)
        {
            _currentTile = null;
            _pathStarted = false;
            _phase = _sellProducts ? Phase.ShipProducts : Phase.Done;
            return TaskTickResult.Running();
        }

        Point target = chosenTile.Value;
        if (!TilePathfinder.IsAdjacent(Game1.player.TilePoint, target))
        {
            if (!_pathStarted || _currentTile != target || !ctx.Pathfinder.IsActive)
            {
                _currentTile = target;
                _pathStarted = true;
                if (!ctx.Pathfinder.StartPath(farm, target, adjacentOnly: true))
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
        ctx.Player.FaceTile(target);
        ctx.Player.SelectToolSlot(chosenSlot);

        Item? held = Game1.player.ActiveItem;
        if (held != null && chosenMachine.heldObject.Value == null)
        {
            // 1.6 safe drop-in: returnFalseIfItemConsumed=true tells us whether caller still needs reduceActiveItemByOne()!
            bool callerShouldReduceOne = chosenMachine.performObjectDropInAction(held, probe: false, Game1.player, returnFalseIfItemConsumed: true);
            if (callerShouldReduceOne)
                Game1.player.reduceActiveItemByOne();

            if (chosenMachine.heldObject.Value != null)
            {
                _loadedCount++;
                ctx.Player.TrySendEmote("happy", minCooldownSeconds: 5.0);
                _cooldownTicks = 16;
            }
            else
            {
                _skippedTiles.Add(target);
            }
        }
        else
        {
            _skippedTiles.Add(target);
        }

        _currentTile = null;
        _pathStarted = false;
        return TaskTickResult.Running();
    }

    private TaskTickResult TickShipProducts(BotContext ctx)
    {
        Farm? farm = Game1.getFarm();
        ShippingBin? bin = farm?.buildings.OfType<ShippingBin>().FirstOrDefault();
        if (farm == null || bin == null || Game1.currentLocation != farm)
        {
            _phase = Phase.Done;
            return TaskTickResult.Running();
        }

        bool hasShippableArtisan = Game1.player.Items.Any(IsShippableArtisanProduct);
        if (!hasShippableArtisan)
        {
            _phase = Phase.Done;
            return TaskTickResult.Running();
        }

        Point binTile = new(bin.tileX.Value, bin.tileY.Value + bin.tilesHigh.Value - 1);
        if (!TilePathfinder.IsAdjacent(Game1.player.TilePoint, binTile))
        {
            if (!_pathStarted || _currentTile != binTile || !ctx.Pathfinder.IsActive)
            {
                _currentTile = binTile;
                _pathStarted = true;
                if (!ctx.Pathfinder.StartPath(farm, binTile, adjacentOnly: true))
                {
                    _phase = Phase.Done;
                    return TaskTickResult.Running();
                }
            }
            if (ctx.Pathfinder.TickFollow(ctx.Player) == PathFollowStatus.StuckOrUnreachable)
                _phase = Phase.Done;
            return TaskTickResult.Running();
        }

        ctx.Pathfinder.Clear(ctx.Player);
        ctx.Player.FaceTile(binTile);

        var shippingBin = farm.getShippingBin(Game1.player);
        var toShip = Game1.player.Items.Where(IsShippableArtisanProduct).Cast<Item>().ToList();
        foreach (Item it in toShip)
        {
            int val = it.sellToStorePrice() * it.Stack;
            if (val <= 0) continue;
            Game1.player.removeItemFromInventory(it);
            shippingBin.Add(it);
            bin.showShipment(it, playThrowSound: false);
            farm.lastItemShipped = it;
            _shippedGold += val;
        }

        _phase = Phase.Done;
        return TaskTickResult.Running();
    }

    private TaskTickResult BuildFinalResult(BotContext ctx)
    {
        if (_registerInSchedule)
            DailyScheduleHelper.AddPresetToSchedule(ctx.Memory, DailyScheduleHelper.IdBrewing, out _, targetMachines: _targetMachines);

        var parts = new List<string>();
        if (_craftedCount > 0) parts.Add($"合成机器 {_craftedCount} 台");
        if (_placedCount > 0) parts.Add($"独立工坊区安放 {_placedCount} 台");
        if (_harvestedCount > 0) parts.Add($"收获成品 {_harvestedCount} 份");
        if (_loadedCount > 0) parts.Add($"装填续料 {_loadedCount} 台");
        if (_shippedGold > 0) parts.Add($"出货创收约 {_shippedGold:N0}g");

        string schedNote = _registerInSchedule ? "（已自动加入每日日程清单）" : string.Empty;

        if (parts.Count > 0)
        {
            string extra = !string.IsNullOrEmpty(_setupAdvisoryNote) ? $"；{_setupAdvisoryNote}" : string.Empty;
            return TaskTickResult.Completed($"独立区酿酒/工匠加工完成：{string.Join("，", parts)}{extra}{schedNote}");
        }

        if (!string.IsNullOrEmpty(_setupAdvisoryNote))
            return TaskTickResult.Completed($"{_setupAdvisoryNote}{schedNote}");

        Farm? farm = Game1.getFarm();
        int totalMachines = farm != null ? CountArtisanMachinesOnFarm(farm) : 0;
        if (totalMachines > 0)
            return TaskTickResult.Completed($"独立工坊区共 {totalMachines} 台酿酒/加工机器正在酿造中（或暂无合适原料可续填）{schedNote}");

        return TaskTickResult.Completed($"独立工坊区目前暂无酿酒/加工机器{schedNote}");
    }

    private static List<MachineSpec> GetPrioritizedUnlockedSpecs()
    {
        var list = new List<MachineSpec>();
        Farmer? p = Game1.player;
        if (p == null)
            return list;

        bool hasCoop = DailyScheduleHelper.HasAnyAnimalHouseOnFarm();
        foreach (MachineSpec spec in SupportedMachines)
        {
            if (p.craftingRecipes.ContainsKey(spec.RecipeName))
                list.Add(spec);
        }

        // If Farm has Coops/Barns and Keg isn't unlocked yet, Mayonnaise Machine is an instant profit multiplier!
        if (hasCoop && !p.craftingRecipes.ContainsKey("Keg"))
        {
            var mayo = list.FirstOrDefault(s => s.RecipeName == "Mayonnaise Machine");
            if (mayo != null)
            {
                list.Remove(mayo);
                list.Insert(0, mayo);
            }
        }

        return list;
    }

    private int TryCraftMachinesFromInventory(List<MachineSpec> specs, int maxToCraft, BotContext ctx)
    {
        Farmer p = Game1.player;
        int crafted = 0;

        while (crafted < maxToCraft && !p.isInventoryFull())
        {
            bool craftedAny = false;
            foreach (MachineSpec spec in specs)
            {
                try
                {
                    var recipe = new CraftingRecipe(spec.RecipeName, isCookingRecipe: false);
                    if (!recipe.doesFarmerHaveIngredientsInInventory(null))
                        continue;

                    Item item = recipe.createItem();
                    recipe.consumeIngredients(null);
                    if (p.addItemToInventoryBool(item))
                    {
                        Game1.stats.checkForCraftingAchievements();
                        crafted++;
                        _craftedCount++;
                        craftedAny = true;
                        ctx.Monitor.Log($"[BrewingSkill] Natively crafted {spec.RecipeName} for independent workshop.", LogLevel.Info);
                        break;
                    }
                }
                catch (Exception ex)
                {
                    ctx.Monitor.Log($"[BrewingSkill] Recipe check error for {spec.RecipeName}: {ex.Message}", LogLevel.Trace);
                }
            }

            if (!craftedAny)
                break;
        }

        return crafted;
    }

    private static Point? FindNextUsefulMaterialChest(Farm farm, WorkerMemory memory, List<MachineSpec> specs, HashSet<Point> visited)
    {
        ChestRef? toolChest = memory.GetPersonalToolChest();
        var neededIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (MachineSpec spec in specs)
        {
            try
            {
                var r = new CraftingRecipe(spec.RecipeName, isCookingRecipe: false);
                foreach (var kv in r.recipeList)
                    neededIds.Add(kv.Key);
            }
            catch { }
        }

        Point origin = Game1.player.TilePoint;
        Point? best = null;
        int bestDist = int.MaxValue;

        foreach (var kv in farm.objects.Pairs)
        {
            if (kv.Value is not Chest c || !c.playerChest.Value)
                continue;
            Point tile = kv.Key.ToPoint();
            if (visited.Contains(tile))
                continue;
            if (toolChest != null && toolChest.Matches(farm.NameOrUniqueName, tile))
                continue;

            bool hasUseful = c.Items.Any(it => it != null && neededIds.Contains(it.ItemId));
            if (!hasUseful)
                continue;

            int dist = Math.Abs(tile.X - origin.X) + Math.Abs(tile.Y - origin.Y);
            if (dist < bestDist)
            {
                bestDist = dist;
                best = tile;
            }
        }

        return best;
    }

    private static void PullMissingCraftingMaterialsSafely(Chest chest, List<MachineSpec> specs, int countToCraft)
    {
        Farmer p = Game1.player;
        if (p == null || specs.Count == 0)
            return;

        // Pick the first unlocked recipe whose missing ingredients can be supplemented from this chest
        var needed = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (MachineSpec spec in specs)
        {
            try
            {
                var r = new CraftingRecipe(spec.RecipeName, isCookingRecipe: false);
                foreach (var kv in r.recipeList)
                {
                    int target = kv.Value * Math.Min(countToCraft, 3);
                    int have = CountItemInBag(p, kv.Key);
                    if (have < target)
                        needed[kv.Key] = Math.Max(needed.GetValueOrDefault(kv.Key, 0), target - have);
                }
            }
            catch { }
        }

        if (needed.Count == 0)
            return;

        var mutex = chest.GetMutex();
        mutex.RequestLock(() =>
        {
            try
            {
                for (int i = chest.Items.Count - 1; i >= 0; i--)
                {
                    Item? it = chest.Items[i];
                    if (it == null || !needed.TryGetValue(it.ItemId, out int want) || want <= 0)
                        continue;

                    int take = Math.Min(want, it.Stack);
                    if (take <= 0) continue;

                    Item moved = it.getOne();
                    moved.Stack = take;
                    if (p.addItemToInventoryBool(moved))
                    {
                        if (take >= it.Stack)
                            chest.Items[i] = null;
                        else
                            it.Stack -= take;
                        needed[it.ItemId] = want - take;
                    }
                }
                chest.clearNulls();
            }
            finally
            {
                mutex.ReleaseLock();
            }
        });
    }

    private static Point? FindNextInputChest(Farm farm, WorkerMemory memory, List<(Point Tile, SObject Machine)> idleMachines, HashSet<Point> visited)
    {
        ChestRef? toolChest = memory.GetPersonalToolChest();
        ChestRef? cropChest = memory.GetCropChest();
        Point origin = Game1.player.TilePoint;

        Point? best = null;
        int bestScore = int.MaxValue;

        foreach (var kv in farm.objects.Pairs)
        {
            if (kv.Value is not Chest c || !c.playerChest.Value)
                continue;
            Point tile = kv.Key.ToPoint();
            if (visited.Contains(tile))
                continue;
            if (toolChest != null && toolChest.Matches(farm.NameOrUniqueName, tile))
                continue;

            bool hasMatch = c.Items.Any(it => it is SObject obj && IsEligibleArtisanInput(obj) &&
                idleMachines.Any(m => CanMachineAcceptProbe(m.Machine, obj)));
            if (!hasMatch)
                continue;

            int dist = Math.Abs(tile.X - origin.X) + Math.Abs(tile.Y - origin.Y);
            int cropChestBonus = (cropChest != null && cropChest.Matches(farm.NameOrUniqueName, tile)) ? -200 : 0;
            int score = dist + cropChestBonus;
            if (score < bestScore)
            {
                bestScore = score;
                best = tile;
            }
        }

        return best;
    }

    private static void PullBestInputsSafely(Chest chest, List<(Point Tile, SObject Machine)> idleMachines)
    {
        Farmer p = Game1.player;
        if (p == null || idleMachines.Count == 0)
            return;

        int maxToTake = Math.Min(25, idleMachines.Count * 2 + 5);
        int takenTotal = 0;

        var mutex = chest.GetMutex();
        mutex.RequestLock(() =>
        {
            try
            {
                // Rank chest items by profit potential (fruits/hops/wheat/eggs/milk first)
                var rankedIndices = new List<(int Idx, int Priority, int MinReq)>();
                for (int i = 0; i < chest.Items.Count; i++)
                {
                    if (chest.Items[i] is not SObject obj || !IsEligibleArtisanInput(obj))
                        continue;

                    SObject? matchingMachine = idleMachines
                        .Select(x => x.Machine)
                        .FirstOrDefault(m => CanMachineAcceptProbe(m, obj));
                    if (matchingMachine == null)
                        continue;

                    int minReq = matchingMachine.QualifiedItemId.Equals("(BC)Dehydrator", StringComparison.OrdinalIgnoreCase) ? 5 : 1;
                    if (obj.Stack < minReq)
                        continue;

                    int score = ScoreRawInputForMachine(obj, matchingMachine);
                    rankedIndices.Add((i, score, minReq));
                }

                rankedIndices.Sort((a, b) => b.Priority.CompareTo(a.Priority));

                foreach (var (idx, _, minReq) in rankedIndices)
                {
                    if (takenTotal >= maxToTake || p.freeSpotsInInventory() <= 0)
                        break;
                    if (chest.Items[idx] is not SObject obj || obj.Stack < minReq)
                        continue;

                    int want = Math.Min(obj.Stack, Math.Max(minReq, maxToTake - takenTotal));
                    // For Dehydrator keep multiples of 5
                    if (minReq == 5)
                        want = (want / 5) * 5;
                    if (want <= 0)
                        continue;

                    Item moved = obj.getOne();
                    moved.Stack = want;
                    if (p.addItemToInventoryBool(moved))
                    {
                        if (want >= obj.Stack)
                            chest.Items[idx] = null;
                        else
                            obj.Stack -= want;
                        takenTotal += want;
                    }
                }

                chest.clearNulls();
            }
            finally
            {
                mutex.ReleaseLock();
            }
        });
    }

    private static int FindBestInputSlotForMachine(Farmer p, SObject machine)
    {
        int bestSlot = -1;
        int bestScore = int.MinValue;

        for (int i = 0; i < p.Items.Count; i++)
        {
            if (p.Items[i] is not SObject obj || !IsEligibleArtisanInput(obj))
                continue;

            if (!CanMachineAcceptProbe(machine, obj))
                continue;

            int score = ScoreRawInputForMachine(obj, machine);
            if (score > bestScore)
            {
                bestScore = score;
                bestSlot = i;
            }
        }

        return bestSlot;
    }

    private static bool CanMachineAcceptProbe(SObject machine, SObject item)
    {
        try
        {
            return machine.performObjectDropInAction(item, probe: true, Game1.player);
        }
        catch
        {
            return false;
        }
    }

    private static bool IsEligibleArtisanInput(SObject obj)
    {
        if (obj == null || obj.bigCraftable.Value)
            return false;
        if (ForbiddenInputItemIds.Contains(obj.ItemId))
            return false;
        if (obj.Category == SObject.SeedsCategory)
            return false;

        // Fruits, Vegetables, Eggs, Milk, Hops(304), Wheat(262), Coffee Bean(433), Tea Leaves(815), Honey(340), Roe(812)
        if (obj.Category is SObject.FruitsCategory or SObject.VegetableCategory or SObject.EggCategory or SObject.MilkCategory)
            return true;

        return obj.ItemId is "304" or "262" or "433" or "815" or "340" or "812";
    }

    private static int ScoreRawInputForMachine(SObject obj, SObject machine)
    {
        int price = Math.Max(1, obj.Price);
        bool isKeg = machine.QualifiedItemId.Equals("(BC)12", StringComparison.OrdinalIgnoreCase) || machine.Name.Equals("Keg", StringComparison.OrdinalIgnoreCase);

        // Keg shines on Starfruit/Ancient Fruit/Melon/Hops/Wheat/Fruits!
        if (isKeg)
        {
            if (obj.ItemId is "268" or "454") return 5000 + price; // Starfruit / Ancient Fruit
            if (obj.ItemId == "304") return 3200; // Hops -> Pale Ale (fast & huge gold/day!)
            if (obj.ItemId == "262") return 2600; // Wheat -> Beer (fast!)
            if (obj.Category == SObject.FruitsCategory) return 1500 + price * 3;
            if (obj.ItemId == "815") return 1800; // Tea Leaves -> Green Tea
            return 600 + price * 2;
        }

        if (obj.Category is SObject.EggCategory or SObject.MilkCategory)
            return 2000 + price * 2;

        return 1000 + price * 2;
    }

    private static bool IsShippableArtisanProduct(Item? item)
    {
        if (item is not SObject obj || !obj.canBeShipped() || obj.sellToStorePrice() <= 0)
            return false;

        if (obj.Category == SObject.artisanGoodsCategory)
            return true;

        // Wine(348), Juice(350), Jelly(344), Pickles(342), Beer(346), Pale Ale(303), Mead(459), Green Tea(614), Mayonnaise(306/307/308/807), Cheese(424/426), Dried Fruit/Mushrooms
        return obj.ItemId is "348" or "350" or "344" or "342" or "346" or "303" or "459" or "614" or "306" or "307" or "308" or "807" or "424" or "426" or "DriedFruit" or "DriedMushrooms";
    }

    private Point? FindNearestReadyMachine(Farm farm, Point origin)
    {
        Point? best = null;
        int bestScore = int.MaxValue;
        foreach (var kv in farm.objects.Pairs)
        {
            SObject? o = kv.Value;
            if (o == null || !IsSupportedArtisanMachine(o) || !o.readyForHarvest.Value)
                continue;
            Point tile = kv.Key.ToPoint();
            if (_skippedTiles.Contains(tile))
                continue;
            int d = Math.Abs(tile.X - origin.X) + Math.Abs(tile.Y - origin.Y);
            int zoneBonus = (_zone != null && _zone.ContainsBrewTile(tile)) ? -400 : 0;
            if (d + zoneBonus < bestScore)
            {
                bestScore = d + zoneBonus;
                best = tile;
            }
        }
        return best;
    }

    private static bool IsReadyArtisanMachineAt(Farm farm, Point tile) =>
        farm.objects.TryGetValue(new Vector2(tile.X, tile.Y), out SObject? o) &&
        o != null && IsSupportedArtisanMachine(o) && o.readyForHarvest.Value;

    private static bool HasIdleArtisanMachine(Farm farm) => GetIdleMachinesOnFarm(farm).Count > 0;

    private static List<(Point Tile, SObject Machine)> GetIdleMachinesOnFarm(Farm farm)
    {
        var list = new List<(Point, SObject)>();
        foreach (var kv in farm.objects.Pairs)
        {
            SObject? o = kv.Value;
            if (o != null && IsSupportedArtisanMachine(o) && !o.readyForHarvest.Value && o.heldObject.Value == null)
                list.Add((kv.Key.ToPoint(), o));
        }
        return list;
    }

    private static int CountArtisanMachinesOnFarm(Farm farm)
    {
        int count = 0;
        foreach (var kv in farm.objects.Pairs)
        {
            if (kv.Value != null && IsSupportedArtisanMachine(kv.Value))
                count++;
        }
        return count;
    }

    private static int CountArtisanMachineItemsInBag(Farmer p)
    {
        int sum = 0;
        foreach (Item? it in p.Items)
        {
            if (it is SObject o && IsSupportedArtisanMachine(o))
                sum += o.Stack;
        }
        return sum;
    }

    private static int FindMachineItemSlotInBag(Farmer p)
    {
        for (int i = 0; i < p.Items.Count; i++)
        {
            if (p.Items[i] is SObject o && IsSupportedArtisanMachine(o))
                return i;
        }
        return -1;
    }

    private static bool IsSupportedArtisanMachine(SObject o)
    {
        if (!o.bigCraftable.Value)
            return false;
        return SupportedMachineQIds.Contains(o.QualifiedItemId) || SupportedMachineNames.Contains(o.Name);
    }

    private static int CountItemInBag(Farmer p, string itemId)
    {
        int sum = 0;
        foreach (Item? it in p.Items)
        {
            if (it != null && string.Equals(it.ItemId, itemId, StringComparison.OrdinalIgnoreCase))
                sum += it.Stack;
        }
        return sum;
    }
}
