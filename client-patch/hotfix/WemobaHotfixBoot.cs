using System;
using System.IO;
using System.Reflection;
using System.Text;
using MAMI;
using Moba;
using UnityEngine;

namespace WemobaHotfix
{
    /// <summary>
    /// Pure Mono 2.0 FIPS 180-4 SHA-256 implementation.
    /// Unity 4.7 Android bytecode stripper removes System.Security.Cryptography.SHA256Managed
    /// from mscorlib.dll (causing SHA256.Create() -> CryptoConfig.CreateFromName to return null).
    /// This self-contained class guarantees deterministic SHA-256 verification on every device
    /// with zero System.Core / .NET 4.x / reflection dependencies and zero generic MethodSpec tokens.
    /// </summary>
    internal sealed class SHA256Managed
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

        private readonly uint[] _w = new uint[64];

        public byte[] ComputeHash(byte[] data)
        {
            if (data == null)
            {
                throw new ArgumentNullException("data");
            }
            return ComputeHash(data, 0, data.Length);
        }

        public byte[] ComputeHash(byte[] data, int offset, int count)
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

            int fullBlocks = count >> 6;
            int pos = offset;
            for (int b = 0; b < fullBlocks; b++)
            {
                ProcessBlock(data, pos, ref h0, ref h1, ref h2, ref h3, ref h4, ref h5, ref h6, ref h7);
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

            ProcessBlock(tail, 0, ref h0, ref h1, ref h2, ref h3, ref h4, ref h5, ref h6, ref h7);
            if (padLen == 128)
            {
                ProcessBlock(tail, 64, ref h0, ref h1, ref h2, ref h3, ref h4, ref h5, ref h6, ref h7);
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

        private void ProcessBlock(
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
            uint[] w = _w;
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
    }

    /// <summary>
    /// Thin hotfix bootstrap assembly (WemobaHotfixBoot.dll).
    /// Compiled strictly against Unity 2.0 mscorlib.dll, System.dll, UnityEngine.dll, and Assembly-CSharp-public.dll.
    /// ZERO reference to WemobaLanRuntime.dll; ZERO generic MethodSpec; ZERO legacy immediate-mode GUI calls.
    /// </summary>
    public static class WemobaHotfixBoot
    {
        // Populated at build time by WemobaPatcher.exe --dev-hotfix; kept empty in source/git (zero secret leak).
        public static string BakedPatcherAbi = "";
        public static string BakedFallbackVersion = "base";
        public static string BakedHotfixBaseUrl = "";

        private const string RuntimeAssemblySimpleName = "WemobaLanRuntime";
        private const string FallbackResourceName = "WemobaLanRuntime.fallback.dll";
        private const string HotfixSubDirName = "wemoba_hotfix";
        private const string HotfixDllFileName = "WemobaLanRuntime.dll";
        private const string HotfixMetaFileName = "meta.txt";
        private const string BottomLeftLabelGoName = "WemobaHotfixVersionBL";

        private static readonly object SyncRoot = new object();
        private static bool _resolveHandlerRegistered = false;
        private static bool _resolvingInsideLock = false;
        private static Assembly _runtimeAssembly = null;
        private static string _activeVersion = "";
        private static string _activeSha256 = "";
        private static bool _isUsingDiskHotfix = false;
        private static string _cachedPersistentPath = null;

        public static string ActiveVersion
        {
            get
            {
                if (!string.IsNullOrEmpty(_activeVersion))
                {
                    return _activeVersion;
                }
                if (!string.IsNullOrEmpty(BakedFallbackVersion))
                {
                    return BakedFallbackVersion;
                }
                return "base";
            }
        }

        public static string ActiveSha256
        {
            get { return _activeSha256 ?? string.Empty; }
        }

        public static bool IsUsingDiskHotfix
        {
            get { return _isUsingDiskHotfix; }
        }

        /// <summary>
        /// Ultra-early zero-IO hook for &lt;Module&gt;::.cctor(): arms AppDomain.CurrentDomain.AssemblyResolve
        /// before Unity finishes initializing Android JNI Application.persistentDataPath, without prematurely
        /// locking in embedded fallback before persistent storage is queryable.
        /// </summary>
        public static void RegisterResolverOnly()
        {
            if (_resolveHandlerRegistered)
            {
                return;
            }
            lock (SyncRoot)
            {
                if (!_resolveHandlerRegistered)
                {
                    _resolveHandlerRegistered = true;
                    try
                    {
                        AppDomain.CurrentDomain.AssemblyResolve += new ResolveEventHandler(OnAssemblyResolve);
                    }
                    catch
                    {
                    }
                }
            }
        }

        /// <summary>
        /// Earliest safe idempotent bootstrap invoked before any method containing WemobaLanRuntime tokens is JIT-compiled.
        /// Registers AppDomain.CurrentDomain.AssemblyResolve and synchronously loads either the SHA-256 &amp; ABI verified
        /// persistent hotfix DLL or the embedded WemobaLanRuntime.fallback.dll resource from Assembly-CSharp.dll.
        /// </summary>
        public static void EnsureRuntimeLoaded()
        {
            if (_runtimeAssembly != null)
            {
                return;
            }

            lock (SyncRoot)
            {
                if (!_resolveHandlerRegistered)
                {
                    _resolveHandlerRegistered = true;
                    try
                    {
                        AppDomain.CurrentDomain.AssemblyResolve += new ResolveEventHandler(OnAssemblyResolve);
                    }
                    catch
                    {
                    }
                }

                if (_runtimeAssembly != null)
                {
                    return;
                }

                TryCapturePersistentPathOnMainThread();
                ResolveOrLoadRuntimeLocked();
            }
        }

        private static FieldInfo _resolveArgsNameField = null;
        private static bool _resolveArgsFieldChecked = false;

        private static string ExtractResolveArgsName(ResolveEventArgs args)
        {
            if (args == null)
            {
                return string.Empty;
            }
            try
            {
                if (!_resolveArgsFieldChecked)
                {
                    _resolveArgsFieldChecked = true;
                    Type t = typeof(ResolveEventArgs);
                    _resolveArgsNameField = t.GetField("m_Name", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
                                         ?? t.GetField("_Name", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                }
                if (_resolveArgsNameField != null)
                {
                    string val = _resolveArgsNameField.GetValue(args) as string;
                    if (!string.IsNullOrEmpty(val))
                    {
                        return val;
                    }
                }
                PropertyInfo prop = typeof(ResolveEventArgs).GetProperty("Name", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (prop != null)
                {
                    string pval = prop.GetValue(args, null) as string;
                    if (!string.IsNullOrEmpty(pval))
                    {
                        return pval;
                    }
                }
            }
            catch
            {
            }
            return string.Empty;
        }

        private static Assembly OnAssemblyResolve(object sender, ResolveEventArgs args)
        {
            string reqName = ExtractResolveArgsName(args);
            if (string.IsNullOrEmpty(reqName) || !IsTargetRuntimeAssemblyName(reqName))
            {
                return null;
            }

            if (_runtimeAssembly != null)
            {
                return _runtimeAssembly;
            }

            lock (SyncRoot)
            {
                if (_runtimeAssembly != null)
                {
                    return _runtimeAssembly;
                }
                if (_resolvingInsideLock)
                {
                    return null;
                }
                return ResolveOrLoadRuntimeLocked();
            }
        }

        private static bool IsTargetRuntimeAssemblyName(string fullOrSimpleName)
        {
            if (string.IsNullOrEmpty(fullOrSimpleName))
            {
                return false;
            }
            if (string.Equals(fullOrSimpleName, RuntimeAssemblySimpleName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            return fullOrSimpleName.StartsWith(RuntimeAssemblySimpleName + ",", StringComparison.OrdinalIgnoreCase);
        }

        private static void TryCapturePersistentPathOnMainThread()
        {
            if (!string.IsNullOrEmpty(_cachedPersistentPath))
            {
                return;
            }
            try
            {
                string p = Application.persistentDataPath;
                if (!string.IsNullOrEmpty(p))
                {
                    _cachedPersistentPath = p;
                }
            }
            catch
            {
            }
        }

        internal static string GetPersistentHotfixDir()
        {
            TryCapturePersistentPathOnMainThread();
            if (string.IsNullOrEmpty(_cachedPersistentPath))
            {
                return string.Empty;
            }
            return _cachedPersistentPath + "/" + HotfixSubDirName;
        }

        private static Assembly ResolveOrLoadRuntimeLocked()
        {
            _resolvingInsideLock = true;
            try
            {
                // 0. Check if already loaded in current AppDomain
                try
                {
                    Assembly[] loadedList = AppDomain.CurrentDomain.GetAssemblies();
                    if (loadedList != null)
                    {
                        for (int i = 0; i < loadedList.Length; i++)
                        {
                            Assembly cand = loadedList[i];
                            if (cand != null && IsTargetRuntimeAssemblyName(cand.FullName))
                            {
                                _runtimeAssembly = cand;
                                if (string.IsNullOrEmpty(_activeVersion))
                                {
                                    _activeVersion = !string.IsNullOrEmpty(BakedFallbackVersion) ? BakedFallbackVersion : "base";
                                }
                                return _runtimeAssembly;
                            }
                        }
                    }
                }
                catch
                {
                }

                // 1. Try disk hotfix in Application.persistentDataPath/wemoba_hotfix/
                Assembly hotfixAsm = TryLoadVerifiedHotfixFromDisk();
                if (hotfixAsm != null)
                {
                    _runtimeAssembly = hotfixAsm;
                    return _runtimeAssembly;
                }

                // 2. 100% synchronous fallback to embedded .mresource in Assembly-CSharp.dll
                Assembly fallbackAsm = LoadEmbeddedFallbackRuntime();
                _runtimeAssembly = fallbackAsm;
                return _runtimeAssembly;
            }
            finally
            {
                _resolvingInsideLock = false;
            }
        }

        private static Assembly TryLoadVerifiedHotfixFromDisk()
        {
            try
            {
                if (string.IsNullOrEmpty(BakedPatcherAbi))
                {
                    return null;
                }
                string dir = GetPersistentHotfixDir();
                if (string.IsNullOrEmpty(dir))
                {
                    return null;
                }

                string metaPath = dir + "/" + HotfixMetaFileName;
                string dllPath = dir + "/" + HotfixDllFileName;
                if (!File.Exists(metaPath) || !File.Exists(dllPath))
                {
                    return null;
                }

                string metaText = File.ReadAllText(metaPath, Encoding.UTF8);
                if (string.IsNullOrEmpty(metaText))
                {
                    return null;
                }

                string metaVersion;
                string metaAbi;
                string metaSha256;
                int metaBytes;
                ParseLocalMetaText(metaText, out metaVersion, out metaAbi, out metaSha256, out metaBytes);

                if (string.IsNullOrEmpty(metaAbi) ||
                    !string.Equals(metaAbi, BakedPatcherAbi, StringComparison.OrdinalIgnoreCase))
                {
                    Debug.LogWarning("[WemobaHotfix] Local hotfix ABI mismatch (disk=" + (metaAbi ?? "") +
                                     ", base=" + BakedPatcherAbi + "); falling back to embedded runtime.");
                    return null;
                }

                if (string.IsNullOrEmpty(metaSha256) || metaSha256.Length != 64)
                {
                    return null;
                }

                byte[] rawBytes = File.ReadAllBytes(dllPath);
                if (rawBytes == null || rawBytes.Length < 4096)
                {
                    return null;
                }
                if (metaBytes > 0 && rawBytes.Length != metaBytes)
                {
                    Debug.LogWarning("[WemobaHotfix] Local hotfix byte length mismatch (disk=" + rawBytes.Length +
                                     ", meta=" + metaBytes + "); falling back to embedded runtime.");
                    return null;
                }

                string actualSha = ComputeSha256Hex(rawBytes);
                if (!string.Equals(actualSha, metaSha256, StringComparison.OrdinalIgnoreCase))
                {
                    Debug.LogWarning("[WemobaHotfix] Local hotfix SHA-256 mismatch (disk=" + actualSha +
                                     ", meta=" + metaSha256 + "); falling back to embedded runtime.");
                    return null;
                }

                Assembly asm = Assembly.Load(rawBytes);
                if (asm == null || asm.GetType("WemobaLan.LanHooks", false) == null)
                {
                    Debug.LogWarning("[WemobaHotfix] Loaded hotfix assembly missing WemobaLan.LanHooks; falling back.");
                    return null;
                }

                _activeVersion = !string.IsNullOrEmpty(metaVersion)
                    ? metaVersion
                    : (!string.IsNullOrEmpty(BakedFallbackVersion) ? BakedFallbackVersion : "hotfix");
                _activeSha256 = actualSha;
                _isUsingDiskHotfix = true;
                Debug.Log("[WemobaHotfix] Activated persistent hotfix WemobaLanRuntime.dll version=" + _activeVersion +
                          " (" + rawBytes.Length + " bytes, abi=" + BakedPatcherAbi + ").");
                return asm;
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaHotfix] Failed to load persistent hotfix DLL, falling back: " + ex.Message);
                return null;
            }
        }

        private static Assembly LoadEmbeddedFallbackRuntime()
        {
            Assembly acAsm = typeof(LoginCtrl).Assembly;
            Stream resStream = acAsm.GetManifestResourceStream(FallbackResourceName);
            if (resStream == null)
            {
                throw new InvalidOperationException("Missing embedded fallback resource: " + FallbackResourceName);
            }

            byte[] fallbackBytes;
            using (resStream)
            {
                int totalLen = (int)resStream.Length;
                fallbackBytes = new byte[totalLen];
                int offset = 0;
                while (offset < totalLen)
                {
                    int n = resStream.Read(fallbackBytes, offset, totalLen - offset);
                    if (n <= 0)
                    {
                        break;
                    }
                    offset += n;
                }
                if (offset != totalLen)
                {
                    throw new IOException("Short read on embedded fallback resource: " + offset + "/" + totalLen);
                }
            }

            string sha = ComputeSha256Hex(fallbackBytes);
            Assembly asm = Assembly.Load(fallbackBytes);
            _activeVersion = !string.IsNullOrEmpty(BakedFallbackVersion) ? BakedFallbackVersion : "base";
            _activeSha256 = sha;
            _isUsingDiskHotfix = false;
            Debug.Log("[WemobaHotfix] Activated embedded fallback WemobaLanRuntime.dll version=" + _activeVersion +
                      " (" + fallbackBytes.Length + " bytes, abi=" + (BakedPatcherAbi ?? "") + ").");
            return asm;
        }

        private static void ParseLocalMetaText(
            string text,
            out string version,
            out string abi,
            out string sha256,
            out int byteCount)
        {
            version = string.Empty;
            abi = string.Empty;
            sha256 = string.Empty;
            byteCount = 0;

            string[] lines = text.Split(new char[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i].Trim();
                if (line.Length == 0 || line[0] == '#')
                {
                    continue;
                }
                int eq = line.IndexOf('=');
                if (eq <= 0)
                {
                    continue;
                }
                string k = line.Substring(0, eq).Trim();
                string v = line.Substring(eq + 1).Trim();
                if (string.Equals(k, "version", StringComparison.OrdinalIgnoreCase))
                {
                    version = v;
                }
                else if (string.Equals(k, "abi", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(k, "patcher_abi", StringComparison.OrdinalIgnoreCase))
                {
                    abi = v;
                }
                else if (string.Equals(k, "sha256", StringComparison.OrdinalIgnoreCase))
                {
                    sha256 = v;
                }
                else if (string.Equals(k, "bytes", StringComparison.OrdinalIgnoreCase))
                {
                    int parsed;
                    if (int.TryParse(v, out parsed) && parsed > 0)
                    {
                        byteCount = parsed;
                    }
                }
            }
        }

        internal static bool PersistVerifiedHotfixToDisk(
            byte[] dllBytes,
            string version,
            string patcherAbi,
            string expectedSha256)
        {
            if (dllBytes == null || dllBytes.Length < 4096 ||
                string.IsNullOrEmpty(version) ||
                string.IsNullOrEmpty(patcherAbi) ||
                string.IsNullOrEmpty(expectedSha256))
            {
                return false;
            }

            try
            {
                string dir = GetPersistentHotfixDir();
                if (string.IsNullOrEmpty(dir))
                {
                    return false;
                }
                if (!Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                string dllPath = dir + "/" + HotfixDllFileName;
                string dllTmpPath = dllPath + ".tmp";
                string metaPath = dir + "/" + HotfixMetaFileName;
                string metaTmpPath = metaPath + ".tmp";

                // 1. Write temporary DLL & verify read-back SHA-256 on flash storage
                File.WriteAllBytes(dllTmpPath, dllBytes);
                byte[] checkTmp = File.ReadAllBytes(dllTmpPath);
                if (checkTmp == null || checkTmp.Length != dllBytes.Length ||
                    !string.Equals(ComputeSha256Hex(checkTmp), expectedSha256, StringComparison.OrdinalIgnoreCase))
                {
                    TryDeleteQuietly(dllTmpPath);
                    return false;
                }

                // 2. Build & write temporary meta.txt
                string normalizedSha = expectedSha256.ToLowerInvariant();
                string metaBody =
                    "version=" + SanitizeSingleLine(version) + "\n" +
                    "abi=" + SanitizeSingleLine(patcherAbi) + "\n" +
                    "sha256=" + normalizedSha + "\n" +
                    "bytes=" + dllBytes.Length.ToString() + "\n";
                byte[] metaBytes = Encoding.UTF8.GetBytes(metaBody);
                File.WriteAllBytes(metaTmpPath, metaBytes);

                // 3. Remove previous commit marker (meta.txt) before replacing DLL so an interrupted write
                //    always triggers 100% safe embedded fallback on next launch.
                TryDeleteQuietly(metaPath);

                // 4. Copy verified DLL into final path & re-verify final bytes on disk
                File.Copy(dllTmpPath, dllPath, true);
                byte[] checkFinal = File.ReadAllBytes(dllPath);
                if (checkFinal == null || checkFinal.Length != dllBytes.Length ||
                    !string.Equals(ComputeSha256Hex(checkFinal), expectedSha256, StringComparison.OrdinalIgnoreCase))
                {
                    TryDeleteQuietly(dllPath);
                    TryDeleteQuietly(dllTmpPath);
                    TryDeleteQuietly(metaTmpPath);
                    return false;
                }

                // 5. Commit meta.txt last, then clean up .tmp files
                File.Copy(metaTmpPath, metaPath, true);
                TryDeleteQuietly(dllTmpPath);
                TryDeleteQuietly(metaTmpPath);
                return File.Exists(metaPath);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaHotfix] PersistVerifiedHotfixToDisk error: " + ex.Message);
                return false;
            }
        }

        private static void TryDeleteQuietly(string path)
        {
            try
            {
                if (!string.IsNullOrEmpty(path) && File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch
            {
            }
        }

        private static string SanitizeSingleLine(string s)
        {
            if (string.IsNullOrEmpty(s))
            {
                return string.Empty;
            }
            return s.Replace("\r", "").Replace("\n", "").Trim();
        }

        public static string ComputeSha256Hex(byte[] data)
        {
            SHA256Managed sha = new SHA256Managed();
            byte[] hash = sha.ComputeHash(data);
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

        /// <summary>
        /// Hooked at the tail of LoginCtrl::Awake, LoginCtrl::OnShow, and LoginCtrl::returnToLoginUI under --dev-hotfix.
        /// Updates both the login version bar (m_version) and a dedicated bottom-left NGUI version badge,
        /// and ensures the non-blocking background hotfix check runner is active.
        /// </summary>
        public static void OnLoginCtrlShown(LoginCtrl ctrl)
        {
            EnsureRuntimeLoaded();
            if (ctrl == null)
            {
                return;
            }

            ApplyLoginHotfixVersionLabels(ctrl);
            WemobaHotfixUpdater.AttachAndTrigger(ctrl);
        }

        internal static void ApplyLoginHotfixVersionLabels(LoginCtrl ctrl)
        {
            if (ctrl == null || ctrl.m_version == null)
            {
                return;
            }

            string ver = ActiveVersion;
            string tagToken = "热更: " + ver;

            // 1. Update top-right / primary m_version bar without disturbing the open-source notice line
            try
            {
                UILabel mainLb = ctrl.m_version;
                string cur = mainLb.text ?? string.Empty;
                if (cur.IndexOf(tagToken, StringComparison.Ordinal) < 0)
                {
                    int nl = cur.IndexOf('\n');
                    string firstLine = (nl >= 0) ? cur.Substring(0, nl).Trim() : cur.Trim();
                    string rest = (nl >= 0) ? cur.Substring(nl) : string.Empty;

                    int oldTagIdx = firstLine.IndexOf("  |  热更:", StringComparison.Ordinal);
                    if (oldTagIdx >= 0)
                    {
                        firstLine = firstLine.Substring(0, oldTagIdx).Trim();
                    }

                    if (firstLine.Length == 0)
                    {
                        firstLine = tagToken;
                    }
                    else
                    {
                        firstLine = firstLine + "  |  " + tagToken;
                    }
                    mainLb.text = firstLine + rest;
                    mainLb.MarkAsChanged();
                }
            }
            catch
            {
            }

            // 2. Ensure dedicated bottom-left native NGUI UILabel clearly displays active hotfix version
            try
            {
                Transform parent = ctrl.m_version.transform.parent;
                if (parent == null)
                {
                    return;
                }

                Transform blTr = parent.Find(BottomLeftLabelGoName);
                UILabel blLabel = null;
                if (blTr == null)
                {
                    GameObject cloned = UnityEngine.Object.Instantiate(ctrl.m_version.gameObject) as GameObject;
                    if (cloned == null)
                    {
                        return;
                    }
                    cloned.name = BottomLeftLabelGoName;
                    cloned.transform.parent = parent;
                    cloned.transform.localScale = ctrl.m_version.transform.localScale;
                    cloned.transform.localRotation = Quaternion.identity;

                    Collider col = cloned.GetComponent(typeof(Collider)) as Collider;
                    if (col != null)
                    {
                        UnityEngine.Object.Destroy(col);
                    }
                    UIEventListener el = cloned.GetComponent(typeof(UIEventListener)) as UIEventListener;
                    if (el != null)
                    {
                        UnityEngine.Object.Destroy(el);
                    }

                    blTr = cloned.transform;
                }

                if (blTr != null)
                {
                    blLabel = blTr.GetComponent(typeof(UILabel)) as UILabel;
                }
                if (blLabel == null)
                {
                    return;
                }

                UIRoot root = FindParentUIRoot(parent);
                int activeH = (root != null && root.activeHeight > 0) ? root.activeHeight : 640;
                float aspect = (Screen.height > 0 && Screen.width > 0)
                    ? ((float)Screen.width / (float)Screen.height)
                    : (16f / 9f);
                float halfW = (float)activeH * aspect * 0.5f;
                float halfH = (float)activeH * 0.5f;

                if (root != null)
                {
                    Vector3 targetWorld = root.transform.TransformPoint(new Vector3(-halfW + 24f, -halfH + 16f, 0f));
                    blTr.localPosition = parent.InverseTransformPoint(targetWorld);
                }
                else
                {
                    blTr.localPosition = new Vector3(-540f, -304f, 0f);
                }

                blLabel.pivot = UIWidget.Pivot.BottomLeft;
                blLabel.alignment = NGUIText.Alignment.Left;
                blLabel.maxLineCount = 1;
                blLabel.overflowMethod = UILabel.Overflow.ShrinkContent;
                blLabel.width = 420;
                blLabel.height = 30;
                blLabel.supportEncoding = true;

                string badgeText = _isUsingDiskHotfix
                    ? ("[66ff99]当前热更版本：" + ver + "[-]")
                    : ("[ffcc33]当前版本：" + ver + "[-]");

                if (!string.Equals(blLabel.text, badgeText, StringComparison.Ordinal))
                {
                    blLabel.text = badgeText;
                    blLabel.MarkAsChanged();
                }
                if (!blLabel.gameObject.activeSelf)
                {
                    blLabel.gameObject.SetActive(true);
                }
            }
            catch
            {
            }
        }

        private static UIRoot FindParentUIRoot(Transform t)
        {
            Transform cur = t;
            while (cur != null)
            {
                UIRoot r = cur.GetComponent(typeof(UIRoot)) as UIRoot;
                if (r != null)
                {
                    return r;
                }
                cur = cur.parent;
            }
            return null;
        }

        /// <summary>
        /// Hooked at the tail of MessageBox::OnShow(object) under --dev-hotfix so multi-line hotfix prompts
        /// never clip or clamp inside NGUI plainTextLb.
        /// </summary>
        public static void EnsureHotfixMessageBoxLayout(MessageBox box)
        {
            if (box == null || box.plainTextLb == null)
            {
                return;
            }
            try
            {
                string txt = box.plainTextLb.text;
                if (string.IsNullOrEmpty(txt))
                {
                    return;
                }
                if (txt.IndexOf("检测到新版本 ", StringComparison.Ordinal) < 0 &&
                    txt.IndexOf("更新完成（", StringComparison.Ordinal) < 0 &&
                    txt.IndexOf("发现底包更新（", StringComparison.Ordinal) < 0)
                {
                    return;
                }
                if (box.plainTextLb.maxLineCount != 0)
                {
                    box.plainTextLb.maxLineCount = 0;
                }
                if (box.plainTextLb.overflowMethod == UILabel.Overflow.ClampContent)
                {
                    box.plainTextLb.overflowMethod = UILabel.Overflow.ShrinkContent;
                }
                box.plainTextLb.MarkAsChanged();
            }
            catch
            {
            }
        }
    }

    /// <summary>
    /// Non-blocking MonoBehaviour state machine running on the login screen.
    /// Polls WWW with a strict 2.8s metadata timeout (never calling Dispose() on an unfinished WWW)
    /// and drives native MessageBox prompts for zero-APK-redownload ~266 KB DLL hotfixes.
    /// </summary>
    public sealed class WemobaHotfixUpdater : MonoBehaviour
    {
        private const float MetaTimeoutSeconds = 2.8f;
        private const float DllDownloadTimeoutSeconds = 15.0f;
        private const float WaitEnterGamePanelMaxSeconds = 1.6f;

        private const int StateIdle = 0;
        private const int StatePollingMeta = 1;
        private const int StateWaitingLoginReadyToPrompt = 2;
        private const int StatePromptShowing = 3;
        private const int StateDownloadingDll = 4;
        private const int StateWaitingExitKill = 5;
        private const int StateDone = 6;

        private static WemobaHotfixUpdater _instance = null;
        private static bool _checkedThisSession = false;

        private LoginCtrl _loginCtrl = null;
        private int _state = StateIdle;
        private WWW _activeWww = null;
        private float _stateStartTime = 0f;
        private float _nextLabelSyncTime = 0f;

        private string _remoteVersion = "";
        private string _remoteAbi = "";
        private string _remoteDllFile = "";
        private string _remoteSha256 = "";
        private int _remoteBytes = 0;
        private bool _remoteAbiMatches = false;

        private float _exitKillDeadline = 0f;

        internal static void AttachAndTrigger(LoginCtrl ctrl)
        {
            try
            {
                if (_instance == null)
                {
                    GameObject go = new GameObject("__WemobaHotfixUpdater");
                    UnityEngine.Object.DontDestroyOnLoad(go);
                    _instance = go.AddComponent(typeof(WemobaHotfixUpdater)) as WemobaHotfixUpdater;
                }
                if (_instance != null)
                {
                    _instance._loginCtrl = ctrl;
                    _instance.TryBeginMetaCheckOnce();
                }
            }
            catch
            {
            }
        }

        private void TryBeginMetaCheckOnce()
        {
            if (_checkedThisSession || _state != StateIdle)
            {
                return;
            }
            _checkedThisSession = true;

            string baseUrl = NormalizeBaseUrl(WemobaHotfixBoot.BakedHotfixBaseUrl);
            if (string.IsNullOrEmpty(baseUrl))
            {
                _state = StateDone;
                return;
            }

            try
            {
                string metaUrl = baseUrl + "/hotfix-meta.json?t=" + GetCacheBustTick();
                _activeWww = new WWW(metaUrl);
                _stateStartTime = Time.realtimeSinceStartup;
                _state = StatePollingMeta;
            }
            catch
            {
                _activeWww = null;
                _state = StateDone;
            }
        }

        private void Update()
        {
            // Keep login version labels synced if LanHooks.EnsureBootstrap refreshes m_version asynchronously
            if (_loginCtrl != null && _loginCtrl.gameObject != null && _loginCtrl.gameObject.activeInHierarchy)
            {
                if (Time.realtimeSinceStartup >= _nextLabelSyncTime)
                {
                    _nextLabelSyncTime = Time.realtimeSinceStartup + 0.5f;
                    WemobaHotfixBoot.ApplyLoginHotfixVersionLabels(_loginCtrl);
                }
            }

            if (_state == StatePollingMeta)
            {
                TickPollingMeta();
            }
            else if (_state == StateWaitingLoginReadyToPrompt)
            {
                TickWaitingLoginReadyToPrompt();
            }
            else if (_state == StateDownloadingDll)
            {
                TickDownloadingDll();
            }
            else if (_state == StateWaitingExitKill)
            {
                if (Time.realtimeSinceStartup >= _exitKillDeadline)
                {
                    _state = StateDone;
                    ForceKillAndroidProcessForColdStart();
                }
            }
        }

        private void TickPollingMeta()
        {
            if (_activeWww == null)
            {
                _state = StateDone;
                return;
            }

            float elapsed = Time.realtimeSinceStartup - _stateStartTime;
            if (!_activeWww.isDone)
            {
                if (elapsed > MetaTimeoutSeconds)
                {
                    // Drop unfinished WWW reference without Dispose() so Unity 4.7 never blocks the main thread
                    _activeWww = null;
                    _state = StateDone;
                }
                return;
            }

            WWW finished = _activeWww;
            _activeWww = null;

            try
            {
                if (!string.IsNullOrEmpty(finished.error))
                {
                    _state = StateDone;
                    return;
                }

                byte[] raw = finished.bytes;
                if (raw == null || raw.Length < 10 || raw.Length > 65536)
                {
                    _state = StateDone;
                    return;
                }

                string json = DecodeUtf8StripBom(raw);
                if (!TryParseHotfixMetaJson(
                        json,
                        out _remoteVersion,
                        out _remoteAbi,
                        out _remoteDllFile,
                        out _remoteSha256,
                        out _remoteBytes))
                {
                    _state = StateDone;
                    return;
                }

                // Silently skip if already on this exact version
                if (string.Equals(_remoteVersion, WemobaHotfixBoot.ActiveVersion, StringComparison.Ordinal))
                {
                    if (string.IsNullOrEmpty(_remoteSha256) ||
                        string.IsNullOrEmpty(WemobaHotfixBoot.ActiveSha256) ||
                        string.Equals(_remoteSha256, WemobaHotfixBoot.ActiveSha256, StringComparison.OrdinalIgnoreCase))
                    {
                        _state = StateDone;
                        return;
                    }
                }

                _remoteAbiMatches = !string.IsNullOrEmpty(WemobaHotfixBoot.BakedPatcherAbi) &&
                                    string.Equals(_remoteAbi, WemobaHotfixBoot.BakedPatcherAbi, StringComparison.OrdinalIgnoreCase);

                if (_remoteAbiMatches)
                {
                    if (!IsValidWhitelistedDllName(_remoteDllFile) ||
                        string.IsNullOrEmpty(_remoteSha256) ||
                        _remoteSha256.Length != 64 ||
                        !IsHexString(_remoteSha256))
                    {
                        _state = StateDone;
                        return;
                    }
                }

                _stateStartTime = Time.realtimeSinceStartup;
                _state = StateWaitingLoginReadyToPrompt;
            }
            catch
            {
                _state = StateDone;
            }
            finally
            {
                TryDisposeFinishedWww(finished);
            }
        }

        private void TickWaitingLoginReadyToPrompt()
        {
            // Never pop a login prompt if the player already entered a battle or left the login screen
            if (BattleUitls.CurrentBattle != null)
            {
                _state = StateDone;
                return;
            }
            if (!CoreEntry.m_isInited || CoreEntry.uiMgr == null)
            {
                if (Time.realtimeSinceStartup - _stateStartTime > 12f)
                {
                    _state = StateDone;
                }
                return;
            }
            if (_loginCtrl == null || _loginCtrl.gameObject == null || !_loginCtrl.gameObject.activeInHierarchy)
            {
                _state = StateDone;
                return;
            }

            // Wait briefly for prepareLoign() -> OnDevMode() -> loginSuccessUpdateUI() to activate m_enterGameUIGO (「进入游戏」 view)
            bool enterViewActive = (_loginCtrl.m_enterGameUIGO != null && _loginCtrl.m_enterGameUIGO.activeInHierarchy);
            if (!enterViewActive && (Time.realtimeSinceStartup - _stateStartTime) < WaitEnterGamePanelMaxSeconds)
            {
                return;
            }

            // If player already tapped 「进入游戏」 and roll spinner is active, stay out of their way
            if (enterViewActive && _loginCtrl.m_rollSpriteGO != null && _loginCtrl.m_rollSpriteGO.activeSelf)
            {
                _state = StateDone;
                return;
            }

            _state = StatePromptShowing;
            ShowUpdatePromptMessageBox();
        }

        private void ShowUpdatePromptMessageBox()
        {
            try
            {
                if (_remoteAbiMatches)
                {
                    int sizeKb = (_remoteBytes > 0) ? ((_remoteBytes + 512) / 1024) : 266;
                    if (sizeKb < 1)
                    {
                        sizeKb = 1;
                    }
                    string msg =
                        "检测到新版本 " + _remoteVersion + "（约 " + sizeKb.ToString() + " KB），无需重下安装包。\n" +
                        "点击「确定」立即更新（约 2 秒）。";

                    MessageBox.Show(
                        msg,
                        0,
                        new MessageBox.IntDelegate(OnConfirmDownloadHotfix),
                        new MessageBox.IntDelegate(OnCancelPrompt),
                        MESSAGEBOXTYPE.Both,
                        "确定",
                        "取消",
                        new MessageBox.IntDelegate(OnCancelPrompt),
                        "发现补丁更新",
                        false,
                        true
                    );
                }
                else
                {
                    string msg = "发现底包更新（" + _remoteVersion + "），本次涉及底层改动，请安装最新 APK。";
                    MessageBox.Show(
                        msg,
                        0,
                        new MessageBox.IntDelegate(OnCancelPrompt),
                        new MessageBox.IntDelegate(OnCancelPrompt),
                        MESSAGEBOXTYPE.Single,
                        "确定",
                        string.Empty,
                        new MessageBox.IntDelegate(OnCancelPrompt),
                        "发现底包更新",
                        false,
                        true
                    );
                    _state = StateDone;
                }
            }
            catch
            {
                _state = StateDone;
            }
        }

        private void OnCancelPrompt(int id)
        {
            _state = StateDone;
        }

        private void OnConfirmDownloadHotfix(int id)
        {
            string baseUrl = NormalizeBaseUrl(WemobaHotfixBoot.BakedHotfixBaseUrl);
            if (string.IsNullOrEmpty(baseUrl) || string.IsNullOrEmpty(_remoteDllFile))
            {
                _state = StateDone;
                return;
            }

            try
            {
                TipsMgr.ShowSysTips("正在下载热更新补丁...", null, string.Empty);
            }
            catch
            {
            }

            try
            {
                string dllUrl = baseUrl + "/" + _remoteDllFile + "?t=" + GetCacheBustTick();
                _activeWww = new WWW(dllUrl);
                _stateStartTime = Time.realtimeSinceStartup;
                _state = StateDownloadingDll;
            }
            catch
            {
                _activeWww = null;
                _state = StateDone;
                TryShowTips("补丁下载启动失败，请稍后重试");
            }
        }

        private void TickDownloadingDll()
        {
            if (_activeWww == null)
            {
                _state = StateDone;
                return;
            }

            float elapsed = Time.realtimeSinceStartup - _stateStartTime;
            if (!_activeWww.isDone)
            {
                if (elapsed > DllDownloadTimeoutSeconds)
                {
                    _activeWww = null;
                    _state = StateDone;
                    TryShowTips("补丁下载超时，已跳过本次更新");
                }
                return;
            }

            WWW finished = _activeWww;
            _activeWww = null;

            try
            {
                if (!string.IsNullOrEmpty(finished.error))
                {
                    _state = StateDone;
                    TryShowTips("补丁下载失败，请检查网络后重试");
                    return;
                }

                byte[] dllBytes = finished.bytes;
                if (dllBytes == null || dllBytes.Length < 4096 ||
                    (_remoteBytes > 0 && dllBytes.Length != _remoteBytes))
                {
                    _state = StateDone;
                    TryShowTips("补丁大小校验未通过，已放弃覆盖");
                    return;
                }

                string actualSha = WemobaHotfixBoot.ComputeSha256Hex(dllBytes);
                if (!string.Equals(actualSha, _remoteSha256, StringComparison.OrdinalIgnoreCase))
                {
                    Debug.LogWarning("[WemobaHotfix] Downloaded DLL SHA-256 mismatch: got " + actualSha +
                                     ", expected " + _remoteSha256);
                    _state = StateDone;
                    TryShowTips("补丁 SHA-256 校验失败，已安全拦截");
                    return;
                }

                bool saved = WemobaHotfixBoot.PersistVerifiedHotfixToDisk(
                    dllBytes,
                    _remoteVersion,
                    WemobaHotfixBoot.BakedPatcherAbi,
                    actualSha);

                if (!saved)
                {
                    _state = StateDone;
                    TryShowTips("补丁写入存储失败，请检查存储空间");
                    return;
                }

                _state = StatePromptShowing;
                string doneMsg =
                    "更新完成（" + _remoteVersion + "）！\n" +
                    "点击「确定」退出游戏，重新打开即可生效。";

                MessageBox.Show(
                    doneMsg,
                    0,
                    new MessageBox.IntDelegate(OnConfirmQuitAfterHotfix),
                    new MessageBox.IntDelegate(OnConfirmQuitAfterHotfix),
                    MESSAGEBOXTYPE.Single,
                    "确定",
                    string.Empty,
                    new MessageBox.IntDelegate(OnConfirmQuitAfterHotfix),
                    "更新完成",
                    false,
                    true
                );
            }
            catch
            {
                _state = StateDone;
                TryShowTips("补丁校验异常，已跳过更新");
            }
            finally
            {
                TryDisposeFinishedWww(finished);
            }
        }

        private void OnConfirmQuitAfterHotfix(int id)
        {
            try
            {
                PlayerPrefs.Save();
            }
            catch
            {
            }

            if (Application.platform == RuntimePlatform.Android)
            {
                TryFinishAndroidActivityGracefully();
                _exitKillDeadline = Time.realtimeSinceStartup + 0.25f;
                _state = StateWaitingExitKill;
            }
            else
            {
                _state = StateDone;
            }

            try
            {
                Application.Quit();
            }
            catch
            {
            }
        }

        private static void TryFinishAndroidActivityGracefully()
        {
            try
            {
                IntPtr unityPlayerCls = AndroidJNI.FindClass("com/unity3d/player/UnityPlayer");
                if (unityPlayerCls == IntPtr.Zero)
                {
                    return;
                }
                IntPtr activityFid = AndroidJNI.GetStaticFieldID(unityPlayerCls, "currentActivity", "Landroid/app/Activity;");
                if (activityFid == IntPtr.Zero)
                {
                    return;
                }
                IntPtr activityObj = AndroidJNI.GetStaticObjectField(unityPlayerCls, activityFid);
                if (activityObj == IntPtr.Zero)
                {
                    return;
                }

                IntPtr activityCls = AndroidJNI.FindClass("android/app/Activity");
                if (activityCls != IntPtr.Zero)
                {
                    IntPtr moveBackMid = AndroidJNI.GetMethodID(activityCls, "moveTaskToBack", "(Z)Z");
                    if (moveBackMid != IntPtr.Zero)
                    {
                        jvalue[] args = new jvalue[1];
                        args[0].z = true;
                        AndroidJNI.CallBooleanMethod(activityObj, moveBackMid, args);
                    }
                    IntPtr finishMid = AndroidJNI.GetMethodID(activityCls, "finish", "()V");
                    if (finishMid != IntPtr.Zero)
                    {
                        AndroidJNI.CallVoidMethod(activityObj, finishMid, new jvalue[0]);
                    }
                }
            }
            catch
            {
            }
        }

        private static void ForceKillAndroidProcessForColdStart()
        {
            try
            {
                if (Application.platform != RuntimePlatform.Android)
                {
                    return;
                }
                IntPtr procCls = AndroidJNI.FindClass("android/os/Process");
                if (procCls == IntPtr.Zero)
                {
                    return;
                }
                IntPtr myPidMid = AndroidJNI.GetStaticMethodID(procCls, "myPid", "()I");
                IntPtr killMid = AndroidJNI.GetStaticMethodID(procCls, "killProcess", "(I)V");
                if (myPidMid != IntPtr.Zero && killMid != IntPtr.Zero)
                {
                    int pid = AndroidJNI.CallStaticIntMethod(procCls, myPidMid, new jvalue[0]);
                    if (pid > 0)
                    {
                        jvalue[] args = new jvalue[1];
                        args[0].i = pid;
                        AndroidJNI.CallStaticVoidMethod(procCls, killMid, args);
                    }
                }
            }
            catch
            {
            }
        }

        private static void TryShowTips(string msg)
        {
            try
            {
                TipsMgr.ShowSysTips(msg, null, string.Empty);
            }
            catch
            {
            }
        }

        private static void TryDisposeFinishedWww(WWW w)
        {
            try
            {
                if (w != null && w.isDone)
                {
                    w.Dispose();
                }
            }
            catch
            {
            }
        }

        private static string NormalizeBaseUrl(string raw)
        {
            if (string.IsNullOrEmpty(raw))
            {
                return string.Empty;
            }
            string s = raw.Trim();
            while (s.EndsWith("/", StringComparison.Ordinal))
            {
                s = s.Substring(0, s.Length - 1);
            }
            string pHttp = "http" + "://";
            string pHttps = "https" + "://";
            if (!s.StartsWith(pHttp, StringComparison.OrdinalIgnoreCase) &&
                !s.StartsWith(pHttps, StringComparison.OrdinalIgnoreCase))
            {
                return string.Empty;
            }
            return s;
        }

        private static string GetCacheBustTick()
        {
            long sec = DateTime.UtcNow.Ticks / 10000000L;
            return sec.ToString();
        }

        private static string DecodeUtf8StripBom(byte[] raw)
        {
            if (raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF)
            {
                return Encoding.UTF8.GetString(raw, 3, raw.Length - 3);
            }
            return Encoding.UTF8.GetString(raw, 0, raw.Length);
        }

        private static bool IsValidWhitelistedDllName(string name)
        {
            if (string.IsNullOrEmpty(name) || name.Length > 128)
            {
                return false;
            }
            if (!name.StartsWith("WemobaLanRuntime", StringComparison.Ordinal) ||
                !name.EndsWith(".dll", StringComparison.Ordinal))
            {
                return false;
            }
            if (name.IndexOf("..", StringComparison.Ordinal) >= 0)
            {
                return false;
            }
            for (int i = 0; i < name.Length; i++)
            {
                char c = name[i];
                bool ok = (c >= 'A' && c <= 'Z') ||
                          (c >= 'a' && c <= 'z') ||
                          (c >= '0' && c <= '9') ||
                          c == '.' || c == '_' || c == '-';
                if (!ok)
                {
                    return false;
                }
            }
            return true;
        }

        private static bool IsHexString(string s)
        {
            if (string.IsNullOrEmpty(s))
            {
                return false;
            }
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                bool ok = (c >= '0' && c <= '9') ||
                          (c >= 'a' && c <= 'f') ||
                          (c >= 'A' && c <= 'F');
                if (!ok)
                {
                    return false;
                }
            }
            return true;
        }

        /// <summary>
        /// Zero-generic pure C# 2.0 JSON object reader for hotfix-meta.json.
        /// Extracts version, patcher_abi, dll_filename, sha256, and bytes.
        /// </summary>
        internal static bool TryParseHotfixMetaJson(
            string json,
            out string version,
            out string patcherAbi,
            out string dllFilename,
            out string sha256,
            out int byteSize)
        {
            version = string.Empty;
            patcherAbi = string.Empty;
            dllFilename = string.Empty;
            sha256 = string.Empty;
            byteSize = 0;

            if (string.IsNullOrEmpty(json))
            {
                return false;
            }

            version = ExtractJsonStringField(json, "version");
            patcherAbi = ExtractJsonStringField(json, "patcher_abi");
            dllFilename = ExtractJsonStringField(json, "dll_filename");
            sha256 = ExtractJsonStringField(json, "sha256");
            byteSize = ExtractJsonIntField(json, "bytes");

            return !string.IsNullOrEmpty(version) && !string.IsNullOrEmpty(patcherAbi);
        }

        private static int FindJsonValueStart(string json, string key)
        {
            string pattern = "\"" + key + "\"";
            int searchPos = 0;
            while (searchPos < json.Length)
            {
                int idx = json.IndexOf(pattern, searchPos, StringComparison.Ordinal);
                if (idx < 0)
                {
                    return -1;
                }
                int afterKey = idx + pattern.Length;
                while (afterKey < json.Length && char.IsWhiteSpace(json[afterKey]))
                {
                    afterKey++;
                }
                if (afterKey < json.Length && json[afterKey] == ':')
                {
                    int valPos = afterKey + 1;
                    while (valPos < json.Length && char.IsWhiteSpace(json[valPos]))
                    {
                        valPos++;
                    }
                    return valPos;
                }
                searchPos = idx + pattern.Length;
            }
            return -1;
        }

        private static string ExtractJsonStringField(string json, string key)
        {
            int pos = FindJsonValueStart(json, key);
            if (pos < 0 || pos >= json.Length || json[pos] != '"')
            {
                return string.Empty;
            }

            pos++;
            StringBuilder sb = new StringBuilder();
            while (pos < json.Length)
            {
                char c = json[pos++];
                if (c == '"')
                {
                    return sb.ToString();
                }
                if (c == '\\' && pos < json.Length)
                {
                    char esc = json[pos++];
                    switch (esc)
                    {
                        case '"': sb.Append('"'); break;
                        case '\\': sb.Append('\\'); break;
                        case '/': sb.Append('/'); break;
                        case 'n': sb.Append('\n'); break;
                        case 'r': sb.Append('\r'); break;
                        case 't': sb.Append('\t'); break;
                        case 'u':
                            if (pos + 4 <= json.Length)
                            {
                                string hex4 = json.Substring(pos, 4);
                                int code;
                                if (int.TryParse(
                                        hex4,
                                        System.Globalization.NumberStyles.HexNumber,
                                        System.Globalization.CultureInfo.InvariantCulture,
                                        out code))
                                {
                                    sb.Append((char)code);
                                }
                                pos += 4;
                            }
                            break;
                        default:
                            sb.Append(esc);
                            break;
                    }
                }
                else
                {
                    sb.Append(c);
                }
            }
            return string.Empty;
        }

        private static int ExtractJsonIntField(string json, string key)
        {
            int pos = FindJsonValueStart(json, key);
            if (pos < 0 || pos >= json.Length)
            {
                return 0;
            }
            if (json[pos] == '"')
            {
                string s = ExtractJsonStringField(json, key);
                int parsedStr;
                return int.TryParse(s, out parsedStr) ? parsedStr : 0;
            }
            int end = pos;
            while (end < json.Length && json[end] >= '0' && json[end] <= '9')
            {
                end++;
            }
            if (end <= pos)
            {
                return 0;
            }
            int parsed;
            return int.TryParse(json.Substring(pos, end - pos), out parsed) ? parsed : 0;
        }
    }
}
