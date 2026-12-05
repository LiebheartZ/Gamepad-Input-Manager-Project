using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using GDM.Models;
using GDM.Services;
using GDM.Services.Abstractions;

namespace GDM.ViewModels;

public sealed class TesterViewModel : INotifyPropertyChanged
{
    private readonly IGamepadInputService? _inputService;
    private readonly IVirtualGamepadService? _virtualGamepadService;
    private readonly Func<ConnectedGamepad, bool>? _requestElevatedVirtualGamepad;
    private readonly Func<ConnectedGamepad, string>? _resolveVirtualGamepadType;
    private readonly Action<string>? _logInputError;
    private readonly Action<string>? _logInputInfo;
    private readonly AsyncCommand _selectDeviceCommand;
    private readonly AsyncCommand _startVirtualGamepadCommand;
    private readonly AsyncCommand _stopVirtualGamepadCommand;
    private readonly AsyncCommand _rumbleWeakCommand;
    private readonly AsyncCommand _rumbleStrongCommand;
    private readonly AsyncCommand _rumbleStopCommand;
    private readonly AsyncCommand _triggerWeaponLeftCommand;
    private readonly AsyncCommand _triggerWeaponRightCommand;
    private readonly AsyncCommand _triggerVibrationLeftCommand;
    private readonly AsyncCommand _triggerVibrationRightCommand;
    private readonly AsyncCommand _triggerFeedbackLeftCommand;
    private readonly AsyncCommand _triggerFeedbackRightCommand;
    private readonly AsyncCommand _triggerOffCommand;
    private readonly AsyncCommand _impulseLeftCommand;
    private readonly AsyncCommand _impulseRightCommand;
    private readonly AsyncCommand _impulseBothCommand;
    private readonly ISonyControllerLedService? _ledService;
    private readonly GameInputExtraButtonService? _gameInputService;
    private int _triggerTestGeneration;
    private ConnectedGamepad? _selectedDevice;
    private GamepadInputSnapshot? _inputSnapshot;
    private string _inputStatus = "Selecciona un mando conectado para leer sus entradas.";
    private string _virtualGamepadStatus = "La salida virtual está detenida.";
    private string? _lastErrorDeviceKey;
    private bool _isReading;
    private bool _motionTestActive;
    private bool _isStartingVirtualGamepad;

    public event PropertyChangedEventHandler? PropertyChanged;

    public ObservableCollection<ConnectedGamepad> Devices { get; } = [];
    public ICommand SelectDeviceCommand => _selectDeviceCommand;
    public ICommand StartVirtualGamepadCommand => _startVirtualGamepadCommand;
    public ICommand StopVirtualGamepadCommand => _stopVirtualGamepadCommand;
    public ICommand RumbleWeakCommand => _rumbleWeakCommand;
    public ICommand RumbleStrongCommand => _rumbleStrongCommand;
    public ICommand RumbleStopCommand => _rumbleStopCommand;
    public ICommand TriggerWeaponLeftCommand => _triggerWeaponLeftCommand;
    public ICommand TriggerWeaponRightCommand => _triggerWeaponRightCommand;
    public ICommand TriggerVibrationLeftCommand => _triggerVibrationLeftCommand;
    public ICommand TriggerVibrationRightCommand => _triggerVibrationRightCommand;
    public ICommand TriggerFeedbackLeftCommand => _triggerFeedbackLeftCommand;
    public ICommand TriggerFeedbackRightCommand => _triggerFeedbackRightCommand;
    public ICommand TriggerOffCommand => _triggerOffCommand;
    public ICommand ImpulseLeftCommand => _impulseLeftCommand;
    public ICommand ImpulseRightCommand => _impulseRightCommand;
    public ICommand ImpulseBothCommand => _impulseBothCommand;
    public ConnectedGamepad? SelectedDevice
    {
        get => _selectedDevice;
        set
        {
            if (SetProperty(ref _selectedDevice, value))
            {
                InputSnapshot = null;
                OnPropertyChanged(nameof(HasSelectedDevice));
                OnPropertyChanged(nameof(ShowNoSelectedDevice));
                OnPropertyChanged(nameof(IsSelectedDeviceVirtualGamepadRunning));
                OnPropertyChanged(nameof(CanStopVirtualGamepad));
                OnPropertyChanged(nameof(CanStartVirtualGamepad));
                OnPropertyChanged(nameof(IsSonyDevice));
                OnPropertyChanged(nameof(ShowSonyLayout));
                OnPropertyChanged(nameof(ShowXboxLayout));
                OnPropertyChanged(nameof(ShowShareXbox));
                OnPropertyChanged(nameof(ShowShareSony));
                OnPropertyChanged(nameof(IsDualSenseDevice));
                OnPropertyChanged(nameof(ShowMiscButton));
                OnPropertyChanged(nameof(ShowAdaptiveTriggerTests));
                OnPropertyChanged(nameof(ShowImpulseTriggerTests));
                OnPropertyChanged(nameof(ShowNoTriggerTests));
                _inputStatus = value is null
                    ? "Selecciona un mando conectado para leer sus entradas."
                    : _inputService is null
                        ? "La lectura de entradas SDL no está disponible."
                        : "Esperando datos de entrada...";
                OnPropertyChanged(nameof(InputStatus));
                _selectDeviceCommand.NotifyCanExecuteChanged();
                _startVirtualGamepadCommand.NotifyCanExecuteChanged();
                _stopVirtualGamepadCommand.NotifyCanExecuteChanged();
                _rumbleWeakCommand.NotifyCanExecuteChanged();
                _rumbleStrongCommand.NotifyCanExecuteChanged();
                _rumbleStopCommand.NotifyCanExecuteChanged();
                _triggerWeaponLeftCommand.NotifyCanExecuteChanged();
                _triggerWeaponRightCommand.NotifyCanExecuteChanged();
                _triggerVibrationLeftCommand.NotifyCanExecuteChanged();
                _triggerVibrationRightCommand.NotifyCanExecuteChanged();
                _triggerFeedbackLeftCommand.NotifyCanExecuteChanged();
                _triggerFeedbackRightCommand.NotifyCanExecuteChanged();
                _triggerOffCommand.NotifyCanExecuteChanged();
                _impulseLeftCommand.NotifyCanExecuteChanged();
                _impulseRightCommand.NotifyCanExecuteChanged();
                _impulseBothCommand.NotifyCanExecuteChanged();
            }
        }
    }

