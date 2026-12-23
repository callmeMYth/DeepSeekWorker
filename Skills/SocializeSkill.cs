using DeepSeekWorker.Core;
using DeepSeekWorker.Movement;
using Microsoft.Xna.Framework;
using StardewModdingAPI;
using StardewValley;
using StardewValley.Locations;
using StardewValley.Objects;
using SObject = StardewValley.Object;

namespace DeepSeekWorker.Skills;

public enum SocialMode
{
    Auto,         // Birthday gift if available, else chat/hangout in Town/Saloon
    BirthdayGift, // Specifically deliver a Loved/Liked gift to today's birthday villager
    TownHangout   // Chat with 2-4 un-talked villagers in Town or evening Saloon
}

/// <summary>
/// Lightweight Pelican Town social life skill:
/// 1. BirthdayGift: grabs an existing Loved/Liked gift from bag or Farm/Home chests via NetMutex,
///    walks to today's birthday villager, gives the gift natively (`npc.receiveGift`), and chats!
/// 2. TownHangout: visits the Saloon (in the evening 18:00-22:00) or Town square and natively greets
///    2-4 villagers we haven't talked to today (`npc.grantConversationFriendship`) with friendly emotes!
/// </summary>
public sealed class SocializeSkill : IBotTask
{
    private enum Phase
    {
        Init,
        FetchGiftFromChest,
        TravelToNpcOrHub,
        InteractWithNpc
    }

    private readonly SocialMode _requestedMode;
    private SocialMode _activeMode;
    private Phase _phase = Phase.Init;

    private TravelToLocationTask? _travel;
    private string? _targetNpcName;
    private string? _targetGiftItemId;
    private string? _giftChestLoc;
    private Point _giftChestTile;
    private readonly HashSet<string> _visitedNpcs = new(StringComparer.OrdinalIgnoreCase);

    private bool _pathStarted;
    private bool _waitingMutex;
    private int _mutexTicks;
    private int _cooldownTicks;
    private int _chaseTicks;
    private int _chattedCount;
    private bool _giftedBirthday;
    private string? _giftedLabel;

    public string Name => "Socialize";
    public string Summary => _requestedMode switch
    {
        SocialMode.BirthdayGift => "给今日过生日的村民送去生日礼物",
        SocialMode.TownHangout => Game1.timeOfDay >= 1730 ? "去星之果实餐吧逛逛和村民打招呼" : "去镇上逛逛和村民聊天刷好感",
        _ => "去镇上社交(给寿星送礼或找村民打招呼)"
    };

    public SocializeSkill(SocialMode mode = SocialMode.Auto)
    {
        _requestedMode = mode;
    }

