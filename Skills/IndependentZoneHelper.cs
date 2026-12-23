using DeepSeekWorker.Core;
using DeepSeekWorker.Movement;
using Microsoft.Xna.Framework;
using StardewModdingAPI;
using StardewValley;
using StardewValley.Buildings;
using StardewValley.Objects;
using StardewValley.TerrainFeatures;
using StardewValley.Tools;
using SObject = StardewValley.Object;

namespace DeepSeekWorker.Skills;

/// <summary>
/// Allocates and manages a dedicated, independent working zone on the Farm for this AI farmhand:
/// - Cleanly separated from the host's main FarmHouse yard, existing buildings, chests, machines, and other players' crops.
/// - Sub-divided into a neat rectangular Crop Plot (e.g. 5x5) + a spaced Artisan Brewing/Processing Workshop
///   (alternating machine columns with walkable aisles so machines never trap the AI!).
/// - Persisted in <see cref="WorkerMemory"/> so daily schedules, farming, and brewing always operate in the same tidy zone.
/// </summary>
public static class IndependentZoneHelper
{
    public static FarmZoneArea? EnsureIndependentZone(Farm farm, WorkerMemory memory, IMonitor? monitor = null)
    {
        FarmZoneArea? existing = memory.GetIndependentZone();
        if (existing != null && IsZoneStillReasonablyValid(farm, existing))
            return existing;

        FarmZoneArea? allocated = AllocateFreshZone(farm, width: 10, height: 8, minHostDist: 12)
            ?? AllocateFreshZone(farm, width: 8, height: 6, minHostDist: 10)
            ?? AllocateFreshZone(farm, width: 8, height: 6, minHostDist: 6);

        if (allocated == null)
        {
            monitor?.Log("[IndependentZone] Could not locate an open independent zone on Farm.", LogLevel.Warn);
            return existing;
        }

        memory.SetIndependentZone(allocated);
        monitor?.Log($"[IndependentZone] Allocated independent Farm zone: {allocated.FormatSummary()}", LogLevel.Info);
        return allocated;
    }

    /// <summary>
    /// Manually pins the AI's independent working zone starting near the player's current Farm tile.
    /// </summary>
    public static FarmZoneArea? PinZoneNearTile(Farm farm, Point anchor, WorkerMemory memory)
    {
        var (mapW, mapH) = TilePathfinder.GetMapSize(farm);
        int width = 10;
        int height = 8;
        int ox = Math.Clamp(anchor.X - 2, 3, Math.Max(3, mapW - width - 3));
        int oy = Math.Clamp(anchor.Y - 2, 3, Math.Max(3, mapH - height - 3));

        FarmZoneArea zone = BuildZoneLayout(farm, ox, oy, width, height, userPinned: true);
        memory.SetIndependentZone(zone);
        return zone;
    }

