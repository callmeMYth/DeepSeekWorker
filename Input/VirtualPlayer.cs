using System.Reflection;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Input;
using StardewModdingAPI;
using StardewValley;
using StardewValley.Menus;
using StardewValley.Tools;
using StardewValley.Util;
using xTile.Dimensions;

namespace DeepSeekWorker.Input;

/// <summary>
/// In-process virtual input controller, background anti-pause patcher,
/// native FishingRod charge/BobberBar driver, and reliable MeleeWeapon/Tool executor.
/// Zero Win32 SendInput/mouse_event calls; 100% native game methods & multiplayer sync.
/// </summary>
public sealed class VirtualPlayer : IInputSimulator
{
    private const int TileSize = Game1.tileSize; // 64 px
    private const int ArrivalDeadzonePx = 10;
    private const int StuckTimeoutTicks = 180;
    private const float StuckDistanceThresholdPx = 8f;

    private static VirtualPlayer? _instance;
    private static readonly FieldInfo? InputSimulatorField = AccessTools.Field(typeof(Game1), "inputSimulator");

    private readonly IMonitor _monitor;
    private readonly Func<ModConfig> _getConfig;

    // Movement state
    private bool _wantUp;
    private bool _wantDown;
    private bool _wantLeft;
    private bool _wantRight;

    private bool _prevUp;
    private bool _prevDown;
    private bool _prevLeft;
    private bool _prevRight;

    // One-shot / held virtual button requests
    private bool _pendingAction;
    private bool _pendingCancel;
    private bool _pendingUseToolPress;
    private bool _pendingUseToolRelease;
    private bool _holdUseTool;
    private bool _prevHoldUseTool;

    // Virtual keyboard hold for FishingRod.tickUpdate cast-charging (reads GetKeyboardState + oldKBState!)
    private bool _virtualFishingCastHold;
    private KeyboardState _savedRodOldKbState;
    private bool _swappedKbForRod;

    // Chargeable tool (upgraded WateringCan / Hoe) lifecycle controller & action-completion guard!
    private bool _virtualToolChargeHold;
    private bool _toolChargeSessionActive;
    private int _desiredChargePower;
    private int _chargeTicks;
    private int _strayChargeStuckTicks;
    private bool _wasUsingToolLastTick;
    private int _postToolRecoveryTicks;

    // Native fishing minigame (BobberBar) virtual hold state
    private bool _fishingControlActive;
    private bool _fishingHoldButton;
    private KeyboardState _savedOldKbState;
    private bool _swappedKbForBobber;

    // Precise legal 1-tile tool aim target (fixes unfocused background empty-swings when wasMouseVisibleThisFrame == false!)
    private Vector2? _preciseToolTargetPx;
    private int _preciseToolAimExpiryTicks;

    // Direct move fallback
    private Point? _directMoveTarget;
    private Action<bool, string>? _directMoveCallback;
    private Vector2 _stuckAnchorPos;
    private int _stuckTicks;
    private DateTime _lastEmoteUtc = DateTime.MinValue;

    public VirtualPlayer(IMonitor monitor, Func<ModConfig> getConfig)
    {
        _monitor = monitor;
        _getConfig = getConfig;
        _instance = this;
    }

    public static bool IsWindowActive => GameRunner.instance?.IsActive ?? false;

    public bool HasActiveVirtualInput =>
        _wantUp || _wantDown || _wantLeft || _wantRight
        || _prevUp || _prevDown || _prevLeft || _prevRight
        || _pendingAction || _pendingCancel
        || _pendingUseToolPress || _pendingUseToolRelease
        || _holdUseTool || _prevHoldUseTool
        || _virtualFishingCastHold
        || _virtualToolChargeHold
        || _fishingControlActive
        || _directMoveTarget.HasValue;

    /// <summary>
    /// True while a tool swing, chargeable tool hold/release, eating animation, or brief post-swing recovery
    /// is still playing — callers wait for this to clear so every action completes cleanly without twitching!
    /// </summary>
    public bool IsActionBusy =>
        Game1.player != null &&
        (Game1.player.UsingTool || Game1.player.isEating || _toolChargeSessionActive || _postToolRecoveryTicks > 0);

    public bool IsMovingDirectly => _directMoveTarget.HasValue;
    public Point? DirectMoveTarget => _directMoveTarget;

