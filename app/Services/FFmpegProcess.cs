using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace ScrRecorder.Services;

internal static class FFmpegProcess
{
    internal static ProcessStartInfo StartInfo(string executable)
    {
        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        return info;
    }

    internal static void Add(this ProcessStartInfo info, params string[] arguments)
    {
        foreach (string argument in arguments) info.ArgumentList.Add(argument);
    }

    internal static async Task DrainAsync(StreamReader reader, Action<string>? receive = null)
    {
        while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
            receive?.Invoke(line);
    }

    internal static void Kill(Process process)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) { }
    }

    internal static async Task<(bool Success, string Error)> ProbeAsync(ProcessStartInfo info, CancellationToken cancellationToken, TimeSpan timeout)
    {
        using var process = new Process { StartInfo = info };
        var log = new BoundedLog();
        if (!process.Start()) throw new InvalidOperationException("FFmpeg 프로세스를 시작하지 못했습니다.");
        Task stderr = DrainAsync(process.StandardError, log.Append);
        Task stdout = DrainAsync(process.StandardOutput);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        try
        {
            await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
            await Task.WhenAll(stderr, stdout).ConfigureAwait(false);
            return (process.ExitCode == 0, log.ToString());
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            Kill(process);
            await process.WaitForExitAsync().ConfigureAwait(false);
            await Task.WhenAll(stderr, stdout).ConfigureAwait(false);
            return (false, "FFmpeg encoder initialization timed out. " + log);
        }
        finally
        {
            if (!process.HasExited)
            {
                Kill(process);
                await process.WaitForExitAsync().ConfigureAwait(false);
                await Task.WhenAll(stderr, stdout).ConfigureAwait(false);
            }
        }
    }
}

internal sealed class BoundedLog
{
    private readonly Queue<string> lines = new();
    private readonly object sync = new();
    private int characters;

    internal void Append(string line)
    {
        if (line.Length > 2048) line = line[^2048..];
        lock (sync)
        {
            lines.Enqueue(line);
            characters += line.Length;
            while (characters > 8192 && lines.Count > 1) characters -= lines.Dequeue().Length;
        }
    }

    public override string ToString()
    {
        lock (sync) return string.Join(Environment.NewLine, lines);
    }
}
