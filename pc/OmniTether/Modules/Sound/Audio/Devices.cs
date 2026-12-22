using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;

namespace SoundTether.Server.Audio;

public sealed record DeviceInfo(string Id, string Name);

public static class Devices
{
    public static List<DeviceInfo> RenderDevices()
    {
        var list = new List<DeviceInfo>();
        try
        {
            using var en = new MMDeviceEnumerator();
            foreach (var d in en.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            {
                using (d) list.Add(new DeviceInfo(d.ID, d.FriendlyName));
            }
        }
        catch { }
        return list;
    }

    /// <summary>Ищет вход VB-Cable («CABLE Input (VB-Audio Virtual Cable)»).</summary>
    public static DeviceInfo? FindVbCable() =>
        RenderDevices().FirstOrDefault(d => d.Name.Contains("CABLE Input", StringComparison.OrdinalIgnoreCase))
        ?? RenderDevices().FirstOrDefault(d => d.Name.Contains("VB-Audio", StringComparison.OrdinalIgnoreCase));

    public static MMDevice? Open(MMDeviceEnumerator en, string? id)
    {
        if (!string.IsNullOrEmpty(id))
        {
            try
            {
                var d = en.GetDevice(id);
                if (d.State == DeviceState.Active) return d;
                d.Dispose();
            }
            catch { }
        }
        try { return en.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia); }
        catch { return null; }
    }
}

/// <summary>Уведомления Windows об изменении аудиоустройств.</summary>
public sealed class DeviceWatcher : IMMNotificationClient, IDisposable
{
    readonly MMDeviceEnumerator _en = new();
    public event Action? DefaultRenderChanged;
    public event Action<string>? DeviceGone;
    /// <summary>Устройство подключили или включили.</summary>
    public event Action<string>? DeviceActive;
    public event Action? DevicesChanged;

    public DeviceWatcher() => _en.RegisterEndpointNotificationCallback(this);

    public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId)
    {
        if (flow == DataFlow.Render && role == Role.Multimedia) DefaultRenderChanged?.Invoke();
    }
    public void OnDeviceStateChanged(string deviceId, DeviceState newState)
    {
        if (newState != DeviceState.Active) DeviceGone?.Invoke(deviceId);
        else DeviceActive?.Invoke(deviceId);
        DevicesChanged?.Invoke();
    }
    public void OnDeviceAdded(string pwstrDeviceId) { DeviceActive?.Invoke(pwstrDeviceId); DevicesChanged?.Invoke(); }
    public void OnDeviceRemoved(string deviceId) { DeviceGone?.Invoke(deviceId); DevicesChanged?.Invoke(); }
    public void OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key) { }

    public void Dispose()
    {
        try { _en.UnregisterEndpointNotificationCallback(this); } catch { }
        _en.Dispose();
    }
}
