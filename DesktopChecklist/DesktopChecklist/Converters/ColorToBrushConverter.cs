using System;
using System.Globalization;
using System.Windows.Data;
using System.Windows.Media;
using DesktopChecklist.Themes;

namespace DesktopChecklist.Converters
{
    public class ColorToBrushConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            if (value is string hex)
            {
                Color c = ColorPalettes.ParseHex(hex, Color.FromRgb(240, 240, 240));
                var brush = new SolidColorBrush(c);
                brush.Freeze();
                return brush;
            }
            return Brushes.Transparent;
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        {
            throw new NotImplementedException();
        }
    }
}
