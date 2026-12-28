// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
using FolderSize.Ipc;
using FolderSize.Storage;
using FolderSize.Tests.Shared;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace FolderSize.Service.Tests;

/// <summary>
/// The published service program, registered with Windows as an installer would do it: LocalSystem
/// with one privilege and a restricted service SID (ADR-003). It indexes a small virtual disk
/// made for the test. Everything is removed again, but use it on throwaway machines only.
/// </summary>
internal static partial class ServiceProgramTests
{
    private const string Service = "FolderSize";
    private const string SettingsKey = @"SOFTWARE\FolderSize";
    private const string LogKey = @"SYSTEM\CurrentControlSet\Services\EventLog\Application\FolderSize";
    private const string Letter = "T:";
    private const string Root = @"T:\";

    private static readonly string Work = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "foldersize-test-" + Guid.NewGuid().ToString("N"));

    private static VirtualDisk? _disk;

    public static IEnumerable<(string, Action)> All(string? program)
    {
        yield return (nameof(ServiceProgramWorks), PipeTests.Elevated(() =>
        {
            if (program is null)
            {
                Console.WriteLine("    note: NOT CHECKED, installs a service; use --with-service PROGRAM --with-test-user on a throwaway machine");
                return;
            }

            SecondUserTests.WithUser(allowed: true, () => ServiceProgramWorks(program))();
        }));
    }

    private static void ServiceProgramWorks(string program)
    {
        // Never touch an installed service or a drive that is in use.
        Check.True(File.Exists(program) && !Directory.Exists(Root));
        Check.True(Run("sc.exe", "query", Service) == 1060);
        try
        {
            CreateDisk();
            Install(program);
            Step("answers from a new index", AnswersFromNewIndex);
            Step("runs with the reduced identity", RunsWithReducedIdentity);
            Step("follows changes", FollowsChanges);
            Step("tells who waits about a change", TellsWhoWaits);
            Step("answers the command-line tool", () => AnswersTool(Path.Combine(Path.GetDirectoryName(program)!, "foldersize.exe")));
            Step("applies the setting and the folder check", AppliesSettingAndFolderCheck);
            Step("follows the tool's setting", () => FollowsToolsSetting(Path.Combine(Path.GetDirectoryName(program)!, "foldersize.exe")));
            Step("rebuilds when an administrator asks", () => RebuildsWhenAsked(Path.Combine(Path.GetDirectoryName(program)!, "foldersize.exe")));
            Step("catches up after a stop", CatchesUpAfterStop);
            Step("recovers from being killed", RecoversFromKill);
            Step("rebuilds when the journal was replaced", RebuildsAfterJournalReset);
            Step("answers nothing without a journal", AnswersNothingWithoutJournal);
            Step("refuses to start when its pipe name is taken", RefusesTakenName);
            Step("logs no names", LogsNoNames);
        }
        catch
        {
            Console.WriteLine(Events());
            throw;
        }
        finally
        {
            RemoveEverything();
        }
    }

    private static void Step(string name, Action body)
    {
        var clock = Stopwatch.StartNew();
        body();
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"    ok: {name} ({clock.Elapsed.TotalSeconds:F1} s)"));
    }

    private static void CreateDisk()
    {
        _disk = new VirtualDisk(Letter[0], 256);
        CreateJournal();
        File.WriteAllBytes(Path.Combine(Directory.CreateDirectory(Root + @"secret-name\inside").FullName, "a.bin"), new byte[3000]);
        File.WriteAllBytes(Root + @"secret-name\b.bin", new byte[500]);
        Directory.CreateDirectory(Root + "empty");
        Directory.CreateSymbolicLink(Root + "link", Root + "secret-name");
    }

    private static void CreateJournal() => _disk!.CreateJournal();

    private static void Install(string program)
    {
        ProtectedDirectory.CreateOrVerify(Work, ServiceIdentity.SidOf(Service));
        using (RegistryKey log = Registry.LocalMachine.CreateSubKey(LogKey))
        {
            log.SetValue("EventMessageFile", Path.Combine(Path.GetDirectoryName(program)!, "System.Diagnostics.EventLog.Messages.dll"));
        }

        Must("sc.exe", "create", Service, "binPath=", $"\"{program}\" --index \"{Work}\" --volume {Root}", "start=", "demand", "obj=", "LocalSystem");
        Must("sc.exe", "sidtype", Service, "restricted");
        Must("sc.exe", "privs", Service, "SeImpersonatePrivilege");
        Start();
    }

    private static void AnswersFromNewIndex()
    {
        WaitFor(Root + "secret-name", new(FolderStatus.Ready, 3500));
        Reply reply = Ask(Root + @"secret-name\inside", Root + "empty", Root + "link", Root + "missing", Root + @"secret-name\b.bin", @"C:\Windows");
        Check.Equal(new FolderAnswer(FolderStatus.Ready, 3000), reply.Folders[0]);
        Check.Equal(new FolderAnswer(FolderStatus.Ready, 0), reply.Folders[1]);
        Check.True(reply.Folders.Skip(2).All(f => f == new FolderAnswer(FolderStatus.NotAvailable, 0)));
    }

    private static void RunsWithReducedIdentity()
    {
        Process.EnterDebugMode();
        using Process process = ServiceProcess();
        if (!OpenProcessToken(process.SafeHandle, 0x0008 /* TOKEN_QUERY */, out SafeAccessTokenHandle token))
        {
            Console.WriteLine($"    note: NOT CHECKED, the service's token cannot be read (error {Marshal.GetLastPInvokeError()})");
            return;
        }

        using (token)
        {
            string[] privileges = PrivilegesOf(token);
            Console.WriteLine($"    note: privileges: {string.Join(", ", privileges)}; memory {process.WorkingSet64 >> 20} MB");
            Check.True(privileges.Order().SequenceEqual(["SeChangeNotifyPrivilege", "SeImpersonatePrivilege"]));
            Check.True(ServiceNative.IsTokenRestricted(token));
        }
    }

    private static void FollowsChanges()
    {
        string folder = Root + "secret-name";
        File.WriteAllBytes(folder + @"\inside\c.bin", new byte[10_000]);
        WaitFor(folder, new(FolderStatus.Ready, 13_500));
        Directory.Move(folder + @"\inside", Root + @"empty\moved");
        WaitFor(folder, new(FolderStatus.Ready, 500));
        WaitFor(Root + "empty", new(FolderStatus.Ready, 13_000));
        File.Delete(Root + @"empty\moved\c.bin");
        WaitFor(Root + "empty", new(FolderStatus.Ready, 3000));
        Directory.CreateDirectory(Root + "later");
        WaitFor(Root + "later", new(FolderStatus.Ready, 0));
    }

    private static void TellsWhoWaits()
    {
        FolderSizeClient client = FolderSizeClient.Connect(TimeSpan.FromSeconds(5));
        ChangeReply Wait(char drive) => client.WaitForChangeAsync([drive], CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(70)).GetAwaiter().GetResult();
        Check.Equal(ReplyStatus.NotIndexed, Wait('C').Status);
        Check.True(Wait(Letter[0]).Drives.SequenceEqual([Letter[0]]));
        string file = Root + @"later\w.bin";
        var clock = Stopwatch.StartNew();
        for (int size = 1; size <= 3; size++)
        {
            File.WriteAllBytes(file, new byte[size]);
            do
            {
                Check.True(Wait(Letter[0]).Drives.SequenceEqual([Letter[0]])); // Perhaps still for what came before.
            }
            while (Ask(Root + "later").Folders[0].Bytes != size);
        }

        Check.True(clock.Elapsed > TimeSpan.FromSeconds(9) && clock.Elapsed < TimeSpan.FromSeconds(45), clock.Elapsed.ToString()); // One every 10 seconds.
        File.Delete(file);
        WaitFor(Root + "later", new(FolderStatus.Ready, 0));
        client.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    private static void AnswersTool(string tool)
    {
        Check.True(Run(tool, out string output, "size", Root + "empty", Root + "missing") == 1, output);
        Check.True(output.StartsWith(@"T:\empty: 2.9 KB (3,000 bytes)", StringComparison.Ordinal) && output.Contains(@"T:\missing: no size", StringComparison.Ordinal), output);
        Check.True(Run(tool, out output, "status") == 0 && output.Contains(@"Drive T:\ up to date", StringComparison.Ordinal), output);
    }

    private static void AppliesSettingAndFolderCheck()
    {
        Reply AsUser(params string[] folders) => SecondUserTests.As(SecondUserTests.Interactive, () => Ask(folders));
        string open = Root + "empty";
        string closed = Directory.CreateDirectory(Root + "closed").FullName;
        File.WriteAllBytes(closed + @"\d.bin", new byte[42]);
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), FileSystemRights.FullControl, AccessControlType.Allow));
        new DirectoryInfo(closed).SetAccessControl(security);
        WaitFor(closed, new(FolderStatus.Ready, 42)); // The service itself needs no access to the folder.

        Check.Equal(ReplyStatus.NotPermitted, AsUser(open).Status); // Off unless set.
        using RegistryKey settings = Registry.LocalMachine.CreateSubKey(SettingsKey);
        settings.SetValue("ShowTotalsToEveryone", 1);
        Reply reply = AsUser(open, closed, Root + "missing");
        Check.Equal(new FolderAnswer(FolderStatus.Ready, 3000), reply.Folders[0]);
        Check.Equal(new FolderAnswer(FolderStatus.NotAvailable, 0), reply.Folders[1]);
        Check.Equal(reply.Folders[2], reply.Folders[1]);
        settings.SetValue("ShowTotalsToEveryone", "1"); // Not the right kind of value.
        Check.Equal(ReplyStatus.NotPermitted, AsUser(open).Status);
        settings.SetValue("ShowTotalsToEveryone", 0);
        Check.Equal(ReplyStatus.NotPermitted, AsUser(open).Status);
        Check.Throws<UnauthorizedAccessException>(() => SecondUserTests.As(SecondUserTests.Interactive, () => Directory.GetFiles(Work)));
    }

    private static void FollowsToolsSetting(string tool)
    {
        string folder = Root + "empty";
        ReplyStatus AsUser() => SecondUserTests.As(SecondUserTests.Interactive, () => Ask(folder)).Status;
        Registry.LocalMachine.DeleteSubKeyTree(SettingsKey, throwOnMissingSubKey: false); // As on a new computer.
        Check.Equal(ReplyStatus.NotPermitted, AsUser());
        foreach (string[] args in new string[][] { ["show-sizes", "everyone", "--yes"], ["show-sizes", "administrators"] })
        {
            (int code, _, string error) = SecondUserTests.As(SecondUserTests.Interactive, () => CliTests.Run(Protocol.PipeName, args));
            Check.True(code == 3 && error.StartsWith("Only an administrator", StringComparison.Ordinal), error);
            Check.Throws<UnauthorizedAccessException>(() => SecondUserTests.As(SecondUserTests.Interactive, () =>
            {
                DisclosureSetting.Write(true); // Without the tool's own check first.
                return 0;
            }));
        }

        using (RegistryKey? none = Registry.LocalMachine.OpenSubKey(SettingsKey))
        {
            Check.True(none is null);
        }

        Check.True(Run(tool, out string output, "show-sizes", "everyone", "--yes") == 0 && output.Contains("shown to everyone", StringComparison.Ordinal), output);
        Check.Equal(ReplyStatus.Ok, AsUser()); // From the next request, without a restart.
        Check.True(SecondUserTests.As(SecondUserTests.Interactive, () => CliTests.Run(Protocol.PipeName, "show-sizes")).Output.Contains("shown to everyone", StringComparison.Ordinal));

        // Now that the key exists: the ordinary user may not change it either.
        Check.True(SecondUserTests.As(SecondUserTests.Interactive, () => CliTests.Run(Protocol.PipeName, "show-sizes", "administrators")).Code == 3);
        Check.Equal(ReplyStatus.Ok, AsUser());
        Check.True(Run(tool, out output, "show-sizes", "administrators") == 0 && output.Contains("administrators only", StringComparison.Ordinal), output);
        Check.Equal(ReplyStatus.NotPermitted, AsUser());
    }

    private static void RebuildsWhenAsked(string tool)
    {
        string folder = Root + "empty";
        IndexerTests.Damage(Work, IndexerTests.IdentityOf(folder));
        Check.Equal(12345L, Ask(folder).Folders[0].Bytes);
        (int code, _, string error) = SecondUserTests.As(SecondUserTests.Interactive, () => CliTests.Run(Protocol.PipeName, "rebuild", Letter));
        Check.True(code == 3 && error.StartsWith("Only an administrator", StringComparison.Ordinal), error);
        Check.Equal(12345L, Ask(folder).Folders[0].Bytes); // Nothing happened.
        Check.True(Run(tool, out string output, "rebuild", Letter) == 0 && output.Contains("is being indexed again", StringComparison.Ordinal), output);
        Check.True(Ask(folder).Folders[0].Bytes != 12345);
        WaitFor(folder, new(FolderStatus.Ready, 3000));
        Check.True(Run(tool, out output, "rebuild", "C:") == 1, output);
        Check.True(Events().Contains(@"asked for a new index of volume T:\", StringComparison.Ordinal));
    }

    private static void CatchesUpAfterStop()
    {
        string[] before = Databases();
        Stop();
        Check.Throws<Win32Exception>(() => Ask(Root)); // No pipe at all.
        File.WriteAllBytes(Root + @"later\e.bin", new byte[777]);
        Start();
        WaitFor(Root + "later", new(FolderStatus.Ready, 777));
        Check.True(before.SequenceEqual(Databases())); // The same index, not a new one.
    }

    private static void RecoversFromKill()
    {
        string[] before = Databases();
        using (Process process = ServiceProcess())
        {
            File.WriteAllBytes(Root + @"later\f.bin", new byte[1000]);
            process.Kill();
            process.WaitForExit();
        }

        WaitForState("STOPPED");
        Start();
        WaitFor(Root + "later", new(FolderStatus.Ready, 1777));
        Check.True(before.SequenceEqual(Databases()));
    }

    private static void RebuildsAfterJournalReset()
    {
        string[] before = Databases();
        Stop();
        Must("fsutil.exe", "usn", "deletejournal", "/n", Letter);
        File.WriteAllBytes(Root + @"later\g.bin", new byte[223]); // In no journal.
        CreateJournal();
        Start();
        WaitFor(Root + "later", new(FolderStatus.Ready, 2000));
        Check.True(!before.SequenceEqual(Databases()));
    }

    private static void AnswersNothingWithoutJournal()
    {
        // While it runs: the index can no longer be kept current, so it must not be shown.
        Must("fsutil.exe", "usn", "deletejournal", "/n", Letter);
        WaitUntil(() => Ask(Root + "later").Folders[0].Status != FolderStatus.Ready);
        File.WriteAllBytes(Root + @"later\h.bin", new byte[1]);
        for (int i = 0; i < 20; i++)
        {
            Check.True(Ask(Root + "later").Folders[0] is { Status: FolderStatus.NotAvailable or FolderStatus.Pending, Bytes: 0 });
            Thread.Sleep(100);
        }

        WaitUntil(() => CliTests.Run(Protocol.PipeName, "status").Output.Contains("must create one", StringComparison.Ordinal));
        CreateJournal(); // And it recovers by itself.
        WaitFor(Root + "later", new(FolderStatus.Ready, 2001));
    }

    private static void RefusesTakenName()
    {
        Stop();
        using (new NamedPipeServerStream(Protocol.PipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances))
        {
            Check.True(Run("sc.exe", "start", Service) == 0);
            WaitForState("STOPPED");
        }

        Start();
        WaitFor(Root + "later", new(FolderStatus.Ready, 2001));
    }

    private static void LogsNoNames()
    {
        string events = Events();
        Check.True(events.Contains("The service started.", StringComparison.Ordinal) && events.Contains("Ready", StringComparison.Ordinal), events);
        Check.True(events.Contains("cannot start", StringComparison.Ordinal), events);
        foreach (string name in new[] { "secret", "inside", "later", ".bin", "closed", "empty" })
        {
            Check.True(!events.Contains(name, StringComparison.OrdinalIgnoreCase), events);
        }
    }

    private static void RemoveEverything()
    {
        _ = Run("sc.exe", "stop", Service);
        for (int i = 0; i < 100 && Run("sc.exe", "query", Service) == 0 && !State().Contains("STOPPED", StringComparison.Ordinal); i++)
        {
            Thread.Sleep(200);
        }

        _ = Run("sc.exe", "delete", Service);
        Registry.LocalMachine.DeleteSubKeyTree(SettingsKey, throwOnMissingSubKey: false);
        Registry.LocalMachine.DeleteSubKeyTree(LogKey, throwOnMissingSubKey: false);
        _disk?.Dispose();
        if (Directory.Exists(Work))
        {
            Directory.Delete(Work, recursive: true);
        }
    }

    private static Reply Ask(params string[] folders)
    {
        FolderSizeClient client = FolderSizeClient.Connect(TimeSpan.FromSeconds(3));
        try
        {
            return Fixture.Wait(client.GetFolderSizesAsync(folders, CancellationToken.None));
        }
        finally
        {
            client.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    private static void WaitFor(string folder, FolderAnswer expected)
    {
        FolderAnswer last = default;
        try
        {
            WaitUntil(() => (last = Ask(folder).Folders[0]) == expected);
        }
        catch (TimeoutException)
        {
            throw new CheckFailedException($"{folder} was {last}, expected {expected}");
        }
    }

    private static void WaitUntil(Func<bool> condition)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            if (clock.Elapsed > TimeSpan.FromSeconds(30))
            {
                throw new TimeoutException();
            }

            Thread.Sleep(100);
        }
    }

    private static string[] Databases() => [.. Directory.GetFiles(Work, "*.db").Order()];

    private static void Start()
    {
        Must("sc.exe", "start", Service);
        WaitForState("RUNNING");
    }

    private static void Stop()
    {
        Must("sc.exe", "stop", Service);
        WaitForState("STOPPED");
    }

    private static void WaitForState(string state) => WaitUntil(() => State().Contains(state, StringComparison.Ordinal));

    private static string State()
    {
        _ = Run("sc.exe", out string output, "query", Service);
        return output;
    }

    private static Process ServiceProcess()
    {
        _ = Run("sc.exe", out string output, "queryex", Service);
        string line = output.Split('\n').First(l => l.Contains("PID", StringComparison.Ordinal));
        return Process.GetProcessById(int.Parse(line.Split(':')[1], CultureInfo.InvariantCulture));
    }

    private static string Events()
    {
        _ = Run("wevtutil.exe", out string output, "qe", "Application", $"/q:*[System[Provider[@Name='{Service}']]]", "/f:text", "/c:200");
        return output;
    }

    internal static void Must(string file, params string[] arguments)
    {
        int code = Run(file, out string output, arguments);
        Check.True(code == 0, $"{file} {string.Join(' ', arguments)} ended with {code}: {output}");
    }

    internal static int Run(string file, params string[] arguments) => Run(file, out _, arguments);

    private static int Run(string file, out string output, params string[] arguments)
    {
        using Process process = Process.Start(new ProcessStartInfo(file, arguments) { RedirectStandardOutput = true })!;
        output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return process.ExitCode;
    }

    private static unsafe string[] PrivilegesOf(SafeAccessTokenHandle token)
    {
        const int tokenPrivileges = 3;
        byte[] buffer = new byte[4096]; // A count, then a 64-bit identifier and 32 bits of flags each.
        fixed (byte* p = buffer)
        {
            if (!ServiceNative.GetTokenInformation(token, tokenPrivileges, p, (uint)buffer.Length, out _))
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            }
        }

        string[] names = new string[BitConverter.ToInt32(buffer)];
        for (int i = 0; i < names.Length; i++)
        {
            long id = BitConverter.ToInt64(buffer, 4 + (12 * i));
            char[] name = new char[64];
            uint length = (uint)name.Length;
            names[i] = LookupPrivilegeName(null, in id, name, ref length) ? new string(name, 0, (int)length) : id.ToString(CultureInfo.InvariantCulture);
        }

        return names;
    }

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool OpenProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);

    [LibraryImport("advapi32.dll", EntryPoint = "LookupPrivilegeNameW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool LookupPrivilegeName(string? system, in long id, [Out] char[] name, ref uint length);
}
