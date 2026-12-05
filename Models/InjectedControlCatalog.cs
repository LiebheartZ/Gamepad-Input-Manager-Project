namespace GDM.Models;

/// <summary>
/// Catálogo de destinos de remapeo que no son botones del mando virtual:
/// teclas de teclado y botones/movimiento de ratón. Los identificadores se
/// guardan con prefijo («kbd:…», «mouse:…», «mouseMoveX/Y») para distinguirlos
/// de los ids de botones de mando en ButtonMappings/AxisMappings.
/// </summary>
public static class InjectedControlCatalog
{
    public const string KeyboardPrefix = "kbd:";
    public const string MousePrefix = "mouse:";
    public const string MouseMoveXId = "mouseMoveX";
    public const string MouseMoveYId = "mouseMoveY";

    public sealed record InjectedOption(string Id, string DisplayName, string Category);

    private static readonly (string Id, uint Vk, string Name, string Category)[] Keys =
    [
        // Letras
        .. Enumerable.Range('A', 26).Select(i =>
            ($"{char.ToLowerInvariant((char)i)}", (uint)(0x41 + i), $"{(char)i}", "Teclado · Letras")),
        // Números principales
        .. Enumerable.Range('0', 10).Select(i =>
            ($"{(char)i}", (uint)(0x30 + i), $"{(char)i}", "Teclado · Números")),
        // Función
        .. Enumerable.Range(1, 12).Select(i =>
            ($"F{i}", (uint)(0x70 + i - 1), $"F{i}", "Teclado · Función")),
        // Edición y navegación
        ("escape", 0x1B, "Escape", "Teclado · Edición"),
        ("enter", 0x0D, "Intro", "Teclado · Edición"),
        ("tab", 0x09, "Tab", "Teclado · Edición"),
        ("space", 0x20, "Espacio", "Teclado · Edición"),
        ("backspace", 0x08, "Retroceso", "Teclado · Edición"),
        ("delete", 0x2E, "Supr", "Teclado · Edición"),
        ("insert", 0x2D, "Ins", "Teclado · Edición"),
        ("home", 0x24, "Inicio", "Teclado · Edición"),
        ("end", 0x23, "Fin", "Teclado · Edición"),
        ("pageup", 0x21, "RePág", "Teclado · Edición"),
        ("pagedown", 0x22, "AvPág", "Teclado · Edición"),
        ("up", 0x26, "↑", "Teclado · Edición"),
        ("down", 0x28, "↓", "Teclado · Edición"),
        ("left", 0x25, "←", "Teclado · Edición"),
        ("right", 0x27, "→", "Teclado · Edición"),
        ("capslock", 0x14, "Bloq Mayús", "Teclado · Edición"),
        ("numlock", 0x90, "Bloq Num", "Teclado · Edición"),
        ("scrolllock", 0x91, "Bloq Despl", "Teclado · Edición"),
        ("printscreen", 0x2C, "Impr Pant", "Teclado · Edición"),
        ("pause", 0x13, "Pausa", "Teclado · Edición"),
        // Símbolos
        ("semicolon", 0xBA, ";", "Teclado · Símbolos"),
        ("equal", 0xBB, "=", "Teclado · Símbolos"),
        ("comma", 0xBC, ",", "Teclado · Símbolos"),
        ("minus", 0xBD, "-", "Teclado · Símbolos"),
        ("period", 0xBE, ".", "Teclado · Símbolos"),
        ("slash", 0xBF, "/", "Teclado · Símbolos"),
        ("backquote", 0xC0, "`", "Teclado · Símbolos"),
        ("lbracket", 0xDB, "[", "Teclado · Símbolos"),
        ("backslash", 0xDC, "\\", "Teclado · Símbolos"),
        ("rbracket", 0xDD, "]", "Teclado · Símbolos"),
        ("quote", 0xDE, "'", "Teclado · Símbolos"),
        // Numpad
        ("numpad0", 0x60, "Num 0", "Teclado · Numpad"),
        ("numpad1", 0x61, "Num 1", "Teclado · Numpad"),
        ("numpad2", 0x62, "Num 2", "Teclado · Numpad"),
        ("numpad3", 0x63, "Num 3", "Teclado · Numpad"),
        ("numpad4", 0x64, "Num 4", "Teclado · Numpad"),
        ("numpad5", 0x65, "Num 5", "Teclado · Numpad"),
        ("numpad6", 0x66, "Num 6", "Teclado · Numpad"),
        ("numpad7", 0x67, "Num 7", "Teclado · Numpad"),
        ("numpad8", 0x68, "Num 8", "Teclado · Numpad"),
        ("numpad9", 0x69, "Num 9", "Teclado · Numpad"),
        ("numpadMultiply", 0x6A, "Num *", "Teclado · Numpad"),
        ("numpadAdd", 0x6B, "Num +", "Teclado · Numpad"),
        ("numpadSubtract", 0x6D, "Num -", "Teclado · Numpad"),
        ("numpadDecimal", 0x6E, "Num .", "Teclado · Numpad"),
        ("numpadDivide", 0x6F, "Num /", "Teclado · Numpad"),
        // Modificadores sueltos
        ("lcontrol", 0xA2, "Ctrl izq", "Teclado · Modificadores"),
        ("rcontrol", 0xA3, "Ctrl der", "Teclado · Modificadores"),
        ("lshift", 0xA0, "Mayús izq", "Teclado · Modificadores"),
        ("rshift", 0xA1, "Mayús der", "Teclado · Modificadores"),
        ("lmenu", 0xA4, "Alt izq", "Teclado · Modificadores"),
        ("rmenu", 0xA5, "Alt der", "Teclado · Modificadores"),
        ("lwin", 0x5B, "Win izq", "Teclado · Modificadores"),
        ("rwin", 0x5C, "Win der", "Teclado · Modificadores")
    ];

