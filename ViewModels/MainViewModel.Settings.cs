using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Corvus.Audio;
using Corvus.Models;
using Corvus.Network;
using Corvus.Services;

namespace Corvus.ViewModels;

public partial class MainViewModel
{
    [ObservableProperty]
    private string _customStatusText = "Disponível nas Sombras";

    [ObservableProperty]
    private Bitmap? _userAvatarBitmap;

    private string? _userAvatarBase64;

    public bool HasUserAvatar => UserAvatarBitmap is not null;

    partial void OnUserAvatarBitmapChanged(Bitmap? value)
    {
        OnPropertyChanged(nameof(HasUserAvatar));
    }

    public async Task SetUserAvatarAsync(byte[] imageBytes)
    {
        try
        {
            using var ms = new System.IO.MemoryStream(imageBytes);
            var bmp = new Bitmap(ms);
            var old = UserAvatarBitmap;
            UserAvatarBitmap = bmp;
            DisposeBitmapDeferred(old);
            _userAvatarBase64 = Convert.ToBase64String(imageBytes);

            var settings = CorvusSettingsService.Load();
            settings.AvatarBase64 = _userAvatarBase64;
            settings.CustomStatus = CustomStatusText;
            CorvusSettingsService.Save(settings);

            if (_networkClient.IsConnected)
            {
                await _networkClient.UpdateProfileAsync(CustomStatusText, _userAvatarBase64);
            }
        }
        catch
        {
        }
    }

    [ObservableProperty]
    private bool _isAudioSettingsModalOpen;

    [ObservableProperty]
    private string _username = "Mestre";

    [ObservableProperty]
    private bool _isUserProfileCardOpen;

    [ObservableProperty]
    private string _userPresenceText = "Online";

    [ObservableProperty]
    private string _userPresenceBrush = "#4ade80";

    [ObservableProperty]
    private string _selectedThemeMode = "Padrao";

    [ObservableProperty]
    private bool _isAuthScreenVisible;

    [ObservableProperty]
    private bool _isRegisterMode = true;

    [ObservableProperty]
    private string _userEmail = "";

    [ObservableProperty]
    private string _authEmailInput = "";

    [ObservableProperty]
    private string _authUsernameInput = "";

    [ObservableProperty]
    private string _authPasswordInput = "";

    [ObservableProperty]
    private string _authStatusMessage = "";

    [ObservableProperty]
    private string _authStatusBrush = "#e65b6c";

    [ObservableProperty]
    private bool _isAuthBusy;

    private ObservableCollection<AudioDeviceOption> _inputDevices = new();
    private ObservableCollection<AudioDeviceOption> _outputDevices = new();
    private AudioDeviceOption? _selectedInputDevice;
    private AudioDeviceOption? _selectedOutputDevice;
    private bool _showDetectButton = true;
    private bool _showDeviceSelectors;
    private double _audioGain = 1.0;
    private string _audioDevicesText = "Clique para listar os dispositivos de áudio.";
    private string _audioMonitorStatus = "Monitoramento desligado.";
    private string _audioMonitorButtonText = "Ativar";

    public ObservableCollection<AudioDeviceOption> InputDevices
    {
        get => _inputDevices;
        set => SetProperty(ref _inputDevices, value);
    }

    public ObservableCollection<AudioDeviceOption> OutputDevices
    {
        get => _outputDevices;
        set => SetProperty(ref _outputDevices, value);
    }

    public bool ShowDetectButton
    {
        get => _showDetectButton;
        set => SetProperty(ref _showDetectButton, value);
    }

    public bool ShowDeviceSelectors
    {
        get => _showDeviceSelectors;
        set => SetProperty(ref _showDeviceSelectors, value);
    }

    public AudioDeviceOption? SelectedInputDevice
    {
        get => _selectedInputDevice;
        set
        {
            if (SetProperty(ref _selectedInputDevice, value))
            {
                RestartMonitorForDeviceChange();
                if (_networkClient.IsConnected && IsInVoiceCall && value is not null)
                {
                    _voiceChatService.StartCapture(value.Index);
                }
            }
        }
    }

    public AudioDeviceOption? SelectedOutputDevice
    {
        get => _selectedOutputDevice;
        set
        {
            if (SetProperty(ref _selectedOutputDevice, value))
            {
                _voiceChatService.SetOutputDevice(value?.Index);
                _streamAudioService.SetOutputDevice(value?.Index);
                RestartMonitorForDeviceChange();
            }
        }
    }

