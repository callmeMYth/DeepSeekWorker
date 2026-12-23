using System.Collections;
using System.Reflection;
using Microsoft.Xna.Framework;
using StardewModdingAPI;

namespace DeepSeekWorker.Skills;

/// <summary>
/// Safe reflection bridge to the installed BlastFishing mod ("Liuwulin.BlastFishing") with zero hard assembly dependency:
/// - Invokes BlastFishing's native TryThrowExplosive(Vector2 waterTile) so water mines consume normally,
///   sync multiplayer throw/blast visuals, follow the user's BlastFishing config, and grant XP legitimately.
/// - Reads live WaterMinePrice and active Explosives/FishFlights queues so BlastFishSkill knows
///   exactly when detonation and fish rain have finished landing!
/// </summary>
public static class BlastFishingBridge
{
    public const string BlastFishingUniqueId = "Liuwulin.BlastFishing";
    public const string WaterMineItemId = "Liuwulin.BlastFishing.WaterMine";
    public const string WaterMineQualifiedId = "(O)Liuwulin.BlastFishing.WaterMine";
    public const int DefaultWaterMinePrice = 250;

    private static object? _modInstance;
    private static MethodInfo? _tryThrowMethod;
    private static FieldInfo? _screenField;
    private static FieldInfo? _configField;
    private static PropertyInfo? _priceProp;
    private static PropertyInfo? _maxThrowProp;
    private static PropertyInfo? _fuseProp;

    public static bool IsInstalled => _modInstance != null && _tryThrowMethod != null;

    public static void Initialize(IModRegistry modRegistry, IMonitor monitor)
    {
        _modInstance = null;
        _tryThrowMethod = null;
        _screenField = null;
        _configField = null;
        _priceProp = null;
        _maxThrowProp = null;
        _fuseProp = null;

        IModInfo? modInfo = modRegistry.Get(BlastFishingUniqueId);
        if (modInfo == null)
        {
            monitor.Log("[BlastFishingBridge] BlastFishing mod not detected; blast-fishing skill will remain standby.", LogLevel.Trace);
            return;
        }

        try
        {
            // SMAPI's internal ModMetadata implements IModInfo and exposes the live IMod instance via "Mod" property
            PropertyInfo? modProp = modInfo.GetType().GetProperty("Mod", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            object? instance = modProp?.GetValue(modInfo);
            if (instance == null)
            {
                monitor.Log("[BlastFishingBridge] Found BlastFishing metadata but could not obtain live Mod instance.", LogLevel.Warn);
                return;
            }

            Type modType = instance.GetType();
            const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

            MethodInfo? throwMethod = modType.GetMethod("TryThrowExplosive", flags, null, new[] { typeof(Vector2) }, null);
            if (throwMethod == null)
            {
                monitor.Log("[BlastFishingBridge] BlastFishing.ModEntry.TryThrowExplosive(Vector2) not found.", LogLevel.Warn);
                return;
            }

            _modInstance = instance;
            _tryThrowMethod = throwMethod;
            _screenField = modType.GetField("screen", flags);
            _configField = modType.GetField("config", flags);

            object? cfgObj = _configField?.GetValue(instance);
            if (cfgObj != null)
            {
                Type cfgType = cfgObj.GetType();
                _priceProp = cfgType.GetProperty("WaterMinePrice", flags);
                _maxThrowProp = cfgType.GetProperty("MaxThrowTiles", flags);
                _fuseProp = cfgType.GetProperty("FuseSeconds", flags);
            }

            monitor.Log(
                $"[BlastFishingBridge] Hooked BlastFishing v{modInfo.Manifest.Version} successfully! WaterMinePrice={GetWaterMinePrice()}g, Fuse={GetFuseSeconds():0.0}s, MaxThrow={GetMaxThrowTiles()}.",
                LogLevel.Info);
        }
        catch (Exception ex)
        {
            monitor.Log($"[BlastFishingBridge] Reflection init failed: {ex.Message}", LogLevel.Warn);
        }
    }

    public static int GetWaterMinePrice()
    {
        try
        {
            if (_modInstance != null && _configField != null && _priceProp != null)
            {
                object? cfg = _configField.GetValue(_modInstance);
                if (cfg != null && _priceProp.GetValue(cfg) is int p && p >= 0)
                    return p;
            }
        }
        catch
        {
            // Fallback below
        }
        return DefaultWaterMinePrice;
    }

    public static int GetMaxThrowTiles()
    {
        try
        {
            if (_modInstance != null && _configField != null && _maxThrowProp != null)
            {
                object? cfg = _configField.GetValue(_modInstance);
                if (cfg != null && _maxThrowProp.GetValue(cfg) is int m && m >= 1)
                    return m;
            }
        }
        catch
        {
            // Fallback below
        }
        return 12;
    }

    public static float GetFuseSeconds()
    {
        try
        {
            if (_modInstance != null && _configField != null && _fuseProp != null)
            {
                object? cfg = _configField.GetValue(_modInstance);
                if (cfg != null && _fuseProp.GetValue(cfg) is float f && f > 0f)
                    return f;
            }
        }
        catch
        {
            // Fallback below
        }
        return 2.0f;
    }

    /// <summary>
    /// Calls BlastFishing's native TryThrowExplosive(waterTile) while the player is holding a Water Mine.
    /// </summary>
    public static bool TryThrowWaterMine(Vector2 waterTile, IMonitor monitor)
    {
        if (_modInstance == null || _tryThrowMethod == null)
            return false;

        try
        {
            object? result = _tryThrowMethod.Invoke(_modInstance, new object[] { waterTile });
            return result is bool ok && ok;
        }
        catch (Exception ex)
        {
            monitor.Log($"[BlastFishingBridge] TryThrowExplosive failed: {ex.Message}", LogLevel.Warn);
            return false;
        }
    }

    /// <summary>
    /// Returns true if BlastFishing currently has any active thrown water mines awaiting detonation
    /// OR fish-rain projectiles still flying in mid-air before landing on ground.
    /// </summary>
    public static bool HasActiveBlastOrFishRain()
    {
        if (_modInstance == null || _screenField == null)
            return false;

        try
        {
            object? perScreen = _screenField.GetValue(_modInstance);
            if (perScreen == null)
                return false;

            PropertyInfo? valProp = perScreen.GetType().GetProperty("Value", BindingFlags.Public | BindingFlags.Instance);
            object? state = valProp?.GetValue(perScreen);
            if (state == null)
                return false;

            const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
            Type stType = state.GetType();

            if (stType.GetField("Explosives", flags)?.GetValue(state) is ICollection explosives && explosives.Count > 0)
                return true;

            if (stType.GetField("FishFlights", flags)?.GetValue(state) is ICollection flights && flights.Count > 0)
                return true;

            return false;
        }
        catch
        {
            return false;
        }
    }
}
