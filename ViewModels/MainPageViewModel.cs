using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Xaml.Controls;
using OpenQCY_Desktop.Bluetooth;
using OpenQCY_Desktop.Device;
using OpenQCY_Desktop.Protocol;
using OpenQCY_Desktop.Services;
using Windows.UI;

namespace OpenQCY_Desktop.ViewModels;

public partial class MainPageViewModel : ObservableObject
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
    private static readonly TimeSpan[] ReconnectRetryDelays =
    [
        TimeSpan.FromSeconds(5),
        TimeSpan.FromSeconds(4),
        TimeSpan.FromSeconds(6),
    ];
    private const int MaxProtocolLogEntries = 50;

    private readonly ProfileStore _profileStore = new();
    private readonly WindowsStartupService _windowsStartupService = new();
    private readonly IBluetoothTransport _bluetoothTransport = new WindowsBluetoothTransport();
    private readonly List<string> _protocolLogEntries = [];
    private IBluetoothDeviceConnection? _connection;
    private QcyDeviceClient? _deviceClient;
    private IReadOnlyDictionary<string, byte> _equalizerPresetIds = N70EqualizerPresetIds;
    private CancellationTokenSource? _promptVolumeDebounce;
    private CancellationTokenSource? _channelBalanceDebounce;
    private CancellationTokenSource? _customEqualizerDebounce;
    private CancellationTokenSource? _reconnectCancellation;
    private List<SavedEqualizerCurve> _savedEqualizerCurves = [];
    private CancellationTokenSource? _noiseControlCancellation;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _batteryRefreshTimer;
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
    private bool _manualDisconnect;
    private bool _hasStarted;
    private bool _isLoading;
    private bool _isSynchronizingDevice;
    private bool _isUpdatingStartupSetting;
    private bool _isUpdatingLanguage;

    public UiStrings Text { get; } = new();

    public MainPageViewModel()
    {
        Text.SetPortuguese(AppLanguage.IsPortuguese(_languagePreference));
        N65Gestures = new GestureViewModel[]
        {
            new("Single tap", true, 0x01, 0x06, Text),
            new("Single tap", false, 0x02, 0x05, Text),
            new("Double tap", true, 0x03, 0x01, Text),
            new("Double tap", false, 0x04, 0x03, Text),
            new("Triple tap", true, 0x05, 0x02, Text),
            new("Triple tap", false, 0x06, 0x0B, Text),
            new("Press and hold", true, 0x09, 0x04, Text),
            new("Press and hold", false, 0x0A, 0x04, Text),
        };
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
    public partial string StartupStatus { get; set; } = "Opens in the background, in the notification area only.";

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

    [ObservableProperty]
    public partial double EqBand1 { get; set; }

    [ObservableProperty]
    public partial double EqBand2 { get; set; }

    [ObservableProperty]
    public partial double EqBand3 { get; set; }

    [ObservableProperty]
    public partial double EqBand4 { get; set; }

    [ObservableProperty]
    public partial double EqBand5 { get; set; }

    [ObservableProperty]
    public partial double EqBand6 { get; set; }

    [ObservableProperty]
    public partial double EqBand7 { get; set; }

    [ObservableProperty]
    public partial double EqBand8 { get; set; }

    [ObservableProperty]
    public partial double EqBand9 { get; set; }

    [ObservableProperty]
    public partial double EqBand10 { get; set; }

    public ObservableCollection<EqualizerBandViewModel> CustomEqualizerBands { get; } = [];

    public ObservableCollection<string> SavedEqualizerCurves { get; } = [];

    // Factory functions come from the first capture, before any gesture was changed.
    public IReadOnlyList<GestureViewModel> N65Gestures { get; }

    [ObservableProperty]
    public partial bool IsLeftEarbudSelected { get; set; } = true;

    public bool IsRightEarbudSelected => !IsLeftEarbudSelected;

    public IReadOnlyList<GestureViewModel> SelectedEarbudGestures =>
        N65Gestures.Where(gesture => gesture.IsLeft == IsLeftEarbudSelected).ToArray();

    [ObservableProperty]
    public partial double CustomEqualizerBandCount { get; set; }

    [ObservableProperty]
    public partial string? SelectedSavedEqualizerCurve { get; set; }

    [ObservableProperty]
    public partial string EqualizerCurveName { get; set; } = "";







    [ObservableProperty]
    public partial string LeftDoubleTap { get; set; } = "Play / pause";

    [ObservableProperty]
    public partial string RightDoubleTap { get; set; } = "Next track";

    [ObservableProperty]
    public partial string LeftLongPress { get; set; } = "Noise control";

    [ObservableProperty]
    public partial string RightLongPress { get; set; } = "Voice assistant";

    [ObservableProperty]
    public partial string DisconnectTimeout { get; set; } = "Never";

    [ObservableProperty]
    public partial string SaveStatus { get; set; } = "Local preferences loaded";

    [ObservableProperty]
    public partial string DiscoveryStatus { get; set; } = "Ready to find the QCY control channel";

    [ObservableProperty]
    public partial string DeviceName { get; set; } = "QCY MeloBuds";

    [ObservableProperty]
    public partial string ConnectionStatus { get; set; } = "Control disconnected";

    [ObservableProperty]
    public partial string FirmwareVersion { get; set; } = "—";

    [ObservableProperty]
    public partial string LeftBatteryDisplay { get; set; } = "—";

    [ObservableProperty]
    public partial string RightBatteryDisplay { get; set; } = "—";

    [ObservableProperty]
    public partial string CaseBatteryDisplay { get; set; } = "—";

    [ObservableProperty]
    public partial string BatteryStatus { get; set; } = "Looking for a recent battery reading";

    [ObservableProperty]
    public partial double LeftBattery { get; set; }

    [ObservableProperty]
    public partial double RightBattery { get; set; }

    [ObservableProperty]
    public partial double CaseBattery { get; set; }

    [ObservableProperty]
    public partial bool IsDeviceConnected { get; set; }

    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    [ObservableProperty]
    public partial bool IsReconnecting { get; set; }

    [ObservableProperty]
    public partial string ProtocolLogText { get; set; } = "No Bluetooth frames recorded yet.";

    [ObservableProperty]
    public partial bool WearDetectionSupported { get; set; }

    [ObservableProperty]
    public partial bool EqualizerSupported { get; set; }

    [ObservableProperty]
    public partial bool EqualizerPresetsSupported { get; set; }

    [ObservableProperty]
    public partial string EqualizerCapabilityStatus { get; set; } = "Availability checked on connection";

    [ObservableProperty]
    public partial bool KeyFunctionsSupported { get; set; }

    [ObservableProperty]
    public partial bool IsN65Model { get; set; }

    public bool IsN70Model => !IsN65Model;

    public bool IsNotBusy => !IsBusy;

    public bool ShowActivityBar => IsBusy || IsReconnecting;

    public bool HasFirmwareVersion => !string.IsNullOrWhiteSpace(FirmwareVersion) && FirmwareVersion != "—";

    public string ModelLabel => IsN65Model ? "MeloBuds N65" : "MeloBuds N70";

    public bool ShowCancellationModes => IsNoiseCancellationSelected && !IsN65Model;

    public string GameModeDescription => IsN65Model
        ? T(
            "Low latency for games and videos. Changing it briefly restarts the earbuds' connection.",
            "Baixa latência para jogos e vídeos. Alterar reinicia brevemente a conexão dos fones.")
        : T(
            "Prioritizes low latency for games and videos on your PC.",
            "Prioriza baixa latência para jogos e vídeos no PC.");

    public Color ConnectionIndicatorColor => IsDeviceConnected
        ? Color.FromArgb(255, 39, 194, 130)
        : (IsBusy || IsReconnecting)
            ? Color.FromArgb(255, 255, 179, 92)
            : Color.FromArgb(255, 108, 118, 133);

    public Color ConnectionStatusColor => IsDeviceConnected
        ? Color.FromArgb(255, 102, 214, 163)
        : (IsBusy || IsReconnecting)
            ? Color.FromArgb(255, 255, 179, 92)
            : Color.FromArgb(255, 169, 176, 187);

    public InfoBarSeverity ConnectionInfoSeverity => IsDeviceConnected
        ? InfoBarSeverity.Success
        : (IsBusy || IsReconnecting)
            ? InfoBarSeverity.Informational
            : InfoBarSeverity.Warning;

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

            return $"OpenQCY · {ModelLabel} · {T("Disconnected", "Desconectado")}";
        }
    }

    public async Task StartAsync()
    {
        if (_hasStarted)
        {
            return;
        }

        _hasStarted = true;
        _batteryRefreshTimer = App.DispatcherQueue.CreateTimer();
        _batteryRefreshTimer.Interval = TimeSpan.FromSeconds(30);
        _batteryRefreshTimer.IsRepeating = true;
        _batteryRefreshTimer.Tick += BatteryRefreshTimer_Tick;
        _batteryRefreshTimer.Start();
        await DiscoverDevicesAsync();
    }

    [RelayCommand]
    private Task DiscoverDevicesAsync()
    {
        _manualDisconnect = false;
        return DiscoverDevicesCoreAsync(isScheduledReconnect: false);
    }

    private async Task DiscoverDevicesCoreAsync(bool isScheduledReconnect)
    {
        if (IsBusy)
        {
            return;
        }

        if (!isScheduledReconnect)
        {
            CancelPendingReconnect();
        }

        IsBusy = true;
        var desiredProfile = CreateProfile();
        BluetoothBatteryInfo? windowsBattery = null;
        try
        {
            await DisconnectCoreAsync(updateStatus: false, cancelReconnect: !isScheduledReconnect);
            windowsBattery = await _bluetoothTransport.FindWindowsBatteryAsync();
            if (windowsBattery is not null)
            {
                DeviceName = windowsBattery.DeviceName;
                LeftBattery = windowsBattery.Percentage;
                RightBattery = windowsBattery.Percentage;
                CaseBattery = 0;
                _isAggregateBatteryReading = true;
                UpdateBatteryDisplays();
                BatteryStatus = windowsBattery.IsConnected
                    ? T(
                        "Overall estimate provided by Windows; connecting to read each side",
                        "Estimativa geral informada pelo Windows; conectando para ler cada lado")
                    : T(
                        "Last overall estimate stored by Windows",
                        "Última estimativa geral armazenada pelo Windows");
            }

            DiscoveryStatus = T(
                "Looking for the earbuds already known to Windows…",
                "Procurando fones já conhecidos pelo Windows…");
            ConnectionStatus = T(
                "Looking for the saved control channel",
                "Procurando o canal de controle salvo");

            var knownDevices = (await _bluetoothTransport.FindPairedQcyDevicesAsync())
                .Where(device => QcyUuids.IsSupported(device.VendorId))
                .ToList();
            var rememberedDevice = CreateRememberedDevice(desiredProfile);
            if (rememberedDevice is not null)
            {
                knownDevices.Insert(0, rememberedDevice);
            }

            var target = await ConnectFirstAvailableAsync(knownDevices);
            if (target is null)
            {
                DiscoveryStatus = T(
                    "The earbuds were not cached; scanning for BLE advertisements…",
                    "Fones não estavam em cache; buscando anúncios BLE…");
                ConnectionStatus = T(
                    "Looking for the control channel advertisement",
                    "Procurando anúncio do canal de controle");
                var advertisedDevices = await _bluetoothTransport.ScanForQcyDevicesAsync(TimeSpan.FromSeconds(8));
                var advertisedSupported = advertisedDevices
                    .Where(device => QcyUuids.IsSupported(device.VendorId))
                    .ToArray();
                target = await ConnectFirstAvailableAsync(advertisedSupported);
                if (target is null)
                {
                    throw new InvalidOperationException(T(
                        "The earbuds were not found in the Windows cache and did not advertise their control channel. Open the case or remove an earbud and try again.",
                        "Os fones não foram encontrados no cache do Windows nem anunciaram o canal de controle. Abra o estojo ou retire um fone e tente novamente."));
                }
            }

            _lastBatteryRefresh = DateTimeOffset.UtcNow;
            DeviceName = target.Name;
            var isFirstConnection = NormalizeAddress(desiredProfile.KnownBluetoothAddress) is null &&
                NormalizeAddress(desiredProfile.KnownControlAddress) is null &&
                NormalizeAddress(desiredProfile.KnownOtherAddress) is null;
            var modelChanged = _deviceClient!.IsJieli != desiredProfile.IsN65Model;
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

            ApplyDeviceState(_deviceClient!.State);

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

            // On the first connection, or with a different model, keep the earbuds' settings instead of
            // overwriting them with the defaults.
            var shouldReapply = desiredProfile.AutoApplyEnabled && !isFirstConnection && !modelChanged && !isScheduledReconnect;
            if (shouldReapply)
            {
                SaveStatus = T(
                    "Reapplying the saved profile to the earbuds…",
                    "Reaplicando o perfil salvo nos fones…");
                await ApplyProfileToDeviceAsync(
                    desiredProfile,
                    allowRestartSettings: DateTimeOffset.UtcNow - _lastAutoAppliedRestartAt >= RestartAutoApplyCooldown);
            }

            if (_deviceClient is null)
            {
                return;
            }

            ApplyDeviceState(_deviceClient.State);
            if (_deviceClient.State.IsConnected)
            {
                DiscoveryStatus = T(
                    "QCY control channel connected and validated",
                    "Canal de controle QCY conectado e validado");
                BatteryStatus = T(
                    "Updates automatically while the control channel is connected",
                    "Atualiza automaticamente enquanto o canal de controle estiver conectado");
                Save();
                SaveStatus = shouldReapply
                    ? T("Profile confirmed by the earbuds", "Perfil confirmado pelos fones")
                    : T("Current earbud state loaded", "Estado atual dos fones carregado");
            }
        }
        catch (Exception exception)
        {
            await DisconnectCoreAsync(updateStatus: false, cancelReconnect: !isScheduledReconnect);
            ConnectionStatus = T("Control disconnected", "Controle desconectado");
            DiscoveryStatus = FriendlyError(exception);
            SaveStatus = T("Your preferences remain saved on this PC", "Suas preferências continuam salvas neste PC");
            BatteryStatus = windowsBattery is not null
                ? T(
                    "Overall Windows estimate; open the case to read each earbud and the case",
                    "Estimativa geral do Windows; abra o estojo para ler cada fone e o estojo")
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
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task DisconnectDeviceAsync()
    {
        _manualDisconnect = true;
        await DisconnectCoreAsync(updateStatus: true, cancelReconnect: true);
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
        if (_deviceClient is null || !_deviceClient.State.IsConnected)
        {
            SaveStatus = T(
                "Profile saved — connect the earbuds to apply it",
                "Perfil salvo — conecte os fones para aplicar");
            return;
        }

        await RunDeviceActionAsync(
            client => ApplyProfileToDeviceAsync(CreateProfile()),
            T("Profile applied and confirmed by the earbuds", "Perfil aplicado e confirmado pelos fones"));
    }

    [RelayCommand]
    private async Task ApplyEqualizerAsync()
    {
        if (_deviceClient is null || !_deviceClient.State.IsConnected)
        {
            SaveStatus = T(
                "Equalizer saved — connect the earbuds to apply it",
                "Equalizador salvo — conecte os fones para aplicar");
            return;
        }

        var canonicalPreset = CanonicalEqualizerPreset(SelectedEqualizerPreset);
        if (canonicalPreset == "Custom" && IsN65Model)
        {
            await RunDeviceActionAsync(
                client => client.SetN65EqualizerAsync(GetCustomEqualizerBands()),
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

            await RunDeviceActionAsync(
                client => client.SetCustomEqualizerAsync(GetEqualizerBands()),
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
            EqBand1 = 0;
            EqBand2 = 0;
            EqBand3 = 0;
            EqBand4 = 0;
            EqBand5 = 0;
            EqBand6 = 0;
            EqBand7 = 0;
            EqBand8 = 0;
            EqBand9 = 0;
            EqBand10 = 0;
            SelectedEqualizerPreset = Text.EqualizerPresetLabel("Custom");
        }
        finally
        {
            _isSynchronizingDevice = false;
        }

        Save();
        SaveStatus = T("Equalizer reset — click Apply", "Equalizador redefinido — clique em Aplicar");
    }

    public void Shutdown()
    {
        _batteryRefreshTimer?.Stop();
        CancelPendingReconnect();
        _ = DisconnectCoreAsync(updateStatus: false, cancelReconnect: true);
    }

    partial void OnSelectedLanguageOptionChanged(string value)
    {
        if (string.IsNullOrEmpty(value) || _isLoading || _isUpdatingLanguage)
        {
            return;
        }

        var code = CanonicalLanguageCode(value);
        if (code is null)
        {
            return;
        }

        ApplyLanguagePreference(code, saveProfile: true);
    }

    partial void OnSelectedNoiseModeChanged(string value)
    {
        OnPropertyChanged(nameof(IsNoiseCancellationSelected));
        OnPropertyChanged(nameof(ShowCancellationModes));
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
            RunWhenConnected(
                client => client.SetN65EqualizerAsync(GetCustomEqualizerBands()),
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
        if (CanSendToDevice && IsN65Model)
        {
            _pendingRestartVerification = ("LDAC", value);
            _lastAutoAppliedRestartAt = DateTimeOffset.UtcNow;
        }

        PersistAndRun(
            client => client.SetLdacAsync(value),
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
        if (CanSendToDevice && IsN65Model)
        {
            _pendingRestartVerification = ("Game mode", value);
            _lastAutoAppliedRestartAt = DateTimeOffset.UtcNow;
        }

        PersistAndRun(
            client => client.SetGameModeAsync(value),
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
            App.DispatcherQueue.TryEnqueue(() =>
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
        OnPropertyChanged(nameof(ShowCancellationModes));
        OnPropertyChanged(nameof(GameModeDescription));
        OnPropertyChanged(nameof(TrayToolTipText));
    }

    partial void OnFirmwareVersionChanged(string value)
    {
        OnPropertyChanged(nameof(HasFirmwareVersion));
    }

    partial void OnIsDeviceConnectedChanged(bool value)
    {
        OnPropertyChanged(nameof(ConnectionIndicatorColor));
        OnPropertyChanged(nameof(ConnectionStatusColor));
        OnPropertyChanged(nameof(ConnectionInfoSeverity));
        OnPropertyChanged(nameof(TrayToolTipText));
    }

    partial void OnIsBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(IsNotBusy));
        OnPropertyChanged(nameof(ShowActivityBar));
        OnPropertyChanged(nameof(ConnectionIndicatorColor));
        OnPropertyChanged(nameof(ConnectionStatusColor));
        OnPropertyChanged(nameof(ConnectionInfoSeverity));
    }

    partial void OnIsReconnectingChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowActivityBar));
        OnPropertyChanged(nameof(ConnectionIndicatorColor));
        OnPropertyChanged(nameof(ConnectionStatusColor));
        OnPropertyChanged(nameof(ConnectionInfoSeverity));
        OnPropertyChanged(nameof(TrayToolTipText));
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
            _windowsStartupService.SetEnabled(value);
            StartupStatus = value
                ? T(
                    "Will start in the background, in the notification area only.",
                    "Iniciará em segundo plano, somente na área de notificação.")
                : T(
                    "Will not start automatically with Windows.",
                    "Não iniciará automaticamente com o Windows.");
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

        // These two settings can restart the Bluetooth link, so they are deliberately last.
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

        // A preset change turns dynamic EQ off on the earbuds, so it is applied afterwards.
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

        // LDAC and game mode restart the N65 link, so only one of them is sent per connection,
        // guarded by a cooldown to prevent a reboot loop if the firmware rejects or reverts it.
        if (!allowRestartSettings)
        {
            return;
        }

        if (state.LdacEnabled.HasValue && state.LdacEnabled != profile.LdacEnabled)
        {
            _pendingRestartVerification = ("LDAC", profile.LdacEnabled);
            _lastAutoAppliedRestartAt = DateTimeOffset.UtcNow;
            await client.SetLdacAsync(profile.LdacEnabled);
        }
        else if (state.GameModeEnabled.HasValue && state.GameModeEnabled != profile.GameModeEnabled)
        {
            _pendingRestartVerification = ("Game mode", profile.GameModeEnabled);
            _lastAutoAppliedRestartAt = DateTimeOffset.UtcNow;
            await client.SetGameModeAsync(profile.GameModeEnabled);
        }
    }

    private void DeviceClient_StateChanged(object? sender, QcyDeviceState state)
    {
        if (App.DispatcherQueue.HasThreadAccess)
        {
            HandleDeviceState(state);
        }
        else
        {
            App.DispatcherQueue.TryEnqueue(() => HandleDeviceState(state));
        }
    }

    private void HandleDeviceState(QcyDeviceState state)
    {
        var wasConnected = IsDeviceConnected;
        ApplyDeviceState(state);
        if (wasConnected && !state.IsConnected && state.ProtocolVariant == QcyProtocolVariant.Jieli)
        {
            // LDAC and game mode restart the N65 link. Reconnect with retries without waiting for the battery timer.
            DiscoveryStatus = T(
                "The earbuds restarted the connection; reconnecting…",
                "Os fones reiniciaram a conexão; reconectando…");
            ScheduleReconnect();
        }
    }

    private void ScheduleReconnect()
    {
        CancelPendingReconnect(clearVerification: false);
        IsReconnecting = true;
        _reconnectCancellation = new CancellationTokenSource();
        _ = ReconnectAfterDelayAsync(_reconnectCancellation.Token);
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

    private async Task ReconnectAfterDelayAsync(CancellationToken cancellationToken)
    {
        try
        {
            for (var attempt = 0; attempt < ReconnectRetryDelays.Length; attempt++)
            {
                await Task.Delay(ReconnectRetryDelays[attempt], cancellationToken);
                if (cancellationToken.IsCancellationRequested || _deviceClient?.State.IsConnected == true)
                {
                    return;
                }

                DiscoveryStatus = attempt == 0
                    ? T(
                        "The earbuds restarted the connection; reconnecting…",
                        "Os fones reiniciaram a conexão; reconectando…")
                    : T(
                        $"Still waiting for the earbuds to finish restarting (attempt {attempt + 1}/{ReconnectRetryDelays.Length})…",
                        $"Aguardando os fones terminarem de reiniciar (tentativa {attempt + 1}/{ReconnectRetryDelays.Length})…");
                await DiscoverDevicesCoreAsync(isScheduledReconnect: true);
                if (_deviceClient?.State.IsConnected == true)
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
                EqBand1 = state.EqualizerGains[0];
                EqBand2 = state.EqualizerGains[1];
                EqBand3 = state.EqualizerGains[2];
                EqBand4 = state.EqualizerGains[3];
                EqBand5 = state.EqualizerGains[4];
                EqBand6 = state.EqualizerGains[5];
                EqBand7 = state.EqualizerGains[6];
                EqBand8 = state.EqualizerGains[7];
                EqBand9 = state.EqualizerGains[8];
                EqBand10 = state.EqualizerGains[9];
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

        // Responses can arrive after the initial refresh timeout. Re-evaluate the
        // capabilities on every state update so a late equalizer response is not
        // left disabled for the remainder of the connection.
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

            // Reloading the editor while the user drags a slider would replace the controls,
            // so only reload when the earbuds report a different curve.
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

        // The custom ten-band EQ is sent through the validated command/notification
        // channel, not through the optional legacy preset characteristic (000B).
        // The write path still requires a device response before reporting success.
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
        RunWhenConnected(
            client => client.SetKeyFunctionsAsync(BuildKeyFunctionMap(CreateProfile(), client.State.KeyFunctions)),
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

        // The official app sends every change right away; the debounce only merges slider drags.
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
        var client = _deviceClient;
        if (client is null || !client.State.IsConnected)
        {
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
            ApplyDeviceState(client.State);
            SaveStatus = T(
                $"Not confirmed by the earbuds: {FriendlyError(exception)}",
                $"Não confirmado pelos fones: {FriendlyError(exception)}");
        }
    }

    private async void BatteryRefreshTimer_Tick(
        Microsoft.UI.Dispatching.DispatcherQueueTimer sender,
        object args)
    {
        if (IsBusy || IsReconnecting)
        {
            return;
        }

        var client = _deviceClient;
        if (client?.State.IsConnected == true)
        {
            if (DateTimeOffset.UtcNow - _lastBatteryRefresh < TimeSpan.FromMinutes(1))
            {
                return;
            }

            try
            {
                await client.RefreshBatteryAsync();
                _lastBatteryRefresh = DateTimeOffset.UtcNow;
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                BatteryStatus = T(
                    "Automatic reading failed; trying again shortly",
                    "Leitura automática falhou; tentando novamente em breve");
            }

            return;
        }

        if (_manualDisconnect)
        {
            return;
        }

        await DiscoverDevicesCoreAsync(isScheduledReconnect: false);
    }

    private void RunWhenConnected(Func<QcyDeviceClient, Task> action, string successMessage)
    {
        if (CanSendToDevice)
        {
            _ = RunDeviceActionAsync(action, successMessage);
        }
    }

    private bool CanSendToDevice =>
        !_isLoading && !_isSynchronizingDevice && !_isUpdatingLanguage && _deviceClient?.State.IsConnected == true;

    private async Task RunDeviceActionAsync(
        Func<QcyDeviceClient, Task> action,
        string successMessage,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var client = _deviceClient;
        if (client is null || !client.State.IsConnected)
        {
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

    private async Task<BluetoothDeviceInfo?> ConnectFirstAvailableAsync(
        IEnumerable<BluetoothDeviceInfo> candidates)
    {
        foreach (var candidate in candidates.DistinctBy(device =>
                     (device.BluetoothAddress, device.ControlAddress, device.OtherAddress)))
        {
            try
            {
                ConnectionStatus = T("Connecting to the QCY control service", "Conectando ao serviço de controle QCY");
                _connection = await _bluetoothTransport.ConnectAsync(candidate);
                ConnectionStatus = T("Reading earbud settings and battery", "Lendo configurações e bateria dos fones");
                _deviceClient = await QcyDeviceClient.CreateAsync(_connection);
                _deviceClient.StateChanged += DeviceClient_StateChanged;
                _deviceClient.ProtocolTrace += DeviceClient_ProtocolTrace;
                return candidate;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                await DisconnectCoreAsync(updateStatus: false, cancelReconnect: false);
            }
        }

        return null;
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

        if (App.DispatcherQueue.HasThreadAccess)
        {
            Append();
        }
        else
        {
            App.DispatcherQueue.TryEnqueue(Append);
        }
    }

    private async Task DisconnectCoreAsync(bool updateStatus, bool cancelReconnect = false)
    {
        if (cancelReconnect)
        {
            CancelPendingReconnect();
        }

        _promptVolumeDebounce?.Cancel();
        _channelBalanceDebounce?.Cancel();
        _customEqualizerDebounce?.Cancel();
        _noiseControlCancellation?.Cancel();
        _pendingNoiseControl = null;
        if (_deviceClient is not null)
        {
            _deviceClient.StateChanged -= DeviceClient_StateChanged;
            _deviceClient.ProtocolTrace -= DeviceClient_ProtocolTrace;
            await _deviceClient.DisposeAsync();
        }
        else if (_connection is not null)
        {
            await _connection.DisposeAsync();
        }

        _deviceClient = null;
        _connection = null;
        IsDeviceConnected = false;
        WearDetectionSupported = false;
        EqualizerSupported = false;
        EqualizerPresetsSupported = false;
        EqualizerCapabilityStatus = T("Availability checked on connection", "Disponibilidade verificada ao conectar");
        KeyFunctionsSupported = false;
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
            EqBand1 = profile.EqBands.ElementAtOrDefault(0);
            EqBand2 = profile.EqBands.ElementAtOrDefault(1);
            EqBand3 = profile.EqBands.ElementAtOrDefault(2);
            EqBand4 = profile.EqBands.ElementAtOrDefault(3);
            EqBand5 = profile.EqBands.ElementAtOrDefault(4);
            EqBand6 = profile.EqBands.ElementAtOrDefault(5);
            EqBand7 = profile.EqBands.ElementAtOrDefault(6);
            EqBand8 = profile.EqBands.ElementAtOrDefault(7);
            EqBand9 = profile.EqBands.ElementAtOrDefault(8);
            EqBand10 = profile.EqBands.ElementAtOrDefault(9);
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
            RunAtStartupEnabled = _windowsStartupService.IsEnabled;
            StartupStatus = RunAtStartupEnabled
                ? T(
                    "Will start in the background, in the notification area only.",
                    "Iniciará em segundo plano, somente na área de notificação.")
                : T(
                    "Opens in the background, in the notification area only.",
                    "Abre em segundo plano, somente na área de notificação.");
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
            OnPropertyChanged(nameof(TrayToolTipText));
            OnPropertyChanged(nameof(SelectedEarbudGestures));

            ApplyIdleLocalizedTexts();
            if (_deviceClient is { State.IsConnected: true })
            {
                UpdateCapabilities(_deviceClient.State);
            }

            StartupStatus = RunAtStartupEnabled
                ? T(
                    "Will start in the background, in the notification area only.",
                    "Iniciará em segundo plano, somente na área de notificação.")
                : T(
                    "Opens in the background, in the notification area only.",
                    "Abre em segundo plano, somente na área de notificação.");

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
            DiscoveryStatus = _manualDisconnect
                ? T("Control connection closed", "Conexão de controle encerrada")
                : T(
                    "Ready to find the QCY control channel",
                    "Pronto para encontrar o canal de controle QCY");
            EqualizerCapabilityStatus = T(
                "Availability checked on connection",
                "Disponibilidade verificada ao conectar");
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

    private string[] BuildLanguageOptions() =>
        CanonicalLanguageCodes.Select(Text.LanguageOptionLabel).ToArray();

    private string[] BuildNoiseModes() =>
        CanonicalNoiseModes.Select(Text.NoiseModeLabel).ToArray();

    private string[] BuildNoiseCancellationModes() =>
        CanonicalNoiseCancellationModes.Select(Text.NoiseCancellationModeLabel).ToArray();

    private string[] BuildTouchActions() =>
        CanonicalTouchActions.Select(Text.TouchActionLabel).ToArray();

    private string[] BuildDisconnectTimeouts() =>
        CanonicalDisconnectTimeouts.Select(Text.DisconnectTimeoutLabel).ToArray();

    private string[] BuildEqualizerPresets() =>
        [.. _equalizerPresetIds.Keys.Select(Text.EqualizerPresetLabel), Text.EqualizerPresetLabel("Custom")];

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
            return;
        }

        LeftBatteryDisplay = IsDeviceConnected || LeftBattery > 0 ? $"{LeftBattery:F0}%" : "—";
        RightBatteryDisplay = IsDeviceConnected || RightBattery > 0 ? $"{RightBattery:F0}%" : "—";
        CaseBatteryDisplay = IsDeviceConnected || CaseBattery > 0 ? $"{CaseBattery:F0}%" : "—";
        OnPropertyChanged(nameof(TrayToolTipText));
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
            "Windows blocked Bluetooth access for the app.",
            "O Windows bloqueou o acesso ao Bluetooth para o aplicativo."),
        OperationCanceledException => T(
            "Bluetooth operation canceled.",
            "Operação Bluetooth cancelada."),
        _ => exception.Message,
    };
}
