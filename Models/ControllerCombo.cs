namespace GDM.Models;

public sealed record ComboActionOption(string Id, string DisplayName);

public static class ComboActionTypes
{
    public const string Buttons = "buttons";
    public const string StopOutput = "stopOutput";
    public const string SwitchType = "switchType";
    public const string SwitchTypeTo = "switchTypeTo";
    public const string SwitchManufacturer = "switchManufacturer";
    public const string PowerOff = "powerOff";
    public const string ShowInfo = "showInfo";
    public const string SwitchProfile = "switchProfile";
    public const string RestoreProfile = "restoreProfile";

    public static IReadOnlyList<ComboActionOption> Options { get; } =
    [
        new(Buttons, "Pulsar controles (mando virtual, teclado o ratón)"),
        new(StopOutput, "Alternar salida virtual (encender/apagar)"),
        new(SwitchType, "Cambiar tipo de mando virtual (siguiente)"),
        new(SwitchTypeTo, "Cambiar a un tipo de mando virtual específico"),
        new(SwitchManufacturer, "Cambiar tipo por fabricante (Sony/Xbox, según ajuste automático)"),
        new(SwitchProfile, "Cambiar a un perfil de remapeo específico (temporal)"),
        new(RestoreProfile, "Restaurar el perfil asignado"),
        new(PowerOff, "Apagar el mando físico"),
        new(ShowInfo, "Mostrar información del mando")
    ];

    public static bool IsSupported(string? actionType) =>
        string.Equals(actionType, Buttons, StringComparison.Ordinal) ||
        string.Equals(actionType, StopOutput, StringComparison.Ordinal) ||
        string.Equals(actionType, SwitchType, StringComparison.Ordinal) ||
        string.Equals(actionType, SwitchTypeTo, StringComparison.Ordinal) ||
        string.Equals(actionType, SwitchManufacturer, StringComparison.Ordinal) ||
        string.Equals(actionType, SwitchProfile, StringComparison.Ordinal) ||
        string.Equals(actionType, RestoreProfile, StringComparison.Ordinal) ||
        string.Equals(actionType, PowerOff, StringComparison.Ordinal) ||
        string.Equals(actionType, ShowInfo, StringComparison.Ordinal);

    public static string Normalize(string? actionType) =>
        IsSupported(actionType) ? actionType! : Buttons;
}

public sealed record ControllerCombo
{
    public Guid ComboId { get; init; }
    public string DisplayName { get; init; } = string.Empty;
    public List<string> Buttons { get; init; } = [];
    public bool RequiresHold { get; init; }
    public int HoldMilliseconds { get; init; }
    public string ActionType { get; init; } = ComboActionTypes.Buttons;
    public List<string> TargetButtons { get; init; } = [];
    /// <summary>Parámetro de la acción (p. ej. tipo de mando virtual para switchTypeTo).</summary>
    public string? ActionParameter { get; init; }
}
