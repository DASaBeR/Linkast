// SPDX-License-Identifier: GPL-3.0-or-later
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Linkast.Core;
using Linkast.Core.Audio;
using Linkast.Core.Camera;
using Linkast.Core.Settings;
using Linkast.App.Services;
using Linkast.Engine.FFmpeg;
using Linkast.Platform.Windows.Audio;
using Linkast.Platform.Windows.Camera;
using Linkast.Platform.Windows.Capture;
using Linkast.Platform.Windows.Rendering;
using Microsoft.Extensions.Logging;

namespace Linkast.App.ViewModels;

public sealed partial class MainViewModel : ObservableObject, IAsyncDisposable
{
    private const int MaxLogLines = 400;

    private readonly IOutputTransport _transport;
    private readonly IAudioInputProvider _audioProvider;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger<MainViewModel> _logger;
    private readonly Dispatcher _ui;
    private readonly IVideoLayerInputProvider _layerProvider;
    private readonly IOverlayInputProvider _overlayProvider;
    private readonly JsonSettingsStore _settingsStore;
    private readonly DpapiSecretStore _secrets;
    private readonly DispatcherTimer _saveTimer;
    private readonly DispatcherTimer _snapshotTimer;
    private D3D11StreamEngine? _engine;
    private IReadOnlyList<EncoderProbeResult> _probeResults = [];
    private LinkastSettings _loaded = new();
    private bool _loading = true;
    private readonly Dictionary<string, NormalizedRect?> _pendingMoves = [];
    private bool _moveInFlight;
    private readonly HashSet<string> _liveLayerIds = [];

    // Overlays added while live that were already offered a restart, so a drag does not ask again.
    private readonly HashSet<string> _restartOffered = [];
    private readonly AudioLevelMonitor _levelMonitor;
    private readonly AudioCaptureHub _audioHub;
    private readonly ICameraService _cameras;
    private readonly ISegmentationService _segmentation;
    private readonly BackgroundImageCache _backgroundImages;
    private readonly IFramingService _framing;
    private readonly AudioLevelBus _audioLevels;
    private readonly DispatcherTimer _meterTimer;
    private readonly DispatcherTimer _webOverlayTimer;
    private readonly WebOverlayHost _webOverlays;
    private bool _syncingWebOverlays;
    private readonly UpdateService _updates;

