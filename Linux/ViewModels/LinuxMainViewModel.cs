using System.Collections.ObjectModel;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OpenQCY_Desktop.Bluetooth;
using OpenQCY_Desktop.Bluetooth.Linux;
using OpenQCY_Desktop.Device;
using OpenQCY_Desktop.Linux.Services;
using OpenQCY_Desktop.Protocol;
using OpenQCY_Desktop.Services;
using OpenQCY_Desktop.ViewModels;

namespace OpenQCY_Desktop.Linux.ViewModels;

public partial class LinuxMainViewModel : ObservableObject
{
    private static readonly IReadOnlyDictionary<string, byte> N70EqualizerPresetIds =
        new Dictionary<string, byte>(StringComparer.Ordinal)
        {
            ["Spatial audio"] = 0,
            ["Default"] = 1,
            ["Soft stage"] = 2,
            ["Pop"] = 3,
            ["Bass boost"] = 4,
            ["Rock"] = 5,
            ["Soft"] = 6,
            ["Classical"] = 7,
        };

    private static readonly IReadOnlyDictionary<string, byte> N65EqualizerPresetIds =
        QcyN65Equalizer.Presets.ToDictionary(preset => preset.Name, preset => preset.Id, StringComparer.Ordinal);

    private static readonly IReadOnlyDictionary<string, byte> TouchActionIds =
        new Dictionary<string, byte>(StringComparer.Ordinal)
        {
            ["No action"] = 0,
            ["Play / pause"] = 1,
            ["Previous track"] = 2,
            ["Next track"] = 3,
            ["Voice assistant"] = 4,
            ["Volume up"] = 5,
            ["Volume down"] = 6,
            ["Game mode"] = 7,
            ["Noise control"] = 8,
        };

    private static readonly IReadOnlyDictionary<string, QcyNoiseCancellationMode> NoiseCancellationModeIds =
        new Dictionary<string, QcyNoiseCancellationMode>(StringComparer.Ordinal)
        {
            ["Adaptive"] = QcyNoiseCancellationMode.Adaptive,
            ["Indoor"] = QcyNoiseCancellationMode.Indoor,
            ["Commuting"] = QcyNoiseCancellationMode.Commuting,
            ["Noisy environment"] = QcyNoiseCancellationMode.Noisy,
            ["Anti-wind"] = QcyNoiseCancellationMode.AntiWind,
        };

    private static readonly string[] CanonicalNoiseModes = ["Noise cancellation", "Transparency", "Normal"];
    private static readonly string[] CanonicalNoiseCancellationModes = [.. NoiseCancellationModeIds.Keys];
    private static readonly string[] CanonicalTouchActions = [.. TouchActionIds.Keys];
    private static readonly string[] CanonicalDisconnectTimeouts = ["Never", "5 minutes", "15 minutes", "30 minutes", "1 hour"];
    private static readonly string[] CanonicalLanguageCodes = [AppLanguage.Auto, AppLanguage.Portuguese, AppLanguage.English];

    private static readonly TimeSpan RestartAutoApplyCooldown = TimeSpan.FromSeconds(60);
    private const int MaxProtocolLogEntries = 50;

    private static readonly IBrush ConnectedBrush = new ImmutableSolidColorBrush(Color.FromArgb(255, 39, 194, 130));
    private static readonly IBrush ConnectedTextBrush = new ImmutableSolidColorBrush(Color.FromArgb(255, 102, 214, 163));
    private static readonly IBrush BusyBrush = new ImmutableSolidColorBrush(Color.FromArgb(255, 255, 179, 92));
    private static readonly IBrush DisconnectedBrush = new ImmutableSolidColorBrush(Color.FromArgb(255, 108, 118, 133));
    private static readonly IBrush MutedStatusTextBrush = new ImmutableSolidColorBrush(Color.FromArgb(255, 169, 176, 187));

    private static readonly IBrush SuccessBannerBg = new ImmutableSolidColorBrush(Color.FromArgb(32, 39, 194, 130));
    private static readonly IBrush SuccessBannerBorder = new ImmutableSolidColorBrush(Color.FromArgb(88, 39, 194, 130));
    private static readonly IBrush InfoBannerBg = new ImmutableSolidColorBrush(Color.FromArgb(32, 85, 168, 255));
    private static readonly IBrush InfoBannerBorder = new ImmutableSolidColorBrush(Color.FromArgb(88, 85, 168, 255));
    private static readonly IBrush WarnBannerBg = new ImmutableSolidColorBrush(Color.FromArgb(32, 255, 179, 92));
    private static readonly IBrush WarnBannerBorder = new ImmutableSolidColorBrush(Color.FromArgb(88, 255, 179, 92));

    private readonly ProfileStore _profileStore;
    private readonly LinuxStartupService _startupService;
    private readonly IBluetoothTransport _bluetoothTransport;
    private readonly LinuxReconnectPolicy _reconnectPolicy = new();
    private readonly LinuxDiagnosticLog _diagnosticLog;
    private readonly Action<Action> _dispatchToUi;
    private readonly SemaphoreSlim _onDemandConnectLock = new(1, 1);
    private readonly List<string> _protocolLogEntries = [];
    private BluezLeConfigStatus _bluezConfig;
    private bool _hasConfirmedJieliCapabilities;
    private IBluetoothDeviceConnection? _connection;
    private QcyDeviceClient? _deviceClient;
    private QcyDeviceClient? _disconnectHandledClient;
    private IReadOnlyDictionary<string, byte> _equalizerPresetIds = N70EqualizerPresetIds;
    private CancellationTokenSource? _promptVolumeDebounce;
    private CancellationTokenSource? _channelBalanceDebounce;
    private CancellationTokenSource? _customEqualizerDebounce;
    private CancellationTokenSource? _reconnectCancellation;
    private CancellationTokenSource? _inFlightDiscoveryCts;
    private List<SavedEqualizerCurve> _savedEqualizerCurves = [];
    private CancellationTokenSource? _noiseControlCancellation;
    private DispatcherTimer? _batteryRefreshTimer;
    private QcyNoiseControlState? _pendingNoiseControl;
    private (string Label, bool Expected)? _pendingRestartVerification;
    private DateTimeOffset _lastAutoAppliedRestartAt = DateTimeOffset.MinValue;
    private long _noiseControlRequestVersion;
    private ulong? _knownBluetoothAddress;
    private ulong? _knownControlAddress;
    private ulong? _knownOtherAddress;
    private bool _isAggregateBatteryReading;
    private DateTimeOffset _lastBatteryRefresh = DateTimeOffset.MinValue;
    private string _languagePreference = AppLanguage.Auto;
    private Task? _activeDiscoveryTask;
    private bool _manualDisconnect;
    private bool _hasStarted;
    private bool _isLoading;
    private bool _isSynchronizingDevice;
    private bool _isUpdatingStartupSetting;
    private bool _isUpdatingLanguage;

    public UiStrings Text { get; } = new();

    public LinuxMainViewModel(
        IBluetoothTransport? transport = null,
        ProfileStore? profileStore = null,
        LinuxStartupService? startupService = null,
        LinuxDiagnosticLog? diagnosticLog = null,
        Action<Action>? dispatchToUi = null)
    {
        _bluetoothTransport = transport ?? new BluezBluetoothTransport();
        _profileStore = profileStore ?? new ProfileStore();
        _startupService = startupService ?? new LinuxStartupService();
        _diagnosticLog = diagnosticLog ?? new LinuxDiagnosticLog();
        _dispatchToUi = dispatchToUi ?? DispatchOnAvaloniaUiThread;
        _bluezConfig = BluezConfigDiagnostics.InspectSystemConfig();
        _diagnosticLog.Info(
            $"OpenQCY Desktop Linux starting; BlueZ LE supervision timeout={_bluezConfig.EffectiveTimeoutMs}ms " +
            $"(configured={_bluezConfig.SupervisionTimeoutUnits?.ToString() ?? "kernel-default"})");

        Text.SetPortuguese(AppLanguage.IsPortuguese(_languagePreference));
        N65Gestures =
        [
            new("Single tap", true, 0x01, 0x06, Text),
            new("Single tap", false, 0x02, 0x05, Text),
            new("Double tap", true, 0x03, 0x01, Text),
            new("Double tap", false, 0x04, 0x03, Text),
            new("Triple tap", true, 0x05, 0x02, Text),
            new("Triple tap", false, 0x06, 0x0B, Text),
            new("Press and hold", true, 0x09, 0x04, Text),
            new("Press and hold", false, 0x0A, 0x04, Text),
        ];
        foreach (var gesture in N65Gestures)
        {
            gesture.Changed += N65Gesture_Changed;
        }

        _isLoading = true;
        try
        {
            LanguageOptions = BuildLanguageOptions();
            SelectedLanguageOption = Text.LanguageOptionLabel(_languagePreference);
            NoiseModes = BuildNoiseModes();
            NoiseCancellationModes = BuildNoiseCancellationModes();
            TouchActions = BuildTouchActions();
            DisconnectTimeouts = BuildDisconnectTimeouts();
            EqualizerPresets = BuildEqualizerPresets();
            SelectedNoiseMode = Text.NoiseModeLabel("Noise cancellation");
            SelectedNoiseCancellationMode = Text.NoiseCancellationModeLabel("Adaptive");
            SelectedEqualizerPreset = Text.EqualizerPresetLabel("Default");
            LeftDoubleTap = Text.TouchActionLabel("Play / pause");
            RightDoubleTap = Text.TouchActionLabel("Next track");
            LeftLongPress = Text.TouchActionLabel("Noise control");
            RightLongPress = Text.TouchActionLabel("Voice assistant");
            DisconnectTimeout = Text.DisconnectTimeoutLabel("Never");
            ApplyIdleLocalizedTexts();

            LoadCustomEqualizerBands(QcyN65Equalizer.FactoryTuning.Bands);
        }
        finally
        {
            _isLoading = false;
        }

        LoadProfile();
        LoadStartupSetting();
    }

    [ObservableProperty]
    public partial string ActiveSection { get; set; } = "Overview";

    public bool IsOverviewSection => ActiveSection == "Overview";
    public bool IsSoundSection => ActiveSection == "Sound";
    public bool IsControlsSection => ActiveSection == "Controls";
    public bool IsConnectionSection => ActiveSection == "Connection";
    public bool IsGeneralSection => ActiveSection == "General";

    [ObservableProperty]
    public partial IReadOnlyList<string> LanguageOptions { get; set; } = [];

    [ObservableProperty]
    public partial string SelectedLanguageOption { get; set; } = "";

    [ObservableProperty]
    public partial IReadOnlyList<string> NoiseModes { get; set; } = [];

    [ObservableProperty]
    public partial IReadOnlyList<string> NoiseCancellationModes { get; set; } = [];

    [ObservableProperty]
    public partial IReadOnlyList<string> TouchActions { get; set; } = [];

    [ObservableProperty]
    public partial IReadOnlyList<string> DisconnectTimeouts { get; set; } = [];

    [ObservableProperty]
    public partial string SelectedNoiseMode { get; set; } = "Noise cancellation";

    [ObservableProperty]
    public partial string SelectedNoiseCancellationMode { get; set; } = "Adaptive";

    public bool IsNoiseCancellationSelected => CanonicalNoiseMode(SelectedNoiseMode) == "Noise cancellation";
    public bool IsTransparencySelected => CanonicalNoiseMode(SelectedNoiseMode) == "Transparency";
    public bool IsNormalNoiseSelected => CanonicalNoiseMode(SelectedNoiseMode) == "Normal";

    [ObservableProperty]
    public partial IReadOnlyList<string> EqualizerPresets { get; set; } = [];

    [ObservableProperty]
    public partial string SelectedEqualizerPreset { get; set; } = "Default";

    [ObservableProperty]
    public partial bool WearDetection { get; set; }

    [ObservableProperty]
    public partial bool LdacEnabled { get; set; } = true;

    [ObservableProperty]
    public partial bool MultipointEnabled { get; set; } = true;

    [ObservableProperty]
    public partial bool GameModeEnabled { get; set; }

    [ObservableProperty]
    public partial bool DynamicEqualizerEnabled { get; set; }

    [ObservableProperty]
    public partial bool WindReductionEnabled { get; set; } = true;

    [ObservableProperty]
    public partial bool SleepModeEnabled { get; set; }

    [ObservableProperty]
    public partial bool AutoApplyEnabled { get; set; } = true;

    [ObservableProperty]
    public partial bool RunAtStartupEnabled { get; set; }

    [ObservableProperty]
    public partial string StartupStatus { get; set; } = "";

    [ObservableProperty]
    public partial double PromptVolume { get; set; } = 64;

    public string PromptVolumeDisplay => $"{PromptVolume:F0}%";

    [ObservableProperty]
    public partial double ChannelBalance { get; set; } = 50;

    public string ChannelBalanceDisplay => Math.Round(ChannelBalance) switch
    {
        50 => T("Centered", "Centralizado"),
        < 50 => $"{T("L", "E")} {100 - Math.Round(ChannelBalance):F0}",
        _ => $"{T("R", "D")} {Math.Round(ChannelBalance):F0}",
    };

    [ObservableProperty] public partial double EqBand1 { get; set; }
    [ObservableProperty] public partial double EqBand2 { get; set; }
    [ObservableProperty] public partial double EqBand3 { get; set; }
    [ObservableProperty] public partial double EqBand4 { get; set; }
    [ObservableProperty] public partial double EqBand5 { get; set; }
    [ObservableProperty] public partial double EqBand6 { get; set; }
    [ObservableProperty] public partial double EqBand7 { get; set; }
    [ObservableProperty] public partial double EqBand8 { get; set; }
    [ObservableProperty] public partial double EqBand9 { get; set; }
    [ObservableProperty] public partial double EqBand10 { get; set; }

    public ObservableCollection<EqualizerBandViewModel> CustomEqualizerBands { get; } = [];
    public ObservableCollection<string> SavedEqualizerCurves { get; } = [];
    public IReadOnlyList<GestureViewModel> N65Gestures { get; }

    [ObservableProperty]
    public partial bool IsLeftEarbudSelected { get; set; } = true;

    public bool IsRightEarbudSelected => !IsLeftEarbudSelected;

    public IReadOnlyList<GestureViewModel> SelectedEarbudGestures =>
        N65Gestures.Where(gesture => gesture.IsLeft == IsLeftEarbudSelected).ToArray();

    [ObservableProperty] public partial double CustomEqualizerBandCount { get; set; }
    [ObservableProperty] public partial string? SelectedSavedEqualizerCurve { get; set; }
    [ObservableProperty] public partial string EqualizerCurveName { get; set; } = "";

    [ObservableProperty] public partial string LeftDoubleTap { get; set; } = "Play / pause";
    [ObservableProperty] public partial string RightDoubleTap { get; set; } = "Next track";
    [ObservableProperty] public partial string LeftLongPress { get; set; } = "Noise control";
    [ObservableProperty] public partial string RightLongPress { get; set; } = "Voice assistant";
    [ObservableProperty] public partial string DisconnectTimeout { get; set; } = "Never";

