using System.Globalization;

namespace GDM.Models;

public sealed record VirtualGamepadTypeOption(string Id, string DisplayName);

public enum VirtualGamepadManufacturer
{
    Unknown = 0,
    Sony = 1,
    Microsoft = 2,
    Other = 3
}

public static class VirtualGamepadTypes
{
    public const string Xbox360 = "xbox360";
    public const string XboxOne = "xboxOne";
    public const string XboxSeries = "xboxSeries";
    public const string DualShock4 = "dualshock4";
    public const string DualSense = "dualSense";
    // Alias legacy: la build 323 persistió temporalmente este identificador.
    private const string DualShock4CamelCaseAlias = "dualShock4";
    public const string Auto = "auto";
    public const string Default = Xbox360;

    // Orden del ciclo que usa el combo de cambio de tipo.
    private static readonly string[] TypeCycle =
    [
        Xbox360,
        XboxOne,
        XboxSeries,
        DualShock4,
        DualSense
    ];

    public static IReadOnlyList<VirtualGamepadTypeOption> Options { get; } =
    [
        new(Auto, "Automático"),
        new(Xbox360, "Xbox 360"),
        new(XboxOne, "Xbox One"),
        new(XboxSeries, "Xbox Series"),
        new(DualShock4, "DualShock 4"),
        new(DualSense, "DualSense")
    ];

    public static IReadOnlyList<VirtualGamepadTypeOption> ConcreteOptions { get; } =
        [.. Options.Where(option => IsSupported(option.Id))];

    public static bool IsSupported(string? type) =>
        string.Equals(type, Xbox360, StringComparison.Ordinal) ||
        string.Equals(type, XboxOne, StringComparison.Ordinal) ||
        string.Equals(type, XboxSeries, StringComparison.Ordinal) ||
        IsDualShock4(type) ||
        string.Equals(type, DualSense, StringComparison.Ordinal);

    private static bool IsDualShock4(string? type) =>
        string.Equals(type, DualShock4, StringComparison.Ordinal) ||
        string.Equals(type, DualShock4CamelCaseAlias, StringComparison.Ordinal);

    public static bool IsAuto(string? type) =>
        string.Equals(type, Auto, StringComparison.Ordinal);

    public static bool IsSony(string? type) =>
        IsDualShock4(type) ||
        string.Equals(type, DualSense, StringComparison.Ordinal);

    public static bool IsXbox(string? type) =>
        string.Equals(type, Xbox360, StringComparison.Ordinal) ||
        string.Equals(type, XboxOne, StringComparison.Ordinal) ||
        string.Equals(type, XboxSeries, StringComparison.Ordinal);

    public static string Normalize(string? type) =>
        IsDualShock4(type) ? DualShock4 :
        IsSupported(type) ? type! : Default;

    public static string NormalizeConfigured(string? type, string fallback) =>
        IsDualShock4(type) ? DualShock4 :
        IsSupported(type) ? type! : fallback;

    public static string Other(string type)
    {
        string normalized = Normalize(type);
        int index = Array.IndexOf(TypeCycle, normalized);
        return TypeCycle[(index + 1) % TypeCycle.Length];
    }

    public static string DisplayName(string? type) => type switch
    {
        Xbox360 => "Xbox 360",
        XboxOne => "Xbox One",
        XboxSeries => "Xbox Series",
        DualShock4 => "DualShock 4",
        DualShock4CamelCaseAlias => "DualShock 4",
        DualSense => "DualSense",
        Auto => "Automático",
        _ => "Desconocido"
    };

    public static VirtualGamepadManufacturer InferManufacturerFamily(ControllerRecord? record)
    {
        if (record?.Identity is null)
        {
            return VirtualGamepadManufacturer.Unknown;
        }

        if (record.Identity.Evidence is { } evidence && TryGetVendorId(evidence, out ushort vendorId))
        {
            return vendorId switch
            {
                0x054C => VirtualGamepadManufacturer.Sony,
                0x045E => VirtualGamepadManufacturer.Microsoft,
                _ => VirtualGamepadManufacturer.Other
            };
        }

        return InferManufacturerFromName(
            $"{record.Identity.Model} {record.Identity.Manufacturer} {record.DisplayName}");
    }

