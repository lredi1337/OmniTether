using System.Text.Json;
using System.Text.Json.Serialization;
using CamTether.Server;

namespace OmniTether.Core;

/// <summary>
/// Общие настройки OmniTether: подключение, доверенные телефоны, запуск. Настройки звука, камеры и ввода остаются
/// у модулей в их прежних папках.
/// </summary>
public sealed class OmniSettings
{
    public bool StartWithWindows { get; set; }
    public bool MinimizeToTray { get; set; } = true;
    /// <summary>Для какой версии правила брандмауэра уже спрашивали (см. Firewall.RuleVersion).</summary>
    public int FirewallAsked { get; set; }
    /// <summary>Для какого exe спрашивали: правило привязано к пути, после переноса файла нужно новое.</summary>
    public string? FirewallPath { get; set; }
    /// <summary>Выключенные модули: sound, cam, input. Их сервер не запускается, страницы нет в меню.</summary>
    public List<string> DisabledModules { get; set; } = new();

    // ── общее подключение (OmniLink) ──

    /// <summary>Единственный порт OmniTether: TCP и UDP.</summary>
    public int Port { get; set; } = Link.LinkProto.DefaultPort;
    public string ServerId { get; set; } = "";
    public string? ServerName { get; set; }
    /// <summary>Новый телефон подключается только после подтверждения на ПК (или по QR-коду).</summary>
    public bool RequireApproval { get; set; } = true;
    /// <summary>Открыть и прежние порты для SoundTether, CamTether и MouseTether на телефоне.</summary>
    public bool LegacyApps { get; set; }
    /// <summary>Сам пробрасывать порт телефону, подключённому кабелем с отладкой по USB.</summary>
    public bool AutoAdb { get; set; }
    /// <summary>Доверенные телефоны; ключи в файле зашифрованы DPAPI.</summary>
    public List<TrustedDevice> Trusted { get; set; } = new();

    [JsonIgnore] public PairingKey Pairing { get; } = new();
    [JsonIgnore] public string EffectiveName => string.IsNullOrWhiteSpace(ServerName) ? Environment.MachineName : ServerName!;
    readonly object _lock = new();

    public string? TokenOf(string id)
    {
        lock (_lock) return Trusted.Find(x => x.Id == id)?.Token is { Length: > 0 } t ? t : null;
    }

    /// <summary>Добавить телефон и выдать ему новый ключ. Прежний ключ этого id перестаёт действовать.</summary>
    public string Trust(string id, string name)
    {
        string token = PairingKey.NewSecret(16);
        lock (_lock)
        {
            Trusted.RemoveAll(x => x.Id == id);
            Trusted.Add(new TrustedDevice { Id = id, Name = name, Token = token, LastSeen = DateTime.Now });
        }
        Save();
        return token;
    }

    public void Touch(string id, string name)
    {
        lock (_lock)
        {
            if (Trusted.Find(x => x.Id == id) is not { } t) return;
            t.Name = name; t.LastSeen = DateTime.Now;
        }
        Save();
    }

    public void Forget(string id) { lock (_lock) Trusted.RemoveAll(x => x.Id == id); Save(); }
    public TrustedDevice[] TrustedSnapshot() { lock (_lock) return Trusted.ToArray(); }

    /// <summary>Папка настроек; самопроверка подставляет свою.</summary>
    public static string Dir { get; set; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "OmniTether");
    static string FilePath => Path.Combine(Dir, "settings.json");

    public bool IsEnabled(string module) => !DisabledModules.Contains(module);

    public void SetEnabled(string module, bool on)
    {
        lock (_lock)
        {
            DisabledModules.Remove(module);
            if (!on) DisabledModules.Add(module);
        }
    }

    public static OmniSettings Load()
    {
        OmniSettings? s = null;
        if (File.Exists(FilePath))
        {
            string? text = null;
            for (int i = 0; i < 10 && text == null; i++)
            {
                try { text = File.ReadAllText(FilePath); }
                catch (IOException) { Thread.Sleep(150); } // файл занят (антивирус, резервное копирование) — подождать
                catch { break; }
            }
            if (text == null)
                // не читается — и не затираем: в файле остались сопряжения
                s = new OmniSettings { NoSave = true, LoadProblem = "Файл настроек занят или недоступен. Сопряжённые телефоны временно не узнаются — перезапустите OmniTether." };
            else if ((s = Parse(text)) == null)
            {
                try { File.Copy(FilePath, FilePath + ".bad", true); } catch { }
                try { s = Parse(File.ReadAllText(BackupPath)); } catch { }
                if (s != null) s.LoadProblem = "Файл настроек был повреждён, восстановлена его копия.";
                else s = new OmniSettings
                {
                    StartWithWindows = Autostart.Exists(),
                    LoadProblem = "Файл настроек был повреждён, поэтому телефоны нужно сопрячь заново. Прежний файл сохранён рядом: settings.json.bad.",
                };
                s.Save();
            }
        }
        s ??= new OmniSettings();
        if (s.Port is < 1024 or > 65535) s.Port = Link.LinkProto.DefaultPort;
        s.Trusted ??= new();
        s.DisabledModules ??= new();
        // id компьютера постоянный: по нему телефон находит свой ключ
        if (string.IsNullOrEmpty(s.ServerId)) { s.ServerId = Guid.NewGuid().ToString("N"); s.Save(); }
        return s;
    }

    static OmniSettings? Parse(string text)
    {
        try { return JsonSerializer.Deserialize<OmniSettings>(text); } catch { return null; }
    }

    static string BackupPath => FilePath + ".bak";

    /// <summary>Не писать файл настроек: тесты или файл не удалось прочитать.</summary>
    [JsonIgnore] public bool NoSave { get; set; }
    /// <summary>Что случилось при чтении настроек; null — всё в порядке.</summary>
    [JsonIgnore] public string? LoadProblem { get; private set; }
    /// <summary>Настройки не записались на диск. Приходит из любого потока, один раз на череду неудач.</summary>
    public event Action<string>? SaveFailed;
    bool _saveFailing;

    static void WriteDurable(string path, byte[] data)
    {
        var tmp = path + ".tmp";
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            fs.Write(data);
            fs.Flush(true); // до переименования данные должны быть на диске
        }
        File.Move(tmp, path, true);
    }

    public void Save()
    {
        if (NoSave) return;
        string? error = null;
        lock (_lock)
        {
            for (int i = 0; i < 6; i++)
            {
                try
                {
                    Directory.CreateDirectory(Dir);
                    var data = JsonSerializer.SerializeToUtf8Bytes(this, new JsonSerializerOptions { WriteIndented = true });
                    WriteDurable(FilePath, data);
                    try { WriteDurable(BackupPath, data); } catch { }
                    error = null;
                    break;
                }
                catch (Exception ex) { error = ex.Message; Thread.Sleep(50); } // файл на миг занял антивирус
            }
            if (error == null) _saveFailing = false;
            else if (_saveFailing) error = null; // уже сообщили
            else _saveFailing = true;
        }
        if (error != null) SaveFailed?.Invoke(error);
    }
}
