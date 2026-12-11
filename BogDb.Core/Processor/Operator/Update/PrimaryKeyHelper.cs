using System;
using System.Collections.Generic;
using BogDb.Core.Binder;
using BogDb.Core.Catalog;
using BogDb.Core.Common;

namespace BogDb.Core.Processor.Operator.Update;

/// <summary>
/// The one rule CREATE and MERGE use to key a new node: the value of the table's declared
/// primary-key property. Both used to take a property literally named "id" and fall back to a
/// random GUID, so tables keyed on another column (e.g. PRIMARY KEY(name)) accepted duplicates,
/// and a missing key stored a GUID string in a typed key column.
/// </summary>
internal static class PrimaryKeyHelper
{
    internal static void AddSuppliedProperty(Dictionary<string, object> properties, TableCatalogEntry? entry,
        string name, object? value)
    {
        if (value != null) properties[name] = value;
        else if (entry is NodeTableCatalogEntry { HasSerialKey: true } node &&
            string.Equals(name, node.GetPrimaryKeyName(), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"SERIAL primary key '{name}' cannot be null.");
    }

    /// <summary>The declared primary-key property name, or null when the catalog has none.</summary>
    internal static string? GetName(TableCatalogEntry? tableEntry)
        => (tableEntry as NodeTableCatalogEntry)?.GetPrimaryKeyName();

    /// <summary>Reads the primary-key value from <paramref name="properties"/>, if it was given.</summary>
    internal static bool TryGetValue(
        TableCatalogEntry? tableEntry, IReadOnlyDictionary<string, object> properties, out object? key)
    {
        var name = GetName(tableEntry) ?? "id";
        foreach (var (property, value) in properties)
        {
            if (property.Equals(name, StringComparison.OrdinalIgnoreCase) && value is not null)
            {
                key = value;
                return true;
            }
        }

        key = null;
        return false;
    }

    /// <summary>
    /// The key for a node about to be created. Throws when the primary key has no value. Only a
    /// table with no catalog primary key (not expected for node tables) keeps the old GUID fallback.
    /// </summary>
    internal static object Resolve(TableCatalogEntry? tableEntry, string tableName, Dictionary<string, object> properties, Main.NodeTableData table, Transaction.Transaction tx)
    {
        if (TryGetValue(tableEntry, properties, out var key))
            return key!;

        var name = GetName(tableEntry);
        if (name == null)
            return Guid.NewGuid().ToString();

        if (tableEntry is NodeTableCatalogEntry { HasSerialKey: true })
        {
            long generated = table.AllocateSerial(tx);
            if (table.TryGetProperties(tx, generated, out _))
                throw new InvalidOperationException(DuplicateKeyMessage(generated));
            properties[name] = generated;
            return generated;
        }

        throw new InvalidOperationException(
            $"Cannot create node in table '{tableName}': primary key '{name}' must be given a value.");
    }

    internal static Dictionary<string, object> ReplaceProperties(
        TableCatalogEntry? entry, object nodeId, Expression propertyBag, ExecutionContext context)
    {
        if (ExpressionExecutionHelper.Evaluate(propertyBag, context) is not Dictionary<string, object> values)
            throw new InvalidOperationException("SET property bag expressions must evaluate to a dictionary.");

        string keyName = GetName(entry) ?? "id";
        foreach (var (name, value) in values)
        {
            if (name.Equals(keyName, StringComparison.OrdinalIgnoreCase) &&
                !StructuralValueComparer.AreEqual(TypeCoercionHelper.Normalize(value), nodeId))
                throw new InvalidOperationException($"Cannot change primary key '{keyName}' in a property map.");
        }
        var replacement = PropertyValueCoercion.CoerceProperties(entry, values);
        replacement[keyName] = nodeId;
        return replacement;
    }

    /// <summary>The error for a key that already exists (Kùzu's wording, shared with MERGE).</summary>
    internal static string DuplicateKeyMessage(object key)
        => $"Found duplicated primary key value {TypeCoercionHelper.Normalize(key)}, which violates the uniqueness constraint of the primary key column.";
}
