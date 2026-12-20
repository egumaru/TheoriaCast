using System.Text.Json;

namespace TheoriaCast.Music.Mcp.Midi;

internal static class Messages
{
    public static void Fields(JsonElement obj, params string[] fields)
    {
        if (obj.ValueKind != JsonValueKind.Object) throw new FormatException();
        var required = new HashSet<string>(fields, StringComparer.Ordinal);
        try
        {
            foreach (var field in obj.EnumerateObject())
                if (!required.Remove(field.Name)) throw new FormatException();
        }
        catch (InvalidOperationException ex) { throw new FormatException("Invalid JSON field.", ex); }
        if (required.Count != 0) throw new FormatException();
    }

    public static string Text(JsonElement obj, string name)
    {
        try
        {
            return obj.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString()! : throw new FormatException();
        }
        catch (InvalidOperationException ex) { throw new FormatException("Invalid JSON string.", ex); }
    }

    public static byte[][] Batch(JsonElement events)
    {
        if (events.ValueKind != JsonValueKind.Array || events.GetArrayLength() is < 1 or > 256)
            throw new FormatException();
        int total = 0;
        var result = new List<byte[]>();
        foreach (var item in events.EnumerateArray())
        {
            var bytes = Encode(item);
            total += bytes.Length;
            if (total > 1_048_576) throw new FormatException();
            result.Add(bytes);
        }
        return result.ToArray();
    }

    private static byte[] Encode(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object) throw new FormatException();
        int Number(string name, int max = 127) =>
            item.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number &&
            v.TryGetInt32(out int n) && n >= 0 && n <= max ? n : throw new FormatException();
        string type = Text(item, "type");
        if (type == "sysex")
        {
            Fields(item, "type", "hex");
            string hex = Text(item, "hex");
            if (hex.Length > 196_608) throw new FormatException();
            var bytes = Convert.FromHexString(hex.Replace(" ", ""));
            CheckSysEx(bytes);
            return bytes;
        }
        int channel = Number("channel", 16) - 1;
        if (channel < 0) throw new FormatException();
        switch (type)
        {
            case "note_on":
            case "note_off":
                Fields(item, "type", "channel", "note", "velocity");
                return [(byte)((type == "note_on" ? 0x90 : 0x80) | channel),
                        (byte)Number("note"), (byte)Number("velocity")];
            case "cc":
                Fields(item, "type", "channel", "controller", "value");
                return [(byte)(0xB0 | channel), (byte)Number("controller"), (byte)Number("value")];
            case "program_change":
                Fields(item, "type", "channel", "program");
                return [(byte)(0xC0 | channel), (byte)Number("program")];
            case "pitch_bend":
                Fields(item, "type", "channel", "value");
                int value = Number("value", 16383);
                return [(byte)(0xE0 | channel), (byte)(value & 127), (byte)(value >> 7)];
            default:
                throw new FormatException();
        }
    }

    public static void CheckSysEx(ReadOnlySpan<byte> message)
    {
        if (message.Length is < 2 or > 65536 || message[0] != 0xF0 || message[^1] != 0xF7 ||
            message[1..^1].ContainsAnyInRange((byte)128, byte.MaxValue))
            throw new FormatException();
    }

    public static byte[] Reset(string mode) => mode switch
    {
        "gm" => [0xF0, 0x7E, 0x7F, 0x09, 0x01, 0xF7],
        "xg" => [0xF0, 0x43, 0x10, 0x4C, 0x00, 0x00, 0x7E, 0x00, 0xF7],
        "gs" => [0xF0, 0x41, 0x10, 0x42, 0x12, 0x40, 0x00, 0x7F, 0x00, 0x41, 0xF7],
        _ => throw new FormatException()
    };
}
