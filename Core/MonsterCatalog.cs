using System.Text;
using StardewModdingAPI;
using StardewValley;
using StardewValley.GameData;
using StardewValley.Monsters;
using StardewValley.TokenizableStrings;

namespace DeepSeekWorker.Core;

public enum MonsterCombatBehavior
{
    StandardKite,     // Normal melee walk-A kiting (Slimes, Dust Spirits, Grubs, etc.)
    AvoidInvincible,  // Invincible / unkillable -> never waste swings, sidestep cleanly (Armored Bug, Spiker)
    BreakShellFirst,  // Rock/Lava/Iridium Crab still in shell -> hit with Pickaxe first, then sword!
    FleeExplosion,    // HotHead about to explode -> immediately dash away >= 3.8 tiles!
    FlyingIntercept,  // Flying wall-ignoring chasers (Bat, Fly, Ghost, Serpent, AngryRoger) -> early intercept & knockback
    RangedDodgeAndClose, // Ranged/caster threats (Skeleton, ShadowShaman, SquidKid, BlueSquid, Shooter, Dino, LavaLurk)
    HeavyMeleeKite    // High-HP / high-damage bruisers (BigSlime, ShadowBrute, RockGolem, MetalHead, Leaper, Mummy)
}

public sealed record MonsterGuideEntry(
    string Key,
    string NameZh,
    string AreaZh,
    MonsterCombatBehavior DefaultBehavior,
    string TacticZh,
    string[] Aliases);

public readonly record struct LiveMonsterTactic(
    string DisplayNameZh,
    MonsterCombatBehavior Behavior,
    float EngageRadiusTiles,
    float StrikeReachTiles,
    float SafeSpacingTiles,
    int RetreatTicks,
    bool NeedPickaxe,
    bool SkipAttacking);

