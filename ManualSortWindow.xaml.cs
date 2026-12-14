using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using ClipJoin.Services;

namespace ClipJoin;

public partial class ManualSortWindow : Window
{
    private sealed class FileItem(string path) : INotifyPropertyChanged
    {
        public string FullPath { get; } = path;
        public string FileName { get; } = Path.GetFileName(path);
        public int Index { get; private set; }
        public event PropertyChangedEventHandler? PropertyChanged;

        public void SetIndex(int index)
        {
            if (Index == index) return;
            Index = index;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Index)));
        }
    }

    private readonly FolderAnalysis _analysis;
    private readonly ObservableCollection<FileItem>[] _orders;
    private const string DragFormat = "ClipJoin.ManualSort";
    private bool _dragging;
    private Point _dragStartPoint;
    private FileItem? _dragItem;
    private bool _pendingSingleClick;
    private ListBoxItem? _dropTarget;

    public FolderAnalysis? Result { get; private set; }

    public ManualSortWindow(FolderAnalysis analysis)
    {
        _analysis = analysis;
        // Group names need not be unique (e.g. a folder and its same-named child).
        _orders = analysis.Groups.Select(g => BuildFileItems(g.VideoFiles)).ToArray();
        InitializeComponent();

        GroupSelectorPanel.Visibility = _orders.Length > 1 ? Visibility.Visible : Visibility.Collapsed;
        GroupComboBox.ItemsSource = analysis.Groups
            .Select((g, i) => $"{i + 1}. {g.Name}（{g.VideoFiles.Count} 个文件）")
            .ToList();
        GroupComboBox.SelectedIndex = _orders.Length > 0 ? 0 : -1;
        ConfirmBtn.IsEnabled = _orders.Any(files => files.Count > 0);
        UpdateButtons();
    }

    private static ObservableCollection<FileItem> BuildFileItems(IEnumerable<string> paths)
    {
        var items = new ObservableCollection<FileItem>(paths.Select(path => new FileItem(path)));
        RefreshIndices(items);
        return items;
    }

    private static void RefreshIndices(ObservableCollection<FileItem> items)
    {
        for (int i = 0; i < items.Count; i++)
            items[i].SetIndex(i + 1);
    }

    private ObservableCollection<FileItem>? CurrentItems => FileListBox.ItemsSource as ObservableCollection<FileItem>;

    private void GroupComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        int index = GroupComboBox.SelectedIndex;
        if (index < 0) return;

        GroupComboBox.ToolTip = _analysis.Groups[index].SourceDir;
        FileListBox.ItemsSource = _orders[index];
        if (_orders[index].Count > 0)
            FileListBox.ScrollIntoView(_orders[index][0]);

        UpdateButtons();
    }

    private void UpdateButtons()
    {
        int count = FileListBox.Items.Count;
        var selected = FileListBox.SelectedItems;
        int first = count, last = 0;
        foreach (FileItem item in selected)
        {
            first = Math.Min(first, item.Index);
            last = Math.Max(last, item.Index);
        }

        MoveUpBtn.IsEnabled = MoveToTopBtn.IsEnabled = last > selected.Count;
        MoveDownBtn.IsEnabled = MoveToBottomBtn.IsEnabled = first <= count - selected.Count && selected.Count > 0;
        ResetBtn.IsEnabled = count > 1;
    }

    private void FileListBox_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateButtons();

    private void MoveSelected(bool down, int? insertionIndex = null)
    {
        if (CurrentItems is not { } items) return;
        var selected = FileListBox.SelectedItems.Cast<FileItem>().ToHashSet();
        if (selected.Count == 0) return;

        if (insertionIndex is int index)
            ManualOrder.MoveTo(items, selected, index);
        else
            ManualOrder.MoveOne(items, selected, down);

        RefreshIndices(items);
        UpdateButtons();
        FileListBox.ScrollIntoView(down ? items.Last(selected.Contains) : items.First(selected.Contains));
    }

    private void MoveUp_Click(object sender, RoutedEventArgs e) => MoveSelected(false);
    private void MoveDown_Click(object sender, RoutedEventArgs e) => MoveSelected(true);
    private void MoveToTop_Click(object sender, RoutedEventArgs e) => MoveSelected(false, 0);
    private void MoveToBottom_Click(object sender, RoutedEventArgs e) => MoveSelected(true, FileListBox.Items.Count);

    private void Reset_Click(object sender, RoutedEventArgs e)
    {
        int index = GroupComboBox.SelectedIndex;
        if (index < 0) return;

        var paths = _analysis.Groups[index].VideoFiles.OrderBy(path => path, NaturalStringComparer.Instance);
        FileListBox.ItemsSource = _orders[index] = BuildFileItems(paths);
        if (_orders[index].Count > 0)
            FileListBox.ScrollIntoView(_orders[index][0]);
        UpdateButtons();
    }

    private void FileListBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers == ModifierKeys.Control && e.Key is Key.Up or Key.Down)
        {
            bool down = e.Key == Key.Down;
            if (down ? MoveDownBtn.IsEnabled : MoveUpBtn.IsEnabled)
                MoveSelected(down);
            e.Handled = true;
        }
    }

    private ListBoxItem? ContainerFor(object source) => source is DependencyObject element
        ? ItemsControl.ContainerFromElement(FileListBox, element) as ListBoxItem
        : null;

    private void FileListBox_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _dragItem = ContainerFor(e.OriginalSource)?.DataContext as FileItem;
        _dragStartPoint = e.GetPosition(FileListBox);
        // Wait for mouse-up before collapsing an existing multi-selection to one row.
        _pendingSingleClick = _dragItem != null && Keyboard.Modifiers == ModifierKeys.None &&
            FileListBox.SelectedItems.Count > 1 && FileListBox.SelectedItems.Contains(_dragItem);
        if (_pendingSingleClick)
        {
            FileListBox.CaptureMouse();
            e.Handled = true;
        }
    }

    private void FileListBox_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_pendingSingleClick && _dragItem != null)
        {
            FileListBox.ReleaseMouseCapture();
            FileListBox.UnselectAll();
            FileListBox.SelectedItem = _dragItem;
            e.Handled = true;
        }
        _dragItem = null;
        _pendingSingleClick = false;
    }

    private void FileListBox_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _dragItem == null ||
            !FileListBox.SelectedItems.Contains(_dragItem)) return;

        var diff = _dragStartPoint - e.GetPosition(FileListBox);
        if (Math.Abs(diff.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(diff.Y) < SystemParameters.MinimumVerticalDragDistance) return;

        _pendingSingleClick = false;
        _dragItem = null;
        FileListBox.ReleaseMouseCapture();
        _dragging = true;
        try
        {
            // Only the active window can reorder its selection. Never transfer the file objects.
            using var marker = new MemoryStream([1]);
            DragDrop.DoDragDrop(FileListBox, new DataObject(DragFormat, marker), DragDropEffects.Move);
        }
        finally
        {
            _dragging = false;
            ClearDropTarget();
        }
    }

    private void ClearDropTarget()
    {
        _dropTarget?.ClearValue(TagProperty);
        _dropTarget = null;
    }

    private void FileListBox_DragLeave(object sender, DragEventArgs e) => ClearDropTarget();

    private void FileListBox_DragOver(object sender, DragEventArgs e)
    {
        ClearDropTarget();
        e.Effects = DragDropEffects.None;
        e.Handled = true;
        if (!_dragging || !e.Data.GetDataPresent(DragFormat, false) || ContainerFor(e.OriginalSource) is not { } row) return;

        _dropTarget = row;
        row.Tag = e.GetPosition(row).Y < row.ActualHeight / 2 ? "Before" : "After";
        e.Effects = DragDropEffects.Move;
    }

    private void FileListBox_Drop(object sender, DragEventArgs e)
    {
        ClearDropTarget();
        e.Handled = true;
        e.Effects = DragDropEffects.None;
        if (!_dragging || !e.Data.GetDataPresent(DragFormat, false) || ContainerFor(e.OriginalSource) is not { } row) return;

        int index = FileListBox.ItemContainerGenerator.IndexFromContainer(row);
        if (index < 0) return;
        bool after = e.GetPosition(row).Y >= row.ActualHeight / 2;
        MoveSelected(after, after ? index + 1 : index);
        e.Effects = DragDropEffects.Move;
    }

    private void Confirm_Click(object sender, RoutedEventArgs e)
    {
        Result = _analysis with
        {
            Groups = _analysis.Groups.Select((group, index) => group with
            {
                VideoFiles = _orders[index].Select(item => item.FullPath).ToList()
            }).ToList()
        };
        DialogResult = true;
    }
}
