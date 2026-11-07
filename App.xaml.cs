using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using GoPray.Models;
using GoPray.Services;
using Microsoft.Win32;

namespace GoPray
{
    /// <summary>
    /// Owns the tray icon, the single-instance guard and the windows. The widget lives for the
    /// whole run; the full window is only built when opened and is released again once it has
    /// been closed for a while, so someone who only uses the widget never pays for the rest.
    /// </summary>
    public partial class App : Application
    {
        private const string InstanceMutexName = @"Local\GoPray.SingleInstance";
        private const string ActivationEventName = @"Local\GoPray.Activate";

        /// <summary>How long the closed full window is kept around for a quick reopen.</summary>
        private static readonly TimeSpan ReleaseMainAfter = TimeSpan.FromMinutes(2);

        public static App Host => (App)Current;

        private Mutex? _mutex;
        private EventWaitHandle? _activationSignal;
        private TrayIcon? _tray;
        private ContextMenu? _trayMenu;
        private Window? _menuHost;
        private DiscordRpcService? _discord;
        private readonly HotkeyService _hotkey = new();
        private readonly MediaKeys _mediaKeys = new();
        private readonly DispatcherTimer _releaseMain = new() { Interval = ReleaseMainAfter };

        private WidgetWindow? _widget;
        private MainWindow? _main;
        private AdhanOverlayWindow? _overlay;

        private void App_Startup(object sender, StartupEventArgs e)
        {
            _mutex = new Mutex(true, InstanceMutexName, out bool isFirstInstance);
            if (!isFirstInstance)
            {
                SignalRunningInstance();
                Shutdown();
                return;
            }

            // A fault in one handler should not take a background tray app down.
            DispatcherUnhandledException += (_, args) =>
            {
                LogError(args.Exception);
                args.Handled = true;
            };
            AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            {
                if (args.ExceptionObject is Exception ex) LogError(ex);
            };

            ListenForActivation();

            var service = PrayerService.Instance;
            service.PrayerDue += OnPrayerDue;
            service.PrayerReminder += OnPrayerReminder;
            service.Ticked += OnTicked;
            service.Start();

            // Before any window exists, so the first frame is already in the right language.
            Localization.Apply(service.Settings.Language);
            Localization.Changed += OnLanguageChanged;

            AppearanceService.Initialize();

            if (service.Settings.DiscordRpcEnabled) SyncDiscord(true);

            _hotkey.Pressed += ToggleWidget;
            _hotkey.Register(service.Settings.ToggleWidgetHotkey);

            // The Run entry and the saved preference can drift apart (reinstall, cleanup tools).
            StartupService.Sync(service.Settings.StartWithWindows);

            // No countdown to keep fresh while nobody can see the screen.
            SystemEvents.SessionSwitch += OnSessionSwitch;

            _releaseMain.Tick += (_, _) => ReleaseMain();

            // Media keys belong to the recitation only while there is one.
            QuranPlayer.Changed += () => _mediaKeys.SetClaimed(QuranPlayer.IsActive);

            _widget = new WidgetWindow();

            // Neither window has a taskbar button, so the tray is the way back to them.
            CreateTray();

            if (!service.Settings.OnboardingComplete)
                FullWindow.ShowOnboarding();
            else if (service.Settings.WidgetVisible)
                ShowWidget();

            if (service.Settings.CheckForUpdates) _ = CheckForUpdatesAsync();

            // Start-up allocates a lot that is never touched again.
            Ui.RunAfter(TimeSpan.FromSeconds(10), Memory.Trim);
        }

        private async Task CheckForUpdatesAsync() => LatestUpdate = await UpdateService.CheckAsync();

        /// <summary>Result of the start-up check; only the About page reads it.</summary>
        public UpdateCheck? LatestUpdate { get; private set; }

        private void OnLanguageChanged()
        {
            if (_trayMenu != null) { _trayMenu.IsOpen = false; _trayMenu = null; }
            UpdateTrayTip(PrayerService.Instance.Snapshot, force: true);
        }

