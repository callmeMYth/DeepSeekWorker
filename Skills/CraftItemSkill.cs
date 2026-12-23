using DeepSeekWorker.Core;
using DeepSeekWorker.Movement;
using Microsoft.Xna.Framework;
using StardewModdingAPI;
using StardewValley;
using StardewValley.Buildings;
using StardewValley.Inventories;
using StardewValley.Menus;
using StardewValley.Objects;
using StardewValley.TerrainFeatures;
using SObject = StardewValley.Object;

namespace DeepSeekWorker.Skills;

public enum ZoneFacilityKind
{
    KeepInBag,
    ArtisanWorkshopMachine,
    CropScarecrow,
    CropSprinkler,
    ZoneChest,
    FarmTapper
}

/// <summary>
/// Full autonomous Workbench Crafting + Auto Material Gathering + Independent Money-Zone Deployment skill:
/// 1. Resolves ANY Stardew Valley 1.6 crafting recipe by Chinese or English name (aliases + live CraftingRecipe lookup).
/// 2. Locates the best Workbench ("(BC)208") across Farm, Sheds, Cabin, and FarmHouse (preferring most 3x3 linked chests).
/// 3. Automatically hunts missing ingredients in strict priority order:
///    a) Already in inventory + Workbench 3x3 linked chests (used natively at no extra walk);
///    b) Pulls exact missing amounts from other Farm / Shed / Cabin chests safely via NetMutex (never touches Personal Tool Chest);
///    c) Automatically dispatches GatherSkill / MineSkill for missing basic gatherables (Wood, Stone, Fiber, Hardwood, Ores, Coal, Quartz);
///    d) Reports exact remaining shortfalls clearly if ungatherable or recipe not unlocked yet.
/// 4. Walks up to the Workbench, opens the native <see cref="CraftingPage"/> via <c>Workbench.checkForAction</c>
///    (acquiring multiplayer MultipleMutexRequest locks on all 3x3 linked chests natively), crafts legally via
///    <c>recipe.createItem()</c> + <c>recipe.consumeIngredients(_materialContainers)</c>, and closes the menu cleanly.
/// 5. Automatically matches & deploys crafted money-zone facilities (Keg, Preserves Jar, Mayonnaise Machine, Cheese Press,
///    Dehydrator, Bee House, Fish Smoker, Furnace, Sprinkler, Scarecrow, Chest, Tapper) straight into the AI's Independent Farm Zone!
/// </summary>
public sealed class CraftItemSkill : IBotTask
{
    private enum Phase
    {
        ResolveRecipe,
        EvaluateMaterials,
        TravelToMaterialChest,
        PullFromMaterialChest,
        TravelToWorkbench,
        WalkToWorkbench,
        OpenWorkbenchAndCraft,
        TravelToFarmForDeploy,
        ClearDeployTileIfNeeded,
        DeployToMoneyZone,
        Done
    }

    private static readonly Dictionary<string, string> ChineseAliasToRecipe = new(StringComparer.OrdinalIgnoreCase)
    {
        ["小桶"] = "Keg", ["酿酒桶"] = "Keg", ["酒桶"] = "Keg", ["keg"] = "Keg",
        ["腌菜桶"] = "Preserves Jar", ["果酱桶"] = "Preserves Jar", ["罐头瓶"] = "Preserves Jar", ["preserves jar"] = "Preserves Jar", ["jar"] = "Preserves Jar",
        ["蛋黄酱机"] = "Mayonnaise Machine", ["蛋黄酱"] = "Mayonnaise Machine", ["mayo"] = "Mayonnaise Machine", ["mayonnaise machine"] = "Mayonnaise Machine",
        ["芝士压榨机"] = "Cheese Press", ["奶酪机"] = "Cheese Press", ["芝士机"] = "Cheese Press", ["cheese press"] = "Cheese Press",
        ["烘干机"] = "Dehydrator", ["果干机"] = "Dehydrator", ["dehydrator"] = "Dehydrator",
        ["陈酿桶"] = "Cask", ["木桶"] = "Cask", ["陈酿木桶"] = "Cask", ["cask"] = "Cask",
        ["织布机"] = "Loom", ["loom"] = "Loom",
        ["产油机"] = "Oil Maker", ["榨油机"] = "Oil Maker", ["oil maker"] = "Oil Maker",
        ["蜂房"] = "Bee House", ["蜂箱"] = "Bee House", ["bee house"] = "Bee House",
        ["熏鱼机"] = "Fish Smoker", ["fish smoker"] = "Fish Smoker",
        ["熔炉"] = "Furnace", ["炉子"] = "Furnace", ["furnace"] = "Furnace",
        ["煤炭窑"] = "Charcoal Kiln", ["烧炭窑"] = "Charcoal Kiln", ["charcoal kiln"] = "Charcoal Kiln",
        ["种子生产器"] = "Seed Maker", ["种子机"] = "Seed Maker", ["seed maker"] = "Seed Maker",
        ["回收机"] = "Recycling Machine", ["recycling machine"] = "Recycling Machine",
        ["蚯蚓箱"] = "Worm Bin", ["worm bin"] = "Worm Bin",
        ["避雷针"] = "Lightning Rod", ["lightning rod"] = "Lightning Rod",
        ["树液采集器"] = "Tapper", ["割树器"] = "Tapper", ["采集器"] = "Tapper", ["tapper"] = "Tapper",
        ["重型树液采集器"] = "Heavy Tapper", ["heavy tapper"] = "Heavy Tapper",
        ["稻草人"] = "Scarecrow", ["scarecrow"] = "Scarecrow",
        ["豪华稻草人"] = "Deluxe Scarecrow", ["deluxe scarecrow"] = "Deluxe Scarecrow",
        ["洒水器"] = "Sprinkler", ["普通洒水器"] = "Sprinkler", ["sprinkler"] = "Sprinkler",
        ["优质洒水器"] = "Quality Sprinkler", ["quality sprinkler"] = "Quality Sprinkler",
        ["铱制洒水器"] = "Iridium Sprinkler", ["铱洒水器"] = "Iridium Sprinkler", ["iridium sprinkler"] = "Iridium Sprinkler",
        ["箱子"] = "Chest", ["木箱"] = "Chest", ["木箱子"] = "Chest", ["chest"] = "Chest",
        ["大箱子"] = "Big Chest", ["大木箱"] = "Big Chest", ["big chest"] = "Big Chest",
        ["石箱"] = "Stone Chest", ["石头箱子"] = "Stone Chest", ["stone chest"] = "Stone Chest",
        ["帐篷"] = "Tent Kit", ["帐篷工具包"] = "Tent Kit", ["tent"] = "Tent Kit", ["tent kit"] = "Tent Kit",
        ["樱桃炸弹"] = "Cherry Bomb", ["cherry bomb"] = "Cherry Bomb",
        ["炸弹"] = "Bomb", ["bomb"] = "Bomb",
        ["超级炸弹"] = "Mega Bomb", ["mega bomb"] = "Mega Bomb",
        ["楼梯"] = "Staircase", ["staircase"] = "Staircase",
        ["鱼饵"] = "Bait", ["bait"] = "Bait",
        ["火把"] = "Torch", ["torch"] = "Torch",
        ["初级肥料"] = "Basic Fertilizer", ["肥料"] = "Basic Fertilizer",
        ["高级肥料"] = "Quality Fertilizer", ["优质肥料"] = "Quality Fertilizer",
        ["生长激素"] = "Speed-Gro", ["高级生长激素"] = "Deluxe Speed-Gro",
        ["木围栏"] = "Wood Fence", ["硬木围栏"] = "Hardwood Fence", ["石围栏"] = "Stone Fence"
    };

