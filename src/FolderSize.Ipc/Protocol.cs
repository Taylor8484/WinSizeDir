// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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

    /// <summary>The state of the service's volumes.</summary>
    GetStatus = 2,

    /// <summary>Throw a volume's index away and build it again. For administrators.</summary>
    Rebuild = 3,

    /// <summary>Answer once a size on one of some drives has changed.</summary>
    WaitForChange = 4,
}

/// <summary>The outcome of a whole request.</summary>
public enum ReplyStatus
{
    /// <summary>Not a status; a reply never carries it.</summary>
    None = 0,

    /// <summary>Answered; see the folders.</summary>
    Ok = 1,

    /// <summary>This user does not get folder sizes on this computer (ADR-008), or may not give this command.</summary>
    NotPermitted = 2,

    /// <summary>The service speaks another protocol version, given in the reply's header. The connection is closed.</summary>
    WrongVersion = 3,

    /// <summary>The request is malformed or unknown. The connection is closed.</summary>
    BadRequest = 4,

    /// <summary>This user has too many connections. The connection is closed; try later.</summary>
    Busy = 5,

    /// <summary>The service does not index the volume of a command.</summary>
    NotIndexed = 6,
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

/// <summary>What a wait for changes ended with.</summary>
/// <param name="Status">The outcome.</param>
/// <param name="Drives">The letters of the drives to ask about again; empty when nothing changed for a while.</param>
public sealed record ChangeReply(ReplyStatus Status, IReadOnlyList<char> Drives);

/// <summary>
/// The wire format, provisional until ADR-007 is accepted. Everything is little-endian. A
/// message is a 4-byte length and that many bytes:
/// <code>
/// both      u16 version, u16 operation, u32 id
/// sizes     request   u16 count, then per folder: u16 length in characters, UTF-16 path
///           reply     u16 status, u16 count, then per folder: u32 status, u32 zero, u64 bytes
/// status    request   nothing
///           reply     u16 status, u16 count, u32 flags (1 = this user gets sizes),
///                     then per volume: u16 letter, u16 status, u32 problem
/// rebuild   request   u16 drive letter, A to Z
///           reply     u16 status, u16 zero
/// wait      request   u32 drives, bit 0 is A
///           reply     u16 status, u16 zero, u32 changed drives, 0 after a while without any
/// </code>
/// A reply whose status is not Ok ends after a count of 0, and its operation has no meaning.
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
    private const int VolumeSize = 8;
    private const int MaxVolumes = 26;
    private const uint ShowsSizes = 1;
    private const uint AllDrives = (1u << MaxVolumes) - 1;

    /// <summary>Builds a request for the service's status, with its length in front.</summary>
    /// <param name="id">Repeated in the reply.</param>
    /// <returns>The bytes to send.</returns>
    public static byte[] EncodeStatusRequest(uint id) => Begin(HeaderSize, Operation.GetStatus, id, out _);

