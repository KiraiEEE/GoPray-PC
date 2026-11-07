using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using GoPray.Services;
using MenuItem = System.Windows.Controls.MenuItem;

namespace GoPray.Views
{
    /// <summary>A surah or a bookmark in the list.</summary>
    public sealed class QuranListRow
    {
        public int Surah { get; init; }
        public int Ayah { get; init; } = 1;
        public string Badge { get; init; } = "";
        public string Title { get; init; } = "";
        public string Subtitle { get; init; } = "";
        public string Arabic { get; init; } = "";
        public FontFamily ArabicFont { get; init; } = QuranView.SurahNameFont;
        public override string ToString() => $"{Badge} {Title}";
    }

    /// <summary>
    /// The Quran: surah list, bookmarks and a mushaf-style reader with recitation. Uses the same
    /// fonts as the mobile app: KFGQPC Uthmanic for the text, "ayat quran" for the ayah markers
    /// (plain digits that the font draws as the ornamented end-of-ayah sign) and the surah-name
    /// font, whose ligatures turn "surah002" into the calligraphic title.
    /// </summary>
    public partial class QuranView : UserControl
    {
        private static readonly Uri FontBase = new("pack://application:,,,/");
        public static readonly FontFamily TextFont = new(FontBase, "./Fonts/#KFGQPC HAFS Uthmanic Script");
        public static readonly FontFamily NumberFont = new(FontBase, "./Fonts/#ayat quran 10");
        public static readonly FontFamily SurahNameFont = new(FontBase, "./Fonts/#surah-name-v4");

        private const double MinFont = 18, MaxFont = 44, FontStep = 2;

        private readonly DispatcherTimer _savePosition = new() { Interval = TimeSpan.FromMilliseconds(800) };
        private List<SurahInfo> _surahs = new();
        private List<Ayah>? _ayahs;
        private SurahInfo? _surah;
        private CancellationTokenSource? _load;
        private int _currentAyah = 1;
        private bool _showBookmarks;
        private int _highlighted;

        /// <summary>Where each ayah sits in the reader, for highlighting, scrolling and position.</summary>
        private readonly Dictionary<int, (Run Text, Run Marker, TextBlock Host, int Item)> _runs = new();

        public event Action? BackRequested;

        public bool IsReading => ReaderPanel.Visibility == Visibility.Visible;

        public QuranView()
        {
            InitializeComponent();

            ReciterCombo.ItemsSource = QuranPlayer.Reciters;
            ReciterCombo.SelectedItem = QuranPlayer.Current;

            _savePosition.Tick += (_, _) => SavePosition();
            Unloaded += (_, _) => SavePosition();
            Loaded += async (_, _) => await LoadListAsync();
            Localization.Changed += OnLanguageChanged;
            QuranPlayer.Changed += OnPlayerChanged;
            Paper.Background = Ui.Theme(this, "CardBackgroundFillColorDefaultBrush");
        }

        public void Detach()
        {
            Localization.Changed -= OnLanguageChanged;
            QuranPlayer.Changed -= OnPlayerChanged;
            _load?.Cancel();
        }

        private void OnLanguageChanged()
        {
            ShowRows();
            UpdateContinue();
            if (_surah != null && IsReading) TitleText.Text = SurahTitle(_surah);
        }

        private static bool Arabic => Localization.Current == "ar";
        private static string SurahTitle(SurahInfo s) => QuranService.DisplayName(s);

        private int _followedSurah;

        private static string SurahGlyph(int number) => $"surah{number:000}";

        // ── List ───────────────────────────────────────────────────────────────

        private async Task LoadListAsync()
        {
            if (_surahs.Count > 0) return;

            ListStatus.Text = Localization.T("S_Loading");
            ListStatus.Visibility = Visibility.Visible;
            try
            {
                _surahs = await QuranService.GetSurahsAsync();
                ListStatus.Visibility = Visibility.Collapsed;
                ShowRows();
                UpdateContinue();
            }
            catch (Exception ex)
            {
                App.LogError(ex);
                ListStatus.Text = Localization.T("S_QuranOffline");
            }
        }

