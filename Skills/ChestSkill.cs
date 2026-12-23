using DeepSeekWorker.Core;
using DeepSeekWorker.Movement;
using Microsoft.Xna.Framework;
using StardewModdingAPI;
using StardewValley;
using StardewValley.Objects;
using SObject = StardewValley.Object;

namespace DeepSeekWorker.Skills;

public enum ChestDepositMode
{
    /// <summary>Deposit general resources (wood, stone, ores, fish, forage) while avoiding dedicated crop/tool chests.</summary>
    General,
    /// <summary>Deposit ONLY harvested crops (vegetables, fruits, flowers) into the dedicated Crop Chest.</summary>
    CropsOnly,
    /// <summary>Store THIS AI's own recorded tools into its Personal Tool Chest and record them in WorkerMemory.</summary>
    StoreOwnTools,
    /// <summary>Retrieve THIS AI's own previously stored tools back from its Personal Tool Chest (strict ownership check).</summary>
    RetrieveOwnTools
}

/// <summary>
/// Multiplayer-safe chest skill using native NetMutex locking.
/// Respects dedicated Crop Chest, Personal Tool Chest, and strict tool ownership records
/// so crops stay organized and other players' tools are never touched.
/// </summary>
public sealed class ChestSkill : IBotTask
{
    private readonly string _targetMap;
    private readonly ChestDepositMode _mode;
    private readonly string? _specificToolCategory;
    private readonly HashSet<Point> _visitedChests = new();

    private TravelToLocationTask? _travel;
    private string? _resolvedDestLocation;
    private Point? _currentChestTile;
    private bool _pathStarted;
    private bool _waitingForMutex;
    private int _mutexWaitTicks;
    private int _transferredCount;
    private bool _fallbackToHomeTried;
    private bool _autoCraftAttempted;

    public string Name => _mode switch
    {
        ChestDepositMode.CropsOnly => "DepositCrops",
        ChestDepositMode.StoreOwnTools => "StoreOwnTools",
        ChestDepositMode.RetrieveOwnTools => "RetrieveOwnTools",
        _ => "DepositChests"
    };

    public string Summary => _mode switch
    {
        ChestDepositMode.CropsOnly => "把成熟作物放进专门的作物箱",
        ChestDepositMode.StoreOwnTools => "把自己的工具存进专属工具箱",
        ChestDepositMode.RetrieveOwnTools => string.IsNullOrEmpty(_specificToolCategory)
            ? "回专属工具箱取回自己的工具"
            : $"回专属工具箱取回自己的{_specificToolCategory}",
        _ => $"回{LocationGraph.FormatDisplayName(_targetMap)}把资源存入箱子"
    };

    public ChestSkill(string? targetMap = null, ChestDepositMode mode = ChestDepositMode.General, string? specificToolCategory = null)
    {
        _targetMap = string.IsNullOrWhiteSpace(targetMap) ? "Farm" : targetMap.Trim();
        _mode = mode;
        _specificToolCategory = specificToolCategory;
    }

