using System;
using UnityEngine;

namespace Gallop.Live
{
    /// <summary>
    /// Library mapping PostFilm movie resource identifiers to decoded UV movie clips.
    /// Bridges the Live CUTT PostFilm tracks and MonitorUvMovieProvider.
    /// </summary>
    public static class PostFilmMovieLibrary
    {
        /// <summary>
        /// Attempts to resolve a UV movie clip by resource ID (or display slot ID) for the given song.
        /// </summary>
        public static bool TryGetMovieClip(int musicId, int movieResId, out MonitorUvMovieClipData clip)
        {
            clip = null;
            if (musicId <= 0 || movieResId <= 0)
                return false;

            var provider = MonitorUvMovieProvider.Instance;
            if (provider == null)
            {
                provider = UnityEngine.Object.FindObjectOfType<MonitorUvMovieProvider>();
            }

            if (provider == null && Director.instance != null)
            {
                provider = Director.instance.GetComponent<MonitorUvMovieProvider>();
            }

            if (provider == null)
                return false;

            if (provider.LoadedMusicId != musicId || !provider.LastLoadSucceeded)
            {
                provider.InitializeForMusicId(musicId);
            }

            if (provider.TryGetClipByDisplayId(movieResId, out clip) && clip != null)
                return true;

            if (provider.TryGetClipBySlotIndex(movieResId - 1, out clip) && clip != null)
                return true;

            if (provider.clips != null)
            {
                string idString = movieResId.ToString("D3");
                for (int i = 0; i < provider.clips.Count; i++)
                {
                    var c = provider.clips[i];
                    if (c != null && !string.IsNullOrEmpty(c.folderName) &&
                        c.folderName.IndexOf(idString, StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        clip = c;
                        return true;
                    }
                }

                if (movieResId >= 1 && movieResId <= provider.clips.Count)
                {
                    clip = provider.clips[movieResId - 1];
                    return clip != null;
                }
            }

            return false;
        }
    }
}

