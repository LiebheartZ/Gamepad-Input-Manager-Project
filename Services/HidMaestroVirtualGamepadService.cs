using System.Collections.Concurrent;
using System.Reflection;
using System.Security.Principal;
using GDM.Models;
using Microsoft.Win32;
using GDM.Services.Abstractions;
using HIDMaestro;

namespace GDM.Services;

public sealed class HidMaestroVirtualGamepadService : IVirtualGamepadService
{
    private readonly IGamepadInputService _inputService;
    private readonly IAppLogService? _logService;
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private readonly ConcurrentDictionary<string, VirtualControllerSession> _sessions =
        new(StringComparer.Ordinal);
    private bool _isDisposed;

    public event Action<string, int, int>? RumbleReceived;
    public event Action<string, VirtualTriggerEffect>? TriggerEffectReceived;
    public event Action? VirtualParentageChanged;

    public bool IsRunning => !_sessions.IsEmpty;
    public IReadOnlyCollection<string> RunningDeviceKeys => _sessions.Keys.ToArray();
    public bool IsAdministrator => IsAdministratorProcess();
    public string? SourceDeviceName => _sessions.Values.FirstOrDefault()?.Device.Name;

    public HidMaestroVirtualGamepadService(
        IGamepadInputService inputService,
        IAppLogService? logService = null)
    {
        _inputService = inputService ?? throw new ArgumentNullException(nameof(inputService));
        _logService = logService;
    }

    public bool CleanupOrphanedVirtualControllers()
    {
        if (_isDisposed)
        {
            return false;
        }

        try
        {
            HMContext.RemoveAllVirtualControllers();
            return true;
        }
        catch
        {
            return false;
        }
    }
    public bool IsRunningFor(string deviceKey) =>
        _sessions.ContainsKey(deviceKey);

    public string? GetRunningVirtualGamepadType(string deviceKey) =>
        _sessions.TryGetValue(deviceKey, out VirtualControllerSession? session)
            ? session.VirtualGamepadType
            : null;

    public IReadOnlyCollection<(ushort VendorId, ushort ProductId)> GetRunningVirtualIdentities(
        string virtualGamepadType)
    {
        var identities = new List<(ushort VendorId, ushort ProductId)>();
        foreach (VirtualControllerSession session in _sessions.Values)
        {
            if (string.Equals(
                    session.VirtualGamepadType,
                    virtualGamepadType,
                    StringComparison.Ordinal))
            {
                identities.Add(((ushort)session.OutputProfile.VendorId, (ushort)session.OutputProfile.ProductId));
            }
        }

        return identities;
    }

    public ConnectedGamepad? GetSourceDeviceForVirtualDevice(ConnectedGamepad virtualDevice)
    {
        ArgumentNullException.ThrowIfNull(virtualDevice);
        return FindSessionForVirtualDevice(virtualDevice)?.Device;
    }

    /// <summary>
    /// True cuando el dispositivo casa con una sesión virtual por evidencia
    /// fuerte (ruta HID registrada o identidad GDM-…), sin el respaldo
    /// ambiguo por VID/PID. Sirve para clasificarlo como mando virtual aunque
    /// su ruta no lleve el token HIDMAESTRO (p. ej. la función XUSB del 360).
    /// </summary>
    public bool IsConfirmedVirtualDevice(ConnectedGamepad device)
    {
        ArgumentNullException.ThrowIfNull(device);
        foreach (VirtualControllerSession candidate in _sessions.Values)
        {
            if (candidate.MatchesVirtualDevicePath(device.DevicePath))
            {
                return true;
            }

            if (candidate.OutputProfile.VendorId == (ushort)(device.VendorId ?? 0) &&
                candidate.OutputProfile.ProductId == (ushort)(device.ProductId ?? 0) &&
                MatchesControllerIdentity(device, candidate.ControllerName))
            {
                return true;
            }
        }

        // Clasificación agresiva: un dispositivo aún reportado por XInput
        // (ruta "XInput#N", sin \?\HID resuelto) que coincide por fabricante
        // y PID de interfaz con una sesión Xbox en curso se trata como
        // virtual al instante, sin esperar a que Windows registre su
        // interfaz HID. Acepta el riesgo de clasificar mal un mando Xbox
        // real del mismo tipo conectado a la vez.
        if (IsUnresolvedXInputDevice(device))
        {
            foreach (VirtualControllerSession candidate in _sessions.Values)
            {
                if (SessionMatchesUnresolvedXInput(candidate, device))
                {
                    return true;
                }
            }
        }

        return false;
    }

    public bool IsVirtualDeviceConnected(string deviceKey)
    {
        if (!_sessions.TryGetValue(deviceKey, out VirtualControllerSession? session))
        {
            return false;
        }

        try
        {
            HMPortSet ports = session.Controller.Ports;
            return ports.Count == 0 || ports.Any(port => port.IsConnected);
        }
        catch
        {
            return true;
        }
    }

