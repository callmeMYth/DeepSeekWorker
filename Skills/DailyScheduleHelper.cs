using DeepSeekWorker.Core;
using Newtonsoft.Json.Linq;
using StardewValley;
using StardewValley.Buildings;
using StardewValley.TerrainFeatures;
using SObject = StardewValley.Object;

namespace DeepSeekWorker.Skills;

/// <summary>
/// Central registry & scheduler for the AI farmhand's persistent daily routine checklist.
/// Maps preset keywords (brewing / animals / farming / water / fishing / foraging) to
/// <see cref="DailyScheduleItem"/> entries and builds executable daily <see cref="IBotTask"/> sequences!
/// </summary>
public static class DailyScheduleHelper
{
    public const string IdAnimals = "animals";
    public const string IdFarmZone = "farm_zone";
    public const string IdFarmWater = "farm_water";
    public const string IdBrewing = "brewing";
    public const string IdForageSell = "forage_sell";
    public const string IdFishSell = "fish_sell";

    public static string NormalizeActivityKey(string raw)
    {
        string s = (raw ?? string.Empty).Trim().ToLowerInvariant();
        if (s.Contains("酒") || s.Contains("桶") || s.Contains("腌") || s.Contains("烘") || s.Contains("蛋黄酱")
            || s.Contains("brew") || s.Contains("keg") || s.Contains("wine") || s.Contains("artisan"))
            return IdBrewing;

        if (s.Contains("鸡") || s.Contains("牛") || s.Contains("羊") || s.Contains("动物") || s.Contains("畜") || s.Contains("蛋")
            || s.Contains("animal") || s.Contains("coop") || s.Contains("barn") || s.Contains("chicken"))
            return IdAnimals;

        if (s.Contains("浇水") || s.Equals("water", StringComparison.OrdinalIgnoreCase) || s.Equals("farm_water", StringComparison.OrdinalIgnoreCase))
            return IdFarmWater;

        if (s.Contains("种") || s.Contains("开垦") || s.Contains("农") || s.Contains("收菜") || s.Contains("菜")
            || s.Contains("farm") || s.Contains("crop") || s.Contains("plant"))
            return IdFarmZone;

        if (s.Contains("采") || s.Contains("捡") || s.Contains("forage"))
            return IdForageSell;

        if (s.Contains("钓") || s.Contains("鱼") || s.Contains("fish"))
            return IdFishSell;

        return s;
    }

    public static DailyScheduleItem? CreatePresetItem(string rawKey, int plantCount = 20, bool sellCrops = false, int targetMachines = 4)
    {
        string key = NormalizeActivityKey(rawKey);
        int today = (Game1.Date?.TotalDays ?? 0) + 1;

        return key switch
        {
            IdAnimals => new DailyScheduleItem
            {
                Id = IdAnimals,
                TitleZh = "鸡舍畜棚喂鸡摸动物收蛋奶",
                ActionType = IdAnimals,
                Priority = 10,
                Enabled = true,
                ParamsJson = "{}",
                AddedAtDay = today
            },
            IdFarmZone => new DailyScheduleItem
            {
                Id = IdFarmZone,
                TitleZh = $"独立区开垦收菜自动选种浇水(x{Math.Clamp(plantCount, 4, 40)})",
                ActionType = IdFarmZone,
                Priority = 20,
                Enabled = true,
                ParamsJson = new JObject
                {
                    ["plant_count"] = Math.Clamp(plantCount, 4, 40),
                    ["sell_harvest"] = sellCrops
                }.ToString(Newtonsoft.Json.Formatting.None),
                AddedAtDay = today
            },
            IdFarmWater => new DailyScheduleItem
            {
                Id = IdFarmWater,
                TitleZh = "农场晴天自动浇水",
                ActionType = IdFarmWater,
                Priority = 25,
                Enabled = true,
                ParamsJson = "{}",
                AddedAtDay = today
            },
            IdBrewing => new DailyScheduleItem
            {
                Id = IdBrewing,
                TitleZh = "独立区酿酒/工匠加工(收成品/续料/出货)",
                ActionType = IdBrewing,
                Priority = 30,
                Enabled = true,
                ParamsJson = new JObject
                {
                    ["target_machines"] = Math.Clamp(targetMachines, 1, 20),
                    ["sell_products"] = true
                }.ToString(Newtonsoft.Json.Formatting.None),
                AddedAtDay = today
            },
            IdForageSell => new DailyScheduleItem
            {
                Id = IdForageSell,
                TitleZh = "全山谷巡游采集赚钱",
                ActionType = IdForageSell,
                Priority = 40,
                Enabled = true,
                ParamsJson = "{}",
                AddedAtDay = today
            },
            IdFishSell => new DailyScheduleItem
            {
                Id = IdFishSell,
                TitleZh = "多环境钓鱼出货赚钱(+1500g)",
                ActionType = IdFishSell,
                Priority = 50,
                Enabled = true,
                ParamsJson = new JObject { ["gold_delta"] = 1500 }.ToString(Newtonsoft.Json.Formatting.None),
                AddedAtDay = today
            },
            _ => null
        };
    }