    private static readonly HashSet<string> WorkshopMachineRecipes = new(StringComparer.OrdinalIgnoreCase)
    {
        "Keg", "Preserves Jar", "Mayonnaise Machine", "Cheese Press", "Dehydrator",
        "Loom", "Oil Maker", "Bee House", "Fish Smoker", "Furnace", "Charcoal Kiln",
        "Seed Maker", "Recycling Machine", "Worm Bin", "Lightning Rod"
    };

    private static readonly HashSet<string> ArtisanBrewRecipes = new(StringComparer.OrdinalIgnoreCase)
    {
        "Keg", "Preserves Jar", "Mayonnaise Machine", "Cheese Press", "Dehydrator"
    };

    private readonly string _requestedItem;
    private readonly int _targetCount;
    private readonly bool _deployToMoneyZone;
    private readonly bool _autoGatherMissing;
    private readonly HashSet<string> _visitedChests = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _gatheredIngredientIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<Point> _skippedDeployTiles = new();

    private Phase _phase = Phase.ResolveRecipe;
    private string? _resolvedRecipeName;
    private string _displayNameZh = string.Empty;
    private CraftingRecipe? _recipe;
    private string? _workbenchMap;
    private Point? _workbenchTile;
    private string? _targetChestMap;
    private Point _targetChestTile;
    private TravelToLocationTask? _travel;
    private FarmZoneArea? _zone;
    private Point? _deployTile;
    private int _clearToolSlot = -1;
    private bool _pathStarted;
    private int _cooldownTicks;
    private int _workbenchWaitTicks;
    private bool _workbenchOpenedRequested;
    private int _craftedCount;
    private int _deployedCount;
    private string? _shortfallNote;
    private bool _usedWorkbench;

    public string Name => "CraftItem";
    public string Summary => _deployToMoneyZone
        ? $"在工作台自动寻料合成【{_requestedItem}】x{_targetCount}并匹配部署到独立赚钱区"
        : $"在工作台自动寻料合成【{_requestedItem}】x{_targetCount}";

    public CraftItemSkill(
        string itemName,
        int count = 1,
        bool deployToMoneyZone = true,
        bool autoGatherMissing = true)
    {
        _requestedItem = (itemName ?? string.Empty).Trim();
        _targetCount = Math.Clamp(count, 1, 30);
        _deployToMoneyZone = deployToMoneyZone;
        _autoGatherMissing = autoGatherMissing;
    }

    public TaskTickResult Tick(BotContext ctx)
    {
        if (Game1.player == null || Game1.currentLocation == null || Game1.isWarping || Game1.globalFade || Game1.eventUp)
            return TaskTickResult.Running();

        if (Game1.player.UsingTool)
            return TaskTickResult.Running();

        if (_phase != Phase.OpenWorkbenchAndCraft && Game1.activeClickableMenu != null)
            return TaskTickResult.Running();

        if (_cooldownTicks > 0)
        {
            _cooldownTicks--;
            return TaskTickResult.Running();
        }

        switch (_phase)
        {
            case Phase.ResolveRecipe:
                return TickResolveRecipe(ctx);
            case Phase.EvaluateMaterials:
                return TickEvaluateMaterials(ctx);
            case Phase.TravelToMaterialChest:
                return TickTravelToMaterialChest(ctx);
            case Phase.PullFromMaterialChest:
                return TickPullFromMaterialChest(ctx);
            case Phase.TravelToWorkbench:
                return TickTravelToWorkbench(ctx);
            case Phase.WalkToWorkbench:
                return TickWalkToWorkbench(ctx);
            case Phase.OpenWorkbenchAndCraft:
                return TickOpenWorkbenchAndCraft(ctx);
            case Phase.TravelToFarmForDeploy:
                return TickTravelToFarmForDeploy(ctx);
            case Phase.ClearDeployTileIfNeeded:
                return TickClearDeployTileIfNeeded(ctx);
            case Phase.DeployToMoneyZone:
                return TickDeployToMoneyZone(ctx);
            case Phase.Done:
                return BuildFinalResult(ctx);
        }

        return TaskTickResult.Running();
    }

    public void OnSuspend(BotContext ctx)
    {
        _pathStarted = false;
        _travel?.OnSuspend(ctx);
        ctx.Pathfinder.Clear(ctx.Player);
    }

    public void OnCancel(BotContext ctx)
    {
        if (Game1.activeClickableMenu is CraftingPage cp)
            cp.exitThisMenu(playSound: false);
        ctx.Pathfinder.Clear(ctx.Player);
    }

    private TaskTickResult TickResolveRecipe(BotContext ctx)
    {
        if (string.IsNullOrWhiteSpace(_requestedItem))
            return TaskTickResult.Failed("请告诉我需要合成什么物品（例如：a 合成 小桶 3 或 a 合成 稻草人）");

        string? key = ResolveRecipeKey(_requestedItem);
        if (string.IsNullOrEmpty(key))
            return TaskTickResult.Failed($"未在星露谷 1.6 合成配方表中找到【{_requestedItem}】，请核对物品名称");

        if (!Game1.player.craftingRecipes.ContainsKey(key))
        {
            string display = TryGetRecipeDisplayName(key);
            string unlockHint = GetUnlockHint(key);
            return TaskTickResult.Failed($"当前角色尚未解锁【{display}】({key}) 合成配方{unlockHint}");
        }

        _resolvedRecipeName = key;
        _recipe = new CraftingRecipe(key, isCookingRecipe: false);
        _displayNameZh = string.IsNullOrWhiteSpace(_recipe.DisplayName) ? key : _recipe.DisplayName;

        // Discover best Workbench across Farm, Sheds, Cabin, and FarmHouse
        if (FindBestWorkbench(ctx.Memory, out string wbMap, out Point wbTile, out int linkedChests))
        {
            _workbenchMap = wbMap;
            _workbenchTile = wbTile;
            ctx.Monitor.Log($"[CraftItemSkill] Resolved '{_displayNameZh}' ({key}), target Workbench at {wbMap}({wbTile.X},{wbTile.Y}) with {linkedChests} linked 3x3 chest(s).", LogLevel.Info);
        }
        else
        {
            _workbenchMap = null;
            _workbenchTile = null;
            ctx.Monitor.Log($"[CraftItemSkill] Resolved '{_displayNameZh}' ({key}), no Workbench placed yet -> will craft directly after collecting ingredients.", LogLevel.Info);
        }

        _phase = Phase.EvaluateMaterials;
        return TaskTickResult.Running();
    }