        private void ShowRows()
        {
            BookmarksIcon.Filled = _showBookmarks;
            BookmarksIcon.Foreground = _showBookmarks ? AppearanceService.GoldBrush : Ui.Theme(this, "TextFillColorPrimaryBrush");
            SearchBox.Visibility = _showBookmarks ? Visibility.Collapsed : Visibility.Visible;

            if (_showBookmarks)
            {
                var rows = new List<QuranListRow>();
                foreach (var mark in PrayerService.Instance.Settings.QuranBookmarks)
                {
                    if (!TryParseMark(mark, out var s, out var a)) continue;
                    var info = _surahs.FirstOrDefault(x => x.Number == s);
                    if (info == null) continue;
                    rows.Add(new QuranListRow
                    {
                        Surah = s, Ayah = a, Badge = $"{s}:{a}",
                        Title = SurahTitle(info),
                        Subtitle = Localization.T("S_QuranAyahN", a),
                        Arabic = SurahGlyph(s)
                    });
                }
                SurahList.ItemsSource = rows;
                ListStatus.Text = Localization.T("S_QuranNoBookmarks");
                ListStatus.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
                return;
            }

            ListStatus.Visibility = Visibility.Collapsed;
            var query = SearchBox.Text.Trim();
            IEnumerable<SurahInfo> surahs = _surahs;
            if (query.Length > 0)
            {
                surahs = int.TryParse(query, out var n)
                    ? surahs.Where(s => s.Number == n)
                    : surahs.Where(s => Simplify(s.EnglishName).Contains(Simplify(query))
                                        || s.Meaning.Contains(query, StringComparison.OrdinalIgnoreCase)
                                        || Strip(s.Name).Contains(Strip(query)));
            }

            SurahList.ItemsSource = surahs.Select(s => new QuranListRow
            {
                Surah = s.Number,
                Badge = s.Number.ToString(),
                Title = SurahTitle(s),
                Subtitle = Arabic
                    ? Localization.T("S_QuranAyahs", s.AyahCount)
                    : $"{s.Meaning} · {Localization.T("S_QuranAyahs", s.AyahCount)}",
                Arabic = SurahGlyph(s.Number)
            }).ToList();

            // "Al-Baqara", "al baqarah" and "baqara" all find the same surah.
            static string Simplify(string s) => new string(s.ToLowerInvariant()
                .Where(char.IsLetterOrDigit).ToArray()).Replace("aa", "a").TrimEnd('h');

            // Arabic search ignores the diacritics.
            static string Strip(string s) => new(s.Where(c => c < 'ً' || c > 'ٟ').Where(c => c != 'ٰ').ToArray());
        }

        private static bool TryParseMark(string mark, out int surah, out int ayah)
        {
            surah = ayah = 0;
            var parts = mark.Split(':');
            return parts.Length == 2 && int.TryParse(parts[0], out surah) && int.TryParse(parts[1], out ayah);
        }

        private void UpdateContinue()
        {
            if (QuranPlayer.IsActive && !_showBookmarks)
            {
                ContinueButton.Content = Localization.T("S_QuranNowReciting", QuranPlayer.SurahName, QuranPlayer.CurrentAyah);
                ContinueButton.Visibility = Visibility.Visible;
                return;
            }

            var settings = PrayerService.Instance.Settings;
            var surah = _surahs.FirstOrDefault(s => s.Number == settings.QuranLastSurah);
            if (surah == null || _showBookmarks) { ContinueButton.Visibility = Visibility.Collapsed; return; }

            ContinueButton.Content = Localization.T("S_QuranContinue", SurahTitle(surah), Math.Max(1, settings.QuranLastAyah));
            ContinueButton.Visibility = Visibility.Visible;
        }

        private void Search_TextChanged(object sender, TextChangedEventArgs e) => ShowRows();

