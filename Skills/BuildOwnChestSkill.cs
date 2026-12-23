using DeepSeekWorker.Core;
using DeepSeekWorker.Movement;
using Microsoft.Xna.Framework;
using StardewModdingAPI;
using StardewValley;
using StardewValley.Buildings;
using StardewValley.Objects;
using SObject = StardewValley.Object;

namespace DeepSeekWorker.Skills;

public enum OwnChestRole
{
    CropChest,
    PersonalToolChest,
    GeneralResourceChest
}

/// <summary>
/// Fully self-reliant chest crafting & placement skill:
/// 1. Checks if a Chest item is already in inventory; otherwise checks for 50 Wood and chops
///    only the missing wood automatically via GatherSkill.
/// 2. Crafts a Chest natively using Stardew Valley's <see cref="CraftingRecipe"/> (legally consumes 50 Wood).
/// 3. Navigates to Farm right outside THIS farmhand's own Cabin (avoiding blocking the door/mailbox),
///    places the chest natively via <c>placementAction</c>, tints it by role color
///    (Green = Crop Chest, Blue = Personal Tool Chest), and persists its coordinates in <see cref="WorkerMemory"/>!
/// </summary>
public sealed class BuildOwnChestSkill : IBotTask
{
    private enum Phase
    {
        EnsureChestItem,
        TravelToFarm,
        MoveToPlaceSpot,
        PlaceAndRegister
    }

    private const int WoodPerChest = 50;

    private readonly OwnChestRole _role;
    private readonly HashSet<Point> _failedSpots = new();

    private Phase _phase = Phase.EnsureChestItem;
    private TravelToLocationTask? _travel;
    private Point? _placeTile;
    private bool _pathStarted;
    private int _cooldownTicks;
    private bool _chopAttempted;

    public string Name => "BuildOwnChest";
    public string Summary => $"自己做{RoleNameZh(_role)}并放到小屋旁";

    public BuildOwnChestSkill(OwnChestRole role)
    {
        _role = role;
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

        switch (_phase)
        {
            case Phase.EnsureChestItem:
                return TickEnsureChestItem(ctx);

            case Phase.TravelToFarm:
                return TickTravelToFarm(ctx);

            case Phase.MoveToPlaceSpot:
                return TickMoveToPlaceSpot(ctx);

            case Phase.PlaceAndRegister:
                return TickPlaceAndRegister(ctx);
        }

        return TaskTickResult.Running();
    }

    public void OnSuspend(BotContext ctx)
    {
        _pathStarted = false;
        _travel?.OnSuspend(ctx);
        ctx.Pathfinder.Clear(ctx.Player);
    }

    private TaskTickResult TickEnsureChestItem(BotContext ctx)
    {
        Farmer p = Game1.player;

        // 1. Already carrying a Chest item? Skip crafting and go place it!
        if (FindChestItemSlot(p) >= 0)
        {
            _phase = Phase.TravelToFarm;
            return TaskTickResult.Running();
        }

        // 2. Check if we have 50 Wood to craft a Chest natively
        int woodHave = CountWood(p);
        if (woodHave < WoodPerChest)
        {
            if (_chopAttempted)
                return TaskTickResult.Failed($"木头还不够 50 个（当前 {woodHave} 个），暂时无法合成{RoleNameZh(_role)}");

            int missing = WoodPerChest - woodHave;
            _chopAttempted = true;
            ctx.Notify($"准备自己做一个{RoleNameZh(_role)}，还差 {missing} 个木头，我先去砍树！", false);
            ctx.Tasks.PushInterrupt(new GatherSkill("wood", missing, "Farm"), ctx);
            return TaskTickResult.Running();
        }

        // 3. Ensure at least 1 free inventory slot if crafting creates a new stack
        if (p.isInventoryFull() && woodHave > WoodPerChest)
        {
            // Can't hold new chest if full and wood won't clear a slot -> try dropping/depositing or report
            return TaskTickResult.Failed("背包全满，腾出 1 个空格才能合成木箱子");
        }

        // 4. Native Stardew Valley 1.6 CraftingRecipe("Chest")
        var recipe = new CraftingRecipe("Chest", isCookingRecipe: false);
        if (!recipe.doesFarmerHaveIngredientsInInventory(null))
            return TaskTickResult.Failed("背包木头不足 50 个，无法合成箱子");

        Item crafted = recipe.createItem();
        recipe.consumeIngredients(null);
        if (!p.addItemToInventoryBool(crafted))
            return TaskTickResult.Failed("背包已满，无法装下合成的箱子");

        Game1.stats.checkForCraftingAchievements();
        ctx.Monitor.Log($"[BuildOwnChest] Crafted Chest natively (consumed 50 wood) for role {_role}.", LogLevel.Info);
        ctx.Notify($"已用 50 个木头合成了木箱子，现在回我小屋旁边找空地放下！", false);

        _phase = Phase.TravelToFarm;
        return TaskTickResult.Running();
    }

