namespace ClipForge.Core.Library;

/// <summary>
/// The tags of several library items, for editing them in one text box.
/// </summary>
/// <remarks>
/// The box only holds the tags every item has. Tags that some items have are listed beside it and never removed
/// from there: deleting a word from the box can only mean "take this off all of them" if all of them have it.
/// </remarks>
/// <param name="OnAll">On every item, in alphabetical order. This is what the box starts with.</param>
/// <param name="OnSome">On at least one item but not on all.</param>
public sealed record SharedTags(IReadOnlyList<string> OnAll, IReadOnlyList<string> OnSome)
{
    private static readonly StringComparer Comparer = StringComparer.OrdinalIgnoreCase;

    public static SharedTags Of(IReadOnlyCollection<IReadOnlyList<string>> items)
    {
        var counts = items.SelectMany(tags => tags.Distinct(Comparer)).GroupBy(tag => tag, Comparer)
            .Select(group => (Tag: group.First(), Count: group.Count()))
            .OrderBy(tag => tag.Tag, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        return new SharedTags(
            counts.Where(t => t.Count == items.Count).Select(t => t.Tag).ToList(),
            counts.Where(t => t.Count < items.Count).Select(t => t.Tag).ToList());
    }

    /// <summary>What to change on every item so the box's text becomes true.</summary>
    public (IReadOnlyList<string> Add, IReadOnlyList<string> Remove) ChangesTo(string text)
    {
        var wanted = Split(text);
        return (wanted.Except(OnAll, Comparer).ToList(), OnAll.Except(wanted, Comparer).ToList());
    }

    /// <summary>"one, two" to its tags, without empty and repeated ones.</summary>
    public static IReadOnlyList<string> Split(string text) =>
        text.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Distinct(Comparer).ToList();
}
