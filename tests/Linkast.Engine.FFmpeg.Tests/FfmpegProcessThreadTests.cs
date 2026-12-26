// SPDX-License-Identifier: GPL-3.0-or-later
using System.Collections.Concurrent;

namespace Linkast.Engine.FFmpeg.Tests;

public class FfmpegProcessThreadTests
{
    /// <summary>
    /// Reading a running FFmpeg's output blocks a thread. Taken from the thread pool, a stream with recordings
    /// and scene videos used the pool up and the stream's own pictures stood still for seconds.
    /// </summary>
    [SkippableFact]
    public async Task Output_is_not_read_on_the_thread_pool()
    {
        string? ffmpeg = null;
        try
        {
            ffmpeg = (await FfmpegLocator.LocateAsync()).Path;
        }
        catch (Linkast.Core.StreamFailureException)
        {
        }

        Skip.If(ffmpeg is null, "FFmpeg not available on machine.");
        var onPool = new ConcurrentBag<bool>();
        void Note(string line) => onPool.Add(Thread.CurrentThread.IsThreadPoolThread);
        await using var process = FfmpegProcess.Start(
            ffmpeg, ["-hide_banner", "-progress", "pipe:1", "-f", "lavfi", "-i", "anullsrc", "-t", "1", "-f", "null", "-"], Note, Note);
        Assert.Equal(0, await process.Exited.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.NotEmpty(onPool);
        Assert.DoesNotContain(true, onPool);
    }
}
