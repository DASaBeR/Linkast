// SPDX-License-Identifier: GPL-3.0-or-later
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Windows.Media;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Linkast.App.Services;
using Linkast.Core;
using Linkast.Core.Audio;
using Linkast.Core.Camera;
using Linkast.Platform.Windows.Audio;

namespace Linkast.App.ViewModels;

/// <summary>What covers a scene's canvas, as picked in the scene settings.</summary>
public enum SceneBackgroundChoice
{
    None,
    Card,
    Picture,
    Video,
}

/// <summary>A scene in a picker that also offers "none".</summary>
public sealed record SceneChoice(Guid? Id, string Name)
{
    public override string ToString() => Name;
}

/// <summary>
/// Scenes and the mixer. Every source is set up once; a scene only says which of them show, where and
/// how loud. Every scene of the stream's orientation is part of the running stream (hidden ones off the
/// canvas, silent), so switching scenes is instant: cameras, overlays, scene pictures and the game move
/// or hide through the command channel and the gains change live.
/// </summary>
public sealed partial class MainViewModel
{
    private const string SceneMediaPrefix = "scene-";

    private readonly Dictionary<string, (AudioLevelBus Bus, AudioLevelMonitor Monitor)> _channelMeters = new(StringComparer.Ordinal);
    private readonly Dictionary<string, double> _channelVolumes = new(StringComparer.Ordinal);
    private readonly HashSet<string> _mutedChannels = new(StringComparer.Ordinal);
    private readonly HashSet<string> _liveCameraIds = new(StringComparer.Ordinal);
    private bool _applyingSceneMutes;
    private Guid? _sceneBeforeBreak;
    private DispatcherTimer? _endingTimer;

    // The saved start and end scenes, until the scenes themselves are loaded.
    private (Guid? Start, Guid? End) _pendingSceneChoices;

    /// <summary>The audio mixer: a fader, a mute switch and a meter for every sound in the stream.</summary>
    public AudioMixerViewModel Mixer { get; } = new();

    // ---- The active scene's settings ----------------------------------------------------------

    public IReadOnlyList<SceneBackgroundChoice> SceneBackgrounds { get; } = Enum.GetValues<SceneBackgroundChoice>();

    /// <summary>The scene's name, as shown in the scene strip.</summary>
    public string SceneName
    {
        get => Webcam.ActiveLayout.Name;
        set => Webcam.UpdateActiveScene(s => s with { Name = value });
    }

    public SceneBackgroundChoice SceneBackground
    {
        get => Webcam.ActiveLayout.Media?.Kind switch
        {
            SceneMediaKind.Card => SceneBackgroundChoice.Card,
            SceneMediaKind.Picture => SceneBackgroundChoice.Picture,
            SceneMediaKind.Video => SceneBackgroundChoice.Video,
            _ => SceneBackgroundChoice.None,
        };
        set
        {
            if (value == SceneBackground)
            {
                return;
            }

            // A picture or video asks for its file; without one the choice is not taken.
            var media = Webcam.ActiveLayout.Media ?? new SceneMedia();
            string? path = media.Path;
            if (value is SceneBackgroundChoice.Picture or SceneBackgroundChoice.Video)
            {
                path = value == SceneBackgroundChoice.Picture ? OverlaysViewModel.PickImage() : OverlaysViewModel.PickVideo();
                if (path is null)
                {
                    OnPropertyChanged();
                    return;
                }
            }

            Webcam.UpdateActiveScene(s => s with
            {
                Media = value switch
                {
                    SceneBackgroundChoice.None => null,
                    SceneBackgroundChoice.Card => media with { Kind = SceneMediaKind.Card },
                    SceneBackgroundChoice.Picture => media with { Kind = SceneMediaKind.Picture, Path = path },
                    _ => media with { Kind = SceneMediaKind.Video, Path = path },
                },
            });
        }
    }

    /// <summary>The card's big line.</summary>
    public string SceneTitle
    {
        get => Webcam.ActiveLayout.Media?.Title ?? string.Empty;
        set => Webcam.UpdateActiveScene(s => s with { Media = (s.Media ?? new SceneMedia()) with { Title = value ?? string.Empty } });
    }

    public string? SceneSubtitle
    {
        get => Webcam.ActiveLayout.Media?.Subtitle;
        set => Webcam.UpdateActiveScene(s => s with { Media = (s.Media ?? new SceneMedia()) with { Subtitle = value } });
    }

    public bool SceneHasCard => SceneBackground == SceneBackgroundChoice.Card;

    public bool SceneHasFile => SceneBackground is SceneBackgroundChoice.Picture or SceneBackgroundChoice.Video;

    /// <summary>The picture or video's file name, or a warning when the file is gone.</summary>
    public string? SceneMediaName => Webcam.ActiveLayout.Media?.Path is { } path
        ? File.Exists(path) ? Path.GetFileName(path) : $"{Path.GetFileName(path)} (missing)"
        : null;

    /// <summary>The scene's background in the preview (a card or picture), or null.</summary>
    [ObservableProperty]
    public partial ImageSource? ScenePreviewImage { get; set; }

