using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using GDM.Models;

namespace GDM.Views;

/// <summary>
/// Ventana modal de selección de controles categorizada (mando virtual,
/// teclado, ratón). Soporta selección simple o múltiple, filtro por texto,
/// teclas modificadoras para destinos de teclado y modo «capturar» que
/// registra la próxima tecla/botón pulsado mediante hooks de bajo nivel.
/// </summary>
public partial class ControlPickerWindow : Window
{
    private readonly bool _multiSelect;
    private readonly List<PickerCategory> _categories = [];
    private IReadOnlyList<string>? _result;
    private bool _capturing;
    private readonly bool _allowCapture;
    private IntPtr _keyboardHook = IntPtr.Zero;
    private IntPtr _mouseHook = IntPtr.Zero;
    private HookProc? _hookProc;

    public ControlPickerWindow(
        string title,
        IEnumerable<PickerCategoryData> categories,
        IReadOnlyCollection<string>? selectedIds,
        bool multiSelect,
        bool allowCapture = true)
    {
        InitializeComponent();
        _multiSelect = multiSelect;
        _allowCapture = allowCapture;
        Title = title;
        TitleText.Text = title;
        ModifiersPanel.Visibility = multiSelect
            ? Visibility.Collapsed
            : Visibility.Visible;
        if (!allowCapture)
        {
            CaptureButton.Visibility = Visibility.Collapsed;
        }

        HashSet<string> selected = selectedIds is not null
            ? new HashSet<string>(selectedIds, StringComparer.Ordinal)
            : [];
        foreach (PickerCategoryData category in categories)
        {
            var items = new ObservableCollection<PickerItem>(
                category.Items.Select(item => new PickerItem(
                    item.Id,
                    item.DisplayName,
                    selected.Contains(item.Id),
                    OnItemChecked)));
            var pickerCategory = new PickerCategory(category.Name, items);
            _categories.Add(pickerCategory);
            CategoryList.Items.Add(pickerCategory);
        }

        ApplyFilter();
        Closed += (_, _) => UnhookCapture();
    }

    /// <summary>Muestra el selector y devuelve los ids elegidos, o null si se cancela.</summary>
    public static IReadOnlyList<string>? ShowPicker(
        Window? owner,
        string title,
        IEnumerable<PickerCategoryData> categories,
        IReadOnlyCollection<string>? selectedIds = null,
        bool multiSelect = false,
        bool allowCapture = true)
    {
        var window = new ControlPickerWindow(
            title, categories, selectedIds, multiSelect, allowCapture)
        {
            Owner = owner
        };
        return window.ShowDialog() == true ? window._result : null;
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e) => ApplyFilter();

    private void ApplyFilter()
    {
        string filter = SearchBox.Text?.Trim() ?? string.Empty;
        foreach (PickerCategory category in _categories)
        {
            bool anyVisible = false;
            foreach (PickerItem item in category.Items)
            {
                bool visible = filter.Length == 0 ||
                    item.DisplayName.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                    item.Id.Contains(filter, StringComparison.OrdinalIgnoreCase);
                item.ItemVisibility = visible ? Visibility.Visible : Visibility.Collapsed;
                anyVisible |= visible;
            }

            category.IsExpanded = filter.Length > 0 || anyVisible;
        }
    }

    private void OnItemChecked(PickerItem item)
    {
        if (_multiSelect)
        {
            return;
        }

        // Selección simple: al marcar uno se desmarcan los demás.
        foreach (PickerCategory category in _categories)
        {
            foreach (PickerItem other in category.Items)
            {
                if (!ReferenceEquals(other, item))
                {
                    other.IsChecked = false;
                }
            }
        }
    }

    private void Accept_Click(object sender, RoutedEventArgs e)
    {
        var ids = new List<string>();
        foreach (PickerCategory category in _categories)
        {
            foreach (PickerItem item in category.Items)
            {
                if (item.IsChecked)
                {
                    ids.Add(ApplyModifiers(item.Id));
                }
            }
        }

        if (ids.Count == 0)
        {
            _result = null;
            DialogResult = false;
            return;
        }

        _result = ids;
        DialogResult = true;
    }

    private string ApplyModifiers(string id)
    {
        if (_multiSelect ||
            !id.StartsWith(InjectedControlCatalog.KeyboardPrefix, StringComparison.Ordinal) ||
            id.Contains('+'))
        {
            return id;
        }

        var mods = new List<string>();
        if (ModCtrl.IsChecked == true) mods.Add("ctrl");
        if (ModShift.IsChecked == true) mods.Add("shift");
        if (ModAlt.IsChecked == true) mods.Add("alt");
        if (ModWin.IsChecked == true) mods.Add("win");
        return mods.Count == 0
            ? id
            : $"{InjectedControlCatalog.KeyboardPrefix}{string.Join('+', mods)}+{id[InjectedControlCatalog.KeyboardPrefix.Length..]}";
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        _result = null;
        DialogResult = false;
    }

    // ---------------- Modo captura ----------------

