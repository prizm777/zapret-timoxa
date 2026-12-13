using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Zapret2UI.Controls;
using Zapret2UI.Services.Platform;
using Zapret2UI.ViewModels;

namespace Zapret2UI.Views;

/// <summary>
/// The window and nothing but the window: the view model, the tray icon and the toasts belong to
/// <see cref="AppShell"/>, which builds a window when one is wanted and lets it go when it goes to the tray.
/// A null shell is the screenshot harness — the window then simply closes.
/// </summary>
public partial class MainWindow : Window
{
    private readonly MainViewModel _vm;
    private readonly AppShell? _shell;
    private readonly Rect? _restoreBounds;
    private readonly WindowState _restoreState;
    private CheckWindow? _checkWindow;
    private bool _unloading;

    private readonly SolidColorBrush _simpleBrush = new(Color.FromRgb(0x0A, 0x0A, 0x0C));
    private readonly SolidColorBrush _advancedBrush = new(Color.FromRgb(0xA1, 0xA1, 0xAA));
    private static readonly Color ActiveModeTextColor = Color.FromRgb(0x0A, 0x0A, 0x0C);
    private static readonly Color InactiveModeTextColor = Color.FromRgb(0xA1, 0xA1, 0xAA);
    private static readonly Color HoverModeTextColor = Color.FromRgb(0xFF, 0xFF, 0xFF);

    internal MainWindow(MainViewModel vm, AppShell? shell, Rect? restoreBounds = null,
                        WindowState restoreState = WindowState.Normal)
    {
        _vm = vm;
        _shell = shell;
        _restoreBounds = restoreBounds;
        _restoreState = restoreState;
        InitializeComponent();
        DataContext = _vm;

        RadioSimple.Foreground = _simpleBrush;
        RadioAdvanced.Foreground = _advancedBrush;
        ModeSwitchGrid.SizeChanged += (_, _) => UpdateModeIndicator(animate: false);
        MainTabs.SizeChanged += (_, _) => UpdateTabIndicator(animate: false);

        _vm.LogLines.CollectionChanged += OnLogChanged;
        _vm.ProxyLogLines.CollectionChanged += OnProxyLogChanged;
        _vm.PropertyChanged += OnVmPropertyChanged;
        _vm.AutoCheckStarted += OnAutoCheckStarted;
        _vm.AutoCheckFinished += OnAutoCheckFinished;
        Loaded += OnLoaded;
        Activated += (_, _) => DotWaveBackground.IsPaused = false;
        Deactivated += (_, _) => { if (_vm.IsGameModeActive) DotWaveBackground.IsPaused = true; };
        IsVisibleChanged += OnIsVisibleChanged; // repaint a window first drawn behind the logon screen
        IsVisibleChanged += (_, _) => _vm.SetRamMonitorActive(IsVisible);
        IsVisibleChanged += (_, _) => UpdateRenderMode();
        Closing += OnClosing;
        Closed += (_, _) => ReleaseRenderMode();
        StateChanged += OnWindowStateChanged;
        StateChanged += (_, _) => UpdateRenderMode();
        SourceInitialized += OnSourceInitialized; // constrain borderless maximize to work area
        SourceInitialized += (_, _) => { InitRenderMode(); UpdateRenderMode(); };
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        UpdateMaxButtonGlyph();
        _shell?.OnWindowLoaded();
        UpdateModeIndicator(animate: false);
        UpdateTabIndicator(animate: false);
    }

    /// <summary>
    /// Close for good, called by the shell when the window goes to the tray. The view model outlives the
    /// window, so every subscription to it is taken back first — one left behind keeps the whole closed
    /// window alive (verified with a weak reference: with the handlers cut it is collected, without them
    /// it is not).
    /// </summary>
    internal void Unload()
    {
        _vm.LogLines.CollectionChanged -= OnLogChanged;
        _vm.ProxyLogLines.CollectionChanged -= OnProxyLogChanged;
        _vm.PropertyChanged -= OnVmPropertyChanged;
        _vm.AutoCheckStarted -= OnAutoCheckStarted;
        _vm.AutoCheckFinished -= OnAutoCheckFinished;
        _vm.SetRamMonitorActive(false);
        _unloading = true;
        Close();
        DataContext = null;
    }

