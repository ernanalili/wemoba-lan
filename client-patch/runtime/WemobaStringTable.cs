using System;
using System.IO;
using System.Text;

namespace WemobaLan
{
    // Compile the decoder against the player's stripped mscorlib. Only the
    // obfuscator emits calls to it and injects the matching resource.
    internal static class _s
    {
        private static readonly byte[] blob;
        private static readonly string[] cache;

        static _s()
        {
            using (Stream input = typeof(_s).Assembly.GetManifestResourceStream("wm.str"))
            {
                blob = new byte[input.Length];
                int pos = 0;
                while (pos < blob.Length)
                {
                    int read = input.Read(blob, pos, blob.Length - pos);
                    if (read <= 0) throw new EndOfStreamException();
                    pos += read;
                }
            }
            cache = new string[Offset(0) / 4 - 1];
        }

        private static int Offset(int id)
        {
            int i = id * 4;
            return blob[i] | blob[i + 1] << 8 | blob[i + 2] << 16 | blob[i + 3] << 24;
        }

        internal static string _d(int id)
        {
            string value = cache[id];
            if (value != null) return value;
            lock (cache)
            {
                if (cache[id] != null) return cache[id];
                int start = Offset(id);
                byte[] bytes = new byte[Offset(id + 1) - start];
                uint key = unchecked(0x9e3779b9u * (uint)(id + 1));
                for (int i = 0; i < bytes.Length; i++)
                {
                    key = unchecked(key * 1664525u + 1013904223u);
                    bytes[i] = (byte)(blob[start + i] ^ (key >> 24));
                }
                return cache[id] = Encoding.UTF8.GetString(bytes);
            }
        }
    }
}
