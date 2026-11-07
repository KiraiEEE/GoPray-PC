using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using GoPray.Services;

namespace GoPray.Views
{
    /// <summary>
    /// The after-prayer tasbih: 33 each of Subhan Allah, Alhamdulillah and Allahu Akbar, closed
    /// with the tahlil. Counts on mouse-down (fast clicks aren't merged) and on Space or Enter.
    /// </summary>
    public partial class TasbihView : UserControl
    {
        private static readonly (string Arabic, string NameKey)[] Round =
        {
            ("سُبْحَانَ ٱللَّٰهِ", "S_Dhikr1"),
            ("ٱلْحَمْدُ لِلَّٰهِ", "S_Dhikr2"),
            ("ٱللَّٰهُ أَكْبَرُ", "S_Dhikr3")
        };
        private const int Target = 33;

        private readonly DispatcherTimer _save = new() { Interval = TimeSpan.FromSeconds(1) };
        private readonly Rectangle[] _bars = new Rectangle[Round.Length];
        private int _step;
        private int _count;
        private bool _done;

        public event Action? BackRequested;

        public TasbihView()
        {
            InitializeComponent();

            var settings = PrayerService.Instance.Settings;
            _step = settings.TasbihStep;
            _count = settings.TasbihCount;

            for (int i = 0; i < Round.Length; i++)
            {
                var track = new Grid { Height = 4, Margin = new Thickness(i == 0 ? 0 : 3, 0, i == Round.Length - 1 ? 0 : 3, 0) };
                track.Children.Add(new Rectangle { RadiusX = 2, RadiusY = 2, Fill = Ui.Theme(this, "ControlStrongFillColorDisabledBrush") });
                _bars[i] = new Rectangle { RadiusX = 2, RadiusY = 2, HorizontalAlignment = HorizontalAlignment.Left, Width = 0 };
                track.Children.Add(_bars[i]);
                track.SizeChanged += (_, _) => Render();
                Segments.Children.Add(track);
            }

            _save.Tick += (_, _) => Save();
            Unloaded += (_, _) => Save();
            IsVisibleChanged += (_, _) => { if (IsVisible) Dispatcher.BeginInvoke(() => Keyboard.Focus(this), DispatcherPriority.Input); };
            Localization.Changed += Render;
            Loaded += (_, _) => Render();
        }

        public void Detach() => Localization.Changed -= Render;

        private void Render()
        {
            var gold = AppearanceService.GoldBrush;
            var (arabic, nameKey) = Round[Math.Min(_step, Round.Length - 1)];

            StepText.Text = Localization.T("S_TasbihStep", Localization.T(nameKey), _step + 1, Round.Length);
            DhikrText.Text = arabic;
            CountText.Text = _count.ToString();
            CountText.Foreground = gold;
            TargetText.Text = $"/ {Target}";
            TotalText.Text = Localization.T("S_TasbihTotal", PrayerService.Instance.Settings.TasbihTotal);

            CountingPanel.Visibility = _done ? Visibility.Collapsed : Visibility.Visible;
            DonePanel.Visibility = _done ? Visibility.Visible : Visibility.Collapsed;

            for (int i = 0; i < _bars.Length; i++)
            {
                var bar = _bars[i];
                bar.Fill = gold;
                double full = (bar.Parent as FrameworkElement)?.ActualWidth ?? 0;
                double fraction = _done || i < _step ? 1 : i == _step ? (double)_count / Target : 0;
                bar.Width = Math.Max(0, full * fraction);
            }
        }

        private void Increment()
        {
            if (_done) { Restart(); return; }

            _count++;
            PrayerService.Instance.Settings.TasbihTotal++;

            if (_count >= Target)
            {
                if (_step < Round.Length - 1)
                {
                    _step++;
                    _count = 0;
                }
                else
                {
                    _done = true;
                }
            }

            Render();
            Bump();
            _save.Stop();
            _save.Start();
        }

        private void Restart()
        {
            _step = 0;
            _count = 0;
            _done = false;
            Render();
            _save.Stop();
            _save.Start();
        }

        private void Bump()
        {
            if (!PrayerService.Instance.Settings.AnimationsEnabled) return;
            var press = new DoubleAnimation(0.985, 1, TimeSpan.FromMilliseconds(160))
            { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
            PadScale.BeginAnimation(ScaleTransform.ScaleXProperty, press);
            PadScale.BeginAnimation(ScaleTransform.ScaleYProperty, press);
        }

        private void Save()
        {
            _save.Stop();
            var settings = PrayerService.Instance.Settings;
            settings.TasbihStep = _done ? 0 : _step;
            settings.TasbihCount = _done ? 0 : _count;
            SettingsService.Save(settings);
        }

        private void Pad_MouseDown(object sender, MouseButtonEventArgs e)
        {
            Keyboard.Focus(this);
            Increment();
            e.Handled = true;
        }

        protected override void OnPreviewKeyDown(KeyEventArgs e)
        {
            if (e.Key is Key.Space or Key.Enter or Key.Add or Key.OemPlus && !e.IsRepeat)
            {
                Increment();
                e.Handled = true;
                return;
            }
            base.OnPreviewKeyDown(e);
        }

        private void Reset_Click(object sender, RoutedEventArgs e)
        {
            Restart();
            Keyboard.Focus(this);
        }

        private void Back_Click(object sender, RoutedEventArgs e) => BackRequested?.Invoke();
    }
}
