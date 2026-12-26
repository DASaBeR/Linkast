// SPDX-License-Identifier: GPL-3.0-or-later
using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using Linkast.Core;

namespace Linkast.Engine.FFmpeg;

/// <summary>Receives one BGRA picture, top row first. The data is only valid during the call.</summary>
public delegate void VideoPictureHandler(ReadOnlySpan<byte> bgra, int width, int height);

/// <summary>Receives 48 kHz stereo float sound. The data is only valid during the call.</summary>
public delegate void VideoSoundHandler(ReadOnlySpan<byte> pcm);

/// <summary>
/// Plays a video file for ever, at its own speed, handing over its pictures and sound: a scene's background
/// video. The pictures come as bitmaps, which carry their own size, so any shape (and a phone's rotated video)
/// works without asking the file first.
/// </summary>
public sealed class LoopingVideoDecoder : IAsyncDisposable
{
    private const int BitmapHeader = 14 + 40;

    private readonly CancellationTokenSource _cts = new();
    private readonly Task _run;
    private Process? _process;

    public LoopingVideoDecoder(
        string ffmpegPath,
        string file,
        int maxWidth,
        int maxHeight,
        int maxFps,
        VideoPictureHandler onPicture,
        VideoSoundHandler? onSound = null,
        Action<string>? onProblem = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(ffmpegPath);
        FfmpegArgumentBuilder.ValidateMediaFilePath(file);
        ArgumentNullException.ThrowIfNull(onPicture);
        _run = Task.Run(() => RunAsync(ffmpegPath, file, maxWidth, maxHeight, maxFps, onPicture, onSound, onProblem));
    }

    /// <summary>Completes when the video stopped: disposed, or it can't be played.</summary>
    public Task Completion => _run;

    internal static IReadOnlyList<string> Arguments(string file, int maxWidth, int maxHeight, int maxFps, string? soundPipe)
    {
        var inv = CultureInfo.InvariantCulture;
        var w = maxWidth.ToString(inv);
        var h = maxHeight.ToString(inv);
        List<string> args =
        [
            "-hide_banner", "-nostats", "-nostdin", "-y", "-loglevel", "error", // -y: the sound pipe already exists
            "-stream_loop", "-1", "-re", "-i", file,
        ];
        if (soundPipe is not null)
        {
            // The same file once more, for the sound alone. Files keep picture and sound in blocks of up to a
            // second; read as one, at playing speed, the sound would come in bursts with gaps between them.
            args.AddRange(["-stream_loop", "-1", "-re", "-i", file]);
        }

        args.AddRange([
            // Never enlarged here (the graphics card does that), and a bitmap is stored bottom row first.
            "-map", "0:v:0", "-vf", $"scale=w='min({w},iw)':h='min({h},ih)':force_original_aspect_ratio=decrease:force_divisible_by=2,vflip",
            "-fpsmax", maxFps.ToString(inv), "-c:v", "bmp", "-pix_fmt", "bgra", "-f", "image2pipe", "pipe:1",
        ]);
        if (soundPipe is not null)
        {
            args.AddRange(["-map", "1:a:0", "-ac", "2", "-ar", "48000", "-c:a", "pcm_f32le", "-f", "f32le", soundPipe]);
        }

        return args;
    }

