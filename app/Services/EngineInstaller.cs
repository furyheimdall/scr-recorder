using System;
using System.Buffers;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace ScrRecorder.Services;

internal readonly record struct EngineProgress(string Message, double? Fraction);

internal static class EngineInstaller
{
    private const long ArchiveLimit = 384L * 1024 * 1024;
    private const long ExecutableLimit = 256L * 1024 * 1024;
    private const int BufferSize = 128 * 1024;
    internal static readonly string Package = ReadPackage();
    private static readonly HttpClient Client = new();

    private static string EngineRoot
    {
        get
        {
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!Path.IsPathFullyQualified(local)) throw new IOException("사용자 앱 데이터 폴더를 찾을 수 없습니다.");
            return Path.Combine(local, "ScrRecorder", "engines");
        }
    }

    internal static string CacheDirectory => Path.Combine(EngineRoot, Package);

    internal static async Task EnsureAsync(IProgress<EngineProgress>? progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (FFmpegLocator.FindDirectory() is not null) return;
        await EnsureCachedAsync(EngineRoot, progress, token).ConfigureAwait(false);
    }

    // The diagnostic uses this same installation path with its own cache root and transport.
    internal static async Task EnsureCachedAsync(string engineRoot, IProgress<EngineProgress>? progress,
        CancellationToken token, HttpClient? transport = null)
    {
        token.ThrowIfCancellationRequested();
        string cache = Path.Combine(engineRoot, Package);
        if (FFmpegLocator.IsCacheReady(cache)) return;
        Directory.CreateDirectory(engineRoot);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMinutes(20)); // ResponseHeadersRead alone does not time out the body.
        try
        {
            using var installLock = await LockAsync(cache + ".lock", progress, deadline.Token).ConfigureAwait(false);
            if (FFmpegLocator.IsCacheReady(cache)) return;
            await InstallAsync(cache, transport ?? Client, progress, deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException("엔진 설치 시간이 초과되었습니다. 네트워크 상태를 확인한 뒤 다시 시도하세요.", ex);
        }
    }

    private static async Task<FileStream> LockAsync(string path, IProgress<EngineProgress>? progress, CancellationToken token)
    {
        bool waiting = false;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            // Keep the lock file: the exclusive open handle, not the file's existence, owns the lock.
            try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33)
            {
                if (!waiting) progress?.Report(new("다른 녹화기가 엔진을 설치하는 중입니다…", null));
                waiting = true;
                await Task.Delay(300, token).ConfigureAwait(false);
            }
        }
    }

    private static async Task InstallAsync(string cache, HttpClient transport, IProgress<EngineProgress>? progress, CancellationToken token)
    {
        // All scratch data is on the destination volume and protected by the package lock.
        string work = cache + ".installing";
        if (Directory.Exists(work)) Directory.Delete(work, recursive: true); // Interrupted installation.
        string stage = Path.Combine(work, "payload");
        Directory.CreateDirectory(stage);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            using (var file = new FileStream(Path.Combine(work, "download.zip"), FileMode.CreateNew, FileAccess.ReadWrite,
                FileShare.None, 65536, FileOptions.Asynchronous | FileOptions.DeleteOnClose))
            {
                await DownloadVerifiedAsync(transport, file, buffer, progress, token).ConfigureAwait(false);
                file.Position = 0;
                progress?.Report(new("검증된 녹화 엔진의 압축을 푸는 중…", null));
                using var archive = new ZipArchive(file, ZipArchiveMode.Read, leaveOpen: true);
                await ExtractAsync(archive, stage, buffer, token).ConfigureAwait(false);
            }
            token.ThrowIfCancellationRequested();
            // A previous, incomplete managed cache can only be replaced by a complete staged pair.
            string incomplete = Path.Combine(work, "incomplete");
            if (Directory.Exists(cache)) Directory.Move(cache, incomplete);
            else if (File.Exists(cache)) File.Move(cache, incomplete);
            Directory.Move(stage, cache);
            progress?.Report(new("녹화 엔진이 준비되었습니다.", 1));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            // A scanner can hold a file briefly. If necessary the next installer cleans it under the lock.
            try { Directory.Delete(work, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static async Task DownloadVerifiedAsync(HttpClient client, Stream destination, byte[] buffer,
        IProgress<EngineProgress>? progress, CancellationToken token)
    {
        var uri = new Uri(Metadata("FfmpegUrl"), UriKind.Absolute);
        if (uri.Scheme != Uri.UriSchemeHttps) throw new InvalidDataException("엔진 다운로드 주소가 HTTPS가 아닙니다.");
        byte[] expectedHash = Convert.FromHexString(Metadata("FfmpegSha256"));
        if (expectedHash.Length != SHA256.HashSizeInBytes) throw new InvalidDataException("엔진 SHA-256 설정이 잘못되었습니다.");
        progress?.Report(new("녹화 엔진 다운로드 중…", null));
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.UserAgent.ParseAdd("ScrRecorder");
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        long? length = response.Content.Headers.ContentLength;
        if (length > ArchiveLimit) throw new InvalidDataException("엔진 다운로드가 크기 제한을 초과합니다.");
        using Stream body = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long total = 0, lastReport = Stopwatch.GetTimestamp();
        int read;
        while ((read = await body.ReadAsync(buffer.AsMemory(0, BufferSize), token).ConfigureAwait(false)) != 0)
        {
            total += read;
            if (total > ArchiveLimit) throw new InvalidDataException("엔진 다운로드가 크기 제한을 초과합니다.");
            hash.AppendData(buffer, 0, read);
            await destination.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
            if (progress is not null && Stopwatch.GetElapsedTime(lastReport).TotalMilliseconds >= 200)
            {
                progress.Report(new($"녹화 엔진 다운로드 중 ({total / 1048576d:0.#} MiB)…",
                    length is > 0 ? Math.Min(1, (double)total / length.Value) : null));
                lastReport = Stopwatch.GetTimestamp();
            }
        }
        if (length.HasValue && total != length.Value) throw new InvalidDataException("엔진 다운로드가 완료되지 않았습니다.");
        if (!CryptographicOperations.FixedTimeEquals(expectedHash, hash.GetHashAndReset()))
            throw new InvalidDataException("다운로드한 엔진의 SHA-256이 일치하지 않아 설치하지 않았습니다.");
    }

    private static async Task ExtractAsync(ZipArchive archive, string stage, byte[] buffer, CancellationToken token)
    {
        string prefix = Package + "/";
        int extracted = 0;
        foreach (var entry in archive.Entries)
        {
            token.ThrowIfCancellationRequested();
            if (!entry.FullName.StartsWith(prefix, StringComparison.Ordinal)) continue;
            string? name = entry.FullName.AsSpan(prefix.Length) switch
            {
                "bin/ffmpeg.exe" => "ffmpeg.exe",
                "bin/ffprobe.exe" => "ffprobe.exe",
                "LICENSE.txt" => "LICENSE.txt",
                _ => null
            };
            if (name is null) continue;
            // Only literal local filenames can reach CreateNew (which also rejects duplicate entries).
            long size = entry.Length;
            if (size <= 0 || size > (name == "LICENSE.txt" ? 1024 * 1024 : ExecutableLimit))
                throw new InvalidDataException($"잘못된 엔진 파일 크기: {name}");
            using Stream source = entry.Open();
            using var dest = new FileStream(Path.Combine(stage, name), FileMode.CreateNew, FileAccess.Write,
                FileShare.None, 1, FileOptions.Asynchronous | FileOptions.SequentialScan);
            long written = 0;
            int read;
            while ((read = await source.ReadAsync(buffer.AsMemory(0, BufferSize), token).ConfigureAwait(false)) != 0)
            {
                written += read;
                if (written > size) throw new InvalidDataException($"엔진 파일의 크기가 일치하지 않습니다: {name}");
                await dest.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
            }
            if (written != size) throw new InvalidDataException($"엔진 파일의 크기가 일치하지 않습니다: {name}");
            extracted++;
        }
        if (extracted != 3) throw new InvalidDataException("엔진 압축 파일에 필수 파일이 없습니다.");
    }

    private static string ReadPackage()
    {
        string name = Metadata("FfmpegPackage");
        if (!name.StartsWith("ffmpeg-", StringComparison.Ordinal) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new InvalidDataException("엔진 패키지 이름이 잘못되었습니다.");
        return name;
    }

    private static string Metadata(string key)
    {
        foreach (var item in typeof(EngineInstaller).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>())
            if (item.Key == key && !string.IsNullOrWhiteSpace(item.Value)) return item.Value;
        throw new InvalidDataException($"앱에 엔진 설정이 없습니다: {key}");
    }
}
