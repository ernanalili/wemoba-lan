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
        internal const string CleanseDescription = "立即解除可驱散的控制效果，获得1.5秒强霸体与控制免疫。冷却105秒。";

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

        // Preserve the pre-decode hook. Repair only the detached, decoded
        // effect so ranked retains the verbatim native SkillDesc formula.
        public static void RepairSkillFormula(SkillDesc row)
        {
            WemobaSkillDescriptions.Capture(row);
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
            if (WemobaLanSession.IsOfficialRankedMatch() || !Moba.BattleUitls.IsUNLIMITED()) return;
            chargeBattle = battle;
            chargeLocalDriver = Moba.BattleDriver.Instance as Moba.LocalBattleDriver;
            GameDataMgr dm = MAMI.CoreEntry.dataMgr;
            GameData<DataKey1, BaseConfig> configs =
                (GameData<DataKey1, BaseConfig>)dm.gameTables[typeof(BaseConfig).GetHashCode()];
            int rate = Math.Max(0, Math.Min(10000, configs.dataTable[DataKey1.Key(182)].iValue));
            int minimum = Math.Max(0, configs.dataTable[DataKey1.Key(183)].iValue);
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
        internal static bool HasExternalTdr { get; private set; }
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
            get { return WemobaLanSession.IsOfficialRankedMatch() ? string.Empty : CompatibilityHash; }
        }

        // Joining precedes mode selection. Room creation, join and reconnect
        // must all advertise the same installed rules, including both modes.
        internal static string CompatibilityHash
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
            hashLines.Add("combat|v26.4|ranked:1|purify:15000:89:1|hook:8500|buff-formulas:2|spawn-hp:120:20|aram:2:1000|gold-per-sec:2|heroes:38:46:54:90:97|hunt:4|arm-recipes:1|fury:13490001|spear:90000|pick:1");
            hashLines.Add("combat|138025|total-move-speed:15000:522|stealth:138015-138019:138070-138074:25000:cast|ranked:original");
            hashLines.Add("combat|hunt-xp:2:4|85:100:110:120:130:1000:crit:140034:5000:circle:60000:finish-on-hit|67:120000:ground-wall|ranked:original");
            hashLines.Add("combat|hf19-life-refund-d4:38:104500:instant:decoy-locks:marks:25:450000:cdr:spin-refund|27:110000:50000:30000:180:240:1200:2400:25:2500:5000:7500:20000:80000:cdr:30000:3000:120|ranked:original");
            hashLines.Add("combat|v27-hf19:90:4:80000:magic17000:100000:120000:30000:once:7500:3000:20000:200:350:8000:150000|97:4:7500:50000:130:20000:150:250:350:450:3000:500:80000:30000:7500:100:230:4500:1000:800:10000|ranked:original");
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
            if (WemobaLanSession.IsOfficialRankedMatch() || _mapDictOverridePath.Length == 0)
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
            if (WemobaLanSession.IsOfficialRankedMatch() || _bevTreeCount == 0)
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
            if (WemobaLanSession.IsOfficialRankedMatch() || _spawnerCount == 0 || string.IsNullOrEmpty(mapName))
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
            if (WemobaLanSession.IsOfficialRankedMatch() || _tdrCount == 0 || string.IsNullOrEmpty(tableName))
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
                    // Raw files replace the source before any decoded row can be snapshotted.
                    if (origBytes == null || ComputeSha256Hex(origBytes) != ComputeSha256Hex(overridden))
                        HasExternalTdr = true;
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

        internal static void ClearSkillFlowCache()
        {
            SkillFlowCache.Clear();
        }

        public static string ResolveSkillFlowXml(string origXml, string path)
        {
            if (WemobaLanSession.IsOfficialRankedMatch()) return origXml;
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
            Dictionary<DataKey1, BuffDescCompress> buffs = ((GameData<DataKey1, BuffDescCompress>)
                dm.gameTables[typeof(BuffDescCompress).GetHashCode()]).dataTable;
            if (!WemobaBalanceTables.BeginTdr(buffs)) return;
            BuffDescCompress cleanse = (BuffDescCompress)WemobaBalanceTables.EditRow(buffs, 30000008);
            cleanse.iBuffTime = 15000;
            BuffEffectDescCompress endure = cleanse.astEffects[0];
            endure.bType = (byte)BuffEffectType.BET_ENDURE_EFFECT;
            endure.iIntParam1 = 1;
            endure.szStringParam1 = 0; // DescCompressHelper reserves index zero for "".
            SummonerSkillDesc tipRow = (SummonerSkillDesc)WemobaBalanceTables.EditRow(((GameData<DataKey1, SummonerSkillDesc>)
                dm.gameTables[typeof(SummonerSkillDesc).GetHashCode()]).dataTable, 24000005);
            tipRow.szSkillDesc = new byte[SummonerSkillDesc.LENGTH_szSkillDesc];
            GameDataMgr.StringToDBBytes(tipRow.szSkillDesc, CleanseDescription);
            ApplyBalanceBuffOverrides(buffs);
            ReapplyArmGroups(dm, buffs);
            // #90: keep the native AttackCount target and icon.
            // Unequal thresholds fire twice, so change both ends of the cycle.
            object table;
            BuffDescCompress flower;
            if (dm.gameTables.TryGetValue(typeof(BuffDescCompress).GetHashCode(), out table) &&
                ((GameData<DataKey1, BuffDescCompress>)table).dataTable.TryGetValue(DataKey1.Key(190000), out flower))
            {
                flower = (BuffDescCompress)WemobaBalanceTables.EditRow(buffs, 190000);
                BuffEffectDescCompress count = flower.astEffects[0];
                if (count.bTrigger == (byte)BuffEffectTriggerType.BETT_AttackCount && count.iIntParam1 == 190001)
                    count.iTriggerParam1 = count.iTriggerParam2 = 4;
            }
            flower = (BuffDescCompress)WemobaBalanceTables.EditRow(buffs, 190001);
            flower.iBuffTime = 80000;
            flower.astEffects[0].iIntParam3 = 4; // ModifyVarBuffEffectLocal upper bound
            SetBuffTime(buffs, 190200, 30000);
            SetBuffTime(buffs, 190201, 7500);
            // 190300 resets cap 30 first, then decrements tar.assassincoe.
            // Buff.OnExit special-cases type 67 and skips ReleaseHandler on
            // replacement. NEW runs the same trigger-7 RPN via normal OnExit.
            if (dm.gameTables.TryGetValue(typeof(BuffDescCompress).GetHashCode(), out table) &&
                ((GameData<DataKey1, BuffDescCompress>)table).dataTable.TryGetValue(DataKey1.Key(190300), out flower))
            {
                flower = (BuffDescCompress)WemobaBalanceTables.EditRow(buffs, 190300);
                BuffEffectDescCompress consume = flower.astEffects[1];
                if (consume.bType == 67 && consume.bTrigger == 7 && consume.iTriggerParam2 == 30)
                    consume.bType = (byte)BuffEffectType.BET_SET_VAR_EFFECT_NEW;
            }
            ApplyBuildingMagicResistancePlanB(dm);
            WemobaBalanceTables.FinishTdr();
            WemobaSkillDescriptions.RebuildAll(dm);
            if (_backportedTdrInjected) return;
            _backportedTdrInjected = true;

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

            // G2: 11 built-in hidden skins + 8 standalone skin voice packs + 1.19.0 uncensored texts
            WemobaHiddenSkinsAndAudio.ApplyAll(dm);
        }

        private static void PatchBuildingAttrRow(GameData<DataKey1, PvpMonsterAttrDesc> tbl, int id, int minArmor, int minMagicDef)
        {
            PvpMonsterAttrDesc row;
            if (tbl.dataTable.TryGetValue(DataKey1.Key(id), out row) && row != null)
            {
                row = (PvpMonsterAttrDesc)WemobaBalanceTables.EditRow(tbl.dataTable, id);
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
                                if (cr.iInitialBuffID == 0)
                                    ((CreatureDescCompress)WemobaBalanceTables.EditRow(crTbl.dataTable, legacyNoBuff[i])).iInitialBuffID = 20020010;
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
                            b20020010 = (BuffDescCompress)WemobaBalanceTables.EditRow(buffTbl.dataTable, 20020010);
                            b20020010.astEffects[0].iTriggerParam1 = 7;
                            Debug.Log("[WemobaDataOverlay] W6 Plan B applied: legacy building MR/Armor + Buff 20020010 anti-cheese (7)");
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaDataOverlay] ApplyBuildingMagicResistancePlanB failed: " + ex.Message);
            }
        }

        private static void ReapplyArmGroups(GameDataMgr dm, Dictionary<DataKey1, BuffDescCompress> buffs)
        {
            // Keep the four native hunt triggers (7160018/19/21/23). Only split unrelated passive groups.
            object rawArm;
            if (dm.gameTables.TryGetValue(typeof(PVPArmDesc).GetHashCode(), out rawArm))
            {
                GameData<DataKey1, PVPArmDesc> armTbl = rawArm as GameData<DataKey1, PVPArmDesc>;
                if (armTbl != null && armTbl.dataTable != null)
                {
                    Dictionary<DataKey1, PVPArmDesc> arms = armTbl.dataTable;
                    foreach (int series in new int[] { 1000, 5000, 6000 })
                    {
                        // EditRow copies the buff records, but the original recipe and text arrays
                        // still belong to the ranked snapshot. Replace them, once per arm.
                        PVPArmDesc knife = (PVPArmDesc)WemobaBalanceTables.EditRow(arms, series + 501);
                        PVPArmDesc blade = (PVPArmDesc)WemobaBalanceTables.EditRow(arms, series + 521);
                        PVPArmDesc giant = (PVPArmDesc)WemobaBalanceTables.EditRow(arms, series + 522);
                        giant.ComposePartList = new ushort[] { (ushort)(series + 501), (ushort)(series + 305), 0 };
                        PVPArmDesc magic = (PVPArmDesc)WemobaBalanceTables.EditRow(arms, series + 523);
                        magic.ComposePartList = new ushort[] { (ushort)(series + 501), (ushort)(series + 103), 0 };
                        DescribeHunting(knife, buffs);
                        DescribeHunting(blade, buffs);
                        DescribeHunting(giant, buffs);
                        DescribeHunting(magic, buffs);
                        DescribeTotalAttack(magic.astBuffList[1]);
                        PVPArmDesc trinity = (PVPArmDesc)WemobaBalanceTables.EditRow(arms, series + 245);
                        DescribeTotalAttack(trinity.astBuffList[2]);

                        if (series == 1000) continue;
                        PVPArmDesc fury = (PVPArmDesc)WemobaBalanceTables.EditRow(arms, series + 349);
                        fury.astBuffList[0].iBuffID = 13490001;
                        if (series == 6000) fury.ComposePartList = new ushort[] { 6325, 6324, 0 };
                        foreach (int id in new int[] { 122, 321 })
                        {
                            PVPArmDesc arm = (PVPArmDesc)WemobaBalanceTables.EditRow(arms, series + id);
                            arm.astBuffList[0].szDesc = (byte[])arms[DataKey1.Key(1000 + id)].astBuffList[0].szDesc.Clone();
                        }
                    }
                    foreach (int series in new int[] { 1300, 5300, 6300 })
                    {
                        ReassignArmPassiveGroup(armTbl.dataTable, series + 27, 13270003, 25, 125);
                        ReassignArmPassiveGroup(armTbl.dataTable, series + 47, 13470003, 25, 125);
                    }
                    foreach (int series in new int[] { 1400, 5400, 6400 })
                    {
                        ReassignArmPassiveGroup(armTbl.dataTable, series + 8, 14080002, 32, 132);
                        ReassignArmPassiveGroup(armTbl.dataTable, series + 9, 14090002, 33, 133);
                        ReassignArmPassiveGroup(armTbl.dataTable, series + 11, 14090002, 33, 133);
                    }
                }
            }
        }

        internal static void DescribeHunting(PVPArmDesc arm, System.Collections.IDictionary buffs)
        {
            for (int i = 0; i < arm.bBuffNum; ++i)
            {
                PVPArmBuff passive = arm.astBuffList[i];
                if (passive.iID != 32 || passive.iBuffID == 0) continue;
                BuffDescCompress buff = (BuffDescCompress)buffs[DataKey1.Key(passive.iBuffID)];
                for (int j = 0; j < buff.astEffects.Length; ++j)
                {
                    BuffEffectDescCompress e = buff.astEffects[j];
                    if (e.bType != (byte)BuffEffectType.BET_PVP_ADD_HERO_EXP || e.bTrigger != 22 || e.iTriggerParam1 != 2) continue;
                    string text = GameDataMgr.GetDBString(passive.szDesc);
                    string bonus = e.iIntParam1 + "额外经验";
                    text = text.Replace("15额外经验", bonus).Replace("25额外经验", bonus);
                    passive.szDesc = new byte[PVPArmBuff.LENGTH_szDesc];
                    GameDataMgr.StringToDBBytes(passive.szDesc, text);
                    break;
                }
            }
        }

        private static void DescribeTotalAttack(PVPArmBuff buff)
        {
            string text = GameDataMgr.GetDBString(buff.szDesc).Replace("基础攻击力", "攻击力");
            buff.szDesc = new byte[PVPArmBuff.LENGTH_szDesc];
            GameDataMgr.StringToDBBytes(buff.szDesc, text);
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
                    arm = (PVPArmDesc)WemobaBalanceTables.EditRow(table, armId);
                    arm.astBuffList[i].iID = newGroupId;
                    return;
                }
            }
        }

        private static readonly Dictionary<string, int> BuffFormulaIds = new Dictionary<string, int>();

        private static int GetCompressedStringId(string value)
        {
            System.Reflection.FieldInfo fi = typeof(BuffDescCompress).GetField(
                "helper", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
            if (fi == null) throw new InvalidOperationException("Missing BuffDescCompress.helper");
            DescCompressHelper helper = (DescCompressHelper)fi.GetValue(null);
            int id;
            // LoadFinished drops the reverse lookup, while Reset can reuse an ID for another string.
            if (BuffFormulaIds.TryGetValue(value, out id) && helper.GetStringRef(id) == value) return id;
            id = helper.GetStringId(value);
            BuffFormulaIds[value] = id;
            return id;
        }

        private static void SetBuffTime(Dictionary<DataKey1, BuffDescCompress> buffs, int id, int timeD4)
        {
            BuffDescCompress b;
            if (buffs.TryGetValue(DataKey1.Key(id), out b) && b != null)
            {
                ((BuffDescCompress)WemobaBalanceTables.EditRow(buffs, id)).iBuffTime = timeD4;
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
            // LoadFinished clears the reverse index. Compare against this load's pool before interning.
            b = (BuffDescCompress)WemobaBalanceTables.EditRow(buffs, id);
            BuffEffectDescCompress effect = b.astEffects[0];
            if (effect.GetStringRef(effect.szStringParam1) != formula)
                effect.szStringParam1 = GetCompressedStringId(formula);
        }

        internal const string SprintFlow = "skillflow/summonerskill/summonerskill_jipao_buff";
        private const string SpinFlow = "skillflow/hero/douzhanshen/h_douzhanshen_skilla03_fire1";

        private static string ReplaceFlowValue(string xml, string name, string value)
        {
            int field = xml.IndexOf("<var name=\"" + name + "\"", StringComparison.Ordinal);
            int start = xml.IndexOf("val=\"", field, StringComparison.Ordinal) + 5;
            int end = xml.IndexOf('"', start);
            return xml.Substring(0, start) + value + xml.Substring(end);
        }

        private static string SpinRange(string xml, string id, string copy)
        {
            int pos = xml.IndexOf(" ID=\"" + id + "\"", StringComparison.Ordinal);
            int start = xml.LastIndexOf("<RangeHit ", pos, StringComparison.Ordinal);
            int end = xml.IndexOf("</RangeHit>", start, StringComparison.Ordinal) + "</RangeHit>".Length;
            string node = xml.Substring(start, end - start);
            if (node.IndexOf(" ID=\"" + id + "\"", StringComparison.Ordinal) < 0)
                throw new InvalidOperationException("Unexpected spin search node " + id);
            node = node.Replace(" ID=\"" + id + "\"", " ID=\"" + copy + "\"");
            node = ReplaceFlowValue(node, "bSearchPercent", "True");
            return ReplaceFlowValue(node, "mSearchPercentValue", "11500");
        }

        private static string SpinLink(string src, string output, string dst, string input)
        {
            return "<conn><src node_id=\"" + src + "\" name=\"" + output +
                "\" /><dst node_id=\"" + dst + "\" name=\"" + input + "\" /></conn>";
        }

        internal static string MonkeySpinXml(string xml, string path)
        {
            if (WemobaLanSession.IsOfficialRankedMatch()) return xml;
            string key = path.ToLowerInvariant().Replace('\\', '/');
            if (key.EndsWith(".xml", StringComparison.Ordinal)) key = key.Substring(0, key.Length - 4);
            if (key == SpinFlow + "_pifu01" || key == SpinFlow + "_pifu02")
            {
                // ParseTemplatePath first collects RefPath dependencies. ParseTemplate then reads the
                // parent directly without the XML hook, so expand the skin after that dependency loads.
                TextAsset parent = MAMI.CoreEntry.resourceMgr.GetResPrefabByLowerName(SpinFlow) as TextAsset;
                if (parent == null) return xml;
                return BuildSpinXml(ResolveSkillFlowXml(parent.text, SpinFlow), xml);
            }
            return key == SpinFlow || key == "h_douzhanshen_skilla03_fire1" ? BuildSpinXml(xml, null) : xml;
        }

        private static string SpinExport(string skin, string export)
        {
            int field = skin.IndexOf("export_name=\"" + export + "\"", StringComparison.Ordinal);
            int start = skin.IndexOf("val=\"", field, StringComparison.Ordinal) + 5;
            return skin.Substring(start, skin.IndexOf('"', start) - start);
        }

        private static string BuildSpinXml(string xml, string skin)
        {
            if (skin != null)
            {
                // The two skins override the cast and hit effects. Only pifu02 also changes Sound3.
                const string prefix = "Prefab/DLDEffect/H_douzhanshen_skilla03_";
                xml = xml.Replace(prefix + "fire\"", SpinExport(skin, "effect02") + "\"")
                         .Replace(prefix + "hit\"", SpinExport(skin, "effect03") + "\"");
                if (skin.IndexOf("export_name=\"Sound3\"", StringComparison.Ordinal) >= 0)
                    xml = ReplaceFlowValue(xml, "AudioPath", SpinExport(skin, "Sound3"));
            }

            const string check = "<IsHaveBuff ID=\"27\"><var name=\"mActorName\" val=\"Attacker\" />" +
                "<var name=\"mBuffId\" val=\"138050\" /><var name=\"mBuffId2\" val=\"138051\" />" +
                "<var name=\"mBuffId3\" val=\"138052\" /><var name=\"mBuffId4\" val=\"138053\" />" +
                "<var name=\"mBuffId5\" val=\"138054\" /></IsHaveBuff>";
            string nodes = check + SpinRange(xml, "6", "28") + SpinRange(xml, "16", "29");
            // Replace only the two Repeat outputs. The two search paths share BatchHurt and ActorUnique.
            int startLink = xml.IndexOf("<src node_id=\"13\" name=\"output\"", StringComparison.Ordinal);
            int endLink = xml.IndexOf("<dst node_id=\"16\" name=\"input\"", startLink, StringComparison.Ordinal);
            int from = xml.LastIndexOf("<conn>", startLink, StringComparison.Ordinal);
            int to = xml.IndexOf("</conn>", endLink, StringComparison.Ordinal) + "</conn>".Length;
            string outputs = xml.Substring(from, to - from).Replace("\r", "").Replace("\n", "").Replace(" ", "").Replace("\t", "");
            if (outputs != (SpinLink("13", "output", "6", "input") + SpinLink("13", "output", "16", "input")).Replace(" ", ""))
                throw new InvalidOperationException("Unexpected spin Repeat connections");
            string links = SpinLink("13", "output", "27", "mInput") +
                SpinLink("27", "mOnOutNo", "6", "input") + SpinLink("27", "mOnOutNo", "16", "input") +
                SpinLink("27", "mOnOutYes", "28", "input") + SpinLink("27", "mOnOutYes", "29", "input") +
                SpinLink("28", "mAllOutput", "12", "mInput") + SpinLink("29", "output", "14", "mInput");
            xml = xml.Substring(0, from) + links + xml.Substring(to);
            return xml.Replace("<CurrentFreeID val=\"27\"", "<CurrentFreeID val=\"30\"")
                      .Replace("</Nodes>", nodes + "</Nodes>");
        }

        internal const int MonkeySpeedBuff = 138025;
        internal const int DecoyIcon = 138026;
        internal const int GoblinIcon = 127204;

        // PVPBuff reads icon and tooltip from BuffDesc. Zero table duration
        // disables the stock wall-clock mask, which cannot account for CDR.
        private static void AddPassiveIcon(Dictionary<DataKey1, BuffDescCompress> buffs, int id, string icon, string tip)
        {
            if (WemobaBalanceTables.EditRow(buffs, id) != null)
                throw new InvalidOperationException("Passive icon ID already in use: " + id);
            buffs[DataKey1.Key(id)] = new BuffDescCompress {
                iId = id, szIcon = GetCompressedStringId(icon), szDesc = GetCompressedStringId(tip),
                astEffects = new BuffEffectDescCompress[0], astRemove = new BuffRemoveInfoCompress[0]
            };
        }

        private static void ApplyMonkeyBuffs(Dictionary<DataKey1, BuffDescCompress> buffs, BuffDescCompress speed)
        {
            if (WemobaBalanceTables.EditRow(buffs, MonkeySpeedBuff) != null)
                throw new InvalidOperationException("Monkey speed buff ID already in use");
            // Clone the effect record with its native string pool, leaving the item proc untouched.
            BuffEffectDescCompress move = (BuffEffectDescCompress)typeof(object).GetMethod("MemberwiseClone",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic).Invoke(speed.astEffects[0], null);
            move.bType = 6;
            move.iIntParam1 = 34;
            move.szStringParam1 = 0;
            // 138025 supplies duration and VFX. MonkeySpeedHook multiplies the resolved speed once.
            move.szStringParam2 = GetCompressedStringId("0");
            BuffDescCompress monkey = new BuffDescCompress();
            monkey.iId = MonkeySpeedBuff;
            monkey.bCategory = 0;
            monkey.iBuffTime = 15000;
            monkey.iTargetType = speed.iTargetType;
            // Buff.PlayBuffFlow uses ParseAndPlaySkillFlowByLowerName, like the original TDR loader.
            monkey.szAction = GetCompressedStringId(SprintFlow);
            monkey.astEffects = new BuffEffectDescCompress[] { move };
            monkey.astRemove = new BuffRemoveInfoCompress[0];
            buffs[DataKey1.Key(MonkeySpeedBuff)] = monkey;

            for (int level = 0; level <= 4; ++level)
            {
                for (int row = 0; row < 2; ++row)
                {
                    int id = (row == 0 ? 138015 : 138070) + level;
                    BuffDescCompress hide = (BuffDescCompress)WemobaBalanceTables.EditRow(buffs, id);
                    hide.iBuffTime = 25000;
                    BuffEffectDescCompress remove = hide.astEffects[1];
                    if (remove.bType != 13 || remove.bTrigger != 6 || remove.iIntParam1 != id)
                        throw new InvalidOperationException("Unexpected stealth trigger " + id);
                    remove.bTrigger = (byte)BuffEffectTriggerType.BETT_OnlySkillCasting;
                    if (row == 1) hide.astEffects[0].szStringParam2 = GetCompressedStringId("0");
                }
            }
        }

        private static void ApplyBalanceBuffOverrides(Dictionary<DataKey1, BuffDescCompress> buffs)
        {
            // AddExpBuff pays once per monster including small camp members.
            // All map variants and server-side clones share these four source rows.
            foreach (int id in new int[] { 15010003, 15210003, 15220003, 15230003 })
            {
                BuffDescCompress hunt = (BuffDescCompress)WemobaBalanceTables.EditRow(buffs, id);
                BuffEffectDescCompress effect = hunt.astEffects[0];
                if (effect.bType != (byte)BuffEffectType.BET_PVP_ADD_HERO_EXP || effect.bTrigger != 22 || effect.iTriggerParam1 != 2)
                    throw new InvalidOperationException("Unexpected hunting effect " + id);
                effect.iIntParam1 = id == 15010003 ? 2 : 4;
            }

            // Both item procs are self buffs. Keep them out of the debuff category after reload too.
            BuffDescCompress speed = (BuffDescCompress)WemobaBalanceTables.EditRow(buffs, 12450002);
            speed.bCategory = 0;
            ((BuffDescCompress)WemobaBalanceTables.EditRow(buffs, 12450004)).bCategory = 0;
            // Always stage the custom rows. FinishTdr detaches them during ranked reloads.
            ApplyMonkeyBuffs(buffs, speed);
            // Separate IDs let the return remove only the dash immunity, leaving the ult intact.
            WemobaBalanceTables.AddBuffCopy(buffs, 123031, 197211, 7500);
            WemobaBalanceTables.AddBuffCopy(buffs, MonkeySpeedBuff, 197210, 20000).szAction = 0;

            // Use the two native additive ChangeAttrEffect records, without slow, control or child buff.
            BuffDescCompress exposed = WemobaBalanceTables.AddBuffCopy(buffs, 127021, 190202, 20000);
            exposed.szAction = 0;
            exposed.iIsControl = exposed.iContrlType = 0;
            exposed.astEffects = new BuffEffectDescCompress[] { exposed.astEffects[0], exposed.astEffects[1] };
            for (int i = 0; i < 2; ++i)
            {
                BuffEffectDescCompress rate = exposed.astEffects[i];
                rate.iIntParam1 = (int)(i == 0 ? AttrType.EN_ATTR_ATK_GET_DMG_RATE : AttrType.EN_ATTR_AP_GET_DMG_RATE);
                rate.szStringParam1 = GetCompressedStringId("3000");
                rate.szStringParam2 = 0;
            }
            AddPassiveIcon(buffs, DecoyIcon, "h_douzhanshen_skill02", "救命毫毛：生命低于25%时自动施放悟空分身。");
            AddPassiveIcon(buffs, GoblinIcon, "h_dijingzhishen_p01", "皮奇的玩笑：礼物或奇迹命中时追加真实伤害、眩晕和击退。");
            for (int id = 127020; id <= 127029; ++id)
                ((BuffDescCompress)WemobaBalanceTables.EditRow(buffs, id)).iBuffTime = 30000;
            // Remove both periodic grants and the variant-attack trigger. The
            // passive skills can still install their native, now inert, controllers.
            for (int id = 127200; id <= 127203; ++id)
            {
                BuffDescCompress bomb = (BuffDescCompress)WemobaBalanceTables.EditRow(buffs, id);
                bomb.astEffects = new BuffEffectDescCompress[0];
                bomb.szAction = 0;
            }

            // P2 #72 雷神之锤 R: 10s total heal 30%/50% -> 55%/65% max HP.
            SetBuffFirstEffectFormula(buffs, 172031, "tar.EN_ATTR_MAX_HP*55/1000");
            SetBuffFirstEffectFormula(buffs, 172032, "tar.EN_ATTR_MAX_HP*65/1000");

            // BuffEffectOneShot preloads the counter and tests strict >. 9999 D4 gives 15 frames
            // between heals (frames 1,16,...,136) instead of 16 at a literal 10000.
            buffs[DataKey1.Key(172031)].astEffects[0].iTriggerParam1 = 9999;
            buffs[DataKey1.Key(172032)].astEffects[0].iTriggerParam1 = 9999;

            // P2 #67 吕布 S2: boost shield base values (120/180/240/300 -> 240/320/410/500).
            SetBuffFirstEffectFormula(buffs, 167021, "240+att.EN_ATTR_MAX_HP/20+att.EN_ATTR_ATK/4");
            SetBuffFirstEffectFormula(buffs, 167022, "320+att.EN_ATTR_MAX_HP/20+att.EN_ATTR_ATK/4");
            SetBuffFirstEffectFormula(buffs, 167023, "410+att.EN_ATTR_MAX_HP/20+att.EN_ATTR_ATK/4");
            SetBuffFirstEffectFormula(buffs, 167024, "500+att.EN_ATTR_MAX_HP/20+att.EN_ATTR_ATK/4");

            // #97 S2 pulls toward the center. S2 and the final slash each grant an 8s shield.
            BuffDescCompress pull97;
            if (buffs.TryGetValue(DataKey1.Key(197201), out pull97) && pull97 != null &&
                pull97.astEffects != null && pull97.astEffects.Length > 0 && pull97.astEffects[0] != null)
            {
                pull97 = (BuffDescCompress)WemobaBalanceTables.EditRow(buffs, 197201);
                pull97.astEffects[0].iIntParam1 = 60000;
            }
            for (int id = 197203; id <= 197209; ++id)
            {
                bool ult = id >= 197208;
                BuffDescCompress shield = ult ? WemobaBalanceTables.AddBuffCopy(buffs, 197203, id, 80000)
                    : (BuffDescCompress)WemobaBalanceTables.EditRow(buffs, id);
                shield.iBuffTime = 80000;
                int basis = ult ? (id == 197209 ? 230 : 100) : 150 + 100 * Math.Max(0, id - 197204);
                shield.astEffects[0].szStringParam1 = GetCompressedStringId(basis + (ult
                    ? "+att.EN_ATTR_ATK*45/100+att.EN_ATTR_MAX_HP/10"
                    : "+att.EN_ATTR_ATK*30/100+att.EN_ATTR_MAX_HP/20"));
            }

            // #46: the active cast already pays mana and starts cooldown. RebornEffect must
            // never look up, charge or reset a second R on the recipient at death.
            for (int id = 146040; id <= 146042; ++id)
            {
                BuffDescCompress mark = (BuffDescCompress)WemobaBalanceTables.EditRow(buffs, id);
                mark.iBuffTime = 50000;
                mark.astEffects[0].iIntParam3 = 0;
            }

            // #85 赵云 S1 (185010..185014): align duration with #56 路西法 S1 (156010..156014): 5.0s -> 15.0s.
            SetBuffTime(buffs, 185010, 150000);
            SetBuffTime(buffs, 185011, 150000);
            SetBuffTime(buffs, 185012, 150000);
            SetBuffTime(buffs, 185013, 150000);
            SetBuffTime(buffs, 185014, 150000);
        }
    }
}