    public GamepadInputSnapshot? TryGetVirtualOutputSnapshot(ConnectedGamepad virtualDevice)
    {
        ArgumentNullException.ThrowIfNull(virtualDevice);
        VirtualControllerSession? session = FindSessionForVirtualDevice(virtualDevice);
        return session?.LastSubmittedState is { } state
            ? HidMaestroGamepadMapper.CreateDisplaySnapshot(
                state, session.OutputProfile, session.VirtualGamepadType)
            : null;
    }

    private VirtualControllerSession? FindSessionForVirtualDevice(ConnectedGamepad virtualDevice)
    {
        // Coincidencia exacta por ruta HID registrada al crear el virtual:
        // inmune a ambigüedades de VID/PID y a mandos reportados por XInput.
        foreach (VirtualControllerSession candidate in _sessions.Values)
        {
            if (candidate.MatchesVirtualDevicePath(virtualDevice.DevicePath))
            {
                return candidate;
            }
        }

        bool unresolvedXInput = IsUnresolvedXInputDevice(virtualDevice);
        VirtualControllerSession? match = null;
        int matches = 0;
        foreach (VirtualControllerSession candidate in _sessions.Values)
        {
            bool vidPidMatch =
                candidate.OutputProfile.VendorId == (ushort)(virtualDevice.VendorId ?? 0) &&
                candidate.OutputProfile.ProductId == (ushort)(virtualDevice.ProductId ?? 0);
            if (!vidPidMatch &&
                !(unresolvedXInput && SessionMatchesUnresolvedXInput(candidate, virtualDevice)))
            {
                continue;
            }

            if (MatchesControllerIdentity(virtualDevice, candidate.ControllerName))
            {
                return candidate;
            }

            match ??= candidate;
            matches++;
        }

        // Sin coincidencia de identidad solo se acepta el respaldo cuando hay
        // una única sesión candidata: con varias del mismo VID/PID (p. ej. un
        // mando real junto a su virtual) elegir la primera sería incorrecto.
        // Excepción: un dispositivo aún sin ruta HID (XInput#N) se asocia de
        // forma agresiva a la primera sesión que case, porque su identidad
        // exacta no se conoce hasta que Windows termine de enumerarlo.
        return matches == 1 || unresolvedXInput ? match : null;
    }

