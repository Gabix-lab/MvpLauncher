using System.Globalization;
using System.Windows.Data;
using System.Windows.Media;

namespace MvpLauncher
{
    public class InverseBoolConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            if (value is bool b) return !b;
            return true;
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        {
            if (value is bool b) return !b;
            return false;
        }
    }

    public class LockedToGrayConverter : IValueConverter
    {
        private static readonly SolidColorBrush LockedBrush = CreateFrozenBrush(0x71, 0x71, 0x7A);
        private static readonly SolidColorBrush UnlockedBrush = CreateFrozenBrush(0xFF, 0xFF, 0xFF);

        private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
        {
            var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
            brush.Freeze();
            return brush;
        }

        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            return value is bool locked && locked ? LockedBrush : UnlockedBrush;
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        {
            return false;
        }
    }
}