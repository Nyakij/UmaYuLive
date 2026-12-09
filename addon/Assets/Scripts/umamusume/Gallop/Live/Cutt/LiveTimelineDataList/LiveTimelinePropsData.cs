using System;
using UnityEngine;

namespace Gallop.Live.Cutt
{
    /// <summary>One authored key of a character-prop track. <see cref="settingFlags"/> is the
    /// character mask the key applies to, <see cref="rendererEnable"/> the authored visibility of
    /// the prop on those slots and <see cref="IsVisibleAttachedCharaLinked"/> marks the prop as
    /// bound to its owner character (it disappears with the character that holds it).</summary>
    [Serializable]
    public class LiveTimelineKeyPropsData : LiveTimelineKey
    {
        public override LiveTimelineKeyDataType dataType
        {
            get { return LiveTimelineKeyDataType.Props; }
        }

        public LiveCharaPositionFlag settingFlags;
        public bool rendererEnable;
        public bool IsVisibleAttachedCharaLinked;
    }

    [Serializable]
    public class LiveTimelineKeyPropsDataList : LiveTimelineKeyDataListTemplate<LiveTimelineKeyPropsData>
    {
    }

    /// <summary>Authored visibility track of one character prop ("name" identifies the prop).</summary>
    [Serializable]
    public class LiveTimelinePropsData : ILiveTimelineGroupDataWithName
    {
        public LiveTimelineKeyPropsDataList keys;
    }

    /// <summary>One authored key of a prop-attach track: the skeleton joint the prop is bound to
    /// from that frame onwards.</summary>
    [Serializable]
    public class LiveTimelineKeyPropsAttachData : LiveTimelineKey
    {
        public override LiveTimelineKeyDataType dataType
        {
            get { return LiveTimelineKeyDataType.PropsAttach; }
        }

        public string _attachJointName;
    }

    [Serializable]
    public class LiveTimelineKeyPropsAttachDataList : LiveTimelineKeyDataListTemplate<LiveTimelineKeyPropsAttachData>
    {
    }

    /// <summary>Authored attach track of one character prop ("name" identifies the prop).</summary>
    [Serializable]
    public class LiveTimelinePropsAttachData : ILiveTimelineGroupDataWithName
    {
        public LiveTimelineKeyPropsAttachDataList keys;
    }
}
