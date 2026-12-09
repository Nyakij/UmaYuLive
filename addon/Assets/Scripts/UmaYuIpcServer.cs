using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Gallop.ImageEffect;
using Gallop.Live;
using Gallop.Live.Cutt;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;

/// <summary>
/// Loopback TCP server speaking the UmaYu bridge protocol v1: one JSON object
/// per line, each terminated by '\n'. Accepting, receiving and sending are all
/// pumped from Update() with non-blocking Poll() calls so the Unity main thread
/// is never blocked and no worker thread ever touches Unity state.
/// </summary>
public class UmaYuIpcServer : MonoBehaviour
{
    /// <summary>Protocol version reported in the ready event.</summary>
    public const string ProtocolVersion = "0.1";

    public static UmaYuIpcServer Instance { get; private set; }

    private const float StateEventInterval = 0.25f;
    private const int MaxLineLength = 1 << 20;

    // Global uniforms the audited transmitted-light / UV-scroll stage shaders sample. They live in
    // the shader's `$Globals` constant buffer, so they are invisible to
    // `Shader.GetPropertyCount()` and have to be addressed by name.
    private const string TransmittedLightMaskScaleGlobal = "_TransmittedLightMaskScale";
    private const string UvScrollXGlobal = "_UVScrollX";
    private const string UvScrollYGlobal = "_UVScrollY";
    private const string UvScrollOffsetXGlobal = "_UVScrollOffsetX";
    private const string UvScrollOffsetYGlobal = "_UVScrollOffsetY";
    private const string AppTimeGlobal = "_AppTime";

    // Candidate global mask textures reported by `dump_state.global_shader.transmitted_light`.
    // They are probed rather than assumed: a null value in the dump proves the shader samples no
    // transmitted-light mask texture globally on the shipped assets.
    private static readonly string[] TransmittedLightMaskTextureCandidates =
    {
        "_TransmittedLightMaskTex",
        "_TransmittedLightTex",
        "_MaskTex",
        "_MaskTexture"
    };

    private TcpListener _listener;
    private TcpClient _client;
    private readonly StringBuilder _lineBuffer = new StringBuilder();
    private readonly Queue<byte[]> _sendQueue = new Queue<byte[]>();
    private byte[] _sendChunk;
    private int _sendChunkOffset;
    private float _stateEventTimer;
    private UmaYuLiveController _controller;
    private JObject _lastLoadedMessage;
    private JObject _lastManifestMessage;
    private StreamWriter _log;
    private string _sessionId = "";
    private int _sessionCounter;
    private int? _activeCmdId;
    private string _activeCmdError;
    private List<UmaYuLiveController.LineupSlot> _requestedLineup;

    private void Awake()
    {
        Instance = this;
        _sessionId = NewSessionId();
    }

    /// <summary>Identifier of the current song load; every event of that load carries it so the
    /// desktop client can drop events left over from a previous load.</summary>
    public string SessionId => _sessionId;

    /// <summary>
    /// Notifies the connected desktop client immediately with the current state (playback, camera, fx).
    /// Safe to call from UI or Director triggers.
    /// </summary>
    public static void NotifyStateChanged()
    {
        if (Instance != null && Instance._client != null)
        {
            Instance.SendStateNow();
        }
    }

    /// <summary>
    /// Reports that a screenshot was saved, notifying the connected client if available.
    /// </summary>
    public static void ReportScreenshotSaved(string path)
    {
        if (Instance != null && Instance._client != null)
        {
            var evt = new JObject
            {
                ["evt"] = "screenshot_saved",
                ["path"] = path
            };
            Instance.SendEvent(evt);
        }
    }

    /// <summary>
    /// Reports that the record-toggle shortcut (F9) was pressed, notifying the connected client
    /// if available. The desktop app owns the capture settings, so it decides start versus stop
    /// and answers with `record_start` / `record_stop`.
    /// </summary>
    public static void RequestRecordToggle()
    {
        if (Instance != null && Instance._client != null)
        {
            var evt = new JObject
            {
                ["evt"] = "shortcut",
                ["key"] = "record_toggle"
            };
            Instance.SendEvent(evt);
        }
    }

    /// <summary>
    /// Requests a clean exit, notifying the client and closing the application.
    /// </summary>
    public static void RequestQuit()
    {
        if (Instance != null)
        {
            Instance.HandleQuit();
        }
        else
        {
            Application.Quit();
        }
    }

    private void Start()
    {
        _controller = GetComponent<UmaYuLiveController>();
        UmaYuRaceController.Ensure(gameObject);
        OpenLog();

        try
        {
            _listener = new TcpListener(IPAddress.Loopback, UmaYuLiveBootstrap.Port);
            _listener.Start();
        }
        catch (Exception ex)
        {
            Log("failed to start listener: " + ex.Message);
            enabled = false;
            return;
        }

        Log("listening on 127.0.0.1:" + UmaYuLiveBootstrap.Port);
    }

    private void Update()
    {
        PumpAccept();

        if (_client != null)
        {
            PumpReceive();
            if (_client != null) PumpSend();
        }

        PumpStateEvents();
    }

    private void PumpAccept()
    {
        if (_client != null) return;
        if (!_listener.Server.Poll(0, SelectMode.SelectRead)) return;

        TcpClient client;
        try
        {
            client = _listener.AcceptTcpClient();
        }
        catch (Exception ex)
        {
            Log("accept failed: " + ex.Message);
            return;
        }

        client.NoDelay = true;
        _client = client;
        _lineBuffer.Length = 0;
        _sendQueue.Clear();
        _sendChunk = null;
        Log("client connected from " + client.Client.RemoteEndPoint);

        var ready = new JObject { ["evt"] = "ready", ["version"] = ProtocolVersion };
        SendEvent(ready);
        if (_lastLoadedMessage != null) SendEvent(_lastLoadedMessage);
        if (_lastManifestMessage != null) SendEvent(_lastManifestMessage);
        if (_controller != null && _controller.IsLiveActive) SendEvent(BuildStateMessage());
    }

    private void PumpReceive()
    {
        var socket = _client.Client;
        while (socket.Poll(0, SelectMode.SelectRead))
        {
            int available = socket.Available;
            if (available == 0)
            {
                HandleDisconnect("closed by peer");
                return;
            }

            var buffer = new byte[available];
            int read;
            try
            {
                read = socket.Receive(buffer);
            }
            catch (SocketException ex)
            {
                HandleDisconnect("receive failed: " + ex.SocketErrorCode);
                return;
            }
            if (read <= 0)
            {
                HandleDisconnect("end of stream");
                return;
            }

            _lineBuffer.Append(Encoding.UTF8.GetString(buffer, 0, read));
            if (_lineBuffer.Length > MaxLineLength)
            {
                HandleDisconnect("line too long");
                return;
            }

            DrainCompleteLines();
            if (_client == null) return;
        }
    }

    private void DrainCompleteLines()
    {
        while (true)
        {
            string buffered = _lineBuffer.ToString();
            int newline = buffered.IndexOf('\n');
            if (newline < 0) return;

            string line = buffered.Substring(0, newline).TrimEnd('\r');
            _lineBuffer.Remove(0, newline + 1);
            if (line.Length > 0 && line[0] == '\uFEFF') line = line.Substring(1);
            if (line.Length > 0) HandleLine(line);
        }
    }

    private void HandleLine(string line)
    {
        JObject message;
        try
        {
            message = JObject.Parse(line);
        }
        catch (Exception ex)
        {
            Log("invalid json line: " + ex.Message);
            SendError(null, "bad_json", ex.Message);
            return;
        }

        Log(message.Value<string>("cmd") == "race_trace"
            ? SummarizeRaceTraceForLog(line)
            : "recv " + line);
        int? requestId = message.Value<int?>("id");
        int? cmdId = message.Value<int?>("cmd_id") ?? requestId;
        _activeCmdId = cmdId;
        _activeCmdError = null;
        try
        {
            DispatchCommand(message, requestId);
        }
        catch (Exception ex)
        {
            Log("command failed: " + ex);
            SendError(requestId, "internal_error", ex.Message);
        }
        finally
        {
            _activeCmdId = null;
        }
        if (cmdId.HasValue) SendAck(cmdId.Value, _activeCmdError == null, _activeCmdError);
    }

    private void DispatchCommand(JObject message, int? requestId)
    {
        string cmd = message.Value<string>("cmd");
        if (string.IsNullOrEmpty(cmd))
        {
            SendError(requestId, "bad_request", "missing cmd");
            return;
        }

        switch (cmd)
        {
            case "ping":
                var pong = new JObject { ["evt"] = "pong" };
                if (requestId.HasValue) pong["id"] = requestId.Value;
                SendEvent(pong);
                return;

            case "load_song":
                HandleLoadSong(message, requestId);
                return;
            case "set_lineup":
                HandleSetLineup(message, requestId);
                return;
            case "play":
                HandlePlay(requestId);
                return;
            case "pause":
                HandlePause(requestId);
                return;
            case "seek":
                HandleSeek(message, requestId);
                return;
            case "stop":
                HandleStop(requestId);
                return;
            case "focus_window":
                HandleFocusWindow(requestId);
                return;
            case "set_camera":
                HandleSetCamera(message, requestId);
                return;
            case "set_fps":
                HandleSetFps(message, requestId);
                return;
            case "set_lyrics":
                HandleSetLyrics(message, requestId);
                return;
            case "set_mute":
                HandleSetMute(message, requestId);
                return;
            case "set_fov_dist":
                HandleSetFovDist(message, requestId);
                return;
            case "set_filter":
                HandleSetFilter(message, requestId);
                return;
            case "set_brightness":
                HandleSetBrightness(message, requestId);
                return;
            case "set_saturation":
                HandleSetSaturation(message, requestId);
                return;
            case "set_bloom":
                HandleSetBloom(message, requestId);
                return;
            case "set_color_depth":
                HandleSetColorDepth(message, requestId);
                return;
            case "set_window_mode":
                HandleSetWindowMode(message, requestId);
                return;
            case "set_resolution":
                HandleSetResolution(message, requestId);
                return;
            case "set_msaa":
                HandleSetMsaa(message, requestId);
                return;
            case "set_aa":
                HandleSetAa(message, requestId);
                return;
            case "set_lighting_fx":
                HandleSetLightingFx(message, requestId);
                return;
            case "set_fx":
                HandleSetFx(message, requestId);
                return;
            case "screenshot":
                HandleScreenshot(message, requestId);
                return;
            case "record_start":
                HandleRecordStart(message, requestId);
                return;
            case "record_stop":
                HandleRecordStop(requestId);
                return;
            case "get_fonts":
                HandleGetFonts(requestId);
                return;
            case "set_custom_lyrics":
                HandleSetCustomLyrics(message, requestId);
                return;
            case "set_lyrics_style":
                HandleSetLyricsStyle(message, requestId);
                return;
            case "dump_report":
                HandleDumpReport(requestId);
                return;
            case "dump_state":
                HandleDumpState(requestId);
                return;
            case "dev_get_objects":
                HandleDevGetObjects(requestId);
                return;
            case "dev_get_thumbs":
                HandleDevGetThumbs(message, requestId);
                return;
            case "dev_set_object_overrides":
                HandleDevSetObjectOverrides(message, requestId);
                return;
            case "dev_clear_object_overrides":
                HandleDevClearObjectOverrides(message, requestId);
                return;
            case "dev_set_xray":
                HandleDevSetXray(message, requestId);
                return;
            case "dev_set_skeleton":
                HandleDevSetSkeleton(message, requestId);
                return;
            case "dev_set_postfilm_color":
                HandleDevSetPostFilmColor(message, requestId);
                return;
            case "race_load":
            case "race_trace":
            case "race_start":
            case "race_pause":
            case "race_resume":
            case "race_seek":
            case "race_speed":
            case "race_audio":
            case "race_camera":
            case "race_hud":
            case "race_ui":
            case "race_close":
                HandleRaceCommand(message, requestId);
                return;
            case "quit":
                HandleQuit();
                return;
            default:
                SendError(requestId, "unknown_command", cmd);
                return;
        }
    }

    /// <summary>Forwards one `race_*` command to the Race 3D session; the Live path never sees it.</summary>
    private void HandleRaceCommand(JObject message, int? requestId)
    {
        if (UmaYuRaceController.Instance == null)
        {
            SendError(requestId, "internal_error", "race controller is not running");
            return;
        }
        UmaYuRaceController.Instance.HandleCommand(message, requestId);
    }

    private void HandleLoadSong(JObject message, int? requestId)
    {
        int musicId = message.Value<int?>("music_id") ?? 0;
        if (musicId <= 0)
        {
            SendError(requestId, "bad_request", "missing music_id");
            return;
        }

        // A load starts a new session: rotate the id before Unity emits the manifest and every
        // later event of this load, and keep the previous id when the request is rejected.
        string previousSession = _sessionId;
        _sessionId = NewSessionId();
        string error = _controller.LoadSong(musicId, requestId);
        if (error == null) return;
        _sessionId = previousSession;

        string details;
        if (error == "unknown_song") details = "music " + musicId + " not found in catalog";
        else if (error == "busy") details = "previous song is still loading";
        else details = "catalog still loading";
        SendError(requestId, error, details);
    }

