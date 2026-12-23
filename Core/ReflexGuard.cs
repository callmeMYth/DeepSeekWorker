using DeepSeekWorker.Movement;
using DeepSeekWorker.Skills;
using Microsoft.Xna.Framework;
using StardewModdingAPI;
using StardewValley;
using StardewValley.Locations;
using StardewValley.Menus;
using StardewValley.Monsters;
using StardewValley.Projectiles;
using StardewValley.Tools;
using SObject = StardewValley.Object;

namespace DeepSeekWorker.Core;

/// <summary>
/// Zero-token local reflex layer running every tick before normal task execution:
/// 1. Curfew enforcement (default 00:00 / 2400) -> cancel work and return to farmhand's own cabin to sleep.
/// 2. Low health -> eat best food; if critically low or no food left, immediately retreat home to SLEEP!
/// 3. Low / exhausted stamina -> eat food; if exhausted with no food in multiplayer, push RestInBedTask
///    (lies in bed recovering stamina natively; sleeps overnight if anyone else sleeps, else gets up and resumes work!).
/// 4. Kiting ("Walk-A") monster combat -> strikes at optimal weapon reach (~2.15 tiles), immediately steps back
///    along the safest obstacle-free vector to maintain distance and drastically reduce damage/deaths!
/// 5. Friendly multiplayer Emote greeting + passive popup/cutscene cleanup.
/// </summary>
public sealed class ReflexGuard
{
    private const float MonsterScanRadiusTiles = 6.8f;
    private const float EmergencyRetreatStrikeTiles = 1.75f;
    private const float PointBlankEmergencyKnockbackTiles = 1.50f;

    private const float GreetingRadiusTiles = 4.5f;
    private const double GreetingCooldownSeconds = 45.0;
    private const int EatCooldownTicks = 36;
    private const int AttackCooldownTicks = 17;

    private static readonly string[] GreetingEmotes = { "hi", "heart", "happy", "blush", "laugh" };

    // 8 movement directions (cardinal + diagonal) for smooth wall-avoiding kiting
    private static readonly Vector2[] KiteDirs =
    {
        new(0, -1),
        new(1, -1),
        new(1, 0),
        new(1, 1),
        new(0, 1),
        new(-1, 1),
        new(-1, 0),
        new(-1, -1)
    };

    private readonly Dictionary<long, DateTime> _lastGreetedPlayerUtc = new();
    private readonly Dictionary<Monster, string> _trackedLiveMonsters = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<Monster, DateTime> _temporarilyIgnoredMonsters = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<Monster, (bool Reachable, DateTime ExpiresUtc)> _reachabilityCache = new(ReferenceEqualityComparer.Instance);
    private string? _lastMonsterTrackMapName;
    private int _monsterTrackTickCounter;
    private string? _lastGreetingMapName;
    private int _greetingEmoteIndex;

    private int _eatCooldown;
    private int _attackCooldown;
    private int _kiteRetreatTicks;
    private int _lastKiteDirIndex = -1;
    private int _curfewDayTriggered = -1;
    private int _curfewRetryCooldown;
    private int _emergencyNoticeCooldown;
    private int _eventTicks;
    private int _dialogueClickCooldown;
    private int _unclaimedQuestionTicks;
    private int _strayFishShowcaseTicks;
    private bool _combatEngaged;
    private bool _combatBreakingObstacle;
    private Monster? _lockedCombatTarget;
    private int _savedSlotBeforeCombat = -1;
    private Monster? _combatStaleTarget;
    private int _combatLastTargetHp = -1;
    private int _combatStaleTicks;
    private int _combatBreakCooldown;
    private bool _combatPursuitPathActive;
    private int _combatRepathTicks;
    private Monster? _lastSwungTarget;
    private int _lastSwungTargetHp = -1;
    private bool _awaitingSwingOutcome;
    private int _consecutiveMissSwings;

    public bool IsOverriding => _combatEngaged || _combatBreakingObstacle || (Game1.player?.isEating ?? false);

    public void Reset()
    {
        _eatCooldown = 0;
        _attackCooldown = 0;
        _kiteRetreatTicks = 0;
        _lastKiteDirIndex = -1;
        _curfewDayTriggered = -1;
        _curfewRetryCooldown = 0;
        _emergencyNoticeCooldown = 0;
        _strayFishShowcaseTicks = 0;
        _combatEngaged = false;
        _combatBreakingObstacle = false;
        _lockedCombatTarget = null;
        _savedSlotBeforeCombat = -1;
        _lastGreetedPlayerUtc.Clear();
        _lastGreetingMapName = null;
        _trackedLiveMonsters.Clear();
        _temporarilyIgnoredMonsters.Clear();
        _reachabilityCache.Clear();
        _lastMonsterTrackMapName = null;
        _monsterTrackTickCounter = 0;
        _combatStaleTarget = null;
        _combatLastTargetHp = -1;
        _combatStaleTicks = 0;
        _combatBreakCooldown = 0;
        _combatPursuitPathActive = false;
        _combatRepathTicks = 0;
        _lastSwungTarget = null;
        _lastSwungTargetHp = -1;
        _awaitingSwingOutcome = false;
        _consecutiveMissSwings = 0;
    }

