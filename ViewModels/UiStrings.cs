using CommunityToolkit.Mvvm.ComponentModel;

namespace OpenQCY_Desktop.ViewModels;

public sealed class UiStrings : ObservableObject
{
    private bool _pt;

    public bool IsPortuguese => _pt;

    public void SetPortuguese(bool isPortuguese)
    {
        if (_pt == isPortuguese)
        {
            return;
        }

        _pt = isPortuguese;
        OnPropertyChanged(string.Empty);
    }

    private string S(string en, string pt) => _pt ? pt : en;

    // Navigation & sidebar
    public string LocalBleControl => S("Local BLE control", "Controle BLE local");
    public string NavOverview => S("Overview", "Visão geral");
    public string NavSound => S("Sound", "Som");
    public string NavControls => S("Controls", "Controles");
    public string NavConnection => S("Connection", "Conexão");
    public string NavGeneral => S("General", "Geral");
    public string SidebarFooter => S("Local control · no account or firmware", "Controle local · sem conta nem firmware");

    // Overview
    public string OverviewTitle => S("Good to see you.", "Bom te ver por aqui.");
    public string OverviewSubtitle => S("Your QCY MeloBuds, now controlled from your PC.", "Seus QCY MeloBuds, agora controlados pelo PC.");
    public string RefreshStatusTooltip => S("Connect / refresh status", "Conectar / atualizar status");
    public string RealBluetoothTitle => S("Real Bluetooth control", "Controle Bluetooth real");
    public string BatteryLeft => S("Left", "Esquerdo");
    public string BatteryRight => S("Right", "Direito");
    public string BatteryCase => S("Case", "Estojo");
    public string NoiseControlTitle => S("Noise control", "Controle de ruído");
    public string SyncedWithEarbuds => S("synced with the earbuds", "sincronizado com os fones");
    public string CancellationModeTitle => S("Cancellation mode", "Modo de cancelamento");
    public string CancellationModeCaption => S("Choose the best profile for your surroundings.", "Escolha o melhor perfil para o ambiente.");
    public string NoiseControlFooter => S("Select a mode to switch. Your choice is saved across restarts.", "Selecione um modo para alternar. Sua escolha fica salva.");

    public string DynamicEqTitle => S("Dynamic EQ", "EQ dinâmico");
    public string DynamicEqOverviewCaption => S("Adjusts the curve to the volume. Works with presets, not with the custom curve.", "Ajusta a curva ao volume. Funciona com presets, não com a curva personalizada.");
    public string DynamicEqSoundCaption => S("Only available with a preset. Choosing another preset turns it off.", "Disponível apenas com um preset. Trocar de preset desativa esta opção.");
    public string WearDetectionTitle => S("Wear detection", "Detecção de uso");
    public string WearDetectionCaption => S("Turn it off to prevent automatic pauses when removing or reinserting an earbud.", "Desative para evitar pausas automáticas ao tirar ou colocar o fone.");
    public string LdacTitle => S("LDAC", "LDAC");
    public string LdacOverviewCaption => S("High-quality codec. Changing it restarts the earbuds' connection.", "Codec de alta qualidade. Alterar reinicia a conexão dos fones.");
    public string LdacSoundCaption => S("Prefer high quality when the profile is available. Changing it restarts the earbuds' connection.", "Prioriza alta qualidade quando disponível. Alterar reinicia a conexão dos fones.");
    public string MultipointTitle => S("Multipoint", "Multiponto");
    public string MultipointOverviewCaption => S("Keep your phone and PC ready to switch playback.", "Mantém celular e PC prontos para alternar o áudio.");
    public string MultipointConnectionCaption => S("Connect to two devices at the same time.", "Conecta a dois dispositivos ao mesmo tempo.");
    public string GameModeTitle => S("Game mode", "Modo de jogo");
    public string PersistentProfileTitle => S("Persistent profile", "Perfil persistente");
    public string PersistentProfileCaption => S("OpenQCY will reapply these preferences when the earbuds connect to your PC.", "O OpenQCY reaplica estas preferências quando os fones conectam ao PC.");
    public string ApplyProfileButton => S("Apply profile", "Aplicar perfil");

