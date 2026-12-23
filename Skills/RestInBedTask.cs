using DeepSeekWorker.Core;
using DeepSeekWorker.Movement;
using Microsoft.Xna.Framework;
using StardewModdingAPI;
using StardewValley;
using StardewValley.Locations;
using StardewValley.Menus;
using StardewValley.Objects;

namespace DeepSeekWorker.Skills;

/// <summary>
/// Multiplayer stamina-recovery bed rest task (pushed as an interrupt when stamina runs out with no food):
/// 1. Travels back to this farmhand's own Cabin and walks into bed.
/// 2. Dismisses the overnight sleep prompt ("No") so the character stays natively in bed (`isInBed == true`),
///    triggering Stardew Valley's native multiplayer bed regeneration (+1 stamina & +1 health every 0.5s!).
/// 3. Continuously monitors other online players:
///    - If ANY other player goes to sleep (or curfew 00:00 arrives), immediately confirms overnight sleep
///      via native `startSleep()` and cancels suspended work so the team transitions smoothly to the next day!
///    - Otherwise, once stamina is fully restored (and no other player is sleeping), walks cleanly out of bed
///      and completes so TaskQueue resumes the previously suspended job automatically!
/// </summary>
public sealed class RestInBedTask : IBotTask
{
    private enum Phase
    {
        TravelHome,
        WalkIntoBed,
        RestingOnBed,
        ConfirmingOvernightSleep,
        GetOutOfBed
    }

    private Phase _phase = Phase.TravelHome;
    private TravelToLocationTask? _travel;
    private bool _pathStarted;
    private Point _exitTile;
    private int _dialogueCooldown;
    private int _restTicks;
    private int _emoteTicks;
    private int _getOutTicks;

    public string Name => "RestInBed";
    public string Summary => "回小屋上床休息恢复体力";

    public TaskTickResult Tick(BotContext ctx)
    {
        if (Game1.player == null || Game1.currentLocation == null || Game1.isWarping || Game1.globalFade || Game1.eventUp)
            return TaskTickResult.Running();

        if (_dialogueCooldown > 0)
            _dialogueCooldown--;

        // Already waiting on the multiplayer overnight ReadyCheckDialog ("sleep") -> stay asleep and never get up!
        if (Game1.activeClickableMenu is ReadyCheckDialog)
        {
            ctx.Player.StopMovement();
            ctx.Tasks.ClearSuspendedAndPending(ctx);
            return TaskTickResult.Completed("已上床随大家一起过夜睡觉");
        }

        switch (_phase)
        {
            case Phase.TravelHome:
                return TickTravelHome(ctx);

            case Phase.WalkIntoBed:
                return TickWalkIntoBed(ctx);

            case Phase.RestingOnBed:
                return TickRestingOnBed(ctx);

            case Phase.ConfirmingOvernightSleep:
                return TickConfirmOvernightSleep(ctx);

            case Phase.GetOutOfBed:
                return TickGetOutOfBed(ctx);
        }

        return TaskTickResult.Running();
    }

    public void OnSuspend(BotContext ctx)
    {
        _pathStarted = false;
        _travel?.OnSuspend(ctx);
        ctx.Pathfinder.Clear(ctx.Player);
    }

    /// <summary>
    /// Detects whether any OTHER online farmer is currently sleeping or waiting in the overnight sleep ReadyCheck.
    /// </summary>
    public static bool IsAnyOtherPlayerSleeping()
    {
        if (!Game1.IsMultiplayer || Game1.player == null)
            return false;

        // 1. Native multiplayer sleep ReadyCheck: since our bot has not confirmed sleep yet,
        //    any ready count > 0 means another player is already waiting for everyone to sleep!
        try
        {
            if (Game1.netReady != null && Game1.netReady.GetNumberReady("sleep") > 0)
                return true;
        }
        catch
        {
            // Ignore transient sync exceptions
        }

        long myId = Game1.player.UniqueMultiplayerID;

        // 2. Check FarmerTeam.announcedSleepingFarmers (populated when another player enters sleep)
        try
        {
            if (Game1.player.team?.announcedSleepingFarmers != null)
            {
                foreach (Farmer f in Game1.player.team.announcedSleepingFarmers)
                {
                    if (f != null && f.UniqueMultiplayerID != myId)
                        return true;
                }
            }
        }
        catch
        {
            // Ignore
        }

        // 3. Check online farmers physically in bed inside any house/cabin
        foreach (Farmer other in Game1.getOnlineFarmers())
        {
            if (other == null || other.UniqueMultiplayerID == myId)
                continue;

            if (other.isInBed.Value)
                return true;
        }

        return false;
    }

