using DeepSeekWorker.Input;
using Microsoft.Xna.Framework;
using StardewValley;
using StardewValley.Menus;
using xTile.Dimensions;

namespace DeepSeekWorker.Skills;

/// <summary>
/// Reliable native shop counter locator and ShopMenu item buyer for SeedShop, FishShop, and Blacksmith.
/// Fixes:
/// - Never confuses Pierre's "BuyBackpack" tile with the seed counter!
/// - Properly moves ShopMenu.heldItem into Game1.player inventory after each purchase click!
/// - Handles ShopMenu pagination (currentItemIndex) cleanly.
/// </summary>
public static class ShopHelper
{
    public static Point FindCounterTile(GameLocation loc, string shopKind)
    {
        var layer = loc.Map?.GetLayer("Buildings");
        string kind = shopKind.Trim().ToLowerInvariant();

        if (layer != null)
        {
            for (int x = 0; x < layer.LayerWidth; x++)
            {
                for (int y = 0; y < layer.LayerHeight; y++)
                {
                    var tile = layer.Tiles[x, y];
                    if (tile == null || !tile.Properties.TryGetValue("Action", out var prop))
                        continue;

                    string act = prop.ToString().Trim();
                    if (string.IsNullOrEmpty(act))
                        continue;

                    // Strictly ignore non-shop actions like BuyBackpack / Minecart / Drawers
                    if (act.Contains("Backpack", StringComparison.OrdinalIgnoreCase) ||
                        act.Contains("Minecart", StringComparison.OrdinalIgnoreCase) ||
                        act.Contains("QiCoins", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    bool match = kind switch
                    {
                        "blacksmith" => act.Equals("Blacksmith", StringComparison.OrdinalIgnoreCase)
                            || act.StartsWith("Blacksmith ", StringComparison.OrdinalIgnoreCase),
                        "seedshop" => act.Equals("Buy", StringComparison.OrdinalIgnoreCase)
                            || act.StartsWith("Buy ", StringComparison.OrdinalIgnoreCase)
                            || act.Contains("OpenShop SeedShop", StringComparison.OrdinalIgnoreCase),
                        "fishshop" => act.Equals("Buy", StringComparison.OrdinalIgnoreCase)
                            || act.StartsWith("Buy ", StringComparison.OrdinalIgnoreCase)
                            || act.Contains("OpenShop FishShop", StringComparison.OrdinalIgnoreCase),
                        _ => act.StartsWith("OpenShop", StringComparison.OrdinalIgnoreCase)
                            || act.Equals("Buy", StringComparison.OrdinalIgnoreCase)
                    };

                    if (match)
                        return new Point(x, y);
                }
            }
        }

        // Standard Stardew Valley 1.6 counter fallbacks
        return kind switch
        {
            "seedshop" => new Point(4, 18),
            "fishshop" => new Point(5, 5),
            "blacksmith" => new Point(3, 14),
            _ => new Point(4, 18)
        };
    }

    /// <summary>
    /// Interact with a shop counter tile natively (triggers NPC dialogue or ShopMenu).
    /// Also checks 1 tile behind counter if needed (where vendor stands in Stardew shops).
    /// </summary>
    public static bool TryInteractShopCounter(VirtualPlayer vp, GameLocation loc, Point counterTile)
    {
        vp.FaceTile(counterTile);
        if (loc.checkAction(new Location(counterTile.X, counterTile.Y), Game1.viewport, Game1.player))
            return true;

        // Also check tile directly behind the counter (e.g. Pierre/Willy/Clint standing spot)
        Point behind = new(counterTile.X, counterTile.Y - 1);
        return loc.checkAction(new Location(behind.X, behind.Y), Game1.viewport, Game1.player);
    }

    /// <summary>
    /// Purchase up to <paramref name="quantity"/> units of <c>shop.forSale[forSaleIndex]</c>
    /// using native <see cref="ShopMenu.receiveLeftClick"/>, ensuring <c>shop.heldItem</c> is
    /// safely placed into <see cref="Game1.player"/> inventory after purchase!
    /// </summary>
    public static int PurchaseFromShopMenu(ShopMenu shop, int forSaleIndex, int quantity)
    {
        if (shop == null || forSaleIndex < 0 || forSaleIndex >= shop.forSale.Count || Game1.player == null)
            return 0;

        int maxScroll = Math.Max(0, shop.forSale.Count - shop.forSaleButtons.Count);
        int visibleIdx;
        if (forSaleIndex < shop.forSaleButtons.Count)
        {
            shop.currentItemIndex = 0;
            visibleIdx = forSaleIndex;
        }
        else
        {
            shop.currentItemIndex = Math.Min(forSaleIndex, maxScroll);
            visibleIdx = forSaleIndex - shop.currentItemIndex;
        }

        if (visibleIdx < 0 || visibleIdx >= shop.forSaleButtons.Count)
            return 0;

        Point clickPt = shop.forSaleButtons[visibleIdx].bounds.Center;
        int purchased = 0;

        // Clear any stray heldItem into inventory first
        FlushHeldItemToInventory(shop);

        for (int k = 0; k < quantity; k++)
        {
            if (shop.currentItemIndex + visibleIdx >= shop.forSale.Count)
                break;

            int beforeMoney = Game1.player.Money;
            shop.receiveLeftClick(clickPt.X, clickPt.Y, playSound: false);

            // Critically: transfer bought item from shop cursor (heldItem) into farmer inventory!
            FlushHeldItemToInventory(shop);

            if (Game1.player.Money < beforeMoney || Game1.player.toolBeingUpgraded.Value != null)
            {
                purchased++;
            }
            else
            {
                break;
            }
        }

        FlushHeldItemToInventory(shop);
        return purchased;
    }

    private static void FlushHeldItemToInventory(ShopMenu shop)
    {
        if (shop.heldItem is Item held)
        {
            if (Game1.player.addItemToInventoryBool(held))
                shop.heldItem = null;
        }
    }
}
