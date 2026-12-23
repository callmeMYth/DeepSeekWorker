using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using StardewModdingAPI;
using StardewValley;
using StardewValley.GameData.Locations;
using StardewValley.GameData.Objects;

namespace DeepSeekWorker.Brain;

/// <summary>
/// Two-tier self-lookup helper so the AI can look up unfamiliar game mechanics on its own:
/// 1. Instant local Stardew Valley 1.6 live game data (items, fish seasons/times/locations, mine floors).
/// 2. Optional Stardew Valley Wiki MediaWiki summary query with persistent local disk cache.
/// </summary>
public sealed class KnowledgeHelper
{
    private const int MaxWikiSnippetChars = 520;

    private readonly object _cacheLock = new();
    private readonly string _cacheFilePath;
    private readonly IMonitor _monitor;
    private readonly Func<ModConfig> _getConfig;
    private readonly Dictionary<string, string> _wikiCache;

    public KnowledgeHelper(string modDirectoryPath, IMonitor monitor, Func<ModConfig> getConfig)
    {
        _monitor = monitor;
        _getConfig = getConfig;
        _cacheFilePath = Path.Combine(modDirectoryPath, "wiki_cache.json");
        _wikiCache = LoadCache();
    }

    /// <summary>
    /// Must be called on the SMAPI main thread. Queries live Stardew Valley 1.6 data
    /// (objects, fish schedules/locations, mining floor ranges, and current save state).
    /// </summary>
    public string LookupLocalGameDataOnMainThread(string query)
    {
        if (string.IsNullOrWhiteSpace(query))
            return "空查询。";

        string q = query.Trim();
        var sb = new StringBuilder();

        // 1. Built-in quick mining/forage/monster encyclopedia cheat sheet
        AppendBuiltInMechanicsHint(q, sb);

        string? monsterGuide = Core.MonsterCatalog.LookupMonsterGuide(q);
        if (!string.IsNullOrEmpty(monsterGuide))
            sb.AppendLine(monsterGuide);

        if (q.Contains("怪物") || q.Contains("杀怪") || q.Contains("公会") || q.Contains("monster", StringComparison.OrdinalIgnoreCase) || q.Contains("slayer", StringComparison.OrdinalIgnoreCase))
            sb.AppendLine(Core.MonsterCatalog.BuildMonsterStatsReport(memory: null, monitor: null));

        // 2. Match Stardew 1.6 Game1.objectData (by display name, internal name, or ID)
        var matchedObjects = new List<(string Id, ObjectData Data, string DisplayName)>();
        if (Game1.objectData != null)
        {
            foreach (var kv in Game1.objectData)
            {
                string id = kv.Key;
                ObjectData data = kv.Value;
                string displayName = TokenParserSafe(data.DisplayName, data.Name ?? id);

                if (string.Equals(id, q, StringComparison.OrdinalIgnoreCase) ||
                    displayName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    (data.Name?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false))
                {
                    matchedObjects.Add((id, data, displayName));
                    if (matchedObjects.Count >= 5)
                        break;
                }
            }
        }

        if (matchedObjects.Count > 0)
        {
            sb.AppendLine("游戏物品数据:");
            Dictionary<string, string>? fishTable = null;
            try
            {
                fishTable = DataLoader.Fish(Game1.content);
            }
            catch { }

            foreach (var (id, data, displayName) in matchedObjects)
            {
                sb.Append($"- {displayName} (id={id}, en={data.Name}, type={data.Type}, price={data.Price}");
                if (data.Edibility > 0)
                    sb.Append($", edibility={data.Edibility}");
                sb.AppendLine(")");

                // If it's a fish, look up exact schedule/weather/locations!
                if (fishTable != null && fishTable.TryGetValue(id, out string? fishRaw) && !string.IsNullOrEmpty(fishRaw))
                {
                    string[] cols = fishRaw.Split('/');
                    if (cols.Length >= 8)
                    {
                        sb.AppendLine($"  钓鱼信息: 时间={cols[5]}, 季节={cols[6]}, 天气={cols[7]}");
                    }

                    var locs = FindFishLocations(id);
                    if (locs.Count > 0)
                        sb.AppendLine($"  可钓地点: {string.Join(", ", locs)}");
                }
            }
        }

        // 3. Mention current full date/days/weather/mine progress for context
        if (Context.IsWorldReady && Game1.player != null)
        {
            sb.AppendLine($"当前日期与环境: {Core.WorldSnapshot.FormatDateSummary()} | 已解锁矿洞最深层={Game1.player.deepestMineLevel}");
        }

        string result = sb.ToString().Trim();
        return result.Length > 0 ? result : $"本地游戏库未直接命中 '{q}'。";
    }

