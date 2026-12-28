// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Security;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using FolderSize.Ipc;
using FolderSize.Tests.Shared;
using Microsoft.Win32.SafeHandles;

namespace FolderSize.Service.Tests;

/// <summary>Made-up totals, registered per folder.</summary>
internal sealed class FakeTotals : IFolderTotals
{
    private readonly ConcurrentDictionary<FolderIdentity, FolderAnswer> _folders = new();

    public void Add(string path, long bytes)
    {
        using SafeFileHandle handle = Folders.Open(Folders.Accept(path)!)!;
        _folders[Folders.Identify(handle)!.Value] = new FolderAnswer(FolderStatus.Ready, bytes);
    }

    public IReadOnlyList<VolumeReport> Volumes { get; set; } = [];

    public IReadOnlyList<VolumeReport> Report() => Volumes;

    public FolderAnswer Find(FolderIdentity folder) => _folders.GetValueOrDefault(folder, new FolderAnswer(FolderStatus.NotAvailable, 0));
}

/// <summary>A running server with a random pipe name and a directory to ask about.</summary>
internal sealed class Fixture : IDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private readonly PipeServer _server;
    private readonly Task _run;

    public Fixture(PipeServerOptions? limits = null)
    {
        Root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "foldersize-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Root);
        limits ??= new PipeServerOptions();
        _server = new PipeServer(Totals, () => ShowToEveryone, new PipeServerOptions
        {
            PipeName = PipeName,
            MaxConnections = limits.MaxConnections,
            MaxConnectionsPerUser = limits.MaxConnectionsPerUser,
            MessageTimeout = limits.MessageTimeout,
            IdleTimeout = limits.IdleTimeout,
            RequestBudget = limits.RequestBudget,
            MaxLookupsPerUser = limits.MaxLookupsPerUser,
            OpenFolder = limits.OpenFolder,
        });
        _server.ConnectionFailed += (_, e) => Errors.Enqueue(e);
        _run = _server.RunAsync(_stop.Token);
    }

    public string PipeName { get; } = "foldersize-test-" + Guid.NewGuid().ToString("N");

    public string Root { get; }

    public FakeTotals Totals { get; } = new();

    public ConcurrentQueue<Exception> Errors { get; } = new();

    public bool ShowToEveryone { get; set; }

    public static T Wait<T>(Task<T> task) => task.WaitAsync(TimeSpan.FromSeconds(20)).GetAwaiter().GetResult();

    public FolderSizeClient Connect() => FolderSizeClient.Connect(TimeSpan.FromSeconds(5), PipeName);

    public Reply Ask(params string[] folders)
    {
        FolderSizeClient client = Connect();
        try
        {
            return Wait(client.GetFolderSizesAsync(folders, CancellationToken.None));
        }
        finally
        {
            client.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    public string Folder(string name, long bytes)
    {
        string path = Path.Combine(Root, name);
        Directory.CreateDirectory(path);
        Totals.Add(path, bytes);
        return path;
    }

    public void Dispose()
    {
        _stop.Cancel();
        _run.WaitAsync(TimeSpan.FromSeconds(20)).GetAwaiter().GetResult();
        _server.DisposeAsync().AsTask().GetAwaiter().GetResult();
        _stop.Dispose();
        Directory.Delete(Root, recursive: true);
        Check.True(Errors.IsEmpty, string.Join("; ", Errors.Select(e => e.ToString())));
    }
}

/// <summary>The server and client over a real pipe, as one elevated user.</summary>
internal static class PipeTests
{
    public static IEnumerable<(string, Action)> All()
    {
        yield return (nameof(AnswersInOrder), Elevated(AnswersInOrder));
        yield return (nameof(AllReasonsForNoAnswerLookTheSame), Elevated(AllReasonsForNoAnswerLookTheSame));
        yield return (nameof(TakenNameIsReported), Elevated(TakenNameIsReported));
        yield return (nameof(NameIsNeverFreeWhileRunning), Elevated(NameIsNeverFreeWhileRunning));
        yield return (nameof(ClientSendsNothingToAnotherOwner), Elevated(ClientSendsNothingToAnotherOwner));
        yield return (nameof(BadMessagesGetOneReplyAndClose), Elevated(BadMessagesGetOneReplyAndClose));
        yield return (nameof(ConnectionsPerUserAreLimited), Elevated(ConnectionsPerUserAreLimited));
        yield return (nameof(SilentAndUnreadConnectionsEnd), Elevated(SilentAndUnreadConnectionsEnd));
        yield return (nameof(StuckFolderIsCancelled), Elevated(StuckFolderIsCancelled));
        yield return (nameof(StuckLookupsAreLimited), Elevated(StuckLookupsAreLimited));
        yield return (nameof(IdentityOnlyClientsAreRefused), Elevated(IdentityOnlyClientsAreRefused));
        yield return (nameof(ManyClientsAtOnce), Elevated(ManyClientsAtOnce));
    }

    public static Action Elevated(Action body) => () =>
    {
        if (!OperatingSystem.IsWindows() || !Environment.IsPrivilegedProcess)
        {
            Console.WriteLine("    note: NOT CHECKED, needs an elevated process on Windows");
            return;
        }

        body();
    };

    // A client that checks nothing, for sending what the real one never would.
    private static NamedPipeClientStream Raw(Fixture f, TokenImpersonationLevel level = TokenImpersonationLevel.Impersonation)
    {
        var pipe = new NamedPipeClientStream(".", f.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous, level);
        pipe.Connect(5000);
        return pipe;
    }

    private static bool IsClosed(PipeStream pipe)
    {
        try
        {
            return Fixture.Wait(pipe.ReadAsync(new byte[1]).AsTask()) == 0;
        }
        catch (IOException)
        {
            return true;
        }
    }

    private static void AnswersInOrder()
    {
        using var f = new Fixture();
        string a = f.Folder("a", 100);
        string b = f.Folder("b", 5_000_000_000);
        Reply reply = f.Ask(b, a, a + "\\", a.ToUpperInvariant());
        Check.Equal(ReplyStatus.Ok, reply.Status);
        Check.True(reply.Folders.Select(x => x.Bytes).SequenceEqual([5_000_000_000L, 100, 100, 100]));
        Check.True(reply.Folders.All(x => x.Status == FolderStatus.Ready));
    }

    private static void AllReasonsForNoAnswerLookTheSame()
    {
        using var f = new Fixture();
        string target = f.Folder("target", 7);
        string file = Path.Combine(f.Root, "file");
        File.WriteAllText(file, "x");
        string link = Path.Combine(f.Root, "link");
        Directory.CreateSymbolicLink(link, target);
        string unindexed = Path.Combine(f.Root, "unindexed");
        Directory.CreateDirectory(unindexed);
        Reply reply = f.Ask(Path.Combine(f.Root, "missing"), file, link, unindexed, @"\\localhost\c$", @"\\.\C:\", target + ":s", target);
        Check.True(reply.Folders.Take(7).All(x => x == new FolderAnswer(FolderStatus.NotAvailable, 0)));
        Check.Equal(7L, reply.Folders[7].Bytes);
    }

    private static void TakenNameIsReported()
    {
        string name = "foldersize-test-" + Guid.NewGuid().ToString("N");
        using var squatter = new NamedPipeServerStream(name, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances);
        Check.Throws<UnauthorizedAccessException>(() => _ = new PipeServer(new FakeTotals(), () => false, new PipeServerOptions { PipeName = name }));
    }

    private static void NameIsNeverFreeWhileRunning()
    {
        using var f = new Fixture();
        string a = f.Folder("a", 1);
        using var stop = new CancellationTokenSource();
        int taken = 0;
        var thief = Task.Run(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    using var pipe = new NamedPipeServerStream(f.PipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte, PipeOptions.FirstPipeInstance);
                    taken++;
                }
                catch (UnauthorizedAccessException)
                {
                }
                catch (IOException)
                {
                }
            }
        });
        for (int i = 0; i < 200; i++)
        {
            Check.Equal(1L, f.Ask(a).Folders[0].Bytes);
        }

        stop.Cancel();
        thief.Wait();
        Check.Equal(0, taken);
    }

    private static void ClientSendsNothingToAnotherOwner() =>
        WithFalseService(name => Check.Throws<SecurityException>(() => FolderSizeClient.Connect(TimeSpan.FromSeconds(5), name)));

    /// <summary>Runs a client against a pipe that is not the service's, and checks that it sends nothing.</summary>
    public static void WithFalseService(Action<string> client)
    {
        // What an ordinary user could create: a pipe that they own.
        string name = "foldersize-test-" + Guid.NewGuid().ToString("N");
        using var me = WindowsIdentity.GetCurrent();
        if (me.IsSystem)
        {
            Console.WriteLine("    note: NOT CHECKED, running as SYSTEM");
            return;
        }

        var security = new PipeSecurity();
        security.SetOwner(me.User!);
        security.AddAccessRule(new PipeAccessRule(me.User!, PipeAccessRights.FullControl, AccessControlType.Allow));
        using NamedPipeServerStream fake = NamedPipeServerStreamAcl.Create(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, 0, security);
        Task accept = fake.WaitForConnectionAsync();
        client(name);
        accept.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        Check.True(IsClosed(fake)); // Closed without a byte.
    }

    private static void BadMessagesGetOneReplyAndClose()
    {
        using var f = new Fixture();
        foreach ((int offset, byte value, ReplyStatus expected) in new[] { (4, (byte)9, ReplyStatus.WrongVersion), (6, (byte)9, ReplyStatus.BadRequest), (12, (byte)2, ReplyStatus.BadRequest) })
        {
            using NamedPipeClientStream pipe = Raw(f);
            byte[] message = Protocol.EncodeRequest(42, [@"C:\"]);
            message[offset] = value;
            pipe.Write(message);
            Reply reply = Protocol.DecodeReply(Fixture.Wait(Protocol.ReadMessageAsync(pipe, CancellationToken.None)));
            Check.Equal(expected, reply.Status);
            Check.Equal(42u, reply.Id);
            Check.True(IsClosed(pipe));
        }

        using NamedPipeClientStream huge = Raw(f);
        huge.Write([0xFF, 0xFF, 0xFF, 0x7F]);
        Check.True(IsClosed(huge));
        Check.Equal(ReplyStatus.Ok, f.Ask(@"C:\").Status); // Still serving.
    }

    private static void ConnectionsPerUserAreLimited()
    {
        using var f = new Fixture(new PipeServerOptions { MaxConnectionsPerUser = 3 });
        string a = f.Folder("a", 1);
        NamedPipeClientStream[] held = [Raw(f), Raw(f), Raw(f)];
        using (NamedPipeClientStream extra = Raw(f))
        {
            Check.True(IsClosed(extra));
        }

        foreach (NamedPipeClientStream pipe in held)
        {
            pipe.Dispose();
        }

        // Released once the server has noticed.
        for (int i = 0; ; i++)
        {
            try
            {
                Check.Equal(1L, f.Ask(a).Folders[0].Bytes);
                break;
            }
            catch (IOException) when (i < 50)
            {
                Thread.Sleep(100);
            }
        }
    }

    private static void SilentAndUnreadConnectionsEnd()
    {
        using var f = new Fixture(new PipeServerOptions { MessageTimeout = TimeSpan.FromMilliseconds(500), IdleTimeout = TimeSpan.FromMilliseconds(500) });
        string a = f.Folder("a", 1);
        using NamedPipeClientStream silent = Raw(f);
        Check.True(IsClosed(silent));

        using NamedPipeClientStream half = Raw(f);
        half.Write(Protocol.EncodeRequest(1, [a]).AsSpan(0, 9));
        Check.True(IsClosed(half));

        // Never reads: the replies fill the pipe, and the server gives up instead of waiting.
        using NamedPipeClientStream unread = Raw(f);
        byte[] request = Protocol.EncodeRequest(1, [.. Enumerable.Repeat(a, Protocol.MaxFolders)]);
        bool ended = false;
        try
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            for (int i = 0; i < 1000; i++)
            {
                unread.WriteAsync(request, limit.Token).AsTask().GetAwaiter().GetResult();
            }
        }
        catch (IOException)
        {
            ended = true;
        }

        Check.True(ended);
    }

    // The folder is held the way any user can hold one, so the open really waits in Windows.
    private static void StuckFolderIsCancelled()
    {
        using var f = new Fixture(new PipeServerOptions { RequestBudget = TimeSpan.FromMilliseconds(300), MaxLookupsPerUser = 1 });
        string a = f.Folder("a", 1);
        string stuck = f.Folder("stuck", 2);
        using (new HeldFolder(stuck))
        {
            for (int i = 0; i < 3; i++)
            {
                var clock = System.Diagnostics.Stopwatch.StartNew();
                Reply reply = f.Ask(a, stuck, a);
                Check.True(reply.Folders.SequenceEqual([new(FolderStatus.Ready, 1), new(FolderStatus.Busy, 0), new(FolderStatus.Busy, 0)]));
                Check.True(clock.Elapsed > TimeSpan.FromMilliseconds(250) && clock.Elapsed < TimeSpan.FromSeconds(3), clock.Elapsed.ToString());

                // Only one lookup is allowed, so an answer means the stuck one has really ended.
                Until(() => f.Ask(a).Folders[0] == new FolderAnswer(FolderStatus.Ready, 1));
            }
        }

        Check.Equal(2L, f.Ask(stuck).Folders[0].Bytes);
    }

    // An open that cannot be cancelled, as a faulty driver could cause.
    private static void StuckLookupsAreLimited()
    {
        using var release = new ManualResetEventSlim();
        using var f = new Fixture(new PipeServerOptions
        {
            RequestBudget = TimeSpan.FromMilliseconds(200),
            MaxLookupsPerUser = 2,
            OpenFolder = path =>
            {
                if (path.EndsWith("stuck", StringComparison.Ordinal))
                {
                    release.Wait();
                }

                return Folders.Open(path);
            },
        });
        string a = f.Folder("a", 1);
        string stuck = f.Folder("stuck", 2);
        Check.Equal(FolderStatus.Busy, f.Ask(stuck).Folders[0].Status);
        Check.Equal(1L, f.Ask(a).Folders[0].Bytes); // One is left.
        Check.Equal(FolderStatus.Busy, f.Ask(stuck).Folders[0].Status);
        Check.Equal(FolderStatus.Busy, f.Ask(a).Folders[0].Status);
        release.Set();
        Until(() => f.Ask(a).Folders[0].Status == FolderStatus.Ready);
        Check.Equal(2L, f.Ask(stuck).Folders[0].Bytes);
    }

    public static void Until(Func<bool> condition, int seconds = 20)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            Check.True(clock.Elapsed < TimeSpan.FromSeconds(seconds), "It did not happen in time.");
            Thread.Sleep(50);
        }
    }

    private static void IdentityOnlyClientsAreRefused()
    {
        using var f = new Fixture();
        using NamedPipeClientStream pipe = Raw(f, TokenImpersonationLevel.Identification);
        pipe.Write(Protocol.EncodeRequest(1, [f.Folder("a", 1)]));
        Check.Equal(ReplyStatus.NotPermitted, Protocol.DecodeReply(Fixture.Wait(Protocol.ReadMessageAsync(pipe, CancellationToken.None))).Status);
    }

    private static void ManyClientsAtOnce()
    {
        // As many as one user may have must never see Busy, and then more with higher limits.
        var defaults = new PipeServerOptions();
        Check.Equal(defaults.MaxConnectionsPerUser, defaults.MaxLookupsPerUser);
        ManyClients(defaults.MaxConnectionsPerUser, defaults);
        var more = new PipeServerOptions { MaxConnectionsPerUser = 40, MaxLookupsPerUser = 40 };
        ManyClients(20, more);

        // The service shares this process's thread pool, so it must also manage with a small one.
        ThreadPool.GetMinThreads(out int least, out int leastCompletion);
        ThreadPool.GetMaxThreads(out int most, out int mostCompletion);
        int few = Environment.ProcessorCount; // The smallest maximum .NET accepts.
        Check.True(ThreadPool.SetMinThreads(1, 1) && ThreadPool.SetMaxThreads(few, few));
        try
        {
            // DIAGNOSIS
            foreach (bool onPool in new[] { true, false })
            {
                int rounds = 0;
                int failures = 0;
                string first = "none";
                var clock = System.Diagnostics.Stopwatch.StartNew();
                while (clock.Elapsed < TimeSpan.FromSeconds(20) && failures < 3)
                {
                    using var f = new Fixture(more);
                    string folder = f.Folder("a", 1);
                    string during = "not stalled";
                    using var end = new ManualResetEventSlim();
                    var watch = new Thread(() =>
                    {
                        if (!end.Wait(TimeSpan.FromSeconds(3)))
                        {
                            during = $"after 3 s: {ThreadPool.ThreadCount} pool threads, {ThreadPool.PendingWorkItemCount} work items waiting";
                        }
                    });
                    watch.Start();
                    try
                    {
                        rounds++;
                        Task.WaitAll([.. Enumerable.Range(0, 20).Select(i => Task.Run(async () =>
                        {
                            FolderSizeClient client = onPool ? f.Connect() : await Task.Factory.StartNew(f.Connect, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).ConfigureAwait(false);
                            await using (client.ConfigureAwait(false))
                            {
                                _ = await client.GetFolderSizesAsync([folder], CancellationToken.None).ConfigureAwait(false);
                            }
                        }))]);
                    }
                    catch (AggregateException e)
                    {
                        failures++;
                        end.Set();
                        watch.Join();
                        first = $"{e.InnerExceptions.Count} clients, {e.InnerExceptions[0].Message}; {during}; asked again: {f.Ask(folder).Folders[0].Status}";
                    }

                    end.Set();
                    watch.Join();
                }

                Console.WriteLine($"    note: DIAGNOSIS on pool {onPool}: {failures} of {rounds} rounds failed; last: {first}");
            }

            // END
            ManyClients(20, more);
        }
        finally
        {
            Check.True(ThreadPool.SetMaxThreads(most, mostCompletion) && ThreadPool.SetMinThreads(least, leastCompletion));
        }
    }

    private static void ManyClients(int clients, PipeServerOptions limits)
    {
        using var f = new Fixture(limits);
        string[] folders = [.. Enumerable.Range(0, 20).Select(i => f.Folder("f" + i.ToString(CultureInfo.InvariantCulture), i + 1))];
        Task.WaitAll([.. Enumerable.Range(0, clients).Select(i => Task.Run(async () =>
        {
            // Connecting blocks. On the pool, enough clients would leave the service no thread to
            // accept them with; real clients are other processes.
            FolderSizeClient client = await Task.Factory.StartNew(f.Connect, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).ConfigureAwait(false);
            await using (client.ConfigureAwait(false))
            {
                for (int n = 0; n < 50; n++)
                {
                    Reply reply = await client.GetFolderSizesAsync([folders[i], folders[(i + n) % 20]], CancellationToken.None).ConfigureAwait(false);
                    Check.Equal(i + 1L, reply.Folders[0].Bytes);
                    Check.Equal(((i + n) % 20) + 1L, reply.Folders[1].Bytes);
                }
            }
        }))], TimeSpan.FromSeconds(60));
    }
}
