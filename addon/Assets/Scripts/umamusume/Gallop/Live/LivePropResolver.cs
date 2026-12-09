using System;
using System.Collections.Generic;
using System.Text;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace Gallop.Live.Cutt
{
    /// <summary>One character slot as plain data: the resolver's view of a lineup member.
    /// <see cref="present"/> mirrors a non-null <c>CharaContainerScript</c> entry, so the
    /// resolver never touches a live GameObject.</summary>
    public struct CharaPropSlot
    {
        public bool present;
        public bool hasCharaEntry;
        public int charaId;
        public string costumeId;
    }

    /// <summary>Everything the resolver may read for one character prop: the authored CUTT prop
    /// entry, the current lineup snapshot and an asset-existence probe supplied by the caller
    /// (the Director passes its AssetBundle lookup).</summary>
    public sealed class PropResolverInput
    {
        public LiveTimelinePropsSettings.PropsDataGroup prop;
        public CharaPropSlot[] lineup = Array.Empty<CharaPropSlot>();
        public Func<string, bool> assetExists;
    }

    /// <summary>
    /// Pure character-prop resolution: prefab naming (full-detail live variant vs collapsed
    /// item), target-slot selection from the authored condition groups and the per-slot
    /// conditions themselves. All inputs are plain data, so the rules can be verified without
    /// loading a song (see <see cref="VerifyFixture"/>).
    /// </summary>
    public static class LivePropResolver
    {
        /// <summary>Version of the fixture schema accepted by <see cref="VerifyFixture"/>.</summary>
        public const int FixtureVersion = 1;

        /// <summary>Resolves the prefab name for a live prop, preferring the authored name and
        /// then the full-detail live stage variant (pfb_toon_prop) when the asset lookup finds
        /// it, falling back to the collapsed item (pfb_chr_prop).</summary>
        public static string ResolvePrefabName(PropResolverInput input)
        {
            LiveTimelinePropsSettings.PropsDataGroup prop = input != null ? input.prop : null;
            if (prop == null) return null;
            if (!string.IsNullOrEmpty(prop.propsName)) return prop.propsName;
            if (prop.charaPropsMajorId <= 0) return null;

            string toonPrefab = $"pfb_toon_prop{prop.charaPropsMajorId:D4}_{prop.charaPropsMinorId:D2}";
            if (input.assetExists != null && input.assetExists(toonPrefab))
            {
                return toonPrefab;
            }

            return $"pfb_chr_prop{prop.charaPropsMajorId:D4}_{prop.charaPropsMinorId:D2}";
        }

        /// <summary>Resolves which standing positions a character prop applies to: props with no
        /// usable condition group attach to every present member, otherwise a member is picked
        /// when any condition group matches.</summary>
        public static List<int> CollectTargets(PropResolverInput input)
        {
            var targets = new List<int>();
            if (input == null || input.prop == null || input.lineup == null)
            {
                return targets;
            }

            bool hasConditions = HasConditionGroups(input.prop);
            for (int slot = 0; slot < input.lineup.Length; slot++)
            {
                if (!input.lineup[slot].present) continue;
                if (!hasConditions || MatchesAnyConditionGroup(input.prop, input.lineup, slot))
                {
                    targets.Add(slot);
                }
            }
            return targets;
        }

        /// <summary>True when the prop carries at least one usable condition group; invalid or
        /// empty groups do not constrain the prop.</summary>
        public static bool HasConditionGroups(LiveTimelinePropsSettings.PropsDataGroup prop)
        {
            if (prop == null || prop.propsConditionGroup == null) return false;
            for (int i = 0; i < prop.propsConditionGroup.Length; i++)
            {
                var group = prop.propsConditionGroup[i];
                if (group != null && !group.IsInvalid &&
                    group.propsConditionData != null && group.propsConditionData.Length > 0)
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Evaluates whether a character matches the prop's condition groups.
        /// Distinct condition categories (CharaPosition, CharaId, DressId) are combined with AND logic,
        /// while multiple groups of the same category (e.g. Position 6 vs Position 7) evaluate as OR alternatives.
        /// </summary>
        public static bool MatchesAnyConditionGroup(
            LiveTimelinePropsSettings.PropsDataGroup prop,
            CharaPropSlot[] lineup,
            int slot)
        {
            if (prop == null || prop.propsConditionGroup == null || prop.propsConditionGroup.Length == 0)
                return true;

            CharaPropSlot container = lineup != null && slot >= 0 && slot < lineup.Length
                ? lineup[slot]
                : default;

            bool hasPositionGroup = false;
            bool positionMatched = false;
            bool hasCharaIdGroup = false;
            bool charaIdMatched = false;
            bool hasDressIdGroup = false;
            bool dressIdMatched = false;

            for (int g = 0; g < prop.propsConditionGroup.Length; g++)
            {
                var group = prop.propsConditionGroup[g];
                if (group == null || group.IsInvalid ||
                    group.propsConditionData == null || group.propsConditionData.Length == 0)
                {
                    continue;
                }

                bool requiresAll = group.satisfiesAllConditions;
                bool groupMatched = requiresAll;
                LiveTimelinePropsSettings.PropsConditionType dominantType = LiveTimelinePropsSettings.PropsConditionType.Default;

                for (int c = 0; c < group.propsConditionData.Length; c++)
                {
                    var condition = group.propsConditionData[c];
                    if (condition == null) continue;

                    if (dominantType == LiveTimelinePropsSettings.PropsConditionType.Default)
                        dominantType = condition.Type;

                    bool conditionMatched = MatchesCondition(condition, slot, container);
                    if (requiresAll && !conditionMatched)
                    {
                        groupMatched = false;
                        break;
                    }
                    if (!requiresAll && conditionMatched)
                    {
                        groupMatched = true;
                        break;
                    }
                }

                switch (dominantType)
                {
                    case LiveTimelinePropsSettings.PropsConditionType.CharaPosition:
                        hasPositionGroup = true;
                        if (groupMatched) positionMatched = true;
                        break;
                    case LiveTimelinePropsSettings.PropsConditionType.CharaId:
                        hasCharaIdGroup = true;
                        if (groupMatched) charaIdMatched = true;
                        break;
                    case LiveTimelinePropsSettings.PropsConditionType.DressId:
                        hasDressIdGroup = true;
                        if (groupMatched) dressIdMatched = true;
                        break;
                    default:
                        if (!groupMatched) return false;
                        break;
                }
            }

            if (hasPositionGroup && !positionMatched) return false;
            if (hasCharaIdGroup && !charaIdMatched) return false;
            if (hasDressIdGroup && !dressIdMatched) return false;

            return true;
        }

        /// <summary>Solves one authored condition against a slot snapshot; an unknown condition
        /// type places no constraint (matching the CUTT data behaviour).</summary>
        public static bool MatchesCondition(
            LiveTimelinePropsSettings.PropsConditionData condition,
            int slot,
            CharaPropSlot container)
        {
            switch (condition.Type)
            {
                case LiveTimelinePropsSettings.PropsConditionType.CharaPosition:
                    return slot == condition.Value;
                case LiveTimelinePropsSettings.PropsConditionType.CharaId:
                    return container.present && container.hasCharaEntry &&
                        container.charaId == condition.Value;
                case LiveTimelinePropsSettings.PropsConditionType.DressId:
                    return container.present && MatchesDressId(container.costumeId, condition.Value);
                default:
                    return true;
            }
        }

        /// <summary>Best-effort dress-id match: compares the condition value against the
        /// numeric segments of the costume id the slot was loaded with (e.g. "0009_00_00").</summary>
        public static bool MatchesDressId(string costumeId, int dressId)
        {
            if (string.IsNullOrEmpty(costumeId))
                return false;

            foreach (string segment in costumeId.Split('_'))
            {
                if (int.TryParse(segment, out int value) && value == dressId)
                    return true;
            }
            return false;
        }

        /// <summary>Outcome of <see cref="VerifyFixture"/>: number of matching/mismatching cases and
        /// a human-readable report.</summary>
        public struct FixtureResult
        {
            public int passed;
            public int failed;
            public string report;
        }

        /// <summary>Checks the resolver against a fixture JSON document (schema version
        /// <see cref="FixtureVersion"/>): prefab-name and target-slot cases.</summary>
        public static FixtureResult VerifyFixture(string json)
        {
            StringBuilder sb = new StringBuilder();
            FixtureResult result = new FixtureResult { report = string.Empty, passed = 0, failed = 0 };
            JObject root;
            try
            {
                root = JObject.Parse(json);
            }
            catch (Exception ex)
            {
                result.failed = 1;
                result.report = "fixture parse error: " + ex.Message;
                return result;
            }

            int version = root.Value<int?>("fixture_version") ?? 0;
            if (version != FixtureVersion)
            {
                result.failed = 1;
                result.report = $"unsupported fixture_version {version} (expected {FixtureVersion})";
                return result;
            }

            VerifyPrefabCases(root["prefab_cases"] as JArray, sb, ref result);
            VerifyTargetCases(root["target_cases"] as JArray, sb, ref result);

            sb.AppendLine($"prop resolver fixture: {result.passed} passed, {result.failed} failed");
            result.report = sb.ToString();
            return result;
        }

        private static void VerifyPrefabCases(JArray cases, StringBuilder sb, ref FixtureResult result)
        {
            if (cases == null) return;
            foreach (JToken token in cases)
            {
                if (!(token is JObject item)) continue;
                string name = item.Value<string>("name") ?? "prefab";
                string expected = item.Value<string>("expected");
                string actual = ResolvePrefabName(ParseInput(item));
                ReportLine(name, string.Equals(expected, actual, StringComparison.Ordinal),
                    expected ?? "null", actual ?? "null", sb, ref result);
            }
        }

        private static void VerifyTargetCases(JArray cases, StringBuilder sb, ref FixtureResult result)
        {
            if (cases == null) return;
            foreach (JToken token in cases)
            {
                if (!(token is JObject item)) continue;
                string name = item.Value<string>("name") ?? "targets";
                List<int> actual = CollectTargets(ParseInput(item));
                List<int> expected = ParseSlots(item["expected"] as JArray);
                ReportLine(name, SameSlots(expected, actual),
                    DescribeSlots(expected), DescribeSlots(actual), sb, ref result);
            }
        }

        private static PropResolverInput ParseInput(JObject item)
        {
            return new PropResolverInput
            {
                prop = ParseProp(item["prop"] as JObject),
                lineup = ParseLineup(item["lineup"] as JArray),
                assetExists = ParseAssetLookup(item["assets"] as JArray)
            };
        }

        private static LiveTimelinePropsSettings.PropsDataGroup ParseProp(JObject obj)
        {
            if (obj == null) return null;
            return new LiveTimelinePropsSettings.PropsDataGroup
            {
                propsName = obj.Value<string>("props_name"),
                isCharaProps = true,
                charaPropsMajorId = obj.Value<int?>("major") ?? 0,
                charaPropsMinorId = obj.Value<int?>("minor") ?? 0,
                propsConditionGroup = ParseGroups(obj["conditions"] as JArray)
            };
        }

        private static LiveTimelinePropsSettings.PropsConditionGroup[] ParseGroups(JArray array)
        {
            if (array == null) return null;

            var groups = new LiveTimelinePropsSettings.PropsConditionGroup[array.Count];
            for (int i = 0; i < array.Count; i++)
            {
                JObject obj = array[i] as JObject;
                if (obj == null) continue;

                groups[i] = new LiveTimelinePropsSettings.PropsConditionGroup
                {
                    satisfiesAllConditions = obj.Value<bool?>("all") ?? false,
                    IsInvalid = obj.Value<bool?>("invalid") ?? false,
                    propsConditionData = ParseConditions(obj["conditions"] as JArray)
                };
            }
            return groups;
        }

        private static LiveTimelinePropsSettings.PropsConditionData[] ParseConditions(JArray array)
        {
            if (array == null) return null;

            var conditions = new LiveTimelinePropsSettings.PropsConditionData[array.Count];
            for (int i = 0; i < array.Count; i++)
            {
                JObject obj = array[i] as JObject;
                if (obj == null) continue;

                conditions[i] = new LiveTimelinePropsSettings.PropsConditionData
                {
                    Type = ParseConditionType(obj["type"]),
                    Value = obj.Value<int?>("value") ?? 0
                };
            }
            return conditions;
        }

        private static LiveTimelinePropsSettings.PropsConditionType ParseConditionType(JToken token)
        {
            if (token == null) return LiveTimelinePropsSettings.PropsConditionType.Default;
            if (token.Type == JTokenType.Integer)
            {
                return (LiveTimelinePropsSettings.PropsConditionType)(int)token;
            }
            return Enum.TryParse(token.Value<string>(), ignoreCase: true,
                out LiveTimelinePropsSettings.PropsConditionType type)
                ? type
                : LiveTimelinePropsSettings.PropsConditionType.Default;
        }

        private static CharaPropSlot[] ParseLineup(JArray array)
        {
            if (array == null) return Array.Empty<CharaPropSlot>();

            var lineup = new CharaPropSlot[array.Count];
            for (int i = 0; i < array.Count; i++)
            {
                JObject obj = array[i] as JObject;
                if (obj == null) continue;

                bool hasCharaId = obj["chara_id"] != null;
                lineup[i] = new CharaPropSlot
                {
                    present = obj.Value<bool?>("present") ?? true,
                    hasCharaEntry = obj.Value<bool?>("has_chara_entry") ?? hasCharaId,
                    charaId = obj.Value<int?>("chara_id") ?? 0,
                    costumeId = obj.Value<string>("costume")
                };
            }
            return lineup;
        }

        private static Func<string, bool> ParseAssetLookup(JArray array)
        {
            if (array == null) return null;

            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (JToken token in array)
            {
                string name = token.Value<string>();
                if (!string.IsNullOrEmpty(name)) names.Add(name);
            }
            return names.Contains;
        }

        private static List<int> ParseSlots(JArray array)
        {
            var slots = new List<int>();
            if (array == null) return slots;
            foreach (JToken token in array)
            {
                slots.Add(token.Value<int>());
            }
            return slots;
        }

        private static bool SameSlots(List<int> expected, List<int> actual)
        {
            if (expected.Count != actual.Count) return false;
            for (int i = 0; i < expected.Count; i++)
            {
                if (expected[i] != actual[i]) return false;
            }
            return true;
        }

        private static string DescribeSlots(List<int> slots)
        {
            return slots.Count == 0 ? "[]" : "[" + string.Join(",", slots) + "]";
        }

        private static void ReportLine(
            string name,
            bool ok,
            string expected,
            string actual,
            StringBuilder sb,
            ref FixtureResult result)
        {
            if (ok)
            {
                result.passed++;
                sb.AppendLine($"PASS {name}");
            }
            else
            {
                result.failed++;
                sb.AppendLine($"FAIL {name} expected={expected} actual={actual}");
            }
        }

#if UNITY_EDITOR
        [UnityEditor.MenuItem("Tools/UmaYu Live/Verify Prop Resolver Fixture")]
        private static void VerifyFixtureFromDialog()
        {
            string path = UnityEditor.EditorUtility.OpenFilePanel(
                "Select prop resolver fixture",
                string.Empty,
                "json");
            if (string.IsNullOrEmpty(path))
            {
                return;
            }

            FixtureResult result = VerifyFixture(System.IO.File.ReadAllText(path));
            Debug.Log(result.report);
        }
#endif
    }
}
