using BogDb.Core.Function.Sequence;

namespace BogDb.Core.Catalog;

/// <summary>Sequence options and the last issued value are checkpointed together.</summary>
internal sealed class SequenceCatalogEntry(SequenceDefinition definition) : CatalogEntry(CatalogEntryType.SEQUENCE_ENTRY, definition.Name)
{
    private volatile SequenceDefinition _state = definition;
    internal SequenceDefinition State => _state;

    // SequenceStore serializes writers. A checkpoint always observes a complete immutable state.
    internal long SetCurrent(long value)
    {
        _state = _state with { Current = value };
        return value;
    }

    public override void Serialize(BinaryWriter writer)
    {
        var state = _state;
        writer.Write((byte)CatalogEntryType.SEQUENCE_ENTRY_WITH_STATE);
        writer.Write(Name);
        writer.Write(OID);
        writer.Write(Timestamp);
        writer.Write(IsDeleted);
        writer.Write(HasParent);
        writer.Write(state.Start);
        writer.Write(state.Increment);
        writer.Write(state.Min);
        writer.Write(state.Max);
        writer.Write(state.Cycle);
        writer.Write(state.Current.HasValue);
        if (state.Current is long value)
            writer.Write(value);
    }

    public new static SequenceCatalogEntry Deserialize(BinaryReader reader)
    {
        // The common catalog header has the same layout as a legacy metadata-only sequence.
        var header = GenericCatalogEntry.Deserialize(CatalogEntryType.SEQUENCE_ENTRY, reader);
        var state = new SequenceDefinition(header.Name, reader.ReadInt64(), reader.ReadInt64(),
            reader.ReadInt64(), reader.ReadInt64(), reader.ReadBoolean(), reader.ReadBoolean() ? reader.ReadInt64() : null);
        var entry = new SequenceCatalogEntry(state);
        entry.SetOID(header.OID);
        entry.SetTimestamp(header.Timestamp);
        entry.SetDeleted(header.IsDeleted);
        entry.SetHasParent(header.HasParent);
        return entry;
    }
}
