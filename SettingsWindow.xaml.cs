using System;
using System.ComponentModel;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using ClipJoin.Services;

namespace ClipJoin
{
    public partial class SettingsWindow : Window
    {
        private readonly AppSettings _settings = AppSettings.Load();
        private bool _keyVisible;
        private bool _closeWhenIdle;
        private CancellationTokenSource? _testCts;
        private CancellationTokenSource? _redeployCts;

        public SettingsWindow()
        {
            InitializeComponent();
            LoadSettings();
            UpdateFFmpegPathLabel();
        }

        public void ShowAiSettings() => AiTab.IsSelected = true;

        private void UpdateFFmpegPathLabel()
        {
            var ffmpeg = FFmpegHelper.FindFFmpeg() ?? "未找到";
            var ffprobe = FFmpegHelper.FindFFprobe() ?? "未找到";
            var suffix = FFmpegHelper.NeedsLegacyBuild() ? "\n当前系统需要兼容版。" : "";
            FFmpegPathText.Text = $"FFmpeg　{ffmpeg}\nFFprobe　{ffprobe}{suffix}";
        }

        private void LoadSettings()
        {
            EndpointTextBox.Text = _settings.ApiEndpoint;
            ApiKeyPasswordBox.Password = _settings.ApiKey;
            ModelTextBox.Text = _settings.Model;
            ModelHint.Text = $"留空时使用 {AppSettings.DefaultModel}。";
            CompressCoversBox.IsChecked = _settings.CompressCovers;
            KeepSourceSizesBox.IsChecked = _settings.KeepSourceSizes;
            ConcurrentGroupsBox.SelectedIndex = _settings.MaxConcurrentGroups;
            CoverHint.Text = $"仅处理输出副本。长边最多 {CoverExporter.LongSide} 像素，短边最多 {CoverExporter.ShortSide} 像素，等比缩小，不放大。" +
                "静态不透明图片可转为 JPEG，动图保留原文件。压缩失败或体积未减小时保留原图。";

            switch (_settings.DefaultConflictResolution)
            {
                case ConflictResolution.Skip:      ConflictSkipRadio.IsChecked      = true; break;
                case ConflictResolution.Overwrite: ConflictOverwriteRadio.IsChecked = true; break;
                case ConflictResolution.Rename:    ConflictRenameRadio.IsChecked    = true; break;
                default:                           ConflictAskRadio.IsChecked       = true; break;
            }

            if (_settings.LoadWarning is { } warning)
                ShowStatus(warning, false);
        }

        private bool ReadSettings(bool requireAi)
        {
            _settings.ApiEndpoint = EndpointTextBox.Text.Trim();
            _settings.ApiKey = (_keyVisible ? ApiKeyTextBox.Text : ApiKeyPasswordBox.Password).Trim();
            _settings.Model = string.IsNullOrWhiteSpace(ModelTextBox.Text)
                ? AppSettings.DefaultModel : ModelTextBox.Text.Trim();
            _settings.CompressCovers = CompressCoversBox.IsChecked == true;
            _settings.KeepSourceSizes = KeepSourceSizesBox.IsChecked == true;
            _settings.MaxConcurrentGroups = Math.Max(0, ConcurrentGroupsBox.SelectedIndex);
            _settings.DefaultConflictResolution = ConflictSkipRadio.IsChecked == true ? ConflictResolution.Skip
                : ConflictOverwriteRadio.IsChecked == true ? ConflictResolution.Overwrite
                : ConflictRenameRadio.IsChecked == true ? ConflictResolution.Rename
                : ConflictResolution.Ask;

            if ((requireAi || _settings.ApiKey.Length > 0) && _settings.GetAiValidationError() is { } error)
            {
                ShowAiSettings();
                ShowStatus(error, false);
                return false;
            }
            return true;
        }

        private void ToggleKeyVisibility_Click(object sender, RoutedEventArgs e)
        {
            _keyVisible = !_keyVisible;
            if (_keyVisible)
            {
                ApiKeyTextBox.Text = ApiKeyPasswordBox.Password;
                ApiKeyPasswordBox.Visibility = Visibility.Collapsed;
                ApiKeyTextBox.Visibility = Visibility.Visible;
                ApiKeyTextBox.Focus();
                ApiKeyTextBox.CaretIndex = ApiKeyTextBox.Text.Length;
                ToggleKeyBtn.Content = "隐藏";
            }
            else
            {
                ApiKeyPasswordBox.Password = ApiKeyTextBox.Text;
                ApiKeyTextBox.Clear();
                ApiKeyTextBox.Visibility = Visibility.Collapsed;
                ApiKeyPasswordBox.Visibility = Visibility.Visible;
                ApiKeyPasswordBox.Focus();
                ToggleKeyBtn.Content = "显示";
            }
        }

