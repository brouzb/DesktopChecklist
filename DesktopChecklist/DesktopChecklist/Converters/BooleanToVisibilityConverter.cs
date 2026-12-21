using System;
using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace DesktopChecklist.Converters
{
    public class BooleanToVisibilityConverter : IValueConverter
    {
        public bool Invert { get; set; }

        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            bool boolValue = value is bool b && b;
            if (Invert) boolValue = !boolValue;
            return boolValue ? Visibility.Visible : Visibility.Collapsed;
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        {
            if (value is Visibility vis)
            {
                bool isVisible = vis == Visibility.Visible;
                return Invert ? !isVisible : isVisible;
            }
            return false;
        }
    }
}
