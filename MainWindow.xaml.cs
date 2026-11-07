using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using GoPray.Models;
using GoPray.Services;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;
using Button = System.Windows.Controls.Button;
using Clipboard = System.Windows.Clipboard;
using TextBox = Wpf.Ui.Controls.TextBox;

namespace GoPray
{
    /// <summary>Row model for the day's timetable; theme brushes are resolved once per rebuild.</summary>
    public sealed class PrayerRowView
    {
        public string Name { get; init; } = "";
        /// <summary>The Arabic name beside it; empty when the interface is already Arabic.</summary>
        public string ArabicName { get; init; } = "";
        public string Time { get; init; } = "";
        /// <summary>
        /// The highlighted row's second line: its iqamah and how long until it, e.g.
        /// "Iqamah 12:18 · in 18 min". Every other row is a single line — a prayer that has passed
        /// has no use for its congregation time, and later ones get theirs when they come up.
        /// </summary>
        public string Detail { get; init; } = "";
        public Brush RowBackground { get; init; } = Brushes.Transparent;
        public Brush Foreground { get; init; } = Brushes.Gray;
        public Brush ArabicForeground { get; init; } = Brushes.Gray;
        public FontWeight Weight { get; init; } = FontWeights.Normal;
        public Visibility MarkerVisibility { get; init; } = Visibility.Collapsed;
        public Visibility DetailVisibility =>
            string.IsNullOrEmpty(Detail) ? Visibility.Collapsed : Visibility.Visible;
        public Visibility ArabicVisibility =>
            string.IsNullOrEmpty(ArabicName) ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>Presentation wrapper around a <see cref="LocationResult"/>.</summary>
    public sealed class LocationResultRow
    {
        public LocationResultRow(LocationResult result) => Result = result;

        public LocationResult Result { get; }
        public string Title => Result.Title;
        public string Subtitle => Result.Subtitle;
        public Visibility MosqueIconVisibility => Result.IsMosque ? Visibility.Visible : Visibility.Collapsed;
        public Visibility CityIconVisibility => Result.IsMosque ? Visibility.Collapsed : Visibility.Visible;
        public Visibility SubtitleVisibility =>
            string.IsNullOrWhiteSpace(Result.Subtitle) ? Visibility.Collapsed : Visibility.Visible;

        /// <summary>What a screen reader announces for the row. Without this it reads the type
        /// name — every result in the list came out as "GoPray.LocationResultRow".</summary>
        public override string ToString() =>
            string.IsNullOrWhiteSpace(Subtitle) ? Title : $"{Title}, {Subtitle}";
    }

    /// <summary>
    /// Everything outside the widget and the adhan card: timetable, tasbih, Quran, settings and
    /// the first-run picker. An ordinary, focusable window while it is showing.
    /// </summary>
    public partial class MainWindow : FluentWindow
    {
        private static readonly TimeSpan SearchDebounce = TimeSpan.FromMilliseconds(350);

        private readonly DispatcherTimer _positionSave = new() { Interval = TimeSpan.FromMilliseconds(500) };
        private readonly DispatcherTimer _searchDebounceTimer = new() { Interval = SearchDebounce };
        private readonly DispatcherTimer _settingsCommitDebounce = new() { Interval = TimeSpan.FromMilliseconds(250) };

        private CancellationTokenSource? _searchCts;
        private TextBox? _pendingSearchSource;
        private LocationResult? _onboardingChoice;
        private SearchMode _searchMode = SearchMode.Mosques;
        private bool _capturingHotkey;
        private string _listSignature = "";
        private bool _suppressSettingEvents;
        private bool _appExiting;
        private bool _subscribed;
        /// <summary>Days ahead of today the timetable shows; back to 0 on every open.</summary>
        private int _dayOffset;

        private Views.TasbihView? _tasbih;
        private Views.QuranView? _quran;

        /// <summary>Raised once the window has finished hiding.</summary>
        public event Action? Hidden;

        public MainWindow()
        {
            InitializeComponent();

            _positionSave.Tick += (_, _) => { _positionSave.Stop(); SavePosition(); };
            _searchDebounceTimer.Tick += async (_, _) => { _searchDebounceTimer.Stop(); await RunSearchAsync(); };
            _settingsCommitDebounce.Tick += (_, _) => CommitSettings();

            Loaded += OnLoaded;
            Closing += OnClosing;
            LocationChanged += OnLocationChanged;

            // Only strings built in code need redrawing on a language switch.
            Localization.Changed += OnLanguageChanged;

            // Tunnelling, so shortcut capture sees keys before the focused control acts on them.
            PreviewKeyDown += OnPreviewKeyDownForHotkey;
            KeyDown += OnShortcutKeyDown;
        }

        private void OnLanguageChanged()
        {
            _listSignature = "";
            BuildPrayerAlertRows();
            UpdateDayNavIcons();
            OnDataChanged();
            RebuildList(PrayerService.Instance.Snapshot);
        }

        // ── Lifetime ───────────────────────────────────────────────────────────

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            AppearanceService.Register(this);

            if (!_subscribed)
            {
                _subscribed = true;
                ApplicationThemeManager.Changed += OnThemeChanged;
                PrayerService.Instance.Changed += OnDataChanged;
                PrayerService.Instance.Ticked += OnTick;
            }

            UpdateDayNavIcons();
            OnDataChanged();
            RebuildList(PrayerService.Instance.Snapshot);
        }

        /// <summary>First run: arranged before Show so the picker's first frame is already right.</summary>
        public void ShowOnboarding()
        {
            Navigate(MainView.Onboarding);
            ShowAt(MainView.Onboarding);
            FocusOnboardingSearch();
        }

        /// <summary>Takes focus and puts the caret in the search box.</summary>
        private void FocusOnboardingSearch()
        {
            WindowInterop.SetActivatable(this, true);
            Activate();
            WindowInterop.Foreground(this);

            Dispatcher.BeginInvoke(() =>
            {
                OnboardingSearchBox.Focus();
                Keyboard.Focus(OnboardingSearchBox);
            }, DispatcherPriority.Input);
        }

        /// <summary>Close just hides, except during onboarding, where it quits.</summary>
        private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
        {
            if (_appExiting) return;

            e.Cancel = true;
            if (!PrayerService.Instance.Settings.OnboardingComplete) { App.Host.Quit(); return; }

            Dismiss();
        }

        /// <summary>Lets the window really close when the app quits.</summary>
        public void PrepareForShutdown()
        {
            _appExiting = true;
            _positionSave.Stop();
            if (_settingsCommitDebounce.IsEnabled) CommitSettings();
            if (SettingsService.Suspended) return;
            SavePosition();
        }

        /// <summary>
        /// Closes the window for good and unhooks it from everything static, so the whole visual
        /// tree can be collected. The app builds a fresh one on the next open.
        /// </summary>
        public void Release()
        {
            _appExiting = true;
            _positionSave.Stop();
            _searchDebounceTimer.Stop();
            if (_settingsCommitDebounce.IsEnabled) CommitSettings();
            _searchCts?.Cancel();

            Localization.Changed -= OnLanguageChanged;
            if (_subscribed)
            {
                ApplicationThemeManager.Changed -= OnThemeChanged;
                PrayerService.Instance.Changed -= OnDataChanged;
                PrayerService.Instance.Ticked -= OnTick;
            }
            _tasbih?.Detach();
            _quran?.Detach();

            Close();
        }

