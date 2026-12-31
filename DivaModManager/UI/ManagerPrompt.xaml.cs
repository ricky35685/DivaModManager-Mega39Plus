using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace DivaModManager
{
    internal partial class ManagerPrompt : Window
    {
        private readonly MessageBoxResult affirmative;
        private MessageBoxResult result;

        private ManagerPrompt(string message, string title, MessageBoxButton buttons,
            MessageBoxImage icon, MessageBoxResult defaultResult)
        {
            InitializeComponent();
            Title = Heading.Text = String.IsNullOrWhiteSpace(title) ? "提示" : title;
            Body.Text = message;
            Heading.Foreground = icon switch
            {
                MessageBoxImage.Error => Brushes.LightSalmon,
                MessageBoxImage.Warning => Brushes.PeachPuff,
                _ => (Brush)FindResource("Accent")
            };

            bool question = buttons is MessageBoxButton.YesNo or MessageBoxButton.YesNoCancel;
            bool allowCancel = buttons is MessageBoxButton.OKCancel or MessageBoxButton.YesNoCancel;
            affirmative = question ? MessageBoxResult.Yes : MessageBoxResult.OK;
            result = allowCancel ? MessageBoxResult.Cancel : question ? MessageBoxResult.No : MessageBoxResult.OK;
            Accept.Content = question ? "是" : "确定";
            Reject.Visibility = question ? Visibility.Visible : Visibility.Collapsed;
            CancelButton.Visibility = allowCancel ? Visibility.Visible : Visibility.Collapsed;

            // Closing a confirmation (or pressing Escape) must never approve a write.
            Button safe = allowCancel ? CancelButton : question ? Reject : Accept;
            safe.IsCancel = true;
            Button initial = defaultResult == affirmative ? Accept :
                defaultResult == MessageBoxResult.No && question ? Reject : safe;
            initial.IsDefault = true;
            Loaded += (_, _) => initial.Focus();
        }

        private void Cancel_Click(object sender, RoutedEventArgs e) => Close();
        private void Reject_Click(object sender, RoutedEventArgs e) { result = MessageBoxResult.No; Close(); }
        private void Accept_Click(object sender, RoutedEventArgs e) { result = affirmative; Close(); }

        internal static MessageBoxResult Show(string message, string caption = null,
            MessageBoxButton buttons = MessageBoxButton.OK, MessageBoxImage icon = MessageBoxImage.None,
            MessageBoxResult defaultResult = MessageBoxResult.None) =>
            Show(null, message, caption, buttons, icon, defaultResult);

        internal static MessageBoxResult Show(Window owner, string message, string caption = null,
            MessageBoxButton buttons = MessageBoxButton.OK, MessageBoxImage icon = MessageBoxImage.None,
            MessageBoxResult defaultResult = MessageBoxResult.None)
        {
            var app = Application.Current;
            if (app == null || app.Dispatcher.HasShutdownStarted)
                return buttons == MessageBoxButton.YesNo ? MessageBoxResult.No : MessageBoxResult.Cancel;
            if (!app.Dispatcher.CheckAccess())
                return app.Dispatcher.Invoke(() => Show(owner, message, caption, buttons, icon, defaultResult));
            owner ??= app.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive) ?? app.MainWindow;
            var prompt = new ManagerPrompt(message, caption, buttons, icon, defaultResult);
            if (owner?.IsVisible == true)
                prompt.Owner = owner;
            else
                prompt.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            prompt.ShowDialog();
            return prompt.result;
        }
    }
}
