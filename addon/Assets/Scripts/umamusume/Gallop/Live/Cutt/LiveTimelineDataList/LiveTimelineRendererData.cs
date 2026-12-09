using System;

namespace Gallop.Live.Cutt
{
    /// <summary>One authored key of a CUTT <c>rendererList</c> track. The track carries no
    /// transform payload: a key only states whether the renderers of the named stage object are
    /// drawn. Field names match the official serialized TypeTree.</summary>
    [Serializable]
    public class LiveTimelineKeyRendererData : LiveTimelineKeyWithInterpolate
    {
        public override LiveTimelineKeyDataType dataType
        {
            get { return LiveTimelineKeyDataType.Renderer; }
        }

        public bool renderEnable;
    }

    [Serializable]
    public class LiveTimelineKeyRendererDataList : LiveTimelineKeyDataListTemplate<LiveTimelineKeyRendererData>
    {
    }

    /// <summary>Authored renderer track; <c>name</c> is the stage object whose renderers the
    /// track toggles (for example a stand-light billboard and its glow layer).</summary>
    [Serializable]
    public class LiveTimelineRendererData : ILiveTimelineGroupDataWithName
    {
        public LiveTimelineKeyRendererDataList keys;
    }

    public delegate void RendererUpdateInfoDelegate(in RendererUpdateInfo updateInfo);

    /// <summary>Resolved state of one authored renderer track at the current frame.</summary>
    public struct RendererUpdateInfo
    {
        public LiveTimelineRendererData data;
        public bool renderEnable;
        public int keyFrame;
    }
}
