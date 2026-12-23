using DeepSeekWorker.Core;
using DeepSeekWorker.Movement;
using Microsoft.Xna.Framework;
using StardewModdingAPI;
using StardewValley;
using StardewValley.TerrainFeatures;
using StardewValley.Tools;
using SObject = StardewValley.Object;

namespace DeepSeekWorker.Skills;

public enum GatherCategory
{
    Wood,
    Hardwood,
    Stone,
    Fiber,
    Forage,
    MineOre,
    SpecificItem
}

/// <summary>
/// Upgraded material gathering skill:
/// - Automatically delegates mining ores (copper/iron/gold/coal/quartz) to MineSkill!
/// - Supports Wood, Hardwood (large stumps/logs with axe upgrade check), Stone, Fiber/Weeds,
///   Forage (including Spring Onions & blooming berry bushes), and specific named items.
/// - Auto-retrieves own tools from PersonalToolChest if stored there.
/// - Whenever a material CANNOT be gathered (wrong tool tier, mine locked, wrong season, depleted),
///   ALWAYS provides clear multi-step human intervention guidance!
/// </summary>
public sealed class GatherSkill : IBotTask
{
    private const int ActionCooldownTicks = 16;
    private const int MaxStaleTicksPerTarget = 420;

    private readonly string _rawTarget;
    private readonly GatherCategory _category;
    private readonly int _targetAmount;
    private readonly string? _preferredLocation;
    private readonly HashSet<Point> _blacklistedTiles = new();
    private readonly Queue<string> _fallbackMaps = new();
    private readonly DebrisPickupHelper _debrisPicker = new();

    private int _startInventoryCount = -1;
    private int _collectedForageCount;
    private Point? _currentTargetTile;
    private bool _pathStarted;
    private int _actionCooldown;
    private int _targetTicks;
    private TravelToLocationTask? _travelSubtask;
    private MineSkill? _mineSubtask;
    private bool _chestDetourAttempted;
    private bool _toolRetrieveAttempted;

    public string Name => "Gather";
    public string Summary => !string.IsNullOrWhiteSpace(_preferredLocation)
        ? $"去{LocationGraph.FormatDisplayName(_preferredLocation)}收集 {_rawTarget} x{_targetAmount}"
        : $"收集 {_rawTarget} x{_targetAmount}";

    public GatherSkill(string target, int amount = 20, string? preferredLocation = null)
    {
        _rawTarget = string.IsNullOrWhiteSpace(target) ? "wood" : target.Trim();
        _targetAmount = Math.Max(1, amount);
        _preferredLocation = preferredLocation;
        _category = ClassifyTarget(_rawTarget);

        InitFallbackMaps();
    }

