using System.Collections.Generic;
using System.Linq;
using ClipForge.Core.Media;

namespace ClipForge.App.ViewModels;

/// <summary>One entry under "Make a smaller copy". No size means the user types one.</summary>
public sealed record SizeChoice(int? Megabytes, string Label)
{
    public static IReadOnlyList<SizeChoice> All { get; } =
        [.. SizeTarget.Limits.Select(mb => new SizeChoice(mb, $"Under {mb} MB")), new SizeChoice(null, "Other size…")];
}