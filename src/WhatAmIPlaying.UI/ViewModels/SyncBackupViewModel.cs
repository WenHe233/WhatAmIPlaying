namespace WhatAmIPlaying.UI.ViewModels;

using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Irihi.Avalonia.Shared.Contracts;
using WhatAmIPlaying.Core.Domain;
using WhatAmIPlaying.Core.Ipc;
using WhatAmIPlaying.Core.Ports;
using WhatAmIPlaying.UI.Localization;
using WhatAmIPlaying.UI.Services;
using WhatAmIPlaying.UI.Views;

public sealed partial class PassphraseDialogViewModel : ObservableObject, IDialogContext
{
    public LocalizationService Loc => LocalizationService.Current;
    public event EventHandler<object?>? RequestClose;
    public void Close() => RequestClose?.Invoke(this, null);

    [ObservableProperty] private string _passphrase = string.Empty;
    [ObservableProperty] private string _confirmPassphrase = string.Empty;
    [ObservableProperty] private string? _errorText;

    [RelayCommand]
    private void Confirm()
    {
        if (Passphrase.Length < 8 || !string.Equals(Passphrase, ConfirmPassphrase, StringComparison.Ordinal))
        {
            ErrorText = Loc["Sync.E2eMismatch"];
            return;
        }

        string value = Passphrase;
        Passphrase = string.Empty;
        ConfirmPassphrase = string.Empty;
        RequestClose?.Invoke(this, value);
    }

    [RelayCommand]
    private void Cancel()
    {
        Passphrase = string.Empty;
        ConfirmPassphrase = string.Empty;
        Close();
    }
}

public sealed partial class BackupEntryItemViewModel : ObservableObject
{
    private readonly Func<BackupEntryItemViewModel, Task> _onRestore;

    public BackupEntryItemViewModel(ConfigBackupEntry entry, Func<BackupEntryItemViewModel, Task> onRestore)
    {
        Entry = entry;
        _onRestore = onRestore;
    }

    public LocalizationService Loc => LocalizationService.Current;
    public ConfigBackupEntry Entry { get; }
    public string BackupId => Entry.BackupId;
    public string TimestampDisplay => Entry.CreatedAtUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
    public string SizeDisplay => $"{Entry.SizeBytes:N0} B";

    [RelayCommand]
    private Task RestoreAsync() => _onRestore(this);
}

public sealed partial class SyncBackupViewModel : ObservableObject, IDisposable
{
    private readonly IAppController _controller;
    private readonly IPlatformUiHost _platformHost;
    private readonly UiToastService _toastService;
    private readonly UiDialogService _dialogService;
    private readonly PropertyChangedEventHandler _locChangedHandler;

    private LocalDeviceConfig? _localConfig;
    private DateTimeOffset? _lastSyncedUtc;
    private bool _isLoadingState;
    private bool _locSubscribed;

