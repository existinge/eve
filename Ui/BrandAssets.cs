using System;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using MColor = System.Windows.Media.Color;
using MBrush = System.Windows.Media.Brush;

namespace Eve.Ui
{
    public enum TrayVisualState
    {
        Standby,
        Investigating,
        Improvements,
        Tuning,
        Verified,
        Attention,
        Failed
    }

    // Official EVE — Precision Light Brand Asset Loader & Status Color System.
    // Loads embedded multi-resolution ICOs and PNGs so EVE.exe remains 100% portable.
    static class BrandAssets
    {
        public static bool IsLightTaskbar()
        {
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
                {
                    if (k == null) return false;
                    var v = k.GetValue("SystemUsesLightTheme");
                    return v is int && (int)v == 1;
                }
            }
            catch { return false; }
        }

        public static string GetTooltip(TrayVisualState state)
        {
            switch (state)
            {
                case TrayVisualState.Investigating: return "EVE — Investigating system...";
                case TrayVisualState.Improvements:  return "EVE — Improvements available";
                case TrayVisualState.Tuning:        return "EVE — Applying selected fixes...";
                case TrayVisualState.Verified:      return "EVE — Verification complete";
                case TrayVisualState.Attention:     return "EVE — Attention required";
                case TrayVisualState.Failed:        return "EVE — Action could not complete";
                default:                            return "EVE — Standby";
            }
        }

        // Official status-colors.json palette (dark / light adapted)
        public static MBrush StatusBrush(TrayVisualState state, bool lightTheme)
        {
            switch (state)
            {
                case TrayVisualState.Investigating: return BrushFromHex(lightTheme ? 0x315CC2 : 0x709EFF);
                case TrayVisualState.Improvements:  return BrushFromHex(lightTheme ? 0x7545B8 : 0xBB9AFA);
                case TrayVisualState.Tuning:        return BrushFromHex(lightTheme ? 0x007E95 : 0x49D6EE);
                case TrayVisualState.Verified:      return BrushFromHex(lightTheme ? 0x147D65 : 0x72DFC1);
                case TrayVisualState.Attention:     return BrushFromHex(lightTheme ? 0x94600F : 0xF1BD69);
                case TrayVisualState.Failed:        return BrushFromHex(lightTheme ? 0xB3374B : 0xF07785);
                default:                            return BrushFromHex(lightTheme ? 0x596674 : 0xA0ADB9);
            }
        }

        static MBrush BrushFromHex(int rgb)
        {
            return new SolidColorBrush(MColor.FromRgb((byte)((rgb >> 16) & 0xFF), (byte)((rgb >> 8) & 0xFF), (byte)(rgb & 0xFF)));
        }

        public static Icon LoadTrayIcon(TrayVisualState state)
        {
            string theme = IsLightTaskbar() ? "light" : "dark";
            string key = state.ToString().ToLowerInvariant();
            string resName = "eve.tray." + theme + "." + key + ".ico";
            try
            {
                var asm = Assembly.GetExecutingAssembly();
                using (var s = asm.GetManifestResourceStream(resName))
                {
                    if (s != null) return new Icon(s);
                }
            }
            catch { }

            // Fallback to disk Assets\Brand if present
            string diskPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Assets", "Brand", "tray", theme, key, key + ".ico");
            if (File.Exists(diskPath)) return new Icon(diskPath);
            return SystemIcons.Application;
        }

        public static ImageSource LoadWindowIcon()
        {
            return LoadBitmapResource("eve.app.64.png", Path.Combine("Assets", "Brand", "app", "EVE", "64.png"));
        }

        public static UIElement CreateHeaderEmblem()
        {
            var img = LoadBitmapResource("eve.app.64.png", Path.Combine("Assets", "Brand", "app", "EVE", "64.png"));
            if (img != null)
            {
                var el = new System.Windows.Controls.Image
                {
                    Source = img,
                    Width = 34,
                    Height = 34,
                    Margin = new Thickness(0, 0, 11, 0),
                    VerticalAlignment = VerticalAlignment.Center
                };
                RenderOptions.SetBitmapScalingMode(el, BitmapScalingMode.HighQuality);
                return el;
            }
            return new Border
            {
                Width = 34, Height = 34, CornerRadius = new CornerRadius(8),
                Background = BrushFromHex(0x242C38),
                Margin = new Thickness(0, 0, 11, 0),
                Child = new TextBlock { Text = "EVE", FontSize = 11, FontWeight = FontWeights.Bold, Foreground = BrushFromHex(0xDFEBF7), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
            };
        }

        static BitmapImage LoadBitmapResource(string resName, string relativeDiskPath)
        {
            try
            {
                var asm = Assembly.GetExecutingAssembly();
                using (var s = asm.GetManifestResourceStream(resName))
                {
                    if (s != null)
                    {
                        var bmp = new BitmapImage();
                        bmp.BeginInit();
                        bmp.CacheOption = BitmapCacheOption.OnLoad;
                        bmp.StreamSource = s;
                        bmp.EndInit();
                        bmp.Freeze();
                        return bmp;
                    }
                }
            }
            catch { }

            try
            {
                string disk = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, relativeDiskPath);
                if (File.Exists(disk))
                {
                    var bmp = new BitmapImage();
                    bmp.BeginInit();
                    bmp.CacheOption = BitmapCacheOption.OnLoad;
                    bmp.UriSource = new Uri(disk, UriKind.Absolute);
                    bmp.EndInit();
                    bmp.Freeze();
                    return bmp;
                }
            }
            catch { }
            return null;
        }
    }
}