    public GamepadInputSnapshot? InputSnapshot
    {
        get => _inputSnapshot;
        private set
        {
            if (SetProperty(ref _inputSnapshot, value))
            {
                OnPropertyChanged(nameof(HasInputSnapshot));
                OnPropertyChanged(nameof(IsStandardGameController));
                OnPropertyChanged(nameof(CanStartVirtualGamepad));
                OnPropertyChanged(nameof(IsRawJoystick));
                OnPropertyChanged(nameof(ShowMappedDiagram));
                OnPropertyChanged(nameof(ControllerAnalysisText));
                OnPropertyChanged(nameof(PhysicalAxisCount));
                OnPropertyChanged(nameof(PhysicalButtonCount));
                OnPropertyChanged(nameof(MappedAxisCount));
                OnPropertyChanged(nameof(MappedButtonCount));
                OnPropertyChanged(nameof(HasTouchpadOrExtraButton));
                OnPropertyChanged(nameof(AxisListHeading));
                OnPropertyChanged(nameof(ButtonListHeading));
                OnPropertyChanged(nameof(LeftStickX));
                OnPropertyChanged(nameof(LeftStickY));
                OnPropertyChanged(nameof(RightStickX));
                OnPropertyChanged(nameof(RightStickY));
                OnPropertyChanged(nameof(LeftTriggerLevel));
                OnPropertyChanged(nameof(RightTriggerLevel));
                OnPropertyChanged(nameof(LeftTriggerVisualWidth));
                OnPropertyChanged(nameof(RightTriggerVisualWidth));
                OnPropertyChanged(nameof(LeftStickDotLeft));
                OnPropertyChanged(nameof(LeftStickDotTop));
                OnPropertyChanged(nameof(RightStickDotLeft));
                OnPropertyChanged(nameof(RightStickDotTop));
                OnPropertyChanged(nameof(IsFaceSouthPressed));
                OnPropertyChanged(nameof(IsFaceEastPressed));
                OnPropertyChanged(nameof(IsFaceWestPressed));
                OnPropertyChanged(nameof(IsFaceNorthPressed));
                OnPropertyChanged(nameof(IsLeftStickPressed));
                OnPropertyChanged(nameof(IsRightStickPressed));
                OnPropertyChanged(nameof(IsLeftTriggerPressed));
                OnPropertyChanged(nameof(IsRightTriggerPressed));
                OnPropertyChanged(nameof(IsTouchpadPressed));
                OnPropertyChanged(nameof(IsMiscPressed));
                OnPropertyChanged(nameof(HasMiscButton));
                OnPropertyChanged(nameof(ShowMiscButton));
                OnPropertyChanged(nameof(ShowAdaptiveTriggerTests));
                OnPropertyChanged(nameof(ShowImpulseTriggerTests));
                OnPropertyChanged(nameof(ShowNoTriggerTests));
                OnPropertyChanged(nameof(IsSelectPressed));
                OnPropertyChanged(nameof(IsStartPressed));
                OnPropertyChanged(nameof(IsHomePressed));
                OnPropertyChanged(nameof(IsDpadUpPressed));
                OnPropertyChanged(nameof(IsDpadDownPressed));
                OnPropertyChanged(nameof(IsDpadLeftPressed));
                OnPropertyChanged(nameof(IsDpadRightPressed));
                OnPropertyChanged(nameof(IsLeftShoulderPressed));
                OnPropertyChanged(nameof(IsRightShoulderPressed));
                OnPropertyChanged(nameof(IsSharePressed));
                OnPropertyChanged(nameof(HasShareButton));
                OnPropertyChanged(nameof(ShowShareXbox));
                OnPropertyChanged(nameof(ShowShareSony));
                OnPropertyChanged(nameof(MotionSensorsText));
                OnPropertyChanged(nameof(HasMotionData));
                OnPropertyChanged(nameof(MotionAccelText));
                OnPropertyChanged(nameof(MotionGyroText));
                OnPropertyChanged(nameof(MotionDotLeft));
                OnPropertyChanged(nameof(MotionDotTop));
                OnPropertyChanged(nameof(HasTouchpadSurface));
                OnPropertyChanged(nameof(TouchpadText));
                OnPropertyChanged(nameof(TouchpadFinger0Visible));
                OnPropertyChanged(nameof(TouchpadFinger0Left));
                OnPropertyChanged(nameof(TouchpadFinger0Top));
                OnPropertyChanged(nameof(TouchpadFinger1Visible));
                OnPropertyChanged(nameof(TouchpadFinger1Left));
                OnPropertyChanged(nameof(TouchpadFinger1Top));
            }
        }
    }

