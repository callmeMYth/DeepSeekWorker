using System.Text;
using DeepSeekWorker.Movement;
using StardewValley;
using StardewValley.GameData.Crops;
using StardewValley.Locations;
using StardewValley.Objects;
using StardewValley.Quests;
using StardewValley.SpecialOrders;
using SObject = StardewValley.Object;

namespace DeepSeekWorker.Core;

/// <summary>
/// Practical zero-token Stardew Valley 1.6 Gameplay Advisor:
/// - Checks today's &amp; tomorrow's NPC birthdays AND scans bag + Farm/Home chests &amp; fridges to tell you
///   whether you ALREADY have their Loved/Liked gift in stock!
/// - Lists active Quests &amp; Special Orders.
/// - Scans Community Center incomplete bundles &amp; highlights items you ALREADY have in chests ready to donate!
/// - Computes the highest-profit crops to plant RIGHT NOW based on current season, remaining days, and Keg/Jar value,
///   plus concise practical daily tips (Traveling Cart Fri/Sun, Rainy Catfish/Eel, Berry season, Festivals).
/// </summary>
public static class GameAdvisor
{
    private sealed record InventorySourceItem(Item Item, string WhereLabel);

    /// <summary>
    /// Builds 1-2 concise, practical morning briefing messages based on ChatterLevel (0=silent, 1=normal, 2=detailed).
    /// </summary>
    public static List<string> BuildMorningBriefing(WorkerMemory? memory, int chatterLevel)
    {
        var messages = new List<string>();
        if (chatterLevel <= 0 || Game1.player == null)
            return messages;

        var stock = CollectAllAccessibleItems(memory);
        var line1Parts = new List<string>();

        // 1. Festival today/tomorrow
        string? festHint = BuildFestivalHint();
        if (!string.IsNullOrEmpty(festHint))
            line1Parts.Add(festHint);

        // 2. Birthday today & tomorrow + exact inventory/chest stock check!
        string? bdayHint = BuildBirthdayAdvice(stock, includeTomorrow: true);
        if (!string.IsNullOrEmpty(bdayHint))
            line1Parts.Add(bdayHint);

        // 3. Ready-to-donate Community Center bundle items already sitting in our bag/chests!
        string? bundleReadyHint = BuildBundleAdvice(stock, onlyReadyToDeliver: chatterLevel < 2, maxBundles: chatterLevel >= 2 ? 3 : 2);
        if (!string.IsNullOrEmpty(bundleReadyHint))
            line1Parts.Add(bundleReadyHint);

        // 4. Active quests / special orders (concise)
        string? questHint = BuildActiveQuestsAdvice(maxCount: chatterLevel >= 2 ? 3 : 2);
        if (!string.IsNullOrEmpty(questHint))
            line1Parts.Add(questHint);

        if (line1Parts.Count > 0)
            messages.Add($"【今日备忘】{string.Join(" | ", line1Parts)}");

        // 5. Practical gameplay & money-making tip (what to plant now + weather/Friday-Sunday cart)
        var line2Parts = new List<string>();
        string? dailyPlayTip = BuildDailyGameplayTip();
        if (!string.IsNullOrEmpty(dailyPlayTip))
            line2Parts.Add(dailyPlayTip);

        // Show best-profit crop advice on Day 1, Day 5, Day 10, Day 15, Day 20, or whenever ChatterLevel >= 2
        if (chatterLevel >= 2 || Game1.dayOfMonth is 1 or 5 or 10 or 14 or 20)
        {
            string cropTip = BuildProfitableCropsAdvice(topN: chatterLevel >= 2 ? 3 : 2);
            if (!string.IsNullOrEmpty(cropTip))
                line2Parts.Add(cropTip);
        }

        if (line2Parts.Count > 0)
            messages.Add($"【玩法建议】{string.Join(" | ", line2Parts)}");

        return messages;
    }

    public static string BuildFullGameplayAdvice(WorkerMemory? memory)
    {
        if (Game1.player == null)
            return "游戏尚未就绪";

        var stock = CollectAllAccessibleItems(memory);
        var parts = new List<string>();

        string? fest = BuildFestivalHint();
        if (!string.IsNullOrEmpty(fest)) parts.Add(fest);

        string? bday = BuildBirthdayAdvice(stock, includeTomorrow: true);
        if (!string.IsNullOrEmpty(bday)) parts.Add(bday);

        string crop = BuildProfitableCropsAdvice(topN: 3);
        if (!string.IsNullOrEmpty(crop)) parts.Add(crop);

        string? tip = BuildDailyGameplayTip();
        if (!string.IsNullOrEmpty(tip)) parts.Add(tip);

        string? bundle = BuildBundleAdvice(stock, onlyReadyToDeliver: false, maxBundles: 2);
        if (!string.IsNullOrEmpty(bundle)) parts.Add(bundle);

        return parts.Count > 0 ? string.Join(" | ", parts) : "当前一切顺利，可以安心种地、酿酒或下矿！";
    }

