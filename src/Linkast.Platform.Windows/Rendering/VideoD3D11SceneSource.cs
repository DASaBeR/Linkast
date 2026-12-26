// SPDX-License-Identifier: GPL-3.0-or-later
using System.Diagnostics;
using Linkast.Core.Rendering;
using Linkast.Engine.FFmpeg;
using Microsoft.Extensions.Logging;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace Linkast.Platform.Windows.Rendering;

/// <summary>
/// A scene's background video, playing on a loop. It only plays while a scene shows it: the video starts from
/// its beginning each time the scene comes on, and a hidden one costs nothing. Its first picture is fetched
/// ahead, so a scene never opens on black.
/// </summary>
public sealed partial class VideoD3D11SceneSource : ID3D11SceneSource
{
    /// <summary>Not drawn for this long means no scene shows it.</summary>
    private static readonly TimeSpan HiddenAfter = TimeSpan.FromSeconds(1);

    /// <summary>Its sound stops at once when the scene changes, before the video itself does.</summary>
    private static readonly TimeSpan SilentAfter = TimeSpan.FromMilliseconds(200);

    /// <summary>A video that stopped by itself (the file is being replaced, a decoder error) is tried again after this.</summary>
    private static readonly TimeSpan RetryAfter = TimeSpan.FromSeconds(5);

    private readonly D3D11DeviceManager _deviceManager;
    private readonly string _ffmpegPath;
    private readonly string _filePath;
    private readonly int _maxWidth;
    private readonly int _maxHeight;
    private readonly int _maxFps;
    private readonly VideoSoundHandler? _onSound;
    private readonly Action<string>? _onProblem;
    private readonly ILogger? _logger;
    private readonly Lock _dataLock = new();
    private readonly Timer _idleCheck;

    private LoopingVideoDecoder? _decoder;
    private long _startedAt;
    private long _acquiredAt;
    private bool _everAcquired;
    private bool _problemTold;

    // The decoder fills _back while the renderer may be uploading _front.
    private byte[] _front = [];
    private byte[] _back = [];
    private int _width;
    private int _height;
    private bool _needsUpload;
    private ID3D11Texture2D? _texture;
    private bool _disposed;

    /// <param name="onSound">Receives the video's sound (48 kHz stereo float) while it is shown.</param>
    /// <param name="onProblem">Told once, in plain words, when the file can't be played.</param>
    public VideoD3D11SceneSource(
        string key,
        D3D11DeviceManager deviceManager,
        string ffmpegPath,
        string filePath,
        int maxWidth,
        int maxHeight,
        int maxFps,
        VideoSoundHandler? onSound = null,
        Action<string>? onProblem = null,
        ILogger? logger = null)
    {
        Id = key ?? throw new ArgumentNullException(nameof(key));
        _deviceManager = deviceManager ?? throw new ArgumentNullException(nameof(deviceManager));
        _ffmpegPath = ffmpegPath;
        _filePath = filePath;
        _maxWidth = maxWidth;
        _maxHeight = maxHeight;
        _maxFps = maxFps;
        _onSound = onSound;
        _onProblem = onProblem;
        _logger = logger;
        _deviceManager.DeviceLost += OnDeviceReset;
        _deviceManager.DeviceRestored += OnDeviceReset;
        lock (_dataLock)
        {
            StartDecoderLocked(); // for the first picture; the idle check stops it when nothing shows it
        }

        _idleCheck = new Timer(_ => StopWhenHidden(), null, HiddenAfter, TimeSpan.FromMilliseconds(500));
    }

    public string Id { get; }

    public SceneSourceState State => Volatile.Read(ref _disposed) ? SceneSourceState.Lost : SceneSourceState.Capturing;

    public bool CoversPlacement => true;

    /// <summary>The video is being decoded now. Tests.</summary>
    internal bool IsPlaying
    {
        get
        {
            lock (_dataLock)
            {
                return _decoder is { Completion.IsCompleted: false };
            }
        }
    }

    public event EventHandler<SceneSourceState>? StateChanged;