    public double AudioGain
    {
        get => _audioGain;
        set
        {
            var clampedValue = Math.Clamp(value, 1.0, 4.0);

            if (SetProperty(ref _audioGain, clampedValue))
            {
                _audioMonitorService.Gain = (float)clampedValue;
                _voiceChatService.Gain = (float)clampedValue;
                NotifyAudioGainPresetProps();
            }
        }
    }

    public bool IsGain1x => Math.Abs(_audioGain - 1.0) < 0.05;
    public bool IsGain2x => Math.Abs(_audioGain - 2.0) < 0.05;
    public bool IsGain3x => Math.Abs(_audioGain - 3.0) < 0.05;
    public bool IsGain4x => Math.Abs(_audioGain - 4.0) < 0.05;

    public string Gain1xBackground => IsGain1x ? "#9f1d35" : "#09090b";
    public string Gain2xBackground => IsGain2x ? "#9f1d35" : "#09090b";
    public string Gain3xBackground => IsGain3x ? "#9f1d35" : "#09090b";
    public string Gain4xBackground => IsGain4x ? "#9f1d35" : "#09090b";

    public string Gain1xBorderBrush => IsGain1x ? "#ff4d6d" : "#ffffff";
    public string Gain2xBorderBrush => IsGain2x ? "#ff4d6d" : "#ffffff";
    public string Gain3xBorderBrush => IsGain3x ? "#ff4d6d" : "#ffffff";
    public string Gain4xBorderBrush => IsGain4x ? "#ff4d6d" : "#ffffff";

    public string AudioGainLabelText => $"{_audioGain:0.0}x";

    private void NotifyAudioGainPresetProps()
    {
        OnPropertyChanged(nameof(IsGain1x));
        OnPropertyChanged(nameof(IsGain2x));
        OnPropertyChanged(nameof(IsGain3x));
        OnPropertyChanged(nameof(IsGain4x));
        OnPropertyChanged(nameof(Gain1xBackground));
        OnPropertyChanged(nameof(Gain2xBackground));
        OnPropertyChanged(nameof(Gain3xBackground));
        OnPropertyChanged(nameof(Gain4xBackground));
        OnPropertyChanged(nameof(Gain1xBorderBrush));
        OnPropertyChanged(nameof(Gain2xBorderBrush));
        OnPropertyChanged(nameof(Gain3xBorderBrush));
        OnPropertyChanged(nameof(Gain4xBorderBrush));
        OnPropertyChanged(nameof(AudioGainLabelText));
    }

    [RelayCommand]
    private void SelectAudioGainPreset(string? multiplierStr)
    {
        if (string.IsNullOrWhiteSpace(multiplierStr))
            return;

        if (!double.TryParse(multiplierStr, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var target))
            return;

        AudioGain = target;
        var current = CorvusSettingsService.Load();
        current.AudioGain = AudioGain;
        CorvusSettingsService.Save(current);
    }

    public string AudioDevicesText
    {
        get => _audioDevicesText;
        set => SetProperty(ref _audioDevicesText, value);
    }

    public string AudioMonitorStatusText
    {
        get => _audioMonitorStatus;
        set => SetProperty(ref _audioMonitorStatus, value);
    }

    public string AudioMonitorButtonText
    {
        get => _audioMonitorButtonText;
        set => SetProperty(ref _audioMonitorButtonText, value);
    }

    [RelayCommand]
    private async Task SaveProfileSettings()
    {
        CorvusSettingsService.Save(new CorvusUserSettings
        {
            Username = Username.Trim(),
            Email = UserEmail.Trim(),
            IsAuthenticated = !string.IsNullOrWhiteSpace(UserEmail),
            CustomStatus = CustomStatusText.Trim(),
            AvatarBase64 = _userAvatarBase64,
            ServerAddress = ServerAddress.Trim(),
            IsNoiseSuppressionEnabled = IsNoiseSuppressionEnabled,
            AudioGain = AudioGain,
            ShowChatAttachmentButton = ShowChatAttachmentButton,
            ShowVoiceNoteButton = ShowVoiceNoteButton,
            ShowChatSendButton = ShowChatSendButton,
            ShowChatEmojiButton = ShowChatEmojiButton,
            IsChatComposerCompact = IsChatComposerCompact,
            ThemeMode = SelectedThemeMode,
            HasJoinedServer = HasJoinedPrimaryServer,
            JoinedServerName = CurrentServerName
        });

        try
        {
            if (_networkClient.IsConnected)
            {
                await _networkClient.DisconnectAsync();
            }
            await ConnectToServerInternalAsync();
        }
        catch (Exception ex)
        {
            IsConnectedToServer = false;
            ServerConnectionStatus = $"Falha ao conectar: {ex.Message}";
        }
    }