    private TaskTickResult TickEvaluateMaterials(BotContext ctx)
    {
        if (_recipe == null || string.IsNullOrEmpty(_resolvedRecipeName))
            return TaskTickResult.Failed("配方未初始化");

        int remaining = _targetCount - _craftedCount;
        if (remaining <= 0)
        {
            _phase = ShouldDeployCraftedItem() ? Phase.TravelToFarmForDeploy : Phase.Done;
            return TaskTickResult.Running();
        }

        // Compute missing ingredients considering BOTH player inventory AND Workbench 3x3 linked chests!
        Dictionary<string, int> missing = CalculateMissingIngredients(_recipe, remaining, _workbenchMap, _workbenchTile, ctx.Memory);

        if (missing.Count == 0)
        {
            // All materials ready! Go to Workbench (or craft right away if no Workbench exists yet)
            _phase = _workbenchTile.HasValue ? Phase.TravelToWorkbench : Phase.OpenWorkbenchAndCraft;
            return TaskTickResult.Running();
        }

        // Step A: Look for missing materials in ANY other chest (Farm / Shed / Cabin / Workbench map), strictly skipping Personal Tool Chest & already-linked 3x3 Workbench chests!
        if (FindNextChestWithMissingIngredients(missing, _workbenchMap, _workbenchTile, ctx.Memory, _visitedChests, out string chestMap, out Point chestTile))
        {
            _targetChestMap = chestMap;
            _targetChestTile = chestTile;
            _pathStarted = false;
            _phase = Phase.TravelToMaterialChest;
            return TaskTickResult.Running();
        }

        // Step B: If at least 1 unit is ALREADY craftable right now with what we have, craft what we can FIRST or gather remaining?
        // If basic gatherable ingredients are missing (Wood, Stone, Fiber, Hardwood, Ores, Coal, Quartz) -> auto-gather!
        if (_autoGatherMissing)
        {
            foreach (var kv in missing)
            {
                if (_gatheredIngredientIds.Contains(kv.Key))
                    continue;

                IBotTask? gatherTask = CreateAutoGatherTaskForIngredient(kv.Key, kv.Value, out string matLabel);
                if (gatherTask != null)
                {
                    _gatheredIngredientIds.Add(kv.Key);
                    ctx.Notify($"合成【{_displayNameZh}】还缺 {matLabel} x{kv.Value}，箱子里不够，我先自动去收集材料再回工作台合成！", false);
                    ctx.Tasks.PushInterrupt(gatherTask, ctx);
                    return TaskTickResult.Running();
                }
            }
        }

        // Step C: Can we still craft a partial amount (>= 1) using materials currently available?
        Dictionary<string, int> missingForOne = CalculateMissingIngredients(_recipe, 1, _workbenchMap, _workbenchTile, ctx.Memory);
        if (missingForOne.Count == 0)
        {
            _shortfallNote = $"材料仅够合成部分数量（还差 {FormatMissingList(missing)}）";
            _phase = _workbenchTile.HasValue ? Phase.TravelToWorkbench : Phase.OpenWorkbenchAndCraft;
            return TaskTickResult.Running();
        }

        // Cannot craft even 1 -> report exact missing materials + actionable advice!
        string missText = FormatMissingList(missingForOne);
        string extraAdvice = BuildMaterialAdvice(missingForOne);
        if (_craftedCount > 0)
        {
            _shortfallNote = $"后续还缺 {missText}{extraAdvice}";
            _phase = ShouldDeployCraftedItem() ? Phase.TravelToFarmForDeploy : Phase.Done;
            return TaskTickResult.Running();
        }

        return TaskTickResult.Failed($"无法合成【{_displayNameZh}】，背包与箱子共缺少：{missText}{extraAdvice}");
    }

    private TaskTickResult TickTravelToMaterialChest(BotContext ctx)
    {
        if (string.IsNullOrEmpty(_targetChestMap))
        {
            _phase = Phase.EvaluateMaterials;
            return TaskTickResult.Running();
        }

        if (!string.Equals(Game1.currentLocation.NameOrUniqueName, _targetChestMap, StringComparison.OrdinalIgnoreCase))
        {
            _travel ??= new TravelToLocationTask(_targetChestMap);
            TaskTickResult nav = _travel.Tick(ctx);
            if (nav.State == TaskTickState.Failed)
            {
                _visitedChests.Add($"{_targetChestMap}:{_targetChestTile.X},{_targetChestTile.Y}");
                _travel = null;
                _phase = Phase.EvaluateMaterials;
            }
            return TaskTickResult.Running();
        }

        _travel = null;
        if (!TilePathfinder.IsAdjacent(Game1.player.TilePoint, _targetChestTile))
        {
            if (!_pathStarted || !ctx.Pathfinder.IsActive)
            {
                _pathStarted = true;
                if (!ctx.Pathfinder.StartPath(Game1.currentLocation, _targetChestTile, adjacentOnly: true))
                {
                    _visitedChests.Add($"{_targetChestMap}:{_targetChestTile.X},{_targetChestTile.Y}");
                    _pathStarted = false;
                    _phase = Phase.EvaluateMaterials;
                    return TaskTickResult.Running();
                }
            }
            if (ctx.Pathfinder.TickFollow(ctx.Player) == PathFollowStatus.StuckOrUnreachable)
            {
                _visitedChests.Add($"{_targetChestMap}:{_targetChestTile.X},{_targetChestTile.Y}");
                _pathStarted = false;
                _phase = Phase.EvaluateMaterials;
            }
            return TaskTickResult.Running();
        }

        ctx.Pathfinder.Clear(ctx.Player);
        _pathStarted = false;
        _phase = Phase.PullFromMaterialChest;
        return TaskTickResult.Running();
    }

    private TaskTickResult TickPullFromMaterialChest(BotContext ctx)
    {
        string chestKey = $"{_targetChestMap}:{_targetChestTile.X},{_targetChestTile.Y}";
        _visitedChests.Add(chestKey);

        if (_recipe != null &&
            Game1.currentLocation != null &&
            Game1.currentLocation.objects.TryGetValue(new Vector2(_targetChestTile.X, _targetChestTile.Y), out SObject? obj) &&
            obj is Chest chest && chest.playerChest.Value)
        {
            int remaining = Math.Max(1, _targetCount - _craftedCount);
            Dictionary<string, int> missing = CalculateMissingIngredients(_recipe, remaining, _workbenchMap, _workbenchTile, ctx.Memory);
            if (missing.Count > 0)
            {
                PullMissingFromChestSafely(chest, missing);
            }
        }

        _cooldownTicks = 10;
        _phase = Phase.EvaluateMaterials;
        return TaskTickResult.Running();
    }

    private TaskTickResult TickTravelToWorkbench(BotContext ctx)
    {
        if (string.IsNullOrEmpty(_workbenchMap) || !_workbenchTile.HasValue)
        {
            _phase = Phase.OpenWorkbenchAndCraft;
            return TaskTickResult.Running();
        }

        if (!string.Equals(Game1.currentLocation.NameOrUniqueName, _workbenchMap, StringComparison.OrdinalIgnoreCase))
        {
            _travel ??= new TravelToLocationTask(_workbenchMap);
            TaskTickResult nav = _travel.Tick(ctx);
            if (nav.State == TaskTickState.Failed)
            {
                _travel = null;
                _workbenchTile = null;
                _phase = Phase.EvaluateMaterials;
            }
            return TaskTickResult.Running();
        }

        _travel = null;
        _pathStarted = false;
        _phase = Phase.WalkToWorkbench;
        return TaskTickResult.Running();
    }

    private TaskTickResult TickWalkToWorkbench(BotContext ctx)
    {
        if (!_workbenchTile.HasValue)
        {
            _phase = Phase.OpenWorkbenchAndCraft;
            return TaskTickResult.Running();
        }

        Point wb = _workbenchTile.Value;
        if (!TilePathfinder.IsAdjacent(Game1.player.TilePoint, wb))
        {
            if (!_pathStarted || !ctx.Pathfinder.IsActive)
            {
                _pathStarted = true;
                if (!ctx.Pathfinder.StartPath(Game1.currentLocation, wb, adjacentOnly: true))
                {
                    _workbenchTile = null;
                    _pathStarted = false;
                    _phase = Phase.EvaluateMaterials;
                    return TaskTickResult.Running();
                }
            }
            if (ctx.Pathfinder.TickFollow(ctx.Player) == PathFollowStatus.StuckOrUnreachable)
            {
                _workbenchTile = null;
                _pathStarted = false;
                _phase = Phase.EvaluateMaterials;
            }
            return TaskTickResult.Running();
        }

        ctx.Pathfinder.Clear(ctx.Player);
        ctx.Player.FaceTile(wb);
        _workbenchOpenedRequested = false;
        _workbenchWaitTicks = 0;
        _phase = Phase.OpenWorkbenchAndCraft;
        return TaskTickResult.Running();
    }

