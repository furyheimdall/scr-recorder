using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace ScrRecorder.Services;

internal sealed record TranscodeSource(string Path, int Width, int Height, TimeSpan Duration, long Bytes, bool HasAudio);
internal sealed record TranscodePlan(int Width, int Height, int VideoKbps, long EstimatedBytes);

internal static class Transcoder
{
    private const int MinKbps = 50, MaxKbps = 200_000, AudioKbps = 128;
    // Approximation, not a cap: header + sample tables and other MP4 overhead.
    private const int HeaderBytes = 2048;
    private const decimal MuxFactor = 1.01m;

    internal static async Task<TranscodeSource> ProbeAsync(string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        path = Path.GetFullPath(path);
        using var input = OpenSource(path);
        var info = FFmpegProcess.StartInfo(FFmpegLocator.Resolve("ffprobe"));
        info.Add("-v", "error", "-f", "mov", "-show_entries",
            "format=duration:stream=codec_type,width,height:stream_disposition=attached_pic", "-of", "json", "-i", path);
        string json = string.Empty;
        await RunAsync(info, async stdout =>
        {
            json = await ReadBoundedAsync(stdout, 65536, rejectOverflow: true).ConfigureAwait(false);
        }, token).ConfigureAwait(false);
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            int width = 0, height = 0;
            bool hasAudio = false, hasVideo = false;
            foreach (var stream in root.GetProperty("streams").EnumerateArray())
            {
                string? kind = stream.GetProperty("codec_type").GetString();
                if (kind == "audio") hasAudio = true;
                if (kind != "video" || hasVideo || (stream.TryGetProperty("disposition", out var disposition) &&
                    disposition.TryGetProperty("attached_pic", out var attached) && attached.GetInt32() != 0)) continue;
                width = stream.GetProperty("width").GetInt32();
                height = stream.GetProperty("height").GetInt32();
                hasVideo = true;
            }
            if (!hasVideo) throw new InvalidDataException("MP4 파일에 변환할 영상이 없습니다.");
            if (!root.GetProperty("format").TryGetProperty("duration", out var duration) ||
                !decimal.TryParse(duration.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out decimal seconds) ||
                seconds <= 0 || seconds > (decimal)long.MaxValue / TimeSpan.TicksPerSecond)
                throw new InvalidDataException("영상 길이를 확인할 수 없습니다.");
            var source = new TranscodeSource(path, width, height, TimeSpan.FromTicks((long)(seconds * TimeSpan.TicksPerSecond)), input.Length, hasAudio);
            ValidateSource(source);
            return source;
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or System.Collections.Generic.KeyNotFoundException or FormatException)
        {
            throw new InvalidDataException("FFprobe의 영상 정보를 읽을 수 없습니다.", error);
        }
    }

    internal static (int Width, int Height) Fit(TranscodeSource source, bool fromWidth, int pixels)
    {
        int axis = fromWidth ? source.Width : source.Height;
        int other = fromWidth ? source.Height : source.Width;
        if (pixels < 2) throw new ArgumentException("가로와 세로는 2픽셀 이상이어야 합니다.");
        int bounded = Math.Min(pixels, axis);
        int linked = (int)(((long)bounded * other + axis / 2) / axis);
        if (linked < 2) throw new ArgumentException("이 크기로는 원본 비율을 유지할 수 없습니다. 더 큰 값을 입력하세요.");
        return fromWidth ? (bounded, linked) : (linked, bounded);
    }

    internal static TranscodePlan Plan(TranscodeSource source, (int Width, int Height) size, bool byPercent, double value)
    {
        ValidateSource(source);
        if (size.Width < 2 || size.Height < 2 || size.Width > source.Width || size.Height > source.Height)
            throw new ArgumentException("출력 해상도는 원본을 초과할 수 없습니다.");

        // Decimal units throughout: one kbps for one second is 125 bytes.
        decimal bytesPerKbps = (decimal)source.Duration.Ticks / TimeSpan.TicksPerSecond * 125;
        int audio = source.HasAudio ? AudioKbps : 0;
        int video;
        if (byPercent)
        {
            if (!double.IsFinite(value) || value <= 0 || value > 100) throw new ArgumentException("출력 용량은 원본의 0% 초과, 100% 이하여야 합니다.");
            decimal target = source.Bytes * (decimal)value / 100;
            decimal kbps = (target - HeaderBytes) / MuxFactor / bytesPerKbps - audio;
            if (kbps < MinKbps) throw new ArgumentException("선택한 용량이 너무 작습니다. MP4 및 오디오 용량을 제외한 영상 비트레이트는 0.05 Mbps 이상이어야 합니다.");
            if (kbps > MaxKbps) throw new ArgumentException("선택한 용량에는 200 Mbps를 초과하는 영상 비트레이트가 필요합니다. 비율을 낮추세요.");
            video = (int)decimal.Floor(kbps);
        }
        else
        {
            if (!double.IsFinite(value) || value < 0.05 || value > 200) throw new ArgumentException("영상 비트레이트는 0.05~200 Mbps 범위여야 합니다.");
            video = (int)decimal.Round((decimal)value * 1000, 0, MidpointRounding.AwayFromZero);
        }
        decimal bytes = decimal.Ceiling(HeaderBytes + (video + audio) * bytesPerKbps * MuxFactor);
        if (bytes > long.MaxValue) throw new ArgumentException("예상 파일 크기가 지원 범위를 초과합니다.");
        return new TranscodePlan(size.Width, size.Height, video, (long)bytes);
    }

    internal static async Task<string> ConvertAsync(TranscodeSource source, TranscodePlan plan, IProgress<double>? progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        ValidateSource(source);
        if (plan.Width < 2 || plan.Width > source.Width || plan.Height < 2 || plan.Height > source.Height ||
            plan.VideoKbps is < MinKbps or > MaxKbps)
            throw new ArgumentException("출력 해상도 또는 영상 비트레이트가 지원 범위를 벗어났습니다.");
        string path = Path.GetFullPath(source.Path);
        using var input = OpenSource(path);
        if (input.Length != source.Bytes) throw new IOException("원본 파일 크기가 변경되었습니다. 파일을 다시 선택하세요.");
        string directory = Path.GetDirectoryName(path)!;
        string work = Path.Combine(directory, $".scr-transcode-{Guid.NewGuid():N}");
        string staged = Path.Combine(work, "output.tmp");
        string requested = Path.Combine(directory, FormattableString.Invariant($"{Path.GetFileNameWithoutExtension(path)}-{plan.Height}p-{plan.VideoKbps}k.mp4"));
        string executable = FFmpegLocator.Resolve();
        Directory.CreateDirectory(work);
        try
        {
            progress?.Report(0);
            for (int pass = 1; pass <= 2; pass++)
            {
                var info = FFmpegProcess.StartInfo(executable);
                // Relative ASCII stats prefix: x264 may create several sidecars, all private to this job.
                info.WorkingDirectory = work;
                info.Add("-hide_banner", "-v", "error", "-nostats", "-nostdin", "-n", "-progress", "pipe:1", "-f", "mov", "-noautorotate", "-i", path,
                    "-map", "0:V:0", "-vf", FormattableString.Invariant($"scale={plan.Width}:{plan.Height}:flags=lanczos,setsar=1"),
                    "-c:v", "libx264", "-pix_fmt", ((plan.Width | plan.Height) & 1) == 0 ? "yuv420p" : "yuv444p", "-b:v", FormattableString.Invariant($"{plan.VideoKbps}k"),
                    "-fps_mode", "passthrough", "-passlogfile", "stats", "-pass", pass == 1 ? "1" : "2");
                if (pass == 1) info.Add("-an", "-f", "null", "-");
                else
                {
                    if (source.HasAudio) info.Add("-map", "0:a:0", "-c:a", "aac", "-ar", "48000", "-ac", "2", "-b:a", FormattableString.Invariant($"{AudioKbps}k"));
                    else info.Add("-an");
                    info.Add("-map_metadata", "-1", "-map_chapters", "-1", "-movflags", "+faststart", "-f", "mp4", staged);
                }
                await RunAsync(info, stdout => ReadProgressAsync(stdout, source.Duration, pass, progress), token).ConfigureAwait(false);
            }
            if (new FileInfo(staged).Length <= 0) throw new IOException("변환된 MP4 파일이 비어 있습니다.");
            token.ThrowIfCancellationRequested();
            string result = RecordingOutput.Publish(staged, requested);
            progress?.Report(1);
            return result;
        }
        finally
        {
            Directory.Delete(work, recursive: true);
        }
    }

    private static FileStream OpenSource(string path)
    {
        if (!string.Equals(Path.GetExtension(path), ".mp4", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("로컬 MP4 녹화 파일을 선택하세요.");
        try { return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read); }
        catch (IOException error) when ((error.HResult & 0xffff) is 32 or 33)
        {
            throw new IOException("파일이 녹화 중이거나 다른 프로그램에서 사용 중입니다. 저장이 끝난 후 다시 시도하세요.", error);
        }
    }

    private static void ValidateSource(TranscodeSource source)
    {
        if (source.Width is < 2 or > 65535 || source.Height is < 2 or > 65535 || source.Duration <= TimeSpan.Zero || source.Bytes <= 0)
            throw new InvalidDataException("원본 영상의 해상도, 길이 또는 파일 크기가 올바르지 않습니다.");
    }

    private static async Task RunAsync(ProcessStartInfo info, Func<StreamReader, Task> readOutput, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var process = new Process { StartInfo = info };
        if (!process.Start()) throw new IOException("미디어 처리 도구를 시작할 수 없습니다.");
        using var cancel = token.Register(static state => FFmpegProcess.Kill((Process)state!), process);
        Task<string> errors = ReadBoundedAsync(process.StandardError, 8192, rejectOverflow: false);
        string detail;
        try
        {
            await readOutput(process.StandardOutput).ConfigureAwait(false);
            await process.WaitForExitAsync().ConfigureAwait(false);
        }
        finally
        {
            if (!process.HasExited)
            {
                FFmpegProcess.Kill(process);
                await process.WaitForExitAsync().ConfigureAwait(false);
            }
            detail = await errors.ConfigureAwait(false);
        }
        token.ThrowIfCancellationRequested();
        if (process.ExitCode != 0) throw new IOException($"{Path.GetFileNameWithoutExtension(info.FileName)} 처리 실패 (코드 {process.ExitCode}): {detail.Trim()}");
    }

    private static async Task<string> ReadBoundedAsync(StreamReader reader, int limit, bool rejectOverflow)
    {
        var text = new StringBuilder();
        var buffer = new char[2048];
        int count;
        while ((count = await reader.ReadAsync(buffer.AsMemory()).ConfigureAwait(false)) != 0)
        {
            int keep = Math.Min(count, limit - text.Length);
            if (rejectOverflow && keep != count) throw new InvalidDataException("FFprobe 영상 정보가 지원 크기를 초과합니다.");
            text.Append(buffer, 0, keep);
        }
        return text.ToString();
    }

    private static async Task ReadProgressAsync(StreamReader reader, TimeSpan duration, int pass, IProgress<double>? progress)
    {
        // Keep only a bounded counter line, even if a tool emits malformed progress.
        const string key = "out_time_us=";
        var buffer = new char[1024];
        var line = new char[96];
        int used = 0, count;
        double previous = 0;
        while ((count = await reader.ReadAsync(buffer.AsMemory()).ConfigureAwait(false)) != 0)
        {
            if (progress == null) continue;
            for (int i = 0; i < count; i++)
            {
                if (buffer[i] != '\n')
                {
                    if (used < line.Length) line[used++] = buffer[i];
                    continue;
                }
                ReadOnlySpan<char> counter = line.AsSpan(0, used);
                used = 0;
                if (counter.Length == line.Length || !counter.StartsWith(key, StringComparison.Ordinal) ||
                    !long.TryParse(counter[key.Length..], NumberStyles.Integer, CultureInfo.InvariantCulture, out long us)) continue;
                double fraction = Math.Clamp(us * 10d / duration.Ticks, 0, 1);
                if (fraction <= previous) continue;
                previous = fraction;
                progress.Report((pass - 1 + fraction) * 0.495);
            }
        }
    }
}
