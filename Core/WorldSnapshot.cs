using DeepSeekWorker.Movement;
using DeepSeekWorker.Skills;
using Microsoft.Xna.Framework;
using Newtonsoft.Json;
using StardewValley;
using StardewValley.Locations;
using StardewValley.Monsters;
using StardewValley.Objects;
using StardewValley.TerrainFeatures;
using StardewValley.Tools;
using SObject = StardewValley.Object;

namespace DeepSeekWorker.Core;

/// <summary>
/// Exports a compact, low-token JSON snapshot of the current game state
/// (including full year/season/day/totalDays/weather/luck/festival)
/// appended at the end of user messages for maximum prompt-cache reuse.
/// </summary>
public static class WorldSnapshot
{
    private const int NearbyScanRadius = 18;

    private static readonly string[] WeekdayZh = { "周一", "周二", "周三", "周四", "周五", "周六", "周日" };
    private static readonly string[] WeekdayEn = { "Mon", "Tue", "Wed", "Thu", "Fri", "Sat", "Sun" };

    public static string GetSeasonZh(string? seasonKey) => (seasonKey ?? string.Empty).ToLowerInvariant() switch
    {
        "spring" => "春",
        "summer" => "夏",
        "fall" => "秋",
        "winter" => "冬",
        _ => seasonKey ?? "?"
    };

    public static string GetWeatherZh(string? weatherId) => (weatherId ?? string.Empty) switch
    {
        "Sun" => "晴",
        "Rain" => "雨",
        "Storm" => "雷雨",
        "GreenRain" => "绿雨",
        "Snow" => "雪",
        "Wind" => "微风",
        "Festival" => "节日晴",
        "Wedding" => "婚礼晴",
        _ => string.IsNullOrWhiteSpace(weatherId) ? "晴" : weatherId
    };

    /// <summary>Zero-token human-readable date & day summary for @ai day / @ai status.</summary>
    public static string FormatDateSummary()
    {
        if (Game1.player == null)
            return "游戏未就绪";

        int year = Game1.year;
        int dom = Game1.dayOfMonth;
        int totalDays = Game1.Date.TotalDays + 1;
        uint daysPlayed = Game1.stats?.DaysPlayed ?? (uint)totalDays;
        int daysLeft = Math.Max(0, 28 - dom);
        string seasonZh = GetSeasonZh(Game1.currentSeason);
        string weekday = WeekdayZh[Math.Clamp((dom - 1) % 7, 0, 6)];

        string todayWeather = Game1.isGreenRain ? "绿雨"
            : Game1.isLightning ? "雷雨"
            : Game1.isRaining ? "雨"
            : Game1.isSnowing ? "雪"
            : "晴";
        string tomorrowWeather = GetWeatherZh(Game1.weatherForTomorrow);
        bool isFestival = Utility.isFestivalDay() || Utility.IsPassiveFestivalDay();
        string festText = isFestival ? " | 今日有节日" : string.Empty;
        double luck = Math.Round(Game1.player.DailyLuck, 3);

        return $"第{year}年 {seasonZh}季 第{dom}天({weekday}) | 累计第{totalDays}天(已玩{daysPlayed}天, 距换季剩{daysLeft}天) | 时间:{Game1.timeOfDay} | 天气:{todayWeather}(明日:{tomorrowWeather}) | 运势:{luck:+0.###;-0.###;0}{festText}";
    }

