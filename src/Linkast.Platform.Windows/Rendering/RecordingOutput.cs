// SPDX-License-Identifier: GPL-3.0-or-later
using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using Linkast.Core;
using Linkast.Engine.FFmpeg;
using Microsoft.Extensions.Logging;

namespace Linkast.Platform.Windows.Rendering;

/// <summary>
/// A recording with its own encoder: one FFmpeg with its picture and sound pipes and its GPU output target.
/// Both pipes are queued, so it can start and stop next to a running stream without holding the stream up,
/// and a failure here stays here.
/// </summary>
public sealed class RecordingOutput : IExtraRecording
{
    /// <summary>
    /// About a second of pictures while the encoder starts or hiccups, but never more memory than this.
    /// Beyond it the newest picture is repeated.
    /// </summary>
    private const long MaxQueuedVideoBytes = 192L << 20;

    /// <summary>A minute of sound: an encoder that reads nothing for this long is stuck, and the recording ends.</summary>
    private const long QueuedAudioBytes = 192_000L * 60;

    private readonly ConcurrentQueue<string> _recentLines;
    private readonly QueuedPipeStream _videoPipe;
    private readonly FfmpegProcess _process;
    private readonly TaskCompletionSource<string> _detached = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private RecordingOutput(
        string name,
        string path,
        EncoderSettings encoder,
        QueuedPipeStream videoPipe,
        QueuedPipeStream audioPipe,
        D3D11OutputTarget target,
        FfmpegProcess process,
        ConcurrentQueue<string> recentLines)
    {
        Name = name;
        Path = path;
        Encoder = encoder;
        _videoPipe = videoPipe;
        AudioPipe = audioPipe;
        Target = target;
        _process = process;
        _recentLines = recentLines;
    }

    public string Name { get; }

    public string Path { get; }

    public EncoderSettings Encoder { get; }

    /// <summary>Takes the mixed sound (s16le, 48 kHz stereo).</summary>
    public QueuedPipeStream AudioPipe { get; }

    public D3D11OutputTarget Target { get; }

    public Task<int> Exited => _process.Exited;

    public Task<string> Detached => _detached.Task;

    public long? FramesWritten => Target.FramesWritten;

    /// <summary>Pictures repeated because the encoder was behind.</summary>
    public long FramesRepeated => _videoPipe.Repeated;

    public string Summary => string.Create(CultureInfo.InvariantCulture,
        $"{Name} {Encoder.Width}x{Encoder.Height} {Encoder.VideoKbps} kbps ({Encoder.EncoderId})");

    public IReadOnlyList<string> RecentLines => [.. _recentLines];

    /// <summary>Its picture or sound could no longer be delivered.</summary>
    public void NoteDetached(string reason) => _detached.TrySetResult(reason);

    public static RecordingOutput Start(
        D3D11DeviceManager devices,
        string ffmpegPath,
        Redactor redactor,
        string name,
        string path,
        EncoderSettings encoder,
        Action<string>? onDiagnosticLine = null,
        ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(devices);
        ArgumentException.ThrowIfNullOrEmpty(ffmpegPath);
        ArgumentNullException.ThrowIfNull(redactor);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(encoder);

        var videoPipeName = $"linkast-video-{Guid.NewGuid():N}";
        var audioPipeName = $"linkast-audio-{Guid.NewGuid():N}";

        // Checked before anything is opened.
        var args = FfmpegArgumentBuilder.BuildSinglePipe(new SinglePipeFfmpegJob(
            VideoPipePath: @"\\.\pipe\" + videoPipeName,
            Width: encoder.Width,
            Height: encoder.Height,
            Fps: encoder.Fps,
            AudioPipePath: @"\\.\pipe\" + audioPipeName,
            Encoder: encoder,
            PublishUrl: null,
            TcUrl: null,
            RecordingPath: path));
        var frameSize = encoder.Width * encoder.Height * 3 / 2;
        QueuedPipeStream? videoPipe = null;
        QueuedPipeStream? audioPipe = null;
        D3D11OutputTarget? target = null;
        try
        {
            videoPipe = new QueuedPipeStream(
                NewPipe(videoPipeName, frameSize * 2),
                Math.Max(4L * frameSize, Math.Min((long)encoder.Fps * frameSize, MaxQueuedVideoBytes)),
                repeatWhenFull: true);
            audioPipe = new QueuedPipeStream(NewPipe(audioPipeName, 192000), QueuedAudioBytes);
            target = new D3D11OutputTarget(devices, name, encoder.Width, encoder.Height, videoPipe, isPrimary: false, logger);

            onDiagnosticLine?.Invoke(redactor.Redact($"ffmpeg [{name}]: " + string.Join(' ', args)));
            var recentLines = new ConcurrentQueue<string>();
            var process = FfmpegProcess.Start(
                ffmpegPath,
                args,
                _ => { },
                line =>
                {
                    var redacted = redactor.Redact(line);
                    recentLines.Enqueue(redacted);
                    while (recentLines.Count > 60 && recentLines.TryDequeue(out _)) { }
                    onDiagnosticLine?.Invoke($"[{name}] {redacted}");
                });

            return new RecordingOutput(name, path, encoder, videoPipe, audioPipe, target, process, recentLines);
        }
        catch
        {
            target?.Dispose();
            videoPipe?.Dispose();
            audioPipe?.Dispose();
            throw;
        }
    }

    private static NamedPipeServerStream NewPipe(string name, int bufferSize) =>
        new(name, PipeDirection.Out, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, 0, bufferSize);

    /// <summary>
    /// Waits until its FFmpeg runs and reads, so that picture and sound can be attached at the same moment and
    /// little has to be queued. Returns why it didn't start, or null.
    /// </summary>
    public async Task<StreamError?> WaitUntilReadyAsync(TimeSpan timeout, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var wait = Task.Delay(timeout, limit.Token);
        var first = await Task.WhenAny(_videoPipe.Connected, Exited, wait).ConfigureAwait(false);
        await limit.CancelAsync().ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (first == _videoPipe.Connected)
        {
            return null;
        }

        return first == Exited
            ? ExitError(this)
            : new StreamError(ErrorCategory.Process, "pipe.connect_timeout", "The recording's FFmpeg did not start in time.", string.Join(Environment.NewLine, _recentLines));
    }

    public async Task StopAsync(TimeSpan grace)
    {
        Target.TryDetach();

        // Both at once: FFmpeg reads them in turns, so one can't empty while the other waits.
        await Task.WhenAll(_videoPipe.CompleteAsync(grace), AudioPipe.CompleteAsync(grace)).ConfigureAwait(false);
        await ((Task)Exited).WaitAsync(grace).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        await _process.StopAsync(grace).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        await _process.DisposeAsync().ConfigureAwait(false);
        Target.Dispose();
        await _videoPipe.DisposeAsync().ConfigureAwait(false);
        await AudioPipe.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>What an ended recording's FFmpeg said about it, in plain words.</summary>
    internal static StreamError ExitError(IExtraRecording output)
    {
        var exitCode = output.Exited.Result;
        var classified = ErrorClassifier.ClassifyExit(exitCode, output.RecentLines);
        return classified.Code != "process.exit"
            ? classified
            : new StreamError(
                ErrorCategory.Process,
                "recording.exit",
                string.Create(CultureInfo.InvariantCulture, $"The recording encoder exited unexpectedly (exit code {exitCode})."),
                classified.Detail);
    }
}
