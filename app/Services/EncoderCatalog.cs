using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ScrRecorder.Models;

namespace ScrRecorder.Services;

public static class EncoderCatalog
{
    private static readonly ConcurrentDictionary<VideoCodec, IReadOnlyList<EncoderInfo>> Cache = new();
    private static readonly ConcurrentDictionary<(string Encoder, int Adapter), bool> DirectCache = new();
    private static readonly SemaphoreSlim ProbeGate = new(1, 1);

    public static async Task<IReadOnlyList<EncoderInfo>> GetAvailableAsync(VideoCodec codec, CancellationToken cancellationToken = default)
    {
        if (!Enum.IsDefined(codec)) throw new ArgumentOutOfRangeException(nameof(codec));
        cancellationToken.ThrowIfCancellationRequested();
        if (Cache.TryGetValue(codec, out var cached)) return cached;
        await ProbeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Cache.TryGetValue(codec, out cached)) return cached;
            string executable = FFmpegLocator.Resolve();
            EncoderInfo[] candidates = Candidates(codec);
            // Encoding real frames tests driver/device initialization, not just compiled-in names.
            Task<bool>[] probes = candidates.Select(encoder => ProbeEncoderAsync(executable, encoder, cancellationToken)).ToArray();
            bool[] supported = await Task.WhenAll(probes).ConfigureAwait(false);
            var available = new List<EncoderInfo> { new("auto", "자동 · 하드웨어 우선", codec, false) };
            for (int i = 0; i < candidates.Length; i++)
                if (supported[i]) available.Add(candidates[i]);
            if (available.Count == 1)
                throw new InvalidOperationException($"{codec} 인코더를 초기화할 수 없습니다. FFmpeg 8.1 GPL 빌드와 그래픽 드라이버를 확인하세요.");
            cached = available.AsReadOnly();
            Cache.TryAdd(codec, cached);
            return cached;
        }
        finally { ProbeGate.Release(); }
    }

    private static EncoderInfo[] Candidates(VideoCodec codec)
    {
        string prefix = codec switch { VideoCodec.H264 => "h264", VideoCodec.H265 => "hevc", _ => "av1" };
        string software = codec switch { VideoCodec.H264 => "libx264", VideoCodec.H265 => "libx265", _ => "libsvtav1" };
        return
        [
            new(prefix + "_nvenc", "NVIDIA NVENC", codec, true),
            new(prefix + "_amf", "AMD AMF", codec, true),
            new(prefix + "_qsv", "Intel Quick Sync", codec, true),
            new(software, "CPU · " + software, codec, false)
        ];
    }

    private static async Task<bool> ProbeEncoderAsync(string executable, EncoderInfo encoder, CancellationToken cancellationToken)
    {
        ProcessStartInfo info = FFmpegProcess.StartInfo(executable);
        info.Add("-hide_banner", "-loglevel", "error", "-nostdin", "-f", "lavfi", "-i", "color=c=black:s=320x192:r=30", "-vf", "format=" + SoftwarePixelFormat(encoder), "-frames:v", "3", "-an");
        AddEncodingArguments(info, encoder, 30, 2, false);
        info.Add("-f", "null", "-");
        var result = await FFmpegProcess.ProbeAsync(info, cancellationToken, TimeSpan.FromSeconds(12)).ConfigureAwait(false);
        return result.Success;
    }

    internal static async Task<bool> SupportsDirectD3D11Async(EncoderInfo encoder, int adapter, CancellationToken cancellationToken)
    {
        if (!encoder.Id.EndsWith("_nvenc", StringComparison.Ordinal) && !encoder.Id.EndsWith("_amf", StringComparison.Ordinal)) return false;
        var key = (encoder.Id, adapter);
        if (DirectCache.TryGetValue(key, out bool cached)) return cached;
        ProcessStartInfo info = FFmpegProcess.StartInfo(FFmpegLocator.Resolve());
        info.Add("-hide_banner", "-loglevel", "error", "-nostdin", "-init_hw_device", $"d3d11va=desktop:{adapter}", "-filter_hw_device", "desktop",
            "-f", "lavfi", "-i", "color=c=black:s=320x192:r=30", "-vf", "format=bgra,hwupload", "-frames:v", "3", "-an");
        AddEncodingArguments(info, encoder, 30, 2, true);
        info.Add("-f", "null", "-");
        var result = await FFmpegProcess.ProbeAsync(info, cancellationToken, TimeSpan.FromSeconds(12)).ConfigureAwait(false);
        DirectCache.TryAdd(key, result.Success);
        return result.Success;
    }

    internal static string SoftwarePixelFormat(EncoderInfo encoder) => encoder.Id.EndsWith("_qsv", StringComparison.Ordinal) ? "nv12" : "yuv420p";

    internal static void AddEncodingArguments(ProcessStartInfo info, EncoderInfo encoder, int frameRate, int bitrateMbps, bool directD3D11)
    {
        info.Add("-c:v", encoder.Id, "-b:v", $"{bitrateMbps}M", "-g", (frameRate * 2).ToString(System.Globalization.CultureInfo.InvariantCulture));
        // SVT-AV1 uses VBR in random-access mode; its max-bitrate setting is CRF-only.
        if (encoder.Id != "libsvtav1") info.Add("-maxrate", $"{bitrateMbps}M", "-bufsize", $"{bitrateMbps * 2}M");
        if (!directD3D11) info.Add("-pix_fmt", SoftwarePixelFormat(encoder));
        // BGRA D3D11 surfaces are converted inside NVENC/AMF; main/high profiles constrain the bitstream to 8-bit 4:2:0.
        info.Add("-profile:v", encoder.Codec == VideoCodec.H264 ? "high" : "main");
        switch (encoder.Id)
        {
            case "libx264": info.Add("-preset", "veryfast", "-threads", "4"); break;
            case "libx265": info.Add("-preset", "ultrafast", "-x265-params", "pools=4:frame-threads=2"); break;
            case "libsvtav1": info.Add("-preset", "9", "-svtav1-params", "lp=4"); break;
            default:
                if (encoder.Id.EndsWith("_nvenc", StringComparison.Ordinal)) info.Add("-preset", "p4");
                break;
        }
    }
}