    private void CaptureButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_allowCapture || _capturing)
        {
            UnhookCapture();
            return;
        }

        _capturing = true;
        _hookProc ??= HookCallback;
        _keyboardHook = SetWindowsHookEx(13 /*WH_KEYBOARD_LL*/, _hookProc, GetModuleHandle(null), 0);
        _mouseHook = SetWindowsHookEx(14 /*WH_MOUSE_LL*/, _hookProc, GetModuleHandle(null), 0);
        if (_keyboardHook == IntPtr.Zero && _mouseHook == IntPtr.Zero)
        {
            _capturing = false;
            return;
        }

        CaptureButton.Content = "Cancelar captura (Esc)";
    }

    private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && _capturing)
        {
            int msg = wParam.ToInt32();
            string? captured = null;
            if (msg == 0x0100) // WM_KEYDOWN
            {
                int vk = Marshal.ReadInt32(lParam);
                string? keyId = InjectedControlCatalog.KeyIdFromVkCode((uint)vk);
                if (keyId is not null)
                {
                    var mods = new List<string>();
                    if ((GetAsyncKeyState(0x11) & 0x8000) != 0) mods.Add("ctrl");
                    if ((GetAsyncKeyState(0x10) & 0x8000) != 0) mods.Add("shift");
                    if ((GetAsyncKeyState(0x12) & 0x8000) != 0) mods.Add("alt");
                    if ((GetAsyncKeyState(0x5B) & 0x8000) != 0) mods.Add("win");
                    captured = mods.Count == 0
                        ? $"{InjectedControlCatalog.KeyboardPrefix}{keyId}"
                        : $"{InjectedControlCatalog.KeyboardPrefix}{string.Join('+', mods)}+{keyId}";
                }
            }
            else
            {
                captured = msg switch
                {
                    0x0201 => $"{InjectedControlCatalog.MousePrefix}left",
                    0x0204 => $"{InjectedControlCatalog.MousePrefix}right",
                    0x0207 => $"{InjectedControlCatalog.MousePrefix}middle",
                    0x020B => $"{InjectedControlCatalog.MousePrefix}x1",
                    0x020E => $"{InjectedControlCatalog.MousePrefix}x2",
                    _ => null
                };
            }

            if (msg == 0x0100 && Marshal.ReadInt32(lParam) == 0x1B) // Esc
            {
                Dispatcher.BeginInvoke(new Action(UnhookCapture));
                return (IntPtr)1;
            }

            if (captured is not null)
            {
                Dispatcher.BeginInvoke(new Action(() => AcceptCaptured(captured)));
                return (IntPtr)1;
            }

            return (IntPtr)1; // tragar todo mientras se captura
        }

        return CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
    }

    private void AcceptCaptured(string id)
    {
        UnhookCapture();
        _result = [id];
        DialogResult = true;
    }

    private void UnhookCapture()
    {
        _capturing = false;
        if (_keyboardHook != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_keyboardHook);
            _keyboardHook = IntPtr.Zero;
        }

        if (_mouseHook != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_mouseHook);
            _mouseHook = IntPtr.Zero;
        }

        CaptureButton.Content = "Capturar tecla/botón…";
    }

    private delegate IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, HookProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll")]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    public sealed record PickerItemData(string Id, string DisplayName);

    public sealed record PickerCategoryData(string Name, IReadOnlyList<PickerItemData> Items);

    private sealed class PickerItem : INotifyPropertyChanged
    {
        private bool _isChecked;
        private Visibility _itemVisibility = Visibility.Visible;

        public event PropertyChangedEventHandler? PropertyChanged;

        public string Id { get; }
        public string DisplayName { get; }

        private readonly Action<PickerItem> _onChecked;

        public PickerItem(string id, string displayName, bool isChecked, Action<PickerItem> onChecked)
        {
            Id = id;
            DisplayName = displayName;
            _isChecked = isChecked;
            _onChecked = onChecked;
        }

        public bool IsChecked
        {
            get => _isChecked;
            set
            {
                if (_isChecked == value)
                {
                    return;
                }

                _isChecked = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsChecked)));
                if (value)
                {
                    _onChecked(this);
                }
            }
        }

        public Visibility ItemVisibility
        {
            get => _itemVisibility;
            set
            {
                if (_itemVisibility == value)
                {
                    return;
                }

                _itemVisibility = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ItemVisibility)));
            }
        }

    }

    private sealed class PickerCategory : INotifyPropertyChanged
    {
        private bool _isExpanded = true;

        public event PropertyChangedEventHandler? PropertyChanged;

        public string Name { get; }
        public ObservableCollection<PickerItem> Items { get; }

        public bool IsExpanded
        {
            get => _isExpanded;
            set
            {
                if (_isExpanded == value)
                {
                    return;
                }

                _isExpanded = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsExpanded)));
            }
        }

        public PickerCategory(string name, ObservableCollection<PickerItem> items)
        {
            Name = name;
            Items = items;
        }
    }
}
