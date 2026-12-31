using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using DivaModManager.SongPacks;

namespace DivaModManager.UI
{
    internal sealed record PackOption(string Title, string Detail, object Value, string Action = null);

    public partial class SongPackDialog : Window
    {
        private readonly IReadOnlyList<PackOption> options;
        private readonly bool acceptPage;
        private readonly bool requireSelection;
        private readonly string action;
        private readonly string noMatches;

        internal SongPackDialog(Window owner, string title, string prompt, string action,
            string input = null, IReadOnlyList<PackOption> options = null, bool acceptPage = false,
            bool requireSelection = false, string noMatches = null)
        {
            InitializeComponent();
            Owner = owner;
            Title = Heading.Text = title;
            Prompt.Text = prompt;
            Accept.Content = action;
            this.action = action;
            this.noMatches = noMatches;
            this.options = options;
            this.acceptPage = acceptPage;
            this.requireSelection = requireSelection;
            Input.Visibility = input == null ? Visibility.Collapsed : Visibility.Visible;
            Choices.Visibility = options == null ? Visibility.Collapsed : Visibility.Visible;
            Input.Text = input ?? String.Empty;
            UpdateChoices();
            Loaded += (_, _) =>
            {
                if (Input.Visibility == Visibility.Visible)
                {
                    Input.Focus();
                    Input.SelectAll();
                }
                else if (options != null)
                    Choices.Focus();
            };
        }

        internal string Answer => Input.Text.Trim();
        internal object Selected => (Choices.SelectedItem as PackOption)?.Value;

        private void Input_Changed(object sender, TextChangedEventArgs e) => UpdateChoices();

        private void UpdateChoices()
        {
            if (options == null)
                return;
            var filtered = options.Where(item =>
                item.Title.Contains(Answer, StringComparison.OrdinalIgnoreCase) ||
                item.Detail.Contains(Answer, StringComparison.OrdinalIgnoreCase)).ToArray();
            Choices.ItemsSource = filtered;
            var byId = acceptPage && PackPage.TryParse(Answer, out _);
            if (filtered.Length > 0 && !requireSelection && !byId)
                Choices.SelectedIndex = 0;
            EmptyHint.Visibility = byId || filtered.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            EmptyHint.Text = byId ? "将按输入的发布页地址或编号查找。" :
                acceptPage ? "在已缓存的目录中找不到。可粘贴发布页地址，或先同步完整目录。" :
                noMatches ?? "没有可关联的本地曲包，请检查目录是否已关联。";
            SetAcceptEnabled();
        }

        private void SetAcceptEnabled()
        {
            Accept.Content = (Choices.SelectedItem as PackOption)?.Action ?? action;
            Accept.IsEnabled = options == null || Selected != null ||
                (acceptPage && PackPage.TryParse(Answer, out _));
        }

        private void Choices_Changed(object sender, SelectionChangedEventArgs e) => SetAcceptEnabled();

        private void Accept_Click(object sender, RoutedEventArgs e) => DialogResult = true;

        private void Choices_DoubleClick(object sender, MouseButtonEventArgs e)
        {
            if (!requireSelection && Selected != null &&
                ItemsControl.ContainerFromElement(Choices, e.OriginalSource as DependencyObject) != null)
                DialogResult = true;
        }
    }
}
