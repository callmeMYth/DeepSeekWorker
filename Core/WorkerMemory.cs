using DeepSeekWorker.Movement;
using Microsoft.Xna.Framework;
using Newtonsoft.Json;
using StardewModdingAPI;
using StardewValley;
using StardewValley.Objects;
using StardewValley.Tools;
using SObject = StardewValley.Object;

namespace DeepSeekWorker.Core;

public sealed class ChestRef
{
    public string LocationName { get; set; } = string.Empty;
    public int TileX { get; set; }
    public int TileY { get; set; }

    public Point ToPoint() => new(TileX, TileY);

    public bool Matches(string locName, Point tile) =>
        string.Equals(LocationName, locName, StringComparison.OrdinalIgnoreCase) &&
        TileX == tile.X && TileY == tile.Y;
}

public sealed class OwnedToolRecord
{
    public string Category { get; set; } = string.Empty;        // pickaxe, axe, hoe, wateringcan, fishingrod, scythe, weapon
    public string QualifiedItemId { get; set; } = string.Empty; // e.g. (T)Pickaxe, (T)CopperPickaxe, (T)BambooPole
    public string Name { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public int UpgradeLevel { get; set; }
    public bool StoredInOwnChest { get; set; }
    public DateTime LastSeenUtc { get; set; } = DateTime.UtcNow;
}

public sealed class CharacterProfileSnapshot
{
    public long UniqueMultiplayerID { get; set; }
    public string FarmerName { get; set; } = string.Empty;
    public string FarmName { get; set; } = string.Empty;
    public string HomeCabinName { get; set; } = string.Empty;
    public string FavoriteThing { get; set; } = string.Empty;
    public bool IsMale { get; set; }
    public int Year { get; set; }
    public string Season { get; set; } = string.Empty;
    public int DayOfMonth { get; set; }
    public int TotalDays { get; set; }
    public int Money { get; set; }
    public int MaxHealth { get; set; }
    public int MaxStamina { get; set; }
    public int DeepestMineLevel { get; set; }
    public int FarmingLevel { get; set; }
    public int MiningLevel { get; set; }
    public int ForagingLevel { get; set; }
    public int FishingLevel { get; set; }
    public int CombatLevel { get; set; }
    public bool ClaimedStarterGift { get; set; }
    public string ClaimedStarterGiftItems { get; set; } = string.Empty;
    public List<string> InventorySnapshot { get; set; } = new();
    public DateTime SavedAtUtc { get; set; } = DateTime.UtcNow;
}

public sealed class SavedPlanStep
{
    public string ToolName { get; set; } = string.Empty;
    public string ArgsJson { get; set; } = "{}";
    public string Summary { get; set; } = string.Empty;
}

/// <summary>
/// Persisted dedicated independent working zone on the Farm for this AI farmhand:
/// cleanly separated from the host/friends' main farmhouse yard, with neatly divided
/// crop plot & artisan brewing/processing workshop sub-zones!
/// </summary>
public sealed class FarmZoneArea
{
    public string LocationName { get; set; } = "Farm";
    public int OriginX { get; set; }
    public int OriginY { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }

    public int CropMinX { get; set; }
    public int CropMinY { get; set; }
    public int CropMaxX { get; set; }
    public int CropMaxY { get; set; }

    public int BrewMinX { get; set; }
    public int BrewMinY { get; set; }
    public int BrewMaxX { get; set; }
    public int BrewMaxY { get; set; }

    public int CoopSpotX { get; set; }
    public int CoopSpotY { get; set; }
    public bool UserPinned { get; set; }

    public bool ContainsCropTile(Point p) =>
        p.X >= CropMinX && p.X <= CropMaxX && p.Y >= CropMinY && p.Y <= CropMaxY;

    public bool ContainsBrewTile(Point p) =>
        p.X >= BrewMinX && p.X <= BrewMaxX && p.Y >= BrewMinY && p.Y <= BrewMaxY;

    public bool ContainsZoneTile(Point p) =>
        p.X >= OriginX && p.X < OriginX + Width && p.Y >= OriginY && p.Y < OriginY + Height;

    public Point GetCropCenter() => new((CropMinX + CropMaxX) / 2, (CropMinY + CropMaxY) / 2);
    public Point GetBrewCenter() => new((BrewMinX + BrewMaxX) / 2, (BrewMinY + BrewMaxY) / 2);

