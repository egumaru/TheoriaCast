using System.Diagnostics;
using System.Security.Cryptography;
using System.Net.Sockets;
using System.Text.Json;
using AIKernel.Dtos.Hosting;
using TheoriaCast.Music.Mcp.Midi;

internal static class MidiChecks
{
    private static readonly RequestIdentity Client = new("test", new HashSet<string> { "client" });
    private static readonly byte[] LongFrame = [0xF0, 0x7D, .. Enumerable.Range(0, 4096).Select(i => (byte)(i % 128)), 0xF7];
    private static readonly object[] Batch =
    [
        new { type = "program_change", channel = 2, program = 24 },
        new { type = "cc", channel = 2, controller = 7, value = 100 },
        new { type = "note_on", channel = 2, note = 60, velocity = 88 },
        new { type = "pitch_bend", channel = 2, value = 8193 },
        new { type = "note_off", channel = 2, note = 60, velocity = 0 },
        new { type = "sysex", hex = "F0 43 10 4C 00 00 7E 00 F7" },
        new { type = "sysex", hex = Convert.ToHexString(LongFrame) }
    ];

    private static void Require(bool condition, string test)
    {
        if (!condition) throw new Exception("MIDI: " + test);
    }

    private static async Task<JsonElement> Call(MidiProvider provider, string name, object args, string? error = null)
    {
        var response = await provider.CallAsync("midi_" + name, JsonSerializer.SerializeToElement(args), Client, default);
        Require(response.GetProperty("ok").GetBoolean() == (error == null) &&
            (error == null || response.GetProperty("error").GetProperty("code").GetString() == error), name + " " + response);
        return response;
    }

    private static byte[] Score()
    {
        // PPQN 100. At tick 192 switch from 500000 to 250000 us/qn.
        // Running status in track 2. The final delta preserves a rest after the last note.
        List<byte> notes = [0, 0x90, 60, 90];
        for (int i = 1; i < 64; ++i) notes.AddRange([6, 60, (byte)(i % 2 == 0 ? 90 : 0)]);
        notes.AddRange([6, 0xFF, 0x2F, 0]);
        return [.. Convert.FromHexString("4D54686400000006000100020064" +
            "4D54726B0000001300FF510307A1208140FF510303D09000FF2F00" +
            "4D54726B000000"), (byte)notes.Count, .. notes];
    }

    private static string[] Wire()
    {
        var expected = new List<string> { "C118", "B10764", "913C58", "E10140", "813C00",
            "F043104C00007E00F7", Convert.ToHexString(LongFrame) };
        for (int i = 0; i < 64; ++i) expected.Add(i % 2 == 0 ? "903C5A" : "903C00");
        return expected.ToArray();
    }

    private static IEnumerable<string> Silence()
    {
        for (int i = 0xB0; i <= 0xBF; ++i)
            foreach (string cc in new[] { "4000", "7800", "7B00" }) yield return $"{i:X2}{cc}";
    }

    private static JsonElement[] Journal(string storage, string session) =>
        File.ReadLines(Path.Combine(storage, "midi", session, "events.jsonl")).Select(l => JsonSerializer.Deserialize<JsonElement>(l)).ToArray();

