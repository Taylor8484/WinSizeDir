// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using FolderSize.Ipc;
using FolderSize.Tests.Shared;

namespace FolderSize.Service.Tests;

/// <summary>The wire format, including input no honest program would send.</summary>
internal static class ProtocolTests
{
    public static IEnumerable<(string, Action)> All()
    {
        yield return (nameof(RequestsRoundTrip), RequestsRoundTrip);
        yield return (nameof(RepliesRoundTrip), RepliesRoundTrip);
        yield return (nameof(StatusRoundTrips), StatusRoundTrips);
        yield return (nameof(RebuildRoundTrips), RebuildRoundTrips);
        yield return (nameof(WaitRoundTrips), WaitRoundTrips);
        yield return (nameof(DamagedStatusRepliesAreRefused), DamagedStatusRepliesAreRefused);
        yield return (nameof(RequestLimitsHold), RequestLimitsHold);
        yield return (nameof(DamagedRequestsAreRefused), DamagedRequestsAreRefused);
        yield return (nameof(DamagedRepliesAreRefused), DamagedRepliesAreRefused);
        yield return (nameof(LengthsAreCheckedBeforeReading), LengthsAreCheckedBeforeReading);
    }

    private static ReadOnlySpan<byte> Body(byte[] message) => message.AsSpan(4);

