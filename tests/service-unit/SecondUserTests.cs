// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using FolderSize.Ipc;
using FolderSize.Storage;
using FolderSize.Tests.Shared;
using Microsoft.Win32.SafeHandles;

namespace FolderSize.Service.Tests;

/// <summary>
/// The rules between users (ADR-008), with real ordinary accounts that exist only while these
/// run, and with altered copies of this process's own token.
/// </summary>
internal static partial class SecondUserTests
{
    private const string UserName = "foldersize-test";
    private const string OtherUserName = "foldersize-test-2";
    internal const int Interactive = 2;
    private const int Network = 3;

    private static string? _password;

    public static IEnumerable<(string, Action)> All(bool withTestUser)
    {
        yield return (nameof(UnelevatedAdministratorIsRecognised), PipeTests.Elevated(UnelevatedAdministratorIsRecognised));
        yield return (nameof(UnelevatedAdministratorCannotCommand), PipeTests.Elevated(UnelevatedAdministratorCannotCommand));
        yield return (nameof(LowIntegrityIsSandboxed), PipeTests.Elevated(LowIntegrityIsSandboxed));
        yield return (nameof(SettingDecidesForOrdinaryUser), WithUser(withTestUser, SettingDecidesForOrdinaryUser));
        yield return (nameof(OrdinaryUserCannotCommand), WithUser(withTestUser, OrdinaryUserCannotCommand));
        yield return (nameof(StatusTellsOrdinaryUsersOnlyStates), WithUser(withTestUser, StatusTellsOrdinaryUsersOnlyStates));
        yield return (nameof(FolderCheckUsesCallersRights), WithUser(withTestUser, FolderCheckUsesCallersRights));
        yield return (nameof(StuckUserDoesNotStopOthers), WithTwoUsers(withTestUser, StuckUserDoesNotStopOthers));
        yield return (nameof(FloodFromAnotherSessionDoesNotStopOthers), WithTwoUsers(withTestUser, FloodFromAnotherSessionDoesNotStopOthers));
        yield return (nameof(EachUserSeesOnlyTheirOwn), WithTwoUsers(withTestUser, EachUserSeesOnlyTheirOwn));
        yield return (nameof(UsersAreNotMixedUp), WithTwoUsers(withTestUser, UsersAreNotMixedUp));
        yield return (nameof(ConnectionKeepsItsUser), WithTwoUsers(withTestUser, ConnectionKeepsItsUser));
        yield return (nameof(AnonymousIsKeptOut), PipeTests.Elevated(AnonymousIsKeptOut));
        yield return (nameof(AppContainerIsKeptOut), WithUser(withTestUser, AppContainerIsKeptOut));
        yield return (nameof(SwappedFolderGivesNothingAway), WithUser(withTestUser, SwappedFolderGivesNothingAway));
        yield return (nameof(RedirectedDrivesGiveNothingAway), WithUser(withTestUser, RedirectedDrivesGiveNothingAway));
        yield return (nameof(OrdinaryUserCannotJoinAsServer), WithUser(withTestUser, OrdinaryUserCannotJoinAsServer));
        yield return (nameof(NetworkSignInIsKeptOut), WithUser(withTestUser, NetworkSignInIsKeptOut));
        yield return (nameof(ProtectedDirectoryIsClosedToOrdinaryUser), WithUser(withTestUser, ProtectedDirectoryIsClosedToOrdinaryUser));
    }

    internal static Action WithUser(bool allowed, Action body) => PipeTests.Elevated(() =>
    {
        if (!allowed)
        {
            Console.WriteLine("    note: NOT CHECKED, creates a local account; use --with-test-user on a throwaway machine");
            return;
        }

        _password = "Aa1!" + RandomNumberGenerator.GetHexString(10); // Above 14 characters "net user" stops to ask.
        Net("user", UserName, _password, "/add");
        try
        {
            body();
        }
        finally
        {
            Net("user", UserName, "/delete");
        }
    });

    // Both accounts have the same password; each exists only while the body runs.
    internal static Action WithTwoUsers(bool allowed, Action body) => WithUser(allowed, () =>
    {
        Net("user", OtherUserName, _password!, "/add");
        try
        {
            body();
        }
        finally
        {
            Net("user", OtherUserName, "/delete");
        }
    });

