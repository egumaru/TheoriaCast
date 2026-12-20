using System.Runtime.InteropServices;

namespace TheoriaCast.Music.Mcp.Midi;

// ALSA's sequencer exposes writable virtual ports and hardware MIDI with the
// same client:port addressing. Keep the subscription to detect a vanished peer.
internal sealed class AlsaPort : IMidiOutput
{
    private const string Lib = "libasound.so.2";
    private const int Output = 1, Nonblocking = 1, Read = 1, SubsRead = 32;
    private const int Application = 1 << 20, MidiGeneric = 2;
    private const byte Direct = 253;
    private readonly byte[] sender, receiver;
    private nint seq, subscription, encoder;

    public AlsaPort(string address)
    {
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64) throw new PlatformNotSupportedException();
        if (address.Split(':') is not [var clientText, var portText] ||
            !byte.TryParse(clientText, out byte client) || !byte.TryParse(portText, out byte port) ||
            client is 0 or >= 253 || port >= 253)
            throw new ArgumentException("Expected a unicast ALSA client:port.");
        receiver = [client, port];
        try
        {
            Require(snd_seq_open(out seq, "default", Output, Nonblocking));
            Require(snd_seq_set_client_name(seq, "TheoriaCast Music"));
            int source = Require(snd_seq_create_simple_port(seq, "MIDI Out", Read | SubsRead, Application | MidiGeneric));
            sender = [checked((byte)Require(snd_seq_client_id(seq))), checked((byte)source)];
            Require(snd_seq_connect_to(seq, source, client, port));
            Require(snd_seq_port_subscribe_malloc(out subscription));
            snd_seq_port_subscribe_set_sender(subscription, sender);
            snd_seq_port_subscribe_set_dest(subscription, receiver);
            Require(snd_midi_event_new(65537, out encoder));
            Check();
        }
        catch { Dispose(); throw; }
    }

    private static int Require(int rc) => rc < 0 ? throw new IOException($"ALSA error {rc}.") : rc;

    public void Check()
    {
        ObjectDisposedException.ThrowIf(seq == 0, this);
        Require(snd_seq_get_port_subscription(seq, subscription));
    }

    public void Write(byte[] bytes)
    {
        Check();
        // libasound encodes the payload, including the pointer into the encoder's
        // SysEx buffer. Keep it valid through the synchronous direct write.
        byte[] ev = new byte[64];
        snd_midi_event_reset_encode(encoder);
        if (snd_midi_event_encode(encoder, bytes, bytes.Length, ev) != bytes.Length || ev[0] == 255)
            throw new IOException("ALSA did not encode a complete MIDI message.");
        // snd_seq_event_t ABI: queue at 3, source at 12, destination at 14.
        ev[3] = Direct;
        sender.CopyTo(ev, 12);
        receiver.CopyTo(ev, 14);
        int size = Require(snd_seq_event_output_direct(seq, ev));
        if (size != 28 + (bytes[0] == 0xF0 ? bytes.Length : 0))
            throw new IOException("ALSA short write.");
    }

    public void Dispose()
    {
        if (encoder != 0) { snd_midi_event_free(encoder); encoder = 0; }
        if (subscription != 0) { snd_seq_port_subscribe_free(subscription); subscription = 0; }
        if (seq != 0)
        {
            int result = snd_seq_close(seq);
            seq = 0;
            Require(result);
        }
    }

    [DllImport(Lib)] private static extern int snd_seq_open(out nint handle, string name, int streams, int mode);
    [DllImport(Lib)] private static extern int snd_seq_close(nint handle);
    [DllImport(Lib)] private static extern int snd_seq_set_client_name(nint handle, string name);
    [DllImport(Lib)] private static extern int snd_seq_client_id(nint handle);
    [DllImport(Lib)] private static extern int snd_seq_create_simple_port(nint handle, string name, int caps, int type);
    [DllImport(Lib)] private static extern int snd_seq_connect_to(nint handle, int source, int client, int port);
    [DllImport(Lib)] private static extern int snd_seq_port_subscribe_malloc(out nint subscription);
    [DllImport(Lib)] private static extern void snd_seq_port_subscribe_free(nint subscription);
    [DllImport(Lib)] private static extern void snd_seq_port_subscribe_set_sender(nint subscription, byte[] address);
    [DllImport(Lib)] private static extern void snd_seq_port_subscribe_set_dest(nint subscription, byte[] address);
    [DllImport(Lib)] private static extern int snd_seq_get_port_subscription(nint handle, nint subscription);
    [DllImport(Lib)] private static extern int snd_midi_event_new(nuint size, out nint encoder);
    [DllImport(Lib)] private static extern void snd_midi_event_free(nint encoder);
    [DllImport(Lib)] private static extern void snd_midi_event_reset_encode(nint encoder);
    [DllImport(Lib)] private static extern nint snd_midi_event_encode(nint encoder, byte[] bytes, nint size, [Out] byte[] ev);
    [DllImport(Lib)] private static extern int snd_seq_event_output_direct(nint handle, byte[] ev);
}
