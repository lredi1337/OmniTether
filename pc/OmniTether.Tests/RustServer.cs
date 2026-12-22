using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using CamTether.Server.Net;
using OmniTether.Core;
using SoundTether.Server.Audio;
using Audio = SoundTether.Server.Protocol.Proto;
using CamProto = CamTether.Server.Net.Proto;

/// <summary>
/// Перекрёстная проверка: телефон из самопроверки C# подключается к серверу на Rust (rust/examples/test_host.rs).
/// Обе стороны написаны независимо, поэтому совпадение проверяет сам протокол.
/// </summary>
static class RustServer
{
    public static async Task Run(string exe, int port, bool verbose, Action<string, bool, string> check)
    {
        using var host = new Process
        {
            StartInfo = new ProcessStartInfo(exe, port.ToString())
            {
                UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
            },
        };
        var errors = new List<string>();
        host.ErrorDataReceived += (_, e) => { if (e.Data == null) return; lock (errors) errors.Add(e.Data); if (verbose) Console.WriteLine("        " + e.Data); };
        host.Start();
        host.BeginErrorReadLine();
        try { await Scenario(c => Ask(host, c), port, (name, ok, extra) => check(name, ok, extra)); }
        catch when (host.WaitForExit(1000))
        {
            Console.WriteLine($"стенд завершился с кодом 0x{host.ExitCode:X}:");
            lock (errors) errors.ForEach(e => Console.WriteLine("  " + e));
            throw;
        }
        finally
        {
            host.StandardInput.Close(); // конец ввода завершает стенд
            if (!host.WaitForExit(3000)) host.Kill();
        }
        check("стенд завершился без ошибок", host.ExitCode == 0, "");
    }

    static (int freq, float peak) Measure(List<float> s)
    {
        int ups = 0;
        for (int i = 1; i < s.Count; i++) if (s[i - 1] < 0 && s[i] >= 0) ups++;
        return ((int)Math.Round(ups * 48000.0 / s.Count), s.Max(MathF.Abs));
    }

    /// <summary>Кадры ролика 640×360: слева белое, справа чёрное, каждый десятый — ключевой.</summary>
    static List<byte[]> Clip()
    {
        using var s = typeof(RustServer).Assembly.GetManifestResourceStream("cam.h264")!;
        var data = new byte[s.Length];
        s.ReadExactly(data);
        var starts = Enumerable.Range(0, data.Length - 4).Where(i => data.AsSpan(i, 5).SequenceEqual(new byte[] { 0, 0, 0, 1, 9 })).Append(data.Length).ToList();
        return starts.Zip(starts.Skip(1), (a, b) => data[a..b]).ToList();
    }

    static JsonObject Ask(Process host, string command)
    {
        host.StandardInput.WriteLine(command);
        host.StandardInput.Flush();
        return JsonNode.Parse(host.StandardOutput.ReadLine() ?? throw new Exception("стенд на Rust упал"))!.AsObject();
    }

