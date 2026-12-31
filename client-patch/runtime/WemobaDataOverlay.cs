using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using MobaResDBMeta;
using UnityEngine;

namespace WemobaLan
{
    /// <summary>
    /// Runtime Resource Override (Overlay Layer) for TDR binary tables and SkillFlow XMLs.
    /// Zero third-party deps, zero System.Core, zero generic MethodSpec (Unity 4.7 Mono 2.0 safe).
    ///
    /// Directory layout under Application.persistentDataPath + "/wemoba_overlay":
    ///   tdr/<TableName>.bytes              (native TResHead v7 binary compiled by tools/data_compiler.py)
    ///   tdr/ini.bytes                      (optional UTF-8 language table override)
    ///   skillflow/<logical_path>.xml       (plain UTF-8 XML matching SkillFlowTemplate path, e.g. skillflow/hero/...)
    ///
    /// Built-in combat rules contribute to ActiveDataHash even without external files.
    /// </summary>
    public static class WemobaDataOverlay
    {
        internal const string CleanseDescription = "立即解除可驱散的控制效果，并获得1.5秒霸体，期间免疫控制效果。";

        internal static void EnsurePoseidonInRoster()
        {
            if (GodxRankedLocal.IsRankedDraft() || !MAMI.CoreEntry.gameContext.IDIPInfo.IsHeroShow(59)) return;
            HeroDescCompress config = Moba.HeroCache.GetHeroConfigByID(59);
            if (config == null)
            {
                GameData<DataKey1, HeroDescCompress> table = (GameData<DataKey1, HeroDescCompress>)
                    MAMI.CoreEntry.dataMgr.gameTables[typeof(HeroDescCompress).GetHashCode()];
                config = table.dataTable[DataKey1.Key(59)];
                Moba.HeroCache.heroConfigList[59] = config;
            }
            if (config.bHeroState != 0) return;
            List<Moba.MBHeroData> roster = Moba.HeroCache.heroList;
            Moba.MBHeroData row = null;
            for (int i = 0; i < roster.Count; ++i)
                if (roster[i].heroID == 59) { row = roster[i]; break; }
            // LoginHeroInit refreshes existing entries only after the first login.
            bool missing = row == null;
            if (missing) row = Moba.HeroCache.GetHeroDataByID(59, true);
            if (row == null) row = new Moba.MBHeroData();
            row.heroID = 59;
            row.HeroConfig = config;
            // Before Growth35.Ready, GetHeroSeverDataByID can return an empty HeroDataCS.
            if (row.heroSeverData == null || row.heroSeverData.wID != 59 || missing && row.heroSeverData.dwExpireTime != 0)
                row.heroSeverData = Growth35.Build(59);
            uint skin = row.heroSeverData.dwUsingSkin;
            if (skin >= 10592 && skin <= 10595 && HeroSkinMgr.GetSkinDesc((int)skin) == null)
                row.heroSeverData.dwUsingSkin = (ushort)config.stDefaultSkin.iSkinID;
            Moba.HeroCache.AllHeroList[59] = row;
            if (missing) roster.Add(row);
        }

        // SkillDesc still owns its raw TDR byte arrays here, before MobaSkillData.AddPhase.
        public static void RepairSkillFormula(SkillDesc row)
        {
            if (row != null && row.iId == WemobaHeroFixes.StasisId) row.bDirectCast = 1;
            if (row == null || row.iId != 1720104 || row.stDefaultPhase == null ||
                row.stDefaultPhase.astEffect == null || row.stDefaultPhase.astEffect.Length == 0) return;
            SkillEffectDesc effect = row.stDefaultPhase.astEffect[0];
            if (effect == null || effect.szEffectFormula == null) return;
            string formula = GameDataMgr.GetDBString(effect.szEffectFormula);
            const string broken = "/(tar.EN_ATTR_MAGIC_DEF+100>600)";
            if (string.IsNullOrEmpty(formula) || formula.IndexOf(broken, StringComparison.Ordinal) < 0) return;
            byte[] bytes = Encoding.UTF8.GetBytes(formula.Replace(broken, "/(tar.EN_ATTR_MAGIC_DEF+100)>600)"));
            byte[] fixedFormula = new byte[Math.Max(effect.szEffectFormula.Length, bytes.Length + 1)];
            Buffer.BlockCopy(bytes, 0, fixedFormula, 0, bytes.Length);
            effect.szEffectFormula = fixedFormula;
        }

        // EnergyBuffLocal reads the descriptor every tick and for UI messages,
        // whereas InitHandler snapshots it. Set both from the same match table.
        private static readonly int[] ChargeBuffIds = { 133003, 133004, 161300, 161301, 161302, 161303, 161304, 178030, 178031 };
        private static readonly List<BuffEffectDescCompress> ChargeEffects = new List<BuffEffectDescCompress>();
        private static readonly List<int> ChargePeriods = new List<int>();

        private static Moba.Battle chargeBattle;
        private static Moba.LocalBattleDriver chargeLocalDriver;

        // The local hook runs after base.OnDeInit has detached its battle.
        internal static void EndLocalChargePeriods()
        {
            if (chargeLocalDriver != null && chargeLocalDriver.CurrentBattle == null)
                RestoreChargePeriods(chargeBattle);
        }

        internal static void RestoreChargePeriods(Moba.Battle battle)
        {
            if (battle == null || battle != chargeBattle) return;
            for (int i = 0; i < ChargeEffects.Count; ++i)
                ChargeEffects[i].iTriggerParam1 = ChargePeriods[i];
            ChargeEffects.Clear();
            ChargePeriods.Clear();
            chargeBattle = null;
            chargeLocalDriver = null;
        }

