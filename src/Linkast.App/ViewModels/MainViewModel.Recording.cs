// SPDX-License-Identifier: GPL-3.0-or-later
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Linkast.Core;
using Linkast.Core.Camera;

namespace Linkast.App.ViewModels;

/// <summary>A finished recording file, for the list on the Recording tab.</summary>
public sealed record SavedRecording(string Path, string Name, string Details);

/// <summary>The file type of recordings.</summary>
public sealed record RecordingFormatOption(RecordingFormat Format, string Label)
{
    public static IReadOnlyList<RecordingFormatOption> All { get; } =
    [
        new(RecordingFormat.Mp4, "MP4 (for video editors)"),
        new(RecordingFormat.Mkv, "MKV"),
    ];

    public static RecordingFormatOption For(RecordingFormat format) => All.FirstOrDefault(o => o.Format == format) ?? All[0];

    public override string ToString() => Label;
}

/// <summary>
/// Recording, on its own button: before, during and after a stream. Each start makes a new file (a part), so
/// one evening can give several clips. The stream is not touched by it.
/// </summary>
public sealed partial class MainViewModel
{
    private const int MaxSavedRecordings = 20;

    private long _recordingStarted;
    private int _recordingPart;

    /// <summary>The running recording was started with the Record button, not by "Also record when I go live": it outlives the stream.</summary>
    private bool _recordingByHand;

    /// <summary>The session only records and the main recording is its first output: stopping that file ends the session.</summary>
    private bool _mainOwnsSession;

    public IReadOnlyList<RecordingFormatOption> RecordingFormats => RecordingFormatOption.All;

    [ObservableProperty]
    public partial RecordingFormatOption SelectedRecordingFormat { get; set; }

    /// <summary>The newest recordings since Linkast started, newest first.</summary>
    public ObservableCollection<SavedRecording> SavedRecordings { get; } = [];

    public bool HasSavedRecordings => SavedRecordings.Count > 0;

    /// <summary>"Part 2 · 00:03:12" while recording, or what the button will do.</summary>
    [ObservableProperty]
    public partial string RecordingStatusText { get; set; } = NotRecordingText;

    private const string NotRecordingText = "Not recording. Each start makes a new file.";

    /// <summary>A recording is being started or its file finished.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ToggleRecordingCommand), nameof(ToggleVerticalRecordingCommand))]
    public partial bool IsRecordingBusy { get; set; }

    /// <summary>The file size to expect, so quality and bitrate can be chosen for it.</summary>
    public string RecordingSizeText
    {
        get
        {
            var kbps = (SelectedRecordingQuality.IsCustom ? RecordingBitrateKbps : VideoBitrateKbps) + AudioBitrateKbps;
            return string.Create(CultureInfo.CurrentCulture, $"About {GigabytesPerHour(kbps):0.0} GB for an hour. A lower bitrate makes smaller files.");
        }
    }

    internal static double GigabytesPerHour(int kbps) => kbps * 3600.0 / 8 / 1_000_000;

    private bool CanToggleRecording() =>
        !IsRecordingBusy && IsReady && State is not (StreamState.Stopping or StreamState.Preparing);

