using DeepSeekWorker.Core;
using DeepSeekWorker.Movement;
using Microsoft.Xna.Framework;
using StardewModdingAPI;
using StardewValley;
using StardewValley.Buildings;
using StardewValley.GameData.Crops;
using StardewValley.Menus;
using StardewValley.TerrainFeatures;
using StardewValley.Tools;
using SObject = StardewValley.Object;

namespace DeepSeekWorker.Skills;

public enum FarmMode
{
    All,
    Harvest,
    Plant,
    Water
}

/// <summary>
/// Full autonomous farming skill for earning money and managing crops on the Farm:
/// 1. Harvests ready crops (auto-switches scythe for scythe crops like kale/wheat).
/// 2. Plants in-season seeds from inventory (reuses empty HoeDirt, or clears weeds/hoes neat plots with Hoe).
///    - If no in-season seeds in bag and planting requested: chooses the best profitable in-season seed
///      that can mature before season end, asks player approval via SpendingGuard, then buys at SeedShop!
/// 3. Waters dry crops (skips automatically on rainy days, auto-refills WateringCan at Farm pond/well).
/// 4. Optionally ships harvested crops to the Farm ShippingBin for passive money!
/// </summary>
public sealed class FarmSkill : IBotTask
{
    private enum Phase
    {
        TravelToFarm,
        Harvesting,
        ClearIndependentPlot,
        CheckSeedsAndPlanBuy,
        BuySeedsAtPierre,
        HandlePierreShop,
        Planting,
        RefillWateringCan,
        Watering,
        StoreHarvestInCropChest,
        ShipHarvest
    }

    private sealed record SeedChoice(string SeedItemId, string NameZh, int UnitPrice, int GrowDays, string ReasonZh);

    private readonly FarmMode _mode;
    private readonly int _targetPlantCount;
    private readonly string? _preferredSeedName;
    private readonly bool _sellHarvest;
    private readonly bool _useIndependentZone;
    private readonly bool _preferBrewingCrops;
    private readonly bool _approvedSeedBuy;
    private readonly string? _approvedSeedId;
    private readonly int _approvedBuyQty;
    private readonly HashSet<Point> _skippedTiles = new();

    private static readonly string[] WateringEmotes = { "music", "happy", "note", "heart" };
    private int _waterEmoteCounter;

    private Phase _phase = Phase.TravelToFarm;
    private TravelToLocationTask? _travel;
    private FarmZoneArea? _zone;
    private Point? _currentTile;
    private int _pendingClearToolSlot = -1;
    private bool _pathStarted;
    private int _cooldownTicks;
    private int _waitTicks;
    private int _harvestedCount;
    private int _clearedCount;
    private int _plantedCount;
    private int _wateredCount;
    private bool _doneHarvest;
    private bool _doneZoneClear;
    private bool _donePlant;
    private ChestSkill? _cropChestSubtask;
    private bool _triedRetrieveHoe;
    private bool _triedRetrieveCan;
    private Point? _lastHarvestTile;
    private int _sameTileHarvestAttempts;

    public string Name => _useIndependentZone ? "IndependentFarm" : "Farm";
    public string Summary => _approvedSeedBuy
        ? $"去皮埃尔杂货店买种子回{(_useIndependentZone ? "独立种植区" : "农场")}种植 x{_approvedBuyQty}"
        : _mode switch
        {
            FarmMode.Harvest => _useIndependentZone ? "去独立种植区收割成熟作物" : "去农场收割成熟作物",
            FarmMode.Water => _useIndependentZone ? "去独立种植区给作物浇水" : "去农场给作物浇水",
            FarmMode.Plant => _useIndependentZone ? $"去独立区开垦并自动选种种植 x{_targetPlantCount}" : $"去农场开荒播种 x{_targetPlantCount}",
            _ => _useIndependentZone ? $"去独立区一条龙开垦种植(收菜/自动选种/浇水 x{_targetPlantCount})" : "去农场一条龙种地(收菜/播种/浇水)"
        };

    public FarmSkill(
        FarmMode mode = FarmMode.All,
        int plantCount = 15,
        string? seedName = null,
        bool sellHarvest = false,
        bool approvedSeedBuy = false,
        string? approvedSeedId = null,
        int approvedBuyQty = 0,
        bool useIndependentZone = false,
        bool preferBrewingCrops = false)
    {
        _mode = mode;
        _targetPlantCount = Math.Clamp(plantCount, 1, 80);
        _preferredSeedName = string.IsNullOrWhiteSpace(seedName) ? null : seedName.Trim();
        _sellHarvest = sellHarvest;
        _useIndependentZone = useIndependentZone;
        _preferBrewingCrops = preferBrewingCrops;
        _approvedSeedBuy = approvedSeedBuy;
        _approvedSeedId = approvedSeedId;
        _approvedBuyQty = approvedBuyQty;

        if (_approvedSeedBuy && !string.IsNullOrEmpty(_approvedSeedId) && _approvedBuyQty > 0)
            _phase = Phase.BuySeedsAtPierre;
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

        if (ctx.Player.IsActionBusy)
            return TaskTickResult.Running();

        switch (_phase)
        {
            case Phase.TravelToFarm:
                return TickTravelToFarm(ctx);

            case Phase.Harvesting:
                return TickHarvesting(ctx);

            case Phase.ClearIndependentPlot:
                return TickClearIndependentPlot(ctx);

            case Phase.CheckSeedsAndPlanBuy:
                return TickCheckSeedsAndPlanBuy(ctx);

            case Phase.BuySeedsAtPierre:
                return TickBuySeedsAtPierre(ctx);

            case Phase.HandlePierreShop:
                return TickHandlePierreShop(ctx);

            case Phase.Planting:
                return TickPlanting(ctx);

            case Phase.RefillWateringCan:
                return TickRefillWateringCan(ctx);

            case Phase.Watering:
                return TickWatering(ctx);

            case Phase.StoreHarvestInCropChest:
                return TickStoreHarvestInCropChest(ctx);

            case Phase.ShipHarvest:
                return TickShipHarvest(ctx);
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
                return TaskTickResult.Failed($"回农场种地失败: {nav.Message}");
            return TaskTickResult.Running();
        }

        _travel = null;
        _currentTile = null;
        _pathStarted = false;
        _skippedTiles.Clear();

        if (_useIndependentZone && Game1.currentLocation is Farm currentFarm)
        {
            bool hadZoneBefore = ctx.Memory.GetIndependentZone() != null;
            _zone = IndependentZoneHelper.EnsureIndependentZone(currentFarm, ctx.Memory, ctx.Monitor);
            if (_zone != null && !hadZoneBefore)
                ctx.Notify($"已在远离主屋的空地划定我的独立赚钱作业区：{_zone.FormatSummary()}", false);
        }

        _phase = _mode switch
        {
            FarmMode.Harvest => Phase.Harvesting,
            FarmMode.Water => Phase.Watering,
            FarmMode.Plant => (_useIndependentZone && !_doneZoneClear) ? Phase.ClearIndependentPlot : Phase.CheckSeedsAndPlanBuy,
            _ => !_doneHarvest
                ? Phase.Harvesting
                : (_useIndependentZone && !_doneZoneClear
                    ? Phase.ClearIndependentPlot
                    : (!_donePlant ? Phase.CheckSeedsAndPlanBuy : Phase.Watering))
        };

        return TaskTickResult.Running();
    }

