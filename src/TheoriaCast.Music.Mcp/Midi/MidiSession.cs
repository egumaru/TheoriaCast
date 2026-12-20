using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TheoriaCast.Music.Mcp.Midi;

internal sealed class MidiSession
{
    private sealed record Failure(string code, string message);
    private static readonly Failure TransportError = new("transport_failed", "Output failed or disconnected. Check receipts before replay.");
    private static readonly Failure LogError = new("journal_failed", "Journal incomplete. Do not assume delivery.");
    private readonly object gate = new();
    private readonly MidiPort port;
    private readonly string folder;
    private readonly StreamWriter log;
    private static long MonotonicUs => Stopwatch.GetElapsedTime(0).Ticks / 10;
    private readonly long origin = MonotonicUs;
    private IMidiOutput? output;
    private CancellationTokenSource? playing;
    private string playback = "none";
    private string? digest;
    private Failure? failure;
    private long sent;
    public string Id { get; } = Guid.NewGuid().ToString("N");
    public bool Closed { get; private set; }
    private long Now => MonotonicUs - origin;

    public MidiSession(string root, MidiPort port)
    {
        this.port = port;
        folder = Path.Combine(root, Id);
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(folder);
        else Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        log = new StreamWriter(new FileStream(Path.Combine(folder, "events.jsonl"),
            FileMode.CreateNew, FileAccess.Write, FileShare.Read), new UTF8Encoding(false)) { AutoFlush = true };
    }

    private bool Record(string kind, object? detail = null)
    {
        try
        {
            log.WriteLine(JsonSerializer.Serialize(new { kind, utc = DateTimeOffset.UtcNow,
                elapsed_us = Now, sent, smf_sha256 = digest, detail }));
            return true;
        }
        catch (Exception)
        {
            failure = LogError;
            Abort();
            return false;
        }
    }

    public object Open(Func<MidiPort, IMidiOutput> factory)
    {
        if (Record("open", new { version = MidiProvider.Version, session = Id, origin_us = origin,
            port = port.Id, transport = port.Transport, target = port.Target }))
        {
            try
            {
                output = factory(port);
                output.Check();
                if (Record("connected")) return Snapshot();
            }
            catch (Exception) { Fail(new("open_failed", "Cannot open the configured MIDI destination.")); }
        }
        return Close();
    }

    private object Snapshot(Failure? rejection = null) => new
    {
        ok = rejection == null && failure == null, version = MidiProvider.Version, session = Id,
        port = port.Id, transport = port.Transport, sent, playback, smf_sha256 = digest,
        state = Closed ? "closed" : failure != null ? "faulted" : playing != null ? "playing" : "idle",
        error = rejection ?? failure
    };

    private void Abort()
    {
        if (playing == null) return;
        playing.Cancel();
        playing = null;
        playback = failure == null ? "stopped" : "failed";
    }

    private void Fail(Failure error)
    {
        failure = error;
        Abort();
        Record("failure", error);
    }

    private bool Connected()
    {
        try { output!.Check(); return true; }
        catch (Exception) { Fail(TransportError); return false; }
    }

    private bool Send(byte[] bytes, string source, TimedMessage? e = null, long? start = null)
    {
        long sequence = sent + 1;
        if (!Record("intent", new { sequence, source, hex = Convert.ToHexString(bytes),
            tick = e?.Tick, due_us = e?.DueUs })) return false;
        long dispatch = Now;
        try { output!.Write(bytes); }
        catch (Exception) { Fail(TransportError); return false; }
        ++sent;
        return Record("receipt", new { sequence, dispatch_us = dispatch, actual_us = dispatch - start });
    }

    private void Silence(bool panic)
    {
        for (byte status = 0xB0; status <= 0xBF; status++)
        {
            if (panic && (!Send([status, 64, 0], "panic") || !Send([status, 120, 0], "panic"))) return;
            if (!Send([status, 123, 0], panic ? "panic" : "all_notes_off")) return;
        }
    }