    private static void Net(params string[] arguments)
    {
        var start = new ProcessStartInfo("net.exe", arguments) { RedirectStandardError = true };
        using Process process = Process.Start(start)!;
        string error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Check.True(process.ExitCode == 0, error);
    }

    internal static T As<T>(int logonType, Func<T> body) => As(UserName, logonType, body);

    internal static T AsOther<T>(Func<T> body) => As(OtherUserName, Interactive, body);

    private static T As<T>(string user, int logonType, Func<T> body)
    {
        if (!LogonUser(user, ".", _password!, logonType, 0, out SafeAccessTokenHandle token))
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }

        using (token)
        {
            return WindowsIdentity.RunImpersonated(token, body);
        }
    }

    private static void SettingDecidesForOrdinaryUser()
    {
        using var f = new Fixture();
        string a = f.Folder("a", 9);
        Caller caller = As(Interactive, Caller.OfCurrentThread);
        Check.True(caller is { IsAdministrator: false, IsInteractive: true, IsSandboxed: false });

        Check.Equal(ReplyStatus.NotPermitted, As(Interactive, () => f.Ask(a)).Status);
        FolderSizeClient open = As(Interactive, f.Connect);
        f.ShowToEveryone = true;
        Check.Equal(9L, As(Interactive, () => f.Ask(a)).Folders[0].Bytes);
        Check.Equal(9L, Fixture.Wait(open.GetFolderSizesAsync([a], CancellationToken.None)).Folders[0].Bytes);
        f.ShowToEveryone = false; // Takes effect on a connection already open.
        Check.Equal(ReplyStatus.NotPermitted, Fixture.Wait(open.GetFolderSizesAsync([a], CancellationToken.None)).Status);
        open.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    private static void OrdinaryUserCannotCommand()
    {
        using var f = new Fixture { ShowToEveryone = true };
        f.Totals.Volumes = [new('T', VolumeStatus.Ready, 0)];
        Check.True(!As(Interactive, Caller.OfCurrentThread).MayAdminister);
        foreach (string drive in new[] { "T:", "U:" }) // Refused the same way, whether or not it is indexed.
        {
            (int code, string output, string error) = As(Interactive, () => CliTests.Run(f.PipeName, "rebuild", drive));
            Check.True(code == 3 && output.Length == 0 && error.StartsWith("Only an administrator can do this.", StringComparison.Ordinal), output + error);
        }

        Check.True(f.Totals.Rebuilds.IsEmpty);

        // A connection opened by the ordinary user has no more rights when an administrator uses it.
        FolderSizeClient client = As(Interactive, f.Connect);
        Check.Equal(ReplyStatus.NotPermitted, Fixture.Wait(client.RebuildAsync('T', CancellationToken.None)));
        Check.Equal(ReplyStatus.Ok, Fixture.Wait(client.GetStatusAsync(CancellationToken.None)).Status); // Still open.
        client.DisposeAsync().AsTask().GetAwaiter().GetResult();
        Check.True(f.Totals.Rebuilds.IsEmpty);
    }

    // An administrator's ordinary program sees sizes but gives no commands.
    private static void UnelevatedAdministratorCannotCommand()
    {
        using SafeAccessTokenHandle mine = Mine();
        var administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        byte[] sid = new byte[administrators.BinaryLength];
        administrators.GetBinaryForm(sid, 0);
        using SafeAccessTokenHandle filtered = Filter(mine, sid);
        using var f = new Fixture();
        f.Totals.Volumes = [new('T', VolumeStatus.Unavailable, VolumeProblem.NoJournal)];
        string a = f.Folder("a", 5);
        WindowsIdentity.RunImpersonated(filtered, () =>
        {
            Check.True(Caller.OfCurrentThread() is { IsAdministrator: true, IsElevated: false, MayAdminister: false });
            (int code, _, string error) = CliTests.Run(f.PipeName, "rebuild", "T:");
            Check.True(code == 3 && error.StartsWith("Only an administrator can do this.", StringComparison.Ordinal), error);
            Check.Equal(5L, f.Ask(a).Folders[0].Bytes);
            Check.True(CliTests.Run(f.PipeName, "status").Output.Contains("must create one", StringComparison.Ordinal));
            Check.True(!DisclosureSetting.CanWrite()); // Windows itself refuses the setting.
        });
        Check.True(f.Totals.Rebuilds.IsEmpty);
        Check.True(Fixture.Wait(f.Connect().RebuildAsync('T', CancellationToken.None)) == ReplyStatus.Ok && f.Totals.Rebuilds.Count == 1); // This process is elevated.
    }

    private static void StatusTellsOrdinaryUsersOnlyStates()
    {
        using var f = new Fixture();
        f.Totals.Volumes = [new('C', VolumeStatus.Ready, 0), new('D', VolumeStatus.Unavailable, VolumeProblem.NoJournal)];
        const string volumes = "Drive C:\\ up to date\nDrive D:\\ unavailable\n";
        (int code, string output, _) = As(Interactive, () => CliTests.Run(f.PipeName, "status"));
        Check.Equal((0, "Service: running\nFolder sizes: not shown to you; an administrator can turn them on for everyone\n" + volumes), (code, output));
        f.ShowToEveryone = true;
        Check.Equal("Service: running\nFolder sizes: shown to you\n" + volumes, As(Interactive, () => CliTests.Run(f.PipeName, "status")).Output);
        f.ShowToEveryone = false;
        (code, output, string error) = As(Interactive, () => CliTests.Run(f.PipeName, "size", f.Folder("a", 5)));
        Check.True(code == 3 && output.Length == 0 && error.Contains("does not show this to you", StringComparison.Ordinal), output + error);
    }

    private static void FolderCheckUsesCallersRights()
    {
        using var f = new Fixture { ShowToEveryone = true };
        string open = f.Folder("open", 1);
        string secret = f.Folder("secret", 2);
        string inside = f.Folder(@"secret\inside", 3);
        var user = new DirectoryInfo(secret);
        DirectorySecurity before = user.GetAccessControl();
        FolderSizeClient client = As(Interactive, f.Connect);
        Reply Ask() => Fixture.Wait(client.GetFolderSizesAsync([open, secret, inside, Path.Combine(f.Root, "missing")], CancellationToken.None));
        Check.Equal(2L, Ask().Folders[1].Bytes);

        var closed = new DirectorySecurity();
        closed.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        closed.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        user.SetAccessControl(closed);

        Reply denied = Ask(); // On the same connection.
        Check.Equal(1L, denied.Folders[0].Bytes);
        Check.Equal(FolderStatus.NotAvailable, denied.Folders[1].Status);
        Check.Equal(denied.Folders[3], denied.Folders[1]); // The same as a folder that does not exist.
        Check.Equal(denied.Folders[3], denied.Folders[2]);
        Check.Equal(2L, f.Ask(secret).Folders[0].Bytes); // This process may still list it.

        user.SetAccessControl(before);
        client.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    // The ordinary user makes a folder of their own hang and uses up everything they may use.
    private static void StuckUserDoesNotStopOthers()
    {
        using var f = new Fixture(new PipeServerOptions { RequestBudget = TimeSpan.FromSeconds(4), MaxLookupsPerUser = 2 }) { ShowToEveryone = true };
        string a = f.Folder("a", 1);
        string stuck = f.Folder("stuck", 2);
        using HeldFolder held = As(Interactive, () => new HeldFolder(stuck));
        FolderSizeClient[] clients = [As(Interactive, f.Connect), As(Interactive, f.Connect), As(Interactive, f.Connect)];
        Task<Reply>[] waiting = [.. clients.Take(2).Select(c => c.GetFolderSizesAsync([stuck], CancellationToken.None))];
        PipeTests.Until(() => Fixture.Wait(clients[2].GetFolderSizesAsync([a], CancellationToken.None)).Folders[0].Status == FolderStatus.Busy, seconds: 3);
        Check.Equal(1L, AsOther(() => f.Ask(a)).Folders[0].Bytes); // The other ordinary user is served meanwhile,
        Check.Equal(1L, f.Ask(a).Folders[0].Bytes); // and so is the administrator.
        Check.True(waiting.All(w => !w.IsCompleted));
        Check.True(waiting.All(w => Fixture.Wait(w).Folders[0].Status == FolderStatus.Busy));
        foreach (FolderSizeClient client in clients)
        {
            client.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    // The ordinary user, in another Windows session, takes every connection they can get, again
    // and again. The helper is started by the task scheduler, because that runs in session 0.
    private static void FloodFromAnotherSessionDoesNotStopOthers()
    {
        using var f = new Fixture { ShowToEveryone = true };
        string a = f.Folder("a", 1);
        string password = Path.Combine(f.Root, "password");
        string script = Path.Combine(f.Root, "flood.cmd");
        string result = Path.Combine(f.Root, "result");
        File.WriteAllText(password, _password);
        File.WriteAllLines(script,
        [
            "@set DOTNET_ROOT=" + Environment.GetEnvironmentVariable("DOTNET_ROOT"),
            $"@\"{Environment.ProcessPath}\" --flood {f.PipeName} \"{f.Root}\" > \"{Path.Combine(f.Root, "output")}\" 2>&1",
        ]);
        string task = Path.GetFileName(f.Root);
        ServiceProgramTests.Must("schtasks.exe", "/create", "/tn", task, "/sc", "once", "/st", "00:00", "/ru", "SYSTEM", "/tr", script, "/f");
        long served = 0;
        var slowest = TimeSpan.Zero;
        try
        {
            ServiceProgramTests.Must("schtasks.exe", "/run", "/tn", task);
            PipeTests.Until(() => File.Exists(Path.Combine(f.Root, "started")));
            var clock = Stopwatch.StartNew();
            while (clock.Elapsed < TimeSpan.FromSeconds(8)) // Longer than a silent connection may last.
            {
                // The administrator and the other ordinary user in turn.
                (FolderAnswer answer, TimeSpan took) = served % 2 == 0 ? Timed() : AsOther(Timed);
                Check.Equal(new FolderAnswer(FolderStatus.Ready, 1), answer);
                slowest = took > slowest ? took : slowest;
                served++;
            }

            File.WriteAllText(Path.Combine(f.Root, "stop"), string.Empty);
            PipeTests.Until(() => File.Exists(result));
        }
        catch
        {
            string output = Path.Combine(f.Root, "output");
            Console.WriteLine($"    note: served {served}, slowest {slowest}; helper: {(File.Exists(output) ? new StreamReader(new FileStream(output, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)).ReadToEnd() : "no output")}");
            throw;
        }
        finally
        {
            _ = ServiceProgramTests.Run("schtasks.exe", "/end", "/tn", task);
            _ = ServiceProgramTests.Run("schtasks.exe", "/delete", "/tn", task, "/f");
        }

        // The flood was real: another session, far more connections than allowed, and its own user was cut off.
        long[] numbers = [.. File.ReadAllText(result).Split(' ').Select(long.Parse)];
        Console.WriteLine($"    note: served {served} times, slowest {slowest.TotalMilliseconds:F0} ms, during {numbers[1]} connections from session {numbers[0]} ({numbers[2]} of its own questions refused, {numbers[3]} answered)");
        using var me = Process.GetCurrentProcess();
        Check.True(numbers[0] != me.SessionId && numbers[1] > new PipeServerOptions().MaxConnections && numbers[2] > 0);
        Check.True(served > 20 && slowest < TimeSpan.FromSeconds(3));

        (FolderAnswer, TimeSpan) Timed()
        {
            var one = Stopwatch.StartNew();
            return (f.Ask(a).Folders[0], one.Elapsed);
        }
    }

    // Two ordinary users, each with a folder closed to the other, and one that is taken from the first.
    private static void EachUserSeesOnlyTheirOwn()
    {
        using var f = new Fixture { ShowToEveryone = true };
        (string[] folders, SecurityIdentifier second) = PrivateFolders(f);
        FolderSizeClient[] clients = [As(Interactive, f.Connect), AsOther(f.Connect)];
        Reply Ask(int i) => Fixture.Wait(clients[i].GetFolderSizesAsync(folders, CancellationToken.None));
        FolderAnswer nothing = new(FolderStatus.NotAvailable, 0);
        FolderAnswer[] sizes = [new(FolderStatus.Ready, 1), new(FolderStatus.Ready, 2), new(FolderStatus.Ready, 3)];
        Check.True(Ask(0).Folders.SequenceEqual([sizes[0], nothing, sizes[2]]));
        Check.True(Ask(1).Folders.SequenceEqual([nothing, sizes[1], sizes[2]]));
        Check.True(f.Ask(folders).Folders.SequenceEqual(sizes)); // An administrator who may list all three.

        Close(folders[2], second); // Counts from the next request, on the connections already open.
        Check.True(Ask(0).Folders.SequenceEqual([sizes[0], nothing, nothing]));
        Check.True(Ask(1).Folders.SequenceEqual([nothing, sizes[1], sizes[2]]));

        f.ShowToEveryone = false;
        Check.Equal(ReplyStatus.NotPermitted, Ask(0).Status);
        Check.Equal(ReplyStatus.NotPermitted, Ask(1).Status);
        foreach (FolderSizeClient client in clients)
        {
            client.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    // Both users and the administrator ask at the same moment, over and over: the service acts as
    // one and then another on the same threads, and must never answer one with another's rights.
    private static void UsersAreNotMixedUp()
    {
        using var f = new Fixture { ShowToEveryone = true };
        (string[] folders, _) = PrivateFolders(f);
        (Func<FolderSizeClient> Connect, bool[] Sees)[] users =
        [
            (() => As(Interactive, f.Connect), [true, false, true]),
            (() => AsOther(f.Connect), [false, true, true]),
            (f.Connect, [true, true, true]),
        ];
        int[] asked = new int[users.Length];
        var clock = Stopwatch.StartNew();
        using var together = new Barrier(2 * users.Length);
        var threads = new Task[2 * users.Length];
        for (int t = 0; t < threads.Length; t++)
        {
            int user = t % users.Length;
            threads[t] = Task.Factory.StartNew(
                () =>
                {
                    FolderSizeClient client = users[user].Connect();
                    FolderAnswer[] expected = [.. users[user].Sees.Select((sees, i) => sees ? new FolderAnswer(FolderStatus.Ready, i + 1) : new FolderAnswer(FolderStatus.NotAvailable, 0))];
                    Check.True(together.SignalAndWait(TimeSpan.FromSeconds(20)));
                    while (clock.Elapsed < TimeSpan.FromSeconds(5))
                    {
                        Reply reply = Fixture.Wait(client.GetFolderSizesAsync(folders, CancellationToken.None));
                        Check.True(reply.Folders.SequenceEqual(expected), $"user {user}: {string.Join(", ", reply.Folders)}");
                        Interlocked.Increment(ref asked[user]);
                    }

                    client.DisposeAsync().AsTask().GetAwaiter().GetResult();
                },
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);
        }

        Task.WaitAll(threads);
        Console.WriteLine($"    note: requests answered at the same time: {string.Join(", ", asked)}");
        Check.True(asked.All(n => n > 100));
    }

    // A connection handed to another user does not get that user's rights.
    private static void ConnectionKeepsItsUser()
    {
        using var f = new Fixture { ShowToEveryone = true };
        (string[] folders, _) = PrivateFolders(f);
        FolderSizeClient client = As(Interactive, f.Connect);
        Reply Ask() => Fixture.Wait(client.GetFolderSizesAsync(folders, CancellationToken.None));
        FolderAnswer[] own = [new(FolderStatus.Ready, 1), new(FolderStatus.NotAvailable, 0), new(FolderStatus.Ready, 3)];
        Check.True(Ask().Folders.SequenceEqual(own));
        Check.True(AsOther(Ask).Folders.SequenceEqual(own));
        Check.True(Ask().Folders.SequenceEqual(own)); // Here as the administrator.
        client.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    // The first user's folder, the second user's, and one for both; their sizes are 1, 2 and 3.
    private static (string[] Folders, SecurityIdentifier Second) PrivateFolders(Fixture f)
    {
        Caller[] callers = [As(Interactive, Caller.OfCurrentThread), AsOther(Caller.OfCurrentThread)];
        Check.True(callers.All(c => c is { IsAdministrator: false, IsInteractive: true, IsSandboxed: false }));
        Check.True(callers[0].UserSid != callers[1].UserSid);
        var first = new SecurityIdentifier(callers[0].UserSid);
        var second = new SecurityIdentifier(callers[1].UserSid);
        string[] folders = [f.Folder("first", 1), f.Folder("second", 2), f.Folder("both", 3)];
        Close(folders[0], first);
        Close(folders[1], second);
        return (folders, second);
    }

    /// <summary>The helper: floods the pipe as the ordinary user until told to stop.</summary>
    public static int Flood(string pipe, string folder)
    {
        _password = File.ReadAllText(Path.Combine(folder, "password"));
        long connections = 0;
        long refused = 0;
        long answered = 0;
        var clock = Stopwatch.StartNew();
        while (!File.Exists(Path.Combine(folder, "stop")) && clock.Elapsed < TimeSpan.FromMinutes(1))
        {
            _ = As(Interactive, () =>
            {
                var held = new List<FolderSizeClient>();
                for (int i = 0; i < 100; i++)
                {
                    try
                    {
                        held.Add(FolderSizeClient.Connect(TimeSpan.FromMilliseconds(200), pipe));
                        connections++;
                    }
                    catch (Win32Exception)
                    {
                    }
                }

                try
                {
                    Reply reply = Fixture.Wait(FolderSizeClient.Connect(TimeSpan.FromSeconds(1), pipe).GetFolderSizesAsync([Path.Combine(folder, "a")], CancellationToken.None));
                    _ = reply.Status == ReplyStatus.Ok ? answered++ : refused++;
                }
                catch (Exception e) when (e is IOException or Win32Exception)
                {
                    refused++;
                }

                Thread.Sleep(500);
                foreach (FolderSizeClient client in held)
                {
                    client.DisposeAsync().AsTask().GetAwaiter().GetResult();
                }

                return 0;
            });
            File.WriteAllText(Path.Combine(folder, "started"), string.Empty);
        }

        using var me = Process.GetCurrentProcess();
        string result = Path.Combine(folder, "result");
        File.WriteAllText(result + ".new", $"{me.SessionId} {connections} {refused} {answered}");
        File.Move(result + ".new", result);
        return 0;
    }

    private static void AnonymousIsKeptOut()
    {
        using var f = new Fixture { ShowToEveryone = true };
        Check.Equal(ReplyStatus.Ok, f.Ask(@"C:\").Status); // Works for this user, and loads all that is needed.
        int error = 0;
        string? user = null;
        if (!ImpersonateAnonymousToken(ServiceNative.GetCurrentThread()))
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }

        try
        {
            user = Caller.OfCurrentThread().UserSid;
            _ = f.Connect();
        }
        catch (Win32Exception e)
        {
            error = e.NativeErrorCode;
        }
        finally
        {
            Check.True(ServiceNative.RevertToSelf());
        }

        Check.Equal("S-1-5-7", user);
        Check.Equal(5, error); // Access denied, by the pipe itself.
    }

    private static void AppContainerIsKeptOut()
    {
        using var f = new Fixture { ShowToEveryone = true };
        Check.Equal(ReplyStatus.Ok, f.Ask(@"C:\").Status); // The same user outside the container.
        using var container = new AppContainer();
        WindowsIdentity.RunImpersonated(container.Token, () =>
        {
            Caller caller = Caller.OfCurrentThread();
            Check.True(caller is { IsSandboxed: true, CanImpersonate: true } && !caller.MaySeeTotals(showToEveryone: true) && !caller.MaySeeStatus);
            try
            {
                _ = f.Connect();
            }
            catch (Win32Exception e)
            {
                Check.Equal(5, e.NativeErrorCode);
                return;
            }

            throw new CheckFailedException("A sandboxed program reached the pipe.");
        });
    }

    // While the user asks, the folder is replaced by a junction to one they may not list, and back.
    private static void SwappedFolderGivesNothingAway()
    {
        const long Secret = 99;
        using var f = new Fixture { ShowToEveryone = true };
        string swap = f.Folder("swap", 1);
        _ = f.Folder(@"swap\inner", 2);
        string secret = f.Folder("secret", Secret);
        _ = f.Folder(@"secret\inner", Secret);
        Close(secret);
        string junction = Path.Combine(f.Root, "junction");
        ServiceProgramTests.Must("cmd.exe", "/c", "mklink", "/J", junction, secret);

        using var stop = new CancellationTokenSource();
        long swaps = 0;
        var swapper = Task.Run(() =>
        {
            string real = Path.Combine(f.Root, "real");
            while (!stop.IsCancellationRequested)
            {
                Move(swap, real);
                Move(junction, swap);
                Move(swap, junction);
                Move(real, swap);
                swaps++;
            }
        });

        FolderSizeClient client = As(Interactive, f.Connect);
        var seen = new Dictionary<FolderAnswer, int>();
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < TimeSpan.FromSeconds(5))
        {
            foreach (FolderAnswer answer in Fixture.Wait(client.GetFolderSizesAsync([swap, swap + @"\inner"], CancellationToken.None)).Folders)
            {
                seen[answer] = seen.GetValueOrDefault(answer) + 1;
            }
        }

        stop.Cancel();
        swapper.Wait();
        client.DisposeAsync().AsTask().GetAwaiter().GetResult();
        Console.WriteLine($"    note: {swaps} swaps; answers: {string.Join(", ", seen.Select(s => $"{s.Key.Status} {s.Key.Bytes}: {s.Value}"))}");
        Check.True(seen.Keys.ToHashSet().SetEquals([new(FolderStatus.Ready, 1), new(FolderStatus.Ready, 2), new(FolderStatus.NotAvailable, 0)]));
        Directory.Delete(junction); // The junction only.

        static void Move(string from, string to)
        {
            for (int i = 0; ; i++)
            {
                try
                {
                    Directory.Move(from, to);
                    return;
                }
                catch (IOException) when (i < 1000)
                {
                    Thread.Sleep(1); // Something inside is open at this moment.
                }
            }
        }
    }

    private static void RedirectedDrivesGiveNothingAway()
    {
        const string Drive = "Y:";
        using var f = new Fixture { ShowToEveryone = true };
        string open = f.Folder("open", 5);
        string secret = f.Folder("secret", 99);
        Close(secret);
        var nothing = new FolderAnswer(FolderStatus.NotAvailable, 0);
        Check.True(!Directory.Exists(Drive + @"\"));

        // This process's own drive letter: right for it, unknown to the other user.
        Redirect(Drive, @"\??\" + secret, () =>
        {
            Check.Equal(99L, f.Ask(Drive + @"\").Folders[0].Bytes);
            Check.Equal(nothing, As(Interactive, () => f.Ask(Drive + @"\")).Folders[0]);
        });
        Redirect(Drive, @"\??\UNC\localhost\C$", () => Check.Equal(nothing, f.Ask(Drive + @"\Windows").Folders[0]));

        // The other user's own drive letter, pointing at what they may and may not list.
        _ = As(Interactive, () =>
        {
            Redirect(Drive, @"\??\" + open, () =>
            {
                Check.True(Directory.Exists(Drive + @"\"));
                Check.Equal(5L, f.Ask(Drive + @"\").Folders[0].Bytes);
            });
            Redirect(Drive, @"\??\" + secret, () => Check.Equal(nothing, f.Ask(Drive + @"\").Folders[0]));
            return 0;
        });

        static void Redirect(string drive, string target, Action body)
        {
            const uint raw = 1;
            const uint remove = 2;
            const uint exact = 4;
            if (!DefineDosDevice(raw, drive, target))
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            }

            try
            {
                body();
            }
            finally
            {
                _ = DefineDosDevice(raw | remove | exact, drive, target);
            }
        }
    }

    // Leaves the folder to administrators and the users named.
    private static void Close(string folder, params SecurityIdentifier[] users)
    {
        var closed = new DirectorySecurity();
        closed.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        closed.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        foreach (SecurityIdentifier user in users)
        {
            closed.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.ReadAndExecute, AccessControlType.Allow));
        }

        new DirectoryInfo(folder).SetAccessControl(closed);
    }

    private static void OrdinaryUserCannotJoinAsServer()
    {
        using var f = new Fixture();
        Check.Throws<UnauthorizedAccessException>(() => As(Interactive, () =>
        {
            using var pipe = new NamedPipeServerStream(f.PipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances);
            return 0;
        }));
    }

    private static void NetworkSignInIsKeptOut()
    {
        using var f = new Fixture { ShowToEveryone = true };
        try
        {
            _ = As(Network, f.Connect);
        }
        catch (Win32Exception e)
        {
            Check.Equal(5, e.NativeErrorCode); // Access denied, by the pipe itself.
            return;
        }

        throw new CheckFailedException("A network sign-in reached the pipe.");
    }

    private static void ProtectedDirectoryIsClosedToOrdinaryUser()
    {
        string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "foldersize-test-" + Guid.NewGuid().ToString("N"));
        string planted = path + "-planted";
        ProtectedDirectory.CreateOrVerify(path);
        try
        {
            File.WriteAllText(Path.Combine(path, "vol.current"), "1");
            Check.Throws<UnauthorizedAccessException>(() => As(Interactive, () => Directory.GetFileSystemEntries(path)));
            Check.Throws<UnauthorizedAccessException>(() => As(Interactive, () => File.ReadAllText(Path.Combine(path, "vol.current"))));
            Check.Throws<IOException>(() => As(Interactive, () => // How .NET reports a refused move.
            {
                Directory.Move(path, path + "-moved");
                return 0;
            }));

            // The folder a user could prepare before the service first runs.
            _ = As(Interactive, () => Directory.CreateDirectory(planted));
            Check.Throws<System.Security.SecurityException>(() => ProtectedDirectory.CreateOrVerify(planted));
        }
        finally
        {
            Directory.Delete(path, recursive: true);
            if (Directory.Exists(planted))
            {
                Directory.Delete(planted, recursive: true);
            }
        }
    }

    private static void UnelevatedAdministratorIsRecognised()
    {
        // What sign-in gives an administrator's ordinary programs: the group only for denying.
        using SafeAccessTokenHandle mine = Mine();
        var administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        byte[] sid = new byte[administrators.BinaryLength];
        administrators.GetBinaryForm(sid, 0);
        using SafeAccessTokenHandle filtered = Filter(mine, sid);
        WindowsIdentity.RunImpersonated(filtered, () =>
        {
            using var me = WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
            Check.True(!new WindowsPrincipal(me).IsInRole(administrators)); // Not one for changing anything.
            Caller caller = Caller.OfCurrentThread();
            Check.True(caller.IsAdministrator && caller.MaySeeTotals(showToEveryone: false));
        });
    }

    private static void LowIntegrityIsSandboxed()
    {
        using SafeAccessTokenHandle mine = Mine();
        using SafeAccessTokenHandle low = Filter(mine, null);
        LowerIntegrity(low);
        using var f = new Fixture { ShowToEveryone = true };
        WindowsIdentity.RunImpersonated(low, () =>
        {
            Caller caller = Caller.OfCurrentThread();
            Check.True(caller.IsSandboxed && !caller.MaySeeTotals(showToEveryone: true));
            Check.Throws<Win32Exception>(() => f.Connect());
        });
    }

    private static SafeAccessTokenHandle Mine()
    {
        const uint duplicateQueryAssignAdjust = 0x0002 | 0x0008 | 0x0001 | 0x0080;
        return OpenProcessToken(Process.GetCurrentProcess().SafeHandle, duplicateQueryAssignAdjust, out SafeAccessTokenHandle token)
            ? token
            : throw new Win32Exception(Marshal.GetLastPInvokeError());
    }

    // A copy of the token, with one group kept only for denying if a SID is given.
    private static unsafe SafeAccessTokenHandle Filter(SafeAccessTokenHandle token, byte[]? denyOnly)
    {
        fixed (byte* sid = denyOnly)
        {
            var disabled = new ServiceNative.SidAndAttributes { Sid = (IntPtr)sid };
            return CreateRestrictedToken(token, 0, denyOnly is null ? 0u : 1u, &disabled, 0, null, 0, null, out SafeAccessTokenHandle filtered)
                ? filtered
                : throw new Win32Exception(Marshal.GetLastPInvokeError());
        }
    }

    private static unsafe void LowerIntegrity(SafeAccessTokenHandle token)
    {
        var label = new SecurityIdentifier("S-1-16-4096");
        byte[] bytes = new byte[label.BinaryLength];
        label.GetBinaryForm(bytes, 0);
        fixed (byte* sid = bytes)
        {
            var information = new ServiceNative.SidAndAttributes { Sid = (IntPtr)sid, Attributes = 0x20 /* SE_GROUP_INTEGRITY */ };
            if (!SetTokenInformation(token, ServiceNative.TokenIntegrityLevel, &information, (uint)(sizeof(ServiceNative.SidAndAttributes) + bytes.Length)))
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            }
        }
    }

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ImpersonateAnonymousToken(IntPtr thread);

    [LibraryImport("kernel32.dll", EntryPoint = "DefineDosDeviceW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DefineDosDevice(uint flags, string device, string target);

    [LibraryImport("advapi32.dll", EntryPoint = "LogonUserW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool LogonUser(string user, string domain, string password, int logonType, int provider, out SafeAccessTokenHandle token);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool OpenProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool CreateRestrictedToken(
        SafeAccessTokenHandle token, uint flags, uint disableCount, ServiceNative.SidAndAttributes* disable, uint deletePrivilegeCount, void* deletePrivileges,
        uint restrictCount, void* restrict, out SafeAccessTokenHandle restricted);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool SetTokenInformation(SafeAccessTokenHandle token, int informationClass, void* information, uint length);
}
