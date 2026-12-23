using DeepSeekWorker.Core;
using StardewModdingAPI;
using StardewValley;
using StardewValley.Buildings;

namespace DeepSeekWorker.Skills;

/// <summary>
/// Diversified Money-Making Plan Orchestrator ("多样赚钱计划"):
/// - Allocates an independent Farm working zone cleanly separated from the host/friends' main yard.
/// - Sets up and runs any combination of:
///   1) Independent-zone reclamation & smart optimal-seed farming (<see cref="FarmSkill"/>, seed buys always via SpendingGuard!),
///   2) Independent-zone Artisan Brewing & Processing (<see cref="BrewingSkill"/>: Keg / Preserves Jar / Mayonnaise / Cheese / Dehydrator),
///   3) Coop & Barn Animal Care (<see cref="AnimalCareSkill"/>; if no Coop exists yet, reports exact Wood/Stone/Gold status & reserved pad),
///   4) Valley foraging & multi-water fishing cashflow.
/// - Automatically registers all enabled recurring money-making activities into the AI's persistent DailySchedule!
/// </summary>
public sealed class MoneyPlanSkill : IBotTask
{
    private readonly List<string> _activities;
    private readonly int _plantCount;
    private readonly int _targetMachines;
    private readonly bool _addToSchedule;
    private readonly bool _sellCropsDirectly;

    private TravelToLocationTask? _travel;

    public string Name => "MoneyPlan";
    public string Summary => $"启动多样赚钱计划({string.Join("+", _activities.Select(ActivityNameZh))})并建立独立区/加入每日日程";

    public MoneyPlanSkill(
        IEnumerable<string>? activities = null,
        int plantCount = 20,
        int targetMachines = 4,
        bool addToSchedule = true,
        bool sellCropsDirectly = false)
    {
        _plantCount = Math.Clamp(plantCount, 4, 40);
        _targetMachines = Math.Clamp(targetMachines, 1, 20);
        _addToSchedule = addToSchedule;
        _sellCropsDirectly = sellCropsDirectly;

        var parsed = new List<string>();
        if (activities != null)
        {
            foreach (string raw in activities)
            {
                string trimmed = (raw ?? string.Empty).Trim().ToLowerInvariant();
                if (trimmed is "all" or "diversified" or "全部" or "全套" or "一条龙" or "多样")
                {
                    parsed.Clear();
                    break;
                }
                string norm = DailyScheduleHelper.NormalizeActivityKey(trimmed);
                if (norm is DailyScheduleHelper.IdFarmZone or DailyScheduleHelper.IdBrewing
                    or DailyScheduleHelper.IdAnimals or DailyScheduleHelper.IdFishSell or DailyScheduleHelper.IdForageSell)
                {
                    if (!parsed.Contains(norm))
                        parsed.Add(norm);
                }
            }
        }

        // Default diversified combo: Independent Farming + Brewing/Artisan + Animals (Coop/Barn)!
        if (parsed.Count == 0)
        {
            parsed.Add(DailyScheduleHelper.IdAnimals);
            parsed.Add(DailyScheduleHelper.IdFarmZone);
            parsed.Add(DailyScheduleHelper.IdBrewing);
        }

        _activities = parsed;
    }

