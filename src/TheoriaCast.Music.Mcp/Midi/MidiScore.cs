using System.Buffers.Binary;

namespace TheoriaCast.Music.Mcp.Midi;

internal sealed record TimedMessage(long Tick, long DueUs, byte[] Bytes);
internal sealed record MidiScore(List<TimedMessage> Events, long DurationUs)
{
    private sealed record Entry(long Tick, int Tempo = 0, byte[]? Bytes = null);

    public static MidiScore Parse(byte[] smf)
    {
        var file = new Reader(smf);
        if (smf.Length > 4_194_304 || !file.Take(4).SequenceEqual("MThd"u8) || file.Length() != 6)
            throw new FormatException();
        int format = file.Word(), tracks = file.Word(), division = file.Word();
        if (format > 1 || tracks is < 1 or > 128 || (format == 0 && tracks != 1) ||
            division is 0 or > 32767) throw new FormatException();

        var entries = new List<Entry>();
        int count = 0;
        for (int i = 0; i < tracks; ++i)
        {
            if (!file.Take(4).SequenceEqual("MTrk"u8)) throw new FormatException();
            int length = file.Length();
            ParseTrack(new Reader(file.Take(length)), entries, ref count);
        }
        if (!file.Done) throw new FormatException();

        // Stable sort retains track and event order for simultaneous messages.
        int tempo = 500_000;
        long previous = 0, numerator = 0;
        var output = new List<TimedMessage>();
        foreach (var e in entries.OrderBy(e => e.Tick))
        {
            long delta = e.Tick - previous;
            const long dayUs = 86_400_000_000;
            if (delta > (dayUs * division - numerator) / tempo) throw new FormatException();
            numerator += delta * tempo;
            previous = e.Tick;
            if (e.Tempo != 0) tempo = e.Tempo;
            if (e.Bytes != null) output.Add(new(e.Tick, numerator / division, e.Bytes));
        }
        return new(output, numerator / division);
    }

    private static void ParseTrack(Reader track, List<Entry> entries, ref int count)
    {
        byte running = 0;
        long tick = 0;
        while (!track.Done)
        {
            if (++count > 100_000) throw new FormatException();
            tick += track.Variable();
            byte status = track.Peek();
            if (status >= 128)
            {
                track.Next();
                running = status < 0xF0 ? status : (byte)0;
            }
            else if (running != 0) status = running;
            else throw new FormatException();

            if (status == 0xFF)
            {
                int type = track.Data();
                var meta = track.Take(track.Variable());
                if (type == 0x2F)
                {
                    if (!meta.IsEmpty || !track.Done) throw new FormatException();
                    entries.Add(new(tick));
                    return;
                }
                if (type == 0x51)
                {
                    if (meta.Length != 3) throw new FormatException();
                    int tempo = meta[0] << 16 | meta[1] << 8 | meta[2];
                    if (tempo == 0) throw new FormatException();
                    entries.Add(new(tick, tempo));
                }
            }
            else if (status == 0xF0)
            {
                var payload = track.Take(track.Variable());
                if (payload.Length >= 65536) throw new FormatException();
                byte[] bytes = [0xF0, .. payload];
                Messages.CheckSysEx(bytes);
                entries.Add(new(tick, Bytes: bytes));
            }
            else if (status < 0xF0)
            {
                byte first = track.Data();
                byte[] bytes = status is >= 0xC0 and < 0xE0
                    ? [status, first] : [status, first, track.Data()];
                entries.Add(new(tick, Bytes: bytes));
            }
            else throw new FormatException();
        }
        throw new FormatException(); // mandatory end-of-track
    }

    private ref struct Reader(ReadOnlySpan<byte> source)
    {
        private ReadOnlySpan<byte> rest = source;
        public bool Done => rest.IsEmpty;
        public byte Peek() => !Done ? rest[0] : throw new FormatException();
        public byte Next() => Take(1)[0];
        public byte Data()
        {
            byte b = Next();
            return b < 128 ? b : throw new FormatException();
        }
        public ReadOnlySpan<byte> Take(int count)
        {
            if ((uint)count > (uint)rest.Length) throw new FormatException();
            var part = rest[..count];
            rest = rest[count..];
            return part;
        }
        public int Word() => BinaryPrimitives.ReadUInt16BigEndian(Take(2));
        public int Length() => BinaryPrimitives.ReadInt32BigEndian(Take(4));
        public int Variable()
        {
            int value = 0;
            for (int i = 0; i < 4; ++i)
            {
                var b = Next();
                value = (value << 7) | (b & 127);
                if (b < 128) return value;
            }
            throw new FormatException();
        }
    }
}