    private void HandleSetLineup(JObject message, int? requestId)
    {
        var slots = message["slots"] as JArray;
        if (slots == null)
        {
            SendError(requestId, "bad_request", "missing slots");
            return;
        }

        var parsed = new List<UmaYuLiveController.LineupSlot>();
        foreach (JToken token in slots)
        {
            var slot = token as JObject;
            if (slot == null)
            {
                SendError(requestId, "bad_request", "slots must be objects");
                return;
            }
            parsed.Add(new UmaYuLiveController.LineupSlot
            {
                Pos = slot.Value<int?>("pos") ?? parsed.Count,
                CharaId = slot.Value<int?>("chara_id") ?? 0,
                DressId = slot.Value<int?>("dress_id") ?? 0,
                HeadId = slot.Value<int?>("head_id") ?? 0
            });
        }

        _requestedLineup = parsed;
        _controller.SetLineup(parsed);
    }

    private void HandlePlay(int? requestId)
    {
        if (!RequireLive(requestId)) return;
        var director = Director.instance;
        if (director._isPaused)
        {
            director.ResumeLive();
        }
        else if (director._liveCurrentTime >= director.totalTime - 0.05f)
        {
            director.SeekLive(0f);
            director.ResumeLive();
        }
        SendStateNow();
    }

    private void HandlePause(int? requestId)
    {
        if (!RequireLive(requestId)) return;
        if (!Director.instance._isPaused) Director.instance.PauseLive();
        SendStateNow();
    }

    private void HandleSeek(JObject message, int? requestId)
    {
        if (!RequireLive(requestId)) return;

        double secs = message.Value<double?>("secs") ?? -1.0;
        if (secs < 0)
        {
            SendError(requestId, "bad_request", "missing secs");
            return;
        }

        Director.instance.SeekLive((float)secs);
        SendStateNow();
    }

        private void HandleStop(int? requestId)
        {
            if (!RequireLive(requestId)) return;

            var director = Director.instance;
            if (!director._isPaused) director.PauseLive();
            director.SeekLive(0f);
            SendStateNow();
        }

        /// <summary>
        /// Re-raises the companion window above other desktop windows on request.
        /// </summary>
        /// <remarks>
        /// Additive and best effort: the platform wrapper logs a failed raise instead of throwing,
        /// and the Rust side elevates the window natively too, so a build without this command
        /// simply answers <c>unknown_command</c> (ignored) and the reveal still works.
        /// </remarks>
        private void HandleFocusWindow(int? requestId)
        {
            UmaYuLiveBootstrap.BringLiveWindowToFront();
            SendStateNow();
        }

        private void HandleSetCamera(JObject message, int? requestId)
        {
            if (!RequireLive(requestId)) return;

            string mode = message.Value<string>("mode");
            if (string.IsNullOrEmpty(mode) || !Director.instance.SetCameraMode(mode))
            {
                SendError(requestId, "bad_request", "mode must be auto, free, stage, face, fov or live");
                return;
            }

            Log("camera mode -> " + mode);
            SendStateNow();
        }

        private void HandleSetFps(JObject message, int? requestId)
        {
            int fps = message.Value<int?>("fps") ?? 60;
            if (fps != 30 && fps != 60 && fps != 120)
            {
                SendError(requestId, "bad_request", "fps must be 30, 60, or 120");
                return;
            }

            UmaYuLiveBootstrap.ApplyFps(fps);
            Log("fps -> " + fps);
            SendStateNow();
        }

        private void HandleSetLyrics(JObject message, int? requestId)
        {
            bool? enabled = message.Value<bool?>("enabled");
            if (!enabled.HasValue)
            {
                SendError(requestId, "bad_request", "missing enabled");
                return;
            }

            UmaYuLiveBootstrap.SetLyricsEnabled(enabled.Value);
            Log("lyrics -> " + (enabled.Value ? "on" : "off"));
            SendStateNow();
        }

        /// <summary>Mutes or unmutes the live audio (M shortcut in either window).</summary>
        private void HandleSetMute(JObject message, int? requestId)
        {
            bool? muted = message.Value<bool?>("muted");
            if (!muted.HasValue)
            {
                SendError(requestId, "bad_request", "missing muted");
                return;
            }

            UmaYuLiveBootstrap.SetMuted(muted.Value);
            Log("muted -> " + (muted.Value ? "on" : "off"));
            SendStateNow();
        }

        private void HandleSetFovDist(JObject message, int? requestId)
        {
            float? dist = message.Value<float?>("dist");
            if (!dist.HasValue)
            {
                SendError(requestId, "bad_request", "missing dist");
                return;
            }

            float clamped = Mathf.Clamp(dist.Value, Director.FOV_DISTANCE_MIN, Director.FOV_DISTANCE_MAX);
            UmaYuLiveBootstrap.FovDistance = clamped;
            if (Director.instance != null)
            {
                Director.instance.FovDistance = clamped;
            }
            Log("fov_dist -> " + clamped);
            SendStateNow();
        }

        private void HandleSetFilter(JObject message, int? requestId)
        {
            string filter = message.Value<string>("filter");
            if (string.IsNullOrEmpty(filter))
            {
                SendError(requestId, "bad_request", "missing filter");
                return;
            }

            filter = filter.ToLowerInvariant();
            if (filter == "off") filter = "none";
            if (filter == "monochrome" || filter == "blackandwhite") filter = "bw";
            if (filter != "none" && filter != "warm" && filter != "cool" &&
                filter != "vivid" && filter != "pastel" && filter != "bw" && filter != "sepia" &&
                filter != "cinematic")
            {
                SendError(requestId, "bad_request", "invalid filter: " + filter);
                return;
            }

            UmaYuLiveBootstrap.ColorFilter = filter;
            if (Director.instance != null)
            {
                Director.instance.SetColorFilter(filter);
            }
            Log("filter -> " + filter);
            SendStateNow();
        }

        private void HandleSetBrightness(JObject message, int? requestId)
        {
            float? ev = message.Value<float?>("ev");
            if (!ev.HasValue)
            {
                SendError(requestId, "bad_request", "missing ev");
                return;
            }

            float clamped = Mathf.Clamp(ev.Value, -1f, 1f);
            UmaYuLiveBootstrap.Brightness = clamped;
            if (Director.instance != null)
            {
                Director.instance.SetBrightness(clamped);
            }
            Log("brightness -> " + clamped);
            SendStateNow();
        }

        private void HandleSetSaturation(JObject message, int? requestId)
        {
            float? v = message.Value<float?>("v");
            if (!v.HasValue)
            {
                SendError(requestId, "bad_request", "missing v");
                return;
            }

            float clamped = Mathf.Clamp(v.Value, -100f, 100f);
            UmaYuLiveBootstrap.Saturation = clamped;
            if (Director.instance != null)
            {
                Director.instance.SetSaturation(clamped);
            }
            Log("saturation -> " + clamped);
            SendStateNow();
        }

        private void HandleSetBloom(JObject message, int? requestId)
        {
            float? rate = message.Value<float?>("rate");
            if (!rate.HasValue)
            {
                SendError(requestId, "bad_request", "missing rate");
                return;
            }

            float clamped = Mathf.Clamp(rate.Value, 0f, 2f);
            UmaYuLiveBootstrap.BloomRate = clamped;
            if (Director.instance != null)
            {
                Director.instance.SetBloomRate(clamped);
            }
            Log("bloom_rate -> " + clamped);
            SendStateNow();
        }

        private void HandleSetColorDepth(JObject message, int? requestId)
        {
            float? v = message.Value<float?>("v");
            if (!v.HasValue)
            {
                SendError(requestId, "bad_request", "missing v");
                return;
            }

            float clamped = Mathf.Clamp(v.Value, -100f, 100f);
            UmaYuLiveBootstrap.ColorDepth = clamped;
            if (Director.instance != null)
            {
                Director.instance.SetColorDepth(clamped);
            }
            Log("color_depth -> " + clamped);
            SendStateNow();
        }

        private void HandleSetWindowMode(JObject message, int? requestId)
        {
            string mode = message.Value<string>("mode") ?? "windowed";
            Log("window_mode -> " + mode);
            UmaYuLiveBootstrap.ApplyWindowMode(mode);
            SendStateNow();
        }

        private void HandleSetResolution(JObject message, int? requestId)
        {
            int width = message.Value<int?>("width") ?? 0;
            int height = message.Value<int?>("height") ?? 0;
            bool isAuto = width == 0 && height == 0;
            if (!isAuto && !UmaYuLiveBootstrap.IsValidWindowPair(width, height))
            {
                SendError(requestId, "bad_request", "resolution must be 0x0 (auto) or valid WxH within 320x180..7680x4320");
                return;
            }

            Log("resolution -> " + (isAuto ? "auto" : width + "x" + height));
            UmaYuLiveBootstrap.ApplyResolution(width, height);
            SendStateNow();
        }

        /// <summary>Sets the MSAA level of the Unity window (0 = off, 2/4/8/16; 16 clamps
        /// to 8, the URP limit); answers with a fresh state event carrying the effective level.</summary>
        private void HandleSetMsaa(JObject message, int? requestId)
        {
            int level = message.Value<int?>("level") ?? -1;
            if (level != 0 && level != 2 && level != 4 && level != 8 && level != 16)
            {
                SendError(requestId, "bad_request", "level must be 0, 2, 4, 8 or 16");
                return;
            }

            UmaYuLiveBootstrap.ApplyMsaa(level);
            Log("msaa -> " + UmaYuLiveBootstrap.MsaaEffective + "x (requested " + level + ")");
            SendStateNow();
        }

        /// <summary>Partial anti-aliasing update: msaa plus the SMAA/FXAA switches and weights,
        /// any subset accepted. Phase 1 stores state only, so the frame is unchanged.</summary>
        private void HandleSetAa(JObject message, int? requestId)
        {
            int? msaa = message.Value<int?>("msaa");
            bool? smaaEnabled = message.Value<bool?>("smaa_enabled");
            double? smaaWeightRaw = message.Value<double?>("smaa_weight");
            bool? fxaaEnabled = message.Value<bool?>("fxaa_enabled");
            double? fxaaWeightRaw = message.Value<double?>("fxaa_weight");
            if (msaa == null && smaaEnabled == null && smaaWeightRaw == null && fxaaEnabled == null && fxaaWeightRaw == null)
            {
                SendError(requestId, "bad_request", "set_aa requires at least one of msaa, smaa_enabled, smaa_weight, fxaa_enabled, fxaa_weight");
                return;
            }
            if (msaa.HasValue && msaa.Value != 0 && msaa.Value != 2 && msaa.Value != 4 && msaa.Value != 8 && msaa.Value != 16)
            {
                SendError(requestId, "bad_request", "msaa must be 0, 2, 4, 8 or 16");
                return;
            }
            if ((smaaWeightRaw.HasValue && (double.IsNaN(smaaWeightRaw.Value) || double.IsInfinity(smaaWeightRaw.Value)))
                || (fxaaWeightRaw.HasValue && (double.IsNaN(fxaaWeightRaw.Value) || double.IsInfinity(fxaaWeightRaw.Value))))
            {
                SendError(requestId, "bad_request", "weights must be finite numbers");
                return;
            }

            float? smaaWeight = smaaWeightRaw.HasValue ? Mathf.Clamp01((float)smaaWeightRaw.Value) : (float?)null;
            float? fxaaWeight = fxaaWeightRaw.HasValue ? Mathf.Clamp01((float)fxaaWeightRaw.Value) : (float?)null;

            if (msaa.HasValue) UmaYuLiveBootstrap.ApplyMsaa(msaa.Value);
            UmaYuLiveBootstrap.ApplyAntiAliasing(smaaEnabled, smaaWeight, fxaaEnabled, fxaaWeight);
            Log("aa -> msaa=" + UmaYuLiveBootstrap.MsaaEffective
                + " smaa=" + UmaYuLiveBootstrap.SmaaEnabled + "/" + UmaYuLiveBootstrap.SmaaWeight
                + " fxaa=" + UmaYuLiveBootstrap.FxaaEnabled + "/" + UmaYuLiveBootstrap.FxaaWeight);
            SendStateNow();
        }

        /// <summary>Partial lighting-FX update: planar reflection, SSGI and SSAO switches and
        /// weights, any subset accepted. Phase 1 stores state only, so the frame is unchanged.</summary>
        private void HandleSetLightingFx(JObject message, int? requestId)
        {
            bool? planarReflectionEnabled = message.Value<bool?>("planar_reflection_enabled");
            double? planarReflectionWeightRaw = message.Value<double?>("planar_reflection_weight");
            bool? ssgiEnabled = message.Value<bool?>("ssgi_enabled");
            double? ssgiWeightRaw = message.Value<double?>("ssgi_weight");
            bool? ssaoEnabled = message.Value<bool?>("ssao_enabled");
            double? ssaoWeightRaw = message.Value<double?>("ssao_weight");
            if (planarReflectionEnabled == null && planarReflectionWeightRaw == null
                && ssgiEnabled == null && ssgiWeightRaw == null
                && ssaoEnabled == null && ssaoWeightRaw == null)
            {
                SendError(requestId, "bad_request", "set_lighting_fx requires at least one lighting field");
                return;
            }
            if ((planarReflectionWeightRaw.HasValue && (double.IsNaN(planarReflectionWeightRaw.Value) || double.IsInfinity(planarReflectionWeightRaw.Value)))
                || (ssgiWeightRaw.HasValue && (double.IsNaN(ssgiWeightRaw.Value) || double.IsInfinity(ssgiWeightRaw.Value)))
                || (ssaoWeightRaw.HasValue && (double.IsNaN(ssaoWeightRaw.Value) || double.IsInfinity(ssaoWeightRaw.Value))))
            {
                SendError(requestId, "bad_request", "weights must be finite numbers");
                return;
            }

            float? planarReflectionWeight = planarReflectionWeightRaw.HasValue
                ? Mathf.Clamp01((float)planarReflectionWeightRaw.Value)
                : (float?)null;
            float? ssgiWeight = ssgiWeightRaw.HasValue ? Mathf.Clamp01((float)ssgiWeightRaw.Value) : (float?)null;
            float? ssaoWeight = ssaoWeightRaw.HasValue ? Mathf.Clamp01((float)ssaoWeightRaw.Value) : (float?)null;

            UmaYuLiveBootstrap.ApplyLightingFx(
                planarReflectionEnabled, planarReflectionWeight, ssgiEnabled, ssgiWeight, ssaoEnabled, ssaoWeight);
            Log("lighting_fx -> planar_reflection=" + UmaYuLiveBootstrap.PlanarReflectionEnabled + "/" + UmaYuLiveBootstrap.PlanarReflectionWeight
                + " ssgi=" + UmaYuLiveBootstrap.SsgiEnabled + "/" + UmaYuLiveBootstrap.SsgiWeight
                + " ssao=" + UmaYuLiveBootstrap.SsaoEnabled + "/" + UmaYuLiveBootstrap.SsaoWeight);
            SendStateNow();
        }

