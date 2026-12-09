using System;

namespace Gallop.Live.Cutt
{
    /// <summary>One authored key of a per-MultiCamera CUTT post-film track. The payload is the
    /// same colour/vignette description as <see cref="LiveTimelineKeyPostFilmData"/>; only the
    /// owning group adds the MultiCamera index. Field names match the official serialized
    /// TypeTree.</summary>
    [Serializable]
    public class LiveTimelineKeyMultiCameraPostFilmData : LiveTimelineKeyPostFilmData
    {
        public override LiveTimelineKeyDataType dataType
        {
            get { return LiveTimelineKeyDataType.MultiCameraPostFilm; }
        }
    }

    [Serializable]
    public class LiveTimelineKeyMultiCameraPostFilmDataList
        : LiveTimelineKeyDataListTemplate<LiveTimelineKeyMultiCameraPostFilmData>
    {
    }

    /// <summary>Authored post-film track of one MultiCamera bank
    /// (<c>postFilm1MultiCameraKeys</c> / <c>postFilm2MultiCameraKeys</c> /
    /// <c>postFilm3MultiCameraKeys</c>).</summary>
    [Serializable]
    public class LiveTimelineMultiCameraPostFilmData : ILiveTimelineGroupDataWithName
    {
        public int MultiCameraNo;
        public LiveTimelineKeyMultiCameraPostFilmDataList keys;
    }
}
