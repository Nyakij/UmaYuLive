using UnityEngine;

/// <summary>
/// UmaYu Live skin interface wrapper.
/// Delegates all theming and 4-column layout construction to UmaYuLiveUi.
/// </summary>
public static class UmaYuLiveSkin
{
    public static readonly Color Accent = UmaYuLiveUi.Accent;
    public static readonly Color TextMain = UmaYuLiveUi.TextPrimary;
    public static readonly Color TextMuted = UmaYuLiveUi.TextMuted;

    /// <summary>
    /// Applies the 4-column UmaYu Live modern interface to LiveViewerUI.
    /// Safe to call multiple times (idempotent).
    /// </summary>
    public static void Apply(LiveViewerUI ui)
    {
        if (ui == null || UmaYuLiveBootstrap.IpcEnabled) return;
        UmaYuLiveUi.ApplyLiveUI(ui);
    }
}