    public string InputStatus
    {
        get => _inputStatus;
        private set => SetProperty(ref _inputStatus, value);
    }

    public string VirtualGamepadStatus
    {
        get => _virtualGamepadStatus;
        private set => SetProperty(ref _virtualGamepadStatus, value);
    }

    public bool MotionTestActive
    {
        get => _motionTestActive;
        set
        {
            if (SetProperty(ref _motionTestActive, value))
            {
                OnPropertyChanged(nameof(MotionSensorsText));
                OnPropertyChanged(nameof(HasMotionData));
                OnPropertyChanged(nameof(MotionAccelText));
                OnPropertyChanged(nameof(MotionGyroText));
                OnPropertyChanged(nameof(MotionDotLeft));
                OnPropertyChanged(nameof(MotionDotTop));
            }
        }
    }

    public bool IsVirtualGamepadRunning => _virtualGamepadService?.IsRunning == true;
    public bool IsSelectedDeviceVirtualGamepadRunning =>
        SelectedDevice is { } device && _virtualGamepadService?.IsRunningFor(device.DeviceKey) == true;
    public bool IsStartingVirtualGamepad => _isStartingVirtualGamepad;
    public bool CanSelectDevice => !IsStartingVirtualGamepad;
    public bool CanStartVirtualGamepad =>
        SelectedDevice is not null &&
        _inputService is not null &&
        _virtualGamepadService is not null &&
        !IsSelectedDeviceVirtualGamepadRunning &&
        !IsStartingVirtualGamepad;
    public bool CanStopVirtualGamepad => IsSelectedDeviceVirtualGamepadRunning;
    public bool HasSelectedDevice => SelectedDevice is not null;
    public bool ShowNoSelectedDevice => SelectedDevice is null;
    public bool HasInputSnapshot => InputSnapshot is not null;
    public bool IsStandardGameController => InputSnapshot?.IsStandardGameController == true;
    public bool IsRawJoystick => InputSnapshot is { IsStandardGameController: false };
    public bool ShowMappedDiagram => IsStandardGameController;
    public int PhysicalAxisCount => InputSnapshot?.PhysicalAxisCount ?? 0;
    public int PhysicalButtonCount => InputSnapshot?.PhysicalButtonCount ?? 0;
    public int MappedAxisCount => InputSnapshot?.Axes.Count ?? 0;
    public int MappedButtonCount => InputSnapshot?.Buttons.Count ?? 0;
    public string ControllerAnalysisText => InputSnapshot is not { } snapshot
        ? string.Empty
        : snapshot.IsStandardGameController
            ? $"Análisis SDL: {snapshot.PhysicalAxisCount} ejes y {snapshot.PhysicalButtonCount} botones físicos; {snapshot.Axes.Count} ejes y {snapshot.Buttons.Count} controles con mapeo."
            : $"Análisis SDL: {snapshot.PhysicalAxisCount} ejes y {snapshot.PhysicalButtonCount} botones físicos detectados.";
    public bool HasTouchpadOrExtraButton => InputSnapshot?.Buttons.Any(button =>
        button.Name is "Panel táctil (clic)" or "Botón extra (Misc 1)") == true;
    public string AxisListHeading => $"Ejes detectados ({MappedAxisCount})";
    public string ButtonListHeading => $"Botones detectados ({MappedButtonCount}; {PhysicalButtonCount} físicos)";
    public double LeftStickX => GetAxisValue("Stick izq. X");
    public double LeftStickY => GetAxisValue("Stick izq. Y");
    public double RightStickX => GetAxisValue("Stick der. X");
    public double RightStickY => GetAxisValue("Stick der. Y");
    public double LeftTriggerLevel => Math.Clamp(GetAxisValue("Gatillo izq."), 0d, 1d);
    public double RightTriggerLevel => Math.Clamp(GetAxisValue("Gatillo der."), 0d, 1d);
    public double LeftTriggerVisualWidth => LeftTriggerLevel * 90d;
    public double RightTriggerVisualWidth => RightTriggerLevel * 90d;
    public double LeftStickDotLeft => 166 + LeftStickX * 24;
    public double LeftStickDotTop => 180 + LeftStickY * 24;
    public double RightStickDotLeft => 282 + RightStickX * 24;
    public double RightStickDotTop => 180 + RightStickY * 24;
    public bool IsFaceSouthPressed => IsButtonPressed("A / Cruz");
    public bool IsFaceEastPressed => IsButtonPressed("B / Círculo");
    public bool IsFaceWestPressed => IsButtonPressed("X / Cuadrado");
    public bool IsFaceNorthPressed => IsButtonPressed("Y / Triángulo");
    public bool IsLeftStickPressed =>
        IsButtonPressed("Stick izq. (L3)") || IsButtonPressed("Stick izq.");
    public bool IsRightStickPressed =>
        IsButtonPressed("Stick der. (R3)") || IsButtonPressed("Stick der.");
    public bool IsLeftTriggerPressed => LeftTriggerLevel > 0.05d;
    public bool IsRightTriggerPressed => RightTriggerLevel > 0.05d;
    public bool IsTouchpadPressed => IsButtonPressed("Panel táctil (clic)");
    public bool IsMiscPressed =>
        IsButtonPressed("Botón extra (Misc 1)") || IsButtonPressed("Micrófono");
    public bool HasMiscButton => InputSnapshot?.Buttons.Any(button =>
        button.Name is "Botón extra (Misc 1)" or "Micrófono") == true;
    public bool IsDualSenseDevice =>
        SelectedDevice?.Name.Contains("DualSense", StringComparison.OrdinalIgnoreCase) == true;
    public bool ShowMiscButton => HasMiscButton && IsDualSenseDevice;
    public bool IsSelectPressed => IsButtonPressed("Atrás / Share");
    public bool IsHomePressed => IsButtonPressed("Guía / PS") || IsButtonPressed("Guía");
    public bool IsStartPressed => IsButtonPressed("Inicio / Options");
    public bool IsDpadUpPressed => IsButtonPressed("Cruceta arriba");
    public bool IsDpadDownPressed => IsButtonPressed("Cruceta abajo");
    public bool IsDpadLeftPressed => IsButtonPressed("Cruceta izquierda");
    public bool IsDpadRightPressed => IsButtonPressed("Cruceta derecha");
    public bool IsLeftShoulderPressed =>
        IsButtonPressed("Hombro izq. (L1)") || IsButtonPressed("Hombro izq.");
    public bool IsRightShoulderPressed =>
        IsButtonPressed("Hombro der. (R1)") || IsButtonPressed("Hombro der.");
    public bool IsSharePressed => IsButtonPressed("Share");
    public bool HasShareButton =>
        InputSnapshot?.Buttons.Any(button => button.Name == "Share") == true;
    public bool IsSonyDevice => SelectedDevice?.VendorId == 0x054C;
    public bool IsXboxDevice => SelectedDevice?.VendorId == 0x045E;
    // Los gatillos adaptativos solo existen en DualSense (USB/BT); el DS4 no
    // los soporta aunque comparta fabricante.
    public bool ShowAdaptiveTriggerTests =>
        SelectedDevice is { VendorId: 0x054C } device &&
        device.Name.Contains("DualSense", StringComparison.OrdinalIgnoreCase) &&
        _ledService is not null;
    public bool ShowImpulseTriggerTests =>
        IsXboxDevice && _gameInputService?.HasDevice(SelectedDevice?.DevicePath) == true;
    public bool ShowNoTriggerTests =>
        SelectedDevice is not null &&
        !ShowAdaptiveTriggerTests &&
        !ShowImpulseTriggerTests;
    public bool ShowSonyLayout => IsSonyDevice;
    public bool ShowXboxLayout => !IsSonyDevice;
    public bool ShowShareXbox => HasShareButton && !IsSonyDevice;
    public bool ShowShareSony => HasShareButton && IsSonyDevice;

