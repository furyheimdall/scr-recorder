using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ScrRecorder.Services;

namespace ScrRecorder.Diagnostics;

internal static class TranscodeCheck
{
    private const int Seconds = 6;
    private const int Fps = 24;

    internal static async Task<string> RunAsync(string outputDirectory)
    {
        string work = Path.Combine(Path.GetFullPath(outputDirectory), "transcode-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = deadline.Token;
        try
        {
            string ffmpeg = FFmpegLocator.Resolve();
            string original = Path.Combine(work, "테스트 recording.mp4"), silent = Path.Combine(work, "video only.mp4");
            await ToolAsync(ffmpeg, token, "-v", "error", "-nostdin", "-f", "lavfi", "-i",
                $"testsrc2=size=512x288:rate={Fps}:duration={Seconds},noise=alls=16:allf=t+u:all_seed=123",
                "-f", "lavfi", "-i", $"sine=frequency=997:sample_rate=48000:duration={Seconds}",
                "-c:v", "libx264", "-preset", "veryfast", "-crf", "20", "-pix_fmt", "yuv420p", "-c:a", "aac", "-b:a", "128k", original);
            await ToolAsync(ffmpeg, token, "-v", "error", "-nostdin", "-i", original, "-map", "0:v:0", "-vf", "crop=144:288,setsar=1", "-c:v", "libx264", silent);
            byte[] originalHash = Digest(original), silentHash = Digest(silent);
            var source = await ProbeFixtureAsync(original, true, token);
            var videoOnly = await ProbeFixtureAsync(silent, false, token, 144, 288);
            var dialog = new Views.TranscodeWindow(source) { ShowActivated = false };
            try
            {
                dialog.Show();
                dialog.UpdateLayout();
                dialog.ModeBox.SelectedIndex = 1;
                dialog.ValueBox.Text = "40";
                dialog.HeightBox.Text = "216";
                await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                var planned = Transcoder.Plan(source, (384, 216), true, 40);
                string displayedRatio = $"{100d * planned.EstimatedBytes / source.Bytes:0.#}%";
                Require(dialog.ConvertButton.IsEnabled && dialog.Estimate.Text.Contains(displayedRatio) && dialog.Details.Text.Contains("384 × 216"),
                    $"dialog did not show the selected size and budget: {dialog.Estimate.Text}, {dialog.Details.Text}");
                SmokeRunner.CaptureWindow(dialog, Path.Combine(outputDirectory, "transcode-options.png"));
                dialog.ValueBox.Text = "0";
                Require(!dialog.ConvertButton.IsEnabled, "dialog allowed an impossible output budget");
            }
            finally { dialog.Close(); }
            var portrait = new Views.TranscodeWindow(videoOnly) { ShowActivated = false };
            try
            {
                portrait.Show();
                portrait.WidthBox.Text = "100";
                Require(portrait.HeightBox.Text == "200", "portrait width did not update height");
                portrait.HeightBox.Text = "150";
                Require(portrait.WidthBox.Text == "75" && portrait.ConvertButton.IsEnabled, "portrait height did not preserve an odd width");
                SmokeRunner.CaptureWindow(portrait, Path.Combine(outputDirectory, "portrait-resolution.png"));
                portrait.WidthBox.Text = "999";
                Require(portrait.WidthBox.Text == "144" && portrait.HeightBox.Text == "288", "width exceeded source");
                portrait.HeightBox.Text = "999";
                Require(portrait.HeightBox.Text == "288" && portrait.WidthBox.Text == "144", "height exceeded source");
                portrait.WidthBox.Clear();
                Require(!portrait.ConvertButton.IsEnabled && portrait.HeightBox.Text == "", "empty dimension left a stale usable size");
            }
            finally { portrait.Close(); }

            bool rejected = false;
            try { Transcoder.Plan(source, (source.Width, source.Height), true, 0.01); } // Too small even for the audio track alone.
            catch (Exception e) when (e is ArgumentException or InvalidOperationException or InvalidDataException)
            {
                rejected = e.Message.Any(c => c is >= '가' and <= '힣');
            }
            Require(rejected, "infeasible output percentage was not rejected with a Korean explanation");

            var bitrate = Transcoder.Plan(source, Transcoder.Fit(source, false, 216), false, 0.42);
            Require(bitrate.Width == 384 && bitrate.Height == 216 && bitrate.VideoKbps == 420,
                "target bitrate or proportional resize was not applied");
            double payload = (420 + 128) * 1000.0 / 8 * Seconds;
            Require(bitrate.EstimatedBytes > payload && bitrate.EstimatedBytes < payload * 1.10,
                $"estimate {bitrate.EstimatedBytes} does not include video, audio and container overhead");
            var progress = new ProgressProbe();
            string first = await Transcoder.ConvertAsync(source, bitrate, progress, token);
            Require(progress.Completed, "conversion did not report finite progress in [0,1] ending at 1");
            long bitrateBytes = await InspectAsync(first, bitrate, true, token);
            byte[] firstHash = Digest(first);
            string second = await Transcoder.ConvertAsync(source, bitrate, null, token);
            Require(!StringComparer.OrdinalIgnoreCase.Equals(first, second) && firstHash.SequenceEqual(Digest(first)),
                "repeated conversion overwrote the earlier result");
            await InspectAsync(second, bitrate, true, token);

            var percent = Transcoder.Plan(source, (source.Width, source.Height), true, 40);
            Require(percent.Width == 512 && percent.Height == 288 && Math.Abs(percent.EstimatedBytes - source.Bytes * 0.40) <= source.Bytes * 0.01,
                "percentage estimate is not 40% of input bytes at original dimensions");
            string third = await Transcoder.ConvertAsync(source, percent, null, token);
            long percentBytes = await InspectAsync(third, percent, true, token);

            var noAudio = Transcoder.Plan(videoOnly, Transcoder.Fit(videoOnly, false, 150), false, 0.12);
            Require(noAudio.Width == 75 && noAudio.Height == 150, "odd width was rounded away");
            string fourth = await Transcoder.ConvertAsync(videoOnly, noAudio, null, token);
            await InspectAsync(fourth, noAudio, false, token);

            // Cancel when staging begins rather than relying on machine speed or a pre-cancelled token.
            using (var cancel = CancellationTokenSource.CreateLinkedTokenSource(token))
            using (var watcher = new FileSystemWatcher(work))
            {
                watcher.Created += (_, _) => cancel.Cancel();
                watcher.EnableRaisingEvents = true;
                bool cancelled = false;
                try { await Transcoder.ConvertAsync(source, bitrate, null, cancel.Token); }
                catch (OperationCanceledException) when (cancel.IsCancellationRequested && !token.IsCancellationRequested) { cancelled = true; }
                Require(cancelled, "in-flight conversion ignored cancellation");
            }
            var expected = new HashSet<string>(new[] { original, silent, first, second, third, fourth }, StringComparer.OrdinalIgnoreCase);
            Require(expected.Count == 6 && expected.SetEquals(Directory.EnumerateFileSystemEntries(work)),
                "expected four distinct sibling MP4s, both originals and no temporary files or directories");
            Require(originalHash.SequenceEqual(Digest(original)) && silentHash.SequenceEqual(Digest(silent)), "source media was modified");
            return $"Transcode: 384x216 at 420 kbps ({bitrateBytes:N0}/{bitrate.EstimatedBytes:N0} actual/estimated bytes); "
                + $"512x288 at 40% ({percentBytes:N0}/{percent.EstimatedBytes:N0} bytes). Linked dimensions, original-size caps and 75x150 H.264 output verified. H.264 at {Fps} fps, AAC/no audio, "
                + "duration, no overwrite, source retention, cancellation and cleanup verified.";
        }
        finally { Directory.Delete(work, recursive: true); }
    }

    private static async Task<TranscodeSource> ProbeFixtureAsync(string path, bool audio, CancellationToken token, int width = 512, int height = 288)
    {
        var source = await Transcoder.ProbeAsync(path, token);
        Require(StringComparer.OrdinalIgnoreCase.Equals(source.Path, path) && source.Width == width && source.Height == height
            && Math.Abs(source.Duration.TotalSeconds - Seconds) < 0.06 && source.Bytes == new FileInfo(path).Length && source.HasAudio == audio,
            "probe disagreed with the generated fixture");
        return source;
    }

    private static async Task<long> InspectAsync(string path, TranscodePlan plan, bool audio, CancellationToken token)
    {
        string json = await ToolAsync(FFmpegLocator.Resolve("ffprobe"), token, "-v", "error", "-count_frames", "-show_streams", "-show_format", "-of", "json", path);
        using var metadata = JsonDocument.Parse(json);
        var streams = metadata.RootElement.GetProperty("streams");
        Require(Path.GetExtension(path).Equals(".mp4", StringComparison.OrdinalIgnoreCase) &&
            metadata.RootElement.GetProperty("format").GetProperty("format_name").GetString()!.Split(',').Contains("mp4"), "output is not MP4");
        Require(streams.GetArrayLength() == (audio ? 2 : 1), "unexpected stream count");
        var v = streams.EnumerateArray().Single(s => s.GetProperty("codec_type").GetString() == "video");
        Require(v.GetProperty("codec_name").GetString() == "h264" && v.GetProperty("width").GetInt32() == plan.Width
            && v.GetProperty("height").GetInt32() == plan.Height && v.GetProperty("avg_frame_rate").GetString() == $"{Fps}/1"
            && v.GetProperty("nb_read_frames").GetString() == (Fps * Seconds).ToString(CultureInfo.InvariantCulture)
            && Math.Abs(Duration(v) - Seconds) < 0.06, "wrong codec, dimensions, frame rate, frame count or duration");
        if (audio)
        {
            var a = streams.EnumerateArray().Single(s => s.GetProperty("codec_type").GetString() == "audio");
            Require(a.GetProperty("codec_name").GetString() == "aac" && Math.Abs(Duration(a) - Seconds) < 0.08,
                "missing or truncated AAC track");
        }
        long bytes = new FileInfo(path).Length;
        // Short ABR encodes need some headroom for encoder startup and AAC priming.
        Require(Math.Abs((double)bytes / plan.EstimatedBytes - 1) <= 0.25, $"{bytes} output bytes differ by >25% from estimate {plan.EstimatedBytes}");
        return bytes;
    }

    private static double Duration(JsonElement stream) => double.Parse(stream.GetProperty("duration").GetString()!, CultureInfo.InvariantCulture);

    private sealed class ProgressProbe : IProgress<double>
    {
        private bool valid = true;
        private double last = -1;
        internal bool Completed => valid && last == 1;
        public void Report(double value) { valid &= value is >= 0 and <= 1; last = value; }
    }

    private static byte[] Digest(string path)
    {
        using var stream = File.OpenRead(path);
        return SHA256.HashData(stream);
    }

    private static async Task<string> ToolAsync(string executable, CancellationToken token, params string[] args)
    {
        var info = FFmpegProcess.StartInfo(executable);
        info.Add(args);
        using var process = Process.Start(info) ?? throw new InvalidOperationException($"Could not start {executable}");
        var log = new BoundedLog();
        using var registration = token.Register(() => FFmpegProcess.Kill(process));
        var stdout = process.StandardOutput.ReadToEndAsync();
        await Task.WhenAll(stdout, FFmpegProcess.DrainAsync(process.StandardError, log.Append), process.WaitForExitAsync());
        token.ThrowIfCancellationRequested();
        Require(process.ExitCode == 0, $"{Path.GetFileName(executable)} exited {process.ExitCode}: {log}");
        return await stdout;
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidDataException("Controlled transcode check: " + message);
    }
}