    private async Task RunAsync(
        string ffmpegPath, string file, int maxWidth, int maxHeight, int maxFps,
        VideoPictureHandler onPicture, VideoSoundHandler? onSound, Action<string>? onProblem)
    {
        var ct = _cts.Token;
        NamedPipeServerStream? soundPipe = null;
        Task sound = Task.CompletedTask;
        try
        {
            string? soundPath = null;
            if (onSound is not null && await MediaProbe.HasAudioAsync(ffmpegPath, file, ct).ConfigureAwait(false))
            {
                var name = $"linkast-media-{Guid.NewGuid():N}";
                soundPipe = new NamedPipeServerStream(name, PipeDirection.In, 1, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, 1 << 16, 0);
                soundPath = @"\\.\pipe\" + name;
            }

            var psi = new ProcessStartInfo(ffmpegPath)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (var a in Arguments(file, maxWidth, maxHeight, maxFps, soundPath))
            {
                psi.ArgumentList.Add(a);
            }

            using var process = Process.Start(psi) ?? throw new InvalidOperationException("FFmpeg did not start.");
            Volatile.Write(ref _process, process);
            FfmpegProcess.BindToThisProcess(process);
            using var stop = ct.Register(() => Kill(process)); // which ends the reads below
            var errors = OwnThread.Run("Scene video messages", process.StandardError.ReadToEnd);
            try
            {
                if (soundPipe is not null)
                {
                    sound = ReadSoundAsync(soundPipe, onSound!, ct);
                }

                await OwnThread.Run("Scene video", () => ReadPictures(process.StandardOutput.BaseStream, onPicture, ct)).ConfigureAwait(false);
            }
            finally
            {
                Kill(process);
            }

            if (!ct.IsCancellationRequested)
            {
                var text = (await errors.ConfigureAwait(false)).Trim();
                onProblem?.Invoke(text.Length > 0 ? text.Split('\n')[^1].Trim() : "The video ended unexpectedly.");
            }
        }
        catch (OperationCanceledException)
        {
            // Stopped.
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            if (!ct.IsCancellationRequested)
            {
                onProblem?.Invoke(ex.Message);
            }
        }
        finally
        {
            Volatile.Write(ref _process, null);
            await _cts.CancelAsync().ConfigureAwait(false);
            await sound.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (soundPipe is not null)
            {
                await soundPipe.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private static bool ReadPictures(Stream from, VideoPictureHandler onPicture, CancellationToken ct)
    {
        var header = new byte[BitmapHeader];
        var body = Array.Empty<byte>();
        while (from.ReadAtLeast(header, BitmapHeader, throwOnEndOfStream: false) == BitmapHeader && !ct.IsCancellationRequested)
        {
            var (size, offset, width, height) = ReadHeader(header);
            var length = size - BitmapHeader;
            if (body.Length < length)
            {
                body = new byte[length];
            }

            from.ReadExactly(body, 0, length);
            onPicture(body.AsSpan(offset - BitmapHeader, width * height * 4), width, height);
        }

        return true;
    }

    internal static (int Size, int Offset, int Width, int Height) ReadHeader(ReadOnlySpan<byte> h)
    {
        var size = BinaryPrimitives.ReadInt32LittleEndian(h[2..]);
        var offset = BinaryPrimitives.ReadInt32LittleEndian(h[10..]);
        var width = BinaryPrimitives.ReadInt32LittleEndian(h[18..]);
        var height = Math.Abs(BinaryPrimitives.ReadInt32LittleEndian(h[22..]));
        var bits = BinaryPrimitives.ReadInt16LittleEndian(h[28..]);
        if (h[0] != 'B' || h[1] != 'M' || bits != 32 || offset < BitmapHeader
            || width is <= 0 or > SessionValidator.MaxWidth || height is <= 0 or > SessionValidator.MaxWidth
            || size < offset + ((long)width * height * 4))
        {
            throw new InvalidDataException("The video's pictures could not be read.");
        }

        return (size, offset, width, height);
    }

    private static async Task ReadSoundAsync(NamedPipeServerStream pipe, VideoSoundHandler onSound, CancellationToken ct)
    {
        try
        {
            await pipe.WaitForConnectionAsync(ct).ConfigureAwait(false);
            var buffer = new byte[480 * 8]; // 10 ms
            while (await pipe.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, ct).ConfigureAwait(false) == buffer.Length)
            {
                onSound(buffer);
            }
        }
        catch (IOException)
        {
            // FFmpeg ended.
        }
    }

    private static void Kill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // Ended by itself.
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync().ConfigureAwait(false);
        if (Volatile.Read(ref _process) is { } process)
        {
            Kill(process); // a read in progress ends at once
        }

        await _run.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }
}
