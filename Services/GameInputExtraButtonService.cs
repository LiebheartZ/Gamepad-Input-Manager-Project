using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using GDM.Models;

namespace GDM.Services;

/// <summary>
/// Lee botones físicos que ni XInput ni SDL exponen (p. ej. el botón Share
/// del Xbox Series) a través de la API Microsoft GameInput. Los dispositivos
/// se correlacionan con los mandos SDL por su ruta de interfaz HID
/// (\\?\HID#VID_...&PID_...&IG_XX#instancia), que coincide con
/// ConnectedGamepad.DevicePath.
/// </summary>
public sealed class GameInputExtraButtonService : IDisposable
{
    private readonly Action<string>? _diagnosticLog;
    private readonly object _initLock = new();
    private readonly ConcurrentDictionary<IntPtr, string> _pathKeyByDevicePtr = new();
    private readonly ConcurrentDictionary<string, DeviceState> _devices =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, IntPtr> _devicePtrByKey = new();
    private readonly ConcurrentQueue<RumbleCommand> _rumbleQueue = new();

    private GameInputDeviceCallbackDelegate? _deviceCallback;
    private GameInputSystemButtonCallbackDelegate? _systemButtonCallback;
    private IGameInputV3? _gameInput;
    private IGameInputDispatcherV3? _dispatcher;
    private IntPtr _dispatchWaitHandle;
    private volatile bool _running;
    private bool _disposed;

    public GameInputExtraButtonService(Action<string>? diagnosticLog = null)
    {
        _diagnosticLog = diagnosticLog;
    }

    public bool IsAvailable => _gameInput is not null;

    public void Initialize()
    {
        lock (_initLock)
        {
            if (_gameInput is not null || _disposed || _initStarted)
            {
                return;
            }
            _initStarted = true;

            // Todo el trabajo COM de GameInput (init, callbacks, dispatcher y
            // Dispatch) debe ocurrir en el MISMO hilo: los objetos devueltos
            // son apartment-bound y llamarlos desde otro hilo produce
            // E_NOINTERFACE. La UI solo arranca este hilo y espera el ready.
            _initReady = new ManualResetEventSlim(false);
            var thread = new Thread(InitializeOnThread)
            {
                IsBackground = true,
                Name = "GDM-GameInput"
            };
            thread.Start();
            _initReady.Wait(TimeSpan.FromSeconds(10));
        }
    }

    private bool _initStarted;
    private ManualResetEventSlim? _initReady;

    private void InitializeOnThread()
    {
        IGameInputV3? gameInput;
        try
        {
            gameInput = GameInputInterop.TryInitialize();
        }
        catch (Exception ex)
        {
            _diagnosticLog?.Invoke($"GameInput: error inicializando la API: {ex.Message}");
            _initReady?.Set();
            return;
        }

        if (gameInput is null)
        {
            _diagnosticLog?.Invoke(
                "GameInput no está disponible; los botones extra (Share) no se leerán.");
            _initReady?.Set();
            return;
        }

        try
        {
            gameInput.SetFocusPolicy(GameInputInterop.FocusBackgroundAll);

            _systemButtonCallback = OnSystemButton;
            IntPtr sysCbPtr = Marshal.GetFunctionPointerForDelegate(_systemButtonCallback);
            int hrSys = gameInput.RegisterSystemButtonCallback(
                null,
                GameInputInterop.SysBtnGuide | GameInputInterop.SysBtnShare,
                IntPtr.Zero,
                sysCbPtr,
                out ulong sysToken);
            _diagnosticLog?.Invoke($"GameInput: SystemButtonCallback hr=0x{hrSys:X8} token={sysToken}");

            _deviceCallback = OnDevice;
            IntPtr devCbPtr = Marshal.GetFunctionPointerForDelegate(_deviceCallback);
            int hrDev = gameInput.RegisterDeviceCallback(
                null,
                GameInputInterop.KindController,
                GameInputInterop.DeviceStatusAny,
                GameInputInterop.EnumerationAsync,
                IntPtr.Zero,
                devCbPtr,
                out ulong devToken);
            _diagnosticLog?.Invoke($"GameInput: DeviceCallback hr=0x{hrDev:X8} token={devToken}");

            int hrDisp = gameInput.CreateDispatcher(out IntPtr dispPtr);
            if (hrDisp >= 0 && dispPtr != IntPtr.Zero)
            {
                _dispatcher =
                    (IGameInputDispatcherV3)Marshal.GetTypedObjectForIUnknown(
                        dispPtr, typeof(IGameInputDispatcherV3));
                _dispatcher.OpenWaitHandle(out _dispatchWaitHandle);
            }
            else
            {
                _diagnosticLog?.Invoke($"GameInput: CreateDispatcher falló hr=0x{hrDisp:X8}");
            }

            _gameInput = gameInput;
            _diagnosticLog?.Invoke("GameInput inicializado (botones extra activos).");
        }
        catch (Exception ex)
        {
            _gameInput = null;
            _diagnosticLog?.Invoke($"GameInput: error registrando callbacks: {ex.Message}");
            _initReady?.Set();
            return;
        }

        _initReady?.Set();

        // Bucle Dispatch en el mismo hilo durante toda la vida del servicio.
        _running = true;
        DispatchLoop();
    }