    public TaskTickResult Tick(BotContext ctx)
    {
        if (Game1.player == null || Game1.currentLocation == null || Game1.isWarping || Game1.globalFade || Game1.eventUp)
            return TaskTickResult.Running();

        if (_waitingForMutex)
        {
            _mutexWaitTicks++;
            if (_mutexWaitTicks > 120)
            {
                _waitingForMutex = false;
                if (_currentChestTile.HasValue)
                    _visitedChests.Add(_currentChestTile.Value);
                _currentChestTile = null;
                _pathStarted = false;
            }
            return TaskTickResult.Running();
        }

        // Pre-check whether there is anything left to transfer
        if (_mode == ChestDepositMode.General && GetGeneralDepositableSlots(ctx.Config.FoodReserveStacks).Count == 0)
            return TaskTickResult.Completed(_transferredCount > 0 ? $"已存入 {_transferredCount} 个资源到箱子" : "背包没有需要存入箱子的普通资源");

        if (_mode == ChestDepositMode.CropsOnly && GetCropSlots().Count == 0)
            return TaskTickResult.Completed(_transferredCount > 0 ? $"已将 {_transferredCount} 个作物放进专属作物箱" : "背包没有需要存放的作物");

        if (_mode == ChestDepositMode.StoreOwnTools && GetOwnToolSlotsToStore(ctx).Count == 0)
            return TaskTickResult.Completed(_transferredCount > 0 ? $"已将自己的 {_transferredCount} 件工具放进专属工具箱并记好账本" : "身上没有需要存入箱子的个人工具");

        if (_mode == ChestDepositMode.RetrieveOwnTools && _transferredCount > 0)
            return TaskTickResult.Completed($"已从专属工具箱取回自己的 {_transferredCount} 件工具");

        // Resolve target location & specific chest for dedicated modes!
        if (!ResolveDestination(ctx, out string destLocation, out Point? pinnedChestTile, out string? resolveError))
        {
            // Auto-craft & place our own Personal Tool Chest beside our Cabin if missing!
            if (_mode == ChestDepositMode.StoreOwnTools && !_autoCraftAttempted)
            {
                _autoCraftAttempted = true;
                ctx.Notify("我还没有自己的专属工具箱，我现在自己砍木头做一个放小屋旁边！", false);
                ctx.Tasks.PushInterrupt(new BuildOwnChestSkill(OwnChestRole.PersonalToolChest), ctx);
                return TaskTickResult.Running();
            }

            return TaskTickResult.Failed(resolveError ?? "未找到合适箱子");
        }

        if (!string.Equals(Game1.currentLocation.NameOrUniqueName, destLocation, StringComparison.OrdinalIgnoreCase))
        {
            _travel ??= new TravelToLocationTask(destLocation);
            TaskTickResult nav = _travel.Tick(ctx);
            if (nav.State == TaskTickState.Failed)
                return TaskTickResult.Failed($"前往箱子所在地图失败: {nav.Message}");
            return TaskTickResult.Running();
        }

        _travel = null;

        // Pick chest tile inside current location
        if (!_currentChestTile.HasValue)
        {
            if (pinnedChestTile.HasValue)
            {
                if (_visitedChests.Contains(pinnedChestTile.Value))
                {
                    return _mode switch
                    {
                        ChestDepositMode.CropsOnly => TryCraftOverflowChest(ctx, OwnChestRole.CropChest, "专属作物箱满了，我自己再做一个新作物箱放小屋旁！"),
                        ChestDepositMode.StoreOwnTools => TryCraftOverflowChest(ctx, OwnChestRole.PersonalToolChest, "专属工具箱满了，我自己再做一个放小屋旁！"),
                        ChestDepositMode.RetrieveOwnTools => TaskTickResult.Failed("专属工具箱里未找到我登记存放的工具（绝不拿别人的工具）"),
                        _ => TaskTickResult.Completed($"已存入 {_transferredCount} 个物品")
                    };
                }
                _currentChestTile = pinnedChestTile.Value;
                _pathStarted = false;
            }
            else
            {
                Point? bestChest = FindBestChestTile(Game1.currentLocation, Game1.player.TilePoint, ctx);
                if (bestChest.HasValue)
                {
                    _currentChestTile = bestChest.Value;
                    _pathStarted = false;
                }
                else
                {
                    if (_mode == ChestDepositMode.General && !_fallbackToHomeTried &&
                        !string.Equals(destLocation, LocationGraph.GetPlayerHomeLocationName(), StringComparison.OrdinalIgnoreCase))
                    {
                        _fallbackToHomeTried = true;
                        _resolvedDestLocation = null;
                        _visitedChests.Clear();
                        return TaskTickResult.Running();
                    }

                    if (_mode == ChestDepositMode.CropsOnly)
                    {
                        if (!_autoCraftAttempted)
                        {
                            _autoCraftAttempted = true;
                            _visitedChests.Clear();
                            ctx.Notify("农场没有可用的专门作物箱，我自己做一个新的翠绿色作物箱放我小屋旁！", false);
                            ctx.Tasks.PushInterrupt(new BuildOwnChestSkill(OwnChestRole.CropChest), ctx);
                            return TaskTickResult.Running();
                        }

                        return _transferredCount > 0
                            ? TaskTickResult.Completed($"已存入 {_transferredCount} 个作物到作物箱")
                            : TaskTickResult.Failed("未能制作或找到可用的专门作物箱");
                    }

                    if (_mode == ChestDepositMode.General && !_autoCraftAttempted && _transferredCount == 0)
                    {
                        _autoCraftAttempted = true;
                        _visitedChests.Clear();
                        ctx.Notify("农场没有空余资源箱了，我自己做一个新箱子放我小屋旁！", false);
                        ctx.Tasks.PushInterrupt(new BuildOwnChestSkill(OwnChestRole.GeneralResourceChest), ctx);
                        return TaskTickResult.Running();
                    }

                    return _transferredCount > 0
                        ? TaskTickResult.Completed($"已存入 {_transferredCount} 个物品（剩余箱子已满）")
                        : TaskTickResult.Failed($"在 {LocationGraph.FormatDisplayName(destLocation)} 未找到可用箱子");
                }
            }
        }

        Point chestTile = _currentChestTile.Value;

        if (!TilePathfinder.IsAdjacent(Game1.player.TilePoint, chestTile))
        {
            if (!_pathStarted)
            {
                _pathStarted = true;
                if (!ctx.Pathfinder.StartPath(Game1.currentLocation, chestTile, adjacentOnly: true))
                {
                    _visitedChests.Add(chestTile);
                    _currentChestTile = null;
                    _pathStarted = false;
                    return TaskTickResult.Running();
                }
            }

            if (ctx.Pathfinder.TickFollow(ctx.Player) == PathFollowStatus.StuckOrUnreachable)
            {
                _visitedChests.Add(chestTile);
                _currentChestTile = null;
                _pathStarted = false;
            }
            return TaskTickResult.Running();
        }

        ctx.Pathfinder.Clear(ctx.Player);
        ctx.Player.FaceTile(chestTile);

        if (!Game1.currentLocation.objects.TryGetValue(new Vector2(chestTile.X, chestTile.Y), out SObject? obj) ||
            obj is not Chest chest || !chest.playerChest.Value)
        {
            _visitedChests.Add(chestTile);
            _currentChestTile = null;
            _pathStarted = false;
            return TaskTickResult.Running();
        }

        _waitingForMutex = true;
        _mutexWaitTicks = 0;

        string currLocName = Game1.currentLocation.NameOrUniqueName;
        chest.GetMutex().RequestLock(
            acquired: () =>
            {
                try
                {
                    ExecuteChestOperation(chest, currLocName, chestTile, ctx);
                }
                finally
                {
                    chest.GetMutex().ReleaseLock();
                    _visitedChests.Add(chestTile);
                    _currentChestTile = null;
                    _pathStarted = false;
                    _waitingForMutex = false;
                }
            },
            failed: () =>
            {
                _visitedChests.Add(chestTile);
                _currentChestTile = null;
                _pathStarted = false;
                _waitingForMutex = false;
            });

        return TaskTickResult.Running();
    }