        public void SetLanguage(string language)
        {
            Persist(s => s.Language = language);
            Localization.Apply(language);
        }

        /// <summary>Claims a new global shortcut. Returns false when Windows refused it.</summary>
        public bool SetHotkey(string gesture)
        {
            Persist(s => s.ToggleWidgetHotkey = gesture);
            return _hotkey.Register(gesture);
        }

        private void App_Exit(object sender, ExitEventArgs e) => Cleanup();

        private void OnSessionSwitch(object? sender, SessionSwitchEventArgs e)
        {
            bool locked = e.Reason is SessionSwitchReason.SessionLock or SessionSwitchReason.ConsoleDisconnect
                or SessionSwitchReason.RemoteDisconnect;
            bool unlocked = e.Reason is SessionSwitchReason.SessionUnlock or SessionSwitchReason.ConsoleConnect
                or SessionSwitchReason.RemoteConnect;
            if (!locked && !unlocked) return;

            Dispatcher.BeginInvoke(() => PrayerService.Instance.SetSessionLocked(locked));
        }

        // ── Single instance ────────────────────────────────────────────────────

        private static void SignalRunningInstance()
        {
            try
            {
                if (EventWaitHandle.TryOpenExisting(ActivationEventName, out var handle))
                    using (handle) handle.Set();
            }
            catch { }
        }

        /// <summary>A second launch brings the widget forward instead.</summary>
        private void ListenForActivation()
        {
            _activationSignal = new EventWaitHandle(false, EventResetMode.AutoReset, ActivationEventName);
            var signal = _activationSignal;

            var thread = new Thread(() =>
            {
                try
                {
                    while (signal.WaitOne())
                        Dispatcher.BeginInvoke(new Action(ShowWidget));
                }
                catch { /* disposed during shutdown */ }
            })
            { IsBackground = true, Name = "GoPray.Activation" };

            thread.Start();
        }

        internal static void LogError(Exception ex)
        {
            try
            {
                var dir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "GoPray");
                Directory.CreateDirectory(dir);

                var path = Path.Combine(dir, "error.log");
                if (File.Exists(path) && new FileInfo(path).Length > 128 * 1024) File.Delete(path);

                File.AppendAllText(path, $"[{DateTime.Now:u}] {ex}{Environment.NewLine}{Environment.NewLine}");
            }
            catch { }
        }

        // ── Tray ───────────────────────────────────────────────────────────────

        private void CreateTray()
        {
            if (_tray != null) return;
            try
            {
                _tray = new TrayIcon(Localization.T("S_AppName"));
                // Left click always shows the widget (never toggles: a widget buried under a
                // browser counts as "visible", and hiding it then is the opposite of what was meant).
                _tray.LeftClick += ShowWidget;
                _tray.RightClick += ShowTrayMenu;
            }
            catch (Exception ex) { LogError(ex); }
        }

        /// <summary>
        /// A WPF ContextMenu, so it matches the rest of the app. It needs a live window to anchor
        /// to, and that window has to be foreground for the menu to close on an outside click.
        /// </summary>
        private void ShowTrayMenu()
        {
            try
            {
                _menuHost ??= CreateMenuHost();

                if (_trayMenu != null) _trayMenu.IsOpen = false;
                _trayMenu = BuildTrayMenu();

                var cursor = WindowInterop.CursorPosition(_menuHost);
                _trayMenu.PlacementTarget = _menuHost;
                _trayMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.AbsolutePoint;
                _trayMenu.HorizontalOffset = cursor.X;
                _trayMenu.VerticalOffset = cursor.Y;

                WindowInterop.Foreground(_menuHost);
                _trayMenu.IsOpen = true;
            }
            catch (Exception ex) { LogError(ex); }
        }

