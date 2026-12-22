using System.Text.Json;

namespace SoundTether.Server;

/// <summary>Настройки сервера. Хранятся в %APPDATA%\SoundTether\settings.json.</summary>
public sealed class AppSettings
{
    public int Port { get; set; } = 59110;
    public int DiscoveryPort { get; set; } = 59111;
    public string? ServerName { get; set; }
    public string ServerId { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>ID устройства вывода для захвата (loopback). null — устройство по умолчанию.</summary>
    public string? LoopbackDeviceId { get; set; }
    /// <summary>Устройство вывода для микрофона телефона. null — автоматически (CABLE Input или устройство по умолчанию).</summary>
    public string? MicOutputDeviceId { get; set; }
    public bool MutePcWhileStreaming { get; set; }
    /// <summary>На время трансляции делать выбранный источник (LoopbackDeviceId) устройством вывода Windows по умолчанию.</summary>
    public bool SwitchDefaultWhileStreaming { get; set; }
    /// <summary>Какое устройство вернуть после трансляции (переживает сбой программы).</summary>
    public string? RestoreDefaultDeviceId { get; set; }
    /// <summary>Устройство, у которого мы выключили звук на время трансляции (переживает сбой программы).</summary>
    public string? RestoreMuteDeviceId { get; set; }
    /// <summary>То же, но устройств может быть несколько: выдернутым наушникам звук вернём, когда их подключат.</summary>
    public List<string> RestoreMuteDeviceIds { get; set; } = new();

    /// <summary>Целевой размер буфера на приёме микрофона, мс.</summary>
    public int MicBufferMs { get; set; } = 40;
    /// <summary>Усиление микрофона на ПК, дБ.</summary>
    public float MicGainDb { get; set; }

    public bool StartWithWindows { get; set; }
    public bool MinimizeToTray { get; set; } = true;
    public bool AutoStartServer { get; set; } = true;
    public bool AutoAdbReverse { get; set; }
    /// <summary>Язык интерфейса. При первом запуске — по языку Windows (русский или английский).</summary>
    public string Language { get; set; } =
        System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName is "ru" or "uk" or "be" or "kk" ? "ru" : "en";
    public bool FirewallPrompted { get; set; }
    /// <summary>Версия правила брандмауэра, о которой уже спрашивали (Firewall.RuleVersion).</summary>
    public int FirewallRuleVersion { get; set; }

    /// <summary>Спрашивать разрешение, когда подключается незнакомое устройство.</summary>
    public bool AskNewDevices { get; set; } = true;
    /// <summary>Устройства, которым разрешено подключаться без вопроса.</summary>
    public List<TrustedDevice> TrustedDevices { get; set; } = new();

    /// <summary>Не записывать на диск (тесты).</summary>
    [System.Text.Json.Serialization.JsonIgnore] public bool NoSave { get; set; }

    public string EffectiveName => string.IsNullOrWhiteSpace(ServerName) ? Environment.MachineName : ServerName!;

    static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    public static string Dir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SoundTether");
    public static string FilePath => Path.Combine(Dir, "settings.json");

    /// <summary>Папка прежней версии (программа называлась AudioRed).</summary>
    static string LegacyDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AudioRed");

    public static AppSettings Load()
    {
        MigrateLegacy();
        if (File.Exists(FilePath))
        {
            string? text = null;
            for (int i = 0; i < 10 && text == null; i++)
            {
                try { text = File.ReadAllText(FilePath); }
                catch (IOException) { Thread.Sleep(150); } // файл занят (антивирус, запись) — подождать
                catch { break; }
            }
            if (text == null) { var tmp = new AppSettings { NoSave = true }; tmp.Sanitize(); return tmp; } // не читается — и не затираем
            try
            {
                var s = JsonSerializer.Deserialize<AppSettings>(text, JsonOpts);
                if (s != null) { s.Sanitize(); return s; }
            }
            catch { }
            // битый файл — сохраняем копию для разбора и берём значения по умолчанию
            try { File.Copy(FilePath, FilePath + ".bad", true); } catch { }
        }
        // Настроек нет (или файл испорчен): автозапуск берём из реестра, чтобы не потерять его при следующем запуске.
        var d = new AppSettings { StartWithWindows = Sys.Autostart.Exists() };
        d.Save();
        return d;
    }

    /// <summary>Перенос настроек из %APPDATA%\AudioRed. Старая папка не удаляется.</summary>
    static void MigrateLegacy()
    {
        try
        {
            var old = Path.Combine(LegacyDir, "settings.json");
            if (File.Exists(FilePath) || !File.Exists(old)) return;
            var s = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(old), JsonOpts);
            if (s == null) return;
            s.FirewallPrompted = false; // правило брандмауэра привязано к пути exe, а файл переименован
            s.FirewallRuleVersion = 0;
            s.Sanitize();
            s.Save();
        }
        catch { }
    }