    private TaskTickResult TryCraftOverflowChest(BotContext ctx, OwnChestRole role, string msg)
    {
        if (!_autoCraftAttempted)
        {
            _autoCraftAttempted = true;
            _visitedChests.Clear();
            ctx.Notify(msg, false);
            ctx.Tasks.PushInterrupt(new BuildOwnChestSkill(role), ctx);
            return TaskTickResult.Running();
        }

        return _transferredCount > 0
            ? TaskTickResult.Completed($"已存入 {_transferredCount} 个物品（箱子已满）")
            : TaskTickResult.Failed("箱子已满且暂时无法新建箱子");
    }

    public void OnSuspend(BotContext ctx)
    {
        _pathStarted = false;
        _travel?.OnSuspend(ctx);
        ctx.Pathfinder.Clear(ctx.Player);
    }

    private bool ResolveDestination(BotContext ctx, out string destLocation, out Point? pinnedTile, out string? error)
    {
        destLocation = string.Empty;
        pinnedTile = null;
        error = null;

        if (_mode == ChestDepositMode.CropsOnly)
        {
            ChestRef? cropRef = ctx.Memory.GetCropChest();
            if (cropRef != null && WorkerMemory.ResolveLiveChest(cropRef) != null)
            {
                destLocation = cropRef.LocationName;
                pinnedTile = cropRef.ToPoint();
                return true;
            }

            // Auto-locate on Farm: prefer a chest that already holds crops or an empty chest (not personal tool chest)
            destLocation = "Farm";
            return true;
        }

        if (_mode is ChestDepositMode.StoreOwnTools or ChestDepositMode.RetrieveOwnTools)
        {
            ChestRef? toolRef = ctx.Memory.GetPersonalToolChest();
            if (toolRef != null && WorkerMemory.ResolveLiveChest(toolRef) != null)
            {
                destLocation = toolRef.LocationName;
                pinnedTile = toolRef.ToPoint();
                return true;
            }

            // Default personal tool chest: first player chest inside this AI farmhand's OWN Cabin!
            string homeLocName = LocationGraph.GetPlayerHomeLocationName();
            GameLocation? homeLoc = Game1.getLocationFromName(homeLocName);
            if (homeLoc != null)
            {
                foreach (var kv in homeLoc.objects.Pairs)
                {
                    if (kv.Value is Chest c && c.playerChest.Value)
                    {
                        Point pt = kv.Key.ToPoint();
                        ctx.Memory.SetPersonalToolChest(homeLocName, pt);
                        ctx.Notify($"已自动把小屋内的箱子 ({pt.X},{pt.Y}) 设为我的专属工具箱", false);
                        destLocation = homeLocName;
                        pinnedTile = pt;
                        return true;
                    }
                }
            }

            error = $"还没有我的专属工具箱！请在我小屋里放一个箱子，或在农场箱子旁发 {ctx.Config.TriggerPrefix} 设工具箱 指定给我（我绝不乱碰别人的箱子）";
            return false;
        }

        // General deposit mode
        if (_resolvedDestLocation == null)
        {
            _resolvedDestLocation = _fallbackToHomeTried
                ? LocationGraph.GetPlayerHomeLocationName()
                : LocationGraph.ResolveLocationName(_targetMap);
        }
        destLocation = _resolvedDestLocation;
        return true;
    }

