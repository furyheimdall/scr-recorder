using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using ScrRecorder.Models;

namespace ScrRecorder.Services;

internal static class AudioMuxer
{
    // The PCM file starts at the same epoch as video frame zero. Keep the exact
    // video bitstream; only audio is encoded. Pad the final partial audio packet.
    internal static async Task<string> MergeAsync(string videoPath, string pcmPath, string destination, CancellationToken token, VideoCodec codec = VideoCodec.H264)
    {
        string directory = Path.GetDirectoryName(Path.GetFullPath(destination))!;
        string stage = Path.Combine(directory, $".scr-{Guid.NewGuid():N}.saving");
        try
        {
            await EncodeAsync(videoPath, pcmPath, stage, token, codec).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return RecordingOutput.Publish(stage, destination);
        }
        finally
        {
            RecordingOutput.DeleteTemporary(stage);
        }
    }

    private static async Task EncodeAsync(string videoPath, string pcmPath, string destination, CancellationToken token, VideoCodec codec)
    {
        token.ThrowIfCancellationRequested();
        using var process = new Process { StartInfo = FFmpegProcess.StartInfo(FFmpegLocator.Resolve()) };
        var info = process.StartInfo;
        info.Add("-hide_banner", "-loglevel", "error", "-nostdin", "-n", "-i", videoPath,
            "-f", "s16le", "-ar", "48000", "-ac", "2", "-i", pcmPath, "-map", "0:v:0", "-map", "1:a:0",
            "-c:v", "copy", "-af", "apad", "-c:a", "aac", "-b:a", "192k", "-shortest");
        if (codec == VideoCodec.H265) info.Add("-tag:v", "hvc1");
        if (codec == VideoCodec.AV1) info.Add("-tag:v", "av01");
        info.Add("-movflags", "+faststart", "-f", "mp4", destination);
        if (!process.Start()) throw new IOException("MP4 저장 프로세스를 시작하지 못했습니다.");
        var log = new BoundedLog();
        Task errors = FFmpegProcess.DrainAsync(process.StandardError, log.Append);
        Task output = FFmpegProcess.DrainAsync(process.StandardOutput);
        try { await process.WaitForExitAsync(token).ConfigureAwait(false); }
        finally
        {
            if (!process.HasExited)
            {
                FFmpegProcess.Kill(process);
                await process.WaitForExitAsync().ConfigureAwait(false);
            }
            await Task.WhenAll(errors, output).ConfigureAwait(false);
        }
        if (process.ExitCode != 0 || !File.Exists(destination) || new FileInfo(destination).Length == 0)
            throw new IOException($"MP4에 시스템 소리를 저장하지 못했습니다: {log}\n원본 트랙 위치: {Path.GetDirectoryName(videoPath)}");
    }
}
