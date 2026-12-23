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
/// Autonomous zero-investment money-earning skill:
/// Repeatedly fishes high-value waters (Mountain/Beach/Forest) and ships caught fish/forage
/// via the native Farm ShippingBin (`bin.shipItem`), while keeping all tools, weapons,
/// metal bars/ores/coal, and reserve food intact.
/// </summary>
public sealed class EarnMoneySkill : IBotTask
{
    private enum Phase
    {
        CheckProgress,
        FishingBatch,
        TravelToFarm,
        WalkToShippingBin,
        ShipItems
    }

    // Never ship ores, coal, or metal bars so tool-upgrade materials stay safe!
    private static readonly HashSet<string> ProtectedMaterialIds = new(StringComparer.OrdinalIgnoreCase)
    {
        "378", "380", "382", "384", "386", // Copper/Iron/Coal/Gold/Iridium ore
        "334", "335", "336", "337",        // Copper/Iron/Gold/Iridium bar
        "388", "390", "709"                // Wood, Stone, Hardwood
    };

    private readonly int _targetGold;
    private readonly string _purpose;

    private Phase _phase = Phase.CheckProgress;
    private FishSkill? _fishSubtask;
    private TravelToLocationTask? _travelSubtask;
    private Point _binInteractTile;
    private bool _pathStarted;
    private int _shippedValueToday;
    private int _batchesDone;
    private bool _acquireRodAttempted;

    public string Name => "EarnMoney";
    public string Summary => $"钓鱼出货赚钱(目标 {_targetGold:N0}g，用于{_purpose})";

    public EarnMoneySkill(int targetGold, string purpose = "升级工具")
    {
        _targetGold = Math.Max(100, targetGold);
        _purpose = string.IsNullOrWhiteSpace(purpose) ? "攒钱" : purpose.Trim();
    }

