using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using ScrRecorder.Models;
using ScrRecorder.Services;

namespace ScrRecorder.Diagnostics;

/// <summary>Opt-in integration check: real desktop pixels and a real WASAPI render stream, never a capture substitute.</summary>
public static class SmokeRunner
{
    private sealed record Case(string Name, CaptureMode Mode, VideoCodec Codec, bool Audio, bool Tone);
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static async Task<int> RunAsync(string[] args)
    {
        string output = Argument(args, "--output") ?? Path.Combine(AppContext.BaseDirectory, "smoke");
        output = Path.GetFullPath(output);
        Directory.CreateDirectory(output);
        var results = new List<object>();
        int failed = 0;
        Window? surface = null;
        DispatcherTimer? animation = null;
        try
        {
            if (Array.IndexOf(args, "--engine-ui") >= 0)
            {
                var startup = new MainWindow();
                startup.Show();
                try
                {
                    var setupPanel = (FrameworkElement)startup.FindName("EngineSetupPanel");
                    var progress = (ProgressBar)startup.FindName("EngineSetupProgress");
                    var stage = (TextBlock)startup.FindName("EngineSetupStageText");
                    bool captured = false;
                    bool retried = false;
                    var elapsed = Stopwatch.StartNew();
                    while (setupPanel.IsVisible)
                    {
                        if (!captured && !progress.IsIndeterminate && progress.Value is > 0 and < 100)
                        {
                            CaptureWindow(startup, Path.Combine(output, "engine-download.png"));
                            captured = true;
                            ((Button)startup.FindName("CancelEngineSetupButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        }
                        if (startup.FindName("RetryEngineSetupButton") is Button { IsVisible: true } retry)
                        {
                            if (!captured || retried) throw new InvalidOperationException("First-use setup did not complete: " + stage.Text);
                            retry.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            retried = true;
                        }
                        if (elapsed.Elapsed > TimeSpan.FromMinutes(4)) throw new TimeoutException("First-use setup UI timed out.");
                        await Task.Delay(75);
                    }
                    if (!((FrameworkElement)startup.FindName("RecorderWorkspace")).IsVisible)
                        throw new InvalidOperationException("Recorder workspace did not open after setup.");
                    CaptureWindow(startup, Path.Combine(output, "engine-ready.png"));
                    results.Add(new { Name = "engine-setup-ui", Passed = true, ProgressCaptured = captured, Retried = retried });
                    return 0;
                }
                finally { startup.Close(); }
            }
            if (Array.IndexOf(args, "--engine-install") >= 0)
            {
                string detail = await EngineInstallCheck.RunAsync(output);
                results.Add(new { Name = "first-use-engine-install", Passed = true, Detail = detail });
                return 0;
            }
            await EngineInstaller.EnsureAsync(null, CancellationToken.None);
            if (Array.IndexOf(args, "--transcode") >= 0)
            {
                string detail = await TranscodeCheck.RunAsync(output);
                results.Add(new { Name = "saved-recording-transcode", Passed = true, Detail = detail });
                if (Array.IndexOf(args, "--region-hud") < 0 && Array.IndexOf(args, "--audio-pipeline") < 0) return 0;
            }
            if (Array.IndexOf(args, "--region-hud") >= 0)
            {
                string detail = await RecordingOverlayCheck.RunAsync(output);
                results.Add(new { Name = "region-recording-overlay", Passed = true, Detail = detail });
                if (Array.IndexOf(args, "--audio-pipeline") < 0) return 0;
            }
            if (Array.IndexOf(args, "--audio-pipeline") >= 0)
            {
                string detail = await AudioPipelineCheck.RunAsync(output);
                results.Add(new { Name = "independent-audio-finalization", Passed = true, Detail = detail });
                return 0;
            }
            var main = new MainWindow();
            main.Show();
            await Task.Delay(1600);
            CaptureWindow(main, Path.Combine(output, "interface.png"));
            main.Close();
            foreach (VideoCodec codec in Enum.GetValues<VideoCodec>())
            {
                try
                {
                    var candidates = await EncoderCatalog.GetAvailableAsync(codec);
                    results.Add(new { Name = $"encoder-probe-{codec}", Passed = true, Encoder = string.Join(", ", candidates.Where(e => e.Id != "auto").Select(e => e.Id)) });
                }
                catch (Exception error)
                {
                    failed++;
                    results.Add(new { Name = $"encoder-probe-{codec}", Passed = false, Error = error.ToString() });
                }
            }
            if (Array.IndexOf(args, "--interface-only") >= 0) return failed == 0 ? 0 : 1;
            var displays = DisplayCatalog.GetDisplays();
            if (displays.Count == 0) throw new InvalidOperationException("No attached display is available.");
            var display = displays[0];
            var label = new TextBlock
            {
                Text = "SCR RECORDER\nDESKTOP / AUDIO CHECK",
                Foreground = Brushes.White, FontSize = 24, FontWeight = FontWeights.Bold,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
            };
            var background = new SolidColorBrush(Color.FromRgb(22, 61, 120));
            var panel = new Grid { Background = background };
            panel.Children.Add(label);
            surface = new Window
            {
                Title = "SCR Recorder — actual capture verification", Width = 640, Height = 360,
                WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize, Topmost = true,
                ShowInTaskbar = false, Content = panel, WindowStartupLocation = WindowStartupLocation.Manual,
                Left = 100, Top = 100
            };
            surface.Show();
            await Task.Delay(300);
            var handle = new System.Windows.Interop.WindowInteropHelper(surface).Handle;
            if (!SetWindowPos(handle, new IntPtr(-1), display.X, display.Y, Math.Min(640, display.Width), Math.Min(360, display.Height), 0x10))
                throw new InvalidOperationException("Cannot place the test surface on the selected monitor.");
            if (!GetWindowRect(handle, out var bounds)) throw new InvalidOperationException("Cannot read test window bounds.");
            var region = new CaptureRegion(bounds.Left, bounds.Top, Math.Min(640, bounds.Right - bounds.Left), Math.Min(360, bounds.Bottom - bounds.Top)).EvenSize();
            int frame = 0;
            animation = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
            animation.Tick += (_, _) =>
            {
                frame++;
                label.Text = $"SCR RECORDER\nFRAME {frame:0000}";
                background.Color = Color.FromRgb((byte)(20 + frame * 9 % 110), (byte)(45 + frame * 3 % 90), (byte)(80 + frame * 5 % 120));
            };
            animation.Start();
            var cases = new[]
            {
                new Case("h264-system-audio", CaptureMode.Region, VideoCodec.H264, true, true),
                new Case("h265-silent-system-audio", CaptureMode.Region, VideoCodec.H265, true, false),
                new Case("av1-system-audio", CaptureMode.Region, VideoCodec.AV1, true, true),
                new Case("h264-no-audio", CaptureMode.Region, VideoCodec.H264, false, false),
                new Case("full-display", CaptureMode.Screen, VideoCodec.H264, false, false),
                new Case("game-desktop-duplication", CaptureMode.Game, VideoCodec.H264, false, false)
            };
            foreach (var test in cases)
            {
                string folder = Path.Combine(output, test.Name);
                Directory.CreateDirectory(folder);
                try
                {
                    if (test.Mode != CaptureMode.Region &&
                        !SetWindowPos(handle, new IntPtr(-1), display.X, display.Y, display.Width, display.Height, 0x10))
                        throw new InvalidOperationException("Cannot cover the selected display with the verification window.");
                    var encoders = await EncoderCatalog.GetAvailableAsync(test.Codec);
                    if (encoders.Count == 0) throw new InvalidOperationException($"No encoder for {test.Codec}.");
                    await using var recorder = new RecordingService();
                    string? fault = null;
                    recorder.Faulted += (_, message) => fault = message;
                    await recorder.StartAsync(new RecordingSettings
                    {
                        Mode = test.Mode, Region = region, Display = display, Codec = test.Codec,
                        EncoderId = "auto", FrameRate = 30, BitrateMbps = 4,
                        CaptureSystemAudio = test.Audio, IncludeCursor = true, OutputDirectory = folder
                    });
                    await Task.Delay(450);
                    if (test.Tone)
                    {
                        using var sound = new WasapiOut(AudioClientShareMode.Shared, true, 50);
                        sound.Init(new SignalGenerator(48000, 2) { Type = SignalGeneratorType.Sin, Frequency = 997, Gain = 0.08 }.ToWaveProvider());
                        sound.Play();
                        await Task.Delay(800);
                        sound.Stop();
                    }
                    else await Task.Delay(800);
                    await Task.Delay(550);
                    var recording = await recorder.StopAsync();
                    if (fault is not null) throw new InvalidOperationException(fault);
                    var inspected = await InspectAsync(recording.FilePath, test, test.Mode == CaptureMode.Region ? region : display.Bounds.EvenSize());
                    results.Add(new { test.Name, Passed = true, recording.FilePath, recording.Encoder, Inspection = inspected });
                }
                catch (Exception error)
                {
                    failed++;
                    results.Add(new { test.Name, Passed = false, Error = error.ToString() });
                }
            }
            animation.Stop();
            surface.Close();
            surface = null;
        }
        catch (Exception error)
        {
            failed++;
            results.Add(new { Name = "environment", Passed = false, Error = error.ToString() });
        }
        finally
        {
            animation?.Stop();
            surface?.Close();
            string report = Path.Combine(output, "results.json");
            await File.WriteAllTextAsync(report + ".tmp", JsonSerializer.Serialize(new
            {
                Passed = failed == 0, Failures = failed, Session = Process.GetCurrentProcess().SessionId,
                CheckedAt = DateTimeOffset.Now, Cases = results
            }, JsonOptions));
            File.Move(report + ".tmp", report, true);
        }
        return failed == 0 ? 0 : 1;
    }

    private static async Task<object> InspectAsync(string path, Case test, CaptureRegion expected)
    {
        byte[] probe = await RunAsync(FFmpegLocator.Resolve("ffprobe"), new[] { "-v", "error", "-show_streams", "-show_format", "-of", "json", path });
        using var document = JsonDocument.Parse(probe);
        var streams = document.RootElement.GetProperty("streams").EnumerateArray().ToArray();
        var video = streams.Single(stream => stream.GetProperty("codec_type").GetString() == "video");
        string expectedCodec = test.Codec switch { VideoCodec.H264 => "h264", VideoCodec.H265 => "hevc", _ => "av1" };
        string codec = video.GetProperty("codec_name").GetString() ?? "";
        int width = video.GetProperty("width").GetInt32();
        int height = video.GetProperty("height").GetInt32();
        double duration = Number(video, "duration");
        if (codec != expectedCodec) throw new InvalidOperationException($"Expected {expectedCodec}, got {codec}.");
        if (width != expected.Width || height != expected.Height) throw new InvalidOperationException($"Expected {expected.Width}x{expected.Height}, got {width}x{height}.");
        if (duration < 1.1 || duration > 8) throw new InvalidOperationException($"Unexpected recording duration {duration:F3}s.");
        if (new FileInfo(path).Length < 1000) throw new InvalidOperationException("Recording is empty.");
        bool hasAudio = streams.Any(stream => stream.GetProperty("codec_type").GetString() == "audio");
        if (hasAudio != test.Audio) throw new InvalidOperationException("Audio stream presence does not match the selected setting.");
        double audioSeconds = 0, peak = 0, rms = 0, toneMagnitude = 0;
        if (hasAudio)
        {
            var audio = streams.Single(stream => stream.GetProperty("codec_type").GetString() == "audio");
            if (audio.GetProperty("codec_name").GetString() != "aac") throw new InvalidOperationException("System audio is not AAC.");
            audioSeconds = Number(audio, "duration");
            if (Math.Abs(audioSeconds - duration) > 0.4) throw new InvalidOperationException($"A/V duration mismatch: video {duration:F3}s, audio {audioSeconds:F3}s.");
            byte[] pcm = await RunAsync(FFmpegLocator.Resolve(), new[] { "-v", "error", "-i", path, "-map", "0:a:0", "-t", "6", "-ac", "1", "-ar", "8000", "-f", "f32le", "pipe:1" });
            int count = pcm.Length / sizeof(float);
            double energy = 0, real = 0, imaginary = 0;
            for (int i = 0; i < count; i++)
            {
                double sample = BitConverter.ToSingle(pcm, i * sizeof(float));
                peak = Math.Max(peak, Math.Abs(sample));
                energy += sample * sample;
                double angle = 2 * Math.PI * 997 * i / 8000;
                real += sample * Math.Cos(angle);
                imaginary += sample * Math.Sin(angle);
            }
            rms = count > 0 ? Math.Sqrt(energy / count) : 0;
            toneMagnitude = count > 0 ? 2 * Math.Sqrt(real * real + imaginary * imaginary) / count : 0;
            if (test.Tone && toneMagnitude < 0.002) throw new InvalidOperationException($"The actual system-rendered 997 Hz tone was not captured (magnitude={toneMagnitude:F6}).");
        }
        byte[] hashes = await RunAsync(FFmpegLocator.Resolve(), new[] { "-v", "error", "-i", path, "-an", "-vf", "fps=2", "-frames:v", "3", "-f", "framemd5", "pipe:1" });
        string[] unique = Encoding.UTF8.GetString(hashes).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Where(line => !line.StartsWith('#')).Select(line => line.Split(',')[^1].Trim()).Distinct().ToArray();
        if (unique.Length < 2) throw new InvalidOperationException("Captured desktop does not contain the changing test surface.");
        return new { Codec = codec, Width = width, Height = height, VideoSeconds = duration, AudioSeconds = audioSeconds, AudioPeak = peak, AudioRms = rms, Tone997HzMagnitude = toneMagnitude, DistinctFrames = unique.Length };
    }

    private static double Number(JsonElement element, string key) => element.TryGetProperty(key, out var value)
        && double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var number) ? number : 0;

    private static async Task<byte[]> RunAsync(string executable, IEnumerable<string> args)
    {
        var info = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        using var process = Process.Start(info) ?? throw new InvalidOperationException($"Cannot start {executable}.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var data = new MemoryStream();
        var error = process.StandardError.ReadToEndAsync(timeout.Token);
        try
        {
            await process.StandardOutput.BaseStream.CopyToAsync(data, timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
        }
        catch
        {
            if (!process.HasExited) process.Kill(true);
            throw;
        }
        string text = await error;
        if (process.ExitCode != 0) throw new InvalidOperationException(text);
        return data.ToArray();
    }

    private static string? Argument(string[] args, string name)
    {
        int index = Array.IndexOf(args, name);
        return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
    }

    internal static void CaptureWindow(Window window, string path)
    {
        // Render the actual WPF visual tree: PrintWindow returns a black client
        // area for GPU-backed windows when this Windows login is disconnected.
        var content = (FrameworkElement)window.Content;
        content.UpdateLayout();
        var image = new System.Windows.Media.Imaging.RenderTargetBitmap((int)Math.Ceiling(content.ActualWidth),
            (int)Math.Ceiling(content.ActualHeight), 96, 96, PixelFormats.Pbgra32);
        image.Render(content);
        var png = new System.Windows.Media.Imaging.PngBitmapEncoder();
        png.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(image));
        using var file = File.Create(path);
        png.Save(file);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr window, out Rect rect);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);
}