        private void Bookmarks_Click(object sender, RoutedEventArgs e)
        {
            _showBookmarks = !_showBookmarks;
            ShowRows();
            UpdateContinue();
        }

        private void Row_Selected(object sender, SelectionChangedEventArgs e)
        {
            if (SurahList.SelectedItem is not QuranListRow row) return;
            SurahList.SelectedItem = null;
            var info = _surahs.FirstOrDefault(s => s.Number == row.Surah);
            if (info != null) _ = OpenAsync(info, row.Ayah);
        }

        private void Continue_Click(object sender, RoutedEventArgs e)
        {
            if (QuranPlayer.IsActive) { _ = OpenSurahAsync(QuranPlayer.Surah, QuranPlayer.CurrentAyah); return; }

            var settings = PrayerService.Instance.Settings;
            var surah = _surahs.FirstOrDefault(s => s.Number == settings.QuranLastSurah);
            if (surah != null) _ = OpenAsync(surah, Math.Max(1, settings.QuranLastAyah));
        }

        // ── Reader ─────────────────────────────────────────────────────────────

        public async Task OpenSurahAsync(int number, int ayah)
        {
            if (_surah?.Number == number && IsReading && _ayahs != null) { ScrollToAyah(ayah, nearTop: false); return; }
            try
            {
                if (_surahs.Count == 0) _surahs = await QuranService.GetSurahsAsync();
                var info = _surahs.FirstOrDefault(s => s.Number == number);
                if (info != null) await OpenAsync(info, ayah);
            }
            catch (Exception ex) { App.LogError(ex); }
        }

        public async Task OpenAsync(SurahInfo surah, int ayah)
        {
            _load?.Cancel();
            _load = new CancellationTokenSource();
            var token = _load.Token;

            _surah = surah;
            _currentAyah = ayah;
            TitleText.Text = SurahTitle(surah);
            ListPanel.Visibility = Visibility.Collapsed;
            BookmarksButton.Visibility = Visibility.Collapsed;
            ReaderPanel.Visibility = Visibility.Visible;
            ReaderTools.Visibility = Visibility.Visible;
            UpdateTranslationIcon();

            Pages.ItemsSource = null;
            _runs.Clear();
            ReaderStatus.Text = Localization.T("S_Loading");
            ReaderStatus.Visibility = Visibility.Visible;
            OnPlayerChanged();

            try
            {
                var ayahs = await QuranService.GetSurahAsync(surah.Number, token);
                if (token.IsCancellationRequested) return;

                _ayahs = ayahs;
                ReaderStatus.Visibility = Visibility.Collapsed;
                Render(scrollTo: ayah);
                SavePosition();
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                App.LogError(ex);
                ReaderStatus.Text = Localization.T("S_QuranOffline");
            }
        }

        private void Render(int scrollTo)
        {
            if (_ayahs == null || _surah == null) return;

            var settings = PrayerService.Instance.Settings;
            double size = settings.QuranFontSize;
            _runs.Clear();
            _highlighted = 0;

            var items = new List<FrameworkElement> { BuildHeader(size) };

            if (settings.QuranShowTranslation)
            {
                // With a translation, one ayah per block: the English sits under its own ayah.
                foreach (var ayah in _ayahs)
                {
                    var block = new StackPanel { Margin = new Thickness(0, 6, 0, 10) };
                    var text = NewArabicBlock(size);
                    AddAyah(text, ayah, size, items.Count);
                    block.Children.Add(text);
                    block.Children.Add(new TextBlock
                    {
                        Text = ayah.Translation,
                        TextWrapping = TextWrapping.Wrap,
                        FontSize = 12.5,
                        Margin = new Thickness(0, 4, 0, 0),
                        FlowDirection = FlowDirection.LeftToRight,
                        Foreground = Ui.Theme(this, "TextFillColorSecondaryBrush")
                    });
                    items.Add(block);
                }
            }
            else
            {
                // Mushaf layout: the text runs on, justified, broken where the Madinah mushaf
                // turns the page, with the page number beneath.
                foreach (var page in _ayahs.GroupBy(a => a.Page))
                {
                    var panel = new StackPanel();
                    var text = NewArabicBlock(size);
                    foreach (var ayah in page) AddAyah(text, ayah, size, items.Count);
                    panel.Children.Add(text);
                    if (page.Key > 0) panel.Children.Add(PageMarker(page.Key));
                    items.Add(panel);
                }
            }

            Pages.ItemsSource = items;
            ApplyMarks();
            Dispatcher.BeginInvoke(() => ScrollToAyah(scrollTo, nearTop: true), DispatcherPriority.Loaded);
        }