    public MainViewModel(
        IOutputTransport transport,
        IAudioInputProvider audioProvider,
        ICameraService cameras,
        ISegmentationService segmentation,
        BackgroundImageCache backgroundImages,
        IFramingService framing,
        AudioCaptureHub audioHub,
        AudioLevelBus audioLevels,
        IVideoLayerInputProvider layerProvider,
        IOverlayInputProvider overlayProvider,
        JsonSettingsStore settingsStore,
        DpapiSecretStore secrets,
        WebOverlayHost webOverlays,
        UpdateService updates,
        ILoggerFactory loggerFactory)
    {
        _updates = updates;
        _transport = transport;
        _audioProvider = audioProvider;
        _layerProvider = layerProvider;
        _overlayProvider = overlayProvider;
        _settingsStore = settingsStore;
        _secrets = secrets;
        _webOverlays = webOverlays;
        Overlays = new OverlaysViewModel(secrets);
        Overlays.ReloadRequested += (_, item) => _webOverlays.Get(item.LayerId)?.Reload();
        _loggerFactory = loggerFactory;
        _logger = loggerFactory.CreateLogger<MainViewModel>();
        _ui = Application.Current.Dispatcher;
        SelectedSourceKind = SourceKinds[0];
        SelectedResolution = Resolutions[0];
        SelectedRecordingQuality = RecordingQualities[0];
        SelectedVerticalSize = VerticalSizes[0];
        SelectedDestinationKind = DestinationKinds[0];

        _audioHub = audioHub;
        _cameras = cameras;
        _segmentation = segmentation;
        _backgroundImages = backgroundImages;
        _framing = framing;
        _audioLevels = audioLevels;
        _levelMonitor = new AudioLevelMonitor(audioHub, audioLevels);
        _meterTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(66), DispatcherPriority.Background, (_, _) => ReadStreamMeters(), _ui) { IsEnabled = false };
        Webcam = new WebcamStudioViewModel(cameras, _ui, segmentation, backgroundImages, framing, audioLevels);
        VerticalPreview = new VerticalPreviewViewModel(Webcam, Overlays, ScheduleSave);
        Webcam.SettingsChanged += (_, _) => ScheduleSave();
        Webcam.BaseChanged += (_, _) =>
        {
            OnBaseChanged();
            VerticalPreview.NotifySceneEdited(Webcam.ActiveLayout.Id);
        };
        Webcam.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(WebcamStudioViewModel.CanvasWidth) or nameof(WebcamStudioViewModel.CanvasHeight))
            {
                Overlays.SetCanvas(Webcam.CanvasWidth, Webcam.CanvasHeight);
                RefreshScenePreview();
                RefreshVerticalPreviewState();
            }
        };
        AttachScenesAndMixer();
        Overlays.SettingsChanged += (_, _) => ScheduleSave();
        ObsImport.ImportRequested += (_, e) => _ = ApplyObsImportAsync(e.Import, e.Parts);
        Hotkeys.SettingsChanged += (_, _) =>
        {
            ApplyHotkeys();
            ScheduleSave();
        };
        _hotkeys.Pressed += (_, action) => OnHotkey(action);
        Overlays.LiveChanged += (_, change) => OnOverlayLiveChanged(change);
        Webcam.LayerPlacementChanged += (_, layer) => QueueLiveMove(layer);
        Webcam.LayersChanged += (_, _) => UpdateAudioLevelMonitor();
        Webcam.LayoutSwitching = OnLayoutSwitchingAsync;
        Webcam.SceneChanged += (_, sceneId) => OnSceneChangedForVertical(sceneId);
        Webcam.Layers.CollectionChanged += (_, _) => VerticalPreview.RebuildItems();
        Overlays.Items.CollectionChanged += (_, _) => VerticalPreview.RebuildItems();

        System.Net.NetworkInformation.NetworkChange.NetworkAddressChanged += (_, _) => OnNetworkChanged();
        System.Net.NetworkInformation.NetworkChange.NetworkAvailabilityChanged += (_, _) => OnNetworkChanged();

        _saveTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(600), DispatcherPriority.Background, (_, _) => SaveNow(), _ui) { IsEnabled = false };
        _snapshotTimer = new DispatcherTimer(TimeSpan.FromSeconds(2), DispatcherPriority.Background, (_, _) => _ = RefreshEditorBackgroundAsync(), _ui) { IsEnabled = false };
        _webOverlayTimer = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) => _ = SyncWebOverlaysAsync(), _ui);
    }

    /// <summary>Webcam Studio.</summary>
    public WebcamStudioViewModel Webcam { get; }

    /// <summary>Pictures and web alerts on top of the stream.</summary>
    public OverlaysViewModel Overlays { get; }

    /// <summary>Editable vertical (9:16) preview alongside the main preview when vertical recording is enabled.</summary>
    public VerticalPreviewViewModel VerticalPreview { get; }

    /// <summary>Settings › Import from OBS.</summary>
    public ObsImportViewModel ObsImport { get; } = new();

    /// <summary>
    /// Takes over the ticked parts of an OBS setup. The new settings go through the same loading code as
    /// a saved settings file, so everything is checked and clamped the same way.
    /// </summary>
    private async Task ApplyObsImportAsync(Linkast.Core.Obs.ObsImport import, IReadOnlySet<ObsImportPart> parts)
    {
        if (IsActive)
        {
            ObsImport.Message = "End the stream or recording first, then import.";
            return;
        }

        var current = CurrentSettings();
        var stream = current.Stream;
        var webcam = current.Webcam;
        var overlays = current.Overlays;
        var notes = new List<string>();

        if (parts.Contains(ObsImportPart.Stream) && import.Stream is { } target)
        {
            var detected = StreamPlatforms.Detect(target.ServerUrl);
            _profiles[detected] = new DestinationProfile
            {
                ServerUrl = target.ServerUrl,
                DestinationKind = DestinationKind.Direct,
            };
            _activePlatform = detected;
            stream = stream with
            {
                ServerUrl = target.ServerUrl,
                Platform = detected,
                DestinationKind = DestinationKind.Direct,
                Destinations = new Dictionary<StreamPlatform, DestinationProfile>(_profiles),
            };
            if (!target.Key.IsEmpty)
            {
                _secrets.Set(DpapiSecretStore.StreamKeyNameFor(detected), target.Key);
                Redactor.Shared.Register(target.Key);
                StreamKey = target.Key;
                StreamKeyLoaded?.Invoke(this, target.Key);
            }
        }

        if (parts.Contains(ObsImportPart.Quality) && import.Video is { } video)
        {
            var resolution = Resolutions.MinBy(r => Math.Abs((r.Width * r.Height) - (video.Width * video.Height)))!;
            stream = stream with
            {
                Width = resolution.Width,
                Height = resolution.Height,
                FrameRate = video.Fps >= 45 ? 60 : 30,
                VideoBitrateKbps = import.VideoBitrateKbps ?? stream.VideoBitrateKbps,
                AudioBitrateKbps = import.AudioBitrateKbps ?? stream.AudioBitrateKbps,
                KeyframeIntervalSeconds = import.KeyframeIntervalSeconds ?? stream.KeyframeIntervalSeconds,
                EncoderPreset = import.EncoderPreset ?? stream.EncoderPreset,
            };
            if (resolution.Width != video.Width || resolution.Height != video.Height)
            {
                notes.Add($"OBS used {video.Width} × {video.Height}; the closest Linkast size is {resolution.Width} × {resolution.Height}.");
            }
        }

        if (parts.Contains(ObsImportPart.Capture) && import.Capture is { } capture)
        {
            stream = capture.Kind == Linkast.Core.Obs.ObsCaptureKind.Display
                ? stream with
                {
                    SourceKind = nameof(VideoSourceKind.Display),
                    MonitorDeviceName = capture.MonitorIndex is { } m && m < Monitors.Count ? Monitors[m].DeviceName : stream.MonitorDeviceName,
                    CaptureCursor = capture.CaptureCursor,
                }
                : stream with
                {
                    SourceKind = nameof(VideoSourceKind.Window),
                    WindowTitle = capture.WindowTitle,
                    WindowProcess = capture.WindowExe,
                    CaptureCursor = capture.CaptureCursor,
                };
            if (capture.Kind == Linkast.Core.Obs.ObsCaptureKind.Window && !Windows.Any(w => string.Equals(w.ProcessName, capture.WindowExe, StringComparison.OrdinalIgnoreCase)))
            {
                notes.Add($"Start {capture.WindowExe ?? "the game"} and press Refresh on the Stream page to pick its window.");
            }
        }

        if (parts.Contains(ObsImportPart.Audio))
        {
            stream = stream with { SystemAudioEnabled = import.DesktopAudio, MicrophoneEnabled = import.Microphone };
        }

        if (parts.Contains(ObsImportPart.Recording) && import.RecordingFolder is { } folder)
        {
            stream = stream with { RecordingFolder = folder, RemuxRecordingsToMp4 = import.RecordAsMp4 ?? stream.RemuxRecordingsToMp4 };
        }

        if (parts.Contains(ObsImportPart.Network) && import.BindIp is { } bindIp)
        {
            var adapter = System.Net.IPAddress.TryParse(bindIp, out var ip) ? Linkast.Networking.NetworkAdapterCatalog.FindByAddress(ip) : null;
            if (adapter is null)
            {
                notes.Add($"No network adapter on this PC has the address {bindIp} that OBS used, so Linkast keeps the automatic choice.");
            }
            else
            {
                stream = stream with { NetworkInterfaceId = adapter.Id, NetworkInterfaceName = adapter.Name };
            }
        }

        if (parts.Contains(ObsImportPart.Cameras) && import.Cameras.Count > 0)
        {
            webcam = ImportCameras(webcam, import.Cameras, notes);
        }

        if (parts.Contains(ObsImportPart.Overlays) && import.Overlays.Count > 0)
        {
            overlays = ImportOverlays(overlays, import.Overlays, notes);
        }

        var imported = SettingsSerializer.Sanitize(current with { Stream = stream, Webcam = webcam, Overlays = overlays });
        _loading = true;
        try
        {
            ApplyStreamSettings(imported.Stream);
            SelectedEncoder = (parts.Contains(ObsImportPart.Quality) ? Encoders.FirstOrDefault(e => e.Id == import.EncoderId) : null) ?? SelectedEncoder;
            Webcam.Load(imported.Webcam, Webcam.CustomPresets);
            Overlays.Load(imported.Overlays);
            ScenesLoaded();
        }
        finally
        {
            _loading = false;
        }

        if (parts.Contains(ObsImportPart.Quality) && import.EncoderId is { } wanted && SelectedEncoder?.Id != wanted)
        {
            // The preset belongs to that encoder; it would be nonsense (or rejected) for another one.
            EncoderPreset = current.Stream.EncoderPreset;
            notes.Add("The encoder OBS used doesn't work on this PC, so Linkast keeps its own choice.");
        }

        await Webcam.RefreshDevicesAsync();
        SaveNow();
        AppendLog($"Imported from OBS profile '{import.ProfileName}': {string.Join(", ", parts)}.");
        ObsImport.Message = $"Imported {parts.Count} setting group(s) from OBS." + (notes.Count > 0 ? " " + string.Join(" ", notes) : string.Empty);
    }

    private WebcamSettings ImportCameras(WebcamSettings webcam, IReadOnlyList<Linkast.Core.Obs.ObsCamera> cameras, List<string> notes)
    {
        var layers = new List<CameraLayerConfig>();
        var landscape = new Dictionary<string, NormalizedRect>();
        for (var i = 0; i < cameras.Count && i < CameraLayerConfig.MaxLayers; i++)
        {
            var cam = cameras[i];
            var id = $"camera-{i + 1}";
            var device = Webcam.Devices.FirstOrDefault(d => string.Equals(d.Name, cam.DeviceName, StringComparison.OrdinalIgnoreCase));
            if (device is null)
            {
                notes.Add($"The camera \"{cam.DeviceName}\" isn't connected; plug it in and pick it on the Webcam page.");
            }

            layers.Add(new CameraLayerConfig { LayerId = id, Name = cam.Name, Enabled = device is not null, DeviceId = device?.Id, DeviceName = cam.DeviceName });
            landscape[id] = cam.Placement ?? new NormalizedRect(0.695 - (i * 0.3), 0.68, 0.28, 0.28).Clamped();
        }

        var cameraIds = webcam.Layers.Select(l => l.LayerId).Concat(layers.Select(l => l.LayerId)).ToHashSet(StringComparer.Ordinal);
        var layouts = webcam.Layouts.Select(layout =>
        {
            // Keep placements that aren't cameras; cameras come from OBS (landscape) or the default below the game (vertical).
            var map = layout.CameraPlacements.Where(kv => !cameraIds.Contains(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value);
            for (var i = 0; i < layers.Count; i++)
            {
                map[layers[i].LayerId] = layout.Orientation == OutputOrientation.Landscape
                    ? landscape[layers[i].LayerId]
                    : i == 0 ? new NormalizedRect(0, 0.56, 1, 0.44) : new NormalizedRect(0.04 + (i * 0.2), 0.04, 0.3, 0.17);
            }

            return layout with { CameraPlacements = map };
        }).ToList();

        return webcam with { Layers = layers, Layouts = layouts, SelectedLayerId = layers[0].LayerId };
    }

    private OverlaySettings ImportOverlays(OverlaySettings overlays, IReadOnlyList<Linkast.Core.Obs.ObsOverlay> imported, List<string> notes)
    {
        // The old overlays' links are removed with them.
        foreach (var old in overlays.Items.Where(o => o.Kind == OverlayKind.Web))
        {
            _secrets.Set("overlay.url." + old.LayerId, null);
        }

        var items = new List<OverlayConfig>();
        foreach (var o in imported.Take(OverlayConfig.MaxOverlays))
        {
            var id = $"overlay-{items.Count + 1}";
            if (o.Kind == OverlayKind.Image && (o.ImagePath is null || !File.Exists(o.ImagePath)))
            {
                notes.Add($"The picture for \"{o.Name}\" wasn't found on this PC.");
                continue;
            }

            // OBS says exactly where the overlay was; it is kept as a custom spot.
            var (position, size) = o.Placement is null ? (OverlayPosition.TopRight, 0.2) : (OverlayPosition.Custom, Math.Round(Math.Clamp(o.Placement.Value.Width, 0.05, 1), 2));
            if (o.Kind == OverlayKind.Web && o.Url is { } url)
            {
                Redactor.Shared.Register(url);
                _secrets.Set("overlay.url." + id, url);
            }

            items.Add(new OverlayConfig
            {
                LayerId = id,
                Name = o.Name,
                Kind = o.Kind,
                ImagePath = o.ImagePath,
                PageWidth = o.Kind == OverlayKind.Web ? o.PageWidth : 1920,
                PageHeight = o.Kind == OverlayKind.Web ? o.PageHeight : 1080,
                Position = position,
                Size = size,
                CustomPlacement = o.Placement,
            });
        }

        return overlays with { Items = items };
    }

    /// <summary>Global hotkeys (Settings › Hotkeys).</summary>
    public HotkeysViewModel Hotkeys { get; } = new();

    private readonly HotkeyService _hotkeys = new();

    /// <summary>Registers the global hotkeys on <paramref name="window"/> once it has a handle.</summary>
    public void AttachHotkeys(Window window)
    {
        _hotkeys.Attach(window);
        ApplyHotkeys();
    }

    private bool _hotkeysPaused;

    private void ApplyHotkeys()
    {
        if (!_hotkeysPaused)
        {
            Hotkeys.ShowRegistrationResult(_hotkeys.Apply(Hotkeys.ToSettings()));
        }
    }

    /// <summary>
    /// Off while a hotkey box has the focus: a registered key never reaches the box, and pressing
    /// Ctrl+Alt+L there to set it must not go live.
    /// </summary>
    public void PauseHotkeys(bool paused)
    {
        _hotkeysPaused = paused;
        if (paused)
        {
            _hotkeys.Apply(new HotkeySettings { Enabled = false });
        }
        else
        {
            ApplyHotkeys();
        }
    }

    /// <summary>A global hotkey was pressed, possibly while a game has the focus.</summary>
    private void OnHotkey(HotkeyAction action)
    {
        switch (action)
        {
            case HotkeyAction.GoLive when IsBroadcasting:
                _ = EndStreamCommand.ExecuteAsync(null);
                break;
            case HotkeyAction.NextScene or HotkeyAction.PreviousScene when Webcam.LayoutOptions.Count > 0:
                var at = Webcam.LayoutOptions.IndexOf(Webcam.SelectedLayout!);
                var count = Webcam.LayoutOptions.Count;
                Webcam.SwitchToNumber((((at + (action == HotkeyAction.NextScene ? 1 : -1)) % count) + count) % count + 1);
                break;
            case var scene when Core.Settings.HotkeySettings.SceneNumber(scene) is > 0 and var number:
                Webcam.SwitchToNumber(number);
                break;
            case HotkeyAction.GoLive:
                if (StartCommand.CanExecute(null))
                {
                    _ = StartCommand.ExecuteAsync(null);
                }

                break;
            case HotkeyAction.MuteMicrophone when MicrophoneEnabled:
                MicrophoneMuted = !MicrophoneMuted;
                break;
            case HotkeyAction.ToggleCameras:
                var cameras = Webcam.Layers.Where(l => l.SelectedDevice is not null).ToList();
                var turnOn = !cameras.Any(l => l.CameraOn);
                foreach (var l in cameras)
                {
                    l.CameraOn = turnOn;
                }

                break;
            case HotkeyAction.BeRightBack:
                ToggleBeRightBack();
                break;
            case HotkeyAction.Record:
                if (ToggleRecordingCommand.CanExecute(null))
                {
                    _ = ToggleRecordingCommand.ExecuteAsync(null);
                }
                else if (IsBroadcasting)
                {
                    AppendLog("Recording can't start during a stream. Turn on 'Also record when I go live' in the Recording tab before going live.");
                }

                break;
        }

        AppendLog($"Hotkey: {Hotkeys.Rows.First(r => r.Action == action).Label}");
    }

    // ---- Network for the stream ------------------------------------------------------------

    public System.Collections.ObjectModel.ObservableCollection<NetworkOption> NetworkOptions { get; } = [NetworkOption.Automatic];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NetworkDetails))]
    public partial NetworkOption SelectedNetwork { get; set; } = NetworkOption.Automatic;

    public string NetworkDetails => SelectedNetwork?.Details ?? string.Empty;

    [ObservableProperty]
    public partial string? NetworkTestText { get; set; }

    /// <summary>True = last test succeeded, false = failed, null = not tested.</summary>
    [ObservableProperty]
    public partial bool? NetworkTestOk { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(TestConnectionCommand))]
    public partial bool IsTestingNetwork { get; set; }

    // ---- Proxy for the stream ---------------------------------------------------------------

    /// <summary>The choices for "Proxy type", in the order shown.</summary>
    public IReadOnlyList<ProxyKindOption> ProxyKinds { get; } =
    [
        new(ProxyKind.None, "No proxy"),
        new(ProxyKind.Socks5, "SOCKS5"),
        new(ProxyKind.Http, "HTTP"),
    ];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsProxyEnabled), nameof(ProxySummary))]
    public partial ProxyKindOption SelectedProxyKind { get; set; } = new(ProxyKind.None, "No proxy");

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ProxySummary))]
    public partial string ProxyHost { get; set; } = "127.0.0.1";

    /// <summary>Kept as text so a half-typed number is not lost; an invalid port disables the proxy and says so.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ProxySummary), nameof(ProxyPortValid))]
    public partial string ProxyPortText { get; set; } = "10808";

    [ObservableProperty]
    public partial string ProxyUsername { get; set; } = string.Empty;

    public bool IsProxyEnabled => SelectedProxyKind.Kind != ProxyKind.None;

    public bool ProxyPortValid => int.TryParse(ProxyPortText.Trim(), out var port) && port is > 0 and <= 65535;

    public string ProxySummary => !IsProxyEnabled
        ? "The stream connects directly."
        : !ProxyPortValid || string.IsNullOrWhiteSpace(ProxyHost)
            ? "Enter the proxy address and a port from 1 to 65535."
            : $"The stream goes through the {BuildProxy()?.Label}. Your game and other apps do not.";

    /// <summary>Set from the view's PasswordBox. Never bound as plain text. Saved encrypted with DPAPI.</summary>
    public Secret ProxyPassword
    {
        get;
        set
        {
            field = value ?? new Secret(string.Empty);
            Redactor.Shared.Register(field);
            if (!_loading)
            {
                _secrets.Set(DpapiSecretStore.ProxyPasswordName, field);
            }
        }
    } = new(string.Empty);

    /// <summary>Raised once after start-up with the saved proxy password, so the view can fill its PasswordBox.</summary>
    public event EventHandler<Secret>? ProxyPasswordLoaded;

    partial void OnSelectedProxyKindChanged(ProxyKindOption value)
    {
        NetworkTestText = null;
        NetworkTestOk = null;

        // Follow the v2rayN defaults while the port is still one of them.
        if (value.Kind == ProxyKind.Http && ProxyPortText.Trim() == "10808")
        {
            ProxyPortText = "10809";
        }
        else if (value.Kind == ProxyKind.Socks5 && ProxyPortText.Trim() == "10809")
        {
            ProxyPortText = "10808";
        }
    }

    private ProxySettings? BuildProxy()
    {
        if (!IsProxyEnabled || !ProxyPortValid || string.IsNullOrWhiteSpace(ProxyHost))
        {
            return null;
        }

        var user = ProxyUsername.Trim();
        return new ProxySettings(
            SelectedProxyKind.Kind,
            ProxyHost.Trim(),
            int.Parse(ProxyPortText.Trim(), System.Globalization.CultureInfo.InvariantCulture),
            user.Length == 0 ? null : user,
            user.Length == 0 || ProxyPassword.IsEmpty ? null : ProxyPassword);
    }

    /// <summary>The adapter choice and the proxy, as the engine and "Test connection" use them.</summary>
    private NetworkSelection CurrentNetworkSelection() => SelectedNetwork.ToSelection() with { Proxy = BuildProxy() };

    private string? _savedNetworkId;
    private string? _savedNetworkName;
    private DispatcherTimer? _networkChangeTimer;

    /// <summary>Rebuilds the adapter list, keeping the current choice even if that adapter disappeared.</summary>
    [RelayCommand]
    private void RefreshNetworks()
    {
        var keepId = SelectedNetwork?.Id ?? _savedNetworkId;
        var keepName = SelectedNetwork?.IsAutomatic == false ? SelectedNetwork.Name : _savedNetworkName;
        var adapters = Linkast.Networking.NetworkAdapterCatalog.List()
            .Where(a => a.IsUp || a.Kind is Linkast.Networking.NetworkAdapterKind.Ethernet or Linkast.Networking.NetworkAdapterKind.WiFi
                or Linkast.Networking.NetworkAdapterKind.UsbTethering or Linkast.Networking.NetworkAdapterKind.MobileBroadband)
            .ToList();

        var wasLoading = _loading;
        _loading = true;
        NetworkOptions.Clear();
        NetworkOptions.Add(NetworkOption.Automatic);
        foreach (var a in adapters)
        {
            NetworkOptions.Add(new NetworkOption(a.Id, a.Name, a));
        }

        NetworkOption? selected = keepId is null ? NetworkOption.Automatic : NetworkOptions.FirstOrDefault(o => string.Equals(o.Id, keepId, StringComparison.OrdinalIgnoreCase));
        if (selected is null && keepId is not null)
        {
            // Never silently fall back: keep showing the user's choice as "not connected".
            selected = new NetworkOption(keepId, keepName ?? "Selected network", null);
            NetworkOptions.Add(selected);
        }

        SelectedNetwork = selected ?? NetworkOption.Automatic;
        OnPropertyChanged(nameof(NetworkDetails));
        _loading = wasLoading;
    }

    partial void OnSelectedNetworkChanged(NetworkOption value)
    {
        NetworkTestText = null;
        NetworkTestOk = null;
    }

    private bool CanTestConnection() => !IsTestingNetwork;

    /// <summary>Connects to the configured server through the selected network and reports what really happened.</summary>
    [RelayCommand(CanExecute = nameof(CanTestConnection))]
    private async Task TestConnectionAsync()
    {
        if (!Uri.TryCreate(StreamPlatforms.Normalize(ServerUrl), UriKind.Absolute, out var server) || (server.Scheme != "rtmp" && server.Scheme != "rtmps"))
        {
            NetworkTestOk = false;
            NetworkTestText = "Enter the server URL first (rtmp:// or rtmps://).";
            return;
        }

        IsTestingNetwork = true;
        NetworkTestOk = null;
        NetworkTestText = BuildProxy() is { } testProxy
            ? $"Connecting to {server.Host} through the {testProxy.Label}…"
            : $"Connecting to {server.Host} through {(SelectedNetwork.IsAutomatic ? "the Windows default network" : SelectedNetwork.Name)}…";
        try
        {
            var r = await Linkast.Networking.NetworkProbe.TestAsync(server, CurrentNetworkSelection());
            NetworkTestOk = r.Success;
            var defaultRoute = r.DefaultRouteAdapter is null ? string.Empty : $" Without a choice, Windows would use '{r.DefaultRouteAdapter}'.";
            NetworkTestText = r.Success && BuildProxy() is { } usedProxy
                ? $"Connected to {server.Host} through the {usedProxy.Label} in {r.ConnectTime?.TotalMilliseconds:0} ms. The proxy resolves the server name and picks the route."
                : r.Success
                ? $"Connected to {r.RemoteEndpoint} through '{r.AdapterUsed}' from {r.LocalEndpoint} in {r.ConnectTime?.TotalMilliseconds:0} ms" +
                  $"{(r.UsedAdapterDns ? ", using that network's own DNS" : string.Empty)}.{defaultRoute}"
                : $"{r.Error?.UserMessage}{defaultRoute}";
            AppendLog("Connection test: " + NetworkTestText);
        }
        finally
        {
            IsTestingNetwork = false;
        }
    }

    private void OnNetworkChanged()
    {
        _ui.InvokeAsync(() =>
        {
            _networkChangeTimer ??= new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) =>
            {
                _networkChangeTimer!.Stop();
                RefreshNetworks();
            }, _ui);
            _networkChangeTimer.Stop();
            _networkChangeTimer.Start();
        });
    }

    /// <summary>Raised once after start-up with the saved stream key, so the view can fill its PasswordBox.</summary>
    public event EventHandler<Secret>? StreamKeyLoaded;

    /// <summary>Set by the view while the output preview or the layout editor is on screen; drives the 2-second capture snapshots.</summary>
    [ObservableProperty]
    public partial bool IsPreviewVisible { get; set; }

    partial void OnIsPreviewVisibleChanged(bool value)
    {
        _snapshotTimer.IsEnabled = value;
        if (value)
        {
            _ = RefreshEditorBackgroundAsync();
        }
    }

    // ---- Appearance ------------------------------------------------------------------------

    public IReadOnlyList<ThemeOption> Themes => ThemeOption.All;

    /// <summary>Dark by default. Applied immediately; App also applies the saved choice before the window shows.</summary>
    [ObservableProperty]
    public partial ThemeOption SelectedTheme { get; set; } = ThemeOption.All[0];

    partial void OnSelectedThemeChanged(ThemeOption value)
    {
        if (value is not null)
        {
            ThemeService.Apply(value.Theme);
        }
    }

    // ---- Version and updates ---------------------------------------------------------------

    public string VersionText { get; } = "Linkast " + UpdateService.CurrentVersion;

    /// <summary>Quiet status next to the button. Empty after a start-up check that found nothing.</summary>
    [ObservableProperty]
    public partial string UpdateText { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(InstallUpdateCommand))]
    public partial bool UpdateAvailable { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CheckForUpdatesCommand), nameof(InstallUpdateCommand))]
    public partial bool IsUpdating { get; set; }

    private bool CanCheckForUpdates() => !IsUpdating;

    /// <summary>Manual check: always reports the outcome, as text.</summary>
    [RelayCommand(CanExecute = nameof(CanCheckForUpdates))]
    private Task CheckForUpdatesAsync() => RunUpdateCheckAsync(startup: false);

    /// <summary>
    /// The one automatic check, at start-up. Only a newer version is shown; "up to date", "not
    /// installed" and network problems stay silent so nothing distracts from streaming.
    /// </summary>
    private async Task RunUpdateCheckAsync(bool startup)
    {
        IsUpdating = true;
        if (!startup)
        {
            UpdateText = "Checking for updates…";
        }

        try
        {
            var result = await _updates.CheckAsync();
            UpdateAvailable = result.Status == UpdateCheckStatus.Available;
            if (!startup || UpdateAvailable)
            {
                UpdateText = result.Message;
            }

            if (!startup)
            {
                AppendLog("Update check: " + result.Message);
            }
        }
        finally
        {
            IsUpdating = false;
        }
    }

    private bool CanInstallUpdate() => UpdateAvailable && !IsUpdating && !IsActive;

    /// <summary>Downloads and installs only when the user asks, and never while live.</summary>
    [RelayCommand(CanExecute = nameof(CanInstallUpdate))]
    private async Task InstallUpdateAsync()
    {
        IsUpdating = true;
        try
        {
            SaveNow();
            await _updates.InstallAsync(new Progress<int>(p => UpdateText = $"Downloading update… {p}%"));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            UpdateText = "The update couldn't be downloaded. Try again later.";
            AppendLog("Update failed: " + ex.Message);
        }
        finally
        {
            IsUpdating = false;
        }
    }

    // ---- Readiness -------------------------------------------------------------------------

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartCommand), nameof(ToggleRecordingCommand))]
    [NotifyPropertyChangedFor(nameof(StatusTitleText), nameof(NeedsSetup))]
    public partial bool IsReady { get; set; }

    [ObservableProperty]
    public partial string ReadinessText { get; set; } = "Checking FFmpeg and encoders…";

    [ObservableProperty]
    public partial string FfmpegDescription { get; set; } = string.Empty;

    // ---- Video source ----------------------------------------------------------------------

    public IReadOnlyList<VideoSourceKindOption> SourceKinds { get; } =
    [
        new(VideoSourceKind.Display, "Entire display"),
        new(VideoSourceKind.Window, "Single window or game"),
        new(VideoSourceKind.CameraOnly, "No game (cameras and overlays only)"),
        new(VideoSourceKind.TestPattern, "Test pattern"),
    ];

    public ObservableCollection<MonitorInfo> Monitors { get; } = [];

    public ObservableCollection<WindowInfo> Windows { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDisplaySource), nameof(IsWindowSource), nameof(CaptureSummary))]
    public partial VideoSourceKindOption SelectedSourceKind { get; set; }

    public bool IsDisplaySource => SelectedSourceKind.Kind == VideoSourceKind.Display;

    public bool IsWindowSource => SelectedSourceKind.Kind == VideoSourceKind.Window;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CaptureSummary))]
    public partial MonitorInfo? SelectedMonitor { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CaptureSummary))]
    public partial WindowInfo? SelectedWindow { get; set; }

    /// <summary>What this scene captures, in one line for the sources list (the display or window, as in its picker).</summary>
    public string CaptureSummary => SelectedSourceKind.Kind switch
    {
        VideoSourceKind.Display => SelectedMonitor?.ToString() ?? "Choose a display",
        VideoSourceKind.Window => SelectedWindow?.ToString() ?? "Choose a window or game",
        _ => SelectedSourceKind.Label,
    };

    [ObservableProperty]
    public partial bool UseDesktopDuplication { get; set; }

    [ObservableProperty]
    public partial bool CaptureCursor { get; set; } = true;

    // ---- Audio -----------------------------------------------------------------------------

    public ObservableCollection<AudioDevice> OutputDevices { get; } = [];

    public ObservableCollection<AudioDevice> InputDevices { get; } = [];

    [ObservableProperty]
    public partial bool SystemAudioEnabled { get; set; } = true;

    [ObservableProperty]
    public partial AudioDevice? SelectedOutputDevice { get; set; }

    [ObservableProperty]
    public partial double SystemAudioVolume { get; set; } = 100;

    [ObservableProperty]
    public partial bool MicrophoneEnabled { get; set; }

    [ObservableProperty]
    public partial AudioDevice? SelectedInputDevice { get; set; }

    [ObservableProperty]
    public partial double MicrophoneVolume { get; set; } = 100;

    /// <summary>Set by the view while the Stream page is on screen; the level meters only run then.</summary>
    [ObservableProperty]
    public partial bool IsStreamPageVisible { get; set; }

    partial void OnIsStreamPageVisibleChanged(bool value) => UpdateStreamMeters();

    partial void OnSystemAudioEnabledChanged(bool value)
    {
        RefreshMixerChannels();
        OnPropertyChanged(nameof(AppAudioHeardTwice));
    }

    partial void OnMicrophoneEnabledChanged(bool value)
    {
        RefreshMixerChannels();
        OnPropertyChanged(nameof(ShowMicrophoneMuted));
    }

    /// <summary>Shown in the header on every page, so a muted microphone is never forgotten.</summary>
    public bool ShowMicrophoneMuted => MicrophoneMuted && MicrophoneEnabled;

    /// <summary>Mutes the microphone in the stream instantly, without stopping it. Not saved: every start is unmuted.</summary>
    [ObservableProperty]
    public partial bool MicrophoneMuted { get; set; }

    /// <summary>The noise removal choices, each with what it does and its CPU cost.</summary>
    public IReadOnlyList<NoiseRemovalOption> NoiseRemovalOptions => NoiseRemovalOption.All;

    /// <summary>How much noise is removed from the microphone (RNNoise on this PC). Can be changed while live.</summary>
    [ObservableProperty]
    public partial NoiseRemovalOption SelectedNoiseRemoval { get; set; } = NoiseRemovalOption.All[0];

    public NoiseRemoval MicrophoneNoiseRemoval => SelectedNoiseRemoval.Level;

    /// <summary>True when any noise removal is on.</summary>
    public bool MicrophoneNoiseSuppression => MicrophoneNoiseRemoval != NoiseRemoval.Off;

    [RelayCommand]
    private void ToggleMicrophoneMute() => MicrophoneMuted = !MicrophoneMuted;

    // The desktop and microphone faders of the mixer and these properties are kept in step.
    partial void OnMicrophoneMutedChanged(bool value)
    {
        AppendLog(value ? "Microphone muted." : "Microphone unmuted.");
        OnPropertyChanged(nameof(ShowMicrophoneMuted));
        if (Mixer.Get(AudioChannels.Microphone) is { } channel)
        {
            channel.Muted = value;
        }

        ApplyLiveGain(AudioChannels.Microphone, GainOf(AudioChannels.Microphone));
    }

    partial void OnMicrophoneVolumeChanged(double value)
    {
        if (Mixer.Get(AudioChannels.Microphone) is { } channel)
        {
            channel.Volume = value;
        }

        ApplyLiveGain(AudioChannels.Microphone, GainOf(AudioChannels.Microphone));
    }

    partial void OnSystemAudioVolumeChanged(double value)
    {
        if (Mixer.Get(AudioChannels.System) is { } channel)
        {
            channel.Volume = value;
        }

        ApplyLiveGain(AudioChannels.System, GainOf(AudioChannels.System));
    }

    /// <summary>
    /// Raises a quiet microphone by 0 to 30 dB on this PC, before noise removal, like a preamp. Better than
    /// Windows' microphone boost, which also boosts what the noise removal then has to fight, and clips
    /// before Linkast can do anything about it. Can be changed while live.
    /// </summary>
    [ObservableProperty]
    public partial double MicrophoneBoostDb { get; set; }

    partial void OnMicrophoneBoostDbChanged(double value)
    {
        if (_engine is { } engine && IsActive)
        {
            _ = engine.SetMicrophoneBoostAsync(value);
        }
    }

    /// <summary>What a channel's sound is raised by before its fader: the microphone's boost.</summary>
    private double InputGain(string channel) =>
        channel == AudioChannels.Microphone ? Math.Pow(10, MicrophoneBoostDb / 20) : 1;

    partial void OnSelectedNoiseRemovalChanged(NoiseRemovalOption value)
    {
        OnPropertyChanged(nameof(MicrophoneNoiseRemoval));
        OnPropertyChanged(nameof(MicrophoneNoiseSuppression));
        if (_engine is { } engine && IsActive)
        {
            _ = engine.SetNoiseRemovalAsync(value.Level);
            AppendLog($"Microphone noise removal: {value.Label}.");
        }
    }

    /// <summary>How often a moving fader reaches the stream: often enough to sound smooth, rarely enough not to flood it.</summary>
    private static readonly TimeSpan LiveGainInterval = TimeSpan.FromMilliseconds(40);

    private readonly LiveGainSender _liveGains = new();
    private DispatcherTimer? _liveGainTimer;

    /// <summary>
    /// Volume and mute apply to a running stream (and its reconnects). A dragged fader sends only its
    /// newest position, at most every <see cref="LiveGainInterval"/>, and only when it changed (see
    /// <see cref="LiveGainSender"/>).
    /// </summary>
    private void ApplyLiveGain(string channel, double gain)
    {
        if (_engine is null || !IsActive || channel == _soundTestChannel || !_liveGains.Request(channel, gain))
        {
            return;
        }

        _liveGainTimer ??= new DispatcherTimer(LiveGainInterval, DispatcherPriority.Normal, (_, _) => SendPendingGains(), _ui);
        _liveGainTimer.IsEnabled = true;
    }

    private void SendPendingGains()
    {
        _liveGainTimer!.IsEnabled = false;
        var changes = _liveGains.TakeChanges(_soundTestChannel);
        if (_engine is { } engine && IsActive)
        {
            foreach (var (channel, gain) in changes)
            {
                _ = engine.SetGainAsync(channel, gain);
            }
        }
    }

    /// <summary>A gain sent to the stream outside the mixer (a test sound's 100 %), so the next fader move is sent.</summary>
    private void NoteLiveGain(string channel, double gain) => _liveGains.Note(channel, gain);

    // ---- Platform ----------------------------------------------------------------------------

    public IReadOnlyList<StreamPlatformInfo> Platforms => StreamPlatforms.All;

    /// <summary>A preset fills in the server; Custom lets the user type it.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCustomPlatform), nameof(IsServerEditable), nameof(IsFixedPreset), nameof(DestinationSummary))]
    public partial StreamPlatformInfo SelectedPlatform { get; set; } = StreamPlatforms.Get(StreamPlatform.Custom);

    public bool IsCustomPlatform => SelectedPlatform.Platform == StreamPlatform.Custom;

    /// <summary>The server box is shown: Custom, and Kick (each account has its own ingest address).</summary>
    public bool IsServerEditable => SelectedPlatform.ServerEditable;

    /// <summary>A preset whose server is fixed, so it is only shown, not edited.</summary>
    public bool IsFixedPreset => !SelectedPlatform.ServerEditable;

    private StreamPlatform _activePlatform = StreamPlatform.Custom;
    private readonly Dictionary<StreamPlatform, DestinationProfile> _profiles = [];
    private bool _switchingPlatform;

    partial void OnSelectedPlatformChanged(StreamPlatformInfo value)
    {
        OnPropertyChanged(nameof(CanMeasureUpload));
        if (_loading)
        {
            return;
        }

        _profiles[_activePlatform] = new DestinationProfile
        {
            ServerUrl = ServerUrl,
            DestinationKind = SelectedDestinationKind?.Kind ?? DestinationKind.Direct,
        };

        _activePlatform = value.Platform;
        _profiles.TryGetValue(_activePlatform, out var profile);
        if (value.Platform == StreamPlatform.Custom)
        {
            ServerUrl = profile?.ServerUrl ?? string.Empty;
            SelectedDestinationKind = DestinationKinds.FirstOrDefault(d => d.Kind == (profile?.DestinationKind ?? DestinationKind.Direct)) ?? DestinationKinds[0];
        }
        else
        {
            // A fixed preset always uses its own server (a saved copy could be out of date); Kick keeps the
            // user's own ingest address.
            ServerUrl = value.ServerEditable && !string.IsNullOrWhiteSpace(profile?.ServerUrl) ? profile.ServerUrl : (value.Server ?? string.Empty);
            SelectedDestinationKind = DestinationKinds.First(d => d.Kind == DestinationKind.Direct);
        }

        var key = _secrets.Get(DpapiSecretStore.StreamKeyNameFor(value.Platform)) ?? new Secret(string.Empty);
        _switchingPlatform = true;
        try
        {
            StreamKey = key;
        }
        finally
        {
            _switchingPlatform = false;
        }

        StreamKeyLoaded?.Invoke(this, key);
        if (!key.IsEmpty)
        {
            Redactor.Shared.Register(key);
        }
    }

    /// <summary>Opens the platform's page that shows the stream key, in the default browser.</summary>
    [RelayCommand]
    private void OpenStreamKeyPage()
    {
        if (SelectedPlatform.KeyPage is { } page)
        {
            Process.Start(new ProcessStartInfo(page) { UseShellExecute = true });
        }
    }

    // ---- Encoding --------------------------------------------------------------------------

    public ObservableCollection<EncoderInfo> Encoders { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowSoftwareExtraOutputWarning))]
    public partial EncoderInfo? SelectedEncoder { get; set; }

    [ObservableProperty]
    public partial string EncoderNote { get; set; } = string.Empty;

    public IReadOnlyList<ResolutionOption> Resolutions { get; } =
        [new(1920, 1080), new(1600, 900), new(1280, 720), new(2560, 1440), new(852, 480)];

    [ObservableProperty]
    public partial ResolutionOption SelectedResolution { get; set; }

    public IReadOnlyList<int> FrameRates { get; } = [60, 30];

    [ObservableProperty]
    public partial int SelectedFrameRate { get; set; } = 60;

    [ObservableProperty]
    public partial int VideoBitrateKbps { get; set; } = 6000;

    [ObservableProperty]
    public partial int KeyframeIntervalSeconds { get; set; } = 2;

    [ObservableProperty]
    public partial int AudioBitrateKbps { get; set; } = 160;

    [ObservableProperty]
    public partial string? EncoderPreset { get; set; }

    // ---- Destination -----------------------------------------------------------------------

    public IReadOnlyList<DestinationKindOption> DestinationKinds => DestinationKindOption.All;

    [ObservableProperty]
    public partial DestinationKindOption SelectedDestinationKind { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDestinationReady), nameof(NeedsSetup), nameof(DestinationSummary), nameof(StatusTitleText))]
    public partial string ServerUrl { get; set; } = string.Empty;

    /// <summary>A stream key is saved (its value is never exposed to the view).</summary>
    public bool HasStreamKey => !StreamKey.IsEmpty;

    /// <summary>Both a server and a key are filled in. Only presence is checked; the server validates the rest when you go live.</summary>
    public bool IsDestinationReady => HasStreamKey && !string.IsNullOrWhiteSpace(ServerUrl);

    /// <summary>Something required before going live is still missing, so the status panel shows the setup steps.</summary>
    public bool NeedsSetup => !IsReady || !IsDestinationReady;

    /// <summary>Where the stream goes, for the status panel: the platform name, or the custom server's host.</summary>
    public string DestinationSummary => !IsCustomPlatform
        ? SelectedPlatform.Name
        : Uri.TryCreate(ServerUrl, UriKind.Absolute, out var uri) && !string.IsNullOrEmpty(uri.Host) ? uri.Host : "Custom server";

    /// <summary>Set from the view's PasswordBox. Never bound as plain text. Saved encrypted with DPAPI.</summary>
    public Secret StreamKey
    {
        get;
        set
        {
            field = value ?? new Secret(string.Empty);
            Redactor.Shared.Register(field);
            OnPropertyChanged(nameof(CanMeasureUpload));
            OnPropertyChanged(nameof(HasStreamKey));
            OnPropertyChanged(nameof(IsDestinationReady));
            OnPropertyChanged(nameof(NeedsSetup));
            OnPropertyChanged(nameof(StatusTitleText));
            if (!_loading && !_switchingPlatform)
            {
                _secrets.Set(DpapiSecretStore.StreamKeyNameFor(_activePlatform), field);
            }
        }
    } = new(string.Empty);

    // ---- Status ----------------------------------------------------------------------------

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsActive), nameof(CanEditSettings), nameof(StatusText), nameof(IsBroadcasting), nameof(IsRecording), nameof(IsRecordingOnly), nameof(RecordButtonText), nameof(PillText), nameof(StatusTitleText))]
    [NotifyCanExecuteChangedFor(nameof(StartCommand), nameof(StopCommand), nameof(EndStreamCommand), nameof(InstallUpdateCommand), nameof(ToggleRecordingCommand), nameof(FindBestSettingsCommand), nameof(ApplyRecommendationCommand))]
    public partial StreamState State { get; set; } = StreamState.Idle;

    /// <summary>The running session goes to a platform (not only to a file).</summary>
    public bool IsBroadcasting => IsActive && !_recordOnly;

    /// <summary>The running session writes a file (alone or while streaming).</summary>
    public bool IsRecording => IsActive && _recording;

    /// <summary>The running session writes a file for the main output.</summary>
    public bool IsMainRecording => IsActive && _mainRecording;

    public bool IsRecordingOnly => IsActive && _recordOnly;

    public string RecordButtonText => IsRecordingOnly ? "Stop recording" : "Record";

    private bool _recordOnly;
    private bool _recording;
    private bool _mainRecording;

    /// <summary>Short, upper-case state pill. Recording without streaming never says LIVE.</summary>
    public string PillText => State switch
    {
        StreamState.Live when _recordOnly => "● REC",
        StreamState.Live when _recording => "● LIVE · REC",
        StreamState.Live => "● LIVE",
        StreamState.Preparing => "PREPARING",
        StreamState.Connecting when _recordOnly => "STARTING",
        StreamState.Connecting => "CONNECTING",
        StreamState.Reconnecting => "RECONNECTING",
        StreamState.Stopping => "STOPPING",
        StreamState.Failed => "ERROR",
        _ => "OFFLINE",
    };

    public string StatusTitleText => State switch
    {
        StreamState.Live when _recordOnly => "Recording (not live)",
        StreamState.Live when _recording => "Streaming and recording",
        StreamState.Live => "Streaming normally",
        StreamState.Preparing => "Getting ready…",
        StreamState.Connecting when _recordOnly => "Starting recording…",
        StreamState.Connecting => "Connecting…",
        StreamState.Reconnecting => "Reconnecting…",
        StreamState.Stopping when _recordOnly => "Saving recording…",
        StreamState.Stopping => "Ending stream…",
        StreamState.Failed => "Stopped with an error",
        _ when IsReady && IsDestinationReady => "Ready to stream",
        _ when IsReady => "Add your destination",
        _ => "Not ready yet",
    };

    public bool IsActive => StreamStateMachine.IsActive(State);

    public bool CanEditSettings => !IsActive;

    public string StatusText => State switch
    {
        StreamState.Idle => "Offline",
        StreamState.Preparing => "Preparing…",
        StreamState.Connecting when _recordOnly => "Starting recording…",
        StreamState.Connecting => "Connecting…",
        StreamState.Live when _recordOnly => "REC",
        StreamState.Live => "LIVE",
        StreamState.Reconnecting => "Reconnecting…",
        StreamState.Stopping => "Stopping…",
        StreamState.Stopped => "Offline",
        StreamState.Failed => "Stopped with an error",
        _ => State.ToString(),
    };

    [ObservableProperty]
    public partial string ElapsedText { get; set; } = "00:00:00";

    [ObservableProperty]
    public partial string FpsText { get; set; } = "–";

    [ObservableProperty]
    public partial string UploadText { get; set; } = "–";

    [ObservableProperty]
    public partial string EncoderText { get; set; } = "–";

    [ObservableProperty]
    public partial string DroppedText { get; set; } = "–";

    [ObservableProperty]
    public partial string ReconnectsText { get; set; } = "0";

    [ObservableProperty]
    public partial string InterfaceText { get; set; } = "–";

    [ObservableProperty]
    public partial string? WarningText { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    public partial StreamError? LastError { get; set; }

    public bool HasError => LastError is not null;

    public ObservableCollection<string> LogLines { get; } = [];

    // ---- Lifecycle -------------------------------------------------------------------------

    public async Task InitializeAsync()
    {
        RefreshSources();
        _loaded = _settingsStore.Load();
        SelectedTheme = ThemeOption.For(_loaded.Theme);
        ApplyStreamSettings(_loaded.Stream);
        Webcam.SetResolution(SelectedResolution.Width, SelectedResolution.Height);
        Webcam.Load(_loaded.Webcam, _loaded.CustomPresets);
        Overlays.SetCanvas(Webcam.CanvasWidth, Webcam.CanvasHeight);
        Overlays.Load(_loaded.Overlays);
        ScenesLoaded();
        Hotkeys.Load(_loaded.Hotkeys);
        ApplyHotkeys();
        await Webcam.RefreshDevicesAsync();
        UpdateAudioLevelMonitor();
        await Webcam.InitializeVirtualCameraAsync();
        if (_settingsStore.LastOutcome is SettingsLoadOutcome.Corrupt)
        {
            AppendLog("Saved settings could not be read and were reset. A copy of the old file was kept in the Linkast folder.");
        }

        // Migration from single legacy key to per-platform key
        var legacyKey = _secrets.Get(DpapiSecretStore.StreamKeyName);
        var activeKeyName = DpapiSecretStore.StreamKeyNameFor(_activePlatform);
        var activeKey = _secrets.Get(activeKeyName);
        if (legacyKey is { IsEmpty: false })
        {
            if (activeKey is null || activeKey.IsEmpty)
            {
                _secrets.Set(activeKeyName, legacyKey);
                activeKey = legacyKey;
            }

            _secrets.Set(DpapiSecretStore.StreamKeyName, null);
        }

        // Register ALL stored platform keys with Redactor so an inactive tab key never leaks
        foreach (var platformInfo in StreamPlatforms.All)
        {
            if (_secrets.Get(DpapiSecretStore.StreamKeyNameFor(platformInfo.Platform)) is { IsEmpty: false } storedKey)
            {
                Redactor.Shared.Register(storedKey);
            }
        }

        if (activeKey is { IsEmpty: false })
        {
            StreamKey = activeKey;
            StreamKeyLoaded?.Invoke(this, activeKey);
        }

        if (_secrets.Get(DpapiSecretStore.ProxyPasswordName) is { IsEmpty: false } proxyPassword)
        {
            ProxyPassword = proxyPassword;
            ProxyPasswordLoaded?.Invoke(this, proxyPassword);
        }

        _loading = false;
        StartWindowListWatch();

        try
        {
            var ffmpeg = await FfmpegLocator.LocateAsync();
            FfmpegDescription = ffmpeg.Describe();
            AppendLog("Using " + ffmpeg.Describe());

            ReadinessText = "Testing encoders on this PC…";
            _probeResults = await new EncoderCatalog(ffmpeg).ProbeAsync();
            FindBestSettingsCommand.NotifyCanExecuteChanged();
            Encoders.Clear();
            foreach (var r in _probeResults.Where(r => r.Works))
            {
                Encoders.Add(r.Encoder);
            }

            foreach (var r in _probeResults)
            {
                AppendLog($"Encoder {r.Encoder.Id}: {(r.Works ? "available" : "unavailable – " + r.FailureReason)}");
            }

            var wasLoading = _loading;
            _loading = true;
            SelectedEncoder = Encoders.FirstOrDefault(e => e.Id == _loaded.Stream.EncoderId)
                ?? Encoders.FirstOrDefault(e => e.Kind == EncoderKind.Hardware)
                ?? Encoders.FirstOrDefault();
            _loading = wasLoading;
            EncoderNote = SelectedEncoder switch
            {
                null => "No working H.264 encoder was found. Streaming is not possible.",
                { Kind: EncoderKind.Software } => "No hardware encoder works on this PC, so the software encoder (x264) is used. It needs a fast CPU.",
                _ => $"{Encoders.Count(e => e.Kind == EncoderKind.Hardware)} hardware encoder(s) available.",
            };

            var engine = new D3D11StreamEngine(
                ffmpeg,
                _transport,
                _audioHub,
                _loggerFactory.CreateLogger<D3D11StreamEngine>(),
                cameraService: _cameras,
                segmentation: _segmentation,
                backgroundImages: _backgroundImages,
                framing: _framing,
                audioLevels: _audioLevels)
            {
                // A game window larger than the stream is scaled down on the GPU before FFmpeg copies it.
                SourceSize = s => s is WindowSource w ? Linkast.Platform.Windows.Capture.VideoSourceCatalog.ClientSize(w.WindowHandle) : null,
            };

            engine.OverlaySourceFactory = (overlay, width, height) =>
            {
                if (overlay.Source is WebOverlaySource web)
                {
                    return new WebOverlayD3D11SceneSource(
                        overlay.LayerId,
                        engine.DeviceManager,
                        web.PageWidth,
                        web.PageHeight,
                        dest => _webOverlays.Get(overlay.LayerId)?.CopyLatest(dest) ?? false);
                }

                var frame = _ui.Invoke(() => OverlayInputProvider.Render(overlay.Source, width, height));
                return new ImageD3D11SceneSource(overlay.LayerId, engine.DeviceManager, frame, width, height);
            };

            engine.MediaSourceFactory = (media, width, height) =>
            {
                if (!string.IsNullOrWhiteSpace(media.FilePath) && File.Exists(media.FilePath))
                {
                    return new ImageD3D11SceneSource(media.LayerId, engine.DeviceManager, media.FilePath, _backgroundImages);
                }
                return null;
            };

            _engine = engine;
            _engine.StateChanged += (_, e) => _ui.InvokeAsync(() => OnStateChanged(e));
            _engine.TelemetryUpdated += (_, t) => _ui.InvokeAsync(() => OnTelemetry(t));
            _engine.DiagnosticLine += (_, line) => _ui.InvokeAsync(() =>
            {
                AppendLog(line);
                if (line.Contains("The upload is not keeping up:", StringComparison.OrdinalIgnoreCase))
                {
                    var msg = line.Contains("[warning] ", StringComparison.OrdinalIgnoreCase)
                        ? line[(line.IndexOf("[warning] ", StringComparison.OrdinalIgnoreCase) + 10)..]
                        : line;
                    WarningText = msg;
                }
            });
            _engine.RecordingSaved += (_, path) => _ui.InvokeAsync(() => OnRecordingSavedAsync(path));
            _engine.RecordingFailed += (_, args) => _ui.InvokeAsync(() => OnRecordingFailed(args));

            IsReady = SelectedEncoder is not null;
            ReadinessText = IsReady ? "Ready" : "Not ready";
        }
        catch (StreamFailureException ex)
        {
            ReadinessText = ex.Error.UserMessage;
            LastError = ex.Error;
            AppendLog(ex.Error.ToString());
        }

        // The one automatic update check per run (see UpdateService for the policy).
        await RunUpdateCheckAsync(startup: true);
    }

    public async ValueTask DisposeAsync()
    {
        _windowListTimer?.Stop();
        _performance?.Dispose();
        _snapshotTimer.Stop();
        _fullscreenTimer?.Stop();
        if (_saveTimer.IsEnabled)
        {
            SaveNow();
        }

        if (_engine is not null)
        {
            await _engine.DisposeAsync();
        }

        _hotkeys.Dispose();
        _levelMonitor.Dispose();
        foreach (var (_, monitor) in _channelMeters.Values)
        {
            monitor.Dispose();
        }

        _channelMeters.Clear();
        await Webcam.DisposeAsync();
    }

    // ---- Persistence -----------------------------------------------------------------------

    private static readonly HashSet<string> PersistedProperties =
    [
        nameof(SelectedSourceKind), nameof(SelectedMonitor), nameof(SelectedWindow), nameof(UseDesktopDuplication), nameof(CaptureCursor),
        nameof(SystemAudioEnabled), nameof(SelectedOutputDevice), nameof(SystemAudioVolume),
        nameof(MicrophoneEnabled), nameof(SelectedInputDevice), nameof(MicrophoneVolume), nameof(MicrophoneBoostDb), nameof(SelectedNoiseRemoval),
        nameof(SelectedEncoder), nameof(SelectedResolution), nameof(SelectedFrameRate), nameof(VideoBitrateKbps),
        nameof(KeyframeIntervalSeconds), nameof(AudioBitrateKbps), nameof(EncoderPreset),
        nameof(SelectedDestinationKind), nameof(SelectedPlatform), nameof(ServerUrl), nameof(SelectedNetwork), nameof(SelectedTheme),
        nameof(SelectedProxyKind), nameof(ProxyHost), nameof(ProxyPortText), nameof(ProxyUsername),
        nameof(RecordingFolder), nameof(RecordWhenLive), nameof(SelectedRecordingQuality), nameof(RecordingBitrateKbps), nameof(RemuxRecordingsToMp4),
        nameof(VerticalRecordingEnabled), nameof(SelectedVerticalScene), nameof(SelectedVerticalSize), nameof(VerticalRecordingBitrateKbps),
    ];

    protected override void OnPropertyChanged(System.ComponentModel.PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.PropertyName is { } name && PersistedProperties.Contains(name))
        {
            ScheduleSave();
        }

        if (e.PropertyName is nameof(SelectedSourceKind) or nameof(SelectedMonitor) or nameof(SelectedWindow) && IsPreviewVisible)
        {
            _ = RefreshEditorBackgroundAsync();
        }

        // The game's own fader follows the captured window; desktop and microphone meters follow their devices.
        if (e.PropertyName is nameof(SelectedSourceKind) or nameof(SelectedWindow) or nameof(SelectedOutputDevice) or nameof(SelectedInputDevice)
            && Webcam is not null)
        {
            RefreshMixerChannels();
        }

        if (e.PropertyName is nameof(SelectedSourceKind) or nameof(SelectedWindow) or nameof(IsStreamPageVisible) or nameof(State))
        {
            UpdateFullscreenWatch();
        }

        // The Capture card is the active scene's capture; while live the stream follows it.
        if (e.PropertyName is nameof(SelectedSourceKind) or nameof(SelectedMonitor) or nameof(SelectedWindow)
            or nameof(UseDesktopDuplication) or nameof(CaptureCursor))
        {
            OnCaptureCardChanged();
        }

        if (e.PropertyName is nameof(SeparateGameAudio))
        {
            ScheduleLiveSourceSwitch();
        }

        if (e.PropertyName is nameof(SystemAudioEnabled))
        {
            OnPropertyChanged(nameof(GameSoundOnly));
        }

        if (e.PropertyName is nameof(State))
        {
            UpdateWindowWatch();
            if (!IsActive)
            {
                _liveGains.Reset();
            }
        }

        // The constructor sets defaults before the studio exists.
        if (Webcam is null)
        {
            return;
        }

        if (e.PropertyName is nameof(SelectedResolution) && SelectedResolution is { } r)
        {
            Webcam.SetResolution(r.Width, r.Height);
        }

        if (e.PropertyName is nameof(SelectedSourceKind) or nameof(SelectedMonitor) or nameof(SelectedWindow))
        {
            RefreshVerticalPreviewState();
        }

        if (e.PropertyName is nameof(SelectedResolution) or nameof(RecordWhenLive) or nameof(SelectedRecordingQuality)
            or nameof(RecordingBitrateKbps) or nameof(VerticalRecordingEnabled) or nameof(SelectedVerticalScene)
            or nameof(SelectedVerticalSize) or nameof(VerticalRecordingBitrateKbps))
        {
            NotifyRecordingSummaryChanged();
            RefreshVerticalPreviewState();
            if (IsPreviewVisible && e.PropertyName is nameof(VerticalRecordingEnabled) or nameof(SelectedVerticalScene))
            {
                _ = RefreshEditorBackgroundAsync();
            }
        }

        if (e.PropertyName is nameof(State))
        {
            RefreshVerticalPreviewState();
        }

        if (e.PropertyName is nameof(SelectedInputDevice))
        {
            UpdateAudioLevelMonitor();
        }
    }

    // ---- Recording -------------------------------------------------------------------------

    [ObservableProperty]
    public partial string RecordingFolder { get; set; } = RecordingFiles.DefaultFolder;

    /// <summary>Every stream is also saved to a file.</summary>
    [ObservableProperty]
    public partial bool RecordWhenLive { get; set; }

    public IReadOnlyList<RecordingQualityOption> RecordingQualities => RecordingQualityOption.All;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCustomRecordingQuality), nameof(ShowSoftwareExtraOutputWarning))]
    public partial RecordingQualityOption SelectedRecordingQuality { get; set; }

    [ObservableProperty]
    public partial int RecordingBitrateKbps { get; set; } = 12000;

    public bool IsCustomRecordingQuality => SelectedRecordingQuality.IsCustom;

    public bool ShowSoftwareExtraOutputWarning => SelectedEncoder?.Kind == EncoderKind.Software && (IsCustomRecordingQuality || VerticalRecordingEnabled);

    partial void OnSelectedRecordingQualityChanged(RecordingQualityOption value)
    {
        if (!_loading && value.IsCustom)
        {
            RecordingBitrateKbps = value.DefaultBitrateKbps;
        }
    }

    [ObservableProperty]
    public partial bool RemuxRecordingsToMp4 { get; set; }

    /// <summary>Where the last recording was saved, shown under the Record button.</summary>
    [ObservableProperty]
    public partial string? LastRecordingText { get; set; }

    [RelayCommand]
    private void ChooseRecordingFolder()
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "Folder for recordings", InitialDirectory = Directory.Exists(RecordingFolder) ? RecordingFolder : null };
        if (dialog.ShowDialog() == true)
        {
            RecordingFolder = dialog.FolderName;
        }
    }

    [RelayCommand]
    private void OpenRecordingFolder()
    {
        try
        {
            Directory.CreateDirectory(RecordingFolder);
            Process.Start(new ProcessStartInfo("explorer.exe") { ArgumentList = { RecordingFolder }, UseShellExecute = false });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            AppendLog("The recordings folder could not be opened: " + ex.Message);
        }
    }

    private readonly List<string> _sessionSavedFiles = [];

    /// <summary>A recording file was closed: report it, and turn it into an MP4 when asked to.</summary>
    private async Task OnRecordingSavedAsync(string path)
    {
        AppendLog("Recording saved: " + path);
        var name = Path.GetFileName(path);
        var index = _sessionSavedFiles.Count;
        _sessionSavedFiles.Add(name);
        LastRecordingText = FormatSavedFiles(_sessionSavedFiles);
        if (!RemuxRecordingsToMp4 || _engine is null)
        {
            return;
        }

        LastRecordingText = "Making an MP4 of " + name + "…";
        var ffmpeg = _engine.Installation.Path;
        var mp4 = await Task.Run(() => FfmpegRemuxer.RemuxToMp4Async(ffmpeg, path));
        if (mp4 is not null)
        {
            _sessionSavedFiles[index] = Path.GetFileName(mp4);
        }

        LastRecordingText = mp4 is null
            ? FormatSavedFiles(_sessionSavedFiles) + " (the MP4 copy failed; the MKV was kept)"
            : FormatSavedFiles(_sessionSavedFiles);
        AppendLog(mp4 is null ? "MP4 copy failed; kept " + path : "Recording saved as MP4: " + mp4);
    }

    private static string FormatSavedFiles(List<string> files) => files.Count switch
    {
        0 => string.Empty,
        1 => "Saved " + files[0],
        _ => "Saved " + string.Join(" and ", files),
    };

    private void OnRecordingFailed(RecordingFailedEventArgs e)
    {
        var label = string.Equals(e.OutputName, "vertical", StringComparison.Ordinal) ? "Vertical recording" : "Recording";
        var msg = $"{label} stopped: {e.Error.UserMessage} The stream continues.";
        AppendLog(msg);
        WarningText = msg;
        if (string.Equals(e.OutputName, "vertical", StringComparison.Ordinal))
        {
            _liveVerticalSceneId = null;
            RefreshVerticalPreviewState();
        }
        else if (string.Equals(e.OutputName, "recording", StringComparison.Ordinal))
        {
            _mainRecording = false;
            OnPropertyChanged(nameof(IsMainRecording));
        }
    }

    private void ScheduleSave()
    {
        if (_loading)
        {
            return;
        }

        _saveTimer.Stop();
        _saveTimer.Start();
    }

    private void SaveNow()
    {
        _saveTimer.Stop();
        _settingsStore.Save(CurrentSettings());
    }

    /// <summary>Everything on screen, as it would be saved.</summary>
    internal LinkastSettings CurrentSettings()
    {
        _profiles[_activePlatform] = new DestinationProfile
        {
            ServerUrl = ServerUrl,
            DestinationKind = SelectedDestinationKind.Kind,
        };

        return new()
        {
            Theme = SelectedTheme.Theme,
            Stream = new StreamSettings
            {
                SourceKind = SelectedSourceKind.Kind.ToString(),
                MonitorDeviceName = SelectedMonitor?.DeviceName,
                WindowTitle = SelectedWindow?.Title,
                WindowProcess = SelectedWindow?.ProcessName,
                UseDesktopDuplication = UseDesktopDuplication,
                CaptureCursor = CaptureCursor,
                SystemAudioEnabled = SystemAudioEnabled,
                SystemAudioDeviceId = SelectedOutputDevice?.Id,
                SystemAudioVolume = SystemAudioVolume,
                MicrophoneEnabled = MicrophoneEnabled,
                MicrophoneDeviceId = SelectedInputDevice?.Id,
                MicrophoneVolume = MicrophoneVolume,
                MicrophoneNoiseSuppression = MicrophoneNoiseSuppression,
                MicrophoneNoiseRemoval = MicrophoneNoiseRemoval,
                MicrophoneBoostDb = MicrophoneBoostDb,
                AppAudio = AppAudioSources.Count == 0 ? [] : [.. AppAudioSources],
                EncoderId = SelectedEncoder?.Id ?? _loaded.Stream.EncoderId,
                Width = SelectedResolution.Width,
                Height = SelectedResolution.Height,
                FrameRate = SelectedFrameRate,
                VideoBitrateKbps = VideoBitrateKbps,
                KeyframeIntervalSeconds = KeyframeIntervalSeconds,
                AudioBitrateKbps = AudioBitrateKbps,
                EncoderPreset = EncoderPreset,
                Destinations = new Dictionary<StreamPlatform, DestinationProfile>(_profiles),
                DestinationKind = SelectedDestinationKind.Kind,
                Platform = SelectedPlatform.Platform,
                ServerUrl = ServerUrl,
                NetworkInterfaceId = SelectedNetwork?.Id,
                NetworkInterfaceName = SelectedNetwork?.IsAutomatic == false ? SelectedNetwork.Name : null,
                ProxyKind = SelectedProxyKind.Kind,
                ProxyHost = ProxyHost.Trim(),
                ProxyPort = ProxyPortValid ? int.Parse(ProxyPortText.Trim(), System.Globalization.CultureInfo.InvariantCulture) : 10808,
                ProxyUsername = string.IsNullOrWhiteSpace(ProxyUsername) ? null : ProxyUsername.Trim(),
                RecordingFolder = RecordingFolder == RecordingFiles.DefaultFolder ? null : RecordingFolder,
                RecordWhenLive = RecordWhenLive,
                RemuxRecordingsToMp4 = RemuxRecordingsToMp4,
                RecordingQuality = SelectedRecordingQuality.Quality,
                RecordingWidth = SelectedRecordingQuality.IsCustom ? SelectedRecordingQuality.Width : _loaded.Stream.RecordingWidth,
                RecordingHeight = SelectedRecordingQuality.IsCustom ? SelectedRecordingQuality.Height : _loaded.Stream.RecordingHeight,
                RecordingBitrateKbps = RecordingBitrateKbps,
                VerticalRecordingEnabled = VerticalRecordingEnabled,
                VerticalRecordingSceneId = SelectedVerticalScene?.Id ?? _pendingVerticalSceneId,
                VerticalRecordingWidth = SelectedVerticalSize.Width,
                VerticalRecordingHeight = SelectedVerticalSize.Height,
                VerticalRecordingBitrateKbps = VerticalRecordingBitrateKbps,
                ShowVerticalPreview = VerticalPreview.ShowPreview,
                ShowVerticalSafeZones = VerticalPreview.ShowSafeZones,
                ShowVerticalCropFrame = VerticalPreview.ShowCropFrameOnMain,
                StartSceneId = StartSceneChoice?.Id,
                EndSceneId = EndSceneChoice?.Id,
                EndSceneSeconds = EndSceneSeconds,
                SeparateGameAudio = SeparateGameAudio,
                ChannelVolumes = new Dictionary<string, double>(_channelVolumes),
                MutedChannels = [.. _mutedChannels.Order(StringComparer.Ordinal)],
            },
            Webcam = Webcam.ToSettings(),
            Overlays = Overlays.ToSettings(),
            Hotkeys = Hotkeys.ToSettings(),
            CustomPresets = Webcam.CustomPresets,
        };
    }

    private void ApplyStreamSettings(StreamSettings s)
    {
        if (Enum.TryParse<VideoSourceKind>(s.SourceKind, out var kind))
        {
            SelectedSourceKind = SourceKinds.FirstOrDefault(k => k.Kind == kind) ?? SourceKinds[0];
        }

        SelectedMonitor = Monitors.FirstOrDefault(m => m.DeviceName == s.MonitorDeviceName) ?? SelectedMonitor;
        SelectedWindow = Windows.FirstOrDefault(w => w.Title == s.WindowTitle && w.ProcessName == s.WindowProcess)
            ?? Windows.FirstOrDefault(w => w.ProcessName is not null && w.ProcessName == s.WindowProcess)
            ?? SelectedWindow;
        UseDesktopDuplication = s.UseDesktopDuplication;
        CaptureCursor = s.CaptureCursor;
        SystemAudioEnabled = s.SystemAudioEnabled;
        SelectedOutputDevice = OutputDevices.FirstOrDefault(d => d.Id == s.SystemAudioDeviceId) ?? SelectedOutputDevice;
        SystemAudioVolume = s.SystemAudioVolume;
        MicrophoneEnabled = s.MicrophoneEnabled;
        SelectedInputDevice = InputDevices.FirstOrDefault(d => d.Id == s.MicrophoneDeviceId) ?? SelectedInputDevice;
        MicrophoneVolume = s.MicrophoneVolume;
        MicrophoneBoostDb = s.MicrophoneBoostDb;
        SelectedNoiseRemoval = NoiseRemovalOption.For(s.MicrophoneNoiseRemoval ?? (s.MicrophoneNoiseSuppression ? NoiseRemoval.Standard : NoiseRemoval.Off));
        var streamWidth = s.Width == 854 && s.Height == 480 ? 852 : s.Width;
        SelectedResolution = Resolutions.FirstOrDefault(r => r.Width == streamWidth && r.Height == s.Height) ?? Resolutions[0];
        SelectedFrameRate = FrameRates.Contains(s.FrameRate) ? s.FrameRate : 60;
        VideoBitrateKbps = s.VideoBitrateKbps;
        KeyframeIntervalSeconds = s.KeyframeIntervalSeconds;
        AudioBitrateKbps = s.AudioBitrateKbps;
        EncoderPreset = s.EncoderPreset;
        _profiles.Clear();
        foreach (var (p, prof) in s.Destinations)
        {
            _profiles[p] = prof;
        }

        var resolvedPlatform = s.Platform;
        if (s.Destinations.Count == 0 && resolvedPlatform == StreamPlatform.Custom && !string.IsNullOrWhiteSpace(s.ServerUrl))
        {
            resolvedPlatform = StreamPlatforms.Detect(s.ServerUrl);
        }

        _activePlatform = resolvedPlatform;
        if (!_profiles.ContainsKey(_activePlatform))
        {
            _profiles[_activePlatform] = new DestinationProfile
            {
                ServerUrl = s.ServerUrl,
                DestinationKind = s.DestinationKind,
            };
        }

        SelectedDestinationKind = DestinationKinds.FirstOrDefault(d => d.Kind == s.DestinationKind) ?? DestinationKinds[0];
        ServerUrl = s.ServerUrl;
        SelectedPlatform = StreamPlatforms.Get(resolvedPlatform);
        RecordingFolder = string.IsNullOrWhiteSpace(s.RecordingFolder) ? RecordingFiles.DefaultFolder : s.RecordingFolder;
        RecordWhenLive = s.RecordWhenLive;
        RemuxRecordingsToMp4 = s.RemuxRecordingsToMp4;
        SelectedRecordingQuality = RecordingQualityOption.For(s.RecordingQuality, s.RecordingWidth, s.RecordingHeight);
        RecordingBitrateKbps = s.RecordingBitrateKbps;
        VerticalRecordingEnabled = s.VerticalRecordingEnabled;
        _pendingVerticalSceneId = s.VerticalRecordingSceneId;
        SelectedVerticalSize = VerticalResolutionOption.For(s.VerticalRecordingWidth, s.VerticalRecordingHeight);
        VerticalRecordingBitrateKbps = s.VerticalRecordingBitrateKbps;
        VerticalPreview.ShowPreview = s.ShowVerticalPreview;
        VerticalPreview.ShowSafeZones = s.ShowVerticalSafeZones;
        VerticalPreview.ShowCropFrameOnMain = s.ShowVerticalCropFrame;
        _defaultCapture = CardCapture();
        RebuildVerticalScenes(s.VerticalRecordingSceneId);
        RefreshVerticalPreviewState(rebuildItems: true);
        EndSceneSeconds = s.EndSceneSeconds;
        SeparateGameAudio = s.SeparateGameAudio;
        _channelVolumes.Clear();
        foreach (var (key, volume) in s.ChannelVolumes)
        {
            _channelVolumes[key] = volume;
        }

        _mutedChannels.Clear();
        _mutedChannels.UnionWith(s.MutedChannels);
        LoadAppAudio(s.AppAudio);
        RefreshMixerChannels();
        _pendingSceneChoices = (s.StartSceneId, s.EndSceneId);
        SelectedProxyKind = ProxyKinds.First(k => k.Kind == s.ProxyKind);
        ProxyHost = s.ProxyHost;
        ProxyPortText = s.ProxyPort.ToString(System.Globalization.CultureInfo.InvariantCulture);
        ProxyUsername = s.ProxyUsername ?? string.Empty;
        _savedNetworkId = s.NetworkInterfaceId;
        _savedNetworkName = s.NetworkInterfaceName;
        SelectedNetwork = NetworkOption.Automatic;
        if (_savedNetworkId is not null)
        {
            SelectedNetwork = new NetworkOption(_savedNetworkId, _savedNetworkName ?? "Selected network", null);
        }

        RefreshNetworks();
    }

    // ---- Live scene changes ----------------------------------------------------------------

    /// <summary>
    /// Sends the newest placement (or hide) of a camera to the running stream; intermediate drag
    /// positions are coalesced per camera.
    /// </summary>
    private void QueueLiveMove(CameraLayerViewModel layer)
    {
        if (_engine is null || State != StreamState.Live)
        {
            return;
        }

        if (!_liveLayerIds.Contains(layer.LayerId))
        {
            if (layer.IsShown && layer.HasCamera)
            {
                Webcam.Notice = $"{layer.Name} will appear the next time you go live.";
            }

            return;
        }

        _pendingMoves[layer.LayerId] = layer.IsShown ? layer.Placement : null;
        _ = SendPendingMovesAsync();
    }

    /// <summary>
    /// Runs the web overlays' pages only while they are needed (the preview is on screen or a stream is
    /// running), so they cost nothing otherwise, and refreshes their picture in the preview once a second.
    /// </summary>
    private async Task SyncWebOverlaysAsync()
    {
        if (_syncingWebOverlays)
        {
            return;
        }

        _syncingWebOverlays = true;
        try
        {
            var webs = Overlays.Items.Where(o => o.IsWeb && o.HasUrl).ToList();
            var needed = IsActive || IsStreamPageVisible || IsPreviewVisible;
            await _webOverlays.KeepOnlyAsync(needed ? [.. webs.Select(w => w.LayerId)] : []);
            if (!needed)
            {
                return;
            }

            foreach (var web in webs)
            {
                var renderer = await _webOverlays.EnsureAsync(web.LayerId, web.Url!, web.PageWidth, web.PageHeight);
                web.Problem = _webOverlays.ProblemOf(web.LayerId);
                if (renderer is not null && (IsStreamPageVisible || IsPreviewVisible))
                {
                    web.SetSnapshot(renderer.Snapshot());
                }
            }
        }
        finally
        {
            _syncingWebOverlays = false;
        }
    }

    /// <summary>
    /// An overlay moved, appeared or disappeared, or the away screen was switched. While live this uses
    /// the same instant path as camera moves; an overlay added after going live needs a restart, offered once.
    /// </summary>
    private void OnOverlayLiveChanged(OverlayLiveChange change)
    {
        if (!IsActive)
        {
            return;
        }

        if (!_liveLayerIds.Contains(change.LayerId))
        {
            if (change.Placement is not null)
            {
                OfferRestartForNewOverlay(change.LayerId);
            }

            return;
        }

        _pendingMoves[change.LayerId] = change.Placement;
        _ = SendPendingMovesAsync();
    }

    /// <summary>
    /// FFmpeg's inputs are fixed when it starts, so an overlay added while live can only show after a
    /// restart. Asked once per overlay; a web overlay waits until it has a link.
    /// </summary>
    private void OfferRestartForNewOverlay(string layerId)
    {
        var item = Overlays.Items.FirstOrDefault(o => o.LayerId == layerId);
        if (item is null || (item.IsWeb && !item.HasUrl) || !_restartOffered.Add(layerId))
        {
            return;
        }

        var restart = Views.ConfirmDialog.Ask(
            "Show the new overlay",
            $"\"{item.Name}\" isn't part of the running stream yet. The stream has to restart to show it, which takes a few seconds; viewers see a short break.",
            "Restart stream",
            "Later");
        if (!restart)
        {
            AppendLog($"\"{item.Name}\" will appear the next time you go live.");
            return;
        }

        _ = _ui.BeginInvoke(async () =>
        {
            AppendLog($"Restarting the stream to show \"{item.Name}\".");
            _keepStreamOrientation = _liveStreamSize.Width >= _liveStreamSize.Height ? OutputOrientation.Landscape : OutputOrientation.Vertical;
            await StopAsync();
            await StartAsync();
        }, DispatcherPriority.Background);
    }


    /// <summary>The last trim sent to the running stream for each layer.</summary>
    private readonly Dictionary<string, NormalizedRect> _sentCrops = new(StringComparer.Ordinal);

    private NormalizedRect? CropOf(string layerId) =>
        Webcam.Layers.FirstOrDefault(l => l.LayerId == layerId)?.Crop
        ?? Overlays.Items.FirstOrDefault(o => o.LayerId == layerId)?.Crop;

    private async Task SendPendingMovesAsync()
    {
        if (_moveInFlight || _engine is null)
        {
            return;
        }

        _moveInFlight = true;
        try
        {
            while (_pendingMoves.Count > 0)
            {
                var (id, placement) = _pendingMoves.First();
                _pendingMoves.Remove(id);
                var ok = placement is { } p
                    ? await _engine.MoveLayerAsync(id, p)
                    : await _engine.HideLayerAsync(id);

                // A trim travels with the move (an Alt-drag changes both); sent only when it changed.
                if (ok && placement is not null && CropOf(id) is { } crop && (!_sentCrops.TryGetValue(id, out var sent) || sent != crop))
                {
                    ok = await _engine.SetLayerCropAsync(id, crop);
                    _sentCrops[id] = crop;
                }

                if (!ok)
                {
                    AppendLog("The change will apply the next time you go live.");
                    _pendingMoves.Clear();
                    break;
                }
            }
        }
        finally
        {
            _moveInFlight = false;
        }
    }

    /// <summary>
    /// Decides whether a scene switch can happen. Offline it always can. Live, every scene is already in the
    /// stream, so the switch is instant: the cameras move here, and the game, overlays, scene pictures and
    /// sounds follow in <see cref="OnActiveSceneChanged"/>; a scene of the other orientation is boxed in the
    /// stream's shape. Only a camera that was switched on after going live needs a short restart, which the
    /// user confirms first.
    /// </summary>
    private Task<bool> OnLayoutSwitchingAsync(SceneLayout from, SceneLayout to)
    {
        if (_engine is null || !IsActive)
        {
            return Task.FromResult(true);
        }

        var shown = Webcam.Layers.Where(l => l.HasCamera && to.CameraPlacements.ContainsKey(l.LayerId));
        if (State == StreamState.Live && shown.All(l => _liveCameraIds.Contains(l.LayerId)))
        {
            foreach (var id in _liveCameraIds)
            {
                _pendingMoves[id] = to.CameraPlacements.TryGetValue(id, out var p) ? p : null;
            }

            _ = SendPendingMovesAsync();
            AppendLog($"Scene: {to.Name}");
            return Task.FromResult(true);
        }

        var reason = State == StreamState.Live
            ? $"'{to.Name}' shows a camera that isn't in the current stream."
            : "The stream isn't fully live yet.";
        var restart = Views.ConfirmDialog.Ask(
            "Switch scene",
            reason + " The stream has to restart to apply it, which takes a few seconds; viewers see a short break.",
            "Restart and switch",
            "Stay on this scene");
        if (!restart)
        {
            return Task.FromResult(false);
        }

        // The studio applies the scene as soon as this returns; the restart then picks it up.
        _ = _ui.BeginInvoke(async () =>
        {
            AppendLog($"Restarting the stream for scene '{to.Name}'.");
            _keepStreamOrientation = _liveStreamSize.Width >= _liveStreamSize.Height ? OutputOrientation.Landscape : OutputOrientation.Vertical;
            await StopAsync();
            await StartAsync();
        }, DispatcherPriority.Background);
        return Task.FromResult(true);
    }

    /// <summary>Meters the microphone only while a camera that is on uses audio-reactive effects.</summary>
    private void UpdateAudioLevelMonitor()
    {
        if (Webcam.NeedsAudioLevel)
        {
            _levelMonitor.Start(SelectedInputDevice?.Id);
            Webcam.AudioProblem = _levelMonitor.Problem;
        }
        else
        {
            _levelMonitor.Stop();
            Webcam.AudioProblem = null;
        }
    }

    private async Task RefreshEditorBackgroundAsync()
    {
        var kind = SelectedSourceKind.Kind;
        var monitor = SelectedMonitor;
        var window = SelectedWindow;
        if (kind is VideoSourceKind.CameraOnly or VideoSourceKind.TestPattern)
        {
            Webcam.EditorBackground = null;
        }
        else
        {
            var frame = await Task.Run(() => kind == VideoSourceKind.Window && window is not null
                ? ScreenSnapshot.CaptureWindow(window.Handle)
                : monitor is not null ? ScreenSnapshot.CaptureMonitor(monitor) : null);
            if (frame is not null)
            {
                var bitmap = System.Windows.Media.Imaging.BitmapSource.Create(frame.Width, frame.Height, 96, 96,
                    System.Windows.Media.PixelFormats.Bgra32, null, frame.Pixels, frame.Stride);
                bitmap.Freeze();
                Webcam.EditorBackground = bitmap;
            }
        }

        await RefreshVerticalGamePictureAsync();
    }

    private async Task RefreshVerticalGamePictureAsync()
    {
        if (VerticalPreview is null || !VerticalRecordingEnabled || !VerticalPreview.ShowPreview
            || VerticalPreview.Scene is not { } vScene || !vScene.ShowCapture)
        {
            VerticalPreview?.GamePicture = null;
            return;
        }

        var vCap = CaptureOf(vScene);
        var mainCap = CaptureOf(Webcam.ActiveLayout);
        if (SameCaptureTarget(vCap, mainCap) && Webcam.EditorBackground is not null)
        {
            VerticalPreview.GamePicture = Webcam.EditorBackground;
            return;
        }

        var frame = await Task.Run(() => vCap.Kind switch
        {
            SceneCaptureKind.Display when FindMonitor(vCap) is { } mon => ScreenSnapshot.CaptureMonitor(mon),
            SceneCaptureKind.Window when FindWindow(vCap) is { } win && VideoSourceCatalog.IsWindowCapturable(win.Handle) => ScreenSnapshot.CaptureWindow(win.Handle),
            _ => null,
        });

        if (frame is null)
        {
            VerticalPreview.GamePicture = null;
            return;
        }

        var bmp = System.Windows.Media.Imaging.BitmapSource.Create(frame.Width, frame.Height, 96, 96,
            System.Windows.Media.PixelFormats.Bgra32, null, frame.Pixels, frame.Stride);
        bmp.Freeze();
        VerticalPreview.GamePicture = bmp;
    }

    private static bool SameCaptureTarget(SceneCapture a, SceneCapture b) =>
        a.Kind == b.Kind
        && a.Kind switch
        {
            SceneCaptureKind.Display => string.Equals(a.MonitorDeviceName, b.MonitorDeviceName, StringComparison.OrdinalIgnoreCase),
            SceneCaptureKind.Window => string.Equals(a.WindowProcess, b.WindowProcess, StringComparison.OrdinalIgnoreCase)
                && string.Equals(a.WindowTitle, b.WindowTitle, StringComparison.OrdinalIgnoreCase),
            SceneCaptureKind.TestPattern => true,
            _ => false,
        };

    // ---- Commands --------------------------------------------------------------------------

    [RelayCommand]
    private void RefreshSources()
    {
        // A refresh clears and refills the lists, which empties and re-selects the Capture card's boxes. That
        // is not the user choosing another capture, and a running stream must not follow it (it used to drop
        // the game for a second, or capture whatever window came first in the list).
        var before = _applyingSceneCapture;
        _applyingSceneCapture = true;
        try
        {
            Replace(Monitors, VideoSourceCatalog.ListMonitors(), ref _selectedMonitorKey, m => m.DeviceName, v => SelectedMonitor = v,
                fallback: list => list.FirstOrDefault(m => m.IsPrimary) ?? list.FirstOrDefault());
            Replace(Windows, VideoSourceCatalog.ListWindows(), ref _selectedWindowKey, w => w.Handle.ToString(CultureInfo.InvariantCulture), v => SelectedWindow = v,
                fallback: list => list.FirstOrDefault());
            KeepSceneCaptureSelected();
        }
        finally
        {
            _applyingSceneCapture = before;
        }

        try
        {
            Replace(OutputDevices, AudioDeviceCatalog.List(AudioDeviceKind.Output), ref _selectedOutputKey, d => d.Id, v => SelectedOutputDevice = v,
                fallback: list => list.FirstOrDefault(d => d.IsDefault) ?? list.FirstOrDefault());
            Replace(InputDevices, AudioDeviceCatalog.List(AudioDeviceKind.Input), ref _selectedInputKey, d => d.Id, v => SelectedInputDevice = v,
                fallback: list => list.FirstOrDefault(d => d.IsDefault) ?? list.FirstOrDefault());
        }
        catch (System.Runtime.InteropServices.COMException ex)
        {
            AppendLog("Audio devices could not be listed: " + ex.Message);
        }
    }

    /// <summary>After the lists were refilled: the card shows what the scene (or the user's pending choice) captures.</summary>
    private void KeepSceneCaptureSelected()
    {
        if (Webcam is null)
        {
            return;
        }

        var wanted = _pendingCapture ?? CaptureOf(Webcam.ActiveLayout);
        if (wanted.Kind == SceneCaptureKind.Window && FindWindow(wanted) is { } window)
        {
            SelectedWindow = window;
        }
        else if (wanted.Kind == SceneCaptureKind.Display && FindMonitor(wanted) is { } monitor)
        {
            SelectedMonitor = monitor;
        }
    }

    private DispatcherTimer? _windowListTimer;
    private bool _windowListBusy;

    /// <summary>
    /// Keeps the list of game windows current, so a game started after Linkast can be chosen without pressing
    /// Refresh (or restarting Linkast), and a restarted game is found again. Only a changed list touches the box.
    /// </summary>
    private void StartWindowListWatch()
    {
        _windowListTimer ??= new DispatcherTimer(TimeSpan.FromSeconds(3), DispatcherPriority.Background, (_, _) => _ = RefreshWindowListIfChangedAsync(), _ui);
        _windowListTimer.Start();
    }

    private async Task RefreshWindowListIfChangedAsync()
    {
        if (_loading || _windowListBusy)
        {
            return;
        }

        _windowListBusy = true;
        try
        {
            var latest = await Task.Run(VideoSourceCatalog.ListWindows);
            if (latest.Select(w => w.Handle).Order().SequenceEqual(Windows.Select(w => w.Handle).Order()))
            {
                return;
            }

            var before = _applyingSceneCapture;
            _applyingSceneCapture = true;
            try
            {
                Replace(Windows, latest, ref _selectedWindowKey, w => w.Handle.ToString(CultureInfo.InvariantCulture), v => SelectedWindow = v,
                    fallback: list => list.FirstOrDefault());
                KeepSceneCaptureSelected();
            }
            finally
            {
                _applyingSceneCapture = before;
            }
        }
        finally
        {
            _windowListBusy = false;
        }
    }

    private string? _selectedMonitorKey;
    private string? _selectedWindowKey;
    private string? _selectedOutputKey;
    private string? _selectedInputKey;

    partial void OnSelectedMonitorChanged(MonitorInfo? value) => _selectedMonitorKey = value?.DeviceName;

    partial void OnSelectedWindowChanged(WindowInfo? value) => _selectedWindowKey = value?.Handle.ToString(CultureInfo.InvariantCulture);

    partial void OnSelectedOutputDeviceChanged(AudioDevice? value)
    {
        _selectedOutputKey = value?.Id;
        UpdateStreamMeters();
    }

    partial void OnSelectedInputDeviceChanged(AudioDevice? value)
    {
        _selectedInputKey = value?.Id;
        UpdateStreamMeters();
    }

    private bool CanStart() => IsReady && !IsActive;

    [RelayCommand(CanExecute = nameof(CanStart))]
    private Task StartAsync() => StartSessionAsync(recordOnly: false);

    private bool CanToggleRecording() => IsRecordingOnly ? State != StreamState.Stopping : IsReady && !IsActive;

    /// <summary>Records without going live, or stops that recording. A stream records when "Also record" is on.</summary>
    [RelayCommand(CanExecute = nameof(CanToggleRecording))]
    private async Task ToggleRecordingAsync()
    {
        if (IsRecordingOnly)
        {
            await StopAsync();
            return;
        }

        await StartSessionAsync(recordOnly: true);
    }

    private async Task StartSessionAsync(bool recordOnly)
    {
        if (_engine is null || SelectedEncoder is null)
        {
            return;
        }

        LastError = null;
        WarningText = null;
        StopEnding();
        if (!recordOnly)
        {
            SwitchToStartScene();
        }

        // The web overlays' pages run before the stream, so their sound can be captured from their browsers.
        await EnsureWebOverlaysAsync();
        var session = BuildSession(recordOnly, out var error);
        if (session is null)
        {
            LastError = error;
            return;
        }

        // Not blocking: the engine waits for the picture and keeps trying, and the hint says why.
        if (IsWindowSource && InspectCapturedWindow())
        {
            AppendLog("The captured window is minimized; the stream starts once you switch back to it.");
        }

        LogStreamContext(session);
        _sessionSavedFiles.Clear();
        _recordOnly = recordOnly;
        _mainRecording = session.Recording is not null;
        _recording = session.Recording is not null || session.VerticalRecording is not null;
        RememberLiveSources(session, _builtVerticalSceneId);
        RefreshVerticalPreviewState();
        try
        {
            await _engine.StartAsync(session);
            if (recordOnly)
            {
                var recEnc = session.Recording!.Encoder ?? session.Encoder;
                AppendLog($"Recording to {session.Recording.Folder} with {SelectedEncoder.DisplayName}, {recEnc.Width}x{recEnc.Height}@{SelectedFrameRate}, {recEnc.VideoKbps} kbps");
                return;
            }

            AppendLog($"Starting stream to {session.Destination.ServerUrl.Host} with {SelectedEncoder.DisplayName}, {session.Encoder.Width}x{session.Encoder.Height}@{SelectedFrameRate}, {VideoBitrateKbps} kbps, {session.CameraLayers.Count} camera(s), {session.Audio.Count} sound(s), scene '{Webcam.ActiveLayout.Name}'");
        }
        catch (StreamFailureException ex)
        {
            LastError = ex.Error;
        }
        catch (InvalidOperationException ex)
        {
            AppendLog(ex.Message);
        }
    }

    private bool CanStop() => IsActive && State != StreamState.Stopping;

    [RelayCommand(CanExecute = nameof(CanStop))]
    public async Task StopAsync()
    {
        if (_engine is not null)
        {
            await _engine.StopAsync();
        }
    }

    [RelayCommand]
    private void CopyDiagnostics()
    {
        var sb = new StringBuilder();
        sb.AppendLine(CultureInfo.InvariantCulture, $"Linkast {typeof(MainViewModel).Assembly.GetName().Version}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"OS: {Environment.OSVersion} ({(Environment.Is64BitOperatingSystem ? "x64" : "x86")})");
        sb.AppendLine(CultureInfo.InvariantCulture, $"{FfmpegDescription}");
        foreach (var r in _probeResults)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"  {r.Encoder.Id}: {(r.Works ? "ok" : r.FailureReason)}");
        }

        sb.AppendLine(CultureInfo.InvariantCulture, $"State: {State}; last error: {LastError}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"Recording: when live {RecordWhenLive}, quality {SelectedRecordingQuality.Label}{(SelectedRecordingQuality.IsCustom ? $" ({RecordingBitrateKbps} kbps)" : string.Empty)}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"Vertical recording: {(VerticalRecordingEnabled ? $"on, scene '{SelectedVerticalScene?.Name ?? "none"}', {SelectedVerticalSize.Width}x{SelectedVerticalSize.Height} {VerticalRecordingBitrateKbps} kbps" : "off")}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"Scene: {Webcam.ActiveLayout.Name} ({Webcam.CanvasDescription}); scenes: {string.Join(", ", Webcam.Layouts.Select(l => l.Name))}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"Mixer: {string.Join(", ", Mixer.Channels.Select(c => $"{c.Key} {c.Volume:0}%{(c.Muted ? " muted" : string.Empty)}{(c.SceneMuted ? " scene-muted" : string.Empty)}"))}");
        foreach (var l in Webcam.Layers)
        {
            sb.AppendLine(CultureInfo.InvariantCulture,
                $"Camera '{l.Name}': {l.SelectedDevice?.Name ?? "none"}; on: {l.CameraOn}; shown: {l.IsShown}; state: {l.State}; {l.DiagnosticsText}; error: {l.CameraError}");
        }
        sb.AppendLine("Recent log:");
        foreach (var line in LogLines.TakeLast(80))
        {
            sb.AppendLine(line);
        }

        Clipboard.SetText(Redactor.Shared.Redact(sb.ToString()));
        AppendLog("Diagnostics copied to the clipboard (stream keys removed).");
    }

    [RelayCommand]
    private static void OpenLogFolder() =>
        Process.Start(new ProcessStartInfo("explorer.exe") { ArgumentList = { App.LogDirectory }, UseShellExecute = false });

    // ---- Helpers ---------------------------------------------------------------------------

    private Guid? _builtVerticalSceneId;

    private StreamSession? BuildSession(bool recordOnly, out StreamError? error)
    {
        error = null;
        _builtVerticalSceneId = null;

        // Every scene's own game, window or display; the starting scene's must be there.
        var starting = Webcam.ActiveLayout;
        if (CaptureOf(starting) is { Kind: SceneCaptureKind.Window } wanted && Resolve(wanted) is null)
        {
            error = new StreamError(ErrorCategory.Capture, "capture.window.gone",
                $"{wanted.WindowProcess ?? wanted.WindowTitle ?? "This scene's window"} isn't open. Start it and press Refresh on the Source tab, or pick another window.");
            return null;
        }

        // The stream takes the starting scene's shape, except on a restart while live, which keeps the shape
        // viewers have (a vertical scene on a landscape stream stays boxed).
        var streamOrientation = _keepStreamOrientation ?? starting.Orientation;
        _keepStreamOrientation = null;
        var preset = string.IsNullOrWhiteSpace(EncoderPreset) ? null : EncoderPreset.Trim();
        var verticalSpec = BuildVerticalRecording(streamOrientation, preset, out var verticalScene);
        _builtVerticalSceneId = verticalScene?.Id;

        var captures = BuildCaptures(starting, verticalScene?.Id);
        var video = captures.Count > 0 ? captures[0].Source : new BlankCanvasSource();
        var audio = BuildAudioSources();

        var server = new Uri("rtmp://localhost/none");
        if (!recordOnly && !Uri.TryCreate(StreamPlatforms.Normalize(ServerUrl), UriKind.Absolute, out server))
        {
            error = new StreamError(ErrorCategory.Configuration, "destination.url", "Enter a server URL such as rtmp://live.twitch.tv/app.");
            return null;
        }

        // A vertical stream is the configured resolution rotated, for example 1080 × 1920.
        var layout = new SceneLayout { Orientation = streamOrientation };
        var (streamWidth, streamHeight) = layout.CanvasSize(SelectedResolution.Width, SelectedResolution.Height);
        var encoder = new EncoderSettings(
            SelectedEncoder!.Id,
            streamWidth,
            streamHeight,
            SelectedFrameRate,
            VideoBitrateKbps,
            KeyframeIntervalSeconds,
            RateControl.ConstantBitrate,
            preset,
            AudioBitrateKbps);

        EncoderSettings? recordingEncoder = null;
        if (SelectedRecordingQuality.IsCustom)
        {
            var (recWidth, recHeight) = layout.CanvasSize(SelectedRecordingQuality.Width, SelectedRecordingQuality.Height);
            recordingEncoder = new EncoderSettings(
                SelectedEncoder.Id,
                recWidth,
                recHeight,
                SelectedFrameRate,
                RecordingBitrateKbps,
                KeyframeIntervalSeconds,
                RateControl.VariableBitrate,
                preset,
                AudioBitrateKbps);
        }

        var (canvasWidth, canvasHeight) = recordingEncoder is { } recEnc && (long)recEnc.Width * recEnc.Height > (long)streamWidth * streamHeight
            ? (recEnc.Width, recEnc.Height)
            : (streamWidth, streamHeight);

        // Every scene is in the stream, so switching between them is instant; one of the other orientation
        // is boxed in the stream's shape.
        var scenes = StreamScenes(starting).ToList();
        var cameras = BuildCameraBindings(scenes, starting);
        var media = BuildSceneMedia(scenes, starting, canvasWidth, canvasHeight);
        _liveLayerIds.Clear();
        _liveCameraIds.Clear();
        _sentCrops.Clear();
        foreach (var l in Webcam.Layers)
        {
            _sentCrops[l.LayerId] = l.Crop;
        }

        foreach (var o in Overlays.Items)
        {
            _sentCrops[o.LayerId] = o.Crop;
        }

        _restartOffered.Clear();
        var (sceneWidth, sceneHeight) = ShapedFor(starting, canvasWidth, canvasHeight);
        var overlays = Overlays.Bindings(sceneWidth, sceneHeight).ToList();
        _liveStreamSize = (streamWidth, streamHeight);
        _sentContentBox = LayerGeometry.ContentBox(streamWidth, streamHeight, sceneWidth, sceneHeight);
        if (verticalSpec is not null && verticalScene is not null)
        {
            AppendVerticalSources(verticalScene, verticalSpec, cameras, overlays, media);
        }

        _liveCameraIds.UnionWith(cameras.Select(c => c.Layer.LayerId));
        _liveLayerIds.UnionWith(_liveCameraIds);
        _liveLayerIds.UnionWith(overlays.Select(o => o.LayerId));
        _liveLayerIds.UnionWith(media.Select(m => m.LayerId));
        _liveHasScenesMedia = true;
        Webcam.Notice = null;

        var session = new StreamSession(
            video,
            audio,
            encoder,
            new Destination(SelectedDestinationKind.Label, server, StreamKey, SelectedDestinationKind.Kind),
            CurrentNetworkSelection(),
            ReconnectPolicy.Default)
        {
            // Every camera shown in the layout is included, bottom to top. The camera on/off switch
            // only makes a layer transparent, so cameras can be toggled live without a restart.
            CameraLayers = cameras,
            Overlays = overlays,
            Media = media,
            Captures = captures,
            Stack = BuildStack(starting),
            Broadcast = !recordOnly,
            CanvasWidth = canvasWidth,
            CanvasHeight = canvasHeight,
            ContentBox = _sentContentBox,
            Recording = recordOnly || RecordWhenLive
                ? new RecordingSpec(RecordingFolder) { RemuxToMp4 = RemuxRecordingsToMp4, Encoder = recordingEncoder }
                : null,
            VerticalRecording = verticalSpec,
        };

        var validationErrors = SessionValidator.Validate(session);
        if (validationErrors.Count > 0)
        {
            error = validationErrors[0];
            return null;
        }

        return session;
    }

    private void OnStateChanged(StreamStateChangedEventArgs e)
    {
        State = e.Current;
        FollowPerformance(e.Current);
        if (e.Current is StreamState.Preparing or StreamState.Connecting && e.Previous is StreamState.Idle or StreamState.Stopped or StreamState.Failed)
        {
            Stats.Begin();
            LogStreamSettings(StreamSettingsLine());
        }

        Stats.StateChanged(e);
        if (e.Error is not null && e.Current is StreamState.Failed or StreamState.Reconnecting)
        {
            LastError = e.Error;
        }

        if (e.Current == StreamState.Live)
        {
            LastError = null;
        }

        if (e.Current is StreamState.Stopped or StreamState.Failed)
        {
            FpsText = UploadText = EncoderText = "–";
            WarningText = null;
            _liveVerticalSceneId = null;
            _mainRecording = false;
            UpdateCaptureBlack(false);
            StopEnding();
        }
    }

    private void OnTelemetry(StreamTelemetry t)
    {
        Stats.Observe(t);
        ElapsedText = t.Uptime.ToString(@"hh\:mm\:ss", CultureInfo.InvariantCulture);
        ReconnectsText = t.ReconnectCount.ToString(CultureInfo.InvariantCulture);

        if (t.Encoder is { } e)
        {
            FpsText = $"{e.Fps:0.#} / {t.TargetFps}";
            EncoderText = e.Speed > 0 ? $"{e.Speed:0.00}× real time" : "–";
            DroppedText = (e.DroppedFrames + e.DuplicatedFrames).ToString(CultureInfo.InvariantCulture);
        }

        if (t.Network is { } n)
        {
            UploadText = n.OutgoingKbps > 0 ? $"{n.OutgoingKbps:0} kbps" : "–";
            InterfaceText = n.InterfaceName is null ? (n.LocalEndpoint ?? "–") : $"{n.InterfaceName}  ({n.LocalEndpoint})";
            if (n.Connected && n.InterfaceName is not null && SelectedNetwork is { IsAutomatic: false } chosen)
            {
                // The relay already refuses mismatches; this makes the verification visible.
                InterfaceText += string.Equals(n.InterfaceName, chosen.Name, StringComparison.OrdinalIgnoreCase)
                    ? "  ✓ verified: your chosen network"
                    : $"  ⚠ not '{chosen.Name}'";
            }
        }

        UpdateCaptureBlack(t.CaptureLooksBlack);
        if (t.State == StreamState.Live && t.EncoderOverloaded)
        {
            WarningText = "Encoding is falling behind. Lower the resolution or frame rate, or choose a hardware encoder.";
        }
        else if (t.State == StreamState.Live && t.Network is { BufferedBytes: > 4 * 1024 * 1024 } net && WarningText is null)
        {
            var backlogSec = (t.Encoder is { BitrateKbps: > 0 } enc)
                ? (net.BufferedBytes * 8.0 / 1000.0) / enc.BitrateKbps
                : (net.BufferedBytes / (500.0 * 1024.0));
            WarningText = $"The upload connection is falling behind (about {backlogSec:0} s waiting to send). Lower the bitrate in Settings.";
        }
        else if (t.State != StreamState.Live || (t.Network is { BufferedBytes: < 1024 * 1024 } && !t.EncoderOverloaded && WarningText?.StartsWith("The upload", StringComparison.Ordinal) == true))
        {
            WarningText = null;
        }
    }

    private void AppendLog(string line)
    {
        // Into the log file too, so a tester's report has what their Activity list showed.
        var redacted = Redactor.Shared.Redact(line);
        LogActivity(redacted);
        LogLines.Add($"{DateTime.Now:HH:mm:ss}  {redacted}");
        while (LogLines.Count > MaxLogLines)
        {
            LogLines.RemoveAt(0);
        }
    }

    private static void Replace<T>(ObservableCollection<T> target, IReadOnlyList<T> items, ref string? selectedKey, Func<T, string> key, Action<T?> select, Func<IReadOnlyList<T>, T?> fallback)
        where T : class
    {
        var keep = selectedKey;
        target.Clear();
        foreach (var i in items)
        {
            target.Add(i);
        }

        select(items.FirstOrDefault(i => key(i) == keep) ?? fallback(items));
    }
}
