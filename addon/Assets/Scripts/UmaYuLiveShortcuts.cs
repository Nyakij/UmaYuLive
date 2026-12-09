using Gallop.Live;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

/// <summary>
/// Live 3D playback shortcuts, handled by the UmaYu Live window whenever it has keyboard
/// focus: Space play/pause, 0-9 minute jumps, Home/arrows seeking, M mute, L lyrics, C camera
/// cycle, F9 record toggle, F11 / Alt+Enter borderless-windowed and F12 screenshot. Every
/// action is echoed to the desktop app through the IPC state stream so both surfaces stay in
/// sync. Free-camera mode keeps Space and the arrow keys (the camera flies with them), and
/// Ctrl/Alt combinations are left to the app and the camera. The component lives on the
/// persistent boot object and is inert while no live is set up.
/// </summary>
public class UmaYuLiveShortcuts : MonoBehaviour
{
    /// <summary>Camera order of the C shortcut; every value is a Director.SetCameraMode wire value.</summary>
    private static readonly string[] CameraCycle = { "auto", "stage", "face", "fov", "live" };

    /// <summary>Seconds per arrow-key seek, and the Shift fine step.</summary>
    private const float SeekStepSeconds = 5f;
    private const float SeekStepFineSeconds = 1f;

    /// <summary>Reads this frame's shortcut and carries it out; at most one action per frame,
    /// so a held key cannot race two systems.</summary>
    private void Update()
    {
        var director = Director.instance;
        if (director == null || !director._isLiveSetup) return;
        if (IsEditingText()) return;

        bool alt = Input.GetKey(KeyCode.LeftAlt) || Input.GetKey(KeyCode.RightAlt);
        bool ctrl = Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl);
        bool shift = Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift);

        // F11 / Alt+Enter: borderless fullscreen <-> windowed. F11 avoids FreeCam's F key.
        if (Input.GetKeyDown(KeyCode.F11)
            || (alt && (Input.GetKeyDown(KeyCode.Return) || Input.GetKeyDown(KeyCode.KeypadEnter))))
        {
            ToggleWindowMode();
            return;
        }

        // Ctrl+… belongs to the desktop app and the editor; Alt+… belongs to the camera.
        if (ctrl || alt) return;

        if (Input.GetKeyDown(KeyCode.F12))
        {
            CaptureScreenshot();
            return;
        }

        // F9: report the record toggle; the desktop app owns start-vs-stop and record settings.
        if (Input.GetKeyDown(KeyCode.F9))
        {
            UmaYuIpcServer.RequestRecordToggle();
            return;
        }

        // In free-camera mode Space (rise) and the arrows (fly) are camera controls.
        bool freeCamera = director.CameraMode == "free";

        if (!freeCamera && Input.GetKeyDown(KeyCode.Space))
        {
            TogglePlayPause(director);
            return;
        }

        if (!freeCamera)
        {
            bool left = Input.GetKeyDown(KeyCode.LeftArrow);
            bool right = Input.GetKeyDown(KeyCode.RightArrow);
            if (left || right)
            {
                float step = shift ? SeekStepFineSeconds : SeekStepSeconds;
                director.SeekLive(director._liveCurrentTime + (left ? -step : step));
                UmaYuIpcServer.NotifyStateChanged();
                return;
            }
        }

        if (Input.GetKeyDown(KeyCode.Home))
        {
            director.SeekLive(0f);
            UmaYuIpcServer.NotifyStateChanged();
            return;
        }

        int minute = PressedMinuteDigit();
        if (minute >= 0)
        {
            // SeekLive clamps to the song's own length, so a minute past the end lands at the end.
            director.SeekLive(minute * 60f);
            UmaYuIpcServer.NotifyStateChanged();
            return;
        }

        if (Input.GetKeyDown(KeyCode.M))
        {
            UmaYuLiveBootstrap.SetMuted(!UmaYuLiveBootstrap.Muted);
            UmaYuIpcServer.NotifyStateChanged();
            return;
        }

        if (Input.GetKeyDown(KeyCode.L))
        {
            UmaYuLiveBootstrap.SetLyricsEnabled(!UmaYuLiveBootstrap.LyricsEnabled);
            UmaYuIpcServer.NotifyStateChanged();
            return;
        }

        if (Input.GetKeyDown(KeyCode.C))
        {
            CycleCamera(director);
        }
    }

    /// <summary>Swaps play and pause, restarting from the top when the song already ended.</summary>
    private static void TogglePlayPause(Director director)
    {
        if (!director._isPaused && director._liveCurrentTime >= director.totalTime - 0.05f)
        {
            director.SeekLive(0f);
            director.ResumeLive();
        }
        else if (director._isPaused)
        {
            director.ResumeLive();
        }
        else
        {
            director.PauseLive();
        }
        UmaYuIpcServer.NotifyStateChanged();
    }

    /// <summary>Steps to the next preset camera; free camera hands control back to auto.</summary>
    private static void CycleCamera(Director director)
    {
        string current = director.CameraMode;
        int index = System.Array.IndexOf(CameraCycle, current);
        string next = index < 0 ? CameraCycle[0] : CameraCycle[(index + 1) % CameraCycle.Length];
        if (director.SetCameraMode(next))
        {
            UmaYuIpcServer.NotifyStateChanged();
        }
    }

    /// <summary>Toggles between borderless fullscreen and the saved windowed mode.</summary>
    private static void ToggleWindowMode()
    {
        string next = UmaYuLiveBootstrap.WindowMode == "borderless" ? "windowed" : "borderless";
        UmaYuLiveBootstrap.ApplyWindowMode(next);
        UmaYuIpcServer.NotifyStateChanged();
    }

    /// <summary>Captures a PNG into the configured screenshot folder and reports it like a
    /// client-requested capture, so the desktop app can show its usual confirmation.</summary>
    private void CaptureScreenshot()
    {
        string path = UmaYuSharedConfig.GenerateScreenshotPath();
        int scale = UmaYuSharedConfig.ScreenshotScale;
        StartCoroutine(UmaYuSharedConfig.CaptureScreenshotCoroutine(path, scale, (success, result) =>
        {
            if (success)
            {
                UmaYuIpcServer.ReportScreenshotSaved(path);
            }
            else
            {
                Debug.LogWarning("[UmaYuLive] shortcut screenshot failed: " + result);
            }
        }));
    }

    /// <summary>The minute a top-row or keypad digit asks for, or -1 when none was pressed.</summary>
    private static int PressedMinuteDigit()
    {
        for (int i = 0; i <= 9; i++)
        {
            if (Input.GetKeyDown(KeyCode.Alpha0 + i) || Input.GetKeyDown(KeyCode.Keypad0 + i))
            {
                return i;
            }
        }
        return -1;
    }

    /// <summary>True while a text field owns the keyboard, so digits and letters type into it
    /// instead of triggering playback shortcuts.</summary>
    private static bool IsEditingText()
    {
        var eventSystem = EventSystem.current;
        var selected = eventSystem != null ? eventSystem.currentSelectedGameObject : null;
        if (selected == null) return false;

        foreach (var component in selected.GetComponents<Component>())
        {
            if (component == null) continue;
            var type = component.GetType();
            if (type == typeof(InputField) || type.FullName == "TMPro.TMP_InputField") return true;
        }
        return false;
    }
}