        private FrameworkElement BuildHeader(double size)
        {
            var header = new StackPanel { Margin = new Thickness(0, 10, 0, 6) };
            header.Children.Add(new TextBlock
            {
                Text = $"surah {SurahGlyph(_surah!.Number)}",
                FontFamily = SurahNameFont,
                FontSize = 44,
                FlowDirection = FlowDirection.RightToLeft,
                HorizontalAlignment = HorizontalAlignment.Center,
                Foreground = AppearanceService.GoldBrush
            });

            if (_surah.Number is not 1 and not 9)
            {
                header.Children.Add(new TextBlock
                {
                    Text = QuranService.Basmala,
                    FontFamily = TextFont,
                    FontSize = size,
                    FlowDirection = FlowDirection.RightToLeft,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Margin = new Thickness(0, 6, 0, 0)
                });
            }
            return header;
        }

        private static TextBlock NewArabicBlock(double size) => new()
        {
            FontFamily = TextFont,
            FontSize = size,
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Justify,
            FlowDirection = FlowDirection.RightToLeft,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            LineHeight = Math.Round(size * 2.05),
            Margin = new Thickness(0, 6, 0, 0)
        };

        private void AddAyah(TextBlock host, Ayah ayah, double size, int item)
        {
            // A no-break space keeps the marker on the line of the ayah's last word.
            var text = new Run(ForFont(ayah.Text) + (ayah.Sajda ? " ۩" : "") + " ") { Cursor = Cursors.Hand };
            var marker = new Run(ayah.Number.ToString())
            {
                FontFamily = NumberFont,
                FontSize = size * 1.15,
                Foreground = AppearanceService.GoldBrush,
                Cursor = Cursors.Hand
            };

            text.MouseLeftButtonUp += (_, e) => { ShowAyahMenu(ayah, host); e.Handled = true; };
            marker.MouseLeftButtonUp += (_, e) => { ShowAyahMenu(ayah, host); e.Handled = true; };

            host.Inlines.Add(text);
            host.Inlines.Add(marker);
            host.Inlines.Add(new Run(" "));
            _runs[ayah.Number] = (text, marker, host, item);
        }

        /// <summary>
        /// The Tanzil text marks silent letters with U+06DF, which the KFGQPC font can't attach
        /// after waw or alef (WPF draws a dotted circle). U+06E0 is the same sign in its encoding.
        /// </summary>
        private static string ForFont(string text) => text.Replace('۟', '۠');

        private FrameworkElement PageMarker(int page)
        {
            var line = Ui.Theme(this, "DividerStrokeColorDefaultBrush");
            var grid = new Grid { Margin = new Thickness(0, 10, 0, 6), FlowDirection = FlowDirection.LeftToRight };
            grid.ColumnDefinitions.Add(new ColumnDefinition());
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition());
            grid.Children.Add(new Rectangle { Height = 1, Fill = line, VerticalAlignment = VerticalAlignment.Center });
            var number = new TextBlock
            {
                Text = page.ToString(),
                FontSize = 11,
                Margin = new Thickness(10, 0, 10, 0),
                Foreground = Ui.Theme(this, "TextFillColorTertiaryBrush")
            };
            Grid.SetColumn(number, 1);
            grid.Children.Add(number);
            var right = new Rectangle { Height = 1, Fill = line, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(right, 2);
            grid.Children.Add(right);
            return grid;
        }