    public string FormatSummary() =>
        $"{LocationGraph.FormatDisplayName(LocationName)}({OriginX},{OriginY} {Width}x{Height} | 种植区({CropMinX},{CropMinY})-({CropMaxX},{CropMaxY}) | 工坊区({BrewMinX},{BrewMinY})-({BrewMaxX},{BrewMaxY}))";
}

/// <summary>
/// A persistent recurring daily schedule entry automatically executed by this AI every morning.
/// </summary>
public sealed class DailyScheduleItem
{
    public string Id { get; set; } = string.Empty;
    public string TitleZh { get; set; } = string.Empty;
    public string ActionType { get; set; } = string.Empty; // animals, farm_zone, farm_water, brewing, forage_sell, fish_sell
    public int Priority { get; set; } = 50;
    public bool Enabled { get; set; } = true;
    public string ParamsJson { get; set; } = "{}";
    public int AddedAtDay { get; set; }
}

public sealed class WorkerProfileMemory
{
    public CharacterProfileSnapshot? Character { get; set; }
    public ChestRef? CropChest { get; set; }
    public ChestRef? PersonalToolChest { get; set; }
    public FarmZoneArea? IndependentZone { get; set; }
    public List<DailyScheduleItem> DailySchedule { get; set; } = new();
    public List<OwnedToolRecord> OwnedTools { get; set; } = new();
    public List<LiveInventoryItemRecord> LiveInventory { get; set; } = new();
    public Dictionary<string, string> BestTools { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public List<string> CustomAllowedFoods { get; set; } = new();
    public List<SavedPlanStep> SavedPlan { get; set; } = new();
    public Dictionary<string, int> MonstersEncountered { get; set; } = new();
    public Dictionary<string, int> MonstersDefeated { get; set; } = new();
}

/// <summary>
/// Persists this AI farmhand's dedicated chests (crop chest + personal tool chest)
/// and exact fingerprints of all tools/weapons owned by THIS farmhand so it NEVER
/// takes another player's tools by mistake.
/// Scoped per save & farmhand UniqueMultiplayerID.
/// </summary>
public sealed class WorkerMemory
{
    private readonly object _lock = new();
    private readonly string _filePath;
    private readonly string _characterProfilePath;
    private readonly IMonitor _monitor;
    private Dictionary<string, WorkerProfileMemory> _allProfiles;

    public WorkerMemory(string modDirectoryPath, IMonitor monitor)
    {
        _monitor = monitor;
        _filePath = Path.Combine(modDirectoryPath, "worker_memory.json");
        _characterProfilePath = Path.Combine(modDirectoryPath, "character_profile.json");
        _allProfiles = LoadAll();
    }

    private string CurrentProfileKey
    {
        get
        {
            string save = Constants.SaveFolderName ?? Game1.uniqueIDForThisGame.ToString();
            long uid = Game1.player?.UniqueMultiplayerID ?? 0;
            return $"{save}_{uid}";
        }
    }

    private WorkerProfileMemory GetCurrentProfileLocked()
    {
        string key = CurrentProfileKey;
        if (!_allProfiles.TryGetValue(key, out var prof) || prof == null)
        {
            prof = new WorkerProfileMemory();
            _allProfiles[key] = prof;
        }
        return prof;
    }

    public ChestRef? GetCropChest()
    {
        lock (_lock)
            return GetCurrentProfileLocked().CropChest;
    }

    public ChestRef? GetPersonalToolChest()
    {
        lock (_lock)
            return GetCurrentProfileLocked().PersonalToolChest;
    }

    public void SetCropChest(string locationName, Point tile)
    {
        lock (_lock)
        {
            GetCurrentProfileLocked().CropChest = new ChestRef
            {
                LocationName = locationName,
                TileX = tile.X,
                TileY = tile.Y
            };
            SaveAllLocked();
        }
    }

    public void SetPersonalToolChest(string locationName, Point tile)
    {
        lock (_lock)
        {
            GetCurrentProfileLocked().PersonalToolChest = new ChestRef
            {
                LocationName = locationName,
                TileX = tile.X,
                TileY = tile.Y
            };
            SaveAllLocked();
        }
    }

    public List<SavedPlanStep> GetSavedPlan()
    {
        lock (_lock)
        {
            return GetCurrentProfileLocked().SavedPlan
                .Select(s => new SavedPlanStep
                {
                    ToolName = s.ToolName,
                    ArgsJson = s.ArgsJson,
                    Summary = s.Summary
                })
                .ToList();
        }
    }

    public void SavePlan(IEnumerable<SavedPlanStep> steps)
    {
        lock (_lock)
        {
            var prof = GetCurrentProfileLocked();
            prof.SavedPlan = steps
                .Where(s => !string.IsNullOrWhiteSpace(s.ToolName))
                .Select(s => new SavedPlanStep
                {
                    ToolName = s.ToolName,
                    ArgsJson = string.IsNullOrWhiteSpace(s.ArgsJson) ? "{}" : s.ArgsJson,
                    Summary = s.Summary ?? string.Empty
                })
                .ToList();
            SaveAllLocked();
        }
    }

    public void ClearSavedPlan()
    {
        lock (_lock)
        {
            var prof = GetCurrentProfileLocked();
            if (prof.SavedPlan.Count > 0)
            {
                prof.SavedPlan.Clear();
                SaveAllLocked();
            }
        }
    }

