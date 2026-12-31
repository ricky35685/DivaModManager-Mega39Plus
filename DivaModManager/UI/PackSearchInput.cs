using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace DivaModManager.UI
{
    // Keep the same shortcuts in the feed, the batch review, the file picker
    // and the preview. A search never triggers a download or confirmation.
    internal static class PackSearchInput
    {
        internal static void Attach(Window window, TextBox input, ListBox results)
        {
            window.PreviewKeyDown += (_, e) =>
            {
                if (e.Handled || !input.IsEnabled || !input.IsVisible)
                    return;
                if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
                {
                    input.Focus();
                    input.SelectAll();
                    e.Handled = true;
                }
                else if (input.IsKeyboardFocusWithin && Keyboard.Modifiers == ModifierKeys.None)
                {
                    if (e.Key == Key.Escape && input.Text.Length != 0)
                    {
                        input.Clear();
                        e.Handled = true;
                    }
                    else if (e.Key == Key.Down && results.HasItems && results.IsEnabled)
                    {
                        if (results.SelectedIndex < 0)
                            results.SelectedIndex = 0;
                        results.ScrollIntoView(results.SelectedItem);
                        if (results.ItemContainerGenerator.ContainerFromIndex(results.SelectedIndex) is ListBoxItem item)
                            item.Focus();
                        else
                            results.Focus();
                        e.Handled = true;
                    }
                }
            };
        }
    }
}