    private TaskTickResult TickOpenWorkbenchAndCraft(BotContext ctx)
    {
        if (_recipe == null)
            return TaskTickResult.Failed("合成配方丢失");

        // Path A: Native Workbench menu (draws directly from 3x3 linked chests held under native MultipleMutexRequest!)
        if (_workbenchTile.HasValue && Game1.currentLocation != null &&
            Game1.currentLocation.objects.TryGetValue(new Vector2(_workbenchTile.Value.X, _workbenchTile.Value.Y), out SObject? wbObj) &&
            (wbObj is Workbench || wbObj?.QualifiedItemId == "(BC)208"))
        {
            if (Game1.activeClickableMenu is CraftingPage craftingPage)
            {
                int doneNow = CraftBatchWithContainers(_recipe, _targetCount - _craftedCount, craftingPage._materialContainers, ctx);
                craftingPage.exitThisMenu(playSound: false);
                _usedWorkbench = true;
                _craftedCount += doneNow;
                _cooldownTicks = 16;

                if (_craftedCount == 0)
                    return TaskTickResult.Failed($"工作台材料检查未通过或背包已满，未能合成【{_displayNameZh}】");

                ctx.Player.TrySendEmote("happy", minCooldownSeconds: 3.0);
                _phase = ShouldDeployCraftedItem() ? Phase.TravelToFarmForDeploy : Phase.Done;
                return TaskTickResult.Running();
            }

            if (!_workbenchOpenedRequested)
            {
                _workbenchOpenedRequested = true;
                _workbenchWaitTicks = 0;
                ctx.Player.FaceTile(_workbenchTile.Value);
                wbObj.checkForAction(Game1.player, justCheckingForActivity: false);
                return TaskTickResult.Running();
            }

            _workbenchWaitTicks++;
            if (_workbenchWaitTicks < 90)
                return TaskTickResult.Running();

            // Fallback if Workbench chests were locked by another player: try direct craft from inventory if ingredients are already in bag!
            ctx.Monitor.Log("[CraftItemSkill] Workbench menu wait timed out (chests may be locked by another player); checking direct inventory craft.", LogLevel.Warn);
        }

        // Path B: Direct native crafting from inventory (when no Workbench exists on Farm yet or Workbench busy)
        int directCrafted = CraftBatchWithContainers(_recipe, _targetCount - _craftedCount, null, ctx);
        _craftedCount += directCrafted;
        _cooldownTicks = 16;

        if (_craftedCount == 0)
            return TaskTickResult.Failed($"背包空间不足或材料不够，未能合成【{_displayNameZh}】");

        ctx.Player.TrySendEmote("happy", minCooldownSeconds: 3.0);
        _phase = ShouldDeployCraftedItem() ? Phase.TravelToFarmForDeploy : Phase.Done;
        return TaskTickResult.Running();
    }

    private TaskTickResult TickTravelToFarmForDeploy(BotContext ctx)
    {
        if (!string.Equals(Game1.currentLocation.NameOrUniqueName, "Farm", StringComparison.OrdinalIgnoreCase))
        {
            _travel ??= new TravelToLocationTask("Farm");
            TaskTickResult nav = _travel.Tick(ctx);
            if (nav.State == TaskTickState.Failed)
            {
                _phase = Phase.Done;
                return TaskTickResult.Running();
            }
            return TaskTickResult.Running();
        }

        _travel = null;
        Farm? farm = Game1.getFarm();
        if (farm == null)
        {
            _phase = Phase.Done;
            return TaskTickResult.Running();
        }

        _zone = IndependentZoneHelper.EnsureIndependentZone(farm, ctx.Memory, ctx.Monitor);
        _deployTile = null;
        _pathStarted = false;
        _skippedDeployTiles.Clear();

        ZoneFacilityKind kind = ClassifyZoneFacility(_resolvedRecipeName);
        if (_zone != null && kind == ZoneFacilityKind.ArtisanWorkshopMachine)
            _phase = Phase.ClearDeployTileIfNeeded;
        else
            _phase = Phase.DeployToMoneyZone;

        return TaskTickResult.Running();
    }

    private TaskTickResult TickClearDeployTileIfNeeded(BotContext ctx)
    {
        Farm? farm = Game1.getFarm();
        if (farm == null || Game1.currentLocation != farm || _zone == null || Game1.player.Stamina <= 18f)
        {
            _deployTile = null;
            _clearToolSlot = -1;
            _pathStarted = false;
            _phase = Phase.DeployToMoneyZone;
            return TaskTickResult.Running();
        }

        // Only clear workshop debris if we don't already have an open placement tile ready!
        int itemSlot = FindCraftedItemSlotInBag();
        if (itemSlot >= 0 && Game1.player.Items[itemSlot] is SObject machineObj &&
            IndependentZoneHelper.FindNextWorkshopMachineTile(farm, _zone, machineObj, _skippedDeployTiles).HasValue)
        {
            _deployTile = null;
            _clearToolSlot = -1;
            _pathStarted = false;
            _phase = Phase.DeployToMoneyZone;
            return TaskTickResult.Running();
        }

        if (!_deployTile.HasValue || _clearToolSlot < 0)
        {
            if (IndependentZoneHelper.FindNextDebrisInSubZone(
                    farm, _zone.BrewMinX, _zone.BrewMinY, _zone.BrewMaxX, _zone.BrewMaxY,
                    Game1.player.TilePoint, _skippedDeployTiles, out Point dt, out int slot))
            {
                _deployTile = dt;
                _clearToolSlot = slot;
                _pathStarted = false;
            }
            else
            {
                _deployTile = null;
                _clearToolSlot = -1;
                _pathStarted = false;
                _phase = Phase.DeployToMoneyZone;
                return TaskTickResult.Running();
            }
        }

        Point tile = _deployTile.Value;
        if (!TilePathfinder.IsAdjacent(Game1.player.TilePoint, tile))
        {
            if (!_pathStarted || !ctx.Pathfinder.IsActive)
            {
                _pathStarted = true;
                if (!ctx.Pathfinder.StartPath(farm, tile, adjacentOnly: true))
                {
                    _skippedDeployTiles.Add(tile);
                    _deployTile = null;
                    _clearToolSlot = -1;
                    _pathStarted = false;
                    return TaskTickResult.Running();
                }
            }
            if (ctx.Pathfinder.TickFollow(ctx.Player) == PathFollowStatus.StuckOrUnreachable)
            {
                _skippedDeployTiles.Add(tile);
                _deployTile = null;
                _clearToolSlot = -1;
                _pathStarted = false;
            }
            return TaskTickResult.Running();
        }

        ctx.Pathfinder.Clear(ctx.Player);
        ctx.Player.SelectToolSlot(_clearToolSlot);
        ctx.Player.UseToolTowards(tile);
        _cooldownTicks = 14;
        if (!farm.objects.ContainsKey(new Vector2(tile.X, tile.Y)) &&
            !farm.terrainFeatures.ContainsKey(new Vector2(tile.X, tile.Y)))
        {
            _deployTile = null;
            _clearToolSlot = -1;
            _pathStarted = false;
        }
        return TaskTickResult.Running();
    }

