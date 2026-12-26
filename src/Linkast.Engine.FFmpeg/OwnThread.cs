// SPDX-License-Identifier: GPL-3.0-or-later
namespace Linkast.Engine.FFmpeg;

/// <summary>
/// Runs work that waits for a child process's output for as long as that process lives. Windows can only read
/// such output by blocking a thread; the "async" reads block one of the thread pool's few threads, two for
/// every FFmpeg. With a stream, recordings and scene videos together that stopped everything else that needs
/// the pool, the stream's own pictures included, so each of these reads has a thread of its own.
/// </summary>
internal static class OwnThread
{
    public static Task<T> Run<T>(string name, Func<T> work)
    {
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        new Thread(() =>
        {
            try
            {
                done.SetResult(work());
            }
#pragma warning disable CA1031 // handed to whoever awaits the task
            catch (Exception ex)
#pragma warning restore CA1031
            {
                done.SetException(ex);
            }
        }, maxStackSize: 256 * 1024)
        { IsBackground = true, Name = name }.Start();
        return done.Task;
    }
}
