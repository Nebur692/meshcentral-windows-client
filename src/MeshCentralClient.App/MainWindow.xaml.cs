using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using MeshCentralClient.Core;
using MeshCentralClient.Core.Updates;

namespace MeshCentralClient.App;

public partial class MainWindow : Window
{
    private readonly SavedServers _saved = new();
    private readonly ObservableCollection<DeviceRow> _rows = new();
    private readonly Dictionary<string, string> _groupNames = new();
    private ICollectionView? _view;
    private MeshServerSession? _session;
    private CancellationTokenSource? _connectCts;
    private UserError? _shownError;
    private bool _emailCodeAvailable;
    private bool _smsCodeAvailable;
    private bool _msgCodeAvailable;
    private readonly List<Window> _sessionWindows = new();
    private static readonly Version AppVersion = typeof(MainWindow).Assembly.GetName().Version ?? new Version(0, 0, 0);
    private AvailableUpdate? _update;

    public MainWindow()
    {
        InitializeComponent();
        ColName.Header = L.T("ColName");
        ColOs.Header = L.T("ColOs");
        ColAddress.Header = L.T("ColAddress");
        ColTags.Header = L.T("ColTags");

        _view = CollectionViewSource.GetDefaultView(_rows);
        _view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(DeviceRow.GroupName)));
        _view.SortDescriptions.Add(new SortDescription(nameof(DeviceRow.GroupName), ListSortDirection.Ascending));
        _view.SortDescriptions.Add(new SortDescription(nameof(DeviceRow.Name), ListSortDirection.Ascending));
        DeviceList.ItemsSource = _view;
        KeepListStill();

        ThemeBox.ItemsSource = new[] { L.T("ThemeSystem"), L.T("ThemeLight"), L.T("ThemeDark") };
        ThemeBox.SelectedIndex = (int)ThemeService.Current;

        Loaded += (_, _) =>
        {
            var problem = _saved.Load();
            RefreshSavedList();
            if (_saved.Items.Count > 0) ServerBox.SelectedIndex = 0;
            if (problem is not null) ShowError(problem);
            (string.IsNullOrEmpty(ServerBox.Text) ? (Control)ServerBox : PasswordBox).Focus();
            VersionText.Text = L.F("Version", AppVersion.ToString(3));
            _ = CheckForUpdateAsync();
        };
        Closing += async (_, _) =>
        {
            if (_relays is not null) await _relays.DisposeAsync();
            if (_session is not null) await _session.DisposeAsync();
        };
    }

    // ---------------- Login / Entrada ----------------

    private void RefreshSavedList()
    {
        ServerBox.ItemsSource = null;
        ServerBox.ItemsSource = _saved.Items.OrderByDescending(s => s.LastUsed).ToList();
    }

    private void ServerBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ServerBox.SelectedItem is not SavedServer s) { ForgetButton.Visibility = Visibility.Collapsed; return; }
        // Show the address, not "user @ address", in the editable box. / En la caja se ve la dirección, no «usuario @ dirección».
        Dispatcher.BeginInvoke(() => ServerBox.Text = s.Address);
        UserBox.Text = s.Username;
        var pw = s.ReadPassword();
        PasswordBox.Password = pw ?? "";
        RememberBox.IsChecked = pw is not null;
        ForgetButton.Visibility = Visibility.Visible;
        HideTwoFactor();
        _ = DiscoverSsoAsync(s.Address);
    }

    // ---------------- Single sign-on / Inicio de sesión único ----------------

    private IReadOnlyList<SingleSignOn> _sso = Array.Empty<SingleSignOn>();
    private string? _ssoFor;

    private void ServerBox_LostKeyboardFocus(object sender, System.Windows.Input.KeyboardFocusChangedEventArgs e) => _ = DiscoverSsoAsync(ServerBox.Text);

    /// <summary>Shows the buttons of the single sign-on the server offers; silent if it cannot tell.
    /// Enseña los botones del inicio único que ofrece el servidor; calla si no lo puede saber.</summary>
    private async Task DiscoverSsoAsync(string text)
    {
        if (!ServerAddress.TryParse(text, out var address)) { ShowSso(Array.Empty<SingleSignOn>(), null); return; }
        var key = address!.ToString();
        if (key == _ssoFor) return;
        var found = await SignInMethods.DiscoverAsync(address, new CertificateTrust(_saved.PinFor(key)));
        if (ServerAddress.TryParse(ServerBox.Text, out var now) && now!.ToString() == key) ShowSso(found, key);
    }

    private void ShowSso(IReadOnlyList<SingleSignOn> methods, string? key)
    {
        _sso = methods;
        _ssoFor = key;
        SsoButtons.Children.Clear();
        foreach (var m in methods)
        {
            var b = new Button { Content = L.F("SignInWith", m.DisplayName), Margin = new Thickness(0, 0, 8, 8), MinWidth = 160 };
            System.Windows.Automation.AutomationProperties.SetAutomationId(b, "Sso_" + m.Strategy);
            b.Click += async (_, _) => await SignInWithSsoAsync(m);
            SsoButtons.Children.Add(b);
        }
        SsoPanel.Visibility = methods.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>
    /// Single sign-on: <paramref name="method"/> null means "whatever the server offers" (Connect with no password).
    /// Inicio de sesión único: <paramref name="method"/> nulo es «lo que ofrezca el servidor» (Conectar sin contraseña).
    /// </summary>
    private async Task SignInWithSsoAsync(SingleSignOn? method)
    {
        HideError();
        if (!ServerAddress.TryParse(ServerBox.Text, out var address))
        {
            ShowError(UserError.From(new MeshClientException(MeshFailure.InvalidAddress, "conexion/iniciar-sesion/dato-invalido", "Invalid server address.")));
            return;
        }
        var key = address!.ToString();
        SetBusy(true);
        try
        {
            var trust = new CertificateTrust(_saved.PinFor(key));
            if (await RememberedSessionAsync(key, address, trust) is { } remembered) { await OpenSessionAsync(remembered); return; }
            if (method is null)
            {
                var found = await SignInMethods.DiscoverAsync(address, trust);
                if (found.Count == 0 && trust.RejectedSha256 is { } fp)
                {
                    // A server with its own certificate: the same question as with a password. / Un servidor con certificado propio: la misma pregunta que con contraseña.
                    if (!CertificateWindow.Ask(this, address.Host, trust.RejectedSubject, fp, trust.PinnedSha256 is not null))
                    {
                        ShowError(UserError.From(new MeshClientException(MeshFailure.UntrustedCertificate, "conexion/iniciar-sesion/tls", "Certificate not accepted.")));
                        return;
                    }
                    SavePin(key, UserBox.Text.Trim(), fp);
                    trust = new CertificateTrust(fp);
                    found = await SignInMethods.DiscoverAsync(address, trust);
                }
                ShowSso(found, key);
                if (found.Count == 0) { ShowError(UserError.NeedPassword()); PasswordBox.Focus(); return; }
                method = found[0];
            }
            var w = new SsoWindow(this, address, method, trust);
            w.ShowDialog();
            if (w.Session is { } session)
            {
                var saved = _saved.Upsert(key, session.User.Name);
                saved.SingleSignOn = method.Strategy;
                saved.CertificateSha256 = trust.PinnedSha256 ?? saved.CertificateSha256;
                // The entry with no user, made only to keep the certificate before signing in, is not needed any more.
                // La entrada sin usuario, hecha solo para guardar el certificado antes de entrar, ya no hace falta.
                _saved.Items.RemoveAll(i => !ReferenceEquals(i, saved) && i.Address == key && i.Username.Length == 0);
                saved.WritePassword(null);
                if (_saved.Save() is { } problem) ErrorWindow.Show(this, problem);
                RefreshSavedList();
                await OpenSessionAsync(session);
                await OfferToRememberAsync(session, saved, method);
            }
            else if (w.Failure is { } f)
            {
                ShowError(f.BurburitoKey == "app/abrir-detalle/dependencia-caida" ? UserError.MissingWebView(f) : UserError.From(f));
            }
            // closed by the person: nothing to say / la cerró la persona: nada que decir
        }
        finally { SetBusy(false); }
    }

    private static readonly TimeSpan RememberedFor = TimeSpan.FromDays(90);

    /// <summary>
    /// A single sign-on remembered in a login token, the server's own way of letting an app in without a password. The provider's cookie
    /// does not outlive the app when it is a session one, which a person found as "it does not remember me". A token the server refuses is forgotten,
    /// and the provider's page comes.
    /// Un inicio único recordado en un token de entrada, la forma del propio servidor de dejar entrar a una app sin contraseña. La cookie del
    /// proveedor no sobrevive a la app si es de sesión, y una persona lo vio como «no me recuerda». Un token que el servidor rechaza se olvida, y
    /// sale la página del proveedor.
    /// </summary>
    private async Task<MeshServerSession?> RememberedSessionAsync(string key, ServerAddress address, CertificateTrust trust)
    {
        var saved = _saved.Items.FirstOrDefault(i => i.Address == key && i.SingleSignOn is not null && i.ReadToken() is not null);
        if (saved?.ReadToken() is not { } token) return null;
        try { return await MeshServerSession.ConnectAsync(address, new PasswordCredentials(token.User, token.Password), trust); }
        catch (MeshClientException ex)
        {
            if (ex.Failure == MeshFailure.InvalidCredentials)
            {
                saved.WriteToken(null, null, null);
                if (_saved.Save() is { } problem) ErrorWindow.Show(this, problem);
            }
            return null;
        }
    }

    /// <summary>It lets in without the provider or its second factor, so it is the person who decides. / Deja entrar sin el proveedor ni su doble factor, así que lo decide la persona.</summary>
    private async Task OfferToRememberAsync(MeshServerSession session, SavedServer saved, SingleSignOn method)
    {
        if (RememberBox.IsChecked != true)
        {
            if (saved.DoNotRememberSession) return;
            if (MessageBox.Show(this, L.F("RememberSessionAsk", method.DisplayName, (int)RememberedFor.TotalDays), L.T("RememberSessionTitle"), MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
            {
                saved.DoNotRememberSession = true;
                if (_saved.Save() is { } declined) ErrorWindow.Show(this, declined);
                return;
            }
        }
        try
        {
            var name = "MeshCentral Windows Client · " + Environment.MachineName;
            foreach (var old in (await session.GetLoginTokensAsync()).Where(t => t.Name == name)) await session.RemoveLoginTokenAsync(old);
            var token = await session.CreateLoginTokenAsync(name, RememberedFor);
            saved.WriteToken(token.TokenUser, token.Password, token.Expires);
            saved.DoNotRememberSession = false;
            if (_saved.Save() is { } problem) ErrorWindow.Show(this, problem);
        }
        catch (MeshClientException ex)
        {
            MessageBox.Show(this, L.F("RememberSessionFailed", ex.ServerMessage ?? ex.Message), L.T("RememberSessionTitle"), MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    /// <summary>Forgetting a server also tries to remove its token there; if it cannot, it ends by itself. / Olvidar un servidor intenta también quitar allí su token; si no puede, caduca solo.</summary>
    private static async Task RemoveTokenAsync(SavedServer s)
    {
        if (s.ReadToken() is not { } token || !ServerAddress.TryParse(s.Address, out var address)) return;
        try
        {
            await using var session = await MeshServerSession.ConnectAsync(address!, new PasswordCredentials(token.User, token.Password), new CertificateTrust(s.CertificateSha256));
            foreach (var t in (await session.GetLoginTokensAsync()).Where(t => t.TokenUser == token.User)) await session.RemoveLoginTokenAsync(t);
        }
        catch (MeshClientException) { }
    }

    /// <summary>
    /// The actions of a device's menu for its remote desktop window, which then are always the same as here: this menu decides what each one can do.
    /// Las acciones del menú de un equipo para la ventana de su escritorio remoto, que así siempre son las mismas que aquí: este menú decide lo que puede cada una.
    /// </summary>
    internal IReadOnlyList<object> DeviceMenuFor(Device device)
    {
        void SelectIt()
        {
            var row = _rows.FirstOrDefault(r => r.Device.Id == device.Id);
            if (row is null) return;
            DeviceList.SelectedItems.Clear();
            DeviceList.SelectedItem = row;
        }
        SelectIt();
        DeviceMenu_Opened(this, new RoutedEventArgs());
        object Copy(object item)
        {
            if (item is not MenuItem source) return new Separator();
            var copy = new MenuItem { Header = source.Header, IsEnabled = source.IsEnabled, Visibility = source.Visibility };
            if (source.Name.Length > 0) System.Windows.Automation.AutomationProperties.SetAutomationId(copy, "Viewer" + source.Name);
            if (source.HasItems) foreach (var inside in source.Items) copy.Items.Add(Copy(inside));
            else copy.Click += (_, _) => { SelectIt(); DeviceMenu_Opened(this, new RoutedEventArgs()); source.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, source)); };
            return copy;
        }
        return DeviceList.ContextMenu.Items.Cast<object>().Where(i => !ReferenceEquals(i, DesktopItem)).Select(Copy).ToList();
    }

    private void SavePin(string key, string user, string fp)
    {
        _saved.Upsert(key, user);
        foreach (var s in _saved.Items.Where(i => i.Address == key)) s.CertificateSha256 = fp;
        if (_saved.Save() is { } problem) ErrorWindow.Show(this, problem);
    }

    private async void ConnectButton_Click(object sender, RoutedEventArgs e) => await ConnectAsync();

    private void CancelButton_Click(object sender, RoutedEventArgs e) => _connectCts?.Cancel();

    private async void EmailCodeButton_Click(object sender, RoutedEventArgs e) => await ConnectAsync(emailCode: true);

    private async void SmsCodeButton_Click(object sender, RoutedEventArgs e) => await ConnectAsync(smsCode: true);

    private async void MsgCodeButton_Click(object sender, RoutedEventArgs e) => await ConnectAsync(msgCode: true);

    private async void KeyButton_Click(object sender, RoutedEventArgs e) => await ConnectAsync(securityKey: true);

    private void ForgetButton_Click(object sender, RoutedEventArgs e)
    {
        if (ServerBox.SelectedItem is not SavedServer s) return;
        _saved.Items.Remove(s);
        if (_saved.Save() is { } problem) ShowError(problem);
        // Also what the Windows browser keeps of a single sign-on there. / También lo que guarda el navegador de Windows de un inicio único allí.
        if (s.SingleSignOn is not null && ServerAddress.TryParse(s.Address, out var forgotten)) _ = SsoWindow.ForgetAsync(forgotten!);
        _ = RemoveTokenAsync(s);
        RefreshSavedList();
        ServerBox.Text = ""; UserBox.Text = ""; PasswordBox.Password = ""; RememberBox.IsChecked = false;
        ForgetButton.Visibility = Visibility.Collapsed;
    }

    /// <summary>The second-factor cookie of the last sign-in, in memory only. / La cookie del doble factor de la última entrada, solo en memoria.</summary>
    private (string Server, string User, string Cookie)? _twoFactorCookie;

    private async Task ConnectAsync(bool emailCode = false, bool smsCode = false, bool msgCode = false, bool securityKey = false)
    {
        HideError();
        if (!ServerAddress.TryParse(ServerBox.Text, out var address))
        {
            ShowError(UserError.From(new MeshClientException(MeshFailure.InvalidAddress, "conexion/iniciar-sesion/dato-invalido", "Invalid server address.")));
            ServerBox.Focus();
            return;
        }
        var user = UserBox.Text.Trim();
        var password = PasswordBox.Password;
        // No password: single sign-on. A password login always needs one. / Sin contraseña: inicio único. Entrar con contraseña siempre la necesita.
        if (password.Length == 0 && !emailCode && !smsCode && !msgCode && !securityKey && TwoFactorPanel.Visibility != Visibility.Visible) { await SignInWithSsoAsync(null); return; }
        var code = emailCode ? "**email**" : smsCode ? "**sms**" : msgCode ? "**msg**" : (TwoFactorPanel.Visibility == Visibility.Visible ? CodeBox.Text.Trim() : null);
        if (code is { Length: 0 }) code = null;
        var key = address!.ToString();
        // Reconnecting (no code asked): the "remember the second factor" cookie kept from this sign-in, if any.
        // Al reconectar (sin pedir código): la cookie de «recordar el doble factor» guardada de esta entrada, si la hay.
        var usedCookie = false;
        if (code is null && !securityKey && _twoFactorCookie is { } kept && kept.Server == key && kept.User.Equals(user, StringComparison.OrdinalIgnoreCase))
        {
            code = "cookie=" + kept.Cookie;
            usedCookie = true;
        }

        SetBusy(true);
        _connectCts = new CancellationTokenSource();
        try
        {
            var trust = new CertificateTrust(_saved.PinFor(key));
            MeshServerSession session;
            try
            {
                // A key goes through the sign-in form, as the website (the control channel takes none). / Una llave va por el formulario, como la web.
                session = securityKey
                    ? await SecurityKeys.SignInAsync(address, user, password, trust, new WindowsSecurityKey(new System.Windows.Interop.WindowInteropHelper(this).Handle), _connectCts.Token)
                    : await MeshServerSession.ConnectAsync(address, new PasswordCredentials(user, password, code), trust, _connectCts.Token);
            }
            catch (MeshClientException ex) when (ex.Failure == MeshFailure.UntrustedCertificate && ex.CertificateSha256 is not null)
            {
                var changed = trust.PinnedSha256 is not null;
                if (!CertificateWindow.Ask(this, address.Host, ex.CertificateSubject, ex.CertificateSha256, changed)) { ShowError(UserError.From(ex)); return; }
                trust = new CertificateTrust(ex.CertificateSha256);
                // Saved now, so a second-factor round trip does not ask again. / Se guarda ya, para que la vuelta del 2FA no lo vuelva a preguntar.
                _saved.Upsert(key, user);
                foreach (var s in _saved.Items.Where(i => i.Address == key)) s.CertificateSha256 = trust.PinnedSha256;
                if (_saved.Save() is { } pinProblem) ErrorWindow.Show(this, pinProblem);
                session = await MeshServerSession.ConnectAsync(address, new PasswordCredentials(user, password, code), trust, _connectCts.Token);
            }

            var saved = _saved.Upsert(key, user);
            saved.WritePassword(RememberBox.IsChecked == true ? password : null);
            if (_saved.Save() is { } problem) ErrorWindow.Show(this, problem);

            // A second factor was passed (a code or a key): its cookie, in memory only, for reconnecting without asking again.
            // Se pasó un segundo factor: su cookie, solo en memoria, para reconectar sin volver a pedirlo.
            if (securityKey || (code is { } c && !c.StartsWith("**", StringComparison.Ordinal) && !usedCookie))
                _twoFactorCookie = await session.TwoFactorCookieAsync() is { } cookie ? (key, user, cookie) : null;
            HideTwoFactor();
            await OpenSessionAsync(session);
        }
        catch (MeshClientException ex) when (usedCookie && ex.Failure is MeshFailure.TwoFactorRequired or MeshFailure.InvalidTwoFactorCode)
        {
            // The cookie no longer works (expired, or the second factor changed): ask for a code as usual.
            // La cookie ya no vale (caducó o cambió el segundo factor): se pide un código como siempre.
            _twoFactorCookie = null;
            SetBusy(false);
            await ConnectAsync();
            return;
        }
        catch (MeshClientException ex) when (ex.Failure == MeshFailure.TwoFactorRequired)
        {
            ShowTwoFactor(ex.EmailCodeAvailable, ex.EmailCodeSent, ex.SmsCodeAvailable, ex.SmsCodeSent, ex.MessagingCodeAvailable, ex.MessagingCodeSent);
        }
        catch (MeshClientException ex)
        {
            if (ex.Failure == MeshFailure.InvalidTwoFactorCode) { CodeBox.SelectAll(); CodeBox.Focus(); }
            ShowError(UserError.From(ex));
        }
        catch (OperationCanceledException) { /* the person cancelled / lo canceló la persona */ }
        finally
        {
            SetBusy(false);
            _connectCts?.Dispose();
            _connectCts = null;
        }
    }

    private void SetBusy(bool busy)
    {
        ConnectButton.IsEnabled = !busy;
        ConnectButton.Content = L.T(busy ? "Connecting" : "Connect");
        CancelButton.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        Busy.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        ServerBox.IsEnabled = UserBox.IsEnabled = PasswordBox.IsEnabled = !busy;
    }

    private void ShowTwoFactor(bool emailAvailable, bool emailSent, bool smsAvailable = false, bool smsSent = false, bool msgAvailable = false, bool msgSent = false)
    {
        _emailCodeAvailable |= emailAvailable;
        _smsCodeAvailable |= smsAvailable;
        _msgCodeAvailable |= msgAvailable;
        TwoFactorPanel.Visibility = Visibility.Visible;
        TwoFactorHelp.Text = L.T(emailSent ? "TwoFactorEmailSent" : smsSent ? "TwoFactorSmsSent" : msgSent ? "TwoFactorMsgSent"
            : _emailCodeAvailable || _smsCodeAvailable || _msgCodeAvailable ? "TwoFactorHelpAny" : "TwoFactorHelp");
        EmailCodeButton.Visibility = _emailCodeAvailable ? Visibility.Visible : Visibility.Collapsed;
        SmsCodeButton.Visibility = _smsCodeAvailable ? Visibility.Visible : Visibility.Collapsed;
        MsgCodeButton.Visibility = _msgCodeAvailable ? Visibility.Visible : Visibility.Collapsed;
        // The control channel does not say whether the account has keys: offered whenever Windows can ask for one.
        // El canal de control no dice si la cuenta tiene llaves: se ofrece siempre que Windows pueda pedir una.
        KeyButton.Visibility = WindowsSecurityKey.Available ? Visibility.Visible : Visibility.Collapsed;
        CodeBox.Text = "";
        CodeBox.Focus();
    }

    private void HideTwoFactor()
    {
        _emailCodeAvailable = false;
        _smsCodeAvailable = false;
        _msgCodeAvailable = false;
        TwoFactorPanel.Visibility = Visibility.Collapsed;
        CodeBox.Text = "";
    }

    private void ShowError(UserError error)
    {
        _shownError = error;
        ErrorText.Text = error.Message;
        ErrorAct.Text = error.ActLine;
        ErrorFooter.Text = error.Footer;
        ErrorTech.Text = error.Technical;
        ErrorPanel.Visibility = Visibility.Visible;
    }

    private void HideError() { ErrorPanel.Visibility = Visibility.Collapsed; _shownError = null; }

    private void CopyError_Click(object sender, RoutedEventArgs e)
    {
        if (_shownError is null) return;
        try { Clipboard.SetText(_shownError.CopyText); } catch (Exception) { }
    }

    // ---------------- Updates / Actualizaciones ----------------

    private static readonly System.Net.Http.HttpClient UpdateHttp = new() { Timeout = TimeSpan.FromMinutes(5) };

    private async Task CheckForUpdateAsync()
    {
        var exe = Environment.ProcessPath;
        if (exe is null) return;
        _ = SelfUpdater.CleanUpAsync(exe); // what a previous update left / lo que dejó una actualización anterior
        _ = Task.Run(() => SelfUpdater.CleanUpSetup(InstalledCopy.SetupFolder));
        InstalledCopy.SyncVersion(exe); // "Installed apps" says the version that runs / «Aplicaciones instaladas» dice la versión que corre
        var feed = UpdateChecker.FeedFromEnvironment(Environment.GetEnvironmentVariable("MESHCLIENT_UPDATE_FEED"));
        if (feed is null) return;
        try
        {
            _update = await new UpdateChecker(UpdateHttp, feed).CheckAsync(AppVersion);
        }
        catch (MeshClientException) { return; } // checking is not worth an error: next start / buscar no merece un error: al siguiente arranque
        if (_update is null) return;
        UpdateText.Text = L.F("UpdateAvailable", _update.Version.ToString(3));
        UpdateBanner.Visibility = Visibility.Visible;
    }

    private void UpdateLater_Click(object sender, RoutedEventArgs e) => UpdateBanner.Visibility = Visibility.Collapsed;

    private async void UpdateNow_Click(object sender, RoutedEventArgs e)
    {
        if (_update is not { } u || Environment.ProcessPath is not { } exe) return;
        UpdateNowButton.IsEnabled = UpdateLaterButton.IsEnabled = false;
        UpdateText.Text = L.F("UpdateDownloading", u.Version.ToString(3));
        UpdateProgress.Visibility = Visibility.Visible;
        try
        {
            // Installed for all users: the new installer replaces it (it asks for administrator) and opens it again.
            // Instalada para todos: la reemplaza el instalador nuevo (pide administrador) y la vuelve a abrir.
            if (!SelfUpdater.CanReplace(exe) && u.HasSetup && InstalledCopy.IsForAllUsers(exe))
            {
                var setup = await SelfUpdater.DownloadSetupAsync(UpdateHttp, u, InstalledCopy.SetupFolder, new Progress<double>(p => UpdateProgress.Value = p));
                // Started as the person, not elevated: the installer asks for administrator itself, so the app it opens
                // at the end (runasoriginaluser) runs as the person again.
                // Se abre como la persona, sin elevar: el instalador pide administrador él mismo, así que la app que
                // abre al final (runasoriginaluser) vuelve a correr como la persona.
                try { Process.Start(new ProcessStartInfo(setup, "/SILENT /SUPPRESSMSGBOXES /NORESTART /ALLUSERS /RELAUNCH=1") { UseShellExecute = true }); }
                catch (Win32Exception ex) // blocked by Windows or an antivirus / lo bloqueó Windows o un antivirus
                {
                    throw new MeshClientException(MeshFailure.Rejected, "actualizar/desplegar/permisos-fichero", "Windows did not let the new installer open.", ex);
                }
                // Only now, with the installer open: if it could not open, the app goes on as it was.
                // Solo ahora, con el instalador abierto: si no se pudo abrir, la app sigue como estaba.
                await CloseSessionAsync();
                Application.Current.Shutdown();
                return;
            }
            var downloaded = await SelfUpdater.DownloadAsync(UpdateHttp, u, exe, new Progress<double>(p => UpdateProgress.Value = p));
            await CloseSessionAsync();
            SelfUpdater.Swap(exe, downloaded);
            Process.Start(new ProcessStartInfo(exe) { UseShellExecute = false, WorkingDirectory = System.IO.Path.GetDirectoryName(exe)! });
            Application.Current.Shutdown();
        }
        catch (MeshClientException ex)
        {
            UpdateText.Text = L.F("UpdateAvailable", u.Version.ToString(3));
            UpdateProgress.Visibility = Visibility.Collapsed;
            UpdateNowButton.IsEnabled = UpdateLaterButton.IsEnabled = true;
            ErrorWindow.Show(this, UserError.Update(ex, u.PageUrl));
        }
    }

    // ---------------- Devices / Equipos ----------------

    private async Task OpenSessionAsync(MeshServerSession session)
    {
        // A reconnection brings a new session: the old one's mappings stop. / Una reconexión trae otra sesión: se paran las redirecciones de la anterior.
        if (_relays is not null) { await _relays.DisposeAsync(); _relays = null; }
        _session = session;
        session.DeviceChanged += (_, e) => Dispatcher.BeginInvoke(() => ApplyChange(session, e));
        session.GroupChanged += (_, e) => Dispatcher.BeginInvoke(() => ApplyGroupChange(session, e));
        // Only for whoever manages accounts or user groups, and kept right if those rights change live.
        // Solo para quien gestiona cuentas o grupos de usuarios, y al día si esos permisos cambian en vivo.
        void ShowUsersButton() => UsersButton.Visibility = session.CanManageUsers || session.CanManageUserGroups ? Visibility.Visible : Visibility.Collapsed;
        ShowUsersButton();
        session.UserChanged += (_, e) => { if (e.UserId == session.User.Id) Dispatcher.BeginInvoke(ShowUsersButton); };
        // A notification from an administrator shows at once, without taking the keyboard. / Un aviso de un administrador sale al momento.
        session.NotificationReceived += (_, n) => Dispatcher.BeginInvoke(() => Notifications.Show(this, n));
        session.Closed += (_, e) => Dispatcher.BeginInvoke(() => OnSessionLost(session, e));
        SessionTitle.Text = string.IsNullOrEmpty(session.ServerInfo.Name) ? session.Server.Host : session.ServerInfo.Name;
        // The address only when the name does not already say it. / La dirección solo si el nombre no la dice ya.
        SessionTitle.ToolTip = SessionTitle.Text == session.Server.Host ? null : session.Server.ToString();
        SessionUser.Text = session.User.Name;
        SessionUserPanel.Visibility = Visibility.Visible;
        Title = $"{SessionTitle.Text} — {L.T("AppTitle")}";
        LostBanner.Visibility = Visibility.Collapsed;
        _autoTimer?.Stop();
        _autoTries = 0;
        LoginPanel.Visibility = Visibility.Collapsed;
        DevicesPanel.Visibility = Visibility.Visible;
        SearchBox.Text = "";
        await LoadDevicesAsync();
        if (ReferenceEquals(session, _session))
        {
            _relays = new RelayManager(session);
            _relays.RestoreRemembered(_rows.Select(r => r.Device));
            var back = _relays.Rows.Count;
            if (back > 0 || _relays.NotRestored.Count > 0) ActionStatus.Text = L.F("MappingsRestored", back, _relays.NotRestored.Count);
        }
        SearchBox.Focus();
    }

    private async Task LoadDevicesAsync()
    {
        if (_session is not { } s) return;
        try
        {
            var groups = await s.GetDeviceGroupsAsync();
            var devices = await s.GetDevicesAsync();
            if (!ReferenceEquals(s, _session)) return;
            _groupNames.Clear();
            foreach (var g in groups) _groupNames[g.Id] = g.Name;
            // A reload (a device in a group just made, say) keeps what was selected: a menu opened on it acts on it.
            // Una recarga (un equipo en un grupo recién hecho, por ejemplo) conserva lo seleccionado: un menú abierto sobre él actúa sobre él.
            var selected = DeviceList.SelectedItems.OfType<DeviceRow>().Select(r => r.Id).ToHashSet();
            _rows.Clear();
            foreach (var d in devices) _rows.Add(new DeviceRow(d, GroupName(d.GroupId)));
            foreach (var row in _rows.Where(r => selected.Contains(r.Id))) DeviceList.SelectedItems.Add(row);
            UpdateCount();
        }
        catch (MeshClientException ex)
        {
            ErrorWindow.Show(this, UserError.From(ex, s.ServerInfo.Version));
        }
    }

    private string GroupName(string id) => _groupNames.TryGetValue(id, out var n) ? n : id;

    /// <summary>A group created, renamed or deleted (here or anywhere else). Deleting a group removes its devices from the server.
    /// Un grupo creado, renombrado o borrado (aquí o en otro sitio). Borrar un grupo quita sus equipos del servidor.</summary>
    private void ApplyGroupChange(MeshServerSession from, GroupChangedEventArgs e)
    {
        if (!ReferenceEquals(from, _session)) return;
        if (e.Group is { } g) _groupNames[g.Id] = g.Name; else _groupNames.Remove(e.GroupId);
        foreach (var row in _rows.Where(r => r.Device.GroupId == e.GroupId).ToList())
            if (e.Group is null) _rows.Remove(row); else row.GroupName = e.Group.Name;
        _view?.Refresh();
        UpdateCount();
    }

    // The list only moves by itself when you move through it with the keyboard. A click on a row cut at the edge, the menu
    // closing or a live change asked it to show the whole row and, as it scrolls in whole rows, it jumped several of them.
    // La lista solo se mueve sola al recorrerla con el teclado. Un clic en una fila cortada en el borde, el menú al cerrarse
    // o un cambio en vivo le pedían enseñar la fila entera y, como se desplaza por filas enteras, saltaba varias.
    private bool _byKeyboard;

    // A class handler runs on the row itself, before the list's scroller takes the request; registered once for the app.
    // Un manejador de clase corre en la propia fila, antes de que el desplazamiento de la lista atienda la petición; uno solo.
    static MainWindow() => EventManager.RegisterClassHandler(typeof(ListViewItem), RequestBringIntoViewEvent,
        new RequestBringIntoViewEventHandler((sender, e) =>
        {
            if (ItemsControl.ItemsControlFromItemContainer((DependencyObject)sender) is { } list
                && GetWindow(list) is MainWindow w && list == w.DeviceList && !w._byKeyboard) e.Handled = true;
        }));

    private void KeepListStill() => DeviceList.PreviewKeyDown += (_, _) =>
    {
        _byKeyboard = true;
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ContextIdle, () => _byKeyboard = false);
    };

    private void ApplyChange(MeshServerSession from, DeviceChangedEventArgs e)
    {
        if (!ReferenceEquals(from, _session)) return;
        var row = _rows.FirstOrDefault(r => r.Id == e.DeviceId);
        // Rows added or removed take their place by themselves; the whole list is redone only when a row's order, group or
        // filter match may have changed. / Las filas que entran o salen se colocan solas; la lista entera solo se rehace si
        // pueden cambiar el orden, el grupo o lo que casa con el filtro.
        var redo = false;
        switch (e.Kind)
        {
            case DeviceChangeKind.Removed:
                if (row is not null) _rows.Remove(row);
                break;
            case DeviceChangeKind.ConnectionChanged:
                if (row is not null) row.Device = row.Device with { Connectivity = e.Device!.Connectivity, PowerState = e.Device.PowerState };
                break;
            case DeviceChangeKind.Added:
            case DeviceChangeKind.Changed:
                if (row is null)
                {
                    // A device in a group we did not know: reload groups and devices once.
                    // Un equipo de un grupo que no conocíamos: se recargan grupos y equipos una vez.
                    if (!_groupNames.ContainsKey(e.Device!.GroupId)) { _ = LoadDevicesAsync(); return; }
                    _rows.Add(new DeviceRow(e.Device, GroupName(e.Device.GroupId)));
                }
                else
                {
                    var merged = e.Kind == DeviceChangeKind.Changed ? row.Device.WithDetails(e.Device!) : e.Device!;
                    var group = GroupName(merged.GroupId);
                    redo = merged.Name != row.Name || group != row.GroupName || _view?.Filter is not null;
                    row.Device = merged;
                    row.GroupName = group;
                }
                break;
        }
        if (redo) _view?.Refresh();
        UpdateCount();
    }

    private void UpdateCount()
    {
        CountText.Text = L.F("DevicesCount", _rows.Count, _rows.Count(r => r.IsOnline));
        EmptyText.Visibility = _rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnSessionLost(MeshServerSession from, MeshClientException reason)
    {
        if (!ReferenceEquals(from, _session)) return;
        var err = UserError.From(reason, from.ServerInfo.Version);
        LostText.Text = $"{err.Message}  {err.Footer}";
        LostBanner.Visibility = Visibility.Visible;
        ScheduleAutoReconnect();
    }

    // ---------------- Reconnecting by itself / Reconectar sola ----------------
    // As the Android app: when the channel to the server drops (network change, sleep), it signs in again by itself when
    // it can without asking anything (a password in the form; the second factor's "remember" from this sign-in), waiting
    // longer each time. Single sign-on, or a second factor it cannot answer, are left to the person's Reconnect button.
    // Como la app de Android: si se corta el canal con el servidor, vuelve a entrar sola cuando puede sin preguntar nada.

    private static readonly int[] AutoDelays = [3, 5, 10, 20, 30, 60];
    private int _autoTries;
    private System.Windows.Threading.DispatcherTimer? _autoTimer;

    private bool CanReconnectQuietly => PasswordBox.Password.Length > 0;

    private void ScheduleAutoReconnect()
    {
        _autoTimer?.Stop();
        if (!CanReconnectQuietly) return;
        var delay = AutoDelays[Math.Min(_autoTries, AutoDelays.Length - 1)];
        _autoTries++;
        LostText.Text += "  " + L.F("ReconnectingIn", delay);
        _autoTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(delay) };
        _autoTimer.Tick += async (_, _) =>
        {
            _autoTimer?.Stop();
            if (_session is { IsOpen: true }) return;
            await CloseSessionAsync();
            await ConnectAsync();
            // Not in yet and nothing asked (no second factor waiting): another try later. / Sin entrar y sin preguntas: otro intento.
            if (_session is not { IsOpen: true } && TwoFactorPanel.Visibility != Visibility.Visible) ScheduleAutoReconnectFromLogin();
        };
        _autoTimer.Start();
    }

    /// <summary>After a failed try the login form shows its error; the next try comes from there. / Tras un intento fallido, el siguiente desde el formulario.</summary>
    private void ScheduleAutoReconnectFromLogin()
    {
        if (!CanReconnectQuietly) return;
        var delay = AutoDelays[Math.Min(_autoTries, AutoDelays.Length - 1)];
        _autoTries++;
        _autoTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(delay) };
        _autoTimer.Tick += async (_, _) =>
        {
            _autoTimer?.Stop();
            if (_session is { IsOpen: true } || LoginPanel.Visibility != Visibility.Visible) return;
            await ConnectAsync();
            if (_session is not { IsOpen: true } && TwoFactorPanel.Visibility != Visibility.Visible) ScheduleAutoReconnectFromLogin();
        };
        _autoTimer.Start();
    }

    /// <summary>A tool opened on a dead channel would only fail: the banner and the reconnection instead.
    /// Una herramienta abierta sobre un canal muerto solo fallaría: en su lugar, el aviso y la reconexión.</summary>
    private bool SessionAlive()
    {
        if (_session is not { } s) return false;
        if (s.IsOpen) return true;
        if (LostBanner.Visibility != Visibility.Visible)
            OnSessionLost(s, new MeshClientException(MeshFailure.ConnectionLost, "conexion/ver-pantalla/conexion-cortada", "The connection to the server was closed."));
        return false;
    }

    private async void Reconnect_Click(object sender, RoutedEventArgs e)
    {
        _autoTimer?.Stop();
        await CloseSessionAsync();
        await ConnectAsync();
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_view is null) return;
        SearchHint.Visibility = SearchBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        var f = SearchBox.Text.Trim();
        _view.Filter = f.Length == 0 ? null : o => o is DeviceRow r && r.Matches(f);
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await LoadDevicesAsync();

    private async void Disconnect_Click(object sender, RoutedEventArgs e)
    {
        _autoTimer?.Stop();
        _twoFactorCookie = null; // signing out on purpose: the next sign-in asks again / salir a propósito: la próxima entrada vuelve a pedirlo
        await CloseSessionAsync();
        if (RememberBox.IsChecked != true) PasswordBox.Password = "";
    }

    private async Task CloseSessionAsync()
    {
        var s = _session;
        _session = null;
        await VirtualFileClipboard.ClearAsync();
        // Their tunnels belong to this session. / Sus túneles son de esta sesión.
        foreach (var w in _sessionWindows.ToList()) w.Close();
        if (_relays is not null) { await _relays.DisposeAsync(); _relays = null; }
        _rows.Clear();
        _groupNames.Clear();
        DevicesPanel.Visibility = Visibility.Collapsed;
        LoginPanel.Visibility = Visibility.Visible;
        SessionUserPanel.Visibility = Visibility.Collapsed;
        SessionUser.Text = "";
        Title = L.T("AppTitle");
        if (s is not null) await s.DisposeAsync();
    }

    private void ThemeBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ThemeBox.SelectedIndex >= 0 && (AppTheme)ThemeBox.SelectedIndex != ThemeService.Current)
            ThemeService.Apply((AppTheme)ThemeBox.SelectedIndex);
    }

    // Double click: a terminal if the device can, otherwise its page in the browser.
    // Doble clic: una terminal si el equipo puede; si no, su página en el navegador.
    private void DeviceList_MouseDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (!SessionAlive()) return;
        if (DeviceList.SelectedItem is DeviceRow { CanOpenTerminal: true }) OpenTerminal_Click(sender, e);
        else OpenInBrowser_Click(sender, e);
    }

    private void DeviceMenu_Opened(object sender, RoutedEventArgs e)
    {
        // The channel dropped: no tool on it, the banner says so and reconnects. / El canal se cayó: ninguna herramienta.
        if (!SessionAlive()) { ((ContextMenu)sender).IsOpen = false; return; }
        var row = DeviceList.SelectedItem as DeviceRow;
        TerminalItem.IsEnabled = row is { CanOpenTerminal: true };
        PowerShellItem.Visibility = row is { IsWindows: true } ? Visibility.Visible : Visibility.Collapsed;
        PowerShellItem.IsEnabled = row is { CanOpenTerminal: true };
        FilesItem.IsEnabled = row is { CanOpenFiles: true };
        DesktopItem.IsEnabled = row is { CanOpenDesktop: true };
        var relay = row is not null && _session is { } rs && rs.CanRelayThrough(row.Device);
        SshItem.IsEnabled = MapPortItem.IsEnabled = RdpItem.IsEnabled = relay;
        RdpItem.Visibility = row is { IsWindows: true } ? Visibility.Visible : Visibility.Collapsed;
        // Device actions apply to every selected device that allows them. / Las acciones valen para cada equipo elegido que las permita.
        var abilities = SelectedDevices().Select(d => _session?.AbilitiesOn(d)).OfType<DeviceAbilities>().ToList();
        WakeItem.IsEnabled = abilities.Any(a => a.Wake);
        PowerMenu.IsEnabled = abilities.Any(a => a.Power);
        SendMessageItem.IsEnabled = abilities.Any(a => a.Notify || a.MessageBox);
        RunCommandsItem.IsEnabled = abilities.Any(a => a.RunCommands);
        ChatItem.IsEnabled = row is not null && _session is { } cs && (cs.RightsOn(row.Device) & (long)MeshRights.ChatNotify) != 0 && row.Device.HasAgent;
        UpdateAgentItem.IsEnabled = _session is { } us && SelectedDevices().Any(us.CanUpdateAgent);
        MoveToGroupItem.IsEnabled = MoveTargets(SelectedDevices()).Count > 0;
        UninstallAgentItem.IsEnabled = row is not null && _session?.AbilitiesOn(row.Device) is { Uninstall: true };
        RemoveDeviceItem.IsEnabled = row is not null && _session?.AbilitiesOn(row.Device) is { Remove: true };
        ShareItem.IsEnabled = row is not null && _session is { } shs && shs.CanShare(row.Device);
        SoftwareItem.IsEnabled = row is not null && _session is { } sws && sws.CanSeeSoftware(row.Device);
        DeviceNotifyItem.IsEnabled = row is not null && _session is not null;
        ConsoleItem.IsEnabled = row is not null && _session is { } cos && cos.CanUseAgentConsole(row.Device);
        DeviceSettingsItem.IsEnabled = row is not null && _session is { } dss && dss.CanChangeDeviceSettings(row.Device);
    }

    private void Share_Click(object sender, RoutedEventArgs e) => OpenForDevice((s, row) => new SharingWindow(s, row));

    private void Software_Click(object sender, RoutedEventArgs e) => OpenForDevice((s, row) => new SoftwareWindow(s, row));

    private void Console_Click(object sender, RoutedEventArgs e) => OpenForDevice((s, row) => new AgentConsoleWindow(s, row));

    /// <summary>Icon, own ports and place on the map. / Icono, puertos propios y sitio en el mapa.</summary>
    private async void DeviceSettings_Click(object sender, RoutedEventArgs e)
    {
        if (_session is not { } s || DeviceList.SelectedItem is not DeviceRow row) return;
        if (DeviceSettingsDialog.Ask(this, row.Name, DeviceSettings.Of(row.Device), s.ServerKeepsLocations) is not { } wanted) return;
        try { await s.SaveDeviceSettingsAsync(row.Device, wanted); Status(L.F("DeviceSettingsSaved", row.Name), []); }
        catch (MeshClientException ex) { ErrorWindow.Show(this, UserError.From(ex, s.ServerInfo.Version)); }
    }

    private void OpenForDevice(Func<MeshServerSession, DeviceRow, Window> create)
    {
        if (_session is not { } s || DeviceList.SelectedItem is not DeviceRow row) return;
        var w = create(s, row);
        _sessionWindows.Add(w);
        w.Closed += (_, _) => _sessionWindows.Remove(w);
        w.Show();
    }

    /// <summary>Email or messaging notices when this device connects or disconnects. / Avisos cuando este equipo se conecta o desconecta.</summary>
    private async void DeviceNotify_Click(object sender, RoutedEventArgs e)
    {
        if (_session is not { } s || DeviceList.SelectedItem is not DeviceRow row) return;
        if (NotifyDialog.Ask(this, L.F("NotifyDeviceTitle", row.Name), s.NotifyOn(row.Device.Id)) is not { } wanted) return;
        try { await s.SetDeviceNotifyAsync(row.Device, wanted); Status(L.F("NotifySaved", row.Name), []); }
        catch (MeshClientException ex) { ErrorWindow.Show(this, UserError.From(ex, s.ServerInfo.Version)); }
    }

    /// <summary>The agent uninstalls itself and the device goes offline; it stays in MeshCentral. / El agente se desinstala; el equipo sigue en MeshCentral.</summary>
    private async void UninstallAgent_Click(object sender, RoutedEventArgs e)
    {
        if (_session is not { } s || DeviceList.SelectedItem is not DeviceRow row) return;
        if (MessageBox.Show(this, L.F("ConfirmUninstallAgent", row.Name), L.T("UninstallAgentItem"), MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        try { await s.UninstallAgentAsync(row.Device); Status(L.F("UninstallAgentSent", row.Name), []); }
        catch (MeshClientException ex) { ErrorWindow.Show(this, UserError.From(ex, s.ServerInfo.Version)); }
    }

    /// <summary>The device leaves MeshCentral; its agent, if any, stays installed. / El equipo sale de MeshCentral; el agente sigue instalado.</summary>
    private async void RemoveDevice_Click(object sender, RoutedEventArgs e)
    {
        if (_session is not { } s || DeviceList.SelectedItem is not DeviceRow row) return;
        if (MessageBox.Show(this, L.F("ConfirmRemoveDevice", row.Name), L.T("RemoveDeviceItem"), MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        try { await s.RemoveDeviceAsync(row.Device); Status(L.F("DeviceRemoved", row.Name), []); await LoadDevicesAsync(); }
        catch (MeshClientException ex) { ErrorWindow.Show(this, UserError.From(ex, s.ServerInfo.Version)); }
    }

    private void OpenTerminal_Click(object sender, RoutedEventArgs e) => OpenTerminal(TunnelProtocol.Terminal);

    private void OpenPowerShell_Click(object sender, RoutedEventArgs e) => OpenTerminal(TunnelProtocol.PowerShell);

    // The page of a device opens also when it is offline: its data, notes and history stay on the server.
    // La ficha se abre también con el equipo desconectado: sus datos, notas e historial están en el servidor.
    private void OpenDetails_Click(object sender, RoutedEventArgs e)
    {
        if (DeviceList.SelectedItem is DeviceRow row) OpenDetailsOf(row.Device.Id);
    }

    /// <summary>A device's page, from the list or the map. / La ficha de un equipo, desde la lista o el mapa.</summary>
    private void OpenDetailsOf(string deviceId)
    {
        if (_rows.FirstOrDefault(r => r.Device.Id == deviceId) is not { } row || _session is null) return;
        var w = new DeviceWindow(_session, row);
        _sessionWindows.Add(w);
        w.Closed += (_, _) => _sessionWindows.Remove(w);
        w.Show();
    }

    private void OpenDesktop_Click(object sender, RoutedEventArgs e)
    {
        if (DeviceList.SelectedItem is not DeviceRow row || _session is null || !row.CanOpenDesktop) return;
        DesktopConnection.Open(_session, row, w =>
        {
            _sessionWindows.Add(w);
            w.Closed += (_, _) => _sessionWindows.Remove(w);
        });
    }

    private void OpenFiles_Click(object sender, RoutedEventArgs e)
    {
        if (DeviceList.SelectedItem is not DeviceRow row || _session is null || !row.CanOpenFiles) return;
        var w = new FilesWindow(_session, row);
        _sessionWindows.Add(w);
        w.Closed += (_, _) => _sessionWindows.Remove(w);
        w.Show();
    }

    private void OpenTerminal(TunnelProtocol kind)
    {
        if (DeviceList.SelectedItem is not DeviceRow row || _session is null || !row.CanOpenTerminal) return;
        var w = new TerminalWindow(_session, row, kind);
        _sessionWindows.Add(w);
        w.Closed += (_, _) => _sessionWindows.Remove(w);
        w.Show();
    }

    // ---------------- Port mappings, SSH and RDP / Redirecciones, SSH y RDP ----------------

    private RelayManager? _relays;
    private PortsWindow? _portsWindow;

    private void Ports_Click(object sender, RoutedEventArgs e)
    {
        if (_session is not { } s || _relays is not { } r) return;
        OpenOnce(ref _portsWindow, () => new PortsWindow(s, r, () => _rows.Select(x => x.Device).ToList()));
    }

    private void MapPort_Click(object sender, RoutedEventArgs e)
    {
        if (DeviceList.SelectedItem is not DeviceRow row || _session is not { } s || _relays is not { } r || !s.CanRelayThrough(row.Device)) return;
        if (PortForm.Ask(this, _rows.Select(x => x.Device).Where(s.CanRelayThrough).ToList(), row.Device, s.IsLocal) is not { } asked) return;
        try
        {
            var m = r.Start(asked.Target, asked.Remember);
            ActionStatus.Text = L.F("MappingStarted", m.Local, m.Destination);
            Ports_Click(sender, e);
        }
        catch (MeshClientException ex) { ErrorWindow.Show(this, UserError.From(ex, s.ServerInfo.Version)); }
    }

    private void OpenRdp_Click(object sender, RoutedEventArgs e)
    {
        if (DeviceList.SelectedItem is not DeviceRow row || _session is not { } s || _relays is not { } r || !s.CanRelayThrough(row.Device)) return;
        try
        {
            var m = r.OpenRemoteDesktop(row.Device, port: row.Device.PortFor(3389));
            ActionStatus.Text = L.F("RdpOpened", row.Name, m.Local);
        }
        catch (MeshClientException ex) { ErrorWindow.Show(this, UserError.From(ex, s.ServerInfo.Version)); }
    }

    private void OpenSsh_Click(object sender, RoutedEventArgs e)
    {
        if (DeviceList.SelectedItem is not DeviceRow row || _session is not { } s || !s.CanRelayThrough(row.Device)) return;
        var server = s.Server.BaseUri.ToString();
        if (SshForm.Ask(this, row.Name, RelayStore.Shared.SshOf(server, row.Id), s.IsLocal(row.Device) ? row.Device.Address ?? "" : null, row.Device.PortFor(22)) is not { } asked) return;
        RelayStore.Shared.RememberSsh(new SshProfile { Server = server, NodeId = row.Id, Host = asked.Host, Port = asked.Port, User = asked.Login.User, KeyPath = asked.Login.PrivateKeyPath });
        var device = row.Device;
        TerminalWindow? w = null;
        w = new TerminalWindow(s, row, "SSH", async (cols, rows) =>
            await SshTerminal.OpenAsync(s, device.Id, device.Name, asked.Host, asked.Port, asked.Login, SshForm.Trust(w!, server, device, asked.Host, asked.Port), cols, rows));
        _sessionWindows.Add(w);
        w.Closed += (_, _) => _sessionWindows.Remove(w);
        w.Show();
    }

    private void OpenInBrowser_Click(object sender, RoutedEventArgs e)
    {
        if (DeviceList.SelectedItem is not DeviceRow row || _session is null) return;
        var url = new Uri(_session.Server.BaseUri, "?viewmode=10&gotonode=" + DeviceLinks.HexNodeId(row.Id));
        try { Process.Start(new ProcessStartInfo(url.ToString()) { UseShellExecute = true }); }
        catch (Exception ex) { ErrorWindow.Show(this, UserError.Unexpected(ex)); }
    }

    // ------------------------------------------------------------------ device actions / acciones sobre equipos

    private List<Device> SelectedDevices() => DeviceList.SelectedItems.OfType<DeviceRow>().Select(r => r.Device).ToList();

    /// <summary>The selected devices that allow an action, and the names of those left out. / Los elegidos que lo permiten y los que quedan fuera.</summary>
    private (List<Device> Can, List<string> Skipped) Split(Func<DeviceAbilities, bool> can)
    {
        var all = SelectedDevices();
        var ok = all.Where(d => _session is not null && can(_session.AbilitiesOn(d))).ToList();
        return (ok, all.Except(ok).Select(d => d.Name).ToList());
    }

    private void Status(string text, List<string> skipped) =>
        ActionStatus.Text = skipped.Count == 0 ? text : text + "   " + L.F("SkippedDevices", string.Join(", ", skipped));

    private async void Wake_Click(object sender, RoutedEventArgs e)
    {
        if (_session is not { } s) return;
        var (can, skipped) = Split(a => a.Wake);
        if (can.Count == 0) { ActionStatus.Text = L.T("NoneCanDoIt"); return; }
        try
        {
            // The server answers in English, "Used N device(s) to send wake packets": only the number is kept.
            // El servidor contesta en inglés, «Used N device(s) to send wake packets»: solo se queda el número.
            var said = await s.WakeAsync(can);
            var n = System.Text.RegularExpressions.Regex.Match(said, @"^Used (\d+) device");
            Status(n.Success ? L.F("WakeSentBy", n.Groups[1].Value) : L.F("WakeSent", said), skipped);
        }
        catch (MeshClientException ex) { ErrorWindow.Show(this, UserError.From(ex, s.ServerInfo.Version)); }
    }

    private void Restart_Click(object sender, RoutedEventArgs e) => _ = Power(PowerAction.Restart, "RestartItem");

    private void PowerOff_Click(object sender, RoutedEventArgs e) => _ = Power(PowerAction.PowerOff, "PowerOffItem");

    private void Sleep_Click(object sender, RoutedEventArgs e) => _ = Power(PowerAction.Sleep, "SleepItem");

    private async Task Power(PowerAction action, string label)
    {
        if (_session is not { } s) return;
        var (can, skipped) = Split(a => a.Power);
        if (can.Count == 0) { ActionStatus.Text = L.T("NoneCanDoIt"); return; }
        // Always asked: it cuts whoever is working on those devices. / Siempre se pregunta: corta a quien trabaje en esos equipos.
        if (MessageBox.Show(this, L.F("ConfirmPower", L.T(label), can.Count, string.Join(", ", can.Select(d => d.Name))), L.T("PowerMenu"),
                MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        try { await s.PowerAsync(can, action); Status(L.F("PowerSent", L.T(label), can.Count), skipped); }
        catch (MeshClientException ex) { ErrorWindow.Show(this, UserError.From(ex, s.ServerInfo.Version)); }
    }

    private async void SendMessage_Click(object sender, RoutedEventArgs e)
    {
        if (_session is not { } s) return;
        if (MessageDialog.Ask(this, SelectedDevices().Select(d => d.Name).ToList()) is not { } m) return;
        var (can, skipped) = Split(a => m.AsWindow ? a.MessageBox : a.Notify);
        if (can.Count == 0) { ActionStatus.Text = L.T("NoneCanDoIt"); return; }
        try
        {
            if (m.AsWindow) foreach (var d in can) await s.MessageBoxAsync(d, m.Title, m.Text, TimeSpan.FromMinutes(10));
            else await s.NotifyAsync(can, m.Title, m.Text);
            Status(L.F("MessageSent", can.Count), skipped);
        }
        catch (MeshClientException ex) { ErrorWindow.Show(this, UserError.From(ex, s.ServerInfo.Version)); }
    }

    /// <summary>A chat with the person at the device (the right-clicked one). / Un chat con la persona del equipo.</summary>
    private void Chat_Click(object sender, RoutedEventArgs e)
    {
        if (DeviceList.SelectedItem is not DeviceRow row || _session is not { } s) return;
        var w = new ChatWindow(s, row.Device);
        _sessionWindows.Add(w);
        w.Closed += (_, _) => _sessionWindows.Remove(w);
        w.Show();
    }

    /// <summary>Asks the selected agents to update and shows what each one said. / Pide actualizar y enseña lo que dijo cada agente.</summary>
    private async void UpdateAgent_Click(object sender, RoutedEventArgs e)
    {
        if (_session is not { } s) return;
        var all = SelectedDevices();
        var can = all.Where(s.CanUpdateAgent).ToList();
        var skipped = all.Except(can).Select(d => d.Name).ToList();
        if (can.Count == 0) { ActionStatus.Text = L.T("NoneCanUpdateAgent"); return; }
        if (MessageBox.Show(this, L.F("ConfirmUpdateAgent", can.Count, string.Join(", ", can.Select(d => d.Name))), L.T("UpdateAgentItem"),
                MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        try
        {
            var said = await s.UpdateAgentsAsync(can);
            Status(L.F("UpdateAgentSent", can.Count), skipped);
            // Silence is not failure: an agent that updates restarts and connects again without a word. / Callar no es fallar.
            var text = string.Join(Environment.NewLine + Environment.NewLine, can.Select(d => $"{d.Name}{Environment.NewLine}{said.GetValueOrDefault(d.Id) ?? L.T("UpdateAgentSilent")}"));
            MessageBox.Show(this, text, L.T("UpdateAgentAnswers"), MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (MeshClientException ex) { ErrorWindow.Show(this, UserError.From(ex, s.ServerInfo.Version)); }
    }

    private void RunCommands_Click(object sender, RoutedEventArgs e)
    {
        if (_session is not { } s) return;
        var (can, skipped) = Split(a => a.RunCommands);
        if (can.Count == 0) { ActionStatus.Text = L.T("NoneCanDoIt"); return; }
        var w = new CommandsWindow(s, can, skipped);
        _sessionWindows.Add(w);
        w.Closed += (_, _) => _sessionWindows.Remove(w);
        w.Show();
    }

    // ------------------------------------------------------------------ groups / grupos

    private GroupsWindow? _groupsWindow;
    private UsersWindow? _usersWindow;
    private AccountWindow? _accountWindow;

    /// <summary>Names for the server's ids, from this window's device list. / Nombres para los ids del servidor, de la lista de equipos.</summary>
    private Names NamesFor(MeshServerSession s) => new(s, id => _rows.FirstOrDefault(r => r.Device.Id == id)?.Device.Name);

    private EventsWindow? _eventsWindow;
    private ReportsWindow? _reportsWindow;
    private ServerWindow? _serverWindow;

    private ContextMenu? _serverMenu;
    private MenuItem? _recordingsItem;
    private MenuItem? _serverFilesItem;
    private RecordingsWindow? _recordingsWindow;
    private ServerFilesWindow? _serverFilesWindow;
    private MapWindow? _mapWindow;
    private MenuItem? _serverStateItem;

    /// <summary>One menu, made once: a new one on every click left old copies of its items for UI Automation to find (CI 08-11).
    /// Un solo menú, hecho una vez: uno nuevo en cada clic dejaba copias viejas de sus opciones.</summary>
    private void ServerMenu_Click(object sender, RoutedEventArgs e)
    {
        if (_session is null) return;
        if (_serverMenu is null)
        {
            _serverMenu = new ContextMenu { PlacementTarget = ServerMenuButton, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
            MenuItem Item(string key, Action<MeshServerSession> open)
            {
                var i = new MenuItem { Header = L.T(key) };
                System.Windows.Automation.AutomationProperties.SetAutomationId(i, key);
                i.Click += (_, _) => { if (_session is { } s) open(s); };
                _serverMenu.Items.Add(i);
                return i;
            }
            Item("EventsItem", s => OpenOnce(ref _eventsWindow, () => new EventsWindow(s, NamesFor(s))));
            Item("ReportsItem", s => OpenOnce(ref _reportsWindow, () => new ReportsWindow(s, NamesFor(s))));
            _serverStateItem = Item("ServerStateItem", s => OpenOnce(ref _serverWindow, () => new ServerWindow(s)));
            _recordingsItem = Item("RecordingsItem", s => OpenOnce(ref _recordingsWindow, () => new RecordingsWindow(s, NamesFor(s))));
            _serverFilesItem = Item("ServerFilesItem", s => OpenOnce(ref _serverFilesWindow, () => new ServerFilesWindow(s)));
            Item("MapItem", s => OpenOnce(ref _mapWindow, () => new MapWindow(() => _rows.Select(r => r.Device).ToList(), OpenDetailsOf)));
        }
        // Only for the administrators the server shows its state to. / Solo para los administradores a los que el servidor enseña su estado.
        _serverStateItem!.IsEnabled = _session.CanSeeServer;
        _recordingsItem!.IsEnabled = _session.CanSeeRecordings;
        _serverFilesItem!.IsEnabled = _session.CanUseServerFiles;
        _serverMenu.IsOpen = true;
    }

    /// <summary>One window of each kind per session: a second click brings it to the front. / Una ventana de cada tipo por sesión.</summary>
    private void OpenOnce<T>(ref T? field, Func<T> create) where T : Window
    {
        if (field is { IsLoaded: true }) { field.Activate(); return; }
        var w = create();
        field = w;
        _sessionWindows.Add(w);
        w.Closed += (_, _) => _sessionWindows.Remove(w);
        w.Show();
    }

    private void Users_Click(object sender, RoutedEventArgs e)
    {
        if (_session is not { } s) return;
        if (_usersWindow is { IsLoaded: true }) { _usersWindow.Activate(); return; }
        var w = _usersWindow = new UsersWindow(s, NamesFor(s));
        _sessionWindows.Add(w);
        w.Closed += (_, _) => { _sessionWindows.Remove(w); if (ReferenceEquals(_usersWindow, w)) _usersWindow = null; };
        w.Show();
    }

    private void Account_Click(object sender, RoutedEventArgs e)
    {
        if (_session is not { } s) return;
        if (_accountWindow is { IsLoaded: true }) { _accountWindow.Activate(); return; }
        var w = _accountWindow = new AccountWindow(s);
        _sessionWindows.Add(w);
        w.Closed += (_, _) => { _sessionWindows.Remove(w); if (ReferenceEquals(_accountWindow, w)) _accountWindow = null; };
        w.Show();
    }

    private AddDeviceWindow? _addDeviceWindow;

    private void AddDevice_Click(object sender, RoutedEventArgs e)
    {
        if (_session is not { } s) return;
        if (_addDeviceWindow is { IsLoaded: true }) { _addDeviceWindow.Activate(); return; }
        // The group of the chosen device, if any, comes picked. / El grupo del equipo elegido, si lo hay, viene ya puesto.
        var w = _addDeviceWindow = new AddDeviceWindow(s, SelectedDevices().FirstOrDefault()?.GroupId, () => Groups_Click(this, new RoutedEventArgs())) { Owner = this };
        _sessionWindows.Add(w);
        w.Closed += (_, _) => { _sessionWindows.Remove(w); if (ReferenceEquals(_addDeviceWindow, w)) _addDeviceWindow = null; };
        w.Show();
    }

    private void Groups_Click(object sender, RoutedEventArgs e)
    {
        if (_session is not { } s) return;
        if (_groupsWindow is { IsLoaded: true }) { _groupsWindow.Activate(); return; }
        var w = _groupsWindow = new GroupsWindow(s, id => _rows.Count(r => r.Device.GroupId == id), id => _rows.FirstOrDefault(r => r.Id == id)?.Name ?? id);
        _sessionWindows.Add(w);
        w.Closed += (_, _) => { _sessionWindows.Remove(w); if (ReferenceEquals(_groupsWindow, w)) _groupsWindow = null; };
        w.Show();
    }

    /// <summary>Groups where at least one of these devices can go. / Grupos a los que puede ir al menos uno de estos equipos.</summary>
    private List<DeviceGroup> MoveTargets(List<Device> devices) => _session is not { } s ? new()
        : s.Groups.Where(g => devices.Any(d => s.CanMove(d, g))).OrderBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase).ToList();

    private async void MoveToGroup_Click(object sender, RoutedEventArgs e)
    {
        if (_session is not { } s) return;
        var selected = SelectedDevices();
        var targets = MoveTargets(selected);
        if (targets.Count == 0) { ActionStatus.Text = L.T("NoTargetGroup"); return; }
        if (MoveDialog.Ask(this, selected.Select(d => d.Name).ToList(), targets) is not { } target) return;
        var can = selected.Where(d => s.CanMove(d, target)).ToList();
        var skipped = selected.Except(can).Select(d => d.Name).ToList();
        try { await s.MoveDevicesAsync(can, target); Status(L.F("Moved", can.Count, target.Name), skipped); }
        catch (MeshClientException ex) { ErrorWindow.Show(this, UserError.From(ex, s.ServerInfo.Version)); }
    }

    private void CopyName_Click(object sender, RoutedEventArgs e)
    {
        if (DeviceList.SelectedItem is DeviceRow row) { try { Clipboard.SetText(row.Name); } catch (Exception) { } }
    }
}
