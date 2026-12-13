using System.Buffers.Binary;
using System.Net;
using System.Text;

namespace GLoop.Core.Mdns;

internal static class DnsType
{
    public const ushort A = 1;
    public const ushort Ptr = 12;
    public const ushort Txt = 16;
    public const ushort Srv = 33;
    public const ushort Any = 255;
}

internal sealed record DnsQuestion(string Name, ushort Type);

internal sealed record DnsRecord(string Name, ushort Type, uint Ttl, byte[] Data, int DataOffset, int DataLength)
{
    public string? PtrTarget { get; init; }
    public ushort SrvPort { get; init; }
    public string? SrvTarget { get; init; }
    public IPAddress? Address { get; init; }
}

/// <summary>Lectura y escritura mínima de paquetes DNS para mDNS / DNS-SD.</summary>
internal static class DnsMessage
{
    // ----------------------------------------------------------------- lectura

    public static (bool isResponse, List<DnsQuestion> questions, List<DnsRecord> records) Parse(byte[] buf)
    {
        var questions = new List<DnsQuestion>();
        var records = new List<DnsRecord>();
        if (buf.Length < 12) return (false, questions, records);

        ushort flags = BinaryPrimitives.ReadUInt16BigEndian(buf.AsSpan(2));
        int qd = BinaryPrimitives.ReadUInt16BigEndian(buf.AsSpan(4));
        int an = BinaryPrimitives.ReadUInt16BigEndian(buf.AsSpan(6));
        int ns = BinaryPrimitives.ReadUInt16BigEndian(buf.AsSpan(8));
        int ar = BinaryPrimitives.ReadUInt16BigEndian(buf.AsSpan(10));
        bool isResponse = (flags & 0x8000) != 0;
        int pos = 12;

        for (int i = 0; i < qd; i++)
        {
            string name = ReadName(buf, ref pos);
            if (pos + 4 > buf.Length) return (isResponse, questions, records);
            ushort type = BinaryPrimitives.ReadUInt16BigEndian(buf.AsSpan(pos));
            pos += 4;
            questions.Add(new DnsQuestion(name, type));
        }

        int total = an + ns + ar;
        for (int i = 0; i < total; i++)
        {
            string name = ReadName(buf, ref pos);
            if (pos + 10 > buf.Length) break;
            ushort type = BinaryPrimitives.ReadUInt16BigEndian(buf.AsSpan(pos));
            uint ttl = BinaryPrimitives.ReadUInt32BigEndian(buf.AsSpan(pos + 4));
            int rdlen = BinaryPrimitives.ReadUInt16BigEndian(buf.AsSpan(pos + 8));
            pos += 10;
            if (pos + rdlen > buf.Length) break;
            int rdStart = pos;

            var record = new DnsRecord(name, type, ttl, buf, rdStart, rdlen);
            switch (type)
            {
                case DnsType.Ptr:
                {
                    int p = rdStart;
                    record = record with { PtrTarget = ReadName(buf, ref p) };
                    break;
                }
                case DnsType.Srv when rdlen >= 7:
                {
                    int p = rdStart + 6;
                    record = record with
                    {
                        SrvPort = BinaryPrimitives.ReadUInt16BigEndian(buf.AsSpan(rdStart + 4)),
                        SrvTarget = ReadName(buf, ref p),
                    };
                    break;
                }
                case DnsType.A when rdlen == 4:
                    record = record with { Address = new IPAddress(buf.AsSpan(rdStart, 4)) };
                    break;
            }
            records.Add(record);
            pos = rdStart + rdlen;
        }
        return (isResponse, questions, records);
    }

    private static string ReadName(byte[] buf, ref int pos)
    {
        var labels = new List<string>();
        int jumps = 0;
        int cursor = pos;
        bool jumped = false;

        while (cursor < buf.Length)
        {
            byte len = buf[cursor];
            if (len == 0)
            {
                cursor++;
                break;
            }
            if ((len & 0xC0) == 0xC0)
            {
                if (cursor + 1 >= buf.Length || ++jumps > 20) break;
                int target = ((len & 0x3F) << 8) | buf[cursor + 1];
                if (!jumped) pos = cursor + 2;
                jumped = true;
                cursor = target;
                continue;
            }
            cursor++;
            if (cursor + len > buf.Length) break;
            labels.Add(Encoding.UTF8.GetString(buf, cursor, len));
            cursor += len;
        }
        if (!jumped) pos = cursor;
        return string.Join('.', labels);
    }