    public TaskTickResult Tick(BotContext ctx)
    {
        if (Game1.player == null || Game1.currentLocation == null || Game1.isWarping || Game1.globalFade || Game1.eventUp)
            return TaskTickResult.Running();

        // Automatically route ore/coal/quartz requests to MineSkill (with precondition & manual guide check)!
        if (_category == GatherCategory.MineOre)
            return TickMineOreDelegation(ctx);

        if (_startInventoryCount < 0)
            _startInventoryCount = CountMatchingItemsInInventory();

        int progress = GetCurrentProgress();
        if (progress >= _targetAmount)
        {
            ctx.Player.StopMovement();
            return TaskTickResult.Completed($"已收集 {_rawTarget} {progress}/{_targetAmount}");
        }

        // Smart stack-aware inventory check: if target material can still stack into existing bag slots, keep gathering!
        if (!CanAcceptTargetMaterial(Game1.currentLocation))
        {
            if (!_chestDetourAttempted)
            {
                _chestDetourAttempted = true;
                ctx.Notify($"背包满了且无法继续堆叠{_rawTarget}，先回{LocationGraph.FormatDisplayName(ctx.Config.PreferredChestMap)}存箱子，存完继续收集", false);
                ctx.Tasks.PushInterrupt(new ChestSkill(ctx.Config.PreferredChestMap), ctx);
                return TaskTickResult.Running();
            }

            return TaskTickResult.Failed(BuildManualGuide(ctx, "背包已满且无法自动存箱"));
        }
        else
        {
            _chestDetourAttempted = false;
        }

        if (_travelSubtask != null)
        {
            TaskTickResult nav = _travelSubtask.Tick(ctx);
            if (nav.State == TaskTickState.Running)
                return TaskTickResult.Running();

            _travelSubtask = null;
            _blacklistedTiles.Clear();
            _currentTargetTile = null;
            _pathStarted = false;

            if (nav.State == TaskTickState.Failed)
                return TaskTickResult.Failed(BuildManualGuide(ctx, $"切换采集地图失败({nav.Message})"));
        }

        if (_actionCooldown > 0)
            _actionCooldown--;

        if (ctx.Player.IsActionBusy || Game1.activeClickableMenu != null)
            return TaskTickResult.Running();

        // Verify required tool & upgrade level (e.g. Copper Axe for Hardwood stumps!)
        if (!EnsureRequiredTool(ctx, out string? missingToolGuide, out string? missingCat))
        {
            if (!_toolRetrieveAttempted && missingCat != null && ctx.Memory.HasRecordedStoredTool(missingCat))
            {
                _toolRetrieveAttempted = true;
                ctx.Tasks.PushInterrupt(new AcquireToolSkill(missingCat), ctx);
                return TaskTickResult.Running();
            }
            return TaskTickResult.Failed(missingToolGuide ?? BuildManualGuide(ctx, "缺少对应工具或等级不足"));
        }
        _toolRetrieveAttempted = false;

        if (_currentTargetTile.HasValue && !IsTileStillValidTarget(Game1.currentLocation, _currentTargetTile.Value))
        {
            _currentTargetTile = null;
            _pathStarted = false;
            _targetTicks = 0;
        }

        // Actively walk over to pick up dropped Wood / Hardwood / Stone / Fiber / Sap after chopping or mining!
        if ((_debrisPicker.IsPickingUp || !_currentTargetTile.HasValue) &&
            _debrisPicker.TryTickPickup(ctx, Game1.currentLocation, scanRadiusTiles: 9.0f))
        {
            return TaskTickResult.Running();
        }

        if (!_currentTargetTile.HasValue)
        {
            Point? found = FindNearestTargetTile(Game1.currentLocation, Game1.player.TilePoint);
            if (found.HasValue)
            {
                _currentTargetTile = found.Value;
                _pathStarted = false;
                _targetTicks = 0;
            }
            else
            {
                while (_fallbackMaps.Count > 0)
                {
                    string nextMap = LocationGraph.ResolveLocationName(_fallbackMaps.Dequeue());
                    if (!string.Equals(nextMap, Game1.currentLocation.NameOrUniqueName, StringComparison.OrdinalIgnoreCase))
                    {
                        ctx.Monitor.Log($"[GatherSkill] No '{_rawTarget}' in {Game1.currentLocation.NameOrUniqueName}, traveling to {nextMap}.", LogLevel.Info);
                        ctx.Notify($"这里没有更多{_rawTarget}，转去{LocationGraph.FormatDisplayName(nextMap)}继续收集", false);
                        _travelSubtask = new TravelToLocationTask(nextMap);
                        return TaskTickResult.Running();
                    }
                }

                return progress > 0
                    ? TaskTickResult.Completed($"附近地图已无更多 {_rawTarget}，共收集 {progress}/{_targetAmount} 个")
                    : TaskTickResult.Failed(BuildManualGuide(ctx, $"已巡查常用地图但未找到可收集的 {_rawTarget}"));
            }
        }

        Point target = _currentTargetTile.Value;
        _targetTicks++;
        if (_targetTicks > MaxStaleTicksPerTarget)
        {
            _blacklistedTiles.Add(target);
            _currentTargetTile = null;
            _pathStarted = false;
            ctx.Pathfinder.Clear(ctx.Player);
            return TaskTickResult.Running();
        }

        if (!TilePathfinder.IsAdjacent(Game1.player.TilePoint, target))
        {
            if (!_pathStarted || !ctx.Pathfinder.IsActive)
            {
                _pathStarted = true;
                if (!ctx.Pathfinder.StartPath(Game1.currentLocation, target, adjacentOnly: true))
                {
                    _blacklistedTiles.Add(target);
                    _currentTargetTile = null;
                    _pathStarted = false;
                    return TaskTickResult.Running();
                }
            }

            if (ctx.Pathfinder.TickFollow(ctx.Player) == PathFollowStatus.StuckOrUnreachable)
            {
                _blacklistedTiles.Add(target);
                _currentTargetTile = null;
                _pathStarted = false;
            }
            return TaskTickResult.Running();
        }

        ctx.Pathfinder.Clear(ctx.Player);
        if (_actionCooldown > 0)
            return TaskTickResult.Running();

        if (IsInteractPickupAt(Game1.currentLocation, target))
        {
            ctx.Player.TryInteractTile(target);
            _collectedForageCount++;
            _actionCooldown = ActionCooldownTicks;
        }
        else if (IsBloomingBushAt(Game1.currentLocation, target))
        {
            ShakeBushAt(Game1.currentLocation, target);
            _collectedForageCount++;
            _blacklistedTiles.Add(target);
            _actionCooldown = ActionCooldownTicks;
        }
        else
        {
            ctx.Player.UseToolTowards(target);
            _actionCooldown = ActionCooldownTicks;
        }

        return TaskTickResult.Running();
    }

