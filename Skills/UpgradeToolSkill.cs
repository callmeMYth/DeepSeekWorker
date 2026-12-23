using DeepSeekWorker.Core;
using DeepSeekWorker.Movement;
using Microsoft.Xna.Framework;
using StardewModdingAPI;
using StardewValley;
using StardewValley.Buildings;
using StardewValley.Menus;
using StardewValley.Objects;
using StardewValley.Tools;
using SObject = StardewValley.Object;

namespace DeepSeekWorker.Skills;

/// <summary>
/// Industrial-grade autonomous tool-upgrade planner & executor with multi-step human guidance:
/// 1. Collects ready upgraded tools at Clint's for FREE.
/// 2. Retrieves own target tool from PersonalToolChest if stored there.
/// 3. Checks Farm resource chests FIRST (via native NetMutex) for existing metal bars, ores, and coal
///    so it never wastes time re-mining materials you already stockpiled!
/// 4. Mines missing ore/coal when mine access & depth allow; if blocked (Days 1-4 landslide, floor not unlocked,
///    or Skull Cavern Iridium needed), gives clear multi-step instructions for human assistance!
/// 5. Auto-crafts & places a Furnace beside Cabin if Furnace recipe is unlocked & materials exist;
///    otherwise uses all Farm/Cabin furnaces in parallel or gives clear multi-step instructions!
/// 6. Earns missing gold via EarnMoneySkill, then ALWAYS asks player approval via SpendingGuard before paying Clint.
/// </summary>
public sealed class UpgradeToolSkill : IBotTask
{
    private enum Phase
    {
        EvaluatePlan,
        FetchMaterialsFromChests,
        CraftAndPlaceFurnace,
        SmeltOnFarm,
        TravelToBlacksmith,
        InteractClintCounter,
        HandleClintMenus
    }

    private sealed record UpgradeSpec(
        Tool ToolInstance,
        string ToolTypeKey,
        string ToolNameZh,
        int NextLevel,
        string TierNameZh,
        int CostGold,
        string BarItemId,
        string BarNameZh,
        string OreItemId,
        string OreQueryKey,
        string OreNameZh,
        int MinMineFloorRequired,
        int RecommendedMineFloor);

    private readonly string _requestedTool;
    private readonly bool _approvedToSpend;
    private readonly HashSet<Point> _visitedChests = new();

    private Phase _phase = Phase.EvaluatePlan;
    private UpgradeSpec? _spec;
    private bool _collectingFinishedTool;
    private TravelToLocationTask? _travel;
    private Point _targetTile;
    private bool _pathStarted;
    private bool _waitingMutex;
    private int _mutexWaitTicks;
    private int _cooldownTicks;
    private int _menuWaitTicks;
    private int _smeltWaitTicks;
    private bool _checkedChestsOnce;
    private bool _triedRetrieveTargetTool;
    private bool _triedMineOre;
    private bool _triedMineCoal;
    private bool _triedEarnMoney;

    public string Name => _approvedToSpend ? "ExecuteToolUpgrade" : "PlanToolUpgrade";
    public string Summary => _approvedToSpend
        ? $"去铁匠铺升级工具({_requestedTool}，已获批准)"
        : (_requestedTool == "auto" ? "规划并筹备工具升级" : $"规划并筹备升级{_requestedTool}");

    public UpgradeToolSkill(string targetTool = "auto", bool approvedToSpend = false)
    {
        _requestedTool = string.IsNullOrWhiteSpace(targetTool) ? "auto" : targetTool.Trim().ToLowerInvariant();
        _approvedToSpend = approvedToSpend;
    }