        private void HandleSetFx(JObject message, int? requestId)
        {
            if (!RequireLive(requestId)) return;

            // Every field is an optional independent layer switch; any subset is accepted.
            bool? face = message.Value<bool?>("face");
            bool? stage = message.Value<bool?>("stage");
            bool? cyalume = message.Value<bool?>("cyalume");
            bool? monitor = message.Value<bool?>("monitor");
            bool? laser = message.Value<bool?>("laser");
            bool? lyrics = message.Value<bool?>("lyrics");
            if (face == null && stage == null && cyalume == null && monitor == null && laser == null && lyrics == null)
            {
                SendError(requestId, "bad_request", "set_fx requires at least one fx field");
                return;
            }

            var director = Director.instance;
            bool applied = false;

            if (face != null && director.SetFaceEnabled(face.Value))
            {
                Log("face -> " + (face.Value ? "on" : "off"));
                applied = true;
            }
            if (stage != null && director.SetFxStage(stage.Value))
            {
                Log("fx stage -> " + (stage.Value ? "on" : "off"));
                applied = true;
            }
            if (cyalume != null && director.SetFxCyalume(cyalume.Value))
            {
                Log("fx cyalume -> " + (cyalume.Value ? "on" : "off"));
                applied = true;
            }
            if (monitor != null && director.SetFxMonitor(monitor.Value))
            {
                Log("fx monitor -> " + (monitor.Value ? "on" : "off"));
                applied = true;
            }
            if (laser != null && director.SetFxLaser(laser.Value))
            {
                Log("fx laser -> " + (laser.Value ? "on" : "off"));
                applied = true;
            }
            if (lyrics != null)
            {
                UmaYuLiveBootstrap.SetLyricsEnabled(lyrics.Value);
                Log("fx lyrics -> " + (lyrics.Value ? "on" : "off"));
                applied = true;
            }

            if (applied) SendStateNow();
        }

        private void HandleScreenshot(JObject message, int? requestId)
        {
            if (!RequireRenderableScene(requestId)) return;

            string path = message.Value<string>("path");
            if (string.IsNullOrEmpty(path))
            {
                SendError(requestId, "bad_request", "missing or empty path");
                return;
            }

            int scale = message.Value<int?>("scale") ?? 1;
            if (scale < 1) scale = 1;
            if (scale > 4) scale = 4;

            StartCoroutine(UmaYuSharedConfig.CaptureScreenshotCoroutine(path, scale, (success, result) =>
            {
                if (success)
                {
                    Log("screenshot saved to: " + path + " (scale=" + scale + ")");
                    var evt = new JObject
                    {
                        ["evt"] = "screenshot_saved",
                        ["path"] = path
                    };
                    if (requestId.HasValue) evt["id"] = requestId.Value;
                    SendEvent(evt);
                }
                else
                {
                    Log("screenshot failed: " + result);
                    SendError(requestId, "screenshot_failed", result);
                }
            }));
        }

    /// <summary>Validates one `record_start` payload (output path, FFmpeg executable, resolution,
    /// framerate, quality, format, encoder and audio flag) and hands it to the capture engine.
    /// A request that cannot be honoured right now is refused with an honest error code:
    /// `not_ready` when no live is on screen, `already_recording` while a session is running.</summary>
    private void HandleRecordStart(JObject message, int? requestId)
    {
        string path = message.Value<string>("path");
        if (string.IsNullOrWhiteSpace(path))
        {
            SendError(requestId, "bad_request", "missing or empty path");
            return;
        }

        string ffmpegPath = message.Value<string>("ffmpeg_path");
        if (string.IsNullOrWhiteSpace(ffmpegPath) || !File.Exists(ffmpegPath))
        {
            SendError(requestId, "bad_request", "ffmpeg_path must be an existing file");
            return;
        }

        int width = message.Value<int?>("width") ?? -1;
        int height = message.Value<int?>("height") ?? -1;
        if (!IsSupportedRecordSize(width, height))
        {
            SendError(requestId, "bad_request",
                "width/height must be 0x0 (match window) or even sizes within 320..3840 x 180..2160");
            return;
        }

        int fps = message.Value<int?>("fps") ?? 0;
        if (fps != 30 && fps != 60)
        {
            SendError(requestId, "bad_request", "fps must be 30 or 60");
            return;
        }

        string quality = message.Value<string>("quality");
        if (quality != "compact" && quality != "standard" && quality != "high" && quality != "ultra")
        {
            SendError(requestId, "bad_request", "quality must be compact, standard, high or ultra");
            return;
        }

        string format = message.Value<string>("format");
        if (format != "mp4" && format != "mkv")
        {
            SendError(requestId, "bad_request", "format must be mp4 or mkv");
            return;
        }

        string encoder = message.Value<string>("encoder");
        if (encoder != "auto" && encoder != "cpu_h264" && encoder != "hevc")
        {
            SendError(requestId, "bad_request", "encoder must be auto, cpu_h264 or hevc");
            return;
        }

        JToken audio = message["audio"];
        if (audio == null || audio.Type != JTokenType.Boolean)
        {
            SendError(requestId, "bad_request", "audio must be true or false");
            return;
        }

        Log("record_start validated: " + path + " (" + width + "x" + height + " @ " + fps + " fps, "
            + quality + ", " + format + ", " + encoder + ", audio=" + audio.Value<bool>() + ")");

        if (!_controller.IsLiveActive)
        {
            SendStateNow();
            SendError(requestId, "not_ready", "no live scene is active; load a song before recording");
            return;
        }

        var recorder = UmaYuVideoRecorder.Ensure(gameObject);
        var request = new RecordRequest
        {
            Path = path,
            FfmpegPath = ffmpegPath,
            Width = width,
            Height = height,
            Fps = fps,
            Quality = quality,
            Format = format,
            Encoder = encoder,
            Audio = audio.Value<bool>()
        };

        string code, error;
        if (!recorder.TryStart(request, out code, out error))
        {
            SendStateNow();
            SendError(requestId, code, error);
            return;
        }

        Log("record_start accepted: " + path);
        SendStateNow();
    }

    /// <summary>Stops the active capture session. The file is finalized on a recorder worker
    /// thread and announced with `evt:recording_saved` or `evt:recording_error`.</summary>
    private void HandleRecordStop(int? requestId)
    {
        var recorder = UmaYuVideoRecorder.Instance;
        if (recorder == null || !recorder.IsBusy)
        {
            SendError(requestId, "not_recording", "no recording is running");
            return;
        }

        recorder.RequestStop();
        Log("record_stop accepted");
        SendStateNow();
    }

    /// <summary>Whether a requested capture size is one the encoders accept: `0x0` asks for the
    /// window size, otherwise both sides must be even and inside the 320..3840 x 180..2160 range
    /// (H.264/H.265 4:2:0 encoders reject odd dimensions).</summary>
    private static bool IsSupportedRecordSize(int width, int height)
    {
        if (width == 0 && height == 0) return true;
        return width % 2 == 0 && height % 2 == 0
            && width >= 320 && width <= 3840
            && height >= 180 && height <= 2160;
    }

    /// <summary>Answers `get_fonts` with the subtitle font catalogue: the bundled SIL OFL 1.1
    /// families (pinned, in product order) followed by the fonts installed on this machine, plus a
    /// flat `fonts` array for readers that predate the split.</summary>
    private void HandleGetFonts(int? requestId)
    {
        List<string> builtin;
        List<string> system;
        UmaYuSubtitleController.AvailableFonts(out builtin, out system);

        var flat = new JArray();
        for (int i = 0; i < builtin.Count; i++) flat.Add(builtin[i]);
        for (int i = 0; i < system.Count; i++) flat.Add(system[i]);

        var evt = new JObject
        {
            ["evt"] = "fonts",
            ["builtin"] = new JArray(builtin),
            ["system"] = new JArray(system),
            ["fonts"] = flat
        };
        if (requestId.HasValue) evt["id"] = requestId.Value;
        Log("fonts -> " + builtin.Count + " builtin, " + system.Count + " system");
        SendEvent(evt);
    }

    /// <summary>Applies a subtitle track: `source: "custom"` installs the given cue table for
    /// `music_id`, `source: "game"` switches back to the song's own lyrics. The visible lyric is
    /// recomputed immediately, so a paused frame updates the moment the command lands.</summary>
    private void HandleSetCustomLyrics(JObject message, int? requestId)
    {
        JToken sourceToken = message["source"];
        string source = sourceToken != null ? sourceToken.Value<string>() : null;
        if (source != "game" && source != "custom")
        {
            SendError(requestId, "bad_request", "source must be game or custom");
            return;
        }

        JToken musicToken = message["music_id"];
        if (musicToken == null || musicToken.Type != JTokenType.Integer)
        {
            SendError(requestId, "bad_request", "music_id must be an integer");
            return;
        }
        int musicId = musicToken.Value<int>();
        if (musicId <= 0)
        {
            SendError(requestId, "bad_request", "music_id must be positive");
            return;
        }

        string trackLabel = message.Value<string>("track_label") ?? "";
        var cues = new List<UmaYuSubtitleCue>();

        if (source == "custom")
        {
            JArray cueArray = message["cues"] as JArray;
            if (cueArray == null)
            {
                SendError(requestId, "bad_request", "cues must be an array when source is custom");
                return;
            }
            for (int i = 0; i < cueArray.Count; i++)
            {
                var item = cueArray[i] as JObject;
                if (item == null)
                {
                    SendError(requestId, "bad_request", "cues[" + i + "] must be an object");
                    return;
                }
                JToken startToken = item["start_ms"];
                JToken endToken = item["end_ms"];
                if (startToken == null || startToken.Type != JTokenType.Integer
                    || endToken == null || endToken.Type != JTokenType.Integer)
                {
                    SendError(requestId, "bad_request",
                        "cues[" + i + "] needs integer start_ms and end_ms");
                    return;
                }
                int startMs = startToken.Value<int>();
                int endMs = endToken.Value<int>();
                if (startMs < 0 || endMs <= startMs)
                {
                    SendError(requestId, "bad_request",
                        "cues[" + i + "] needs 0 <= start_ms < end_ms");
                    return;
                }
                cues.Add(new UmaYuSubtitleCue(startMs / 1000f, endMs / 1000f,
                    item.Value<string>("text") ?? ""));
            }
            cues.Sort((left, right) => left.StartSec.CompareTo(right.StartSec));
        }

        var controller = ResolveSubtitleController();
        if (controller == null)
        {
            SendError(requestId, "subtitle_unavailable", "no live viewer is bound to subtitles");
            return;
        }

        controller.SetCustomLyrics(musicId, source, trackLabel, cues);
        Log("subtitle source -> " + source
            + (source == "custom" ? " (" + trackLabel + ", " + cues.Count + " cues)" : ""));
        SendStateNow();
    }

    /// <summary>Applies a custom subtitle style (family, size, bold, italic, color). Every field is
    /// optional; values outside the supported range are refused, and the visible lyric is
    /// recomputed immediately so a paused frame reflects the new font.</summary>
    private void HandleSetLyricsStyle(JObject message, int? requestId)
    {
        JToken sizeToken = message["font_size"];
        int? fontSize = null;
        if (sizeToken != null)
        {
            if (sizeToken.Type != JTokenType.Integer)
            {
                SendError(requestId, "bad_request", "font_size must be an integer");
                return;
            }
            fontSize = sizeToken.Value<int>();
            if (!UmaYuSubtitleController.IsSupportedFontSize(fontSize.Value))
            {
                SendError(requestId, "bad_request", "font_size must be within 10..36");
                return;
            }
        }

        JToken boldToken = message["bold"];
        if (boldToken != null && boldToken.Type != JTokenType.Boolean)
        {
            SendError(requestId, "bad_request", "bold must be true or false");
            return;
        }
        JToken italicToken = message["italic"];
        if (italicToken != null && italicToken.Type != JTokenType.Boolean)
        {
            SendError(requestId, "bad_request", "italic must be true or false");
            return;
        }

        JToken colorToken = message["color"];
        string color = null;
        if (colorToken != null)
        {
            if (colorToken.Type != JTokenType.String)
            {
                SendError(requestId, "bad_request", "color must be a #RRGGBB string");
                return;
            }
            color = colorToken.Value<string>();
            Color parsed;
            if (!UmaYuSubtitleController.TryParseColor(color, out parsed))
            {
                SendError(requestId, "bad_request", "color must be a #RRGGBB string");
                return;
            }
        }

        var controller = ResolveSubtitleController();
        if (controller == null)
        {
            SendError(requestId, "subtitle_unavailable", "no live viewer is bound to subtitles");
            return;
        }

        controller.SetStyle(message.Value<string>("font_family"),
            fontSize,
            boldToken != null ? boldToken.Value<bool>() : (bool?)null,
            italicToken != null ? italicToken.Value<bool>() : (bool?)null,
            color);
        Log("subtitle style -> " + controller.FontFamily + " " + controller.FontSize
            + (controller.Bold ? " bold" : "") + (controller.Italic ? " italic" : "")
            + " " + controller.ColorHex);
        SendStateNow();
    }

