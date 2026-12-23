using DeepSeekWorker.Core;
using DeepSeekWorker.Movement;
using Microsoft.Xna.Framework;
using StardewModdingAPI;
using StardewValley;
using StardewValley.Menus;

namespace DeepSeekWorker.Skills;

/// <summary>
/// Autonomous Blast-Fishing skill integrated with BlastFishing mod ("Liuwulin.BlastFishing"):
/// 1. Buying Water Mines at Willy's FishShop (minimum 30 per purchase; ALWAYS asks player permission via SpendingGuard first!).
/// 2. Multi-environment water touring (Mountain lake, Beach ocean, Forest river, Town river) or single-map targeting.
/// 3. Throwing Water Mines legitimately through BlastFishing's native TryThrowExplosive(waterTile) so multiplayer
///    visuals, mine consumption, fish rain, highlights, and fishing XP all work natively.
/// 4. Waiting for detonation + full fish rain landing, then systematically walking around to pick up ALL dropped fish/loot!
///    - Smart stack-aware inventory check (only detours to chests when remaining drops truly cannot fit/stack).
///    - Strict retry cap: if a dropped fish/item cannot be picked up (e.g., stuck in water/fences), retries up to 2 times
///      then skips it cleanly without ever getting stuck!
/// </summary>
public sealed class BlastFishSkill : IBotTask
{
    public const int MinimumWaterMinePurchase = 30;
    private const int MaxPickupRetriesPerDebris = 2; // Initial attempt + 2 retries, then skip!
    private const float DebrisScanRadiusTiles = 26f;

    private enum Phase
    {
        CheckSupplies,
        TravelToFishShop,
        BuyAtWillyShop,
        EnsureWaterLocation,
        MoveToShore,
        ThrowWaterMine,
        WaitDetonationAndFishRain,
        PickupAllDroppedFish
    }

    private static readonly string[] MultiEnvironmentMaps =
    {
        "Mountain",
        "Beach",
        "Forest",
        "Town"
    };

    private static readonly Point[] CardinalDirs =
    {
        new(0, -1), // 0 = Up
        new(1, 0),  // 1 = Right
        new(0, 1),  // 2 = Down
        new(-1, 0)  // 3 = Left
    };

    private readonly string? _requestedLocation;
    private readonly bool _multiEnvironment;
    private readonly int _totalBlastsTarget;
    private readonly int _buyQuantity;
    private readonly bool _buyOnly;
    private readonly bool _approvedToBuy;

    private readonly Queue<(string MapName, int BlastsHere)> _environmentPlan = new();
    private readonly Dictionary<Debris, int> _pickupRetryCounts = new();
    private readonly HashSet<Debris> _skippedDebris = new();
    private readonly HashSet<Point> _badShoreSpots = new();

    private Phase _phase = Phase.CheckSupplies;
    private TravelToLocationTask? _travel;
    private string? _activeMap;
    private int _remainingBlastsInCurrentMap;
    private int _blastsCompleted;
    private int _waterMinesBought;
    private int _pickedUpCount;
    private int _skippedCount;

    private Point _shoreTile;
    private Point _waterTargetTile;
    private int _faceWaterDir = 2;
    private bool _pathStarted;
    private int _cooldownTicks;
    private int _waitTicks;
    private int _postRainSettleTicks;
    private int _throwAttempts;
    private int _shopInteractAttempts;
    private bool _chestDetourAttempted;

    private Debris? _activeDebris;
    private Point _activeDebrisTile;
    private int _pickupApproachTicks;
    private bool _debrisPathStarted;

    public string Name => "BlastFish";
    public string Summary => _buyOnly
        ? $"去渔夫威利店购买 {_buyQuantity} 个炸鱼水雷"
        : (_multiEnvironment
            ? $"多环境炸鱼并捡鱼 x{_totalBlastsTarget} 颗水雷"
            : $"去{LocationGraph.FormatDisplayName(_requestedLocation!)}炸鱼并捡鱼 x{_totalBlastsTarget} 颗水雷");