    /// <summary>
    /// True cuando SDL aún no ha resuelto la ruta HID del dispositivo y lo
    /// reporta como "XInput#N" (o sin ruta): la ventana en la que un mando
    /// virtual Xbox puede aparecer antes de que se registre su interfaz.
    /// </summary>
    private static bool IsUnresolvedXInputDevice(ConnectedGamepad device) =>
        device.DevicePath is null ||
        !device.DevicePath.StartsWith(@"\\?\", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Coincidencia agresiva para mandos virtuales Xbox aún vistos por XInput:
    /// SDL reporta el VID/PID de la interfaz XInput (p. ej. 045E/028E en el
    /// 360), no el del perfil de salida, así que se acepta cualquier PID de
    /// interfaz Xbox conocido. Los virtuales Sony nunca aparecen como XInput.
    /// </summary>
    private static bool SessionMatchesUnresolvedXInput(
        VirtualControllerSession session, ConnectedGamepad device) =>
        VirtualGamepadTypes.IsXbox(session.VirtualGamepadType) &&
        device.VendorId == 0x045E &&
        device.ProductId is ushort productId &&
        (productId == session.OutputProfile.ProductId ||
         HidDevicePathResolver.IsXboxXInputInterfaceProductId(productId));

    private static bool MatchesControllerIdentity(ConnectedGamepad device, string controllerName) =>
        ContainsOrdinal(device.Name, controllerName) ||
        ContainsOrdinal(device.SerialNumber, controllerName) ||
        ContainsOrdinal(device.DevicePath, controllerName);

    private static bool ContainsOrdinal(string? haystack, string needle) =>
        haystack is not null &&
        haystack.Contains(needle, StringComparison.OrdinalIgnoreCase);

    public bool RebindDevice(string previousDeviceKey, ConnectedGamepad device)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(previousDeviceKey);
        ArgumentNullException.ThrowIfNull(device);
        if (previousDeviceKey == device.DeviceKey)
        {
            return IsRunningFor(previousDeviceKey);
        }

        _lifecycleGate.Wait();
        try
        {
            if (!_sessions.TryRemove(previousDeviceKey, out VirtualControllerSession? session))
            {
                return false;
            }

            ConnectedGamepad previousDevice = session.Device;
            session.Device = device;
            if (_sessions.TryAdd(device.DeviceKey, session))
            {
                return true;
            }

            session.Device = previousDevice;
            if (!_sessions.TryAdd(previousDeviceKey, session))
            {
                session.Context.Dispose();
            }

            return false;
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    public async Task StartAsync(
        ConnectedGamepad device,
        string virtualGamepadType,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(device);
        GamepadInputSnapshot? snapshot = await _inputService.ReadInputAsync(
            device.DeviceKey,
            cancellationToken);
        if (snapshot is null)
        {
            throw new InvalidOperationException("El mando seleccionado ya no está conectado.");
        }

        await StartAsync(device, snapshot, null, virtualGamepadType, cancellationToken);
    }

    public async Task StartAsync(
        ConnectedGamepad device,
        GamepadInputSnapshot initialSnapshot,
        ControllerProfile? mappingProfile,
        string virtualGamepadType,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(initialSnapshot);
        string normalizedType = VirtualGamepadTypes.Normalize(virtualGamepadType);
        if (!initialSnapshot.IsStandardGameController)
        {
            throw new InvalidOperationException(
                "SDL no reconoce un mapeo estándar para este mando. No se iniciará una salida virtual con controles sin asignar.");
        }

        if (!IsAdministratorProcess())
        {
            throw new UnauthorizedAccessException(
                "HIDMaestro necesita permisos de administrador para crear un mando virtual.");
        }

        // La creación del contexto HIDMaestro es la parte lenta (driver +
        // dispositivo virtual). Se hace fuera del gate para no bloquear
        // RebindDevice/StopAsync mientras tanto; el registro sigue siendo
        // atómico dentro del gate.
        HashSet<string>? hidMaestroPathsBeforeCreate = null;
        int profileVendorId = 0;
        int profileProductId = 0;
        VirtualControllerSession session = await Task.Run(() =>
        {
            var context = new HMContext();
            try
            {
                context.LoadDefaultProfiles();
                HMProfile outputProfile = context.GetProfile(
                        VirtualGamepadTypes.HidMaestroProfileId(normalizedType))
                    ?? throw new InvalidOperationException(
                        $"HIDMaestro no incluye el perfil de mando virtual {VirtualGamepadTypes.DisplayName(normalizedType)}.");
                if (!context.IsDriverInstalled)
                {
                    context.InstallDriver();
                }

                if (!context.IsDriverInstalled)
                {
                    throw new InvalidOperationException(
                        "HIDMaestro no pudo confirmar que su controlador quedó instalado.");
                }

                VirtualDeviceStrings? usbStrings =
                    VirtualGamepadTypes.UsbStringsFor(normalizedType);
                if (usbStrings is { } strings)
                {
                    outputProfile = new HMProfileBuilder()
                        .FromProfile(outputProfile)
                        .DeviceDescription(strings.DeviceDescription)
                        .ProductString(strings.ProductString)
                        .ManufacturerString(strings.ManufacturerString)
                        .Build();
                }

                if (VirtualGamepadTypes.IsSony(normalizedType))
                {
                    TryArmExtendedReport(outputProfile);
                }

                // Foto de las rutas HIDMaestro existentes: las que aparezcan
                // tras CreateController son las de este mando virtual y sirven
                // para identificarlo exactamente aunque SDL lo reporte por
                // XInput o con VID/PID ambiguos.
                hidMaestroPathsBeforeCreate = HidDevicePathResolver
                    .EnumerateHidInterfacePaths()
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                profileVendorId = Convert.ToInt32(outputProfile.VendorId);
                profileProductId = Convert.ToInt32(outputProfile.ProductId);

                string controllerName = $"GDM-{Guid.NewGuid():N}";
                HMController controller = context.CreateController(
                    outputProfile,
                    controllerName);
                ClearDirectInputNameCache(outputProfile);
                return new VirtualControllerSession(
                    context,
                    controller,
                    outputProfile,
                    device,
                    mappingProfile,
                    normalizedType,
                    controllerName);
            }
            catch
            {
                context.Dispose();
                throw;
            }
        }, cancellationToken);

        await _lifecycleGate.WaitAsync(cancellationToken);
        try
        {
            if (_isDisposed || _sessions.ContainsKey(device.DeviceKey))
            {
                session.Context.Dispose();
                ObjectDisposedException.ThrowIf(_isDisposed, this);
                throw new InvalidOperationException(
                    "Este mando físico ya tiene una salida virtual en ejecución.");
            }

            session.Controller.OutputReceived += (_, packet) => OnOutputPacket(session, packet);
            session.Controller.OutputDecoded += (_, args) => OnOutputDecoded(session, args);

            try
            {
                HMGamepadState initialState = HidMaestroGamepadMapper.CreateState(
                    initialSnapshot,
                    session.OutputProfile,
                    mappingProfile,
                    session.VirtualGamepadType);
                session.Controller.SubmitState(initialState);
                session.LastSubmittedState = initialState;
            }
            catch
            {
                session.Context.Dispose();
                throw;
            }

            if (!_sessions.TryAdd(device.DeviceKey, session))
            {
                session.Context.Dispose();
                throw new InvalidOperationException(
                    "No se pudo registrar la salida virtual para este mando físico.");
            }

            _ = CaptureVirtualDevicePathsAsync(
                session,
                hidMaestroPathsBeforeCreate,
                profileVendorId,
                profileProductId);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    /// <summary>
    /// Espera a que el devnode HID del mando virtual se registre y guarda en
    /// la sesión las rutas de interfaz que no existían antes de crearlo.
    /// </summary>
    private async Task CaptureVirtualDevicePathsAsync(
        VirtualControllerSession session,
        HashSet<string>? pathsBeforeCreate,
        int profileVendorId,
        int profileProductId)
    {
        try
        {
            int emptyStreak = 0;
            bool found = false;
            // El XUSB del Xbox 360 puede tardar varios segundos en enumerar
            // todas sus interfaces: se sondea ~4 s y, tras el primer hallazgo,
            // dos sondeos más para capturar las interfaces hermanas.
            for (int round = 0; round < 14; round++)
            {
                // Sondeos más juntos al principio: la mayoría de dispositivos
                // registra su ruta HID en el primer medio segundo.
                await Task.Delay(round < 4 ? 120 : 300);
                // Se aceptan rutas HIDMaestro explícitas y también rutas HID
                // nuevas del mismo fabricante que el perfil: los tipos que
                // exponen función XUSB (p. ej. Xbox 360, cuyo PID de interfaz
                // difiere del PID de producto) no llevan el token «HIDMAESTRO».
                // La foto previa descarta dispositivos que ya existían.
                string[] fresh = HidDevicePathResolver
                    .EnumerateHidInterfacePaths()
                    .Where(path => pathsBeforeCreate?.Contains(path) != true &&
                        (path.Contains("HIDMAESTRO", StringComparison.OrdinalIgnoreCase) ||
                         HidDevicePathResolver.PathMatchesVidPid(
                             path, profileVendorId, profileProductId) ||
                         HidDevicePathResolver.PathMatchesVendorId(
                             path, profileVendorId)))
                    .ToArray();
                if (fresh.Length > 0)
                {
                    session.RegisterVirtualDevicePaths(fresh);
                    found = true;
                    emptyStreak = 0;
                    _logService?.Write(
                        DiagnosticLogLevel.Information,
                        "HIDMaestro",
                        $"Rutas del mando virtual ({session.VirtualGamepadType}) " +
                        $"ronda={round}: [{string.Join(" | ", fresh)}]");
                }
                else if (found && ++emptyStreak >= 2)
                {
                    // Dos sondeos seguidos sin novedades tras el primer hallazgo.
                    break;
                }
            }

            if (session.VirtualDevicePaths.Count == 0)
            {
                _logService?.Write(
                    DiagnosticLogLevel.Warning,
                    "HIDMaestro",
                    $"No se capturaron rutas HID para el mando virtual " +
                    $"({session.VirtualGamepadType}); el emparejamiento usará " +
                    "el respaldo por VID/PID.");
            }
            else
            {
                VirtualParentageChanged?.Invoke();
            }
        }
        catch
        {
            // El etiquetado es una ayuda de diagnóstico/ordenación: si falla,
            // el emparejamiento sigue funcionando por VID/PID e identidad.
        }
    }

    public void SubmitInputSnapshot(ConnectedGamepad device, GamepadInputSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(snapshot);
        if (_sessions.TryGetValue(device.DeviceKey, out VirtualControllerSession? session))
        {
            Submit(session, snapshot, session.MappingProfile);
        }
    }

    public void SubmitInputSnapshot(
        ConnectedGamepad device,
        GamepadInputSnapshot snapshot,
        ControllerProfile? mappingProfile,
        IReadOnlyCollection<string>? additionalTargetButtons = null,
        int? motionIntervalMs = null)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(snapshot);
        if (_sessions.TryGetValue(device.DeviceKey, out VirtualControllerSession? session))
        {
            Submit(session, snapshot, mappingProfile, additionalTargetButtons, motionIntervalMs);
        }
    }

    public async Task StopAsync(
        string deviceKey,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceKey);
        VirtualControllerSession? session;
        await _lifecycleGate.WaitAsync(cancellationToken);
        try
        {
            _sessions.TryRemove(deviceKey, out session);
        }
        finally
        {
            _lifecycleGate.Release();
        }

        if (session is null)
        {
            return;
        }

        SubmitNeutralState(session);
        Task disposeTask = Task.Run(() => session.Context.Dispose());
        await Task.WhenAny(disposeTask, Task.Delay(TimeSpan.FromSeconds(20)));
    }

    public async Task StopAllAsync(CancellationToken cancellationToken = default)
    {
        VirtualControllerSession[] sessions;
        await _lifecycleGate.WaitAsync(cancellationToken);
        try
        {
            sessions = _sessions.Values.ToArray();
            foreach (string deviceKey in _sessions.Keys)
            {
                _sessions.TryRemove(deviceKey, out _);
            }
        }
        finally
        {
            _lifecycleGate.Release();
        }

        var disposeTasks = new List<Task>(sessions.Length);
        foreach (VirtualControllerSession session in sessions)
        {
            SubmitNeutralState(session);
            disposeTasks.Add(Task.Run(() => session.Context.Dispose()));
        }

        // Los contextos HIDMaestro pueden tardar en liberarse; los
        // destruimos en paralelo y esperamos como máximo 20 s en total.
        if (disposeTasks.Count > 0)
        {
            await Task.WhenAll(disposeTasks.Select(
                task => Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(20)))));
        }
    }