    public static string BuildBirthdayQueryReport(WorkerMemory? memory)
    {
        var stock = CollectAllAccessibleItems(memory);
        string? res = BuildBirthdayAdvice(stock, includeTomorrow: true, lookaheadDays: 4);
        return !string.IsNullOrEmpty(res) ? res : "未来 4 天内没有村民过生日。";
    }

    public static string BuildQuestsQueryReport()
    {
        string? res = BuildActiveQuestsAdvice(maxCount: 6);
        return !string.IsNullOrEmpty(res) ? res : "当前任务栏和特别订单板暂无未完成任务。";
    }

    public static string BuildBundlesQueryReport(WorkerMemory? memory)
    {
        var stock = CollectAllAccessibleItems(memory);
        string? res = BuildBundleAdvice(stock, onlyReadyToDeliver: false, maxBundles: 4);
        return !string.IsNullOrEmpty(res) ? res : "社区中心收集包已全部完成或当前存档未开启社区中心。";
    }

    public static string BuildProfitableCropsAdvice(int topN = 3)
    {
        if (Game1.player == null)
            return string.Empty;

        string seasonKey = (Game1.currentSeason ?? "spring").ToLowerInvariant();
        int daysLeft = Math.Max(0, 28 - Game1.dayOfMonth);
        string seasonZh = WorldSnapshot.GetSeasonZh(seasonKey);

        if (seasonKey == "winter")
        {
            return "冬季露天不能种普通作物：最赚玩法是【温室种杨桃/上古水果 + 小桶酿酒】、【种冬季野生种子/粉瓜】、或全天【矿洞冲层攒铱/金矿 + 钓鱼】！";
        }

        if (daysLeft < 4)
        {
            return $"距换季仅剩 {daysLeft} 天，露天已来不及种常规作物，建议留钱等下季第 1 天买高利种子，今天专注酿酒/下矿/钓鱼！";
        }

        var ranked = new List<(string CropName, int SeedPrice, int GrowDays, int RegrowDays, int Harvests, double GoldPerDay, double KegGoldPerDay, string Note)>();

        if (Game1.cropData != null)
        {
            foreach (var kv in Game1.cropData)
            {
                string seedId = kv.Key;
                CropData cd = kv.Value;
                if (cd == null || cd.Seasons == null || string.IsNullOrWhiteSpace(cd.HarvestItemId))
                    continue;

                bool growsThisSeason = cd.Seasons.Any(s => string.Equals(s.ToString(), seasonKey, StringComparison.OrdinalIgnoreCase));
                if (!growsThisSeason)
                    continue;

                // Skip seasonal wild mixed seeds & special non-shop quest crops from pure gold-per-day table
                if (seedId is "495" or "496" or "497" or "498" or "770" or "885" or "890")
                    continue;

                int growDays = cd.DaysInPhase != null ? cd.DaysInPhase.Sum() : 0;
                if (growDays <= 0 || growDays > daysLeft)
                    continue;

                var harvestData = ItemRegistry.GetDataOrErrorItem(cd.HarvestItemId);
                var seedData = ItemRegistry.GetDataOrErrorItem(seedId);
                if (harvestData.IsErrorItem || seedData.IsErrorItem)
                    continue;

                // Filter out non-crop or ultra-niche flowers/fiber with 0 price
                int baseSell = 0;
                int seedCost = 0;
                int category = 0;
                try
                {
                    if (ItemRegistry.Create(harvestData.QualifiedItemId) is SObject ho)
                    {
                        baseSell = ho.Price;
                        category = ho.Category;
                    }
                    if (ItemRegistry.Create(seedData.QualifiedItemId) is SObject so)
                        seedCost = so.Price * 2; // Pierre retail is ~2x base object price
                }
                catch
                {
                    continue;
                }

                if (baseSell <= 0 || seedCost <= 0)
                    continue;

                // Known exact shop prices for the iconic top earners so profit ranking is dead accurate
                seedCost = seedId switch
                {
                    "472" => 20,  // Parsnip
                    "473" => 60,  // Green Bean
                    "474" => 80,  // Cauliflower
                    "475" => 50,  // Potato
                    "477" => 70,  // Kale
                    "478" => 100, // Rhubarb (Oasis)
                    "745" => 100, // Strawberry (Egg Festival)
                    "479" => 80,  // Melon
                    "480" => 50,  // Tomato
                    "481" => 80,  // Blueberry
                    "482" => 40,  // Hot Pepper
                    "483" => 10,  // Wheat
                    "484" => 40,  // Radish
                    "485" => 100, // Red Cabbage
                    "486" => 400, // Starfruit (Oasis)
                    "487" => 150, // Corn
                    "302" => 60,  // Hops
                    "488" => 20,  // Eggplant
                    "490" => 100, // Pumpkin
                    "491" => 50,  // Bok Choy
                    "492" => 60,  // Yam
                    "493" => 240, // Cranberry
                    "489" => 30,  // Artichoke
                    "301" => 60,  // Grape
                    "347" => 1000,// Rare Seed
                    "499" => 0,   // Ancient Seed (not bought in shop)
                    _ => seedCost
                };

                if (seedId == "499")
                    continue; // Ancient Fruit is special (mentioned separately)

                int harvests = cd.RegrowDays > 0
                    ? 1 + (daysLeft - growDays) / cd.RegrowDays
                    : 1;

                double avgYield = Math.Max(1.0, (cd.HarvestMinStack + Math.Max(cd.HarvestMinStack, cd.HarvestMaxStack)) * 0.5)
                    + Math.Max(0.0, cd.ExtraHarvestChance);

                int activeDays = cd.RegrowDays > 0 ? daysLeft : growDays;
                double rawProfit = harvests * avgYield * baseSell - seedCost;
                double goldPerDay = rawProfit / Math.Max(1, activeDays);

                // Artisan Keg / Jar multiplier estimate (Fruit -> 3x Wine; Hops -> 300g Pale Ale; Veg -> 2.25x Juice)
                double artisanPrice = seedId == "302" ? 300.0
                    : (category == SObject.FruitsCategory ? baseSell * 3.0
                    : (category == SObject.VegetableCategory ? baseSell * 2.25 : baseSell));
                double kegGoldPerDay = (harvests * avgYield * artisanPrice - seedCost) / Math.Max(1, activeDays);

                string note = seedId switch
                {
                    "745" => "春13复活节买种,持续收获",
                    "486" => "沙漠绿洲买种,酿酒封神",
                    "302" => "小桶酿淡啤酒暴利",
                    "481" => "一次多产持续收",
                    "493" => "一次多产持续收",
                    "479" => "小桶酿甜瓜酒极赚",
                    "490" => "腌菜桶/小桶均高利",
                    "474" => "单价高适合加工",
                    "475" => "性价比高易多产",
                    _ => cd.RegrowDays > 0 ? $"持续收{harvests}次" : $"{growDays}天熟"
                };

                ranked.Add((harvestData.DisplayName, seedCost, growDays, cd.RegrowDays, harvests, goldPerDay, kegGoldPerDay, note));
            }
        }

        if (ranked.Count == 0)
            return string.Empty;

        // Balance raw profit + artisan potential so Strawberry/Blueberry/Starfruit/Hops/Melon/Cranberry/Pumpkin rank naturally at top
        var best = ranked
            .Where(r => r.GoldPerDay > 0)
            .OrderByDescending(r => r.GoldPerDay * 0.65 + r.KegGoldPerDay * 0.35)
            .Take(Math.Clamp(topN, 1, 5))
            .ToList();

        if (best.Count == 0)
            return string.Empty;

        string listStr = string.Join("、", best.Select(b => $"{b.CropName}({b.Note}, 约{b.GoldPerDay:F0}g/天)"));
        return $"{seasonZh}季(剩{daysLeft}天)现种最赚推荐：{listStr}";
    }

