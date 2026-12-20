using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace AuditManager.Import;

/// <summary>
/// Decoder for the "event_logs.db" files written by another logging mod. Its schema:
/// <c>event_logs(id, log_type, player_uid, timestamp TEXT 'yyyy-MM-dd HH:mm:ss.fff', data_blob protobuf, entity_snapshot)</c>.
/// The blob layout was worked out from the data (there is no .proto). Per log type:
/// <list type="bullet">
/// <item>0 block: 1 code, 2/3/4 x/y/z, 5 = 1 when placed (absent = broken), 6 block entity tree bytes, 7 related position</item>
/// <item>1 entity: 1 code, 2/3/4 x/y/z, 5 = 0 killed / 3 mounted / 4 dismounted, 6 damage type, 8 entity id; snapshot column</item>
/// <item>3 item: 1 code, 2 quantity, 3/4/5 x/y/z, 6 = 1 when dropped (absent = picked up), 7 attribute bytes</item>
/// <item>4 container: 1 container code, 2/3/4 x/y/z, 5 stacks put in, 6 stacks taken out, 7 block entity tree,
///   8 related positions, 9 = 1 for an entity container, 10 its entity id</item>
/// </list>
/// Stacks: 1 code, 2 quantity, 3 litres (float, liquids only), 4 attribute bytes (TreeAttribute.ToBytes).
/// </summary>
public static class EventLogsFormat
{
    public const int TypeBlock = 0;
    public const int TypeEntity = 1;
    public const int TypeItem = 3;
    public const int TypeContainer = 4;

    public const int EntityKilled = 0;
    public const int EntityMounted = 3;
    public const int EntityDismounted = 4;

    public sealed class SourceStack
    {
        public string Code = "";
        public int Quantity;
        public float Litres;
        public byte[]? Attributes;
    }

    public sealed class SourceEvent
    {
        public long Id;
        public int Type;
        public string PlayerUid = "";
        public long TimestampMs;
        public string Code = "";
        public int X, Y, Z;
        /// <summary>Type 0: placed. Type 3: dropped. Type 1: the entity event kind.</summary>
        public int Flag;
        public int Quantity;
        public string? DamageType;
        public long EntityId;
        public bool IsEntityContainer;
        public byte[]? BlockEntityTree;
        public byte[]? Attributes;
        public byte[]? EntitySnapshot;
        public (int X, int Y, int Z)? Related;
        public readonly List<SourceStack> Put = new();
        public readonly List<SourceStack> Taken = new();
    }

    /// <summary>Parses the timestamp text. The source writes UTC (SQLite CURRENT_TIMESTAMP style) unless told otherwise.</summary>
    public static long ParseTimestamp(string text, double utcOffsetHours)
    {
        var dt = DateTime.ParseExact(text.Trim(), new[] { "yyyy-MM-dd HH:mm:ss.fff", "yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd HH:mm:ss.FFFFFFF" },
            CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);
        return new DateTimeOffset(dt, TimeSpan.Zero).ToUnixTimeMilliseconds() - (long)(utcOffsetHours * 3_600_000);
    }

