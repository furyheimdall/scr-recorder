using System;
using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using ScrRecorder.Services;
using ScrRecorder.Views;

namespace ScrRecorder;

public partial class MainWindow
{
    private bool _transcoding;

    private void RecentSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_uiReady) RefreshUi();
    }

    private async void TranscodeClicked(object sender, RoutedEventArgs e)
    {
        if (!TranscodeButton.IsEnabled || _transcoding || _operation is { IsCompleted: false } || RecentFilesListBox.SelectedItem is not RecentFile file) return;
        _transcoding = true;
        RefreshUi();
        try
        {
            ClearMessage();
            StatusText.Text = "원본 영상 정보 읽는 중…";
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var source = await Transcoder.ProbeAsync(file.Path, timeout.Token);
            if (_closeRequested) return;
            var dialog = new TranscodeWindow(source) { Owner = this };
            dialog.ShowDialog();
            if (dialog.OutputPath is { } path)
            {
                RefreshRecentFiles(path);
                StatusText.Text = $"변환 완료 · {Path.GetFileName(path)} · {FormatSize(new FileInfo(path).Length)}";
            }
            else StatusText.Text = "변환하지 않았습니다. 원본 파일은 그대로입니다.";
        }
        catch (Exception error)
        {
            ShowError(error is OperationCanceledException ? "원본 영상 정보를 제한 시간 안에 읽지 못했습니다." : $"트랜스코딩을 열지 못했습니다: {error.Message}");
            StatusText.Text = "원본 파일은 변경하지 않았습니다.";
        }
        finally { _transcoding = false; if (!_closeRequested) RefreshUi(); }
    }
}