    [ObservableProperty] public partial string SaveStatus { get; set; } = "";
    [ObservableProperty] public partial string DiscoveryStatus { get; set; } = "";
    [ObservableProperty] public partial string DeviceName { get; set; } = "QCY MeloBuds";
    [ObservableProperty] public partial string ConnectionStatus { get; set; } = "";
    [ObservableProperty] public partial string FirmwareVersion { get; set; } = "—";
    [ObservableProperty] public partial string LeftBatteryDisplay { get; set; } = "—";
    [ObservableProperty] public partial string RightBatteryDisplay { get; set; } = "—";
    [ObservableProperty] public partial string CaseBatteryDisplay { get; set; } = "—";
    [ObservableProperty] public partial string BatteryStatus { get; set; } = "";
    [ObservableProperty] public partial double LeftBattery { get; set; }
    [ObservableProperty] public partial double RightBattery { get; set; }
    [ObservableProperty] public partial double CaseBattery { get; set; }
    [ObservableProperty] public partial bool IsDeviceConnected { get; set; }
    [ObservableProperty] public partial bool IsBusy { get; set; }
    [ObservableProperty] public partial bool IsReconnecting { get; set; }
    [ObservableProperty] public partial string ProtocolLogText { get; set; } = "";
    [ObservableProperty] public partial bool WearDetectionSupported { get; set; }
    [ObservableProperty] public partial bool EqualizerSupported { get; set; }
    [ObservableProperty] public partial bool EqualizerPresetsSupported { get; set; }
    [ObservableProperty] public partial string EqualizerCapabilityStatus { get; set; } = "";
    [ObservableProperty] public partial bool KeyFunctionsSupported { get; set; }
    [ObservableProperty] public partial bool IsN65Model { get; set; }

    public bool IsN70Model => !IsN65Model;
    public bool IsNotBusy => !IsBusy;
    public bool ShowActivityBar => IsBusy || IsReconnecting;
    public bool HasFirmwareVersion => !string.IsNullOrWhiteSpace(FirmwareVersion) && FirmwareVersion != "—";
    public bool ShowBluezQuickFixButton => IsLowBluezSupervisionTimeout && !IsDeviceConnected;
    public string ModelLabel => IsN65Model ? "MeloBuds N65" : "MeloBuds N70";
    public string WindowTitle => $"OpenQCY Desktop · {ModelLabel}";
    public bool ShowCancellationModes => IsNoiseCancellationSelected && !IsN65Model;
    public bool IsLowBluezSupervisionTimeout => _bluezConfig.IsLowSupervisionTimeout;
    public string BluezRecommendedFixCommand => BluezConfigDiagnostics.RecommendedFixCommand;
    public string BluezTimeoutDiagnosticText => _bluezConfig.IsLowSupervisionTimeout
        ? T(
            $"Detected {_bluezConfig.EffectiveTimeoutMs} ms LE supervision timeout (kernel default is 420 ms, which can drop BLE links under A2DP/Wi-Fi coexistence). Run the command below once to raise it to {BluezConfigDiagnostics.RecommendedSupervisionTimeoutUnits * 10} ms:",
            $"Timeout de supervisão BLE detectado em {_bluezConfig.EffectiveTimeoutMs} ms (o padrão do kernel é 420 ms, o que pode derrubar o link BLE com áudio A2DP/Wi-Fi). Execute o comando abaixo uma vez para aumentar para {BluezConfigDiagnostics.RecommendedSupervisionTimeoutUnits * 10} ms:")
        : T(
            $"BlueZ LE supervision timeout is {_bluezConfig.EffectiveTimeoutMs} ms (OK).",
            $"Timeout de supervisão BLE do BlueZ em {_bluezConfig.EffectiveTimeoutMs} ms (OK).");

    internal Func<DateTimeOffset> UtcNow { get; set; } = () => DateTimeOffset.UtcNow;
    internal Func<string, Task>? CopyToClipboardAsync { get; set; }
    internal Func<BluezLeConfigStatus>? InspectBluezConfig { get; set; }
    internal bool IsAutoReconnectPaused => _reconnectPolicy.IsAutoReconnectPaused;
    internal int ConsecutiveUnstableDrops => _reconnectPolicy.ConsecutiveUnstableDrops;
    internal bool HasPendingRestartVerification => _pendingRestartVerification is not null;

    public string GameModeDescription => IsN65Model
        ? T(
            "Low latency for games and videos. Changing it briefly restarts the earbuds' connection.",
            "Baixa latência para jogos e vídeos. Alterar reinicia brevemente a conexão dos fones.")
        : T(
            "Prioritizes low latency for games and videos on your PC.",
            "Prioriza baixa latência para jogos e vídeos no PC.");

    public IBrush ConnectionIndicatorBrush => IsDeviceConnected
        ? ConnectedBrush
        : (IsBusy || IsReconnecting)
            ? BusyBrush
            : DisconnectedBrush;

    public IBrush ConnectionStatusBrush => IsDeviceConnected
        ? ConnectedTextBrush
        : (IsBusy || IsReconnecting)
            ? BusyBrush
            : MutedStatusTextBrush;

    public IBrush StatusBannerBackground => IsDeviceConnected
        ? SuccessBannerBg
        : (IsBusy || IsReconnecting)
            ? InfoBannerBg
            : WarnBannerBg;

    public IBrush StatusBannerBorderBrush => IsDeviceConnected
        ? SuccessBannerBorder
        : (IsBusy || IsReconnecting)
            ? InfoBannerBorder
            : WarnBannerBorder;

    public string TrayToolTipText
    {
        get
        {
            if (IsDeviceConnected)
            {
                var gameSuffix = GameModeEnabled ? T(" · Game mode ON", " · Modo de jogo LIGADO") : "";
                return $"OpenQCY · {ModelLabel} · {T("L", "E")} {LeftBatteryDisplay} {T("R", "D")} {RightBatteryDisplay}{gameSuffix}";
            }

            if (IsReconnecting)
            {
                return $"OpenQCY · {ModelLabel} · {T("Reconnecting…", "Reconectando…")}";
            }

            if (_reconnectPolicy.IsAutoReconnectPaused)
            {
                return $"OpenQCY · {ModelLabel} · {T("Standby (on-demand)", "Em espera (sob demanda)")}";
            }

            return $"OpenQCY · {ModelLabel} · {T("Disconnected", "Desconectado")}";
        }
    }

    public event EventHandler? TrayStateChanged;

