using System;
using System.Globalization;
using System.IO;
using System.Windows.Data;

namespace DivaModManager.UI
{
    public class FileNameConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
            value is string path ? Path.GetFileNameWithoutExtension(path) : String.Empty;

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
            Binding.DoNothing;
    }

    public class PathNameConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            if (value is not string path)
                return String.Empty;
            var config = Global.config;
            if (String.IsNullOrEmpty(config?.CurrentGame))
                return path;
            var root = config.Configs?.TryGetValue(config.CurrentGame, out var game) == true
                ? game?.ModsFolder : null;
            if (String.IsNullOrEmpty(root))
                root = Path.Combine(Global.assemblyLocation, "Mods", config.CurrentGame);

            root = Path.TrimEndingDirectorySeparator(root);
            if (String.Equals(path, root, StringComparison.OrdinalIgnoreCase))
                return "模组目录";
            return path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                ? "模组目录" + path[root.Length..] : path;
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
            Binding.DoNothing;
    }
}