    [RelayCommand]
    private void ListAudioDevices()
    {
        try
        {
            var options = AudioDeviceService.ListDeviceOptions();

            InputDevices = new ObservableCollection<AudioDeviceOption>(
                DeduplicateDevices(
                    options.Where(device => device.MaxInputChannels > 0),
                    device => device.IsDefaultInput));

            OutputDevices = new ObservableCollection<AudioDeviceOption>(
                DeduplicateDevices(
                    options.Where(device => device.MaxOutputChannels > 0),
                    device => device.IsDefaultOutput));

            SelectedInputDevice =
                InputDevices.FirstOrDefault(device => device.IsDefaultInput);

            SelectedOutputDevice =
                OutputDevices.FirstOrDefault(device => device.IsDefaultOutput);

            ShowDeviceSelectors =
                InputDevices.Count > 0 && OutputDevices.Count > 0;
            ShowDetectButton = !ShowDeviceSelectors;

            AudioDevicesText = ShowDeviceSelectors
                ? $"Entradas: {InputDevices.Count}; saídas: {OutputDevices.Count}."
                : "Nenhum dispositivo de entrada e saída foi encontrado.";
        }
        catch (Exception ex)
        {
            ShowDeviceSelectors = false;
            ShowDetectButton = true;
            AudioDevicesText = $"Falha ao listar dispositivos: {ex.Message}";
        }
    }

    private static IEnumerable<AudioDeviceOption> DeduplicateDevices(
        IEnumerable<AudioDeviceOption> devices,
        Func<AudioDeviceOption, bool> isDefault)
    {
        return devices
            .GroupBy(device => device.Name, StringComparer.OrdinalIgnoreCase)
            .Select(group =>
            {
                var preferred = group
                    .OrderByDescending(device => device.DefaultSampleRate == 48000)
                    .ThenByDescending(isDefault)
                    .First();

                return preferred with
                {
                    IsDefaultInput = group.Any(device => device.IsDefaultInput),
                    IsDefaultOutput = group.Any(device => device.IsDefaultOutput)
                };
            });
    }

    [RelayCommand]
    private void ToggleAudioMonitor()
    {
        try
        {
            if (_audioMonitorService.IsRunning)
            {
                _audioMonitorService.Stop();
                AudioMonitorButtonText = "Ativar";
                MicTestButtonText = "Testar";
                AudioMonitorStatusText = "Monitoramento parado.";
            }
            else
            {
                _audioMonitorService.NoiseSuppressionEnabled = IsNoiseSuppressionEnabled;
                _audioMonitorService.Start(
                    SelectedInputDevice?.Index,
                    SelectedOutputDevice?.Index);
                AudioMonitorButtonText = "Desativar";
                MicTestButtonText = "Parar";
                AudioMonitorStatusText = "Retorno ativo. Fale para testar.";
            }
        }
        catch (Exception ex)
        {
            AudioMonitorButtonText = "Ativar";
            MicTestButtonText = "Testar";
            AudioMonitorStatusText = $"Falha no áudio: {ex.Message}";
        }
    }

    private void RestartMonitorForDeviceChange()
    {
        if (!_audioMonitorService.IsRunning)
        {
            return;
        }

        if (SelectedInputDevice is null || SelectedOutputDevice is null)
        {
            _audioMonitorService.Stop();
            AudioMonitorButtonText = "Ativar";
            AudioMonitorStatusText = "Selecione uma entrada e uma saída de áudio.";
            return;
        }

        try
        {
            _audioMonitorService.Stop();
            _audioMonitorService.Start(
                SelectedInputDevice.Index,
                SelectedOutputDevice.Index);
            AudioMonitorButtonText = "Desativar";
            AudioMonitorStatusText = "Retorno ativo. Fale para testar.";
        }
        catch (Exception ex)
        {
            AudioMonitorButtonText = "Ativar";
            AudioMonitorStatusText = $"Falha ao trocar o dispositivo: {ex.Message}";
        }
    }

