// SPDX-License-Identifier: GPL-3.0-or-later
using System.IO;
using System.Windows;
using Linkast.App.Services;
using Linkast.App.ViewModels;
using Linkast.Core;
using Linkast.Core.Audio;
using Linkast.Core.Camera;
using Linkast.Core.Settings;
using Linkast.Platform.Windows.Audio;
using Linkast.Platform.Windows.Camera;
using Microsoft.Extensions.Logging.Abstractions;

namespace Linkast.App.Tests;

public sealed class DestinationMemoryTests : IDisposable
{
    private readonly string _dir;
    private readonly string _settingsPath;
    private readonly string _secretsPath;

    public DestinationMemoryTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "linkast-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _settingsPath = Path.Combine(_dir, "settings.json");
        _secretsPath = Path.Combine(_dir, "secrets.dat");

        if (Application.Current is null)
        {
            _ = new Application();
        }
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_dir))
            {
                Directory.Delete(_dir, recursive: true);
            }
        }
        catch (IOException)
        {
        }
    }

    private sealed class DummyTransport : IOutputTransport
    {
        public Task<IOutputLease> OpenAsync(Destination destination, NetworkSelection network, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class DummyAudioProvider : IAudioInputProvider
    {
        public bool CanOpen(AudioSourceSpec source) => false;
        public IAudioInput Open(AudioSourceSpec source) => throw new NotSupportedException();
    }

    private sealed class MockCameraService : ICameraService, IDisposable
    {
        public readonly MockCameraFeed Feed = new(new CameraDevice("mock-cam", "Mock Camera"));
        public event EventHandler? DevicesChanged { add { } remove { } }
        public Task<IReadOnlyList<CameraDevice>> ListAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<CameraDevice>>([new CameraDevice("mock-cam", "Mock Camera")]);
        public Task<IReadOnlyList<CameraFormat>> GetFormatsAsync(string deviceId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<CameraFormat>>([]);
        public ICameraFeed Open(CameraDevice device, CameraFormatRequest format) => Feed;
        public void Dispose() => Feed.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    private sealed class MockCameraFeed(CameraDevice device) : ICameraFeed
    {
        public CameraDevice Device => device;
        public CameraState State => CameraState.Running;
        public StreamError? LastError => null;
        public CameraFormat? ActiveFormat => new(640, 480, 30, 1, "MJPG");
        public double MeasuredFps => 30.0;
        public LatestFrameExchange Frames { get; } = new();
        public event EventHandler? StateChanged { add { } remove { } }
        public IReadOnlyList<HardwareControlInfo> HardwareControls => [];
        public Task<bool> SetHardwareControlAsync(HardwareControl control, double? value) => Task.FromResult(true);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class DummySegmentationService : ISegmentationService
    {
        public ISegmentationSubscription Subscribe(CameraDevice device, CameraFormatRequest format, SegmentationQuality quality, bool preferGpu) =>
            throw new NotSupportedException();
    }

    private sealed class DummyFramingService : IFramingService
    {
        public IFramingSubscription Subscribe(CameraDevice device, CameraFormatRequest format, string layerId, FramingSettings settings) =>
            throw new NotSupportedException();
    }

    private sealed class DummyLayerProvider : IVideoLayerInputProvider
    {
        public IVideoLayerInput Open(LiveCameraLayer layer, int width, int height, int frameRate) =>
            throw new NotSupportedException();
    }

    private sealed class DummyOverlayProvider : IOverlayInputProvider
    {
        public IVideoLayerInput Open(OverlayLayerBinding overlay, int width, int height, int maxFrameRate) =>
            throw new NotSupportedException();
    }

    private (MainViewModel Vm, JsonSettingsStore Settings, DpapiSecretStore Secrets) CreateApp()
    {
        var loggerFactory = NullLoggerFactory.Instance;
        var settingsStore = new JsonSettingsStore(NullLogger<JsonSettingsStore>.Instance, _settingsPath);
        var secrets = new DpapiSecretStore(_secretsPath);
        var transport = new DummyTransport();
        var audioHub = new AudioCaptureHub();
        var audioLevels = new AudioLevelBus();
        var audioProvider = new DummyAudioProvider();
        var cameras = new MockCameraService();
        var segmentation = new DummySegmentationService();
        var bgImages = new BackgroundImageCache();
        var framing = new DummyFramingService();
        var layerProvider = new DummyLayerProvider();
        var overlayProvider = new DummyOverlayProvider();
        var webOverlays = new WebOverlayHost();
        var updates = new UpdateService(NullLogger<UpdateService>.Instance);

        var vm = new MainViewModel(
            transport,
            audioProvider,
            cameras,
            segmentation,
            bgImages,
            framing,
            audioHub,
            audioLevels,
            layerProvider,
            overlayProvider,
            settingsStore,
            secrets,
            webOverlays,
            updates,
            loggerFactory);

        return (vm, settingsStore, secrets);
    }

    [Fact]
    public async Task Destination_tabs_remember_own_values_when_switching()
    {
        var (vm, _, _) = CreateApp();
        await vm.InitializeAsync();

        // 1. Enter Kick key K
        vm.SelectedPlatform = StreamPlatforms.Get(StreamPlatform.Kick);
        vm.StreamKey = new Secret("KickKey123");
        var kickServer = StreamPlatforms.Get(StreamPlatform.Kick).Server;
        Assert.Equal(kickServer, vm.ServerUrl);
        Assert.Equal("KickKey123", vm.StreamKey.Reveal());

        // Switch to Custom, enter URL U and key C
        vm.SelectedPlatform = StreamPlatforms.Get(StreamPlatform.Custom);
        vm.ServerUrl = "rtmp://custom.example.com/live";
        vm.StreamKey = new Secret("CustomKey456");
        Assert.Equal("rtmp://custom.example.com/live", vm.ServerUrl);
        Assert.Equal("CustomKey456", vm.StreamKey.Reveal());

        // Switch back to Kick -> key K and Kick server shown
        vm.SelectedPlatform = StreamPlatforms.Get(StreamPlatform.Kick);
        Assert.Equal(kickServer, vm.ServerUrl);
        Assert.Equal("KickKey123", vm.StreamKey.Reveal());

        // Switch back to Custom -> U and C shown
        vm.SelectedPlatform = StreamPlatforms.Get(StreamPlatform.Custom);
        Assert.Equal("rtmp://custom.example.com/live", vm.ServerUrl);
        Assert.Equal("CustomKey456", vm.StreamKey.Reveal());
    }

    [Fact]
    public async Task Restart_preserves_both_destinations_and_last_used_active_tab()
    {
        var (vm1, settingsStore, secrets) = CreateApp();
        await vm1.InitializeAsync();

        vm1.SelectedPlatform = StreamPlatforms.Get(StreamPlatform.Kick);
        vm1.StreamKey = new Secret("KickKey123");

        vm1.SelectedPlatform = StreamPlatforms.Get(StreamPlatform.Custom);
        vm1.ServerUrl = "rtmp://custom.example.com/live";
        vm1.StreamKey = new Secret("CustomKey456");

        // Save current settings (simulating shutdown)
        settingsStore.Save(vm1.CurrentSettings());

        // 2. Restart (new VM from the same stores)
        var (vm2, _, _) = CreateApp();
        await vm2.InitializeAsync();

        // The active tab is Custom (the last one used)
        Assert.Equal(StreamPlatform.Custom, vm2.SelectedPlatform.Platform);
        Assert.Equal("rtmp://custom.example.com/live", vm2.ServerUrl);
        Assert.Equal("CustomKey456", vm2.StreamKey.Reveal());

        // Switch to Kick -> still has Kick key and server
        vm2.SelectedPlatform = StreamPlatforms.Get(StreamPlatform.Kick);
        Assert.Equal(StreamPlatforms.Get(StreamPlatform.Kick).Server, vm2.ServerUrl);
        Assert.Equal("KickKey123", vm2.StreamKey.Reveal());
    }

    [Fact]
    public async Task Migration_copies_legacy_streamKey_to_saved_active_platform_and_removes_old()
    {
        var (vm, settingsStore, secrets) = CreateApp();

        // 3. Migration: only legacy destination.streamKey + Platform=Kick
        secrets.Set(DpapiSecretStore.StreamKeyName, new Secret("LegacySecret999"));
        settingsStore.Save(new LinkastSettings
        {
            Stream = new StreamSettings
            {
                Platform = StreamPlatform.Kick,
                ServerUrl = StreamPlatforms.Get(StreamPlatform.Kick).Server!,
            },
        });

        await vm.InitializeAsync();

        Assert.Equal(StreamPlatform.Kick, vm.SelectedPlatform.Platform);
        Assert.Equal("LegacySecret999", vm.StreamKey.Reveal());
        Assert.Null(secrets.Get(DpapiSecretStore.StreamKeyName));
        Assert.Equal("LegacySecret999", secrets.Get(DpapiSecretStore.StreamKeyNameFor(StreamPlatform.Kick))?.Reveal());
    }

    [Fact]
    public async Task Redactor_masks_keys_of_inactive_platforms()
    {
        var (vm, _, _) = CreateApp();
        await vm.InitializeAsync();

        vm.SelectedPlatform = StreamPlatforms.Get(StreamPlatform.Custom);
        vm.StreamKey = new Secret("CustomKeySecret");

        vm.SelectedPlatform = StreamPlatforms.Get(StreamPlatform.Kick);
        vm.StreamKey = new Secret("KickKeySecret");

        // Active is Kick; Custom is inactive
        Assert.Equal(StreamPlatform.Kick, vm.SelectedPlatform.Platform);

        var logMessage = "Publishing to stream with CustomKeySecret and KickKeySecret";
        var redacted = Redactor.Shared.Redact(logMessage);

        Assert.DoesNotContain("CustomKeySecret", redacted);
        Assert.DoesNotContain("KickKeySecret", redacted);
    }
    [Fact]
    public async Task Kick_keeps_the_users_own_ingest_address_but_other_presets_stay_fixed()
    {
        var (vm, settingsStore, _) = CreateApp();
        await vm.InitializeAsync();

        const string mine = "rtmps://abc123def456.global-contribute.live-video.net/app";
        vm.SelectedPlatform = StreamPlatforms.Get(StreamPlatform.Kick);
        Assert.True(vm.IsServerEditable);
        vm.ServerUrl = mine;

        vm.SelectedPlatform = StreamPlatforms.Get(StreamPlatform.Twitch);
        Assert.True(vm.IsFixedPreset);
        Assert.Equal(StreamPlatforms.Get(StreamPlatform.Twitch).Server, vm.ServerUrl);

        vm.SelectedPlatform = StreamPlatforms.Get(StreamPlatform.Kick);
        Assert.Equal(mine, vm.ServerUrl);

        // Still there after a restart.
        settingsStore.Save(vm.CurrentSettings());
        var (vm2, _, _) = CreateApp();
        await vm2.InitializeAsync();
        Assert.Equal(StreamPlatform.Kick, vm2.SelectedPlatform.Platform);
        Assert.Equal(mine, vm2.ServerUrl);
    }

    [Fact]
    public async Task Apps_open_at_the_start_get_no_fader_and_untouched_automatic_ones_are_not_saved()
    {
        var (vm1, settingsStore, _) = CreateApp();
        await vm1.InitializeAsync();
        settingsStore.Save(vm1.CurrentSettings() with { Stream = vm1.CurrentSettings().Stream with { AddAppFadersAutomatically = true } });

        var (vm2, _, _) = CreateApp();
        await vm2.InitializeAsync();
        Assert.True(vm2.AddAppFadersAutomatically);
        var discord = new AppAudioChoice("Discord.exe", "Discord", PlayingNow: true);
        var spotify = new AppAudioChoice("Spotify.exe", "Spotify", PlayingNow: true);
        var vlc = new AppAudioChoice("vlc.exe", "VLC", PlayingNow: true);

        vm2.AddNewApps([discord]); // the first look after the start
        Assert.Empty(vm2.AppAudioSources);

        vm2.AddNewApps([discord, spotify, vlc]);
        Assert.Equal(["Spotify.exe", "vlc.exe"], vm2.AppAudioSources.Select(a => a.Program));

        vm2.Mixer.Get(AudioChannels.ForApp("vlc.exe"))!.Volume = 40;
        Assert.Equal("vlc.exe", Assert.Single(vm2.CurrentSettings().Stream.AppAudio).Program);

        // Switched on by hand: what plays now is added too.
        vm2.AddAppFadersAutomatically = false;
        vm2.AddAppFadersAutomatically = true;
        vm2.AddNewApps([discord]);
        Assert.Contains(vm2.AppAudioSources, a => a.Program == "Discord.exe");
        vm2.AddAppFadersAutomatically = false; // stops its timer
    }

    [Fact]
    public async Task Apps_on_their_own_fader_and_the_microphone_boost_are_remembered()
    {
        var (vm1, settingsStore, _) = CreateApp();
        await vm1.InitializeAsync();
        vm1.SystemAudioEnabled = true;

        // An app is added: it gets its own fader, after the microphone and games.
        vm1.AppAudioChoices.Add(new AppAudioChoice("Spotify.exe", "Spotify", PlayingNow: true));
        vm1.SelectedAppAudioChoice = vm1.AppAudioChoices[0];
        vm1.AddAppAudioCommand.Execute(null);
        var fader = Assert.Single(vm1.Mixer.Channels, c => c.Kind == MixerChannelKind.App);
        Assert.Equal(AudioChannels.ForApp("Spotify.exe"), fader.Key);
        Assert.Equal("Spotify", fader.Name);
        Assert.Empty(vm1.AppAudioChoices); // added apps leave the list

        // Desktop audio leaves Spotify out. Only where Windows can't do that does the tab warn, until Desktop audio is muted.
        Assert.Equal(!vm1.DesktopExcludesLinkast, vm1.AppAudioHeardTwice);
        vm1.Mixer.Get(AudioChannels.System)!.Muted = true;
        Assert.False(vm1.AppAudioHeardTwice);

        fader.Volume = 50;
        vm1.MicrophoneBoostDb = 12;
        settingsStore.Save(vm1.CurrentSettings());

        var (vm2, _, _) = CreateApp();
        await vm2.InitializeAsync();
        Assert.Equal(12, vm2.MicrophoneBoostDb);
        var back = Assert.Single(vm2.AppAudioSources);
        Assert.Equal(new AppAudioSetting("Spotify.exe", "Spotify"), back);
        Assert.Equal(50, vm2.Mixer.Get(AudioChannels.ForApp("Spotify.exe"))!.Volume);

        // Taken away: its fader goes too.
        vm2.RemoveAppAudioCommand.Execute(back);
        Assert.Empty(vm2.AppAudioSources);
        Assert.DoesNotContain(vm2.Mixer.Channels, c => c.Kind == MixerChannelKind.App);
    }
}
