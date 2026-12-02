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
        SkillAndSp,
        Other
    }

    public struct ClipLabelInfo
    {
        public string RawName;
        public string DisplayLabel;
        public AnimCategory Category;
        public bool IsGearSubClip; // _arm_ or _leg_ bone track (usually not useful standalone on character body)
        public bool IsHomeHumanoid;
    }

    /// <summary>
    /// Converts Alice Gear Aegis raw animation clip filenames (e.g. anim_n14_001_hom_001, anim_b20_001_chr_001)
    /// into human-readable labels and categories based on UnitAnimId and AnimationRuleManager conventions.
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

            // Specific known UnitAnimId codes
            string specific = LookupExactCode(code);
            AnimCategory cat;
            string groupLabel;

            switch (letter)
            {
                case "n":
                    cat = AnimCategory.HomePose;
                    groupLabel = $"Home Pose #{num} (Entry)";
                    break;
                case "o":
                    cat = AnimCategory.HomePose;
                    groupLabel = $"Home Pose #{num} (Loop)";
                    break;
                case "p":
                    cat = AnimCategory.HomePose;
                    groupLabel = $"Home Reaction #{num} (Entry)";
                    break;
                case "q":
                    cat = AnimCategory.HomePose;
                    groupLabel = $"Home Reaction #{num} (Loop)";
                    break;
                case "i":
                    cat = AnimCategory.Hangar;
                    groupLabel = $"Hangar Casual Stance #{num}";
                    break;
                case "j":
                    cat = AnimCategory.Hangar;
                    groupLabel = $"Hangar Gear Stance #{num}";
                    break;
                case "a":
                    cat = AnimCategory.BattleMove;
                    groupLabel = specific ?? $"Vernier Flight #{num}";
                    break;
                case "b":
                    cat = AnimCategory.BattleMove;
                    groupLabel = specific ?? DescribeBCode(num);
                    break;
                case "c":
                    cat = AnimCategory.BattleAttack;
                    groupLabel = $"Shot Weapon Attack #{num}";
                    break;
                case "d":
                    cat = AnimCategory.BattleAttack;
                    groupLabel = specific ?? $"Melee Attack #{num}";
                    break;
                case "r":
                    cat = AnimCategory.BattleMove;
                    groupLabel = $"Intro / Victory Demo #{num}";
                    break;
                case "e":
                    cat = AnimCategory.SkillAndSp;
                    groupLabel = specific ?? $"SP / Active Skill #{num}";
                    break;
                case "s":
                    cat = AnimCategory.SkillAndSp;
                    groupLabel = $"SP Attack #{num}";
                    break;
                case "v":
                    cat = AnimCategory.SkillAndSp;
                    groupLabel = $"Top Gear Skill #{num}";
                    break;
                case "w":
                    cat = AnimCategory.SkillAndSp;
                    groupLabel = $"Bottom Gear Skill #{num}";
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
                    cat = AnimCategory.SkillAndSp;
                    groupLabel = $"Unique Gear Action #{num}";
                    break;
                default:
                    cat = isHom ? AnimCategory.HomePose : AnimCategory.Other;
                    groupLabel = $"Motion {code}";
                    break;
            }

            // Include variation/group ID suffix succinctly so distinct variants are easy to tell apart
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
                DisplayLabel = label,
                Category = cat,
                IsGearSubClip = isGearSub,
                IsHomeHumanoid = isHom
            };
        }

        public static string DescribeBundleGroup(string groupName, string[] clipPaths)
        {
            if (clipPaths == null || clipPaths.Length == 0)
                return groupName;

            if (clipPaths.Length == 1)
                return Describe(clipPaths[0]).DisplayLabel;

            // Summarize multi-clip pack (e.g. anim_002 -> "Battle Motion Pack #002 (249 clips)")
            string first = Path.GetFileNameWithoutExtension(clipPaths[0]);
            bool hasHom = false, hasBattle = false, hasSp = false;
            foreach (string cp in clipPaths)
            {
                if (cp.IndexOf("_hom", StringComparison.OrdinalIgnoreCase) >= 0) hasHom = true;
                if (cp.IndexOf("anim_b", StringComparison.OrdinalIgnoreCase) >= 0 || cp.IndexOf("anim_a", StringComparison.OrdinalIgnoreCase) >= 0) hasBattle = true;
                if (cp.IndexOf("anim_e", StringComparison.OrdinalIgnoreCase) >= 0 || cp.IndexOf("anim_x", StringComparison.OrdinalIgnoreCase) >= 0 || cp.IndexOf("anim_y", StringComparison.OrdinalIgnoreCase) >= 0) hasSp = true;
            }

            string prefix = hasHom ? "Home Pack" : (hasBattle ? "Battle Pack" : (hasSp ? "Skill/SP Pack" : "Motion Pack"));
            return $"{prefix}: {groupName}";
        }

        private static string LookupExactCode(string code)
        {
            switch (code)
            {
                case "a01": return "Vernier Flight Pose (Idle)";
                case "a02": return "Vernier Flight Pose (Forward)";
                case "a03": return "Vernier Flight Pose (Back)";
                case "a04": return "Vernier Flight Pose (Left)";
                case "a05": return "Vernier Flight Pose (Right)";
                case "a11": return "Vernier Boost Loop";
                case "b17": return "Tag-In Forward";
                case "b18": return "Long Range Stance Pose";
                case "b20": return "Side Step Left";
                case "b21": return "Side Step Right";
                case "b22": return "Stagger / Hit Loop";
                case "b32": return "Victory / Result Idle Loop #1";
                case "b33": return "Victory / Result Idle Loop #2";
                case "b34": return "Victory / Result Idle Loop #3";
                case "b36": return "Tag-Out Back";
                case "b40": return "Battle Hover Idle Loop";
                case "d06": return "Step Forward";
                case "d12": return "Step Back";
                case "e99": return "SP Alt Skill Finish";
                case "x97": return "SP Step Forward";
                case "x98": return "SP Step Back";
                case "x99": return "SP Melee Combo Finish";
                case "y99": return "SP Shot Combo Finish";
                default: return null;
            }
        }

        private static string DescribeBCode(int num)
        {
            if (num >= 1 && num <= 5) return $"Battle Dash / Lean Pose #{num}";
            if (num >= 6 && num <= 10) return $"Battle Dodge / Step #{num}";
            if (num >= 11 && num <= 16) return $"Battle Move / Transition #{num}";
            if (num >= 22 && num <= 28) return $"Hit / Knockback / Demo #{num}";
            if (num >= 29 && num <= 35) return $"Victory / Battle Result #{num}";
            return $"Battle Motion #{num}";
        }
    }
}
