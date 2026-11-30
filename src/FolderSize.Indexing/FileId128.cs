// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Buffers.Binary;
using System.Globalization;

namespace FolderSize.Indexing;

/// <summary>
/// A 128-bit NTFS file identifier (<c>FILE_ID_128</c>). On NTFS the low 64 bits hold the
/// file reference: a 48-bit record number and a 16-bit sequence number. The full value
/// is the identity; the sequence number makes a reused record a different file.
/// </summary>
/// <param name="Low">Bytes 0 to 7 of the identifier, little-endian.</param>
/// <param name="High">Bytes 8 to 15 of the identifier, little-endian.</param>
public readonly record struct FileId128(ulong Low, ulong High)
{
    /// <summary>Size of <c>FILE_ID_128</c> in bytes.</summary>
    public const int Size = 16;

    /// <summary>Reads an identifier from exactly <see cref="Size"/> bytes.</summary>
    /// <param name="bytes">The 16 bytes of a <c>FILE_ID_128</c>.</param>
    /// <returns>The identifier.</returns>
    public static FileId128 Read(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length != Size)
        {
            throw new ArgumentException("A FILE_ID_128 is 16 bytes.", nameof(bytes));
        }

        return new FileId128(
            BinaryPrimitives.ReadUInt64LittleEndian(bytes[..8]),
            BinaryPrimitives.ReadUInt64LittleEndian(bytes[8..]));
    }

    /// <summary>Writes the identifier into exactly <see cref="Size"/> bytes.</summary>
    /// <param name="destination">Destination of 16 bytes.</param>
    public void Write(Span<byte> destination)
    {
        if (destination.Length != Size)
        {
            throw new ArgumentException("A FILE_ID_128 is 16 bytes.", nameof(destination));
        }

        BinaryPrimitives.WriteUInt64LittleEndian(destination[..8], Low);
        BinaryPrimitives.WriteUInt64LittleEndian(destination[8..], High);
    }

    /// <inheritdoc />
    public override string ToString() =>
        string.Create(CultureInfo.InvariantCulture, $"{High:X16}{Low:X16}");
}
