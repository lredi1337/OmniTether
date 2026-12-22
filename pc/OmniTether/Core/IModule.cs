using System.Windows;
using OmniTether.Link;

namespace OmniTether;

/// <summary>Одна связь телефона с функцией: «Pixel 8 — Камера — в эфире».</summary>
/// <param name="Device">Имя телефона, как он сам себя называет.</param>
/// <param name="Func">spk, mic, cam или input.</param>
/// <param name="On">Функция сейчас работает.</param>
/// <param name="State">Короткое состояние для строки на «Главной».</param>
/// <param name="TurnOff">Выключить функцию с ПК (null — нельзя).</param>
/// <param name="DeviceId">Id телефона из общего подключения; пусто — старое приложение на прежнем порту.</param>
public sealed record PhoneLink(string Device, string Address, string Func, bool On, string State, Action? TurnOff, string DeviceId = "");

/// <summary>Модуль OmniTether: бывшая отдельная программа (SoundTether, CamTether, MouseTether) со своим сервером.</summary>
public interface IModule
{
    string Title { get; }
    bool Running { get; }
    int Port { get; }
    int DiscoveryPort { get; }

    /// <summary>Строка журнала (уже с временем).</summary>
    event Action<string>? LogLine;
    /// <summary>Что-то изменилось: телефоны, сервер. Может прийти не из потока интерфейса.</summary>
    event Action? StateChanged;

    void Init();
    void Start(bool quiet);
    void Stop();
    void Shutdown();

    /// <summary>Содержимое страницы настроек модуля: OmniTether показывает его на своей странице «Настройки».</summary>
    FrameworkElement TakeSettingsContent();
    void OnSettingsShown();

    IReadOnlyList<PhoneLink> Links();

    /// <summary>Принять канал функции от телефона, который уже проверен общим подключением.</summary>
    void Attach(LinkChannel channel);

    /// <summary>Показать или спрятать настройки прежнего порта (они нужны только со старыми приложениями).</summary>
    void ShowLegacySettings(bool show);
    /// <summary>У модуля есть свои настройки и без старых приложений.</summary>
    bool HasOwnSettings { get; }
}

/// <summary>Общее для модулей: окно OmniTether и уведомления в трее.</summary>
public static class OmniHost
{
    public static Window? Window { get; set; }
    public static Action<string, bool>? Balloon { get; set; }
    /// <summary>Поддержка старых приложений: модули открывают и свои прежние порты.</summary>
    public static bool LegacyPorts { get; set; }
}

/// <summary>Замена собственного трея модуля: значок в трее теперь один — у OmniTether.</summary>
public sealed class ModuleTray : IDisposable
{
    public void Update(bool running, int devices) { }
    public void Update(bool running, int devices, bool streaming) { }
    public void SetRunning(bool running) { }
    public void ApplyTexts() { }
    public void Balloon(string text, bool error) => OmniHost.Balloon?.Invoke(text, error);
    public void Dispose() { }
}
