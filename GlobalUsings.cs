// WPF and the BCL both have a few of these names; pin them to the WPF meaning once.
global using Application = System.Windows.Application;
global using Brush = System.Windows.Media.Brush;
global using Brushes = System.Windows.Media.Brushes;
global using Color = System.Windows.Media.Color;
global using FontFamily = System.Windows.Media.FontFamily;
global using Point = System.Windows.Point;
global using Size = System.Windows.Size;

// WPF has its own System.Windows.Localization, which would shadow ours.
global using Localization = GoPray.Services.Localization;