    public static string BuildCompactJson(
        string currentTaskSummary,
        PendingSpendRequest? pendingSpend = null,
        WorkerMemory? memory = null,
        IReadOnlyList<string>? planQueue = null)
    {
        if (Game1.player == null || Game1.currentLocation == null)
            return "{}";

        Farmer p = Game1.player;
        GameLocation loc = Game1.currentLocation;
        Point tile = p.TilePoint;

        var tools = new List<string>();
        var toolLevels = new Dictionary<string, int>();
        var bagSummary = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        int foodStacks = 0;

        foreach (Item? item in p.Items)
        {
            if (item == null)
                continue;

            if (item is Tool t)
            {
                tools.Add(t.Name);
                if (t is Pickaxe) toolLevels["Pickaxe"] = t.UpgradeLevel;
                else if (t is Axe) toolLevels["Axe"] = t.UpgradeLevel;
                else if (t is WateringCan) toolLevels["WateringCan"] = t.UpgradeLevel;
                else if (t is Hoe) toolLevels["Hoe"] = t.UpgradeLevel;
            }
            else
            {
                if (item is SObject o && RestockFoodSkill.IsAllowedConsumptionFood(o))
                    foodStacks++;

                string label = string.IsNullOrWhiteSpace(item.DisplayName) ? item.Name : item.DisplayName;
                bagSummary[label] = bagSummary.GetValueOrDefault(label) + item.Stack;
            }
        }

        // Summarize nearby interactables within radius 18 to stay tiny in token size
        int trees = 0, rocks = 0, weeds = 0, chests = 0, monsters = 0;
        var nearbyForage = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (var kv in loc.terrainFeatures.Pairs)
        {
            if (kv.Value is Tree && WithinRadius(tile, kv.Key.ToPoint(), NearbyScanRadius))
                trees++;
        }

        foreach (var kv in loc.objects.Pairs)
        {
            if (kv.Value == null || !WithinRadius(tile, kv.Key.ToPoint(), NearbyScanRadius))
                continue;

            SObject obj = kv.Value;
            if (obj is Chest c && c.playerChest.Value)
                chests++;
            else if (obj.IsBreakableStone())
                rocks++;
            else if (obj.IsWeeds())
                weeds++;
            else if (obj.IsSpawnedObject && !obj.IsTwig())
            {
                string n = obj.DisplayName;
                nearbyForage[n] = nearbyForage.GetValueOrDefault(n) + 1;
            }
        }

        foreach (NPC npc in loc.characters)
        {
            if (npc is Monster m && m.Health > 0 && WithinRadius(tile, m.TilePoint, NearbyScanRadius))
                monsters++;
        }

        List<string> liveMonsterTypes = monsters > 0
            ? MonsterCatalog.SummarizeLiveMonstersInLocation(loc, 6)
            : new List<string>();

        int? mineLevel = loc is MineShaft ms ? ms.mineLevel : null;
        int dom = Game1.dayOfMonth;
        bool isFestival = Utility.isFestivalDay() || Utility.IsPassiveFestivalDay();

        string weather = Game1.isGreenRain ? "GreenRain"
            : Game1.isLightning ? "Storm"
            : Game1.isRaining ? "Rain"
            : Game1.isSnowing ? "Snow"
            : "Sun";

        string? upgradingTool = p.toolBeingUpgraded.Value != null
            ? $"{p.toolBeingUpgraded.Value.Name}(daysLeft={p.daysLeftForToolUpgrade.Value})"
            : null;
        string? pendingSpendText = pendingSpend != null
            ? $"{pendingSpend.Purpose}({pendingSpend.CostGold}g)"
            : null;
        int shipPending = EarnMoneySkill.EstimateCurrentShippingBinValue();
        var storedOwnTools = memory?.GetOwnedToolsSnapshot()
            .Where(t => t.StoredInOwnChest)
            .Select(t => $"{t.Name}(Lv{t.UpgradeLevel})")
            .ToArray();
        var otherOnlinePlayers = Game1.getOnlineFarmers()
            .Where(f => f != null && f.UniqueMultiplayerID != p.UniqueMultiplayerID)
            .Select(f => $"{f.Name}({f.currentLocation?.NameOrUniqueName ?? "?"})")
            .ToArray();

        var savedZone = memory?.GetIndependentZone();
        var dailySchedule = memory?.GetDailySchedule()
            .Where(s => s.Enabled)
            .Select(s => s.TitleZh)
            .ToArray();
        var bestTools = InventoryHelper.BuildBestToolsSummary();
        var customDiet = memory?.GetCustomAllowedFoods();

        var payload = new
        {
            year = Game1.year,
            season = Game1.currentSeason,
            day = dom,
            weekday = WeekdayEn[Math.Clamp((dom - 1) % 7, 0, 6)],
            totalDays = Game1.Date.TotalDays + 1,
            daysPlayed = Game1.stats?.DaysPlayed ?? (uint)(Game1.Date.TotalDays + 1),
            daysLeftInSeason = Math.Max(0, 28 - dom),
            festival = isFestival ? true : (bool?)null,
            time = Game1.timeOfDay,
            weather,
            tomorrowWeather = Game1.weatherForTomorrow,
            luck = Math.Round(p.DailyLuck, 3),
            money = p.Money,
            shipBinEst = shipPending > 0 ? shipPending : (int?)null,
            loc = loc.NameOrUniqueName,
            mineLv = mineLevel,
            deepestMine = MineSkill.GetUnlockedMineDepth(),
            onlinePlayers = otherOnlinePlayers.Length > 0 ? otherOnlinePlayers : null,
            home = LocationGraph.GetPlayerHomeLocationName(),
            pos = new[] { tile.X, tile.Y },
            hp = $"{p.health}/{p.maxHealth}",
            stamina = $"{(int)p.Stamina}/{p.MaxStamina}",
            freeSlots = p.freeSpotsInInventory(),
            foodStacks,
            task = currentTaskSummary,
            planQueue = planQueue is { Count: > 0 } ? planQueue : null,
            savedPlan = (planQueue == null || planQueue.Count == 0) && memory != null
                ? memory.GetSavedPlan().Select(s => s.Summary).ToArray() is { Length: > 0 } sp ? sp : null
                : null,
            zone = savedZone != null ? $"Farm({savedZone.OriginX},{savedZone.OriginY},{savedZone.Width}x{savedZone.Height})" : null,
            dailySchedule = dailySchedule is { Length: > 0 } ? dailySchedule : null,
            bestTools = bestTools.Count > 0 ? bestTools : null,
            customDiet = customDiet is { Count: > 0 } ? customDiet : null,
            toolLevels,
            storedOwnTools = storedOwnTools is { Length: > 0 } ? storedOwnTools : null,
            upgradingTool,
            pendingSpend = pendingSpendText,
            tools,
            bag = bagSummary.Take(14).Select(kv => $"{kv.Key}x{kv.Value}").ToArray(),
            nearby = new
            {
                trees,
                rocks,
                weeds,
                chests,
                monsters,
                monsterTypes = liveMonsterTypes.Count > 0 ? liveMonsterTypes.ToArray() : null,
                forage = nearbyForage.Take(6).Select(kv => $"{kv.Key}x{kv.Value}").ToArray()
            }
        };

        return JsonConvert.SerializeObject(payload, Formatting.None, new JsonSerializerSettings
        {
            NullValueHandling = NullValueHandling.Ignore
        });
    }

    private static bool WithinRadius(Point a, Point b, int radius)
    {
        return Math.Abs(a.X - b.X) <= radius && Math.Abs(a.Y - b.Y) <= radius;
    }
}
