using System.IO;
using System.Windows;
using System.Windows.Controls;
using MeshCentralClient.Core;
using AP = System.Windows.Automation.AutomationProperties;

namespace MeshCentralClient.App;

/// <summary>
/// "Add device" from the device list: the group, what the device is and how to add it. Only the groups this account may add
/// devices to; one of devices without an agent asks for the machine's address.
/// «Añadir equipo» desde la lista de equipos: el grupo, qué es el equipo y cómo se añade. Solo los grupos a los que esta
/// cuenta puede añadir equipos; uno de equipos sin agente pide la dirección de la máquina.
/// </summary>
public sealed class AddDeviceWindow : Window
{
    private sealed record GroupItem(DeviceGroup Group) { public override string ToString() => Group.Name; }

    private readonly MeshServerSession _session;
    private readonly ComboBox _groups = new() { MinWidth = 320, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 4, 0, 0) };
    private readonly StackPanel _choose = new(), _withAgent = new(), _withoutAgent = new() { Margin = new Thickness(0, 16, 0, 0) }, _noGroup = new();
    private readonly AddDevicePanel _panel;
    private readonly TextBlock _status = new() { Margin = new Thickness(20, 6, 20, 12), TextTrimming = TextTrimming.CharacterEllipsis, Opacity = 0.85 };
    private NewDevice _what = NewDevice.Windows;

    /// <param name="groupId">The group already chosen, if any. / El grupo ya elegido, si lo hay.</param>
    /// <param name="openGroups">Opens the groups window, to create the first one. / Abre la ventana de grupos, para crear el primero.</param>
    public AddDeviceWindow(MeshServerSession session, string? groupId, Action openGroups)
    {
        _session = session;
        _panel = new AddDevicePanel(session, Run, text => _status.Text = text);
        Title = L.T("AddDeviceTitle");
        Width = Math.Min(640, SystemParameters.WorkArea.Width); Height = Math.Min(640, SystemParameters.WorkArea.Height);
        MinWidth = Math.Min(480, Width); MinHeight = Math.Min(400, Height);
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        AP.SetAutomationId(this, "AddDeviceWindow"); AP.SetAutomationId(_groups, "AddDeviceGroup"); AP.SetAutomationId(_status, "AddDeviceStatus");
        AP.SetName(_groups, L.T("AddDeviceGroup"));

        var kinds = new WrapPanel { Margin = new Thickness(0, 4, 0, 8) };
        foreach (var (kind, text, id) in new[] { (NewDevice.Windows, "Windows", "AddWindows"), (NewDevice.Linux, L.T("AddLinux"), "AddLinux"), (NewDevice.Android, L.T("AddAndroid"), "AddAndroid"), (NewDevice.Link, L.T("AddLink"), "AddLink") })
        {
            var r = new RadioButton { Content = text, IsChecked = kind == _what, GroupName = "NewDevice", Margin = new Thickness(0, 0, 16, 0) };
            AP.SetAutomationId(r, id);
            r.Checked += (_, _) => { _what = kind; _status.Text = ""; ShowSelected(); };
            kinds.Children.Add(r);
        }
        _withAgent.Children.Add(new TextBlock { Text = L.T("AddDeviceWhat"), Margin = new Thickness(0, 16, 0, 0) });
        _withAgent.Children.Add(kinds);
        _withAgent.Children.Add(_panel);

        var local = new Button { Content = L.T("LocalAdd"), MinWidth = 140, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 8, 0, 0) };
        AP.SetAutomationId(local, "AddLocalDeviceButton");
        local.Click += async (_, _) => await Run(async () =>
        {
            if (Selected is not { } g || LocalDeviceForm.Ask(this) is not { } f) return null;
            await _session.AddLocalDeviceAsync(g, f.Name, f.Host, f.Os);
            return L.F("LocalAdded", f.Name);
        });
        _withoutAgent.Children.Add(new TextBlock { Text = L.T("AddLocalText"), TextWrapping = TextWrapping.Wrap });
        _withoutAgent.Children.Add(local);

        var toGroups = new Button { Content = L.T("GroupsButton"), MinWidth = 140, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 8, 0, 0) };
        toGroups.Click += (_, _) => openGroups();
        _noGroup.Children.Add(new TextBlock { Text = L.T("AddNoGroup"), TextWrapping = TextWrapping.Wrap });
        _noGroup.Children.Add(toGroups);

        _choose.Children.Add(new TextBlock { Text = L.T("AddDeviceGroup") });
        _choose.Children.Add(_groups);
        _choose.Children.Add(_withAgent);
        _choose.Children.Add(_withoutAgent);
        var body = new StackPanel { Margin = new Thickness(20, 16, 20, 8), Children = { _choose, _noGroup } };
        var root = new DockPanel();
        DockPanel.SetDock(_status, Dock.Bottom);
        root.Children.Add(_status);
        root.Children.Add(new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        Content = root;

        _groups.SelectionChanged += (_, _) => ShowSelected();
        // Groups made, renamed or closed to this account meanwhile. / Grupos creados, renombrados o quitados mientras tanto.
        EventHandler<GroupChangedEventArgs> live = (_, _) => Dispatcher.BeginInvoke(() => Refresh(Selected?.Id));
        session.GroupChanged += live;
        Closed += (_, _) => session.GroupChanged -= live;
        Refresh(groupId);
    }

    private DeviceGroup? Selected => (_groups.SelectedItem as GroupItem)?.Group;

    private void Refresh(string? keep)
    {
        _groups.Items.Clear();
        foreach (var g in _session.Groups.Where(g => _session.GroupAbilitiesOn(g).AddDevices || _session.CanAddLocalDevice(g)).OrderBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase))
            _groups.Items.Add(new GroupItem(g));
        _groups.SelectedItem = _groups.Items.OfType<GroupItem>().FirstOrDefault(i => i.Group.Id == keep) ?? _groups.Items.OfType<GroupItem>().FirstOrDefault();
        _choose.Visibility = _groups.Items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        _noGroup.Visibility = _groups.Items.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
        ShowSelected();
    }

    private void ShowSelected()
    {
        if (Selected is not { } g) return;
        var agent = _session.GroupAbilitiesOn(g).AddDevices;
        _withAgent.Visibility = agent ? Visibility.Visible : Visibility.Collapsed;
        _withoutAgent.Visibility = agent ? Visibility.Collapsed : Visibility.Visible;
        if (agent) _panel.Show(g, _what);
    }

    /// <summary>Runs a request; its error goes to the error window with the burburito code. / Hace una petición; su error va a la ventana de error.</summary>
    private async Task Run(Func<Task<string?>> op)
    {
        IsEnabled = false;
        try { if (await op() is { } done) _status.Text = done; }
        catch (MeshClientException ex) { ErrorWindow.Show(this, UserError.From(ex, _session.ServerInfo.Version)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { ErrorWindow.Show(this, UserError.Unexpected(ex)); }
        finally { IsEnabled = true; }
    }
}