    private MotionSensorData? MotionData =>
        _motionTestActive ? InputSnapshot?.Motion : null;

    public bool HasMotionData =>
        MotionData is { } motion && (motion.HasAccelerometer || motion.HasGyroscope);

    public string MotionSensorsText
    {
        get
        {
            if (!_motionTestActive)
            {
                return "Movimiento en pausa: la prueba solo se actualiza con la ventana visible en la pestaña Tester.";
            }

            return MotionData switch
            {
                null => "Este mando no expone acelerómetro ni giróscopo (típico de Xbox o mandos sin IMU).",
                { HasAccelerometer: true, HasGyroscope: true } =>
                    $"Sensores: acelerómetro {(MotionData!.AccelerometerEnabled ? "ok" : "SIN FLUJO")}, giróscopo {(MotionData!.GyroscopeEnabled ? "ok" : "SIN FLUJO")}.",
                { HasAccelerometer: true } =>
                    $"Sensor: acelerómetro {(MotionData!.AccelerometerEnabled ? "ok" : "SIN FLUJO")}.",
                { HasGyroscope: true } =>
                    $"Sensor: giróscopo {(MotionData!.GyroscopeEnabled ? "ok" : "SIN FLUJO")}.",
                _ => "Los sensores no devuelven datos."
            };
        }
    }

    public string MotionAccelText
    {
        get
        {
            MotionSensorData? motion = MotionData;
            return motion?.HasAccelerometer == true
                ? $"Acelerómetro (m/s²): X {motion.AccelXMs2,6:F2}  Y {motion.AccelYMs2,6:F2}  Z {motion.AccelZMs2,6:F2}"
                : string.Empty;
        }
    }

    public string MotionGyroText
    {
        get
        {
            MotionSensorData? motion = MotionData;
            if (motion?.HasGyroscope != true)
            {
                return string.Empty;
            }

            const double radToDeg = 57.29577951308232;
            return $"Giróscopo (°/s): pitch {motion.GyroPitchRadS * radToDeg,7:F1}  yaw {motion.GyroYawRadS * radToDeg,7:F1}  roll {motion.GyroRollRadS * radToDeg,7:F1}";
        }
    }

    public double MotionDotLeft
    {
        get
        {
            MotionSensorData? motion = MotionData;
            if (motion?.HasAccelerometer != true)
            {
                return 60d;
            }

            double x = Math.Clamp(motion.AccelXMs2 / 9.80665, -1d, 1d);
            return 60d + x * 42d;
        }
    }

    public double MotionDotTop
    {
        get
        {
            MotionSensorData? motion = MotionData;
            if (motion?.HasAccelerometer != true)
            {
                return 60d;
            }

            double z = Math.Clamp(motion.AccelZMs2 / 9.80665, -1d, 1d);
            return 60d - z * 42d;
        }
    }

    public bool HasTouchpadSurface => InputSnapshot is not null;