    // Only target an isolated test receiver. The receiver should independently
    // capture the wire stream for comparison with expected.bin, including close.
    public static async Task Probe(string transport, string? destination, string storage)
    {
        Directory.CreateDirectory(storage);
        using var provider = new MidiProvider(storage, [new("sink", transport, destination)]);
        var opened = await Call(provider, "open", new { port = "sink", transport });
        string session = opened.GetProperty("session").GetString()!;
        await Call(provider, "send", new { session, events = Batch });
        var score = Score();
        var started = await Call(provider, "play_smf", new { session, smf_base64 = Convert.ToBase64String(score) });
        Require(started.GetProperty("smf_sha256").GetString() == Convert.ToHexStringLower(SHA256.HashData(score)), "SMF digest");
        for (int n = 0; ; n++)
        {
            Require(n < 500, "playback timeout");
            await Task.Delay(20);
            var status = await Call(provider, "status", new { session });
            if (status.GetProperty("playback").GetString() != "playing")
            {
                Require(status.GetProperty("playback").GetString() == "completed" && status.GetProperty("sent").GetInt32() == 71, "completion");
                break;
            }
        }
        await Call(provider, "close", new { session });
        var records = Journal(storage, session);
        JsonElement[] Details(string kind) => records.Where(r => r.GetProperty("kind").GetString() == kind)
            .Select(r => r.GetProperty("detail")).ToArray();
        string[] expected = [.. Wire(), .. Silence()];
        var receipts = Details("receipt");
        var intents = Details("intent");
        Require(receipts.Length == expected.Length && intents.Select(r => r.GetProperty("hex").GetString()).SequenceEqual(expected), "wire order");
        for (int i = 0; i < expected.Length; ++i)
            Require(intents[i].GetProperty("sequence").GetInt32() == i + 1 &&
                receipts[i].GetProperty("sequence").GetInt32() == i + 1, "paired receipts");
        for (int i = 0; i < 64; ++i)
        {
            long due = Math.Min(32, i) * 30_000 + Math.Max(0, i - 32) * 15_000;
            Require(intents[i+7].GetProperty("due_us").GetInt64() == due, "tempo map");
            Require(receipts[i+7].GetProperty("actual_us").GetInt64() >= due, "early dispatch");
        }
        Require(Details("completed").Single().GetProperty("actual_us").GetInt64() >= 1_440_000, "end-of-track");
        Require(File.ReadAllBytes(Directory.GetFiles(Path.Combine(storage, "midi", session), "*.mid").Single()).SequenceEqual(score), "saved SMF");
        File.WriteAllBytes(Path.Combine(storage, "expected.bin"), Convert.FromHexString(string.Concat(expected)));
        Console.WriteLine($"PASS MIDI {transport}: {expected.Length} messages, 64 timed, two tempos");
    }

    private sealed class BrokenPort(int successful) : IMidiOutput
    {
        public int Delivered { get; private set; }
        public bool Closed { get; private set; }
        public void Write(byte[] bytes)
        {
            if (Delivered == successful) throw new IOException("Synthetic short write.");
            ++Delivered;
        }
        public void Check() { }
        public void Dispose() => Closed = true;
    }

