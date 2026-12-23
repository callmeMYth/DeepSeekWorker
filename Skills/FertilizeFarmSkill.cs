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

/// <summary>
/// Autonomous Fertilizer Crafting &amp; Tilled-Soil Fertilization Skill:
/// 1. Scans tilled HoeDirt plots on the Farm (or strictly inside the AI's independent zone when requested)
///    that do NOT have fertilizer yet and legitimately accept fertilizer (`dirt.CanApplyFertilizer(...)`).
/// 2. Uses existing fertilizer in inventory first, then pulls ready fertilizer from Farm/Cabin chests via NetMutex.
/// 3. Automatically crafts MORE fertilizer natively via Stardew 1.6 `CraftingRecipe` (pulling Sap "92", Stone "390",
///    Clay "330", Coral, etc. from Farm/Cabin chests via NetMutex as needed—or optionally chopping trees for Sap /
///    gathering Stone if chests are completely out!).
/// 4. Walks neatly across every eligible tilled HoeDirt tile and applies fertilizer natively via
///    `dirt.plant(fert.QualifiedItemId, Game1.player, isFertilizer: true)` + `reduceActiveItemByOne()`!
/// </summary>
public sealed class FertilizeFarmSkill : IBotTask
{
    private enum Phase
    {
        TravelToFarm,
        PlanAndPrepare,
        FetchFromChest,
        CraftFertilizer,
        ApplyToSoil
    }

    private sealed record FertilizerDef(string RecipeName, string ItemId, string DisplayZh, int Priority);

    // Ordered crop-soil fertilizers (excludes Tree Fertilizer "805" which is only for trees!)
    private static readonly FertilizerDef[] CropFertilizers =
    {
        new("Deluxe Fertilizer", "919", "顶级肥料", 60),
        new("Quality Fertilizer", "369", "高级肥料", 50),
        new("Deluxe Speed-Gro", "466", "高级生长激素", 45),
        new("Speed-Gro", "465", "生长激素", 40),
        new("Deluxe Retaining Soil", "920", "顶级保湿土壤", 35),
        new("Quality Retaining Soil", "371", "高级保湿土壤", 30),
        new("Basic Fertilizer", "368", "初级肥料", 25),
        new("Basic Retaining Soil", "370", "初级保湿土壤", 20)
    };

    private static readonly HashSet<string> CropFertilizerItemIds =
        CropFertilizers.Select(f => f.ItemId).ToHashSet(StringComparer.OrdinalIgnoreCase);

    private readonly string? _preferredFertilizer;
    private readonly bool _independentZoneOnly;
    private readonly bool _autoCraftMore;
    private readonly int _minCraftCount;

    private Phase _phase = Phase.TravelToFarm;
    private TravelToLocationTask? _travel;
    private readonly HashSet<Point> _skippedTiles = new();
    private readonly Queue<(string LocName, Point Tile, string WantItemId, int WantQty)> _chestFetchQueue = new();

    private (string LocName, Point Tile, string WantItemId, int WantQty)? _activeFetch;
    private Point? _activeSoilTile;
    private string? _chosenCraftRecipe;
    private string? _chosenCraftDisplay;
    private int _desiredCraftTotal;
    private bool _pathStarted;
    private bool _waitingMutex;
    private int _mutexTicks;
    private int _cooldownTicks;
    private int _craftedCount;
    private int _appliedCount;
    private bool _gatherSapAttempted;
    private bool _chestScanDone;

    public string Name => "FertilizeFarm";
    public string Summary => _minCraftCount > 0
        ? $"制作肥料(目标{_minCraftCount}份)并给已开垦土地施肥"
        : (_independentZoneOnly ? "制作肥料并给独立区已开垦土地施肥" : "制作更多肥料并给农场已开垦土地施肥");

    public FertilizeFarmSkill(
        string? preferredFertilizer = null,
        bool independentZoneOnly = false,
        bool autoCraftMore = true,
        int minCraftCount = 0)
    {
        _preferredFertilizer = string.IsNullOrWhiteSpace(preferredFertilizer) ? null : preferredFertilizer.Trim();
        _independentZoneOnly = independentZoneOnly;
        _autoCraftMore = autoCraftMore;
        _minCraftCount = Math.Clamp(minCraftCount, 0, 200);
    }

