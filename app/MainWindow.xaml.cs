using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using Microsoft.Win32;
using ScrRecorder.Models;
using ScrRecorder.Services;
using ScrRecorder.Views;

namespace ScrRecorder;

public partial class MainWindow : Window
{
    private static readonly string SettingsDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ScrRecorder");
    private static readonly string SettingsPath = Path.Combine(SettingsDirectory, "settings.json");
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly RecordingService _recorder = new();
    private IReadOnlyList<DisplayInfo> _displays = Array.Empty<DisplayInfo>();
    private IReadOnlyList<OverlayPlacement.Display> _regionDisplays = Array.Empty<OverlayPlacement.Display>();
    private HotKeyService? _hotKeys;
    private RecordingOverlay? _overlay;
    private bool _recovering;
    private CancellationTokenSource? _setupCancellation;
    private Task? _setupTask;
    private CancellationTokenSource? _encoderCancellation;
    private Task? _encoderTask, _operation, _selectionTask;
    private CaptureRegion _region;
    private CaptureMode _mode;
    private bool _uiReady, _encoderLoading, _isStarting, _isStopping, _isRecording, _selecting, _faulted;
    private bool _closeRequested, _allowClose;
    private WindowState _restoredWindowState = WindowState.Normal;
    private string? _hotKeyWarning;

    public MainWindow()
    {
        InitializeComponent();
        Loaded += StartEngineSetup;
        Closing += CloseAsync;
        _recorder.ProgressChanged += RecordingProgressChanged;
        _recorder.Faulted += RecordingFaulted;
    }

    private void StartEngineSetup(object sender, RoutedEventArgs e)
    {
        Loaded -= StartEngineSetup;
        if (_closeRequested || _uiReady || _setupTask is { IsCompleted: false }) return;
        _setupTask = PrepareRecorderAsync();
    }

    private async Task PrepareRecorderAsync()
    {
        using (var cancellation = new CancellationTokenSource())
        {
            _setupCancellation = cancellation;
            CancellationToken token = cancellation.Token;
            RetryEngineSetupButton.Visibility = Visibility.Collapsed;
            CancelEngineSetupButton.Visibility = Visibility.Visible;
            CancelEngineSetupButton.IsEnabled = true;
            EngineSetupProgress.Visibility = Visibility.Visible;
            EngineSetupProgress.IsIndeterminate = true;
            EngineSetupPercentText.Text = string.Empty;
            EngineSetupStageText.Text = "설치된 FFmpeg 확인 중…";
            if (IsActive) CancelEngineSetupButton.Focus();
            var progress = new Progress<EngineProgress>(update =>
            {
                // A progress notification from a previous attempt can still be queued.
                if (_setupCancellation != cancellation || token.IsCancellationRequested || _closeRequested) return;
                EngineSetupStageText.Text = update.Message;
                EngineSetupProgress.IsIndeterminate = !update.Fraction.HasValue;
                if (update.Fraction is double fraction)
                {
                    EngineSetupProgress.Value = fraction * 100;
                    EngineSetupPercentText.Text = $"{fraction:P0}";
                }
                else EngineSetupPercentText.Text = string.Empty;
            });
            try
            {
                await Task.Run(() => EngineInstaller.EnsureAsync(progress, token), token);
                token.ThrowIfCancellationRequested();
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                ShowSetupRetry("녹화 엔진 준비를 취소했습니다. 다시 시도할 수 있습니다.");
                return;
            }
            catch (Exception error)
            {
                ShowSetupRetry($"녹화 엔진을 준비하지 못했습니다.\n{error.Message}");
                return;
            }
            finally { _setupCancellation = null; }
        }

        if (_closeRequested) return;
        EngineSetupPanel.Visibility = Visibility.Collapsed;
        RecorderWorkspace.Visibility = Visibility.Visible;
        RecorderWorkspace.IsEnabled = true;
        if (IsActive) RecordingViewButton.Focus();
        try
        {
            RecordingSettings saved = LoadSettings();
            _displays = DisplayCatalog.GetDisplays();
            if (_displays.Count == 0) throw new InvalidOperationException("연결된 모니터를 찾지 못했습니다. 디스플레이 연결을 확인한 뒤 앱을 다시 실행하세요.");
            DisplayComboBox.ItemsSource = _displays;
            DisplayComboBox.SelectedItem = _displays.FirstOrDefault(d => d.DeviceName == saved.Display?.DeviceName) ?? _displays[0];
            CodecComboBox.ItemsSource = Enum.GetValues<VideoCodec>();
            CodecComboBox.SelectedItem = saved.Codec;
            FrameRateComboBox.ItemsSource = new[] { 30, 60 };
            FrameRateComboBox.SelectedItem = saved.FrameRate;
            BitrateTextBox.Text = saved.BitrateMbps.ToString(CultureInfo.InvariantCulture);
            SystemAudioCheckBox.IsChecked = saved.CaptureSystemAudio;
            CursorCheckBox.IsChecked = saved.IncludeCursor;
            OutputDirectoryTextBox.Text = saved.OutputDirectory;
            _regionDisplays = RecordingOverlay.GetDisplays();
            _region = ValidRegion(saved.Region) ? saved.Region.EvenSize() : default;
            _mode = saved.Mode;
            ScreenModeButton.IsChecked = _mode == CaptureMode.Screen;
            RegionModeButton.IsChecked = _mode == CaptureMode.Region;
            GameModeButton.IsChecked = _mode == CaptureMode.Game;
            _uiReady = true;
            SystemEvents.DisplaySettingsChanged += DesktopChanged;
            RegisterHotKeys();
            UpdateMode();
            StatusText.Text = "준비 완료 · 녹화 시작 시 이 창은 최소화됩니다.";
            _encoderTask = RefreshEncodersAsync(saved.EncoderId);
            await _encoderTask;
        }
        catch (Exception error)
        {
            ShowError($"초기화하지 못했습니다: {error.Message}");
            StatusText.Text = "설치를 확인한 뒤 앱을 다시 실행하세요.";
        }
        RefreshUi();
    }

