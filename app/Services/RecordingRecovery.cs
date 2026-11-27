using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace ScrRecorder.Services;

internal static class RecordingRecovery
{
    internal static async Task<string> RecoverAsync(string partsDirectory, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var parts = new DirectoryInfo(partsDirectory);
        const string suffix = ".mp4.parts";
        if (!parts.Name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) || parts.Parent is not { } parent)
            throw new IOException($"녹화의 .mp4.parts 폴더를 선택하세요: {parts.FullName}");

        string finalPath = Path.Combine(parts.FullName, "final.mp4");
        string videoPath = Path.Combine(parts.FullName, "video.mkv");
        string pcmPath = Path.Combine(parts.FullName, "system.pcm");
        using var final = OpenClosedInput(finalPath);
        using var video = OpenClosedInput(videoPath);
        using var pcm = OpenClosedInput(pcmPath);

        string stem = Path.Combine(parent.FullName, parts.Name[..^suffix.Length] + "-recovered");
        string staging = Path.Combine(parent.FullName, $".recovery-{Guid.NewGuid():N}.recovering");
        string? owned = null;
        try
        {
            string? finalProblem = final is { Length: > 0 }
                ? await MediaProblemAsync(finalPath, token).ConfigureAwait(false)
                : "파일이 없거나 비어 있습니다.";
            if (finalProblem is null)
            {
                using var output = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true);
                owned = staging;
                await final!.CopyToAsync(output, token).ConfigureAwait(false);
                await output.FlushAsync(token).ConfigureAwait(false);
            }
            else
            {
                if (video is not { Length: > 0 } || pcm is not { Length: >= 4 } || pcm.Length % 4 != 0)
                    throw new InvalidDataException($"{finalPath}: {finalProblem}\n복구에 필요한 트랙이 없거나 불완전합니다: {videoPath}, {pcmPath}");
                owned = await AudioMuxer.MergeAsync(videoPath, pcmPath, staging, token).ConfigureAwait(false);
                if (await MediaProblemAsync(owned, token).ConfigureAwait(false) is { } problem)
                    throw new InvalidDataException($"트랙에서 복구한 MP4를 재생할 수 없습니다: {problem}");
            }

            token.ThrowIfCancellationRequested();
            return RecordingOutput.Publish(owned, stem + ".mp4");
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            throw new IOException($"녹화를 복구하지 못했습니다. 원본 폴더: {parts.FullName}\n{e.Message}", e);
        }
        finally
        {
            if (owned is not null) RecordingOutput.DeleteTemporary(owned);
        }
    }

    // On Windows FileShare.Read conflicts even with a writer that allows shared readers.
    // Hold all existing inputs until publication, including tracks not used by the copy path.
    private static FileStream? OpenClosedInput(string path)
    {
        try { return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true); }
        catch (FileNotFoundException) { return null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new IOException($"원본을 읽을 수 없습니다. 녹화와 파일 쓰기가 종료된 후 다시 시도하세요: {path}\n{e.Message}", e);
        }
    }

    private static async Task<string?> MediaProblemAsync(string path, CancellationToken token)
    {
        // A faststart MP4 can retain a perfect-looking index even if its payload was cut off.
        // Require both streams to actually decode through EOF, not just exist in the header.
        var info = FFmpegProcess.StartInfo(FFmpegLocator.Resolve());
        info.Add("-nostdin", "-v", "error", "-xerror", "-abort_on", "empty_output_stream", "-err_detect", "explode",
            "-i", path, "-map", "0:v:0", "-map", "0:a:0", "-f", "null", "-");
        var (success, error) = await FFmpegProcess.ProbeAsync(info, token, Timeout.InfiniteTimeSpan).ConfigureAwait(false);
        return success && error.Length == 0 ? null : $"영상·음성 디코딩 실패: {error}";
    }
}