        // ── Marks: bookmarks and the ayah being recited ────────────────────────

        private Brush Wash(byte alpha)
        {
            var gold = AppearanceService.Gold;
            var brush = new SolidColorBrush(Color.FromArgb(alpha, gold.R, gold.G, gold.B));
            brush.Freeze();
            return brush;
        }

        private void ApplyMarks()
        {
            if (_surah == null) return;
            var marked = BookmarkedAyahs(_surah.Number);
            var bookmark = Wash(0x16);
            var playing = Wash(0x2A);
            int current = QuranPlayer.Surah == _surah.Number ? QuranPlayer.CurrentAyah : 0;

            foreach (var (number, (text, _, _, _)) in _runs)
            {
                text.Background = number == current ? playing
                                : marked.Contains(number) ? bookmark
                                : null;
            }
            _highlighted = current;
        }

        private static HashSet<int> BookmarkedAyahs(int surah)
        {
            var set = new HashSet<int>();
            foreach (var mark in PrayerService.Instance.Settings.QuranBookmarks)
                if (TryParseMark(mark, out var s, out var a) && s == surah) set.Add(a);
            return set;
        }

        private void ShowAyahMenu(Ayah ayah, FrameworkElement target)
        {
            if (_surah == null || _ayahs == null) return;
            var key = $"{_surah.Number}:{ayah.Number}";
            bool marked = PrayerService.Instance.Settings.QuranBookmarks.Contains(key);

            var menu = new ContextMenu { PlacementTarget = target, Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint };
            menu.Items.Add(Item(Localization.T("S_QuranPlayFrom", ayah.Number), Wpf.Ui.Controls.SymbolRegular.Play24, () =>
                QuranPlayer.Play(_surah.Number, SurahTitle(_surah), _ayahs, _ayahs.IndexOf(ayah))));
            menu.Items.Add(Item(Localization.T(marked ? "S_QuranUnbookmark" : "S_QuranBookmark"),
                marked ? Wpf.Ui.Controls.SymbolRegular.BookmarkOff24 : Wpf.Ui.Controls.SymbolRegular.Bookmark24,
                () => ToggleBookmark(key)));
            menu.Items.Add(Item(Localization.T("S_QuranCopy"), Wpf.Ui.Controls.SymbolRegular.Copy24, () => CopyAyah(ayah)));
            menu.IsOpen = true;

            static MenuItem Item(string header, Wpf.Ui.Controls.SymbolRegular icon, Action action)
            {
                var item = new MenuItem { Header = header, Icon = new Wpf.Ui.Controls.SymbolIcon { Symbol = icon } };
                item.Click += (_, _) => action();
                return item;
            }
        }

        private void ToggleBookmark(string key)
        {
            var settings = PrayerService.Instance.Settings;
            if (!settings.QuranBookmarks.Remove(key)) settings.QuranBookmarks.Insert(0, key);
            SettingsService.Save(settings);
            ApplyMarks();
        }

        private void CopyAyah(Ayah ayah)
        {
            if (_surah == null) return;
            var text = $"{ayah.Text} ﴿{ayah.Number}﴾\n{_surah.EnglishName} {_surah.Number}:{ayah.Number}";
            if (ayah.Translation.Length > 0) text = $"{ayah.Text} ﴿{ayah.Number}﴾\n\n{ayah.Translation}\n\n{_surah.EnglishName} {_surah.Number}:{ayah.Number}";
            try { Clipboard.SetDataObject(text, copy: true); }
            catch (Exception ex) { App.LogError(ex); }
        }

        // ── Recitation ─────────────────────────────────────────────────────────

        private bool PlayerOnThisSurah => _surah != null && QuranPlayer.IsActive && QuranPlayer.Surah == _surah.Number;