    public void ApplyPatches(Harmony harmony)
    {
        var updateMethod = AccessTools.Method(typeof(Game1), "_update", new[] { typeof(GameTime) });
        if (updateMethod != null)
            harmony.Patch(updateMethod, prefix: new HarmonyMethod(typeof(VirtualPlayer), nameof(Game1_Update_Prefix)));

        var getKb = AccessTools.Method(typeof(InputState), nameof(InputState.GetKeyboardState));
        var getMouse = AccessTools.Method(typeof(InputState), nameof(InputState.GetMouseState));
        var getPad = AccessTools.Method(typeof(InputState), nameof(InputState.GetGamePadState));

        if (getKb != null)
            harmony.Patch(getKb, postfix: new HarmonyMethod(typeof(VirtualPlayer), nameof(InputState_GetKeyboardState_Postfix)));
        if (getMouse != null)
            harmony.Patch(getMouse, postfix: new HarmonyMethod(typeof(VirtualPlayer), nameof(InputState_GetMouseState_Postfix)));
        if (getPad != null)
            harmony.Patch(getPad, postfix: new HarmonyMethod(typeof(VirtualPlayer), nameof(InputState_GetGamePadState_Postfix)));

        var rodTick = AccessTools.Method(typeof(FishingRod), nameof(FishingRod.tickUpdate), new[] { typeof(GameTime), typeof(Farmer) });
        if (rodTick != null)
        {
            harmony.Patch(
                original: rodTick,
                prefix: new HarmonyMethod(typeof(VirtualPlayer), nameof(FishingRod_TickUpdate_Prefix)),
                postfix: new HarmonyMethod(typeof(VirtualPlayer), nameof(FishingRod_TickUpdate_Postfix)));
        }

        var bobberUpdate = AccessTools.Method(typeof(BobberBar), nameof(BobberBar.update), new[] { typeof(GameTime) });
        if (bobberUpdate != null)
        {
            harmony.Patch(
                original: bobberUpdate,
                prefix: new HarmonyMethod(typeof(VirtualPlayer), nameof(BobberBar_Update_Prefix)),
                postfix: new HarmonyMethod(typeof(VirtualPlayer), nameof(BobberBar_Update_Postfix)));
        }

        // Fix background empty swings: when wasMouseVisibleThisFrame is false, Character.GetToolLocation ignores lastClick
        // and falls back to FacingDirection*64 from the player's foot edge, frequently missing adjacent rocks by 1 tile!
        var getToolLoc = AccessTools.Method(typeof(Character), nameof(Character.GetToolLocation), new[] { typeof(bool) });
        if (getToolLoc != null)
        {
            harmony.Patch(
                original: getToolLoc,
                postfix: new HarmonyMethod(typeof(VirtualPlayer), nameof(Character_GetToolLocation_Postfix)));
        }

        if (InputSimulatorField == null)
            _monitor.Log("Could not reflect Game1.inputSimulator field; virtual control will not work.", LogLevel.Error);
        else
            _monitor.Log("VirtualPlayer patches applied (anti-pause, input isolation, FishingRod & BobberBar native drivers).", LogLevel.Info);
    }

    public void OnUpdateTicked()
    {
        var config = _getConfig();
        if (!config.Enabled || !Context.IsWorldReady || Game1.player == null)
        {
            DetachSimulatorIfOwned();
            return;
        }

        if (config.DisableBackgroundPause && GameRunner.instance != null)
        {
            if (GameRunner.instance.InactiveSleepTime != TimeSpan.Zero)
                GameRunner.instance.InactiveSleepTime = TimeSpan.Zero;
        }

        EnsureSimulatorAttached();
        UpdateToolChargeLifecycle();
        UpdateDirectMove();

        if (_preciseToolAimExpiryTicks > 0)
        {
            _preciseToolAimExpiryTicks--;
            if (_preciseToolAimExpiryTicks == 0)
                _preciseToolTargetPx = null;
        }
    }

