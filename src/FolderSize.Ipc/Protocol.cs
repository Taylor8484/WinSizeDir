// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace FolderSize.Ipc;

/// <summary>What a request asks for.</summary>
public enum Operation
{
    /// <summary>Not an operation.</summary>
    None = 0,

    /// <summary>The totals of a list of folders.</summary>
    GetFolderSizes = 1,
}

/// <summary>The outcome of a whole request.</summary>
public enum ReplyStatus
{
    /// <summary>Not a status; a reply never carries it.</summary>
    None = 0,

    /// <summary>Answered; see the folders.</summary>
    Ok = 1,

    /// <summary>This user does not get folder sizes on this computer (ADR-008).</summary>
    NotPermitted = 2,

    /// <summary>The service speaks another protocol version, given in the reply's header. The connection is closed.</summary>
    WrongVersion = 3,

    /// <summary>The request is malformed or unknown. The connection is closed.</summary>
    BadRequest = 4,

    /// <summary>This user has too many connections. The connection is closed; try later.</summary>
    Busy = 5,
}

/// <summary>The outcome for one folder.</summary>
public enum FolderStatus
{
    /// <summary>Not a status; a reply never carries it.</summary>
    None = 0,

    /// <summary>The total is exact.</summary>
    Ready = 1,

    /// <summary>The folder is indexed, but its exact total is not known.</summary>
    Unknown = 2,

    /// <summary>The volume's index is being built.</summary>
    Pending = 3,

    /// <summary>
    /// No answer. One value for "you may not list it", "it does not exist" and "it is not
    /// indexed", so that the service never adds to what the caller could find out alone.
    /// </summary>
    NotAvailable = 4,

    /// <summary>Not reached within the time allowed for one request; ask again.</summary>
    Busy = 5,
}

/// <summary>The answer for one folder.</summary>
/// <param name="Status">The outcome.</param>
/// <param name="Bytes">The total when <paramref name="Status"/> is <see cref="FolderStatus.Ready"/>, otherwise 0.</param>
public readonly record struct FolderAnswer(FolderStatus Status, long Bytes);

/// <summary>A parsed reply.</summary>
/// <param name="Version">The version of the sender.</param>
/// <param name="Id">The request it answers.</param>
/// <param name="Status">The outcome.</param>
/// <param name="Folders">One answer per folder asked about when the status is Ok, otherwise empty.</param>
public sealed record Reply(int Version, uint Id, ReplyStatus Status, IReadOnlyList<FolderAnswer> Folders);

/// <summary>
/// The wire format, provisional until ADR-007 is accepted. Everything is little-endian. A
/// message is a 4-byte length and that many bytes:
/// <code>
/// both      u16 version, u16 operation, u32 id
/// request   u16 count, then per folder: u16 length in characters, UTF-16 path
/// reply     u16 status, u16 count, then per folder: u32 status, u32 zero, u64 bytes
/// </code>
/// The first eight bytes keep their meaning in every version, so a version mismatch can be
/// reported. Lengths are checked before anything is allocated, and nothing may be left over.
/// </summary>
public static class Protocol
{
    /// <summary>The version this code speaks.</summary>
    public const int Version = 1;

    /// <summary>The pipe's name, without <c>\\.\pipe\</c>.</summary>
    public const string PipeName = "FolderSize";

    /// <summary>Most bytes in a message, without its length.</summary>
    public const int MaxMessage = 64 * 1024;

    /// <summary>Most folders in a request.</summary>
    public const int MaxFolders = 256;

    private const int HeaderSize = 8;
    private const int AnswerSize = 16;

