using System;
using UnityEngine;

namespace Gallop.Live.Cutt
{
    /// <summary>One key of an authored <c>audienceList</c> track: the transform, tint and cyalume
    /// mask of one foreground audience hand prefab from that frame onwards. Field names match the
    /// official serialized TypeTree. A key with an empty <see cref="LiveTimelineKey.attribute"/>
    /// (the parked key at frame 0 and the off-stage reposition key that follows it) keeps the hand
    /// hidden; the first key that carries an attribute bit shows it.</summary>
    [Serializable]
    public class LiveTimelineKeyAudienceData : LiveTimelineKeyWithInterpolate
    {
        public override LiveTimelineKeyDataType dataType
        {
            get { return LiveTimelineKeyDataType.Audience; }
        }

        public Vector3 position;
        public Vector3 rotate;
        public Vector3 scale = Vector3.one;
        public Color cyalumeColor = Color.white;
        public Color cyalumeGlowColor = Color.white;
        public float cyalumeGlowColorPower = 1f;
        public float cyalumeMaskRadius;
        public Color AudienceColor = Color.white;
        public Color AudienceToonBrightColor = Color.white;
        public Color AudienceToonDarkColor = Color.black;
        public int animationIndex;
        public float animationSpeed = 1f;
        public float animationOffsetTime;

        public bool IsParked => ((int)attribute & (int)LiveTimelineKeyAttribute.Disable) != 0 || (int)attribute == 0;
    }

    [Serializable]
    public class LiveTimelineKeyAudienceDataList : LiveTimelineKeyDataListTemplate<LiveTimelineKeyAudienceData>
    {
    }

    /// <summary>Authored foreground audience track; <c>name</c> is the hand prefab asset name
    /// (<c>pfb_env_live_cmn_audience100_l_toon</c> / <c>_r_toon</c>).</summary>
    [Serializable]
    public class LiveTimelineAudienceData : ILiveTimelineGroupDataWithName
    {
        public LiveTimelineKeyAudienceDataList keys;
    }

    public delegate void AudienceUpdateInfoDelegate(ref AudienceUpdateInfo updateInfo);

    /// <summary>Resolved audience-hand state of one track at the current frame.</summary>
    public struct AudienceUpdateInfo
    {
        public LiveTimelineAudienceData data;
        public bool active;
        public Vector3 position;
        public Quaternion rotation;
        public Vector3 scale;
        public Color cyalumeColor;
        public Color cyalumeGlowColor;
        public float cyalumeGlowColorPower;
        public float cyalumeMaskRadius;
        public Color audienceColor;
        public Color audienceToonBrightColor;
        public Color audienceToonDarkColor;
        public float currentFrame;
        public float currentLiveTime;
    }
}