        internal static void BeginChargePeriods(Moba.Battle battle)
        {
            // Retire an unfinished match before reading the global descriptors again.
            RestoreChargePeriods(chargeBattle);
            if (!Moba.BattleUitls.IsUNLIMITED()) return;
            chargeBattle = battle;
            chargeLocalDriver = Moba.BattleDriver.Instance as Moba.LocalBattleDriver;
            GameDataMgr dm = MAMI.CoreEntry.dataMgr;
            GameData<DataKey1, BaseConfig> configs =
                (GameData<DataKey1, BaseConfig>)dm.gameTables[typeof(BaseConfig).GetHashCode()];
            int rate = configs.dataTable[DataKey1.Key(182)].iValue;
            int minimum = configs.dataTable[DataKey1.Key(183)].iValue;
            GameData<DataKey1, BuffDescCompress> buffs =
                (GameData<DataKey1, BuffDescCompress>)dm.gameTables[typeof(BuffDescCompress).GetHashCode()];
            // Collect first. Every descriptor is scaled independently, exactly once.
            for (int j = 0; j < ChargeBuffIds.Length; ++j)
            {
                BuffDescCompress buff = buffs.dataTable[DataKey1.Key(ChargeBuffIds[j])];
                for (int i = 0; i < buff.astEffects.Length; ++i)
                {
                    BuffEffectDescCompress effect = buff.astEffects[i];
                    if (effect.bType != 84 || effect.bTrigger != 2 || ChargeEffects.Contains(effect)) continue;
                    ChargeEffects.Add(effect);
                    ChargePeriods.Add(effect.iTriggerParam1);
                }
            }
            for (int i = 0; i < ChargeEffects.Count; ++i)
                ChargeEffects[i].iTriggerParam1 = Math.Max(minimum, (int)((long)ChargePeriods[i] * (10000 - rate) / 10000));
        }

        private static readonly object InitLock = new object();
        private static bool _initialized;
        private static bool _backportedTdrInjected;
        private static string _overlayRoot = "";
        private static string _activeDataHash = "";
        private static int _tdrCount;
        private static int _skillFlowCount;
        private static int _bevTreeCount;
        private static int _spawnerCount;
        private static string _mapDictOverridePath = "";

        private static readonly Dictionary<string, string> TdrFiles =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        private static readonly Dictionary<string, string> SkillFlowFiles =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        private static readonly Dictionary<string, string> SkillFlowCache =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        private static readonly Dictionary<string, string> BevTreeFiles =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        private static readonly Dictionary<string, string> SpawnerFiles =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        public static string ActiveDataHash
        {
            get
            {
                EnsureInitialized();
                return _activeDataHash;
            }
        }

        public static int ActiveOverrideCount
        {
            get
            {
                EnsureInitialized();
                return _tdrCount + _skillFlowCount + _bevTreeCount + _spawnerCount + (_mapDictOverridePath.Length > 0 ? 1 : 0);
            }
        }

        public static string OverlayRootPath
        {
            get
            {
                EnsureInitialized();
                return _overlayRoot;
            }
        }

        public static void EnsureInitialized()
        {
            if (_initialized)
            {
                return;
            }
            lock (InitLock)
            {
                if (_initialized)
                {
                    return;
                }
                try
                {
                    ScanOverlayLocked();
                }
                catch (Exception ex)
                {
                    Debug.LogWarning("[WemobaDataOverlay] Init failed, falling back to vanilla data: " + ex.Message);
                    TdrFiles.Clear();
                    SkillFlowFiles.Clear();
                    SkillFlowCache.Clear();
                    BevTreeFiles.Clear();
                    SpawnerFiles.Clear();
                    _activeDataHash = "";
                    _tdrCount = 0;
                    _skillFlowCount = 0;
                    _bevTreeCount = 0;
                    _spawnerCount = 0;
                    _mapDictOverridePath = "";
                }
                SetBalanceHash(0, "");
                _initialized = true;
            }
        }

        private static void ScanOverlayLocked()
        {
            TdrFiles.Clear();
            SkillFlowFiles.Clear();
            SkillFlowCache.Clear();
            BevTreeFiles.Clear();
            SpawnerFiles.Clear();
            _activeDataHash = "";
            _tdrCount = 0;
            _skillFlowCount = 0;
            _bevTreeCount = 0;
            _spawnerCount = 0;
            _mapDictOverridePath = "";

            string baseDir = Application.persistentDataPath;
            if (string.IsNullOrEmpty(baseDir))
            {
                return;
            }
            _overlayRoot = Path.Combine(baseDir, "wemoba_overlay");
            if (!Directory.Exists(_overlayRoot))
            {
                return;
            }

            List<string> hashLines = new List<string>();

            string tdrDir = Path.Combine(_overlayRoot, "tdr");
            if (Directory.Exists(tdrDir))
            {
                string[] files = Directory.GetFiles(tdrDir, "*.bytes");
                for (int i = 0; i < files.Length; i++)
                {
                    string f = files[i];
                    string key = GetStemName(f);
                    if (string.IsNullOrEmpty(key) || key.StartsWith("_"))
                    {
                        continue;
                    }
                    byte[] raw = File.ReadAllBytes(f);
                    TdrFiles[key] = f;
                    hashLines.Add("tdr|" + key + "|" + ComputeSha256Hex(raw));
                }
            }

            string sfDir = Path.Combine(_overlayRoot, "skillflow");
            if (Directory.Exists(sfDir))
            {
                CollectSkillFlowRecursive(sfDir, sfDir, hashLines);
            }

            string bevDir = Path.Combine(_overlayRoot, "bevtree");
            if (Directory.Exists(bevDir))
            {
                string[] bfiles = Directory.GetFiles(bevDir, "*.xml");
                for (int i = 0; i < bfiles.Length; i++)
                {
                    string f = bfiles[i];
                    string key = GetStemName(f);
                    if (string.IsNullOrEmpty(key) || key.StartsWith("_"))
                    {
                        continue;
                    }
                    byte[] raw = File.ReadAllBytes(f);
                    BevTreeFiles[key] = f;
                    hashLines.Add("bevtree|" + key + "|" + ComputeSha256Hex(raw));
                }
            }

            string spDir = Path.Combine(_overlayRoot, "spawner");
            if (Directory.Exists(spDir))
            {
                CollectSpawnerRecursive(spDir, spDir, hashLines);
            }

            string mapDictPath = Path.Combine(Path.Combine(_overlayRoot, "mapdict"), "ResMapDict.xml");
            if (File.Exists(mapDictPath))
            {
                byte[] raw = File.ReadAllBytes(mapDictPath);
                _mapDictOverridePath = mapDictPath;
                hashLines.Add("mapdict|resmapdict|" + ComputeSha256Hex(raw));
            }

            _tdrCount = TdrFiles.Count;
            _skillFlowCount = SkillFlowFiles.Count;
            _bevTreeCount = BevTreeFiles.Count;
            _spawnerCount = SpawnerFiles.Count;

            baseHashLines = hashLines;
        }

