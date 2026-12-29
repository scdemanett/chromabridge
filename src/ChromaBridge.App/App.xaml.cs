// Licensed under the MIT license. See LICENSE.txt in the project root.

using System.Windows;
using Forms = System.Windows.Forms;

namespace ChromaBridge.App;

/// <summary>
/// The tray app. It only shows status and edits settings; the service does the lighting.
/// Closing the window leaves everything running. There are two ways to exit: this app alone,
/// which leaves the lights following Chroma, or this app and the service.
/// </summary>
public partial class App : Application
{
    private Mutex? _mutex;
    private EventWaitHandle? _showEvent;
    private RegisteredWaitHandle? _showWait;
    private Forms.NotifyIcon? _trayIcon;
    private MainWindow? _window;
    private MainViewModel? _viewModel;
    private bool _updateWaiting;
    private bool _exiting;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _mutex = new Mutex(true, BridgePaths.AppMutexName, out var first);
        _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, BridgePaths.AppShowEventName);

        if (!first)
        {
            // Another copy is running, perhaps with its tray icon hidden: ask it to show its window
            _showEvent.Set();
            Shutdown();
            return;
        }

        _showWait = ThreadPool.RegisterWaitForSingleObject(_showEvent, (_, _) => Dispatcher.BeginInvoke(ShowWindow), null, -1, false);

        _viewModel = new MainViewModel();

        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Open ChromaBridge", null, (_, _) => ShowWindow());
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(new Forms.ToolStripMenuItem("Exit app", null, (_, _) => ExitApp(stopHelper: false)) { ToolTipText = "The lights keep following Chroma." });
        menu.Items.Add(new Forms.ToolStripMenuItem("Exit app and helper", null, (_, _) => ExitApp(stopHelper: true)) { ToolTipText = "Stops ChromaBridge completely, lighting included." });

        _trayIcon = new Forms.NotifyIcon
        {
            // The small-icon size follows the display scale, so the tray gets a frame drawn for it
            Icon = AppIcon.Create(Forms.SystemInformation.SmallIconSize.Width),
            Text = BridgePaths.ProductName,
            ContextMenuStrip = menu,
            Visible = _viewModel.ShowTrayIcon
        };

        // A new version is announced once from the tray; installing it is the user's click.
        // A hidden icon comes back for it, since the notification hangs off the icon.
        _trayIcon.BalloonTipClicked += (_, _) => ShowWindow();
        _viewModel.UpdateFound += version =>
        {
            if (_exiting)
                return;

            _updateWaiting = true;
            ApplyTrayIconVisibility();
            TrayBalloon.Show(_trayIcon, "ChromaBridge update", $"Version {version} is available. Open ChromaBridge to install it.", 10000);
        };
        _viewModel.ShowTrayIconChanged += _ => ApplyTrayIconVisibility();
        _viewModel.ExitRequested += ExitApp;

        _trayIcon.MouseClick += (_, args) =>
        {
            if (args.Button == Forms.MouseButtons.Left)
                ShowWindow();
        };

        // "--tray" starts hidden, for launching at login
        if (!e.Args.Contains("--tray", StringComparer.OrdinalIgnoreCase))
            ShowWindow();

        // "--test-balloon" shows the update notification without an update, for checking its look
        if (e.Args.Contains("--test-balloon", StringComparer.OrdinalIgnoreCase))
            TrayBalloon.Show(_trayIcon, "ChromaBridge update", "Version 9.9.9 is available. Open ChromaBridge to install it.", 10000);

        _viewModel.Start();
    }

    private void ApplyTrayIconVisibility()
    {
        if (_trayIcon != null && _viewModel != null && !_exiting)
            _trayIcon.Visible = _viewModel.ShowTrayIcon || _updateWaiting;
    }

    private void ShowWindow()
    {
        if (_exiting)
            return;

        if (_window == null)
        {
            _window = new MainWindow { DataContext = _viewModel };

            // Closing the window keeps the app in the tray
            _window.Closing += (_, args) =>
            {
                args.Cancel = true;
                _window.SavePlacement();
                _window.Hide();
            };
        }

        _window.Show();

        if (_window.WindowState == WindowState.Minimized)
            _window.WindowState = WindowState.Normal;

        _window.Activate();
    }

    /// <param name="stopHelper">
    /// True stops everything: the helper, its hosts and the OpenRGB it started. False closes
    /// only this app, and the lights keep following Chroma.
    /// </param>
    private async void ExitApp(bool stopHelper)
    {
        if (_exiting)
            return;

        _exiting = true;

        if (_window is { IsVisible: true })
            _window.SavePlacement();

        _showWait?.Unregister(null);

        // Let go of the single-instance names now: a copy started while this one is still
        // telling the helper to stop must run, not hand over to an app that is leaving
        _mutex?.Dispose();
        _showEvent?.Dispose();

        if (_trayIcon != null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
        }

        // Gone from the screen at once; the helper is told in the background
        _window?.Hide();

        if (_viewModel != null)
        {
            await _viewModel.FinishAsync(stopHelper);
            _viewModel.Dispose();
        }

        Shutdown();
    }
}
