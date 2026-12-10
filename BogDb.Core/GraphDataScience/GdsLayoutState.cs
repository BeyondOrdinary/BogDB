using System;
using System.Buffers.Binary;
using System.Collections.Generic;

namespace BogDb.Core.GraphDataScience;

/// <summary>
/// The layouts a node table's GDS IDs may carry. A layout is a random base with an epoch in its
/// last four bytes. A rollback that releases issued offsets starts the next epoch; IDs from an
/// earlier epoch stay valid below the lowest offset released since that epoch.
/// </summary>
internal sealed class GdsLayoutState
{
    private const int EpochBytes = 12;

    /// <summary>Plain IDs: the layout of a table whose offsets have never been scoped.</summary>
    internal static readonly GdsLayoutState Plain = new(Guid.Empty, 0, []);

    private readonly Guid _base;
    private readonly int _epoch;
    // Each entry bounds the epochs after the previous entry's, up to and including LastEpoch.
    // Bounds rise strictly with the epoch, so there are never more entries than released offsets.
    private readonly (int LastEpoch, int ValidBelow)[] _bounds;

    private GdsLayoutState(Guid @base, int epoch, (int, int)[] bounds)
    {
        _base = @base;
        _epoch = epoch;
        _bounds = bounds;
        Current = Compose(@base, epoch);
    }

    internal Guid Current { get; }

    internal static GdsLayoutState Fresh()
    {
        Span<byte> bytes = stackalloc byte[16];
        Guid.NewGuid().TryWriteBytes(bytes);
        bytes[EpochBytes..].Clear();
        return new(new Guid(bytes), 0, []);
    }

    /// <summary>The layout with its epoch removed: the same for every layout of one table.</summary>
    internal static Guid BaseOf(Guid layout)
    {
        Span<byte> bytes = stackalloc byte[16];
        layout.TryWriteBytes(bytes);
        bytes[EpochBytes..].Clear();
        return new Guid(bytes);
    }

    /// <summary>True when the table belongs to the layout's base, whatever its epoch.</summary>
    internal bool Owns(Guid layout) => TryEpoch(layout, out _);

    /// <summary>True when <paramref name="offset"/> in <paramref name="layout"/> names the row it names in <see cref="Current"/>.</summary>
    internal bool IsLive(Guid layout, ulong offset)
    {
        if (!TryEpoch(layout, out var epoch)) return false;
        if (epoch == _epoch) return true;
        int lo = 0, hi = _bounds.Length;
        while (lo < hi)
        {
            int mid = (lo + hi) / 2;
            if (_bounds[mid].LastEpoch < epoch) lo = mid + 1;
            else hi = mid;
        }
        return offset < (ulong)_bounds[lo].ValidBelow;
    }

    /// <summary>The next epoch, in which offsets from <paramref name="firstReleased"/> on name new rows.</summary>
    internal GdsLayoutState Release(int firstReleased)
    {
        if (_epoch == int.MaxValue) return Fresh();
        var bounds = new List<(int, int)>(_bounds);
        while (bounds.Count > 0 && bounds[^1].Item2 >= firstReleased) bounds.RemoveAt(bounds.Count - 1);
        bounds.Add((_epoch, firstReleased));
        return new(_base, _epoch + 1, bounds.ToArray());
    }

    private static Guid Compose(Guid @base, int epoch)
    {
        if (epoch == 0) return @base;
        Span<byte> bytes = stackalloc byte[16];
        @base.TryWriteBytes(bytes);
        BinaryPrimitives.WriteInt32LittleEndian(bytes[EpochBytes..], epoch);
        return new Guid(bytes);
    }

    private bool TryEpoch(Guid layout, out int epoch)
    {
        Span<byte> bytes = stackalloc byte[16];
        Span<byte> own = stackalloc byte[16];
        layout.TryWriteBytes(bytes);
        _base.TryWriteBytes(own);
        epoch = BinaryPrimitives.ReadInt32LittleEndian(bytes[EpochBytes..]);
        return bytes[..EpochBytes].SequenceEqual(own[..EpochBytes]) && epoch >= 0 && epoch <= _epoch;
    }
}