    /// <summary>
    /// Clears natural debris (weeds, rocks, twigs, wild trees, dead crops) inside the AI's dedicated independent crop sub-zone
    /// before hoeing & planting so the reclaimed field stays neat and spacious!
    /// </summary>
    private TaskTickResult TickClearIndependentPlot(BotContext ctx)
    {
        Farm? farm = Game1.getFarm();
        if (farm == null || Game1.currentLocation != farm)
        {
            _phase = Phase.TravelToFarm;
            return TaskTickResult.Running();
        }

        _zone ??= IndependentZoneHelper.EnsureIndependentZone(farm, ctx.Memory, ctx.Monitor);
        if (_zone == null || Game1.player.Stamina <= 18f)
        {
            _doneZoneClear = true;
            _currentTile = null;
            _pathStarted = false;
            _skippedTiles.Clear();
            _phase = Phase.CheckSeedsAndPlanBuy;
            return TaskTickResult.Running();
        }

        if (!_currentTile.HasValue || _pendingClearToolSlot < 0)
        {
            if (IndependentZoneHelper.FindNextDebrisInSubZone(
                    farm, _zone.CropMinX, _zone.CropMinY, _zone.CropMaxX, _zone.CropMaxY,
                    Game1.player.TilePoint, _skippedTiles, out Point debrisTile, out int slot))
            {
                _currentTile = debrisTile;
                _pendingClearToolSlot = slot;
                _pathStarted = false;
            }
            else
            {
                _doneZoneClear = true;
                _currentTile = null;
                _pendingClearToolSlot = -1;
                _pathStarted = false;
                _skippedTiles.Clear();
                _phase = Phase.CheckSeedsAndPlanBuy;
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
                    _pendingClearToolSlot = -1;
                    _pathStarted = false;
                    return TaskTickResult.Running();
                }
            }

            if (ctx.Pathfinder.TickFollow(ctx.Player) == PathFollowStatus.StuckOrUnreachable)
            {
                _skippedTiles.Add(tile);
                _currentTile = null;
                _pendingClearToolSlot = -1;
                _pathStarted = false;
            }
            return TaskTickResult.Running();
        }

        ctx.Pathfinder.Clear(ctx.Player);
        ctx.Player.SelectToolSlot(_pendingClearToolSlot);
        ctx.Player.UseToolTowards(tile);
        _clearedCount++;
        _cooldownTicks = 14;

