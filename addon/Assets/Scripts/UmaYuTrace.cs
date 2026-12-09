using System;
using System.Globalization;
using System.IO;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;

/// <summary>
/// Structured, machine-readable decision log for the Winning Live renderer. Every important
/// decision (prop attachment, clip resolution, camera branch, FX layer) writes one JSON line
/// together with the reason it happened, so a bug report carries the full context without a
/// human reading Player.log.
/// </summary>
public static class UmaYuTrace
{
    /// <summary>Category for prop attach and clip resolution decisions.</summary>
    public const string CategoryProp = "PROP";

    /// <summary>Category for camera branch and key-frame decisions.</summary>
    public const string CategoryCamera = "CAMERA";

    /// <summary>Category for FX layer and track decisions.</summary>
    public const string CategoryFx = "FX";

    /// <summary>Category for asset lookup failures.</summary>
    public const string CategoryAsset = "ASSET";

    /// <summary>Category for song and session lifecycle.</summary>
    public const string CategoryLoad = "LOAD";

    /// <summary>Category for IPC command and event handling.</summary>
    public const string CategoryIpc = "IPC";

    /// <summary>Category for gated hair simulation diagnostics (`UMAYU_HAIR_DIAG=1`).</summary>
    public const string CategoryHair = "HAIR";

    private const string FileName = "umayulive_trace.log";
    private const string RotatedFileName = "umayulive_trace.log.1";
    private const long MaxBytes = 5L * 1024 * 1024;
    private static readonly object Sync = new object();
    private static string _fallbackSessionId;

    /// <summary>Absolute path of the trace log (`%APPDATA%\UmaYu\logs\umayulive_trace.log`).</summary>
    public static string LogPath => Path.Combine(LogDirectory(), FileName);

    /// <summary>
    /// Reads the last <paramref name="maxLines"/> trace lines, oldest first, as parsed JSON
    /// objects. Malformed or truncated lines are skipped so one interrupted write cannot
    /// invalidate a bug report; a missing log yields an empty array.
    /// </summary>
    public static JArray ReadTail(int maxLines)
    {
        var result = new JArray();
        if (maxLines <= 0) return result;

        try
        {
            string path = LogPath;
            if (!File.Exists(path)) return result;

            string[] lines;
            lock (Sync)
            {
                lines = File.ReadAllLines(path);
            }

            int start = Math.Max(0, lines.Length - maxLines);
            for (int i = start; i < lines.Length; i++)
            {
                string line = lines[i];
                if (string.IsNullOrWhiteSpace(line)) continue;

                try
                {
                    result.Add(JObject.Parse(line));
                }
                catch (Exception)
                {
                    // Keep the remaining tail when a single line is incomplete.
                }
            }
        }
        catch (Exception)
        {
            // A report without trace evidence is still useful; never fail the command.
        }

        return result;
    }

    private static string LogDirectory()
    {
        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "UmaYu",
            "logs");
    }

    /// <summary>
    /// Writes one trace line. Empty optional fields are omitted instead of being written as
    /// null, so consumers can test for presence. Failures only lose the line; they never
    /// interrupt playback.
    /// </summary>
    /// <param name="category">One of the <c>Category*</c> constants.</param>
    /// <param name="musicId">Song id of the running live, 0 when unknown.</param>
    /// <param name="time">Playback time in seconds when the decision was made.</param>
    /// <param name="target">Object the decision applies to (prop name, FX layer, camera mode).</param>
    /// <param name="message">Short description of what happened.</param>
    /// <param name="reason">Why it happened; the key diagnostic field.</param>
    public static void Trace(
        string category,
        int musicId,
        double time,
        string target,
        string message,
        string reason = null)
    {
        if (string.IsNullOrEmpty(category) || string.IsNullOrEmpty(message)) return;

        try
        {
            var line = new JObject
            {
                ["ts"] = DateTime.Now.ToString("yyyy-MM-dd'T'HH:mm:ss.fffzzz", CultureInfo.InvariantCulture),
                ["cat"] = category,
                ["sid"] = CurrentSessionId(),
                ["music_id"] = musicId,
                ["time"] = Math.Round(time, 3)
            };

            if (!string.IsNullOrEmpty(target)) line["object"] = target;
            line["msg"] = message;
            if (!string.IsNullOrEmpty(reason)) line["reason"] = reason;

            Append(line.ToString(Formatting.None));
        }
        catch (Exception)
        {
            // A lost trace line is preferable to an exception escaping into the render loop.
        }
    }

    /// <summary>Load session id assigned by the IPC server, or a process-local fallback while
    /// the server has not started yet.</summary>
    private static string CurrentSessionId()
    {
        var server = UmaYuIpcServer.Instance;
        if (server != null && !string.IsNullOrEmpty(server.SessionId))
        {
            return server.SessionId;
        }

        if (_fallbackSessionId == null)
        {
            _fallbackSessionId = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-00";
        }

        return _fallbackSessionId;
    }

    /// <summary>Appends one JSON line, creating the log directory on first use.</summary>
    private static void Append(string line)
    {
        lock (Sync)
        {
            string path = LogPath;
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            RotateIfNeeded(path);

            using (var writer = new StreamWriter(path, true))
            {
                writer.WriteLine(line);
            }
        }
    }

    /// <summary>Moves the log aside once it reaches the 5 MB cap; a failed rotation only means
    /// the current file keeps growing.</summary>
    private static void RotateIfNeeded(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists || info.Length < MaxBytes) return;

        string rotated = Path.Combine(Path.GetDirectoryName(path), RotatedFileName);
        try
        {
            if (File.Exists(rotated)) File.Delete(rotated);
            File.Move(path, rotated);
        }
        catch (Exception)
        {
            // Keep appending to the existing file when it is locked by another reader.
        }
    }

    /// <summary>Writes the opening line of each run so an otherwise silent session still
    /// leaves evidence that tracing is active.</summary>
    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    private static void LogSessionStart()
    {
        Trace(CategoryLoad, 0, 0.0, null, "trace started", "application_start");
    }
}
