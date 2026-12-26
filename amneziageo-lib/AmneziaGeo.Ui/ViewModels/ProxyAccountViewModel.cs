using AmneziaGeo.Decl;
using AmneziaGeo.Localization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AmneziaGeo.Ui.ViewModels;

/// <summary>
/// One account of the local proxy as the editor shows it: the pair a client sends, with the password hidden until
/// it is asked for.
/// </summary>
internal sealed partial class ProxyAccountViewModel : ViewModelBase
{
    private readonly Action _changed;

    /// <summary>
    /// ctor
    /// </summary>
    public ProxyAccountViewModel(
        string user,
        string password,
        Action changed,
        bool isIpAccount = false,
        ProxyIpAccount? saved = null)
    {
        _user = user;
        _password = password;
        _changed = changed;
        IsIpAccount = isIpAccount;
        SavedIpAccount = saved;
    }

    /// <summary>
    /// Whether this account is bound to an IP address.
    /// </summary>
    public bool IsIpAccount { get; }

    /// <summary>
    /// The IP account saved by the user.
    /// </summary>
    public ProxyIpAccount? SavedIpAccount { get; private set; }

    /// <summary>
    /// The validation message for the IP account.
    /// </summary>
    [ObservableProperty]
    private string _ipError = string.Empty;

    /// <summary>
    /// Whether the IP account has valid unsaved changes.
    /// </summary>
    public bool CanSaveIpAccount => IsIpAccount
        && ProxyCredentials.TryIpAccount(User, Password, out var draft)
        && draft != SavedIpAccount;

    /// <summary>
    /// Saves the validated IP account.
    /// </summary>
    public void SaveIpAccount(ProxyIpAccount account)
    {
        SavedIpAccount = account;
        IpError = string.Empty;
        User = account.Address.ToString();
        OnPropertyChanged(nameof(CanSaveIpAccount));
    }

    /// <summary>
    /// Name the client sends.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSaveIpAccount))]
    private string _user;

    /// <summary>
    /// Password that goes with the name.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSaveIpAccount))]
    private string _password;

    /// <summary>
    /// Whether the password is shown as it is written.
    /// </summary>
    [ObservableProperty]
    private bool _isRevealed;

    partial void OnUserChanged(string value) => AccountChanged();

    partial void OnPasswordChanged(string value) => AccountChanged();

    private void AccountChanged()
    {
        if (IsIpAccount)
        {
            IpError = !string.IsNullOrEmpty(User) && !ProxyCredentials.TryIpAccount(User, Password, out _)
                ? Loc.Instance.Get("General_ProxyIpInvalid")
                : string.Empty;
        }
        else
        {
            _changed();
        }
    }

    [RelayCommand]
    private void ToggleReveal()
    {
        IsRevealed = !IsRevealed;
    }
}