    /// <summary>The subtitle controller of the live viewer on screen, bound on demand.</summary>
    private static UmaYuSubtitleController ResolveSubtitleController()
    {
        if (UmaYuSubtitleController.Instance != null) return UmaYuSubtitleController.Instance;
        return UmaYuSubtitleController.Ensure(LiveViewerUI.Instance);
    }

    /// <summary>Writes one self-contained bug report: the last 500 trace
    /// lines, the current state, the DevTools inventory, the requested lineup, the render
    /// profile and build information. The answer is a `report_saved {path}` event.</summary>
    private void HandleDumpReport(int? requestId)
    {
        if (!RequireLive(requestId)) return;

        var director = Director.instance;
        int musicId = director != null ? director.MusicId : 0;
        double time = director != null ? director._liveCurrentTime : 0.0;

        try
        {
            var state = BuildStateMessage();
            var report = new JObject
            {
                ["report_version"] = 1,
                ["generated_at"] = DateTime.Now.ToString("yyyy-MM-dd'T'HH:mm:ss.fffzzz", CultureInfo.InvariantCulture),
                ["session_id"] = _sessionId,
                ["music_id"] = musicId,
                ["build"] = BuildInfo(),
                ["lineup"] = BuildLineupArray(),
                ["render_profile"] = BuildRenderProfile(state),
                ["settings"] = new JObject
                {
                    ["fps"] = state.Value<int>("fps"),
                    ["fov_dist"] = state.Value<double>("fov_dist"),
                    ["window_mode"] = state.Value<string>("window_mode")
                },
                ["state"] = state,
                ["trace"] = UmaYuTrace.ReadTail(500)
            };

            var devObjects = BuildDevObjects();
            if (devObjects != null) report["dev_objects"] = devObjects;

            string path = WriteReport(musicId, report);
            Log("report saved to: " + path);
            UmaYuTrace.Trace(UmaYuTrace.CategoryIpc, musicId, time, "dump_report", "report saved", path);

            var evt = new JObject
            {
                ["evt"] = "report_saved",
                ["session_id"] = _sessionId,
                ["path"] = path
            };
            if (requestId.HasValue) evt["id"] = requestId.Value;
            SendEvent(evt);
        }
        catch (Exception ex)
        {
            Log("dump_report failed: " + ex);
            UmaYuTrace.Trace(UmaYuTrace.CategoryIpc, musicId, time, "dump_report", "report failed", ex.Message);
            SendError(requestId, "report_failed", ex.Message);
        }
    }

    /// <summary>Answers with the state snapshot: playback time, lineup,
    /// the applied camera pose with its active key and branch, the attached props and the FX
    /// layer state. Read-only; never changes playback.</summary>
    private void HandleDumpState(int? requestId)
    {
        if (!RequireLive(requestId)) return;

        var director = Director.instance;
        var message = new JObject
        {
            ["evt"] = "dump_state",
            ["session_id"] = _sessionId,
            ["music_id"] = director != null ? director.MusicId : 0,
            ["time"] = Math.Round(director != null ? director._liveCurrentTime : 0.0, 3),
            ["lineup"] = BuildLineupArray(),
            ["camera"] = BuildCameraState(director),
            ["props"] = BuildPropStates(director),
            ["stage_objects"] = BuildStageObjectStates(director),
            ["stage_backdrop"] = BuildBackdropStates(director),
            ["volume"] = BuildVolumeState(),
            ["global_shader"] = BuildGlobalShaderState(),
            ["uv_scroll_bindings"] = BuildUvScrollBindings(),
            ["lights"] = BuildLightStates(),
            ["chara_tints"] = BuildCharacterTintStates(director),
            ["fx_effects"] = BuildEffectStates(director),
            ["post_film"] = BuildPostFilmState(),
            ["monitors"] = BuildMonitorStates(),
            ["fx"] = BuildFxState(director),
            ["anti_aliasing"] = BuildAntiAliasingState(),
            ["lighting_fx"] = BuildLightingFxState(),
            ["camera_debug"] = BuildCameraDebug(director),
            ["screenshot_png_b64"] = JValue.CreateNull()
        };
        if (requestId.HasValue) message["id"] = requestId.Value;
        SendEvent(message);
    }

    /// <summary>Appendix D `camera_debug` payload of the live timeline control. An empty object
    /// is returned before the control exists (or before a song is loaded), never null, so the
    /// field is always present and the existing `dump_state` keys are untouched.</summary>
    private static JObject BuildCameraDebug(Director director)
    {
        LiveTimelineControl control = director != null ? director._liveTimelineControl : null;
        return control != null ? control.BuildCameraDebugJson() : new JObject();
    }

    /// <summary>Applied camera pose. In auto mode the timeline snapshot is reported (active key,
    /// branch and authored delta); any other mode reports the active camera transform as-is.</summary>
    private static JObject BuildCameraState(Director director)
    {
        string mode = director != null ? director.CameraMode : "auto";
        var camera = director != null ? director.ActiveCamera : null;

        Vector3 position = camera != null ? camera.transform.position : Vector3.zero;
        Vector3 lookAt = camera != null ? position + camera.transform.forward * 10f : Vector3.zero;
        float fov = camera != null ? camera.fieldOfView : 0f;
        int activeKeyFrame = -1;
        string branch = "none";
        float authoredDelta = 0f;

        LiveTimelineControl control = director != null ? director._liveTimelineControl : null;
        LiveTimelineControl.CameraSnapshot snapshot;
        if (mode == "auto" && control != null && control.TryGetCameraSnapshot(out snapshot))
        {
            position = snapshot.position;
            lookAt = snapshot.lookAt;
            fov = snapshot.fov;
            activeKeyFrame = snapshot.activeKeyFrame;
            branch = snapshot.branch;
            authoredDelta = snapshot.authoredDelta;
        }

        return new JObject
        {
            ["mode"] = mode,
            ["pos"] = VectorArray(position),
            ["look_at"] = VectorArray(lookAt),
            ["fov"] = Math.Round(fov, 2),
            ["active_key_frame"] = activeKeyFrame,
            ["branch"] = branch,
            ["authored_delta"] = Math.Round(authoredDelta, 4)
        };
    }

    /// <summary>One vector as a JSON array of four-decimal numbers, so checkpoints compare
    /// bit-for-bit between runs of the same build and profile.</summary>
    private static JArray VectorArray(Vector3 value)
    {
        return new JArray(
            Math.Round(value.x, 4),
            Math.Round(value.y, 4),
            Math.Round(value.z, 4));
    }

    /// <summary>One vector2 as a JSON array of four-decimal numbers.</summary>
    private static JArray VectorArray(Vector2 value)
    {
        return new JArray(
            Math.Round(value.x, 4),
            Math.Round(value.y, 4));
    }

    /// <summary>One vector4 as a JSON array of four-decimal numbers.</summary>
    private static JArray VectorArray(Vector4 value)
    {
        return new JArray(
            Math.Round(value.x, 4),
            Math.Round(value.y, 4),
            Math.Round(value.z, 4),
            Math.Round(value.w, 4));
    }

    /// <summary>One colour as a JSON array of four-decimal numbers.</summary>
    private static JArray ColorArray(Color value)
    {
        return new JArray(
            Math.Round(value.r, 4),
            Math.Round(value.g, 4),
            Math.Round(value.b, 4),
            Math.Round(value.a, 4));
    }

    /// <summary>The three authored post-film colour/vignette layers with the resolved mode,
    /// colour, vignette mask parameters, the colour space each layer was composited in and the
    /// track (main or MultiCamera bank) each layer read. Additive and read-only: it reports the
    /// state applied on the last evaluated frame.</summary>
    private static JObject BuildPostFilmState()
    {
        PostFilmOverlayDriver driver = PostFilmOverlayDriver.Instance;
        var layers = new JArray();
        var result = new JObject
        {
            ["enabled"] = UmaYuLiveBootstrap.PostFilmColorEnabled,
            ["created"] = false,
            ["shader"] = "none",
            ["cut_in"] = false,
            ["hdr_ready"] = LivePostFilmColorDiagnostics.Ready,
            ["hdr_shader"] = LivePostFilmColorDiagnostics.ShaderName,
            ["pass_event"] = LivePostFilmColorDiagnostics.PassEvent,
            ["pass_order"] = LivePostFilmColorDiagnostics.PassOrder,
            ["multiply_gain"] = Math.Round(LivePostFilmColorDiagnostics.MultiplyGain, 4),
            ["applied_hdr_layers"] = LivePostFilmColorDiagnostics.AppliedLayers,
            ["mask_tail_gain"] = Math.Round(LivePostFilmColorDiagnostics.MaskTailGain, 4),
            ["depth_grid"] = LivePostFilmColorDiagnostics.DepthGrid != null,
            ["layers"] = layers
        };

        if (driver == null)
            return result;

        PostFilmColorLayers colorLayers = driver.ColorLayers;
        result["created"] = colorLayers.IsCreated;
        result["shader"] = colorLayers.ShaderName;
        result["additive_blend"] = colorLayers.AdditiveBlend;
        result["cut_in"] = driver.IsCutInActive;
        result["frame_space"] = colorLayers.FrameSpace;

        for (int layer = 0; layer < PostFilmColorLayers.LayerCount; layer++)
        {
            PostFilmColorState state = colorLayers.AppliedState(layer);
            layers.Add(new JObject
            {
                ["layer"] = layer + 1,
                ["visible"] = colorLayers.IsLayerVisible(layer),
                ["space"] = colorLayers.LayerSpace(layer),
                ["mode"] = state.mode.ToString(),
                ["color_type"] = state.colorType.ToString(),
                ["power"] = Math.Round(state.power, 4),
                ["applied_power"] = Math.Round(colorLayers.AppliedPower(layer), 4),
                ["color0"] = ColorArray(state.color0),
                ["offset"] = VectorArray(state.offsetParam),
                ["option"] = VectorArray(state.optionParam),
                ["scale"] = VectorArray(state.filmScale),
                ["roll"] = Math.Round(state.rollAngle, 4),
                ["depth_power"] = Math.Round(state.depthPower, 4),
                ["depth_clip"] = Math.Round(state.depthClip, 4),
                ["color_blend"] = state.colorBlend.ToString(),
                ["blend_factor"] = Math.Round(state.colorBlendFactor, 4),
                ["masked_fraction"] = Math.Round(colorLayers.MaskedFraction(layer), 4),
                ["depth_attenuated_fraction"] = Math.Round(colorLayers.DepthAttenuatedFraction(layer), 4),
                ["key_frame"] = state.keyFrame,
                ["multi_camera_bank"] = state.multiCameraBank
            });
        }

        return result;
    }

    /// <summary>Every bound stage-monitor material with the authored control track that drives it,
    /// the bound texture / monitor-camera take, the applied colour fade and the filter state.
    /// Additive and read-only.</summary>
    private static JObject BuildMonitorStates()
    {
        StageMonitorDriver driver = StageMonitorDriver.Instance;
        var bindings = new JArray();
        var result = new JObject { ["bindings"] = bindings };

        if (driver == null)
            return result;

        var collected = new List<StageMonitorDriver.MonitorBindingState>();
        driver.CollectBindingStates(collected);

        for (int i = 0; i < collected.Count; i++)
        {
            StageMonitorDriver.MonitorBindingState state = collected[i];
            bindings.Add(new JObject
            {
                ["monitor"] = state.monitor,
                ["renderer"] = state.renderer,
                ["material"] = state.material,
                ["shader"] = state.shader,
                ["bound"] = state.bound,
                ["color_fade"] = ColorArray(state.colorFade),
                ["filter_tex_scale"] = Math.Round(state.filterTexScale, 4),
                ["alpha"] = Math.Round(state.alpha, 4),
                ["main_texture"] = state.mainTexture,
                ["main_texture_size"] = state.mainTextureSize,
                ["filter_texture"] = state.filterTexture,
                ["fade_texture"] = state.fadeTexture,
                ["camera_take"] = state.cameraTake,
                ["use_blend_mode"] = state.useBlendMode,
                ["src_blend_mode"] = state.srcBlendMode,
                ["dst_blend_mode"] = state.dstBlendMode,
                ["render_queue"] = state.renderQueue
            });
        }

        return result;
    }

    /// <summary>Every enabled scene light with the values the character toon shaders consume, so a
    /// frame that clips to white can be attributed to the authored light setup instead of guessed.
    /// Additive and read-only: it never changes a light.</summary>
    private static JArray BuildLightStates()
    {
        var lights = new JArray();
        Light[] found = UnityEngine.Object.FindObjectsOfType<Light>();
        for (int i = 0; i < found.Length; i++)
        {
            Light light = found[i];
            if (light == null || !light.enabled || !light.gameObject.activeInHierarchy) continue;

            lights.Add(new JObject
            {
                ["name"] = light.name,
                ["type"] = light.type.ToString(),
                ["color"] = ColorArray(light.color),
                ["intensity"] = Math.Round(light.intensity, 3),
                ["range"] = Math.Round(light.range, 3),
                ["spot_angle"] = Math.Round(light.spotAngle, 2),
                ["culling_mask"] = light.cullingMask
            });
        }

        return lights;
    }