    /// <summary>
    /// Drives upgraded chargeable tools (Copper/Steel/Gold/Iridium WateringCan &amp; Hoe) cleanly through
    /// hold -> desired power -> release, AND acts as a fail-safe against ever getting stuck holding a charge!
    /// Also tracks a short natural post-swing recovery so actions always finish cleanly before switching slots.
    /// </summary>
    private void UpdateToolChargeLifecycle()
    {
        Farmer? p = Game1.player;
        if (p == null)
            return;

        if (_postToolRecoveryTicks > 0)
            _postToolRecoveryTicks--;

        bool usingNow = p.UsingTool;
        if (_wasUsingToolLastTick && !usingNow)
        {
            // Tool animation just finished -> brief natural recovery so next move/slot-swap feels smooth & complete
            _postToolRecoveryTicks = Math.Max(_postToolRecoveryTicks, 5);
            _toolChargeSessionActive = false;
            _virtualToolChargeHold = false;
            _holdUseTool = false;
            _chargeTicks = 0;
            _strayChargeStuckTicks = 0;
        }
        _wasUsingToolLastTick = usingNow;

        if (_toolChargeSessionActive)
        {
            if (!usingNow)
            {
                _toolChargeSessionActive = false;
                _virtualToolChargeHold = false;
                _holdUseTool = false;
                _chargeTicks = 0;
                return;
            }

            _chargeTicks++;
            int curPower = p.toolPower.Value;
            bool shouldRelease = _desiredChargePower <= 0
                ? (p.canReleaseTool || _chargeTicks >= 3)
                : (curPower >= _desiredChargePower || p.Stamina <= 10f || _chargeTicks >= 115);

            if (shouldRelease)
            {
                ReleaseChargeToolCleanly(p);
            }
            return;
        }

        // Fail-safe watchdog: if an upgraded WateringCan or Hoe is ever stuck waiting for button release, release it cleanly!
        if (usingNow && p.CurrentTool is WateringCan or Hoe && p.CurrentTool.UpgradeLevel > 0 && p.canReleaseTool)
        {
            _strayChargeStuckTicks++;
            if (_strayChargeStuckTicks >= 4)
            {
                ReleaseChargeToolCleanly(p);
                _strayChargeStuckTicks = 0;
            }
        }
        else
        {
            _strayChargeStuckTicks = 0;
        }
    }

    private void ReleaseChargeToolCleanly(Farmer p)
    {
        _virtualToolChargeHold = false;
        _holdUseTool = false;
        _pendingUseToolRelease = true;
        _toolChargeSessionActive = false;
        _chargeTicks = 0;

        try
        {
            // Native Stardew release: executes the WateringCan/Hoe tile action for current toolPower and plays completion animation!
            if (p.UsingTool && p.CurrentTool is WateringCan or Hoe)
            {
                p.EndUsingTool();
            }
        }
        catch (Exception ex)
        {
            _monitor.Log($"[VirtualPlayer] EndUsingTool failed cleanly: {ex.Message}", LogLevel.Trace);
        }
    }

    public void StopAll()
    {
        _directMoveTarget = null;
        _directMoveCallback = null;
        _stuckTicks = 0;

        _wantUp = false;
        _wantDown = false;
        _wantLeft = false;
        _wantRight = false;

        _pendingAction = false;
        _pendingCancel = false;
        _pendingUseToolPress = false;
        _pendingUseToolRelease = false;
        _holdUseTool = false;
        _virtualFishingCastHold = false;
        _virtualToolChargeHold = false;
        _toolChargeSessionActive = false;
        _desiredChargePower = 0;
        _chargeTicks = 0;
        _strayChargeStuckTicks = 0;
        _postToolRecoveryTicks = 0;
        _fishingControlActive = false;
        _fishingHoldButton = false;
        _preciseToolTargetPx = null;
        _preciseToolAimExpiryTicks = 0;

        if (Context.IsWorldReady && Game1.player != null)
        {
            if (Game1.player.UsingTool && Game1.player.CurrentTool is WateringCan or Hoe && Game1.player.canReleaseTool)
                ReleaseChargeToolCleanly(Game1.player);
            Game1.player.Halt();
        }
    }

    public void SetMovement(bool up, bool down, bool left, bool right)
    {
        _wantUp = up;
        _wantDown = down;
        _wantLeft = left;
        _wantRight = right;

        if ((up || down || left || right) && Context.IsWorldReady && Game1.player != null && !Game1.player.running)
            Game1.player.setRunning(true, force: false);
    }

    public void StopMovement()
    {
        _wantUp = false;
        _wantDown = false;
        _wantLeft = false;
        _wantRight = false;
    }

