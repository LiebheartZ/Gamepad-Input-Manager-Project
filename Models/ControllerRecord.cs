using System.IO;

namespace GDM.Models;

public sealed record ControllerRecord
{
    public const int CurrentSchemaVersion = 2;

    public int SchemaVersion { get; init; } = CurrentSchemaVersion;
    public Guid ControllerId { get; init; }
    public string DisplayName { get; init; } = string.Empty;
    public ControllerIdentity Identity { get; init; } = new();
    public Guid? ProfileId { get; init; }
    public ControllerProfile? DeviceProfile { get; init; }
    public Dictionary<string, string> ButtonMappingOverrides { get; init; } = [];
    public Dictionary<string, string> AxisMappingOverrides { get; init; } = [];
    public Dictionary<string, double> DeadZoneOverrides { get; init; } = [];
    public ControllerSettings Settings { get; init; } = new();
    public DeviceSettingOverrides SettingOverrides { get; init; } = new();
    /// <summary>
    /// Reglas propias de este mando «programa → perfil»: tienen prioridad
    /// sobre las reglas del ajuste global.
    /// </summary>
    public List<GameProfileRule> GameProfiles { get; init; } = [];
    public DateTimeOffset CreatedAtUtc { get; init; }
    public DateTimeOffset UpdatedAtUtc { get; init; }
}

/// <summary>Regla por mando: usar <see cref="ProfileId"/> mientras el
/// ejecutable <see cref="ExeName"/> esté en primer plano.</summary>
public sealed record GameProfileRule
{
    public string ExeName { get; init; } = string.Empty;
    public Guid ProfileId { get; init; }
}

public static class GameProfileRules
{
    /// <summary>Normaliza el nombre de ejecutable para comparar: solo el
    /// nombre de archivo (sin ruta), en minúsculas y con ".exe" final.</summary>
    public static string NormalizeExeName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        string name = Path.GetFileName(value.Trim().Trim('"'));
        if (name.Length == 0)
        {
            return string.Empty;
        }

        return name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            ? name.ToLowerInvariant()
            : (name + ".exe").ToLowerInvariant();
    }

    public static bool MatchesExe(string ruleExeName, string? foregroundExeName)
    {
        string normalizedRule = NormalizeExeName(ruleExeName);
        string normalizedForeground = NormalizeExeName(foregroundExeName);
        return normalizedRule.Length > 0 &&
               normalizedRule == normalizedForeground;
    }

    public static List<GameProfileRule> Normalize(IEnumerable<GameProfileRule>? rules)
    {
        if (rules is null)
        {
            return [];
        }

        var result = new List<GameProfileRule>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (GameProfileRule rule in rules)
        {
            string exe = NormalizeExeName(rule.ExeName);
            if (exe.Length == 0 || rule.ProfileId == Guid.Empty || !seen.Add(exe))
            {
                continue;
            }

            result.Add(new GameProfileRule { ExeName = exe, ProfileId = rule.ProfileId });
        }

        return result;
    }
}

public sealed record DeviceSettingOverrides
{
    public bool? VibrationEnabled { get; init; }
    public bool? AutoStartVirtualGamepad { get; init; }
    public bool? AutoHidePhysicalGamepad { get; init; }
    public ControllerLedSettings? Led { get; init; }
    public int? PowerOffIdleSeconds { get; init; }
    public int? InputPollIntervalMs { get; init; }
    public bool? MotionEnabled { get; init; }
    public int? MotionPollIntervalMs { get; init; }
    public bool? BatteryAlertEnabled { get; init; }
    public int? BatteryAlertLevel { get; init; }
    public bool? BatteryAlertColorEnabled { get; init; }
    public string? BatteryAlertColor { get; init; }
    public bool? BatteryAlertEffectEnabled { get; init; }
    public string? BatteryAlertEffect { get; init; }
    public bool? BatteryNotifyEnabled { get; init; }
    public bool? BatterySoundEnabled { get; init; }
    public string? ChargingLedEffect { get; init; }
    public int? LedUpdateIntervalMs { get; init; }
    public bool? IgnoreExternalColorSignals { get; init; }
    public string? VirtualGamepadType { get; init; }
    public bool? RestartPhysicalDeviceOnVirtualStart { get; init; }
    public bool? ProfileLoadVibrationEnabled { get; init; }
}