    /// <summary>Per character slot, the authored recolor the BgColor1 path wrote into the renderer
    /// property blocks (`_CharaColor`, the toon pair and `_VertexColorToonPower`) plus the shader
    /// that consumes it. Additive and read-only; it is what proves which recolor reached a
    /// character on a frame whose surface clips instead of shading.</summary>
    private static JArray BuildCharacterTintStates(Director director)
    {
        var states = new JArray();
        LiveTimelineControl control = director != null ? director._liveTimelineControl : null;
        if (control == null || control.liveCharactorLocators == null) return states;

        var block = new MaterialPropertyBlock();
        ILiveTimelineCharactorLocator[] locators = control.liveCharactorLocators;
        for (int i = 0; i < locators.Length; i++)
        {
            if (!(locators[i] is LiveTimelineCharaLocator locator)) continue;
            UmaContainerCharacter container = locator.UmaContainer;
            if (container == null) continue;

            var entry = new JObject
            {
                ["slot"] = i,
                ["name"] = container.name,
                ["renderers"] = container.Renderers.Count
            };

            var renderer = container.Renderers.Find(r => r != null && r.sharedMaterial != null &&
                r.sharedMaterial.HasProperty("_CharaColor"));
            if (renderer != null)
            {
                renderer.GetPropertyBlock(block);
                entry["shader"] = renderer.sharedMaterial.shader != null
                    ? renderer.sharedMaterial.shader.name
                    : "";
                entry["tinted"] = block.HasProperty("_CharaColor");
                entry["chara_color"] = ColorArray(block.HasProperty("_CharaColor")
                    ? block.GetColor("_CharaColor")
                    : Color.white);
                entry["toon_bright"] = ColorArray(block.HasProperty("_ToonBrightColor")
                    ? block.GetColor("_ToonBrightColor")
                    : Color.white);
                entry["toon_dark"] = ColorArray(block.HasProperty("_ToonDarkColor")
                    ? block.GetColor("_ToonDarkColor")
                    : Color.white);
                entry["toon_power"] = Math.Round(block.HasProperty("_VertexColorToonPower")
                    ? block.GetFloat("_VertexColorToonPower")
                    : 1f, 3);
                entry["saturation"] = Math.Round(block.HasProperty("_Saturation")
                    ? block.GetFloat("_Saturation")
                    : 1f, 3);
            }

            GlobalLightUpdateInfo globalLight;
            BgColor1UpdateInfo bgColor1;
            if (director.TryGetCharacterLightState(i, out globalLight, out bgColor1))
            {
                entry["rim_color"] = ColorArray(globalLight.rimColor);
                entry["rim_step"] = Math.Round(globalLight.rimStep, 3);
                entry["rim_feather"] = Math.Round(globalLight.rimFeather, 3);
                entry["rim_spec_rate"] = Math.Round(globalLight.rimSpecRate, 3);
                entry["rim_shadow_rate"] = Math.Round(globalLight.globalRimShadowRate, 3);
                entry["rim_color2"] = ColorArray(globalLight.rimColor2);
                entry["rim_spec_rate2"] = Math.Round(globalLight.rimSpecRate2, 3);
                entry["rim_shadow_rate2"] = Math.Round(globalLight.globalRimShadowRate2, 3);
                entry["light_dir"] = VectorArray(globalLight.lightRotation * Vector3.forward);
                entry["bgcolor_power"] = Math.Round(bgColor1.colorPower, 3);
                entry["bgcolor_flags"] = bgColor1.flags;
                entry["bgcolor_source"] = ColorArray(bgColor1.color);
            }

            states.Add(entry);
        }

        return states;
    }

    /// <summary>Stage objects driven by the authored `objectList` tracks, with the parent, pose,
    /// render layer and authored MultiCamera bank each resolved target currently holds. Read-only;
    /// it is what proves the 1-based `CharacterPosition` slot, the bank attachment and the bank
    /// layer isolation without reading a screenshot.</summary>
    private static JArray BuildStageObjectStates(Director director)
    {
        var states = new JArray();
        StageController controller = director != null ? director._stageController : null;
        if (controller == null) return states;

        var collected = new List<StageObjectState>();
        controller.CollectObjectStates(collected);

        for (int i = 0; i < collected.Count; i++)
        {
            StageObjectState state = collected[i];
            states.Add(new JObject
            {
                ["name"] = state.name,
                ["active"] = state.active,
                ["parent"] = state.parent,
                ["local_pos"] = VectorArray(state.localPosition),
                ["world_pos"] = VectorArray(state.worldPosition),
                ["layer"] = state.layer,
                ["multi_camera_index"] = state.multiCameraIndex,
                ["renderers"] = state.renderersEnabled.ToString(CultureInfo.InvariantCulture) + "/" +
                                state.rendererCount.ToString(CultureInfo.InvariantCulture),
                ["material"] = state.material,
                ["color"] = new JArray(
                    Math.Round(state.color.r, 4),
                    Math.Round(state.color.g, 4),
                    Math.Round(state.color.b, 4),
                    Math.Round(state.color.a, 4)),
                ["bounds_min"] = state.hasBounds ? VectorArray(state.boundsMin) : null,
                ["bounds_max"] = state.hasBounds ? VectorArray(state.boundsMax) : null
            });
        }

        return states;
    }

    /// <summary>Stage renderers that own the backdrop pixels of the current frame, ordered by the
    /// share of the viewport they cover, with the shader and the authored material values each one
    /// draws with (`dump_state.stage_backdrop`). Read-only: it is the diagnostic that attributes a
    /// brightness window to an object instead of guessing.</summary>
    private static JArray BuildBackdropStates(Director director)
    {
        var states = new JArray();
        StageController controller = director != null ? director._stageController : null;
        if (controller == null) return states;

        Camera camera = director != null && director.ActiveCamera != null
            ? director.ActiveCamera
            : Camera.main;

        var collected = new List<BackdropRendererState>();
        controller.CollectBackdropStates(collected, camera);

        for (int i = 0; i < collected.Count; i++)
        {
            BackdropRendererState state = collected[i];
            states.Add(new JObject
            {
                ["name"] = state.name,
                ["path"] = state.path,
                ["kind"] = state.kind,
                ["layer"] = state.layer,
                ["screen_share"] = Math.Round(state.screenShare, 4),
                ["camera_distance"] = Math.Round(state.cameraDistance, 3),
                ["material"] = state.material,
                ["shader"] = state.shader,
                ["render_queue"] = state.renderQueue,
                ["lightmap_index"] = state.lightmapIndex,
                ["properties"] = state.properties,
                ["property_sources"] = state.propertySources,
                ["pass"] = state.pass,
                ["shader_supported"] = state.shaderSupported
            });
        }

        return states;
    }

    /// <summary>Applied URP volume block of the live post-processing controller: tonemap mode,
    /// post-exposure, colour grading, white balance and the bloom parameters actually in force
    /// (`dump_state.volume`). Additive and read-only; `lights` keeps its array shape so existing
    /// clients are unaffected.</summary>
    private static JObject BuildVolumeState()
    {
        var result = new JObject { ["available"] = false };
        Gallop.GallopImageEffect controller =
            UnityEngine.Object.FindObjectOfType<Gallop.GallopImageEffect>();
        if (controller == null)
            return result;

        Gallop.GallopImageEffect.AppliedVolumeState state = controller.DescribeAppliedVolume();
        result["available"] = true;
        result["filter"] = state.filter;
        result["tonemap_mode"] = state.tonemap_mode;
        result["post_exposure"] = Math.Round(state.post_exposure, 4);
        result["contrast"] = Math.Round(state.contrast, 3);
        result["saturation"] = Math.Round(state.saturation, 3);
        result["color_filter"] = ColorArray(state.color_filter);
        result["white_balance_temperature"] = Math.Round(state.white_balance_temperature, 3);
        result["white_balance_tint"] = Math.Round(state.white_balance_tint, 3);
        result["bloom_active"] = state.bloom_active;
        result["bloom_intensity"] = Math.Round(state.bloom_intensity, 4);
        result["bloom_threshold"] = Math.Round(state.bloom_threshold, 4);
        result["bloom_scatter"] = Math.Round(state.bloom_scatter, 4);
        result["bloom_iterations"] = state.bloom_iterations;
        result["user_brightness_ev"] = Math.Round(state.user_brightness_ev, 3);
        result["user_saturation"] = Math.Round(state.user_saturation, 3);
        result["user_color_depth"] = Math.Round(state.user_color_depth, 3);
        result["user_bloom_rate"] = Math.Round(state.user_bloom_rate, 3);
        result["volume_weight"] = Math.Round(state.volume_weight, 3);
        return result;
    }

    /// <summary>Global toon/lightmap colours the `Gallop/3D/Chara/Toon/TSER` family samples at the
    /// instant of the dump (`dump_state.global_shader`). Read-only and additive: it reports the
    /// shader globals after every track has written them, so a highlight investigation can tell an
    /// authored per-key tint from a constant global one.</summary>
    private static JObject BuildGlobalShaderState()
    {
        var result = new JObject { ["available"] = false };
        UmaViewerGlobalShader globals =
            UnityEngine.Object.FindObjectOfType<UmaViewerGlobalShader>();
        if (globals == null)
            return result;

        result["available"] = true;
        result["toon_color"] = ColorArray(Shader.GetGlobalColor("_GlobalToonColor"));
        result["rim_color"] = ColorArray(Shader.GetGlobalColor("_GlobalRimColor"));
        result["rim_color2"] = ColorArray(Shader.GetGlobalColor("_RimColor2"));
        result["ambient_color"] = ColorArray(Shader.GetGlobalColor("_AmbientColor"));
        result["dirt_toon_color"] = ColorArray(Shader.GetGlobalColor("_GlobalDirtToonColor"));
        result["lightmap_color"] = ColorArray(Shader.GetGlobalColor("_Global_LightmapColor"));
        result["lightmap_density_add"] =
            ColorArray(Shader.GetGlobalColor("_Global_LightmapDensityAddColor"));
        result["lightmap_modulate"] =
            ColorArray(Shader.GetGlobalColor("_Global_LightmapModulateColor"));
        result["transmitted_light"] = BuildTransmittedLightGlobals();
        return result;
    }

    /// <summary>Transmitted-light shader globals at the instant of the dump. The audited stage
    /// shaders declare `_TransmittedLightMaskScale` in `$Globals`, so the scale and every candidate
    /// mask texture are reported even when nothing binds them (a null texture proves the sampler is
    /// unbound). Read-only: it only reads global state.</summary>
    private static JObject BuildTransmittedLightGlobals()
    {
        var result = new JObject
        {
            ["mask_scale"] = Math.Round(Shader.GetGlobalFloat(TransmittedLightMaskScaleGlobal), 4),
            ["mask_scale_nonzero"] =
                Mathf.Abs(Shader.GetGlobalFloat(TransmittedLightMaskScaleGlobal)) > 0.0001f,
            ["uv_scroll_globals"] = new JObject
            {
                [UvScrollXGlobal] = Math.Round(Shader.GetGlobalFloat(UvScrollXGlobal), 4),
                [UvScrollYGlobal] = Math.Round(Shader.GetGlobalFloat(UvScrollYGlobal), 4),
                [UvScrollOffsetXGlobal] = Math.Round(Shader.GetGlobalFloat(UvScrollOffsetXGlobal), 4),
                [UvScrollOffsetYGlobal] = Math.Round(Shader.GetGlobalFloat(UvScrollOffsetYGlobal), 4),
                [AppTimeGlobal] = Math.Round(Shader.GetGlobalFloat(AppTimeGlobal), 4)
            },
            ["mask_textures"] = new JObject()
        };
        var textures = (JObject)result["mask_textures"];
        for (int i = 0; i < TransmittedLightMaskTextureCandidates.Length; i++)
        {
            Texture texture = Shader.GetGlobalTexture(TransmittedLightMaskTextureCandidates[i]);
            textures[TransmittedLightMaskTextureCandidates[i]] = texture != null
                ? texture.name + ":" + texture.width + "x" + texture.height
                : null;
        }

        return result;
    }

    /// <summary>Stage renderers the `StageUVScrollLightDriver` matched against its timeline
    /// material names (`dump_state.uv_scroll_bindings`). Additive and read-only.</summary>
    private static JObject BuildUvScrollBindings()
    {
        StageUVScrollLightDriver driver =
            UnityEngine.Object.FindObjectOfType<StageUVScrollLightDriver>();
        if (driver == null)
            return new JObject { ["available"] = false };

        StageUVScrollLightDriver.BindingSummary summary = driver.DescribeBindings();
        return new JObject
        {
            ["available"] = true,
            ["controllers"] = summary.controllers,
            ["materials"] = summary.materials,
            ["matched_renderers"] = summary.matchedRenderers,
            ["unmatched_uvscroll_renderers"] = summary.unmatchedRenderers,
            ["scroll_offset_property"] = summary.scrollOffsetProperty,
            ["elapsed_time_property"] = summary.elapsedTimeProperty,
            ["delivered_uniforms"] = summary.deliveredUniforms ?? string.Empty
        };
    }