    private void CancelEngineSetup(object sender, RoutedEventArgs e)
    {
        if (_setupCancellation is not { } cancellation) return;
        CancelEngineSetupButton.IsEnabled = false;
        EngineSetupStageText.Text = "준비를 취소하는 중…";
        cancellation.Cancel();
    }

    private void ShowSetupRetry(string message)
    {
        if (_closeRequested) return;
        EngineSetupStageText.Text = message;
        EngineSetupPercentText.Text = string.Empty;
        EngineSetupProgress.IsIndeterminate = false;
        EngineSetupProgress.Visibility = Visibility.Collapsed;
        CancelEngineSetupButton.Visibility = Visibility.Collapsed;
        RetryEngineSetupButton.Visibility = Visibility.Visible;
        if (IsActive) RetryEngineSetupButton.Focus();
    }

    private void RegisterHotKeys()
    {
        try
        {
            _hotKeys = new HotKeyService(new WindowInteropHelper(this).Handle);
            _hotKeys.Pressed += HotKeyPressed;
            IReadOnlyList<string> errors = _hotKeys.Register();
            HotKeyStatusText.Text = $"F9 {(_hotKeys.RecordingRegistered ? "활성" : "사용 불가")} · F10 {(_hotKeys.RegionRegistered ? "활성" : "사용 불가")}";
            RecordShortcutText.Text = _hotKeys.RecordingRegistered ? "F9" : "클릭하여 녹화";
            if (errors.Count > 0)
            {
                _hotKeyWarning = string.Join("\n", errors);
                ShowError(_hotKeyWarning);
            }
        }
        catch (Exception error)
        {
            _hotKeyWarning = $"전역 단축키를 사용할 수 없습니다. 화면 버튼을 이용하세요. {error.Message}";
            HotKeyStatusText.Text = "전역 단축키 사용 불가";
            RecordShortcutText.Text = "클릭하여 녹화";
            ShowError(_hotKeyWarning);
        }
    }

    private async void HotKeyPressed(RecorderHotKey key)
    {
        if (key == RecorderHotKey.ToggleRecording) await RequestToggleAsync();
        else await RequestRegionAsync();
    }

    private async void RecordClicked(object sender, RoutedEventArgs e) => await RequestToggleAsync();