    public FarmZoneArea? GetIndependentZone()
    {
        lock (_lock)
        {
            var z = GetCurrentProfileLocked().IndependentZone;
            if (z == null || z.Width <= 0 || z.Height <= 0)
                return null;
            return new FarmZoneArea
            {
                LocationName = z.LocationName,
                OriginX = z.OriginX,
                OriginY = z.OriginY,
                Width = z.Width,
                Height = z.Height,
                CropMinX = z.CropMinX,
                CropMinY = z.CropMinY,
                CropMaxX = z.CropMaxX,
                CropMaxY = z.CropMaxY,
                BrewMinX = z.BrewMinX,
                BrewMinY = z.BrewMinY,
                BrewMaxX = z.BrewMaxX,
                BrewMaxY = z.BrewMaxY,
                CoopSpotX = z.CoopSpotX,
                CoopSpotY = z.CoopSpotY,
                UserPinned = z.UserPinned
            };
        }
    }

    public void SetIndependentZone(FarmZoneArea zone)
    {
        lock (_lock)
        {
            GetCurrentProfileLocked().IndependentZone = zone;
            SaveAllLocked();
        }
    }

    public List<DailyScheduleItem> GetDailySchedule()
    {
        lock (_lock)
        {
            return GetCurrentProfileLocked().DailySchedule
                .OrderBy(i => i.Priority)
                .ThenBy(i => i.Id, StringComparer.OrdinalIgnoreCase)
                .Select(i => new DailyScheduleItem
                {
                    Id = i.Id,
                    TitleZh = i.TitleZh,
                    ActionType = i.ActionType,
                    Priority = i.Priority,
                    Enabled = i.Enabled,
                    ParamsJson = i.ParamsJson,
                    AddedAtDay = i.AddedAtDay
                })
                .ToList();
        }
    }

    public bool AddOrUpdateScheduleItem(DailyScheduleItem item)
    {
        if (string.IsNullOrWhiteSpace(item.Id) || string.IsNullOrWhiteSpace(item.ActionType))
            return false;

        lock (_lock)
        {
            var prof = GetCurrentProfileLocked();
            var existing = prof.DailySchedule.FirstOrDefault(x =>
                string.Equals(x.Id, item.Id, StringComparison.OrdinalIgnoreCase));

            if (existing != null)
            {
                existing.TitleZh = item.TitleZh;
                existing.ActionType = item.ActionType;
                existing.Priority = item.Priority;
                existing.Enabled = item.Enabled;
                existing.ParamsJson = string.IsNullOrWhiteSpace(item.ParamsJson) ? "{}" : item.ParamsJson;
            }
            else
            {
                prof.DailySchedule.Add(new DailyScheduleItem
                {
                    Id = item.Id.Trim(),
                    TitleZh = item.TitleZh.Trim(),
                    ActionType = item.ActionType.Trim(),
                    Priority = item.Priority,
                    Enabled = item.Enabled,
                    ParamsJson = string.IsNullOrWhiteSpace(item.ParamsJson) ? "{}" : item.ParamsJson,
                    AddedAtDay = item.AddedAtDay > 0 ? item.AddedAtDay : (Game1.Date?.TotalDays ?? 0) + 1
                });
            }

            prof.DailySchedule = prof.DailySchedule
                .OrderBy(x => x.Priority)
                .ThenBy(x => x.Id, StringComparer.OrdinalIgnoreCase)
                .ToList();

            SaveAllLocked();
            return true;
        }
    }

    public bool RemoveScheduleItem(string idOrKeywordOrIndex, out string removedTitle)
    {
        removedTitle = string.Empty;
        if (string.IsNullOrWhiteSpace(idOrKeywordOrIndex))
            return false;

        string key = idOrKeywordOrIndex.Trim();
        lock (_lock)
        {
            var prof = GetCurrentProfileLocked();
            if (prof.DailySchedule.Count == 0)
                return false;

            prof.DailySchedule = prof.DailySchedule.OrderBy(x => x.Priority).ToList();

            DailyScheduleItem? match = null;
            if (int.TryParse(key, out int oneBased) && oneBased >= 1 && oneBased <= prof.DailySchedule.Count)
            {
                match = prof.DailySchedule[oneBased - 1];
            }
            else
            {
                match = prof.DailySchedule.FirstOrDefault(x =>
                    x.Id.Equals(key, StringComparison.OrdinalIgnoreCase) ||
                    x.ActionType.Equals(key, StringComparison.OrdinalIgnoreCase) ||
                    x.TitleZh.Contains(key, StringComparison.OrdinalIgnoreCase));
            }

            if (match == null)
                return false;

            removedTitle = match.TitleZh;
            prof.DailySchedule.Remove(match);
            SaveAllLocked();
            return true;
        }
    }

    public void ClearDailySchedule()
    {
        lock (_lock)
        {
            var prof = GetCurrentProfileLocked();
            if (prof.DailySchedule.Count > 0)
            {
                prof.DailySchedule.Clear();
                SaveAllLocked();
            }
        }
    }