    private void ExecuteChestOperation(Chest chest, string locName, Point chestTile, BotContext ctx)
    {
        Farmer? p = Game1.player;
        if (p == null)
            return;

        switch (_mode)
        {
            case ChestDepositMode.General:
            {
                HashSet<int> slots = GetGeneralDepositableSlots(ctx.Config.FoodReserveStacks);
                int moved = DepositSlots(p, chest, slots);
                _transferredCount += moved;
                ctx.Monitor.Log($"[ChestSkill] General deposited {moved} items.", LogLevel.Info);
                break;
            }

            case ChestDepositMode.CropsOnly:
            {
                HashSet<int> slots = GetCropSlots();
                int moved = DepositSlots(p, chest, slots);
                _transferredCount += moved;
                if (moved > 0 && ctx.Memory.GetCropChest() == null)
                {
                    // Remember this chest automatically as our dedicated Crop Chest!
                    ctx.Memory.SetCropChest(locName, chestTile);
                    ctx.Notify($"已自动记住专门放作物的箱子：{LocationGraph.FormatDisplayName(locName)} ({chestTile.X},{chestTile.Y})（随时可用 {ctx.Config.TriggerPrefix} 设作物箱 更改）", false);
                }
                ctx.Monitor.Log($"[ChestSkill] Crop deposited {moved} items into ({chestTile.X},{chestTile.Y}).", LogLevel.Info);
                break;
            }

            case ChestDepositMode.StoreOwnTools:
            {
                ctx.Memory.SyncOwnedToolsFromInventory();
                HashSet<int> slots = GetOwnToolSlotsToStore(ctx);
                int storedTools = 0;

                foreach (int slot in slots)
                {
                    if (p.Items[slot] is not Tool tool)
                        continue;

                    Item? leftover = chest.addItem(tool);
                    if (leftover == null)
                    {
                        p.Items[slot] = null;
                        ctx.Memory.MarkToolStoredInOwnChest(tool);
                        storedTools++;
                    }
                }

                _transferredCount += storedTools;
                ctx.Monitor.Log($"[ChestSkill] Stored {storedTools} owned tool(s) into personal tool chest.", LogLevel.Info);
                break;
            }

            case ChestDepositMode.RetrieveOwnTools:
            {
                var items = chest.GetItemsForPlayer();
                int taken = 0;

                for (int i = 0; i < items.Count; i++)
                {
                    Item? item = items[i];
                    if (item is not Tool tool)
                        continue;

                    // STRICT CHECK: only retrieve tools explicitly recorded as owned by THIS AI!
                    if (!ctx.Memory.IsMyRecordedStoredTool(tool, _specificToolCategory))
                        continue;

                    if (p.addItemToInventoryBool(tool))
                    {
                        items[i] = null;
                        ctx.Memory.MarkToolRetrievedToInventory(tool);
                        taken++;
                        ctx.Monitor.Log($"[ChestSkill] Retrieved OWN tool '{tool.DisplayName}' (Lv{tool.UpgradeLevel}) from personal chest.", LogLevel.Info);

                        if (!string.IsNullOrEmpty(_specificToolCategory))
                            break;
                    }
                }

                _transferredCount += taken;
                break;
            }
        }
    }