    /// <summary>
    /// Starts or stops a recording. Without a stream it records alone; during one it starts and stops next to
    /// the stream, which goes on either way.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanToggleRecording))]
    private async Task ToggleRecordingAsync()
    {
        IsRecordingBusy = true;
        try
        {
            if (!IsActive)
            {
                await StartSessionAsync(recordOnly: true, mainByHand: true);
            }
            else if (_mainRecording && _mainOwnsSession)
            {
                var verticalGoesOn = IsVerticalRecordingLive && _verticalByHand;
                await StopAsync();
                if (verticalGoesOn)
                {
                    AppendLog("Recording stopped; the vertical recording goes on in a new file.");
                    await StartSessionAsync(recordOnly: true, verticalByHand: true);
                }
            }
            else if (_mainRecording)
            {
                await _engine!.StopRecordingAsync();
                SetMainRecording(false);
                AppendLog(_recordOnly ? "Recording stopped." : "Recording stopped; the stream goes on.");
                await EndIfNothingRecordsAsync();
            }
            else
            {
                var preset = string.IsNullOrWhiteSpace(EncoderPreset) ? null : EncoderPreset.Trim();
                var orientation = _liveStreamSize.Width >= _liveStreamSize.Height ? OutputOrientation.Landscape : OutputOrientation.Vertical;

                // Set first: a recording that fails at once says so before the start returns.
                _recordingByHand = true;
                SetMainRecording(true);
                if (await _engine!.StartRecordingAsync(BuildRecordingSpec(new SceneLayout { Orientation = orientation }, preset)))
                {
                    AppendLog(_recordOnly ? $"Recording to {RecordingFolder}." : $"Recording to {RecordingFolder}; the stream goes on.");
                }
                else
                {
                    SetMainRecording(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            SetMainRecording(false);
        }
        finally
        {
            IsRecordingBusy = false;
        }
    }

    /// <summary>A session that only records ends with its last file.</summary>
    private async Task EndIfNothingRecordsAsync()
    {
        if (IsRecordingOnly && !_mainRecording && _liveVerticalSceneId is null)
        {
            await StopAsync();
        }
    }

    /// <summary>What the main recording is, from the settings now, in the shape of <paramref name="shape"/>.</summary>
    private RecordingSpec BuildRecordingSpec(SceneLayout shape, string? preset)
    {
        EncoderSettings? encoder = null;
        if (SelectedRecordingQuality.IsCustom)
        {
            var (width, height) = shape.CanvasSize(SelectedRecordingQuality.Width, SelectedRecordingQuality.Height);
            encoder = new EncoderSettings(
                SelectedEncoder!.Id,
                width,
                height,
                SelectedFrameRate,
                Math.Clamp(RecordingBitrateKbps, 200, 100_000),
                KeyframeIntervalSeconds,
                RateControl.VariableBitrate,
                preset,
                AudioBitrateKbps);
        }

        return new RecordingSpec(RecordingFolder) { Format = SelectedRecordingFormat.Format, Encoder = encoder };
    }

    private void SetMainRecording(bool on)
    {
        if (on && !_mainRecording)
        {
            _recordingPart++;
            _recordingStarted = Stopwatch.GetTimestamp();
        }

        if (!on)
        {
            _recordingByHand = false;
        }

        _mainRecording = on;
        NotifyRecordingStateChanged();
    }

    private void NotifyRecordingStateChanged()
    {
        if (_verticalRunning != IsVerticalRecordingLive)
        {
            _verticalRunning = !_verticalRunning;
            if (_verticalRunning)
            {
                _verticalPart++;
                _verticalStarted = Stopwatch.GetTimestamp();
            }
        }

        foreach (var name in new[]
        {
            nameof(IsMainRecording), nameof(IsRecording), nameof(RecordButtonText), nameof(PillText), nameof(StatusTitleText),
            nameof(IsVerticalRecordingLive), nameof(CanEditVerticalSize), nameof(VerticalRecordButtonText),
        })
        {
            OnPropertyChanged(name);
        }

        UpdateRecordingStatus();
        RefreshVerticalPreviewState();
    }

    /// <summary>Once a second while something runs.</summary>
    private void UpdateRecordingStatus()
    {
        RecordingStatusText = IsMainRecording ? PartText("Recording", _recordingPart, _recordingStarted) : NotRecordingText;
        OnPropertyChanged(nameof(VerticalRecordingStatusText));
    }

    private static string PartText(string what, int part, long started) =>
        string.Create(CultureInfo.InvariantCulture, $"{what} part {part} · {Stopwatch.GetElapsedTime(started):hh\\:mm\\:ss}");

    /// <summary>A recording file is complete and can be opened.</summary>
    private void OnRecordingSaved(string path)
    {
        AppendLog("Recording saved: " + path);
        long bytes = 0;
        try
        {
            bytes = new FileInfo(path).Length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Moved away already: listed without its size.
        }

        SavedRecordings.Insert(0, new SavedRecording(path, Path.GetFileName(path), DescribeSize(bytes)));
        while (SavedRecordings.Count > MaxSavedRecordings)
        {
            SavedRecordings.RemoveAt(SavedRecordings.Count - 1);
        }

        OnPropertyChanged(nameof(HasSavedRecordings));
    }

    internal static string DescribeSize(long bytes) => bytes switch
    {
        <= 0 => string.Empty,
        < 1_000_000_000 => string.Create(CultureInfo.CurrentCulture, $"{bytes / 1e6:0.0} MB"),
        _ => string.Create(CultureInfo.CurrentCulture, $"{bytes / 1e9:0.00} GB"),
    };

    [RelayCommand]
    private void ShowSavedRecording(SavedRecording? recording)
    {
        if (recording is null || !File.Exists(recording.Path))
        {
            OpenRecordingFolder();
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe") { Arguments = $"/select,\"{recording.Path}\"", UseShellExecute = false });
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            AppendLog("The recording could not be shown: " + ex.Message);
        }
    }

    /// <summary>
    /// Ends the stream. A recording started by hand is not part of it, so it goes on, in a new file: the
    /// encoder that wrote the old one ended with the stream.
    /// </summary>
    private async Task EndBroadcastAsync()
    {
        var main = IsBroadcasting && _mainRecording && _recordingByHand;
        var verticalByHand = IsBroadcasting && IsVerticalRecordingLive && _verticalByHand;
        var vertical = verticalByHand || (main && IsVerticalRecordingLive);
        await StopAsync();
        if (main || vertical)
        {
            AppendLog("The stream ended; the recording goes on in a new file.");
            await StartSessionAsync(recordOnly: true, main, verticalByHand, vertical);
        }
    }

    // ---- Vertical, on its own button ----------------------------------------------------------------

    private int _verticalPart;
    private long _verticalStarted;
    private bool _verticalRunning;

    /// <summary>The running session should write the vertical file.</summary>
    private bool _verticalWanted;

    /// <summary>It was started with its own button, so it goes on when the stream or the main recording ends.</summary>
    private bool _verticalByHand;

    public string VerticalRecordButtonText => IsVerticalRecordingLive ? "Stop vertical" : "Record vertical";

    public string VerticalRecordingStatusText =>
        IsVerticalRecordingLive ? PartText("Recording vertical", _verticalPart, _verticalStarted)
        : OutputIsVertical ? "The stream picture is already vertical. Use Record for it."
        : NotRecordingText;

    public string VerticalRecordingSizeText =>
        string.Create(CultureInfo.CurrentCulture, $"About {GigabytesPerHour(VerticalRecordingBitrateKbps + AudioBitrateKbps):0.0} GB for an hour. A lower bitrate makes smaller files.");

    /// <summary>The main picture is vertical itself, so its recording is the vertical file.</summary>
    private bool OutputIsVertical => IsActive
        ? _liveStreamSize.Width < _liveStreamSize.Height
        : Webcam?.ActiveLayout.Orientation == OutputOrientation.Vertical;

    private bool CanToggleVerticalRecording() =>
        CanToggleRecording() && (IsVerticalRecordingLive || (HasVerticalScene && !OutputIsVertical));

    /// <summary>Starts or stops the vertical file by itself: without a stream, during one, or next to the main recording.</summary>
    [RelayCommand(CanExecute = nameof(CanToggleVerticalRecording))]
    private async Task ToggleVerticalRecordingAsync()
    {
        IsRecordingBusy = true;
        try
        {
            if (!IsActive)
            {
                await StartSessionAsync(recordOnly: true, verticalByHand: true);
                return;
            }

            _verticalWanted = _verticalByHand = !IsVerticalRecordingLive;
            await ApplyVerticalRecordingLiveAsync();
        }
        finally
        {
            IsRecordingBusy = false;
        }
    }

    // ---- Vertical, while live ---------------------------------------------------------------------

    private bool _switchingVertical;
    private (int Width, int Height) _liveVerticalSize;

    /// <summary>The vertical file is being written now.</summary>
    public bool IsVerticalRecordingLive => IsActive && _liveVerticalSceneId is not null;

    /// <summary>The size of a file can't change while it is written; everything else about the vertical recording can.</summary>
    public bool CanEditVerticalSize => !IsVerticalRecordingLive;

    partial void OnVerticalRecordingEnabledChanged(bool value)
    {
        if (!_loading)
        {
            _verticalWanted = value && VerticalRecordingAutomatic;
            _verticalByHand = false;
            _ = ApplyVerticalRecordingLiveAsync();
        }
    }

    partial void OnSelectedVerticalSceneChanged(SceneChoice? value) => _ = ApplyVerticalRecordingLiveAsync();

    /// <summary>
    /// Makes the running session follow the vertical switch, button and scene: starts or stops the vertical file, or
    /// shows another scene in the one being written.
    /// </summary>
    private async Task ApplyVerticalRecordingLiveAsync()
    {
        if (_loading || _switchingVertical || _engine is null || !IsActive || State == StreamState.Stopping)
        {
            return;
        }

        _switchingVertical = true;
        try
        {
            // Again when the switch or the scene was changed while a file was being opened or finished.
            while (IsActive && State != StreamState.Stopping)
            {
                var wanted = _verticalWanted ? SelectedVerticalScene?.Id : null;
                if (_liveVerticalSceneId is { } running && wanted is null)
                {
                    _liveVerticalSceneId = null;
                    await _engine.StopVerticalRecordingAsync();
                    AppendLog("Vertical recording stopped.");
                    NotifyRecordingStateChanged();
                    await EndIfNothingRecordsAsync();
                }
                else if (wanted is { } next && _liveVerticalSceneId is not null && next != _liveVerticalSceneId)
                {
                    _liveVerticalSceneId = next;
                    await AddMissingLayersLiveAsync();
                    SendVerticalLayoutNow();
                    AppendLog($"The vertical recording now shows '{SelectedVerticalScene?.Name}'.");
                    NotifyRecordingStateChanged();
                }
                else if (wanted is not null && _liveVerticalSceneId is null)
                {
                    if (!await StartVerticalLiveAsync())
                    {
                        _verticalWanted = _verticalByHand = false;
                        return;
                    }
                }
                else
                {
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // The stream ended meanwhile.
        }
        finally
        {
            _switchingVertical = false;
        }
    }

    private async Task<bool> StartVerticalLiveAsync()
    {
        var orientation = _liveStreamSize.Width >= _liveStreamSize.Height ? OutputOrientation.Landscape : OutputOrientation.Vertical;
        var preset = string.IsNullOrWhiteSpace(EncoderPreset) ? null : EncoderPreset.Trim();
        if (BuildVerticalRecording(orientation, preset, out var scene) is not { } spec || scene is null)
        {
            return false;
        }

        // Set first, so its game, cameras and overlays are counted as needed; cleared again if it fails.
        _liveVerticalSceneId = scene.Id;
        _liveVerticalSize = (spec.Encoder.Width, spec.Encoder.Height);
        await AddMissingLayersLiveAsync();
        if (!await _engine!.StartVerticalRecordingAsync(spec))
        {
            _liveVerticalSceneId = null;
            NotifyRecordingStateChanged();
            return false;
        }

        SendVerticalLayoutNow();
        AppendLog($"Vertical recording started ({spec.Encoder.Width} × {spec.Encoder.Height}, '{scene.Name}').");
        NotifyRecordingStateChanged();
        return true;
    }
}