    /// <summary>
    /// Devuelve los botones extra soportados por el dispositivo con la ruta
    /// HID dada (ConnectedGamepad.DevicePath), con su estado actual.
    /// </summary>
    public IReadOnlyList<GamepadButtonState> GetExtraButtons(string? devicePath)
    {
        if (_gameInput is null || string.IsNullOrWhiteSpace(devicePath))
        {
            return [];
        }

        string key = DevicePathKey(devicePath);
        if (!_devices.TryGetValue(key, out DeviceState? state))
        {
            return [];
        }

        var buttons = new List<GamepadButtonState>(2);
        // GameInput anuncia sysBtns=Guide|Share como capacidad en TODOS los
        // gamepads; el Share físico extra solo existe en mandos Microsoft
        // (VID_045E). En Sony el botón Share/Create ya lo expone SDL como
        // «Atrás / Share», así que inyectarlo duplicaría la entrada.
        if (state.IsMicrosoft &&
            (state.SupportedSystemButtons & GameInputInterop.SysBtnShare) != 0)
        {
            buttons.Add(new GamepadButtonState(
                "Share",
                (state.CurrentSystemButtons & GameInputInterop.SysBtnShare) != 0));
        }

        return buttons;
    }

    /// <summary>
    /// Clave estable de correlación: la parte de la ruta anterior al GUID de
    /// clase de interfaz (#{...}), que puede diferir entre SDL y GameInput.
    /// </summary>
    private static string DevicePathKey(string path)
    {
        int guidIndex = path.IndexOf("#{", StringComparison.Ordinal);
        string core = guidIndex >= 0 ? path[..guidIndex] : path;
        return core.TrimEnd('#', '\\').ToLowerInvariant();
    }

    private void OnDevice(
        ulong callbackToken, IntPtr context, IntPtr devicePtr, ulong timestamp,
        int currentStatus, int previousStatus)
    {
        try
        {
            bool connected = (currentStatus & GameInputInterop.DeviceStatusConnected) != 0;
            if (!connected)
            {
                if (_pathKeyByDevicePtr.TryRemove(devicePtr, out string? removedKey))
                {
                    _devices.TryRemove(removedKey, out _);
                    _devicePtrByKey.TryRemove(removedKey, out _);
                }
                return;
            }

            var device = GameInputInterop.WrapDevice(devicePtr);
            int hr = device.GetDeviceInfo(out IntPtr infoPtr);
            if (hr < 0 || infoPtr == IntPtr.Zero)
            {
                return;
            }

            // GameInputDeviceInfo (x64): supportedSystemButtons@104,
            // displayName@128, pnpPath@136.
            int supportedSystemButtons = Marshal.ReadInt32(infoPtr, 104);
            IntPtr namePtr = Marshal.ReadIntPtr(infoPtr, 128);
            IntPtr pnpPtr = Marshal.ReadIntPtr(infoPtr, 136);
            string? name = namePtr != IntPtr.Zero
                ? Marshal.PtrToStringUTF8(namePtr)
                : null;
            string? pnpPath = pnpPtr != IntPtr.Zero
                ? Marshal.PtrToStringUTF8(pnpPtr)
                : null;

            if (string.IsNullOrWhiteSpace(pnpPath))
            {
                return;
            }

            string key = DevicePathKey(pnpPath);
            _devices[key] = new DeviceState
            {
                SupportedSystemButtons = supportedSystemButtons,
                DisplayName = name,
                IsMicrosoft = IsMicrosoftPath(pnpPath)
            };
            _pathKeyByDevicePtr[devicePtr] = key;
            _devicePtrByKey[key] = devicePtr;
            _diagnosticLog?.Invoke(
                $"GameInput: dispositivo «{name ?? "?"}» sysBtns=0x{supportedSystemButtons:X} → {pnpPath}");
        }
        catch (Exception ex)
        {
            _diagnosticLog?.Invoke($"GameInput: error en callback de dispositivo: {ex.Message}");
        }
    }