        private void OnPlayerChanged()
        {
            // The recitation carried on into the next surah: turn the page with it.
            if (IsReading && _surah != null && QuranPlayer.IsActive && QuranPlayer.Surah == _surah.Number + 1
                && _followedSurah == _surah.Number)
            {
                _ = OpenSurahAsync(QuranPlayer.Surah, 1);
            }
            if (QuranPlayer.IsActive) _followedSurah = QuranPlayer.Surah;
            if (!IsReading) UpdateContinue();

            bool here = PlayerOnThisSurah;
            bool playing = here && QuranPlayer.IsPlaying;

            PlayIcon.Symbol = playing ? Wpf.Ui.Controls.SymbolRegular.Pause24 : Wpf.Ui.Controls.SymbolRegular.Play24;
            PlayButton.SetResourceReference(ToolTipProperty, playing ? "S_QuranPause" : "S_QuranPlay");
            PlayerStatus.Text = !here ? ""
                : QuranPlayer.IsLoading ? Localization.T("S_Loading")
                : Localization.T("S_QuranAyahN", QuranPlayer.CurrentAyah);

            int current = here ? QuranPlayer.CurrentAyah : 0;
            if (current == _highlighted) return;
            ApplyMarks();
            if (current > 0 && playing) ScrollToAyah(current, nearTop: false);
        }

        private void Play_Click(object sender, RoutedEventArgs e)
        {
            if (_surah == null || _ayahs == null) return;
            if (PlayerOnThisSurah) { QuranPlayer.Toggle(); return; }

            int index = Math.Max(0, _ayahs.FindIndex(a => a.Number == TopAyah()));
            QuranPlayer.Play(_surah.Number, SurahTitle(_surah), _ayahs, index);
        }

        private void Previous_Click(object sender, RoutedEventArgs e) { if (PlayerOnThisSurah) QuranPlayer.Previous(); }
        private void Next_Click(object sender, RoutedEventArgs e) { if (PlayerOnThisSurah) QuranPlayer.Next(); }

        private void Reciter_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (ReciterCombo.SelectedItem is not Reciter reciter) return;
            var settings = PrayerService.Instance.Settings;
            if (settings.QuranReciter == reciter.Id) return;
            settings.QuranReciter = reciter.Id;
            SettingsService.Save(settings);
            QuranPlayer.ReciterChanged();
        }

        // ── Scrolling and position ─────────────────────────────────────────────

        private ScrollViewer? Scroller => Pages.Template?.FindName("Scroller", Pages) as ScrollViewer;
        private VirtualizingStackPanel? Panel => FindChild<VirtualizingStackPanel>(Pages);

        /// <summary>Scrolls an ayah into view: to the top when opening, into the upper third while reciting.</summary>
        private void ScrollToAyah(int ayah, bool nearTop)
        {
            if (Scroller is not { } scroller) return;
            if (nearTop && ayah <= 1) { scroller.ScrollToTop(); return; }
            if (!_runs.TryGetValue(ayah, out var place)) return;

            if (!place.Host.IsLoaded || !place.Host.IsVisible) Panel?.BringIndexIntoViewPublic(place.Item);

            Dispatcher.BeginInvoke(() =>
            {
                if (!place.Host.IsVisible) return;
                var rect = place.Text.ContentStart.GetCharacterRect(LogicalDirection.Forward);
                var y = place.Host.TranslatePoint(rect.TopLeft, scroller).Y;

                if (!nearTop && y > 0 && y < scroller.ViewportHeight * 0.75) return; // already comfortably in view
                double target = nearTop ? 8 : scroller.ViewportHeight / 3;
                scroller.ScrollToVerticalOffset(Math.Max(0, scroller.VerticalOffset + y - target));
            }, DispatcherPriority.Loaded);
        }

        /// <summary>The first ayah whose start is on screen.</summary>
        private int TopAyah()
        {
            if (Scroller is not { } scroller) return _currentAyah;

            int best = 0;
            double bestY = double.MaxValue;
            foreach (var (number, place) in _runs)
            {
                if (!place.Host.IsVisible) continue;
                var y = place.Host.TranslatePoint(place.Text.ContentStart.GetCharacterRect(LogicalDirection.Forward).TopLeft, scroller).Y;
                if (y >= -place.Host.LineHeight / 2 && y < bestY) { bestY = y; best = number; }
            }
            return best > 0 ? best : _currentAyah;
        }

