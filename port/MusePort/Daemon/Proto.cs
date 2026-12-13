using System.IO;

namespace MusePort.Daemon;

/// <summary>Minimal protobuf writer/reader for the noise transport schemas.</summary>
public static class Proto
{
    public sealed class Writer
    {
        private readonly List<byte> _b = new();

        public Writer Varint(ulong v)
        {
            while (v > 0x7f) { _b.Add((byte)((v & 0x7f) | 0x80)); v >>= 7; }
            _b.Add((byte)v);
            return this;
        }

        public Writer Tag(int field, int wire) => Varint((ulong)((field << 3) | wire));

        public Writer Bytes(int field, byte[] data)
        {
            Tag(field, 2);
            Varint((ulong)data.Length);
            _b.AddRange(data);
            return this;
        }

        public Writer String(int field, string s) => Bytes(field, System.Text.Encoding.UTF8.GetBytes(s));

        public Writer Int64(int field, long v) => Tag(field, 0).Varint(unchecked((ulong)v));

        public Writer UInt32(int field, uint v) => Tag(field, 0).Varint(v);

        public Writer Bool(int field, bool v)
        {
            if (!v) return this; // proto3 default omission (encoder in bundle omits false)
            Tag(field, 0);
            Varint(1);
            return this;
        }

        public Writer Enum(int field, int v) => Tag(field, 0).Varint((ulong)v);

        public byte[] Done() => _b.ToArray();
    }

    public sealed class Reader
    {
        private readonly Dictionary<int, List<object>> _fields = new();
        private int _i;

        public Reader(byte[] buf)
        {
            while (_i < buf.Length)
            {
                var tag = ReadVarint(buf);
                var field = (int)(tag >> 3);
                var wire = (int)(tag & 7);
                object value = wire switch
                {
                    0 => ReadVarint(buf),
                    2 => ReadBytes(buf),
                    5 => ReadFixed(buf, 4),
                    1 => ReadFixed(buf, 8),
                    _ => throw new InvalidDataException($"bad wire type {wire}"),
                };
                if (!_fields.TryGetValue(field, out var list)) _fields[field] = list = new List<object>();
                list.Add(value);
            }
        }

        private ulong ReadVarint(byte[] buf)
        {
            ulong v = 0; var shift = 0;
            while (true)
            {
                var b = buf[_i++];
                v |= (ulong)(b & 0x7f) << shift;
                if ((b & 0x80) == 0) break;
                shift += 7;
            }
            return v;
        }

        private byte[] ReadBytes(byte[] buf)
        {
            var len = (int)ReadVarint(buf);
            var data = buf[_i..(_i + len)];
            _i += len;
            return data;
        }

        private byte[] ReadFixed(byte[] buf, int n)
        {
            var data = buf[_i..(_i + n)];
            _i += n;
            return data;
        }

        public bool Has(int field) => _fields.ContainsKey(field);
        public ulong Varint(int field, ulong def = 0) =>
            _fields.TryGetValue(field, out var l) && l.Count > 0 && l[^1] is ulong u ? u : def;
        public byte[] Bytes(int field) =>
            _fields.TryGetValue(field, out var l) && l.Count > 0 && l[^1] is byte[] b ? b : Array.Empty<byte>();
        public List<byte[]> AllBytes(int field) =>
            _fields.TryGetValue(field, out var l) ? l.OfType<byte[]>().ToList() : new List<byte[]>();
        public string Str(int field) => System.Text.Encoding.UTF8.GetString(Bytes(field));
    }
}