/// <summary>
/// Comprehensive Stardew Valley 1.6 Mines/Cavern/Volcano Monster Encyclopedia, Tactical Engine,
/// and Live Kill + Adventure Guild Monster Slayer Goal Statistics Tracker.
/// Covers all 28 native StardewValley.Monsters subclasses and their floor variants.
/// </summary>
public static class MonsterCatalog
{
    public static readonly IReadOnlyList<MonsterGuideEntry> AllMonsters = new List<MonsterGuideEntry>
    {
        // === Regular Mines 1-39 (Earth) ===
        new("GreenSlime", "史莱姆(绿/蓝/红/紫/虎纹)", "普通矿洞全层/秘密森林/骷髅洞穴/火山", MonsterCombatBehavior.StandardKite,
            "蓄力摇晃准备扑击时立刻侧移或迎面挥刀打断，保持1.8格走A",
            new[] { "史莱姆", "绿史莱姆", "蓝史莱姆", "红史莱姆", "紫史莱姆", "虎纹史莱姆", "slime", "green slime", "frost jelly", "red sludge", "purple slime" }),
        new("BigSlime", "巨型史莱姆", "普通矿洞/骷髅洞穴", MonsterCombatBehavior.HeavyMeleeKite,
            "血厚攻高且击杀后会分裂出多只小史莱姆，保持2格以上拉扯走A",
            new[] { "大史莱姆", "巨型史莱姆", "big slime" }),
        new("Bug", "臭虫 / 装甲虫", "矿洞1-29层(装甲虫在骷髅洞穴)", MonsterCombatBehavior.StandardKite,
            "普通臭虫沿直线巡逻易击杀；装甲虫(isArmoredBug)无敌，直接侧滑绕开绝不空挥",
            new[] { "臭虫", "昆虫", "虫子", "装甲虫", "bug", "armored bug" }),
        new("Grub", "蛆虫", "矿洞1-29层", MonsterCombatBehavior.StandardKite,
            "低血量会逃跑结蛹并孵化成洞穴苍蝇，遇上优先连击速杀",
            new[] { "蛆", "蛆虫", "grub", "mutant grub" }),
        new("Fly", "洞穴苍蝇 / 突变苍蝇", "矿洞1-29层/下水道虫穴", MonsterCombatBehavior.FlyingIntercept,
            "穿墙高速追击，提前4.3格警戒并在2.35格迎面挥刀击退",
            new[] { "苍蝇", "洞穴苍蝇", "飞虫", "fly", "cave fly", "mutant fly" }),
        new("Duggy", "掘地虫 / 熔岩掘地虫", "矿洞6-29层松软泥土/火山", MonsterCombatBehavior.StandardKite,
            "钻地时无敌不挥刀，等它探头露出瞬间一刀击退秒杀",
            new[] { "掘地虫", "地鼠", "duggy", "magma duggy" }),
        new("RockCrab", "石蟹 / 熔岩蟹 / 铱蟹", "矿洞1-29/81-119/骷髅洞穴", MonsterCombatBehavior.BreakShellFirst,
            "缩壳伪装石头且抗近战，先自动切镐子敲破硬壳，破壳后切剑走A速杀",
            new[] { "石蟹", "螃蟹", "熔岩蟹", "铱蟹", "crab", "rock crab", "lava crab", "iridium crab" }),
        new("RockGolem", "石头人 / 荒野石魔", "矿洞31-39黑暗层/荒野农场", MonsterCombatBehavior.HeavyMeleeKite,
            "移速慢但伤害高、抗击退，严格拉大走A距离防贴脸",
            new[] { "石头人", "石魔", "golem", "stone golem", "wilderness golem" }),

        // === Regular Mines 40-79 (Frozen) ===
        new("Bat", "蝙蝠(普通/冰霜/熔岩/铱/诅咒娃娃)", "矿洞31-119层/骷髅洞穴", MonsterCombatBehavior.FlyingIntercept,
            "高速无视障碍飞扑，提前扩大警戒并迎面挥刀击退，稳守反击零掉血",
            new[] { "蝙蝠", "冰霜蝙蝠", "熔岩蝙蝠", "铱蝙蝠", "诅咒娃娃", "bat", "frost bat", "lava bat", "iridium bat", "haunted skull" }),
        new("DustSpirit", "尘埃精灵(煤球)", "矿洞41-79层", MonsterCombatBehavior.StandardKite,
            "成群跳跃且高概率掉落煤炭(刷煤神怪！)，群体走A顺手清理",
            new[] { "尘埃精灵", "煤球", "灰尘精灵", "黑煤球", "dust sprite", "dust spirit" }),
        new("Ghost", "幽灵 / 碳灵 / 腐臭幽灵", "矿洞51-79层/骷髅洞穴", MonsterCombatBehavior.FlyingIntercept,
            "穿墙飘浮且击退极远，原地等它靠近至2.35格再一刀击退，切忌追进怪堆",
            new[] { "幽灵", "鬼魂", "碳灵", "ghost", "carbon ghost", "putrid ghost" }),
        new("Skeleton", "骷髅 / 骷髅法师", "矿洞71-79层", MonsterCombatBehavior.RangedDodgeAndClose,
            "远程丢骨头或施法，保持侧向走A躲骨头后趁停顿贴身击退",
            new[] { "骷髅", "骷髅法师", "skeleton", "skeleton mage" }),

        // === Regular Mines 80-119 (Lava) ===
        new("ShadowBrute", "暗影狂徒", "矿洞81-119层", MonsterCombatBehavior.HeavyMeleeKite,
            "高血高攻冲锋怪，拉足2格以上走A距离，砍完立刻后撤",
            new[] { "暗影狂徒", "暗影人", "虚空灵", "shadow brute" }),
        new("ShadowShaman", "暗影萨满", "矿洞81-119层", MonsterCombatBehavior.RangedDodgeAndClose,
            "会放降防咒并给周围怪物回血，优先近身打断击杀并躲避法球",
            new[] { "暗影萨满", "萨满", "shadow shaman" }),
        new("ShadowGuy", "暗影人 / 暗影少女", "矿洞81-119层/危险矿洞", MonsterCombatBehavior.HeavyMeleeKite,
            "高攻敏捷近战，保持标准走A节奏拉开身位",
            new[] { "暗影少女", "shadow guy", "shadow girl" }),
        new("Shooter", "暗影狙击手", "危险矿洞81-119层", MonsterCombatBehavior.RangedDodgeAndClose,
            "远程三连发暗影箭，发现瞄准状态立刻垂直侧移躲弹幕再反打",
            new[] { "狙击手", "暗影狙击手", "shadow sniper", "shooter" }),
        new("MetalHead", "铁头怪", "矿洞81-119层", MonsterCombatBehavior.HeavyMeleeKite,
            "高防御贴脸伤害高，保持走A间距稳步耗死",
            new[] { "铁头", "铁头怪", "metal head" }),
        new("SquidKid", "鱿鱼娃", "矿洞91-119层", MonsterCombatBehavior.RangedDodgeAndClose,
            "会发射跟踪火球且血极薄，侧向避火球后贴身一两刀秒杀",
            new[] { "鱿鱼娃", "squid kid" }),
        new("BlueSquid", "蓝鱿鱼", "危险矿洞41-69层", MonsterCombatBehavior.RangedDodgeAndClose,
            "周期发射减速蓝球，发射前摇侧滑避开再贴身击杀",
            new[] { "蓝鱿鱼", "blue squid" }),
        new("Leaper", "跳蛛", "危险矿洞51-69层", MonsterCombatBehavior.HeavyMeleeKite,
            "跳跃跨地形扑击，保持开阔地走A防落地贴脸",
            new[] { "蜘蛛", "跳蛛", "spider", "leaper" }),

        // === Skull Cavern ===
        new("Serpent", "飞蛇 / 皇家飞蛇", "沙漠骷髅洞穴", MonsterCombatBehavior.FlyingIntercept,
            "极高速穿墙且判定箱极大，4.4格提前面向、2.4格抢先挥刀击退",
            new[] { "飞蛇", "皇家飞蛇", "serpent", "royal serpent" }),
        new("Mummy", "木乃伊", "沙漠骷髅洞穴", MonsterCombatBehavior.HeavyMeleeKite,
            "常规武器打倒后会倒地复活(reviveTimer>0)，倒地期间不浪费刀，需炸弹或十字军附魔彻底消灭",
            new[] { "木乃伊", "mummy" }),
        new("DinoMonster", "霸王喷火龙", "沙漠骷髅洞穴史前层", MonsterCombatBehavior.RangedDodgeAndClose,
            "直线喷吐高伤火焰(attackState==1)，喷火瞬间立刻垂直侧移绕侧背输出",
            new[] { "恐龙", "霸王喷火龙", "喷火龙", "pepper rex", "dino" }),

        // === Volcano Dungeon (Ginger Island) ===
        new("HotHead", "熔岩火头怪", "姜岛火山地牢", MonsterCombatBehavior.FleeExplosion,
            "残血会发红读条自爆(timeUntilExplode>0)，检测到读条立刻撤退3.8格避开爆炸！",
            new[] { "火头怪", "熔岩火头", "热头怪", "hot head" }),
        new("LavaLurk", "熔岩潜伏怪", "姜岛火山地牢岩浆池", MonsterCombatBehavior.RangedDodgeAndClose,
            "潜浮岩浆中发射三连火球，喷火期间侧移躲弹道",
            new[] { "熔岩潜伏怪", "潜伏怪", "lava lurk" }),
        new("DwarvishSentry", "矮人哨兵", "姜岛火山地牢", MonsterCombatBehavior.RangedDodgeAndClose,
            "周期冲刺并悬浮追击，停顿间隙快速走A输出",
            new[] { "矮人哨兵", "哨兵", "dwarvish sentry" }),
        new("Spiker", "熔岩尖刺", "姜岛火山地牢", MonsterCombatBehavior.AvoidInvincible,
            "完全无敌的轨道冲撞陷阱怪，绝对不砍，直接走位躲开直线轨道",
            new[] { "尖刺", "熔岩尖刺", "spiker" }),
        new("AngryRoger", "熔岩幽灵 / 愤怒的罗杰", "姜岛火山地牢/危险矿洞", MonsterCombatBehavior.FlyingIntercept,
            "高速飞行穿墙怪，提前4.4格迎面挥刀击退",
            new[] { "愤怒罗杰", "熔岩精灵", "magma sprite", "magma sparker", "angry roger" })
    };