    // Sound
    public string SoundTitle => S("Sound", "Som");
    public string SoundSubtitle => S("Tune the sound signature and listening modes.", "Ajuste a assinatura sonora e os modos de áudio.");
    public string EqualizerTitle => S("Equalizer", "Equalizador");
    public string ResetButton => S("Reset", "Redefinir");
    public string ApplyButton => S("Apply", "Aplicar");
    public string SavedCurvesHeader => S("Saved curves", "Curvas salvas");
    public string SavedCurvesPlaceholder => S("Load a saved curve", "Carregar uma curva salva");
    public string CurveNameHeader => S("Curve name", "Nome da curva");
    public string CurveNamePlaceholder => S("My curve", "Minha curva");
    public string SaveCurveButton => S("Save curve", "Salvar curva");
    public string DeleteButton => S("Delete", "Excluir");
    public string BandCountHeader => S("Number of bands", "Número de bandas");
    public string CustomEqHint => S("Every change is sent to the earbuds. Saved curves stay on this PC.", "Cada alteração é enviada aos fones. As curvas salvas ficam neste PC.");
    public string EditSelectedPresetButton => S("Edit selected preset", "Editar preset selecionado");
    public string EditSelectedPresetTooltip => S("Copy the selected preset into the custom curve", "Copia o preset selecionado para a curva personalizada");
    public string FrequencyHeader => S("Frequency (Hz)", "Frequência (Hz)");
    public string GainHeader => S("Gain", "Ganho");
    public string FilterHeader => S("Filter", "Filtro");
    public string WindReductionTitle => S("Wind reduction", "Redução de vento");
    public string WindReductionCaption => S("Softens wind noise while active noise cancellation is enabled.", "Suaviza o ruído de vento com o cancelamento de ruído ativo.");
    public string ChannelBalanceTitle => S("Channel balance", "Balanço de canais");
    public string ChannelBalanceCaption => S("Shift the volume between the left and right earbud.", "Ajuste o equilíbrio de volume entre os lados esquerdo e direito.");
    public string PromptVolumeTitle => S("Prompt volume", "Volume dos avisos");
    public string PromptVolumeCaption => S("Tones and voice prompts from the earbuds.", "Tons e avisos sonoros dos fones.");

    // Controls
    public string ControlsTitle => S("Controls", "Controles");
    public string ControlsSubtitle => S("Customize each gesture without relying on the mobile app.", "Personalize cada gesto sem depender do aplicativo de celular.");
    public string TouchControlsTitle => S("Touch controls", "Controles por toque");
    public string N65TouchCaption => S("Choose an earbud, then a gesture. Each change is sent to the earbuds and confirmed.", "Escolha um fone e depois um gesto. Cada alteração é enviada e confirmada.");
    public string N70TouchCaption => S("Available when the earbuds' gesture channel is connected.", "Disponível quando o canal de gestos dos fones estiver conectado.");
    public string RestoreFactoryGesturesButton => S("Restore factory gestures", "Restaurar gestos de fábrica");
    public string LeftEarbudLabel => S("Left earbud", "Fone esquerdo");
    public string RightEarbudLabel => S("Right earbud", "Fone direito");
    public string DoubleTapLeftLabel => S("Double tap · left", "Toque duplo · esquerdo");
    public string DoubleTapRightLabel => S("Double tap · right", "Toque duplo · direito");
    public string PressHoldLeftLabel => S("Press and hold · left", "Pressionar e segurar · esquerdo");
    public string PressHoldRightLabel => S("Press and hold · right", "Pressionar e segurar · direito");
    public string SleepModeTitle => S("Sleep mode", "Modo sono");
    public string SleepModeCaption => S("Blocks accidental gestures while enabled.", "Bloqueia toques acidentais enquanto ativado.");
    public string BackButtonName => S("Back", "Voltar");

