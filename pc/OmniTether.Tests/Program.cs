using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using CamTether.Server.Net;
using MouseTether.Server.Input;
using OmniTether.Core;
using OmniTether.Link;

// перерисовать значок программы: dotnet run --project pc\OmniTether.Tests -- --icon pc\OmniTether\app.ico
if (args.Length == 2 && args[0] == "--icon") { OmniTether.UI.OmniIcon.SaveIco(args[1]); return 0; }

Console.OutputEncoding = Encoding.UTF8;
int failed = 0;
void Check(string name, bool ok, string extra = "") { Console.WriteLine($"{(ok ? "  ok  " : " FAIL ")} {name}{(extra.Length > 0 ? " — " + extra : "")}"); if (!ok) failed++; }
async Task<bool> Until(Func<bool> f, int ms = 2500) { for (int i = 0; i < ms / 20; i++) { if (f()) return true; await Task.Delay(20); } return f(); }

Console.WriteLine("Векторы (те же в LinkCryptoTest на Android)");
{
    string Hex(byte[] b) => Convert.ToHexString(b).ToLowerInvariant();
    var dh = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();
    var epk = Enumerable.Range(0, 65).Select(i => (byte)(i * 3)).ToArray();
    var nc = Enumerable.Range(0, 32).Select(i => (byte)(200 - i)).ToArray();
    var key = Enumerable.Range(0, 32).Select(i => (byte)i).ToArray();
    var th = Handshake.Transcript(Encoding.UTF8.GetBytes("{\"t\":\"hello\"}"), Encoding.UTF8.GetBytes("{\"t\":\"challenge\"}"), epk, nc);
    var pair = LinkCrypto.Derive(dh, "pair", "0123456789abcdef01234567", th);
    Check("ключи рукопожатия", Hex(pair.C2S) == "3234db05f1ed8d1614e2d68c14ccc1047bb464c451431ca0f71f193a0b41a6fc"
        && Hex(pair.Chan) == "d8f52b8a34e6825e31f7dd28222c41339ba861b66c367a5e7f019decfbdb1009"
        && Hex(pair.Proof) == "a8b6b85580af655f61e595768dc21e5a2c13b151bebb0cadfd75b3198f4a9da6" && pair.Sas == "405 734");
    var ck = LinkCrypto.DeriveChannel(key, "spk", key[..16], Enumerable.Range(100, 16).Select(i => (byte)i).ToArray());
    Check("ключи канала", Hex(ck.C2S) == "bcec8f82a76ff581d99d177f4861a7c0a17951c459ddefc16c6000ea4d23c3d1"
        && Hex(ck.UdpS2C) == "0e817f210eee8becb30eb9acf2b631765be3f2be2ff84e696a65283dd7251625");
    Check("датаграмма", Hex(new DatagramCipher(key, 7).Seal(Encoding.UTF8.GetBytes("abc"))!) == "d7000000070000000174b4dc96ce21895a801f8c1a6b5ffa85d93f5f");
}

// порт нужен свободный и для TCP, и для UDP, на всех адресах
int port = 0;
while (port == 0)
{
    using var tcp = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { ExclusiveAddressUse = true };
    using var udp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { ExclusiveAddressUse = true };
    tcp.Bind(new IPEndPoint(IPAddress.Any, 0));
    try { udp.Bind(tcp.LocalEndPoint!); port = ((IPEndPoint)tcp.LocalEndPoint!).Port; } catch (SocketException) { }
}

if (Array.IndexOf(args, "--rust") is >= 0 and var ri && ri + 1 < args.Length)
{
    await RustServer.Run(args[ri + 1], port, args.Contains("-v"), (name, ok, extra) => Check(name, ok, extra));
    Console.WriteLine(failed == 0 ? "\nВсё прошло" : $"\nОшибок: {failed}");
    return failed;
}