    public string TouchpadText
    {
        get
        {
            TouchpadState? touchpad = InputSnapshot?.Touchpad;
            if (touchpad is not { HasTouchpad: true })
            {
                return "Táctil: sin superficie detectada.";
            }

            TouchpadFingerState? finger = touchpad.Finger0 ?? touchpad.Finger1;
            string text = finger is null
                ? "Táctil: superficie detectada, sin contacto."
                : $"Táctil: x {finger.X,5:F3}  y {finger.Y,5:F3}  presión {finger.Pressure,5:F2}";
            return touchpad.Diagnostics is { Length: > 0 } diag
                ? $"{text}  [{diag}]"
                : text;
        }
    }

    public bool TouchpadFinger0Visible =>
        InputSnapshot?.Touchpad?.Finger0?.Active == true;

    public double TouchpadFinger0Left =>
        TouchDotLeft(InputSnapshot?.Touchpad?.Finger0);

    public double TouchpadFinger0Top =>
        TouchDotTop(InputSnapshot?.Touchpad?.Finger0);

    public bool TouchpadFinger1Visible =>
        InputSnapshot?.Touchpad?.Finger1?.Active == true;

    public double TouchpadFinger1Left =>
        TouchDotLeft(InputSnapshot?.Touchpad?.Finger1);

    public double TouchpadFinger1Top =>
        TouchDotTop(InputSnapshot?.Touchpad?.Finger1);

    private static double TouchDotLeft(TouchpadFingerState? finger)
    {
        if (finger is null)
        {
            return 184d;
        }

        return 186d + Math.Clamp(finger.X, 0d, 1d) * 80d;
    }

    private static double TouchDotTop(TouchpadFingerState? finger)
    {
        if (finger is null)
        {
            return 74d;
        }

        return 56d + Math.Clamp(finger.Y, 0d, 1d) * 36d;
    }

    public TesterViewModel(
        IGamepadInputService? inputService,
        Action<string>? logInputError = null,
        IVirtualGamepadService? virtualGamepadService = null,
        Func<ConnectedGamepad, bool>? requestElevatedVirtualGamepad = null,
        Func<ConnectedGamepad, string>? resolveVirtualGamepadType = null,
        Action<string>? logInputInfo = null,
        ISonyControllerLedService? ledService = null,
        GameInputExtraButtonService? gameInputService = null)
    {
        _inputService = inputService;
        _virtualGamepadService = virtualGamepadService;
        _requestElevatedVirtualGamepad = requestElevatedVirtualGamepad;
        _resolveVirtualGamepadType = resolveVirtualGamepadType;
        _logInputError = logInputError;
        _logInputInfo = logInputInfo;
        _ledService = ledService;
        _gameInputService = gameInputService;
        if (_inputService is null)
        {
            _inputStatus = "La lectura de entradas SDL no está disponible.";
        }

        _selectDeviceCommand = new AsyncCommand(
            parameter =>
            {
                if (parameter is ConnectedGamepad device)
                {
                    SelectedDevice = device;
                }

                return Task.CompletedTask;
            },
            parameter => parameter is ConnectedGamepad device &&
                Devices.Any(candidate => candidate.DeviceKey == device.DeviceKey));
        _startVirtualGamepadCommand = new AsyncCommand(
            _ => StartVirtualGamepadAsync(),
            _ => CanStartVirtualGamepad);
        _stopVirtualGamepadCommand = new AsyncCommand(
            _ => StopVirtualGamepadAsync(),
            _ => CanStopVirtualGamepad);
        _rumbleWeakCommand = new AsyncCommand(
            _ => RumbleTestAsync(16384, 8192, 600),
            _ => CanTestRumble);
        _rumbleStrongCommand = new AsyncCommand(
            _ => RumbleTestAsync(65535, 65535, 900),
            _ => CanTestRumble);
        _rumbleStopCommand = new AsyncCommand(
            _ => RumbleTestAsync(0, 0, 60),
            _ => CanTestRumble);
        _triggerWeaponLeftCommand = TriggerTestCommand(
            AdaptiveTriggerEffects.Weapon(3, 7, 8),
            AdaptiveTriggerEffects.Off,
            "gatillo izquierdo firme");
        _triggerWeaponRightCommand = TriggerTestCommand(
            AdaptiveTriggerEffects.Off,
            AdaptiveTriggerEffects.Weapon(3, 7, 8),
            "gatillo derecho firme");
        _triggerVibrationLeftCommand = TriggerTestCommand(
            AdaptiveTriggerEffects.Vibration(2, 8, 30),
            AdaptiveTriggerEffects.Off,
            "gatillo izquierdo vibrando");
        _triggerVibrationRightCommand = TriggerTestCommand(
            AdaptiveTriggerEffects.Off,
            AdaptiveTriggerEffects.Vibration(2, 8, 30),
            "gatillo derecho vibrando");
        _triggerFeedbackLeftCommand = TriggerTestCommand(
            AdaptiveTriggerEffects.Feedback(5, 7),
            AdaptiveTriggerEffects.Off,
            "gatillo izquierdo con resistencia");
        _triggerFeedbackRightCommand = TriggerTestCommand(
            AdaptiveTriggerEffects.Off,
            AdaptiveTriggerEffects.Feedback(5, 7),
            "gatillo derecho con resistencia");
        _triggerOffCommand = new AsyncCommand(
            _ => AdaptiveTriggerTestAsync(
                AdaptiveTriggerEffects.Off,
                AdaptiveTriggerEffects.Off,
                "gatillos liberados",
                autoOff: false),
            _ => CanTestAdaptiveTriggers);
        _impulseLeftCommand = ImpulseTestCommand(1.0f, 0f, "gatillo izquierdo");
        _impulseRightCommand = ImpulseTestCommand(0f, 1.0f, "gatillo derecho");
        _impulseBothCommand = ImpulseTestCommand(1.0f, 1.0f, "ambos gatillos");
    }