    private static readonly Dictionary<string, string> EnglishNameToZh = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Green Slime"] = "绿史莱姆",
        ["Frost Jelly"] = "冰霜史莱姆",
        ["Sludge"] = "淤泥史莱姆",
        ["Red Sludge"] = "红史莱姆",
        ["Purple Slime"] = "紫史莱姆",
        ["Tiger Slime"] = "虎纹史莱姆",
        ["Big Slime"] = "巨型史莱姆",
        ["Prismatic Slime"] = "五彩史莱姆",
        ["Bug"] = "臭虫",
        ["Armored Bug"] = "装甲虫",
        ["Grub"] = "蛆虫",
        ["Mutant Grub"] = "突变蛆虫",
        ["Fly"] = "洞穴苍蝇",
        ["Mutant Fly"] = "突变苍蝇",
        ["Duggy"] = "掘地虫",
        ["Magma Duggy"] = "熔岩掘地虫",
        ["Rock Crab"] = "石蟹",
        ["Lava Crab"] = "熔岩蟹",
        ["Iridium Crab"] = "铱蟹",
        ["Truffle Crab"] = "松露蟹",
        ["Stone Golem"] = "石头人",
        ["Wilderness Golem"] = "荒野石魔",
        ["Bat"] = "普通蝙蝠",
        ["Frost Bat"] = "冰霜蝙蝠",
        ["Lava Bat"] = "熔岩蝙蝠",
        ["Iridium Bat"] = "铱蝙蝠",
        ["Haunted Skull"] = "幽灵头骨",
        ["Cursed Doll"] = "诅咒娃娃",
        ["Dust Spirit"] = "尘埃精灵(煤球)",
        ["Ghost"] = "幽灵",
        ["Carbon Ghost"] = "碳灵",
        ["Putrid Ghost"] = "腐臭幽灵",
        ["Skeleton"] = "骷髅",
        ["Skeleton Mage"] = "骷髅法师",
        ["Shadow Brute"] = "暗影狂徒",
        ["Shadow Shaman"] = "暗影萨满",
        ["Shadow Sniper"] = "暗影狙击手",
        ["Metal Head"] = "铁头怪",
        ["Hot Head"] = "熔岩火头怪",
        ["Squid Kid"] = "鱿鱼娃",
        ["Blue Squid"] = "蓝鱿鱼",
        ["Spider"] = "跳蛛",
        ["Serpent"] = "飞蛇",
        ["Royal Serpent"] = "皇家飞蛇",
        ["Mummy"] = "木乃伊",
        ["Pepper Rex"] = "霸王喷火龙",
        ["Lava Lurk"] = "熔岩潜伏怪",
        ["Magma Sprite"] = "熔岩精灵",
        ["Magma Sparker"] = "熔岩火花",
        ["Dwarvish Sentry"] = "矮人哨兵",
        ["False Magma Cap"] = "假熔岩菇"
    };

    /// <summary>
    /// Returns a clean Chinese display label for any live <see cref="Monster"/> instance.
    /// </summary>
    public static string GetDisplayNameZh(Monster m)
    {
        if (m == null) return "未知怪物";

        if (m is Bug bug && bug.isArmoredBug.Value)
            return "装甲虫";

        if (!string.IsNullOrWhiteSpace(m.Name) && EnglishNameToZh.TryGetValue(m.Name, out string? exactZh))
            return exactZh;

        return m switch
        {
            HotHead => "熔岩火头怪",
            MetalHead => "铁头怪",
            GreenSlime => "史莱姆",
            BigSlime => "巨型史莱姆",
            Bug => "臭虫",
            Grub => "蛆虫",
            Fly => "洞穴苍蝇",
            Duggy => "掘地虫",
            RockCrab => "石蟹",
            RockGolem => "石头人",
            Bat => "蝙蝠",
            DustSpirit => "尘埃精灵",
            Ghost => "幽灵",
            Skeleton => "骷髅",
            ShadowBrute => "暗影狂徒",
            ShadowShaman => "暗影萨满",
            ShadowGuy or ShadowGirl => "暗影人",
            Shooter => "暗影狙击手",
            SquidKid => "鱿鱼娃",
            BlueSquid => "蓝鱿鱼",
            Leaper => "跳蛛",
            Serpent => "飞蛇",
            Mummy => "木乃伊",
            DinoMonster => "霸王喷火龙",
            LavaLurk => "熔岩潜伏怪",
            DwarvishSentry => "矮人哨兵",
            Spiker => "熔岩尖刺",
            AngryRoger => "熔岩幽灵",
            _ => string.IsNullOrWhiteSpace(m.displayName) ? (m.Name ?? "未知怪物") : m.displayName
        };
    }

    public static string TranslateEnglishMonsterName(string rawName)
    {
        if (string.IsNullOrWhiteSpace(rawName))
            return "未知怪物";
        return EnglishNameToZh.TryGetValue(rawName.Trim(), out string? zh) ? zh : rawName.Trim();
    }

    /// <summary>
    /// Computes the exact real-time combat tactics for ANY live Stardew Valley 1.6 Monster subclass!
    /// </summary>
    public static LiveMonsterTactic AnalyzeLiveTactic(Monster m)
    {
        string label = GetDisplayNameZh(m);

        // 1. Completely invincible / untargetable states -> never swing, just sidestep!
        if (m is Spiker || (m is Bug bug && bug.isArmoredBug.Value))
        {
            return new LiveMonsterTactic(label, MonsterCombatBehavior.AvoidInvincible, 2.8f, 0f, 2.4f, 16, NeedPickaxe: false, SkipAttacking: true);
        }

        // 2. HotHead primed to explode -> emergency dash away >= 3.8 tiles!
        if (m is HotHead hot && hot.timeUntilExplode.Value > 0)
        {
            return new LiveMonsterTactic(label, MonsterCombatBehavior.FleeExplosion, 4.5f, 0f, 3.8f, 22, NeedPickaxe: false, SkipAttacking: true);
        }

        // 3. RockCrab / LavaCrab / IridiumCrab hiding in shell -> break shell with Pickaxe first!
        if (m is RockCrab crab && !crab.shellGone.Value)
        {
            return new LiveMonsterTactic(label, MonsterCombatBehavior.BreakShellFirst, 4.2f, 1.55f, 1.35f, 10, NeedPickaxe: true, SkipAttacking: false);
        }

        // 4. Flying / wall-ignoring chasers -> early awareness & crisp intercept right as they enter real weapon reach!
        if (m is Bat or Fly or Ghost or Serpent or AngryRoger)
        {
            float reach = m is Serpent ? 2.05f : 1.90f;
            float engage = m is Serpent ? 5.8f : 5.4f;
            return new LiveMonsterTactic(label, MonsterCombatBehavior.FlyingIntercept, engage, reach, 1.62f, 8, NeedPickaxe: false, SkipAttacking: false);
        }

        // 5. Ranged / caster / fire-breathing threats -> dodge telegraphed attack then close into real melee reach!
        if (m is Skeleton or ShadowShaman or SquidKid or BlueSquid or Shooter or DinoMonster or LavaLurk or DwarvishSentry)
        {
            bool activelyFiring =
                (m is DinoMonster dino && dino.attackState.Value == 1) ||
                (m is Shooter shooter && shooter.shooting.Value);

            return new LiveMonsterTactic(
                label,
                MonsterCombatBehavior.RangedDodgeAndClose,
                EngageRadiusTiles: 5.5f,
                StrikeReachTiles: 1.72f,
                SafeSpacingTiles: activelyFiring ? 3.0f : 1.52f,
                RetreatTicks: activelyFiring ? 18 : 10,
                NeedPickaxe: false,
                SkipAttacking: activelyFiring);
        }

        // 6. Heavy bruisers -> solid close-range strike (no air swings!) & controlled spacing
        if (m is BigSlime or ShadowBrute or RockGolem or MetalHead or HotHead or Leaper or Mummy or ShadowGuy or ShadowGirl)
        {
            return new LiveMonsterTactic(label, MonsterCombatBehavior.HeavyMeleeKite, 5.2f, 1.75f, 1.60f, 12, NeedPickaxe: false, SkipAttacking: false);
        }

        // 7. Standard melee monsters (GreenSlime, DustSpirit, Grub, Duggy, Bug) -> close in & strike cleanly!
        return new LiveMonsterTactic(label, MonsterCombatBehavior.StandardKite, 5.0f, 1.65f, 1.45f, 8, NeedPickaxe: false, SkipAttacking: false);
    }

    /// <summary>
    /// Summarizes all live monsters currently present in <paramref name="loc"/> grouped by Chinese display name.
    /// </summary>
    public static List<string> SummarizeLiveMonstersInLocation(GameLocation loc, int maxEntries = 8)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (NPC npc in loc.characters)
        {
            if (npc is Monster m && m.Health > 0 && !m.IsInvisible)
            {
                string label = GetDisplayNameZh(m);
                counts[label] = counts.GetValueOrDefault(label, 0) + 1;
            }
        }

        return counts
            .OrderByDescending(kv => kv.Value)
            .Take(maxEntries)
            .Select(kv => $"{kv.Key}x{kv.Value}")
            .ToList();
    }

    /// <summary>
    /// Builds a comprehensive monster kill & Adventure Guild Monster Slayer Quest progress report,
    /// returning both a compact multiplayer-chat summary and logging a full table to SMAPI console!
    /// </summary>
    public static string BuildMonsterStatsReport(WorkerMemory? memory, IMonitor? monitor = null)
    {
        if (Game1.player == null || Game1.stats == null)
            return "游戏未就绪，无法读取怪物统计。";

        // 1. Read native Stardew 1.6 per-monster kill counts from Game1.stats.specificMonstersKilled
        var killedByZh = new Dictionary<string, int>(StringComparer.Ordinal);
        long totalKilled = 0;
        if (Game1.stats.specificMonstersKilled != null)
        {
            foreach (var kv in Game1.stats.specificMonstersKilled)
            {
                if (kv.Value <= 0) continue;
                string zh = TranslateEnglishMonsterName(kv.Key);
                killedByZh[zh] = killedByZh.GetValueOrDefault(zh, 0) + kv.Value;
                totalKilled += kv.Value;
            }
        }

        // 2. Read native Stardew 1.6 Adventure Guild Monster Slayer Quests!
        var guildLines = new List<string>();
        int guildCompleted = 0;
        int guildTotal = 0;
        try
        {
            Dictionary<string, MonsterSlayerQuestData> quests = DataLoader.MonsterSlayerQuests(Game1.content);
            if (quests != null)
            {
                foreach (var kv in quests)
                {
                    MonsterSlayerQuestData q = kv.Value;
                    if (q?.Targets == null || q.Count <= 0) continue;
                    guildTotal++;

                    int count = 0;
                    foreach (string targetName in q.Targets)
                        count += Game1.stats.getMonstersKilled(targetName);

                    string name = TokenParser.ParseText(q.DisplayName);
                    if (string.IsNullOrWhiteSpace(name))
                        name = kv.Key;

                    bool done = count >= q.Count;
                    if (done) guildCompleted++;
                    guildLines.Add(done ? $"{name}:{count}/{q.Count}✓" : $"{name}:{count}/{q.Count}");
                }
            }
        }
        catch (Exception ex)
        {
            monitor?.Log($"[MonsterCatalog] Failed reading MonsterSlayerQuests: {ex.Message}", LogLevel.Trace);
        }

        // 3. Also read AI-tracked encounter & combat counts from WorkerMemory
        var aiEncountered = memory?.GetMonsterEncounterSnapshot() ?? new Dictionary<string, int>();
        var aiDefeated = memory?.GetMonsterDefeatedSnapshot() ?? new Dictionary<string, int>();

        // 4. Print full detailed breakdown to SMAPI console
        if (monitor != null)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"=== 矿洞怪物统计报告 (共收录 {AllMonsters.Count} 类全图鉴怪物 | 角色累计击杀 {totalKilled} 只) ===");
            if (killedByZh.Count > 0)
            {
                sb.AppendLine("【角色详细击杀记录】:");
                foreach (var kv in killedByZh.OrderByDescending(x => x.Value))
                    sb.AppendLine($"  - {kv.Key}: {kv.Value}");
            }
            if (guildLines.Count > 0)
            {
                sb.AppendLine($"【冒险家公会杀怪目标 ({guildCompleted}/{guildTotal})】:");
                foreach (string line in guildLines)
                    sb.AppendLine($"  - {line}");
            }
            if (aiEncountered.Count > 0 || aiDefeated.Count > 0)
            {
                sb.AppendLine("【AI 战地遭遇/击杀记录】:");
                foreach (var kv in aiEncountered.OrderByDescending(x => x.Value))
                {
                    int kills = aiDefeated.GetValueOrDefault(kv.Key, 0);
                    sb.AppendLine($"  - {kv.Key}: 遭遇 {kv.Value} 只 / 击杀 {kills} 只");
                }
            }
            monitor.Log(sb.ToString(), LogLevel.Info);
        }

        // 5. Build crisp chat-friendly summary
        string topKilled = killedByZh.Count > 0
            ? string.Join("、", killedByZh.OrderByDescending(x => x.Value).Take(6).Select(x => $"{x.Key}x{x.Value}"))
            : "暂无击杀记录";

        string guildProgress = guildLines.Count > 0
            ? $" | 公会目标({guildCompleted}/{guildTotal}): {string.Join(" ", guildLines.Take(6))}"
            : string.Empty;

        string liveHere = Game1.currentLocation != null
            ? SummarizeLiveMonstersInLocation(Game1.currentLocation, 5) is { Count: > 0 } live
                ? $" | 本层现存: {string.Join("、", live)}"
                : string.Empty
            : string.Empty;

        return $"矿洞怪物统计(已收录全{AllMonsters.Count}类战术 | 累计杀怪{totalKilled}只): {topKilled}{guildProgress}{liveHere}（完整明细已输出SMAPI后台）";
    }

    /// <summary>
    /// Look up a specific monster's guide entry, floor locations, AI counter-tactics, and player kill count.
    /// </summary>
    public static string? LookupMonsterGuide(string query)
    {
        if (string.IsNullOrWhiteSpace(query))
            return null;

        string q = query.Trim();
        MonsterGuideEntry? match = AllMonsters.FirstOrDefault(e =>
            e.NameZh.Contains(q, StringComparison.OrdinalIgnoreCase) ||
            e.Key.Equals(q, StringComparison.OrdinalIgnoreCase) ||
            e.Aliases.Any(a => a.Equals(q, StringComparison.OrdinalIgnoreCase) || q.Contains(a, StringComparison.OrdinalIgnoreCase)));

        if (match == null)
            return null;

        // Sum player kills across all matching aliases in Game1.stats
        int killed = 0;
        if (Game1.stats?.specificMonstersKilled != null)
        {
            foreach (var kv in Game1.stats.specificMonstersKilled)
            {
                if (kv.Value <= 0) continue;
                string zh = TranslateEnglishMonsterName(kv.Key);
                if (match.NameZh.Contains(zh, StringComparison.OrdinalIgnoreCase) ||
                    match.Aliases.Any(a => kv.Key.Equals(a, StringComparison.OrdinalIgnoreCase)))
                {
                    killed += kv.Value;
                }
            }
        }

        return $"【{match.NameZh}】出没:{match.AreaZh} | 已击杀:{killed}只 | 应对攻略:{match.TacticZh}";
    }
}
