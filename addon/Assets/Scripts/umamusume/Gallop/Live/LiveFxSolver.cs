using System;
using System.Collections.Generic;
using System.Text;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace Gallop.Live.Cutt
{
    /// <summary>Stage-effect layer a timeline track belongs to. Mirrors the four master
    /// switches exposed by the UmaYu bridge.</summary>
    public enum FxLayerKind
    {
        Stage,
        Cyalume,
        Monitor,
        Laser
    }

    /// <summary>The four FX master switches as plain data, so the solver never reads a
    /// <c>Director</c> property. Layers keep running on the authored timeline when enabled and
    /// stay inert when disabled.</summary>
    public struct FxSolverToggles
    {
        public bool stage;
        public bool cyalume;
        public bool monitor;
        public bool laser;

        public static FxSolverToggles AllEnabled
        {
            get { return new FxSolverToggles { stage = true, cyalume = true, monitor = true, laser = true }; }
        }

        public bool IsEnabled(FxLayerKind kind)
        {
            switch (kind)
            {
                case FxLayerKind.Stage: return stage;
                case FxLayerKind.Cyalume: return cyalume;
                case FxLayerKind.Monitor: return monitor;
                case FxLayerKind.Laser: return laser;
                default: return false;
            }
        }

        public FxSolverToggles With(FxLayerKind kind, bool enabled)
        {
            FxSolverToggles result = this;
            switch (kind)
            {
                case FxLayerKind.Stage: result.stage = enabled; break;
                case FxLayerKind.Cyalume: result.cyalume = enabled; break;
                case FxLayerKind.Monitor: result.monitor = enabled; break;
                case FxLayerKind.Laser: result.laser = enabled; break;
            }
            return result;
        }
    }

    /// <summary>One authored key of an FX track, reduced to the primitives the solver needs: the
    /// frame it starts at, how it interpolates to the next key, and the layer-specific intensity
    /// and pattern values evaluated at that key.</summary>
    public struct FxKeyDefinition
    {
        public int frame;
        public int interpolateType;
        public float power;
        public int pattern;
    }

    /// <summary>One authored FX track (a group entry of a worksheet FX list) as plain data.</summary>
    public sealed class FxTrackDefinition
    {
        public string name;
        public FxLayerKind layer;
        public bool disabled;
        public bool playModeAllowed = true;
        public FxKeyDefinition[] keys = Array.Empty<FxKeyDefinition>();
    }

    /// <summary>Result of evaluating one track at a frame: whether a key governs the frame, the
    /// key pair used for interpolation, and the evaluated intensity/pattern. When the track is
    /// not active <see cref="reason"/> names why.</summary>
    public struct FxTrackEvaluation
    {
        public string name;
        public FxLayerKind layer;
        public bool active;
        public int currentKeyFrame;
        public int nextKeyFrame;
        public float progress;
        public float intensity;
        public int pattern;
        public string reason;
    }

    /// <summary>Result of evaluating one FX layer at a frame: master switch, authored occupancy
    /// and the strongest active track (used for the diagnostics trace).</summary>
    public sealed class FxLayerEvaluation
    {
        public FxLayerKind kind;
        public bool masterEnabled;
        public int trackCount;
        public int keyedCount;
        public float intensity;
        public int pattern;
        public readonly List<FxTrackEvaluation> tracks = new List<FxTrackEvaluation>();
    }

    /// <summary>Everything the solver reads: authored FX tracks, the playback time in seconds and
    /// the four master switches.</summary>
    public sealed class FxSolverInput
    {
        public FxTrackDefinition[] tracks = Array.Empty<FxTrackDefinition>();
        public float time;
        public FxSolverToggles toggles = FxSolverToggles.AllEnabled;
    }

    /// <summary>
    /// Pure per-frame evaluation of the authored FX tracks: which tracks hold a governing key,
    /// what intensity and pattern they evaluate to, and whether the master switch lets the layer
    /// run. All inputs are plain data, so the rules can be verified without loading a song (see
    /// <see cref="VerifyFixture"/>).
    /// </summary>
    public static class LiveFxSolver
    {
        /// <summary>Version of the fixture schema accepted by <see cref="VerifyFixture"/>.</summary>
        public const int FixtureVersion = 1;

        private const float kFramesPerSecond = 60f;

        /// <summary>Evaluates every layer at the input time. The result always contains one entry
        /// per <see cref="FxLayerKind"/> in enum order.</summary>
        public static List<FxLayerEvaluation> Solve(FxSolverInput input)
        {
            var layers = new List<FxLayerEvaluation>(4)
            {
                EvaluateLayer(input, FxLayerKind.Stage),
                EvaluateLayer(input, FxLayerKind.Cyalume),
                EvaluateLayer(input, FxLayerKind.Monitor),
                EvaluateLayer(input, FxLayerKind.Laser)
            };
            return layers;
        }

        /// <summary>Evaluates one layer at the input time.</summary>
        public static FxLayerEvaluation SolveLayer(FxSolverInput input, FxLayerKind kind)
        {
            return EvaluateLayer(input, kind);
        }

        /// <summary>Counts the authored tracks of one layer and how many resolve a governing key at
        /// the input frame. List gates are intentionally ignored: this mirrors the pre-existing
        /// trace counter, which reports authored occupancy rather than blocked tracks.</summary>
        public static void CountLayer(FxSolverInput input, FxLayerKind kind, out int tracks, out int keyed)
        {
            tracks = 0;
            keyed = 0;
            if (input == null || input.tracks == null) return;

            float frame = input.time * kFramesPerSecond;
            for (int i = 0; i < input.tracks.Length; i++)
            {
                FxTrackDefinition track = input.tracks[i];
                if (track == null || track.layer != kind) continue;
                if (track.keys == null || track.keys.Length == 0) continue;

                tracks++;
                if (FindKeyIndex(track.keys, frame) >= 0) keyed++;
            }
        }

        /// <summary>Projects the authored worksheet FX lists into plain solver tracks. Groups
        /// without keys are skipped, matching the authored-occupancy definition used by the
        /// bridge diagnostics.</summary>
        public static FxSolverInput BuildInput(
            List<LiveTimelineWorkSheet> worksheets,
            float time,
            TimelinePlayerMode playMode,
            FxSolverToggles toggles)
        {
            var input = new FxSolverInput { time = time, toggles = toggles };
            if (worksheets == null) return input;

            var tracks = new List<FxTrackDefinition>();
            for (int w = 0; w < worksheets.Count; w++)
            {
                LiveTimelineWorkSheet sheet = worksheets[w];
                if (sheet == null) continue;

                CollectWashTracks(tracks, sheet.washLightList, playMode);
                CollectBlinkTracks(tracks, sheet.blinkLightList, playMode);
                CollectUVScrollTracks(tracks, sheet.uvScrollLightList, playMode);
                CollectCyalumeTracks(tracks, sheet.cyalumeControlList, playMode);
                CollectMonitorTracks(tracks, sheet.monitorControlList, playMode);
                CollectLaserTracks(tracks, sheet.laserList, playMode);
            }

            input.tracks = tracks.ToArray();
            return input;
        }

        private static FxLayerEvaluation EvaluateLayer(FxSolverInput input, FxLayerKind kind)
        {
            var layer = new FxLayerEvaluation
            {
                kind = kind,
                masterEnabled = input != null && input.toggles.IsEnabled(kind)
            };
            if (input == null || input.tracks == null) return layer;

            float frame = input.time * kFramesPerSecond;
            FxTrackEvaluation strongest = default(FxTrackEvaluation);

            for (int i = 0; i < input.tracks.Length; i++)
            {
                FxTrackDefinition track = input.tracks[i];
                if (track == null || track.layer != kind) continue;
                if (track.keys == null || track.keys.Length == 0) continue;

                layer.trackCount++;
                FxTrackEvaluation evaluation = EvaluateTrack(track, frame);
                layer.tracks.Add(evaluation);
                if (!evaluation.active) continue;

                layer.keyedCount++;
                if (layer.keyedCount == 1 || evaluation.intensity > strongest.intensity)
                {
                    strongest = evaluation;
                }
            }

            layer.intensity = strongest.intensity;
            layer.pattern = strongest.pattern;
            return layer;
        }

        private static FxTrackEvaluation EvaluateTrack(FxTrackDefinition track, float frame)
        {
            var evaluation = new FxTrackEvaluation
            {
                name = track.name,
                layer = track.layer,
                currentKeyFrame = -1,
                nextKeyFrame = -1
            };

            if (track.disabled)
            {
                evaluation.reason = "list_disabled";
                return evaluation;
            }
            if (!track.playModeAllowed)
            {
                evaluation.reason = "playmode_disabled";
                return evaluation;
            }

            int index = FindKeyIndex(track.keys, frame);
            if (index < 0)
            {
                evaluation.reason = "before_first_key";
                return evaluation;
            }

            FxKeyDefinition current = track.keys[index];
            bool hasNext = index + 1 < track.keys.Length;
            FxKeyDefinition next = hasNext ? track.keys[index + 1] : default(FxKeyDefinition);

            float progress = 0f;
            bool interpolate = hasNext && next.interpolateType != 0 && next.frame > current.frame;
            if (interpolate)
            {
                progress = Mathf.Clamp01((frame - current.frame) / (next.frame - current.frame));
            }

            evaluation.active = true;
            evaluation.currentKeyFrame = current.frame;
            evaluation.nextKeyFrame = hasNext ? next.frame : -1;
            evaluation.progress = progress;
            evaluation.intensity = interpolate ? Lerp(current.power, next.power, progress) : current.power;
            evaluation.pattern = current.pattern;
            return evaluation;
        }

        /// <summary>Returns the index of the last key whose frame is at or before the given frame,
        /// or -1 when the frame precedes the first key. Matches the timeline's own key lookup.</summary>
        private static int FindKeyIndex(FxKeyDefinition[] keys, float frame)
        {
            if (keys == null || keys.Length == 0) return -1;
            if (frame < keys[0].frame) return -1;

            int low = 0;
            int high = keys.Length - 1;
            int result = -1;
            while (low <= high)
            {
                int mid = (low + high) >> 1;
                if (keys[mid].frame <= frame)
                {
                    result = mid;
                    low = mid + 1;
                }
                else
                {
                    high = mid - 1;
                }
            }
            return result;
        }

        private static float Lerp(float a, float b, float t)
        {
            return a + (b - a) * t;
        }

        private static void CollectWashTracks(
            List<FxTrackDefinition> output,
            List<LiveTimelineWashLightData> groups,
            TimelinePlayerMode playMode)
        {
            AddTracks(output, groups, FxLayerKind.Stage, playMode,
                group => group.keys,
                key =>
                {
                    var wash = key as LiveTimelineKeyWashLightData;
                    return wash != null ? wash.CameraProjectionColorPower : 0f;
                },
                key => 0);
        }

        private static void CollectBlinkTracks(
            List<FxTrackDefinition> output,
            List<LiveTimelineBlinkLightData> groups,
            TimelinePlayerMode playMode)
        {
            AddTracks(output, groups, FxLayerKind.Stage, playMode,
                group => group.keys,
                key =>
                {
                    var blink = key as LiveTimelineKeyBlinkLightData;
                    return blink != null ? blink.powerMax : 0f;
                },
                key =>
                {
                    var blink = key as LiveTimelineKeyBlinkLightData;
                    return blink != null ? blink.pattern : 0;
                });
        }

        private static void CollectUVScrollTracks(
            List<FxTrackDefinition> output,
            List<LiveTimelineUVScrollLightData> groups,
            TimelinePlayerMode playMode)
        {
            AddTracks(output, groups, FxLayerKind.Stage, playMode,
                group => group.keys,
                key =>
                {
                    var uv = key as LiveTimelineKeyUVScrollLightData;
                    return uv != null ? uv.colorPower : 0f;
                },
                key =>
                {
                    var uv = key as LiveTimelineKeyUVScrollLightData;
                    return uv != null ? (int)uv.loopType : 0;
                });
        }

        private static void CollectCyalumeTracks(
            List<FxTrackDefinition> output,
            List<LiveTimelineMobCyalumeControlData> groups,
            TimelinePlayerMode playMode)
        {
            AddTracks(output, groups, FxLayerKind.Cyalume, playMode,
                group => group.keys,
                key => 1f,
                key => 0);
        }

        private static void CollectMonitorTracks(
            List<FxTrackDefinition> output,
            List<LiveTimelineMonitorControlData> groups,
            TimelinePlayerMode playMode)
        {
            AddTracks(output, groups, FxLayerKind.Monitor, playMode,
                group => group.keys,
                key =>
                {
                    var monitor = key as LiveTimelineKeyMonitorControlData;
                    return monitor != null ? monitor.blendFactor : 0f;
                },
                key =>
                {
                    var monitor = key as LiveTimelineKeyMonitorControlData;
                    return monitor != null ? monitor.dispID : 0;
                });
        }

        private static void CollectLaserTracks(
            List<FxTrackDefinition> output,
            List<LiveTimelineLaserData> groups,
            TimelinePlayerMode playMode)
        {
            AddTracks(output, groups, FxLayerKind.Laser, playMode,
                group => group.keys,
                key =>
                {
                    var laser = key as LiveTimelineKeyLaserData;
                    return laser != null && laser.IsEnabledRender ? 1f : 0f;
                },
                key =>
                {
                    var laser = key as LiveTimelineKeyLaserData;
                    return laser != null ? (int)laser.formation : 0;
                });
        }

        private static void AddTracks<TGroup>(
            List<FxTrackDefinition> output,
            List<TGroup> groups,
            FxLayerKind kind,
            TimelinePlayerMode playMode,
            Func<TGroup, ILiveTimelineKeyDataList> keysOf,
            Func<LiveTimelineKey, float> powerOf,
            Func<LiveTimelineKey, int> patternOf)
            where TGroup : class
        {
            if (groups == null) return;

            for (int i = 0; i < groups.Count; i++)
            {
                TGroup group = groups[i];
                if (group == null) continue;

                ILiveTimelineKeyDataList keys = keysOf(group);
                if (keys == null || keys.Count <= 0) continue;

                var definitions = new FxKeyDefinition[keys.Count];
                for (int k = 0; k < definitions.Length; k++)
                {
                    LiveTimelineKey key = keys.At(k);
                    if (key == null) continue;

                    var interpolate = key as LiveTimelineKeyWithInterpolate;
                    definitions[k] = new FxKeyDefinition
                    {
                        frame = key.frame,
                        interpolateType = interpolate != null ? (int)interpolate.interpolateType : 0,
                        power = powerOf(key),
                        pattern = patternOf(key)
                    };
                }

                var named = group as ILiveTimelineGroupDataWithName;
                output.Add(new FxTrackDefinition
                {
                    name = named != null && !string.IsNullOrEmpty(named.name) ? named.name : kind.ToString(),
                    layer = kind,
                    disabled = keys.HasAttribute(LiveTimelineKeyDataListAttr.Disable),
                    playModeAllowed = keys.EnablePlayModeTimeline(playMode),
                    keys = definitions
                });
            }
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
        /// <see cref="FixtureVersion"/>): per-layer occupancy, intensity, pattern and per-track
        /// evaluations.</summary>
        public static FixtureResult VerifyFixture(string json)
        {
            var sb = new StringBuilder();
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

            VerifyCases(root["cases"] as JArray, sb, ref result);

            sb.AppendLine($"fx solver fixture: {result.passed} passed, {result.failed} failed");
            result.report = sb.ToString();
            return result;
        }

        private static void VerifyCases(JArray cases, StringBuilder sb, ref FixtureResult result)
        {
            if (cases == null) return;

            foreach (JToken token in cases)
            {
                var item = token as JObject;
                if (item == null) continue;

                string name = item.Value<string>("name") ?? "case";
                FxSolverInput input = ParseInput(item);
                List<FxLayerEvaluation> actual = Solve(input);
                var expected = item["expect"] as JObject;
                string mismatch = expected != null ? CompareLayers(expected, actual) : "missing expect";

                if (mismatch == null)
                {
                    result.passed++;
                    sb.AppendLine($"PASS {name}");
                }
                else
                {
                    result.failed++;
                    sb.AppendLine($"FAIL {name}: {mismatch}");
                }
            }
        }

        private static string CompareLayers(JObject expected, List<FxLayerEvaluation> actual)
        {
            foreach (JProperty property in expected.Properties())
            {
                FxLayerKind kind;
                if (!TryParseLayer(property.Name, out kind))
                {
                    return "unknown layer " + property.Name;
                }

                var expectedLayer = property.Value as JObject;
                FxLayerEvaluation actualLayer = actual.Find(layer => layer.kind == kind);
                if (expectedLayer == null || actualLayer == null)
                {
                    return "missing layer " + property.Name;
                }

                string mismatch = CompareLayer(expectedLayer, actualLayer);
                if (mismatch != null)
                {
                    return property.Name + ": " + mismatch;
                }
            }
            return null;
        }

        private static string CompareLayer(JObject expected, FxLayerEvaluation actual)
        {
            bool master = expected.Value<bool?>("master_enabled") ?? false;
            if (master != actual.masterEnabled)
            {
                return $"master_enabled expected={master} actual={actual.masterEnabled}";
            }

            int trackCount = expected.Value<int?>("track_count") ?? 0;
            if (trackCount != actual.trackCount)
            {
                return $"track_count expected={trackCount} actual={actual.trackCount}";
            }

            int keyedCount = expected.Value<int?>("keyed_count") ?? 0;
            if (keyedCount != actual.keyedCount)
            {
                return $"keyed_count expected={keyedCount} actual={actual.keyedCount}";
            }

            double intensity = expected.Value<double?>("intensity") ?? 0d;
            if (System.Math.Abs(intensity - actual.intensity) > 0.001d)
            {
                return $"intensity expected={intensity:F3} actual={actual.intensity:F3}";
            }

            int pattern = expected.Value<int?>("pattern") ?? 0;
            if (pattern != actual.pattern)
            {
                return $"pattern expected={pattern} actual={actual.pattern}";
            }

            var tracks = expected["tracks"] as JArray;
            if (tracks == null) return null;

            foreach (JToken token in tracks)
            {
                var expectedTrack = token as JObject;
                if (expectedTrack == null) continue;

                string trackName = expectedTrack.Value<string>("name");
                int index = actual.tracks.FindIndex(track =>
                    string.Equals(track.name, trackName, StringComparison.Ordinal));
                if (index < 0)
                {
                    return "track " + (trackName ?? "?") + ": not evaluated";
                }

                string mismatch = CompareTrack(expectedTrack, actual.tracks[index]);
                if (mismatch != null)
                {
                    return "track " + (trackName ?? "?") + ": " + mismatch;
                }
            }
            return null;
        }

        private static string CompareTrack(JObject expected, FxTrackEvaluation actual)
        {
            bool active = expected.Value<bool?>("active") ?? false;
            if (active != actual.active)
            {
                return $"active expected={active} actual={actual.active}";
            }

            int currentFrame = expected.Value<int?>("current_frame") ?? -1;
            if (currentFrame != actual.currentKeyFrame)
            {
                return $"current_frame expected={currentFrame} actual={actual.currentKeyFrame}";
            }

            int nextFrame = expected.Value<int?>("next_frame") ?? -1;
            if (nextFrame != actual.nextKeyFrame)
            {
                return $"next_frame expected={nextFrame} actual={actual.nextKeyFrame}";
            }

            double progress = expected.Value<double?>("progress") ?? 0d;
            if (System.Math.Abs(progress - actual.progress) > 0.001d)
            {
                return $"progress expected={progress:F3} actual={actual.progress:F3}";
            }

            double intensity = expected.Value<double?>("intensity") ?? 0d;
            if (System.Math.Abs(intensity - actual.intensity) > 0.001d)
            {
                return $"intensity expected={intensity:F3} actual={actual.intensity:F3}";
            }

            int pattern = expected.Value<int?>("pattern") ?? 0;
            if (pattern != actual.pattern)
            {
                return $"pattern expected={pattern} actual={actual.pattern}";
            }

            string reason = expected.Value<string>("reason");
            string actualReason = actual.reason;
            if (!string.Equals(reason, actualReason, StringComparison.Ordinal))
            {
                return $"reason expected={reason ?? "null"} actual={actualReason ?? "null"}";
            }
            return null;
        }

        private static FxSolverInput ParseInput(JObject item)
        {
            var input = new FxSolverInput
            {
                time = item.Value<float?>("time") ?? 0f,
                toggles = ParseToggles(item["toggles"] as JObject)
            };

            var tracks = item["tracks"] as JArray;
            if (tracks == null) return input;

            var definitions = new List<FxTrackDefinition>(tracks.Count);
            foreach (JToken token in tracks)
            {
                var track = token as JObject;
                if (track == null) continue;

                FxLayerKind kind;
                if (!TryParseLayer(track.Value<string>("layer"), out kind))
                {
                    continue;
                }

                var keys = track["keys"] as JArray;
                var keyDefinitions = keys != null ? new FxKeyDefinition[keys.Count] : Array.Empty<FxKeyDefinition>();
                for (int i = 0; i < keyDefinitions.Length; i++)
                {
                    var key = keys[i] as JObject;
                    if (key == null) continue;
                    keyDefinitions[i] = new FxKeyDefinition
                    {
                        frame = key.Value<int?>("frame") ?? 0,
                        interpolateType = key.Value<int?>("interpolate_type") ?? 0,
                        power = key.Value<float?>("power") ?? 0f,
                        pattern = key.Value<int?>("pattern") ?? 0
                    };
                }

                definitions.Add(new FxTrackDefinition
                {
                    name = track.Value<string>("name"),
                    layer = kind,
                    disabled = track.Value<bool?>("disabled") ?? false,
                    playModeAllowed = track.Value<bool?>("play_mode_allowed") ?? true,
                    keys = keyDefinitions
                });
            }

            input.tracks = definitions.ToArray();
            return input;
        }

        private static FxSolverToggles ParseToggles(JObject obj)
        {
            if (obj == null) return FxSolverToggles.AllEnabled;
            return new FxSolverToggles
            {
                stage = obj.Value<bool?>("stage") ?? true,
                cyalume = obj.Value<bool?>("cyalume") ?? true,
                monitor = obj.Value<bool?>("monitor") ?? true,
                laser = obj.Value<bool?>("laser") ?? true
            };
        }

        private static bool TryParseLayer(string value, out FxLayerKind kind)
        {
            switch ((value ?? string.Empty).ToLowerInvariant())
            {
                case "stage": kind = FxLayerKind.Stage; return true;
                case "cyalume": kind = FxLayerKind.Cyalume; return true;
                case "monitor": kind = FxLayerKind.Monitor; return true;
                case "laser": kind = FxLayerKind.Laser; return true;
                default: kind = FxLayerKind.Stage; return false;
            }
        }

#if UNITY_EDITOR
        [UnityEditor.MenuItem("Tools/UmaYu Live/Verify Fx Solver Fixture")]
        private static void VerifyFixtureFromDialog()
        {
            string path = UnityEditor.EditorUtility.OpenFilePanel(
                "Select fx solver fixture",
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
