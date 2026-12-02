using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEngine;

namespace AgaViewer.Core
{
    public enum PartCategory
    {
        Body,       // chr1_*
        Face,       // fce1_*
        Hair,       // hir1_*
        TopGear,    // arm1_* / arm0_*
        BottomGear, // leg1_* / leg0_*
        ShotWeapon, // shw1_*
        MeleeWeapon,// fiw1_*
        Accessory,  // acs1_*
        SpGear,     // spa1_*
        Vernier,    // ver1_*
        Other
    }

    [Serializable]
    public sealed class IndexedPart
    {
        public string partId;       // e.g. chr1_052_18_001
        public string displayName;  // localized Japanese name (if available) + partId
        public string actressId;    // e.g. 052 (middle 3 digits when applicable)
        public string actressName;  // e.g. 吾妻 楓
        public string defaultFaceId;
        public string defaultHairId;
        public string bundleFile;   // <md5>.unity3d
        public string assetPath;    // assets/assetbundle/hd/avatar/parts/...prefab
        public PartCategory category;
        public bool isOptionalPart; // *_opt.prefab
    }

    [Serializable]
    public sealed class IndexedClipBundle
    {
        public string bundleFile;
        public string groupName;    // e.g. anim_002 or anim_n14_001_hom_001
        public string[] clipPaths;
        public bool isHomeClip;
    }

    public enum StageCategory
    {
        HomeRoom,    // hd/home/stage (hstg1_*)
        HangarOrUi,  // Hangar 3D stage, Party BG, Test stages from pageassets/globalassets
        HomeBg,      // hd/home/bg (bg1_*) - sky/backdrop domes (can also layer behind Home Room!)
        BattleStage, // hd/stage (stg1_*)
        GachaStage   // hd/gacha (cut_gacha_chr_*) & hd/quest/qmap
    }

    [Serializable]
    public sealed class IndexedStage
    {
        public string stageId;
        public string displayName;
        public string bundleFile;
        public string assetPath;
        public StageCategory category;
    }

    [Serializable]
    internal sealed class CatalogCacheFile
    {
        public string manifestFileName;
        public int cachedBundleCount;
        public List<IndexedPart> parts = new List<IndexedPart>();
        public List<IndexedClipBundle> clipBundles = new List<IndexedClipBundle>();
        public List<IndexedStage> stages = new List<IndexedStage>();
    }

    /// <summary>
    /// Indexes all locally cached hd/avatar/parts, hd/avatar/clips, and 3D stage bundles from common.<rev>,
    /// enriches entries with Japanese names & default hair/face pairings from the MsgPack master tables,
    /// and caches the index to disk for instant subsequent launches.
    /// </summary>
    public sealed class AgaCatalog
    {
        public List<IndexedPart> AllParts { get; private set; } = new List<IndexedPart>();
        public Dictionary<PartCategory, List<IndexedPart>> PartsByCategory { get; } = new Dictionary<PartCategory, List<IndexedPart>>();
        public Dictionary<string, IndexedPart> PartById { get; } = new Dictionary<string, IndexedPart>(StringComparer.OrdinalIgnoreCase);
        public List<IndexedClipBundle> ClipBundles { get; private set; } = new List<IndexedClipBundle>();
        public List<IndexedStage> Stages { get; private set; } = new List<IndexedStage>();
        private readonly Dictionary<string, (string bundleFile, string clipPath)> _clipLookup = new Dictionary<string, (string, string)>(StringComparer.OrdinalIgnoreCase);

        private static string IndexCachePath => Path.Combine(Application.persistentDataPath, "aga_catalog_index_v3.json");