    public void OnSuspend(BotContext ctx)
    {
        _pathStarted = false;
        _debrisPicker.ClearActiveOnly();
        _travelSubtask?.OnSuspend(ctx);
        _mineSubtask?.OnSuspend(ctx);
        ctx.Pathfinder.Clear(ctx.Player);
    }

    private TaskTickResult TickMineOreDelegation(BotContext ctx)
    {
        string pfx = ctx.Config.TriggerPrefix;
        if (Game1.Date.TotalDays < 4)
        {
            return TaskTickResult.Failed(
                $"想收集 {_rawTarget} 但今天第 {Game1.Date.TotalDays + 1} 天矿洞尚未开通。人工介入步骤：" +
                $"① 等第 5 天矿洞塌方清理后再发 {pfx} #mine {_rawTarget} 1 {_targetAmount}；" +
                $"② 或直接去铁匠铺找克林特购买矿石放箱子里。");
        }

        string oreKey = NormalizeOreKey(_rawTarget);
        int reqFloor = oreKey switch
        {
            "iron" => 40,
            "gold" => 80,
            "iridium" => 120,
            _ => 1
        };

        if (reqFloor >= 120)
        {
            return TaskTickResult.Failed(
                $"收集【{_rawTarget}】需要去沙漠骷髅洞穴（暂无法自动坐巴士下洞）。人工介入步骤：" +
                $"① 你们下骷髅洞穴或开晶球获得铱矿/铱锭；" +
                $"② 放进农场普通资源箱后我就可以自动取用。");
        }

        int unlockedDepth = MineSkill.GetUnlockedMineDepth();
        if (reqFloor > 1 && unlockedDepth < reqFloor)
        {
            return TaskTickResult.Failed(
                $"收集【{_rawTarget}】需要矿洞 {reqFloor} 层以下，但目前只解锁到 {unlockedDepth} 层。人工介入步骤：" +
                $"① 先带我下矿或发 {pfx} 推矿 {reqFloor} 推矿层到 {reqFloor} 层；" +
                $"② 解锁电梯后再发 {pfx} #gather {_rawTarget} {_targetAmount} 我就能直接坐电梯去挖！");
        }

        _mineSubtask ??= new MineSkill(oreKey, reqFloor > 1 ? reqFloor : 0, _targetAmount);
        return _mineSubtask.Tick(ctx);
    }