    private TaskTickResult TickDeployToMoneyZone(BotContext ctx)
    {
        Farm? farm = Game1.getFarm();
        if (farm == null || Game1.currentLocation != farm)
        {
            _phase = Phase.Done;
            return TaskTickResult.Running();
        }

        if (_deployedCount >= _craftedCount)
        {
            _phase = Phase.Done;
            return TaskTickResult.Running();
        }

        int slot = FindCraftedItemSlotInBag();
        if (slot < 0 || Game1.player.Items[slot] is not SObject itemObj)
        {
            _phase = Phase.Done;
            return TaskTickResult.Running();
        }

        ZoneFacilityKind kind = ClassifyZoneFacility(_resolvedRecipeName);
        if (!_deployTile.HasValue)
        {
            _zone ??= IndependentZoneHelper.EnsureIndependentZone(farm, ctx.Memory, ctx.Monitor);
            Point? spot = kind switch
            {
                ZoneFacilityKind.ArtisanWorkshopMachine when _zone != null =>
                    IndependentZoneHelper.FindNextWorkshopMachineTile(farm, _zone, itemObj, _skippedDeployTiles),
                ZoneFacilityKind.CropScarecrow when _zone != null =>
                    IndependentZoneHelper.FindScarecrowTileForZone(farm, _zone, itemObj, _skippedDeployTiles),
                ZoneFacilityKind.CropSprinkler when _zone != null =>
                    IndependentZoneHelper.FindSprinklerTileForZone(farm, _zone, itemObj, _skippedDeployTiles),
                ZoneFacilityKind.ZoneChest when _zone != null =>
                    IndependentZoneHelper.FindZoneChestTile(farm, _zone, itemObj, _skippedDeployTiles),
                ZoneFacilityKind.FarmTapper =>
                    IndependentZoneHelper.FindBestTappableTreeOnFarm(farm, _zone?.GetBrewCenter() ?? Game1.player.TilePoint, _skippedDeployTiles),
                _ => null
            };

            if (!spot.HasValue)
            {
                _phase = Phase.Done;
                return TaskTickResult.Running();
            }

            _deployTile = spot.Value;
            _pathStarted = false;
        }

        Point target = _deployTile.Value;
        if (!TilePathfinder.IsAdjacent(Game1.player.TilePoint, target))
        {
            if (!_pathStarted || !ctx.Pathfinder.IsActive)
            {
                _pathStarted = true;
                if (!ctx.Pathfinder.StartPath(farm, target, adjacentOnly: true))
                {
                    _skippedDeployTiles.Add(target);
                    _deployTile = null;
                    _pathStarted = false;
                    return TaskTickResult.Running();
                }
            }
            if (ctx.Pathfinder.TickFollow(ctx.Player) == PathFollowStatus.StuckOrUnreachable)
            {
                _skippedDeployTiles.Add(target);
                _deployTile = null;
                _pathStarted = false;
            }
            return TaskTickResult.Running();
        }

        ctx.Pathfinder.Clear(ctx.Player);
        ctx.Player.SelectToolSlot(slot);
        ctx.Player.FaceTile(target);

        if (Game1.player.ActiveObject is SObject heldObj)
        {
            bool placed = heldObj.placementAction(farm, target.X * Game1.tileSize, target.Y * Game1.tileSize, Game1.player);
            if (placed)
            {
                Game1.player.reduceActiveItemByOne();
                _deployedCount++;

                // If we deployed a Chest in the independent zone and no CropChest is bound yet -> tint green & register as CropChest!
                if (kind == ZoneFacilityKind.ZoneChest &&
                    farm.objects.TryGetValue(new Vector2(target.X, target.Y), out SObject? placedObj) &&
                    placedObj is Chest placedChest)
                {
                    if (ctx.Memory.GetCropChest() == null)
                    {
                        placedChest.playerChoiceColor.Value = new Color(85, 200, 90);
                        ctx.Memory.SetCropChest(farm.NameOrUniqueName, target);
                    }
                    else
                    {
                        placedChest.playerChoiceColor.Value = new Color(220, 165, 70);
                    }
                }

                ctx.Monitor.Log($"[CraftItemSkill] Deployed {_displayNameZh} ({kind}) to Farm({target.X},{target.Y}).", LogLevel.Info);
            }
            else
            {
                _skippedDeployTiles.Add(target);
            }
        }

        _deployTile = null;
        _pathStarted = false;
        _cooldownTicks = 14;
        return TaskTickResult.Running();
    }

    private TaskTickResult BuildFinalResult(BotContext ctx)
    {
        string whereTag = _usedWorkbench && _workbenchMap != null
            ? $"在{LocationGraph.FormatDisplayName(_workbenchMap)}工作台"
            : "通过随身面板(农场暂未发现工作台)";

        string deployText = string.Empty;
        ZoneFacilityKind kind = ClassifyZoneFacility(_resolvedRecipeName);
        if (_deployedCount > 0)
        {
            string zonePart = kind switch
            {
                ZoneFacilityKind.ArtisanWorkshopMachine => "独立工坊区",
                ZoneFacilityKind.CropScarecrow => "独立种植区边沿防乌鸦位",
                ZoneFacilityKind.CropSprinkler => "独立种植方阵灌溉格",
                ZoneFacilityKind.ZoneChest => "独立赚钱区通道旁",
                ZoneFacilityKind.FarmTapper => "农场成年橡树/树木上",
                _ => "独立赚钱区"
            };
            deployText = $"，并已自动匹配安放 {_deployedCount} 个到{zonePart}！";

            // Auto-register brewing schedule if we just crafted & deployed artisan wine/mayo/preserve machines!
            if (_resolvedRecipeName != null && ArtisanBrewRecipes.Contains(_resolvedRecipeName))
            {
                DailyScheduleHelper.AddPresetToSchedule(ctx.Memory, DailyScheduleHelper.IdBrewing, out _);
                deployText += "（已自动联动每日酿酒/加工日程）";
            }
        }
        else if (_deployToMoneyZone && kind != ZoneFacilityKind.KeepInBag)
        {
            deployText = "（已保存在背包，独立赚钱区暂无更多合适空位）";
        }

        string shortfall = !string.IsNullOrEmpty(_shortfallNote) ? $"；{_shortfallNote}" : string.Empty;
        return TaskTickResult.Completed($"已{whereTag}合成【{_displayNameZh}】x{_craftedCount}{deployText}{shortfall}");
    }

    private int CraftBatchWithContainers(CraftingRecipe recipe, int maxCount, List<IInventory>? containers, BotContext ctx)
    {
        Farmer p = Game1.player;
        int crafted = 0;

        for (int i = 0; i < maxCount; i++)
        {
            IList<Item>? extraItems = FlattenContainers(containers);
            if (!recipe.doesFarmerHaveIngredientsInInventory(extraItems))
                break;

            Item output = recipe.createItem();
            if (!p.couldInventoryAcceptThisItem(output))
                break;

            recipe.consumeIngredients(containers);
            p.addItemToInventoryBool(output);
            Game1.stats.checkForCraftingAchievements();
            crafted++;
        }

        if (crafted > 0)
            ctx.Monitor.Log($"[CraftItemSkill] Crafted {recipe.name} x{crafted} (workbenchContainers={containers?.Count ?? 0}).", LogLevel.Info);

        return crafted;
    }

    private static List<Item>? FlattenContainers(List<IInventory>? containers)
    {
        if (containers == null || containers.Count == 0)
            return null;

        var items = new List<Item>(64);
        foreach (IInventory inv in containers)
        {
            if (inv == null) continue;
            for (int i = 0; i < inv.Count; i++)
            {
                if (inv[i] is Item it)
                    items.Add(it);
            }
        }
        return items;
    }

    private bool ShouldDeployCraftedItem()
    {
        if (!_deployToMoneyZone || _craftedCount <= 0)
            return false;
        return ClassifyZoneFacility(_resolvedRecipeName) != ZoneFacilityKind.KeepInBag;
    }

    private int FindCraftedItemSlotInBag()
    {
        if (_recipe == null || Game1.player == null)
            return -1;

        Item probe = _recipe.createItem();
        for (int i = 0; i < Game1.player.Items.Count; i++)
        {
            Item? it = Game1.player.Items[i];
            if (it != null && string.Equals(it.QualifiedItemId, probe.QualifiedItemId, StringComparison.OrdinalIgnoreCase))
                return i;
        }
        return -1;
    }