    [RelayCommand]
    private void ToggleAudioSettings()
    {
        IsAudioSettingsModalOpen = !IsAudioSettingsModalOpen;

        if (IsAudioSettingsModalOpen && !ShowDeviceSelectors)
        {
            ListAudioDevices();
        }
    }

    [RelayCommand]
    private void CloseAudioSettingsModal() => IsAudioSettingsModalOpen = false;

    private static string ComputeUniqueUserTag(string username, string email)
    {
        var seed = $"{username.Trim().ToLowerInvariant()}|{email.Trim().ToLowerInvariant()}";
        uint hash = 2166136261u;
        foreach (var ch in seed)
        {
            hash ^= ch;
            hash *= 16777619u;
        }
        var num = (int)(hash % 9000u) + 1000;
        if (num == 143)
        {
            num = 5821;
        }
        return num.ToString("D4");
    }

    public string UserHandleText
    {
        get
        {
            var clean = string.IsNullOrWhiteSpace(Username)
                ? "corvus"
                : Username.Trim().ToLowerInvariant().Replace(" ", "");
            return $"{clean}#{ComputeUniqueUserTag(clean, UserEmail)}";
        }
    }

    partial void OnUsernameChanged(string value) => OnPropertyChanged(nameof(UserHandleText));

    [RelayCommand]
    private void ToggleUserProfileCard() => IsUserProfileCardOpen = !IsUserProfileCardOpen;

    [RelayCommand]
    private void CloseUserProfileCard() => IsUserProfileCardOpen = false;

    [RelayCommand]
    private void OpenEditProfileFromCard()
    {
        IsUserProfileCardOpen = false;
        IsAudioSettingsModalOpen = true;
        if (!ShowDeviceSelectors)
        {
            ListAudioDevices();
        }
    }

    [RelayCommand]
    private void CycleUserPresence()
    {
        (UserPresenceText, UserPresenceBrush) = UserPresenceText switch
        {
            "Online" => ("Ausente", "#facc15"),
            "Ausente" => ("Não Perturbe", "#ef4444"),
            "Não Perturbe" => ("Invisível", "#a1a1aa"),
            _ => ("Online", "#4ade80")
        };
    }

    public string DefaultThemeBorderBrush => SelectedThemeMode == "Padrao" ? "#e65b6c" : "#38253a";
    public string GrayThemeBorderBrush => SelectedThemeMode == "Cinza" ? "#e65b6c" : "#38253a";
    public string DarkThemeBorderBrush => SelectedThemeMode == "Escuro" ? "#e65b6c" : "#38253a";
    public string LightThemeBorderBrush => SelectedThemeMode == "Claro" ? "#e65b6c" : "#38253a";

    private (string InactiveBg, string InactiveFg, string MutedBg) GetThemeButtonPalette() =>
        SelectedThemeMode switch
        {
            "Cinza" => ("#2b2d31", "#b5bac1", "#3b181d"),
            "Escuro" => ("#141417", "#a1a1aa", "#2b090c"),
            "Claro" => ("#f4eff6", "#4b3b54", "#fce4e8"),
            _ => ("#271927", "#d4c5d8", "#3b121c")
        };

    private void RefreshMediaButtonsForTheme()
    {
        var (inactiveBg, inactiveFg, mutedBg) = GetThemeButtonPalette();

        if (!IsCameraEnabled)
        {
            CameraButtonBackground = inactiveBg;
            CameraButtonForeground = inactiveFg;
        }

        if (!IsScreenSharing)
        {
            ScreenShareBackground = inactiveBg;
            ScreenShareForeground = inactiveFg;
        }

        MicBackground = IsMuted ? mutedBg : inactiveBg;
        MicForeground = IsMuted ? "#ef4444" : inactiveFg;

        DeafenBackground = IsDeafened ? mutedBg : inactiveBg;
        DeafenForeground = IsDeafened ? "#ef4444" : inactiveFg;
    }

    partial void OnSelectedThemeModeChanged(string value)
    {
        OnPropertyChanged(nameof(DefaultThemeBorderBrush));
        OnPropertyChanged(nameof(GrayThemeBorderBrush));
        OnPropertyChanged(nameof(DarkThemeBorderBrush));
        OnPropertyChanged(nameof(LightThemeBorderBrush));
        RefreshMediaButtonsForTheme();
        RefreshTextChannelBrushes();
    }