    private static int DepositSlots(Farmer p, Chest chest, HashSet<int> slots)
    {
        int moved = 0;
        foreach (int slot in slots)
        {
            Item? item = p.Items[slot];
            if (item == null)
                continue;

            int before = item.Stack;
            Item? leftover = chest.addItem(item);
            if (leftover == null)
            {
                p.Items[slot] = null;
                moved += before;
            }
            else if (leftover.Stack < before)
            {
                p.Items[slot] = leftover;
                moved += (before - leftover.Stack);
            }
        }
        return moved;
    }

    private Point? FindBestChestTile(GameLocation loc, Point origin, BotContext ctx)
    {
        ChestRef? cropRef = ctx.Memory.GetCropChest();
        ChestRef? toolRef = ctx.Memory.GetPersonalToolChest();
        string locName = loc.NameOrUniqueName;

        Point? best = null;
        int bestScore = int.MinValue;

        if (_mode == ChestDepositMode.CropsOnly)
        {
            foreach (var kv in loc.objects.Pairs)
            {
                if (kv.Value is not Chest chest || !chest.playerChest.Value)
                    continue;
                Point tile = kv.Key.ToPoint();
                if (_visitedChests.Contains(tile))
                    continue;
                // Never dump crops into our personal tool chest!
                if (toolRef != null && toolRef.Matches(locName, tile))
                    continue;

                var chestItems = chest.GetItemsForPlayer();
                bool hasFree = chestItems.Count < chest.GetActualCapacity();
                int cropCountInChest = 0;
                int nonCropCountInChest = 0;
                foreach (Item? ci in chestItems)
                {
                    if (ci == null) continue;
                    if (IsCropItem(ci)) cropCountInChest++;
                    else nonCropCountInChest++;
                }

                if (!hasFree && cropCountInChest == 0)
                    continue;

                int dist = Math.Abs(tile.X - origin.X) + Math.Abs(tile.Y - origin.Y);
                // Strongly prefer a chest containing ONLY crops, next an empty chest, last mixed chest
                int score = (cropCountInChest > 0 && nonCropCountInChest == 0 ? 500 : 0)
                    + (chestItems.Count == 0 ? 250 : 0)
                    + cropCountInChest * 20
                    - nonCropCountInChest * 40
                    - dist;

                if (score > bestScore)
                {
                    bestScore = score;
                    best = tile;
                }
            }
            return best;
        }

        // General deposit: avoid dedicated Crop Chest and Personal Tool Chest!
        HashSet<int> slots = GetGeneralDepositableSlots(ctx.Config.FoodReserveStacks);
        var depositableIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (Game1.player != null)
        {
            foreach (int s in slots)
                if (Game1.player.Items[s] != null)
                    depositableIds.Add(Game1.player.Items[s]!.QualifiedItemId);
        }

        foreach (var kv in loc.objects.Pairs)
        {
            if (kv.Value is not Chest chest || !chest.playerChest.Value)
                continue;
            Point tile = kv.Key.ToPoint();
            if (_visitedChests.Contains(tile))
                continue;
            if ((cropRef != null && cropRef.Matches(locName, tile)) ||
                (toolRef != null && toolRef.Matches(locName, tile)))
            {
                continue;
            }

            var chestItems = chest.GetItemsForPlayer();
            bool hasFreeSlot = chestItems.Count < chest.GetActualCapacity();
            int matchingStacks = chestItems.Count(ci => ci != null && depositableIds.Contains(ci.QualifiedItemId));
            if (!hasFreeSlot && matchingStacks == 0)
                continue;

            int dist = Math.Abs(tile.X - origin.X) + Math.Abs(tile.Y - origin.Y);
            int score = matchingStacks * 100 - dist;
            if (score > bestScore)
            {
                bestScore = score;
                best = tile;
            }
        }

        return best;
    }