var st = new OmniSettings { NoSave = true, ServerId = "test-pc", ServerName = "ТЕСТ", Port = port };
var sink = new FakeSink();
var input = new MouseTether.Server.Net.InputServer(new MouseTether.Server.AppSettings { NoSave = true }, sink);
var cam = new CamServer(new CamTether.Server.AppSettings { NoSave = true });
var sound = new SoundTether.Server.Net.AudioServer(new SoundTether.Server.AppSettings { NoSave = true });
using var server = new LinkServer(st);
bool camOn = true, approve = true;
string askedCode = "";
server.ApprovalHandler = s => { askedCode = s.PairCode ?? ""; return Task.FromResult(approve); };
server.ChannelAvailable = ch => ch != "cam" || camOn;
server.ChannelOpened = ch => { if (ch.Name == "input") input.Attach(ch); else if (ch.Name == "cam") cam.Attach(ch); else sound.Attach(ch); };
server.Log += s => { if (args.Contains("-v")) Console.WriteLine("        " + s); };
sound.Log += s => { if (args.Contains("-v")) Console.WriteLine("        " + s); };
input.Start(); cam.Start(); sound.Start(); server.Start();

Console.WriteLine("Обнаружение");
using (var u = new UdpClient(0))
{
    var q = Encoding.ASCII.GetBytes("OMNITETHER_DISCOVER 1");
    u.Send(q, q.Length, new IPEndPoint(IPAddress.Loopback, port));
    using var t = new CancellationTokenSource(2000);
    var o = JsonNode.Parse((await u.ReceiveAsync(t.Token)).Buffer)!;
    Check("ответ на UDP-запрос", (string?)o["id"] == "test-pc" && (int?)o["port"] == port);
}
using (var t = new TcpClient())
{
    t.Connect(IPAddress.Loopback, port);
    t.GetStream().Write(Proto.MakeJsonFrame(new JsonObject { ["t"] = "who" }));
    t.ReceiveTimeout = 2000;
    var b = new byte[1024]; int n = t.GetStream().Read(b);
    Check("ответ на who по TCP (USB)", n > 3 && Encoding.UTF8.GetString(b, 3, n - 3).Contains("test-pc"));
}

Console.WriteLine("Сопряжение");
string token;
using (var p = new TestPhone(port, "phone-1"))
{
    var r = await p.Connect("new", null);
    if ((string?)r["t"] == "pending") r = await p.Read();
    Check("новый телефон после разрешения", (string?)r["t"] == "welcome" && p.Token != null);
    Check("код сверки одинаковый", p.Sas == askedCode && p.Sas.Length == 7, p.Sas);
    token = p.Token!;
}
using (var p = new TestPhone(port, "phone-1")) Check("вход по ключу", (string?)(await p.Connect("token", token))["t"] == "welcome");
using (var p = new TestPhone(port, "phone-1")) Check("чужой ключ отвергнут", (string?)(await p.Connect("token", "0123"))["code"] == "auth");
using (var p = new TestPhone(port, "phone-9")) Check("чужой id с верным ключом отвергнут", (string?)(await p.Connect("token", token))["code"] == "auth");
using (var p = new TestPhone(port, "phone-1")) Check("подменённое обязательство отвергнуто", (string?)(await p.Connect("token", token, badCommit: true))["code"] == "auth");
using (var p = new TestPhone(port, "phone-2")) Check("QR-ключ при закрытом окне отвергнут", (string?)(await p.Connect("pair", "x"))["code"] == "auth");
string qr = st.Pairing.Begin(TimeSpan.FromMinutes(1));
using (var p = new TestPhone(port, "phone-2")) Check("сопряжение по QR-коду", (string?)(await p.Connect("pair", qr))["t"] == "welcome" && st.TokenOf("phone-2") != null);
using (var p = new TestPhone(port, "phone-3")) Check("QR-ключ одноразовый", (string?)(await p.Connect("pair", qr))["code"] == "auth" && st.TokenOf("phone-3") == null);

Console.WriteLine("Каналы");
using var phone = new TestPhone(port, "phone-1");
await phone.Connect("token", token);
Check("чужая сессия отвергнута", (await phone.Attach("input", sid: new string('0', 32))).error == "session");
Check("неверная подпись отвергнута", (await phone.Attach("input", chan: new byte[32])).error == "session");
camOn = false;
Check("выключенная функция", (await phone.Attach("cam")).error == "off");
camOn = true;