        // Re-check next tick in case a tree/stone needs multiple swings
        if (!farm.objects.ContainsKey(new Vector2(tile.X, tile.Y)) &&
            !farm.terrainFeatures.ContainsKey(new Vector2(tile.X, tile.Y)))
        {
            _currentTile = null;
            _pendingClearToolSlot = -1;
            _pathStarted = false;
        }
        return TaskTickResult.Running();
    }

    private TaskTickResult TickHarvesting(BotContext ctx)
    {
        Farm? farm = Game1.getFarm();
        if (farm == null || Game1.currentLocation != farm)
        {
            _phase = Phase.TravelToFarm;
            return TaskTickResult.Running();
        }

        if (!_currentTile.HasValue || !IsReadyCropAt(farm, _currentTile.Value))
        {
            _currentTile = FindNearestReadyCrop(farm, Game1.player.TilePoint);
            _pathStarted = false;
        }

        if (!_currentTile.HasValue)
        {
            _doneHarvest = true;
            if (_mode == FarmMode.Harvest)
                return FinishOrDepositHarvest();

            _phase = (_useIndependentZone && !_doneZoneClear)
                ? Phase.ClearIndependentPlot
                : Phase.CheckSeedsAndPlanBuy;
            return TaskTickResult.Running();
        }

        // Smart stack-aware check: if bag has no empty slot, still harvest when the crop can stack onto an existing stack!
        // If harvesting the same crop failed twice because a new quality tier couldn't fit, detour to Crop Chest immediately.
        Point tile = _currentTile.Value;
        bool canStackThisCrop = CanAcceptReadyCropAt(farm, tile);
        bool blockedByQualityOverflow = !InventoryHelper.HasFreeSlot() && _lastHarvestTile == tile && _sameTileHarvestAttempts >= 2;
        if (!canStackThisCrop || blockedByQualityOverflow)
        {
            _lastHarvestTile = null;
            _sameTileHarvestAttempts = 0;
            if (_sellHarvest)
            {
                _phase = Phase.ShipHarvest;
                return TaskTickResult.Running();
            }

            ctx.Notify("收菜背包满了且该作物/星级无法堆叠，先把成熟作物放进专门的作物箱再继续收", false);
            ctx.Tasks.PushInterrupt(new ChestSkill("Farm", ChestDepositMode.CropsOnly), ctx);
            return TaskTickResult.Running();
        }
        if (!TilePathfinder.IsAdjacent(Game1.player.TilePoint, tile) && Game1.player.TilePoint != tile)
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
        if (farm.terrainFeatures.TryGetValue(new Vector2(tile.X, tile.Y), out TerrainFeature? tf) &&
            tf is HoeDirt dirt && dirt.crop != null)
        {
            if (dirt.crop.GetHarvestMethod() == HarvestMethod.Scythe)
            {
                int scythe = FindScytheSlot();
                if (scythe >= 0)
                {
                    ctx.Player.SelectToolSlot(scythe);
                    ctx.Player.UseToolTowards(tile);
                }
                else
                {
                    _skippedTiles.Add(tile);
                }
            }
            else
            {
                ctx.Player.TryInteractTile(tile);
            }

            _harvestedCount++;
            if (_lastHarvestTile == tile)
                _sameTileHarvestAttempts++;
            else
            {
                _lastHarvestTile = tile;
                _sameTileHarvestAttempts = 1;
            }
            _cooldownTicks = 16;
        }

        _currentTile = null;
        _pathStarted = false;
        return TaskTickResult.Running();
    }

    private static bool CanAcceptReadyCropAt(Farm farm, Point tile)
    {
        if (InventoryHelper.HasFreeSlot())
            return true;

        if (farm.terrainFeatures.TryGetValue(new Vector2(tile.X, tile.Y), out TerrainFeature? tf) &&
            tf is HoeDirt dirt && dirt.crop != null && !string.IsNullOrEmpty(dirt.crop.indexOfHarvest.Value))
        {
            return InventoryHelper.CanAcceptItemId(dirt.crop.indexOfHarvest.Value, requiredQuality: null);
        }

        return false;
    }

    private TaskTickResult TickCheckSeedsAndPlanBuy(BotContext ctx)
    {
        if (Game1.player == null)
            return TaskTickResult.Running();

        // Check if we already have plantable in-season seeds in inventory
        if (FindPlantableSeedSlot(Game1.player, _preferredSeedName) >= 0)
        {
            _skippedTiles.Clear();
            _currentTile = null;
            _pathStarted = false;
            _phase = Phase.Planting;
            return TaskTickResult.Running();
        }

        // Winter has no standard Pierre seeds (only Winter Seeds)
        if (string.Equals(Game1.currentSeason, "winter", StringComparison.OrdinalIgnoreCase))
        {
            _donePlant = true;
            if (_mode == FarmMode.Plant)
                return TaskTickResult.Completed("当前是冬季，杂货店无常规当季种子可种");
            _phase = Phase.Watering;
            return TaskTickResult.Running();
        }

        // Pick best profitable seed that has time to mature before season ends!
        int daysLeft = Math.Max(0, 28 - Game1.dayOfMonth);
        SeedChoice? choice = ChooseBestInSeasonSeed(Game1.currentSeason, daysLeft, Game1.player.Money, _preferredSeedName, _preferBrewingCrops);
        if (choice == null)
        {
            _donePlant = true;
            if (_mode == FarmMode.Plant)
                return TaskTickResult.Completed($"距换季仅剩 {daysLeft} 天或资金不足，暂不适合再买新种子");
            _phase = Phase.Watering;
            return TaskTickResult.Running();
        }

        // In independent zone mode, cap planting quantity to open slots inside our neat crop sub-zone!
        int desiredQty = _targetPlantCount;
        if (_useIndependentZone && Game1.getFarm() is Farm curFarm && _zone != null)
        {
            int openPlotSlots = CountPlantableSlotsInZone(curFarm, _zone);
            if (openPlotSlots <= 0)
            {
                _donePlant = true;
                _phase = Phase.Watering;
                return TaskTickResult.Running();
            }
            desiredQty = Math.Min(desiredQty, openPlotSlots);
        }

        // Calculate sensible quantity (at most desiredQty and at most 60% of wallet so we don't bankrupt the team)
        int maxAffordable = Math.Max(1, (int)(Game1.player.Money * 0.6) / choice.UnitPrice);
        if (Game1.player.Money >= choice.UnitPrice && maxAffordable < 1)
            maxAffordable = 1;
        int qty = Math.Min(desiredQty, Math.Min(maxAffordable, Game1.player.Money / choice.UnitPrice));

        if (qty <= 0)
        {
            _donePlant = true;
            if (_mode == FarmMode.Plant)
                return TaskTickResult.Failed($"背包无当季种子，且余额 {Game1.player.Money}g 不足购买【{choice.NameZh}】");
            _phase = Phase.Watering;
            return TaskTickResult.Running();
        }

        int totalCost = qty * choice.UnitPrice;
        string seedId = choice.SeedItemId;
        int capturedQty = qty;
        FarmMode modeCopy = _mode;
        bool sellCopy = _sellHarvest;
        bool indepCopy = _useIndependentZone;
        bool brewCopy = _preferBrewingCrops;

        // Request spending approval or execute directly when RequireSpendingApproval is off!
        string zoneLabel = indepCopy ? "独立种植区" : "农场";
        bool autoGo = ctx.Spending.RequestApproval(
            purpose: $"去皮埃尔杂货店购买 {capturedQty} 粒【{choice.NameZh}】({choice.ReasonZh})回{zoneLabel}种植（生长{choice.GrowDays}天，距换季剩{daysLeft}天）",
            costGold: totalCost,
            resourceStatus: "背包目前无当季种子",
            createApprovedTask: () => new FarmSkill(
                mode: modeCopy,
                plantCount: capturedQty,
                seedName: null,
                sellHarvest: sellCopy,
                approvedSeedBuy: true,
                approvedSeedId: seedId,
                approvedBuyQty: capturedQty,
                useIndependentZone: indepCopy,
                preferBrewingCrops: brewCopy),
            ctx: ctx);

        _donePlant = true;
        if (autoGo)
            return TaskTickResult.Completed($"正在直接去皮埃尔店买 {capturedQty} 粒【{choice.NameZh}】回{zoneLabel}种地");

        if (_mode == FarmMode.Plant)
            return TaskTickResult.Completed($"已请示是否购买 {capturedQty} 粒【{choice.NameZh}】（{totalCost}g），等待回复 {ctx.Config.TriggerPrefix} 同意");

        // In All mode, still go water any existing dry crops while waiting for player's approval!
        _phase = Phase.Watering;
        return TaskTickResult.Running();
    }

    private TaskTickResult TickBuySeedsAtPierre(BotContext ctx)
    {
        // Pierre's SeedShop: 9:00-17:00, closed Wednesdays before CC complete
        if (Game1.timeOfDay < 900 || Game1.timeOfDay >= 1700)
            return TaskTickResult.Failed($"现在是 {Game1.timeOfDay}，皮埃尔杂货店 9:00-17:00 营业，开门后再买种子");

        if (!Game1.MasterPlayer.hasCompletedCommunityCenter() && Game1.dayOfMonth % 7 == 3)
            return TaskTickResult.Failed("今天周三，皮埃尔杂货店歇业，明天再去买种子");

        if (!string.Equals(Game1.currentLocation.NameOrUniqueName, "SeedShop", StringComparison.OrdinalIgnoreCase))
        {
            _travel ??= new TravelToLocationTask("SeedShop");
            TaskTickResult nav = _travel.Tick(ctx);
            if (nav.State == TaskTickState.Failed)
                return TaskTickResult.Failed($"前往皮埃尔杂货店失败: {nav.Message}");
            return TaskTickResult.Running();
        }

        _travel = null;
        Point counter = ShopHelper.FindCounterTile(Game1.currentLocation, "seedshop");

        if (!TilePathfinder.IsAdjacent(Game1.player.TilePoint, counter))
        {
            if (!_pathStarted || _currentTile != counter)
            {
                _currentTile = counter;
                _pathStarted = true;
                if (!ctx.Pathfinder.StartPath(Game1.currentLocation, counter, adjacentOnly: true))
                    return TaskTickResult.Failed("皮埃尔杂货店内无法走到柜台前");
            }

            if (ctx.Pathfinder.TickFollow(ctx.Player) == PathFollowStatus.StuckOrUnreachable)
                return TaskTickResult.Failed("前往皮埃尔柜台受阻");
            return TaskTickResult.Running();
        }

        ctx.Pathfinder.Clear(ctx.Player);
        ShopHelper.TryInteractShopCounter(ctx.Player, Game1.currentLocation, counter);
        _waitTicks = 0;
        _cooldownTicks = 20;
        _phase = Phase.HandlePierreShop;
        return TaskTickResult.Running();
    }

    private TaskTickResult TickHandlePierreShop(BotContext ctx)
    {
        _waitTicks++;

        if (Game1.activeClickableMenu is ShopMenu shop)
        {
            int targetIdx = -1;
            for (int i = 0; i < shop.forSale.Count; i++)
            {
                if (shop.forSale[i] is Item it &&
                    string.Equals(it.ItemId, _approvedSeedId, StringComparison.OrdinalIgnoreCase))
                {
                    targetIdx = i;
                    break;
                }
            }

            if (targetIdx >= 0)
            {
                int bought = ShopHelper.PurchaseFromShopMenu(shop, targetIdx, _approvedBuyQty);
                shop.exitThisMenu(playSound: false);

                if (bought > 0)
                {
                    ctx.Notify($"已在皮埃尔杂货店买到 {bought} 粒种子，回农场(Farm)种下并浇水！", false);
                    _doneHarvest = true;
                    _phase = Phase.TravelToFarm;
                    return TaskTickResult.Running();
                }
            }

            shop.exitThisMenu(playSound: false);
            return TaskTickResult.Failed("皮埃尔杂货店暂未找到该种子或余额/背包空间不足");
        }

        if (_waitTicks > 180)
            return TaskTickResult.Failed("皮埃尔目前不在柜台前，暂时买不到种子");

        return TaskTickResult.Running();
    }

    private TaskTickResult TickPlanting(BotContext ctx)
    {
        Farm? farm = Game1.getFarm();
        if (farm == null || Game1.currentLocation != farm)
        {
            _phase = Phase.TravelToFarm;
            return TaskTickResult.Running();
        }

        int seedSlot = FindPlantableSeedSlot(Game1.player, _preferredSeedName);
        if (seedSlot < 0 || _plantedCount >= _targetPlantCount)
        {
            _donePlant = true;
            _currentTile = null;
            _pathStarted = false;
            _skippedTiles.Clear();
            _phase = Phase.Watering;
            return TaskTickResult.Running();
        }

        if (!_currentTile.HasValue)
        {
            // Prefer existing empty HoeDirt first; otherwise find a diggable dirt tile near the player's home/farmhouse
            Point? emptyDirt = FindNearestEmptyHoeDirt(farm, Game1.player.TilePoint);
            if (emptyDirt.HasValue)
            {
                _currentTile = emptyDirt.Value;
                _pathStarted = false;
            }
            else
            {
                Point? digTile = FindNearestDiggableTile(farm, Game1.player.TilePoint);
                if (digTile.HasValue)
                {
                    _currentTile = digTile.Value;
                    _pathStarted = false;
                }
                else
                {
                    _donePlant = true;
                    _phase = Phase.Watering;
                    return TaskTickResult.Running();
                }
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
        Vector2 v = new(tile.X, tile.Y);

        // If tile isn't hoed yet -> use Hoe first!
        if (!farm.terrainFeatures.TryGetValue(v, out TerrainFeature? tf) || tf is not HoeDirt dirt)
        {
            int hoeSlot = FindToolSlot<Hoe>();
            if (hoeSlot < 0)
            {
                if (!_triedRetrieveHoe && ctx.Memory.HasRecordedStoredTool("hoe"))
                {
                    _triedRetrieveHoe = true;
                    ctx.Tasks.PushInterrupt(new AcquireToolSkill("hoe"), ctx);
                    return TaskTickResult.Running();
                }
                return TaskTickResult.Failed("背包没有我的锄头，无法开垦耕地");
            }

            ctx.Player.SelectToolSlot(hoeSlot);
            ctx.Player.UseToolTowards(tile);
            _cooldownTicks = 18;
            return TaskTickResult.Running();
        }

        // Plant seed natively on HoeDirt + consume 1 seed legally!
        ctx.Player.SelectToolSlot(seedSlot);
        Item? activeSeed = Game1.player.ActiveItem;
        if (activeSeed != null && dirt.canPlantThisSeedHere(activeSeed.ItemId, isFertilizer: false))
        {
            ctx.Player.FaceTile(tile);
            if (dirt.plant(activeSeed.ItemId, Game1.player, isFertilizer: false))
            {
                Game1.player.reduceActiveItemByOne();
                _plantedCount++;
                _cooldownTicks = 12;
            }
            else
            {
                _skippedTiles.Add(tile);
            }
        }
        else
        {
            _skippedTiles.Add(tile);
        }

        _currentTile = null;
        _pathStarted = false;
        return TaskTickResult.Running();
    }

    private TaskTickResult TickWatering(BotContext ctx)
    {
        Farm? farm = Game1.getFarm();
        if (farm == null || Game1.currentLocation != farm)
        {
            _phase = Phase.TravelToFarm;
            return TaskTickResult.Running();
        }

        // Skip watering on rainy days to save stamina!
        if (Game1.isRaining)
            return FinishOrDepositHarvest();

        int canSlot = FindToolSlot<WateringCan>();
        if (canSlot < 0)
        {
            if (!_triedRetrieveCan && ctx.Memory.HasRecordedStoredTool("wateringcan"))
            {
                _triedRetrieveCan = true;
                ctx.Tasks.PushInterrupt(new AcquireToolSkill("wateringcan"), ctx);
                return TaskTickResult.Running();
            }

            return _mode == FarmMode.Water
                ? TaskTickResult.Failed("背包里没有我的洒水壶，无法浇水")
                : FinishOrDepositHarvest();
        }

        WateringCan can = (WateringCan)Game1.player.Items[canSlot]!;
        if (can.WaterLeft <= 1)
        {
            _currentTile = null;
            _pathStarted = false;
            _phase = Phase.RefillWateringCan;
            return TaskTickResult.Running();
        }

        if (!_currentTile.HasValue || !NeedsWaterAt(farm, _currentTile.Value))
        {
            _currentTile = FindNearestDryCrop(farm, Game1.player.TilePoint);
            _pathStarted = false;
        }

        if (!_currentTile.HasValue)
        {
            return FinishOrDepositHarvest();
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
        ctx.Player.SelectToolSlot(canSlot);
        // Cute multiplayer Emoji while watering crops (on start and every 5 watered tiles)!
        if (_wateredCount == 0 || _wateredCount % 5 == 0)
        {
            string emote = WateringEmotes[_waterEmoteCounter++ % WateringEmotes.Length];
            ctx.Player.TrySendEmote(emote, minCooldownSeconds: 4.5);
        }
        int chargeLevel = ChooseOptimalWaterChargeLevel(farm, Game1.player.TilePoint, tile, can);
        ctx.Player.UseToolTowards(tile, desiredChargeLevel: chargeLevel);
        _wateredCount += chargeLevel > 0 ? Math.Min(3, chargeLevel + 1) : 1;
        _cooldownTicks = chargeLevel > 0 ? 14 : 18;
        _currentTile = null;
        _pathStarted = false;
        return TaskTickResult.Running();
    }

    /// <summary>
    /// Uses upgraded Copper/Steel/Gold/Iridium WateringCan charge power smartly when multiple dry crops
    /// line up ahead, and cleanly uses level 0 (instant single-tile release) when only 1 tile needs water!
    /// </summary>
    private static int ChooseOptimalWaterChargeLevel(Farm farm, Point myTile, Point firstTile, WateringCan can)
    {
        if (can.UpgradeLevel <= 0 || can.WaterLeft <= 2)
            return 0;

        int dx = Math.Sign(firstTile.X - myTile.X);
        int dy = Math.Sign(firstTile.Y - myTile.Y);
        if (dx == 0 && dy == 0)
            return 0;

        int dryLine3 = 0;
        for (int step = 0; step < 3; step++)
        {
            if (NeedsWaterAt(farm, new Point(firstTile.X + dx * step, firstTile.Y + dy * step)))
                dryLine3++;
        }

        if (can.UpgradeLevel >= 3 && can.WaterLeft >= 9)
        {
            Point mid = new(firstTile.X + dx, firstTile.Y + dy);
            int dry3x3 = 0;
            for (int ox = -1; ox <= 1; ox++)
            {
                for (int oy = -1; oy <= 1; oy++)
                {
                    if (NeedsWaterAt(farm, new Point(mid.X + ox, mid.Y + oy)))
                        dry3x3++;
                }
            }
            if (dry3x3 >= 5)
                return 3;
        }

        if (can.UpgradeLevel >= 2 && can.WaterLeft >= 5)
        {
            int dryLine5 = dryLine3;
            for (int step = 3; step < 5; step++)
            {
                if (NeedsWaterAt(farm, new Point(firstTile.X + dx * step, firstTile.Y + dy * step)))
                    dryLine5++;
            }
            if (dryLine5 >= 4)
                return 2;
        }

        if (dryLine3 >= 2 && can.WaterLeft >= 3)
            return 1;

        return 0;
    }

    private TaskTickResult TickRefillWateringCan(BotContext ctx)
    {
        Farm? farm = Game1.getFarm();
        if (farm == null || Game1.currentLocation != farm)
        {
            _phase = Phase.TravelToFarm;
            return TaskTickResult.Running();
        }

        int canSlot = FindToolSlot<WateringCan>();
        if (canSlot < 0)
            return TaskTickResult.Failed("背包里没有洒水壶");

        WateringCan can = (WateringCan)Game1.player.Items[canSlot]!;
        if (can.WaterLeft >= can.waterCanMax / 2)
        {
            _currentTile = null;
            _pathStarted = false;
            _phase = Phase.Watering;
            return TaskTickResult.Running();
        }

        if (!_currentTile.HasValue)
        {
            Point? waterTile = FindNearestRefillTile(farm, Game1.player.TilePoint);
            if (!waterTile.HasValue)
                return TaskTickResult.Failed("农场未找到可装水的池塘或水井");

            _currentTile = waterTile.Value;
            _pathStarted = false;
        }

        Point target = _currentTile.Value;
        if (!TilePathfinder.IsAdjacent(Game1.player.TilePoint, target))
        {
            if (!_pathStarted || !ctx.Pathfinder.IsActive)
            {
                _pathStarted = true;
                if (!ctx.Pathfinder.StartPath(farm, target, adjacentOnly: true))
                    return TaskTickResult.Failed("无法走到农场水池旁装水");
            }

            if (ctx.Pathfinder.TickFollow(ctx.Player) == PathFollowStatus.StuckOrUnreachable)
                return TaskTickResult.Failed("前往水池装水受阻");
            return TaskTickResult.Running();
        }

        ctx.Pathfinder.Clear(ctx.Player);
        ctx.Player.SelectToolSlot(canSlot);
        ctx.Player.UseToolTowards(target);
        _cooldownTicks = 24;
        return TaskTickResult.Running();
    }

    private TaskTickResult TickStoreHarvestInCropChest(BotContext ctx)
    {
        _cropChestSubtask ??= new ChestSkill("Farm", ChestDepositMode.CropsOnly);
        TaskTickResult res = _cropChestSubtask.Tick(ctx);
        if (res.State == TaskTickState.Running)
            return TaskTickResult.Running();

        _cropChestSubtask = null;
        if (res.State == TaskTickState.Failed)
            ctx.Notify($"作物已收割，但放作物箱未完成：{res.Message}", false);

        return BuildFinalSummary();
    }

    private TaskTickResult FinishOrDepositHarvest()
    {
        bool hasCropsInBag = Game1.player != null && Game1.player.Items.Any(i => i != null && ChestSkill.IsCropItem(i));
        if (_harvestedCount > 0 || hasCropsInBag)
        {
            return _sellHarvest
                ? GoPhase(Phase.ShipHarvest)
                : GoPhase(Phase.StoreHarvestInCropChest);
        }

        return BuildFinalSummary();
    }

    private TaskTickResult TickShipHarvest(BotContext ctx)
    {
        Farm? farm = Game1.getFarm();
        ShippingBin? bin = farm?.buildings.OfType<ShippingBin>().FirstOrDefault();
        if (farm == null || bin == null || Game1.currentLocation != farm)
            return BuildFinalSummary();

        Point binTile = new(bin.tileX.Value, bin.tileY.Value + bin.tilesHigh.Value - 1);
        if (!TilePathfinder.IsAdjacent(Game1.player.TilePoint, binTile))
        {
            if (!_pathStarted || _currentTile != binTile)
            {
                _currentTile = binTile;
                _pathStarted = true;
                if (!ctx.Pathfinder.StartPath(farm, binTile, adjacentOnly: true))
                    return BuildFinalSummary();
            }

            if (ctx.Pathfinder.TickFollow(ctx.Player) == PathFollowStatus.StuckOrUnreachable)
                return BuildFinalSummary();
            return TaskTickResult.Running();
        }

        ctx.Pathfinder.Clear(ctx.Player);
        ctx.Player.FaceTile(binTile);

        var shippingBin = farm.getShippingBin(Game1.player);
        int shippedGold = 0;
        var toShip = new List<Item>();

        for (int i = 0; i < Game1.player.Items.Count; i++)
        {
            Item? it = Game1.player.Items[i];
            if (it is SObject o && o.canBeShipped() &&
                o.Category is SObject.VegetableCategory or SObject.FruitsCategory or SObject.flowersCategory)
            {
                toShip.Add(o);
            }
        }

        foreach (Item it in toShip)
        {
            int val = it.sellToStorePrice() * it.Stack;
            Game1.player.removeItemFromInventory(it);
            shippingBin.Add(it);
            bin.showShipment(it, playThrowSound: false);
            farm.lastItemShipped = it;
            shippedGold += val;
        }

        if (shippedGold > 0)
            ctx.Notify($"已将收获的作物投入出货箱（预计入账 {shippedGold:N0}g）", false);

        return BuildFinalSummary();
    }

    private TaskTickResult GoPhase(Phase next)
    {
        _phase = next;
        _currentTile = null;
        _pathStarted = false;
        return TaskTickResult.Running();
    }

    private TaskTickResult BuildFinalSummary()
    {
        var parts = new List<string>();
        if (_clearedCount > 0) parts.Add($"开荒清杂 {_clearedCount} 次");
        if (_harvestedCount > 0) parts.Add($"收菜 {_harvestedCount} 格");
        if (_plantedCount > 0) parts.Add($"播种 {_plantedCount} 格");
        if (_wateredCount > 0) parts.Add($"浇水 {_wateredCount} 格");

        string area = _useIndependentZone && _zone != null
            ? $"独立种植区({_zone.CropMinX},{_zone.CropMinY})"
            : "农场";
        string msg = parts.Count > 0
            ? $"{area}干活完成：{string.Join("，", parts)}"
            : (Game1.isRaining ? $"今日下雨不用浇水，{area}暂无待处理作物" : $"{area}目前没有待收割或待浇水的作物");

        return TaskTickResult.Completed(msg);
    }

    private Point? FindNearestReadyCrop(Farm farm, Point origin)
    {
        Point? best = null;
        int bestScore = int.MaxValue;
        foreach (var kv in farm.terrainFeatures.Pairs)
        {
            if (kv.Value is HoeDirt dirt && dirt.readyForHarvest())
            {
                Point p = kv.Key.ToPoint();
                if (_skippedTiles.Contains(p)) continue;
                int d = Math.Abs(p.X - origin.X) + Math.Abs(p.Y - origin.Y);
                // When operating in IndependentZone mode, strongly prioritize our own zone's crops first
                int zoneBonus = (_useIndependentZone && _zone != null && _zone.ContainsCropTile(p)) ? -500 : 0;
                int score = d + zoneBonus;
                if (score < bestScore) { bestScore = score; best = p; }
            }
        }
        return best;
    }

    private static bool IsReadyCropAt(Farm farm, Point tile) =>
        farm.terrainFeatures.TryGetValue(new Vector2(tile.X, tile.Y), out var tf) && tf is HoeDirt d && d.readyForHarvest();

    private Point? FindNearestDryCrop(Farm farm, Point origin)
    {
        Point? best = null;
        int bestScore = int.MaxValue;
        foreach (var kv in farm.terrainFeatures.Pairs)
        {
            if (kv.Value is HoeDirt dirt && dirt.crop != null && !dirt.crop.dead.Value && dirt.needsWatering() && !dirt.isWatered())
            {
                Point p = kv.Key.ToPoint();
                if (_skippedTiles.Contains(p)) continue;
                int d = Math.Abs(p.X - origin.X) + Math.Abs(p.Y - origin.Y);
                int zoneBonus = (_useIndependentZone && _zone != null && _zone.ContainsCropTile(p)) ? -500 : 0;
                int score = d + zoneBonus;
                if (score < bestScore) { bestScore = score; best = p; }
            }
        }
        return best;
    }

    private static bool NeedsWaterAt(Farm farm, Point tile) =>
        farm.terrainFeatures.TryGetValue(new Vector2(tile.X, tile.Y), out var tf)
        && tf is HoeDirt d && d.crop != null && !d.crop.dead.Value && d.needsWatering() && !d.isWatered();

    private Point? FindNearestEmptyHoeDirt(Farm farm, Point origin)
    {
        Point? best = null;
        int bestDist = int.MaxValue;
        foreach (var kv in farm.terrainFeatures.Pairs)
        {
            if (kv.Value is HoeDirt dirt && dirt.crop == null)
            {
                Point p = kv.Key.ToPoint();
                if (_useIndependentZone && _zone != null && !_zone.ContainsCropTile(p))
                    continue;
                if (_skippedTiles.Contains(p) || farm.objects.ContainsKey(kv.Key)) continue;
                int d = Math.Abs(p.X - origin.X) + Math.Abs(p.Y - origin.Y);
                if (d < bestDist) { bestDist = d; best = p; }
            }
        }
        return best;
    }

    private static int CountPlantableSlotsInZone(Farm farm, FarmZoneArea zone)
    {
        int count = 0;
        for (int x = zone.CropMinX; x <= zone.CropMaxX; x++)
        {
            for (int y = zone.CropMinY; y <= zone.CropMaxY; y++)
            {
                Vector2 v = new(x, y);
                if (farm.objects.ContainsKey(v))
                    continue;
                if (farm.terrainFeatures.TryGetValue(v, out TerrainFeature? tf))
                {
                    if (tf is HoeDirt dirt && dirt.crop == null)
                        count++;
                    continue;
                }
                if (farm.doesTileHaveProperty(x, y, "Diggable", "Back") != null &&
                    TilePathfinder.IsTileWalkable(farm, new Point(x, y), null))
                {
                    count++;
                }
            }
        }
        return count;
    }

    private Point? FindNearestDiggableTile(Farm farm, Point origin)
    {
        // Independent Zone mode: strictly hoe neatly inside our dedicated Crop Sub-Zone!
        if (_useIndependentZone && _zone != null)
        {
            Point? zoneBest = null;
            int zoneBestDist = int.MaxValue;
            for (int x = _zone.CropMinX; x <= _zone.CropMaxX; x++)
            {
                for (int y = _zone.CropMinY; y <= _zone.CropMaxY; y++)
                {
                    Point p = new(x, y);
                    if (_skippedTiles.Contains(p))
                        continue;

                    Vector2 v = new(x, y);
                    if (farm.objects.ContainsKey(v) || farm.terrainFeatures.ContainsKey(v))
                        continue;
                    if (farm.doesTileHaveProperty(x, y, "Diggable", "Back") == null)
                        continue;
                    if (!TilePathfinder.IsTileWalkable(farm, p, null))
                        continue;

                    int d = Math.Abs(x - origin.X) + Math.Abs(y - origin.Y);
                    if (d < zoneBestDist) { zoneBestDist = d; zoneBest = p; }
                }
            }
            return zoneBest;
        }

        Point anchor = origin;
        // Prefer planting near the player's own cabin/farmhouse front yard
        Point mailbox = Game1.player.getMailboxPosition();
        if (mailbox != Point.Zero)
            anchor = new Point(mailbox.X, mailbox.Y + 4);

        Point? best = null;
        int bestDist = int.MaxValue;
        var (w, h) = TilePathfinder.GetMapSize(farm);

        for (int dx = -12; dx <= 12; dx++)
        {
            for (int dy = -8; dy <= 12; dy++)
            {
                int x = anchor.X + dx;
                int y = anchor.Y + dy;
                if (x < 2 || y < 2 || x >= w - 2 || y >= h - 2)
                    continue;

                Point p = new(x, y);
                if (_skippedTiles.Contains(p))
                    continue;

                Vector2 v = new(x, y);
                if (farm.objects.ContainsKey(v) || farm.terrainFeatures.ContainsKey(v))
                    continue;

                if (farm.doesTileHaveProperty(x, y, "Diggable", "Back") == null)
                    continue;

                if (!TilePathfinder.IsTileWalkable(farm, p, null))
                    continue;

                int d = Math.Abs(x - origin.X) + Math.Abs(y - origin.Y);
                if (d < bestDist) { bestDist = d; best = p; }
            }
        }
        return best;
    }

    private static Point? FindNearestRefillTile(Farm farm, Point origin)
    {
        Point? best = null;
        int bestDist = int.MaxValue;
        var (w, h) = TilePathfinder.GetMapSize(farm);

        for (int x = 1; x < w - 1; x++)
        {
            for (int y = 1; y < h - 1; y++)
            {
                if (!farm.CanRefillWateringCanOnTile(x, y))
                    continue;

                Point p = new(x, y);
                // Ensure at least one cardinal neighbor is walkable
                Point[] dirs = { new(0, -1), new(1, 0), new(0, 1), new(-1, 0) };
                if (!dirs.Any(d => TilePathfinder.IsTileWalkable(farm, new Point(x + d.X, y + d.Y), null)))
                    continue;

                int dist = Math.Abs(x - origin.X) + Math.Abs(y - origin.Y);
                if (dist < bestDist) { bestDist = dist; best = p; }
            }
        }
        return best;
    }

    private static int FindPlantableSeedSlot(Farmer p, string? preferredName)
    {
        int fallbackSlot = -1;
        for (int i = 0; i < p.Items.Count; i++)
        {
            if (p.Items[i] is not SObject obj || obj.Category != SObject.SeedsCategory)
                continue;

            if (!Crop.TryGetData(obj.ItemId, out CropData? data) || data == null)
                continue;

            if (data.Seasons != null && data.Seasons.Count > 0 && !data.Seasons.Contains(Game1.season))
                continue;

            if (!string.IsNullOrWhiteSpace(preferredName) &&
                (obj.DisplayName.Contains(preferredName, StringComparison.OrdinalIgnoreCase) ||
                 obj.Name.Contains(preferredName, StringComparison.OrdinalIgnoreCase)))
            {
                return i;
            }

            if (fallbackSlot < 0)
                fallbackSlot = i;
        }
        return fallbackSlot;
    }

    private static SeedChoice? ChooseBestInSeasonSeed(string season, int daysLeft, int money, string? preferredName, bool preferBrewingCrops = false)
    {
        SeedChoice[] catalog = season.ToLowerInvariant() switch
        {
            "spring" => preferBrewingCrops
                ? new[]
                {
                    new SeedChoice("474", "花椰菜种子", 80, 12, "春季高价腌菜/果蔬"),
                    new SeedChoice("475", "土豆种子", 50, 6, "多产高现金流"),
                    new SeedChoice("477", "羽衣甘蓝种子", 70, 6, "高经验高单价"),
                    new SeedChoice("472", "防风草种子", 20, 4, "换季前4天速收")
                }
                : new[]
                {
                    new SeedChoice("475", "土豆种子", 50, 6, "春季高日均收益+概率多产"),
                    new SeedChoice("474", "花椰菜种子", 80, 12, "春季高单价作物"),
                    new SeedChoice("477", "羽衣甘蓝种子", 70, 6, "成长快且升级快"),
                    new SeedChoice("472", "防风草种子", 20, 4, "换季前4天速收")
                },
            "summer" => preferBrewingCrops
                ? new[]
                {
                    new SeedChoice("479", "甜瓜种子", 80, 12, "酿果酒750g暴利"),
                    new SeedChoice("302", "啤酒花种子", 60, 11, "每天结果酿淡啤酒300g"),
                    new SeedChoice("481", "蓝莓种子", 80, 13, "多茬每茬3颗暴利"),
                    new SeedChoice("482", "辣椒种子", 40, 5, "多茬产果易酿酒"),
                    new SeedChoice("483", "小麦种子", 10, 4, "4天速收酿啤酒200g")
                }
                : new[]
                {
                    new SeedChoice("481", "蓝莓种子", 80, 13, "夏季多茬每茬3颗暴利王"),
                    new SeedChoice("479", "甜瓜种子", 80, 12, "高单价夏季水果"),
                    new SeedChoice("484", "萝卜种子", 40, 6, "6天高周转"),
                    new SeedChoice("482", "辣椒种子", 40, 5, "5天结果后续多茬"),
                    new SeedChoice("483", "小麦种子", 10, 4, "换季前4天速收")
                },
            "fall" => preferBrewingCrops
                ? new[]
                {
                    new SeedChoice("490", "南瓜种子", 100, 13, "高单价腌菜/果汁暴利"),
                    new SeedChoice("493", "蔓越莓种子", 240, 7, "多茬每茬2颗酿酒/烘干"),
                    new SeedChoice("299", "苋菜种子", 70, 7, "7天中高价"),
                    new SeedChoice("488", "茄子种子", 20, 5, "低成本多茬"),
                    new SeedChoice("491", "小白菜种子", 50, 4, "换季前4天速收")
                }
                : new[]
                {
                    new SeedChoice("493", "蔓越莓种子", 240, 7, "秋季多茬每茬2颗印钞王"),
                    new SeedChoice("490", "南瓜种子", 100, 13, "秋季高单价大作物"),
                    new SeedChoice("299", "苋菜种子", 70, 7, "7天高性价比"),
                    new SeedChoice("488", "茄子种子", 20, 5, "低成本多茬"),
                    new SeedChoice("491", "小白菜种子", 50, 4, "换季前4天速收")
                },
            _ => Array.Empty<SeedChoice>()
        };

        var viable = catalog.Where(s => s.GrowDays <= daysLeft && s.UnitPrice <= money).ToList();
        if (viable.Count == 0)
            return null;

        if (!string.IsNullOrWhiteSpace(preferredName))
        {
            var matched = viable.FirstOrDefault(s => s.NameZh.Contains(preferredName, StringComparison.OrdinalIgnoreCase));
            if (matched != null)
                return matched;
        }

        // For multi-harvest crops (Blueberry/Cranberry/Hops), avoid planting if too few days left to get at least 2 harvests
        foreach (var s in viable)
        {
            bool isMulti = s.SeedItemId is "481" or "493" or "302";
            if (isMulti && daysLeft < s.GrowDays + 4 && viable.Any(alt => alt.SeedItemId != s.SeedItemId && alt.GrowDays <= daysLeft))
                continue;
            return s;
        }

        return viable[0];
    }

    private static int FindToolSlot<TTool>() where TTool : Tool => InventoryHelper.FindBestToolSlot<TTool>();

    private static int FindScytheSlot() => InventoryHelper.FindBestScytheSlot();
}
