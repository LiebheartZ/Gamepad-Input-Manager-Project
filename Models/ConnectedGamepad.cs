namespace GDM.Models;

public sealed record ConnectedGamepad
{
    public required string DeviceKey { get; init; }
    public required string Name { get; init; }
    public ushort? VendorId { get; init; }
    public ushort? ProductId { get; init; }
    public string? SerialNumber { get; init; }
    public string? DevicePath { get; init; }
    public string? SdlGuid { get; init; }
    public int PhysicalAxisCount { get; init; }
    public int PhysicalButtonCount { get; init; }
    public bool HasStandardMapping { get; init; }
    public bool IsRedundantInterface { get; init; }
    public bool IsHiddenByGdm { get; init; }
    public bool IsVirtualGamepad { get; init; }
    public GamepadConnectionTransport ConnectionTransport { get; init; } = GamepadConnectionTransport.Unknown;
    public GamepadBatteryLevel BatteryLevel { get; init; } = GamepadBatteryLevel.Unknown;
    public int? BatteryPercent { get; init; }
    public bool BatteryCharging { get; init; }
    /// <summary>
    /// true mientras el sondeo de batería no ha producido un nivel fiable
    /// (sin datos o lecturas espurias de 0 %). La UI muestra «analizando».
    /// </summary>
    public bool BatteryPending { get; init; }
    public string? VirtualLabel => IsVirtualGamepad ? "Mando virtual" : null;
    public string? ConnectionTransportText => ConnectionTransport switch
    {
        GamepadConnectionTransport.Usb => "USB",
        GamepadConnectionTransport.Bluetooth => "Bluetooth",
        _ => null
    };

    public string BatteryInfoText
    {
        get
        {
            string? transport = ConnectionTransportText;
            if (BatteryPending)
            {
                return transport is null
                    ? "Batería: analizando…"
                    : $"Batería: analizando… · {transport}";
            }

            if (BatteryPercent is int percent)
            {
                string core = BatteryCharging
                    ? $"cargando {percent}%"
                    : BatteryLevel == GamepadBatteryLevel.Wired
                        ? "con cable"
                        : $"{percent}%";
                return transport is null
                    ? $"Batería: {core}"
                    : $"Batería: {core} · {transport}";
            }

            string levelText = BatteryLevel switch
            {
                GamepadBatteryLevel.Empty => "vacía",
                GamepadBatteryLevel.Low => "baja",
                GamepadBatteryLevel.Medium => "media",
                GamepadBatteryLevel.Full => "llena",
                GamepadBatteryLevel.Charging => "cargando",
                GamepadBatteryLevel.Wired => "con cable",
                _ => "sin datos"
            };
            if (BatteryLevel == GamepadBatteryLevel.Unknown && transport is null)
            {
                return "Batería: sin datos";
            }

            return transport is null
                ? $"Batería: {levelText}"
                : $"Batería: {levelText} · {transport}";
        }
    }

    public bool HasBatteryInfo =>
        BatteryPending ||
        BatteryLevel != GamepadBatteryLevel.Unknown ||
        BatteryPercent is not null ||
        ConnectionTransportText is not null;

    public static string BatteryLevelDisplayName(GamepadBatteryLevel level) => level switch
    {
        GamepadBatteryLevel.Empty => "Vacío",
        GamepadBatteryLevel.Low => "Baja",
        GamepadBatteryLevel.Medium => "Media",
        GamepadBatteryLevel.Full => "Llena",
        GamepadBatteryLevel.Charging => "Cargando",
        GamepadBatteryLevel.Wired => "Con cable",
        _ => "Desconocido"
    };
    public string HardwareIdLabel =>
        VendorId is ushort vendorId && ProductId is ushort productId
            ? $"VID: {vendorId:X4} · PID: {productId:X4}"
            : "Identificadores de hardware no disponibles";

    /// <summary>
    /// Nombre del fabricante según el VID USB; si se desconoce se muestran
    /// los identificadores de hardware.
    /// </summary>
    public string ManufacturerLabel
    {
        get
        {
            if (VendorId is ushort vendorId)
            {
                string? name = vendorId switch
                {
                    0x045E => "Microsoft",
                    0x054C => "Sony",
                    0x057E => "Nintendo",
                    0x046D => "Logitech",
                    0x28DE => "Valve",
                    0x2DC8 => "8BitDo",
                    0x2E95 => "8BitDo",
                    0x0F0D => "Hori",
                    0x20D6 => "PowerA",
                    0x1532 => "Razer",
                    0x1949 => "HyperX",
                    0x1A34 => "8BitDo",
                    _ => null
                };
                if (name is not null)
                {
                    return name;
                }
            }

            return HardwareIdLabel;
        }
    }

    /// <summary>
    /// Determina si dos instancias SDL corresponden al mismo mando físico,
    /// aunque la clave de dispositivo haya cambiado tras una reconexión.
    /// </summary>
    public bool IsSamePhysicalDeviceAs(ConnectedGamepad other)
    {
        if (!string.IsNullOrWhiteSpace(DevicePath) &&
            string.Equals(DevicePath, other.DevicePath, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(SerialNumber) &&
            !string.IsNullOrWhiteSpace(other.SerialNumber))
        {
            return string.Equals(SerialNumber, other.SerialNumber, StringComparison.Ordinal) &&
                VendorId == other.VendorId &&
                ProductId == other.ProductId;
        }

        return string.IsNullOrWhiteSpace(SerialNumber) &&
            string.IsNullOrWhiteSpace(other.SerialNumber) &&
            VendorId is not null &&
            VendorId == other.VendorId &&
            ProductId is not null &&
            ProductId == other.ProductId &&
            string.Equals(Name, other.Name, StringComparison.Ordinal);
    }
}
