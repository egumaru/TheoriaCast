using System.Net.Sockets;

namespace TheoriaCast.Music.Mcp.Midi;

public sealed record MidiPort(string Id, string Transport, string? Target = null)
{
    public bool Physical { get; init; }
    public int BytesPerSecond { get; init; } = 2000;
    internal const string Warning = "experimental-unverified:";
    internal string Alias => Physical ? Warning + Id : Id;
}

internal interface IMidiOutput : IDisposable
{
    void Check();
    void Write(byte[] bytes);
    // Zero means an atomic transport message. A paced transport accepts
    // SysEx fragments, including an isolated F7 on interruption.
    int FragmentSize => 0;
}

internal static class MidiPorts
{
    public static IMidiOutput Open(MidiPort port) => port.Transport switch
    {
        "loopback" when port.Target is null => new Loopback(),
        "alsa" when OperatingSystem.IsLinux() && port.Target is not null => new AlsaPort(port.Target, port.Physical),
        "qemu" when OperatingSystem.IsLinux() && Path.IsPathFullyQualified(port.Target ?? "") =>
            new SerialBridge(port.Target!),
        _ => throw new IOException("Unsupported MIDI transport or invalid target.")
    };

    private sealed class Loopback : IMidiOutput
    {
        // One bounded packet at a time. Require a full round trip.
        private readonly MemoryStream receiver = new(65536);
        public void Check() => ObjectDisposedException.ThrowIf(!receiver.CanWrite, this);
        public void Write(byte[] bytes)
        {
            receiver.SetLength(0);
            receiver.Write(bytes);
            receiver.Position = 0;
            Span<byte> chunk = stackalloc byte[512];
            int received = 0;
            for (int n; (n = receiver.Read(chunk)) != 0; received += n)
                if (!chunk[..n].SequenceEqual(bytes.AsSpan(received, n))) throw new IOException();
            if (received != bytes.Length) throw new IOException();
        }
        public void Dispose() => receiver.Dispose();
    }

    private sealed class SerialBridge : IMidiOutput
    {
        public int FragmentSize => 3;
        private readonly Socket stream = new(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        public SerialBridge(string path)
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                stream.ConnectAsync(new UnixDomainSocketEndPoint(path), timeout.Token)
                    .AsTask().GetAwaiter().GetResult();
                stream.Blocking = false;
                Check();
            }
            catch { stream.Dispose(); throw; }
        }

        public void Check()
        {
            // This chardev is output-only. An EOF, error or unexpected inbound data
            // invalidates the connection rather than hiding a remote hangup.
            if (stream.Poll(0, SelectMode.SelectRead) || stream.Poll(0, SelectMode.SelectError))
                throw new IOException("Serial stream ended or is not output-only.");
        }

        public void Write(byte[] bytes)
        {
            Check();
            // A Unix socket can absorb a burst much faster than the emulated UART.
            // Never catch up by bursting after a deschedule. Include the last group
            // so that close does not discard pending panic controllers.
            for (int offset = 0; offset < bytes.Length; offset += 3)
            {
                int count = Math.Min(3, bytes.Length - offset);
                if (stream.Send(bytes, offset, count, SocketFlags.None) != count)
                    throw new IOException("Incomplete MIDI frame.");
                Thread.Sleep(1);
                Check();
            }
        }

        public void Dispose() => stream.Dispose();
    }
}
