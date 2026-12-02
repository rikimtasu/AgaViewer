using System;
using System.IO;
using System.Text.RegularExpressions;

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
        private static readonly Regex ClipRegex = new Regex(
            @"^anim_([a-z]+)(\d+)_(.+)$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        public static ClipLabelInfo Describe(string clipAssetPath)
        {
            string raw = Path.GetFileNameWithoutExtension(clipAssetPath);
            bool isHom = raw.IndexOf("_hom", StringComparison.OrdinalIgnoreCase) >= 0;
            bool isArm = raw.IndexOf("_arm_", StringComparison.OrdinalIgnoreCase) >= 0 || raw.EndsWith("_arm", StringComparison.OrdinalIgnoreCase);
            bool isLeg = raw.IndexOf("_leg_", StringComparison.OrdinalIgnoreCase) >= 0 || raw.EndsWith("_leg", StringComparison.OrdinalIgnoreCase);
            bool isGearSub = isArm || isLeg;

            string targetTag = isHom ? "Humanoid" : isArm ? "TopGear" : isLeg ? "BtmGear" : "Body";

            Match m = ClipRegex.Match(raw);
            if (!m.Success)
            {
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

            string letter = m.Groups[1].Value.ToLowerInvariant();
            string numStr = m.Groups[2].Value;
            int.TryParse(numStr, out int num);
            string code = letter + numStr;

            string specific = LookupExactCode(code);
            AnimCategory cat;
            string groupLabel;
            bool isIntro = false;
            bool isWin = false;

            switch (letter)
            {
                case "n":
                    cat = AnimCategory.HomePose;
                    groupLabel = specific ?? $"Home Pose #{num} (Entry)";
                    break;
                case "o":
                    cat = AnimCategory.HomePose;
                    groupLabel = specific ?? $"Home Pose #{num} (Loop)";
                    break;
                case "p":
                    cat = AnimCategory.HomePose;
                    groupLabel = specific ?? $"Home Reaction #{num} (Entry)";
                    break;
                case "q":
                    cat = AnimCategory.HomePose;
                    groupLabel = specific ?? $"Home Reaction #{num} (Loop)";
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
                    cat = AnimCategory.SkillAndSp;
                    groupLabel = specific ?? $"SP Signature Attack #{num}";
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
                    groupLabel = specific ?? $"SP Melee Combo #{num}";
                    break;
                case "y":
                    cat = AnimCategory.SkillAndSp;
                    groupLabel = specific ?? $"SP Shot Combo #{num}";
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

            string suffix = m.Groups[3].Value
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
                // Shot movement / flight (a*)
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
                case "a11": return "Vernier Boost Loop";

                // Shot weapon attacks, combat moves & Battle Intro/Win demos (b*)
                case "b01": return "Shot Fire Burst (Neutral)";
                case "b02": return "Shot Fire Burst (Forward)";
                case "b03": return "Shot Fire Burst (Back)";
                case "b04": return "Shot Fire Burst (Left)";
                case "b05": return "Shot Fire Burst (Right)";
                case "b06": return "Shot Rapid Fire (Neutral)";
                case "b07": return "Shot Rapid Fire (Forward)";
                case "b08": return "Shot Rapid Fire (Back)";
                case "b09": return "Shot Rapid Fire (Left)";
                case "b10": return "Shot Rapid Fire (Right)";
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
                case "b31": return "Victory Result Pose (Hold)";
                case "b32": return "Victory Result Idle Loop #1";
                case "b33": return "Victory Result Idle Loop #2";
                case "b34": return "Victory Result Idle Loop #3";
                case "b35": return "Battle Knockback / Recover";
                case "b36": return "Tag-Out Back";
                case "b37": return "Area Clear / Standby [Pose]";
                case "b40": return "Battle Hover Idle Loop";

                // Melee stances & movement (c*)
                case "c01": return "Melee Stance Pose (Idle) [Pose]";
                case "c02": return "Melee Lean Pose (Forward) [Pose]";
                case "c03": return "Melee Lean Pose (Back) [Pose]";
                case "c04": return "Melee Lean Pose (Left) [Pose]";
                case "c05": return "Melee Lean Pose (Right) [Pose]";
                case "c06": return "Melee Dash Loop (Forward)";
                case "c07": return "Melee Boost Start (Forward)";
                case "c08": return "Melee Boost Start (Back)";
                case "c09": return "Melee Boost Start (Left)";
                case "c10": return "Melee Approach / Turn";
                case "c11": return "Melee Sprint / Hover Loop";
                case "c15": return "Melee Guard / Parry Stance";

                // Melee combo attacks (d*)
                case "d01": return "Melee Combo 1st Slash";
                case "d02": return "Melee Combo 2nd Slash";
                case "d03": return "Melee Combo 3rd Slash";
                case "d04": return "Melee Combo 4th Slash";
                case "d05": return "Melee Combo Finisher";
                case "d06": return "Melee Step Forward";
                case "d07": return "Melee Dash Attack";
                case "d12": return "Melee Step Back";

                // Skills & Special Actress Demos (e*, r*, u*, x*, y*)
                case "e50": return "Skill Activation Pose A";
                case "e51": return "Skill Activation Pose B";
                case "e99": return "SP Alt Skill Finish";
                case "r01": return "SP Skill Standby / Charge";
                case "r02": return "SP Skill Motion #2";
                case "r03": return "SP Skill Motion #3";
                case "r04": return "SP Skill Motion #4";
                case "r05": return "SP Skill Motion #5";
                case "r06": return "SP Skill Motion #6";
                case "u01": return "Special Battle Intro (Stage Start)";
                case "u02": return "Special Battle Win (Stage Clear)";
                case "u101": return "Special Battle Intro Alt";
                case "x97": return "SP Step Forward";
                case "x98": return "SP Step Back";
                case "x99": return "SP Melee Combo Finish";
                case "y99": return "SP Shot Combo Finish";
                default: return null;
            }
        }

        private static string DescribeHangarCasual(int num)
        {
            if (num == 1) return "Hangar Casual Idle Loop";
            if (num == 2) return "Hangar Casual Select / Greeting";
            if (num >= 3 && num <= 9) return $"Hangar Casual Reaction #{num}";
            return $"Hangar Casual Stance #{num}";
        }

        private static string DescribeHangarGear(int num)
        {
            if (num == 1) return "Hangar Gear Idle Loop";
            if (num == 2) return "Hangar Gear Ready Stance";
            if (num >= 3 && num <= 9) return $"Hangar Gear Pose #{num}";
            return $"Hangar Gear Stance #{num}";
        }

        private static string DescribeBCode(int num)
        {
            if (num >= 1 && num <= 5) return $"Shot Fire Burst #{num}";
            if (num >= 6 && num <= 10) return $"Shot Rapid Fire #{num}";
            if (num >= 11 && num <= 14) return $"Shot Charge / Reload #{num}";
            if (num >= 23 && num <= 26) return $"Battle Intro Demo #{num}";
            if (num >= 27 && num <= 34) return $"Battle Win / Victory Demo #{num}";
            return $"Battle Shot Motion #{num}";
        }

        private static string DescribeMeleeMoveCode(int num)
        {
            if (num >= 1 && num <= 5) return $"Melee Stance / Lean Pose #{num} [Pose]";
            if (num >= 6 && num <= 11) return $"Melee Dash / Boost #{num}";
            if (num >= 12 && num <= 16) return $"Melee Guard / Step #{num}";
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
            if (num >= 1 && num <= 20) return $"SP / Active Skill Motion #{num}";
            if (num >= 50 && num <= 60) return $"Skill Activation Cut-in #{num}";
            return $"SP / Active Skill #{num}";
        }
    }
}
