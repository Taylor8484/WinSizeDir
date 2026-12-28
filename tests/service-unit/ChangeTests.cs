// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FolderSize.Ipc;
using FolderSize.Tests.Shared;

namespace FolderSize.Service.Tests;

/// <summary>Waiting for changes (ADR-012): the limited rate, and the operation over a real pipe.</summary>
internal static class ChangeTests
{
    private static readonly TimeSpan Second = TimeSpan.FromSeconds(1);

    public static IEnumerable<(string, Action)> All(bool withTestUser)
    {
        yield return (nameof(SignalsAreLimitedPerDrive), SignalsAreLimitedPerDrive);
        yield return (nameof(WhoWaitsLearnsWhenAChangeIsDue), WhoWaitsLearnsWhenAChangeIsDue);
        yield return (nameof(WaitEndsWithAChange), PipeTests.Elevated(WaitEndsWithAChange));
        yield return (nameof(ConstantChangesGiveFewSignals), PipeTests.Elevated(ConstantChangesGiveFewSignals));
        yield return (nameof(WaitsAreCountedApart), PipeTests.Elevated(WaitsAreCountedApart));
        yield return (nameof(LostAndRudeWaitersAreDropped), PipeTests.Elevated(LostAndRudeWaitersAreDropped));
        yield return (nameof(WaitingCostsNothing), PipeTests.Elevated(WaitingCostsNothing));
        yield return (nameof(OnlyThoseWhoGetSizesGetSignals), SecondUserTests.WithTwoUsers(withTestUser, OnlyThoseWhoGetSizesGetSignals));
    }

    private static string Since(DriveChanges changes, long[] seen, string drives, out TimeSpan? due) => string.Concat(changes.Since([.. drives], seen, out _, out due));

    private static void SignalsAreLimitedPerDrive()
    {
        TimeSpan now = 100 * Second;
        var changes = new DriveChanges(10 * Second, () => now);
        long[] seen = DriveChanges.NothingSeen();
        Check.Equal("CT", Since(changes, seen, "CT", out _)); // Told nothing before.
        Check.Equal(string.Empty, Since(changes, seen, "CT", out TimeSpan? due));
        Check.True(due is null);

        changes.Report('T');
        Check.Equal("T", Since(changes, seen, "CT", out _)); // The first at once,
        now += 3 * Second;
        changes.Report('T');
        changes.Report('T');
        Check.Equal(string.Empty, Since(changes, seen, "CT", out due)); // the next only when it is due,
        Check.Equal(7 * Second, due!.Value);

        long[] other = DriveChanges.NothingSeen(); // also for someone who connects again.
        Check.Equal("T", Since(changes, other, "T", out _));
        Check.Equal(string.Empty, Since(changes, other, "T", out _));

        changes.Report('C'); // Another drive has a limit of its own.
        Check.Equal("C", Since(changes, seen, "CT", out _));
        now += 7 * Second;
        Check.Equal("T", Since(changes, seen, "CT", out _)); // One signal for both changes.
        Check.Equal("T", Since(changes, other, "T", out _)); // Everybody gets it.
        now += 100 * Second;
        Check.Equal(string.Empty, Since(changes, seen, "CT", out due));
        Check.True(due is null);
        changes.Report('A');
        changes.Report('Z');
        Check.Equal("AZ", Since(changes, seen, "ACTZ", out _));
    }

    private static void WhoWaitsLearnsWhenAChangeIsDue()
    {
        TimeSpan now = 100 * Second;
        var changes = new DriveChanges(10 * Second, () => now);
        long[] seen = DriveChanges.NothingSeen();
        changes.Report('T');
        _ = changes.Since(['T'], seen, out Task signal, out _);
        now += 4 * Second;
        changes.Report('T'); // Too soon, but whoever waits must not sleep past the time it is due.
        signal.WaitAsync(20 * Second).GetAwaiter().GetResult();
        Check.Equal(0, changes.Since(['T'], seen, out signal, out TimeSpan? due).Count);
        Check.Equal(6 * Second, due!.Value);
        changes.Report('T');
        Check.True(!signal.IsCompleted); // No further news until then.
    }

    private static ChangeReply Wait(FolderSizeClient client, string drives) => Fixture.Wait(client.WaitForChangeAsync([.. drives], CancellationToken.None));