    /// <summary>State of every loaded authored `effectList` track: the authored track and prefab,
    /// the anchor rule the key resolved (stage / character socket / camera / named stage object),
    /// the authored owner and occurrence spot, the applied world position and the material modes
    /// the URP conversion produced. Additive and read-only: it never evaluates the timeline.</summary>
    private static JArray BuildEffectStates(Director director)
    {
        var effects = new JArray();
        if (director == null) return effects;

        LiveEffectController controller = director.LiveEffects;
        if (controller == null) return effects;

        var collected = new List<LiveEffectController.EffectState>();
        controller.CollectStates(collected);

        for (int i = 0; i < collected.Count; i++)
        {
            LiveEffectController.EffectState state = collected[i];
            effects.Add(new JObject
            {
                ["track"] = state.track,
                ["instance"] = state.instance,
                ["active"] = state.active,
                ["owner"] = state.owner,
                ["spot"] = state.occurrenceSpot,
                ["anchor"] = state.anchor,
                ["pos"] = VectorArray(state.position),
                ["particles"] = state.particles,
                ["renderers"] = state.renderers,
                ["materials"] = state.materials
            });
        }

        return effects;
    }

    /// <summary>Attached character props with their live visibility and attachment point.</summary>
    private static JArray BuildPropStates(Director director)
    {
        var props = new JArray();
        if (director == null) return props;

        int count = director.LiveCharacterPropCount;
        for (int i = 0; i < count; i++)
        {
            GameObject instance;
            int charaIndex;
            int majorId;
            int minorId;
            string jointName;
            if (!director.TryGetLiveCharacterProp(i, out instance, out charaIndex, out majorId, out minorId, out jointName))
            {
                continue;
            }

            Vector3 boundsMin;
            Vector3 boundsMax;
            bool hasBounds = TryGetPropBounds(instance, out boundsMin, out boundsMax);

            props.Add(new JObject
            {
                ["name"] = string.Format(CultureInfo.InvariantCulture, "prop{0:D4}_{1:D2}", majorId, minorId),
                ["active"] = instance != null && instance.activeInHierarchy,
                ["attached_to"] = "chara" + charaIndex + "." + jointName,
                ["parent"] = instance != null && instance.transform.parent != null ? instance.transform.parent.name : null,
                ["world_pos"] = instance != null ? VectorArray(instance.transform.position) : null,
                ["bounds_min"] = hasBounds ? VectorArray(boundsMin) : null,
                ["bounds_max"] = hasBounds ? VectorArray(boundsMax) : null,
                ["renderers"] = DescribePropRenderers(instance),
                ["material"] = DescribePropMaterials(instance),
                ["clip"] = DescribePropClip(director.GetLiveCharacterPropClipName(i), instance),
                ["socket"] = DescribePropSocket(instance)
            });
        }

        return props;
    }

    /// <summary>World-space bounds of a prop instance's enabled renderers. The prop root pivot is
    /// not its geometry, so a resting prop's contact height can only be judged from these bounds:
    /// they are what settles a derived socket's rise against an authored counter surface.</summary>
    private static bool TryGetPropBounds(GameObject instance, out Vector3 boundsMin, out Vector3 boundsMax)
    {
        boundsMin = Vector3.zero;
        boundsMax = Vector3.zero;
        if (instance == null) return false;

        var renderers = instance.GetComponentsInChildren<Renderer>(true);
        bool hasBounds = false;
        Bounds worldBounds = default(Bounds);
        for (int i = 0; i < renderers.Length; i++)
        {
            Renderer renderer = renderers[i];
            if (renderer == null || !renderer.enabled) continue;

            if (!hasBounds)
            {
                worldBounds = renderer.bounds;
                hasBounds = true;
            }
            else
            {
                worldBounds.Encapsulate(renderer.bounds);
            }
        }

        if (!hasBounds) return false;

        boundsMin = worldBounds.min;
        boundsMax = worldBounds.max;
        return true;
    }

    /// <summary>Character-prop renderer state as `on/total` (enabled renderers over the renderers
    /// the prefab declares), so a prop that is active but invisible is distinguishable from a
    /// prop that is not rendered at all.</summary>
    private static string DescribePropRenderers(GameObject instance)
    {
        if (instance == null) return null;

        var renderers = instance.GetComponentsInChildren<Renderer>(true);
        int enabled = 0;
        for (int i = 0; i < renderers.Length; i++)
        {
            if (renderers[i] != null && renderers[i].enabled) enabled++;
        }
        return enabled.ToString(CultureInfo.InvariantCulture) + "/" + renderers.Length.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>Shader names of the prop's renderers as `name;name`, so a prop that draws the
    /// wrong shading (or a repaired material) is identifiable from the dump.</summary>
    private static string DescribePropMaterials(GameObject instance)
    {
        if (instance == null) return null;

        var renderers = instance.GetComponentsInChildren<Renderer>(true);
        var names = new List<string>(renderers.Length);
        for (int i = 0; i < renderers.Length; i++)
        {
            var renderer = renderers[i];
            if (renderer == null) continue;

            Material material = renderer.sharedMaterial;
            if (material == null || material.shader == null) continue;

            string shaderName = material.shader.name;
            if (!names.Contains(shaderName)) names.Add(shaderName);
        }

        return names.Count == 0 ? null : string.Join(";", names);
    }

    /// <summary>Attach socket state as `parent@local(x,y,z) anchor=name scale=y world=(x,y,z)`, so a
    /// prop whose socket was derived (rather than found on the rig) can be checked in place.</summary>
    private static string DescribePropSocket(GameObject instance)
    {
        if (instance == null || instance.transform.parent == null) return null;

        Transform socket = instance.transform.parent;
        Transform anchor = socket.parent;
        Vector3 world = socket.position;
        return string.Format(
            CultureInfo.InvariantCulture,
            "{0}@local({1:F3},{2:F3},{3:F3}) anchor={4} scale={5:F3};world=({6:F3},{7:F3},{8:F3})",
            socket.name,
            socket.localPosition.x, socket.localPosition.y, socket.localPosition.z,
            anchor != null ? anchor.name : "-",
            anchor != null ? anchor.lossyScale.y : 0f,
            world.x, world.y, world.z);
    }

    /// <summary>Character-prop animation state as `clip@time/len`, proving the authored prop clip
    /// is sampled and where its playhead sits (or that it is still on its first frame). The clip
    /// name comes from the motion sequence that applied it: the `Animation.clip` default slot stays
    /// null because props are posed by name.</summary>
    private static string DescribePropClip(string clipName, GameObject instance)
    {
        if (instance == null || string.IsNullOrEmpty(clipName)) return null;

        var animation = instance.GetComponent<Animation>();
        if (animation == null) return null;

        AnimationState state = animation[clipName];
        float time = state != null ? state.time : 0f;
        AnimationClip clip = animation.GetClip(clipName);
        return string.Format(
            CultureInfo.InvariantCulture,
            "{0}@{1:F2}/{2:F2}",
            clipName,
            time,
            clip != null ? clip.length : 0f);
    }

    /// <summary>Anti-aliasing state: the requested/effective MSAA plus the SMAA and FXAA switches and
    /// what the renderer actually ran on the last live frame (the diagnostics are written by
    /// <see cref="LiveAntiAliasingFeature"/>'s pass, so a capture can prove which kernel was applied
    /// with which weight instead of trusting the requested flags).</summary>
    private static JObject BuildAntiAliasingState()
    {
        return new JObject
        {
            ["ready"] = LiveAntiAliasingDiagnostics.Ready,
            ["msaa_requested"] = UmaYuLiveBootstrap.MsaaRequested,
            ["msaa_effective"] = UmaYuLiveBootstrap.MsaaEffective,
            ["smaa_enabled"] = UmaYuLiveBootstrap.SmaaEnabled,
            ["smaa_weight"] = Math.Round(UmaYuLiveBootstrap.SmaaWeight, 2),
            ["smaa_active"] = LiveAntiAliasingDiagnostics.SmaaActive,
            ["smaa_luts_bound"] = LiveAntiAliasingDiagnostics.LutsBound,
            ["fxaa_enabled"] = UmaYuLiveBootstrap.FxaaEnabled,
            ["fxaa_weight"] = Math.Round(UmaYuLiveBootstrap.FxaaWeight, 2),
            ["fxaa_active"] = LiveAntiAliasingDiagnostics.FxaaActive,
            ["pass_event"] = 600
        };
    }

    /// <summary>Lighting-FX state: planar reflection, SSGI and SSAO-report what the renderer
    /// features actually did on the last live frame (the diagnostics are written by the passes, so a
    /// capture can prove which chain ran with which weight instead of trusting the request).</summary>
    private static JObject BuildLightingFxState()
    {
        bool ssgiActive = LiveLightingEnhancementDiagnostics.SsgiActive;
        bool ssaoActive = LiveLightingEnhancementDiagnostics.SsaoActive;
        Vector3 lightDirection = LiveLightingEnhancementDiagnostics.LightDirection;
        return new JObject
        {
            ["planar_reflection"] = new JObject
            {
                ["ready"] = LivePlanarReflectionDiagnostics.Ready,
                ["enabled"] = UmaYuLiveBootstrap.PlanarReflectionEnabled,
                ["active"] = LivePlanarReflectionDiagnostics.Active,
                ["weight"] = Math.Round(UmaYuLiveBootstrap.PlanarReflectionWeight, 2),
                ["plane_y"] = Math.Round(LivePlanarReflectionDiagnostics.PlaneY, 3),
                ["floor_source"] = LivePlanarReflectionDiagnostics.FloorSource,
                ["rt_size"] = LivePlanarReflectionDiagnostics.RtSize,
                ["authored_mirror_active"] = LivePlanarReflectionDiagnostics.AuthoredMirrorActive,
                ["authored_mirror_rects"] = LivePlanarReflectionDiagnostics.MirrorRectCount
            },
            ["ssgi"] = new JObject
            {
                ["ready"] = LiveLightingEnhancementDiagnostics.Ready,
                ["enabled"] = UmaYuLiveBootstrap.SsgiEnabled,
                ["active"] = ssgiActive,
                ["weight"] = Math.Round(UmaYuLiveBootstrap.SsgiWeight, 2),
                ["half_res"] = LiveLightingEnhancementDiagnostics.HalfResSize != "none",
                ["half_res_size"] = LiveLightingEnhancementDiagnostics.HalfResSize,
                ["pass_event"] = 425
            },
            ["ssao"] = new JObject
            {
                ["ready"] = LiveLightingEnhancementDiagnostics.Ready,
                ["enabled"] = UmaYuLiveBootstrap.SsaoEnabled,
                ["active"] = ssaoActive,
                ["weight"] = Math.Round(UmaYuLiveBootstrap.SsaoWeight, 2),
                ["light_dir"] = new JArray(Math.Round(lightDirection.x, 3),
                    Math.Round(lightDirection.y, 3), Math.Round(lightDirection.z, 3)),
                ["pass_event"] = 425
            }
        };
    }

    /// <summary>FX layer master switches plus, per layer, whether the authored tracks hold a key
    /// governing the current frame (the layer is actually driven at this moment).</summary>
    private static JObject BuildFxState(Director director)
    {
        return new JObject
        {
            ["stage"] = director != null && director.FxStageEnabled,
            ["cyalume"] = director != null && director.FxCyalumeEnabled,
            ["monitor"] = director != null && director.FxMonitorEnabled,
            ["laser"] = director != null && director.FxLaserEnabled,
            ["track_active_per_layer"] = new JObject
            {
                ["stage"] = LayerHasAuthoredKey(director, "stage"),
                ["cyalume"] = LayerHasAuthoredKey(director, "cyalume"),
                ["monitor"] = LayerHasAuthoredKey(director, "monitor"),
                ["laser"] = LayerHasAuthoredKey(director, "laser")
            }
        };
    }

    /// <summary>True when any worksheet of the loaded cutt holds a key governing the current
    /// frame for the named FX layer. Read-only: never evaluates or changes the timeline.</summary>
    private static bool LayerHasAuthoredKey(Director director, string layer)
    {
        LiveTimelineControl control = director != null ? director._liveTimelineControl : null;
        LiveTimelineData data = control != null ? control.data : null;
        if (data == null || data.worksheetList == null) return false;

        float frame = director._liveCurrentTime * 60f;
        for (int w = 0; w < data.worksheetList.Count; w++)
        {
            LiveTimelineWorkSheet sheet = data.worksheetList[w];
            if (sheet == null) continue;

            switch (layer)
            {
                case "stage":
                    if (HasKeyedTrack(sheet.washLightList, g => g.keys, frame)
                        || HasKeyedTrack(sheet.blinkLightList, g => g.keys, frame)
                        || HasKeyedTrack(sheet.uvScrollLightList, g => g.keys, frame))
                    {
                        return true;
                    }
                    break;
                case "cyalume":
                    if (HasKeyedTrack(sheet.cyalumeControlList, g => g.keys, frame)) return true;
                    break;
                case "monitor":
                    if (HasKeyedTrack(sheet.monitorControlList, g => g.keys, frame)) return true;
                    break;
                case "laser":
                    if (HasKeyedTrack(sheet.laserList, g => g.keys, frame)) return true;
                    break;
            }
        }

        return false;
    }

    /// <summary>Counts whether one authored track group resolves a key at the frame through the
    /// timeline's own key lookup.</summary>
    private static bool HasKeyedTrack<TGroup, TKeys>(
        List<TGroup> groups,
        Func<TGroup, TKeys> keysOf,
        float frame)
        where TKeys : class, ILiveTimelineKeyDataList
    {
        if (groups == null) return false;

        for (int i = 0; i < groups.Count; i++)
        {
            TKeys keys = keysOf(groups[i]);
            if (keys == null || keys.Count <= 0) continue;

            LiveTimelineKey current;
            LiveTimelineControl.FindTimelineKey(out current, out _, keys, frame);
            if (current != null) return true;
        }

        return false;
    }

    /// <summary>Writes the report under `%APPDATA%\UmaYu\reports` and returns its absolute
    /// path; a name collision inside the same second gets a numeric suffix.</summary>
    private static string WriteReport(int musicId, JObject report)
    {
        string directory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "UmaYu",
            "reports");
        Directory.CreateDirectory(directory);

        string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
        string path = Path.Combine(directory, "report_" + musicId + "_" + stamp + ".json");
        int suffix = 1;
        while (File.Exists(path))
        {
            path = Path.Combine(directory, "report_" + musicId + "_" + stamp + "_" + suffix + ".json");
            suffix++;
        }

        File.WriteAllText(path, report.ToString(Formatting.Indented), new UTF8Encoding(false));
        return path;
    }