    private async Task RequestToggleAsync()
    {
        if (!CanToggle || _operation is { IsCompleted: false }) return;
        _operation = ToggleCoreAsync();
        await _operation;
    }

    private async Task ToggleCoreAsync()
    {
        if (_isRecording) { await StopRecordingAsync(); return; }
        try
        {
            ClearMessage();
            if (_mode == CaptureMode.Region && !ValidRegion(_region))
            {
                await RequestRegionAsync();
                if (!ValidRegion(_region) || _closeRequested) return;
            }
            RecordingSettings settings = ReadSettingsFromControls();
            SaveSettings(settings);
            _isStarting = true;
            _faulted = false;
            ElapsedText.Text = "00:00:00";
            SizeText.Text = "0 MB";
            AudioMeter.Value = 0;
            StatusText.Text = "녹화 엔진 시작 중…";
            RefreshUi();
            MinimizeForCapture();
            await Task.Delay(200);
            if (_closeRequested) return;
            await _recorder.StartAsync(settings);
            if (_recorder.State != RecorderState.Recording)
                throw new InvalidOperationException("녹화 엔진이 시작되지 않았습니다. 인코더와 캡처 대상 설정을 확인하세요.");
            _isRecording = true;
            StatusText.Text = $"녹화 중 · {Path.GetFileName(_recorder.CurrentFilePath)}";
            if (_overlay is { ToolbarVisible: false }) StatusText.Text = "영역 밖 여백 없음 · F9 또는 기본 창에서 중지하세요.";
        }
        catch (Exception error)
        {
            _faulted = true;
            ShowError($"녹화를 시작하지 못했습니다: {error.Message}");
            StatusText.Text = "설정을 수정한 뒤 다시 시작하세요.";
            RestoreAfterCapture();
        }
        finally
        {
            _isStarting = false;
            RefreshUi();
        }
    }

    private async void OverlayToggle() => await RequestToggleAsync();

    private void SyncOverlay()
    {
        if (!_uiReady || _closeRequested || _selecting || _mode != CaptureMode.Region || !ValidRegion(_region))
        {
            CloseOverlay();
            return;
        }
        if (_overlay is null || _overlay.Region != _region)
        {
            CloseOverlay();
            try
            {
                _overlay = new RecordingOverlay(_region, OverlayToggle);
                _overlay.Show(_regionDisplays);
            }
            catch (Exception error)
            {
                CloseOverlay();
                ShowError($"영역 표시를 열지 못했습니다. F9 또는 기본 창에서 녹화 / 중지할 수 있습니다.\n{error.Message}");
                return;
            }
        }
        RecorderState phase = _isStopping ? RecorderState.Stopping : _isStarting ? RecorderState.Starting :
            _isRecording ? RecorderState.Recording : RecorderState.Idle;
        _overlay.SetState(phase, CanToggle);
        if (!_overlay.ToolbarVisible) ModeHelpText.Text = "영역 밖에 버튼을 놓을 여백이 없습니다. F9 또는 기본 창에서 녹화 / 중지하세요.";
    }

    private void DesktopChanged(object? sender, EventArgs e)
    {
        if (Dispatcher.HasShutdownStarted) return;
        _ = Dispatcher.BeginInvoke(new Action(() =>
        {
            if (!_uiReady || _closeRequested) return;
            var displays = RecordingOverlay.GetDisplays();
            if (_regionDisplays.SequenceEqual(displays)) return;
            _regionDisplays = displays;
            CloseOverlay(); // The old HWND bounds are pinned to the previous physical desktop.
            UpdateMode();
        }));
    }

    private void CloseOverlay()
    {
        _overlay?.Dispose();
        _overlay = null;
    }

