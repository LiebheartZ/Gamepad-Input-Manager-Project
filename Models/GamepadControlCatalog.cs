namespace GDM.Models;

public sealed record GamepadControlOption(string Id, string DisplayName, string? InputName = null);

public static class GamepadControlCatalog
{
    public static GamepadControlOption NoButtonTarget { get; } = new("none", "Ninguno");

    public static IReadOnlyList<GamepadControlOption> Buttons { get; } =
    [
        new("south", "A / Cruz", "A / Cruz"),
        new("east", "B / Círculo", "B / Círculo"),
        new("west", "X / Cuadrado", "X / Cuadrado"),
        new("north", "Y / Triángulo", "Y / Triángulo"),
        new("leftBumper", "Hombro izquierdo", "Hombro izq."),
        new("rightBumper", "Hombro derecho", "Hombro der."),
        new("back", "Atrás / Share", "Atrás / Share"),
        new("start", "Inicio / Options", "Inicio / Options"),
        new("guide", "Guía / PS", "Guía / PS"),
        new("leftStick", "L3", "Stick izq. (L3)"),
        new("rightStick", "R3", "Stick der. (R3)"),
        new("touchpad", "Panel táctil", "Panel táctil (clic)"),
        new("misc1", "Botón extra", "Botón extra (Misc 1)"),
        new("mic", "Micrófono", "Micrófono"),
        new("share", "Share", "Share"),
        new("paddle1", "Pala 1", "Pala 1"),
        new("paddle2", "Pala 2", "Pala 2"),
        new("paddle3", "Pala 3", "Pala 3"),
        new("paddle4", "Pala 4", "Pala 4"),
        new("dpadUp", "Cruceta arriba", "Cruceta arriba"),
        new("dpadDown", "Cruceta abajo", "Cruceta abajo"),
        new("dpadLeft", "Cruceta izquierda", "Cruceta izquierda"),
        new("dpadRight", "Cruceta derecha", "Cruceta derecha")
    ];

    public static IReadOnlyList<GamepadControlOption> ButtonTargets { get; } =
        [NoButtonTarget, .. Buttons];

    private static readonly HashSet<string> XboxUnsupportedTargets = new(StringComparer.Ordinal)
    {
        "touchpad", "misc1", "mic", "paddle1", "paddle2", "paddle3", "paddle4", "share"
    };

    private static readonly HashSet<string> SonyUnsupportedTargets = new(StringComparer.Ordinal)
    {
        "misc1", "mic", "paddle1", "paddle2", "paddle3", "paddle4", "share"
    };

    public static IReadOnlyList<GamepadControlOption> GetButtonTargetsFor(string? virtualGamepadType) =>
        [.. ButtonTargets.Where(option => IsButtonTargetSupported(option.Id, virtualGamepadType))];

    public static bool IsButtonTargetSupported(string targetId, string? virtualGamepadType)
    {
        if (targetId == NoButtonTarget.Id || virtualGamepadType is null)
        {
            return true;
        }

        HashSet<string>? unsupported = virtualGamepadType switch
        {
            VirtualGamepadTypes.Xbox360 or
            VirtualGamepadTypes.XboxOne or
            VirtualGamepadTypes.XboxSeries => XboxUnsupportedTargets,
            VirtualGamepadTypes.DualShock4 or
            VirtualGamepadTypes.DualSense => SonyUnsupportedTargets,
            _ => null
        };
        return unsupported?.Contains(targetId) != true;
    }

    public static IReadOnlyList<GamepadControlOption> Axes { get; } =
    [
        new("leftX", "Stick izquierdo X", "Stick izq. X"),
        new("leftY", "Stick izquierdo Y", "Stick izq. Y"),
        new("rightX", "Stick derecho X", "Stick der. X"),
        new("rightY", "Stick derecho Y", "Stick der. Y"),
        new("leftTrigger", "Gatillo izquierdo", "Gatillo izq."),
        new("rightTrigger", "Gatillo derecho", "Gatillo der.")
    ];

    public static IReadOnlyList<GamepadControlOption> AxisTargets { get; } =
        [NoButtonTarget, .. Axes];

    /// <summary>Targets de botón completos: mando virtual + teclado/ratón inyectados.</summary>
    public static IReadOnlyList<GamepadControlOption> AllButtonTargetsFor(string? virtualGamepadType) =>
        [.. GetButtonTargetsFor(virtualGamepadType),
           .. InjectedControlCatalog.ButtonOptions.Where(o => o.Id != MouseMoveXIdConst && o.Id != MouseMoveYIdConst)
               .Select(o => new GamepadControlOption(o.Id, o.DisplayName))];

    private const string MouseMoveXIdConst = InjectedControlCatalog.MouseMoveXId;
    private const string MouseMoveYIdConst = InjectedControlCatalog.MouseMoveYId;

    /// <summary>Targets de eje completos: ejes de mando + movimiento del ratón.</summary>
    public static IReadOnlyList<GamepadControlOption> AllAxisTargets { get; } =
        [.. AxisTargets,
           .. InjectedControlCatalog.AxisOptions.Select(o => new GamepadControlOption(o.Id, o.DisplayName))];

    /// <summary>
    /// Umbral (0..1) a partir del cual una dirección de eje cuenta como
    /// «pulsada» para las fuentes direccionales.
    /// </summary>
    public const double DirectionalAxisThreshold = 0.5;

    /// <summary>
    /// Direcciones de eje como fuentes digitales independientes: cada sentido
    /// de los sticks y la pulsación de los gatillos puede remapearse por
    /// separado a cualquier destino.
    /// </summary>
    public static IReadOnlyList<GamepadControlOption> DirectionalAxisButtons { get; } =
    [
        new("dir:leftX:pos", "Stick izq. X →", "Stick izq. X"),
        new("dir:leftX:neg", "Stick izq. X ←", "Stick izq. X"),
        new("dir:leftY:pos", "Stick izq. Y ↓", "Stick izq. Y"),
        new("dir:leftY:neg", "Stick izq. Y ↑", "Stick izq. Y"),
        new("dir:rightX:pos", "Stick der. X →", "Stick der. X"),
        new("dir:rightX:neg", "Stick der. X ←", "Stick der. X"),
        new("dir:rightY:pos", "Stick der. Y ↓", "Stick der. Y"),
        new("dir:rightY:neg", "Stick der. Y ↑", "Stick der. Y"),
        new("dir:leftTrigger:pos", "Gatillo izq. pulsado", "Gatillo izq."),
        new("dir:rightTrigger:pos", "Gatillo der. pulsado", "Gatillo der.")
    ];

    /// <summary>Botones físicos + direcciones de eje: todas las fuentes digitales.</summary>
    public static IReadOnlyList<GamepadControlOption> AllButtonSources { get; } =
        [.. Buttons, .. DirectionalAxisButtons];

    public static bool IsDirectionalAxisSource(string? id) =>
        id is not null && id.StartsWith("dir:", StringComparison.Ordinal);

    /// <summary>Descompone «dir:&lt;eje&gt;:&lt;pos|neg&gt;» en id de eje y signo.</summary>
    public static bool TryParseDirectionalAxisSource(string id, out string axisId, out int sign)
    {
        axisId = string.Empty;
        sign = 0;
        if (!IsDirectionalAxisSource(id))
        {
            return false;
        }

        string[] parts = id.Split(':');
        if (parts.Length != 3 || !Axes.Any(axis => axis.Id == parts[1]))
        {
            return false;
        }

        axisId = parts[1];
        sign = parts[2] switch
        {
            "pos" => 1,
            "neg" => -1,
            _ => 0
        };
        return sign != 0;
    }
}
