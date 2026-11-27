using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace ScrRecorder.Services;

// Single writer: WASAPI's packet callback, then Finish after RecordingStopped.
internal sealed class PcmTimeline : IDisposable
{
    internal const int SampleRate = 48_000;
    internal const int Channels = 2;
    private const int FrameBytes = Channels * sizeof(short);
    private const int JitterFrames = SampleRate / 50;
    private readonly FileStream file;
    private readonly short[] converted = new short[4096 * Channels];
    private long nextFrame;
    private long peakTicks;
    private int peakMagnitude;

    internal PcmTimeline(string path)
    {
        file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read | FileShare.Delete,
            64 * 1024, FileOptions.SequentialScan);
    }

    internal double Peak
    {
        get
        {
            int magnitude = Volatile.Read(ref peakMagnitude);
            if (magnitude == 0) return 0;
            // A silent endpoint may deliver no callback at all. Release the meter
            // over 250 ms without waking the writer or extending the file.
            double age = Stopwatch.GetElapsedTime(Volatile.Read(ref peakTicks)).TotalSeconds;
            return magnitude / 32768.0 * Math.Max(0, 1 - 4 * age);
        }
    }

    internal void Append(ReadOnlySpan<byte> interleavedStereoFloat32, long packetEndFrame)
    {
        const int inputFrameBytes = Channels * sizeof(float);
        if (interleavedStereoFloat32.Length % inputFrameBytes != 0)
            throw new InvalidDataException("WASAPI returned a partial stereo frame.");
        int frames = interleavedStereoFloat32.Length / inputFrameBytes;
        if (frames == 0 || packetEndFrame <= 0) return;

        long start = packetEndFrame - frames;
        if (nextFrame != 0 && Math.Abs(start - nextFrame) <= JitterFrames)
            start = nextFrame;
        if (start < nextFrame)
        {
            long overlap = nextFrame - start;
            if (overlap >= frames) return;
            interleavedStereoFloat32 = interleavedStereoFloat32[((int)overlap * inputFrameBytes)..];
            start = nextFrame;
        }
        else if (start > nextFrame)
        {
            // Writing beyond EOF leaves silence between the two packets. There is
            // no ring to overrun, and no work proportional to the duration of a gap.
            file.Position = checked(start * FrameBytes);
        }

        // This Windows x64 app and WASAPI both use little-endian PCM.
        ReadOnlySpan<float> source = MemoryMarshal.Cast<byte, float>(interleavedStereoFloat32);
        int maximum = 0;
        while (!source.IsEmpty)
        {
            Span<short> chunk = converted.AsSpan(0, Math.Min(source.Length, converted.Length));
            for (int i = 0; i < chunk.Length; i++)
            {
                float value = source[i];
                int sample = float.IsFinite(value) ? (int)(Math.Clamp(value, -1f, 1f) * 32768f) : 0;
                sample = Math.Min(short.MaxValue, sample);
                chunk[i] = (short)sample;
                maximum = Math.Max(maximum, Math.Abs(sample));
            }
            file.Write(MemoryMarshal.AsBytes(chunk));
            source = source[chunk.Length..];
        }
        nextFrame = start + interleavedStereoFloat32.Length / inputFrameBytes;
        Volatile.Write(ref peakTicks, Stopwatch.GetTimestamp());
        Volatile.Write(ref peakMagnitude, maximum);
    }

    internal void Finish(long endFrame)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(endFrame);
        // Extend for trailing silence (including an entirely quiet session), or
        // trim a final WASAPI batch that straddles the requested stop time.
        file.SetLength(checked(endFrame * FrameBytes));
        file.Flush();
        Volatile.Write(ref peakMagnitude, 0);
    }

    public void Dispose() => file.Dispose();
}
