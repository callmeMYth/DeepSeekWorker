using DeepSeekWorker.Core;
using DeepSeekWorker.Movement;
using Microsoft.Xna.Framework;
using StardewModdingAPI;
using StardewValley;
using StardewValley.Menus;
using StardewValley.Tools;

namespace DeepSeekWorker.Skills;

/// <summary>
/// Safely retrieves or obtains a missing tool for THIS AI farmhand:
/// 1. STRICT ANTI-THEFT RULE: NEVER searches random public/other players' chests!
///    Only checks THIS AI's own PersonalToolChest, and ONLY takes an item if
///    <see cref="WorkerMemory.IsMyRecordedStoredTool"/> confirms exact ownership (type + ID + UpgradeLevel).
/// 2. Missing FishingRod:
///    - Reads unread mail & visits Beach (Day 2+, 6:00-17:00) to trigger Willy's free Bamboo Pole event.
///    - Otherwise asks player spending permission via SpendingGuard to buy a rod at FishShop.
/// 3. Missing MeleeWeapon (non-scythe):
///    - Visits Mine (Day 5+) to trigger Marlon's free Rusty Sword event.
/// 4. Immediately records any newly obtained tool in WorkerMemory as owned by this AI.
/// </summary>
public sealed class AcquireToolSkill : IBotTask
{
    private enum Phase
    {
        CheckAlreadyOwned,
        RetrieveFromOwnChest,
        CheckMailbox,
        TriggerFreeEvent,
        BuyAtFishShop,
        HandleShopMenu
    }

    private readonly string _toolType;
    private readonly bool _approvedToBuy;

    private Phase _phase = Phase.CheckAlreadyOwned;
    private ChestSkill? _retrieveSubtask;
    private TravelToLocationTask? _travel;
    private Point? _targetTile;
    private bool _pathStarted;
    private int _waitTicks;
    private int _cooldownTicks;

    public string Name => "AcquireTool";
    public string Summary => $"获取自己的工具({FormatToolZh(_toolType)})";

    public AcquireToolSkill(string toolType = "fishingrod", bool approvedToBuy = false)
    {
        _toolType = WorkerMemory.NormalizeCategory(toolType);
        _approvedToBuy = approvedToBuy;
    }

    public TaskTickResult Tick(BotContext ctx)
    {
        if (Game1.player == null || Game1.currentLocation == null || Game1.isWarping || Game1.globalFade || Game1.eventUp)
            return TaskTickResult.Running();

        if (_cooldownTicks > 0)
        {
            _cooldownTicks--;
            return TaskTickResult.Running();
        }

        // Already carrying the tool -> record ownership and finish!
        if (HasDesiredTool(Game1.player, _toolType))
        {
            ctx.Memory.SyncOwnedToolsFromInventory();
            ctx.Pathfinder.Clear(ctx.Player);
            return TaskTickResult.Completed($"已经拿到我的【{FormatToolZh(_toolType)}】并登记好记录了！");
        }

        switch (_phase)
        {
            case Phase.CheckAlreadyOwned:
            {
                if (_approvedToBuy && _toolType == "fishingrod")
                {
                    _phase = Phase.BuyAtFishShop;
                    return TaskTickResult.Running();
                }

                // Step 1: ONLY check our OWN PersonalToolChest if WorkerMemory confirms we stored our tool there!
                if (ctx.Memory.HasRecordedStoredTool(_toolType) && ctx.Memory.GetPersonalToolChest() != null)
                {
                    ctx.Notify($"记录显示我的【{FormatToolZh(_toolType)}】存在我的专属工具箱里，我去取回（绝不碰别人的箱子）", false);
                    _retrieveSubtask = new ChestSkill(null, ChestDepositMode.RetrieveOwnTools, _toolType);
                    _phase = Phase.RetrieveFromOwnChest;
                    return TaskTickResult.Running();
                }

                return DecideFreeOrBuyPath(ctx);
            }

            case Phase.RetrieveFromOwnChest:
            {
                if (_retrieveSubtask == null)
                    return DecideFreeOrBuyPath(ctx);

                TaskTickResult res = _retrieveSubtask.Tick(ctx);
                if (res.State == TaskTickState.Running)
                    return TaskTickResult.Running();

                _retrieveSubtask = null;
                if (HasDesiredTool(Game1.player, _toolType))
                {
                    ctx.Memory.SyncOwnedToolsFromInventory();
                    return TaskTickResult.Completed($"已从我的专属工具箱取回自己的【{FormatToolZh(_toolType)}】！");
                }

                return DecideFreeOrBuyPath(ctx);
            }

            case Phase.CheckMailbox:
                return TickCheckMailbox(ctx);

            case Phase.TriggerFreeEvent:
                return TickTriggerFreeEvent(ctx);

            case Phase.BuyAtFishShop:
                return TickBuyAtFishShop(ctx);

            case Phase.HandleShopMenu:
                return TickHandleShopMenu(ctx);
        }

        return TaskTickResult.Running();
    }

