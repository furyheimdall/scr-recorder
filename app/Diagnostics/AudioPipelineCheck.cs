using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ScrRecorder.Services;

namespace ScrRecorder.Diagnostics;

internal static class AudioPipelineCheck
{
    private const int Rate = 48000;
    private const int Seconds = 5;
    private const double ToneHz = 997;

    internal static async Task<string> RunAsync(string outputDirectory)
    {
        Directory.CreateDirectory(outputDirectory);
        string id = "audio-pipeline-" + Guid.NewGuid().ToString("N");
        string work = Path.Combine(outputDirectory, id);
        string destination = Path.Combine(work, "legacy.mp4");
        string parts = destination + ".parts";
        string video = Path.Combine(parts, "video.mkv");
        string pcm = Path.Combine(parts, "system.pcm");
        string ffmpeg = FFmpegLocator.Resolve();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        CancellationToken token = deadline.Token;
        Directory.CreateDirectory(parts);
        try
        {
            await RunToolAsync(ffmpeg, token, "-v", "error", "-nostdin", "-f", "lavfi", "-i",
                "testsrc2=size=1072x606:rate=30:duration=5", "-an", "-c:v", "libx264", "-preset", "ultrafast", video);

            using (var timeline = new PcmTimeline(pcm))
            {
                // Each half-second burst alone exceeds a typical pipe buffer. Nothing opens the
                // PCM for reading until after both bursts, the capture gap, and final padding.
                AppendBurst(timeline, Rate / 2, 0.45f, 0.20f);
                await Task.Delay(TimeSpan.FromMilliseconds(2200), token);
                AppendBurst(timeline, 7 * Rate / 2, 0.20f, 0.45f);
                timeline.Finish(Seconds * Rate);
            }
            byte[] marker = "destination must not be replaced"u8.ToArray();
            File.WriteAllBytes(destination, marker);
            using var locked = File.Open(destination, FileMode.Open, FileAccess.Read, FileShare.Read);
            string merged = await AudioMuxer.MergeAsync(video, pcm, destination, token);
            Require(!string.Equals(merged, destination, StringComparison.OrdinalIgnoreCase), "mux did not choose an alternate destination");
            string description = await VerifyMediaAsync(merged, ffmpeg, token);

            // Simulate an interrupted faststart MP4: the index is intact but media packets are missing.
            string final = Path.Combine(parts, "final.mp4");
            File.Copy(merged, final);
            using (var truncate = File.OpenWrite(final)) truncate.SetLength(truncate.Length / 2);
            byte[] finalHash = Digest(final), pcmHash = Digest(pcm), videoHash = Digest(video);
            string rebuilt = await RecordingRecovery.RecoverAsync(parts, token);
            Require(Path.GetDirectoryName(rebuilt) == work, "recovered output was not published next to the parts folder");
            await VerifyMediaAsync(rebuilt, ffmpeg, token);
            Require(finalHash.SequenceEqual(Digest(final)) && pcmHash.SequenceEqual(Digest(pcm)) && videoHash.SequenceEqual(Digest(video)),
                "recovery changed a source track or the damaged final.mp4");

            // Without raw tracks the intact final must suffice, even when a previous recovery exists.
            string intactParts = Path.Combine(work, "intact.mp4.parts");
            Directory.CreateDirectory(intactParts);
            string intact = Path.Combine(intactParts, "final.mp4");
            File.Copy(merged, intact);
            string previous = Path.Combine(work, "intact-recovered.mp4");
            File.WriteAllBytes(previous, marker);
            using (var writer = File.Open(intact, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
            {
                bool refused = false;
                try { await RecordingRecovery.RecoverAsync(intactParts, token); }
                catch (IOException e) when (e.Message.Contains(intact, StringComparison.OrdinalIgnoreCase)) { refused = true; }
                Require(refused, "recovery accepted an active source writer");
            }
            string copied = await RecordingRecovery.RecoverAsync(intactParts, token);
            Require(Path.GetDirectoryName(copied) == work && !string.Equals(copied, previous, StringComparison.OrdinalIgnoreCase),
                "recovery did not choose a fresh sibling path");
            await VerifyMediaAsync(copied, ffmpeg, token);
            Require(Digest(intact).SequenceEqual(Digest(merged)), "recovery changed the intact final.mp4");
            // A preview may open the finished staging file with read sharing but no delete sharing.
            using (var reader = File.Open(intact, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                string published = RecordingOutput.Publish(intact, Path.Combine(work, "preview-open.mp4"));
                Require(File.Exists(intact) && Digest(published).SequenceEqual(Digest(intact)),
                    "could not publish a complete MP4 while a reader denied renaming");
            }
            Require(marker.SequenceEqual(File.ReadAllBytes(previous)) && marker.SequenceEqual(File.ReadAllBytes(destination)),
                "existing MP4 was changed");

            string result = Path.Combine(outputDirectory, id + ".mp4");
            File.Move(merged, result);
            return $"Controlled pipeline: {description}; 997 Hz bursts, channel levels and silence verified after 2.2s without a reader. "
                + $"Locked destination and intact/truncated .parts recovery verified. {result}";
        }
        finally
        {
            Directory.Delete(work, recursive: true);
        }
    }

    private static byte[] Digest(string path)
    {
        using var input = File.OpenRead(path);
        return SHA256.HashData(input);
    }

    private static async Task<string> VerifyMediaAsync(string destination, string ffmpeg, CancellationToken token)
    {
        byte[] probe = await RunToolAsync(FFmpegLocator.Resolve("ffprobe"), token, "-v", "error",
            "-count_frames", "-show_streams", "-of", "json", destination);
        using var metadata = JsonDocument.Parse(probe);
        var streams = metadata.RootElement.GetProperty("streams");
        Require(streams.GetArrayLength() == 2, "expected one video and one audio stream");
        var v = streams.EnumerateArray().Single(s => s.GetProperty("codec_type").GetString() == "video");
        var a = streams.EnumerateArray().Single(s => s.GetProperty("codec_type").GetString() == "audio");
        Require(v.GetProperty("codec_name").GetString() == "h264" && v.GetProperty("width").GetInt32() == 1072
            && v.GetProperty("height").GetInt32() == 606 && v.GetProperty("r_frame_rate").GetString() == "30/1"
            && v.GetProperty("nb_read_frames").GetString() == "150", "expected 150 decoded H.264 frames at 1072x606, 30 fps");
        Require(a.GetProperty("codec_name").GetString() == "aac" && a.GetProperty("channels").GetInt32() == 2
            && a.GetProperty("sample_rate").GetString() == "48000", "expected stereo 48 kHz AAC");
        double vd = Number(v, "duration"), ad = Number(a, "duration");
        Require(Math.Abs(vd - Seconds) < 0.06 && Math.Abs(ad - Seconds) < 0.06 && Math.Abs(vd - ad) < 0.06,
            $"unexpected durations: video {vd:F3}s, audio {ad:F3}s");
        Require(Math.Abs(Number(v, "start_time")) < 0.04 && Math.Abs(Number(a, "start_time")) < 0.04,
            "streams did not start together at zero");

        byte[] decoded = await RunToolAsync(ffmpeg, token, "-v", "error", "-nostdin", "-i", destination,
            "-map", "0:a:0", "-f", "f32le", "-c:a", "pcm_f32le", "pipe:1");
        CheckWindow(decoded, 0.25, 0, 0);
        CheckWindow(decoded, 0.70, 0.45, 0.20);
        CheckWindow(decoded, 1.10, 0, 0);
        CheckWindow(decoded, 3.30, 0, 0);
        CheckWindow(decoded, 3.70, 0.20, 0.45);
        CheckWindow(decoded, 4.10, 0, 0);
        CheckWindow(decoded, 4.85, 0, 0);
        return $"H.264 1072x606 30 fps ({vd:F3}s), AAC stereo 48 kHz ({ad:F3}s)";
    }

    private static void AppendBurst(PcmTimeline timeline, int startFrame, float left, float right)
    {
        const int frames = 480; // 10 ms WASAPI-sized packets
        Span<float> samples = stackalloc float[frames * 2];
        for (int offset = 0; offset < Rate / 2; offset += frames)
        {
            for (int i = 0; i < frames; i++)
            {
                float sine = (float)Math.Sin(2 * Math.PI * ToneHz * (offset + i) / Rate);
                samples[2 * i] = left * sine;
                samples[2 * i + 1] = right * sine;
            }
            timeline.Append(MemoryMarshal.AsBytes(samples), startFrame + offset + frames);
        }
    }

    private static void CheckWindow(byte[] decoded, double start, double left, double right)
    {
        const int frames = Rate / 10;
        var samples = MemoryMarshal.Cast<byte, float>(decoded.AsSpan());
        int first = (int)Math.Round(start * Rate);
        Require(samples.Length >= (first + frames) * 2, $"decoded audio ends before window at {start:F2}s");
        for (int channel = 0; channel < 2; channel++)
        {
            double power = 0, sin = 0, cos = 0;
            for (int i = 0; i < frames; i++)
            {
                double sample = samples[2 * (first + i) + channel];
                power += sample * sample;
                double phase = 2 * Math.PI * ToneHz * i / Rate;
                sin += sample * Math.Sin(phase);
                cos += sample * Math.Cos(phase);
            }
            double amplitude = 2 * Math.Sqrt(sin * sin + cos * cos) / frames;
            double rms = Math.Sqrt(power / frames);
            double expected = channel == 0 ? left : right;
            Require(expected == 0 ? rms < 0.005 : Math.Abs(amplitude - expected) < 0.05,
                $"at {start:F2}s channel {channel + 1}: expected 997 Hz amplitude {expected:F2}, got {amplitude:F3} (RMS {rms:F3})");
        }
    }

    private static double Number(JsonElement stream, string key) =>
        double.Parse(stream.GetProperty(key).GetString()!, CultureInfo.InvariantCulture);

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidDataException("Controlled audio pipeline check: " + message);
    }

    private static async Task<byte[]> RunToolAsync(string executable, CancellationToken token, params string[] arguments)
    {
        var info = FFmpegProcess.StartInfo(executable);
        info.Add(arguments);
        using var process = Process.Start(info) ?? throw new InvalidOperationException($"Could not start {executable}");
        using var output = new MemoryStream();
        var log = new BoundedLog();
        using var onCancel = token.Register(() => FFmpegProcess.Kill(process));
        await Task.WhenAll(process.StandardOutput.BaseStream.CopyToAsync(output), FFmpegProcess.DrainAsync(process.StandardError, log.Append),
            process.WaitForExitAsync());
        token.ThrowIfCancellationRequested();
        Require(process.ExitCode == 0, $"{Path.GetFileName(executable)} exited {process.ExitCode}: {log}");
        return output.ToArray();
    }
}
