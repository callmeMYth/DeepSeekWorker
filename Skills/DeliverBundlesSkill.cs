using DeepSeekWorker.Core;
using DeepSeekWorker.Movement;
using Microsoft.Xna.Framework;
using StardewModdingAPI;
using StardewValley;
using StardewValley.Locations;
using StardewValley.Menus;
using StardewValley.Objects;
using SObject = StardewValley.Object;

namespace DeepSeekWorker.Skills;

/// <summary>
/// Autonomous Community Center Bundle Delivery Skill (100% native multiplayer-synced):
/// 1. Scans incomplete Community Center bundles and checks our inventory + Farm/Home chests &amp; fridges
///    for ready-to-donate items meeting exact quantity &amp; quality requirements.
/// 2. Pulls matching bundle items safely via NetMutex into inventory.
/// 3. Walks into the Community Center, approaches each area's golden Junimo scroll, opens the native
///    JunimoNoteMenu via `cc.checkBundle(area)` (acquiring `cc.bundleMutexes[area]`), deposits items
///    through native `Bundle.tryToDepositThisItem(...)` (full multiplayer sync &amp; global chat broadcast!),
///    and collects any unlocked bundle reward presents!
/// </summary>
public sealed class DeliverBundlesSkill : IBotTask
{
    private enum Phase
    {
        ScanRequirements,
        FetchFromChest,
        TravelToCC,
        WalkToAreaScroll,
        WaitAndProcessBundleMenu
    }

    private sealed record BundleNeed(
        int Area,
        int BundleId,
        string BundleDisplayName,
        string ItemId,
        int NeedQty,
        int MinQuality);

    // Golden Junimo scroll tile coordinates inside CommunityCenter per area index (0..5)
    private static readonly Dictionary<int, Point> AreaScrollTiles = new()
    {
        [CommunityCenter.AREA_Pantry] = new Point(14, 5),      // Pantry (茶水间)
        [CommunityCenter.AREA_CraftsRoom] = new Point(14, 23), // Crafts Room (工艺室)
        [CommunityCenter.AREA_FishTank] = new Point(40, 10),   // Fish Tank (鱼缸)
        [CommunityCenter.AREA_BoilerRoom] = new Point(63, 14), // Boiler Room (锅炉房)
        [CommunityCenter.AREA_Vault] = new Point(55, 6),       // Vault (金库)
        [CommunityCenter.AREA_Bulletin] = new Point(46, 11)    // Bulletin Board (布告栏)
    };

    private Phase _phase = Phase.ScanRequirements;
    private TravelToLocationTask? _travel;
    private readonly Queue<(string LocName, Point Tile, string ItemId, int Qty, int MinQual)> _fetchQueue = new();
    private readonly Queue<int> _areasToVisit = new();
    private readonly List<string> _donatedSummary = new();
    private readonly List<string> _rewardsSummary = new();

    private (string LocName, Point Tile, string ItemId, int Qty, int MinQual)? _activeFetch;
    private int _activeArea = -1;
    private bool _pathStarted;
    private bool _waitingMutex;
    private int _mutexTicks;
    private int _menuWaitTicks;
    private int _cooldownTicks;

    public string Name => "DeliverBundles";
    public string Summary => "去社区中心交收集包(自动从箱子拿已有材料)";

    /// <summary>
    /// Fast read-only check: are there ANY incomplete unlocked Community Center bundle items already in our bag or home chests?
    /// </summary>
    public static bool HasDeliverableBundleItems(WorkerMemory? memory)
    {
        if (!CanUseCommunityCenter())
            return false;

        if (Game1.getLocationFromName("CommunityCenter") is not CommunityCenter cc)
            return false;

        var needs = ScanDeliverableNeeds(cc, memory, out _);
        return needs.Count > 0;
    }

