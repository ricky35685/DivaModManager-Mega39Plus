using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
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
        private readonly bool needsInput;
        private bool byId;

        internal SongPackDialog(Window owner, string title, string prompt, string action,
            string input = null, IReadOnlyList<PackOption> options = null, bool acceptPage = false,
            bool requireSelection = false, string noMatches = null, bool allowBlank = false)
        {
            InitializeComponent();
            Owner = owner;
            MaxHeight = Math.Max(MinHeight, SystemParameters.WorkArea.Height - 24);
            Title = Heading.Text = title;
            Prompt.Text = prompt;
            Accept.Content = action;
            this.action = action;
            this.noMatches = noMatches;
            this.options = options;
            this.acceptPage = acceptPage;
            this.requireSelection = requireSelection;
            needsInput = input != null && options == null && !allowBlank;
            InputArea.Visibility = Input.Visibility = input == null ? Visibility.Collapsed : Visibility.Visible;
            Choices.Visibility = options == null ? Visibility.Collapsed : Visibility.Visible;
            AutomationProperties.SetName(Input, options == null ? title : "筛选可选项");
            if (options != null && input != null)
            {
                PackSearchInput.Attach(this, Input, Choices);
                InputHint.Text = acceptPage ? "搜索名称、作者，或粘贴发布页链接    Ctrl+F" : "输入关键词筛选    Ctrl+F";
                Input.ToolTip = "按 Ctrl+F 搜索，按 ↓ 进入列表，按 Esc 清空。";
            }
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
        internal int SelectedPageId => Selected is int id ? id : PackPage.TryParseInput(Answer, out var key) ? key : 0;

        private void Input_Changed(object sender, TextChangedEventArgs e) => UpdateChoices();

        private void UpdateChoices()
        {
            if (options == null)
            {
                SetAcceptEnabled();
                return;
            }
            var query = Answer;
            InputHint.Visibility = Input.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            byId = acceptPage && PackPage.TryParseInput(query, out _);
            var filtered = query.Length == 0 ? options : options.Where(item =>
                item.Title?.Contains(query, StringComparison.OrdinalIgnoreCase) == true ||
                item.Detail?.Contains(query, StringComparison.OrdinalIgnoreCase) == true).ToArray();
            Choices.ItemsSource = filtered;
            Choices.SelectedIndex = filtered.Count > 0 && !requireSelection && !byId ? 0 : -1;
            EmptyHint.Visibility = byId || filtered.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            EmptyHint.Text = byId ? "将按输入的发布页地址或编号查找。" :
                acceptPage ? "在已缓存的目录中找不到。可粘贴发布页地址，或先同步完整目录。" :
                noMatches ?? "没有可关联的本地曲包，请检查目录是否已关联。";
            SetAcceptEnabled();
        }

        private void SetAcceptEnabled()
        {
            Accept.Content = (Choices.SelectedItem as PackOption)?.Action ?? action;
            Accept.IsEnabled = options == null ? !needsInput || Answer.Length > 0 : Selected != null || byId;
        }

        private void Choices_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (byId)
                EmptyHint.Visibility = Selected == null ? Visibility.Visible : Visibility.Collapsed;
            SetAcceptEnabled();
        }

        private void Accept_Click(object sender, RoutedEventArgs e) => DialogResult = true;

        private void Choices_DoubleClick(object sender, MouseButtonEventArgs e)
        {
            if (!requireSelection && Selected != null &&
                ItemsControl.ContainerFromElement(Choices, e.OriginalSource as DependencyObject) != null)
                DialogResult = true;
        }
    }
}
