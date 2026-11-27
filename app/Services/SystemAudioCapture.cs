using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace ScrRecorder.Services;

internal sealed class SystemAudioCapture : IAsyncDisposable
{
    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(3);
    private readonly string pcmPath;
    private readonly object lifecycle = new();
    private readonly TaskCompletionSource<long> stopRequested = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private PcmTimeline? meter;
    private Task? running;
    private bool disposed;

    internal SystemAudioCapture(string pcmPath) => this.pcmPath = pcmPath;
    internal double Peak => Volatile.Read(ref meter)?.Peak ?? 0;

    internal Task RunAsync(long clockStartTicks, CancellationToken token)
    {
        lock (lifecycle)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (running is not null) throw new InvalidOperationException("Audio capture was already started.");
            return running = RunBoundedAsync(clockStartTicks, token);
        }
    }

    internal void Complete() => stopRequested.TrySetResult(Stopwatch.GetTimestamp());

    private async Task RunBoundedAsync(long epoch, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var registration = token.Register(() => stopRequested.TrySetCanceled(token));
        // Construct WASAPI off the UI thread: RecordingStopped must not depend
        // on a window's SynchronizationContext being pumped during shutdown.
        Task worker = Task.Run(() => CaptureAsync(epoch, token));
        try
        {
            await Task.WhenAny(worker, stopRequested.Task).ConfigureAwait(false);
            await worker.WaitAsync(StopTimeout).ConfigureAwait(false);
        }
        catch (TimeoutException exception) when (!worker.IsCompleted)
        {
            // A wedged driver or disk may still have a callback inside Append.
            // Its worker retains ownership and releases resources when it exits;
            // never close the file or COM handles underneath that callback.
            _ = worker.ContinueWith(static task => { _ = task.Exception; }, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            throw new IOException("Windows 시스템 오디오 캡처가 제한 시간 안에 종료되지 않았습니다.", exception);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            throw new IOException("Windows 시스템 오디오 캡처 실패: " + exception.Message, exception);
        }
    }

    private async Task CaptureAsync(long epoch, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (stopRequested.Task.IsCanceled) await stopRequested.Task.ConfigureAwait(false);
        using var timeline = new PcmTimeline(pcmPath);
        using var enumerator = new MMDeviceEnumerator();
        using MMDevice device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        if (device.State != DeviceState.Active)
            throw new IOException("활성화된 기본 출력 장치가 없습니다.");
        string deviceId = device.ID;
        using var capture = new WasapiLoopbackCapture(device);
        // WASAPI's shared-mode conversion normalizes the native device format.
        capture.WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(PcmTimeline.SampleRate, PcmTimeline.Channels);

        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Exception? failure = null;
        bool stopping = false;

        void Fail(Exception exception)
        {
            Interlocked.CompareExchange(ref failure, exception, null);
            Complete();
        }

        void DataAvailable(object? sender, WaveInEventArgs args)
        {
            if (Volatile.Read(ref failure) is not null) return;
            try
            {
                long end = FramesAt(epoch, Stopwatch.GetTimestamp());
                timeline.Append(args.Buffer.AsSpan(0, args.BytesRecorded), end);
            }
            catch (Exception exception) { Fail(exception); }
        }

        void RecordingStopped(object? sender, StoppedEventArgs args)
        {
            if (args.Exception is not null) Fail(args.Exception);
            else if (!Volatile.Read(ref stopping)) Fail(new IOException("WASAPI loopback capture unexpectedly stopped."));
            stopped.TrySetResult();
        }

        capture.DataAvailable += DataAvailable;
        capture.RecordingStopped += RecordingStopped;
        Volatile.Write(ref meter, timeline);
        try
        {
            token.ThrowIfCancellationRequested();
            capture.StartRecording();
            long endTicks;
            try
            {
                while (!stopRequested.Task.IsCompleted)
                {
                    await Task.WhenAny(stopRequested.Task, Task.Delay(500)).ConfigureAwait(false);
                    if (!stopRequested.Task.IsCompleted) CheckDevice(enumerator, device, deviceId);
                }
                endTicks = await stopRequested.Task.ConfigureAwait(false);
                // Let WASAPI deliver the packet spanning the stop instant. Finish
                // truncates it at that instant, not at this later delivery time.
                if (Volatile.Read(ref failure) is null) await Task.Delay(120, token).ConfigureAwait(false);
            }
            finally
            {
                // Also arm the shutdown timeout on a device-check failure.
                Complete();
                Volatile.Write(ref stopping, true);
                capture.StopRecording();
                await stopped.Task.ConfigureAwait(false);
                if (Volatile.Read(ref failure) is Exception error)
                    throw new IOException(error.Message, error);
            }
            token.ThrowIfCancellationRequested();
            CheckDevice(enumerator, device, deviceId);
            timeline.Finish(FramesAt(epoch, endTicks));
        }
        finally
        {
            Complete();
            Volatile.Write(ref meter, null);
            capture.DataAvailable -= DataAvailable;
            capture.RecordingStopped -= RecordingStopped;
        }
    }

    private static long FramesAt(long epoch, long timestamp) =>
        Math.Max(0L, (long)(Stopwatch.GetElapsedTime(epoch, timestamp).TotalSeconds * PcmTimeline.SampleRate));

    private static void CheckDevice(MMDeviceEnumerator enumerator, MMDevice device, string deviceId)
    {
        if (device.State != DeviceState.Active)
            throw new IOException("녹화 중 출력 장치가 연결 해제되었습니다. 출력 장치를 확인하고 다시 녹화하세요.");
        using MMDevice current = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        if (!string.Equals(current.ID, deviceId, StringComparison.Ordinal))
            throw new IOException("Windows 기본 출력 장치가 변경되었습니다. 새 출력 장치로 녹화를 다시 시작하세요.");
    }

    public async ValueTask DisposeAsync()
    {
        Task? task;
        lock (lifecycle)
        {
            disposed = true;
            stopRequested.TrySetCanceled();
            task = running;
        }
        if (task is not null)
        {
            try { await task.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
        }
    }
}
