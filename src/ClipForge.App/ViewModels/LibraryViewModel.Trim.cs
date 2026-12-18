using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;
using ClipForge.App.Views;
using ClipForge.Core.Editing;
using ClipForge.Core.Library;
using ClipForge.Core.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ClipForge.App.ViewModels;

// QUICK TRIM: cut the start and end off a clip without opening the editor. The cut is lossless (no re-encode), so it
// takes a moment and keeps the quality, but starts on the keyframe at or before the chosen start (up to a second
// early). The original is kept; the trimmed copy goes next to it and into the Library.
public sealed partial class LibraryViewModel
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TrimMarks), nameof(CanSaveTrim))]
    private bool _isTrimming;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TrimText), nameof(TrimMarks), nameof(CanSaveTrim))]
    private TrimRange _trim;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSaveTrim))]
    private bool _isSavingTrim;

    [ObservableProperty] private string _trimMessage = "";

    private double TrimDuration => Selected?.Record.DurationSeconds ?? 0;

    public string TrimText => $"Keeps {Clock(Trim.Start)} to {Clock(Trim.End)} ({Trim.Length.ToString("0.0", CultureInfo.CurrentCulture)} s)";

    public bool CanSaveTrim => IsTrimming && !IsSavingTrim && !Trim.KeepsAll(TrimDuration);

    /// <summary>The kept part, marked on the player's seek bar.</summary>
    public IReadOnlyList<PlayerMark>? TrimMarks => IsTrimming ? [new PlayerMark(Trim.Start, "Start"), new PlayerMark(Trim.End, "End")] : null;

    [RelayCommand]
    private void StartTrim()
    {
        if (Selected is not { IsVideo: true, IsMissing: false })
            return;
        Trim = TrimRange.Whole(TrimDuration);
        TrimMessage = "";
        IsTrimming = true;
    }

    [RelayCommand]
    private void CancelTrim() => IsTrimming = false;

    /// <summary>Called by the view with the player's position.</summary>
    public void SetTrimStart(double seconds) => Trim = Trim.WithStart(seconds);

    public void SetTrimEnd(double seconds) => Trim = Trim.WithEnd(seconds, TrimDuration);

    [RelayCommand]
    private async Task SaveTrim()
    {
        if (!CanSaveTrim || Selected is not { } item || _services.Media is not { } media)
            return;
        var clip = item.Record;
        IsSavingTrim = true;
        TrimMessage = "Saving the trimmed copy…";
        try
        {
            var folder = Path.GetDirectoryName(clip.FilePath)!;
            var destination = ClipPathBuilder.MakeUnique(Path.Combine(folder, $"{Path.GetFileNameWithoutExtension(clip.FilePath)} trimmed{Path.GetExtension(clip.FilePath)}"));
            var range = Trim;
            var info = await media.CutLosslessAsync(clip.FilePath, destination, range.Start, range.Length);
            await _services.Library.AddAsync(new FinishedFile(destination, clip.Kind == ClipKind.Recording ? ClipKind.Clip : clip.Kind)
            {
                Info = info,
                Game = clip.Game,
                ParentId = clip.Id,
            });
            _services.NotifyLibraryChanged();
            IsTrimming = false;
            TrimMessage = $"Saved a {Formatting.Duration(info.DurationSeconds)} copy. The original is unchanged.";
        }
        catch (Exception ex) when (ex is MediaToolException or IOException or UnauthorizedAccessException)
        {
            TrimMessage = "Couldn't save the trimmed copy. " + ex.Message;
        }
        finally
        {
            IsSavingTrim = false;
        }
    }

    // Tenths of a second: setting a start a frame or two off matters when trimming.
    private static string Clock(double seconds) =>
        TimeSpan.FromSeconds(Math.Max(0, seconds)).ToString(seconds >= 3600 ? @"h\:mm\:ss\.f" : @"m\:ss\.f", CultureInfo.CurrentCulture);
}