public sealed record ControllerIdentity
{
    public string? Manufacturer { get; init; }
    public string? Model { get; init; }
    public string? BluetoothMac { get; init; }
    public string? SdlGuid { get; init; }
    public IReadOnlyList<ControllerIdentityEvidence> Evidence { get; init; } = [];
}

public sealed record ControllerSettings
{
    public bool VibrationEnabled { get; init; } = true;
    public bool AutoStartVirtualGamepad { get; init; }
    public bool AutoHidePhysicalGamepad { get; init; }
    public ControllerLedSettings Led { get; init; } = ControllerLedSettings.Default;
    public int PowerOffIdleSeconds { get; init; }
    public int InputPollIntervalMs { get; init; }
    public bool MotionEnabled { get; init; } = true;
    public int MotionPollIntervalMs { get; init; }
    public bool MotionCalibrated { get; init; }
    public double MotionGyroBiasPitchRadS { get; init; }
    public double MotionGyroBiasYawRadS { get; init; }
    public double MotionGyroBiasRollRadS { get; init; }
    public bool MotionInvertGyroPitch { get; init; }
    public bool MotionInvertGyroYaw { get; init; }
    public bool MotionInvertGyroRoll { get; init; }
    public bool BatteryAlertEnabled { get; init; }
    public int BatteryAlertLevel { get; init; } = (int)GamepadBatteryLevel.Low;
    public bool BatteryAlertColorEnabled { get; init; }
    public string BatteryAlertColor { get; init; } = "FF453A";
    public bool BatteryAlertEffectEnabled { get; init; }
    public string BatteryAlertEffect { get; init; } = BatteryAlertEffects.Blink;
    public bool BatteryNotifyEnabled { get; init; } = true;
    public bool BatterySoundEnabled { get; init; }
    public string ChargingLedEffect { get; init; } = ChargingLedEffects.None;
    public int LedUpdateIntervalMs { get; init; } = LedUpdateIntervals.DefaultMs;
    public bool IgnoreExternalColorSignals { get; init; }
    public bool RestartPhysicalDeviceOnVirtualStart { get; init; }
    public bool ProfileLoadVibrationEnabled { get; init; }
    // Tipo de mando virtual que resuelve «Automático» según el fabricante
    // del mando físico. Solo se editan en el ajuste global.
    public string AutoVirtualTypeSony { get; init; } = VirtualGamepadTypes.DualShock4;
    public string AutoVirtualTypeMicrosoft { get; init; } = VirtualGamepadTypes.Xbox360;
    public string AutoVirtualTypeOther { get; init; } = VirtualGamepadTypes.Xbox360;
}

public static class BatteryAlertLevels
{
    public const int MinLevel = (int)GamepadBatteryLevel.Empty;
    public const int MaxLevel = (int)GamepadBatteryLevel.Medium;

    public static int Normalize(int level) => Math.Clamp(level, MinLevel, MaxLevel);
}

public static class BatteryAlertEffects
{
    public const string Blink = "blink";
    public const string Fade = "fade";

    public static bool IsSupported(string? value) => value is Blink or Fade;

    public static string Normalize(string? value) => value is Fade ? Fade : Blink;
}

public static class ChargingLedEffects
{
    public const string None = "none";
    public const string Blink = "blink";
    public const string Fade = "fade";

    public static bool IsSupported(string? value) => value is None or Blink or Fade;

    public static string Normalize(string? value) => value switch
    {
        Blink => Blink,
        Fade => Fade,
        _ => None
    };
}

/// <summary>
/// Intervalo de actualización de los efectos de LED (parpadeo/desvanecido
/// de batería y carga). 10 ms es el ritmo que usan las consolas/herramientas
/// de referencia para transiciones suaves del lightbar.
/// </summary>
public static class LedUpdateIntervals
{
    public const int DefaultMs = 90;
    public const int MinMs = 10;
    public const int MaxMs = 500;

    public static int Normalize(int value) => Math.Clamp(value, MinMs, MaxMs);
}

public static class ControllerPowerOff
{
    public const int MinIdleSeconds = 60;
    public const int MaxIdleSeconds = 7200;

    public static int Normalize(int seconds) =>
        seconds <= 0 ? 0 : Math.Clamp(seconds, MinIdleSeconds, MaxIdleSeconds);
}

public sealed record ControllerIdentityEvidence
{
    public string Source { get; init; } = string.Empty;
    public string Kind { get; init; } = string.Empty;
    public string Value { get; init; } = string.Empty;
}

