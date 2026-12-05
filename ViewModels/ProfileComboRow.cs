using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using GDM.Models;

namespace GDM.ViewModels;

public sealed class ComboButtonChoice : INotifyPropertyChanged
{
    private bool _isSelected;

    public event PropertyChangedEventHandler? PropertyChanged;

    public string Id { get; }
    public string DisplayName { get; }

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value)
            {
                return;
            }

            _isSelected = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
        }
    }

    public ComboButtonChoice(string id, string displayName, bool isSelected = false)
    {
        Id = id;
        DisplayName = displayName;
        _isSelected = isSelected;
    }
}

/// <summary>Opción de perfil para selectores de combo (parámetro de la
/// acción «cambiar a perfil» y reglas por juego del mando).</summary>
public sealed record ProfileOption(string Id, string DisplayName);

public sealed class ProfileComboRow : INotifyPropertyChanged
{
    private string _displayName;
    private bool _requiresHold;
    private string _holdMilliseconds;
    private string _actionType;
    private string _actionParameter = string.Empty;

    public event PropertyChangedEventHandler? PropertyChanged;

    public Guid ComboId { get; }
    public ObservableCollection<ComboButtonChoice> TriggerButtons { get; }
    public ObservableCollection<ComboButtonChoice> TargetButtons { get; }
    public IReadOnlyList<ComboActionOption> ActionOptions { get; } = ComboActionTypes.Options;

    public string DisplayName
    {
        get => _displayName;
        set => SetProperty(ref _displayName, value);
    }

    public bool RequiresHold
    {
        get => _requiresHold;
        set => SetProperty(ref _requiresHold, value);
    }

    public string HoldMilliseconds
    {
        get => _holdMilliseconds;
        set => SetProperty(ref _holdMilliseconds, value);
    }

    public string ActionType
    {
        get => _actionType;
        set
        {
            if (SetProperty(ref _actionType, value))
            {
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(UsesTargetButtons)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(UsesTypeParameter)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(UsesProfileParameter)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ActionTypeDisplay)));
            }
        }
    }

    /// <summary>Solo la acción «pulsar botones» usa la lista de botones de salida.</summary>
    public bool UsesTargetButtons =>
        ActionType == ComboActionTypes.Buttons;

    /// <summary>La acción «tipo específico» necesita elegir el tipo de mando virtual.</summary>
    public bool UsesTypeParameter =>
        ActionType == ComboActionTypes.SwitchTypeTo;

    /// <summary>La acción «cambiar a perfil» necesita elegir el perfil de destino.</summary>
    public bool UsesProfileParameter =>
        ActionType == ComboActionTypes.SwitchProfile;

    public IReadOnlyList<VirtualGamepadTypeOption> TypeParameterOptions { get; } =
        VirtualGamepadTypes.ConcreteOptions;

    /// <summary>Perfiles disponibles como destino de la acción «cambiar a perfil».</summary>
    public IReadOnlyList<ProfileOption> ProfileParameterOptions { get; set; } = [];

    public string ActionParameter
    {
        get => _actionParameter;
        set
        {
            if (SetProperty(ref _actionParameter, value ?? string.Empty))
            {
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ActionParameterDisplay)));
            }
        }
    }

    public string ActionTypeDisplay =>
        ActionOptions.FirstOrDefault(o => o.Id == _actionType)?.DisplayName ?? _actionType;

    public string ActionParameterDisplay
    {
        get
        {
            if (UsesProfileParameter)
            {
                return ProfileParameterOptions
                    .FirstOrDefault(option => option.Id == _actionParameter)
                    ?.DisplayName ?? "Elegir perfil…";
            }

            return VirtualGamepadTypes.IsSupported(_actionParameter)
                ? VirtualGamepadTypes.DisplayName(_actionParameter)
                : "Elegir tipo…";
        }
    }

    public string TargetButtonsSummary
    {
        get
        {
            var names = SelectedTargetButtonIds
                .Select(InjectedControlCatalog.DisplayNameFor)
                .Take(3)
                .ToList();
            int total = SelectedTargetButtonIds.Count;
            if (total == 0)
            {
                return "Elegir controles…";
            }

            string joined = string.Join(", ", names);
            return total > 3 ? $"{joined} +{total - 3} más" : joined;
        }
    }

    public ProfileComboRow(
        Guid comboId,
        string displayName,
        IEnumerable<string> triggerButtonIds,
        bool requiresHold,
        int holdMilliseconds,
        string actionType,
        IEnumerable<string> targetButtonIds,
        string? actionParameter = null)
    {
        ComboId = comboId;
        _displayName = displayName;
        _requiresHold = requiresHold;
        _holdMilliseconds = holdMilliseconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        _actionType = ComboActionTypes.Normalize(actionType);
        _actionParameter = actionParameter ?? string.Empty;
        HashSet<string> triggers = new(triggerButtonIds, StringComparer.Ordinal);
        TriggerButtons = new ObservableCollection<ComboButtonChoice>(
            GamepadControlCatalog.AllButtonSources.Select(button =>
                new ComboButtonChoice(button.Id, button.DisplayName, triggers.Contains(button.Id))));
        TargetButtons = [];
        RebuildTargetButtons(GamepadControlCatalog.ButtonTargets, targetButtonIds);
    }

    public void RebuildTargetButtons(
        IReadOnlyList<GamepadControlOption> targets,
        IEnumerable<string>? selectedIds = null)
    {
        HashSet<string> selected = selectedIds is null
            ? new HashSet<string>(SelectedTargetButtonIds, StringComparer.Ordinal)
            : new HashSet<string>(selectedIds, StringComparer.Ordinal);
        TargetButtons.Clear();
        foreach (GamepadControlOption target in targets)
        {
            if (target.Id == GamepadControlCatalog.NoButtonTarget.Id)
            {
                continue;
            }

            var choice = new ComboButtonChoice(
                target.Id,
                target.DisplayName,
                selected.Contains(target.Id));
            choice.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(ComboButtonChoice.IsSelected))
                {
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(TargetButtonsSummary)));
                }
            };
            TargetButtons.Add(choice);
        }

        foreach (string orphanId in selected.Where(id =>
                     targets.All(target => target.Id != id)))
        {
            TargetButtons.Add(new ComboButtonChoice(
                orphanId,
                $"{InjectedControlCatalog.DisplayNameFor(orphanId)} (no compatible)",
                true));
        }
    }

    public IReadOnlyList<string> SelectedTriggerButtonIds =>
        TriggerButtons.Where(choice => choice.IsSelected).Select(choice => choice.Id).ToArray();

    public IReadOnlyList<string> SelectedTargetButtonIds =>
        TargetButtons.Where(choice => choice.IsSelected).Select(choice => choice.Id).ToArray();

    private bool SetProperty<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }

        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        return true;
    }
}