    public BlastFishSkill(
        string? location = null,
        int blastCount = 4,
        int buyQuantity = MinimumWaterMinePurchase,
        bool buyOnly = false,
        bool approvedToBuy = false)
    {
        string? trimmed = string.IsNullOrWhiteSpace(location) ? null : location.Trim();
        _multiEnvironment = string.IsNullOrEmpty(trimmed) ||
            trimmed.Equals("multi", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("all", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Contains("多环境") || trimmed.Contains("全");

        _requestedLocation = _multiEnvironment ? null : LocationGraph.ResolveLocationName(trimmed!);
        _totalBlastsTarget = Math.Clamp(blastCount, 1, 60);
        _buyQuantity = Math.Max(MinimumWaterMinePurchase, buyQuantity);
        _buyOnly = buyOnly;
        _approvedToBuy = approvedToBuy;

        BuildEnvironmentPlan();
    }

    public TaskTickResult Tick(BotContext ctx)
    {
        if (Game1.player == null || Game1.currentLocation == null || Game1.isWarping || Game1.globalFade || Game1.eventUp)
            return TaskTickResult.Running();

        if (Game1.player.UsingTool)
            return TaskTickResult.Running();

        if (_cooldownTicks > 0)
        {
            _cooldownTicks--;
            return TaskTickResult.Running();
        }

        switch (_phase)
        {
            case Phase.CheckSupplies:
                return TickCheckSupplies(ctx);

            case Phase.TravelToFishShop:
                return TickTravelToFishShop(ctx);

            case Phase.BuyAtWillyShop:
                return TickBuyAtWillyShop(ctx);

            case Phase.EnsureWaterLocation:
                return TickEnsureWaterLocation(ctx);

            case Phase.MoveToShore:
                return TickMoveToShore(ctx);

            case Phase.ThrowWaterMine:
                return TickThrowWaterMine(ctx);

            case Phase.WaitDetonationAndFishRain:
                return TickWaitDetonationAndFishRain(ctx);

            case Phase.PickupAllDroppedFish:
                return TickPickupAllDroppedFish(ctx);
        }

        return TaskTickResult.Running();
    }

    public void OnSuspend(BotContext ctx)
    {
        _pathStarted = false;
        _debrisPathStarted = false;
        _travel?.OnSuspend(ctx);
        ctx.Pathfinder.Clear(ctx.Player);
    }

    private void BuildEnvironmentPlan()
    {
        _environmentPlan.Clear();

        if (!_multiEnvironment && !string.IsNullOrEmpty(_requestedLocation))
        {
            _environmentPlan.Enqueue((_requestedLocation, _totalBlastsTarget));
            return;
        }

        // Order multi-environment water maps starting with current outdoor water map (if any) to save travel time!
        var ordered = new List<string>();
        string? cur = Game1.currentLocation?.NameOrUniqueName;
        if (!string.IsNullOrEmpty(cur) && MultiEnvironmentMaps.Contains(cur, StringComparer.OrdinalIgnoreCase))
            ordered.Add(cur);

        foreach (string m in MultiEnvironmentMaps)
        {
            if (!ordered.Contains(m, StringComparer.OrdinalIgnoreCase))
                ordered.Add(m);
        }

        int envCount = Math.Min(ordered.Count, _totalBlastsTarget);
        int basePerEnv = _totalBlastsTarget / envCount;
        int extra = _totalBlastsTarget % envCount;

        for (int i = 0; i < envCount; i++)
        {
            int countHere = basePerEnv + (i < extra ? 1 : 0);
            if (countHere > 0)
                _environmentPlan.Enqueue((ordered[i], countHere));
        }
    }

    private TaskTickResult TickCheckSupplies(BotContext ctx)
    {
        if (!BlastFishingBridge.IsInstalled)
        {
            return TaskTickResult.Failed(
                "未检测到 BlastFishing 炸鱼 Mod，无法使用炸鱼水雷！请确认 Mods 文件夹内已启用 BlastFishing。");
        }

        int haveMines = CountWaterMinesInInventory();

        // Need to buy water mines if buyOnly OR we don't have enough to start (0 mines)
        if (!_buyOnly && haveMines > 0 && !_approvedToBuy)
        {
            ctx.Monitor.Log($"[BlastFishSkill] Carrying {haveMines} Water Mines -> starting blast fishing directly.", LogLevel.Info);
            _phase = Phase.EnsureWaterLocation;
            return TaskTickResult.Running();
        }

        // Already approved to buy -> head straight to Willy's FishShop!
        if (_approvedToBuy)
        {
            _phase = Phase.TravelToFishShop;
            return TaskTickResult.Running();
        }

        // Check Willy's FishShop hours (9:00 - 17:00; closed Saturday unless Community Center complete)
        string pfx = ctx.Config.TriggerPrefix;
        bool isSaturday = string.Equals(Game1.shortDayNameFromDayOfSeason(Game1.dayOfMonth), "Sat", StringComparison.OrdinalIgnoreCase);
        bool ccDone = Game1.MasterPlayer?.mailReceived?.Contains("ccIsComplete") ?? false;
        if (isSaturday && !ccDone && !Game1.isRaining)
        {
            return TaskTickResult.Failed(
                $"今天周六天晴，威利渔具店不开门（除非下雨或完成社区中心）。人工介入建议：① 明天 9:00-17:00 再发 {pfx} 买水雷；② 或先给我一些现成水雷直接发 {pfx} 炸鱼。");
        }

        if (Game1.timeOfDay < 900 || Game1.timeOfDay >= 1650)
        {
            return TaskTickResult.Failed(
                $"威利渔具店营业时间为 09:00-17:00（现在 {Game1.timeOfDay / 100:D2}:{Game1.timeOfDay % 100:D2}），暂无法买水雷；请在营业时间再发 {pfx} 买水雷 或 {pfx} 炸鱼。");
        }

        int unitPrice = BlastFishingBridge.GetWaterMinePrice();
        int qty = Math.Max(MinimumWaterMinePurchase, _buyQuantity);
        int totalCost = qty * unitPrice;

        if (Game1.player.Money < totalCost)
        {
            int deficit = totalCost - Game1.player.Money;
            return TaskTickResult.Failed(
                $"买 {qty} 个炸鱼水雷需要 {totalCost:N0}g（单价 {unitPrice}g），但我目前只有 {Game1.player.Money:N0}g（还差 {deficit:N0}g）。" +
                $"建议步骤：① 发 {pfx} 赚钱 {totalCost} 让我先钓鱼/采集攒钱；② 凑够钱后再发 {pfx} 炸鱼！");
        }

        // Ensure we have room to hold water mines (stackable up to 999!)
        if (!InventoryHelper.CanAcceptItemId(BlastFishingBridge.WaterMineItemId))
        {
            if (!_chestDetourAttempted)
            {
                _chestDetourAttempted = true;
                ctx.Notify("背包满了且没有水雷堆叠格，我先回农场存一下箱子腾出 1 格再去买水雷！", false);
                ctx.Tasks.PushInterrupt(new ChestSkill(ctx.Config.PreferredChestMap), ctx);
                return TaskTickResult.Running();
            }
            return TaskTickResult.Failed("背包已满且无法腾出空位存放水雷，请先帮我清出 1 格背包。");
        }
        _chestDetourAttempted = false;

        // ALWAYS ask player spending permission before paying Willy!
        string purpose = _buyOnly
            ? $"去威利渔具店买 {qty} 个炸鱼水雷"
            : $"去威利渔具店买 {qty} 个炸鱼水雷并开始{(_multiEnvironment ? "多环境" : LocationGraph.FormatDisplayName(_requestedLocation!))}炸鱼";

        bool autoGo = ctx.Spending.RequestApproval(
            purpose: purpose,
            costGold: totalCost,
            resourceStatus: $"单价 {unitPrice}g × {qty} 个，当前金币 {Game1.player.Money:N0}g",
            createApprovedTask: () => new BlastFishSkill(
                location: _multiEnvironment ? "multi" : _requestedLocation,
                blastCount: _totalBlastsTarget,
                buyQuantity: qty,
                buyOnly: _buyOnly,
                approvedToBuy: true),
            ctx: ctx);

        return TaskTickResult.Completed(autoGo
            ? $"正在直接去威利店买 {qty} 个炸鱼水雷（{totalCost:N0}g）"
            : $"已发花钱请示（买 {qty} 个炸鱼水雷共 {totalCost:N0}g），等你回复 {pfx} 同意 就去买！");
    }

    private TaskTickResult TickTravelToFishShop(BotContext ctx)
    {
        if (!string.Equals(Game1.currentLocation.NameOrUniqueName, "FishShop", StringComparison.OrdinalIgnoreCase))
        {
            _travel ??= new TravelToLocationTask("FishShop");
            TaskTickResult nav = _travel.Tick(ctx);
            if (nav.State == TaskTickState.Failed)
                return TaskTickResult.Failed($"无法进入威利渔具店买水雷（{nav.Message}，请确认在 9:00-17:00 营业时间）");
            return TaskTickResult.Running();
        }

        _travel = null;
        _pathStarted = false;
        _shopInteractAttempts = 0;
        _phase = Phase.BuyAtWillyShop;
        return TaskTickResult.Running();
    }

    private TaskTickResult TickBuyAtWillyShop(BotContext ctx)
    {
        if (Game1.activeClickableMenu is ShopMenu shop)
        {
            int idx = FindWaterMineIndexInShop(shop);
            if (idx < 0)
            {
                shop.exitThisMenu(playSound: false);
                return TaskTickResult.Failed("威利商店列表里没找到炸鱼水雷，请检查 BlastFishing Mod 是否正常加载。");
            }

            int bought = ShopHelper.PurchaseFromShopMenu(shop, idx, _buyQuantity);
            shop.exitThisMenu(playSound: false);

            if (bought <= 0)
            {
                return TaskTickResult.Failed(
                    $"未能从威利商店买到炸鱼水雷（目前金币 {Game1.player.Money:N0}g，背包空位 {Game1.player.freeSpotsInInventory()}）。");
            }

            _waterMinesBought += bought;
            ctx.Monitor.Log($"[BlastFishSkill] Bought {bought} Water Mines from Willy's FishShop!", LogLevel.Info);

            if (_buyOnly)
                return TaskTickResult.Completed($"已在威利渔具店买了 {bought} 个炸鱼水雷（背包现有 {CountWaterMinesInInventory()} 个）！");

            ctx.Notify($"已买好 {bought} 个炸鱼水雷！现在出发去{(_multiEnvironment ? "多环境水域" : LocationGraph.FormatDisplayName(_requestedLocation!))}炸鱼~", false);
            _phase = Phase.EnsureWaterLocation;
            _cooldownTicks = 15;
            return TaskTickResult.Running();
        }

        GameLocation loc = Game1.currentLocation;
        Point counter = ShopHelper.FindCounterTile(loc, "fishshop");
        if (!TilePathfinder.IsAdjacent(Game1.player.TilePoint, counter))
        {
            if (!_pathStarted)
            {
                _pathStarted = true;
                if (!ctx.Pathfinder.StartPath(loc, counter, adjacentOnly: true))
                    return TaskTickResult.Failed("威利渔具店内无法走到柜台前");
            }

            if (ctx.Pathfinder.TickFollow(ctx.Player) == PathFollowStatus.StuckOrUnreachable)
            {
                _pathStarted = false;
                return TaskTickResult.Failed("前往威利柜台受阻");
            }
            return TaskTickResult.Running();
        }

        ctx.Pathfinder.Clear(ctx.Player);
        _shopInteractAttempts++;
        if (_shopInteractAttempts > 6)
            return TaskTickResult.Failed("威利不在柜台后面（可能出门钓鱼或已打烊），稍后再来买水雷吧。");

        ShopHelper.TryInteractShopCounter(ctx.Player, loc, counter);
        _cooldownTicks = 30;
        return TaskTickResult.Running();
    }

    private TaskTickResult TickEnsureWaterLocation(BotContext ctx)
    {
        if (CountWaterMinesInInventory() <= 0)
        {
            if (_blastsCompleted > 0)
                return BuildCompletionResult("背包里的炸鱼水雷用完啦");

            return TaskTickResult.Failed("背包里没有炸鱼水雷，无法继续炸鱼");
        }

        if (_blastsCompleted >= _totalBlastsTarget)
            return BuildCompletionResult("本轮炸鱼任务完成");

        if (string.IsNullOrEmpty(_activeMap) || _remainingBlastsInCurrentMap <= 0)
        {
            if (_environmentPlan.Count == 0)
                return BuildCompletionResult("多环境炸鱼巡游完成");

            var next = _environmentPlan.Dequeue();
            _activeMap = next.MapName;
            _remainingBlastsInCurrentMap = next.BlastsHere;
            _badShoreSpots.Clear();
            _travel = null;
            _pathStarted = false;

            if (_multiEnvironment && _blastsCompleted > 0)
                ctx.Notify($"切换水域环境：前往{LocationGraph.FormatDisplayName(_activeMap)}继续炸鱼！", false);
        }

        if (!string.Equals(Game1.currentLocation.NameOrUniqueName, _activeMap, StringComparison.OrdinalIgnoreCase))
        {
            _travel ??= new TravelToLocationTask(_activeMap);
            TaskTickResult nav = _travel.Tick(ctx);
            if (nav.State == TaskTickState.Failed)
            {
                ctx.Monitor.Log($"[BlastFishSkill] Failed to travel to {_activeMap}: {nav.Message}, skipping environment.", LogLevel.Warn);
                _travel = null;
                _activeMap = null;
                _remainingBlastsInCurrentMap = 0;
                return TaskTickResult.Running();
            }
            return TaskTickResult.Running();
        }

        _travel = null;

        // Need at least 2 free slots before detonating a fresh fish rain so most catches land right into the bag!
        if (Game1.player.freeSpotsInInventory() < 2)
        {
            if (!_chestDetourAttempted)
            {
                _chestDetourAttempted = true;
                ctx.Notify("炸鱼前背包空间太少，先回农场存一趟箱子再来炸鱼！", false);
                ctx.Tasks.PushInterrupt(new ChestSkill(ctx.Config.PreferredChestMap), ctx);
                return TaskTickResult.Running();
            }
            return BuildCompletionResult("背包空间不足且无法继续存箱，提前结束炸鱼");
        }
        _chestDetourAttempted = false;

        if (!FindBestBlastSpot(Game1.currentLocation, Game1.player.TilePoint, out _shoreTile, out _waterTargetTile, out _faceWaterDir))
        {
            ctx.Monitor.Log($"[BlastFishSkill] No suitable blast shore spot found in {_activeMap}, moving to next map.", LogLevel.Warn);
            _activeMap = null;
            _remainingBlastsInCurrentMap = 0;
            return TaskTickResult.Running();
        }

        _pathStarted = false;
        _throwAttempts = 0;
        _phase = Phase.MoveToShore;
        return TaskTickResult.Running();
    }

    private TaskTickResult TickMoveToShore(BotContext ctx)
    {
        if (Game1.player.TilePoint == _shoreTile)
        {
            ctx.Pathfinder.Clear(ctx.Player);
            ctx.Player.FaceDirection(_faceWaterDir);
            _phase = Phase.ThrowWaterMine;
            _cooldownTicks = 10;
            return TaskTickResult.Running();
        }

        if (!_pathStarted)
        {
            _pathStarted = true;
            if (!ctx.Pathfinder.StartPath(Game1.currentLocation, _shoreTile, adjacentOnly: false))
            {
                _badShoreSpots.Add(_shoreTile);
                _phase = Phase.EnsureWaterLocation;
                return TaskTickResult.Running();
            }
        }

        if (ctx.Pathfinder.TickFollow(ctx.Player) == PathFollowStatus.StuckOrUnreachable)
        {
            _badShoreSpots.Add(_shoreTile);
            _pathStarted = false;
            _phase = Phase.EnsureWaterLocation;
        }

        return TaskTickResult.Running();
    }

    private TaskTickResult TickThrowWaterMine(BotContext ctx)
    {
        if (Game1.activeClickableMenu != null)
            return TaskTickResult.Running();

        int mineSlot = FindWaterMineSlot();
        if (mineSlot < 0)
        {
            _phase = Phase.EnsureWaterLocation;
            return TaskTickResult.Running();
        }

        ctx.Player.StopMovement();
        ctx.Player.SelectToolSlot(mineSlot);
        ctx.Player.FaceTile(_waterTargetTile);

        Vector2 aimTile = new(_waterTargetTile.X, _waterTargetTile.Y);
        bool thrown = BlastFishingBridge.TryThrowWaterMine(aimTile, ctx.Monitor);
        if (thrown)
        {
            ctx.Player.TrySendEmote("happy", minCooldownSeconds: 3.0);
            ctx.Monitor.Log($"[BlastFishSkill] Threw Water Mine at {_activeMap} water tile ({_waterTargetTile.X},{_waterTargetTile.Y})!", LogLevel.Info);
            _waitTicks = 0;
            _postRainSettleTicks = 0;
            _phase = Phase.WaitDetonationAndFishRain;
            _cooldownTicks = 25;
            return TaskTickResult.Running();
        }

        // If exact tile was rejected by BlastFishing, probe a slightly closer/further water tile up to 3 times
        _throwAttempts++;
        Point d = CardinalDirs[Math.Clamp(_faceWaterDir, 0, 3)];
        _waterTargetTile = new Point(_shoreTile.X + d.X * (1 + _throwAttempts), _shoreTile.Y + d.Y * (1 + _throwAttempts));

        if (_throwAttempts > 3)
        {
            _badShoreSpots.Add(_shoreTile);
            _phase = Phase.EnsureWaterLocation;
            return TaskTickResult.Running();
        }

        _cooldownTicks = 15;
        return TaskTickResult.Running();
    }

    private TaskTickResult TickWaitDetonationAndFishRain(BotContext ctx)
    {
        ctx.Player.StopMovement();
        _waitTicks++;

        // Minimum wait ensures fuse has definitely started ticking (FuseSeconds + flight ~ 2.5s)
        int minWaitTicks = Math.Max(90, (int)((BlastFishingBridge.GetFuseSeconds() + 0.8f) * 60f));
        bool stillActive = BlastFishingBridge.HasActiveBlastOrFishRain();

        // Wait until all mines exploded AND all flying fish-rain projectiles landed, plus 45 ticks bounce settle!
        bool readyToSweep = false;
        if (_waitTicks >= 720)
        {
            readyToSweep = true;
        }
        else if (_waitTicks >= minWaitTicks && !stillActive)
        {
            _postRainSettleTicks++;
            if (_postRainSettleTicks >= 45)
                readyToSweep = true;
        }
        else
        {
            _postRainSettleTicks = 0;
        }

        if (readyToSweep)
        {
            _blastsCompleted++;
            _remainingBlastsInCurrentMap = Math.Max(0, _remainingBlastsInCurrentMap - 1);
            _pickupRetryCounts.Clear();
            _skippedDebris.Clear();
            _activeDebris = null;
            _debrisPathStarted = false;
            _pickupApproachTicks = 0;
            _phase = Phase.PickupAllDroppedFish;
            ctx.Monitor.Log($"[BlastFishSkill] Blast #{_blastsCompleted} settled -> sweeping all dropped fish on {_activeMap}!", LogLevel.Info);
        }

        return TaskTickResult.Running();
    }

    private TaskTickResult TickPickupAllDroppedFish(BotContext ctx)
    {
        GameLocation loc = Game1.currentLocation;

        // 1. Validate whether current target debris has already been picked up (magnetic collect succeeded!)
        if (_activeDebris != null)
        {
            if (!IsDebrisStillPresent(loc, _activeDebris))
            {
                _pickedUpCount++;
                _pickupRetryCounts.Remove(_activeDebris);
                _activeDebris = null;
                _debrisPathStarted = false;
                _pickupApproachTicks = 0;
                ctx.Pathfinder.Clear(ctx.Player);
            }
        }

        // 2. Pick nearest unskipped collectible debris in current map
        if (_activeDebris == null)
        {
            var next = FindNearestCollectibleDebris(loc, Game1.player.TilePoint, out bool anyUnstackableRemaining);
            if (next.HasValue)
            {
                _activeDebris = next.Value.Debris;
                _activeDebrisTile = next.Value.Tile;
                _debrisPathStarted = false;
                _pickupApproachTicks = 0;
            }
            else if (anyUnstackableRemaining)
            {
                // There are still fish lying on the ground, but bag has 0 empty slots and cannot stack them -> deposit & come back!
                if (!_chestDetourAttempted)
                {
                    _chestDetourAttempted = true;
                    ctx.Notify("地上还有炸出来的鱼但背包塞不下啦，我先回农场存一趟箱子再回来把鱼捡完！", false);
                    ctx.Tasks.PushInterrupt(new ChestSkill(ctx.Config.PreferredChestMap), ctx);
                    return TaskTickResult.Running();
                }

                // Chest deposit failed -> move on cleanly
                ctx.Monitor.Log("[BlastFishSkill] Inventory still full after chest detour; finishing pickup phase.", LogLevel.Warn);
                _phase = Phase.EnsureWaterLocation;
                return TaskTickResult.Running();
            }
            else
            {
                // All reachable dropped fish picked up! Move to next blast / next environment
                _chestDetourAttempted = false;
                ctx.Pathfinder.Clear(ctx.Player);
                ctx.Monitor.Log($"[BlastFishSkill] Swept all fish in {_activeMap} (total picked={_pickedUpCount}, skipped={_skippedCount}).", LogLevel.Info);
                _phase = Phase.EnsureWaterLocation;
                return TaskTickResult.Running();
            }
        }

        // Re-check live debris coordinates (fish can slightly roll/slide)
        Point liveTile = GetDebrisTile(_activeDebris);
        if (Math.Abs(liveTile.X - _activeDebrisTile.X) + Math.Abs(liveTile.Y - _activeDebrisTile.Y) >= 2)
        {
            _activeDebrisTile = liveTile;
            _debrisPathStarted = false;
        }

        // Verify bag can still accept this specific fish/item
        if (_activeDebris.item != null && !InventoryHelper.CanAcceptItem(_activeDebris.item))
        {
            _activeDebris = null;
            _debrisPathStarted = false;
            return TaskTickResult.Running();
        }

        _pickupApproachTicks++;
        Point myTile = Game1.player.TilePoint;
        int manhattan = Math.Abs(myTile.X - _activeDebrisTile.X) + Math.Abs(myTile.Y - _activeDebrisTile.Y);

        // Close enough for Stardew's magnetic pickup radius -> step right onto it / wait briefly to pull in
        if (manhattan <= 1)
        {
            ctx.Pathfinder.Clear(ctx.Player);
            if (myTile != _activeDebrisTile && TilePathfinder.IsTileWalkable(loc, _activeDebrisTile, null))
            {
                ctx.Player.SetMovement(
                    _activeDebrisTile.Y < myTile.Y,
                    _activeDebrisTile.Y > myTile.Y,
                    _activeDebrisTile.X < myTile.X,
                    _activeDebrisTile.X > myTile.X);
            }
            else
            {
                ctx.Player.StopMovement();
            }

            // Still not collected after standing next to it for ~45 ticks -> count 1 pickup failure (retry up to 2 times, then skip!)
            if (_pickupApproachTicks >= 45)
            {
                HandleDebrisPickupFailure(ctx, "靠近后仍无法吸取");
            }
            return TaskTickResult.Running();
        }

        if (!_debrisPathStarted)
        {
            _debrisPathStarted = true;
            int attemptNum = _pickupRetryCounts.GetValueOrDefault(_activeDebris, 0);

            // First try walking directly onto the fish tile; on retries try adjacent tiles (e.g. shoreline edge fish!)
            bool started = attemptNum == 0
                ? (ctx.Pathfinder.StartPath(loc, _activeDebrisTile, adjacentOnly: false) ||
                   ctx.Pathfinder.StartPath(loc, _activeDebrisTile, adjacentOnly: true))
                : ctx.Pathfinder.StartPath(loc, _activeDebrisTile, adjacentOnly: true);

            if (!started)
            {
                HandleDebrisPickupFailure(ctx, "无法寻路靠近");
                return TaskTickResult.Running();
            }
        }

        PathFollowStatus move = ctx.Pathfinder.TickFollow(ctx.Player);
        if (move == PathFollowStatus.StuckOrUnreachable || _pickupApproachTicks > 240)
        {
            HandleDebrisPickupFailure(ctx, "寻路受阻或超时");
            return TaskTickResult.Running();
        }

        if (move == PathFollowStatus.Arrived && _pickupApproachTicks >= 40)
        {
            HandleDebrisPickupFailure(ctx, "到达邻格仍未吸起");
        }

        return TaskTickResult.Running();
    }

    /// <summary>
    /// Enforces user's exact rule: if a dropped fish cannot be picked up, retry 2 times, then skip it!
    /// </summary>
    private void HandleDebrisPickupFailure(BotContext ctx, string reason)
    {
        if (_activeDebris == null)
            return;

        int retriesUsed = _pickupRetryCounts.GetValueOrDefault(_activeDebris, 0);
        string itemName = _activeDebris.item?.DisplayName ?? "掉落物";

        if (retriesUsed < MaxPickupRetriesPerDebris)
        {
            _pickupRetryCounts[_activeDebris] = retriesUsed + 1;
            ctx.Monitor.Log(
                $"[BlastFishSkill] Could not pick up '{itemName}' at ({_activeDebrisTile.X},{_activeDebrisTile.Y}) ({reason}), retry {retriesUsed + 1}/{MaxPickupRetriesPerDebris}.",
                LogLevel.Trace);
            _debrisPathStarted = false;
            _pickupApproachTicks = 0;
            ctx.Pathfinder.Clear(ctx.Player);
            _cooldownTicks = 12;
        }
        else
        {
            ctx.Monitor.Log(
                $"[BlastFishSkill] Skipping unreachable '{itemName}' at ({_activeDebrisTile.X},{_activeDebrisTile.Y}) after {MaxPickupRetriesPerDebris} retries ({reason}).",
                LogLevel.Info);
            _skippedDebris.Add(_activeDebris);
            _pickupRetryCounts.Remove(_activeDebris);
            _skippedCount++;
            _activeDebris = null;
            _debrisPathStarted = false;
            _pickupApproachTicks = 0;
            ctx.Pathfinder.Clear(ctx.Player);
        }
    }

    private TaskTickResult BuildCompletionResult(string header)
    {
        var parts = new List<string> { header };
        if (_waterMinesBought > 0) parts.Add($"购买水雷 {_waterMinesBought} 个");
        parts.Add($"投放水雷 {_blastsCompleted} 次");
        parts.Add($"捡起渔获 {_pickedUpCount} 份");
        if (_skippedCount > 0) parts.Add($"跳过不可达 {_skippedCount} 处");
        parts.Add($"剩余水雷 {CountWaterMinesInInventory()} 个");
        return TaskTickResult.Completed(string.Join("，", parts));
    }

    private (Debris Debris, Point Tile)? FindNearestCollectibleDebris(GameLocation loc, Point origin, out bool anyUnstackableRemaining)
    {
        anyUnstackableRemaining = false;
        Debris? best = null;
        Point bestTile = Point.Zero;
        int bestDist = int.MaxValue;

        foreach (Debris d in loc.debris)
        {
            if (d == null || _skippedDebris.Contains(d))
                continue;
            if (d.item == null || d.Chunks.Count == 0)
                continue;

            Point dt = GetDebrisTile(d);
            int dist = Math.Abs(dt.X - origin.X) + Math.Abs(dt.Y - origin.Y);
            if (dist > DebrisScanRadiusTiles)
                continue;

            if (!InventoryHelper.CanAcceptItem(d.item))
            {
                anyUnstackableRemaining = true;
                continue;
            }

            if (dist < bestDist)
            {
                bestDist = dist;
                best = d;
                bestTile = dt;
            }
        }

        return best != null ? (best, bestTile) : null;
    }

    private static bool IsDebrisStillPresent(GameLocation loc, Debris target)
    {
        if (target.Chunks.Count == 0)
            return false;

        foreach (Debris d in loc.debris)
        {
            if (ReferenceEquals(d, target))
                return true;
        }
        return false;
    }

    private static Point GetDebrisTile(Debris d)
    {
        if (d.Chunks.Count > 0)
        {
            Vector2 pos = d.Chunks[0].position.Value;
            return new Point((int)(pos.X / Game1.tileSize), (int)(pos.Y / Game1.tileSize));
        }
        return Game1.player?.TilePoint ?? Point.Zero;
    }

    private bool FindBestBlastSpot(GameLocation loc, Point origin, out Point bestShore, out Point bestWater, out int bestDir)
    {
        bestShore = Point.Zero;
        bestWater = Point.Zero;
        bestDir = 2;

        var (w, h) = TilePathfinder.GetMapSize(loc);
        if (w <= 0 || h <= 0)
            return false;

        int maxThrow = Math.Min(6, BlastFishingBridge.GetMaxThrowTiles());
        int bestScore = int.MinValue;

        for (int x = 2; x < w - 2; x++)
        {
            for (int y = 2; y < h - 2; y++)
            {
                Point p = new(x, y);
                if (_badShoreSpots.Contains(p) || !TilePathfinder.IsTileWalkable(loc, p, null))
                    continue;

                // Bonus for open walkable land around the standing spot so fish rain lands cleanly on reachable ground!
                int openLand = 0;
                for (int ox = -2; ox <= 2; ox++)
                {
                    for (int oy = -2; oy <= 2; oy++)
                    {
                        if (ox == 0 && oy == 0) continue;
                        Point np = new(x + ox, y + oy);
                        if (np.X > 0 && np.Y > 0 && np.X < w - 1 && np.Y < h - 1 && TilePathfinder.IsTileWalkable(loc, np, null))
                            openLand++;
                    }
                }

                for (int dir = 0; dir < 4; dir++)
                {
                    Point d = CardinalDirs[dir];
                    Point? deepWater = null;
                    int waterDepth = 0;

                    for (int step = 1; step <= maxThrow; step++)
                    {
                        int wx = x + d.X * step;
                        int wy = y + d.Y * step;
                        if (wx < 1 || wy < 1 || wx >= w - 1 || wy >= h - 1)
                            break;

                        if (loc.isOpenWater(wx, wy) || loc.isTileFishable(wx, wy))
                        {
                            waterDepth++;
                            if (step >= 2 && step <= 4)
                                deepWater = new Point(wx, wy);
                            else if (deepWater == null)
                                deepWater = new Point(wx, wy);
                        }
                        else if (step <= 2)
                        {
                            break;
                        }
                    }

                    if (!deepWater.HasValue || waterDepth < 2)
                        continue;

                    int dist = Math.Abs(x - origin.X) + Math.Abs(y - origin.Y);
                    int score = waterDepth * 15 + openLand * 5 - dist;

                    if (score > bestScore)
                    {
                        bestScore = score;
                        bestShore = p;
                        bestWater = deepWater.Value;
                        bestDir = dir;
                    }
                }
            }
        }

        return bestScore > int.MinValue;
    }

    private static int FindWaterMineIndexInShop(ShopMenu shop)
    {
        for (int i = 0; i < shop.forSale.Count; i++)
        {
            if (shop.forSale[i] is Item item)
            {
                if (string.Equals(item.QualifiedItemId, BlastFishingBridge.WaterMineQualifiedId, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(item.ItemId, BlastFishingBridge.WaterMineItemId, StringComparison.OrdinalIgnoreCase) ||
                    item.DisplayName.Contains("水雷", StringComparison.OrdinalIgnoreCase) ||
                    item.Name.Contains("WaterMine", StringComparison.OrdinalIgnoreCase))
                {
                    return i;
                }
            }
        }
        return -1;
    }

    public static int FindWaterMineSlot()
    {
        if (Game1.player == null)
            return -1;

        for (int i = 0; i < Game1.player.Items.Count; i++)
        {
            Item? item = Game1.player.Items[i];
            if (item != null &&
                (string.Equals(item.QualifiedItemId, BlastFishingBridge.WaterMineQualifiedId, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(item.ItemId, BlastFishingBridge.WaterMineItemId, StringComparison.OrdinalIgnoreCase)))
            {
                return i;
            }
        }
        return -1;
    }

    public static int CountWaterMinesInInventory()
    {
        if (Game1.player == null)
            return 0;

        int sum = 0;
        foreach (Item? item in Game1.player.Items)
        {
            if (item != null &&
                (string.Equals(item.QualifiedItemId, BlastFishingBridge.WaterMineQualifiedId, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(item.ItemId, BlastFishingBridge.WaterMineItemId, StringComparison.OrdinalIgnoreCase)))
            {
                sum += item.Stack;
            }
        }
        return sum;
    }
}
