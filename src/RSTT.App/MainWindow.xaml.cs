using System.ComponentModel;
using System.Drawing;
using System.Windows;
using Microsoft.Extensions.Logging;
using RSTT.App.Infrastructure;
using RSTT.App.Services;
using RSTT.App.ViewModels;
using RSTT.Core.Abstractions;

namespace RSTT.App;

public partial class MainWindow : Window, IDisposable
{
    private readonly MainViewModel _viewModel;
    private readonly System.Windows.Forms.NotifyIcon _trayIcon;
    private readonly CaptionOverlayWindow _overlay;
    private readonly GlobalHotkeyManager _hotkeys;
    private readonly ConfiguredHotkeys _configuredHotkeys;
    private bool _overlayPositionInitialized;
    private bool _allowClose;
    private bool _disposed;

    public MainWindow(
        MainViewModel viewModel,
        ISettingsService settings,
        ILogger<GlobalHotkeyManager> hotkeyLogger)
    {
        _viewModel = viewModel;
        DataContext = viewModel;
        InitializeComponent();
        Height = Math.Min(Height, Math.Max(MinHeight, SystemParameters.WorkArea.Height - 24));
        SourceInitialized += (_, _) => WindowFrame.Apply(this);
        SizeChanged += (_, _) => FitFrame();
        _overlay = new CaptionOverlayWindow { DataContext = viewModel };
        _overlay.ContentRendered += InitializeOverlayPosition;
        _hotkeys = new GlobalHotkeyManager(this, hotkeyLogger)
        {
            IsUsable = hotkey => hotkey != RsttHotkey.PasteRecognizedSentences || viewModel.HasTextToPaste,
        };
        _configuredHotkeys = new ConfiguredHotkeys(_hotkeys, settings);
        _hotkeys.HotkeyPressed += OnHotkeyPressed;
        _hotkeys.RegistrationFailed += OnHotkeyRegistrationFailed;
        _trayIcon = CreateTrayIcon();
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        _viewModel.ShortcutChangeRequested += OnShortcutChangeRequested;
        Closing += OnClosing;
        Closed += OnClosed;
        SyncOverlay();
    }

    private System.Windows.Forms.NotifyIcon CreateTrayIcon()
    {
        var menu = new System.Windows.Forms.ContextMenuStrip
        {
            BackColor = RsttColorTable.Surface,
            ForeColor = Color.FromArgb(248, 250, 252),
            ShowImageMargin = false,
            Renderer = new System.Windows.Forms.ToolStripProfessionalRenderer(new RsttColorTable()),
            Padding = new System.Windows.Forms.Padding(5),
        };
        menu.Items.Add("Start or stop listening", null, (_, _) => _viewModel.StartStopCommand.Execute(null));
        menu.Items.Add("Paste recognized text", null, (_, _) => _viewModel.PasteRecognizedSentencesCommand.Execute(null));
        menu.Items.Add("Show or hide captions", null, (_, _) => _viewModel.ToggleCaptionOverlay());
        menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
        menu.Items.Add("Open RSTT", null, (_, _) => ShowMainWindow());
        menu.Items.Add("Exit", null, (_, _) => ExitApplication());
        foreach (System.Windows.Forms.ToolStripItem item in menu.Items)
        {
            item.Padding = new System.Windows.Forms.Padding(9, 5, 9, 5);
            item.Font = new Font("Segoe UI", 9);
        }
        var icon = new System.Windows.Forms.NotifyIcon
        {
            Icon = CreateBrandIcon(),
            Text = "RSTT",
            Visible = true,
            ContextMenuStrip = menu,
        };
        icon.DoubleClick += (_, _) => ShowMainWindow();
        return icon;
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs eventArgs)
    {
        if (eventArgs.PropertyName is nameof(MainViewModel.IsCaptionOverlayEnabled)
            or nameof(MainViewModel.IsListening)
            or nameof(MainViewModel.HasCurrentCaption)
            or nameof(MainViewModel.IsOverlayPreviewing))
        {
            SyncOverlay();
        }

        if (eventArgs.PropertyName == nameof(MainViewModel.StatusLabel))
        {
            _trayIcon.Text = $"RSTT: {_viewModel.StatusLabel}";
        }

        // Every property changes at once when settings are loaded or reset.
        if (eventArgs.PropertyName is "")
        {
            RegisterSavedHotkeys();
        }
    }

    private void SyncOverlay()
    {
        if (_viewModel.IsCaptionOverlayEnabled
            && (_viewModel.IsListening || _viewModel.HasCurrentCaption || _viewModel.IsOverlayPreviewing))
        {
            if (!_overlay.IsVisible)
            {
                _overlay.Show();
            }
        }
        else
        {
            _overlay.Hide();
        }
    }

    private void OnClosing(object? sender, CancelEventArgs eventArgs)
    {
        if (!_allowClose && _viewModel.MinimizeToTray)
        {
            eventArgs.Cancel = true;
            Hide();
        }
    }

    private void OnClosed(object? sender, EventArgs eventArgs)
    {
        _overlay.ContentRendered -= InitializeOverlayPosition;
        _overlay.Close();
        Dispose();
    }

    internal void ShowMainWindow()
    {
        Show();
        WindowState = WindowState.Normal;
        Activate();
    }

    private void ExitApplication()
    {
        _allowClose = true;
        System.Windows.Application.Current.Shutdown();
    }

