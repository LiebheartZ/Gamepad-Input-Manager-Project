using System.Windows;
using System.Windows.Controls;
using GDM.Models;
using GDM.ViewModels;
using UserControl = System.Windows.Controls.UserControl;
using Button = System.Windows.Controls.Button;

namespace GDM.Views;

public partial class ProfileEditorView : UserControl
{
    public ProfileEditorView()
    {
        InitializeComponent();
    }

    private ProfilesViewModel? ViewModel =>
        DataContext as ProfilesViewModel;

    private static IEnumerable<ControlPickerWindow.PickerCategoryData> BuildButtonCategories(
        string? virtualGamepadType,
        bool includeMouseMove = false)
    {
        yield return new ControlPickerWindow.PickerCategoryData(
            "Mando virtual",
            [new(GamepadControlCatalog.NoButtonTarget.Id, GamepadControlCatalog.NoButtonTarget.DisplayName),
             .. GamepadControlCatalog.Buttons
                 .Where(b => GamepadControlCatalog.IsButtonTargetSupported(b.Id, virtualGamepadType))
                 .Select(b => new ControlPickerWindow.PickerItemData(b.Id, b.DisplayName))]);

        foreach (var group in InjectedControlCatalog.ButtonOptionsByCategory)
        {
            if (!includeMouseMove && group.Key == "Ratón · Movimiento")
            {
                continue;
            }

            yield return new ControlPickerWindow.PickerCategoryData(
                group.Key,
                [.. group.Select(o => new ControlPickerWindow.PickerItemData(o.Id, o.DisplayName))]);
        }
    }

    private void PickButtonTarget_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: ProfileMappingRow row })
        {
            return;
        }

        IReadOnlyList<string>? result = ControlPickerWindow.ShowPicker(
            Window.GetWindow(this),
            $"Destino para «{row.SourceDisplayName}»",
            BuildButtonCategories(ViewModel?.DraftVirtualGamepadType),
            [row.SelectedTargetId]);
        if (result is { Count: > 0 })
        {
            row.SelectedTargetId = result[0];
        }
    }

    private void PickAxisTarget_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: ProfileMappingRow row })
        {
            return;
        }

        var categories = new List<ControlPickerWindow.PickerCategoryData>
        {
            new("Mando virtual",
            [
                new(GamepadControlCatalog.NoButtonTarget.Id, GamepadControlCatalog.NoButtonTarget.DisplayName),
                .. GamepadControlCatalog.Axes.Select(a =>
                    new ControlPickerWindow.PickerItemData(a.Id, a.DisplayName))
            ]),
            new("Ratón · Movimiento",
            [
                .. InjectedControlCatalog.AxisOptions.Select(o =>
                    new ControlPickerWindow.PickerItemData(o.Id, o.DisplayName))
            ])
        };

        IReadOnlyList<string>? result = ControlPickerWindow.ShowPicker(
            Window.GetWindow(this),
            $"Destino para «{row.SourceDisplayName}»",
            categories,
            [row.SelectedTargetId]);
        if (result is { Count: > 0 })
        {
            row.SelectedTargetId = result[0];
        }
    }

    private void PickComboAction_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: ProfileComboRow row })
        {
            return;
        }

        var categories = new[]
        {
            new ControlPickerWindow.PickerCategoryData(
                "Acciones del combo",
                [.. ComboActionTypes.Options.Select(o =>
                    new ControlPickerWindow.PickerItemData(o.Id, o.DisplayName))])
        };

        IReadOnlyList<string>? result = ControlPickerWindow.ShowPicker(
            Window.GetWindow(this),
            "Acción del combo",
            categories,
            [row.ActionType],
            allowCapture: false);
        if (result is { Count: > 0 })
        {
            row.ActionType = result[0];
        }
    }

    private void AddGameProfileRule_Click(object sender, RoutedEventArgs e)
    {
        ViewModel?.AddGameProfileRuleDraft();
    }

    private void PickGameRuleExe_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: GameProfileRuleRow row })
        {
            return;
        }

        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Elegir el programa que activa el perfil",
            Filter = "Programas (*.exe)|*.exe|Todos los archivos (*.*)|*.*",
            CheckFileExists = true
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true &&
            dialog.FileName is { Length: > 0 } file)
        {
            row.ExeName = System.IO.Path.GetFileName(file);
        }
    }

    private void PickComboTargets_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: ProfileComboRow row })
        {
            return;
        }

        IReadOnlyList<string>? result = ControlPickerWindow.ShowPicker(
            Window.GetWindow(this),
            "Controles del combo",
            BuildButtonCategories(ViewModel?.DraftVirtualGamepadType),
            row.SelectedTargetButtonIds,
            multiSelect: true);
        if (result is null)
        {
            return;
        }

        row.RebuildTargetButtons(
            GamepadControlCatalog.AllButtonTargetsFor(ViewModel?.DraftVirtualGamepadType),
            result);
    }
}