    public void Dispose()
    {
        if (_isDisposed)
        {
            return;
        }

        _isDisposed = true;
        VirtualControllerSession[] sessions = _sessions.Values.ToArray();
        foreach (string deviceKey in _sessions.Keys)
        {
            _sessions.TryRemove(deviceKey, out _);
        }

        foreach (VirtualControllerSession session in sessions)
        {
            _ = Task.Run(() =>
            {
                try
                {
                    session.Context.Dispose();
                }
                catch
                {
                }
            });
        }

        _lifecycleGate.Dispose();
    }


    private static void TryArmExtendedReport(HMProfile profile)
    {
        try
        {
            object? inner = profile.GetType()
                .GetProperty("Inner", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
                ?.GetValue(profile);
            object? extended = inner?.GetType()
                .GetProperty("ExtendedReport", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
                ?.GetValue(inner);
            extended?.GetType()
                .GetProperty("AlwaysArmed", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                ?.SetValue(extended, true);
        }
        catch
        {
        }
    }

    // DirectInput/joy.cpl cachean el nombre del mando en
    // HKCU\...\Joystick\OEM\VID_xxxx&PID_yyyy (valor OEMName) la primera vez
    // que ven el VID/PID. Si el perfil cambia sus strings USB, la caché
    // seguiría mostrando el nombre antiguo; se elimina para forzar refresco.
    private static void ClearDirectInputNameCache(HMProfile profile)
    {
        try
        {
            using RegistryKey? oemKey = Registry.CurrentUser.OpenSubKey(
                @"System\CurrentControlSet\Control\MediaProperties\PrivateProperties\Joystick\OEM",
                writable: true);
            oemKey?.DeleteSubKeyTree(
                $"VID_{profile.VendorId:X4}&PID_{profile.ProductId:X4}",
                throwOnMissingSubKey: false);
        }
        catch
        {
            // Best-effort: si la caché no se puede limpiar, el nombre viejo
            // puede persistir en joy.cpl pero el dispositivo sigue funcionando.
        }
    }

    private void OnOutputPacket(VirtualControllerSession session, HMOutputPacket packet)
    {
        ReadOnlySpan<byte> data = packet.Data.Span;
        if (VirtualGamepadTypes.IsXbox(session.VirtualGamepadType) ||
            VirtualGamepadTypes.IsSony(session.VirtualGamepadType))
        {
            LogOutputPacket(session, packet);
        }

        if (packet.Source == HMOutputSource.XInput && data.Length >= 4)
        {
            // Paquete de salida del companion XUSB (xbox-360-wired/type2):
            // data[0..1]=cabecera, data[2]=motor izquierdo, data[3]=motor
            // derecho (bytes 0-255), data[4]=flag constante. Confirmado en
            // gdm.log: prueba 900ms → [00 00 FF FF 02].
            EmitRumble(session, data[2], data[3]);
            return;
        }

        if (packet.Source is HMOutputSource.HidOutput or HMOutputSource.HidFeature)
        {
            if (VirtualGamepadTypes.IsXbox(session.VirtualGamepadType) &&
                packet.ReportId == 0x0F && data.Length >= 4)
            {
                // XboxGIP (One/Series, driverMode xinputhid): reporte de
                // salida 0x0F; data[2]=motor izquierdo, data[3]=motor derecho
                // en escala 0-100. La parada llega como (0,0).
                EmitRumble(
                    session,
                    Math.Clamp(data[2] * 255 / 100, 0, 255),
                    Math.Clamp(data[3] * 255 / 100, 0, 255));
                return;
            }

            TryEmitDs4Rumble(session, packet.ReportId, data);
        }
    }

    private void LogOutputPacket(VirtualControllerSession session, HMOutputPacket packet)
    {
        if (_logService is null)
        {
            return;
        }

        long now = Environment.TickCount64;
        if (now - session.LastOutputLogMs < 250)
        {
            return;
        }

        session.LastOutputLogMs = now;
        ReadOnlySpan<byte> data = packet.Data.Span;
        int length = Math.Min(data.Length, 40);
        var hex = new char[length * 3];
        for (int i = 0; i < length; i++)
        {
            hex[i * 3] = Convert.ToHexString(data.Slice(i, 1))[0];
            hex[i * 3 + 1] = Convert.ToHexString(data.Slice(i, 1))[1];
            hex[i * 3 + 2] = ' ';
        }

        _logService.Write(
            DiagnosticLogLevel.Information,
            "HIDMaestro",
            $"Salida ({session.VirtualGamepadType}): source={packet.Source} " +
            $"reportId=0x{packet.ReportId:X2} len={data.Length} data=[{new string(hex).TrimEnd()}]");
    }

    // DualShock 4: el host envía el reporte de efectos por HID.
    // packet.Data excluye el ReportId.
    //   USB (ID 5):  Data[0]=0x07 magic; Data[3]=motor derecho (alta freq);
    //                Data[4]=motor izquierdo (baja freq); Data[5..7]=LED RGB.
    //   BT  (ID 17): Data[0] bits 0xC0; Data[2]=0x03 flags; Data[5]=derecho;
    //                Data[6]=izquierdo; CRC al final (se ignora).
    private void TryEmitDs4Rumble(VirtualControllerSession session, byte reportId, ReadOnlySpan<byte> data)
    {
        int rightIndex;
        int leftIndex;
        if (reportId == 5 && data.Length >= 5 && data[0] == 0x07)
        {
            rightIndex = 3;
            leftIndex = 4;
        }
        else if (reportId == 17 && data.Length >= 7 && (data[0] & 0xC0) == 0xC0)
        {
            rightIndex = 5;
            leftIndex = 6;
        }
        else
        {
            return;
        }

        // ucRumbleLeft = motor grande de baja frecuencia; ucRumbleRight = pequeño de alta.
        EmitRumble(session, data[leftIndex], data[rightIndex]);
    }

    private void OnOutputDecoded(VirtualControllerSession session, HMOutputDecodedEventArgs args)
    {
        if (args.Fields.TryGetValue("leftMotor", out object? low) &&
            args.Fields.TryGetValue("rightMotor", out object? high))
        {
            LogDecodedRumble(session, low, high, args);
            EmitRumble(session, ToByte(low), ToByte(high));
        }

        TryEmitTriggerEffect(session, args);
    }

    // DualSense: el perfil «dualsense» declara extendedOutputReport 0x02 con
    // campos rightTriggerEffect/leftTriggerEffect (modo + 10 parámetros) y
    // validFlag0/validFlag1. Los bits 0x04/0x08 de validFlag0 habilitan los
    // grupos de gatillo derecho/izquierdo; sin el bit, el grupo no se aplica
    // en el mando físico y hay que emitir el canal «off» si antes estaba activo.
    private void TryEmitTriggerEffect(VirtualControllerSession session, HMOutputDecodedEventArgs args)
    {
        IReadOnlyDictionary<string, object> fields = args.Fields;
        bool hasAdaptive =
            fields.ContainsKey("leftTriggerEffect") ||
            fields.ContainsKey("rightTriggerEffect");

        if (!hasAdaptive)
        {
            TryEmitImpulseTrigger(session, fields);
            return;
        }

        // flag0 ausente → null (heurística); presente → bit por canal.
        int? flag0 = fields.TryGetValue("validFlag0", out object? flag0Value)
            ? ToByte(flag0Value)
            : null;

        AdaptiveTriggerChannel? left = TryReadAdaptiveChannel(
            fields,
            "leftTriggerEffect",
            flag0 is null ? null : (flag0.Value & 0x08) != 0);
        AdaptiveTriggerChannel? right = TryReadAdaptiveChannel(
            fields,
            "rightTriggerEffect",
            flag0 is null ? null : (flag0.Value & 0x04) != 0);

        if (left is null && right is null)
        {
            return;
        }

        if (TriggerEffectReceived is null)
        {
            return;
        }

        var effect = new VirtualTriggerEffect(
            LeftAdaptive: left,
            RightAdaptive: right);
        foreach (Action<string, VirtualTriggerEffect> handler in
            TriggerEffectReceived.GetInvocationList())
        {
            try
            {
                handler(session.Device.DeviceKey, effect);
            }
            catch
            {
            }
        }
    }

    private static AdaptiveTriggerChannel? TryReadAdaptiveChannel(
        IReadOnlyDictionary<string, object> fields,
        string key,
        bool? enabledByFlag)
    {
        if (!fields.TryGetValue(key, out object? value) ||
            TryReadBytes(value) is not { Length: > 0 } bytes)
        {
            return null;
        }

        // enabledByFlag == false: el informe no aplica ese grupo, aunque los
        // bytes traigan restos de un efecto anterior — reenviarlos
        // resucitaría un efecto terminado. enabledByFlag == null (sin
        // validFlag0): solo se reenvía si hay datos no nulos.
        if (enabledByFlag == false)
        {
            return null;
        }
        if (enabledByFlag is null && bytes.All(b => b == 0))
        {
            return null;
        }

        byte mode = bytes[0];
        int paramCount = Math.Min(bytes.Length - 1, 10);
        byte[] parameters = new byte[paramCount];
        Array.Copy(bytes, 1, parameters, 0, paramCount);
        return new AdaptiveTriggerChannel(mode, parameters);
    }

    // Xbox (intento): los perfiles Xbox no declaran extendedOutputReport,
    // así que los impulse triggers solo pueden llegar como campos decodificados
    // por el resolvedor GIP interno de HIDMaestro o quedar invisibles. Se
    // exploran nombres plausibles y se reenvían como nivel 0..1.
    private void TryEmitImpulseTrigger(
        VirtualControllerSession session,
        IReadOnlyDictionary<string, object> fields)
    {
        float? left = TryReadImpulse(fields, "left");
        float? right = TryReadImpulse(fields, "right");
        if (left is null && right is null)
        {
            LogDecodedFieldNamesOnce(session, fields);
            return;
        }

        if (TriggerEffectReceived is null)
        {
            return;
        }

        var effect = new VirtualTriggerEffect(
            LeftImpulse: left,
            RightImpulse: right);
        foreach (Action<string, VirtualTriggerEffect> handler in
            TriggerEffectReceived.GetInvocationList())
        {
            try
            {
                handler(session.Device.DeviceKey, effect);
            }
            catch
            {
            }
        }
    }

    private static float? TryReadImpulse(
        IReadOnlyDictionary<string, object> fields, string side)
    {
        foreach ((string key, object value) in fields)
        {
            if (!key.StartsWith(side, StringComparison.OrdinalIgnoreCase) ||
                !key.Contains("rigger", StringComparison.OrdinalIgnoreCase) &&
                !key.Contains("mpulse", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (value is int or long or float or double or byte or short)
            {
                double raw = Convert.ToDouble(value);
                // GameInput usa 0..1; algunos decoders reportan 0..100 o 0..255.
                float normalized = raw <= 1.0
                    ? (float)Math.Clamp(raw, 0, 1)
                    : raw <= 100.0
                        ? (float)Math.Clamp(raw / 100.0, 0, 1)
                        : (float)Math.Clamp(raw / 255.0, 0, 1);
                return normalized;
            }
        }

        return null;
    }

    private void LogDecodedFieldNamesOnce(
        VirtualControllerSession session,
        IReadOnlyDictionary<string, object> fields)
    {
        if (_logService is null || session.LoggedDecodedFields)
        {
            return;
        }

        session.LoggedDecodedFields = true;
        string names = string.Join(", ", fields.Keys);
        _logService.Write(
            DiagnosticLogLevel.Information,
            "HIDMaestro",
            $"Campos decodificados ({session.VirtualGamepadType}): [{names}]");
    }

    private static byte[]? TryReadBytes(object? value) => value switch
    {
        null => null,
        byte[] array => array,
        ReadOnlyMemory<byte> memory => memory.ToArray(),
        System.Collections.Generic.IEnumerable<byte> sequence => sequence.ToArray(),
        _ => null
    };

    private void LogDecodedRumble(
        VirtualControllerSession session,
        object? low,
        object? high,
        HMOutputDecodedEventArgs args)
    {
        if (_logService is null)
        {
            return;
        }

        long now = Environment.TickCount64;
        if (now - session.LastDecodedRumbleLogMs < 250)
        {
            return;
        }

        session.LastDecodedRumbleLogMs = now;
        string fields = string.Join(
            ", ",
            args.Fields.Select(pair => $"{pair.Key}={pair.Value}"));
        _logService.Write(
            DiagnosticLogLevel.Information,
            "HIDMaestro",
            $"Rumble decodificado ({session.VirtualGamepadType}): " +
            $"left={low} right={high}; campos=[{fields}]");
    }

    private void EmitRumble(VirtualControllerSession session, int low, int high)
    {
        long now = Environment.TickCount64;
        // Los paquetes de parada (0,0) siempre pasan: son la señal que
        // detiene la vibración reenviada; si el throttle los tragara, el
        // hold físico seguiría vibrando hasta expirar por silencio.
        if (now - session.LastRumbleEmitMs < 50 && (low != 0 || high != 0))
        {
            return;
        }

        session.LastRumbleEmitMs = now;
        if (RumbleReceived is null)
        {
            return;
        }

        foreach (Action<string, int, int> handler in RumbleReceived.GetInvocationList())
        {
            try
            {
                handler(session.Device.DeviceKey, low, high);
            }
            catch
            {
            }
        }
    }

    private static int ToByte(object? value) => value switch
    {
        byte b => b,
        _ => Math.Clamp(Convert.ToInt32(value ?? 0), 0, 255),
    };

    private static void Submit(
        VirtualControllerSession session,
        GamepadInputSnapshot snapshot,
        ControllerProfile? mappingProfile,
        IReadOnlyCollection<string>? additionalTargetButtons = null,
        int? motionIntervalMs = null)
    {
        HMGamepadState state = HidMaestroGamepadMapper.CreateState(
            snapshot,
            session.OutputProfile,
            mappingProfile,
            session.VirtualGamepadType,
            additionalTargetButtons,
            ResolveMotion(session, snapshot.Motion, motionIntervalMs));
        if (session.LastSubmittedState is { } lastState && StatesEqual(lastState, state))
        {
            session.MappingProfile = mappingProfile;
            return;
        }

        session.Controller.SubmitState(state);
        session.LastSubmittedState = state;
        session.MappingProfile = mappingProfile;
    }

    private static void SubmitNeutralState(VirtualControllerSession session)
    {
        try
        {
            session.Controller.SubmitState(new HMGamepadState
            {
                Axes = HMGamepadStateHelpers.StandardAxes(
                    session.OutputProfile,
                    leftStickX: 0.5f,
                    leftStickY: 0.5f,
                    rightStickX: 0.5f,
                    rightStickY: 0.5f,
                    leftTrigger: 0f,
                    rightTrigger: 0f),
                Buttons = HMButton.None,
                Hat = HMHat.None
            });
            session.LastSubmittedState = null;
        }
        catch
        {
        }
    }

    private static MotionSensorData? ResolveMotion(
        VirtualControllerSession session,
        MotionSensorData? fresh,
        int? intervalMs)
    {
        if (!VirtualGamepadTypes.IsSony(session.VirtualGamepadType) ||
            intervalMs is null or <= 0)
        {
            session.LastMotion = null;
            session.LastMotionSubmitMs = 0;
            return null;
        }

        long now = Environment.TickCount64;
        if (fresh is null)
        {
            return session.LastMotion;
        }

        if (session.LastMotionSubmitMs == 0 ||
            now - session.LastMotionSubmitMs >= intervalMs.Value)
        {
            session.LastMotion = fresh;
            session.LastMotionSubmitMs = now;
            return fresh;
        }

        return session.LastMotion ?? fresh;
    }

    private static bool StatesEqual(HMGamepadState first, HMGamepadState second)
    {
        if (first.Buttons != second.Buttons || first.Hat != second.Hat ||
            first.Axes is null || second.Axes is null ||
            first.Axes.Count != second.Axes.Count)
        {
            return false;
        }

        foreach ((HMAxis axis, float value) in first.Axes)
        {
            if (!second.Axes.TryGetValue(axis, out float other) || other != value)
            {
                return false;
            }
        }

        return first.AccelX == second.AccelX && first.AccelY == second.AccelY &&
            first.AccelZ == second.AccelZ && first.GyroPitch == second.GyroPitch &&
            first.GyroYaw == second.GyroYaw && first.GyroRoll == second.GyroRoll &&
            first.AccelGX == second.AccelGX && first.AccelGY == second.AccelGY &&
            first.AccelGZ == second.AccelGZ && first.GyroDpsX == second.GyroDpsX &&
            first.GyroDpsY == second.GyroDpsY && first.GyroDpsZ == second.GyroDpsZ &&
            first.BatteryLevel == second.BatteryLevel &&
            first.BatteryCharging == second.BatteryCharging &&
            first.BatteryFull == second.BatteryFull &&
            TouchFingerEqual(
                first.TouchpadFinger0Active, first.TouchpadFinger0X, first.TouchpadFinger0Y,
                first.TouchpadFinger0Id, first.TouchpadFinger0Pressure,
                second.TouchpadFinger0Active, second.TouchpadFinger0X, second.TouchpadFinger0Y,
                second.TouchpadFinger0Id, second.TouchpadFinger0Pressure) &&
            TouchFingerEqual(
                first.TouchpadFinger1Active, first.TouchpadFinger1X, first.TouchpadFinger1Y,
                first.TouchpadFinger1Id, first.TouchpadFinger1Pressure,
                second.TouchpadFinger1Active, second.TouchpadFinger1X, second.TouchpadFinger1Y,
                second.TouchpadFinger1Id, second.TouchpadFinger1Pressure);
    }

    private static bool TouchFingerEqual(
        bool firstActive, ushort firstX, ushort firstY, byte firstId, float firstPressure,
        bool secondActive, ushort secondX, ushort secondY, byte secondId, float secondPressure) =>
        firstActive == secondActive && firstX == secondX && firstY == secondY &&
        firstId == secondId && firstPressure == secondPressure;

    private static bool IsAdministratorProcess()
    {
        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    private sealed class VirtualControllerSession(
        HMContext context,
        HMController controller,
        HMProfile outputProfile,
        ConnectedGamepad device,
        ControllerProfile? mappingProfile,
        string virtualGamepadType,
        string controllerName)
    {
        public HMContext Context { get; } = context;
        public HMController Controller { get; } = controller;
        public HMProfile OutputProfile { get; } = outputProfile;
        public ConnectedGamepad Device { get; set; } = device;
        public ControllerProfile? MappingProfile { get; set; } = mappingProfile;
        public string VirtualGamepadType { get; } = virtualGamepadType;
        public string ControllerName { get; } = controllerName;
        public HMGamepadState? LastSubmittedState { get; set; }
        public long LastRumbleEmitMs;
        public long LastOutputLogMs;
        public long LastDecodedRumbleLogMs;
        public bool LoggedDecodedFields;
        public MotionSensorData? LastMotion { get; set; }
        public long LastMotionSubmitMs;
        private readonly HashSet<string> _virtualDevicePaths = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Rutas de interfaz HID registradas para este mando virtual al crearlo.
        /// Permiten identificar el dispositivo exacto aunque SDL lo reporte por
        /// XInput o con VID/PID ambiguos.
        /// </summary>
        public IReadOnlyCollection<string> VirtualDevicePaths => _virtualDevicePaths;

        public void RegisterVirtualDevicePaths(IEnumerable<string> paths)
        {
            foreach (string path in paths)
            {
                _virtualDevicePaths.Add(path);
            }
        }

        public bool MatchesVirtualDevicePath(string? devicePath) =>
            devicePath is not null &&
            _virtualDevicePaths.Any(registered =>
                string.Equals(registered, devicePath, StringComparison.OrdinalIgnoreCase) ||
                devicePath.Contains(registered, StringComparison.OrdinalIgnoreCase) ||
                registered.Contains(devicePath, StringComparison.OrdinalIgnoreCase));
    }
}