    // === Public Static Helpers (reusable by BrewingSkill & EquipMoneyZoneSkill!) ===

    public static ZoneFacilityKind ClassifyZoneFacility(string? recipeName)
    {
        if (string.IsNullOrWhiteSpace(recipeName))
            return ZoneFacilityKind.KeepInBag;

        if (WorkshopMachineRecipes.Contains(recipeName))
            return ZoneFacilityKind.ArtisanWorkshopMachine;
        if (recipeName.Equals("Scarecrow", StringComparison.OrdinalIgnoreCase) || recipeName.Equals("Deluxe Scarecrow", StringComparison.OrdinalIgnoreCase))
            return ZoneFacilityKind.CropScarecrow;
        if (recipeName.Contains("Sprinkler", StringComparison.OrdinalIgnoreCase))
            return ZoneFacilityKind.CropSprinkler;
        if (recipeName.Equals("Chest", StringComparison.OrdinalIgnoreCase) || recipeName.Equals("Big Chest", StringComparison.OrdinalIgnoreCase) || recipeName.Equals("Stone Chest", StringComparison.OrdinalIgnoreCase))
            return ZoneFacilityKind.ZoneChest;
        if (recipeName.Equals("Tapper", StringComparison.OrdinalIgnoreCase) || recipeName.Equals("Heavy Tapper", StringComparison.OrdinalIgnoreCase))
            return ZoneFacilityKind.FarmTapper;

        return ZoneFacilityKind.KeepInBag;
    }

    public static string? ResolveRecipeKey(string query)
    {
        if (string.IsNullOrWhiteSpace(query))
            return null;

        string q = query.Trim();
        if (ChineseAliasToRecipe.TryGetValue(q, out string? aliasMatch) && CraftingRecipe.craftingRecipes.ContainsKey(aliasMatch))
            return aliasMatch;

        // Exact key match (case-insensitive)
        foreach (string key in CraftingRecipe.craftingRecipes.Keys)
        {
            if (key.Equals(q, StringComparison.OrdinalIgnoreCase))
                return key;
        }

        // Dynamic localized DisplayName match across all Stardew Valley 1.6 crafting recipes!
        string? partialKey = null;
        foreach (string key in CraftingRecipe.craftingRecipes.Keys)
        {
            try
            {
                var r = new CraftingRecipe(key, isCookingRecipe: false);
                string disp = r.DisplayName ?? string.Empty;
                if (disp.Equals(q, StringComparison.OrdinalIgnoreCase))
                    return key;
                if (partialKey == null &&
                    (disp.Contains(q, StringComparison.OrdinalIgnoreCase) || key.Contains(q, StringComparison.OrdinalIgnoreCase)))
                {
                    partialKey = key;
                }
            }
            catch { }
        }

        return partialKey;
    }

    /// <summary>
    /// Searches Farm, all Sheds, AI's Cabin, and Main FarmHouse for the best Workbench ("(BC)208"),
    /// strongly preferring the Workbench with the most 3x3 adjacent material chests!
    /// </summary>
    public static bool FindBestWorkbench(WorkerMemory memory, out string bestMapName, out Point bestTile, out int bestLinkedChests)
    {
        bestMapName = string.Empty;
        bestTile = Point.Zero;
        bestLinkedChests = -1;

        ChestRef? toolChest = memory.GetPersonalToolChest();
        var locationsToScan = CollectStorageLocations();
        int bestScore = int.MinValue;

        foreach (GameLocation loc in locationsToScan)
        {
            foreach (var kv in loc.objects.Pairs)
            {
                if (kv.Value is not Workbench && kv.Value?.QualifiedItemId != "(BC)208")
                    continue;

                Point wbTile = kv.Key.ToPoint();
                int linked = CountLinked3x3Chests(loc, wbTile, toolChest);
                int sameMapBonus = string.Equals(loc.NameOrUniqueName, Game1.currentLocation?.NameOrUniqueName, StringComparison.OrdinalIgnoreCase) ? 5 : 0;
                int score = linked * 20 + sameMapBonus;
                if (score > bestScore)
                {
                    bestScore = score;
                    bestMapName = loc.NameOrUniqueName;
                    bestTile = wbTile;
                    bestLinkedChests = linked;
                }
            }
        }

        return !string.IsNullOrEmpty(bestMapName);
    }