    private static FarmZoneArea? AllocateFreshZone(Farm farm, int width, int height, int minHostDist)
    {
        var (mapW, mapH) = TilePathfinder.GetMapSize(farm);
        if (mapW < width + 6 || mapH < height + 6)
            return null;

        Point hostEntry = farm.GetMainFarmHouseEntry();
        Point ownCabinDoor = GetOwnCabinDoorTile(farm);

        // Precompute rectangles of all buildings (+ 2-tile safety margin) so we NEVER overlap or block any door!
        var buildingBounds = new List<Rectangle>();
        foreach (Building b in farm.buildings)
        {
            if (b == null) continue;
            buildingBounds.Add(new Rectangle(
                b.tileX.Value - 2,
                b.tileY.Value - 2,
                b.tilesWide.Value + 4,
                b.tilesHigh.Value + 4));
        }

        // Track existing player-placed objects (chests, machines, sprinklers, fences) & existing crops to stay truly independent
        var foreignAnchors = new List<Point>();
        foreach (var kv in farm.objects.Pairs)
        {
            SObject? o = kv.Value;
            if (o == null || o.IsWeeds() || o.IsTwig() || o.IsBreakableStone())
                continue;
            foreignAnchors.Add(kv.Key.ToPoint());
        }
        var existingCrops = new List<Point>();
        foreach (var kv in farm.terrainFeatures.Pairs)
        {
            if (kv.Value is HoeDirt d && d.crop != null)
                existingCrops.Add(kv.Key.ToPoint());
        }

        int bestScore = int.MinValue;
        Point bestOrigin = Point.Zero;
        bool found = false;

        int cropW = width >= 10 ? 5 : 4;
        int cropH = height >= 8 ? 5 : 4;

        // Precompute tile states ONCE in O(mapW * mapH) (~1ms!) instead of re-querying Farm properties 200k+ times!
        var clumpOccupied = new bool[mapW, mapH];
        foreach (var clump in farm.resourceClumps)
        {
            if (clump == null) continue;
            int cx = (int)clump.Tile.X;
            int cy = (int)clump.Tile.Y;
            for (int dx = 0; dx < clump.width.Value; dx++)
            {
                for (int dy = 0; dy < clump.height.Value; dy++)
                {
                    int tx = cx + dx;
                    int ty = cy + dy;
                    if (tx >= 0 && ty >= 0 && tx < mapW && ty < mapH)
                        clumpOccupied[tx, ty] = true;
                }
            }
        }

        // Grid flags: bit0=blocked, bit1=diggable, bit2=usable, upper bits=debrisCost
        var blockedGrid = new bool[mapW, mapH];
        var diggableGrid = new bool[mapW, mapH];
        var usableGrid = new bool[mapW, mapH];
        var debrisGrid = new byte[mapW, mapH];

        for (int x = 3; x < mapW - 3; x++)
        {
            for (int y = 5; y < mapH - 3; y++)
            {
                Vector2 v = new(x, y);
                if (clumpOccupied[x, y] || farm.isWaterTile(x, y) || !farm.isTilePassable(v))
                {
                    blockedGrid[x, y] = true;
                    continue;
                }

                byte debris = 0;
                if (farm.terrainFeatures.TryGetValue(v, out TerrainFeature? tf))
                {
                    if (tf is FruitTree || tf is Flooring)
                    {
                        blockedGrid[x, y] = true;
                        continue;
                    }
                    if (tf is Tree) debris += 3;
                    else if (tf is Grass) debris += 1;
                }

                if (farm.objects.TryGetValue(v, out SObject? obj) && obj != null)
                {
                    if (obj.IsWeeds() || obj.IsTwig() || obj.IsBreakableStone())
                        debris += 1;
                    else
                    {
                        blockedGrid[x, y] = true;
                        continue;
                    }
                }

                bool dig = farm.doesTileHaveProperty(x, y, "Diggable", "Back") != null;
                diggableGrid[x, y] = dig;
                usableGrid[x, y] = dig || farm.isTilePlaceable(v);
                debrisGrid[x, y] = debris;
            }
        }

        for (int ox = 4; ox <= mapW - width - 4; ox += 2)
        {
            for (int oy = 6; oy <= mapH - height - 4; oy += 2)
            {
                Rectangle zoneRect = new(ox, oy, width, height);
                Point center = new(ox + width / 2, oy + height / 2);

                int hostDist = Math.Abs(center.X - hostEntry.X) + Math.Abs(center.Y - hostEntry.Y);
                if (hostDist < minHostDist)
                    continue;

                if (buildingBounds.Any(r => r.Intersects(zoneRect)))
                    continue;

                // Keep clear of other players' chests, machines, fences, etc.
                bool touchesForeignObj = false;
                foreach (Point fa in foreignAnchors)
                {
                    if (fa.X >= ox - 2 && fa.X <= ox + width + 1 && fa.Y >= oy - 2 && fa.Y <= oy + height + 1)
                    {
                        touchesForeignObj = true;
                        break;
                    }
                }
                if (touchesForeignObj)
                    continue;

                // Keep independent from existing crops planted by host/friends
                bool touchesForeignCrop = false;
                foreach (Point cp in existingCrops)
                {
                    if (cp.X >= ox - 3 && cp.X <= ox + width + 2 && cp.Y >= oy - 3 && cp.Y <= oy + height + 2)
                    {
                        touchesForeignCrop = true;
                        break;
                    }
                }
                if (touchesForeignCrop)
                    continue;

                int totalTiles = width * height;
                int cropAreaTiles = cropW * cropH;
                int diggableCropTiles = 0;
                int usableTiles = 0;
                int clearableDebris = 0;
                int blockedTiles = 0;

                for (int x = ox; x < ox + width; x++)
                {
                    for (int y = oy; y < oy + height; y++)
                    {
                        if (blockedGrid[x, y])
                        {
                            blockedTiles++;
                            continue;
                        }

                        if (x < ox + cropW && y < oy + cropH && diggableGrid[x, y])
                            diggableCropTiles++;
                        if (usableGrid[x, y])
                            usableTiles++;
                        clearableDebris += debrisGrid[x, y];
                    }
                }

                // Require clean open land: almost no permanent obstacles and >= 80% diggable crop sub-zone!
                if (blockedTiles > 2 || diggableCropTiles < (int)(cropAreaTiles * 0.80f) || usableTiles < (int)(totalTiles * 0.82f))
                    continue;

                // Score: favor clean open flat ground, comfortably independent from host, reasonably convenient to own cabin!
                int score = diggableCropTiles * 12 + usableTiles * 4 - blockedTiles * 40 - clearableDebris * 3;

                // Ideal independence distance from host farmhouse: 15-36 tiles
                if (hostDist >= 15 && hostDist <= 38)
                    score += 60;
                else if (hostDist > 38)
                    score += Math.Max(0, 50 - (hostDist - 38));

                // Bonus for being reasonably convenient to our own multiplayer Cabin (without hugging the cabin door!)
                if (ownCabinDoor != Point.Zero)
                {
                    int cabinDist = Math.Abs(center.X - ownCabinDoor.X) + Math.Abs(center.Y - ownCabinDoor.Y);
                    if (cabinDist >= 6 && cabinDist <= 22)
                        score += 80 - cabinDist * 2;
                    else
                        score -= Math.Min(40, cabinDist);
                }

                if (score > bestScore)
                {
                    bestScore = score;
                    bestOrigin = new Point(ox, oy);
                    found = true;
                }
            }
        }

        return found ? BuildZoneLayout(farm, bestOrigin.X, bestOrigin.Y, width, height, userPinned: false) : null;
    }