    private void OnSystemButton(
        ulong callbackToken, IntPtr context, IntPtr devicePtr, ulong timestamp,
        int currentButtons, int previousButtons)
    {
        try
        {
            Interlocked.Increment(ref _systemButtonEvents);
            if (_systemButtonEvents <= 10 || currentButtons != previousButtons)
            {
                _diagnosticLog?.Invoke(
                    $"GameInput: botón de sistema raw #{_systemButtonEvents} " +
                    $"current=0x{currentButtons:X} prev=0x{previousButtons:X} device=0x{devicePtr.ToInt64():X}");
            }

            if (!_pathKeyByDevicePtr.TryGetValue(devicePtr, out string? key))
            {
                // Resolución perezosa: la enumeración de dispositivos puede no
                // entregar todos los mandos; el callback de sistema trae el
                // devicePtr igualmente y podemos leer su ruta PnP al vuelo.
                key = TryResolveDevicePathKey(devicePtr);
                if (key is null)
                {
                    return;
                }
            }

            if (!_devices.TryGetValue(key, out DeviceState? state))
            {
                state = new DeviceState();
                _devices[key] = state;
            }

            state.CurrentSystemButtons = currentButtons;
        }
        catch
        {
            // El callback no debe propagar excepciones al runtime.
        }
    }

    private int _systemButtonEvents;

