using System;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using GoPray.Models;
using GoPray.Services;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;

namespace GoPray
{
    /// <summary>
    /// The desktop card: next prayer and its countdown. Never takes focus, so it can't steal the
    /// caret from whatever the user is typing in. Built once and only ever hidden, never closed.
    /// </summary>
    public partial class WidgetWindow : FluentWindow
    {
        private const double EdgeMargin = 12;
        private static readonly TimeSpan TopmostReassertInterval = TimeSpan.FromSeconds(2);

        private readonly DispatcherTimer _positionSave = new() { Interval = TimeSpan.FromMilliseconds(600) };
        private readonly DispatcherTimer _topmostReassert = new() { Interval = TopmostReassertInterval };

        private bool _closing;
        private bool _measured;
        private bool _subscribed;
        private bool _appExiting;
        /// <summary>Pinned, but standing aside for a full-screen app.</summary>
        private bool _yielding;
        /// <summary>The pin state last pushed to the window; null before the first.</summary>
        private bool? _appliedPin;

        private string _lastCountdown = "";
        private string _lastName = "";
        private string _lastSubLine = "";
        private bool _imminent;
        private Brush _goldBrush = Brushes.Goldenrod;

        public bool IsCardVisible => IsVisible && !_closing;

        /// <summary>Screen rectangle of the card, kept current even while hidden.</summary>
        public Rect CardBounds { get; private set; }

        public WidgetWindow()
        {
            InitializeComponent();

            _positionSave.Tick += (_, _) => { _positionSave.Stop(); SavePosition(); };
            _topmostReassert.Tick += (_, _) => ReassertTopmost();

            SourceInitialized += (_, _) =>
            {
                WindowInterop.SetActivatable(this, false);
                WindowInterop.KeepFrameActive(this);
            };
            Loaded += OnLoaded;
            Closing += OnClosing;
            LocationChanged += OnLocationChanged;
            SizeChanged += OnSizeChanged;

            // The service only ticks every second while a countdown is actually on screen.
            IsVisibleChanged += (_, _) => PrayerService.Instance.SetDisplayActive(IsVisible);

            // A monitor unplugged under the card would strand it off-screen.
            Microsoft.Win32.SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;

            // Unpinned, the card is an ordinary window that others cover, and being unactivatable a
            // click won't raise it by itself. This does, without moving focus.
            PreviewMouseDown += (_, _) =>
            {
                if (!PrayerService.Instance.Settings.WidgetPinned) WindowInterop.RaiseWithoutActivating(this);
            };
        }

        private void OnDisplaySettingsChanged(object? sender, EventArgs e)
            => Dispatcher.BeginInvoke(EnsureOnScreen, DispatcherPriority.Background);

        // ── Lifetime ───────────────────────────────────────────────────────────

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            AppearanceService.Register(this);

            if (!_subscribed)
            {
                _subscribed = true;
                ApplicationThemeManager.Changed += OnThemeChanged;
                Localization.Changed += OnLanguageChanged;
                PrayerService.Instance.Changed += OnDataChanged;
                PrayerService.Instance.Ticked += OnTick;
                QuranPlayer.Changed += UpdateRecitation;
            }

            ApplyPalette();
            UpdateRecitation();
            OnDataChanged();
            OnTick(PrayerService.Instance.Snapshot);
        }

        /// <summary>Only <see cref="App.Quit"/> really closes the card; Alt+F4 just hides it.</summary>
        private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
        {
            if (_appExiting) return;
            e.Cancel = true;
            App.Host.HideWidget();
        }

        public void PrepareForShutdown()
        {
            _appExiting = true;
            _topmostReassert.Stop();
            Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;

            // The position save is debounced; quitting right after a drag would otherwise lose it.
            _positionSave.Stop();
            if (!SettingsService.Suspended) SavePosition();
        }

        private void OnThemeChanged(ApplicationTheme theme, Color accent)
        {
            AppearanceService.Register(this);
            UpdatePinVisual();
            ApplyPalette();
            UpdateRecitation();
        }