    /// <summary>
    /// Fast read-only check: is there a villager having a birthday today whom we haven't gifted yet
    /// AND we already have a Loved or Liked gift for them in bag or Farm/Home chests?
    /// </summary>
    public static bool HasBirthdayGiftOpportunity(WorkerMemory? memory, out string npcDisplayName)
    {
        npcDisplayName = string.Empty;
        if (Game1.player == null)
            return false;

        if (FindBirthdayGiftPlan(memory, out NPC? npc, out _, out _, out _) && npc != null)
        {
            npcDisplayName = npc.displayName;
            return true;
        }
        return false;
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
                _phase = Phase.TravelToNpcOrHub;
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
            case Phase.Init:
                return TickInit(ctx);

            case Phase.FetchGiftFromChest:
                return TickFetchGiftFromChest(ctx);

            case Phase.TravelToNpcOrHub:
                return TickTravelToNpcOrHub(ctx);

            case Phase.InteractWithNpc:
                return TickInteractWithNpc(ctx);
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

    private TaskTickResult TickInit(BotContext ctx)
    {
        if (_requestedMode is SocialMode.Auto or SocialMode.BirthdayGift)
        {
            if (FindBirthdayGiftPlan(ctx.Memory, out NPC? bdayNpc, out string giftItemId, out string? chestLoc, out Point chestTile) && bdayNpc != null)
            {
                _activeMode = SocialMode.BirthdayGift;
                _targetNpcName = bdayNpc.Name;
                _targetGiftItemId = giftItemId;
                _giftChestLoc = chestLoc;
                _giftChestTile = chestTile;

                if (!string.IsNullOrEmpty(_giftChestLoc))
                {
                    ctx.Notify($"今天是【{bdayNpc.displayName}】生日，我去箱子拿份礼物给TA送过去！", false);
                    _phase = Phase.FetchGiftFromChest;
                }
                else
                {
                    ctx.Notify($"今天是【{bdayNpc.displayName}】生日，我正好带着礼物，现在去送给TA！", false);
                    _phase = Phase.TravelToNpcOrHub;
                }
                return TaskTickResult.Running();
            }

            if (_requestedMode == SocialMode.BirthdayGift)
                return TaskTickResult.Completed("今天没有未送礼的过生日村民，或背包/箱子里暂无TA喜欢的礼物");
        }

        _activeMode = SocialMode.TownHangout;
        _phase = Phase.TravelToNpcOrHub;
        return TaskTickResult.Running();
    }

    private TaskTickResult TickFetchGiftFromChest(BotContext ctx)
    {
        if (string.IsNullOrEmpty(_giftChestLoc) || string.IsNullOrEmpty(_targetGiftItemId))
        {
            _phase = Phase.TravelToNpcOrHub;
            return TaskTickResult.Running();
        }

        if (!string.Equals(Game1.currentLocation.NameOrUniqueName, _giftChestLoc, StringComparison.OrdinalIgnoreCase))
        {
            _travel ??= new TravelToLocationTask(_giftChestLoc);
            TaskTickResult nav = _travel.Tick(ctx);
            if (nav.State == TaskTickState.Failed)
            {
                _travel = null;
                return TaskTickResult.Failed($"去箱子取生日礼物失败: {nav.Message}");
            }
            return TaskTickResult.Running();
        }
        _travel = null;

        GameLocation loc = Game1.currentLocation;
        if (!TilePathfinder.IsAdjacent(Game1.player.TilePoint, _giftChestTile))
        {
            if (!_pathStarted || !ctx.Pathfinder.IsActive)
            {
                _pathStarted = true;
                if (!ctx.Pathfinder.StartPath(loc, _giftChestTile, adjacentOnly: true))
                    return TaskTickResult.Failed("无法走到存放礼物的箱子旁");
            }
            if (ctx.Pathfinder.TickFollow(ctx.Player) == PathFollowStatus.StuckOrUnreachable)
                return TaskTickResult.Failed("前往存放礼物的箱子受阻");
            return TaskTickResult.Running();
        }

        ctx.Pathfinder.Clear(ctx.Player);
        ctx.Player.FaceTile(_giftChestTile);

        Chest? chest = ResolveChestOrFridgeAt(loc, _giftChestTile);
        if (chest == null)
        {
            _phase = Phase.TravelToNpcOrHub;
            return TaskTickResult.Running();
        }

        _waitingMutex = true;
        _mutexTicks = 0;

        chest.GetMutex().RequestLock(
            acquired: () =>
            {
                try
                {
                    TakeOneFromChest(chest, _targetGiftItemId);
                }
                finally
                {
                    chest.GetMutex().ReleaseLock();
                    _waitingMutex = false;
                    _giftChestLoc = null;
                    _pathStarted = false;
                    _phase = Phase.TravelToNpcOrHub;
                }
            },
            failed: () =>
            {
                _waitingMutex = false;
                _giftChestLoc = null;
                _pathStarted = false;
                _phase = Phase.TravelToNpcOrHub;
            });

        return TaskTickResult.Running();
    }

    private TaskTickResult TickTravelToNpcOrHub(BotContext ctx)
    {
        if (_activeMode == SocialMode.BirthdayGift)
        {
            NPC? targetNpc = Game1.getCharacterFromName(_targetNpcName);
            if (targetNpc == null || targetNpc.currentLocation == null)
                return TaskTickResult.Failed($"暂时找不到寿星 {_targetNpcName} 的位置");

            string destLoc = targetNpc.currentLocation.NameOrUniqueName;
            if (!string.Equals(Game1.currentLocation.NameOrUniqueName, destLoc, StringComparison.OrdinalIgnoreCase))
            {
                if (_travel == null || !string.Equals(_travel.Summary, $"前往{LocationGraph.FormatDisplayName(destLoc)}", StringComparison.Ordinal))
                    _travel = new TravelToLocationTask(destLoc);

                TaskTickResult nav = _travel.Tick(ctx);
                if (nav.State == TaskTickState.Failed)
                    return TaskTickResult.Failed($"暂时进不去 {targetNpc.displayName} 所在的 {LocationGraph.FormatDisplayName(destLoc)}（可能未开门或卧室未解锁）");
                return TaskTickResult.Running();
            }

            _travel = null;
            _pathStarted = false;
            _chaseTicks = 0;
            _phase = Phase.InteractWithNpc;
            return TaskTickResult.Running();
        }

        // TownHangout: pick Saloon in the evening (17:30-22:00), else Town square!
        string hub = Game1.timeOfDay >= 1730 && Game1.timeOfDay < 2200 ? "Saloon" : "Town";
        if (!string.Equals(Game1.currentLocation.NameOrUniqueName, hub, StringComparison.OrdinalIgnoreCase))
        {
            _travel ??= new TravelToLocationTask(hub);
            TaskTickResult nav = _travel.Tick(ctx);
            if (nav.State == TaskTickState.Failed)
                return BuildResult();
            return TaskTickResult.Running();
        }

        _travel = null;
        _pathStarted = false;
        _chaseTicks = 0;
        _phase = Phase.InteractWithNpc;
        return TaskTickResult.Running();
    }

    private TaskTickResult TickInteractWithNpc(BotContext ctx)
    {
        GameLocation loc = Game1.currentLocation;

        if (_activeMode == SocialMode.BirthdayGift)
        {
            NPC? npc = loc.characters.FirstOrDefault(c => string.Equals(c.Name, _targetNpcName, StringComparison.OrdinalIgnoreCase));
            if (npc == null)
            {
                // NPC walked to another map -> re-track!
                _phase = Phase.TravelToNpcOrHub;
                return TaskTickResult.Running();
            }

            Point npcTile = npc.TilePoint;
            Point myTile = Game1.player.TilePoint;
            if (Math.Abs(myTile.X - npcTile.X) + Math.Abs(myTile.Y - npcTile.Y) > 2)
            {
                _chaseTicks++;
                if (_chaseTicks > 360)
                    return TaskTickResult.Failed($"在 {LocationGraph.FormatDisplayName(loc.NameOrUniqueName)} 追不上 {npc.displayName}");

                if (!_pathStarted || !ctx.Pathfinder.IsActive || _chaseTicks % 25 == 0)
                {
                    _pathStarted = true;
                    ctx.Pathfinder.StartPath(loc, npcTile, adjacentOnly: true);
                }
                ctx.Pathfinder.TickFollow(ctx.Player);
                return TaskTickResult.Running();
            }

            ctx.Pathfinder.Clear(ctx.Player);
            ctx.Player.StopMovement();
            ctx.Player.FaceTile(npcTile);

            int giftSlot = FindBagSlotByItemId(_targetGiftItemId);
            if (giftSlot >= 0 && Game1.player.Items[giftSlot] is SObject giftObj)
            {
                if (CanGiveGiftToday(npc))
                {
                    ctx.Player.SelectToolSlot(giftSlot);
                    npc.receiveGift(giftObj, Game1.player, updateGiftLimitInfo: true, friendshipChangeMultiplier: 1f, showResponse: false);
                    Game1.player.reduceActiveItemByOne();
                    _giftedBirthday = true;
                    _giftedLabel = $"给寿星【{npc.displayName}】送上了【{giftObj.DisplayName}】";
                    ctx.Player.TrySendEmote("heart", minCooldownSeconds: 1.0);
                }
            }

            TryChatWithNpcNatively(npc, ctx);
            return BuildResult();
        }

        // TownHangout mode: greet up to 3 un-talked villagers in current map
        if (_chattedCount >= 3)
            return BuildResult();

        NPC? nextVillager = FindNearestUntalkedVillager(loc, Game1.player.TilePoint);
        if (nextVillager == null)
            return BuildResult();

        Point vt = nextVillager.TilePoint;
        Point cur = Game1.player.TilePoint;
        if (Math.Abs(cur.X - vt.X) + Math.Abs(cur.Y - vt.Y) > 2)
        {
            _chaseTicks++;
            if (_chaseTicks > 240)
            {
                _visitedNpcs.Add(nextVillager.Name);
                _chaseTicks = 0;
                _pathStarted = false;
                return TaskTickResult.Running();
            }

            if (!_pathStarted || !ctx.Pathfinder.IsActive || _chaseTicks % 25 == 0)
            {
                _pathStarted = true;
                if (!ctx.Pathfinder.StartPath(loc, vt, adjacentOnly: true))
                {
                    _visitedNpcs.Add(nextVillager.Name);
                    _pathStarted = false;
                    return TaskTickResult.Running();
                }
            }

            if (ctx.Pathfinder.TickFollow(ctx.Player) == PathFollowStatus.StuckOrUnreachable)
            {
                _visitedNpcs.Add(nextVillager.Name);
                _pathStarted = false;
                _chaseTicks = 0;
            }
            return TaskTickResult.Running();
        }

        ctx.Pathfinder.Clear(ctx.Player);
        ctx.Player.StopMovement();
        ctx.Player.FaceTile(vt);

        TryChatWithNpcNatively(nextVillager, ctx);
        _visitedNpcs.Add(nextVillager.Name);
        _chaseTicks = 0;
        _pathStarted = false;
        _cooldownTicks = 25;
        return TaskTickResult.Running();
    }

    private void TryChatWithNpcNatively(NPC npc, BotContext ctx)
    {
        if (Game1.player == null || !npc.IsVillager)
            return;

        if (!Game1.player.friendshipData.TryGetValue(npc.Name, out Friendship? fs) || !fs.TalkedToToday)
        {
            npc.grantConversationFriendship(Game1.player, 20);
            _chattedCount++;
            ctx.Player.TrySendEmote("happy", minCooldownSeconds: 2.0);
            ctx.Monitor.Log($"[Socialize] Greeted {npc.displayName} (+20 friendship).", LogLevel.Info);
        }
    }

    private TaskTickResult BuildResult()
    {
        if (_giftedBirthday && !string.IsNullOrEmpty(_giftedLabel))
            return TaskTickResult.Completed($"社交完成：{_giftedLabel}，顺便祝TA生日快乐啦！");

        if (_chattedCount > 0)
            return TaskTickResult.Completed($"去{LocationGraph.FormatDisplayName(Game1.currentLocation?.NameOrUniqueName)}逛了一圈，和 {_chattedCount} 位村民聊了天刷了好感~");

        return TaskTickResult.Completed("去镇上逛了一圈，大家今天都聊过啦");
    }

    private NPC? FindNearestUntalkedVillager(GameLocation loc, Point origin)
    {
        NPC? best = null;
        int bestDist = int.MaxValue;
        foreach (NPC c in loc.characters)
        {
            if (c == null || !c.IsVillager || _visitedNpcs.Contains(c.Name))
                continue;
            if (Game1.player.friendshipData.TryGetValue(c.Name, out Friendship? fs) && fs.TalkedToToday)
                continue;

            int d = Math.Abs(c.TilePoint.X - origin.X) + Math.Abs(c.TilePoint.Y - origin.Y);
            if (d < bestDist)
            {
                bestDist = d;
                best = c;
            }
        }
        return best;
    }

    private static bool CanGiveGiftToday(NPC npc)
    {
        if (Game1.player == null || !npc.CanReceiveGifts())
            return false;
        if (!Game1.player.friendshipData.TryGetValue(npc.Name, out Friendship? fs))
            return true;
        if (fs.GiftsToday > 0)
            return false;
        return npc.isBirthday() || fs.GiftsThisWeek < 2;
    }

    private static bool FindBirthdayGiftPlan(
        WorkerMemory? memory,
        out NPC? birthdayNpc,
        out string giftItemId,
        out string? chestLoc,
        out Point chestTile)
    {
        birthdayNpc = null;
        giftItemId = string.Empty;
        chestLoc = null;
        chestTile = Point.Zero;

        if (Game1.player == null)
            return false;

        string curSeason = (Game1.currentSeason ?? "spring").ToLowerInvariant();
        int curDay = Game1.dayOfMonth;

        var birthdayNpcs = Utility.getAllCharacters()
            .Where(n => n != null && n.IsVillager && n.CanReceiveGifts() &&
                n.Birthday_Day == curDay &&
                string.Equals(n.Birthday_Season, curSeason, StringComparison.OrdinalIgnoreCase) &&
                CanGiveGiftToday(n))
            .ToList();

        if (birthdayNpcs.Count == 0)
            return false;

        foreach (NPC npc in birthdayNpcs)
        {
            // 1. Check inventory first for Loved, then Liked
            SObject? bagLoved = null;
            SObject? bagLiked = null;
            foreach (Item? it in Game1.player.Items)
            {
                if (it is not SObject o || o.bigCraftable.Value) continue;
                int taste = npc.getGiftTasteForThisItem(o);
                if (taste == NPC.gift_taste_love && bagLoved == null) bagLoved = o;
                else if (taste == NPC.gift_taste_like && bagLiked == null) bagLiked = o;
            }

            if (bagLoved != null)
            {
                birthdayNpc = npc;
                giftItemId = bagLoved.ItemId;
                return true;
            }

            // 2. Check Farm/Home chests & fridges for Loved gift!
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
                        if (it is SObject o && !o.bigCraftable.Value && npc.getGiftTasteForThisItem(o) == NPC.gift_taste_love)
                        {
                            birthdayNpc = npc;
                            giftItemId = o.ItemId;
                            chestLoc = locName;
                            chestTile = tile;
                            return true;
                        }
                    }
                }
                if (loc is FarmHouse fh && fh.fridge.Value != null && fh.fridgePosition != Point.Zero)
                {
                    foreach (Item? it in fh.fridge.Value.GetItemsForPlayer())
                    {
                        if (it is SObject o && !o.bigCraftable.Value && npc.getGiftTasteForThisItem(o) == NPC.gift_taste_love)
                        {
                            birthdayNpc = npc;
                            giftItemId = o.ItemId;
                            chestLoc = locName;
                            chestTile = fh.fridgePosition;
                            return true;
                        }
                    }
                }
            }