    private bool CanTestRumble =>
        SelectedDevice is not null && _inputService is not null;

    private bool CanTestAdaptiveTriggers => ShowAdaptiveTriggerTests;

    private bool CanTestImpulseTriggers => ShowImpulseTriggerTests;

    private AsyncCommand TriggerTestCommand(
        AdaptiveTriggerChannel left,
        AdaptiveTriggerChannel right,
        string label) =>
        new(_ => AdaptiveTriggerTestAsync(left, right, label),
            _ => CanTestAdaptiveTriggers);

    // Los efectos adaptativos son un estado persistente en el mando: la
    // prueba los aplica y los apaga sola a los segundos para no dejar el
    // gatillo bloqueado. «Apagar gatillos» los libera al instante.
    private async Task AdaptiveTriggerTestAsync(
        AdaptiveTriggerChannel left,
        AdaptiveTriggerChannel right,
        string label,
        bool autoOff = true)
    {
        if (SelectedDevice is not { } device || _ledService is null)
        {
            return;
        }

        int generation = ++_triggerTestGeneration;
        SonyLedApplyResult result = await _ledService.TrySetAdaptiveTriggersAsync(
            device, left, right);
        InputStatus = result == SonyLedApplyResult.Applied
            ? $"Prueba de gatillo «{label}» enviada a {device.Name}. Pulsa el gatillo para sentirla."
            : $"No se pudo aplicar el efecto de gatillo ({result}).";
        (_logInputInfo ?? _logInputError)?.Invoke(
            $"Prueba gatillo adaptativo «{label}» -> {device.Name}: {result}.");

        if (!autoOff)
        {
            return;
        }

        await Task.Delay(4000);
        if (generation != _triggerTestGeneration ||
            SelectedDevice?.DeviceKey != device.DeviceKey ||
            _ledService is null)
        {
            return;
        }

        await _ledService.TrySetAdaptiveTriggersAsync(
            device, AdaptiveTriggerEffects.Off, AdaptiveTriggerEffects.Off);
        InputStatus = "Efecto de gatillo de prueba desactivado.";
    }

    private AsyncCommand ImpulseTestCommand(
        float leftLevel,
        float rightLevel,
        string label) =>
        new(_ => ImpulseTriggerTestAsync(leftLevel, rightLevel, label),
            _ => CanTestImpulseTriggers);

    // GameInput.SetRumbleState fija los cuatro motores a la vez, así que la
    // prueba de impulse también pone los de cuerpo a cero durante el pulso.
    private async Task ImpulseTriggerTestAsync(
        float leftLevel,
        float rightLevel,
        string label)
    {
        if (SelectedDevice is not { } device || _gameInputService is null)
        {
            return;
        }

        const int durationMs = 900;
        if (!_gameInputService.TrySetRumble(
                device.DevicePath, 0f, 0f, leftLevel, rightLevel))
        {
            InputStatus = "GameInput no tiene registrado este mando para impulse triggers.";
            return;
        }

        InputStatus =
            $"Impulse en {label} durante {durationMs} ms. " +
            "Aprieta los gatillos para sentirlo.";
        (_logInputInfo ?? _logInputError)?.Invoke(
            $"Prueba impulse {label} -> {device.Name}: {durationMs} ms.");

        await Task.Delay(durationMs);
        if (SelectedDevice?.DeviceKey == device.DeviceKey)
        {
            _gameInputService.TrySetRumble(device.DevicePath, 0f, 0f, 0f, 0f);
        }
    }

    private async Task RumbleTestAsync(int lowMotor, int highMotor, int durationMs)
    {
        if (SelectedDevice is not { } device || _inputService is null)
        {
            return;
        }

        bool sent = await _inputService.RumbleAsync(
            device.DeviceKey, lowMotor, highMotor, durationMs);
        (_logInputInfo ?? _logInputError)?.Invoke(
            "Prueba de vibración -> " + device.Name + ": " +
            (sent ? "enviada" : "no admitida por SDL") + " (" + durationMs + " ms).");
        if (device.IsVirtualGamepad)
        {
            InputStatus = sent
                ? $"Vibración enviada al mando virtual ({durationMs} ms). Si la salida virtual está activa y la vibración habilitada, debe llegar al mando físico."
                : "Este mando virtual no admite vibración por SDL.";
            return;
        }

        InputStatus = sent
            ? $"Vibración enviada al mando ({durationMs} ms)."
            : "Este mando no admite vibración por SDL (sin control XInput/HID con rumble).";
    }

    public void UpdateDevices(IReadOnlyList<ConnectedGamepad> devices)
    {
        string? selectedKey = SelectedDevice?.DeviceKey;
        if (Devices.SequenceEqual(devices))
        {
            return;
        }

        Devices.Clear();
        foreach (ConnectedGamepad device in devices)
        {
            Devices.Add(device);
        }

        SelectedDevice = devices.FirstOrDefault(device => device.DeviceKey == selectedKey)
            ?? devices.FirstOrDefault();
        OnPropertyChanged(nameof(ShowNoDevices));
        OnPropertyChanged(nameof(DevicesSummary));
        _selectDeviceCommand.NotifyCanExecuteChanged();
    }