    private static List<GameLocation> CollectStorageLocations()
    {
        var list = new List<GameLocation>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryAdd(GameLocation? loc)
        {
            if (loc != null && seen.Add(loc.NameOrUniqueName))
                list.Add(loc);
        }

        TryAdd(Game1.currentLocation);
        Farm? farm = Game1.getFarm();
        TryAdd(farm);

        if (farm?.buildings != null)
        {
            foreach (Building b in farm.buildings)
            {
                if (b?.indoors?.Value != null &&
                    (b.indoors.Value.NameOrUniqueName.Contains("Shed", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(b.indoors.Value.NameOrUniqueName, LocationGraph.GetPlayerHomeLocationName(), StringComparison.OrdinalIgnoreCase)))
                {
                    TryAdd(b.indoors.Value);
                }
            }
        }

        TryAdd(Game1.getLocationFromName(LocationGraph.GetPlayerHomeLocationName()));
        TryAdd(Game1.getLocationFromName("FarmHouse"));
        return list;
    }

    private static int CountLinked3x3Chests(GameLocation loc, Point wbTile, ChestRef? toolChest)
    {
        int count = 0;
        for (int dx = -1; dx <= 1; dx++)
        {
            for (int dy = -1; dy <= 1; dy++)
            {
                if (dx == 0 && dy == 0) continue;
                Point t = new(wbTile.X + dx, wbTile.Y + dy);
                if (toolChest != null && toolChest.Matches(loc.NameOrUniqueName, t))
                    continue;
                if (loc.objects.TryGetValue(new Vector2(t.X, t.Y), out SObject? o) && o is Chest c && c.playerChest.Value)
                    count++;
            }
        }
        return count;
    }

    private static Dictionary<string, int> CalculateMissingIngredients(
        CraftingRecipe recipe,
        int craftsNeeded,
        string? wbMapName,
        Point? wbTile,
        WorkerMemory memory)
    {
        var missing = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        if (Game1.player == null || craftsNeeded <= 0)
            return missing;

        var linkedChests = new List<Chest>();
        if (!string.IsNullOrEmpty(wbMapName) && wbTile.HasValue)
        {
            GameLocation? wbLoc = Game1.getLocationFromName(wbMapName);
            ChestRef? toolChest = memory.GetPersonalToolChest();
            if (wbLoc != null)
            {
                for (int dx = -1; dx <= 1; dx++)
                {
                    for (int dy = -1; dy <= 1; dy++)
                    {
                        if (dx == 0 && dy == 0) continue;
                        Point t = new(wbTile.Value.X + dx, wbTile.Value.Y + dy);
                        if (toolChest != null && toolChest.Matches(wbLoc.NameOrUniqueName, t))
                            continue;
                        if (wbLoc.objects.TryGetValue(new Vector2(t.X, t.Y), out SObject? o) && o is Chest c && c.playerChest.Value)
                            linkedChests.Add(c);
                    }
                }
            }
        }

        foreach (var kv in recipe.recipeList)
        {
            string ingId = kv.Key;
            int totalReq = kv.Value * craftsNeeded;
            int have = CountIngredientInInventory(Game1.player.Items, ingId);

            foreach (Chest c in linkedChests)
                have += CountIngredientInInventory(c.GetItemsForPlayer(), ingId);

            if (have < totalReq)
                missing[ingId] = totalReq - have;
        }

        return missing;
    }

    private static bool FindNextChestWithMissingIngredients(
        Dictionary<string, int> missing,
        string? wbMapName,
        Point? wbTile,
        WorkerMemory memory,
        HashSet<string> visitedChests,
        out string bestMap,
        out Point bestTile)
    {
        bestMap = string.Empty;
        bestTile = Point.Zero;
        int bestScore = int.MaxValue;
        ChestRef? toolChest = memory.GetPersonalToolChest();
        Point myTile = Game1.player?.TilePoint ?? Point.Zero;
        string curMap = Game1.currentLocation?.NameOrUniqueName ?? string.Empty;

        foreach (GameLocation loc in CollectStorageLocations())
        {
            string locName = loc.NameOrUniqueName;
            foreach (var kv in loc.objects.Pairs)
            {
                if (kv.Value is not Chest c || !c.playerChest.Value)
                    continue;

                Point tile = kv.Key.ToPoint();
                if (toolChest != null && toolChest.Matches(locName, tile))
                    continue;

                // Skip chests already touching the target Workbench 3x3 (Workbench uses them automatically!)
                if (!string.IsNullOrEmpty(wbMapName) && wbTile.HasValue &&
                    string.Equals(locName, wbMapName, StringComparison.OrdinalIgnoreCase) &&
                    Math.Max(Math.Abs(tile.X - wbTile.Value.X), Math.Abs(tile.Y - wbTile.Value.Y)) <= 1)
                {
                    continue;
                }

                string key = $"{locName}:{tile.X},{tile.Y}";
                if (visitedChests.Contains(key))
                    continue;

                bool hasAnyMissing = false;
                foreach (var req in missing)
                {
                    if (CountIngredientInInventory(c.GetItemsForPlayer(), req.Key) > 0)
                    {
                        hasAnyMissing = true;
                        break;
                    }
                }
                if (!hasAnyMissing)
                    continue;

                int mapPenalty = string.Equals(locName, curMap, StringComparison.OrdinalIgnoreCase) ? 0 : 100;
                int dist = Math.Abs(tile.X - myTile.X) + Math.Abs(tile.Y - myTile.Y);
                int score = mapPenalty + dist;
                if (score < bestScore)
                {
                    bestScore = score;
                    bestMap = locName;
                    bestTile = tile;
                }
            }
        }

        return !string.IsNullOrEmpty(bestMap);
    }

    private static void PullMissingFromChestSafely(Chest chest, Dictionary<string, int> missing)
    {
        Farmer? p = Game1.player;
        if (p == null || missing.Count == 0)
            return;

        var remaining = new Dictionary<string, int>(missing, StringComparer.OrdinalIgnoreCase);
        var mutex = chest.GetMutex();
        mutex.RequestLock(() =>
        {
            try
            {
                for (int i = chest.Items.Count - 1; i >= 0; i--)
                {
                    Item? it = chest.Items[i];
                    if (it == null) continue;

                    string? matchedReqKey = null;
                    foreach (var req in remaining)
                    {
                        if (req.Value > 0 && ItemMatchesIngredientKey(it, req.Key))
                        {
                            matchedReqKey = req.Key;
                            break;
                        }
                    }

                    if (matchedReqKey == null)
                        continue;

                    int want = remaining[matchedReqKey];
                    int take = Math.Min(want, it.Stack);
                    if (take <= 0) continue;

                    Item moved = it.getOne();
                    moved.Stack = take;
                    if (p.addItemToInventoryBool(moved))
                    {
                        if (take >= it.Stack)
                            chest.Items[i] = null;
                        else
                            it.Stack -= take;
                        remaining[matchedReqKey] = want - take;
                    }
                }
                chest.clearNulls();
            }
            finally
            {
                mutex.ReleaseLock();
            }
        });
    }

    private static int CountIngredientInInventory(IList<Item?> items, string ingredientKey)
    {
        int sum = 0;
        for (int i = 0; i < items.Count; i++)
        {
            Item? it = items[i];
            if (it != null && ItemMatchesIngredientKey(it, ingredientKey))
                sum += it.Stack;
        }
        return sum;
    }

    private static bool ItemMatchesIngredientKey(Item item, string ingredientKey)
    {
        if (string.Equals(item.ItemId, ingredientKey, StringComparison.OrdinalIgnoreCase))
            return true;

        // Stardew negative category IDs in recipes (e.g., -4 Fish, -5 Egg, -6 Milk, -777 Wild Seeds)
        if (int.TryParse(ingredientKey, out int catNum) && catNum < 0)
            return item.Category == catNum;

        return false;
    }

    private static IBotTask? CreateAutoGatherTaskForIngredient(string ingredientId, int missingAmount, out string labelZh)
    {
        int qty = Math.Clamp(missingAmount, 1, 150);
        switch (ingredientId)
        {
            case "388":
                labelZh = "木头";
                return new GatherSkill("wood", qty, "Farm");
            case "390":
                labelZh = "石头";
                return new GatherSkill("stone", qty, "Farm");
            case "771":
                labelZh = "纤维";
                return new GatherSkill("fiber", qty, "Farm");
            case "709":
                labelZh = "硬木";
                return new GatherSkill("hardwood", Math.Min(qty, 40), "Woods");
            case "378":
                labelZh = "铜矿";
                return new MineSkill("copper", 0, qty);
            case "380":
                labelZh = "铁矿";
                return new MineSkill("iron", 0, qty);
            case "384":
                labelZh = "金矿";
                return new MineSkill("gold", 0, qty);
            case "382":
                labelZh = "煤炭";
                return new MineSkill("coal", 0, qty);
            case "80":
                labelZh = "石英";
                return new MineSkill("quartz", 0, qty);
            default:
                labelZh = ResolveIngredientNameZh(ingredientId);
                return null;
        }
    }

    private static string FormatMissingList(Dictionary<string, int> missing)
    {
        return string.Join("、", missing.Select(kv => $"{ResolveIngredientNameZh(kv.Key)} x{kv.Value}"));
    }

    private static string BuildMaterialAdvice(Dictionary<string, int> missing)
    {
        var hints = new List<string>();
        if (missing.ContainsKey("725"))
            hints.Add("缺橡树树脂可先发「a 合成 树液采集器」挂到农场橡树上自动产树脂");
        if (missing.ContainsKey("334") || missing.ContainsKey("335") || missing.ContainsKey("336"))
            hints.Add("金属锭需用矿石+煤在熔炉烧制");
        if (missing.ContainsKey("787"))
            hints.Add("电池组需避雷针在雷雨天蓄电获取");
        return hints.Count > 0 ? $"（提示：{string.Join("；", hints)}）" : string.Empty;
    }

    private static string ResolveIngredientNameZh(string ingredientId)
    {
        try
        {
            if (int.TryParse(ingredientId, out int cat) && cat < 0)
            {
                return cat switch
                {
                    -4 => "任意鱼类",
                    -5 => "任意蛋类",
                    -6 => "任意奶类",
                    -75 => "任意蔬菜",
                    -79 => "任意水果",
                    _ => $"分类({ingredientId})"
                };
            }

            var data = ItemRegistry.GetData("(O)" + ingredientId);
            if (data != null && !string.IsNullOrWhiteSpace(data.DisplayName))
                return data.DisplayName;
        }
        catch { }
        return ingredientId;
    }

    private static string TryGetRecipeDisplayName(string recipeKey)
    {
        try
        {
            var r = new CraftingRecipe(recipeKey, isCookingRecipe: false);
            if (!string.IsNullOrWhiteSpace(r.DisplayName))
                return r.DisplayName;
        }
        catch { }
        return recipeKey;
    }

    private static string GetUnlockHint(string recipeKey) => recipeKey switch
    {
        "Keg" => "（需要耕种 Lv8 解锁小桶）",
        "Preserves Jar" => "（需要耕种 Lv4 解锁腌菜桶）",
        "Mayonnaise Machine" => "（需要耕种 Lv2 解锁蛋黄酱机）",
        "Cheese Press" => "（需要耕种 Lv6 解锁芝士压榨机）",
        "Quality Sprinkler" => "（需要耕种 Lv6 解锁优质洒水器）",
        "Iridium Sprinkler" => "（需要耕种 Lv9 解锁铱制洒水器）",
        "Tapper" => "（需要采集 Lv4 解锁树液采集器）",
        "Dehydrator" => "（需在皮埃尔杂货店购买烘干机配方）",
        _ => "（请提升对应技能等级或向NPC购买配方）"
    };
}

/// <summary>
/// Smart Money-Zone Equipment Matcher ("独立赚钱区智能配齐"):
/// Inspects the AI's independent working zone + unlocked crafting recipes, identifies the highest-impact
/// missing facilities (Scarecrow -> Sprinklers -> Dedicated Crop Chest -> Keg/Preserves/Mayonnaise/Cheese/Dehydrator -> Tapper),
/// and dispatches <see cref="CraftItemSkill"/> to gather materials, craft at the Workbench, and deploy everything neatly!
/// </summary>
public sealed class EquipMoneyZoneSkill : IBotTask
{
    private readonly int _targetMachines;
    private readonly int _targetSprinklers;
    private TravelToLocationTask? _travel;