    private static string? BuildBirthdayAdvice(List<InventorySourceItem> stock, bool includeTomorrow, int lookaheadDays = 2)
    {
        if (Game1.player == null)
            return null;

        var results = new List<string>();
        string curSeason = (Game1.currentSeason ?? "spring").ToLowerInvariant();
        int curDay = Game1.dayOfMonth;

        for (int offset = 0; offset < lookaheadDays; offset++)
        {
            if (offset == 1 && !includeTomorrow && lookaheadDays == 2)
                break;

            int checkDay = curDay + offset;
            string checkSeason = curSeason;
            if (checkDay > 28)
            {
                checkDay -= 28;
                checkSeason = NextSeason(curSeason);
            }

            foreach (NPC npc in Utility.getAllCharacters())
            {
                if (npc == null || !npc.IsVillager || !npc.CanReceiveGifts())
                    continue;
                if (npc.Birthday_Day != checkDay ||
                    !string.Equals(npc.Birthday_Season, checkSeason, StringComparison.OrdinalIgnoreCase))
                    continue;

                string whenTag = offset switch
                {
                    0 => "今天",
                    1 => "明天",
                    _ => $"{offset}天后"
                };

                string giftReport = CheckGiftStockForNpc(npc, stock);
                results.Add($"{whenTag}【{npc.displayName}】生日！{giftReport}");
            }
        }

        return results.Count > 0 ? string.Join("；", results) : null;
    }