    private static void Close(params FolderSizeClient[] clients)
    {
        foreach (FolderSizeClient client in clients)
        {
            client.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    private static Fixture New(PipeServerOptions? limits = null)
    {
        var f = new Fixture(limits);
        f.Totals.Volumes = [new('C', VolumeStatus.Ready, 0), new('T', VolumeStatus.Ready, 0)];
        return f;
    }

    private static void WaitEndsWithAChange()
    {
        using Fixture f = New(new PipeServerOptions { WaitLimit = 2 * Second });
        FolderSizeClient client = f.Connect();
        Check.Equal(ReplyStatus.NotIndexed, Wait(client, "XY").Status);
        Check.True(Wait(client, "TXC").Drives.SequenceEqual(['C', 'T'])); // The first wait names every indexed drive.
        var clock = Stopwatch.StartNew();
        ChangeReply none = Wait(client, "TC");
        Check.True(none.Status == ReplyStatus.Ok && none.Drives.Count == 0 && clock.Elapsed > TimeSpan.FromSeconds(1.8), clock.Elapsed.ToString());

        Task<ChangeReply> waiting = client.WaitForChangeAsync(['T'], CancellationToken.None);
        f.Totals.Changes.Report('C'); // Not asked about.
        Thread.Sleep(300);
        Check.True(!waiting.IsCompleted);
        clock.Restart();
        f.Totals.Changes.Report('T');
        Check.True(Fixture.Wait(waiting).Drives.SequenceEqual(['T']));
        Check.True(clock.Elapsed < TimeSpan.FromSeconds(0.9), clock.Elapsed.ToString()); // At once, not at the limit.

        f.Totals.Changes.Report('T'); // Between two waits: not lost.
        Check.True(Wait(client, "T").Drives.SequenceEqual(['T']));
        Check.True(Wait(client, "C").Drives.SequenceEqual(['C']));
        string a = f.Folder("a", 5);
        Check.Equal(5L, Fixture.Wait(client.GetFolderSizesAsync([a], CancellationToken.None)).Folders[0].Bytes); // The connection still answers.
        waiting = client.WaitForChangeAsync(['T'], CancellationToken.None);
        Check.True(!waiting.IsCompleted);

        // The service stops at once although someone waits.
        clock.Restart();
        f.Dispose();
        Check.True(clock.Elapsed < TimeSpan.FromSeconds(1.5), clock.Elapsed.ToString());
        Check.Throws<IOException>(() => Fixture.Wait(waiting));
        Close(client);
    }

    private static void ConstantChangesGiveFewSignals()
    {
        using Fixture f = New();
        using var stop = new CancellationTokenSource();
        var changing = Task.Factory.StartNew(
            () =>
            {
                while (!stop.IsCancellationRequested)
                {
                    f.Totals.Changes.Report('T');
                    Thread.Sleep(5);
                }
            },
            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        FolderSizeClient client = f.Connect();
        _ = Wait(client, "T");
        int signals = 0;
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < 5 * Second)
        {
            signals += Wait(client, "T").Drives.Count;
        }

        stop.Cancel();
        changing.Wait();
        Close(client);
        Check.True(signals is >= 4 and <= 6, $"{signals} signals"); // The tests' limit is one a second.
    }

    private static void WaitsAreCountedApart()
    {
        using Fixture f = New(new PipeServerOptions { MaxConnectionsPerUser = 1, MaxWaitsPerUser = 2 });
        string a = f.Folder("a", 5);
        FolderSizeClient first = f.Connect();
        _ = Wait(first, "T");
        FolderSizeClient second = f.Connect(); // The first no longer counts as an ordinary connection.
        _ = Wait(second, "T");
        Task<ChangeReply>[] waiting = [first.WaitForChangeAsync(['T'], CancellationToken.None), second.WaitForChangeAsync(['T'], CancellationToken.None)];
        FolderSizeClient third = f.Connect();
        Check.Equal(ReplyStatus.Busy, Wait(third, "T").Status);
        Close(third);
        PipeTests.Until(() => Answered(f, a)); // Sizes are still given, once the third is gone.
        f.Totals.Changes.Report('T');
        Check.True(waiting.All(w => Fixture.Wait(w).Drives.Count == 1));
        Close(first, second);
    }

    private static bool Answered(Fixture f, string folder)
    {
        try
        {
            return f.Ask(folder).Folders[0].Bytes == 5;
        }
        catch (IOException)
        {
            return false;
        }
    }

    private static void LostAndRudeWaitersAreDropped()
    {
        using Fixture f = New(new PipeServerOptions { MaxWaitsPerUser = 1 });
        FolderSizeClient lost = f.Connect();
        _ = Wait(lost, "T");
        Task<ChangeReply> waiting = lost.WaitForChangeAsync(['T'], CancellationToken.None);
        Close(lost);
        Check.True(((Task)waiting).ContinueWith(t => t.IsFaulted || t.IsCanceled, TaskScheduler.Default).GetAwaiter().GetResult());
        bool Free()
        {
            FolderSizeClient next = f.Connect();
            bool free = Wait(next, "T").Status == ReplyStatus.Ok;
            Close(next);
            return free;
        }

        PipeTests.Until(Free, seconds: 5); // Long before the wait would have ended.

        // Sends a second request without waiting for the reply to the first.
        PipeTests.Until(() =>
        {
            using var rude = new NamedPipeClientStream(".", f.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous, System.Security.Principal.TokenImpersonationLevel.Impersonation);
            rude.Connect(5000);
            rude.Write(Protocol.EncodeWaitRequest(1, ['T']));
            ChangeReply reply = Protocol.DecodeWaitReply(Fixture.Wait(Protocol.ReadMessageAsync(rude, CancellationToken.None)), out _);
            if (reply.Status == ReplyStatus.Busy)
            {
                return false; // The one before has not been noticed to be gone.
            }

            rude.Write(Protocol.EncodeWaitRequest(2, ['T']));
            Thread.Sleep(200);
            rude.Write(Protocol.EncodeWaitRequest(3, ['T']));
            return PipeTests.IsClosed(rude);
        });
        PipeTests.Until(Free, seconds: 5);
    }

    private static void WaitingCostsNothing()
    {
        using Fixture f = New();
        FolderSizeClient[] clients = [f.Connect(), f.Connect(), f.Connect(), f.Connect()];
        foreach (FolderSizeClient client in clients)
        {
            _ = Wait(client, "CT");
        }

        Task[] waiting = [.. clients.Select(c => c.WaitForChangeAsync(['C', 'T'], CancellationToken.None))];
        Thread.Sleep(500);
        using var me = Process.GetCurrentProcess();
        TimeSpan before = me.TotalProcessorTime;
        Thread.Sleep(12_000); // Longer than the time after which the setting is read again.
        me.Refresh();
        TimeSpan used = me.TotalProcessorTime - before;
        Console.WriteLine($"    note: four clients waiting for 12 s used {used.TotalMilliseconds:F0} ms of processor time");
        Check.True(waiting.All(w => !w.IsCompleted));
        Check.True(used < TimeSpan.FromMilliseconds(120), used.ToString()); // 1% of one processor.
        f.Totals.Changes.Report('T');
        Task.WaitAll(waiting, 20 * Second);
        Close(clients);
    }

    private static void OnlyThoseWhoGetSizesGetSignals()
    {
        using Fixture f = New(new PipeServerOptions { SettingInterval = Second });
        FolderSizeClient[] users = [SecondUserTests.As(SecondUserTests.Interactive, f.Connect), SecondUserTests.AsOther(f.Connect)];
        Check.True(users.All(u => Wait(u, "T").Status == ReplyStatus.NotPermitted));
        FolderSizeClient administrator = f.Connect();
        Check.Equal(ReplyStatus.Ok, Wait(administrator, "T").Status);

        f.ShowToEveryone = true;
        Check.True(users.All(u => Wait(u, "T").Drives.SequenceEqual(['T'])));

        // The first user takes every wait they may have; the second and the administrator are not affected.
        var more = new List<FolderSizeClient>();
        for (int i = 1; i < new PipeServerOptions().MaxWaitsPerUser; i++)
        {
            more.Add(SecondUserTests.As(SecondUserTests.Interactive, f.Connect));
            Check.Equal(ReplyStatus.Ok, Wait(more[^1], "T").Status);
        }

        FolderSizeClient refused = SecondUserTests.As(SecondUserTests.Interactive, f.Connect);
        Check.Equal(ReplyStatus.Busy, Wait(refused, "T").Status);
        Close(refused);
        FolderSizeClient[] everyone = [.. users, .. more, administrator];
        Task<ChangeReply>[] waiting = [.. everyone.Select(u => u.WaitForChangeAsync(['T'], CancellationToken.None))];
        f.Totals.Changes.Report('T');
        Check.True(waiting.All(w => Fixture.Wait(w).Drives.SequenceEqual(['T'])));

        // Turned off during a wait: it ends without a change, and one that follows is not told.
        waiting = [.. everyone.Select(u => u.WaitForChangeAsync(['T'], CancellationToken.None))];
        Thread.Sleep(200);
        Check.True(waiting.All(w => !w.IsCompleted));
        var clock = Stopwatch.StartNew();
        f.ShowToEveryone = false;
        Check.True(waiting[..^1].All(w => Fixture.Wait(w).Status == ReplyStatus.NotPermitted));
        Check.True(clock.Elapsed < 3 * Second, clock.Elapsed.ToString());
        f.Totals.Changes.Report('T');
        Check.Equal(ReplyStatus.Ok, Fixture.Wait(waiting[^1]).Status);
        Check.Equal(ReplyStatus.NotPermitted, Wait(users[0], "T").Status);
        Close(everyone);
    }
}