        private void OnThemeChanged(ApplicationTheme theme, Color accent)
        {
            AppearanceService.Register(this);

            // The rows cache brushes resolved from the old theme.
            UpdateDayHeader();
            _listSignature = "";
            RebuildList(PrayerService.Instance.Snapshot);
        }

        // ── Show / hide ────────────────────────────────────────────────────────

        /// <summary>Brings the window up on the given page.</summary>
        public void ShowAt(MainView view)
        {
            bool wasHidden = !IsVisible;

            if (wasHidden)
            {
                if (PrayerService.Instance.Settings.OnboardingComplete) LoadSettingsControls();

                if (_dayOffset != 0)
                {
                    _dayOffset = 0;
                    UpdateDayHeader();
                    _listSignature = "";
                    RebuildList(PrayerService.Instance.Snapshot);
                }
            }

            Navigate(view);

            if (wasHidden)
            {
                PlaceWindow();
                Show();
                PlayEntry();
            }

            Activate();
            WindowInterop.Foreground(this);
        }

        /// <summary>Hides the window; the app releases it later if it stays closed.</summary>
        public void Dismiss()
        {
            if (!IsVisible || _dismissing) return;
            _dismissing = true;
            SavePosition();

            if (!PrayerService.Instance.Settings.AnimationsEnabled) { FinishDismiss(); return; }

            bool finished = false;
            void Finish() { if (finished) return; finished = true; FinishDismiss(); }

            var fade = new DoubleAnimation(ExpandedRoot.Opacity, 0, TimeSpan.FromMilliseconds(170));
            fade.Completed += (_, _) => Finish();

            ExpandedShift.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(0, 14, TimeSpan.FromMilliseconds(170))
                { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn } });
            ExpandedRoot.BeginAnimation(OpacityProperty, fade);