    private static string CheckGiftStockForNpc(NPC npc, List<InventorySourceItem> stock)
    {
        var ownedLoved = new List<string>();
        var ownedLiked = new List<string>();
        var seenLoved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenLiked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var entry in stock)
        {
            if (entry.Item is not SObject obj || obj.bigCraftable.Value)
                continue;

            int taste;
            try
            {
                taste = npc.getGiftTasteForThisItem(obj);
            }
            catch
            {
                continue;
            }

            if (taste == NPC.gift_taste_love && seenLoved.Add(obj.DisplayName))
            {
                ownedLoved.Add($"{obj.DisplayName}x{obj.Stack}({entry.WhereLabel})");
                if (ownedLoved.Count >= 3)
                    break;
            }
            else if (taste == NPC.gift_taste_like && ownedLoved.Count == 0 && seenLiked.Add(obj.DisplayName))
            {
                if (ownedLiked.Count < 2)
                    ownedLiked.Add($"{obj.DisplayName}({entry.WhereLabel})");
            }
        }

        if (ownedLoved.Count > 0)
            return $"我们已有最爱礼物：{string.Join("、", ownedLoved)}";

        var lovedNames = GetNpcLovedGiftNames(npc, maxCount: 3);
        string lovedStr = lovedNames.Count > 0 ? $"最爱：{string.Join("、", lovedNames)}" : "";
        if (ownedLiked.Count > 0)
            return $"{lovedStr}（暂缺最爱，但已有喜欢的：{string.Join("、", ownedLiked)}）";