        public IEnumerator BuildAsync(AssetBundleManager bundles, Action<string, float> onProgress = null)
        {
            string assetDir = bundles.AssetDir;
            string commonManifest = ManifestReader.FindLatestManifestFile(assetDir, "common");
            if (string.IsNullOrEmpty(commonManifest))
            {
                onProgress?.Invoke("No common.<rev> manifest found in game asset folder.", 1f);
                yield break;
            }

            onProgress?.Invoke($"Reading {Path.GetFileName(commonManifest)}...", 0.02f);
            yield return null;

            List<ManifestReader.ManifestEntry> cached = ManifestReader.ParseCachedEntries(commonManifest, assetDir);
            string manifestName = Path.GetFileName(commonManifest);

            // Try fast disk cache first
            if (TryLoadDiskCache(manifestName, cached.Count))
            {
                RebuildLookups();
                onProgress?.Invoke($"Loaded cached catalog ({AllParts.Count} parts, {ClipBundles.Count} clip packs).", 1f);
                yield break;
            }

            // Load MsgPack master tables (optional enrichment — viewer still works without them)
            var actressNamesByNum = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var costumeMeta = new Dictionary<string, (string name, string faceId, string hairId, string actressNum)>(StringComparer.OrdinalIgnoreCase);
            var partsMsg = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var weaponMsg = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            yield return LoadMasterNamesAsync(bundles, actressNamesByNum, costumeMeta, partsMsg, weaponMsg, onProgress);

            var partEntries = cached.Where(e => e.Directory == "hd/avatar/parts").ToList();
            var clipEntries = cached.Where(e => e.Directory == "hd/avatar/clips").ToList();
            var stageEntries = cached.Where(e =>
                e.Directory == "hd/home/stage" ||
                e.Directory == "hd/home/bg" ||
                e.Directory == "hd/stage" ||
                e.Directory == "hd/gacha" ||
                e.Directory == "hd/quest/qmap").ToList();
            int totalWork = Math.Max(1, partEntries.Count + clipEntries.Count + stageEntries.Count);
            int done = 0;

            AllParts.Clear();
            ClipBundles.Clear();
            Stages.Clear();

            // Index parts (batch ~20 per frame so UI stays responsive)
            for (int i = 0; i < partEntries.Count; i++)
            {
                var entry = partEntries[i];
                string[] assetNames = bundles.PeekAssetNames(entry.FileName);
                foreach (string ap in assetNames)
                {
                    if (!ap.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase))
                        continue;

                    string fileStem = Path.GetFileNameWithoutExtension(ap);
                    PartCategory cat = ClassifyPrefix(fileStem);
                    bool isOpt = fileStem.EndsWith("_opt", StringComparison.OrdinalIgnoreCase);
                    string actressNum = ExtractActressNumber(fileStem);

                    string actressName = string.Empty;
                    string itemName = string.Empty;
                    string defFace = string.Empty;
                    string defHair = string.Empty;

                    if (costumeMeta.TryGetValue(fileStem, out var cm))
                    {
                        itemName = cm.name;
                        defFace = cm.faceId;
                        defHair = cm.hairId;
                        if (!string.IsNullOrEmpty(cm.actressNum))
                            actressNum = cm.actressNum;
                    }

                    if (!string.IsNullOrEmpty(actressNum) && actressNamesByNum.TryGetValue(actressNum, out string an))
                        actressName = an;

                    string display;
                    if (!string.IsNullOrEmpty(actressName) && !string.IsNullOrEmpty(itemName))
                        display = $"{actressName} — {itemName} ({fileStem})";
                    else if (!string.IsNullOrEmpty(actressName))
                        display = $"{actressName} ({fileStem})";
                    else if (!string.IsNullOrEmpty(itemName))
                        display = $"{itemName} ({fileStem})";
                    else
                        display = fileStem;

                    AllParts.Add(new IndexedPart
                    {
                        partId = fileStem,
                        displayName = display,
                        actressId = actressNum,
                        actressName = actressName,
                        defaultFaceId = defFace,
                        defaultHairId = defHair,
                        bundleFile = entry.FileName,
                        assetPath = ap,
                        category = cat,
                        isOptionalPart = isOpt
                    });
                }

                done++;
                if ((i & 15) == 0)
                {
                    onProgress?.Invoke($"Indexing avatar parts ({i + 1}/{partEntries.Count})...", 0.15f + 0.55f * ((float)done / totalWork));
                    yield return null;
                }
            }