    public string FormatDailyScheduleText()
    {
        var items = GetDailySchedule();
        if (items.Count == 0)
            return "每日日程清单目前为空（可发 赚钱计划 或 加日程 <酿酒/喂鸡/种地/钓鱼/采集> 自动添加）";

        string list = string.Join(" -> ", items.Select((x, idx) =>
            $"[{idx + 1}]{(x.Enabled ? "" : "(停)")}{x.TitleZh}"));
        return $"我的每日日程清单({items.Count}项): {list}";
    }

    public void RecordMonsterEncounter(string monsterNameZh)
    {
        if (string.IsNullOrWhiteSpace(monsterNameZh)) return;
        lock (_lock)
        {
            var prof = GetCurrentProfileLocked();
            prof.MonstersEncountered[monsterNameZh] = prof.MonstersEncountered.GetValueOrDefault(monsterNameZh, 0) + 1;
            SaveAllLocked();
        }
    }

    public void RecordMonsterDefeated(string monsterNameZh)
    {
        if (string.IsNullOrWhiteSpace(monsterNameZh)) return;
        lock (_lock)
        {
            var prof = GetCurrentProfileLocked();
            prof.MonstersDefeated[monsterNameZh] = prof.MonstersDefeated.GetValueOrDefault(monsterNameZh, 0) + 1;
            SaveAllLocked();
        }
    }

    public Dictionary<string, int> GetMonsterEncounterSnapshot()
    {
        lock (_lock)
            return new Dictionary<string, int>(GetCurrentProfileLocked().MonstersEncountered, StringComparer.Ordinal);
    }

    public Dictionary<string, int> GetMonsterDefeatedSnapshot()
    {
        lock (_lock)
            return new Dictionary<string, int>(GetCurrentProfileLocked().MonstersDefeated, StringComparer.Ordinal);
    }

    /// <summary>
    /// Scan the AI farmhand's own current inventory and register/update every tool & weapon
    /// currently carried as owned by this AI farmhand (and mark StoredInOwnChest = false).
    /// Also records any tool currently being upgraded at Clint's.
    /// </summary>
    /// <summary>
    /// Capture and persist this AI farmhand's complete character profile (identity, skills, money,
    /// mine progress, inventory snapshot, starter gift status, and owned tools) to disk.
    /// </summary>
    public CharacterProfileSnapshot? SaveCharacterSnapshot(bool? markStarterGiftClaimed = null, string? giftItemsSummary = null)
    {
        Farmer? p = Game1.player;
        if (p == null)
            return null;

        lock (_lock)
        {
            var prof = GetCurrentProfileLocked();
            var prev = prof.Character;

            var invList = new List<string>();
            foreach (Item? item in p.Items)
            {
                if (item == null) continue;
                string n = string.IsNullOrWhiteSpace(item.DisplayName) ? item.Name : item.DisplayName;
                invList.Add(item is Tool t ? $"{n}(Lv{t.UpgradeLevel})" : $"{n}x{item.Stack}");
            }

            bool claimed = markStarterGiftClaimed ?? (prev?.ClaimedStarterGift ?? false);
            string giftText = !string.IsNullOrWhiteSpace(giftItemsSummary)
                ? giftItemsSummary
                : (prev?.ClaimedStarterGiftItems ?? string.Empty);

            var snap = new CharacterProfileSnapshot
            {
                UniqueMultiplayerID = p.UniqueMultiplayerID,
                FarmerName = p.Name ?? string.Empty,
                FarmName = p.farmName.Value ?? string.Empty,
                HomeCabinName = LocationGraph.GetPlayerHomeLocationName(),
                FavoriteThing = p.favoriteThing.Value ?? string.Empty,
                IsMale = p.IsMale,
                Year = Game1.year,
                Season = Game1.currentSeason ?? string.Empty,
                DayOfMonth = Game1.dayOfMonth,
                TotalDays = Game1.Date.TotalDays + 1,
                Money = p.Money,
                MaxHealth = p.maxHealth,
                MaxStamina = p.MaxStamina,
                DeepestMineLevel = p.deepestMineLevel,
                FarmingLevel = p.FarmingLevel,
                MiningLevel = p.MiningLevel,
                ForagingLevel = p.ForagingLevel,
                FishingLevel = p.FishingLevel,
                CombatLevel = p.CombatLevel,
                ClaimedStarterGift = claimed,
                ClaimedStarterGiftItems = giftText,
                InventorySnapshot = invList,
                SavedAtUtc = DateTime.UtcNow
            };

            prof.Character = snap;
            SaveAllLocked();

            try
            {
                File.WriteAllText(_characterProfilePath, JsonConvert.SerializeObject(snap, Formatting.Indented));
            }
            catch (Exception ex)
            {
                _monitor.Log($"[WorkerMemory] Failed to write {_characterProfilePath}: {ex.Message}", LogLevel.Trace);
            }

            return snap;
        }
    }