    static async Task Scenario(Func<string, JsonObject> ask, int port, Action<string, bool, string> report)
    {
        void Check(string name, bool ok, string extra = "") => report(name, ok, extra);
        async Task<bool> Until(Func<JsonObject, bool> f) { for (int i = 0; i < 120; i++) { if (f(ask("state"))) return true; await Task.Delay(20); } return false; }
        static string? T(JsonObject o) => (string?)o["t"];
        static string? Code(JsonObject o) => (string?)o["code"];
        static byte[] Motion(byte type, float a, float b) { var m = new byte[9]; m[0] = type; BinaryPrimitives.WriteSingleBigEndian(m.AsSpan(1), a); BinaryPrimitives.WriteSingleBigEndian(m.AsSpan(5), b); return m; }

        ask("start");
        Console.WriteLine("Rust: обнаружение и сопряжение");
        using (var u = new UdpClient(0))
        {
            var q = Encoding.ASCII.GetBytes("OMNITETHER_DISCOVER 1");
            u.Send(q, q.Length, new IPEndPoint(IPAddress.Loopback, port));
            using var t = new CancellationTokenSource(2000);
            var o = JsonNode.Parse((await u.ReceiveAsync(t.Token)).Buffer)!;
            Check("ответ на UDP-запрос", (string?)o["id"] == "test-pc" && (int?)o["port"] == port && (string?)o["name"] == "ТЕСТ");
        }
        using (var t = new TcpClient())
        {
            t.Connect(IPAddress.Loopback, port);
            t.GetStream().Write(Proto.MakeJsonFrame(new JsonObject { ["t"] = "who" }));
            t.ReceiveTimeout = 2000;
            var b = new byte[1024]; int n = t.GetStream().Read(b);
            Check("ответ на who по TCP (USB)", n > 3 && Encoding.UTF8.GetString(b, 3, n - 3).Contains("test-pc"));
        }
        string token;
        using (var p = new TestPhone(port, "phone-1"))
        {
            var r = await p.Connect("new", null);
            if (T(r) == "pending") r = await p.Read();
            Check("новый телефон после разрешения", T(r) == "welcome" && p.Token != null);
            Check("код сверки одинаковый", p.Sas.Length == 7 && p.Sas == (string?)ask("state")["code"], p.Sas);
            token = p.Token!;
        }
        using (var p = new TestPhone(port, "phone-1")) Check("вход по ключу", T(await p.Connect("token", token)) == "welcome");
        using (var p = new TestPhone(port, "phone-1")) Check("чужой ключ отвергнут", Code(await p.Connect("token", "0123")) == "auth");
        using (var p = new TestPhone(port, "phone-9")) Check("чужой id с верным ключом отвергнут", Code(await p.Connect("token", token)) == "auth");
        using (var p = new TestPhone(port, "phone-1")) Check("подменённое обязательство отвергнуто", Code(await p.Connect("token", token, badCommit: true)) == "auth");
        using (var p = new TestPhone(port, "phone-2")) Check("QR-ключ при закрытом окне отвергнут", Code(await p.Connect("pair", "x")) == "auth");
        string qr = (string)ask("qr")["key"]!;
        using (var p = new TestPhone(port, "phone-2")) Check("сопряжение по QR-коду", T(await p.Connect("pair", qr)) == "welcome" && p.Token != null);
        using (var p = new TestPhone(port, "phone-3")) Check("QR-ключ одноразовый", Code(await p.Connect("pair", qr)) == "auth");

        Console.WriteLine("Rust: каналы, мышь и клавиатура");
        using var phone = new TestPhone(port, "phone-1");
        await phone.Connect("token", token);
        Check("чужая сессия отвергнута", (await phone.Attach("input", sid: new string('0', 32))).error == "session");
        Check("неверная подпись отвергнута", (await phone.Attach("input", chan: new byte[32])).error == "session");
        Check("неизвестный канал отвергнут", (await phone.Attach("disk")).error == "session");
        ask("cam off");
        Check("выключенная функция", (await phone.Attach("cam")).error == "off");
        ask("cam echo");
        var (inp, _) = await phone.Attach("input");
        Check("канал ввода открыт", inp != null && T(await inp.ReadJson("welcome")) == "welcome");
        var pkt = inp!.Datagram(Motion(1, 10, 5));
        Check("движение мыши по UDP", await Until(s => (int)s["x"]! == 10 && (int)s["y"]! == 5));
        inp.SendUdpRaw(pkt);
        var bad = inp.Datagram(Motion(1, 1, 0)); await Until(s => (int)s["x"]! == 11);
        bad = (byte[])bad.Clone(); bad[8]++; bad[12] ^= 1; inp.SendUdpRaw(bad); await Task.Delay(200);
        Check("повтор и подделка датаграммы отброшены", (int)ask("state")["x"]! == 11);
        inp.SendFrame(2, Motion(1, 4, 0));
        Check("движение по TCP (USB)", await Until(s => (int)s["x"]! == 15));
        inp.SendJson(new JsonObject { ["t"] = "text", ["s"] = "Привет 😀" });
        Check("текст", await Until(s => (string?)s["typed"] == "Привет 😀"));
        inp.SendJson(new JsonObject { ["t"] = "ping", ["ts"] = 77 });
        var pong = await inp.ReadJson("pong");
        Check("ответ на ping", (int?)pong["ts"] == 77 && (int?)pong["udp"] == 2, pong.ToJsonString());
        inp.SendJson(new JsonObject { ["t"] = "btn", ["b"] = "left", ["a"] = "down" });
        Check("кнопка нажата", await Until(s => (int)s["held"]! == 1));
        Check("повтор attach отвергнут", (await phone.Attach("input", replay: phone.LastAttach)).error == "session");

        var (echo, _) = await phone.Attach("cam");
        var big = Enumerable.Range(0, 65000).Select(i => (byte)(i * 7)).ToArray();
        // читаем одновременно с отправкой: канал, из которого не читают 3 с, сервер закрывает
        var sending = Task.Run(() => { for (int i = 0; i < 20; i++) echo!.SendFrame(2, big); });
        bool same = true;
        for (int i = 0; i < 20; i++) { var (k, d) = await echo!.Read(); same &= k == 2 && d.AsSpan().SequenceEqual(big); }
        await sending;
        Check("большой поток в обе стороны", same);
        echo!.Datagram(big[..1200]);
        Check("датаграмма от ПК", (await echo.ReceiveDatagram())?.AsSpan().SequenceEqual(big.AsSpan(0, 1200)) == true);

        Console.WriteLine("Rust: динамик и микрофон");
        async Task<bool> Sound(Func<JsonObject, bool> f) { for (int i = 0; i < 150; i++) { if (f(ask("sound"))) return true; await Task.Delay(20); } return false; }
        static JsonObject Start(string mode, string codec, int channels, bool udp) => new()
        {
            ["t"] = "start", ["mode"] = mode, ["codec"] = codec, ["bitrate"] = 96000, ["frameMs"] = 10, ["channels"] = channels, ["transport"] = udp ? "udp" : "tcp",
        };
        void Alive() => phone.Send(new JsonObject { ["t"] = "ping", ["ts"] = 1 }); // замолчавший телефон отключают через 6 с
        var (spk, _) = await phone.Attach("spk");
        uint sid = (uint)(long)(await spk!.ReadJson("welcome"))["session"]!;
        foreach (var (codec, channels, udp) in new[] { ("opus", 2, true), ("opus", 1, false), ("pcm", 2, false) })
        {
            Alive();
            spk.SendJson(Start("speaker", codec, channels, udp));
            var started = await spk.ReadJson("started");
            byte id = Audio.CodecId(codec);
            var dec = CodecFactory.CreateDecoder(id, channels);
            var heard = new List<float>();
            var pcm = new float[CodecFactory.MaxFrameSamples * 2];
            var hello = new byte[Audio.HeaderSize];
            Audio.WriteHeader(hello, Audio.TypeUdpHello, 0, 0, sid, 0, 0);
            if (udp) spk.Datagram(hello);
            bool order = true; uint? last = null;
            while (heard.Count < 48000)
            {
                byte[] d;
                if (udp) d = await spk.ReceiveDatagram() ?? throw new Exception("звук не пришёл");
                else { var (k, data) = await spk.Read(); if (k != 2) continue; d = data; }
                if (!Audio.TryParseHeader(d, out var h) || h.Session != sid || h.Codec != id || h.Channels != channels) { order = false; break; }
                order &= last == null || h.Seq == last + 1 && h.Ts == h.Seq * 480;
                last = h.Seq;
                int n = dec.Decode(d.AsSpan(Audio.HeaderSize), pcm);
                for (int i = 0; i < n; i++) heard.Add(pcm[i * channels]);
            }
            var (freq, peak) = Measure(heard.Skip(Math.Max(0, heard.Count - 24000)).ToList());
            Check($"динамик: {codec}, {(channels == 2 ? "стерео" : "моно")}, {(udp ? "UDP" : "TCP")}",
                (int?)started["channels"] == channels && order && Math.Abs(freq - 440) <= 4 && peak is > 0.45f and < 0.55f, $"{freq} Гц, пик {peak:0.00}");
        }
        spk.SendJson(new JsonObject { ["t"] = "ping", ["ts"] = 5 });
        Check("звук отвечает на ping", (int?)(await spk.ReadJson("pong"))["ts"] == 5 && (string?)(await spk.ReadJson("ping"))["t"] == "ping");
        Check("захват один на все запуски", (int?)ask("sound")["captures"] == 1);
        spk.SendJson(new JsonObject { ["t"] = "stop" });
        Check("остановка динамика", (string?)(await spk.ReadJson("stopped"))["reason"] == "user" && (int?)ask("sound")["captures"] == 0);

        var (mic, _) = await phone.Attach("mic");
        sid = (uint)(long)(await mic!.ReadJson("welcome"))["session"]!;
        foreach (var (codec, channels, udp) in new[] { ("opus", 1, true), ("pcm", 1, false) })
        {
            Alive();
            mic.SendJson(Start("mic", codec, channels, udp));
            Check("микрофон запущен", (string?)(await mic.ReadJson("started"))["mode"] == "mic");
            var enc = CodecFactory.CreateEncoder(Audio.CodecId(codec), channels, 96000, false);
            var pcm = new float[480]; var audio = new byte[2000];
            var clock = Stopwatch.StartNew();
            for (uint seq = 0; seq < 120; seq++)
            {
                for (int i = 0; i < 480; i++) pcm[i] = MathF.Sin((seq * 480 + i) * 1000 * MathF.Tau / 48000) * 0.5f;
                Audio.WriteHeader(audio, Audio.TypeAudio, Audio.CodecId(codec), 1, sid, seq, seq * 480);
                var d = audio[..(Audio.HeaderSize + enc.Encode(pcm, 480, audio.AsSpan(Audio.HeaderSize)))];
                if (udp) mic.Datagram(d); else mic.SendFrame(2, d);
                while (clock.ElapsedMilliseconds < (seq + 1) * 10) await Task.Delay(1);
            }
            var got = ask("sound");
            Check($"микрофон: {codec}, {(udp ? "UDP" : "TCP")}", Math.Abs((int)got["freq"]! - 1000) <= 12 && (float)got["peak"]! is > 0.45f and < 0.6f, got.ToJsonString());
        }
        mic.Dispose();
        Check("обрыв закрывает вывод микрофона", await Sound(s => (int?)s["outputs"] == 0 && (int?)s["phones"] == 1));
        spk.SendJson(Start("speaker", "opus", 2, false));
        await spk.ReadJson("started");
        Check("динамик снова слушает", (int?)ask("sound")["captures"] == 1);

        Console.WriteLine("Rust: камера");
        ask("cam on");
        async Task<bool> Video(Func<JsonObject, bool> f) { for (int i = 0; i < 150; i++) { if (f(ask("video"))) return true; await Task.Delay(20); } return false; }
        Alive();
        ask("watch on");
        var (cam, _) = await phone.Attach("cam");
        Check("канал камеры открыт", (string?)(await cam!.ReadJson("welcome"))["id"] == "test-pc");
        cam.SendJson(new JsonObject { ["t"] = "stream", ["on"] = true, ["w"] = 640, ["h"] = 360, ["fps"] = 30, ["rot"] = 90, ["mirror"] = true, ["cam"] = "back" });
        var clip = Clip();
        uint frameNo = 0;
        // мелкие части: каждый кадр собирается из нескольких
        void SendFrames(int from, int count)
        {
            for (int n = from; n < from + count; n++, frameNo++)
                for (int at = 0; at < clip[n].Length; at += 50)
                {
                    int len = Math.Min(50, clip[n].Length - at);
                    int flags = (n % 10 == 0 ? CamProto.VideoKey : 0) | (at == 0 ? CamProto.VideoFirst : 0) | (at + len == clip[n].Length ? CamProto.VideoLast : 0);
                    cam.SendFrame(CamProto.FrameVideo, CamProto.VideoChunk(frameNo, (byte)flags, frameNo * 33333ul, clip[n].AsSpan(at, len)));
                }
        }
        SendFrames(3, 1);
        Check("без ключевого кадра ПК просит его", T(await cam.ReadJson("keyframe")) == "keyframe");
        SendFrames(0, 10);
        bool shown = await Video(v => (int)v["frames"]! == 10);
        var pic = ask("video");
        Check("видео декодировано", shown && (int)pic["w"]! == 640 && (int)pic["h"]! == 360 && (int)pic["left"]! > 225 && (int)pic["right"]! < 25, pic.ToJsonString());
        Check("поворот и отражение от телефона", (int)pic["rot"]! == 90 && (bool)pic["mirror"]! && (int)pic["fps"]! == 30);
        cam.SendJson(new JsonObject { ["t"] = "ping", ["ts"] = 9 });
        var camPong = await cam.ReadJson("pong");
        Check("камера отвечает на ping", (int?)camPong["ts"] == 9 && (double)camPong["fps"]! > 0, camPong.ToJsonString());
        ask("watch off");
        var left = Stopwatch.StartNew();
        var demand = cam.ReadJson("demand");
        while (!demand.IsCompleted && left.ElapsedMilliseconds < 8000)
        {
            Alive();
            cam.SendJson(new JsonObject { ["t"] = "ping", ["ts"] = 1 });
            await Task.WhenAny(demand, Task.Delay(500));
        }
        Check("камеру закрыли — телефон на паузе через 5 с", (bool?)(await demand)["on"] == false && left.ElapsedMilliseconds is > 4500 and < 7000, $"{left.ElapsedMilliseconds} мс");
        ask("watch on");
        Check("камеру открыли — телефон снимает", (bool?)(await cam.ReadJson("demand"))["on"] == true);
        SendFrames(10, 10);
        Check("видео продолжилось", await Video(v => (int)v["frames"]! == 20 && !(bool)v["idle"]! && (bool)v["starting"]!));
        cam.SendJson(new JsonObject { ["t"] = "stream", ["on"] = false, ["err"] = "Камера занята" });
        Check("телефон не снимает — заставка", await Video(v => (bool)v["idle"]! && !(bool)v["starting"]!));
        cam.Dispose();
        Check("канал камеры закрыт", await Video(v => (int)v["phones"]! == 0));

        Console.WriteLine("Rust: просьбы и обрывы");
        phone.Send(new JsonObject { ["t"] = "state", ["fg"] = true, ["allow"] = true, ["on"] = new JsonArray("mouse"), ["hidden"] = new JsonArray("cam") });
        static JsonNode One(JsonObject s) => s["sessions"]!.AsArray().Count == 1 ? s["sessions"]![0]! : new JsonObject();
        Check("состояние телефона", await Until(s => (bool?)One(s)["fg"] == true && (bool?)One(s)["input"] == true && (bool?)One(s)["camHidden"] == true));
        ask("request mic");
        var set = await phone.Read();
        Check("просьба включить микрофон", T(set) == "set" && (string?)set["fn"] == "mic" && (bool?)set["on"] == true);
        phone.Send(new JsonObject { ["t"] = "res", ["fn"] = "mic", ["ok"] = false, ["why"] = "bg" });
        Check("отказ телефона виден", await Until(s => ((string?)One(s)["ask"])?.Contains("откройте") == true));
        phone.Send(new JsonObject { ["t"] = "state", ["fg"] = true, ["allow"] = true, ["on"] = new JsonArray("mic"), ["hidden"] = new JsonArray() });
        Check("после включения пояснение убрано", await Until(s => (bool?)One(s)["mic"] == true && One(s)["ask"] == null));
        ask("avail");
        Check("телефон узнаёт, что функция снова доступна", T(await phone.Read()) == "avail");
        using (var again = new TestPhone(port, "phone-1"))
        {
            await again.Connect("token", token);
            Check("новая сессия заменила старую", Code(await phone.Read()) == "replaced");
            Check("канал старой сессии закрыт, кнопка отпущена", await Until(s => (int)s["inputs"]! == 0 && (int)s["held"]! == 0));
            Check("звук старой сессии остановлен", await Sound(s => (int?)s["phones"] == 0 && (int?)s["captures"] == 0));
            again.SendRaw(Proto.MakeFrame(3, new byte[40]));
            Check("подделанный кадр рвёт соединение", again.ClosedByServer());
        }
        ask("approve no");
        using (var p = new TestPhone(port, "phone-5"))
        {
            var r = await p.Connect("new", null);
            if (T(r) == "pending") r = await p.Read();
            Check("запрет на ПК", Code(r) == "denied");
        }
        int before = (int)ask("state")["windows"]!;
        using (var p = new TestPhone(port, "phone-5")) Check("повтор сразу после отказа отклонён без окна", Code(await p.Connect("new", null)) == "denied" && (int)ask("state")["windows"]! == before);
        await Task.Delay(400);
        using (var late = new TestPhone(port, "phone-1"))
        using (var quick = new TestPhone(port, "phone-1"))
        {
            var r = await late.Connect("token", token, beforeAuth: async () => await quick.Connect("token", token));
            Check("запоздавший вход не вытесняет новый", Code(r) == "replaced" && ask("state")["sessions"]!.AsArray().Count == 1);
            var bye = Task.Run(async () => { try { return T(await quick.Read()); } catch { return "обрыв"; } });
            ask("stop");
            Check("при остановке ПК прощается", await bye == "bye");
        }

        ask("start"); // тот же порт сразу после остановки
        using (var silent = new TestPhone(port, "phone-1"))
        {
            Check("после перезапуска порт снова открыт", T(await silent.Connect("token", token)) == "welcome");
            Check("замолчавший телефон отключён", silent.ClosedByServer(9000));
        }

        ask("stop");
        Console.WriteLine("Rust: общий файл настроек");
        string dir = Path.Combine(Path.GetTempPath(), "omnitether-test-" + Guid.NewGuid().ToString("N"));
        OmniSettings.Dir = dir;
        try
        {
            var a = OmniSettings.Load();
            a.MinimizeToTray = false;
            string key = a.Trust("cs", "Телефон");
            var r = ask("settings " + dir);
            Check("Rust прочитал настройки C#", (string?)r["token"] == key && (string?)r["id"] == a.ServerId);
            var b = OmniSettings.Load();
            Check("C# прочитал настройки Rust", b.LoadProblem == null && b.TokenOf("cs") == key && b.TokenOf("rust") == (string?)r["added"] && !b.MinimizeToTray
                && Math.Abs((DateTime.Now - b.Trusted.Find(t => t.Id == "rust")!.LastSeen).TotalMinutes) < 5);
        }
        finally { Directory.Delete(dir, true); }
    }
}