    readonly object _saveLock = new();

    /// <summary>Настройки не записались на диск (текст ошибки). Может прийти из любого потока.</summary>
    public event Action<string>? SaveFailed;

    public void Save()
    {
        if (NoSave) return;
        lock (_saveLock) try
        {
            Directory.CreateDirectory(Dir);
            var tmp = FilePath + ".tmp";
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(fs, this, JsonOpts);
                fs.Flush(true); // до переименования данные должны быть на диске
            }
            File.Move(tmp, FilePath, true);
        }
        catch (Exception ex) { SaveFailed?.Invoke(ex.Message); }
    }

    void Sanitize()
    {
        if (Port is < 1024 or > 65534) Port = 59110; // порт + 1 — обнаружение
        if (DiscoveryPort is < 1024 or > 65535 || DiscoveryPort == Port) DiscoveryPort = Port + 1;
        MicBufferMs = Math.Clamp(MicBufferMs, 10, 500);
        MicGainDb = Math.Clamp(MicGainDb, -20f, 30f);
        if (string.IsNullOrEmpty(ServerId)) ServerId = Guid.NewGuid().ToString("N");
        if (Language != "ru" && Language != "en") Language = "ru";
        TrustedDevices ??= new();
        RestoreMuteDeviceIds ??= new();
        // Записи без ключа (их создавала предварительная сборка до 1.1.0) пускали по одному id телефона — больше не используются.
        TrustedDevices.RemoveAll(d => string.IsNullOrEmpty(d.ClientId) || string.IsNullOrEmpty(d.TokenHash));
    }

    // ── Доверенные устройства (вызываются из сетевых потоков и из интерфейса) ──

    public TrustedDevice? FindTrusted(string clientId)
    {
        lock (_saveLock) return TrustedDevices.FirstOrDefault(d => d.ClientId == clientId);
    }

    [System.Text.Json.Serialization.JsonIgnore] public int TrustedCount { get { lock (_saveLock) return TrustedDevices.Count; } }

    /// <summary>Запомнить устройство. tokenHash — ключ проверки (SHA-256 выданного ему ключа доступа, hex).</summary>
    public void Trust(string clientId, string name, string tokenHash)
    {
        lock (_saveLock)
        {
            TrustedDevices.RemoveAll(d => d.ClientId == clientId);
            TrustedDevices.Add(new TrustedDevice { ClientId = clientId, Name = name, TokenHash = tokenHash, Added = DateTime.Now });
        }
        Save();
    }

    public void ForgetAllDevices()
    {
        lock (_saveLock) TrustedDevices.Clear();
        Save();
    }
}

public sealed class TrustedDevice
{
    public string ClientId { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>SHA-256 ключа, выданного телефону при разрешении (hex). Им же проверяется доказательство ключа (HMAC).</summary>
    public string? TokenHash { get; set; }
    public DateTime Added { get; set; }
}