    /// <summary>
    /// Run reflex checks. Returns <c>true</c> if ReflexGuard took control of this tick
    /// and the normal TaskQueue should wait until next tick.
    /// </summary>
    public bool Tick(BotContext ctx)
    {
        if (!Context.IsWorldReady || Game1.player == null || Game1.currentLocation == null)
            return false;

        if (_eatCooldown > 0) _eatCooldown--;
        if (_attackCooldown > 0) _attackCooldown--;
        if (_kiteRetreatTicks > 0) _kiteRetreatTicks--;
        if (_combatBreakCooldown > 0) _combatBreakCooldown--;
        if (_curfewRetryCooldown > 0) _curfewRetryCooldown--;
        if (_emergencyNoticeCooldown > 0) _emergencyNoticeCooldown--;
        if (_dialogueClickCooldown > 0) _dialogueClickCooldown--;

        // 0. Automatically advance/skip cutscenes & dismiss passive blocking menus
        if (HandleCutscenesAndBlockingMenus(ctx))
            return true;

        // While waiting on overnight sleep ReadyCheckDialog, stay completely still!
        if (Game1.activeClickableMenu is ReadyCheckDialog)
        {
            ctx.Player.StopMovement();
            return true;
        }

        // While eating animation plays, wait without moving
        if (Game1.player.isEating)
        {
            ctx.Player.StopMovement();
            return true;
        }

        // 1. Curfew check (default 00:00 = 2400) -> cancel work and go to own cabin to sleep.
        //    Persists retrying if interrupted or stuck in the Mines so the AI NEVER gets stranded past midnight!
        int currentDayKey = Game1.year * 1000 + Game1.seasonIndex * 100 + Game1.dayOfMonth;
        if (Game1.timeOfDay >= ctx.Config.CurfewTime && !Game1.player.isInBed.Value)
        {
            if (ctx.Tasks.CurrentTask is not ReturnHomeTask { GoToSleep: true } and not RestInBedTask && _curfewRetryCooldown == 0)
            {
                bool firstTimeToday = _curfewDayTriggered != currentDayKey;
                _curfewDayTriggered = currentDayKey;
                _curfewRetryCooldown = 360; // Re-enforce every 6s if somehow interrupted before reaching bed!
                ExitCombatMode(ctx);
                ctx.Monitor.Log($"[ReflexGuard] Curfew {ctx.Config.CurfewTime} active (now {Game1.timeOfDay}), returning home to sleep.", LogLevel.Info);
                if (firstTimeToday)
                    ctx.Notify("到点了(00:00)，我现在退出矿洞回小屋睡觉啦~（未完成的多步计划我已记住，明早可继续）", false);
                ctx.Tasks.CancelAll(ctx, new ReturnHomeTask(goToSleep: true), preserveSavedPlan: true);
            }
        }

        // 2. Health & Stamina survival checks (checked BEFORE combat so we heal aggressively with Seaweed/Algae and rarely retreat home!)
        float healthRatio = Game1.player.maxHealth > 0 ? (float)Game1.player.health / Game1.player.maxHealth : 1f;
        float staminaRatio = Game1.player.MaxStamina > 0 ? Game1.player.Stamina / Game1.player.MaxStamina : 1f;

        bool inDangerZone = Game1.currentLocation is MineShaft || _combatEngaged;
        float proactiveHealThreshold = inDangerZone
            ? Math.Max(ctx.Config.MinHealthRatio, 0.65f)
            : ctx.Config.MinHealthRatio;

        bool lowHealth = healthRatio < proactiveHealThreshold;
        bool lowStamina = staminaRatio < ctx.Config.MinStaminaRatio || Game1.player.Stamina <= 16f;
        bool criticalNeedBigHeal = healthRatio < 0.34f;
        bool emergencyNeedFood = healthRatio < 0.30f || Game1.player.Stamina <= 16f || Game1.player.exhausted.Value;

        if ((lowHealth || lowStamina) && _eatCooldown == 0 && Game1.activeClickableMenu == null && !Game1.player.isInBed.Value)
        {
            // In multiplayer eating does NOT pause monsters! If a threat is right in our face (<= 2.25 tiles)
            // and we aren't about to die on the next frame, knock it back (or sidestep invincible/exploding threats) FIRST!
            bool clearedFaceBeforeEating = false;
            if (healthRatio >= 0.24f && !ctx.Player.IsActionBusy)
            {
                List<Monster> faceThreats = FindNearbyThreats(Game1.currentLocation, Game1.player.Position, 1.80f);
                Monster? closeM = faceThreats
                    .OrderBy(m => Vector2.DistanceSquared(Game1.player.getStandingPosition(), m.getStandingPosition()))
                    .FirstOrDefault();

                if (closeM != null)
                {
                    LiveMonsterTactic closeTactic = MonsterCatalog.AnalyzeLiveTactic(closeM);
                    if (!closeTactic.SkipAttacking && !closeTactic.NeedPickaxe && _attackCooldown == 0)
                    {
                        int wSlot = FindBestWeaponSlot();
                        if (wSlot >= 0) ctx.Player.SelectToolSlot(wSlot);
                        FaceTowardPixel(ctx, Game1.player.getStandingPosition(), closeM.getStandingPosition());
                        ctx.Player.UseToolTowards(closeM.TilePoint);
                        _attackCooldown = AttackCooldownTicks;
                        clearedFaceBeforeEating = true;
                    }
                    else if (healthRatio >= 0.30f)
                    {
                        Vector2 away = Game1.player.getStandingPosition() - closeM.getStandingPosition();
                        if (TryApplyBestKiteStep(ctx, Game1.currentLocation, Game1.player.getStandingPosition(), away, faceThreats))
                            clearedFaceBeforeEating = true;
                    }
                }
            }

            if (clearedFaceBeforeEating)
                return true;

            if (TryEatBestFood(ctx, preferHealth: lowHealth, urgentBigHeal: criticalNeedBigHeal, allowExpensive: emergencyNeedFood))
            {
                _eatCooldown = EatCooldownTicks;
                return true;
            }
        }

        // 2a. Critically low HP -> retreat home to sleep before getting knocked out in the Mines!
        //     If bag has no food but HOME chests have Seaweed/Algae and we're still safe -> restock food instead of sleeping!
        bool hasAnyHealFood = HasEdibleFood(preferHealth: true, allowExpensive: true);
        int noFoodFloorHp = inDangerZone ? 25 : 18;
        float noFoodFloorRatio = inDangerZone ? 0.28f : 0.22f;
        bool mortalDanger = (healthRatio < 0.14f && Game1.player.health <= 16)
            || (!hasAnyHealFood && (healthRatio < noFoodFloorRatio || Game1.player.health <= noFoodFloorHp));

        float restockHpThreshold = inDangerZone ? 0.44f : 0.38f;
        if (!mortalDanger && !hasAnyHealFood && healthRatio < restockHpThreshold && !Game1.player.isInBed.Value &&
            ctx.Config.AutoRestockFoodForMining &&
            Game1.timeOfDay < ctx.Config.CurfewTime - 120 &&
            ctx.Tasks.CurrentTask is not RestockFoodSkill and not ReturnHomeTask and not RestInBedTask &&
            _emergencyNoticeCooldown == 0 &&
            RestockFoodSkill.HasFoodAvailableAtHome(ctx.Memory))
        {
            _emergencyNoticeCooldown = 300;
            ExitCombatMode(ctx);
            ctx.Notify($"血量偏低({Game1.player.health}/{Game1.player.maxHealth})且背包没海草/可乐了，先回家拿海草/可乐补满再回来继续！", false);
            ctx.Tasks.PushInterrupt(new RestockFoodSkill(), ctx);
            return false;
        }

        if (mortalDanger && !Game1.player.isInBed.Value)
        {
            if (ctx.Tasks.CurrentTask is not ReturnHomeTask { GoToSleep: true } && _emergencyNoticeCooldown == 0)
            {
                _emergencyNoticeCooldown = 240; // 4s
                ExitCombatMode(ctx);
                string msg = $"血量极危({Game1.player.health}/{Game1.player.maxHealth})且无可用补给，先撤退睡觉保命！";
                ctx.Monitor.Log($"[ReflexGuard] {msg}", LogLevel.Warn);
                ctx.Notify(msg, false);
                ctx.Tasks.CancelAll(ctx, new ReturnHomeTask(goToSleep: true), preserveSavedPlan: true);
                return false; // Let ReturnHomeTask run immediately on this tick!
            }
        }

        // 2b. Exhausted / too-low stamina (<=14) with NO food -> restock home Seaweed/Algae first if available, else rest in bed or sleep!
        bool exhaustedStamina = (Game1.player.Stamina <= 14f || Game1.player.exhausted.Value) && !HasEdibleFood(preferHealth: false, allowExpensive: true);
        if (exhaustedStamina && !Game1.player.isInBed.Value)
        {
            if (ctx.Tasks.CurrentTask is not RestInBedTask and not ReturnHomeTask and not RestockFoodSkill && _emergencyNoticeCooldown == 0)
            {
                _emergencyNoticeCooldown = 240;
                ExitCombatMode(ctx);

                if (ctx.Config.AutoRestockFoodForMining &&
                    Game1.timeOfDay < ctx.Config.CurfewTime - 120 &&
                    !RestInBedTask.IsAnyOtherPlayerSleeping() &&
                    RestockFoodSkill.HasFoodAvailableAtHome(ctx.Memory))
                {
                    ctx.Notify("体力不够且背包海草/可乐喝完了，先回家里箱子拿海草/可乐补给再继续干活！", false);
                    ctx.Tasks.PushInterrupt(new RestockFoodSkill(), ctx);
                    return false;
                }

                if (!Game1.IsMultiplayer || Game1.timeOfDay >= ctx.Config.CurfewTime || RestInBedTask.IsAnyOtherPlayerSleeping())
                {
                    string msg = "体力不足且家里背包均无口粮，先去睡觉恢复状态啦~";
                    ctx.Monitor.Log($"[ReflexGuard] {msg}", LogLevel.Info);
                    ctx.Notify(msg, false);
                    ctx.Tasks.CancelAll(ctx, new ReturnHomeTask(goToSleep: true), preserveSavedPlan: true);
                }
                else
                {
                    string msg = "体力不足且暂无食物，先回小屋躺床回体力；如果大家没睡，回满我就下床继续干活！";
                    ctx.Monitor.Log($"[ReflexGuard] {msg}", LogLevel.Info);
                    ctx.Notify(msg, false);
                    ctx.Tasks.PushInterrupt(new RestInBedTask(), ctx);
                }
                return false;
            }
        }

        // 3. Monster tracking (encounters & defeats) + Kiting ("Walk-A") monster combat defense!
        TrackMonstersInLocation(ctx, Game1.currentLocation);

        // When ProtectPlayerSkill is active, it runs its own proactive bodyguard intercept & kiting combat loop
        // (while ReflexGuard still handles healing food, critical low-HP sleep, bed rest, and 00:00 curfew!).
        bool bodyguardOwnsCombat = ctx.Tasks.CurrentTask is ProtectPlayerSkill;

        if (!bodyguardOwnsCombat && Game1.activeClickableMenu == null && !Game1.globalFade && !Game1.isWarping && !Game1.player.isInBed.Value)
        {
            // Strict action-completion gate during combat/obstacle-breaking:
            // Wait until the full sword swing or pickaxe swing completes BEFORE switching slots, moving, or releasing control!
            if ((_combatEngaged || _combatBreakingObstacle) && ctx.Player.IsActionBusy)
            {
                ctx.Player.StopMovement();
                return true;
            }
            if (_combatBreakingObstacle && !ctx.Player.IsActionBusy)
            {
                _combatBreakingObstacle = false;
            }

            // 3a. Dodge incoming enemy projectiles (bones, fireballs, shadow arrows, blue squid bolts) before they hit!
            if (!ctx.Player.IsActionBusy && TryDodgeIncomingProjectile(ctx, Game1.currentLocation))
                return true;

            List<Monster> threats = FindNearbyThreats(Game1.currentLocation, Game1.player.Position, MonsterScanRadiusTiles);
            if (threats.Count > 0)
            {
                // Whenever urgently returning home to sleep (00:00 curfew OR critical low HP), NEVER stall fighting monsters!
                bool urgentRetreatHome = ctx.Tasks.CurrentTask is ReturnHomeTask { GoToSleep: true };
                if (urgentRetreatHome)
                {
                    if (TickKitingCombat(ctx, threats, fleeingHomeLowHp: true))
                        return true;
                }
                else if (ctx.Config.MineAvoidCombat &&
                         ctx.Tasks.CurrentTask is MineSkill activeMine &&
                         activeMine.ShouldAvoidCombatNow)
                {
                    // Dual-mode mining survival: when floor has NO ore left (or pushing/escaping/low-HP),
                    // evade monsters & rush floor change without unnecessary combat!
                    if (TickEvasiveMineSurvival(ctx, threats, activeMine.IsEscapingFloor))
                        return true;
                }
                else
                {
                    // Active combat mode (ore-rich floor with healthy HP / Infested floor / outdoor defense):
                    // Lock cleanly into combat, actively approach passive monsters on-screen & reachable, strike at real close range,
                    // and NEVER interleave mining swings until the fight is cleanly finished!
                    bool finishKillMode = ctx.Tasks.CurrentTask is MineSkill mineWithOre && !mineWithOre.ShouldAvoidCombatNow;
                    if (TickKitingCombat(ctx, threats, fleeingHomeLowHp: false, finishKillMode: finishKillMode))
                        return true;
                }
            }
            else if (_combatEngaged)
            {
                ExitCombatMode(ctx);
            }
        }
        else if (_combatEngaged && !ctx.Player.IsActionBusy)
        {
            ExitCombatMode(ctx);
        }

        // 4. Friendly multiplayer Emoji wave/heart when bumping into host or friends!
        TickPlayerGreetingEmote(ctx);

        return false;
    }

