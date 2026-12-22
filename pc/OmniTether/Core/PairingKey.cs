using System.Security.Cryptography;
using System.Text;

namespace OmniTether.Core;

/// <summary>Одноразовый ключ из QR-кода. Только в памяти: новый при каждом показе, сгорает при первом сопряжении.</summary>
public sealed class PairingKey
{
    readonly object _lock = new();
    string _key = "";
    long _until;

    public static string NewSecret(int bytes) => Convert.ToHexString(RandomNumberGenerator.GetBytes(bytes)).ToLowerInvariant();

    public string Begin(TimeSpan forHow)
    {
        lock (_lock) { _key = NewSecret(12); _until = Environment.TickCount64 + (long)forHow.TotalMilliseconds; return _key; }
    }

    /// <summary>Окно с кодом закрыто: ключ действует ещё не дольше grace.</summary>
    public void Shorten(TimeSpan grace) { lock (_lock) _until = Math.Min(_until, Environment.TickCount64 + (long)grace.TotalMilliseconds); }

    bool Valid => _key.Length > 0 && Environment.TickCount64 <= _until;
    public bool IsOpen { get { lock (_lock) return Valid; } }
    public string? OpenKey() { lock (_lock) return Valid ? _key : null; }

    public bool Consume(string key)
    {
        lock (_lock)
        {
            if (!Valid || !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(_key), Encoding.UTF8.GetBytes(key))) return false;
            _key = ""; _until = 0;
            return true;
        }
    }
}