        private void Scroller_ScrollChanged(object sender, ScrollChangedEventArgs e)
        {
            if (e.VerticalChange == 0 || _surah == null) return;
            _savePosition.Stop();
            _savePosition.Start();
        }

        private void SavePosition()
        {
            _savePosition.Stop();
            if (_surah == null || !IsReading || _ayahs == null) return;

            _currentAyah = TopAyah();
            var settings = PrayerService.Instance.Settings;
            if (settings.QuranLastSurah == _surah.Number && settings.QuranLastAyah == _currentAyah) return;

            settings.QuranLastSurah = _surah.Number;
            settings.QuranLastAyah = _currentAyah;
            SettingsService.Save(settings);
        }

        private void ChangeFont(double delta)
        {
            var settings = PrayerService.Instance.Settings;
            double size = Math.Clamp(settings.QuranFontSize + delta, MinFont, MaxFont);
            if (size == settings.QuranFontSize) return;

            int top = TopAyah();
            settings.QuranFontSize = size;
            SettingsService.Save(settings);
            Render(top);
        }

        private void Smaller_Click(object sender, RoutedEventArgs e) => ChangeFont(-FontStep);
        private void Larger_Click(object sender, RoutedEventArgs e) => ChangeFont(FontStep);

        private void Translation_Click(object sender, RoutedEventArgs e)
        {
            var settings = PrayerService.Instance.Settings;
            int top = TopAyah();
            settings.QuranShowTranslation = !settings.QuranShowTranslation;
            SettingsService.Save(settings);
            UpdateTranslationIcon();
            Render(top);
        }

        private void UpdateTranslationIcon()
        {
            bool on = PrayerService.Instance.Settings.QuranShowTranslation;
            TranslationIcon.Filled = on;
            TranslationIcon.Foreground = on ? AppearanceService.GoldBrush : Ui.Theme(this, "TextFillColorPrimaryBrush");
        }

        /// <summary>Reader → list → out.</summary>
        public void GoBack()
        {
            if (!IsReading) { BackRequested?.Invoke(); return; }

            SavePosition();
            _load?.Cancel();
            _ayahs = null;
            _runs.Clear();
            Pages.ItemsSource = null;
            ReaderPanel.Visibility = Visibility.Collapsed;
            ReaderTools.Visibility = Visibility.Collapsed;
            BookmarksButton.Visibility = Visibility.Visible;
            ListPanel.Visibility = Visibility.Visible;
            TitleText.SetResourceReference(System.Windows.Controls.TextBlock.TextProperty, "S_Quran");
            ShowRows();
            UpdateContinue();
        }

        private void Back_Click(object sender, RoutedEventArgs e) => GoBack();

        protected override void OnPreviewKeyDown(KeyEventArgs e)
        {
            if (IsReading && Keyboard.Modifiers == ModifierKeys.Control)
            {
                if (e.Key is Key.OemPlus or Key.Add) { ChangeFont(FontStep); e.Handled = true; return; }
                if (e.Key is Key.OemMinus or Key.Subtract) { ChangeFont(-FontStep); e.Handled = true; return; }
            }
            if (IsReading && e.Key == Key.Space && Keyboard.FocusedElement is not System.Windows.Controls.Primitives.TextBoxBase)
            {
                Play_Click(this, e);
                e.Handled = true;
                return;
            }
            base.OnPreviewKeyDown(e);
        }

        private static T? FindChild<T>(DependencyObject parent) where T : DependencyObject
        {
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            {
                var child = VisualTreeHelper.GetChild(parent, i);
                if (child is T match) return match;
                if (FindChild<T>(child) is { } found) return found;
            }
            return null;
        }
    }
}
