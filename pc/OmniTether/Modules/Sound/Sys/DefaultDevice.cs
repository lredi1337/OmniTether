using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;

namespace SoundTether.Server.Sys;

/// <summary>
/// Смена устройства вывода Windows по умолчанию.
/// Публичного API для этого нет, поэтому используется недокументированный COM-интерфейс IPolicyConfig
/// (тот же, что вызывает панель «Звук»). Работает на Windows 7–11.
/// </summary>
public static class DefaultDevice
{
    [ComImport, Guid("870af99c-171d-4f9e-af0d-e63df40c2bc9")]
    class CPolicyConfigClient { }

    [ComImport, Guid("f8679f50-850a-41cf-9c72-430f290290c8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IPolicyConfig
    {
        // порядок методов важен (vtable); неиспользуемые объявлены заглушками
        [PreserveSig] int GetMixFormat();
        [PreserveSig] int GetDeviceFormat();
        [PreserveSig] int ResetDeviceFormat();
        [PreserveSig] int SetDeviceFormat();
        [PreserveSig] int GetProcessingPeriod();
        [PreserveSig] int SetProcessingPeriod();
        [PreserveSig] int GetShareMode();
        [PreserveSig] int SetShareMode();
        [PreserveSig] int GetPropertyValue();
        [PreserveSig] int SetPropertyValue();
        [PreserveSig] int SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string deviceId, Role role);
        [PreserveSig] int SetEndpointVisibility();
    }

    /// <summary>ID текущего устройства вывода по умолчанию (роль Multimedia).</summary>
    public static string? GetDefaultRenderId()
    {
        try
        {
            using var en = new MMDeviceEnumerator();
            using var d = en.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            return d.ID;
        }
        catch { return null; }
    }

    /// <summary>Делает устройство выводом по умолчанию для ролей Console и Multimedia (связь не трогаем).</summary>
    public static bool SetDefaultRender(string deviceId)
    {
        object? obj = null;
        try
        {
            obj = new CPolicyConfigClient();
            var pc = (IPolicyConfig)obj;
            int a = pc.SetDefaultEndpoint(deviceId, Role.Console);
            int b = pc.SetDefaultEndpoint(deviceId, Role.Multimedia);
            return a >= 0 && b >= 0;
        }
        catch { return false; }
        finally { if (obj != null) Marshal.ReleaseComObject(obj); }
    }

    /// <summary>Сделать устройство (вывода или записи) устройством по умолчанию для всех ролей, включая «связь».</summary>
    public static bool SetDefaultAllRoles(string deviceId)
    {
        object? obj = null;
        try
        {
            obj = new CPolicyConfigClient();
            var pc = (IPolicyConfig)obj;
            int a = pc.SetDefaultEndpoint(deviceId, Role.Console);
            int b = pc.SetDefaultEndpoint(deviceId, Role.Multimedia);
            int c = pc.SetDefaultEndpoint(deviceId, Role.Communications);
            return a >= 0 && b >= 0 && c >= 0;
        }
        catch { return false; }
        finally { if (obj != null) Marshal.ReleaseComObject(obj); }
    }

    public static bool IsActive(string deviceId)
    {
        try
        {
            using var en = new MMDeviceEnumerator();
            using var d = en.GetDevice(deviceId);
            return d.State == DeviceState.Active;
        }
        catch { return false; }
    }
}
