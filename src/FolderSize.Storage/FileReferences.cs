// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using FolderSize.Indexing;

namespace FolderSize.Storage;

/// <summary>
/// The one identity the index uses for a file or directory: the 64-bit NTFS file reference
/// (48-bit record number in the low bits, 16-bit sequence number in the high bits), scoped
/// to one volume (SPEC §4).
/// </summary>
/// <remarks>
/// <para>
/// <b>SQLite encoding.</b> SQLite integers are signed 64-bit. A reference is stored as
/// the signed integer with the same 64 bits (<see cref="ToStored"/>), which is lossless
/// and reversible (<see cref="FromStored"/>). References with the sequence high bit set are
/// stored as negative values. Ordering by the stored value is not file-reference order, and
/// nothing in the index relies on that order.
/// </para>
/// <para>
/// <b>128-bit identifiers.</b> The directory provider reports NTFS identities as
/// <c>FILE_ID_128</c>. On NTFS the high 64 bits were zero and the low 64 bits equalled the
/// file layout provider's reference for every file compared in Phase 0B
/// (docs/research/indexing-harness-notes.md). <see cref="TryFromFileId128"/> therefore
/// accepts a 128-bit identity only when its high 64 bits are zero, and never truncates.
/// </para>
/// </remarks>
public static class FileReferences
{
    /// <summary>Mask of the record-number part of a reference.</summary>
    public const ulong RecordNumberMask = 0x0000_FFFF_FFFF_FFFF;

    /// <summary>The signed 64-bit value stored in SQLite for <paramref name="reference"/>.</summary>
    /// <param name="reference">A 64-bit file reference.</param>
    /// <returns>The same 64 bits as a signed integer.</returns>
    public static long ToStored(ulong reference) => unchecked((long)reference);

    /// <summary>The file reference for a value read from SQLite.</summary>
    /// <param name="stored">A value written by <see cref="ToStored"/>.</param>
    /// <returns>The original reference.</returns>
    public static ulong FromStored(long stored) => unchecked((ulong)stored);

    /// <summary>The record-number part of a reference.</summary>
    /// <param name="reference">A 64-bit file reference.</param>
    /// <returns>The 48-bit record number.</returns>
    public static ulong RecordNumber(ulong reference) => reference & RecordNumberMask;

    /// <summary>The sequence-number part of a reference.</summary>
    /// <param name="reference">A 64-bit file reference.</param>
    /// <returns>The 16-bit sequence number.</returns>
    public static ushort SequenceNumber(ulong reference) => (ushort)(reference >> 48);

    /// <summary>Normalizes a 128-bit identity to a 64-bit reference when that is lossless.</summary>
    /// <param name="id">The 128-bit identity.</param>
    /// <param name="reference">The reference when the call returns true; otherwise 0.</param>
    /// <returns>True only when the high 64 bits are zero.</returns>
    public static bool TryFromFileId128(FileId128 id, out ulong reference)
    {
        reference = id.High == 0 ? id.Low : 0;
        return id.High == 0;
    }

    /// <summary>As <see cref="TryFromFileId128"/>, but throws for an identity that does not fit.</summary>
    /// <param name="id">The 128-bit identity.</param>
    /// <returns>The 64-bit reference.</returns>
    /// <exception cref="ArgumentException">The high 64 bits are not zero.</exception>
    public static ulong FromFileId128(FileId128 id) =>
        TryFromFileId128(id, out ulong reference)
            ? reference
            : throw new ArgumentException($"File identity {id} does not fit a 64-bit NTFS file reference; it is not truncated.", nameof(id));
}
