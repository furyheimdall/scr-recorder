using System;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Threading;
using ScrRecorder.Services;

namespace ScrRecorder.Views;

internal partial class TranscodeWindow : Window
{
    private readonly TranscodeSource _source;
    private TranscodePlan? _plan;
    private CancellationTokenSource? _job;
    private string _mbps, _percent = "50";
    private bool _ready, _byPercent, _syncingSize, _fromWidth = true;
    internal string? OutputPath { get; private set; }

    internal TranscodeWindow(TranscodeSource source)
    {
        _source = source;
        InitializeComponent();
        MaxHeight = Math.Max(300, SystemParameters.WorkArea.Height - 32);
        FileText.Text = Path.GetFileName(source.Path);
        FileText.ToolTip = source.Path;
        SourceText.Text = $"원본  {source.Width} × {source.Height}  ·  {source.Duration:hh\\:mm\\:ss}  ·  {Size(source.Bytes)}";
        WidthBox.Text = source.Width.ToString(CultureInfo.CurrentCulture);
        HeightBox.Text = source.Height.ToString(CultureInfo.CurrentCulture);
        ResolutionHint.Text = $"원본 비율 고정 · 한쪽을 바꾸면 다른 쪽도 맞춰집니다. 최대 {source.Width} × {source.Height}";
        ModeBox.ItemsSource = new[] { "목표 영상 비트레이트", "원본 대비 용량" };
        ModeBox.SelectedIndex = 0;
        _mbps = Math.Clamp(source.Bytes * 4d / source.Duration.TotalSeconds / 1_000_000, 0.1, 200).ToString("0.##", CultureInfo.CurrentCulture);
        ValueBox.Text = _mbps;
        ValueLabel.Text = "영상 비트레이트 (Mbps)";
        _ready = true;
        UpdateEstimate();
    }

    private void ModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready) return;
        if (_byPercent) _percent = ValueBox.Text; else _mbps = ValueBox.Text;
        _byPercent = ModeBox.SelectedIndex == 1;
        ValueLabel.Text = _byPercent ? "원본 대비 용량 (%)" : "영상 비트레이트 (Mbps)";
        ValueBox.Text = _byPercent ? _percent : _mbps;
        UpdateEstimate();
    }

    private void ValueChanged(object sender, TextChangedEventArgs e)
    {
        if (_ready && _job is null) UpdateEstimate();
    }

    private void DimensionChanged(object sender, TextChangedEventArgs e)
    {
        if (!_ready || _syncingSize) return;
        _fromWidth = sender == WidthBox;
        UpdateEstimate();
    }

    private void UpdateEstimate()
    {
        _plan = null;
        try
        {
            var edited = _fromWidth ? WidthBox : HeightBox;
            var linked = _fromWidth ? HeightBox : WidthBox;
            _syncingSize = true;
            if (!int.TryParse(edited.Text, NumberStyles.None, CultureInfo.CurrentCulture, out int pixels))
            {
                linked.Clear();
                throw new ArgumentException("가로 또는 세로에 픽셀 수를 입력하세요.");
            }
            (int Width, int Height) size;
            try { size = Transcoder.Fit(_source, _fromWidth, pixels); }
            catch (ArgumentException) { linked.Clear(); throw; }
            int bounded = _fromWidth ? size.Width : size.Height;
            if (pixels != bounded) { edited.Text = bounded.ToString(CultureInfo.CurrentCulture); edited.CaretIndex = edited.Text.Length; }
            linked.Text = (_fromWidth ? size.Height : size.Width).ToString(CultureInfo.CurrentCulture);
            if (!double.TryParse(ValueBox.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out double value) || !double.IsFinite(value))
                throw new ArgumentException("목표값에 숫자를 입력하세요.");
            _plan = Transcoder.Plan(_source, size, _byPercent, value);
            Estimate.Text = $"약 {Size(_plan.EstimatedBytes)}  ·  원본의 {_plan.EstimatedBytes * 100d / _source.Bytes:0.#}%";
            string chroma = ((_plan.Width | _plan.Height) & 1) == 0 ? "" : "\n홀수 해상도는 H.264 4:4:4로 저장되어 일부 플레이어에서 재생이 제한될 수 있습니다.";
            Details.Text = $"{_plan.Width} × {_plan.Height}  ·  H.264 {_plan.VideoKbps / 1000d:0.###} Mbps  ·  {(_source.HasAudio ? "AAC 128 kbps" : "오디오 없음")}{chroma}";
            Status.Text = "";
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or OverflowException)
        {
            Estimate.Text = "예상 용량 —";
            Details.Text = error.Message;
        }
        finally { _syncingSize = false; }
        ConvertButton.IsEnabled = _plan is not null && _job is null;
    }

    private async void ConvertClicked(object sender, RoutedEventArgs e)
    {
        if (_job is not null || _plan is not { } plan) return;
        using var job = new CancellationTokenSource();
        _job = job;
        Options.IsEnabled = ConvertButton.IsEnabled = false;
        Dismiss.Content = "변환 취소";
        ProgressBar.Visibility = Visibility.Visible;
        ProgressBar.Value = 0;
        Status.Text = "변환 중 · 0%";
        var progress = new Progress<double>(fraction =>
        {
            if (!ReferenceEquals(job, _job) || job.IsCancellationRequested) return;
            ProgressBar.Value = Math.Clamp(fraction, 0, 1);
            Status.Text = $"변환 중 · {ProgressBar.Value:P0}";
        });
        try { OutputPath = await Transcoder.ConvertAsync(_source, plan, progress, job.Token); }
        catch (OperationCanceledException) when (job.IsCancellationRequested) { }
        catch (Exception error) { Status.Text = $"변환 실패: {error.Message}"; }
        finally
        {
            _job = null;
            if (OutputPath is not null || job.IsCancellationRequested) Close();
            else
            {
                Options.IsEnabled = ConvertButton.IsEnabled = true;
                Dismiss.Content = "닫기";
                ProgressBar.Visibility = Visibility.Collapsed;
            }
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (_job is { } job)
        {
            e.Cancel = true;
            job.Cancel();
            Status.Text = "변환 취소 중…";
            Dismiss.IsEnabled = false;
        }
        base.OnClosing(e);
    }

    private void DismissClicked(object sender, RoutedEventArgs e) => Close();
    private static string Size(long bytes) => bytes >= 1L << 30 ? $"{bytes / (double)(1L << 30):0.##} GiB" : $"{bytes / (double)(1L << 20):0.##} MiB";
}
