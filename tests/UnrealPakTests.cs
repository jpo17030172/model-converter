using System;
using System.IO;
using System.IO.Compression;
using System.Linq;

namespace ModelConverter
{
    // Original, synthetic fixtures only. No game files are needed for these regression tests.
    public partial class Unreal
    {
        static byte[] TestZlib(byte[] raw)
        {
            using (var s = new MemoryStream())
            {
                s.WriteByte(0x78); s.WriteByte(0x9c);
                using (var z = new DeflateStream(s, CompressionMode.Compress, true))
                    z.Write(raw, 0, raw.Length);
                uint a = 1, b = 0;
                foreach (byte value in raw) { a = (a + value) % 65521; b = (b + a) % 65521; }
                uint sum = b << 16 | a;
                for (int i = 3; i >= 0; i--) s.WriteByte((byte)(sum >> (i * 8)));
                return s.ToArray();
            }
        }

        static Container TestPak(byte[] raw, int method, bool lockedIndex, bool lockedHeader, out MemoryStream stream)
        {
            const int blockSize = 16;
            var blocks = Enumerable.Range(0, (raw.Length + blockSize - 1) / blockSize)
                .Select(i => TestZlib(raw.Skip(i * blockSize).Take(blockSize).ToArray())).ToArray();
            uint flags = 0xc0000000U | (uint)method << 23 | (lockedIndex ? 1U << 22 : 0);
            var index = new MemoryStream();
            using (var w = new BinaryWriter(index)) { w.Write(flags); w.Write(0U); w.Write((uint)raw.Length); }
            var c = new Container { Entries = index.ToArray(), PakMethods = new[] { "Zlib" } };
            stream = new MemoryStream();
            var output = new BinaryWriter(stream);
            output.Write(0L);
            output.Write(method == 0 ? raw.LongLength : blocks.Sum(b => b.LongLength));
            output.Write(raw.LongLength);
            output.Write(method);
            output.Write(new byte[20]);
            if (method != 0)
            {
                output.Write(blocks.Length);
                long at = 57 + 16L * blocks.Length;
                foreach (var block in blocks) { output.Write(at); at += block.Length; output.Write(at); }
            }
            output.Write((byte)(lockedHeader ? 1 : 0)); output.Write(blockSize);
            if (method == 0) output.Write(raw);
            else foreach (var block in blocks) output.Write(block);
            output.Flush(); stream.Position = 0;
            return c;
        }

        static void Verify(bool result, string what)
        {
            if (!result) throw new Exception("FAIL: " + what);
            Console.WriteLine("OK: " + what);
        }

        static void Reject(Action action, string what)
        {
            try { action(); }
            catch (InvalidDataException) { Console.WriteLine("OK: " + what); return; }
            throw new Exception("FAIL: " + what);
        }

        public static void RunPakTests()
        {
            byte[] raw = Enumerable.Range(0, 47).Select(i => (byte)(i * 7)).ToArray();
            for (int method = 0; method <= 1; method++)
            {
                MemoryStream s;
                var c = TestPak(raw, method, false, false, out s);
                using (s)
                {
                    Verify(ReadPak(s, c, 0, 0, -1).SequenceEqual(raw), "PAK full read (method " + method + ")");
                    Verify(ReadPak(s, c, 0, 11, 23).SequenceEqual(raw.Skip(11).Take(23)), "PAK partial read (method " + method + ")");
                    Reject(() => ReadPak(s, c, 0, 44, 10), "reject out-of-bounds range");
                }
                c = TestPak(raw, method, true, false, out s);
                using (s) Reject(() => ReadPak(s, c, 0, 0, -1), "reject encrypted index entry");
                c = TestPak(raw, method, false, true, out s);
                using (s) Reject(() => ReadPak(s, c, 0, 0, -1), "reject encrypted file header");
            }
            var wrong = TestZlib(raw);
            wrong[wrong.Length - 1] ^= 1;
            Reject(() => InflatePakBlock(wrong, raw.Length), "reject damaged Zlib checksum");
        }
    }

    class UnrealPakTests
    {
        static void Main() { Unreal.RunPakTests(); }
    }
}