        private void ApplyPalette()
        {
            _goldBrush = AppearanceService.GoldBrush;
            var snapshot = PrayerService.Instance.Snapshot;
            SetImminent(PrayerService.IsImminent(
                snapshot.AwaitingIqamah ? snapshot.IqamahRemaining : snapshot.Remaining), force: true);
        }

        private void OnLanguageChanged()
        {
            _lastName = _lastCountdown = _lastSubLine = "";
            UpdateRecitation();
            OnDataChanged();
            OnTick(PrayerService.Instance.Snapshot);
        }

        // ── Show / hide ────────────────────────────────────────────────────────

        /// <summary>Puts the card on screen and lifts it to the front. Safe to call repeatedly.</summary>
        public void ShowCard()
        {
            if (IsVisible && !_closing)
            {
                WindowInterop.RaiseWithoutActivating(this);
                SyncPinState();
                return;
            }

            // A show landing during the hide fade cancels it.
            _closing = false;

            ApplySizing();
            RestorePosition(PrayerService.Instance.Settings);
            UpdateBounds();

            CompactRoot.Opacity = 0;
            Show();
            WindowInterop.RefreshFrameActive(this);
            PlayEntry();
            SyncPinState();

            Dispatcher.BeginInvoke(EnsureOnScreen, DispatcherPriority.Loaded);
        }

        public void HideCard()
        {
            if (!IsVisible || _closing) return;
            _closing = true;

            if (!PrayerService.Instance.Settings.AnimationsEnabled) { FinishHide(); return; }

            bool finished = false;
            void Finish() { if (finished) return; finished = true; FinishHide(); }

            var ease = new CubicEase { EasingMode = EasingMode.EaseIn };
            var fade = new DoubleAnimation(CompactRoot.Opacity, 0, TimeSpan.FromMilliseconds(180));
            fade.Completed += (_, _) => Finish();

            CompactShift.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(0, 8, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease });
            CompactRoot.BeginAnimation(OpacityProperty, fade);