    private static FarmZoneArea BuildZoneLayout(Farm farm, int ox, int oy, int width, int height, bool userPinned)
    {
        int cropW = width >= 10 ? 5 : 4;
        int cropH = height >= 8 ? 5 : 4;

        // Crop plot on the left (e.g. 5x5), 1-tile walking aisle in the middle, Artisan Workshop on the right!
        int brewMinX = ox + cropW + 1;
        int brewMaxX = ox + width - 1;
        int brewMinY = oy;
        int brewMaxY = oy + height - 1;

        Point coopSpot = FindNearbyCoopReferenceSpot(farm, ox, oy, width, height);

        return new FarmZoneArea
        {
            LocationName = "Farm",
            OriginX = ox,
            OriginY = oy,
            Width = width,
            Height = height,
            CropMinX = ox,
            CropMinY = oy,
            CropMaxX = ox + cropW - 1,
            CropMaxY = oy + cropH - 1,
            BrewMinX = brewMinX,
            BrewMinY = brewMinY,
            BrewMaxX = brewMaxX,
            BrewMaxY = brewMaxY,
            CoopSpotX = coopSpot.X,
            CoopSpotY = coopSpot.Y,
            UserPinned = userPinned
        };
    }

    private static Point FindNearbyCoopReferenceSpot(Farm farm, int ox, int oy, int width, int height)
    {
        var (w, h) = TilePathfinder.GetMapSize(farm);
        // Check a tidy 6x3 pad right below or right next to our independent zone
        Point[] candidates =
        {
            new(ox, oy + height + 1),
            new(ox + width + 2, oy),
            new(ox, Math.Max(4, oy - 5)),
            new(Math.Max(4, ox - 8), oy)
        };

        foreach (Point c in candidates)
        {
            if (c.X < 3 || c.Y < 4 || c.X + 6 >= w - 3 || c.Y + 3 >= h - 3)
                continue;

            bool ok = true;
            for (int dx = 0; dx < 6 && ok; dx++)
            {
                for (int dy = 0; dy < 3 && ok; dy++)
                {
                    Vector2 v = new(c.X + dx, c.Y + dy);
                    if (farm.isWaterTile(c.X + dx, c.Y + dy) || !farm.isTilePassable(v))
                        ok = false;
                }
            }
            if (ok)
                return c;
        }

        return new Point(ox, Math.Min(h - 6, oy + height + 1));
    }