    public static bool AddPresetToSchedule(WorkerMemory memory, string rawKey, out DailyScheduleItem? created, int plantCount = 20, bool sellCrops = false, int targetMachines = 4)
    {
        created = CreatePresetItem(rawKey, plantCount, sellCrops, targetMachines);
        if (created == null)
            return false;

        return memory.AddOrUpdateScheduleItem(created);
    }

    /// <summary>
    /// Converts the persisted daily schedule into today's ordered executable tasks,
    /// automatically skipping items that have nothing to do today (e.g., no Coop yet, rainy pure-watering, winter empty plot).
    /// </summary>
    public static List<(IBotTask Task, string Label)> BuildExecutableTasksForToday(WorkerMemory memory, bool includeAutoWaterFallback, bool allowAutoWater)
    {
        var result = new List<(IBotTask, string)>();
        var items = memory.GetDailySchedule().Where(x => x.Enabled).ToList();

        bool hasBrewingInSchedule = items.Any(x => string.Equals(x.ActionType, IdBrewing, StringComparison.OrdinalIgnoreCase));
        bool hasFarmZoneInSchedule = items.Any(x => string.Equals(x.ActionType, IdFarmZone, StringComparison.OrdinalIgnoreCase));

        foreach (DailyScheduleItem item in items)
        {
            JObject p = ParseParams(item.ParamsJson);

            switch (item.ActionType.ToLowerInvariant())
            {
                case IdAnimals:
                {
                    if (HasAnyAnimalHouseOnFarm())
                        result.Add((new AnimalCareSkill(), item.TitleZh));
                    break;
                }

                case IdFarmZone:
                {
                    int count = Math.Clamp(p["plant_count"]?.Value<int>() ?? 20, 4, 40);
                    bool sell = p["sell_harvest"]?.Value<bool>() ?? false;
                    // In winter with no ready crops & no dry crops, skip planting cleanly
                    if (string.Equals(Game1.currentSeason, "winter", StringComparison.OrdinalIgnoreCase) && !HasAnyReadyOrDryCropOnFarm())
                        break;
                    result.Add((
                        new FarmSkill(
                            mode: FarmMode.All,
                            plantCount: count,
                            seedName: null,
                            sellHarvest: hasBrewingInSchedule ? false : sell,
                            useIndependentZone: true,
                            preferBrewingCrops: hasBrewingInSchedule),
                        item.TitleZh));
                    break;
                }

                case IdFarmWater:
                {
                    if (hasFarmZoneInSchedule)
                        break; // Independent farming already waters all crops
                    if (!IsRainyToday() && CountDryCropsOnFarm() > 0)
                        result.Add((new FarmSkill(FarmMode.Water), item.TitleZh));
                    break;
                }

                case IdBrewing:
                {
                    int targetMachines = Math.Clamp(p["target_machines"]?.Value<int>() ?? 4, 1, 20);
                    bool sell = p["sell_products"]?.Value<bool>() ?? true;
                    result.Add((
                        new BrewingSkill(
                            setupMachines: true,
                            targetMachines: targetMachines,
                            sellProducts: sell,
                            registerInSchedule: false),
                        item.TitleZh));
                    break;
                }

                case IdForageSell:
                {
                    result.Add((new WildForageSkill(), item.TitleZh));
                    break;
                }

                case IdFishSell:
                {
                    int delta = Math.Clamp(p["gold_delta"]?.Value<int>() ?? 1500, 300, 10000);
                    int curMoney = Game1.player?.Money ?? 0;
                    result.Add((new EarnMoneySkill(curMoney + delta, "每日日程钓鱼赚钱"), item.TitleZh));
                    break;
                }
            }
        }

        // Preserve legacy morning auto-water behavior when no custom farming schedule covers watering yet!
        if (includeAutoWaterFallback && allowAutoWater && !hasFarmZoneInSchedule &&
            !items.Any(x => string.Equals(x.ActionType, IdFarmWater, StringComparison.OrdinalIgnoreCase)) &&
            !IsRainyToday() && CountDryCropsOnFarm() > 0)
        {
            result.Insert(0, (new FarmSkill(FarmMode.Water), "农场晴天自动浇水"));
        }

        return result;
    }