    public static bool IsCropItem(Item item)
    {
        return item is SObject o && o.Category is SObject.VegetableCategory or SObject.FruitsCategory or SObject.flowersCategory;
    }

    private static HashSet<int> GetCropSlots()
    {
        var result = new HashSet<int>();
        Farmer? p = Game1.player;
        if (p == null)
            return result;

        for (int i = 0; i < p.Items.Count; i++)
        {
            if (p.Items[i] is Item it && IsCropItem(it))
                result.Add(i);
        }
        return result;
    }

    private HashSet<int> GetOwnToolSlotsToStore(BotContext ctx)
    {
        var result = new HashSet<int>();
        Farmer? p = Game1.player;
        if (p == null)
            return result;

        for (int i = 0; i < p.Items.Count; i++)
        {
            if (p.Items[i] is not Tool t)
                continue;

            if (!string.IsNullOrEmpty(_specificToolCategory))
            {
                string cat = WorkerMemory.ClassifyToolCategory(t);
                if (!string.Equals(cat, WorkerMemory.NormalizeCategory(_specificToolCategory), StringComparison.OrdinalIgnoreCase))
                    continue;
            }

            if (ctx.Memory.IsMyRecordedTool(t))
                result.Add(i);
        }
        return result;
    }

    private static HashSet<int> GetGeneralDepositableSlots(int foodReserveStacks)
    {
        var result = new HashSet<int>();
        Farmer? p = Game1.player;
        if (p == null)
            return result;

        var foodCandidates = new List<(int Slot, int Priority)>();
        for (int i = 0; i < p.Items.Count; i++)
        {
            if (p.Items[i] is SObject obj && RestockFoodSkill.IsAllowedConsumptionFood(obj))
            {
                // Reserve ONLY allowed rations (Seaweed / Joja Cola); fish and all other items deposit cleanly!
                int practical = RestockFoodSkill.GetFoodPriorityScore(obj);
                int score = practical * 10 + obj.Stack;
                foodCandidates.Add((i, score));
            }
        }

        var reservedFoodSlots = foodCandidates
            .OrderByDescending(x => x.Priority)
            .Take(Math.Max(0, foodReserveStacks))
            .Select(x => x.Slot)
            .ToHashSet();

        for (int i = 0; i < p.Items.Count; i++)
        {
            Item? item = p.Items[i];
            if (item == null)
                continue;

            // Never dump tools, wearables, BlastFishing water mines, TentKits, crops (belong in Crop Chest), or reserved food into general chests
            if (item is Tool || item is Ring || item is Boots || item is Hat || item is Clothing)
                continue;
            if (string.Equals(item.QualifiedItemId, BlastFishingBridge.WaterMineQualifiedId, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(item.ItemId, BlastFishingBridge.WaterMineItemId, StringComparison.OrdinalIgnoreCase))
                continue;
            if (string.Equals(item.QualifiedItemId, MineCampHelper.TentKitQualifiedId, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(item.ItemId, MineCampHelper.TentKitItemId, StringComparison.OrdinalIgnoreCase))
                continue;
            if (IsCropItem(item))
                continue;
            if (reservedFoodSlots.Contains(i))
                continue;

            result.Add(i);
        }

        return result;
    }
}