    /// <summary>The scene's video, which the preview plays muted on a loop, or null.</summary>
    [ObservableProperty]
    public partial string? ScenePreviewVideo { get; set; }

    [RelayCommand]
    private void ChooseSceneFile()
    {
        var path = SceneBackground == SceneBackgroundChoice.Video ? OverlaysViewModel.PickVideo() : OverlaysViewModel.PickImage();
        if (path is not null)
        {
            Webcam.UpdateActiveScene(s => s with { Media = (s.Media ?? new SceneMedia()) with { Path = path } });
        }
    }

    /// <summary>"None" and every scene, for the automation pickers.</summary>
    public ObservableCollection<SceneChoice> SceneChoices { get; } = [];

    [ObservableProperty]
    public partial SceneChoice? StartSceneChoice { get; set; }

    [ObservableProperty]
    public partial SceneChoice? EndSceneChoice { get; set; }

    /// <summary>How long the end scene is on before the stream ends by itself.</summary>
    [ObservableProperty]
    public partial int EndSceneSeconds { get; set; } = 10;

    partial void OnStartSceneChoiceChanged(SceneChoice? value) => ScheduleSave();

    partial void OnEndSceneChoiceChanged(SceneChoice? value) => ScheduleSave();

    partial void OnEndSceneSecondsChanged(int value) => ScheduleSave();

    private void RebuildSceneChoices(Guid? start, Guid? end)
    {
        var was = _loading;
        _loading = true;
        try
        {
            SceneChoices.Clear();
            SceneChoices.Add(new SceneChoice(null, "(none)"));
            foreach (var option in Webcam.LayoutOptions)
            {
                SceneChoices.Add(new SceneChoice(option.Id, option.Name));
            }

            StartSceneChoice = SceneChoices.FirstOrDefault(c => c.Id == start) ?? SceneChoices[0];
            EndSceneChoice = SceneChoices.FirstOrDefault(c => c.Id == end) ?? SceneChoices[0];
        }
        finally
        {
            _loading = was;
        }

        RebuildVerticalScenes(SelectedVerticalScene?.Id ?? _pendingVerticalSceneId);
    }

    // ---- Be right back, start and end ---------------------------------------------------------

    /// <summary>The Be right back scene is on.</summary>
    public bool IsOnBreak => Webcam.ActiveLayout.Kind == SceneKind.BeRightBack;

    /// <summary>Switches to the Be right back scene, or back to the scene that was on before it.</summary>
    [RelayCommand]
    private void ToggleBeRightBack()
    {
        var active = Webcam.ActiveLayout;
        if (IsOnBreak)
        {
            var back = _sceneBeforeBreak is { } id && Webcam.FindScene(id) is not null
                ? id
                : Webcam.Layouts.FirstOrDefault(l => l.Kind == SceneKind.Gaming && l.Orientation == active.Orientation)?.Id;
            if (back is { } target)
            {
                Webcam.SwitchTo(target);
            }

            return;
        }

        var brb = Webcam.Layouts.FirstOrDefault(l => l.Kind == SceneKind.BeRightBack && l.Orientation == active.Orientation)
            ?? Webcam.Layouts.FirstOrDefault(l => l.Kind == SceneKind.BeRightBack);
        var breakScene = brb?.Id;
        if (breakScene is null)
        {
            // A break can't wait for setting up a scene: a ready-made one, which can be edited later.
            breakScene = Webcam.AddScene(SceneKind.BeRightBack, active.Orientation, switchTo: false);
            if (breakScene is null)
            {
                WarningText = "There is no Be right back scene, and no room for another scene. Delete one and try again.";
                return;
            }

            AppendLog("Added a Be right back scene. Change its background or text on the Scene tab.");
        }

        _sceneBeforeBreak = active.Id;
        Webcam.SwitchTo(breakScene.Value);
    }

    /// <summary>True while the end scene is on and the stream is about to end by itself.</summary>
    [ObservableProperty]
    public partial bool IsEnding { get; set; }

    [ObservableProperty]
    public partial int EndingSecondsLeft { get; set; }

