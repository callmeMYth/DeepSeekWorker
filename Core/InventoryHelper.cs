using Microsoft.Xna.Framework;
using StardewValley;
using StardewValley.TerrainFeatures;
using StardewValley.Tools;
using SObject = StardewValley.Object;

namespace DeepSeekWorker.Core;

public sealed class LiveInventoryItemRecord
{
    public int Slot { get; set; }
    public string QualifiedItemId { get; set; } = string.Empty;
    public string ItemId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public int Stack { get; set; }
    public int Quality { get; set; }
    public string Kind { get; set; } = string.Empty; // tool, weapon, object, ring, boots, other
    public int PowerScore { get; set; }
}

/// <summary>
/// Smart inventory capacity helper that understands Stardew Valley item stacking:
/// When the bag has 0 empty slots, the bot does NOT waste time walking home to deposit
/// if the items being gathered/mined/harvested can still stack onto existing partial stacks!
/// </summary>
public static class InventoryHelper
{
    public static bool HasFreeSlot()
    {
        return Game1.player != null && Game1.player.freeSpotsInInventory() > 0;
    }

    /// <summary>
    /// Returns true if the player has an empty slot OR an existing non-full stack matching
    /// <paramref name="itemId"/> (qualified like "(O)388" or unqualified like "388").
    /// </summary>
    public static bool CanAcceptItemId(string? itemId, int? requiredQuality = 0)
    {
        Farmer? p = Game1.player;
        if (p == null)
            return false;

        if (p.freeSpotsInInventory() > 0)
            return true;

        if (string.IsNullOrWhiteSpace(itemId))
            return false;

        string targetUnqualified = StripObjectQualifier(itemId.Trim());

        foreach (Item? existing in p.Items)
        {
            if (existing == null)
                continue;

            int maxStack = existing.maximumStackSize();
            if (maxStack <= 1 || existing.Stack >= maxStack)
                continue;

            bool idMatches =
                string.Equals(existing.ItemId, targetUnqualified, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(existing.QualifiedItemId, itemId, StringComparison.OrdinalIgnoreCase);

            if (!idMatches)
                continue;

            if (requiredQuality.HasValue && existing is SObject obj && obj.Quality != requiredQuality.Value)
                continue;

            return true;
        }

        return false;
    }

    /// <summary>
    /// Returns true if <paramref name="sample"/> can enter the player's inventory
    /// (either via an empty slot or stacking onto an existing compatible stack).
    /// </summary>
    public static bool CanAcceptItem(Item? sample)
    {
        Farmer? p = Game1.player;
        if (p == null)
            return false;

        if (p.freeSpotsInInventory() > 0)
            return true;

        if (sample == null)
            return false;

        foreach (Item? existing in p.Items)
        {
            if (existing == null)
                continue;

            int maxStack = existing.maximumStackSize();
            if (maxStack <= 1 || existing.Stack >= maxStack)
                continue;

            if (existing.canStackWith(sample))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Returns true if at least one of the given item IDs can still be added/stacked into inventory.
    /// </summary>
    public static bool CanAcceptAnyItemId(int? requiredQuality, params string[] itemIds)
    {
        if (HasFreeSlot())
            return true;

        foreach (string id in itemIds)
        {
            if (CanAcceptItemId(id, requiredQuality))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Returns true if an item matching <paramref name="nameOrId"/> (DisplayName / Name / ItemId)
    /// can be added or stacked into inventory.
    /// </summary>
    public static bool CanAcceptByNameOrId(string? nameOrId)
    {
        Farmer? p = Game1.player;
        if (p == null)
            return false;

        if (p.freeSpotsInInventory() > 0)
            return true;

        if (string.IsNullOrWhiteSpace(nameOrId))
            return false;

        string q = nameOrId.Trim();
        foreach (Item? existing in p.Items)
        {
            if (existing == null)
                continue;

            int maxStack = existing.maximumStackSize();
            if (maxStack <= 1 || existing.Stack >= maxStack)
                continue;

            if (string.Equals(existing.ItemId, q, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(existing.QualifiedItemId, q, StringComparison.OrdinalIgnoreCase) ||
                existing.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                existing.Name.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Checks whether a ground object at <paramref name="tile"/> can fit into the player's inventory
    /// (including stacking onto an existing stack of the same item & quality).
    /// </summary>
    public static bool CanAcceptGroundObject(GameLocation loc, Point tile)
    {
        if (HasFreeSlot())
            return true;

        if (loc.objects.TryGetValue(new Vector2(tile.X, tile.Y), out SObject? obj) && obj != null)
        {
            if (CanAcceptItem(obj))
                return true;

            // Ground forage might get promoted by Botanist (Iridium quality=4) or rolled quality on pickup;
            // allow if player has a non-full stack of the same ItemId at Botanist quality or normal quality.
            if (Game1.player != null && Game1.player.professions.Contains(Farmer.botanist))
                return CanAcceptItemId(obj.ItemId, requiredQuality: SObject.bestQuality);

            return CanAcceptItemId(obj.ItemId, requiredQuality: null);
        }

        if (loc.terrainFeatures.TryGetValue(new Vector2(tile.X, tile.Y), out TerrainFeature? tf) &&
            tf is HoeDirt dirt && dirt.crop != null && dirt.crop.forageCrop.Value)
        {
            // Spring Onion = 399, Ginger = 829
            string id = dirt.crop.whichForageCrop.Value == "2" ? "829" : "399";
            return CanAcceptItemId(id, requiredQuality: null);
        }

        return false;
    }

    private static string StripObjectQualifier(string id)
    {
        if (id.StartsWith("(O)", StringComparison.OrdinalIgnoreCase))
            return id.Substring(3);
        return id;
    }

    // ==================== UNIFIED BEST-TOOL & BEST-WEAPON SELECTORS ====================

    public static int ScoreMeleeWeapon(MeleeWeapon w)
    {
        if (w == null)
            return -1;

        if (w.isScythe())
        {
            return w.ItemId switch
            {
                "66" => 180, // Iridium Scythe
                "53" => 120, // Golden Scythe
                _ => 60      // Normal Scythe (47)
            };
        }

        int avgDmg = w.minDamage.Value + w.maxDamage.Value;
        int speedBonus = w.speed.Value * 4;
        int critBonus = (int)(w.critChance.Value * 250f) + (int)(w.critMultiplier.Value * 8f);
        int defBonus = w.addedDefense.Value * 10;
        int enchantBonus = w.enchantments.Count * 40;
        // Strongly prefer real weapons over scythes
        return 1000 + avgDmg * 3 + speedBonus + critBonus + defBonus + enchantBonus;
    }

    public static int ScoreToolPower(Tool tool)
    {
        if (tool == null)
            return -1;

        if (tool is MeleeWeapon mw)
            return ScoreMeleeWeapon(mw);

        if (tool is FishingRod rod)
        {
            int tier = rod.ItemId switch
            {
                "AdvancedIridiumRod" => 500,
                "IridiumRod" => 400,
                "FiberglassRod" => 300,
                "BambooPole" => 200,
                "TrainingRod" => 100,
                _ => rod.UpgradeLevel switch
                {
                    >= 4 => 500,
                    3 => 400,
                    2 => 300,
                    0 => 200,
                    _ => 150
                }
            };
            return tier + rod.enchantments.Count * 35;
        }

        // Pickaxe, Axe, Hoe, WateringCan, Pan, etc.: Iridium(4) > Gold(3) > Steel(2) > Copper(1) > Base(0)
        return 100 + tool.UpgradeLevel * 100 + tool.enchantments.Count * 35;
    }

    public static int FindBestToolSlot<TTool>() where TTool : Tool
    {
        Farmer? p = Game1.player;
        if (p == null)
            return -1;

        int bestSlot = -1;
        int bestScore = int.MinValue;
        for (int i = 0; i < p.Items.Count; i++)
        {
            if (p.Items[i] is TTool t)
            {
                int sc = ScoreToolPower(t);
                if (sc > bestScore)
                {
                    bestScore = sc;
                    bestSlot = i;
                }
            }
        }
        return bestSlot;
    }

    public static int FindBestPickaxeSlot() => FindBestToolSlot<Pickaxe>();
    public static int FindBestAxeSlot() => FindBestToolSlot<Axe>();
    public static int FindBestWateringCanSlot() => FindBestToolSlot<WateringCan>();
    public static int FindBestHoeSlot() => FindBestToolSlot<Hoe>();
    public static int FindBestFishingRodSlot() => FindBestToolSlot<FishingRod>();

    public static int FindBestScytheSlot()
    {
        Farmer? p = Game1.player;
        if (p == null)
            return -1;

        int bestSlot = -1;
        int bestScore = int.MinValue;
        for (int i = 0; i < p.Items.Count; i++)
        {
            if (p.Items[i] is MeleeWeapon w && w.isScythe())
            {
                int sc = ScoreMeleeWeapon(w);
                if (sc > bestScore)
                {
                    bestScore = sc;
                    bestSlot = i;
                }
            }
        }
        return bestSlot;
    }

    /// <summary>
    /// Finds the highest-combat-power melee weapon in inventory (e.g. Galaxy Sword > Obsidian Edge > Rusty Sword).
    /// </summary>
    public static int FindBestWeaponSlot(bool allowScytheFallback = false, bool allowPickaxeFallback = false)
    {
        Farmer? p = Game1.player;
        if (p == null)
            return -1;

        int bestWeaponSlot = -1;
        int bestWeaponScore = int.MinValue;
        int bestScytheSlot = -1;
        int bestScytheScore = int.MinValue;

        for (int i = 0; i < p.Items.Count; i++)
        {
            if (p.Items[i] is MeleeWeapon w)
            {
                int sc = ScoreMeleeWeapon(w);
                if (w.isScythe())
                {
                    if (sc > bestScytheScore)
                    {
                        bestScytheScore = sc;
                        bestScytheSlot = i;
                    }
                }
                else
                {
                    if (sc > bestWeaponScore)
                    {
                        bestWeaponScore = sc;
                        bestWeaponSlot = i;
                    }
                }
            }
        }

        if (bestWeaponSlot >= 0)
            return bestWeaponSlot;
        if (allowScytheFallback && bestScytheSlot >= 0)
            return bestScytheSlot;
        if (allowPickaxeFallback)
            return FindBestPickaxeSlot();
        return -1;
    }

    /// <summary>
    /// Prefers the strongest Scythe (0 stamina, wide arc) for weeds / mine crates, falling back to strongest MeleeWeapon.
    /// </summary>
    public static int FindBestScytheOrWeaponSlot()
    {
        int scythe = FindBestScytheSlot();
        return scythe >= 0 ? scythe : FindBestWeaponSlot(allowScytheFallback: true, allowPickaxeFallback: false);
    }

    // ==================== REAL-TIME INVENTORY SNAPSHOT & FINGERPRINT ====================

    /// <summary>
    /// Fast lightweight hash/fingerprint of current inventory contents so ModEntry can detect any bag change in real time.
    /// </summary>
    public static int ComputeInventoryFingerprint()
    {
        Farmer? p = Game1.player;
        if (p == null)
            return 0;

        unchecked
        {
            int hash = 17;
            hash = hash * 31 + p.MaxItems;
            for (int i = 0; i < p.Items.Count; i++)
            {
                Item? item = p.Items[i];
                if (item == null)
                {
                    hash = hash * 31 + i;
                    continue;
                }
                hash = hash * 31 + i;
                hash = hash * 31 + (item.QualifiedItemId?.GetHashCode(StringComparison.Ordinal) ?? 0);
                hash = hash * 31 + item.Stack;
                hash = hash * 31 + item.Quality;
                if (item is Tool t)
                    hash = hash * 31 + ScoreToolPower(t);
            }
            return hash;
        }
    }

    public static List<LiveInventoryItemRecord> CaptureLiveInventorySnapshot()
    {
        var list = new List<LiveInventoryItemRecord>();
        Farmer? p = Game1.player;
        if (p == null)
            return list;

        for (int i = 0; i < p.Items.Count; i++)
        {
            Item? item = p.Items[i];
            if (item == null)
                continue;

            string kind = item switch
            {
                MeleeWeapon mw => mw.isScythe() ? "tool" : "weapon",
                Tool => "tool",
                SObject => "object",
                StardewValley.Objects.Ring => "ring",
                StardewValley.Objects.Boots => "boots",
                _ => "other"
            };

            list.Add(new LiveInventoryItemRecord
            {
                Slot = i,
                QualifiedItemId = item.QualifiedItemId ?? string.Empty,
                ItemId = item.ItemId ?? string.Empty,
                Name = item.Name ?? string.Empty,
                DisplayName = string.IsNullOrWhiteSpace(item.DisplayName) ? (item.Name ?? string.Empty) : item.DisplayName,
                Stack = item.Stack,
                Quality = item.Quality,
                Kind = kind,
                PowerScore = item is Tool t ? ScoreToolPower(t) : 0
            });
        }

        return list;
    }

    public static Dictionary<string, string> BuildBestToolsSummary()
    {
        var summary = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        Farmer? p = Game1.player;
        if (p == null)
            return summary;

        void AddSlot(string label, int slot)
        {
            if (slot >= 0 && slot < p.Items.Count && p.Items[slot] is Tool t)
            {
                string extra = t is MeleeWeapon mw && !mw.isScythe()
                    ? $"({mw.minDamage.Value}-{mw.maxDamage.Value}攻)"
                    : (t.UpgradeLevel > 0 ? $"(Lv{t.UpgradeLevel})" : string.Empty);
                summary[label] = $"{t.DisplayName}{extra}";
            }
        }

        AddSlot("武器", FindBestWeaponSlot());
        AddSlot("镐子", FindBestPickaxeSlot());
        AddSlot("斧头", FindBestAxeSlot());
        AddSlot("水壶", FindBestWateringCanSlot());
        AddSlot("锄头", FindBestHoeSlot());
        AddSlot("鱼竿", FindBestFishingRodSlot());
        AddSlot("镰刀", FindBestScytheSlot());
        return summary;
    }
}