    public async Task StartAsync()
    {
        if (_hasStarted)
        {
            return;
        }

        _hasStarted = true;
        _batteryRefreshTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(30),
        };
        _batteryRefreshTimer.Tick += BatteryRefreshTimer_Tick;
        _batteryRefreshTimer.Start();
        await DiscoverDevicesAsync();
    }

    public void SelectNoiseModeByCanonicalKey(string canonicalKey)
    {
        SelectedNoiseMode = Text.NoiseModeLabel(canonicalKey);
    }

    public void ToggleGameModeFromTray()
    {
        GameModeEnabled = !GameModeEnabled;
    }

    [RelayCommand]
    private void SelectSection(string section)
    {
        if (!string.IsNullOrWhiteSpace(section))
        {
            ActiveSection = section;
        }
    }

    partial void OnActiveSectionChanged(string value)
    {
        OnPropertyChanged(nameof(IsOverviewSection));
        OnPropertyChanged(nameof(IsSoundSection));
        OnPropertyChanged(nameof(IsControlsSection));
        OnPropertyChanged(nameof(IsConnectionSection));
        OnPropertyChanged(nameof(IsGeneralSection));
    }

    [RelayCommand]
    private Task DiscoverDevicesAsync()
    {
        _manualDisconnect = false;
        _pendingRestartVerification = null;
        _reconnectPolicy.ResetForUserAction();
        return DiscoverDevicesCoreAsync(isScheduledReconnect: false, allowActiveScan: true);
    }

    internal Task DiscoverDevicesCoreAsync(
        bool isScheduledReconnect,
        bool allowActiveScan = true,
        bool suppressAutoApply = false)
    {
        if (IsBusy)
        {
            return _activeDiscoveryTask ?? Task.CompletedTask;
        }

        var task = DiscoverDevicesCoreInnerAsync(isScheduledReconnect, allowActiveScan, suppressAutoApply);
        _activeDiscoveryTask = task;
        return task;
    }

    private async Task DiscoverDevicesCoreInnerAsync(
        bool isScheduledReconnect,
        bool allowActiveScan,
        bool suppressAutoApply)
    {
        if (!isScheduledReconnect)
        {
            CancelPendingReconnect();
        }

        var discoveryCts = new CancellationTokenSource();
        var previousDiscoveryCts = Interlocked.Exchange(ref _inFlightDiscoveryCts, discoveryCts);
        previousDiscoveryCts?.Cancel();
        previousDiscoveryCts?.Dispose();
        var discoveryToken = discoveryCts.Token;

        IsBusy = true;
        var cancelPendingActions = !suppressAutoApply;
        var desiredProfile = CreateProfile();
        BluetoothBatteryInfo? systemBattery = null;
        try
        {
            await DisconnectCoreAsync(
                updateStatus: false,
                cancelReconnect: !isScheduledReconnect,
                cancelPendingActions: cancelPendingActions);
            discoveryToken.ThrowIfCancellationRequested();
            systemBattery = await _bluetoothTransport.FindWindowsBatteryAsync(discoveryToken);
            if (systemBattery is not null)
            {
                DeviceName = systemBattery.DeviceName;
                LeftBattery = systemBattery.Percentage;
                RightBattery = systemBattery.Percentage;
                CaseBattery = 0;
                _isAggregateBatteryReading = true;
                UpdateBatteryDisplays();
                BatteryStatus = systemBattery.IsConnected
                    ? T(
                        "Overall estimate provided by BlueZ; connecting to read each side",
                        "Estimativa geral informada pelo BlueZ; conectando para ler cada lado")
                    : T(
                        "Last overall estimate stored by BlueZ",
                        "Última estimativa geral armazenada pelo BlueZ");
            }

            DiscoveryStatus = T(
                "Looking for the earbuds already known to BlueZ…",
                "Procurando fones já conhecidos pelo BlueZ…");
            ConnectionStatus = T(
                "Looking for the saved control channel",
                "Procurando o canal de controle salvo");

            var knownDevices = (await _bluetoothTransport.FindPairedQcyDevicesAsync(discoveryToken))
                .Where(device => QcyUuids.IsSupported(device.VendorId))
                .ToList();
            var rememberedDevice = CreateRememberedDevice(desiredProfile);
            if (rememberedDevice is not null)
            {
                knownDevices.Insert(0, rememberedDevice);
            }

            var (target, attemptedLiveHandshake) = await ConnectFirstAvailableAsync(
                knownDevices,
                cancelPendingActions,
                discoveryToken);
            if (target is null && attemptedLiveHandshake)
            {
                // The cached BLE device DID connect over GATT and dropped mid-handshake (e.g. 0x08 timeout).
                // Do NOT immediately launch an active BLE scan and hammer a second connect 0.6s later.
                HandleInitialHandshakeFailure();
                return;
            }

            if (target is null && allowActiveScan)
            {
                DiscoveryStatus = T(
                    "The earbuds were not cached; scanning for BLE advertisements…",
                    "Fones não estavam em cache; buscando anúncios BLE…");
                ConnectionStatus = T(
                    "Looking for the control channel advertisement",
                    "Procurando anúncio do canal de controle");
                var advertisedDevices = await _bluetoothTransport.ScanForQcyDevicesAsync(
                    TimeSpan.FromSeconds(8),
                    discoveryToken);
                var advertisedSupported = advertisedDevices
                    .Where(device => QcyUuids.IsSupported(device.VendorId))
                    .ToArray();
                (target, attemptedLiveHandshake) = await ConnectFirstAvailableAsync(
                    advertisedSupported,
                    cancelPendingActions,
                    discoveryToken);
                if (target is null && attemptedLiveHandshake)
                {
                    HandleInitialHandshakeFailure();
                    return;
                }

                if (target is null)
                {
                    throw new InvalidOperationException(T(
                        "The earbuds were not found in BlueZ and did not advertise their control channel. Open the case or remove an earbud and try again.",
                        "Os fones não foram encontrados no BlueZ nem anunciaram o canal de controle. Abra o estojo ou retire um fone e tente novamente."));
                }
            }
            else if (target is null)
            {
                throw new InvalidOperationException(T(
                    "The earbuds were not reachable in BlueZ cache.",
                    "Os fones não responderam no cache do BlueZ."));
            }

            if (_manualDisconnect || discoveryToken.IsCancellationRequested)
            {
                (_connection as IExplicitDisconnectConnection)?.RequestDisconnectOnDispose();
                throw new OperationCanceledException(discoveryToken);
            }

            var connectedAt = UtcNow();
            _reconnectPolicy.RecordConnected(connectedAt);
            _lastBatteryRefresh = connectedAt;
            DeviceName = target.Name;
            _diagnosticLog.Info(
                $"Connected to {target.Name} (protocol={_deviceClient!.State.ProtocolVariant}, " +
                $"firmware={_deviceClient.State.FirmwareVersion ?? "n/a"}, " +
                $"battery=L{_deviceClient.State.Battery.Left}/R{_deviceClient.State.Battery.Right}/C{_deviceClient.State.Battery.Case})");
            var isFirstConnection = NormalizeAddress(desiredProfile.KnownBluetoothAddress) is null &&
                NormalizeAddress(desiredProfile.KnownControlAddress) is null &&
                NormalizeAddress(desiredProfile.KnownOtherAddress) is null;
            var modelChanged = _deviceClient!.IsJieli != desiredProfile.IsN65Model;
            if (_deviceClient.IsJieli)
            {
                _hasConfirmedJieliCapabilities = true;
            }

            SetModel(_deviceClient.IsJieli);
            RememberDevice(target);
            if (target.SignalStrength != short.MinValue)
            {
                _isAggregateBatteryReading = false;
                LeftBattery = target.LeftBattery;
                RightBattery = target.RightBattery;
                CaseBattery = target.CaseBattery;
                UpdateBatteryDisplays();
                BatteryStatus = T(
                    "Battery detected from the earbuds' advertisement",
                    "Bateria detectada pelo anúncio dos fones");
            }

            if (suppressAutoApply)
            {
                ApplyConnectionMetadata(_deviceClient!.State);
            }
            else
            {
                ApplyDeviceState(_deviceClient!.State);
            }

            var pendingVerification = _pendingRestartVerification;
            _pendingRestartVerification = null;
            IsReconnecting = false;

            if (pendingVerification is { } verification)
            {
                var actual = verification.Label == "Game mode"
                    ? _deviceClient.State.GameModeEnabled
                    : _deviceClient.State.LdacEnabled;
                var displayLabel = verification.Label == "Game mode"
                    ? Text.GameModeTitle
                    : Text.LdacTitle;
                ApplyDeviceState(_deviceClient.State);
                DiscoveryStatus = T(
                    "QCY control channel reconnected and validated",
                    "Canal de controle QCY reconectado e validado");
                BatteryStatus = T(
                    "Updates automatically while the control channel is connected",
                    "Atualiza automaticamente enquanto o canal de controle estiver conectado");
                Save();
                SaveStatus = actual == verification.Expected
                    ? T(
                        $"{displayLabel} {(verification.Expected ? "enabled" : "disabled")} — confirmed after reconnect",
                        $"{displayLabel} {(verification.Expected ? "ativado" : "desativado")} — confirmado após reconectar")
                    : actual.HasValue
                        ? T(
                            $"Reconnected, but the earbuds kept {displayLabel.ToLowerInvariant()} {(actual.Value ? "on" : "off")}",
                            $"Reconectado, mas os fones mantiveram {displayLabel.ToLowerInvariant()} {(actual.Value ? "ligado" : "desligado")}")
                        : T(
                            $"Reconnected; the earbuds did not report {displayLabel.ToLowerInvariant()} state",
                            $"Reconectado; os fones não informaram o estado de {displayLabel.ToLowerInvariant()}");
                return;
            }

            var shouldReapply = desiredProfile.AutoApplyEnabled &&
                !isFirstConnection &&
                !modelChanged &&
                !isScheduledReconnect &&
                !suppressAutoApply;
            if (shouldReapply)
            {
                SaveStatus = T(
                    "Reapplying the saved profile to the earbuds…",
                    "Reaplicando o perfil salvo nos fones…");
                await ApplyProfileToDeviceAsync(
                    desiredProfile,
                    allowRestartSettings: UtcNow() - _lastAutoAppliedRestartAt >= RestartAutoApplyCooldown);
            }

            if (_deviceClient is null)
            {
                return;
            }

            if (suppressAutoApply)
            {
                ApplyConnectionMetadata(_deviceClient.State);
            }
            else
            {
                ApplyDeviceState(_deviceClient.State);
            }

            if (_deviceClient.State.IsConnected)
            {
                DiscoveryStatus = T(
                    "QCY control channel connected and validated",
                    "Canal de controle QCY conectado e validado");
                BatteryStatus = T(
                    "Updates automatically while the control channel is connected",
                    "Atualiza automaticamente enquanto o canal de controle estiver conectado");
                if (!suppressAutoApply)
                {
                    Save();
                }

                SaveStatus = shouldReapply
                    ? T("Profile confirmed by the earbuds", "Perfil confirmado pelos fones")
                    : T("Current earbud state loaded", "Estado atual dos fones carregado");
            }
        }
        catch (Exception exception)
        {
            _diagnosticLog.Error("Discover/connect failed", exception);
            var activeClient = _deviceClient;
            var wasClientDisconnected = activeClient is not null && !activeClient.State.IsConnected;
            if (wasClientDisconnected)
            {
                HandleClientDisconnected(activeClient!);
            }

            await DisconnectCoreAsync(
                updateStatus: _manualDisconnect,
                cancelReconnect: wasClientDisconnected ? false : !isScheduledReconnect,
                cancelPendingActions: cancelPendingActions);

            if (!wasClientDisconnected && !_manualDisconnect)
            {
                var pausedByConnectFailure = false;
                if (exception is not OperationCanceledException)
                {
                    var wasAlreadyPaused = _reconnectPolicy.IsAutoReconnectPaused;
                    var decision = _reconnectPolicy.RecordConnectFailure(UtcNow());
                    if (decision.PausedDueToInstability)
                    {
                        pausedByConnectFailure = true;
                        CancelPendingReconnect(clearVerification: true);
                        ApplyInstabilityPausedStatus(logWarning: !wasAlreadyPaused);
                    }
                }

                if (!pausedByConnectFailure)
                {
                    ConnectionStatus = T("Control disconnected", "Controle desconectado");
                    DiscoveryStatus = FriendlyError(exception);
                }
            }

            SaveStatus = T("Your preferences remain saved on this PC", "Suas preferências continuam salvas neste PC");
            BatteryStatus = systemBattery is not null
                ? T(
                    "Overall BlueZ estimate; open the case to read each earbud and the case",
                    "Estimativa geral do BlueZ; abra o estojo para ler cada fone e o estojo")
                : HasBatteryReading
                ? T(
                    "Showing the last reading received from the earbuds",
                    "Mostrando a última leitura recebida dos fones")
                : T(
                    "No reading — open the case or remove an earbud to advertise the battery",
                    "Sem leitura — abra o estojo ou retire um fone para anunciar a bateria");
        }
        finally
        {
            if (ReferenceEquals(
                    Interlocked.CompareExchange(ref _inFlightDiscoveryCts, null, discoveryCts),
                    discoveryCts))
            {
                discoveryCts.Dispose();
            }

            IsBusy = false;
            _activeDiscoveryTask = null;
            OnPropertyChanged(nameof(TrayToolTipText));
            TrayStateChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    [RelayCommand]
    private async Task DisconnectDeviceAsync()
    {
        _manualDisconnect = true;
        _pendingRestartVerification = null;
        _reconnectPolicy.ResetForUserAction();
        _inFlightDiscoveryCts?.Cancel();
        (_connection as IExplicitDisconnectConnection)?.RequestDisconnectOnDispose();
        await DisconnectCoreAsync(updateStatus: true, cancelReconnect: true, cancelPendingActions: true);
    }

    [RelayCommand]
    private async Task CopyBluezFixAsync()
    {
        if (CopyToClipboardAsync is not null)
        {
            await CopyToClipboardAsync(BluezRecommendedFixCommand);
        }

        SaveStatus = T(
            "BlueZ fix command copied to clipboard",
            "Comando de correção do BlueZ copiado para a área de transferência");
    }

    [RelayCommand]
    private void ClearProtocolLog()
    {
        _protocolLogEntries.Clear();
        ProtocolLogText = T("No Bluetooth frames recorded yet.", "Nenhum pacote Bluetooth registrado ainda.");
    }

    [RelayCommand]
    private async Task ApplyProfileAsync()
    {
        Save();
        if ((_deviceClient is null || !_deviceClient.State.IsConnected) && !CanReconnectOnDemand)
        {
            SaveStatus = T(
                "Profile saved — connect the earbuds to apply it",
                "Perfil salvo — conecte os fones para aplicar");
            return;
        }

        var profileToApply = CreateProfile();
        await RunDeviceActionAsync(
            client => ApplyProfileToDeviceAsync(profileToApply),
            T("Profile applied and confirmed by the earbuds", "Perfil aplicado e confirmado pelos fones"));
    }

    [RelayCommand]
    private async Task ApplyEqualizerAsync()
    {
        if ((_deviceClient is null || !_deviceClient.State.IsConnected) && !CanReconnectOnDemand)
        {
            SaveStatus = T(
                "Equalizer saved — connect the earbuds to apply it",
                "Equalizador salvo — conecte os fones para aplicar");
            return;
        }

        var canonicalPreset = CanonicalEqualizerPreset(SelectedEqualizerPreset);
        if (canonicalPreset == "Custom" && IsN65Model)
        {
            var customBands = GetCustomEqualizerBands();
            await RunDeviceActionAsync(
                client => client.SetN65EqualizerAsync(customBands),
                T("Custom equalizer confirmed by the earbuds", "Equalizador personalizado confirmado pelos fones"));
            return;
        }

        if (canonicalPreset == "Custom")
        {
            if (!EqualizerSupported)
            {
                SaveStatus = T(
                    "This firmware does not expose a compatible equalizer channel",
                    "Este firmware não expõe um canal de equalizador compatível");
                return;
            }

            var bands = GetEqualizerBands();
            await RunDeviceActionAsync(
                client => client.SetCustomEqualizerAsync(bands),
                T("Custom equalizer confirmed by the earbuds", "Equalizador personalizado confirmado pelos fones"));
            return;
        }

        if (!EqualizerPresetsSupported)
        {
            SaveStatus = T(
                "This firmware supports the custom curve but does not expose the legacy preset channel",
                "Este firmware suporta curva personalizada, mas não expõe o canal legado de presets");
            return;
        }

        if (string.IsNullOrEmpty(canonicalPreset) ||
            !_equalizerPresetIds.TryGetValue(canonicalPreset, out var presetId))
        {
            SaveStatus = T(
                "Select a valid equalizer preset before applying",
                "Selecione um preset válido antes de aplicar");
            return;
        }

        await RunDeviceActionAsync(
            client => client.SetEqualizerPresetAsync(presetId),
            T("Preset confirmed by the earbuds", "Preset confirmado pelos fones"));
    }

    [RelayCommand]
    private void SaveProfile()
    {
        Save();
        SaveStatus = T("Preferences saved on this PC", "Preferências salvas neste PC");
    }

    [RelayCommand]
    private void SaveEqualizerCurve()
    {
        var name = EqualizerCurveName.Trim();
        if (name.Length == 0)
        {
            SaveStatus = T("Type a name to save the curve", "Digite um nome para salvar a curva");
            return;
        }

        _savedEqualizerCurves.RemoveAll(curve => curve.Name == name);
        _savedEqualizerCurves.Add(new SavedEqualizerCurve { Name = name, Bands = ToSavedBands(GetCustomEqualizerBands()) });
        _savedEqualizerCurves.Sort((left, right) => string.Compare(left.Name, right.Name, StringComparison.CurrentCulture));
        RefreshSavedEqualizerCurves(name);
        Save();
        SaveStatus = T($"Curve \"{name}\" saved on this PC", $"Curva \"{name}\" salva neste PC");
    }

    [RelayCommand]
    private void DeleteEqualizerCurve()
    {
        var name = SelectedSavedEqualizerCurve;
        if (name is null || _savedEqualizerCurves.RemoveAll(curve => curve.Name == name) == 0)
        {
            return;
        }

        RefreshSavedEqualizerCurves(null);
        Save();
        SaveStatus = T($"Curve \"{name}\" deleted", $"Curva \"{name}\" excluída");
    }

    [RelayCommand]
    private void EditSelectedPreset()
    {
        var canonicalPreset = CanonicalEqualizerPreset(SelectedEqualizerPreset);
        var preset = canonicalPreset is not null && _equalizerPresetIds.TryGetValue(canonicalPreset, out var id)
            ? QcyN65Equalizer.GetPreset(id)
            : null;
        if (preset is null)
        {
            return;
        }

        LoadCustomEqualizerBands(preset.Bands);
        QueueCustomEqualizerChange();
    }

    [RelayCommand]
    private void SelectLeftEarbud() => IsLeftEarbudSelected = true;

    [RelayCommand]
    private void SelectRightEarbud() => IsLeftEarbudSelected = false;

    [RelayCommand]
    private void RestoreFactoryGestures()
    {
        _isSynchronizingDevice = true;
        try
        {
            foreach (var gesture in N65Gestures)
            {
                gesture.Action = GestureViewModel.FromFunction(gesture.FactoryFunction);
            }
        }
        finally
        {
            _isSynchronizingDevice = false;
        }

        PersistAndRun(
            async client =>
            {
                foreach (var gesture in N65Gestures)
                {
                    await client.SetN65KeyFunctionAsync(gesture.Gesture, gesture.FactoryFunction);
                }
            },
            T("Factory gestures restored on the earbuds", "Gestos de fábrica restaurados nos fones"));
    }

    [RelayCommand]
    private void ResetEqualizer()
    {
        if (IsN65Model)
        {
            LoadCustomEqualizerBands(QcyN65Equalizer.FactoryTuning.Bands);
            QueueCustomEqualizerChange();
            SaveStatus = T(
                "Custom curve reset to the factory tuning",
                "Curva personalizada redefinida para a afinação de fábrica");
            return;
        }

        _isSynchronizingDevice = true;
        try
        {
            EqBand1 = 0; EqBand2 = 0; EqBand3 = 0; EqBand4 = 0; EqBand5 = 0;
            EqBand6 = 0; EqBand7 = 0; EqBand8 = 0; EqBand9 = 0; EqBand10 = 0;
            SelectedEqualizerPreset = Text.EqualizerPresetLabel("Custom");
        }
        finally
        {
            _isSynchronizingDevice = false;
        }

        Save();
        SaveStatus = T("Equalizer reset — click Apply", "Equalizador redefinido — clique em Aplicar");
    }

    public async Task ShutdownAsync()
    {
        _batteryRefreshTimer?.Stop();
        _inFlightDiscoveryCts?.Cancel();
        CancelPendingReconnect();
        await DisconnectCoreAsync(updateStatus: false, cancelReconnect: true);
        if (_bluetoothTransport is IAsyncDisposable disposable)
        {
            await disposable.DisposeAsync();
        }
    }

    partial void OnSelectedLanguageOptionChanged(string value)
    {
        if (string.IsNullOrEmpty(value) || _isLoading || _isUpdatingLanguage)
        {
            return;
        }

        var code = CanonicalLanguageCode(value);
        if (code is not null)
        {
            ApplyLanguagePreference(code, saveProfile: true);
        }
    }

    partial void OnSelectedNoiseModeChanged(string value)
    {
        OnPropertyChanged(nameof(IsNoiseCancellationSelected));
        OnPropertyChanged(nameof(IsTransparencySelected));
        OnPropertyChanged(nameof(IsNormalNoiseSelected));
        OnPropertyChanged(nameof(ShowCancellationModes));
        TrayStateChanged?.Invoke(this, EventArgs.Empty);
        if (string.IsNullOrEmpty(value) || CanonicalNoiseMode(value) is null ||
            _isLoading || _isSynchronizingDevice || _isUpdatingLanguage)
        {
            return;
        }

        Save();
        QueueNoiseControlChange();
    }

    partial void OnSelectedNoiseCancellationModeChanged(string value)
    {
        if (string.IsNullOrEmpty(value) || CanonicalNoiseCancellationMode(value) is null ||
            _isLoading || _isSynchronizingDevice || _isUpdatingLanguage)
        {
            return;
        }

        Save();
        if (IsNoiseCancellationSelected)
        {
            QueueNoiseControlChange();
        }
    }

    partial void OnSelectedEqualizerPresetChanged(string value)
    {
        if (string.IsNullOrEmpty(value) || _isLoading || _isSynchronizingDevice || _isUpdatingLanguage)
        {
            return;
        }

        var canonical = CanonicalEqualizerPreset(value);
        if (canonical is null)
        {
            return;
        }

        Save();
        if (canonical != "Custom" && EqualizerPresetsSupported &&
            _equalizerPresetIds.TryGetValue(canonical, out var preset))
        {
            RunWhenConnected(
                client => client.SetEqualizerPresetAsync(preset),
                T("Equalizer confirmed by the earbuds", "Equalizador confirmado pelos fones"));
        }
        else if (canonical == "Custom" && IsN65Model)
        {
            var customBands = GetCustomEqualizerBands();
            RunWhenConnected(
                client => client.SetN65EqualizerAsync(customBands),
                T("Custom equalizer confirmed by the earbuds", "Equalizador personalizado confirmado pelos fones"));
        }
    }

    partial void OnCustomEqualizerBandCountChanged(double value)
    {
        if (double.IsNaN(value) || _isLoading || _isSynchronizingDevice || _isUpdatingLanguage)
        {
            return;
        }

        var count = (int)Math.Clamp(Math.Round(value), 1, QcyN65Equalizer.MaximumBands);
        if (count == CustomEqualizerBands.Count)
        {
            return;
        }

        var bands = GetCustomEqualizerBands().Take(count).ToList();
        while (bands.Count < count)
        {
            bands.Add(QcyN65Equalizer.NewBand(bands));
        }

        LoadCustomEqualizerBands(bands);
        QueueCustomEqualizerChange();
    }

    partial void OnSelectedSavedEqualizerCurveChanged(string? value)
    {
        var curve = _savedEqualizerCurves.FirstOrDefault(item => item.Name == value);
        if (curve is null || _isLoading || _isUpdatingLanguage)
        {
            return;
        }

        EqualizerCurveName = curve.Name;
        LoadCustomEqualizerBands(FromSavedBands(curve.Bands));
        QueueCustomEqualizerChange();
    }

    partial void OnWearDetectionChanged(bool value) => PersistAndRun(
        client => client.SetWearDetectionAsync(value),
        value
            ? T("Wear detection enabled on the earbuds", "Detecção de uso ativada nos fones")
            : T("Wear detection disabled on the earbuds", "Detecção de uso desativada nos fones"));

    partial void OnLdacEnabledChanged(bool value)
    {
        PersistAndRun(
            async client =>
            {
                if (IsN65Model)
                {
                    _pendingRestartVerification = ("LDAC", value);
                    _lastAutoAppliedRestartAt = UtcNow();
                }

                await client.SetLdacAsync(value);
            },
            IsN65Model
                ? T(
                    "LDAC sent; the earbuds restart and OpenQCY will reconnect to verify",
                    "LDAC enviado; os fones vão reiniciar e o OpenQCY reconectará para confirmar")
                : T(
                    "LDAC sent; the earbuds may restart the connection",
                    "LDAC enviado; os fones podem reiniciar a conexão"));
    }

    partial void OnMultipointEnabledChanged(bool value) => PersistAndRun(
        client => client.SetMultipointAsync(value),
        T("Multipoint sent; the earbuds may restart the connection", "Multiponto enviado; os fones podem reiniciar a conexão"));

    partial void OnGameModeEnabledChanged(bool value)
    {
        OnPropertyChanged(nameof(TrayToolTipText));
        TrayStateChanged?.Invoke(this, EventArgs.Empty);

        PersistAndRun(
            async client =>
            {
                if (IsN65Model)
                {
                    _pendingRestartVerification = ("Game mode", value);
                    _lastAutoAppliedRestartAt = UtcNow();
                }

                await client.SetGameModeAsync(value);
            },
            IsN65Model
                ? T(
                    "Game mode sent; the earbuds restart and OpenQCY will reconnect to verify",
                    "Modo de jogo enviado; os fones vão reiniciar e o OpenQCY reconectará para confirmar")
                : T("Game mode confirmed by the earbuds", "Modo de jogo confirmado pelos fones"));
    }

    partial void OnDynamicEqualizerEnabledChanged(bool value)
    {
        if (value && IsN65Model && CanonicalEqualizerPreset(SelectedEqualizerPreset) == "Custom" && CanSendToDevice)
        {
            SaveStatus = T(
                "Dynamic EQ only works with a preset, not with the custom curve",
                "O EQ dinâmico funciona apenas com um preset, não com a curva personalizada");
            Dispatcher.UIThread.Post(() =>
            {
                _isSynchronizingDevice = true;
                try
                {
                    DynamicEqualizerEnabled = false;
                }
                finally
                {
                    _isSynchronizingDevice = false;
                }
            });
            return;
        }

        PersistAndRun(
            client => client.SetDynamicEqualizerAsync(value),
            value
                ? T("Dynamic EQ enabled on the earbuds", "EQ dinâmico ativado nos fones")
                : T("Dynamic EQ disabled on the earbuds", "EQ dinâmico desativado nos fones"));
    }

    partial void OnChannelBalanceChanged(double value)
    {
        OnPropertyChanged(nameof(ChannelBalanceDisplay));
        Save();
        if (!CanSendToDevice || !IsN65Model)
        {
            return;
        }

        _channelBalanceDebounce?.Cancel();
        _channelBalanceDebounce?.Dispose();
        _channelBalanceDebounce = new CancellationTokenSource();
        _ = SendChannelBalanceAfterDelayAsync(value, _channelBalanceDebounce.Token);
    }

    partial void OnIsLeftEarbudSelectedChanged(bool value)
    {
        OnPropertyChanged(nameof(IsRightEarbudSelected));
        OnPropertyChanged(nameof(SelectedEarbudGestures));
    }

    partial void OnIsN65ModelChanged(bool value)
    {
        OnPropertyChanged(nameof(IsN70Model));
        OnPropertyChanged(nameof(ModelLabel));
        OnPropertyChanged(nameof(WindowTitle));
        OnPropertyChanged(nameof(ShowCancellationModes));
        OnPropertyChanged(nameof(GameModeDescription));
        OnPropertyChanged(nameof(TrayToolTipText));
        TrayStateChanged?.Invoke(this, EventArgs.Empty);
    }

    partial void OnFirmwareVersionChanged(string value)
    {
        OnPropertyChanged(nameof(HasFirmwareVersion));
    }

    partial void OnIsDeviceConnectedChanged(bool value)
    {
        OnPropertyChanged(nameof(ConnectionIndicatorBrush));
        OnPropertyChanged(nameof(ConnectionStatusBrush));
        OnPropertyChanged(nameof(StatusBannerBackground));
        OnPropertyChanged(nameof(StatusBannerBorderBrush));
        OnPropertyChanged(nameof(ShowBluezQuickFixButton));
        OnPropertyChanged(nameof(TrayToolTipText));
        TrayStateChanged?.Invoke(this, EventArgs.Empty);
    }

    partial void OnIsBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(IsNotBusy));
        OnPropertyChanged(nameof(ShowActivityBar));
        OnPropertyChanged(nameof(ConnectionIndicatorBrush));
        OnPropertyChanged(nameof(ConnectionStatusBrush));
        OnPropertyChanged(nameof(StatusBannerBackground));
        OnPropertyChanged(nameof(StatusBannerBorderBrush));
    }

    partial void OnIsReconnectingChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowActivityBar));
        OnPropertyChanged(nameof(ConnectionIndicatorBrush));
        OnPropertyChanged(nameof(ConnectionStatusBrush));
        OnPropertyChanged(nameof(StatusBannerBackground));
        OnPropertyChanged(nameof(StatusBannerBorderBrush));
        OnPropertyChanged(nameof(TrayToolTipText));
        TrayStateChanged?.Invoke(this, EventArgs.Empty);
    }

    partial void OnWindReductionEnabledChanged(bool value) => PersistAndRun(
        client => client.SetWindDetectionAsync(value),
        T("Wind detection confirmed by the earbuds", "Redução de vento confirmada pelos fones"));

    partial void OnSleepModeEnabledChanged(bool value) => PersistAndRun(
        client => client.SetSleepModeAsync(value),
        T("Sleep mode confirmed by the earbuds", "Modo sono confirmado pelos fones"));

    partial void OnAutoApplyEnabledChanged(bool value) => Save();

    partial void OnRunAtStartupEnabledChanged(bool value)
    {
        if (_isUpdatingStartupSetting)
        {
            return;
        }

        try
        {
            _startupService.SetEnabled(value);
            StartupStatus = value
                ? T(
                    "Will start in the background, in the system tray only (~/.config/autostart).",
                    "Iniciará em segundo plano, somente na bandeja (~/.config/autostart).")
                : T(
                    "Will not start automatically at login.",
                    "Não iniciará automaticamente ao fazer login.");
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or IOException or InvalidOperationException)
        {
            _isUpdatingStartupSetting = true;
            try
            {
                RunAtStartupEnabled = !value;
            }
            finally
            {
                _isUpdatingStartupSetting = false;
            }

            StartupStatus = T(
                "Could not change the startup setting.",
                "Não foi possível alterar a inicialização automática.");
        }
    }

    partial void OnPromptVolumeChanged(double value)
    {
        OnPropertyChanged(nameof(PromptVolumeDisplay));
        Save();
        if (!CanSendToDevice)
        {
            return;
        }

        _promptVolumeDebounce?.Cancel();
        _promptVolumeDebounce?.Dispose();
        _promptVolumeDebounce = new CancellationTokenSource();
        _ = SendPromptVolumeAfterDelayAsync(value, _promptVolumeDebounce.Token);
    }

    partial void OnEqBand1Changed(double value) => PersistEqualizerBand();
    partial void OnEqBand2Changed(double value) => PersistEqualizerBand();
    partial void OnEqBand3Changed(double value) => PersistEqualizerBand();
    partial void OnEqBand4Changed(double value) => PersistEqualizerBand();
    partial void OnEqBand5Changed(double value) => PersistEqualizerBand();
    partial void OnEqBand6Changed(double value) => PersistEqualizerBand();
    partial void OnEqBand7Changed(double value) => PersistEqualizerBand();
    partial void OnEqBand8Changed(double value) => PersistEqualizerBand();
    partial void OnEqBand9Changed(double value) => PersistEqualizerBand();
    partial void OnEqBand10Changed(double value) => PersistEqualizerBand();

    partial void OnLeftDoubleTapChanged(string value) => PersistTouchFunctions();
    partial void OnRightDoubleTapChanged(string value) => PersistTouchFunctions();
    partial void OnLeftLongPressChanged(string value) => PersistTouchFunctions();
    partial void OnRightLongPressChanged(string value) => PersistTouchFunctions();

    partial void OnDisconnectTimeoutChanged(string value)
    {
        if (string.IsNullOrEmpty(value) || _isLoading || _isSynchronizingDevice || _isUpdatingLanguage)
        {
            return;
        }

        var canonical = CanonicalDisconnectTimeout(value);
        if (canonical is null)
        {
            return;
        }

        PersistAndRun(
            client => client.SetAutoPowerOffAsync(ToAutoPowerOffMinutes(canonical)),
            T("Automatic power off confirmed by the earbuds", "Desligamento automático confirmado pelos fones"));
    }

    private async Task ApplyProfileToDeviceAsync(DeviceProfile profile, bool allowRestartSettings = true)
    {
        var client = _deviceClient ?? throw new InvalidOperationException("The earbuds are not connected.");
        var state = client.State;

        if (state.WearDetectionEnabled.HasValue && state.WearDetectionEnabled != profile.WearDetection)
        {
            await client.SetWearDetectionAsync(profile.WearDetection);
        }

        var noiseControl = ToNoiseControl(profile.SelectedNoiseMode, profile.SelectedNoiseCancellationMode, IsN65Model);
        if (state.NoiseControl is not null && state.NoiseControl != noiseControl)
        {
            await client.SetNoiseModeAsync(
                noiseControl.Mode,
                noiseControl.CancellationMode ?? QcyNoiseCancellationMode.Adaptive);
        }

        if (client.IsJieli)
        {
            await ApplyN65ProfileAsync(client, profile, allowRestartSettings);
            return;
        }

        if (state.GameModeEnabled.HasValue && state.GameModeEnabled != profile.GameModeEnabled)
        {
            await client.SetGameModeAsync(profile.GameModeEnabled);
        }

        if (state.SleepModeEnabled.HasValue && state.SleepModeEnabled != profile.SleepModeEnabled)
        {
            await client.SetSleepModeAsync(profile.SleepModeEnabled);
        }

        if (state.WindDetectionEnabled.HasValue && state.WindDetectionEnabled != profile.WindReductionEnabled)
        {
            await client.SetWindDetectionAsync(profile.WindReductionEnabled);
        }

        if (state.PromptVolume.HasValue)
        {
            var currentPercentage = state.PromptVolume.Value * 100d / state.PromptVolumeMaximum;
            if (Math.Abs(currentPercentage - profile.PromptVolume) >= 1)
            {
                await client.SetPromptVolumeAsync(profile.PromptVolume);
            }
        }

        var autoPowerOff = ToAutoPowerOffMinutes(profile.DisconnectTimeout);
        if (state.AutoPowerOffMinutes.HasValue && state.AutoPowerOffMinutes != autoPowerOff)
        {
            await client.SetAutoPowerOffAsync(autoPowerOff);
        }

        if (profile.SelectedEqualizerPreset == "Custom" && EqualizerSupported)
        {
            await client.SetCustomEqualizerAsync(profile.EqBands);
        }
        else if (EqualizerPresetsSupported &&
            _equalizerPresetIds.TryGetValue(profile.SelectedEqualizerPreset, out var preset) &&
            state.EqualizerPreset != preset)
        {
            await client.SetEqualizerPresetAsync(preset);
        }

        if (KeyFunctionsSupported && state.KeyFunctions.Count > 0)
        {
            await client.SetKeyFunctionsAsync(BuildKeyFunctionMap(profile, state.KeyFunctions));
        }

        if (state.LdacEnabled.HasValue && state.LdacEnabled != profile.LdacEnabled)
        {
            await client.SetLdacAsync(profile.LdacEnabled);
        }

        if (client.State.IsConnected && state.MultipointEnabled.HasValue &&
            state.MultipointEnabled != profile.MultipointEnabled)
        {
            await client.SetMultipointAsync(profile.MultipointEnabled);
        }
    }

    private async Task ApplyN65ProfileAsync(
        QcyDeviceClient client,
        DeviceProfile profile,
        bool allowRestartSettings)
    {
        var state = client.State;
        if (profile.SelectedEqualizerPreset == "Custom")
        {
            var desired = FromSavedBands(profile.N65CustomBands);
            if (desired.Count > 0 &&
                (state.EqualizerPreset != QcyN65Equalizer.CustomPreset || !HasSameBands(state.Equalizer, desired)))
            {
                await client.SetN65EqualizerAsync(desired);
            }
        }
        else if (N65EqualizerPresetIds.TryGetValue(profile.SelectedEqualizerPreset, out var preset) &&
            state.EqualizerPreset != preset)
        {
            await client.SetEqualizerPresetAsync(preset);
        }

        state = client.State;
        if (profile.SelectedEqualizerPreset != "Custom" && state.DynamicEqualizerEnabled.HasValue &&
            state.DynamicEqualizerEnabled != profile.DynamicEqualizerEnabled)
        {
            await client.SetDynamicEqualizerAsync(profile.DynamicEqualizerEnabled);
        }

        var balance = (byte)Math.Clamp(Math.Round(profile.ChannelBalance), 0, 100);
        if (state.ChannelBalance.HasValue && state.ChannelBalance != balance)
        {
            await client.SetChannelBalanceAsync(balance);
        }

        foreach (var gesture in N65Gestures)
        {
            if (profile.N65Gestures.TryGetValue(gesture.Name, out var action) &&
                GestureViewModel.ToFunction(action) is { } function &&
                state.KeyFunctions.TryGetValue(gesture.Gesture, out var current) &&
                current != function)
            {
                await client.SetN65KeyFunctionAsync(gesture.Gesture, function);
            }
        }

        if (!allowRestartSettings)
        {
            return;
        }

        if (state.LdacEnabled.HasValue && state.LdacEnabled != profile.LdacEnabled)
        {
            _pendingRestartVerification = ("LDAC", profile.LdacEnabled);
            _lastAutoAppliedRestartAt = UtcNow();
            await client.SetLdacAsync(profile.LdacEnabled);
        }
        else if (state.GameModeEnabled.HasValue && state.GameModeEnabled != profile.GameModeEnabled)
        {
            _pendingRestartVerification = ("Game mode", profile.GameModeEnabled);
            _lastAutoAppliedRestartAt = UtcNow();
            await client.SetGameModeAsync(profile.GameModeEnabled);
        }
    }

    private void DeviceClient_StateChanged(object? sender, QcyDeviceState state)
    {
        var client = sender as QcyDeviceClient;
        _dispatchToUi(() => HandleDeviceState(client, state));
    }

    private static void DispatchOnAvaloniaUiThread(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            action();
        }
        else
        {
            Dispatcher.UIThread.Post(action);
        }
    }

    private void HandleDeviceState(QcyDeviceClient? client, QcyDeviceState state)
    {
        if (client is not null && !ReferenceEquals(_deviceClient, client))
        {
            return;
        }

        var wasConnected = IsDeviceConnected;
        ApplyDeviceState(state);
        if (state.IsConnected || (!wasConnected && client is null))
        {
            return;
        }

        if (client is not null)
        {
            HandleClientDisconnected(client);
        }
    }

    private void HandleInitialHandshakeFailure()
    {
        _diagnosticLog.Warn("BLE GATT link dropped during initial handshake; skipping immediate active scan.");
        var wasAlreadyPaused = _reconnectPolicy.IsAutoReconnectPaused;
        var decision = _reconnectPolicy.RecordHandshakeFailure(UtcNow());
        ConnectionStatus = T("Control disconnected", "Controle desconectado");
        if (decision.PausedDueToInstability)
        {
            CancelPendingReconnect(clearVerification: true);
            ApplyInstabilityPausedStatus(logWarning: !wasAlreadyPaused);
            return;
        }

        if (decision.Delays.Length > 0)
        {
            DiscoveryStatus = T(
                $"BLE handshake timed out; waiting {(int)decision.Delays[0].TotalSeconds}s before retrying…",
                $"Tempo esgotado no handshake BLE; aguardando {(int)decision.Delays[0].TotalSeconds}s para tentar novamente…");
            if (_isAggregateBatteryReading)
            {
                BatteryStatus = T(
                    "Overall BlueZ estimate; waiting to read each earbud",
                    "Estimativa geral do BlueZ; aguardando leitura de cada fone");
            }

            ScheduleReconnect(decision.Delays, isIntentionalRestart: false);
        }
    }

    private void HandleClientDisconnected(QcyDeviceClient client)
    {
        if (ReferenceEquals(_disconnectHandledClient, client))
        {
            return;
        }

        if (_deviceClient is not null && !ReferenceEquals(_deviceClient, client))
        {
            return;
        }

        _disconnectHandledClient = client;
        if (_manualDisconnect)
        {
            return;
        }

        var isIntentionalRestart = _pendingRestartVerification is not null;
        var wasAlreadyPaused = _reconnectPolicy.IsAutoReconnectPaused;
        var decision = _reconnectPolicy.RecordDisconnect(UtcNow(), isIntentionalRestart);
        _diagnosticLog.Warn(
            $"BLE control link disconnected (protocol={client.State.ProtocolVariant}, intentionalRestart={isIntentionalRestart}, " +
            $"consecutiveDrops={_reconnectPolicy.ConsecutiveUnstableDrops}, paused={decision.PausedDueToInstability})");

        if (decision.PausedDueToInstability)
        {
            CancelPendingReconnect(clearVerification: true);
            ApplyInstabilityPausedStatus(logWarning: !wasAlreadyPaused);
            return;
        }

        if (isIntentionalRestart)
        {
            DiscoveryStatus = T(
                "The earbuds restarted the connection; reconnecting…",
                "Os fones reiniciaram a conexão; reconectando…");
            ScheduleReconnect(decision.Delays, isIntentionalRestart: true);
            return;
        }

        if (decision.ShouldReconnect && client.State.ProtocolVariant == QcyProtocolVariant.Jieli)
        {
            var seconds = (int)Math.Ceiling(decision.Delays[0].TotalSeconds);
            DiscoveryStatus = T(
                $"BLE control link dropped; reconnecting in {seconds}s…",
                $"Link BLE de controle caiu; tentando reconectar em {seconds}s…");
            ScheduleReconnect(decision.Delays, isIntentionalRestart: false);
        }
    }

    internal void SetBluezConfigForTest(BluezLeConfigStatus status)
    {
        _bluezConfig = status;
        OnPropertyChanged(nameof(IsLowBluezSupervisionTimeout));
        OnPropertyChanged(nameof(ShowBluezQuickFixButton));
        OnPropertyChanged(nameof(BluezTimeoutDiagnosticText));
    }

    internal void CancelPendingReconnectForTest() => CancelPendingReconnect(clearVerification: false);

    private void ApplyInstabilityPausedStatus(bool logWarning = true)
    {
        _bluezConfig = (InspectBluezConfig ?? (() => BluezConfigDiagnostics.InspectSystemConfig()))();
        OnPropertyChanged(nameof(IsLowBluezSupervisionTimeout));
        OnPropertyChanged(nameof(ShowBluezQuickFixButton));
        OnPropertyChanged(nameof(BluezTimeoutDiagnosticText));
        if (logWarning)
        {
            _diagnosticLog.Warn(
                $"Auto-reconnect paused due to repeated BLE drops. BlueZ LE supervision timeout={_bluezConfig.EffectiveTimeoutMs}ms.");
        }

        ConnectionStatus = T("Standby (on-demand)", "Em espera (sob demanda)");
        DiscoveryStatus = _bluezConfig.IsLowSupervisionTimeout
            ? T(
                $"BLE link dropped repeatedly (BlueZ timeout is {_bluezConfig.EffectiveTimeoutMs} ms). Auto-reconnect paused — click any control or Refresh to reconnect on demand. Tip: set ConnectionSupervisionTimeout=400 under [LE] in /etc/bluetooth/main.conf and restart bluetooth.",
                $"O link BLE caiu repetidamente (timeout do BlueZ em {_bluezConfig.EffectiveTimeoutMs} ms). Reconexão automática pausada — clique em qualquer controle ou em Atualizar para reconectar sob demanda. Dica: adicione ConnectionSupervisionTimeout=400 em [LE] no /etc/bluetooth/main.conf e reinicie o serviço bluetooth.")
            : T(
                "BLE control link dropped repeatedly. Auto-reconnect paused — click any control or Refresh to reconnect on demand.",
                "O link BLE de controle caiu repetidamente. Reconexão automática pausada — clique em qualquer controle ou em Atualizar para reconectar sob demanda.");
        if (IsN65Model && _hasConfirmedJieliCapabilities)
        {
            EqualizerSupported = true;
            EqualizerPresetsSupported = true;
            KeyFunctionsSupported = true;
            EqualizerCapabilityStatus = T(
                "Standby (on-demand) · changes reconnect automatically to apply",
                "Em espera (sob demanda) · alterações reconectam automaticamente para aplicar");
        }

        if (_isAggregateBatteryReading)
        {
            BatteryStatus = T(
                "Overall BlueZ estimate (Standby — click Refresh to read each side)",
                "Estimativa geral do BlueZ (Em espera — clique em Atualizar para ler cada lado)");
        }

        OnPropertyChanged(nameof(TrayToolTipText));
        TrayStateChanged?.Invoke(this, EventArgs.Empty);
    }

    private void ScheduleReconnect(TimeSpan[] delays, bool isIntentionalRestart)
    {
        if (delays.Length == 0)
        {
            return;
        }

        CancelPendingReconnect(clearVerification: false);
        IsReconnecting = true;
        _reconnectCancellation = new CancellationTokenSource();
        _ = ReconnectAfterDelayAsync(delays, isIntentionalRestart, _reconnectCancellation.Token);
    }

    private void CancelPendingReconnect(bool clearVerification = true)
    {
        _reconnectCancellation?.Cancel();
        _reconnectCancellation?.Dispose();
        _reconnectCancellation = null;
        IsReconnecting = false;
        if (clearVerification)
        {
            _pendingRestartVerification = null;
        }
    }

    private async Task ReconnectAfterDelayAsync(
        TimeSpan[] delays,
        bool isIntentionalRestart,
        CancellationToken cancellationToken)
    {
        try
        {
            for (var attempt = 0; attempt < delays.Length; attempt++)
            {
                await Task.Delay(delays[attempt], cancellationToken);
                if (cancellationToken.IsCancellationRequested || _deviceClient?.State.IsConnected == true)
                {
                    return;
                }

                if (isIntentionalRestart)
                {
                    DiscoveryStatus = attempt == 0
                        ? T(
                            "The earbuds restarted the connection; reconnecting…",
                            "Os fones reiniciaram a conexão; reconectando…")
                        : T(
                            $"Still waiting for the earbuds to finish restarting (attempt {attempt + 1}/{delays.Length})…",
                            $"Aguardando os fones terminarem de reiniciar (tentativa {attempt + 1}/{delays.Length})…");
                }
                else
                {
                    DiscoveryStatus = T(
                        "Reconnecting to the QCY BLE control channel…",
                        "Reconectando ao canal BLE de controle QCY…");
                }

                await DiscoverDevicesCoreAsync(
                    isScheduledReconnect: true,
                    allowActiveScan: isIntentionalRestart);
                if (_deviceClient?.State.IsConnected == true || _reconnectPolicy.IsAutoReconnectPaused)
                {
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (!cancellationToken.IsCancellationRequested)
            {
                IsReconnecting = false;
            }
        }
    }

    private void ApplyConnectionMetadata(QcyDeviceState state)
    {
        _isSynchronizingDevice = true;
        try
        {
            IsDeviceConnected = state.IsConnected;
            ConnectionStatus = state.IsConnected
                ? T("QCY control connected", "Controle QCY conectado")
                : T("Control disconnected", "Controle desconectado");
            DeviceName = state.DeviceName;
            FirmwareVersion = state.FirmwareVersion ?? "—";
            if (state.Battery.Left.HasValue || state.Battery.Right.HasValue || state.Battery.Case.HasValue)
            {
                _isAggregateBatteryReading = false;
            }

            LeftBattery = state.Battery.Left ?? LeftBattery;
            RightBattery = state.Battery.Right ?? RightBattery;
            CaseBattery = state.Battery.Case ?? CaseBattery;
            UpdateBatteryDisplays();
            if (state.Battery.Left.HasValue || state.Battery.Right.HasValue || state.Battery.Case.HasValue)
            {
                BatteryStatus = T(
                    "Updates automatically while the control channel is connected",
                    "Atualiza automaticamente enquanto o canal de controle estiver conectado");
            }

            WearDetectionSupported = state.WearDetectionProtocol != QcyWearDetectionProtocol.Unknown;
        }
        finally
        {
            _isSynchronizingDevice = false;
        }

        UpdateCapabilities(state);
    }

    private void ApplyDeviceState(QcyDeviceState state)
    {
        _isSynchronizingDevice = true;
        try
        {
            IsDeviceConnected = state.IsConnected;
            ConnectionStatus = state.IsConnected
                ? T("QCY control connected", "Controle QCY conectado")
                : T("Control disconnected", "Controle desconectado");
            DeviceName = state.DeviceName;
            FirmwareVersion = state.FirmwareVersion ?? "—";
            if (state.Battery.Left.HasValue || state.Battery.Right.HasValue || state.Battery.Case.HasValue)
            {
                _isAggregateBatteryReading = false;
            }

            LeftBattery = state.Battery.Left ?? LeftBattery;
            RightBattery = state.Battery.Right ?? RightBattery;
            CaseBattery = state.Battery.Case ?? CaseBattery;
            UpdateBatteryDisplays();
            if (state.Battery.Left.HasValue || state.Battery.Right.HasValue || state.Battery.Case.HasValue)
            {
                BatteryStatus = T(
                    "Updates automatically while the control channel is connected",
                    "Atualiza automaticamente enquanto o canal de controle estiver conectado");
            }

            WearDetectionSupported = state.WearDetectionProtocol != QcyWearDetectionProtocol.Unknown;
            if (state.WearDetectionEnabled.HasValue)
            {
                WearDetection = state.WearDetectionEnabled.Value;
            }

            if (state.NoiseControl is not null &&
                (_pendingNoiseControl is null || state.NoiseControl == _pendingNoiseControl))
            {
                if (state.NoiseControl.CancellationMode.HasValue)
                {
                    SelectedNoiseCancellationMode = Text.NoiseCancellationModeLabel(
                        FromNoiseCancellationMode(state.NoiseControl.CancellationMode.Value));
                }

                SelectedNoiseMode = Text.NoiseModeLabel(FromNoiseMode(state.NoiseControl.Mode));
            }

            GameModeEnabled = state.GameModeEnabled ?? GameModeEnabled;
            DynamicEqualizerEnabled = state.DynamicEqualizerEnabled ?? DynamicEqualizerEnabled;
            ChannelBalance = state.ChannelBalance ?? ChannelBalance;
            SleepModeEnabled = state.SleepModeEnabled ?? SleepModeEnabled;
            LdacEnabled = state.LdacEnabled ?? LdacEnabled;
            MultipointEnabled = state.MultipointEnabled ?? MultipointEnabled;
            WindReductionEnabled = state.WindDetectionEnabled ?? WindReductionEnabled;

            if (state.PromptVolume.HasValue && state.PromptVolumeMaximum > 0)
            {
                PromptVolume = state.PromptVolume.Value * 100d / state.PromptVolumeMaximum;
            }

            if (state.AutoPowerOffMinutes.HasValue)
            {
                DisconnectTimeout = Text.DisconnectTimeoutLabel(FromAutoPowerOffMinutes(state.AutoPowerOffMinutes.Value));
            }

            if (state.ProtocolVariant == QcyProtocolVariant.Jieli)
            {
                ApplyN65Equalizer(state);
                foreach (var gesture in N65Gestures)
                {
                    if (state.KeyFunctions.TryGetValue(gesture.Gesture, out var function))
                    {
                        gesture.Action = GestureViewModel.FromFunction(function);
                    }
                }
            }
            else if (state.EqualizerPreset.HasValue)
            {
                var presetKey = _equalizerPresetIds
                    .FirstOrDefault(pair => pair.Value == state.EqualizerPreset.Value).Key;
                if (presetKey is not null)
                {
                    SelectedEqualizerPreset = Text.EqualizerPresetLabel(presetKey);
                }
            }

            if (state.ProtocolVariant == QcyProtocolVariant.Standard && state.EqualizerGains.Count == 10)
            {
                EqBand1 = state.EqualizerGains[0]; EqBand2 = state.EqualizerGains[1];
                EqBand3 = state.EqualizerGains[2]; EqBand4 = state.EqualizerGains[3];
                EqBand5 = state.EqualizerGains[4]; EqBand6 = state.EqualizerGains[5];
                EqBand7 = state.EqualizerGains[6]; EqBand8 = state.EqualizerGains[7];
                EqBand9 = state.EqualizerGains[8]; EqBand10 = state.EqualizerGains[9];
            }

            if (state.KeyFunctions.Count > 0)
            {
                LeftDoubleTap = Text.TouchActionLabel(FromTouchAction(state.KeyFunctions.GetValueOrDefault((byte)0x03)));
                RightDoubleTap = Text.TouchActionLabel(FromTouchAction(state.KeyFunctions.GetValueOrDefault((byte)0x04)));
                LeftLongPress = Text.TouchActionLabel(FromTouchAction(state.KeyFunctions.GetValueOrDefault((byte)0x09)));
                RightLongPress = Text.TouchActionLabel(FromTouchAction(state.KeyFunctions.GetValueOrDefault((byte)0x0A)));
            }
        }
        finally
        {
            _isSynchronizingDevice = false;
        }

        UpdateCapabilities(state);
    }

    private void ApplyN65Equalizer(QcyDeviceState state)
    {
        if (!state.EqualizerPreset.HasValue)
        {
            return;
        }

        if (state.EqualizerPreset == QcyN65Equalizer.CustomPreset)
        {
            SelectedEqualizerPreset = Text.EqualizerPresetLabel("Custom");
            if (state.Equalizer is not null && !HasSameBands(state.Equalizer, GetCustomEqualizerBands()))
            {
                LoadCustomEqualizerBands(state.Equalizer.Bands);
            }

            return;
        }

        var presetKey = _equalizerPresetIds
            .FirstOrDefault(pair => pair.Value == state.EqualizerPreset.Value).Key;
        if (presetKey is not null)
        {
            SelectedEqualizerPreset = Text.EqualizerPresetLabel(presetKey);
        }
    }

    private void SetModel(bool isN65)
    {
        IsN65Model = isN65;
        var selectedCanonical = CanonicalEqualizerPreset(SelectedEqualizerPreset);
        _equalizerPresetIds = isN65 ? N65EqualizerPresetIds : N70EqualizerPresetIds;
        var presets = BuildEqualizerPresets();
        var wasLoading = _isLoading;
        _isLoading = true;
        try
        {
            if (!EqualizerPresets.SequenceEqual(presets))
            {
                EqualizerPresets = presets;
            }

            var targetKey = selectedCanonical is not null &&
                (selectedCanonical == "Custom" || _equalizerPresetIds.ContainsKey(selectedCanonical))
                ? selectedCanonical
                : "Default";
            SelectedEqualizerPreset = Text.EqualizerPresetLabel(targetKey);
        }
        finally
        {
            _isLoading = wasLoading;
        }
    }

    private void UpdateCapabilities(QcyDeviceState state)
    {
        var characteristics = _connection?.Characteristics ?? [];
        var isJieli = state.ProtocolVariant == QcyProtocolVariant.Jieli;
        var commandUuid = isJieli ? QcyUuids.JieliCommand : QcyUuids.Command;
        var notificationUuid = isJieli ? QcyUuids.JieliNotification : QcyUuids.Notification;
        var commandChannelSupported = state.IsConnected &&
            characteristics.Any(info => info.Uuid == commandUuid && info.CanWrite) &&
            characteristics.Any(info => info.Uuid == notificationUuid && info.CanNotify);
        if (isJieli)
        {
            EqualizerSupported = commandChannelSupported;
            EqualizerPresetsSupported = commandChannelSupported;
            EqualizerCapabilityStatus = !state.IsConnected
                ? T("Availability checked on connection", "Disponibilidade verificada ao conectar")
                : T(
                    "Presets from the official app · Custom adjusts the factory tuning (0 dB = default sound)",
                    "Presets do app oficial · Personalizado ajusta a afinação de fábrica (0 dB = som padrão)");
            KeyFunctionsSupported = commandChannelSupported && state.KeyFunctions.Count > 0;
            WearDetectionSupported = false;
            return;
        }

        EqualizerPresetsSupported = state.IsConnected &&
            characteristics.Any(info => info.Uuid == QcyUuids.Equalizer && info.CanWrite);
        var customEqualizerConfirmed = state.IsConnected && state.EqualizerGains.Count == 10;

        EqualizerSupported = commandChannelSupported;
        EqualizerCapabilityStatus = !state.IsConnected
            ? T("Availability checked on connection", "Disponibilidade verificada ao conectar")
            : EqualizerPresetsSupported
            ? T("Presets and custom curve available", "Presets e curva personalizada disponíveis")
            : customEqualizerConfirmed
                ? T("Custom curve available · presets not exposed by the firmware", "Curva personalizada disponível · presets não expostos pelo firmware")
                : commandChannelSupported
                    ? T("Custom curve available through the control channel · presets not exposed by the firmware", "Curva personalizada disponível pelo canal de controle · presets não expostos pelo firmware")
                    : T("Equalizer control channel not found", "Canal de controle do equalizador não encontrado");
        KeyFunctionsSupported = state.IsConnected &&
            characteristics.Any(info => info.Uuid == QcyUuids.KeyFunctions && info.CanWrite);
        WearDetectionSupported = state.IsConnected &&
            state.WearDetectionProtocol != QcyWearDetectionProtocol.Unknown;
    }

    private void N65Gesture_Changed(object? sender, EventArgs eventArgs)
    {
        if (sender is not GestureViewModel { Function: { } function } gesture ||
            _isLoading || _isSynchronizingDevice || _isUpdatingLanguage)
        {
            return;
        }

        PersistAndRun(
            client => client.SetN65KeyFunctionAsync(gesture.Gesture, function),
            T($"{gesture.DisplayName} confirmed by the earbuds", $"{gesture.DisplayName} confirmado pelos fones"));
    }

    private void PersistTouchFunctions()
    {
        if (_isLoading || _isSynchronizingDevice || _isUpdatingLanguage)
        {
            return;
        }

        Save();
        var profileToApply = CreateProfile();
        RunWhenConnected(
            client => client.SetKeyFunctionsAsync(BuildKeyFunctionMap(profileToApply, client.State.KeyFunctions)),
            T("Gestures confirmed by the earbuds", "Gestos confirmados pelos fones"));
    }

    private void LoadCustomEqualizerBands(IEnumerable<QcyEqualizerBand> bands)
    {
        var wasSynchronizing = _isSynchronizingDevice;
        _isSynchronizingDevice = true;
        try
        {
            foreach (var band in CustomEqualizerBands)
            {
                band.Changed -= CustomEqualizerBand_Changed;
            }

            CustomEqualizerBands.Clear();
            foreach (var band in bands.Take(QcyN65Equalizer.MaximumBands))
            {
                var item = new EqualizerBandViewModel(CustomEqualizerBands.Count + 1, band, Text);
                item.Changed += CustomEqualizerBand_Changed;
                CustomEqualizerBands.Add(item);
            }

            CustomEqualizerBandCount = CustomEqualizerBands.Count;
        }
        finally
        {
            _isSynchronizingDevice = wasSynchronizing;
        }
    }

    private void CustomEqualizerBand_Changed(object? sender, EventArgs eventArgs)
    {
        if (!_isSynchronizingDevice && !_isUpdatingLanguage)
        {
            QueueCustomEqualizerChange();
        }
    }

    private void QueueCustomEqualizerChange()
    {
        if (_isLoading || _isUpdatingLanguage)
        {
            return;
        }

        if (CanonicalEqualizerPreset(SelectedEqualizerPreset) != "Custom")
        {
            _isSynchronizingDevice = true;
            try
            {
                SelectedEqualizerPreset = Text.EqualizerPresetLabel("Custom");
            }
            finally
            {
                _isSynchronizingDevice = false;
            }
        }

        Save();
        if (!CanSendToDevice || !IsN65Model)
        {
            return;
        }

        _customEqualizerDebounce?.Cancel();
        _customEqualizerDebounce?.Dispose();
        _customEqualizerDebounce = new CancellationTokenSource();
        _ = SendCustomEqualizerAfterDelayAsync(_customEqualizerDebounce.Token);
    }

    private IReadOnlyList<QcyEqualizerBand> GetCustomEqualizerBands() =>
        CustomEqualizerBands.Select(band => band.ToBand()).ToArray();

    private void RefreshSavedEqualizerCurves(string? selected)
    {
        var wasLoading = _isLoading;
        _isLoading = true;
        try
        {
            SavedEqualizerCurves.Clear();
            foreach (var curve in _savedEqualizerCurves)
            {
                SavedEqualizerCurves.Add(curve.Name);
            }

            SelectedSavedEqualizerCurve = selected;
        }
        finally
        {
            _isLoading = wasLoading;
        }
    }

    private static bool HasSameBands(QcyEqualizerState? state, IReadOnlyList<QcyEqualizerBand> bands) =>
        state is not null && state.Bands.SequenceEqual(bands.Select(QcyN65Equalizer.Clamp));

    private static List<SavedEqualizerBand> ToSavedBands(IEnumerable<QcyEqualizerBand> bands) =>
        bands.Select(band => new SavedEqualizerBand
        {
            Frequency = band.Frequency,
            Gain = band.Gain,
            Q = band.Q,
            Type = band.Type,
        }).ToList();

    private static List<QcyEqualizerBand> FromSavedBands(IEnumerable<SavedEqualizerBand> bands) =>
        bands.Select(band => QcyN65Equalizer.Clamp(new QcyEqualizerBand(band.Frequency, band.Gain, band.Q, band.Type)))
            .Take(QcyN65Equalizer.MaximumBands)
            .ToList();

    private void PersistEqualizerBand()
    {
        if (!_isLoading && !_isSynchronizingDevice && !_isUpdatingLanguage &&
            CanonicalEqualizerPreset(SelectedEqualizerPreset) != "Custom")
        {
            SelectedEqualizerPreset = Text.EqualizerPresetLabel("Custom");
        }

        Save();
    }

    private void PersistAndRun(Func<QcyDeviceClient, Task> action, string successMessage)
    {
        Save();
        RunWhenConnected(action, successMessage);
    }

    private void QueueNoiseControlChange()
    {
        if (!TryGetSelectedNoiseControl(out var requested) || !CanSendToDevice)
        {
            return;
        }

        var version = Interlocked.Increment(ref _noiseControlRequestVersion);
        _pendingNoiseControl = requested;
        _noiseControlCancellation?.Cancel();
        _noiseControlCancellation?.Dispose();
        _noiseControlCancellation = new CancellationTokenSource();
        _ = ApplyNoiseControlAsync(requested, version, _noiseControlCancellation.Token);
    }

    private async Task ApplyNoiseControlAsync(
        QcyNoiseControlState requested,
        long version,
        CancellationToken cancellationToken)
    {
        var client = await EnsureConnectedForActionAsync();
        if (version != Volatile.Read(ref _noiseControlRequestVersion) || cancellationToken.IsCancellationRequested)
        {
            return;
        }

        if (client is null || !client.State.IsConnected)
        {
            if (version == Volatile.Read(ref _noiseControlRequestVersion))
            {
                _pendingNoiseControl = null;
                SaveStatus = T(
                    "Saved locally — could not reconnect to confirm noise control",
                    "Salvo localmente — não foi possível reconectar para confirmar o controle de ruído");
            }

            return;
        }

        try
        {
            var modeName = NoiseControlDisplayName(requested);
            SaveStatus = T($"Applying {modeName}…", $"Aplicando {modeName}…");
            await client.SetNoiseModeAsync(
                requested.Mode,
                requested.CancellationMode ?? QcyNoiseCancellationMode.Adaptive,
                cancellationToken);
            if (version != Volatile.Read(ref _noiseControlRequestVersion))
            {
                return;
            }

            if (client.State.NoiseControl != requested)
            {
                throw new InvalidOperationException(T(
                    "The final reading does not match the latest selection.",
                    "A leitura final não corresponde à última seleção."));
            }

            _pendingNoiseControl = null;
            ApplyDeviceState(client.State);
            SaveStatus = T($"{modeName} confirmed by the earbuds", $"{modeName} confirmado pelos fones");
        }
        catch (OperationCanceledException) when (version != Volatile.Read(ref _noiseControlRequestVersion))
        {
        }
        catch (Exception exception)
        {
            if (version != Volatile.Read(ref _noiseControlRequestVersion))
            {
                return;
            }

            _pendingNoiseControl = null;
            if (client.State.IsConnected)
            {
                ApplyDeviceState(client.State);
            }

            SaveStatus = T(
                $"Not confirmed by the earbuds: {FriendlyError(exception)}",
                $"Não confirmado pelos fones: {FriendlyError(exception)}");
        }
    }

    private async void BatteryRefreshTimer_Tick(object? sender, EventArgs args) =>
        await RunBatteryRefreshTickAsync();

    internal async Task RunBatteryRefreshTickAsync()
    {
        if (IsBusy || IsReconnecting)
        {
            return;
        }

        var now = UtcNow();
        var client = _deviceClient;
        if (client?.State.IsConnected == true)
        {
            if (now - _lastBatteryRefresh < TimeSpan.FromMinutes(1))
            {
                return;
            }

            try
            {
                await client.RefreshBatteryAsync();
                var refreshedAt = UtcNow();
                _lastBatteryRefresh = refreshedAt;
                _reconnectPolicy.RecordSustainedStabilityIfElapsed(refreshedAt);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                _diagnosticLog.Warn($"Periodic battery refresh failed: {exception.Message}");
                if (!client.State.IsConnected)
                {
                    HandleClientDisconnected(client);
                    await DisconnectCoreAsync(updateStatus: false, cancelReconnect: false);
                    return;
                }

                BatteryStatus = T(
                    "Automatic reading failed; trying again shortly",
                    "Leitura automática falhou; tentando novamente em breve");
            }

            return;
        }

        // Read BlueZ Battery1 passively over D-Bus (zero Bluetooth radio / scan overhead).
        BluetoothBatteryInfo? systemBattery = null;
        try
        {
            systemBattery = await _bluetoothTransport.FindWindowsBatteryAsync();
            if (systemBattery is not null && !HasBatteryReading)
            {
                DeviceName = systemBattery.DeviceName;
                LeftBattery = systemBattery.Percentage;
                RightBattery = systemBattery.Percentage;
                _isAggregateBatteryReading = true;
                UpdateBatteryDisplays();
            }
        }
        catch
        {
        }

        if (_manualDisconnect || !_reconnectPolicy.CanRunBackgroundAutoReconnect(UtcNow()))
        {
            return;
        }

        // Only attempt quiet cached reconnect in the background if the earbuds' audio link is actually connected.
        if (systemBattery is { IsConnected: true })
        {
            await DiscoverDevicesCoreAsync(isScheduledReconnect: true, allowActiveScan: false);
        }
    }

    private void RunWhenConnected(Func<QcyDeviceClient, Task> action, string successMessage)
    {
        if (CanSendToDevice)
        {
            _ = RunDeviceActionAsync(action, successMessage);
        }
    }

    private bool CanReconnectOnDemand =>
        NormalizeAddress(_knownBluetoothAddress) is not null ||
        NormalizeAddress(_knownControlAddress) is not null;

    private bool CanSendToDevice =>
        !_isLoading && !_isSynchronizingDevice && !_isUpdatingLanguage &&
        (_deviceClient?.State.IsConnected == true || CanReconnectOnDemand);

    private async Task<QcyDeviceClient?> EnsureConnectedForActionAsync()
    {
        if (_deviceClient?.State.IsConnected == true)
        {
            return _deviceClient;
        }

        if (!CanReconnectOnDemand)
        {
            return null;
        }

        await _onDemandConnectLock.WaitAsync();
        try
        {
            if (_deviceClient?.State.IsConnected == true)
            {
                return _deviceClient;
            }

            if (_activeDiscoveryTask is { } activeTask)
            {
                try
                {
                    await activeTask;
                }
                catch
                {
                }

                if (_deviceClient?.State.IsConnected == true)
                {
                    return _deviceClient;
                }
            }

            _diagnosticLog.Info("Reconnecting on demand to apply user action.");
            _manualDisconnect = false;
            SaveStatus = T("Reconnecting to send change…", "Reconectando para enviar alteração…");
            await DiscoverDevicesCoreAsync(
                isScheduledReconnect: false,
                allowActiveScan: true,
                suppressAutoApply: true);
            return _deviceClient?.State.IsConnected == true ? _deviceClient : null;
        }
        finally
        {
            _onDemandConnectLock.Release();
        }
    }

    private async Task RunDeviceActionAsync(
        Func<QcyDeviceClient, Task> action,
        string successMessage,
        CancellationToken cancellationToken = default)
    {
        var client = await EnsureConnectedForActionAsync();
        cancellationToken.ThrowIfCancellationRequested();
        if (client is null || !client.State.IsConnected)
        {
            _pendingRestartVerification = null;
            SaveStatus = T(
                "Saved locally — could not reconnect to the earbuds",
                "Salvo localmente — não foi possível reconectar aos fones");
            return;
        }

        try
        {
            SaveStatus = T("Sending to the earbuds…", "Enviando para os fones…");
            await action(client);
            SaveStatus = successMessage;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            _diagnosticLog.Warn($"Device action failed: {exception.Message}");
            _pendingRestartVerification = null;
            if (client.State.IsConnected)
            {
                ApplyDeviceState(client.State);
                Save();
            }

            SaveStatus = T(
                $"Not confirmed by the earbuds: {FriendlyError(exception)}",
                $"Não confirmado pelos fones: {FriendlyError(exception)}");
        }
    }

    private async Task SendCustomEqualizerAfterDelayAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(300, cancellationToken);
            var bands = GetCustomEqualizerBands();
            await RunDeviceActionAsync(
                client => client.SetN65EqualizerAsync(bands, cancellationToken),
                T("Custom equalizer confirmed by the earbuds", "Equalizador personalizado confirmado pelos fones"),
                cancellationToken);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task SendChannelBalanceAfterDelayAsync(double value, CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(350, cancellationToken);
            await RunDeviceActionAsync(
                client => client.SetChannelBalanceAsync((byte)Math.Clamp(Math.Round(value), 0, 100), cancellationToken),
                T("Channel balance confirmed by the earbuds", "Balanço de canais confirmado pelos fones"),
                cancellationToken);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task SendPromptVolumeAfterDelayAsync(double value, CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(350, cancellationToken);
            await RunDeviceActionAsync(
                client => client.SetPromptVolumeAsync(value, cancellationToken),
                T("Prompt volume confirmed by the earbuds", "Volume dos avisos confirmado pelos fones"),
                cancellationToken);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task<(BluetoothDeviceInfo? Device, bool AttemptedLiveHandshake)> ConnectFirstAvailableAsync(
        IEnumerable<BluetoothDeviceInfo> candidates,
        bool cancelPendingActions = true,
        CancellationToken cancellationToken = default)
    {
        var attemptedLiveHandshake = false;
        foreach (var candidate in DeduplicateCandidates(candidates))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_manualDisconnect)
            {
                throw new OperationCanceledException(cancellationToken);
            }

            var connectedGatt = false;
            try
            {
                ConnectionStatus = T("Connecting to the QCY control service", "Conectando ao serviço de controle QCY");
                _connection = await _bluetoothTransport.ConnectAsync(candidate, cancellationToken);
                if (_manualDisconnect || cancellationToken.IsCancellationRequested)
                {
                    (_connection as IExplicitDisconnectConnection)?.RequestDisconnectOnDispose();
                    await DisconnectCoreAsync(
                        updateStatus: false,
                        cancelReconnect: false,
                        cancelPendingActions: cancelPendingActions);
                    throw new OperationCanceledException(cancellationToken);
                }

                connectedGatt = true;
                attemptedLiveHandshake = true;
                ConnectionStatus = T("Reading earbud settings and battery", "Lendo configurações e bateria dos fones");
                _deviceClient = await QcyDeviceClient.CreateAsync(_connection, cancellationToken);
                if (_manualDisconnect || cancellationToken.IsCancellationRequested)
                {
                    (_connection as IExplicitDisconnectConnection)?.RequestDisconnectOnDispose();
                    await DisconnectCoreAsync(
                        updateStatus: false,
                        cancelReconnect: false,
                        cancelPendingActions: cancelPendingActions);
                    throw new OperationCanceledException(cancellationToken);
                }

                _deviceClient.StateChanged += DeviceClient_StateChanged;
                _deviceClient.ProtocolTrace += DeviceClient_ProtocolTrace;
                return (candidate, true);
            }
            catch (OperationCanceledException)
            {
                (_connection as IExplicitDisconnectConnection)?.RequestDisconnectOnDispose();
                await DisconnectCoreAsync(
                    updateStatus: false,
                    cancelReconnect: false,
                    cancelPendingActions: cancelPendingActions);
                throw;
            }
            catch (Exception exception)
            {
                var attemptedBleHandshake = connectedGatt || IsLiveBleHandshakeDrop(exception);
                if (attemptedBleHandshake)
                {
                    attemptedLiveHandshake = true;
                }

                _diagnosticLog.Warn(
                    attemptedBleHandshake
                        ? $"GATT handshake failed after connect ({candidate.Name}): {exception.Message}"
                        : $"Candidate connect skipped ({candidate.Name}): {exception.Message}");
                await DisconnectCoreAsync(
                    updateStatus: false,
                    cancelReconnect: false,
                    cancelPendingActions: cancelPendingActions);
                if (attemptedBleHandshake)
                {
                    break;
                }
            }
        }

        return (null, attemptedLiveHandshake);
    }

    private static bool IsLiveBleHandshakeDrop(Exception exception) =>
        Equals(exception.Data["AttemptedLiveBleHandshake"], true) ||
        exception.Message.Contains("BLE link dropped before GATT services resolved", StringComparison.OrdinalIgnoreCase) ||
        exception.Message.Contains("Device disconnected before GATT monitoring started", StringComparison.OrdinalIgnoreCase);

    private static IReadOnlyList<BluetoothDeviceInfo> DeduplicateCandidates(IEnumerable<BluetoothDeviceInfo> candidates)
    {
        var deduplicated = new List<BluetoothDeviceInfo>();
        var indexByAddress = new Dictionary<ulong, int>();

        foreach (var candidate in candidates)
        {
            if (candidate.BluetoothAddress != 0 &&
                indexByAddress.TryGetValue(candidate.BluetoothAddress, out var existingIndex))
            {
                var existing = deduplicated[existingIndex];
                deduplicated[existingIndex] = existing with
                {
                    ControlAddress = existing.ControlAddress ?? candidate.ControlAddress,
                    OtherAddress = existing.OtherAddress ?? candidate.OtherAddress,
                };
                continue;
            }

            if (candidate.BluetoothAddress != 0)
            {
                indexByAddress[candidate.BluetoothAddress] = deduplicated.Count;
            }

            deduplicated.Add(candidate);
        }

        return deduplicated;
    }

    private BluetoothDeviceInfo? CreateRememberedDevice(DeviceProfile profile)
    {
        var bt = NormalizeAddress(profile.KnownBluetoothAddress);
        var control = NormalizeAddress(profile.KnownControlAddress);
        var other = NormalizeAddress(profile.KnownOtherAddress);
        var primaryAddress = bt ?? control ?? other;
        return primaryAddress is null
            ? null
            : new BluetoothDeviceInfo(
                QcyAdvertisement.FormatAddress(primaryAddress.Value),
                DeviceName,
                primaryAddress.Value,
                control,
                other,
                profile.IsN65Model ? QcyUuids.N65VendorId : QcyUuids.N70BlackVendorId,
                short.MinValue,
                0,
                0,
                0,
                false,
                false,
                false,
                DateTimeOffset.UtcNow);
    }

    private static ulong? NormalizeAddress(ulong? address) => address is > 0 ? address : null;

    private void RememberDevice(BluetoothDeviceInfo device)
    {
        if (device.BluetoothAddress != 0)
        {
            _knownBluetoothAddress = device.BluetoothAddress;
        }

        _knownControlAddress = device.ControlAddress ?? _knownControlAddress;
        _knownOtherAddress = device.OtherAddress ?? _knownOtherAddress;
    }

    private void DeviceClient_ProtocolTrace(object? sender, string line)
    {
        _diagnosticLog.Write("BLE", line);
        var entry = $"[{DateTime.Now:HH:mm:ss}] {line}";
        void Append()
        {
            _protocolLogEntries.Add(entry);
            if (_protocolLogEntries.Count > MaxProtocolLogEntries)
            {
                _protocolLogEntries.RemoveAt(0);
            }

            ProtocolLogText = string.Join(Environment.NewLine, _protocolLogEntries);
        }

        _dispatchToUi(Append);
    }

    private async Task DisconnectCoreAsync(
        bool updateStatus,
        bool cancelReconnect = false,
        bool cancelPendingActions = true)
    {
        if (cancelReconnect)
        {
            CancelPendingReconnect();
        }

        if (cancelPendingActions)
        {
            _promptVolumeDebounce?.Cancel();
            _channelBalanceDebounce?.Cancel();
            _customEqualizerDebounce?.Cancel();
            _noiseControlCancellation?.Cancel();
            _pendingNoiseControl = null;
        }
        var clientToDispose = _deviceClient;
        var connectionToDispose = _connection;
        if (clientToDispose is not null)
        {
            clientToDispose.StateChanged -= DeviceClient_StateChanged;
            clientToDispose.ProtocolTrace -= DeviceClient_ProtocolTrace;
        }

        _deviceClient = null;
        _disconnectHandledClient = null;
        _connection = null;

        if (clientToDispose is not null)
        {
            await clientToDispose.DisposeAsync();
        }
        else if (connectionToDispose is not null)
        {
            await connectionToDispose.DisposeAsync();
        }

        IsDeviceConnected = false;
        WearDetectionSupported = false;
        if (!updateStatus && _reconnectPolicy.IsAutoReconnectPaused && IsN65Model && _hasConfirmedJieliCapabilities)
        {
            EqualizerSupported = true;
            EqualizerPresetsSupported = true;
            KeyFunctionsSupported = true;
            EqualizerCapabilityStatus = T(
                "Standby (on-demand) · changes reconnect automatically to apply",
                "Em espera (sob demanda) · alterações reconectam automaticamente para aplicar");
        }
        else
        {
            EqualizerSupported = false;
            EqualizerPresetsSupported = false;
            EqualizerCapabilityStatus = T("Availability checked on connection", "Disponibilidade verificada ao conectar");
            KeyFunctionsSupported = false;
        }

        if (updateStatus)
        {
            ConnectionStatus = T("Control disconnected", "Controle desconectado");
            DiscoveryStatus = T("Control connection closed", "Conexão de controle encerrada");
        }
    }

    private void LoadProfile()
    {
        var profile = _profileStore.Load();
        if (profile is null)
        {
            Save();
            return;
        }

        _isLoading = true;
        try
        {
            ApplyLanguagePreference(profile.Language, saveProfile: false);
            _knownBluetoothAddress = NormalizeAddress(profile.KnownBluetoothAddress);
            _knownControlAddress = NormalizeAddress(profile.KnownControlAddress);
            _knownOtherAddress = NormalizeAddress(profile.KnownOtherAddress);
            SetModel(profile.IsN65Model);
            SelectedNoiseMode = Text.NoiseModeLabel(profile.SelectedNoiseMode);
            SelectedNoiseCancellationMode = Text.NoiseCancellationModeLabel(profile.SelectedNoiseCancellationMode);
            SelectedEqualizerPreset = Text.EqualizerPresetLabel(profile.SelectedEqualizerPreset);
            WearDetection = profile.WearDetection;
            LdacEnabled = profile.LdacEnabled;
            MultipointEnabled = profile.MultipointEnabled;
            GameModeEnabled = profile.GameModeEnabled;
            WindReductionEnabled = profile.WindReductionEnabled;
            SleepModeEnabled = profile.SleepModeEnabled;
            AutoApplyEnabled = profile.AutoApplyEnabled;
            PromptVolume = profile.PromptVolume;
            DynamicEqualizerEnabled = profile.DynamicEqualizerEnabled;
            ChannelBalance = profile.ChannelBalance;
            _savedEqualizerCurves = profile.N65EqualizerCurves;
            RefreshSavedEqualizerCurves(null);
            var customBands = FromSavedBands(profile.N65CustomBands);
            LoadCustomEqualizerBands(customBands.Count > 0 ? customBands : QcyN65Equalizer.FactoryTuning.Bands);
            foreach (var gesture in N65Gestures)
            {
                gesture.Action = profile.N65Gestures.GetValueOrDefault(gesture.Name);
            }

            EqBand1 = profile.EqBands.ElementAtOrDefault(0); EqBand2 = profile.EqBands.ElementAtOrDefault(1);
            EqBand3 = profile.EqBands.ElementAtOrDefault(2); EqBand4 = profile.EqBands.ElementAtOrDefault(3);
            EqBand5 = profile.EqBands.ElementAtOrDefault(4); EqBand6 = profile.EqBands.ElementAtOrDefault(5);
            EqBand7 = profile.EqBands.ElementAtOrDefault(6); EqBand8 = profile.EqBands.ElementAtOrDefault(7);
            EqBand9 = profile.EqBands.ElementAtOrDefault(8); EqBand10 = profile.EqBands.ElementAtOrDefault(9);
            LeftDoubleTap = Text.TouchActionLabel(profile.LeftDoubleTap);
            RightDoubleTap = Text.TouchActionLabel(profile.RightDoubleTap);
            LeftLongPress = Text.TouchActionLabel(profile.LeftLongPress);
            RightLongPress = Text.TouchActionLabel(profile.RightLongPress);
            DisconnectTimeout = Text.DisconnectTimeoutLabel(profile.DisconnectTimeout);
        }
        finally
        {
            _isLoading = false;
        }
    }

    private void LoadStartupSetting()
    {
        _isUpdatingStartupSetting = true;
        try
        {
            RunAtStartupEnabled = _startupService.IsEnabled;
            StartupStatus = RunAtStartupEnabled
                ? T(
                    "Will start in the background, in the system tray only (~/.config/autostart).",
                    "Iniciará em segundo plano, somente na bandeja (~/.config/autostart).")
                : T(
                    "Opens in the background, in the system tray only.",
                    "Abre em segundo plano, somente na bandeja do sistema.");
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or IOException or InvalidOperationException)
        {
            RunAtStartupEnabled = false;
            StartupStatus = T(
                "Could not read the startup setting.",
                "Não foi possível ler a configuração de inicialização.");
        }
        finally
        {
            _isUpdatingStartupSetting = false;
        }
    }

    private void Save()
    {
        if (_isLoading || _isSynchronizingDevice || _isUpdatingLanguage)
        {
            return;
        }

        try
        {
            _profileStore.Save(CreateProfile());
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _diagnosticLog.Warn($"Failed to persist local profile: {exception.Message}");
            SaveStatus = T(
                "Could not save preferences to disk",
                "Não foi possível salvar as preferências no disco");
        }
    }

    private DeviceProfile CreateProfile() => new()
    {
        ProfileVersion = 4,
        Language = _languagePreference,
        KnownBluetoothAddress = _knownBluetoothAddress,
        KnownControlAddress = _knownControlAddress,
        KnownOtherAddress = _knownOtherAddress,
        SelectedNoiseMode = CanonicalNoiseMode(SelectedNoiseMode) ?? "Noise cancellation",
        SelectedNoiseCancellationMode = CanonicalNoiseCancellationMode(SelectedNoiseCancellationMode) ?? "Adaptive",
        SelectedEqualizerPreset = CanonicalEqualizerPreset(SelectedEqualizerPreset) ?? "Default",
        WearDetection = WearDetection,
        LdacEnabled = LdacEnabled,
        MultipointEnabled = MultipointEnabled,
        GameModeEnabled = GameModeEnabled,
        WindReductionEnabled = WindReductionEnabled,
        SleepModeEnabled = SleepModeEnabled,
        AutoApplyEnabled = AutoApplyEnabled,
        PromptVolume = PromptVolume,
        IsN65Model = IsN65Model,
        DynamicEqualizerEnabled = DynamicEqualizerEnabled,
        ChannelBalance = ChannelBalance,
        N65CustomBands = ToSavedBands(GetCustomEqualizerBands()),
        N65EqualizerCurves = _savedEqualizerCurves,
        N65Gestures = N65Gestures
            .Where(gesture => gesture.Action is not null)
            .ToDictionary(gesture => gesture.Name, gesture => gesture.Action!),
        EqBands = GetEqualizerBands(),
        LeftDoubleTap = CanonicalTouchAction(LeftDoubleTap) ?? "Play / pause",
        RightDoubleTap = CanonicalTouchAction(RightDoubleTap) ?? "Next track",
        LeftLongPress = CanonicalTouchAction(LeftLongPress) ?? "Noise control",
        RightLongPress = CanonicalTouchAction(RightLongPress) ?? "Voice assistant",
        DisconnectTimeout = CanonicalDisconnectTimeout(DisconnectTimeout) ?? "Never",
    };

    private void ApplyLanguagePreference(string? preference, bool saveProfile)
    {
        var normalized = AppLanguage.NormalizePreference(preference);
        var noiseModeKey = CanonicalNoiseMode(SelectedNoiseMode) ?? "Noise cancellation";
        var noiseCancellationKey = CanonicalNoiseCancellationMode(SelectedNoiseCancellationMode) ?? "Adaptive";
        var eqPresetKey = CanonicalEqualizerPreset(SelectedEqualizerPreset) ?? "Default";
        var leftDoubleKey = CanonicalTouchAction(LeftDoubleTap) ?? "Play / pause";
        var rightDoubleKey = CanonicalTouchAction(RightDoubleTap) ?? "Next track";
        var leftLongKey = CanonicalTouchAction(LeftLongPress) ?? "Noise control";
        var rightLongKey = CanonicalTouchAction(RightLongPress) ?? "Voice assistant";
        var timeoutKey = CanonicalDisconnectTimeout(DisconnectTimeout) ?? "Never";

        _isUpdatingLanguage = true;
        try
        {
            _languagePreference = normalized;
            Text.SetPortuguese(AppLanguage.IsPortuguese(normalized));

            LanguageOptions = BuildLanguageOptions();
            SelectedLanguageOption = Text.LanguageOptionLabel(normalized);
            NoiseModes = BuildNoiseModes();
            NoiseCancellationModes = BuildNoiseCancellationModes();
            TouchActions = BuildTouchActions();
            DisconnectTimeouts = BuildDisconnectTimeouts();
            EqualizerPresets = BuildEqualizerPresets();

            SelectedNoiseMode = Text.NoiseModeLabel(noiseModeKey);
            SelectedNoiseCancellationMode = Text.NoiseCancellationModeLabel(noiseCancellationKey);
            SelectedEqualizerPreset = Text.EqualizerPresetLabel(eqPresetKey);
            LeftDoubleTap = Text.TouchActionLabel(leftDoubleKey);
            RightDoubleTap = Text.TouchActionLabel(rightDoubleKey);
            LeftLongPress = Text.TouchActionLabel(leftLongKey);
            RightLongPress = Text.TouchActionLabel(rightLongKey);
            DisconnectTimeout = Text.DisconnectTimeoutLabel(timeoutKey);

            // Re-notify selected items after replacing ItemsSource so identical labels
            // across languages (e.g. "Normal", "Pop", "Rock", "English") stay visually selected.
            OnPropertyChanged(nameof(SelectedLanguageOption));
            OnPropertyChanged(nameof(SelectedNoiseMode));
            OnPropertyChanged(nameof(SelectedNoiseCancellationMode));
            OnPropertyChanged(nameof(SelectedEqualizerPreset));
            OnPropertyChanged(nameof(LeftDoubleTap));
            OnPropertyChanged(nameof(RightDoubleTap));
            OnPropertyChanged(nameof(LeftLongPress));
            OnPropertyChanged(nameof(RightLongPress));
            OnPropertyChanged(nameof(DisconnectTimeout));

            foreach (var gesture in N65Gestures)
            {
                gesture.RefreshLanguage();
            }

            foreach (var band in CustomEqualizerBands)
            {
                band.RefreshLanguage();
            }

            OnPropertyChanged(nameof(ChannelBalanceDisplay));
            OnPropertyChanged(nameof(GameModeDescription));
            OnPropertyChanged(nameof(BluezTimeoutDiagnosticText));
            OnPropertyChanged(nameof(TrayToolTipText));
            OnPropertyChanged(nameof(SelectedEarbudGestures));
            TrayStateChanged?.Invoke(this, EventArgs.Empty);

            ApplyIdleLocalizedTexts();
            if (_deviceClient is { State.IsConnected: true })
            {
                UpdateCapabilities(_deviceClient.State);
            }

            StartupStatus = RunAtStartupEnabled
                ? T(
                    "Will start in the background, in the system tray only (~/.config/autostart).",
                    "Iniciará em segundo plano, somente na bandeja (~/.config/autostart).")
                : T(
                    "Opens in the background, in the system tray only.",
                    "Abre em segundo plano, somente na bandeja do sistema.");

            if (saveProfile)
            {
                SaveStatus = T("Language switched to English", "Idioma alterado para Português (Brasil)");
            }
        }
        finally
        {
            _isUpdatingLanguage = false;
        }

        if (saveProfile)
        {
            Save();
        }
    }

    private void ApplyIdleLocalizedTexts()
    {
        ConnectionStatus = IsDeviceConnected
            ? T("QCY control connected", "Controle QCY conectado")
            : T("Control disconnected", "Controle desconectado");
        if (IsDeviceConnected)
        {
            DiscoveryStatus = T(
                "QCY control channel connected and validated",
                "Canal de controle QCY conectado e validado");
            BatteryStatus = T(
                "Updates automatically while the control channel is connected",
                "Atualiza automaticamente enquanto o canal de controle estiver conectado");
        }
        else if (!IsBusy && !IsReconnecting)
        {
            if (_reconnectPolicy.IsAutoReconnectPaused)
            {
                ApplyInstabilityPausedStatus(logWarning: false);
            }
            else
            {
                DiscoveryStatus = _manualDisconnect
                    ? T("Control connection closed", "Conexão de controle encerrada")
                    : T(
                        "Ready to find the QCY control channel",
                        "Pronto para encontrar o canal de controle QCY");
                EqualizerCapabilityStatus = T(
                    "Availability checked on connection",
                    "Disponibilidade verificada ao conectar");
            }

            BatteryStatus = HasBatteryReading
                ? T(
                    "Showing the last reading received from the earbuds",
                    "Mostrando a última leitura recebida dos fones")
                : T(
                    "Looking for a recent battery reading",
                    "Procurando uma leitura recente de bateria");
        }

        if (!_hasStarted)
        {
            SaveStatus = T("Local preferences loaded", "Preferências locais carregadas");
        }

        if (_protocolLogEntries.Count == 0)
        {
            ProtocolLogText = T(
                "No Bluetooth frames recorded yet.",
                "Nenhum pacote Bluetooth registrado ainda.");
        }
    }

    private string T(string en, string pt) => Text.IsPortuguese ? pt : en;

    private string[] BuildLanguageOptions() => CanonicalLanguageCodes.Select(Text.LanguageOptionLabel).ToArray();
    private string[] BuildNoiseModes() => CanonicalNoiseModes.Select(Text.NoiseModeLabel).ToArray();
    private string[] BuildNoiseCancellationModes() => CanonicalNoiseCancellationModes.Select(Text.NoiseCancellationModeLabel).ToArray();
    private string[] BuildTouchActions() => CanonicalTouchActions.Select(Text.TouchActionLabel).ToArray();
    private string[] BuildDisconnectTimeouts() => CanonicalDisconnectTimeouts.Select(Text.DisconnectTimeoutLabel).ToArray();
    private string[] BuildEqualizerPresets() => [.. _equalizerPresetIds.Keys.Select(Text.EqualizerPresetLabel), Text.EqualizerPresetLabel("Custom")];

    private string? CanonicalLanguageCode(string? value) =>
        CanonicalLanguageCodes.FirstOrDefault(code =>
            string.Equals(code, value, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(Text.LanguageOptionLabel(code), value, StringComparison.Ordinal));

    private string? CanonicalNoiseMode(string? value) =>
        CanonicalNoiseModes.FirstOrDefault(key =>
            string.Equals(key, value, StringComparison.Ordinal) ||
            string.Equals(Text.NoiseModeLabel(key), value, StringComparison.Ordinal));

    private string? CanonicalNoiseCancellationMode(string? value) =>
        CanonicalNoiseCancellationModes.FirstOrDefault(key =>
            string.Equals(key, value, StringComparison.Ordinal) ||
            string.Equals(Text.NoiseCancellationModeLabel(key), value, StringComparison.Ordinal));

    private string? CanonicalEqualizerPreset(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return null;
        }

        if (string.Equals("Custom", value, StringComparison.Ordinal) ||
            string.Equals(Text.EqualizerPresetLabel("Custom"), value, StringComparison.Ordinal))
        {
            return "Custom";
        }

        return _equalizerPresetIds.Keys.FirstOrDefault(key =>
            string.Equals(key, value, StringComparison.Ordinal) ||
            string.Equals(Text.EqualizerPresetLabel(key), value, StringComparison.Ordinal));
    }

    private string? CanonicalTouchAction(string? value) =>
        CanonicalTouchActions.FirstOrDefault(key =>
            string.Equals(key, value, StringComparison.Ordinal) ||
            string.Equals(Text.TouchActionLabel(key), value, StringComparison.Ordinal));

    private string? CanonicalDisconnectTimeout(string? value) =>
        CanonicalDisconnectTimeouts.FirstOrDefault(key =>
            string.Equals(key, value, StringComparison.Ordinal) ||
            string.Equals(Text.DisconnectTimeoutLabel(key), value, StringComparison.Ordinal));

    private double[] GetEqualizerBands() =>
        [EqBand1, EqBand2, EqBand3, EqBand4, EqBand5, EqBand6, EqBand7, EqBand8, EqBand9, EqBand10];

    private void UpdateBatteryDisplays()
    {
        if (_isAggregateBatteryReading)
        {
            LeftBatteryDisplay = $"{LeftBattery:F0}%*";
            RightBatteryDisplay = $"{RightBattery:F0}%*";
            CaseBatteryDisplay = "—";
            OnPropertyChanged(nameof(TrayToolTipText));
            TrayStateChanged?.Invoke(this, EventArgs.Empty);
            return;
        }

        LeftBatteryDisplay = IsDeviceConnected || LeftBattery > 0 ? $"{LeftBattery:F0}%" : "—";
        RightBatteryDisplay = IsDeviceConnected || RightBattery > 0 ? $"{RightBattery:F0}%" : "—";
        CaseBatteryDisplay = IsDeviceConnected || CaseBattery > 0 ? $"{CaseBattery:F0}%" : "—";
        OnPropertyChanged(nameof(TrayToolTipText));
        TrayStateChanged?.Invoke(this, EventArgs.Empty);
    }

    private bool HasBatteryReading => LeftBattery > 0 || RightBattery > 0 || CaseBattery > 0;

    private static Dictionary<byte, byte> BuildKeyFunctionMap(
        DeviceProfile profile,
        IReadOnlyDictionary<byte, byte> current)
    {
        var mappings = new Dictionary<byte, byte>(current)
        {
            [0x03] = TouchActionIds[profile.LeftDoubleTap],
            [0x04] = TouchActionIds[profile.RightDoubleTap],
            [0x09] = TouchActionIds[profile.LeftLongPress],
            [0x0A] = TouchActionIds[profile.RightLongPress],
        };
        return mappings;
    }

    private static QcyNoiseMode ToNoiseMode(string value) => value switch
    {
        "Transparency" => QcyNoiseMode.Transparency,
        "Normal" => QcyNoiseMode.Normal,
        _ => QcyNoiseMode.NoiseCancellation,
    };

    private static QcyNoiseControlState ToNoiseControl(string mode, string cancellationMode, bool isN65) =>
        QcyNoiseControlState.Create(
            ToNoiseMode(mode),
            isN65
                ? QcyNoiseCancellationMode.Adaptive
                : NoiseCancellationModeIds.GetValueOrDefault(
                    cancellationMode,
                    QcyNoiseCancellationMode.Adaptive));

    private bool TryGetSelectedNoiseControl(out QcyNoiseControlState state)
    {
        var modeKey = CanonicalNoiseMode(SelectedNoiseMode);
        var cancellationKey = CanonicalNoiseCancellationMode(SelectedNoiseCancellationMode);
        if (modeKey is null || cancellationKey is null)
        {
            state = null!;
            return false;
        }

        state = ToNoiseControl(modeKey, cancellationKey, IsN65Model);
        return true;
    }

    private static string FromNoiseCancellationMode(QcyNoiseCancellationMode value) =>
        NoiseCancellationModeIds.First(pair => pair.Value == value).Key;

    private string NoiseControlDisplayName(QcyNoiseControlState state) =>
        state.Mode == QcyNoiseMode.NoiseCancellation && state.CancellationMode.HasValue
            ? Text.NoiseCancellationModeLabel(FromNoiseCancellationMode(state.CancellationMode.Value))
            : Text.NoiseModeLabel(FromNoiseMode(state.Mode));

    private static string FromNoiseMode(QcyNoiseMode value) => value switch
    {
        QcyNoiseMode.Transparency => "Transparency",
        QcyNoiseMode.Normal => "Normal",
        _ => "Noise cancellation",
    };

    private static ushort ToAutoPowerOffMinutes(string value) => value switch
    {
        "5 minutes" => 5,
        "15 minutes" => 15,
        "30 minutes" => 30,
        "1 hour" => 60,
        _ => ushort.MaxValue,
    };

    private static string FromAutoPowerOffMinutes(ushort value) => value switch
    {
        5 => "5 minutes",
        15 => "15 minutes",
        30 => "30 minutes",
        60 => "1 hour",
        _ => "Never",
    };

    private static string FromTouchAction(byte id) =>
        TouchActionIds.FirstOrDefault(pair => pair.Value == id).Key ?? "No action";

    private string FriendlyError(Exception exception) => exception switch
    {
        UnauthorizedAccessException => T(
            "Linux / D-Bus blocked Bluetooth access for the app.",
            "O Linux / D-Bus bloqueou o acesso ao Bluetooth para o aplicativo."),
        OperationCanceledException => T(
            "Bluetooth operation canceled.",
            "Operação Bluetooth cancelada."),
        _ => exception.Message,
    };
}