    public object Call(string name, JsonElement input)
    {
        lock (gate)
        {
            if (name == "midi_close") return Close();
            if (failure != null && name != "midi_status")
                return Snapshot(new("faulted", "Query midi_status for the failure, then close the session."));
            if (Closed || failure != null || !Connected()) return Snapshot();
            if (playing != null && name is "midi_send" or "midi_play_smf")
                return Snapshot(new("busy", "Stop the current playback before sending another score or batch."));

            switch (name)
            {
                case "midi_send":
                    foreach (var bytes in Messages.Batch(input.GetProperty("events")))
                        if (!Send(bytes, "direct")) break;
                    break;
                case "midi_play_smf":
                    return Start(Messages.Text(input, "smf_base64"));
                case "midi_stop":
                    if (playing != null) Interrupt("stop");
                    break;
                case "midi_all_notes_off":
                    Silence(false);
                    break;
                case "midi_panic":
                    Interrupt("panic");
                    break;
                case "midi_reset":
                    byte[] reset = Messages.Reset(Messages.Text(input, "mode"));
                    Interrupt("reset");
                    if (failure == null) Send(reset, "reset");
                    break;
                case "midi_status":
                    break;
                default:
                    throw new FormatException();
            }
            return Snapshot();
        }
    }

    private void Interrupt(string reason)
    {
        Abort();
        if (Record(reason)) Silence(true);
    }

    private object Start(string encoded)
    {
        byte[] file;
        MidiScore score;
        try
        {
            if (encoded.Length > 5_592_408) throw new FormatException();
            file = Convert.FromBase64String(encoded);
            score = MidiScore.Parse(file);
        }
        catch (FormatException)
        {
            return Snapshot(new("invalid_smf", "Invalid or unsupported SMF. Use complete format 0/1 PPQN data."));
        }
        digest = Convert.ToHexStringLower(SHA256.HashData(file));
        try
        {
            var path = Path.Combine(folder, digest + ".mid");
            if (!File.Exists(path)) File.WriteAllBytes(path, file);
            if (!File.ReadAllBytes(path).AsSpan().SequenceEqual(file)) throw new IOException();
        }
        catch (Exception) { Fail(LogError); return Snapshot(); }

        var run = playing = new CancellationTokenSource();
        playback = "playing";
        if (!Record("start", new { events = score.Events.Count, duration_us = score.DurationUs }))
        {
            run.Dispose();
            return Snapshot();
        }
        // One session owns the wire. Avoid thread-pool scheduling at every tick.
        _ = Task.Factory.StartNew(() => Play(score, run), CancellationToken.None,
            TaskCreationOptions.LongRunning, TaskScheduler.Default);
        return Snapshot();
    }

    private void Play(MidiScore score, CancellationTokenSource run)
    {
        try
        {
            var token = run.Token;
            long start = Now;
            for (int i = 0; i <= score.Events.Count; i++)
            {
                TimedMessage? e = i < score.Events.Count ? score.Events[i] : null;
                long due = start + (e?.DueUs ?? score.DurationUs);
                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    long remaining = due - Now;
                    if (remaining <= 0) break;
                    if (remaining > 2000)
                        token.WaitHandle.WaitOne((int)Math.Min(250, (remaining - 1000) / 1000));
                    else Thread.SpinWait(64);
                    if (remaining > 250_000)
                        lock (gate) if (playing != run || !Connected()) return;
                }
                lock (gate)
                {
                    // No write or completion from an earlier generation can cross a stop/close.
                    if (playing != run) return;
                    if (e != null)
                    {
                        if (!Send(e.Bytes, "smf", e, start)) return;
                    }
                    else if (Connected() && Record("completed", new { actual_us = Now - start }))
                    {
                        playback = "completed";
                        playing = null;
                    }
                }
            }
        }
        catch (OperationCanceledException) when (run.IsCancellationRequested) { }
        catch (Exception) { lock (gate) if (playing == run) Fail(TransportError); }
        finally { lock (gate) run.Dispose(); }
    }

    public object Close()
    {
        lock (gate)
        {
            if (!Closed)
            {
                if (failure == null) Interrupt("closing");
                try { output?.Dispose(); }
                catch (Exception) { Fail(TransportError); }
                Closed = true;
                Record("closed", failure);
                try { log.Dispose(); }
                catch (Exception) { failure = LogError; }
            }
            return Snapshot();
        }
    }
}
