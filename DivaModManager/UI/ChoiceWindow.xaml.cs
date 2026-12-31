using System.Collections.Generic;
using System.Linq;
using System.Windows;

namespace DivaModManager.UI
{
    public partial class ChoiceWindow : Window
    {
        public int? choice;

        public ChoiceWindow(List<Choice> choices, string title = null)
        {
            InitializeComponent();
            TransferDialog.Prepare(this);
            TitleBox.Text = Title = string.IsNullOrWhiteSpace(title) ? "选择操作" : title;
            var options = choices?.Where(item => !string.IsNullOrWhiteSpace(item?.OptionText)).ToArray() ?? [];
            if (options.Length == 0) Hint.Visibility = Visibility.Visible;
            TransferDialog.Choose(options, ChoiceList, Accept, CancelButton, Hint, "当前没有可用的操作。", item =>
            {
                choice = item.Index;
                Close();
            });
        }
    }
}
