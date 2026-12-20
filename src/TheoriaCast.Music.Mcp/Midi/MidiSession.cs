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
    private static readonly Failure Faulted = new("faulted", "Query midi_status for the failure, then close the session.");
    private static readonly Failure Busy = new("busy", "Stop the current playback or batch first.");

    // The object identity fences late writes, even when the same score is restarted.
    private sealed class Transfer(string? hash = null) : IDisposable
    {
        public readonly string? Hash = hash;
        public readonly string? RunId = hash == null ? null : Guid.NewGuid().ToString("N");
        public readonly CancellationTokenSource Stop = new();
        public void Dispose() => Stop.Dispose();
    }

    private readonly object gate = new();
    private int controls;
    private readonly MidiPort port;
    private readonly string folder;
    private readonly TextWriter log;
    private static long MonotonicUs => Stopwatch.GetElapsedTime(0).Ticks / 10;
    private readonly long origin = MonotonicUs;
    private IMidiOutput? output;
    private Transfer? active;
    private string playback = "none";
    private string? digest;
    private Failure? failure, secondary;
    private long sent, sequence;
    private bool journalBroken, pendingSysEx;
    private volatile bool closed;
    public string Id { get; } = Guid.NewGuid().ToString("N");
    public bool Closed => closed;
    private long Now => MonotonicUs - origin;

    public MidiSession(string root, MidiPort port, Func<string, TextWriter>? journalFactory)
    {
        this.port = port;
        folder = Path.Combine(root, Id);
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(folder);
        else Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        string path = Path.Combine(folder, "events.jsonl");
        log = journalFactory?.Invoke(path) ?? new StreamWriter(new FileStream(path,
            FileMode.CreateNew, FileAccess.Write, FileShare.Read), new UTF8Encoding(false)) { AutoFlush = true };
    }

    private object Row(string kind, object? detail = null, Transfer? run = null) => new
    {
        kind, utc = DateTimeOffset.UtcNow, elapsed_us = Now, sent,
        run_id = run?.RunId, smf_sha256 = run?.Hash, detail
    };

    private void Remember(Failure error)
    {
        if (failure == null) failure = error;
        else if (failure != error && (secondary == null || error == LogError)) secondary = error;
    }

    // No recursion into the emergency path if recording the emergency itself fails.
    private bool Append(object row)
    {
        if (journalBroken) return false;
        try { log.WriteLine(JsonSerializer.Serialize(row)); return true; }
        catch (Exception)
        {
            journalBroken = true;
            Remember(LogError);
            return false;
        }
    }

    private void Backup(object detail, Transfer? run = null)
    {
        string line = JsonSerializer.Serialize(Row("safety", new { session = Id, primary = failure, secondary, detail }, run));
        try { File.AppendAllText(Path.Combine(folder, "safety.jsonl"), line + "\n"); }
        catch (Exception)
        {
            // The whole volume may be unavailable. Never send diagnostics on MCP stdout.
            try { Console.Error.WriteLine(line); } catch (Exception) { }
        }
    }

    private bool Record(string kind, object? detail = null, Transfer? run = null)
    {
        if (Append(Row(kind, detail, run))) return true;
        Emergency("failure");
        return false;
    }

    public object Open(Func<MidiPort, IMidiOutput> factory)
    {
        if (Record("open", new { version = MidiProvider.Version, session = Id, origin_us = origin,
            port = port.Alias, transport = port.Transport, target = port.Target, experimental = port.Physical,
            bytes_per_second = port.Physical ? (int?)port.BytesPerSecond : null }))
        {
            try
            {
                output = factory(port);
                output.Check();
                if (Record("connected")) return Snapshot();
            }
            catch (Exception) { Remember(new("open_failed", "Cannot open the configured MIDI destination.")); }
        }
        return Close();
    }

    private object Snapshot(Failure? rejection = null) => new
    {
        ok = rejection == null && failure == null, version = MidiProvider.Version, session = Id,
        port = port.Alias, transport = port.Transport, sent, playback, smf_sha256 = digest,
        state = Closed ? "closed" : failure != null ? "faulted" : active != null ? "playing" : "idle",
        error = rejection ?? failure
    };

    private void Fail(Failure error)
    {
        Remember(error);
        Emergency("failure");
    }

    private bool Connected()
    {
        try { output!.Check(); return true; }
        catch (Exception) { Fail(TransportError); return false; }
    }

    private object Receipt(long number, long dispatch, long? start = null, Transfer? run = null) =>
        Row("receipt", new { sequence = number, dispatch_us = dispatch, actual_us = dispatch - start,
            acceptance = port.Physical ? "alsa_enqueue_only" : "transport", delivery = "unverified" }, run);

    private void Write(byte[] bytes)
    {
        output!.Write(bytes);
        if (!port.Physical) return;
        // Charge every fragment, including panic and the final fragment. No burst credit.
        long until = Now + (bytes.Length * 1_000_000L + port.BytesPerSecond - 1) / port.BytesPerSecond;
        // Avoid the coarse sleep timer on platforms running the simulated port.
        while (OperatingSystem.IsLinux() && until - Now > 1500) Thread.Sleep(1);
        while (Now < until) Thread.SpinWait(64);
    }

    // Called under gate. Backends are nonblocking. Never wait for journal I/O
    // before attempting F7 and the controller sequence. Bound the whole attempt.
    private void Emergency(string reason)
    {
        var interrupted = active;
        active = null;
        interrupted?.Stop.Cancel();
        if (interrupted?.Hash != null) playback = failure == null ? "stopped" : "failed";
        long begin = Now, deadline = begin + 400_000;
        bool needsEnd = pendingSysEx;
        int attempted = 0, accepted = 0;
        var rows = new List<object>(100) { Row(reason, failure, interrupted) };

        void Attempt(byte[] bytes, string source)
        {
            if (output == null || Now >= deadline) return;
            long number = ++sequence;
            rows.Add(Row("intent", new { sequence = number, source, hex = Convert.ToHexString(bytes) }));
            long dispatch = Now;
            ++attempted;
            try
            {
                Write(bytes);
                if (bytes[0] == 0xF7) pendingSysEx = false;
                ++accepted;
                ++sent;
                rows.Add(Receipt(number, dispatch));
            }
            catch (Exception) { Remember(TransportError); }
        }

        if (needsEnd) Attempt([0xF7], "sysex_end");
        for (byte status = 0xB0; status <= 0xBF; ++status)
        {
            Attempt([status, 64, 0], "panic");
            Attempt([status, 120, 0], "panic");
            Attempt([status, 123, 0], "panic");
        }
        bool expired = output != null && attempted < (needsEnd ? 49 : 48);
        if (expired) Remember(TransportError);
        var result = new { reason, attempted, accepted, sysex_end = needsEnd, expired,
            duration_us = Now - begin, primary = failure, secondary, delivery = "unverified" };
        rows.Add(Row("safety", result));
        foreach (var row in rows) if (!Append(row)) break;
        if (journalBroken) Backup(result, interrupted);
        if (failure != null && interrupted?.Hash != null) playback = "failed";
    }

    // One lock acquisition per ordinary message or paced SysEx fragment.
    // Control messages (reset and all_notes_off) are short and already hold gate.
    private bool Send(byte[] bytes, string source, Transfer? run = null, TimedMessage? e = null,
        long? start = null, CancellationToken ct = default)
    {
        int offset = 0;
        long number = 0, dispatch = 0;
        do
        {
            lock (gate)
            {
                while (run != null && active == run && Volatile.Read(ref controls) != 0)
                    Monitor.Wait(gate);
                if (run != null && active != run) return false;
                if (ct.IsCancellationRequested)
                {
                    Emergency("cancelled");
                    ct.ThrowIfCancellationRequested();
                }
                if (offset == 0)
                {
                    number = ++sequence;
                    if (!Record("intent", new { sequence = number, source, hex = Convert.ToHexString(bytes),
                        tick = e?.Tick, due_us = e?.DueUs }, run)) return false;
                    dispatch = Now;
                    pendingSysEx = bytes[0] == 0xF0;
                }

                int size = pendingSysEx ? output!.FragmentSize : 0;
                int end = size == 0 ? bytes.Length : Math.Min(bytes.Length, offset + size);
                try { Write(offset == 0 && end == bytes.Length ? bytes : bytes[offset..end]); }
                catch (Exception) { Fail(TransportError); return false; }
                offset = end;
                if (offset == bytes.Length)
                {
                    pendingSysEx = false;
                    ++sent;
                    if (Append(Receipt(number, dispatch, start, run))) return true;
                    Emergency("failure");
                    return false;
                }
            }
        } while (true);
    }

    public async Task<object> SendBatch(byte[][] events, CancellationToken ct)
    {
        using var run = new Transfer();
        lock (gate)
        {
            if (Closed) return Snapshot(new("invalid_session", "Session closed."));
            if (failure != null) return Snapshot(Faulted);
            if (active != null) return Snapshot(Busy);
            if (!Connected()) return Snapshot();
            active = run;
        }
        await Task.Yield();
        try
        {
            foreach (var bytes in events)
                if (!Send(bytes, "direct", run, ct: ct)) break;
            lock (gate)
            {
                if (active != run && failure == null)
                    return Snapshot(new("busy", "Batch interrupted. Check receipts before replay."));
                active = null;
                return Snapshot();
            }
        }
        catch
        {
            lock (gate) if (active == run) Emergency("cancelled");
            throw;
        }
    }

    public object Call(string name, JsonElement input)
    {
        Interlocked.Increment(ref controls);
        lock (gate)
        {
            try
            {
                if (Closed) return name == "midi_status" ? Snapshot() : Snapshot(new("invalid_session", "Session closed."));
                if (name == "midi_close") return Close();
                if (name == "midi_panic" || (name == "midi_stop" && active != null))
                {
                    Emergency(name == "midi_stop" ? "stop" : "panic");
                    return Snapshot();
                }
                if (failure != null) return name == "midi_status" ? Snapshot() : Snapshot(Faulted);
                if (!Connected()) return Snapshot();
                switch (name)
                {
                    case "midi_play_smf":
                        if (active != null) return Snapshot(Busy);
                        return Start(Messages.Text(input, "smf_base64"));
                    case "midi_all_notes_off":
                        if (pendingSysEx || (active != null && active.Hash == null)) return Snapshot(Busy);
                        for (byte status = 0xB0; status <= 0xBF; ++status)
                            if (!Send([status, 123, 0], "all_notes_off")) break;
                        break;
                    case "midi_reset":
                        byte[] reset = Messages.Reset(Messages.Text(input, "mode"));
                        Emergency("reset");
                        if (failure == null) Send(reset, "reset");
                        break;
                    case "midi_status":
                    case "midi_stop":
                        break;
                    default:
                        throw new FormatException();
                }
                return Snapshot();
            }
            finally
            {
                Interlocked.Decrement(ref controls);
                Monitor.PulseAll(gate);
            }
        }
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

        var run = active = new Transfer(digest);
        playback = "playing";
        if (!Record("start", new { events = score.Events.Count, duration_us = score.DurationUs }, run))
        {
            run.Dispose();
            return Snapshot();
        }
        // One session owns the wire. Avoid thread-pool scheduling at every tick.
        _ = Task.Factory.StartNew(() => Play(score, run), CancellationToken.None,
            TaskCreationOptions.LongRunning, TaskScheduler.Default);
        return Snapshot();
    }

    private void Play(MidiScore score, Transfer run)
    {
        try
        {
            var token = run.Stop.Token;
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
                        lock (gate) if (active != run || !Connected()) return;
                }
                if (e != null)
                {
                    if (!Send(e.Bytes, "smf", run, e, start)) return;
                }
                else lock (gate)
                {
                    if (active == run && Connected() && Record("completed", new { actual_us = Now - start }, run))
                    {
                        playback = "completed";
                        active = null;
                    }
                }
            }
        }
        catch (OperationCanceledException) when (run.Stop.IsCancellationRequested) { }
        catch (Exception) { lock (gate) if (active == run) Fail(TransportError); }
        finally { lock (gate) run.Dispose(); }
    }

    public object Close()
    {
        lock (gate)
        {
            if (Closed) return Snapshot();
            if (output != null) Emergency("closing");
            try { output?.Dispose(); }
            catch (Exception) { Remember(TransportError); }
            if (!Append(Row("closed", failure))) Backup(new { reason = "closed" });
            try { log.Dispose(); }
            catch (Exception) { Remember(LogError); Backup(new { reason = "journal_close" }); }
            closed = true;
            return Snapshot();
        }
    }
}
