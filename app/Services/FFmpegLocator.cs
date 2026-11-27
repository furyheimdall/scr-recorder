using System;
using System.IO;

namespace ScrRecorder.Services;

public static class FFmpegLocator
{
    public static string Resolve(string tool = "ffmpeg")
    {
        if (tool is not ("ffmpeg" or "ffprobe"))
            throw new ArgumentException("Only ffmpeg and ffprobe are supported.", nameof(tool));

        string directory = FindDirectory() ?? throw new FileNotFoundException(
            "녹화 엔진이 준비되지 않았습니다. 엔진 설치를 다시 시도하거나 SCR_FFMPEG_DIR에 FFmpeg bin 폴더를 지정하세요.");
        return Path.Combine(directory, tool + ".exe");
    }

    internal static string? FindDirectory()
    {
        string? configured = Environment.GetEnvironmentVariable("SCR_FFMPEG_DIR");
        if (configured is not null)
        {
            string directory = ExpandDirectory(configured);
            if (Path.IsPathFullyQualified(directory) && HasPair(directory)) return directory;
            throw new FileNotFoundException(
                "SCR_FFMPEG_DIR에는 ffmpeg.exe와 ffprobe.exe가 모두 들어 있는 폴더의 절대 경로를 지정하세요.", directory);
        }

        string bundled = Path.Combine(AppContext.BaseDirectory, "ffmpeg");
        if (HasPair(bundled)) return bundled;
        string cache = EngineInstaller.CacheDirectory;
        if (IsCacheReady(cache)) return cache;

        foreach (string entry in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator))
        {
            try
            {
                string directory = ExpandDirectory(entry);
                if (Path.IsPathFullyQualified(directory) && HasPair(directory)) return directory;
            }
            catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
            {
                // An unrelated invalid PATH entry must not hide a later valid FFmpeg installation.
            }
        }
        return null;
    }

    private static string ExpandDirectory(string value) =>
        Environment.ExpandEnvironmentVariables(value.Trim().Trim('"'));

    internal static bool IsCacheReady(string directory) => HasPair(directory) && HasFile(directory, "LICENSE.txt");

    private static bool HasPair(string directory) => HasFile(directory, "ffmpeg.exe") && HasFile(directory, "ffprobe.exe");

    private static bool HasFile(string directory, string name) =>
        new FileInfo(Path.Combine(directory, name)) is { Exists: true, Length: > 0 };
}