    public bool ShowNoDevices => Devices.Count == 0;

    /// <summary>Resumen de la lista: mandos físicos, virtuales y ocultos por GDM.</summary>
    public string DevicesSummary
    {
        get
        {
            int physical = Devices.Count(device => !device.IsVirtualGamepad);
            int virtualCount = Devices.Count(device => device.IsVirtualGamepad);
            int hidden = Devices.Count(device => device.IsHiddenByGdm);
            return $"Físicos: {physical} · Virtuales: {virtualCount} · Ocultos por GDM: {hidden}";
        }
    }

    public async Task ReadSelectedInputAsync(CancellationToken cancellationToken = default)
    {
        if (_isReading || SelectedDevice is not { } device || _inputService is null)
        {
            return;
        }

        _isReading = true;
        try
        {
            GamepadInputSnapshot? snapshot = device.IsVirtualGamepad
                ? _virtualGamepadService?.TryGetVirtualOutputSnapshot(device)
                : await _inputService.ReadInputAsync(
                    device.DeviceKey,
                    cancellationToken);
            if (snapshot is null && device.IsVirtualGamepad)
            {
                snapshot = await _inputService.ReadInputAsync(
                    device.DeviceKey,
                    cancellationToken);
            }
            if (SelectedDevice?.DeviceKey != device.DeviceKey)
            {
                return;
            }

            if (snapshot is null)
            {
                InputSnapshot = null;
                InputStatus = device.IsHiddenByGdm
                    ? "El mando sigue conectado, pero SDL no expone sus entradas mientras está oculto por GDM."
                    : "El mando se desconectó. Actualizando la lista...";
                return;
            }

            InputSnapshot = snapshot;
            InputStatus = device.IsVirtualGamepad
                ? "Estado que GDM está enviando al mando virtual."
                : snapshot.IsStandardGameController
                    ? "SDL reconoce este mando y normaliza sus controles."
                    : "SDL no tiene un mapeo estándar para este mando. Se muestran ejes y botones físicos sin asignar nombres convencionales.";
            _lastErrorDeviceKey = null;
            if (_virtualGamepadService?.IsRunning == true)
            {
                try
                {
                    _virtualGamepadService.SubmitInputSnapshot(device, snapshot);
                }
                catch (Exception exception) when (
                    exception is InvalidOperationException or
                    IOException or
                    System.ComponentModel.Win32Exception)
                {
                    VirtualGamepadStatus = $"No se pudo actualizar la salida virtual: {exception.Message}";
                    _logInputError?.Invoke(VirtualGamepadStatus);
                    throw;
                }
            }
        }
        finally
        {
            _isReading = false;
        }
    }

    public async Task StartVirtualGamepadAsync()
    {
        if (_virtualGamepadService is null)
        {
            VirtualGamepadStatus = "El servicio HIDMaestro no está disponible.";
            return;
        }

        if (SelectedDevice is not { } device)
        {
            VirtualGamepadStatus = "Selecciona un mando conectado antes de iniciar la salida virtual.";
            return;
        }

        if (device.IsVirtualGamepad)
        {
            VirtualGamepadStatus = "No se puede usar un mando virtual como fuente de otra salida virtual.";
            return;
        }

        if (_inputService is null)
        {
            VirtualGamepadStatus = "No se puede iniciar: la lectura de entradas SDL no está disponible.";
            return;
        }

        if (IsStartingVirtualGamepad)
        {
            return;
        }

        _isStartingVirtualGamepad = true;
        OnPropertyChanged(nameof(IsStartingVirtualGamepad));
        NotifyVirtualGamepadCommands();
        try
        {
            GamepadInputSnapshot? snapshot = await _inputService.ReadInputAsync(device.DeviceKey);
            if (SelectedDevice?.DeviceKey != device.DeviceKey)
            {
                VirtualGamepadStatus = "La selección del mando cambió; vuelve a iniciar la emulación.";
                return;
            }

            if (snapshot is null)
            {
                InputSnapshot = null;
                VirtualGamepadStatus = "El mando seleccionado se desconectó. Actualiza la lista e inténtalo de nuevo.";
                return;
            }

            InputSnapshot = snapshot;
            if (!snapshot.IsStandardGameController)
            {
                VirtualGamepadStatus =
                    "No se puede iniciar: SDL no tiene un mapeo estándar para este mando.";
                return;
            }

            string virtualGamepadType = _resolveVirtualGamepadType?.Invoke(device) ??
                VirtualGamepadTypes.InferFromConnectedGamepad(device) ??
                VirtualGamepadTypes.Xbox360;
            await _virtualGamepadService.StartAsync(device, virtualGamepadType);
            UpdateVirtualGamepadState(
                $"Mando virtual {VirtualGamepadTypes.DisplayName(virtualGamepadType)} activo. El mando físico sigue conectado.");
        }
        catch (DllNotFoundException exception)
        {
            VirtualGamepadStatus = $"No se encontró SDL2 o una dependencia: {exception.Message}";
            _logInputError?.Invoke(VirtualGamepadStatus);
        }
        catch (BadImageFormatException exception)
        {
            VirtualGamepadStatus = $"La arquitectura de una dependencia no es compatible: {exception.Message}";
            _logInputError?.Invoke(VirtualGamepadStatus);
        }
        catch (EntryPointNotFoundException exception)
        {
            VirtualGamepadStatus = $"Falta una función requerida de SDL2: {exception.Message}";
            _logInputError?.Invoke(VirtualGamepadStatus);
        }
        catch (UnauthorizedAccessException exception)
        {
            if (!_virtualGamepadService.IsAdministrator)
            {
                bool relaunched = _requestElevatedVirtualGamepad?.Invoke(device) == true;
                VirtualGamepadStatus = relaunched
                    ? "GDM se volverá a abrir como administrador para iniciar el mando virtual."
                    : "No se concedieron permisos de administrador; la salida virtual no se inició.";
            }
            else
            {
                VirtualGamepadStatus =
                    $"Windows denegó una operación del controlador incluso con permisos de administrador: {exception.Message}";
                _logInputError?.Invoke(VirtualGamepadStatus);
            }
        }
        catch (InvalidOperationException exception)
        {
            VirtualGamepadStatus = exception.Message;
            _logInputError?.Invoke($"Salida virtual: {exception.Message}");
        }
        catch (IOException exception)
        {
            VirtualGamepadStatus = $"No se pudo iniciar HIDMaestro: {exception.Message}";
            _logInputError?.Invoke(VirtualGamepadStatus);
        }
        catch (System.ComponentModel.Win32Exception exception)
        {
            VirtualGamepadStatus = $"Windows no pudo iniciar el controlador virtual: {exception.Message}";
            _logInputError?.Invoke(VirtualGamepadStatus);
        }
        finally
        {
            _isStartingVirtualGamepad = false;
            OnPropertyChanged(nameof(IsStartingVirtualGamepad));
            NotifyVirtualGamepadCommands();
        }
    }