    public void RequestAction() => _pendingAction = true;
    public void RequestCancel() => _pendingCancel = true;
    public void RequestUseTool() => _pendingUseToolPress = true;
    public void RequestUseToolRelease() => _pendingUseToolRelease = true;
    public void SetHoldUseTool(bool hold) => _holdUseTool = hold;

    /// <summary>
    /// Hold/release the virtual useToolButton key during <see cref="FishingRod.tickUpdate"/>
    /// so Stardew's native fishing cast power bar charges smoothly and releases cleanly on cue!
    /// </summary>
    public void SetFishingCastHold(bool hold) => _virtualFishingCastHold = hold;

    /// <summary>
    /// Enable/disable virtual button driving for the native <see cref="BobberBar"/> fishing minigame.
    /// </summary>
    public void SetFishingControl(bool active, bool holdButton)
    {
        _fishingControlActive = active;
        _fishingHoldButton = holdButton;
    }

    public void FaceDirection(int direction)
    {
        if (Context.IsWorldReady && Game1.player != null)
            Game1.player.faceDirection(direction);
    }

    /// <summary>
    /// Broadcast a native multiplayer overhead Emote bubble (visible to host & all friends!)
    /// without interrupting tools/events or spamming.
    /// Valid keys: "hi", "heart", "happy", "music", "note", "blush", "laugh", "yes", "sleep", etc.
    /// </summary>
    public bool TrySendEmote(string emoteKey, double minCooldownSeconds = 3.5)
    {
        var config = _getConfig();
        if (!config.Enabled || !config.EnableSocialEmotes || !Context.IsWorldReady || Game1.player == null)
            return false;

        if (Game1.eventUp || Game1.globalFade || Game1.activeClickableMenu != null)
            return false;

        if (Game1.player.isEmoting || Game1.player.UsingTool || Game1.player.isEating)
            return false;

        DateTime now = DateTime.UtcNow;
        if ((now - _lastEmoteUtc).TotalSeconds < minCooldownSeconds)
            return false;

        try
        {
            Game1.player.netDoEmote(emoteKey);
            _lastEmoteUtc = now;
            return true;
        }
        catch
        {
            return false;
        }
    }

    public void FaceTile(Point targetTile)
    {
        if (!Context.IsWorldReady || Game1.player == null)
            return;

        Point current = Game1.player.TilePoint;
        int dx = targetTile.X - current.X;
        int dy = targetTile.Y - current.Y;

        if (dx == 0 && dy == 0)
            return;

        if (Math.Abs(dx) >= Math.Abs(dy))
            Game1.player.faceDirection(dx > 0 ? 1 : 3);
        else
            Game1.player.faceDirection(dy > 0 ? 2 : 0);
    }

    public bool SelectToolSlot(int index)
    {
        if (!Context.IsWorldReady || Game1.player == null)
            return false;

        // Never hot-swap tool slot mid-swing/mid-charge so every tool action finishes cleanly without twitching!
        if (Game1.player.UsingTool || _toolChargeSessionActive)
            return Game1.player.CurrentToolIndex == index;

        if (index < 0 || index >= Game1.player.Items.Count)
            return false;

        if (index >= 12)
        {
            int swapSlot = 11;
            for (int i = 0; i < 12; i++)
            {
                if (Game1.player.Items[i] == null)
                {
                    swapSlot = i;
                    break;
                }
            }

            Item? tmp = Game1.player.Items[swapSlot];
            Game1.player.Items[swapSlot] = Game1.player.Items[index];
            Game1.player.Items[index] = tmp;
            Game1.player.CurrentToolIndex = swapSlot;
            return true;
        }

        Game1.player.CurrentToolIndex = index;
        return true;
    }

    public bool TryInteractTile(Point tile)
    {
        if (!Context.IsWorldReady || Game1.player == null || Game1.currentLocation == null)
            return false;

        FaceTile(tile);
        return Game1.currentLocation.checkAction(new Location(tile.X, tile.Y), Game1.viewport, Game1.player);
    }