    public TaskTickResult Tick(BotContext ctx)
    {
        if (Game1.player == null || Game1.currentLocation == null || Game1.isWarping || Game1.globalFade || Game1.eventUp)
            return TaskTickResult.Running();

        if (_waitingMutex)
        {
            _mutexTicks++;
            if (_mutexTicks > 180)
            {
                _waitingMutex = false;
                _activeFetch = null;
                _pathStarted = false;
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

            case Phase.PlanAndPrepare:
                return TickPlanAndPrepare(ctx);

            case Phase.FetchFromChest:
                return TickFetchFromChest(ctx);

            case Phase.CraftFertilizer:
                return TickCraftFertilizer(ctx);

            case Phase.ApplyToSoil:
                return TickApplyToSoil(ctx);
        }

        return TaskTickResult.Running();
    }

    public void OnSuspend(BotContext ctx)
    {
        _pathStarted = false;
        _waitingMutex = false;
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
                return TaskTickResult.Failed($"回农场制作/施用肥料失败: {nav.Message}");
            return TaskTickResult.Running();
        }

        _travel = null;
        _phase = Phase.PlanAndPrepare;
        return TaskTickResult.Running();
    }

    private TaskTickResult TickPlanAndPrepare(BotContext ctx)
    {
        Farm? farm = Game1.getFarm();
        if (farm == null)
            return TaskTickResult.Failed("农场地图不可用");

        FarmZoneArea? zone = _independentZoneOnly ? ctx.Memory.GetIndependentZone() : null;
        int eligiblePlots = CountEligibleTilledPlots(farm, zone);
        int bagFertCount = CountBagFertilizer(_preferredFertilizer);
        int desiredTotalFert = Math.Max(eligiblePlots, _minCraftCount);

        if (eligiblePlots == 0 && _minCraftCount <= 0)
        {
            return TaskTickResult.Completed("当前农场没有未施肥且可施肥的已开垦土地（已施肥或已长出作物的地无需重复施肥）");
        }

        // If we already carry enough fertilizer AND don't need to craft extra -> apply immediately!
        if (bagFertCount >= desiredTotalFert && (_minCraftCount <= 0 || _craftedCount >= _minCraftCount))
        {
            _phase = Phase.ApplyToSoil;
            return TaskTickResult.Running();
        }

        // Step A: Pull any existing ready-made fertilizer from Farm/Cabin chests first!
        if (!_chestScanDone)
        {
            _chestScanDone = true;
            int needReady = Math.Max(0, desiredTotalFert - bagFertCount);
            if (needReady > 0 && QueueReadyFertilizerFetches(needReady, ctx.Memory) > 0)
            {
                _phase = Phase.FetchFromChest;
                return TaskTickResult.Running();
            }
        }

        // Step B: Need more fertilizer -> choose best unlocked craftable recipe and gather its ingredients from chests!
        if (_autoCraftMore)
        {
            int deficit = Math.Max(0, desiredTotalFert - CountBagFertilizer(_preferredFertilizer));
            if (_minCraftCount > 0)
                deficit = Math.Max(deficit, _minCraftCount - _craftedCount);

            if (deficit > 0 && TrySelectCraftableFertilizerRecipe(deficit, ctx.Memory, out string recipeName, out string displayZh, out int craftableCount, out var neededFromChests))
            {
                _chosenCraftRecipe = recipeName;
                _chosenCraftDisplay = displayZh;
                _desiredCraftTotal = Math.Min(Math.Max(deficit, 1), Math.Min(craftableCount, 200));

                if (neededFromChests.Count > 0)
                {
                    foreach (var fetch in neededFromChests)
                        _chestFetchQueue.Enqueue(fetch);
                    ctx.Notify($"准备制作 {_desiredCraftTotal} 份【{displayZh}】，先去箱子取材料再批量合成并给已开垦土地施肥！", false);
                    _phase = Phase.FetchFromChest;
                    return TaskTickResult.Running();
                }

                _phase = Phase.CraftFertilizer;
                return TaskTickResult.Running();
            }

            // If we have ZERO fertilizer AND couldn't craft any yet, and Basic Fertilizer (2 Sap) is unlocked -> chop a few trees for Sap once!
            if (CountBagFertilizer(_preferredFertilizer) == 0 && !_gatherSapAttempted &&
                Game1.player.craftingRecipes.ContainsKey("Basic Fertilizer"))
            {
                _gatherSapAttempted = true;
                _chestScanDone = false;
                ctx.Notify("背包和箱子里暂时没有现成肥料和足够树液，先砍几棵树收集树液再来制作初级肥料给地施肥！", false);
                ctx.Tasks.PushInterrupt(new GatherSkill("wood", 20, "Forest"), ctx);
                return TaskTickResult.Running();
            }
        }

        if (CountBagFertilizer(_preferredFertilizer) > 0 && eligiblePlots > 0)
        {
            _phase = Phase.ApplyToSoil;
            return TaskTickResult.Running();
        }

        if (_craftedCount > 0)
        {
            return TaskTickResult.Completed($"已制作 {_craftedCount} 份【{_chosenCraftDisplay ?? "肥料"}】（当前没有待施肥的已开垦土地）");
        }

        return TaskTickResult.Failed("背包和家里箱子里暂无可用肥料，也缺少制作已解锁肥料所需的材料（如树液/石头/粘土）");
    }