    private static bool IsZoneStillReasonablyValid(Farm farm, FarmZoneArea zone)
    {
        var (w, h) = TilePathfinder.GetMapSize(farm);
        if (zone.OriginX < 1 || zone.OriginY < 1 || zone.OriginX + zone.Width >= w || zone.OriginY + zone.Height >= h)
            return false;

        Rectangle cropRect = new(zone.CropMinX, zone.CropMinY, zone.CropMaxX - zone.CropMinX + 1, zone.CropMaxY - zone.CropMinY + 1);
        foreach (Building b in farm.buildings)
        {
            if (b == null) continue;
            Rectangle bRect = new(b.tileX.Value, b.tileY.Value, b.tilesWide.Value, b.tilesHigh.Value);
            if (bRect.Intersects(cropRect))
                return false;
        }

        return true;
    }

    /// <summary>
    /// Finds the next clearable natural debris tile (weed, stone, twig, dead crop, or wild tree)
    /// inside our independent zone so we can neatly reclaim the land before hoeing or placing machines!
    /// Never touches live crops, chests, machines, or fences.
    /// </summary>
    public static bool FindNextDebrisInSubZone(
        Farm farm,
        int minX,
        int minY,
        int maxX,
        int maxY,
        Point origin,
        HashSet<Point> skipped,
        out Point debrisTile,
        out int toolSlot)
    {
        debrisTile = Point.Zero;
        toolSlot = -1;
        int bestDist = int.MaxValue;

        for (int x = minX; x <= maxX; x++)
        {
            for (int y = minY; y <= maxY; y++)
            {
                Point p = new(x, y);
                if (skipped.Contains(p))
                    continue;

                Vector2 v = new(x, y);
                int slot = -1;

                if (farm.objects.TryGetValue(v, out SObject? obj) && obj != null)
                {
                    if (obj.IsWeeds())
                        slot = FindScytheOrWeaponSlot();
                    else if (obj.IsTwig())
                        slot = FindToolSlot<Axe>();
                    else if (obj.IsBreakableStone())
                        slot = FindToolSlot<Pickaxe>();
                }
                else if (farm.terrainFeatures.TryGetValue(v, out TerrainFeature? tf) && tf != null)
                {
                    if (tf is Tree)
                        slot = FindToolSlot<Axe>();
                    else if (tf is HoeDirt dirt && dirt.crop != null && dirt.crop.dead.Value)
                        slot = FindScytheOrWeaponSlot();
                }

                if (slot < 0)
                    continue;

                int dist = Math.Abs(x - origin.X) + Math.Abs(y - origin.Y);
                if (dist < bestDist)
                {
                    bestDist = dist;
                    debrisTile = p;
                    toolSlot = slot;
                }
            }
        }

        return toolSlot >= 0;
    }

