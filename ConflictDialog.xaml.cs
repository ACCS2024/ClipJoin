using System.Windows;
using ClipJoin.Services;

namespace ClipJoin;

public partial class ConflictDialog : Window
{
    public bool Confirmed => DialogResult == true;
    public ConflictResolution SelectedResolution { get; private set; } = ConflictResolution.Skip;
    public bool RememberChoice => RememberCheck.IsChecked == true;

    public ConflictDialog(IReadOnlyList<ConflictItem> conflicts)
    {
        InitializeComponent();
        TitleText.Text = $"发现 {conflicts.Count} 个输出文件已存在";
        SubtitleText.Text = "请检查以下文件，选择遇到同名文件时的处理方式。";
        ConflictList.ItemsSource = conflicts;
    }

    private void ConfirmBtn_Click(object sender, RoutedEventArgs e)
    {
        SelectedResolution = RadioOverwrite.IsChecked == true
            ? ConflictResolution.Overwrite
            : RadioRename.IsChecked == true
                ? ConflictResolution.Rename
                : ConflictResolution.Skip;
        DialogResult = true;
    }
}
