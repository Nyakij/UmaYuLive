using System;
using UnityEngine;

namespace Gallop.Live.Cutt
{
    /// <summary>One authored key of a CUTT <c>effectList</c> track. The generic
    /// <see cref="LiveTimelineKey.attribute"/> value carries the lifecycle bits declared below,
    /// <c>owner</c> selects the anchor the prefab hangs from and the offset fields place it
    /// relative to that anchor. Field names match the official serialized TypeTree.</summary>
    [Serializable]
    public class LiveTimelineKeyEffectData : LiveTimelineKeyWithInterpolate
    {
        /// <summary>Attribute bit that starts (or keeps) the authored particles playing.</summary>
        public const int PlayAttribute = 1 << 19;

        /// <summary>Attribute bit that stops and clears the authored particles. A key carrying
        /// both <see cref="PlayAttribute"/> and <see cref="StopAttribute"/> restarts the effect
        /// from its trigger frame.</summary>
        public const int StopAttribute = 1 << 20;

        /// <summary>Offset Y written on parked keys: the prefab is authored far below the stage
        /// while its track is inactive.</summary>
        public const float ParkedOffsetY = -90000f;

        public override LiveTimelineKeyDataType dataType
        {
            get { return LiveTimelineKeyDataType.Effect; }
        }

        public int owner;
        public int occurrenceSpot;
        public string ParentStageObjectName;
        public Vector3 offset;
        public Vector3 offsetAngle;
        public Vector3 offsetScale = Vector3.one;
        public Color color = Color.white;
        public float colorPower;
        public bool IsLinkOwnerPositionX;
        public bool IsLinkOwnerPositionY;
        public bool IsLinkOwnerPositionZ;
        public bool IsLinkOwnerRotate;

        /// <summary>True while the key asks the effect to play.</summary>
        public bool IsPlaying => ((int)attribute & PlayAttribute) != 0;

        /// <summary>True when the key carries the stop bit (on its own, or together with
        /// <see cref="PlayAttribute"/> for a restart).</summary>
        public bool IsStopping => ((int)attribute & StopAttribute) != 0;

        /// <summary>True when the key restarts a running effect from that frame.</summary>
        public bool IsRestart => IsPlaying && IsStopping;

        /// <summary>True when the key carries either lifecycle bit. A key with neither bit only
        /// moves, tints or scales a running effect and leaves its play state untouched.</summary>
        public bool HasPlaybackCommand => IsPlaying || IsStopping;

        /// <summary>True when the authored offset parks the prefab off-stage.</summary>
        public bool IsParked => offset.y <= ParkedOffsetY;
    }

    [Serializable]
    public class LiveTimelineKeyEffectDataList : LiveTimelineKeyDataListTemplate<LiveTimelineKeyEffectData>
    {
    }

    /// <summary>Authored effect track; <c>name</c> is the prefab identity
    /// (<c>eff_live_sonXXXX_bonfire_01</c> / <c>pfb_eff_live_sonXXXX_bonfire_01</c>), resolved
    /// against the asset list by the effect loader.</summary>
    [Serializable]
    public class LiveTimelineEffectData : ILiveTimelineGroupDataWithName
    {
        public LiveTimelineKeyEffectDataList keys;
    }

    public delegate void EffectUpdateInfoDelegate(ref EffectUpdateInfo updateInfo);

    /// <summary>Resolved state of one authored effect track at the current frame. <c>offset</c>,
    /// <c>offsetAngle</c> and <c>offsetScale</c> are already interpolated between keys.</summary>
    public struct EffectUpdateInfo
    {
        public LiveTimelineEffectData data;
        public bool active;
        public bool restart;
        public bool seek;
        public bool paused;
        public int keyFrame;
        public int owner;
        public int occurrenceSpot;
        public string parentStageObjectName;
        public Vector3 offset;
        public Quaternion rotation;
        public Vector3 scale;
        public Color color;
        public float colorPower;
        public bool linkPositionX;
        public bool linkPositionY;
        public bool linkPositionZ;
        public bool linkRotate;
        public float elapsed;
        public float currentFrame;
    }
}