    /// <summary>
    /// Reliably trigger the currently equipped Tool or MeleeWeapon (including Scythe for Fiber,
    /// Swords for monster combat, AND upgraded chargeable WateringCans/Hoes!) toward <paramref name="tile"/>
    /// using native <see cref="Farmer.BeginUsingTool"/> with exact <see cref="Character.lastClick"/> pixel aim.
    /// Pass <paramref name="desiredChargeLevel"/> &gt; 0 (1..UpgradeLevel) on upgraded WateringCans/Hoes to
    /// natively charge and release multi-tile actions; pass 0 for a crisp single-tile use that NEVER gets stuck charging!
    /// </summary>
    public bool UseToolTowards(Point tile, int desiredChargeLevel = 0)
    {
        if (!Context.IsWorldReady || Game1.player == null || Game1.currentLocation == null)
            return false;

        if (Game1.player.CurrentTool == null || Game1.player.UsingTool || _toolChargeSessionActive || Game1.activeClickableMenu != null)
            return false;

        StopMovement();
        FaceTile(tile);

        Vector2 targetPx = new(tile.X * TileSize + TileSize / 2, tile.Y * TileSize + TileSize / 2);
        Game1.player.lastClick = targetPx;

        Tool activeTool = Game1.player.CurrentTool;
        bool isChargeable = (activeTool is WateringCan || activeTool is Hoe) && activeTool.UpgradeLevel > 0;

        // Lock legal 1-tile aim for this tool swing animation (~45 ticks) so Pickaxe/Axe/Hoe/WateringCan
        // ALWAYS land accurately on `tile` even when the AI window is unfocused in the background!
        if (activeTool is not FishingRod && activeTool is not MeleeWeapon)
        {
            _preciseToolTargetPx = targetPx;
            _preciseToolAimExpiryTicks = isChargeable && desiredChargeLevel > 0 ? 140 : 45;
        }
        else
        {
            _preciseToolTargetPx = null;
            _preciseToolAimExpiryTicks = 0;
        }

        if (isChargeable)
        {
            int clampedPower = Math.Clamp(desiredChargeLevel, 0, activeTool.UpgradeLevel);
            _toolChargeSessionActive = true;
            _desiredChargePower = clampedPower;
            _chargeTicks = 0;
            _virtualToolChargeHold = clampedPower > 0;
            _holdUseTool = clampedPower > 0;
            Game1.player.BeginUsingTool();
            return true;
        }

        Game1.player.BeginUsingTool();
        return true;
    }

    /// <summary>
    /// Reliably trigger currently equipped tool/weapon in a cardinal facing direction (0=Up,1=Right,2=Down,3=Left).
    /// </summary>
    public bool UseToolInDirection(int direction)
    {
        if (!Context.IsWorldReady || Game1.player == null)
            return false;

        Point cur = Game1.player.TilePoint;
        Point target = direction switch
        {
            0 => new Point(cur.X, cur.Y - 1),
            1 => new Point(cur.X + 1, cur.Y),
            2 => new Point(cur.X, cur.Y + 1),
            3 => new Point(cur.X - 1, cur.Y),
            _ => cur
        };

        FaceDirection(direction);
        return UseToolTowards(target);
    }

    public void StartDirectMove(Point targetTile, Action<bool, string>? onCompleted = null)
    {
        if (!Context.IsWorldReady || Game1.player == null)
        {
            onCompleted?.Invoke(false, "游戏世界尚未就绪");
            return;
        }

        _directMoveTarget = targetTile;
        _directMoveCallback = onCompleted;
        _stuckAnchorPos = Game1.player.Position;
        _stuckTicks = 0;

        if (!Game1.player.running)
            Game1.player.setRunning(true, force: false);
    }

