using Microsoft.Xna.Framework;
using StardewValley;
using StardewValley.Buildings;
using StardewValley.Locations;

namespace DeepSeekWorker.Movement;

/// <summary>
/// A directed cross-map transition edge from one GameLocation to another,
/// retaining ALL warp/door tiles for that transition so pathfinding can pick the best reachable tile.
/// </summary>
public sealed record LocationTransition(
    string FromLocation,
    string ToLocation,
    List<Point> TriggerTiles,
    bool RequiresActionPress,
    string Description)
{
    public Point PrimaryTile => TriggerTiles.Count > 0 ? TriggerTiles[TriggerTiles.Count / 2] : Point.Zero;
}

/// <summary>
/// Dynamic cross-location warp + LockedDoorWarp + Building door graph + BFS route planner
/// covering Farm, Farmhand Cabin, BusStop, Town, Beach, FishShop, SeedShop, Blacksmith,
/// Mountain, Backwoods, Mine, AdventureGuild, Forest, Woods, Desert, and any modded locations.
/// </summary>
public sealed class LocationGraph
{
    private static readonly Dictionary<string, string> LocationAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["farm"] = "Farm",
        ["农场"] = "Farm",
        ["家"] = "__HOME__",
        ["小屋"] = "__HOME__",
        ["回家"] = "__HOME__",
        ["home"] = "__HOME__",
        ["cabin"] = "__HOME__",
        ["busstop"] = "BusStop",
        ["巴士站"] = "BusStop",
        ["公交站"] = "BusStop",
        ["town"] = "Town",
        ["小镇"] = "Town",
        ["鹈鹕镇"] = "Town",
        ["镇上"] = "Town",
        ["beach"] = "Beach",
        ["沙滩"] = "Beach",
        ["海边"] = "Beach",
        ["海滩"] = "Beach",
        ["fishshop"] = "FishShop",
        ["渔具店"] = "FishShop",
        ["威利"] = "FishShop",
        ["威利家"] = "FishShop",
        ["渔夫"] = "FishShop",
        ["mountain"] = "Mountain",
        ["山脉"] = "Mountain",
        ["山区"] = "Mountain",
        ["罗宾家外"] = "Mountain",
        ["backwoods"] = "Backwoods",
        ["深山小路"] = "Backwoods",
        ["后山"] = "Backwoods",
        ["mine"] = "Mine",
        ["矿洞"] = "Mine",
        ["矿井"] = "Mine",
        ["矿洞大厅"] = "Mine",
        ["forest"] = "Forest",
        ["森林"] = "Forest",
        ["煤矿森林"] = "Forest",
        ["玛妮家外"] = "Forest",
        ["woods"] = "Woods",
        ["秘密森林"] = "Woods",
        ["seedshop"] = "SeedShop",
        ["皮埃尔"] = "SeedShop",
        ["杂货店"] = "SeedShop",
        ["种子店"] = "SeedShop",
        ["blacksmith"] = "Blacksmith",
        ["铁匠铺"] = "Blacksmith",
        ["克林特"] = "Blacksmith",
        ["adventureguild"] = "AdventureGuild",
        ["探险家公会"] = "AdventureGuild",
        ["马龙"] = "AdventureGuild",
        ["desert"] = "Desert",
        ["沙漠"] = "Desert",
        ["saloon"] = "Saloon",
        ["酒馆"] = "Saloon",
        ["酒吧"] = "Saloon",
        ["星之果实餐吧"] = "Saloon",
        ["communitycenter"] = "CommunityCenter",
        ["社区中心"] = "CommunityCenter",
        ["献祭"] = "CommunityCenter",
        ["archaeologyhouse"] = "ArchaeologyHouse",
        ["博物馆"] = "ArchaeologyHouse",
        ["图书馆"] = "ArchaeologyHouse",
        ["冈瑟"] = "ArchaeologyHouse",
        ["jojamart"] = "JojaMart",
        ["joja"] = "JojaMart"
    };

    public static string ResolveLocationName(string rawName)
    {
        if (string.IsNullOrWhiteSpace(rawName))
            return "Farm";

        string trimmed = rawName.Trim();
        if (LocationAliases.TryGetValue(trimmed, out string? mapped))
        {
            if (mapped == "__HOME__")
                return GetPlayerHomeLocationName();
            return mapped;
        }

        foreach (var loc in Game1.locations)
        {
            if (string.Equals(loc.NameOrUniqueName, trimmed, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(loc.Name, trimmed, StringComparison.OrdinalIgnoreCase))
            {
                return loc.NameOrUniqueName;
            }
        }

        return trimmed;
    }

    public static string FormatDisplayName(string? locName)
    {
        if (string.IsNullOrWhiteSpace(locName))
            return "未知地点";

        string resolved = ResolveLocationName(locName);
        if (string.Equals(resolved, GetPlayerHomeLocationName(), StringComparison.OrdinalIgnoreCase))
            return "小屋";

        return resolved.ToLowerInvariant() switch
        {
            "farm" => "农场(Farm)",
            "farmhouse" => "农舍(FarmHouse)",
            "busstop" => "巴士站(BusStop)",
            "town" => "小镇(Town)",
            "beach" => "沙滩(Beach)",
            "fishshop" => "渔具店(FishShop)",
            "mountain" => "山脉(Mountain)",
            "backwoods" => "后山小路(Backwoods)",
            "mine" => "矿洞(Mine)",
            "forest" => "煤矿森林(Forest)",
            "woods" => "秘密森林(Woods)",
            "seedshop" => "皮埃尔杂货店(SeedShop)",
            "blacksmith" => "铁匠铺(Blacksmith)",
            "adventureguild" => "探险家公会(AdventureGuild)",
            "desert" => "沙漠(Desert)",
            "saloon" => "星之果实餐吧(Saloon)",
            "communitycenter" => "社区中心(CommunityCenter)",
            "archaeologyhouse" => "博物馆(ArchaeologyHouse)",
            "jojamart" => "Joja超市(JojaMart)",
            _ => resolved.StartsWith("UndergroundMine", StringComparison.OrdinalIgnoreCase)
                ? $"矿洞{resolved.Substring("UndergroundMine".Length)}层"
                : resolved
        };
    }

    public static string GetPlayerHomeLocationName()
    {
        if (Game1.player != null)
        {
            FarmHouse? home = Utility.getHomeOfFarmer(Game1.player);
            if (home != null)
                return home.NameOrUniqueName;

            if (!string.IsNullOrWhiteSpace(Game1.player.homeLocation.Value))
                return Game1.player.homeLocation.Value;
        }

        return "FarmHouse";
    }

    public static List<Point> FindMineShaftExitTiles(MineShaft shaft)
    {
        var results = new List<Point>();
        var bLayer = shaft.Map?.GetLayer("Buildings");

        // 1. Authoritative scan: Buildings layer TileIndex 115 = upward exit ladder ("ExitMine"),
        //    TileIndex 112 = floor elevator (opens MineElevatorMenu -> click "0" to return to Mine lobby!)
        if (bLayer != null)
        {
            for (int x = 0; x < bLayer.LayerWidth; x++)
            {
                for (int y = 0; y < bLayer.LayerHeight; y++)
                {
                    var tile = bLayer.Tiles[x, y];
                    if (tile != null && tile.TileIndex == 115)
                    {
                        Point p = new(x, y);
                        if (!results.Contains(p))
                            results.Add(p);
                    }
                }
            }

            // Also include floor elevator (112) on 5th-floor levels as a reliable secondary exit to Mine lobby!
            for (int x = 0; x < bLayer.LayerWidth; x++)
            {
                for (int y = 0; y < bLayer.LayerHeight; y++)
                {
                    var tile = bLayer.Tiles[x, y];
                    if (tile != null && tile.TileIndex == 112)
                    {
                        Point p = new(x, y);
                        if (!results.Contains(p))
                            results.Add(p);
                    }
                }
            }
        }

        // 2. Fallback from shaft.tileBeneathLadder / tileBeneathElevator if non-zero
        if (shaft.tileBeneathLadder != Vector2.Zero)
        {
            Point p = new((int)shaft.tileBeneathLadder.X, Math.Max(0, (int)shaft.tileBeneathLadder.Y - 1));
            if (!results.Contains(p))
                results.Add(p);
        }

        if (shaft.tileBeneathElevator != Vector2.Zero)
        {
            Point p = new((int)shaft.tileBeneathElevator.X, Math.Max(0, (int)shaft.tileBeneathElevator.Y - 1));
            if (!results.Contains(p))
                results.Add(p);
        }

        return results;
    }

    public List<LocationTransition>? FindRoute(string startLocationName, string targetLocationName)
    {
        string start = ResolveLocationName(startLocationName);
        string goal = ResolveLocationName(targetLocationName);

        if (string.Equals(start, goal, StringComparison.OrdinalIgnoreCase))
            return new List<LocationTransition>();

        Dictionary<string, List<LocationTransition>> adj = BuildLiveGraph();

        // If currently deep inside UndergroundMine (e.g. UndergroundMine45), scan ALL real exit tiles:
        // TileIndex 115 (upward exit ladder) AND TileIndex 112 (floor elevator -> level 0 lobby)!
        if (start.StartsWith("UndergroundMine", StringComparison.OrdinalIgnoreCase) || Game1.currentLocation is MineShaft)
        {
            if (!adj.TryGetValue(start, out var mineEdges))
            {
                mineEdges = new List<LocationTransition>();
                adj[start] = mineEdges;
            }

            List<Point> exitTiles = new();
            if (Game1.currentLocation is MineShaft shaft)
            {
                exitTiles.AddRange(FindMineShaftExitTiles(shaft));
            }

            if (exitTiles.Count > 0)
            {
                string destLobby = Game1.currentLocation is MineShaft ms && ms.mineLevel >= 121 ? "SkullCave" : "Mine";
                mineEdges.Add(new LocationTransition(start, destLobby, exitTiles, RequiresActionPress: true, "爬梯/坐电梯离开矿洞层"));
            }
        }

        var queue = new Queue<string>();
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { start };
        var parentEdge = new Dictionary<string, LocationTransition>(StringComparer.OrdinalIgnoreCase);

        queue.Enqueue(start);
        while (queue.Count > 0)
        {
            string curr = queue.Dequeue();
            if (!adj.TryGetValue(curr, out var edges))
                continue;

            foreach (var edge in edges)
            {
                if (visited.Contains(edge.ToLocation))
                    continue;

                visited.Add(edge.ToLocation);
                parentEdge[edge.ToLocation] = edge;

                if (string.Equals(edge.ToLocation, goal, StringComparison.OrdinalIgnoreCase))
                {
                    var route = new List<LocationTransition>();
                    string trace = goal;
                    while (parentEdge.TryGetValue(trace, out var step))
                    {
                        route.Add(step);
                        trace = step.FromLocation;
                    }
                    route.Reverse();
                    return route;
                }

                queue.Enqueue(edge.ToLocation);
            }
        }

        return null;
    }

    private Dictionary<string, List<LocationTransition>> BuildLiveGraph()
    {
        var graph = new Dictionary<string, List<LocationTransition>>(StringComparer.OrdinalIgnoreCase);

        void AddEdge(LocationTransition edge)
        {
            if (string.Equals(edge.FromLocation, edge.ToLocation, StringComparison.OrdinalIgnoreCase))
                return;
            if (edge.TriggerTiles.Count == 0)
                return;

            if (!graph.TryGetValue(edge.FromLocation, out var list))
            {
                list = new List<LocationTransition>();
                graph[edge.FromLocation] = list;
            }

            var existing = list.FirstOrDefault(e => string.Equals(e.ToLocation, edge.ToLocation, StringComparison.OrdinalIgnoreCase));
            if (existing == null)
            {
                list.Add(edge);
            }
            else
            {
                foreach (var pt in edge.TriggerTiles)
                {
                    if (!existing.TriggerTiles.Contains(pt))
                        existing.TriggerTiles.Add(pt);
                }
            }
        }

        foreach (GameLocation loc in Game1.locations)
        {
            if (loc == null)
                continue;

            string from = loc.NameOrUniqueName;

            // 1. Standard map warps (preserve ALL tiles in each warp strip!)
            var warpsByTarget = new Dictionary<string, List<Point>>(StringComparer.OrdinalIgnoreCase);
            foreach (Warp w in loc.warps)
            {
                if (string.IsNullOrWhiteSpace(w.TargetName))
                    continue;

                // Skip seasonal/locked/secret warp names that aren't normal walk routes unless directly targeted
                if (!warpsByTarget.TryGetValue(w.TargetName, out var group))
                {
                    group = new List<Point>();
                    warpsByTarget[w.TargetName] = group;
                }
                Point pt = new(w.X, w.Y);
                if (!group.Contains(pt))
                    group.Add(pt);
            }

            foreach (var kv in warpsByTarget)
            {
                var tiles = kv.Value;
                Point rep = tiles[tiles.Count / 2];
                AddEdge(new LocationTransition(
                    FromLocation: from,
                    ToLocation: kv.Key,
                    TriggerTiles: tiles,
                    RequiresActionPress: false,
                    Description: $"{from} -> {kv.Key} ({rep.X},{rep.Y})"));
            }

            // 2. Scan Buildings layer tile Actions for LockedDoorWarp / Warp doors
            //    (This unlocks Town->SeedShop, Town->Blacksmith, Beach->FishShop, Mountain->AdventureGuild, etc.!)
            var bLayer = loc.Map?.GetLayer("Buildings");
            if (bLayer != null)
            {
                for (int x = 0; x < bLayer.LayerWidth; x++)
                {
                    for (int y = 0; y < bLayer.LayerHeight; y++)
                    {
                        var tile = bLayer.Tiles[x, y];
                        if (tile == null || !tile.Properties.TryGetValue("Action", out var prop))
                            continue;

                        string actionStr = prop.ToString().Trim();
                        if (string.IsNullOrEmpty(actionStr))
                            continue;

                        string[] tokens = actionStr.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                        if (tokens.Length >= 4 &&
                            (tokens[0].Equals("LockedDoorWarp", StringComparison.OrdinalIgnoreCase) ||
                             tokens[0].Equals("Warp", StringComparison.OrdinalIgnoreCase)))
                        {
                            // Format: LockedDoorWarp <targetX> <targetY> <targetLocation> [openTime closeTime ...]
                            string targetLoc = tokens[3];
                            AddEdge(new LocationTransition(
                                FromLocation: from,
                                ToLocation: targetLoc,
                                TriggerTiles: new List<Point> { new(x, y) },
                                RequiresActionPress: true,
                                Description: $"{from} 开门进 {targetLoc} ({x},{y})"));
                        }
                    }
                }
            }

            // 3. Farm / Location Buildings (Cabin, Barn, Coop, Shed, etc.)
            if (loc.buildings != null)
            {
                foreach (Building b in loc.buildings)
                {
                    GameLocation? indoors = b?.indoors?.Value;
                    if (b == null || indoors == null)
                        continue;

                    Point doorTile = b.getPointForHumanDoor();
                    AddEdge(new LocationTransition(
                        FromLocation: from,
                        ToLocation: indoors.NameOrUniqueName,
                        TriggerTiles: new List<Point> { doorTile },
                        RequiresActionPress: true,
                        Description: $"{from} 进入建筑 {indoors.NameOrUniqueName} ({doorTile.X},{doorTile.Y})"));

                    if (indoors.warps != null && indoors.warps.Count > 0)
                    {
                        var exitTiles = indoors.warps.Select(w => new Point(w.X, w.Y)).Distinct().ToList();
                        AddEdge(new LocationTransition(
                            FromLocation: indoors.NameOrUniqueName,
                            ToLocation: from,
                            TriggerTiles: exitTiles,
                            RequiresActionPress: false,
                            Description: $"离开 {indoors.NameOrUniqueName} -> {from}"));
                    }
                }
            }
        }

        // 4. Ensure FarmHouse door from Farm is always present
        Farm? farm = Game1.getFarm();
        if (farm != null)
        {
            Point farmHouseDoor = farm.GetMainFarmHouseEntry();
            AddEdge(new LocationTransition(
                FromLocation: farm.NameOrUniqueName,
                ToLocation: "FarmHouse",
                TriggerTiles: new List<Point> { new(farmHouseDoor.X, farmHouseDoor.Y - 1) },
                RequiresActionPress: true,
                Description: "Farm -> FarmHouse"));
        }

        return graph;
    }
}
