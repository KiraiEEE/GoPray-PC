using System;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using GoPray.Services;
using Wpf.Ui.Controls;

namespace GoPray
{
    /// <summary>
    /// Shown at prayer time over the widget (or bottom-right when the widget is hidden). Plays the
    /// adhan, and goes away when it ends, after a short while if silent, or on the button.
    /// </summary>
    public partial class AdhanOverlayWindow : FluentWindow
    {
        private static readonly TimeSpan SilentDuration = TimeSpan.FromSeconds(20);
        private static readonly TimeSpan MaxDuration = TimeSpan.FromMinutes(6);

        private readonly DispatcherTimer _timeout = new();
        private readonly string _prayer;
        private bool _dismissing;
        private DateTime _adhanStartedAt;

        public AdhanOverlayWindow(string prayer, string displayTime)
        {
            InitializeComponent();
            _prayer = prayer;

            var settings = PrayerService.Instance.Settings;

            PrayerNameText.Text = Localization.Prayer(prayer);
            ArabicNameText.Text = Localization.Current == "ar" ? "" : Localization.PrayerArabic(prayer);
            ArabicNameText.Foreground = AppearanceService.GoldBrush;

            var iqamah = settings.ShowIqamah ? PrayerService.Instance.Today?.IqamahFor(prayer) ?? "" : "";
            DetailText.Text = iqamah.Length > 0
                ? $"{displayTime} · {Localization.T("S_Iqamah", PrayerService.FormatClock(iqamah, settings.Is24Hour))}"
                : displayTime;

            _timeout.Tick += (_, _) => Dismiss();

            SourceInitialized += (_, _) =>
            {
                WindowInterop.SetActivatable(this, false);
                WindowInterop.KeepFrameActive(this);
            };
            Loaded += (_, _) =>
            {
                AppearanceService.Register(this);
                PlayEntrance();
                StartAdhan();
            };
            Closed += (_, _) => _timeout.Stop();
        }

        public void ShowOver(WidgetWindow? widget)
        {
            bool overWidget = widget is { IsCardVisible: true };
            var work = overWidget
                ? WindowInterop.WorkAreaAround(widget!, widget!.CardBounds)
                : SystemParameters.WorkArea;

            // Height is content-sized and unknown until shown; place on the measured size after.
            Left = -32000;
            Top = -32000;
            Show();
            UpdateLayout();

            double width = ActualWidth > 0 ? ActualWidth : Width;
            double height = ActualHeight;

            double left, top;
            if (overWidget)
            {
                var card = widget!.CardBounds;
                left = card.Left + card.Width / 2 - width / 2;
                // Above the widget when there is room, so the countdown stays visible.
                top = card.Top - height - 8;
                if (top < work.Top) top = card.Bottom + 8;
            }
            else
            {
                left = work.Right - width - 12;
                top = work.Bottom - height - 12;
            }

            Left = Ui.Clamp(left, work.Left + 4, work.Right - width - 4);
            Top = Ui.Clamp(top, work.Top + 4, work.Bottom - height - 4);
            WindowInterop.RefreshFrameActive(this);
        }

        private void StartAdhan()
        {
            var settings = PrayerService.Instance.Settings;

            if (!settings.ShouldPlayAdhan(_prayer))
            {
                DismissButton.SetResourceReference(ContentProperty, "S_Dismiss");
                StartTimeout(SilentDuration);
                return;
            }

            DismissButton.SetResourceReference(ContentProperty, "S_StopAdhan");
            StartTimeout(MaxDuration);
            _adhanStartedAt = DateTime.UtcNow;

            AdhanSoundService.Play(settings.AdhanVolume,
                () => Dispatcher.BeginInvoke(new Action(OnAdhanFinished)));
        }

        /// <summary>A near-instant finish means the audio failed to open; stay up as if silent.</summary>
        private void OnAdhanFinished()
        {
            if (_dismissing) return;

            if (DateTime.UtcNow - _adhanStartedAt < TimeSpan.FromSeconds(2))
            {
                DismissButton.SetResourceReference(ContentProperty, "S_Dismiss");
                StartTimeout(SilentDuration);
                return;
            }

            Dismiss();
        }

        private void StartTimeout(TimeSpan duration)
        {
            _timeout.Stop();
            _timeout.Interval = duration;
            _timeout.Start();
        }

        private void PlayEntrance()
        {
            if (!PrayerService.Instance.Settings.AnimationsEnabled)
            {
                Root.Opacity = 1;
                RootShift.Y = 0;
                return;
            }

            Root.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(220)));
            RootShift.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(8, 0, TimeSpan.FromMilliseconds(280))
                { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
        }

        private void Dismiss_Click(object sender, RoutedEventArgs e) => Dismiss();

        /// <summary>Fades the adhan out and closes. Safe to call twice.</summary>
        public void Dismiss()
        {
            if (_dismissing) return;
            _dismissing = true;
            _timeout.Stop();

            if (AdhanSoundService.IsPlaying) AdhanSoundService.FadeOutAndStop();

            if (!PrayerService.Instance.Settings.AnimationsEnabled) { CloseOnce(); return; }

            var fade = new DoubleAnimation(Root.Opacity, 0, TimeSpan.FromMilliseconds(180));
            fade.Completed += (_, _) => CloseOnce();
            Root.BeginAnimation(OpacityProperty, fade);
            Ui.RunAfter(TimeSpan.FromMilliseconds(400), CloseOnce);
        }

        private bool _closed;

        private void CloseOnce()
        {
            if (_closed) return;
            _closed = true;
            Close();
        }
    }
}