    public void SimulateInput(
        ref bool actionButtonPressed,
        ref bool switchToolButtonPressed,
        ref bool useToolButtonPressed,
        ref bool useToolButtonReleased,
        ref bool addItemToInventoryButtonPressed,
        ref bool cancelButtonPressed,
        ref bool moveUpPressed,
        ref bool moveRightPressed,
        ref bool moveLeftPressed,
        ref bool moveDownPressed,
        ref bool moveUpReleased,
        ref bool moveRightReleased,
        ref bool moveLeftReleased,
        ref bool moveDownReleased,
        ref bool moveUpHeld,
        ref bool moveRightHeld,
        ref bool moveLeftHeld,
        ref bool moveDownHeld)
    {
        var config = _getConfig();
        if (!config.Enabled)
            return;

        // Never fight the user when typing inside the in-game ChatBox or any text input box!
        if (IsWindowActive && ((Game1.chatBox?.isActive() ?? false) || Game1.keyboardDispatcher?.Subscriber != null))
            return;

        bool focused = IsWindowActive;
        if (focused && !HasActiveVirtualInput)
            return;

        actionButtonPressed = _pendingAction;
        switchToolButtonPressed = false;
        addItemToInventoryButtonPressed = false;
        cancelButtonPressed = _pendingCancel;

        useToolButtonPressed = _pendingUseToolPress || (_holdUseTool && !_prevHoldUseTool);
        useToolButtonReleased = _pendingUseToolRelease || (!_holdUseTool && _prevHoldUseTool);

        moveUpPressed = _wantUp && !_prevUp;
        moveRightPressed = _wantRight && !_prevRight;
        moveLeftPressed = _wantLeft && !_prevLeft;
        moveDownPressed = _wantDown && !_prevDown;

        moveUpReleased = !_wantUp && _prevUp;
        moveRightReleased = !_wantRight && _prevRight;
        moveLeftReleased = !_wantLeft && _prevLeft;
        moveDownReleased = !_wantDown && _prevDown;

        moveUpHeld = _wantUp;
        moveRightHeld = _wantRight;
        moveLeftHeld = _wantLeft;
        moveDownHeld = _wantDown;

        _prevUp = _wantUp;
        _prevDown = _wantDown;
        _prevLeft = _wantLeft;
        _prevRight = _wantRight;

        _prevHoldUseTool = _holdUseTool;
        _pendingAction = false;
        _pendingCancel = false;
        _pendingUseToolPress = false;
        _pendingUseToolRelease = false;
    }

    private void UpdateDirectMove()
    {
        if (!_directMoveTarget.HasValue || Game1.player == null)
            return;

        if (Game1.globalFade || Game1.activeClickableMenu != null || !Game1.player.CanMove)
        {
            StopMovement();
            return;
        }

        Point targetTile = _directMoveTarget.Value;
        Point standingPx = Game1.player.StandingPixel;
        int targetPxX = targetTile.X * TileSize + TileSize / 2;
        int targetPxY = targetTile.Y * TileSize + TileSize / 2;

        int dx = targetPxX - standingPx.X;
        int dy = targetPxY - standingPx.Y;

        if (Math.Abs(dx) <= ArrivalDeadzonePx && Math.Abs(dy) <= ArrivalDeadzonePx)
        {
            var cb = _directMoveCallback;
            _directMoveTarget = null;
            _directMoveCallback = null;
            StopMovement();
            cb?.Invoke(true, $"已到达 ({targetTile.X}, {targetTile.Y})");
            return;
        }

        float movedSinceAnchor = Vector2.Distance(Game1.player.Position, _stuckAnchorPos);
        if (movedSinceAnchor >= StuckDistanceThresholdPx)
        {
            _stuckAnchorPos = Game1.player.Position;
            _stuckTicks = 0;
        }
        else
        {
            _stuckTicks++;
            if (_stuckTicks >= StuckTimeoutTicks)
            {
                Point cur = Game1.player.TilePoint;
                var cb = _directMoveCallback;
                _directMoveTarget = null;
                _directMoveCallback = null;
                StopMovement();
                cb?.Invoke(false, $"直线移动卡住于 ({cur.X}, {cur.Y})");
                return;
            }
        }

        SetMovement(
            up: dy < -ArrivalDeadzonePx,
            down: dy > ArrivalDeadzonePx,
            left: dx < -ArrivalDeadzonePx,
            right: dx > ArrivalDeadzonePx);
    }

    private void EnsureSimulatorAttached()
    {
        if (InputSimulatorField == null)
            return;

        var current = InputSimulatorField.GetValue(null) as IInputSimulator;
        if (!ReferenceEquals(current, this))
            InputSimulatorField.SetValue(null, this);
    }

    private void DetachSimulatorIfOwned()
    {
        if (InputSimulatorField == null)
            return;

        var current = InputSimulatorField.GetValue(null) as IInputSimulator;
        if (ReferenceEquals(current, this))
            InputSimulatorField.SetValue(null, null);
    }

    private static Keys GetPrimaryUseToolKey()
    {
        if (Game1.options?.useToolButton != null)
        {
            foreach (var btn in Game1.options.useToolButton)
            {
                if (btn.key != Keys.None)
                    return btn.key;
            }
        }
        return Keys.C;
    }