    /// <summary>Builds a request to rebuild a volume's index, with its length in front.</summary>
    /// <param name="id">Repeated in the reply.</param>
    /// <param name="letter">The drive letter, A to Z.</param>
    /// <returns>The bytes to send.</returns>
    public static byte[] EncodeRebuildRequest(uint id, char letter)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(letter, 'A');
        ArgumentOutOfRangeException.ThrowIfGreaterThan(letter, 'Z');
        byte[] message = Begin(HeaderSize + 2, Operation.Rebuild, id, out Span<byte> body);
        BinaryPrimitives.WriteUInt16LittleEndian(body, letter);
        return message;
    }

    /// <summary>Builds a request to wait for a change, with its length in front.</summary>
    /// <param name="id">Repeated in the reply.</param>
    /// <param name="drives">Drive letters, A to Z, at least one.</param>
    /// <returns>The bytes to send.</returns>
    public static byte[] EncodeWaitRequest(uint id, IReadOnlyList<char> drives)
    {
        uint bits = ToBits(drives);
        ArgumentOutOfRangeException.ThrowIfZero(bits, nameof(drives));
        byte[] message = Begin(HeaderSize + 4, Operation.WaitForChange, id, out Span<byte> body);
        BinaryPrimitives.WriteUInt32LittleEndian(body, bits);
        return message;
    }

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
    /// <param name="operation">What is asked for when the result is Ok; otherwise None.</param>
    /// <param name="folders">For folder sizes, the paths as sent, unchecked; for a rebuild or a wait, the drives as <c>T:\</c>; otherwise empty.</param>
    /// <returns>Ok, WrongVersion or BadRequest.</returns>
    public static ReplyStatus DecodeRequest(ReadOnlySpan<byte> message, out uint id, out Operation operation, out string[] folders)
    {
        id = 0;
        operation = Operation.None;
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
        ushort asked = BinaryPrimitives.ReadUInt16LittleEndian(message[2..]);
        if (asked == (ushort)Operation.GetStatus && body.IsEmpty)
        {
            operation = Operation.GetStatus;
            return ReplyStatus.Ok;
        }

        if (asked == (ushort)Operation.Rebuild && body.Length == 2 && BinaryPrimitives.ReadUInt16LittleEndian(body) is >= 'A' and <= 'Z' and ushort letter)
        {
            operation = Operation.Rebuild;
            folders = [(char)letter + @":\"];
            return ReplyStatus.Ok;
        }

        if (asked == (ushort)Operation.WaitForChange && body.Length == 4 && BinaryPrimitives.ReadUInt32LittleEndian(body) is > 0 and <= AllDrives and uint drives)
        {
            operation = Operation.WaitForChange;
            folders = [.. FromBits(drives).Select(d => d + @":\")];
            return ReplyStatus.Ok;
        }

        if (asked != (ushort)Operation.GetFolderSizes || body.Length < 2)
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

        operation = Operation.GetFolderSizes;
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
        if (status is < ReplyStatus.Ok or > ReplyStatus.NotIndexed
            || (status == ReplyStatus.Ok && BinaryPrimitives.ReadUInt16LittleEndian(message[2..]) != (ushort)Operation.GetFolderSizes)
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

    /// <summary>Builds a reply to a status request that succeeded, with its length in front.</summary>
    /// <param name="id">The request it answers.</param>
    /// <param name="showsSizes">Whether this caller gets folder sizes.</param>
    /// <param name="volumes">What this caller may know about each volume.</param>
    /// <returns>The bytes to send.</returns>
    public static byte[] EncodeStatusReply(uint id, bool showsSizes, IReadOnlyList<VolumeReport> volumes)
    {
        ArgumentNullException.ThrowIfNull(volumes);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(volumes.Count, MaxVolumes);
        byte[] message = Begin(HeaderSize + 8 + (VolumeSize * volumes.Count), Operation.GetStatus, id, out Span<byte> body);
        BinaryPrimitives.WriteUInt16LittleEndian(body, (ushort)ReplyStatus.Ok);
        BinaryPrimitives.WriteUInt16LittleEndian(body[2..], (ushort)volumes.Count);
        BinaryPrimitives.WriteUInt32LittleEndian(body[4..], showsSizes ? ShowsSizes : 0);
        body = body[8..];
        foreach (VolumeReport volume in volumes)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(body, volume.Letter);
            BinaryPrimitives.WriteUInt16LittleEndian(body[2..], (ushort)volume.Status);
            BinaryPrimitives.WriteUInt32LittleEndian(body[4..], (uint)volume.Problem);
            body = body[VolumeSize..];
        }

        return message;
    }

    /// <summary>Parses a reply to a status request.</summary>
    /// <param name="message">The message without its length.</param>
    /// <param name="id">The request it answers.</param>
    /// <returns>The report.</returns>
    /// <exception cref="InvalidDataException">The reply is malformed.</exception>
    public static ServiceReport DecodeStatusReply(ReadOnlySpan<byte> message, out uint id)
    {
        const int start = HeaderSize + 8;
        if (message.Length < start
            || BinaryPrimitives.ReadUInt16LittleEndian(message) != Version
            || BinaryPrimitives.ReadUInt16LittleEndian(message[8..]) != (ushort)ReplyStatus.Ok)
        {
            // A refusal looks the same for every operation.
            Reply refusal = DecodeReply(message);
            id = refusal.Id;
            return refusal.Status != ReplyStatus.Ok
                ? new ServiceReport(refusal.Status, false, [])
                : throw new InvalidDataException("The reply is not a status.");
        }

        id = BinaryPrimitives.ReadUInt32LittleEndian(message[4..]);
        int count = BinaryPrimitives.ReadUInt16LittleEndian(message[10..]);
        uint flags = BinaryPrimitives.ReadUInt32LittleEndian(message[12..]);
        ReadOnlySpan<byte> body = message[start..];
        if (BinaryPrimitives.ReadUInt16LittleEndian(message[2..]) != (ushort)Operation.GetStatus
            || count > MaxVolumes || flags > ShowsSizes || body.Length != count * VolumeSize)
        {
            throw new InvalidDataException("The reply is malformed.");
        }

        var volumes = new VolumeReport[count];
        for (int i = 0; i < count; i++)
        {
            char letter = (char)BinaryPrimitives.ReadUInt16LittleEndian(body);
            ushort status = BinaryPrimitives.ReadUInt16LittleEndian(body[2..]);
            uint problem = BinaryPrimitives.ReadUInt32LittleEndian(body[4..]);
            if (letter is < 'A' or > 'Z' || status is < (ushort)VolumeStatus.Ready or > (ushort)VolumeStatus.Unavailable || problem > (uint)VolumeProblem.LowSpace)
            {
                throw new InvalidDataException("A volume in the reply is malformed.");
            }

            volumes[i] = new VolumeReport(letter, (VolumeStatus)status, (VolumeProblem)problem);
            body = body[VolumeSize..];
        }

        return new ServiceReport(ReplyStatus.Ok, flags == ShowsSizes, volumes);
    }

    /// <summary>Builds the reply to a wait that was allowed and has ended, with its length in front.</summary>
    /// <param name="id">The request it answers.</param>
    /// <param name="drives">The drives that changed, or none.</param>
    /// <returns>The bytes to send.</returns>
    public static byte[] EncodeWaitReply(uint id, IReadOnlyList<char> drives)
    {
        uint bits = ToBits(drives);
        byte[] message = Begin(HeaderSize + 8, Operation.WaitForChange, id, out Span<byte> body);
        BinaryPrimitives.WriteUInt16LittleEndian(body, (ushort)ReplyStatus.Ok);
        BinaryPrimitives.WriteUInt32LittleEndian(body[4..], bits);
        return message;
    }

    /// <summary>Parses a reply to a wait.</summary>
    /// <param name="message">The message without its length.</param>
    /// <param name="id">The request it answers.</param>
    /// <returns>The outcome.</returns>
    /// <exception cref="InvalidDataException">The reply is malformed.</exception>
    public static ChangeReply DecodeWaitReply(ReadOnlySpan<byte> message, out uint id)
    {
        if (message.Length == HeaderSize + 8
            && BinaryPrimitives.ReadUInt16LittleEndian(message) == Version
            && BinaryPrimitives.ReadUInt16LittleEndian(message[2..]) == (ushort)Operation.WaitForChange
            && BinaryPrimitives.ReadUInt32LittleEndian(message[8..]) == (uint)ReplyStatus.Ok
            && BinaryPrimitives.ReadUInt32LittleEndian(message[12..]) is <= AllDrives and uint drives)
        {
            id = BinaryPrimitives.ReadUInt32LittleEndian(message[4..]);
            return new ChangeReply(ReplyStatus.Ok, FromBits(drives));
        }

        Reply refusal = DecodeReply(message);
        id = refusal.Id;
        return refusal.Status != ReplyStatus.Ok
            ? new ChangeReply(refusal.Status, [])
            : throw new InvalidDataException("The reply is not to a wait.");
    }

    private static uint ToBits(IReadOnlyList<char> drives)
    {
        ArgumentNullException.ThrowIfNull(drives);
        uint bits = 0;
        foreach (char drive in drives)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(drive, 'A', nameof(drives));
            ArgumentOutOfRangeException.ThrowIfGreaterThan(drive, 'Z', nameof(drives));
            bits |= 1u << (drive - 'A');
        }

        return bits;
    }

    private static char[] FromBits(uint bits) => [.. Enumerable.Range(0, MaxVolumes).Where(i => (bits & (1u << i)) != 0).Select(i => (char)('A' + i))];

    /// <summary>Builds the reply to a rebuild request from someone allowed to make it, with its length in front.</summary>
    /// <param name="id">The request it answers.</param>
    /// <param name="accepted">Whether the volume is one the service indexes; it then rebuilds the index.</param>
    /// <returns>The bytes to send.</returns>
    public static byte[] EncodeRebuildReply(uint id, bool accepted)
    {
        byte[] message = Begin(HeaderSize + 4, Operation.Rebuild, id, out Span<byte> body);
        BinaryPrimitives.WriteUInt16LittleEndian(body, (ushort)(accepted ? ReplyStatus.Ok : ReplyStatus.NotIndexed));
        return message;
    }

    /// <summary>Parses a reply to a rebuild request.</summary>
    /// <param name="message">The message without its length.</param>
    /// <param name="id">The request it answers.</param>
    /// <returns>Ok when the index is being rebuilt.</returns>
    /// <exception cref="InvalidDataException">The reply is malformed.</exception>
    public static ReplyStatus DecodeRebuildReply(ReadOnlySpan<byte> message, out uint id)
    {
        if (message.Length == HeaderSize + 4
            && BinaryPrimitives.ReadUInt16LittleEndian(message) == Version
            && BinaryPrimitives.ReadUInt16LittleEndian(message[2..]) == (ushort)Operation.Rebuild
            && BinaryPrimitives.ReadUInt32LittleEndian(message[8..]) == (uint)ReplyStatus.Ok)
        {
            id = BinaryPrimitives.ReadUInt32LittleEndian(message[4..]);
            return ReplyStatus.Ok;
        }

        // A refusal looks the same for every operation.
        Reply refusal = DecodeReply(message);
        id = refusal.Id;
        return refusal.Status != ReplyStatus.Ok ? refusal.Status : throw new InvalidDataException("The reply is not to a rebuild.");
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
