// SPDX-License-Identifier: GPL-3.0-or-later
using System.Diagnostics;
using System.Globalization;
using System.IO;
using Linkast.Core;
using Linkast.Core.Camera;
using Linkast.Engine.FFmpeg;
using Linkast.Platform.Windows.Rendering;

namespace Linkast.App.Tests;

/// <summary>
/// Recordings that start and stop while a stream runs, and scene videos, with the real FFmpeg. The "server" is
/// a local FLV file.
/// </summary>
[Collection("Engine")] // one real stream at a time: these measure timing
public sealed class LiveRecordingTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "linkast_live_rec_" + Guid.NewGuid().ToString("N")[..8]);

    public LiveRecordingTests() => Directory.CreateDirectory(_folder);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_folder, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static readonly EncoderSettings StreamEncoder = new("libx264", 1280, 720, 30, 2500, KeyframeIntervalSeconds: 1, Preset: "ultrafast");

    private static async Task<FfmpegInstallation> RequireFfmpegAsync()
    {
        FfmpegInstallation? ffmpeg = null;
        try
        {
            ffmpeg = await FfmpegLocator.LocateAsync();
        }
        catch (StreamFailureException)
        {
        }

        Skip.If(ffmpeg is null, "FFmpeg not available on machine.");
        return ffmpeg;
    }

    private D3D11StreamEngine NewEngine(FfmpegInstallation ffmpeg, D3D11DeviceManager devices) =>
        new(ffmpeg, new FileTransport(Path.Combine(_folder, "stream.flv")), deviceManager: devices,
            options: new EngineOptions { ConnectTimeout = TimeSpan.FromSeconds(15) });

    private static StreamSession Session() => new(
        new BlankCanvasSource(),
        [],
        StreamEncoder,
        new Destination("Test", new Uri("rtmp://localhost/live"), new Secret("key")),
        NetworkSelection.SystemDefault,
        ReconnectPolicy.Disabled);

    private static async Task GoLiveAsync(D3D11StreamEngine engine, StreamSession session)
    {
        await engine.StartAsync(session);
        await UntilAsync(() => engine.State is StreamState.Live or StreamState.Failed, 20);
        Assert.True(engine.State == StreamState.Live, engine.LastError?.ToString());
    }

    private static async Task UntilAsync(Func<bool> done, int seconds)
    {
        var clock = Stopwatch.StartNew();
        while (!done() && clock.Elapsed.TotalSeconds < seconds)
        {
            await Task.Delay(30);
        }
    }

    [SkippableFact]
    public async Task Recordings_start_and_stop_while_live_and_each_start_makes_its_own_mp4()
    {
        var ffmpeg = await RequireFfmpegAsync();
        using var devices = new D3D11DeviceManager();
        await using var engine = NewEngine(ffmpeg, devices);
        var saved = new List<string>();
        var failed = new List<string>();
        engine.RecordingSaved += (_, p) => saved.Add(p);
        engine.RecordingFailed += (_, e) => failed.Add(e.Error.ToString());
        await GoLiveAsync(engine, Session());

        var sameAsStream = new RecordingSpec(_folder) { Format = RecordingFormat.Mp4 };
        var smaller = sameAsStream with { Encoder = StreamEncoder with { Width = 640, Height = 360, VideoKbps = 800 } };

        Assert.True(await engine.StartRecordingAsync(sameAsStream));
        Assert.False(await engine.StartRecordingAsync(sameAsStream)); // one main recording at a time
        await Task.Delay(3000);
        await engine.StopRecordingAsync();
        Assert.True(failed.Count == 0, string.Join("; ", failed));
        var first = Assert.Single(saved); // ready as soon as it was stopped, not when the stream ends

        Assert.True(await engine.StartRecordingAsync(smaller), $"{engine.State} {engine.LastError} {string.Join("; ", failed)}");
        await Task.Delay(2500);
        await engine.StopRecordingAsync();
        Assert.Equal(2, saved.Count);
        Assert.Equal(StreamState.Live, engine.State);
        await engine.StopAsync();

        Assert.Empty(failed);
        Assert.All(saved, p => Assert.EndsWith(".mp4", p, StringComparison.Ordinal));
        var a = await ProbeAsync(ffmpeg, first);
        var b = await ProbeAsync(ffmpeg, saved[1]);
        Assert.Contains("codec_name=h264|width=1280|height=720|r_frame_rate=30/1|avg_frame_rate=30/1", a, StringComparison.Ordinal);
        Assert.Contains("codec_name=h264|width=640|height=360|r_frame_rate=30/1|avg_frame_rate=30/1", b, StringComparison.Ordinal);
        Assert.InRange(Duration(a), 1.5, 4.5); // starts at the next key frame, at most 1 s later here
        Assert.InRange(Duration(b), 1.8, 4.0);
        Assert.Empty(await DecodeErrorsAsync(ffmpeg, first));
        Assert.Empty(await DecodeErrorsAsync(ffmpeg, saved[1]));
    }

    [SkippableFact]
    public async Task Vertical_recording_starts_on_a_running_stream_without_a_gap_in_it()
    {
        var ffmpeg = await RequireFfmpegAsync();
        using var devices = new D3D11DeviceManager();
        await using var engine = NewEngine(ffmpeg, devices);
        var saved = new List<string>();
        var failed = new List<string>();
        engine.RecordingSaved += (_, p) => saved.Add(p);
        engine.RecordingFailed += (_, e) => failed.Add(e.Error.ToString());
        await GoLiveAsync(engine, Session());

        var layout = new CanvasLayout(new Dictionary<string, NormalizedRect>(), new Dictionary<string, NormalizedRect>(), []);
        var spec = new VerticalRecordingSpec(_folder, StreamEncoder with { Width = 720, Height = 1280 }, layout) { Format = RecordingFormat.Mp4 };
        Assert.False(await engine.SetCanvasLayoutAsync("vertical", layout));
        var lostBefore = engine.Scheduler!.LostTime;
        Assert.True(await engine.StartVerticalRecordingAsync(spec), $"{engine.State} {engine.LastError} {string.Join("; ", failed)}");
        Assert.True(await engine.SetCanvasLayoutAsync("vertical", layout));
        await Task.Delay(2000);
        await engine.StopVerticalRecordingAsync();
        var lost = engine.Scheduler!.LostTime - lostBefore;
        Assert.False(await engine.SetCanvasLayoutAsync("vertical", layout));
        Assert.Equal(StreamState.Live, engine.State);
        await engine.StopAsync();

        var file = Assert.Single(saved);
        Assert.EndsWith(" vertical.mp4", file, StringComparison.Ordinal);
        Assert.Contains("width=720|height=1280", await ProbeAsync(ffmpeg, file), StringComparison.Ordinal);
        Assert.True(lost < TimeSpan.FromMilliseconds(250), $"The stream lost {lost.TotalMilliseconds:0} ms of picture while the recording started and stopped.");
    }

    [SkippableFact]
    public async Task Vertical_records_alone_and_the_main_recording_can_join_and_leave()
    {
        var ffmpeg = await RequireFfmpegAsync();
        using var devices = new D3D11DeviceManager();
        await using var engine = NewEngine(ffmpeg, devices);
        var saved = new List<string>();
        var failed = new List<string>();
        engine.RecordingSaved += (_, p) => saved.Add(p);
        engine.RecordingFailed += (_, e) => failed.Add(e.Error.ToString());
        var layout = new CanvasLayout(new Dictionary<string, NormalizedRect>(), new Dictionary<string, NormalizedRect>(), []);
        var vertical = new VerticalRecordingSpec(_folder, StreamEncoder with { Width = 720, Height = 1280 }, layout) { Format = RecordingFormat.Mp4 };
        var session = Session() with { Broadcast = false, VerticalRecording = vertical };
        Assert.Empty(SessionValidator.Validate(session));
        await GoLiveAsync(engine, session);

        Assert.True(await engine.StartRecordingAsync(new RecordingSpec(_folder) { Format = RecordingFormat.Mp4 }), string.Join("; ", failed));
        await Task.Delay(1500);
        await engine.StopRecordingAsync();
        var main = Assert.Single(saved);

        // The next vertical part, while the session goes on.
        await engine.StopVerticalRecordingAsync();
        Assert.True(await engine.StartVerticalRecordingAsync(vertical), string.Join("; ", failed));
        await Task.Delay(1500);
        Assert.Equal(StreamState.Live, engine.State);
        await engine.StopAsync();

        Assert.Empty(failed);
        Assert.Equal(3, saved.Count); // and none for the output that is thrown away
        Assert.Contains("width=1280|height=720|r_frame_rate=30/1", await ProbeAsync(ffmpeg, main), StringComparison.Ordinal);
        foreach (var part in saved.Skip(1))
        {
            Assert.EndsWith(".mp4", part, StringComparison.Ordinal);
            Assert.Contains("width=720|height=1280|r_frame_rate=30/1", await ProbeAsync(ffmpeg, part), StringComparison.Ordinal);
            Assert.Empty(await DecodeErrorsAsync(ffmpeg, part));
        }
    }

    [SkippableFact]
    public async Task A_recording_that_cannot_start_leaves_the_stream_alone_and_can_be_tried_again()
    {
        var ffmpeg = await RequireFfmpegAsync();
        using var devices = new D3D11DeviceManager();
        await using var engine = NewEngine(ffmpeg, devices);
        var failed = new List<string>();
        var saved = new List<string>();
        engine.RecordingFailed += (_, e) => failed.Add(e.OutputName);
        engine.RecordingSaved += (_, p) => saved.Add(p);
        await GoLiveAsync(engine, Session());

        // A file where the folder should be.
        var blocked = Path.Combine(_folder, "blocked");
        await File.WriteAllTextAsync(blocked, "x");
        Assert.False(await engine.StartRecordingAsync(new RecordingSpec(blocked)));
        Assert.Equal(["recording"], failed);

        Assert.True(await engine.StartRecordingAsync(new RecordingSpec(_folder) { Format = RecordingFormat.Mp4 }));
        await Task.Delay(1800);

        // Ending the stream finishes the file as well.
        await engine.StopAsync();
        var file = Assert.Single(saved);
        Assert.Empty(await DecodeErrorsAsync(ffmpeg, file));
        Assert.Single(failed);
    }

    [SkippableFact]
    public async Task A_scene_video_moves_loops_and_is_heard()
    {
        var ffmpeg = await RequireFfmpegAsync();

        // One second long: black, then white, with a tone. It has to loop to fill the recording.
        var video = Path.Combine(_folder, "loop.mp4");
        await RunAsync(ffmpeg.Path, "-y", "-f", "lavfi", "-i", "color=black:s=320x180:r=30:d=0.5", "-f", "lavfi", "-i", "color=white:s=320x180:r=30:d=0.5",
            "-f", "lavfi", "-i", "sine=frequency=440:duration=1", "-filter_complex", "[0][1]concat=n=2:v=1:a=0,format=yuv420p[v]",
            "-map", "[v]", "-map", "2:a", "-c:v", "libx264", "-c:a", "aac", video);

        using var devices = new D3D11DeviceManager();
        await using var engine = NewEngine(ffmpeg, devices);
        var saved = new List<string>();
        var warnings = new System.Collections.Concurrent.ConcurrentQueue<string>();
        engine.RecordingSaved += (_, p) => saved.Add(p);
        engine.DiagnosticLine += (_, line) =>
        {
            if (line.StartsWith("[warning]", StringComparison.Ordinal))
            {
                warnings.Enqueue(line);
            }
        };
        await GoLiveAsync(engine, Session() with
        {
            Broadcast = false,
            Recording = new RecordingSpec(_folder) { Format = RecordingFormat.Mp4 },
        });

        // Chosen after the stream started, like a background picked while live.
        Assert.True(engine.AddLayers([], [], [new MediaLayerBinding("scene-a", video, IsVideo: true, StartHidden: false, "scene_a", 1)]));
        await Task.Delay(5000);
        await engine.StopAsync();

        Assert.Empty(warnings);
        var file = Assert.Single(saved);
        var log = await RunAsync(ffmpeg.Path, "-i", file, "-vf", "blackdetect=d=0.2:pix_th=0.2", "-af", "volumedetect", "-f", "null", "-");
        var blacks = log.Split("black_start:").Length - 1;
        Assert.True(blacks >= 3, $"The video should alternate black and white several times; black parts seen: {blacks}\n{log}");
        var mean = double.Parse(log.Split("mean_volume: ")[1].Split(' ')[0], CultureInfo.InvariantCulture);
        Assert.True(mean > -40, $"The video's sound is missing (mean {mean} dB).");
    }

    [SkippableFact]
    public async Task A_scene_video_plays_only_while_it_is_shown()
    {
        var ffmpeg = await RequireFfmpegAsync();
        var video = Path.Combine(_folder, "v.mp4");
        await RunAsync(ffmpeg.Path, "-y", "-f", "lavfi", "-i", "testsrc=s=320x180:r=30:d=2", "-pix_fmt", "yuv420p", video);
        using var devices = new D3D11DeviceManager();
        await using var source = new VideoD3D11SceneSource("v", devices, ffmpeg.Path, video, 1280, 720, 60);
        await UntilAsync(() => !source.IsPlaying, 10); // has its first picture and waits
        Assert.False(source.IsPlaying);
        using (var held = await source.AcquireFrameAsync())
        {
            Assert.NotNull(held);
            Assert.Equal(320u, held.Description.Width);
        }

        Assert.True(source.IsPlaying);
        await UntilAsync(() => !source.IsPlaying, 10);
        Assert.False(source.IsPlaying);
    }

    private static double Duration(string probe) =>
        double.Parse(probe.Split("duration=")[1].Split('\n', '|')[0].Trim(), CultureInfo.InvariantCulture);

    private static async Task<string> ProbeAsync(FfmpegInstallation ffmpeg, string file)
    {
        var probe = Path.Combine(Path.GetDirectoryName(ffmpeg.Path)!, "ffprobe.exe");
        Skip.IfNot(File.Exists(probe), "ffprobe not available on machine.");
        return await RunAsync(probe, "-v", "error", "-select_streams", "v", "-show_entries",
            "stream=codec_name,width,height,r_frame_rate,avg_frame_rate,duration", "-of", "compact=p=0", file);
    }

    private static Task<string> DecodeErrorsAsync(FfmpegInstallation ffmpeg, string file) =>
        RunAsync(ffmpeg.Path, "-v", "error", "-i", file, "-f", "null", "-");

    private static async Task<string> RunAsync(string exe, params string[] args)
    {
        var psi = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args)
        {
            psi.ArgumentList.Add(a);
        }

        using var p = Process.Start(psi)!;
        var output = p.StandardOutput.ReadToEndAsync();
        var error = await p.StandardError.ReadToEndAsync();
        await p.WaitForExitAsync();
        return (await output) + error;
    }

    private sealed class FileTransport(string file) : IOutputTransport
    {
        public Task<IOutputLease> OpenAsync(Destination destination, NetworkSelection network, CancellationToken cancellationToken) =>
            Task.FromResult<IOutputLease>(new FileLease(file));
    }

    private sealed class FileLease(string file) : IOutputLease
    {
        public string PublishUrl => file;

        public string TcUrl => string.Empty;

        public bool IsMeasured => false;

        public Task Completion { get; } = new TaskCompletionSource().Task;

        public NetworkSnapshot Snapshot() => new(1 << 20, 0, 0, null, null, null, true);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
