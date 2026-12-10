using System;
using System.Collections.Generic;
using System.Globalization;
using BogDb.Core.Common;
using BogDb.Core.Extension;

namespace BogDb.Core.GraphDataScience;

/// <summary>
/// Maps the arguments of <c>CALL algorithm(...)</c> in a Cypher query to
/// <see cref="GdsCallOptions"/>. Positional arguments follow the algorithm's signature. Named arguments
/// (<c>maxHops := 2</c>) can come in any order; case and underscores in their names are ignored.
/// </summary>
internal static class GdsCallArguments
{
    internal static GdsCallOptions Parse(string algorithm, IReadOnlyList<object?> arguments,
        Func<GdsNodeKey, NodeId> resolveKey)
    {
        string[] positions = algorithm.ToLowerInvariant() switch
        {
            "pagerank" or "page_rank" => ["maxiterations", "dampingfactor", "tolerance", "concurrency"],
            "wcc" or "weakly_connected_components" => ["concurrency"],
            "k_hop" or "k_hop_neighbors" or "variable_length_path" or "var_length_path"
                => ["source", "maxhops", "direction", "concurrency"],
            "sssp" or "shortest_path" or "all_shortest_paths" or "single_source_shortest_paths"
                or "sssp_paths" or "shortest_paths" or "single_sp_paths"
                => ["source", "weightproperty", "direction", "maxhops", "concurrency"],
            "delta_stepping" or "sssp_delta" => ["source", "weightproperty", "direction", "concurrency"],
            _ => throw new InvalidOperationException($"Unknown graph algorithm '{algorithm}'."),
        };
        NodeId? source = null;
        string? sourceTable = null;
        object? sourceKey = null;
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
                if (position >= positions.Length)
                    throw new InvalidOperationException(
                        $"{algorithm} takes at most {positions.Length} positional arguments.");
                written = name = positions[position++];
                value = argument;
            }

            value = TypeCoercionHelper.Normalize(value);
            if (name == "sourcetable")
            {
                if (sourceTable != null || value is not string table || string.IsNullOrWhiteSpace(table))
                    throw new InvalidOperationException("source_table requires one table name.");
                sourceTable = table;
                continue;
            }
            if (name == "sourcekey")
            {
                if (sourceKey != null || value == null) throw new InvalidOperationException("source_key requires one non-null primary key.");
                sourceKey = value;
                continue;
            }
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

        if (sourceTable != null || sourceKey != null)
        {
            if (sourceTable == null || sourceKey == null || source.HasValue)
                throw new InvalidOperationException("Supply source_table and source_key together, without a source offset.");
            source = resolveKey(new(sourceTable, sourceKey));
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