    private string BuildManualGuide(BotContext ctx, string reason)
    {
        string pfx = ctx.Config.TriggerPrefix;
        return _category switch
        {
            GatherCategory.Hardwood =>
                $"无法收集硬木（{reason}）。人工介入步骤：" +
                $"① 确保我的斧头至少升级到铜斧（砍大树桩）或钢斧（砍秘密森林倒木），可发 {pfx} 升级 axe；" +
                $"② 升级完成后再发 {pfx} #gather 硬木 {_targetAmount}。",

            GatherCategory.Fiber =>
                $"暂时收不到更多纤维（{reason}）。人工介入步骤：" +
                $"① 可发 {pfx} #mine any 15 20 去矿洞 15-25 层割杂草刷大量纤维；" +
                $"② 或等换季/下雨后农场与煤矿森林长出新杂草再发 {pfx} #gather 纤维 {_targetAmount}。",

            GatherCategory.Wood =>
                $"暂时收不到更多木头（{reason}）。人工介入步骤：" +
                $"① 确认我的斧头在身上或我的蓝色专属工具箱里（发 {pfx} 我的工具 查看）；" +
                $"② 若树全砍光了，可在农场种松果/橡子/枫树种子，或去罗宾木匠店买木头。",

            GatherCategory.Stone =>
                $"地面没有更多石头了（{reason}）。人工介入步骤：" +
                $"① 发 {pfx} #mine stone 1 {_targetAmount} 让我直接进矿洞 1 层刷大石头（掉率极高）；" +
                $"② 或去罗宾木匠店直接购买石头。",

            _ =>
                $"未能收集到【{_rawTarget}】（{reason}）。人工介入步骤：" +
                $"① 确认今天季节({WorldSnapshot.GetSeasonZh(Game1.currentSeason)})是否出产【{_rawTarget}】；" +
                $"② 若是矿洞/钓鱼/种植产物，可分别用 {pfx} 挖矿 / {pfx} 钓鱼 / {pfx} 种地，或放进农场箱子让我取用；" +
                $"③ 发 {pfx} 巡游采集 我可以全谷扫荡一遍所有野生采集物与浆果。"
        };
    }

    private void InitFallbackMaps()
    {
        if (!string.IsNullOrWhiteSpace(_preferredLocation))
            _fallbackMaps.Enqueue(_preferredLocation);

        switch (_category)
        {
            case GatherCategory.Wood:
                _fallbackMaps.Enqueue("Farm");
                _fallbackMaps.Enqueue("Forest");
                _fallbackMaps.Enqueue("Mountain");
                _fallbackMaps.Enqueue("Backwoods");
                break;
            case GatherCategory.Hardwood:
                _fallbackMaps.Enqueue("Farm");
                _fallbackMaps.Enqueue("Woods");
                break;
            case GatherCategory.Stone:
                _fallbackMaps.Enqueue("Farm");
                _fallbackMaps.Enqueue("Mountain");
                break;
            case GatherCategory.Fiber:
                _fallbackMaps.Enqueue("Farm");
                _fallbackMaps.Enqueue("Forest");
                _fallbackMaps.Enqueue("Mountain");
                break;
            case GatherCategory.Forage:
                if (_rawTarget.Contains("贝") || _rawTarget.Contains("海") || _rawTarget.Contains("shell", StringComparison.OrdinalIgnoreCase) || _rawTarget.Contains("coral", StringComparison.OrdinalIgnoreCase) || _rawTarget.Contains("clam", StringComparison.OrdinalIgnoreCase))
                    _fallbackMaps.Enqueue("Beach");
                else
                {
                    _fallbackMaps.Enqueue("Forest");
                    _fallbackMaps.Enqueue("Mountain");
                    _fallbackMaps.Enqueue("BusStop");
                    _fallbackMaps.Enqueue("Beach");
                }
                break;
            case GatherCategory.SpecificItem:
                if (_rawTarget.Contains("贝") || _rawTarget.Contains("海") || _rawTarget.Contains("珊瑚") || _rawTarget.Contains("蛤") || _rawTarget.Contains("牡蛎") || _rawTarget.Contains("海胆") || _rawTarget.Contains("clam", StringComparison.OrdinalIgnoreCase) || _rawTarget.Contains("coral", StringComparison.OrdinalIgnoreCase))
                    _fallbackMaps.Enqueue("Beach");
                else
                {
                    _fallbackMaps.Enqueue("Forest");
                    _fallbackMaps.Enqueue("Mountain");
                    _fallbackMaps.Enqueue("Beach");
                    _fallbackMaps.Enqueue("Farm");
                }
                break;
        }
    }

    private static GatherCategory ClassifyTarget(string raw)
    {
        string s = raw.ToLowerInvariant();
        if (s is "hardwood" or "硬木" or "大树桩")
            return GatherCategory.Hardwood;
        if (s is "wood" or "木头" or "木材" or "树" or "砍树" or "砍木头" or "sap" or "树液")
            return GatherCategory.Wood;
        if (s is "stone" or "rock" or "石头" or "岩石" or "敲石头")
            return GatherCategory.Stone;
        if (s is "fiber" or "weeds" or "weed" or "纤维" or "杂草" or "草")
            return GatherCategory.Fiber;
        if (s is "copper" or "iron" or "gold" or "iridium" or "coal" or "quartz" or "铜" or "铜矿" or "铁" or "铁矿" or "金" or "金矿" or "铱" or "铱矿" or "煤" or "煤炭" or "石英")
            return GatherCategory.MineOre;
        if (s is "forage" or "采集" or "采集物" or "野果" or "贝壳" or "海边贝壳" or "shells" or "shell" or "浆果" or "大葱")
            return GatherCategory.Forage;

        return GatherCategory.SpecificItem;
    }

