// SPDX-License-Identifier: GPL-3.0-or-later
using System.Windows.Threading;
using Linkast.Core;
using Linkast.Core.Camera;

namespace Linkast.App.ViewModels;

/// <summary>
/// What is set up while a stream runs joins it at once: a scene added now, its background, a new overlay, a
/// camera switched on, and what a vertical recording needs. Nothing restarts.
/// </summary>
public sealed partial class MainViewModel
{
    /// <summary>The background each scene has in the running stream, to notice a changed one.</summary>
    private readonly Dictionary<Guid, SceneMedia> _liveMedia = [];

    private DispatcherTimer? _liveMediaTimer;
    private bool _addingLayers;
    private bool _addLayersAgain;

    /// <summary>A background is being edited (each letter of a card's title): the stream gets it once that settles.</summary>
    private void QueueLiveMediaUpdate()
    {
        _liveMediaTimer ??= new DispatcherTimer(
            TimeSpan.FromMilliseconds(400),
            DispatcherPriority.Background,
            (_, _) =>
            {
                _liveMediaTimer!.Stop();
                _ = AddMissingLayersLiveAsync();
            },
            _ui);
        _liveMediaTimer.Stop();
        _liveMediaTimer.Start();
    }

    private void RememberLiveMedia()
    {
        _liveMedia.Clear();
        foreach (var scene in Webcam.Layouts)
        {
            if (scene.Media is { } media && _liveLayerIds.Contains(SceneMediaLayerId(scene.Id)))
            {
                _liveMedia[scene.Id] = media;
            }
        }
    }

    /// <summary>Adds everything the scenes have now that the running stream does not, and swaps changed backgrounds.</summary>
    private async Task AddMissingLayersLiveAsync()
    {
        if (_engine is null || !IsActive || State == StreamState.Stopping)
        {
            return;
        }

        if (_addingLayers)
        {
            _addLayersAgain = true;
            return;
        }

        _addingLayers = true;
        try
        {
            do
            {
                _addLayersAgain = false;
                await EnsureWebOverlaysAsync(); // a new overlay's page runs before its sound is taken
                if (!IsActive || State == StreamState.Stopping)
                {
                    return;
                }

                AddMissingLayersNow();
            }
            while (_addLayersAgain);
        }
        finally
        {
            _addingLayers = false;
        }
    }

    private void AddMissingLayersNow()
    {
        var active = Webcam.ActiveLayout;
        var scenes = StreamScenes(active).ToList();
        var (width, height) = _liveStreamSize;
        var (sceneWidth, sceneHeight) = ShapedFor(active, width, height);
        var cameras = BuildCameraBindings(scenes, active);
        var overlays = Overlays.Bindings(sceneWidth, sceneHeight).ToList();
        var media = BuildSceneMedia(scenes, active, width, height);
        if (_liveVerticalSceneId is { } verticalId && Webcam.FindScene(verticalId) is { } vertical)
        {
            AppendVerticalSources(vertical, _liveVerticalSize.Width, _liveVerticalSize.Height, cameras, overlays, media);
        }

        var changed = scenes
            .Where(s => s.Media is { } now && _liveMedia.TryGetValue(s.Id, out var was) && was != now)
            .Select(s => SceneMediaLayerId(s.Id))
            .ToHashSet(StringComparer.Ordinal);
        var newCameras = cameras.Where(c => !_liveLayerIds.Contains(c.Layer.LayerId)).ToList();
        var newOverlays = overlays.Where(o => !_liveLayerIds.Contains(o.LayerId)).ToList();
        var newMedia = media.Where(m => !_liveLayerIds.Contains(m.LayerId) || changed.Contains(m.LayerId)).ToList();
        if (newCameras.Count + newOverlays.Count + newMedia.Count > 0 && _engine!.AddLayers(newCameras, newOverlays, newMedia, changed))
        {
            _liveCameraIds.UnionWith(newCameras.Select(c => c.Layer.LayerId));
            _liveLayerIds.UnionWith(newCameras.Select(c => c.Layer.LayerId));
            _liveLayerIds.UnionWith(newOverlays.Select(o => o.LayerId));
            _liveLayerIds.UnionWith(newMedia.Select(m => m.LayerId));
            RememberLiveMedia();
            foreach (var o in newOverlays)
            {
                AppendLog($"\"{Overlays.Items.FirstOrDefault(i => i.LayerId == o.LayerId)?.Name ?? "The overlay"}\" is in the stream now.");
            }

            var stack = BuildStack(active);
            _engine.SetStack(stack);
            _liveStack = stack;
        }

        // Games and sounds that came with them.
        var captures = BuildCaptures(active, _liveVerticalSceneId);
        var audio = BuildAudioSources();
        if (!captures.Select(c => c.Key).SequenceEqual(_liveCaptures.Select(c => c.Key)) || !SameSounds(audio, _liveAudio))
        {
            var stack = BuildStack(active);
            if (_engine!.ReplaceSources(captures, audio, stack))
            {
                (_liveCaptures, _liveAudio, _liveStack) = (captures, audio, stack);
            }
        }

        foreach (var channel in newMedia.Select(m => m.AudioChannel).OfType<string>())
        {
            ApplyLiveGain(channel, GainOf(channel));
        }

        UpdateVerticalLiveSourceNote();
    }

    // ---- Desktop audio without the apps on their own fader ----------------------------------------

    private IReadOnlyList<string> _sentDesktopWithout = [];
    private Task _desktopSend = Task.CompletedTask;

    /// <summary>
    /// The programs Desktop audio leaves out because they are mixed on their own fader: each app added on the
    /// Audio tab, and the active scene's game while it has one. None when Windows can't (an older Windows, or an
    /// output device chosen by hand).
    /// </summary>
    private IReadOnlyList<string> DesktopWithoutPrograms()
    {
        if (!SystemAudioEnabled || !DesktopExcludesLinkast || Webcam is null)
        {
            return [];
        }

        var programs = AppAudioSources.Select(a => a.Program);
        if (SeparateGameAudio && Resolve(CaptureOf(Webcam.ActiveLayout)) is { Window.ProcessName: { } game }
            && Core.Settings.SettingsSerializer.IsProgramFile(game))
        {
            programs = programs.Append(game);
        }

        return [.. programs.Distinct(StringComparer.OrdinalIgnoreCase)];
    }

    private void SendDesktopWithout()
    {
        var programs = DesktopWithoutPrograms();
        if (_engine is not { } engine || !IsActive || programs.SequenceEqual(_sentDesktopWithout, StringComparer.OrdinalIgnoreCase))
        {
            return;
        }

        // Off the UI thread, as opening a capture takes a moment, and one after the other, so the newest counts.
        _sentDesktopWithout = programs;
        _desktopSend = _desktopSend.ContinueWith(_ => engine.SetDesktopWithoutAsync(programs), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default).Unwrap();
    }
}