        private static Window CreateMenuHost()
        {
            var host = new Window
            {
                Width = 1,
                Height = 1,
                Left = -32000,
                Top = -32000,
                WindowStyle = WindowStyle.None,
                ShowInTaskbar = false,
                AllowsTransparency = true,
                Background = Brushes.Transparent,
                ShowActivated = false
            };
            host.Show();
            return host;
        }

        private ContextMenu BuildTrayMenu()
        {
            var menu = new ContextMenu { StaysOpen = false };

            if (AdhanSoundService.IsPlaying)
            {
                menu.Items.Add(Item("S_StopAdhan", StopAdhan));
                menu.Items.Add(new Separator());
            }
            else if (QuranPlayer.IsActive)
            {
                menu.Items.Add(Item(QuranPlayer.IsPlaying ? "S_PauseRecitation" : "S_ResumeRecitation", QuranPlayer.Toggle));
                menu.Items.Add(Item("S_StopRecitation", QuranPlayer.Stop));
                menu.Items.Add(new Separator());
            }

            menu.Items.Add(Item("S_Open", () => ShowMain(MainView.Today)));
            menu.Items.Add(Item(_widget is { IsCardVisible: true } ? "S_HideWidget" : "S_ShowWidget", ToggleWidget));
            menu.Items.Add(Item("S_Tasbih", () => ShowMain(MainView.Tasbih)));
            menu.Items.Add(Item("S_Quran", () => ShowMain(MainView.Quran)));
            menu.Items.Add(new Separator());

            if (PrayerService.Instance.Settings.AlertsPaused)
            {
                menu.Items.Add(Item("S_ResumeAlerts", ResumeAlerts));
            }
            else
            {
                var pause = new MenuItem { Header = Localization.T("S_PauseAlerts") };
                pause.Items.Add(Item("S_PauseHour", () => PauseAlerts(TimeSpan.FromHours(1))));
                pause.Items.Add(Item("S_PauseTomorrow", () => PauseAlerts(null)));
                menu.Items.Add(pause);
            }
            menu.Items.Add(Item("S_RefreshTimes", () => _ = PrayerService.Instance.ForceRefreshAsync()));
            menu.Items.Add(Item("S_Settings", () => ShowMain(MainView.Settings)));
            menu.Items.Add(new Separator());
            menu.Items.Add(Item("S_Quit", Quit));

            return menu;

            static MenuItem Item(string key, Action action)
            {
                var item = new MenuItem { Header = Localization.T(key) };
                item.Click += (_, _) => action();
                return item;
            }
        }

        private string _trayTipKey = "";

        /// <summary>Next prayer and the wait, plus the pause. Only rewritten when it changes.</summary>
        private void UpdateTrayTip(PrayerSnapshot snapshot, bool force = false)
        {
            if (_tray == null) return;

            var settings = PrayerService.Instance.Settings;
            var tip = Localization.T("S_AppName");

            if (snapshot.HasData)
            {
                var wait = snapshot.AwaitingIqamah ? snapshot.IqamahRemaining : snapshot.Remaining;
                int minutes = (int)Math.Ceiling(Math.Max(0, wait.TotalMinutes));
                var what = snapshot.AwaitingIqamah
                    ? Localization.T("S_IqamahOf", Localization.Prayer(snapshot.IqamahPrayer))
                    : Localization.Prayer(snapshot.NextName);
                var at = PrayerService.FormatClock(
                    snapshot.AwaitingIqamah ? snapshot.IqamahTimeRaw : snapshot.NextTimeRaw, settings.Is24Hour);

                tip = $"{what} {at} · {Localization.Wait(minutes)}";
            }

            var paused = PrayerService.PausedLabel();
            if (paused.Length > 0) tip += "\n" + paused;

            if (!force && tip == _trayTipKey) return;
            _trayTipKey = tip;
            _tray.Tip = tip.Replace("⁦", "").Replace("⁩", "");
        }

        // ── Pausing ────────────────────────────────────────────────────────────