    private static void RequestsRoundTrip()
    {
        // The third name holds an unpaired surrogate, which NTFS allows.
        string[] sent = [@"C:\", @"C:\Users\Ünï", "C:\\\uD800x"];
        Check.Equal(ReplyStatus.Ok, Protocol.DecodeRequest(Body(Protocol.EncodeRequest(7, sent)), out uint id, out _, out string[] folders));
        Check.Equal(7u, id);
        Check.True(sent.SequenceEqual(folders));
    }

    private static void RepliesRoundTrip()
    {
        FolderAnswer[] sent = [new(FolderStatus.Ready, long.MaxValue), new(FolderStatus.Ready, 0), new(FolderStatus.NotAvailable, 0), new(FolderStatus.Busy, 0)];
        Reply reply = Protocol.DecodeReply(Body(Protocol.EncodeReply(9, ReplyStatus.Ok, sent)));
        Check.Equal(9u, reply.Id);
        Check.True(sent.SequenceEqual(reply.Folders));

        // A size that is not exact never leaves the service.
        Check.Equal(0L, Protocol.DecodeReply(Body(Protocol.EncodeReply(9, ReplyStatus.Ok, [new(FolderStatus.Unknown, 5)]))).Folders[0].Bytes);
        Check.Equal(ReplyStatus.NotPermitted, Protocol.DecodeReply(Body(Protocol.EncodeReply(9, ReplyStatus.NotPermitted, []))).Status);
    }

    private static void StatusRoundTrips()
    {
        byte[] request = Protocol.EncodeStatusRequest(5);
        Check.Equal(ReplyStatus.Ok, Protocol.DecodeRequest(Body(request), out uint id, out Operation operation, out string[] folders));
        Check.True(id == 5 && operation == Operation.GetStatus && folders.Length == 0);
        Check.Equal(ReplyStatus.BadRequest, Protocol.DecodeRequest([.. Body(request), 0], out _, out _, out _));

        VolumeReport[] sent = [new('C', VolumeStatus.Ready, VolumeProblem.None), new('Z', VolumeStatus.Unavailable, VolumeProblem.Other)];
        ServiceReport report = Protocol.DecodeStatusReply(Body(Protocol.EncodeStatusReply(6, true, sent)), out id);
        Check.True(id == 6 && report.Status == ReplyStatus.Ok && report.ShowsSizes && sent.SequenceEqual(report.Volumes));
        report = Protocol.DecodeStatusReply(Body(Protocol.EncodeReply(7, ReplyStatus.NotPermitted, [])), out id);
        Check.True(id == 7 && report.Status == ReplyStatus.NotPermitted && !report.ShowsSizes && report.Volumes.Count == 0);

        // One kind of reply is never taken for the other.
        Check.Throws<InvalidDataException>(() => Protocol.DecodeStatusReply(Body(Protocol.EncodeReply(8, ReplyStatus.Ok, [new(FolderStatus.Ready, 5)])), out _));
        Check.Throws<InvalidDataException>(() => Protocol.DecodeReply(Body(Protocol.EncodeStatusReply(8, true, sent))));
    }

    private static void RebuildRoundTrips()
    {
        byte[] request = Protocol.EncodeRebuildRequest(5, 'T');
        Check.Equal(ReplyStatus.Ok, Protocol.DecodeRequest(Body(request), out uint id, out Operation operation, out string[] folders));
        Check.True(id == 5 && operation == Operation.Rebuild && folders.SequenceEqual([@"T:\"]));
        Check.Equal(ReplyStatus.BadRequest, Protocol.DecodeRequest([.. Body(request), 0], out _, out _, out _));
        Check.Equal(ReplyStatus.BadRequest, Protocol.DecodeRequest(Body(request)[..^1], out _, out _, out _));
        Check.Throws<ArgumentOutOfRangeException>(() => Protocol.EncodeRebuildRequest(5, 't'));
        for (int letter = 0; letter <= ushort.MaxValue; letter++)
        {
            byte[] changed = [.. request];
            changed[^2] = (byte)(letter & 0xFF);
            changed[^1] = (byte)(letter >> 8);
            Check.Equal(letter is >= 'A' and <= 'Z' ? ReplyStatus.Ok : ReplyStatus.BadRequest, Protocol.DecodeRequest(Body(changed), out _, out _, out _));
        }

        Check.True(Protocol.DecodeRebuildReply(Body(Protocol.EncodeRebuildReply(6, true)), out id) == ReplyStatus.Ok && id == 6);
        Check.True(Protocol.DecodeRebuildReply(Body(Protocol.EncodeRebuildReply(7, false)), out id) == ReplyStatus.NotIndexed && id == 7);
        Check.True(Protocol.DecodeRebuildReply(Body(Protocol.EncodeReply(8, ReplyStatus.NotPermitted, [])), out id) == ReplyStatus.NotPermitted && id == 8);
        Check.Throws<InvalidDataException>(() => Protocol.DecodeRebuildReply(Body(Protocol.EncodeReply(8, ReplyStatus.Ok, [])), out _));
        Check.Throws<InvalidDataException>(() => Protocol.DecodeRebuildReply(Body(Protocol.EncodeStatusReply(8, true, [])), out _));
        Check.Throws<InvalidDataException>(() => Protocol.DecodeReply(Body(Protocol.EncodeRebuildReply(8, true))));
    }

    private static void WaitRoundTrips()
    {
        byte[] request = Protocol.EncodeWaitRequest(5, ['T', 'A', 'Z', 'T']);
        Check.Equal(ReplyStatus.Ok, Protocol.DecodeRequest(Body(request), out uint id, out Operation operation, out string[] folders));
        Check.True(id == 5 && operation == Operation.WaitForChange && folders.SequenceEqual([@"A:\", @"T:\", @"Z:\"]));
        Check.Equal(ReplyStatus.BadRequest, Protocol.DecodeRequest([.. Body(request), 0], out _, out _, out _));
        Check.Equal(ReplyStatus.BadRequest, Protocol.DecodeRequest(Body(request)[..^1], out _, out _, out _));
        Check.Throws<ArgumentOutOfRangeException>(() => Protocol.EncodeWaitRequest(5, []));
        Check.Throws<ArgumentOutOfRangeException>(() => Protocol.EncodeWaitRequest(5, ['t']));
        for (int bit = 0; bit < 32; bit++)
        {
            byte[] changed = [.. request.AsSpan(0, request.Length - 4), .. BitConverter.GetBytes(1u << bit)];
            Check.Equal(bit < 26 ? ReplyStatus.Ok : ReplyStatus.BadRequest, Protocol.DecodeRequest(Body(changed), out _, out _, out _));
        }

        Check.Equal(ReplyStatus.BadRequest, Protocol.DecodeRequest([.. Body(request)[..^4], 0, 0, 0, 0], out _, out _, out _));

        ChangeReply reply = Protocol.DecodeWaitReply(Body(Protocol.EncodeWaitReply(6, ['Z', 'A'])), out id);
        Check.True(id == 6 && reply.Status == ReplyStatus.Ok && reply.Drives.SequenceEqual(['A', 'Z']));
        Check.True(Protocol.DecodeWaitReply(Body(Protocol.EncodeWaitReply(6, [])), out _) is { Status: ReplyStatus.Ok, Drives.Count: 0 });
        Check.True(Protocol.DecodeWaitReply(Body(Protocol.EncodeReply(8, ReplyStatus.NotPermitted, [])), out id) is { Status: ReplyStatus.NotPermitted, Drives.Count: 0 } && id == 8);
        Check.Throws<InvalidDataException>(() => Protocol.DecodeWaitReply(Body(Protocol.EncodeReply(8, ReplyStatus.Ok, [])), out _));
        Check.Throws<InvalidDataException>(() => Protocol.DecodeWaitReply(Body(Protocol.EncodeRebuildReply(8, true)), out _));
        Check.Throws<InvalidDataException>(() => Protocol.DecodeRebuildReply(Body(Protocol.EncodeWaitReply(8, ['A'])), out _));
        byte[] unknown = Protocol.EncodeWaitReply(6, ['A']);
        unknown[^1] = 4; // The 27th drive.
        Check.Throws<InvalidDataException>(() => Protocol.DecodeWaitReply(Body(unknown), out _));
        unknown[^1] = 0;
        unknown[^5] = 1; // Must be zero.
        Check.Throws<InvalidDataException>(() => Protocol.DecodeWaitReply(Body(unknown), out _));
    }

    private static void DamagedStatusRepliesAreRefused()
    {
        byte[] good = Protocol.EncodeStatusReply(3, false, [new('C', VolumeStatus.Ready, 0), new('D', VolumeStatus.Unavailable, VolumeProblem.NoJournal)]);
        var random = new Random(3);
        for (int i = 0; i < 200_000; i++)
        {
            byte[] bad = [.. good];
            for (int n = random.Next(1, 5); n > 0; n--)
            {
                bad[random.Next(4, bad.Length)] = (byte)random.Next(256);
            }

            try
            {
                ServiceReport report = Protocol.DecodeStatusReply(bad.AsSpan(4, random.Next(bad.Length - 3)), out _);
                Check.True(report.Status == ReplyStatus.Ok || report.Volumes.Count == 0);
                Check.True(report.Volumes.All(v => v.Letter is >= 'A' and <= 'Z' && v.Status != VolumeStatus.None && Enum.IsDefined(v.Status) && Enum.IsDefined(v.Problem)));
            }
            catch (InvalidDataException)
            {
            }
        }
    }

    private static void RequestLimitsHold()
    {
        Check.Throws<ArgumentException>(() => Protocol.EncodeRequest(1, []));
        Check.Throws<ArgumentException>(() => Protocol.EncodeRequest(1, [.. Enumerable.Repeat(@"C:\", Protocol.MaxFolders + 1)]));
        Check.Throws<ArgumentException>(() => Protocol.EncodeRequest(1, [new string('x', 40_000)]));
        byte[] most = Protocol.EncodeRequest(1, [.. Enumerable.Repeat(@"C:\", Protocol.MaxFolders)]);
        Check.Equal(ReplyStatus.Ok, Protocol.DecodeRequest(Body(most), out _, out _, out _));
        most[13]++; // The count's high byte: 512 folders.
        Check.Equal(ReplyStatus.BadRequest, Protocol.DecodeRequest(Body(most), out _, out _, out _));
    }

    private static void DamagedRequestsAreRefused()
    {
        byte[] good = Protocol.EncodeRequest(3, [@"C:\a", @"D:\bcd"]);
        for (int length = 0; length < good.Length - 4; length++)
        {
            Check.True(Protocol.DecodeRequest(good.AsSpan(4, length), out _, out _, out string[] none) != ReplyStatus.Ok && none.Length == 0);
        }

        Check.Equal(ReplyStatus.BadRequest, Protocol.DecodeRequest([.. Body(good), 0], out _, out _, out _)); // Something left over.
        byte[] version = [.. good];
        version[4] = 2;
        Check.Equal(ReplyStatus.WrongVersion, Protocol.DecodeRequest(Body(version), out uint id, out _, out _));
        Check.Equal(3u, id);
        byte[] operation = [.. good];
        operation[6] = 9;
        Check.Equal(ReplyStatus.BadRequest, Protocol.DecodeRequest(Body(operation), out _, out _, out _));

        var random = new Random(1);
        for (int i = 0; i < 200_000; i++)
        {
            byte[] bad = [.. good];
            for (int n = random.Next(1, 5); n > 0; n--)
            {
                bad[random.Next(4, bad.Length)] = (byte)random.Next(256);
            }

            ReplyStatus status = Protocol.DecodeRequest(bad.AsSpan(4, random.Next(bad.Length - 3)), out _, out Operation asked, out string[] folders);
            Check.Equal(status == ReplyStatus.Ok, asked != Operation.None);
            Check.True(asked switch
            {
                Operation.None or Operation.GetStatus => folders.Length == 0,
                Operation.GetFolderSizes => folders.Length > 0 && folders.Sum(f => 2 + (2 * f.Length)) <= bad.Length,
                _ => folders.Length is > 0 and <= 26 && folders.All(f => f is [>= 'A' and <= 'Z', ':', '\\']), // Drives.
            });
        }
    }

    private static void DamagedRepliesAreRefused()
    {
        byte[] good = Protocol.EncodeReply(3, ReplyStatus.Ok, [new(FolderStatus.Ready, 5), new(FolderStatus.Pending, 0)]);
        var random = new Random(2);
        for (int i = 0; i < 200_000; i++)
        {
            byte[] bad = [.. good];
            for (int n = random.Next(1, 5); n > 0; n--)
            {
                bad[random.Next(4, bad.Length)] = (byte)random.Next(256);
            }

            try
            {
                Reply reply = Protocol.DecodeReply(bad.AsSpan(4, random.Next(bad.Length - 3)));
                Check.True(reply.Folders.All(f => f.Bytes >= 0 && (f.Bytes == 0 || f.Status == FolderStatus.Ready) && Enum.IsDefined(f.Status) && f.Status != FolderStatus.None));
            }
            catch (InvalidDataException)
            {
            }
        }
    }

    private static void LengthsAreCheckedBeforeReading()
    {
        static byte[]? Read(byte[] bytes) => Protocol.ReadMessageAsync(new MemoryStream(bytes), CancellationToken.None).GetAwaiter().GetResult();
        Check.True(Read([]) is null);
        Check.Throws<InvalidDataException>(() => Read([0xFF, 0xFF, 0xFF, 0xFF]));
        Check.Throws<InvalidDataException>(() => Read([1, 0, 1, 0])); // 64 KiB and one byte.
        Check.Throws<InvalidDataException>(() => Read([7, 0, 0, 0, 1, 2, 3, 4, 5, 6, 7]));
        Check.Throws<EndOfStreamException>(() => Read([9, 0]));
        Check.Throws<EndOfStreamException>(() => Read([9, 0, 0, 0, 1]));
    }
}