    /// <summary>
    /// Finds the next neat, aisle-preserving tile inside the independent Artisan Workshop sub-zone
    /// for placing a Keg, Preserves Jar, Mayonnaise Machine, Cheese Press, or Dehydrator!
    /// Places machines on alternating columns (even offsets from BrewMinX) so every machine always has an open walkway beside it.
    /// </summary>
    public static Point? FindNextWorkshopMachineTile(
        Farm farm,
        FarmZoneArea zone,
        SObject machineItem,
        HashSet<Point> skipped)
    {
        var (mapW, mapH) = TilePathfinder.GetMapSize(farm);

        // Pass 1: neat alternating columns inside Brew sub-zone (e.g., BrewMinX and BrewMinX+2)
        for (int colOffset = 0; colOffset <= Math.Max(4, zone.BrewMaxX - zone.BrewMinX + 4); colOffset += 2)
        {
            int x = zone.BrewMinX + colOffset;
            if (x < 2 || x >= mapW - 2)
                continue;

            for (int y = zone.BrewMinY; y <= Math.Min(mapH - 3, zone.BrewMaxY + 2); y++)
            {
                Point p = new(x, y);
                if (skipped.Contains(p))
                    continue;

                Vector2 v = new(x, y);
                if (farm.objects.ContainsKey(v) || farm.terrainFeatures.ContainsKey(v))
                    continue;
                if (farm.isWaterTile(x, y) || !machineItem.canBePlacedHere(farm, v))
                    continue;

                // Ensure at least one open horizontal aisle beside this machine so AI can always reach it!
                bool leftOpen = TilePathfinder.IsTileWalkable(farm, new Point(x - 1, y), null);
                bool rightOpen = TilePathfinder.IsTileWalkable(farm, new Point(x + 1, y), null);
                if (!leftOpen && !rightOpen)
                    continue;

                return p;
            }
        }

        return null;
    }

