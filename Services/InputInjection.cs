using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using GDM.Models;

namespace GDM.Services;

/// <summary>
/// Inyecta entradas de teclado/ratón en Windows mediante SendInput para los
/// destinos de remapeo «kbd:…»/«mouse:…»/«mouseMoveX/Y». El estado de teclado
/// se reconcilia como un conjunto unificado de VkCodes por dispositivo, así
/// varias acciones pueden compartir modificadores sin soltarlos antes de tiempo.
/// </summary>
public static class InputInjection
{
    private const uint InputKeyboard = 1;
    private const uint InputMouse = 0;
    private const uint KeyeventfKeyup = 0x0002;
    private const uint KeyeventfExtendedkey = 0x0001;
    private const uint MouseeventfMove = 0x0001;
    private const uint MouseeventfWheel = 0x0800;
    private const uint MouseeventfVirtualdesk = 0x4000;

    private static readonly ConcurrentDictionary<string, DeviceState> States =
        new(StringComparer.Ordinal);

    private sealed class DeviceState
    {
        public readonly object Gate = new();
        public readonly HashSet<string> PressedButtons = new(StringComparer.Ordinal);
        public readonly HashSet<uint> SentVks = new();
        public readonly HashSet<string> SentMouseButtons = new(StringComparer.Ordinal);
    }

    /// <summary>Fija el conjunto de destinos inyectables activos del dispositivo.</summary>
    public static void SetButtons(string deviceKey, IReadOnlyCollection<string> pressedTargets)
    {
        DeviceState state = States.GetOrAdd(deviceKey, _ => new DeviceState());
        lock (state.Gate)
        {
            var next = new HashSet<string>(StringComparer.Ordinal);
            foreach (string target in pressedTargets)
            {
                if (InjectedControlCatalog.IsInjectedButtonTarget(target))
                {
                    next.Add(target);
                }
            }

            var desired = DesiredKeyboardVks(next);
            var added = desired.Where(vk => !state.SentVks.Contains(vk)).ToList();
            var removed = state.SentVks.Where(vk => !desired.Contains(vk)).ToList();
            if (added.Count > 0 || removed.Count > 0)
            {
                SendKeyboardEdge(added, removed);
                state.SentVks.Clear();
                foreach (uint vk in desired)
                {
                    state.SentVks.Add(vk);
                }
            }

            foreach (string added2 in next.Where(t => !state.PressedButtons.Contains(t)))
            {
                PressMouseEdge(state, added2);
            }

            foreach (string removed2 in state.PressedButtons.Where(t => !next.Contains(t)))
            {
                ReleaseMouseEdge(state, removed2);
            }

            state.PressedButtons.Clear();
            foreach (string t in next)
            {
                state.PressedButtons.Add(t);
            }
        }
    }

    /// <summary>Envía un pulso breve (~90 ms) de un destino inyectable (para combos).</summary>
    public static void Pulse(string deviceKey, string target)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                DeviceState state = States.GetOrAdd(deviceKey, _ => new DeviceState());
                IReadOnlyCollection<string> before;
                lock (state.Gate)
                {
                    before = state.PressedButtons.ToArray();
                    SetButtonsCore(state, [.. before, target]);
                }

