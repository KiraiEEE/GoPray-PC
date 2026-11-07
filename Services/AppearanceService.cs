using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;

namespace GoPray.Services
{
    /// <summary>
    /// GoPray has no theming of its own. It follows Windows: the system light/dark, the system
    /// accent and Mica on every window. WPF-UI does the painting, so this is the front door to it
    /// rather than a palette of its own — there is nothing here for a user to configure.
    /// </summary>
    public static class AppearanceService
    {
        private static readonly List<Window> Registered = new();
        private static bool _watching;

        /// <summary>Applies the system theme, and keeps applying it when Windows changes.</summary>
        public static void Initialize()
        {
            Apply();

            if (_watching) return;
            _watching = true;

            // Watched here rather than through SystemThemeWatcher: that infers the theme from the
            // *personalisation* theme file, which reports Unknown for any custom theme — and on
            // Unknown WPF-UI keeps its light dictionary, which is how a dark widget ends up with
            // black text on it. AppsUseLightTheme is the value Windows itself switches.
            SystemEvents.UserPreferenceChanged += (_, e) =>
            {
                if (e.Category != UserPreferenceCategory.General) return;

                Application.Current?.Dispatcher.BeginInvoke(new Action(() =>
                {
                    Apply();
                    foreach (var window in Registered.ToArray()) Style(window);
                }));
            };
        }

        private static void Apply()
        {
            try
            {
                ApplicationThemeManager.Apply(SystemTheme(), WindowBackdropType.Mica);
            }
            catch (Exception ex) { App.LogError(ex); }
        }

        /// <summary>Dark when Windows is set to dark apps; light otherwise.</summary>
        private static ApplicationTheme SystemTheme()
        {
            try
            {
                var value = Registry.GetValue(
                    @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
                    "AppsUseLightTheme", 1);

                return value is int light && light == 0 ? ApplicationTheme.Dark : ApplicationTheme.Light;
            }
            catch { return ApplicationTheme.Light; }
        }

        /// <summary>
        /// GoPray's one accent of its own: a muted gold, used for the next prayer and the
        /// countdown — the brass of a mosque timetable board, not Windows blue. Two tunings,
        /// because one gold cannot be readable on both dark and light Mica; the light one is
        /// darkened until it holds its contrast. Everything else still follows Windows.
        /// </summary>
        public static Color Gold => IsDark ? GoldOnDark : Color.FromRgb(0x8A, 0x66, 0x10);

        /// <summary>The dark-theme gold regardless of theme, for surfaces that are always dark —
        /// the adhan overlay's light sits on its own black halo.</summary>
        public static readonly Color GoldOnDark = Color.FromRgb(0xE2, 0xC0, 0x6B);

        /// <summary>The gold as a wash behind the highlighted row.</summary>
        public static Color GoldWash => Color.FromArgb(IsDark ? (byte)0x1C : (byte)0x18, Gold.R, Gold.G, Gold.B);

        public static Brush GoldBrush => Frozen(Gold);
        public static Brush GoldWashBrush => Frozen(GoldWash);

        private static bool IsDark => ApplicationThemeManager.GetAppTheme() == ApplicationTheme.Dark;

        private static Brush Frozen(Color color)
        {
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            return brush;
        }

        /// <summary>Gives a window Mica and keeps it in step with the system theme.</summary>
        public static void Register(Window window)
        {
            if (!Registered.Contains(window))
            {
                Registered.Add(window);
                window.Closed += (_, _) => Registered.Remove(window);
            }

            Style(window);
        }

        /// <summary>Windows' own "Transparency effects" switch (Personalization → Colors).</summary>
        public static bool TransparencyEnabled
        {
            get
            {
                try
                {
                    return Registry.GetValue(
                        @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
                        "EnableTransparency", 1) is not int value || value != 0;
                }
                catch { return true; }
            }
        }

        /// <summary>
        /// The full window shows the desktop through it (Acrylic) when Windows has transparency
        /// on; small, always-visible surfaces keep Mica, which only tints with the wallpaper and
        /// costs nothing to keep up to date as windows move behind it.
        /// </summary>
        private static WindowBackdropType BackdropFor(Window window) =>
            window is MainWindow && TransparencyEnabled ? WindowBackdropType.Acrylic : WindowBackdropType.Mica;

        private static void Style(Window window)
        {
            // A layered window draws its own pixels and cannot host a DWM material; the adhan
            // overlay is deliberately one of those.
            if (window.AllowsTransparency) return;

            try
            {
                var theme = ApplicationThemeManager.GetAppTheme();

                WindowInterop.SetImmersiveDarkMode(window, theme == ApplicationTheme.Dark);
                var backdrop = BackdropFor(window);
                if (window is FluentWindow fluent && fluent.WindowBackdropType != backdrop)
                    fluent.WindowBackdropType = backdrop;
                WindowBackgroundManager.UpdateBackground(window, theme, backdrop);
            }
            catch (Exception ex) { App.LogError(ex); }
        }
    }
}