    private static readonly Dictionary<string, uint> KeyVk =
        Keys.ToDictionary(k => k.Id, k => k.Vk, StringComparer.Ordinal);

    private static readonly Dictionary<uint, string> VkKeyId =
        Keys.GroupBy(k => k.Vk).ToDictionary(g => g.Key, g => g.First().Id);

    private static readonly (string Id, string Name)[] MouseButtons =
    [
        ("left", "Clic izquierdo"),
        ("right", "Clic derecho"),
        ("middle", "Clic central"),
        ("x1", "Clic lateral 1"),
        ("x2", "Clic lateral 2"),
        ("wheelUp", "Rueda arriba"),
        ("wheelDown", "Rueda abajo")
    ];

    public static IReadOnlyList<InjectedOption> ButtonOptions { get; } =
    [
        .. Keys.Select(k => new InjectedOption(
            KeyboardPrefix + k.Id,
            k.Name,
            k.Category)),
        .. MouseButtons.Select(m => new InjectedOption(
            MousePrefix + m.Id,
            m.Name,
            "Ratón · Botones")),
        new(MouseMoveXId, "Movimiento X del ratón", "Ratón · Movimiento"),
        new(MouseMoveYId, "Movimiento Y del ratón", "Ratón · Movimiento")
    ];

    /// <summary>Opciones de botón inyectable agrupadas por categoría para la UI.</summary>
    public static ILookup<string, InjectedOption> ButtonOptionsByCategory =>
        ButtonOptions.ToLookup(o => o.Category, o => o);

    /// <summary>Opciones de eje: solo movimiento del ratón (los ejes de mando ya existen aparte).</summary>
    public static IReadOnlyList<InjectedOption> AxisOptions { get; } =
    [
        new(MouseMoveXId, "Movimiento X del ratón", "Ratón · Movimiento"),
        new(MouseMoveYId, "Movimiento Y del ratón", "Ratón · Movimiento")
    ];

    public static bool IsInjectedButtonTarget(string? id) =>
        id is not null &&
        (id.StartsWith(KeyboardPrefix, StringComparison.Ordinal) ||
         id.StartsWith(MousePrefix, StringComparison.Ordinal));

    public static bool IsInjectedAxisTarget(string? id) =>
        id is MouseMoveXId or MouseMoveYId;

    public static bool IsInjectedTarget(string? id) =>
        IsInjectedButtonTarget(id) || IsInjectedAxisTarget(id);

    /// <summary>VK codes que debe pulsar el id de teclado, modificadores incluidos.</summary>
    public static bool TryGetKeyVkCodes(string id, out uint[] vkCodes)
    {
        vkCodes = [];
        if (!id.StartsWith(KeyboardPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        string body = id[KeyboardPrefix.Length..];
        string[] parts = body.Split('+', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
        {
            return false;
        }

        var vks = new List<uint>();
        for (int i = 0; i < parts.Length - 1; i++)
        {
            uint mod = parts[i].ToLowerInvariant() switch
            {
                "ctrl" => 0xA2,
                "shift" => 0xA0,
                "alt" => 0xA4,
                "win" or "lwin" => 0x5B,
                _ => 0
            };
            if (mod == 0)
            {
                return false;
            }

            vks.Add(mod);
        }

        string keyId = parts[^1].ToLowerInvariant();
        if (!KeyVk.TryGetValue(keyId, out uint keyVk))
        {
            return false;
        }

        vks.Add(keyVk);
        vkCodes = [.. vks];
        return true;
    }

    /// <summary>Nombre del botón de ratón para SendInput, o null si no aplica.</summary>
    public static string? GetMouseButtonId(string? targetId) =>
        targetId is not null && targetId.StartsWith(MousePrefix, StringComparison.Ordinal)
            ? targetId[MousePrefix.Length..]
            : null;

    public static string DisplayNameFor(string? id)
    {
        if (id is null)
        {
            return string.Empty;
        }

        if (IsInjectedTarget(id))
        {
            InjectedOption? option = ButtonOptions.Concat(AxisOptions)
                .FirstOrDefault(o => o.Id == id);
            if (option is not null)
            {
                return option.DisplayName;
            }

            // kbd con modificadores: recomponer nombre legible.
            if (id.StartsWith(KeyboardPrefix, StringComparison.Ordinal) &&
                TryGetKeyVkCodes(id, out _))
            {
                return $"Tecla {id[KeyboardPrefix.Length..]}";
            }
        }

        return GamepadControlCatalog.AllButtonSources.FirstOrDefault(b => b.Id == id)?.DisplayName ??
               GamepadControlCatalog.Axes.FirstOrDefault(a => a.Id == id)?.DisplayName ??
               id;
    }

    /// <summary>Mapea un VkCode capturado a un keyId del catálogo (para el modo captura).</summary>
    public static string? KeyIdFromVkCode(uint vkCode)
    {
        if (VkKeyId.TryGetValue(vkCode, out string? id))
        {
            return id;
        }

        // Letras/dígitos por VkCode directo.
        if (vkCode is >= 0x41 and <= 0x5A)
        {
            return ((char)vkCode).ToString().ToLowerInvariant();
        }

        if (vkCode is >= 0x30 and <= 0x39)
        {
            return ((char)vkCode).ToString();
        }

        return null;
    }
}
