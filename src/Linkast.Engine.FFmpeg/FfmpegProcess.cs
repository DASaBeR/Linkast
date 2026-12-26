// SPDX-License-Identifier: GPL-3.0-or-later
using System.Diagnostics;
using Linkast.Core;

namespace Linkast.Engine.FFmpeg;

/// <summary>
/// Supervises one ffmpeg.exe process: launch without a shell, line-based stdout/stderr callbacks,
/// graceful stop via 'q', forced kill after a grace period, and job-object lifetime binding.
/// </summary>
public sealed class FfmpegProcess : IAsyncDisposable
{
    private static readonly Lazy<JobObject?> SharedJob = new(JobObject.TryCreate);

    private readonly Process _process;
    private readonly TaskCompletionSource<int> _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Task _stdoutPump;
    private readonly Task _stderrPump;

    private FfmpegProcess(Process process, Action<string> onStdout, Action<string> onStderr)
    {
        _process = process;
        _stdoutPump = OwnThread.Run("FFmpeg output", () => Pump(process.StandardOutput, onStdout));
        _stderrPump = OwnThread.Run("FFmpeg messages", () => Pump(process.StandardError, onStderr));
        _ = WaitForExitAsync();
    }

    public int ProcessId => _process.Id;

    public bool HasExited
    {
        get
        {
            try { return _process.HasExited; }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { return true; }
        }
    }

    public int? ExitCode
    {
        get
        {
            try { return _process.HasExited ? _process.ExitCode : null; }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { return null; }
        }
    }

    /// <summary>Completes with the exit code once the process and its output pumps have finished.</summary>
    public Task<int> Exited => _exited.Task;

    public static FfmpegProcess Start(string ffmpegPath, IReadOnlyList<string> arguments, Action<string> onStdout, Action<string> onStderr)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        ArgumentNullException.ThrowIfNull(onStdout);
        ArgumentNullException.ThrowIfNull(onStderr);

        var psi = new ProcessStartInfo(ffmpegPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
            StandardErrorEncoding = System.Text.Encoding.UTF8,
            WorkingDirectory = Path.GetDirectoryName(ffmpegPath) ?? Environment.CurrentDirectory,
        };
        foreach (var a in arguments)
        {
            psi.ArgumentList.Add(a);
        }

        Process process;
        try
        {
            process = Process.Start(psi) ?? throw new InvalidOperationException("Process.Start returned null.");
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            throw new StreamFailureException(
                new StreamError(ErrorCategory.Process, "process.start", "FFmpeg could not be started.", ex.Message), ex);
        }

        BindToThisProcess(process);

        try
        {
            // Normal, like OBS: above normal took CPU time from the game itself, and a game that drops
            // frames streams worse than an encoder that is briefly late (testers saw FPS fall when going
            // live). The per-minute stats show both the encoder speed and the game's real frame rate.
            process.PriorityClass = ProcessPriorityClass.Normal;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // Process may already have exited; the exit path reports why.
        }

        return new FfmpegProcess(process, onStdout, onStderr);
    }

    /// <summary>Makes <paramref name="process"/> end when Linkast does, however that happens.</summary>
    internal static void BindToThisProcess(Process process)
    {
        try
        {
            SharedJob.Value?.Assign(process);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            // Already in a non-nestable job (rare on Windows 8+), or already ended. Lifetime binding is best effort.
        }
    }

    /// <summary>Asks FFmpeg to finish (writes the FLV trailer), then kills it after <paramref name="grace"/>.</summary>
    public async Task StopAsync(TimeSpan grace)
    {
        if (_exited.Task.IsCompleted)
        {
            return;
        }

        try
        {
            await _process.StandardInput.WriteAsync('q').ConfigureAwait(false);
            await _process.StandardInput.FlushAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // stdin already closed: the process is exiting.
        }

        // Waits up to the grace period without leaving a timer running (CA2027), and never throws here.
        await ((Task)_exited.Task).WaitAsync(grace).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        if (!_exited.Task.IsCompleted)
        {
            Kill();
        }

        await _exited.Task.ConfigureAwait(false);
    }

    public void Kill()
    {
        try
        {
            if (!_process.HasExited)
            {
                _process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // Raced with a normal exit.
        }
    }

    public async ValueTask DisposeAsync()
    {
        Kill();
        try
        {
            await _exited.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // Job object will clean up when Linkast exits.
        }

        _process.Dispose();
    }

    private async Task WaitForExitAsync()
    {
        try
        {
            await _process.WaitForExitAsync().ConfigureAwait(false);
            await Task.WhenAll(_stdoutPump, _stderrPump).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // Pumps hung on a grandchild holding the pipe; exit code is still valid.
        }

        _exited.TrySetResult(_process.ExitCode);
    }

    private static bool Pump(StreamReader reader, Action<string> sink)
    {
        try
        {
            while (reader.ReadLine() is { } line)
            {
                sink(line);
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // Stream closed by process exit.
        }

        return true;
    }
}