    // ----------------------------------------------------------------- escritura

    public sealed class Builder
    {
        private readonly List<byte> _bytes = new();
        private int _questions, _answers, _additional;
        private readonly bool _response;
        private readonly List<byte[]> _answerRecords = new();
        private readonly List<byte[]> _additionalRecords = new();
        private readonly List<byte[]> _questionRecords = new();

        public Builder(bool response) => _response = response;

        public int AnswerCount => _answers;

        public Builder Question(string name, ushort type)
        {
            var b = new List<byte>();
            WriteName(b, name);
            WriteU16(b, type);
            WriteU16(b, 1); // IN
            _questionRecords.Add(b.ToArray());
            _questions++;
            return this;
        }

        public Builder Ptr(string name, string target, uint ttl, bool additional = false)
        {
            var rdata = new List<byte>();
            WriteName(rdata, target);
            return Add(name, DnsType.Ptr, ttl, rdata.ToArray(), cacheFlush: false, additional);
        }

        public Builder Srv(string name, string target, ushort port, uint ttl, bool additional = false)
        {
            var rdata = new List<byte>();
            WriteU16(rdata, 0); WriteU16(rdata, 0); WriteU16(rdata, port);
            WriteName(rdata, target);
            return Add(name, DnsType.Srv, ttl, rdata.ToArray(), cacheFlush: true, additional);
        }

        public Builder Txt(string name, uint ttl, bool additional = false)
            => Add(name, DnsType.Txt, ttl, new byte[] { 0 }, cacheFlush: true, additional);

        public Builder A(string name, IPAddress address, uint ttl, bool additional = false)
            => Add(name, DnsType.A, ttl, address.GetAddressBytes(), cacheFlush: true, additional);

        private Builder Add(string name, ushort type, uint ttl, byte[] rdata, bool cacheFlush, bool additional)
        {
            var b = new List<byte>();
            WriteName(b, name);
            WriteU16(b, type);
            WriteU16(b, (ushort)(cacheFlush ? 0x8001 : 0x0001));
            WriteU32(b, ttl);
            WriteU16(b, (ushort)rdata.Length);
            b.AddRange(rdata);
            if (additional) { _additionalRecords.Add(b.ToArray()); _additional++; }
            else { _answerRecords.Add(b.ToArray()); _answers++; }
            return this;
        }

        public byte[] Build()
        {
            _bytes.Clear();
            WriteU16(_bytes, 0);
            WriteU16(_bytes, (ushort)(_response ? 0x8400 : 0x0000));
            WriteU16(_bytes, (ushort)_questions);
            WriteU16(_bytes, (ushort)_answers);
            WriteU16(_bytes, 0);
            WriteU16(_bytes, (ushort)_additional);
            foreach (var q in _questionRecords) _bytes.AddRange(q);
            foreach (var r in _answerRecords) _bytes.AddRange(r);
            foreach (var r in _additionalRecords) _bytes.AddRange(r);
            return _bytes.ToArray();
        }

        private static void WriteName(List<byte> b, string name)
        {
            foreach (var label in name.TrimEnd('.').Split('.'))
            {
                var bytes = Encoding.UTF8.GetBytes(label);
                int len = Math.Min(63, bytes.Length);
                b.Add((byte)len);
                b.AddRange(bytes.AsSpan(0, len).ToArray());
            }
            b.Add(0);
        }

        private static void WriteU16(List<byte> b, ushort v) { b.Add((byte)(v >> 8)); b.Add((byte)v); }
        private static void WriteU32(List<byte> b, uint v) { WriteU16(b, (ushort)(v >> 16)); WriteU16(b, (ushort)v); }
    }
}
