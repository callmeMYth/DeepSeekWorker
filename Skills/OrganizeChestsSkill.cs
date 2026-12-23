using DeepSeekWorker.Core;
using DeepSeekWorker.Movement;
using Microsoft.Xna.Framework;
using StardewModdingAPI;
using StardewValley;
using StardewValley.Buildings;
using StardewValley.Menus;
using StardewValley.Objects;
using SObject = StardewValley.Object;

namespace DeepSeekWorker.Skills;

public enum StorageCategory
{
    Materials, // 材料类（最高优先级放在工作台 3x3 直连格！）：木头/石头/矿石/金属锭/煤炭/纤维/树液/怪物掉落/矿物宝石/种子/肥料
    Crops,     // 作物类：蔬菜、水果、花卉、野生采集物
    Food,      // 食物类：烹饪菜肴、工匠饮品/奶酪/果酱、蛋、奶、可食用补给
    Fish,      // 鱼类：鱼、贝类、鱼籽、海藻、鱼饵、鱼钩、炸鱼水雷
    ToolsGear, // 工具装备类：工具、武器、戒指、鞋子、帽子、衣服、饰品、书籍
    Misc       // 杂物装饰类：家具、机器、古物、垃圾、其他杂项
}

/// <summary>
/// Intelligent multiplayer-safe chest organizer:
/// 1. Scans the target map (prioritizing the sender's map / Farm / Shed containing a Workbench).
/// 2. Detects all Workbenches ("(BC)208") and assigns nearby chests by category:
///    - Materials chests get top priority on the 8 tiles directly touching the Workbench (3x3),
///      so crafting at the Workbench draws directly from organized material chests!
///    - Crops, Food, Fish, Tools/Gear, and Misc each get dedicated chests near the Workbench
///      (respecting the existing dedicated Crop Chest and strictly skipping the AI's own Personal Tool Chest!).
/// 3. Moves misplaced items LEGALLY by walking to each source/destination chest, acquiring its NetMutex lock,
///    transferring via the farmhand's inventory buffer (tracking exact carried items so the AI's own tools/food
///    are never touched and zero items can ever be lost), tinting uncolored chests by category, and calling
///    native <see cref="ItemGrabMenu.organizeItemsInList"/> on every sorted chest!
/// </summary>
public sealed class OrganizeChestsSkill : IBotTask
{
    private enum Phase
    {
        ResolveAndTravel,
        DepositOwnBagIfFull,
        ScanAndPlan,
        WalkToChest,
        ExecuteChestLock,
        ReturnLeftoversSafely,
        FinalizeOrganizePass
    }

    private enum ChestActionKind
    {
        TakeMisplaced,
        DropCarried,
        DropLeftover,
        SortOnly
    }

    private sealed class ChestSlotInfo
    {
        public Point Tile { get; init; }
        public int WorkbenchTier { get; init; } // 0 = touching Workbench 3x3, 1 = within 5 tiles, 2 = elsewhere
        public int DistanceToWorkbench { get; init; }
        public int Capacity { get; init; }
        public Dictionary<StorageCategory, int> CategoryCounts { get; } = new();
        public StorageCategory? AssignedCategory { get; set; }
    }

    private static readonly StorageCategory[] CategoryPriorityOrder =
    {
        StorageCategory.Materials,
        StorageCategory.Crops,
        StorageCategory.Food,
        StorageCategory.Fish,
        StorageCategory.ToolsGear,
        StorageCategory.Misc
    };

    private const int MaxSafetyIterations = 120;

    private readonly string? _requestedLocation;
    private readonly long _senderPlayerId;
    private readonly HashSet<Item> _carriedItems = new(ReferenceEqualityComparer.Instance);
    private readonly List<ChestSlotInfo> _managedChests = new();
    private readonly Dictionary<Point, StorageCategory> _chestAssignments = new();
    private readonly Dictionary<StorageCategory, List<Point>> _categoryChests = new();
    private readonly HashSet<Point> _unreachableChests = new();
    private readonly HashSet<Point> _temporarilyFullChests = new();
    private readonly Queue<Point> _finalSortQueue = new();

    private Phase _phase = Phase.ResolveAndTravel;
    private string? _targetMapName;
    private Point? _primaryWorkbenchTile;
    private TravelToLocationTask? _travel;
    private Point? _activeChestTile;
    private ChestActionKind _activeAction;
    private bool _pathStarted;
    private bool _waitingForMutex;
    private int _mutexWaitTicks;
    private int _cooldownTicks;
    private int _iterations;
    private int _movedStacksCount;
    private int _sortedChestsCount;
    private bool _ownBagDepositTried;
    private bool _shortageOfChests;
    private int _distinctActiveCategories;

    public string Name => "OrganizeChests";
    public string Summary => string.IsNullOrWhiteSpace(_requestedLocation)
        ? "帮玩家整理箱子并按分类归位到工作台附近"
        : $"整理{LocationGraph.FormatDisplayName(_requestedLocation)}的箱子并分类归位";

