using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace ModelConverter
{
    // The Windows Framework build must remain usable with the traditional MAX_PATH limit.
    static class ExportPaths
    {
        const int MaxFile = 248;
        public static int NameLimit(string folder, string extension)
        {
            int max = MaxFile - Path.GetFullPath(folder).TrimEnd('\\', '/').Length - 1 - extension.Length;
            if (max < 14) throw new ModelException("The export folder path is too long. Choose a shorter folder.");
            return max;
        }

        public static string Hash(byte[] bytes)
        {
            using (var hash = SHA256.Create()) return BitConverter.ToString(hash.ComputeHash(bytes), 0, 12).Replace("-", "").ToLowerInvariant();
        }

        public static string Compact(string name, int max, string distinct = null)
        {
            if (distinct == null && name.Length <= max) return name;
            return WithHash(name, max, Hash(Encoding.UTF8.GetBytes(distinct ?? name)));
        }

        // Keep a readable prefix when space allows, but preserve uniqueness using the hash.
        public static string WithHash(string name, int max, string hash)
        {
            if (max < 14) throw new ModelException("The export folder path is too long. Choose a shorter folder.");
            hash = hash.Substring(0, Math.Min(hash.Length, Math.Max(12, max - 2)));
            int prefix = Math.Min(name.Length, max - hash.Length - 1);
            string stem = prefix > 0 ? name.Substring(0, prefix).TrimEnd('.', ' ') : "";
            return stem.Length == 0 ? hash : stem + "_" + hash;
        }
    }
}
