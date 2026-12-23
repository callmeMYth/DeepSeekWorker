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
/// Mainline Exploration Skill: Crack Geodes at Clint's Blacksmith (25g each, native RNG &amp; stats)
/// AND donate all un-donated Artifacts &amp; Minerals at the Museum (ArchaeologyHouse) + claim all Museum rewards!
/// Automatically pulls geodes &amp; donatable artifacts/minerals from Farm/Home chests via NetMutex before heading to town.
/// </summary>
public sealed class GeodeAndMuseumSkill : IBotTask
{
    private enum Phase
    {
        PlanAndScan,
        FetchFromChest,
        TravelToBlacksmith,
        WalkToClintCounter,
        CrackGeodes,
        TravelToMuseum,
        WalkToGuntherCounter,
        DonateAndClaimRewards
    }

    private static readonly Point ClintCounterTile = new(3, 15);
    private static readonly Point GuntherCounterTile = new(3, 9);

    private Phase _phase = Phase.PlanAndScan;
    private TravelToLocationTask? _travel;
    private readonly Queue<(string LocName, Point Tile, string ItemId, int Qty)> _fetchQueue = new();
    private (string LocName, Point Tile, string ItemId, int Qty)? _activeFetch;

    private bool _pathStarted;
    private bool _waitingMutex;
    private int _mutexTicks;
    private int _cooldownTicks;
    private int _geodesCracked;
    private int _goldSpent;
    private readonly List<string> _donatedNames = new();
    private readonly List<string> _rewardNames = new();

    public string Name => "GeodeAndMuseum";
    public string Summary => "去铁匠铺敲晶球并去博物馆捐献文物/矿物领奖";

