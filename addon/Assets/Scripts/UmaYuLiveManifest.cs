using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Gallop.Live;
using Gallop.Live.Cutt;
using Newtonsoft.Json.Linq;

/// <summary>
/// Builds the `evt:manifest` payload for a loaded Winning Live song and hands it to the IPC
/// server. The manifest is emitted from <see cref="Director.Initialize"/> as soon as the CUTT
/// timeline data is available and before any prop or extra prefab is instantiated, so the
/// desktop client can preflight assets and diagnose load failures.
/// </summary>
public static class UmaYuLiveManifest
{
    /// <summary>Structure version of the emitted payload; mirrors `MANIFEST_VERSION` in Rust.</summary>
    public const int Version = 1;

    /// <summary>Identifier of the current song load, shared by every event of that load.</summary>
    public static string SessionId { get; private set; }

    /// <summary>Builds the manifest for the director's song and sends it to the desktop client.
    /// Does nothing while the timeline data is still missing. The payload is kept by the IPC
    /// server and replayed to clients that connect after the load already started.</summary>
    public static void Emit(Director director)
    {
        JObject manifest = Build(director);
        if (manifest == null) return;

        SessionId = manifest.Value<string>("session_id");
        var server = UmaYuIpcServer.Instance;
        if (server != null)
        {
            server.ReportManifest(manifest);
        }
    }

    /// <summary>Builds the manifest payload, or returns `null` when no song/timeline is loaded.</summary>
    public static JObject Build(Director director)
    {
        if (director == null || director.live == null) return null;

        var control = director._liveTimelineControl;
        var data = control != null ? control.data : null;
        if (data == null) return null;

        int musicId = director.live.MusicId;
        string cuttName = "cutt_son" + musicId;
        string cuttPath = "cutt/" + cuttName + "/" + cuttName;
        int stageEnvId = ParseStageEnvId(director.live.BackGroundId);
        string stagePath = string.IsNullOrEmpty(director.live.BackGroundId)
            ? null
            : Director.ResolveStageControllerPath(director.live.BackGroundId, director.live.StageVariant);

        LiveTimelineWorkSheet mainSheet = control.GetMainLiveWorkSheet();
        var assets = new List<string>();
        AddAsset(assets, cuttPath);
        if (!string.IsNullOrEmpty(stagePath))
        {
            AddAsset(assets, ResolveAssetName(stagePath));
        }

        var props = new JArray();
        var propGroups = data.propsSettings != null ? data.propsSettings.propsDataGroup : null;
        if (propGroups != null)
        {
            foreach (var prop in propGroups)
            {
                if (prop == null) continue;

                if (!prop.isCharaProps)
                {
                    AddAsset(assets, ResolveAssetName(prop.propsName));
                    continue;
                }

                string prefab = Director.ResolveCharacterPropPrefabName(prop);
                if (string.IsNullOrEmpty(prefab)) continue;

                props.Add(new JObject
                {
                    ["name"] = PropName(prop),
                    ["prefab"] = prefab,
                    ["conditions"] = BuildConditions(prop),
                    ["clip"] = JValue.CreateNull()
                });
                AddAsset(assets, ResolveAssetName(prefab));
            }
        }

        // Authored song VFX prefabs: every non-empty `effectList` track ships one prefab that the
        // companion loads from its bundle.
        if (mainSheet != null && mainSheet.effectList != null)
        {
            foreach (var effectTrack in mainSheet.effectList)
            {
                if (effectTrack == null || string.IsNullOrEmpty(effectTrack.name)) continue;
                AddAsset(assets, ResolveAssetName(effectTrack.name));
            }
        }

        var assetsJson = new JArray();
        foreach (string asset in assets)
        {
            assetsJson.Add(asset);
        }

        return new JObject
        {
            ["evt"] = "manifest",
            ["manifest_version"] = Version,
            ["session_id"] = NewSessionId(),
            ["music_id"] = musicId,
            ["cutt_name"] = cuttName,
            ["stage_env_id"] = stageEnvId,
            ["member_count"] = ResolveMemberCount(data, mainSheet),
            ["props"] = props,
            ["effect_tracks"] = BuildEffectTracks(mainSheet),
            ["assets"] = assetsJson
        };
    }

    /// <summary>Stable authored name of a hand-held prop (`prop{major}_{minor}` unless the
    /// CUTT explicitly names it).</summary>
    private static string PropName(LiveTimelinePropsSettings.PropsDataGroup prop)
    {
        if (!string.IsNullOrEmpty(prop.propsName)) return prop.propsName;
        return string.Format(
            CultureInfo.InvariantCulture,
            "prop{0:D4}_{1:D2}",
            prop.charaPropsMajorId,
            prop.charaPropsMinorId);
    }

    /// <summary>Flattens every condition group into the wire list of `{type, value}` entries.</summary>
    private static JArray BuildConditions(LiveTimelinePropsSettings.PropsDataGroup prop)
    {
        var conditions = new JArray();
        var groups = prop.propsConditionGroup;
        if (groups == null) return conditions;

        foreach (var group in groups)
        {
            if (group == null || group.propsConditionData == null) continue;
            foreach (var condition in group.propsConditionData)
            {
                if (condition == null) continue;
                conditions.Add(new JObject
                {
                    ["type"] = ConditionTypeName(condition.Type),
                    ["value"] = condition.Value
                });
            }
        }

        return conditions;
    }