    /// <summary>Lee el pnpPath del dispositivo y devuelve su clave de correlación.</summary>
    private string? TryResolveDevicePathKey(IntPtr devicePtr)
    {
        try
        {
            var device = GameInputInterop.WrapDevice(devicePtr);
            int hr = device.GetDeviceInfo(out IntPtr infoPtr);
            if (hr < 0 || infoPtr == IntPtr.Zero)
            {
                _diagnosticLog?.Invoke($"GameInput: GetDeviceInfo falló hr=0x{hr:X8}");
                return null;
            }

            int supportedSystemButtons = Marshal.ReadInt32(infoPtr, 104);
            IntPtr namePtr = Marshal.ReadIntPtr(infoPtr, 128);
            IntPtr pnpPtr = Marshal.ReadIntPtr(infoPtr, 136);
            string? name = namePtr != IntPtr.Zero
                ? Marshal.PtrToStringUTF8(namePtr)
                : null;
            string? pnpPath = pnpPtr != IntPtr.Zero
                ? Marshal.PtrToStringUTF8(pnpPtr)
                : null;
            if (string.IsNullOrWhiteSpace(pnpPath))
            {
                _diagnosticLog?.Invoke(
                    $"GameInput: dispositivo sin pnpPath (name={name ?? "?"})");
                return null;
            }

            string key = DevicePathKey(pnpPath);
            _devices[key] = new DeviceState
            {
                SupportedSystemButtons = supportedSystemButtons,
                CurrentSystemButtons = 0,
                DisplayName = name,
                IsMicrosoft = IsMicrosoftPath(pnpPath)
            };
            _pathKeyByDevicePtr[devicePtr] = key;
            _devicePtrByKey[key] = devicePtr;
            _diagnosticLog?.Invoke(
                $"GameInput: dispositivo resuelto «{name ?? "?"}» sysBtns=0x{supportedSystemButtons:X} → {pnpPath}");
            return key;
        }
        catch (Exception ex)
        {
            _diagnosticLog?.Invoke($"GameInput: error resolviendo dispositivo: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// True si GameInput tiene un dispositivo registrado para la ruta HID del
    /// mando físico (ConnectedGamepad.DevicePath).
    /// </summary>
    public bool HasDevice(string? devicePath)
    {
        if (_gameInput is null || string.IsNullOrWhiteSpace(devicePath))
        {
            return false;
        }

        return _devicePtrByKey.ContainsKey(DevicePathKey(devicePath));
    }

    /// <summary>
    /// Fija los cuatro motores de vibración (cuerpo grave/agudo + impulse de
    /// gatillos) de un mando físico a través de GameInput.SetRumbleState.
    /// Es estado persistente, no un efecto temporizado: hay que reenviar los
    /// valores vigentes cada vez que cambie cualquiera de los cuatro.
    /// Los objetos COM de GameInput son apartment-bound, así que la llamada
    /// se encola y se ejecuta en el hilo del dispatcher.
    /// </summary>
    /// <returns>False si el dispositivo no está registrado en GameInput.</returns>
    public bool TrySetRumble(
        string? devicePath,
        float lowFrequency,
        float highFrequency,
        float leftTrigger,
        float rightTrigger)
    {
        if (_gameInput is null || string.IsNullOrWhiteSpace(devicePath))
        {
            return false;
        }

        string key = DevicePathKey(devicePath);
        if (!_devicePtrByKey.ContainsKey(key))
        {
            return false;
        }

        _rumbleQueue.Enqueue(new RumbleCommand(
            key,
            Math.Clamp(lowFrequency, 0f, 1f),
            Math.Clamp(highFrequency, 0f, 1f),
            Math.Clamp(leftTrigger, 0f, 1f),
            Math.Clamp(rightTrigger, 0f, 1f)));
        return true;
    }

    private void DrainRumbleQueue()
    {
        while (_rumbleQueue.TryDequeue(out RumbleCommand command))
        {
            if (!_devicePtrByKey.TryGetValue(command.Key, out IntPtr devicePtr) ||
                devicePtr == IntPtr.Zero)
            {
                continue;
            }

            try
            {
                var device = GameInputInterop.WrapDevice(devicePtr);
                var parameters = new GameInputRumbleParams
                {
                    LowFrequency = command.Low,
                    HighFrequency = command.High,
                    LeftTrigger = command.LeftTrigger,
                    RightTrigger = command.RightTrigger
                };
                IntPtr ptr = Marshal.AllocHGlobal(Marshal.SizeOf<GameInputRumbleParams>());
                try
                {
                    Marshal.StructureToPtr(parameters, ptr, false);
                    device.SetRumbleState(ptr);
                }
                finally
                {
                    Marshal.FreeHGlobal(ptr);
                }
            }
            catch (Exception ex)
            {
                _diagnosticLog?.Invoke($"GameInput: error en SetRumbleState: {ex.Message}");
            }
        }
    }

    private sealed record RumbleCommand(
        string Key,
        float Low,
        float High,
        float LeftTrigger,
        float RightTrigger);

    [StructLayout(LayoutKind.Sequential)]
    private struct GameInputRumbleParams
    {
        public float LowFrequency;
        public float HighFrequency;
        public float LeftTrigger;
        public float RightTrigger;
    }

    private void DispatchLoop()
    {
        int iterations = 0;
        int errors = 0;
        while (_running)
        {
            try
            {
                if (_dispatchWaitHandle != IntPtr.Zero)
                {
                    WaitForSingleObject(_dispatchWaitHandle, 100);
                }
                _dispatcher?.Dispatch(1000);
                DrainRumbleQueue();
                iterations++;
                if (iterations == 50)
                {
                    _diagnosticLog?.Invoke("GameInput: dispatch loop activo.");
                }
            }
            catch (Exception ex)
            {
                if (++errors <= 3)
                {
                    _diagnosticLog?.Invoke($"GameInput: error en Dispatch: {ex.Message}");
                }
                Thread.Sleep(100);
            }
        }
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

    private static bool IsMicrosoftPath(string pnpPath) =>
        pnpPath.Contains("045E", StringComparison.OrdinalIgnoreCase);

    private sealed class DeviceState
    {
        public int SupportedSystemButtons { get; set; }
        public int CurrentSystemButtons { get; set; }
        public string? DisplayName { get; set; }
        public bool IsMicrosoft { get; set; }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _running = false;
    }
}
