using System;
using System.Collections.Generic;
using UnityEngine;

namespace Gallop.Live.Cutt
{
    /// <summary>One authored camera height layer. The engine blends
    /// <see cref="offsetMinPosition"/> (shortest reference body) and
    /// <see cref="offsetMaxPosition"/> (tallest reference body) by the target character's height
    /// ratio, so a shot stays framed on bodies of different sizes.</summary>
    [Serializable]
    public class LiveTimelineKeyCameraLayerData : LiveTimelineKeyWithInterpolate
    {
        public override LiveTimelineKeyDataType dataType
        {
            get { return LiveTimelineKeyDataType.CameraLayer; }
        }

        public LiveCharaPositionFlag charaRelativeBase;
        public Vector3 offsetMinPosition;
        public Vector3 offsetMaxPosition;
    }

    [Serializable]
    public class LiveTimelineKeyCameraLayerDataList : LiveTimelineKeyDataListTemplate<LiveTimelineKeyCameraLayerData>
    {
    }

    /// <summary>Multi-camera variant of <see cref="LiveTimelineKeyCameraLayerData"/>; it carries
    /// the same height-blended offset for a split-screen bank.</summary>
    [Serializable]
    public class LiveTimelineKeyMultiCameraLayerData : LiveTimelineKeyCameraLayerData
    {
        public override LiveTimelineKeyDataType dataType
        {
            get { return LiveTimelineKeyDataType.MultiCameraLayer; }
        }
    }

    [Serializable]
    public class LiveTimelineKeyMultiCameraLayerDataList : LiveTimelineKeyDataListTemplate<LiveTimelineKeyMultiCameraLayerData>
    {
    }

    [Serializable]
    public class LiveTimelineMultiCameraLayerData : ILiveTimelineGroupDataWithName
    {
        public LiveTimelineKeyMultiCameraLayerDataList keys;

        public LiveTimelineMultiCameraLayerData()
            : base("MultiCameraLayer")
        {
        }
    }
}
