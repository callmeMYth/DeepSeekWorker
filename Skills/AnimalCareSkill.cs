using DeepSeekWorker.Core;
using DeepSeekWorker.Movement;
using Microsoft.Xna.Framework;
using StardewModdingAPI;
using StardewValley;
using StardewValley.Buildings;
using StardewValley.Objects;
using StardewValley.Tools;
using SObject = StardewValley.Object;

namespace DeepSeekWorker.Skills;

/// <summary>
/// Full Coop & Barn animal-care maintenance skill:
/// 1. Visits every Coop/Barn (AnimalHouse) on the Farm:
///    - Opens animal door on sunny non-winter mornings (closes at night if late).
///    - Pets all unpetted animals inside (native FarmAnimal.pet).
///    - Refills empty feeding troughs with Hay from the Hay Hopper (using Silo hay natively).
///    - Picks up eggs, duck feathers, wool, rabbit's feet, collects Auto-Grabbers,
///      and uses Milk Pail / Shears on cows/goats/sheep if carried in inventory.
/// 2. Pets any unpetted outdoor animals on Farm & picks up pig Truffles!
/// 3. Safely deposits collected animal produce into Farm chests when done.
/// </summary>
public sealed class AnimalCareSkill : IBotTask
{
    private enum Phase
    {
        TravelToFarm,
        DiscoverBuildings,
        OpenAnimalDoor,
        EnterAnimalHouse,
        CareInsideHouse,
        FetchHayFromChest,
        CareOutdoorsOnFarm,
        DepositProduce
    }

    private readonly Queue<string> _pendingHouseNames = new();
    private readonly HashSet<Point> _skippedTiles = new();
    private readonly HashSet<long> _skippedAnimals = new();

    private Phase _phase = Phase.TravelToFarm;
    private TravelToLocationTask? _travel;
    private string? _currentHouseName;
    private Point? _targetTile;
    private string? _hayChestLoc;
    private Point _hayChestTile;
    private bool _waitingHayMutex;
    private int _hayMutexTicks;
    private bool _hayChestFetchAttempted;
    private bool _pathStarted;
    private int _cooldownTicks;
    private bool _siloEmptyWarned;
    private int _pettedCount;
    private int _fedHayCount;
    private int _collectedCount;
    private bool _buildingsDiscovered;
    private bool _depositDispatched;

    public string Name => "AnimalCare";
    public string Summary => "维护鸡舍与畜棚(摸动物/添干草/收蛋奶毛)";

    public TaskTickResult Tick(BotContext ctx)
    {
        if (Game1.player == null || Game1.currentLocation == null || Game1.isWarping || Game1.globalFade || Game1.eventUp)
            return TaskTickResult.Running();

        if (_waitingHayMutex)
        {
            _hayMutexTicks++;
            if (_hayMutexTicks > 180)
            {
                _waitingHayMutex = false;
                _hayChestLoc = null;
                _phase = Phase.EnterAnimalHouse;
            }
            return TaskTickResult.Running();
        }

        if (ctx.Player.IsActionBusy || Game1.activeClickableMenu != null)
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

            case Phase.DiscoverBuildings:
                return TickDiscoverBuildings(ctx);

            case Phase.OpenAnimalDoor:
                return TickOpenAnimalDoor(ctx);

            case Phase.EnterAnimalHouse:
                return TickEnterAnimalHouse(ctx);

            case Phase.CareInsideHouse:
                return TickCareInsideHouse(ctx);

            case Phase.FetchHayFromChest:
                return TickFetchHayFromChest(ctx);

            case Phase.CareOutdoorsOnFarm:
                return TickCareOutdoorsOnFarm(ctx);

            case Phase.DepositProduce:
                return TickDepositProduce(ctx);
        }