    public TaskTickResult Tick(BotContext ctx)
    {
        if (Game1.player == null || Game1.currentLocation == null || Game1.isWarping || Game1.globalFade || Game1.eventUp)
            return TaskTickResult.Running();

        // Step 1: Ensure we're on the Farm so we can inspect/allocate the independent zone accurately
        Farm? farm = Game1.getFarm();
        if (farm == null)
            return TaskTickResult.Failed("农场地图不可用，无法规划独立赚钱区");

        if (!string.Equals(Game1.currentLocation.NameOrUniqueName, "Farm", StringComparison.OrdinalIgnoreCase))
        {
            _travel ??= new TravelToLocationTask("Farm");
            TaskTickResult nav = _travel.Tick(ctx);
            if (nav.State == TaskTickState.Failed)
                return TaskTickResult.Failed($"前往农场规划独立区失败: {nav.Message}");
            return TaskTickResult.Running();
        }

        _travel = null;

        // Step 2: Allocate or reuse the dedicated Independent Working Zone (away from host's main yard)
        FarmZoneArea? zone = IndependentZoneHelper.EnsureIndependentZone(farm, ctx.Memory, ctx.Monitor);

        bool hasBrewing = _activities.Contains(DailyScheduleHelper.IdBrewing);
        bool hasFarming = _activities.Contains(DailyScheduleHelper.IdFarmZone);
        bool hasAnimals = _activities.Contains(DailyScheduleHelper.IdAnimals);
        bool hasForage = _activities.Contains(DailyScheduleHelper.IdForageSell);
        bool hasFishing = _activities.Contains(DailyScheduleHelper.IdFishSell);

        // Step 3: Automatically register every selected recurring project into the persistent DailySchedule!
        var addedScheduleNames = new List<string>();
        if (_addToSchedule)
        {
            foreach (string act in _activities)
            {
                if (DailyScheduleHelper.AddPresetToSchedule(
                        ctx.Memory, act, out DailyScheduleItem? item,
                        plantCount: _plantCount,
                        sellCrops: hasBrewing ? false : _sellCropsDirectly,
                        targetMachines: _targetMachines) && item != null)
                {
                    addedScheduleNames.Add(item.TitleZh);
                }
            }
        }

        // Step 4: Queue today's immediate execution steps cleanly in priority order!
        var launchSteps = new List<(IBotTask Task, SavedPlanStep? Spec)>();
        string? coopNotice = null;

        if (hasAnimals)
        {
            if (DailyScheduleHelper.HasAnyAnimalHouseOnFarm())
            {
                launchSteps.Add((new AnimalCareSkill(), new SavedPlanStep
                {
                    ToolName = "care_animals",
                    ArgsJson = "{}",
                    Summary = "维护鸡舍与畜棚(喂鸡/摸动物/收蛋奶)"
                }));
            }
            else
            {
                int wood = CountInBag("388");
                int stone = CountInBag("390");
                int gold = Game1.player.Money;
                string padText = zone != null ? $"({zone.CoopSpotX},{zone.CoopSpotY})" : "农场空地";
                coopNotice = $"农场暂无鸡舍(需4000g+300木+100石，当前{gold:N0}g/{wood}木/{stone}石；已在独立区旁看好预留位{padText}，罗宾建成买鸡后我将每天自动喂鸡收蛋做蛋黄酱)";
            }
        }

        if (hasFarming)
        {
            bool sellNow = !hasBrewing && _sellCropsDirectly;
            var farmTask = new FarmSkill(
                mode: FarmMode.All,
                plantCount: _plantCount,
                seedName: null,
                sellHarvest: sellNow,
                useIndependentZone: true,
                preferBrewingCrops: hasBrewing);
            launchSteps.Add((farmTask, null));
        }

        if (hasBrewing)
        {
            var brewTask = new BrewingSkill(
                setupMachines: true,
                targetMachines: _targetMachines,
                sellProducts: true,
                registerInSchedule: false);
            launchSteps.Add((brewTask, null));
        }

        if (hasForage)
        {
            launchSteps.Add((new WildForageSkill(), null));
        }

        if (hasFishing)
        {
            launchSteps.Add((new EarnMoneySkill(Game1.player.Money + 1500, "多样赚钱计划-钓鱼"), null));
        }

        if (launchSteps.Count > 0)
            ctx.Tasks.EnqueueRange(launchSteps, ctx);

        string zoneDesc = zone != null
            ? $"独立区已定在 {zone.FormatSummary()}"
            : "暂未找到大型独立空地(将复用农场可用空位)";

        string schedDesc = addedScheduleNames.Count > 0
            ? $"；已自动加入每日日程清单：{string.Join(" -> ", addedScheduleNames)}"
            : string.Empty;

        string coopExtra = !string.IsNullOrEmpty(coopNotice) ? $"；提示：{coopNotice}" : string.Empty;

        ctx.Monitor.Log($"[MoneyPlanSkill] Started diversified plan: {zoneDesc}{schedDesc}", LogLevel.Info);
        ctx.Player.TrySendEmote("happy", minCooldownSeconds: 1.0);

        return TaskTickResult.Completed($"多样赚钱计划已启动！{zoneDesc}{schedDesc}{coopExtra}");
    }

    private static int CountInBag(string itemId)
    {
        if (Game1.player == null) return 0;
        int sum = 0;
        foreach (Item? it in Game1.player.Items)
        {
            if (it != null && string.Equals(it.ItemId, itemId, StringComparison.OrdinalIgnoreCase))
                sum += it.Stack;
        }
        return sum;
    }

    private static string ActivityNameZh(string key) => key switch
    {
        DailyScheduleHelper.IdAnimals => "喂鸡畜牧",
        DailyScheduleHelper.IdFarmZone => "独立区开垦选种种植",
        DailyScheduleHelper.IdBrewing => "独立区酿酒/工匠加工",
        DailyScheduleHelper.IdForageSell => "采集出货",
        DailyScheduleHelper.IdFishSell => "钓鱼出货",
        _ => key
    };
}