    /// <summary>
    /// Survival-first Evasive Mining reflex:
    /// - Ignores dormant RockCrabs in shells and ground monsters safely separated by mine rocks/walls (NEVER breaks rocks to chase monsters!).
    /// - Never stands idle waiting for distant monsters to walk over.
    /// - Only intervenes when a threat actually enters imminent danger range:
    ///   1) Invincible / exploding / firing threats -> immediate clean sidestep without swinging.
    ///   2) Flying chasers & lunging slimes -> quick pre-emptive knockback or sidestep.
    ///   3) Close melee threats -> ONE crisp knockback strike (or sidestep) to create breathing room,
    ///      then IMMEDIATELY releases control and restores the Pickaxe so MineSkill keeps mining!
    /// </summary>
    private bool TickEvasiveMineSurvival(BotContext ctx, List<Monster> allThreats, bool escapingFloor)
    {
        Farmer p = Game1.player;
        GameLocation loc = Game1.currentLocation;
        Vector2 myCenter = p.getStandingPosition();
        Point myTile = p.TilePoint;

        var activeThreats = new List<Monster>(allThreats.Count);
        Monster? mostUrgent = null;
        float mostUrgentRatio = float.MaxValue;
        float mostUrgentDist = float.MaxValue;
        float mostUrgentTrigger = 0f;
        Vector2 repelSum = Vector2.Zero;

        foreach (Monster m in allThreats)
        {
            Vector2 mc = m.getStandingPosition();
            Vector2 away = myCenter - mc;
            float distPx = away.Length();
            float distTiles = distPx / Game1.tileSize;

            // Never provoke a sleeping RockCrab pretending to be a rock unless practically touching it!
            if (m is RockCrab crab && !crab.shellGone.Value && !crab.isMoving() && distTiles > 1.30f)
                continue;

            // Ground melee monsters blocked behind solid mine rocks/walls cannot reach us -> keep mining safely!
            if (!IsWallIgnoringOrRangedMonster(m) && distTiles > 1.75f && HasSolidObstacleBetween(loc, myTile, m.TilePoint))
                continue;

            activeThreats.Add(m);

            if (distPx > 1f)
            {
                float weight = 1f / Math.Max(0.30f, distTiles * distTiles);
                repelSum += Vector2.Normalize(away) * weight;
            }

            float triggerDist = GetEvasiveTriggerRadiusTiles(m, escapingFloor);
            float urgencyRatio = distTiles / Math.Max(0.5f, triggerDist);
            if (urgencyRatio < mostUrgentRatio)
            {
                mostUrgentRatio = urgencyRatio;
                mostUrgent = m;
                mostUrgentDist = distTiles;
                mostUrgentTrigger = triggerDist;
            }
        }

        if (mostUrgent == null)
        {
            if (_combatEngaged)
                ExitCombatMode(ctx);
            return false;
        }

        // Wait cleanly if any swing / recovery animation is still playing (never twitch-swap slots!)
        if (ctx.Player.IsActionBusy)
        {
            ctx.Player.StopMovement();
            return true;
        }

        // Release control cleanly once threat is outside imminent danger range
        float disengageDist = mostUrgentTrigger + 0.35f;
        if (!_combatEngaged)
        {
            if (mostUrgentDist > mostUrgentTrigger)
                return false;

            _combatEngaged = true;
            _lockedCombatTarget = mostUrgent;
            _savedSlotBeforeCombat = p.CurrentToolIndex;
            _kiteRetreatTicks = 0;
            _lastKiteDirIndex = -1;
            ctx.Pathfinder.Clear(ctx.Player);
        }
        else if (_kiteRetreatTicks == 0 && mostUrgentDist > disengageDist)
        {
            ExitCombatMode(ctx);
            return false;
        }

        LiveMonsterTactic tactic = MonsterCatalog.AnalyzeLiveTactic(mostUrgent);
        Vector2 threatCenter = mostUrgent.getStandingPosition();

        // 1. Invincible (Armored Bug / Spiker), exploding HotHead, actively firing Dino/Shooter, or shelled RockCrab ->
        //    NEVER waste time fighting; sidestep cleanly and return to mining!
        if (tactic.SkipAttacking || tactic.NeedPickaxe)
        {
            if (mostUrgentDist < Math.Max(tactic.SafeSpacingTiles, mostUrgentTrigger))
            {
                if (TryApplyBestKiteStep(ctx, loc, myCenter, repelSum, activeThreats))
                    return true;
            }
            ExitCombatMode(ctx);
            return false;
        }

        // 2. Lunging GreenSlime outside immediate knockback reach -> clean sidestep!
        bool slimeLunging = mostUrgent is GreenSlime slime && (slime.readyToJump > 0 || slime.wagTimer > 0);
        float knockbackReach = escapingFloor
            ? 1.72f
            : (tactic.Behavior == MonsterCombatBehavior.FlyingIntercept ? 1.98f : 1.72f);

        if (slimeLunging && mostUrgentDist > knockbackReach)
        {
            if (TryApplyBestKiteStep(ctx, loc, myCenter, repelSum, activeThreats))
                return true;
            ExitCombatMode(ctx);
            return false;
        }

        // 3. When escaping down/up a ladder, ONLY deliver a quick knockback strike if a monster is truly in solid hit range;
        //    otherwise yield immediately so MineSkill keeps sprinting straight to the ladder!
        if (escapingFloor)
        {
            if (mostUrgentDist <= knockbackReach && _attackCooldown == 0)
            {
                int wSlot = FindBestWeaponSlot();
                if (wSlot >= 0) ctx.Player.SelectToolSlot(wSlot);
                ctx.Player.StopMovement();
                FaceTowardPixel(ctx, myCenter, threatCenter);
                ctx.Player.UseToolTowards(mostUrgent.TilePoint);
                _attackCooldown = AttackCooldownTicks;
                _kiteRetreatTicks = 0;
                return true;
            }

            ExitCombatMode(ctx);
            return false;
        }

        // 4. Imminent contact / flying swoop -> deliver ONE decisive close-range knockback swipe (zero air-swinging!)
        bool pointBlank = mostUrgentDist <= PointBlankEmergencyKnockbackTiles;
        if (mostUrgentDist <= knockbackReach && _attackCooldown == 0 && (_kiteRetreatTicks == 0 || pointBlank))
        {
            int wSlot = FindBestWeaponSlot();
            if (wSlot >= 0) ctx.Player.SelectToolSlot(wSlot);
            ctx.Player.StopMovement();
            FaceTowardPixel(ctx, myCenter, threatCenter);
            ctx.Player.UseToolTowards(mostUrgent.TilePoint);
            _attackCooldown = AttackCooldownTicks;
            bool heavyOrCrowded = tactic.Behavior == MonsterCombatBehavior.HeavyMeleeKite || activeThreats.Count >= 2;
            _kiteRetreatTicks = heavyOrCrowded ? 10 : 6;
            return true;
        }

        // 5. Brief disengage sidestep during swing cooldown or when too close -> create space then resume mining!
        if (_kiteRetreatTicks > 0 || mostUrgentDist <= mostUrgentTrigger)
        {
            if (TryApplyBestKiteStep(ctx, loc, myCenter, repelSum, activeThreats))
                return true;

            // Cornered with no walkable step: face monster and wait for knockback cooldown if it is right on us
            if (mostUrgentDist <= knockbackReach + 0.15f)
            {
                ctx.Player.StopMovement();
                FaceTowardPixel(ctx, myCenter, threatCenter);
                return true;
            }
        }

        // Threat is no longer right on us -> IMMEDIATELY restore Pickaxe and hand control back to MineSkill!
        ExitCombatMode(ctx);
        return false;
    }

