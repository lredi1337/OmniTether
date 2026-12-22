using System.Security.Cryptography;
using System.Text.Json;

namespace MouseTether.Server;

/// <summary>Доверенный телефон: ему не нужно подтверждение при подключении.</summary>
public sealed class TrustedDevice
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Token { get; set; } = "";
    public DateTime LastSeen { get; set; }
}

/// <summary>Настройки. Хранятся в %APPDATA%\MouseTether\settings.json.</summary>
public sealed class AppSettings
{
    public int Port { get; set; } = 59120;
    public int DiscoveryPort { get; set; } = 59121;
    public string? ServerName { get; set; }
    public string ServerId { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>Новое устройство подключается только после подтверждения на ПК (или по QR-коду).</summary>
    public bool RequireApproval { get; set; } = true;
    /// <summary>
    /// Секрет в QR-коде: телефон, отсканировавший его, сразу становится доверенным. Одноразовый и только в памяти:
    /// новый при каждом показе QR (<see cref="BeginPairing"/>), в файл не пишется.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore] public string PairKey { get; set; } = NewSecret(12);
    public List<TrustedDevice> Trusted { get; set; } = new();

    public bool StartWithWindows { get; set; }
    public bool MinimizeToTray { get; set; } = true;
    public bool AutoStartServer { get; set; } = true;
    public bool FirewallPrompted { get; set; }

    [System.Text.Json.Serialization.JsonIgnore] public bool NoSave { get; set; }

    /// <summary>
    /// Ключ из QR-кода одноразовый: новый при каждом показе QR, действует 10 минут (и минуту после закрытия окна
    /// с кодом) и сгорает после первого сопряжения. Сфотографированный или подсмотренный QR потом не открывает доступ.
    /// </summary>
    long _pairValidUntil;

    /// <summary>Новый ключ для QR-кода и окно сопряжения на <paramref name="forHow"/>. Прежний ключ перестаёт действовать.</summary>
    public string BeginPairing(TimeSpan forHow)
    {
        lock (_lock)
        {
            PairKey = NewSecret(12);
            _pairValidUntil = Environment.TickCount64 + (long)forHow.TotalMilliseconds;
            return PairKey;
        }
    }

    /// <summary>Окно с QR-кодом закрыто: ключ действует ещё не дольше <paramref name="grace"/> (телефон мог не успеть подключиться).</summary>
    public void ShortenPairing(TimeSpan grace)
    {
        lock (_lock) _pairValidUntil = Math.Min(_pairValidUntil, Environment.TickCount64 + (long)grace.TotalMilliseconds);
    }

    /// <summary>Закрыть окно сопряжения и сменить ключ: старые QR-коды больше не действуют.</summary>
    public void RevokePairKey()
    {
        lock (_lock) { PairKey = NewSecret(12); _pairValidUntil = 0; }
    }

    /// <summary>
    /// Сопряжение по ключу <paramref name="key"/> прошло: ключ сгорает (второй телефон по тому же QR не войдёт).
    /// false — ключ уже использован или окно закрылось, пока шла проверка: сопряжение не засчитывается.
    /// </summary>
    public bool ConsumePairKey(string key)
    {
        lock (_lock)
        {
            if (Environment.TickCount64 > _pairValidUntil || !CryptographicOperations.FixedTimeEquals(
                    System.Text.Encoding.UTF8.GetBytes(PairKey), System.Text.Encoding.UTF8.GetBytes(key))) return false;
            PairKey = NewSecret(12);
            _pairValidUntil = 0;
            return true;
        }
    }

    [System.Text.Json.Serialization.JsonIgnore]
    public string EffectiveName => string.IsNullOrWhiteSpace(ServerName) ? Environment.MachineName : ServerName!;

    static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };
    readonly object _lock = new();

    public static string Dir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MouseTether");
    public static string FilePath => Path.Combine(Dir, "settings.json");

    public static string NewSecret(int bytes) => Convert.ToHexString(RandomNumberGenerator.GetBytes(bytes)).ToLowerInvariant();

