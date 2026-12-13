using System;
using System.Collections.Concurrent;
using System.IO;

namespace AgaViewer.Core
{
    public enum AnimCategory
    {
        HomePose,
        Hangar,
        BattleMove,
        BattleAttack,
        BattleDemo,
        SkillAndSp,
        Other
    }

    public struct ClipLabelInfo
    {
        public string RawName;
        public string Code;        // e.g. "b01", "b23", "b29", "c01"
        public string DisplayLabel;
        public AnimCategory Category;
        public bool IsGearSubClip; // _arm_ or _leg_ bone track (usually not useful standalone on character body)
        public bool IsHomeHumanoid;
        public bool IsBattleIntro;
        public bool IsBattleWin;
    }

    /// <summary>
    /// Converts Alice Gear Aegis raw animation clip filenames (e.g. anim_n14_001_hom_001, anim_b06_001_chr_001)
    /// into accurate human-readable labels and categories matching battleAnimController conventions:
    ///   - Shot packs (anim_001 Rifle, anim_002 Bazooka, anim_003 Dual, ...): a* = Shot Move/Boost, b01..b15 = Shot Fire/Charge/Reload, b23..b34 = Battle Intro & Win Demos, b40 = Hover Idle
    ///   - Melee packs (anim_004 Sword, anim_005 Hammer, anim_006 Lance, anim_007 Blade, ...): c01..c05 = 2-frame Melee Lean Poses, c06..c16 = Melee Dash/Guard/Boost, d01..d14 = Melee Combos
    /// </summary>
    public static class AnimationLabeler
    {
        private static readonly ConcurrentDictionary<string, ClipLabelInfo> DescribeCache =
            new ConcurrentDictionary<string, ClipLabelInfo>(StringComparer.OrdinalIgnoreCase);

        public static ClipLabelInfo Describe(string clipAssetPath)
        {
            if (string.IsNullOrEmpty(clipAssetPath))
                return default;

            if (DescribeCache.TryGetValue(clipAssetPath, out ClipLabelInfo cached))
                return cached;

            ClipLabelInfo info = DescribeUncached(clipAssetPath);
            if (DescribeCache.Count < 16384)
                DescribeCache.TryAdd(clipAssetPath, info);
            return info;
        }