    public OrganizeChestsSkill(string? location = null, long senderPlayerId = 0)
    {
        _requestedLocation = string.IsNullOrWhiteSpace(location) ? null : location.Trim();
        _senderPlayerId = senderPlayerId;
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
                if (_activeChestTile.HasValue)
                    _unreachableChests.Add(_activeChestTile.Value);
                _activeChestTile = null;
                _pathStarted = false;
            }
            return TaskTickResult.Running();
        }

        if (_cooldownTicks > 0)
        {
            _cooldownTicks--;
            return TaskTickResult.Running();
        }

        if (Game1.activeClickableMenu != null)
            return TaskTickResult.Running();

        switch (_phase)
        {
            case Phase.ResolveAndTravel:
                return TickResolveAndTravel(ctx);

            case Phase.DepositOwnBagIfFull:
                return TickDepositOwnBagIfFull(ctx);

            case Phase.ScanAndPlan:
                return TickScanAndPlan(ctx);

            case Phase.WalkToChest:
                return TickWalkToChest(ctx);

            case Phase.ExecuteChestLock:
                return TickExecuteChestLock(ctx);

            case Phase.ReturnLeftoversSafely:
                return TickReturnLeftoversSafely(ctx);

            case Phase.FinalizeOrganizePass:
                return TickFinalizeOrganizePass(ctx);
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

    private TaskTickResult TickResolveAndTravel(BotContext ctx)
    {
        if (string.IsNullOrEmpty(_targetMapName))
        {
            _targetMapName = ResolveBestTargetMap(ctx);
            if (string.IsNullOrEmpty(_targetMapName))
                return TaskTickResult.Failed("没有找到可以整理的箱子区域");
        }

        if (!string.Equals(Game1.currentLocation.NameOrUniqueName, _targetMapName, StringComparison.OrdinalIgnoreCase))
        {
            _travel ??= new TravelToLocationTask(_targetMapName);
            TaskTickResult nav = _travel.Tick(ctx);
            if (nav.State == TaskTickState.Failed)
                return TaskTickResult.Failed($"前往 {LocationGraph.FormatDisplayName(_targetMapName)} 整理箱子失败: {nav.Message}");
            return TaskTickResult.Running();
        }

        _travel = null;
        _phase = Phase.DepositOwnBagIfFull;
        return TaskTickResult.Running();
    }

    private TaskTickResult TickDepositOwnBagIfFull(BotContext ctx)
    {
        // Need at least 2 free inventory slots to act as a smooth transfer buffer between chests!
        if (Game1.player.freeSpotsInInventory() < 2 && !_ownBagDepositTried)
        {
            _ownBagDepositTried = true;
            ctx.Notify("我背包快满了，先把手头收集的资源腾出来，再帮你给箱子全部分类整理！", false);
            ctx.Tasks.PushInterrupt(new ChestSkill(_targetMapName ?? "Farm", ChestDepositMode.General), ctx);
            return TaskTickResult.Running();
        }

        if (Game1.player.freeSpotsInInventory() < 1)
            return TaskTickResult.Failed("我背包里没有空位作为中转，无法搬运箱子里的物品（请先让我存工具或清出至少 1 格背包）");

        _phase = Phase.ScanAndPlan;
        return TaskTickResult.Running();
    }

    private TaskTickResult TickScanAndPlan(BotContext ctx)
    {
        GameLocation loc = Game1.currentLocation;
        string locName = loc.NameOrUniqueName;

        _managedChests.Clear();
        _chestAssignments.Clear();
        _categoryChests.Clear();
        _temporarilyFullChests.Clear();

        // 1. Locate all Workbenches in this map (Workbench type or "(BC)208")
        var workbenches = new List<Point>();
        foreach (var kv in loc.objects.Pairs)
        {
            if (kv.Value is Workbench || kv.Value?.QualifiedItemId == "(BC)208")
                workbenches.Add(kv.Key.ToPoint());
        }

        _primaryWorkbenchTile = workbenches.Count > 0 ? workbenches[0] : null;
        ChestRef? personalToolChest = ctx.Memory.GetPersonalToolChest();
        ChestRef? cropChestRef = ctx.Memory.GetCropChest();

        // 2. Discover all eligible player chests (strictly excluding AI's own Personal Tool Chest & special non-storage chests!)
        foreach (var kv in loc.objects.Pairs)
        {
            if (kv.Value is not Chest chest || !IsSortablePlayerChest(chest))
                continue;

            Point tile = kv.Key.ToPoint();
            if (_unreachableChests.Contains(tile))
                continue;

            // Never touch AI's private personal tool chest!
            if (personalToolChest != null && personalToolChest.Matches(locName, tile))
                continue;

            int minChebyshev = int.MaxValue;
            int minManhattan = int.MaxValue;
            foreach (Point wb in workbenches)
            {
                int cheb = Math.Max(Math.Abs(tile.X - wb.X), Math.Abs(tile.Y - wb.Y));
                int manh = Math.Abs(tile.X - wb.X) + Math.Abs(tile.Y - wb.Y);
                if (cheb < minChebyshev) minChebyshev = cheb;
                if (manh < minManhattan) minManhattan = manh;
            }

            int tier = workbenches.Count == 0
                ? 2
                : (minChebyshev <= 1 ? 0 : (minChebyshev <= 5 ? 1 : 2));

            var info = new ChestSlotInfo
            {
                Tile = tile,
                WorkbenchTier = tier,
                DistanceToWorkbench = workbenches.Count == 0 ? 0 : minManhattan,
                Capacity = Math.Max(1, chest.GetActualCapacity())
            };

            foreach (Item? item in chest.GetItemsForPlayer())
            {
                if (item == null) continue;
                StorageCategory cat = ClassifyItem(item);
                info.CategoryCounts[cat] = info.CategoryCounts.GetValueOrDefault(cat, 0) + 1;
            }

            _managedChests.Add(info);
        }

        if (_managedChests.Count == 0)
            return TaskTickResult.Failed($"在 {LocationGraph.FormatDisplayName(locName)} 没有找到可整理的玩家箱子");

        if (_managedChests.Count == 1)
        {
            // Only 1 chest: just walk over and neatly organize/merge stacks inside it!
            _finalSortQueue.Clear();
            _finalSortQueue.Enqueue(_managedChests[0].Tile);
            _phase = Phase.FinalizeOrganizePass;
            return TaskTickResult.Running();
        }

        // 3. Tally total stack counts per category across all managed chests
        var totalStacksByCat = new Dictionary<StorageCategory, int>();
        foreach (var ch in _managedChests)
        {
            foreach (var kv in ch.CategoryCounts)
                totalStacksByCat[kv.Key] = totalStacksByCat.GetValueOrDefault(kv.Key, 0) + kv.Value;
        }

        var activeCategories = CategoryPriorityOrder
            .Where(cat => totalStacksByCat.GetValueOrDefault(cat, 0) > 0)
            .ToList();

        _distinctActiveCategories = activeCategories.Count;
        if (activeCategories.Count == 0)
            return TaskTickResult.Completed($"{LocationGraph.FormatDisplayName(locName)} 的 {_managedChests.Count} 个箱子都是空的，不需要整理");

        // 4. Assign chests to categories (Materials FIRST into Workbench 3x3 touching chests!)
        AssignChestsToCategories(activeCategories, totalStacksByCat, cropChestRef, locName);

        // Log the sorting plan cleanly
        string wbTag = _primaryWorkbenchTile.HasValue
            ? $"以工作台({_primaryWorkbenchTile.Value.X},{_primaryWorkbenchTile.Value.Y})为核心"
            : "未检测到工作台，按区域集中分类";
        ctx.Monitor.Log($"[OrganizeChests] Planned sorting on {locName} ({wbTag}): {_managedChests.Count} chests for {activeCategories.Count} categories.", LogLevel.Info);

        string planPreview = BuildShortCategoryLayoutSummary();
        ctx.Notify($"开始整理 {LocationGraph.FormatDisplayName(locName)} 的箱子（{wbTag}）：{planPreview}", false);

        return ChooseNextMoveStep(ctx);
    }

    private void AssignChestsToCategories(
        List<StorageCategory> activeCategories,
        Dictionary<StorageCategory, int> totalStacksByCat,
        ChestRef? cropChestRef,
        string locName)
    {
        var unassigned = new List<ChestSlotInfo>(_managedChests);

        void Assign(ChestSlotInfo chestInfo, StorageCategory cat)
        {
            chestInfo.AssignedCategory = cat;
            _chestAssignments[chestInfo.Tile] = cat;
            if (!_categoryChests.TryGetValue(cat, out var list))
            {
                list = new List<Point>();
                _categoryChests[cat] = list;
            }
            list.Add(chestInfo.Tile);
            unassigned.Remove(chestInfo);
        }

        // First: if the dedicated Crop Chest is in this map and we have Crops, honor it (unless a Workbench-touching chest is better and unassigned)
        if (cropChestRef != null && activeCategories.Contains(StorageCategory.Crops))
        {
            ChestSlotInfo? existingCropChest = unassigned.FirstOrDefault(c => cropChestRef.Matches(locName, c.Tile));
            if (existingCropChest != null)
                Assign(existingCropChest, StorageCategory.Crops);
        }

        // Pass 1: Give EVERY active category at least 1 dedicated chest (Materials first -> claims Workbench 3x3 Tier 0!)
        foreach (StorageCategory cat in activeCategories)
        {
            if (_categoryChests.ContainsKey(cat) || unassigned.Count == 0)
                continue;

            // Score candidates: strongly prefer Workbench Tier 0/1, then prefer chest already holding the most items of this category!
            ChestSlotInfo best = unassigned
                .OrderBy(c => c.WorkbenchTier)
                .ThenBy(c => c.DistanceToWorkbench)
                .ThenByDescending(c => c.CategoryCounts.GetValueOrDefault(cat, 0))
                .ThenBy(c => c.CategoryCounts.Values.Sum()) // Prefer emptier chest on tie to minimize swaps
                .First();

            Assign(best, cat);
        }

        // Pass 2: If there are more chests left, allocate overflow chests to categories with large stack counts (> capacity * 0.75)
        foreach (StorageCategory cat in activeCategories.OrderByDescending(c => totalStacksByCat.GetValueOrDefault(c, 0)))
        {
            while (unassigned.Count > 0)
            {
                int currentCap = _categoryChests.TryGetValue(cat, out var assignedList)
                    ? assignedList.Sum(pt => _managedChests.First(m => m.Tile == pt).Capacity)
                    : 0;
                int needed = totalStacksByCat.GetValueOrDefault(cat, 0);

                if (needed <= (int)(currentCap * 0.8f))
                    break;

                ChestSlotInfo overflow = unassigned
                    .OrderBy(c => c.WorkbenchTier)
                    .ThenBy(c => c.DistanceToWorkbench)
                    .ThenByDescending(c => c.CategoryCounts.GetValueOrDefault(cat, 0))
                    .First();

                Assign(overflow, cat);
            }
        }

        // Pass 3: If fewer chests exist than active categories, merge remaining categories cleanly into nearest chest with space!
        _shortageOfChests = false;
        foreach (StorageCategory cat in activeCategories)
        {
            if (_categoryChests.ContainsKey(cat))
                continue;

            _shortageOfChests = true;
            // Fallback merge target: Misc -> Materials/ToolsGear, Food -> Crops, Fish -> Food/Crops, else least-loaded assigned chest
            StorageCategory fallbackCat = cat switch
            {
                StorageCategory.Misc when _categoryChests.ContainsKey(StorageCategory.Materials) => StorageCategory.Materials,
                StorageCategory.ToolsGear when _categoryChests.ContainsKey(StorageCategory.Materials) => StorageCategory.Materials,
                StorageCategory.Food when _categoryChests.ContainsKey(StorageCategory.Crops) => StorageCategory.Crops,
                StorageCategory.Fish when _categoryChests.ContainsKey(StorageCategory.Food) => StorageCategory.Food,
                _ => _categoryChests.Keys.OrderBy(k => totalStacksByCat.GetValueOrDefault(k, 0)).First()
            };

            _categoryChests[cat] = new List<Point>(_categoryChests[fallbackCat]);
        }

        // Any still-unassigned extra empty chests remain available as general overflow
        foreach (ChestSlotInfo leftover in unassigned)
        {
            _chestAssignments[leftover.Tile] = StorageCategory.Misc;
            if (!_categoryChests.TryGetValue(StorageCategory.Misc, out var list))
            {
                list = new List<Point>();
                _categoryChests[StorageCategory.Misc] = list;
            }
            list.Add(leftover.Tile);
        }
    }

    private TaskTickResult ChooseNextMoveStep(BotContext ctx)
    {
        GameLocation loc = Game1.currentLocation;
        _iterations++;
        PruneMissingCarriedItems();

        if (_iterations > MaxSafetyIterations)
        {
            if (_carriedItems.Count > 0)
            {
                _phase = Phase.ReturnLeftoversSafely;
                return TaskTickResult.Running();
            }
            return BeginFinalOrganizePass();
        }

        // 1. If we are currently carrying sorted items AND (inventory is low on free slots OR no more misplaced items to grab):
        //    deliver carried items to their assigned category chest first!
        if (_carriedItems.Count > 0)
        {
            Point? dropChest = FindBestDestinationChestForCarried(loc);
            bool bagTight = Game1.player.freeSpotsInInventory() <= 1;

            if (dropChest.HasValue && (bagTight || !HasAnySourceChestWithMisplacedItems(loc)))
            {
                _activeChestTile = dropChest.Value;
                _activeAction = ChestActionKind.DropCarried;
                _pathStarted = false;
                _phase = Phase.WalkToChest;
                return TaskTickResult.Running();
            }

            // Even if bag still has space, if we're already holding items for a chest, check if picking more is useful;
            // if no source chest left, drop what we hold!
            if (dropChest.HasValue && _carriedItems.Count >= 6)
            {
                _activeChestTile = dropChest.Value;
                _activeAction = ChestActionKind.DropCarried;
                _pathStarted = false;
                _phase = Phase.WalkToChest;
                return TaskTickResult.Running();
            }
        }

        // 2. If we have free inventory buffer slots, find nearest chest that still contains misplaced items!
        if (Game1.player.freeSpotsInInventory() >= 1)
        {
            Point? sourceChest = FindNearestChestWithMisplacedItems(loc, Game1.player.TilePoint);
            if (sourceChest.HasValue)
            {
                _activeChestTile = sourceChest.Value;
                _activeAction = ChestActionKind.TakeMisplaced;
                _pathStarted = false;
                _phase = Phase.WalkToChest;
                return TaskTickResult.Running();
            }
        }

        // 3. No more misplaced items in chests — deliver any remaining carried items!
        if (_carriedItems.Count > 0)
        {
            Point? dropChest = FindBestDestinationChestForCarried(loc);
            if (dropChest.HasValue)
            {
                _activeChestTile = dropChest.Value;
                _activeAction = ChestActionKind.DropCarried;
                _pathStarted = false;
                _phase = Phase.WalkToChest;
                return TaskTickResult.Running();
            }

            // All preferred target chests are 100% full -> safely place leftovers into ANY chest with space (NEVER lose items!)
            _phase = Phase.ReturnLeftoversSafely;
            return TaskTickResult.Running();
        }

        // 4. All items placed! Run final neat sort/color pass on every touched chest
        return BeginFinalOrganizePass();
    }

    private TaskTickResult BeginFinalOrganizePass()
    {
        _finalSortQueue.Clear();
        foreach (var ch in _managedChests)
        {
            if (!_unreachableChests.Contains(ch.Tile))
                _finalSortQueue.Enqueue(ch.Tile);
        }
        _phase = Phase.FinalizeOrganizePass;
        return TaskTickResult.Running();
    }

    private TaskTickResult TickWalkToChest(BotContext ctx)
    {
        if (!_activeChestTile.HasValue)
            return ChooseNextMoveStep(ctx);

        Point target = _activeChestTile.Value;
        if (TilePathfinder.IsAdjacent(Game1.player.TilePoint, target))
        {
            ctx.Pathfinder.Clear(ctx.Player);
            ctx.Player.FaceTile(target);
            _phase = Phase.ExecuteChestLock;
            return TaskTickResult.Running();
        }

        if (!_pathStarted)
        {
            _pathStarted = true;
            if (!ctx.Pathfinder.StartPath(Game1.currentLocation, target, adjacentOnly: true))
            {
                _unreachableChests.Add(target);
                _activeChestTile = null;
                _pathStarted = false;
                if (_activeAction == ChestActionKind.SortOnly)
                {
                    _phase = Phase.FinalizeOrganizePass;
                    return TaskTickResult.Running();
                }
                if (_activeAction == ChestActionKind.DropLeftover)
                {
                    _phase = Phase.ReturnLeftoversSafely;
                    return TaskTickResult.Running();
                }
                return ChooseNextMoveStep(ctx);
            }
        }

        if (ctx.Pathfinder.TickFollow(ctx.Player) == PathFollowStatus.StuckOrUnreachable)
        {
            _unreachableChests.Add(target);
            _activeChestTile = null;
            _pathStarted = false;
            if (_activeAction == ChestActionKind.SortOnly)
            {
                _phase = Phase.FinalizeOrganizePass;
                return TaskTickResult.Running();
            }
            if (_activeAction == ChestActionKind.DropLeftover)
            {
                _phase = Phase.ReturnLeftoversSafely;
                return TaskTickResult.Running();
            }
            return ChooseNextMoveStep(ctx);
        }

        return TaskTickResult.Running();
    }

    private TaskTickResult TickExecuteChestLock(BotContext ctx)
    {
        if (!_activeChestTile.HasValue)
            return ChooseNextMoveStep(ctx);

        GameLocation loc = Game1.currentLocation;
        Point tile = _activeChestTile.Value;

        if (!loc.objects.TryGetValue(new Vector2(tile.X, tile.Y), out SObject? obj) ||
            obj is not Chest chest || !IsSortablePlayerChest(chest))
        {
            _unreachableChests.Add(tile);
            _activeChestTile = null;
            return ChooseNextMoveStep(ctx);
        }

        _waitingForMutex = true;
        _mutexWaitTicks = 0;
        ChestActionKind action = _activeAction;

        chest.GetMutex().RequestLock(
            acquired: () =>
            {
                try
                {
                    switch (action)
                    {
                        case ChestActionKind.TakeMisplaced:
                            TakeMisplacedFromChest(chest, tile);
                            break;
                        case ChestActionKind.DropCarried:
                            DropCarriedIntoChest(chest, tile);
                            break;
                        case ChestActionKind.DropLeftover:
                            DropAllLeftoversIntoChest(chest);
                            break;
                        case ChestActionKind.SortOnly:
                            OrganizeAndTintChest(chest, tile);
                            _sortedChestsCount++;
                            break;
                    }
                }
                finally
                {
                    chest.GetMutex().ReleaseLock();
                    _waitingForMutex = false;
                    _activeChestTile = null;
                    _pathStarted = false;
                    _cooldownTicks = 8;
                }
            },
            failed: () =>
            {
                // Another player is currently viewing this chest -> skip it gracefully for now
                _waitingForMutex = false;
                _unreachableChests.Add(tile);
                _activeChestTile = null;
                _pathStarted = false;
            });

        return TransitionAfterAction(action, ctx);
    }

    private TaskTickResult TransitionAfterAction(ChestActionKind action, BotContext ctx)
    {
        if (_waitingForMutex)
        {
            // Async multiplayer lock still pending; set clean post-lock resume phase
            _phase = action switch
            {
                ChestActionKind.SortOnly => Phase.FinalizeOrganizePass,
                ChestActionKind.DropLeftover => Phase.ReturnLeftoversSafely,
                _ => Phase.WalkToChest // After callback sets _activeChestTile=null, TickWalkToChest invokes ChooseNextMoveStep!
            };
            return TaskTickResult.Running();
        }

        return action switch
        {
            ChestActionKind.SortOnly => TickFinalizeOrganizePass(ctx),
            ChestActionKind.DropLeftover => TickReturnLeftoversSafely(ctx),
            _ => ChooseNextMoveStep(ctx)
        };
    }

    private TaskTickResult TickReturnLeftoversSafely(BotContext ctx)
    {
        PruneMissingCarriedItems();
        if (_carriedItems.Count == 0)
            return BeginFinalOrganizePass();

        // Find ANY player chest in this map that still has capacity or stackable room so ZERO items are ever stranded
        GameLocation loc = Game1.currentLocation;
        Point origin = Game1.player.TilePoint;
        Point? fallback = null;
        int bestDist = int.MaxValue;

        foreach (var ch in _managedChests)
        {
            if (_unreachableChests.Contains(ch.Tile))
                continue;
            if (!loc.objects.TryGetValue(new Vector2(ch.Tile.X, ch.Tile.Y), out SObject? o) || o is not Chest c)
                continue;

            bool canFitAny = false;
            var items = c.GetItemsForPlayer();
            if (items.Count < c.GetActualCapacity())
            {
                canFitAny = true;
            }
            else
            {
                foreach (Item carried in _carriedItems)
                {
                    if (items.Any(ci => ci != null && ci.canStackWith(carried) && ci.Stack < ci.maximumStackSize()))
                    {
                        canFitAny = true;
                        break;
                    }
                }
            }

            if (!canFitAny)
                continue;

            int d = Math.Abs(ch.Tile.X - origin.X) + Math.Abs(ch.Tile.Y - origin.Y);
            if (d < bestDist)
            {
                bestDist = d;
                fallback = ch.Tile;
            }
        }

        if (!fallback.HasValue)
        {
            ctx.Notify("所有箱子都彻底装满啦！手里剩下的少量物品暂存在我背包里（绝不会丢失），多放个空箱子再喊我存！", true);
            return BeginFinalOrganizePass();
        }

        _activeChestTile = fallback.Value;
        _activeAction = ChestActionKind.DropLeftover;
        _pathStarted = false;
        _phase = Phase.WalkToChest;
        return TaskTickResult.Running();
    }

    private TaskTickResult TickFinalizeOrganizePass(BotContext ctx)
    {
        if (_activeChestTile.HasValue)
        {
            _phase = Phase.WalkToChest;
            return TaskTickResult.Running();
        }

        while (_finalSortQueue.Count > 0)
        {
            Point next = _finalSortQueue.Dequeue();
            if (_unreachableChests.Contains(next))
                continue;

            _activeChestTile = next;
            _activeAction = ChestActionKind.SortOnly;
            _pathStarted = false;
            _phase = Phase.WalkToChest;
            return TaskTickResult.Running();
        }

        // All done! Sync dedicated CropChest memory if a Crop chest was assigned on Farm
        if (string.Equals(Game1.currentLocation.NameOrUniqueName, "Farm", StringComparison.OrdinalIgnoreCase) &&
            _categoryChests.TryGetValue(StorageCategory.Crops, out var cropTiles) && cropTiles.Count > 0 &&
            ctx.Memory.GetCropChest() == null)
        {
            ctx.Memory.SetCropChest("Farm", cropTiles[0]);
        }

        ctx.Player.TrySendEmote("happy", minCooldownSeconds: 2.0);
        string wbInfo = _primaryWorkbenchTile.HasValue
            ? $"围绕工作台({_primaryWorkbenchTile.Value.X},{_primaryWorkbenchTile.Value.Y})"
            : $"{LocationGraph.FormatDisplayName(Game1.currentLocation.NameOrUniqueName)}";

        string layout = BuildShortCategoryLayoutSummary();
        string shortageTip = _shortageOfChests
            ? $"（当前箱子数 {_managedChests.Count} 少于物品种类 {_distinctActiveCategories}，在工作台旁多放几个箱子再整理就能完全一类一箱！）"
            : string.Empty;

        return TaskTickResult.Completed(
            $"箱子整理完成（{wbInfo}）！共分类搬运 {_movedStacksCount} 组物品、整理 {_sortedChestsCount} 只箱子：{layout}{shortageTip}");
    }

    private void TakeMisplacedFromChest(Chest chest, Point tile)
    {
        Farmer p = Game1.player;
        if (p == null)
            return;

        StorageCategory chestCat = _chestAssignments.GetValueOrDefault(tile, StorageCategory.Misc);
        var items = chest.GetItemsForPlayer();

        // First: if we are ALREADY carrying items that belong in THIS chest, drop them in right now while we hold the lock!
        DropMatchingCarriedInternal(chest, chestCat);

        // Second: pick up items inside this chest whose category does NOT belong here (and whose target chest isn't full)
        for (int i = items.Count - 1; i >= 0; i--)
        {
            if (p.freeSpotsInInventory() <= 0)
                break;

            Item? item = items[i];
            if (item == null)
                continue;

            StorageCategory itemCat = ClassifyItem(item);
            if (IsChestValidHomeForCategory(tile, itemCat))
                continue;

            // Only pick up if target category actually has an available (non-full) destination chest!
            if (!HasAvailableDestinationChest(itemCat, excludeTile: tile))
                continue;

            // Place into a clean empty inventory slot (avoid merging with AI's own carried stack so we track exact ownership!)
            int emptySlot = FindEmptyInventorySlot(p);
            if (emptySlot < 0)
                break;

            items[i] = null;
            p.Items[emptySlot] = item;
            _carriedItems.Add(item);
            _movedStacksCount++;
        }

        chest.clearNulls();
        _temporarilyFullChests.Remove(tile);
    }

    private void DropCarriedIntoChest(Chest chest, Point tile)
    {
        StorageCategory chestCat = _chestAssignments.GetValueOrDefault(tile, StorageCategory.Misc);
        int before = _carriedItems.Count;

        DropMatchingCarriedInternal(chest, chestCat);
        OrganizeAndTintChest(chest, tile);

        // If we tried to drop items here and couldn't fit any, mark this chest full for now so we use overflow chest!
        if (_carriedItems.Count == before && HasCarriedForCategory(chestCat))
            _temporarilyFullChests.Add(tile);
    }

    private void DropMatchingCarriedInternal(Chest chest, StorageCategory chestCat)
    {
        Farmer? p = Game1.player;
        if (p == null)
            return;

        for (int i = 0; i < p.Items.Count; i++)
        {
            Item? item = p.Items[i];
            if (item == null || !_carriedItems.Contains(item))
                continue;

            StorageCategory itemCat = ClassifyItem(item);
            if (itemCat != chestCat && !IsCategoryMappedToChestCategory(itemCat, chestCat))
                continue;

            Item? remainder = chest.addItem(item);
            if (remainder == null)
            {
                p.Items[i] = null;
                _carriedItems.Remove(item);
            }
            else
            {
                p.Items[i] = remainder;
                if (!ReferenceEquals(remainder, item))
                {
                    _carriedItems.Remove(item);
                    _carriedItems.Add(remainder);
                }
            }
        }
        chest.clearNulls();
    }

    private void DropAllLeftoversIntoChest(Chest chest)
    {
        Farmer? p = Game1.player;
        if (p == null)
            return;

        for (int i = 0; i < p.Items.Count; i++)
        {
            Item? item = p.Items[i];
            if (item == null || !_carriedItems.Contains(item))
                continue;

            Item? remainder = chest.addItem(item);
            if (remainder == null)
            {
                p.Items[i] = null;
                _carriedItems.Remove(item);
            }
            else
            {
                p.Items[i] = remainder;
                if (!ReferenceEquals(remainder, item))
                {
                    _carriedItems.Remove(item);
                    _carriedItems.Add(remainder);
                }
            }
        }
        chest.clearNulls();
    }

    private void OrganizeAndTintChest(Chest chest, Point tile)
    {
        chest.clearNulls();
        ItemGrabMenu.organizeItemsInList(chest.GetItemsForPlayer());

        // Only auto-tint default uncolored wooden chests so we never overwrite a player's custom color!
        if (chest.playerChoiceColor.Value == Color.Black && _chestAssignments.TryGetValue(tile, out StorageCategory cat))
        {
            chest.playerChoiceColor.Value = GetCategoryColor(cat);
        }
    }

    private bool IsChestValidHomeForCategory(Point tile, StorageCategory itemCat)
    {
        return _categoryChests.TryGetValue(itemCat, out var targets) && targets.Contains(tile);
    }

    private bool IsCategoryMappedToChestCategory(StorageCategory itemCat, StorageCategory chestCat)
    {
        if (itemCat == chestCat)
            return true;

        if (!_categoryChests.TryGetValue(itemCat, out var list) || list.Count == 0)
            return false;

        return _chestAssignments.TryGetValue(list[0], out StorageCategory mapped) && mapped == chestCat;
    }

    private bool HasAvailableDestinationChest(StorageCategory cat, Point excludeTile)
    {
        if (!_categoryChests.TryGetValue(cat, out var targets))
            return false;

        foreach (Point t in targets)
        {
            if (t == excludeTile || _unreachableChests.Contains(t) || _temporarilyFullChests.Contains(t))
                continue;
            return true;
        }
        return false;
    }

    private bool HasCarriedForCategory(StorageCategory chestCat)
    {
        foreach (Item it in _carriedItems)
        {
            if (IsCategoryMappedToChestCategory(ClassifyItem(it), chestCat))
                return true;
        }
        return false;
    }

    private Point? FindBestDestinationChestForCarried(GameLocation loc)
    {
        Point origin = Game1.player.TilePoint;
        Point? best = null;
        int bestDist = int.MaxValue;

        foreach (Item item in _carriedItems)
        {
            StorageCategory cat = ClassifyItem(item);
            if (!_categoryChests.TryGetValue(cat, out var targets))
                continue;

            foreach (Point pt in targets)
            {
                if (_unreachableChests.Contains(pt) || _temporarilyFullChests.Contains(pt))
                    continue;
                if (!loc.objects.TryGetValue(new Vector2(pt.X, pt.Y), out SObject? o) || o is not Chest)
                    continue;

                int dist = Math.Abs(pt.X - origin.X) + Math.Abs(pt.Y - origin.Y);
                if (dist < bestDist)
                {
                    bestDist = dist;
                    best = pt;
                }
            }
        }

        return best;
    }

    private bool HasAnySourceChestWithMisplacedItems(GameLocation loc)
    {
        return FindNearestChestWithMisplacedItems(loc, Game1.player.TilePoint).HasValue;
    }

    private Point? FindNearestChestWithMisplacedItems(GameLocation loc, Point origin)
    {
        Point? best = null;
        int bestDist = int.MaxValue;

        foreach (var ch in _managedChests)
        {
            if (_unreachableChests.Contains(ch.Tile))
                continue;
            if (!loc.objects.TryGetValue(new Vector2(ch.Tile.X, ch.Tile.Y), out SObject? o) || o is not Chest chest)
                continue;

            bool hasMisplaced = false;
            foreach (Item? item in chest.GetItemsForPlayer())
            {
                if (item == null) continue;
                StorageCategory cat = ClassifyItem(item);
                if (!IsChestValidHomeForCategory(ch.Tile, cat) && HasAvailableDestinationChest(cat, excludeTile: ch.Tile))
                {
                    hasMisplaced = true;
                    break;
                }
            }

            if (!hasMisplaced)
                continue;

            int dist = Math.Abs(ch.Tile.X - origin.X) + Math.Abs(ch.Tile.Y - origin.Y);
            if (dist < bestDist)
            {
                bestDist = dist;
                best = ch.Tile;
            }
        }

        return best;
    }

    private void PruneMissingCarriedItems()
    {
        if (Game1.player == null || _carriedItems.Count == 0)
            return;

        var inBag = new HashSet<Item>(ReferenceEqualityComparer.Instance);
        foreach (Item? it in Game1.player.Items)
        {
            if (it != null)
                inBag.Add(it);
        }

        _carriedItems.RemoveWhere(it => !inBag.Contains(it));
    }

    private string? ResolveBestTargetMap(BotContext ctx)
    {
        if (!string.IsNullOrEmpty(_requestedLocation))
            return LocationGraph.ResolveLocationName(_requestedLocation);

        // 1. Check the map where the commanding player is standing (great if they're standing next to a Workbench in a Shed!)
        Farmer? sender = _senderPlayerId != 0 ? Game1.GetPlayer(_senderPlayerId) : null;
        if (sender?.currentLocation != null && HasWorkbenchOrMultipleChests(sender.currentLocation, ctx.Memory))
            return sender.currentLocation.NameOrUniqueName;

        // 2. Check Farm outdoors (has Workbench? Always prefer the map with a Workbench!)
        Farm? farm = Game1.getFarm();
        if (farm != null && HasWorkbench(farm))
            return "Farm";

        // 3. Check any Shed or FarmHouse building on Farm that contains a Workbench!
        if (farm != null)
        {
            foreach (Building b in farm.buildings)
            {
                GameLocation? indoors = b?.indoors?.Value;
                if (indoors != null && HasWorkbench(indoors) && CountSortableChests(indoors, ctx.Memory) >= 1)
                    return indoors.NameOrUniqueName;
            }
        }

        // 4. Default to Farm if it has any sortable chests, else current location
        if (farm != null && CountSortableChests(farm, ctx.Memory) >= 1)
            return "Farm";

        return Game1.currentLocation?.NameOrUniqueName ?? "Farm";
    }

    private static bool HasWorkbench(GameLocation loc)
    {
        foreach (var kv in loc.objects.Pairs)
        {
            if (kv.Value is Workbench || kv.Value?.QualifiedItemId == "(BC)208")
                return true;
        }
        return false;
    }

    private static bool HasWorkbenchOrMultipleChests(GameLocation loc, WorkerMemory memory)
    {
        return HasWorkbench(loc) || CountSortableChests(loc, memory) >= 2;
    }

    private static int CountSortableChests(GameLocation loc, WorkerMemory memory)
    {
        ChestRef? personalTool = memory.GetPersonalToolChest();
        string locName = loc.NameOrUniqueName;
        int count = 0;

        foreach (var kv in loc.objects.Pairs)
        {
            if (kv.Value is Chest c && IsSortablePlayerChest(c))
            {
                if (personalTool != null && personalTool.Matches(locName, kv.Key.ToPoint()))
                    continue;
                count++;
            }
        }
        return count;
    }

    private static bool IsSortablePlayerChest(Chest chest)
    {
        if (!chest.playerChest.Value || chest.fridge.Value)
            return false;

        return chest.SpecialChestType is Chest.SpecialChestTypes.None or Chest.SpecialChestTypes.BigChest;
    }

    private static int FindEmptyInventorySlot(Farmer p)
    {
        for (int i = 0; i < p.MaxItems && i < p.Items.Count; i++)
        {
            if (p.Items[i] == null)
                return i;
        }
        return -1;
    }

    private string BuildShortCategoryLayoutSummary()
    {
        var parts = new List<string>();
        foreach (StorageCategory cat in CategoryPriorityOrder)
        {
            if (!_categoryChests.TryGetValue(cat, out var tiles) || tiles.Count == 0)
                continue;

            // Avoid duplicate listing if merged into another category's primary chest
            Point first = tiles[0];
            if (_chestAssignments.TryGetValue(first, out StorageCategory owner) && owner != cat)
                continue;

            parts.Add($"{CategoryNameZh(cat)}({first.X},{first.Y})");
        }
        return string.Join(" / ", parts);
    }

    /// <summary>
    /// Classifies any Stardew Valley 1.6 item into 6 clean, intuitive storage categories.
    /// </summary>
    public static StorageCategory ClassifyItem(Item item)
    {
        // 1. Tools, Weapons, Equipment, Clothing, Trinkets, Books
        if (item is Tool || item is Ring || item is Boots || item is Hat || item is Clothing)
            return StorageCategory.ToolsGear;

        int cat = item.Category;
        if (cat is SObject.toolCategory or SObject.weaponCategory or SObject.bootsCategory
            or SObject.ringCategory or SObject.hatCategory or SObject.clothingCategory
            or SObject.trinketCategory or SObject.equipmentCategory
            or SObject.booksCategory or SObject.skillBooksCategory)
        {
            return StorageCategory.ToolsGear;
        }

        // 2. Fish, Bait, Tackle, Algae/Seaweed, Roe, Jellies, BlastFishing Water Mine
        if (cat is SObject.FishCategory or SObject.baitCategory or SObject.tackleCategory or SObject.sellAtFishShopCategory)
            return StorageCategory.Fish;

        if (item.ItemId is "152" or "153" or "157" or "812" or "447" or "SeaJelly" or "RiverJelly" or "CaveJelly"
            || string.Equals(item.ItemId, BlastFishingBridge.WaterMineItemId, StringComparison.OrdinalIgnoreCase))
        {
            return StorageCategory.Fish;
        }

        // 3. Materials & Resources (Wood, Stone, Hardwood, Ores, Bars, Coal, Fiber, Sap, Monster Loot, Gems/Minerals, Seeds, Fertilizer, Syrups, Bombs)
        if (cat is SObject.CraftingCategory or SObject.monsterLootCategory or SObject.mineralsCategory
            or SObject.GemCategory or SObject.SeedsCategory or SObject.fertilizerCategory or SObject.syrupCategory
            || cat == -15 /* metalResources */
            || cat == -16 /* buildingResources */)
        {
            return StorageCategory.Materials;
        }

        if (item.ItemId is "388" or "390" or "709" or "771" or "92" or "330" or "787" or "286" or "287" or "288"
            or "378" or "380" or "382" or "384" or "386" or "334" or "335" or "336" or "337" or "338")
        {
            return StorageCategory.Materials;
        }

        // 4. Food & Consumables (Cooked dishes, Artisan goods, Eggs, Milk, Cooking ingredients, Meat)
        if (cat is SObject.CookingCategory or SObject.artisanGoodsCategory or SObject.EggCategory
            or SObject.MilkCategory or SObject.ingredientsCategory or SObject.meatCategory)
        {
            return StorageCategory.Food;
        }

        // 5. Crops & Wild Forage (Vegetables, Fruits, Flowers, Greens/Forage)
        if (cat is SObject.VegetableCategory or SObject.FruitsCategory or SObject.flowersCategory or SObject.GreensCategory)
            return StorageCategory.Crops;

        // Other edible non-crop items -> Food
        if (item is SObject obj && obj.Edibility > 0)
            return StorageCategory.Food;

        // 6. Furniture, BigCraftables, Junk, Artifacts, Misc
        return StorageCategory.Misc;
    }

    private static string CategoryNameZh(StorageCategory cat) => cat switch
    {
        StorageCategory.Materials => "材料箱",
        StorageCategory.Crops => "作物箱",
        StorageCategory.Food => "食物箱",
        StorageCategory.Fish => "鱼类箱",
        StorageCategory.ToolsGear => "工具装备箱",
        _ => "杂物箱"
    };

    private static Color GetCategoryColor(StorageCategory cat) => cat switch
    {
        StorageCategory.Materials => new Color(225, 165, 65),  // Warm Amber
        StorageCategory.Crops => new Color(85, 200, 90),       // Emerald Green
        StorageCategory.Food => new Color(235, 115, 75),       // Warm Orange-Red
        StorageCategory.Fish => new Color(65, 160, 235),       // Ocean Blue
        StorageCategory.ToolsGear => new Color(165, 115, 225), // Soft Purple
        _ => new Color(160, 175, 185)                          // Cool Slate
    };
}
