namespace PocketMusic.Core.Recommendations.Editions;

/// <summary>
/// The numbers the mixes are called by. A slot keeps a mix apart from the others and stays with it from edition to edition; the mixes
/// shown now are called 1, 2, 3 in the order of their slots, so that a mix that is gone leaves no gap. A mix that is not shown any more
/// keeps the number of its slot.
/// </summary>
public sealed class MixNumbers : IEquatable<MixNumbers>
{
    private readonly int[] _shown;

    /// <summary>
    /// Numbers the mixes by the slots that are shown.
    /// </summary>
    /// <param name="shown">
    /// The slots of the mixes shown now, in any order; 0 is no mix.
    /// </param>
    public MixNumbers(IEnumerable<int> shown) => _shown = [.. shown.Where(slot => slot > 0).Distinct().Order()];

    /// <summary>
    /// No mix is known to be shown: each one is called by its slot.
    /// </summary>
    public static MixNumbers None { get; } = new([]);

    /// <summary>
    /// The slots of the mixes shown now, in their order.
    /// </summary>
    public IReadOnlyList<int> Shown => _shown;

    /// <summary>
    /// The number a mix is called by.
    /// </summary>
    /// <param name="slot">
    /// The slot of the mix, 0 for the other lists.
    /// </param>
    /// <returns>
    /// Its place among the mixes shown now, or the slot itself for a mix that is not shown and for 0.
    /// </returns>
    public int Of(int slot) => Array.IndexOf(_shown, slot) is >= 0 and var index ? index + 1 : slot;

    /// <inheritdoc />
    public bool Equals(MixNumbers? other) => other is not null && _shown.AsSpan().SequenceEqual(other._shown);

    /// <inheritdoc />
    public override bool Equals(object? obj) => Equals(obj as MixNumbers);

    /// <inheritdoc />
    public override int GetHashCode() => _shown.Aggregate(0, HashCode.Combine);
}