            // Index clip bundles
            for (int i = 0; i < clipEntries.Count; i++)
            {
                var entry = clipEntries[i];
                string[] assetNames = bundles.PeekAssetNames(entry.FileName);
                var anims = assetNames.Where(a => a.EndsWith(".anim", StringComparison.OrdinalIgnoreCase)).OrderBy(a => a).ToArray();
                if (anims.Length > 0)
                {
                    string firstName = Path.GetFileNameWithoutExtension(anims[0]);
                    string parentDir = Path.GetFileName(Path.GetDirectoryName(anims[0]));
                    string group = anims.Length > 1 && !string.Equals(parentDir, "clips", StringComparison.OrdinalIgnoreCase)
                        ? $"{parentDir} ({anims.Length} clips)"
                        : firstName;
                    bool isHome = anims.Any(a => a.IndexOf("_hom", StringComparison.OrdinalIgnoreCase) >= 0);

                    ClipBundles.Add(new IndexedClipBundle
                    {
                        bundleFile = entry.FileName,
                        groupName = group,
                        clipPaths = anims,
                        isHomeClip = isHome
                    });
                }

                done++;
                if ((i & 15) == 0)
                {
                    onProgress?.Invoke($"Indexing animation clips ({i + 1}/{clipEntries.Count})...", 0.15f + 0.80f * ((float)done / totalWork));
                    yield return null;
                }
            }

            // Index 3D stage & home background bundles
            for (int i = 0; i < stageEntries.Count; i++)
            {
                var entry = stageEntries[i];
                string[] assetNames = bundles.PeekAssetNames(entry.FileName);
                string prefabPath = assetNames.FirstOrDefault(a => a.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase));
                if (!string.IsNullOrEmpty(prefabPath))
                {
                    string stem = Path.GetFileNameWithoutExtension(prefabPath);
                    StageCategory scat;
                    string tag;
                    if (entry.Directory == "hd/home/stage") { scat = StageCategory.HomeRoom; tag = "[Home Room]"; }
                    else if (entry.Directory == "hd/home/bg") { scat = StageCategory.HomeBg; tag = "[Home Sky/BG]"; }
                    else if (entry.Directory == "hd/stage") { scat = StageCategory.BattleStage; tag = "[Battle Stage]"; }
                    else { scat = StageCategory.GachaStage; tag = entry.Directory == "hd/gacha" ? "[Gacha Stage]" : "[Quest Map]"; }

                    Stages.Add(new IndexedStage
                    {
                        stageId = stem,
                        displayName = $"{tag} {stem}",
                        bundleFile = entry.FileName,
                        assetPath = prefabPath,
                        category = scat
                    });
                }

                done++;
                if ((i & 15) == 0)
                {
                    onProgress?.Invoke($"Indexing 3D stages ({i + 1}/{stageEntries.Count})...", 0.15f + 0.82f * ((float)done / totalWork));
                    yield return null;
                }
            }

            // Add built-in 3D stages located inside rev.<rev>'s pageassets & globalassets bundles (Hangar, Party, Test Stages)
            const string pageAssetsBundle = "c0f6272042ab73fb18c7c00385a91065.unity3d";
            if (bundles.Exists(pageAssetsBundle))
            {
                Stages.Add(new IndexedStage
                {
                    stageId = "hanger_stage",
                    displayName = "[Hangar] 3D Hangar / Dressing Room",
                    bundleFile = pageAssetsBundle,
                    assetPath = "assets/assetbundle/jp/pageassets/frame/hanger/stagemodel/stage.prefab",
                    category = StageCategory.HangarOrUi
                });
                Stages.Add(new IndexedStage
                {
                    stageId = "partytop_bg",
                    displayName = "[Hangar] Party Formation Stage",
                    bundleFile = pageAssetsBundle,
                    assetPath = "assets/assetbundle/jp/pageassets/frame/partytop/prefab/partytopbg.prefab",
                    category = StageCategory.HangarOrUi
                });
            }

            const string globalAssetsBundle = "7536912f38fca927a22a16bdbefcdc07.unity3d";
            if (bundles.Exists(globalAssetsBundle))
            {
                Stages.Add(new IndexedStage
                {
                    stageId = "benchmark_stage1",
                    displayName = "[Hangar] Benchmark 3D Stage 1",
                    bundleFile = globalAssetsBundle,
                    assetPath = "assets/assetbundle/jp/globalassets/benchmarktester/teststage1/bechmarktester_teststage1.prefab",
                    category = StageCategory.HangarOrUi
                });
                Stages.Add(new IndexedStage
                {
                    stageId = "benchmark_stage2",
                    displayName = "[Hangar] Benchmark 3D Stage 2",
                    bundleFile = globalAssetsBundle,
                    assetPath = "assets/assetbundle/jp/globalassets/benchmarktester/teststage2/bechmarktester_teststage2.prefab",
                    category = StageCategory.HangarOrUi
                });
            }