                await Task.Delay(90).ConfigureAwait(false);
                lock (state.Gate)
                {
                    SetButtonsCore(state, before.Where(t => t != target).ToArray());
                }
            }
            catch
            {
            }
        });
    }

    /// <summary>Envía un paso de movimiento del ratón (-1..1 escalado por sensibilidad).</summary>
    public static void SetAxis(string deviceKey, string axisTargetId, double value, double sensitivity)
    {
        int step = (int)Math.Round(Math.Clamp(value, -1d, 1d) * sensitivity);
        if (step == 0)
        {
            return;
        }

        bool horizontal = axisTargetId == InjectedControlCatalog.MouseMoveXId;
        SendMouseMove(horizontal ? step : 0, horizontal ? 0 : step);
    }

    /// <summary>Sueltas todos los botones/teclas activos del dispositivo.</summary>
    public static void ReleaseDevice(string deviceKey)
    {
        if (!States.TryGetValue(deviceKey, out DeviceState? state))
        {
            return;
        }

        lock (state.Gate)
        {
            SetButtonsCore(state, []);
        }

        States.TryRemove(deviceKey, out _);
    }

    public static void ReleaseAll()
    {
        foreach (string key in States.Keys.ToArray())
        {
            ReleaseDevice(key);
        }
    }

    private static void SetButtonsCore(DeviceState state, IReadOnlyCollection<string> pressedTargets)
    {
        var next = new HashSet<string>(StringComparer.Ordinal);
        foreach (string target in pressedTargets)
        {
            if (InjectedControlCatalog.IsInjectedButtonTarget(target))
            {
                next.Add(target);
            }
        }

        var desired = DesiredKeyboardVks(next);
        var added = desired.Where(vk => !state.SentVks.Contains(vk)).ToList();
        var removed = state.SentVks.Where(vk => !desired.Contains(vk)).ToList();
        if (added.Count > 0 || removed.Count > 0)
        {
            SendKeyboardEdge(added, removed);
            state.SentVks.Clear();
            foreach (uint vk in desired)
            {
                state.SentVks.Add(vk);
            }
        }

        foreach (string added2 in next.Where(t => !state.PressedButtons.Contains(t)))
        {
            PressMouseEdge(state, added2);
        }

        foreach (string removed2 in state.PressedButtons.Where(t => !next.Contains(t)))
        {
            ReleaseMouseEdge(state, removed2);
        }

        state.PressedButtons.Clear();
        foreach (string t in next)
        {
            state.PressedButtons.Add(t);
        }
    }

    private static HashSet<uint> DesiredKeyboardVks(IEnumerable<string> targets)
    {
        var desired = new HashSet<uint>();
        foreach (string target in targets)
        {
            if (InjectedControlCatalog.TryGetKeyVkCodes(target, out uint[] vks))
            {
                foreach (uint vk in vks)
                {
                    desired.Add(vk);
                }
            }
        }

        return desired;
    }

    private static void PressMouseEdge(DeviceState state, string target)
    {
        string? mouse = InjectedControlCatalog.GetMouseButtonId(target);
        if (mouse is null)
        {
            return;
        }

        if (mouse is "wheelUp" or "wheelDown")
        {
            SendMouseWheel(mouse == "wheelUp" ? 120 : -120);
            return;
        }

        if (state.SentMouseButtons.Add(mouse))
        {
            SendMouseButton(mouse, down: true);
        }
    }

    private static void ReleaseMouseEdge(DeviceState state, string target)
    {
        string? mouse = InjectedControlCatalog.GetMouseButtonId(target);
        if (mouse is not null && mouse is not ("wheelUp" or "wheelDown") &&
            state.SentMouseButtons.Remove(mouse))
        {
            SendMouseButton(mouse, down: false);
        }
    }

    private static void SendKeyboardEdge(IReadOnlyCollection<uint> added, IReadOnlyCollection<uint> removed)
    {
        var inputs = new List<INPUT>();
        foreach (uint vk in added.OrderBy(vk => IsModifierVk(vk) ? 0 : 1))
        {
            inputs.Add(KeyInput(vk, keyUp: false));
        }

        foreach (uint vk in removed.OrderByDescending(vk => IsModifierVk(vk) ? 0 : 1))
        {
            inputs.Add(KeyInput(vk, keyUp: true));
        }

        SendInputs([.. inputs]);
    }

    private static bool IsModifierVk(uint vk) =>
        vk is 0xA0 or 0xA1 or 0xA2 or 0xA3 or 0xA4 or 0xA5 or 0x5B or 0x5C;

    private static INPUT KeyInput(uint vk, bool keyUp)
    {
        uint flags = keyUp ? KeyeventfKeyup : 0u;
        if (vk is >= 0x21 and <= 0x2E or >= 0x5B and <= 0x5C)
        {
            flags |= KeyeventfExtendedkey;
        }

        return new INPUT
        {
            type = InputKeyboard,
            u = new InputUnion
            {
                ki = new KEYBDINPUT
                {
                    wVk = (ushort)vk,
                    wScan = 0,
                    dwFlags = flags,
                    time = 0,
                    dwExtraInfo = IntPtr.Zero
                }
            }
        };
    }

    private static void SendMouseButton(string button, bool down)
    {
        (uint downFlag, uint upFlag) = button switch
        {
            "left" => (0x0002u, 0x0004u),
            "right" => (0x0008u, 0x0010u),
            "middle" => (0x0020u, 0x0040u),
            "x1" => (0x0080u, 0x0100u),
            "x2" => (0x0200u, 0x0400u),
            _ => (0u, 0u)
        };
        if (downFlag == 0)
        {
            return;
        }

        SendInputs([MouseInput(down ? downFlag : upFlag, mouseData: 0)]);
    }

    private static void SendMouseWheel(int delta)
    {
        SendInputs([MouseInput(MouseeventfWheel, unchecked((uint)delta))]);
    }

    private static void SendMouseMove(int dx, int dy)
    {
        if (dx == 0 && dy == 0)
        {
            return;
        }

        var input = new INPUT
        {
            type = InputMouse,
            u = new InputUnion
            {
                mi = new MOUSEINPUT
                {
                    dx = dx,
                    dy = dy,
                    mouseData = 0,
                    dwFlags = MouseeventfMove | MouseeventfVirtualdesk,
                    time = 0,
                    dwExtraInfo = IntPtr.Zero
                }
            }
        };
        SendInputs([input]);
    }

    private static INPUT MouseInput(uint flags, uint mouseData)
    {
        return new INPUT
        {
            type = InputMouse,
            u = new InputUnion
            {
                mi = new MOUSEINPUT
                {
                    dx = 0,
                    dy = 0,
                    mouseData = mouseData,
                    dwFlags = flags | MouseeventfVirtualdesk,
                    time = 0,
                    dwExtraInfo = IntPtr.Zero
                }
            }
        };
    }

    private static void SendInputs(INPUT[] inputs)
    {
        if (inputs.Length == 0)
        {
            return;
        }

        try
        {
            SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
        }
        catch
        {
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public InputUnion u;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)]
        public MOUSEINPUT mi;
        [FieldOffset(0)]
        public KEYBDINPUT ki;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }
}