    private TaskTickResult TickTravelHome(BotContext ctx)
    {
        string homeName = LocationGraph.GetPlayerHomeLocationName();
        if (!string.Equals(Game1.currentLocation.NameOrUniqueName, homeName, StringComparison.OrdinalIgnoreCase))
        {
            _travel ??= new TravelToLocationTask(homeName);
            TaskTickResult nav = _travel.Tick(ctx);
            if (nav.State == TaskTickState.Failed)
                return TaskTickResult.Failed($"回小屋休息失败: {nav.Message}");
            return TaskTickResult.Running();
        }

        _travel = null;
        _pathStarted = false;
        _phase = Phase.WalkIntoBed;
        return TaskTickResult.Running();
    }

    private TaskTickResult TickWalkIntoBed(BotContext ctx)
    {
        if (Game1.currentLocation is not FarmHouse home)
        {
            _phase = Phase.TravelHome;
            return TaskTickResult.Running();
        }

        // If stepping onto the bed popped the "Go to sleep for the night?" dialog:
        if (Game1.activeClickableMenu is DialogueBox db && db.isQuestion)
        {
            if (_dialogueCooldown == 0)
            {
                bool shouldSleepForNight = ShouldStayAsleepForNight(ctx);
                if (shouldSleepForNight)
                {
                    if (TravelToLocationTask.TryClickFirstDialogueOption(db))
                    {
                        _dialogueCooldown = 30;
                        _phase = Phase.ConfirmingOvernightSleep;
                    }
                }
                else
                {
                    // Click "No" (last option) so we stay natively lying in bed recovering stamina!
                    if (TryClickLastDialogueOption(db))
                    {
                        _dialogueCooldown = 30;
                        if (Game1.player.isInBed.Value)
                        {
                            EnterRestingPhase(ctx);
                        }
                    }
                }
            }
            return TaskTickResult.Running();
        }

        if (Game1.player.isInBed.Value)
        {
            if (ShouldStayAsleepForNight(ctx))
            {
                TransitionToOvernightSleep(ctx, "检测到其他玩家也在睡觉或已到休息时间，直接睡觉过夜不起来啦");
                return TaskTickResult.Running();
            }

            EnterRestingPhase(ctx);
            return TaskTickResult.Running();
        }

        Point bedSpot = GetBedSpot(home);
        if (bedSpot == Point.Zero)
            return TaskTickResult.Failed("小屋里未找到床铺，无法休息恢复体力");

        if (!_pathStarted)
        {
            _pathStarted = true;
            if (!ctx.Pathfinder.StartPath(home, bedSpot, adjacentOnly: false, allowGoalTileBlocked: true))
                return TaskTickResult.Failed("无法寻路到床铺位置");
        }

        PathFollowStatus status = ctx.Pathfinder.TickFollow(ctx.Player);
        if (status == PathFollowStatus.StuckOrUnreachable)
        {
            _pathStarted = false;
            return TaskTickResult.Failed("前往床铺休息被阻挡");
        }

        if (status == PathFollowStatus.Arrived)
        {
            Point cur = Game1.player.TilePoint;
            if (cur != bedSpot)
            {
                ctx.Player.SetMovement(bedSpot.Y < cur.Y, bedSpot.Y > cur.Y, bedSpot.X < cur.X, bedSpot.X > cur.X);
            }
            else
            {
                ctx.Player.StopMovement();
            }
        }

        return TaskTickResult.Running();
    }

    private void EnterRestingPhase(BotContext ctx)
    {
        ctx.Pathfinder.Clear(ctx.Player);
        ctx.Player.StopMovement();
        _restTicks = 0;
        _emoteTicks = 0;
        _phase = Phase.RestingOnBed;
        ctx.Player.TrySendEmote("sleep", minCooldownSeconds: 2.0);
        ctx.Monitor.Log($"[RestInBed] Lying in bed to recover stamina ({(int)Game1.player.Stamina}/{Game1.player.MaxStamina}).", LogLevel.Info);
    }