    // Connection
    public string ConnectionTitle => S("Connection", "Conexão");
    public string ConnectionSubtitle => S("Manage how the earbuds behave between your PC and phone.", "Gerencie como os fones se comportam entre o PC e o celular.");
    public string ReapplyAutomaticallyTitle => S("Reapply automatically", "Reaplicar automaticamente");
    public string ReapplyAutomaticallyCaption => OperatingSystem.IsLinux()
        ? S("Restores your profile whenever the earbuds connect on Linux.", "Restaura seu perfil sempre que os fones reconectarem no Linux.")
        : S("Restores your profile whenever the earbuds appear in Windows.", "Restaura seu perfil sempre que os fones reconectarem ao Windows.");
    public string AutoPowerOffTitle => S("Automatic power off", "Desligamento automático");
    public string AutoPowerOffCaption => S("Timeout configured in the earbuds' power manager.", "Tempo configurado no gerenciador de energia dos fones.");
    public string ControlChannelTitle => S("Control channel", "Canal de controle");
    public string ControlChannelCaption => S("BLE scanning, QCY service A001 (N70) or A002 (N65), and notifications.", "Busca BLE, serviço QCY A001 (N70) ou A002 (N65) e notificações.");
    public string ConnectRefreshButton => S("Connect / refresh", "Conectar / atualizar");
    public string DisconnectButton => S("Disconnect", "Desconectar");
    public string ProtocolDiagnosticsHeader => S("Protocol diagnostics (redacted TX/RX trace)", "Diagnóstico de protocolo (log TX/RX sem endereços)");
    public string ProtocolDiagnosticsCaption => OperatingSystem.IsLinux()
        ? S(
            "Shows recent local BLE command/response hex frames (no Bluetooth addresses). Also saved to ~/.config/openqcy-desktop/app.log.",
            "Mostra os últimos pacotes BLE de comando/resposta (sem endereços Bluetooth). Também salvo em ~/.config/openqcy-desktop/app.log.")
        : S(
            "Shows recent local BLE command/response hex frames (no Bluetooth addresses).",
            "Mostra os últimos pacotes BLE de comando/resposta (sem endereços Bluetooth).");
    public string CopyLogButton => S("Copy log", "Copiar log");
    public string ClearButton => S("Clear", "Limpar");
    public string BluezSupervisionTimeoutTitle => S("BlueZ LE supervision timeout", "Timeout de supervisão BLE do BlueZ");
    public string CopyCommandButton => S("Copy command", "Copiar comando");
    public string FixBluezTimeoutButton => S("Fix BlueZ timeout", "Corrigir BlueZ");
    public string FindMyEarbudsTitle => S("Find my earbuds", "Encontrar meus fones");
    public string FindMyEarbudsCaption => S("Plays a sound in each earbud once the protocol is validated. Do not use while wearing them.", "Emite um som em cada fone quando validado. Não use com os fones no ouvido.");

    // General
    public string GeneralTitle => S("General", "Geral");
    public string GeneralSubtitle => S("Persistence, language, startup, and project information.", "Preferências, idioma, inicialização e informações do projeto.");
    public string LanguageTitle => S("Language", "Idioma");
    public string LanguageCaption => S("Switch the interface between Portuguese and English right away.", "Altere o idioma da interface entre Português e Inglês na hora.");
    public string LocalProfileTitle => S("Local profile", "Perfil local");
    public string LocalProfileCaption => S("Preferences are stored only on this computer.", "As preferências são armazenadas apenas neste computador.");
    public string SaveNowButton => S("Save now", "Salvar agora");
    public string ReapplyOnConnectionTitle => S("Reapply on connection", "Reaplicar ao conectar");
    public string ReapplyOnConnectionCaption => S("Keeps your setup consistent even after using the mobile app.", "Mantém suas configurações mesmo após usar o app de celular.");
    public string RunAtStartupTitle => OperatingSystem.IsLinux()
        ? S("Run at system startup", "Iniciar com o sistema")
        : S("Run at Windows startup", "Iniciar com o Windows");
    public string AboutFooter => S("Open source · no account · no firmware updates · not affiliated with QCY", "Código aberto · sem conta · sem atualização de firmware · sem afiliação à QCY");

    // Tray flyout & menu
    public string TrayOpenSettingsTooltip => S("Open settings", "Abrir configurações");
    public string TrayQuickPanelLabel => S("Quick panel", "Painel rápido");
    public string TrayClosePanelTooltip => S("Close panel", "Fechar painel");
    public string TrayExitTooltip => S("Exit OpenQCY", "Sair do OpenQCY");
    public string TrayValidatedFooter => S("VALIDATED QCY CONTROL", "CONTROLE QCY VALIDADO");

    // Option translations (canonical EN key <-> localized display)
    public string LanguageOptionLabel(string code) => code switch
    {
        Services.AppLanguage.Portuguese => "Português (Brasil)",
        Services.AppLanguage.English => "English",
        _ => OperatingSystem.IsLinux()
            ? S("Automatic (System)", "Automático (Sistema)")
            : S("Automatic (Windows)", "Automático (Windows)"),
    };

