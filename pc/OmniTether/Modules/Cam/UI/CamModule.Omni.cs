using System.Windows;
using OmniTether;

namespace CamTether.Server.UI;

/// <summary>CamTether как модуль OmniTether.</summary>
public partial class CamModule
{
    public event Action<string>? LogLine;
    public event Action? StateChanged;

    public string Title => "Камера";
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

    public void OnSettingsShown() { FillTrusted(); UpdateCamState(); }

    public IReadOnlyList<PhoneLink> Links()
    {
        var list = new List<PhoneLink>();
        foreach (var s in _server.Sessions.Where(x => x.Ready))
        {
            bool live = s.Streaming && Environment.TickCount64 - s.Video.LastFrameTicks < 2000;
            string state = live ? (s.Id == _server.ActiveId ? "в эфире" : "снимает")
                : s.Streaming && s.Standby ? "ждёт: камеру не открыла ни одна программа"
                : s.Streaming ? "включается…" : s.StreamError ?? "на паузе";
            if (live && s.Video.Width > 0) state += $" · {s.Video.Width}×{s.Video.Height}, {s.Video.Fps:0} к/с";
            var session = s;
            list.Add(new PhoneLink(s.DeviceName, s.Remote.Address.ToString(), "cam", s.Streaming, state, () => session.Kick(), s.Linked ? s.DeviceId : ""));
        }
        return list;
    }

    public void Attach(OmniTether.Link.LinkChannel channel) => _server.Attach(channel);
    public bool HasOwnSettings => true;
    public void ShowLegacySettings(bool show) => LegacySecurity.Visibility = LegacyNet.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
}