    private static string NormalizeOreKey(string raw)
    {
        string s = raw.ToLowerInvariant();
        if (s.Contains("铜") || s.Contains("copper")) return "copper";
        if (s.Contains("铁") || s.Contains("iron")) return "iron";
        if (s.Contains("金") || s.Contains("gold")) return "gold";
        if (s.Contains("铱") || s.Contains("iridium")) return "iridium";
        if (s.Contains("煤") || s.Contains("coal")) return "coal";
        if (s.Contains("石英") || s.Contains("quartz")) return "quartz";
        return "any";
    }

    private bool EnsureRequiredTool(BotContext ctx, out string? errorGuide, out string? missingCategory)
    {
        errorGuide = null;
        missingCategory = null;
        string pfx = ctx.Config.TriggerPrefix;

        if (_category is GatherCategory.Forage or GatherCategory.SpecificItem)
            return true;

        int slot = _category switch
        {
            GatherCategory.Wood or GatherCategory.Hardwood => FindToolSlot<Axe>(),
            GatherCategory.Stone => FindToolSlot<Pickaxe>(),
            GatherCategory.Fiber => FindScytheOrWeaponSlot(),
            _ => -1
        };

        if (slot < 0)
        {
            missingCategory = _category switch
            {
                GatherCategory.Wood or GatherCategory.Hardwood => "axe",
                GatherCategory.Stone => "pickaxe",
                GatherCategory.Fiber => "scythe",
                _ => null
            };
            errorGuide =
                $"缺少收集【{_rawTarget}】的工具！人工介入步骤：① 发 {pfx} 我的工具 查看工具位置；② 把我的工具放进我的蓝色专属工具箱后发 {pfx} 取工具 再继续。";
            return false;
        }

        if (_category == GatherCategory.Hardwood && Game1.player.Items[slot] is Axe axe && axe.UpgradeLevel < 1)
        {
            errorGuide =
                $"砍硬木大树桩至少需要【铜斧(Lv1)】，我目前还是普通斧头(Lv0)。人工介入步骤：" +
                $"① 发 {pfx} 升级 axe 让我先筹备把斧头升到铜斧；" +
                $"② 2 天后领回铜斧再发 {pfx} #gather 硬木 {_targetAmount}！";
            return false;
        }

        ctx.Player.SelectToolSlot(slot);
        return true;
    }

    private bool CanAcceptTargetMaterial(GameLocation loc)
    {
        if (InventoryHelper.HasFreeSlot())
            return true;

        return _category switch
        {
            GatherCategory.Wood => InventoryHelper.CanAcceptItemId("388"),
            GatherCategory.Hardwood => InventoryHelper.CanAcceptItemId("709"),
            GatherCategory.Stone => InventoryHelper.CanAcceptItemId("390"),
            GatherCategory.Fiber => InventoryHelper.CanAcceptItemId("771"),
            GatherCategory.SpecificItem =>
                (_currentTargetTile.HasValue && InventoryHelper.CanAcceptGroundObject(loc, _currentTargetTile.Value)) ||
                InventoryHelper.CanAcceptByNameOrId(_rawTarget),
            GatherCategory.Forage =>
                (_currentTargetTile.HasValue && InventoryHelper.CanAcceptGroundObject(loc, _currentTargetTile.Value)) ||
                HasAnyStackableForageOnMap(loc),
            _ => false
        };
    }