    private static void Game1_Update_Prefix()
    {
        var inst = _instance;
        if (inst == null)
            return;

        var config = inst._getConfig();
        if (!config.Enabled || !config.DisableBackgroundPause)
            return;

        if (Game1.options != null && Game1.options.pauseWhenOutOfFocus)
            Game1.options.pauseWhenOutOfFocus = false;

        if (GameRunner.instance != null && GameRunner.instance.InactiveSleepTime != TimeSpan.Zero)
            GameRunner.instance.InactiveSleepTime = TimeSpan.Zero;
    }

    private static void InputState_GetKeyboardState_Postfix(ref KeyboardState __result)
    {
        var inst = _instance;
        if (inst == null)
            return;

        var config = inst._getConfig();
        if (!config.Enabled)
            return;

        // While charging FishingRod cast OR charging upgraded WateringCan/Hoe, report useToolButton as held
        // so Stardew's native charge meter progresses smoothly even while unfocused in the background!
        if (inst._virtualFishingCastHold || inst._virtualToolChargeHold)
        {
            __result = new KeyboardState(GetPrimaryUseToolKey());
            return;
        }

        if (config.IsolateUnfocusedInput && !IsWindowActive)
            __result = default;
    }

    private static void InputState_GetMouseState_Postfix(ref MouseState __result)
    {
        var inst = _instance;
        if (inst == null)
            return;

        var config = inst._getConfig();
        if (config.Enabled && config.IsolateUnfocusedInput && !IsWindowActive)
        {
            int scroll = Game1.oldMouseState.ScrollWheelValue;
            __result = new MouseState(
                x: 0,
                y: 0,
                scrollWheel: scroll,
                leftButton: ButtonState.Released,
                middleButton: ButtonState.Released,
                rightButton: ButtonState.Released,
                xButton1: ButtonState.Released,
                xButton2: ButtonState.Released);
        }
    }

    private static void InputState_GetGamePadState_Postfix(ref GamePadState __result)
    {
        var inst = _instance;
        if (inst == null)
            return;

        var config = inst._getConfig();
        if (config.Enabled && config.IsolateUnfocusedInput && !IsWindowActive)
            __result = default;
    }

    private static void FishingRod_TickUpdate_Prefix(FishingRod __instance, Farmer who)
    {
        var inst = _instance;
        if (inst == null || !who.IsLocalPlayer || !inst._virtualFishingCastHold)
            return;

        inst._savedRodOldKbState = Game1.oldKBState;
        inst._swappedKbForRod = true;
        Game1.oldKBState = new KeyboardState(GetPrimaryUseToolKey());
    }

    private static void FishingRod_TickUpdate_Postfix()
    {
        var inst = _instance;
        if (inst == null || !inst._swappedKbForRod)
            return;

        Game1.oldKBState = inst._savedRodOldKbState;
        inst._swappedKbForRod = false;
    }

    private static void BobberBar_Update_Prefix()
    {
        var inst = _instance;
        if (inst == null || !inst._fishingControlActive)
            return;

        inst._savedOldKbState = Game1.oldKBState;
        inst._swappedKbForBobber = true;
        Game1.oldKBState = inst._fishingHoldButton
            ? new KeyboardState(GetPrimaryUseToolKey())
            : default;
    }

    private static void BobberBar_Update_Postfix()
    {
        var inst = _instance;
        if (inst == null || !inst._swappedKbForBobber)
            return;

        Game1.oldKBState = inst._savedOldKbState;
        inst._swappedKbForBobber = false;
    }

    private static void Character_GetToolLocation_Postfix(Character __instance, ref Vector2 __result)
    {
        var inst = _instance;
        if (inst == null || inst._preciseToolTargetPx == null || inst._preciseToolAimExpiryTicks <= 0)
            return;

        if (__instance is not Farmer f || !f.IsLocalPlayer || !f.UsingTool)
            return;

        Vector2 aim = inst._preciseToolTargetPx.Value;
        // Strict legality check: only override when target tile is legitimately within 1 tile of player!
        if (Utility.withinRadiusOfPlayer((int)aim.X, (int)aim.Y, 1, f))
        {
            __result = aim;
        }
    }
}
