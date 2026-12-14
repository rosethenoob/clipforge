using System;
using System.Collections.Generic;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;

namespace ClipForge.App.ViewModels;

/// <summary>One check box in the Tags dialog.</summary>
/// <param name="name">The tag.</param>
/// <param name="onClips">On every selected clip (true), on none (false), or on some (null).</param>
public sealed partial class TagChoice(string name, bool? onClips) : ObservableObject
{
    private readonly bool? _before = onClips;

    public string Name { get; } = name;

    /// <summary>Only a tag that some clips have gets the third state, so it can be put back the way it was.</summary>
    public bool IsMixed => _before is null;

    [ObservableProperty] private bool? _isChecked = onClips;

    public bool IsAdded => IsChecked == true && _before != true;
    public bool IsRemoved => IsChecked == false && _before != false;

    /// <param name="selected">The tags of each selected clip.</param>
    /// <param name="all">Every tag in the library, in the order to show them.</param>
    public static IReadOnlyList<TagChoice> For(IReadOnlyList<IReadOnlyList<string>> selected, IReadOnlyList<string> all) =>
        all.Select(tag =>
        {
            var count = selected.Count(tags => tags.Contains(tag, StringComparer.OrdinalIgnoreCase));
            return new TagChoice(tag, count == 0 ? false : count == selected.Count ? true : null);
        }).ToList();
}