    /// <summary>
    /// Fast read-only check: do we have geodes (when Clint is open), un-donated artifacts/minerals, or unclaimed museum rewards?
    /// </summary>
    public static bool HasWorkToDoNow(WorkerMemory? memory)
    {
        if (Game1.player == null)
            return false;

        LibraryMuseum? museum = Game1.getLocationFromName("ArchaeologyHouse") as LibraryMuseum;
        bool museumOpen = Game1.timeOfDay >= 800 && Game1.timeOfDay < 1740;
        bool clintOpen = IsBlacksmithOpenNow();

        if (museum != null && museumOpen)
        {
            if (museum.getRewardsForPlayer(Game1.player).Count > 0)
                return true;
            if (museum.doesFarmerHaveAnythingToDonate(Game1.player))
                return true;
        }

        if (clintOpen && Game1.player.Money >= 25 && CountBagGeodes() > 0)
            return true;

        // Check Farm/Home chests for geodes (>=3 so we don't make a trip for 1) or ANY un-donated museum item!
        int chestGeodes = 0;
        ChestRef? personalTool = memory?.GetPersonalToolChest();
        foreach (GameLocation loc in EnumerateStorageLocations())
        {
            string locName = loc.NameOrUniqueName;
            foreach (var kv in loc.objects.Pairs)
            {
                if (kv.Value is not Chest c || !c.playerChest.Value) continue;
                if (personalTool != null && personalTool.Matches(locName, kv.Key.ToPoint())) continue;

                foreach (Item? it in c.GetItemsForPlayer())
                {
                    if (it == null) continue;
                    if (museum != null && museumOpen && museum.isItemSuitableForDonation(it))
                        return true;
                    if (clintOpen && IsStandardCrackableGeode(it))
                        chestGeodes += it.Stack;
                }
            }
        }

        return clintOpen && Game1.player.Money >= 75 && chestGeodes >= 3;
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
            case Phase.PlanAndScan:
                return TickPlanAndScan(ctx);

            case Phase.FetchFromChest:
                return TickFetchFromChest(ctx);

            case Phase.TravelToBlacksmith:
                return TickTravelToBlacksmith(ctx);

            case Phase.WalkToClintCounter:
                return TickWalkToClintCounter(ctx);

            case Phase.CrackGeodes:
                return TickCrackGeodes(ctx);

            case Phase.TravelToMuseum:
                return TickTravelToMuseum(ctx);

            case Phase.WalkToGuntherCounter:
                return TickWalkToGuntherCounter(ctx);

            case Phase.DonateAndClaimRewards:
                return TickDonateAndClaimRewards(ctx);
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

    private TaskTickResult TickPlanAndScan(BotContext ctx)
    {
        LibraryMuseum? museum = Game1.getLocationFromName("ArchaeologyHouse") as LibraryMuseum;
        bool clintOpen = IsBlacksmithOpenNow();
        bool museumOpen = Game1.timeOfDay >= 800 && Game1.timeOfDay < 1750;

        if (!clintOpen && !museumOpen)
            return TaskTickResult.Failed($"现在是 {Game1.timeOfDay}，铁匠铺(9:00-16:00)和博物馆(8:00-18:00)均已打烊，明天白天再去！");

        int freeSlots = Math.Max(0, Game1.player.freeSpotsInInventory() - 2);
        var plannedDonationIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Item? it in Game1.player.Items)
        {
            if (it != null && museum != null && museum.isItemSuitableForDonation(it))
                plannedDonationIds.Add(it.ItemId);
        }

        // Scan Farm/Home chests for un-donated artifacts/minerals and geodes!
        ChestRef? personalTool = ctx.Memory.GetPersonalToolChest();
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
                    if (it is not SObject o || o.Stack <= 0) continue;

                    if (museum != null && museumOpen && museum.isItemSuitableForDonation(o) &&
                        plannedDonationIds.Add(o.ItemId) && freeSlots > 0)
                    {
                        _fetchQueue.Enqueue((locName, tile, o.ItemId, 1));
                        freeSlots--;
                    }
                    else if (clintOpen && IsStandardCrackableGeode(o) && freeSlots > 0)
                    {
                        int maxAffordable = Math.Max(0, Game1.player.Money / 25);
                        int take = Math.Min(o.Stack, Math.Min(15, maxAffordable));
                        if (take > 0)
                        {
                            _fetchQueue.Enqueue((locName, tile, o.ItemId, take));
                            if (!InventoryHelper.CanAcceptItemId(o.ItemId))
                                freeSlots--;
                        }
                    }
                }
            }
        }

        if (_fetchQueue.Count > 0)
        {
            ctx.Notify("先去家里箱子把晶球和未捐献的文物/矿物带上，再去镇上敲晶球捐博物馆！", false);
            _phase = Phase.FetchFromChest;
            return TaskTickResult.Running();
        }

        return DecideNextTownStop(ctx);
    }

    private TaskTickResult TickFetchFromChest(BotContext ctx)
    {
        if (!_activeFetch.HasValue)
        {
            if (_fetchQueue.Count == 0)
                return DecideNextTownStop(ctx);

            _activeFetch = _fetchQueue.Dequeue();
            _pathStarted = false;
            _travel = null;
        }

        var (locName, tile, itemId, qty) = _activeFetch.Value;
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
                    TakeItemFromChest(chest, itemId, qty);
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

    private TaskTickResult DecideNextTownStop(BotContext ctx)
    {
        bool hasGeodes = CountBagGeodes() > 0 && IsBlacksmithOpenNow() && Game1.player.Money >= 25 && Game1.player.freeSpotsInInventory() > 0;
        if (hasGeodes)
        {
            _phase = Phase.TravelToBlacksmith;
            return TaskTickResult.Running();
        }

        LibraryMuseum? museum = Game1.getLocationFromName("ArchaeologyHouse") as LibraryMuseum;
        bool museumOpen = Game1.timeOfDay >= 800 && Game1.timeOfDay < 1750;
        if (museum != null && museumOpen &&
            (museum.doesFarmerHaveAnythingToDonate(Game1.player) || museum.getRewardsForPlayer(Game1.player).Count > 0))
        {
            _phase = Phase.TravelToMuseum;
            return TaskTickResult.Running();
        }

        return BuildResult();
    }

    private TaskTickResult TickTravelToBlacksmith(BotContext ctx)
    {
        if (!IsBlacksmithOpenNow())
        {
            _phase = Phase.TravelToMuseum;
            return TaskTickResult.Running();
        }

        if (!string.Equals(Game1.currentLocation.NameOrUniqueName, "Blacksmith", StringComparison.OrdinalIgnoreCase))
        {
            _travel ??= new TravelToLocationTask("Blacksmith");
            TaskTickResult nav = _travel.Tick(ctx);
            if (nav.State == TaskTickState.Failed)
            {
                _travel = null;
                _phase = Phase.TravelToMuseum;
                return TaskTickResult.Running();
            }
            return TaskTickResult.Running();
        }

        _travel = null;
        _pathStarted = false;
        _phase = Phase.WalkToClintCounter;
        return TaskTickResult.Running();
    }

    private TaskTickResult TickWalkToClintCounter(BotContext ctx)
    {
        GameLocation loc = Game1.currentLocation;
        if (Math.Abs(Game1.player.TilePoint.X - ClintCounterTile.X) + Math.Abs(Game1.player.TilePoint.Y - ClintCounterTile.Y) > 1)
        {
            if (!_pathStarted || !ctx.Pathfinder.IsActive)
            {
                _pathStarted = true;
                if (!ctx.Pathfinder.StartPath(loc, ClintCounterTile, adjacentOnly: true))
                {
                    _phase = Phase.CrackGeodes;
                    return TaskTickResult.Running();
                }
            }

            if (ctx.Pathfinder.TickFollow(ctx.Player) == PathFollowStatus.StuckOrUnreachable)
            {
                _pathStarted = false;
                _phase = Phase.CrackGeodes;
            }
            return TaskTickResult.Running();
        }

        ctx.Pathfinder.Clear(ctx.Player);
        ctx.Player.FaceDirection(0);
        _phase = Phase.CrackGeodes;
        return TaskTickResult.Running();
    }

    private TaskTickResult TickCrackGeodes(BotContext ctx)
    {
        Farmer p = Game1.player;
        if (!IsBlacksmithOpenNow() || p.Money < 25 || p.freeSpotsInInventory() <= 0)
        {
            _phase = Phase.TravelToMuseum;
            return TaskTickResult.Running();
        }

        // Crack one geode per ~12 ticks natively using Utility.getTreasureFromGeode + 25g fee + Game1.stats.GeodesCracked!
        for (int i = 0; i < p.Items.Count; i++)
        {
            Item? geode = p.Items[i];
            if (geode == null || !IsStandardCrackableGeode(geode))
                continue;

            Item? treasure = Utility.getTreasureFromGeode(geode);
            p.Money -= 25;
            _goldSpent += 25;
            Game1.stats.GeodesCracked++;
            _geodesCracked++;

            if (geode.Stack <= 1)
                p.Items[i] = null;
            else
                geode.Stack--;

            if (treasure != null)
            {
                if (!p.addItemToInventoryBool(treasure) && Game1.currentLocation != null)
                    Game1.createItemDebris(treasure, p.getStandingPosition(), -1, Game1.currentLocation);
            }

            Game1.playSound("hammer");
            _cooldownTicks = 12;
            return TaskTickResult.Running();
        }

        // All geodes cracked -> head right next door to the Museum!
        _phase = Phase.TravelToMuseum;
        return TaskTickResult.Running();
    }

    private TaskTickResult TickTravelToMuseum(BotContext ctx)
    {
        LibraryMuseum? museum = Game1.getLocationFromName("ArchaeologyHouse") as LibraryMuseum;
        bool museumOpen = Game1.timeOfDay >= 800 && Game1.timeOfDay < 1755;
        bool hasMuseumWork = museum != null && museumOpen &&
            (museum.doesFarmerHaveAnythingToDonate(Game1.player) || museum.getRewardsForPlayer(Game1.player).Count > 0);

        if (!hasMuseumWork)
            return BuildResult();

        if (!string.Equals(Game1.currentLocation.NameOrUniqueName, "ArchaeologyHouse", StringComparison.OrdinalIgnoreCase))
        {
            _travel ??= new TravelToLocationTask("ArchaeologyHouse");
            TaskTickResult nav = _travel.Tick(ctx);
            if (nav.State == TaskTickState.Failed)
                return BuildResult();
            return TaskTickResult.Running();
        }

        _travel = null;
        _pathStarted = false;
        _phase = Phase.WalkToGuntherCounter;
        return TaskTickResult.Running();
    }

    private TaskTickResult TickWalkToGuntherCounter(BotContext ctx)
    {
        GameLocation loc = Game1.currentLocation;
        if (Math.Abs(Game1.player.TilePoint.X - GuntherCounterTile.X) + Math.Abs(Game1.player.TilePoint.Y - GuntherCounterTile.Y) > 1)
        {
            if (!_pathStarted || !ctx.Pathfinder.IsActive)
            {
                _pathStarted = true;
                if (!ctx.Pathfinder.StartPath(loc, GuntherCounterTile, adjacentOnly: true))
                {
                    _phase = Phase.DonateAndClaimRewards;
                    return TaskTickResult.Running();
                }
            }

            if (ctx.Pathfinder.TickFollow(ctx.Player) == PathFollowStatus.StuckOrUnreachable)
            {
                _pathStarted = false;
                _phase = Phase.DonateAndClaimRewards;
            }
            return TaskTickResult.Running();
        }

        ctx.Pathfinder.Clear(ctx.Player);
        ctx.Player.FaceDirection(0);
        _phase = Phase.DonateAndClaimRewards;
        return TaskTickResult.Running();
    }

    private TaskTickResult TickDonateAndClaimRewards(BotContext ctx)
    {
        if (Game1.currentLocation is not LibraryMuseum museum)
            return BuildResult();

        Farmer p = Game1.player;
        bool donatedAny = false;

        // 1. Donate every eligible un-donated Artifact / Mineral natively into museumPieces (NetVector2Dictionary -> multiplayer synced!)
        for (int i = 0; i < p.Items.Count; i++)
        {
            Item? item = p.Items[i];
            if (item == null || !museum.isItemSuitableForDonation(item))
                continue;

            Vector2 spot = museum.getFreeDonationSpot();
            if (spot == Vector2.Zero)
                break;

            museum.museumPieces.Add(spot, item.ItemId);
            if (item is SObject obj)
            {
                if (obj.Type == "Arch")
                    p.foundArtifact(obj.ItemId, 1);
                else
                    p.foundMineral(obj.ItemId);
            }

            _donatedNames.Add(item.DisplayName);
            donatedAny = true;

            if (item.Stack <= 1)
                p.Items[i] = null;
            else
                item.Stack--;
        }

        if (donatedAny)
        {
            museum.OnDonationMenuClosed();
            Game1.stats?.checkForArchaeologyAchievements();
            Game1.playSound("newArtifact");
        }

        // 2. Claim ALL unlocked Museum Rewards natively via OnRewardCollected!
        List<Item> rewards = museum.getRewardsForPlayer(p);
        foreach (Item reward in rewards)
        {
            if (reward == null)
                continue;

            museum.OnRewardCollected(reward, p);
            if (p.addItemToInventoryBool(reward))
                _rewardNames.Add($"{reward.DisplayName}x{reward.Stack}");
            else
            {
                Game1.createItemDebris(reward, p.getStandingPosition(), -1, museum);
                _rewardNames.Add($"{reward.DisplayName}x{reward.Stack}(脚边)");
            }
        }

        return BuildResult();
    }

    private TaskTickResult BuildResult()
    {
        var parts = new List<string>();
        if (_geodesCracked > 0)
            parts.Add($"在铁匠铺敲开 {_geodesCracked} 颗晶球(花费 {_goldSpent:N0}g)");
        if (_donatedNames.Count > 0)
            parts.Add($"向博物馆捐献了 {_donatedNames.Count} 件【{string.Join("、", _donatedNames.Take(4))}】");
        if (_rewardNames.Count > 0)
            parts.Add($"领取博物馆奖励【{string.Join("、", _rewardNames.Take(3))}】");

        string msg = parts.Count > 0
            ? $"镇上探索完成：{string.Join("，", parts)}！"
            : "检查完毕，目前没有需要敲的晶球、未捐献文物或待领博物馆奖励";
        return TaskTickResult.Completed(msg);
    }

    private static bool IsBlacksmithOpenNow()
    {
        if (Game1.timeOfDay < 900 || Game1.timeOfDay >= 1550)
            return false;
        // After Community Center is complete, Clint closes on Fridays
        if (Game1.MasterPlayer.hasCompletedCommunityCenter() && Game1.dayOfMonth % 7 == 5)
            return false;
        return true;
    }

    private static bool IsStandardCrackableGeode(Item item)
    {
        if (item == null)
            return false;
        // Standard geodes + Artifact Trove ("275") + Golden Coconut ("791"); leave Mystery Boxes for player!
        if (item.ItemId is "MysteryBox" or "GoldenMysteryBox")
            return false;
        return Utility.IsGeode(item, disallow_special_geodes: false);
    }

    private static int CountBagGeodes()
    {
        if (Game1.player == null)
            return 0;
        int sum = 0;
        foreach (Item? it in Game1.player.Items)
        {
            if (it != null && IsStandardCrackableGeode(it))
                sum += it.Stack;
        }
        return sum;
    }

    private static void TakeItemFromChest(Chest chest, string itemId, int maxQty)
    {
        Farmer? p = Game1.player;
        if (p == null) return;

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
                if (split is SObject so) so.Quality = o.Quality;
                if (p.addItemToInventoryBool(split))
                {
                    o.Stack -= qty;
                    taken += qty;
                }
            }
        }
        chest.clearNulls();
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