    private void ApplyAndSaveTheme(string mode)
    {
        SelectedThemeMode = mode;
        RefreshMediaButtonsForTheme();
        var settings = CorvusSettingsService.Load();
        settings.ThemeMode = mode;
        CorvusSettingsService.Save(settings);
    }

    [RelayCommand]
    private void SelectDefaultTheme() => ApplyAndSaveTheme("Padrao");

    [RelayCommand]
    private void SelectGrayTheme() => ApplyAndSaveTheme("Cinza");

    [RelayCommand]
    private void SelectDarkTheme() => ApplyAndSaveTheme("Escuro");

    [RelayCommand]
    private void SelectLightTheme() => ApplyAndSaveTheme("Claro");

    public string UserEmailDisplayText =>
        string.IsNullOrWhiteSpace(UserEmail) ? "Sem e-mail vinculado" : UserEmail;

    public string LoginTabBackground => !IsRegisterMode ? "#9e293d" : "#271927";
    public string RegisterTabBackground => IsRegisterMode ? "#9e293d" : "#271927";
    public string AuthSubmitButtonText => IsAuthBusy
        ? "Conectando ao servidor..."
        : (IsRegisterMode ? "Criar Conta e Entrar" : "Entrar no Corvus");

    partial void OnUserEmailChanged(string value)
    {
        OnPropertyChanged(nameof(UserEmailDisplayText));
        OnPropertyChanged(nameof(UserHandleText));
    }

    partial void OnIsRegisterModeChanged(bool value)
    {
        OnPropertyChanged(nameof(LoginTabBackground));
        OnPropertyChanged(nameof(RegisterTabBackground));
        OnPropertyChanged(nameof(AuthSubmitButtonText));
        AuthStatusMessage = "";
    }