        /// <summary>Silences alerts for <paramref name="length"/>, or until midnight when null.</summary>
        public void PauseAlerts(TimeSpan? length)
        {
            var until = length is { } span ? DateTime.Now + span : DateTime.Today.AddDays(1);
            PrayerService.Instance.PauseAlerts(until);
            StopAdhan();
            RefreshMainSettings();
            UpdateTrayTip(PrayerService.Instance.Snapshot);
        }

        public void ResumeAlerts()
        {
            PrayerService.Instance.PauseAlerts(null);
            RefreshMainSettings();
            UpdateTrayTip(PrayerService.Instance.Snapshot);
        }

        public void StopAdhan()
        {
            if (_overlay != null) _overlay.Dismiss();
            else if (AdhanSoundService.IsPlaying) AdhanSoundService.FadeOutAndStop();
        }

        // ── Windows ────────────────────────────────────────────────────────────

        /// <summary>The full window, built on first use.</summary>
        private MainWindow FullWindow
        {
            get
            {
                _releaseMain.Stop();
                if (_main != null) return _main;

                _main = new MainWindow();
                _main.Hidden += OnMainHidden;
                return _main;
            }
        }

        private void OnMainHidden()
        {
            // Onboarding never ends hidden; anything else can be rebuilt on the next open.
            if (PrayerService.Instance.Settings.OnboardingComplete) _releaseMain.Start();
        }

        /// <summary>Drops the closed full window so its visual tree can be collected.</summary>
        private void ReleaseMain()
        {
            _releaseMain.Stop();
            if (_main == null || _main.IsVisible) return;

            var main = _main;
            _main = null;
            main.Hidden -= OnMainHidden;
            main.Release();

            Dispatcher.BeginInvoke(Memory.Trim, DispatcherPriority.ApplicationIdle);
        }

        /// <summary>
        /// Puts the widget on screen and lifts it to the front. Deliberately not a toggle: the
        /// widget never takes focus, so "visible" and "visible where you can see it" differ, and a
        /// toggle would hide a buried widget the user was trying to fetch.
        /// </summary>
        public void ShowWidget()
        {
            CreateTray();
            _widget!.ShowCard();
            Persist(s => s.WidgetVisible = true);
        }

        public void HideWidget()
        {
            _widget?.HideCard();
            Persist(s => s.WidgetVisible = false);
        }

        public void SetWidgetVisible(bool visible)
        {
            if (visible) ShowWidget();
            else HideWidget();
        }

        public void ToggleWidget()
        {
            if (_widget is { IsCardVisible: true }) HideWidget();
            else ShowWidget();
        }

        /// <summary>Screen rectangle of the widget, for anchoring the full view and the overlay.</summary>
        public Rect WidgetBounds => _widget?.CardBounds ?? default;

        internal Window? WidgetWindow => _widget;

        public void ApplyWidgetPreferences() => _widget?.ApplyPreferences();

        /// <summary>Re-reads settings into the full view after a change made elsewhere.</summary>
        public void RefreshMainSettings() => _main?.ReloadSettingsIfShowing();

        public void ToggleMain()
        {
            if (_main is { IsVisible: true }) _main.Dismiss();
            else ShowMain(MainView.Today);
        }

        public void ShowMain(MainView view) => FullWindow.ShowAt(view);

        /// <summary>Opens the reader on a surah at an ayah (the widget's recitation row).</summary>
        public void ShowQuranAt(int surah, int ayah)
        {
            var window = FullWindow;
            window.ShowAt(MainView.Quran);
            window.OpenQuran(surah, ayah);
        }

        public void CompleteOnboarding()
        {
            CreateTray();
            _main?.Dismiss();
            ShowWidget();
        }

        // ── Prayer events ──────────────────────────────────────────────────────