        private void AiInputChanged(object sender, RoutedEventArgs e)
        {
            if (IsLoaded) StatusText.Visibility = Visibility.Collapsed;
        }

        private async void TestConnection_Click(object sender, RoutedEventArgs e)
        {
            if (_testCts != null)
            {
                _testCts.Cancel();
                return;
            }
            if (!ReadSettings(requireAi: true)) return;

            using var cts = new CancellationTokenSource();
            _testCts = cts;
            UpdateButtons();
            ShowStatus("正在测试连接…", true);

            try
            {
                await new AiSortService().TestConnectionAsync(_settings, cts.Token);
                ShowStatus("连接成功，模型已返回有效内容。", true);
            }
            catch (OperationCanceledException)
            {
                ShowStatus(cts.IsCancellationRequested ? "已取消测试。" : "连接超时，请检查网络或端点地址。", false);
            }
            catch (Exception ex)
            {
                ShowStatus($"连接失败，{ex.Message}", false);
            }
            finally
            {
                _testCts = null;
                UpdateButtons();
            }
        }

        private void Save_Click(object sender, RoutedEventArgs e)
        {
            if (!ReadSettings(requireAi: false)) return;
            try
            {
                _settings.Save();
                DialogResult = true;
            }
            catch (Exception ex)
            {
                ShowStatus($"保存失败，{ex.Message}", false);
            }
        }

        private async void RedeployFFmpeg_Click(object sender, RoutedEventArgs e)
        {
            if (_redeployCts != null)
            {
                CancelDeployment();
                return;
            }

            var result = MessageBox.Show(this,
                "将下载并检查 FFmpeg 和 FFprobe，再替换本地版本。部署完成后立即生效。\n\n确定继续？",
                "重新部署 FFmpeg", MessageBoxButton.OKCancel, MessageBoxImage.Question);

            if (result != MessageBoxResult.OK) return;

            using var cts = new CancellationTokenSource();
            _redeployCts = cts;
            UpdateButtons();
            RedeployProgress.Visibility = Visibility.Visible;
            RedeployStatusText.Visibility = Visibility.Visible;
            RedeployProgress.Value = 0;
            RedeployStatusText.Foreground = Brushes.DarkGoldenrod;

            try
            {
                var progress = new Progress<(string message, double percent)>(report =>
                {
                    if (_redeployCts != cts || cts.IsCancellationRequested) return;
                    RedeployStatusText.Text = report.message;
                    RedeployProgress.Value = report.percent;
                });
                await FFmpegHelper.DownloadAndInstallAsync(progress, cts.Token);

                RedeployProgress.Value = 100;
                RedeployStatusText.Foreground = Brushes.DarkGreen;
                RedeployStatusText.Text = "FFmpeg 部署成功。";
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested)
            {
                RedeployStatusText.Text = "已取消部署。";
            }
            catch (Exception ex)
            {
                RedeployStatusText.Foreground = Brushes.Firebrick;
                RedeployStatusText.Text = $"部署失败，{ex.Message}";
            }
            finally
            {
                _redeployCts = null;
                RedeployProgress.Visibility = Visibility.Collapsed;
                UpdateFFmpegPathLabel();
                UpdateButtons();
            }
        }

        private void CancelDeployment()
        {
            RedeployFFmpegBtn.IsEnabled = false;
            RedeployStatusText.Text = "正在取消部署…";
            _redeployCts?.Cancel();
        }

        private void UpdateButtons()
        {
            OutputTab.IsEnabled = _testCts == null && _redeployCts == null;
            AiTab.IsEnabled = _redeployCts == null;
            ToolTab.IsEnabled = _testCts == null;
            AiFields.IsEnabled = _testCts == null;
            TestBtn.IsEnabled = _redeployCts == null;
            TestBtn.Content = _testCts == null ? "测试连接" : "取消测试";
            RedeployFFmpegBtn.IsEnabled = _testCts == null;
            RedeployFFmpegBtn.Content = _redeployCts == null ? "重新部署" : "取消部署";
            SaveBtn.IsEnabled = _testCts == null && _redeployCts == null;

            if (_closeWhenIdle && SaveBtn.IsEnabled)
                Dispatcher.InvokeAsync(() => { if (IsLoaded) Close(); });
        }

        protected override void OnClosing(CancelEventArgs e)
        {
            base.OnClosing(e);
            if (e.Cancel || (_testCts == null && _redeployCts == null)) return;

            // Keep the owner disabled until the pending operation releases its resources.
            e.Cancel = true;
            _closeWhenIdle = true;
            _testCts?.Cancel();
            if (_redeployCts != null) CancelDeployment();
        }

        private void ShowStatus(string message, bool success)
        {
            StatusText.Text = message;
            StatusText.Foreground = success ? Brushes.DarkGreen : Brushes.Firebrick;
            StatusText.Visibility = Visibility.Visible;
        }
    }
}