var (inp, _) = await phone.Attach("input");
Check("канал ввода открыт", inp != null && (string?)(await inp.ReadJson("welcome"))["t"] == "welcome");
byte[] Motion(byte type, float a, float b) { var m = new byte[9]; m[0] = type; BinaryPrimitives.WriteSingleBigEndian(m.AsSpan(1), a); BinaryPrimitives.WriteSingleBigEndian(m.AsSpan(5), b); return m; }
var pkt = inp!.Datagram(Motion(1, 10, 5));
Check("движение мыши по UDP", await Until(() => sink.X == 10 && sink.Y == 5), $"{sink.X},{sink.Y}");
inp.SendUdpRaw(pkt); await Task.Delay(200);
Check("повтор датаграммы отброшен", sink.X == 10);
pkt = inp.Datagram(Motion(1, 1, 0)); await Until(() => sink.X == 11);
var bad = (byte[])pkt.Clone(); bad[8]++; bad[12] ^= 1; inp.SendUdpRaw(bad); await Task.Delay(200);
Check("подделанная датаграмма отброшена", sink.X == 11, sink.X.ToString());
inp.SendFrame(2, Motion(1, 4, 0));
Check("движение по TCP (USB)", await Until(() => sink.X == 15));
inp.SendJson(new JsonObject { ["t"] = "text", ["s"] = "Привет" });
Check("текст", await Until(() => sink.Typed == "Привет"), sink.Typed);
inp.SendJson(new JsonObject { ["t"] = "btn", ["b"] = "left", ["a"] = "down" });
await Until(() => sink.Held == 1);
var replay = await phone.Attach("input", replay: phone.LastAttach);
Check("повтор attach отвергнут", replay.error == "session");

var (cm, _) = await phone.Attach("cam");
Check("канал камеры открыт", cm != null && (string?)(await cm.ReadJson("welcome"))["t"] == "welcome");
cm!.SendJson(new JsonObject { ["t"] = "stream", ["on"] = true, ["w"] = 1280, ["h"] = 720, ["fps"] = 30, ["cam"] = "back" });
cm.SendFrame(4, Proto.VideoChunk(1, 7, 0, new byte[65535 - 13])); // самая большая часть кадра не влезает в одну запись шифрования
cm.SendJson(new JsonObject { ["t"] = "ping", ["ts"] = 1 });
Check("камера: состояние и большой кадр", (string?)(await cm.ReadJson("pong"))["t"] == "pong" && cam.Sessions.Any(s => s.Streaming && s.StreamWidth == 1280 && s.DeviceId == "phone-1"));

// на серверах сборки нет звуковых устройств: -- --no-audio
bool audio = !args.Contains("--no-audio");
if (!audio) Console.WriteLine("  --   динамик пропущен (--no-audio)");
foreach (bool udp in audio ? new[] { true, false } : Array.Empty<bool>())
{
    var (spk, _) = await phone.Attach("spk");
    var w = await spk!.ReadJson("welcome");
    uint session = (uint)w["session"]!.GetValue<long>();
    var hello = new byte[16]; hello[0] = 0xA7; hello[1] = 2; BinaryPrimitives.WriteUInt32BigEndian(hello.AsSpan(4), session);
    spk.Datagram(hello);
    spk.SendJson(new JsonObject { ["t"] = "start", ["mode"] = "speaker", ["codec"] = "opus", ["bitrate"] = 96000, ["frameMs"] = 10, ["channels"] = 2, ["transport"] = udp ? "udp" : "tcp" });
    Check($"динамик запущен ({(udp ? "UDP" : "TCP")})", (string?)(await spk.ReadJson("started"))["mode"] == "speaker");
    byte[]? a = null;
    if (udp) a = await spk.ReceiveDatagram(4000);
    else try { while (a == null) { var (k, d) = await spk.Read(4000); if (k == 2) a = d; } } catch (OperationCanceledException) { }
    Check($"звук ПК пришёл зашифрованным ({(udp ? "UDP" : "TCP")})", a is { Length: > 16 } && a[0] == 0xA7 && a[1] == 1 && BinaryPrimitives.ReadUInt32BigEndian(a.AsSpan(4)) == session, $"{a?.Length} байт");
    spk.Dispose();
    Check("динамик остановился с каналом", await Until(() => !sound.Sessions.Any()));
}