    public TaskTickResult Tick(BotContext ctx)
    {
        if (Game1.player == null || Game1.currentLocation == null || Game1.isWarping || Game1.globalFade || Game1.eventUp)
            return TaskTickResult.Running();

        int currentMoney = Game1.player.Money;
        int pendingShipValue = EstimateCurrentShippingBinValue();
        int bagSellableValue = EstimateBagSellableValue(ctx.Config.FoodReserveStacks);

        if (currentMoney >= _targetGold)
        {
            return TaskTickResult.Completed($"资金已达标（当前余额 {currentMoney:N0}g >= {_targetGold:N0}g）");
        }

        switch (_phase)
        {
            case Phase.CheckProgress:
            {
                // If already enough money is queued in the shipping bin for tonight's payout, stop fishing!
                if (currentMoney + pendingShipValue >= _targetGold)
                {
                    return TaskTickResult.Completed(
                        $"已出货约 {pendingShipValue:N0}g，今晚睡觉结算后余额即可达到 {_targetGold:N0}g（用于{_purpose}）");
                }

                // If bag already holds enough sellable loot to reach goal, go ship immediately!
                if (bagSellableValue > 0 && (currentMoney + pendingShipValue + bagSellableValue >= _targetGold || Game1.player.freeSpotsInInventory() <= 2))
                {
                    _phase = Phase.TravelToFarm;
                    return TaskTickResult.Running();
                }

                // If missing a fishing rod, automatically go acquire one (chest / Willy's free Bamboo Pole) first!
                if (!HasFishingRod())
                {
                    if (!_acquireRodAttempted)
                    {
                        _acquireRodAttempted = true;
                        ctx.Notify("准备赚钱但还没有鱼竿，我先去领/找鱼竿，拿到再开始钓鱼赚钱！", false);
                        ctx.Tasks.PushInterrupt(new AcquireToolSkill("fishingrod"), ctx);
                        return TaskTickResult.Running();
                    }

                    if (bagSellableValue > 0)
                    {
                        _phase = Phase.TravelToFarm;
                        return TaskTickResult.Running();
                    }

                    // Fallback: forage beach shells/forage to earn starter money when rod isn't obtainable yet
                    ctx.Notify("暂时拿不到鱼竿，我先去沙滩(Beach)捡贝壳和采集物拿去出货赚钱！", false);
                    ctx.Tasks.PushInterrupt(new GatherSkill("forage", 8, "Beach"), ctx);
                    return TaskTickResult.Running();
                }

                // Start a batch of fishing (6 fish per trip, mountain lake is best all-season money!)
                string fishMap = ChooseBestFishingMap();
                _batchesDone++;
                _fishSubtask = new FishSkill(fishMap, count: 6);
                ctx.Notify($"资金还差 {Math.Max(0, _targetGold - currentMoney - pendingShipValue):N0}g，去{LocationGraph.FormatDisplayName(fishMap)}钓鱼赚钱(第{_batchesDone}轮)", false);
                _phase = Phase.FishingBatch;
                return TaskTickResult.Running();
            }

            case Phase.FishingBatch:
            {
                if (_fishSubtask == null)
                {
                    _phase = Phase.TravelToFarm;
                    return TaskTickResult.Running();
                }

                TaskTickResult res = _fishSubtask.Tick(ctx);
                if (res.State == TaskTickState.Running)
                    return TaskTickResult.Running();

                _fishSubtask = null;
                if (res.State == TaskTickState.Failed && EstimateBagSellableValue(ctx.Config.FoodReserveStacks) == 0)
                    return TaskTickResult.Failed($"赚钱钓鱼中断: {res.Message}");

                _phase = Phase.TravelToFarm;
                return TaskTickResult.Running();
            }

            case Phase.TravelToFarm:
            {
                if (!string.Equals(Game1.currentLocation.NameOrUniqueName, "Farm", StringComparison.OrdinalIgnoreCase))
                {
                    _travelSubtask ??= new TravelToLocationTask("Farm");
                    TaskTickResult nav = _travelSubtask.Tick(ctx);
                    if (nav.State == TaskTickState.Failed)
                        return TaskTickResult.Failed($"返回农场出货失败: {nav.Message}");
                    return TaskTickResult.Running();
                }

                _travelSubtask = null;
                Farm? farm = Game1.getFarm();
                ShippingBin? bin = farm?.buildings.OfType<ShippingBin>().FirstOrDefault();
                if (bin == null)
                    return TaskTickResult.Failed("农场未找到出货箱，无法卖出鱼获");

                // Stand right in front of the shipping bin
                _binInteractTile = new Point(bin.tileX.Value, bin.tileY.Value + bin.tilesHigh.Value - 1);
                _pathStarted = false;
                _phase = Phase.WalkToShippingBin;
                return TaskTickResult.Running();
            }

            case Phase.WalkToShippingBin:
            {
                if (TilePathfinder.IsAdjacent(Game1.player.TilePoint, _binInteractTile))
                {
                    ctx.Pathfinder.Clear(ctx.Player);
                    _phase = Phase.ShipItems;
                    return TaskTickResult.Running();
                }

                if (!_pathStarted || !ctx.Pathfinder.IsActive)
                {
                    _pathStarted = true;
                    if (!ctx.Pathfinder.StartPath(Game1.currentLocation, _binInteractTile, adjacentOnly: true))
                        return TaskTickResult.Failed("无法走到农场出货箱旁");
                }

                PathFollowStatus move = ctx.Pathfinder.TickFollow(ctx.Player);
                if (move == PathFollowStatus.StuckOrUnreachable)
                    return TaskTickResult.Failed("前往农场出货箱受阻");

                return TaskTickResult.Running();
            }

            case Phase.ShipItems:
            {
                Farm? farm = Game1.getFarm();
                ShippingBin? bin = farm?.buildings.OfType<ShippingBin>().FirstOrDefault();
                if (bin == null)
                    return TaskTickResult.Failed("农场未找到出货箱");

                ctx.Player.FaceTile(_binInteractTile);
                int shippedNow = ShipSellableItems(bin, ctx.Config.FoodReserveStacks, ctx.Monitor);
                _shippedValueToday += shippedNow;

                if (shippedNow > 0)
                {
                    int totalPending = EstimateCurrentShippingBinValue();
                    ctx.Notify($"已将鱼获/采集物放入出货箱(约 {shippedNow:N0}g，今日累计待结算 {totalPending:N0}g)", false);
                }

                _phase = Phase.CheckProgress;
                return TaskTickResult.Running();
            }
        }

        return TaskTickResult.Running();
    }

    public void OnSuspend(BotContext ctx)
    {
        _pathStarted = false;
        _fishSubtask?.OnSuspend(ctx);
        _travelSubtask?.OnSuspend(ctx);
        ctx.Pathfinder.Clear(ctx.Player);
    }

