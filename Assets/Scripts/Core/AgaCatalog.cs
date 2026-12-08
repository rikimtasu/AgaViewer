using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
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
        public string displayName;  // localized Japanese name + partId
        public string actressId;    // e.g. 052 (when actress-owned)
        public string actressName;  // e.g. 吾妻 楓
        public string actressReading; // Official kana reading (e.g. あがつま かえで) for name sorting
        public string actressRoma;    // Official romaji name (e.g. Agatsuma Kaede) for search
        public string subTag;         // e.g. "Rifle", "Bazooka", "2H Sword", "SP"
        public string releaseDate;    // YYYY-MM-DD when known from master tables
        public long releaseOrder;     // Sortable chronological key (explicit date or chronological ID fallback)
        public string defaultFaceId;
        public string defaultHairId;
        public string bundleFile;   // <md5>.unity3d
        public string assetPath;    // assets/assetbundle/hd/avatar/parts/...prefab
        public PartCategory category;
        public bool isOptionalPart; // *_opt.prefab
        public bool isUnimplemented; // COLOPL dummy / placeholder model (ダミーモデル)
    }

    [Serializable]
    public sealed class IndexedClipBundle
    {
        public string bundleFile;
        public string groupName;    // e.g. anim_002 or anim_n14_001_hom_001
        public string displayName;  // enriched pack label (e.g. "Battle Pack #008: 2H Sword — 膝丸 (anim_008, 135 clips)")
        public string[] clipPaths;
        public bool isHomeClip;
    }

    public enum StageCategory
    {
        HomeRoom,    // hd/home/stage (hstg1_*)
        HangarOrUi,  // Hangar 3D stage, Party BG, Test stages from pageassets/globalassets
        HomeBg,      // hd/home/bg (bg1_*) - sky/backdrop domes (can also layer behind Home Room!)
        BattleStage, // hd/stage (stg1_*)
        GachaStage   // hd/gacha (cut_gacha_chr_*, gch_stage_*) & hd/quest/qmap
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
    public sealed class IndexedCutDemo
    {
        public string demoId;       // e.g. cut_StageStart_001, cut_StageEnd_002
        public string displayName;  // e.g. "[Intro Cutscene] Battle Intro #001 (cut_StageStart_001)"
        public string bundleFile;
        public string prefabPath;
        public string[] animPaths;
        public bool isWinDemo;
    }

    [Serializable]
    public sealed class IndexedBgmTrack
    {
        public string bgmId;
        public string fileName;
        public string cpkFile;
        public string displayName;
    }

    [Serializable]
    public sealed class IndexedEffect
    {
        public string effectId;
        public string bundleFile;
        public string assetPath;
        public string role; // "melee", "shot", "skill", "dynamic", "general"
    }

    [Serializable]
    public sealed class ActressHomePoseEntry
    {
        public string actressId;
        public string n01Variant; // e.g. "001", "002", "003"
    }

    [Serializable]
    public sealed class DynamicEffectRule
    {
        public string animationState; // e.g. "n0505"
        public string dynamicEffectId; // e.g. "deff1_0001_01"
        public string attachNode;      // e.g. "Finger_R_B1", "center"
        public float delay;
        public float duration;
    }

    [Serializable]
    public sealed class ActressColorPreset
    {
        public string actressId;
        public string actressName;
        public Color color;
    }

    [Serializable]
    internal sealed class CatalogCacheFile
    {
        public string assetDir;
        public string manifestFileName;
        public int cachedBundleCount;
        public List<IndexedPart> parts = new List<IndexedPart>();
        public List<IndexedClipBundle> clipBundles = new List<IndexedClipBundle>();
        public List<IndexedStage> stages = new List<IndexedStage>();
        public List<IndexedCutDemo> cutDemos = new List<IndexedCutDemo>();
        public List<IndexedBgmTrack> bgmTracks = new List<IndexedBgmTrack>();
        public List<IndexedEffect> effects = new List<IndexedEffect>();
        public List<ActressHomePoseEntry> actressHomePoses = new List<ActressHomePoseEntry>();
        public List<ActressColorPreset> actressColors = new List<ActressColorPreset>();
        public List<DynamicEffectRule> dynamicEffectRules = new List<DynamicEffectRule>();
    }

    /// <summary>
    /// Indexes all locally cached hd/avatar/parts, hd/avatar/clips, 3D stages, BGM tracks (bgm*.cpk),
    /// VFX effects (hd/effect, hd/avatar/dynamiceffect), and actress default Home poses from common.<rev>,
    /// enriches them from the MsgPack master tables, and caches the index to disk for instant launches.
    /// </summary>
    public sealed class AgaCatalog
    {
        public List<IndexedPart> AllParts { get; private set; } = new List<IndexedPart>();
        public Dictionary<PartCategory, List<IndexedPart>> PartsByCategory { get; } = new Dictionary<PartCategory, List<IndexedPart>>();
        public Dictionary<string, IndexedPart> PartById { get; } = new Dictionary<string, IndexedPart>(StringComparer.OrdinalIgnoreCase);
        public List<IndexedClipBundle> ClipBundles { get; private set; } = new List<IndexedClipBundle>();
        public List<IndexedStage> Stages { get; private set; } = new List<IndexedStage>();
        public List<IndexedCutDemo> CutDemos { get; private set; } = new List<IndexedCutDemo>();
        public List<IndexedBgmTrack> BgmTracks { get; private set; } = new List<IndexedBgmTrack>();
        public List<IndexedEffect> Effects { get; private set; } = new List<IndexedEffect>();
        public List<DynamicEffectRule> DynamicEffectRules { get; private set; } = new List<DynamicEffectRule>();
        public List<ActressColorPreset> ActressColors { get; private set; } = new List<ActressColorPreset>();
        private readonly Dictionary<string, Color> _actressColorMap = new Dictionary<string, Color>(StringComparer.OrdinalIgnoreCase);
        private List<ActressHomePoseEntry> _actressHomePoseList = new List<ActressHomePoseEntry>();
        private readonly Dictionary<string, string> _actressHomePoseMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, IndexedEffect> _effectById = new Dictionary<string, IndexedEffect>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, List<IndexedEffect>> _effectsByRole = new Dictionary<string, List<IndexedEffect>>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, (string bundleFile, string clipPath)> _clipLookup = new Dictionary<string, (string, string)>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, IndexedPart> _firstFaceByActress = new Dictionary<string, IndexedPart>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, IndexedPart> _firstHairByActress = new Dictionary<string, IndexedPart>(StringComparer.OrdinalIgnoreCase);

        private static string IndexCachePath => Path.Combine(Application.persistentDataPath, "aga_catalog_index_v16.json");

        private sealed class MasterNameBank
        {
            public readonly Dictionary<string, string> ActressByNum = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            public readonly Dictionary<string, string> ActressReadingByNum = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            public readonly Dictionary<string, string> ActressRomaByNum = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            public readonly Dictionary<string, string> ActressReleaseDateByNum = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            public readonly Dictionary<string, string> PartReleaseDateByModel = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            public readonly Dictionary<string, Color> ActressColorByNum = new Dictionary<string, Color>(StringComparer.OrdinalIgnoreCase);
            public readonly Dictionary<uint, (string num, string name)> ActressByHash = new Dictionary<uint, (string, string)>();
            public readonly Dictionary<string, (string name, string faceId, string hairId, string actressNum)> CostumeMeta = new Dictionary<string, (string, string, string, string)>(StringComparer.OrdinalIgnoreCase);
            public readonly Dictionary<string, string> HairVariantName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            public readonly Dictionary<string, string> FaceVariantName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            public readonly Dictionary<string, (string itemName, string actressNum, string actressName, string subTag)> ModelMeta = new Dictionary<string, (string, string, string, string)>(StringComparer.OrdinalIgnoreCase);
            public readonly Dictionary<string, (string itemName, string actressName)> ModelPrefixMeta = new Dictionary<string, (string, string)>(StringComparer.OrdinalIgnoreCase);
            public readonly Dictionary<string, string> AccessoryMsgByKey = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            public readonly Dictionary<int, string> AnimTypeLabel = new Dictionary<int, string>();
            public readonly Dictionary<string, string> PhotoBgName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            public readonly Dictionary<string, string> HomeStageTimeLabel = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            public readonly Dictionary<string, string> ActressHomeN01Variant = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            public readonly Dictionary<string, (string bgmId, string title)> BgmMetaByFile = new Dictionary<string, (string, string)>(StringComparer.OrdinalIgnoreCase);
            public readonly HashSet<string> MeleeEffectIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            public readonly HashSet<string> ShotEffectIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            public readonly List<DynamicEffectRule> DynamicEffects = new List<DynamicEffectRule>();
        }

        public IEnumerator BuildAsync(AssetBundleManager bundles, Action<string, float> onProgress = null)
        {
            string assetDir = bundles.AssetDir;
            string commonManifest = ManifestReader.FindLatestManifestFile(assetDir, "common");
            List<ManifestReader.ManifestEntry> cached;
            string manifestName;

            if (!string.IsNullOrEmpty(commonManifest))
            {
                onProgress?.Invoke($"Reading {Path.GetFileName(commonManifest)}...", 0.02f);
                yield return null;

                cached = ManifestReader.ParseCachedEntries(commonManifest, bundles);
                manifestName = Path.GetFileName(commonManifest);
                AgaDebugLog.Info("Catalog", $"Manifest '{manifestName}' matched {cached.Count} files from flat scan ({bundles.DiscoveredBundles.Count} total bundles).");

                // Merge any extra/renamed/decrypted bundles anywhere in the flat list not referenced by common.<rev>
                int extraAdded = AppendExtraDiscoveredBundles(bundles, cached);
                if (extraAdded > 0)
                {
                    manifestName += $"+extra{extraAdded}";
                    AgaDebugLog.Info("Catalog", $"Merged {extraAdded} extra bundles not listed in manifest (total flat entries: {cached.Count}).");
                }
            }
            else if (bundles.DiscoveredBundles.Count > 0)
            {
                // Flat unified list of all bundles across root + all subfolders — processed identically to default folder
                onProgress?.Invoke($"Flat-scanning {bundles.DiscoveredBundles.Count} bundles across all subfolders...", 0.02f);
                yield return null;

                cached = BuildFlatEntriesFromAllBundles(bundles);
                manifestName = "flat_scan";
                AgaDebugLog.Info("Catalog", $"No common.<rev> manifest found; queued {cached.Count} flat bundles for unified indexing.");
            }
            else
            {
                AgaDebugLog.Warn("Catalog", $"No manifest or Unity bundle files found in '{assetDir}'.");
                onProgress?.Invoke("No common.<rev> manifest or .unity3d bundles found in selected folder.", 1f);
                yield break;
            }

            // Try fast disk cache first
            if (TryLoadDiskCache(assetDir, manifestName, cached.Count))
            {
                RebuildLookups();
                onProgress?.Invoke($"Loaded cached catalog ({AllParts.Count} parts, {ClipBundles.Count} clip packs, {Stages.Count} stages, {BgmTracks.Count} BGM).", 1f);
                yield break;
            }

            // Classify any loose/renamed bundles whose directory wasn't matched by manifest or canonical subfolder name
            yield return ClassifyUnmappedLooseBundlesAsync(bundles, cached, onProgress);

            // Load MsgPack master tables for full official names
            var bank = new MasterNameBank();
            yield return LoadMasterNamesAsync(bundles, bank, onProgress);

            var partEntries = cached.Where(e => e.Directory == "hd/avatar/parts").ToList();
            var clipEntries = cached.Where(e => e.Directory == "hd/avatar/clips").ToList();
            var stageEntries = cached.Where(e => IsStageCatalogDir(e.Directory)).ToList();
            var cutDemoEntries = cached.Where(e => e.Directory == "hd/cutdemo").ToList();
            var dynEffectEntries = cached.Where(e => e.Directory == "hd/avatar/dynamiceffect").ToList();
            var effectEntries = cached.Where(e => e.Directory == "hd/effect").ToList();
            int fxSampleCap = Math.Min(effectEntries.Count, 220);
            int fxStride = fxSampleCap > 0 ? Math.Max(1, effectEntries.Count / fxSampleCap) : 1;
            int totalWork = Math.Max(1, partEntries.Count + clipEntries.Count + stageEntries.Count + cutDemoEntries.Count + dynEffectEntries.Count + fxSampleCap);
            int done = 0;

            AllParts.Clear();
            ClipBundles.Clear();
            Stages.Clear();
            CutDemos.Clear();
            BgmTracks.Clear();
            Effects.Clear();
            DynamicEffectRules = new List<DynamicEffectRule>(bank.DynamicEffects);
            _actressHomePoseList.Clear();
            foreach (var kv in bank.ActressHomeN01Variant)
                _actressHomePoseList.Add(new ActressHomePoseEntry { actressId = kv.Key, n01Variant = kv.Value });
            ActressColors.Clear();
            foreach (var kv in bank.ActressColorByNum)
            {
                string an = bank.ActressByNum.TryGetValue(kv.Key, out string nm) ? nm : $"#{kv.Key}";
                ActressColors.Add(new ActressColorPreset { actressId = kv.Key, actressName = an, color = kv.Value });
            }
            ActressColors.Sort((a, b) => string.Compare(a.actressId, b.actressId, StringComparison.OrdinalIgnoreCase));

            // Multi-threaded parallel batch peek of ALL bundles in pure C# (50-100x faster than main-thread LoadFromStream)
            var batchFiles = new List<string>(totalWork);
            for (int i = 0; i < partEntries.Count; i++) batchFiles.Add(partEntries[i].FileName);
            for (int i = 0; i < clipEntries.Count; i++) batchFiles.Add(clipEntries[i].FileName);
            for (int i = 0; i < stageEntries.Count; i++) batchFiles.Add(stageEntries[i].FileName);
            for (int i = 0; i < cutDemoEntries.Count; i++) batchFiles.Add(cutDemoEntries[i].FileName);
            for (int i = 0; i < dynEffectEntries.Count; i++) batchFiles.Add(dynEffectEntries[i].FileName);
            for (int i = 0, c = 0; i < effectEntries.Count && c < fxSampleCap; i += fxStride, c++)
                batchFiles.Add(effectEntries[i].FileName);

            Dictionary<string, string[]> peekedMap = null;
            var dummyFlags = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            yield return bundles.PeekAssetNamesBatchAsync(
                batchFiles,
                (pDone, pTotal) => onProgress?.Invoke($"Fast-scanning bundles ({pDone}/{pTotal})...", 0.18f + 0.62f * ((float)pDone / Math.Max(1, pTotal))),
                map => peekedMap = map,
                dummyFlags);

            string[] GetPeeked(string fn) =>
                (peekedMap != null && peekedMap.TryGetValue(fn, out string[] arr) && arr != null) ? arr : Array.Empty<string>();

            // Index parts (pure in-memory from parallel batch peek)
            for (int i = 0; i < partEntries.Count; i++)
            {
                var entry = partEntries[i];
                string[] assetNames = GetPeeked(entry.FileName);
                foreach (string ap in assetNames)
                {
                    if (!ap.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase))
                        continue;

                    string fileStem = Path.GetFileNameWithoutExtension(ap);
                    PartCategory cat = ClassifyPrefix(fileStem);
                    bool isOpt = fileStem.EndsWith("_opt", StringComparison.OrdinalIgnoreCase);

                    string actressNum = string.Empty;
                    string actressName = string.Empty;
                    string itemName = string.Empty;
                    string subTag = string.Empty;
                    string defFace = string.Empty;
                    string defHair = string.Empty;

                    // Only prefixes where seg[1] is genuinely an actress ID should inherit actressNum from filename
                    bool prefixUsesActressId =
                        cat == PartCategory.Body ||
                        cat == PartCategory.Face ||
                        cat == PartCategory.Hair ||
                        cat == PartCategory.SpGear ||
                        cat == PartCategory.Vernier;
                    if (prefixUsesActressId)
                        actressNum = ExtractActressNumber(fileStem);

                    if (cat == PartCategory.Body && bank.CostumeMeta.TryGetValue(fileStem, out var cm))
                    {
                        itemName = cm.name;
                        defFace = cm.faceId;
                        defHair = cm.hairId;
                        if (!string.IsNullOrEmpty(cm.actressNum))
                            actressNum = cm.actressNum;
                    }
                    else
                    {
                        ResolveNonBodyPartMeta(fileStem, cat, isOpt, bank, ref itemName, ref actressNum, ref actressName, ref subTag);
                    }

                    if (string.IsNullOrEmpty(actressName) && !string.IsNullOrEmpty(actressNum) && bank.ActressByNum.TryGetValue(actressNum, out string an))
                        actressName = an;

                    string actressReading = string.Empty;
                    string actressRoma = string.Empty;
                    if (!string.IsNullOrEmpty(actressNum))
                    {
                        bank.ActressReadingByNum.TryGetValue(actressNum, out actressReading);
                        bank.ActressRomaByNum.TryGetValue(actressNum, out actressRoma);
                    }
                    if (string.IsNullOrEmpty(actressReading))
                        actressReading = actressName;

                    string relDate = ResolvePartReleaseDate(fileStem, actressNum, bank);
                    long relOrder = ComputePartReleaseOrder(fileStem, cat, actressNum, relDate);
                    bool isUnimplemented = dummyFlags.TryGetValue(entry.FileName, out bool isDum) && isDum;

                    string display = FormatPartDisplayName(fileStem, cat, isOpt, actressName, itemName, subTag, isUnimplemented);

                    AllParts.Add(new IndexedPart
                    {
                        partId = fileStem,
                        displayName = display,
                        actressId = actressNum,
                        actressName = actressName,
                        actressReading = actressReading ?? string.Empty,
                        actressRoma = actressRoma ?? string.Empty,
                        subTag = subTag ?? string.Empty,
                        releaseDate = relDate ?? string.Empty,
                        releaseOrder = relOrder,
                        defaultFaceId = defFace,
                        defaultHairId = defHair,
                        bundleFile = entry.FileName,
                        assetPath = ap,
                        category = cat,
                        isOptionalPart = isOpt,
                        isUnimplemented = isUnimplemented
                    });
                }

                done++;
                if ((i & 255) == 0)
                {
                    onProgress?.Invoke($"Indexing avatar parts ({i + 1}/{partEntries.Count})...", 0.80f + 0.06f * ((float)done / totalWork));
                    yield return null;
                }
            }

            // Index clip bundles
            for (int i = 0; i < clipEntries.Count; i++)
            {
                var entry = clipEntries[i];
                string[] assetNames = GetPeeked(entry.FileName);
                var anims = assetNames.Where(a => a.EndsWith(".anim", StringComparison.OrdinalIgnoreCase)).OrderBy(a => a).ToArray();
                if (anims.Length > 0)
                {
                    string firstName = Path.GetFileNameWithoutExtension(anims[0]);
                    string parentDir = Path.GetFileName(Path.GetDirectoryName(anims[0]));
                    bool isMulti = anims.Length > 1 && !string.Equals(parentDir, "clips", StringComparison.OrdinalIgnoreCase);
                    string group = isMulti ? $"{parentDir} ({anims.Length} clips)" : firstName;
                    bool isHome = anims.Any(a => a.IndexOf("_hom", StringComparison.OrdinalIgnoreCase) >= 0);

                    string packDisplay = isMulti
                        ? BuildClipPackDisplayName(parentDir, anims, bank)
                        : AnimationLabeler.Describe(anims[0]).DisplayLabel;

                    ClipBundles.Add(new IndexedClipBundle
                    {
                        bundleFile = entry.FileName,
                        groupName = group,
                        displayName = packDisplay,
                        clipPaths = anims,
                        isHomeClip = isHome
                    });
                }

                done++;
                if ((i & 255) == 0)
                {
                    onProgress?.Invoke($"Indexing animation clips ({i + 1}/{clipEntries.Count})...", 0.86f + 0.05f * ((float)done / totalWork));
                    yield return null;
                }
            }

            // Index 3D stage, dressing/mirror room, photo stage & home background bundles
            var seenStages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < stageEntries.Count; i++)
            {
                var entry = stageEntries[i];
                string[] assetNames = GetPeeked(entry.FileName);
                var prefabs = assetNames
                    .Where(a => a.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase))
                    .ToList();

                if (prefabs.Count > 0)
                {
                    // Prefer real stage/room prefabs over sub-effect/dummy helper prefabs when multiple exist in one bundle
                    var primaryPrefabs = prefabs.Where(p =>
                    {
                        string st = Path.GetFileNameWithoutExtension(p).ToLowerInvariant();
                        return !st.StartsWith("eff_") && !st.StartsWith("fx_") && !st.EndsWith("_dmy") && !st.EndsWith("dmy") && !st.Contains("mirrorover");
                    }).ToList();
                    if (primaryPrefabs.Count == 0)
                        primaryPrefabs.Add(prefabs[0]);

                    foreach (string prefabPath in primaryPrefabs)
                    {
                        string stem = Path.GetFileNameWithoutExtension(prefabPath);
                        string dedupKey = $"{stem}|{entry.FileName}";
                        if (!seenStages.Add(dedupKey))
                            continue;

                        StageCategory scat = ClassifyStageCategory(entry.Directory, stem, prefabPath);
                        string display = BuildStageDisplayName(stem, entry.Directory, scat, bank);

                        Stages.Add(new IndexedStage
                        {
                            stageId = stem,
                            displayName = display,
                            bundleFile = entry.FileName,
                            assetPath = prefabPath,
                            category = scat
                        });
                    }
                }

                done++;
                if ((i & 255) == 0)
                {
                    onProgress?.Invoke($"Indexing 3D stages ({i + 1}/{stageEntries.Count})...", 0.91f + 0.04f * ((float)done / totalWork));
                    yield return null;
                }
            }

            // Index native Battle Intro / Battle Win / Area cutscene camera bundles (hd/cutdemo) when cached
            for (int i = 0; i < cutDemoEntries.Count; i++)
            {
                var entry = cutDemoEntries[i];
                string[] assetNames = GetPeeked(entry.FileName);
                string prefabPath = assetNames.FirstOrDefault(a => a.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase));
                string[] anims = assetNames.Where(a => a.EndsWith(".anim", StringComparison.OrdinalIgnoreCase)).OrderBy(a => a).ToArray();
                if (!string.IsNullOrEmpty(prefabPath) || anims.Length > 0)
                {
                    string stem = !string.IsNullOrEmpty(prefabPath)
                        ? Path.GetFileNameWithoutExtension(prefabPath)
                        : Path.GetFileNameWithoutExtension(anims[0]);
                    bool isWin = stem.IndexOf("StageEnd", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                 stem.IndexOf("AreaEnd", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                 stem.IndexOf("Result", StringComparison.OrdinalIgnoreCase) >= 0;
                    string tag = isWin ? "[Win Cutscene]" : "[Intro Cutscene]";
                    CutDemos.Add(new IndexedCutDemo
                    {
                        demoId = stem,
                        displayName = $"{tag} {stem} ({anims.Length} tracks)",
                        bundleFile = entry.FileName,
                        prefabPath = prefabPath ?? string.Empty,
                        animPaths = anims,
                        isWinDemo = isWin
                    });
                }

                done++;
                if ((i & 255) == 0)
                {
                    onProgress?.Invoke($"Indexing cutscene demos ({i + 1}/{cutDemoEntries.Count})...", 0.95f + 0.02f * ((float)done / totalWork));
                    yield return null;
                }
            }

            // Index dynamic avatar VFX (hd/avatar/dynamiceffect) & combat VFX (hd/effect)
            for (int i = 0; i < dynEffectEntries.Count; i++)
            {
                var entry = dynEffectEntries[i];
                string[] assetNames = GetPeeked(entry.FileName);
                string prefabPath = assetNames.FirstOrDefault(a => a.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase));
                if (!string.IsNullOrEmpty(prefabPath))
                {
                    string stem = Path.GetFileNameWithoutExtension(prefabPath);
                    Effects.Add(new IndexedEffect
                    {
                        effectId = stem,
                        bundleFile = entry.FileName,
                        assetPath = prefabPath,
                        role = "dynamic"
                    });
                }
                done++;
            }

            int fxInspected = 0;
            for (int i = 0; i < effectEntries.Count && fxInspected < fxSampleCap; i += fxStride)
            {
                var entry = effectEntries[i];
                string[] assetNames = GetPeeked(entry.FileName);
                string prefabPath = assetNames.FirstOrDefault(a => a.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase));
                if (!string.IsNullOrEmpty(prefabPath))
                {
                    string stem = Path.GetFileNameWithoutExtension(prefabPath);
                    string role = bank.MeleeEffectIds.Contains(stem) ? "melee"
                                : bank.ShotEffectIds.Contains(stem) ? "shot"
                                : "general";
                    Effects.Add(new IndexedEffect
                    {
                        effectId = stem,
                        bundleFile = entry.FileName,
                        assetPath = prefabPath,
                        role = role
                    });
                }
                fxInspected++;
                done++;
                if ((fxInspected & 31) == 0)
                {
                    onProgress?.Invoke($"Indexing VFX effects ({fxInspected}/{fxSampleCap})...", 0.18f + 0.78f * ((float)done / totalWork));
                    yield return null;
                }
            }

            // Index all locally cached bgm*.cpk audio tracks (flat or in subfolders like server_data/sound/)
            IndexLocalBgmTracks(bundles, bank);

            // Built-in 3D stages located inside rev.<rev>'s pageassets & globalassets bundles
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

            const string layouterAssetsBundle = "2a9656259dfcc65c0cbe41fe2c076530.unity3d";
            if (bundles.Exists(layouterAssetsBundle))
            {
                var layouterStages = new (string id, string label, string path)[]
                {
                    ("laboratorystage", "[Hangar] Laboratory 3D Stage", "assets/assetbundle/jp/layouterassets/parts/laboratorystage.prefab"),
                    ("amusementstage",  "[Hangar] Amusement 3D Stage",  "assets/assetbundle/jp/layouterassets/parts/amusementstage.prefab"),
                    ("festastage",      "[Hangar] Festa Event Stage",   "assets/assetbundle/jp/layouterassets/parts/festastage.prefab"),
                    ("scenariostage",   "[Hangar] Scenario 3D Stage",   "assets/assetbundle/jp/layouterassets/parts/scenariostage.prefab"),
                    ("tutorialstage",   "[Hangar] Tutorial 3D Stage",   "assets/assetbundle/jp/layouterassets/parts/tutorial/tutorialstage.prefab"),
                    ("tutorialstage_02","[Hangar] Tutorial 3D Stage 2", "assets/assetbundle/jp/layouterassets/parts/tutorial/tutorialstage_02.prefab")
                };
                foreach (var ls in layouterStages)
                {
                    Stages.Add(new IndexedStage
                    {
                        stageId = ls.id,
                        displayName = ls.label,
                        bundleFile = layouterAssetsBundle,
                        assetPath = ls.path,
                        category = StageCategory.HangarOrUi
                    });
                }
            }

            const string battleAssetsBundle = "2c7d3ac69ac722db7265209d1471b0db.unity3d";
            if (bundles.Exists(battleAssetsBundle))
            {
                Stages.Add(new IndexedStage
                {
                    stageId = "versus_bg",
                    displayName = "[Battle Stage] Versus 3D Backdrop (versus_bg)",
                    bundleFile = battleAssetsBundle,
                    assetPath = "assets/assetbundle/jp/battleassets/bg/versus_bg.prefab",
                    category = StageCategory.BattleStage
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
            SaveDiskCache(assetDir, manifestName, cached.Count);
            string summary = $"Indexed {AllParts.Count} parts, {ClipBundles.Count} clip packs, {Stages.Count} stages, {BgmTracks.Count} BGM, {Effects.Count} FX.";
            Debug.Log($"[AgaViewer] {summary}");
            onProgress?.Invoke(summary, 1f);
        }

        private static bool IsStageCatalogDir(string dir)
        {
            if (string.IsNullOrEmpty(dir)) return false;
            switch (dir)
            {
                case "hd/home/stage":
                case "hd/home/dresser":
                case "hd/photo/stage":
                case "hd/home/bg":
                case "hd/quest/frontierbg":
                case "hd/enigma/bg":
                case "hd/stage":
                case "hd/invasion/stage":
                case "hd/gacha":
                case "hd/quest/qmap":
                case "hd/gpup":
                case "hd/home/gimmick":
                case "hd/home/loginbonus":
                case "hd/subgame":
                    return true;
                default:
                    return false;
            }
        }

        private static StageCategory ClassifyStageCategory(string dir, string stem, string prefabPath)
        {
            string s = (stem ?? string.Empty).ToLowerInvariant();
            string d = (dir ?? string.Empty).ToLowerInvariant();

            if (d == "hd/home/dresser" || s.StartsWith("dstg")) return StageCategory.HomeRoom;
            if (d == "hd/home/stage" || d == "hd/photo/stage" || s.StartsWith("hstg")) return StageCategory.HomeRoom;
            if (d == "hd/home/bg" || d == "hd/quest/frontierbg" || d == "hd/enigma/bg" || s.StartsWith("bg1_")) return StageCategory.HomeBg;
            if (d == "hd/stage" || d == "hd/invasion/stage" || s.StartsWith("stg0_") || s.StartsWith("stg1_")) return StageCategory.BattleStage;
            if (d == "hd/gpup" || s.StartsWith("gpup") || s == "bg_accessory" || s == "gch_stage_0927") return StageCategory.HangarOrUi;
            return StageCategory.GachaStage;
        }

        private static int AppendExtraDiscoveredBundles(AssetBundleManager bundles, List<ManifestReader.ManifestEntry> manifestEntries)
        {
            if (bundles == null || bundles.DiscoveredBundles == null || bundles.DiscoveredBundles.Count == 0)
                return 0;

            var knownFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < manifestEntries.Count; i++)
                knownFiles.Add(manifestEntries[i].FileName);

            // Skip known system bundles (rev.* / shaders / avatar / master tables)
            knownFiles.Add(AssetBundleManager.ShaderBundleFileName);
            knownFiles.Add(AssetBundleManager.SharedAvatarBundleFileName);
            knownFiles.Add(AssetBundleManager.MasterTableBundleFileName);
            knownFiles.Add("c0f6272042ab73fb18c7c00385a91065.unity3d");
            knownFiles.Add("7536912f38fca927a22a16bdbefcdc07.unity3d");
            knownFiles.Add("2a9656259dfcc65c0cbe41fe2c076530.unity3d");
            knownFiles.Add("2c7d3ac69ac722db7265209d1471b0db.unity3d");
            knownFiles.Add("22561c63a365c843bac1ec324756df5d.unity3d");
            knownFiles.Add("21f922c997e0ce6d37edd5d592364480.unity3d");
            knownFiles.Add("1243ea6aa67634ac98d68538c84a3a84.unity3d");

            int added = 0;
            foreach (var b in bundles.DiscoveredBundles)
            {
                if (knownFiles.Contains(b.FileName) || knownFiles.Contains(b.Key))
                    continue;
                knownFiles.Add(b.Key);

                string dir = MapSubfolderToCatalogDir(b.RelativeDir);
                manifestEntries.Add(new ManifestReader.ManifestEntry
                {
                    Key = string.IsNullOrEmpty(dir) ? b.Key : $"{dir}/{b.FileName}",
                    Directory = dir,
                    FileName = b.Key
                });
                added++;
            }
            return added;
        }

        private static List<ManifestReader.ManifestEntry> BuildFlatEntriesFromAllBundles(AssetBundleManager bundles)
        {
            var list = new List<ManifestReader.ManifestEntry>(bundles.DiscoveredBundles.Count);
            foreach (var b in bundles.DiscoveredBundles)
            {
                // Keep known non-3D folders (hd/image, hd/sound, hd/enemy) marked ignored to avoid peeking
                // 20,000+ 2D icons; every other file in root or any subfolder is treated identically in one flat list!
                string dir = MapSubfolderToCatalogDir(b.RelativeDir);
                list.Add(new ManifestReader.ManifestEntry
                {
                    Key = string.IsNullOrEmpty(dir) ? b.Key : $"{dir}/{b.FileName}",
                    Directory = dir,
                    FileName = b.Key
                });
            }
            return list;
        }

        private static bool MatchesSubfolderSegment(string normalizedDir, string canonical)
        {
            if (normalizedDir == canonical) return true;
            if (normalizedDir.StartsWith(canonical + "/", StringComparison.Ordinal)) return true;
            if (normalizedDir.EndsWith("/" + canonical, StringComparison.Ordinal)) return true;
            if (normalizedDir.Contains("/" + canonical + "/")) return true;
            return false;
        }

        private static string MapSubfolderToCatalogDir(string relDir)
        {
            if (string.IsNullOrEmpty(relDir)) return string.Empty;
            string d = relDir.Replace('\\', '/').ToLowerInvariant().Trim('/');

            if (MatchesSubfolderSegment(d, "hd/avatar/parts") || MatchesSubfolderSegment(d, "avatar/parts") || d == "parts") return "hd/avatar/parts";
            if (MatchesSubfolderSegment(d, "hd/avatar/clips") || MatchesSubfolderSegment(d, "avatar/clips") || d == "clips") return "hd/avatar/clips";
            if (MatchesSubfolderSegment(d, "hd/avatar/dynamiceffect") || MatchesSubfolderSegment(d, "dynamiceffect")) return "hd/avatar/dynamiceffect";

            if (MatchesSubfolderSegment(d, "hd/home/dresser") || MatchesSubfolderSegment(d, "home/dresser") || d == "dresser") return "hd/home/dresser";
            if (MatchesSubfolderSegment(d, "hd/home/stage") || MatchesSubfolderSegment(d, "home/stage")) return "hd/home/stage";
            if (MatchesSubfolderSegment(d, "hd/photo/stage") || MatchesSubfolderSegment(d, "photo/stage")) return "hd/photo/stage";
            if (MatchesSubfolderSegment(d, "hd/home/bg") || MatchesSubfolderSegment(d, "home/bg")) return "hd/home/bg";
            if (MatchesSubfolderSegment(d, "hd/home/gimmick") || MatchesSubfolderSegment(d, "home/gimmick")) return "hd/home/gimmick";
            if (MatchesSubfolderSegment(d, "hd/home/loginbonus") || MatchesSubfolderSegment(d, "home/loginbonus")) return "hd/home/loginbonus";

            if (MatchesSubfolderSegment(d, "hd/invasion/stage") || MatchesSubfolderSegment(d, "invasion/stage")) return "hd/invasion/stage";
            if (MatchesSubfolderSegment(d, "hd/stage") || d == "stage") return "hd/stage";
            if (MatchesSubfolderSegment(d, "hd/gacha") || d == "gacha") return "hd/gacha";
            if (MatchesSubfolderSegment(d, "hd/quest/qmap") || MatchesSubfolderSegment(d, "quest/qmap") || d == "qmap") return "hd/quest/qmap";
            if (MatchesSubfolderSegment(d, "hd/quest/frontierbg") || MatchesSubfolderSegment(d, "frontierbg")) return "hd/quest/frontierbg";
            if (MatchesSubfolderSegment(d, "hd/enigma/bg") || MatchesSubfolderSegment(d, "enigma/bg")) return "hd/enigma/bg";
            if (MatchesSubfolderSegment(d, "hd/gpup") || d == "gpup") return "hd/gpup";
            if (MatchesSubfolderSegment(d, "hd/subgame") || d == "subgame") return "hd/subgame";

            if (MatchesSubfolderSegment(d, "hd/cutdemo") || d == "cutdemo") return "hd/cutdemo";
            if (MatchesSubfolderSegment(d, "hd/effect") || d == "effect") return "hd/effect";

            // Explicitly ignore image/sound/enemy/ui folders during manifest-free scan so we don't waste time peeking them
            if (MatchesSubfolderSegment(d, "hd/image") || MatchesSubfolderSegment(d, "hd/sound") || MatchesSubfolderSegment(d, "hd/enemy"))
                return "hd/ignored";

            return string.Empty;
        }

        private static IEnumerator ClassifyUnmappedLooseBundlesAsync(
            AssetBundleManager bundles,
            List<ManifestReader.ManifestEntry> entries,
            Action<string, float> onProgress)
        {
            int unmappedCount = 0;
            for (int i = 0; i < entries.Count; i++)
                if (string.IsNullOrEmpty(entries[i].Directory)) unmappedCount++;
            if (unmappedCount == 0) yield break;

            var unmappedFiles = new List<string>(unmappedCount);
            for (int i = 0; i < entries.Count; i++)
            {
                var e = entries[i];
                if (!string.IsNullOrEmpty(e.Directory)) continue;
                if (string.Equals(e.FileName, AssetBundleManager.ShaderBundleFileName, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(e.FileName, AssetBundleManager.SharedAvatarBundleFileName, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(e.FileName, AssetBundleManager.MasterTableBundleFileName, StringComparison.OrdinalIgnoreCase))
                    continue;
                unmappedFiles.Add(e.FileName);
            }

            Dictionary<string, string[]> unmappedPeek = null;
            yield return bundles.PeekAssetNamesBatchAsync(
                unmappedFiles,
                (pDone, pTotal) => onProgress?.Invoke($"Classifying flat bundle list ({pDone}/{pTotal})...", 0.03f + 0.05f * ((float)pDone / Math.Max(1, pTotal))),
                map => unmappedPeek = map);

            int checkedCount = 0;
            int classifiedCount = 0;
            int failedPeekCount = 0;
            for (int i = 0; i < entries.Count; i++)
            {
                var e = entries[i];
                if (!string.IsNullOrEmpty(e.Directory)) continue;

                // Skip known system bundles (shader/avatar/master tables)
                if (string.Equals(e.FileName, AssetBundleManager.ShaderBundleFileName, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(e.FileName, AssetBundleManager.SharedAvatarBundleFileName, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(e.FileName, AssetBundleManager.MasterTableBundleFileName, StringComparison.OrdinalIgnoreCase))
                    continue;

                string[] assets = (unmappedPeek != null && unmappedPeek.TryGetValue(e.FileName, out string[] arr)) ? arr : null;
                if (assets != null && assets.Length > 0)
                {
                    string inferred = InferCatalogDirFromAssetPaths(assets);
                    if (!string.IsNullOrEmpty(inferred))
                    {
                        e.Directory = inferred;
                        entries[i] = e;
                        classifiedCount++;
                    }
                    else
                    {
                        AgaDebugLog.Info("Classify", $"Unclassified bundle '{e.FileName}' ({assets.Length} assets, sample='{assets[0]}').");
                    }
                }
                else
                {
                    failedPeekCount++;
                    AgaDebugLog.Warn("Classify", $"Could not read bundle header/assets for '{e.FileName}' (path='{bundles.GetFullPath(e.FileName)}').");
                }

                checkedCount++;
            }

            AgaDebugLog.Info("Classify", $"Flat classification complete: checked={checkedCount}, classified={classifiedCount}, unreadable={failedPeekCount}.");
        }

        private static string InferCatalogDirFromAssetPaths(string[] assetNames)
        {
            // Pass 1: Match explicit canonical internal asset paths across ALL assets first
            // (so an animated 3D stage bundle with .anim files is NEVER hijacked as hd/avatar/clips!)
            bool hasPrefab = false;
            bool hasAnim = false;
            bool looksLikeIgnoredImageOrEnemy = false;
            string firstPrefabStem = null;

            for (int i = 0; i < assetNames.Length; i++)
            {
                string a = assetNames[i].ToLowerInvariant();
                if (a.Contains("/hd/avatar/parts/")) return "hd/avatar/parts";
                if (a.Contains("/hd/avatar/clips/")) return "hd/avatar/clips";
                if (a.Contains("/hd/avatar/dynamiceffect/")) return "hd/avatar/dynamiceffect";
                if (a.Contains("/hd/home/dresser/")) return "hd/home/dresser";
                if (a.Contains("/hd/home/stage/")) return "hd/home/stage";
                if (a.Contains("/hd/photo/stage/")) return "hd/photo/stage";
                if (a.Contains("/hd/home/bg/")) return "hd/home/bg";
                if (a.Contains("/hd/home/gimmick/")) return "hd/home/gimmick";
                if (a.Contains("/hd/home/loginbonus/")) return "hd/home/loginbonus";
                if (a.Contains("/hd/invasion/stage/")) return "hd/invasion/stage";
                if (a.Contains("/hd/stage/")) return "hd/stage";
                if (a.Contains("/hd/gacha/")) return "hd/gacha";
                if (a.Contains("/hd/quest/qmap/")) return "hd/quest/qmap";
                if (a.Contains("/hd/quest/frontierbg/")) return "hd/quest/frontierbg";
                if (a.Contains("/hd/enigma/bg/")) return "hd/enigma/bg";
                if (a.Contains("/hd/gpup/")) return "hd/gpup";
                if (a.Contains("/hd/subgame/")) return "hd/subgame";
                if (a.Contains("/hd/cutdemo/")) return "hd/cutdemo";
                if (a.Contains("/hd/effect/")) return "hd/effect";

                if (a.Contains("/hd/image/") || a.Contains("/hd/enemy/") || a.Contains("/hd/sound/"))
                    looksLikeIgnoredImageOrEnemy = true;

                if (a.EndsWith(".prefab", StringComparison.Ordinal))
                {
                    hasPrefab = true;
                    if (firstPrefabStem == null)
                        firstPrefabStem = Path.GetFileNameWithoutExtension(a);
                }
                else if (a.EndsWith(".anim", StringComparison.Ordinal))
                {
                    hasAnim = true;
                }
            }

            if (looksLikeIgnoredImageOrEnemy)
                return string.Empty;

            // Pass 2: Infer by prefab naming convention (supports custom/repacked folders!)
            if (hasPrefab && !string.IsNullOrEmpty(firstPrefabStem))
            {
                if (ClassifyPrefix(firstPrefabStem) != PartCategory.Other)
                    return "hd/avatar/parts";
                if (firstPrefabStem.StartsWith("dstg", StringComparison.Ordinal)) return "hd/home/dresser";
                if (firstPrefabStem.StartsWith("hstg", StringComparison.Ordinal)) return "hd/home/stage";
                if (firstPrefabStem.StartsWith("bg1_", StringComparison.Ordinal)) return "hd/home/bg";
                if (firstPrefabStem.StartsWith("stg0_", StringComparison.Ordinal) || firstPrefabStem.StartsWith("stg1_", StringComparison.Ordinal)) return "hd/stage";
                if (firstPrefabStem.StartsWith("gch_", StringComparison.Ordinal) || firstPrefabStem.StartsWith("cut_gacha", StringComparison.Ordinal)) return "hd/gacha";
                if (firstPrefabStem.StartsWith("qmap", StringComparison.Ordinal)) return "hd/quest/qmap";
                if (firstPrefabStem.StartsWith("gpup", StringComparison.Ordinal)) return "hd/gpup";
                if (firstPrefabStem.StartsWith("hgim", StringComparison.Ordinal)) return "hd/home/gimmick";
                if (firstPrefabStem.StartsWith("eff_", StringComparison.Ordinal) || firstPrefabStem.StartsWith("deff", StringComparison.Ordinal)) return "hd/effect";
                // Any other standalone 3D scene prefab in a custom folder
                return "hd/home/stage";
            }

            // Only classify as clips if the bundle has animations and NO stage/model prefab
            if (hasAnim)
                return "hd/avatar/clips";

            return string.Empty;
        }

        private void IndexLocalBgmTracks(AssetBundleManager bundles, MasterNameBank bank)
        {
            BgmTracks.Clear();
            if (bundles == null || bundles.DiscoveredBgmFiles == null || bundles.DiscoveredBgmFiles.Count == 0)
                return;

            try
            {
                string normRoot = Path.GetFullPath(bundles.AssetDir ?? string.Empty).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                var seenStems = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (string fullPath in bundles.DiscoveredBgmFiles)
                {
                    string stem = Path.GetFileNameWithoutExtension(fullPath);
                    if (string.IsNullOrEmpty(stem) || !seenStems.Add(stem)) continue;

                    string storedPath = fullPath;
                    if (!string.IsNullOrEmpty(normRoot) && fullPath.StartsWith(normRoot, StringComparison.OrdinalIgnoreCase) &&
                        fullPath.Length > normRoot.Length + 1)
                    {
                        storedPath = fullPath.Substring(normRoot.Length + 1);
                    }

                    string bgmId = stem;
                    string title = stem;
                    if (bank != null && bank.BgmMetaByFile.TryGetValue(stem, out var meta))
                    {
                        if (!string.IsNullOrEmpty(meta.bgmId)) bgmId = meta.bgmId;
                        if (!string.IsNullOrEmpty(meta.title)) title = meta.title;
                    }

                    string display = string.Equals(title, stem, StringComparison.OrdinalIgnoreCase)
                        ? stem
                        : $"{title} ({stem})";

                    BgmTracks.Add(new IndexedBgmTrack
                    {
                        bgmId = bgmId,
                        fileName = stem,
                        cpkFile = storedPath,
                        displayName = display
                    });
                }

                // Natural sort with bgm01 (Home), bgm02 (Hangar), bgm03 (Lounge) at the very top
                BgmTracks.Sort((a, b) =>
                {
                    int pa = GetBgmSortPriority(a.fileName);
                    int pb = GetBgmSortPriority(b.fileName);
                    if (pa != pb) return pa.CompareTo(pb);
                    return string.Compare(a.fileName, b.fileName, StringComparison.OrdinalIgnoreCase);
                });
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[AgaViewer] Could not scan BGM CPK files: {ex.Message}");
            }
        }

        private static int GetBgmSortPriority(string stem)
        {
            if (string.Equals(stem, "bgm01", StringComparison.OrdinalIgnoreCase)) return 0;
            if (string.Equals(stem, "bgm02", StringComparison.OrdinalIgnoreCase)) return 1;
            if (string.Equals(stem, "bgm03", StringComparison.OrdinalIgnoreCase)) return 2;
            // Numeric bgmXX before bgmXXX and named tracks
            if (stem != null && stem.StartsWith("bgm", StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(stem.Substring(3), out int num))
                return 10 + num;
            return 100000;
        }

        private static void ResolveNonBodyPartMeta(
            string fileStem,
            PartCategory cat,
            bool isOpt,
            MasterNameBank bank,
            ref string itemName,
            ref string actressNum,
            ref string actressName,
            ref string subTag)
        {
            if (bank.ModelMeta.TryGetValue(fileStem, out var exact))
            {
                itemName = exact.itemName;
                if (!string.IsNullOrEmpty(exact.actressNum)) actressNum = exact.actressNum;
                if (!string.IsNullOrEmpty(exact.actressName)) actressName = exact.actressName;
                subTag = exact.subTag;
                if (!string.IsNullOrEmpty(itemName) || cat != PartCategory.Accessory)
                    return;
            }

            // Optional sub-parts (arm1_003_01_opt -> arm1_003_01_001) or SP sub-parts (spa1_014_70_05 -> spa1_014_70)
            string[] segs = fileStem.Split('_');
            if (isOpt && segs.Length >= 3)
            {
                string base001 = $"{segs[0]}_{segs[1]}_{segs[2]}_001";
                if (bank.ModelMeta.TryGetValue(base001, out var baseMeta))
                {
                    itemName = baseMeta.itemName;
                    if (!string.IsNullOrEmpty(baseMeta.actressNum)) actressNum = baseMeta.actressNum;
                    if (!string.IsNullOrEmpty(baseMeta.actressName)) actressName = baseMeta.actressName;
                    subTag = "Sub-Part";
                    return;
                }
            }
            if (segs.Length >= 3)
            {
                string prefix3 = $"{segs[0]}_{segs[1]}_{segs[2]}";
                if (bank.ModelMeta.TryGetValue(prefix3, out var p3))
                {
                    itemName = p3.itemName;
                    if (!string.IsNullOrEmpty(p3.actressNum)) actressNum = p3.actressNum;
                    if (!string.IsNullOrEmpty(p3.actressName)) actressName = p3.actressName;
                    subTag = segs.Length > 3 ? $"Part #{segs[3]}" : p3.subTag;
                    return;
                }
            }

            // Built-in default base frames
            if (fileStem.Equals("arm0_000_00_001", StringComparison.OrdinalIgnoreCase))
            {
                itemName = "標準素体フレーム / Default Top Frame";
                return;
            }
            if (fileStem.Equals("leg0_000_00_001", StringComparison.OrdinalIgnoreCase))
            {
                itemName = "標準素体フレーム / Default Bottom Frame";
                return;
            }

            // Accessories: direct lookup in accessory_message & accessory_message2 by suffix (e.g. acs1_1170_01 -> 1170_01)
            if (cat == PartCategory.Accessory && fileStem.Length > 5)
            {
                string sfx = fileStem.Substring(5);
                if (bank.AccessoryMsgByKey.TryGetValue(sfx, out string acsJp))
                {
                    itemName = acsJp;
                    return;
                }
                if (segs.Length >= 3 && bank.AccessoryMsgByKey.TryGetValue($"{segs[1]}_01", out string acsVarJp))
                {
                    itemName = $"{acsVarJp} (Var #{segs[2]})";
                    return;
                }
            }

            // Hair & Face: label default vs costume-tied variant
            if (cat == PartCategory.Hair)
            {
                string varNum = segs.Length >= 3 ? segs[2] : "01";
                if (bank.HairVariantName.TryGetValue(fileStem, out string cosName))
                    itemName = $"{cosName} Hair #{varNum}";
                else
                    itemName = varNum == "01" ? "Default Hair #01" : $"Hair Style #{varNum}";
                return;
            }
            if (cat == PartCategory.Face)
            {
                string varNum = segs.Length >= 3 ? segs[2] : "01";
                if (bank.FaceVariantName.TryGetValue(fileStem, out string cosName))
                    itemName = $"{cosName} Face #{varNum}";
                else
                    itemName = varNum == "01" ? "Default Face #01" : $"Face Style #{varNum}";
                return;
            }
            if (cat == PartCategory.Vernier)
            {
                string varNum = segs.Length >= 3 ? segs[2] : "01";
                itemName = $"Vernier Thruster #{varNum}";
                return;
            }
            if (cat == PartCategory.SpGear)
            {
                string varNum = segs.Length >= 3 ? segs[2] : "01";
                itemName = $"SP Gear #{varNum}";
                return;
            }
        }

        private static string FormatPartDisplayName(
            string fileStem,
            PartCategory cat,
            bool isOpt,
            string actressName,
            string itemName,
            string subTag,
            bool isUnimplemented = false)
        {
            string tag = string.Empty;
            if (!string.IsNullOrEmpty(subTag))
                tag = $" [{subTag}]";
            else if (isOpt)
                tag = " [Sub-Part]";

            string unimpPrefix = isUnimplemented ? "[Unimplemented] " : string.Empty;

            if (!string.IsNullOrEmpty(actressName) && !string.IsNullOrEmpty(itemName))
                return $"{actressName} — {unimpPrefix}{itemName}{tag} ({fileStem})";
            if (!string.IsNullOrEmpty(itemName))
                return $"{unimpPrefix}{itemName}{tag} ({fileStem})";
            if (!string.IsNullOrEmpty(actressName))
                return $"{actressName} — {unimpPrefix}{cat}{tag} ({fileStem})";
            return $"{unimpPrefix}{cat}{tag} ({fileStem})";
        }

        private static string BuildClipPackDisplayName(string parentDir, string[] clipPaths, MasterNameBank bank)
        {
            if (string.IsNullOrEmpty(parentDir))
                return AnimationLabeler.DescribeBundleGroup(parentDir, clipPaths);

            int count = clipPaths.Length;
            Match m;

            // 1. anim_XXX (weapon battle style or SP skill pack)
            m = Regex.Match(parentDir, @"^anim_(\d+)$", RegexOptions.IgnoreCase);
            if (m.Success && int.TryParse(m.Groups[1].Value, out int animNum))
            {
                string kind = animNum >= 600 ? "SP Pack" : "Battle Pack";
                bool looksShot = false, looksMelee = false;
                for (int ci = 0; ci < clipPaths.Length; ci++)
                {
                    string fn = Path.GetFileNameWithoutExtension(clipPaths[ci]);
                    if (fn.StartsWith("anim_a", StringComparison.OrdinalIgnoreCase)) looksShot = true;
                    else if (fn.StartsWith("anim_c", StringComparison.OrdinalIgnoreCase) || fn.StartsWith("anim_d", StringComparison.OrdinalIgnoreCase)) looksMelee = true;
                }
                string inferredType = looksShot && !looksMelee ? "Shot" : (looksMelee && !looksShot ? "Melee" : string.Empty);

                string style = bank.AnimTypeLabel.TryGetValue(animNum, out string lbl) ? lbl : null;
                if (!string.IsNullOrEmpty(style))
                {
                    if (animNum < 600 && !string.IsNullOrEmpty(inferredType) &&
                        !style.StartsWith("Rifle", StringComparison.OrdinalIgnoreCase) &&
                        !style.StartsWith("Bazooka", StringComparison.OrdinalIgnoreCase) &&
                        !style.StartsWith("Dual", StringComparison.OrdinalIgnoreCase) &&
                        !style.StartsWith("Sniper", StringComparison.OrdinalIgnoreCase) &&
                        !style.StartsWith("2H Sword", StringComparison.OrdinalIgnoreCase) &&
                        !style.StartsWith("Two-Handed", StringComparison.OrdinalIgnoreCase) &&
                        !style.StartsWith("Hammer", StringComparison.OrdinalIgnoreCase) &&
                        !style.StartsWith("Lance", StringComparison.OrdinalIgnoreCase) &&
                        !style.StartsWith("1H Blade", StringComparison.OrdinalIgnoreCase) &&
                        !style.StartsWith("One-Handed", StringComparison.OrdinalIgnoreCase) &&
                        !style.StartsWith("CQC", StringComparison.OrdinalIgnoreCase))
                    {
                        style = $"{inferredType} — {style}";
                    }
                    return $"{kind} #{animNum:D3}: {style} ({parentDir}, {count} clips)";
                }
                if (!string.IsNullOrEmpty(inferredType))
                    return $"{kind} #{animNum:D3}: {inferredType} Style ({parentDir}, {count} clips)";
            }

            // 2. skill_anim_arm_XXX / skill_anim_leg_XXX (Top/Bottom Gear Active Skills)
            m = Regex.Match(parentDir, @"^skill_anim_(arm|leg)_(\d+)$", RegexOptions.IgnoreCase);
            if (m.Success)
            {
                bool isArm = m.Groups[1].Value.Equals("arm", StringComparison.OrdinalIgnoreCase);
                string num = m.Groups[2].Value;
                string slotLabel = isArm ? "Top Gear Skill" : "Btm Gear Skill";
                string modelKey = (isArm ? "arm1_" : "leg1_") + num;
                if (bank.ModelPrefixMeta.TryGetValue(modelKey, out var gm))
                {
                    string who = !string.IsNullOrEmpty(gm.actressName) ? $"{gm.actressName} — {gm.itemName}" : gm.itemName;
                    return $"{slotLabel}: {who} ({parentDir}, {count} clips)";
                }
                return $"{slotLabel} #{num} ({parentDir}, {count} clips)";
            }

            // 3. skill_anim_XXX (Actress SP / Active Skill)
            m = Regex.Match(parentDir, @"^skill_anim_(\d+)$", RegexOptions.IgnoreCase);
            if (m.Success)
            {
                string num = m.Groups[1].Value;
                string who = bank.ActressByNum.TryGetValue(num, out string an) ? an : $"Actress #{num}";
                return $"SP Skill: {who} ({parentDir}, {count} clips)";
            }

            // 4. spcombo_melee_XXX / spcombo_shot_XXX
            m = Regex.Match(parentDir, @"^spcombo_(melee|shot)_(\d+)$", RegexOptions.IgnoreCase);
            if (m.Success)
            {
                string mode = m.Groups[1].Value.Equals("melee", StringComparison.OrdinalIgnoreCase) ? "SP Melee Combo" : "SP Shot Combo";
                string num = m.Groups[2].Value;
                string who = bank.ActressByNum.TryGetValue(num, out string an) ? an : $"Actress #{num}";
                return $"{mode}: {who} ({parentDir}, {count} clips)";
            }

            // 5. hanger_special_XXX
            m = Regex.Match(parentDir, @"^hanger_special_(\d+)$", RegexOptions.IgnoreCase);
            if (m.Success)
            {
                string num = m.Groups[1].Value;
                string who = bank.ActressByNum.TryGetValue(num, out string an) ? an : $"Actress #{num}";
                return $"Hangar Special: {who} ({parentDir}, {count} clips)";
            }

            // 6. interlockcombat_XXX
            m = Regex.Match(parentDir, @"^interlockcombat_(\d+)$", RegexOptions.IgnoreCase);
            if (m.Success)
            {
                string num = m.Groups[1].Value;
                string who = bank.ActressByNum.TryGetValue(num, out string an) ? an : $"Actress #{num}";
                return $"Interlock Combat: {who} ({parentDir}, {count} clips)";
            }

            return AnimationLabeler.DescribeBundleGroup($"{parentDir} ({count} clips)", clipPaths);
        }

        private static string BuildStageDisplayName(string stem, string dir, StageCategory cat, MasterNameBank bank)
        {
            if (bank.PhotoBgName.TryGetValue(stem, out string photoName))
                return $"[Photo Stage] {photoName} ({stem})";

            if (dir == "hd/home/dresser" || stem.StartsWith("dstg", StringComparison.OrdinalIgnoreCase))
            {
                string timeTag = bank.HomeStageTimeLabel.TryGetValue(stem, out string tl) ? tl : InferTimeSlot(stem);
                return $"[Mirror Room] Dressing Room ({timeTag}) ({stem})";
            }

            if (dir == "hd/photo/stage")
                return $"[Photo Stage] Studio Stage ({stem})";

            if (cat == StageCategory.HomeRoom)
            {
                string timeTag = bank.HomeStageTimeLabel.TryGetValue(stem, out string tl) ? tl : InferTimeSlot(stem);
                string roomName;
                if (stem.StartsWith("hstg1_80009", StringComparison.OrdinalIgnoreCase) ||
                    stem.StartsWith("hstg1_00001", StringComparison.OrdinalIgnoreCase))
                {
                    roomName = "Narukozaka Office";
                }
                else
                {
                    string[] segs = stem.Split('_');
                    string idPart = segs.Length >= 2 ? segs[1] : stem;
                    roomName = idPart.StartsWith("80", StringComparison.Ordinal)
                        ? $"Event / Special Stage #{idPart}"
                        : $"Home Stage #{idPart}";
                }
                return $"[Home Room] {roomName} ({timeTag}) ({stem})";
            }

            if (cat == StageCategory.HomeBg)
            {
                if (dir == "hd/quest/frontierbg")
                    return $"[Sky/BG] Frontier Backdrop ({stem})";
                if (dir == "hd/enigma/bg")
                    return $"[Sky/BG] Enigma Backdrop ({stem})";
                string skyName = DescribeHomeBg(stem, out bool isSkyDome);
                return isSkyDome ? $"[Sky Dome] {skyName} ({stem})" : $"[2D Backdrop] {skyName} ({stem})";
            }

            if (cat == StageCategory.BattleStage)
            {
                if (dir == "hd/invasion/stage")
                    return $"[Invasion Stage] {stem}";
                string arenaName = DescribeBattleStage(stem);
                return $"[Battle Stage] {arenaName} ({stem})";
            }

            if (cat == StageCategory.HangarOrUi && (dir == "hd/gpup" || stem.StartsWith("gpup", StringComparison.OrdinalIgnoreCase)))
                return $"[Hangar] Gear-Up Stage ({stem})";

            if (dir == "hd/home/gimmick" || stem.StartsWith("hgim", StringComparison.OrdinalIgnoreCase))
                return $"[Home Prop] {stem}";

            if (dir == "hd/home/loginbonus" || stem.StartsWith("lgb_", StringComparison.OrdinalIgnoreCase))
                return $"[Login Stage] {stem}";

            if (dir == "hd/subgame" || stem.StartsWith("sgm_", StringComparison.OrdinalIgnoreCase))
                return $"[Subgame Stage] {stem}";

            // Gacha / Quest Map / Accessory stages
            if (dir == "hd/quest/qmap" || stem.StartsWith("qmap", StringComparison.OrdinalIgnoreCase))
            {
                string[] segs = stem.Split('_');
                string sec = segs.Length >= 2 ? segs[1].TrimStart('0') : stem;
                if (string.IsNullOrEmpty(sec)) sec = "0";
                return $"[Quest Map] 3D Tactical Sector Map #{sec} ({stem})";
            }

            Match gachaChr = Regex.Match(stem, @"^cut_gacha_chr_(\d+)(?:_(\d+))?$", RegexOptions.IgnoreCase);
            if (gachaChr.Success)
            {
                string num = gachaChr.Groups[1].Value;
                string varStr = gachaChr.Groups[2].Success ? $" #{gachaChr.Groups[2].Value}" : string.Empty;
                string who = bank.ActressByNum.TryGetValue(num, out string an) ? an : $"Actress #{num}";
                return $"[Gacha] {who} Scout Cut-in{varStr} ({stem})";
            }

            if (stem.Equals("bg_accessory", StringComparison.OrdinalIgnoreCase))
                return $"[Hangar] Accessory Fitting Room ({stem})";
            if (stem.Equals("gch_stage_0001", StringComparison.OrdinalIgnoreCase))
                return $"[Gacha] Costume Boutique Showroom ({stem})";
            if (stem.Equals("gch_stage_0914", StringComparison.OrdinalIgnoreCase))
                return $"[Gacha] Scout Hangar Gate ({stem})";
            if (stem.Equals("gch_stage_0927", StringComparison.OrdinalIgnoreCase))
                return $"[Hangar] Mirror Fitting Studio ({stem})";
            if (stem.StartsWith("gch_stage_", StringComparison.OrdinalIgnoreCase))
                return $"[Gacha] Scout Stage #{stem.Substring(10)} ({stem})";

            return $"[Stage] {stem}";
        }

        private static string InferTimeSlot(string stem)
        {
            if (stem.EndsWith("_01", StringComparison.OrdinalIgnoreCase)) return "Day";
            if (stem.EndsWith("_02", StringComparison.OrdinalIgnoreCase)) return "Evening / Sunset";
            if (stem.EndsWith("_03", StringComparison.OrdinalIgnoreCase)) return "Night";
            return "Standard";
        }

        private static string DescribeHomeBg(string stem, out bool isSkyDome)
        {
            string[] segs = stem.Split('_');
            string id = segs.Length >= 2 ? segs[1] : stem;
            isSkyDome = true;
            switch (id)
            {
                case "001": return "Clear Day Sky (Tokyo Shard)";
                case "002": return "Sunset / Dusk Sky";
                case "003": return "Night Starry Sky";
                case "007": return "Evening Glow Sky";
                case "009": return "Overcast / Cloudy Sky";
                case "022": return "Special Event Sky #022";
                case "027": return "Special Event Sky #027";
                case "036": return "Special Event Sky #036";
                case "998": return "Neutral Backdrop Dome";
                default:
                    isSkyDome = false;
                    return $"2D Backdrop Panel #{id}";
            }
        }

        private static string DescribeBattleStage(string stem)
        {
            string[] segs = stem.Split('_');
            string group = segs.Length >= 2 ? segs[1] : stem;
            string variant = segs.Length >= 3 ? $" Area {segs[2].TrimStart('0')}" : string.Empty;
            if (variant == " Area ") variant = " Area 0";

            string theme;
            switch (group)
            {
                case "002": theme = "Space Sector — Blue/Red Nebula"; break;
                case "003": theme = "Space Ruins — Green Nebula"; break;
                case "005": theme = "Orbital Corridor — Blue/Red Nebula"; break;
                case "006": theme = "Deep Space Debris — Numinous Glow"; break;
                case "007": theme = "Asteroid Planet Field — Numinous Glow"; break;
                case "010": theme = "Orbital Shuttle & Planets"; break;
                case "011": theme = "Shattered Colony Debris"; break;
                case "013": theme = "Daytime Sky Sector (Summer Sky)"; break;
                case "015": theme = "Industrial Plant / Factory Shard"; break;
                case "016": theme = "Space Battleship Sector"; break;
                case "017": theme = "High-Altitude Space Corridor A"; break;
                case "018": theme = "High-Altitude Space Corridor B"; break;
                case "019": theme = "Outer Planet Orbit A"; break;
                case "020": theme = "Outer Planet Orbit B"; break;
                case "021": theme = "Luminous Asteroid Belt A"; break;
                case "022": theme = "Luminous Asteroid Belt B"; break;
                case "023": theme = "Emerald Nebula Ruins A"; break;
                case "024": theme = "Emerald Nebula Ruins B"; break;
                case "025": theme = "Colony Wreckage Sector A"; break;
                case "026": theme = "Colony Wreckage Sector B"; break;
                case "027": theme = "Moonlit Night Sky Sector"; break;
                case "028": theme = "High-Speed Space Zone"; break;
                case "029": theme = "Cyber Grid Arena"; break;
                case "030": theme = "Ocean Horizon — Blue Sky"; break;
                default: theme = $"Battle Sector #{group}"; break;
            }
            return theme + variant;
        }

        private IEnumerator LoadMasterNamesAsync(
            AssetBundleManager bundles,
            MasterNameBank bank,
            Action<string, float> onProgress)
        {
            if (!bundles.Exists(AssetBundleManager.MasterTableBundleFileName))
                yield break;

            onProgress?.Invoke("Loading master tables (Actresses, Costumes, Gears, Weapons, Accessories, Skills)...", 0.06f);
            AssetBundle tableBundle = null;
            yield return bundles.LoadBundleAsync(AssetBundleManager.MasterTableBundleFileName, persistent: false, b => tableBundle = b);
            if (tableBundle == null)
                yield break;

            try
            {
                var actressMsg = LoadTable(tableBundle, "assets/actress_message.json.bytes");
                var actressTbl = LoadTable(tableBundle, "assets/actress.json.bytes");
                var partsMsgTbl = LoadTable(tableBundle, "assets/parts_message.json.bytes");
                var weaponMsgTbl = LoadTable(tableBundle, "assets/weapon_message.json.bytes");
                var acsMsg1Tbl = LoadTable(tableBundle, "assets/accessory_message.json.bytes");
                var acsMsg2Tbl = LoadTable(tableBundle, "assets/accessory_message2.json.bytes");
                var acsBaseTbl = LoadTable(tableBundle, "assets/accessory_base.json.bytes");
                var skillMsgTbl = LoadTable(tableBundle, "assets/skill_message.json.bytes");
                var costumeTbl = LoadTable(tableBundle, "assets/costume_base.json.bytes");
                var avatarPartsTbl = LoadTable(tableBundle, "assets/avatarparts.json.bytes");
                var avatarAttTbl = LoadTable(tableBundle, "assets/avatarattachment.json.bytes");
                var equipBaseTbl = LoadTable(tableBundle, "assets/equipment_base.json.bytes");
                var weaponBaseTbl = LoadTable(tableBundle, "assets/weapon_base.json.bytes");
                var skillActiveTbl = LoadTable(tableBundle, "assets/skillactive.json.bytes");
                var homeStageTbl = LoadTable(tableBundle, "assets/home_stage.json.bytes");
                var photoBgTbl = LoadTable(tableBundle, "assets/photo_background.json.bytes");
                var photoBgMsgTbl = LoadTable(tableBundle, "assets/photo_background_message.json.bytes");

                // 1. Actresses: number ("001") + CRC32("actress_001_001") -> Japanese name, kana reading, romaji & official imageColor
                if (actressTbl != null && actressMsg != null)
                {
                    int colName = actressTbl.GetColumnIndex("name");
                    int colReading = actressTbl.GetColumnIndex("reading");
                    int colRuby = actressTbl.GetColumnIndex("ruby");
                    int colRoma = actressTbl.GetColumnIndex("roma");
                    int colColor = actressTbl.GetColumnIndex("imageColor");
                    int colJp = actressMsg.GetColumnIndex("jp");
                    foreach (string key in actressTbl.RowKeys)
                    {
                        var cells = actressTbl.GetRowCells(key);
                        string msgKey = MsgPackTableReader.ReadCellString(cells, colName);
                        string jp = !string.IsNullOrEmpty(msgKey) ? ReadMsgJp(actressMsg, msgKey, colJp) : string.Empty;
                        if (string.IsNullOrEmpty(jp)) continue;

                        string num = ExtractActressNumber(key);
                        uint hash = MsgPackTableReader.ComputeCrc32(key);
                        bank.ActressByHash[hash] = (num, jp);
                        if (!string.IsNullOrEmpty(num) && !bank.ActressByNum.ContainsKey(num))
                            bank.ActressByNum[num] = jp;

                        if (!string.IsNullOrEmpty(num) && !bank.ActressReadingByNum.ContainsKey(num))
                        {
                            string readKey = MsgPackTableReader.ReadCellString(cells, colReading);
                            string readVal = !string.IsNullOrEmpty(readKey) ? ReadMsgJp(actressMsg, readKey, colJp) : string.Empty;
                            if (string.IsNullOrEmpty(readVal))
                            {
                                string rubyKey = MsgPackTableReader.ReadCellString(cells, colRuby);
                                readVal = !string.IsNullOrEmpty(rubyKey) ? ReadMsgJp(actressMsg, rubyKey, colJp) : string.Empty;
                            }
                            if (!string.IsNullOrEmpty(readVal))
                                bank.ActressReadingByNum[num] = readVal;
                        }

                        if (!string.IsNullOrEmpty(num) && !bank.ActressRomaByNum.ContainsKey(num))
                        {
                            string romaKey = MsgPackTableReader.ReadCellString(cells, colRoma);
                            string romaVal = !string.IsNullOrEmpty(romaKey) ? ReadMsgJp(actressMsg, romaKey, colJp) : string.Empty;
                            if (!string.IsNullOrEmpty(romaVal))
                                bank.ActressRomaByNum[num] = romaVal;
                        }

                        if (!string.IsNullOrEmpty(num) && !bank.ActressColorByNum.ContainsKey(num) &&
                            colColor >= 0 && cells != null && colColor < cells.Length &&
                            TryParseRgbCell(cells[colColor], out Color imgCol))
                        {
                            bank.ActressColorByNum[num] = imgCol;
                        }
                    }
                }

                // 1b. Actress & Part release dates (photo_actress, costume_style, equipment/weapon recipes & color variants)
                var photoActressTbl = LoadTable(tableBundle, "assets/photo_actress.json.bytes");
                if (photoActressTbl != null)
                {
                    int paRelCol = photoActressTbl.GetColumnIndex("releaseDateTime");
                    foreach (string key in photoActressTbl.RowKeys)
                    {
                        if (!key.StartsWith("exactress_", StringComparison.OrdinalIgnoreCase)) continue;
                        string[] segs = key.Split('_');
                        if (segs.Length < 3) continue;
                        string aNum = segs[1];
                        var cells = photoActressTbl.GetRowCells(key);
                        string rawDt = MsgPackTableReader.ReadCellString(cells, paRelCol);
                        if (TryParseGameDate(rawDt, out string ymd, out _))
                        {
                            // Prefer base (_001) debut date, otherwise earliest known variant date
                            if (segs[2] == "001")
                                bank.ActressReleaseDateByNum[aNum] = ymd;
                            else
                                TrySetEarliestDate(bank.ActressReleaseDateByNum, aNum, ymd);
                        }
                    }
                }

                var costumeDateByHash = new Dictionary<uint, string>();
                var costumeStyleTbl = LoadTable(tableBundle, "assets/costume_style.json.bytes");
                if (costumeStyleTbl != null)
                {
                    int csCosCol = costumeStyleTbl.GetColumnIndex("costumeId");
                    int csRelCol = costumeStyleTbl.GetColumnIndex("releaseAt");
                    foreach (string key in costumeStyleTbl.RowKeys)
                    {
                        var cells = costumeStyleTbl.GetRowCells(key);
                        string rawDt = MsgPackTableReader.ReadCellString(cells, csRelCol);
                        if (!TryParseGameDate(rawDt, out string ymd, out _)) continue;
                        uint cosHash = MsgPackTableReader.ReadCellUInt(cells, csCosCol);
                        if (cosHash != 0u)
                            TrySetEarliestDate(costumeDateByHash, cosHash, ymd);
                        else
                        {
                            string cosStr = MsgPackTableReader.ReadCellString(cells, csCosCol);
                            if (!string.IsNullOrEmpty(cosStr))
                                TrySetEarliestDate(bank.PartReleaseDateByModel, cosStr, ymd);
                        }
                    }
                }

                var equipDateByHash = new Dictionary<uint, string>();
                CollectRecipeDatesByHash(LoadTable(tableBundle, "assets/equipment_recipe.json.bytes"), "remodelId", "startAt", equipDateByHash);
                CollectRecipeDatesByHash(LoadTable(tableBundle, "assets/equipment_recipe_change_attribute.json.bytes"), "remodelId", "startAt", equipDateByHash);
                CollectRecipeDatesByHash(LoadTable(tableBundle, "assets/equip_gear_color.json.bytes"), "overridePartsId", "releaseFrom", equipDateByHash);

                var weaponDateByHash = new Dictionary<uint, string>();
                CollectRecipeDatesByHash(LoadTable(tableBundle, "assets/weapon_recipe.json.bytes"), "remodelId", "startAt", weaponDateByHash);
                CollectRecipeDatesByHash(LoadTable(tableBundle, "assets/weapon_recipe_change_attribute.json.bytes"), "remodelId", "startAt", weaponDateByHash);
                CollectRecipeDatesByHash(LoadTable(tableBundle, "assets/weapon_gear_color.json.bytes"), "weaponId", "releaseFrom", weaponDateByHash);
                CollectRecipeDatesByHash(LoadTable(tableBundle, "assets/weapon_gear_color.json.bytes"), "overrideAttachId", "releaseFrom", weaponDateByHash);

                // 2. Costumes (chr1_*) + reverse variant names for non-default Hair & Face
                if (costumeTbl != null)
                {
                    int cName = costumeTbl.GetColumnIndex("name");
                    int cHair = costumeTbl.GetColumnIndex("hairId");
                    int cFace = costumeTbl.GetColumnIndex("faceId");
                    int cAct = costumeTbl.GetColumnIndex("actressId");
                    int cPartsJp = partsMsgTbl != null ? partsMsgTbl.GetColumnIndex("jp") : -1;

                    foreach (string key in costumeTbl.RowKeys)
                    {
                        var cells = costumeTbl.GetRowCells(key);
                        string nameKey = MsgPackTableReader.ReadCellString(cells, cName);
                        string jpName = (partsMsgTbl != null && !string.IsNullOrEmpty(nameKey))
                            ? ReadMsgJp(partsMsgTbl, nameKey, cPartsJp)
                            : string.Empty;
                        string hairId = MsgPackTableReader.ReadCellString(cells, cHair);
                        string faceId = MsgPackTableReader.ReadCellString(cells, cFace);
                        string actressId = MsgPackTableReader.ReadCellString(cells, cAct);
                        string actressNum = ExtractActressNumber(actressId);

                        bank.CostumeMeta[key] = (jpName, faceId, hairId, actressNum);

                        if (costumeDateByHash.TryGetValue(MsgPackTableReader.ComputeCrc32(key), out string cosDate))
                            TrySetEarliestDate(bank.PartReleaseDateByModel, key, cosDate);

                        if (!string.IsNullOrEmpty(jpName))
                        {
                            if (!string.IsNullOrEmpty(hairId) && !hairId.EndsWith("_01", StringComparison.OrdinalIgnoreCase) && !bank.HairVariantName.ContainsKey(hairId))
                                bank.HairVariantName[hairId] = jpName;
                            if (!string.IsNullOrEmpty(faceId) && !faceId.EndsWith("_01", StringComparison.OrdinalIgnoreCase) && !bank.FaceVariantName.ContainsKey(faceId))
                                bank.FaceVariantName[faceId] = jpName;
                        }
                    }
                }

                // 3. Top & Bottom Gears (arm1_* / leg1_*): avatarparts -> equipment_base -> parts_message
                if (avatarPartsTbl != null && equipBaseTbl != null && partsMsgTbl != null)
                {
                    int apModel = avatarPartsTbl.GetColumnIndex("modelName");
                    int ebName = equipBaseTbl.GetColumnIndex("name");
                    int ebAct = equipBaseTbl.GetColumnIndex("actressId");
                    int pmJp = partsMsgTbl.GetColumnIndex("jp");

                    foreach (string key in avatarPartsTbl.RowKeys)
                    {
                        if (!key.StartsWith("ea_", StringComparison.OrdinalIgnoreCase) &&
                            !key.StartsWith("el_", StringComparison.OrdinalIgnoreCase))
                            continue;

                        var apCells = avatarPartsTbl.GetRowCells(key);
                        string modelName = MsgPackTableReader.ReadCellString(apCells, apModel);
                        if (string.IsNullOrEmpty(modelName) || bank.ModelMeta.ContainsKey(modelName))
                            continue;

                        var ebCells = equipBaseTbl.GetRowCells(key);
                        if (ebCells == null) continue;

                        string nameKey = MsgPackTableReader.ReadCellString(ebCells, ebName);
                        string jpName = !string.IsNullOrEmpty(nameKey) ? ReadMsgJp(partsMsgTbl, nameKey, pmJp) : string.Empty;
                        if (string.IsNullOrEmpty(jpName)) continue;

                        uint actHash = MsgPackTableReader.ReadCellUInt(ebCells, ebAct);
                        string actNum = string.Empty, actName = string.Empty;
                        if (actHash != 0 && bank.ActressByHash.TryGetValue(actHash, out var ah))
                        {
                            actNum = ah.num;
                            actName = ah.name;
                        }

                        bank.ModelMeta[modelName] = (jpName, actNum, actName, string.Empty);

                        if (equipDateByHash.TryGetValue(MsgPackTableReader.ComputeCrc32(key), out string eqDate))
                            TrySetEarliestDate(bank.PartReleaseDateByModel, modelName, eqDate);

                        // Store 2-segment prefix (e.g. arm1_093 -> gear name) for skill_anim_arm_093 labeling
                        string[] segs = modelName.Split('_');
                        if (segs.Length >= 2)
                        {
                            string p2 = $"{segs[0]}_{segs[1]}";
                            if (!bank.ModelPrefixMeta.ContainsKey(p2))
                                bank.ModelPrefixMeta[p2] = (jpName, actName);
                        }
                    }
                }

                // 4. Avatar attachments lookup (attachmentId -> modelName, animationType)
                var attToModel = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                var animTypeFirstAtt = new Dictionary<int, (string attId, string categoryType)>();
                if (avatarAttTbl != null)
                {
                    int aaModel = avatarAttTbl.GetColumnIndex("modelName");
                    int aaAnim = avatarAttTbl.GetColumnIndex("animationType");
                    int aaCat = avatarAttTbl.GetColumnIndex("categoryType");
                    int saName = skillActiveTbl != null ? skillActiveTbl.GetColumnIndex("name") : -1;
                    int smJp = skillMsgTbl != null ? skillMsgTbl.GetColumnIndex("jp") : -1;

                    foreach (string key in avatarAttTbl.RowKeys)
                    {
                        var cells = avatarAttTbl.GetRowCells(key);
                        string modelName = MsgPackTableReader.ReadCellString(cells, aaModel);
                        if (!string.IsNullOrEmpty(modelName))
                            attToModel[key] = modelName;

                        int animType = MsgPackTableReader.ReadCellInt(cells, aaAnim, -1);
                        string catType = MsgPackTableReader.ReadCellString(cells, aaCat);
                        if (animType > 0 && !key.StartsWith("test_", StringComparison.OrdinalIgnoreCase))
                        {
                            // Prefer real weapon or spSkill attachment over dummy entries
                            if (!animTypeFirstAtt.ContainsKey(animType) ||
                                (animTypeFirstAtt[animType].categoryType == "spSkill" && catType != "spSkill"))
                            {
                                animTypeFirstAtt[animType] = (key, catType);
                            }
                        }

                        // SP Gear (spa1_*) from spSkill_* rows
                        if (key.StartsWith("spSkill", StringComparison.OrdinalIgnoreCase) &&
                            !string.IsNullOrEmpty(modelName) &&
                            !bank.ModelMeta.ContainsKey(modelName) &&
                            skillActiveTbl != null && skillMsgTbl != null)
                        {
                            var saCells = skillActiveTbl.GetRowCells(key);
                            if (saCells != null)
                            {
                                string nk = MsgPackTableReader.ReadCellString(saCells, saName);
                                string jp = !string.IsNullOrEmpty(nk) ? ReadMsgJp(skillMsgTbl, nk, smJp) : string.Empty;
                                if (!string.IsNullOrEmpty(jp))
                                    bank.ModelMeta[modelName] = (jp, string.Empty, string.Empty, "SP");
                            }
                        }
                    }
                }

                // 5. Shot & Melee Weapons (shw1_* / fiw1_*): weapon_base -> weapon_message
                var weaponInfoByAtt = new Dictionary<string, (string jp, string subtype, string actName)>(StringComparer.OrdinalIgnoreCase);
                if (weaponBaseTbl != null && weaponMsgTbl != null)
                {
                    int wbAtt = weaponBaseTbl.GetColumnIndex("attachmentId");
                    int wbName = weaponBaseTbl.GetColumnIndex("name");
                    int wbCat = weaponBaseTbl.GetColumnIndex("category");
                    int wbType = weaponBaseTbl.GetColumnIndex("type");
                    int wbAct = weaponBaseTbl.GetColumnIndex("actressId");
                    int wmJp = weaponMsgTbl.GetColumnIndex("jp");

                    foreach (string key in weaponBaseTbl.RowKeys)
                    {
                        var cells = weaponBaseTbl.GetRowCells(key);
                        string attId = MsgPackTableReader.ReadCellString(cells, wbAtt);
                        if (string.IsNullOrEmpty(attId)) continue;

                        string nameKey = MsgPackTableReader.ReadCellString(cells, wbName);
                        string jpName = !string.IsNullOrEmpty(nameKey) ? ReadMsgJp(weaponMsgTbl, nameKey, wmJp) : string.Empty;
                        if (string.IsNullOrEmpty(jpName)) continue;

                        int wCat = MsgPackTableReader.ReadCellInt(cells, wbCat);
                        int wType = MsgPackTableReader.ReadCellInt(cells, wbType);
                        string subtype = DescribeWeaponSubtype(wCat, wType);

                        uint actHash = MsgPackTableReader.ReadCellUInt(cells, wbAct);
                        string actNum = string.Empty, actName = string.Empty;
                        if (actHash != 0 && bank.ActressByHash.TryGetValue(actHash, out var ah))
                        {
                            actNum = ah.num;
                            actName = ah.name;
                        }

                        if (!weaponInfoByAtt.ContainsKey(attId))
                            weaponInfoByAtt[attId] = (jpName, subtype, actName);

                        string modelName = attToModel.TryGetValue(attId, out string mn) ? mn : attId;
                        if (!bank.ModelMeta.ContainsKey(modelName))
                            bank.ModelMeta[modelName] = (jpName, actNum, actName, subtype);

                        if (weaponDateByHash.TryGetValue(MsgPackTableReader.ComputeCrc32(key), out string wDate))
                            TrySetEarliestDate(bank.PartReleaseDateByModel, modelName, wDate);
                        else if (weaponDateByHash.TryGetValue(MsgPackTableReader.ComputeCrc32(attId), out string waDate))
                            TrySetEarliestDate(bank.PartReleaseDateByModel, modelName, waDate);
                    }
                }

                // 6. Populate AnimTypeLabels for Battle/SP Packs (anim_001..anim_9xx)
                SeedStandardAnimTypeLabels(bank.AnimTypeLabel);
                int skNameCol = skillActiveTbl != null ? skillActiveTbl.GetColumnIndex("name") : -1;
                int skJpCol = skillMsgTbl != null ? skillMsgTbl.GetColumnIndex("jp") : -1;
                foreach (var kv in animTypeFirstAtt)
                {
                    if (bank.AnimTypeLabel.ContainsKey(kv.Key))
                        continue;

                    string attId = kv.Value.attId;
                    if (weaponInfoByAtt.TryGetValue(attId, out var wi))
                    {
                        string prefix = !string.IsNullOrEmpty(wi.subtype) ? wi.subtype + " — " : string.Empty;
                        bank.AnimTypeLabel[kv.Key] = !string.IsNullOrEmpty(wi.actName)
                            ? $"{prefix}{wi.jp} ({wi.actName})"
                            : $"{prefix}{wi.jp}";
                    }
                    else if (attId.StartsWith("spSkill", StringComparison.OrdinalIgnoreCase))
                    {
                        string num = ExtractActressNumber(attId);
                        string actName = !string.IsNullOrEmpty(num) && bank.ActressByNum.TryGetValue(num, out string an) ? an : string.Empty;
                        string skJp = string.Empty;
                        if (skillActiveTbl != null && skillMsgTbl != null)
                        {
                            var sc = skillActiveTbl.GetRowCells(attId);
                            string nk = MsgPackTableReader.ReadCellString(sc, skNameCol);
                            if (!string.IsNullOrEmpty(nk)) skJp = ReadMsgJp(skillMsgTbl, nk, skJpCol);
                        }
                        if (!string.IsNullOrEmpty(actName) && !string.IsNullOrEmpty(skJp))
                            bank.AnimTypeLabel[kv.Key] = $"{actName} — {skJp}";
                        else if (!string.IsNullOrEmpty(actName))
                            bank.AnimTypeLabel[kv.Key] = $"{actName} SP Skill";
                        else if (!string.IsNullOrEmpty(skJp))
                            bank.AnimTypeLabel[kv.Key] = skJp;
                    }
                }

                // 7. Accessories message index (ACSRY_MSG_NAME_XXX_YY -> jp) + Actress ownership from accessory_base.json.bytes
                IndexAccessoryMessageTable(acsMsg1Tbl, "ACSRY_MSG_NAME_", bank.AccessoryMsgByKey);
                IndexAccessoryMessageTable(acsMsg2Tbl, "ACSRY_MSG2_NAME_", bank.AccessoryMsgByKey);

                if (acsBaseTbl != null)
                {
                    int abAtt = acsBaseTbl.GetColumnIndex("attachmentId");
                    int abAct = acsBaseTbl.GetColumnIndex("actressId");
                    int abName = acsBaseTbl.GetColumnIndex("name");
                    int abDef = acsBaseTbl.GetColumnIndex("isDefault");
                    int am1Jp = acsMsg1Tbl != null ? acsMsg1Tbl.GetColumnIndex("jp") : -1;
                    int am2Jp = acsMsg2Tbl != null ? acsMsg2Tbl.GetColumnIndex("jp") : -1;

                    var acsActressSets = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
                    var acsDefaultOwner = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    var acsFirstName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

                    foreach (string key in acsBaseTbl.RowKeys)
                    {
                        var cells = acsBaseTbl.GetRowCells(key);
                        string attId = MsgPackTableReader.ReadCellString(cells, abAtt);
                        string modelName = (!string.IsNullOrEmpty(attId) && attToModel.TryGetValue(attId, out string mn))
                            ? mn
                            : string.Empty;

                        if (string.IsNullOrEmpty(modelName))
                        {
                            // Fallback: accessory_XXX_YY(_NNN) -> acs1_XXX_YY
                            string[] ks = key.Split('_');
                            if (ks.Length >= 3 && ks[0].Equals("accessory", StringComparison.OrdinalIgnoreCase))
                                modelName = $"acs1_{ks[1]}_{ks[2]}";
                        }
                        if (string.IsNullOrEmpty(modelName))
                            continue;

                        // Resolve actress owner (supports string "actress_052_001", uint CRC32 hash, or key suffix)
                        string actNum = string.Empty;
                        string actStr = MsgPackTableReader.ReadCellString(cells, abAct);
                        if (!string.IsNullOrEmpty(actStr))
                        {
                            actNum = ExtractActressNumber(actStr);
                        }
                        else
                        {
                            uint actHash = MsgPackTableReader.ReadCellUInt(cells, abAct);
                            if (actHash != 0 && bank.ActressByHash.TryGetValue(actHash, out var ah))
                                actNum = ah.num;
                        }
                        if (string.IsNullOrEmpty(actNum))
                        {
                            string[] ks = key.Split('_');
                            if (ks.Length >= 4 && ks[3].Length == 3 && bank.ActressByNum.ContainsKey(ks[3]))
                                actNum = ks[3];
                        }

                        if (!acsActressSets.TryGetValue(modelName, out var set))
                        {
                            set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                            acsActressSets[modelName] = set;
                        }
                        if (!string.IsNullOrEmpty(actNum) && bank.ActressByNum.ContainsKey(actNum))
                        {
                            set.Add(actNum);
                            int isDef = MsgPackTableReader.ReadCellInt(cells, abDef);
                            if (isDef != 0 && !acsDefaultOwner.ContainsKey(modelName))
                                acsDefaultOwner[modelName] = actNum;
                        }

                        if (!acsFirstName.ContainsKey(modelName))
                        {
                            string nk = MsgPackTableReader.ReadCellString(cells, abName);
                            string jp = string.Empty;
                            if (!string.IsNullOrEmpty(nk))
                            {
                                if (acsMsg1Tbl != null) jp = ReadMsgJp(acsMsg1Tbl, nk, am1Jp);
                                if (string.IsNullOrEmpty(jp) && acsMsg2Tbl != null) jp = ReadMsgJp(acsMsg2Tbl, nk, am2Jp);
                            }
                            if (!string.IsNullOrEmpty(jp))
                                acsFirstName[modelName] = jp;
                        }
                    }

                    foreach (var kv in acsActressSets)
                    {
                        string modelName = kv.Key;
                        if (bank.ModelMeta.ContainsKey(modelName)) continue;
                        var owners = kv.Value;

                        string chosenActNum = string.Empty;
                        if (owners.Count == 1)
                        {
                            foreach (string only in owners) chosenActNum = only;
                        }
                        else if (acsDefaultOwner.TryGetValue(modelName, out string defOwner) && owners.Count <= 2)
                        {
                            chosenActNum = defOwner;
                        }

                        string chosenActName = (!string.IsNullOrEmpty(chosenActNum) && bank.ActressByNum.TryGetValue(chosenActNum, out string an))
                            ? an
                            : string.Empty;
                        acsFirstName.TryGetValue(modelName, out string jpName);

                        if (!string.IsNullOrEmpty(chosenActNum) || !string.IsNullOrEmpty(jpName))
                            bank.ModelMeta[modelName] = (jpName ?? string.Empty, chosenActNum, chosenActName, string.Empty);
                    }
                }

                // 8. Home stage time slots & Photo backgrounds
                if (homeStageTbl != null)
                {
                    int t0 = homeStageTbl.GetColumnIndex("timeSlot0Model");
                    int t1 = homeStageTbl.GetColumnIndex("timeSlot1Model");
                    int t2 = homeStageTbl.GetColumnIndex("timeSlot2Model");
                    int t3 = homeStageTbl.GetColumnIndex("timeSlot3Model");
                    foreach (string key in homeStageTbl.RowKeys)
                    {
                        var cells = homeStageTbl.GetRowCells(key);
                        string m0 = MsgPackTableReader.ReadCellString(cells, t0);
                        string m1 = MsgPackTableReader.ReadCellString(cells, t1);
                        string m2 = MsgPackTableReader.ReadCellString(cells, t2);
                        string m3 = MsgPackTableReader.ReadCellString(cells, t3);
                        if (!string.IsNullOrEmpty(m0)) bank.HomeStageTimeLabel[m0] = "Day";
                        if (!string.IsNullOrEmpty(m1)) bank.HomeStageTimeLabel[m1] = "Evening / Night";
                        if (!string.IsNullOrEmpty(m2)) bank.HomeStageTimeLabel[m2] = "Late Night";
                        if (!string.IsNullOrEmpty(m3)) bank.HomeStageTimeLabel[m3] = "Special Time";
                    }
                }
                if (photoBgTbl != null && photoBgMsgTbl != null)
                {
                    int pPrefab = photoBgTbl.GetColumnIndex("prefabName");
                    int pName = photoBgTbl.GetColumnIndex("name");
                    int pJp = photoBgMsgTbl.GetColumnIndex("jp");
                    foreach (string key in photoBgTbl.RowKeys)
                    {
                        var cells = photoBgTbl.GetRowCells(key);
                        string prefab = MsgPackTableReader.ReadCellString(cells, pPrefab);
                        string nk = MsgPackTableReader.ReadCellString(cells, pName);
                        if (string.IsNullOrEmpty(prefab) || string.IsNullOrEmpty(nk)) continue;
                        string jp = ReadMsgJp(photoBgMsgTbl, nk, pJp);
                        if (string.IsNullOrEmpty(jp) && nk.Length > 3 && nk[nk.Length - 3] == '_')
                            jp = ReadMsgJp(photoBgMsgTbl, nk.Substring(0, nk.Length - 3), pJp);
                        if (!string.IsNullOrEmpty(jp))
                            bank.PhotoBgName[prefab] = jp;
                    }
                }

                // 9. Per-Actress Default Home Pose (ex_actress.motionSetting -> chara_state_setting2.n01)
                var exActressTbl = LoadTable(tableBundle, "assets/ex_actress.json.bytes");
                var stateTbl = LoadTable(tableBundle, "assets/chara_state_setting2.json.bytes");
                if (exActressTbl != null && stateTbl != null)
                {
                    int exMotionCol = exActressTbl.GetColumnIndex("motionSetting");
                    int stN01Col = stateTbl.GetColumnIndex("n01");
                    foreach (string key in exActressTbl.RowKeys)
                    {
                        if (!key.StartsWith("exactress_", StringComparison.OrdinalIgnoreCase)) continue;
                        string[] segs = key.Split('_');
                        if (segs.Length < 3 || segs[2] != "001") continue;
                        string aNum = segs[1];
                        if (bank.ActressHomeN01Variant.ContainsKey(aNum)) continue;
                        var cells = exActressTbl.GetRowCells(key);
                        uint motionHash = MsgPackTableReader.ReadCellUInt(cells, exMotionCol);
                        if (motionHash == 0u) continue;
                        var stCells = stateTbl.GetRowCellsByHash(motionHash);
                        string n01Var = MsgPackTableReader.ReadCellString(stCells, stN01Col);
                        if (!string.IsNullOrEmpty(n01Var) && n01Var != "999")
                            bank.ActressHomeN01Variant[aNum] = n01Var;
                    }
                }

                // 10. Official BGM Track Titles (music + music_message)
                var musicTbl = LoadTable(tableBundle, "assets/music.json.bytes");
                var musicMsgTbl = LoadTable(tableBundle, "assets/music_message.json.bytes");
                if (musicTbl != null)
                {
                    int mIdCol = musicTbl.GetColumnIndex("id");
                    int mFileCol = musicTbl.GetColumnIndex("fileName");
                    int mTitleCol = musicTbl.GetColumnIndex("titleName");
                    int mJpCol = musicMsgTbl != null ? musicMsgTbl.GetColumnIndex("jp") : -1;
                    foreach (string key in musicTbl.RowKeys)
                    {
                        var cells = musicTbl.GetRowCells(key);
                        string id = MsgPackTableReader.ReadCellString(cells, mIdCol);
                        string fn = MsgPackTableReader.ReadCellString(cells, mFileCol);
                        string tKey = MsgPackTableReader.ReadCellString(cells, mTitleCol);
                        if (string.IsNullOrEmpty(fn)) fn = id;
                        if (string.IsNullOrEmpty(fn) || bank.BgmMetaByFile.ContainsKey(fn)) continue;
                        string jp = ReadMsgJp(musicMsgTbl, tKey, mJpCol);
                        bank.BgmMetaByFile[fn] = (id, string.IsNullOrEmpty(jp) ? fn : jp);
                    }
                }

                // 11. Combat & Dynamic VFX Effect Mappings (attackeventeffectset, shoteffectset, avatar_dynamic_effect)
                var atkEffTbl = LoadTable(tableBundle, "assets/attackeventeffectset.json.bytes");
                if (atkEffTbl != null)
                {
                    int efCol = atkEffTbl.GetColumnIndex("effectId");
                    foreach (string key in atkEffTbl.RowKeys)
                    {
                        if (!key.StartsWith("p_", StringComparison.OrdinalIgnoreCase)) continue;
                        string ef = MsgPackTableReader.ReadCellString(atkEffTbl.GetRowCells(key), efCol);
                        if (!string.IsNullOrEmpty(ef)) bank.MeleeEffectIds.Add(ef);
                    }
                }

                var shtEffTbl = LoadTable(tableBundle, "assets/shoteffectset.json.bytes");
                if (shtEffTbl != null)
                {
                    int efCol = shtEffTbl.GetColumnIndex("effectId");
                    foreach (string key in shtEffTbl.RowKeys)
                    {
                        if (!key.StartsWith("p_", StringComparison.OrdinalIgnoreCase)) continue;
                        string ef = MsgPackTableReader.ReadCellString(shtEffTbl.GetRowCells(key), efCol);
                        if (!string.IsNullOrEmpty(ef)) bank.ShotEffectIds.Add(ef);
                    }
                }

                var dynEffTbl = LoadTable(tableBundle, "assets/avatar_dynamic_effect.json.bytes");
                if (dynEffTbl != null)
                {
                    int cAnim = dynEffTbl.GetColumnIndex("animationState");
                    int cEff = dynEffTbl.GetColumnIndex("dynamicEffectId");
                    int cNode = dynEffTbl.GetColumnIndex("attachNode");
                    int cDelay = dynEffTbl.GetColumnIndex("delay");
                    int cDur = dynEffTbl.GetColumnIndex("duration");
                    foreach (string key in dynEffTbl.RowKeys)
                    {
                        var cells = dynEffTbl.GetRowCells(key);
                        string st = MsgPackTableReader.ReadCellString(cells, cAnim);
                        string de = MsgPackTableReader.ReadCellString(cells, cEff);
                        if (string.IsNullOrEmpty(st) || string.IsNullOrEmpty(de)) continue;
                        bank.DynamicEffects.Add(new DynamicEffectRule
                        {
                            animationState = st,
                            dynamicEffectId = de,
                            attachNode = MsgPackTableReader.ReadCellString(cells, cNode),
                            delay = MsgPackTableReader.ReadCellInt(cells, cDelay),
                            duration = Math.Max(1.5f, MsgPackTableReader.ReadCellInt(cells, cDur))
                        });
                    }
                }

                Debug.Log($"[AgaViewer] Master tables loaded: {bank.ActressByNum.Count} actresses, {bank.CostumeMeta.Count} costumes, {bank.ModelMeta.Count} gears/weapons/SP, {bank.BgmMetaByFile.Count} BGM titles, {bank.ActressHomeN01Variant.Count} default home poses.");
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

        private static void SeedStandardAnimTypeLabels(Dictionary<int, string> map)
        {
            map[1] = "Rifle / Sniper (Standard)";
            map[2] = "Bazooka (Standard)";
            map[3] = "Dual / Twin (Standard)";
            map[4] = "Two-Handed Sword (Standard)";
            map[5] = "Hammer (Standard)";
            map[6] = "Lance / Spear (Standard)";
            map[7] = "One-Handed Blade (Standard)";
        }

        private static string DescribeWeaponSubtype(int category, int type)
        {
            if (category == 1)
            {
                switch (type)
                {
                    case 1: return "2H Sword";
                    case 2: return "Hammer";
                    case 3: return "Lance";
                    case 4: return "1H Blade";
                    case 5: return "CQC";
                    default: return "Melee";
                }
            }
            if (category == 2)
            {
                switch (type)
                {
                    case 1: return "Rifle";
                    case 2: return "Bazooka";
                    case 3: return "Dual";
                    case 4: return "Sniper";
                    default: return "Shot";
                }
            }
            return string.Empty;
        }

        private static void IndexAccessoryMessageTable(MsgPackTableReader tbl, string prefix, Dictionary<string, string> target)
        {
            if (tbl == null) return;
            int jpCol = tbl.GetColumnIndex("jp");
            foreach (string key in tbl.RowKeys)
            {
                if (!key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    continue;
                string suffix = key.Substring(prefix.Length);
                if (target.ContainsKey(suffix))
                    continue;
                string jp = ReadMsgJp(tbl, key, jpCol);
                if (!string.IsNullOrEmpty(jp))
                    target[suffix] = jp;
            }
        }

        private static string ReadMsgJp(MsgPackTableReader msgTbl, string key, int jpCol)
        {
            if (msgTbl == null || jpCol < 0 || string.IsNullOrEmpty(key)) return string.Empty;
            var cells = msgTbl.GetRowCells(key);
            return MsgPackTableReader.ReadCellString(cells, jpCol);
        }

        private static MsgPackTableReader LoadTable(AssetBundle bundle, string assetPath)
        {
            TextAsset ta = bundle.LoadAsset<TextAsset>(assetPath);
            if (ta == null || ta.bytes == null || ta.bytes.Length == 0)
                return null;
            return MsgPackTableReader.Parse(ta.bytes);
        }

        private static void CollectRecipeDatesByHash(MsgPackTableReader tbl, string idColName, string dateColName, Dictionary<uint, string> target)
        {
            if (tbl == null || target == null) return;
            int idCol = tbl.GetColumnIndex(idColName);
            int dtCol = tbl.GetColumnIndex(dateColName);
            if (idCol < 0 || dtCol < 0) return;

            foreach (string key in tbl.RowKeys)
            {
                var cells = tbl.GetRowCells(key);
                string rawDt = MsgPackTableReader.ReadCellString(cells, dtCol);
                if (!TryParseGameDate(rawDt, out string ymd, out _)) continue;

                uint idHash = MsgPackTableReader.ReadCellUInt(cells, idCol);
                if (idHash != 0u)
                {
                    TrySetEarliestDate(target, idHash, ymd);
                }
                else
                {
                    string idStr = MsgPackTableReader.ReadCellString(cells, idCol);
                    if (!string.IsNullOrEmpty(idStr))
                        TrySetEarliestDate(target, MsgPackTableReader.ComputeCrc32(idStr), ymd);
                }
            }
        }

        private static readonly Regex GameDateRegex = new Regex(@"(\d{4})[-/](\d{1,2})[-/](\d{1,2})", RegexOptions.Compiled);

        private static bool TryParseGameDate(string raw, out string ymd, out int ymdInt)
        {
            ymd = string.Empty;
            ymdInt = 0;
            if (string.IsNullOrWhiteSpace(raw)) return false;

            Match m = GameDateRegex.Match(raw);
            if (!m.Success) return false;

            if (!int.TryParse(m.Groups[1].Value, out int year) ||
                !int.TryParse(m.Groups[2].Value, out int month) ||
                !int.TryParse(m.Groups[3].Value, out int day))
                return false;

            // Ignore sentinel placeholder dates like 2000-01-01 and 2100-01-01
            if (year < 2017 || year > 2035 || month < 1 || month > 12 || day < 1 || day > 31)
                return false;

            ymd = $"{year:D4}-{month:D2}-{day:D2}";
            ymdInt = year * 10000 + month * 100 + day;
            return true;
        }

        private static void TrySetEarliestDate<TKey>(Dictionary<TKey, string> map, TKey key, string ymd)
        {
            if (string.IsNullOrEmpty(ymd)) return;
            if (!map.TryGetValue(key, out string existing) || string.CompareOrdinal(ymd, existing) < 0)
                map[key] = ymd;
        }

        private static string ResolvePartReleaseDate(string fileStem, string actressNum, MasterNameBank bank)
        {
            if (bank == null) return string.Empty;
            if (!string.IsNullOrEmpty(fileStem))
            {
                if (bank.PartReleaseDateByModel.TryGetValue(fileStem, out string exact))
                    return exact;
                string[] segs = fileStem.Split('_');
                if (segs.Length >= 3)
                {
                    string prefix3 = $"{segs[0]}_{segs[1]}_{segs[2]}";
                    if (bank.PartReleaseDateByModel.TryGetValue(prefix3, out string p3))
                        return p3;
                }
            }
            if (!string.IsNullOrEmpty(actressNum) && bank.ActressReleaseDateByNum.TryGetValue(actressNum, out string actDate))
                return actDate;
            return string.Empty;
        }

        private static long ComputePartReleaseOrder(string fileStem, PartCategory cat, string actressNum, string releaseDate)
        {
            int seqHint = 0;
            int actInt = int.TryParse(actressNum, out int ai) ? ai : 0;
            string[] segs = (fileStem ?? string.Empty).Split('_');
            int seg1 = segs.Length >= 2 && int.TryParse(segs[1], out int s1) ? s1 : 0;
            int seg2 = segs.Length >= 3 && int.TryParse(segs[2], out int s2) ? s2 : 0;
            int seg3 = segs.Length >= 4 && int.TryParse(segs[3], out int s3) ? s3 : 0;

            if (TryParseGameDate(releaseDate, out _, out int ymdInt))
            {
                seqHint = (cat == PartCategory.Body ? seg2 * 10 + seg3 : seg1 * 10 + seg2) % 10000;
                return (long)ymdInt * 10000L + Math.Max(0, seqHint);
            }

            // Chronological ID fallback for pre-2022/launch-era models without an explicit table date:
            // stays strictly below 20190000*10000 so items with explicit dates sort accurately relative to launch items.
            long fallbackBase = 20180101L * 10000L;
            switch (cat)
            {
                case PartCategory.Body:
                    // Costume number (seg2) progresses chronologically across updates; actress ID breaks ties
                    return fallbackBase + (long)seg2 * 10000L + actInt * 10L + seg3;
                case PartCategory.Accessory:
                    // Accessory numeric ID (seg1) increases monotonically as accessories are added
                    return fallbackBase + (long)seg1 * 100L + seg2;
                case PartCategory.TopGear:
                case PartCategory.BottomGear:
                case PartCategory.ShotWeapon:
                case PartCategory.MeleeWeapon:
                    return fallbackBase + (long)seg1 * 1000L + seg2 * 10L + seg3;
                default:
                    return fallbackBase + (long)actInt * 1000L + seg2 * 10L + seg3;
            }
        }

        public bool TryGetActressColor(string actressId, out Color color)
        {
            if (!string.IsNullOrEmpty(actressId) && _actressColorMap.TryGetValue(actressId, out color))
                return true;
            color = Color.white;
            return false;
        }

        /// <summary>
        /// Maps an Alice Gear Aegis actressId to her source IP / Collaboration franchise for 2-level IP -> Actress grouping.
        /// </summary>
        public static string GetActressIpGroup(string actressId, out int sortOrder)
        {
            sortOrder = 99;
            if (string.IsNullOrEmpty(actressId))
                return "Shared / Generic";

            if (!int.TryParse(actressId, out int id))
            {
                sortOrder = 0;
                return "Alice Gear Aegis";
            }

            if (id < 500 || id == 647 || id >= 800)
            {
                sortOrder = 0;
                return "Alice Gear Aegis";
            }

            switch (id)
            {
                case 601: case 602: case 603: case 604: case 610: case 649: case 650:
                    sortOrder = 1; return "Frame Arms Girl";
                case 605:
                    sortOrder = 2; return "Megami Device";
                case 606: case 607: case 608: case 609:
                case 624: case 625: case 626: case 627:
                case 677: case 678: case 679:
                    sortOrder = 3; return "Strike Witches";
                case 611: case 612: case 613: case 614: case 615: case 616:
                case 633: case 634: case 635: case 636:
                case 668: case 674: case 675: case 676:
                    sortOrder = 4; return "Battle Girl High School";
                case 617:
                    sortOrder = 5; return "Desktop Army";
                case 618: case 619: case 639:
                    sortOrder = 6; return "DEAD OR ALIVE Xtreme";
                case 620: case 621: case 622:
                    sortOrder = 7; return "Project Tokyo Dolls";
                case 623: case 638:
                    sortOrder = 8; return "Darius / TAITO";
                case 628: case 629: case 630:
                    sortOrder = 9; return "STEINS;GATE";
                case 640: case 641:
                    sortOrder = 10; return "Saga of Tanya the Evil";
                case 645: case 646:
                    sortOrder = 11; return "Dirty Pair";
                case 651: case 652: case 653: case 654:
                    sortOrder = 12; return "Sousai Shojo Teien";
                case 655: case 656:
                    sortOrder = 13; return "Laid-Back Camp (Yuru Camp)";
                case 660:
                    sortOrder = 14; return "Hatsune Miku";
                case 664: case 665:
                    sortOrder = 15; return "Code Geass";
                case 682: case 683:
                    sortOrder = 16; return "Magical Girl Lyrical Nanoha";
                default:
                    sortOrder = 17; return "Other Collaborations";
            }
        }

        private static bool TryParseRgbCell(object cell, out Color col)
        {
            col = Color.white;
            if (cell is string s && !string.IsNullOrWhiteSpace(s))
            {
                string trimmed = s.Trim().Trim('[', ']');
                string[] parts = trimmed.Split(',');
                if (parts.Length >= 3 &&
                    int.TryParse(parts[0].Trim(), out int r) &&
                    int.TryParse(parts[1].Trim(), out int g) &&
                    int.TryParse(parts[2].Trim(), out int b))
                {
                    if (r == 0 && g == 0 && b == 0) return false;
                    col = new Color(Mathf.Clamp01(r / 255f), Mathf.Clamp01(g / 255f), Mathf.Clamp01(b / 255f), 1f);
                    return true;
                }
            }
            if (cell is object[] arr && arr.Length >= 3)
            {
                try
                {
                    int r = Convert.ToInt32(arr[0]);
                    int g = Convert.ToInt32(arr[1]);
                    int b = Convert.ToInt32(arr[2]);
                    if (r == 0 && g == 0 && b == 0) return false;
                    col = new Color(Mathf.Clamp01(r / 255f), Mathf.Clamp01(g / 255f), Mathf.Clamp01(b / 255f), 1f);
                    return true;
                }
                catch { }
            }
            return false;
        }

        private void RebuildLookups()
        {
            PartsByCategory.Clear();
            PartById.Clear();
            _firstFaceByActress.Clear();
            _firstHairByActress.Clear();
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
                if (p.category == PartCategory.Face && !string.IsNullOrEmpty(p.actressId) && !_firstFaceByActress.ContainsKey(p.actressId))
                    _firstFaceByActress[p.actressId] = p;
                else if (p.category == PartCategory.Hair && !string.IsNullOrEmpty(p.actressId) && !_firstHairByActress.ContainsKey(p.actressId))
                    _firstHairByActress[p.actressId] = p;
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

            _actressHomePoseMap.Clear();
            if (_actressHomePoseList != null)
            {
                foreach (var entry in _actressHomePoseList)
                {
                    if (entry != null && !string.IsNullOrEmpty(entry.actressId) && !string.IsNullOrEmpty(entry.n01Variant))
                        _actressHomePoseMap[entry.actressId] = entry.n01Variant;
                }
            }

            _actressColorMap.Clear();
            if (ActressColors != null)
            {
                foreach (var ac in ActressColors)
                {
                    if (ac != null && !string.IsNullOrEmpty(ac.actressId) && !_actressColorMap.ContainsKey(ac.actressId))
                        _actressColorMap[ac.actressId] = ac.color;
                }
            }

            _effectById.Clear();
            _effectsByRole.Clear();
            if (Effects != null)
            {
                foreach (var ef in Effects)
                {
                    if (ef == null || string.IsNullOrEmpty(ef.effectId)) continue;
                    if (!_effectById.ContainsKey(ef.effectId))
                        _effectById[ef.effectId] = ef;
                    string roleKey = string.IsNullOrEmpty(ef.role) ? "general" : ef.role;
                    if (!_effectsByRole.TryGetValue(roleKey, out var list))
                    {
                        list = new List<IndexedEffect>();
                        _effectsByRole[roleKey] = list;
                    }
                    list.Add(ef);
                }
            }

            // Deduplicate identical stage entries (e.g. repeated bg_accessory prefabs across bundles)
            if (Stages != null && Stages.Count > 1)
            {
                var seenStageIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var dedupStages = new List<IndexedStage>(Stages.Count);
                for (int i = 0; i < Stages.Count; i++)
                {
                    var st = Stages[i];
                    if (st == null || string.IsNullOrEmpty(st.stageId)) continue;
                    if (seenStageIds.Add(st.stageId))
                        dedupStages.Add(st);
                }
                Stages = dedupStages;
            }
        }

        /// <summary>
        /// Resolves the actress's official default Home idle pose (anim_n01_&lt;variant&gt;_hom_001,
        /// which automatically Entry-&gt;Loop chains into anim_o01_&lt;variant&gt;_hom_001).
        /// </summary>
        public bool TryFindDefaultHomePose(string actressId, out string bundleFile, out string clipPath)
        {
            bundleFile = null;
            clipPath = null;

            string variant = null;
            if (!string.IsNullOrEmpty(actressId))
                _actressHomePoseMap.TryGetValue(actressId, out variant);

            var candidates = new List<string>(6);
            if (!string.IsNullOrEmpty(variant))
            {
                candidates.Add($"anim_n01_{variant}_hom_001");
                candidates.Add($"anim_o01_{variant}_hom_001");
            }
            candidates.Add("anim_n01_001_hom_001");
            candidates.Add("anim_o01_001_hom_001");
            candidates.Add("anim_n01_002_hom_001");
            candidates.Add("anim_o01_002_hom_001");

            foreach (string stem in candidates)
            {
                if (_clipLookup.TryGetValue(stem, out var hit))
                {
                    bundleFile = hit.bundleFile;
                    clipPath = hit.clipPath;
                    return true;
                }
            }

            foreach (var kv in _clipLookup)
            {
                if (kv.Key.StartsWith("anim_n01_", StringComparison.OrdinalIgnoreCase) ||
                    kv.Key.StartsWith("anim_o01_", StringComparison.OrdinalIgnoreCase))
                {
                    bundleFile = kv.Value.bundleFile;
                    clipPath = kv.Value.clipPath;
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Looks up a Home animation clip matching a specific AGA state ID (e.g. "n0496" treadmill run,
        /// "n0747"/"n0746" Valentine two-hand heart, "n0477" Kotatsu sit, "n0986" gaming chair, "n0993" horse).
        /// Prefers the actress's own Home variant if available, then _001/_002/_003, then any cached variant.
        /// </summary>
        public bool TryFindHomeAnimByState(string stateId, string actressId, out string bundleFile, out string clipPath)
        {
            bundleFile = null;
            clipPath = null;
            if (string.IsNullOrEmpty(stateId)) return false;

            string st = stateId.Trim().ToLowerInvariant();
            string variant = null;
            if (!string.IsNullOrEmpty(actressId))
                _actressHomePoseMap.TryGetValue(actressId, out variant);

            var candidates = new List<string>(6);
            if (!string.IsNullOrEmpty(variant))
                candidates.Add($"anim_{st}_{variant}_hom_001");
            candidates.Add($"anim_{st}_001_hom_001");
            candidates.Add($"anim_{st}_002_hom_001");
            candidates.Add($"anim_{st}_003_hom_001");

            for (int i = 0; i < candidates.Count; i++)
            {
                if (_clipLookup.TryGetValue(candidates[i], out var hit))
                {
                    bundleFile = hit.bundleFile;
                    clipPath = hit.clipPath;
                    return true;
                }
            }

            string prefix = $"anim_{st}_";
            string fallbackBundle = null;
            string fallbackClip = null;
            foreach (var kv in _clipLookup)
            {
                if (!kv.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (kv.Key.EndsWith("_hom_001", StringComparison.OrdinalIgnoreCase))
                {
                    bundleFile = kv.Value.bundleFile;
                    clipPath = kv.Value.clipPath;
                    return true;
                }
                if (fallbackBundle == null)
                {
                    fallbackBundle = kv.Value.bundleFile;
                    fallbackClip = kv.Value.clipPath;
                }
            }

            if (fallbackBundle != null)
            {
                bundleFile = fallbackBundle;
                clipPath = fallbackClip;
                return true;
            }
            return false;
        }

        public bool TryFindEffectById(string effectId, out IndexedEffect effect)
        {
            effect = null;
            if (string.IsNullOrEmpty(effectId)) return false;
            return _effectById.TryGetValue(effectId, out effect);
        }

        public bool TryFindEffectForRole(string role, int seed, out IndexedEffect effect)
        {
            effect = null;
            if (!string.IsNullOrEmpty(role) && _effectsByRole.TryGetValue(role, out var list) && list.Count > 0)
            {
                int idx = Mathf.Abs(seed) % list.Count;
                effect = list[idx];
                return true;
            }
            if (_effectsByRole.TryGetValue("general", out var gen) && gen.Count > 0)
            {
                effect = gen[Mathf.Abs(seed) % gen.Count];
                return true;
            }
            if (Effects != null && Effects.Count > 0)
            {
                effect = Effects[Mathf.Abs(seed) % Effects.Count];
                return true;
            }
            return false;
        }

        public bool TryFindPairedLoopClip(string entryClipPath, out string bundleFile, out string loopClipPath)
        {
            bundleFile = null;
            loopClipPath = null;
            if (string.IsNullOrEmpty(entryClipPath))
                return false;

            string stem = Path.GetFileNameWithoutExtension(entryClipPath);
            string pairedStem = null;
            // Only Home Entry -> Loop pairs (nXX->oXX, pXX->qXX) seamlessly continue into a loop clip.
            // Battle Win clips (b27..b30) are full 4s animated sequences whose battleAnimController transitions to 'end';
            // b32..b34 are separate static Result Screen poses at different root offsets and must NOT be chained onto b27..b29.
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
        /// Finds the official Battle Intro (b23..b26 or actress-specific u01) or Battle Win (b27..b30 or actress-specific u02)
        /// clip in the local cache matching Assembly-CSharp's StageStart (b23/b24/b25/b26) and StageEnd (b27/b28/b29/b30) order.
        /// </summary>
        public bool TryFindBattleDemoClip(bool isWin, string actressId, int squadSlotIndex, out string bundleFile, out string clipPath, string shotWeaponSubTag = null)
        {
            bundleFile = null;
            clipPath = null;

            int clampedSlot = Mathf.Clamp(squadSlotIndex, 0, 3);
            string code = isWin ? $"b{27 + clampedSlot}" : $"b{23 + clampedSlot}";

            var candidates = new List<string>();
            if (clampedSlot == 0 && !string.IsNullOrEmpty(actressId))
                candidates.Add(isWin ? $"anim_u02_{actressId}_chr_001" : $"anim_u01_{actressId}_chr_001");

            // Match equipped Shot Weapon animation pack when applicable (Bazooka -> 002, Dual -> 003, Rifle/Sniper -> 001)
            if (!string.IsNullOrEmpty(shotWeaponSubTag))
            {
                if (shotWeaponSubTag.IndexOf("Bazooka", StringComparison.OrdinalIgnoreCase) >= 0)
                    candidates.Add($"anim_{code}_002_chr_001");
                else if (shotWeaponSubTag.IndexOf("Dual", StringComparison.OrdinalIgnoreCase) >= 0)
                    candidates.Add($"anim_{code}_003_chr_001");
            }

            candidates.Add($"anim_{code}_001_chr_001");
            candidates.Add($"anim_{code}_002_chr_001");
            candidates.Add($"anim_{code}_003_chr_001");
            if (isWin)
                candidates.Add("anim_b31_001_chr_001");

            foreach (string stem in candidates)
            {
                if (!string.IsNullOrEmpty(stem) && _clipLookup.TryGetValue(stem, out var hit))
                {
                    bundleFile = hit.bundleFile;
                    clipPath = hit.clipPath;
                    return true;
                }
            }

            string prefix = $"anim_{code}_";
            foreach (var kv in _clipLookup)
            {
                if (kv.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                    kv.Key.IndexOf("_chr_", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    bundleFile = kv.Value.bundleFile;
                    clipPath = kv.Value.clipPath;
                    return true;
                }
            }
            return false;
        }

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
            if (!string.IsNullOrEmpty(body.actressId) && _firstFaceByActress.TryGetValue(body.actressId, out var match))
                return match;
            return PartsByCategory.TryGetValue(PartCategory.Face, out var any) && any.Count > 0 ? any[0] : null;
        }

        public IndexedPart FindBestHairForBody(IndexedPart body)
        {
            if (body == null) return null;
            if (!string.IsNullOrEmpty(body.defaultHairId) && PartById.TryGetValue(body.defaultHairId, out var exact))
                return exact;
            if (!string.IsNullOrEmpty(body.actressId) && _firstHairByActress.TryGetValue(body.actressId, out var match))
                return match;
            return PartsByCategory.TryGetValue(PartCategory.Hair, out var any) && any.Count > 0 ? any[0] : null;
        }

        public IndexedPart FindOptionalPart(IndexedPart mainGear)
        {
            if (mainGear == null || mainGear.isOptionalPart) return null;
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

        private bool TryLoadDiskCache(string assetDir, string manifestName, int cachedBundleCount)
        {
            try
            {
                if (!File.Exists(IndexCachePath)) return false;
                string json = File.ReadAllText(IndexCachePath);
                var data = JsonUtility.FromJson<CatalogCacheFile>(json);
                if (data == null || data.manifestFileName != manifestName || data.cachedBundleCount != cachedBundleCount)
                    return false;
                if (!string.IsNullOrEmpty(data.assetDir) && !string.Equals(data.assetDir, assetDir, StringComparison.OrdinalIgnoreCase))
                    return false;
                bool hasAnyContent = (data.parts != null && data.parts.Count > 0)
                                  || (data.stages != null && data.stages.Count > 0)
                                  || (data.clipBundles != null && data.clipBundles.Count > 0);
                if (!hasAnyContent)
                    return false;
                AllParts = data.parts;
                ClipBundles = data.clipBundles ?? new List<IndexedClipBundle>();
                Stages = data.stages ?? new List<IndexedStage>();
                CutDemos = data.cutDemos ?? new List<IndexedCutDemo>();
                BgmTracks = data.bgmTracks ?? new List<IndexedBgmTrack>();
                Effects = data.effects ?? new List<IndexedEffect>();
                _actressHomePoseList = data.actressHomePoses ?? new List<ActressHomePoseEntry>();
                ActressColors = data.actressColors ?? new List<ActressColorPreset>();
                DynamicEffectRules = data.dynamicEffectRules ?? new List<DynamicEffectRule>();
                return true;
            }
            catch
            {
                return false;
            }
        }

        private void SaveDiskCache(string assetDir, string manifestName, int cachedBundleCount)
        {
            try
            {
                var data = new CatalogCacheFile
                {
                    assetDir = assetDir,
                    manifestFileName = manifestName,
                    cachedBundleCount = cachedBundleCount,
                    parts = AllParts,
                    clipBundles = ClipBundles,
                    stages = Stages,
                    cutDemos = CutDemos,
                    bgmTracks = BgmTracks,
                    effects = Effects,
                    actressHomePoses = _actressHomePoseList,
                    actressColors = ActressColors,
                    dynamicEffectRules = DynamicEffectRules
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
