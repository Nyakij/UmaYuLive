using System;
using UnityEngine;

namespace Gallop.Live.Cutt
{
    /// <summary>One authored key of the CUTT <c>fadeKeys</c> track. The track holds a single
    /// full-screen fade colour; its alpha animates from the key that authors it to the next key
    /// with the authored interpolation curve. Field names match the official serialized
    /// TypeTree.</summary>
    [Serializable]
    public class LiveTimelineKeyFadeData : LiveTimelineKeyWithInterpolate
    {
        public override LiveTimelineKeyDataType dataType
        {
            get { return LiveTimelineKeyDataType.Fade; }
        }

        public Color fadeColor;
    }

    [Serializable]
    public class LiveTimelineKeyFadeDataList : LiveTimelineKeyDataListTemplate<LiveTimelineKeyFadeData>
    {
    }

    public delegate void FadeUpdateInfoDelegate(in FadeUpdateInfo updateInfo);

    /// <summary>Resolved state of the authored fade track at the current frame.</summary>
    public struct FadeUpdateInfo
    {
        public Color color;
        public int keyFrame;
        public bool active;
    }
}