        private static List<string> baseHashLines = new List<string>();

        internal static void SetBalanceHash(int rev, string sha)
        {
            List<string> hashLines = new List<string>(baseHashLines);
            hashLines.Add("combat|v26.2|purify:15000:89:1|hook:8500");
            if (rev > 0 && sha.Length > 0) hashLines.Add("balance_patch|" + rev + "|" + sha);
            SortStringsOrdinal(hashLines);
            StringBuilder sb = new StringBuilder(hashLines.Count * 80);
            for (int i = 0; i < hashLines.Count; i++)
            {
                sb.Append(hashLines[i]);
                sb.Append('\n');
            }
            string fullHex = ComputeSha256Hex(Encoding.UTF8.GetBytes(sb.ToString()));
            _activeDataHash = fullHex.Substring(0, 16);
            Debug.Log("[WemobaDataOverlay] Active overlay loaded: tdr=" + _tdrCount +
                ", skillflow=" + _skillFlowCount + ", bevtree=" + _bevTreeCount +
                ", spawner=" + _spawnerCount + ", mapdict=" + (_mapDictOverridePath.Length > 0 ? 1 : 0) +
                ", data_hash=" + _activeDataHash + ", root=" + _overlayRoot);
        }

        private static string GetStemName(string fullPath)
        {
            string fn = Path.GetFileName(fullPath);
            if (string.IsNullOrEmpty(fn))
            {
                return "";
            }
            int dot = fn.LastIndexOf('.');
            return dot > 0 ? fn.Substring(0, dot) : fn;
        }

        private static void SortStringsOrdinal(List<string> items)
        {
            for (int i = 1; i < items.Count; i++)
            {
                string key = items[i];
                int j = i - 1;
                while (j >= 0 && string.CompareOrdinal(items[j], key) > 0)
                {
                    items[j + 1] = items[j];
                    j--;
                }
                items[j + 1] = key;
            }
        }