    partial void OnIsAuthBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(AuthSubmitButtonText));
    }

    [RelayCommand]
    private void SwitchToLoginTab() => IsRegisterMode = false;

    [RelayCommand]
    private void SwitchToRegisterTab() => IsRegisterMode = true;

    [RelayCommand]
    private async Task SubmitAuth()
    {
        if (IsAuthBusy)
        {
            return;
        }

        var email = AuthEmailInput.Trim();
        var username = AuthUsernameInput.Trim();
        var password = AuthPasswordInput;

        if (string.IsNullOrWhiteSpace(email) || string.IsNullOrWhiteSpace(password))
        {
            AuthStatusBrush = "#ef4444";
            AuthStatusMessage = "Preencha seu e-mail e sua senha.";
            return;
        }

        if (IsRegisterMode && string.IsNullOrWhiteSpace(username))
        {
            AuthStatusBrush = "#ef4444";
            AuthStatusMessage = "Escolha um nome de usuário para sua conta.";
            return;
        }

        if (IsRegisterMode &&
            (password.Length < 8 ||
             !password.Any(char.IsUpper) ||
             !password.Any(ch => !char.IsLetterOrDigit(ch))))
        {
            AuthStatusBrush = "#ef4444";
            AuthStatusMessage = "A senha deve ter no mínimo 8 caracteres, com pelo menos 1 letra maiúscula e 1 caractere especial.";
            return;
        }

        IsAuthBusy = true;
        AuthStatusBrush = "#a1a1aa";
        AuthStatusMessage = "Comunicando com o servidor Corvus...";

        try
        {
            var candidates = await CorvusSettingsService.GetCandidateServersAsync(ServerAddress);
            AuthResult result = new(false, "Não foi possível falar com o servidor.", "", "", "", null, null);
            string? workingServer = null;

            foreach (var candidate in candidates)
            {
                result = IsRegisterMode
                    ? await _networkClient.RegisterAccountAsync(candidate, email, username, password)
                    : await _networkClient.LoginAccountAsync(candidate, email, password);

                if (!result.Ok &&
                    (candidate.StartsWith("localhost", StringComparison.OrdinalIgnoreCase) ||
                     candidate.StartsWith("127.0.0.1", StringComparison.OrdinalIgnoreCase)))
                {
                    TryStartLocalServerInBackground();
                    await Task.Delay(1500);
                    result = IsRegisterMode
                        ? await _networkClient.RegisterAccountAsync(candidate, email, username, password)
                        : await _networkClient.LoginAccountAsync(candidate, email, password);
                }

                // Se respondeu Ok, ou se o servidor respondeu erro definitivo de credenciais/validação (não transitório), achamos o servidor ativo.
                if (result.Ok || !result.IsTransientError)
                {
                    workingServer = candidate;
                    break;
                }
            }

            if (!string.IsNullOrWhiteSpace(workingServer) &&
                !string.Equals(ServerAddress, workingServer, StringComparison.OrdinalIgnoreCase))
            {
                ServerAddress = workingServer;
            }

            if (!result.Ok)
            {
                AuthStatusBrush = "#ef4444";
                AuthStatusMessage = result.Message;
                return;
            }

            var resolvedUsername = string.IsNullOrWhiteSpace(result.Username) ? username : result.Username;
            if (!string.IsNullOrWhiteSpace(Username) &&
                !Username.Equals(resolvedUsername, StringComparison.OrdinalIgnoreCase))
            {
                ResetAccountState();
            }

            Username = resolvedUsername;
            UserEmail = string.IsNullOrWhiteSpace(result.Email) ? email : result.Email;
            if (!string.IsNullOrWhiteSpace(result.CustomStatus))
            {
                CustomStatusText = result.CustomStatus;
            }

            if (!string.IsNullOrWhiteSpace(result.AvatarBase64))
            {
                _userAvatarBase64 = result.AvatarBase64;
                try
                {
                    var bytes = Convert.FromBase64String(_userAvatarBase64);
                    using var ms = new System.IO.MemoryStream(bytes);
                    var oldAvatar = UserAvatarBitmap;
                    UserAvatarBitmap = new Bitmap(ms);
                    DisposeBitmapDeferred(oldAvatar);
                }
                catch
                {
                }
            }

            var settings = CorvusSettingsService.Load();
            if (IsRegisterMode)
            {
                HasJoinedPrimaryServer = false;
                Servers.Clear();
                settings.HasJoinedServer = false;
                settings.JoinedServerName = "";
            }
            IsFriendsViewVisible = true;
            IsVoiceChannelStageVisible = false;
            ActiveDmTargetUser = null;
            ChatHeaderTitle = "Amigos";
            CurrentVoiceChannel = "Sem chamada";

            settings.Username = Username;
            settings.Email = UserEmail;
            settings.IsAuthenticated = true;
            settings.CustomStatus = CustomStatusText;
            settings.AvatarBase64 = _userAvatarBase64;
            if (!ServerAddress.Contains("trycloudflare.com", StringComparison.OrdinalIgnoreCase))
            {
                settings.ServerAddress = ServerAddress;
            }
            settings.ThemeMode = SelectedThemeMode;
            CorvusSettingsService.Save(settings);

            AuthPasswordInput = "";
            AuthStatusMessage = "";
            IsAuthScreenVisible = false;

            _ = AutoConnectOnStartupAsync();
        }
        catch (Exception ex)
        {
            AuthStatusBrush = "#ef4444";
            AuthStatusMessage = $"Erro ao autenticar: {ex.Message}";
        }
        finally
        {
            IsAuthBusy = false;
        }
    }

    [RelayCommand]
    private async Task LogoutAccount()
    {
        _manualDisconnectRequested = true;
        _voiceChannelToRejoin = null;
        IsUserProfileCardOpen = false;
        IsAudioSettingsModalOpen = false;
        IsVoiceChannelStageVisible = false;
        IsVoiceStageFullscreen = false;

        if (_screenShareService.IsSharing)
        {
            await _screenShareService.StopAsync();
        }
        if (IsCameraEnabled)
        {
            await _cameraService.StopAsync();
            IsCameraEnabled = false;
            CurrentCameraFrame = null;
            RefreshMediaButtonsForTheme();
        }
        await StopWatchingRemoteStream();
        _streamAudioService.StopLoopbackCapture();
        _voiceChatService.StopCapture();
        _voiceChatService.StopPlayback();
        FinishDirectCallLocally();

        if (_networkClient.IsConnected)
        {
            await _networkClient.DisconnectAsync();
        }

        var prevEmail = UserEmail;
        var prevUsername = Username;
        ResetAccountState();

        var settings = CorvusSettingsService.Load();
        settings.IsAuthenticated = false;
        settings.AvatarBase64 = null;
        CorvusSettingsService.Save(settings);
        _networkClient.ClearSessions();

        AuthEmailInput = prevEmail;
        AuthUsernameInput = prevUsername;
        AuthPasswordInput = "";
        AuthStatusMessage = "";
        IsRegisterMode = false;
        IsAuthScreenVisible = true;
    }
}