    /// <summary>Build identifier block: Unity application version plus the player binary path
    /// and timestamp. The executable is resolved through MainModule, falling back to the
    /// directory that contains the player `_Data` folder.</summary>
    private static JObject BuildInfo()
    {
        var info = new JObject { ["app_version"] = Application.version };

        string binary = null;
        try
        {
            binary = System.Diagnostics.Process.GetCurrentProcess().MainModule.FileName;
        }
        catch (Exception)
        {
            // IL2CPP players can hide MainModule; the data folder fallback still locates it.
        }

        if (string.IsNullOrEmpty(binary))
        {
            string dataPath = Application.dataPath;
            string dataFolder = string.IsNullOrEmpty(dataPath) ? null : Path.GetFileName(dataPath);
            string directory = string.IsNullOrEmpty(dataPath) ? null : Path.GetDirectoryName(dataPath);
            if (!string.IsNullOrEmpty(dataFolder) && !string.IsNullOrEmpty(directory))
            {
                const string suffix = "_Data";
                string playerName = dataFolder.EndsWith(suffix, StringComparison.Ordinal)
                    ? dataFolder.Substring(0, dataFolder.Length - suffix.Length)
                    : dataFolder;
                binary = Path.Combine(directory, playerName + ".exe");
            }
        }

        if (!string.IsNullOrEmpty(binary) && File.Exists(binary))
        {
            info["binary"] = binary;
            info["binary_timestamp"] = File.GetLastWriteTimeUtc(binary)
                .ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

            // The player exe is not relinked by incremental IL2CPP builds; the generated
            // GameAssembly carries the script changes, so its timestamp identifies the build.
            string playerDirectory = Path.GetDirectoryName(binary);
            string gameAssembly = string.IsNullOrEmpty(playerDirectory)
                ? null
                : Path.Combine(playerDirectory, "GameAssembly.dll");
            if (!string.IsNullOrEmpty(gameAssembly) && File.Exists(gameAssembly))
            {
                info["game_assembly_timestamp"] = File.GetLastWriteTimeUtc(gameAssembly)
                    .ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
            }
        }

        return info;
    }

    /// <summary>Lineup in golden format: the slots pushed through `set_lineup`, or the
    /// `--lineup` boot payload when the client never sent one.</summary>
    private JArray BuildLineupArray()
    {
        var slots = _requestedLineup ?? ParseBootLineup();
        var lineup = new JArray();
        if (slots == null) return lineup;

        foreach (var slot in slots)
        {
            lineup.Add(new JObject
            {
                ["slot"] = slot.Pos,
                ["chara_id"] = slot.CharaId,
                ["dress_id"] = slot.DressId
            });
        }
        return lineup;
    }

    /// <summary>Parses the `--lineup` payload ("chara:dress:head,…") into slots, skipping
    /// malformed triplets exactly like the boot load does.</summary>
    private static List<UmaYuLiveController.LineupSlot> ParseBootLineup()
    {
        string raw = UmaYuLiveBootstrap.BootLineup;
        if (string.IsNullOrEmpty(raw)) return null;

        var slots = new List<UmaYuLiveController.LineupSlot>();
        foreach (string token in raw.Split(','))
        {
            string[] parts = token.Split(':');
            if (parts.Length != 3) continue;

            int charaId, dressId, headId;
            if (!int.TryParse(parts[0], out charaId)
                || !int.TryParse(parts[1], out dressId)
                || !int.TryParse(parts[2], out headId))
            {
                continue;
            }

            slots.Add(new UmaYuLiveController.LineupSlot
            {
                Pos = slots.Count,
                CharaId = charaId,
                DressId = dressId,
                HeadId = headId
            });
        }
        return slots.Count > 0 ? slots : null;
    }

    /// <summary>Render profile, rebuilt from the effective state so a
    /// report reproduces the exact look of the captured moment.</summary>
    private static JObject BuildRenderProfile(JObject state)
    {
        int width = state.Value<int?>("window_w") ?? Screen.width;
        int height = state.Value<int?>("window_h") ?? Screen.height;

        return new JObject
        {
            ["camera"] = state.Value<string>("camera_mode"),
            ["fx"] = new JObject
            {
                ["stage"] = state.Value<bool>("stage_enabled"),
                ["cyalume"] = state.Value<bool>("cyalume_enabled"),
                ["monitor"] = state.Value<bool>("monitor_enabled"),
                ["laser"] = state.Value<bool>("laser_enabled")
            },
            ["filter"] = state.Value<string>("color_filter"),
            ["brightness"] = state.Value<double>("brightness"),
            ["saturation"] = state.Value<double>("saturation"),
            ["bloom"] = state.Value<double>("bloom_rate"),
            ["color_depth"] = state.Value<double>("color_depth"),
            ["msaa"] = state.Value<int>("msaa"),
            ["lyrics"] = state.Value<bool>("lyrics_enabled"),
            ["window"] = width + "x" + height,
            ["window_mode"] = state.Value<string>("window_mode")
        };
    }

    /// <summary>DevTools inventory snapshot, or null when the component is unavailable.</summary>
    private static JObject BuildDevObjects()
    {
        var devTools = UmaYuLiveDevTools.Instance;
        if (devTools == null) return null;

        var director = Director.instance;
        devTools.RebuildInventory();
        return devTools.BuildObjectsEvent(director != null ? director.MusicId : 0);
    }

    private bool RequireLive(int? requestId)
    {
        if (_controller.IsLiveActive) return true;

        SendError(requestId, "no_song_loaded", "no live is currently loaded");
        return false;
    }

    /// <summary>True when a live stage or a built race course is on screen to capture.</summary>
    private bool RequireRenderableScene(int? requestId)
    {
        if (_controller.IsLiveActive) return true;

        UmaYuRaceController race = UmaYuRaceController.Instance;
        if (race != null && race.HasVisibleScene) return true;

        SendError(requestId, "no_song_loaded", "no live stage or race course is loaded");
        return false;
    }

    /// <summary>Rebuilds the DevTools inventory of the loaded live and answers with the
    /// `dev_objects` event (object names, kinds, active state and authored windows).</summary>
    private void HandleDevGetObjects(int? requestId)
    {
        if (!RequireLive(requestId)) return;

        var devTools = UmaYuLiveDevTools.Instance;
        if (devTools == null)
        {
            SendError(requestId, "devtools_unavailable", "DevTools component is missing");
            return;
        }

        devTools.RebuildInventory();
        var evt = devTools.BuildObjectsEvent(Director.instance.MusicId);
        evt["session_id"] = _sessionId;
        if (requestId.HasValue) evt["id"] = requestId.Value;
        SendEvent(evt);
    }

    /// <summary>Starts the throttled offscreen thumbnail rendering for the requested objects
    /// (empty name list = every inventoried object with a renderable mesh); results stream
    /// back as `dev_thumb` events, at most two objects per frame.</summary>
    private void HandleDevGetThumbs(JObject message, int? requestId)
    {
        if (!RequireLive(requestId)) return;

        var devTools = UmaYuLiveDevTools.Instance;
        if (devTools == null)
        {
            SendError(requestId, "devtools_unavailable", "DevTools component is missing");
            return;
        }

        var names = new List<string>();
        if (message["names"] is JArray namesArray)
        {
            foreach (var token in namesArray)
            {
                string name = token.Value<string>();
                if (!string.IsNullOrEmpty(name)) names.Add(name);
            }
        }
        devTools.EnqueueThumbs(names.Count > 0 ? names : null);
    }

    /// <summary>Replaces the DevTools runtime visibility-override table with the sent song
    /// list (times in seconds, clamped and sorted Unity-side); takes effect immediately on
    /// the running live and stays until cleared or replaced.</summary>
    private void HandleDevSetObjectOverrides(JObject message, int? requestId)
    {
        if (!RequireLive(requestId)) return;

        var devTools = UmaYuLiveDevTools.Instance;
        if (devTools == null)
        {
            SendError(requestId, "devtools_unavailable", "DevTools component is missing");
            return;
        }

        var entries = new List<(string name, List<Vector2> windows, string forced)>();
        if (message["objects"] is JArray objects)
        {
            foreach (var token in objects)
            {
                if (token is not JObject obj) continue;
                string name = obj.Value<string>("name");
                if (string.IsNullOrEmpty(name)) continue;

                var windows = new List<Vector2>();
                if (obj["windows"] is JArray windowsArray)
                {
                    foreach (var w in windowsArray)
                    {
                        float start = w.Value<float?>("start") ?? -1f;
                        float end = w.Value<float?>("end") ?? -1f;
                        if (start >= 0f && end > start) windows.Add(new Vector2(start, end));
                    }
                }
                entries.Add((name, windows, obj.Value<string>("forced")));
            }
        }

        devTools.SetOverrides(entries);
        Log("dev overrides set: " + entries.Count + " object(s)");
        SendStateNow();
    }

    /// <summary>Removes DevTools visibility overrides: the named objects when `names` is a
    /// non-empty array, every override otherwise; answers with a fresh state event.</summary>
    private void HandleDevClearObjectOverrides(JObject message, int? requestId)
    {
        if (!RequireLive(requestId)) return;

        var devTools = UmaYuLiveDevTools.Instance;
        if (devTools == null)
        {
            SendError(requestId, "devtools_unavailable", "DevTools component is missing");
            return;
        }

        List<string> names = null;
        if (message["names"] is JArray namesArray && namesArray.Count > 0)
        {
            names = new List<string>();
            foreach (var token in namesArray)
            {
                string name = token.Value<string>();
                if (!string.IsNullOrEmpty(name)) names.Add(name);
            }
            if (names.Count == 0) names = null;
        }

        devTools.ClearOverrides(names);
        Log("dev overrides cleared: " + (names != null ? names.Count + " object(s)" : "all"));
        SendStateNow();
    }

    /// <summary>Toggles the DevTools Xray view (`on` bool); answers with a fresh state
    /// event so the desktop client can correct its optimistic toggle.</summary>
    private void HandleDevSetXray(JObject message, int? requestId)
    {
        if (!RequireLive(requestId)) return;

        var devTools = UmaYuLiveDevTools.Instance;
        if (devTools == null)
        {
            SendError(requestId, "devtools_unavailable", "DevTools component is missing");
            return;
        }

        bool on = message.Value<bool?>("on") ?? false;
        devTools.SetXray(on);
        Log("dev xray " + (on ? "on" : "off"));
        SendStateNow();
    }

    private void HandleDevSetSkeleton(JObject message, int? requestId)
    {
        if (!RequireLive(requestId)) return;

        var devTools = UmaYuLiveDevTools.Instance;
        if (devTools == null)
        {
            SendError(requestId, "devtools_unavailable", "DevTools component is missing");
            return;
        }

        bool on = message.Value<bool?>("on") ?? false;
        devTools.SetSkeleton(on);
        Log("dev skeleton " + (on ? "on" : "off"));
        SendStateNow();
    }

    /// <summary>Toggles the authored CUTT post-film colour/vignette layers (`on` bool). Accepted
    /// before and during a live: the switch is bootstrap state, so a DevTools toggle can never be
    /// rejected by an `evt:loaded` race. Answers with a fresh state event carrying
    /// `postfilm_color_enabled`.</summary>
    private void HandleDevSetPostFilmColor(JObject message, int? requestId)
    {
        JToken token = message["on"];
        if (token == null || token.Type != JTokenType.Boolean)
        {
            SendError(requestId, "bad_request", "on must be a boolean");
            return;
        }

        bool on = token.Value<bool>();
        UmaYuLiveBootstrap.SetPostFilmColorEnabled(on);
        Log("dev postfilm_color " + (on ? "on" : "off"));
        SendStateNow();
    }

    private void HandleQuit()
    {
        // An active recording must be closed before the process goes away, otherwise the file
        // would be truncated and FFmpeg would be orphaned. The recorded-file event is queued by
        // the finalize path and flushed with the `exited` event below.
        var recorder = UmaYuVideoRecorder.Instance;
        if (recorder != null && recorder.IsBusy) recorder.FinalizeForQuit(120000);

        if (UmaYuRaceController.Instance != null) UmaYuRaceController.Instance.CloseForQuit();
        SendEvent(new JObject { ["evt"] = "exited" });
        FlushPendingSends();
        Log("quit requested, exiting");
        Application.Quit();
    }

    private void PumpSend()
    {
        var socket = _client.Client;
        while (_sendChunk != null || _sendQueue.Count > 0)
        {
            if (_sendChunk == null)
            {
                _sendChunk = _sendQueue.Dequeue();
                _sendChunkOffset = 0;
            }

            if (!socket.Poll(0, SelectMode.SelectWrite)) return;

            int sent;
            try
            {
                sent = socket.Send(_sendChunk, _sendChunkOffset,
                    _sendChunk.Length - _sendChunkOffset, SocketFlags.None);
            }
            catch (SocketException ex)
            {
                HandleDisconnect("send failed: " + ex.SocketErrorCode);
                return;
            }

            _sendChunkOffset += sent;
            if (_sendChunkOffset >= _sendChunk.Length) _sendChunk = null;
            if (sent == 0) return;
        }
    }

