using DeepSeekWorker.Core;
using DeepSeekWorker.Movement;
using Microsoft.Xna.Framework;
using StardewModdingAPI;
using StardewValley;
using StardewValley.Locations;
using StardewValley.Menus;
using StardewValley.Objects;
using SObject = StardewValley.Object;

namespace DeepSeekWorker.Skills;

/// <summary>
/// Automatically claims Mayor Lewis's starter giftbox (e.g. 15 Parsnip Seeds) inside this
/// farmhand's own Cabin on first join, then saves the farmhand's full character profile
/// and owned tool records to disk.
/// </summary>
public sealed class ClaimStarterGiftTask : IBotTask
{
    private TravelToLocationTask? _travel;
    private Point? _giftTile;
    private bool _pathStarted;
    private bool _interacted;
    private string _giftItemsPreview = string.Empty;
    private int _waitTicks;
    private int _cooldownTicks;

    public string Name => "ClaimStarterGift";
    public string Summary => "领取小屋新手礼包并保存人物档案";

    /// <summary>Check if this farmhand's own Cabin currently contains an unopened giftbox.</summary>
    public static bool HasUnclaimedStarterGift()
    {
        if (Game1.player == null)
            return false;

        FarmHouse? home = Utility.getHomeOfFarmer(Game1.player);
        return FindGiftboxTile(home).HasValue;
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

        // Handle any popup opened by the giftbox (ItemGrabMenu or Lewis's welcome DialogueBox)
        if (Game1.activeClickableMenu is ItemGrabMenu grab && !ReflexGuard.IsPlayerStorageGrabMenu(grab))
        {
            CollectAllFromGrabMenu(grab);
            _cooldownTicks = 15;
            return TaskTickResult.Running();
        }

        if (Game1.activeClickableMenu is DialogueBox db)
        {
            bool handled = db.isQuestion
                ? DialogueHelper.TrySelectFirstOption(db)
                : DialogueHelper.TryAdvanceTextDialogue(db);
            if (handled)
                _cooldownTicks = 15;
            return TaskTickResult.Running();
        }

        string homeName = LocationGraph.GetPlayerHomeLocationName();
        if (!string.Equals(Game1.currentLocation.NameOrUniqueName, homeName, StringComparison.OrdinalIgnoreCase))
        {
            _travel ??= new TravelToLocationTask(homeName);
            TaskTickResult nav = _travel.Tick(ctx);
            if (nav.State == TaskTickState.Failed)
                return TaskTickResult.Failed($"回小屋领礼包失败: {nav.Message}");
            return TaskTickResult.Running();
        }

        _travel = null;
        FarmHouse? home = Game1.currentLocation as FarmHouse ?? Utility.getHomeOfFarmer(Game1.player);
        Point? liveGiftTile = FindGiftboxTile(home);

        if (!liveGiftTile.HasValue)
        {
            // Giftbox is gone (claimed!) or already claimed earlier -> sync tools & save character profile!
            ctx.Memory.SyncOwnedToolsFromInventory();
            ctx.Memory.SaveCharacterSnapshot(
                markStarterGiftClaimed: true,
                giftItemsSummary: string.IsNullOrWhiteSpace(_giftItemsPreview) ? null : _giftItemsPreview);

            if (_interacted)
            {
                string detail = string.IsNullOrWhiteSpace(_giftItemsPreview)
                    ? "新手礼包"
                    : $"新手礼包({_giftItemsPreview})";
                return TaskTickResult.Completed($"已领完{detail}，并已保存我的人物档案和工具记录！");
            }

            return TaskTickResult.Completed("小屋里没有未领的新手礼包，已同步并保存我的人物档案！");
        }

        if (_interacted)
        {
            _waitTicks++;
            if (_waitTicks > 90)
            {
                // Retry once if first click occurred while fading/busy
                _interacted = false;
                _waitTicks = 0;
            }
            return TaskTickResult.Running();
        }

        Point tile = liveGiftTile.Value;
        if (!TilePathfinder.IsAdjacent(Game1.player.TilePoint, tile))
        {
            if (!_pathStarted || _giftTile != tile)
            {
                _giftTile = tile;
                _pathStarted = true;
                if (!ctx.Pathfinder.StartPath(Game1.currentLocation, tile, adjacentOnly: true))
                    return TaskTickResult.Failed("小屋里无法走到新手礼包旁边");
            }

            if (ctx.Pathfinder.TickFollow(ctx.Player) == PathFollowStatus.StuckOrUnreachable)
                return TaskTickResult.Failed("走向新手礼包受阻");

            return TaskTickResult.Running();
        }

        ctx.Pathfinder.Clear(ctx.Player);
        ctx.Player.FaceTile(tile);

        // Snapshot giftbox contents before opening so we can record & report accurately
        if (Game1.currentLocation.objects.TryGetValue(new Vector2(tile.X, tile.Y), out SObject? obj) &&
            obj is Chest giftChest && giftChest.giftbox.Value)
        {
            var preview = giftChest.Items
                .Where(i => i != null)
                .Select(i => $"{(string.IsNullOrWhiteSpace(i!.DisplayName) ? i.Name : i.DisplayName)}x{i.Stack}")
                .ToList();
            if (preview.Count > 0)
                _giftItemsPreview = string.Join("、", preview);

            // Native interact to open starter giftbox!
            giftChest.checkForAction(Game1.player, justCheckingForActivity: false);
            _interacted = true;
            _waitTicks = 0;
            _cooldownTicks = 25;
            ctx.Monitor.Log($"[ClaimStarterGift] Opened starter giftbox at ({tile.X},{tile.Y}): {_giftItemsPreview}", LogLevel.Info);
        }

        return TaskTickResult.Running();
    }

    public void OnSuspend(BotContext ctx)
    {
        _pathStarted = false;
        _travel?.OnSuspend(ctx);
        ctx.Pathfinder.Clear(ctx.Player);
    }

    private static Point? FindGiftboxTile(GameLocation? home)
    {
        if (home == null)
            return null;

        foreach (var kv in home.objects.Pairs)
        {
            if (kv.Value is Chest c && c.giftbox.Value)
                return kv.Key.ToPoint();
        }

        return null;
    }

    private static void CollectAllFromGrabMenu(ItemGrabMenu menu)
    {
        if (menu.ItemsToGrabMenu?.actualInventory != null)
        {
            for (int i = menu.ItemsToGrabMenu.actualInventory.Count - 1; i >= 0; i--)
            {
                Item? item = menu.ItemsToGrabMenu.actualInventory[i];
                if (item != null && Game1.player.addItemToInventoryBool(item))
                    menu.ItemsToGrabMenu.actualInventory[i] = null;
            }
        }
        menu.exitThisMenu(playSound: false);
    }
}
