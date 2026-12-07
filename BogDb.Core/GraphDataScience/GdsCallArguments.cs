using System;
using System.Collections.Generic;
using System.Globalization;
using BogDb.Core.Common;
using BogDb.Core.Extension;

namespace BogDb.Core.GraphDataScience;

/// <summary>
/// Maps the arguments of <c>CALL algorithm(...)</c> in a Cypher query to
/// <see cref="GdsCallOptions"/>. Positional arguments follow the order of the
/// <c>CALL algorithm(...) YIELD *</c> shortcut in <c>BogConnection</c>: source node, max
/// iterations, damping factor, weight property, direction. Named arguments
/// (<c>maxHops := 2</c>) can come in any order; case and underscores in their names are ignored.
/// </summary>
internal static class GdsCallArguments
{
    private static readonly string[] Positions =
        ["source", "maxiterations", "dampingfactor", "weightproperty", "direction"];

    internal static GdsCallOptions Parse(string algorithm, IReadOnlyList<object?> arguments)
    {
        NodeId? source = null;
        var maxIterations = 20;
        var damping = 0.85;
        var tolerance = 1e-6;
        string? weight = null;
        var direction = "OUT";
        var maxHops = int.MaxValue;
        var parallelism = 0;

        var position = 0;
        foreach (var argument in arguments)
        {
            string written, name;
            object? value;
            if (argument is NamedFunctionArgument named)
            {
                written = named.Name;
                name = named.Name.Replace("_", "", StringComparison.Ordinal).ToLowerInvariant();
                value = named.Value;
            }
            else
            {
                if (position >= Positions.Length)
                    throw new InvalidOperationException(
                        $"{algorithm} takes at most {Positions.Length} positional arguments.");
                written = name = Positions[position++];
                value = argument;
            }

            value = TypeCoercionHelper.Normalize(value);
            if (value == null)
                continue;

            switch (name)
            {
                case "source" or "sourcenode":
                    source = ParseNode(value);
                    break;
                case "maxiterations" or "maxiteration" or "maxiter" or "iterations":
                    maxIterations = (int)TypeCoercionHelper.ToInt64(value);
                    break;
                case "dampingfactor" or "damping":
                    damping = TypeCoercionHelper.ToDouble(value);
                    break;
                case "tolerance":
                    tolerance = TypeCoercionHelper.ToDouble(value);
                    break;
                case "weightproperty" or "weight":
                    var property = TypeCoercionHelper.ToBogDbString(value);
                    weight = string.IsNullOrWhiteSpace(property) ? null : property;
                    break;
                case "direction":
                    direction = TypeCoercionHelper.ToBogDbString(value)?.ToUpperInvariant() switch
                    {
                        "IN" => "IN",
                        "BOTH" => "BOTH",
                        _ => "OUT",
                    };
                    break;
                case "maxhops" or "hops" or "k":
                    maxHops = (int)TypeCoercionHelper.ToInt64(value);
                    break;
                case "concurrency" or "maxdegreeofparallelism" or "parallelism":
                    parallelism = (int)TypeCoercionHelper.ToInt64(value);
                    break;
                default:
                    throw new InvalidOperationException($"Unknown argument '{written}' for {algorithm}.");
            }
        }

        return new GdsCallOptions
        {
            SourceNode = source,
            MaxIterations = maxIterations,
            DampingFactor = damping,
            Tolerance = tolerance,
            WeightProperty = weight,
            Direction = direction,
            MaxHops = maxHops,
            MaxDegreeOfParallelism = parallelism,
        };
    }

    /// <summary>A node as an offset (<c>3</c>, <c>'3'</c>) or table and offset (<c>'0:3'</c>).</summary>
    private static NodeId ParseNode(object value)
    {
        if (value is long offset && offset >= 0)
            return new NodeId((ulong)offset);

        var text = TypeCoercionHelper.ToBogDbString(value) ?? string.Empty;
        if (ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var plain))
            return new NodeId(plain);

        var parts = text.Split(':');
        if (parts.Length == 2 &&
            uint.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var table) &&
            ulong.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var tableOffset))
            return new NodeId(tableOffset, table);

        throw new InvalidOperationException($"Invalid source node '{text}': expected an offset or 'table:offset'.");
    }
}
