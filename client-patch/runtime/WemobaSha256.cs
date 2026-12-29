using System;

namespace WemobaSecurity
{
    /// <summary>
    /// Pure Mono 2.0 FIPS 180-4 SHA-256 implementation.
    /// Unity 4.7 Android bytecode stripper removes System.Security.Cryptography.SHA256Managed
    /// from mscorlib.dll (causing SHA256.Create() -> CryptoConfig.CreateFromName to return null).
    /// This self-contained class guarantees deterministic SHA-256 verification on every device
    /// with zero System.Core / .NET 4.x / reflection dependencies and zero generic MethodSpec tokens.
    /// </summary>
    internal static class WemobaSha256
    {
        private static readonly uint[] K = new uint[64]
        {
            0x428a2f98u, 0x71374491u, 0xb5c0fbcfu, 0xe9b5dba5u,
            0x3956c25bu, 0x59f111f1u, 0x923f82a4u, 0xab1c5ed5u,
            0xd807aa98u, 0x12835b01u, 0x243185beu, 0x550c7dc3u,
            0x72be5d74u, 0x80deb1feu, 0x9bdc06a7u, 0xc19bf174u,
            0xe49b69c1u, 0xefbe4786u, 0x0fc19dc6u, 0x240ca1ccu,
            0x2de92c6fu, 0x4a7484aau, 0x5cb0a9dcu, 0x76f988dau,
            0x983e5152u, 0xa831c66du, 0xb00327c8u, 0xbf597fc7u,
            0xc6e00bf3u, 0xd5a79147u, 0x06ca6351u, 0x14292967u,
            0x27b70a85u, 0x2e1b2138u, 0x4d2c6dfcu, 0x53380d13u,
            0x650a7354u, 0x766a0abbu, 0x81c2c92eu, 0x92722c85u,
            0xa2bfe8a1u, 0xa81a664bu, 0xc24b8b70u, 0xc76c51a3u,
            0xd192e819u, 0xd6990624u, 0xf40e3585u, 0x106aa070u,
            0x19a4c116u, 0x1e376c08u, 0x2748774cu, 0x34b0bcb5u,
            0x391c0cb3u, 0x4ed8aa4au, 0x5b9cca4fu, 0x682e6ff3u,
            0x748f82eeu, 0x78a5636fu, 0x84c87814u, 0x8cc70208u,
            0x90befffau, 0xa4506cebu, 0xbef9a3f7u, 0xc67178f2u
        };

        internal static byte[] ComputeHash(byte[] data)
        {
            if (data == null)
            {
                throw new ArgumentNullException("data");
            }
            return ComputeHash(data, 0, data.Length);
        }

        internal static byte[] ComputeHash(byte[] data, int offset, int count)
        {
            if (data == null)
            {
                throw new ArgumentNullException("data");
            }
            if (offset < 0 || count < 0 || offset + count > data.Length)
            {
                throw new ArgumentOutOfRangeException();
            }

            uint h0 = 0x6a09e667u;
            uint h1 = 0xbb67ae85u;
            uint h2 = 0x3c6ef372u;
            uint h3 = 0xa54ff53au;
            uint h4 = 0x510e527fu;
            uint h5 = 0x9b05688cu;
            uint h6 = 0x1f83d9abu;
            uint h7 = 0x5be0cd19u;

            uint[] w = new uint[64];
            int fullBlocks = count >> 6;
            int pos = offset;
            for (int b = 0; b < fullBlocks; b++)
            {
                ProcessBlock(w, data, pos, ref h0, ref h1, ref h2, ref h3, ref h4, ref h5, ref h6, ref h7);
                pos += 64;
            }

            int rem = count & 63;
            int padLen = (rem < 56) ? 64 : 128;
            byte[] tail = new byte[padLen];
            if (rem > 0)
            {
                Buffer.BlockCopy(data, pos, tail, 0, rem);
            }
            tail[rem] = 0x80;

            ulong bitLen = ((ulong)count) << 3;
            tail[padLen - 8] = (byte)(bitLen >> 56);
            tail[padLen - 7] = (byte)(bitLen >> 48);
            tail[padLen - 6] = (byte)(bitLen >> 40);
            tail[padLen - 5] = (byte)(bitLen >> 32);
            tail[padLen - 4] = (byte)(bitLen >> 24);
            tail[padLen - 3] = (byte)(bitLen >> 16);
            tail[padLen - 2] = (byte)(bitLen >> 8);
            tail[padLen - 1] = (byte)bitLen;

            ProcessBlock(w, tail, 0, ref h0, ref h1, ref h2, ref h3, ref h4, ref h5, ref h6, ref h7);
            if (padLen == 128)
            {
                ProcessBlock(w, tail, 64, ref h0, ref h1, ref h2, ref h3, ref h4, ref h5, ref h6, ref h7);
            }

            byte[] digest = new byte[32];
            WriteUInt32BE(digest, 0, h0);
            WriteUInt32BE(digest, 4, h1);
            WriteUInt32BE(digest, 8, h2);
            WriteUInt32BE(digest, 12, h3);
            WriteUInt32BE(digest, 16, h4);
            WriteUInt32BE(digest, 20, h5);
            WriteUInt32BE(digest, 24, h6);
            WriteUInt32BE(digest, 28, h7);
            return digest;
        }