    private bool HasAnyStackableForageOnMap(GameLocation loc)
    {
        foreach (var kv in loc.objects.Pairs)
        {
            SObject? obj = kv.Value;
            if (obj != null && MatchesObject(obj) && !_blacklistedTiles.Contains(kv.Key.ToPoint()))
            {
                if (InventoryHelper.CanAcceptGroundObject(loc, kv.Key.ToPoint()))
                    return true;
            }
        }

        foreach (var kv in loc.terrainFeatures.Pairs)
        {
            if (kv.Value is HoeDirt hd && hd.crop != null && hd.crop.forageCrop.Value &&
                !_blacklistedTiles.Contains(kv.Key.ToPoint()) &&
                InventoryHelper.CanAcceptGroundObject(loc, kv.Key.ToPoint()))
                return true;
        }

        foreach (var ltf in loc.largeTerrainFeatures)
        {
            if (ltf is Bush b && b.tileSheetOffset.Value == 1 && b.inBloom())
            {
                string? berryId = b.GetShakeOffItem();
                if (!string.IsNullOrEmpty(berryId) && !_blacklistedTiles.Contains(b.Tile.ToPoint()) &&
                    InventoryHelper.CanAcceptItemId(berryId, requiredQuality: null))
                    return true;
            }
        }

        return false;
    }

    private Point? FindNearestTargetTile(GameLocation loc, Point origin)
    {
        Point? best = null;
        int bestDist = int.MaxValue;
        bool bagFull = !InventoryHelper.HasFreeSlot();

        void Consider(Point tile, bool checkGroundStack = false)
        {
            if (_blacklistedTiles.Contains(tile))
                return;

            if (bagFull && checkGroundStack && !InventoryHelper.CanAcceptGroundObject(loc, tile))
                return;

            int dist = Math.Abs(tile.X - origin.X) + Math.Abs(tile.Y - origin.Y);
            if (dist < bestDist)
            {
                bestDist = dist;
                best = tile;
            }
        }

        if (_category == GatherCategory.Hardwood)
        {
            int axeLv = FindToolSlot<Axe>() is int s && s >= 0 ? ((Tool)Game1.player.Items[s]!).UpgradeLevel : 0;
            foreach (var clump in loc.resourceClumps)
            {
                if (clump == null) continue;
                int idx = clump.parentSheetIndex.Value;
                if ((idx == ResourceClump.stumpIndex && axeLv >= 1) ||
                    (idx == ResourceClump.hollowLogIndex && axeLv >= 2))
                {
                    Consider(clump.Tile.ToPoint());
                }
            }
            return best;
        }

        if (_category == GatherCategory.Wood)
        {
            foreach (var kv in loc.terrainFeatures.Pairs)
            {
                if (kv.Value is Tree tree && !tree.stump.Value && tree.growthStage.Value >= Tree.treeStage)
                    Consider(kv.Key.ToPoint());
            }
            if (!best.HasValue)
            {
                foreach (var kv in loc.terrainFeatures.Pairs)
                {
                    if (kv.Value is Tree tree && tree.growthStage.Value >= Tree.bushStage)
                        Consider(kv.Key.ToPoint());
                }
            }
        }

        if (_category is GatherCategory.Forage or GatherCategory.SpecificItem)
        {
            foreach (var kv in loc.terrainFeatures.Pairs)
            {
                if (kv.Value is HoeDirt hd && hd.crop != null && hd.crop.forageCrop.Value)
                    Consider(kv.Key.ToPoint(), checkGroundStack: true);
            }

            foreach (var ltf in loc.largeTerrainFeatures)
            {
                if (ltf is Bush b && b.tileSheetOffset.Value == 1 && b.inBloom())
                {
                    string? shakeId = b.GetShakeOffItem();
                    if (!string.IsNullOrEmpty(shakeId) && (!bagFull || InventoryHelper.CanAcceptItemId(shakeId, requiredQuality: null)))
                        Consider(b.Tile.ToPoint());
                }
            }
        }

        foreach (var kv in loc.objects.Pairs)
        {
            SObject? obj = kv.Value;
            if (obj == null) continue;
            if (MatchesObject(obj))
                Consider(kv.Key.ToPoint(), checkGroundStack: _category is GatherCategory.Forage or GatherCategory.SpecificItem);
        }

        return best;
    }

    private bool IsTileStillValidTarget(GameLocation loc, Point tile)
    {
        Vector2 v = new(tile.X, tile.Y);

        if (_category == GatherCategory.Hardwood)
            return loc.resourceClumps.Any(c => c != null && c.occupiesTile(tile.X, tile.Y));

        if (_category == GatherCategory.Wood && loc.terrainFeatures.TryGetValue(v, out TerrainFeature? tf) && tf is Tree)
            return true;

        if (_category is GatherCategory.Forage or GatherCategory.SpecificItem)
        {
            if (loc.terrainFeatures.TryGetValue(v, out var tf2) && tf2 is HoeDirt hd && hd.crop != null && hd.crop.forageCrop.Value)
                return true;
            if (IsBloomingBushAt(loc, tile))
                return true;
        }

        return loc.objects.TryGetValue(v, out SObject? obj) && obj != null && MatchesObject(obj);
    }

