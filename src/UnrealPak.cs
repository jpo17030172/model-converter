using System;
using System.IO;
using System.IO.Compression;

namespace ModelConverter
{
    public partial class Unreal
    {
        // PAK v11 has a compact directory entry followed by a full header at the file's offset.
        // Read only unencrypted entries; compression is independent of encryption.
        static byte[] ReadPak(Stream stream, Container c, int index, long from, long count)
        {
            if (index < 0 || index > c.Entries.Length - 4) throw new InvalidDataException();
            uint flags = BitConverter.ToUInt32(c.Entries, index);
            if ((flags & (1U << 22)) != 0) throw new InvalidDataException("Encrypted PAK entry.");
            int method = (int)(flags >> 23 & 63);
            string how = method != 0 && c.PakMethods != null && method <= c.PakMethods.Length ? c.PakMethods[method - 1] : "";
            bool oodle = how.Equals("Oodle", StringComparison.OrdinalIgnoreCase);
            if (method != 0 && !oodle && !how.Equals("Zlib", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Unsupported PAK compression.");

            index += 4 + ((flags & 63) == 63 ? 4 : 0);
            bool small = flags >> 31 != 0;
            long at = small ? BitConverter.ToUInt32(c.Entries, index) : BitConverter.ToInt64(c.Entries, index);
            index += small ? 4 : 8;
            long size = (flags >> 30 & 1) != 0 ? BitConverter.ToUInt32(c.Entries, index) : BitConverter.ToInt64(c.Entries, index);
            if (at < 0 || at > stream.Length - 53 || size < 0 || from < 0 || from > size) throw new InvalidDataException();
            if (count == -1) count = size - from;
            if (count < 0 || count > size - from || count > 1 << 30) throw new InvalidDataException();

            stream.Position = at;
            var r = new BinaryReader(stream);  // the caller owns the stream
            r.ReadInt64();  // entries in the archive normally store zero here
            long packed = r.ReadInt64(), unpacked = r.ReadInt64();
            if (packed < 0 || unpacked != size || r.ReadUInt32() != method) throw new InvalidDataException();
            stream.Position += 20;  // file hash
            if (method == 0)
            {
                if (r.ReadByte() != 0 || packed != size || size > stream.Length - at - 53)
                    throw new InvalidDataException();
                r.ReadUInt32();
                stream.Position = at + 53 + from;
                return WarThunder.ReadBytes(stream, (int)count);
            }

            int blocks = r.ReadInt32();
            if (blocks < 1 || blocks > 65535 || 16L * blocks + 5 > stream.Length - stream.Position)
                throw new InvalidDataException();
            var starts = new long[blocks];
            var ends = new long[blocks];
            for (int i = 0; i < blocks; i++) { starts[i] = r.ReadInt64(); ends[i] = r.ReadInt64(); }
            if (r.ReadByte() != 0) throw new InvalidDataException("Encrypted or deleted PAK entry.");
            int blockSize = r.ReadInt32();
            long headerSize = stream.Position - at;
            if (blockSize < 1 || blockSize > 64 * 1024 * 1024 || size <= 0 ||
                blocks != (size - 1) / blockSize + 1) throw new InvalidDataException();
            long total = 0;
            for (int i = 0; i < blocks; i++)
            {
                if (starts[i] < headerSize || ends[i] <= starts[i] || ends[i] > stream.Length - at ||
                    (i > 0 && starts[i] < ends[i - 1]) || ends[i] - starts[i] > 64L * 1024 * 1024)
                    throw new InvalidDataException();
                total += ends[i] - starts[i];
            }
            if (total != packed) throw new InvalidDataException();
            var result = new byte[count];
            if (count == 0) return result;
            int first = (int)(from / blockSize), last = (int)((from + count - 1) / blockSize);
            for (int i = first; i <= last; i++)
            {
                long rawAt = (long)i * blockSize;
                int expected = (int)Math.Min(blockSize, size - rawAt);
                stream.Position = at + starts[i];
                var data = WarThunder.ReadBytes(stream, (int)(ends[i] - starts[i]));
                var plain = !oodle ? InflatePakBlock(data, expected) : data.Length == expected ? data : Oodle.Unpack(data, 0, data.Length, expected);
                long start = Math.Max(from, rawAt), end = Math.Min(from + count, rawAt + expected);
                Buffer.BlockCopy(plain, (int)(start - rawAt), result, (int)(start - from), (int)(end - start));
            }
            return result;
        }

        static byte[] InflatePakBlock(byte[] data, int expected)
        {
            if (data.Length < 6 || (data[0] & 15) != 8 || (data[0] >> 4) > 7 ||
                (((int)data[0] << 8) | data[1]) % 31 != 0 || (data[1] & 32) != 0)
                throw new InvalidDataException("Invalid Zlib block.");
            var result = new byte[expected];
            using (var z = new DeflateStream(new MemoryStream(data, 2, data.Length - 6), CompressionMode.Decompress))
            {
                for (int done = 0; done < expected;)
                {
                    int got = z.Read(result, done, expected - done);
                    if (got == 0) throw new InvalidDataException("Truncated Zlib block.");
                    done += got;
                }
                if (z.ReadByte() != -1) throw new InvalidDataException("Oversized Zlib block.");
            }
            uint a = 1, b = 0;
            foreach (byte value in result) { a = (a + value) % 65521; b = (b + a) % 65521; }
            int n = data.Length;
            uint checksum = ((uint)data[n - 4] << 24) | ((uint)data[n - 3] << 16) | ((uint)data[n - 2] << 8) | data[n - 1];
            if ((b << 16 | a) != checksum) throw new InvalidDataException("Invalid Zlib checksum.");
            return result;
        }
    }
}