    public static bool HasAnyAnimalHouseOnFarm()
    {
        Farm? farm = Game1.getFarm();
        if (farm?.buildings == null)
            return false;
        return farm.buildings.Any(b => b?.indoors?.Value is AnimalHouse);
    }

    public static int CountDryCropsOnFarm()
    {
        Farm? farm = Game1.getFarm();
        if (farm == null)
            return 0;

        int count = 0;
        foreach (var pair in farm.terrainFeatures.Pairs)
        {
            if (pair.Value is HoeDirt dirt &&
                dirt.crop != null &&
                !dirt.crop.dead.Value &&
                dirt.needsWatering() &&
                !dirt.isWatered())
            {
                count++;
            }
        }
        return count;
    }

    private static bool HasAnyReadyOrDryCropOnFarm()
    {
        Farm? farm = Game1.getFarm();
        if (farm == null)
            return false;

        foreach (var pair in farm.terrainFeatures.Pairs)
        {
            if (pair.Value is HoeDirt dirt && dirt.crop != null && !dirt.crop.dead.Value)
            {
                if (dirt.readyForHarvest() || (dirt.needsWatering() && !dirt.isWatered()))
                    return true;
            }
        }
        return false;
    }

    private static bool IsRainyToday() => Game1.isRaining || Game1.isLightning || Game1.isGreenRain;

    private static JObject ParseParams(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return new JObject();
        try
        {
            return JObject.Parse(json);
        }
        catch
        {
            return new JObject();
        }
    }
}

/// <summary>
/// Instant 1-tick task for LLM Function Calling (`manage_schedule`) to list, add, remove, clear, or run
/// the AI farmhand's persistent DailySchedule cleanly on the SMAPI main thread.
/// </summary>
public sealed class ManageScheduleTask : IBotTask
{
    private readonly string _action;
    private readonly string? _item;

    public string Name => "ManageSchedule";
    public string Summary => $"管理每日日程清单({_action}{(!string.IsNullOrEmpty(_item) ? ":" + _item : "")})";

    public ManageScheduleTask(string action, string? item = null)
    {
        _action = (action ?? "list").Trim().ToLowerInvariant();
        _item = string.IsNullOrWhiteSpace(item) ? null : item.Trim();
    }

    public TaskTickResult Tick(BotContext ctx)
    {
        switch (_action)
        {
            case "add":
            case "加":
            case "添加":
            {
                if (string.IsNullOrWhiteSpace(_item))
                    return TaskTickResult.Failed("请指明要添加到每日日程的项目（如：酿酒、喂鸡、种地、浇水、钓鱼、采集）");

                if (DailyScheduleHelper.AddPresetToSchedule(ctx.Memory, _item, out DailyScheduleItem? created) && created != null)
                    return TaskTickResult.Completed($"已添加进我的每日日程清单：【{created.TitleZh}】！{ctx.Memory.FormatDailyScheduleText()}");

                return TaskTickResult.Failed($"暂未识别日程项目【{_item}】，支持：酿酒/晾酒、喂鸡/鸡舍、种地/开垦、浇水、采集、钓鱼");
            }

            case "remove":
            case "del":
            case "delete":
            case "删":
            case "删除":
            {
                if (string.IsNullOrWhiteSpace(_item))
                    return TaskTickResult.Failed("请指明要删除的日程名称或序号");

                if (ctx.Memory.RemoveScheduleItem(_item, out string removedTitle))
                    return TaskTickResult.Completed($"已从每日日程删除：【{removedTitle}】。{ctx.Memory.FormatDailyScheduleText()}");

                return TaskTickResult.Failed($"日程清单里未找到【{_item}】。{ctx.Memory.FormatDailyScheduleText()}");
            }

            case "clear":
            case "清空":
            {
                ctx.Memory.ClearDailySchedule();
                return TaskTickResult.Completed("已清空我的每日日程清单。");
            }

            case "run":
            case "执行":
            case "立即执行":
            {
                var tasks = DailyScheduleHelper.BuildExecutableTasksForToday(
                    ctx.Memory, includeAutoWaterFallback: false, allowAutoWater: ctx.Config.AutoWaterEveryMorning);
                if (tasks.Count == 0)
                    return TaskTickResult.Completed($"当前没有需要立即执行的日程项。{ctx.Memory.FormatDailyScheduleText()}");

                ctx.Tasks.EnqueueRange(tasks.Select(t => (t.Task, (SavedPlanStep?)null)), ctx);
                string desc = string.Join(" -> ", tasks.Select((t, i) => $"[{i + 1}]{t.Label}"));
                return TaskTickResult.Completed($"开始执行每日日程清单：{desc}");
            }

            default:
                return TaskTickResult.Completed(ctx.Memory.FormatDailyScheduleText());
        }
    }
}