    public void OnSuspend(BotContext ctx)
    {
        _pathStarted = false;
        _retrieveSubtask?.OnSuspend(ctx);
        _travel?.OnSuspend(ctx);
        ctx.Pathfinder.Clear(ctx.Player);
    }

    private TaskTickResult DecideFreeOrBuyPath(BotContext ctx)
    {
        Farmer p = Game1.player;

        if (_toolType == "fishingrod")
        {
            bool seenWillyEvent = p.eventsSeen.Contains("739330");
            if (!seenWillyEvent && Game1.Date.TotalDays >= 1)
            {
                if (Game1.timeOfDay >= 1700)
                    return TaskTickResult.Failed("现在已过 17:00，威利不在海边码头了，明天白天 6:00-17:00 我再去海边免费领竹鱼竿");

                if (p.mailbox.Count > 0 && !p.mailReceived.Contains("spring_2_1"))
                {
                    ctx.Notify("我先回小屋门口收一下威利的来信，再去沙滩(Beach)免费领竹鱼竿", false);
                    _phase = Phase.CheckMailbox;
                    return TaskTickResult.Running();
                }

                ctx.Notify("我没有鱼竿，现在去沙滩(Beach)找威利免费领竹鱼竿！", false);
                _phase = Phase.TriggerFreeEvent;
                _waitTicks = 0;
                return TaskTickResult.Running();
            }

            int rodCost = p.Money >= 500 ? 500 : 25;
            string rodName = rodCost >= 500 ? "竹鱼竿" : "训练用鱼竿";

            if (p.Money < 25)
                return TaskTickResult.Failed($"没有鱼竿且余额不足 25g（今天第 {Game1.Date.TotalDays + 1} 天，第 2 天起可去海边免费领竹鱼竿）");

            if (!_approvedToBuy)
            {
                bool autoGo = ctx.Spending.RequestApproval(
                    purpose: $"去海边渔具店向威利购买属于我的【{rodName}】",
                    costGold: rodCost,
                    resourceStatus: Game1.Date.TotalDays < 1 ? "今天第1天暂未收到威利送杆信" : "威利免费鱼竿已领过且不在我个人工具箱",
                    createApprovedTask: () => new AcquireToolSkill("fishingrod", approvedToBuy: true),
                    ctx: ctx);
                return TaskTickResult.Completed(autoGo
                    ? $"正在直接去买【{rodName}】（{rodCost}g）"
                    : $"已请示是否购买【{rodName}】（{rodCost}g），等待回复 {ctx.Config.TriggerPrefix} 同意");
            }

            _phase = Phase.BuyAtFishShop;
            return TaskTickResult.Running();
        }

        if (_toolType == "weapon")
        {
            if (!p.eventsSeen.Contains("100162") && Game1.Date.TotalDays >= 4)
            {
                ctx.Notify("我现在去矿洞(Mine)找马龙免费领生锈的剑！", false);
                _phase = Phase.TriggerFreeEvent;
                _waitTicks = 0;
                return TaskTickResult.Running();
            }

            return TaskTickResult.Failed("我的个人工具箱里没有武器，不敢乱动别人的箱子，请把我的武器放回我的专属工具箱");
        }

        if (p.toolBeingUpgraded.Value != null && MatchesTool(p.toolBeingUpgraded.Value, _toolType))
        {
            return TaskTickResult.Failed($"我的【{FormatToolZh(_toolType)}】目前还在克林特那升级（剩 {p.daysLeftForToolUpgrade.Value} 天）");
        }

        return TaskTickResult.Failed($"我的【{FormatToolZh(_toolType)}】不在身上也不在我的专属工具箱里（为防拿错我不会翻别人的箱子）");
    }