    public string FormatCharacterProfileText()
    {
        var snap = SaveCharacterSnapshot();
        if (snap == null)
            return "人物信息未就绪";

        string giftStr = snap.ClaimedStarterGift
            ? (string.IsNullOrEmpty(snap.ClaimedStarterGiftItems) ? "已领" : $"已领({snap.ClaimedStarterGiftItems})")
            : "未领";

        return $"人物:{snap.FarmerName}({snap.FarmName}农场) | 小屋:{snap.HomeCabinName} | 技能[耕{snap.FarmingLevel} 矿{snap.MiningLevel} 采{snap.ForagingLevel} 钓{snap.FishingLevel} 战{snap.CombatLevel}] | 钱:{snap.Money:N0}g | 新手礼包:{giftStr}";
    }

    public void SyncOwnedToolsFromInventory()
    {
        Farmer? p = Game1.player;
        if (p == null)
            return;

        lock (_lock)
        {
            var prof = GetCurrentProfileLocked();
            bool changed = false;

            foreach (Item? item in p.Items)
            {
                if (item is Tool t)
                {
                    if (UpsertOwnedToolLocked(prof, t, storedInChest: false))
                        changed = true;
                }
            }

            if (p.toolBeingUpgraded.Value is Tool upgrading)
            {
                if (UpsertOwnedToolLocked(prof, upgrading, storedInChest: false))
                    changed = true;
            }

            if (changed)
                SaveAllLocked();
        }
    }

    /// <summary>Mark a specific tool owned by this AI as stored inside its personal tool chest.</summary>
    public void MarkToolStoredInOwnChest(Tool tool)
    {
        lock (_lock)
        {
            var prof = GetCurrentProfileLocked();
            UpsertOwnedToolLocked(prof, tool, storedInChest: true);
            SaveAllLocked();
        }
    }

    /// <summary>Mark a specific tool as retrieved back into this AI's inventory.</summary>
    public void MarkToolRetrievedToInventory(Tool tool)
    {
        lock (_lock)
        {
            var prof = GetCurrentProfileLocked();
            UpsertOwnedToolLocked(prof, tool, storedInChest: false);
            SaveAllLocked();
        }
    }

    /// <summary>Check whether this AI has a recorded tool of the given category stored in its personal chest.</summary>
    public bool HasRecordedStoredTool(string category)
    {
        string norm = NormalizeCategory(category);
        lock (_lock)
        {
            var prof = GetCurrentProfileLocked();
            return prof.OwnedTools.Any(r =>
                r.StoredInOwnChest &&
                string.Equals(r.Category, norm, StringComparison.OrdinalIgnoreCase));
        }
    }