    public TaskTickResult Tick(BotContext ctx)
    {
        if (Game1.player == null || Game1.currentLocation == null || Game1.isWarping || Game1.globalFade || Game1.eventUp)
            return TaskTickResult.Running();

        if (_waitingMutex)
        {
            _mutexWaitTicks++;
            if (_mutexWaitTicks > 120)
            {
                _waitingMutex = false;
                _visitedChests.Add(_targetTile);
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
            case Phase.EvaluatePlan:
                return TickEvaluatePlan(ctx);

            case Phase.FetchMaterialsFromChests:
                return TickFetchMaterialsFromChests(ctx);

            case Phase.CraftAndPlaceFurnace:
                return TickCraftAndPlaceFurnace(ctx);

            case Phase.SmeltOnFarm:
                return TickSmeltOnFarm(ctx);

            case Phase.TravelToBlacksmith:
                return TickTravelToBlacksmith(ctx);

            case Phase.InteractClintCounter:
                return TickInteractClintCounter(ctx);

            case Phase.HandleClintMenus:
                return TickHandleClintMenus(ctx);
        }

        return TaskTickResult.Running();
    }

    public void OnSuspend(BotContext ctx)
    {
        _pathStarted = false;
        _travel?.OnSuspend(ctx);
        ctx.Pathfinder.Clear(ctx.Player);
    }

    private TaskTickResult TickEvaluatePlan(BotContext ctx)
    {
        Farmer p = Game1.player;
        string pfx = ctx.Config.TriggerPrefix;

        // 1. Check if Clint already has our tool!
        if (p.toolBeingUpgraded.Value != null)
        {
            string toolName = p.toolBeingUpgraded.Value.DisplayName;
            if (p.daysLeftForToolUpgrade.Value <= 0)
            {
                if (!IsBlacksmithOpenNow(out string closedReason))
                    return TaskTickResult.Completed($"克林特已打造好【{toolName}】，但{closedReason}。步骤：① 等明天 9:00-16:00 开门；② 发 {pfx} 升级工具 我免费去领回");

                _collectingFinishedTool = true;
                ctx.Notify($"【{toolName}】已经升级好了，我现在去铁匠铺免费领回来！", false);
                _phase = Phase.TravelToBlacksmith;
                return TaskTickResult.Running();
            }

            return TaskTickResult.Completed($"克林特正在升级我的【{toolName}】，还剩 {p.daysLeftForToolUpgrade.Value} 天才能取回");
        }

        // 2. If user asked to upgrade a specific tool stored in our Personal Tool Chest, retrieve it first!
        if (_requestedTool != "auto" && !_triedRetrieveTargetTool)
        {
            string normKey = NormalizeToolKey(_requestedTool);
            if (!AcquireToolSkill.HasDesiredTool(p, normKey) && ctx.Memory.HasRecordedStoredTool(normKey))
            {
                _triedRetrieveTargetTool = true;
                ctx.Notify($"【{FormatToolKeyZh(normKey)}】正存在我的专属工具箱里，我先去取回来准备升级", false);
                ctx.Tasks.PushInterrupt(new AcquireToolSkill(normKey), ctx);
                return TaskTickResult.Running();
            }
        }

        // 3. Select target tool upgrade spec
        _spec = SelectUpgradeSpec(p, _requestedTool);
        if (_spec == null)
        {
            return TaskTickResult.Completed(
                $"当前可自动规划的工具已达标（已解锁矿洞最深层 {MineSkill.GetUnlockedMineDepth()} 层）。如需升更高等级，请先推矿洞层数或把目标金属锭放农场箱子再发 {pfx} 升级 <工具名>");
        }

        // 4. Audit materials in inventory AND check Farm resource chests FIRST!
        int barsHave = CountItemInInventory(p, _spec.BarItemId);
        int barsMissing = Math.Max(0, 5 - barsHave);

        if (barsMissing > 0 && !_checkedChestsOnce)
        {
            _checkedChestsOnce = true;
            if (FarmChestsHaveAnyUsefulMaterial(_spec, ctx))
            {
                ctx.Notify($"准备升级【{_spec.ToolNameZh}】到{_spec.TierNameZh}级，先去农场资源箱看看有没有现成的{_spec.BarNameZh}/{_spec.OreNameZh}/煤炭", false);
                _visitedChests.Clear();
                _pathStarted = false;
                _phase = Phase.FetchMaterialsFromChests;
                return TaskTickResult.Running();
            }
        }

        barsHave = CountItemInInventory(p, _spec.BarItemId);
        barsMissing = Math.Max(0, 5 - barsHave);

        if (barsMissing > 0)
        {
            int oreHave = CountItemInInventory(p, _spec.OreItemId);
            int coalHave = CountItemInInventory(p, "382");
            int oreNeeded = Math.Max(0, barsMissing * 5 - oreHave);
            int coalNeeded = Math.Max(0, barsMissing - coalHave);

            // Check if mining is needed AND feasible
            if (oreNeeded > 0)
            {
                if (!CanMineMaterialNow(p, _spec, pfx, out string manualSteps))
                    return TaskTickResult.Failed(manualSteps);

                if (_triedMineOre)
                {
                    return TaskTickResult.Failed(
                        $"刚才下矿仍差 {oreNeeded} 个{_spec.OreNameZh}（当前已有 {oreHave} 矿 + {barsHave} 锭）。人工介入步骤：" +
                        $"① 把缺失的{_spec.OreNameZh}或{_spec.BarNameZh}放进农场普通资源箱；" +
                        $"② 或帮我补充食物/武器后再发 {pfx} 升级 {_spec.ToolTypeKey}；" +
                        $"③ 也可直接在铁匠铺找克林特购买矿石。");
                }

                _triedMineOre = true;
                ctx.Notify($"计划升级【{_spec.ToolNameZh}】到{_spec.TierNameZh}级：还差 {oreNeeded} 个{_spec.OreNameZh}，我去矿洞({_spec.RecommendedMineFloor}层起)挖！", false);
                ctx.Tasks.PushInterrupt(new MineSkill(_spec.OreQueryKey, _spec.RecommendedMineFloor, oreNeeded), ctx);
                return TaskTickResult.Running();
            }

            if (coalNeeded > 0)
            {
                if (Game1.Date.TotalDays < 4)
                {
                    return TaskTickResult.Failed(
                        $"升{_spec.TierNameZh}级【{_spec.ToolNameZh}】还差 {coalNeeded} 个煤炭，但今天第 {Game1.Date.TotalDays + 1} 天矿洞尚未开通。人工介入步骤：" +
                        $"① 等第 5 天矿洞开通后再发 {pfx} 升级 {_spec.ToolTypeKey}；" +
                        $"② 或把 {coalNeeded} 个煤炭/5 块{_spec.BarNameZh}放进农场资源箱再叫我；" +
                        $"③ 也可在农场放炭窑用木头烧炭。");
                }

                if (_triedMineCoal)
                {
                    return TaskTickResult.Failed(
                        $"下矿仍差 {coalNeeded} 个煤炭。人工介入步骤：" +
                        $"① 把 {coalNeeded} 个煤炭（或 5 块{_spec.BarNameZh}）放进农场普通箱子；" +
                        $"② 或用炭窑烧煤 / 铁匠铺买煤；" +
                        $"③ 备好后发 {pfx} 升级 {_spec.ToolTypeKey} 我立刻继续！");
                }

                _triedMineCoal = true;
                int coalFloor = MineSkill.GetUnlockedMineDepth() >= 40 ? 45 : 1;
                ctx.Notify($"升级【{_spec.ToolNameZh}】矿石已齐，还差 {coalNeeded} 个煤炭，去矿洞({coalFloor}层起)找煤！", false);
                ctx.Tasks.PushInterrupt(new MineSkill("coal", coalFloor, coalNeeded), ctx);
                return TaskTickResult.Running();
            }

            // Ore + Coal ready -> need a Furnace!
            bool hasFurnace = HasAnyFurnace(Game1.getFarm()) || HasAnyFurnace(Utility.getHomeOfFarmer(p));
            if (!hasFurnace)
            {
                // Try crafting a Furnace ourselves if we unlocked the recipe and have 20 copper ore + 25 stone!
                if (p.craftingRecipes.ContainsKey("Furnace"))
                {
                    var furnaceRecipe = new CraftingRecipe("Furnace", isCookingRecipe: false);
                    if (furnaceRecipe.doesFarmerHaveIngredientsInInventory(null))
                    {
                        ctx.Notify("农场还没有熔炉，但我已学会熔炉配方且材料足够，我自己合成一台熔炉放到小屋旁！", false);
                        _phase = Phase.CraftAndPlaceFurnace;
                        return TaskTickResult.Running();
                    }
                }

                return TaskTickResult.Failed(
                    $"升级【{_spec.ToolNameZh}】所需矿石和煤炭已凑齐，但农场没有熔炉（我也暂无法合成）。人工介入步骤：" +
                    $"① 请在农场空地放 1-2 台熔炉（需 20 铜矿+25 石头）；" +
                    $"② 或直接把 5 块{_spec.BarNameZh}放进农场普通资源箱；" +
                    $"③ 弄好后发 {pfx} 升级 {_spec.ToolTypeKey} 我立刻继续！");
            }

            ctx.Notify($"矿石和煤炭齐啦！回农场(Farm)用熔炉烧 {_spec.BarNameZh}（还差 {barsMissing} 块）", false);
            _phase = Phase.SmeltOnFarm;
            _smeltWaitTicks = 0;
            return TaskTickResult.Running();
        }

        // 5. All 5 bars ready! Check gold!
        int currentMoney = p.Money;
        int pendingShipValue = EarnMoneySkill.EstimateCurrentShippingBinValue();
        if (currentMoney < _spec.CostGold)
        {
            if (currentMoney + pendingShipValue >= _spec.CostGold)
            {
                return TaskTickResult.Completed(
                    $"升级【{_spec.ToolNameZh}】到{_spec.TierNameZh}级的 5 块{_spec.BarNameZh}已备齐！出货箱今日已放约 {pendingShipValue:N0}g，今晚睡觉钱到账后明天发 {pfx} 升级 {_spec.ToolTypeKey} 即可！");
            }

            if (_triedEarnMoney)
            {
                return TaskTickResult.Failed(
                    $"升级【{_spec.ToolNameZh}】材料已齐，但还差 {_spec.CostGold - currentMoney:N0}g。人工介入步骤：" +
                    $"① 卖掉农场作物箱里攒的作物凑钱；" +
                    $"② 或发 {pfx} 钓鱼 / {pfx} 巡游采集 让我继续攒钱；" +
                    $"③ 余额够 {_spec.CostGold:N0}g 后发 {pfx} 升级 {_spec.ToolTypeKey}。");
            }

            _triedEarnMoney = true;
            ctx.Notify($"升级【{_spec.ToolNameZh}】到{_spec.TierNameZh}级 5 块{_spec.BarNameZh}已齐，还差 {_spec.CostGold - currentMoney:N0}g，先去钓鱼出货赚钱！", false);
            ctx.Tasks.PushInterrupt(new EarnMoneySkill(_spec.CostGold, $"升级{_spec.ToolNameZh}到{_spec.TierNameZh}级"), ctx);
            return TaskTickResult.Running();
        }

        // 6. Both materials AND money ready -> auto-execute directly (or ask approval if enabled)!
        if (!_approvedToSpend)
        {
            string targetKey = _spec.ToolTypeKey;
            bool autoGo = ctx.Spending.RequestApproval(
                purpose: $"去铁匠铺把【{_spec.ToolNameZh}】升级到{_spec.TierNameZh}级",
                costGold: _spec.CostGold,
                resourceStatus: $"5块{_spec.BarNameZh}已备齐",
                createApprovedTask: () => new UpgradeToolSkill(targetKey, approvedToSpend: true),
                ctx: ctx);

            return TaskTickResult.Completed(autoGo
                ? $"材料资金齐备，直接出发去铁匠铺升级【{_spec.ToolNameZh}】！"
                : $"升级【{_spec.ToolNameZh}】材料和资金全齐啦，等你回复 {pfx} 同意 就去铁匠铺！");
        }

        // 7. Approved to spend -> check Clint opening hours
        if (!IsBlacksmithOpenNow(out string reason))
        {
            return TaskTickResult.Completed(
                $"已收到批准！但{reason}。人工/后续步骤：① 等铁匠铺 9:00-16:00 开门；② 再发 {pfx} 升级 {_spec.ToolTypeKey} 即可直接办理。");
        }

        ctx.Notify($"已获批准！正在前往铁匠铺(Blacksmith)把【{_spec.ToolNameZh}】升级到{_spec.TierNameZh}级（花费 {_spec.CostGold:N0}g）", false);
        _phase = Phase.TravelToBlacksmith;
        return TaskTickResult.Running();
    }

    private TaskTickResult TickFetchMaterialsFromChests(BotContext ctx)
    {
        if (_spec == null)
        {
            _phase = Phase.EvaluatePlan;
            return TaskTickResult.Running();
        }

        if (!string.Equals(Game1.currentLocation.NameOrUniqueName, "Farm", StringComparison.OrdinalIgnoreCase))
        {
            _travel ??= new TravelToLocationTask("Farm");
            TaskTickResult nav = _travel.Tick(ctx);
            if (nav.State == TaskTickState.Failed)
            {
                _travel = null;
                _phase = Phase.EvaluatePlan;
            }
            return TaskTickResult.Running();
        }
        _travel = null;

        Farm? farm = Game1.getFarm();
        if (farm == null)
        {
            _phase = Phase.EvaluatePlan;
            return TaskTickResult.Running();
        }

        // Stop early if we already have >= 5 bars!
        if (CountItemInInventory(Game1.player, _spec.BarItemId) >= 5)
        {
            _phase = Phase.EvaluatePlan;
            return TaskTickResult.Running();
        }

        Point? chestTile = FindNextUsefulFarmChest(farm, _spec, ctx, _visitedChests);
        if (!chestTile.HasValue)
        {
            _phase = Phase.EvaluatePlan;
            return TaskTickResult.Running();
        }

        Point target = chestTile.Value;
        if (!TilePathfinder.IsAdjacent(Game1.player.TilePoint, target))
        {
            if (!_pathStarted || _targetTile != target)
            {
                _targetTile = target;
                _pathStarted = true;
                if (!ctx.Pathfinder.StartPath(farm, target, adjacentOnly: true))
                {
                    _visitedChests.Add(target);
                    _pathStarted = false;
                    return TaskTickResult.Running();
                }
            }

            if (ctx.Pathfinder.TickFollow(ctx.Player) == PathFollowStatus.StuckOrUnreachable)
            {
                _visitedChests.Add(target);
                _pathStarted = false;
            }
            return TaskTickResult.Running();
        }

        ctx.Pathfinder.Clear(ctx.Player);
        ctx.Player.FaceTile(target);

        if (!farm.objects.TryGetValue(new Vector2(target.X, target.Y), out SObject? obj) ||
            obj is not Chest chest || !chest.playerChest.Value)
        {
            _visitedChests.Add(target);
            _pathStarted = false;
            return TaskTickResult.Running();
        }

        _waitingMutex = true;
        _mutexWaitTicks = 0;

        chest.GetMutex().RequestLock(
            acquired: () =>
            {
                try
                {
                    WithdrawNeededMaterials(chest, _spec, ctx.Monitor);
                }
                finally
                {
                    chest.GetMutex().ReleaseLock();
                    _visitedChests.Add(target);
                    _pathStarted = false;
                    _waitingMutex = false;
                }
            },
            failed: () =>
            {
                _visitedChests.Add(target);
                _pathStarted = false;
                _waitingMutex = false;
            });

        return TaskTickResult.Running();
    }

    private TaskTickResult TickCraftAndPlaceFurnace(BotContext ctx)
    {
        if (!string.Equals(Game1.currentLocation.NameOrUniqueName, "Farm", StringComparison.OrdinalIgnoreCase))
        {
            _travel ??= new TravelToLocationTask("Farm");
            TaskTickResult nav = _travel.Tick(ctx);
            if (nav.State == TaskTickState.Failed)
            {
                _travel = null;
                _phase = Phase.EvaluatePlan;
            }
            return TaskTickResult.Running();
        }
        _travel = null;

        Farm? farm = Game1.getFarm();
        if (farm == null)
        {
            _phase = Phase.EvaluatePlan;
            return TaskTickResult.Running();
        }

        // Craft Furnace if not already in bag
        int furnaceSlot = FindFurnaceItemSlot(Game1.player);
        if (furnaceSlot < 0)
        {
            var recipe = new CraftingRecipe("Furnace", isCookingRecipe: false);
            if (!recipe.doesFarmerHaveIngredientsInInventory(null))
            {
                _phase = Phase.EvaluatePlan;
                return TaskTickResult.Running();
            }

            Item crafted = recipe.createItem();
            recipe.consumeIngredients(null);
            if (!Game1.player.addItemToInventoryBool(crafted))
            {
                _phase = Phase.EvaluatePlan;
                return TaskTickResult.Running();
            }
            furnaceSlot = FindFurnaceItemSlot(Game1.player);
        }

        if (furnaceSlot < 0 || Game1.player.Items[furnaceSlot] is not SObject fObj)
        {
            _phase = Phase.EvaluatePlan;
            return TaskTickResult.Running();
        }

        // Place Furnace on an open tile right near our current position / cabin
        Point? spot = FindOpenPlacementTileNear(farm, Game1.player.TilePoint, fObj);
        if (!spot.HasValue)
        {
            _phase = Phase.EvaluatePlan;
            return TaskTickResult.Running();
        }

        Point tile = spot.Value;
        if (!TilePathfinder.IsAdjacent(Game1.player.TilePoint, tile))
        {
            if (!_pathStarted || _targetTile != tile)
            {
                _targetTile = tile;
                _pathStarted = true;
                if (!ctx.Pathfinder.StartPath(farm, tile, adjacentOnly: true))
                {
                    _phase = Phase.EvaluatePlan;
                    return TaskTickResult.Running();
                }
            }
            if (ctx.Pathfinder.TickFollow(ctx.Player) == PathFollowStatus.StuckOrUnreachable)
                _phase = Phase.EvaluatePlan;
            return TaskTickResult.Running();
        }

        ctx.Pathfinder.Clear(ctx.Player);
        ctx.Player.SelectToolSlot(furnaceSlot);
        ctx.Player.FaceTile(tile);
        if (Game1.player.ActiveObject is SObject heldFurnace &&
            heldFurnace.placementAction(farm, tile.X * Game1.tileSize, tile.Y * Game1.tileSize, Game1.player))
        {
            Game1.player.reduceActiveItemByOne();
            ctx.Notify($"已在农场 ({tile.X},{tile.Y}) 放好一台新熔炉，开始烧金属锭！", false);
        }

        _pathStarted = false;
        _phase = Phase.SmeltOnFarm;
        return TaskTickResult.Running();
    }

    private TaskTickResult TickSmeltOnFarm(BotContext ctx)
    {
        if (_spec == null || Game1.player == null || Game1.currentLocation == null)
            return TaskTickResult.Failed("状态异常");

        int barsHave = CountItemInInventory(Game1.player, _spec.BarItemId);
        if (barsHave >= 5)
        {
            _phase = Phase.EvaluatePlan;
            return TaskTickResult.Running();
        }

        if (!string.Equals(Game1.currentLocation.NameOrUniqueName, "Farm", StringComparison.OrdinalIgnoreCase))
        {
            _travel ??= new TravelToLocationTask("Farm");
            TaskTickResult nav = _travel.Tick(ctx);
            if (nav.State == TaskTickState.Failed)
                return TaskTickResult.Failed($"回农场烧锭失败: {nav.Message}");
            return TaskTickResult.Running();
        }
        _travel = null;

        // Prioritize harvesting ready bars from ANY furnace, then loading ALL idle furnaces in parallel!
        SObject? targetFurnace = null;
        Point furnaceTile = Point.Zero;
        bool isHarvest = false;
        bool anySmelting = false;

        int oreSlotCheck = FindItemSlot(Game1.player, _spec.OreItemId);
        bool canLoadMore = oreSlotCheck >= 0 && Game1.player.Items[oreSlotCheck]!.Stack >= 5 && CountItemInInventory(Game1.player, "382") >= 1;

        foreach (var kv in Game1.currentLocation.objects.Pairs)
        {
            SObject? obj = kv.Value;
            if (obj == null || !IsFurnace(obj))
                continue;

            if (obj.readyForHarvest.Value)
            {
                targetFurnace = obj;
                furnaceTile = kv.Key.ToPoint();
                isHarvest = true;
                break;
            }

            if (canLoadMore && obj.heldObject.Value == null && targetFurnace == null)
            {
                targetFurnace = obj;
                furnaceTile = kv.Key.ToPoint();
            }
            else if (obj.heldObject.Value != null)
            {
                anySmelting = true;
            }
        }

        if (targetFurnace == null)
        {
            if (anySmelting)
            {
                _smeltWaitTicks++;
                ctx.Player.StopMovement();
                if (_smeltWaitTicks > 2700) // ~45s
                {
                    return TaskTickResult.Completed(
                        $"矿石已放进熔炉正在熔炼【{_spec.BarNameZh}】，稍等一会儿烧好后再发 {ctx.Config.TriggerPrefix} 升级 {_spec.ToolTypeKey} 我就会收锭去升级！");
                }
                return TaskTickResult.Running();
            }

            _phase = Phase.EvaluatePlan;
            return TaskTickResult.Running();
        }

        if (!TilePathfinder.IsAdjacent(Game1.player.TilePoint, furnaceTile))
        {
            if (!_pathStarted || _targetTile != furnaceTile)
            {
                _targetTile = furnaceTile;
                _pathStarted = true;
                if (!ctx.Pathfinder.StartPath(Game1.currentLocation, furnaceTile, adjacentOnly: true))
                    return TaskTickResult.Failed("无法走到农场熔炉旁边，请检查熔炉周围是否被围死");
            }

            if (ctx.Pathfinder.TickFollow(ctx.Player) == PathFollowStatus.StuckOrUnreachable)
                return TaskTickResult.Failed("前往熔炉受阻");

            return TaskTickResult.Running();
        }

        ctx.Pathfinder.Clear(ctx.Player);
        ctx.Player.FaceTile(furnaceTile);
        _pathStarted = false;

        if (isHarvest)
        {
            targetFurnace.checkForAction(Game1.player, justCheckingForActivity: false);
            _cooldownTicks = 18;
            _smeltWaitTicks = 0;
            return TaskTickResult.Running();
        }

        int oreSlot = FindItemSlot(Game1.player, _spec.OreItemId);
        int coalHave = CountItemInInventory(Game1.player, "382");
        if (oreSlot < 0 || Game1.player.Items[oreSlot]!.Stack < 5 || coalHave < 1)
        {
            _phase = Phase.EvaluatePlan;
            return TaskTickResult.Running();
        }

        ctx.Player.SelectToolSlot(oreSlot);
        Item? held = Game1.player.ActiveItem;
        if (held != null && targetFurnace.performObjectDropInAction(held, probe: false, Game1.player))
        {
            ctx.Monitor.Log($"[UpgradeToolSkill] Loaded {_spec.OreNameZh} into furnace at ({furnaceTile.X},{furnaceTile.Y}).", LogLevel.Info);
            _cooldownTicks = 22;
            _smeltWaitTicks = 0;
        }
        else
        {
            return TaskTickResult.Failed("无法向熔炉投放矿石（请确认背包至少有 5 个矿石 + 1 个煤炭）");
        }

        return TaskTickResult.Running();
    }

    private TaskTickResult TickTravelToBlacksmith(BotContext ctx)
    {
        if (!string.Equals(Game1.currentLocation.NameOrUniqueName, "Blacksmith", StringComparison.OrdinalIgnoreCase))
        {
            _travel ??= new TravelToLocationTask("Blacksmith");
            TaskTickResult nav = _travel.Tick(ctx);
            if (nav.State == TaskTickState.Failed)
                return TaskTickResult.Failed($"前往铁匠铺失败: {nav.Message}");
            return TaskTickResult.Running();
        }

        _travel = null;
        _targetTile = ShopHelper.FindCounterTile(Game1.currentLocation, "blacksmith");
        _pathStarted = false;
        _phase = Phase.InteractClintCounter;
        return TaskTickResult.Running();
    }

    private TaskTickResult TickInteractClintCounter(BotContext ctx)
    {
        if (!TilePathfinder.IsAdjacent(Game1.player.TilePoint, _targetTile))
        {
            if (!_pathStarted)
            {
                _pathStarted = true;
                if (!ctx.Pathfinder.StartPath(Game1.currentLocation, _targetTile, adjacentOnly: true))
                    return TaskTickResult.Failed("铁匠铺内无法走到克林特柜台前");
            }

            if (ctx.Pathfinder.TickFollow(ctx.Player) == PathFollowStatus.StuckOrUnreachable)
                return TaskTickResult.Failed("前往克林特柜台受阻");
            return TaskTickResult.Running();
        }

        ctx.Pathfinder.Clear(ctx.Player);
        ShopHelper.TryInteractShopCounter(ctx.Player, Game1.currentLocation, _targetTile);
        _menuWaitTicks = 0;
        _cooldownTicks = 20;
        _phase = Phase.HandleClintMenus;
        return TaskTickResult.Running();
    }

    private TaskTickResult TickHandleClintMenus(BotContext ctx)
    {
        _menuWaitTicks++;

        if (_collectingFinishedTool)
        {
            if (Game1.activeClickableMenu is DialogueBox db && DialogueHelper.TryAdvanceTextDialogue(db))
            {
                _cooldownTicks = 15;
                return TaskTickResult.Running();
            }

            if (Game1.player.toolBeingUpgraded.Value == null && Game1.activeClickableMenu == null)
            {
                ctx.Memory.SyncOwnedToolsFromInventory();
                ctx.Player.TrySendEmote("happy", minCooldownSeconds: 2.0);
                return TaskTickResult.Completed("已从克林特那里领回升级好的工具，并更新了我的工具记录！");
            }

            if (_menuWaitTicks > 240)
                return TaskTickResult.Failed("领取升级工具超时。请确认：① 背包留有空位；② 克林特在 9:00-16:00 营业时间在柜台。");

            return TaskTickResult.Running();
        }

        if (_spec == null)
            return TaskTickResult.Failed("升级目标丢失");

        if (Game1.activeClickableMenu is DialogueBox dialog)
        {
            if (dialog.safetyTimer > 0 || dialog.transitioning)
                return TaskTickResult.Running();

            if (dialog.isQuestion && dialog.responses != null)
            {
                for (int i = 0; i < dialog.responses.Length; i++)
                {
                    if (string.Equals(dialog.responses[i].responseKey, "Upgrade", StringComparison.OrdinalIgnoreCase))
                    {
                        if (DialogueHelper.TrySelectOption(dialog, i))
                            _cooldownTicks = 20;
                        return TaskTickResult.Running();
                    }
                }
            }

            DialogueHelper.TryAdvanceTextDialogue(dialog);
            _cooldownTicks = 15;

            if (Game1.player.toolBeingUpgraded.Value != null)
                return TaskTickResult.Completed($"已将【{_spec.ToolNameZh}】交给克林特升级到{_spec.TierNameZh}级（花费 {_spec.CostGold:N0}g），2 天后可领回！");

            return TaskTickResult.Running();
        }

        if (Game1.activeClickableMenu is ShopMenu shop &&
            string.Equals(shop.ShopId, "ClintUpgrade", StringComparison.OrdinalIgnoreCase))
        {
            for (int i = 0; i < shop.forSale.Count; i++)
            {
                ISalable entry = shop.forSale[i];
                if (entry is Tool t && MatchesToolType(t, _spec.ToolTypeKey))
                {
                    ShopHelper.PurchaseFromShopMenu(shop, i, 1);
                    shop.exitThisMenu(playSound: false);

                    if (Game1.player.toolBeingUpgraded.Value != null)
                    {
                        ctx.Player.TrySendEmote("happy", minCooldownSeconds: 2.0);
                        return TaskTickResult.Completed($"已将【{_spec.ToolNameZh}】交给克林特升级到{_spec.TierNameZh}级（花费 {_spec.CostGold:N0}g），2 天后可领回！");
                    }

                    return TaskTickResult.Failed($"无法购买【{_spec.ToolNameZh}】升级（请确认背包带齐 5 块{_spec.BarNameZh}且余额 >= {_spec.CostGold:N0}g）");
                }
            }

            shop.exitThisMenu(playSound: false);
            return TaskTickResult.Failed($"铁匠铺升级列表中未找到【{_spec.ToolNameZh}】");
        }

        if (Game1.player.toolBeingUpgraded.Value != null)
            return TaskTickResult.Completed($"已将【{_spec.ToolNameZh}】交给克林特升级到{_spec.TierNameZh}级（花费 {_spec.CostGold:N0}g），2 天后可领回！");

        if (_menuWaitTicks > 240)
            return TaskTickResult.Failed("克林特目前不在柜台前，请在 9:00-16:00 营业时间再试");

        return TaskTickResult.Running();
    }

    private static bool CanMineMaterialNow(Farmer p, UpgradeSpec spec, string pfx, out string manualSteps)
    {
        manualSteps = string.Empty;

        if (Game1.Date.TotalDays < 4)
        {
            manualSteps =
                $"升级【{spec.ToolNameZh}】到{spec.TierNameZh}级需要 {spec.OreNameZh}，但今天第 {Game1.Date.TotalDays + 1} 天山体塌方尚未清理，矿洞第 5 天才开放。人工介入步骤：" +
                $"① 先发 {pfx} 钓鱼 / {pfx} 巡游采集 攒启动资金；" +
                $"② 第 5 天矿洞开通后再发 {pfx} 升级 {spec.ToolTypeKey}；" +
                $"③ 或直接在铁匠铺买矿石放进农场箱子。";
            return false;
        }

        if (spec.NextLevel >= 4)
        {
            manualSteps =
                $"升级铱级【{spec.ToolNameZh}】需要 5 块铱锭，铱矿主要在沙漠骷髅洞穴产出（我暂无法自动坐巴士下骷髅洞穴）。人工介入步骤：" +
                $"① 你们从骷髅洞穴带回 5 块铱锭或 25 个铱矿放进农场普通资源箱；" +
                $"② 放好后再发 {pfx} 升级 {spec.ToolTypeKey}，我会去箱子拿并请示你付款升级！";
            return false;
        }

        int unlockedDepth = MineSkill.GetUnlockedMineDepth();
        if (spec.MinMineFloorRequired > 1 && unlockedDepth < spec.MinMineFloorRequired)
        {
            manualSteps =
                $"升级{spec.TierNameZh}级【{spec.ToolNameZh}】需要 {spec.OreNameZh}（出产于矿洞 {spec.MinMineFloorRequired} 层以下），但我目前只解锁到 {unlockedDepth} 层。人工介入步骤：" +
                $"① 发 {pfx} 推矿 {spec.MinMineFloorRequired} 让我继续推矿层，或你们带我下到 {spec.MinMineFloorRequired} 层开电梯；" +
                $"② 或把 5 块{spec.BarNameZh}（或 25 个{spec.OreNameZh}）放进农场普通资源箱；" +
                $"③ 备好后发 {pfx} 升级 {spec.ToolTypeKey} 我立刻接手！";
            return false;
        }

        if (!AcquireToolSkill.HasDesiredTool(p, "pickaxe"))
        {
            manualSteps =
                $"想下矿挖 {spec.OreNameZh} 但背包里没有我的镐子。人工介入步骤：" +
                $"① 发 {pfx} 取工具 让我从专属工具箱取回镐子；" +
                $"② 若镐子不在我工具箱，请帮我把镐子放回我的蓝色专属工具箱后再发 {pfx} 升级 {spec.ToolTypeKey}。";
            return false;
        }

        return true;
    }

    private static bool FarmChestsHaveAnyUsefulMaterial(UpgradeSpec spec, BotContext ctx)
    {
        Farm? farm = Game1.getFarm();
        return farm != null && FindNextUsefulFarmChest(farm, spec, ctx, null).HasValue;
    }

    private static Point? FindNextUsefulFarmChest(Farm farm, UpgradeSpec spec, BotContext ctx, HashSet<Point>? visited)
    {
        ChestRef? cropRef = ctx.Memory.GetCropChest();
        ChestRef? toolRef = ctx.Memory.GetPersonalToolChest();

        foreach (var kv in farm.objects.Pairs)
        {
            if (kv.Value is not Chest chest || !chest.playerChest.Value)
                continue;

            Point tile = kv.Key.ToPoint();
            if (visited != null && visited.Contains(tile))
                continue;
            if ((cropRef != null && cropRef.Matches("Farm", tile)) ||
                (toolRef != null && toolRef.Matches("Farm", tile)))
                continue;

            foreach (Item? item in chest.GetItemsForPlayer())
            {
                if (item != null && (item.ItemId == spec.BarItemId || item.ItemId == spec.OreItemId || item.ItemId == "382"))
                    return tile;
            }
        }
        return null;
    }

    private static void WithdrawNeededMaterials(Chest chest, UpgradeSpec spec, IMonitor monitor)
    {
        Farmer? p = Game1.player;
        if (p == null) return;

        var items = chest.GetItemsForPlayer();

        void TakeUpTo(string itemId, int needed)
        {
            if (needed <= 0) return;
            for (int i = 0; i < items.Count && needed > 0; i++)
            {
                Item? item = items[i];
                if (item == null || item.ItemId != itemId) continue;

                int takeCount = Math.Min(needed, item.Stack);
                Item chunk = item.getOne();
                chunk.Stack = takeCount;
                if (p.addItemToInventoryBool(chunk))
                {
                    item.Stack -= takeCount;
                    if (item.Stack <= 0) items[i] = null;
                    needed -= takeCount;
                    monitor.Log($"[UpgradeToolSkill] Took {chunk.DisplayName} x{takeCount} from Farm chest.", LogLevel.Info);
                }
            }
        }

        int barsNeed = Math.Max(0, 5 - CountItemInInventory(p, spec.BarItemId));
        TakeUpTo(spec.BarItemId, barsNeed);

        barsNeed = Math.Max(0, 5 - CountItemInInventory(p, spec.BarItemId));
        if (barsNeed > 0)
        {
            int oreNeed = Math.Max(0, barsNeed * 5 - CountItemInInventory(p, spec.OreItemId));
            int coalNeed = Math.Max(0, barsNeed - CountItemInInventory(p, "382"));
            TakeUpTo(spec.OreItemId, oreNeed);
            TakeUpTo("382", coalNeed);
        }
    }

    private static Point? FindOpenPlacementTileNear(Farm farm, Point origin, SObject item)
    {
        var (w, h) = TilePathfinder.GetMapSize(farm);
        for (int r = 1; r <= 6; r++)
        {
            for (int dx = -r; dx <= r; dx++)
            {
                for (int dy = -r; dy <= r; dy++)
                {
                    Point p = new(origin.X + dx, origin.Y + dy);
                    if (p.X < 2 || p.Y < 2 || p.X >= w - 2 || p.Y >= h - 2) continue;
                    Vector2 v = new(p.X, p.Y);
                    if (farm.objects.ContainsKey(v) || farm.terrainFeatures.ContainsKey(v)) continue;
                    if (item.canBePlacedHere(farm, v)) return p;
                }
            }
        }
        return null;
    }

    private static UpgradeSpec? SelectUpgradeSpec(Farmer p, string requestedTool)
    {
        var tools = new List<(Tool Tool, string Key, string Zh, int Priority)>();
        foreach (Item? item in p.Items)
        {
            switch (item)
            {
                case Pickaxe pk: tools.Add((pk, "pickaxe", "镐子", 1)); break;
                case Axe ax: tools.Add((ax, "axe", "斧头", 2)); break;
                case WateringCan wc: tools.Add((wc, "wateringcan", "洒水壶", 3)); break;
                case Hoe h: tools.Add((h, "hoe", "锄头", 4)); break;
            }
        }

        if (tools.Count == 0) return null;

        if (requestedTool != "auto")
        {
            string norm = NormalizeToolKey(requestedTool);
            tools = tools.Where(t => t.Key == norm).ToList();
            if (tools.Count == 0) return null;
        }

        int deepest = MineSkill.GetUnlockedMineDepth();
        int maxSmartLevel = deepest >= 80 ? 3 : (deepest >= 40 ? 2 : 1);

        var candidates = tools
            .Where(t => t.Tool.UpgradeLevel < 4)
            .OrderBy(t => t.Tool.UpgradeLevel)
            .ThenBy(t => t.Priority)
            .ToList();

        foreach (var c in candidates)
        {
            int nextLv = c.Tool.UpgradeLevel + 1;
            if (requestedTool == "auto" && nextLv > maxSmartLevel)
            {
                string barId = GetBarIdForLevel(nextLv);
                if (CountItemInInventory(p, barId) < 5)
                    continue;
            }
            return BuildSpec(c.Tool, c.Key, c.Zh, nextLv);
        }

        if (requestedTool != "auto" && candidates.Count > 0)
        {
            var first = candidates[0];
            return BuildSpec(first.Tool, first.Key, first.Zh, first.Tool.UpgradeLevel + 1);
        }

        return null;
    }

    private static UpgradeSpec BuildSpec(Tool tool, string key, string zh, int nextLv) => nextLv switch
    {
        1 => new UpgradeSpec(tool, key, zh, 1, "铜", 2000, "334", "铜锭", "378", "copper", "铜矿", 1, 30),
        2 => new UpgradeSpec(tool, key, zh, 2, "铁", 5000, "335", "铁锭", "380", "iron", "铁矿", 40, 40),
        3 => new UpgradeSpec(tool, key, zh, 3, "金", 10000, "336", "金锭", "384", "gold", "金矿", 80, 80),
        _ => new UpgradeSpec(tool, key, zh, 4, "铱", 25000, "337", "铱锭", "386", "iridium", "铱矿", 120, 120)
    };

    private static string GetBarIdForLevel(int lv) => lv switch { 1 => "334", 2 => "335", 3 => "336", _ => "337" };

    private static string NormalizeToolKey(string raw)
    {
        string s = raw.Trim().ToLowerInvariant();
        if (s.Contains("pick") || s.Contains("镐")) return "pickaxe";
        if (s.Contains("axe") || s.Contains("斧")) return "axe";
        if (s.Contains("water") || s.Contains("壶") || s.Contains("水")) return "wateringcan";
        if (s.Contains("hoe") || s.Contains("锄")) return "hoe";
        return s;
    }

    private static string FormatToolKeyZh(string key) => key switch
    {
        "pickaxe" => "镐子",
        "axe" => "斧头",
        "wateringcan" => "洒水壶",
        "hoe" => "锄头",
        _ => key
    };

    private static bool MatchesToolType(Tool t, string key) => key switch
    {
        "pickaxe" => t is Pickaxe,
        "axe" => t is Axe,
        "wateringcan" => t is WateringCan,
        "hoe" => t is Hoe,
        _ => false
    };

    private static bool IsBlacksmithOpenNow(out string closedReason)
    {
        closedReason = string.Empty;
        if (Game1.timeOfDay < 900 || Game1.timeOfDay >= 1600)
        {
            closedReason = $"现在是 {Game1.timeOfDay}，铁匠铺尚未开门或已打烊";
            return false;
        }
        if (Game1.MasterPlayer.hasCompletedCommunityCenter() && Game1.dayOfMonth % 7 == 5)
        {
            closedReason = "社区中心完工后周五克林特不在铁匠铺";
            return false;
        }
        return true;
    }

    private static bool IsFurnace(SObject obj) =>
        obj.QualifiedItemId is "(BC)13" or "(BC)HeavyFurnace" || obj.Name.Contains("Furnace", StringComparison.OrdinalIgnoreCase);

    private static bool HasAnyFurnace(GameLocation? loc) =>
        loc != null && loc.objects.Pairs.Any(kv => kv.Value != null && IsFurnace(kv.Value));

    private static int FindFurnaceItemSlot(Farmer p)
    {
        for (int i = 0; i < p.Items.Count; i++)
            if (p.Items[i] is SObject o && IsFurnace(o)) return i;
        return -1;
    }

    private static int CountItemInInventory(Farmer p, string itemId)
    {
        int sum = 0;
        foreach (Item? item in p.Items)
            if (item != null && string.Equals(item.ItemId, itemId, StringComparison.OrdinalIgnoreCase))
                sum += item.Stack;
        return sum;
    }

    private static int FindItemSlot(Farmer p, string itemId)
    {
        for (int i = 0; i < p.Items.Count; i++)
            if (p.Items[i] != null && string.Equals(p.Items[i]!.ItemId, itemId, StringComparison.OrdinalIgnoreCase))
                return i;
        return -1;
    }
}