    public static bool CanUseCommunityCenter()
    {
        if (Game1.player == null || Game1.MasterPlayer == null)
            return false;
        if (Game1.MasterPlayer.mailReceived.Contains("JojaMember"))
            return false;
        if (Game1.MasterPlayer.hasCompletedCommunityCenter())
            return false;
        // Player must have unlocked Community Center (saw Lewis intro or wizard Junimo letter)
        return Game1.MasterPlayer.mailReceived.Contains("canReadJunimoText") ||
               Game1.player.mailReceived.Contains("canReadJunimoText");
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

        if (_cooldownTicks > 0)
        {
            _cooldownTicks--;
            return TaskTickResult.Running();
        }

        switch (_phase)
        {
            case Phase.ScanRequirements:
                return TickScanRequirements(ctx);

            case Phase.FetchFromChest:
                return TickFetchFromChest(ctx);

            case Phase.TravelToCC:
                return TickTravelToCC(ctx);

            case Phase.WalkToAreaScroll:
                return TickWalkToAreaScroll(ctx);

            case Phase.WaitAndProcessBundleMenu:
                return TickWaitAndProcessBundleMenu(ctx);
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

    private TaskTickResult TickScanRequirements(BotContext ctx)
    {
        if (!CanUseCommunityCenter())
            return TaskTickResult.Completed("社区中心尚未解锁解读祝尼魔文字、已全部修复或已走 Joja 路线，无需交收集包");

        if (Game1.getLocationFromName("CommunityCenter") is not CommunityCenter cc)
            return TaskTickResult.Failed("未找到社区中心地图");

        var needs = ScanDeliverableNeeds(cc, ctx.Memory, out var chestPulls);
        if (needs.Count == 0)
            return TaskTickResult.Completed("背包和家里箱子里目前没有可提交给已解锁社区中心收集包的物品");

        foreach (var pull in chestPulls)
            _fetchQueue.Enqueue(pull);

        foreach (int area in needs.Select(n => n.Area).Distinct().OrderBy(a => a))
            _areasToVisit.Enqueue(area);

        if (_fetchQueue.Count > 0)
        {
            ctx.Notify($"发现社区中心收集包有 {needs.Count} 项现成材料可交，我先去箱子取齐再跑去社区中心献祭！", false);
            _phase = Phase.FetchFromChest;
        }
        else
        {
            ctx.Notify("背包正好带着社区中心收集包需要的物品，我现在去社区中心交掉！", false);
            _phase = Phase.TravelToCC;
        }

        return TaskTickResult.Running();
    }

    private TaskTickResult TickFetchFromChest(BotContext ctx)
    {
        if (!_activeFetch.HasValue)
        {
            if (_fetchQueue.Count == 0)
            {
                _phase = Phase.TravelToCC;
                return TaskTickResult.Running();
            }
            _activeFetch = _fetchQueue.Dequeue();
            _pathStarted = false;
            _travel = null;
        }

        var (locName, tile, itemId, qty, minQual) = _activeFetch.Value;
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

        Chest? chest = ResolveChestOrFridgeAt(loc, tile);
        if (chest == null)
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
                    TakeQualifiedItemFromChest(chest, itemId, qty, minQual);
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

    private TaskTickResult TickTravelToCC(BotContext ctx)
    {
        if (!string.Equals(Game1.currentLocation.NameOrUniqueName, "CommunityCenter", StringComparison.OrdinalIgnoreCase))
        {
            _travel ??= new TravelToLocationTask("CommunityCenter");
            TaskTickResult nav = _travel.Tick(ctx);
            if (nav.State == TaskTickState.Failed)
                return TaskTickResult.Failed($"前往社区中心失败: {nav.Message}");
            return TaskTickResult.Running();
        }

        _travel = null;
        _activeArea = -1;
        _phase = Phase.WalkToAreaScroll;
        return TaskTickResult.Running();
    }

    private TaskTickResult TickWalkToAreaScroll(BotContext ctx)
    {
        if (Game1.currentLocation is not CommunityCenter cc)
        {
            _phase = Phase.TravelToCC;
            return TaskTickResult.Running();
        }

        if (_activeArea < 0)
        {
            while (_areasToVisit.Count > 0)
            {
                int candidate = _areasToVisit.Dequeue();
                if (!cc.areasComplete[candidate] && cc.isJunimoNoteAtArea(candidate) && AreaScrollTiles.ContainsKey(candidate))
                {
                    _activeArea = candidate;
                    _pathStarted = false;
                    break;
                }
            }

            if (_activeArea < 0)
                return BuildResult();
        }

        Point scrollTile = AreaScrollTiles[_activeArea];
        Point myTile = Game1.player.TilePoint;
        if (Math.Abs(myTile.X - scrollTile.X) + Math.Abs(myTile.Y - scrollTile.Y) > 2)
        {
            if (!_pathStarted || !ctx.Pathfinder.IsActive)
            {
                _pathStarted = true;
                if (!ctx.Pathfinder.StartPath(cc, scrollTile, adjacentOnly: true))
                {
                    _activeArea = -1;
                    _pathStarted = false;
                    return TaskTickResult.Running();
                }
            }

            if (ctx.Pathfinder.TickFollow(ctx.Player) == PathFollowStatus.StuckOrUnreachable)
            {
                _activeArea = -1;
                _pathStarted = false;
            }
            return TaskTickResult.Running();
        }

        ctx.Pathfinder.Clear(ctx.Player);
        ctx.Player.StopMovement();

        // Open native JunimoNoteMenu via cc.checkBundle(area) -> acquires native NetMutex for multiplayer safety!
        cc.checkBundle(_activeArea);
        _menuWaitTicks = 0;
        _phase = Phase.WaitAndProcessBundleMenu;
        return TaskTickResult.Running();
    }

    private TaskTickResult TickWaitAndProcessBundleMenu(BotContext ctx)
    {
        _menuWaitTicks++;

        if (Game1.activeClickableMenu is JunimoNoteMenu jnm)
        {
            if (_menuWaitTicks < 12)
                return TaskTickResult.Running();

            ProcessOpenJunimoNoteMenu(jnm, ctx);
            jnm.exitThisMenu(playSound: false);
            if (ReferenceEquals(Game1.activeClickableMenu, jnm))
                Game1.activeClickableMenu = null;

            _activeArea = -1;
            _pathStarted = false;
            _cooldownTicks = 25;
            _phase = Phase.WalkToAreaScroll;
            return TaskTickResult.Running();
        }

        // Wait up to 2.5s for multiplayer bundleMutex lock to open JunimoNoteMenu
        if (_menuWaitTicks > 150)
        {
            _activeArea = -1;
            _pathStarted = false;
            _phase = Phase.WalkToAreaScroll;
        }
        return TaskTickResult.Running();
    }

    private void ProcessOpenJunimoNoteMenu(JunimoNoteMenu menu, BotContext ctx)
    {
        Farmer p = Game1.player;
        if (p == null || menu.bundles == null)
            return;

        foreach (Bundle b in menu.bundles)
        {
            if (b == null || b.complete || !b.depositsAllowed)
                continue;

            int alreadyFilled = b.ingredients.Count(ing => ing.completed);
            if (alreadyFilled >= b.numberOfIngredientSlots)
                continue;

            for (int invIdx = 0; invIdx < p.Items.Count; invIdx++)
            {
                Item? item = p.Items[invIdx];
                if (item == null)
                    continue;

                if (alreadyFilled >= b.numberOfIngredientSlots)
                    break;

                int descIdx = b.GetBundleIngredientDescriptionIndexForItem(item);
                if (descIdx < 0 || descIdx >= b.ingredients.Count)
                    continue;

                var desc = b.ingredients[descIdx];
                if (desc.completed || item.Stack < desc.stack)
                    continue;

                // Construct a clean ClickableTextureComponent slot for native Bundle.tryToDepositThisItem!
                var dummySlot = new ClickableTextureComponent(
                    new Rectangle(0, 0, 64, 64),
                    menu.noteTexture,
                    new Rectangle(512, 244, 18, 18),
                    4f);

                string itemLabel = item.DisplayName;
                Item? remainder = b.tryToDepositThisItem(item, dummySlot, JunimoNoteMenu.noteTextureName, menu);

                // If accepted, remainder is either null (all consumed) or reduced stack
                if (!ReferenceEquals(remainder, item) || (remainder == null))
                {
                    p.Items[invIdx] = remainder;
                    alreadyFilled++;
                    _donatedSummary.Add($"{b.name}:{itemLabel}");
                    ctx.Monitor.Log($"[DeliverBundles] Donated '{itemLabel}' into bundle '{b.name}' (area={menu.whichArea}).", LogLevel.Info);

                    if (alreadyFilled >= b.numberOfIngredientSlots)
                    {
                        b.complete = true;
                        b.completionAnimation(menu, playSound: false);
                        if (Game1.getLocationFromName("CommunityCenter") is CommunityCenter cc &&
                            !cc.bundleRewards.ContainsKey(b.bundleIndex))
                        {
                            cc.bundleRewards[b.bundleIndex] = true;
                        }
                    }
                }
            }
        }

        // Collect any unlocked bundle rewards in this area cleanly!
        var rewards = new List<Item>();
        JunimoNoteMenu.GetBundleRewards(menu.whichArea, rewards);
        foreach (Item r in rewards)
        {
            if (r == null)
                continue;
            if (p.addItemToInventoryBool(r))
                _rewardsSummary.Add($"{r.DisplayName}x{r.Stack}");
            else if (Game1.currentLocation != null)
            {
                Game1.createItemDebris(r, p.getStandingPosition(), -1, Game1.currentLocation);
                _rewardsSummary.Add($"{r.DisplayName}x{r.Stack}(脚边)");
            }
        }
    }

    private TaskTickResult BuildResult()
    {
        if (_donatedSummary.Count == 0 && _rewardsSummary.Count == 0)
            return TaskTickResult.Completed("已检查社区中心，本次没有新的收集包条目被提交");

        var parts = new List<string>();
        if (_donatedSummary.Count > 0)
            parts.Add($"提交了 {_donatedSummary.Count} 项（{string.Join("、", _donatedSummary.Take(4))}）");
        if (_rewardsSummary.Count > 0)
            parts.Add($"领取奖励【{string.Join("、", _rewardsSummary.Take(3))}】");

        return TaskTickResult.Completed($"社区中心献祭完成！{string.Join("，", parts)}");
    }

    private static List<BundleNeed> ScanDeliverableNeeds(
        CommunityCenter cc,
        WorkerMemory? memory,
        out List<(string LocName, Point Tile, string ItemId, int Qty, int MinQual)> chestPulls)
    {
        var deliverable = new List<BundleNeed>();
        chestPulls = new List<(string, Point, string, int, int)>();

        var bundleData = Game1.netWorldState?.Value?.BundleData;
        if (bundleData == null || Game1.player == null)
            return deliverable;

        // Track available items in bag & home chests
        var bagItems = Game1.player.Items.OfType<SObject>().ToList();
        var chestItems = new List<(string LocName, Point Tile, SObject Obj)>();
        ChestRef? personalTool = memory?.GetPersonalToolChest();

        foreach (GameLocation loc in EnumerateStorageLocations())
        {
            string locName = loc.NameOrUniqueName;
            foreach (var kv in loc.objects.Pairs)
            {
                if (kv.Value is not Chest c || !c.playerChest.Value) continue;
                Point tile = kv.Key.ToPoint();
                if (personalTool != null && personalTool.Matches(locName, tile)) continue;
                foreach (Item? it in c.GetItemsForPlayer())
                {
                    if (it is SObject o && o.Stack > 0)
                        chestItems.Add((locName, tile, o));
                }
            }
            if (loc is FarmHouse fh && fh.fridge.Value != null && fh.fridgePosition != Point.Zero)
            {
                foreach (Item? it in fh.fridge.Value.GetItemsForPlayer())
                {
                    if (it is SObject o && o.Stack > 0)
                        chestItems.Add((locName, fh.fridgePosition, o));
                }
            }
        }

        int freeSlotsEstimate = Game1.player.freeSpotsInInventory();

        foreach (var kv in bundleData)
        {
            string[] keyParts = kv.Key.Split('/');
            if (keyParts.Length < 2 || !int.TryParse(keyParts[1], out int bundleId))
                continue;

            int area = CommunityCenter.getAreaNumberFromName(keyParts[0]);
            if (area < 0 || area >= cc.areasComplete.Count || cc.areasComplete[area] || !cc.isJunimoNoteAtArea(area))
                continue;

            if (!cc.bundles.TryGetValue(bundleId, out bool[]? slots) || slots == null)
                continue;

            string[] fields = kv.Value.Split('/');
            if (fields.Length < 3)
                continue;

            string displayName = fields.Length >= 7 && !string.IsNullOrWhiteSpace(fields[6]) ? fields[6] : fields[0];
            string[] ingTokens = fields[2].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            int totalEntries = ingTokens.Length / 3;
            int requiredSlots = fields.Length >= 5 && int.TryParse(fields[4], out int req) && req > 0 ? req : totalEntries;
            int done = slots.Count(b => b);
            if (done >= requiredSlots)
                continue;

            int slotsLeftInBundle = requiredSlots - done;

            for (int i = 0; i < totalEntries && i < slots.Length && slotsLeftInBundle > 0; i++)
            {
                if (slots[i]) continue;
                string itemId = ingTokens[i * 3];
                if (itemId == "-1") continue; // Gold vault

                int needQty = int.TryParse(ingTokens[i * 3 + 1], out int q) ? Math.Max(1, q) : 1;
                int minQual = int.TryParse(ingTokens[i * 3 + 2], out int mq) ? mq : 0;

                // 1. Already in bag with sufficient single-stack quantity & quality?
                if (bagItems.Any(o => string.Equals(o.ItemId, itemId, StringComparison.OrdinalIgnoreCase) && o.Quality >= minQual && o.Stack >= needQty))
                {
                    deliverable.Add(new BundleNeed(area, bundleId, displayName, itemId, needQty, minQual));
                    slotsLeftInBundle--;
                    continue;
                }

                // 2. Available in Farm/Home chests & we have space to carry it?
                if (freeSlotsEstimate <= 0)
                    continue;

                var matchChest = chestItems.FirstOrDefault(ci =>
                    string.Equals(ci.Obj.ItemId, itemId, StringComparison.OrdinalIgnoreCase) &&
                    ci.Obj.Quality >= minQual &&
                    ci.Obj.Stack >= needQty);

                if (matchChest.Obj != null)
                {
                    deliverable.Add(new BundleNeed(area, bundleId, displayName, itemId, needQty, minQual));
                    chestPulls.Add((matchChest.LocName, matchChest.Tile, itemId, needQty, minQual));
                    chestItems.Remove(matchChest);
                    freeSlotsEstimate--;
                    slotsLeftInBundle--;
                }
            }
        }

        return deliverable;
    }

    private static void TakeQualifiedItemFromChest(Chest chest, string itemId, int needQty, int minQual)
    {
        Farmer? p = Game1.player;
        if (p == null) return;

        var items = chest.GetItemsForPlayer();
        for (int i = 0; i < items.Count; i++)
        {
            if (items[i] is not SObject o) continue;
            if (!string.Equals(o.ItemId, itemId, StringComparison.OrdinalIgnoreCase)) continue;
            if (o.Quality < minQual || o.Stack < needQty) continue;
            if (!InventoryHelper.CanAcceptItem(o)) continue;

            if (o.Stack == needQty)
            {
                if (p.addItemToInventoryBool(o))
                    items[i] = null;
            }
            else
            {
                Item split = o.getOne();
                split.Stack = needQty;
                if (split is SObject so)
                    so.Quality = o.Quality;
                if (p.addItemToInventoryBool(split))
                    o.Stack -= needQty;
            }
            break;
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
        Farm? farm = Game1.getFarm();
        if (farm != null && seen.Add(farm.NameOrUniqueName)) yield return farm;

        GameLocation? home = Game1.getLocationFromName(LocationGraph.GetPlayerHomeLocationName());
        if (home != null && seen.Add(home.NameOrUniqueName)) yield return home;

        GameLocation? main = Game1.getLocationFromName("FarmHouse");
        if (main != null && seen.Add(main.NameOrUniqueName)) yield return main;
    }
}
