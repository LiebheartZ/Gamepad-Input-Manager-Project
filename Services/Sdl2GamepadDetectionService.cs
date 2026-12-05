using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using GDM.Models;
using GDM.Services.Abstractions;
using SDL2;

namespace GDM.Services;

public sealed class Sdl2GamepadDetectionService : IGamepadDetectionService, IGamepadInputService
{
    private readonly int _ownerThreadId = Environment.CurrentManagedThreadId;
    private readonly Dictionary<int, OpenJoystick> _openJoysticks = [];
    private bool _initialized;
    private bool _disposed;
    private readonly Dictionary<string, long> _rumbleGenerations = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _rumblePendingStopGeneration = new(StringComparer.Ordinal);
    private readonly Dictionary<string, System.Windows.Threading.DispatcherTimer> _rumbleStopTimers =
        new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _batteryProbeLastMs = new(StringComparer.Ordinal);
    private readonly HashSet<int> _touchpadInstanceIds = [];
    private const long BatteryProbeIntervalMs = 5000;
    // Mientras un dispositivo no haya entregado datos de batería válidos
    // (típico tras conectar un DS4 por Bluetooth), se reintenta la sonda
    // cada 1,5 s en lugar de esperar el intervalo normal.
    private const long BatteryProbeRetryIntervalMs = 1500;
    private IReadOnlyList<ConnectedGamepad> _redundantInterfaces = [];

    public IReadOnlyList<ConnectedGamepad> RedundantInterfaces => _redundantInterfaces;

    public event Action? DeviceMembershipChanged;

    private const int SdlJoydeviceadded = 0x605;
    private const int SdlJoydeviceremoved = 0x606;
    private const int SdlControllerdeviceadded = 0x653;
    private const int SdlControllerdeviceremoved = 0x654;
    private readonly byte[] _sdlEventBuffer = new byte[128];
    private long _lastSdlStateUpdateTimestamp;

