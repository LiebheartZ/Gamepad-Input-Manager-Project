using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using GDM.Models;
using GDM.Services;
using GDM.Services.Abstractions;

namespace GDM.ViewModels;

public sealed class ProfilesViewModel : INotifyPropertyChanged
{
    private readonly IProfileRepository? _profileRepository;
    private readonly IControllerRepository? _controllerRepository;
    private readonly Action<ControllerRecord> _onControllerUpdated;
    private readonly Func<ControllerProfile, bool>? _confirmDelete;
    private readonly Action<string, Exception?>? _reportError;
    private readonly Action<DiagnosticLogLevel, string, Exception?>? _writeDiagnostic;
    private readonly IGamepadInputService? _inputService;
    private readonly IVirtualGamepadService? _virtualGamepadService;
    private readonly Func<ConnectedGamepad, bool>? _requestElevatedVirtualGamepad;
    private readonly Func<ConnectedGamepad, Task<bool>>? _hidePhysicalDevice;
    private readonly Func<ConnectedGamepad, Task<bool>>? _showPhysicalDevice;
    private readonly Func<ConnectedGamepad, bool>? _isPhysicalDevicePresent;
    private readonly Func<ConnectedGamepad, bool>? _isDeviceHiddenByGdm;
    private readonly Func<int>? _defaultInputPollIntervalMs;
    private readonly Dictionary<string, long> _lastVirtualPollReadMs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _lastLedIdleRefreshMs = new(StringComparer.Ordinal);
    private readonly ISonyControllerLedService? _ledService;
    private readonly IControllerPowerOffService? _powerOffService;
    private readonly Dictionary<string, SonyLedApplyResult> _lastLedResults = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (byte Red, byte Green, byte Blue, byte Brightness, int? Player)> _lastLedWrites =
        new(StringComparer.Ordinal);

    /// <summary>Se dispara cuando cambia el color LED aplicado a un mando.</summary>
    public event Action<string, byte, byte, byte>? LedColorChanged;
    private long _lastRumbleForwardLogMs;
    // Los reportes de vibración del mando virtual no llevan duración: el
    // host solo envía el valor y luego un paquete de parada (0,0). El hold
    // debe sobrevivir los silencios entre ambos; solo se abandona si dejan
    // de llegar reportes durante RumbleHoldSilenceMs (p. ej. se perdió la
    // parada) para no vibrar indefinidamente.
    private const long RumbleHoldSilenceMs = 4000;
    // Una parada (0,0) debe confirmarse con este silencio antes de cortar la
    // vibración: los mandos virtuales también emiten reportes de salida sin
    // vibración (efectos, audio) cuyos bytes de motor van a cero, y cortar al
    // instante producía pulsos en vez de vibración continua.
    private const long RumbleStopConfirmMs = 200;
    private const long RumbleForwardMinIntervalMs = 120;
    private static readonly AdaptiveTriggerChannel AdaptiveTriggerOff =
        new(0x05, new byte[10]);
    private readonly Dictionary<string, RumbleHoldState> _rumbleHoldStates = new(StringComparer.Ordinal);
    private readonly Dictionary<string, XboxHapticState> _xboxHapticStates = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _adaptiveTriggerPaths = new(StringComparer.Ordinal);
    private readonly GameInputExtraButtonService? _gameInputService;
    private readonly Func<bool>? _forwardTriggerEffects;
    private readonly Dictionary<string, long> _rumbleZeroPendingMs = new(StringComparer.Ordinal);
    // Marca del último envío SDL de vibración por dispositivo: el reenvío se
    // limita a ~8/seg. Sin este tope, cada paquete de salida del virtual (hasta
    // ~20/seg) más el pulso del timer de hold (~8/seg) saturaban el canal
    // Bluetooth del mando físico y la vibración llegaba entrecortada.
    private readonly Dictionary<string, long> _rumbleForwardSendMs = new(StringComparer.Ordinal);
    private System.Windows.Threading.DispatcherTimer? _rumbleHoldTimer;
    private readonly Dictionary<string, long> _virtualDeviceMissingSinceMs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _physicalPresenceCheckMs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _physicalPresenceMissingSinceMs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _lastPhysicalRescanMs = new(StringComparer.Ordinal);
    private const long VirtualDeviceMissingGraceMs = 3000;
    private const long PhysicalPresenceCheckIntervalMs = 2000;
    private const long PhysicalPresenceMissingGraceMs = 4000;
    private const long PhysicalPresenceRescanIntervalMs = 10000;
    private const long PhysicalPresenceDefinitiveMissingMs = 15000;
    private readonly HashSet<string> _phantomDeviceKeys = new(StringComparer.Ordinal);
    private readonly Dictionary<string, bool> _batteryAlertActive = new(StringComparer.Ordinal);
    private readonly Dictionary<string, GamepadBatteryLevel> _lastBatteryLevels = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _lastBatteryReadMs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _batteryAlertNotifyMs = new(StringComparer.Ordinal);
    // Gracia antes de notificar batería baja: las lecturas transitorias de
    // SDL justo tras conectar (típico del DS4 por Bluetooth) no deben alertar.
    private const long BatteryAlertGraceMs = 15000;
    private readonly Dictionary<string, long> _batteryAlertSinceMs = new(StringComparer.Ordinal);
    private readonly HashSet<string> _batteryAlertNotified = new(StringComparer.Ordinal);
    private System.Windows.Threading.DispatcherTimer? _batteryEffectTimer;
    private System.Windows.Threading.DispatcherTimer? _ledGuardTimer;
    private readonly System.Windows.Threading.DispatcherTimer _ledRefreshTimer;
    private const long BatteryReadIntervalMs = 1000;
    private const long BatteryNotifyRepeatMs = 60000;
    private sealed record RumbleHoldState(int Low, int High, long LastEventMs);

    // Estado combinado de los 4 motores para mandos Xbox reenviados por
    // GameInput.SetRumbleState: el API fija los cuatro a la vez, así que el
    // rumble del cuerpo y los impulse de gatillo comparten una sola llamada.
    private sealed class XboxHapticState
    {
        public string? DevicePath;
        public float Low;
        public float High;
        public float LeftTrigger;
        public float RightTrigger;
    }
    private readonly Dictionary<Guid, string> _powerOffSupportCheckedKeys = new();
    private readonly Dictionary<Guid, IdlePowerOffState> _idlePowerOffStates = new();
    private readonly AsyncCommand _createCommand;
    private readonly AsyncCommand _saveCommand;
    private readonly AsyncCommand _duplicateCommand;
    private readonly AsyncCommand _deleteCommand;
    private readonly AsyncCommand _restoreCommand;
    private readonly AsyncCommand _assignCommand;
    private readonly GamepadComboEvaluator _comboEvaluator = new();
    private readonly GamepadComboEvaluator _saveComboEvaluator = new();
    private readonly Dictionary<string, long> _saveComboLastReadMs = new(StringComparer.Ordinal);
    private const long SaveComboPollIntervalMs = 50;
    private const long SaveComboDiagIntervalMs = 30000;
    private long _lastSaveComboDiagMs;
    private readonly Dictionary<string, long> _lastVirtualLoopDiagMs = new(StringComparer.Ordinal);
    private const long VirtualLoopDiagIntervalMs = 30000;
    private static readonly Guid SaveNewControllerComboId =
        new("6b1d4f2e-8c3a-4e5b-9d7f-2a1c8e4b6d3f");
    private ControllerListItem[] _connectedControllerItems = [];
    private ConnectedGamepad[] _allConnectedDevices = [];
    private readonly Dictionary<Guid, string> _autoStartAttempts = [];
    private readonly HashSet<Guid> _autoStartSuppressed = [];
    private readonly HashSet<Guid> _autoHideSuppressedControllers = [];
    private readonly List<Task> _startupAutoStartTasks = [];
    private readonly HashSet<string> _autoHiddenDeviceKeys = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _lastAutoHideRestoreAttemptMs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DevicePresenceState> _autoHiddenPresenceStates = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DevicePresenceState> _hiddenInputUnavailableStates = new(StringComparer.Ordinal);
    private readonly Dictionary<Guid, string> _lastRebindDiagnostics = [];
    private readonly Dictionary<string, int> _lastComboProfileLog = new(StringComparer.Ordinal);
    // Perfiles activados por reglas de juego (exe en primer plano) y por combos.
    // deviceKey → ProfileId. El de combo tiene prioridad sobre el de juego.
    private readonly Dictionary<string, Guid> _gameProfileOverrides = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Guid> _comboProfileOverrides = new(StringComparer.Ordinal);
    private string? _foregroundExeName;
    private string _foregroundExeDetail = "(ninguno)";
    private long _lastForegroundExeReadMs;
    private const int ForegroundExePollIntervalMs = 1000;
    // Sincronización del tipo de mando virtual en marcha con el perfil
    // efectivo: deviceKey → (tipo deseado, último intento en ms).
    private readonly Dictionary<string, (string Type, long AttemptMs)> _typeSyncAttempts =
        new(StringComparer.Ordinal);
    private const long TypeSyncRetryIntervalMs = 15000;
    // Último reinicio disparado por la sincronización de tipo, sin importar el
    // tipo objetivo: evita bucles de reinicio si el exe en primer plano alterna
    // rápido entre juegos con perfiles de tipo distinto.
    private readonly Dictionary<string, long> _typeSyncRestartMs =
        new(StringComparer.Ordinal);
    private const long TypeSyncMinRestartIntervalMs = 3000;
    // Tipos fijados manualmente por un combo «cambiar tipo»: la
    // sincronización automática por perfil efectivo no debe revertirlos.
    private readonly Dictionary<string, string> _comboVirtualTypeOverrides =
        new(StringComparer.Ordinal);
    private ControllerProfile? _selectedProfile;
    private ControllerProfile? _selectedProfileTab;
    private readonly HashSet<Guid> _legacyBuiltinProfileIds = [];
    private ControllerRecord? _selectedController;
    private object? _selectedVirtualGamepad;
    private ProfileChoice? _selectedAssignmentProfile;
    private ControllerRecord? _editingDeviceRecord;
    private string _draftName = string.Empty;
    private string _draftDescription = string.Empty;
    private bool _draftDirty;
    private string _draftVirtualGamepadType = VirtualGamepadTypes.Default;
    private string _draftProfileVirtualGamepadType = VirtualGamepadTypes.Default;
    private readonly Dictionary<string, ControllerProfileMapping> _typeMappingDrafts =
        new(StringComparer.Ordinal);
    /// <summary>
    /// Tipo concreto cuyos ajustes de ejes/gatillos (zona muerta, velocidad
    /// de ratón, mapeo e inversión de ejes) se comparten por todos los tipos
    /// de remapeo. Solo tiene valor cuando el tipo del perfil es
    /// «Automático»; con tipo concreto cada variante conserva lo suyo.
    /// </summary>
    private string? _sharedAxisSettingsType;
    private bool _isLoadingProfileDraft;
    private sealed record ControlCaps(
        IReadOnlySet<string> ButtonNames,
        IReadOnlySet<string> AxisNames);
    private readonly Dictionary<string, ControlCaps> _knownControlCaps = new(StringComparer.Ordinal);
    private ControlCaps? _activeControlCaps;
    private string _activeCapsSignature = string.Empty;
    private bool _capsRefreshInFlight;
    private long _lastCapsRefreshMs;
    private double _leftStickDeadZone;
    private double _rightStickDeadZone;
    private double _mouseMoveSensitivity = 3d;
    private string _statusMessage = "Los perfiles aún no se han cargado.";
    private bool _isBusy;
    private bool _isInitialized;
    private bool _controllersLoaded;
    private bool _elevationRequested;
    private Task? _initializationTask;
    private readonly IGlobalPresetRepository? _globalPresetRepository;
    private GlobalPreset _globalPreset = GlobalPreset.Default;
    private readonly Func<ConnectedGamepad, Task<bool>>? _saveUnsavedController;
    private readonly Action<string, string, string[]>? _notifyEvent;
    private readonly Func<bool>? _batteryNotifyRepeatEnabled;

    private sealed record EffectiveSettingsCacheEntry(
        GlobalPreset Preset,
        ControllerSettings Settings);

    private readonly ConditionalWeakTable<ControllerRecord, EffectiveSettingsCacheEntry>
        _effectiveSettingsCache = new();
    private readonly List<ControllerRecord> _temporaryRecords = [];
    private readonly HashSet<Guid> _temporaryControllerIds = [];
    private readonly Dictionary<Guid, string> _temporaryDeviceKeys = [];

    public event PropertyChangedEventHandler? PropertyChanged;
    public event EventHandler? VirtualPollIntervalChanged;

    public ObservableCollection<ControllerProfile> Profiles { get; } = [];
    public ObservableCollection<ControllerRecord> SavedControllers { get; } = [];
    public ObservableCollection<ProfileChoice> AssignmentChoices { get; } = [];
    public ObservableCollection<ProfileMappingRow> ButtonMappingRows { get; } = [];
    public ObservableCollection<ProfileMappingRow> AxisMappingRows { get; } = [];
    public ObservableCollection<ProfileComboRow> ComboRows { get; } = [];
    public ObservableCollection<ControllerProfile> ProfileEditorTabs { get; } = [];
    public IReadOnlyList<VirtualGamepadTypeOption> VirtualGamepadTypeOptions { get; } =
        VirtualGamepadTypes.Options;