Console.WriteLine("Включение с компьютера");
var sess = server.Sessions.First(s => s.Ready && s.DeviceId == "phone-1");
phone.Send(new JsonObject { ["t"] = "state", ["fg"] = true, ["allow"] = true, ["on"] = new JsonArray("mouse"), ["hidden"] = new JsonArray("cam") });
Check("состояние телефона", await Until(() => sess.Foreground && sess.AllowRemote && sess.IsOn("input") && sess.IsHidden("cam") && !sess.IsOn("mic")));
sess.Request("mic", true);
var set = await phone.Read();
Check("просьба включить микрофон", (string?)set["t"] == "set" && (string?)set["fn"] == "mic" && (bool?)set["on"] == true && sess.AskText("mic") != null);
phone.Send(new JsonObject { ["t"] = "res", ["fn"] = "mic", ["ok"] = false, ["why"] = "bg" });
Check("отказ телефона виден", await Until(() => sess.AskText("mic")?.Contains("откройте") == true));
phone.Send(new JsonObject { ["t"] = "state", ["fg"] = true, ["allow"] = true, ["on"] = new JsonArray("mic"), ["hidden"] = new JsonArray() });
Check("после включения пояснение убрано", await Until(() => sess.IsOn("mic") && sess.AskText("mic") == null));

server.AnnounceAvailable();
Check("телефон узнаёт, что функция снова доступна", (string?)(await phone.Read())["t"] == "avail");

Console.WriteLine("Обрывы");
using (var again = new TestPhone(port, "phone-1"))
{
    await again.Connect("token", token);
    Check("новая сессия заменила старую", (string?)(await phone.Read())["code"] == "replaced");
    Check("каналы старой сессии закрыты", await Until(() => !input.Sessions.Any() && !cam.Sessions.Any()));
    Check("зажатая кнопка мыши отпущена", sink.Held == 0);
    again.SendRaw(Proto.MakeFrame(3, new byte[40]));
    Check("подделанный кадр рвёт соединение", again.ClosedByServer());
}
approve = false;
using (var p = new TestPhone(port, "phone-5"))
{
    var r = await p.Connect("new", null);
    if ((string?)r["t"] == "pending") r = await p.Read();
    Check("запрет на ПК", (string?)r["code"] == "denied" && st.TokenOf("phone-5") == null);
}
using (var p = new TestPhone(port, "phone-5")) Check("повторный запрос сразу после отказа отклонён без окна", (string?)(await p.Connect("new", null))["code"] == "denied");

await Task.Delay(400);
using (var late = new TestPhone(port, "phone-1"))
using (var quick = new TestPhone(port, "phone-1"))
{
    var r = await late.Connect("token", token, beforeAuth: async () => await quick.Connect("token", token));
    Check("запоздавший вход не вытесняет новый", (string?)r["code"] == "replaced" && server.Sessions.Count(s => s.Ready && s.DeviceId == "phone-1") == 1);
    var bye = Task.Run(async () => { try { return (string?)(await quick.Read())["t"]; } catch { return "обрыв"; } });
    server.Stop();
    Check("при остановке ПК прощается", await bye == "bye");
}

Console.WriteLine("Отмена на телефоне");
{
    var st2 = new OmniSettings { NoSave = true, ServerId = "test-pc2", Port = port };
    using var srv = new LinkServer(st2);
    int windows = 0;
    srv.ApprovalHandler = async s => { windows++; while (srv.Sessions.Contains(s)) await Task.Delay(20); return false; }; // окно закрывается вместе со связью
    srv.Start();
    var answers = new List<string?>();
    for (int i = 0; i < 4; i++)
    {
        using (var p = new TestPhone(port, "phone-7")) { var r = await p.Connect("new", null); answers.Add((string?)r["t"] == "error" ? (string?)r["code"] : (string?)r["t"]); }
        await Task.Delay(300);
    }
    Check("после отмены можно попробовать снова", answers.Take(3).All(a => a == "pending") && windows >= 3, string.Join(", ", answers));
    Check("бесконечно окнами не засыпать", answers[3] == "denied");
    srv.Stop();
}