    private void PumpStateEvents()
    {
        if (_client == null || _controller == null || !_controller.IsLiveActive) return;

        _stateEventTimer += Time.unscaledDeltaTime;
        if (_stateEventTimer < StateEventInterval) return;

        _stateEventTimer = 0f;
        SendEvent(BuildStateMessage());
    }

    private JObject BuildStateMessage()
    {
        var director = Director.instance;
        var message = new JObject { ["evt"] = "state", ["session_id"] = _sessionId };
        if (director != null && director._isLiveSetup)
        {
            message["playing"] = !director._isPaused;
            message["pos_secs"] = Math.Round(director._liveCurrentTime, 3);
        }
        else
        {
            message["playing"] = false;
            message["pos_secs"] = 0.0;
        }
        message["camera_mode"] = (director != null && director._isLiveSetup) ? director.CameraMode : "auto";
        message["face_enabled"] = (director != null && director._isLiveSetup) ? director.FaceEnabled : true;
        message["stage_enabled"] = (director != null && director._isLiveSetup) ? director.FxStageEnabled : true;
        message["cyalume_enabled"] = (director != null && director._isLiveSetup) ? director.FxCyalumeEnabled : true;
        message["monitor_enabled"] = (director != null && director._isLiveSetup) ? director.FxMonitorEnabled : true;
        message["laser_enabled"] = (director != null && director._isLiveSetup) ? director.FxLaserEnabled : true;
        message["fps"] = UmaYuLiveBootstrap.TargetFps;
        message["lyrics_enabled"] = UmaYuLiveBootstrap.LyricsEnabled;
        message["muted"] = (director != null && director._isLiveSetup)
            ? director.IsMuted
            : UmaYuLiveBootstrap.Muted;
        message["fov_dist"] = (director != null && director._isLiveSetup)
            ? Math.Round(director.FovDistance, 2)
            : Math.Round(UmaYuLiveBootstrap.FovDistance, 2);
        message["color_filter"] = (director != null && director._isLiveSetup)
            ? director.ColorFilter
            : UmaYuLiveBootstrap.ColorFilter;
        message["brightness"] = (director != null && director._isLiveSetup)
            ? Math.Round(director.Brightness, 2)
            : Math.Round(UmaYuLiveBootstrap.Brightness, 2);
        message["saturation"] = (director != null && director._isLiveSetup)
            ? Math.Round(director.Saturation, 1)
            : Math.Round(UmaYuLiveBootstrap.Saturation, 1);
        message["bloom_rate"] = (director != null && director._isLiveSetup)
            ? Math.Round(director.BloomRate, 2)
            : Math.Round(UmaYuLiveBootstrap.BloomRate, 2);
        message["color_depth"] = (director != null && director._isLiveSetup)
            ? Math.Round(director.ColorDepth, 1)
            : Math.Round(UmaYuLiveBootstrap.ColorDepth, 1);
        message["window_mode"] = UmaYuLiveBootstrap.WindowMode;
        UmaYuLiveBootstrap.RecordCurrentWindowSize();
        if (UmaYuLiveBootstrap.CanRecordWindowSize())
        {
            int curW = Screen.width;
            int curH = Screen.height;
            if (curW >= 320 && curH >= 180)
            {
                message["window_w"] = curW;
                message["window_h"] = curH;
            }
        }
        UmaYuLiveBootstrap.GetEffectiveRenderSize(out int renderW, out int renderH);
        if (renderW >= 320 && renderH >= 180)
        {
            message["render_w"] = renderW;
            message["render_h"] = renderH;
        }
        // DevTools protocol extensions: the Xray/Skeleton toggles and the effective MSAA
        // level echo the live state both ways.
        message["msaa"] = UmaYuLiveBootstrap.MsaaEffective;
        message["smaa_enabled"] = UmaYuLiveBootstrap.SmaaEnabled;
        message["smaa_weight"] = Math.Round(UmaYuLiveBootstrap.SmaaWeight, 2);
        message["fxaa_enabled"] = UmaYuLiveBootstrap.FxaaEnabled;
        message["fxaa_weight"] = Math.Round(UmaYuLiveBootstrap.FxaaWeight, 2);
        message["planar_reflection_enabled"] = UmaYuLiveBootstrap.PlanarReflectionEnabled;
        message["planar_reflection_weight"] = Math.Round(UmaYuLiveBootstrap.PlanarReflectionWeight, 2);
        message["ssgi_enabled"] = UmaYuLiveBootstrap.SsgiEnabled;
        message["ssgi_weight"] = Math.Round(UmaYuLiveBootstrap.SsgiWeight, 2);
        message["ssao_enabled"] = UmaYuLiveBootstrap.SsaoEnabled;
        message["ssao_weight"] = Math.Round(UmaYuLiveBootstrap.SsaoWeight, 2);
        message["xray_enabled"] = UmaYuLiveDevTools.Instance != null
            && UmaYuLiveDevTools.Instance.XrayEnabled;
        message["skeleton_enabled"] = UmaYuLiveDevTools.Instance != null
            && UmaYuLiveDevTools.Instance.SkeletonEnabled;
        // Post-film colour/vignette layers: bootstrap state, echoed so the desktop DevTools toggle
        // can correct its optimistic value.
        message["postfilm_color_enabled"] = UmaYuLiveBootstrap.PostFilmColorEnabled;
        // Video-recording echo. Every field stays at its idle value while no session owns the
        // capture engine, so the desktop UI can read the contract without special-casing.
        var recorder = UmaYuVideoRecorder.Instance;
        if (recorder != null && recorder.IsBusy)
        {
            message["recording"] = recorder.IsRecording;
            message["recording_finalizing"] = recorder.IsFinalizing;
            message["recording_secs"] = Math.Round(recorder.ElapsedSeconds, 3);
            message["recording_frames"] = recorder.WrittenFrames;
            message["recording_dropped"] = recorder.DroppedFrames;
        }
        else
        {
            message["recording"] = false;
            message["recording_finalizing"] = false;
            message["recording_secs"] = 0.0;
            message["recording_frames"] = 0;
            message["recording_dropped"] = 0;
        }
        // Subtitle echo: what the stage is actually rendering (game lyrics or a custom track) and
        // the custom font style in effect. Idle values describe the default game subtitle.
        var subtitle = UmaYuSubtitleController.Instance;
        message["subtitle_source"] = subtitle != null ? subtitle.Source : "game";
        message["subtitle_track"] = subtitle != null ? subtitle.TrackLabel : "";
        message["subtitle_font"] = subtitle != null
            ? subtitle.FontFamily
            : UmaYuSubtitleController.DefaultFontFamily;
        message["subtitle_font_size"] = subtitle != null
            ? subtitle.FontSize
            : UmaYuSubtitleController.DefaultFontSize;
        message["subtitle_bold"] = subtitle != null ? subtitle.Bold : true;
        message["subtitle_italic"] = subtitle != null && subtitle.Italic;
        message["subtitle_color"] = subtitle != null
            ? subtitle.ColorHex
            : UmaYuSubtitleController.DefaultColorHex;
        return message;
    }

    private void SendStateNow()
    {
        SendEvent(BuildStateMessage());
    }

    /// <summary>Announces that a live finished loading and started playing.</summary>
    public void ReportLoaded(int musicId, float durationSeconds, int memberCount)
    {
        var message = new JObject
        {
            ["evt"] = "loaded",
            ["session_id"] = _sessionId,
            ["music_id"] = musicId,
            ["duration_secs"] = Math.Round(durationSeconds, 3),
            ["member_count"] = memberCount
        };
        _lastLoadedMessage = message;
        // A re-reported load (same song and lineup) keeps the cached manifest aligned with the
        // session, so replayed events on reconnect all carry one id.
        if (_lastManifestMessage != null) _lastManifestMessage["session_id"] = _sessionId;
        SendEvent(message);
    }

    /// <summary>Announces the manifest of the loaded song so the desktop client can preflight
    /// its assets. The payload is replayed to clients that connect later.</summary>
    public void ReportManifest(JObject manifest)
    {
        if (manifest == null) return;

        // The manifest builder emits its own session id; the server owns the authoritative one
        // for this load, so every event of the load shares the same id.
        manifest["session_id"] = _sessionId;
        _lastManifestMessage = manifest;
        SendEvent(manifest);
    }

    /// <summary>Reports an asynchronous failure of an earlier request.</summary>
    public void ReportError(int? requestId, string code, string details)
    {
        var message = new JObject { ["evt"] = "error", ["code"] = code, ["msg"] = details };
        if (requestId.HasValue) message["id"] = requestId.Value;
        SendEvent(message);
    }

    /// <summary>Reports a race-protocol error through the command error path, so the universal
    /// `evt:ack` for the current `cmd_id` carries `ok: false`.</summary>
    public void ReportRaceError(int? requestId, string code, string details)
    {
        SendError(requestId, code, details);
    }

    /// <summary>Reports that the live ended (user exit or song finished).</summary>
    public void ReportLiveEnded()
    {
        SendEvent(new JObject
        {
            ["evt"] = "state",
            ["session_id"] = _sessionId,
            ["playing"] = false,
            ["pos_secs"] = 0.0
        });
    }

    private void SendEvent(JObject message)
    {
        if (_client == null) return;

        string line = message.ToString(Formatting.None) + "\n";
        _sendQueue.Enqueue(Encoding.UTF8.GetBytes(line));
        Log("send " + line.TrimEnd('\n'));
    }

    /// <summary>Queues one event for the connected client (used by the DevTools plug-in for
    /// `dev_thumb` results); silently dropped when no client is connected.</summary>
    public void SendEventToClient(JObject message)
    {
        SendEvent(message);
    }

    private void SendError(int? requestId, string code, string details)
    {
        if (_activeCmdId.HasValue && _activeCmdError == null) _activeCmdError = details;
        var message = new JObject { ["evt"] = "error", ["code"] = code, ["msg"] = details };
        if (requestId.HasValue) message["id"] = requestId.Value;
        if (_activeCmdId.HasValue) message["cmd_id"] = _activeCmdId.Value;
        SendEvent(message);
    }

    /// <summary>Answers the `cmd_id` of a dispatched command so the client can correlate it.</summary>
    private void SendAck(int cmdId, bool ok, string error)
    {
        var message = new JObject
        {
            ["evt"] = "ack",
            ["session_id"] = _sessionId,
            ["cmd_id"] = cmdId,
            ["ok"] = ok
        };
        if (!string.IsNullOrEmpty(error)) message["error"] = error;
        SendEvent(message);
    }

    /// <summary>Builds a sortable load-session id; the counter disambiguates same-second loads.</summary>
    private string NewSessionId()
    {
        _sessionCounter = (_sessionCounter + 1) % 100;
        return DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)
            + "-" + _sessionCounter.ToString("00", CultureInfo.InvariantCulture);
    }

    private void FlushPendingSends()
    {
        if (_client == null) return;

        try
        {
            var socket = _client.Client;
            while (_sendChunk != null || _sendQueue.Count > 0)
            {
                if (_sendChunk == null)
                {
                    _sendChunk = _sendQueue.Dequeue();
                    _sendChunkOffset = 0;
                }

                int sent = socket.Send(_sendChunk, _sendChunkOffset,
                    _sendChunk.Length - _sendChunkOffset, SocketFlags.None);
                _sendChunkOffset += sent;
                if (_sendChunkOffset >= _sendChunk.Length) _sendChunk = null;
                if (sent == 0) break;
            }
        }
        catch (Exception ex)
        {
            Log("flush failed: " + ex.Message);
        }
    }

    private void HandleDisconnect(string reason)
    {
        Log("client disconnected: " + reason);
        try
        {
            _client?.Close();
        }
        catch (Exception) { }
        _client = null;
        _lineBuffer.Length = 0;
        _sendQueue.Clear();
        _sendChunk = null;
    }

    private void OpenLog()
    {
        try
        {
            string path = Application.dataPath + "/../UmaYuLive.log";
            _log = new StreamWriter(path, true);
            Log("=== UmaYuLive IPC server starting (pid "
                + System.Diagnostics.Process.GetCurrentProcess().Id + ") ===");
        }
        catch (Exception ex)
        {
            Debug.LogWarning("[UmaYuIpc] could not open UmaYuLive.log: " + ex.Message);
        }
    }

    /// <summary>Keeps a `race_trace` line out of the bridge log while still showing its size and
    /// head.</summary>
    private static string SummarizeRaceTraceForLog(string line)
    {
        const int head = 200;
        if (line.Length <= head) return "recv " + line;
        return "recv race_trace " + line.Length + " bytes: "
            + line.Substring(0, head) + "...";
    }

    /// <summary>Appends one line to the UmaYuLive.log bridge log.</summary>
    internal void Log(string message)
    {
        Debug.Log("[UmaYuIpc] " + message);
        try
        {
            if (_log != null)
            {
                _log.WriteLine(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + " " + message);
                _log.Flush();
            }
        }
        catch (Exception) { }
    }

    private void OnDestroy()
    {
        if (UmaYuRaceController.Instance != null) UmaYuRaceController.Instance.CloseForQuit();
        if (Instance == this) Instance = null;
        try { _client?.Close(); } catch (Exception) { }
        try { _listener?.Stop(); } catch (Exception) { }
        try
        {
            _log?.Flush();
            _log?.Dispose();
        }
        catch (Exception) { }
        _log = null;
    }
}
