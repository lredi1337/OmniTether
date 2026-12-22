using System.Windows;
using OmniTether;

namespace SoundTether.Server.UI;

/// <summary>SoundTether как модуль OmniTether.</summary>
public partial class SoundModule
{
    public event Action<string>? LogLine;
    public event Action? StateChanged;

    public string Title => "Звук";
    public bool Running => _server.Running;
    public int Port => _s.Port;
    public int DiscoveryPort => _s.DiscoveryPort;

    public void Start(bool quiet) { StartServer(quiet); RefreshAll(); }
    public void Stop() { _server.Stop(); _adbTimer.Stop(); RefreshAll(); }

    public FrameworkElement TakeSettingsContent()
    {
        var c = (FrameworkElement)PageSettings.Content;
        PageSettings.Content = null;
        return c;
    }

    public void OnSettingsShown() => UpdateTrusted();

    public IReadOnlyList<PhoneLink> Links()
    {
        var list = new List<PhoneLink>();
        foreach (var s in _server.Sessions.Where(x => x.Ready))
        {
            var p = s.Params;
            var session = s;
            string addr = s.Remote.Address.ToString(), id = s.Link != null ? s.ClientId : "";
            if (p == null)
            {
                // канал OmniTether открыт под одну функцию: поток вот-вот начнётся
                if (s.Link != null) list.Add(new PhoneLink(s.DeviceName, addr, s.Link.Name, false, "включается…", null, id));
                else
                {
                    list.Add(new PhoneLink(s.DeviceName, addr, "spk", false, "выключен", null));
                    list.Add(new PhoneLink(s.DeviceName, addr, "mic", false, "выключен", null));
                }
                continue;
            }
            string ping = s.RttMs >= 0 ? $" · {s.RttMs:0} мс" : "";
            string func = p.IsSpeaker ? "spk" : "mic";
            Action off = s.Link != null ? () => session.Link!.Session.Request(func, false) : () => _server.StopStream(session);
            list.Add(new PhoneLink(s.DeviceName, addr, func, true, (p.IsSpeaker ? "звук ПК играет на телефоне" : "микрофон телефона передаёт на ПК") + ping, off, id));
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