        return !string.IsNullOrEmpty(lovedStr) ? $"{lovedStr}（目前背包和箱子暂无）" : "目前背包和箱子暂无最爱礼物";
    }

    private static List<string> GetNpcLovedGiftNames(NPC npc, int maxCount)
    {
        var names = new List<string>();
        if (Game1.NPCGiftTastes == null || !Game1.NPCGiftTastes.TryGetValue(npc.Name, out string? raw) || string.IsNullOrWhiteSpace(raw))
            return names;

        string[] sections = raw.Split('/');
        if (sections.Length < 2)
            return names;

        string[] tokens = sections[1].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        foreach (string tok in tokens)
        {
            if (tok.StartsWith('-'))
                continue; // Category token like -75

            var data = ItemRegistry.GetData(tok) ?? ItemRegistry.GetData($"(O){tok}");
            if (data != null && !data.IsErrorItem && !string.IsNullOrWhiteSpace(data.DisplayName))
            {
                if (!names.Contains(data.DisplayName))
                    names.Add(data.DisplayName);
                if (names.Count >= maxCount)
                    break;
            }
        }
        return names;
    }

    private static string? BuildActiveQuestsAdvice(int maxCount = 3)
    {
        if (Game1.player == null)
            return null;

        var items = new List<string>();

        // 1. Multiplayer Special Orders (time-limited -> highest priority!)
        if (Game1.player.team?.specialOrders != null)
        {
            foreach (SpecialOrder so in Game1.player.team.specialOrders)
            {
                if (so == null || so.questState.Value != SpecialOrderStatus.InProgress)
                    continue;
                string title = so.GetName();
                int days = so.GetDaysLeft();
                items.Add($"[特别订单]{title}(剩{days}天)");
                if (items.Count >= maxCount)
                    break;
            }
        }

        // 2. Personal Quest Log
        if (items.Count < maxCount && Game1.player.questLog != null)
        {
            foreach (Quest q in Game1.player.questLog)
            {
                if (q == null || q.completed.Value)
                    continue;
                string title = !string.IsNullOrWhiteSpace(q.questTitle) ? q.questTitle : "未命名任务";
                string obj = !string.IsNullOrWhiteSpace(q.currentObjective) ? $":{q.currentObjective}" : string.Empty;
                if (obj.Length > 28) obj = obj.Substring(0, 28) + "...";
                items.Add($"{title}{obj}");
                if (items.Count >= maxCount)
                    break;
            }
        }

        return items.Count > 0 ? $"进行中任务：{string.Join("；", items)}" : null;
    }

    private static string? BuildBundleAdvice(List<InventorySourceItem> stock, bool onlyReadyToDeliver, int maxBundles = 2)
    {
        if (Game1.MasterPlayer?.mailReceived.Contains("JojaMember") == true)
            return null;

        if (Game1.getLocationFromName("CommunityCenter") is not CommunityCenter cc)
            return null;

        var bundleData = Game1.netWorldState?.Value?.BundleData;
        if (bundleData == null || bundleData.Count == 0)
            return null;

        // Aggregate owned quantities per unqualified ItemId for instant lookup
        var stockById = new Dictionary<string, (int Count, int BestQual, string Display, string Where)>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in stock)
        {
            if (entry.Item is not SObject o)
                continue;
            if (stockById.TryGetValue(o.ItemId, out var prev))
            {
                stockById[o.ItemId] = (prev.Count + o.Stack, Math.Max(prev.BestQual, o.Quality), prev.Display, prev.Where);
            }
            else
            {
                stockById[o.ItemId] = (o.Stack, o.Quality, o.DisplayName, entry.WhereLabel);
            }
        }

        var readyList = new List<string>();
        var nearCompleteList = new List<string>();

        foreach (var kv in bundleData)
        {
            string[] keyParts = kv.Key.Split('/');
            if (keyParts.Length < 2 || !int.TryParse(keyParts[1], out int bundleId))
                continue;

            if (!cc.bundles.TryGetValue(bundleId, out bool[]? slots) || slots == null)
                continue;

            string[] fields = kv.Value.Split('/');
            if (fields.Length < 3)
                continue;

            string displayName = fields.Length >= 7 && !string.IsNullOrWhiteSpace(fields[6])
                ? fields[6]
                : fields[0];

            string[] ingTokens = fields[2].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            int totalEntries = ingTokens.Length / 3;
            int requiredSlots = fields.Length >= 5 && int.TryParse(fields[4], out int req) && req > 0
                ? req
                : totalEntries;

            int doneCount = slots.Count(b => b);
            if (doneCount >= requiredSlots)
                continue; // Already complete!

            int remainingNeeded = requiredSlots - doneCount;
            var haveReadyNames = new List<string>();
            var missingNames = new List<string>();

            for (int i = 0; i < totalEntries && i < slots.Length; i++)
            {
                if (slots[i])
                    continue;

                string itemId = ingTokens[i * 3];
                if (itemId == "-1")
                    continue; // Gold Vault bundle

                int needQty = int.TryParse(ingTokens[i * 3 + 1], out int q) ? Math.Max(1, q) : 1;
                int minQual = int.TryParse(ingTokens[i * 3 + 2], out int mq) ? mq : 0;

                var itemData = ItemRegistry.GetData(itemId) ?? ItemRegistry.GetData($"(O){itemId}");
                string itemName = itemData != null && !itemData.IsErrorItem ? itemData.DisplayName : itemId;

                if (stockById.TryGetValue(itemId, out var owned) && owned.Count >= needQty && owned.BestQual >= minQual)
                {
                    haveReadyNames.Add($"{itemName}({owned.Where})");
                }
                else
                {
                    missingNames.Add(needQty > 1 ? $"{itemName}x{needQty}" : itemName);
                }
            }

            if (haveReadyNames.Count > 0)
            {
                readyList.Add($"【{displayName}】已有{string.Join("、", haveReadyNames.Take(2))}可交");
            }
            else if (!onlyReadyToDeliver && remainingNeeded <= 2 && missingNames.Count > 0)
            {
                nearCompleteList.Add($"【{displayName}】还差{remainingNeeded}样({string.Join("/", missingNames.Take(3))})");
            }
        }

        var combined = new List<string>();
        combined.AddRange(readyList.Take(maxBundles));
        if (!onlyReadyToDeliver && combined.Count < maxBundles)
            combined.AddRange(nearCompleteList.Take(maxBundles - combined.Count));

        return combined.Count > 0 ? $"收集包：{string.Join("；", combined)}" : null;
    }

    private static string? BuildFestivalHint()
    {
        if (Utility.isFestivalDay())
            return "今天山谷有节日活动，别错过节日限定商店与互动！";

        int tomorrowDay = Game1.dayOfMonth + 1;
        Season checkSeason = Game1.season;
        if (tomorrowDay <= 28 && Utility.isFestivalDay(tomorrowDay, checkSeason))
        {
            if (Game1.currentSeason == "spring" && tomorrowDay == 13)
                return "明天是春季复活节！记得攒钱买草莓种子(100g/颗)，春季最赚钱！";
            return "明天山谷有节日活动，记得提前安排好农活！";
        }

        return null;
    }

    private static string? BuildDailyGameplayTip()
    {
        var tips = new List<string>();
        int dom = Game1.dayOfMonth;
        string season = (Game1.currentSeason ?? "spring").ToLowerInvariant();

        // Traveling Cart every Friday (5,12,19,26) and Sunday (7,14,21,28)
        int weekdayIdx = (dom - 1) % 7; // 0=Mon .. 4=Fri .. 6=Sun
        if (weekdayIdx is 4 or 6)
            tips.Add("今天森林(煤矿森林)有旅行货车，可以去淘上古种子/红叶卷心菜/稀有收集包物品");

        // Weather-specific high-value gameplay tips
        if (Game1.isRaining || Game1.isLightning)
        {
            if (season is "spring" or "fall")
                tips.Add("今天下雨免浇水！森林河有高价【鲶鱼】、海滩有【鳗鱼】，也很适合直接下矿冲层");
            else if (season == "summer")
                tips.Add("今天雷雨/下雨免浇水！记得放避雷针攒电池组，很适合全天去矿洞冲层");
        }
        else if (Game1.isGreenRain)
        {
            tips.Add("今天是绿雨日！全山谷刷满苔藓和纤维，最适合砍绿雨树屯苔藓");
        }

        // Berry bush harvest windows
        if (season == "spring" && dom is >= 15 and <= 18)
            tips.Add("春15-18日美洲大树莓丰收期，全图巡逻灌木能白捡大量树莓");
        else if (season == "fall" && dom is >= 8 and <= 11)
            tips.Add("秋8-11日黑莓丰收期，全图巡逻灌木能捡大量黑莓");

        // High daily luck
        if (Game1.player != null && Game1.player.DailyLuck >= 0.07)
            tips.Add("今天运势大吉！下矿出梯子、晶球和宝石爆率超高，很适合冲矿洞");

        return tips.Count > 0 ? string.Join("；", tips.Take(2)) : null;
    }

    private static List<InventorySourceItem> CollectAllAccessibleItems(WorkerMemory? memory)
    {
        var list = new List<InventorySourceItem>();
        Farmer? p = Game1.player;
        if (p != null)
        {
            foreach (Item? it in p.Items)
            {
                if (it != null)
                    list.Add(new InventorySourceItem(it, "背包"));
            }
        }

        ChestRef? personalTool = memory?.GetPersonalToolChest();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void ScanLocation(GameLocation? loc, string label)
        {
            if (loc == null || !seen.Add(loc.NameOrUniqueName))
                return;

            string locName = loc.NameOrUniqueName;
            foreach (var kv in loc.objects.Pairs)
            {
                if (kv.Value is not Chest c || !c.playerChest.Value)
                    continue;
                if (personalTool != null && personalTool.Matches(locName, kv.Key.ToPoint()))
                    continue;

                foreach (Item? it in c.GetItemsForPlayer())
                {
                    if (it != null)
                        list.Add(new InventorySourceItem(it, $"{label}箱子"));
                }
            }

            if (loc is FarmHouse fh && fh.fridge.Value != null)
            {
                foreach (Item? it in fh.fridge.Value.GetItemsForPlayer())
                {
                    if (it != null)
                        list.Add(new InventorySourceItem(it, "冰箱"));
                }
            }
        }

        ScanLocation(Game1.getFarm(), "农场");
        ScanLocation(Game1.getLocationFromName(LocationGraph.GetPlayerHomeLocationName()), "小屋");
        ScanLocation(Game1.getLocationFromName("FarmHouse"), "主屋");
        return list;
    }

    private static string NextSeason(string season) => season.ToLowerInvariant() switch
    {
        "spring" => "summer",
        "summer" => "fall",
        "fall" => "winter",
        _ => "spring"
    };
}
