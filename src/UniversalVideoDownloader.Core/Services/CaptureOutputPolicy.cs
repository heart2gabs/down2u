using UniversalVideoDownloader.Core.Enums;
using UniversalVideoDownloader.Core.Models;

namespace UniversalVideoDownloader.Core.Services;

public enum CaptureActionIntent
{
    Copy,
    SaveAs,
    AutoPostAction,
    Pin,
    SendToConverter,
    OpenExternal
}

public enum CaptureSaveTarget
{
    None,
    DefaultDirectory,
    CustomFilePath
}

public readonly record struct CaptureOutputPlan(
    bool ShouldCopyToClipboard,
    CaptureSaveTarget SaveTarget)
{
    public bool ShouldSave => SaveTarget != CaptureSaveTarget.None;
}

/// <summary>
/// Centralized screenshot output rules:
/// - Explicit Copy always copies to clipboard AND saves automatically to the configured captures folder.
/// - Explicit Save always saves to a user-selected file path (Save As), never silently to the default folder.
/// - Fast-path post-actions honor <see cref="CaptureSettings.CapturePostAction"/> and <see cref="CaptureSettings.AutoSaveCapture"/>.
/// </summary>
public static class CaptureOutputPolicy
{
    public static CaptureOutputPlan ResolvePlan(CaptureActionIntent intent, CaptureSettings? settings)
    {
        var cap = settings ?? CaptureSettings.CreateDefault();

        return intent switch
        {
            CaptureActionIntent.Copy => new CaptureOutputPlan(
                ShouldCopyToClipboard: true,
                SaveTarget: CaptureSaveTarget.DefaultDirectory),

            CaptureActionIntent.SaveAs => new CaptureOutputPlan(
                ShouldCopyToClipboard: cap.AutoCopyCaptureToClipboard,
                SaveTarget: CaptureSaveTarget.CustomFilePath),

            CaptureActionIntent.SendToConverter or CaptureActionIntent.OpenExternal => new CaptureOutputPlan(
                ShouldCopyToClipboard: cap.AutoCopyCaptureToClipboard,
                SaveTarget: CaptureSaveTarget.DefaultDirectory),

            CaptureActionIntent.Pin => new CaptureOutputPlan(
                ShouldCopyToClipboard: cap.AutoCopyCaptureToClipboard,
                SaveTarget: cap.AutoSaveCapture ? CaptureSaveTarget.DefaultDirectory : CaptureSaveTarget.None),

            CaptureActionIntent.AutoPostAction => cap.CapturePostAction switch
            {
                CapturePostAction.AutoCopyAndSave => new CaptureOutputPlan(
                    ShouldCopyToClipboard: true,
                    SaveTarget: CaptureSaveTarget.DefaultDirectory),
                CapturePostAction.AutoCopyOnly => new CaptureOutputPlan(
                    ShouldCopyToClipboard: true,
                    SaveTarget: cap.AutoSaveCapture ? CaptureSaveTarget.DefaultDirectory : CaptureSaveTarget.None),
                CapturePostAction.ShowFloatingPreview => new CaptureOutputPlan(
                    ShouldCopyToClipboard: true,
                    SaveTarget: cap.AutoSaveCapture ? CaptureSaveTarget.DefaultDirectory : CaptureSaveTarget.None),
                _ => new CaptureOutputPlan(
                    ShouldCopyToClipboard: true,
                    SaveTarget: CaptureSaveTarget.DefaultDirectory)
            },

            _ => new CaptureOutputPlan(
                ShouldCopyToClipboard: cap.AutoCopyCaptureToClipboard,
                SaveTarget: cap.AutoSaveCapture ? CaptureSaveTarget.DefaultDirectory : CaptureSaveTarget.None)
        };
    }
}