    private TaskTickResult TickCheckMailbox(BotContext ctx)
    {
        if (Game1.player.mailbox.Count == 0)
        {
            ctx.Notify("信件收完啦，现在去沙滩(Beach)找威利免费领竹鱼竿！", false);
            _phase = Phase.TriggerFreeEvent;
            _waitTicks = 0;
            return TaskTickResult.Running();
        }

        if (!string.Equals(Game1.currentLocation.NameOrUniqueName, "Farm", StringComparison.OrdinalIgnoreCase))
        {
            _travel ??= new TravelToLocationTask("Farm");
            TaskTickResult nav = _travel.Tick(ctx);
            if (nav.State == TaskTickState.Failed)
            {
                _travel = null;
                _phase = Phase.TriggerFreeEvent;
                return TaskTickResult.Running();
            }
            return TaskTickResult.Running();
        }

        _travel = null;
        Point mailboxTile = Game1.player.getMailboxPosition();
        if (!TilePathfinder.IsAdjacent(Game1.player.TilePoint, mailboxTile))
        {
            if (!_pathStarted || _targetTile != mailboxTile)
            {
                _targetTile = mailboxTile;
                _pathStarted = true;
                if (!ctx.Pathfinder.StartPath(Game1.currentLocation, mailboxTile, adjacentOnly: true))
                {
                    _phase = Phase.TriggerFreeEvent;
                    return TaskTickResult.Running();
                }
            }

            if (ctx.Pathfinder.TickFollow(ctx.Player) == PathFollowStatus.StuckOrUnreachable)
            {
                _pathStarted = false;
                _phase = Phase.TriggerFreeEvent;
            }
            return TaskTickResult.Running();
        }

        ctx.Pathfinder.Clear(ctx.Player);
        ctx.Player.TryInteractTile(mailboxTile);
        _cooldownTicks = 30;
        return TaskTickResult.Running();
    }

    private TaskTickResult TickTriggerFreeEvent(BotContext ctx)
    {
        string destMap = _toolType == "weapon" ? "Mine" : "Beach";

        if (!string.Equals(Game1.currentLocation.NameOrUniqueName, destMap, StringComparison.OrdinalIgnoreCase))
        {
            _travel ??= new TravelToLocationTask(destMap);
            TaskTickResult nav = _travel.Tick(ctx);
            if (nav.State == TaskTickState.Failed)
                return TaskTickResult.Failed($"前往{LocationGraph.FormatDisplayName(destMap)}领工具失败: {nav.Message}");
            return TaskTickResult.Running();
        }

        _travel = null;
        _waitTicks++;

        if (_waitTicks == 15)
        {
            Point inward = destMap == "Beach" ? new Point(38, 12) : new Point(18, 11);
            ctx.Pathfinder.StartPath(Game1.currentLocation, inward, adjacentOnly: false, allowGoalTileBlocked: true);
        }
        if (ctx.Pathfinder.IsActive)
            ctx.Pathfinder.TickFollow(ctx.Player);

        if (_waitTicks > 240)
        {
            if (HasDesiredTool(Game1.player, _toolType))
            {
                ctx.Memory.SyncOwnedToolsFromInventory();
                return TaskTickResult.Completed($"已领到我的【{FormatToolZh(_toolType)}】并记录在册！");
            }

            return TaskTickResult.Failed($"已到达{LocationGraph.FormatDisplayName(destMap)}但未触发赠予剧情（请确认是否已到第2天且在6:00-17:00）");
        }

        return TaskTickResult.Running();
    }

