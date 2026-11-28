using System;
using System.Buffers.Binary;
using System.IO;

namespace SpanCoder.Shell
{
    internal static class EmbeddedFallbackFontBuilder
    {
        public static byte[] CreateFallbackMinimalTrueTypeFont()
        {
            using var ms = new MemoryStream();
            using var writer = new BinaryWriter(ms);

            ushort numTables = 7;
            writer.Write(new byte[] { 0x00, 0x01, 0x00, 0x00 });
            WriteUInt16BE(writer, numTables);
            WriteUInt16BE(writer, 64);
            WriteUInt16BE(writer, 2);
            WriteUInt16BE(writer, 48);

            byte[] headTable = CreateHeadTable();
            byte[] hheaTable = CreateHheaTable();
            byte[] maxpTable = CreateMaxpTable();
            byte[] hmtxTable = CreateHmtxTable();
            byte[] cmapTable = CreateCmapTable();
            byte[] glyfTable = CreateGlyfTable(out byte[] locaTable);

            var tables = new (string Tag, byte[] Data)[]
            {
                ("cmap", cmapTable),
                ("glyf", glyfTable),
                ("head", headTable),
                ("hhea", hheaTable),
                ("hmtx", hmtxTable),
                ("loca", locaTable),
                ("maxp", maxpTable)
            };

            int currentOffset = 12 + numTables * 16;
            foreach (var t in tables)
            {
                writer.Write(System.Text.Encoding.ASCII.GetBytes(t.Tag));
                WriteUInt32BE(writer, 0);
                WriteUInt32BE(writer, (uint)currentOffset);
                WriteUInt32BE(writer, (uint)t.Data.Length);
                currentOffset += (t.Data.Length + 3) & ~3;
            }

            foreach (var t in tables)
            {
                writer.Write(t.Data);
                int pad = ((t.Data.Length + 3) & ~3) - t.Data.Length;
                for (int p = 0; p < pad; p++) writer.Write((byte)0);
            }

            return ms.ToArray();
        }

        private static byte[] CreateHeadTable()
        {
            byte[] b = new byte[54];
            BinaryPrimitives.WriteInt32BigEndian(b.AsSpan(0, 4), 0x00010000);
            BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(18, 2), 1000);
            BinaryPrimitives.WriteInt16BigEndian(b.AsSpan(50, 2), 1);
            return b;
        }

        private static byte[] CreateHheaTable()
        {
            byte[] b = new byte[36];
            BinaryPrimitives.WriteInt32BigEndian(b.AsSpan(0, 4), 0x00010000);
            BinaryPrimitives.WriteInt16BigEndian(b.AsSpan(4, 2), 800);
            BinaryPrimitives.WriteInt16BigEndian(b.AsSpan(6, 2), -200);
            BinaryPrimitives.WriteInt16BigEndian(b.AsSpan(8, 2), 0);
            BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(34, 2), 2);
            return b;
        }

        private static byte[] CreateMaxpTable()
        {
            byte[] b = new byte[32];
            BinaryPrimitives.WriteInt32BigEndian(b.AsSpan(0, 4), 0x00010000);
            BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(4, 2), 2);
            return b;
        }

        private static byte[] CreateHmtxTable()
        {
            byte[] b = new byte[8];
            BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(0, 2), 500);
            BinaryPrimitives.WriteInt16BigEndian(b.AsSpan(2, 2), 0);
            BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(4, 2), 600);
            BinaryPrimitives.WriteInt16BigEndian(b.AsSpan(6, 2), 50);
            return b;
        }

        private static byte[] CreateCmapTable()
        {
            using var ms = new MemoryStream();
            using var w = new BinaryWriter(ms);

            WriteUInt16BE(w, 0);
            WriteUInt16BE(w, 1);
            WriteUInt16BE(w, 3);
            WriteUInt16BE(w, 1);
            WriteUInt32BE(w, 12);

            WriteUInt16BE(w, 4);
            WriteUInt16BE(w, 32);
            WriteUInt16BE(w, 0);
            WriteUInt16BE(w, 4);
            WriteUInt16BE(w, 4);
            WriteUInt16BE(w, 1);
            WriteUInt16BE(w, 0);

            WriteUInt16BE(w, 65);
            WriteUInt16BE(w, 0xFFFF);
            WriteUInt16BE(w, 0);

            WriteUInt16BE(w, 65);
            WriteUInt16BE(w, 0xFFFF);

            WriteUInt16BE(w, unchecked((ushort)(1 - 65)));
            WriteUInt16BE(w, 1);

            WriteUInt16BE(w, 0);
            WriteUInt16BE(w, 0);

            return ms.ToArray();
        }

        private static byte[] CreateGlyfTable(out byte[] locaTable)
        {
            using var ms = new MemoryStream();
            using var w = new BinaryWriter(ms);

            WriteInt16BE(w, 1);
            WriteInt16BE(w, 0);
            WriteInt16BE(w, 0);
            WriteInt16BE(w, 600);
            WriteInt16BE(w, 800);
            WriteUInt16BE(w, 2);
            WriteUInt16BE(w, 0);

            w.Write((byte)0x01);
            w.Write((byte)0x01);
            w.Write((byte)0x01);

            WriteInt16BE(w, 0);
            WriteInt16BE(w, 300);
            WriteInt16BE(w, 300);

            WriteInt16BE(w, 0);
            WriteInt16BE(w, 800);
            WriteInt16BE(w, -800);

            byte[] glyf = ms.ToArray();

            byte[] loca = new byte[12];
            BinaryPrimitives.WriteInt32BigEndian(loca.AsSpan(0, 4), 0);
            BinaryPrimitives.WriteInt32BigEndian(loca.AsSpan(4, 4), 0);
            BinaryPrimitives.WriteInt32BigEndian(loca.AsSpan(8, 4), glyf.Length);
            locaTable = loca;

            return glyf;
        }

        private static void WriteUInt16BE(BinaryWriter w, ushort val)
        {
            Span<byte> b = stackalloc byte[2];
            BinaryPrimitives.WriteUInt16BigEndian(b, val);
            w.Write(b);
        }

        private static void WriteInt16BE(BinaryWriter w, short val)
        {
            Span<byte> b = stackalloc byte[2];
            BinaryPrimitives.WriteInt16BigEndian(b, val);
            w.Write(b);
        }

        private static void WriteUInt32BE(BinaryWriter w, uint val)
        {
            Span<byte> b = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(b, val);
            w.Write(b);
        }
    }
}