            if (bagLiked != null)
            {
                birthdayNpc = npc;
                giftItemId = bagLiked.ItemId;
                return true;
            }
        }

        return false;
    }

    private static int FindBagSlotByItemId(string? itemId)
    {
        if (Game1.player == null || string.IsNullOrEmpty(itemId))
            return -1;
        for (int i = 0; i < Game1.player.Items.Count; i++)
        {
            if (Game1.player.Items[i] is SObject o && string.Equals(o.ItemId, itemId, StringComparison.OrdinalIgnoreCase))
                return i;
        }
        return -1;
    }

    private static void TakeOneFromChest(Chest chest, string itemId)
    {
        Farmer? p = Game1.player;
        if (p == null) return;
        var items = chest.GetItemsForPlayer();
        for (int i = 0; i < items.Count; i++)
        {
            if (items[i] is not SObject o || !string.Equals(o.ItemId, itemId, StringComparison.OrdinalIgnoreCase) || o.Stack <= 0)
                continue;
            if (!InventoryHelper.CanAcceptItem(o))
                continue;

            if (o.Stack == 1)
            {
                if (p.addItemToInventoryBool(o))
                    items[i] = null;
            }
            else
            {
                Item split = o.getOne();
                split.Stack = 1;
                if (split is SObject so) so.Quality = o.Quality;
                if (p.addItemToInventoryBool(split))
                    o.Stack--;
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
