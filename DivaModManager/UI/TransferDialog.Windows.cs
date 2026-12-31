using System;
using System.Collections.Generic;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using DivaModManager.SongPacks;

namespace DivaModManager.UI
{
    internal static partial class TransferDialog
    {
        internal static void Prepare(Window window)
        {
            var area = SystemParameters.WorkArea;
            window.MaxHeight = Math.Min(window.MaxHeight, Math.Max(window.MinHeight, area.Height - 24));
            window.Width = Math.Min(window.Width, Math.Max(window.MinWidth, area.Width - 24));
            if (Application.Current is { } app && app.Dispatcher.CheckAccess() &&
                app.MainWindow is { IsVisible: true, IsActive: true } owner &&
                owner != window && owner.WindowState != WindowState.Minimized)
            {
                window.Owner = owner;
                window.WindowStartupLocation = WindowStartupLocation.CenterOwner;
            }
        }

        internal static void Choose<T>(IReadOnlyList<T> entries, ListView list, Button accept, Button cancel,
            TextBlock hint, string emptyMessage, Action<T> choose) where T : class
        {
            list.ItemsSource = entries;
            accept.IsEnabled = false;
            cancel.Click += (_, _) => Window.GetWindow(cancel)?.Close();
            if (entries.Count == 0)
            {
                hint.Text = emptyMessage;
                list.Visibility = accept.Visibility = Visibility.Collapsed;
                if (typeof(T) == typeof(TransferFile) && Window.GetWindow(list) is { } window)
                {
                    window.MinHeight = 202;
                    window.ResizeMode = ResizeMode.CanMinimize;
                }
                cancel.Content = "关闭";
                cancel.Loaded += (_, _) => cancel.Focus();
                return;
            }

            void Accept()
            {
                if (list.SelectedItem is T selection)
                    choose(selection);
            }

            list.SelectionChanged += (_, _) => accept.IsEnabled = list.SelectedItem is T;
            accept.Click += (_, _) => Accept();
            list.PreviewKeyDown += (_, args) =>
            {
                if (args.Key != Key.Enter || Keyboard.Modifiers != ModifierKeys.None) return;
                args.Handled = true;
                Accept();
            };
            list.MouseDoubleClick += (_, args) =>
            {
                if (args.ChangedButton != MouseButton.Left ||
                    args.OriginalSource is not DependencyObject source ||
                    ItemsControl.ContainerFromElement(list, source) is not ListViewItem { IsSelected: true })
                    return;
                args.Handled = true;
                Accept();
            };
            list.Loaded += (_, _) => list.Focus();
        }

        internal static void ShowPreview(Image image, Uri source)
        {
            if (!PackSource.IsWebUrl(source))
            {
                image.Visibility = Visibility.Collapsed;
                return;
            }

            image.ImageFailed += (_, args) =>
            {
                args.Handled = true;
                image.Visibility = Visibility.Collapsed;
            };
            try
            {
                var bitmap = new BitmapImage();
                bitmap.BeginInit();
                bitmap.UriSource = source;
                bitmap.DecodePixelWidth = 800;
                bitmap.EndInit();
                image.Source = bitmap;
            }
            catch (Exception error) when (error is IOException or ArgumentException or
                InvalidOperationException or NotSupportedException or FormatException or System.Net.WebException)
            {
                image.Visibility = Visibility.Collapsed;
            }
        }
    }
}