    public ObservableCollection<VirtualGamepadControllerViewModel> VirtualGamepads { get; } = [];
    public ICommand CreateCommand => _createCommand;
    public ICommand SaveCommand => _saveCommand;
    public ICommand DuplicateCommand => _duplicateCommand;
    public ICommand DeleteCommand => _deleteCommand;
    public ICommand RestoreCommand => _restoreCommand;
    public ICommand AssignCommand => _assignCommand;
    public ICommand AddComboCommand { get; }
    public ICommand RemoveComboCommand { get; }
    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetProperty(ref _isBusy, value))
            {
                NotifyCommandsCanExecuteChanged();
            }
        }
    }

    public bool IsInitialized => _isInitialized;
    public bool IsAnyVirtualGamepadRunning => _virtualGamepadService?.IsRunning == true;
    public bool IsAnyVirtualGamepadBusy => VirtualGamepads.Any(item => item.IsStarting);
    public bool HasAutoStartVirtualGamepad =>
        SavedControllers.Concat(_temporaryRecords)
            .Any(controller => EffectiveSettings(controller).AutoStartVirtualGamepad);

    public GlobalPreset GlobalPreset => _globalPreset;
    public GlobalPresetViewModel? GlobalPresetEditor { get; private set; }
    public ObservableCollection<object> PerfilesTabs { get; } = [];

    public string DraftName
    {
        get => _draftName;
        set
        {
            if (SetProperty(ref _draftName, value))
            {
                _saveCommand.NotifyCanExecuteChanged();
                MarkDraftDirty();
            }
        }
    }

    public string DraftDescription
    {
        get => _draftDescription;
        set
        {
            if (SetProperty(ref _draftDescription, value))
            {
                MarkDraftDirty();
            }
        }
    }

    /// <summary>
    /// Reglas «programa → perfil» del ajuste global: se aplican a todos los
    /// mandos cuando el mando no tiene una regla propia para ese programa.
    /// Solo se editan en el perfil «Ajuste global».
    /// </summary>
    public ObservableCollection<GameProfileRuleRow> GameProfileRuleDraft { get; } = [];

    /// <summary>Perfiles elegibles como destino de una regla (sin el ajuste
    /// global, que no puede ser destino de sus propias reglas).</summary>
    public IReadOnlyList<ProfileOption> GameProfileRuleOptions =>
        GetProfileOptions()
            .Where(option =>
                !Guid.TryParse(option.Id, out Guid id) ||
                FindProfileById(id) is { } target &&
                !ControllerProfile.IsGlobalPreset(target))
            .ToArray();

    /// <summary>Añade una fila vacía de regla al borrador del ajuste global.</summary>
    public void AddGameProfileRuleDraft()
    {
        GameProfileRuleRow? row = null;
        row = new GameProfileRuleRow(
            string.Empty,
            string.Empty,
            GameProfileRuleOptions,
            OnGameProfileRuleDraftChanged,
            () =>
            {
                if (row is not null)
                {
                    GameProfileRuleDraft.Remove(row);
                }

                OnGameProfileRuleDraftChanged();
            });
        GameProfileRuleDraft.Add(row);
        OnGameProfileRuleDraftChanged();
    }

    private void OnGameProfileRuleDraftChanged()
    {
        if (!_isLoadingProfileDraft)
        {
            MarkDraftDirty();
        }
    }

    private void LoadGameProfileRuleDraft(ControllerProfile? profile)
    {
        GameProfileRuleDraft.Clear();
        foreach (GameProfileRule rule in profile?.GameProfiles ?? [])
        {
            GameProfileRuleRow? row = null;
            row = new GameProfileRuleRow(
                rule.ExeName,
                rule.ProfileId.ToString("D"),
                GameProfileRuleOptions,
                OnGameProfileRuleDraftChanged,
                () =>
                {
                    if (row is not null)
                    {
                        GameProfileRuleDraft.Remove(row);
                    }

                    OnGameProfileRuleDraftChanged();
                });
            GameProfileRuleDraft.Add(row);
        }
    }

    private List<GameProfileRule> ReadGameProfileRuleDraft()
    {
        var rules = new List<GameProfileRule>();
        foreach (GameProfileRuleRow row in GameProfileRuleDraft)
        {
            if (Guid.TryParse(row.ProfileId, out Guid profileId) &&
                profileId != Guid.Empty &&
                FindProfileById(profileId) is not null)
            {
                rules.Add(new GameProfileRule
                {
                    ExeName = row.ExeName,
                    ProfileId = profileId
                });
            }
        }

        return rules;
    }

    /// <summary>
    /// Opciones del selector «Tipo de remapeo»: solo tipos concretos; el
    /// remapeo nunca se edita para «Automático» porque cada tipo resuelto
    /// tiene su propia tabla de mapeos.
    /// </summary>
    public IReadOnlyList<VirtualGamepadTypeOption> RemapTypeOptions { get; } =
        VirtualGamepadTypes.ConcreteOptions;

    /// <summary>
    /// El selector «Tipo de remapeo» solo tiene sentido cuando el tipo de
    /// mando virtual del perfil es «Automático»: hay que elegir para qué
    /// tipo concreto se editan los mapeos. Con un tipo concreto (o en el
    /// editor de «Perfil por mando», donde el tipo efectivo ya es fijo) el
    /// remapeo se edita directamente para ese tipo.
    /// </summary>
    public bool ShowRemapTypeSelector =>
        !IsEditingDeviceProfile && VirtualGamepadTypes.IsAuto(DraftProfileVirtualGamepadType);

    public string DraftVirtualGamepadType
    {
        get => _draftVirtualGamepadType;
        set
        {
            if (VirtualGamepadTypes.IsAuto(value))
            {
                value = ResolveEditorVirtualGamepadType(value);
            }

            if (EqualityComparer<string>.Default.Equals(_draftVirtualGamepadType, value))
            {
                return;
            }

            string previousType = _draftVirtualGamepadType;
            _draftVirtualGamepadType = value;
            PropertyChanged?.Invoke(
                this,
                new PropertyChangedEventArgs(nameof(DraftVirtualGamepadType)));
            if (!_isLoadingProfileDraft)
            {
                CaptureMappingDraft(previousType);
                LoadControlMappingRows(GetMappingDraft(SelectedProfile, value));
                RefreshComboTargetButtons();
                MarkDraftDirty();
            }

            OnPropertyChanged(nameof(DraftVirtualGamepadTypeName));
        }
    }

    /// <summary>
    /// Tipo de mando virtual que edita el selector del perfil (salida del
    /// perfil). Independiente de <see cref="DraftVirtualGamepadType"/>, que
    /// solo elige qué remapeo por tipo se está editando.
    /// </summary>
    public string DraftProfileVirtualGamepadType
    {
        get => _draftProfileVirtualGamepadType;
        set
        {
            if (EqualityComparer<string>.Default.Equals(_draftProfileVirtualGamepadType, value))
            {
                return;
            }

            _draftProfileVirtualGamepadType = value;
            PropertyChanged?.Invoke(
                this,
                new PropertyChangedEventArgs(nameof(DraftProfileVirtualGamepadType)));
            OnPropertyChanged(nameof(ShowRemapTypeSelector));
            if (!_isLoadingProfileDraft)
            {
                _sharedAxisSettingsType = VirtualGamepadTypes.IsAuto(value)
                    ? ResolveDraftRemapType()
                    : null;
                SyncDraftRemapType();
                LoadControlMappingRows(GetMappingDraft(SelectedProfile, DraftVirtualGamepadType));
                MarkDraftDirty();
            }
        }
    }

    /// <summary>
    /// Mantiene <see cref="DraftVirtualGamepadType"/> apuntando al tipo
    /// concreto cuyos mapeos se editan: si el tipo del perfil es concreto se
    /// usa ese; si es «Automático» (o se edita un perfil por mando) se usa
    /// el tipo efectivo resuelto.
    /// </summary>
    private string ResolveDraftRemapType()
    {
        if (_editingDeviceRecord is { } record)
        {
            return ResolveVirtualGamepadType(record);
        }

        return ResolveEditorVirtualGamepadType(DraftProfileVirtualGamepadType);
    }

    private void SyncDraftRemapType()
    {
        string target = ResolveDraftRemapType();
        if (!string.Equals(DraftVirtualGamepadType, target, StringComparison.Ordinal))
        {
            DraftVirtualGamepadType = target;
        }
    }

    public string DraftVirtualGamepadTypeName =>
        VirtualGamepadTypes.IsAuto(_draftVirtualGamepadType)
            ? $"Automático ({VirtualGamepadTypes.DisplayName(ResolveEditorVirtualGamepadType(_draftVirtualGamepadType))})"
            : VirtualGamepadTypes.DisplayName(_draftVirtualGamepadType);

    public double LeftStickDeadZone
    {
        get => _leftStickDeadZone;
        set
        {
            if (SetProperty(ref _leftStickDeadZone, Math.Clamp(value, 0d, 0.5d)))
            {
                MarkDraftDirty();
            }
        }
    }

    public double RightStickDeadZone
    {
        get => _rightStickDeadZone;
        set
        {
            if (SetProperty(ref _rightStickDeadZone, Math.Clamp(value, 0d, 0.5d)))
            {
                MarkDraftDirty();
            }
        }
    }

    public double MouseMoveSensitivity
    {
        get => _mouseMoveSensitivity;
        set
        {
            if (SetProperty(ref _mouseMoveSensitivity, Math.Clamp(value, 0.5d, 15d)))
            {
                MarkDraftDirty();
            }
        }
    }

    public string StatusMessage
    {
        get => _statusMessage;
        private set => SetProperty(ref _statusMessage, value);
    }

    public ControllerProfile? SelectedProfile
    {
        get => _selectedProfile;
        set
        {
            if (!SetProperty(ref _selectedProfile, value))
            {
                return;
            }

            _isLoadingProfileDraft = true;
            try
            {
                DraftName = value?.DisplayName ?? string.Empty;
                DraftDescription = value?.Description ?? string.Empty;
                LoadGameProfileRuleDraft(value);
                DraftProfileVirtualGamepadType = value?.VirtualGamepadType is { } profileType &&
                    (VirtualGamepadTypes.IsSupported(profileType) ||
                     VirtualGamepadTypes.IsAuto(profileType))
                    ? profileType
                    : ResolveDefaultVirtualGamepadType();
                DraftVirtualGamepadType = ResolveDraftRemapType();
                _sharedAxisSettingsType = VirtualGamepadTypes.IsAuto(DraftProfileVirtualGamepadType)
                    ? DraftVirtualGamepadType
                    : null;
            }
            finally
            {
                _isLoadingProfileDraft = false;
            }

            _isLoadingProfileDraft = true;
            try
            {
                _typeMappingDrafts.Clear();
                LoadMappingRows(value);
            }
            catch (Exception exception)
            {
                WriteAutoHideDiagnostic(
                    DiagnosticLogLevel.Error,
                    $"Falló la recarga del editor de perfil. perfil={value?.DisplayName ?? "(ninguno)"}; " +
                    $"error={exception}");
                _reportError?.Invoke("No se pudo recargar el editor de perfil.", exception);
            }
            finally
            {
                _isLoadingProfileDraft = false;
                _draftDirty = false;
            }
            if (value is not null && ProfileEditorTabs.Contains(value))
            {
                _selectedProfileTab = value;
                OnPropertyChanged(nameof(SelectedProfileTab));
            }

            OnPropertyChanged(nameof(ShowDeleteButton));
            OnPropertyChanged(nameof(ShowRestoreButton));
            OnPropertyChanged(nameof(ShowGameProfileRulesSection));
            NotifyCommandsCanExecuteChanged();
        }
    }

    public ControllerProfile? SelectedProfileTab
    {
        get => _selectedProfileTab;
        set
        {
            if (value is null || IsSameProfile(value, _selectedProfileTab))
            {
                return;
            }

            // Con cambios sin guardar se pide confirmación antes de salir
            // del perfil en edición; la pestaña se revierte si se cancela.
            if (_draftDirty)
            {
                _ = ConfirmProfileTabSwitchAsync(value);
                return;
            }

            CommitProfileTabSelection(value);
        }
    }

    private static bool IsSameProfile(ControllerProfile? a, ControllerProfile? b) =>
        a is null || b is null ? ReferenceEquals(a, b) : a.ProfileId == b.ProfileId;

    private void CommitProfileTabSelection(ControllerProfile value)
    {
        _selectedProfileTab = value;
        OnPropertyChanged();
        // Al elegir una pestaña de perfil compartido se abandona el modo
        // «perfil por mando»: si no, _editingDeviceRecord quedaba activo,
        // ocultaba el botón Eliminar y los borrados caían en el camino de
        // perfil-de-dispositivo aunque se estuviera viendo un perfil normal.
        if (_editingDeviceRecord is not null)
        {
            _editingDeviceRecord = null;
            OnPropertyChanged(nameof(IsEditingDeviceProfile));
            OnPropertyChanged(nameof(ShowDeleteButton));
            OnPropertyChanged(nameof(ShowRestoreButton));
            OnPropertyChanged(nameof(IsNotEditingDeviceProfile));
            OnPropertyChanged(nameof(ShowGameProfileRulesSection));
            OnPropertyChanged(nameof(EditorTitle));
            OnPropertyChanged(nameof(ShowRemapTypeSelector));
            NotifyCommandsCanExecuteChanged();
            _assignCommand.NotifyCanExecuteChanged();
        }

        SelectedProfile = value;
    }

    private async Task ConfirmProfileTabSwitchAsync(ControllerProfile target)
    {
        Views.AppDialogResult choice = Views.AppDialog.ShowYesNoCancel(
            "Cambios sin guardar",
            "Hay cambios sin guardar en el perfil actual.\n\n" +
            "¿Qué deseas hacer?",
            yesLabel: "Guardar y cambiar",
            noLabel: "Descartar",
            cancelLabel: "Cancelar",
            icon: Views.AppDialogIcon.Question,
            owner: System.Windows.Application.Current?.MainWindow);

        if (choice == Views.AppDialogResult.Cancel)
        {
            // El TabControl ya seleccionó visualmente la otra pestaña;
            // se vuelve a empujar la actual para revertir el resaltado.
            OnPropertyChanged(nameof(SelectedProfileTab));
            return;
        }

        if (choice == Views.AppDialogResult.Yes)
        {
            await SaveAsync();
            if (_draftDirty)
            {
                // El guardado falló: se permanece en la pestaña actual.
                OnPropertyChanged(nameof(SelectedProfileTab));
                return;
            }
        }

        CommitProfileTabSelection(target);
    }

    public ControllerRecord? SelectedController
    {
        get => _selectedController;
        set
        {
            Guid? previousId = _selectedController?.ControllerId;
            if (!SetProperty(ref _selectedController, value))
            {
                return;
            }

            bool sameController = previousId is not null &&
                value?.ControllerId == previousId;
            if (!sameController ||
                (_selectedAssignmentProfile is not null &&
                 !AssignmentChoices.Contains(_selectedAssignmentProfile)))
            {
                UpdateSelectedAssignmentChoice();
            }

            bool wasEditingDevice = _editingDeviceRecord?.ControllerId ==
                value?.ControllerId;
            _editingDeviceRecord = value is not null &&
                _selectedAssignmentProfile is { ProfileId: null }
                    ? value
                    : null;
            if (_editingDeviceRecord is not null && !wasEditingDevice)
            {
                SelectedProfile = DeviceConfigBaseline(_editingDeviceRecord);
            }

            OnPropertyChanged(nameof(IsEditingDeviceProfile));
            OnPropertyChanged(nameof(ShowDeleteButton));
            OnPropertyChanged(nameof(ShowRestoreButton));
            OnPropertyChanged(nameof(IsNotEditingDeviceProfile));
            OnPropertyChanged(nameof(ShowGameProfileRulesSection));
            OnPropertyChanged(nameof(EditorTitle));
            OnPropertyChanged(nameof(ShowRemapTypeSelector));
            NotifyCommandsCanExecuteChanged();
            _assignCommand.NotifyCanExecuteChanged();
            _ = RefreshPhysicalControlCapsAsync();
        }
    }

    public ProfileChoice? SelectedAssignmentProfile
    {
        get => _selectedAssignmentProfile;
        set
        {
            if (SetProperty(ref _selectedAssignmentProfile, value))
            {
                if (value?.ProfileId is Guid profileId)
                {
                    _editingDeviceRecord = null;
                    ControllerProfile? match = Profiles.FirstOrDefault(
                        profile => profile.ProfileId == profileId);
                    if (match is not null)
                    {
                        SelectedProfile = match;
                    }
                }
                else if (value is not null && SelectedController is not null)
                {
                    _editingDeviceRecord = SelectedController;
                    SelectedProfile = DeviceConfigBaseline(SelectedController);
                }

                OnPropertyChanged(nameof(IsEditingDeviceProfile));
                OnPropertyChanged(nameof(ShowDeleteButton));
                OnPropertyChanged(nameof(ShowRestoreButton));
                OnPropertyChanged(nameof(IsNotEditingDeviceProfile));
            OnPropertyChanged(nameof(ShowGameProfileRulesSection));
                OnPropertyChanged(nameof(EditorTitle));
                OnPropertyChanged(nameof(ShowRemapTypeSelector));
                NotifyCommandsCanExecuteChanged();
                _assignCommand.NotifyCanExecuteChanged();
                _ = RefreshPhysicalControlCapsAsync();
            }
        }
    }

    public object? SelectedVirtualGamepad
    {
        get => _selectedVirtualGamepad;
        set
        {
            if (SetProperty(ref _selectedVirtualGamepad, value))
            {
                SelectedController = value is VirtualGamepadControllerViewModel item
                    ? item.Record
                    : null;
                if (value is GlobalPresetViewModel)
                {
                    ControllerProfile? global = Profiles.FirstOrDefault(
                        ControllerProfile.IsGlobalPreset);
                    if (global is not null && !ReferenceEquals(SelectedProfile, global))
                    {
                        SelectedProfile = global;
                    }
                }
            }
        }
    }

    public bool IsEditingDeviceProfile => _editingDeviceRecord is not null;
    public bool IsNotEditingDeviceProfile => _editingDeviceRecord is null;
    /// <summary>Las reglas «programa → perfil» para todos los mandos solo se
    /// editan en el ajuste global; en el resto de perfiles no aplican.</summary>
    public bool ShowGameProfileRulesSection =>
        IsNotEditingDeviceProfile &&
        SelectedProfile is not null &&
        ControllerProfile.IsGlobalPreset(SelectedProfile);
    public string EditorTitle => IsEditingDeviceProfile
        ? "Perfil por mando"
        : "Detalles del perfil";

    public bool ShowDeleteButton => !IsEditingDeviceProfile &&
        SelectedProfile is not null &&
        Profiles.Contains(SelectedProfile) &&
        !IsBuiltinProfile(SelectedProfile);
    public bool ShowRestoreButton =>
        !IsEditingDeviceProfile && SelectedProfile is not null;

    public bool HasVirtualGamepads => VirtualGamepads.Count > 0;    public bool ShowNoVirtualGamepads => VirtualGamepads.Count == 0;

    public ProfilesViewModel(
        IProfileRepository? profileRepository,
        IControllerRepository? controllerRepository,
        Action<ControllerRecord>? onControllerUpdated = null,
        Func<ControllerProfile, bool>? confirmDelete = null,
        Action<string, Exception?>? reportError = null,
        IGamepadInputService? inputService = null,
        IVirtualGamepadService? virtualGamepadService = null,
        Func<ConnectedGamepad, bool>? requestElevatedVirtualGamepad = null,
        Func<ConnectedGamepad, Task<bool>>? hidePhysicalDevice = null,
        Func<ConnectedGamepad, Task<bool>>? showPhysicalDevice = null,
        Func<ConnectedGamepad, bool>? isPhysicalDevicePresent = null,
        Action<DiagnosticLogLevel, string, Exception?>? writeDiagnostic = null,
        ISonyControllerLedService? ledService = null,
        IControllerPowerOffService? powerOffService = null,
        Func<int>? defaultInputPollIntervalMs = null,
        Func<ConnectedGamepad, bool>? isDeviceHiddenByGdm = null,
        IGlobalPresetRepository? globalPresetRepository = null,
        Func<ConnectedGamepad, Task<bool>>? saveUnsavedController = null,
        Action<string, string, string[]>? notifyEvent = null,
        Func<bool>? batteryNotifyRepeatEnabled = null,
        GameInputExtraButtonService? gameInputService = null,
        Func<bool>? forwardTriggerEffects = null)
    {
        _profileRepository = profileRepository;
        _controllerRepository = controllerRepository;
        _onControllerUpdated = onControllerUpdated ?? (_ => { });
        _confirmDelete = confirmDelete;
        _reportError = reportError;
        _writeDiagnostic = writeDiagnostic;
        _inputService = inputService;
        _virtualGamepadService = virtualGamepadService;
        _requestElevatedVirtualGamepad = requestElevatedVirtualGamepad;
        _hidePhysicalDevice = hidePhysicalDevice;
        _showPhysicalDevice = showPhysicalDevice;
        _isPhysicalDevicePresent = isPhysicalDevicePresent;
        _isDeviceHiddenByGdm = isDeviceHiddenByGdm;
        _globalPresetRepository = globalPresetRepository;
        _saveUnsavedController = saveUnsavedController;
        _notifyEvent = notifyEvent;
        _batteryNotifyRepeatEnabled = batteryNotifyRepeatEnabled;
        _gameInputService = gameInputService;
        _forwardTriggerEffects = forwardTriggerEffects;
        _ledService = ledService;
        _powerOffService = powerOffService;
        _defaultInputPollIntervalMs = defaultInputPollIntervalMs;

        if (_virtualGamepadService is not null)
        {
            _virtualGamepadService.RumbleReceived += OnVirtualRumbleOutput;
            _virtualGamepadService.TriggerEffectReceived += OnVirtualTriggerEffect;
        }
        ButtonMappingRows.CollectionChanged += OnDraftRowsCollectionChanged;
        AxisMappingRows.CollectionChanged += OnDraftRowsCollectionChanged;
        ComboRows.CollectionChanged += OnDraftRowsCollectionChanged;
        _createCommand = new AsyncCommand(CreateAsync, () =>
            CanEditProfiles && !IsEditingDeviceProfile, ReportCommandFailure);
        _saveCommand = new AsyncCommand(SaveAsync, () =>
            CanEditProfiles &&
            (IsEditingDeviceProfile || (SelectedProfile is not null &&
             !string.IsNullOrWhiteSpace(DraftName) && DraftName.Trim().Length <= 80)),
            ReportCommandFailure);
        _duplicateCommand = new AsyncCommand(DuplicateAsync, () =>
            CanEditProfiles && SelectedProfile is not null && !IsEditingDeviceProfile,
            ReportCommandFailure);
        _deleteCommand = new AsyncCommand(DeleteAsync, () =>
            CanEditProfiles && (SelectedProfile is not null || IsEditingDeviceProfile),
            ReportCommandFailure);
        _restoreCommand = new AsyncCommand(RestoreAsync, () =>
            CanEditProfiles && (SelectedProfile is not null || IsEditingDeviceProfile),
            ReportCommandFailure);
        _assignCommand = new AsyncCommand(AssignAsync, () =>
            !IsBusy && _controllerRepository is not null &&
            SelectedController is not null && SelectedAssignmentProfile is not null,
            ReportCommandFailure);
        AddComboCommand = new ParameterCommand(_ =>
        {
            ProfileComboRow row = new(
                Guid.NewGuid(),
                string.Empty,
                [],
                requiresHold: false,
                holdMilliseconds: 0,
                ComboActionTypes.Buttons,
                []);
            row.PropertyChanged += OnDraftRowPropertyChanged;
            ComboRows.Add(row);
        });
        RemoveComboCommand = new ParameterCommand(parameter =>
        {
            if (parameter is ProfileComboRow row)
            {
                ComboRows.Remove(row);
            }
        });
        // Watchdog de LED: re-afirma el estado cada 20 s. Las cachés de
        // deduplicación (_lastLedWrites / _lastApplied) impiden reenviar el
        // mismo color, pero el mando puede perder el estado (reconexión,
        // suspensión, paquete descartado) y quedar con el LED apagado.
        _ledRefreshTimer = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(20)
        };
        _ledRefreshTimer.Tick += (_, _) =>
        {
            foreach (VirtualGamepadControllerViewModel item in VirtualGamepads.ToArray())
            {
                ConnectedGamepad? device = item.ConnectedDevice;
                if (device?.DevicePath is not null &&
                    SonyControllerLedSupport.TryGetKind(device.VendorId, device.ProductId, out _))
                {
                    _ = ApplyLedStateAsync(item, forceRefresh: true);
                }
            }
        };
        _ledRefreshTimer.Start();
        RebuildAssignmentChoices();
    }

    private bool CanEditProfiles => !IsBusy && _profileRepository is not null;

    public Task InitializeAsync()
    {
        if (_isInitialized)
        {
            return Task.CompletedTask;
        }

        if (_initializationTask is null || _initializationTask.IsCompleted)
        {
            _initializationTask = LoadProfilesAsync();
        }

        return _initializationTask;
    }

    public Task DeleteSelectedProfileAsync() => DeleteAsync();

    public Task AssignSelectedProfileAsync() => AssignAsync();

    public Task DuplicateSelectedProfileAsync() => DuplicateAsync();

    public Task SaveSelectedProfileAsync() => SaveAsync();

    public Task CreateProfileAsync() => CreateAsync();

    public void UpdateSavedControllers(IEnumerable<ControllerRecord> controllers)
    {
        _controllersLoaded = true;
        bool hadAutoStart = HasAutoStartVirtualGamepad;
        Guid? selectedId = SelectedController?.ControllerId;
        SavedControllers.Clear();
        foreach (ControllerRecord controller in controllers)
        {
            SavedControllers.Add(controller);
        }

        SelectedController = selectedId is Guid id
            ? SavedControllers.SingleOrDefault(controller => controller.ControllerId == id)
            : SavedControllers.FirstOrDefault();
        RebuildAssignmentChoices();
        _ = RemapLegacyBuiltinAssignmentsAsync();
        if (hadAutoStart != HasAutoStartVirtualGamepad)
        {
            OnPropertyChanged(nameof(HasAutoStartVirtualGamepad));
        }

        SynchronizeVirtualGamepads();
    }

    public void UpdateConnectedControllers(IEnumerable<ControllerListItem> controllers)
    {
        _connectedControllerItems = controllers.ToArray();
        SynchronizeVirtualGamepads();
    }

    public void UpdateAllConnectedDevices(IEnumerable<ConnectedGamepad> devices)
    {
        _allConnectedDevices = devices.ToArray();
        _ = RefreshPhysicalControlCapsAsync();
    }

    /// <summary>
    /// Elimina el estado interno asociado a claves SDL que ya no están
    /// presentes. Solo purga cachés de sondeo; nunca toca el seguimiento de
    /// dispositivos ocultos por HidHide, necesario para la reconciliación.
    /// </summary>
    public void PruneStaleDeviceState(IReadOnlyCollection<string> activeDeviceKeys)
    {
        var active = new HashSet<string>(activeDeviceKeys, StringComparer.Ordinal);
        bool IsStale(string key) => !active.Contains(key);

        RemoveWhere(_lastVirtualPollReadMs, IsStale);
        RemoveWhere(_lastBatteryReadMs, IsStale);
        RemoveWhere(_lastBatteryLevels, IsStale);
        RemoveWhere(_batteryAlertActive, IsStale);
        RemoveWhere(_batteryAlertNotifyMs, IsStale);
        RemoveWhere(_batteryAlertSinceMs, IsStale);
        _batteryAlertNotified.RemoveWhere(key => !active.Contains(key));
        RemoveWhere(_lastLedIdleRefreshMs, IsStale);
        RemoveWhere(_lastComboProfileLog, IsStale);
        RemoveWhere(_lastLedWrites, IsStale);
        RemoveWhere(_lastLedResults, IsStale);
        RemoveWhere(_virtualDeviceMissingSinceMs, IsStale);
        RemoveWhere(_physicalPresenceCheckMs, IsStale);
        RemoveWhere(_physicalPresenceMissingSinceMs, IsStale);
        RemoveWhere(_lastPhysicalRescanMs, IsStale);
        RemoveWhere(_saveComboLastReadMs, IsStale);
        RemoveWhere(_rumbleZeroPendingMs, IsStale);
        RemoveWhere(_gameProfileOverrides, IsStale);
        RemoveWhere(_comboProfileOverrides, IsStale);
        RemoveWhere(_typeSyncAttempts, IsStale);
        RemoveWhere(_typeSyncRestartMs, IsStale);
        RemoveWhere(_comboVirtualTypeOverrides, IsStale);
        foreach ((string staleKey, XboxHapticState staleHaptics) in
            _xboxHapticStates.Where(pair => IsStale(pair.Key)).ToArray())
        {
            _xboxHapticStates.Remove(staleKey);
            if (staleHaptics.DevicePath is { } stalePath)
            {
                _gameInputService?.TrySetRumble(stalePath, 0f, 0f, 0f, 0f);
            }
        }

        // Gatillos adaptativos: al terminar la sesión virtual hay que apagar
        // los efectos en el DualSense físico (modo 0x05 = Off) o quedarían
        // activos hasta el próximo informe del juego.
        foreach ((string staleKey, string stalePath) in
            _adaptiveTriggerPaths.Where(pair => IsStale(pair.Key)).ToArray())
        {
            _adaptiveTriggerPaths.Remove(staleKey);
            var probe = new ConnectedGamepad
            {
                DeviceKey = staleKey,
                Name = string.Empty,
                DevicePath = stalePath
            };
            _ = _ledService?.TrySetAdaptiveTriggersAsync(
                probe, AdaptiveTriggerOff, AdaptiveTriggerOff);
        }

        _comboEvaluator.RemoveStale(active);
        _saveComboEvaluator.RemoveStale(active);
    }

    private static void RemoveWhere<TKey, TValue>(
        Dictionary<TKey, TValue> dictionary,
        Func<TKey, bool> predicate)
        where TKey : notnull
    {
        foreach (TKey key in dictionary.Keys.Where(predicate).ToArray())
        {
            dictionary.Remove(key);
        }
    }

    public async Task ReadVirtualGamepadInputsAsync(
        CancellationToken cancellationToken = default)
    {
        UpdateGameProfileOverrides();
        if (_inputService is null || _virtualGamepadService is null)
        {
            return;
        }

        foreach (VirtualGamepadControllerViewModel item in VirtualGamepads.ToArray())
        {
            // Latido de diagnóstico del bucle de salida virtual: si los combos
            // de perfil no disparan, este registro muestra si el ítem tiene
            // dispositivo, si la salida está registrada como activa y qué
            // perfil/combos se están evaluando.
            string diagKey = $"{item.Record.ControllerId:N}|{item.ConnectedDevice?.DeviceKey ?? "(sin dispositivo)"}";
            long diagNow = Environment.TickCount64;
            if (!_lastVirtualLoopDiagMs.TryGetValue(diagKey, out long lastDiag) ||
                diagNow - lastDiag >= VirtualLoopDiagIntervalMs)
            {
                _lastVirtualLoopDiagMs[diagKey] = diagNow;
                ControllerProfile? diagProfile = EffectiveProfileFor(
                    item, item.ConnectedDevice?.DeviceKey);
                ConnectedGamepad? diagDevice = item.ConnectedDevice;
                string diagDeviceText = diagDevice is { } dd ? DescribeDevice(dd) : "(sin dispositivo)";
                bool diagRunning = diagDevice is not null &&
                    _virtualGamepadService.IsRunningFor(diagDevice.DeviceKey);
                WriteAutoHideDiagnostic(
                    DiagnosticLogLevel.Information,
                    $"Bucle salida virtual. Controlador={item.Record.ControllerId}; " +
                    $"mando={diagDeviceText}; " +
                    $"corriendo={diagRunning}; " +
                    $"iniciado={item.IsRunning}; estado=\"{item.StatusMessage}\"; " +
                    $"primerPlano={_foregroundExeDetail}; " +
                    $"perfil=\"{diagProfile?.DisplayName ?? "(ninguno)"}\"; " +
                    $"combos={diagProfile?.Combos?.Count ?? -1}.");
            }

            if (item.ConnectedDevice is not { } device)
            {
                continue;
            }

            if (!_virtualGamepadService.IsRunningFor(device.DeviceKey))
            {
                if (item.IsRunning)
                {
                    await RestoreAutoHiddenDeviceAsync(device);
                    item.SetStatus("La salida virtual está detenida.");
                    item.Update(
                        item.Record,
                        device,
                        item.ProfileName,
                        isRunning: false,
                        ResolveVirtualGamepadType(item.Record));
                    NotifyVirtualOutputStateChanged();
                }

                await UpdateBatteryAlertAsync(item, device, cancellationToken);
                await PollCombosWhileOutputStoppedAsync(item, device, cancellationToken);
                long idleNowMs = Environment.TickCount64;
                if (!_lastLedIdleRefreshMs.TryGetValue(device.DeviceKey, out long lastLedRefresh) ||
                    idleNowMs - lastLedRefresh >= 2000)
                {
                    _lastLedIdleRefreshMs[device.DeviceKey] = idleNowMs;
                    _ = ApplyLedStateAsync(item);
                }
                continue;
            }

            int pollIntervalMs = EffectiveInputPollIntervalMs(item.Record);
            long pollNowMs = Environment.TickCount64;
            if (_lastVirtualPollReadMs.TryGetValue(device.DeviceKey, out long lastPollMs) &&
                pollNowMs - lastPollMs < pollIntervalMs)
            {
                continue;
            }

            _lastVirtualPollReadMs[device.DeviceKey] = pollNowMs;

            try
            {
                GamepadInputSnapshot? snapshot = await _inputService.ReadInputAsync(
                    device.DeviceKey,
                    cancellationToken);
                if (snapshot is null)
                {
                    if (_autoHiddenDeviceKeys.Contains(device.DeviceKey))
                    {
                        if (await ConfirmPhysicalDisconnectAsync(device))
                        {
                            await _virtualGamepadService.StopAsync(device.DeviceKey, cancellationToken);
                            _comboEvaluator.Reset(device.DeviceKey);
            InputInjection.ReleaseDevice(device.DeviceKey);
                            await RestoreAutoHiddenDeviceAsync(device);
                            _autoHiddenPresenceStates.Remove(device.DeviceKey);
                            _hiddenInputUnavailableStates.Remove(device.DeviceKey);
                            item.SetStatus("La salida virtual se detuvo porque se desconectó el mando físico.");
                            item.Update(
                                item.Record,
                                null,
                                item.ProfileName,
                                isRunning: false,
                                ResolveVirtualGamepadType(item.Record));
                            NotifyVirtualOutputStateChanged();
                            continue;
                        }

                        if (await ConfirmHiddenInputUnavailableAsync(device))
                        {
                            // SDL no puede leer el mando mientras HidHide lo oculta
                            // (p. ej. mandos Sony por hidapi). Se pausa el
                            // auto-ocultamiento de este controlador durante la
                            // sesión para que el reinicio automático no vuelva a
                            // ocultarlo y entrar en bucle.
                            _autoHideSuppressedControllers.Add(item.Record.ControllerId);
                            bool physicalDeviceRestored =
                                await RestoreAutoHiddenDeviceAsync(device);
                            WriteAutoHideDiagnostic(
                                DiagnosticLogLevel.Warning,
                                $"Se agotó la espera de lectura. Controlador={item.Record.ControllerId}; " +
                                $"mando={DescribeDevice(device)}; restaurado={physicalDeviceRestored}; " +
                                $"salidaVirtualActiva={_virtualGamepadService.IsRunningFor(device.DeviceKey)}.");
                            item.SetStatus(physicalDeviceRestored
                                ? "SDL dejó de leer este mando al ocultarlo. Se volvió a mostrar y el ocultamiento automático se pausó durante esta sesión."
                                : "SDL dejó de leer este mando al ocultarlo y GDM no pudo volver a mostrarlo. Revisa HidHide; el ocultamiento automático se pausó durante esta sesión.");
                            _reportError?.Invoke(
                                item.StatusMessage,
                                new InvalidOperationException(
                                    physicalDeviceRestored
                                        ? "SDL no pudo leer el mando físico mientras HidHide lo mantenía oculto."
                                        : "SDL no pudo leer el mando físico y GDM no pudo restaurar su visibilidad."));
                            continue;
                        }

                        item.SetStatus(
                            "El mando físico está oculto; se mantiene activa la salida virtual.");
                        continue;
                    }

                    _hiddenInputUnavailableStates.Remove(device.DeviceKey);
                    WriteAutoHideDiagnostic(
                        DiagnosticLogLevel.Warning,
                        $"Lectura nula del mando físico; se detiene la salida virtual. " +
                        $"Controlador={item.Record.ControllerId}; mando={DescribeDevice(device)}.");
                    await _virtualGamepadService.StopAsync(device.DeviceKey, cancellationToken);
                    _comboEvaluator.Reset(device.DeviceKey);
            InputInjection.ReleaseDevice(device.DeviceKey);
                    await RestoreAutoHiddenDeviceAsync(device);
                    item.SetStatus("La salida se detuvo porque se desconectó el mando físico.");
                    item.Update(
                        item.Record,
                        null,
                        item.ProfileName,
                        isRunning: false,
                        ResolveVirtualGamepadType(item.Record));
                    NotifyVirtualOutputStateChanged();
                    continue;
                }

                EvaluateBatteryAlert(item, device, snapshot.BatteryLevel);
                ControllerProfile? profile = EffectiveProfileFor(item, device.DeviceKey);
                string? runningType = _virtualGamepadService
                    .GetRunningVirtualGamepadType(device.DeviceKey);
                string effectiveType = VirtualGamepadTypes.IsSupported(runningType)
                    ? runningType!
                    : ResolveEffectiveVirtualGamepadType(item, device.DeviceKey);
                if (await CheckPhysicalPresenceAsync(item, device))
                {
                    await _virtualGamepadService.StopAsync(device.DeviceKey, cancellationToken);
                    _comboEvaluator.Reset(device.DeviceKey);
            InputInjection.ReleaseDevice(device.DeviceKey);
                    await RestoreAutoHiddenDeviceAsync(device);
                    item.SetStatus("La salida se detuvo porque Windows ya no detecta el mando físico.");
                    item.Update(
                        item.Record,
                        null,
                        item.ProfileName,
                        isRunning: false,
                        ResolveVirtualGamepadType(item.Record));
                    NotifyVirtualOutputStateChanged();
                    continue;
                }

                if (!item.IsStarting &&
                    await CheckVirtualDevicePresenceAsync(
                        item, device, snapshot, profile, runningType, cancellationToken))
                {
                    continue;
                }

                _hiddenInputUnavailableStates.Remove(device.DeviceKey);
                int comboProfileCount = profile?.Combos?.Count ?? -1;
                if (_lastComboProfileLog.GetValueOrDefault(device.DeviceKey) != comboProfileCount)
                {
                    _lastComboProfileLog[device.DeviceKey] = comboProfileCount;
                    WriteAutoHideDiagnostic(
                        DiagnosticLogLevel.Information,
                        $"Perfil para combos. Controlador={item.Record.ControllerId}; " +
                        $"perfil=\"{profile?.DisplayName ?? "(ninguno)"}\"; combos={comboProfileCount}; " +
                        $"mando={DescribeDevice(device)}.");
                }

                ComboEvaluation comboEvaluation = _comboEvaluator.Evaluate(
                    device.DeviceKey,
                    snapshot,
                    profile?.Combos);
                PumpInjectedControls(device, snapshot, profile, effectiveType);
                GamepadInputSnapshot submitSnapshot = ApplyMotionBias(item.Record, snapshot);
                _virtualGamepadService.SubmitInputSnapshot(
                    device,
                    submitSnapshot,
                    profile?.WithMappingsFor(effectiveType),
                    GetComboTargetButtons(comboEvaluation),
                    EffectiveSettings(item.Record).MotionEnabled
                        ? EffectiveMotionPollIntervalMs(item.Record)
                        : (int?)null);
                await ApplyComboActionsAsync(item, device, snapshot, profile, comboEvaluation);
            }
            catch (Exception exception) when (
                exception is DllNotFoundException or
                BadImageFormatException or
                EntryPointNotFoundException or
                ObjectDisposedException or
                InvalidOperationException or
                IOException or
                System.ComponentModel.Win32Exception or
                UnauthorizedAccessException)
            {
                if (_autoHiddenDeviceKeys.Contains(device.DeviceKey))
                {
                    item.SetStatus(
                        $"No se pudo leer el mando físico oculto; se mantiene activa la salida virtual. {exception.Message}");
                    _reportError?.Invoke(item.StatusMessage, exception);
                    continue;
                }

                item.SetStatus($"No se pudo actualizar su salida virtual: {exception.Message}");
                _reportError?.Invoke(item.StatusMessage, exception);
                await _virtualGamepadService.StopAsync(device.DeviceKey, cancellationToken);
                _comboEvaluator.Reset(device.DeviceKey);
            InputInjection.ReleaseDevice(device.DeviceKey);
                await RestoreAutoHiddenDeviceAsync(device);
                item.Update(
                    item.Record,
                    item.ConnectedDevice,
                    item.ProfileName,
                    isRunning: false,
                    ResolveVirtualGamepadType(item.Record));
                NotifyVirtualOutputStateChanged();
            }
            catch (Exception exception)
            {
                // Excepciones no contempladas por el filtro anterior (p. ej.
                // ArgumentException, NullReferenceException): sin este catch
                // abortarían el método entero y el sondeo del combo «guardar
                // mando nuevo» —que va al final— no llegaría a ejecutarse.
                WriteAutoHideDiagnostic(
                    DiagnosticLogLevel.Error,
                    $"Error inesperado procesando la salida virtual. " +
                    $"Controlador={item.Record.ControllerId}; mando={DescribeDevice(device)}.",
                    exception);
            }
        }

        await PollSaveNewControllerCombosAsync(cancellationToken);
    }

    /// <summary>
    /// Evalúa el combo global de «guardar mando nuevo» sobre los mandos físicos
    /// conectados que aún no tienen registro guardado. Funciona con cualquier
    /// modo de «Dispositivos no guardados», porque no depende de los registros
    /// temporales ni de la salida virtual.
    /// </summary>
    private async Task PollSaveNewControllerCombosAsync(CancellationToken cancellationToken)
    {
        NewControllerSaveCombo config = _globalPreset.SaveNewControllerCombo;
        if (_inputService is null ||
            _saveUnsavedController is null ||
            !config.Enabled ||
            config.Buttons.Count == 0)
        {
            return;
        }

        ControllerCombo combo = new()
        {
            ComboId = SaveNewControllerComboId,
            DisplayName = "Guardar mando nuevo",
            Buttons = config.Buttons,
            RequiresHold = true,
            HoldMilliseconds = config.HoldMilliseconds
        };

        long now = Environment.TickCount64;
        int itemsWithDevice = 0;
        int saveCandidates = 0;
        int nullReads = 0;
        foreach (ControllerListItem item in _connectedControllerItems)
        {
            ConnectedGamepad? device = item.ConnectedDevice;
            if (device is null)
            {
                continue;
            }

            itemsWithDevice++;
            if (!item.CanSave)
            {
                continue;
            }

            saveCandidates++;
            if (_saveComboLastReadMs.TryGetValue(device.DeviceKey, out long lastRead) &&
                now - lastRead < SaveComboPollIntervalMs)
            {
                continue;
            }

            _saveComboLastReadMs[device.DeviceKey] = now;
            GamepadInputSnapshot? snapshot;
            try
            {
                snapshot = await _inputService.ReadInputAsync(
                    device.DeviceKey,
                    cancellationToken);
            }
            catch (Exception exception) when (
                exception is InvalidOperationException or
                ObjectDisposedException or
                DllNotFoundException or
                BadImageFormatException or
                EntryPointNotFoundException or
                IOException or
                System.ComponentModel.Win32Exception or
                UnauthorizedAccessException)
            {
                WriteAutoHideDiagnostic(
                    DiagnosticLogLevel.Warning,
                    $"Falló la lectura para el combo «guardar mando nuevo». " +
                    $"mando={DescribeDevice(device)}.",
                    exception);
                continue;
            }
            if (snapshot is null)
            {
                nullReads++;
                continue;
            }

            ComboEvaluation evaluation = _saveComboEvaluator.Evaluate(
                device.DeviceKey,
                snapshot,
                [combo]);
            if (evaluation.TriggeredCombos.Count == 0)
            {
                continue;
            }

            WriteAutoHideDiagnostic(
                DiagnosticLogLevel.Information,
                $"Combo «guardar mando nuevo» detectado. mando={DescribeDevice(device)}; " +
                $"botones={string.Join("+", config.Buttons)}; retencionMs={config.HoldMilliseconds}.");
            bool saved = await _saveUnsavedController(device);
            _notifyEvent?.Invoke(
                NotificationEvents.ControllerSaved,
                saved ? "Mando guardado" : "No se pudo guardar el mando",
                [saved
                    ? $"«{device.Name}» se registró como mando guardado."
                    : $"No se pudo registrar «{device.Name}». Revisa la pestaña Mandos."]);
        }

        // Latido de diagnóstico: si el combo no dispara, este registro muestra
        // si el sondeo llega a ejecutarse y en qué punto se pierden los
        // candidatos (items, CanSave, lectura nula).
        if (now - _lastSaveComboDiagMs >= SaveComboDiagIntervalMs)
        {
            _lastSaveComboDiagMs = now;
            WriteAutoHideDiagnostic(
                DiagnosticLogLevel.Information,
                $"Sondeo «guardar mando nuevo»: items={_connectedControllerItems.Length}; " +
                $"conDispositivo={itemsWithDevice}; guardables={saveCandidates}; " +
                $"lecturasNulas={nullReads}; botones={config.Buttons.Count}.");
        }
    }

    public const string BuiltinProfileName = "Predeterminado";
    private ControllerProfile? DeviceConfigBaseline(ControllerRecord record)
    {
        if (record.DeviceProfile is not null)
        {
            return record.DeviceProfile;
        }

        ControllerProfile? builtin = Profiles.FirstOrDefault(ControllerProfile.IsGlobalPreset);
        return builtin is null ? null : builtin with { ProfileId = Guid.NewGuid() };
    }


    public async Task CompleteStartupAsync(CancellationToken cancellationToken = default)
    {
        while (true)
        {
            Task[] pendingStarts = _startupAutoStartTasks
                .Where(task => !task.IsCompleted)
                .ToArray();
            if (pendingStarts.Length == 0)
            {
                break;
            }

            await Task.WhenAll(pendingStarts);
        }

    }

    public async Task StartVirtualGamepadOnStartupAsync(ConnectedGamepad requestedDevice)
    {
        ArgumentNullException.ThrowIfNull(requestedDevice);
        VirtualGamepadControllerViewModel? item = VirtualGamepads.FirstOrDefault(candidate =>
            candidate.ConnectedDevice?.DeviceKey == requestedDevice.DeviceKey);
        if (item is null)
        {
            StatusMessage =
                "No se encontró el mando guardado que corresponde a la solicitud elevada. Guarda o identifica el mando e inténtalo de nuevo.";
            return;
        }

        await StartVirtualGamepadAsync(item);
    }

    public void ReportVirtualGamepadStatus(string status) =>
        StatusMessage = status;

    public void SetControllersUnavailable()
    {
        if (_controllerRepository is null)
        {
            return;
        }

        _controllersLoaded = false;
        StatusMessage =
            "No se pudieron comprobar los mandos guardados; no se eliminarán perfiles para evitar asignaciones colgantes.";
    }

    private async Task LoadProfilesAsync()
    {
        if (_profileRepository is null)
        {
            StatusMessage = "El almacenamiento de perfiles no está configurado.";
            _isInitialized = true;
            OnPropertyChanged(nameof(IsInitialized));
            return;
        }

        IsBusy = true;
        try
        {
            IReadOnlyList<ControllerProfile> profiles = await _profileRepository.LoadAllAsync();
            Profiles.Clear();
            foreach (ControllerProfile profile in profiles)
            {
                Profiles.Add(profile);
            }

            SelectedProfile = Profiles.FirstOrDefault();
            await LoadGlobalPresetAsync();
            await EnsureGlobalPresetProfileAsync();
            await RemoveLegacyBuiltinProfilesAsync();
            await MigrateTriggerProcessNamesAsync();
            GlobalPresetEditor ??= new GlobalPresetViewModel(
                _globalPreset,
                SaveGlobalPresetAsync);
            RebuildProfileEditorTabs();
            ControllerProfile? globalProfile = Profiles.FirstOrDefault(
                ControllerProfile.IsGlobalPreset);
            if (globalProfile is not null)
            {
                SelectedProfile = globalProfile;
            }

            RebuildAssignmentChoices();
            UpdateSelectedAssignmentChoice();
            StatusMessage = Profiles.Count == 0
                ? "Todavía no hay perfiles. Crea uno para empezar."
                : $"Se cargaron {Profiles.Count} perfil(es).";
            _isInitialized = true;
            OnPropertyChanged(nameof(IsInitialized));
            SynchronizeVirtualGamepads();
        }
        catch (InvalidDataException exception)
        {
            ReportFailure("Los perfiles guardados no se pudieron validar.", exception);
        }
        catch (IOException exception)
        {
            ReportFailure("No se pudieron leer los perfiles guardados.", exception);
        }
        catch (UnauthorizedAccessException exception)
        {
            ReportFailure("No hay permisos para leer los perfiles guardados.", exception);
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>
    /// Migra las antiguas listas «activar en programas» de cada perfil a
    /// reglas «programa → perfil» del ajuste global, que es donde viven ahora
    /// (aplican a todos los mandos sin regla propia). Limpia el campo legado.
    /// </summary>
    private async Task MigrateTriggerProcessNamesAsync()
    {
        ControllerProfile? global = Profiles.FirstOrDefault(ControllerProfile.IsGlobalPreset);
        if (global is null || _profileRepository is null)
        {
            return;
        }

        var seen = new HashSet<string>(
            (global.GameProfiles ?? []).Select(rule =>
                GameProfileRules.NormalizeExeName(rule.ExeName)),
            StringComparer.Ordinal);
        var additions = new List<GameProfileRule>();
        var migrated = new List<ControllerProfile>();
        foreach (ControllerProfile profile in Profiles)
        {
            if (profile.TriggerProcessNames.Count == 0)
            {
                continue;
            }

            migrated.Add(profile);
            foreach (string exe in profile.TriggerProcessNames)
            {
                string normalized = GameProfileRules.NormalizeExeName(exe);
                if (normalized.Length > 0 && seen.Add(normalized))
                {
                    additions.Add(new GameProfileRule
                    {
                        ExeName = normalized,
                        ProfileId = profile.ProfileId
                    });
                }
            }
        }

        if (migrated.Count == 0)
        {
            return;
        }

        try
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            if (additions.Count > 0)
            {
                ControllerProfile updatedGlobal = global with
                {
                    GameProfiles = GameProfileRules.Normalize(
                        [.. (global.GameProfiles ?? []), .. additions]),
                    UpdatedAtUtc = now
                };
                await _profileRepository.SaveAsync(updatedGlobal);
                ReplaceProfile(global.ProfileId, updatedGlobal);
            }

            foreach (ControllerProfile profile in migrated)
            {
                ControllerProfile cleared = profile with
                {
                    TriggerProcessNames = [],
                    UpdatedAtUtc = now
                };
                await _profileRepository.SaveAsync(cleared);
                ReplaceProfile(profile.ProfileId, cleared);
            }

            WriteAutoHideDiagnostic(
                DiagnosticLogLevel.Information,
                $"Migración de activación por programa: {additions.Count} regla(s) movidas al ajuste global.");
        }
        catch (Exception exception) when (
            exception is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            WriteAutoHideDiagnostic(
                DiagnosticLogLevel.Warning,
                $"No se pudo migrar la activación por programa: {exception.Message}");
        }
    }

    private async Task CreateAsync()
    {
        if (_profileRepository is null || IsBusy)
        {
            return;
        }

        string requestedName = DraftName.Trim();
        string name = GetUniqueName(
            string.IsNullOrWhiteSpace(requestedName) ? "Nuevo perfil" : requestedName);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        var profile = new ControllerProfile
        {
            ProfileId = Guid.NewGuid(),
            DisplayName = name,
            VirtualGamepadType = VirtualGamepadTypes.IsSupported(DraftProfileVirtualGamepadType) ||
                VirtualGamepadTypes.IsAuto(DraftProfileVirtualGamepadType)
                ? DraftProfileVirtualGamepadType
                : ResolveDefaultVirtualGamepadType(),
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        };
        await SaveNewProfileAsync(profile, "Perfil creado.");
    }

    private async Task SaveAsync()
    {
        if (_editingDeviceRecord is { } deviceRecord)
        {
            await SaveDeviceProfileAsync(deviceRecord);
            return;
        }

        if (_profileRepository is null || SelectedProfile is not { } selected || IsBusy)
        {
            return;
        }

        if (!Profiles.Contains(selected))
        {
            StatusMessage = "Selecciona un perfil del catálogo para editarlo.";
            return;
        }

        string name = DraftName.Trim();
        if (string.IsNullOrWhiteSpace(name) || name.Length > 80)
        {
            StatusMessage = "El nombre debe contener entre 1 y 80 caracteres.";
            return;
        }

        if (Profiles.Any(profile =>
                profile.ProfileId != selected.ProfileId &&
                string.Equals(profile.DisplayName, name, StringComparison.OrdinalIgnoreCase)))
        {
            StatusMessage = "Ya existe un perfil con ese nombre.";
            return;
        }

        if (!TryCreateCombos(out List<ControllerCombo> combos, out string? comboError))
        {
            StatusMessage = comboError ?? "No se pudieron validar los combos del perfil.";
            return;
        }

        CaptureMappingDraft(DraftVirtualGamepadType);
        string profileType = VirtualGamepadTypes.IsSupported(DraftProfileVirtualGamepadType) ||
            VirtualGamepadTypes.IsAuto(DraftProfileVirtualGamepadType)
            ? DraftProfileVirtualGamepadType
            : selected.VirtualGamepadType;
        Dictionary<string, ControllerProfileMapping> typeMappings = BuildTypeMappings(selected);
        ControllerProfileMapping primaryMapping =
            typeMappings[VirtualGamepadTypes.Normalize(
                ResolveEditorVirtualGamepadType(profileType))];

        IsBusy = true;
        try
        {
            ControllerProfile updated = selected with
            {
                DisplayName = name,
                Description = DraftDescription.Trim(),
                ButtonMappings = primaryMapping.ButtonMappings,
                AxisMappings = primaryMapping.AxisMappings,
                AxisInversions = primaryMapping.AxisInversions,
                DeadZones = primaryMapping.DeadZones,
                TypeMappings = typeMappings,
                VirtualGamepadType = profileType,
                Combos = combos,
                GameProfiles = ControllerProfile.IsGlobalPreset(selected)
                    ? GameProfileRules.Normalize(ReadGameProfileRuleDraft())
                    : [],
                TriggerProcessNames = [],
                UpdatedAtUtc = DateTimeOffset.UtcNow
            };
            await _profileRepository.SaveAsync(updated);
            ReplaceProfile(selected.ProfileId, updated);
            if (SelectedProfile?.ProfileId == selected.ProfileId)
            {
                SelectedProfile = updated;
            }

            RebuildProfileEditorTabs();
            RebuildAssignmentChoices();
            WriteAutoHideDiagnostic(
                DiagnosticLogLevel.Information,
                $"Estado del editor tras guardar perfil. perfil={updated.DisplayName}; " +
                $"tabs={ProfileEditorTabs.Count}; " +
                $"tabSel={_selectedProfileTab?.DisplayName ?? "(null)"}; " +
                $"sel={_selectedProfile?.DisplayName ?? "(null)"}; " +
                $"editandoMando={_editingDeviceRecord?.ControllerId.ToString() ?? "(no)"}; " +
                $"dirty={_draftDirty}; " +
                $"filas={ButtonMappingRows.Count}b+{AxisMappingRows.Count}a+{ComboRows.Count}c.");
            // Cualquier cambio guardado (mapeos, combos, tipo, deadzones)
            // debe aplicarse ya: se reinician las salidas que usan este
            // perfil aunque el tipo de mando virtual no haya cambiado.
            await RestartVirtualGamepadsForProfileAsync(updated.ProfileId);
            _draftDirty = false;
            WriteAutoHideDiagnostic(
                DiagnosticLogLevel.Information,
                $"Estado del editor tras reinicio de salidas. perfil={updated.DisplayName}; " +
                $"tabs={ProfileEditorTabs.Count}; " +
                $"tabSel={_selectedProfileTab?.DisplayName ?? "(null)"}; " +
                $"sel={_selectedProfile?.DisplayName ?? "(null)"}; " +
                $"editandoMando={_editingDeviceRecord?.ControllerId.ToString() ?? "(no)"}; " +
                $"dirty={_draftDirty}; " +
                $"filas={ButtonMappingRows.Count}b+{AxisMappingRows.Count}a+{ComboRows.Count}c.");

            StatusMessage = "Perfil guardado.";
        }
        catch (InvalidDataException exception)
        {
            ReportFailure("El perfil contiene datos no válidos.", exception);
        }
        catch (InvalidOperationException exception)
        {
            StatusMessage = exception.Message;
        }
        catch (IOException exception)
        {
            ReportFailure("No se pudo guardar el perfil.", exception);
        }
        catch (UnauthorizedAccessException exception)
        {
            ReportFailure("No hay permisos para guardar el perfil.", exception);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task SaveDeviceProfileAsync(ControllerRecord deviceRecord)
    {
        if (_controllerRepository is null || IsBusy)
        {
            return;
        }

        if (!TryCreateCombos(out List<ControllerCombo> combos, out string? comboError))
        {
            StatusMessage = comboError ?? "No se pudieron validar los combos de la configuración.";
            return;
        }

        ControllerProfile baseline = SelectedProfile ?? DeviceConfigBaseline(deviceRecord) ??
            new ControllerProfile
            {
                ProfileId = Guid.NewGuid(),
                DisplayName = deviceRecord.DisplayName
            };
        CaptureMappingDraft(DraftVirtualGamepadType);
        // El tipo de salida del perfil por-mando se conserva; el selector de
        // remapeo no debe reescribirlo. Perfiles nuevos quedan en «Automático»
        // para que resuelva por fabricante/override del mando.
        string profileType = deviceRecord.DeviceProfile?.VirtualGamepadType is { } existingType &&
            (VirtualGamepadTypes.IsSupported(existingType) ||
             VirtualGamepadTypes.IsAuto(existingType))
            ? existingType
            : VirtualGamepadTypes.Auto;
        Dictionary<string, ControllerProfileMapping> typeMappings = BuildTypeMappings(baseline);
        ControllerProfileMapping primaryMapping =
            typeMappings[VirtualGamepadTypes.Normalize(
                ResolveEditorVirtualGamepadType(profileType, deviceRecord))];

        IsBusy = true;
        try
        {
            ControllerProfile deviceProfile = baseline with
            {
                ProfileId = Guid.NewGuid(),
                DisplayName = "Perfil por mando",
                Description = string.Empty,
                ButtonMappings = primaryMapping.ButtonMappings,
                AxisMappings = primaryMapping.AxisMappings,
                AxisInversions = primaryMapping.AxisInversions,
                DeadZones = primaryMapping.DeadZones,
                TypeMappings = typeMappings,
                VirtualGamepadType = profileType,
                Combos = combos,
                GameProfiles = [],
                UpdatedAtUtc = DateTimeOffset.UtcNow
            };
            ControllerRecord updatedRecord = deviceRecord with
            {
                ProfileId = null,
                DeviceProfile = deviceProfile,
                UpdatedAtUtc = DateTimeOffset.UtcNow
            };
            await _controllerRepository.SaveAsync(updatedRecord);
            int index = SavedControllers.IndexOf(deviceRecord);
            if (index >= 0)
            {
                SavedControllers[index] = updatedRecord;
            }

            _onControllerUpdated(updatedRecord);
            SelectedController = updatedRecord;
            RebuildAssignmentChoices();

            VirtualGamepadControllerViewModel? output = VirtualGamepads.FirstOrDefault(
                candidate => candidate.Record.ControllerId == updatedRecord.ControllerId);
            if (output is not null)
            {
                await RestartVirtualGamepadIfRunningAsync(output);
            }

            _draftDirty = false;
            StatusMessage = "Perfil por mando guardado.";
        }
        catch (InvalidDataException exception)
        {
            ReportFailure("La configuración del mando no se pudo validar.", exception);
        }
        catch (InvalidOperationException exception)
        {
            StatusMessage = exception.Message;
        }
        catch (IOException exception)
        {
            ReportFailure("No se pudo guardar la configuración del mando.", exception);
        }
        catch (UnauthorizedAccessException exception)
        {
            ReportFailure("No hay permisos para guardar la configuración del mando.", exception);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task RestoreAsync()
    {
        ControllerProfile? builtin = FindBuiltinProfile();
        if (builtin is null)
        {
            StatusMessage = "No se encontró el ajuste global.";
            return;
        }

        if (_editingDeviceRecord is { } deviceRecord)
        {
            await RestoreDeviceProfileAsync(deviceRecord, builtin);
            return;
        }

        if (_profileRepository is null || SelectedProfile is not { } selected || IsBusy ||
            !Profiles.Contains(selected))
        {
            return;
        }

        bool restoreFactory = IsBuiltinProfile(selected);
        // Restaurar sobrescribe todo el contenido del perfil (o el ajuste
        // global con valores de fábrica, incluidos 0 combos): es destructivo
        // y no se puede deshacer, así que pide confirmación explícita.
        string restoreWarning = restoreFactory
            ? "Esto reemplazará todos los mapeos, combos y ajustes del «Ajuste global» " +
              "por los valores de fábrica.\n\n¿Deseas continuar?"
            : $"Esto reemplazará todos los mapeos y combos de «{selected.DisplayName}» " +
              "por los del «Ajuste global».\n\n¿Deseas continuar?";
        Views.AppDialogResult choice = Views.AppDialog.Show(
            restoreFactory ? "Restaurar ajuste global" : "Restaurar perfil",
            restoreWarning,
            yesNo: true,
            icon: Views.AppDialogIcon.Warning,
            owner: System.Windows.Application.Current?.MainWindow,
            yesLabel: "Restaurar",
            noLabel: "Cancelar");
        if (choice != Views.AppDialogResult.Yes)
        {
            return;
        }

        ControllerProfile source = restoreFactory ? CreateFactoryProfile() : builtin;
        ControllerProfile updated = CopyProfileContent(source) with
        {
            ProfileId = selected.ProfileId,
            DisplayName = selected.DisplayName,
            CreatedAtUtc = selected.CreatedAtUtc,
            UpdatedAtUtc = DateTimeOffset.UtcNow
        };

        IsBusy = true;
        try
        {
            await _profileRepository.SaveAsync(updated);
            ReplaceProfile(selected.ProfileId, updated);
            if (SelectedProfile?.ProfileId == selected.ProfileId)
            {
                SelectedProfile = updated;
            }

            RebuildAssignmentChoices();
            await RestartVirtualGamepadsForProfileAsync(updated.ProfileId);
            _draftDirty = false;

            StatusMessage = restoreFactory
                ? "Ajuste global restaurado a los valores de fábrica."
                : "Perfil restaurado desde «Ajuste global».";
        }
        catch (InvalidDataException exception)
        {
            ReportFailure("El perfil contiene datos no válidos.", exception);
        }
        catch (InvalidOperationException exception)
        {
            StatusMessage = exception.Message;
        }
        catch (IOException exception)
        {
            ReportFailure("No se pudo restaurar el perfil.", exception);
        }
        catch (UnauthorizedAccessException exception)
        {
            ReportFailure("No hay permisos para restaurar el perfil.", exception);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task RestoreDeviceProfileAsync(
        ControllerRecord deviceRecord,
        ControllerProfile builtin)
    {
        if (_controllerRepository is null || IsBusy)
        {
            return;
        }

        ControllerProfile deviceProfile = CopyProfileContent(builtin) with
        {
            ProfileId = Guid.NewGuid(),
            DisplayName = "Perfil por mando",
            VirtualGamepadType = VirtualGamepadTypes.Auto,
            Description = string.Empty,
            CreatedAtUtc = DateTimeOffset.UtcNow,
            UpdatedAtUtc = DateTimeOffset.UtcNow
        };
        ControllerRecord updatedRecord = deviceRecord with
        {
            ProfileId = null,
            DeviceProfile = deviceProfile,
            UpdatedAtUtc = DateTimeOffset.UtcNow
        };

        IsBusy = true;
        try
        {
            await _controllerRepository.SaveAsync(updatedRecord);
            int index = SavedControllers.IndexOf(deviceRecord);
            if (index >= 0)
            {
                SavedControllers[index] = updatedRecord;
            }

            _onControllerUpdated(updatedRecord);
            SelectedController = updatedRecord;
            RebuildAssignmentChoices();

            VirtualGamepadControllerViewModel? output = VirtualGamepads.FirstOrDefault(
                candidate => candidate.Record.ControllerId == updatedRecord.ControllerId);
            if (output is not null)
            {
                await RestartVirtualGamepadIfRunningAsync(output);
            }

            _draftDirty = false;
            StatusMessage = "Perfil por mando restaurado desde «Ajuste global».";
        }
        catch (InvalidDataException exception)
        {
            ReportFailure("La configuración del mando no se pudo validar.", exception);
        }
        catch (InvalidOperationException exception)
        {
            StatusMessage = exception.Message;
        }
        catch (IOException exception)
        {
            ReportFailure("No se pudo guardar la configuración del mando.", exception);
        }
        catch (UnauthorizedAccessException exception)
        {
            ReportFailure("No hay permisos para guardar la configuración del mando.", exception);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private ControllerProfile? FindBuiltinProfile() =>
        Profiles.FirstOrDefault(ControllerProfile.IsGlobalPreset);

    private static bool IsBuiltinProfile(ControllerProfile? profile) =>
        ControllerProfile.IsGlobalPreset(profile);

    private static ControllerProfile CreateFactoryProfile() => new()
    {
        ProfileId = Guid.NewGuid(),
        DisplayName = ControllerProfile.GlobalPresetName,
        Description = ControllerProfile.GlobalPresetDescription,
        VirtualGamepadType = VirtualGamepadTypes.Auto
    };

    private static ControllerProfile CopyProfileContent(ControllerProfile source) => source with
    {
        ButtonMappings = new Dictionary<string, string>(source.ButtonMappings),
        AxisMappings = new Dictionary<string, string>(source.AxisMappings),
        AxisInversions = new Dictionary<string, bool>(source.AxisInversions),
        DeadZones = new Dictionary<string, double>(source.DeadZones),
        TypeMappings = source.TypeMappings.ToDictionary(
            pair => pair.Key,
            pair => new ControllerProfileMapping
            {
                ButtonMappings = new Dictionary<string, string>(pair.Value.ButtonMappings),
                AxisMappings = new Dictionary<string, string>(pair.Value.AxisMappings),
                AxisInversions = new Dictionary<string, bool>(pair.Value.AxisInversions),
                DeadZones = new Dictionary<string, double>(pair.Value.DeadZones),
                MouseMoveSensitivity = pair.Value.MouseMoveSensitivity
            },
            StringComparer.Ordinal),
        Combos = source.Combos.Select(combo => combo with
        {
            ComboId = Guid.NewGuid(),
            Buttons = [.. combo.Buttons],
            TargetButtons = [.. combo.TargetButtons]
        }).ToList()
    };

    private async Task ClearDeviceProfileAsync(ControllerRecord deviceRecord)
    {
        if (_controllerRepository is null || IsBusy)
        {
            return;
        }

        IsBusy = true;
        try
        {
            ControllerRecord updatedRecord = deviceRecord with
            {
                DeviceProfile = null,
                UpdatedAtUtc = DateTimeOffset.UtcNow
            };
            await _controllerRepository.SaveAsync(updatedRecord);
            int index = SavedControllers.IndexOf(deviceRecord);
            if (index >= 0)
            {
                SavedControllers[index] = updatedRecord;
            }

            _onControllerUpdated(updatedRecord);
            SelectedController = updatedRecord;
            SelectedProfile = DeviceConfigBaseline(updatedRecord);
            StatusMessage = "Se restableció la configuración estándar del mando.";
        }
        catch (InvalidDataException exception)
        {
            ReportFailure("La configuración del mando no se pudo validar.", exception);
        }
        catch (IOException exception)
        {
            ReportFailure("No se pudo guardar la configuración del mando.", exception);
        }
        catch (UnauthorizedAccessException exception)
        {
            ReportFailure("No hay permisos para guardar la configuración del mando.", exception);
        }
        finally
        {
            IsBusy = false;
        }
    }
    private async Task DuplicateAsync()
    {
        if (_profileRepository is null || SelectedProfile is not { } selected || IsBusy)
        {
            return;
        }

        ControllerProfile? canonical = Profiles.FirstOrDefault(
            profile => profile.ProfileId == selected.ProfileId);
        if (canonical is null)
        {
            StatusMessage = "El perfil seleccionado ya no está en el catálogo; no se puede duplicar.";
            return;
        }

        selected = canonical;

        ControllerProfile duplicate = selected with
        {
            ProfileId = Guid.NewGuid(),
            DisplayName = GetUniqueName($"Copia de {selected.DisplayName}"),
            CreatedAtUtc = DateTimeOffset.UtcNow,
            UpdatedAtUtc = DateTimeOffset.UtcNow,
            ButtonMappings = new Dictionary<string, string>(selected.ButtonMappings),
            AxisMappings = new Dictionary<string, string>(selected.AxisMappings),
            AxisInversions = new Dictionary<string, bool>(selected.AxisInversions),
            DeadZones = new Dictionary<string, double>(selected.DeadZones),
            TypeMappings = selected.TypeMappings.ToDictionary(
                pair => pair.Key,
                pair => new ControllerProfileMapping
                {
                    ButtonMappings = new Dictionary<string, string>(pair.Value.ButtonMappings),
                    AxisMappings = new Dictionary<string, string>(pair.Value.AxisMappings),
                    AxisInversions = new Dictionary<string, bool>(pair.Value.AxisInversions),
                    DeadZones = new Dictionary<string, double>(pair.Value.DeadZones),
                    MouseMoveSensitivity = pair.Value.MouseMoveSensitivity
                },
                StringComparer.Ordinal),
            Combos = selected.Combos.Select(combo => combo with
            {
                ComboId = Guid.NewGuid(),
                Buttons = [.. combo.Buttons],
                TargetButtons = [.. combo.TargetButtons]
            }).ToList()
        };
        await SaveNewProfileAsync(duplicate, "Perfil duplicado.");
    }

    private async Task DeleteAsync()
    {
        if (_editingDeviceRecord is { } deviceRecord)
        {
            await ClearDeviceProfileAsync(deviceRecord);
            return;
        }

        if (_profileRepository is null || SelectedProfile is not { } selected || IsBusy)
        {
            return;
        }

        // SelectedProfile puede contener una instancia que ya no está en el
        // catálogo (p. ej. un perfil por mando embebido en el registro del
        // controlador). Se resuelve la instancia canónica por id; si no
        // existe, se avisa en lugar de fallar en silencio.
        ControllerProfile? canonical = Profiles.FirstOrDefault(
            profile => profile.ProfileId == selected.ProfileId);
        if (canonical is null)
        {
            StatusMessage = "El perfil seleccionado ya no está en el catálogo; no se puede eliminar.";
            return;
        }

        selected = canonical;

        if (IsBuiltinProfile(selected))
        {
            StatusMessage = "El ajuste global no se puede eliminar. Usa Restaurar para volver a los valores de fábrica.";
            return;
        }

        if (_controllerRepository is not null && !_controllersLoaded)
        {
            StatusMessage =
                "No se puede eliminar el perfil hasta que GDM pueda comprobar sus asignaciones a mandos.";
            return;
        }

        int assignedControllers = SavedControllers.Count(
            controller => controller.ProfileId == selected.ProfileId);
        if (assignedControllers > 0)
        {
            StatusMessage =
                $"No se puede eliminar: el perfil está asignado a {assignedControllers} mando(s). " +
                "Reasigna esos mandos primero.";
            return;
        }

        if (_confirmDelete is not null && !_confirmDelete(selected))
        {
            return;
        }

        IsBusy = true;
        try
        {
            await _profileRepository.DeleteAsync(selected.ProfileId);
            Profiles.Remove(selected);
            RebuildProfileEditorTabs();
            SelectedProfile = ProfileEditorTabs.FirstOrDefault();
            RebuildAssignmentChoices();
            StatusMessage = "Perfil eliminado.";
        }
        catch (IOException exception)
        {
            ReportFailure("No se pudo eliminar el perfil.", exception);
        }
        catch (InvalidDataException exception)
        {
            ReportFailure("El catálogo de perfiles no se pudo validar.", exception);
        }
        catch (UnauthorizedAccessException exception)
        {
            ReportFailure("No hay permisos para eliminar el perfil.", exception);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task AssignAsync()
    {
        if (SelectedController is not { } controller ||
            SelectedAssignmentProfile is not { } choice)
        {
            return;
        }

        if (choice.ProfileId is Guid choiceId &&
            !Profiles.Any(profile => profile.ProfileId == choiceId))
        {
            StatusMessage = "Ese perfil ya no está disponible. Selecciona otro perfil.";
            return;
        }

        await ApplyAssignmentAsync(
            controller,
            choice.ProfileId,
            choice.ProfileId is null
                ? $"Se seleccionó el perfil por mando para «{controller.DisplayName}»."
                : $"Se asignó «{choice.DisplayName}» a «{controller.DisplayName}».");
    }

    /// <summary>
    /// Asigna un perfil a un mando desde fuera del editor (por ejemplo, el
    /// menú de la bandeja). Misma acción permanente que el botón «Asignar»:
    /// guarda el ProfileId en el registro del mando y reinicia la salida
    /// virtual si el tipo cambia.
    /// </summary>
    public async Task<bool> AssignProfileToRecordAsync(
        ControllerRecord record,
        Guid? profileId)
    {
        if (IsBusy ||
            (_controllerRepository is null &&
             !_temporaryControllerIds.Contains(record.ControllerId)) ||
            (profileId is Guid id &&
             !Profiles.Any(profile => profile.ProfileId == id)))
        {
            return false;
        }

        string profileName = profileId is Guid knownId
            ? Profiles.FirstOrDefault(profile => profile.ProfileId == knownId)?.DisplayName ??
                "el perfil seleccionado"
            : "el perfil por mando";
        await ApplyAssignmentAsync(
            record,
            profileId,
            $"Se asignó «{profileName}» a «{record.DisplayName}» desde la bandeja.");
        return true;
    }

    private async Task ApplyAssignmentAsync(
        ControllerRecord controller,
        Guid? profileId,
        string successMessage)
    {
        if (IsBusy ||
            (_controllerRepository is null &&
             !_temporaryControllerIds.Contains(controller.ControllerId)))
        {
            return;
        }

        IsBusy = true;
        try
        {
            ControllerRecord updated = controller with
            {
                ProfileId = profileId,
                UpdatedAtUtc = DateTimeOffset.UtcNow
            };
            VirtualGamepadControllerViewModel? assignedOutput = VirtualGamepads.FirstOrDefault(
                candidate => candidate.Record.ControllerId == updated.ControllerId);
            if (_temporaryControllerIds.Contains(updated.ControllerId))
            {
                int tempIndex = _temporaryRecords.FindIndex(
                    record => record.ControllerId == updated.ControllerId);
                if (tempIndex >= 0)
                {
                    _temporaryRecords[tempIndex] = updated;
                }

                SelectedController = updated;
                assignedOutput?.UpdateRecord(updated);
            }
            else
            {
                await _controllerRepository!.SaveAsync(updated);
                int index = SavedControllers.IndexOf(controller);
                if (index >= 0)
                {
                    SavedControllers[index] = updated;
                }

                SelectedController = updated;
                _onControllerUpdated(updated);
            }
            StatusMessage = successMessage;

            VirtualGamepadControllerViewModel? output = assignedOutput;
            if (output?.ConnectedDevice is { } assignedDevice &&
                _virtualGamepadService?.IsRunningFor(assignedDevice.DeviceKey) == true)
            {
                string? runningType = _virtualGamepadService
                    .GetRunningVirtualGamepadType(assignedDevice.DeviceKey);
                string desiredType = ResolveVirtualGamepadType(updated);
                if (runningType is not null &&
                    !string.Equals(runningType, desiredType, StringComparison.Ordinal))
                {
                    await RestartVirtualGamepadIfRunningAsync(output);
                }
            }
        }
        catch (InvalidDataException exception)
        {
            ReportFailure("La configuración del mando no se pudo validar.", exception);
        }
        catch (IOException exception)
        {
            ReportFailure("No se pudo guardar la asignación del mando.", exception);
        }
        catch (UnauthorizedAccessException exception)
        {
            ReportFailure("No hay permisos para guardar la asignación del mando.", exception);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task SaveNewProfileAsync(ControllerProfile profile, string successMessage)
    {
        if (_profileRepository is null || IsBusy)
        {
            return;
        }

        IsBusy = true;
        try
        {
            await _profileRepository.SaveAsync(profile);
            Profiles.Add(profile);
            RebuildProfileEditorTabs();
            SelectedProfile = profile;
            RebuildAssignmentChoices();
            StatusMessage = successMessage;
        }
        catch (InvalidDataException exception)
        {
            ReportFailure("El perfil contiene datos no válidos.", exception);
        }
        catch (InvalidOperationException exception)
        {
            StatusMessage = exception.Message;
        }
        catch (IOException exception)
        {
            ReportFailure("No se pudo guardar el perfil.", exception);
        }
        catch (UnauthorizedAccessException exception)
        {
            ReportFailure("No hay permisos para guardar el perfil.", exception);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private string GetUniqueName(string baseName)
    {
        string candidate = baseName.Length <= 80 ? baseName : baseName[..80];
        int suffix = 2;
        while (Profiles.Any(profile =>
                   string.Equals(profile.DisplayName, candidate, StringComparison.OrdinalIgnoreCase)))
        {
            string suffixText = $" ({suffix++})";
            candidate = $"{baseName[..Math.Min(baseName.Length, 80 - suffixText.Length)]}{suffixText}";
        }

        return candidate;
    }

    private void ReplaceProfile(Guid profileId, ControllerProfile updated)
    {
        int index = -1;
        for (int candidate = 0; candidate < Profiles.Count; candidate++)
        {
            if (Profiles[candidate].ProfileId == profileId)
            {
                index = candidate;
                break;
            }
        }

        if (index >= 0)
        {
            Profiles[index] = updated;
        }
    }

    private void MarkDraftDirty()
    {
        if (!_isLoadingProfileDraft)
        {
            _draftDirty = true;
        }
    }

    private void OnDraftRowsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) =>
        MarkDraftDirty();

    private void OnDraftRowPropertyChanged(object? sender, PropertyChangedEventArgs e) =>
        MarkDraftDirty();

    private void RebuildProfileEditorTabs()
    {
        // La selección se captura por id antes de reconstruir: el TabControl
        // (binding TwoWay) puede reasignar la primera pestaña («Ajuste
        // global») durante el Clear/Add y hay que poder restaurarla.
        Guid? keepProfileId = _selectedProfile?.ProfileId;

        ControllerProfile? global = Profiles.FirstOrDefault(ControllerProfile.IsGlobalPreset);
        var desired = new List<ControllerProfile>();
        if (global is not null)
        {
            desired.Add(global);
        }

        foreach (ControllerProfile profile in Profiles)
        {
            if (!ControllerProfile.IsGlobalPreset(profile))
            {
                desired.Add(profile);
            }
        }

        // Si las pestañas no cambiaron de composición (p. ej. tras guardar un
        // perfil), no se reconstruye la colección: un Clear+Add sobre el
        // ItemsSource del TabControl puede dejar el contenido sin realizar
        // aunque la selección sea correcta (editor en blanco). Solo se
        // sustituyen in-place las entradas cuyo contenido cambió.
        bool sameComposition = desired.Count == ProfileEditorTabs.Count;
        if (sameComposition)
        {
            for (int index = 0; index < desired.Count; index++)
            {
                if (ProfileEditorTabs[index].ProfileId != desired[index].ProfileId)
                {
                    sameComposition = false;
                    break;
                }
            }
        }

        if (sameComposition)
        {
            // Solo se sustituye in-place lo que afecta a la cabecera de la
            // pestaña (el nombre). Cambios internos del perfil (mapeos,
            // combos, tipo) no tocan la colección: cualquier mutación del
            // ItemsSource puede desrealizar el contenido del TabControl y
            // dejar el editor en blanco hasta cambiar de pestaña.
            for (int index = 0; index < desired.Count; index++)
            {
                if (!string.Equals(
                        ProfileEditorTabs[index].DisplayName,
                        desired[index].DisplayName,
                        StringComparison.Ordinal))
                {
                    ProfileEditorTabs[index] = desired[index];
                }
            }
        }
        else
        {
            ProfileEditorTabs.Clear();
            foreach (ControllerProfile tab in desired)
            {
                ProfileEditorTabs.Add(tab);
            }
        }

        if (IsEditingDeviceProfile)
        {
            // En modo «perfil por mando» SelectedProfile es el perfil
            // embebido del controlador, no una pestaña del catálogo:
            // reconstruir no debe reasignarlo a la primera pestaña ni sacar
            // al usuario de la edición del dispositivo.
            ControllerProfile? keepTab = _selectedProfileTab is { } currentTab
                ? ProfileEditorTabs.FirstOrDefault(tab => tab.ProfileId == currentTab.ProfileId)
                : null;
            _selectedProfileTab = keepTab ?? ProfileEditorTabs.FirstOrDefault();
            OnPropertyChanged(nameof(SelectedProfileTab));

            Guid? keepTabId = _selectedProfileTab?.ProfileId;
            if (keepTabId is { } tabId && System.Windows.Application.Current is not null)
            {
                System.Windows.Application.Current.Dispatcher.BeginInvoke(
                    () => RestoreProfileTabSelection(tabId),
                    System.Windows.Threading.DispatcherPriority.Background);
            }

            return;
        }

        ControllerProfile? selected = keepProfileId is { } id
            ? ProfileEditorTabs.FirstOrDefault(tab => tab.ProfileId == id)
            : null;
        _selectedProfileTab = selected ?? ProfileEditorTabs.FirstOrDefault();
        OnPropertyChanged(nameof(SelectedProfileTab));

        // Si el pushback del binding pisó SelectedProfile durante el
        // rebuild, se restaura el perfil que se estaba editando.
        if (selected is not null && _selectedProfile?.ProfileId != selected.ProfileId)
        {
            SelectedProfile = selected;
        }
        else if (selected is null && _selectedProfile is not null)
        {
            SelectedProfile = ProfileEditorTabs.FirstOrDefault();
        }

        // Reafirmación diferida por si el TabControl sigue empujando la
        // primera pestaña después de que la UI se asiente.
        Guid? intendedId = (selected ?? ProfileEditorTabs.FirstOrDefault())?.ProfileId;
        if (intendedId is { } intended && System.Windows.Application.Current is not null)
        {
            System.Windows.Application.Current.Dispatcher.BeginInvoke(
                () => RestoreProfileTabSelection(intended),
                System.Windows.Threading.DispatcherPriority.Background);
        }
    }

    private void RestoreProfileTabSelection(Guid profileId)
    {
        ControllerProfile? tab = ProfileEditorTabs.FirstOrDefault(
            candidate => candidate.ProfileId == profileId);
        if (tab is null)
        {
            return;
        }

        if (_selectedProfileTab?.ProfileId != profileId)
        {
            _selectedProfileTab = tab;
            OnPropertyChanged(nameof(SelectedProfileTab));
        }

        if (!IsEditingDeviceProfile && _selectedProfile?.ProfileId != profileId)
        {
            SelectedProfile = tab;
        }
    }

    private void RebuildAssignmentChoices()
    {
        Guid? selectedId = SelectedAssignmentProfile?.ProfileId;
        AssignmentChoices.Clear();
        ControllerProfile? global = Profiles.FirstOrDefault(ControllerProfile.IsGlobalPreset);
        if (global is not null)
        {
            AssignmentChoices.Add(new ProfileChoice(global.ProfileId, global.DisplayName));
        }

        AssignmentChoices.Add(new ProfileChoice(null, "Perfil por mando"));
        foreach (ControllerProfile profile in Profiles)
        {
            if (ControllerProfile.IsGlobalPreset(profile))
            {
                continue;
            }

            AssignmentChoices.Add(new ProfileChoice(profile.ProfileId, profile.DisplayName));
        }

        if (SelectedController?.ProfileId is Guid currentId &&
            !Profiles.Any(profile => profile.ProfileId == currentId))
        {
            AssignmentChoices.Add(new ProfileChoice(currentId, "Perfil no disponible"));
        }

        SelectedAssignmentProfile = AssignmentChoices.FirstOrDefault(
            choice => choice.ProfileId == selectedId);
        if (SelectedAssignmentProfile is null)
        {
            UpdateSelectedAssignmentChoice();
        }
    }

    private ControllerProfileMapping GetMappingDraft(ControllerProfile? profile, string type)
    {
        string normalized = ResolveEditorVirtualGamepadType(type);
        ControllerProfileMapping mapping = _typeMappingDrafts.TryGetValue(
                normalized, out ControllerProfileMapping? draft)
            ? draft
            : profile?.GetMappingsFor(normalized) ?? new ControllerProfileMapping();
        return WithSharedAxisSettings(profile, normalized, mapping);
    }

    /// <summary>
    /// Con tipo de perfil «Automático» los ajustes de ejes/gatillos (zona
    /// muerta, velocidad de ratón, mapeo e inversión) son únicos para todos
    /// los tipos de remapeo: se toman siempre del tipo compartido.
    /// </summary>
    private ControllerProfileMapping WithSharedAxisSettings(
        ControllerProfile? profile,
        string normalizedType,
        ControllerProfileMapping mapping)
    {
        if (_sharedAxisSettingsType is not { } sharedType ||
            string.Equals(normalizedType, sharedType, StringComparison.Ordinal))
        {
            return mapping;
        }

        ControllerProfileMapping shared = _typeMappingDrafts.TryGetValue(
                sharedType, out ControllerProfileMapping? sharedDraft)
            ? sharedDraft
            : profile?.GetMappingsFor(sharedType) ?? new ControllerProfileMapping();
        return mapping with
        {
            AxisMappings = shared.AxisMappings,
            AxisInversions = shared.AxisInversions,
            DeadZones = shared.DeadZones,
            MouseMoveSensitivity = shared.MouseMoveSensitivity
        };
    }

    private void CaptureMappingDraft(string type)
    {
        string normalized = ResolveEditorVirtualGamepadType(type);
        ControllerProfileMapping existing = GetMappingDraft(SelectedProfile, normalized);
        var captured = new ControllerProfileMapping
        {
            ButtonMappings = CreateMappingDictionary(existing.ButtonMappings, ButtonMappingRows),
            AxisMappings = CreateMappingDictionary(existing.AxisMappings, AxisMappingRows),
            AxisInversions = CreateInversionDictionary(existing.AxisInversions, AxisMappingRows),
            DeadZones = CreateDeadZoneDictionary(
                existing.DeadZones,
                LeftStickDeadZone,
                RightStickDeadZone),
            MouseMoveSensitivity = MouseMoveSensitivity
        };
        _typeMappingDrafts[normalized] = captured;

        // Con «Automático» los ajustes de ejes/gatillos son compartidos: lo
        // editado en cualquier tipo se propaga al tipo que hace de referencia.
        if (_sharedAxisSettingsType is { } sharedType &&
            !string.Equals(normalized, sharedType, StringComparison.Ordinal))
        {
            ControllerProfileMapping sharedBase = _typeMappingDrafts.TryGetValue(
                    sharedType, out ControllerProfileMapping? sharedDraft)
                ? sharedDraft
                : SelectedProfile?.GetMappingsFor(sharedType) ?? new ControllerProfileMapping();
            _typeMappingDrafts[sharedType] = sharedBase with
            {
                AxisMappings = captured.AxisMappings,
                AxisInversions = captured.AxisInversions,
                DeadZones = captured.DeadZones,
                MouseMoveSensitivity = captured.MouseMoveSensitivity
            };
        }
    }

    private Dictionary<string, ControllerProfileMapping> BuildTypeMappings(ControllerProfile selected)
    {
        var mappings = new Dictionary<string, ControllerProfileMapping>(StringComparer.Ordinal);
        foreach (VirtualGamepadTypeOption option in VirtualGamepadTypeOptions.Where(
                     candidate => VirtualGamepadTypes.IsSupported(candidate.Id)))
        {
            mappings[option.Id] = _typeMappingDrafts.TryGetValue(option.Id, out ControllerProfileMapping? draft)
                ? draft
                : selected.GetMappingsFor(option.Id);
        }

        // «Automático»: los ajustes de ejes/gatillos quedan unificados en
        // todos los tipos aunque solo se hayan editado en uno.
        if (_sharedAxisSettingsType is { } sharedType &&
            mappings.TryGetValue(sharedType, out ControllerProfileMapping? sharedMapping))
        {
            foreach (string key in mappings.Keys.ToList())
            {
                if (string.Equals(key, sharedType, StringComparison.Ordinal))
                {
                    continue;
                }

                mappings[key] = mappings[key] with
                {
                    AxisMappings = sharedMapping.AxisMappings,
                    AxisInversions = sharedMapping.AxisInversions,
                    DeadZones = sharedMapping.DeadZones,
                    MouseMoveSensitivity = sharedMapping.MouseMoveSensitivity
                };
            }
        }

        return mappings;
    }

    private static IEnumerable<string> ControlCapsKeys(ConnectedGamepad device)
    {
        if (!string.IsNullOrWhiteSpace(device.SerialNumber))
        {
            yield return "s:" + device.SerialNumber.Trim();
        }
        if (!string.IsNullOrWhiteSpace(device.SdlGuid))
        {
            yield return "g:" + device.SdlGuid.Trim();
        }
        yield return $"n:{device.Name}|{device.VendorId:x4}|{device.ProductId:x4}";
    }

    private static IEnumerable<string> ControlCapsKeys(ControllerRecord record)
    {
        if (!string.IsNullOrWhiteSpace(record.Identity.BluetoothMac))
        {
            yield return "m:" + record.Identity.BluetoothMac.Trim();
        }
        if (!string.IsNullOrWhiteSpace(record.Identity.SdlGuid))
        {
            yield return "g:" + record.Identity.SdlGuid.Trim();
        }
        if (!string.IsNullOrWhiteSpace(record.Identity.Model))
        {
            yield return "n:" + record.Identity.Model.Trim();
        }
    }

    private ControlCaps? FindKnownControlCaps(ConnectedGamepad device)
    {
        foreach (string key in ControlCapsKeys(device))
        {
            if (_knownControlCaps.TryGetValue(key, out ControlCaps? caps))
            {
                return caps;
            }
        }
        return null;
    }

    private ControlCaps? FindKnownControlCaps(ControllerRecord record)
    {
        foreach (string key in ControlCapsKeys(record))
        {
            if (_knownControlCaps.TryGetValue(key, out ControlCaps? caps))
            {
                return caps;
            }
        }
        return null;
    }

    /// <summary>
    /// Lee los controles que cada mando físico expone realmente (vía el
    /// mapeo SDL) y filtra las filas del editor de remapeo. En «perfil por
    /// mando» usa solo el dispositivo del registro; en perfiles compartidos
    /// usa la unión de todos los mandos a los que puede aplicar el perfil.
    /// Las capacidades vistas se recuerdan por identidad para mandos
    /// desconectados («últimos conocidos»).
    /// </summary>
    private async Task RefreshPhysicalControlCapsAsync()
    {
        if (_capsRefreshInFlight || _inputService is null)
        {
            return;
        }
        long now = Environment.TickCount64;
        if (now - _lastCapsRefreshMs < 2000)
        {
            return;
        }
        _lastCapsRefreshMs = now;
        _capsRefreshInFlight = true;
        try
        {
            var liveReads = new List<(ConnectedGamepad Device, ControllerRecord? Record)>();
            if (_editingDeviceRecord is { } editing)
            {
                ControllerListItem? item = _connectedControllerItems.FirstOrDefault(
                    candidate => candidate.SavedRecord?.ControllerId == editing.ControllerId);
                if (item?.ConnectedDevice is { IsVirtualGamepad: false } editingDevice)
                {
                    liveReads.Add((editingDevice, editing));
                }
            }
            else
            {
                foreach (ControllerListItem item in _connectedControllerItems)
                {
                    if (item.ConnectedDevice is { IsVirtualGamepad: false } device)
                    {
                        liveReads.Add((device, item.SavedRecord));
                    }
                }
            }

            foreach ((ConnectedGamepad device, ControllerRecord? record) in liveReads)
            {
                GamepadInputSnapshot? snapshot;
                try
                {
                    snapshot = await _inputService.ReadInputAsync(device.DeviceKey);
                }
                catch
                {
                    continue;
                }
                if (snapshot is null)
                {
                    continue;
                }

                var caps = new ControlCaps(
                    snapshot.Buttons.Select(button => button.Name)
                        .ToHashSet(StringComparer.Ordinal),
                    snapshot.Axes.Select(axis => axis.Name)
                        .ToHashSet(StringComparer.Ordinal));
                foreach (string key in ControlCapsKeys(device))
                {
                    _knownControlCaps[key] = caps;
                }
                if (record is not null)
                {
                    foreach (string key in ControlCapsKeys(record))
                    {
                        _knownControlCaps[key] = caps;
                    }
                }
            }

            ApplyActiveControlCaps();
        }
        catch (Exception ex)
        {
            WriteAutoHideDiagnostic(
                DiagnosticLogLevel.Warning,
                "Error refrescando los controles físicos del editor de remapeo.",
                ex);
        }
        finally
        {
            _capsRefreshInFlight = false;
        }
    }

    private void ApplyActiveControlCaps()
    {
        var relevant = new List<ControlCaps>();
        if (_editingDeviceRecord is { } editing)
        {
            if (FindKnownControlCaps(editing) is { } editingCaps)
            {
                relevant.Add(editingCaps);
            }
        }
        else
        {
            foreach (ControllerListItem item in _connectedControllerItems)
            {
                if (item.ConnectedDevice is { IsVirtualGamepad: false } device &&
                    FindKnownControlCaps(device) is { } deviceCaps)
                {
                    relevant.Add(deviceCaps);
                }
            }
            foreach (ControllerRecord record in SavedControllers.Concat(_temporaryRecords))
            {
                if (FindKnownControlCaps(record) is { } recordCaps)
                {
                    relevant.Add(recordCaps);
                }
            }
        }

        var buttonNames = new HashSet<string>(StringComparer.Ordinal);
        var axisNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (ControlCaps caps in relevant)
        {
            buttonNames.UnionWith(caps.ButtonNames);
            axisNames.UnionWith(caps.AxisNames);
        }

        // Si el conjunto no reconoce ningún control del catálogo (p. ej. un
        // mando sin mapeo SDL estándar), no se filtra: se muestra todo.
        bool recognized = buttonNames.Overlaps(
                GamepadControlCatalog.Buttons
                    .Select(button => button.InputName)
                    .OfType<string>()) ||
            axisNames.Overlaps(
                GamepadControlCatalog.Axes
                    .Select(axis => axis.InputName)
                    .OfType<string>());
        ControlCaps? active = recognized && relevant.Count > 0
            ? new ControlCaps(buttonNames, axisNames)
            : null;

        string signature = active is null
            ? string.Empty
            : string.Join("|", buttonNames.OrderBy(name => name, StringComparer.Ordinal)) +
              "#" + string.Join("|", axisNames.OrderBy(name => name, StringComparer.Ordinal));
        _activeControlCaps = active;
        if (signature == _activeCapsSignature)
        {
            return;
        }
        _activeCapsSignature = signature;

        // Recargar filas solo si no hay ediciones sin guardar: reconstruir
        // las colecciones marca el borrador como «sucio».
        if (!_draftDirty)
        {
            LoadControlMappingRows(GetMappingDraft(SelectedProfile, DraftVirtualGamepadType));
            _draftDirty = false;
        }
    }

    private void LoadMappingRows(ControllerProfile? profile)
    {
        LoadControlMappingRows(GetMappingDraft(profile, DraftVirtualGamepadType));

        ComboRows.Clear();
        foreach (ControllerCombo combo in profile?.Combos ?? [])
        {
            ProfileComboRow row = new(
                combo.ComboId,
                combo.DisplayName,
                combo.Buttons,
                combo.RequiresHold,
                combo.HoldMilliseconds,
                combo.ActionType,
                combo.TargetButtons,
                combo.ActionParameter)
            {
                ProfileParameterOptions = GetProfileOptions()
            };
            row.PropertyChanged += OnDraftRowPropertyChanged;
            ComboRows.Add(row);
        }

        RefreshComboTargetButtons();
    }

    private static readonly HashSet<string> AlwaysVisibleExtraSourceIds = new(StringComparer.Ordinal)
    {
        "touchpad", "misc1", "mic", "paddle1", "paddle2", "paddle3", "paddle4"
    };

    private void LoadControlMappingRows(ControllerProfileMapping? mapping)
    {
        IEnumerable<GamepadControlOption> buttonSources = GamepadControlCatalog.AllButtonSources;
        IEnumerable<GamepadControlOption> axisSources = GamepadControlCatalog.Axes;
        if (_activeControlCaps is { } caps)
        {
            // Los botones extra y las direcciones de eje siempre se ofrecen
            // como fuente; «share» queda filtrado por capacidades porque solo
            // existe en mandos Microsoft.
            buttonSources = buttonSources.Where(source =>
                AlwaysVisibleExtraSourceIds.Contains(source.Id) ||
                GamepadControlCatalog.IsDirectionalAxisSource(source.Id) ||
                (source.InputName is not null && caps.ButtonNames.Contains(source.InputName)));
            axisSources = axisSources.Where(source =>
                source.InputName is not null && caps.AxisNames.Contains(source.InputName));
        }

        IReadOnlyList<GamepadControlOption> buttonTargets =
            GamepadControlCatalog.AllButtonTargetsFor(DraftVirtualGamepadType);
        ButtonMappingRows.Clear();
        foreach (GamepadControlOption source in buttonSources)
        {
            // Las fuentes extra sin botón equivalente en el mando virtual
            // (Share, Micrófono, palas…) quedan sin destino por defecto.
            string fallbackTarget = buttonTargets.Any(target => target.Id == source.Id)
                ? source.Id
                : GamepadControlCatalog.NoButtonTarget.Id;
            string target = mapping?.ButtonMappings.TryGetValue(source.Id, out string? mappedTarget) == true
                ? NormalizeButtonTarget(mappedTarget, source.Id)
                : fallbackTarget;
            ProfileMappingRow row = new(
                source,
                buttonTargets,
                target);
            row.PropertyChanged += OnDraftRowPropertyChanged;
            ButtonMappingRows.Add(row);
        }

        AxisMappingRows.Clear();
        foreach (GamepadControlOption source in axisSources)
        {
            string target = mapping?.AxisMappings.TryGetValue(source.Id, out string? mappedTarget) == true
                ? NormalizeAxisTarget(mappedTarget, source.Id)
                    : source.Id;
            ProfileMappingRow row = new(
                source,
                GamepadControlCatalog.AllAxisTargets,
                target,
                mapping?.AxisInversions.TryGetValue(source.Id, out bool isInverted) == true &&
                    isInverted);
            row.PropertyChanged += OnDraftRowPropertyChanged;
            AxisMappingRows.Add(row);
        }

        LeftStickDeadZone = mapping?.DeadZones.GetValueOrDefault("leftStick") ?? 0d;
        RightStickDeadZone = mapping?.DeadZones.GetValueOrDefault("rightStick") ?? 0d;
        double savedSensitivity = mapping?.MouseMoveSensitivity ?? 0d;
        MouseMoveSensitivity = savedSensitivity > 0d ? savedSensitivity : 3d;
    }

    private void RefreshComboTargetButtons()
    {
        IReadOnlyList<GamepadControlOption> targets =
            GamepadControlCatalog.AllButtonTargetsFor(
                ResolveEditorVirtualGamepadType(DraftVirtualGamepadType));
        foreach (ProfileComboRow row in ComboRows)
        {
            row.RebuildTargetButtons(targets);
        }
    }

    private string ResolveDefaultVirtualGamepadType() =>
        ResolveDefaultVirtualGamepadType(null);

    private string ResolveDefaultVirtualGamepadType(ControllerRecord? context)
    {
        return ResolveAutoVirtualGamepadType(context ?? SelectedController);
    }

    private ControllerRecord? EditorContextRecord() =>
        _editingDeviceRecord ?? SelectedController;

    private string ResolveEditorVirtualGamepadType(string? type, ControllerRecord? context = null)
    {
        if (VirtualGamepadTypes.IsAuto(type))
        {
            return ResolveAutoVirtualGamepadType(context ?? EditorContextRecord());
        }

        return VirtualGamepadTypes.Normalize(type);
    }

    /// <summary>
    /// Resuelve «Automático»: el tipo de mando virtual configurado para el
    /// fabricante del mando físico (ajuste global), con inferencia por
    /// hardware como último recurso.
    /// </summary>
    private string ResolveAutoVirtualGamepadType(ControllerRecord? record)
    {
        VirtualGamepadManufacturer family =
            VirtualGamepadTypes.InferManufacturerFamily(record);
        ControllerSettings settings = record is not null
            ? EffectiveSettings(record)
            : _globalPreset.Settings;
        string configured = family switch
        {
            VirtualGamepadManufacturer.Sony => settings.AutoVirtualTypeSony,
            VirtualGamepadManufacturer.Microsoft => settings.AutoVirtualTypeMicrosoft,
            _ => settings.AutoVirtualTypeOther
        };
        if (VirtualGamepadTypes.IsSupported(configured))
        {
            return configured;
        }

        return VirtualGamepadTypes.InferFromController(record) ??
            VirtualGamepadTypes.Xbox360;
    }

    public string ResolveVirtualGamepadType(ControllerRecord record)
    {
        return ResolveVirtualGamepadType(record, FindAssignedProfile(record));
    }

    /// <summary>
    /// Tipo de mando virtual resolviendo contra el perfil efectivo (regla de
    /// juego o combo), no solo el asignado. Misma precedencia: override del
    /// mando → tipo del perfil → auto → predeterminado.
    /// </summary>
    private string ResolveEffectiveVirtualGamepadType(
        VirtualGamepadControllerViewModel item,
        string? deviceKey)
    {
        return ResolveVirtualGamepadType(
            item.Record, EffectiveProfileFor(item, deviceKey));
    }

    private string ResolveVirtualGamepadType(
        ControllerRecord record,
        ControllerProfile? profile)
    {
        string? overrideType = record.SettingOverrides?.VirtualGamepadType;
        if (VirtualGamepadTypes.IsSupported(overrideType))
        {
            return overrideType!;
        }

        if (VirtualGamepadTypes.IsAuto(overrideType))
        {
            return ResolveAutoVirtualGamepadType(record);
        }

        string? profileType = profile?.VirtualGamepadType;
        if (VirtualGamepadTypes.IsAuto(profileType))
        {
            return ResolveAutoVirtualGamepadType(record);
        }

        return VirtualGamepadTypes.IsSupported(profileType)
            ? profileType!
            : ResolveDefaultVirtualGamepadType(record);
    }

    private bool TryCreateCombos(out List<ControllerCombo> combos, out string? error)
    {
        combos = [];
        error = null;
        int index = 0;
        foreach (ProfileComboRow row in ComboRows)
        {
            index++;
            string comboName = string.IsNullOrWhiteSpace(row.DisplayName)
                ? $"Combo {index}"
                : row.DisplayName.Trim();
            IReadOnlyList<string> triggers = row.SelectedTriggerButtonIds;
            if (triggers.Count == 0)
            {
                error = $"El combo «{comboName}» no tiene botones activadores seleccionados.";
                return false;
            }

            int holdMilliseconds = 0;
            if (row.RequiresHold)
            {
                if (!int.TryParse(
                        row.HoldMilliseconds,
                        NumberStyles.Integer,
                        CultureInfo.InvariantCulture,
                        out holdMilliseconds) ||
                    holdMilliseconds is < 1 or > 10000)
                {
                    error = $"El combo «{comboName}» debe mantener los botones entre 1 y 10000 ms.";
                    return false;
                }
            }

            string actionType = ComboActionTypes.Normalize(row.ActionType);
            List<string> targetButtons = actionType == ComboActionTypes.Buttons
                ? row.SelectedTargetButtonIds
                    .Where(id => GamepadControlCatalog.Buttons.Any(button => button.Id == id) ||
                                 InjectedControlCatalog.IsInjectedButtonTarget(id))
                    .ToList()
                : [];
            if (actionType == ComboActionTypes.Buttons && targetButtons.Count == 0)
            {
                error = $"El combo «{comboName}» no tiene botones de salida seleccionados.";
                return false;
            }

            string? actionParameter = null;
            if (actionType == ComboActionTypes.SwitchTypeTo)
            {
                actionParameter = VirtualGamepadTypes.Normalize(row.ActionParameter);
                if (!VirtualGamepadTypes.IsSupported(actionParameter) ||
                    VirtualGamepadTypes.IsAuto(actionParameter))
                {
                    error = $"El combo «{comboName}» debe elegir un tipo de mando virtual específico.";
                    return false;
                }
            }

            if (actionType == ComboActionTypes.SwitchProfile)
            {
                if (!Guid.TryParse(row.ActionParameter, out Guid targetProfileId) ||
                    !Profiles.Any(profile => profile.ProfileId == targetProfileId))
                {
                    error = $"El combo «{comboName}» debe elegir un perfil de destino existente.";
                    return false;
                }

                actionParameter = targetProfileId.ToString("D");
            }

            combos.Add(new ControllerCombo
            {
                ComboId = row.ComboId == Guid.Empty ? Guid.NewGuid() : row.ComboId,
                DisplayName = comboName,
                Buttons = [.. triggers],
                RequiresHold = row.RequiresHold,
                HoldMilliseconds = holdMilliseconds,
                ActionType = actionType,
                TargetButtons = targetButtons,
                ActionParameter = actionParameter
            });
        }

        return true;
    }

    /// <summary>Perfiles del catálogo como opciones de selector (Guid → nombre).</summary>
    private IReadOnlyList<ProfileOption> GetProfileOptions() =>
        Profiles
            .OrderBy(profile => profile.DisplayName, StringComparer.OrdinalIgnoreCase)
            .Select(profile => new ProfileOption(
                profile.ProfileId.ToString("D"),
                profile.DisplayName))
            .ToArray();

    private static Dictionary<string, string> CreateMappingDictionary(
        IReadOnlyDictionary<string, string> existingMappings,
        IEnumerable<ProfileMappingRow> rows)
    {
        var mappings = existingMappings.ToDictionary(
            pair => pair.Key,
            pair => pair.Value,
            StringComparer.Ordinal);
        foreach (ProfileMappingRow row in rows)
        {
            mappings.Remove(row.SourceId);
            if (!string.Equals(row.SourceId, row.SelectedTargetId, StringComparison.Ordinal))
            {
                mappings[row.SourceId] = row.SelectedTargetId;
            }
        }

        return mappings;
    }

    private static string NormalizeButtonTarget(string target, string sourceId)
    {
        string normalized = target switch
        {
            "none" => "none",
            "A" => "south",
            "B" => "east",
            "X" => "west",
            "Y" => "north",
            _ => target
        };
        return normalized == GamepadControlCatalog.NoButtonTarget.Id ||
               InjectedControlCatalog.IsInjectedButtonTarget(normalized) ||
               GamepadControlCatalog.Buttons.Any(button => button.Id == normalized)
            ? normalized
            : sourceId;
    }

    private static string NormalizeAxisTarget(string target, string sourceId)
    {
        string normalized = target switch
        {
            "X" or "LX" => "leftX",
            "Y" or "LY" => "leftY",
            "RX" => "rightX",
            "RY" => "rightY",
            "LT" => "leftTrigger",
            "RT" => "rightTrigger",
            _ => target
        };
        return normalized == GamepadControlCatalog.NoButtonTarget.Id ||
               InjectedControlCatalog.IsInjectedAxisTarget(normalized) ||
               GamepadControlCatalog.Axes.Any(axis => axis.Id == normalized)
            ? normalized
            : sourceId;
    }

    private static Dictionary<string, bool> CreateInversionDictionary(
        IReadOnlyDictionary<string, bool> existingInversions,
        IEnumerable<ProfileMappingRow> rows)
    {
        var inversions = existingInversions.ToDictionary(
            pair => pair.Key,
            pair => pair.Value,
            StringComparer.Ordinal);
        foreach (ProfileMappingRow row in rows)
        {
            inversions.Remove(row.SourceId);
            if (row.IsInverted)
            {
                inversions[row.SourceId] = true;
            }
        }

        return inversions;
    }

    private static Dictionary<string, double> CreateDeadZoneDictionary(
        IReadOnlyDictionary<string, double> existingDeadZones,
        double leftStick,
        double rightStick)
    {
        var deadZones = existingDeadZones.ToDictionary(
            pair => pair.Key,
            pair => pair.Value,
            StringComparer.Ordinal);
        SetDeadZone("leftStick", leftStick);
        SetDeadZone("rightStick", rightStick);
        return deadZones;

        void SetDeadZone(string name, double value)
        {
            if (value <= 0d)
            {
                deadZones.Remove(name);
            }
            else
            {
                deadZones[name] = value;
            }
        }
    }

    private void SynchronizeVirtualGamepads()
    {
        SynchronizeTemporaryControllers();
        var knownIds = SavedControllers
            .Select(controller => controller.ControllerId)
            .Concat(_temporaryRecords.Select(controller => controller.ControllerId))
            .ToHashSet();
        foreach (VirtualGamepadControllerViewModel item in VirtualGamepads.ToArray())
        {
            if (knownIds.Contains(item.Record.ControllerId))
            {
                continue;
            }

            if (item.ConnectedDevice is { } oldDevice &&
                _virtualGamepadService?.IsRunningFor(oldDevice.DeviceKey) == true)
            {
                _ = StopVirtualGamepadAsync(item);
            }

            VirtualGamepads.Remove(item);
        }

        foreach (ControllerRecord record in SavedControllers.Concat(_temporaryRecords))
        {
            bool isTemporary = _temporaryControllerIds.Contains(record.ControllerId);
            ControllerListItem? controllerItem = isTemporary
                ? null
                : _connectedControllerItems.FirstOrDefault(
                    candidate => candidate.SavedRecord?.ControllerId == record.ControllerId);
            ConnectedGamepad? connectedDevice = controllerItem?.ConnectedDevice ??
                (isTemporary
                    ? _allConnectedDevices.FirstOrDefault(
                        device => device.DeviceKey ==
                            _temporaryDeviceKeys.GetValueOrDefault(record.ControllerId))
                    : null);
            if (connectedDevice is not null &&
                _phantomDeviceKeys.Contains(connectedDevice.DeviceKey))
            {
                if (IsPhysicallyPresent(connectedDevice))
                {
                    _phantomDeviceKeys.Remove(connectedDevice.DeviceKey);
                }
                else
                {
                    connectedDevice = null;
                }
            }

            VirtualGamepadControllerViewModel? output = VirtualGamepads.FirstOrDefault(
                candidate => candidate.Record.ControllerId == record.ControllerId);
            if (output is null)
            {
                output = new VirtualGamepadControllerViewModel(
                    record,
                    StartVirtualGamepadAsync,
                    StopVirtualGamepadNotifyingAsync,
                    ToggleAutoStartVirtualGamepadAsync,
                    ToggleAutoHidePhysicalGamepadAsync,
                    PowerOffControllerAsync,
                    SavePowerOffSettingsAsync,
                    SaveLedSettingsAsync,
                    SaveVibrationSettingsAsync,
                    SaveInputPollIntervalSettingsAsync,
                    SaveMotionSettingsAsync,
                    SaveMotionIntervalSettingsAsync,
                    CalibrateMotionAsync,
                    SaveMotionInvertSettingsAsync,
                    SaveBatteryAlertSettingsAsync,
                    EffectiveSettings,
                    ResetSettingOverridesAsync,
                    SaveBoolOverrideAsync,
                    SaveOverrideValueAsync,
                    SaveGameProfileRulesAsync,
                    GetProfileOptions);
                output.SetTemporary(isTemporary);
                VirtualGamepads.Add(output);
                output.PropertyChanged += OnVirtualGamepadItemPropertyChanged;
            }

            ConnectedGamepad? previousDevice = output.ConnectedDevice;
            bool running = connectedDevice is not null &&
                _virtualGamepadService?.IsRunningFor(connectedDevice.DeviceKey) == true;
            if (previousDevice is not null &&
                (connectedDevice is null || previousDevice.DeviceKey != connectedDevice.DeviceKey) &&
                _virtualGamepadService?.IsRunningFor(previousDevice.DeviceKey) == true)
            {
                if (_autoHiddenDeviceKeys.Contains(previousDevice.DeviceKey))
                {
                    bool samePhysicalDevice = connectedDevice is not null &&
                        IsSamePhysicalDevice(previousDevice, connectedDevice);
                    bool rebound = samePhysicalDevice &&
                        _virtualGamepadService.RebindDevice(previousDevice.DeviceKey, connectedDevice!);
                    string rebindState = $"{previousDevice.DeviceKey}->{connectedDevice?.DeviceKey ?? "(ausente)"}";
                    if (_lastRebindDiagnostics.GetValueOrDefault(record.ControllerId) != rebindState)
                    {
                        _lastRebindDiagnostics[record.ControllerId] = rebindState;
                        WriteAutoHideDiagnostic(
                            samePhysicalDevice && rebound
                                ? DiagnosticLogLevel.Information
                                : DiagnosticLogLevel.Warning,
                            $"Reconciliación de mando oculto. Controlador={record.ControllerId}; " +
                            $"anterior={DescribeDevice(previousDevice)}; " +
                            $"candidato={(connectedDevice is null ? "(ninguno)" : DescribeDevice(connectedDevice))}; " +
                            $"mismaIdentidad={samePhysicalDevice}; reasociado={rebound}.");
                    }

                    if (rebound && connectedDevice is not null)
                    {
                        _autoHiddenDeviceKeys.Remove(previousDevice.DeviceKey);
                        _autoHiddenDeviceKeys.Add(connectedDevice.DeviceKey);
                        _autoHiddenPresenceStates.Remove(previousDevice.DeviceKey);
                        _hiddenInputUnavailableStates.Remove(previousDevice.DeviceKey);
                        connectedDevice = connectedDevice with { IsHiddenByGdm = true };
                        running = true;
                    }
                    else
                    {
                        connectedDevice = previousDevice;
                        running = true;
                    }
                }
                else
                {
                    _ = StopVirtualGamepadAsync(output);
                    running = false;
                }
            }
            else if (previousDevice is not null &&
                     connectedDevice is not null &&
                     previousDevice.DeviceKey != connectedDevice.DeviceKey &&
                     _autoHiddenDeviceKeys.Contains(previousDevice.DeviceKey) &&
                     IsSamePhysicalDevice(previousDevice, connectedDevice))
            {
                // La salida virtual no corre pero el mando sigue en la lista
                // negra de HidHide y se reconectó con otra clave SDL:
                // migrar el seguimiento para poder mostrarlo.
                _autoHiddenDeviceKeys.Remove(previousDevice.DeviceKey);
                _autoHiddenDeviceKeys.Add(connectedDevice.DeviceKey);
                _autoHiddenPresenceStates.Remove(previousDevice.DeviceKey);
                _hiddenInputUnavailableStates.Remove(previousDevice.DeviceKey);
                _lastAutoHideRestoreAttemptMs.Remove(previousDevice.DeviceKey);
                connectedDevice = connectedDevice with { IsHiddenByGdm = true };
            }

            string profileName = EffectiveProfileFor(output!, connectedDevice?.DeviceKey)
                ?.DisplayName ?? "Perfil por mando";
            string displayType = running && connectedDevice is not null
                ? GetRunningVirtualGamepadTypeForDevice(connectedDevice) ??
                    ResolveEffectiveVirtualGamepadType(output!, connectedDevice.DeviceKey)
                : ResolveEffectiveVirtualGamepadType(output!, connectedDevice?.DeviceKey);
            output.Update(
                record,
                connectedDevice,
                profileName,
                running,
                displayType);
            _ = ApplyLedStateAsync(output);
            RefreshPowerOffSupportIfNeeded(output, connectedDevice);
            if (_isInitialized &&
                _controllersLoaded &&
                EffectiveSettings(record).AutoStartVirtualGamepad &&
                connectedDevice is not null &&
                !running &&
                !output.IsStarting &&
                !_autoStartSuppressed.Contains(record.ControllerId) &&
                _autoStartAttempts.GetValueOrDefault(record.ControllerId) != connectedDevice.DeviceKey)
            {
                _autoStartAttempts[record.ControllerId] = connectedDevice.DeviceKey;
                _startupAutoStartTasks.Add(StartVirtualGamepadAsync(output));
            }

            if (connectedDevice is not null &&
                !running &&
                !output.IsStarting &&
                _autoHiddenDeviceKeys.Contains(connectedDevice.DeviceKey))
            {
                // Regla: sin salida virtual activa el mando físico no debe
                // permanecer oculto (p. ej. el inicio falló tras ocultarlo,
                // se desactivó el ajuste o se reconectó con otra clave SDL).
                long restoreNowMs = Environment.TickCount64;
                if (!_lastAutoHideRestoreAttemptMs.TryGetValue(
                        connectedDevice.DeviceKey, out long lastRestoreAttempt) ||
                    restoreNowMs - lastRestoreAttempt >= 2000)
                {
                    _lastAutoHideRestoreAttemptMs[connectedDevice.DeviceKey] = restoreNowMs;
                    _ = RestoreAutoHiddenDeviceAsync(connectedDevice);
                }
            }

            if (connectedDevice is null)
            {
                _autoStartAttempts.Remove(record.ControllerId);
                _autoStartSuppressed.Remove(record.ControllerId);
            }
        }

        // Sin selección previa (arranque) se abre «Ajuste global»; con una
        // selección activa se respeta el mando virtual correspondiente.
        object? desiredSelection = _selectedVirtualGamepad is GlobalPresetViewModel ||
                (_selectedVirtualGamepad is null && GlobalPresetEditor is not null)
            ? (_selectedVirtualGamepad ?? GlobalPresetEditor)
            : VirtualGamepads.FirstOrDefault(
                    item => item.Record.ControllerId == SelectedController?.ControllerId) ??
                (object?)VirtualGamepads.FirstOrDefault(item => !item.IsTemporary) ??
                VirtualGamepads.FirstOrDefault();
        if (!ReferenceEquals(_selectedVirtualGamepad, desiredSelection))
        {
            SelectedVirtualGamepad = desiredSelection;
        }

        RebuildPerfilesTabs();
        if (desiredSelection is not null &&
            !ReferenceEquals(_selectedVirtualGamepad, desiredSelection))
        {
            SelectedVirtualGamepad = desiredSelection;
        }

        OnPropertyChanged(nameof(HasVirtualGamepads));
        OnPropertyChanged(nameof(ShowNoVirtualGamepads));
        OnPropertyChanged(nameof(IsAnyVirtualGamepadBusy));
        EnsureBatteryEffectTimer();
        EnsureLedGuardTimer();
    }

    private void RebuildPerfilesTabs()
    {
        var desired = new List<object>();
        if (GlobalPresetEditor is not null)
        {
            desired.Add(GlobalPresetEditor);
        }

        bool showTemporary =
            _globalPreset.UnsavedDevices == GlobalPresetUnsavedMode.TempTab;
        foreach (VirtualGamepadControllerViewModel item in VirtualGamepads)
        {
            if (!item.IsTemporary || showTemporary)
            {
                desired.Add(item);
            }
        }

        if (PerfilesTabs.Count == desired.Count &&
            PerfilesTabs.SequenceEqual(desired))
        {
            return;
        }

        PerfilesTabs.Clear();
        foreach (object item in desired)
        {
            PerfilesTabs.Add(item);
        }
    }

    private void SynchronizeTemporaryControllers()
    {
        if (_globalPreset.UnsavedDevices == GlobalPresetUnsavedMode.None ||
            !_isInitialized ||
            !_controllersLoaded)
        {
            if (_temporaryRecords.Count > 0)
            {
                _temporaryRecords.Clear();
                _temporaryControllerIds.Clear();
                _temporaryDeviceKeys.Clear();
            }

            return;
        }

        var wanted = new List<(ControllerRecord Record, ConnectedGamepad Device)>();
        foreach (ControllerListItem item in _connectedControllerItems)
        {
            ConnectedGamepad? device = item.ConnectedDevice;
            if (device is null ||
                device.IsVirtualGamepad ||
                item.SavedRecord is not null)
            {
                continue;
            }

            Guid id = GetTemporaryControllerId(device);
            ControllerRecord? existing = _temporaryRecords.FirstOrDefault(
                record => record.ControllerId == id);
            wanted.Add((existing ?? CreateTemporaryRecord(device, id), device));
        }

        _temporaryRecords.RemoveAll(record =>
            !wanted.Any(pair => pair.Record.ControllerId == record.ControllerId));
        _temporaryControllerIds.Clear();
        _temporaryDeviceKeys.Clear();
        foreach ((ControllerRecord record, ConnectedGamepad device) in wanted)
        {
            _temporaryControllerIds.Add(record.ControllerId);
            _temporaryDeviceKeys[record.ControllerId] = device.DeviceKey;
        }
    }

    private static Guid GetTemporaryControllerId(ConnectedGamepad device)
    {
        string key = device.SerialNumber ??
            $"{device.Name}|{device.VendorId:X4}|{device.ProductId:X4}|{device.SdlGuid}";
        Span<byte> hash = stackalloc byte[32];
        System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes("gdm-temp|" + key),
            hash);
        return new Guid(hash[..16]);
    }

    private static ControllerRecord CreateTemporaryRecord(
        ConnectedGamepad device,
        Guid controllerId)
    {
        var evidence = new List<ControllerIdentityEvidence>();
        if (device.VendorId is ushort vendorId)
        {
            evidence.Add(new ControllerIdentityEvidence
            {
                Source = "SDL2",
                Kind = "VendorId",
                Value = vendorId.ToString("X4")
            });
        }

        if (device.ProductId is ushort productId)
        {
            evidence.Add(new ControllerIdentityEvidence
            {
                Source = "SDL2",
                Kind = "ProductId",
                Value = productId.ToString("X4")
            });
        }

        if (!string.IsNullOrWhiteSpace(device.SerialNumber))
        {
            evidence.Add(new ControllerIdentityEvidence
            {
                Source = "SDL2",
                Kind = "SerialNumber",
                Value = device.SerialNumber
            });
        }

        DateTimeOffset now = DateTimeOffset.UtcNow;
        return new ControllerRecord
        {
            ControllerId = controllerId,
            DisplayName = $"{device.Name} (temporal)",
            Identity = new ControllerIdentity
            {
                Model = device.Name,
                Evidence = evidence
            },
            ProfileId = ControllerProfile.GlobalPresetId,
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        };
    }

    public int EffectiveInputPollIntervalMs(ControllerRecord record)
    {
        int configured = EffectiveSettings(record).InputPollIntervalMs;
        int interval = configured > 0
            ? configured
            : _defaultInputPollIntervalMs?.Invoke() ?? 8;
        return Math.Clamp(interval, 4, 100);
    }

    private static GamepadInputSnapshot ApplyMotionBias(
        ControllerRecord record,
        GamepadInputSnapshot snapshot)
    {
        ControllerSettings settings = record.Settings;
        bool needsAdjust = settings.MotionCalibrated ||
            settings.MotionInvertGyroPitch || settings.MotionInvertGyroYaw ||
            settings.MotionInvertGyroRoll;
        if (!needsAdjust ||
            snapshot.Motion is not { HasGyroscope: true } motion)
        {
            return snapshot;
        }

        double pitch = motion.GyroPitchRadS - settings.MotionGyroBiasPitchRadS;
        double yaw = motion.GyroYawRadS - settings.MotionGyroBiasYawRadS;
        double roll = motion.GyroRollRadS - settings.MotionGyroBiasRollRadS;
        if (settings.MotionInvertGyroPitch)
        {
            pitch = -pitch;
        }

        if (settings.MotionInvertGyroYaw)
        {
            yaw = -yaw;
        }

        if (settings.MotionInvertGyroRoll)
        {
            roll = -roll;
        }

        return snapshot with
        {
            Motion = motion with
            {
                GyroPitchRadS = pitch,
                GyroYawRadS = yaw,
                GyroRollRadS = roll
            }
        };
    }

    public int EffectiveMotionPollIntervalMs(ControllerRecord record)
    {
        int configured = EffectiveSettings(record).MotionPollIntervalMs;
        int interval = configured > 0
            ? configured
            : EffectiveInputPollIntervalMs(record);
        return Math.Clamp(interval, 4, 100);
    }

    public int MinRunningVirtualPollIntervalMs()
    {
        int min = int.MaxValue;
        foreach (VirtualGamepadControllerViewModel item in VirtualGamepads)
        {
            if (item.IsRunning && item.ConnectedDevice is not null)
            {
                min = Math.Min(min, EffectiveInputPollIntervalMs(item.Record));
            }
        }

        return min;
    }

    private void OnVirtualGamepadItemPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(VirtualGamepadControllerViewModel.InputPollIntervalMs))
        {
            VirtualPollIntervalChanged?.Invoke(this, EventArgs.Empty);
        }

        if (e.PropertyName == nameof(VirtualGamepadControllerViewModel.IsStarting))
        {
            OnPropertyChanged(nameof(IsAnyVirtualGamepadBusy));
        }
    }

    private static bool IsSamePhysicalDevice(
        ConnectedGamepad previousDevice,
        ConnectedGamepad currentDevice) =>
        previousDevice.IsSamePhysicalDeviceAs(currentDevice);

    private async Task StartVirtualGamepadAsync(VirtualGamepadControllerViewModel item)
    {
        if (_inputService is null || _virtualGamepadService is null)
        {
            item.SetStatus("No están disponibles SDL o el servicio de mando virtual.");
            return;
        }

        if (item.ConnectedDevice is not { } device)
        {
            item.SetStatus("Conecta el mando físico antes de iniciar su salida virtual.");
            return;
        }

        if (item.IsStarting || _virtualGamepadService.IsRunningFor(device.DeviceKey))
        {
            return;
        }

        _autoStartSuppressed.Remove(item.Record.ControllerId);
        item.SetStarting(true);
        try
        {
            ControllerSettings startSettings = EffectiveSettings(item.Record);
            WriteAutoHideDiagnostic(
                DiagnosticLogLevel.Information,
                $"Inicio de salida virtual. Controlador={item.Record.ControllerId}; " +
                $"autoInicio={startSettings.AutoStartVirtualGamepad}; " +
                $"autoOcultar={startSettings.AutoHidePhysicalGamepad}; " +
                $"reinicioPnP={startSettings.RestartPhysicalDeviceOnVirtualStart}; mando={DescribeDevice(device)}.");

            if (startSettings.RestartPhysicalDeviceOnVirtualStart &&
                !string.IsNullOrWhiteSpace(device.DevicePath))
            {
                // Ocultar primero: mientras el físico esté en lista negra, ningún
                // programa puede reabrirlo durante el ciclo de reinicio PnP.
                await TryAutoHidePhysicalDeviceAsync(item, device);
                WriteAutoHideDiagnostic(
                    DiagnosticLogLevel.Information,
                    $"Reinicio PnP del mando físico solicitado antes de crear la salida. " +
                    $"Controlador={item.Record.ControllerId}; mando={DescribeDevice(device)}.");
                bool restarted = await PhysicalDeviceRestartService.RestartAsync(device.DevicePath);
                if (!restarted)
                {
                    item.SetStatus(
                        "No se pudo reiniciar el dispositivo físico en Windows; la salida virtual no se inició.");
                    WriteAutoHideDiagnostic(
                        DiagnosticLogLevel.Warning,
                        $"El reinicio PnP del mando físico falló. " +
                        $"Controlador={item.Record.ControllerId}; mando={DescribeDevice(device)}.");
                    return;
                }

                ConnectedGamepad? reconnected =
                    await WaitForPhysicalReenumerationAsync(item, device);
                if (reconnected is null)
                {
                    item.SetStatus(
                        "El mando físico no volvió a aparecer tras el reinicio; inténtalo de nuevo.");
                    WriteAutoHideDiagnostic(
                        DiagnosticLogLevel.Warning,
                        $"El mando físico no se re-enumeró tras el reinicio PnP. " +
                        $"Controlador={item.Record.ControllerId}; mando={DescribeDevice(device)}.");
                    return;
                }

                WriteAutoHideDiagnostic(
                    DiagnosticLogLevel.Information,
                    $"Mando físico re-enumerado tras el reinicio PnP. " +
                    $"Controlador={item.Record.ControllerId}; anterior={device.DeviceKey}; " +
                    $"nuevo={reconnected.DeviceKey}; mando={DescribeDevice(reconnected)}.");
                device = reconnected;
            }

            GamepadInputSnapshot? snapshot = await _inputService.ReadInputAsync(device.DeviceKey);
            if (snapshot is null)
            {
                WriteAutoHideDiagnostic(
                    DiagnosticLogLevel.Warning,
                    $"La lectura inicial de SDL devolvió null antes de crear la salida virtual. " +
                    $"Controlador={item.Record.ControllerId}; mando={DescribeDevice(device)}.");
            }

            if (item.ConnectedDevice?.DeviceKey != device.DeviceKey)
            {
                WriteAutoHideDiagnostic(
                    DiagnosticLogLevel.Warning,
                    $"El dispositivo cambió durante el inicio de la salida. " +
                    $"Controlador={item.Record.ControllerId}; claveInicial={device.DeviceKey}; " +
                    $"claveActual={item.ConnectedDevice?.DeviceKey ?? "(ausente)"}.");
                item.SetStatus("El mando físico se desconectó o cambió durante el inicio.");
                return;
            }

            if (snapshot is null)
            {
                item.SetStatus("El mando físico se desconectó; actualiza la lista e inténtalo de nuevo.");
                return;
            }

            if (!snapshot.IsStandardGameController)
            {
                item.SetStatus("SDL no tiene un mapeo estándar para este mando físico.");
                return;
            }

            ControllerProfile? profile = EffectiveProfileFor(item, device.DeviceKey);
            string virtualGamepadType = ResolveEffectiveVirtualGamepadType(
                item, device.DeviceKey);
            await _virtualGamepadService.StartAsync(
                device,
                snapshot,
                profile?.WithMappingsFor(virtualGamepadType),
                virtualGamepadType);
            WriteAutoHideDiagnostic(
                DiagnosticLogLevel.Information,
                $"Salida virtual iniciada. Controlador={item.Record.ControllerId}; mando={DescribeDevice(device)}; " +
                $"mapeoEstandar={snapshot.IsStandardGameController}; ejes={snapshot.Axes.Count}; botones={snapshot.Buttons.Count}.");
            item.SetStatus(
                $"Mando virtual {VirtualGamepadTypes.DisplayName(virtualGamepadType)} activo.");
            if (XInputExposure.IsLikelyXInput(device.VendorId))
            {
                // HidHide no puede ocultar la interfaz XInput del mando
                // físico: juegos como EA SPORTS FC leen ambos dispositivos
                // y duplican/spamean las entradas.
                item.SetStatus(
                    $"Mando virtual {VirtualGamepadTypes.DisplayName(virtualGamepadType)} activo. " +
                    "Aviso: este mando físico también es visible por XInput y no puede ocultarse; " +
                    "juegos como EA FC pueden detectar doble entrada.");
                WriteAutoHideDiagnostic(
                    DiagnosticLogLevel.Warning,
                    $"El mando físico expone XInput: la salida virtual puede duplicar la entrada en juegos que lean ambas APIs. " +
                    $"Controlador={item.Record.ControllerId}; mando={DescribeDevice(device)}.");
            }

            item.Update(
                item.Record,
                device,
                profile?.DisplayName ?? "Perfil por mando",
                isRunning: true,
                virtualGamepadType);
            NotifyVirtualOutputStateChanged();
            NotifyVirtualGamepadStarted(device, virtualGamepadType, profile);
            if (EffectiveSettings(item.Record).ProfileLoadVibrationEnabled)
            {
                // Pulso de confirmación en el mando físico: el perfil ya
                // está aplicado a la salida virtual.
                _ = _inputService.RumbleAsync(device.DeviceKey, 50000, 50000, 250);
            }

            await TryAutoHidePhysicalDeviceAsync(item, device);
            _ = ApplyLedStateAsync(item);
        }
        catch (UnauthorizedAccessException exception)
        {
            if (!_virtualGamepadService.IsAdministrator &&
                _elevationRequested)
            {
                item.SetStatus("GDM se volverá a abrir como administrador para iniciar esta salida.");
            }
            else if (!_virtualGamepadService.IsAdministrator &&
                     _requestElevatedVirtualGamepad?.Invoke(device) == true)
            {
                _elevationRequested = true;
                item.SetStatus("GDM se volverá a abrir como administrador para iniciar esta salida.");
            }
            else
            {
                item.SetStatus($"No se pudo iniciar la salida virtual: {exception.Message}");
                _reportError?.Invoke(item.StatusMessage, exception);
            }
        }
        catch (Exception exception) when (
            exception is DllNotFoundException or
            BadImageFormatException or
            EntryPointNotFoundException or
            InvalidOperationException or
            IOException or
            System.ComponentModel.Win32Exception)
        {
            item.SetStatus($"No se pudo iniciar la salida virtual: {exception.Message}");
            _reportError?.Invoke(item.StatusMessage, exception);
        }
        finally
        {
            item.SetStarting(false);
        }
    }

    private async Task<ConnectedGamepad?> WaitForPhysicalReenumerationAsync(
        VirtualGamepadControllerViewModel item,
        ConnectedGamepad previousDevice)
    {
        DateTimeOffset deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(15);
        while (DateTimeOffset.UtcNow < deadline)
        {
            ConnectedGamepad? current = item.ConnectedDevice;
            if (current is not null &&
                current.DeviceKey != previousDevice.DeviceKey &&
                IsSamePhysicalDevice(previousDevice, current))
            {
                return current;
            }

            await Task.Delay(150);
        }

        return null;
    }

    public async Task RestartVirtualGamepadsForProfileAsync(Guid profileId)
    {
        foreach (VirtualGamepadControllerViewModel item in VirtualGamepads
                     .Where(candidate =>
                         candidate.Record.ProfileId == profileId ||
                         (candidate.ConnectedDevice is { } device &&
                          EffectiveProfileFor(candidate, device.DeviceKey)
                              ?.ProfileId == profileId))
                     .ToArray())
        {
            await RestartVirtualGamepadIfRunningAsync(item);
        }
    }

    /// <summary>
    /// Tipo de mando virtual en ejecución para el dispositivo, o null si su
    /// salida virtual está apagada.
    /// </summary>
    public string? GetRunningVirtualGamepadTypeForDevice(ConnectedGamepad? device) =>
        device is null
            ? null
            : _virtualGamepadService?.GetRunningVirtualGamepadType(device.DeviceKey);

    /// <summary>
    /// Tipo de mando virtual para un dispositivo físico sin perfil propio
    /// (p. ej. el arranque rápido desde el Tester): respeta la configuración
    /// «Automático por fabricante» del ajuste global.
    /// </summary>
    public string ResolveVirtualGamepadTypeForDevice(ConnectedGamepad? device)
    {
        VirtualGamepadManufacturer family =
            VirtualGamepadTypes.InferManufacturerFamily(device);
        ControllerSettings settings = _globalPreset.Settings;
        string configured = family switch
        {
            VirtualGamepadManufacturer.Sony => settings.AutoVirtualTypeSony,
            VirtualGamepadManufacturer.Microsoft => settings.AutoVirtualTypeMicrosoft,
            _ => settings.AutoVirtualTypeOther
        };
        if (VirtualGamepadTypes.IsSupported(configured))
        {
            return configured;
        }

        return VirtualGamepadTypes.InferFromConnectedGamepad(device) ??
            VirtualGamepadTypes.Xbox360;
    }

    private async Task RestartVirtualGamepadIfRunningAsync(VirtualGamepadControllerViewModel item)
    {
        if (_virtualGamepadService is null ||
            item.ConnectedDevice is not { } device ||
            !_virtualGamepadService.IsRunningFor(device.DeviceKey))
        {
            return;
        }

        await StopVirtualGamepadAsync(item);
        if (item.ConnectedDevice?.DeviceKey == device.DeviceKey &&
            !_virtualGamepadService.IsRunningFor(device.DeviceKey))
        {
            await StartVirtualGamepadAsync(item);
        }
    }

    private Task StopVirtualGamepadAsync(VirtualGamepadControllerViewModel item) =>
        StopVirtualGamepadCoreAsync(item, updateStatus: true);

    /// <summary>
    /// Parada iniciada por el usuario (botón «Detener» o combo de alternar
    /// salida): además de detener notifica cómo volver a encenderla.
    /// Las paradas automáticas (desconexión, errores) no notifican.
    /// </summary>
    private Task StopVirtualGamepadNotifyingAsync(VirtualGamepadControllerViewModel item) =>
        StopVirtualGamepadCoreAsync(item, updateStatus: true, notifyUser: true);

    /// <summary>
    /// Detiene la salida virtual de un mando guardado (si está activa) antes de
    /// eliminar su registro: usa el mismo flujo que el botón «Detener», que
    /// además restaura el ocultamiento de HidHide del mando físico.
    /// </summary>
    public async Task StopVirtualOutputForControllerAsync(Guid controllerId)
    {
        VirtualGamepadControllerViewModel? item = VirtualGamepads.FirstOrDefault(
            candidate => candidate.Record.ControllerId == controllerId);
        if (item is not null)
        {
            await StopVirtualGamepadSilentlyAsync(item);
        }
    }

    private Task StopVirtualGamepadSilentlyAsync(VirtualGamepadControllerViewModel item) =>
        StopVirtualGamepadCoreAsync(item, updateStatus: false);

    private async Task StopVirtualGamepadCoreAsync(
        VirtualGamepadControllerViewModel item,
        bool updateStatus,
        bool notifyUser = false)
    {
        if (_virtualGamepadService is null ||
            item.ConnectedDevice is not { } device ||
            !_virtualGamepadService.IsRunningFor(device.DeviceKey))
        {
            return;
        }

        item.SetStarting(true);
        try
        {
            await _virtualGamepadService.StopAsync(device.DeviceKey);
            await RestoreAutoHiddenDeviceAsync(device);

            if (updateStatus)
            {
                item.SetStatus("La salida virtual de este mando está detenida.");
            }

            item.Update(
                item.Record,
                item.ConnectedDevice,
                item.ProfileName,
                isRunning: false,
                ResolveVirtualGamepadType(item.Record));
            NotifyVirtualOutputStateChanged();
            if (notifyUser)
            {
                NotifyVirtualGamepadStopped(item, device);
            }

            if (item.ConnectedDevice is not null)
            {
                _autoStartSuppressed.Add(item.Record.ControllerId);
            }
            _ = ApplyLedStateAsync(item);
        }
        catch (Exception exception) when (
            exception is IOException or
            InvalidOperationException or
            System.ComponentModel.Win32Exception or
            UnauthorizedAccessException)
        {
            if (updateStatus)
            {
                item.SetStatus($"No se pudo detener su salida virtual: {exception.Message}");
                _reportError?.Invoke(item.StatusMessage, exception);
            }
        }
        finally
        {
            item.SetStarting(false);
        }
    }

    private static IReadOnlyCollection<string> GetComboTargetButtons(ComboEvaluation evaluation)
    {
        var targets = new HashSet<string>(StringComparer.Ordinal);
        foreach (ControllerCombo combo in evaluation.TriggeredCombos)
        {
            if (combo.ActionType != ComboActionTypes.Buttons)
            {
                continue;
            }

            foreach (string target in combo.TargetButtons)
            {
                if (GamepadControlCatalog.Buttons.Any(button => button.Id == target))
                {
                    targets.Add(target);
                }
            }
        }

        return targets;
    }

    private async Task PollCombosWhileOutputStoppedAsync(
        VirtualGamepadControllerViewModel item,
        ConnectedGamepad device,
        CancellationToken cancellationToken)
    {
        if (_inputService is null || _comboEvaluator is null)
        {
            return;
        }

        int pollIntervalMs = EffectiveInputPollIntervalMs(item.Record);
        long now = Environment.TickCount64;
        if (_lastVirtualPollReadMs.TryGetValue(device.DeviceKey, out long lastPollMs) &&
            now - lastPollMs < pollIntervalMs)
        {
            return;
        }

        ControllerProfile? profile = EffectiveProfileFor(item, device.DeviceKey);
        string effectiveType = ResolveEffectiveVirtualGamepadType(item, device.DeviceKey);
        bool hasCombos = profile?.Combos is { Count: > 0 };
        ControllerProfileMapping? mapping = profile?.GetMappingsFor(effectiveType);
        bool hasInjected = mapping is not null &&
            (mapping.ButtonMappings.Values.Any(InjectedControlCatalog.IsInjectedButtonTarget) ||
             mapping.AxisMappings.Values.Any(InjectedControlCatalog.IsInjectedAxisTarget));
        if (!hasCombos && !hasInjected)
        {
            InputInjection.ReleaseDevice(device.DeviceKey);
            return;
        }
        _lastVirtualPollReadMs[device.DeviceKey] = now;
        GamepadInputSnapshot? snapshot = await _inputService.ReadInputAsync(
            device.DeviceKey,
            cancellationToken);
        if (snapshot is null)
        {
            InputInjection.ReleaseDevice(device.DeviceKey);
            return;
        }

        PumpInjectedControls(device, snapshot, profile, effectiveType);
        if (!hasCombos)
        {
            return;
        }

        ComboEvaluation evaluation = _comboEvaluator.Evaluate(
            device.DeviceKey,
            snapshot,
            profile?.Combos);
        await ApplyComboActionsAsync(
            item,
            device,
            snapshot,
            profile,
            evaluation,
            virtualOutputActive: false);
    }

    /// <summary>
    /// Gestiona los destinos de remapeo de teclado/ratón: botones activos según
    /// el estado del mando y movimiento del ratón por eje. Funciona con la
    /// salida virtual activa o detenida.
    /// </summary>
    private void PumpInjectedControls(
        ConnectedGamepad device,
        GamepadInputSnapshot snapshot,
        ControllerProfile? profile,
        string effectiveType)
    {
        ControllerProfileMapping? mapping = profile?.GetMappingsFor(effectiveType);
        if (mapping is null)
        {
            InputInjection.ReleaseDevice(device.DeviceKey);
            return;
        }

        bool hasInjected =
            mapping.ButtonMappings.Values.Any(InjectedControlCatalog.IsInjectedButtonTarget) ||
            mapping.AxisMappings.Values.Any(InjectedControlCatalog.IsInjectedAxisTarget);
        if (!hasInjected)
        {
            InputInjection.ReleaseDevice(device.DeviceKey);
            return;
        }

        // Valores de eje procesados (inversión + zona muerta) para evaluar
        // las fuentes direccionales de eje.
        var directionalAxisValues = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (GamepadControlOption axisSource in GamepadControlCatalog.Axes)
        {
            if (axisSource.InputName is null)
            {
                continue;
            }

            double axisValue = snapshot.Axes
                .FirstOrDefault(axis => axis.Name == axisSource.InputName)?.Value ?? 0d;
            if (mapping.AxisInversions.GetValueOrDefault(axisSource.Id))
            {
                axisValue = axisSource.Id.Contains("Trigger", StringComparison.Ordinal)
                    ? 1d - axisValue
                    : -axisValue;
            }

            directionalAxisValues[axisSource.Id] = axisValue;
        }
        if (mapping.DeadZones.TryGetValue("leftStick", out double leftDeadZone))
        {
            (double deadX, double deadY) = HidMaestroGamepadMapper.ApplyDeadZone(
                directionalAxisValues["leftX"],
                directionalAxisValues["leftY"],
                leftDeadZone);
            directionalAxisValues["leftX"] = deadX;
            directionalAxisValues["leftY"] = deadY;
        }
        if (mapping.DeadZones.TryGetValue("rightStick", out double rightDeadZone))
        {
            (double deadX, double deadY) = HidMaestroGamepadMapper.ApplyDeadZone(
                directionalAxisValues["rightX"],
                directionalAxisValues["rightY"],
                rightDeadZone);
            directionalAxisValues["rightX"] = deadX;
            directionalAxisValues["rightY"] = deadY;
        }

        var pressed = new HashSet<string>(StringComparer.Ordinal);
        foreach (GamepadControlOption source in GamepadControlCatalog.AllButtonSources)
        {
            bool sourcePressed;
            if (GamepadControlCatalog.TryParseDirectionalAxisSource(
                    source.Id, out string dirAxisId, out int dirSign))
            {
                double dirValue = directionalAxisValues.GetValueOrDefault(dirAxisId);
                sourcePressed = dirSign > 0
                    ? dirValue > GamepadControlCatalog.DirectionalAxisThreshold
                    : dirValue < -GamepadControlCatalog.DirectionalAxisThreshold;
            }
            else
            {
                sourcePressed = source.InputName is not null &&
                    snapshot.Buttons.Any(b => b.Name == source.InputName && b.IsPressed);
            }
            if (!sourcePressed)
            {
                continue;
            }

            string target = mapping.ButtonMappings.TryGetValue(source.Id, out string? mapped)
                ? mapped
                : source.Id;
            string normalized = NormalizeButtonTarget(target, source.Id);
            if (InjectedControlCatalog.IsInjectedButtonTarget(normalized))
            {
                pressed.Add(normalized);
            }
        }

        InputInjection.SetButtons(device.DeviceKey, pressed);

        double sensitivity = mapping.MouseMoveSensitivity > 0d
            ? mapping.MouseMoveSensitivity
            : 3d;
        foreach (GamepadControlOption source in GamepadControlCatalog.Axes)
        {
            if (source.InputName is null)
            {
                continue;
            }

            string target = mapping.AxisMappings.TryGetValue(source.Id, out string? mapped)
                ? mapped
                : source.Id;
            string normalized = NormalizeAxisTarget(target, source.Id);
            if (!InjectedControlCatalog.IsInjectedAxisTarget(normalized))
            {
                continue;
            }

            double value = snapshot.Axes
                .FirstOrDefault(axis => axis.Name == source.InputName)?.Value ?? 0d;
            if (mapping.AxisInversions.GetValueOrDefault(source.Id))
            {
                value = source.Id.Contains("Trigger", StringComparison.Ordinal)
                    ? 1d - value
                    : -value;
            }

            InputInjection.SetAxis(device.DeviceKey, normalized, value, sensitivity);
        }
    }


    private async Task ApplyComboActionsAsync(
        VirtualGamepadControllerViewModel item,
        ConnectedGamepad device,
        GamepadInputSnapshot snapshot,
        ControllerProfile? profile,
        ComboEvaluation evaluation,
        bool virtualOutputActive = true)
    {
        if (evaluation.TriggeredCombos.Count == 0)
        {
            return;
        }

        foreach (ControllerCombo combo in evaluation.TriggeredCombos)
        {
            WriteAutoHideDiagnostic(
                DiagnosticLogLevel.Information,
                $"Combo disparado. Controlador={item.Record.ControllerId}; " +
                $"nombre=\"{combo.DisplayName}\"; accion={combo.ActionType}; " +
                $"botones={string.Join("+", combo.Buttons)}; mando={DescribeDevice(device)}.");
            bool hasInjectedTargets = combo.TargetButtons.Any(
                InjectedControlCatalog.IsInjectedButtonTarget);
            if (!virtualOutputActive &&
                combo.ActionType != ComboActionTypes.PowerOff &&
                combo.ActionType != ComboActionTypes.StopOutput &&
                combo.ActionType != ComboActionTypes.SwitchType &&
                combo.ActionType != ComboActionTypes.SwitchTypeTo &&
                combo.ActionType != ComboActionTypes.SwitchManufacturer &&
                combo.ActionType != ComboActionTypes.SwitchProfile &&
                combo.ActionType != ComboActionTypes.RestoreProfile &&
                combo.ActionType != ComboActionTypes.ShowInfo &&
                !(combo.ActionType == ComboActionTypes.Buttons && hasInjectedTargets))
            {
                continue;
            }

            if (combo.ActionType == ComboActionTypes.StopOutput)
            {
                if (virtualOutputActive)
                {
                    item.SetStatus($"Combo «{combo.DisplayName}»: se detuvo la salida virtual.");
                    await StopVirtualGamepadNotifyingAsync(item);
                    virtualOutputActive = false;
                }
                else
                {
                    item.SetStatus($"Combo «{combo.DisplayName}»: se reactivó la salida virtual.");
                    await StartVirtualGamepadAsync(item);
                    virtualOutputActive = true;
                }

                continue;
            }

            if (combo.ActionType == ComboActionTypes.Buttons)
            {
                foreach (string target in combo.TargetButtons)
                {
                    if (InjectedControlCatalog.IsInjectedButtonTarget(target))
                    {
                        InputInjection.Pulse(device.DeviceKey, target);
                    }
                }

                continue;
            }

            if (combo.ActionType == ComboActionTypes.SwitchType ||
                combo.ActionType == ComboActionTypes.SwitchTypeTo ||
                combo.ActionType == ComboActionTypes.SwitchManufacturer)
            {
                if (virtualOutputActive)
                {
                    await SwitchVirtualGamepadTypeAsync(item, device, snapshot, profile, combo);
                }
                else
                {
                    await SwitchVirtualGamepadTypeForNextStartAsync(item, device, combo);
                }
                continue;
            }

            if (combo.ActionType == ComboActionTypes.SwitchProfile ||
                combo.ActionType == ComboActionTypes.RestoreProfile)
            {
                ApplyProfileOverrideCombo(item, device, combo);
                continue;
            }

            if (combo.ActionType == ComboActionTypes.PowerOff)
            {
                await PowerOffControllerCoreAsync(item, device, $"combo «{combo.DisplayName}»");
                continue;
            }

            if (combo.ActionType == ComboActionTypes.ShowInfo)
            {
                ShowControllerInfoNotification(item, device, profile, combo);
                continue;
            }
        }
    }

    /// <summary>
    /// Acciones de combo de perfil: «cambiar a perfil» activa un override
    /// temporal (durante la sesión, hasta restaurar o desconectar) y
    /// «restaurar perfil» lo elimina. No modifica el perfil asignado del mando.
    /// </summary>
    private void ApplyProfileOverrideCombo(
        VirtualGamepadControllerViewModel item,
        ConnectedGamepad device,
        ControllerCombo combo)
    {
        if (combo.ActionType == ComboActionTypes.RestoreProfile)
        {
            _comboProfileOverrides.Remove(device.DeviceKey);
            item.Update(
                item.Record,
                device,
                EffectiveProfileFor(item, device.DeviceKey)?.DisplayName ??
                    "Perfil por mando",
                item.IsRunning,
                ResolveEffectiveVirtualGamepadType(item, device.DeviceKey));
            SyncVirtualGamepadTypeWithEffectiveProfile(item, device);
            item.SetStatus($"Combo «{combo.DisplayName}»: se restauró el perfil asignado.");
            WriteAutoHideDiagnostic(
                DiagnosticLogLevel.Information,
                $"Combo restauró perfil. Controlador={item.Record.ControllerId}; " +
                $"mando={DescribeDevice(device)}.");
            return;
        }

        Guid? targetId = Guid.TryParse(combo.ActionParameter, out Guid parsed)
            ? parsed
            : null;
        ControllerProfile? target = targetId is { } id ? FindProfileById(id) : null;
        if (target is null)
        {
            item.SetStatus($"Combo «{combo.DisplayName}»: el perfil de destino ya no existe.");
            return;
        }

        _comboProfileOverrides[device.DeviceKey] = target.ProfileId;
        item.Update(
            item.Record,
            device,
            EffectiveProfileFor(item, device.DeviceKey)?.DisplayName ??
                "Perfil por mando",
            item.IsRunning,
            ResolveEffectiveVirtualGamepadType(item, device.DeviceKey));
        SyncVirtualGamepadTypeWithEffectiveProfile(item, device);
        item.SetStatus($"Combo «{combo.DisplayName}»: perfil «{target.DisplayName}» activado.");
        WriteAutoHideDiagnostic(
            DiagnosticLogLevel.Information,
            $"Combo cambió perfil. Controlador={item.Record.ControllerId}; " +
            $"perfil=\"{target.DisplayName}\"; mando={DescribeDevice(device)}.");
    }

    /// <summary>
    /// Acción de combo «Mostrar información del mando»: notificación con los
    /// datos del dispositivo físico (modelo, fabricante, serie, conexión,
    /// batería, perfil y tipo de mando virtual configurado).
    /// </summary>
    private void ShowControllerInfoNotification(
        VirtualGamepadControllerViewModel item,
        ConnectedGamepad device,
        ControllerProfile? profile,
        ControllerCombo combo)
    {
        // Los toasts de Windows tienen altura limitada y recortan el texto
        // que no cabe, así que los datos se compactan: fabricante + IDs de
        // hardware en una línea y la batería (que ya incluye el transporte)
        // aparte. Perfil y tipo virtual van primero por ser lo más relevante.
        string manufacturerLine = string.Equals(
            device.ManufacturerLabel,
            device.HardwareIdLabel,
            StringComparison.Ordinal)
            ? $"Fabricante: {device.ManufacturerLabel}"
            : $"Fabricante: {device.ManufacturerLabel} · {device.HardwareIdLabel}";
        string? runningVirtualType = GetRunningVirtualGamepadTypeForDevice(device);
        var lines = new List<string>
        {
            manufacturerLine,
            $"Perfil: {profile?.DisplayName ?? "Perfil por mando"}",
            $"Tipo virtual: {(runningVirtualType is not null
                ? VirtualGamepadTypes.DisplayName(runningVirtualType)
                : "apagado")}"
        };

        // BatteryInfoText ya incluye el transporte («Batería: 80% · USB»);
        // si no hay datos de batería se muestra solo la conexión.
        lines.Add(device.HasBatteryInfo
            ? device.BatteryInfoText
            : device.ConnectionTransportText is { } transport
                ? $"Conexión: {transport}"
                : "Conexión: desconocida");

        _notifyEvent?.Invoke(NotificationEvents.ControllerInfo, device.Name, [.. lines]);
        item.SetStatus($"Combo «{combo.DisplayName}»: información del mando mostrada.");
        WriteAutoHideDiagnostic(
            DiagnosticLogLevel.Information,
            $"Combo de información disparado. Controlador={item.Record.ControllerId}; " +
            $"nombre=\"{combo.DisplayName}\"; mando={DescribeDevice(device)}.");
    }

    private async Task SwitchVirtualGamepadTypeAsync(
        VirtualGamepadControllerViewModel item,
        ConnectedGamepad device,
        GamepadInputSnapshot snapshot,
        ControllerProfile? profile,
        ControllerCombo combo)
    {
        IVirtualGamepadService? service = _virtualGamepadService;
        string? currentType = service?.GetRunningVirtualGamepadType(device.DeviceKey);
        if (service is null || currentType is null)
        {
            WriteAutoHideDiagnostic(
                DiagnosticLogLevel.Warning,
                $"Combo de cambio de tipo sin salida activa que conmutar. " +
                $"Controlador={item.Record.ControllerId}; mando={DescribeDevice(device)}.");
            return;
        }

        string newType = ResolveComboSwitchTargetType(combo, currentType);
        WriteAutoHideDiagnostic(
            DiagnosticLogLevel.Information,
            $"Cambio de tipo por combo. Controlador={item.Record.ControllerId}; " +
            $"de={currentType} a={newType}; mando={DescribeDevice(device)}.");
        item.SetStarting(true);
        try
        {
            await service.StopAsync(device.DeviceKey);
            await service.StartAsync(
                device,
                snapshot,
                profile?.WithMappingsFor(newType),
                newType);
            item.SetStatus(
                $"Combo «{combo.DisplayName}»: mando virtual {VirtualGamepadTypes.DisplayName(newType)} activo.");
            item.Update(
                item.Record,
                device,
                profile?.DisplayName ?? "Perfil por mando",
                isRunning: true,
                newType);
            // El tipo elegido por combo manda durante la sesión: la
            // sincronización por perfil efectivo no debe revertirlo.
            _comboVirtualTypeOverrides[device.DeviceKey] = newType;
            NotifyVirtualOutputStateChanged();
            _notifyEvent?.Invoke(
                NotificationEvents.VirtualTypeChanged,
                "Tipo de mando virtual cambiado",
                [$"{device.Name}: {VirtualGamepadTypes.DisplayName(currentType)} → {VirtualGamepadTypes.DisplayName(newType)}",
                 $"Perfil: {profile?.DisplayName ?? "Perfil por mando"}"]);
            _ = ApplyLedStateAsync(item);
        }
        catch (Exception exception) when (
            exception is DllNotFoundException or
            BadImageFormatException or
            EntryPointNotFoundException or
            InvalidOperationException or
            IOException or
            System.ComponentModel.Win32Exception or
            UnauthorizedAccessException)
        {
            item.SetStatus(
                $"Combo «{combo.DisplayName}»: no se pudo cambiar el tipo de mando virtual: {exception.Message}");
            _reportError?.Invoke(item.StatusMessage, exception);
            try
            {
                await service.StartAsync(
                    device,
                    snapshot,
                    profile?.WithMappingsFor(currentType),
                    currentType);
                item.Update(
                    item.Record,
                    device,
                    profile?.DisplayName ?? "Perfil por mando",
                    isRunning: true,
                    currentType);
                NotifyVirtualOutputStateChanged();
                _ = ApplyLedStateAsync(item);
            }
            catch (Exception restartException) when (
                restartException is InvalidOperationException or
                IOException or
                System.ComponentModel.Win32Exception or
                UnauthorizedAccessException)
            {
                item.SetStatus(
                    $"Combo «{combo.DisplayName}»: la salida virtual no pudo reiniciarse: {restartException.Message}");
            }
        }
        finally
        {
            item.SetStarting(false);
        }
    }

    private async Task SwitchVirtualGamepadTypeForNextStartAsync(
        VirtualGamepadControllerViewModel item,
        ConnectedGamepad device,
        ControllerCombo combo)
    {
        string currentType = ResolveVirtualGamepadType(item.Record);
        string newType = ResolveComboSwitchTargetType(combo, currentType);
        ControllerRecord updated = item.Record with
        {
            SettingOverrides = item.Record.SettingOverrides with
            {
                VirtualGamepadType = newType
            },
            UpdatedAtUtc = DateTimeOffset.UtcNow
        };
        if (await SaveRecordAsync(item, updated))
        {
            WriteAutoHideDiagnostic(
                DiagnosticLogLevel.Information,
                $"Cambio de tipo por combo (salida detenida). Controlador={item.Record.ControllerId}; " +
                $"de={currentType} a={newType}; mando={DescribeDevice(device)}.");
            item.SetStatus(
                $"Combo «{combo.DisplayName}»: el próximo mando virtual será {VirtualGamepadTypes.DisplayName(newType)}.");
            item.Update(
                item.Record,
                device,
                item.ProfileName,
                isRunning: false,
                newType);
            NotifyVirtualOutputStateChanged();
            _notifyEvent?.Invoke(
                NotificationEvents.VirtualTypeChanged,
                "Tipo de mando virtual (próximo inicio)",
                [$"{device.Name}: {VirtualGamepadTypes.DisplayName(currentType)} → {VirtualGamepadTypes.DisplayName(newType)}",
                 $"Perfil: {item.ProfileName}"]);
        }
    }

    /// <summary>Tipo concreto pedido por la acción «switchTypeTo», si lo hay.</summary>
    private static string? ComboTargetType(ControllerCombo combo) =>
        combo.ActionType == ComboActionTypes.SwitchTypeTo &&
        VirtualGamepadTypes.IsSupported(combo.ActionParameter)
            ? VirtualGamepadTypes.Normalize(combo.ActionParameter)
            : null;

    /// <summary>
    /// Tipo destino de una acción de cambio de tipo: «switchTypeTo» usa su
    /// parámetro, «switchManufacturer» alterna entre los tipos configurados en
    /// «Automático por fabricante» (Sony ↔ Xbox) y el resto sigue el ciclo.
    /// </summary>
    private string ResolveComboSwitchTargetType(ControllerCombo combo, string currentType)
    {
        if (combo.ActionType == ComboActionTypes.SwitchManufacturer)
        {
            bool toMicrosoft = VirtualGamepadTypes.IsSony(currentType);
            ControllerSettings settings = _globalPreset.Settings;
            return toMicrosoft
                ? VirtualGamepadTypes.NormalizeConfigured(
                    settings.AutoVirtualTypeMicrosoft, VirtualGamepadTypes.Xbox360)
                : VirtualGamepadTypes.NormalizeConfigured(
                    settings.AutoVirtualTypeSony, VirtualGamepadTypes.DualShock4);
        }

        return ComboTargetType(combo) ?? VirtualGamepadTypes.Other(currentType);
    }

    private async Task<bool> SaveRecordAsync(
        VirtualGamepadControllerViewModel item,
        ControllerRecord updated)
    {
        if (_temporaryControllerIds.Contains(updated.ControllerId))
        {
            int tempIndex = _temporaryRecords.FindIndex(
                record => record.ControllerId == updated.ControllerId);
            if (tempIndex >= 0)
            {
                _temporaryRecords[tempIndex] = updated;
            }

            item.UpdateRecord(updated);
            return true;
        }

        if (_controllerRepository is null)
        {
            item.SetStatus("No se puede guardar la configuración.");
            return false;
        }

        await _controllerRepository.SaveAsync(updated);
        int index = SavedControllers.IndexOf(item.Record);
        if (index >= 0)
        {
            SavedControllers[index] = updated;
        }

        item.UpdateRecord(updated);
        _onControllerUpdated(updated);
        return true;
    }

    private async Task ToggleAutoStartVirtualGamepadAsync(VirtualGamepadControllerViewModel item)
    {
        if (_controllerRepository is null || item.IsStarting)
        {
            item.SetStatus("No se puede guardar la opción de inicio automático.");
            return;
        }

        bool startNow = false;
        item.SetStarting(true);
        try
        {
            ControllerRecord updated = item.Record with
            {
                SettingOverrides = item.Record.SettingOverrides with
                {
                    AutoStartVirtualGamepad =
                        !EffectiveSettings(item.Record).AutoStartVirtualGamepad
                },
                UpdatedAtUtc = DateTimeOffset.UtcNow
            };
            await SaveRecordAsync(item, updated);
            item.SetStatus(EffectiveSettings(updated).AutoStartVirtualGamepad
                ? "Se iniciará automáticamente cuando conectes este mando."
                : "El inicio automático quedó desactivado.");
            startNow = EffectiveSettings(updated).AutoStartVirtualGamepad &&
                item.ConnectedDevice is not null;
            if (startNow && item.ConnectedDevice is { } device)
            {
                _autoStartAttempts[updated.ControllerId] = device.DeviceKey;
            }
        }
        catch (Exception exception) when (
            exception is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            item.SetStatus($"No se pudo guardar la preferencia: {exception.Message}");
            _reportError?.Invoke(item.StatusMessage, exception);
        }
        finally
        {
            item.SetStarting(false);
        }

        if (startNow)
        {
            await StartVirtualGamepadAsync(item);
        }
    }

    private async Task ToggleAutoHidePhysicalGamepadAsync(VirtualGamepadControllerViewModel item)
    {
        if (_controllerRepository is null || item.IsStarting)
        {
            item.SetStatus("No se puede guardar la opción de ocultamiento automático.");
            return;
        }

        item.SetStarting(true);
        try
        {
            ControllerRecord updated = item.Record with
            {
                SettingOverrides = item.Record.SettingOverrides with
                {
                    AutoHidePhysicalGamepad =
                        !EffectiveSettings(item.Record).AutoHidePhysicalGamepad
                },
                UpdatedAtUtc = DateTimeOffset.UtcNow
            };
            await SaveRecordAsync(item, updated);
            item.SetStatus(EffectiveSettings(updated).AutoHidePhysicalGamepad
                ? "El mando físico se ocultará al iniciar la salida virtual."
                : "El ocultamiento automático del mando físico quedó desactivado.");
        }
        catch (Exception exception) when (
            exception is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            item.SetStatus($"No se pudo guardar la preferencia: {exception.Message}");
            _reportError?.Invoke(item.StatusMessage, exception);
        }
        finally
        {
            item.SetStarting(false);
        }
    }

    private bool IsDeviceHiddenByGdm(ConnectedGamepad device)
    {
        if (string.IsNullOrWhiteSpace(device.DevicePath))
        {
            return false;
        }

        if (_isDeviceHiddenByGdm is not null)
        {
            return _isDeviceHiddenByGdm(device);
        }

        return device.IsHiddenByGdm;
    }
    private void RefreshPowerOffSupportIfNeeded(
        VirtualGamepadControllerViewModel item,
        ConnectedGamepad? device)
    {
        if (_powerOffService is null)
        {
            return;
        }

        string key = device?.DeviceKey ?? "(desconectado)";
        if (_powerOffSupportCheckedKeys.GetValueOrDefault(item.Record.ControllerId) == key)
        {
            return;
        }

        _powerOffSupportCheckedKeys[item.Record.ControllerId] = key;
        if (device is null)
        {
            item.SetPowerOffSupport("Conecta el mando físico para consultar si se puede apagar.");
            return;
        }

        if (device.IsVirtualGamepad || string.IsNullOrWhiteSpace(device.DevicePath))
        {
            item.SetPowerOffSupport("Los mandos virtuales no se pueden apagar desde GDM.");
            return;
        }

        _ = RefreshPowerOffSupportAsync(item, device);
    }

    private async Task RefreshPowerOffSupportAsync(
        VirtualGamepadControllerViewModel item,
        ConnectedGamepad device)
    {
        try
        {
            bool supported = await _powerOffService!.SupportsPowerOffAsync(device);
            if (item.ConnectedDevice?.DeviceKey != device.DeviceKey)
            {
                return;
            }

            item.SetPowerOffSupport(supported
                ? "Apagado disponible: el mando está conectado por Bluetooth. Al apagarlo se suspenderá sin desemparejarlo de Windows; pulsa su botón de encendido para reconectarlo."
                : "Este mando no se puede apagar por software: el apagado solo está disponible para mandos conectados por Bluetooth.");
        }
        catch (Exception exception) when (
            exception is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            item.SetPowerOffSupport("No se pudo consultar el soporte de apagado del mando.");
        }
    }

    public Task PowerOffControllerAsync(VirtualGamepadControllerViewModel? item)
    {
        if (item?.ConnectedDevice is not { } device)
        {
            item?.SetStatus("Conecta el mando físico para poder apagarlo.");
            return Task.CompletedTask;
        }

        return PowerOffControllerCoreAsync(item, device, "manual");
    }

    private async Task PowerOffControllerCoreAsync(
        VirtualGamepadControllerViewModel item,
        ConnectedGamepad device,
        string reason)
    {
        IControllerPowerOffService? service = _powerOffService;
        if (service is null)
        {
            item.SetStatus("El apagado de mandos no está disponible en esta sesión.");
            return;
        }

        // Con cable el mando nunca se apaga: el apagado por software solo
        // suspende el enlace Bluetooth y con USB el usuario espera que siga
        // encendido (cargando o en uso alámbrico).
        if (device.ConnectionTransport == GamepadConnectionTransport.Usb ||
            IsChargingOrWired(device))
        {
            item.SetStatus($"No se puede apagar el mando ({reason}): está conectado por cable.");
            WriteAutoHideDiagnostic(
                DiagnosticLogLevel.Information,
                $"Apagado rechazado: mando conectado por cable. Controlador={item.Record.ControllerId}; " +
                $"motivo={reason}; mando={DescribeDevice(device)}.");
            return;
        }

        Task? stopTask = _virtualGamepadService?.IsRunningFor(device.DeviceKey) == true
            ? StopVirtualGamepadSilentlyAsync(item)
            : null;

        item.SetStatus($"Apagando el mando físico ({reason})…");
        var powerOffWatch = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            ControllerPowerOffResult result = await service.TryPowerOffAsync(device);
            powerOffWatch.Stop();

            WriteAutoHideDiagnostic(
                DiagnosticLogLevel.Information,
                $"Apagado de mando físico completado. Controlador={item.Record.ControllerId}; " +
                $"motivo={reason}; ioctlMs={powerOffWatch.ElapsedMilliseconds}; " +
                $"estado={result.Status}; mando={DescribeDevice(device)}.");
            switch (result.Status)
            {
                case ControllerPowerOffStatus.PoweredOff:
                    item.SetStatus(
                        $"Mando apagado ({reason}). Pulsa su botón de encendido para reconectarlo; no se ha desemparejado de Windows.");
                    WriteAutoHideDiagnostic(
                        DiagnosticLogLevel.Information,
                        $"Mando físico apagado por {reason}. Controlador={item.Record.ControllerId}; " +
                        $"mando={DescribeDevice(device)}.");
                    break;
                case ControllerPowerOffStatus.NotConnected:
                    item.SetStatus(
                        $"No se pudo apagar el mando ({reason}): {result.Detail}. Si está conectado por USB no admite apagado por software.");
                    WriteAutoHideDiagnostic(
                        DiagnosticLogLevel.Warning,
                        $"Apagado de mando sin enlace Bluetooth activo. Controlador={item.Record.ControllerId}; " +
                        $"mando={DescribeDevice(device)}; motivo={reason}.");
                    break;
                case ControllerPowerOffStatus.UnsupportedDevice:
                    item.SetStatus(
                        $"No se puede apagar este mando: {result.Detail ?? "solo los mandos Bluetooth admiten apagado"}.");
                    break;
                default:
                    item.SetStatus($"No se pudo apagar el mando ({reason}): {result.Detail ?? "error desconocido"}.");
                    WriteAutoHideDiagnostic(
                        DiagnosticLogLevel.Warning,
                        $"Falló el apagado del mando físico. Controlador={item.Record.ControllerId}; " +
                        $"mando={DescribeDevice(device)}; motivo={reason}; detalle={result.Detail}.");
                    break;
            }

            if (stopTask is not null)
            {
                await stopTask;
            }
        }
        catch (Exception exception) when (
            exception is IOException or
            InvalidOperationException or
            System.ComponentModel.Win32Exception or
            UnauthorizedAccessException)
        {
            if (stopTask is not null)
            {
                try
                {
                    await stopTask;
                }
                catch
                {
                }
            }

            item.SetStatus($"No se pudo apagar el mando ({reason}): {exception.Message}");
            _reportError?.Invoke(item.StatusMessage, exception);
        }
    }

    public async Task SaveVibrationSettingsAsync(
        VirtualGamepadControllerViewModel item,
        bool enabled)
    {
        if (_controllerRepository is null)
        {
            item.SetStatus("No se puede guardar la vibración.");
            return;
        }

        try
        {
            ControllerRecord updated = item.Record with
            {
                SettingOverrides = item.Record.SettingOverrides with
                {
                    VibrationEnabled = enabled
                },
                UpdatedAtUtc = DateTimeOffset.UtcNow
            };
            await SaveRecordAsync(item, updated);
        }
        catch (Exception exception) when (
            exception is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            item.SetStatus($"No se pudo guardar la vibración: {exception.Message}");
            _reportError?.Invoke(item.StatusMessage, exception);
        }
    }

    public async Task SaveInputPollIntervalSettingsAsync(
        VirtualGamepadControllerViewModel item,
        int intervalMs)
    {
        if (_controllerRepository is null)
        {
            item.SetStatus("No se puede guardar el intervalo de sondeo.");
            return;
        }

        try
        {
            ControllerRecord updated = item.Record with
            {
                SettingOverrides = item.Record.SettingOverrides with
                {
                    InputPollIntervalMs = intervalMs <= 0 ? 0 : Math.Clamp(intervalMs, 4, 100)
                },
                UpdatedAtUtc = DateTimeOffset.UtcNow
            };
            await SaveRecordAsync(item, updated);
            VirtualPollIntervalChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception exception) when (
            exception is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            item.SetStatus($"No se pudo guardar el intervalo de sondeo: {exception.Message}");
            _reportError?.Invoke(item.StatusMessage, exception);
        }
    }

    public async Task SaveMotionSettingsAsync(
        VirtualGamepadControllerViewModel item,
        bool enabled)
    {
        if (_controllerRepository is null)
        {
            item.SetStatus("No se puede guardar el ajuste de movimiento.");
            return;
        }

        try
        {
            ControllerRecord updated = item.Record with
            {
                SettingOverrides = item.Record.SettingOverrides with
                {
                    MotionEnabled = enabled
                },
                UpdatedAtUtc = DateTimeOffset.UtcNow
            };
            await SaveRecordAsync(item, updated);
        }
        catch (Exception exception) when (
            exception is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            item.SetStatus($"No se pudo guardar el movimiento: {exception.Message}");
            _reportError?.Invoke(item.StatusMessage, exception);
        }
    }

    public async Task SaveMotionIntervalSettingsAsync(
        VirtualGamepadControllerViewModel item,
        int intervalMs)
    {
        if (_controllerRepository is null)
        {
            item.SetStatus("No se puede guardar el intervalo de movimiento.");
            return;
        }

        try
        {
            ControllerRecord updated = item.Record with
            {
                SettingOverrides = item.Record.SettingOverrides with
                {
                    MotionPollIntervalMs = intervalMs <= 0 ? 0 : Math.Clamp(intervalMs, 4, 100)
                },
                UpdatedAtUtc = DateTimeOffset.UtcNow
            };
            await SaveRecordAsync(item, updated);
        }
        catch (Exception exception) when (
            exception is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            item.SetStatus($"No se pudo guardar el intervalo de movimiento: {exception.Message}");
            _reportError?.Invoke(item.StatusMessage, exception);
        }
    }

    public async Task SaveMotionInvertSettingsAsync(
        VirtualGamepadControllerViewModel item,
        bool invertPitch,
        bool invertYaw,
        bool invertRoll)
    {
        if (_controllerRepository is null)
        {
            item.SetStatus("No se puede guardar la inversión de ejes.");
            return;
        }

        try
        {
            ControllerRecord updated = item.Record with
            {
                Settings = item.Record.Settings with
                {
                    MotionInvertGyroPitch = invertPitch,
                    MotionInvertGyroYaw = invertYaw,
                    MotionInvertGyroRoll = invertRoll
                },
                UpdatedAtUtc = DateTimeOffset.UtcNow
            };
            await SaveRecordAsync(item, updated);
        }
        catch (Exception exception) when (
            exception is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            item.SetStatus($"No se pudo guardar la inversión de ejes: {exception.Message}");
            _reportError?.Invoke(item.StatusMessage, exception);
        }
    }

    public async Task CalibrateMotionAsync(VirtualGamepadControllerViewModel item)
    {
        if (_inputService is null || _controllerRepository is null)
        {
            item.SetStatus("No se puede calibrar: faltan servicios.");
            return;
        }

        ConnectedGamepad? device = item.ConnectedDevice;
        if (device is null)
        {
            item.SetStatus("Conecta el mando físico antes de calibrar.");
            return;
        }

        item.SetStatus("Calibrando movimiento: mantén el mando quieto...");
        double pitch = 0d, yaw = 0d, roll = 0d;
        int samples = 0;
        var started = System.Diagnostics.Stopwatch.StartNew();
        while (started.ElapsedMilliseconds < 1500)
        {
            try
            {
                GamepadInputSnapshot? snapshot = await _inputService.ReadInputAsync(device.DeviceKey);
                if (snapshot?.Motion is { HasGyroscope: true } motion)
                {
                    pitch += motion.GyroPitchRadS;
                    yaw += motion.GyroYawRadS;
                    roll += motion.GyroRollRadS;
                    samples++;
                }
            }
            catch
            {
            }

            await Task.Delay(50);
        }

        if (samples == 0)
        {
            item.SetStatus("No se recibieron datos del giróscopo; no se calibró.");
            return;
        }

        try
        {
            ControllerRecord updated = item.Record with
            {
                Settings = item.Record.Settings with
                {
                    MotionCalibrated = true,
                    MotionGyroBiasPitchRadS = pitch / samples,
                    MotionGyroBiasYawRadS = yaw / samples,
                    MotionGyroBiasRollRadS = roll / samples
                },
                UpdatedAtUtc = DateTimeOffset.UtcNow
            };
            await SaveRecordAsync(item, updated);
            item.SetStatus($"Movimiento calibrado con {samples} muestras.");
        }
        catch (Exception exception) when (
            exception is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            item.SetStatus($"No se pudo guardar la calibración: {exception.Message}");
            _reportError?.Invoke(item.StatusMessage, exception);
        }
    }

    private void OnVirtualRumbleOutput(string deviceKey, int lowMotor, int highMotor)
    {
        if (_inputService is null)
        {
            return;
        }

        _ = System.Windows.Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            VirtualGamepadControllerViewModel? item = VirtualGamepads.FirstOrDefault(
                candidate => candidate.ConnectedDevice?.DeviceKey == deviceKey);
            if (item is null || !EffectiveSettings(item.Record).VibrationEnabled)
            {
                _rumbleHoldStates.Remove(deviceKey);
                _rumbleZeroPendingMs.Remove(deviceKey);
                _rumbleForwardSendMs.Remove(deviceKey);
                return;
            }

            int low = Math.Clamp(lowMotor, 0, 255) * 257;
            int high = Math.Clamp(highMotor, 0, 255) * 257;
            long now = Environment.TickCount64;
            if (low == 0 && high == 0)
            {
                // No se corta al instante: se marca la parada y PulseRumbleHolds
                // la confirma solo si no llega otro paquete de vibración.
                _rumbleZeroPendingMs[deviceKey] = now;
                return;
            }

            _rumbleZeroPendingMs.Remove(deviceKey);
            _rumbleHoldStates[deviceKey] = new RumbleHoldState(low, high, now);
            EnsureRumbleHoldTimer();
            if (now - _lastRumbleForwardLogMs > 2000)
            {
                _lastRumbleForwardLogMs = now;
                _writeDiagnostic?.Invoke(
                    DiagnosticLogLevel.Information,
                    "Reenvío de vibración",
                    null);
            }

            // El timer de hold ya reenvía cada 120 ms; el envío inmediato solo
            // acelera el arranque y va limitado a la misma cadencia para no
            // duplicar reportes (crítico en mandos físicos por Bluetooth).
            if (now - _rumbleForwardSendMs.GetValueOrDefault(deviceKey) >= RumbleForwardMinIntervalMs)
            {
                _rumbleForwardSendMs[deviceKey] = now;
                ConnectedGamepad? physicalDevice = item.ConnectedDevice;
                if (physicalDevice is not null && ShouldUseGameInputHaptics(physicalDevice))
                {
                    SendGameInputHaptics(deviceKey, physicalDevice, low, high, null, null);
                }
                else
                {
                    _ = _inputService.RumbleAsync(deviceKey, low, high, 200);
                }
            }
        });
    }

    // Con el reenvío de gatillos activo, los Xbox físicos se conducen por
    // GameInput.SetRumbleState que fija los 4 motores a la vez: el rumble del
    // cuerpo debe ir por la misma vía o pisaría los impulse de gatillo.
    private bool ShouldUseGameInputHaptics(ConnectedGamepad device) =>
        (_forwardTriggerEffects?.Invoke() ?? false) &&
        device.VendorId == 0x045E &&
        _gameInputService?.HasDevice(device.DevicePath) == true;

    private void SendGameInputHaptics(
        string deviceKey,
        ConnectedGamepad device,
        int? lowMotor,
        int? highMotor,
        float? leftTrigger,
        float? rightTrigger)
    {
        if (_gameInputService?.HasDevice(device.DevicePath) != true)
        {
            return;
        }

        if (!_xboxHapticStates.TryGetValue(deviceKey, out XboxHapticState? state))
        {
            state = new XboxHapticState();
            _xboxHapticStates[deviceKey] = state;
        }

        state.DevicePath = device.DevicePath;
        if (lowMotor is { } low)
        {
            state.Low = low / 65535f;
        }
        if (highMotor is { } high)
        {
            state.High = high / 65535f;
        }
        if (leftTrigger is { } left)
        {
            state.LeftTrigger = left;
        }
        if (rightTrigger is { } right)
        {
            state.RightTrigger = right;
        }

        _gameInputService.TrySetRumble(
            device.DevicePath,
            state.Low,
            state.High,
            state.LeftTrigger,
            state.RightTrigger);
    }

    private void OnVirtualTriggerEffect(string deviceKey, VirtualTriggerEffect effect)
    {
        _ = System.Windows.Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            VirtualGamepadControllerViewModel? item = VirtualGamepads.FirstOrDefault(
                candidate => candidate.ConnectedDevice?.DeviceKey == deviceKey);
            ConnectedGamepad? device = item?.ConnectedDevice;
            if (device is null ||
                !(_forwardTriggerEffects?.Invoke() ?? false) ||
                !EffectiveSettings(item!.Record).VibrationEnabled)
            {
                return;
            }

            if (effect.LeftAdaptive is not null || effect.RightAdaptive is not null)
            {
                if (device.VendorId == 0x054C && _ledService is not null)
                {
                    if (device.DevicePath is { } adaptivePath)
                    {
                        _adaptiveTriggerPaths[deviceKey] = adaptivePath;
                    }
                    _ = _ledService.TrySetAdaptiveTriggersAsync(
                        device,
                        effect.LeftAdaptive,
                        effect.RightAdaptive);
                }
                return;
            }

            if ((effect.LeftImpulse is not null || effect.RightImpulse is not null) &&
                device.VendorId == 0x045E &&
                ShouldUseGameInputHaptics(device))
            {
                SendGameInputHaptics(
                    deviceKey,
                    device,
                    null,
                    null,
                    effect.LeftImpulse,
                    effect.RightImpulse);
            }
        });
    }

    private void EnsureRumbleHoldTimer()
    {
        if (_rumbleHoldTimer is not null)
        {
            return;
        }

        _rumbleHoldTimer = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(120)
        };
        _rumbleHoldTimer.Tick += (_, _) => PulseRumbleHolds();
        _rumbleHoldTimer.Start();
    }

    private void PulseRumbleHolds()
    {
        if (_inputService is null)
        {
            _rumbleHoldStates.Clear();
            return;
        }

        long now = Environment.TickCount64;
        foreach ((string deviceKey, RumbleHoldState state) in _rumbleHoldStates.ToArray())
        {
            VirtualGamepadControllerViewModel? item = VirtualGamepads.FirstOrDefault(
                candidate => candidate.ConnectedDevice?.DeviceKey == deviceKey);
            if (item is null ||
                !EffectiveSettings(item.Record).VibrationEnabled ||
                now - state.LastEventMs > RumbleHoldSilenceMs)
            {
                _rumbleHoldStates.Remove(deviceKey);
                _rumbleZeroPendingMs.Remove(deviceKey);
                _rumbleForwardSendMs.Remove(deviceKey);
                if (_xboxHapticStates.Remove(deviceKey, out XboxHapticState? staleHaptics) &&
                    staleHaptics.DevicePath is { } stalePath)
                {
                    _gameInputService?.TrySetRumble(stalePath, 0f, 0f, 0f, 0f);
                }
                continue;
            }

            if (_rumbleZeroPendingMs.TryGetValue(deviceKey, out long zeroPendingAt) &&
                now - zeroPendingAt >= RumbleStopConfirmMs)
            {
                _rumbleZeroPendingMs.Remove(deviceKey);
                _rumbleHoldStates.Remove(deviceKey);
                _rumbleForwardSendMs.Remove(deviceKey);
                ConnectedGamepad? zeroDevice = item?.ConnectedDevice;
                if (zeroDevice is not null && ShouldUseGameInputHaptics(zeroDevice))
                {
                    SendGameInputHaptics(deviceKey, zeroDevice, 0, 0, null, null);
                }
                else
                {
                    _ = _inputService.RumbleAsync(deviceKey, 0, 0, 60);
                }
                continue;
            }

            if (now - _rumbleForwardSendMs.GetValueOrDefault(deviceKey) >= RumbleForwardMinIntervalMs)
            {
                _rumbleForwardSendMs[deviceKey] = now;
                ConnectedGamepad? pulseDevice = item?.ConnectedDevice;
                if (pulseDevice is not null && ShouldUseGameInputHaptics(pulseDevice))
                {
                    SendGameInputHaptics(
                        deviceKey, pulseDevice, state.Low, state.High, null, null);
                }
                else
                {
                    _ = _inputService.RumbleAsync(deviceKey, state.Low, state.High, 200);
                }
            }
        }

        foreach (string staleKey in _rumbleZeroPendingMs.Keys
            .Where(key => !_rumbleHoldStates.ContainsKey(key))
            .ToArray())
        {
            _rumbleZeroPendingMs.Remove(staleKey);
        }

        if (_rumbleHoldStates.Count == 0)
        {
            _rumbleHoldTimer?.Stop();
            _rumbleHoldTimer = null;
        }
    }

    public async Task PollControllerIdlePowerOffAsync()
    {
        if (_inputService is null || _powerOffService is null)
        {
            return;
        }

        DateTimeOffset now = DateTimeOffset.UtcNow;
        foreach (VirtualGamepadControllerViewModel item in VirtualGamepads.ToArray())
        {
            int timeoutSeconds = ControllerPowerOff.Normalize(EffectiveSettings(item.Record).PowerOffIdleSeconds);
            ConnectedGamepad? device = item.ConnectedDevice;
            if (timeoutSeconds <= 0 || device is null || device.IsVirtualGamepad)
            {
                _idlePowerOffStates.Remove(item.Record.ControllerId);
                continue;
            }

            if (!_idlePowerOffStates.TryGetValue(item.Record.ControllerId, out IdlePowerOffState? state) ||
                state.DeviceKey != device.DeviceKey)
            {
                _idlePowerOffStates[item.Record.ControllerId] = new IdlePowerOffState(
                    device.DeviceKey,
                    lastSnapshot: null,
                    now,
                    powerOffTriggered: false);
                continue;
            }

            GamepadInputSnapshot? snapshot = await _inputService.ReadInputAsync(device.DeviceKey);
            if (snapshot is null)
            {
                _idlePowerOffStates.Remove(item.Record.ControllerId);
                continue;
            }

            if (state.LastSnapshot is null || !SnapshotsEqual(state.LastSnapshot, snapshot))
            {
                state.LastSnapshot = snapshot;
                state.LastActivityUtc = now;
                state.PowerOffTriggered = false;
                continue;
            }

            if (!state.PowerOffTriggered &&
                now - state.LastActivityUtc >= TimeSpan.FromSeconds(timeoutSeconds))
            {
                state.PowerOffTriggered = true;
                WriteAutoHideDiagnostic(
                    DiagnosticLogLevel.Information,
                    $"Apagado por inactividad. Controlador={item.Record.ControllerId}; " +
                    $"mando={DescribeDevice(device)}; tiempoSinActividad={(now - state.LastActivityUtc).TotalSeconds:F0}s; " +
                    $"salidaVirtualActiva={_virtualGamepadService?.IsRunningFor(device.DeviceKey) == true}.");
                await PowerOffControllerCoreAsync(
                    item,
                    device,
                    $"inactividad de {FormatIdleTimeout(timeoutSeconds)}");
            }
        }
    }

    private static bool SnapshotsEqual(GamepadInputSnapshot first, GamepadInputSnapshot second)
    {
        if (first.Buttons.Count != second.Buttons.Count ||
            first.Axes.Count != second.Axes.Count)
        {
            return false;
        }

        for (int index = 0; index < first.Buttons.Count; index++)
        {
            if (first.Buttons[index].IsPressed != second.Buttons[index].IsPressed)
            {
                return false;
            }
        }

        // Los ejes analógicos tienen deriva constante en reposo; se aplica
        // una zona muerta para que el ruido del ADC no cuente como actividad.
        for (int index = 0; index < first.Axes.Count; index++)
        {
            double a = IdleAxisValue(first.Axes[index].Value);
            double b = IdleAxisValue(second.Axes[index].Value);
            if (Math.Abs(a - b) > 0.05)
            {
                return false;
            }
        }

        return TouchpadsEqual(first.Touchpad, second.Touchpad);
    }

    private const double IdleAxisDeadzone = 0.12;

    private static double IdleAxisValue(double value) =>
        Math.Abs(value) < IdleAxisDeadzone ? 0d : value;

    private static bool TouchpadsEqual(TouchpadState? first, TouchpadState? second)
    {
        if (first is null || second is null)
        {
            return first is null && second is null;
        }

        return TouchpadFingersEqual(first.Finger0, second.Finger0) &&
            TouchpadFingersEqual(first.Finger1, second.Finger1);
    }

    private static bool TouchpadFingersEqual(
        TouchpadFingerState? first,
        TouchpadFingerState? second)
    {
        if (first is null || second is null)
        {
            return first is null && second is null;
        }

        return first.Active == second.Active &&
            first.Id == second.Id &&
            (!first.Active ||
                (Math.Abs(first.X - second.X) <= 0.02 &&
                 Math.Abs(first.Y - second.Y) <= 0.02));
    }

    private static string FormatIdleTimeout(int seconds) =>
        seconds % 3600 == 0
            ? $"{seconds / 3600} h"
            : seconds % 60 == 0
                ? $"{seconds / 60} min"
                : $"{seconds} s";

    private sealed class IdlePowerOffState(
        string deviceKey,
        GamepadInputSnapshot? lastSnapshot,
        DateTimeOffset lastActivityUtc,
        bool powerOffTriggered)
    {
        public string DeviceKey { get; } = deviceKey;
        public GamepadInputSnapshot? LastSnapshot { get; set; } = lastSnapshot;
        public DateTimeOffset LastActivityUtc { get; set; } = lastActivityUtc;
        public bool PowerOffTriggered { get; set; } = powerOffTriggered;
    }

    private async Task SavePowerOffSettingsAsync(
        VirtualGamepadControllerViewModel item,
        int idleSeconds)
    {
        if (_controllerRepository is null)
        {
            item.SetStatus("No se puede guardar el apagado por inactividad.");
            return;
        }

        try
        {
            int normalized = ControllerPowerOff.Normalize(idleSeconds);
            ControllerRecord updated = item.Record with
            {
                SettingOverrides = item.Record.SettingOverrides with
                {
                    PowerOffIdleSeconds = normalized
                },
                UpdatedAtUtc = DateTimeOffset.UtcNow
            };
            await SaveRecordAsync(item, updated);
            _idlePowerOffStates.Remove(item.Record.ControllerId);
            item.SetStatus(normalized > 0
                ? $"El mando se apagará tras {FormatIdleTimeout(normalized)} sin actividad."
                : "Apagado por inactividad desactivado.");
        }
        catch (Exception exception) when (
            exception is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            item.SetStatus($"No se pudo guardar el apagado por inactividad: {exception.Message}");
            _reportError?.Invoke(item.StatusMessage, exception);
        }
    }

    private async Task SaveLedSettingsAsync(
        VirtualGamepadControllerViewModel item,
        ControllerLedSettings ledSettings)
    {
        if (_controllerRepository is null)
        {
            item.SetStatus("No se pueden guardar las opciones de LED.");
            return;
        }

        try
        {
            ControllerLedSettings normalized = ControllerLedSettings.Normalize(ledSettings);
            ControllerRecord updated = item.Record with
            {
                SettingOverrides = item.Record.SettingOverrides with
                {
                    Led = normalized
                },
                UpdatedAtUtc = DateTimeOffset.UtcNow
            };
            await SaveRecordAsync(item, updated);
            await ApplyLedStateAsync(item);
        }
        catch (Exception exception) when (
            exception is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            item.SetStatus($"No se pudieron guardar las opciones de LED: {exception.Message}");
            _reportError?.Invoke(item.StatusMessage, exception);
        }
    }

    private async Task ApplyLedStateAsync(
        VirtualGamepadControllerViewModel item,
        bool forceRefresh = false)
    {
        ISonyControllerLedService? service = _ledService;
        ConnectedGamepad? device = item.ConnectedDevice;
        if (service is null ||
            device?.DevicePath is null ||
            !SonyControllerLedSupport.TryGetKind(
                device.VendorId,
                device.ProductId,
                out SonyControllerLedKind ledKind))
        {
            return;
        }

        ControllerSettings settings = EffectiveSettings(item.Record);
        ControllerLedSettings led = ControllerLedSettings.Normalize(settings.Led);
        byte red = 0, green = 0, blue = 0;
        int? playerNumber = null;
        switch (led.Mode)
        {
            case ControllerLedModes.Player:
                playerNumber = led.PlayerNumber;
                ControllerLedColor.TryParse(
                    led.PlayerColors.GetValueOrDefault(led.PlayerNumber),
                    out red,
                    out green,
                    out blue);
                break;
            case ControllerLedModes.Manual:
                ControllerLedColor.TryParse(led.ManualColor, out red, out green, out blue);
                break;
            case ControllerLedModes.VirtualOutput when item.IsRunning:
                string? runningType = _virtualGamepadService?.GetRunningVirtualGamepadType(device.DeviceKey);
                bool isXbox = VirtualGamepadTypes.IsXbox(runningType);
                red = 0;
                green = isXbox ? (byte)255 : (byte)0;
                blue = isXbox ? (byte)0 : (byte)255;
                break;
            case ControllerLedModes.VirtualOutput:
                if (ControllerLedColor.TryParse(led.VirtualOffColor, out byte offRed, out byte offGreen, out byte offBlue))
                {
                    red = offRed;
                    green = offGreen;
                    blue = offBlue;
                }
                else
                {
                    red = 200;
                    green = 200;
                    blue = 200;
                }
                break;
        }

        byte brightness = (byte)led.Brightness;
        double? effectScale = null;
        if (GetActiveBatteryAlertLevel(device.DeviceKey) is not null)
        {
            if (settings.BatteryAlertColorEnabled &&
                ControllerLedColor.TryParse(settings.BatteryAlertColor, out byte alertRed, out byte alertGreen, out byte alertBlue))
            {
                red = alertRed;
                green = alertGreen;
                blue = alertBlue;
                playerNumber = null;
            }

            if (settings.BatteryAlertEffectEnabled)
            {
                effectScale = BatteryEffectBrightnessScale(settings.BatteryAlertEffect);
            }
        }

        if (effectScale is null && IsChargingOrWired(device))
        {
            string chargingEffect = ChargingLedEffects.Normalize(settings.ChargingLedEffect);
            if (chargingEffect != ChargingLedEffects.None)
            {
                effectScale = ChargingEffectBrightnessScale(chargingEffect);
            }
        }

        if (effectScale is { } scale)
        {
            // El DualSense no aplica el byte led_brightness de forma fiable
            // (el driver de Linux nunca lo usa): el efecto debe escalar los
            // canales RGB, igual que en el DS4.
            if (ledKind is SonyControllerLedKind.DualShock4 or SonyControllerLedKind.DualSense)
            {
                red = ScaleLedChannel(red, scale);
                green = ScaleLedChannel(green, scale);
                blue = ScaleLedChannel(blue, scale);
            }
            else
            {
                brightness = (byte)Math.Clamp(
                    Math.Round(led.Brightness * scale),
                    ControllerLedSettings.MinBrightness,
                    ControllerLedSettings.MaxBrightness);
            }
        }
        var desiredLed = (red, green, blue, brightness, playerNumber);
        bool ledChanged =
            !_lastLedWrites.TryGetValue(device.DeviceKey, out var lastWrite) ||
            lastWrite != desiredLed;
        if (!forceRefresh && !ledChanged)
        {
            return;
        }

        try
        {
            SonyLedApplyResult result = await service.TrySetLightBarAsync(
                device,
                red,
                green,
                blue,
                brightness,
                playerNumber,
                forceRefresh,
                effectScale is not null);
            if (result != SonyLedApplyResult.Failed)
            {
                _lastLedWrites[device.DeviceKey] = desiredLed;
                if (ledChanged)
                {
                    LedColorChanged?.Invoke(device.DeviceKey, red, green, blue);
                }
            }

            if (_lastLedResults.GetValueOrDefault(device.DeviceKey) != result)
            {
                _lastLedResults[device.DeviceKey] = result;
                if (result == SonyLedApplyResult.Failed)
                {
                    WriteAutoHideDiagnostic(
                        DiagnosticLogLevel.Warning,
                        $"No se pudo aplicar el color del LED. Controlador={item.Record.ControllerId}; " +
                        $"mando={DescribeDevice(device)}; detalle={service.LastFailureDetail ?? "sin detalle"}.");
                }
            }
        }
        catch (Exception exception) when (
            exception is IOException or
            UnauthorizedAccessException or
            System.ComponentModel.Win32Exception or
            InvalidOperationException)
        {
            WriteAutoHideDiagnostic(
                DiagnosticLogLevel.Warning,
                $"Error al aplicar el LED del mando. Controlador={item.Record.ControllerId}; " +
                $"mando={DescribeDevice(device)}; error={exception.Message}");
        }
    }

    public IReadOnlyDictionary<string, bool> GetAutoHiddenDeviceExitPolicies()
    {
        // Los mandos ocultados automáticamente por la salida virtual nunca
        // permanecen ocultos al cerrar GDM: se restauran siempre.
        return VirtualGamepads
            .Where(item =>
                item.ConnectedDevice is { DevicePath: not null } device &&
                _autoHiddenDeviceKeys.Contains(device.DeviceKey))
            .ToDictionary(
                item => item.ConnectedDevice!.DevicePath!,
                _ => false,
                StringComparer.OrdinalIgnoreCase);
    }

    private async Task<bool> RestoreAutoHiddenDeviceAsync(ConnectedGamepad device)
    {
        if (!_autoHiddenDeviceKeys.Contains(device.DeviceKey))
        {
            return true;
        }

        if (_showPhysicalDevice is null)
        {
            return false;
        }

        if (await _showPhysicalDevice(device))
        {
            _autoHiddenDeviceKeys.Remove(device.DeviceKey);
            _lastAutoHideRestoreAttemptMs.Remove(device.DeviceKey);
            _autoHiddenPresenceStates.Remove(device.DeviceKey);
            _hiddenInputUnavailableStates.Remove(device.DeviceKey);
            return true;
        }

        return false;
    }

    private async Task<bool> ConfirmHiddenInputUnavailableAsync(ConnectedGamepad device)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        DevicePresenceState state =
            _hiddenInputUnavailableStates.GetValueOrDefault(device.DeviceKey);
        if (state.LastCheckedAtUtc != default &&
            now - state.LastCheckedAtUtc < TimeSpan.FromMilliseconds(250))
        {
            return false;
        }

        int missingChecks = state.MissingChecks + 1;
        _hiddenInputUnavailableStates[device.DeviceKey] =
            new DevicePresenceState(now, missingChecks);
        WriteAutoHideDiagnostic(
            DiagnosticLogLevel.Warning,
            $"SDL devolvió entrada nula para mando oculto: comprobación {missingChecks}/15; " +
            $"mando={DescribeDevice(device)}; salidaVirtualActiva={_virtualGamepadService?.IsRunningFor(device.DeviceKey)}.");
        return missingChecks >= 15;
    }

    private async Task<bool> CheckPhysicalPresenceAsync(
        VirtualGamepadControllerViewModel item,
        ConnectedGamepad device)
    {
        if (_isPhysicalDevicePresent is null ||
            string.IsNullOrWhiteSpace(device.DevicePath) ||
            device.IsVirtualGamepad)
        {
            return false;
        }

        long now = Environment.TickCount64;
        if (_physicalPresenceCheckMs.TryGetValue(device.DeviceKey, out long lastCheck) &&
            now - lastCheck < PhysicalPresenceCheckIntervalMs)
        {
            return _phantomDeviceKeys.Contains(device.DeviceKey);
        }
        _physicalPresenceCheckMs[device.DeviceKey] = now;

        bool present;
        try
        {
            present = _isPhysicalDevicePresent(device);
        }
        catch
        {
            return false;
        }

        if (present)
        {
            _physicalPresenceMissingSinceMs.Remove(device.DeviceKey);
            _lastPhysicalRescanMs.Remove(device.DeviceKey);
            _phantomDeviceKeys.Remove(device.DeviceKey);
            return false;
        }

        if (!_physicalPresenceMissingSinceMs.TryGetValue(device.DeviceKey, out long missingSince))
        {
            _physicalPresenceMissingSinceMs[device.DeviceKey] = now;
            WriteAutoHideDiagnostic(
                DiagnosticLogLevel.Warning,
                $"Windows ya no ve el dispositivo físico aunque SDL lo sigue reportando; se forzará reenumeración. mando={DescribeDevice(device)}.");
            return false;
        }

        if (now - missingSince >= PhysicalPresenceDefinitiveMissingMs)
        {
            if (_phantomDeviceKeys.Add(device.DeviceKey))
            {
                WriteAutoHideDiagnostic(
                    DiagnosticLogLevel.Warning,
                    $"Windows sigue sin ver el dispositivo físico; se tratará como desconectado aunque SDL lo reporte. mando={DescribeDevice(device)}.");
                item.SetStatus(
                    "Windows ya no detecta el mando físico; se tratará como desconectado.");
            }

            return true;
        }

        if (now - missingSince < PhysicalPresenceMissingGraceMs ||
            (_lastPhysicalRescanMs.TryGetValue(device.DeviceKey, out long lastRescan) &&
             now - lastRescan < PhysicalPresenceRescanIntervalMs))
        {
            return false;
        }

        if (_inputService is not IGamepadDetectionService detection)
        {
            return false;
        }

        _lastPhysicalRescanMs[device.DeviceKey] = now;
        try
        {
            await detection.EnumerateConnectedAsync();
            WriteAutoHideDiagnostic(
                DiagnosticLogLevel.Warning,
                $"Se forzó la reenumeración SDL porque Windows no ve el dispositivo físico. mando={DescribeDevice(device)}.");
        }
        catch (Exception exception)
        {
            WriteAutoHideDiagnostic(
                DiagnosticLogLevel.Error,
                $"Falló la reenumeración forzada de dispositivos. mando={DescribeDevice(device)}.",
                exception);
        }

        return false;
    }

    private bool IsPhysicallyPresent(ConnectedGamepad device)
    {
        if (_isPhysicalDevicePresent is null ||
            string.IsNullOrWhiteSpace(device.DevicePath) ||
            device.IsVirtualGamepad)
        {
            return true;
        }

        try
        {
            return _isPhysicalDevicePresent(device);
        }
        catch
        {
            return true;
        }
    }

    private async Task<bool> CheckVirtualDevicePresenceAsync(
        VirtualGamepadControllerViewModel item,
        ConnectedGamepad device,
        GamepadInputSnapshot snapshot,
        ControllerProfile? profile,
        string? runningType,
        CancellationToken cancellationToken)
    {
        if (_virtualGamepadService is null ||
            !VirtualGamepadTypes.IsSupported(runningType))
        {
            _virtualDeviceMissingSinceMs.Remove(device.DeviceKey);
            return false;
        }

        if (HasVirtualDeviceForType(runningType!))
        {
            _virtualDeviceMissingSinceMs.Remove(device.DeviceKey);
            return false;
        }

        long now = Environment.TickCount64;
        if (!_virtualDeviceMissingSinceMs.TryGetValue(device.DeviceKey, out long missingSince))
        {
            _virtualDeviceMissingSinceMs[device.DeviceKey] = now;
            WriteAutoHideDiagnostic(
                DiagnosticLogLevel.Warning,
                $"El mando virtual {runningType} no aparece en el sistema; se reiniciará la salida si no vuelve. " +
                $"Controlador={item.Record.ControllerId}; mando={DescribeDevice(device)}.");
            return false;
        }

        if (now - missingSince < VirtualDeviceMissingGraceMs)
        {
            return false;
        }

        _virtualDeviceMissingSinceMs.Remove(device.DeviceKey);
        await RestartVanishedVirtualGamepadAsync(
            item, device, snapshot, profile, runningType!, cancellationToken);
        return true;
    }

    private bool HasVirtualDeviceForType(string type)
    {
        if (_allConnectedDevices.Length == 0 ||
            _virtualGamepadService is null)
        {
            return true;
        }

        IReadOnlyCollection<(ushort VendorId, ushort ProductId)> identities =
            _virtualGamepadService.GetRunningVirtualIdentities(type);
        if (identities.Count == 0)
        {
            return true;
        }

        int present = _allConnectedDevices.Count(connected =>
            connected.IsVirtualGamepad &&
            identities.Any(identity =>
                connected.VendorId == identity.VendorId &&
                connected.ProductId == identity.ProductId));
        int expected = VirtualGamepads.Count(entry =>
        {
            string? key = entry.ConnectedDevice?.DeviceKey;
            return key is not null &&
                _virtualGamepadService.IsRunningFor(key) &&
                string.Equals(
                    _virtualGamepadService.GetRunningVirtualGamepadType(key),
                    type,
                    StringComparison.Ordinal);
        });
        int sessionPresent = VirtualGamepads.Count(entry =>
        {
            string? key = entry.ConnectedDevice?.DeviceKey;
            return key is not null &&
                _virtualGamepadService.IsRunningFor(key) &&
                string.Equals(
                    _virtualGamepadService.GetRunningVirtualGamepadType(key),
                    type,
                    StringComparison.Ordinal) &&
                _virtualGamepadService.IsVirtualDeviceConnected(key);
        });
        return Math.Max(present, sessionPresent) >= Math.Max(1, expected);
    }

    private async Task RestartVanishedVirtualGamepadAsync(
        VirtualGamepadControllerViewModel item,
        ConnectedGamepad device,
        GamepadInputSnapshot snapshot,
        ControllerProfile? profile,
        string virtualType,
        CancellationToken cancellationToken)
    {
        IVirtualGamepadService? service = _virtualGamepadService;
        if (service is null)
        {
            return;
        }

        WriteAutoHideDiagnostic(
            DiagnosticLogLevel.Warning,
            $"Reinicio de salida virtual por desaparición del dispositivo. " +
            $"Controlador={item.Record.ControllerId}; tipo={virtualType}; mando={DescribeDevice(device)}.");
        item.SetStarting(true);
        try
        {
            await service.StopAsync(device.DeviceKey, cancellationToken);
            _comboEvaluator.Reset(device.DeviceKey);
            InputInjection.ReleaseDevice(device.DeviceKey);
            await service.StartAsync(
                device,
                snapshot,
                profile?.WithMappingsFor(virtualType),
                virtualType,
                cancellationToken);
            item.SetStatus(
                $"Se reinició el mando virtual {VirtualGamepadTypes.DisplayName(virtualType)} porque desapareció del sistema.");
            item.Update(
                item.Record,
                device,
                profile?.DisplayName ?? "Perfil por mando",
                isRunning: true,
                virtualType);
            NotifyVirtualOutputStateChanged();
            _ = ApplyLedStateAsync(item);
        }
        catch (Exception exception) when (
            exception is DllNotFoundException or
            BadImageFormatException or
            EntryPointNotFoundException or
            InvalidOperationException or
            IOException or
            System.ComponentModel.Win32Exception or
            UnauthorizedAccessException)
        {
            item.SetStatus($"No se pudo reiniciar el mando virtual: {exception.Message}");
            _reportError?.Invoke(item.StatusMessage, exception);
        }
        finally
        {
            item.SetStarting(false);
        }
    }

    private async Task UpdateBatteryAlertAsync(
        VirtualGamepadControllerViewModel item,
        ConnectedGamepad device,
        CancellationToken cancellationToken)
    {
        ControllerSettings settings = EffectiveSettings(item.Record);
        GamepadBatteryLevel level = device.BatteryLevel;
        _lastBatteryLevels[device.DeviceKey] = level;
        item.SetBatteryInfo(device.BatteryInfoText);

        if (!settings.BatteryAlertEnabled || _inputService is null)
        {
            EvaluateBatteryAlert(item, device, level);
            return;
        }

        long now = Environment.TickCount64;
        if (_lastBatteryReadMs.TryGetValue(device.DeviceKey, out long lastRead) &&
            now - lastRead < BatteryReadIntervalMs)
        {
            EvaluateBatteryAlert(item, device, level);
            return;
        }

        _lastBatteryReadMs[device.DeviceKey] = now;
        try
        {
            GamepadInputSnapshot? snapshot = await _inputService.ReadInputAsync(
                device.DeviceKey,
                cancellationToken);
            if (snapshot is not null)
            {
                level = snapshot.BatteryLevel;
                _lastBatteryLevels[device.DeviceKey] = level;
            }
        }
        catch (Exception exception) when (
            exception is InvalidOperationException or
            IOException or
            UnauthorizedAccessException or
            System.ComponentModel.Win32Exception)
        {
        }

        EvaluateBatteryAlert(item, device, level);
    }

    private void EvaluateBatteryAlert(
        VirtualGamepadControllerViewModel item,
        ConnectedGamepad device,
        GamepadBatteryLevel level)
    {
        ControllerSettings settings = EffectiveSettings(item.Record);
        _lastBatteryLevels[device.DeviceKey] = level;
        item.SetBatteryInfo((device with { BatteryLevel = level }).BatteryInfoText);
        int threshold = BatteryAlertLevels.Normalize(settings.BatteryAlertLevel);
        // Mientras el nivel se está analizando (0 % espurio o sin datos) no
        // se alerta, y un mando cargando/con cable nunca dispara avisos de
        // batería baja.
        bool active = settings.BatteryAlertEnabled &&
            !device.BatteryPending &&
            !IsChargingOrWired(device) &&
            level >= GamepadBatteryLevel.Empty &&
            (int)level <= threshold;
        string key = device.DeviceKey;
        bool wasActive = _batteryAlertActive.TryGetValue(key, out bool previous) && previous;
        if (active == wasActive)
        {
            if (active)
            {
                if (!_batteryAlertNotified.Contains(key) && TryBatteryAlertReady(key))
                {
                    FireBatteryAlertOnce(item, device, level);
                }
                else if (_batteryAlertNotified.Contains(key))
                {
                    NotifyBatteryAlertRepeat(item, device, level);
                }
            }

            return;
        }

        _batteryAlertActive[key] = active;
        if (active)
        {
            _batteryAlertSinceMs[key] = Environment.TickCount64;
            _batteryAlertNotified.Remove(key);
            WriteAutoHideDiagnostic(
                DiagnosticLogLevel.Information,
                $"Alerta de batería activada ({ConnectedGamepad.BatteryLevelDisplayName(level)}). " +
                $"Controlador={item.Record.ControllerId}; mando={DescribeDevice(device)}.");
            if (TryBatteryAlertReady(key))
            {
                FireBatteryAlertOnce(item, device, level);
            }
        }
        else
        {
            _batteryAlertSinceMs.Remove(key);
            _batteryAlertNotified.Remove(key);
            WriteAutoHideDiagnostic(
                DiagnosticLogLevel.Information,
                $"Alerta de batería desactivada ({ConnectedGamepad.BatteryLevelDisplayName(level)}). " +
                $"Controlador={item.Record.ControllerId}; mando={DescribeDevice(device)}.");
        }

        _ = ApplyLedStateAsync(item);
        EnsureBatteryEffectTimer();
            EnsureLedGuardTimer();
    }

    // La alerta solo se dispara cuando el nivel bajo persiste durante
    // BatteryAlertGraceMs; lecturas transitorias tras conectar se ignoran.
    private bool TryBatteryAlertReady(string key)
    {
        if (!_batteryAlertSinceMs.TryGetValue(key, out long since) ||
            Environment.TickCount64 - since < BatteryAlertGraceMs)
        {
            return false;
        }

        return _batteryAlertNotified.Add(key);
    }

    private void FireBatteryAlertOnce(
        VirtualGamepadControllerViewModel item,
        ConnectedGamepad device,
        GamepadBatteryLevel level)
    {
        _batteryAlertNotifyMs[device.DeviceKey] = Environment.TickCount64;
        ApplyBatteryNotification(item, device, level);
    }

    private void NotifyBatteryAlertRepeat(
        VirtualGamepadControllerViewModel item,
        ConnectedGamepad device,
        GamepadBatteryLevel level)
    {
        if (!(_batteryNotifyRepeatEnabled?.Invoke() ?? true))
        {
            return;
        }

        long now = Environment.TickCount64;
        if (_batteryAlertNotifyMs.TryGetValue(device.DeviceKey, out long last) &&
            now - last < BatteryNotifyRepeatMs)
        {
            return;
        }

        _batteryAlertNotifyMs[device.DeviceKey] = now;
        ApplyBatteryNotification(item, device, level);
    }

    private void ApplyBatteryNotification(
        VirtualGamepadControllerViewModel item,
        ConnectedGamepad device,
        GamepadBatteryLevel level)
    {
        ControllerSettings settings = EffectiveSettings(item.Record);
        if (settings.BatteryNotifyEnabled)
        {
            item.SetStatus(
                $"Batería {ConnectedGamepad.BatteryLevelDisplayName(level).ToLowerInvariant()}: conecta el cargador.");
            _notifyEvent?.Invoke(
                NotificationEvents.LowBattery,
                $"Baja batería · {device.Name}",
                [device.BatteryInfoText, "Conecta el cargador para evitar que se apague."]);
        }

        if (settings.BatterySoundEnabled)
        {
            try
            {
                System.Media.SystemSounds.Exclamation.Play();
            }
            catch
            {
            }
        }
    }

    private GamepadBatteryLevel? GetActiveBatteryAlertLevel(string deviceKey) =>
        _batteryAlertActive.TryGetValue(deviceKey, out bool active) && active
            ? _lastBatteryLevels.GetValueOrDefault(deviceKey, GamepadBatteryLevel.Unknown)
            : null;

    private void EnsureBatteryEffectTimer()
    {
        int intervalMs = int.MaxValue;
        foreach (VirtualGamepadControllerViewModel item in VirtualGamepads)
        {
            ConnectedGamepad? device = item.ConnectedDevice;
            if (device is null ||
                !SonyControllerLedSupport.TryGetKind(device.VendorId, device.ProductId, out _))
            {
                continue;
            }

            ControllerSettings settings = EffectiveSettings(item.Record);
            bool needed =
                (_batteryAlertActive.GetValueOrDefault(device.DeviceKey) &&
                    settings.BatteryAlertEnabled &&
                    settings.BatteryAlertEffectEnabled) ||
                (IsChargingOrWired(device) &&
                    ChargingLedEffects.Normalize(settings.ChargingLedEffect) != ChargingLedEffects.None);
            if (needed)
            {
                intervalMs = Math.Min(intervalMs, LedUpdateIntervals.Normalize(settings.LedUpdateIntervalMs));
            }
        }

        bool neededTimer = intervalMs != int.MaxValue;
        if (neededTimer && _batteryEffectTimer is null)
        {
            _batteryEffectTimer = new System.Windows.Threading.DispatcherTimer();
            _batteryEffectTimer.Tick += (_, _) =>
            {
                foreach (VirtualGamepadControllerViewModel item in VirtualGamepads.ToArray())
                {
                    ConnectedGamepad? device = item.ConnectedDevice;
                    if (device is null)
                    {
                        continue;
                    }

                    ControllerSettings settings = EffectiveSettings(item.Record);
                    bool alertFx = _batteryAlertActive.GetValueOrDefault(device.DeviceKey) &&
                        settings.BatteryAlertEnabled &&
                        settings.BatteryAlertEffectEnabled;
                    bool chargingFx = IsChargingOrWired(device) &&
                        ChargingLedEffects.Normalize(settings.ChargingLedEffect) != ChargingLedEffects.None;
                    if (alertFx || chargingFx)
                    {
                        _ = ApplyLedStateAsync(item);
                    }
                }
            };
        }

        if (neededTimer)
        {
            // El intervalo efectivo es el menor configurado entre los
            // dispositivos con efecto activo; se actualiza en caliente.
            _batteryEffectTimer!.Interval = TimeSpan.FromMilliseconds(intervalMs);
            if (!_batteryEffectTimer.IsEnabled)
            {
                _batteryEffectTimer.Start();
            }
        }
        else if (_batteryEffectTimer is not null)
        {
            _batteryEffectTimer.Stop();
            _batteryEffectTimer = null;
        }
    }

    private void EnsureLedGuardTimer()
    {
        bool needed = VirtualGamepads.Any(item =>
        {
            ConnectedGamepad? device = item.ConnectedDevice;
            return item.IsRunning &&
                EffectiveSettings(item.Record).IgnoreExternalColorSignals &&
                device is not null &&
                SonyControllerLedSupport.TryGetKind(device.VendorId, device.ProductId, out _);
        });

        if (needed && _ledGuardTimer is null)
        {
            _ledGuardTimer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromSeconds(2)
            };
            _ledGuardTimer.Tick += (_, _) =>
            {
                foreach (VirtualGamepadControllerViewModel item in VirtualGamepads.ToArray())
                {
                    if (item.IsRunning && EffectiveSettings(item.Record).IgnoreExternalColorSignals)
                    {
                        _ = ApplyLedStateAsync(item);
                    }
                }
            };
            _ledGuardTimer.Start();
        }
        else if (!needed && _ledGuardTimer is not null)
        {
            _ledGuardTimer.Stop();
            _ledGuardTimer = null;
        }
    }
    private static byte ScaleLedChannel(byte value, double scale)
    {
        if (value == 0)
        {
            return 0;
        }

        return (byte)Math.Max(1, Math.Round(value * scale));
    }

    private bool IsChargingOrWired(ConnectedGamepad device)
    {
        if (device.BatteryCharging)
        {
            return true;
        }

        GamepadBatteryLevel level =
            _lastBatteryLevels.TryGetValue(device.DeviceKey, out GamepadBatteryLevel last)
                ? last
                : device.BatteryLevel;
        return level is GamepadBatteryLevel.Charging or GamepadBatteryLevel.Wired;
    }

    private static double BatteryEffectBrightnessScale(string effect)
    {
        long now = Environment.TickCount64;
        if (effect == BatteryAlertEffects.Fade)
        {
            return 0.5 - 0.5 * Math.Cos(2.0 * Math.PI * (now % 2000) / 2000.0);
        }

        return (now % 1000) < 500 ? 1.0 : 0.0;
    }

    private static double ChargingEffectBrightnessScale(string effect)
    {
        long now = Environment.TickCount64;
        if (effect == ChargingLedEffects.Fade)
        {
            const long cycleMs = 5000;
            const long holdMs = 3000;
            long phase = now % cycleMs;
            if (phase < holdMs)
            {
                return 1.0;
            }

            double u = (phase - holdMs) / 2000.0;
            return 0.5 + 0.5 * Math.Cos(2.0 * Math.PI * u);
        }

        return (now % 1000) < 500 ? 1.0 : 0.0;
    }

    public async Task ResetSettingOverridesAsync(
        VirtualGamepadControllerViewModel item,
        string? key)
    {
        DeviceSettingOverrides current = item.Record.SettingOverrides;
        DeviceSettingOverrides? updated = key switch
        {
            "vibration" => current with { VibrationEnabled = null },
            "autoStart" => current with { AutoStartVirtualGamepad = null },
            "autoHide" => current with { AutoHidePhysicalGamepad = null },
            "led" => current with { Led = null },
            "powerOff" => current with { PowerOffIdleSeconds = null },
            "inputPoll" => current with { InputPollIntervalMs = null },
            "motion" => current with { MotionEnabled = null },
            "motionInterval" => current with { MotionPollIntervalMs = null },
            "battery" => current with
            {
                BatteryAlertEnabled = null,
                BatteryAlertLevel = null,
                BatteryAlertColorEnabled = null,
                BatteryAlertColor = null,
                BatteryAlertEffectEnabled = null,
                BatteryAlertEffect = null,
                BatteryNotifyEnabled = null,
                BatterySoundEnabled = null
            },
            "ignoreExternal" => current with { IgnoreExternalColorSignals = null },
            "ledInterval" => current with { LedUpdateIntervalMs = null },
            "profileVibration" => current with { ProfileLoadVibrationEnabled = null },
            "virtualType" => current with { VirtualGamepadType = null },
            "restartDevice" => current with { RestartPhysicalDeviceOnVirtualStart = null },
            _ => null
        };
        if (updated is null)
        {
            return;
        }

        ControllerRecord record = item.Record with
        {
            SettingOverrides = updated,
            UpdatedAtUtc = DateTimeOffset.UtcNow
        };
        if (await SaveRecordAsync(item, record))
        {
            if (key is "ledInterval" or "chargingEffect" ||
                (key?.StartsWith("battery", StringComparison.Ordinal) ?? false))
            {
                _ = ApplyLedStateAsync(item);
                EnsureBatteryEffectTimer();
                EnsureLedGuardTimer();
            }
            item.SetStatus("El ajuste volvió al valor del preset global.");
        }
    }

    public async Task SaveBoolOverrideAsync(
        VirtualGamepadControllerViewModel item,
        string key,
        bool? value)
    {
        if (_controllerRepository is null)
        {
            item.SetStatus("No se puede guardar el ajuste.");
            return;
        }

        DeviceSettingOverrides current = item.Record.SettingOverrides;
        DeviceSettingOverrides updated = key switch
        {
            "vibration" => current with { VibrationEnabled = value },
            "autoStart" => current with { AutoStartVirtualGamepad = value },
            "autoHide" => current with { AutoHidePhysicalGamepad = value },
            "motion" => current with { MotionEnabled = value },
            "batteryAlert" => current with { BatteryAlertEnabled = value },
            "batteryNotify" => current with { BatteryNotifyEnabled = value },
            "batterySound" => current with { BatterySoundEnabled = value },
            "batteryColor" => current with { BatteryAlertColorEnabled = value },
            "batteryEffect" => current with { BatteryAlertEffectEnabled = value },
            "ignoreExternal" => current with { IgnoreExternalColorSignals = value },
            "restartDevice" => current with { RestartPhysicalDeviceOnVirtualStart = value },
            "profileVibration" => current with { ProfileLoadVibrationEnabled = value },
            _ => current
        };
        if (updated == current)
        {
            return;
        }

        try
        {
            ControllerRecord record = item.Record with
            {
                SettingOverrides = updated,
                UpdatedAtUtc = DateTimeOffset.UtcNow
            };
            if (await SaveRecordAsync(item, record) &&
                (key.StartsWith("battery", StringComparison.Ordinal) ||
                 key == "chargingEffect" ||
                 key == "ledInterval" ||
                 key == "ignoreExternal"))
            {
                _ = ApplyLedStateAsync(item);
                EnsureBatteryEffectTimer();
                EnsureLedGuardTimer();
            }
        }
        catch (Exception exception) when (
            exception is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            item.SetStatus($"No se pudo guardar el ajuste: {exception.Message}");
            _reportError?.Invoke(item.StatusMessage, exception);
        }
    }

    public async Task SaveOverrideValueAsync(
        VirtualGamepadControllerViewModel item,
        string key,
        object? value)
    {
        if (_controllerRepository is null)
        {
            item.SetStatus("No se puede guardar el ajuste.");
            return;
        }

        DeviceSettingOverrides current = item.Record.SettingOverrides;
        DeviceSettingOverrides updated = key switch
        {
            "powerOff" => current with { PowerOffIdleSeconds = value as int? },
            "virtualType" => current with
            {
                VirtualGamepadType = value is string type &&
                    (VirtualGamepadTypes.IsSupported(type) || VirtualGamepadTypes.IsAuto(type))
                    ? type
                    : null
            },
            "inputPoll" => current with { InputPollIntervalMs = value as int? },
            "motionInterval" => current with { MotionPollIntervalMs = value as int? },
            "batteryLevel" => current with { BatteryAlertLevel = value as int? },
            "batteryColorHex" => current with
            {
                BatteryAlertColor = value is string hex
                    ? ControllerLedColor.NormalizeHex(hex)
                    : null
            },
            "batteryEffectValue" => current with { BatteryAlertEffect = value as string },
            "chargingEffect" => current with
            {
                ChargingLedEffect = value is string effect
                    ? ChargingLedEffects.Normalize(effect)
                    : null
            },
            "ledInterval" => current with { LedUpdateIntervalMs = value as int? },
            _ => current
        };
        if (updated == current)
        {
            return;
        }

        try
        {
            ControllerRecord record = item.Record with
            {
                SettingOverrides = updated,
                UpdatedAtUtc = DateTimeOffset.UtcNow
            };
            if (await SaveRecordAsync(item, record) &&
                (key.StartsWith("battery", StringComparison.Ordinal) ||
                 key == "chargingEffect" ||
                 key == "ledInterval"))
            {
                _ = ApplyLedStateAsync(item);
                EnsureBatteryEffectTimer();
                EnsureLedGuardTimer();
            }
        }
        catch (Exception exception) when (
            exception is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            item.SetStatus($"No se pudo guardar el ajuste: {exception.Message}");
            _reportError?.Invoke(item.StatusMessage, exception);
        }
    }

    /// <summary>
    /// Guarda las reglas «programa → perfil» propias de un mando. Se evalúan
    /// en el sondeo de salidas: mientras el exe esté en primer plano el mando
    /// usa ese perfil de forma temporal (con reversión automática).
    /// </summary>
    public async Task SaveGameProfileRulesAsync(
        VirtualGamepadControllerViewModel item,
        IReadOnlyList<GameProfileRule> rules)
    {
        try
        {
            ControllerRecord updated = item.Record with
            {
                GameProfiles = GameProfileRules.Normalize(rules),
                UpdatedAtUtc = DateTimeOffset.UtcNow
            };
            if (await SaveRecordAsync(item, updated))
            {
                item.SetStatus("Reglas por juego guardadas.");
            }
        }
        catch (Exception exception) when (
            exception is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            item.SetStatus($"No se pudieron guardar las reglas por juego: {exception.Message}");
            _reportError?.Invoke(item.StatusMessage, exception);
        }
    }

    private async Task SaveBatteryAlertSettingsAsync(
        VirtualGamepadControllerViewModel item,
        ControllerSettings settings)
    {
        if (_controllerRepository is null)
        {
            item.SetStatus("No se pueden guardar las opciones de batería.");
            return;
        }

        try
        {
            DeviceSettingOverrides current = item.Record.SettingOverrides;
            ControllerRecord updated = item.Record with
            {
                SettingOverrides = current with
                {
                    BatteryAlertEnabled = current.BatteryAlertEnabled.HasValue ? settings.BatteryAlertEnabled : null,
                    BatteryAlertLevel = current.BatteryAlertLevel.HasValue ? BatteryAlertLevels.Normalize(settings.BatteryAlertLevel) : null,
                    BatteryAlertColorEnabled = current.BatteryAlertColorEnabled.HasValue ? settings.BatteryAlertColorEnabled : null,
                    BatteryAlertColor = current.BatteryAlertColor is not null ? ControllerLedColor.NormalizeHex(settings.BatteryAlertColor) ?? "FF453A" : null,
                    BatteryAlertEffectEnabled = current.BatteryAlertEffectEnabled.HasValue ? settings.BatteryAlertEffectEnabled : null,
                    BatteryAlertEffect = current.BatteryAlertEffect is not null ? BatteryAlertEffects.Normalize(settings.BatteryAlertEffect) : null,
                    BatteryNotifyEnabled = current.BatteryNotifyEnabled.HasValue ? settings.BatteryNotifyEnabled : null,
                    BatterySoundEnabled = current.BatterySoundEnabled.HasValue ? settings.BatterySoundEnabled : null,
                    IgnoreExternalColorSignals = current.IgnoreExternalColorSignals.HasValue ? settings.IgnoreExternalColorSignals : null
                },
                UpdatedAtUtc = DateTimeOffset.UtcNow
            };
            await SaveRecordAsync(item, updated);
            _ = ApplyLedStateAsync(item);
            EnsureBatteryEffectTimer();
            EnsureLedGuardTimer();
        }
        catch (Exception exception) when (
            exception is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            item.SetStatus($"No se pudieron guardar las opciones de batería: {exception.Message}");
            _reportError?.Invoke(item.StatusMessage, exception);
        }
    }
    private async Task TryAutoHidePhysicalDeviceAsync(
        VirtualGamepadControllerViewModel item,
        ConnectedGamepad device)
    {
        if (!EffectiveSettings(item.Record).AutoHidePhysicalGamepad ||
            string.IsNullOrWhiteSpace(device.DevicePath))
        {
            return;
        }

        if (_autoHideSuppressedControllers.Contains(item.Record.ControllerId))
        {
            WriteAutoHideDiagnostic(
                DiagnosticLogLevel.Information,
                $"Ocultamiento automático omitido: pausado esta sesión porque SDL no pudo leer el mando oculto. " +
                $"Controlador={item.Record.ControllerId}; mando={DescribeDevice(device)}.");
            return;
        }

        if (IsDeviceHiddenByGdm(device))
        {
            _autoHiddenDeviceKeys.Add(device.DeviceKey);
            WriteAutoHideDiagnostic(
                DiagnosticLogLevel.Information,
                $"El mando ya estaba oculto por GDM; se adopta para restaurarlo al apagar la salida. " +
                $"Controlador={item.Record.ControllerId}; mando={DescribeDevice(device)}.");
            return;
        }

        if (_hidePhysicalDevice is null)
        {
            return;
        }

        try
        {
            if (await _hidePhysicalDevice(device))
            {
                _autoHiddenDeviceKeys.Add(device.DeviceKey);
                WriteAutoHideDiagnostic(
                    DiagnosticLogLevel.Information,
                    $"Mando físico oculto automáticamente al iniciar la salida. " +
                    $"Controlador={item.Record.ControllerId}; mando={DescribeDevice(device)}.");
            }
        }
        catch (Exception exception) when (
            exception is InvalidOperationException or
            System.ComponentModel.Win32Exception or
            InvalidDataException or
            IOException or
            UnauthorizedAccessException)
        {
            WriteAutoHideDiagnostic(
                DiagnosticLogLevel.Error,
                $"No se pudo ocultar automáticamente el mando físico. " +
                $"Controlador={item.Record.ControllerId}; mando={DescribeDevice(device)}.",
                exception);
        }
    }
    private async Task<bool> ConfirmPhysicalDisconnectAsync(ConnectedGamepad device)
    {
        if (_isPhysicalDevicePresent is null)
        {
            return false;
        }

        DateTimeOffset now = DateTimeOffset.UtcNow;
        DevicePresenceState state = _autoHiddenPresenceStates.GetValueOrDefault(device.DeviceKey);
        if (state.LastCheckedAtUtc != default &&
            now - state.LastCheckedAtUtc < TimeSpan.FromMilliseconds(250))
        {
            return false;
        }

        bool isPresent;
        try
        {
            isPresent = _isPhysicalDevicePresent(device);
        }
        catch (Exception exception) when (
            exception is InvalidOperationException or
            System.ComponentModel.Win32Exception)
        {
            _reportError?.Invoke(
                $"No se pudo comprobar si «{device.Name}» sigue conectado físicamente.",
                exception);
            WriteAutoHideDiagnostic(
                DiagnosticLogLevel.Error,
                $"Falló la comprobación de presencia física. mando={DescribeDevice(device)}.",
                exception);
            _autoHiddenPresenceStates[device.DeviceKey] = new DevicePresenceState(now, 0);
            return false;
        }

        if (isPresent)
        {
            if (state.LastCheckedAtUtc == default || state.MissingChecks > 0)
            {
                WriteAutoHideDiagnostic(
                    DiagnosticLogLevel.Information,
                    $"Windows confirma que el dispositivo HID sigue presente aunque SDL no entregue entrada. " +
                    $"mando={DescribeDevice(device)}.");
            }

            _autoHiddenPresenceStates[device.DeviceKey] = new DevicePresenceState(now, 0);
            return false;
        }

        int missingChecks = state.MissingChecks + 1;
        _autoHiddenPresenceStates[device.DeviceKey] = new DevicePresenceState(now, missingChecks);
        WriteAutoHideDiagnostic(
            DiagnosticLogLevel.Warning,
            $"Windows no encuentra el dispositivo HID oculto: comprobación {missingChecks}/3; " +
            $"mando={DescribeDevice(device)}.");
        return missingChecks >= 3;
    }

    /// <summary>
    /// Notifica el encendido de la salida virtual: mando físico, tipo de
    /// mando virtual, perfil y, si el perfil tiene un combo «Apagar el mando
    /// físico», la primera combinación encontrada.
    /// </summary>
    private void NotifyVirtualGamepadStarted(
        ConnectedGamepad device,
        string virtualGamepadType,
        ControllerProfile? profile)
    {
        var lines = new List<string>
        {
            $"Mando físico: {device.Name}",
            $"Tipo virtual: {VirtualGamepadTypes.DisplayName(virtualGamepadType)}",
            $"Perfil: {profile?.DisplayName ?? "Perfil por mando"}"
        };

        ControllerCombo? powerOffCombo = profile?.Combos?.FirstOrDefault(
            combo => combo.ActionType == ComboActionTypes.PowerOff);
        if (powerOffCombo is not null)
        {
            lines.Add($"Apagar el mando: {FormatComboButtons(powerOffCombo)}");
        }

        _notifyEvent?.Invoke(NotificationEvents.VirtualOn, "Mando virtual encendido", [.. lines]);
    }

    /// <summary>
    /// Notifica el apagado manual/por combo de la salida virtual e indica el
    /// combo para reactivarla si el perfil tiene uno de alternar salida.
    /// </summary>
    private void NotifyVirtualGamepadStopped(
        VirtualGamepadControllerViewModel item,
        ConnectedGamepad device)
    {
        var lines = new List<string> { $"Mando físico: {device.Name}" };

        ControllerCombo? toggleCombo = FindAssignedProfile(item.Record)?.Combos
            ?.FirstOrDefault(combo => combo.ActionType == ComboActionTypes.StopOutput);
        if (toggleCombo is not null)
        {
            lines.Add($"Para encenderlo: {FormatComboButtons(toggleCombo)}");
        }

        _notifyEvent?.Invoke(NotificationEvents.VirtualOff, "Mando virtual apagado", [.. lines]);
    }

    private static string FormatComboButtons(ControllerCombo combo)
    {
        string names = string.Join(
            " + ",
            combo.Buttons.Select(id => GamepadControlCatalog.AllButtonSources
                .FirstOrDefault(option => option.Id == id)?.DisplayName ?? id));
        if (combo.RequiresHold && combo.HoldMilliseconds > 0)
        {
            names += $" durante {combo.HoldMilliseconds / 1000d:0.#} s";
        }

        return names;
    }

    private void WriteAutoHideDiagnostic(
        DiagnosticLogLevel level,
        string message,
        Exception? exception = null) =>
        _writeDiagnostic?.Invoke(level, message, exception);

    private static string DescribeDevice(ConnectedGamepad device) =>
        $"nombre=\"{device.Name}\"; claveSDL={device.DeviceKey}; VID={device.VendorId?.ToString("X4") ?? "(n/d)"}; " +
        $"PID={device.ProductId?.ToString("X4") ?? "(n/d)"}; serial=\"{device.SerialNumber ?? "(n/d)"}\"; " +
        $"ruta=\"{device.DevicePath ?? "(n/d)"}\"; GUID={device.SdlGuid ?? "(n/d)"}";

    private readonly record struct DevicePresenceState(
        DateTimeOffset LastCheckedAtUtc,
        int MissingChecks);

    private ControllerProfile? FindAssignedProfile(ControllerRecord record) =>
        record.ProfileId is Guid profileId
            ? Profiles.FirstOrDefault(profile => profile.ProfileId == profileId)
            : record.DeviceProfile;

    private ControllerProfile? FindProfileById(Guid profileId) =>
        Profiles.FirstOrDefault(profile => profile.ProfileId == profileId);

    /// <summary>
    /// Perfil efectivo en runtime: un combo «cambiar a perfil» tiene prioridad
    /// sobre la regla de juego, que a su vez tiene prioridad sobre el perfil
    /// asignado. Los overrides son temporales (sesión) y nunca se guardan.
    /// </summary>
    private ControllerProfile? EffectiveProfileFor(
        VirtualGamepadControllerViewModel item,
        string? deviceKey)
    {
        if (deviceKey is not null)
        {
            if (_comboProfileOverrides.TryGetValue(deviceKey, out Guid comboId) &&
                FindProfileById(comboId) is { } comboProfile)
            {
                return comboProfile;
            }

            if (_gameProfileOverrides.TryGetValue(deviceKey, out Guid gameId) &&
                FindProfileById(gameId) is { } gameProfile)
            {
                return gameProfile;
            }
        }

        return FindAssignedProfile(item.Record);
    }

    /// <summary>
    /// Recalcula qué perfil activa cada mando según el ejecutable en primer
    /// plano. Las reglas propias del mando (record.GameProfiles) tienen
    /// prioridad sobre las reglas del ajuste global, que aplican a todos.
    /// Se llama una vez por ciclo de sondeo; el exe se relee como máximo cada
    /// segundo.
    /// </summary>
    private void UpdateGameProfileOverrides()
    {
        long now = Environment.TickCount64;
        if (now - _lastForegroundExeReadMs >= ForegroundExePollIntervalMs)
        {
            _lastForegroundExeReadMs = now;
            ForegroundProcessInfo? foreground =
                ForegroundProcessService.TryGetForegroundProcess();
            _foregroundExeName = foreground?.ExeName;
            _foregroundExeDetail = foreground is null
                ? "(ninguno)"
                : $"pid={foreground.ProcessId} exe=\"{foreground.ExeName ?? "(n/d)"}\" " +
                  $"ruta=\"{foreground.ImagePath ?? "(n/d)"}\"";
        }

        string? exeName = _foregroundExeName;
        // Regla global: las reglas «programa → perfil» del ajuste global se
        // aplican a todos los mandos que no tengan regla propia para ese exe.
        List<GameProfileRule> globalRules = Profiles
            .Where(ControllerProfile.IsGlobalPreset)
            .SelectMany(profile => profile.GameProfiles)
            .ToList();
        Guid? globalMatch = exeName is null
            ? null
            : globalRules
                .Where(rule => GameProfileRules.MatchesExe(rule.ExeName, exeName))
                .Select(rule => (Guid?)rule.ProfileId)
                .FirstOrDefault(id => id is Guid g && FindProfileById(g) is not null);

        foreach (VirtualGamepadControllerViewModel item in VirtualGamepads)
        {
            ConnectedGamepad? device = item.ConnectedDevice;
            if (device is null)
            {
                continue;
            }

            Guid? desired = null;
            if (exeName is not null)
            {
                Guid? perDevice = item.Record.GameProfiles
                    .Where(rule => GameProfileRules.MatchesExe(rule.ExeName, exeName))
                    .Select(rule => (Guid?)rule.ProfileId)
                    .FirstOrDefault(id => id is Guid g && FindProfileById(g) is not null);
                desired = perDevice ?? globalMatch;
            }

            Guid? previous = _gameProfileOverrides.TryGetValue(
                device.DeviceKey, out Guid previousId) ? previousId : null;
            if (desired is Guid desiredId)
            {
                _gameProfileOverrides[device.DeviceKey] = desiredId;
            }
            else
            {
                _gameProfileOverrides.Remove(device.DeviceKey);
            }

            if (previous != desired)
            {
                WriteAutoHideDiagnostic(
                    DiagnosticLogLevel.Information,
                    $"Perfil por juego {(desired is null ? "desactivado" : "activado")}. " +
                    $"exe=\"{exeName ?? "(ninguno)"}\"; " +
                    $"perfil=\"{(desired is Guid gid ? FindProfileById(gid)?.DisplayName ?? gid.ToString("D") : "(asignado)")}\"; " +
                    $"mando={DescribeDevice(device)}.");
                item.Update(
                    item.Record,
                    device,
                    EffectiveProfileFor(item, device.DeviceKey)?.DisplayName ??
                        "Perfil por mando",
                    item.IsRunning,
                    ResolveEffectiveVirtualGamepadType(item, device.DeviceKey));
                PulseAutoProfileVibration(item, device);
            }

            SyncVirtualGamepadTypeWithEffectiveProfile(item, device);
        }
    }

    /// <summary>
    /// Pulso de vibración de confirmación cuando un perfil se activa (o se
    /// revierte) por una regla automática de juego. Usa el mismo ajuste
    /// «pulso al cargar» que el arranque de la salida virtual.
    /// </summary>
    private void PulseAutoProfileVibration(
        VirtualGamepadControllerViewModel item,
        ConnectedGamepad device)
    {
        if (_inputService is null ||
            !EffectiveSettings(item.Record).ProfileLoadVibrationEnabled)
        {
            return;
        }

        _ = _inputService.RumbleAsync(device.DeviceKey, 50000, 50000, 250);
    }

    /// <summary>
    /// Si el perfil efectivo (regla de juego o combo) resuelve un tipo de
    /// mando virtual distinto del que está corriendo, reinicia la salida con
    /// el nuevo tipo y los mappings del perfil efectivo. Se llama en cada
    /// ciclo de sondeo; sale rápido cuando los tipos coinciden. Los fallos se
    /// reintentan como máximo cada <see cref="TypeSyncRetryIntervalMs"/>.
    /// </summary>
    private void SyncVirtualGamepadTypeWithEffectiveProfile(
        VirtualGamepadControllerViewModel item,
        ConnectedGamepad device)
    {
        IVirtualGamepadService? service = _virtualGamepadService;
        if (service is null ||
            _inputService is null ||
            !service.IsRunningFor(device.DeviceKey) ||
            item.IsStarting ||
            _comboVirtualTypeOverrides.ContainsKey(device.DeviceKey))
        {
            return;
        }

        string desiredType = ResolveEffectiveVirtualGamepadType(item, device.DeviceKey);
        string? currentType = service.GetRunningVirtualGamepadType(device.DeviceKey);
        if (currentType is null ||
            string.Equals(currentType, desiredType, StringComparison.Ordinal))
        {
            _typeSyncAttempts.Remove(device.DeviceKey);
            return;
        }

        long now = Environment.TickCount64;
        if (_typeSyncRestartMs.TryGetValue(device.DeviceKey, out long lastRestart) &&
            now - lastRestart < TypeSyncMinRestartIntervalMs)
        {
            return;
        }
        if (_typeSyncAttempts.TryGetValue(
                device.DeviceKey, out (string Type, long AttemptMs) attempt) &&
            attempt.Type == desiredType &&
            now - attempt.AttemptMs < TypeSyncRetryIntervalMs)
        {
            return;
        }
        _typeSyncAttempts[device.DeviceKey] = (desiredType, now);
        _typeSyncRestartMs[device.DeviceKey] = now;

        _ = RestartVirtualGamepadWithEffectiveProfileAsync(
            item, device, desiredType, currentType);
    }

    private async Task RestartVirtualGamepadWithEffectiveProfileAsync(
        VirtualGamepadControllerViewModel item,
        ConnectedGamepad device,
        string newType,
        string currentType)
    {
        item.SetStarting(true);
        try
        {
            GamepadInputSnapshot? snapshot =
                await _inputService!.ReadInputAsync(device.DeviceKey);
            if (snapshot is null ||
                item.ConnectedDevice?.DeviceKey != device.DeviceKey ||
                !item.IsRunning)
            {
                return;
            }

            ControllerProfile? profile = EffectiveProfileFor(item, device.DeviceKey);
            WriteAutoHideDiagnostic(
                DiagnosticLogLevel.Information,
                $"Cambio de tipo por perfil efectivo. Controlador={item.Record.ControllerId}; " +
                $"de={currentType} a={newType}; " +
                $"perfil=\"{profile?.DisplayName ?? "(ninguno)"}\"; mando={DescribeDevice(device)}.");
            await _virtualGamepadService!.StopAsync(device.DeviceKey);
            await _virtualGamepadService.StartAsync(
                device,
                snapshot,
                profile?.WithMappingsFor(newType),
                newType);
            item.SetStatus(
                $"Perfil «{profile?.DisplayName ?? "asignado"}»: " +
                $"mando virtual {VirtualGamepadTypes.DisplayName(newType)} activo.");
            item.Update(
                item.Record,
                device,
                profile?.DisplayName ?? "Perfil por mando",
                isRunning: true,
                newType);
            NotifyVirtualOutputStateChanged();
            _notifyEvent?.Invoke(
                NotificationEvents.VirtualTypeChanged,
                "Tipo de mando virtual cambiado",
                [$"{device.Name}: {VirtualGamepadTypes.DisplayName(currentType)} → {VirtualGamepadTypes.DisplayName(newType)}",
                 $"Perfil: {profile?.DisplayName ?? "Perfil por mando"}"]);
            _ = ApplyLedStateAsync(item);
        }
        catch (Exception exception) when (
            exception is DllNotFoundException or
            BadImageFormatException or
            EntryPointNotFoundException or
            InvalidOperationException or
            IOException or
            System.ComponentModel.Win32Exception or
            UnauthorizedAccessException)
        {
            item.SetStatus(
                $"No se pudo cambiar el tipo de mando virtual por el perfil: {exception.Message}");
            WriteAutoHideDiagnostic(
                DiagnosticLogLevel.Warning,
                $"Fallo al cambiar el tipo por perfil efectivo. Controlador={item.Record.ControllerId}; " +
                $"objetivo={newType}; error={exception.Message}; mando={DescribeDevice(device)}.");
            try
            {
                GamepadInputSnapshot? fallbackSnapshot =
                    await _inputService!.ReadInputAsync(device.DeviceKey);
                if (fallbackSnapshot is null)
                {
                    return;
                }

                ControllerProfile? fallbackProfile =
                    EffectiveProfileFor(item, device.DeviceKey);
                await _virtualGamepadService!.StartAsync(
                    device,
                    fallbackSnapshot,
                    fallbackProfile?.WithMappingsFor(currentType),
                    currentType);
                item.Update(
                    item.Record,
                    device,
                    fallbackProfile?.DisplayName ?? "Perfil por mando",
                    isRunning: true,
                    currentType);
                NotifyVirtualOutputStateChanged();
                _ = ApplyLedStateAsync(item);
            }
            catch
            {
            }
        }
        finally
        {
            item.SetStarting(false);
        }
    }

    public ControllerSettings EffectiveSettings(ControllerRecord record)
    {
        if (_effectiveSettingsCache.TryGetValue(record, out EffectiveSettingsCacheEntry? cached) &&
            ReferenceEquals(cached.Preset, _globalPreset))
        {
            return cached.Settings;
        }

        GlobalPreset preset = _globalPreset;
        DeviceSettingOverrides overrides = record.SettingOverrides ?? new DeviceSettingOverrides();
        ControllerSettings global = preset.Settings;
        ControllerSettings local = record.Settings;

        ControllerSettings effective = global with
        {
            VibrationEnabled = overrides.VibrationEnabled ?? global.VibrationEnabled,
            AutoStartVirtualGamepad =
                overrides.AutoStartVirtualGamepad ?? global.AutoStartVirtualGamepad,
            AutoHidePhysicalGamepad =
                overrides.AutoHidePhysicalGamepad ?? global.AutoHidePhysicalGamepad,
            Led = ControllerLedSettings.Normalize(overrides.Led ?? global.Led),
            PowerOffIdleSeconds =
                overrides.PowerOffIdleSeconds ?? global.PowerOffIdleSeconds,
            InputPollIntervalMs =
                overrides.InputPollIntervalMs ?? global.InputPollIntervalMs,
            MotionEnabled = overrides.MotionEnabled ?? global.MotionEnabled,
            MotionPollIntervalMs =
                overrides.MotionPollIntervalMs ?? global.MotionPollIntervalMs,
            BatteryAlertEnabled =
                overrides.BatteryAlertEnabled ?? global.BatteryAlertEnabled,
            BatteryAlertLevel =
                overrides.BatteryAlertLevel ?? global.BatteryAlertLevel,
            BatteryAlertColorEnabled =
                overrides.BatteryAlertColorEnabled ?? global.BatteryAlertColorEnabled,
            BatteryAlertColor =
                overrides.BatteryAlertColor ?? global.BatteryAlertColor,
            BatteryAlertEffectEnabled =
                overrides.BatteryAlertEffectEnabled ?? global.BatteryAlertEffectEnabled,
            BatteryAlertEffect =
                overrides.BatteryAlertEffect ?? global.BatteryAlertEffect,
            ChargingLedEffect = ChargingLedEffects.Normalize(
                overrides.ChargingLedEffect ?? global.ChargingLedEffect),
            LedUpdateIntervalMs = LedUpdateIntervals.Normalize(
                overrides.LedUpdateIntervalMs ?? global.LedUpdateIntervalMs),
            BatteryNotifyEnabled =
                overrides.BatteryNotifyEnabled ?? global.BatteryNotifyEnabled,
            BatterySoundEnabled =
                overrides.BatterySoundEnabled ?? global.BatterySoundEnabled,
            IgnoreExternalColorSignals =
                overrides.IgnoreExternalColorSignals ?? global.IgnoreExternalColorSignals,
            RestartPhysicalDeviceOnVirtualStart =
                overrides.RestartPhysicalDeviceOnVirtualStart ??
                global.RestartPhysicalDeviceOnVirtualStart,
            ProfileLoadVibrationEnabled =
                overrides.ProfileLoadVibrationEnabled ??
                global.ProfileLoadVibrationEnabled,
            MotionCalibrated = local.MotionCalibrated,
            MotionGyroBiasPitchRadS = local.MotionGyroBiasPitchRadS,
            MotionGyroBiasYawRadS = local.MotionGyroBiasYawRadS,
            MotionGyroBiasRollRadS = local.MotionGyroBiasRollRadS,
            MotionInvertGyroPitch = local.MotionInvertGyroPitch,
            MotionInvertGyroYaw = local.MotionInvertGyroYaw,
            MotionInvertGyroRoll = local.MotionInvertGyroRoll
        };

        _effectiveSettingsCache.Remove(record);
        _effectiveSettingsCache.Add(
            record,
            new EffectiveSettingsCacheEntry(_globalPreset, effective));
        return effective;
    }

    /// <summary>
    /// Devuelve el último color RGB que GDM aplicó al LED del dispositivo
    /// (incluye el modo «apagado», que se escribe como negro). False si el
    /// mando no tiene LED controlable o aún no se le ha aplicado color.
    /// </summary>
    public bool TryGetLedColor(string deviceKey, out byte red, out byte green, out byte blue)
    {
        red = green = blue = 0;
        if (!_lastLedWrites.TryGetValue(deviceKey, out var write))
        {
            return false;
        }

        red = write.Red;
        green = write.Green;
        blue = write.Blue;
        return true;
    }

    private async Task LoadGlobalPresetAsync()
    {
        if (_globalPresetRepository is null)
        {
            return;
        }

        try
        {
            _globalPreset = await _globalPresetRepository.LoadAsync();
        }
        catch (InvalidDataException exception)
        {
            ReportFailure("El ajuste global guardado no se pudo validar.", exception);
        }
        catch (IOException exception)
        {
            ReportFailure("No se pudo leer el ajuste global.", exception);
        }
        catch (UnauthorizedAccessException exception)
        {
            ReportFailure("No hay permisos para leer el ajuste global.", exception);
        }
    }

    private async Task EnsureGlobalPresetProfileAsync()
    {
        if (_profileRepository is null ||
            Profiles.Any(ControllerProfile.IsGlobalPreset))
        {
            return;
        }

        ControllerProfile? seed = Profiles.FirstOrDefault(profile =>
                string.Equals(
                    profile.DisplayName,
                    BuiltinProfileName,
                    StringComparison.OrdinalIgnoreCase)) ??
            Profiles.FirstOrDefault(profile => !ControllerProfile.IsGlobalPreset(profile));
        DateTimeOffset now = DateTimeOffset.UtcNow;
        ControllerProfile profile = seed is not null
            ? seed with
            {
                ProfileId = ControllerProfile.GlobalPresetId,
                DisplayName = ControllerProfile.GlobalPresetName,
                Description = ControllerProfile.GlobalPresetDescription,
                CreatedAtUtc = now,
                UpdatedAtUtc = now
            }
            : new ControllerProfile
            {
                ProfileId = ControllerProfile.GlobalPresetId,
                DisplayName = ControllerProfile.GlobalPresetName,
                Description = ControllerProfile.GlobalPresetDescription,
                CreatedAtUtc = now,
                UpdatedAtUtc = now
            };

        try
        {
            await _profileRepository.SaveAsync(profile);
            Profiles.Insert(0, profile);
        }
        catch (Exception exception) when (
            exception is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            ReportFailure("No se pudo crear el perfil de ajuste global.", exception);
        }
    }

    private async Task RemoveLegacyBuiltinProfilesAsync()
    {
        if (_profileRepository is null)
        {
            return;
        }

        List<ControllerProfile> legacy = Profiles
            .Where(profile =>
                !ControllerProfile.IsGlobalPreset(profile) &&
                string.Equals(
                    profile.DisplayName,
                    BuiltinProfileName,
                    StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (legacy.Count == 0)
        {
            return;
        }

        foreach (ControllerProfile profile in legacy)
        {
            _legacyBuiltinProfileIds.Add(profile.ProfileId);
            Profiles.Remove(profile);
            try
            {
                await _profileRepository.DeleteAsync(profile.ProfileId);
            }
            catch (Exception exception) when (
                exception is InvalidDataException or
                IOException or
                UnauthorizedAccessException)
            {
                ReportFailure("No se pudo eliminar el perfil «Predeterminado» heredado.", exception);
            }
        }

        RebuildProfileEditorTabs();
        RebuildAssignmentChoices();
        await RemapLegacyBuiltinAssignmentsAsync();
    }

    private async Task RemapLegacyBuiltinAssignmentsAsync()
    {
        if (_legacyBuiltinProfileIds.Count == 0)
        {
            return;
        }

        bool changed = false;
        if (_controllerRepository is not null)
        {
            foreach (ControllerRecord record in SavedControllers.ToList())
            {
                if (record.ProfileId is not Guid profileId ||
                    !_legacyBuiltinProfileIds.Contains(profileId))
                {
                    continue;
                }

                ControllerRecord updated = record with
                {
                    ProfileId = ControllerProfile.GlobalPresetId,
                    UpdatedAtUtc = DateTimeOffset.UtcNow
                };
                try
                {
                    await _controllerRepository.SaveAsync(updated);
                }
                catch (Exception exception) when (
                    exception is InvalidDataException or
                    IOException or
                    UnauthorizedAccessException)
                {
                    ReportFailure("No se pudo migrar la asignación de perfil de un mando.", exception);
                    continue;
                }

                int index = SavedControllers.IndexOf(record);
                if (index >= 0)
                {
                    SavedControllers[index] = updated;
                }

                changed = true;
            }
        }

        for (int index = 0; index < _temporaryRecords.Count; index++)
        {
            ControllerRecord record = _temporaryRecords[index];
            if (record.ProfileId is Guid profileId &&
                _legacyBuiltinProfileIds.Contains(profileId))
            {
                _temporaryRecords[index] = record with
                {
                    ProfileId = ControllerProfile.GlobalPresetId,
                    UpdatedAtUtc = DateTimeOffset.UtcNow
                };
                changed = true;
            }
        }

        if (changed)
        {
            RebuildAssignmentChoices();
            SynchronizeVirtualGamepads();
        }
    }

    public async Task SaveGlobalPresetAsync(GlobalPreset preset)
    {
        ArgumentNullException.ThrowIfNull(preset);
        if (_globalPresetRepository is null)
        {
            StatusMessage = "El almacenamiento del ajuste global no está configurado.";
            return;
        }

        IsBusy = true;
        try
        {
            await _globalPresetRepository.SaveAsync(preset);
            _globalPreset = preset;
            GlobalPresetEditor?.LoadFrom(preset);
            foreach (VirtualGamepadControllerViewModel item in VirtualGamepads)
            {
                item.RefreshEffectiveSettings();
                _ = ApplyLedStateAsync(item);
            }
            EnsureBatteryEffectTimer();
            EnsureLedGuardTimer();
            OnPropertyChanged(nameof(HasAutoStartVirtualGamepad));
            StatusMessage = "Ajuste global guardado.";
        }
        catch (Exception exception) when (
            exception is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            ReportFailure("No se pudo guardar el ajuste global.", exception);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void NotifyVirtualOutputStateChanged()
    {
        OnPropertyChanged(nameof(IsAnyVirtualGamepadRunning));
    }

    private void UpdateSelectedAssignmentChoice()
    {
        Guid? profileId = SelectedController?.ProfileId;
        SelectedAssignmentProfile = AssignmentChoices.FirstOrDefault(
            choice => choice.ProfileId == profileId) ??
            AssignmentChoices.FirstOrDefault(choice => choice.ProfileId is not null) ??
            AssignmentChoices.FirstOrDefault();
    }

    private void ReportFailure(string message, Exception exception)
    {
        StatusMessage = $"{message} {exception.Message}";
        _reportError?.Invoke(message, exception);
    }

    private void ReportCommandFailure(Exception exception)
    {
        ReportFailure("No se pudo completar la acción.", exception);
    }

    private void NotifyCommandsCanExecuteChanged()
    {
        _createCommand.NotifyCanExecuteChanged();
        _saveCommand.NotifyCanExecuteChanged();
        _duplicateCommand.NotifyCanExecuteChanged();
        _deleteCommand.NotifyCanExecuteChanged();
        _assignCommand.NotifyCanExecuteChanged();
    }

    private bool SetProperty<T>(
        ref T field,
        T value,
        [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }

        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        return true;
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    private sealed class ParameterCommand(Action<object?> execute) : ICommand
    {
        public event EventHandler? CanExecuteChanged;

        public bool CanExecute(object? parameter) => true;
        public void Execute(object? parameter)
        {
            execute(parameter);
            CanExecuteChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private sealed class AsyncCommand(
        Func<Task> execute,
        Func<bool> canExecute,
        Action<Exception>? onError = null) : ICommand
    {
        public event EventHandler? CanExecuteChanged;

        public bool CanExecute(object? parameter) => canExecute();

        public async void Execute(object? parameter)
        {
            try
            {
                await execute();
            }
            catch (Exception exception)
            {
                onError?.Invoke(exception);
            }
        }

        public void NotifyCanExecuteChanged() =>
            CanExecuteChanged?.Invoke(this, EventArgs.Empty);
    }
}