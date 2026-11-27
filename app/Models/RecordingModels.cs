using System;
using System.IO;

namespace ScrRecorder.Models;

public enum CaptureMode { Screen, Region, Game }
public enum VideoCodec { H264, H265, AV1 }
public enum RecorderState { Idle, Starting, Recording, Stopping, Faulted }

public readonly record struct CaptureRegion(int X, int Y, int Width, int Height)
{
    public bool IsValid => Width >= 2 && Height >= 2;
    public CaptureRegion EvenSize() => this with { Width = Width & ~1, Height = Height & ~1 };
    public override string ToString() => $"{Width} × {Height} · ({X}, {Y})";
}

public sealed record DisplayInfo(string DeviceName, string Label, int X, int Y, int Width, int Height, int AdapterIndex, int OutputIndex)
{
    public CaptureRegion Bounds => new(X, Y, Width, Height);
    public override string ToString() => Label;
}

public sealed record RecordingSettings
{
    public CaptureMode Mode { get; init; } = CaptureMode.Screen;
    public CaptureRegion Region { get; init; }
    public DisplayInfo? Display { get; init; }
    public VideoCodec Codec { get; init; } = VideoCodec.H264;
    public string EncoderId { get; init; } = "auto";
    public int FrameRate { get; init; } = 60;
    public int BitrateMbps { get; init; } = 12;
    public bool CaptureSystemAudio { get; init; } = true;
    public bool IncludeCursor { get; init; } = true;
    public string OutputDirectory { get; init; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "SCR Recorder");
}

public sealed record EncoderInfo(string Id, string Name, VideoCodec Codec, bool Hardware)
{
    public override string ToString() => Name;
}

public sealed record RecordingProgress(TimeSpan Elapsed, long Bytes, double AudioPeak, string Status);
public sealed record RecordingResult(string FilePath, TimeSpan Duration, long Bytes, string Encoder);