    /// <summary>Builds a request, with its length in front.</summary>
    /// <param name="id">Repeated in the reply.</param>
    /// <param name="folders">Full paths, 1 to <see cref="MaxFolders"/>.</param>
    /// <returns>The bytes to send.</returns>
    /// <exception cref="ArgumentException">There are no folders, too many, or they do not fit one message.</exception>
    public static byte[] EncodeRequest(uint id, IReadOnlyList<string> folders)
    {
        ArgumentNullException.ThrowIfNull(folders);
        long size = HeaderSize + 2;
        foreach (string folder in folders)
        {
            size += 2 + (2L * folder.Length);
        }

        if (folders.Count is 0 or > MaxFolders || size > MaxMessage)
        {
            throw new ArgumentException("The folders do not fit one request.", nameof(folders));
        }

        byte[] message = Begin((int)size, Operation.GetFolderSizes, id, out Span<byte> body);
        BinaryPrimitives.WriteUInt16LittleEndian(body, (ushort)folders.Count);
        body = body[2..];
        foreach (string folder in folders)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(body, (ushort)folder.Length);
            MemoryMarshal.AsBytes(folder.AsSpan()).CopyTo(body[2..]);
            body = body[(2 + (2 * folder.Length))..];
        }

        return message;
    }

    /// <summary>Parses a request received from anyone.</summary>
    /// <param name="message">The message without its length.</param>
    /// <param name="id">The request's number, or 0 when even that is missing.</param>
    /// <param name="folders">The paths as sent, unchecked, when the result is Ok; otherwise empty.</param>
    /// <returns>Ok, WrongVersion or BadRequest.</returns>
    public static ReplyStatus DecodeRequest(ReadOnlySpan<byte> message, out uint id, out string[] folders)
    {
        id = 0;
        folders = [];
        if (message.Length < HeaderSize)
        {
            return ReplyStatus.BadRequest;
        }

        id = BinaryPrimitives.ReadUInt32LittleEndian(message[4..]);
        if (BinaryPrimitives.ReadUInt16LittleEndian(message) != Version)
        {
            return ReplyStatus.WrongVersion;
        }

        ReadOnlySpan<byte> body = message[HeaderSize..];
        if (BinaryPrimitives.ReadUInt16LittleEndian(message[2..]) != (ushort)Operation.GetFolderSizes || body.Length < 2)
        {
            return ReplyStatus.BadRequest;
        }

        int count = BinaryPrimitives.ReadUInt16LittleEndian(body);
        if (count is 0 or > MaxFolders)
        {
            return ReplyStatus.BadRequest;
        }

        body = body[2..];
        var paths = new string[count];
        for (int i = 0; i < count; i++)
        {
            if (body.Length < 2)
            {
                return ReplyStatus.BadRequest;
            }

            int bytes = 2 * BinaryPrimitives.ReadUInt16LittleEndian(body);
            body = body[2..];
            if (body.Length < bytes)
            {
                return ReplyStatus.BadRequest;
            }

            // Not decoded as text: NTFS names may hold unpaired surrogates.
            paths[i] = new string(MemoryMarshal.Cast<byte, char>(body[..bytes]));
            body = body[bytes..];
        }

        if (!body.IsEmpty)
        {
            return ReplyStatus.BadRequest;
        }

        folders = paths;
        return ReplyStatus.Ok;
    }

    /// <summary>Builds a reply, with its length in front.</summary>
    /// <param name="id">The request it answers.</param>
    /// <param name="status">The outcome.</param>
    /// <param name="folders">One answer per folder when the status is Ok, otherwise empty.</param>
    /// <returns>The bytes to send.</returns>
    public static byte[] EncodeReply(uint id, ReplyStatus status, ReadOnlySpan<FolderAnswer> folders)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(folders.Length, MaxFolders);
        byte[] message = Begin(HeaderSize + 4 + (AnswerSize * folders.Length), Operation.GetFolderSizes, id, out Span<byte> body);
        BinaryPrimitives.WriteUInt16LittleEndian(body, (ushort)status);
        BinaryPrimitives.WriteUInt16LittleEndian(body[2..], (ushort)folders.Length);
        body = body[4..];
        foreach (FolderAnswer folder in folders)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(body, (uint)folder.Status);
            BinaryPrimitives.WriteInt64LittleEndian(body[8..], folder.Status == FolderStatus.Ready ? folder.Bytes : 0);
            body = body[AnswerSize..];
        }

        return message;
    }

    /// <summary>Parses a reply.</summary>
    /// <param name="message">The message without its length.</param>
    /// <returns>The reply.</returns>
    /// <exception cref="InvalidDataException">The reply is malformed.</exception>
    public static Reply DecodeReply(ReadOnlySpan<byte> message)
    {
        if (message.Length < HeaderSize + 4)
        {
            throw new InvalidDataException("The reply is too short.");
        }

        int version = BinaryPrimitives.ReadUInt16LittleEndian(message);
        uint id = BinaryPrimitives.ReadUInt32LittleEndian(message[4..]);
        if (version != Version)
        {
            return new Reply(version, id, ReplyStatus.WrongVersion, []);
        }

        var status = (ReplyStatus)BinaryPrimitives.ReadUInt16LittleEndian(message[8..]);
        int count = BinaryPrimitives.ReadUInt16LittleEndian(message[10..]);
        ReadOnlySpan<byte> body = message[(HeaderSize + 4)..];
        if (status is < ReplyStatus.Ok or > ReplyStatus.Busy
            || BinaryPrimitives.ReadUInt16LittleEndian(message[2..]) != (ushort)Operation.GetFolderSizes
            || count > MaxFolders
            || (status != ReplyStatus.Ok && count != 0)
            || body.Length != count * AnswerSize)
        {
            throw new InvalidDataException("The reply is malformed.");
        }

        var folders = new FolderAnswer[count];
        for (int i = 0; i < count; i++)
        {
            uint folder = BinaryPrimitives.ReadUInt32LittleEndian(body);
            long bytes = BinaryPrimitives.ReadInt64LittleEndian(body[8..]);
            if (folder is < (uint)FolderStatus.Ready or > (uint)FolderStatus.Busy || bytes < 0 || (bytes != 0 && folder != (uint)FolderStatus.Ready))
            {
                throw new InvalidDataException("A folder in the reply is malformed.");
            }

            folders[i] = new FolderAnswer((FolderStatus)folder, bytes);
            body = body[AnswerSize..];
        }

        return new Reply(version, id, status, folders);
    }

    /// <summary>Reads one message.</summary>
    /// <param name="stream">The connection.</param>
    /// <param name="cancellationToken">Ends the wait.</param>
    /// <returns>The message without its length, or null when the other side closed the connection between messages.</returns>
    /// <exception cref="InvalidDataException">The length is not allowed.</exception>
    /// <exception cref="EndOfStreamException">The connection closed inside a message.</exception>
    public static async Task<byte[]?> ReadMessageAsync(Stream stream, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stream);
        byte[] prefix = new byte[4];
        int read = await stream.ReadAtLeastAsync(prefix, prefix.Length, throwOnEndOfStream: false, cancellationToken).ConfigureAwait(false);
        if (read == 0)
        {
            return null;
        }

        if (read < prefix.Length)
        {
            throw new EndOfStreamException();
        }

        uint length = BinaryPrimitives.ReadUInt32LittleEndian(prefix);
        if (length is < HeaderSize or > MaxMessage)
        {
            throw new InvalidDataException("The message length is not allowed.");
        }

        byte[] message = new byte[length];
        await stream.ReadExactlyAsync(message, cancellationToken).ConfigureAwait(false);
        return message;
    }

    private static byte[] Begin(int size, Operation operation, uint id, out Span<byte> body)
    {
        byte[] message = new byte[4 + size];
        BinaryPrimitives.WriteUInt32LittleEndian(message, (uint)size);
        BinaryPrimitives.WriteUInt16LittleEndian(message.AsSpan(4), Version);
        BinaryPrimitives.WriteUInt16LittleEndian(message.AsSpan(6), (ushort)operation);
        BinaryPrimitives.WriteUInt32LittleEndian(message.AsSpan(8), id);
        body = message.AsSpan(4 + HeaderSize);
        return message;
    }
}