            // In case Completed never fires, so _closing can't get stuck.
            Ui.RunAfter(TimeSpan.FromMilliseconds(400), Finish);
        }

        private void FinishHide()
        {
            if (!_closing) return; // a show arrived during the fade
            _closing = false;
            Hide();
            _topmostReassert.Stop();
        }

        private void PlayEntry()
        {
            if (!PrayerService.Instance.Settings.AnimationsEnabled)
            {
                CompactRoot.Opacity = 1;
                CompactShift.Y = 0;
                return;
            }

            CompactRoot.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(260)));
            CompactShift.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(10, 0, TimeSpan.FromMilliseconds(320))
                { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
        }

        // ── Size and position ──────────────────────────────────────────────────

        /// <summary>
        /// The first SizeToContent pass still reserves room for the OS frame that FluentWindow's
        /// chrome replaces a moment later, leaving extra height on first launch. Toggling it once
        /// forces a remeasure against the real chrome.
        /// </summary>
        private void ApplySizing()
        {
            SizeToContent = SizeToContent.WidthAndHeight;
            ApplyAppearance(PrayerService.Instance.Settings);

            if (_measured) return;
            _measured = true;

            Dispatcher.BeginInvoke(() =>
            {
                SizeToContent = SizeToContent.Manual;
                UpdateLayout();
                SizeToContent = SizeToContent.WidthAndHeight;
                UpdateLayout();
                ApplyAppearance(PrayerService.Instance.Settings);

                // The real size is only known now; re-place so a first launch lands in the corner.
                RestorePosition(PrayerService.Instance.Settings);
                UpdateBounds();
            }, DispatcherPriority.Loaded);
        }

        private void RestorePosition(AppSettings settings)
        {
            var work = SystemParameters.WorkArea;
            var (width, height) = CardSize();

            double left = settings.WidgetLeft ?? work.Right - width - EdgeMargin;
            double top = settings.WidgetTop ?? work.Bottom - height - EdgeMargin;

            // If the card comes back a different size, keep the corner it was parked in.
            if (settings is { WidgetLeft: not null, WidgetWidth: { } savedWidth, WidgetHeight: { } savedHeight }
                && width > 0 && height > 0)
            {
                var screen = WindowInterop.MonitorAround(this, new Rect(left, top, savedWidth, savedHeight));
                if (left + savedWidth / 2 > screen.Left + screen.Width / 2) left -= width - savedWidth;
                if (top + savedHeight / 2 > screen.Top + screen.Height / 2) top -= height - savedHeight;
            }

            Left = Ui.Clamp(left, SystemParameters.VirtualScreenLeft,
                SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth - width);
            Top = Ui.Clamp(top, SystemParameters.VirtualScreenTop,
                SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight - height);
        }

        /// <summary>The card's size, never NaN (Width/Height stay NaN under SizeToContent).</summary>
        private (double Width, double Height) CardSize()
        {
            return (Pick(ActualWidth, Width), Pick(ActualHeight, Height));

            static double Pick(double measured, double declared)
            {
                if (double.IsFinite(measured) && measured > 0) return measured;
                if (double.IsFinite(declared) && declared > 0) return declared;
                return 0;
            }
        }

        private void UpdateBounds()
        {
            var (width, height) = CardSize();
            CardBounds = new Rect(Left, Top, width, height);
        }

        private void SavePosition()
        {
            var settings = PrayerService.Instance.Settings;
            var (width, height) = CardSize();

            if (Same(settings.WidgetLeft, Left) && Same(settings.WidgetTop, Top)
                && Same(settings.WidgetWidth, width) && Same(settings.WidgetHeight, height)) return;

            settings.WidgetLeft = Left;
            settings.WidgetTop = Top;
            if (width > 0 && height > 0)
            {
                settings.WidgetWidth = width;
                settings.WidgetHeight = height;
            }
            SettingsService.Save(settings);

            static bool Same(double? saved, double now) => Math.Abs((saved ?? double.MinValue) - now) < 0.5;
        }

        /// <summary>Pulls the card back onto the nearest real monitor (taskbar area allowed).</summary>
        private void EnsureOnScreen()
        {
            if (!IsVisible || _closing) return;

            var (width, height) = CardSize();
            if (width <= 0 || height <= 0) return;

            var screen = WindowInterop.MonitorAround(this, new Rect(Left, Top, width, height));
            double left = Ui.Clamp(Left, screen.Left, screen.Right - width);
            double top = Ui.Clamp(Top, screen.Top, screen.Bottom - height);

            if (Math.Abs(left - Left) >= 0.5) Left = left;
            if (Math.Abs(top - Top) >= 0.5) Top = top;
        }

        /// <summary>Grows and shrinks from the corner the card is parked in, not its top-left.</summary>
        private void OnSizeChanged(object sender, SizeChangedEventArgs e)
        {
            UpdateBounds();
            if (!IsVisible || _closing || e.PreviousSize.Width <= 0 || e.PreviousSize.Height <= 0) return;

            var screen = WindowInterop.MonitorAround(this, new Rect(Left, Top, e.PreviousSize.Width, e.PreviousSize.Height));
            double centreX = Left + e.PreviousSize.Width / 2;
            double centreY = Top + e.PreviousSize.Height / 2;

            if (centreX > screen.Left + screen.Width / 2) Left -= e.NewSize.Width - e.PreviousSize.Width;
            if (centreY > screen.Top + screen.Height / 2) Top -= e.NewSize.Height - e.PreviousSize.Height;

            EnsureOnScreen();
        }

        private void OnLocationChanged(object? sender, EventArgs e)
        {
            UpdateBounds();
            if (!IsLoaded || _closing) return;
            _positionSave.Start();
        }

        // ── Pin ────────────────────────────────────────────────────────────────

        public void SyncPinState()
        {
            bool pinned = PrayerService.Instance.Settings.WidgetPinned;

            MenuPin.IsChecked = pinned;
            UpdatePinVisual();

            if (pinned && IsVisible)
            {
                _yielding = false;
                ReassertTopmost();
                _topmostReassert.Start();
            }
            else
            {
                _topmostReassert.Stop();
                _yielding = false;

                // Only on the way out of pinned: HWND_NOTOPMOST also lifts the window above every
                // normal window, and this runs on every settings change.
                if (_appliedPin != false)
                {
                    WindowInterop.SetTopmost(this, false);
                    if (IsVisible) WindowInterop.RaiseWithoutActivating(this);
                }
            }

            _appliedPin = pinned;
        }

        /// <summary>Keeps a pinned card on top, except over a full-screen video or game.</summary>
        private void ReassertTopmost()
        {
            if (WindowInterop.IsFullScreenAppActive())
            {
                if (_yielding) return;
                _yielding = true;
                WindowInterop.SendToBack(this);
                return;
            }

            _yielding = false;
            WindowInterop.SetTopmost(this, true);
        }

        private void Pin_Click(object sender, RoutedEventArgs e) => TogglePin();
        private void MenuPin_Click(object sender, RoutedEventArgs e) => TogglePin();

        private void TogglePin()
        {
            var settings = PrayerService.Instance.Settings.Clone();
            settings.WidgetPinned = !settings.WidgetPinned;
            PrayerService.Instance.ApplySettings(settings);

            SyncPinState();
            App.Host.RefreshMainSettings();
        }

        private void UpdatePinVisual()
        {
            bool pinned = PrayerService.Instance.Settings.WidgetPinned;
            PinIcon.Symbol = pinned ? SymbolRegular.Pin24 : SymbolRegular.PinOff24;
            PinIcon.Filled = pinned;
            PinIcon.Foreground = pinned ? AppearanceService.GoldBrush : Ui.Theme(this, "TextFillColorSecondaryBrush");
            PinButton.ToolTip = Localization.T(pinned ? "S_StopKeepAbove" : "S_KeepAbove");
        }

        // ── Interaction ────────────────────────────────────────────────────────

        private void Card_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ClickCount == 2)
            {
                App.Host.ToggleMain();
                e.Handled = true;
                return;
            }

            try { DragMove(); }
            catch { /* released before the drag started */ }
        }

        private void Expand_Click(object sender, RoutedEventArgs e) => App.Host.ToggleMain();

        private void MenuOpen_Click(object sender, RoutedEventArgs e) => App.Host.ShowMain(MainView.Today);
        private void MenuTasbih_Click(object sender, RoutedEventArgs e) => App.Host.ShowMain(MainView.Tasbih);
        private void MenuQuran_Click(object sender, RoutedEventArgs e) => App.Host.ShowMain(MainView.Quran);
        private void MenuSettings_Click(object sender, RoutedEventArgs e) => App.Host.ShowMain(MainView.Settings);
        private void MenuHide_Click(object sender, RoutedEventArgs e) => App.Host.HideWidget();
        private void MenuQuit_Click(object sender, RoutedEventArgs e) => App.Host.Quit();
        private void MenuRefresh_Click(object sender, RoutedEventArgs e) => _ = PrayerService.Instance.ForceRefreshAsync();
        private void MenuStopAdhan_Click(object sender, RoutedEventArgs e) => App.Host.StopAdhan();
        private void MenuPauseHour_Click(object sender, RoutedEventArgs e) => App.Host.PauseAlerts(TimeSpan.FromHours(1));
        private void MenuPauseTomorrow_Click(object sender, RoutedEventArgs e) => App.Host.PauseAlerts(null);
        private void MenuResume_Click(object sender, RoutedEventArgs e) => App.Host.ResumeAlerts();

        private void CompactRoot_ContextMenuOpening(object sender, System.Windows.Controls.ContextMenuEventArgs e)
        {
            bool paused = PrayerService.Instance.Settings.AlertsPaused;
            MenuPause.Visibility = paused ? Visibility.Collapsed : Visibility.Visible;
            MenuResume.Visibility = paused ? Visibility.Visible : Visibility.Collapsed;

            var playing = AdhanSoundService.IsPlaying ? Visibility.Visible : Visibility.Collapsed;
            MenuStopAdhan.Visibility = playing;

            var reciting = QuranPlayer.IsActive ? Visibility.Visible : Visibility.Collapsed;
            MenuRecitationToggle.Visibility = reciting;
            MenuRecitationStop.Visibility = reciting;
            MenuRecitationToggle.Header = Localization.T(QuranPlayer.IsPlaying ? "S_PauseRecitation" : "S_ResumeRecitation");

            MenuStopAdhanSeparator.Visibility = AdhanSoundService.IsPlaying || QuranPlayer.IsActive
                ? Visibility.Visible : Visibility.Collapsed;
        }

        // ── Recitation ─────────────────────────────────────────────────────────

        /// <summary>
        /// The row under the countdown while a surah is playing or paused. Pause keeps it (with a
        /// play button to carry on); Stop ends the session and the row folds away.
        /// </summary>
        private void UpdateRecitation()
        {
            bool active = QuranPlayer.IsActive;
            RecitationRow.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
            if (!active) return;

            bool playing = QuranPlayer.IsPlaying;
            var gold = AppearanceService.GoldBrush;

            RecitationText.Text = QuranPlayer.IsLoading && playing
                ? $"{QuranPlayer.SurahName} · …"
                : $"{QuranPlayer.SurahName} · {QuranPlayer.CurrentAyah}";
            RecitationText.Opacity = playing ? 1 : 0.6;
            RecitationIcon.Foreground = playing ? gold : Ui.Theme(this, "TextFillColorSecondaryBrush");
            RecitationText.MaxWidth = PrayerService.Instance.Settings.WidgetLayout == "Countdown" ? 70 : 150;

            RecitationPlayIcon.Symbol = playing ? SymbolRegular.Pause24 : SymbolRegular.Play24;
            RecitationPlayButton.ToolTip = Localization.T(playing ? "S_PauseRecitation" : "S_ResumeRecitation");
        }

        private void RecitationToggle_Click(object sender, RoutedEventArgs e) => QuranPlayer.Toggle();
        private void RecitationStop_Click(object sender, RoutedEventArgs e) => QuranPlayer.Stop();
        private void MenuRecitationToggle_Click(object sender, RoutedEventArgs e) => QuranPlayer.Toggle();
        private void MenuRecitationStop_Click(object sender, RoutedEventArgs e) => QuranPlayer.Stop();

        private void RecitationTitle_Click(object sender, RoutedEventArgs e)
        {
            if (QuranPlayer.IsActive) App.Host.ShowQuranAt(QuranPlayer.Surah, QuranPlayer.CurrentAyah);
        }

        // ── Appearance ─────────────────────────────────────────────────────────

        public void ApplyPreferences()
        {
            var settings = PrayerService.Instance.Settings;
            SyncPinState();
            ApplyAppearance(settings);

            // Both carry the clock format and are cached against their last value.
            _lastSubLine = "";
            _lastCountdown = "";
            OnTick(PrayerService.Instance.Snapshot);
        }

        private void ApplyAppearance(AppSettings settings)
        {
            bool countdownOnly = settings.WidgetLayout == "Countdown";
            bool compact = settings.WidgetLayout == "Compact";

            LabelStack.Visibility = countdownOnly ? Visibility.Collapsed : Visibility.Visible;
            LabelColumn.Width = countdownOnly ? new GridLength(0) : new GridLength(100);
            SubLineRow.Visibility = compact || countdownOnly ? Visibility.Collapsed : Visibility.Visible;

            Actions.Visibility = settings.WidgetShowActions ? Visibility.Visible : Visibility.Collapsed;

            MainRow.Margin = countdownOnly
                ? new Thickness(13, 7, settings.WidgetShowActions ? 6 : 13, 7)
                : new Thickness(13, 8, settings.WidgetShowActions ? 6 : 13, 8);

            UpdateRecitation();

            double scale = settings.WidgetScale();
            ContentScale.ScaleX = ContentScale.ScaleY = scale;
        }

        // ── Data ───────────────────────────────────────────────────────────────

        private void OnDataChanged()
        {
            var service = PrayerService.Instance;
            var caveat = Caveat(service);

            var tooltip = service.Status switch
            {
                DataStatus.Live or DataStatus.Cached =>
                    $"{service.Settings.LocationLabel()} · {service.Timetable?.ProviderName}",
                DataStatus.Unavailable => Localization.T("S_TooltipNoTimes"),
                _ => Localization.T("S_TooltipLoading")
            };

            if (caveat.Length > 0) tooltip += $"\n{caveat}";

            var paused = PrayerService.PausedLabel();
            if (paused.Length > 0) tooltip += "\n" + paused;

            CompactRoot.ToolTip = tooltip;
            StatusIcon.Visibility = caveat.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            PausedIcon.Visibility = paused.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

            UpdateSubLine(service);
        }

        private static readonly TimeSpan StaleAfter = TimeSpan.FromDays(1);

        /// <summary>
        /// Why the times deserve a second look, or "": a mosque is chosen but the times shown are
        /// calculated because it couldn't be reached, or nothing has refreshed for a day.
        /// </summary>
        private static string Caveat(PrayerService service)
        {
            var timetable = service.Timetable;
            if (timetable == null || service.Status is DataStatus.Loading or DataStatus.Unavailable) return "";

            if (service.Settings.HasMosque && timetable.ProviderName != "Mawaqit")
                return Localization.T("S_TooltipCalculated", service.Settings.LocationLabel());

            if (service.Status == DataStatus.Cached && DateTime.Now - timetable.FetchedAt > StaleAfter)
                return Localization.T("S_TooltipStale");

            return "";
        }

        private void OnTick(PrayerSnapshot snapshot)
        {
            var service = PrayerService.Instance;

            if (!snapshot.HasData)
            {
                Ui.SetText(ref _lastName, "—", t => PrayerName.Text = t);
                Ui.SetText(ref _lastCountdown, "--:--", t => Countdown.Text = t);
                SetImminent(false);
            }
            else if (snapshot.AwaitingIqamah)
            {
                // Between adhan and iqamah, the congregation is what the user is waiting for.
                Ui.SetText(ref _lastName, Localization.T("S_IqamahOf", Localization.Prayer(snapshot.IqamahPrayer)),
                    t => PrayerName.Text = t);
                Ui.SetText(ref _lastCountdown, PrayerService.FormatCountdown(snapshot.IqamahRemaining),
                    t => Countdown.Text = t);
                SetImminent(PrayerService.IsImminent(snapshot.IqamahRemaining));
            }
            else
            {
                Ui.SetText(ref _lastName, Localization.Prayer(snapshot.NextName), t => PrayerName.Text = t);
                Ui.SetText(ref _lastCountdown, PrayerService.FormatCountdown(snapshot.Remaining),
                    t => Countdown.Text = t);
                SetImminent(PrayerService.IsImminent(snapshot.Remaining));
            }

            UpdateSubLine(service, snapshot);
        }

        /// <summary>Under a minute the countdown turns critical.</summary>
        private void SetImminent(bool imminent, bool force = false)
        {
            if (imminent == _imminent && !force) return;
            _imminent = imminent;
            Countdown.Foreground = imminent ? Ui.Theme(this, "SystemFillColorCriticalBrush") : _goldBrush;
        }

        private void UpdateSubLine(PrayerService service, PrayerSnapshot? snapshot = null)
        {
            snapshot ??= service.Snapshot;

            string text;
            if (!snapshot.HasData)
            {
                text = service.Status == DataStatus.Loading
                    ? Localization.T("S_Loading")
                    : Localization.T("S_CantReach", PrayerService.ProviderLabel());
            }
            else if (snapshot.AwaitingIqamah)
            {
                text = Localization.T("S_Iqamah",
                    PrayerService.FormatClock(snapshot.IqamahTimeRaw, service.Settings.Is24Hour));
            }
            else
            {
                text = PrayerService.FormatClock(snapshot.NextTimeRaw, service.Settings.Is24Hour);
            }

            Ui.SetText(ref _lastSubLine, text, t => SubLine.Text = t);
        }
    }
}
