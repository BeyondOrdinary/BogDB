using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace BogDb.Core.Common;

/// <summary>
/// Structured metadata for declared schema types such as FLOAT[], FLOAT[3] or INT64[][2].
/// Runtime execution lowers list and fixed-size array forms to LogicalTypeID.LIST, but
/// the declared shape is preserved here for validation/coercion/persistence work.
/// </summary>
public sealed record DeclaredTypeDescriptor(
    string DeclaredType,
    LogicalTypeID RuntimeType,
    LogicalTypeID LeafType,
    int ListDepth)
{
    /// <summary>
    /// The element count each list level requires, outermost level first; null for a variable-length
    /// level. As in Kùzu, the last suffix is the outermost level: <c>INT64[3][2]</c> is a list of two
    /// lists of three values.
    /// </summary>
    public IReadOnlyList<int?> Dimensions { get; init; } = Array.Empty<int?>();

    public bool IsNestedList => ListDepth > 0;

    // Records compare collections by reference; compare the dimensions by value instead.
    public bool Equals(DeclaredTypeDescriptor? other)
        => other is not null &&
           DeclaredType == other.DeclaredType &&
           RuntimeType == other.RuntimeType &&
           LeafType == other.LeafType &&
           ListDepth == other.ListDepth &&
           Dimensions.SequenceEqual(other.Dimensions);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(DeclaredType);
        hash.Add(RuntimeType);
        hash.Add(LeafType);
        hash.Add(ListDepth);
        foreach (var dimension in Dimensions)
            hash.Add(dimension);
        return hash.ToHashCode();
    }

    public static DeclaredTypeDescriptor Parse(string typeName)
    {
        if (string.IsNullOrWhiteSpace(typeName))
            throw new InvalidOperationException("Cannot parse empty datatype.");

        var trimmed = typeName.Trim();
        var remaining = trimmed;
        var dimensions = new List<int?>();

        while (remaining.EndsWith(']'))
        {
            var open = remaining.LastIndexOf('[');
            if (open < 0)
                throw new InvalidOperationException($"Cannot parse datatype: {typeName}");
            var size = remaining[(open + 1)..^1].Trim();
            if (size.Length == 0)
                dimensions.Add(null);
            else if (int.TryParse(size, NumberStyles.None, CultureInfo.InvariantCulture, out var length) && length > 0)
                dimensions.Add(length);
            else
                throw new InvalidOperationException(
                    $"Cannot parse datatype: {typeName}. An array size must be a positive integer.");
            remaining = remaining[..open].TrimEnd();
        }

        // Enum.TryParse also accepts numbers, which name no type.
        if (!Enum.TryParse<LogicalTypeID>(remaining, true, out var leafType) ||
            long.TryParse(remaining, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
            throw new InvalidOperationException($"Cannot parse datatype: {typeName}");

        return new DeclaredTypeDescriptor(
            DeclaredType: trimmed,
            RuntimeType: dimensions.Count > 0 ? LogicalTypeID.LIST : leafType,
            LeafType: leafType,
            ListDepth: dimensions.Count)
        {
            Dimensions = dimensions
        };
    }
}