    /// <summary>
    /// STRICT ownership verification before taking ANY tool out of the personal tool chest!
    /// Only returns true if this exact tool (category + QualifiedItemId + UpgradeLevel) was
    /// explicitly recorded as owned by THIS AI and stored in its own chest.
    /// </summary>
    public bool IsMyRecordedStoredTool(Item item, string? requiredCategory = null)
    {
        if (item is not Tool t)
            return false;

        string cat = ClassifyToolCategory(t);
        if (!string.IsNullOrEmpty(requiredCategory) &&
            !string.Equals(cat, NormalizeCategory(requiredCategory), StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        lock (_lock)
        {
            var prof = GetCurrentProfileLocked();
            return prof.OwnedTools.Any(r =>
                r.StoredInOwnChest &&
                string.Equals(r.Category, cat, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(r.QualifiedItemId, t.QualifiedItemId, StringComparison.OrdinalIgnoreCase) &&
                r.UpgradeLevel == t.UpgradeLevel);
        }
    }

    /// <summary>Check whether a tool in inventory is registered as belonging to this AI.</summary>
    public bool IsMyRecordedTool(Tool t)
    {
        string cat = ClassifyToolCategory(t);
        lock (_lock)
        {
            var prof = GetCurrentProfileLocked();
            return prof.OwnedTools.Any(r =>
                string.Equals(r.Category, cat, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(r.QualifiedItemId, t.QualifiedItemId, StringComparison.OrdinalIgnoreCase) &&
                r.UpgradeLevel == t.UpgradeLevel);
        }
    }

    public List<OwnedToolRecord> GetOwnedToolsSnapshot()
    {
        lock (_lock)
        {
            return GetCurrentProfileLocked().OwnedTools
                .Select(r => new OwnedToolRecord
                {
                    Category = r.Category,
                    QualifiedItemId = r.QualifiedItemId,
                    Name = r.Name,
                    DisplayName = r.DisplayName,
                    UpgradeLevel = r.UpgradeLevel,
                    StoredInOwnChest = r.StoredInOwnChest,
                    LastSeenUtc = r.LastSeenUtc
                })
                .ToList();
        }
    }

    public string FormatSummaryText()
    {
        lock (_lock)
        {
            var prof = GetCurrentProfileLocked();
            string cropTxt = prof.CropChest != null
                ? $"{LocationGraph.FormatDisplayName(prof.CropChest.LocationName)}({prof.CropChest.TileX},{prof.CropChest.TileY})"
                : "未绑定(自动找)";
            string toolChestTxt = prof.PersonalToolChest != null
                ? $"{LocationGraph.FormatDisplayName(prof.PersonalToolChest.LocationName)}({prof.PersonalToolChest.TileX},{prof.PersonalToolChest.TileY})"
                : "未绑定(默认小屋内箱子)";

            var toolsTxt = prof.OwnedTools.Count > 0
                ? string.Join("、", prof.OwnedTools.Select(t =>
                    $"{(string.IsNullOrWhiteSpace(t.DisplayName) ? t.Name : t.DisplayName)}(Lv{t.UpgradeLevel},{(t.StoredInOwnChest ? "箱内" : "身上")})"))
                : "暂无记录";

            return $"作物箱:{cropTxt} | 个人工具箱:{toolChestTxt} | 我的工具:[{toolsTxt}]";
        }
    }

    /// <summary>Verify that a stored ChestRef still points to a live player chest.</summary>
    public static Chest? ResolveLiveChest(ChestRef? chestRef)
    {
        if (chestRef == null || string.IsNullOrWhiteSpace(chestRef.LocationName))
            return null;

        GameLocation? loc = Game1.getLocationFromName(chestRef.LocationName);
        if (loc == null)
            return null;

        if (loc.objects.TryGetValue(new Vector2(chestRef.TileX, chestRef.TileY), out SObject? obj) &&
            obj is Chest c && c.playerChest.Value)
        {
            return c;
        }

        return null;
    }

    /// <summary>Find the nearest player chest within 2 tiles of a player (used by @ai 设作物箱 / @ai 设工具箱).</summary>
    public static (string LocationName, Point Tile)? FindChestNearPlayer(Farmer? player)
    {
        if (player?.currentLocation == null)
            return null;

        GameLocation loc = player.currentLocation;
        Point pTile = player.TilePoint;

        // First check exact tile player is facing
        Point facingTile = pTile + player.FacingDirection switch
        {
            0 => new Point(0, -1),
            1 => new Point(1, 0),
            2 => new Point(0, 1),
            3 => new Point(-1, 0),
            _ => Point.Zero
        };

        if (loc.objects.TryGetValue(new Vector2(facingTile.X, facingTile.Y), out SObject? faceObj) &&
            faceObj is Chest fc && fc.playerChest.Value)
        {
            return (loc.NameOrUniqueName, facingTile);
        }

        // Otherwise pick nearest player chest within Manhattan distance 3
        Point? best = null;
        int bestDist = 4;
        foreach (var kv in loc.objects.Pairs)
        {
            if (kv.Value is not Chest c || !c.playerChest.Value)
                continue;
            Point t = kv.Key.ToPoint();
            int dist = Math.Abs(t.X - pTile.X) + Math.Abs(t.Y - pTile.Y);
            if (dist < bestDist)
            {
                bestDist = dist;
                best = t;
            }
        }

        return best.HasValue ? (loc.NameOrUniqueName, best.Value) : null;
    }

    public static string ClassifyToolCategory(Tool t) => t switch
    {
        Pickaxe => "pickaxe",
        Axe => "axe",
        Hoe => "hoe",
        WateringCan => "wateringcan",
        FishingRod => "fishingrod",
        MeleeWeapon w when w.isScythe() => "scythe",
        MeleeWeapon => "weapon",
        _ => t.GetType().Name.ToLowerInvariant()
    };

    public static string NormalizeCategory(string raw)
    {
        string s = (raw ?? string.Empty).Trim().ToLowerInvariant();
        if (s.Contains("fish") || s.Contains("rod") || s.Contains("鱼竿") || s.Contains("钓竿")) return "fishingrod";
        if (s.Contains("pick") || s.Contains("镐")) return "pickaxe";
        if (s.Contains("axe") || s.Contains("斧")) return "axe";
        if (s.Contains("water") || s.Contains("壶")) return "wateringcan";
        if (s.Contains("hoe") || s.Contains("锄")) return "hoe";
        if (s.Contains("scythe") || s.Contains("镰")) return "scythe";
        if (s.Contains("sword") || s.Contains("weapon") || s.Contains("剑") || s.Contains("武器")) return "weapon";
        return s;
    }

    private static bool UpsertOwnedToolLocked(WorkerProfileMemory prof, Tool t, bool storedInChest)
    {
        string cat = ClassifyToolCategory(t);
        string qid = t.QualifiedItemId ?? t.Name;
        string display = string.IsNullOrWhiteSpace(t.DisplayName) ? t.Name : t.DisplayName;

        // Replace existing record of the same tool category only if stronger/equal or changing chest state,
        // so carrying both a Galaxy Sword and Rusty Sword always remembers the strongest tool as primary!
        var existing = prof.OwnedTools.FirstOrDefault(r =>
            string.Equals(r.Category, cat, StringComparison.OrdinalIgnoreCase));

        if (existing != null)
        {
            bool changed =
                existing.QualifiedItemId != qid ||
                existing.UpgradeLevel != t.UpgradeLevel ||
                existing.StoredInOwnChest != storedInChest ||
                existing.DisplayName != display;

            existing.QualifiedItemId = qid;
            existing.Name = t.Name;
            existing.DisplayName = display;
            existing.UpgradeLevel = t.UpgradeLevel;
            existing.StoredInOwnChest = storedInChest;
            existing.LastSeenUtc = DateTime.UtcNow;
            return changed;
        }

        prof.OwnedTools.Add(new OwnedToolRecord
        {
            Category = cat,
            QualifiedItemId = qid,
            Name = t.Name,
            DisplayName = display,
            UpgradeLevel = t.UpgradeLevel,
            StoredInOwnChest = storedInChest,
            LastSeenUtc = DateTime.UtcNow
        });
        return true;
    }

    // ==================== REAL-TIME INVENTORY & BEST-TOOLS TRACKING ====================

    public void SyncLiveInventorySnapshot(bool persistToDisk = false)
    {
        if (Game1.player == null)
            return;

        var live = InventoryHelper.CaptureLiveInventorySnapshot();
        var bestTools = InventoryHelper.BuildBestToolsSummary();

        lock (_lock)
        {
            var prof = GetCurrentProfileLocked();
            prof.LiveInventory = live;
            prof.BestTools = bestTools;

            // Keep strongest tool of each category synced into OwnedTools
            var bestByCat = new Dictionary<string, Tool>(StringComparer.OrdinalIgnoreCase);
            foreach (Item? item in Game1.player.Items)
            {
                if (item is not Tool t)
                    continue;
                string cat = ClassifyToolCategory(t);
                if (!bestByCat.TryGetValue(cat, out Tool? curBest) ||
                    InventoryHelper.ScoreToolPower(t) > InventoryHelper.ScoreToolPower(curBest))
                {
                    bestByCat[cat] = t;
                }
            }

            foreach (Tool bestTool in bestByCat.Values)
                UpsertOwnedToolLocked(prof, bestTool, storedInChest: false);

            if (persistToDisk)
                SaveAllLocked();
        }
    }

    public List<LiveInventoryItemRecord> GetLiveInventorySnapshot()
    {
        lock (_lock)
            return GetCurrentProfileLocked().LiveInventory.ToList();
    }

    public Dictionary<string, string> GetBestToolsSnapshot()
    {
        lock (_lock)
            return new Dictionary<string, string>(GetCurrentProfileLocked().BestTools, StringComparer.OrdinalIgnoreCase);
    }

    public string FormatLiveInventorySummary()
    {
        SyncLiveInventorySnapshot(persistToDisk: false);
        var best = GetBestToolsSnapshot();
        var items = GetLiveInventorySnapshot();

        string toolsTxt = best.Count > 0
            ? string.Join(" / ", best.Select(kv => $"{kv.Key}:{kv.Value}"))
            : "无工具";

        var nonTools = items
            .Where(i => i.Kind is not "tool" and not "weapon")
            .GroupBy(i => i.DisplayName)
            .Select(g => $"{g.Key}x{g.Sum(x => x.Stack)}")
            .Take(10)
            .ToList();

        string bagTxt = nonTools.Count > 0 ? string.Join("、", nonTools) : "空";
        int free = Game1.player?.freeSpotsInInventory() ?? 0;
        return $"最强装备[{toolsTxt}] | 背包空位:{free} | 物品:{bagTxt}";
    }

    // ==================== CUSTOM DYNAMIC DIET WHITELIST ====================

    public List<string> GetCustomAllowedFoods()
    {
        lock (_lock)
            return GetCurrentProfileLocked().CustomAllowedFoods.ToList();
    }

    public bool AddCustomAllowedFood(string foodNameOrId)
    {
        string clean = (foodNameOrId ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(clean))
            return false;

        lock (_lock)
        {
            var list = GetCurrentProfileLocked().CustomAllowedFoods;
            if (list.Any(x => string.Equals(x, clean, StringComparison.OrdinalIgnoreCase)))
                return false;
            list.Add(clean);
            SaveAllLocked();
            return true;
        }
    }

    public bool RemoveCustomAllowedFood(string foodNameOrId)
    {
        string clean = (foodNameOrId ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(clean))
            return false;

        lock (_lock)
        {
            var list = GetCurrentProfileLocked().CustomAllowedFoods;
            int removed = list.RemoveAll(x =>
                string.Equals(x, clean, StringComparison.OrdinalIgnoreCase) ||
                x.Contains(clean, StringComparison.OrdinalIgnoreCase));
            if (removed > 0)
            {
                SaveAllLocked();
                return true;
            }
            return false;
        }
    }

    public void ClearCustomAllowedFoods()
    {
        lock (_lock)
        {
            var list = GetCurrentProfileLocked().CustomAllowedFoods;
            if (list.Count > 0)
            {
                list.Clear();
                SaveAllLocked();
            }
        }
    }

    public string FormatDietSummary()
    {
        var custom = GetCustomAllowedFoods();
        string baseDiet = "海草、Joja可乐";
        return custom.Count > 0
            ? $"自动饮食清单：{baseDiet} + 自定义[{string.Join("、", custom)}]（游戏里直接发 a 吃/喝 <食物名> 可吃任意指定食物）"
            : $"自动饮食清单：{baseDiet}（默认绝不乱吃鱼；发 a 吃/喝 <食物名> 可立刻吃任意指定食物，发 a 允许吃 <食物名> 可加入自动口粮）";
    }

    // ==================== PERSONAL PROGRESSION GOALS (AUTONOMOUS PLAYER FEEL) ====================

    public List<string> BuildLivePersonalGoals()
    {
        var goals = new List<string>();
        Farmer? p = Game1.player;
        if (p == null)
            return goals;

        // 1. Finished tool waiting at Clint's
        if (p.toolBeingUpgraded.Value != null && p.daysLeftForToolUpgrade.Value <= 0)
            goals.Add($"去铁匠铺免费领回升级完工的【{p.toolBeingUpgraded.Value.DisplayName}】");

        // 2. Community Center bundle items already ready in chests/bag
        if (Skills.DeliverBundlesSkill.HasDeliverableBundleItems(this))
            goals.Add("把背包/箱子已有材料送去社区中心交收集包");

        // 3. Geodes to crack / un-donated artifacts / museum rewards
        if (Skills.GeodeAndMuseumSkill.HasWorkToDoNow(this))
            goals.Add("去铁匠铺敲晶球并去博物馆捐献新文物领奖");

        // 4. Today's birthday villager with gift ready
        if (Skills.SocializeSkill.HasBirthdayGiftOpportunity(this, out string bdayName))
            goals.Add($"给今天过生日的【{bdayName}】送上生日礼物");

        // 5. Mine progression milestone (next 20-floor stop up to 120)
        int depth = Skills.MineSkill.GetUnlockedMineDepth();
        if (depth < 120)
        {
            int nextGoalFloor = Math.Min(120, ((depth / 20) + 1) * 20);
            goals.Add($"推进矿洞至第 {nextGoalFloor} 层（当前已解锁 {depth} 层）");
        }

        // 6. Tool upgrade ambition when carrying base/copper tools
        int pickSlot = InventoryHelper.FindBestPickaxeSlot();
        if (pickSlot >= 0 && p.Items[pickSlot] is Pickaxe pick && pick.UpgradeLevel < 2 && p.toolBeingUpgraded.Value == null)
            goals.Add($"攒矿并升级镐子到 {(pick.UpgradeLevel == 0 ? "铜" : "铁")}级");

        // 7. Evening socializing
        if (Game1.timeOfDay >= 1800 && Game1.timeOfDay < 2130)
            goals.Add("晚上去星之果实餐吧逛逛和村民聊天刷好感");

        return goals;
    }

    public string FormatPersonalGoalsSummary()
    {
        var goals = BuildLivePersonalGoals();
        return goals.Count > 0
            ? $"我当前的小目标：{string.Join(" | ", goals.Select((g, i) => $"({i + 1}){g}"))}"
            : "当前前期大目标都推进得很顺利，准备继续酿酒/钓鱼/下矿攒资源！";
    }

    private Dictionary<string, WorkerProfileMemory> LoadAll()
    {
        try
        {
            if (File.Exists(_filePath))
            {
                var loaded = JsonConvert.DeserializeObject<Dictionary<string, WorkerProfileMemory>>(File.ReadAllText(_filePath));
                if (loaded != null)
                    return new Dictionary<string, WorkerProfileMemory>(loaded, StringComparer.OrdinalIgnoreCase);
            }
        }
        catch (Exception ex)
        {
            _monitor.Log($"[WorkerMemory] Failed to load {_filePath}: {ex.Message}", LogLevel.Warn);
        }

        return new Dictionary<string, WorkerProfileMemory>(StringComparer.OrdinalIgnoreCase);
    }

    private void SaveAllLocked()
    {
        try
        {
            File.WriteAllText(_filePath, JsonConvert.SerializeObject(_allProfiles, Formatting.Indented));
        }
        catch (Exception ex)
        {
            _monitor.Log($"[WorkerMemory] Failed to save {_filePath}: {ex.Message}", LogLevel.Warn);
        }
    }
}
