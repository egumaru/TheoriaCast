using AIKernel.Abstractions.Hosting;
using AIKernel.Dtos.Hosting;
using System.Text.Json;

namespace TheoriaCast.Music.Mcp.Midi;

public sealed class MidiProvider : IMcpToolProvider, IDisposable
{
    public const string Version = "0.1.1";
    private readonly object gate = new();
    private readonly Dictionary<string, MidiPort> ports;
    private readonly string directory;
    private readonly Func<MidiPort, IMidiOutput> factory;
    private readonly Func<string, TextWriter>? journalFactory;
    private MidiSession? current;
    private bool disposed;

    public MidiProvider(string dataDirectory, IEnumerable<MidiPort> ports)
        : this(dataDirectory, ports, MidiPorts.Open) { }

    internal MidiProvider(string dataDirectory, IEnumerable<MidiPort> ports, Func<MidiPort, IMidiOutput> factory,
        Func<string, TextWriter>? journalFactory = null)
    {
        directory = Path.Combine(dataDirectory, "midi");
        this.ports = ports.ToDictionary(p => p.Alias, StringComparer.Ordinal);
        if (this.ports.Count == 0 || this.ports.Values.Any(p => string.IsNullOrWhiteSpace(p.Id) ||
            p.Id.StartsWith(MidiPort.Warning, StringComparison.Ordinal) ||
            (p.Physical && (p.Transport != "alsa" || p.BytesPerSecond is < 1000 or > 3125)) ||
            p.Transport is not ("loopback" or "alsa" or "qemu")))
            throw new ArgumentException("Configure MIDI aliases and transports.");
        this.factory = factory;
        this.journalFactory = journalFactory;
    }

    private static readonly object StringField = new { type = "string" };
    private static readonly object Data = new { type = "integer", minimum = 0, maximum = 127 };
    private static object Event(string kind, params (string, object)[] values)
    {
        var props = values.ToDictionary(p => p.Item1, p => p.Item2);
        props["type"] = new { type = "string", @const = kind };
        if (kind != "sysex") props["channel"] = new { type = "integer", minimum = 1, maximum = 16 };
        return Schema(props);
    }

    private static object Schema(Dictionary<string, object> props) =>
        new { type = "object", properties = props, required = props.Keys.ToArray(), additionalProperties = false };

    private static readonly object Batch = new
    {
        type = "array", minItems = 1, maxItems = 256,
        items = new { oneOf = new[] {
            Event("note_on", ("note", Data), ("velocity", Data)),
            Event("note_off", ("note", Data), ("velocity", Data)),
            Event("cc", ("controller", Data), ("value", Data)),
            Event("program_change", ("program", Data)),
            Event("pitch_bend", ("value", new { type = "integer", minimum = 0, maximum = 16383 })),
            Event("sysex", ("hex", StringField))
        }}
    };

    private sealed record Tool(string Name, string Description, params string[] Args);
    private static readonly Dictionary<string, Tool> Operations = new Tool[]
    {
        new("midi_list_ports", "List virtual MIDI 0.1.1 destinations. Physical ALSA aliases are experimental-unverified. Only opening verifies availability."),
        new("midi_open", "Open one exact listed alias and transport. Keep the returned session private.", "port", "transport"),
        new("midi_send", "Send an ordered batch while idle. 1-based channels. SysEx hex includes F0 and F7. Never retry an uncertain write.", "session", "events"),
        new("midi_play_smf", "Start one complete base64 SMF type 0/1 PPQN. Poll midi_status until completed or failed.", "session", "smf_base64"),
        new("midi_status", "Check the current connection, sent message count, SMF and asynchronous errors.", "session"),
        new("midi_stop", "Interrupt an active SMF or direct batch and attempt to silence the destination.", "session"),
        new("midi_all_notes_off", "Send CC123 to all channels without stopping playback.", "session"),
        new("midi_panic", "Interrupt playback and release sustain, sound and notes on all channels.", "session"),
        new("midi_reset", "Panic then reset the entire destination. Confirm equipment compatibility first.", "session", "mode"),
        new("midi_close", "Silence and release the destination, including a faulted port.", "session")
    }.ToDictionary(t => t.Name);

    private static object Property(string key) => key switch
    {
        "events" => Batch,
        "mode" => new { type = "string", @enum = new[] { "gm", "xg", "gs" } },
        "transport" => new { type = "string", @enum = new[] { "loopback", "alsa", "qemu" } },
        _ => StringField
    };

    public IEnumerable<McpOperation> Tools => Operations.Values.Select(t => new McpOperation(
        t.Name, t.Description, JsonSerializer.SerializeToElement(Schema(t.Args.ToDictionary(a => a, Property))),
        t.Name, "client"));

    public async ValueTask<JsonElement> CallAsync(string operationId, JsonElement input, RequestIdentity caller, CancellationToken ct)
    {
        object result;
        try
        {
            ct.ThrowIfCancellationRequested();
            if (!Operations.TryGetValue(operationId, out var tool)) throw new FormatException();
            Messages.Fields(input, tool.Args);
            MidiSession session;
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                if (operationId is "midi_open" or "midi_list_ports")
                    return JsonSerializer.SerializeToElement(Dispatch(operationId, input));
                if (current == null || Messages.Text(input, "session") != current.Id ||
                    (current.Closed && operationId != "midi_status"))
                    return JsonSerializer.SerializeToElement(Error("invalid_session", "No matching active session."));
                session = current;
            }
            // Do not serialize independent MCP requests behind a long direct send.
            result = operationId == "midi_send"
                ? await session.SendBatch(Messages.Batch(input.GetProperty("events")), ct).ConfigureAwait(false)
                : session.Call(operationId, input);
        }
        catch (FormatException) { result = Error("invalid_input", "Check field names, types and MIDI ranges."); }
        return JsonSerializer.SerializeToElement(result);
    }

    private static object Error(string code, string message) => new { ok = false, version = Version, error = new { code, message } };

    private object Dispatch(string name, JsonElement input)
    {
        if (name == "midi_list_ports")
            return new { ok = true, version = Version, ports = ports.Values.Select(p => new { port = p.Alias, transport = p.Transport }) };
        if (name == "midi_open")
        {
            if (current is { Closed: false }) return Error("busy", "Close the existing session first.");
            if (!ports.TryGetValue(Messages.Text(input, "port"), out var port) ||
                port.Transport != Messages.Text(input, "transport"))
                return Error("unknown_port", "Use an exact port and transport from midi_list_ports.");
            try { current = new MidiSession(directory, port, journalFactory); }
            catch (Exception) { return Error("journal_failed", "Could not create the MIDI journal."); }
            return current.Open(factory);
        }

        throw new FormatException();
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            if (current is { Closed: false }) current.Close();
        }
    }
}