    public static SourceEvent Decode(long id, int type, string playerUid, long timestampMs, byte[] blob, byte[]? snapshot)
    {
        var e = new SourceEvent { Id = id, Type = type, PlayerUid = playerUid, TimestampMs = timestampMs, EntitySnapshot = snapshot };
        var r = new ProtoReader(blob);
        while (r.Next(out int field, out int wire))
        {
            switch (type, field)
            {
                case (_, 1) when wire == 2: e.Code = r.String(); break;

                case (TypeItem, 2): e.Quantity = (int)r.Varint(); break;
                case (TypeItem, 3): e.X = (int)r.Varint(); break;
                case (TypeItem, 4): e.Y = (int)r.Varint(); break;
                case (TypeItem, 5): e.Z = (int)r.Varint(); break;
                case (TypeItem, 6): e.Flag = (int)r.Varint(); break;
                case (TypeItem, 7) when wire == 2: e.Attributes = r.Bytes(); break;

                case (_, 2) when wire == 0: e.X = (int)r.Varint(); break;
                case (_, 3) when wire == 0: e.Y = (int)r.Varint(); break;
                case (_, 4) when wire == 0: e.Z = (int)r.Varint(); break;

                case (TypeBlock, 5): e.Flag = (int)r.Varint(); break;
                case (TypeBlock, 6) when wire == 2: e.BlockEntityTree = r.Bytes(); break;
                case (TypeBlock, 7) when wire == 2: e.Related = Position(r.Bytes()); break;

                case (TypeEntity, 5): e.Flag = (int)r.Varint(); break;
                case (TypeEntity, 6) when wire == 2: e.DamageType = r.String(); break;
                case (TypeEntity, 8): e.EntityId = (long)r.Varint(); break;

                case (TypeContainer, 5) when wire == 2: e.Put.Add(Stack(r.Bytes())); break;
                case (TypeContainer, 6) when wire == 2: e.Taken.Add(Stack(r.Bytes())); break;
                case (TypeContainer, 7) when wire == 2: e.BlockEntityTree = r.Bytes(); break;
                case (TypeContainer, 9): e.IsEntityContainer = r.Varint() != 0; break;
                case (TypeContainer, 10): e.EntityId = (long)r.Varint(); break;

                default: r.Skip(wire); break;
            }
        }
        return e;
    }

    private static SourceStack Stack(byte[] bytes)
    {
        var s = new SourceStack();
        var r = new ProtoReader(bytes);
        while (r.Next(out int field, out int wire))
        {
            switch (field)
            {
                case 1 when wire == 2: s.Code = r.String(); break;
                case 2 when wire == 0: s.Quantity = (int)r.Varint(); break;
                case 3 when wire == 5: s.Litres = r.Float(); break;
                case 4 when wire == 2: s.Attributes = r.Bytes(); break;
                default: r.Skip(wire); break;
            }
        }
        return s;
    }

    private static (int, int, int) Position(byte[] bytes)
    {
        int x = 0, y = 0, z = 0;
        var r = new ProtoReader(bytes);
        while (r.Next(out int field, out int wire))
        {
            if (wire != 0) { r.Skip(wire); continue; }
            int v = (int)r.Varint();
            if (field == 1) x = v; else if (field == 2) y = v; else if (field == 3) z = v;
        }
        return (x, y, z);
    }

    /// <summary>Minimal protobuf wire reader.</summary>
    private ref struct ProtoReader
    {
        private readonly ReadOnlySpan<byte> data;
        private int pos;

        public ProtoReader(byte[] data)
        {
            this.data = data;
            pos = 0;
        }

        public bool Next(out int field, out int wire)
        {
            field = wire = 0;
            if (pos >= data.Length) return false;
            ulong key = Varint();
            field = (int)(key >> 3);
            wire = (int)(key & 7);
            return true;
        }

        public ulong Varint()
        {
            ulong result = 0;
            for (int shift = 0; shift < 64; shift += 7)
            {
                if (pos >= data.Length) throw new FormatException("truncated varint");
                byte b = data[pos++];
                result |= (ulong)(b & 0x7f) << shift;
                if (b < 0x80) return result;
            }
            throw new FormatException("varint too long");
        }

        public byte[] Bytes()
        {
            int len = checked((int)Varint());
            if (len < 0 || pos + len > data.Length) throw new FormatException("truncated field");
            var bytes = data.Slice(pos, len).ToArray();
            pos += len;
            return bytes;
        }

        public string String() => Encoding.UTF8.GetString(Bytes());

        public float Float()
        {
            if (pos + 4 > data.Length) throw new FormatException("truncated float");
            float f = BitConverter.ToSingle(data.Slice(pos, 4));
            pos += 4;
            return f;
        }

        public void Skip(int wire)
        {
            switch (wire)
            {
                case 0: Varint(); break;
                case 1: pos += 8; break;
                case 2: { int len = checked((int)Varint()); pos += len; break; }
                case 5: pos += 4; break;
                default: throw new FormatException("unsupported wire type " + wire);
            }
            if (pos > data.Length) throw new FormatException("truncated field");
        }
    }
}
