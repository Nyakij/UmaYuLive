using System;
using System.Text;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace Gallop.Live.Cutt
{
    /// <summary>Camera anchors of one character slot, captured from its
    /// <see cref="ILiveTimelineCharactorLocator"/> at a single frame. The solver only reads these
    /// values, so it never touches a live GameObject or <c>Director.instance</c>.</summary>
    public struct CharaCameraAnchors
    {
        public bool present;
        public float heightRatio;
        public float bodyScale;
        public Vector3 formationOffset;
        public Vector3 head;
        public Vector3 waist;
        public Vector3 leftHandWrist;
        public Vector3 rightHandWrist;
        public Vector3 leftHandAttach;
        public Vector3 rightHandAttach;
        public Vector3 chest;
        public Vector3 foot;
        public Vector3 position;
        public Vector3 initialPosition;
        public Vector3 initialHeightHead;
        public Vector3 initialHeightChest;
        public Vector3 initialHeightWaist;
        public Vector3 constHeightHead;
        public Vector3 constHeightChest;
        public Vector3 constHeightWaist;
        public Vector3 constHeightFoot;
    }

    /// <summary>Anchor table of every character slot plus the stage centre, rebuilt once per frame
    /// by <see cref="LiveTimelineControl"/> and passed by value to the solver.</summary>
    public sealed class CharaLocatorSnapshot
    {
        public CharaCameraAnchors[] slots = Array.Empty<CharaCameraAnchors>();
        public Vector3 stageCenter;
    }

    /// <summary>Song-level camera policy, extracted from <c>LiveSongProfile.CharaPos</c> so the
    /// solver stays independent of the profile/Director. The const-height and position flags
    /// default to <c>true</c> at every construction site, which preserves the
    /// pre-Phase-6 behaviour (charaPos always added to those parts) for P0/P1/P2.</summary>
    public struct CameraSolverPolicy
    {
        public bool addCharaPosToZeroFlags;
        public bool addCharaPosToDirectParts;
        public bool addCharaPosToInitHeightParts;
        public bool addCharaPosToConstHeightParts;
        public bool addCharaPosToPositionAndDefaultParts;
    }

    /// <summary>
    /// Pure camera math for the automatic CUTT camera: character anchor averaging per
    /// <see cref="LiveCameraCharaParts"/>, position/look-at key composition, FOV and roll. All
    /// inputs are plain data (timeline sheet + anchor snapshot + policy), so the solver can be
    /// verified without loading a song (see <see cref="VerifyFixture"/>).
    /// </summary>
    public static class LiveCameraSolver
    {
        /// <summary>Version of the fixture schema accepted by <see cref="VerifyFixture"/>.</summary>
        public const int FixtureVersion = 1;

        /// <summary>Authored camera pose at one frame: the active key values, the key frames they
        /// came from and the branch labels used by the CAMERA trace and `dump_state`.</summary>
        public struct CameraPose
        {
            public Vector3 position;
            public Vector3 lookAt;
            public float fov;
            public float roll;
            public int positionKeyFrame;
            public int lookAtKeyFrame;
            public string positionBranch;
            public string lookAtBranch;
        }

        /// <summary>Everything the solver may read for one frame. <see cref="cameraPosition"/> is
        /// the applied camera position used by the look-at degenerate fallback only.</summary>
        public struct CameraSolverInput
        {
            public LiveTimelineWorkSheet sheet;
            public float frame;
            public CharaLocatorSnapshot locator;
            public CameraSolverPolicy policy;
            public Vector3 cameraLayerOffset;
            public Vector3 cameraPosition;
            public bool limitFovForWidth;
            public float baseAspectRatio;
            public float aspectRatio;
        }

        private enum CharaPosAddition
        {
            Never,
            DirectParts,
            InitHeightParts,
            ConstHeightParts,
            PositionParts
        }

        /// <summary>Averages the anchor of every selected character for one camera part, exactly as
        /// the authored CUTT data expects: the zero-flag case returns the stage centre, any other
        /// flag set averages the matching slots and divides only when more than one matched.</summary>
        public static Vector3 SolveCharaAnchor(
            LiveCharaPositionFlag posFlags,
            LiveCameraCharaParts parts,
            Vector3 charaPos,
            Vector3 cameraOffset,
            CharaLocatorSnapshot locator,
            CameraSolverPolicy policy)
        {
            if (locator == null)
            {
                return Vector3.zero;
            }

            if (posFlags == 0)
            {
                return policy.addCharaPosToZeroFlags ? locator.stageCenter + charaPos : locator.stageCenter;
            }

            CharaPosAddition addition = AdditionFor(parts);
            CharaCameraAnchors[] slots = locator.slots;
            Vector3 retPos = Vector3.zero;
            int num = 0;
            for (int i = 0; i < slots.Length; i++)
            {
                if (!slots[i].present || !posFlags.hasFlag((LiveCharaPosition)i))
                {
                    continue;
                }

                retPos += AnchorFor(slots[i], parts);
                // The camera height-layer offset is already resolved against the target body
                // height (LiveTimelineControl.SolveCameraLayerOffset); scaling it again by the
                // slot height ratio would apply the height compensation twice.
                retPos += cameraOffset;
                if (ShouldAddCharaPos(addition, policy))
                {
                    retPos += charaPos;
                }
                num++;
            }

            if (num > 1)
            {
                retPos /= (float)num;
            }
            return retPos;
        }

        /// <summary>Composes a camera position key: base position + branch offset + key offset.</summary>
        public static Vector3 SolvePositionValue(
            LiveTimelineKeyCameraPositionData key,
            CharaLocatorSnapshot locator,
            CameraSolverPolicy policy,
            Vector3 cameraLayerOffset)
        {
            if (key == null)
            {
                return Vector3.zero;
            }

            Vector3 value = key.position;
            switch (key.setType)
            {
                case LiveCameraPositionType.Direct:
                    value += key.posDirect;
                    break;
                case LiveCameraPositionType.Character:
                    value += SolveCharaAnchor(
                        key.charaRelativeBase,
                        key.charaRelativeParts,
                        key.charaPos,
                        cameraLayerOffset,
                        locator,
                        policy);
                    break;
            }
            return value + key.offset;
        }

        /// <summary>Composes a camera look-at key: base position + branch offset + key offset, with
        /// the degenerate direct case falling back along the view axis.</summary>
        public static Vector3 SolveLookAtValue(
            LiveTimelineKeyCameraLookAtData key,
            Vector3 cameraPosition,
            CharaLocatorSnapshot locator,
            CameraSolverPolicy policy,
            Vector3 cameraLayerOffset)
        {
            if (key == null)
            {
                return Vector3.zero;
            }

            Vector3 value = key.position;
            switch (key.lookAtType)
            {
                case LiveCameraLookAtType.Character:
                    value += SolveCharaAnchor(
                        key.lookAtCharaPos,
                        key.lookAtCharaParts,
                        key.charaPos,
                        cameraLayerOffset,
                        locator,
                        policy);
                    break;
                case LiveCameraLookAtType.Direct:
                    if ((value - cameraPosition).sqrMagnitude < 1e-6f)
                    {
                        value = cameraPosition + Vector3.forward * 10f;
                    }
                    break;
            }
            return value + key.offset;
        }

        /// <summary>Interpolates the FOV of the current/next keys and applies the wide-aspect
        /// compensation used by the runtime camera.</summary>
        public static float SolveFov(
            LiveTimelineKeyCameraFovData current,
            LiveTimelineKeyCameraFovData next,
            float frame,
            bool limitForWidth,
            float aspectRatio,
            float baseAspectRatio)
        {
            if (current == null)
            {
                return 0f;
            }

            float fov = current.fov;
            if (next != null && next.interpolateType != LiveCameraInterpolateType.None)
            {
                fov = Lerp(fov, next.fov, LiveTimelineControl.CalculateInterpolationValue(current, next, frame));
            }

            if (limitForWidth && baseAspectRatio > 0f && aspectRatio > baseAspectRatio)
            {
                fov /= aspectRatio / baseAspectRatio;
            }
            return fov;
        }

        /// <summary>Interpolates the camera roll (degrees) of the current/next keys.</summary>
        public static float SolveRoll(
            LiveTimelineKeyCameraRollData current,
            LiveTimelineKeyCameraRollData next,
            float frame)
        {
            if (current == null)
            {
                return 0f;
            }

            float roll = current.degree;
            if (next != null && next.interpolateType != LiveCameraInterpolateType.None)
            {
                roll = Lerp(roll, next.degree, LiveTimelineControl.CalculateInterpolationValue(current, next, frame));
            }
            return roll;
        }

        /// <summary>Evaluates the authored camera pose at the input frame (active keys, no delay
        /// smoothing), together with the branch labels reported by the trace and `dump_state`.</summary>
        public static CameraPose Solve(CameraSolverInput input)
        {
            CameraPose pose = new CameraPose
            {
                positionKeyFrame = -1,
                lookAtKeyFrame = -1,
                positionBranch = "none",
                lookAtBranch = "none"
            };
            if (input.sheet == null)
            {
                return pose;
            }

            LiveTimelineKey posKey = null;
            LiveTimelineKey lookKey = null;
            if (input.sheet.cameraPosKeys != null)
            {
                LiveTimelineControl.FindTimelineKey(out posKey, out _, input.sheet.cameraPosKeys, input.frame);
            }
            if (input.sheet.cameraLookAtKeys != null)
            {
                LiveTimelineControl.FindTimelineKey(out lookKey, out _, input.sheet.cameraLookAtKeys, input.frame);
            }

            LiveTimelineKeyCameraPositionData posData = posKey as LiveTimelineKeyCameraPositionData;
            LiveTimelineKeyCameraLookAtData lookData = lookKey as LiveTimelineKeyCameraLookAtData;

            if (posData != null)
            {
                pose.position = SolvePositionValue(posData, input.locator, input.policy, input.cameraLayerOffset);
                pose.positionKeyFrame = posData.frame;
                pose.positionBranch =
                    $"{posData.setType}:flags={(int)posData.charaRelativeBase},parts={posData.charaRelativeParts}";
            }
            if (lookData != null)
            {
                pose.lookAt = SolveLookAtValue(
                    lookData,
                    input.cameraPosition,
                    input.locator,
                    input.policy,
                    input.cameraLayerOffset);
                pose.lookAtKeyFrame = lookData.frame;
                pose.lookAtBranch =
                    $"{lookData.lookAtType}:flags={(int)lookData.lookAtCharaPos},parts={lookData.lookAtCharaParts}";
            }

            LiveTimelineKey fovKey = null;
            LiveTimelineKey fovNext = null;
            if (input.sheet.cameraFovKeys != null)
            {
                LiveTimelineControl.FindTimelineKey(out fovKey, out fovNext, input.sheet.cameraFovKeys, input.frame);
            }
            pose.fov = SolveFov(
                fovKey as LiveTimelineKeyCameraFovData,
                fovNext as LiveTimelineKeyCameraFovData,
                input.frame,
                input.limitFovForWidth,
                input.aspectRatio,
                input.baseAspectRatio);

            LiveTimelineKey rollKey = null;
            LiveTimelineKey rollNext = null;
            if (input.sheet.cameraRollKeys != null)
            {
                LiveTimelineControl.FindTimelineKey(out rollKey, out rollNext, input.sheet.cameraRollKeys, input.frame);
            }
            pose.roll = SolveRoll(
                rollKey as LiveTimelineKeyCameraRollData,
                rollNext as LiveTimelineKeyCameraRollData,
                input.frame);

            return pose;
        }

        /// <summary>Outcome of <see cref="VerifyFixture"/>: number of matching/mismatching cases and
        /// a human-readable report.</summary>
        public struct FixtureResult
        {
            public int passed;
            public int failed;
            public string report;
        }

        /// <summary>Checks the solver against a fixture JSON document (schema version
        /// <see cref="FixtureVersion"/>): anchor, position, look-at, FOV and roll cases.</summary>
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

            float tolerance = root.Value<float?>("tolerance") ?? 0.001f;
            VerifyAnchorCases(root["anchor_cases"] as JArray, tolerance, sb, ref result);
            VerifyPositionCases(root["position_cases"] as JArray, tolerance, sb, ref result);
            VerifyLookAtCases(root["look_at_cases"] as JArray, tolerance, sb, ref result);
            VerifyFovCases(root["fov_cases"] as JArray, tolerance, sb, ref result);
            VerifyRollCases(root["roll_cases"] as JArray, tolerance, sb, ref result);

            sb.AppendLine($"camera solver fixture: {result.passed} passed, {result.failed} failed");
            result.report = sb.ToString();
            return result;
        }

        private static void VerifyAnchorCases(JArray cases, float tolerance, StringBuilder sb, ref FixtureResult result)
        {
            if (cases == null) return;
            foreach (JToken token in cases)
            {
                if (!(token is JObject item)) continue;
                string name = item.Value<string>("name") ?? "anchor";
                CharaLocatorSnapshot locator = ParseSnapshot(item);
                CameraSolverPolicy policy = ParsePolicy(item["policy"]);
                Vector3 actual = SolveCharaAnchor(
                    (LiveCharaPositionFlag)(item.Value<int?>("pos_flags") ?? 0),
                    ParseParts(item.Value<string>("parts")),
                    ParseVector(item["chara_pos"], Vector3.zero),
                    ParseVector(item["camera_offset"], Vector3.zero),
                    locator,
                    policy);
                ReportCase(name, ParseVector(item["expected"], Vector3.zero), actual, tolerance, sb, ref result);
            }
        }

        private static void VerifyPositionCases(JArray cases, float tolerance, StringBuilder sb, ref FixtureResult result)
        {
            if (cases == null) return;
            foreach (JToken token in cases)
            {
                if (!(token is JObject item)) continue;
                string name = item.Value<string>("name") ?? "position";
                JObject key = item["key"] as JObject;
                LiveTimelineKeyCameraPositionData data = new LiveTimelineKeyCameraPositionData
                {
                    setType = key.Value<string>("type") == "Direct"
                        ? LiveCameraPositionType.Direct
                        : LiveCameraPositionType.Character,
                    position = ParseVector(key["position"], Vector3.zero),
                    charaPos = ParseVector(key["chara_pos"], Vector3.zero),
                    posDirect = ParseVector(key["pos_direct"], Vector3.zero),
                    offset = ParseVector(key["offset"], Vector3.zero),
                    charaRelativeBase = (LiveCharaPositionFlag)(key.Value<int?>("flags") ?? 0),
                    charaRelativeParts = ParseParts(key.Value<string>("parts"))
                };
                Vector3 actual = SolvePositionValue(
                    data,
                    ParseSnapshot(item),
                    ParsePolicy(item["policy"]),
                    ParseVector(item["camera_offset"], Vector3.zero));
                ReportCase(name, ParseVector(item["expected"], Vector3.zero), actual, tolerance, sb, ref result);
            }
        }

        private static void VerifyLookAtCases(JArray cases, float tolerance, StringBuilder sb, ref FixtureResult result)
        {
            if (cases == null) return;
            foreach (JToken token in cases)
            {
                if (!(token is JObject item)) continue;
                string name = item.Value<string>("name") ?? "look_at";
                JObject key = item["key"] as JObject;
                LiveTimelineKeyCameraLookAtData data = new LiveTimelineKeyCameraLookAtData
                {
                    lookAtType = key.Value<string>("type") == "Direct"
                        ? LiveCameraLookAtType.Direct
                        : LiveCameraLookAtType.Character,
                    position = ParseVector(key["position"], Vector3.zero),
                    charaPos = ParseVector(key["chara_pos"], Vector3.zero),
                    offset = ParseVector(key["offset"], Vector3.zero),
                    lookAtCharaPos = (LiveCharaPositionFlag)(key.Value<int?>("flags") ?? 0),
                    lookAtCharaParts = ParseParts(key.Value<string>("parts"))
                };
                Vector3 actual = SolveLookAtValue(
                    data,
                    ParseVector(item["camera_position"], Vector3.zero),
                    ParseSnapshot(item),
                    ParsePolicy(item["policy"]),
                    ParseVector(item["camera_offset"], Vector3.zero));
                ReportCase(name, ParseVector(item["expected"], Vector3.zero), actual, tolerance, sb, ref result);
            }
        }

        private static void VerifyFovCases(JArray cases, float tolerance, StringBuilder sb, ref FixtureResult result)
        {
            if (cases == null) return;
            foreach (JToken token in cases)
            {
                if (!(token is JObject item)) continue;
                string name = item.Value<string>("name") ?? "fov";
                LiveTimelineKeyCameraFovData current = ParseFovKey(item["current"]);
                LiveTimelineKeyCameraFovData next = ParseFovKey(item["next"]);
                float actual = SolveFov(
                    current,
                    next,
                    item.Value<float?>("frame") ?? 0f,
                    item.Value<bool?>("limit_for_width") ?? false,
                    item.Value<float?>("aspect_ratio") ?? 1f,
                    item.Value<float?>("base_aspect_ratio") ?? 1f);
                ReportScalar(name, item.Value<float?>("expected") ?? 0f, actual, tolerance, sb, ref result);
            }
        }

        private static void VerifyRollCases(JArray cases, float tolerance, StringBuilder sb, ref FixtureResult result)
        {
            if (cases == null) return;
            foreach (JToken token in cases)
            {
                if (!(token is JObject item)) continue;
                string name = item.Value<string>("name") ?? "roll";
                float actual = SolveRoll(
                    ParseRollKey(item["current"]),
                    ParseRollKey(item["next"]),
                    item.Value<float?>("frame") ?? 0f);
                ReportScalar(name, item.Value<float?>("expected") ?? 0f, actual, tolerance, sb, ref result);
            }
        }

        private static LiveTimelineKeyCameraFovData ParseFovKey(JToken token)
        {
            if (!(token is JObject obj)) return null;
            return new LiveTimelineKeyCameraFovData
            {
                fov = obj.Value<float?>("fov") ?? 0f,
                frame = obj.Value<int?>("frame") ?? 0,
                interpolateType = (LiveCameraInterpolateType)(obj.Value<int?>("interpolate") ?? 0)
            };
        }

        private static LiveTimelineKeyCameraRollData ParseRollKey(JToken token)
        {
            if (!(token is JObject obj)) return null;
            return new LiveTimelineKeyCameraRollData
            {
                degree = obj.Value<float?>("degree") ?? 0f,
                frame = obj.Value<int?>("frame") ?? 0,
                interpolateType = (LiveCameraInterpolateType)(obj.Value<int?>("interpolate") ?? 0)
            };
        }

        private static CharaLocatorSnapshot ParseSnapshot(JObject item)
        {
            CharaLocatorSnapshot locator = new CharaLocatorSnapshot
            {
                stageCenter = ParseVector(item["stage_center"], Vector3.zero)
            };
            JArray slots = item["slots"] as JArray;
            if (slots == null)
            {
                return locator;
            }

            locator.slots = new CharaCameraAnchors[slots.Count];
            for (int i = 0; i < slots.Count; i++)
            {
                JObject slot = slots[i] as JObject;
                if (slot == null) continue;

                locator.slots[i] = new CharaCameraAnchors
                {
                    present = slot.Value<bool?>("present") ?? true,
                    heightRatio = slot.Value<float?>("height_ratio") ?? 1f,
                    formationOffset = ParseVector(slot["formation_offset"], Vector3.zero),
                    head = ParseVector(slot["head"], Vector3.zero),
                    waist = ParseVector(slot["waist"], Vector3.zero),
                    leftHandWrist = ParseVector(slot["left_hand_wrist"], Vector3.zero),
                    rightHandWrist = ParseVector(slot["right_hand_wrist"], Vector3.zero),
                    leftHandAttach = ParseVector(slot["left_hand_attach"], Vector3.zero),
                    rightHandAttach = ParseVector(slot["right_hand_attach"], Vector3.zero),
                    chest = ParseVector(slot["chest"], Vector3.zero),
                    foot = ParseVector(slot["foot"], Vector3.zero),
                    position = ParseVector(slot["position"], Vector3.zero),
                    initialPosition = ParseVector(slot["initial_position"], Vector3.zero),
                    initialHeightHead = ParseVector(slot["initial_height_head"], Vector3.zero),
                    initialHeightChest = ParseVector(slot["initial_height_chest"], Vector3.zero),
                    initialHeightWaist = ParseVector(slot["initial_height_waist"], Vector3.zero),
                    constHeightHead = ParseVector(slot["const_height_head"], Vector3.zero),
                    constHeightChest = ParseVector(slot["const_height_chest"], Vector3.zero),
                    constHeightWaist = ParseVector(slot["const_height_waist"], Vector3.zero),
                    constHeightFoot = ParseVector(slot["const_height_foot"], Vector3.zero)
                };
            }
            return locator;
        }

        private static CameraSolverPolicy ParsePolicy(JToken token)
        {
            if (!(token is JObject obj))
            {
                return new CameraSolverPolicy
                {
                    addCharaPosToConstHeightParts = true,
                    addCharaPosToPositionAndDefaultParts = true
                };
            }
            return new CameraSolverPolicy
            {
                addCharaPosToZeroFlags = obj.Value<bool?>("add_to_zero_flags") ?? false,
                addCharaPosToDirectParts = obj.Value<bool?>("add_to_direct_parts") ?? false,
                addCharaPosToInitHeightParts = obj.Value<bool?>("add_to_init_height_parts") ?? false,
                addCharaPosToConstHeightParts = obj.Value<bool?>("add_to_const_height_parts") ?? true,
                addCharaPosToPositionAndDefaultParts =
                    obj.Value<bool?>("add_to_position_and_default") ?? true
            };
        }

        private static Vector3 ParseVector(JToken token, Vector3 fallback)
        {
            if (!(token is JArray array) || array.Count < 3)
            {
                return fallback;
            }
            return new Vector3(array[0].Value<float>(), array[1].Value<float>(), array[2].Value<float>());
        }

        private static LiveCameraCharaParts ParseParts(string name)
        {
            if (string.IsNullOrEmpty(name))
            {
                return LiveCameraCharaParts.Max;
            }
            return Enum.TryParse(name, ignoreCase: true, out LiveCameraCharaParts parts)
                ? parts
                : LiveCameraCharaParts.Max;
        }

        private static void ReportCase(
            string name,
            Vector3 expected,
            Vector3 actual,
            float tolerance,
            StringBuilder sb,
            ref FixtureResult result)
        {
            bool ok = (expected - actual).magnitude <= tolerance;
            ReportLine(name, ok, expected.ToString("F4"), actual.ToString("F4"), sb, ref result);
        }

        private static void ReportScalar(
            string name,
            float expected,
            float actual,
            float tolerance,
            StringBuilder sb,
            ref FixtureResult result)
        {
            bool ok = Mathf.Abs(expected - actual) <= tolerance;
            ReportLine(name, ok, expected.ToString("F4"), actual.ToString("F4"), sb, ref result);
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

        private static CharaPosAddition AdditionFor(LiveCameraCharaParts parts)
        {
            switch (parts)
            {
                case LiveCameraCharaParts.Face:
                case LiveCameraCharaParts.Waist:
                case LiveCameraCharaParts.LeftHandWrist:
                case LiveCameraCharaParts.RightHandAttach:
                case LiveCameraCharaParts.Chest:
                case LiveCameraCharaParts.Foot:
                case LiveCameraCharaParts.RightHandWrist:
                case LiveCameraCharaParts.LeftHandAttach:
                    return CharaPosAddition.DirectParts;
                case LiveCameraCharaParts.InitFaceHeight:
                case LiveCameraCharaParts.InitWaistHeight:
                case LiveCameraCharaParts.InitChestHeight:
                case LiveCameraCharaParts.InitialHeightFace:
                case LiveCameraCharaParts.InitialHeightChest:
                case LiveCameraCharaParts.InitialHeightWaist:
                    return CharaPosAddition.InitHeightParts;
                case LiveCameraCharaParts.ConstFaceHeight:
                case LiveCameraCharaParts.ConstChestHeight:
                case LiveCameraCharaParts.ConstWaistHeight:
                case LiveCameraCharaParts.ConstFootHeight:
                    return CharaPosAddition.ConstHeightParts;
                case LiveCameraCharaParts.Position:
                case LiveCameraCharaParts.PositionWithoutOffset:
                case LiveCameraCharaParts.Max:
                    return CharaPosAddition.PositionParts;
                default:
                    return CharaPosAddition.Never;
            }
        }

        private static bool ShouldAddCharaPos(CharaPosAddition addition, CameraSolverPolicy policy)
        {
            switch (addition)
            {
                case CharaPosAddition.DirectParts:
                    return policy.addCharaPosToDirectParts;
                case CharaPosAddition.InitHeightParts:
                    return policy.addCharaPosToInitHeightParts;
                case CharaPosAddition.ConstHeightParts:
                    return policy.addCharaPosToConstHeightParts;
                case CharaPosAddition.PositionParts:
                    return policy.addCharaPosToPositionAndDefaultParts;
                default:
                    return true;
            }
        }

        private static Vector3 AnchorFor(CharaCameraAnchors slot, LiveCameraCharaParts parts)
        {
            switch (parts)
            {
                case LiveCameraCharaParts.Face:
                    return slot.head;
                case LiveCameraCharaParts.Waist:
                    return slot.waist;
                case LiveCameraCharaParts.LeftHandWrist:
                    return slot.leftHandWrist;
                case LiveCameraCharaParts.RightHandAttach:
                    return slot.rightHandAttach;
                case LiveCameraCharaParts.Chest:
                    return slot.chest;
                case LiveCameraCharaParts.Foot:
                    return slot.foot;
                case LiveCameraCharaParts.InitFaceHeight:
                case LiveCameraCharaParts.InitialHeightFace:
                    return slot.initialHeightHead;
                case LiveCameraCharaParts.InitWaistHeight:
                case LiveCameraCharaParts.InitialHeightWaist:
                    return slot.initialHeightWaist;
                case LiveCameraCharaParts.InitChestHeight:
                case LiveCameraCharaParts.InitialHeightChest:
                    return slot.initialHeightChest;
                case LiveCameraCharaParts.RightHandWrist:
                    return slot.rightHandWrist;
                case LiveCameraCharaParts.LeftHandAttach:
                    return slot.leftHandAttach;
                case LiveCameraCharaParts.ConstFaceHeight:
                    return slot.constHeightHead;
                case LiveCameraCharaParts.ConstChestHeight:
                    return slot.constHeightChest;
                case LiveCameraCharaParts.ConstWaistHeight:
                    return slot.constHeightWaist;
                case LiveCameraCharaParts.ConstFootHeight:
                    return slot.constHeightFoot;
                case LiveCameraCharaParts.Position:
                    return slot.position;
                case LiveCameraCharaParts.PositionWithoutOffset:
                    return slot.position - slot.formationOffset;
                case LiveCameraCharaParts.Max:
                default:
                    return slot.initialPosition;
            }
        }

        private static float Lerp(float a, float b, float t)
        {
            return a + (b - a) * t;
        }

#if UNITY_EDITOR
        [UnityEditor.MenuItem("Tools/UmaYu Live/Verify Camera Solver Fixture")]
        private static void VerifyFixtureFromDialog()
        {
            string path = UnityEditor.EditorUtility.OpenFilePanel(
                "Select camera solver fixture",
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
