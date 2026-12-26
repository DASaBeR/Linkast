// SPDX-License-Identifier: GPL-3.0-or-later
using System.IO.Pipes;

namespace Linkast.Engine.FFmpeg.Tests;

public class QueuedPipeStreamTests
{
    private static (NamedPipeServerStream Server, NamedPipeClientStream Client) Pipe()
    {
        var name = "linkast-test-" + Guid.NewGuid().ToString("N");
        return (new NamedPipeServerStream(name, PipeDirection.Out, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous),
            new NamedPipeClientStream(".", name, PipeDirection.In, PipeOptions.Asynchronous));
    }

    [Fact]
    public async Task What_is_written_before_the_reader_opens_the_pipe_arrives_in_order()
    {
        var (server, client) = Pipe();
        await using var _ = client;
        await using var queue = new QueuedPipeStream(server, 100);
        queue.Write([1, 2]);
        queue.Write([3]);
        await client.ConnectAsync(5000);
        await queue.Connected.WaitAsync(TimeSpan.FromSeconds(5));
        var done = queue.CompleteAsync(TimeSpan.FromSeconds(5));
        using var read = new MemoryStream();
        await client.CopyToAsync(read);
        await done;
        Assert.Equal([1, 2, 3], read.ToArray());
    }

    [Fact]
    public async Task A_full_picture_queue_repeats_the_newest_picture_and_keeps_the_count()
    {
        var (server, client) = Pipe();
        await using var _ = client;
        await using var queue = new QueuedPipeStream(server, 4, repeatWhenFull: true);
        for (byte i = 1; i <= 5; i++)
        {
            queue.Write([i, i]); // room for two
        }

        Assert.Equal(3, queue.Repeated);
        await client.ConnectAsync(5000);
        var done = queue.CompleteAsync(TimeSpan.FromSeconds(5));
        using var read = new MemoryStream();
        await client.CopyToAsync(read);
        await done;
        Assert.Equal([1, 1, 2, 2, 2, 2, 2, 2, 2, 2], read.ToArray());
    }

    [Fact]
    public async Task A_full_sound_queue_fails_instead_of_holding_up_the_stream()
    {
        var (server, client) = Pipe();
        await using var _ = client;
        await using var queue = new QueuedPipeStream(server, 4);
        queue.Write([1, 2, 3]);
        Assert.Throws<IOException>(() => queue.Write([4, 5]));
    }
}