    private static float GetEvasiveTriggerRadiusTiles(Monster m, bool escapingFloor)
    {
        if (m is HotHead hot && hot.timeUntilExplode.Value > 0)
            return 3.8f;
        if (m is Spiker || (m is Bug bug && bug.isArmoredBug.Value))
            return 2.35f;
        if ((m is DinoMonster dino && dino.attackState.Value == 1) || (m is Shooter shooter && shooter.shooting.Value))
            return 3.0f;
        if (m is GreenSlime slime && (slime.readyToJump > 0 || slime.wagTimer > 0))
            return escapingFloor ? 2.00f : 2.35f;
        if (m is Serpent)
            return escapingFloor ? 2.15f : 2.40f;
        if (m is Bat or Fly or Ghost or AngryRoger)
            return escapingFloor ? 1.95f : 2.18f;
        if (m is BigSlime or ShadowBrute or RockGolem or MetalHead or HotHead or Leaper or Mummy or ShadowGuy or ShadowGirl or Skeleton or ShadowShaman or SquidKid or BlueSquid or LavaLurk or DwarvishSentry)
            return escapingFloor ? 1.78f : 2.00f;
        return escapingFloor ? 1.68f : 1.85f;
    }

    private static bool IsWallIgnoringOrRangedMonster(Monster m)
    {
        return m is Bat or Fly or Ghost or Serpent or AngryRoger
            or Skeleton or ShadowShaman or SquidKid or BlueSquid or Shooter or DinoMonster or LavaLurk or DwarvishSentry
            or HotHead or Spiker;
    }

