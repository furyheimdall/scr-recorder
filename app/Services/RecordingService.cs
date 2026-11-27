using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ScrRecorder.Models;

namespace ScrRecorder.Services;

public sealed class RecordingService : IAsyncDisposable
{
    private readonly SemaphoreSlim lifecycle = new(1, 1);
    private volatile RecorderState state = RecorderState.Idle;
    private Session? current;
    private string? currentFilePath;
    private bool disposed;

    public event EventHandler<RecordingProgress>? ProgressChanged;
    public event EventHandler<string>? Faulted;
    public RecorderState State => state;
    public string? CurrentFilePath => Volatile.Read(ref currentFilePath);

    public async Task StartAsync(RecordingSettings settings, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        await lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (current is not null)
            {
                if (!current.Completion.IsCompleted) throw new InvalidOperationException("이미 녹화 중입니다.");
                ReleaseSession(current);
                current = null;
            }
            state = RecorderState.Starting;
            // WASAPI/COM initialization, filesystem operations and process creation
            // never run on WPF's dispatcher, even when the caller has a UI context.
            await Task.Run(() => StartCoreAsync(settings, cancellationToken), CancellationToken.None).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            state = RecorderState.Idle;
            throw;
        }
        catch
        {
            if (current is null || current.Completion.IsCompleted) state = RecorderState.Faulted;
            throw;
        }
        finally { lifecycle.Release(); }
    }

    private async Task StartCoreAsync(RecordingSettings settings, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        CaptureRegion region = Validate(settings, out DisplayInfo display);
        IReadOnlyList<EncoderInfo> available = await EncoderCatalog.GetAvailableAsync(settings.Codec, cancellationToken).ConfigureAwait(false);
        bool automatic = string.Equals(settings.EncoderId, "auto", StringComparison.Ordinal);
        EncoderInfo encoder = automatic ? available.First(candidate => candidate.Id != "auto") :
            available.FirstOrDefault(candidate => candidate.Id == settings.EncoderId && candidate.Id != "auto") ??
            throw new InvalidOperationException($"선택한 {settings.Codec} 인코더 '{settings.EncoderId}'를 사용할 수 없습니다. 인코더 목록과 드라이버를 확인하세요.");
        bool directD3D11 = false;
        bool oddGameDimensions = settings.Mode == CaptureMode.Game && ((display.Width & 1) != 0 || (display.Height & 1) != 0);
        if (settings.Mode == CaptureMode.Game && !oddGameDimensions)
        {
            if (automatic)
            {
                // Prefer an encoder which can consume this display adapter's actual
                // D3D11 surfaces over a different GPU requiring a CPU round trip.
                foreach (EncoderInfo candidate in available.Where(candidate => candidate.Hardware))
                {
                    if (await EncoderCatalog.SupportsDirectD3D11Async(candidate, display.AdapterIndex, cancellationToken).ConfigureAwait(false))
                    {
                        encoder = candidate;
                        directD3D11 = true;
                        break;
                    }
                }
            }
            else directD3D11 = await EncoderCatalog.SupportsDirectD3D11Async(encoder, display.AdapterIndex, cancellationToken).ConfigureAwait(false);
        }
        cancellationToken.ThrowIfCancellationRequested();
        string file = OutputPath(settings.OutputDirectory, reserve: !settings.CaptureSystemAudio);
        Session? session = null;
        try
        {
            session = new Session(file, encoder, directD3D11);
            if (settings.CaptureSystemAudio)
            {
                Directory.CreateDirectory(session.WorkDirectory);
                session.Audio = new SystemAudioCapture(session.AudioPath);
            }
            current = session;
            Volatile.Write(ref currentFilePath, file);
            session.ClockStart = Stopwatch.GetTimestamp();
            session.EpochMicroseconds = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1000;
            session.Process.StartInfo = BuildCommand(settings, region, display, session, oddGameDimensions);
            cancellationToken.ThrowIfCancellationRequested();
            if (!session.Process.Start()) throw new InvalidOperationException("FFmpeg 프로세스를 시작하지 못했습니다.");
            session.ProcessStarted = true;
            session.Stderr = FFmpegProcess.DrainAsync(session.Process.StandardError, session.Log.Append);
            session.Stdout = FFmpegProcess.DrainAsync(session.Process.StandardOutput, line => ReadProgress(session, line));
            session.AudioTask = session.Audio?.RunAsync(session.ClockStart, session.Shutdown.Token);
            session.Completion = MonitorAsync(session);
            session.MonitorStarted = true;
            await session.Ready.Task.WaitAsync(TimeSpan.FromSeconds(35), cancellationToken).ConfigureAwait(false);
            if (session.Failure is not null || session.Completion.IsCompleted)
                throw new InvalidOperationException(session.Failure ?? "FFmpeg이 녹화 시작 직후 종료되었습니다.");
            state = RecorderState.Recording;
        }
        catch
        {
            if (session is not null)
            {
                Interlocked.Exchange(ref session.StopRequested, 1);
                session.Shutdown.Cancel();
                if (session.ProcessStarted)
                {
                    FFmpegProcess.Kill(session.Process);
                    if (!session.MonitorStarted)
                    {
                        await session.Process.WaitForExitAsync().ConfigureAwait(false);
                        if (session.Audio is not null) await session.Audio.DisposeAsync().ConfigureAwait(false);
                    }
                    else await session.Completion.ConfigureAwait(false);
                }
                else if (session.Audio is not null) await session.Audio.DisposeAsync().ConfigureAwait(false);
                ReleaseSession(session);
                current = null;
                if (session.Frames == 0) CleanScratch(session);
            }
            if (!settings.CaptureSystemAudio) RemoveEmptyOutput(file);
            throw;
        }
    }

    public async Task<RecordingResult> StopAsync(CancellationToken cancellationToken = default)
    {
        await lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            Session session = current ?? throw new InvalidOperationException("진행 중인 녹화가 없습니다.");
            state = RecorderState.Stopping;
            return await Task.Run(() => StopCoreAsync(session, cancellationToken), CancellationToken.None).ConfigureAwait(false);
        }
        finally { lifecycle.Release(); }
    }

    private async Task<RecordingResult> StopCoreAsync(Session session, CancellationToken cancellationToken)
    {
        Interlocked.Exchange(ref session.StopRequested, 1);
        bool successful = false;
        TimeSpan elapsed = Stopwatch.GetElapsedTime(session.ClockStart);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!session.Completion.IsCompleted) session.Audio?.Complete();
            if (!session.Process.HasExited)
            {
                try
                {
                    await session.Process.StandardInput.WriteLineAsync("q").WaitAsync(TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false);
                    await session.Process.StandardInput.FlushAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (IOException) when (session.Process.HasExited) { }
                catch (InvalidOperationException) when (session.Process.HasExited) { }
            }
            await session.Completion.WaitAsync(TimeSpan.FromSeconds(20), cancellationToken).ConfigureAwait(false);
            if (session.Failure is not null) throw new InvalidOperationException(session.Failure);
            var video = new FileInfo(session.VideoPath);
            if (!video.Exists || video.Length == 0 || session.Frames == 0)
                throw new IOException("FFmpeg이 유효한 비디오 트랙을 완성하지 못했습니다.");
            string savedPath = session.FilePath;
            if (session.Audio is not null)
            {
                ProgressChanged?.Invoke(this, new RecordingProgress(elapsed, video.Length, 0, "영상과 시스템 소리를 MP4로 저장 중…"));
                savedPath = await AudioMuxer.MergeAsync(session.VideoPath, session.AudioPath, savedPath, cancellationToken, session.Encoder.Codec).ConfigureAwait(false);
                CleanScratch(session);
            }
            var file = new FileInfo(savedPath);
            long length = file.Length;
            Volatile.Write(ref currentFilePath, savedPath);
            successful = true;
            return new RecordingResult(savedPath, elapsed, length, session.Status);
        }
        catch (TimeoutException exception)
        {
            throw new IOException("FFmpeg이 제한 시간 안에 녹화를 종료하지 못했습니다. 미완성 파일은 성공한 녹화로 처리하지 않았습니다.", exception);
        }
        catch (IOException error) when ((error.HResult & 0xffff) is 32 or 33)
        {
            throw new IOException($"다른 프로세스가 녹화 파일을 사용 중입니다. 해당 파일의 재생이나 미리 보기를 닫아 주세요.\n{error.Message}", error);
        }
        finally
        {
            if (!session.Completion.IsCompleted)
            {
                session.Shutdown.Cancel();
                FFmpegProcess.Kill(session.Process);
                await session.Completion.ConfigureAwait(false);
            }
            if (!successful && session.Audio is null) RemoveEmptyOutput(session.FilePath);
            ReleaseSession(session);
            if (ReferenceEquals(current, session)) current = null;
            state = successful ? RecorderState.Idle : RecorderState.Faulted;
        }
    }

    private async Task MonitorAsync(Session session)
    {
        try
        {
            Task exit = session.Process.WaitForExitAsync();
            if (session.AudioTask is not null)
            {
                Task first = await Task.WhenAny(exit, session.AudioTask).ConfigureAwait(false);
                if (ReferenceEquals(first, session.AudioTask))
                {
                    try
                    {
                        await session.AudioTask.ConfigureAwait(false);
                        if (Volatile.Read(ref session.StopRequested) == 0)
                            session.Fail("시스템 오디오 스트림이 예기치 않게 종료되었습니다.");
                    }
                    catch (Exception exception)
                    {
                        if (!session.Shutdown.IsCancellationRequested) session.Fail(exception.Message);
                    }
                    if (session.Failure is not null) FFmpegProcess.Kill(session.Process);
                }
            }
            await exit.ConfigureAwait(false);
            if (Volatile.Read(ref session.StopRequested) != 0 && !session.Shutdown.IsCancellationRequested && session.AudioTask is not null)
                await session.AudioTask.WaitAsync(TimeSpan.FromSeconds(8)).ConfigureAwait(false);
            await Task.WhenAll(session.Stderr, session.Stdout).ConfigureAwait(false);
            if (session.Process.ExitCode != 0)
                session.Fail($"FFmpeg 녹화 실패 (종료 코드 {session.Process.ExitCode}). {CaptureFailureHint}\n{session.Log}");
            else if (Volatile.Read(ref session.StopRequested) == 0)
                session.Fail($"FFmpeg이 예기치 않게 종료되었습니다. {CaptureFailureHint}\n{session.Log}");
            else if (Interlocked.Read(ref session.Frames) == 0)
                session.Fail("인코딩된 비디오 프레임이 없습니다. 녹화 파일이 완성되지 않았습니다.\n" + session.Log);
        }
        catch (Exception exception) { session.Fail("녹화 처리 중 오류가 발생했습니다: " + exception.Message); }
        finally
        {
            session.Shutdown.Cancel();
            if (!session.Process.HasExited)
            {
                FFmpegProcess.Kill(session.Process);
                await session.Process.WaitForExitAsync().ConfigureAwait(false);
            }
            if (session.Audio is not null)
            {
                try { await session.Audio.DisposeAsync().ConfigureAwait(false); }
                catch (Exception exception) { session.Fail("오디오 캡처 종료 실패: " + exception.Message); }
            }
            if (session.Failure is not null)
                session.Ready.TrySetException(new InvalidOperationException(session.Failure));
            else session.Ready.TrySetException(new InvalidOperationException("FFmpeg이 시작되기 전에 종료되었습니다."));
            if (Volatile.Read(ref session.StopRequested) == 0 && ReferenceEquals(current, session))
            {
                state = RecorderState.Faulted;
                Faulted?.Invoke(this, session.Failure ?? "녹화 프로세스가 종료되었습니다.");
            }
        }
    }

    private const string CaptureFailureHint = "게임은 창/테두리 없는 창 모드를 사용하세요. 보호된 콘텐츠, 보안 데스크톱, 일부 독점 전체 화면 및 연결 해제된 디스플레이는 캡처할 수 없습니다.";

    private void ReadProgress(Session session, string line)
    {
        int separator = line.IndexOf('=');
        if (separator < 0) return;
        ReadOnlySpan<char> key = line.AsSpan(0, separator);
        ReadOnlySpan<char> value = line.AsSpan(separator + 1).Trim();
        if (key.SequenceEqual("frame") && long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long frames))
        {
            Interlocked.Exchange(ref session.Frames, frames);
            if (frames > 0) session.Ready.TrySetResult();
        }
        else if (key.SequenceEqual("total_size") && long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long bytes))
            Interlocked.Exchange(ref session.Bytes, Math.Max(0, bytes));
        else if (key.SequenceEqual("progress"))
        {
            ProgressChanged?.Invoke(this, new RecordingProgress(
                Stopwatch.GetElapsedTime(session.ClockStart),
                Interlocked.Read(ref session.Bytes), session.Audio?.Peak ?? 0, session.Status));
        }
    }

    private static ProcessStartInfo BuildCommand(RecordingSettings settings, CaptureRegion region, DisplayInfo display, Session session, bool oddGameDimensions)
    {
        ProcessStartInfo info = FFmpegProcess.StartInfo(FFmpegLocator.Resolve());
        info.Add("-hide_banner", "-loglevel", "warning", "-nostats", "-stats_period", "0.25", "-progress", "pipe:1", "-y", "-copyts");
        if (settings.Mode == CaptureMode.Game)
            info.Add("-init_hw_device", $"d3d11va=desktop:{display.AdapterIndex}", "-filter_hw_device", "desktop");
        else
            info.Add("-thread_queue_size", "16", "-use_wallclock_as_timestamps", "1", "-f", "gdigrab", "-framerate", Number(settings.FrameRate),
                "-draw_mouse", settings.IncludeCursor ? "1" : "0", "-offset_x", Number(region.X), "-offset_y", Number(region.Y),
                "-video_size", $"{region.Width}x{region.Height}", "-i", "desktop");
        string epoch = session.EpochMicroseconds.ToString(CultureInfo.InvariantCulture);
        string clock = settings.Mode == CaptureMode.Game ? $"setpts=(RTCTIME-{epoch})/1000000/TB" : $"setpts=PTS-{epoch}/1000000/TB";
        string video = clock + $",fps={settings.FrameRate}:start_time=0";
        if (settings.Mode == CaptureMode.Game)
        {
            if (!session.DirectD3D11)
            {
                video += ",hwdownload,format=bgra";
                if (oddGameDimensions) video += ",crop=trunc(iw/2)*2:trunc(ih/2)*2";
                video += ",format=" + EncoderCatalog.SoftwarePixelFormat(session.Encoder);
            }
            info.Add("-filter_complex", $"ddagrab=output_idx={display.OutputIndex}:framerate={settings.FrameRate}:draw_mouse={(settings.IncludeCursor ? 1 : 0)}:output_fmt=bgra,{video}[video]", "-map", "[video]");
        }
        else info.Add("-map", "0:v:0", "-vf", video + ",format=" + EncoderCatalog.SoftwarePixelFormat(session.Encoder));
        info.Add("-an");
        EncoderCatalog.AddEncodingArguments(info, session.Encoder, settings.FrameRate, settings.BitrateMbps, session.DirectD3D11);
        info.Add("-fps_mode", "cfr");
        if (session.Audio is null)
        {
            if (settings.Codec == VideoCodec.H265) info.Add("-tag:v", "hvc1");
            else if (settings.Codec == VideoCodec.AV1) info.Add("-tag:v", "av01");
            info.Add("-movflags", "+faststart", "-f", "mp4");
        }
        else info.Add("-f", "matroska");
        info.Add(session.VideoPath);
        return info;
    }

    private static CaptureRegion Validate(RecordingSettings settings, out DisplayInfo display)
    {
        if (!Enum.IsDefined(settings.Mode) || !Enum.IsDefined(settings.Codec)) throw new ArgumentException("잘못된 캡처 모드 또는 코덱입니다.");
        if (settings.FrameRate is < 1 or > 120) throw new ArgumentOutOfRangeException(nameof(settings), "프레임 속도는 1–120 FPS여야 합니다. 권장값은 30 또는 60 FPS입니다.");
        if (settings.BitrateMbps is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(settings), "비트레이트는 1–100 Mbps여야 합니다.");
        if (string.IsNullOrWhiteSpace(settings.OutputDirectory)) throw new ArgumentException("저장 폴더를 선택하세요.", nameof(settings));
        if (string.IsNullOrWhiteSpace(settings.EncoderId)) throw new ArgumentException("인코더를 선택하세요.", nameof(settings));
        IReadOnlyList<DisplayInfo> displays = DisplayCatalog.GetDisplays();
        display = settings.Display is null ? displays[0] :
            displays.FirstOrDefault(candidate => candidate.DeviceName == settings.Display.DeviceName && candidate.AdapterIndex == settings.Display.AdapterIndex && candidate.OutputIndex == settings.Display.OutputIndex) ??
            throw new InvalidOperationException("선택한 디스플레이가 연결되어 있지 않습니다. 디스플레이 목록을 새로 선택하세요.");
        if (settings.Mode == CaptureMode.Game && (display.AdapterIndex < 0 || display.OutputIndex < 0))
            throw new InvalidOperationException("선택한 모니터는 DXGI 게임 캡처를 제공하지 않습니다. 로컬 디스플레이에 연결하거나 화면 녹화 모드를 선택하세요.");
        CaptureRegion region = (settings.Mode == CaptureMode.Region ? settings.Region : display.Bounds).EvenSize();
        if (!region.IsValid) throw new ArgumentException("녹화 영역은 최소 2 × 2 픽셀이어야 합니다.", nameof(settings));
        long right = (long)region.X + region.Width;
        long bottom = (long)region.Y + region.Height;
        if (region.X < displays.Min(item => item.X) || region.Y < displays.Min(item => item.Y) ||
            right > displays.Max(item => (long)item.X + item.Width) || bottom > displays.Max(item => (long)item.Y + item.Height) ||
            !displays.Any(item => region.X < (long)item.X + item.Width && right > item.X && region.Y < (long)item.Y + item.Height && bottom > item.Y))
            throw new ArgumentException("녹화 영역이 실제 Windows 데스크톱 범위를 벗어났습니다. 영역을 다시 선택하세요.", nameof(settings));
        return region;
    }

    private static string OutputPath(string directory, bool reserve)
    {
        string folder = Path.GetFullPath(Environment.ExpandEnvironmentVariables(directory));
        Directory.CreateDirectory(folder);
        while (true)
        {
            string path = Path.Combine(folder, $"SCR_{DateTime.Now:yyyyMMdd_HHmmss_fff}_{Guid.NewGuid():N}.mp4");
            if (!reserve) return path;
            try
            {
                using var reservation = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                return path;
            }
            catch (IOException) when (File.Exists(path)) { }
        }
    }

    private static void RemoveEmptyOutput(string path)
    {
        try { if (File.Exists(path) && new FileInfo(path).Length == 0) File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static void CleanScratch(Session session)
    {
        try
        {
            if (!Directory.Exists(session.WorkDirectory)) return;
            File.Delete(Path.Combine(session.WorkDirectory, "video.mkv"));
            File.Delete(session.AudioPath);
            Directory.Delete(session.WorkDirectory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Debug.WriteLine(ex); }
    }

    private static string Number(int value) => value.ToString(CultureInfo.InvariantCulture);

    private static void ReleaseSession(Session session)
    {
        session.Process.Dispose();
        session.Shutdown.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        await lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            if (disposed) return;
            disposed = true;
            Session? session = current;
            if (session is not null)
            {
                state = RecorderState.Stopping;
                try { await Task.Run(() => StopCoreAsync(session, CancellationToken.None)).ConfigureAwait(false); }
                catch (Exception exception) { Debug.WriteLine(exception); }
            }
        }
        finally { lifecycle.Release(); }
    }

    private sealed class Session
    {
        internal readonly string FilePath;
        internal readonly EncoderInfo Encoder;
        internal SystemAudioCapture? Audio;
        internal readonly string WorkDirectory;
        internal readonly string AudioPath;
        internal string VideoPath => Audio is null ? FilePath : Path.Combine(WorkDirectory, "video.mkv");
        internal readonly bool DirectD3D11;
        internal readonly string Status;
        internal readonly Process Process = new();
        internal readonly CancellationTokenSource Shutdown = new();
        internal readonly BoundedLog Log = new();
        internal readonly TaskCompletionSource Ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task Stderr = Task.CompletedTask;
        internal Task Stdout = Task.CompletedTask;
        internal Task? AudioTask;
        internal Task Completion = Task.CompletedTask;
        internal string? Failure;
        internal bool ProcessStarted;
        internal bool MonitorStarted;
        internal int StopRequested;
        internal long EpochMicroseconds;
        internal long Frames;
        internal long ClockStart;
        internal long Bytes;

        internal Session(string filePath, EncoderInfo encoder, bool directD3D11)
        {
            FilePath = filePath;
            Encoder = encoder;
            WorkDirectory = filePath + ".parts";
            AudioPath = Path.Combine(WorkDirectory, "system.pcm");
            DirectD3D11 = directD3D11;
            Status = $"{encoder.Codec} · {encoder.Name} ({encoder.Id})" + (directD3D11 ? " · GPU 직접 캡처" : string.Empty);
        }

        internal void Fail(string message) => Interlocked.CompareExchange(ref Failure, message, null);
    }
}
