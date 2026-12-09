using Gallop.Live.Cutt;
using UnityEngine;

namespace Gallop.Live
{
    /// <summary>
    /// Driver for the song-level CUTT settings that have no renderer in the viewer yet.
    ///
    /// It owns the E4 pre-check for <c>LiveTimelineData.sunShaftsSettings</c> and the F6
    /// pre-check for <c>LiveTimelineData.indirectLightShaftsSettings</c>, and it forwards every
    /// loaded cutt to <see cref="StageLensFlareDriver.TraceAuthoredOnce"/> for the
    /// <c>lensFlareSetting</c> selection data. Each block is read once per cutt and reported as
    /// one FX trace line with a <c>requested</c> gate, so a song that actually authors data
    /// opens a renderer phase while a template default closes the gap as a no-op.
    /// </summary>
    [DisallowMultipleComponent]
    public class LiveSunShaftsDriver : MonoBehaviour
    {
        /// <summary>Loaded cutt whose song-level settings have already been traced.</summary>
        private LiveTimelineData _tracedData;

        /// <summary>
        /// Returns the driver on <paramref name="owner"/>, adding it when missing.
        /// Called by <see cref="GallopImageEffect"/> so the driver lives beside the
        /// other post-processing components of the Live director.
        /// </summary>
        public static LiveSunShaftsDriver Ensure(GameObject owner)
        {
            if (owner == null)
            {
                return null;
            }

            LiveSunShaftsDriver driver = owner.GetComponent<LiveSunShaftsDriver>();
            return driver != null ? driver : owner.AddComponent<LiveSunShaftsDriver>();
        }

        private void LateUpdate()
        {
            Director director = Director.instance;
            LiveTimelineData data = director?._liveTimelineControl?.data;
            if (data == null || data == _tracedData)
            {
                return;
            }

            _tracedData = data;
            int musicId = director.live != null ? director.live.MusicId : 0;
            TraceAuthored(data, musicId);
            TraceIndirectLightShaftsAuthored(data, musicId);
            StageLensFlareDriver.TraceAuthoredOnce(data, musicId);
        }

        /// <summary>
        /// Writes one FX trace line describing the authored sun-shaft settings, so the E4
        /// pre-check can prove whether any song drives the effect.
        /// </summary>
        private static void TraceAuthored(LiveTimelineData data, int musicId)
        {
            LiveTimelineSunShaftsSettings settings = data.sunShaftsSettings;
            if (settings == null)
            {
                UmaYuTrace.Trace(UmaYuTrace.CategoryFx, musicId, 0.0, "sunShafts",
                    "track authored", "has_settings=False;requested=False");
                return;
            }

            Color color = settings.sunColor;

            // `sunPower` scales the sun disc the shafts radiate from and `komorebiRate`
            // adds the dappled-light term; a cutt that authors the effect at all raises
            // one of them above zero. The remaining fields carry default values in every
            // shipped cutt, so they are logged for evidence but do not gate the effect.
            bool requested = settings.sunPower > 0.0001f || settings.komorebiRate > 0.0001f;

            string reason = "has_settings=True"
                + ";color=" + color.r.ToString("0.###") + "," + color.g.ToString("0.###")
                + "," + color.b.ToString("0.###") + "," + color.a.ToString("0.###")
                + ";power=" + settings.sunPower.ToString("0.###")
                + ";center_brightness=" + settings.sunCenterBrightness.ToString("0.###")
                + ";center_multiplex=" + settings.sunCenterMultiplex.ToString("0.###")
                + ";intensity=" + settings.intensity.ToString("0.###")
                + ";fade_start=" + settings.fadeStart.ToString("0.###")
                + ";fade_mix=" + settings.fadeMix.ToString("0.###")
                + ";black_level=" + settings.blackLevel.ToString("0.###")
                + ";komorebi=" + settings.komorebiRate.ToString("0.###")
                + ";blur_radius=" + settings.blurRadius.ToString("0.###")
                + ";blur_iterations=" + settings.blurIterations
                + ";border_clear=" + settings.isEnabledBorderClear
                + ";requested=" + requested;

            UmaYuTrace.Trace(UmaYuTrace.CategoryFx, musicId, 0.0, "sunShafts",
                "track authored", reason);
        }

        /// <summary>
        /// Writes one FX trace line describing the authored indirect-light-shaft block, so the
        /// F6 pre-check can prove whether any song authors the effect. The block carries a
        /// shaft id, a shaft type and the shaft texture names; `id` is a serialized template
        /// value in every shipped cutt, so only a non-default shaft type or a populated texture
        /// list can drive a renderer.
        /// </summary>
        private static void TraceIndirectLightShaftsAuthored(LiveTimelineData data, int musicId)
        {
            LiveTimelineIndirectLightShaftsSettings settings = data.indirectLightShaftsSettings;
            if (settings == null)
            {
                UmaYuTrace.Trace(UmaYuTrace.CategoryFx, musicId, 0.0, "indirectLightShafts",
                    "track authored", "has_settings=False;requested=False");
                return;
            }

            string[] names = settings.shaftTextureNames;
            int nameCount = names != null ? names.Length : 0;
            string firstNameList = string.Empty;
            for (int i = 0; i < nameCount && i < 4; i++)
            {
                if (string.IsNullOrEmpty(names[i]))
                {
                    continue;
                }

                firstNameList += (firstNameList.Length > 0 ? "," : string.Empty) + names[i];
            }

            bool requested = settings.shaftType != LiveTimelineIndirectLightShaftsSettings.ShaftType.Default
                || nameCount > 0;

            string reason = "has_settings=True"
                + ";id=" + settings.id
                + ";shaft_type=" + settings.shaftType
                + ";name_length=" + settings.shaftTextureNameLength
                + ";names=" + nameCount
                + ";name_list=" + firstNameList
                + ";requested=" + requested;

            UmaYuTrace.Trace(UmaYuTrace.CategoryFx, musicId, 0.0, "indirectLightShafts",
                "track authored", reason);
        }
    }
}
