using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using MeshCentralClient.Core;
using AP = System.Windows.Automation.AutomationProperties;

namespace MeshCentralClient.App;

/// <summary>What a new device is. / Qué es el equipo nuevo.</summary>
public enum NewDevice { Windows, Linux, Android, Link }

/// <summary>
/// The ways to add a device to a group: the Windows agent, the command for Linux, BSD and macOS, the QR code for an Android
/// phone and the invitation link. All of them in the groups window; one at a time in the "Add device" window.
/// Las formas de añadir un equipo a un grupo: el agente de Windows, la orden para Linux, BSD y macOS, el código QR para un
/// móvil Android y el enlace de invitación. Todas en la ventana de grupos; de una en una en la de «Añadir equipo».
/// </summary>
public sealed class AddDevicePanel : StackPanel
{
    private readonly MeshServerSession _session;
    private readonly Func<Func<Task<string?>>, Task> _run;
    private readonly Action<string> _say;
    private DeviceGroup? _group;

    private readonly StackPanel _modeRow, _windowsPart, _linuxPart, _androidPart, _linkPart;
    private readonly ComboBox _mode = new() { MinWidth = 260 };
    private readonly ComboBox _expiry = new() { MinWidth = 120, Margin = new Thickness(8, 0, 8, 0) };
    private readonly Button _createInvite = new() { Content = L.T("CreateInvite"), MinWidth = 110 };
    private readonly TextBox _invite = new() { IsReadOnly = true, Margin = new Thickness(0, 6, 8, 0) };
    private readonly Button _copyInvite = new() { Content = L.T("CopyLink"), MinWidth = 80, Margin = new Thickness(0, 6, 0, 0), IsEnabled = false };
    private readonly ComboBox _platform = new() { MinWidth = 200, Margin = new Thickness(0, 0, 8, 0) };
    private readonly Button _download = new() { Content = L.T("DownloadAgent"), MinWidth = 110 };
    private readonly TextBox _linux = new() { IsReadOnly = true, TextWrapping = TextWrapping.Wrap, FontFamily = new FontFamily("Cascadia Mono, Consolas"), Margin = new Thickness(0, 4, 8, 0), MaxHeight = 90, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    private readonly Button _copyLinux = new() { Content = L.T("CopyLink"), MinWidth = 80, Margin = new Thickness(0, 4, 0, 0), VerticalAlignment = VerticalAlignment.Top };
    private readonly Image _qr = new() { Width = 260, Height = 260, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 8, 0, 4) };
    private readonly TextBox _android = new() { IsReadOnly = true, Margin = new Thickness(0, 6, 8, 0) };
    private readonly Button _copyAndroid = new() { Content = L.T("CopyLink"), MinWidth = 80, Margin = new Thickness(0, 6, 0, 0) };
    private readonly TextBlock _androidProblem = new() { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed, Margin = new Thickness(0, 6, 0, 0) };
    private readonly StackPanel _androidCode = new();

    private static readonly (int Hours, string Key)[] Expiries = { (1, "Expire1h"), (8, "Expire8h"), (24, "Expire1d"), (168, "Expire1w"), (720, "Expire30d") };
    private static readonly (AgentPlatform Platform, string Key, string File)[] Platforms =
        { (AgentPlatform.Windows64, "Windows64", "meshagent64"), (AgentPlatform.WindowsArm64, "WindowsArm64", "meshagentarm64"), (AgentPlatform.Windows32, "Windows32", "meshagent32") };
    private static readonly (AgentInstallMode Mode, string Key)[] Modes =
        { (AgentInstallMode.BackgroundAndInteractive, "InstallBoth"), (AgentInstallMode.BackgroundOnly, "InstallBackground"), (AgentInstallMode.InteractiveOnly, "InstallInteractive") };

