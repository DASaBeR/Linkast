// SPDX-License-Identifier: GPL-3.0-or-later
using System.IO;
using Linkast.Core;
using Linkast.Core.Camera;
using Linkast.Engine.FFmpeg;
using Linkast.Platform.Windows.Audio;
using Microsoft.Extensions.Logging;

namespace Linkast.Platform.Windows.Rendering;

/// <summary>
/// Recordings next to the stream. They can start and stop at any time while the stream runs, and one that
/// fails ends alone. "Same as stream" copies what the stream's encoder made; any other size, and the vertical
/// canvas, has an encoder of its own.
/// </summary>
public sealed partial class D3D11StreamEngine : ILiveRecordingControl
{
    private const string MainRecording = "recording";
    private const string VerticalRecording = "vertical";

    /// <summary>Finishing a file: writing what is queued and the index of a long recording. Normally well under a second.</summary>
    private static readonly TimeSpan FinishFileTimeout = TimeSpan.FromSeconds(15);

    // One start, stop or failure of a recording at a time.
    private readonly SemaphoreSlim _recordingGate = new(1, 1);

    // What should be recorded now: as the session asked, then as changed live. A reconnect starts these again.
    private RecordingSpec? _recordingSpec;
    private VerticalRecordingSpec? _verticalSpec;
    private volatile LiveOutputs? _outputs;

    /// <summary>The running connection's parts that a recording attaches to.</summary>
    private sealed record LiveOutputs(
        MediaOutputScheduler Scheduler,
        UnifiedAudioMixer Mixer,
        BufferedOutputLease? Lease,
        EncoderSettings Encoder,
        bool IsLandscape,
        CancellationToken Token)
    {
        private volatile IReadOnlyList<IExtraRecording> _recordings = [];

        /// <summary>Changed only under the recording gate.</summary>
        public IReadOnlyList<IExtraRecording> Recordings
        {
            get => _recordings;
            set => _recordings = value;
        }
    }

    private bool IsRunning => StreamStateMachine.IsActive(_state.Current) && _state.Current != StreamState.Stopping;

    public async Task<bool> StartRecordingAsync(RecordingSpec recording, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(recording);
        await _recordingGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!IsRunning || _mainIsPrimary || _recordingSpec is not null)
            {
                return false;
            }