    public string NoiseModeLabel(string canonical) => canonical switch
    {
        "Noise cancellation" => S("Noise cancellation", "Cancelamento de ruído"),
        "Transparency" => S("Transparency", "Transparência"),
        "Normal" => S("Normal", "Normal"),
        _ => canonical,
    };

    public string NoiseCancellationModeLabel(string canonical) => canonical switch
    {
        "Adaptive" => S("Adaptive", "Adaptativo"),
        "Indoor" => S("Indoor", "Ambiente interno"),
        "Commuting" => S("Commuting", "Deslocamento"),
        "Noisy environment" => S("Noisy environment", "Ambiente ruidoso"),
        "Anti-wind" => S("Anti-wind", "Anti-vento"),
        _ => canonical,
    };

    public string EqualizerPresetLabel(string canonical) => canonical switch
    {
        "Default" => S("Default", "Padrão"),
        "Superior quality" => S("Superior quality", "Qualidade superior"),
        "Spatial audio" => S("Spatial audio", "Áudio espacial"),
        "Soft stage" => S("Soft stage", "Palco suave"),
        "Pop" => "Pop",
        "Bass boost" => S("Bass boost", "Graves fortes"),
        "Rock" => "Rock",
        "Soft" => S("Soft", "Suave"),
        "Classical" => S("Classical", "Clássico"),
        "Pure vocals" => S("Pure vocals", "Vocais puros"),
        "Original sound" => S("Original sound", "Som original"),
        "Soft immersion" => S("Soft immersion", "Imersão suave"),
        "Game" => S("Game", "Jogo"),
        "Custom" => S("Custom", "Personalizado"),
        _ => canonical,
    };

    public string TouchActionLabel(string canonical) => canonical switch
    {
        "No action" => S("No action", "Sem ação"),
        "Play / pause" => S("Play / pause", "Reproduzir / pausar"),
        "Previous track" => S("Previous track", "Faixa anterior"),
        "Next track" => S("Next track", "Próxima faixa"),
        "Voice assistant" => S("Voice assistant", "Assistente de voz"),
        "Volume up" => S("Volume up", "Aumentar volume"),
        "Volume down" => S("Volume down", "Diminuir volume"),
        "Game mode" => S("Game mode", "Modo de jogo"),
        "Noise control" => S("Noise control", "Controle de ruído"),
        _ => canonical,
    };

    public string GestureTitleLabel(string canonical) => canonical switch
    {
        "Single tap" => S("Single tap", "Toque único"),
        "Double tap" => S("Double tap", "Toque duplo"),
        "Triple tap" => S("Triple tap", "Toque triplo"),
        "Press and hold" => S("Press and hold", "Pressionar e segurar"),
        _ => canonical,
    };

    public string DisconnectTimeoutLabel(string canonical) => canonical switch
    {
        "Never" => S("Never", "Nunca"),
        "5 minutes" => S("5 minutes", "5 minutos"),
        "15 minutes" => S("15 minutes", "15 minutos"),
        "30 minutes" => S("30 minutes", "30 minutos"),
        "1 hour" => S("1 hour", "1 hora"),
        _ => canonical,
    };

    public string FilterTypeLabel(string canonical) => canonical switch
    {
        "High-pass" => S("High-pass", "Passa-alta"),
        "Low-pass" => S("Low-pass", "Passa-baixa"),
        "Peak" => S("Peak", "Pico"),
        "High shelf" => S("High shelf", "Prateleira alta"),
        "Low shelf" => S("Low shelf", "Prateleira baixa"),
        "Factory shelf" => S("Factory shelf", "Prateleira de fábrica"),
        _ => canonical,
    };

    public string BandTitle(int number) => S($"Band {number}", $"Banda {number}");
    public string UnknownLabel => S("Unknown", "Desconhecido");
    public string EarbudSideWord(bool isLeft) => isLeft ? S("left earbud", "fone esquerdo") : S("right earbud", "fone direito");
    public string FormatGestureDisplayName(string canonicalTitle, bool isLeft) =>
        $"{GestureTitleLabel(canonicalTitle)} · {EarbudSideWord(isLeft)}";
}
