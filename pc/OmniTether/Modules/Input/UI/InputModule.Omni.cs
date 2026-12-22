using System.Windows;
using OmniTether;

namespace MouseTether.Server.UI;

/// <summary>MouseTether как модуль OmniTether.</summary>
public partial class InputModule
{
    public event Action<string>? LogLine;
    public event Action? StateChanged;

    public string Title => "Мышь и клавиатура";
    public bool Running => _server.Running;
    public int Port => _s.Port;
    public int DiscoveryPort => _s.DiscoveryPort;

    public void Start(bool quiet) { StartServer(quiet); RefreshAll(); }
    public void Stop() { _server.Stop(); RefreshAll(); }

    public FrameworkElement TakeSettingsContent()
    {
        var c = (FrameworkElement)PageSettings.Content;
        PageSettings.Content = null;
        return c;
    }

    public void OnSettingsShown() => FillTrusted();

    public IReadOnlyList<PhoneLink> Links()
    {
        var list = new List<PhoneLink>();
        foreach (var s in _server.Sessions.Where(x => x.Ready))
        {
            bool active = s.LastInputTicks != 0 && Environment.TickCount64 - s.LastInputTicks < 3000;
            var session = s;
            list.Add(new PhoneLink(s.DeviceName, s.Remote.Address.ToString(), "input", true,
                active ? "управляет" : "подключены", () => session.Kick(), s.Linked ? s.DeviceId : ""));
        }
        return list;
    }

    public void Attach(OmniTether.Link.LinkChannel channel) => _server.Attach(channel);
    public bool HasOwnSettings => false;
    public void ShowLegacySettings(bool show)
    {
        LegacyGeneral.Visibility = Visibility.Collapsed;
        LegacySecurity.Visibility = LegacyNet.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
    }
}