    private TaskTickResult TickTravelToFarm(BotContext ctx)
    {
        if (!string.Equals(Game1.currentLocation.NameOrUniqueName, "Farm", StringComparison.OrdinalIgnoreCase))
        {
            _travel ??= new TravelToLocationTask("Farm");
            TaskTickResult nav = _travel.Tick(ctx);
            if (nav.State == TaskTickState.Failed)
                return TaskTickResult.Failed($"回农场放箱子失败: {nav.Message}");
            return TaskTickResult.Running();
        }

        _travel = null;
        Farm? farm = Game1.getFarm();
        if (farm == null)
            return TaskTickResult.Failed("农场地图不可用");

        int chestSlot = FindChestItemSlot(Game1.player);
        if (chestSlot < 0)
        {
            _phase = Phase.EnsureChestItem;
            return TaskTickResult.Running();
        }

        SObject chestItem = (SObject)Game1.player.Items[chestSlot]!;
        Point? spot = FindSpotNearOwnCabin(farm, chestItem, _failedSpots);
        if (!spot.HasValue)
            return TaskTickResult.Failed("我小屋附近没有找到合适的空地放箱子（可能长满了树/石头或建筑）");

        _placeTile = spot.Value;
        _pathStarted = false;
        _phase = Phase.MoveToPlaceSpot;
        return TaskTickResult.Running();
    }

    private TaskTickResult TickMoveToPlaceSpot(BotContext ctx)
    {
        if (!_placeTile.HasValue || Game1.currentLocation is not Farm farm)
        {
            _phase = Phase.TravelToFarm;
            return TaskTickResult.Running();
        }

        Point target = _placeTile.Value;
        if (TilePathfinder.IsAdjacent(Game1.player.TilePoint, target))
        {
            ctx.Pathfinder.Clear(ctx.Player);
            _phase = Phase.PlaceAndRegister;
            return TaskTickResult.Running();
        }

        if (!_pathStarted)
        {
            _pathStarted = true;
            if (!ctx.Pathfinder.StartPath(farm, target, adjacentOnly: true))
            {
                _failedSpots.Add(target);
                _placeTile = null;
                _pathStarted = false;
                _phase = Phase.TravelToFarm;
                return TaskTickResult.Running();
            }
        }

        if (ctx.Pathfinder.TickFollow(ctx.Player) == PathFollowStatus.StuckOrUnreachable)
        {
            _failedSpots.Add(target);
            _placeTile = null;
            _pathStarted = false;
            _phase = Phase.TravelToFarm;
        }

        return TaskTickResult.Running();
    }

    private TaskTickResult TickPlaceAndRegister(BotContext ctx)
    {
        if (!_placeTile.HasValue || Game1.currentLocation is not Farm farm)
        {
            _phase = Phase.TravelToFarm;
            return TaskTickResult.Running();
        }

        int chestSlot = FindChestItemSlot(Game1.player);
        if (chestSlot < 0)
            return TaskTickResult.Failed("背包里的木箱子不见了");

        Point tile = _placeTile.Value;
        ctx.Player.SelectToolSlot(chestSlot);
        ctx.Player.FaceTile(tile);

        if (Game1.player.ActiveObject is not SObject chestObj || !IsChestBlueprintItem(chestObj))
            return TaskTickResult.Failed("无法切换到手中的木箱子");

        // Native placement on Farm
        bool placed = chestObj.placementAction(farm, tile.X * Game1.tileSize, tile.Y * Game1.tileSize, Game1.player);
        if (!placed)
        {
            _failedSpots.Add(tile);
            _placeTile = null;
            _pathStarted = false;
            _phase = Phase.TravelToFarm;
            return TaskTickResult.Running();
        }

        Game1.player.reduceActiveItemByOne();

        // Color-code the newly placed chest so everyone can tell at a glance what it's for!
        if (farm.objects.TryGetValue(new Vector2(tile.X, tile.Y), out SObject? placedObj) && placedObj is Chest placedChest)
        {
            placedChest.playerChoiceColor.Value = _role switch
            {
                OwnChestRole.CropChest => new Color(85, 200, 90),         // Green -> Crop Chest
                OwnChestRole.PersonalToolChest => new Color(75, 165, 255), // Sky Blue -> AI Personal Tool Chest
                _ => new Color(220, 165, 70)                               // Warm Amber -> Resource Chest
            };
        }

        // Persist coordinate immediately in WorkerMemory!
        switch (_role)
        {
            case OwnChestRole.CropChest:
                ctx.Memory.SetCropChest(farm.NameOrUniqueName, tile);
                break;
            case OwnChestRole.PersonalToolChest:
                ctx.Memory.SetPersonalToolChest(farm.NameOrUniqueName, tile);
                break;
        }

        string colorZh = _role switch
        {
            OwnChestRole.CropChest => "翠绿色",
            OwnChestRole.PersonalToolChest => "天蓝色",
            _ => "琥珀色"
        };

        string doneMsg = $"已在我小屋旁 农场(Farm)({tile.X},{tile.Y}) 放好一个{colorZh}的{RoleNameZh(_role)}并记牢位置啦！";
        ctx.Monitor.Log($"[BuildOwnChest] {doneMsg}", LogLevel.Info);
        _cooldownTicks = 15;
        return TaskTickResult.Completed(doneMsg);
    }