    private static async Task Faults(string storage)
    {
        var dest = new MidiPort("fault", "loopback");
        var open = new { port = dest.Id, transport = dest.Transport };
        foreach (bool scheduled in new[] { false, true })
        {
            var output = new BrokenPort(1);
            using var api = new MidiProvider(storage, [dest], _ => output);
            string session = (await Call(api, "open", open)).GetProperty("session").GetString()!;
            if (scheduled)
            {
                await Call(api, "play_smf", new { session, smf_base64 = Convert.ToBase64String(Score()) });
                for (int i = 0; i < 200; ++i)
                {
                    var state = await api.CallAsync("midi_status", JsonSerializer.SerializeToElement(new { session }), Client, default);
                    if (!state.GetProperty("ok").GetBoolean()) break;
                    await Task.Delay(10);
                }
            }
            else await Call(api, "send", new { session, events = Batch }, "transport_failed");
            var status = await Call(api, "status", new { session }, "transport_failed");
            Require(status.GetProperty("state").GetString() == "faulted" &&
                status.GetProperty("sent").GetInt32() == 1 && output.Delivered == 1, "partial failure");
            if (scheduled) Require(status.GetProperty("playback").GetString() == "failed", "async failure");
            await Call(api, "send", new { session, events = Batch }, "faulted");
            await Call(api, "close", new { session }, "transport_failed");
            var log = Journal(storage, session);
            Require(output.Closed && log.Count(r => r.GetProperty("kind").GetString() == "intent" &&
                r.GetProperty("detail").GetProperty("source").GetString() is "direct" or "smf") == 2 &&
                log.Count(r => r.GetProperty("kind").GetString() == "receipt") == 1, "partial journal");
        }
        string blocked = Path.Combine(storage, "not-a-directory");
        File.WriteAllText(blocked, "occupied");
        using var unavailable = new MidiProvider(blocked, [dest]);
        await Call(unavailable, "open", open, "journal_failed");

        if (!OperatingSystem.IsLinux()) return;
        var path = Path.Combine(storage, "test.sock");
        using var bridge = new MidiProvider(storage, [new("uart", "qemu", path)]);
        var uart = new { port = "uart", transport = "qemu" };
        await Call(bridge, "open", uart, "open_failed");
        using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(path));
        listener.Listen(1);
        var id = (await Call(bridge, "open", uart)).GetProperty("session").GetString()!;
        using (var peer = await listener.AcceptAsync()) peer.Shutdown(SocketShutdown.Both);
        await Call(bridge, "send", new { session = id, events = Batch }, "transport_failed");
        await Call(bridge, "close", new { session = id }, "transport_failed");
        Console.WriteLine("PASS MIDI missing and disconnected Unix socket");
    }

    private sealed class FaultJournal : StringWriter
    {
        public bool Broken;
        public override void WriteLine(string? value)
        {
            if (Broken) throw new IOException("Injected journal failure.");
            base.WriteLine(value);
        }
    }

    private sealed class Capture : IMidiOutput
    {
        public readonly List<string> Frames = [];
        public readonly TaskCompletionSource First = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Action? OnWrite;
        public int FragmentSize => 3;
        public bool Slow;
        public int ReleasedAt = -1;

        public void Write(byte[] bytes)
        {
            Require(ReleasedAt < 0, "write after release");
            OnWrite?.Invoke();
            Frames.Add(Convert.ToHexString(bytes));
            First.TrySetResult();
            if (Slow)
            {
                // Sleep(1) can take an entire 15.6 ms clock tick on Windows.
                long from = Stopwatch.GetTimestamp();
                while (Stopwatch.GetElapsedTime(from).TotalMilliseconds < 1) Thread.SpinWait(64);
            }
        }
        public void Check() { }
        public void Dispose() => ReleasedAt = Frames.Count;
    }

    private static async Task EmergencyChecks(string storage)
    {
        foreach (bool transportFirst in new[] { false, true })
        {
            var wire = new Capture();
            var journal = new FaultJournal();
            using var api = new MidiProvider(storage, [new("sink", "loopback")], _ => wire, _ => journal);
            var opened = await Call(api, "open", new { port = "sink", transport = "loopback" });
            string session = opened.GetProperty("session").GetString()!;
            await Call(api, "send", new { session, events = new[] { Batch[2] } });
            Require(wire.Frames.Single() == "913C58", "sounding note");
            if (transportFirst)
                wire.OnWrite = () =>
                {
                    wire.OnWrite = null;
                    journal.Broken = true;
                    throw new IOException("Primary transport fault.");
                };
            else journal.Broken = true;

            string primary = transportFirst ? "transport_failed" : "journal_failed";
            await Call(api, "send", new { session, events = Batch }, primary);
            await Call(api, "status", new { session }, primary);
            Require(wire.Frames.Skip(1).SequenceEqual(Silence()), "emergency independent of log");
            string backup = Path.Combine(storage, "midi", session, "safety.jsonl");
            var detail = JsonSerializer.Deserialize<JsonElement>(File.ReadLines(backup).Single()).GetProperty("detail");
            var result = detail.GetProperty("detail");
            Require(detail.GetProperty("primary").GetProperty("code").GetString() == primary &&
                result.GetProperty("attempted").GetInt32() == 48 && result.GetProperty("accepted").GetInt32() == 48 &&
                !result.GetProperty("expired").GetBoolean(), "recorded safety attempt");
            if (transportFirst)
                Require(detail.GetProperty("secondary").GetProperty("code").GetString() == "journal_failed", "secondary failure");
            await Call(api, "close", new { session }, primary);
            Require(wire.ReleasedAt == 97 && wire.Frames.Skip(49).SequenceEqual(Silence()), "panic before release");
            Console.WriteLine($"PASS MIDI {primary}: safety 48/48, close 48/48, fallback journal, dual={transportFirst}");
        }
    }

    private static async Task PlaybackLogFailure(string storage)
    {
        var wire = new Capture();
        var journal = new FaultJournal();
        using var api = new MidiProvider(storage, [new("sink", "loopback")], _ => wire, _ => journal);
        var opened = await Call(api, "open", new { port = "sink", transport = "loopback" });
        string session = opened.GetProperty("session").GetString()!;
        wire.OnWrite = () => journal.Broken = true;
        var started = await Call(api, "play_smf", new { session, smf_base64 = Convert.ToBase64String(Score()) });
        await wire.First.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var status = await Call(api, "status", new { session }, "journal_failed");
        var start = journal.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => JsonSerializer.Deserialize<JsonElement>(l)).Single(r => r.GetProperty("kind").GetString() == "start");
        var backup = JsonSerializer.Deserialize<JsonElement>(
            File.ReadLines(Path.Combine(storage, "midi", session, "safety.jsonl")).Single());
        Require(status.GetProperty("playback").GetString() == "failed" &&
            backup.GetProperty("detail").GetProperty("session").GetString() == session &&
            backup.GetProperty("run_id").GetString() is string id && id == start.GetProperty("run_id").GetString() &&
            backup.GetProperty("smf_sha256").GetString() == started.GetProperty("smf_sha256").GetString() &&
            wire.Frames.SequenceEqual(new[] { "903C5A" }.Concat(Silence())), "backup playback identity");
        await Call(api, "close", new { session }, "journal_failed");
        Console.WriteLine("PASS MIDI SMF receipt failure: session, run, digest and 48 controllers");
    }

    private static async Task RequestCancellation(string storage)
    {
        foreach (bool sysex in new[] { false, true })
        {
            using var cancel = new CancellationTokenSource();
            var wire = new Capture();
            using var api = new MidiProvider(storage, [new("sink", "qemu")], _ => wire);
            var opened = await Call(api, "open", new { port = "sink", transport = "qemu" });
            string session = opened.GetProperty("session").GetString()!;
            wire.OnWrite = () => { wire.OnWrite = null; cancel.Cancel(); };
            var events = new[] { sysex ? Batch[5] : Batch[2], Batch[3] };
            try
            {
                await api.CallAsync("midi_send", JsonSerializer.SerializeToElement(new { session, events }), Client, cancel.Token);
                throw new Exception("Expected request cancellation.");
            }
            catch (OperationCanceledException ex) when (ex.CancellationToken == cancel.Token) { }
            var status = await Call(api, "status", new { session });
            var prefix = sysex ? new[] { "F04310", "F7" } : new[] { "913C58" };
            Require(status.GetProperty("state").GetString() == "idle" &&
                wire.Frames.SequenceEqual(prefix.Concat(Silence())),
                "request cancellation, no stale batch or incomplete SysEx");
            await Call(api, "close", new { session });
            Require(Journal(storage, session).Count(r => r.GetProperty("kind").GetString() == "cancelled") == 1,
                "request cancellation journal");
        }
        Console.WriteLine("PASS MIDI request cancellation between messages and inside SysEx");
    }

    private static async Task MaxBatch(string storage)
    {
        var wire = new Capture { Slow = true };
        using var api = new MidiProvider(storage, [new("sink", "qemu")], _ => wire);
        var opened = await Call(api, "open", new { port = "sink", transport = "qemu" });
        string session = opened.GetProperty("session").GetString()!;
        var item = new { type = "sysex", hex = "F07D" + new string('0', 4093 * 2) + "F7" };
        var events = Enumerable.Repeat(item, 256).ToArray();
        var sender = Task.Run(() => Call(api, "send", new { session, events }, "busy"));
        await wire.First.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var timer = Stopwatch.StartNew();
        var status = await Call(api, "status", new { session });
        var query = timer.Elapsed;
        Require(status.GetProperty("state").GetString() == "playing" && !sender.IsCompleted, "status during batch");
        timer.Restart();
        await Call(api, "stop", new { session });
        var stop = timer.Elapsed;
        await sender.WaitAsync(TimeSpan.FromSeconds(2));
        Require(query.TotalSeconds < 1 && stop.TotalSeconds < 1, "batch control latency");
        Require(wire.Frames[0] == "F07D00" && wire.Frames.TakeLast(49).SequenceEqual(new[] { "F7" }.Concat(Silence())),
            "F7 before panic, no stale writes");
        Console.WriteLine($"PASS MIDI 256 x 4096 bytes: status {query.TotalMilliseconds:F3} ms, stop {stop.TotalMilliseconds:F3} ms, F7 then panic");
        wire.Slow = false;
        await Call(api, "close", new { session });
    }

    private static async Task SerialInterruption(string storage)
    {
        if (!OperatingSystem.IsLinux()) return;
        var path = Path.Combine(storage, "cancel.sock");
        using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(path));
        listener.Listen(1);
        using var api = new MidiProvider(storage, [new("uart", "qemu", path)]);
        var opened = await Call(api, "open", new { port = "uart", transport = "qemu" });
        string session = opened.GetProperty("session").GetString()!;
        using var peer = await listener.AcceptAsync();
        using var input = new NetworkStream(peer);
        using var capture = new MemoryStream();
        var item = new { type = "sysex", hex = "F07D" + new string('0', 4093 * 2) + "F7" };
        var sending = Call(api, "send", new { session, events = Enumerable.Repeat(item, 256).ToArray() }, "busy");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var first = new byte[3];
        await input.ReadExactlyAsync(first, timeout.Token);
        var receive = input.CopyToAsync(capture, timeout.Token);
        var timer = Stopwatch.StartNew();
        await Call(api, "status", new { session });
        var query = timer.Elapsed;
        timer.Restart();
        await Call(api, "stop", new { session });
        var stop = timer.Elapsed;
        await sending.WaitAsync(timeout.Token);
        await Call(api, "close", new { session });
        await receive;
        string hex = Convert.ToHexString(capture.ToArray());
        string panic = string.Concat(Silence());
        Require(query.TotalSeconds < 1 && stop.TotalSeconds < 1 && Convert.ToHexString(first) == "F07D00" &&
            hex.TrimStart('0') == "F7" + panic + panic, "serial cancellation and release");
        Console.WriteLine($"PASS MIDI Unix 1 MiB: status {query.TotalMilliseconds:F3} ms, stop {stop.TotalMilliseconds:F3} ms, F7 and 96 CC received");
    }

    private static async Task PhysicalPolicy(string storage)
    {
        var wire = new Capture();
        var port = new MidiPort("sink", "alsa") { Physical = true, BytesPerSecond = 1000 };
        using var api = new MidiProvider(storage, [port], _ => wire);
        var listing = await Call(api, "list_ports", new { });
        var dest = listing.GetProperty("ports")[0];
        const string alias = "experimental-unverified:sink";
        Require(dest.GetProperty("port").GetString() == alias, "physical warning");
        await Call(api, "open", new { port = "sink", transport = "alsa" }, "unknown_port");
        string session = (await Call(api, "open", dest)).GetProperty("session").GetString()!;
        Require((await Call(api, "status", new { session })).GetProperty("port").GetString() == alias, "physical status");
        var timer = Stopwatch.StartNew();
        await Call(api, "send", new { session, events = Enumerable.Repeat(Batch[5], 10).ToArray() });
        Require(timer.ElapsedMilliseconds >= 90 && wire.Frames.Count == 30, "paced 90 bytes in 3-byte chunks");
        await Call(api, "close", new { session });
        var receipts = Journal(storage, session).Where(r => r.GetProperty("kind").GetString() == "receipt").ToArray();
        Require(receipts.Length == 58 && receipts.All(r =>
            r.GetProperty("detail").GetProperty("acceptance").GetString() == "alsa_enqueue_only" &&
            r.GetProperty("detail").GetProperty("delivery").GetString() == "unverified"), "no delivery claim");
        Console.WriteLine("PASS MIDI simulated physical policy: listing, status, rate, receipts");
    }

    public static async Task Check(string storage)
    {
        await Probe("loopback", null, storage);
        await Faults(storage);
        await EmergencyChecks(storage);
        await PlaybackLogFailure(storage);
        await RequestCancellation(storage);
        await MaxBatch(storage);
        await SerialInterruption(storage);
        await PhysicalPolicy(storage);
        using var p = new MidiProvider(storage, [new("mock", "loopback"), new("bad", "alsa", "not-a-port")]);
        foreach (string malformed in new[] { """{"port":"\uD800","transport":"alsa"}""",
            """{"\uDC00":"mock","transport":"alsa"}""" })
        {
            using var doc = JsonDocument.Parse(malformed);
            var response = await p.CallAsync("midi_open", doc.RootElement, Client, default);
            Require(response.GetProperty("error").GetProperty("code").GetString() == "invalid_input", "malformed string");
        }
        await Call(p, "open", new { port = "mock", transport = "qemu" }, "unknown_port");
        await Call(p, "open", new { port = "bad", transport = "alsa" }, "open_failed");
        var args = new { port = "mock", transport = "loopback" };
        string session = (await Call(p, "open", args)).GetProperty("session").GetString()!;
        await Call(p, "open", args, "busy");
        await Call(p, "status", new { session = "wrong" }, "invalid_session");
        await Call(p, "send", new { session, extra = true, events = Batch }, "invalid_input");
        foreach (object invalid in new object[] {
            new { type = "note_on", channel = 0, note = 0, velocity = 0 },
            new { type = "pitch_bend", channel = 1, value = 16384 },
            new { type = "sysex", hex = "F07D" }, new { type = "sysex", hex = "F081F7" },
            new { type = "cc", channel = 1, controller = 128, value = 0 } })
            await Call(p, "send", new { session, events = new[] { Batch[0], invalid } }, "invalid_input");
        foreach (string bad in new[] { "not base64", Convert.ToBase64String(Score()[..^1]),
            Convert.ToBase64String(Convert.FromHexString("4D546864000000060000000100604D54726B00000007003C4000FF2F00")) })
            await Call(p, "play_smf", new { session, smf_base64 = bad }, "invalid_smf");
        Require((await Call(p, "status", new { session })).GetProperty("sent").GetInt32() == 0, "atomic validation");
        var play = new { session, smf_base64 = Convert.ToBase64String(Score()) };
        await Call(p, "play_smf", play);
        await Call(p, "send", new { session, events = Batch }, "busy");
        var stopped = await Call(p, "stop", new { session });
        Require(stopped.GetProperty("playback").GetString() == "stopped", "stop");
        await Task.Delay(80);
        Require((await Call(p, "status", new { session })).GetProperty("sent").GetInt32() ==
            stopped.GetProperty("sent").GetInt32(), "no writes after stop");
        await Call(p, "play_smf", play);
        await Call(p, "stop", new { session });
        await Call(p, "send", new { session, events = Batch });
        foreach (string mode in new[] { "gm", "gs", "xg" }) await Call(p, "reset", new { session, mode });
        await Call(p, "panic", new { session });
        await Call(p, "all_notes_off", new { session });
        await Call(p, "close", new { session });
        await Call(p, "send", new { session, events = Batch }, "invalid_session");
        var journal = Journal(storage, session);
        var ids = journal.Where(r => r.GetProperty("kind").GetString() == "start")
            .Select(r => r.GetProperty("run_id").GetString()).ToArray();
        Require(ids.Length == 2 && ids.All(id => Guid.TryParse(id, out _)) && ids[0] != ids[1], "unique SMF runs");
        foreach (var r in journal.Where(r => r.GetProperty("kind").GetString() == "intent"))
        {
            bool smf = r.GetProperty("detail").GetProperty("source").GetString() == "smf";
            Require((r.GetProperty("smf_sha256").GetString() != null) == smf &&
                (smf ? ids.Contains(r.GetProperty("run_id").GetString()) : r.GetProperty("run_id").GetString() == null),
                "message provenance");
        }
        string[] reset = journal.Where(r => r.GetProperty("kind").GetString() == "intent" &&
            r.GetProperty("detail").GetProperty("source").GetString() == "reset")
            .Select(r => r.GetProperty("detail").GetProperty("hex").GetString()!).ToArray();
        Require(reset.SequenceEqual(["F07E7F0901F7", "F04110421240007F0041F7", "F043104C00007E00F7"]), "reset bytes");
        Console.WriteLine("PASS MIDI validation, exclusive sessions, stop, resets and close");
    }
}
