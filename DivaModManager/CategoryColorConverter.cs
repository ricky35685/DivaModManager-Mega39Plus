using System;
using System.Globalization;
using System.Windows.Data;
using System.Windows.Media;

namespace DivaModManager
{
    public class CategoryColorConverter : IValueConverter
    {
        // Frozen brushes can be shared by all rows and dispatchers.
        private static readonly Brush Correction = Tint(255, 171, 153);
        private static readonly Brush Addition = Tint(142, 209, 255);
        private static readonly Brush Improvement = Tint(255, 172, 217);
        private static readonly Brush Change = Tint(114, 225, 204);
        private static readonly Brush Other = Tint(218, 224, 232);

        private static Brush Tint(byte red, byte green, byte blue)
        {
            var brush = new SolidColorBrush(Color.FromRgb(red, green, blue));
            brush.Freeze();
            return brush;
        }

        public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
            (value as string)?.Trim().ToLowerInvariant() switch
            {
                "bugfix" or "bug fix" or "fix" or "overhaul" => Correction,
                "addition" or "feature" => Addition,
                "tweak" or "improvement" or "optimization" => Improvement,
                "adjustment" or "suggestion" or "ammendment" or "amendment" => Change,
                _ => Other
            };

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
            Binding.DoNothing;
    }
}