        private static void CollectSkillFlowRecursive(string rootDir, string curDir, List<string> hashLines)
        {
            string[] files = Directory.GetFiles(curDir, "*.xml");
            for (int i = 0; i < files.Length; i++)
            {
                string f = files[i];
                string fname = Path.GetFileName(f);
                if (string.IsNullOrEmpty(fname) || fname.StartsWith("_"))
                {
                    continue;
                }
                string rel = f.Substring(rootDir.Length).Replace('\\', '/').TrimStart('/');
                if (rel.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
                {
                    rel = rel.Substring(0, rel.Length - 4);
                }
                string logicalKey = ("skillflow/" + rel).ToLowerInvariant();
                byte[] raw = File.ReadAllBytes(f);
                SkillFlowFiles[logicalKey] = f;
                hashLines.Add("skillflow|" + logicalKey + "|" + ComputeSha256Hex(raw));
            }
            string[] subDirs = Directory.GetDirectories(curDir);
            for (int i = 0; i < subDirs.Length; i++)
            {
                CollectSkillFlowRecursive(rootDir, subDirs[i], hashLines);
            }
        }

        private static void CollectSpawnerRecursive(string rootDir, string curDir, List<string> hashLines)
        {
            string[] files = Directory.GetFiles(curDir, "*.bytes");
            for (int i = 0; i < files.Length; i++)
            {
                string f = files[i];
                string fname = Path.GetFileName(f);
                if (string.IsNullOrEmpty(fname) || fname.StartsWith("_"))
                {
                    continue;
                }
                string rel = f.Substring(rootDir.Length).Replace('\\', '/').TrimStart('/');
                if (rel.EndsWith(".bytes", StringComparison.OrdinalIgnoreCase))
                {
                    rel = rel.Substring(0, rel.Length - 6);
                }
                string logicalKey = rel.ToLowerInvariant();
                byte[] raw = File.ReadAllBytes(f);
                SpawnerFiles[logicalKey] = f;
                hashLines.Add("spawner|" + logicalKey + "|" + ComputeSha256Hex(raw));
            }
            string[] subDirs = Directory.GetDirectories(curDir);
            for (int i = 0; i < subDirs.Length; i++)
            {
                CollectSpawnerRecursive(rootDir, subDirs[i], hashLines);
            }
        }

        public static bool TryGetMapDictXmlOverride(out string xmlText)
        {
            xmlText = null;
            EnsureInitialized();
            if (_mapDictOverridePath.Length == 0)
            {
                return false;
            }
            try
            {
                string xml = File.ReadAllText(_mapDictOverridePath, Encoding.UTF8);
                if (!string.IsNullOrEmpty(xml))
                {
                    xmlText = xml;
                    Debug.Log("[WemobaDataOverlay] Overrode ResMapDict.xml (" + xml.Length + " chars)");
                    return true;
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaDataOverlay] Failed reading ResMapDict.xml override: " + ex.Message);
            }
            return false;
        }

        public static string ResolveBevTreeXml(string origXml, int bevId)
        {
            EnsureInitialized();
            if (_bevTreeCount == 0)
            {
                return origXml;
            }
            string key = bevId.ToString();
            string filePath;
            if (!BevTreeFiles.TryGetValue(key, out filePath))
            {
                return origXml;
            }
            try
            {
                string xml = File.ReadAllText(filePath, Encoding.UTF8);
                if (!string.IsNullOrEmpty(xml))
                {
                    Debug.Log("[WemobaDataOverlay] Overrode BevTree XML '" + key + "' (" + xml.Length + " chars)");
                    return xml;
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaDataOverlay] Failed reading BevTree override '" + key + "': " + ex.Message);
            }
            return origXml;
        }

        public static byte[] ResolvePvpSpawnerBytes(byte[] origBytes, string mapName, int id)
        {
            EnsureInitialized();
            if (_spawnerCount == 0 || string.IsNullOrEmpty(mapName))
            {
                return origBytes;
            }
            string normMap = HDSceneController.GetNormalSceneName(mapName);
            string key = (id <= 0 ? ("moba/map/" + normMap + "/spawner") : ("moba/map/" + normMap + "/spawner" + id)).ToLowerInvariant();
            return ResolveSpawnerByKey(origBytes, key);
        }

        public static byte[] ResolvePveSpawnerBytes(byte[] origBytes, int id)
        {
            EnsureInitialized();
            if (_spawnerCount == 0 || id <= 0)
            {
                return origBytes;
            }
            return ResolveSpawnerByKey(origBytes, "moba/spawner/" + id);
        }

        private static byte[] ResolveSpawnerByKey(byte[] origBytes, string key)
        {
            string filePath;
            if (!SpawnerFiles.TryGetValue(key, out filePath))
            {
                return origBytes;
            }
            try
            {
                byte[] overridden = File.ReadAllBytes(filePath);
                if (overridden != null && overridden.Length > 0)
                {
                    Debug.Log("[WemobaDataOverlay] Overrode Spawner '" + key + "' (" + overridden.Length + " bytes)");
                    return overridden;
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaDataOverlay] Failed reading Spawner override '" + key + "': " + ex.Message);
            }
            return origBytes;
        }

        public static byte[] ResolveTdrBytes(string tableName, byte[] origBytes)
        {
            EnsureInitialized();
            if (_tdrCount == 0 || string.IsNullOrEmpty(tableName))
            {
                return origBytes;
            }
            string filePath;
            if (!TdrFiles.TryGetValue(tableName, out filePath))
            {
                return origBytes;
            }
            try
            {
                byte[] overridden = File.ReadAllBytes(filePath);
                if (overridden != null && overridden.Length > 0)
                {
                    Debug.Log("[WemobaDataOverlay] Overrode TDR table '" + tableName + "' (" + overridden.Length + " bytes)");
                    return overridden;
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaDataOverlay] Failed reading TDR override '" + tableName + "': " + ex.Message);
            }
            return origBytes;
        }

        public static string ResolveSkillFlowXml(string origXml, string path)
        {
            EnsureInitialized();
            if (_skillFlowCount == 0 || string.IsNullOrEmpty(path))
            {
                return origXml;
            }
            string norm = path.Trim().Replace('\\', '/').ToLowerInvariant();
            if (norm.EndsWith(".xml", StringComparison.Ordinal))
            {
                norm = norm.Substring(0, norm.Length - 4);
            }
            string cached;
            if (SkillFlowCache.TryGetValue(norm, out cached))
            {
                return cached;
            }
            string filePath;
            if (!SkillFlowFiles.TryGetValue(norm, out filePath))
            {
                return origXml;
            }
            try
            {
                string xml = File.ReadAllText(filePath, Encoding.UTF8);
                if (!string.IsNullOrEmpty(xml))
                {
                    SkillFlowCache[norm] = xml;
                    Debug.Log("[WemobaDataOverlay] Overrode SkillFlow XML '" + norm + "' (" + xml.Length + " chars)");
                    return xml;
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaDataOverlay] Failed reading SkillFlow override '" + norm + "': " + ex.Message);
            }
            return origXml;
        }

        // Pure Mono 2.0 FIPS 180-4 SHA-256 (avoids Unity 4.7 stripped CryptoConfig.CreateFromName)
        private static readonly uint[] ShaK = new uint[64]
        {
            0x428a2f98u, 0x71374491u, 0xb5c0fbcfu, 0xe9b5dba5u, 0x3956c25bu, 0x59f111f1u, 0x923f82a4u, 0xab1c5ed5u,
            0xd807aa98u, 0x12835b01u, 0x243185beu, 0x550c7dc3u, 0x72be5d74u, 0x80deb1feu, 0x9bdc06a7u, 0xc19bf174u,
            0xe49b69c1u, 0xefbe4786u, 0x0fc19dc6u, 0x240ca1ccu, 0x2de92c6fu, 0x4a7484aau, 0x5cb0a9dcu, 0x76f988dau,
            0x983e5152u, 0xa831c66du, 0xb00327c8u, 0xbf597fc7u, 0xc6e00bf3u, 0xd5a79147u, 0x06ca6351u, 0x14292967u,
            0x27b70a85u, 0x2e1b2138u, 0x4d2c6dfcu, 0x53380d13u, 0x650a7354u, 0x766a0abbu, 0x81c2c92eu, 0x92722c85u,
            0xa2bfe8a1u, 0xa81a664bu, 0xc24b8b70u, 0xc76c51a3u, 0xd192e819u, 0xd6990624u, 0xf40e3585u, 0x106aa070u,
            0x19a4c116u, 0x1e376c08u, 0x2748774cu, 0x34b0bcb5u, 0x391c0cb3u, 0x4ed8aa4au, 0x5b9cca4fu, 0x682e6ff3u,
            0x748f82eeu, 0x78a5636fu, 0x84c87814u, 0x8cc70208u, 0x90befffau, 0xa4506cebu, 0xbef9a3f7u, 0xc67178f2u
        };

        private static uint RotR(uint x, int n)
        {
            return (x >> n) | (x << (32 - n));
        }

        private static string ComputeSha256Hex(byte[] data)
        {
            uint h0 = 0x6a09e667u, h1 = 0xbb67ae85u, h2 = 0x3c6ef372u, h3 = 0xa54ff53au;
            uint h4 = 0x510e527fu, h5 = 0x9b05688cu, h6 = 0x1f83d9abu, h7 = 0x5be0cd19u;
            int len = data != null ? data.Length : 0;
            int paddedLen = ((len + 9 + 63) / 64) * 64;
            byte[] buf = new byte[paddedLen];
            if (len > 0)
            {
                Buffer.BlockCopy(data, 0, buf, 0, len);
            }
            buf[len] = 0x80;
            ulong bitLen = (ulong)len * 8UL;
            for (int i = 0; i < 8; i++)
            {
                buf[paddedLen - 1 - i] = (byte)((bitLen >> (i * 8)) & 0xFFUL);
            }

            uint[] w = new uint[64];
            for (int off = 0; off < paddedLen; off += 64)
            {
                for (int i = 0; i < 16; i++)
                {
                    int j = off + i * 4;
                    w[i] = ((uint)buf[j] << 24) | ((uint)buf[j + 1] << 16) | ((uint)buf[j + 2] << 8) | (uint)buf[j + 3];
                }
                for (int i = 16; i < 64; i++)
                {
                    uint s0 = RotR(w[i - 15], 7) ^ RotR(w[i - 15], 18) ^ (w[i - 15] >> 3);
                    uint s1 = RotR(w[i - 2], 17) ^ RotR(w[i - 2], 19) ^ (w[i - 2] >> 10);
                    w[i] = w[i - 16] + s0 + w[i - 7] + s1;
                }
                uint a = h0, b = h1, c = h2, d = h3, e = h4, f = h5, g = h6, h = h7;
                for (int i = 0; i < 64; i++)
                {
                    uint S1 = RotR(e, 6) ^ RotR(e, 11) ^ RotR(e, 25);
                    uint ch = (e & f) ^ ((~e) & g);
                    uint t1 = h + S1 + ch + ShaK[i] + w[i];
                    uint S0 = RotR(a, 2) ^ RotR(a, 13) ^ RotR(a, 22);
                    uint maj = (a & b) ^ (a & c) ^ (b & c);
                    uint t2 = S0 + maj;
                    h = g; g = f; f = e; e = d + t1;
                    d = c; c = b; b = a; a = t1 + t2;
                }
                h0 += a; h1 += b; h2 += c; h3 += d;
                h4 += e; h5 += f; h6 += g; h7 += h;
            }
            uint[] hs = new uint[] { h0, h1, h2, h3, h4, h5, h6, h7 };
            char[] hex = new char[64];
            const string digits = "0123456789abcdef";
            for (int i = 0; i < 8; i++)
            {
                uint v = hs[i];
                for (int j = 0; j < 8; j++)
                {
                    hex[i * 8 + j] = digits[(int)((v >> (28 - j * 4)) & 0xFu)];
                }
            }
            return new string(hex);
        }

        /// <summary>
        /// W4-1 Part B: Inject Poseidon (#59 bosaidong) t01 skin (wSkinID=10591) into HeroSkinDesc table
        /// at GameDataMgr.AfterLoadTdrFinish() with ZERO generic MethodSpec.
        /// All UI/in-battle assets (Hero_Head_59, H_R_59_10591, H_T_59_10591, char_h_bosaidong) already exist
        /// natively in 1.21.1, and char_h_bosaidong_g.bytes is backported from 1.14.0 via build.sh assets-overlay.
        /// </summary>
        public static void InjectBackportedTdrRows(GameDataMgr dm)
        {
            if (dm == null || dm.gameTables == null)
            {
                return;
            }
            // Reapply on TDR reload, independently of the one-shot skin injection.
            BuffDescCompress cleanse = ((GameData<DataKey1, BuffDescCompress>)
                dm.gameTables[typeof(BuffDescCompress).GetHashCode()]).dataTable[DataKey1.Key(30000008)];
            cleanse.iBuffTime = 15000;
            BuffEffectDescCompress endure = cleanse.astEffects[0];
            endure.bType = (byte)BuffEffectType.BET_ENDURE_EFFECT;
            endure.iIntParam1 = 1;
            endure.szStringParam1 = 0; // DescCompressHelper reserves index zero for "".
            SummonerSkillDesc tipRow = ((GameData<DataKey1, SummonerSkillDesc>)
                dm.gameTables[typeof(SummonerSkillDesc).GetHashCode()]).dataTable[DataKey1.Key(24000005)];
            tipRow.szSkillDesc = new byte[SummonerSkillDesc.LENGTH_szSkillDesc];
            GameDataMgr.StringToDBBytes(tipRow.szSkillDesc, CleanseDescription);
            ReapplyJungleHuntAndArmGroups(dm);
            if (_backportedTdrInjected) return;
            _backportedTdrInjected = true;
            // #90: keep the native AttackCount target, icon and 190001 lifetime.
            // Unequal thresholds fire twice, so change both ends of the cycle.
            object table;
            BuffDescCompress flower;
            if (dm.gameTables.TryGetValue(typeof(BuffDescCompress).GetHashCode(), out table) &&
                ((GameData<DataKey1, BuffDescCompress>)table).dataTable.TryGetValue(DataKey1.Key(190000), out flower))
            {
                BuffEffectDescCompress count = flower.astEffects[0];
                if (count.bTrigger == (byte)BuffEffectTriggerType.BETT_AttackCount && count.iIntParam1 == 190001)
                    count.iTriggerParam1 = count.iTriggerParam2 = 4;
            }
            // 190300 resets cap 30 first, then decrements tar.assassincoe.
            // Buff.OnExit special-cases type 67 and skips ReleaseHandler on
            // replacement. NEW runs the same trigger-7 RPN via normal OnExit.
            if (dm.gameTables.TryGetValue(typeof(BuffDescCompress).GetHashCode(), out table) &&
                ((GameData<DataKey1, BuffDescCompress>)table).dataTable.TryGetValue(DataKey1.Key(190300), out flower))
            {
                BuffEffectDescCompress consume = flower.astEffects[1];
                if (consume.bType == 67 && consume.bTrigger == 7 && consume.iTriggerParam2 == 30)
                    consume.bType = (byte)BuffEffectType.BET_SET_VAR_EFFECT_NEW;
            }
            SkillTipsDesc tip;
            if (dm.gameTables.TryGetValue(typeof(SkillTipsDesc).GetHashCode(), out table) &&
                ((GameData<DataKey1, SkillTipsDesc>)table).dataTable.TryGetValue(DataKey1.Key(1902001), out tip))
                GameDataMgr.StringToDBBytes(tip.szSkillTips, WemobaHeroFixes.FlowerTip);

            HeroDisplayInfo cancer;
            if (dm.gameTables.TryGetValue(typeof(HeroDisplayInfo).GetHashCode(), out table) && table != null &&
                ((GameData<DataKey1, HeroDisplayInfo>)table).dataTable != null &&
                ((GameData<DataKey1, HeroDisplayInfo>)table).dataTable.TryGetValue(DataKey1.Key(92), out cancer) && cancer != null)
            {
                if (GameDataMgr.GetDBString(cancer.szLowModel) == "Prefab/Character/h_quanshi/h_quanshi_low")
                {
                    System.Array.Clear(cancer.szLowModel, 0, cancer.szLowModel.Length);
                    GameDataMgr.StringToDBBytes(cancer.szLowModel, "Prefab/Character/h_quanshi/h_quanshi_pre_low");
                }
                if (GameDataMgr.GetDBString(cancer.szDieeff) == "SkillFlow/MonsterDie/h_quanshi_die")
                {
                    System.Array.Clear(cancer.szDieeff, 0, cancer.szDieeff.Length);
                    GameDataMgr.StringToDBBytes(cancer.szDieeff, "SkillFlow/MonsterDie/quanshi_die");
                }
            }

            try
            {
                object rawTable;
                if (!dm.gameTables.TryGetValue(typeof(HeroSkinDesc).GetHashCode(), out rawTable))
                {
                    return;
                }
                GameData<DataKey1, HeroSkinDesc> skinTable = rawTable as GameData<DataKey1, HeroSkinDesc>;
                if (skinTable == null || skinTable.dataTable == null)
                {
                    return;
                }
                DataKey1 key10591 = DataKey1.Key(10591);
                if (!skinTable.dataTable.ContainsKey(key10591))
                {
                    HeroSkinDesc desc = new HeroSkinDesc();
                    desc.wSkinID = 10591;
                    desc.wHeroID = 59;
                    desc.bMoneyType = 2;
                    desc.iPrice = 500;
                    desc.dwAsyncArenaPrice = 0u;
                    desc.tShowBeginTime = 0uL;
                    desc.tShowEndTime = 0uL;
                    GameDataMgr.StringToDBBytes(desc.szName, "海皇之怒");
                    GameDataMgr.StringToDBBytes(desc.szModel, "Prefab/Character/h_bosaidong/h_bosaidong_t01_pre");
                    GameDataMgr.StringToDBBytes(desc.szUImodel, "Prefab/Character/h_bosaidong_g/h_bosaidong_t01_g_pre");
                    GameDataMgr.StringToDBBytes(desc.szLowModel, "Prefab/Character/h_bosaidong/h_bosaidong_t01_pre_low");
                    GameDataMgr.StringToDBBytes(desc.szAudioPath, "bosaidong");
                    GameDataMgr.StringToDBBytes(desc.szPoster, "H_T_59_10591");
                    skinTable.dataTable[key10591] = desc;
                    HeroSkinMgr.CacheSkin2Hero(10591, 59);
                    Debug.Log("[WemobaDataOverlay] Injected HeroSkinDesc wSkinID=10591 (Poseidon t01)");
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaDataOverlay] InjectBackportedTdrRows (HeroSkinDesc) failed: " + ex.Message);
            }

            // W6 Plan B: Deterministic PVP Building Armor/MagicDef & Backdoor Buff 20020010 anti-cheese fix
            ApplyBuildingMagicResistancePlanB(dm);

            // G2: 11 built-in hidden skins + 8 standalone skin voice packs + 1.19.0 uncensored texts
            WemobaHiddenSkinsAndAudio.ApplyAll(dm);
        }

        private static void PatchBuildingAttrRow(GameData<DataKey1, PvpMonsterAttrDesc> tbl, int id, int minArmor, int minMagicDef)
        {
            PvpMonsterAttrDesc row;
            if (tbl.dataTable.TryGetValue(DataKey1.Key(id), out row) && row != null)
            {
                if (row.iArmor < minArmor) row.iArmor = minArmor;
                if (row.iMagicDef < minMagicDef) row.iMagicDef = minMagicDef;
            }
        }

        private static void ApplyBuildingMagicResistancePlanB(GameDataMgr dm)
        {
            if (dm == null || dm.gameTables == null) return;
            try
            {
                // 1. PvpMonsterAttrDesc: backfill missing Armor & MagicDef on 1v1/3v3 & legacy 5v5 buildings
                object rawPma;
                if (dm.gameTables.TryGetValue(typeof(PvpMonsterAttrDesc).GetHashCode(), out rawPma))
                {
                    GameData<DataKey1, PvpMonsterAttrDesc> pmaTbl = rawPma as GameData<DataKey1, PvpMonsterAttrDesc>;
                    if (pmaTbl != null && pmaTbl.dataTable != null)
                    {
                        // 1v1 / 3v3 towers & crystals (2468~2471): Armor=100, MagicDef=200
                        PatchBuildingAttrRow(pmaTbl, 2468, 100, 200);
                        PatchBuildingAttrRow(pmaTbl, 2470, 100, 200);
                        PatchBuildingAttrRow(pmaTbl, 2469, 100, 200);
                        PatchBuildingAttrRow(pmaTbl, 2471, 100, 200);

                        // Legacy 5v5 towers: Armor=100, MagicDef=300
                        int[] legacyTowers = new int[] { 2444, 2446, 2201, 2221, 2321, 2341, 2456, 2458 };
                        for (int i = 0; i < legacyTowers.Length; i++)
                        {
                            PatchBuildingAttrRow(pmaTbl, legacyTowers[i], 100, 300);
                        }
                        // Legacy 5v5 crystals: Armor=200, MagicDef=300
                        int[] legacyCrystals = new int[] { 2445, 2447, 2211, 2231, 2331, 2351, 2457, 2459 };
                        for (int i = 0; i < legacyCrystals.Length; i++)
                        {
                            PatchBuildingAttrRow(pmaTbl, legacyCrystals[i], 200, 300);
                        }
                    }
                }

                // 2. CreatureDescCompress: ensure legacy 2456~2459 buildings carry backdoor detector Buff 20020010
                object rawCr;
                if (dm.gameTables.TryGetValue(typeof(CreatureDescCompress).GetHashCode(), out rawCr))
                {
                    GameData<DataKey1, CreatureDescCompress> crTbl = rawCr as GameData<DataKey1, CreatureDescCompress>;
                    if (crTbl != null && crTbl.dataTable != null)
                    {
                        int[] legacyNoBuff = new int[] { 2456, 2457, 2458, 2459 };
                        for (int i = 0; i < legacyNoBuff.Length; i++)
                        {
                            CreatureDescCompress cr;
                            if (crTbl.dataTable.TryGetValue(DataKey1.Key(legacyNoBuff[i]), out cr) && cr != null)
                            {
                                if (cr.iInitialBuffID == 0) cr.iInitialBuffID = 20020010;
                            }
                        }
                    }
                }

                // 3. BuffDescCompress: fix Buff 20020010 backdoor shield cheese (iTriggerParam1: 1007005 -> 7)
                //    so both mount & unmount strictly check OppositeDogface (enemy minions) every 0.5s!
                object rawBuff;
                if (dm.gameTables.TryGetValue(typeof(BuffDescCompress).GetHashCode(), out rawBuff))
                {
                    GameData<DataKey1, BuffDescCompress> buffTbl = rawBuff as GameData<DataKey1, BuffDescCompress>;
                    if (buffTbl != null && buffTbl.dataTable != null)
                    {
                        BuffDescCompress b20020010;
                        if (buffTbl.dataTable.TryGetValue(DataKey1.Key(20020010), out b20020010) &&
                            b20020010 != null && b20020010.astEffects != null && b20020010.astEffects.Length > 0 &&
                            b20020010.astEffects[0] != null && b20020010.astEffects[0].bType == 79)
                        {
                            b20020010.astEffects[0].iTriggerParam1 = 7;
                            Debug.Log("[WemobaDataOverlay] W6 Plan B applied: legacy building MR/Armor + Buff 20020010 anti-cheese (7)");
                        }
                        // 4. Equipment audit (v24-hf8): 众神之力 (1245) self move-speed buffs 12450002/12450004
                        //    had bCategory=2 (DEBUFF) so Purify/Magic Immunity could block or cleanse own speed boost.
                        BuffDescCompress b1245a;
                        if (buffTbl.dataTable.TryGetValue(DataKey1.Key(12450002), out b1245a) && b1245a != null)
                            b1245a.bCategory = 0;
                        BuffDescCompress b1245b;
                        if (buffTbl.dataTable.TryGetValue(DataKey1.Key(12450004), out b1245b) && b1245b != null)
                            b1245b.bCategory = 0;

                        // 5. Balance Batch P1/P2/P3 (in-memory BuffDescCompress overrides, deterministic across clients):
                        ApplyBalanceBuffOverrides(buffTbl.dataTable);
                    }
                }

                // 5. Equipment audit (v24-hf8): Fix 3 PVPArmDesc unique-passive group iID collisions
                //    - 1327 狂暴铠甲 / 1347 亚瑟王之铠 (腐蚀减甲光环) collided on iID=25 with 1127 能量护手 / 1147 巫师护臂 (护盾)
                //    - 1408 抗魔长靴-灵巧 (+20移速) collided on iID=32 with jungle knives 1501/1521/1522/1523 (狩猎经验)
                //    - 1409 神速长靴-统帅 / 1411 重甲战靴-统帅 (+8%友军移速光环) collided on iID=33 with jungle knives (野怪真伤)
                object rawArm;
                if (dm.gameTables.TryGetValue(typeof(PVPArmDesc).GetHashCode(), out rawArm))
                {
                    GameData<DataKey1, PVPArmDesc> armTbl = rawArm as GameData<DataKey1, PVPArmDesc>;
                    if (armTbl != null && armTbl.dataTable != null)
                    {
                        ReassignArmPassiveGroup(armTbl.dataTable, 1327, 13270003, 25, 125);
                        ReassignArmPassiveGroup(armTbl.dataTable, 1347, 13470003, 25, 125);
                        // The 54xx and 64xx shops reuse both the boot and jungle passive groups.
                        foreach (int series in new int[] { 1400, 5400, 6400 })
                        {
                            ReassignArmPassiveGroup(armTbl.dataTable, series + 8, 14080002, 32, 132);
                            ReassignArmPassiveGroup(armTbl.dataTable, series + 9, 14090002, 33, 133);
                            ReassignArmPassiveGroup(armTbl.dataTable, series + 11, 14090002, 33, 133);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaDataOverlay] ApplyBuildingMagicResistancePlanB failed: " + ex.Message);
            }
        }

        private static void ReapplyJungleHuntAndArmGroups(GameDataMgr dm)
        {
            object rawBuff;
            if (dm.gameTables.TryGetValue(typeof(BuffDescCompress).GetHashCode(), out rawBuff))
            {
                GameData<DataKey1, BuffDescCompress> buffTbl = rawBuff as GameData<DataKey1, BuffDescCompress>;
                if (buffTbl != null && buffTbl.dataTable != null)
                {
                    int[] huntBuffs = new int[] { 15010004, 15210004, 15220004, 15230004 };
                    for (int i = 0; i < huntBuffs.Length; i++)
                    {
                        BuffDescCompress hb;
                        if (buffTbl.dataTable.TryGetValue(DataKey1.Key(huntBuffs[i]), out hb) && hb != null && hb.astEffects != null)
                        {
                            for (int e = 0; e < hb.astEffects.Length; e++)
                            {
                                BuffEffectDescCompress ef = hb.astEffects[e];
                                if (ef != null && ef.bType == 36) ef.iIntParam2 = 7160019;
                            }
                        }
                    }
                }
            }
            object rawArm;
            if (dm.gameTables.TryGetValue(typeof(PVPArmDesc).GetHashCode(), out rawArm))
            {
                GameData<DataKey1, PVPArmDesc> armTbl = rawArm as GameData<DataKey1, PVPArmDesc>;
                if (armTbl != null && armTbl.dataTable != null)
                {
                    ReassignArmPassiveGroup(armTbl.dataTable, 1327, 13270003, 25, 125);
                    ReassignArmPassiveGroup(armTbl.dataTable, 1347, 13470003, 25, 125);
                    foreach (int series in new int[] { 1400, 5400, 6400 })
                    {
                        ReassignArmPassiveGroup(armTbl.dataTable, series + 8, 14080002, 32, 132);
                        ReassignArmPassiveGroup(armTbl.dataTable, series + 9, 14090002, 33, 133);
                        ReassignArmPassiveGroup(armTbl.dataTable, series + 11, 14090002, 33, 133);
                    }
                }
            }
        }

        private static void ReassignArmPassiveGroup(
            Dictionary<DataKey1, PVPArmDesc> table, int armId, int buffId, int oldGroupId, int newGroupId)
        {
            PVPArmDesc arm;
            if (!table.TryGetValue(DataKey1.Key(armId), out arm) || arm == null || arm.astBuffList == null) return;
            for (int i = 0; i < arm.astBuffList.Length; i++)
            {
                PVPArmBuff b = arm.astBuffList[i];
                if (b != null && b.iID == oldGroupId && b.iBuffID == buffId)
                {
                    b.iID = newGroupId;
                }
            }
        }

        private static int GetCompressedStringId(string value)
        {
            System.Reflection.FieldInfo fi = typeof(WareDescCompress).GetField(
                "helper", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
            if (fi == null) return 0;
            DescCompressHelper helper = fi.GetValue(null) as DescCompressHelper;
            return (helper != null) ? helper.GetStringId(value) : 0;
        }

        private static void SetBuffTime(Dictionary<DataKey1, BuffDescCompress> buffs, int id, int timeD4)
        {
            BuffDescCompress b;
            if (buffs.TryGetValue(DataKey1.Key(id), out b) && b != null)
            {
                b.iBuffTime = timeD4;
            }
        }

        private static void SetBuffFirstEffectFormula(Dictionary<DataKey1, BuffDescCompress> buffs, int id, string formula)
        {
            BuffDescCompress b;
            if (!buffs.TryGetValue(DataKey1.Key(id), out b) || b == null ||
                b.astEffects == null || b.astEffects.Length == 0 || b.astEffects[0] == null)
            {
                return;
            }
            int sid = GetCompressedStringId(formula);
            if (sid > 0) b.astEffects[0].szStringParam1 = sid;
        }

        private static void ApplyBalanceBuffOverrides(Dictionary<DataKey1, BuffDescCompress> buffs)
        {
            // P1 #56 路西法 S2 (156021, 156023, 156025, 156027, 156029):
            // Base cast (miss): remove physical/magic DR (attr 48/49) & halve move speed (30/35/40/45% -> 15/18/20/22%).
            // Landing S2 on an enemy hero unlocks conditional DR + bonus speed in WemobaHeroFixes.cs.
            int[] luciferS2 = new int[] { 156021, 156023, 156025, 156027, 156029 };
            string[] luciferMissSpeed = new string[] { "1500", "1500", "1800", "2000", "2200" };
            for (int i = 0; i < luciferS2.Length; i++)
            {
                BuffDescCompress b;
                if (!buffs.TryGetValue(DataKey1.Key(luciferS2[i]), out b) || b == null || b.astEffects == null) continue;
                int missSpdSid = GetCompressedStringId(luciferMissSpeed[i]);
                for (int e = 0; e < b.astEffects.Length; e++)
                {
                    BuffEffectDescCompress ef = b.astEffects[e];
                    if (ef == null || ef.bType != 6) continue;
                    if (ef.iIntParam1 == 48 || ef.iIntParam1 == 49)
                    {
                        ef.szStringParam1 = 0;
                        ef.szStringParam2 = 0;
                    }
                    else if (ef.iIntParam1 == 34 && missSpdSid > 0)
                    {
                        ef.szStringParam2 = missSpdSid;
                    }
                }
            }
            // P1 #56 路西法 R: Lv1 5.0s -> 4.0s, Lv2 7.0s -> 5.0s.
            SetBuffTime(buffs, 156033, 40000);
            SetBuffTime(buffs, 156035, 40000);
            SetBuffTime(buffs, 156036, 50000);
            SetBuffTime(buffs, 156038, 50000);

            // P1 #90 吞神童子 S2: mark 5.0s -> 3.0s, stun 2.0s -> 0.5s (single-trigger clear already in WemobaHeroFixes.cs).
            SetBuffTime(buffs, 190200, 30000);
            SetBuffTime(buffs, 190201, 5000);

            // P2 #72 雷神之锤 R: 10s total heal 30%/50% -> 55%/65% max HP.
            SetBuffFirstEffectFormula(buffs, 172031, "tar.EN_ATTR_MAX_HP*55/1000");
            SetBuffFirstEffectFormula(buffs, 172032, "tar.EN_ATTR_MAX_HP*65/1000");

            // P2 #67 吕布 S2: boost shield base values (120/180/240/300 -> 240/320/410/500).
            SetBuffFirstEffectFormula(buffs, 167021, "240+att.EN_ATTR_MAX_HP/20+att.EN_ATTR_ATK/4");
            SetBuffFirstEffectFormula(buffs, 167022, "320+att.EN_ATTR_MAX_HP/20+att.EN_ATTR_ATK/4");
            SetBuffFirstEffectFormula(buffs, 167023, "410+att.EN_ATTR_MAX_HP/20+att.EN_ATTR_ATK/4");
            SetBuffFirstEffectFormula(buffs, 167024, "500+att.EN_ATTR_MAX_HP/20+att.EN_ATTR_ATK/4");

            // P3 #47 矮人之神 R: base duration 6.0s -> 5.0s (refresh on hero AA capped at 10.0s in WemobaHeroFixes.cs).
            SetBuffTime(buffs, 147030, 50000);
            SetBuffTime(buffs, 147031, 50000);
            SetBuffTime(buffs, 147032, 50000);
            SetBuffTime(buffs, 147041, 50000);

            // P3 #97 叶晓晓 S2: snappier pull toward center (keep 5s shield duration to prevent near-permanent shield).
            BuffDescCompress pull97;
            if (buffs.TryGetValue(DataKey1.Key(197201), out pull97) && pull97 != null &&
                pull97.astEffects != null && pull97.astEffects.Length > 0 && pull97.astEffects[0] != null)
            {
                pull97.astEffects[0].iIntParam1 = 60000;
            }
            SetBuffFirstEffectFormula(buffs, 197204, "att.EN_ATTR_ATK*25/100+80");
            SetBuffFirstEffectFormula(buffs, 197205, "att.EN_ATTR_ATK*25/100+160");
            SetBuffFirstEffectFormula(buffs, 197206, "att.EN_ATTR_ATK*25/100+280");
            SetBuffFirstEffectFormula(buffs, 197207, "att.EN_ATTR_ATK*25/100+400");

            // P3 #46 牛头人: Zilean-style revive mark window (-1 permanent -> 5.0s), matched with death-slow window.
            SetBuffTime(buffs, 146040, 50000);
            SetBuffTime(buffs, 146041, 50000);
            SetBuffTime(buffs, 146042, 50000);
            SetBuffTime(buffs, 146050, 50000);
            SetBuffTime(buffs, 146051, 50000);
            SetBuffTime(buffs, 146052, 50000);

            // #85 赵云 S1 (185010..185014): align duration with #56 路西法 S1 (156010..156014): 5.0s -> 15.0s.
            SetBuffTime(buffs, 185010, 150000);
            SetBuffTime(buffs, 185011, 150000);
            SetBuffTime(buffs, 185012, 150000);
            SetBuffTime(buffs, 185013, 150000);
            SetBuffTime(buffs, 185014, 150000);
        }
    }
}