    /// <summary>
    /// Locate a clean, reachable, non-blocking tile right beside THIS farmhand's Cabin (or FarmHouse).
    /// Avoids blocking the cabin front door and mailbox!
    /// </summary>
    private static Point? FindSpotNearOwnCabin(Farm farm, SObject chestItem, HashSet<Point> skip)
    {
        Point doorTile = GetOwnHomeOutdoorDoorTile(farm);
        Point mailboxTile = Game1.player?.getMailboxPosition() ?? Point.Zero;
        var (w, h) = TilePathfinder.GetMapSize(farm);

        // Candidate offsets prioritized: tidy row just to the left/right/side of cabin front, 2-5 tiles from door
        var candidates = new List<(Point Tile, int Score)>();

        for (int dx = -7; dx <= 7; dx++)
        {
            for (int dy = -3; dy <= 7; dy++)
            {
                Point p = new(doorTile.X + dx, doorTile.Y + dy);
                if (p.X < 2 || p.Y < 2 || p.X >= w - 2 || p.Y >= h - 2)
                    continue;
                if (skip.Contains(p))
                    continue;

                // Never block the cabin door or the tile directly in front of the door!
                if (Math.Abs(p.X - doorTile.X) <= 1 && p.Y >= doorTile.Y - 1 && p.Y <= doorTile.Y + 2)
                    continue;

                // Never block the mailbox
                if (mailboxTile != Point.Zero && Math.Abs(p.X - mailboxTile.X) <= 1 && Math.Abs(p.Y - mailboxTile.Y) <= 1)
                    continue;

                Vector2 v = new(p.X, p.Y);
                if (farm.objects.ContainsKey(v) || farm.terrainFeatures.ContainsKey(v))
                    continue;

                if (!chestItem.canBePlacedHere(farm, v))
                    continue;

                // Ensure at least 2 adjacent tiles are walkable so the chest never creates a dead-end bottleneck
                Point[] dirs = { new(0, -1), new(1, 0), new(0, 1), new(-1, 0) };
                int walkableNeighbors = dirs.Count(d => TilePathfinder.IsTileWalkable(farm, new Point(p.X + d.X, p.Y + d.Y), null));
                if (walkableNeighbors < 2)
                    continue;

                int dist = Math.Abs(dx) + Math.Abs(dy);
                // Slightly prefer right next to existing cabin-side line (dy == 0..2) and close to cabin
                int neatRowBonus = (dy >= 0 && dy <= 2) ? 12 : 0;
                int score = neatRowBonus - dist * 3 + walkableNeighbors;
                candidates.Add((p, score));
            }
        }

        if (candidates.Count == 0)
            return null;

        candidates.Sort((a, b) => b.Score.CompareTo(a.Score));
        return candidates[0].Tile;
    }

    private static Point GetOwnHomeOutdoorDoorTile(Farm farm)
    {
        string homeName = LocationGraph.GetPlayerHomeLocationName();
        if (farm.buildings != null)
        {
            foreach (Building b in farm.buildings)
            {
                if (b?.indoors?.Value != null &&
                    string.Equals(b.indoors.Value.NameOrUniqueName, homeName, StringComparison.OrdinalIgnoreCase))
                {
                    return b.getPointForHumanDoor();
                }
            }
        }

        // Fallback for host/singleplayer testing
        return farm.GetMainFarmHouseEntry();
    }

    private static int FindChestItemSlot(Farmer p)
    {
        for (int i = 0; i < p.Items.Count; i++)
        {
            if (p.Items[i] is SObject o && IsChestBlueprintItem(o))
                return i;
        }
        return -1;
    }

    private static bool IsChestBlueprintItem(SObject o)
    {
        return o.QualifiedItemId is "(BC)130" or "(BC)BigChest"
            || (o.bigCraftable.Value && o.Name.Equals("Chest", StringComparison.OrdinalIgnoreCase));
    }

    private static int CountWood(Farmer p)
    {
        int sum = 0;
        foreach (Item? item in p.Items)
        {
            if (item != null && (item.ItemId == "388" || item.Name.Equals("Wood", StringComparison.OrdinalIgnoreCase)))
                sum += item.Stack;
        }
        return sum;
    }

    private static string RoleNameZh(OwnChestRole role) => role switch
    {
        OwnChestRole.CropChest => "专门作物箱",
        OwnChestRole.PersonalToolChest => "个人专属工具箱",
        _ => "资源箱"
    };
}
