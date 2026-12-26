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

    /// <summary>The Record button was pressed before Go live: the next stream records on.</summary>
    private bool _carryRecording;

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
    [NotifyCanExecuteChangedFor(nameof(ToggleRecordingCommand))]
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
            if (IsRecordingOnly)
            {
                await StopAsync();
            }
            else if (!IsActive)
            {
                _recordingByHand = true;
                await StartSessionAsync(recordOnly: true);
            }
            else if (_mainRecording)
            {
                await _engine!.StopRecordingAsync();
                SetMainRecording(false);
                AppendLog("Recording stopped; the stream goes on.");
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
                    AppendLog($"Recording to {RecordingFolder}; the stream goes on.");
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
        foreach (var name in new[]
        {
            nameof(IsMainRecording), nameof(IsRecording), nameof(RecordButtonText), nameof(PillText), nameof(StatusTitleText),
            nameof(IsVerticalRecordingLive), nameof(CanEditVerticalSize),
        })
        {
            OnPropertyChanged(name);
        }

        UpdateRecordingStatus();
        RefreshVerticalPreviewState();
    }

    /// <summary>Once a second while something runs.</summary>
    private void UpdateRecordingStatus() =>
        RecordingStatusText = IsMainRecording
            ? string.Create(CultureInfo.InvariantCulture, $"Recording part {_recordingPart} · {Stopwatch.GetElapsedTime(_recordingStarted):hh\\:mm\\:ss}")
            : NotRecordingText;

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
        var goOn = IsBroadcasting && _mainRecording && _recordingByHand;
        await StopAsync();
        if (goOn)
        {
            AppendLog("The stream ended; the recording goes on in a new file.");
            _recordingByHand = true;
            await StartSessionAsync(recordOnly: true);
        }
    }

    // ---- Vertical, while live ---------------------------------------------------------------------

    private bool _switchingVertical;
    private (int Width, int Height) _liveVerticalSize;

    /// <summary>The vertical file is being written now.</summary>
    public bool IsVerticalRecordingLive => IsActive && _liveVerticalSceneId is not null;

    /// <summary>The size of a file can't change while it is written; everything else about the vertical recording can.</summary>
    public bool CanEditVerticalSize => !IsVerticalRecordingLive;

    partial void OnVerticalRecordingEnabledChanged(bool value) => _ = ApplyVerticalRecordingLiveAsync();

    partial void OnSelectedVerticalSceneChanged(SceneChoice? value) => _ = ApplyVerticalRecordingLiveAsync();

    /// <summary>
    /// Makes the running session follow the vertical switch and scene: starts or stops the vertical file, or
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
                var wanted = VerticalRecordingEnabled ? SelectedVerticalScene?.Id : null;
                if (_liveVerticalSceneId is { } running && wanted is null)
                {
                    _liveVerticalSceneId = null;
                    await _engine.StopVerticalRecordingAsync();
                    AppendLog("Vertical recording stopped.");
                    NotifyRecordingStateChanged();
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