    private TaskTickResult TickFetchFromChest(BotContext ctx)
    {
        if (!_activeFetch.HasValue)
        {
            if (_chestFetchQueue.Count == 0)
            {
                _phase = !string.IsNullOrEmpty(_chosenCraftRecipe) ? Phase.CraftFertilizer : Phase.PlanAndPrepare;
                return TaskTickResult.Running();
            }
            _activeFetch = _chestFetchQueue.Dequeue();
            _pathStarted = false;
            _travel = null;
        }

        var (locName, tile, wantItemId, wantQty) = _activeFetch.Value;
        if (!string.Equals(Game1.currentLocation.NameOrUniqueName, locName, StringComparison.OrdinalIgnoreCase))
        {
            _travel ??= new TravelToLocationTask(locName);
            TaskTickResult nav = _travel.Tick(ctx);
            if (nav.State == TaskTickState.Failed)
            {
                _travel = null;
                _activeFetch = null;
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
                    _activeFetch = null;
                    _pathStarted = false;
                    return TaskTickResult.Running();
                }
            }

            if (ctx.Pathfinder.TickFollow(ctx.Player) == PathFollowStatus.StuckOrUnreachable)
            {
                _activeFetch = null;
                _pathStarted = false;
            }
            return TaskTickResult.Running();
        }

        ctx.Pathfinder.Clear(ctx.Player);
        ctx.Player.FaceTile(tile);

        if (!loc.objects.TryGetValue(new Vector2(tile.X, tile.Y), out SObject? obj) ||
            obj is not Chest chest || !chest.playerChest.Value)
        {
            _activeFetch = null;
            return TaskTickResult.Running();
        }

        _waitingMutex = true;
        _mutexTicks = 0;

        chest.GetMutex().RequestLock(
            acquired: () =>
            {
                try
                {
                    TakeItemsFromChest(chest, wantItemId, wantQty);
                }
                finally
                {
                    chest.GetMutex().ReleaseLock();
                    _waitingMutex = false;
                    _activeFetch = null;
                    _pathStarted = false;
                }
            },
            failed: () =>
            {
                _waitingMutex = false;
                _activeFetch = null;
                _pathStarted = false;
            });