    public ValueTask<ID3D11Texture2D?> AcquireFrameAsync(CancellationToken ct = default)
    {
        lock (_dataLock)
        {
            if (_disposed)
            {
                return ValueTask.FromResult<ID3D11Texture2D?>(null);
            }

            Volatile.Write(ref _acquiredAt, Stopwatch.GetTimestamp());
            _everAcquired = true;
            if (_decoder is null || (_decoder.Completion.IsCompleted && Stopwatch.GetElapsedTime(_startedAt) > RetryAfter))
            {
                StartDecoderLocked();
            }

            if (_width > 0 && (_needsUpload || _texture is null))
            {
                UploadLocked();
                _needsUpload = false;
            }

            return ValueTask.FromResult(_texture);
        }
    }

    private void StartDecoderLocked()
    {
        var old = _decoder;
        _startedAt = Stopwatch.GetTimestamp();
        _decoder = new LoopingVideoDecoder(
            _ffmpegPath, _filePath, _maxWidth, _maxHeight, _maxFps, OnPicture, _onSound is null ? null : OnSound, OnDecoderProblem);
        if (old is not null)
        {
            _ = old.DisposeAsync().AsTask();
        }
    }

    private void OnPicture(ReadOnlySpan<byte> bgra, int width, int height)
    {
        var length = width * height * 4;
        if (_back.Length != length)
        {
            _back = new byte[length];
        }

        bgra.CopyTo(_back);
        lock (_dataLock)
        {
            (_front, _back) = (_back, _front);
            _width = width;
            _height = height;
            _needsUpload = true;
        }
    }

    private void OnSound(ReadOnlySpan<byte> pcm)
    {
        if (_everAcquired && Stopwatch.GetElapsedTime(Volatile.Read(ref _acquiredAt)) < SilentAfter)
        {
            _onSound!(pcm);
        }
    }

    private void OnDecoderProblem(string reason)
    {
        if (_logger is not null)
        {
            LogVideoFailed(_logger, _filePath, reason);
        }

        if (!_problemTold)
        {
            _problemTold = true;
            _onProblem?.Invoke(reason);
        }
    }

    private void StopWhenHidden()
    {
        LoopingVideoDecoder? stopped = null;
        lock (_dataLock)
        {
            // Before it was ever shown, it runs until its first picture is there.
            var idle = _everAcquired
                ? Stopwatch.GetElapsedTime(Volatile.Read(ref _acquiredAt)) > HiddenAfter
                : _width > 0;
            if (idle && _decoder is not null)
            {
                stopped = _decoder;
                _decoder = null;
            }
        }

        if (stopped is not null)
        {
            _ = stopped.DisposeAsync().AsTask();
        }
    }

    private void UploadLocked()
    {
        lock (_deviceManager.ContextLock)
        {
            if (_texture is null || _texture.Description.Width != (uint)_width || _texture.Description.Height != (uint)_height)
            {
                _texture?.Dispose();
                _texture = null;
                _texture = _deviceManager.Device.CreateTexture2D(new Texture2DDescription
                {
                    Width = (uint)_width,
                    Height = (uint)_height,
                    MipLevels = 1,
                    ArraySize = 1,
                    Format = Format.B8G8R8A8_UNorm,
                    SampleDescription = new SampleDescription(1, 0),
                    Usage = ResourceUsage.Default,
                    BindFlags = BindFlags.ShaderResource,
                    CPUAccessFlags = CpuAccessFlags.None,
                });
            }

            _deviceManager.Context.UpdateSubresource(_front, _texture, 0, (uint)(_width * 4), 0);
        }
    }

    private void OnDeviceReset(object? sender, EventArgs e)
    {
        lock (_deviceManager.ContextLock)
        {
            _texture?.Dispose();
            _texture = null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        LoopingVideoDecoder? decoder;
        lock (_dataLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            decoder = _decoder;
            _decoder = null;
            _deviceManager.DeviceLost -= OnDeviceReset;
            _deviceManager.DeviceRestored -= OnDeviceReset;
            lock (_deviceManager.ContextLock)
            {
                _texture?.Dispose();
                _texture = null;
            }
        }

        await _idleCheck.DisposeAsync().ConfigureAwait(false);
        if (decoder is not null)
        {
            await decoder.DisposeAsync().ConfigureAwait(false);
        }

        StateChanged?.Invoke(this, SceneSourceState.Lost);
    }

    [LoggerMessage(LogLevel.Warning, "The scene video '{Path}' can't be played: {Reason}")]
    private static partial void LogVideoFailed(ILogger logger, string path, string reason);
}