    private async Task StopRecordingAsync()
    {
        _isStopping = true;
        StatusText.Text = "녹화 중지 · MP4 파일을 안전하게 마무리하는 중…";
        RefreshUi();
        try
        {
            RecordingResult result = await _recorder.StopAsync();
            _isRecording = false;
            AudioMeter.Value = 0;
            ElapsedText.Text = FormatTime(result.Duration);
            SizeText.Text = FormatSize(result.Bytes);
            StatusText.Text = $"저장 완료 · {Path.GetFileName(result.FilePath)}";
            RefreshRecentFiles(result.FilePath);
        }
        catch (Exception error)
        {
            _isRecording = false;
            _faulted = true;
            string parts = _recorder.CurrentFilePath + ".parts";
            string recovery = Directory.Exists(parts) ? $"\n저장 파일 → 녹화 복구에서 이 폴더를 선택하세요:\n{parts}" : "";
            ShowError($"녹화 파일을 마무리하지 못했습니다: {error.Message}{recovery}");
            if (_closeRequested)
                MessageBox.Show(this, $"녹화 파일을 안전하게 마무리하지 못했습니다. 저장 폴더의 파일을 확인하세요.\n{error.Message}",
                    "SCR Recorder · 저장 오류", MessageBoxButton.OK, MessageBoxImage.Error);
            StatusText.Text = "녹화 중지 오류 · 파일 상태를 확인하세요.";
        }
        finally
        {
            _isStopping = false;
            RestoreAfterCapture();
            RefreshUi();
        }
    }