        return TaskTickResult.Running();
    }

    private TaskTickResult TickCraftFertilizer(BotContext ctx)
    {
        if (string.IsNullOrEmpty(_chosenCraftRecipe))
        {
            _phase = Phase.ApplyToSoil;
            return TaskTickResult.Running();
        }

        int craftedNow = 0;
        try
        {
            var recipe = new CraftingRecipe(_chosenCraftRecipe, isCookingRecipe: false);
            int maxLoops = Math.Clamp(_desiredCraftTotal, 1, 200);

            for (int i = 0; i < maxLoops; i++)
            {
                if (!recipe.doesFarmerHaveIngredientsInInventory(null))
                    break;

                Item created = recipe.createItem();
                if (created == null || !InventoryHelper.CanAcceptItem(created))
                    break;

                recipe.consumeIngredients(null);
                if (Game1.player.addItemToInventoryBool(created))
                {
                    craftedNow += created.Stack;
                    _craftedCount += created.Stack;
                    if (Game1.player.craftingRecipes.ContainsKey(_chosenCraftRecipe))
                        Game1.player.craftingRecipes[_chosenCraftRecipe] += created.Stack;
                    Game1.stats?.checkForCraftingAchievements();
                }
                else
                {
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            ctx.Monitor.Log($"[FertilizeFarmSkill] Crafting '{_chosenCraftRecipe}' failed: {ex.Message}", LogLevel.Warn);
        }

        if (craftedNow > 0)
        {
            ctx.Monitor.Log($"[FertilizeFarmSkill] Crafted {craftedNow}x '{_chosenCraftRecipe}'.", LogLevel.Info);
            ctx.Notify($"已成功制作 {craftedNow} 份【{_chosenCraftDisplay ?? _chosenCraftRecipe}】，开始给已开垦的土地施肥！", false);
        }

        _chosenCraftRecipe = null;
        _desiredCraftTotal = 0;
        _phase = Phase.ApplyToSoil;
        return TaskTickResult.Running();
    }

    private TaskTickResult TickApplyToSoil(BotContext ctx)
    {
        Farm? farm = Game1.getFarm();
        if (farm == null || Game1.currentLocation != farm)
        {
            _phase = Phase.TravelToFarm;
            return TaskTickResult.Running();
        }

        int fertSlot = FindBestFertilizerSlotInBag(_preferredFertilizer);
        if (fertSlot < 0)
        {
            // No fertilizer left in bag -> finish cleanly if we already applied/crafted some!
            return BuildResult();
        }

        if (Game1.player.Items[fertSlot] is not SObject fertObj)
            return BuildResult();

        FarmZoneArea? zone = _independentZoneOnly ? ctx.Memory.GetIndependentZone() : null;

        if (_activeSoilTile.HasValue && !IsTileEligibleForFertilizer(farm, _activeSoilTile.Value, fertObj.QualifiedItemId, zone))
        {
            _activeSoilTile = null;
            _pathStarted = false;
        }

        if (!_activeSoilTile.HasValue)
        {
            _activeSoilTile = FindNearestEligibleSoilTile(farm, Game1.player.TilePoint, fertObj.QualifiedItemId, zone);
            _pathStarted = false;
            if (!_activeSoilTile.HasValue)
                return BuildResult();
        }

        Point target = _activeSoilTile.Value;
        Point myTile = Game1.player.TilePoint;
        if (Math.Abs(myTile.X - target.X) + Math.Abs(myTile.Y - target.Y) > 1)
        {
            if (!_pathStarted || !ctx.Pathfinder.IsActive)
            {
                _pathStarted = true;
                if (!ctx.Pathfinder.StartPath(farm, target, adjacentOnly: true))
                {
                    _skippedTiles.Add(target);
                    _activeSoilTile = null;
                    _pathStarted = false;
                    return TaskTickResult.Running();
                }
            }

            if (ctx.Pathfinder.TickFollow(ctx.Player) == PathFollowStatus.StuckOrUnreachable)
            {
                _skippedTiles.Add(target);
                _activeSoilTile = null;
                _pathStarted = false;
            }
            return TaskTickResult.Running();
        }

        ctx.Pathfinder.Clear(ctx.Player);
        ctx.Player.FaceTile(target);
        if (!ctx.Player.SelectToolSlot(fertSlot))
            return TaskTickResult.Running();

        if (Game1.player.ActiveObject is SObject activeFert &&
            CropFertilizerItemIds.Contains(activeFert.ItemId) &&
            farm.terrainFeatures.TryGetValue(new Vector2(target.X, target.Y), out TerrainFeature? tf) &&
            tf is HoeDirt dirt &&
            !dirt.HasFertilizer() &&
            dirt.CanApplyFertilizer(activeFert.QualifiedItemId))
        {
            if (dirt.plant(activeFert.QualifiedItemId, Game1.player, isFertilizer: true))
            {
                Game1.player.reduceActiveItemByOne();
                _appliedCount++;
                _cooldownTicks = 8;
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

        _activeSoilTile = null;
        _pathStarted = false;
        return TaskTickResult.Running();
    }

    private TaskTickResult BuildResult()
    {
        int remainBag = CountBagFertilizer(_preferredFertilizer);
        var parts = new List<string>();
        if (_craftedCount > 0)
            parts.Add($"新制作了 {_craftedCount} 份肥料");
        if (_appliedCount > 0)
            parts.Add($"已为 {_appliedCount} 块已开垦土地施肥");
        if (remainBag > 0)
            parts.Add($"背包余留 {remainBag} 份肥料备用");

        string msg = parts.Count > 0
            ? $"肥料作业完成：{string.Join("，", parts)}！"
            : "肥料检查完毕，当前没有需要施肥的已开垦土地";
        return TaskTickResult.Completed(msg);
    }

    private int CountEligibleTilledPlots(Farm farm, FarmZoneArea? zone)
    {
        int count = 0;
        foreach (var kv in farm.terrainFeatures.Pairs)
        {
            if (kv.Value is not HoeDirt dirt || dirt.HasFertilizer())
                continue;
            Point p = kv.Key.ToPoint();
            if (_skippedTiles.Contains(p))
                continue;
            if (zone != null && !zone.ContainsCropTile(p))
                continue;
            if (dirt.CanApplyFertilizer("(O)368") || dirt.CanApplyFertilizer("(O)370") || dirt.CanApplyFertilizer("(O)465"))
                count++;
        }
        return count;
    }

    private bool IsTileEligibleForFertilizer(Farm farm, Point tile, string fertQualifiedId, FarmZoneArea? zone)
    {
        if (_skippedTiles.Contains(tile))
            return false;
        if (zone != null && !zone.ContainsCropTile(tile))
            return false;
        return farm.terrainFeatures.TryGetValue(new Vector2(tile.X, tile.Y), out TerrainFeature? tf)
            && tf is HoeDirt dirt
            && !dirt.HasFertilizer()
            && dirt.CanApplyFertilizer(fertQualifiedId);
    }

    private Point? FindNearestEligibleSoilTile(Farm farm, Point origin, string fertQualifiedId, FarmZoneArea? zone)
    {
        Point? best = null;
        int bestDist = int.MaxValue;

        foreach (var kv in farm.terrainFeatures.Pairs)
        {
            if (kv.Value is not HoeDirt dirt || dirt.HasFertilizer())
                continue;

            Point p = kv.Key.ToPoint();
            if (_skippedTiles.Contains(p))
                continue;
            if (zone != null && !zone.ContainsCropTile(p))
                continue;
            if (!dirt.CanApplyFertilizer(fertQualifiedId))
                continue;

            int dist = Math.Abs(p.X - origin.X) + Math.Abs(p.Y - origin.Y);
            if (dist < bestDist)
            {
                bestDist = dist;
                best = p;
            }
        }

        return best;
    }

    private int QueueReadyFertilizerFetches(int need, WorkerMemory? memory)
    {
        int queued = 0;
        ChestRef? personalTool = memory?.GetPersonalToolChest();
        var matchingIds = GetAllowedFertilizerItemIds(_preferredFertilizer);

        foreach (GameLocation loc in EnumerateFarmAndHomeLocations())
        {
            string locName = loc.NameOrUniqueName;
            foreach (var kv in loc.objects.Pairs)
            {
                if (queued >= need)
                    return queued;
                if (kv.Value is not Chest c || !c.playerChest.Value)
                    continue;
                Point tile = kv.Key.ToPoint();
                if (personalTool != null && personalTool.Matches(locName, tile))
                    continue;

                foreach (Item? it in c.GetItemsForPlayer())
                {
                    if (it is SObject o && matchingIds.Contains(o.ItemId) && o.Stack > 0)
                    {
                        int take = Math.Min(o.Stack, need - queued);
                        if (take > 0)
                        {
                            _chestFetchQueue.Enqueue((locName, tile, o.ItemId, take));
                            queued += take;
                            if (queued >= need)
                                return queued;
                        }
                    }
                }
            }
        }

        return queued;
    }

    private bool TrySelectCraftableFertilizerRecipe(
        int desiredCount,
        WorkerMemory? memory,
        out string bestRecipeName,
        out string bestDisplayZh,
        out int bestCraftableCount,
        out List<(string LocName, Point Tile, string WantItemId, int WantQty)> fetches)
    {
        bestRecipeName = string.Empty;
        bestDisplayZh = string.Empty;
        bestCraftableCount = 0;
        fetches = new List<(string, Point, string, int)>();

        Farmer? p = Game1.player;
        if (p == null)
            return false;

        // Build fast availability map: bag + all non-tool Farm/Home chests
        var bagStock = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (Item? it in p.Items)
        {
            if (it is SObject o && o.Stack > 0)
                bagStock[o.ItemId] = bagStock.GetValueOrDefault(o.ItemId) + o.Stack;
        }

        var chestEntries = new List<(string LocName, Point Tile, string ItemId, int Stack)>();
        var totalStock = new Dictionary<string, int>(bagStock, StringComparer.OrdinalIgnoreCase);
        ChestRef? personalTool = memory?.GetPersonalToolChest();

        foreach (GameLocation loc in EnumerateFarmAndHomeLocations())
        {
            string locName = loc.NameOrUniqueName;
            foreach (var kv in loc.objects.Pairs)
            {
                if (kv.Value is not Chest c || !c.playerChest.Value)
                    continue;
                Point tile = kv.Key.ToPoint();
                if (personalTool != null && personalTool.Matches(locName, tile))
                    continue;

                foreach (Item? it in c.GetItemsForPlayer())
                {
                    if (it is SObject o && o.Stack > 0)
                    {
                        chestEntries.Add((locName, tile, o.ItemId, o.Stack));
                        totalStock[o.ItemId] = totalStock.GetValueOrDefault(o.ItemId) + o.Stack;
                    }
                }
            }
        }

        // Candidate unlocked fertilizer recipes (preferring user-specified, otherwise Basic Fertilizer / highest craftable yield)
        IEnumerable<FertilizerDef> candidates = CropFertilizers.Where(f => p.craftingRecipes.ContainsKey(f.RecipeName));
        if (!string.IsNullOrWhiteSpace(_preferredFertilizer))
        {
            var matched = candidates.Where(f => MatchesFertilizerDef(f, _preferredFertilizer!)).ToList();
            if (matched.Count > 0)
                candidates = matched;
        }

        FertilizerDef? chosen = null;
        CraftingRecipe? chosenRecipeObj = null;
        int bestScore = int.MinValue;
        int chosenMaxCrafts = 0;

        foreach (FertilizerDef def in candidates)
        {
            CraftingRecipe recipe;
            try
            {
                recipe = new CraftingRecipe(def.RecipeName, isCookingRecipe: false);
            }
            catch
            {
                continue;
            }

            // Skip recipes that require raw Fish category ("-4") unless explicitly requested by user, so we never consume prized fish!
            if (string.IsNullOrWhiteSpace(_preferredFertilizer) && recipe.recipeList.ContainsKey("-4"))
                continue;

            int maxCrafts = int.MaxValue;
            foreach (var req in recipe.recipeList)
            {
                if (req.Key.StartsWith('-'))
                {
                    maxCrafts = 0;
                    break;
                }
                int avail = totalStock.GetValueOrDefault(req.Key, 0);
                maxCrafts = Math.Min(maxCrafts, avail / Math.Max(1, req.Value));
            }

            if (maxCrafts <= 0 || maxCrafts == int.MaxValue)
                continue;

            int usefulCrafts = Math.Min(maxCrafts, desiredCount);
            int score = usefulCrafts * 10 + def.Priority;
            if (score > bestScore)
            {
                bestScore = score;
                chosen = def;
                chosenRecipeObj = recipe;
                chosenMaxCrafts = maxCrafts;
            }
        }

        if (chosen == null || chosenRecipeObj == null)
            return false;

        int craftTarget = Math.Min(chosenMaxCrafts, Math.Clamp(desiredCount, 1, 200));
        bestRecipeName = chosen.RecipeName;
        bestDisplayZh = chosen.DisplayZh;
        bestCraftableCount = craftTarget;

        // Plan exact chest pulls only for ingredients missing from inventory
        foreach (var req in chosenRecipeObj.recipeList)
        {
            int totalNeed = req.Value * craftTarget;
            int inBag = bagStock.GetValueOrDefault(req.Key, 0);
            int missing = Math.Max(0, totalNeed - inBag);
            if (missing <= 0)
                continue;

            foreach (var ce in chestEntries)
            {
                if (missing <= 0)
                    break;
                if (!string.Equals(ce.ItemId, req.Key, StringComparison.OrdinalIgnoreCase))
                    continue;
                int pull = Math.Min(ce.Stack, missing);
                if (pull > 0)
                {
                    fetches.Add((ce.LocName, ce.Tile, ce.ItemId, pull));
                    missing -= pull;
                }
            }
        }

        return true;
    }

    private static void TakeItemsFromChest(Chest chest, string itemId, int maxQty)
    {
        Farmer? p = Game1.player;
        if (p == null)
            return;

        var items = chest.GetItemsForPlayer();
        int taken = 0;

        for (int i = 0; i < items.Count && taken < maxQty; i++)
        {
            if (items[i] is not SObject o || !string.Equals(o.ItemId, itemId, StringComparison.OrdinalIgnoreCase) || o.Stack <= 0)
                continue;
            if (!InventoryHelper.CanAcceptItem(o))
                continue;

            int qty = Math.Min(o.Stack, maxQty - taken);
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
                if (split is SObject so)
                    so.Quality = o.Quality;
                if (p.addItemToInventoryBool(split))
                {
                    o.Stack -= qty;
                    taken += qty;
                }
            }
        }

        chest.clearNulls();
    }

    private static int CountBagFertilizer(string? preferred)
    {
        Farmer? p = Game1.player;
        if (p == null)
            return 0;

        var allowed = GetAllowedFertilizerItemIds(preferred);
        int sum = 0;
        foreach (Item? it in p.Items)
        {
            if (it is SObject o && allowed.Contains(o.ItemId))
                sum += o.Stack;
        }
        return sum;
    }

    private static int FindBestFertilizerSlotInBag(string? preferred)
    {
        Farmer? p = Game1.player;
        if (p == null)
            return -1;

        var allowed = GetAllowedFertilizerItemIds(preferred);
        int bestSlot = -1;
        int bestPrio = int.MinValue;

        for (int i = 0; i < p.Items.Count; i++)
        {
            if (p.Items[i] is not SObject o || !allowed.Contains(o.ItemId))
                continue;

            FertilizerDef? def = CropFertilizers.FirstOrDefault(f => string.Equals(f.ItemId, o.ItemId, StringComparison.OrdinalIgnoreCase));
            int prio = def?.Priority ?? 10;
            if (prio > bestPrio)
            {
                bestPrio = prio;
                bestSlot = i;
            }
        }

        return bestSlot;
    }

    private static HashSet<string> GetAllowedFertilizerItemIds(string? preferred)
    {
        if (string.IsNullOrWhiteSpace(preferred))
            return CropFertilizerItemIds;

        var matched = CropFertilizers
            .Where(f => MatchesFertilizerDef(f, preferred!))
            .Select(f => f.ItemId)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        return matched.Count > 0 ? matched : CropFertilizerItemIds;
    }

    private static bool MatchesFertilizerDef(FertilizerDef def, string query)
    {
        string q = query.Trim().ToLowerInvariant();
        if (def.DisplayZh.Contains(q, StringComparison.OrdinalIgnoreCase) ||
            def.RecipeName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(def.ItemId, q, StringComparison.OrdinalIgnoreCase))
            return true;

        if (q.Contains("保湿") && def.RecipeName.Contains("Retaining", StringComparison.OrdinalIgnoreCase))
            return true;
        if ((q.Contains("生长") || q.Contains("加速") || q.Contains("激素")) && def.RecipeName.Contains("Speed", StringComparison.OrdinalIgnoreCase))
            return true;
        if (q.Contains("高级") && def.RecipeName.Contains("Quality", StringComparison.OrdinalIgnoreCase))
            return true;
        if (q.Contains("初级") && def.RecipeName.Contains("Basic", StringComparison.OrdinalIgnoreCase))
            return true;
        if (q.Contains("顶级") && def.RecipeName.Contains("Deluxe", StringComparison.OrdinalIgnoreCase))
            return true;

        return false;
    }

    private static IEnumerable<GameLocation> EnumerateFarmAndHomeLocations()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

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
