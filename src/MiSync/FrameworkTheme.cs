#if NETFRAMEWORK
using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using ModernWpf;

namespace MiSync;

internal static class FrameworkTheme
{
    private const int UseImmersiveDarkMode = 20, CaptionColor = 35, TextColor = 36;
    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    public static void TrackCaption(Window window) =>
        window.SourceInitialized += (_, _) => UpdateCaption(window);

    internal static bool UpdateCaption(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return false;
        bool dark = ThemeManager.Current.ActualApplicationTheme == ApplicationTheme.Dark;
        bool contrast = SystemParameters.HighContrast;
        int Set(int attribute, int value) => DwmSetWindowAttribute(hwnd, attribute, ref value, sizeof(int));
        var mode = Set(UseImmersiveDarkMode, dark && !contrast ? 1 : 0);
        if (mode < 0) mode = Set(19, dark && !contrast ? 1 : 0);
        // On Windows 11 match the client surface even when title-bar accents are enabled.
        var background = Set(CaptionColor, contrast ? -1 : dark ? 0x202020 : 0xF3F3F3);
        var foreground = Set(TextColor, contrast ? -1 : dark ? 0xFFFFFF : 0x1A1A1A);
        return mode >= 0 && background >= 0 && foreground >= 0;
    }

    public static void Apply(Application app)
    {
        app.Resources.MergedDictionaries.Insert(0, new ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/小米云盘PC;component/FrameworkTheme.xaml")
        });
        void Update()
        {
            bool dark = ThemeManager.Current.ActualApplicationTheme == ApplicationTheme.Dark;
            bool contrast = SystemParameters.HighContrast;
            void Brush(string name, string light, string night)
            {
                if (contrast)
                {
                    app.Resources[name + "Brush"] = name switch
                    {
                        "ApplicationBackground" or "CardBackgroundFillColorDefault" or "ControlFillColorDefault" => SystemColors.WindowBrush,
                        "TextOnAccentFillColorPrimary" => SystemColors.HighlightTextBrush,
                        "AccentFillColorDefault" => SystemColors.HighlightBrush,
                        _ => SystemColors.WindowTextBrush
                    };
                    return;
                }
                var color = new SolidColorBrush((Color)ColorConverter.ConvertFromString(dark ? night : light));
                color.Freeze();
                app.Resources[name + "Brush"] = color;
            }
            Brush("ApplicationBackground", "#F3F3F3", "#202020");
            Brush("TextFillColorPrimary", "#1A1A1A", "#FFFFFF");
            Brush("TextFillColorSecondary", "#595959", "#CFCFCF");
            Brush("TextFillColorTertiary", "#757575", "#A0A0A0");
            Brush("ControlFillColorDefault", "#B3FFFFFF", "#0FFFFFFF");
            Brush("ControlStrokeColorDefault", "#17000000", "#12FFFFFF");
            Brush("TextOnAccentFillColorPrimary", "#FFFFFF", "#000000");
            Brush("CardBackgroundFillColorDefault", "#FAFAFA", "#2C2C2C");
            Brush("CardStrokeColorDefault", "#16000000", "#44000000");
            Brush("DividerStrokeColorDefault", "#1A000000", "#20FFFFFF");
            Brush("SystemFillColorSuccess", "#0F7B0F", "#6CCB5F");
            Brush("SystemFillColorCaution", "#9D5D00", "#FCE100");
            Brush("AccentFillColorDefault", "#0067C0", "#60CDFF");
            foreach (Window window in app.Windows) UpdateCaption(window);
        }
        void OnThemeChanged(object? sender, object args) => Update();
        void OnSettingsChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
        {
            if (args.PropertyName == nameof(SystemParameters.HighContrast)) Update();
        }

        ThemeManager.Current.ActualApplicationThemeChanged += OnThemeChanged;
        SystemParameters.StaticPropertyChanged += OnSettingsChanged;
        app.Exit += (_, _) =>
        {
            ThemeManager.Current.ActualApplicationThemeChanged -= OnThemeChanged;
            SystemParameters.StaticPropertyChanged -= OnSettingsChanged;
        };
        Update();
    }
}
#endif