    public static AppSettings Load()
    {
        if (File.Exists(FilePath))
        {
            string? text = null;
            for (int i = 0; i < 5 && text == null; i++)
            {
                try { text = File.ReadAllText(FilePath); }
                catch (IOException) { Thread.Sleep(100); } // файл занят (антивирус, запись) — подождать
                catch { break; }
            }
            if (text == null) return new AppSettings { NoSave = true }; // не читается — и не затираем
            try
            {
                var s = JsonSerializer.Deserialize<AppSettings>(text, JsonOpts);
                if (s != null) { s.Sanitize(); return s; }
            }
            catch { }
            // повреждён: сохраняем копию, чтобы доверенные телефоны можно было восстановить
            try { File.Copy(FilePath, FilePath + ".bad", true); } catch { }
        }
        var d = new AppSettings();
        d.Save();
        return d;
    }

    /// <summary>Настройки не записались на диск (текст ошибки). Может прийти из любого потока.</summary>
    public event Action<string>? SaveFailed;

    public void Save()
    {
        if (NoSave) return;
        lock (_lock)
        {
            try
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
    }

    void Sanitize()
    {
        if (Port is < 1024 or > 65534) Port = 59120;
        if (DiscoveryPort is < 1024 or > 65535 || DiscoveryPort == Port) DiscoveryPort = Port + 1;
        if (string.IsNullOrEmpty(ServerId)) ServerId = Guid.NewGuid().ToString("N");
        if (string.IsNullOrEmpty(PairKey) || PairKey.Length < 16) PairKey = NewSecret(12);
        Trusted ??= new();
        Trusted.RemoveAll(t => string.IsNullOrEmpty(t.Id) || string.IsNullOrEmpty(t.Token));
    }

    // ── доверенные устройства (вызываются из сетевых потоков) ──

    /// <summary>Ключ из QR-кода, если окно сопряжения открыто (иначе null). В протоколе v2 сам ключ не передаётся — из него выводятся ключи сессии.</summary>
    public string? OpenPairKey()
    {
        lock (_lock) return Environment.TickCount64 > _pairValidUntil ? null : PairKey;
    }

    public bool IsPairWindowOpen { get { lock (_lock) return Environment.TickCount64 <= _pairValidUntil; } }

    /// <summary>Токен доверенного устройства (секрет для входа по запросу-ответу) или null.</summary>
    public string? TokenOf(string id)
    {
        lock (_lock) return Trusted.Find(x => x.Id == id)?.Token;
    }

    public bool IsTrusted(string id, string? token)
    {
        if (string.IsNullOrEmpty(token)) return false;
        lock (_lock)
        {
            var t = Trusted.Find(x => x.Id == id);
            return t != null && CryptographicOperations.FixedTimeEquals(
                System.Text.Encoding.UTF8.GetBytes(t.Token), System.Text.Encoding.UTF8.GetBytes(token));
        }
    }

    /// <summary>
    /// Добавляет устройство и выдаёт ему новый токен. Старый токен этого id перестаёт действовать:
    /// иначе тот, кто подделал id чужого телефона и получил разрешение, узнал бы его токен.
    /// </summary>
    public string Trust(string id, string name)
    {
        string token;
        lock (_lock)
        {
            var t = Trusted.Find(x => x.Id == id);
            if (t == null) { t = new TrustedDevice { Id = id }; Trusted.Add(t); }
            t.Token = NewSecret(16);
            t.Name = name;
            t.LastSeen = DateTime.Now;
            token = t.Token;
        }
        Save();
        return token;
    }

    public void Touch(string id, string name)
    {
        lock (_lock)
        {
            var t = Trusted.Find(x => x.Id == id);
            if (t == null) return;
            t.Name = name;
            t.LastSeen = DateTime.Now;
        }
        Save();
    }

    public void Forget(string id)
    {
        lock (_lock) Trusted.RemoveAll(x => x.Id == id);
        Save();
    }

    public TrustedDevice[] TrustedSnapshot() { lock (_lock) return Trusted.ToArray(); }
}