public static class ControllerLedModes
{
    public const string Off = "off";
    public const string Player = "player";
    public const string Manual = "manual";
    public const string VirtualOutput = "virtual";

    public static bool IsSupported(string? value) =>
        value is Off or Player or Manual or VirtualOutput;

    public static string Normalize(string? value) =>
        value is Player or Manual or VirtualOutput ? value : Off;
}

public enum SonyControllerLedKind
{
    None,
    DualShock4,
    DualSense
}

public static class SonyControllerLedSupport
{
    public static bool TryGetKind(ushort? vendorId, ushort? productId, out SonyControllerLedKind kind)
    {
        kind = vendorId == 0x054C && productId is 0x05C4 or 0x09CC
            ? SonyControllerLedKind.DualShock4
            : vendorId == 0x054C && productId is 0x0CE6 or 0x0DF2
                ? SonyControllerLedKind.DualSense
                : SonyControllerLedKind.None;
        return kind != SonyControllerLedKind.None;
    }

    public static string Describe(SonyControllerLedKind kind) => kind switch
    {
        SonyControllerLedKind.DualShock4 => "DualShock 4",
        SonyControllerLedKind.DualSense => "DualSense",
        _ => "sin soporte de LED"
    };
}

public sealed record ControllerLedSettings
{
    public const int MinBrightness = 0;
    public const int MaxBrightness = 255;
    public const int MinPlayerNumber = 1;
    public const int MaxPlayerNumber = 4;

    public static ControllerLedSettings Default { get; } = new()
    {
        PlayerColors = DefaultPlayerColors()
    };

    public string Mode { get; init; } = ControllerLedModes.Off;
    public string? ManualColor { get; init; }
    /// <summary>Color del LED cuando el modo es «Según mando virtual» y la salida está detenida.</summary>
    public string? VirtualOffColor { get; init; }
    public int Brightness { get; init; } = 200;
    public int PlayerNumber { get; init; } = 1;
    public Dictionary<int, string> PlayerColors { get; init; } = [];

    public static Dictionary<int, string> DefaultPlayerColors() => new()
    {
        [1] = "1565C0",
        [2] = "C62828",
        [3] = "2E7D32",
        [4] = "AD1457"
    };

    public static ControllerLedSettings Normalize(ControllerLedSettings? settings)
    {
        settings ??= Default;
        string mode = ControllerLedModes.Normalize(settings.Mode);
        string? manualColor = ControllerLedColor.NormalizeHex(settings.ManualColor) ?? "FFFFFF";
        var playerColors = new Dictionary<int, string>();
        foreach ((int player, string? hex) in settings.PlayerColors ?? [])
        {
            if (player is >= MinPlayerNumber and <= MaxPlayerNumber &&
                ControllerLedColor.NormalizeHex(hex) is { } validHex)
            {
                playerColors[player] = validHex;
            }
        }

        foreach ((int player, string hex) in DefaultPlayerColors())
        {
            playerColors.TryAdd(player, hex);
        }

        return new ControllerLedSettings
        {
            Mode = mode,
            ManualColor = manualColor,
            VirtualOffColor = ControllerLedColor.NormalizeHex(settings.VirtualOffColor),
            Brightness = Math.Clamp(settings.Brightness, MinBrightness, MaxBrightness),
            PlayerNumber = Math.Clamp(settings.PlayerNumber, MinPlayerNumber, MaxPlayerNumber),
            PlayerColors = playerColors
        };
    }
}

public static class ControllerLedColor
{
    public static string? NormalizeHex(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        string trimmed = value.Trim().TrimStart('#');
        return trimmed.Length == 6 &&
               trimmed.All(Uri.IsHexDigit)
            ? trimmed.ToUpperInvariant()
            : null;
    }

    public static bool TryParse(string? hex, out byte red, out byte green, out byte blue)
    {
        red = green = blue = 0;
        string? normalized = NormalizeHex(hex);
        if (normalized is null)
        {
            return false;
        }

        red = Convert.ToByte(normalized[..2], 16);
        green = Convert.ToByte(normalized.Substring(2, 2), 16);
        blue = Convert.ToByte(normalized[4..], 16);
        return true;
    }

    public static string ToHex(byte red, byte green, byte blue) =>
        $"{red:X2}{green:X2}{blue:X2}";

    public static string ToHex(System.Drawing.Color color) =>
        ToHex(color.R, color.G, color.B);
}