    private void RecordingProgressChanged(object? sender, RecordingProgress progress)
    {
        if (Dispatcher.HasShutdownStarted) return;
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            if (!_isRecording && !_isStarting) return;
            ElapsedText.Text = FormatTime(progress.Elapsed);
            SizeText.Text = FormatSize(progress.Bytes);
            if (!_isStopping) _overlay?.Update(progress.Elapsed, progress.Bytes);
            AudioMeter.Value = double.IsFinite(progress.AudioPeak) ? Math.Clamp(progress.AudioPeak, 0, 1) : 0;
            if (!_isStopping && !string.IsNullOrWhiteSpace(progress.Status)) StatusText.Text = progress.Status;
        }));
    }

    private void RecordingFaulted(object? sender, string error)
    {
        if (Dispatcher.HasShutdownStarted) return;
        _ = Dispatcher.BeginInvoke(new Action(() =>
        {
            _isRecording = false;
            _faulted = true;
            AudioMeter.Value = 0;
            ShowError($"녹화가 중단되었습니다: {error}\n출력 파일과 캡처 / 인코더 설정을 확인하세요.");
            StatusText.Text = "녹화 엔진 오류";
            RestoreAfterCapture();
            RefreshUi();
        }));
    }

    private async void CodecChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_uiReady || _closeRequested) return;
        _encoderTask = RefreshEncodersAsync("auto");
        await _encoderTask;
    }

    private async Task RefreshEncodersAsync(string preferred)
    {
        _encoderCancellation?.Cancel();
        _encoderCancellation?.Dispose();
        var cancellation = new CancellationTokenSource();
        _encoderCancellation = cancellation;
        CancellationToken token = cancellation.Token;
        _encoderLoading = true;
        EncoderComboBox.ItemsSource = null;
        EncoderStatusText.Text = "사용 가능한 인코더를 확인하는 중…";
        RefreshUi();
        try
        {
            VideoCodec codec = CodecComboBox.SelectedItem is VideoCodec selected ? selected : VideoCodec.H264;
            IReadOnlyList<EncoderInfo> encoders = await EncoderCatalog.GetAvailableAsync(codec, token);
            if (token.IsCancellationRequested || _closeRequested) return;
            EncoderComboBox.ItemsSource = encoders;
            EncoderComboBox.SelectedItem = encoders.FirstOrDefault(encoder => encoder.Id == preferred)
                ?? encoders.FirstOrDefault(encoder => encoder.Id == "auto") ?? encoders.FirstOrDefault();
            EncoderStatusText.Text = encoders.Count > 0
                ? "자동은 사용 가능한 인코더를 선택합니다. 명시적으로 선택한 인코더는 임의로 변경하지 않습니다."
                : "사용 가능한 인코더가 없습니다. 다른 코덱 또는 그래픽 드라이버를 확인하세요.";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (!token.IsCancellationRequested && !_closeRequested)
            {
                EncoderStatusText.Text = "인코더 확인 실패 · 다른 코덱 선택으로 다시 확인할 수 있습니다.";
                ShowError($"FFmpeg 인코더를 확인하지 못했습니다: {error.Message}");
            }
        }
        finally
        {
            if (ReferenceEquals(_encoderCancellation, cancellation))
            {
                _encoderLoading = false;
                RefreshUi();
            }
        }
    }

    private void ModeChanged(object sender, RoutedEventArgs e)
    {
        if (!_uiReady || sender is not RadioButton { Tag: string name } || !Enum.TryParse(name, out CaptureMode mode)) return;
        _mode = mode;
        UpdateMode();
    }

    private void DisplayChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_uiReady) UpdateMode();
    }

    private void AudioSettingChanged(object sender, RoutedEventArgs e)
    {
        if (!_uiReady) return;
        AudioStatusText.Text = SystemAudioCheckBox.IsChecked == true ? "시스템 오디오" : "오디오 끔";
        AudioMeter.Value = 0;
    }

    private void UpdateMode()
    {
        RegionText.Text = ValidRegion(_region) ? _region.ToString() : "영역을 지정하세요 · F10";
        ModeHelpText.Text = _mode switch
        {
            CaptureMode.Screen => "선택한 모니터를 녹화합니다. 시작하면 이 창이 최소화됩니다.",
            CaptureMode.Region => "선택한 영역 밖의 녹화 버튼 또는 F9로 녹화 / 중지하세요. F10으로 영역을 다시 지정할 수 있습니다.",
            _ => "선택한 모니터를 Desktop Duplication으로 캡처합니다. 창 / 테두리 없는 창 모드 권장. 보호 콘텐츠와 일부 독점 전체 화면은 지원하지 않습니다."
        };
        AudioStatusText.Text = SystemAudioCheckBox.IsChecked == true ? "시스템 오디오" : "오디오 끔";
        RefreshUi();
    }

    private async void SelectRegionClicked(object sender, RoutedEventArgs e) => await RequestRegionAsync();

    private async Task RequestRegionAsync()
    {
        if (!_uiReady || _closeRequested || _selecting || _isStarting || _isStopping || _isRecording || _recovering || _transcoding) return;
        _selectionTask = SelectRegionCoreAsync();
        await _selectionTask;
    }

    private async Task SelectRegionCoreAsync()
    {
        _selecting = true;
        RefreshUi();
        MinimizeForCapture();
        try
        {
            await Task.Delay(180);
            if (_closeRequested) return;
            CaptureRegion? selected = await RegionSelector.SelectAsync();
            if (selected is { } region)
            {
                if (!ValidRegion(region)) throw new InvalidOperationException("현재 화면에서 사용할 수 없는 영역입니다. 다시 선택하세요.");
                _region = region.EvenSize();
                _mode = CaptureMode.Region;
                RegionModeButton.IsChecked = true;
                StatusText.Text = $"영역 선택 완료 · {region.Width} × {region.Height} px";
            }
            else StatusText.Text = "영역 선택을 취소했습니다.";
        }
        catch (Exception error) { ShowError($"영역을 선택하지 못했습니다: {error.Message}"); }
        finally
        {
            _selecting = false;
            RestoreAfterCapture();
            UpdateMode();
        }
    }

    private bool CanToggle => _uiReady && !_closeRequested && !_selecting && !_isStarting && !_isStopping && !_recovering && !_transcoding && !_encoderLoading
        && (_isRecording || (EncoderComboBox.SelectedItem is EncoderInfo && DisplayComboBox.SelectedItem is DisplayInfo));

    private void RefreshUi()
    {
        bool editing = _uiReady && !_isStarting && !_isStopping && !_isRecording && !_selecting && !_recovering && !_transcoding && !_closeRequested;
        TranscodeButton.IsEnabled = editing && RecentFilesListBox.SelectedItem is RecentFile;
        RecoverButton.IsEnabled = editing;
        EditingPanel.IsEnabled = editing;
        DisplayComboBox.IsEnabled = _mode != CaptureMode.Region;
        EncoderComboBox.IsEnabled = !_encoderLoading;
        RecordButton.IsEnabled = CanToggle;
        RecordButtonText.Text = _isRecording ? "STOP" : _isStarting ? "…" : _isStopping ? "…" : "REC";
        RecordButtonText.FontSize = _isRecording ? 21 : 25;
        StateText.Text = _isStarting ? "●  시작 중" : _isStopping ? "●  저장 중" : _isRecording ? "●  녹화 중" : _selecting ? "●  영역 선택" : _faulted ? "●  오류 확인" : "●  녹화 준비";
        StateText.Foreground = _isRecording ? System.Windows.Media.Brushes.Salmon
            : _faulted ? System.Windows.Media.Brushes.PeachPuff : System.Windows.Media.Brushes.LightGreen;
        SyncOverlay();
    }

    private void MinimizeForCapture()
    {
        if (WindowState != WindowState.Minimized) _restoredWindowState = WindowState;
        WindowState = WindowState.Minimized;
    }

    private void RestoreAfterCapture()
    {
        if (_closeRequested) return;
        WindowState = _restoredWindowState == WindowState.Minimized ? WindowState.Normal : _restoredWindowState;
        Show();
        Activate();
    }

    private RecordingSettings ReadSettingsFromControls()
    {
        if (DisplayComboBox.SelectedItem is not DisplayInfo display) throw new InvalidOperationException("녹화할 모니터를 선택하세요.");
        if (EncoderComboBox.SelectedItem is not EncoderInfo encoder) throw new InvalidOperationException("사용 가능한 인코더를 선택하세요.");
        if (CodecComboBox.SelectedItem is not VideoCodec codec) throw new InvalidOperationException("영상 코덱을 선택하세요.");
        if (!int.TryParse(BitrateTextBox.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int bitrate) || bitrate is < 1 or > 200)
            throw new InvalidOperationException("비트레이트는 1~200 Mbps 정수로 입력하세요.");
        if (!TryNormalizeDirectory(OutputDirectoryTextBox.Text, out string output)) throw new InvalidOperationException("저장 폴더에 올바른 절대 경로를 입력하거나 폴더 변경 버튼을 사용하세요.");
        return new RecordingSettings
        {
            Mode = _mode, Region = ValidRegion(_region) ? _region : default, Display = display, Codec = codec, EncoderId = encoder.Id,
            FrameRate = FrameRateComboBox.SelectedItem is 30 ? 30 : 60, BitrateMbps = bitrate,
            CaptureSystemAudio = SystemAudioCheckBox.IsChecked == true, IncludeCursor = CursorCheckBox.IsChecked == true,
            OutputDirectory = output
        };
    }

    private RecordingSettings LoadSettings()
    {
        var defaults = new RecordingSettings();
        if (!File.Exists(SettingsPath)) return defaults;
        try
        {
            RecordingSettings saved = JsonSerializer.Deserialize<RecordingSettings>(File.ReadAllText(SettingsPath)) ?? defaults;
            return saved with
            {
                Mode = Enum.IsDefined(saved.Mode) ? saved.Mode : defaults.Mode,
                Codec = Enum.IsDefined(saved.Codec) ? saved.Codec : defaults.Codec,
                FrameRate = saved.FrameRate is 30 or 60 ? saved.FrameRate : defaults.FrameRate,
                BitrateMbps = saved.BitrateMbps is >= 1 and <= 200 ? saved.BitrateMbps : defaults.BitrateMbps,
                EncoderId = !string.IsNullOrWhiteSpace(saved.EncoderId) && saved.EncoderId.Length < 100 ? saved.EncoderId : "auto",
                OutputDirectory = TryNormalizeDirectory(saved.OutputDirectory, out string output) ? output : defaults.OutputDirectory
            };
        }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            ShowError($"저장된 설정을 읽지 못해 기본값을 사용합니다. {error.Message}");
            return defaults;
        }
    }

    private bool ValidRegion(CaptureRegion region) => OverlayPlacement.IsSelectable(region, _regionDisplays);

    private static bool TryNormalizeDirectory(string? directory, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(directory) || !Path.IsPathFullyQualified(directory)) return false;
        try { normalized = Path.GetFullPath(directory.Trim()); return true; }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
    }

    private static void SaveSettings(RecordingSettings settings)
    {
        Directory.CreateDirectory(SettingsDirectory);
        string temporary = SettingsPath + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(settings, JsonOptions));
        File.Move(temporary, SettingsPath, true);
    }

    private void BrowseOutputClicked(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "녹화 파일 저장 폴더", Multiselect = false };
        if (Directory.Exists(OutputDirectoryTextBox.Text)) dialog.InitialDirectory = OutputDirectoryTextBox.Text;
        if (dialog.ShowDialog(this) == true) OutputDirectoryTextBox.Text = dialog.FolderName;
    }

    private void OpenOutputClicked(object sender, RoutedEventArgs e)
    {
        try
        {
            if (!TryNormalizeDirectory(OutputDirectoryTextBox.Text, out string directory)) throw new InvalidOperationException("유효한 저장 폴더 경로를 입력하세요.");
            Directory.CreateDirectory(directory);
            Process.Start(new ProcessStartInfo(directory) { UseShellExecute = true });
        }
        catch (Exception error) { ShowError($"저장 폴더를 열지 못했습니다: {error.Message}"); }
    }

    private void ShowRecordingView(object sender, RoutedEventArgs e)
    {
        RecordingPanel.Visibility = Visibility.Visible;
        FilesPanel.Visibility = Visibility.Collapsed;
    }

    private void ShowFilesView(object sender, RoutedEventArgs e)
    {
        RecordingPanel.Visibility = Visibility.Collapsed;
        FilesPanel.Visibility = Visibility.Visible;
        RefreshRecentFiles();
    }

    private async void RecoverClicked(object sender, RoutedEventArgs e)
    {
        if (!RecoverButton.IsEnabled || _operation is { IsCompleted: false }) return;
        _recovering = true;
        RefreshUi();
        try
        {
            var dialog = new OpenFolderDialog { Title = "복구할 .mp4.parts 폴더를 선택하세요" };
            if (Directory.Exists(OutputDirectoryTextBox.Text)) dialog.InitialDirectory = OutputDirectoryTextBox.Text;
            if (dialog.ShowDialog(this) != true) return;
            ClearMessage();
            StatusText.Text = "원본을 유지하고 새 MP4로 복구하는 중…";
            string partsDirectory = dialog.FolderName;
            Task<string> recovery = Task.Run(() => RecordingRecovery.RecoverAsync(partsDirectory, CancellationToken.None));
            _operation = recovery;
            string restored = await recovery;
            RefreshRecentFiles(restored);
            FilesSummaryText.Text = $"복구 완료 · {restored}";
            StatusText.Text = "복구 완료 · 원본 트랙은 그대로 남아 있습니다.";
        }
        catch (Exception error)
        {
            ShowError($"녹화를 복구하지 못했습니다: {error.Message}");
            StatusText.Text = "복구 실패 · 원본 파일은 변경하지 않았습니다.";
        }
        finally { _recovering = false; RefreshUi(); }
    }

    private void RefreshFilesClicked(object sender, RoutedEventArgs e) => RefreshRecentFiles();

    private void RefreshRecentFiles(string? selectedFile = null)
    {
        try
        {
            string? selectedDirectory = selectedFile is null ? null : Path.GetDirectoryName(selectedFile);
            if (!TryNormalizeDirectory(selectedDirectory ?? OutputDirectoryTextBox.Text, out string directory)) throw new InvalidOperationException("저장 폴더 경로를 확인하세요.");
            RecentFile[] files = Directory.Exists(directory)
                ? new DirectoryInfo(directory).EnumerateFiles("*.mp4", SearchOption.TopDirectoryOnly)
                    .Where(file => file.Length > 0 && !(_isRecording && string.Equals(file.FullName, _recorder.CurrentFilePath, StringComparison.OrdinalIgnoreCase)))
                    .OrderByDescending(file => file.LastWriteTimeUtc)
                    .Take(30).Select(file => new RecentFile(file.FullName, $"{file.Name}  ·  {FormatSize(file.Length)}  ·  {file.LastWriteTime:MM/dd HH:mm}")).ToArray()
                : Array.Empty<RecentFile>();
            RecentFilesListBox.ItemsSource = files;
            RecentFilesListBox.SelectedItem = files.FirstOrDefault(file => string.Equals(file.Path, selectedFile, StringComparison.OrdinalIgnoreCase)) ?? files.FirstOrDefault();
            FilesSummaryText.Text = files.Length == 0 ? $"아직 저장된 MP4 파일이 없습니다.\n{directory}" : $"{directory}\n최근 {files.Length}개 파일";
            PlayRecentButton.IsEnabled = files.Length > 0;
            ShowRecentButton.IsEnabled = files.Length > 0;
        }
        catch (Exception error) { ShowError($"저장 파일 목록을 읽지 못했습니다: {error.Message}"); }
    }

    private void PlayRecentClicked(object sender, RoutedEventArgs e)
    {
        if (RecentFilesListBox.SelectedItem is not RecentFile file) return;
        try { Process.Start(new ProcessStartInfo(file.Path) { UseShellExecute = true }); }
        catch (Exception error) { ShowError($"파일을 재생하지 못했습니다. 선택한 코덱을 지원하는 동영상 플레이어가 필요합니다. {error.Message}"); }
    }

    private void ShowRecentClicked(object sender, RoutedEventArgs e)
    {
        if (RecentFilesListBox.SelectedItem is not RecentFile file) return;
        try
        {
            var info = new ProcessStartInfo("explorer.exe") { UseShellExecute = true };
            info.Arguments = $"/select,\"{file.Path}\"";
            Process.Start(info);
        }
        catch (Exception error) { ShowError($"파일 위치를 열지 못했습니다: {error.Message}"); }
    }

    private void ShowError(string message)
    {
        MessageText.Text = message;
        MessageBorder.Visibility = Visibility.Visible;
    }

    private void ClearMessage()
    {
        if (_hotKeyWarning is not null) ShowError(_hotKeyWarning);
        else { MessageText.Text = string.Empty; MessageBorder.Visibility = Visibility.Collapsed; }
    }

    private async void CloseAsync(object? sender, CancelEventArgs e)
    {
        if (_allowClose) return;
        e.Cancel = true;
        if (_closeRequested) return;
        _closeRequested = true;
        _setupCancellation?.Cancel();
        SystemEvents.DisplaySettingsChanged -= DesktopChanged;
        RefreshUi();
        RegionSelector.Cancel();
        _encoderCancellation?.Cancel();
        try
        {
            // Even an idle close must leave the current Closing event before calling Close again.
            await Dispatcher.Yield(DispatcherPriority.Normal);
            if (_setupTask is { } setup) await setup;
            if (_selectionTask is { } selection) await selection;
            if (_operation is { } operation) await operation;
            if (_isRecording || _recorder.State == RecorderState.Recording) await StopRecordingAsync();
            if (_encoderTask is { } encoders) await encoders;
            if (_uiReady && EncoderComboBox.SelectedItem is EncoderInfo)
            {
                try { SaveSettings(ReadSettingsFromControls()); }
                catch (Exception error) { MessageBox.Show(this, $"설정을 저장하지 못했습니다. 녹화 파일과는 별개입니다.\n{error.Message}", "SCR Recorder", MessageBoxButton.OK, MessageBoxImage.Warning); }
            }
        }
        catch (Exception error)
        {
            MessageBox.Show(this, $"종료 중 오류가 발생했습니다. 저장된 녹화 파일을 확인하세요.\n{error.Message}", "SCR Recorder", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            CloseOverlay();
            try { await _recorder.DisposeAsync(); }
            catch (Exception error) { MessageBox.Show(this, $"녹화 엔진 정리 실패: {error.Message}", "SCR Recorder", MessageBoxButton.OK, MessageBoxImage.Error); }
            _hotKeys?.Dispose();
            _encoderCancellation?.Dispose();
            _allowClose = true;
            Close();
        }
    }

    private static string FormatTime(TimeSpan elapsed) => $"{(int)elapsed.TotalHours:00}:{elapsed.Minutes:00}:{elapsed.Seconds:00}";
    private static string FormatSize(long bytes) => bytes >= 1024L * 1024 * 1024
        ? $"{bytes / (1024d * 1024 * 1024):F2} GB" : $"{bytes / (1024d * 1024):F1} MB";
    private sealed record RecentFile(string Path, string Label);
}
