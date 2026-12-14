namespace EraScript.Generators;

// Models are populated inside the Roslyn transform and never mutated after publication.
internal sealed class EquatableList<T> : List<T>, IEquatable<EquatableList<T>>
{
    public bool Equals(EquatableList<T>? other) => other is not null && this.SequenceEqual(other);
    public override bool Equals(object? obj) => obj is EquatableList<T> other && Equals(other);
    public override int GetHashCode()
    {
        int hash = 17;
        foreach (var item in this) hash = unchecked(hash * 31 + (item?.GetHashCode() ?? 0));
        return hash;
    }
}
