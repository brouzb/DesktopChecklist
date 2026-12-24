using System;
using System.Windows.Media;

namespace DesktopChecklist.Themes
{
    public static class ColorPalettes
    {
        private static readonly Random _rng = new Random();
        private static double _lastHue = -1;

        public static readonly string[] PastelPresets = new[]
        {
            "#D8EEFE", // Sky Pastel
            "#FCE1EC", // Rose Pastel
            "#DCF6E3", // Mint Pastel
            "#FFF4C2", // Butter Pastel
            "#EFE0FA", // Lavender Pastel
            "#D6F7FA", // Aqua Pastel
            "#FFE6D1", // Peach Pastel
            "#E4EBF2", // Cool Slate Pastel
            "#E6F6D5", // Sage Pastel
            "#FDE2E4"  // Coral Blush Pastel
        };

        /// <summary>
        /// Generates a random soft pastel color guaranteed to have high contrast (>8:1)
        /// with dark foreground text (#141416) and noticeably distinct from the previous color.
        /// </summary>
        public static string GetRandomPastelHex(string currentHex = null)
        {
            for (int attempt = 0; attempt < 12; attempt++)
            {
                double hue = _rng.NextDouble() * 360.0;
                if (_lastHue >= 0 && Math.Abs(hue - _lastHue) < 48.0)
                {
                    hue = (_lastHue + 65.0 + _rng.NextDouble() * 180.0) % 360.0;
                }

                double saturation = 0.55 + (_rng.NextDouble() * 0.28); // 55% - 83%
                double lightness = 0.85 + (_rng.NextDouble() * 0.07);  // 85% - 92%

                Color c = HslToColor(hue, saturation, lightness);
                double lum = GetRelativeLuminance(c);

                // Ensure high readability with dark text
                if (lum >= 0.65 && lum <= 0.89)
                {
                    string hex = $"#{c.R:X2}{c.G:X2}{c.B:X2}";
                    if (!string.Equals(hex, currentHex, StringComparison.OrdinalIgnoreCase))
                    {
                        _lastHue = hue;
                        return hex;
                    }
                }
            }

            return PastelPresets[_rng.Next(PastelPresets.Length)];
        }

        public static double GetRelativeLuminance(Color c)
        {
            static double ChannelLum(byte b)
            {
                double v = b / 255.0;
                return v <= 0.03928 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);
            }
            return 0.2126 * ChannelLum(c.R) + 0.7152 * ChannelLum(c.G) + 0.0722 * ChannelLum(c.B);
        }

        public static Color ParseHex(string hex, Color fallback)
        {
            if (string.IsNullOrWhiteSpace(hex)) return fallback;
            try
            {
                var converted = ColorConverter.ConvertFromString(hex);
                if (converted is Color color) return color;
            }
            catch { }
            return fallback;
        }

        public static Color HslToColor(double h, double s, double l)
        {
            double c = (1 - Math.Abs(2 * l - 1)) * s;
            double x = c * (1 - Math.Abs((h / 60.0) % 2 - 1));
            double m = l - c / 2.0;
            double r1 = 0, g1 = 0, b1 = 0;

            if (h < 60) { r1 = c; g1 = x; }
            else if (h < 120) { r1 = x; g1 = c; }
            else if (h < 180) { g1 = c; b1 = x; }
            else if (h < 240) { g1 = x; b1 = c; }
            else if (h < 300) { r1 = x; b1 = c; }
            else { r1 = c; b1 = x; }

            byte r = (byte)DesktopChecklist.Core.Helpers.Compat.Clamp(Math.Round((r1 + m) * 255), 0, 255);
            byte g = (byte)DesktopChecklist.Core.Helpers.Compat.Clamp(Math.Round((g1 + m) * 255), 0, 255);
            byte b = (byte)DesktopChecklist.Core.Helpers.Compat.Clamp(Math.Round((b1 + m) * 255), 0, 255);
            return Color.FromRgb(r, g, b);
        }
    }
}