    private TaskTickResult TickRestingOnBed(BotContext ctx)
    {
        ctx.Player.StopMovement();
        _restTicks++;
        _emoteTicks++;

        // Handle any sleep prompt that might appear while in bed
        if (Game1.activeClickableMenu is DialogueBox db && db.isQuestion && _dialogueCooldown == 0)
        {
            if (ShouldStayAsleepForNight(ctx))
            {
                if (TravelToLocationTask.TryClickFirstDialogueOption(db))
                {
                    _dialogueCooldown = 30;
                    _phase = Phase.ConfirmingOvernightSleep;
                }
            }
            else if (TryClickLastDialogueOption(db))
            {
                _dialogueCooldown = 30;
            }
            return TaskTickResult.Running();
        }

        // Priority 1: If ANY other player is sleeping OR curfew (00:00) arrived OR singleplayer (no bed regen) -> stay asleep for the night!
        if (ShouldStayAsleepForNight(ctx))
        {
            string msg = IsAnyOtherPlayerSleeping()
                ? "看到其他玩家也在睡觉，我就不起来了，一起睡过夜~"
                : "已经到睡觉时间，我直接睡到明天啦~";
            TransitionToOvernightSleep(ctx, msg);
            return TaskTickResult.Running();
        }

        // If somehow pushed off bed before full recovery, step back onto bed
        if (!Game1.player.isInBed.Value)
        {
            _pathStarted = false;
            _phase = Phase.WalkIntoBed;
            return TaskTickResult.Running();
        }

        // Occasional cute sleep bubble while resting
        if (_emoteTicks >= 360) // ~6s
        {
            _emoteTicks = 0;
            ctx.Player.TrySendEmote("sleep", minCooldownSeconds: 5.0);
        }

        // Priority 2: Stamina fully restored (and healthy) while NO other player is sleeping -> get out of bed & resume work!
        bool staminaFull = Game1.player.Stamina >= Game1.player.MaxStamina - 2f;
        bool healthGood = Game1.player.maxHealth <= 0 || Game1.player.health >= Game1.player.maxHealth * 0.85f;
        if (staminaFull && healthGood && _restTicks >= 30 && !IsAnyOtherPlayerSleeping())
        {
            if (Game1.currentLocation is FarmHouse home)
            {
                _exitTile = FindBedExitTile(home, Game1.player.TilePoint);
                _pathStarted = false;
                _getOutTicks = 0;
                _phase = Phase.GetOutOfBed;
                ctx.Monitor.Log("[RestInBed] Stamina full and no other players sleeping -> getting out of bed to resume work!", LogLevel.Info);
            }
            else
            {
                return TaskTickResult.Completed("体力已经恢复满啦，继续干活！");
            }
        }

        return TaskTickResult.Running();
    }

    private void TransitionToOvernightSleep(BotContext ctx, string notice)
    {
        ctx.Player.StopMovement();
        ctx.Player.TrySendEmote("sleep", minCooldownSeconds: 1.5);
        ctx.Notify(notice, false);
        _phase = Phase.ConfirmingOvernightSleep;

        // Trigger Stardew's native public sleep handler directly (exact same path as clicking "Yes" on the bed prompt!)
        if (Game1.activeClickableMenu == null && Game1.currentLocation != null)
        {
            try
            {
                Game1.currentLocation.answerDialogueAction("Sleep_Yes", Array.Empty<string>());
            }
            catch (Exception ex)
            {
                ctx.Monitor.Log($"[RestInBed] answerDialogueAction(Sleep_Yes) threw: {ex.Message}", LogLevel.Warn);
            }
        }
    }

    private TaskTickResult TickConfirmOvernightSleep(BotContext ctx)
    {
        ctx.Player.StopMovement();

        if (Game1.activeClickableMenu is DialogueBox db && db.isQuestion && _dialogueCooldown == 0)
        {
            TravelToLocationTask.TryClickFirstDialogueOption(db);
            _dialogueCooldown = 30;
            return TaskTickResult.Running();
        }

        // Clear all suspended/pending work so we NEVER wake up or interrupt overnight sleep!
        ctx.Tasks.ClearSuspendedAndPending(ctx);
        return TaskTickResult.Completed("已入睡等待明天");
    }