    /// <summary>
    /// Background-thread async lookup against Stardew Valley Wiki (Chinese first, English fallback),
    /// cached persistently in wiki_cache.json to avoid repeat requests and save tokens.
    /// </summary>
    public async Task<string> SearchWikiAsync(string query, CancellationToken ct)
    {
        string normalized = query.Trim();
        if (string.IsNullOrEmpty(normalized))
            return "Wiki查询为空。";

        lock (_cacheLock)
        {
            if (_wikiCache.TryGetValue(normalized, out string? cached))
                return $"[Wiki缓存] {cached}";
        }

        string? result = await QueryMediaWikiAsync("https://zh.stardewvalleywiki.com/mediawiki/api.php", normalized, ct);
        if (string.IsNullOrWhiteSpace(result))
            result = await QueryMediaWikiAsync("https://stardewvalleywiki.com/mediawiki/api.php", normalized, ct);

        if (string.IsNullOrWhiteSpace(result))
            return $"Wiki未查到 '{normalized}' 的相关条目。";

        if (result.Length > MaxWikiSnippetChars)
            result = result.Substring(0, MaxWikiSnippetChars) + "...";

        lock (_cacheLock)
        {
            _wikiCache[normalized] = result;
            SaveCacheLocked();
        }

        return $"[Wiki] {result}";
    }

    private async Task<string?> QueryMediaWikiAsync(string apiBase, string query, CancellationToken ct)
    {
        try
        {
            string proxy = _getConfig().ProxyUrl;
            string searchUrl = $"{apiBase}?action=query&list=search&srsearch={Uri.EscapeDataString(query)}&format=json&srlimit=2";
            using HttpResponseMessage searchResp = await NetworkHttpHelper.SendWithSmartFallbackAsync(() =>
            {
                var req = new HttpRequestMessage(HttpMethod.Get, searchUrl);
                req.Headers.UserAgent.ParseAdd("DeepSeekWorker-StardewMod/1.0");
                return req;
            }, proxy, TimeSpan.FromSeconds(8), ct);
            if (!searchResp.IsSuccessStatusCode)
                return null;

            string searchJson = await searchResp.Content.ReadAsStringAsync(ct);
            JObject searchObj = JObject.Parse(searchJson);
            JToken? hits = searchObj["query"]?["search"];
            if (hits == null || !hits.HasValues)
                return null;

            string? bestTitle = hits[0]?["title"]?.ToString();
            if (string.IsNullOrWhiteSpace(bestTitle))
                return null;

            string extractUrl = $"{apiBase}?action=query&prop=extracts&exintro=1&explaintext=1&exchars={MaxWikiSnippetChars}&titles={Uri.EscapeDataString(bestTitle)}&format=json&redirects=1";
            using HttpResponseMessage extResp = await NetworkHttpHelper.SendWithSmartFallbackAsync(() =>
            {
                var req = new HttpRequestMessage(HttpMethod.Get, extractUrl);
                req.Headers.UserAgent.ParseAdd("DeepSeekWorker-StardewMod/1.0");
                return req;
            }, proxy, TimeSpan.FromSeconds(8), ct);
            if (!extResp.IsSuccessStatusCode)
                return null;

            string extJson = await extResp.Content.ReadAsStringAsync(ct);
            JObject extObj = JObject.Parse(extJson);
            JToken? pages = extObj["query"]?["pages"];
            if (pages is not JObject pagesObj)
                return null;

            foreach (var prop in pagesObj.Properties())
            {
                string? extract = prop.Value?["extract"]?.ToString()?.Trim();
                if (!string.IsNullOrWhiteSpace(extract))
                {
                    string clean = extract.Replace("\r", " ").Replace("\n\n", "\n").Trim();
                    return $"{bestTitle}: {clean}";
                }
            }
        }
        catch (Exception ex)
        {
            _monitor.Log($"[KnowledgeHelper] Wiki lookup failed for '{query}' on {apiBase}: {ex.Message}", LogLevel.Trace);
        }

        return null;
    }