            // Guarantees _dismissing always clears, so a dropped Completed callback can never
            // permanently wedge the open/close toggle.
            Ui.RunAfter(TimeSpan.FromMilliseconds(400), Finish);
        }

        private void FinishDismiss()
        {
            _dismissing = false;
            Hide();
            Hidden?.Invoke();
        }

        private bool _dismissing;

        private void PlayEntry()
        {
            if (!PrayerService.Instance.Settings.AnimationsEnabled)
            {
                ExpandedRoot.Opacity = 1;
                ExpandedShift.Y = 0;
                return;
            }

            ExpandedRoot.Opacity = 0;
            ExpandedRoot.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(220)));
            ExpandedShift.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(14, 0, TimeSpan.FromMilliseconds(300))
                { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
        }

        // ── Position ───────────────────────────────────────────────────────────

        /// <summary>Above the widget by default; otherwise wherever it was last dragged.</summary>
        private void PlaceWindow()
        {
            var settings = PrayerService.Instance.Settings;

            var (width, height) = WindowSize();

            // The widget's monitor, not the primary one.
            var card = App.Host.WidgetBounds;

            var work = WindowInterop.WorkAreaAround(App.Host.WidgetWindow ?? (Window)this,
                Ui.IsPlaced(card) ? card : new Rect(Left, Top, width, height));

            if (!Ui.IsPlaced(card))
            {
                Left = work.Left + (work.Width - width) / 2;
                Top = work.Top + (work.Height - height) / 2;
            }
            else if (!settings.MainFollowsWidget && settings.MainLeft is { } savedLeft && settings.MainTop is { } savedTop)
            {
                Left = savedLeft;
                Top = savedTop;
            }
            else
            {
                Left = card.Left + card.Width / 2 - width / 2;
                Top = card.Top - height - 10;

                // Not enough headroom above the widget: drop below it instead.
                if (Top < work.Top) Top = Math.Min(card.Bottom + 10, work.Bottom - height);
            }

            Left = Ui.Clamp(Left, work.Left + 4, Math.Max(work.Left + 4, work.Right - width - 4));
            Top = Ui.Clamp(Top, work.Top + 4, Math.Max(work.Top + 4, work.Bottom - height - 4));
        }

        /// <summary>Largest of measured, declared and minimum size — the one Windows will actually use.</summary>
        private (double Width, double Height) WindowSize()
        {
            static double Pick(double actual, double declared, double min)
                => Math.Max(double.IsFinite(actual) && actual > 0 ? actual
                          : double.IsFinite(declared) ? declared : 0,
                            double.IsFinite(min) ? min : 0);

            return (Pick(ActualWidth, Width, MinWidth), Pick(ActualHeight, Height, MinHeight));
        }

        private void SavePosition()
        {
            var settings = PrayerService.Instance.Settings;
            if (settings.MainFollowsWidget) return;
            if (settings.MainLeft == Left && settings.MainTop == Top) return;

            settings.MainLeft = Left;
            settings.MainTop = Top;
            SettingsService.Save(settings);
        }

        private void OnLocationChanged(object? sender, EventArgs e)
        {
            if (!IsLoaded || _dismissing) return;
            _positionSave.Start();
        }

        /// <summary>Re-anchors after a size or DPI change.</summary>
        private void Window_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (IsLoaded && IsVisible && !_dismissing) PlaceWindow();
        }

        // ── Interaction ────────────────────────────────────────────────────────

        private void ExpandedHeader_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            try { DragMove(); }
            catch { /* mouse released before the drag loop started */ }
        }

        private void ExpandedClose_Click(object sender, RoutedEventArgs e) => Close();

        // ── Data ───────────────────────────────────────────────────────────────

        private void OnDataChanged()
        {
            var service = PrayerService.Instance;

            var location = service.Settings.LocationLabel();
            LocationText.Text = location;
            UpdateDayHeader();
            UpdatePausedBanner();

            // Arabic mosque names get the Naskh face; Latin names keep the UI font.
            bool arabic = location.Any(c => c >= '؀' && c <= 'ۿ');
            LocationText.FontFamily = arabic
                ? new FontFamily("Sakkal Majalla, Segoe UI")
                : (FontFamily)FindResource("S_FontFamily");
            LocationText.FontSize = arabic ? 24 : 18;

            // Only a real absence of times gets a banner; cached times are still correct.
            bool unavailable = service.Status == DataStatus.Unavailable;
            StatusBar.IsOpen = unavailable;
            if (unavailable)
            {
                StatusBar.Title = Localization.T("S_NoTimesTitle");
                StatusBar.Message = Localization.T("S_NoTimesMessage", PrayerService.ProviderLabel());
            }

            UpdateDiscordRows();

            _suppressSettingEvents = true;
            PinToggle.IsChecked = service.Settings.WidgetPinned;
            _suppressSettingEvents = false;

            _listSignature = "";
            RebuildList(service.Snapshot);
            UpdateSourceSummary();
            FitToday();
        }

        /// <summary>Cheap: RebuildList returns early unless the minute or the prayer changed.</summary>
        private void OnTick(PrayerSnapshot snapshot)
        {
            if (IsVisible) RebuildList(snapshot);
        }

        // ── Navigation ─────────────────────────────────────────────────────────

        public void Navigate(MainView view)
        {
            // Onboarding owns the window until it is finished.
            if (!PrayerService.Instance.Settings.OnboardingComplete) view = MainView.Onboarding;

            TodayView.Visibility = view == MainView.Today ? Visibility.Visible : Visibility.Collapsed;
            SettingsView.Visibility = view == MainView.Settings ? Visibility.Visible : Visibility.Collapsed;
            OnboardingView.Visibility = view == MainView.Onboarding ? Visibility.Visible : Visibility.Collapsed;

            if (view == MainView.Tasbih) Tasbih.Visibility = Visibility.Visible;
            else if (_tasbih != null) _tasbih.Visibility = Visibility.Collapsed;
            if (view == MainView.Quran) Quran.Visibility = Visibility.Visible;
            else if (_quran != null) _quran.Visibility = Visibility.Collapsed;

            SizeFor(view);

            if (view == MainView.Settings && IsLoaded) LoadSettingsControls();
            if (view == MainView.Onboarding) PreselectClockFormat();
            if (view == MainView.Onboarding && IsLoaded) OnboardingSearchBox.Focus();

            if (view == MainView.Today) FitToday();

            FadeInView(view switch
            {
                MainView.Settings => SettingsView,
                MainView.Onboarding => OnboardingView,
                MainView.Tasbih => Tasbih,
                MainView.Quran => Quran,
                _ => TodayView
            });
        }

        private Views.TasbihView Tasbih
        {
            get
            {
                if (_tasbih != null) return _tasbih;
                _tasbih = new Views.TasbihView();
                _tasbih.BackRequested += () => Navigate(MainView.Today);
                FeatureHost.Children.Add(_tasbih);
                return _tasbih;
            }
        }

        private Views.QuranView Quran
        {
            get
            {
                if (_quran != null) return _quran;
                _quran = new Views.QuranView();
                _quran.BackRequested += () => Navigate(MainView.Today);
                FeatureHost.Children.Add(_quran);
                return _quran;
            }
        }

        public void OpenQuran(int surah, int ayah) => _ = Quran.OpenSurahAsync(surah, ayah);

        private const double DefaultWidth = 360;
        private const double QuranWidth = 440;

        /// <summary>The Quran gets a taller, wider page; everything else the default size.</summary>
        private void SizeFor(MainView view)
        {
            if (view == MainView.Quran)
            {
                var work = WindowInterop.WorkAreaAround(this, new Rect(Left, Top, Width, Height));
                Width = QuranWidth;
                Height = Math.Max(DefaultHeight, Math.Min(640, work.Height - 24));
                return;
            }

            Width = DefaultWidth;
            if (view is MainView.Settings or MainView.Tasbih) Height = DefaultHeight;
        }

        private static bool IsShowing(UIElement? view) => view is { Visibility: Visibility.Visible };

        private void OpenTasbih_Click(object sender, RoutedEventArgs e) => Navigate(MainView.Tasbih);
        private void OpenQuran_Click(object sender, RoutedEventArgs e) => Navigate(MainView.Quran);

        private void FadeInView(UIElement view) =>
            Ui.FadeIn(view, IsLoaded && PrayerService.Instance.Settings.AnimationsEnabled);

        /// <summary>The countdown switch only matters while presence is on.</summary>
        private void UpdateDiscordRows() =>
            Ui.SetRowEnabled(DiscordCountdownToggle, DiscordCountdownLabel,
                PrayerService.Instance.Settings.DiscordRpcEnabled);

        private void OpenSettings_Click(object sender, RoutedEventArgs e) => Navigate(MainView.Settings);
        private void BackToToday_Click(object sender, RoutedEventArgs e) => Navigate(MainView.Today);
        private void Quit_Click(object sender, RoutedEventArgs e) => App.Host.Quit();

        /// <summary>Wipes everything and quits. Two clicks, because it can't be undone.</summary>
        private void ClearData_Click(object sender, RoutedEventArgs e)
        {
            if (ClearDataButton.Content as string != Localization.T("S_Clear"))
            {
                SettingsService.ClearAll();
                StartupService.SetEnabled(false);
                App.Host.QuitWithoutSaving();
                return;
            }

            ClearDataButton.Content = Localization.T("S_Confirm");
            ClearDataButton.Appearance = ControlAppearance.Danger;

            var reset = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
            reset.Tick += (_, _) =>
            {
                reset.Stop();
                ClearDataButton.SetResourceReference(ContentProperty, "S_Clear");
                ClearDataButton.Appearance = ControlAppearance.Secondary;
            };
            reset.Start();
        }

        private void Refresh_Click(object sender, RoutedEventArgs e) => _ = PrayerService.Instance.ForceRefreshAsync();

        // ── Today ──────────────────────────────────────────────────────────────

        /// <summary>
        /// Rebuilds the timetable when the next prayer, the clock format or the day changes.
        /// The countdown against the next prayer is minute-resolution, so a per-second rebuild
        /// would be wasted work.
        /// </summary>
        private void RebuildList(PrayerSnapshot snapshot)
        {
            var service = PrayerService.Instance;

            // A browsed day the timetable no longer reaches (a source change, a trim at midnight)
            // falls back to today rather than leaving an empty card.
            if (_dayOffset != 0 && service.Timetable?.For(DateTime.Today.AddDays(_dayOffset)) == null)
            {
                _dayOffset = 0;
                UpdateDayHeader();
            }

            var date = DateTime.Today.AddDays(_dayOffset);
            bool isToday = _dayOffset == 0;
            var data = isToday ? service.Today : service.Timetable?.For(date);
            if (data == null)
            {
                // Dropped on purpose when the source changes. Returning early here left the
                // previous location's timetable on screen under the new location's heading.
                if (PrayerList.ItemsSource != null)
                {
                    PrayerList.ItemsSource = null;
                    _listSignature = "";
                }
                return;
            }

            // One row is "current": the prayer whose congregation is still to start, or failing
            // that the next adhan. That is the only row that gets a second line.
            // Another day has no "current" prayer and nothing in it has passed yet.
            bool awaiting = isToday && snapshot.AwaitingIqamah;
            string current = !isToday ? ""
                           : awaiting ? snapshot.IqamahPrayer
                           : snapshot.NextIsTomorrow ? ""
                           : snapshot.NextName;
            var wait = awaiting ? snapshot.IqamahRemaining : snapshot.Remaining;
            int minutesLeft = isToday ? (int)Math.Ceiling(Math.Max(0, wait.TotalMinutes)) : 0;

            var signature = string.Join('|', current, awaiting, service.Settings.Is24Hour,
                service.Settings.ShowIqamah, service.Settings.ShowNightTimes, Localization.Current,
                service.Timetable?.FetchedAt.Ticks ?? 0, DateTime.Today.DayOfYear, _dayOffset, minutesLeft);

            if (signature == _listSignature) return;
            _listSignature = signature;

            var gold = AppearanceService.GoldBrush;
            var goldWash = AppearanceService.GoldWashBrush;
            var textPrimary = Ui.Theme(this, "TextFillColorPrimaryBrush");
            var textSecondary = Ui.Theme(this, "TextFillColorSecondaryBrush");
            var textTertiary = Ui.Theme(this, "TextFillColorTertiaryBrush");
            var textDisabled = Ui.Theme(this, "TextFillColorDisabledBrush");

            var now = DateTime.Now;
            var rows = new List<PrayerRowView>();

            // An Arabic interface already shows these names; printing them twice adds nothing.
            bool bilingual = Localization.Current != "ar";

            foreach (var (name, time) in data.GetAllForDay())
            {
                bool isCurrent = name == current;
                bool isPast = isToday && !isCurrent && PrayerService.IsPast(time, now);
                AddRow(name, time, isCurrent, isPast, secondary: name == "Sunrise");
            }

            // Tonight's, measured from this day's Maghrib — styled like Sunrise: times to know,
            // not prayers the countdown runs to.
            if (service.Settings.ShowNightTimes && service.NightTimes(date) is { } night)
            {
                AddRow("Midnight", PrayerService.RawClock(night.Midnight), false,
                    isToday && night.Midnight <= now, secondary: true);
                AddRow("LastThird", PrayerService.RawClock(night.LastThird), false,
                    isToday && night.LastThird <= now, secondary: true);
            }

            PrayerList.ItemsSource = rows;
            FitToday();

            void AddRow(string name, string time, bool isCurrent, bool isPast, bool secondary)
            {
                rows.Add(new PrayerRowView
                {
                    Name = Localization.Prayer(name),
                    ArabicName = bilingual ? Localization.PrayerArabic(name) : "",
                    Time = PrayerService.FormatClock(time, service.Settings.Is24Hour),
                    Detail = isCurrent ? DescribeCurrent(data, name, minutesLeft, awaiting) : "",
                    RowBackground = isCurrent ? goldWash : Brushes.Transparent,
                    Foreground = isCurrent ? gold
                               : isPast ? textDisabled
                               : secondary ? textSecondary
                               : textPrimary,
                    ArabicForeground = isCurrent ? gold
                                     : isPast ? textDisabled
                                     : textTertiary,
                    Weight = isCurrent ? FontWeights.SemiBold : FontWeights.Normal,
                    MarkerVisibility = isCurrent ? Visibility.Visible : Visibility.Collapsed
                });
            }
        }

        // ── Day browsing ───────────────────────────────────────────────────────

        /// <summary>
        /// The date line and the chevrons around it. Today reads exactly as it always has — the
        /// Hijri date alone; any other day leads with its weekday so it cannot be mistaken for
        /// today, in the accent so it is noticed at a glance.
        /// </summary>
        private void UpdateDayHeader()
        {
            var service = PrayerService.Instance;
            var date = DateTime.Today.AddDays(_dayOffset);
            int offset = Math.Clamp(service.Settings.HijriOffset, -PrayerService.MaxHijriOffset, PrayerService.MaxHijriOffset);
            var hijri = PrayerService.HijriFor(date, offset);

            if (_dayOffset == 0)
            {
                HijriText.Text = hijri;
                HijriText.ClearValue(ForegroundProperty);
                HijriText.Cursor = null;
                HijriText.ToolTip = null;
            }
            else
            {
                var day = _dayOffset == 1
                    ? Localization.T("S_DayTomorrow")
                    : date.ToString("ddd d MMM", Localization.DateCulture);
                HijriText.Text = hijri.Length > 0 ? $"{day} · {hijri}" : day;
                HijriText.Foreground = AppearanceService.GoldBrush;
                HijriText.Cursor = System.Windows.Input.Cursors.Hand;
                HijriText.SetResourceReference(ToolTipProperty, "S_BackToToday");
            }

            PrevDayButton.Visibility = _dayOffset > 0 ? Visibility.Visible : Visibility.Hidden;
            NextDayButton.Visibility = service.Timetable?.For(date.AddDays(1)) != null
                ? Visibility.Visible
                : Visibility.Hidden;
        }

        /// <summary>Moves the timetable by <paramref name="delta"/> days, within what is cached.</summary>
        private void StepDay(int delta)
        {
            int target = Math.Max(0, _dayOffset + delta);
            if (target == _dayOffset) return;
            if (target != 0 && PrayerService.Instance.Timetable?.For(DateTime.Today.AddDays(target)) == null) return;

            _dayOffset = target;
            UpdateDayHeader();
            _listSignature = "";
            RebuildList(PrayerService.Instance.Snapshot);
            Ui.FadeIn(PrayerCard, PrayerService.Instance.Settings.AnimationsEnabled);
        }

        private void PrevDay_Click(object sender, RoutedEventArgs e) => StepDay(-1);
        private void NextDay_Click(object sender, RoutedEventArgs e) => StepDay(1);
        private void DayLabel_Click(object sender, MouseButtonEventArgs e) => StepDay(-_dayOffset);

        /// <summary>
        /// Icon glyphs are not mirrored by a right-to-left layout, only their positions are. In
        /// Arabic the "previous" button sits on the right, and has to point right to say so.
        /// </summary>
        private void UpdateDayNavIcons()
        {
            bool rtl = FlowDirection == System.Windows.FlowDirection.RightToLeft;
            PrevDayIcon.Symbol = rtl ? SymbolRegular.ChevronRight24 : SymbolRegular.ChevronLeft24;
            NextDayIcon.Symbol = rtl ? SymbolRegular.ChevronLeft24 : SymbolRegular.ChevronRight24;
        }

        private void FitToday() => FitView(TodayView);

        /// <summary>
        /// Grows the window to fit a page that outgrows the default height — the timetable on a
        /// Friday with Jumu'ah, the night times or the pause banner; the support page — and never
        /// shrinks it below that default, which the settings page is laid out for. Settings
        /// scrolls instead, so it is never fitted.
        /// </summary>
        private void FitView(FrameworkElement view)
        {
            if (view.Visibility != Visibility.Visible) return;

            Dispatcher.BeginInvoke(() =>
            {
                double width = ActualWidth > 0 ? ActualWidth : Width;
                view.Measure(new Size(width, double.PositiveInfinity));
                double needed = Math.Ceiling(view.DesiredSize.Height + ExpandedHeaderHeight);
                double target = Math.Max(DefaultHeight, needed);

                if (Math.Abs(Height - target) >= 1) Height = target;
            }, DispatcherPriority.Loaded);
        }

        private const double DefaultHeight = 420;
        /// <summary>The close-button header above the views.</summary>
        private const double ExpandedHeaderHeight = 32;

        // ── Paused alerts ──────────────────────────────────────────────────────

        private void UpdatePausedBanner()
        {
            var label = PrayerService.PausedLabel();
            PausedBanner.Visibility = label.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            PausedText.Text = label;
        }

        private void ResumeAlerts_Click(object sender, RoutedEventArgs e) => App.Host.ResumeAlerts();

        // ── Copy ───────────────────────────────────────────────────────────────

        /// <summary>
        /// The day on screen as plain text: heading, date, one line per time. The clock's
        /// direction marks are stripped — they keep "5:30 PM" in order inside an Arabic layout, but
        /// pasted into a chat they arrive as stray boxes.
        /// </summary>
        private async void CopyTimes_Click(object sender, RoutedEventArgs e)
        {
            var service = PrayerService.Instance;
            var settings = service.Settings;
            var date = DateTime.Today.AddDays(_dayOffset);
            var data = service.Timetable?.For(date);
            if (data == null) return;

            var text = new System.Text.StringBuilder();
            text.AppendLine(settings.LocationLabel());

            int offset = Math.Clamp(settings.HijriOffset, -PrayerService.MaxHijriOffset, PrayerService.MaxHijriOffset);
            var hijri = PrayerService.HijriFor(date, offset);
            var gregorian = date.ToString("dddd d MMMM yyyy", Localization.DateCulture);
            text.AppendLine(hijri.Length > 0 ? $"{gregorian} · {hijri}" : gregorian);
            text.AppendLine();

            foreach (var (name, time) in data.GetAllForDay())
            {
                var line = $"{Localization.Prayer(name)}: {PrayerService.FormatClock(time, settings.Is24Hour)}";
                var iqamah = settings.ShowIqamah ? data.IqamahFor(name) : "";
                if (iqamah.Length > 0)
                    line += $" ({Localization.T("S_Iqamah", PrayerService.FormatClock(iqamah, settings.Is24Hour))})";
                text.AppendLine(line);
            }

            if (settings.ShowNightTimes && service.NightTimes(date) is { } night)
            {
                text.AppendLine($"{Localization.Prayer("Midnight")}: {PrayerService.FormatClock(PrayerService.RawClock(night.Midnight), settings.Is24Hour)}");
                text.AppendLine($"{Localization.Prayer("LastThird")}: {PrayerService.FormatClock(PrayerService.RawClock(night.LastThird), settings.Is24Hour)}");
            }

            if (!await TrySetClipboardAsync(text.ToString().TrimEnd().Replace("⁦", "").Replace("⁩", "")))
                return;

            try
            {
                CopyIcon.Symbol = SymbolRegular.Checkmark24;
                CopyButton.ToolTip = Localization.T("S_Copied");
                Ui.RunAfter(TimeSpan.FromSeconds(1.5), () =>
                {
                    CopyIcon.Symbol = SymbolRegular.Copy24;
                    CopyButton.SetResourceReference(ToolTipProperty, "S_CopyTimes");
                });
            }
            catch (Exception ex) { App.LogError(ex); }
        }

        /// <summary>
        /// The clipboard is a single system-wide lock, and clipboard history, password managers and
        /// remote-desktop sessions all grab it briefly. WPF throws CLIPBRD_E_CANT_OPEN the moment it
        /// finds the lock taken, so a copy that happened to land in someone else's few milliseconds
        /// silently did nothing. A handful of short retries rides that out.
        /// </summary>
        private static async System.Threading.Tasks.Task<bool> TrySetClipboardAsync(string text)
        {
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    Clipboard.SetDataObject(text, copy: true);
                    return true;
                }
                catch (System.Runtime.InteropServices.COMException) when (attempt < 5)
                {
                    await System.Threading.Tasks.Task.Delay(60);
                }
                catch (Exception ex)
                {
                    App.LogError(ex);
                    return false;
                }
            }
        }

        // ── Keyboard ───────────────────────────────────────────────────────────

        /// <summary>
        /// Esc steps back (support → settings → today → closed), F5 refreshes, Ctrl+, opens
        /// settings, and the arrows and Home browse days. The arrows follow the reading direction:
        /// in Arabic, left is the next day.
        /// </summary>
        private void OnShortcutKeyDown(object sender, KeyEventArgs e)
        {
            if (_capturingHotkey || !PrayerService.Instance.Settings.OnboardingComplete) return;

            var key = e.Key == Key.System ? e.SystemKey : e.Key;
            var modifiers = Keyboard.Modifiers;
            bool typing = Keyboard.FocusedElement is System.Windows.Controls.Primitives.TextBoxBase;
            bool onToday = TodayView.Visibility == Visibility.Visible;

            switch (key)
            {
                case Key.Escape when modifiers == ModifierKeys.None:
                    // A search in progress is cleared first; Esc again leaves.
                    if (Keyboard.FocusedElement is System.Windows.Controls.TextBox { Text.Length: > 0 } box)
                        box.Text = "";
                    else if (IsShowing(_quran))
                        _quran!.GoBack();
                    else if (IsShowing(_tasbih))
                        Navigate(MainView.Today);
                    else if (SettingsView.Visibility == Visibility.Visible)
                        Navigate(MainView.Today);
                    else
                        Dismiss();
                    break;

                case Key.F5:
                    _ = PrayerService.Instance.ForceRefreshAsync();
                    break;

                case Key.OemComma when modifiers == ModifierKeys.Control:
                    Navigate(MainView.Settings);
                    break;

                case Key.Left or Key.Right when onToday && !typing && modifiers == ModifierKeys.None:
                    bool rtl = FlowDirection == System.Windows.FlowDirection.RightToLeft;
                    StepDay((key == Key.Right) != rtl ? 1 : -1);
                    break;

                case Key.Home when onToday && !typing && modifiers == ModifierKeys.None:
                    StepDay(-_dayOffset);
                    break;

                default:
                    return;
            }

            e.Handled = true;
        }

        /// <summary>
        /// The countdown sits beside whatever it counts down to. Before the adhan that is the row's
        /// own time, so it leads: "in 18 min · Iqamah 12:18". After the adhan it is the iqamah:
        /// "Iqamah 12:18 · in 4 min". Either order the other way round misreads.
        /// </summary>
        private static string DescribeCurrent(GoPrayData day, string prayer, int minutes, bool awaitingIqamah)
        {
            var settings = PrayerService.Instance.Settings;
            var iqamah = settings.ShowIqamah ? day.IqamahFor(prayer) : "";
            var countdown = Localization.Wait(minutes);
            if (iqamah.Length == 0) return countdown;

            var iqamahText = Localization.T("S_Iqamah", PrayerService.FormatClock(iqamah, settings.Is24Hour));
            return awaitingIqamah ? $"{iqamahText} · {countdown}" : $"{countdown} · {iqamahText}";
        }


        // ── Settings ───────────────────────────────────────────────────────────

        /// <summary>
        /// Re-reads settings into the controls, but only when they are actually on screen. Called
        /// when something outside this window changed a setting — the widget's own pin button, or
        /// the tray — so the two never disagree about what is switched on.
        /// </summary>
        public void ReloadSettingsIfShowing()
        {
            if (IsVisible && SettingsView.Visibility == Visibility.Visible) LoadSettingsControls();
        }

        private void LoadSettingsControls()
        {
            var settings = PrayerService.Instance.Settings;
            _suppressSettingEvents = true;

            OverlayToggle.IsChecked = settings.AdhanOverlayEnabled;
            AdhanToggle.IsChecked = settings.AdhanEnabled;
            NotifyToggle.IsChecked = settings.NotificationsEnabled;
            Clock24Toggle.IsChecked = settings.Is24Hour;
            AnimationsToggle.IsChecked = settings.AnimationsEnabled;
            WidgetToggle.IsChecked = settings.WidgetVisible;
            PinToggle.IsChecked = settings.WidgetPinned;
            FollowWidgetToggle.IsChecked = settings.MainFollowsWidget;
            StartupToggle.IsChecked = settings.StartWithWindows;
            DiscordToggle.IsChecked = settings.DiscordRpcEnabled;
            // Every switch must be loaded here: CommitSettings reads them all back.
            DiscordCountdownToggle.IsChecked = settings.DiscordRpcShowCountdown;
            VolumeSlider.Value = settings.AdhanVolume;

            SelectByTag(MethodCombo, ((int)settings.Method).ToString());

            SelectByTag(WidgetLayoutCombo, settings.WidgetLayout);
            SelectByTag(WidgetTextSizeCombo, settings.WidgetTextSize);
            WidgetActionsToggle.IsChecked = settings.WidgetShowActions;
            NightTimesToggle.IsChecked = settings.ShowNightTimes;

            SelectByTag(LanguageCombo, settings.Language);
            SelectByTag(HijriOffsetCombo, settings.HijriOffset.ToString(CultureInfo.InvariantCulture));
            IqamahToggle.IsChecked = settings.ShowIqamah;
            SelectByTag(ReminderCombo, settings.ReminderMinutesBefore.ToString(CultureInfo.InvariantCulture));
            UpdatesToggle.IsChecked = settings.CheckForUpdates;

            if (_alertSwitches.Count == 0) BuildPrayerAlertRows();
            else LoadPrayerAlertRows();

            RefreshHotkeyLabel();
            ShowUpdateResult(App.Host.LatestUpdate);

            UpdateSourceSummary();
            UpdateVolumeRowState();
            UpdatePreviewState();
            BuildSettingsRail();

            var version = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version;
            VersionText.Text = version == null
                ? "GoPray"
                : $"GoPray {version.Major}.{version.Minor}.{version.Build}";

            _suppressSettingEvents = false;
        }

        private static void SelectByTag(ComboBox combo, string tag) =>
            combo.SelectedItem = combo.Items.OfType<ComboBoxItem>()
                                            .FirstOrDefault(i => i.Tag?.ToString() == tag);

        /// <summary>
        /// The settings that matter depend on where the times come from. A Mawaqit mosque
        /// publishes its own timetable, so a calculation method would be meaningless there.
        /// </summary>
        private void UpdateSourceSummary()
        {
            var settings = PrayerService.Instance.Settings;
            bool published = settings.HasMosque;

            CurrentLocationText.Text = settings.LocationLabel();
            SourceMosqueIcon.Visibility = published ? Visibility.Visible : Visibility.Collapsed;
            SourceCityIcon.Visibility = published ? Visibility.Collapsed : Visibility.Visible;

            SourceDetailText.Text = published
                ? Localization.T("S_PublishedByMosque")
                : Localization.T("S_CalculatedFor", settings.City, settings.Country);

            MethodCard.Visibility = published ? Visibility.Collapsed : Visibility.Visible;
        }

        private void UpdateVolumeRowState()
        {
            bool on = AdhanToggle.IsChecked == true;
            VolumeRow.IsEnabled = on;
            VolumeRow.Opacity = on ? 1 : 0.4;
        }

        // ── Widget options ─────────────────────────────────────────────────────

        private void WidgetOption_Changed(object sender, RoutedEventArgs e) => CommitSettings();
        private void WidgetOption_Changed(object sender, SelectionChangedEventArgs e) => CommitSettings();

        // ── Settings sections ──────────────────────────────────────────────────

        /// <summary>Rail entries, paired with the resource key for their tooltip.</summary>
        private readonly List<(string Key, string TipKey, SymbolRegular Icon)> _settingsSections = new()
        {
            ("Location", "S_SecLocationTip", SymbolRegular.Location24),
            ("Alerts", "S_SecAlerts", SymbolRegular.Alert24),
            ("Widget", "S_SecWidget", SymbolRegular.Board24),
            ("App", "S_SecApp", SymbolRegular.Options24),
            ("About", "S_SecAboutTip", SymbolRegular.Info24)
        };

        private string _settingsSection = "Location";

        private void BuildSettingsRail()
        {
            if (SettingsRail.Children.Count > 0) { RefreshSettingsSection(); return; }

            foreach (var (key, tipKey, icon) in _settingsSections)
            {
                var button = new Wpf.Ui.Controls.Button
                {
                    Tag = key,
                    Appearance = ControlAppearance.Transparent,
                    BorderThickness = new Thickness(0),
                    CornerRadius = new CornerRadius(8),
                    Padding = new Thickness(8),
                    Margin = new Thickness(0, 0, 0, 4),
                    Icon = new SymbolIcon { Symbol = icon, FontSize = 17 }
                };

                // DynamicResource, not a resolved string: the tooltip then follows a language
                // change like every other label rather than needing the rail rebuilt.
                button.SetResourceReference(ToolTipProperty, tipKey);

                button.Click += (_, _) => { _settingsSection = key; RefreshSettingsSection(); };
                SettingsRail.Children.Add(button);
            }

            RefreshSettingsSection();
        }

        private void RefreshSettingsSection()
        {
            SectionLocation.Visibility = Show("Location");
            SectionAlerts.Visibility = Show("Alerts");
            SectionWidget.Visibility = Show("Widget");
            SectionApp.Visibility = Show("App");
            SectionAbout.Visibility = Show("About");

            foreach (var child in SettingsRail.Children)
            {
                if (child is not Wpf.Ui.Controls.Button button) continue;

                bool active = (string?)button.Tag == _settingsSection;
                button.Appearance = active ? ControlAppearance.Secondary : ControlAppearance.Transparent;
                button.Opacity = active ? 1 : 0.6;
            }

            var shown = _settingsSection switch
            {
                "Alerts" => (FrameworkElement)SectionAlerts,
                "Widget" => SectionWidget,
                "App" => SectionApp,
                "About" => SectionAbout,
                _ => SectionLocation
            };

            FadeInView(shown);

            Visibility Show(string key) =>
                _settingsSection == key ? Visibility.Visible : Visibility.Collapsed;
        }

        private void Setting_Changed(object sender, RoutedEventArgs e) => CommitSettings();
        private void MethodCombo_SelectionChanged(object sender, SelectionChangedEventArgs e) => CommitSettings();

        private void Volume_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_suppressSettingEvents) return;

            AdhanSoundService.SetVolume(e.NewValue);
            _settingsCommitDebounce.Stop();
            _settingsCommitDebounce.Start();
        }

        private void CommitSettings()
        {
            if (_suppressSettingEvents) return;
            _settingsCommitDebounce.Stop();

            var settings = PrayerService.Instance.Settings.Clone();

            settings.AdhanOverlayEnabled = OverlayToggle.IsChecked == true;
            settings.AdhanEnabled = AdhanToggle.IsChecked == true;
            settings.NotificationsEnabled = NotifyToggle.IsChecked == true;
            settings.Is24Hour = Clock24Toggle.IsChecked == true;
            settings.AnimationsEnabled = AnimationsToggle.IsChecked == true;
            settings.WidgetPinned = PinToggle.IsChecked == true;
            settings.MainFollowsWidget = FollowWidgetToggle.IsChecked == true;
            settings.StartWithWindows = StartupToggle.IsChecked == true;
            settings.DiscordRpcEnabled = DiscordToggle.IsChecked == true;

            settings.DiscordRpcShowCountdown = DiscordCountdownToggle.IsChecked == true;
            settings.AdhanVolume = VolumeSlider.Value;

            if (MethodCombo.SelectedItem is ComboBoxItem method && method.Tag is string mt && int.TryParse(mt, out var m))
                settings.Method = (CalculationMethod)m;

            settings.WidgetShowActions = WidgetActionsToggle.IsChecked == true;
            settings.ShowNightTimes = NightTimesToggle.IsChecked == true;
            settings.ShowIqamah = IqamahToggle.IsChecked == true;
            settings.CheckForUpdates = UpdatesToggle.IsChecked == true;

            if (ReminderCombo.SelectedItem is ComboBoxItem reminder && reminder.Tag is string rt
                && int.TryParse(rt, NumberStyles.None, CultureInfo.InvariantCulture, out var before))
                settings.ReminderMinutesBefore = before;

            if (HijriOffsetCombo.SelectedItem is ComboBoxItem offset && offset.Tag is string ot
                && int.TryParse(ot, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var days))
                settings.HijriOffset = days;

            foreach (var (prayer, switches) in _alertSwitches)
            {
                settings.PrayerAlerts[prayer] = new PrayerAlertSetting
                {
                    Enabled = switches.Enabled.IsChecked == true,
                    Adhan = switches.Sound.IsChecked == true
                };
            }

            if (WidgetLayoutCombo.SelectedItem is ComboBoxItem layout && layout.Tag is string lt)
                settings.WidgetLayout = lt;
            if (WidgetTextSizeCombo.SelectedItem is ComboBoxItem size && size.Tag is string zt)
                settings.WidgetTextSize = zt;

            var previous = PrayerService.Instance.Settings;
            bool discordChanged = settings.DiscordRpcEnabled != previous.DiscordRpcEnabled;
            bool startupChanged = settings.StartWithWindows != previous.StartWithWindows;
            PrayerService.Instance.ApplySettings(settings);

            if (startupChanged) StartupService.SetEnabled(settings.StartWithWindows);
            if (discordChanged) App.Host.SyncDiscord(settings.DiscordRpcEnabled);

            App.Host.ApplyWidgetPreferences();

            UpdateVolumeRowState();
            UpdatePreviewState();
            UpdateDiscordRows();

            // The Hijri line and the iqamah column are both rebuilt from settings rather than
            // from the tick, so they need an explicit nudge.
            UpdateDayHeader();
            _listSignature = "";
            RebuildList(PrayerService.Instance.Snapshot);
            FitToday();
        }

        private void WidgetToggle_Click(object sender, RoutedEventArgs e)
        {
            if (_suppressSettingEvents) return;
            App.Host.SetWidgetVisible(WidgetToggle.IsChecked == true);
        }

        /// <summary>Shows exactly what happens at prayer time, using the current settings.</summary>
        private void Preview_Click(object sender, RoutedEventArgs e)
        {
            if (_settingsCommitDebounce.IsEnabled) CommitSettings();

            var settings = PrayerService.Instance.Settings;
            var snapshot = PrayerService.Instance.Snapshot;
            var prayer = snapshot.HasData ? snapshot.NextName : "Prayer";

            if (settings.AdhanOverlayEnabled)
            {
                App.Host.PreviewReminder(prayer,
                    PrayerService.FormatClock(snapshot.NextTimeRaw, settings.Is24Hour));
            }
            else if (settings.AdhanEnabled)
            {
                if (AdhanSoundService.IsPlaying) AdhanSoundService.FadeOutAndStop();
                else AdhanSoundService.Play(settings.AdhanVolume);
            }
        }

        private void UpdatePreviewState()
        {
            var settings = PrayerService.Instance.Settings;
            PreviewButton.IsEnabled = settings.AdhanOverlayEnabled || settings.AdhanEnabled;
        }

        // ── Location search (shared by settings and onboarding) ────────────────

        private void LocationSearch_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (sender is not TextBox box) return;

            _pendingSearchSource = box;
            _searchCts?.Cancel();
            _searchDebounceTimer.Stop();

            if (box.Text.Trim().Length < 2)
            {
                ShowResults(box, new List<LocationResult>(), "");
                return;
            }

            ShowHint(box, Localization.T("S_Searching"));
            _searchDebounceTimer.Start();
        }

        private async System.Threading.Tasks.Task RunSearchAsync()
        {
            var box = _pendingSearchSource;
            if (box == null) return;

            var query = box.Text.Trim();
            if (query.Length < 2) return;

            _searchCts?.Dispose();
            _searchCts = new CancellationTokenSource();
            var token = _searchCts.Token;

            try
            {
                var results = await LocationSearchService.SearchAsync(query, _searchMode, token);
                if (token.IsCancellationRequested) return;

                ShowResults(box, results, results.Count == 0 ? Localization.T("S_NoMatches") : null);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                App.LogError(ex);
                ShowResults(box, new List<LocationResult>(), Localization.T("S_SearchFailed"));
            }
        }

        private void ShowResults(TextBox source, List<LocationResult> results, string? emptyMessage)
        {
            var rows = results.Select(r => new LocationResultRow(r)).ToList();
            bool onboarding = ReferenceEquals(source, OnboardingSearchBox);

            if (onboarding)
            {
                OnboardingResults.ItemsSource = rows;
                OnboardingResults.Visibility = rows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
                OnboardingHint.Visibility = rows.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
                if (rows.Count == 0) OnboardingHint.Text = emptyMessage ?? "";
            }
            else
            {
                SettingsResults.ItemsSource = rows;
                SettingsResults.Visibility = rows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            }
        }

        private void ShowHint(TextBox source, string message)
        {
            if (!ReferenceEquals(source, OnboardingSearchBox)) return;
            OnboardingResults.Visibility = Visibility.Collapsed;
            OnboardingHint.Visibility = Visibility.Visible;
            OnboardingHint.Text = message;
        }

        private void LocationResult_Selected(object sender, SelectionChangedEventArgs e)
        {
            if (sender is not ListBox list || list.SelectedItem is not LocationResultRow row) return;

            if (ReferenceEquals(list, OnboardingResults))
            {
                _onboardingChoice = row.Result;
                OnboardingContinue.IsEnabled = true;
                return;
            }

            var settings = PrayerService.Instance.Settings.Clone();
            row.Result.ApplyTo(settings);
            PrayerService.Instance.ApplySettings(settings);

            SettingsSearchBox.Text = "";
            SettingsResults.Visibility = Visibility.Collapsed;
            list.SelectedItem = null;
            UpdateSourceSummary();
        }

        // ── Onboarding ─────────────────────────────────────────────────────────

        // ── Search mode ────────────────────────────────────────────────────────

        /// <summary>
        /// Flips between Mawaqit mosques and every place on the map. Mosques are the default
        /// because only they carry a real published timetable; the geocoder is the answer for a
        /// mosque that simply is not registered, and it comes with coordinates so the calculated
        /// times are for that exact spot rather than a city name a provider has to guess at.
        /// </summary>
        private void ToggleSearchMode_Click(object sender, RoutedEventArgs e)
        {
            _searchMode = _searchMode == SearchMode.Mosques ? SearchMode.Places : SearchMode.Mosques;
            bool places = _searchMode == SearchMode.Places;

            var label = places ? "S_SearchMosquesAgain" : "S_CantFindMosque";
            SettingsModeButton.SetResourceReference(ContentProperty, label);
            OnboardingModeButton.SetResourceReference(ContentProperty, label);
            SettingsModeHint.Visibility = places ? Visibility.Visible : Visibility.Collapsed;

            // Re-run whatever is already typed, so switching mode answers immediately instead of
            // leaving the previous pool's results sitting under the new label.
            var box = ReferenceEquals(sender, OnboardingModeButton) ? OnboardingSearchBox : SettingsSearchBox;
            if (box.Text.Trim().Length >= 2)
            {
                _pendingSearchSource = box;
                ShowHint(box, Localization.T("S_Searching"));
                _searchDebounceTimer.Stop();
                _searchDebounceTimer.Start();
            }
        }

        // ── Per-prayer alerts ──────────────────────────────────────────────────

        /// <summary>
        /// One row per alertable prayer, generated from <see cref="AppSettings.AlertablePrayers"/>
        /// rather than written out five times in XAML — the list, the settings model and the
        /// dispatcher then cannot drift apart, and adding a prayer is a one-line change.
        /// </summary>
        private void BuildPrayerAlertRows()
        {
            PrayerAlertRows.Children.Clear();
            var settings = PrayerService.Instance.Settings;

            foreach (var prayer in AppSettings.AlertablePrayers)
            {
                var alert = settings.AlertFor(prayer);

                var row = new Grid { Margin = new Thickness(0, 3, 0, 3) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(64) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(64) });

                var label = new Wpf.Ui.Controls.TextBlock
                {
                    Text = Localization.Prayer(prayer),
                    VerticalAlignment = System.Windows.VerticalAlignment.Center
                };
                row.Children.Add(label);

                var enabled = NewSwitch(alert.Enabled, 1);
                var sound = NewSwitch(alert.Adhan, 2);

                // The sound switch is meaningless for a prayer that does not alert at all.
                void SyncSound() => Ui.SetRowEnabled(sound, sound, enabled.IsChecked == true);
                SyncSound();

                enabled.Click += (_, _) => { SyncSound(); CommitSettings(); };
                sound.Click += (_, _) => CommitSettings();

                row.Children.Add(enabled);
                row.Children.Add(sound);
                PrayerAlertRows.Children.Add(row);

                _alertSwitches[prayer] = (enabled, sound);

                Wpf.Ui.Controls.ToggleSwitch NewSwitch(bool on, int column)
                {
                    var toggle = new Wpf.Ui.Controls.ToggleSwitch
                    {
                        IsChecked = on,
                        HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                        VerticalAlignment = System.Windows.VerticalAlignment.Center
                    };
                    Grid.SetColumn(toggle, column);
                    return toggle;
                }
            }
        }

        private readonly Dictionary<string, (Wpf.Ui.Controls.ToggleSwitch Enabled,
                                             Wpf.Ui.Controls.ToggleSwitch Sound)> _alertSwitches = new();

        /// <summary>Pushes the saved per-prayer values back into the generated switches.</summary>
        private void LoadPrayerAlertRows()
        {
            var settings = PrayerService.Instance.Settings;

            foreach (var (prayer, switches) in _alertSwitches)
            {
                var alert = settings.AlertFor(prayer);
                switches.Enabled.IsChecked = alert.Enabled;
                switches.Sound.IsChecked = alert.Adhan;
                Ui.SetRowEnabled(switches.Sound, switches.Sound, alert.Enabled);
            }
        }

        // ── Global shortcut ────────────────────────────────────────────────────

        /// <summary>
        /// Enters capture mode: the next real key combination pressed becomes the shortcut. The
        /// keys are read through PreviewKeyDown on the window so nothing else — including the
        /// button's own space/enter handling — sees them first.
        /// </summary>
        private void Hotkey_Click(object sender, RoutedEventArgs e)
        {
            _capturingHotkey = true;
            HotkeyWarning.Visibility = Visibility.Collapsed;
            HotkeyButton.SetResourceReference(ContentProperty, "S_HotkeyPress");
            HotkeyButton.Appearance = ControlAppearance.Primary;
            Keyboard.Focus(HotkeyButton);
        }

        private void HotkeyClear_Click(object sender, RoutedEventArgs e)
        {
            App.Host.SetHotkey("");
            EndHotkeyCapture();
        }

        private void OnPreviewKeyDownForHotkey(object sender, KeyEventArgs e)
        {
            if (!_capturingHotkey) return;

            // A dead press — the user is still holding modifiers and has not chosen a key yet.
            var key = e.Key == Key.System ? e.SystemKey : e.Key;
            if (!HotkeyService.IsUsable(Keyboard.Modifiers, key))
            {
                // Escape backs out without changing anything.
                if (key == Key.Escape) { EndHotkeyCapture(); e.Handled = true; }
                return;
            }

            e.Handled = true;

            var gesture = HotkeyService.Format(Keyboard.Modifiers, key);
            bool claimed = App.Host.SetHotkey(gesture);

            EndHotkeyCapture();
            HotkeyWarning.Visibility = claimed ? Visibility.Collapsed : Visibility.Visible;
        }

        private void EndHotkeyCapture()
        {
            _capturingHotkey = false;
            HotkeyButton.Appearance = ControlAppearance.Secondary;
            RefreshHotkeyLabel();
        }

        private void RefreshHotkeyLabel()
        {
            var gesture = PrayerService.Instance.Settings.ToggleWidgetHotkey;

            if (string.IsNullOrWhiteSpace(gesture))
            {
                HotkeyButton.SetResourceReference(ContentProperty, "S_HotkeyNone");
                HotkeyClearButton.Visibility = Visibility.Collapsed;
                return;
            }

            HotkeyButton.Content = gesture;
            HotkeyClearButton.Visibility = Visibility.Visible;
        }

        // ── Language ───────────────────────────────────────────────────────────

        private void Language_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressSettingEvents) return;
            if (LanguageCombo.SelectedItem is not ComboBoxItem item || item.Tag is not string code) return;

            App.Host.SetLanguage(code);
        }

        // ── Updates ────────────────────────────────────────────────────────────

        private async void CheckUpdates_Click(object sender, RoutedEventArgs e)
        {
            CheckUpdatesButton.IsEnabled = false;
            UpdateStatusText.Text = Localization.T("S_Checking");
            UpdateDownloadButton.Visibility = Visibility.Collapsed;

            try { ShowUpdateResult(await UpdateService.CheckAsync()); }
            finally { CheckUpdatesButton.IsEnabled = true; }
        }

        private void ShowUpdateResult(UpdateCheck? check)
        {
            _update = check;

            if (check?.Version == null)
            {
                // Not checked yet, or checked and there is simply no release published — neither
                // is worth a message. Only a genuine failure gets one.
                UpdateStatusText.Text = ReferenceEquals(check, UpdateCheck.Failed)
                    ? Localization.T("S_UpdateFailed")
                    : "";
                UpdateDownloadButton.Visibility = Visibility.Collapsed;
                return;
            }

            UpdateStatusText.Text = check.IsNewer
                ? Localization.T("S_UpdateAvailable", check.Version.ToString())
                : Localization.T("S_UpToDate");

            UpdateDownloadButton.Visibility = check.IsNewer ? Visibility.Visible : Visibility.Collapsed;
        }

        private UpdateCheck? _update;

        /// <summary>Opens the release page in the browser. GoPray never downloads or installs
        /// anything itself — the user sees what they are getting before it lands.</summary>
        private void UpdateDownload_Click(object sender, RoutedEventArgs e)
        {
            var url = _update?.Url ?? AppInfo.ProjectUrl;

            try
            {
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            }
            catch (Exception ex) { App.LogError(ex); }
        }

        private void PreselectClockFormat()
        {
            bool system24 = !System.Globalization.CultureInfo.CurrentCulture
                .DateTimeFormat.ShortTimePattern.Contains('h');

            SelectByTag(OnboardingClockCombo, system24 ? "24" : "12");
        }

        private void OnboardingContinue_Click(object sender, RoutedEventArgs e)
        {
            if (_onboardingChoice == null) return;

            var settings = PrayerService.Instance.Settings.Clone();
            _onboardingChoice.ApplyTo(settings);

            if (OnboardingClockCombo.SelectedItem is ComboBoxItem clock && clock.Tag is string ct)
                settings.Is24Hour = ct == "24";

            settings.OnboardingComplete = true;
            PrayerService.Instance.ApplySettings(settings);

            App.Host.CompleteOnboarding();
        }
    }
}