    private void InitializeOverlayPosition(object? sender, EventArgs eventArgs)
    {
        if (_overlayPositionInitialized)
        {
            return;
        }

        _overlayPositionInitialized = true;
        var workArea = SystemParameters.WorkArea;
        var width = _overlay.ActualWidth > 0
            ? _overlay.ActualWidth
            : _viewModel.CaptionWidth;
        var height = _overlay.ActualHeight > 0
            ? _overlay.ActualHeight
            : _viewModel.CaptionHeight;
        var requestedLeft = _viewModel.CaptionLeft ??
            workArea.Left + Math.Max(16, (workArea.Width - width) / 2);
        var requestedTop = _viewModel.CaptionTop ??
            workArea.Bottom - height - 40;
        var virtualLeft = SystemParameters.VirtualScreenLeft;
        var virtualTop = SystemParameters.VirtualScreenTop;
        var maximumLeft = Math.Max(
            virtualLeft,
            virtualLeft + SystemParameters.VirtualScreenWidth - width);
        var maximumTop = Math.Max(
            virtualTop,
            virtualTop + SystemParameters.VirtualScreenHeight - height);
        _overlay.Left = Math.Clamp(requestedLeft, virtualLeft, maximumLeft);
        _overlay.Top = Math.Clamp(requestedTop, virtualTop, maximumTop);
        _overlay.BeginBoundsTracking();
    }

    private void OnHotkeyPressed(object? sender, RsttHotkey hotkey)
    {
        switch (hotkey)
        {
            case RsttHotkey.ToggleListening:
                _viewModel.StartStopCommand.Execute(null);
                break;
            case RsttHotkey.PasteRecognizedSentences:
                _viewModel.PasteRecognizedSentencesCommand.Execute(null);
                break;
            case RsttHotkey.ToggleCaptionOverlay:
                _viewModel.ToggleCaptionOverlay();
                break;
        }
    }

    private void RegisterSavedHotkeys()
    {
        if (!_hotkeys.IsInitialized)
        {
            return;
        }

        foreach (var hotkey in Enum.GetValues<RsttHotkey>())
        {
            var isRegistered = _configuredHotkeys.TryRegisterSaved(hotkey, out var error);
            _viewModel.ShowHotkey(hotkey, isRegistered, error);
        }
    }

    private void OnShortcutChangeRequested(object? sender, ShortcutChangeEventArgs eventArgs)
    {
        var action = eventArgs.Action;
        switch (eventArgs.Change)
        {
            case ShortcutChange.Record:
                var recorder = new ShortcutRecorderWindow(_hotkeys, action) { Owner = this };
                if (recorder.ShowDialog() == true)
                {
                    TryApplyHotkey(action, _hotkeys.GetGesture(action));
                }

                break;
            case ShortcutChange.Reset:
                TryApplyHotkey(action, GlobalHotkeyManager.GetDefaultGesture(action));
                break;
            case ShortcutChange.TurnOff:
                TryApplyHotkey(action, string.Empty);
                break;
        }
    }

    private void TryApplyHotkey(RsttHotkey hotkey, string gesture)
    {
        _configuredHotkeys.TryChange(hotkey, gesture, out var error);
        ShowHotkey(hotkey, error);
        _viewModel.ConfirmShortcutChange(hotkey);
    }

    private void OnHotkeyRegistrationFailed(
        object? sender,
        HotkeyRegistrationFailedEventArgs eventArgs) =>
        ShowHotkey(eventArgs.Hotkey, eventArgs.Message);

    /// <summary>A rejected change leaves the previous shortcut registered.</summary>
    private void ShowHotkey(RsttHotkey hotkey, string error) =>
        _viewModel.ShowHotkey(hotkey, _hotkeys.GetGesture(hotkey).Length > 0, error);

    private void FitFrame()
    {
        Root.Margin = WindowFrame.GetHiddenEdge(this);
        var isMaximized = WindowState == WindowState.Maximized;
        Ui.SetIcon(MaximizeButton, isMaximized ? "\uE923" : "\uE922");
        MaximizeButton.ToolTip = isMaximized ? "Restore" : "Maximize";
    }

    private void MinimizeButton_Click(object sender, RoutedEventArgs eventArgs) =>
        WindowState = WindowState.Minimized;

    private void MaximizeButton_Click(object sender, RoutedEventArgs eventArgs) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void CloseButton_Click(object sender, RoutedEventArgs eventArgs) =>
        Close();

    private static System.Drawing.Icon CreateBrandIcon()
    {
        using var stream = System.Windows.Application.GetResourceStream(
            new Uri("pack://application:,,,/Assets/RSTT.ico")).Stream;
        using var icon = new System.Drawing.Icon(stream, 32, 32);
        return (System.Drawing.Icon)icon.Clone();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        _viewModel.ShortcutChangeRequested -= OnShortcutChangeRequested;
        _hotkeys.HotkeyPressed -= OnHotkeyPressed;
        _hotkeys.RegistrationFailed -= OnHotkeyRegistrationFailed;
        _hotkeys.Dispose();
        var icon = _trayIcon.Icon;
        _trayIcon.Dispose();
        icon?.Dispose();
        GC.SuppressFinalize(this);
    }

    private sealed class RsttColorTable : System.Windows.Forms.ProfessionalColorTable
    {
        public static readonly Color Surface = Color.FromArgb(24, 35, 58);
        private static readonly Color Highlight = Color.FromArgb(38, 54, 84);
        private static readonly Color Line = Color.FromArgb(52, 69, 106);

        public override Color ToolStripDropDownBackground => Surface;
        public override Color ImageMarginGradientBegin => Surface;
        public override Color ImageMarginGradientMiddle => Surface;
        public override Color ImageMarginGradientEnd => Surface;
        public override Color MenuBorder => Line;
        public override Color MenuItemSelected => Highlight;
        public override Color MenuItemBorder => Highlight;
        public override Color SeparatorDark => Line;
        public override Color SeparatorLight => Line;
    }
}