    private static List<string> FindFishLocations(string fishId)
    {
        var result = new List<string>();
        if (Game1.locationData == null)
            return result;

        string qualified = "(O)" + fishId;
        foreach (var kv in Game1.locationData)
        {
            LocationData locData = kv.Value;
            if (locData?.Fish == null)
                continue;

            bool found = locData.Fish.Any(f =>
                string.Equals(f.ItemId, qualified, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(f.ItemId, fishId, StringComparison.OrdinalIgnoreCase));

            if (found)
            {
                result.Add(kv.Key);
                if (result.Count >= 6)
                    break;
            }
        }

        return result;
    }

    private static void AppendBuiltInMechanicsHint(string q, StringBuilder sb)
    {
        string lower = q.ToLowerInvariant();
        if (lower.Contains("铜") || lower.Contains("copper"))
            sb.AppendLine("矿洞提示: 铜矿(Copper Ore)主要出产于矿洞 1-39 层（31-39 层较密）。");
        if (lower.Contains("铁") || lower.Contains("iron"))
            sb.AppendLine("矿洞提示: 铁矿(Iron Ore)主要出产于矿洞 40-79 层（41-79 层）。");
        if (lower.Contains("金") || lower.Contains("gold"))
            sb.AppendLine("矿洞提示: 金矿(Gold Ore)主要出产于矿洞 80-119 层。");
        if (lower.Contains("煤") || lower.Contains("coal"))
            sb.AppendLine("矿洞提示: 煤炭主要来自矿洞 40-79 层灰尘精灵掉落及矿车/煤炭节点。");
        if (lower.Contains("硬木") || lower.Contains("hardwood"))
            sb.AppendLine("采集提示: 硬木需要钢斧以上砍伐大树桩(农场/秘密森林 Woods)。");
        if (lower.Contains("贝壳") || lower.Contains("珊瑚") || lower.Contains("海胆") || lower.Contains("shell") || lower.Contains("beach"))
            sb.AppendLine("采集提示: 蛤、鸟蛤、牡蛎、贻贝、珊瑚、海胆等海滩采集物在 Beach 地图刷新。");
    }

    private static string TokenParserSafe(string? tokenText, string fallback)
    {
        if (string.IsNullOrWhiteSpace(tokenText))
            return fallback;
        try
        {
            string parsed = StardewValley.TokenizableStrings.TokenParser.ParseText(tokenText);
            return string.IsNullOrWhiteSpace(parsed) ? fallback : parsed;
        }
        catch
        {
            return fallback;
        }
    }

    private Dictionary<string, string> LoadCache()
    {
        try
        {
            if (File.Exists(_cacheFilePath))
            {
                var loaded = JsonConvert.DeserializeObject<Dictionary<string, string>>(File.ReadAllText(_cacheFilePath));
                if (loaded != null)
                    return new Dictionary<string, string>(loaded, StringComparer.OrdinalIgnoreCase);
            }
        }
        catch (Exception ex)
        {
            _monitor.Log($"[KnowledgeHelper] Failed to load wiki cache: {ex.Message}", LogLevel.Trace);
        }

        return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    }

    private void SaveCacheLocked()
    {
        try
        {
            File.WriteAllText(_cacheFilePath, JsonConvert.SerializeObject(_wikiCache, Formatting.Indented));
        }
        catch (Exception ex)
        {
            _monitor.Log($"[KnowledgeHelper] Failed to save wiki cache: {ex.Message}", LogLevel.Trace);
        }
    }
}