    /// <summary>
    /// Настройки → «Проверить окружение»: the full check (conflicts + engine state), on demand.
    /// Unlike the startup advisory this ALWAYS shows the dialog — including the all-clear state — so
    /// pressing the button always produces a visible answer.
    /// </summary>
    private async void OnCheckEnvironment(object sender, RoutedEventArgs e)
    {
        bool installed = _vm.IsEngineInstalled;
        bool complete = _vm.IsEngineComplete;
        var findings = await Task.Run(() => ConflictScanService.ScanEnvironment(installed, complete));
        ConflictDialog.Show(findings);
    }

    private void OnLogChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Add && _vm.LogLines.Count > 0)
            LogList.ScrollIntoView(_vm.LogLines[^1]);
    }

    private void OnProxyLogChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Add && _vm.ProxyLogLines.Count > 0)
            ProxyLogList.ScrollIntoView(_vm.ProxyLogLines[^1]);
    }

    /// <summary>A click on the engine lists brings the editor back to them from the HMS list. On the
    /// PREVIEW event, because clicking the row that is already selected changes no selection — and that
    /// row is exactly the one a user clicks to get back to it.</summary>
    private void EngineLists_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e) =>
        _vm.IsEditingHmsList = false;

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.IsLiteMode))
            UpdateRenderMode();
        else if (e.PropertyName == nameof(MainViewModel.UiScale))
        {
            ApplyUiScale(_vm.UiScale);
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, () =>
            {
                UpdateModeIndicator(animate: false);
                UpdateTabIndicator(animate: false);
            });
        }
        else if (e.PropertyName is nameof(MainViewModel.IsSimpleMode) or nameof(MainViewModel.IsAdvancedMode))
        {
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, () =>
            {
                UpdateModeIndicator(animate: true);
                if (_vm.IsAdvancedMode) UpdateTabIndicator(animate: false);
            });
        }
    }

    // ---- app-wide UI scale (DPI-independent zoom) --------------------------

    /// <summary>Scales the whole UI via a LayoutTransform on the content root, on top of the OS DPI
    /// scaling. The borderless drag region and the window's min/target size are grown with it so the
    /// enlarged content isn't clipped and dragging still lines up with the visible caption bar.</summary>
    private void ApplyUiScale(double scale)
    {
        scale = Math.Clamp(scale, 1.0, 2.5);
        ContentRoot.LayoutTransform = scale == 1.0 ? Transform.Identity : new ScaleTransform(scale, scale);

        var chrome = System.Windows.Shell.WindowChrome.GetWindowChrome(this);
        if (chrome is not null) chrome.CaptionHeight = 46 * scale;

        MinWidth = 880 * scale;
        MinHeight = 580 * scale;

        if (WindowState == WindowState.Normal)
        {
            var wa = SystemParameters.WorkArea;
            Width = Math.Min(1280 * scale, wa.Width);
            Height = Math.Min(720 * scale, wa.Height);
            Left = wa.Left + (wa.Width - Width) / 2;
            Top = wa.Top + (wa.Height - Height) / 2;
        }
    }

    // Fade + slight slide-up of the tab content when the user switches tabs, plus smooth sliding indicator.
    private void OnTabsSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // SelectionChanged also bubbles from inner ListBoxes — only react to the TabControl itself.
        if (e.OriginalSource is not TabControl) return;

        UpdateTabIndicator(animate: true);

        if (MainTabs.Template?.FindName("PART_SelectedContentHost", MainTabs) is not ContentPresenter host)
            return;

        var dur = TimeSpan.FromMilliseconds(220);
        host.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, dur));
        // Use a fresh (unfrozen) transform — the one baked into the template is sealed/frozen.
        var tt = new TranslateTransform();
        host.RenderTransform = tt;
        tt.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(10, 0, dur) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
    }

    private void OnMainTabsLoaded(object sender, RoutedEventArgs e)
    {
        UpdateTabIndicator(animate: false);
    }

    private void UpdateTabIndicator(bool animate)
    {
        // In Simple mode the tab header bar is collapsed — do not measure or animate it.
        if (!IsLoaded || !_vm.IsAdvancedMode || MainTabs == null)
            return;

        if (MainTabs.Template?.FindName("PART_TabIndicator", MainTabs) is not Border indicator)
            return;

        int idx = MainTabs.SelectedIndex;
        if (idx < 0 || idx >= MainTabs.Items.Count) return;

        var tabItem = MainTabs.ItemContainerGenerator.ContainerFromIndex(idx) as TabItem ?? MainTabs.Items[idx] as TabItem;
        if (tabItem == null || !tabItem.IsLoaded || tabItem.ActualWidth <= 0)
            return;

        if (VisualTreeHelper.GetParent(indicator) is not FrameworkElement container)
            return;

        var border = tabItem.Template?.FindName("b", tabItem) as FrameworkElement ?? tabItem;
        if (border.ActualWidth <= 0)
            return;

        Point p = border.TranslatePoint(new Point(0, 0), container);
        double targetX = p.X;
        double targetY = p.Y;
        double targetW = border.ActualWidth;
        double targetH = border.ActualHeight;

        var transform = indicator.RenderTransform as TranslateTransform;
        if (transform == null || transform.IsFrozen)
        {
            transform = new TranslateTransform();
            indicator.RenderTransform = transform;
        }

        if (!animate || indicator.Opacity < 0.5)
        {
            transform.BeginAnimation(TranslateTransform.XProperty, null);
            transform.BeginAnimation(TranslateTransform.YProperty, null);
            indicator.BeginAnimation(WidthProperty, null);
            indicator.BeginAnimation(HeightProperty, null);

            transform.X = targetX;
            transform.Y = targetY;
            indicator.Width = targetW;
            indicator.Height = targetH;
            indicator.BeginAnimation(OpacityProperty,
                new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180)));
        }
        else
        {
            indicator.Opacity = 1;
            var dur = TimeSpan.FromMilliseconds(260);
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

            transform.BeginAnimation(TranslateTransform.XProperty,
                new DoubleAnimation(transform.X, targetX, dur) { EasingFunction = ease });
            transform.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(transform.Y, targetY, dur) { EasingFunction = ease });
            indicator.BeginAnimation(WidthProperty,
                new DoubleAnimation(indicator.ActualWidth, targetW, dur) { EasingFunction = ease });
            indicator.BeginAnimation(HeightProperty,
                new DoubleAnimation(indicator.ActualHeight, targetH, dur) { EasingFunction = ease });
        }
    }

    private void OnModeCheckedChanged(object sender, RoutedEventArgs e)
    {
        UpdateModeIndicator(animate: true);
        if (_vm.IsAdvancedMode)
        {
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, () => UpdateTabIndicator(animate: false));
        }
    }

    private void OnModeButtonMouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (sender is not RadioButton rb || rb.IsChecked == true) return;
        var brush = rb == RadioSimple ? _simpleBrush : _advancedBrush;
        brush.BeginAnimation(SolidColorBrush.ColorProperty,
            new ColorAnimation(HoverModeTextColor, TimeSpan.FromMilliseconds(90))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            });
    }

    private void OnModeButtonMouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (sender is not RadioButton rb || rb.IsChecked == true) return;
        var brush = rb == RadioSimple ? _simpleBrush : _advancedBrush;
        brush.BeginAnimation(SolidColorBrush.ColorProperty,
            new ColorAnimation(InactiveModeTextColor, TimeSpan.FromMilliseconds(130))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            });
    }

    private void UpdateModeIndicator(bool animate)
    {
        if (!IsLoaded || ModeSwitchGrid == null || ModeIndicator == null || RadioSimple == null || RadioAdvanced == null)
            return;

        bool isSimple = RadioSimple.IsChecked == true;
        var targetRb = isSimple ? RadioSimple : RadioAdvanced;
        var sourceRb = isSimple ? RadioAdvanced : RadioSimple;
        var targetBrush = isSimple ? _simpleBrush : _advancedBrush;
        var sourceBrush = isSimple ? _advancedBrush : _simpleBrush;

        if (targetRb.ActualWidth <= 0)
            return;

        Point p = targetRb.TranslatePoint(new Point(0, 0), ModeSwitchGrid);
        double targetX = p.X;
        double targetWidth = targetRb.ActualWidth;

        if (!animate || ModeIndicator.Opacity < 0.5)
        {
            ModeIndicatorTransform.BeginAnimation(TranslateTransform.XProperty, null);
            ModeIndicatorTransform.X = targetX;
            ModeIndicator.BeginAnimation(WidthProperty, null);
            ModeIndicator.Width = targetWidth;
            ModeIndicator.Opacity = 1;

            sourceBrush.BeginAnimation(SolidColorBrush.ColorProperty, null);
            sourceBrush.Color = InactiveModeTextColor;
            targetBrush.BeginAnimation(SolidColorBrush.ColorProperty, null);
            targetBrush.Color = ActiveModeTextColor;
        }
        else
        {
            var dur = TimeSpan.FromMilliseconds(240);
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

            ModeIndicator.Opacity = 1;
            ModeIndicatorTransform.BeginAnimation(TranslateTransform.XProperty,
                new DoubleAnimation(ModeIndicatorTransform.X, targetX, dur) { EasingFunction = ease });
            ModeIndicator.BeginAnimation(WidthProperty,
                new DoubleAnimation(ModeIndicator.ActualWidth, targetWidth, dur) { EasingFunction = ease });

            // Text color timing: source fades to inactive grey early; target turns dark black as the white pill arrives under it.
            sourceBrush.BeginAnimation(SolidColorBrush.ColorProperty,
                new ColorAnimation(InactiveModeTextColor, TimeSpan.FromMilliseconds(120)) { EasingFunction = ease });

            var targetAnim = new ColorAnimation(ActiveModeTextColor, TimeSpan.FromMilliseconds(160))
            {
                BeginTime = TimeSpan.FromMilliseconds(70),
                EasingFunction = ease
            };
            targetBrush.BeginAnimation(SolidColorBrush.ColorProperty, targetAnim);
        }
    }

    // ---- window caption ----------------------------------------------------

    private void OnMinimize(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void OnMaximizeRestore(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    private void OnWindowStateChanged(object? sender, EventArgs e)
    {
        // WM_GETMINMAXINFO now clamps the maximized window to the monitor work area,
        // so there is no overflow to compensate — just drop the border when maximized.
        RootBorder.Margin = new Thickness(0);
        RootBorder.BorderThickness = WindowState == WindowState.Maximized
            ? new Thickness(0) : new Thickness(1);
        UpdateMaxButtonGlyph();
    }

    private void UpdateMaxButtonGlyph()
    {
        string glyph = WindowState == WindowState.Maximized ? "" : "";
        if (MaxButton.Content is System.Windows.Controls.TextBlock tb) tb.Text = glyph;
    }

    // ---- auto-select popup -------------------------------------------------

    private void OnAutoCheckStarted()
    {
        // A review popup left open from a previous run is reused — just bring it forward.
        if (_checkWindow is not null) { _checkWindow.Activate(); return; }
        _checkWindow = new CheckWindow { Owner = this, DataContext = _vm };
        _checkWindow.Closed += (_, _) => _checkWindow = null;
        _checkWindow.Show();
    }

    // Don't close the popup when the run finishes — it stays open for review so the user can save/apply
    // strategies from it. Just bring it forward so they notice it's done.
    private void OnAutoCheckFinished() => _checkWindow?.Activate();

    // ---- close -------------------------------------------------------------

    /// <summary>
    /// The close button. With «Сворачивать в трей» on the shell takes the window to the tray (unloading
    /// or hiding it); off, the app quits. A close the shell itself started — unloading, or the app
    /// shutting down — goes through, and so does every close without a shell (the screenshot harness).
    /// </summary>
    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_shell is null || _unloading || _shell.IsExiting) return;

        if (_vm.MinimizeToTray)
        {
            e.Cancel = true;
            // Deferred: unloading closes this window, and WPF refuses Close() from inside Closing.
            var shell = _shell;
            Dispatcher.BeginInvoke(shell.HideToTray);
        }
        else
        {
            _shell.Exit();   // as before the shell existed: let this close go through and shut down
        }
    }
}