    public SyncBackupViewModel(
        IAppController controller,
        IPlatformUiHost platformHost,
        UiToastService toastService,
        UiDialogService dialogService)
    {
        _controller = controller;
        _platformHost = platformHost;
        _toastService = toastService;
        _dialogService = dialogService;

        ProviderOptions =
        [
            new LocalizedOption<SyncProviderKind>(SyncProviderKind.None, "Sync.Provider.None"),
            new LocalizedOption<SyncProviderKind>(SyncProviderKind.WebDav, "Sync.Provider.WebDav"),
            new LocalizedOption<SyncProviderKind>(SyncProviderKind.GitHubGist, "Sync.Provider.GitHubGist")
        ];
        _selectedProviderOption = ProviderOptions[0];

        _locChangedHandler = (_, _) =>
        {
            if (_lastSyncedUtc is { } last)
                LastSyncSummary = Loc.Format("Sync.LastSyncAt", last.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"));
        };
        AttachLocalization();
    }

    public void AttachLocalization()
    {
        if (!_locSubscribed)
        {
            LocalizationService.Current.PropertyChanged += _locChangedHandler;
            _locSubscribed = true;
        }

        foreach (LocalizedOption<SyncProviderKind> option in ProviderOptions)
            option.AttachLocalization();
    }

    public void DetachLocalization()
    {
        if (_locSubscribed)
        {
            LocalizationService.Current.PropertyChanged -= _locChangedHandler;
            _locSubscribed = false;
        }

        foreach (LocalizedOption<SyncProviderKind> option in ProviderOptions)
            option.DetachLocalization();
    }

    public void Dispose() => DetachLocalization();

    public LocalizationService Loc => LocalizationService.Current;
    public IReadOnlyList<LocalizedOption<SyncProviderKind>> ProviderOptions { get; }

    public ObservableCollection<BackupEntryItemViewModel> RollingBackups { get; } = [];

    [ObservableProperty] private bool _isDirty;
    [ObservableProperty] private SyncProviderKind _provider = SyncProviderKind.None;
    [ObservableProperty] private LocalizedOption<SyncProviderKind> _selectedProviderOption;
    [ObservableProperty] private string _webDavEndpointUrl = string.Empty;
    [ObservableProperty] private string _webDavUsername = string.Empty;
    [ObservableProperty] private string _webDavPasswordInput = string.Empty;
    [ObservableProperty] private bool _allowPrivateLanWebDav;

    [ObservableProperty] private string _gitHubGistId = string.Empty;
    [ObservableProperty] private string _gitHubPatInput = string.Empty;

    [ObservableProperty] private bool _e2eEncryptionEnabled;
    [ObservableProperty] private string? _lastSyncSummary;
    [ObservableProperty] private bool _isBusy;

    [ObservableProperty] private string _jsonTransferText = string.Empty;

    public bool IsWebDav => Provider == SyncProviderKind.WebDav;
    public bool IsGitHubGist => Provider == SyncProviderKind.GitHubGist;
    public bool HasProvider => Provider != SyncProviderKind.None;
    public bool HasNoBackups => RollingBackups.Count == 0;

    partial void OnSelectedProviderOptionChanged(LocalizedOption<SyncProviderKind> value)
    {
        if (value is not null && Provider != value.Value)
            Provider = value.Value;
    }

    partial void OnProviderChanged(SyncProviderKind value)
    {
        LocalizedOption<SyncProviderKind>? matching = ProviderOptions.FirstOrDefault(o => o.Value == value);
        if (matching is not null && !ReferenceEquals(SelectedProviderOption, matching))
            SelectedProviderOption = matching;

        OnPropertyChanged(nameof(IsWebDav));
        OnPropertyChanged(nameof(IsGitHubGist));
        OnPropertyChanged(nameof(HasProvider));
        MarkDirtyIfInteractive();
    }

    partial void OnWebDavEndpointUrlChanged(string value) => MarkDirtyIfInteractive();
    partial void OnWebDavUsernameChanged(string value) => MarkDirtyIfInteractive();
    partial void OnWebDavPasswordInputChanged(string value) => MarkDirtyIfInteractive();
    partial void OnAllowPrivateLanWebDavChanged(bool value) => MarkDirtyIfInteractive();
    partial void OnGitHubGistIdChanged(string value) => MarkDirtyIfInteractive();
    partial void OnGitHubPatInputChanged(string value) => MarkDirtyIfInteractive();
    partial void OnE2eEncryptionEnabledChanged(bool value) => MarkDirtyIfInteractive();

    private void MarkDirtyIfInteractive()
    {
        if (!_isLoadingState)
            IsDirty = true;
    }

    public async Task LoadAsync(CancellationToken ct = default)
    {
        _isLoadingState = true;
        try
        {
            _localConfig = await _controller.GetLocalDeviceConfigAsync(ct);
            SyncTargetConfig target = _localConfig.SyncTarget;

            Provider = target.Provider;
            WebDavEndpointUrl = target.WebDavEndpointUrl ?? string.Empty;
            WebDavUsername = target.WebDavUsername ?? string.Empty;
            AllowPrivateLanWebDav = target.AllowPrivateLanWebDav;
            GitHubGistId = target.GitHubGistId ?? string.Empty;
            E2eEncryptionEnabled = target.E2eEncryptionEnabled;
            _lastSyncedUtc = target.LastSyncedUtc;

            if (target.LastSyncedUtc is { } last)
                LastSyncSummary = Loc.Format("Sync.LastSyncAt", last.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"));

            await RefreshBackupsAsync(ct);
            IsDirty = false;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _toastService.ShowError(Loc.Format("Common.OperationFailed", ex.Message));
        }
        finally
        {
            _isLoadingState = false;
        }
    }

    [RelayCommand]
    private async Task OpenPassphraseDialogAsync()
    {
        var vm = new PassphraseDialogViewModel();
        string? passphrase = await _dialogService.ShowModalAsync<string?>(
            new PassphraseDialogView(),
            vm,
            title: Loc["Sync.E2eDialogTitle"]);

        if (string.IsNullOrEmpty(passphrase))
            return;

        await ApplyAndPersistE2ePassphraseAsync(passphrase);
    }

    /// <summary>
    /// Persists the E2E passphrase to the OS vault AND immediately persists E2eEncryptionEnabled = true
    /// into LocalDeviceConfig so clicking "Sync Now" immediately after NEVER pushes plaintext!
    /// </summary>
    public async Task ApplyAndPersistE2ePassphraseAsync(string passphrase)
    {
        try
        {
            await _controller.SaveSyncSecretAsync(new SyncSecret(SyncSecretKind.E2ePassphrase, passphrase), CancellationToken.None);
            _isLoadingState = true;
            try
            {
                E2eEncryptionEnabled = true;
            }
            finally
            {
                _isLoadingState = false;
            }

            LocalDeviceConfig local = _localConfig ?? await _controller.GetLocalDeviceConfigAsync(CancellationToken.None);
            SyncTargetConfig nextTarget = BuildTargetConfig(local.SyncTarget) with { E2eEncryptionEnabled = true };
            LocalDeviceConfig updated = local with { SyncTarget = nextTarget };
            await _controller.SaveLocalDeviceConfigAsync(updated, CancellationToken.None);
            _localConfig = updated;
            IsDirty = false;

            _toastService.ShowSuccess(Loc["Common.Saved"]);
        }
        catch (Exception ex)
        {
            _toastService.ShowError(Loc.Format("Common.OperationFailed", ex.Message));
        }
    }

    [RelayCommand]
    private async Task SaveSyncConfigAsync()
    {
        IsBusy = true;
        try
        {
            await SaveSyncConfigCoreAsync();
            _toastService.ShowSuccess(Loc["Common.Saved"]);
        }
        catch (Exception ex)
        {
            _toastService.ShowError(Loc.Format("Common.OperationFailed", ex.Message));
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task TestConnectionAsync()
    {
        IsBusy = true;
        try
        {
            LocalDeviceConfig local = _localConfig ?? await _controller.GetLocalDeviceConfigAsync(CancellationToken.None);
            SyncTargetConfig candidate = BuildTargetConfig(local.SyncTarget);

            SyncSecret? secret = Provider switch
            {
                SyncProviderKind.WebDav when !string.IsNullOrEmpty(WebDavPasswordInput) =>
                    new SyncSecret(SyncSecretKind.WebDavPassword, WebDavPasswordInput),
                SyncProviderKind.GitHubGist when !string.IsNullOrEmpty(GitHubPatInput) =>
                    new SyncSecret(SyncSecretKind.GitHubGistPat, GitHubPatInput.Trim()),
                _ => null
            };

            SyncOperationResult res = await _controller.TestSyncTargetAsync(candidate, secret, CancellationToken.None);
            if (res.Succeeded)
                _toastService.ShowSuccess($"OK ({res.StatusCode})");
            else
                _toastService.ShowError($"{res.StatusCode}: {res.SanitizedErrorDetail}");
        }
        catch (Exception ex)
        {
            _toastService.ShowError(Loc.Format("Common.OperationFailed", ex.Message));
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task TriggerSyncNowAsync()
    {
        IsBusy = true;
        try
        {
            // Persist any unsaved sync target / E2E toggle / secrets before triggering remote sync!
            if (IsDirty || !string.IsNullOrEmpty(WebDavPasswordInput) || !string.IsNullOrEmpty(GitHubPatInput))
                await SaveSyncConfigCoreAsync();

            SyncOperationResult res = await _controller.TriggerSyncAsync(CancellationToken.None);
            if (res.Succeeded)
            {
                _lastSyncedUtc = DateTimeOffset.UtcNow;
                LastSyncSummary = $"{res.StatusCode} (+{res.RulesAdded} / ~{res.RulesUpdated} / -{res.RulesDeleted})";
                _toastService.ShowSuccess(LastSyncSummary);
                await RefreshBackupsAsync();
            }
            else
            {
                LastSyncSummary = $"{res.StatusCode}: {res.SanitizedErrorDetail}";
                _toastService.ShowError(LastSyncSummary);
            }
        }
        catch (Exception ex)
        {
            _toastService.ShowError(Loc.Format("Common.OperationFailed", ex.Message));
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task ExportLocalJsonAsync()
    {
        IsBusy = true;
        try
        {
            string json = await _controller.ExportConfigJsonAsync(CancellationToken.None);
            JsonTransferText = json;
            bool copied = await _platformHost.CopyTextAsync(json);
            _toastService.ShowSuccess(copied ? Loc["Common.Copied"] : Loc["Sync.ExportJson"]);
        }
        catch (Exception ex)
        {
            _toastService.ShowError(Loc.Format("Common.OperationFailed", ex.Message));
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task ImportLocalJsonAsync()
    {
        if (string.IsNullOrWhiteSpace(JsonTransferText))
        {
            _toastService.ShowWarning(Loc["Sync.ImportEmptyWarning"]);
            return;
        }

        IsBusy = true;
        try
        {
            SyncOperationResult res = await _controller.ImportConfigJsonAsync(JsonTransferText, CancellationToken.None);
            if (res.Succeeded)
            {
                _toastService.ShowSuccess($"{res.StatusCode} (+{res.RulesAdded} / ~{res.RulesUpdated})");
                await RefreshBackupsAsync();
            }
            else
            {
                _toastService.ShowError($"{res.StatusCode}: {res.SanitizedErrorDetail}");
            }
        }
        catch (Exception ex)
        {
            _toastService.ShowError(Loc.Format("Common.OperationFailed", ex.Message));
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task SaveSyncConfigCoreAsync()
    {
        LocalDeviceConfig local = _localConfig ?? await _controller.GetLocalDeviceConfigAsync(CancellationToken.None);

        if (!string.IsNullOrEmpty(WebDavPasswordInput))
        {
            await _controller.SaveSyncSecretAsync(new SyncSecret(SyncSecretKind.WebDavPassword, WebDavPasswordInput), CancellationToken.None);
            _isLoadingState = true;
            WebDavPasswordInput = string.Empty;
            _isLoadingState = false;
        }

        if (!string.IsNullOrEmpty(GitHubPatInput))
        {
            await _controller.SaveSyncSecretAsync(new SyncSecret(SyncSecretKind.GitHubGistPat, GitHubPatInput.Trim()), CancellationToken.None);
            _isLoadingState = true;
            GitHubPatInput = string.Empty;
            _isLoadingState = false;
        }

        SyncTargetConfig nextTarget = BuildTargetConfig(local.SyncTarget);
        LocalDeviceConfig updated = local with { SyncTarget = nextTarget };
        await _controller.SaveLocalDeviceConfigAsync(updated, CancellationToken.None);
        _localConfig = updated;
        IsDirty = false;
    }

    private async Task RefreshBackupsAsync(CancellationToken ct = default)
    {
        RollingBackups.Clear();
        IReadOnlyList<ConfigBackupEntry> entries = await _platformHost.ListLocalBackupsAsync(ct);
        foreach (ConfigBackupEntry entry in entries.OrderByDescending(e => e.CreatedAtUtc).Take(5))
            RollingBackups.Add(new BackupEntryItemViewModel(entry, RestoreBackupAsync));

        OnPropertyChanged(nameof(HasNoBackups));
    }

    private async Task RestoreBackupAsync(BackupEntryItemViewModel item)
    {
        IsBusy = true;
        try
        {
            AppConfig? restored = await _platformHost.RestoreLocalBackupAsync(item.BackupId);
            if (restored is not null)
            {
                await _controller.SaveAppConfigAsync(restored, CancellationToken.None);
                _toastService.ShowSuccess(Loc["Sync.RestoredToast"]);
                await RefreshBackupsAsync();
            }
        }
        catch (Exception ex)
        {
            _toastService.ShowError(Loc.Format("Common.OperationFailed", ex.Message));
        }
        finally
        {
            IsBusy = false;
        }
    }

    private SyncTargetConfig BuildTargetConfig(SyncTargetConfig current)
    {
        return current with
        {
            Provider = Provider,
            WebDavEndpointUrl = string.IsNullOrWhiteSpace(WebDavEndpointUrl) ? null : WebDavEndpointUrl.Trim(),
            WebDavUsername = string.IsNullOrWhiteSpace(WebDavUsername) ? null : WebDavUsername.Trim(),
            AllowPrivateLanWebDav = AllowPrivateLanWebDav,
            GitHubGistId = string.IsNullOrWhiteSpace(GitHubGistId) ? null : GitHubGistId.Trim(),
            E2eEncryptionEnabled = E2eEncryptionEnabled
        };
    }
}