Console.WriteLine("Настройки");
{
    string dir = Path.Combine(Path.GetTempPath(), "omnitether-test-" + Guid.NewGuid().ToString("N")), file = Path.Combine(dir, "settings.json");
    OmniSettings.Dir = dir;
    var a = OmniSettings.Load();
    string key = a.Trust("p", "Телефон");
    Check("сохранились и прочитались", OmniSettings.Load().TokenOf("p") == key && a.LoadProblem == null);
    File.WriteAllText(file, "{ \"Port\": 59");
    var b = OmniSettings.Load();
    Check("повреждённый файл восстановлен из копии", b.TokenOf("p") == key && b.ServerId == a.ServerId && b.LoadProblem != null && File.Exists(file + ".bad"));
    using (File.Open(file, FileMode.Open, FileAccess.Read, FileShare.None))
    {
        var c = OmniSettings.Load();
        c.Trust("x", "x");
        Check("занятый файл не затирается", c.NoSave && c.LoadProblem != null);
    }
    Check("сопряжения остались", OmniSettings.Load().TokenOf("p") == key);
    string? failure = null;
    a.SaveFailed += e => failure = e;
    using (File.Open(file, FileMode.Open, FileAccess.Read, FileShare.None)) a.Save();
    Check("о неудачном сохранении сообщается", failure != null);
    Directory.Delete(dir, true);
}

Console.WriteLine("Старые приложения и обновления");
{
    var m = new MouseTether.Server.AppSettings { NoSave = true };
    Check("мышь: без показа QR ключа нет", m.OpenPairKey() == null);
    string k1 = m.BeginPairing(TimeSpan.FromMinutes(1));
    Check("мышь: чужой ключ не принят", !m.ConsumePairKey("x") && m.OpenPairKey() == k1);
    Check("мышь: QR-ключ одноразовый", m.ConsumePairKey(k1) && !m.ConsumePairKey(k1) && m.OpenPairKey() == null);
    Check("мышь: новый показ меняет ключ", m.BeginPairing(TimeSpan.FromMinutes(1)) != k1);
    var v = OmniTether.UpdateCheck.ParseTag("v0.4.0")!;
    Check("сравнение версий", !OmniTether.UpdateCheck.IsNewer(v, new Version(0, 4, 0, 0)) && OmniTether.UpdateCheck.IsNewer(v, new Version(0, 3, 9, 0))
        && !OmniTether.UpdateCheck.IsNewer(v, new Version(0, 10, 0, 0)) && OmniTether.UpdateCheck.ParseTag("beta") == null);
}

Console.WriteLine("Ввод и звук");
{
    var s2 = new FakeSink();
    var ctx = new InputContext(s2);
    ctx.Button(MouseButton.Left, "down");
    ctx.Close();
    ctx.Button(MouseButton.Left, "down"); ctx.Text("a"); ctx.Move(5, 5);
    Check("после отключения нажатия не принимаются", s2.Held == 0 && s2.Typed == "" && s2.X == 0);
    Check("Ctrl с украинской раскладкой", KeyMap.Resolve("і", out _) == KeyMap.Resolve("s", out _) && KeyMap.Resolve("ї", out _) == KeyMap.Resolve("]", out _) && KeyMap.Resolve("є", out _) == KeyMap.Resolve("'", out _));

    var pcm = new SoundTether.Server.Audio.PcmCodec(1);
    var buf = new float[480];
    var wave = Enumerable.Range(0, 480).Select(i => MathF.Sin(i * 0.05f) * 0.8f).ToArray();
    var bytes = new byte[960];
    pcm.Encode(wave, 480, bytes);
    pcm.Decode(bytes, buf); float end = buf[479];
    pcm.Conceal(buf, 480); float start = buf[0], tail = buf[479];
    pcm.Decode(bytes, buf);
    Check("потерянный кадр без щелчка", MathF.Abs(end - start) < 0.06f && MathF.Abs(tail) < 0.01f && MathF.Abs(buf[0]) < 0.02f && MathF.Abs(buf[200] - wave[200]) < 0.001f, $"{end:0.00}→{start:0.00}, хвост {tail:0.00}");
}

input.Stop(); cam.Stop(); sound.Dispose();
Console.WriteLine(failed == 0 ? "\nВсё прошло" : $"\nОшибок: {failed}");
return failed;

sealed class FakeSink : IInputSink
{
    public int X, Y, Held; public string Typed = "";
    public void Move(int dx, int dy) { X += dx; Y += dy; }
    public void Wheel(int v, int h) { }
    public void Button(MouseButton b, bool down) => Held += down ? 1 : -1;
    public void Key(ushort vk, bool down) { }
    public void Unicode(char c) => Typed += c;
}