    /// <param name="run">Runs a request and shows its result or its error. / Hace una petición y enseña su resultado o su error.</param>
    /// <param name="say">Writes in the window's status line. / Escribe en la línea de estado de la ventana.</param>
    public AddDevicePanel(MeshServerSession session, Func<Func<Task<string?>>, Task> run, Action<string> say)
    {
        _session = session; _run = run; _say = say;
        foreach (var (e, id) in new (FrameworkElement, string)[]
        {
            (_mode, "InstallMode"), (_expiry, "InviteExpiry"), (_createInvite, "CreateInviteButton"), (_invite, "InviteLinkBox"), (_copyInvite, "CopyInviteButton"),
            (_platform, "AgentPlatform"), (_download, "DownloadAgentButton"), (_linux, "LinuxCommandBox"), (_copyLinux, "CopyLinuxButton"),
            (_qr, "AndroidQr"), (_android, "AndroidLinkBox"), (_copyAndroid, "CopyAndroidButton"),
        }) AP.SetAutomationId(e, id);
        AP.SetName(_invite, L.T("InviteLabel"));
        AP.SetName(_linux, L.T("LinuxLabel"));
        AP.SetName(_android, L.T("AndroidLabel"));
        RenderOptions.SetBitmapScalingMode(_qr, BitmapScalingMode.HighQuality);

        foreach (var x in Expiries) _expiry.Items.Add(L.T(x.Key));
        _expiry.SelectedIndex = 2;
        foreach (var x in Platforms) _platform.Items.Add(L.T(x.Key));
        _platform.SelectedIndex = 0;
        foreach (var x in Modes) _mode.Items.Add(L.T(x.Key));
        _mode.SelectedIndex = 0;

        static StackPanel Row(params UIElement[] items) { var p = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 0) }; foreach (var i in items) p.Children.Add(i); return p; }
        static DockPanel Stretch(UIElement main, UIElement right) { var d = new DockPanel(); DockPanel.SetDock(right, Dock.Right); d.Children.Add(right); d.Children.Add(main); return d; }
        static TextBlock Label(string key) => new() { Text = L.T(key), TextWrapping = TextWrapping.Wrap };
        static StackPanel Part(params UIElement[] items) { var p = new StackPanel { Margin = new Thickness(0, 12, 0, 0) }; foreach (var i in items) p.Children.Add(i); return p; }

        _modeRow = Row(new TextBlock { Text = L.T("InstallMode"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) }, _mode);
        _linkPart = Part(Label("InviteLabel"), Row(new TextBlock { Text = L.T("InviteExpiry"), VerticalAlignment = VerticalAlignment.Center }, _expiry, _createInvite), Stretch(_invite, _copyInvite));
        _windowsPart = Part(Label("WindowsAgentLabel"), Row(_platform, _download));
        _linuxPart = Part(Label("LinuxLabel"), Stretch(_linux, _copyLinux));
        _androidCode.Children.Add(_qr);
        _androidCode.Children.Add(Stretch(_android, _copyAndroid));
        _androidCode.Children.Add(new TextBlock { Text = L.T("AndroidCareful"), TextWrapping = TextWrapping.Wrap, Opacity = 0.65, Margin = new Thickness(0, 6, 0, 0) });
        _androidPart = Part(Label("AndroidLabel"), _androidCode, _androidProblem);
        foreach (var p in new[] { _modeRow, _linkPart, _windowsPart, _linuxPart, _androidPart }) Children.Add(p);

        _createInvite.Click += async (_, _) => await CreateInvite();
        _copyInvite.Click += (_, _) => Copy(_invite.Text);
        _copyLinux.Click += (_, _) => Copy(_linux.Text);
        _copyAndroid.Click += (_, _) => Copy(_android.Text);
        _download.Click += async (_, _) => await Download();
        // A new choice makes a new link. / Otra elección hace otro enlace.
        _expiry.SelectionChanged += (_, _) => ClearInvite();
        _mode.SelectionChanged += (_, _) => ClearInvite();
    }

    /// <summary>The group the device goes to and, if only one way is wanted, which. / El grupo y, si solo se quiere una forma, cuál.</summary>
    public void Show(DeviceGroup group, NewDevice? only = null)
    {
        static Visibility If(bool shown) => shown ? Visibility.Visible : Visibility.Collapsed;
        _modeRow.Visibility = If(only is null or NewDevice.Windows or NewDevice.Link);
        _windowsPart.Visibility = If(only is null or NewDevice.Windows);
        _linuxPart.Visibility = If(only is null or NewDevice.Linux);
        _androidPart.Visibility = If(only is null or NewDevice.Android);
        _linkPart.Visibility = If(only is null or NewDevice.Link);
        if (_group?.Id != group.Id) ClearInvite();
        _group = group;
        _linux.Text = _session.LinuxInstallCommand(group);
        try
        {
            var link = _session.AndroidPairingLink(group);
            if (_android.Text != link) { _android.Text = link; _qr.Source = AuthenticatorDialog.Qr(link); }
            AP.SetName(_qr, L.F("AndroidQr", group.Name));
            _androidCode.Visibility = Visibility.Visible;
            _androidProblem.Visibility = Visibility.Collapsed;
        }
        catch (MeshClientException ex)
        {
            _androidCode.Visibility = Visibility.Collapsed;
            var e = UserError.From(ex, _session.ServerInfo.Version);
            _androidProblem.Text = $"{e.Message}\n{e.Footer}";
            _androidProblem.Visibility = Visibility.Visible;
        }
    }

    private void ClearInvite() { _invite.Text = ""; _copyInvite.IsEnabled = false; }

    private void Copy(string text)
    {
        if (text.Length == 0) return;
        try { Clipboard.SetText(text); _say(L.T("LinkCopied")); } catch (Exception) { }
    }

    private Task CreateInvite() => _run(async () =>
    {
        if (_group is not { } g) return null;
        var link = await _session.CreateInviteLinkAsync(g, Expiries[Math.Max(0, _expiry.SelectedIndex)].Hours, Modes[Math.Max(0, _mode.SelectedIndex)].Mode);
        // Another group may have been chosen meanwhile. / Mientras tanto pueden haber elegido otro grupo.
        if (_group?.Id != g.Id) return null;
        _invite.Text = link;
        _copyInvite.IsEnabled = true;
        return null;
    });

    private Task Download() => _run(async () =>
    {
        if (_group is not { } g) return null;
        var p = Platforms[Math.Max(0, _platform.SelectedIndex)];
        // The website's file name, without the characters Windows does not allow. / El nombre de la web, sin lo que Windows no admite.
        var safe = string.Concat(g.Name.Where(c => !Path.GetInvalidFileNameChars().Contains(c) && c is not ' ' and not '\''));
        var dialog = new Microsoft.Win32.SaveFileDialog { FileName = $"{p.File}-{safe}.exe", DefaultExt = ".exe", Filter = "Windows (*.exe)|*.exe" };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return null;
        var target = dialog.FileName;
        var part = target + ".part";
        _say(L.F("Downloading", Path.GetFileName(target), ""));
        long bytes;
        try
        {
            // Written aside and renamed at the end: a cut never leaves a broken agent under the real name.
            // Se escribe aparte y se renombra al final: un corte nunca deja un agente roto con el nombre bueno.
            await using (var file = File.Create(part)) bytes = await _session.DownloadAgentAsync(g, p.Platform, Modes[Math.Max(0, _mode.SelectedIndex)].Mode, file);
            File.Move(part, target, overwrite: true);
        }
        finally { try { File.Delete(part); } catch (IOException) { } }
        return L.F("AgentSaved", target, bytes / 1024);
    });
}