    /// <summary>
    /// End stream: shows the end scene first when one is chosen (and ends by itself after its time), or
    /// ends at once. Pressing it again while the end scene is on ends at once.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanStop))]
    private async Task EndStreamAsync()
    {
        if (IsEnding || !IsBroadcasting || EndSceneChoice?.Id is not { } endId || Webcam.FindScene(endId) is not { } end || State != StreamState.Live)
        {
            StopEnding();
            await EndBroadcastAsync();
            return;
        }

        Webcam.SwitchTo(endId);
        IsEnding = true;
        EndingSecondsLeft = EndSceneSeconds;
        AppendLog(string.Create(CultureInfo.InvariantCulture, $"Showing '{end.Name}'; the stream ends in {EndSceneSeconds} s. Press End stream again to end now."));
        _endingTimer ??= new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Normal, (_, _) => _ = OnEndingTickAsync(), _ui);
        _endingTimer.Start();
    }

    private async Task OnEndingTickAsync()
    {
        if (!IsEnding)
        {
            return;
        }

        EndingSecondsLeft--;
        if (EndingSecondsLeft <= 0)
        {
            StopEnding();
            await EndBroadcastAsync();
        }
    }

    private void StopEnding()
    {
        _endingTimer?.Stop();
        IsEnding = false;
        EndingSecondsLeft = 0;
    }

    /// <summary>Before going live: the start scene, if one is chosen (offline, so it never needs to ask).</summary>
    private void SwitchToStartScene()
    {
        if (StartSceneChoice?.Id is { } id && id != Webcam.ActiveLayout.Id)
        {
            Webcam.SwitchTo(id);
        }
    }

    // ---- Scene switches -----------------------------------------------------------------------

    /// <summary>
    /// The active scene changed (a switch, or its background, muted sounds or hidden overlays). The
    /// overlays and the mixer follow it, and while live the stream does at once: the game moves or hides,
    /// the scene pictures swap, and the gains change. Cameras were moved by <see cref="OnLayoutSwitchingAsync"/>.
    /// </summary>
    private void OnActiveSceneChanged(SceneLayout scene)
    {
        LoadCaptureCard(scene);
        Overlays.ApplyScene(scene, Webcam.Layouts);
        ApplySceneMutes(scene);
        RefreshScenePreview();
        foreach (var name in new[]
        {
            nameof(SceneName), nameof(SceneBackground), nameof(SceneTitle), nameof(SceneSubtitle), nameof(SceneHasCard),
            nameof(SceneHasFile), nameof(SceneMediaName), nameof(IsOnBreak),
        })
        {
            OnPropertyChanged(name);
        }

        RefreshMixerChannels();
        RefreshSceneSources();
        NotifyRecordingSummaryChanged();
        RefreshVerticalPreviewState();
        if (!IsActive || _engine is null)
        {
            return;
        }

        // A scene whose sources the running stack draws in another order needs a restack.
        if (!LiveStackFits(scene))
        {
            ScheduleLiveSourceSwitch();
        }

        _baseDirty = true;
        _ = SendBaseAsync();
        foreach (var id in _liveLayerIds.Where(id => id.StartsWith(SceneMediaPrefix, StringComparison.Ordinal)))
        {
            _pendingMoves[id] = scene.Media is not null && id == SceneMediaLayerId(scene.Id) ? new NormalizedRect(0, 0, 1, 1) : null;
        }

        // Overlays are placed on the scene's own canvas, which changes shape with a boxed scene.
        foreach (var o in Overlays.Items.Where(o => _liveLayerIds.Contains(o.LayerId)))
        {
            _pendingMoves[o.LayerId] = o.Visible ? o.PlacementOn(Webcam.CanvasWidth, Webcam.CanvasHeight) : null;
        }

        ApplyLiveContentBox(scene);
        _ = SendPendingMovesAsync();
        SendDesktopWithout();

        // What this scene has that the stream doesn't: at once. A background being edited: when it settles.
        if ((scene.Media is not null && !_liveLayerIds.Contains(SceneMediaLayerId(scene.Id)))
            || Webcam.Layers.Any(l => l.HasCamera && scene.CameraPlacements.ContainsKey(l.LayerId) && !_liveCameraIds.Contains(l.LayerId))
            || Overlays.Items.Any(o => o.Visible && BuildOverlaySource(o) is not null && !_liveLayerIds.Contains(o.LayerId)))
        {
            _ = AddMissingLayersLiveAsync();
        }
        else if (scene.Media is { } media && _liveMedia.TryGetValue(scene.Id, out var shown) && shown != media)
        {
            QueueLiveMediaUpdate();
        }
    }

    /// <summary>The game was moved, resized, trimmed, refitted, shown or hidden in the active scene.</summary>
    private void OnBaseChanged()
    {
        if (IsActive && _engine is not null)
        {
            _baseDirty = true;
            _ = SendBaseAsync();
        }
    }

    private bool _baseDirty;
    private bool _baseInFlight;

    /// <summary>Sends the game's newest placement; the positions of a drag in between are skipped (each change is 8 commands).</summary>
    private async Task SendBaseAsync()
    {
        if (_baseInFlight || _engine is null)
        {
            return;
        }

        _baseInFlight = true;
        try
        {
            while (_baseDirty)
            {
                _baseDirty = false;
                await SendCapturesAsync();
            }
        }
        finally
        {
            _baseInFlight = false;
        }
    }

    // ---- Boxed scenes ---------------------------------------------------------------------------

    /// <summary>The running stream's size, which a boxed scene is fitted into.</summary>
    private (int Width, int Height) _liveStreamSize;

    /// <summary>The box the running stream draws the scene in, or null for the whole canvas.</summary>
    private NormalizedRect? _sentContentBox;

    /// <summary><paramref name="width"/> × <paramref name="height"/> turned to <paramref name="scene"/>'s orientation.</summary>
    private static (int Width, int Height) ShapedFor(SceneLayout scene, int width, int height) =>
        scene.CanvasSize(Math.Max(width, height), Math.Min(width, height));

    /// <summary>
    /// A scene of the stream's shape fills it; one of the other orientation is boxed in it (a vertical scene
    /// on a landscape stream gets bars beside it), so switching to it needs no restart.
    /// </summary>
    private void ApplyLiveContentBox(SceneLayout scene)
    {
        if (_engine is null || !IsActive)
        {
            return;
        }

        var (width, height) = ShapedFor(scene, _liveStreamSize.Width, _liveStreamSize.Height);
        var box = LayerGeometry.ContentBox(_liveStreamSize.Width, _liveStreamSize.Height, width, height);
        if (box == _sentContentBox)
        {
            return;
        }

        _sentContentBox = box;
        _ = _engine.SetContentBoxAsync(box);
        AppendLog(box is null
            ? $"'{scene.Name}' fills the stream."
            : $"'{scene.Name}' is {(scene.Orientation == OutputOrientation.Vertical ? "vertical" : "landscape")}: it's shown in the middle of the stream, with bars {(box.Value.Width < 1 ? "beside" : "above and below")} it.");
    }

    private void RefreshScenePreview()
    {
        var media = Webcam.ActiveLayout.Media;
        ScenePreviewVideo = SceneMediaRenderer.PreviewVideo(media);
        ScenePreviewImage = ScenePreviewVideo is { } video
            ? SceneMediaRenderer.VideoStill(_engine?.Installation.Path, video, RefreshScenePreview)
            : SceneMediaRenderer.Preview(media, Webcam.CanvasWidth, Webcam.CanvasHeight);
    }

    private static string SceneMediaLayerId(Guid sceneId) => SceneMediaPrefix + sceneId.ToString("N");

    // ---- Mixer ----------------------------------------------------------------------------------

    /// <summary>The captured game's own sound has its own fader (and desktop audio leaves it out).</summary>
    [ObservableProperty]
    public partial bool SeparateGameAudio { get; set; }

    partial void OnSeparateGameAudioChanged(bool value)
    {
        RefreshMixerChannels();

        // The games' sounds are in the stream already: their fader turns them up or down live.
        foreach (var game in GameWindows())
        {
            ApplyLiveGain(GameChannel(game), GainOf(GameChannel(game)));
        }

        ScheduleSave();
        OnPropertyChanged(nameof(GameSoundOnly));
    }

    /// <summary>
    /// The stream hears only the captured game, the microphone and the alerts: the game gets its own
    /// fader, and Desktop audio, which carries every other program (a browser, Discord, notifications),
    /// is muted. Off again, Desktop audio carries everything, the game included. Works instantly while
    /// live: the game's own sound is always in the stream, silent until its fader is up.
    /// </summary>
    public bool GameSoundOnly
    {
        get => SeparateGameAudio && Mixer.Get(AudioChannels.System) is not { Muted: false };
        set
        {
            if (value == GameSoundOnly)
            {
                return;
            }

            SeparateGameAudio = value;
            if (Mixer.Get(AudioChannels.System) is { } desktop)
            {
                desktop.Muted = value;
            }

            AppendLog(value ? "Only the game's sound goes into the stream (and the microphone and alerts)." : "Desktop audio goes into the stream again.");
            OnPropertyChanged();
        }
    }

    /// <summary>
    /// Desktop audio leaves out Linkast's own sound (its web overlays have their own faders), so alerts are
    /// not heard twice. That needs Windows 10 2004 or later and the default output device.
    /// </summary>
    internal bool DesktopExcludesLinkast =>
        Environment.OSVersion.Version.Build >= 19041 && (SelectedOutputDevice is null || SelectedOutputDevice.IsDefault);

    /// <summary>Makes the mixer's channels match what goes into the stream, in a fixed order.</summary>
    private void RefreshMixerChannels()
    {
        if (Webcam is null)
        {
            return; // the constructor sets defaults before the studio exists
        }

        var wanted = new List<(string, MixerChannelKind, string)>();
        if (SystemAudioEnabled)
        {
            wanted.Add((AudioChannels.System, MixerChannelKind.Desktop, "Desktop audio"));
        }

        if (MicrophoneEnabled)
        {
            wanted.Add((AudioChannels.Microphone, MixerChannelKind.Microphone, "Microphone"));
        }

        // One fader per captured game: each scene's own, heard only while that scene is on.
        if (SeparateGameAudio)
        {
            foreach (var game in GameWindows())
            {
                wanted.Add((GameChannel(game), MixerChannelKind.Game, game.ProcessName is { } exe ? $"Game ({Path.GetFileNameWithoutExtension(exe)})" : "Game"));
            }
        }

        foreach (var app in AppAudioSources)
        {
            wanted.Add((AudioChannels.ForApp(app.Program), MixerChannelKind.App, app.Name));
        }

        foreach (var web in Overlays.Items.Where(o => o.IsWeb && o.HasUrl))
        {
            wanted.Add((AudioChannels.ForOverlay(web.LayerId), MixerChannelKind.WebOverlay, web.Name));
        }

        foreach (var scene in Webcam.Layouts.Where(l => l.Media is { Kind: SceneMediaKind.Video }))
        {
            wanted.Add((AudioChannels.ForSceneMedia(scene.Id), MixerChannelKind.SceneVideo, $"{scene.Name} video"));
        }

        // A scene's game swapped for another program: the new game keeps the old one's fader, unless it has
        // a level of its own from before. It came back at 100 % and unmuted.
        var replacedGame = Mixer.Channels.FirstOrDefault(c => c.Kind == MixerChannelKind.Game && wanted.All(w => w.Item1 != c.Key));
        Mixer.Sync(wanted, key => key switch
        {
            AudioChannels.System => (SystemAudioVolume, _mutedChannels.Contains(key)),
            AudioChannels.Microphone => (MicrophoneVolume, MicrophoneMuted),
            _ when replacedGame is not null && key.StartsWith("game_", StringComparison.Ordinal)
                && !_channelVolumes.ContainsKey(key) && !_mutedChannels.Contains(key) => InheritGameFader(key, replacedGame),
            _ => (_channelVolumes.TryGetValue(key, out var v) ? v : 100, _mutedChannels.Contains(key)),
        });

        foreach (var channel in Mixer.Channels)
        {
            channel.Note = channel.Kind == MixerChannelKind.SceneVideo ? "Plays while its scene is on" : null;
        }

        if (wanted.Count > SessionValidator.MaxAudioSources)
        {
            WarningText = $"At most {SessionValidator.MaxAudioSources} audio sources can be used at once ({wanted.Count} configured). Turn off a sound on the Audio tab.";
        }
        else if (WarningText?.StartsWith("At most", StringComparison.Ordinal) == true)
        {
            WarningText = null;
        }

        ApplySceneMutes(Webcam.ActiveLayout);
        UpdateStreamMeters();
        SendDesktopWithout();
        OnPropertyChanged(nameof(AppAudioHeardTwice));
    }

    /// <summary>The new game's fader starts where the replaced one was, and is remembered as its own.</summary>
    private (double Volume, bool Muted) InheritGameFader(string key, MixerChannelViewModel replaced)
    {
        _channelVolumes[key] = replaced.Volume;
        if (replaced.Muted)
        {
            _mutedChannels.Add(key);
        }

        ScheduleSave();
        return (replaced.Volume, replaced.Muted);
    }

    private void ApplySceneMutes(SceneLayout scene)
    {
        _applyingSceneMutes = true;
        try
        {
            foreach (var channel in Mixer.Channels)
            {
                // "game" in older scenes silences every game.
                channel.SceneMuted = scene.Mutes(channel.Key) || (channel.Kind == MixerChannelKind.Game && scene.Mutes(AudioChannels.Game));
                channel.InActiveScene = channel.Kind switch
                {
                    MixerChannelKind.SceneVideo => channel.Key == AudioChannels.ForSceneMedia(scene.Id),
                    MixerChannelKind.Game => channel.Key == ActiveGameChannel,
                    _ => true,
                };
            }

            OnPropertyChanged(nameof(ActiveSceneName));
        }
        finally
        {
            _applyingSceneMutes = false;
        }

        ApplyAllLiveGains();
    }

    /// <summary>A channel's scene mute was ticked in the scene settings: it belongs to the active scene.</summary>
    private void OnChannelSceneMuteToggled(MixerChannelViewModel channel) =>
        Webcam.UpdateActiveScene(s => s with
        {
            MutedChannels = channel.SceneMuted ? [.. s.MutedChannels, channel.Key] : [.. s.MutedChannels.Where(c => c != channel.Key)],
        });

    private void OnMixerChannelChanged(MixerChannelViewModel channel)
    {
        switch (channel.Key)
        {
            case AudioChannels.System:
                SystemAudioVolume = channel.Volume;
                SetMuted(channel.Key, channel.Muted);
                break;
            case AudioChannels.Microphone:
                MicrophoneVolume = channel.Volume;
                MicrophoneMuted = channel.Muted;
                break;
            default:
                _channelVolumes[channel.Key] = channel.Volume;
                SetMuted(channel.Key, channel.Muted);
                break;
        }

        ApplyLiveGain(channel.Key, GainOf(channel.Key));
        ScheduleSave();
        if (channel.Key == AudioChannels.System)
        {
            OnPropertyChanged(nameof(GameSoundOnly));
            OnPropertyChanged(nameof(AppAudioHeardTwice));
        }

        void SetMuted(string key, bool muted)
        {
            if (muted)
            {
                _mutedChannels.Add(key);
            }
            else
            {
                _mutedChannels.Remove(key);
            }
        }
    }

    /// <summary>
    /// The gain of a channel in the stream now: its fader and mute, the active scene's mute, and for a
    /// scene's video, whether that scene is on.
    /// </summary>
    private double GainOf(string key)
    {
        if (key.StartsWith("scene_", StringComparison.Ordinal) && AudioChannels.ForSceneMedia(Webcam.ActiveLayout.Id) != key)
        {
            return 0;
        }

        // A game is heard only with its own fader (Desktop audio carries it otherwise), and only in the
        // scene that captures it.
        if (key.StartsWith("game_", StringComparison.Ordinal)
            && (!SeparateGameAudio || key != ActiveGameChannel || Webcam.ActiveLayout.Mutes(AudioChannels.Game)))
        {
            return 0;
        }

        if (Mixer.Get(key) is { } channel)
        {
            return channel.Gain;
        }

        // No fader yet (a game picked while live has none until the switch is applied): its saved level,
        // not 100 %.
        return key switch
        {
            AudioChannels.System => SystemAudioVolume / 100.0,
            AudioChannels.Microphone => MicrophoneMuted ? 0 : MicrophoneVolume / 100.0,
            _ when _mutedChannels.Contains(key) => 0,
            _ => _channelVolumes.TryGetValue(key, out var volume) ? volume / 100.0 : 1,
        };
    }

    private void ApplyAllLiveGains()
    {
        foreach (var channel in Mixer.Channels)
        {
            ApplyLiveGain(channel.Key, GainOf(channel.Key));
        }
    }

    /// <summary>Meters every channel that has a meter while the Stream page is on screen.</summary>
    private void UpdateStreamMeters()
    {
        var wanted = IsStreamPageVisible ? Mixer.Channels.Where(c => c.HasMeter).ToList() : [];
        foreach (var key in _channelMeters.Keys.Where(k => wanted.All(c => c.Key != k)).ToList())
        {
            _channelMeters[key].Monitor.Stop();
            _channelMeters.Remove(key);
        }

        foreach (var channel in wanted)
        {
            if (!_channelMeters.TryGetValue(channel.Key, out var meter))
            {
                var bus = new AudioLevelBus();
                meter = (bus, new AudioLevelMonitor(_audioHub, bus, loopback: channel.Kind == MixerChannelKind.Desktop));
                _channelMeters[channel.Key] = meter;
            }

            string? waiting = null;
            switch (channel.Kind)
            {
                case MixerChannelKind.Desktop when DesktopWithoutPrograms() is { Count: > 0 } without:
                    meter.Monitor.StartDesktopWithout(without);
                    break;
                case MixerChannelKind.Desktop when DesktopExcludesLinkast:
                    meter.Monitor.StartProcess((uint)Environment.ProcessId, include: false);
                    break;
                case MixerChannelKind.Desktop:
                    meter.Monitor.Start(SelectedOutputDevice?.Id);
                    break;
                case MixerChannelKind.Microphone:
                    meter.Monitor.Start(SelectedInputDevice?.Id);
                    break;
                case MixerChannelKind.Game when GameWindows().FirstOrDefault(w => GameChannel(w) == channel.Key) is { } game:
                    meter.Monitor.StartProcess(game.ProcessId, include: true);
                    break;
                case MixerChannelKind.WebOverlay when OverlayProcessId(channel.Key) is { } pid:
                    meter.Monitor.StartProcess(pid, include: true);
                    break;
                case MixerChannelKind.App when AppAudioSources.FirstOrDefault(a => AudioChannels.ForApp(a.Program) == channel.Key) is { } app:
                    if (ProgramProcesses.FindRoot(app.Program) is { } appPid)
                    {
                        meter.Monitor.StartProcess(appPid, include: true);
                    }
                    else
                    {
                        // Not running (yet): no meter for now. A meter on a process that has ended stays silent.
                        meter.Monitor.Stop();
                        waiting = $"{app.Name} isn't running. Its level shows once it starts.";
                    }

                    break;
                default:
                    // A game or overlay page that isn't running: its old process (if any) is gone.
                    meter.Monitor.Stop();
                    break;
            }

            channel.Note = meter.Monitor.Problem ?? waiting;
        }

        _meterTimer.IsEnabled = wanted.Count > 0;
    }

    private int _meterTicks;

    private void ReadStreamMeters()
    {
        // A program's meter follows its process: an app or game started (or restarted) after the meters
        // were set up had no meter, or one on its old, silent process, until something else refreshed them.
        if (++_meterTicks % 15 == 0)
        {
            UpdateStreamMeters();
        }

        // After the fader and mutes: the meters show what viewers hear.
        foreach (var channel in Mixer.Channels)
        {
            channel.Level = _channelMeters.TryGetValue(channel.Key, out var m) && m.Bus.Active
                ? MixerChannelViewModel.StreamLevel(m.Bus.Meter.LevelDb, (channel.Key == _soundTestChannel ? 1 : GainOf(channel.Key)) * InputGain(channel.Key)) * 100
                : 0;
        }
    }

    /// <summary>The browser process of the web overlay behind a mixer channel, once its page is running.</summary>
    private uint? OverlayProcessId(string channelKey) =>
        Overlays.Items.FirstOrDefault(o => o.IsWeb && AudioChannels.ForOverlay(o.LayerId) == channelKey) is { } web
        && _webOverlays.Get(web.LayerId)?.ProcessId is > 0 and var pid ? pid : null;

    /// <summary>The scene whose sounds the Audio tab shows.</summary>
    public string ActiveSceneName => Webcam?.ActiveLayout.Name ?? string.Empty;

    /// <summary>How long a channel's level is watched after its test sound starts (the chime lasts about 1.3 s).</summary>
    private static readonly TimeSpan TestSoundWatch = TimeSpan.FromSeconds(2.5);

    /// <summary>
    /// Plays a web overlay's test sound and reports how loud it is in the stream: its loudest level,
    /// after the fader and any mute. While live, viewers hear it too, like a real alert.
    /// </summary>
    private async Task TestChannelSoundAsync(MixerChannelViewModel channel)
    {
        if (channel.IsTesting || Overlays.Items.FirstOrDefault(o => o.IsWeb && AudioChannels.ForOverlay(o.LayerId) == channel.Key) is not { } web)
        {
            return;
        }

        var gain = GainOf(channel.Key);
        if (gain <= 0)
        {
            channel.TestResult = "Muted, so neither you nor your viewers hear it. Unmute it to test.";
            return;
        }

        channel.IsTesting = true;
        channel.TestResult = "Playing…";
        try
        {
            // The page only runs while it is needed; start it for the test.
            await EnsureWebOverlaysAsync();
            if (_webOverlays.Get(web.LayerId) is not { } page)
            {
                channel.TestResult = "The page isn't running yet. Check its link on the Overlays tab.";
                return;
            }

            // The chime plays at the fader's level, so the user hears what viewers hear. While live the
            // stream takes this channel at 100 % until the chime is over, or viewers would get the fader twice.
            _soundTestChannel = channel.Key;
            if (_engine is { } engine && IsActive)
            {
                NoteLiveGain(channel.Key, 1);
                await engine.SetGainAsync(channel.Key, 1);
            }

            UpdateStreamMeters();
            await page.PlayTestSoundAsync(gain);
            var peak = double.NegativeInfinity;
            var clock = System.Diagnostics.Stopwatch.StartNew();
            while (clock.Elapsed < TestSoundWatch)
            {
                await Task.Delay(50);
                if (_channelMeters.TryGetValue(channel.Key, out var meter) && meter.Bus.Active)
                {
                    peak = Math.Max(peak, meter.Bus.Meter.LevelDb);
                }
            }

            channel.TestResult = DescribeTestLevel(peak, gain);
            AppendLog($"Test sound for '{web.Name}': {channel.TestResult}");
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            channel.TestResult = "The test sound could not play: " + ex.Message;
        }
        finally
        {
            channel.IsTesting = false;
            if (_soundTestChannel == channel.Key)
            {
                _soundTestChannel = null;
                ApplyLiveGain(channel.Key, GainOf(channel.Key)); // the fader as it is now, moved during the test or not
            }
        }
    }

    /// <summary>The web overlay channel whose test chime is playing: the stream holds it at 100 % meanwhile.</summary>
    private string? _soundTestChannel;

    /// <summary>
    /// Words for a test's loudest level. The chime played at the fader's <paramref name="gain"/>, so its
    /// level is already what the stream gets.
    /// </summary>
    public static string DescribeTestLevel(double peakDb, double gain)
    {
        // Judged before the fader: a very low fader is quiet, not missing.
        if (peakDb - (20 * Math.Log10(gain)) <= -55)
        {
            return "Not heard. Is the overlay's sound muted in Windows' volume mixer?";
        }

        var advice = peakDb > -3 ? " Too loud: turn it down." : peakDb < -24 ? " Quiet: turn it up." : string.Empty;
        return string.Create(CultureInfo.InvariantCulture, $"{peakDb:0} dB in the stream.{advice}");
    }

    // ---- What a new stream contains -------------------------------------------------------------

    /// <summary>The sounds of a new stream, one per mixer channel, each at its gain now.</summary>
    private List<AudioSourceSpec> BuildAudioSources()
    {
        var audio = new List<AudioSourceSpec>();
        if (SystemAudioEnabled)
        {
            audio.Add(new SystemAudioSource(SelectedOutputDevice?.Id, SelectedOutputDevice?.Name ?? "Default output")
            {
                Gain = GainOf(AudioChannels.System),
                ExcludeProcessId = DesktopExcludesLinkast ? (uint)Environment.ProcessId : null,
            });
        }

        if (MicrophoneEnabled)
        {
            audio.Add(new MicrophoneSource(SelectedInputDevice?.Id, SelectedInputDevice?.Name ?? "Default microphone")
            {
                Gain = GainOf(AudioChannels.Microphone),
                NoiseSuppression = MicrophoneNoiseSuppression,
                NoiseRemoval = MicrophoneNoiseRemoval,
                BoostDb = MicrophoneBoostDb,
            });
        }

        // Each captured game's own sound is always in the stream, silent while it has no fader, so "Only the
        // game's sound" and the game's fader work live. Adding it then restarted the stream, and the server
        // refused the quick reconnect for half a minute (tester, 1.0.4). Optional: a game whose sound can't
        // be captured (Windows 10 before 2004, some anti-cheat) doesn't stop the stream.
        if (Environment.OSVersion.Version.Build >= 19041)
        {
            foreach (var game in GameWindows())
            {
                var channel = GameChannel(game);
                // Followed by program: a game that restarts (a new process) is heard again. Before, its
                // fader stayed silent for the rest of the stream.
                audio.Add(new ProcessAudioSource(game.ProcessId, game.ProcessName ?? "Game")
                {
                    Channel = channel,
                    Gain = GainOf(channel),
                    Optional = true,
                    ProgramName = Core.Settings.SettingsSerializer.IsProgramFile(game.ProcessName) ? game.ProcessName : null,
                });
            }
        }

        audio.AddRange(AppAudioSpecs());

        foreach (var web in Overlays.Items.Where(o => o.IsWeb && o.HasUrl))
        {
            var channel = AudioChannels.ForOverlay(web.LayerId);
            if (OverlayProcessId(channel) is { } pid)
            {
                audio.Add(new ProcessAudioSource(pid, web.Name) { Channel = channel, Gain = GainOf(channel) });
            }
        }

        return audio;
    }

    /// <summary>
    /// Every camera any scene of this orientation shows: in its place in the active scene, or hidden (in its
    /// place in the first scene that shows it), so a scene switch can bring it in without a restart.
    /// </summary>
    private List<CameraLayerBinding> BuildCameraBindings(IReadOnlyList<SceneLayout> scenes, SceneLayout active)
    {
        var cameras = new List<CameraLayerBinding>();
        foreach (var layer in Webcam.Layers.Where(l => l.HasCamera))
        {
            if (active.CameraPlacements.TryGetValue(layer.LayerId, out var here))
            {
                cameras.Add(new CameraLayerBinding(layer.Layer, here) { Crop = layer.Crop });
            }
            else if (scenes.Select(s => s.CameraPlacements.TryGetValue(layer.LayerId, out var p) ? p : (NormalizedRect?)null).FirstOrDefault(p => p is not null) is { } elsewhere)
            {
                cameras.Add(new CameraLayerBinding(layer.Layer, elsewhere, StartHidden: true) { Crop = layer.Crop });
            }
        }

        return cameras;
    }

    /// <summary>The backgrounds of every scene of this orientation; only the active scene's shows, and only its video is heard.</summary>
    private List<MediaLayerBinding> BuildSceneMedia(IReadOnlyList<SceneLayout> scenes, SceneLayout active, int canvasWidth, int canvasHeight)
    {
        var media = new List<MediaLayerBinding>();
        foreach (var scene in scenes)
        {
            // Each scene's card is drawn in its own shape (a vertical scene's is tall, for its box).
            var (width, height) = ShapedFor(scene, canvasWidth, canvasHeight);
            if (SceneMediaRenderer.StreamFile(scene, width, height) is not { } file)
            {
                continue;
            }

            var channel = file.IsVideo ? AudioChannels.ForSceneMedia(scene.Id) : null;
            media.Add(new MediaLayerBinding(
                SceneMediaLayerId(scene.Id),
                file.Path,
                file.IsVideo,
                StartHidden: scene.Id != active.Id,
                channel,
                channel is null || scene.Id != active.Id ? 0 : GainOf(channel)));
        }

        return media;
    }

    /// <summary>Starts the pages of the web overlays before a stream, so their sound can be captured from their browsers.</summary>
    private async Task EnsureWebOverlaysAsync()
    {
        foreach (var web in Overlays.Items.Where(o => o.IsWeb && o.HasUrl))
        {
            (await _webOverlays.EnsureAsync(web.LayerId, web.Url!, web.PageWidth, web.PageHeight))?.SetCss(web.CustomCss);
        }
    }

    /// <summary>After scenes and overlays were loaded (start-up, OBS import): the overlays, pickers and mixer follow the active scene.</summary>
    private void ScenesLoaded()
    {
        AdoptOrphanOverlays();
        RebuildSceneChoices(_pendingSceneChoices.Start, _pendingSceneChoices.End);
        OnActiveSceneChanged(Webcam.ActiveLayout);
    }

    /// <summary>Wires the scene and mixer events. Called once from the constructor.</summary>
    private void AttachScenesAndMixer()
    {
        Webcam.ActiveSceneChanged += (_, scene) => OnActiveSceneChanged(scene);
        Webcam.LayoutOptions.CollectionChanged += (_, _) => RebuildSceneChoices(StartSceneChoice?.Id, EndSceneChoice?.Id);
        Overlays.VisibilityChanged += (_, item) => OnOverlayVisibilityChanged(item);
        Overlays.SceneSetupChanged += (_, item) => OnOverlaySceneSetupChanged(item);
        Overlays.CopyRequested += (_, choice) => OnOverlayCopyRequested(choice);
        Overlays.RemoveRequested += (_, item) => OnOverlayRemoveRequested(item);
        Overlays.ItemsChanged += (_, _) => RefreshMixerChannels();
        Overlays.Items.CollectionChanged += (_, _) => RefreshSceneSources();
        Webcam.Layers.CollectionChanged += (_, _) => RefreshSceneSources();
        Mixer.ChannelChanged += (_, channel) => OnMixerChannelChanged(channel);
        Mixer.TestRequested += (_, channel) => _ = TestChannelSoundAsync(channel);
        Mixer.Channels.CollectionChanged += (_, e) =>
        {
            foreach (var channel in e.NewItems?.OfType<MixerChannelViewModel>() ?? [])
            {
                channel.PropertyChanged += (_, p) =>
                {
                    if (p.PropertyName == nameof(MixerChannelViewModel.SceneMuted) && !_applyingSceneMutes)
                    {
                        OnChannelSceneMuteToggled(channel);
                        ApplyLiveGain(channel.Key, GainOf(channel.Key));
                    }
                };
            }
        };
    }
}