    public static VirtualGamepadManufacturer InferManufacturerFamily(ConnectedGamepad? device)
    {
        if (device is null)
        {
            return VirtualGamepadManufacturer.Unknown;
        }

        if (device.VendorId == 0x054C)
        {
            return VirtualGamepadManufacturer.Sony;
        }

        if (device.VendorId == 0x045E)
        {
            return VirtualGamepadManufacturer.Microsoft;
        }

        if (device.VendorId is not null)
        {
            return VirtualGamepadManufacturer.Other;
        }

        return InferManufacturerFromName(device.Name);
    }

    private static VirtualGamepadManufacturer InferManufacturerFromName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return VirtualGamepadManufacturer.Unknown;
        }

        if (name.Contains("sony", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("playstation", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("dualshock", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("dualsense", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("ps4", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("ps5", StringComparison.OrdinalIgnoreCase))
        {
            return VirtualGamepadManufacturer.Sony;
        }

        if (name.Contains("xbox", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("microsoft", StringComparison.OrdinalIgnoreCase))
        {
            return VirtualGamepadManufacturer.Microsoft;
        }

        return VirtualGamepadManufacturer.Other;
    }

    public static string? InferFromController(ControllerRecord? record)
    {
        if (record is null)
        {
            return null;
        }

        if (record?.Identity?.Evidence is { } evidence &&
            TryGetVendorId(evidence, out ushort vendorId))
        {
            if (vendorId == 0x045E)
            {
                return Xbox360;
            }

            if (vendorId == 0x054C)
            {
                return DualShock4;
            }
        }

        return InferFromName($"{record?.Identity?.Model} {record?.DisplayName}");
    }

    public static string? InferFromConnectedGamepad(ConnectedGamepad? device)
    {
        if (device is null)
        {
            return null;
        }

        if (device.VendorId == 0x045E)
        {
            return Xbox360;
        }

        if (device.VendorId == 0x054C)
        {
            return DualShock4;
        }

        return InferFromName(device.Name);
    }

    private static string? InferFromName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        if (name.Contains("xbox", StringComparison.OrdinalIgnoreCase))
        {
            return Xbox360;
        }

        if (name.Contains("sony", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("dualshock", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("dualsense", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("ps4", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("ps5", StringComparison.OrdinalIgnoreCase))
        {
            return DualShock4;
        }

        return null;
    }

    private static bool TryGetVendorId(IReadOnlyList<ControllerIdentityEvidence> evidence, out ushort vendorId)
    {
        vendorId = 0;
        string? value = evidence
            .FirstOrDefault(item =>
                item.Source == "SDL2" && item.Kind == "VendorId")
            ?.Value;
        return value is not null &&
            ushort.TryParse(value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out vendorId);
    }

    /// <summary>
    /// Strings USB que debe reportar el dispositivo virtual para que Windows
    /// lo muestre como el mando real equivalente en «Dispositivos de juego».
    /// El nombre visible procede del deviceDescription HID; el productString
    /// reproduce el iProduct real del hardware.
    /// </summary>
    public static VirtualDeviceStrings? UsbStringsFor(string type) =>
        Normalize(type) switch
        {
            Xbox360 => new VirtualDeviceStrings(
                "Controller (XBOX 360 For Windows)",
                "Controller (XBOX 360 For Windows)",
                "©Microsoft Corporation"),
            XboxOne => new VirtualDeviceStrings(
                "Controller",
                "Controller (Xbox One for Windows)",
                "Microsoft"),
            XboxSeries => new VirtualDeviceStrings(
                "Controller",
                "Xbox Series Controller",
                "Microsoft"),
            _ => null
        };

    public static string HidMaestroProfileId(string type)
    {
        type = Normalize(type);
        if (!IsSupported(type))
        {
            throw new ArgumentOutOfRangeException(
                nameof(type),
                type,
                "Tipo de mando virtual no compatible.");
        }

        return type switch
        {
            Xbox360 => "xbox-360-wired",
            XboxOne => "xbox-one-s",
            XboxSeries => "xbox-series-xs",
            DualShock4 => "dualshock-4-v2",
            DualSense => "dualsense",
            _ => throw new ArgumentOutOfRangeException(nameof(type), type, null)
        };
    }
}

/// <summary>
/// Strings USB que el dispositivo virtual debe reportar para imitar el
/// hardware real: productString (iProduct), deviceDescription (nombre que
/// muestra Windows) y manufacturerString.
/// </summary>
public readonly record struct VirtualDeviceStrings(
    string ProductString,
    string DeviceDescription,
    string ManufacturerString);