        private static void ProcessBlock(
            uint[] w,
            byte[] block,
            int off,
            ref uint h0,
            ref uint h1,
            ref uint h2,
            ref uint h3,
            ref uint h4,
            ref uint h5,
            ref uint h6,
            ref uint h7)
        {
            for (int i = 0; i < 16; i++)
            {
                int p = off + (i << 2);
                w[i] = ((uint)block[p] << 24)
                     | ((uint)block[p + 1] << 16)
                     | ((uint)block[p + 2] << 8)
                     | block[p + 3];
            }
            for (int i = 16; i < 64; i++)
            {
                uint x0 = w[i - 15];
                uint s0 = ((x0 >> 7) | (x0 << 25)) ^ ((x0 >> 18) | (x0 << 14)) ^ (x0 >> 3);
                uint x1 = w[i - 2];
                uint s1 = ((x1 >> 17) | (x1 << 15)) ^ ((x1 >> 19) | (x1 << 13)) ^ (x1 >> 10);
                w[i] = w[i - 16] + s0 + w[i - 7] + s1;
            }

            uint a = h0;
            uint b = h1;
            uint c = h2;
            uint d = h3;
            uint e = h4;
            uint f = h5;
            uint g = h6;
            uint h = h7;

            for (int i = 0; i < 64; i++)
            {
                uint s1 = ((e >> 6) | (e << 26)) ^ ((e >> 11) | (e << 21)) ^ ((e >> 25) | (e << 7));
                uint ch = (e & f) ^ ((~e) & g);
                uint temp1 = h + s1 + ch + K[i] + w[i];
                uint s0 = ((a >> 2) | (a << 30)) ^ ((a >> 13) | (a << 19)) ^ ((a >> 22) | (a << 10));
                uint maj = (a & b) ^ (a & c) ^ (b & c);
                uint temp2 = s0 + maj;

                h = g;
                g = f;
                f = e;
                e = d + temp1;
                d = c;
                c = b;
                b = a;
                a = temp1 + temp2;
            }

            h0 += a;
            h1 += b;
            h2 += c;
            h3 += d;
            h4 += e;
            h5 += f;
            h6 += g;
            h7 += h;
        }

        private static void WriteUInt32BE(byte[] dst, int pos, uint val)
        {
            dst[pos] = (byte)(val >> 24);
            dst[pos + 1] = (byte)(val >> 16);
            dst[pos + 2] = (byte)(val >> 8);
            dst[pos + 3] = (byte)val;
        }

        internal static string Hex(byte[] data)
        {
            byte[] hash = ComputeHash(data);
            char[] hex = new char[64];
            const string digits = "0123456789abcdef";
            for (int i = 0; i < 32; i++)
            {
                byte b = hash[i];
                hex[i << 1] = digits[b >> 4];
                hex[(i << 1) + 1] = digits[b & 0x0f];
            }
            return new string(hex);
        }
    }
}