        private void OnPrayerDue(string prayer, string time)
        {
            var settings = PrayerService.Instance.Settings;
            if (!settings.ShouldAlert(prayer)) return;

            var display = PrayerService.FormatClock(time, settings.Is24Hour);

            // The adhan takes over from any recitation; it can be resumed afterwards.
            QuranPlayer.Pause();

            if (settings.AdhanOverlayEnabled)
                ShowAdhanOverlay(prayer, display);
            else if (settings.ShouldPlayAdhan(prayer))
                AdhanSoundService.Play(settings.AdhanVolume);

            if (settings.NotificationsEnabled && !settings.AdhanOverlayEnabled)
                _tray?.ShowBalloon(Localization.T("S_TimeFor", Localization.Prayer(prayer)), Clean(display));
        }

        /// <summary>The heads-up a few minutes out: always a quiet notification, never the adhan.</summary>
        private void OnPrayerReminder(string prayer, string time, int minutes)
        {
            var settings = PrayerService.Instance.Settings;
            if (!settings.AlertFor(prayer).Enabled || settings.AlertsPaused) return;

            _tray?.ShowBalloon(Localization.T("S_PrayerInMinutes", Localization.Prayer(prayer), minutes),
                Clean(PrayerService.FormatClock(time, settings.Is24Hour)));
        }

        /// <summary>Strips the bidi isolates FormatClock adds; a notification shows them as boxes.</summary>
        private static string Clean(string text) => text.Replace("⁦", "").Replace("⁩", "");

        public void PreviewReminder(string prayer, string displayTime) => ShowAdhanOverlay(prayer, displayTime);

        private void ShowAdhanOverlay(string prayer, string displayTime)
        {
            _overlay?.Dismiss();

            // The old overlay's Closed fires after this assignment; only the current one may clear it.
            var overlay = new AdhanOverlayWindow(prayer, displayTime);
            overlay.Closed += (_, _) => { if (ReferenceEquals(_overlay, overlay)) _overlay = null; };

            _overlay = overlay;
            overlay.ShowOver(_widget);
        }

        private void OnTicked(PrayerSnapshot snapshot)
        {
            UpdateTrayTip(snapshot);

            var settings = PrayerService.Instance.Settings;
            if (!settings.DiscordRpcEnabled || _discord == null) return;

            if (!snapshot.HasData) { _discord.ShowWaiting(); return; }

            _discord.UpdatePrayer(snapshot.NextName, snapshot.NextAt,
                settings.LocationLabel(), settings.DiscordRpcShowCountdown);
        }

        /// <summary>The Discord library is only loaded once presence is actually switched on.</summary>
        public void SyncDiscord(bool enabled)
        {
            if (enabled) (_discord ??= new DiscordRpcService()).Enable();
            else _discord?.Disable();
        }

        private static void Persist(Action<AppSettings> mutate)
        {
            var settings = PrayerService.Instance.Settings;
            mutate(settings);
            SettingsService.Save(settings);
        }

        // ── Shutdown ───────────────────────────────────────────────────────────

        public void Quit()
        {
            Cleanup();
            _widget?.PrepareForShutdown();
            _main?.PrepareForShutdown();
            Shutdown();
        }

        /// <summary>Quits without saving anything, right after the data folder was deleted.</summary>
        public void QuitWithoutSaving()
        {
            SettingsService.Suspended = true;
            Quit();
        }

        private bool _cleaned;

        private void Cleanup()
        {
            if (_cleaned) return;
            _cleaned = true;

            SystemEvents.SessionSwitch -= OnSessionSwitch;
            try { AdhanSoundService.Stop(); } catch { }
            try { QuranPlayer.Stop(); } catch { }
            try { _discord?.Dispose(); } catch { }
            try { _hotkey.Dispose(); } catch { }
            try { _mediaKeys.Dispose(); } catch { }

            if (_trayMenu != null) { _trayMenu.IsOpen = false; _trayMenu = null; }
            if (_menuHost != null) { try { _menuHost.Close(); } catch { } _menuHost = null; }

            try { _tray?.Dispose(); } catch { }
            _tray = null;

            try { _activationSignal?.Dispose(); } catch { }
            try { _mutex?.Dispose(); } catch { }
        }
    }

    public enum MainView { Today, Settings, Onboarding, Tasbih, Quran }
}