        private static bool TryParseAnimPrefix(string raw, out string letter, out string numStr, out int num, out string rest)
        {
            letter = null;
            numStr = null;
            num = 0;
            rest = null;
            if (string.IsNullOrEmpty(raw) || raw.Length < 8 || !raw.StartsWith("anim_", StringComparison.OrdinalIgnoreCase))
                return false;

            int i = 5;
            int len = raw.Length;
            int letterStart = i;
            while (i < len)
            {
                char c = raw[i];
                if ((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z')) i++;
                else break;
            }
            if (i == letterStart || i >= len) return false;

            int numStart = i;
            int val = 0;
            while (i < len)
            {
                char c = raw[i];
                if (c >= '0' && c <= '9') { val = val * 10 + (c - '0'); i++; }
                else break;
            }
            if (i == numStart || i >= len - 1 || raw[i] != '_') return false;

            // Fast lowercase for 1-char letter (99% of clip codes: a,b,c,d,n,o,p,h,s,f...)
            if ((numStart - letterStart) == 1)
            {
                char lc = raw[letterStart];
                if (lc >= 'A' && lc <= 'Z') lc = (char)(lc + 32);
                letter = lc switch
                {
                    'a' => "a", 'b' => "b", 'c' => "c", 'd' => "d", 'e' => "e",
                    'f' => "f", 'g' => "g", 'h' => "h", 'i' => "i", 'm' => "m",
                    'n' => "n", 'o' => "o", 'p' => "p", 's' => "s", 'w' => "w",
                    _ => lc.ToString()
                };
            }
            else
            {
                letter = raw.Substring(letterStart, numStart - letterStart).ToLowerInvariant();
            }

            numStr = raw.Substring(numStart, i - numStart);
            num = val;
            rest = raw.Substring(i + 1);
            return true;
        }

        private static ClipLabelInfo DescribeUncached(string clipAssetPath)
        {
            string raw = Path.GetFileNameWithoutExtension(clipAssetPath);
            bool isHom = raw.IndexOf("_hom", StringComparison.OrdinalIgnoreCase) >= 0;
            bool isArm = raw.IndexOf("_arm_", StringComparison.OrdinalIgnoreCase) >= 0 || raw.EndsWith("_arm", StringComparison.OrdinalIgnoreCase);
            bool isLeg = raw.IndexOf("_leg_", StringComparison.OrdinalIgnoreCase) >= 0 || raw.EndsWith("_leg", StringComparison.OrdinalIgnoreCase);
            bool isGearSub = isArm || isLeg;

            string targetTag = isHom ? "Humanoid" : isArm ? "TopGear" : isLeg ? "BtmGear" : "Body";

            // Zero-regex manual parse matching ^anim_([a-z]+)(\d+)_(.+)$ (case-insensitive)
            if (!TryParseAnimPrefix(raw, out string letter, out string numStr, out int num, out string rest))
            {
                if (raw.StartsWith("hom_", StringComparison.OrdinalIgnoreCase))
                {
                    bool isLoop = raw.IndexOf("loop", StringComparison.OrdinalIgnoreCase) >= 0;
                    return new ClipLabelInfo
                    {
                        RawName = raw,
                        Code = raw,
                        DisplayLabel = isLoop
                            ? $"Home Pose ({raw}) [Loop] [{targetTag}]"
                            : $"Home Pose ({raw}) [{targetTag}]",
                        Category = AnimCategory.HomePose,
                        IsGearSubClip = isGearSub,
                        IsHomeHumanoid = true
                    };
                }
                return new ClipLabelInfo
                {
                    RawName = raw,
                    Code = string.Empty,
                    DisplayLabel = $"[{targetTag}] {raw}",
                    Category = isHom ? AnimCategory.HomePose : AnimCategory.Other,
                    IsGearSubClip = isGearSub,
                    IsHomeHumanoid = isHom
                };
            }

            string code = letter + numStr;

            string specific = LookupExactCode(code);
            AnimCategory cat;
            string groupLabel;
            bool isIntro = false;
            bool isWin = false;

            string poseNumTag = numStr.Length >= 4 ? numStr : num.ToString("D2");
            switch (letter)
            {
                case "n":
                    cat = AnimCategory.HomePose;
                    groupLabel = specific ?? (numStr.Length >= 4 ? $"Home Pose (Ex #{poseNumTag}) (Entry)" : $"Home Pose #{poseNumTag} (Entry)");
                    break;
                case "o":
                    cat = AnimCategory.HomePose;
                    groupLabel = specific ?? (numStr.Length >= 4 ? $"Home Pose (Ex #{poseNumTag}) (Loop)" : $"Home Pose #{poseNumTag} (Loop)");
                    break;
                case "p":
                    cat = AnimCategory.HomePose;
                    groupLabel = specific ?? (numStr.Length >= 4 ? $"Home Reaction (Ex #{poseNumTag}) (Entry)" : $"Home Reaction #{poseNumTag} (Entry)");
                    break;
                case "q":
                    cat = AnimCategory.HomePose;
                    groupLabel = specific ?? (numStr.Length >= 4 ? $"Home Reaction (Ex #{poseNumTag}) (Loop)" : $"Home Reaction #{poseNumTag} (Loop)");
                    break;
                case "i":
                    cat = AnimCategory.Hangar;
                    groupLabel = specific ?? DescribeHangarCasual(num);
                    break;
                case "j":
                    cat = AnimCategory.Hangar;
                    groupLabel = specific ?? DescribeHangarGear(num);
                    break;
                case "a":
                    cat = AnimCategory.BattleMove;
                    groupLabel = specific ?? $"Shot Flight / Boost #{num}";
                    break;
                case "b":
                    if (num >= 23 && num <= 34)
                    {
                        cat = AnimCategory.BattleDemo;
                        isIntro = num >= 23 && num <= 26;
                        isWin = num >= 27 && num <= 34;
                    }
                    else if (num >= 1 && num <= 14)
                    {
                        cat = AnimCategory.BattleAttack;
                    }
                    else
                    {
                        cat = AnimCategory.BattleMove;
                    }
                    groupLabel = specific ?? DescribeBCode(num);
                    break;
                case "c":
                    // In AGA, c* belongs to Melee packs (c01..c05 = 2-frame directional lean poses, c06..c16 = melee dash/guard/boost)
                    cat = AnimCategory.BattleMove;
                    groupLabel = specific ?? DescribeMeleeMoveCode(num);
                    break;
                case "d":
                    cat = AnimCategory.BattleAttack;
                    groupLabel = specific ?? DescribeMeleeCode(num);
                    break;
                case "r":
                    // r01..r06 inside skill_anim_XXX are SP / Active Skill state motions (skill_on / skill_off / state_change)
                    cat = AnimCategory.SkillAndSp;
                    groupLabel = specific ?? $"SP / Active Skill State #{num}";
                    break;
                case "e":
                    cat = AnimCategory.SkillAndSp;
                    groupLabel = specific ?? DescribeSkillCode(num);
                    break;
                case "s":
                    // Official battleAnimController state: interlockCombat (s01..s05 + s06..s11)
                    cat = AnimCategory.SkillAndSp;
                    groupLabel = specific ?? $"Interlock / Linked Combat #{num}";
                    break;
                case "v":
                    cat = AnimCategory.SkillAndSp;
                    groupLabel = specific ?? $"Top Gear Active Skill #{num}";
                    break;
                case "w":
                    cat = AnimCategory.SkillAndSp;
                    groupLabel = specific ?? $"Bottom Gear Active Skill #{num}";
                    break;
                case "x":
                    cat = AnimCategory.SkillAndSp;
                    groupLabel = specific ?? (num >= 81 && num <= 85 ? $"SP Melee Combo 2 #{num - 80}" : $"SP Melee Combo #{num}");
                    break;
                case "y":
                    cat = AnimCategory.SkillAndSp;
                    groupLabel = specific ?? $"SP Shot Combo #{num}";
                    break;
                case "z":
                    // Official homeAnimController state: homeMove (z01, z02, z09, z10)
                    cat = AnimCategory.HomePose;
                    groupLabel = specific ?? $"Home Walk / Move #{num}";
                    break;
                case "aa":
                case "ab":
                case "ac":
                case "ad":
                case "ae":
                case "af":
                case "ag":
                case "ah":
                    cat = AnimCategory.HomePose;
                    groupLabel = $"Custom / Photo Pose {code.ToUpperInvariant()}";
                    break;
                case "u":
                    if (num == 1 || num == 101)
                    {
                        cat = AnimCategory.BattleDemo;
                        isIntro = true;
                        groupLabel = specific ?? $"Special Battle Intro Demo #{num}";
                    }
                    else if (num == 2)
                    {
                        cat = AnimCategory.BattleDemo;
                        isWin = true;
                        groupLabel = specific ?? "Special Battle Win Demo";
                    }
                    else
                    {
                        cat = AnimCategory.SkillAndSp;
                        groupLabel = specific ?? $"Unique Gear Action #{num}";
                    }
                    break;
                default:
                    cat = isHom ? AnimCategory.HomePose : AnimCategory.Other;
                    groupLabel = $"Motion {code}";
                    break;
            }

            string suffix = rest
                .Replace("_hom_001", "")
                .Replace("_chr_001", "")
                .Replace("_arm_001", "")
                .Replace("_leg_001", "");

            string label = string.IsNullOrEmpty(suffix)
                ? $"{groupLabel} [{targetTag}] ({raw})"
                : $"{groupLabel} #{suffix} [{targetTag}] ({raw})";

            return new ClipLabelInfo
            {
                RawName = raw,
                Code = code,
                DisplayLabel = label,
                Category = cat,
                IsGearSubClip = isGearSub,
                IsHomeHumanoid = isHom,
                IsBattleIntro = isIntro,
                IsBattleWin = isWin
            };
        }

        public static string DescribeBundleGroup(string groupName, string[] clipPaths)
        {
            if (clipPaths == null || clipPaths.Length == 0)
                return groupName;

            if (clipPaths.Length == 1)
                return Describe(clipPaths[0]).DisplayLabel;

            bool hasHom = false, hasBattle = false, hasSp = false;
            foreach (string cp in clipPaths)
            {
                if (cp.IndexOf("_hom", StringComparison.OrdinalIgnoreCase) >= 0) hasHom = true;
                if (cp.IndexOf("anim_b", StringComparison.OrdinalIgnoreCase) >= 0 || cp.IndexOf("anim_a", StringComparison.OrdinalIgnoreCase) >= 0 || cp.IndexOf("anim_c", StringComparison.OrdinalIgnoreCase) >= 0) hasBattle = true;
                if (cp.IndexOf("anim_e", StringComparison.OrdinalIgnoreCase) >= 0 || cp.IndexOf("anim_x", StringComparison.OrdinalIgnoreCase) >= 0 || cp.IndexOf("anim_y", StringComparison.OrdinalIgnoreCase) >= 0) hasSp = true;
            }

            string prefix = hasHom ? "Home Pack" : (hasBattle ? "Battle Pack" : (hasSp ? "Skill/SP Pack" : "Motion Pack"));
            return $"{prefix}: {groupName}";
        }

        private static string LookupExactCode(string code)
        {
            switch (code)
            {
                // Shot movement / flight (a* — official shootingMove BlendTree a01..a05)
                case "a01": return "Shot Flight Pose (Idle) [Pose]";
                case "a02": return "Shot Flight Pose (Forward) [Pose]";
                case "a03": return "Shot Flight Pose (Back) [Pose]";
                case "a04": return "Shot Flight Pose (Left) [Pose]";
                case "a05": return "Shot Flight Pose (Right) [Pose]";
                case "a06": return "Shot Boost Start (Forward)";
                case "a07": return "Shot Boost Start (Back)";
                case "a08": return "Shot Boost Start (Left)";
                case "a09": return "Shot Boost Start (Right)";
                case "a10": return "Shot Long Dash / Arrival";
                case "a11": return "Shot Hover / Boost Loop";
                case "a12": return "Shot Guard / Boost Loop A";
                case "a13": return "Shot Turn / Boost Start";
                case "a14": return "Shot Guard / Boost Loop B";
                case "a15": return "Shot Guard / Evade Recovery";
                case "a16": return "Shot Guard / Boost Hold Loop";

                // Shot weapon attacks, combat moves & Battle Intro/Win demos (b*)
                // Official battleAnimController: movingShot = b01..b05, movingFinish = b06..b10
                case "b01": return "Moving Shot Fire (Neutral)";
                case "b02": return "Moving Shot Fire (Forward)";
                case "b03": return "Moving Shot Fire (Back)";
                case "b04": return "Moving Shot Fire (Left)";
                case "b05": return "Moving Shot Fire (Right)";
                case "b06": return "Moving Shot Finish (Neutral)";
                case "b07": return "Moving Shot Finish (Forward)";
                case "b08": return "Moving Shot Finish (Back)";
                case "b09": return "Moving Shot Finish (Left)";
                case "b10": return "Moving Shot Finish (Right)";
                case "b11": return "Charge Shot Fire #1";
                case "b12": return "Heavy / Full Charge Shot Fire #2";
                case "b13": return "Shot Recoil / Recovery";
                case "b14": return "Shot Reload / Ready";
                case "b15": return "Shot Aim Stance [Pose]";
                case "b16": return "Shot Guard / Brace";
                case "b17": return "Tag-In Forward";
                case "b18": return "Long Range Stance [Pose]";
                case "b19": return "Counter / Heavy Recovery";
                case "b20": return "Side Step Left";
                case "b21": return "Side Step Right";
                case "b22": return "Stagger / Hit Loop";
                case "b23": return "Battle Intro (Stage Start) — P1 Lead";
                case "b24": return "Battle Intro (Stage Start) — P2 Wing";
                case "b25": return "Battle Intro (Stage Start) — P3 Wing";
                case "b26": return "Battle Intro (Stage Start) — P4 Wing";
                case "b27": return "Battle Win (Stage Clear) — P1 Lead";
                case "b28": return "Battle Win (Stage Clear) — P2 Wing";
                case "b29": return "Battle Win (Stage Clear) — P3 Wing";
                case "b30": return "Battle Win (Stage Clear) — P4 Wing";
                case "b31": return "Victory Result Entry";
                case "b32": return "Victory Result Loop #1 [Loop]";
                case "b33": return "Victory Result Loop #2 [Loop]";
                case "b34": return "Victory Result Loop #3 [Loop]";
                case "b35": return "Battle Knockback / Recover";
                case "b36": return "Tag-Out Back";
                case "b37": return "Area Clear / Standby [Pose]";
                case "b38": return "Battle Step / Evade #1";
                case "b39": return "Battle Step / Evade #2";
                case "b40": return "Battle Hover Idle Loop";
                case "b41": return "Battle Hover / Dash Loop";
                case "b42": return "Battle Boost Loop A";
                case "b43": return "Battle Boost Loop B";
                case "b44": return "Battle Boost Loop C";

                // Melee stances & movement (c* — official combatMove c01..c05, combatMove2 c06..c10)
                case "c01": return "Melee Stance Pose (Idle) [Pose]";
                case "c02": return "Melee Lean Pose (Forward) [Pose]";
                case "c03": return "Melee Lean Pose (Back) [Pose]";
                case "c04": return "Melee Lean Pose (Left) [Pose]";
                case "c05": return "Melee Lean Pose (Right) [Pose]";
                case "c06": return "Melee Combat Move 2 (Idle Loop)";
                case "c07": return "Melee Combat Move 2 (Forward)";
                case "c08": return "Melee Combat Move 2 (Back)";
                case "c09": return "Melee Combat Move 2 (Left)";
                case "c10": return "Melee Combat Move 2 (Right)";
                case "c11": return "Melee Hover / Boost Loop";
                case "c12": return "Melee Guard / Boost Loop A";
                case "c13": return "Melee Turn / Boost Start";
                case "c14": return "Melee Guard / Boost Loop B";
                case "c15": return "Melee Guard / Parry Recovery";
                case "c16": return "Melee Guard / Boost Hold Loop";

                // Melee combo attacks (d*)
                case "d01": return "Melee Combo 1st Slash";
                case "d02": return "Melee Combo 2nd Slash";
                case "d03": return "Melee Combo 3rd Slash";
                case "d04": return "Melee Combo 4th Slash";
                case "d05": return "Melee Combo Finisher";
                case "d06": return "Melee Step Forward";
                case "d07": return "Melee Dash Attack";
                case "d12": return "Melee Step Back";

                // Skills & Special Actress Demos (e*, r*, s*, u*, x*, y*, z*)
                case "e50": return "Skill Activation Cut-in A";
                case "e51": return "Skill Activation Cut-in B";
                case "e99": return "SP Alt Skill Finish";
                case "r01": return "SP Skill Standby / Charge";
                case "r02": return "SP Skill Motion #2";
                case "r03": return "SP Skill Motion #3";
                case "r04": return "SP Skill Motion #4";
                case "r05": return "SP Skill Motion #5";
                case "r06": return "SP Skill Motion #6";
                case "s01": return "Interlock Combat (Neutral)";
                case "s02": return "Interlock Combat (Forward)";
                case "s03": return "Interlock Combat (Back)";
                case "s04": return "Interlock Combat (Left)";
                case "s05": return "Interlock Combat (Right)";
                case "u01": return "Special Battle Intro (Stage Start)";
                case "u02": return "Special Battle Win (Stage Clear)";
                case "u101": return "Special Battle Intro Alt";
                case "x97": return "SP Step Forward";
                case "x98": return "SP Step Back";
                case "x99": return "SP Melee Combo Finish";
                case "y99": return "SP Shot Combo Finish";
                case "z00": return "Home Walk / Move Idle";
                case "z01": return "Home Walk Forward";
                case "z02": return "Home Walk Back";
                case "z09": return "Home Turn Left";
                case "z10": return "Home Turn Right";
                default: return null;
            }
        }

        private static string DescribeHangarCasual(int num)
        {
            // Official organizationAnimController i01..i10: Hangar / Team Organization Shot Weapon Stances
            if (num == 1) return "Hangar Shot Weapon Stance #1";
            if (num == 2) return "Hangar Shot Weapon Stance #2";
            return $"Hangar Shot Stance #{num}";
        }

        private static string DescribeHangarGear(int num)
        {
            // Official organizationAnimController j01..j10: Hangar / Team Organization Melee Weapon Stances
            if (num == 1) return "Hangar Melee Weapon Stance #1";
            if (num == 2) return "Hangar Melee Weapon Stance #2";
            return $"Hangar Melee Stance #{num}";
        }

        private static string DescribeBCode(int num)
        {
            if (num >= 1 && num <= 5) return $"Moving Shot Fire #{num}";
            if (num >= 6 && num <= 10) return $"Moving Shot Finish #{num - 5}";
            if (num >= 11 && num <= 14) return $"Shot Charge / Reload #{num}";
            if (num >= 23 && num <= 26) return $"Battle Intro Demo #{num}";
            if (num >= 27 && num <= 34) return $"Battle Win / Victory Demo #{num}";
            return $"Battle Shot Motion #{num}";
        }

        private static string DescribeMeleeMoveCode(int num)
        {
            if (num >= 1 && num <= 5) return $"Melee Stance / Lean Pose #{num} [Pose]";
            if (num >= 6 && num <= 10) return $"Melee Combat Move 2 #{num - 5}";
            if (num >= 11 && num <= 16) return $"Melee Guard / Boost #{num}";
            return $"Melee Stance Motion #{num}";
        }

        private static string DescribeMeleeCode(int num)
        {
            if (num >= 1 && num <= 5) return $"Melee Combo Hit #{num}";
            if (num >= 7 && num <= 11) return $"Melee Special / Counter #{num}";
            if (num >= 13 && num <= 20) return $"Cross-Gear Melee #{num}";
            return $"Melee Attack #{num}";
        }

        private static string DescribeDemoCode(int num)
        {
            if (num >= 1 && num <= 10) return $"Battle Intro / Victory Demo #{num}";
            if (num >= 50) return $"Special Cut-in Demo #{num}";
            return $"Stage Demo #{num}";
        }

        private static string DescribeSkillCode(int num)
        {
            if (num >= 50 && num <= 60) return $"Skill Activation Cut-in #{num}";
            // Official battleAnimController triplets: e01->e02->e03, e101->e102->e103, etc.
            int baseNum = num % 100;
            if (baseNum >= 1 && baseNum <= 21)
            {
                int stage = (baseNum - 1) % 3;
                string stageName = stage == 0 ? "Entry" : (stage == 1 ? "Hold / Loop" : "Finish");
                return $"SP / Skill Motion #{num} ({stageName})";
            }
            return $"SP / Active Skill #{num}";
        }
    }
}