    public string Name => "EquipMoneyZone";
    public string Summary => "扫描独立赚钱区缺口并在工作台自动寻料合成配齐设施";

    public EquipMoneyZoneSkill(int targetMachines = 4, int targetSprinklers = 4)
    {
        _targetMachines = Math.Clamp(targetMachines, 1, 16);
        _targetSprinklers = Math.Clamp(targetSprinklers, 1, 8);
    }

    public TaskTickResult Tick(BotContext ctx)
    {
        if (Game1.player == null || Game1.currentLocation == null || Game1.isWarping || Game1.globalFade || Game1.eventUp)
            return TaskTickResult.Running();

        Farm? farm = Game1.getFarm();
        if (farm == null)
            return TaskTickResult.Failed("农场地图不可用");

        if (!string.Equals(Game1.currentLocation.NameOrUniqueName, "Farm", StringComparison.OrdinalIgnoreCase))
        {
            _travel ??= new TravelToLocationTask("Farm");
            TaskTickResult nav = _travel.Tick(ctx);
            if (nav.State == TaskTickState.Failed)
                return TaskTickResult.Failed($"回农场检查独立赚钱区失败: {nav.Message}");
            return TaskTickResult.Running();
        }

        _travel = null;
        FarmZoneArea? zone = IndependentZoneHelper.EnsureIndependentZone(farm, ctx.Memory, ctx.Monitor);
        if (zone == null)
            return TaskTickResult.Failed("暂未划定独立赚钱区，请站到空地发 a 设独立区 后再配齐设施");

        var queue = new List<(IBotTask Task, SavedPlanStep? Spec)>();
        var plannedLabels = new List<string>();
        Farmer p = Game1.player;

        // 1. Scarecrow protecting the independent crop plot (Farming Lv1 -> prevents crow crop loss!)
        if (!IndependentZoneHelper.HasScarecrowCoveringZone(farm, zone) && p.craftingRecipes.ContainsKey("Scarecrow"))
        {
            queue.Add((new CraftItemSkill("Scarecrow", 1, deployToMoneyZone: true), null));
            plannedLabels.Add("稻草人x1(种植区防乌鸦)");
        }

        // 2. Dedicated Crop Chest right beside our independent zone if none is bound yet
        if (ctx.Memory.GetCropChest() == null && p.craftingRecipes.ContainsKey("Chest"))
        {
            queue.Add((new CraftItemSkill("Chest", 1, deployToMoneyZone: true), null));
            plannedLabels.Add("专属作物箱x1(独立区旁)");
        }

        // 3. Best unlocked Sprinkler for the independent crop plot (Iridium -> Quality)
        int curSprinklers = IndependentZoneHelper.CountSprinklersInZone(farm, zone);
        if (p.craftingRecipes.ContainsKey("Iridium Sprinkler") && curSprinklers < 1)
        {
            queue.Add((new CraftItemSkill("Iridium Sprinkler", 1, deployToMoneyZone: true), null));
            plannedLabels.Add("铱制洒水器x1(5x5全覆盖)");
        }
        else if (p.craftingRecipes.ContainsKey("Quality Sprinkler") && curSprinklers < _targetSprinklers)
        {
            int add = Math.Min(2, _targetSprinklers - curSprinklers);
            queue.Add((new CraftItemSkill("Quality Sprinkler", add, deployToMoneyZone: true), null));
            plannedLabels.Add($"优质洒水器x{add}(种植区自动浇水)");
        }

        // 4. Artisan Brewing/Processing machines in the independent workshop!
        int curMachines = CountZoneWorkshopMachines(farm, zone);
        if (curMachines < _targetMachines)
        {
            int addMachines = Math.Min(2, _targetMachines - curMachines);
            string? bestMachine = PickBestUnlockedMachineRecipe(p);
            if (!string.IsNullOrEmpty(bestMachine))
            {
                queue.Add((new CraftItemSkill(bestMachine, addMachines, deployToMoneyZone: true), null));
                plannedLabels.Add($"{bestMachine}x{addMachines}(独立工坊区)");
            }
        }

        // 5. Tapper on Oak trees if unlocked and fewer than 2 tapped trees exist (fuels Keg Oak Resin!)
        if (p.craftingRecipes.ContainsKey("Tapper") && CountTappedTreesOnFarm(farm) < 2)
        {
            queue.Add((new CraftItemSkill("Tapper", 1, deployToMoneyZone: true), null));
            plannedLabels.Add("树液采集器x1(挂橡树产橡树树脂)");
        }

        if (queue.Count == 0)
            return TaskTickResult.Completed($"独立赚钱区({zone.OriginX},{zone.OriginY})当前已解锁的核心设施均已配齐！");

        ctx.Tasks.EnqueueRange(queue, ctx);
        return TaskTickResult.Completed($"已为独立赚钱区规划配套合成：{string.Join(" -> ", plannedLabels)}，现在去工作台找料开造！");
    }

    private static string? PickBestUnlockedMachineRecipe(Farmer p)
    {
        if (p.craftingRecipes.ContainsKey("Keg")) return "Keg";
        if (DailyScheduleHelper.HasAnyAnimalHouseOnFarm() && p.craftingRecipes.ContainsKey("Mayonnaise Machine"))
            return "Mayonnaise Machine";
        if (p.craftingRecipes.ContainsKey("Preserves Jar")) return "Preserves Jar";
        if (p.craftingRecipes.ContainsKey("Mayonnaise Machine")) return "Mayonnaise Machine";
        if (p.craftingRecipes.ContainsKey("Cheese Press")) return "Cheese Press";
        if (p.craftingRecipes.ContainsKey("Dehydrator")) return "Dehydrator";
        return null;
    }

    private static int CountZoneWorkshopMachines(Farm farm, FarmZoneArea zone)
    {
        int count = 0;
        foreach (var kv in farm.objects.Pairs)
        {
            SObject? o = kv.Value;
            if (o != null && o.bigCraftable.Value && zone.ContainsBrewTile(kv.Key.ToPoint()))
                count++;
        }
        return count;
    }

    private static int CountTappedTreesOnFarm(Farm farm)
    {
        int count = 0;
        foreach (var kv in farm.terrainFeatures.Pairs)
        {
            if (kv.Value is Tree t && t.tapped.Value)
                count++;
        }
        return count;
    }
}