    /// <summary>
    /// Checks if any solid obstacle (mine rock, wall, barrel) sits directly on the grid line between
    /// <paramref name="from"/> and <paramref name="to"/>, meaning a ground melee monster cannot walk straight into us.
    /// </summary>
    private static bool HasSolidObstacleBetween(GameLocation loc, Point from, Point to)
    {
        int dx = to.X - from.X;
        int dy = to.Y - from.Y;
        int steps = Math.Max(Math.Abs(dx), Math.Abs(dy));
        if (steps <= 1)
            return false;

        for (int i = 1; i < steps; i++)
        {
            float t = (float)i / steps;
            int tx = (int)MathF.Round(from.X + dx * t);
            int ty = (int)MathF.Round(from.Y + dy * t);
            Point mid = new(tx, ty);
            if (mid == from || mid == to)
                continue;
            if (!TilePathfinder.IsTileWalkable(loc, mid, null))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Detects hostile projectiles (Skeleton bones, Shadow Shaman spells, Squid Kid fireballs, Shadow Sniper arrows)
    /// heading straight toward the player and applies a clean perpendicular sidestep to dodge them!
    /// </summary>
    private bool TryDodgeIncomingProjectile(BotContext ctx, GameLocation loc)
    {
        if (loc.projectiles == null || loc.projectiles.Count == 0)
            return false;

        Vector2 myCenter = Game1.player.getStandingPosition();
        float maxScanPx = Game1.tileSize * 3.1f;
        float hitCorridorPx = Game1.tileSize * 1.15f;

        Vector2 dodgeDirSum = Vector2.Zero;
        bool incomingDanger = false;

        foreach (Projectile proj in loc.projectiles)
        {
            if (proj == null || proj.damagesMonsters.Value)
                continue;

            Vector2 projPos = proj.position.Value;
            Vector2 toMe = myCenter - projPos;
            float distPx = toMe.Length();
            if (distPx > maxScanPx || distPx < 1f)
                continue;

            Vector2 vel = new(proj.xVelocity.Value, proj.yVelocity.Value);
            float speedSq = vel.LengthSquared();
            if (speedSq < 0.01f)
                continue;

            Vector2 velDir = vel / MathF.Sqrt(speedSq);
            float forwardProj = Vector2.Dot(toMe, velDir);
            if (forwardProj <= 0f)
                continue; // Already passed behind us!

            // Perpendicular vector from the projectile's line of travel to the player
            Vector2 closestOnRay = projPos + velDir * forwardProj;
            Vector2 perpOffset = myCenter - closestOnRay;
            float perpDist = perpOffset.Length();
            if (perpDist > hitCorridorPx)
                continue;

            incomingDanger = true;
            Vector2 sideDir = perpDist > 4f
                ? Vector2.Normalize(perpOffset)
                : new Vector2(-velDir.Y, velDir.X);
            dodgeDirSum += sideDir * (1f / Math.Max(0.4f, distPx / Game1.tileSize));
        }

        if (!incomingDanger)
            return false;

        List<Monster> nearbyMonsters = FindNearbyThreats(loc, Game1.player.Position, 4.0f);
        if (TryApplyBestKiteStep(ctx, loc, myCenter, dodgeDirSum, nearbyMonsters))
        {
            ctx.Pathfinder.Clear(ctx.Player);
            return true;
        }

        return false;
    }

    /// <summary>
    /// Committed, clean close-range combat engine ("专心战斗、主动出击、绝不空刀、绝不乱切镐挖矿"):
    /// - Strictly filters out monsters off-screen or unreachable behind solid walls/chasms.
    /// - Locks cleanly onto the active target until defeated (or genuinely unreachable) so the bot NEVER
    ///   twitches back and forth between swinging a pickaxe at rocks and swinging a sword at air!
    /// - Actively closes distance against passive/slow monsters into genuine melee hit reach (~1.5-1.75 tiles),
    ///   with adaptive miss-swing tightening so it never spams empty air swings!
    /// - When a breakable mine rock blocks the path to a monster, switches to Pickaxe, breaks the rock,
    ///   and STRICTLY WAITS for the complete tool animation to finish before switching back to weapon or moving!
    /// </summary>
    private bool TickKitingCombat(BotContext ctx, List<Monster> threats, bool fleeingHomeLowHp, bool finishKillMode = false)
    {
        Farmer p = Game1.player;
        GameLocation loc = Game1.currentLocation;
        Vector2 myCenter = p.getStandingPosition();

        // Wait cleanly if a swing / pickaxe / recovery animation is still playing!
        if (ctx.Player.IsActionBusy)
        {
            ctx.Player.StopMovement();
            return true;
        }

        // Check outcome of our last sword swing (once the swing finished) to eliminate repeated air swings!
        if (_awaitingSwingOutcome)
        {
            _awaitingSwingOutcome = false;
            if (_lastSwungTarget != null && _lastSwungTarget.Health > 0 && _lastSwungTarget.Health >= _lastSwungTargetHp)
                _consecutiveMissSwings = Math.Min(3, _consecutiveMissSwings + 1);
            else
                _consecutiveMissSwings = 0;
        }

        // Filter threats to ON-SCREEN & REACHABLE monsters only (never waste time on off-screen or walled-off monsters!)
        var validThreats = new List<Monster>(threats.Count);
        Monster? nearest = null;
        float nearestDistTiles = float.MaxValue;
        Vector2 repelSum = Vector2.Zero;

        foreach (Monster m in threats)
        {
            Vector2 mc = m.getStandingPosition();
            Vector2 away = myCenter - mc;
            float distPx = away.Length();
            float distTiles = distPx / Game1.tileSize;

            if (!fleeingHomeLowHp && distTiles > 2.2f)
            {
                if (!IsMonsterOnScreen(m))
                    continue;
                if (!IsMonsterReachableCached(loc, m))
                {
                    _temporarilyIgnoredMonsters[m] = DateTime.UtcNow.AddSeconds(5.5);
                    continue;
                }
            }

            validThreats.Add(m);

            if (distTiles < nearestDistTiles)
            {
                nearestDistTiles = distTiles;
                nearest = m;
            }

            if (distPx > 1f)
            {
                float weight = 1f / Math.Max(0.35f, distTiles * distTiles);
                repelSum += Vector2.Normalize(away) * weight;
            }
        }

        if (nearest == null || validThreats.Count == 0)
        {
            if (_combatEngaged)
                ExitCombatMode(ctx);
            return false;
        }

        // Emergency retreat mode: only quick-knockback point-blank monsters blocking our escape; otherwise keep running home!
        if (fleeingHomeLowHp)
        {
            if (nearestDistTiles <= EmergencyRetreatStrikeTiles && _attackCooldown == 0)
            {
                int weaponSlot = FindBestWeaponSlot();
                if (weaponSlot >= 0)
                    ctx.Player.SelectToolSlot(weaponSlot);
                FaceTowardPixel(ctx, myCenter, nearest.getStandingPosition());
                ctx.Player.UseToolTowards(nearest.TilePoint);
                _attackCooldown = AttackCooldownTicks;
                return true;
            }

            if (_combatEngaged)
                ExitCombatMode(ctx);
            return false;
        }

        // Target stickiness: keep fighting our locked target while it's still alive & valid (prevents twitching between 2 monsters),
        // unless another monster rushes point-blank into our face (<= 1.65 tiles)!
        Monster activeTarget = nearest;
        float targetDistTiles = nearestDistTiles;
        if (_combatEngaged && _lockedCombatTarget != null &&
            validThreats.Contains(_lockedCombatTarget) &&
            nearestDistTiles > 1.65f)
        {
            activeTarget = _lockedCombatTarget;
            targetDistTiles = Vector2.Distance(myCenter, activeTarget.getStandingPosition()) / Game1.tileSize;
        }

        LiveMonsterTactic tactic = MonsterCatalog.AnalyzeLiveTactic(activeTarget);

        if (!_combatEngaged)
        {
            float engageRadius = finishKillMode
                ? Math.Max(tactic.EngageRadiusTiles, 5.8f)
                : tactic.EngageRadiusTiles;

            if (targetDistTiles > engageRadius)
                return false;

            _combatEngaged = true;
            _lockedCombatTarget = activeTarget;
            _savedSlotBeforeCombat = p.CurrentToolIndex;
            _kiteRetreatTicks = 0;
            _lastKiteDirIndex = -1;
            _combatStaleTicks = 0;
            _consecutiveMissSwings = 0;
            _combatPursuitPathActive = false;
            ctx.Pathfinder.Clear(ctx.Player);
        }
        else
        {
            _lockedCombatTarget = activeTarget;
        }

        // === MONSTER-SPECIFIC MINE TACTICS (ALL 28 SPECIES COVERED!) ===
        // 1. Invincible monsters (Armored Bug / Spiker), exploding HotHeads, or actively firing Dino/Shooter ->
        //    NEVER waste swings; sidestep / dash clear immediately!
        if (tactic.SkipAttacking)
        {
            if (targetDistTiles < tactic.SafeSpacingTiles)
            {
                TryApplyBestKiteStep(ctx, loc, myCenter, repelSum, validThreats);
                return true;
            }
            if (tactic.Behavior == MonsterCombatBehavior.AvoidInvincible)
            {
                _temporarilyIgnoredMonsters[activeTarget] = DateTime.UtcNow.AddSeconds(4.0);
                ExitCombatMode(ctx);
                return false;
            }
            ctx.Player.StopMovement();
            return true;
        }

        // 2. Equip weapon cleanly (ONLY when not mid-swing; already guaranteed by IsActionBusy check above!)
        int bestWeapon = tactic.NeedPickaxe ? FindPickaxeSlot() : FindBestWeaponSlot();
        if (bestWeapon < 0)
            bestWeapon = FindBestWeaponSlot();
        if (bestWeapon >= 0)
            ctx.Player.SelectToolSlot(bestWeapon);

        Vector2 targetCenter = activeTarget.getStandingPosition();
        // Tighten strike reach dynamically if previous swing missed air so we step closer instead of spamming empty swings!
        float missAdjust = _consecutiveMissSwings * 0.22f;
        float strikeReach = Math.Max(1.22f, tactic.StrikeReachTiles - missAdjust);

        // 3. Green Slime winding up a lunge jump -> interrupt if truly in reach, otherwise sidestep!
        bool slimeLunging = activeTarget is GreenSlime slime && (slime.readyToJump > 0 || slime.wagTimer > 0);
        if (slimeLunging && targetDistTiles > strikeReach && targetDistTiles < 3.0f)
        {
            TryApplyBestKiteStep(ctx, loc, myCenter, repelSum, validThreats);
            return true;
        }

        // STEP 1 (Close-range decisive melee strike — NO high-frequency air swings!):
        bool pointBlankThreat = targetDistTiles <= PointBlankEmergencyKnockbackTiles;
        bool obstructedMelee = tactic.Behavior != MonsterCombatBehavior.FlyingIntercept
            && targetDistTiles > 1.35f
            && HasSolidObstacleBetween(loc, p.TilePoint, activeTarget.TilePoint);

        if (!obstructedMelee && targetDistTiles <= strikeReach && _attackCooldown == 0 && (_kiteRetreatTicks == 0 || pointBlankThreat))
        {
            _combatPursuitPathActive = false;
            ctx.Pathfinder.Clear(ctx.Player);
            ctx.Player.StopMovement();
            FaceTowardPixel(ctx, myCenter, targetCenter);
            _lastSwungTarget = activeTarget;
            _lastSwungTargetHp = activeTarget.Health;
            _awaitingSwingOutcome = true;
            ctx.Player.UseToolTowards(activeTarget.TilePoint);
            _attackCooldown = AttackCooldownTicks;
            _kiteRetreatTicks = pointBlankThreat ? Math.Max(tactic.RetreatTicks, 10) : tactic.RetreatTicks;
            _combatStaleTicks = 0;
            return true;
        }

        // STEP 2 (Short kite / spacing after a strike or when monster is hugging us during swing cooldown):
        if ((targetDistTiles < tactic.SafeSpacingTiles && _attackCooldown > 0) || _kiteRetreatTicks > 0)
        {
            _combatPursuitPathActive = false;
            ctx.Pathfinder.Clear(ctx.Player);
            if (TryApplyBestKiteStep(ctx, loc, myCenter, repelSum, validThreats))
                return true;

            // Cornered -> stand firm facing monster and wait cleanly for cooldown!
            ctx.Player.StopMovement();
            FaceTowardPixel(ctx, myCenter, targetCenter);
            return true;
        }

        // Track stalemate (only triggers if monster HP stays unchanged for too long)
        if (!ReferenceEquals(_combatStaleTarget, activeTarget) || activeTarget.Health != _combatLastTargetHp)
        {
            _combatStaleTarget = activeTarget;
            _combatLastTargetHp = activeTarget.Health;
            _combatStaleTicks = 0;
            _combatPursuitPathActive = false;
        }
        else
        {
            _combatStaleTicks++;
        }

        // Watchdog: if genuinely unreachable / stuck for ~3.5s, ignore temporarily and exit combat cleanly!
        if (_combatStaleTicks >= 210)
        {
            _temporarilyIgnoredMonsters[activeTarget] = DateTime.UtcNow.AddSeconds(6.0);
            ExitCombatMode(ctx);
            return false;
        }

        // STEP 3 (Obstacle breaching ONLY when a rock directly blocks our approach to the monster!):
        // Switches to Pickaxe, swings cleanly, sets _combatBreakingObstacle = true so we STRICTLY WAIT
        // for the entire pickaxe animation + recovery to finish before switching back to sword or moving!
        if (tactic.Behavior != MonsterCombatBehavior.FlyingIntercept &&
            _combatBreakCooldown == 0 &&
            (obstructedMelee || _combatStaleTicks >= 28) &&
            TilePathfinder.FindBlockingBreakableTileBetween(loc, p.TilePoint, activeTarget.TilePoint, out Point rockTile, out int breakSlot))
        {
            _combatPursuitPathActive = false;
            ctx.Pathfinder.Clear(ctx.Player);
            ctx.Player.StopMovement();
            if (ctx.Player.SelectToolSlot(breakSlot))
            {
                _combatBreakingObstacle = true;
                ctx.Player.UseToolTowards(rockTile);
                _combatBreakCooldown = 22;
                return true;
            }
        }

        // STEP 4 (Proactive Offensive Approach — NEVER stand still twitching vs passive/slow monsters!):
        // Flying monsters actively fly toward us, so hold ground cleanly when they're within 3.2 tiles;
        // Ground monsters (especially passive Bugs/Slimes/Grubs/DustSpirits) -> proactively walk RIGHT UP into strike reach!
        if (tactic.Behavior == MonsterCombatBehavior.FlyingIntercept && targetDistTiles <= 3.2f)
        {
            ctx.Player.StopMovement();
            FaceTowardPixel(ctx, myCenter, targetCenter);
            return true;
        }

        // Directly step toward monster if close with clear line-of-sight (< 2.6 tiles and no obstacle),
        // or use A* pursuit (with obstacle-breaking) to close distance reliably!
        if (targetDistTiles <= 2.45f && !obstructedMelee)
        {
            _combatPursuitPathActive = false;
            ctx.Pathfinder.Clear(ctx.Player);
            Vector2 toMonster = targetCenter - myCenter;
            ctx.Player.SetMovement(
                up: toMonster.Y < -14f,
                down: toMonster.Y > 14f,
                left: toMonster.X < -14f,
                right: toMonster.X > 14f);
            return true;
        }

        _combatRepathTicks++;
        if (!_combatPursuitPathActive || !ctx.Pathfinder.IsActive || _combatRepathTicks >= 20)
        {
            _combatRepathTicks = 0;
            _combatPursuitPathActive = ctx.Pathfinder.StartPath(loc, activeTarget.TilePoint, adjacentOnly: true);
        }

        if (_combatPursuitPathActive)
        {
            PathFollowStatus follow = ctx.Pathfinder.TickFollow(ctx.Player);
            if (follow != PathFollowStatus.StuckOrUnreachable)
                return true;
            _combatPursuitPathActive = false;
        }

        // Path truly unreachable -> ignore this monster for 6s and cleanly exit combat (no twitching!)
        _temporarilyIgnoredMonsters[activeTarget] = DateTime.UtcNow.AddSeconds(6.0);
        ExitCombatMode(ctx);
        return false;
    }

    /// <summary>Checks whether the monster is genuinely visible inside the player's current screen viewport.</summary>
    private static bool IsMonsterOnScreen(Monster m)
    {
        Vector2 mc = m.getStandingPosition();
        var vp = Game1.viewport;
        if (vp.Width > 0 && vp.Height > 0)
        {
            if (mc.X < vp.X + 20 || mc.X > vp.X + vp.Width - 20 ||
                mc.Y < vp.Y + 20 || mc.Y > vp.Y + vp.Height - 20)
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>
    /// Cached reachability check (valid 1.5s): flying wall-ignoring chasers are always reachable on-screen;
    /// ground monsters behind unbreakable walls/chasms return false so the bot NEVER tries to fight unreachable monsters!
    /// </summary>
    private bool IsMonsterReachableCached(GameLocation loc, Monster m)
    {
        if (m is Bat or Fly or Ghost or Serpent or AngryRoger)
            return true;

        DateTime now = DateTime.UtcNow;
        if (_reachabilityCache.TryGetValue(m, out var cached) && cached.ExpiresUtc > now)
            return cached.Reachable;

        Point myTile = Game1.player.TilePoint;
        Point mt = m.TilePoint;
        bool reachable;

        if (Math.Abs(myTile.X - mt.X) + Math.Abs(myTile.Y - mt.Y) <= 2 && !HasSolidObstacleBetween(loc, myTile, mt))
        {
            reachable = true;
        }
        else
        {
            var path = TilePathfinder.FindPathToAdjacent(loc, myTile, mt, allowBreakObstacles: true, maxNodes: 650);
            reachable = path != null && path.Count > 0;
        }

        _reachabilityCache[m] = (reachable, now.AddSeconds(1.5));
        return reachable;
    }

    private bool TryApplyBestKiteStep(
        BotContext ctx,
        GameLocation loc,
        Vector2 myCenter,
        Vector2 repelSum,
        List<Monster> threats)
    {
        Vector2 desiredDir = repelSum.LengthSquared() > 0.0001f
            ? Vector2.Normalize(repelSum)
            : new Vector2(0, 1);

        int bestIdx = -1;
        float bestScore = float.MinValue;

        for (int i = 0; i < KiteDirs.Length; i++)
        {
            Vector2 dir = Vector2.Normalize(KiteDirs[i]);

            // Check walkability 0.85 tiles and 1.45 tiles ahead along this candidate direction
            Vector2 probeNear = myCenter + dir * (Game1.tileSize * 0.85f);
            Vector2 probeFar = myCenter + dir * (Game1.tileSize * 1.45f);

            Point nearTile = new((int)(probeNear.X / Game1.tileSize), (int)(probeNear.Y / Game1.tileSize));
            Point farTile = new((int)(probeFar.X / Game1.tileSize), (int)(probeFar.Y / Game1.tileSize));

            bool nearWalkable = TilePathfinder.IsTileWalkable(loc, nearTile, null);
            if (!nearWalkable)
                continue;

            bool farWalkable = TilePathfinder.IsTileWalkable(loc, farTile, null);

            // Diagonal corner check: make sure at least one cardinal component is open to avoid snagging on rocks
            if (KiteDirs[i].X != 0 && KiteDirs[i].Y != 0)
            {
                Point curTile = Game1.player.TilePoint;
                bool cardX = TilePathfinder.IsTileWalkable(loc, new Point(curTile.X + (int)KiteDirs[i].X, curTile.Y), null);
                bool cardY = TilePathfinder.IsTileWalkable(loc, new Point(curTile.X, curTile.Y + (int)KiteDirs[i].Y), null);
                if (!cardX && !cardY)
                    continue;
            }

            // Compute minimum distance from probeNear to ANY threat monster (avoid dodging into a second monster!)
            float minMonsterDistTiles = float.MaxValue;
            foreach (Monster m in threats)
            {
                float d = Vector2.Distance(probeNear, m.getStandingPosition()) / Game1.tileSize;
                if (d < minMonsterDistTiles)
                    minMonsterDistTiles = d;
            }

            float alignScore = Vector2.Dot(dir, desiredDir) * 2.4f;
            float spaceScore = Math.Min(minMonsterDistTiles, 4.5f) * 1.8f;
            float openAheadBonus = farWalkable ? 1.1f : -0.8f;
            float smoothnessBonus = (i == _lastKiteDirIndex) ? 0.35f : 0f;

            float totalScore = alignScore + spaceScore + openAheadBonus + smoothnessBonus;
            if (totalScore > bestScore)
            {
                bestScore = totalScore;
                bestIdx = i;
            }
        }

        if (bestIdx < 0)
            return false;

        _lastKiteDirIndex = bestIdx;
        Vector2 chosen = KiteDirs[bestIdx];
        ctx.Player.SetMovement(
            up: chosen.Y < 0,
            down: chosen.Y > 0,
            left: chosen.X < 0,
            right: chosen.X > 0);
        return true;
    }

    private void ExitCombatMode(BotContext ctx)
    {
        if (!_combatEngaged && !_combatBreakingObstacle)
            return;

        _combatEngaged = false;
        _combatBreakingObstacle = false;
        _lockedCombatTarget = null;
        _kiteRetreatTicks = 0;
        _lastKiteDirIndex = -1;
        _combatStaleTarget = null;
        _combatLastTargetHp = -1;
        _combatStaleTicks = 0;
        _combatPursuitPathActive = false;
        _combatRepathTicks = 0;
        _lastSwungTarget = null;
        _lastSwungTargetHp = -1;
        _awaitingSwingOutcome = false;
        _consecutiveMissSwings = 0;
        ctx.Player.StopMovement();
        ctx.Pathfinder.Clear(ctx.Player);

        if (!ctx.Player.IsActionBusy && _savedSlotBeforeCombat >= 0 && _savedSlotBeforeCombat < 12)
            ctx.Player.SelectToolSlot(_savedSlotBeforeCombat);
        _savedSlotBeforeCombat = -1;
    }

    private static void FaceTowardPixel(BotContext ctx, Vector2 from, Vector2 to)
    {
        float dx = to.X - from.X;
        float dy = to.Y - from.Y;
        if (Math.Abs(dx) > Math.Abs(dy))
            ctx.Player.FaceDirection(dx >= 0 ? 1 : 3);
        else
            ctx.Player.FaceDirection(dy >= 0 ? 2 : 0);
    }

    private void TickPlayerGreetingEmote(BotContext ctx)
    {
        if (!ctx.Config.EnableSocialEmotes || Game1.currentLocation == null || Game1.player == null)
            return;

        if (Game1.activeClickableMenu != null || Game1.globalFade || Game1.eventUp || Game1.player.isInBed.Value)
            return;

        string locName = Game1.currentLocation.NameOrUniqueName;
        if (!string.Equals(_lastGreetingMapName, locName, StringComparison.OrdinalIgnoreCase))
        {
            _lastGreetingMapName = locName;
            _lastGreetedPlayerUtc.Clear(); // Fresh wave when meeting again on a different map!
        }

        long myId = Game1.player.UniqueMultiplayerID;
        Point myTile = Game1.player.TilePoint;
        DateTime now = DateTime.UtcNow;

        foreach (Farmer other in Game1.currentLocation.farmers)
        {
            if (other == null || other.UniqueMultiplayerID == myId)
                continue;

            Point ot = other.TilePoint;
            float distSq = (ot.X - myTile.X) * (ot.X - myTile.X) + (ot.Y - myTile.Y) * (ot.Y - myTile.Y);
            if (distSq > GreetingRadiusTiles * GreetingRadiusTiles)
                continue;

            if (_lastGreetedPlayerUtc.TryGetValue(other.UniqueMultiplayerID, out DateTime last) &&
                (now - last).TotalSeconds < GreetingCooldownSeconds)
            {
                continue;
            }

            string emote = GreetingEmotes[_greetingEmoteIndex++ % GreetingEmotes.Length];
            if (ctx.Player.TrySendEmote(emote, minCooldownSeconds: 4.0))
            {
                _lastGreetedPlayerUtc[other.UniqueMultiplayerID] = now;
                break;
            }
        }
    }

    private static bool HasEdibleFood(bool preferHealth, bool allowExpensive = false)
    {
        return FindBestFoodSlot(preferHealth, urgentBigHeal: false, allowExpensive) >= 0;
    }

    private static int FindBestFoodSlot(bool preferHealth, bool urgentBigHeal = false, bool allowExpensive = false)
    {
        Farmer? p = Game1.player;
        if (p == null)
            return -1;

        int bestSlot = -1;
        float bestScore = float.MinValue;

        for (int i = 0; i < p.Items.Count; i++)
        {
            // Strict diet rule: ONLY Seaweed (152) and Joja Cola (167) may ever be consumed—NEVER fish or other items!
            if (p.Items[i] is not SObject obj || !RestockFoodSkill.IsAllowedConsumptionFood(obj))
                continue;

            int staminaGain = obj.staminaRecoveredOnConsumption();
            int healthGain = obj.healthRecoveredOnConsumption();
            if (staminaGain <= 0 && healthGain <= 0)
                continue;
            if (preferHealth && healthGain <= 0)
                continue;

            int practicalPriority = RestockFoodSkill.GetFoodPriorityScore(obj);
            float score = practicalPriority * 10f
                + (preferHealth ? healthGain * 3.0f + staminaGain * 0.6f : staminaGain * 2.2f + healthGain * 0.5f)
                + obj.Stack * 0.05f;

            if (score > bestScore)
            {
                bestScore = score;
                bestSlot = i;
            }
        }

        return bestSlot;
    }

    private static bool TryEatBestFood(BotContext ctx, bool preferHealth, bool urgentBigHeal = false, bool allowExpensive = false)
    {
        Farmer p = Game1.player;
        if (p == null || p.isEating || p.UsingTool)
            return false;

        int bestSlot = FindBestFoodSlot(preferHealth, urgentBigHeal, allowExpensive);
        if (bestSlot < 0)
            return false;

        if (!ctx.Player.SelectToolSlot(bestSlot))
            return false;

        if (p.ActiveObject is SObject food && RestockFoodSkill.IsAllowedConsumptionFood(food))
        {
            ctx.Player.StopMovement();
            p.mostRecentlyGrabbedItem = food;
            p.eatHeldObject();
            ctx.Monitor.Log($"[ReflexGuard] Consumed '{food.DisplayName}' (HP={p.health}/{p.maxHealth}, Stamina={(int)p.Stamina}/{p.MaxStamina}).", LogLevel.Info);
            return true;
        }

        return false;
    }

    private List<Monster> FindNearbyThreats(GameLocation loc, Vector2 playerPos, float maxRangeTiles)
    {
        var list = new List<Monster>();
        float maxPxSq = (maxRangeTiles * Game1.tileSize) * (maxRangeTiles * Game1.tileSize);
        DateTime now = DateTime.UtcNow;

        foreach (NPC npc in loc.characters)
        {
            if (npc is not Monster m || m.Health <= 0 || m.IsInvisible)
                continue;

            if (m.DamageToFarmer <= 0)
                continue;

            if (_temporarilyIgnoredMonsters.TryGetValue(m, out DateTime until) && until > now)
                continue;

            // Skip collapsed mummies currently waiting to revive (immune to swords while knocked down)
            if (m is Mummy mummy && mummy.reviveTimer.Value > 0)
                continue;

            // Skip underground Duggy until it actually surfaces (not currently hiding)
            if (m is Duggy && m.isMoving() == false && m.Sprite.currentFrame == 0)
                continue;

            // Skip dormant RockCrab hiding in its shell unless on a mandatory Infested floor (never needlessly provoke rock disguises!)
            if (m is RockCrab crab && !crab.shellGone.Value && !crab.isMoving() &&
                !(loc is MineShaft ms && ms.mustKillAllMonstersToAdvance()))
            {
                float crabDistSq = (m.Position.X - playerPos.X) * (m.Position.X - playerPos.X)
                    + (m.Position.Y - playerPos.Y) * (m.Position.Y - playerPos.Y);
                if (crabDistSq > (1.30f * Game1.tileSize) * (1.30f * Game1.tileSize))
                    continue;
            }

            float dx = m.Position.X - playerPos.X;
            float dy = m.Position.Y - playerPos.Y;
            if (dx * dx + dy * dy <= maxPxSq)
                list.Add(m);
        }

        return list;
    }

    private void TrackMonstersInLocation(BotContext ctx, GameLocation loc)
    {
        string locName = loc.NameOrUniqueName;
        if (!string.Equals(_lastMonsterTrackMapName, locName, StringComparison.OrdinalIgnoreCase))
        {
            _lastMonsterTrackMapName = locName;
            _trackedLiveMonsters.Clear();
            _monsterTrackTickCounter = 0;
            return;
        }

        _monsterTrackTickCounter++;
        if (_monsterTrackTickCounter < 15)
            return;
        _monsterTrackTickCounter = 0;

        var currentlyAlive = new HashSet<Monster>(ReferenceEqualityComparer.Instance);
        foreach (NPC npc in loc.characters)
        {
            if (npc is Monster m && m.Health > 0)
            {
                currentlyAlive.Add(m);
                if (!_trackedLiveMonsters.ContainsKey(m))
                {
                    string zh = MonsterCatalog.GetDisplayNameZh(m);
                    _trackedLiveMonsters[m] = zh;
                    ctx.Memory.RecordMonsterEncounter(zh);
                }
            }
        }

        // Any previously tracked monster on this SAME floor that died or disappeared was defeated!
        if (_trackedLiveMonsters.Count > 0)
        {
            var gone = new List<Monster>();
            foreach (var kv in _trackedLiveMonsters)
            {
                if (!currentlyAlive.Contains(kv.Key))
                {
                    gone.Add(kv.Key);
                    ctx.Memory.RecordMonsterDefeated(kv.Value);
                }
            }
            foreach (Monster m in gone)
                _trackedLiveMonsters.Remove(m);
        }
    }

    private static int FindPickaxeSlot() => InventoryHelper.FindBestPickaxeSlot();

    public static int FindBestWeaponSlot() =>
        InventoryHelper.FindBestWeaponSlot(allowScytheFallback: true, allowPickaxeFallback: true);

    private bool HandleCutscenesAndBlockingMenus(BotContext ctx)
    {
        // Auto-advance or skip cutscenes so background farmhand smoothly receives event tools (Bamboo Pole, Rusty Sword)
        if (Game1.eventUp && Game1.CurrentEvent != null)
        {
            ctx.Player.StopMovement();
            _eventTicks++;

            if (Game1.activeClickableMenu is DialogueBox eventDb && _dialogueClickCooldown == 0)
            {
                bool handled = eventDb.isQuestion
                    ? DialogueHelper.TrySelectFirstOption(eventDb)
                    : DialogueHelper.TryAdvanceTextDialogue(eventDb);
                if (handled)
                    _dialogueClickCooldown = 18;
                return true;
            }

            if (_eventTicks >= 150 && Game1.CurrentEvent.skippable && !Game1.CurrentEvent.skipped)
            {
                ctx.Monitor.Log("[ReflexGuard] Skipping skippable cutscene so background AI can continue.", LogLevel.Info);
                Game1.CurrentEvent.skipEvent();
                _eventTicks = 0;
            }

            return true;
        }
        else
        {
            _eventTicks = 0;
        }

        if (Game1.activeClickableMenu is LetterViewerMenu letterMenu && _dialogueClickCooldown == 0)
        {
            if (letterMenu.itemsToGrab != null && letterMenu.itemsToGrab.Count > 0)
            {
                foreach (var cc in letterMenu.itemsToGrab)
                {
                    if (cc.item != null && Game1.player.addItemToInventoryBool(cc.item))
                        cc.item = null;
                }
            }
            letterMenu.exitThisMenu(playSound: false);
            _dialogueClickCooldown = 15;
            return true;
        }

        if (Game1.activeClickableMenu is LevelUpMenu levelMenu)
        {
            if (levelMenu.okButton != null && levelMenu.informationUp && levelMenu.isActive)
            {
                levelMenu.receiveLeftClick(levelMenu.okButton.bounds.Center.X, levelMenu.okButton.bounds.Center.Y, false);
                return true;
            }
        }
        else if (Game1.activeClickableMenu is ShippingMenu shipMenu)
        {
            if (shipMenu.okButton != null)
            {
                shipMenu.receiveLeftClick(shipMenu.okButton.bounds.Center.X, shipMenu.okButton.bounds.Center.Y, false);
                return true;
            }
        }
        else if (Game1.activeClickableMenu is ConfirmationDialog confirmDlg && confirmDlg is not ReadyCheckDialog && _dialogueClickCooldown == 0)
        {
            if (confirmDlg.okButton != null)
                confirmDlg.receiveLeftClick(confirmDlg.okButton.bounds.Center.X, confirmDlg.okButton.bounds.Center.Y, false);
            else
                confirmDlg.exitThisMenu(playSound: false);
            _dialogueClickCooldown = 20;
            return true;
        }
        else if (Game1.activeClickableMenu is DialogueBox db)
        {
            // CRITICAL FIX: When inside a MineShaft and the "Leave the mine?" (ExitMine) prompt pops up while
            // returning home / restocking food / resting in bed / depositing chests / traveling out,
            // IMMEDIATELY confirm option 0 ("Yes, leave mine") instead of waiting 45 ticks and clicking "No"!
            bool isExitMinePrompt = Game1.currentLocation is MineShaft &&
                (string.Equals(Game1.currentLocation.lastQuestionKey, "ExitMine", StringComparison.OrdinalIgnoreCase)
                 || (ctx.Tasks.CurrentTask is not MineSkill && ctx.Tasks.CurrentTask != null));

            if (db.isQuestion && isExitMinePrompt && ctx.Tasks.CurrentTask is not MineSkill)
            {
                if (_dialogueClickCooldown == 0 && DialogueHelper.TrySelectFirstOption(db))
                {
                    _unclaimedQuestionTicks = 0;
                    _dialogueClickCooldown = 25;
                }
                return true;
            }

            // Let active tasks that deliberately open/expect a DialogueBox handle it first
            bool taskOwnsQuestion =
                ctx.Tasks.CurrentTask is ReturnHomeTask
                || ctx.Tasks.CurrentTask is RestInBedTask
                || ctx.Tasks.CurrentTask is RestockFoodSkill
                || ctx.Tasks.CurrentTask is ChestSkill
                || ctx.Tasks.CurrentTask is MineSkill
                || ctx.Tasks.CurrentTask is ProtectPlayerSkill
                || ctx.Tasks.CurrentTask is UpgradeToolSkill
                || ctx.Tasks.CurrentTask is TravelToLocationTask
                || ctx.Tasks.CurrentTask is ClaimStarterGiftTask;

            if (!db.isQuestion)
            {
                if (_dialogueClickCooldown == 0 && DialogueHelper.TryAdvanceTextDialogue(db))
                    _dialogueClickCooldown = 14;
                return true;
            }

            if (!taskOwnsQuestion)
            {
                _unclaimedQuestionTicks++;
                if (_unclaimedQuestionTicks >= 45 && _dialogueClickCooldown == 0 && DialogueHelper.TrySelectLastOption(db))
                {
                    _unclaimedQuestionTicks = 0;
                    _dialogueClickCooldown = 20;
                }
                return true;
            }
        }
        else
        {
            _unclaimedQuestionTicks = 0;
        }

        // NEVER auto-loot or close player-opened storage menus (chests, fridges, shipping bins, auto-grabbers, Junimo chests)!
        // Pause AI movement cleanly so the human can freely take/deposit items inside the AI window.
        if (Game1.activeClickableMenu is ItemGrabMenu openGrab)
        {
            if (IsPlayerStorageGrabMenu(openGrab))
            {
                ctx.Player.StopMovement();
                return true;
            }

            // If the human is actively focused on the AI window while idle, also never hijack their open ItemGrabMenu
            if (Input.VirtualPlayer.IsWindowActive && ctx.Tasks.IsIdle)
            {
                ctx.Player.StopMovement();
                return true;
            }

            // Only auto-collect unexpected one-way loot popups (fishing chest / giftbox / overflow) when not managed by an active skill
            if (ctx.Tasks.CurrentTask is not FishSkill and not EarnMoneySkill and not ClaimStarterGiftTask and not MineSkill &&
                _dialogueClickCooldown == 0 &&
                openGrab.source is ItemGrabMenu.source_fishingChest or ItemGrabMenu.source_gift or ItemGrabMenu.source_overflow or ItemGrabMenu.source_none)
            {
                if (openGrab.ItemsToGrabMenu?.actualInventory != null)
                {
                    for (int i = openGrab.ItemsToGrabMenu.actualInventory.Count - 1; i >= 0; i--)
                    {
                        Item? item = openGrab.ItemsToGrabMenu.actualInventory[i];
                        if (item == null)
                            continue;
                        if (Game1.player.addItemToInventoryBool(item))
                        {
                            openGrab.ItemsToGrabMenu.actualInventory[i] = null;
                        }
                        else if (Game1.currentLocation != null)
                        {
                            Game1.createItemDebris(item, Game1.player.getStandingPosition(), -1, Game1.currentLocation);
                            openGrab.ItemsToGrabMenu.actualInventory[i] = null;
                        }
                    }
                }
                openGrab.exitThisMenu(playSound: false);
                if (ReferenceEquals(Game1.activeClickableMenu, openGrab))
                    Game1.activeClickableMenu = null;
                _dialogueClickCooldown = 20;
                return true;
            }
        }

        // Global safety net: if the AI is ever left holding a caught fish showcase (rod.fishCaught) outside active fishing,
        // natively finish holding the fish so it NEVER freezes on the fish catch screen!
        if (Game1.activeClickableMenu == null &&
            ctx.Tasks.CurrentTask is not FishSkill and not EarnMoneySkill &&
            Game1.player?.CurrentTool is FishingRod strayRod && strayRod.fishCaught && !strayRod.pullingOutOfWater)
        {
            _strayFishShowcaseTicks++;
            if (_strayFishShowcaseTicks >= 30)
            {
                _strayFishShowcaseTicks = 0;
                try { strayRod.doneHoldingFish(Game1.player, endOfNight: false); } catch { }
                return true;
            }
        }
        else
        {
            _strayFishShowcaseTicks = 0;
        }

        return false;
    }

    /// <summary>
    /// Returns true if <paramref name="menu"/> is a player storage container UI (Chest, Fridge, Shipping Bin,
    /// Auto-Grabber, Junimo Chest, etc.) that the AI must NEVER auto-empty or close!
    /// </summary>
    public static bool IsPlayerStorageGrabMenu(ItemGrabMenu menu)
    {
        if (menu == null)
            return false;

        if (menu.shippingBin || menu.reverseGrab || menu.source == ItemGrabMenu.source_chest)
            return true;

        if (menu.context is StardewValley.Objects.Chest c &&
            (c.playerChest.Value || c.fridge.Value || c.SpecialChestType != StardewValley.Objects.Chest.SpecialChestTypes.None))
        {
            return true;
        }

        if (menu.sourceItem is StardewValley.Objects.Chest sc &&
            (sc.playerChest.Value || sc.fridge.Value || sc.SpecialChestType != StardewValley.Objects.Chest.SpecialChestTypes.None))
        {
            return true;
        }

        return false;
    }
}