    public void OnCancel(BotContext ctx)
    {
        _fishSubtask?.OnCancel(ctx);
        ctx.Pathfinder.Clear(ctx.Player);
    }

    private static string ChooseBestFishingMap()
    {
        // Mountain lake has great all-season value; Forest river is strong on rainy days (Catfish!)
        if (Game1.isRaining && Game1.currentSeason is "spring" or "fall")
            return "Forest";
        if (Game1.currentSeason == "summer")
            return "Beach";
        return "Mountain";
    }

    private static int ShipSellableItems(ShippingBin bin, int foodReserveStacks, IMonitor monitor)
    {
        Farmer? p = Game1.player;
        if (p == null)
            return 0;

        HashSet<int> reservedFood = GetReservedFoodSlots(p, foodReserveStacks);
        int estimatedGold = 0;

        // Collect list first because bin.shipItem mutates p.Items
        var toShip = new List<Item>();
        for (int i = 0; i < p.Items.Count; i++)
        {
            Item? item = p.Items[i];
            if (item == null || reservedFood.Contains(i))
                continue;

            if (!IsSafeToShip(item))
                continue;

            toShip.Add(item);
        }

        Farm? farm = Game1.getFarm();
        if (farm == null)
            return 0;

        var shippingBin = farm.getShippingBin(p);
        foreach (Item item in toShip)
        {
            int val = item.sellToStorePrice() * item.Stack;
            if (val <= 0)
                continue;

            p.removeItemFromInventory(item);
            shippingBin.Add(item);
            bin.showShipment(item, playThrowSound: false);
            farm.lastItemShipped = item;
            estimatedGold += val;
        }

        monitor.Log($"[EarnMoneySkill] Shipped {toShip.Count} stack(s), est. value {estimatedGold}g.", LogLevel.Info);
        return estimatedGold;
    }

    private static bool IsSafeToShip(Item item)
    {
        if (item is Tool || item is Ring || item is Boots || item is Hat || item is Clothing)
            return false;

        if (!item.canBeShipped() || item.sellToStorePrice() <= 0)
            return false;

        if (ProtectedMaterialIds.Contains(item.ItemId))
            return false;

        // Ship fish, shells, gems, forage, monster loot — keep harvested crops safe for the dedicated Crop Chest!
        if (item is SObject obj)
        {
            return obj.Category is SObject.FishCategory
                or SObject.GreensCategory
                or SObject.GemCategory
                or SObject.mineralsCategory
                or SObject.monsterLootCategory;
        }

        return false;
    }

    private static int EstimateBagSellableValue(int foodReserveStacks)
    {
        Farmer? p = Game1.player;
        if (p == null)
            return 0;

        HashSet<int> reservedFood = GetReservedFoodSlots(p, foodReserveStacks);
        int sum = 0;
        for (int i = 0; i < p.Items.Count; i++)
        {
            Item? item = p.Items[i];
            if (item == null || reservedFood.Contains(i) || !IsSafeToShip(item))
                continue;
            sum += Math.Max(0, item.sellToStorePrice()) * item.Stack;
        }
        return sum;
    }

    public static int EstimateCurrentShippingBinValue()
    {
        Farm? farm = Game1.getFarm();
        if (farm == null || Game1.player == null)
            return 0;

        int sum = 0;
        foreach (Item? item in farm.getShippingBin(Game1.player))
        {
            if (item != null)
                sum += Math.Max(0, item.sellToStorePrice()) * item.Stack;
        }
        return sum;
    }

    private static HashSet<int> GetReservedFoodSlots(Farmer p, int foodReserveStacks)
    {
        var candidates = new List<(int Slot, int Priority)>();
        for (int i = 0; i < p.Items.Count; i++)
        {
            if (p.Items[i] is SObject obj && RestockFoodSkill.IsAllowedConsumptionFood(obj))
                candidates.Add((i, RestockFoodSkill.GetFoodPriorityScore(obj) * 10 + obj.Stack));
        }

        return candidates
            .OrderByDescending(x => x.Priority)
            .Take(Math.Max(0, foodReserveStacks))
            .Select(x => x.Slot)
            .ToHashSet();
    }

    private static bool HasFishingRod()
    {
        if (Game1.player == null)
            return false;
        return Game1.player.Items.Any(i => i is StardewValley.Tools.FishingRod);
    }
}