            AllParts.Sort((a, b) => string.Compare(a.partId, b.partId, StringComparison.OrdinalIgnoreCase));
            ClipBundles.Sort((a, b) => string.Compare(a.groupName, b.groupName, StringComparison.OrdinalIgnoreCase));
            Stages.Sort((a, b) =>
            {
                int c = a.category.CompareTo(b.category);
                return c != 0 ? c : string.Compare(a.stageId, b.stageId, StringComparison.OrdinalIgnoreCase);
            });

            RebuildLookups();
            SaveDiskCache(manifestName, cached.Count);
            onProgress?.Invoke($"Indexed {AllParts.Count} parts, {ClipBundles.Count} clip packs, {Stages.Count} 3D stages.", 1f);
        }

        private IEnumerator LoadMasterNamesAsync(
            AssetBundleManager bundles,
            Dictionary<string, string> actressNamesByNum,
            Dictionary<string, (string name, string faceId, string hairId, string actressNum)> costumeMeta,
            Dictionary<string, string> partsMsg,
            Dictionary<string, string> weaponMsg,
            Action<string, float> onProgress)
        {
            if (!bundles.Exists(AssetBundleManager.MasterTableBundleFileName))
                yield break;

            onProgress?.Invoke("Loading master data tables (Japanese names & default pairings)...", 0.06f);
            AssetBundle tableBundle = null;
            yield return bundles.LoadBundleAsync(AssetBundleManager.MasterTableBundleFileName, persistent: false, b => tableBundle = b);
            if (tableBundle == null)
                yield break;

            try
            {
                var actressMsg = LoadTable(tableBundle, "assets/actress_message.json.bytes");
                var actressTbl = LoadTable(tableBundle, "assets/actress.json.bytes");
                var partsMsgTbl = LoadTable(tableBundle, "assets/parts_message.json.bytes");
                var costumeTbl = LoadTable(tableBundle, "assets/costume_base.json.bytes");

                // Map actress number ("001", "052", ...) -> Japanese actress name
                if (actressTbl != null && actressMsg != null)
                {
                    foreach (string key in actressTbl.RowKeys)
                    {
                        // key looks like actress_001_001 or actress_052_001
                        string num = ExtractActressNumber(key);
                        if (string.IsNullOrEmpty(num) || actressNamesByNum.ContainsKey(num))
                            continue;

                        string msgKey = actressTbl.GetString(key, "name");
                        string jp = !string.IsNullOrEmpty(msgKey) ? actressMsg.GetString(msgKey, "jp") : string.Empty;
                        if (!string.IsNullOrEmpty(jp))
                            actressNamesByNum[num] = jp;
                    }
                }

                // Map costume partId (e.g. chr1_052_18_001) -> (costumeName, defaultFaceId, defaultHairId, actressNum)
                if (costumeTbl != null)
                {
                    foreach (string key in costumeTbl.RowKeys)
                    {
                        string nameKey = costumeTbl.GetString(key, "name");
                        string jpName = (partsMsgTbl != null && !string.IsNullOrEmpty(nameKey))
                            ? partsMsgTbl.GetString(nameKey, "jp")
                            : string.Empty;
                        string hairId = costumeTbl.GetString(key, "hairId");
                        string faceId = costumeTbl.GetString(key, "faceId");
                        string actressId = costumeTbl.GetString(key, "actressId");
                        string actressNum = ExtractActressNumber(actressId);
                        costumeMeta[key] = (jpName, faceId, hairId, actressNum);
                    }
                }

                Debug.Log($"[AgaViewer] Master tables loaded: {actressNamesByNum.Count} actresses, {costumeMeta.Count} costumes.");
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[AgaViewer] Master table parsing partially skipped: {ex.Message}");
            }
            finally
            {
                // Unload 50 MB master table bundle immediately after extracting lightweight dictionaries
                bundles.UnloadBundle(AssetBundleManager.MasterTableBundleFileName, true);
            }
        }

        private static MsgPackTableReader LoadTable(AssetBundle bundle, string assetPath)
        {
            TextAsset ta = bundle.LoadAsset<TextAsset>(assetPath);
            if (ta == null || ta.bytes == null || ta.bytes.Length == 0)
                return null;
            return MsgPackTableReader.Parse(ta.bytes);
        }

        private void RebuildLookups()
        {
            PartsByCategory.Clear();
            PartById.Clear();
            foreach (PartCategory cat in Enum.GetValues(typeof(PartCategory)))
                PartsByCategory[cat] = new List<IndexedPart>();

            foreach (var p in AllParts)
            {
                if (!PartsByCategory.TryGetValue(p.category, out var list))
                {
                    list = new List<IndexedPart>();
                    PartsByCategory[p.category] = list;
                }
                list.Add(p);
                if (!PartById.ContainsKey(p.partId))
                    PartById[p.partId] = p;
            }

            _clipLookup.Clear();
            foreach (var cb in ClipBundles)
            {
                if (cb.clipPaths == null) continue;
                foreach (string cp in cb.clipPaths)
                {
                    string stem = Path.GetFileNameWithoutExtension(cp);
                    if (!_clipLookup.ContainsKey(stem))
                        _clipLookup[stem] = (cb.bundleFile, cp);
                }
            }
        }

        /// <summary>
        /// Given a Home Entry clip (anim_nXX_* or anim_pXX_*), finds its matching seamless
        /// Loop clip (anim_oXX_* or anim_qXX_*) in the local cache.
        /// </summary>
        public bool TryFindPairedLoopClip(string entryClipPath, out string bundleFile, out string loopClipPath)
        {
            bundleFile = null;
            loopClipPath = null;
            if (string.IsNullOrEmpty(entryClipPath))
                return false;

            string stem = Path.GetFileNameWithoutExtension(entryClipPath);
            string pairedStem = null;
            if (stem.StartsWith("anim_n", StringComparison.OrdinalIgnoreCase) && stem.Length > 6 && char.IsDigit(stem[6]))
                pairedStem = "anim_o" + stem.Substring(6);
            else if (stem.StartsWith("anim_p", StringComparison.OrdinalIgnoreCase) && stem.Length > 6 && char.IsDigit(stem[6]))
                pairedStem = "anim_q" + stem.Substring(6);

            if (string.IsNullOrEmpty(pairedStem))
                return false;

            if (_clipLookup.TryGetValue(pairedStem, out var hit))
            {
                bundleFile = hit.bundleFile;
                loopClipPath = hit.clipPath;
                return true;
            }
            return false;
        }

        /// <summary>
        /// Given a Battle/Hangar body clip (anim_XXX_chr_001), finds its companion Top Gear
        /// (anim_XXX_arm_001) and Bottom Gear (anim_XXX_leg_001) clips for simultaneous 3-layer playback.
        /// </summary>
        public void FindCompanionGearClips(
            string bodyClipPath,
            out string armBundle, out string armPath,
            out string legBundle, out string legPath)
        {
            armBundle = null; armPath = null;
            legBundle = null; legPath = null;
            if (string.IsNullOrEmpty(bodyClipPath)) return;

            string stem = Path.GetFileNameWithoutExtension(bodyClipPath);
            int idx = stem.IndexOf("_chr_", StringComparison.OrdinalIgnoreCase);
            if (idx < 0) return;

            string armStem = stem.Substring(0, idx) + "_arm_" + stem.Substring(idx + 5);
            string legStem = stem.Substring(0, idx) + "_leg_" + stem.Substring(idx + 5);

            if (_clipLookup.TryGetValue(armStem, out var armHit))
            {
                armBundle = armHit.bundleFile;
                armPath = armHit.clipPath;
            }
            if (_clipLookup.TryGetValue(legStem, out var legHit))
            {
                legBundle = legHit.bundleFile;
                legPath = legHit.clipPath;
            }
        }

        public IndexedPart FindBestFaceForBody(IndexedPart body)
        {
            if (body == null) return null;
            if (!string.IsNullOrEmpty(body.defaultFaceId) && PartById.TryGetValue(body.defaultFaceId, out var exact))
                return exact;
            if (!string.IsNullOrEmpty(body.actressId) && PartsByCategory.TryGetValue(PartCategory.Face, out var faces))
            {
                var match = faces.FirstOrDefault(f => f.actressId == body.actressId);
                if (match != null) return match;
            }
            return PartsByCategory.TryGetValue(PartCategory.Face, out var any) && any.Count > 0 ? any[0] : null;
        }

        public IndexedPart FindBestHairForBody(IndexedPart body)
        {
            if (body == null) return null;
            if (!string.IsNullOrEmpty(body.defaultHairId) && PartById.TryGetValue(body.defaultHairId, out var exact))
                return exact;
            if (!string.IsNullOrEmpty(body.actressId) && PartsByCategory.TryGetValue(PartCategory.Hair, out var hairs))
            {
                var match = hairs.FirstOrDefault(h => h.actressId == body.actressId);
                if (match != null) return match;
            }
            return PartsByCategory.TryGetValue(PartCategory.Hair, out var any) && any.Count > 0 ? any[0] : null;
        }

        public IndexedPart FindOptionalPart(IndexedPart mainGear)
        {
            if (mainGear == null || mainGear.isOptionalPart) return null;
            // arm1_009_01_001 -> arm1_009_01_opt
            string[] segs = mainGear.partId.Split('_');
            if (segs.Length >= 3)
            {
                string optId = $"{segs[0]}_{segs[1]}_{segs[2]}_opt";
                if (PartById.TryGetValue(optId, out var opt))
                    return opt;
            }
            return null;
        }

        private static PartCategory ClassifyPrefix(string name)
        {
            if (name.StartsWith("chr", StringComparison.OrdinalIgnoreCase)) return PartCategory.Body;
            if (name.StartsWith("fce", StringComparison.OrdinalIgnoreCase)) return PartCategory.Face;
            if (name.StartsWith("hir", StringComparison.OrdinalIgnoreCase)) return PartCategory.Hair;
            if (name.StartsWith("arm", StringComparison.OrdinalIgnoreCase)) return PartCategory.TopGear;
            if (name.StartsWith("leg", StringComparison.OrdinalIgnoreCase)) return PartCategory.BottomGear;
            if (name.StartsWith("shw", StringComparison.OrdinalIgnoreCase)) return PartCategory.ShotWeapon;
            if (name.StartsWith("fiw", StringComparison.OrdinalIgnoreCase)) return PartCategory.MeleeWeapon;
            if (name.StartsWith("acs", StringComparison.OrdinalIgnoreCase)) return PartCategory.Accessory;
            if (name.StartsWith("spa", StringComparison.OrdinalIgnoreCase)) return PartCategory.SpGear;
            if (name.StartsWith("ver", StringComparison.OrdinalIgnoreCase)) return PartCategory.Vernier;
            return PartCategory.Other;
        }

        private static string ExtractActressNumber(string id)
        {
            if (string.IsNullOrEmpty(id)) return string.Empty;
            string[] parts = id.Split('_');
            if (parts.Length >= 2 && parts[1].Length == 3 && int.TryParse(parts[1], out _))
                return parts[1];
            return string.Empty;
        }

        private bool TryLoadDiskCache(string manifestName, int cachedBundleCount)
        {
            try
            {
                if (!File.Exists(IndexCachePath)) return false;
                string json = File.ReadAllText(IndexCachePath);
                var data = JsonUtility.FromJson<CatalogCacheFile>(json);
                if (data == null || data.manifestFileName != manifestName || data.cachedBundleCount != cachedBundleCount)
                    return false;
                if (data.parts == null || data.parts.Count == 0)
                    return false;
                AllParts = data.parts;
                ClipBundles = data.clipBundles ?? new List<IndexedClipBundle>();
                Stages = data.stages ?? new List<IndexedStage>();
                return true;
            }
            catch
            {
                return false;
            }
        }

        private void SaveDiskCache(string manifestName, int cachedBundleCount)
        {
            try
            {
                var data = new CatalogCacheFile
                {
                    manifestFileName = manifestName,
                    cachedBundleCount = cachedBundleCount,
                    parts = AllParts,
                    clipBundles = ClipBundles,
                    stages = Stages
                };
                File.WriteAllText(IndexCachePath, JsonUtility.ToJson(data));
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[AgaViewer] Could not save catalog cache: {ex.Message}");
            }
        }

        public static void ClearDiskCache()
        {
            if (File.Exists(IndexCachePath))
                File.Delete(IndexCachePath);
        }
    }
}