        return TaskTickResult.Running();
    }

    public void OnSuspend(BotContext ctx)
    {
        _pathStarted = false;
        _waitingHayMutex = false;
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
                return TaskTickResult.Failed($"回农场维护鸡舍失败: {nav.Message}");
            return TaskTickResult.Running();
        }

        _travel = null;
        _phase = _buildingsDiscovered ? Phase.CareOutdoorsOnFarm : Phase.DiscoverBuildings;
        return TaskTickResult.Running();
    }

    private TaskTickResult TickDiscoverBuildings(BotContext ctx)
    {
        Farm? farm = Game1.getFarm();
        if (farm == null)
            return TaskTickResult.Failed("农场地图不可用");

        _buildingsDiscovered = true;
        _pendingHouseNames.Clear();

        foreach (Building b in farm.buildings)
        {
            if (b?.indoors?.Value is AnimalHouse ah)
                _pendingHouseNames.Enqueue(ah.NameOrUniqueName);
        }

        if (_pendingHouseNames.Count == 0)
            return TaskTickResult.Completed("农场目前还没有建造鸡舍或畜棚");

        return AdvanceToNextHouse();
    }

    private TaskTickResult AdvanceToNextHouse()
    {
        _skippedTiles.Clear();
        _skippedAnimals.Clear();
        _targetTile = null;
        _pathStarted = false;
        _hayChestFetchAttempted = false;

        if (_pendingHouseNames.Count > 0)
        {
            _currentHouseName = _pendingHouseNames.Dequeue();
            _phase = Phase.OpenAnimalDoor;
            return TaskTickResult.Running();
        }

        _currentHouseName = null;
        _phase = Phase.TravelToFarm;
        return TaskTickResult.Running();
    }

    private TaskTickResult TickOpenAnimalDoor(BotContext ctx)
    {
        Farm? farm = Game1.getFarm();
        if (farm == null || string.IsNullOrEmpty(_currentHouseName))
        {
            _phase = Phase.EnterAnimalHouse;
            return TaskTickResult.Running();
        }

        // Only open/toggle animal door when currently on Farm outdoors
        if (Game1.currentLocation != farm)
        {
            _phase = Phase.EnterAnimalHouse;
            return TaskTickResult.Running();
        }

        Building? building = FindBuildingByInteriorName(farm, _currentHouseName);
        if (building == null)
            return AdvanceToNextHouse();

        bool shouldBeOpen = !Game1.isRaining && !Game1.isSnowing &&
            !string.Equals(Game1.currentSeason, "winter", StringComparison.OrdinalIgnoreCase) &&
            Game1.timeOfDay < 1900;

        if (shouldBeOpen && !building.animalDoorOpen.Value)
        {
            Rectangle doorRect = building.getRectForAnimalDoor();
            Point doorTile = new(doorRect.X / Game1.tileSize, doorRect.Y / Game1.tileSize);

            if (!TilePathfinder.IsAdjacent(Game1.player.TilePoint, doorTile))
            {
                if (!_pathStarted || _targetTile != doorTile || !ctx.Pathfinder.IsActive)
                {
                    _targetTile = doorTile;
                    _pathStarted = true;
                    if (!ctx.Pathfinder.StartPath(farm, doorTile, adjacentOnly: true))
                    {
                        _pathStarted = false;
                        _phase = Phase.EnterAnimalHouse;
                        return TaskTickResult.Running();
                    }
                }

                if (ctx.Pathfinder.TickFollow(ctx.Player) == PathFollowStatus.StuckOrUnreachable)
                {
                    _pathStarted = false;
                    _phase = Phase.EnterAnimalHouse;
                }
                return TaskTickResult.Running();
            }

            ctx.Pathfinder.Clear(ctx.Player);
            ctx.Player.FaceTile(doorTile);
            building.ToggleAnimalDoor(Game1.player);
            _cooldownTicks = 15;
        }

        _pathStarted = false;
        _targetTile = null;
        _phase = Phase.EnterAnimalHouse;
        return TaskTickResult.Running();
    }

    private TaskTickResult TickEnterAnimalHouse(BotContext ctx)
    {
        if (string.IsNullOrEmpty(_currentHouseName))
            return AdvanceToNextHouse();

        if (!string.Equals(Game1.currentLocation.NameOrUniqueName, _currentHouseName, StringComparison.OrdinalIgnoreCase))
        {
            _travel ??= new TravelToLocationTask(_currentHouseName);
            TaskTickResult nav = _travel.Tick(ctx);
            if (nav.State == TaskTickState.Failed)
            {
                _travel = null;
                return AdvanceToNextHouse();
            }
            return TaskTickResult.Running();
        }

        _travel = null;
        _targetTile = null;
        _pathStarted = false;
        _skippedTiles.Clear();
        _skippedAnimals.Clear();
        _phase = Phase.CareInsideHouse;
        return TaskTickResult.Running();
    }

    private TaskTickResult TickCareInsideHouse(BotContext ctx)
    {
        if (Game1.currentLocation is not AnimalHouse house)
        {
            _phase = Phase.EnterAnimalHouse;
            return TaskTickResult.Running();
        }

        Point origin = Game1.player.TilePoint;

        // 1. Pet any unpetted animal inside this Coop/Barn (petting needs ZERO bag space!)
        FarmAnimal? unpetted = FindNearestAnimal(house, origin, a => !a.wasPet.Value && !_skippedAnimals.Contains(a.myID.Value));
        if (unpetted != null)
        {
            Point at = unpetted.TilePoint;
            if (Math.Abs(origin.X - at.X) + Math.Abs(origin.Y - at.Y) <= 2)
            {
                ctx.Pathfinder.Clear(ctx.Player);
                ctx.Player.FaceTile(at);
                unpetted.pet(Game1.player, is_auto_pet: false);
                _pettedCount++;
                _cooldownTicks = 14;
                _pathStarted = false;
                return TaskTickResult.Running();
            }

            if (!WalkToward(house, at, ctx))
                _skippedAnimals.Add(unpetted.myID.Value);
            return TaskTickResult.Running();
        }

        // 2. Harvest animal produce using Milk Pail / Shears if carried
        FarmAnimal? harvestable = FindNearestAnimal(house, origin, a =>
            !string.IsNullOrEmpty(a.currentProduce.Value) &&
            !_skippedAnimals.Contains(a.myID.Value) &&
            FindAnimalHarvestToolSlot(a) >= 0);

        if (harvestable != null)
        {
            if (!InventoryHelper.CanAcceptItemId(harvestable.currentProduce.Value, requiredQuality: null))
            {
                ctx.Notify("背包满了且装不下牛奶/羊毛，先回农场存一下箱子再继续照料！", false);
                ctx.Tasks.PushInterrupt(new ChestSkill("Farm", ChestDepositMode.General), ctx);
                return TaskTickResult.Running();
            }

            Point at = harvestable.TilePoint;
            if (Math.Abs(origin.X - at.X) + Math.Abs(origin.Y - at.Y) <= 2)
            {
                int slot = FindAnimalHarvestToolSlot(harvestable);
                if (slot >= 0)
                {
                    ctx.Pathfinder.Clear(ctx.Player);
                    ctx.Player.SelectToolSlot(slot);
                    ctx.Player.UseToolTowards(at);
                    _collectedCount++;
                    _cooldownTicks = 24;
                    _pathStarted = false;
                    return TaskTickResult.Running();
                }
            }

            if (!WalkToward(house, at, ctx))
                _skippedAnimals.Add(harvestable.myID.Value);
            return TaskTickResult.Running();
        }

        // 3. Collect Auto-Grabber (BC)165 contents if present and non-empty
        Point? grabberTile = FindNonEmptyAutoGrabber(house, origin);
        if (grabberTile.HasValue)
        {
            if (!CanAcceptAnyFromAutoGrabber(house, grabberTile.Value))
            {
                ctx.Notify("背包满了且自动采集器里的产出无法堆叠，先回农场存一下箱子再回来取！", false);
                ctx.Tasks.PushInterrupt(new ChestSkill("Farm", ChestDepositMode.General), ctx);
                return TaskTickResult.Running();
            }

            Point gt = grabberTile.Value;
            if (TilePathfinder.IsAdjacent(origin, gt))
            {
                ctx.Pathfinder.Clear(ctx.Player);
                ctx.Player.FaceTile(gt);
                CollectFromAutoGrabber(house, gt);
                _skippedTiles.Add(gt);
                _cooldownTicks = 15;
                _pathStarted = false;
                return TaskTickResult.Running();
            }

            if (!WalkToward(house, gt, ctx))
                _skippedTiles.Add(gt);
            return TaskTickResult.Running();
        }

        // 4. Pick up eggs / duck feathers / wool / rabbit's feet on the floor
        Point? dropTile = FindNearestFloorProduce(house, origin);
        if (dropTile.HasValue)
        {
            if (!InventoryHelper.CanAcceptGroundObject(house, dropTile.Value))
            {
                ctx.Notify("背包满了且地上的蛋/羽毛无法堆叠，先回农场存一下箱子再回来捡！", false);
                ctx.Tasks.PushInterrupt(new ChestSkill("Farm", ChestDepositMode.General), ctx);
                return TaskTickResult.Running();
            }

            Point dt = dropTile.Value;
            if (TilePathfinder.IsAdjacent(origin, dt) || origin == dt)
            {
                ctx.Pathfinder.Clear(ctx.Player);
                ctx.Player.TryInteractTile(dt);
                _collectedCount++;
                _cooldownTicks = 14;
                _pathStarted = false;
                return TaskTickResult.Running();
            }

            if (!WalkToward(house, dt, ctx))
                _skippedTiles.Add(dt);
            return TaskTickResult.Running();
        }

        // 5. Refill empty feeding troughs with Hay (supports Silo Hopper AND player chests storing Hay!)
        Point? emptyTrough = FindNearestEmptyTrough(house, origin);
        if (emptyTrough.HasValue)
        {
            int haySlot = FindHaySlot();
            if (haySlot < 0)
            {
                // 5a. First check if a chest RIGHT INSIDE this Coop/Barn has Hay ("178")!
                var indoorHayChest = FindChestWithHayInLocation(house, ctx.Memory);
                if (indoorHayChest.HasValue && !_hayChestFetchAttempted)
                {
                    _hayChestFetchAttempted = true;
                    _hayChestLoc = house.NameOrUniqueName;
                    _hayChestTile = indoorHayChest.Value;
                    _pathStarted = false;
                    _phase = Phase.FetchHayFromChest;
                    return TaskTickResult.Running();
                }

                // 5b. Next try the native Silo Hay Hopper inside this building if Silo has hay
                int siloHay = Game1.getFarm()?.piecesOfHay.Value ?? 0;
                Point? hopperTile = siloHay > 0 ? FindHayHopperTile(house) : null;
                if (hopperTile.HasValue)
                {
                    Point ht = hopperTile.Value;
                    if (TilePathfinder.IsAdjacent(origin, ht))
                    {
                        ctx.Pathfinder.Clear(ctx.Player);
                        ctx.Player.TryInteractTile(ht);
                        _cooldownTicks = 20;
                        _pathStarted = false;
                        return TaskTickResult.Running();
                    }

                    if (WalkToward(house, ht, ctx))
                        return TaskTickResult.Running();
                }

                // 5c. Silo empty or no hopper -> search Farm / Cabin / animal-house player chests for Hay ("178")!
                if (!_hayChestFetchAttempted)
                {
                    var anyHayChest = FindAnyPlayerChestWithHay(ctx.Memory);
                    if (anyHayChest.HasValue)
                    {
                        _hayChestFetchAttempted = true;
                        _hayChestLoc = anyHayChest.Value.LocName;
                        _hayChestTile = anyHayChest.Value.Tile;
                        _pathStarted = false;
                        _travel = null;
                        ctx.Notify($"筒仓暂无干草，去{LocationGraph.FormatDisplayName(_hayChestLoc)}的箱子拿干草回来喂鸡/动物！", false);
                        _phase = Phase.FetchHayFromChest;
                        return TaskTickResult.Running();
                    }
                }

                if (!_siloEmptyWarned)
                {
                    _siloEmptyWarned = true;
                    ctx.Notify("筒仓和家里箱子里都没有干草了！记得割草建筒仓或找玛妮买干草放箱子里喂动物", true);
                }
                return AdvanceToNextHouse();
            }

            _hayChestFetchAttempted = false;

            // Carrying Hay -> walk adjacent to empty trough and place 1 Hay natively!
            Point tt = emptyTrough.Value;
            if (TilePathfinder.IsAdjacent(origin, tt))
            {
                ctx.Pathfinder.Clear(ctx.Player);
                ctx.Player.SelectToolSlot(haySlot);
                ctx.Player.FaceTile(tt);
                if (Game1.player.ActiveObject is SObject hayObj && hayObj.ItemId == "178")
                {
                    if (hayObj.placementAction(house, tt.X * Game1.tileSize, tt.Y * Game1.tileSize, Game1.player))
                    {
                        Game1.player.reduceActiveItemByOne();
                        _fedHayCount++;
                    }
                    else
                    {
                        _skippedTiles.Add(tt);
                    }
                }
                _cooldownTicks = 12;
                _pathStarted = false;
                return TaskTickResult.Running();
            }

            if (!WalkToward(house, tt, ctx))
                _skippedTiles.Add(tt);
            return TaskTickResult.Running();
        }

        // This Coop/Barn is completely taken care of! Move on to the next one
        return AdvanceToNextHouse();
    }

    private TaskTickResult TickFetchHayFromChest(BotContext ctx)
    {
        if (string.IsNullOrEmpty(_hayChestLoc))
        {
            _phase = Phase.EnterAnimalHouse;
            return TaskTickResult.Running();
        }

        if (!string.Equals(Game1.currentLocation.NameOrUniqueName, _hayChestLoc, StringComparison.OrdinalIgnoreCase))
        {
            _travel ??= new TravelToLocationTask(_hayChestLoc);
            TaskTickResult nav = _travel.Tick(ctx);
            if (nav.State == TaskTickState.Failed)
            {
                _travel = null;
                _hayChestLoc = null;
                _phase = Phase.EnterAnimalHouse;
                return TaskTickResult.Running();
            }
            return TaskTickResult.Running();
        }
        _travel = null;

        GameLocation loc = Game1.currentLocation;
        if (!TilePathfinder.IsAdjacent(Game1.player.TilePoint, _hayChestTile))
        {
            if (!WalkToward(loc, _hayChestTile, ctx))
            {
                _hayChestLoc = null;
                _phase = Phase.EnterAnimalHouse;
            }
            return TaskTickResult.Running();
        }

        ctx.Pathfinder.Clear(ctx.Player);
        ctx.Player.FaceTile(_hayChestTile);

        if (!loc.objects.TryGetValue(new Vector2(_hayChestTile.X, _hayChestTile.Y), out SObject? obj) ||
            obj is not Chest chest || !chest.playerChest.Value)
        {
            _hayChestLoc = null;
            _phase = Phase.EnterAnimalHouse;
            return TaskTickResult.Running();
        }

        _waitingHayMutex = true;
        _hayMutexTicks = 0;

        chest.GetMutex().RequestLock(
            acquired: () =>
            {
                try
                {
                    int taken = TakeHayFromChest(chest, desiredAmount: 24);
                    if (taken > 0)
                        ctx.Monitor.Log($"[AnimalCare] Took {taken} Hay from chest in {_hayChestLoc} at ({_hayChestTile.X},{_hayChestTile.Y}).", LogLevel.Info);
                }
                finally
                {
                    chest.GetMutex().ReleaseLock();
                    _waitingHayMutex = false;
                    _hayChestLoc = null;
                    _pathStarted = false;
                    _phase = Phase.EnterAnimalHouse;
                }
            },
            failed: () =>
            {
                _waitingHayMutex = false;
                _hayChestLoc = null;
                _pathStarted = false;
                _phase = Phase.EnterAnimalHouse;
            });

        return TaskTickResult.Running();
    }

    private static Point? FindChestWithHayInLocation(GameLocation loc, WorkerMemory? memory)
    {
        ChestRef? personalTool = memory?.GetPersonalToolChest();
        string locName = loc.NameOrUniqueName;
        Point origin = Game1.player?.TilePoint ?? Point.Zero;
        Point? best = null;
        int bestDist = int.MaxValue;

        foreach (var kv in loc.objects.Pairs)
        {
            if (kv.Value is not Chest c || !c.playerChest.Value)
                continue;
            Point tile = kv.Key.ToPoint();
            if (personalTool != null && personalTool.Matches(locName, tile))
                continue;

            bool hasHay = c.GetItemsForPlayer().Any(it => it is SObject o && o.ItemId == "178" && o.Stack > 0);
            if (!hasHay)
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

    private static (string LocName, Point Tile)? FindAnyPlayerChestWithHay(WorkerMemory? memory)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 1. Current location first
        if (Game1.currentLocation != null && seen.Add(Game1.currentLocation.NameOrUniqueName))
        {
            Point? here = FindChestWithHayInLocation(Game1.currentLocation, memory);
            if (here.HasValue)
                return (Game1.currentLocation.NameOrUniqueName, here.Value);
        }

        // 2. Farm outdoor chests
        Farm? farm = Game1.getFarm();
        if (farm != null && seen.Add(farm.NameOrUniqueName))
        {
            Point? onFarm = FindChestWithHayInLocation(farm, memory);
            if (onFarm.HasValue)
                return (farm.NameOrUniqueName, onFarm.Value);

            // 3. Chests inside any Coop/Barn/Shed on the Farm
            foreach (Building b in farm.buildings)
            {
                GameLocation? ind = b?.indoors?.Value;
                if (ind != null && seen.Add(ind.NameOrUniqueName))
                {
                    Point? inside = FindChestWithHayInLocation(ind, memory);
                    if (inside.HasValue)
                        return (ind.NameOrUniqueName, inside.Value);
                }
            }
        }

        // 4. Own Cabin & Main FarmHouse chests
        string homeName = LocationGraph.GetPlayerHomeLocationName();
        GameLocation? home = Game1.getLocationFromName(homeName);
        if (home != null && seen.Add(home.NameOrUniqueName))
        {
            Point? inHome = FindChestWithHayInLocation(home, memory);
            if (inHome.HasValue)
                return (home.NameOrUniqueName, inHome.Value);
        }

        GameLocation? mainHouse = Game1.getLocationFromName("FarmHouse");
        if (mainHouse != null && seen.Add(mainHouse.NameOrUniqueName))
        {
            Point? inMain = FindChestWithHayInLocation(mainHouse, memory);
            if (inMain.HasValue)
                return (mainHouse.NameOrUniqueName, inMain.Value);
        }

        return null;
    }

    private static int TakeHayFromChest(Chest chest, int desiredAmount)
    {
        Farmer? p = Game1.player;
        if (p == null)
            return 0;

        var items = chest.GetItemsForPlayer();
        int taken = 0;

        for (int i = 0; i < items.Count && taken < desiredAmount; i++)
        {
            if (items[i] is not SObject o || o.ItemId != "178" || o.Stack <= 0)
                continue;
            if (!InventoryHelper.CanAcceptItem(o))
                continue;

            int qty = Math.Min(o.Stack, desiredAmount - taken);
            if (qty >= o.Stack)
            {
                if (p.addItemToInventoryBool(o))
                {
                    items[i] = null;
                    taken += qty;
                }
            }
            else
            {
                Item split = o.getOne();
                split.Stack = qty;
                if (p.addItemToInventoryBool(split))
                {
                    o.Stack -= qty;
                    taken += qty;
                }
            }
        }

        chest.clearNulls();
        return taken;
    }

    private TaskTickResult TickCareOutdoorsOnFarm(BotContext ctx)
    {
        Farm? farm = Game1.getFarm();
        if (farm == null || Game1.currentLocation != farm)
        {
            _phase = Phase.TravelToFarm;
            return TaskTickResult.Running();
        }

        Point origin = Game1.player.TilePoint;

        // 1. Pet any unpetted outdoor animals roaming on the Farm
        FarmAnimal? outdoorAnimal = FindNearestAnimal(farm, origin, a => !a.wasPet.Value && !_skippedAnimals.Contains(a.myID.Value));
        if (outdoorAnimal != null)
        {
            Point at = outdoorAnimal.TilePoint;
            if (Math.Abs(origin.X - at.X) + Math.Abs(origin.Y - at.Y) <= 2)
            {
                ctx.Pathfinder.Clear(ctx.Player);
                ctx.Player.FaceTile(at);
                outdoorAnimal.pet(Game1.player, is_auto_pet: false);
                _pettedCount++;
                _cooldownTicks = 14;
                _pathStarted = false;
                return TaskTickResult.Running();
            }

            if (!WalkToward(farm, at, ctx))
                _skippedAnimals.Add(outdoorAnimal.myID.Value);
            return TaskTickResult.Running();
        }

        // 2. Pick up any pig Truffles (ItemId "430") outdoors on the Farm (stack-aware!)
        Point? truffleTile = FindNearestTruffle(farm, origin);
        if (truffleTile.HasValue && InventoryHelper.CanAcceptItemId("430", requiredQuality: null))
        {
            Point tr = truffleTile.Value;
            if (TilePathfinder.IsAdjacent(origin, tr) || origin == tr)
            {
                ctx.Pathfinder.Clear(ctx.Player);
                ctx.Player.TryInteractTile(tr);
                _collectedCount++;
                _cooldownTicks = 14;
                _pathStarted = false;
                return TaskTickResult.Running();
            }

            if (!WalkToward(farm, tr, ctx))
                _skippedTiles.Add(tr);
            return TaskTickResult.Running();
        }

        if (_collectedCount > 0)
        {
            _phase = Phase.DepositProduce;
            return TaskTickResult.Running();
        }

        return BuildResult();
    }

    private TaskTickResult TickDepositProduce(BotContext ctx)
    {
        // First time here: push ChestSkill interrupt and yield Running()!
        // Once ChestSkill completes, TaskQueue resumes AnimalCareSkill and we return BuildResult() cleanly ONCE!
        if (!_depositDispatched)
        {
            _depositDispatched = true;
            ctx.Tasks.PushInterrupt(new ChestSkill("Farm", ChestDepositMode.General), ctx);
            return TaskTickResult.Running();
        }

        return BuildResult();
    }

    private TaskTickResult BuildResult()
    {
        var parts = new List<string>();
        if (_pettedCount > 0) parts.Add($"摸了 {_pettedCount} 只动物");
        if (_fedHayCount > 0) parts.Add($"添了 {_fedHayCount} 份干草");
        if (_collectedCount > 0) parts.Add($"收了 {_collectedCount} 份蛋奶毛/松露");

        string msg = parts.Count > 0
            ? $"鸡舍/畜棚维护完成：{string.Join("，", parts)}"
            : "鸡舍/畜棚检查完毕，动物们今天都已经照顾好啦";
        return TaskTickResult.Completed(msg);
    }

    private bool WalkToward(GameLocation loc, Point target, BotContext ctx)
    {
        if (!_pathStarted || _targetTile != target || !ctx.Pathfinder.IsActive)
        {
            _targetTile = target;
            _pathStarted = true;
            if (!ctx.Pathfinder.StartPath(loc, target, adjacentOnly: true))
            {
                _pathStarted = false;
                return false;
            }
        }

        if (ctx.Pathfinder.TickFollow(ctx.Player) == PathFollowStatus.StuckOrUnreachable)
        {
            _pathStarted = false;
            return false;
        }

        return true;
    }

    private static Building? FindBuildingByInteriorName(Farm farm, string interiorUniqueName)
    {
        foreach (Building b in farm.buildings)
        {
            if (b?.indoors?.Value != null &&
                string.Equals(b.indoors.Value.NameOrUniqueName, interiorUniqueName, StringComparison.OrdinalIgnoreCase))
                return b;
        }
        return null;
    }

    private static FarmAnimal? FindNearestAnimal(GameLocation loc, Point origin, Func<FarmAnimal, bool> pred)
    {
        FarmAnimal? best = null;
        int bestDist = int.MaxValue;
        foreach (FarmAnimal a in loc.animals.Values)
        {
            if (a == null || !pred(a)) continue;
            Point p = a.TilePoint;
            int d = Math.Abs(p.X - origin.X) + Math.Abs(p.Y - origin.Y);
            if (d < bestDist) { bestDist = d; best = a; }
        }
        return best;
    }

    private Point? FindNonEmptyAutoGrabber(AnimalHouse house, Point origin)
    {
        Point? best = null;
        int bestDist = int.MaxValue;
        foreach (var kv in house.objects.Pairs)
        {
            SObject? obj = kv.Value;
            if (obj == null || obj.QualifiedItemId != "(BC)165") continue;
            if (obj.heldObject.Value is not Chest c || c.Items.Count == 0) continue;

            Point p = kv.Key.ToPoint();
            if (_skippedTiles.Contains(p)) continue;
            int d = Math.Abs(p.X - origin.X) + Math.Abs(p.Y - origin.Y);
            if (d < bestDist) { bestDist = d; best = p; }
        }
        return best;
    }

    private static bool CanAcceptAnyFromAutoGrabber(AnimalHouse house, Point tile)
    {
        if (InventoryHelper.HasFreeSlot())
            return true;

        if (!house.objects.TryGetValue(new Vector2(tile.X, tile.Y), out SObject? obj) ||
            obj?.heldObject.Value is not Chest c)
            return false;

        foreach (Item? item in c.Items)
        {
            if (item != null && InventoryHelper.CanAcceptItem(item))
                return true;
        }
        return false;
    }

    private void CollectFromAutoGrabber(AnimalHouse house, Point tile)
    {
        if (!house.objects.TryGetValue(new Vector2(tile.X, tile.Y), out SObject? obj) ||
            obj?.heldObject.Value is not Chest c)
            return;

        for (int i = c.Items.Count - 1; i >= 0; i--)
        {
            Item? item = c.Items[i];
            if (item == null) continue;
            if (Game1.player.addItemToInventoryBool(item))
            {
                c.Items.RemoveAt(i);
                _collectedCount++;
            }
        }

        if (c.Items.Count == 0)
            obj.showNextIndex.Value = false;
    }

    private Point? FindNearestFloorProduce(AnimalHouse house, Point origin)
    {
        Point? best = null;
        int bestDist = int.MaxValue;
        foreach (var kv in house.objects.Pairs)
        {
            SObject? obj = kv.Value;
            if (obj == null) continue;
            // Ignore hay on troughs ("178"), heaters, auto-grabbers, chests, incubators
            if (obj.ItemId == "178" || obj.bigCraftable.Value || obj is Chest) continue;
            if (!obj.IsSpawnedObject && obj.Category is not (SObject.EggCategory or SObject.MilkCategory or SObject.sellAtPierresAndMarnies))
                continue;

            Point p = kv.Key.ToPoint();
            if (_skippedTiles.Contains(p)) continue;
            int d = Math.Abs(p.X - origin.X) + Math.Abs(p.Y - origin.Y);
            if (d < bestDist) { bestDist = d; best = p; }
        }
        return best;
    }

    private Point? FindNearestTruffle(Farm farm, Point origin)
    {
        Point? best = null;
        int bestDist = int.MaxValue;
        foreach (var kv in farm.objects.Pairs)
        {
            SObject? obj = kv.Value;
            if (obj == null || obj.ItemId != "430") continue;
            Point p = kv.Key.ToPoint();
            if (_skippedTiles.Contains(p)) continue;
            int d = Math.Abs(p.X - origin.X) + Math.Abs(p.Y - origin.Y);
            if (d < bestDist) { bestDist = d; best = p; }
        }
        return best;
    }

    private Point? FindNearestEmptyTrough(AnimalHouse house, Point origin)
    {
        var (w, h) = TilePathfinder.GetMapSize(house);
        Point? best = null;
        int bestDist = int.MaxValue;

        for (int x = 0; x < w; x++)
        {
            for (int y = 0; y < h; y++)
            {
                if (house.doesTileHaveProperty(x, y, "Trough", "Back") == null)
                    continue;

                Point p = new(x, y);
                if (_skippedTiles.Contains(p)) continue;
                if (house.objects.ContainsKey(new Vector2(x, y))) continue; // Already has Hay!

                int d = Math.Abs(x - origin.X) + Math.Abs(y - origin.Y);
                if (d < bestDist) { bestDist = d; best = p; }
            }
        }
        return best;
    }

    private static Point? FindHayHopperTile(AnimalHouse house)
    {
        var bLayer = house.Map?.GetLayer("Buildings");
        if (bLayer == null) return null;

        for (int x = 0; x < bLayer.LayerWidth; x++)
        {
            for (int y = 0; y < bLayer.LayerHeight; y++)
            {
                var tile = bLayer.Tiles[x, y];
                if (tile == null) continue;
                if (tile.Properties.TryGetValue("Action", out var prop) &&
                    prop.ToString().Contains("Hay", StringComparison.OrdinalIgnoreCase))
                    return new Point(x, y);

                // Standard Coop/Barn hay hopper tile index on Buildings layer is 194
                if (tile.TileIndex == 194)
                    return new Point(x, y);
            }
        }
        return null;
    }

    private static int FindHaySlot()
    {
        if (Game1.player == null) return -1;
        for (int i = 0; i < Game1.player.Items.Count; i++)
            if (Game1.player.Items[i] is SObject o && o.ItemId == "178") return i;
        return -1;
    }

    private static int FindAnimalHarvestToolSlot(FarmAnimal animal)
    {
        if (Game1.player == null) return -1;
        for (int i = 0; i < Game1.player.Items.Count; i++)
        {
            if (Game1.player.Items[i] is Tool t && (t is MilkPail || t is Shears) && animal.CanGetProduceWithTool(t))
                return i;
        }
        return -1;
    }
}