    public async Task StopVirtualGamepadAsync()
    {
        if (_virtualGamepadService is null)
        {
            return;
        }

        try
        {
            if (SelectedDevice is not { } device)
            {
                return;
            }

            await _virtualGamepadService.StopAsync(device.DeviceKey);
            UpdateVirtualGamepadState(_virtualGamepadService.IsRunning
                ? "Se detuvo la salida virtual de este mando; las demás salidas siguen activas."
                : "La salida virtual está detenida.");
        }
        catch (IOException exception)
        {
            VirtualGamepadStatus = $"No se pudo detener correctamente el mando virtual: {exception.Message}";
            _logInputError?.Invoke(VirtualGamepadStatus);
        }
        catch (InvalidOperationException exception)
        {
            VirtualGamepadStatus = $"No se pudo detener correctamente el mando virtual: {exception.Message}";
            _logInputError?.Invoke(VirtualGamepadStatus);
        }
        catch (System.ComponentModel.Win32Exception exception)
        {
            VirtualGamepadStatus = $"Windows no pudo retirar el mando virtual: {exception.Message}";
            _logInputError?.Invoke(VirtualGamepadStatus);
        }
        catch (UnauthorizedAccessException exception)
        {
            VirtualGamepadStatus = $"Windows denegó el cierre del mando virtual: {exception.Message}";
            _logInputError?.Invoke(VirtualGamepadStatus);
        }
        finally
        {
            NotifyVirtualGamepadCommands();
        }
    }

    public void ReportVirtualGamepadStatus(string status) =>
        VirtualGamepadStatus = status;

    public void Dispose()
    {
        if (_virtualGamepadService is null)
        {
            return;
        }

        _virtualGamepadService.Dispose();
    }

    public void ReportInputError(Exception exception)
    {
        string? deviceKey = SelectedDevice?.DeviceKey;
        InputStatus = $"No se pudieron leer las entradas del mando. {exception.Message}";
        if (deviceKey is not null && _lastErrorDeviceKey != deviceKey)
        {
            _lastErrorDeviceKey = deviceKey;
            _logInputError?.Invoke(InputStatus);
        }
    }

    private void UpdateVirtualGamepadState(string status)
    {
        VirtualGamepadStatus = status;
        NotifyVirtualGamepadCommands();
    }

    private void NotifyVirtualGamepadCommands()
    {
        OnPropertyChanged(nameof(IsVirtualGamepadRunning));
        OnPropertyChanged(nameof(IsSelectedDeviceVirtualGamepadRunning));
        OnPropertyChanged(nameof(IsStartingVirtualGamepad));
        OnPropertyChanged(nameof(CanSelectDevice));
        OnPropertyChanged(nameof(CanStartVirtualGamepad));
        OnPropertyChanged(nameof(CanStopVirtualGamepad));
        _startVirtualGamepadCommand.NotifyCanExecuteChanged();
        _stopVirtualGamepadCommand.NotifyCanExecuteChanged();
        _rumbleWeakCommand.NotifyCanExecuteChanged();
        _rumbleStrongCommand.NotifyCanExecuteChanged();
        _rumbleStopCommand.NotifyCanExecuteChanged();
        _selectDeviceCommand.NotifyCanExecuteChanged();
    }

    private double GetAxisValue(string name) =>
        InputSnapshot?.Axes.FirstOrDefault(axis => axis.Name == name)?.Value ?? 0;

    private bool IsButtonPressed(string name) =>
        InputSnapshot?.Buttons.FirstOrDefault(button => button.Name == name)?.IsPressed ?? false;

    private bool SetProperty<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }

        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    private sealed class AsyncCommand(
        Func<object?, Task> execute,
        Func<object?, bool> canExecute) : ICommand
    {
        public event EventHandler? CanExecuteChanged;
        public bool CanExecute(object? parameter) => canExecute(parameter);
        public async void Execute(object? parameter) => await execute(parameter);
        public void NotifyCanExecuteChanged() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
    }
}