    private TaskTickResult TickBuyAtFishShop(BotContext ctx)
    {
        if (Game1.timeOfDay < 900 || Game1.timeOfDay >= 1700)
            return TaskTickResult.Failed($"现在是 {Game1.timeOfDay}，威利渔具店 9:00-17:00 营业，开门后再买鱼竿");

        if (!string.Equals(Game1.currentLocation.NameOrUniqueName, "FishShop", StringComparison.OrdinalIgnoreCase))
        {
            _travel ??= new TravelToLocationTask("FishShop");
            TaskTickResult nav = _travel.Tick(ctx);
            if (nav.State == TaskTickState.Failed)
                return TaskTickResult.Failed($"前往渔具店失败: {nav.Message}");
            return TaskTickResult.Running();
        }

        _travel = null;
        Point counter = ShopHelper.FindCounterTile(Game1.currentLocation, "fishshop");

        if (!TilePathfinder.IsAdjacent(Game1.player.TilePoint, counter))
        {
            if (!_pathStarted || _targetTile != counter)
            {
                _targetTile = counter;
                _pathStarted = true;
                if (!ctx.Pathfinder.StartPath(Game1.currentLocation, counter, adjacentOnly: true))
                    return TaskTickResult.Failed("渔具店内无法走到威利柜台前");
            }

            if (ctx.Pathfinder.TickFollow(ctx.Player) == PathFollowStatus.StuckOrUnreachable)
                return TaskTickResult.Failed("前往威利柜台受阻");
            return TaskTickResult.Running();
        }

        ctx.Pathfinder.Clear(ctx.Player);
        ShopHelper.TryInteractShopCounter(ctx.Player, Game1.currentLocation, counter);
        _waitTicks = 0;
        _cooldownTicks = 20;
        _phase = Phase.HandleShopMenu;
        return TaskTickResult.Running();
    }

    private TaskTickResult TickHandleShopMenu(BotContext ctx)
    {
        _waitTicks++;
        if (Game1.activeClickableMenu is ShopMenu shop)
        {
            int bestIdx = -1;
            int bestPrice = -1;
            for (int i = 0; i < shop.forSale.Count; i++)
            {
                if (shop.forSale[i] is FishingRod rod)
                {
                    int price = shop.itemPriceAndStock.TryGetValue(rod, out var info) ? info.Price : 500;
                    if (price <= Game1.player.Money && price <= 500 && price > bestPrice)
                    {
                        bestPrice = price;
                        bestIdx = i;
                    }
                }
            }

            if (bestIdx >= 0)
            {
                ShopHelper.PurchaseFromShopMenu(shop, bestIdx, 1);
                shop.exitThisMenu(playSound: false);

                if (HasDesiredTool(Game1.player, "fishingrod"))
                {
                    ctx.Memory.SyncOwnedToolsFromInventory();
                    return TaskTickResult.Completed($"已在威利渔具店买到我的鱼竿（花费 {bestPrice}g）并登记在册！");
                }
            }

            shop.exitThisMenu(playSound: false);
            return TaskTickResult.Failed("渔具店未找到可购买的鱼竿或余额不足");
        }

        if (_waitTicks > 180)
            return TaskTickResult.Failed("威利目前不在柜台前，暂时买不到鱼竿");

        return TaskTickResult.Running();
    }

    public static bool HasDesiredTool(Farmer? p, string toolType)
    {
        if (p == null) return false;
        string norm = WorkerMemory.NormalizeCategory(toolType);
        return p.Items.Any(i => i != null && MatchesTool(i, norm));
    }

    private static bool MatchesTool(Item item, string normType) => normType switch
    {
        "fishingrod" => item is FishingRod,
        "axe" => item is Axe,
        "pickaxe" => item is Pickaxe,
        "hoe" => item is Hoe,
        "wateringcan" => item is WateringCan,
        "scythe" => item is MeleeWeapon w && w.isScythe(),
        "weapon" => item is MeleeWeapon w && !w.isScythe(),
        _ => item is Tool
    };

    private static string FormatToolZh(string norm) => norm switch
    {
        "fishingrod" => "鱼竿",
        "pickaxe" => "镐子",
        "axe" => "斧头",
        "wateringcan" => "洒水壶",
        "hoe" => "锄头",
        "scythe" => "镰刀",
        "weapon" => "武器",
        _ => norm
    };
}