            _recordingSpec = recording;
            return _outputs is not { } outputs || await StartMainLockedAsync(outputs, recording, _time.GetLocalNow().DateTime).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return false; // the stream was stopped meanwhile
        }
        finally
        {
            _recordingGate.Release();
        }
    }

    public async Task<bool> StartVerticalRecordingAsync(VerticalRecordingSpec recording, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(recording);
        await _recordingGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!IsRunning || _verticalSpec is not null)
            {
                return false;
            }

            _verticalSpec = recording;
            _verticalLayout = recording.Layout;
            return _outputs is not { } outputs || await StartVerticalLockedAsync(outputs, recording, _time.GetLocalNow().DateTime).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return false; // the stream was stopped meanwhile
        }
        finally
        {
            _recordingGate.Release();
        }
    }

    public Task StopRecordingAsync(CancellationToken cancellationToken = default) => StopLiveAsync(MainRecording, cancellationToken);

    public Task StopVerticalRecordingAsync(CancellationToken cancellationToken = default) => StopLiveAsync(VerticalRecording, cancellationToken);

    private async Task StopLiveAsync(string name, CancellationToken ct)
    {
        await _recordingGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            Forget(name);
            if (_outputs is { } outputs && outputs.Recordings.FirstOrDefault(r => r.Name == name) is { } recording)
            {
                await FinishLockedAsync(outputs, recording).ConfigureAwait(false);
                if (_logger is not null)
                {
                    LogRecordingStopped(_logger, name);
                }
            }
        }
        finally
        {
            _recordingGate.Release();
        }
    }

    private void Forget(string name)
    {
        if (name == MainRecording)
        {
            _recordingSpec = null;
        }
        else
        {
            _verticalSpec = null;
            _verticalLayout = null;
        }
    }

    /// <summary>
    /// Starts what should be recorded with this connection. Before the render loop runs, so every file begins
    /// with the stream's first picture.
    /// </summary>
    private async Task StartWantedRecordingsAsync(LiveOutputs outputs, DateTime now)
    {
        await _recordingGate.WaitAsync(outputs.Token).ConfigureAwait(false);
        try
        {
            _outputs = outputs;
            if (_recordingSpec is { } recording)
            {
                await StartMainLockedAsync(outputs, recording, now).ConfigureAwait(false);
            }

            if (_verticalSpec is { } vertical)
            {
                _verticalLayout ??= vertical.Layout;
                await StartVerticalLockedAsync(outputs, vertical, now).ConfigureAwait(false);
            }
        }
        finally
        {
            _recordingGate.Release();
        }
    }

    private Task<bool> StartMainLockedAsync(LiveOutputs outputs, RecordingSpec spec, DateTime now) =>
        StartLockedAsync(outputs, MainRecording, async () =>
        {
            Directory.CreateDirectory(spec.Folder);
            var path = RecordingFiles.NewPath(spec.Folder, now, format: spec.Format);
            // Without a stream there is nothing to copy: it is encoded at the stream's settings.
            if ((spec.Encoder ?? (outputs.Lease is null ? outputs.Encoder : null)) is { } encoder)
            {
                return await StartEncodedAsync(outputs, MainRecording, "main", path, encoder).ConfigureAwait(false);
            }

            var lease = outputs.Lease ?? throw new StreamFailureException(new StreamError(ErrorCategory.Configuration, "recording.source", "There is no stream to record."));
            var copy = StreamCopyRecording.Start(_ffmpeg.Path, MainRecording, path, outputs.Encoder.Fps, line => DiagnosticLine?.Invoke(this, _redactor.Redact(line)));
            lease.CopyTo(copy);
            return copy;
        });

    private Task<bool> StartVerticalLockedAsync(LiveOutputs outputs, VerticalRecordingSpec spec, DateTime now)
    {
        if (!outputs.IsLandscape)
        {
            if (_logger is not null)
            {
                LogVerticalSkipped(_logger);
            }

            DiagnosticLine?.Invoke(this, "Vertical recording skipped: the stream is already vertical.");
            Forget(VerticalRecording);
            return Task.FromResult(false);
        }

        return StartLockedAsync(outputs, VerticalRecording, () =>
        {
            Directory.CreateDirectory(spec.Folder);
            var path = RecordingFiles.NewPath(spec.Folder, now, "vertical", spec.Format);
            var compositor = _verticalCompositor ??= new D3D11SceneCompositor(_deviceManager, spec.Encoder.Width, spec.Encoder.Height);
            compositor.ResizeCanvas(spec.Encoder.Width, spec.Encoder.Height);

            // Read once per use: stopping the recording clears the live layout while a frame may be drawn.
            CanvasLayout Layout() => _verticalLayout ?? spec.Layout;
            outputs.Scheduler.AddCanvas(new SchedulerCanvas(
                "vertical", compositor, () => Layout().Placements, () => Layout().Crops, () => Layout().Stack, [], () => Layout().Fits));
            return StartEncodedAsync(outputs, VerticalRecording, "vertical", path, spec.Encoder);
        });
    }

    private async Task<bool> StartLockedAsync(LiveOutputs outputs, string name, Func<Task<IExtraRecording>> start)
    {
        StreamError error;
        try
        {
            var recording = await start().ConfigureAwait(false);
            outputs.Recordings = [.. outputs.Recordings, recording];
            _ = WatchAsync(outputs, recording);
            if (_logger is not null)
            {
                LogRecordingStarted(_logger, recording.Summary, Path.GetExtension(recording.Path));
            }

            return true;
        }
        catch (StreamFailureException ex)
        {
            error = ex.Error;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            error = new StreamError(ErrorCategory.Configuration, "recording.folder", "The recordings folder can't be created. Choose another folder.", _redactor.Redact(ex.Message));
        }

        Fail(name, error);
        return false;
    }

    private async Task<IExtraRecording> StartEncodedAsync(LiveOutputs outputs, string name, string canvas, string path, EncoderSettings encoder)
    {
        // Pictures are delivered at the stream's rate, whatever the settings say.
        var output = RecordingOutput.Start(
            _deviceManager, _ffmpeg.Path, _redactor, name, path, encoder with { Fps = outputs.Encoder.Fps },
            line => DiagnosticLine?.Invoke(this, line), _logger);
        try
        {
            if (await output.WaitUntilReadyAsync(_options.ConnectTimeout, outputs.Token).ConfigureAwait(false) is { } error)
            {
                throw new StreamFailureException(error);
            }

            // Together, so its picture and sound begin at the same moment.
            outputs.Scheduler.AddTarget(canvas, output.Target);
            outputs.Mixer.AddSink(name, output.AudioPipe);
            return output;
        }
        catch
        {
            await output.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private void Fail(string name, StreamError error)
    {
        Forget(name);
        if (_logger is not null)
        {
            LogSecondaryRecordingFailed(_logger, name, error.Code, error.UserMessage);
        }

        RecordingFailed?.Invoke(this, new RecordingFailedEventArgs(name, error));
    }

    /// <summary>Notices a recording that ends by itself (disk full, encoder error), saves what there is and says so.</summary>
    private async Task WatchAsync(LiveOutputs outputs, IExtraRecording recording)
    {
        await Task.WhenAny(recording.Exited, recording.Detached).ConfigureAwait(false);
        await _recordingGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!outputs.Recordings.Contains(recording))
            {
                return; // it was stopped
            }

            var exited = recording.Exited.IsCompleted;
            var reason = recording.Detached.IsCompleted ? recording.Detached.Result : null;
            if (!exited)
            {
                // A broken pipe is usually the first sign of an FFmpeg that is just ending: it knows why.
                await ((Task)recording.Exited).WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                exited = recording.Exited.IsCompleted;
            }

            var error = exited
                ? RecordingOutput.ExitError(recording)
                : new StreamError(ErrorCategory.Process, "recording.pipe", "The recording stopped unexpectedly.", reason);
            await FinishLockedAsync(outputs, recording).ConfigureAwait(false);
            Fail(recording.Name, error);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException)
        {
            if (_logger is not null)
            {
                LogUnexpected(_logger, ex);
            }
        }
        finally
        {
            _recordingGate.Release();
        }
    }

    /// <summary>Takes a recording off the stream, completes its file and announces it.</summary>
    private async Task FinishLockedAsync(LiveOutputs outputs, IExtraRecording recording)
    {
        outputs.Recordings = [.. outputs.Recordings.Where(r => !ReferenceEquals(r, recording))];
        if (recording is RecordingOutput encoded)
        {
            encoded.Target.TryDetach();
            outputs.Mixer.RemoveSink(recording.Name);
            outputs.Scheduler.RemoveTarget(encoded.Target);
        }
        else
        {
            outputs.Lease?.CopyTo(null);
        }

        await recording.StopAsync(FinishFileTimeout).ConfigureAwait(false);
        await recording.DisposeAsync().ConfigureAwait(false);
        AnnounceSaved(recording.Path);
    }

    private void AnnounceSaved(string path)
    {
        if (new FileInfo(path) is { Exists: true, Length: > 0 })
        {
            RecordingSaved?.Invoke(this, path);
        }
    }

    /// <summary>
    /// Ends every file of a connection that is over. The render loop, the mixer and the encoder have ended,
    /// so all files stop at the same picture. What should be recorded is kept for a reconnect.
    /// </summary>
    private async Task EndRecordingsAsync(LiveOutputs outputs)
    {
        await _recordingGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (ReferenceEquals(_outputs, outputs))
            {
                _outputs = null;
            }

            if (outputs.Lease is { } lease && outputs.Recordings.Any(r => r is StreamCopyRecording))
            {
                await lease.InputCompleted.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }

            await Task.WhenAll(outputs.Recordings.Select(r => FinishLockedAsync(outputs, r))).ConfigureAwait(false);
        }
        finally
        {
            _recordingGate.Release();
        }
    }

    private static void OnOutputDetached(LiveOutputs outputs, string name, string reason)
    {
        if (outputs.Recordings.FirstOrDefault(r => r.Name == name) is RecordingOutput recording)
        {
            recording.Target.TryDetach();
            recording.NoteDetached(reason);
        }
    }

    [LoggerMessage(LogLevel.Information, "Recording started: {Summary}, {Extension} file.")]
    private static partial void LogRecordingStarted(ILogger logger, string summary, string extension);

    [LoggerMessage(LogLevel.Information, "Recording '{Name}' stopped; the stream goes on.")]
    private static partial void LogRecordingStopped(ILogger logger, string name);
}
