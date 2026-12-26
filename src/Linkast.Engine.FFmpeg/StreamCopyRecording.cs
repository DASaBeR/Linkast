// SPDX-License-Identifier: GPL-3.0-or-later
using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Pipes;
using Linkast.Core;

namespace Linkast.Engine.FFmpeg;

/// <summary>A recording that runs next to the stream, with its own FFmpeg: it can fail or stop without the stream noticing.</summary>
public interface IExtraRecording : IAsyncDisposable
{
    string Name { get; }

    string Path { get; }

    /// <summary>Size, bitrate and encoder, for the log.</summary>
    string Summary { get; }

    Task<int> Exited { get; }

    /// <summary>Completes, with the reason, when its data could no longer be delivered.</summary>
    Task<string> Detached { get; }

    /// <summary>Pictures written so far, or null when it doesn't count them.</summary>
    long? FramesWritten { get; }

    IReadOnlyList<string> RecentLines { get; }

    /// <summary>Ends the file properly: what is waiting is written first.</summary>
    Task StopAsync(TimeSpan grace);
}

/// <summary>
/// Records what the stream's encoder already made, without encoding again: the FLV on its way to the server is
/// copied into a file. Because the copy is separate from the stream, it can start and stop at any time while
/// live. A file starts at the next key frame (at most one keyframe interval later).
/// </summary>
public sealed class StreamCopyRecording : IExtraRecording
{
    /// <summary>About 30 s of a high-bitrate stream: a disk that falls further behind than this has failed.</summary>
    private const long QueueBytes = 64L << 20;

    private readonly QueuedPipeStream _pipe;
    private readonly FfmpegProcess _process;
    private readonly ConcurrentQueue<string> _recentLines;
    private readonly TaskCompletionSource<string> _detached = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _stopped;
    private bool _started;

    private StreamCopyRecording(string name, string path, QueuedPipeStream pipe, FfmpegProcess process, ConcurrentQueue<string> recentLines)
    {
        Name = name;
        Path = path;
        _pipe = pipe;
        _process = process;
        _recentLines = recentLines;
    }

    public string Name { get; }

    public string Path { get; }

    public string Summary => Name + " copied from the stream";

    public Task<int> Exited => _process.Exited;

    public Task<string> Detached => _detached.Task;

    public long? FramesWritten => null;

    public IReadOnlyList<string> RecentLines => [.. _recentLines];

    public static StreamCopyRecording Start(string ffmpegPath, string name, string path, int fps, Action<string>? onLine = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(ffmpegPath);
        var pipeName = $"linkast-copy-{Guid.NewGuid():N}";
        var args = Arguments(@"\\.\pipe\" + pipeName, path, fps);
        var pipe = new QueuedPipeStream(
            new NamedPipeServerStream(pipeName, PipeDirection.Out, 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, 0, 1 << 20),
            QueueBytes);
        try
        {
            var recent = new ConcurrentQueue<string>();
            var process = FfmpegProcess.Start(ffmpegPath, args, _ => { }, line =>
            {
                recent.Enqueue(line);
                while (recent.Count > 60 && recent.TryDequeue(out _)) { }
                onLine?.Invoke($"[{name}] {line}");
            });
            return new StreamCopyRecording(name, path, pipe, process, recent);
        }
        catch
        {
            pipe.Dispose();
            throw;
        }
    }

    /// <summary>
    /// FLV times are whole milliseconds, so a 60 fps picture arrives 16 or 17 ms apart, which editors take for a
    /// variable frame rate. The times are put back on the exact frame grid.
    /// </summary>
    internal static IReadOnlyList<string> Arguments(string pipePath, string path, int fps)
    {
        FfmpegArgumentBuilder.ValidateRecordingPath(path);
        var rate = fps.ToString(CultureInfo.InvariantCulture);
        return
        [
            "-hide_banner", "-nostats", "-loglevel", "level+warning",
            "-analyzeduration", "500000", "-probesize", "1000000",
            "-f", "flv", "-i", pipePath,
            "-map", "0", "-c", "copy",
            "-bsf:v", $"setts=pts=round(PTS):dts=round(DTS):duration=1:time_base=1/{rate}:prescale=1",
            .. FfmpegArgumentBuilder.RecordingFileArgs(path),
        ];
    }

    /// <summary>Takes one whole FLV tag. Before the first key frame nothing is written; there <paramref name="headers"/> go first.</summary>
    internal void OnTag(byte[] tag, bool isKeyFrame, IReadOnlyList<byte[]> headers)
    {
        if (Volatile.Read(ref _stopped) == 1 || _detached.Task.IsCompleted)
        {
            return;
        }

        try
        {
            if (!_started)
            {
                if (!isKeyFrame)
                {
                    return;
                }

                foreach (var header in headers)
                {
                    _pipe.Write(header);
                }

                _started = true;
            }

            _pipe.Write(tag);
        }
        catch (IOException ex)
        {
            _detached.TrySetResult(ex.Message);
        }
    }

    public async Task StopAsync(TimeSpan grace)
    {
        if (Interlocked.Exchange(ref _stopped, 1) == 0)
        {
            await _pipe.CompleteAsync(grace).ConfigureAwait(false);
        }

        // The end of its input finishes the file; 'q' or a kill only when that does not happen.
        await ((Task)_process.Exited).WaitAsync(grace).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        await _process.StopAsync(grace).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        Interlocked.Exchange(ref _stopped, 1);
        await _pipe.DisposeAsync().ConfigureAwait(false);
        await _process.DisposeAsync().ConfigureAwait(false);
    }
}