    private TaskTickResult TickGetOutOfBed(BotContext ctx)
    {
        // Even while stepping off bed, if another player suddenly jumps into bed -> get back to sleep!
        if (ShouldStayAsleepForNight(ctx))
        {
            _pathStarted = false;
            _phase = Phase.WalkIntoBed;
            return TaskTickResult.Running();
        }

        if (Game1.activeClickableMenu is DialogueBox db && db.isQuestion && _dialogueCooldown == 0)
        {
            TryClickLastDialogueOption(db);
            _dialogueCooldown = 25;
            return TaskTickResult.Running();
        }

        if (!Game1.player.isInBed.Value)
        {
            ctx.Pathfinder.Clear(ctx.Player);
            ctx.Player.StopMovement();
            ctx.Player.TrySendEmote("happy", minCooldownSeconds: 1.0);
            return TaskTickResult.Completed("在床上休息回满体力啦，现在下床继续干活！");
        }

        _getOutTicks++;
        if (_getOutTicks > 240)
        {
            ctx.Pathfinder.Clear(ctx.Player);
            ctx.Player.StopMovement();
            return TaskTickResult.Completed("体力已满，尝试继续任务");
        }

        if (Game1.currentLocation is FarmHouse home)
        {
            if (!_pathStarted)
            {
                _pathStarted = true;
                if (!ctx.Pathfinder.StartPath(home, _exitTile, adjacentOnly: false))
                {
                    // Fallback: push directly left or down off the bed
                    Point cur = Game1.player.TilePoint;
                    ctx.Player.SetMovement(false, _exitTile.Y > cur.Y, _exitTile.X < cur.X, _exitTile.X > cur.X);
                    return TaskTickResult.Running();
                }
            }

            PathFollowStatus move = ctx.Pathfinder.TickFollow(ctx.Player);
            if (move == PathFollowStatus.Arrived || move == PathFollowStatus.StuckOrUnreachable)
            {
                Point cur = Game1.player.TilePoint;
                ctx.Player.SetMovement(_exitTile.Y < cur.Y, _exitTile.Y > cur.Y, _exitTile.X < cur.X, _exitTile.X > cur.X);
            }
        }

        return TaskTickResult.Running();
    }

    private static bool ShouldStayAsleepForNight(BotContext ctx)
    {
        if (IsAnyOtherPlayerSleeping())
            return true;

        if (Game1.timeOfDay >= ctx.Config.CurfewTime)
            return true;

        // Singleplayer mode has no in-bed stamina regen -> sleep overnight instead of waiting forever
        if (!Game1.IsMultiplayer)
            return true;

        return false;
    }

    private static Point GetBedSpot(FarmHouse home)
    {
        Point bedSpot = home.GetPlayerBedSpot();
        if (bedSpot == Point.Zero)
        {
            BedFurniture? bed = home.GetPlayerBed();
            if (bed != null)
                bedSpot = bed.GetBedSpot();
        }
        return bedSpot;
    }

    private static Point FindBedExitTile(FarmHouse home, Point bedTile)
    {
        var (w, h) = TilePathfinder.GetMapSize(home);
        Point best = new(Math.Max(1, bedTile.X - 2), bedTile.Y);
        int bestDist = int.MaxValue;

        for (int r = 1; r <= 5; r++)
        {
            for (int dx = -r; dx <= r; dx++)
            {
                for (int dy = -r; dy <= r; dy++)
                {
                    Point p = new(bedTile.X + dx, bedTile.Y + dy);
                    if (p.X < 1 || p.Y < 1 || p.X >= w - 1 || p.Y >= h - 1)
                        continue;

                    if (home.doesTileHaveProperty(p.X, p.Y, "Bed", "Back") != null)
                        continue;

                    if (!TilePathfinder.IsTileWalkable(home, p, null))
                        continue;

                    int d = Math.Abs(dx) + Math.Abs(dy);
                    if (d < bestDist)
                    {
                        bestDist = d;
                        best = p;
                    }
                }
            }

            if (bestDist < int.MaxValue)
                break;
        }

        return best;
    }

    private static bool TryClickLastDialogueOption(DialogueBox db)
    {
        return DialogueHelper.TrySelectLastOption(db);
    }
}
