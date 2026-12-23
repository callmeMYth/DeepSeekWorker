using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using StardewModdingAPI;
using StardewValley;
using StardewValley.Locations;
using StardewValley.Menus;

namespace DeepSeekWorker.Core;

public sealed class StructuredLogEntry
{
    public string Ts { get; set; } = string.Empty;
    public string GameDate { get; set; } = string.Empty;
    public int GameTime { get; set; }
    public string Category { get; set; } = string.Empty; // Task, Nav, Combat, Brain, Recovery, Menu, Bug
    public string Event { get; set; } = string.Empty;
    public string Loc { get; set; } = string.Empty;
    public string Pos { get; set; } = string.Empty;
    public string Task { get; set; } = string.Empty;
    public string Detail { get; set; } = string.Empty;
}

/// <summary>
/// Structured daily JSONL behavior logger + one-click / auto-triggered sanitized Bug Report exporter.
/// Stored under `{ModDir}/logs/` (never touches Stardew Saves and strictly redacts any API keys/tokens).
/// </summary>
public sealed class SessionLogger
{
    private const int MaxRingBufferEntries = 90;
    private const int MaxLogRetentionDays = 7;
    private const int MaxBugReportFiles = 20;
    private const double AutoBugReportCooldownSeconds = 180.0;

    // Redact common bearer/API key patterns so secrets NEVER leak into logs or bug reports
    private static readonly Regex SecretPattern = new(
        @"(sk-[A-Za-z0-9_\-]{12,}|Bearer\s+[A-Za-z0-9_\-\.]{12,}|""ApiKey""\s*:\s*""[^""]*""|""FallbackApiKey""\s*:\s*""[^""]*"")",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly object _lock = new();
    private readonly string _logsDir;
    private readonly IMonitor _monitor;
    private readonly Queue<StructuredLogEntry> _recentRing = new();
    private readonly Dictionary<string, DateTime> _autoReportCooldowns = new(StringComparer.OrdinalIgnoreCase);

    // Lightweight daily stats for concise evening summary
    public int TasksCompletedToday { get; private set; }
    public int TasksFailedToday { get; private set; }
    public int StuckEventsToday { get; private set; }
    public int AutoRecoveriesToday { get; private set; }
    public string? LastFailureSummary { get; private set; }

    public string LogsDirectory => _logsDir;

    public SessionLogger(string modDirectoryPath, IMonitor monitor)
    {
        _monitor = monitor;
        _logsDir = Path.Combine(modDirectoryPath, "logs");
        try
        {
            Directory.CreateDirectory(_logsDir);
            CleanupOldLogsLocked();
        }
        catch (Exception ex)
        {
            _monitor.Log($"[SessionLogger] Failed to prepare logs directory: {ex.Message}", LogLevel.Warn);
        }
    }

    public void ResetDailyCounters()
    {
        lock (_lock)
        {
            TasksCompletedToday = 0;
            TasksFailedToday = 0;
            StuckEventsToday = 0;
            AutoRecoveriesToday = 0;
            LastFailureSummary = null;
        }
    }

    public void Log(string category, string eventName, string detail, string? taskSummary = null)
    {
        string safeDetail = Sanitize(detail);
        string safeTask = Sanitize(taskSummary ?? string.Empty);

        var entry = new StructuredLogEntry
        {
            Ts = DateTime.Now.ToString("HH:mm:ss.fff"),
            GameDate = Game1.player != null
                ? $"Y{Game1.year}-{Game1.currentSeason}-D{Game1.dayOfMonth}"
                : "Menu",
            GameTime = Game1.timeOfDay,
            Category = category,
            Event = eventName,
            Loc = Game1.currentLocation?.NameOrUniqueName ?? "None",
            Pos = Game1.player != null ? $"{Game1.player.TilePoint.X},{Game1.player.TilePoint.Y}" : "0,0",
            Task = safeTask,
            Detail = safeDetail
        };

        lock (_lock)
        {
            _recentRing.Enqueue(entry);
            while (_recentRing.Count > MaxRingBufferEntries)
                _recentRing.Dequeue();

            if (category == "Task" && eventName == "Completed")
                TasksCompletedToday++;
            else if (category == "Task" && eventName == "Failed")
            {
                TasksFailedToday++;
                LastFailureSummary = $"{safeTask}: {safeDetail}";
            }
            else if (category == "Nav" && eventName == "Stuck")
                StuckEventsToday++;
            else if (category == "Recovery" && eventName == "Triggered")
                AutoRecoveriesToday++;

            try
            {
                string fileName = $"session_{DateTime.Now:yyyy-MM-dd}.jsonl";
                string path = Path.Combine(_logsDir, fileName);
                string line = JsonConvert.SerializeObject(entry, Formatting.None);
                File.AppendAllText(path, line + Environment.NewLine, Encoding.UTF8);
            }
            catch
            {
                // Never disrupt gameplay if disk write fails momentarily
            }
        }
    }

    /// <summary>
    /// Automatically exports a bug report on severe failures/stalls with per-signature cooldown so it never spams disk.
    /// Returns the report path if exported, or null if throttled.
    /// </summary>
    public string? TryExportAutoBugReport(string signatureKey, string reason, BotContext? ctx)
    {
        DateTime now = DateTime.UtcNow;
        lock (_lock)
        {
            if (_autoReportCooldowns.TryGetValue(signatureKey, out DateTime last) &&
                (now - last).TotalSeconds < AutoBugReportCooldownSeconds)
            {
                return null;
            }
            _autoReportCooldowns[signatureKey] = now;
        }

        return ExportBugReport($"[自动捕获] {reason}", ctx);
    }

    /// <summary>
    /// Exports a clean, sanitized Markdown bug report ready to share with the developer/AI for exact root-cause fixes.
    /// </summary>
    public string? ExportBugReport(string userNoteOrReason, BotContext? ctx)
    {
        try
        {
            Directory.CreateDirectory(_logsDir);
            string fileName = $"bug_report_{DateTime.Now:yyyyMMdd_HHmmss}.md";
            string fullPath = Path.Combine(_logsDir, fileName);

            var sb = new StringBuilder();
            sb.AppendLine("# DeepSeekWorker 实机 Bug 诊断报告");
            sb.AppendLine();
            sb.AppendLine($"- **生成时间**：{DateTime.Now:yyyy-MM-dd HH:mm:ss}");
            sb.AppendLine($"- **问题描述 / 触发原因**：{Sanitize(userNoteOrReason)}");

            if (Context.IsWorldReady && Game1.player != null)
            {
                Farmer p = Game1.player;
                GameLocation? loc = Game1.currentLocation;
                string role = Context.IsMainPlayer ? "主机/单人" : "联机客机(Farmhand)";
                string focus = Input.VirtualPlayer.IsWindowActive ? "前台窗口" : "后台无焦点";

                sb.AppendLine($"- **游戏日期与时间**：{WorldSnapshot.FormatDateSummary()}");
                sb.AppendLine($"- **实例状态**：{role} | {focus}");
                sb.AppendLine($"- **地图与坐标**：`{loc?.NameOrUniqueName ?? "null"}` ({p.TilePoint.X}, {p.TilePoint.Y}) | 像素 ({(int)p.Position.X}, {(int)p.Position.Y})");
                sb.AppendLine($"- **角色状态**：HP `{p.health}/{p.maxHealth}` | 体力 `{(int)p.Stamina}/{p.MaxStamina}` | 金币 `{p.Money:N0}g` | 空位 `{p.freeSpotsInInventory()}`");
                sb.AppendLine($"- **动作锁状态**：`UsingTool={p.UsingTool}` | `IsActionBusy={ctx?.Player.IsActionBusy}` | `CanMove={p.CanMove}` | `isEating={p.isEating}` | `isInBed={p.isInBed.Value}` | `eventUp={Game1.eventUp}`");
                sb.AppendLine($"- **手持工具**：槽位 `{p.CurrentToolIndex}` -> `{p.CurrentTool?.DisplayName ?? p.ActiveObject?.DisplayName ?? "空手"}` (`{p.CurrentTool?.GetType().Name ?? "none"}`)");

                string menuDesc = Game1.activeClickableMenu != null
                    ? $"{Game1.activeClickableMenu.GetType().FullName}"
                    : "null";
                if (Game1.activeClickableMenu is DialogueBox db)
                    menuDesc += $" (isQuestion={db.isQuestion}, lastQuestionKey='{loc?.lastQuestionKey}')";
                else if (Game1.activeClickableMenu is ItemGrabMenu igm)
                    menuDesc += $" (source={igm.source}, reverseGrab={igm.reverseGrab}, shippingBin={igm.shippingBin}, context={igm.context?.GetType().Name})";

                sb.AppendLine($"- **当前弹窗菜单**：`{menuDesc}`");

                if (loc is MineShaft ms)
                {
                    sb.AppendLine($"- **矿洞楼层信息**：第 `{ms.mineLevel}` 层 | 剩余石头 `{ms.stonesLeftOnThisLevel}` | 感染层 `{ms.mustKillAllMonstersToAdvance()}` | 怪物数 `{ms.characters.Count(c => c is StardewValley.Monsters.Monster)}`");
                }
            }

            if (ctx != null)
            {
                sb.AppendLine();
                sb.AppendLine("## 任务队列与寻路状态");
                sb.AppendLine($"- **当前任务**：{Sanitize(ctx.Tasks.GetStatusDescription())}");
                sb.AppendLine($"- **挂起栈深度**：{ctx.Tasks.SuspendedCount} | **待办数量**：{ctx.Tasks.PendingCount} | **等待复盘**：{ctx.Tasks.IsHoldingForRecovery}");
                sb.AppendLine($"- **寻路器激活**：{ctx.Pathfinder.IsActive}");
                var steps = ctx.Tasks.GetOrderedStepSummaries();
                if (steps.Count > 0)
                    sb.AppendLine($"- **完整队列**：{Sanitize(string.Join(" -> ", steps))}");

                sb.AppendLine($"- **装备与背包**：{Sanitize(ctx.Memory.FormatLiveInventorySummary())}");
            }

            sb.AppendLine();
            sb.AppendLine("## 最近行为时间线（按时间顺序）");
            sb.AppendLine("```text");
            List<StructuredLogEntry> snapshot;
            lock (_lock)
                snapshot = _recentRing.TakeLast(45).ToList();

            if (snapshot.Count == 0)
            {
                sb.AppendLine("(暂无近期行为事件)");
            }
            else
            {
                foreach (var e in snapshot)
                {
                    string taskTag = string.IsNullOrEmpty(e.Task) ? string.Empty : $" [{e.Task}]";
                    sb.AppendLine($"{e.Ts} | {e.GameDate} {e.GameTime:D4} | {e.Category}/{e.Event} | {e.Loc}({e.Pos}){taskTag} | {e.Detail}");
                }
            }
            sb.AppendLine("```");

            // Append recent sanitized DeepSeekWorker WARN/ERROR lines from latest SMAPI log if available
            List<string> smapiWarnings = ReadRecentSmapiModWarnings(20);
            if (smapiWarnings.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("## 最近 SMAPI 告警/报错片段（已自动脱敏）");
                sb.AppendLine("```text");
                foreach (string line in smapiWarnings)
                    sb.AppendLine(line);
                sb.AppendLine("```");
            }

            File.WriteAllText(fullPath, sb.ToString(), Encoding.UTF8);
            lock (_lock)
                CleanupOldLogsLocked();

            _monitor.Log($"[SessionLogger] Exported bug report: {fullPath}", LogLevel.Info);
            return fullPath;
        }
        catch (Exception ex)
        {
            _monitor.Log($"[SessionLogger] Failed to export bug report: {ex.Message}", LogLevel.Warn);
            return null;
        }
    }

    public string FormatEveningSummary()
    {
        int shipEst = Skills.EarnMoneySkill.EstimateCurrentShippingBinValue();
        var parts = new List<string>();
        if (TasksCompletedToday > 0)
            parts.Add($"完成 {TasksCompletedToday} 项任务");
        if (shipEst > 0)
            parts.Add($"出货箱待结约 {shipEst:N0}g");
        if (AutoRecoveriesToday > 0)
            parts.Add($"自主变通 {AutoRecoveriesToday} 次");
        if (TasksFailedToday > 0)
            parts.Add($"遇阻 {TasksFailedToday} 次（已记入今日日志）");

        if (parts.Count == 0)
            return string.Empty;

        return $"今日小结：{string.Join("，", parts)}。早点休息，明天见~";
    }

    public static string Sanitize(string? input)
    {
        if (string.IsNullOrEmpty(input))
            return string.Empty;

        return SecretPattern.Replace(input, "[REDACTED]");
    }

    private static List<string> ReadRecentSmapiModWarnings(int maxLines)
    {
        var result = new List<string>();
        try
        {
            string errDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "StardewValley", "ErrorLogs");
            if (!Directory.Exists(errDir))
                return result;

            var newest = Directory.GetFiles(errDir, "SMAPI-latest*.txt")
                .Select(f => new FileInfo(f))
                .OrderByDescending(fi => fi.LastWriteTimeUtc)
                .FirstOrDefault();

            if (newest == null)
                return result;

            using var fs = new FileStream(newest.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var sr = new StreamReader(fs, Encoding.UTF8);
            var ring = new Queue<string>();

            string? line;
            while ((line = sr.ReadLine()) != null)
            {
                if (!line.Contains("DeepSeekWorker", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!line.Contains("WARN", StringComparison.OrdinalIgnoreCase) &&
                    !line.Contains("ERROR", StringComparison.OrdinalIgnoreCase) &&
                    !line.Contains("ALERT", StringComparison.OrdinalIgnoreCase))
                    continue;

                ring.Enqueue(Sanitize(line));
                while (ring.Count > maxLines)
                    ring.Dequeue();
            }

            result.AddRange(ring);
        }
        catch
        {
            // Ignore read contention on SMAPI log file
        }
        return result;
    }

    private void CleanupOldLogsLocked()
    {
        try
        {
            if (!Directory.Exists(_logsDir))
                return;

            DateTime cutoff = DateTime.Now.AddDays(-MaxLogRetentionDays);
            foreach (string f in Directory.GetFiles(_logsDir, "session_*.jsonl"))
            {
                if (File.GetLastWriteTime(f) < cutoff)
                    File.Delete(f);
            }

            var reports = Directory.GetFiles(_logsDir, "bug_report_*.md")
                .Select(f => new FileInfo(f))
                .OrderByDescending(fi => fi.LastWriteTimeUtc)
                .Skip(MaxBugReportFiles)
                .ToList();

            foreach (var old in reports)
                old.Delete();
        }
        catch { }
    }
}