    /// <summary>Checks whether any Scarecrow / Deluxe Scarecrow already covers our independent crop sub-zone.</summary>
    public static bool HasScarecrowCoveringZone(Farm farm, FarmZoneArea zone)
    {
        Point center = zone.GetCropCenter();
        foreach (var kv in farm.objects.Pairs)
        {
            SObject? o = kv.Value;
            if (o == null || !o.IsScarecrow())
                continue;

            int radius = o.GetRadiusForScarecrow();
            Point t = kv.Key.ToPoint();
            double dist = Math.Sqrt((t.X - center.X) * (t.X - center.X) + (t.Y - center.Y) * (t.Y - center.Y));
            if (dist <= Math.Max(6, radius - 2))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Picks a neat perimeter tile right beside the independent crop plot for a Scarecrow
    /// so its 8-tile radius protects 100% of the crops without taking up a farming tile or blocking aisles!
    /// </summary>
    public static Point? FindScarecrowTileForZone(Farm farm, FarmZoneArea zone, SObject scarecrowItem, HashSet<Point> skipped)
    {
        int midX = (zone.CropMinX + zone.CropMaxX) / 2;
        int midY = (zone.CropMinY + zone.CropMaxY) / 2;

        // Prioritize tidy perimeter spots right above/below/left of crop sub-zone (keeps central aisle clean!)
        Point[] candidates =
        {
            new(midX, zone.CropMinY - 1),
            new(midX, zone.CropMaxY + 1),
            new(zone.CropMinX - 1, midY),
            new(zone.CropMaxX + 1, zone.CropMinY),
            new(zone.CropMaxX + 1, zone.CropMaxY),
            new(zone.CropMinX, zone.CropMinY - 1),
            new(zone.CropMaxX, zone.CropMinY - 1),
            new(zone.CropMinX, zone.CropMaxY + 1),
            new(zone.CropMaxX, zone.CropMaxY + 1)
        };

        foreach (Point p in candidates)
        {
            if (skipped.Contains(p))
                continue;
            Vector2 v = new(p.X, p.Y);
            if (farm.objects.ContainsKey(v) || farm.terrainFeatures.ContainsKey(v))
                continue;
            if (farm.isWaterTile(p.X, p.Y) || !scarecrowItem.canBePlacedHere(farm, v))
                continue;
            return p;
        }

        return null;
    }

    /// <summary>Counts sprinklers already placed inside the independent crop sub-zone.</summary>
    public static int CountSprinklersInZone(Farm farm, FarmZoneArea zone)
    {
        int count = 0;
        foreach (var kv in farm.objects.Pairs)
        {
            if (kv.Value != null && kv.Value.IsSprinkler() && zone.ContainsCropTile(kv.Key.ToPoint()))
                count++;
        }
        return count;
    }

    /// <summary>
    /// Picks the optimal grid tile inside the independent crop sub-zone for a Sprinkler,
    /// Quality Sprinkler (3x3), or Iridium Sprinkler (5x5), strictly avoiding overwriting live crops!
    /// </summary>
    public static Point? FindSprinklerTileForZone(Farm farm, FarmZoneArea zone, SObject sprinklerItem, HashSet<Point> skipped)
    {
        var candidates = new List<Point>();
        int midX = (zone.CropMinX + zone.CropMaxX) / 2;
        int midY = (zone.CropMinY + zone.CropMaxY) / 2;

        if (sprinklerItem.ItemId == "645" || sprinklerItem.Name.Contains("Iridium", StringComparison.OrdinalIgnoreCase))
        {
            // Iridium Sprinkler (5x5): dead center covers all 24 surrounding tiles!
            candidates.Add(new Point(midX, midY));
        }
        else if (sprinklerItem.ItemId == "621" || sprinklerItem.Name.Contains("Quality", StringComparison.OrdinalIgnoreCase))
        {
            // Quality Sprinkler (3x3): neat 3-tile spaced centers inside the crop plot!
            for (int x = zone.CropMinX + 1; x <= zone.CropMaxX; x += 3)
            {
                for (int y = zone.CropMinY + 1; y <= zone.CropMaxY; y += 3)
                    candidates.Add(new Point(x, y));
            }
            candidates.Add(new Point(midX, midY));
        }
        else
        {
            // Basic Sprinkler (4-cardinal cross): knight-step spacing
            for (int x = zone.CropMinX + 1; x <= zone.CropMaxX - 1; x += 2)
            {
                for (int y = zone.CropMinY + 1; y <= zone.CropMaxY - 1; y += 2)
                    candidates.Add(new Point(x, y));
            }
        }

        // Add any remaining empty tiles inside the crop plot as fallback
        for (int x = zone.CropMinX; x <= zone.CropMaxX; x++)
        {
            for (int y = zone.CropMinY; y <= zone.CropMaxY; y++)
            {
                Point p = new(x, y);
                if (!candidates.Contains(p))
                    candidates.Add(p);
            }
        }

        foreach (Point p in candidates)
        {
            if (skipped.Contains(p))
                continue;

            Vector2 v = new(p.X, p.Y);
            if (farm.objects.ContainsKey(v) || farm.isWaterTile(p.X, p.Y))
                continue;

            // Never crush a live planted crop! Empty HoeDirt or bare diggable ground is safe.
            if (farm.terrainFeatures.TryGetValue(v, out TerrainFeature? tf))
            {
                if (tf is HoeDirt dirt && dirt.crop != null && !dirt.crop.dead.Value)
                    continue;
                if (tf is not HoeDirt)
                    continue;
            }

            if (sprinklerItem.canBePlacedHere(farm, v))
                return p;
        }

        return null;
    }

    /// <summary>
    /// Picks a convenient chest placement spot right at the edge of the independent working zone
    /// (between crop plot and workshop, never blocking walkways!).
    /// </summary>
    public static Point? FindZoneChestTile(Farm farm, FarmZoneArea zone, SObject chestItem, HashSet<Point> skipped)
    {
        Point[] candidates =
        {
            new(zone.CropMaxX + 1, zone.OriginY - 1),
            new(zone.CropMaxX, zone.OriginY - 1),
            new(zone.BrewMinX, zone.OriginY - 1),
            new(zone.CropMaxX + 1, zone.OriginY + zone.Height),
            new(zone.BrewMinX, zone.OriginY + zone.Height),
            new(zone.CropMinX - 1, zone.CropMinY)
        };

        foreach (Point p in candidates)
        {
            if (skipped.Contains(p))
                continue;
            Vector2 v = new(p.X, p.Y);
            if (farm.objects.ContainsKey(v) || farm.terrainFeatures.ContainsKey(v))
                continue;
            if (farm.isWaterTile(p.X, p.Y) || !chestItem.canBePlacedHere(farm, v))
                continue;

            Point[] dirs = { new(0, -1), new(1, 0), new(0, 1), new(-1, 0) };
            if (dirs.Count(d => TilePathfinder.IsTileWalkable(farm, new Point(p.X + d.X, p.Y + d.Y), null)) >= 2)
                return p;
        }

        return null;
    }

    /// <summary>
    /// Finds the best mature untapped tree on the Farm for placing a Tapper / Heavy Tapper,
    /// strongly prioritizing Oak trees (produces Oak Resin for Kegs!) near our independent zone.
    /// </summary>
    public static Point? FindBestTappableTreeOnFarm(Farm farm, Point preferredNear, HashSet<Point> skipped)
    {
        Point? best = null;
        int bestScore = int.MaxValue;

        foreach (var kv in farm.terrainFeatures.Pairs)
        {
            if (kv.Value is not Tree tree)
                continue;
            if (tree.growthStage.Value < 5 || tree.stump.Value || tree.tapped.Value)
                continue;

            Point tile = kv.Key.ToPoint();
            if (skipped.Contains(tile))
                continue;
            if (farm.objects.ContainsKey(kv.Key))
                continue;

            // Must have at least 1 walkable adjacent tile so AI can walk up and hang the Tapper
            Point[] dirs = { new(0, -1), new(1, 0), new(0, 1), new(-1, 0) };
            if (!dirs.Any(d => TilePathfinder.IsTileWalkable(farm, new Point(tile.X + d.X, tile.Y + d.Y), null)))
                continue;

            int dist = Math.Abs(tile.X - preferredNear.X) + Math.Abs(tile.Y - preferredNear.Y);
            // Strongly prefer Oak tree ("1" / Tree.bushyTree) for Keg Oak Resin, then Maple ("2"), then Pine ("3")
            int treeTypeBonus = tree.treeType.Value == Tree.bushyTree
                ? -500
                : (tree.treeType.Value == Tree.leafyTree ? -200 : 0);

            int score = dist + treeTypeBonus;
            if (score < bestScore)
            {
                bestScore = score;
                best = tile;
            }
        }

        return best;
    }

    private static Point GetOwnCabinDoorTile(Farm farm)
    {
        string homeName = LocationGraph.GetPlayerHomeLocationName();
        foreach (Building b in farm.buildings)
        {
            if (b?.indoors?.Value != null &&
                string.Equals(b.indoors.Value.NameOrUniqueName, homeName, StringComparison.OrdinalIgnoreCase))
            {
                return b.getPointForHumanDoor();
            }
        }
        return Point.Zero;
    }

    private static int FindToolSlot<TTool>() where TTool : Tool => InventoryHelper.FindBestToolSlot<TTool>();

    private static int FindScytheOrWeaponSlot() => InventoryHelper.FindBestScytheOrWeaponSlot();
}
