// SPDX-License-Identifier: GPL-3.0-or-later
using System.Buffers;
using System.IO.Pipes;

namespace Linkast.Engine.FFmpeg;

/// <summary>
/// A pipe to an extra FFmpeg (a recording) that takes data at once and writes it in the background, so an
/// encoder that is still starting never holds up the running stream. Data keeps its order and none is
/// skipped. When FFmpeg stays behind for longer than the queue holds, a picture queue repeats its newest
/// picture in place of the ones that don't fit (the count, and so the timing against the sound, stays right);
/// any other queue fails the write instead of waiting: the recording is then detached and the stream goes on.
/// </summary>
public sealed class QueuedPipeStream : Stream
{
    private readonly NamedPipeServerStream _pipe;
    private readonly long _capacity;
    private readonly bool _repeatWhenFull;
    private readonly LinkedList<Item> _queue = new();
    private readonly TaskCompletionSource _connected = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _available = new(0);
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _writer;
    private long _queued;
    private bool _completed;
    private Exception? _failure;
    private int _disposed;

    /// <param name="pipe">The pipe FFmpeg reads. Data may be written before FFmpeg connects.</param>
    /// <param name="capacity">Most bytes waiting before the reader counts as stuck.</param>
    /// <param name="repeatWhenFull">Each write is one picture of the same size: when full, the newest one waiting is written again instead.</param>
    public QueuedPipeStream(NamedPipeServerStream pipe, long capacity, bool repeatWhenFull = false)
    {
        _repeatWhenFull = repeatWhenFull;
        _pipe = pipe ?? throw new ArgumentNullException(nameof(pipe));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        _capacity = capacity;
        _writer = Task.Run(RunAsync);
    }

    /// <summary>Completes when FFmpeg opened the pipe. Never completes when it doesn't.</summary>
    public Task Connected => _connected.Task;

    /// <summary>Pictures that were replaced by a repeat of the one before because FFmpeg was behind.</summary>
    public long Repeated => Interlocked.Read(ref _repeated);

    private long _repeated;

    public override bool CanRead => false;

    public override bool CanSeek => false;

    public override bool CanWrite => true;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        if (buffer.IsEmpty)
        {
            return;
        }

        lock (_gate)
        {
            if (_repeatWhenFull && _failure is null && !_completed && _queued + buffer.Length > _capacity
                && _queue.Last is { } last && last.Value.Length == buffer.Length)
            {
                last.Value.Times++;
                Interlocked.Increment(ref _repeated);
                return;
            }
        }

        var copy = ArrayPool<byte>.Shared.Rent(buffer.Length);
        buffer.CopyTo(copy);
        lock (_gate)
        {
            if (_failure is null && !_completed && _queued + buffer.Length <= _capacity)
            {
                _queue.AddLast(new Item(copy, buffer.Length));
                _queued += buffer.Length;
                _available.Release();
                return;
            }
        }

        ArrayPool<byte>.Shared.Return(copy);
        throw _failure is { } failure
            ? new IOException(failure.Message, failure)
            : new IOException(_completed ? "The recording was closed." : "The recording's encoder can't keep up.");
    }

    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        Write(buffer.AsSpan(offset, count));
        return Task.CompletedTask;
    }

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        Write(buffer.Span);
        return ValueTask.CompletedTask;
    }

    public override void Flush()
    {
    }

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    /// <summary>
    /// No more data: writes out what is waiting (for at most <paramref name="timeout"/>), then closes the pipe,
    /// which is FFmpeg's end of file.
    /// </summary>
    public async Task CompleteAsync(TimeSpan timeout)
    {
        lock (_gate)
        {
            if (!_completed)
            {
                _completed = true;
                _available.Release();
            }
        }

        await _writer.WaitAsync(timeout).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        await DisposeAsync().ConfigureAwait(false);
    }

    private async Task RunAsync()
    {
        var ct = _cts.Token;
        try
        {
            if (!_pipe.IsConnected)
            {
                await _pipe.WaitForConnectionAsync(ct).ConfigureAwait(false);
            }

            _connected.TrySetResult();

            while (true)
            {
                await _available.WaitAsync(ct).ConfigureAwait(false);
                Item item;
                lock (_gate)
                {
                    if (_queue.First is not { } first)
                    {
                        if (_completed)
                        {
                            return;
                        }

                        continue;
                    }

                    item = first.Value;
                    _queue.RemoveFirst(); // from here on its repeats are fixed
                }

                try
                {
                    for (var n = 0; n < item.Times; n++)
                    {
                        await _pipe.WriteAsync(item.Buffer.AsMemory(0, item.Length), ct).ConfigureAwait(false);
                    }
                }
                finally
                {
                    lock (_gate)
                    {
                        _queued -= item.Length;
                    }

                    ArrayPool<byte>.Shared.Return(item.Buffer);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException or InvalidOperationException)
        {
            lock (_gate)
            {
                _failure = ex;
            }
        }
    }

    private sealed class Item(byte[] buffer, int length)
    {
        public byte[] Buffer { get; } = buffer;

        public int Length { get; } = length;

        /// <summary>How often it is written: more than once when it stands in for pictures that didn't fit.</summary>
        public int Times { get; set; } = 1;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            lock (_gate)
            {
                _completed = true;
            }

            _cts.Cancel();
            _pipe.Dispose();
        }

        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync().ConfigureAwait(false); // calls Dispose(true)
        await _writer.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        GC.SuppressFinalize(this);
    }
}
