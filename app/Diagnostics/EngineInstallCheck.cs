using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using ScrRecorder.Services;

namespace ScrRecorder.Diagnostics;

internal static class EngineInstallCheck
{
    internal static async Task<string> RunAsync(string outputDirectory)
    {
        string root = Path.Combine(Path.GetFullPath(outputDirectory), "engine-check-" + Guid.NewGuid().ToString("N"));
        string cache = Path.Combine(root, EngineInstaller.Package);
        Directory.CreateDirectory(cache);
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(21));
            var token = deadline.Token;
            // A single executable does not make an installed engine. Failed verification must leave it untouched.
            string incomplete = Path.Combine(cache, "ffmpeg.exe");
            await File.WriteAllTextAsync(incomplete, "incomplete", token).ConfigureAwait(false);
            using (var corrupt = new HttpClient(new DiagnosticTransport(returnInvalidArchive: true)))
            {
                try
                {
                    await EngineInstaller.EnsureCachedAsync(root, null, token, corrupt).ConfigureAwait(false);
                    throw new InvalidOperationException("Accepted an incomplete cache or an unverified archive.");
                }
                catch (InvalidDataException ex) when (ex.Message.Contains("SHA-256", StringComparison.Ordinal)) { }
            }
            if (FFmpegLocator.IsCacheReady(cache) || File.ReadAllText(incomplete) != "incomplete" || Directory.Exists(cache + ".installing"))
                throw new InvalidOperationException("Failed verification published or retained installation files.");

            using var offline = new HttpClient(new DiagnosticTransport(returnInvalidArchive: false));
            // One real HTTPS download; another instance entering during setup must reuse its result.
            var install = EngineInstaller.EnsureCachedAsync(root, null, token);
            var concurrent = EngineInstaller.EnsureCachedAsync(root, null, token, offline);
            await Task.WhenAll(install, concurrent).ConfigureAwait(false);
            await EngineInstaller.EnsureCachedAsync(root, null, token, offline).ConfigureAwait(false);
            if (!FFmpegLocator.IsCacheReady(cache) || Directory.EnumerateFileSystemEntries(cache).Count() != 3 || Directory.Exists(cache + ".installing"))
                throw new InvalidOperationException("The cache does not contain exactly the verified pair and license.");
            foreach (string name in new[] { "ffmpeg", "ffprobe" })
            {
                var info = FFmpegProcess.StartInfo(Path.Combine(cache, name + ".exe"));
                info.Add("-version");
                var result = await FFmpegProcess.ProbeAsync(info, token, TimeSpan.FromSeconds(15)).ConfigureAwait(false);
                if (!result.Success) throw new InvalidOperationException($"{name} -version failed: {result.Error}");
            }
            return $"Engine: {EngineInstaller.Package}. Real HTTPS download and SHA-256 verification, incomplete cache replacement, "
                + "hash mismatch rejection, concurrent/offline cache reuse, exact payload and both -version calls verified.";
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private sealed class DiagnosticTransport(bool returnInvalidArchive) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (!returnInvalidArchive) throw new InvalidOperationException("An offline cache hit attempted a network request.");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([0x00]) });
        }
    }
}