    private bool MatchesObject(SObject obj)
    {
        return _category switch
        {
            GatherCategory.Wood => obj.IsTwig(),
            GatherCategory.Stone => obj.IsBreakableStone(),
            GatherCategory.Fiber => obj.IsWeeds(),
            GatherCategory.Forage => obj.IsSpawnedObject && !obj.IsTwig() && !obj.IsBreakableStone() && !obj.IsWeeds(),
            GatherCategory.SpecificItem =>
                obj.IsSpawnedObject &&
                (obj.DisplayName.Contains(_rawTarget, StringComparison.OrdinalIgnoreCase) ||
                 obj.Name.Contains(_rawTarget, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(obj.ItemId, _rawTarget, StringComparison.OrdinalIgnoreCase)),
            _ => false
        };
    }

    private static bool IsInteractPickupAt(GameLocation loc, Point tile)
    {
        Vector2 v = new(tile.X, tile.Y);
        if (loc.objects.TryGetValue(v, out SObject? obj) && obj != null && obj.IsSpawnedObject && !obj.IsTwig() && !obj.IsBreakableStone() && !obj.IsWeeds())
            return true;
        if (loc.terrainFeatures.TryGetValue(v, out var tf) && tf is HoeDirt hd && hd.crop != null && hd.crop.forageCrop.Value)
            return true;
        return false;
    }

    private static bool IsBloomingBushAt(GameLocation loc, Point tile) =>
        loc.largeTerrainFeatures.Any(ltf => ltf is Bush b && b.Tile.ToPoint() == tile && b.tileSheetOffset.Value == 1 && b.inBloom());

    private static void ShakeBushAt(GameLocation loc, Point tile)
    {
        foreach (var ltf in loc.largeTerrainFeatures)
        {
            if (ltf is Bush b && b.Tile.ToPoint() == tile && b.tileSheetOffset.Value == 1 && b.inBloom())
            {
                b.performUseAction(b.Tile);
                break;
            }
        }
    }

    private int GetCurrentProgress()
    {
        int invDelta = Math.Max(0, CountMatchingItemsInInventory() - _startInventoryCount);
        return _category == GatherCategory.Forage ? Math.Max(invDelta, _collectedForageCount) : invDelta;
    }

    private int CountMatchingItemsInInventory()
    {
        if (Game1.player == null) return 0;
        int sum = 0;
        foreach (Item? item in Game1.player.Items)
        {
            if (item == null) continue;
            bool match = _category switch
            {
                GatherCategory.Wood => item.ItemId == "388" || item.Name.Equals("Wood", StringComparison.OrdinalIgnoreCase),
                GatherCategory.Hardwood => item.ItemId == "709" || item.Name.Equals("Hardwood", StringComparison.OrdinalIgnoreCase),
                GatherCategory.Stone => item.ItemId == "390" || item.Name.Equals("Stone", StringComparison.OrdinalIgnoreCase),
                GatherCategory.Fiber => item.ItemId == "771" || item.Name.Equals("Fiber", StringComparison.OrdinalIgnoreCase),
                GatherCategory.Forage => item is SObject o && (o.Category == SObject.GreensCategory || o.Category == SObject.flowersCategory || o.Category == SObject.FishCategory || o.Category == SObject.FruitsCategory),
                GatherCategory.SpecificItem =>
                    item.DisplayName.Contains(_rawTarget, StringComparison.OrdinalIgnoreCase) ||
                    item.Name.Contains(_rawTarget, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(item.ItemId, _rawTarget, StringComparison.OrdinalIgnoreCase),
                _ => false
            };
            if (match) sum += item.Stack;
        }
        return sum;
    }

    private static int FindToolSlot<TTool>() where TTool : Tool => InventoryHelper.FindBestToolSlot<TTool>();

    private static int FindScytheOrWeaponSlot() => InventoryHelper.FindBestScytheOrWeaponSlot();
}
