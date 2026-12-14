using System.Windows;

namespace ClipJoin;

public partial class SubdirConfirmDialog : Window
{
    public bool Confirmed => DialogResult == true;

    public SubdirConfirmDialog(int groupCount, IEnumerable<(string Name, int VideoCount)> groups)
    {
        InitializeComponent();
        TitleText.Text = "确认分组方式";
        SubtitleText.Text = $"共发现 {groupCount} 个包含视频的文件夹";
        GroupList.ItemsSource = groups.Select(g => new
        {
            g.Name,
            CountLabel = $"{g.VideoCount} 个视频"
        }).ToList();
    }

    private void ConfirmBtn_Click(object sender, RoutedEventArgs e) => DialogResult = true;
}