    /// <summary>Wire name of a CUTT prop condition type.</summary>
    private static string ConditionTypeName(LiveTimelinePropsSettings.PropsConditionType type)
    {
        switch (type)
        {
            case LiveTimelinePropsSettings.PropsConditionType.CharaPosition: return "chara_position";
            case LiveTimelinePropsSettings.PropsConditionType.CharaId: return "chara_id";
            case LiveTimelinePropsSettings.PropsConditionType.DressId: return "dress_id";
            default: return "default";
        }
    }

    /// <summary>Authored performer slots: one row per dancer in the main worksheet, falling
    /// back to the high-polygon character settings when the sheet is unavailable.</summary>
    private static int ResolveMemberCount(
        LiveTimelineData data,
        LiveTimelineWorkSheet mainSheet)
    {
        if (mainSheet != null && mainSheet.charaMotSeqList != null && mainSheet.charaMotSeqList.Count > 0)
        {
            return mainSheet.charaMotSeqList.Count;
        }

        if (data.characterSettings != null && data.characterSettings.useHighPolygonModel != null)
        {
            return data.characterSettings.useHighPolygonModel.Length;
        }

        return 0;
    }

    /// <summary>Names of the effect tracks authored in the main worksheet (only non-empty lists).</summary>
    private static JArray BuildEffectTracks(LiveTimelineWorkSheet sheet)
    {
        var tracks = new JArray();
        if (sheet == null) return tracks;

        AddTrack(tracks, "bgColor1", sheet.bgColor1List);
        AddTrack(tracks, "bgColor2", sheet.bgColor2List);
        AddTrack(tracks, "environment", sheet.environmentDataLists);
        AddTrack(tracks, "globalLight", sheet.globalLightDataLists);
        AddTrack(tracks, "blinkLight", sheet.blinkLightList);
        AddTrack(tracks, "washLight", sheet.washLightList);
        AddTrack(tracks, "uvScrollLight", sheet.uvScrollLightList);
        AddTrack(tracks, "laser", sheet.laserList);
        AddTrack(tracks, "monitor", sheet.monitorControlList);
        AddTrack(tracks, "postFilm", sheet.postFilmList);
        AddTrack(tracks, "multiCameraPostFilm", sheet.multiCameraPostFilmList);
        if (sheet.postFilmKeys != null && sheet.postFilmKeys.Count > 0) tracks.Add("postFilmKeys");
        if (sheet.postFilm2Keys != null && sheet.postFilm2Keys.Count > 0) tracks.Add("postFilm2Keys");
        if (sheet.postFilm3Keys != null && sheet.postFilm3Keys.Count > 0) tracks.Add("postFilm3Keys");
        AddTrack(tracks, "postFilm1MultiCameraKeys", sheet.postFilm1MultiCameraKeys);
        AddTrack(tracks, "postFilm2MultiCameraKeys", sheet.postFilm2MultiCameraKeys);
        AddTrack(tracks, "postFilm3MultiCameraKeys", sheet.postFilm3MultiCameraKeys);
        AddTrack(tracks, "renderer", sheet.rendererList);
        if (sheet.fadeKeys != null && sheet.fadeKeys.Count > 0) tracks.Add("fade");
        AddTrack(tracks, "transform", sheet.transformList);
        AddTrack(tracks, "object", sheet.objectList);
        AddTrack(tracks, "mobCyalume", sheet.mobControlList);
        AddTrack(tracks, "cyalume", sheet.cyalumeControlList);
        AddTrack(tracks, "effect", sheet.effectList);
        AddTrack(tracks, "hdrBloom", sheet.hdrBloomList);

        return tracks;
    }

    private static void AddTrack<T>(JArray tracks, string name, List<T> keys)
    {
        if (keys != null && keys.Count > 0) tracks.Add(name);
    }

    /// <summary>Appends an asset name once (case-insensitive), skipping empty entries.</summary>
    private static void AddAsset(List<string> assets, string name)
    {
        if (string.IsNullOrEmpty(name)) return;
        if (assets.Any(existing => string.Equals(existing, name, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        assets.Add(name);
    }

    /// <summary>Resolves a prefab name to the logical asset-bundle name used by the game
    /// manifest, keeping the requested name when the asset list has no match.</summary>
    private static string ResolveAssetName(string prefabName)
    {
        if (string.IsNullOrEmpty(prefabName)) return null;

        var entry = Director.ResolveLiveAssetEntry(prefabName);
        return entry != null && !string.IsNullOrEmpty(entry.Name) ? entry.Name : prefabName;
    }

    /// <summary>Stage environment id parsed from the live entry's background id string.</summary>
    private static int ParseStageEnvId(string backgroundId)
    {
        return int.TryParse(backgroundId, NumberStyles.Integer, CultureInfo.InvariantCulture, out int id)
            ? id
            : 0;
    }

    /// <summary>Timestamp session id used until the bridge assigns a canonical one per load.</summary>
    private static string NewSessionId()
    {
        return DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-01";
    }
}