    public Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        VerifyOwnerThread();
        cancellationToken.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_initialized)
        {
            return Task.CompletedTask;
        }

        // SDL3 usa XInput para mandos Xbox (también por Bluetooth) y reporta
        // rutas "XInput#N" sin interfaz HID. En Windows el endpoint HID de
        // esos mandos es "falso" (no entrega informes reales), por lo que
        // desactivar XInput deja el mando sin entrada ni vibración. Dejamos
        // XInput activo y resolvemos la ruta HID real por VID/PID más abajo
        // para que HidHide, el reinicio PnP y la batería sigan funcionando.
        NativeMethods.SDL_SetHint("SDL_JOYSTICK_HIDAPI_XBOX", "1");
        NativeMethods.SDL_SetHint("SDL_JOYSTICK_HIDAPI", "1");

        if (SDL.SDL_Init(SDL.SDL_INIT_JOYSTICK | SDL.SDL_INIT_GAMECONTROLLER) < 0)
        {
            throw new InvalidOperationException(
                $"SDL2 no pudo inicializar la detección de mandos: {SDL.SDL_GetError()}");
        }

        _initialized = true;
        NativeMethods.SDL_JoystickEventState(NativeMethods.SDL_ENABLE);
        SDL.SDL_PumpEvents();
        return Task.CompletedTask;
    }

    public void PumpDeviceEvents()
    {
        VerifyOwnerThread();
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_initialized)
        {
            return;
        }

        SDL.SDL_PumpEvents();
        bool membershipChanged = false;
        while (NativeMethods.SDL_PollEvent(_sdlEventBuffer) != 0)
        {
            int type = BitConverter.ToInt32(_sdlEventBuffer, 0);
            if (type is SdlJoydeviceadded or SdlJoydeviceremoved or
                SdlControllerdeviceadded or SdlControllerdeviceremoved)
            {
                membershipChanged = true;
            }
        }

        if (membershipChanged)
        {
            DeviceMembershipChanged?.Invoke();
        }
    }

    public Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        VerifyOwnerThread();
        cancellationToken.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_initialized)
        {
            PumpEvents();
        }

        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<ConnectedGamepad>> EnumerateConnectedAsync(
        CancellationToken cancellationToken = default)
    {
        VerifyOwnerThread();
        cancellationToken.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_initialized)
        {
            throw new InvalidOperationException("SDL2 aún no está inicializado.");
        }

        PumpEvents();
        return Task.FromResult(UpdateDeviceList(cancellationToken));
    }

    public Task<GamepadInputSnapshot?> ReadInputAsync(
        string deviceKey,
        CancellationToken cancellationToken = default)
    {
        VerifyOwnerThread();
        cancellationToken.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_initialized)
        {
            throw new InvalidOperationException("SDL2 aún no está inicializado.");
        }

        PumpEvents();
        UpdateSdlInputState();

        if (!TryParseDeviceKey(deviceKey, out int instanceId) ||
            !_openJoysticks.TryGetValue(instanceId, out OpenJoystick? openJoystick) ||
            NativeMethods.SDL_JoystickGetAttached(openJoystick.Handle) == 0)
        {
            return Task.FromResult<GamepadInputSnapshot?>(null);
        }

        GamepadInputSnapshot snapshot = openJoystick.GameControllerHandle != IntPtr.Zero
            ? ReadMappedInput(openJoystick.GameControllerHandle, openJoystick.Handle)
            : ReadRawInput(openJoystick.Handle);
        snapshot = snapshot with
        {
            BatteryLevel = openJoystick.Device.BatteryLevel,
            BatteryPercent = openJoystick.Device.BatteryPercent,
            BatteryCharging = openJoystick.Device.BatteryCharging,
            Touchpad = ReadTouchpadSafe(openJoystick, instanceId)
        };
        snapshot = MergeExtraButtons(snapshot, openJoystick.Device);
        snapshot = RenameDualSenseButtons(snapshot, openJoystick.Device);
        return Task.FromResult<GamepadInputSnapshot?>(snapshot);
    }

    /// <summary>
    /// Las actualizaciones globales de joystick/gamecontroller/sensor son
    /// idénticas para todos los mandos. Varias lecturas dentro de la misma
    /// iteración de sondeo llegan en microsegundos; coalescemos las
    /// actualizaciones a ~1 ms para no repetir trabajo nativo por dispositivo.
    /// </summary>
    private void UpdateSdlInputState()
    {
        long now = Stopwatch.GetTimestamp();
        if (now - _lastSdlStateUpdateTimestamp < Stopwatch.Frequency / 1000)
        {
            return;
        }

        _lastSdlStateUpdateTimestamp = now;
        NativeMethods.SDL_JoystickUpdate();
        NativeMethods.SDL_GameControllerUpdate();
        NativeMethods.SDL_SensorUpdate();
    }

    private TouchpadState? ReadTouchpadSafe(OpenJoystick openJoystick, int instanceId)
    {
        try
        {
            return ReadTouchpad(openJoystick, instanceId);
        }
        catch (Exception exception) when (
            exception is EntryPointNotFoundException or
            DllNotFoundException or
            InvalidOperationException)
        {
            return null;
        }
    }

    public Task<bool> RumbleAsync(
        string deviceKey,
        int lowMotor,
        int highMotor,
        int durationMilliseconds,
        CancellationToken cancellationToken = default)
    {
        VerifyOwnerThread();
        cancellationToken.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_initialized ||
            !TryParseDeviceKey(deviceKey, out int instanceId) ||
            !_openJoysticks.TryGetValue(instanceId, out OpenJoystick? openJoystick) ||
            NativeMethods.SDL_JoystickGetAttached(openJoystick.Handle) == 0)
        {
            return Task.FromResult(false);
        }

        bool sent = TrySendRumble(deviceKey, lowMotor, highMotor, durationMilliseconds);

        if (sent && durationMilliseconds > 0)
        {
            ScheduleRumbleStop(deviceKey, durationMilliseconds);
        }

        return Task.FromResult(sent);
    }

    private bool TrySendRumble(
        string deviceKey,
        int lowMotor,
        int highMotor,
        int durationMilliseconds)
    {
        if (!TryParseDeviceKey(deviceKey, out int instanceId) ||
            !_openJoysticks.TryGetValue(instanceId, out OpenJoystick? openJoystick) ||
            NativeMethods.SDL_JoystickGetAttached(openJoystick.Handle) == 0)
        {
            return false;
        }

        ushort low = (ushort)Math.Clamp(lowMotor, 0, ushort.MaxValue);
        ushort high = (ushort)Math.Clamp(highMotor, 0, ushort.MaxValue);
        uint duration = (uint)Math.Clamp(durationMilliseconds, 0, int.MaxValue);
        bool sent = false;
        if (openJoystick.GameControllerHandle != IntPtr.Zero)
        {
            // Algunos drivers (p. ej. Xbox One por Bluetooth vía SDL3) no
            // anuncian HasRumble pero sí aceptan la llamada: se intenta
            // directamente y el propio SDL indica si falló.
            sent = NativeMethods.SDL_GameControllerRumble(
                openJoystick.GameControllerHandle, low, high, duration) == 0;
            if (!sent &&
                NativeMethods.SDL_GameControllerHasRumbleTriggers(openJoystick.GameControllerHandle) == 1)
            {
                sent = NativeMethods.SDL_GameControllerRumbleTriggers(
                    openJoystick.GameControllerHandle, (short)low, (short)high, duration) == 0;
            }

            if (!sent)
            {
                int hasRumble = NativeMethods.SDL_GameControllerHasRumble(openJoystick.GameControllerHandle);
                int hasTriggers = NativeMethods.SDL_GameControllerHasRumbleTriggers(openJoystick.GameControllerHandle);
                _diagnosticLog?.Invoke(
                    $"Vibración rechazada por gamepad «{openJoystick.Device.Name}»: " +
                    $"SDL={SDL.SDL_GetError() ?? "?"} HasRumble={hasRumble} HasTriggers={hasTriggers}");
            }
        }

        if (!sent)
        {
            sent = NativeMethods.SDL_JoystickRumble(
                openJoystick.Handle, low, high, duration) == 0;
            if (!sent)
            {
                _diagnosticLog?.Invoke(
                    $"Vibración de joystick rechazada para «{openJoystick.Device.Name}»: " +
                    $"{SDL.SDL_GetError() ?? "?"}");
            }
        }

        return sent;
    }

    private void ScheduleRumbleStop(string deviceKey, int durationMilliseconds)
    {
        long generation = _rumbleGenerations.TryGetValue(deviceKey, out long current)
            ? current + 1
            : 1;
        _rumbleGenerations[deviceKey] = generation;
        _rumblePendingStopGeneration[deviceKey] = generation;

        // Un solo timer por dispositivo: se reinicia con cada vibración en
        // lugar de crear un DispatcherTimer nuevo por llamada.
        if (!_rumbleStopTimers.TryGetValue(deviceKey, out System.Windows.Threading.DispatcherTimer? timer))
        {
            timer = new System.Windows.Threading.DispatcherTimer();
            timer.Tick += (_, _) => OnRumbleStopTimerTick(deviceKey);
            _rumbleStopTimers[deviceKey] = timer;
        }

        timer.Interval = TimeSpan.FromMilliseconds(durationMilliseconds);
        timer.Stop();
        timer.Start();
    }

    private void OnRumbleStopTimerTick(string deviceKey)
    {
        if (_rumbleStopTimers.TryGetValue(deviceKey, out System.Windows.Threading.DispatcherTimer? timer))
        {
            timer.Stop();
        }

        long pending = _rumblePendingStopGeneration.GetValueOrDefault(deviceKey);
        if (_rumbleGenerations.TryGetValue(deviceKey, out long active) && active == pending)
        {
            _rumbleGenerations.Remove(deviceKey);
            _rumblePendingStopGeneration.Remove(deviceKey);
            if (_rumbleStopTimers.Remove(deviceKey, out System.Windows.Threading.DispatcherTimer? removedTimer))
            {
                removedTimer.Stop();
            }

            TrySendRumble(deviceKey, 0, 0, 0);
        }
        else if (!_rumbleGenerations.ContainsKey(deviceKey))
        {
            _rumblePendingStopGeneration.Remove(deviceKey);
            if (_rumbleStopTimers.Remove(deviceKey, out System.Windows.Threading.DispatcherTimer? removedTimer))
            {
                removedTimer.Stop();
            }
        }
    }

    public void Dispose()
    {
        VerifyOwnerThread();
        if (_disposed)
        {
            return;
        }

        if (_initialized)
        {
            foreach (OpenJoystick openJoystick in _openJoysticks.Values)
            {
                CloseJoystick(openJoystick);
            }

            _openJoysticks.Clear();
            SDL.SDL_Quit();
            _initialized = false;
        }

        _disposed = true;
    }

    private IReadOnlyList<ConnectedGamepad> UpdateDeviceList(CancellationToken cancellationToken)
    {
        NativeMethods.SDL_JoystickUpdate();

        int count = SDL.SDL_NumJoysticks();
        var currentInstanceIds = new HashSet<int>();
        for (int index = 0; index < count; index++)
        {
            int instanceId = NativeMethods.SDL_JoystickGetDeviceInstanceID(index);
            if (instanceId >= 0)
            {
                currentInstanceIds.Add(instanceId);
            }
        }

        foreach ((int instanceId, OpenJoystick openJoystick) in _openJoysticks.ToArray())
        {
            if (currentInstanceIds.Contains(instanceId) &&
                NativeMethods.SDL_JoystickGetAttached(openJoystick.Handle) != 0)
            {
                TryHealNonHidPath(instanceId, openJoystick);
                continue;
            }

            CloseJoystick(openJoystick);
            _openJoysticks.Remove(instanceId);
            CleanupDeviceState($"SDL2:{instanceId}", instanceId);
        }

        for (int index = 0; index < count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int instanceId = NativeMethods.SDL_JoystickGetDeviceInstanceID(index);
            if (instanceId < 0 || _openJoysticks.ContainsKey(instanceId))
            {
                continue;
            }

            IntPtr joystick = SDL.SDL_JoystickOpen(index);
            if (joystick == IntPtr.Zero)
            {
                continue;
            }

            int openedInstanceId = NativeMethods.SDL_JoystickInstanceID(joystick);
            if (openedInstanceId < 0 ||
                openedInstanceId != instanceId ||
                NativeMethods.SDL_JoystickGetAttached(joystick) == 0)
            {
                SDL.SDL_JoystickClose(joystick);
                continue;
            }

            ushort vendorId = SDL.SDL_JoystickGetVendor(joystick);
            ushort productId = SDL.SDL_JoystickGetProduct(joystick);
            string? devicePath = GetJoystickPath(joystick);
            if (devicePath is null ||
                !devicePath.StartsWith(@"\\?\", StringComparison.OrdinalIgnoreCase))
            {
                // La interfaz HID puede tardar un instante en registrarse en
                // PnP después de que SDL vea el dispositivo por XInput (típico
                // del mando virtual recreado por HidMaestro). La ruta solo se
                // resuelve al abrir el joystick, así que reintentamos aquí;
                // si no, el dispositivo quedaría con "XInput#N" de forma
                // permanente y no se le podría aplicar HidHide ni identificar
                // como mando virtual.
                for (int attempt = 0; attempt < 5; attempt++)
                {
                    string? resolved = HidDevicePathResolver.ResolveByVidPid(
                        vendorId, productId);
                    if (resolved is not null)
                    {
                        devicePath = resolved;
                        break;
                    }

                    if (attempt < 4)
                    {
                        Thread.Sleep(60);
                    }
                }
            }
            var device = new ConnectedGamepad
            {
                DeviceKey = $"SDL2:{openedInstanceId}",
                Name = SDL.SDL_JoystickName(joystick) ?? "Mando desconocido",
                VendorId = vendorId == 0 ? null : vendorId,
                ProductId = productId == 0 ? null : productId,
                SerialNumber = GetOptionalString(joystick, NativeMethods.SDL_JoystickGetSerial),
                DevicePath = devicePath,
                SdlGuid = GetSdlGuid(joystick),
                PhysicalAxisCount = Math.Max(0, NativeMethods.SDL_JoystickNumAxes(joystick)),
                PhysicalButtonCount = Math.Max(0, NativeMethods.SDL_JoystickNumButtons(joystick)),
                IsVirtualGamepad = HidMaestroDeviceIdentifier.IsVirtualGamepad(devicePath),
                ConnectionTransport = DetectConnectionTransport(devicePath, vendorId, productId),
                BatteryLevel = ReadBatteryLevel(joystick)
            };
            IntPtr gameController = TryOpenGameController(index, device);
            device = device with { HasStandardMapping = gameController != IntPtr.Zero };
            if (gameController != IntPtr.Zero)
            {
                EnableSensor(gameController, NativeMethods.SDL_SENSOR_ACCEL);
                EnableSensor(gameController, NativeMethods.SDL_SENSOR_GYRO);
            }

            _openJoysticks.Add(
                openedInstanceId,
                new OpenJoystick(joystick, gameController, device));
        }

        RefreshBatteryReadings();

        ConnectedGamepad[] devices = _openJoysticks
            .OrderBy(pair => pair.Key)
            .Select(pair => pair.Value.Device)
            .ToArray();
        (IReadOnlyList<ConnectedGamepad> kept, IReadOnlyList<ConnectedGamepad> redundant) =
            FilterRedundantInterfaces(devices);
        _redundantInterfaces = redundant;
        return kept;
    }

    /// <summary>
    /// Los dispositivos vistos por XInput ("XInput#N") pueden abrirse antes de
    /// que Windows registre su interfaz HID en PnP. Si la ruta sigue sin ser
    /// \\?\HID#... en enumeraciones posteriores, se reintenta la resolución y
    /// se actualiza el dispositivo (ruta, marca de virtual, transporte).
    /// </summary>
    private void TryHealNonHidPath(int instanceId, OpenJoystick openJoystick)
    {
        ConnectedGamepad device = openJoystick.Device;
        if (device.DevicePath is not null &&
            device.DevicePath.StartsWith(@"\\?\", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (device.VendorId is not ushort vendorId ||
            device.ProductId is not ushort productId)
        {
            return;
        }

        string? resolved = HidDevicePathResolver.ResolveByVidPid(vendorId, productId);
        if (resolved is null)
        {
            return;
        }

        ConnectedGamepad healed = device with
        {
            DevicePath = resolved,
            IsVirtualGamepad = HidMaestroDeviceIdentifier.IsVirtualGamepad(resolved),
            ConnectionTransport = DetectConnectionTransport(resolved, vendorId, productId)
        };
        _openJoysticks[instanceId] = openJoystick with { Device = healed };
        _diagnosticLog?.Invoke(
            $"Se resolvió la ruta HID de «{device.Name}» tras la apertura: {resolved}");
    }

    private static (IReadOnlyList<ConnectedGamepad> Kept, IReadOnlyList<ConnectedGamepad> Redundant)
        FilterRedundantInterfaces(IReadOnlyList<ConnectedGamepad> devices)
    {
        var redundant = new List<ConnectedGamepad>();
        var result = devices.ToList();
        foreach (IGrouping<(string Name, ushort? Vendor, ushort? Product), ConnectedGamepad> group in devices
            .Where(device => !device.IsVirtualGamepad)
            .GroupBy(device => (device.Name, device.VendorId, device.ProductId)))
        {
            ConnectedGamepad[] members = group.ToArray();
            if (members.Length < 2)
            {
                continue;
            }

            bool anyMapped = members.Any(member => member.HasStandardMapping);
            int bestScore = members.Max(member =>
                member.PhysicalAxisCount + member.PhysicalButtonCount);
            int bestAxes = members.Max(member => member.PhysicalAxisCount);
            foreach (ConnectedGamepad member in members)
            {
                int score = member.PhysicalAxisCount + member.PhysicalButtonCount;
                bool isRedundant = member.PhysicalAxisCount == 0 && bestAxes > 0 ||
                    score == 0 && bestScore > 0 ||
                    anyMapped && !member.HasStandardMapping && score < bestScore;
                if (isRedundant)
                {
                    result.Remove(member);
                    redundant.Add(member with { IsRedundantInterface = true });
                }
            }
        }

        return (result, redundant);
    }

    /// <summary>
    /// Mapeos SDL adicionales para mandos cuyo GUID en Windows no coincide con
    /// las entradas de la base interna de SDL (típico en Bluetooth, donde el
    /// GUID se calcula distinto que en otras plataformas). El cuerpo del
    /// mapeo replica la entrada oficial de SDL para el mismo VID/PID.
    /// </summary>
    private static readonly (ushort VendorId, ushort ProductId, string MappingBody)[]
        ExtraGamepadMappings =
    [
        // Xbox One S por Bluetooth (firmware antiguo): SDL tiene la entrada
        // 050000005e040000e002000000783f00 pero el GUID de Windows difiere.
        (0x045E, 0x02E0, XboxOneSControllerMapping),
        (0x045E, 0x02EA, XboxOneSControllerMapping),
        (0x045E, 0x02FD, XboxOneSControllerMapping)
    ];

    // Layout real del driver HIDAPI de SDL3 para este mando (verificado
    // empíricamente): 11 botones (índices = orden de botones de gamepad SDL),
    // cruceta por hat h0, y ejes en orden LX, LY, LT, RX, RY, RT.
    private const string XboxOneSControllerMapping =
        "a:b0,b:b1,back:b4,dpdown:h0.4,dpleft:h0.8,dpright:h0.2,dpup:h0.1," +
        "guide:b5,leftshoulder:b9,leftstick:b7,lefttrigger:a2," +
        "leftx:a0,lefty:a1,rightshoulder:b10,rightstick:b8,righttrigger:a5," +
        "rightx:a3,righty:a4,start:b6,x:b2,y:b3,";

    private readonly HashSet<string> _extraMappingAttempts = new(StringComparer.Ordinal);
    private readonly Action<string>? _diagnosticLog;
    private readonly GameInputExtraButtonService? _extraButtons;

    public Sdl2GamepadDetectionService(
        Action<string>? diagnosticLog = null,
        GameInputExtraButtonService? extraButtons = null)
    {
        _diagnosticLog = diagnosticLog;
        _extraButtons = extraButtons;
    }

    private IntPtr TryOpenGameController(int joystickIndex, ConnectedGamepad device)
    {
        if (NativeMethods.SDL_IsGameController(joystickIndex) != 1)
        {
            TryAddExtraMapping(device);
            int isController = NativeMethods.SDL_IsGameController(joystickIndex);
            _diagnosticLog?.Invoke(
                $"Comprobación de mapeo extra «{device.Name}»: IsGameController={isController}.");
            if (isController != 1)
            {
                return IntPtr.Zero;
            }
        }

        IntPtr controller = NativeMethods.SDL_GameControllerOpen(joystickIndex);
        if (controller == IntPtr.Zero)
        {
            _diagnosticLog?.Invoke(
                $"SDL_GameControllerOpen falló para «{device.Name}»: {SDL.SDL_GetError()}");
        }

        return controller;
    }

    private void TryAddExtraMapping(ConnectedGamepad device)
    {
        if (device.SdlGuid is null ||
            device.VendorId is not ushort vendorId ||
            device.ProductId is not ushort productId ||
            !_extraMappingAttempts.Add(device.SdlGuid))
        {
            return;
        }

        foreach ((ushort vid, ushort pid, string mappingBody) in ExtraGamepadMappings)
        {
            if (vid != vendorId || pid != productId)
            {
                continue;
            }

            string mapping = $"{device.SdlGuid},{device.Name},{mappingBody}";
            int result = NativeMethods.SDL_GameControllerAddMapping(mapping);
            _diagnosticLog?.Invoke(result >= 0
                ? $"Se añadió un mapeo SDL adicional para «{device.Name}» (GUID={device.SdlGuid})."
                : $"No se pudo añadir el mapeo SDL adicional para «{device.Name}»: {SDL.SDL_GetError()}");
            return;
        }
    }

    private void CleanupDeviceState(string deviceKey, int instanceId)
    {
        _rumbleGenerations.Remove(deviceKey);
        _rumblePendingStopGeneration.Remove(deviceKey);
        if (_rumbleStopTimers.Remove(deviceKey, out System.Windows.Threading.DispatcherTimer? timer))
        {
            timer.Stop();
        }

        _batteryProbeLastMs.Remove(deviceKey);
        _touchpadInstanceIds.Remove(instanceId);
    }

    private static void CloseJoystick(OpenJoystick openJoystick)
    {
        if (openJoystick.GameControllerHandle != IntPtr.Zero)
        {
            NativeMethods.SDL_GameControllerClose(openJoystick.GameControllerHandle);
        }

        SDL.SDL_JoystickClose(openJoystick.Handle);
    }

    private static GamepadInputSnapshot ReadMappedInput(IntPtr gameController, IntPtr joystick)
    {
        (int Index, string Name)[] axisNames =
        [
            (0, "Stick izq. X"),
            (1, "Stick izq. Y"),
            (2, "Stick der. X"),
            (3, "Stick der. Y"),
            (4, "Gatillo izq."),
            (5, "Gatillo der.")
        ];
        var axes = new List<GamepadAxisState>(axisNames.Length);
        foreach ((int axis, string name) in axisNames)
        {
            if (NativeMethods.SDL_GameControllerHasAxis(gameController, axis) == 0)
            {
                continue;
            }

            short rawValue = NativeMethods.SDL_GameControllerGetAxis(gameController, axis);
            double normalizedValue = rawValue / 32767d;
            normalizedValue = Math.Clamp(normalizedValue, axis >= 4 ? 0d : -1d, 1d);
            axes.Add(new GamepadAxisState(name, normalizedValue));
        }

        (int Index, string Name)[] buttonNames =
        [
            (0, "A / Cruz"),
            (1, "B / Círculo"),
            (2, "X / Cuadrado"),
            (3, "Y / Triángulo"),
            (4, "Atrás / Share"),
            (5, "Guía / PS"),
            (6, "Inicio / Options"),
            (7, "Stick izq. (L3)"),
            (8, "Stick der. (R3)"),
            (9, "Hombro izq."),
            (10, "Hombro der."),
            (11, "Cruceta arriba"),
            (12, "Cruceta abajo"),
            (13, "Cruceta izquierda"),
            (14, "Cruceta derecha"),
            (15, "Botón extra (Misc 1)"),
            (16, "Pala 1"),
            (17, "Pala 2"),
            (18, "Pala 3"),
            (19, "Pala 4"),
            (20, "Panel táctil (clic)")
        ];
        var buttons = new List<GamepadButtonState>(buttonNames.Length);
        foreach ((int button, string name) in buttonNames)
        {
            if (NativeMethods.SDL_GameControllerHasButton(gameController, button) == 0)
            {
                continue;
            }

            buttons.Add(new GamepadButtonState(
                name,
                NativeMethods.SDL_GameControllerGetButton(gameController, button) != 0));
        }

        return new GamepadInputSnapshot
        {
            IsStandardGameController = true,
            Axes = axes,
            Buttons = buttons,
            PhysicalAxisCount = Math.Max(0, NativeMethods.SDL_JoystickNumAxes(joystick)),
            PhysicalButtonCount = Math.Max(0, NativeMethods.SDL_JoystickNumButtons(joystick)),
            Motion = ReadMotion(gameController),
            BatteryLevel = ReadBatteryLevel(joystick)
        };
    }

    /// <summary>
    /// Añade al snapshot los botones físicos extra que GameInput expone y SDL
    /// no (Share del Xbox Series, etc.), correlacionados por la ruta HID del
    /// dispositivo. Los mandos virtuales nunca reciben extras.
    /// </summary>
    private GamepadInputSnapshot MergeExtraButtons(
        GamepadInputSnapshot snapshot, ConnectedGamepad device)
    {
        if (_extraButtons is null ||
            device.IsVirtualGamepad ||
            string.IsNullOrWhiteSpace(device.DevicePath))
        {
            return snapshot;
        }

        IReadOnlyList<GamepadButtonState> extras =
            _extraButtons.GetExtraButtons(device.DevicePath);
        if (extras.Count == 0)
        {
            return snapshot;
        }

        var merged = new List<GamepadButtonState>(snapshot.Buttons.Count + extras.Count);
        merged.AddRange(snapshot.Buttons);
        var existing = new HashSet<string>(StringComparer.Ordinal);
        foreach (GamepadButtonState button in snapshot.Buttons)
        {
            existing.Add(button.Name);
        }

        bool added = false;
        foreach (GamepadButtonState extra in extras)
        {
            if (existing.Add(extra.Name))
            {
                merged.Add(extra);
                added = true;
            }
        }

        return added ? snapshot with { Buttons = merged } : snapshot;
    }

    /// <summary>
    /// En el DualSense el botón Misc1 de SDL es el micrófono físico: se
    /// renombra para que aparezca como «Micrófono» en Tester, remapeo y
    /// combos en lugar del genérico «Botón extra (Misc 1)».
    /// </summary>
    private static GamepadInputSnapshot RenameDualSenseButtons(
        GamepadInputSnapshot snapshot, ConnectedGamepad device)
    {
        if (device.Name?.Contains("DualSense", StringComparison.OrdinalIgnoreCase) != true ||
            !snapshot.Buttons.Any(button => button.Name == "Botón extra (Misc 1)"))
        {
            return snapshot;
        }

        var buttons = snapshot.Buttons
            .Select(button => button.Name == "Botón extra (Misc 1)"
                ? button with { Name = "Micrófono" }
                : button)
            .ToList();
        return snapshot with { Buttons = buttons };
    }

    private static GamepadInputSnapshot ReadRawInput(IntPtr joystick)
    {
        int axisCount = Math.Max(0, NativeMethods.SDL_JoystickNumAxes(joystick));
        int buttonCount = Math.Max(0, NativeMethods.SDL_JoystickNumButtons(joystick));
        var axes = new List<GamepadAxisState>(axisCount);
        for (int axis = 0; axis < axisCount; axis++)
        {
            short rawValue = NativeMethods.SDL_JoystickGetAxis(joystick, axis);
            double normalizedValue = Math.Clamp(rawValue / 32767d, -1d, 1d);
            axes.Add(new GamepadAxisState($"Eje {axis}", normalizedValue));
        }

        var buttons = new List<GamepadButtonState>(buttonCount);
        for (int button = 0; button < buttonCount; button++)
        {
            buttons.Add(new GamepadButtonState(
                $"Botón {button}",
                NativeMethods.SDL_JoystickGetButton(joystick, button) != 0));
        }

        return new GamepadInputSnapshot
        {
            IsStandardGameController = false,
            Axes = axes,
            Buttons = buttons,
            PhysicalAxisCount = axisCount,
            PhysicalButtonCount = buttonCount,
            BatteryLevel = ReadBatteryLevel(joystick)
        };
    }

    private TouchpadState? ReadTouchpad(OpenJoystick openJoystick, int instanceId)
    {
        var fingers = new List<TouchpadFingerState>(2);
        var diagnostics = new StringBuilder();
        bool hasTouchpad;

        if (openJoystick.GameControllerHandle != IntPtr.Zero)
        {
            int touchpads = NativeMethods.SDL_GameControllerGetNumTouchpads(
                openJoystick.GameControllerHandle);
            diagnostics.Append($"touchpads={touchpads}");
            for (int touchpad = 0; touchpad < touchpads && fingers.Count < 2; touchpad++)
            {
                int count = NativeMethods.SDL_GameControllerGetNumTouchpadFingers(
                    openJoystick.GameControllerHandle, touchpad);
                diagnostics.Append($" tp{touchpad}.slots={count}");
                for (int i = 0; i < count && fingers.Count < 2; i++)
                {
                    int result = NativeMethods.SDL_GameControllerGetTouchpadFinger(
                        openJoystick.GameControllerHandle, touchpad, i,
                        out byte state, out float x, out float y, out float pressure);
                    diagnostics.Append($" f{i}[r={result},s={state},x={x:F2},y={y:F2},p={pressure:F2}]");
                    if (result == 0 && state != 0)
                    {
                        fingers.Add(new TouchpadFingerState
                        {
                            Active = true,
                            X = Math.Clamp(x, 0f, 1f),
                            Y = Math.Clamp(y, 0f, 1f),
                            Id = i,
                            Pressure = Math.Clamp(pressure, 0f, 1f)
                        });
                    }
                }
            }

            if (fingers.Count > 0)
            {
                hasTouchpad = true;
            }
            else
            {
                int type = NativeMethods.SDL_GameControllerGetType(openJoystick.GameControllerHandle);
                hasTouchpad = type is 4 or 7 ||
                    (type == 0 && openJoystick.Device.VendorId == 0x054C);
            }
        }
        else
        {
            long touchId = FindTrackpadTouchDevice();
            if (touchId != 0)
            {
                int count = NativeMethods.SDL_GetNumTouchFingers(touchId);
                for (int i = 0; i < count && fingers.Count < 2; i++)
                {
                    IntPtr fingerPtr = NativeMethods.SDL_GetTouchFinger(touchId, i);
                    if (fingerPtr != IntPtr.Zero)
                    {
                        fingers.Add(ToTouchpadFinger(
                            Marshal.PtrToStructure<NativeMethods.SdlFinger>(fingerPtr)));
                    }
                }
            }

            if (fingers.Count > 0)
            {
                hasTouchpad = true;
                _touchpadInstanceIds.Add(instanceId);
            }
            else
            {
                hasTouchpad = _touchpadInstanceIds.Contains(instanceId);
            }
        }

        return new TouchpadState
        {
            HasTouchpad = hasTouchpad,
            Finger0 = fingers.Count > 0 ? fingers[0] : null,
            Finger1 = fingers.Count > 1 ? fingers[1] : null,
            Diagnostics = diagnostics.Length > 0 ? diagnostics.ToString() : null
        };
    }

    private static long FindTrackpadTouchDevice()
    {
        long found = 0;
        int count = 0;
        int devices = NativeMethods.SDL_GetNumTouchDevices();
        for (int i = 0; i < devices; i++)
        {
            long touchId = NativeMethods.SDL_GetTouchDevice(i);
            if (touchId == 0 || NativeMethods.SDL_GetTouchDeviceType(touchId) != 1)
            {
                continue;
            }

            found = touchId;
            count++;
        }

        return count == 1 ? found : 0;
    }

    private static TouchpadFingerState ToTouchpadFinger(in NativeMethods.SdlFinger finger) => new()
    {
        Active = true,
        X = Math.Clamp(finger.X, 0d, 1d),
        Y = Math.Clamp(finger.Y, 0d, 1d),
        Id = (int)finger.Id,
        Pressure = Math.Clamp(finger.Pressure, 0f, 1f)
    };

    private void RefreshBatteryReadings()
    {
        long now = Environment.TickCount64;
        int xinputDeviceCount = _openJoysticks.Values.Count(o => o.Device.VendorId == 0x045E);
        List<int>? xinputSlots = null;

        foreach (KeyValuePair<int, OpenJoystick> pair in _openJoysticks.ToArray())
        {
            OpenJoystick openJoystick = pair.Value;
            string key = openJoystick.Device.DeviceKey;
            // Mientras la batería no tenga un nivel fiable se sondea a ritmo
            // rápido: algunos mandos tardan en reportar datos o devuelven
            // 0 % de forma espuria (p. ej. Xbox Series por XInput).
            bool awaitingBatteryData = openJoystick.Device.BatteryPending;
            long interval = awaitingBatteryData
                ? BatteryProbeRetryIntervalMs
                : BatteryProbeIntervalMs;
            if (_batteryProbeLastMs.TryGetValue(key, out long last) && now - last < interval)
            {
                continue;
            }

            _batteryProbeLastMs[key] = now;

            int xinputUserIndex = -1;
            if (openJoystick.Device.VendorId == 0x045E)
            {
                try
                {
                    xinputUserIndex = NativeMethods.SDL_JoystickGetPlayerIndex(openJoystick.Handle);
                }
                catch
                {
                    xinputUserIndex = -1;
                }

                if (xinputUserIndex < 0)
                {
                    // Primero se busca el slot del único mando inalámbrico con
                    // batería: los virtuales y los de cable reportan
                    // WIRED/DISCONNECTED y no interfieren aunque ocupen slots.
                    xinputUserIndex = GamepadBatteryProbe.FindSingleBatteryXInputSlot();
                }

                if (xinputUserIndex < 0)
                {
                    xinputSlots ??= GamepadBatteryProbe.GetConnectedXInputUserIndices();
                    if (xinputSlots.Count == 1 && xinputDeviceCount == 1)
                    {
                        xinputUserIndex = xinputSlots[0];
                    }
                }
            }

            BatteryReading reading = GamepadBatteryProbe.Probe(openJoystick.Handle, openJoystick.Device, xinputUserIndex);
            // «Vacío» (0 %) también se considera pendiente: un mando
            // conectado no puede estar realmente al 0 %, así que se sigue
            // sondeando hasta obtener un nivel fiable.
            bool batteryPending = !openJoystick.Device.IsVirtualGamepad &&
                reading.Level is GamepadBatteryLevel.Unknown or GamepadBatteryLevel.Empty;
            ConnectedGamepad updated = openJoystick.Device with
            {
                BatteryLevel = reading.Level,
                BatteryPercent = reading.Percent,
                BatteryCharging = reading.Charging,
                BatteryPending = batteryPending
            };
            _openJoysticks[pair.Key] = openJoystick with { Device = updated };
        }
    }
    private static GamepadBatteryLevel ReadBatteryLevel(IntPtr joystick)
    {
        try
        {
            return GamepadBatteryProbe.MapSdlPowerLevel(NativeMethods.SDL_JoystickCurrentPowerLevel(joystick));

        }
        catch (EntryPointNotFoundException)
        {
            return GamepadBatteryLevel.Unknown;
        }
    }

    internal static GamepadConnectionTransport DetectConnectionTransport(
        string? devicePath,
        ushort? vendorId,
        ushort? productId)
    {
        return DeviceTransportResolver.Resolve(devicePath, vendorId ?? 0, productId ?? 0);
    }
    private static MotionSensorData? ReadMotion(IntPtr gameController)
    {
        try
        {
            bool hasAccelerometer = NativeMethods.SDL_GameControllerHasSensor(
                gameController, NativeMethods.SDL_SENSOR_ACCEL) == 1;
            bool hasGyroscope = NativeMethods.SDL_GameControllerHasSensor(
                gameController, NativeMethods.SDL_SENSOR_GYRO) == 1;
            if (!hasAccelerometer && !hasGyroscope)
            {
                return null;
            }

            bool accelEnabled = IsSensorEnabled(gameController, NativeMethods.SDL_SENSOR_ACCEL);
            bool gyroEnabled = IsSensorEnabled(gameController, NativeMethods.SDL_SENSOR_GYRO);
            if (hasAccelerometer && !accelEnabled)
            {
                EnableSensor(gameController, NativeMethods.SDL_SENSOR_ACCEL);
                accelEnabled = IsSensorEnabled(gameController, NativeMethods.SDL_SENSOR_ACCEL);
            }

            if (hasGyroscope && !gyroEnabled)
            {
                EnableSensor(gameController, NativeMethods.SDL_SENSOR_GYRO);
                gyroEnabled = IsSensorEnabled(gameController, NativeMethods.SDL_SENSOR_GYRO);
            }

            var accel = new float[3];
            var gyro = new float[3];
            bool accelOk = hasAccelerometer && accelEnabled &&
                NativeMethods.SDL_GameControllerGetSensorData(
                    gameController, NativeMethods.SDL_SENSOR_ACCEL, accel, accel.Length) == 0;
            bool gyroOk = hasGyroscope && gyroEnabled &&
                NativeMethods.SDL_GameControllerGetSensorData(
                    gameController, NativeMethods.SDL_SENSOR_GYRO, gyro, gyro.Length) == 0;
            if (!accelOk && !gyroOk)
            {
                return new MotionSensorData
                {
                    HasAccelerometer = hasAccelerometer,
                    HasGyroscope = hasGyroscope,
                    AccelerometerEnabled = accelEnabled,
                    GyroscopeEnabled = gyroEnabled
                };
            }

            return new MotionSensorData
            {
                HasAccelerometer = hasAccelerometer && accelOk,
                HasGyroscope = hasGyroscope && gyroOk,
                AccelerometerEnabled = accelEnabled,
                GyroscopeEnabled = gyroEnabled,
                AccelXMs2 = accelOk ? accel[0] : 0d,
                AccelYMs2 = accelOk ? accel[1] : 0d,
                AccelZMs2 = accelOk ? accel[2] : 0d,
                GyroPitchRadS = gyroOk ? gyro[0] : 0d,
                GyroYawRadS = gyroOk ? gyro[1] : 0d,
                GyroRollRadS = gyroOk ? gyro[2] : 0d
            };
        }
        catch (EntryPointNotFoundException)
        {
            return null;
        }
    }

    private static bool IsSensorEnabled(IntPtr gameController, int sensorType)
    {
        try
        {
            return NativeMethods.SDL_GameControllerIsSensorEnabled(gameController, sensorType) == 1;
        }
        catch (EntryPointNotFoundException)
        {
            return false;
        }
    }

    private static bool EnableSensor(IntPtr gameController, int sensorType)
    {
        try
        {
            return NativeMethods.SDL_GameControllerHasSensor(gameController, sensorType) == 1 &&
                NativeMethods.SDL_GameControllerSetSensorEnabled(gameController, sensorType, 1) == 0;
        }
        catch (EntryPointNotFoundException)
        {
            return false;
        }
    }

    private static bool TryParseDeviceKey(string deviceKey, out int instanceId)
    {
        const string prefix = "SDL2:";
        instanceId = -1;
        return deviceKey.StartsWith(prefix, StringComparison.Ordinal) &&
            int.TryParse(deviceKey.AsSpan(prefix.Length), out instanceId);
    }

    private void PumpEvents()
    {
        VerifyOwnerThread();
        SDL.SDL_PumpEvents();
    }

    private void VerifyOwnerThread()
    {
        if (Environment.CurrentManagedThreadId != _ownerThreadId)
        {
            throw new InvalidOperationException(
                "Las operaciones de SDL2 deben ejecutarse en el hilo que creó el servicio.");
        }
    }

    private static string? GetOptionalString(IntPtr joystick, Func<IntPtr, IntPtr> getter)
    {
        try
        {
            IntPtr value = getter(joystick);
            string? text = value == IntPtr.Zero ? null : Marshal.PtrToStringUTF8(value);
            return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
        }
        catch (EntryPointNotFoundException)
        {
            return null;
        }
    }

    private static string? GetJoystickPath(IntPtr joystick)
    {
        IntPtr value = NativeMethods.SDL_JoystickPath(joystick);
        string? text = value == IntPtr.Zero ? null : Marshal.PtrToStringUTF8(value);
        return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
    }

    private static string? GetSdlGuid(IntPtr joystick)
    {
        try
        {
            SdlJoystickGuid guid = NativeMethods.SDL_JoystickGetGUID(joystick);
            var buffer = new StringBuilder(33);
            NativeMethods.SDL_JoystickGetGUIDString(guid, buffer, buffer.Capacity);
            string value = buffer.ToString();
            return string.IsNullOrWhiteSpace(value) ? null : value;
        }
        catch (EntryPointNotFoundException)
        {
            return null;
        }
    }

    /// <summary>
    /// Equivalente binario de SDL_JoystickGUID/SDL_GUID (16 bytes). Se pasa
    /// por valor a las funciones SDL, igual que el struct nativo.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct SdlJoystickGuid
    {
        public ulong Low;
        public ulong High;
    }

    private static class NativeMethods
    {
        internal const int SDL_ENABLE = 1;

        [DllImport("SDL2.dll", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int SDL_JoystickEventState(int state);

        [DllImport("SDL2.dll", CallingConvention = CallingConvention.Cdecl,
            EntryPoint = "SDL_SetHint")]
        internal static extern int SDL_SetHint([MarshalAs(UnmanagedType.LPUTF8Str)] string name,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string value);

        [DllImport("SDL2.dll", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int SDL_PollEvent([Out] byte[] events);

        [DllImport("SDL2.dll", CallingConvention = CallingConvention.Cdecl)]
        internal static extern void SDL_JoystickUpdate();

        [DllImport("SDL2.dll", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int SDL_JoystickGetDeviceInstanceID(int deviceIndex);

        [DllImport("SDL2.dll", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int SDL_JoystickGetAttached(IntPtr joystick);
        [DllImport("SDL2", CallingConvention = CallingConvention.Cdecl, EntryPoint = "SDL_JoystickGetPlayerIndex")]
        internal static extern int SDL_JoystickGetPlayerIndex(IntPtr joystick);

        [DllImport("SDL2", CallingConvention = CallingConvention.Cdecl, EntryPoint = "SDL_JoystickCurrentPowerLevel")]
        internal static extern int SDL_JoystickCurrentPowerLevel(IntPtr joystick);

        [DllImport("SDL2.dll", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int SDL_JoystickInstanceID(IntPtr joystick);

        [DllImport("SDL2.dll", CallingConvention = CallingConvention.Cdecl)]
        internal static extern IntPtr SDL_JoystickGetSerial(IntPtr joystick);

        [DllImport("SDL2.dll", CallingConvention = CallingConvention.Cdecl)]
        internal static extern IntPtr SDL_JoystickPath(IntPtr joystick);

        [DllImport("SDL2.dll", CallingConvention = CallingConvention.Cdecl)]
        internal static extern SdlJoystickGuid SDL_JoystickGetGUID(IntPtr joystick);

        [DllImport("SDL2.dll", CallingConvention = CallingConvention.Cdecl,
            EntryPoint = "SDL_JoystickGetGUIDString")]
        internal static extern void SDL_JoystickGetGUIDString(
            SdlJoystickGuid guid,
            StringBuilder pszGUID,
            int cbGUID);

        [DllImport("SDL2.dll", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int SDL_JoystickNumAxes(IntPtr joystick);

        [DllImport("SDL2.dll", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int SDL_JoystickNumButtons(IntPtr joystick);

        [DllImport("SDL2.dll", CallingConvention = CallingConvention.Cdecl)]
        internal static extern short SDL_JoystickGetAxis(IntPtr joystick, int axis);

        [DllImport("SDL2.dll", CallingConvention = CallingConvention.Cdecl)]
        internal static extern byte SDL_JoystickGetButton(IntPtr joystick, int button);

        [DllImport("SDL2.dll", CallingConvention = CallingConvention.Cdecl)]
        internal static extern void SDL_GameControllerUpdate();

        [DllImport("SDL2.dll", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int SDL_IsGameController(int joystickIndex);

        [DllImport("SDL2.dll", CallingConvention = CallingConvention.Cdecl)]
        internal static extern IntPtr SDL_GameControllerOpen(int joystickIndex);

        [DllImport("SDL2.dll", CallingConvention = CallingConvention.Cdecl,
            EntryPoint = "SDL_GameControllerAddMapping")]
        internal static extern int SDL_GameControllerAddMapping(
            [MarshalAs(UnmanagedType.LPUTF8Str)] string mapping);

        [DllImport("SDL2.dll", CallingConvention = CallingConvention.Cdecl)]
        internal static extern void SDL_GameControllerClose(IntPtr gameController);

        [DllImport("SDL2.dll", CallingConvention = CallingConvention.Cdecl)]
        internal static extern short SDL_GameControllerGetAxis(IntPtr gameController, int axis);

        [DllImport("SDL2.dll", CallingConvention = CallingConvention.Cdecl)]
        internal static extern byte SDL_GameControllerGetButton(IntPtr gameController, int button);

        [DllImport("SDL2.dll", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int SDL_GameControllerHasAxis(IntPtr gameController, int axis);

        [DllImport("SDL2.dll", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int SDL_GameControllerHasButton(IntPtr gameController, int button);

        [DllImport("SDL2.dll", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int SDL_GameControllerHasRumble(IntPtr gameController);

        [DllImport("SDL2.dll", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int SDL_GameControllerRumble(
            IntPtr gameController, ushort lowFrequencyRumble, ushort highFrequencyRumble, uint durationMs);

        [DllImport("SDL2.dll", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int SDL_GameControllerHasRumbleTriggers(IntPtr gameController);

        [DllImport("SDL2.dll", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int SDL_GameControllerRumbleTriggers(
            IntPtr gameController, short leftTrigger, short rightTrigger, uint durationMs);

        [DllImport("SDL2.dll", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int SDL_JoystickHasRumble(IntPtr joystick);

        [DllImport("SDL2.dll", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int SDL_JoystickRumble(
            IntPtr joystick, ushort lowFrequencyRumble, ushort highFrequencyRumble, uint durationMs);

        internal const int SDL_SENSOR_ACCEL = 1;
        internal const int SDL_SENSOR_GYRO = 2;

        [DllImport("SDL2.dll", CallingConvention = CallingConvention.Cdecl)]
        internal static extern void SDL_SensorUpdate();

        [DllImport("SDL2.dll", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int SDL_GameControllerHasSensor(IntPtr gameController, int type);

        [DllImport("SDL2.dll", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int SDL_GameControllerIsSensorEnabled(IntPtr gameController, int type);

        [DllImport("SDL2.dll", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int SDL_GameControllerSetSensorEnabled(IntPtr gameController, int type, int enabled);

        [DllImport("SDL2.dll", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int SDL_GameControllerGetSensorData(
            IntPtr gameController, int type, [Out] float[] data, int numValues);

        [DllImport("SDL2.dll", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int SDL_GameControllerGetSensorDataWithTimestamp(
            IntPtr gameController, int type, [Out] float[] data, int numValues, out ulong timestamp);

        [DllImport("SDL2.dll", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int SDL_GameControllerGetType(IntPtr gameController);

        [DllImport("SDL2.dll", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int SDL_GameControllerGetNumTouchpads(IntPtr gameController);

        [DllImport("SDL2.dll", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int SDL_GameControllerGetNumTouchpadFingers(
            IntPtr gameController, int touchpad);

        [DllImport("SDL2.dll", CallingConvention = CallingConvention.Cdecl,
            EntryPoint = "SDL_GameControllerGetTouchpadFinger")]
        internal static extern int SDL_GameControllerGetTouchpadFinger(
            IntPtr gameController, int touchpad, int finger,
            out byte state, out float x, out float y, out float pressure);

        [DllImport("SDL2.dll", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int SDL_GetNumTouchDevices();

        [DllImport("SDL2.dll", CallingConvention = CallingConvention.Cdecl)]
        internal static extern long SDL_GetTouchDevice(int index);

        [DllImport("SDL2.dll", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int SDL_GetTouchDeviceType(long touchID);

        [DllImport("SDL2.dll", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int SDL_GetNumTouchFingers(long touchID);

        [DllImport("SDL2.dll", CallingConvention = CallingConvention.Cdecl)]
        internal static extern IntPtr SDL_GetTouchFinger(long touchID, int index);

        [StructLayout(LayoutKind.Sequential)]
        internal struct SdlFinger
        {
            public long Id;
            public float X;
            public float Y;
            public float Pressure;
        }
    }

    private sealed record OpenJoystick(
        IntPtr Handle,
        IntPtr GameControllerHandle,
        ConnectedGamepad Device);
}
