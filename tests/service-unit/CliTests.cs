// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.IO;
using FolderSize.Cli;
using FolderSize.Indexing;
using FolderSize.Ipc;
using FolderSize.Tests.Shared;

namespace FolderSize.Service.Tests;

/// <summary>The command-line tool: its text, its exit codes and what each user is told.</summary>
internal static class CliTests
{
    public static IEnumerable<(string, Action)> All()
    {
        yield return (nameof(HostileNamesPrintAsCodes), HostileNamesPrintAsCodes);
        yield return (nameof(SizesReadLikeExplorers), SizesReadLikeExplorers);
        yield return (nameof(WrongUsageExplains), WrongUsageExplains);
        yield return (nameof(ProblemsAreNamed), ProblemsAreNamed);
        yield return (nameof(ShowingToEveryoneNeedsAYes), ShowingToEveryoneNeedsAYes);
        yield return (nameof(PrintsSizes), PipeTests.Elevated(PrintsSizes));
        yield return (nameof(PrintsStatus), PipeTests.Elevated(PrintsStatus));
        yield return (nameof(AsksForRebuild), PipeTests.Elevated(AsksForRebuild));
        yield return (nameof(ReportsMissingAndFalseService), PipeTests.Elevated(ReportsMissingAndFalseService));
    }

    /// <summary>Runs the tool in this process, as the current thread's user.</summary>
    public static (int Code, string Output, string Error) Run(string pipeName, params string[] args)
    {
        using var output = new StringWriter { NewLine = "\n" };
        using var error = new StringWriter { NewLine = "\n" };
        int code = Fixture.Wait(Program.RunAsync(args, output, error, pipeName));
        return (code, output.ToString(), error.ToString());
    }

    private static void HostileNamesPrintAsCodes()
    {
        Check.Equal(@"C:\Ünï 日本 😀", SafeText.Escape(@"C:\Ünï 日本 😀"));
        Check.Equal("a<U+001B>[2J<U+000D><U+000A>b", SafeText.Escape("a\u001b[2J\r\nb"));
        Check.Equal("<U+202E>gpj.exe<U+2066><U+200B><U+FEFF>", SafeText.Escape("\u202egpj.exe\u2066\u200b\ufeff"));
        Check.Equal("<U+0085><U+009B><U+2028><U+2029><U+007F>", SafeText.Escape("\u0085\u009b\u2028\u2029\u007f"));
        Check.Equal("x<U+D800>y<U+DC00>", SafeText.Escape("x\ud800y\udc00"));
        Check.Equal("<U+E0041>", SafeText.Escape(char.ConvertFromUtf32(0xE0041))); // An invisible tag character.
    }

    private static void SizesReadLikeExplorers()
    {
        Check.Equal("0 bytes", SafeText.Size(0));
        Check.Equal("1 byte", SafeText.Size(1));
        Check.Equal("1,023 bytes", SafeText.Size(1023));
        Check.Equal("1.5 KB (1,536 bytes)", SafeText.Size(1536));
        Check.Equal("1.0 MB (1,048,575 bytes)", SafeText.Size(1_048_575)); // Not "1024.0 KB".
        Check.Equal("8.0 EB (9,223,372,036,854,775,807 bytes)", SafeText.Size(long.MaxValue));
    }

    private static void WrongUsageExplains()
    {
        foreach (string[] args in new string[][] { [], ["size"], ["status", "x"], ["rebuild"], ["rebuild", "T"], ["rebuild", @"T:\x"], ["rebuild", "1:"], ["rebuild", "T:", "U:"], ["show-sizes", "everybody"], ["show-sizes", "everyone", "yes"], ["show-sizes", "administrators", "--yes"], ["SIZE", "x"] })
        {
            (int code, string output, string error) = Run("unused", args);
            Check.True(code == 2 && output.Length == 0 && error.Contains("foldersize status", StringComparison.Ordinal));
        }

        Check.Equal(0, Run("unused", "--help").Code);
    }

    private static void ShowingToEveryoneNeedsAYes()
    {
        bool setting = false;
        int writes = 0;
        bool administrator = true;
        (int, string, string) Ask(string? answer, params string[] args)
        {
            using var output = new StringWriter { NewLine = "\n" };
            using var error = new StringWriter { NewLine = "\n" };
            using StringReader? input = answer is null ? null : new StringReader(answer);
            var command = new ShowSizes(() => setting, () => administrator, value =>
            {
                setting = value;
                writes++;
            });
            int code = command.RunAsync(args, input, output, error).GetAwaiter().GetResult();
            return (code, output.ToString(), error.ToString());
        }

        const string everyone = "Folder sizes are shown to everyone who signs in to this computer.\n";
        const string administrators = "Folder sizes are shown to administrators only.\n";
        Check.Equal((0, administrators, string.Empty), Ask(null));
        foreach (string? answer in new[] { string.Empty, "\n", "y\n", "no\n", "yes please\n", null }) // The first is a closed input, the last a script.
        {
            (int code, string output, _) = Ask(answer, "everyone");
            Check.True(code == 1 && writes == 0 && !setting && output.StartsWith(ShowSizes.Explanation, StringComparison.Ordinal), output);
        }

        (int done, string text, _) = Ask(" Yes \n", "everyone");
        Check.True(done == 0 && setting && writes == 1 && text.EndsWith(everyone, StringComparison.Ordinal), text);
        Check.Equal((0, everyone, string.Empty), Ask(null));
        Check.Equal((0, administrators, string.Empty), Ask(null, "administrators")); // Off without a question.
        Check.Equal((0, everyone, string.Empty), Ask(null, "everyone", "--yes"));

        administrator = false;
        writes = 0;
        foreach (string[] args in new string[][] { ["everyone"], ["everyone", "--yes"], ["administrators"] })
        {
            (int code, string output, string error) = Ask("yes\n", args);
            Check.True(code == 3 && output.Length == 0 && error.StartsWith("Only an administrator", StringComparison.Ordinal) && writes == 0 && setting, output + error);
        }
    }

    private static void ProblemsAreNamed()
    {
        Check.Equal(VolumeProblem.None, VolumeIndexer.ProblemOf(null));
        Check.Equal(VolumeProblem.NoJournal, VolumeIndexer.ProblemOf(new JournalException(JournalProblem.NotActive, string.Empty)));
        Check.Equal(VolumeProblem.Other, VolumeIndexer.ProblemOf(new JournalException(JournalProblem.Reset, string.Empty)));
        Check.Equal(VolumeProblem.NotATestVolume, VolumeIndexer.ProblemOf(new NotSupportedException()));
        Check.Equal(VolumeProblem.Other, VolumeIndexer.ProblemOf(new IOException()));
        Check.Equal(VolumeProblem.LowSpace, VolumeIndexer.ProblemOf(new LowDiskSpaceException()));
    }

    private static void PrintsSizes()
    {
        using var f = new Fixture();
        string a = f.Folder("a", 1536);
        string b = f.Folder("b", 7);
        Check.Equal((0, $"{a}: 1.5 KB (1,536 bytes)\n{b}\\: 7 bytes\n", string.Empty), Run(f.PipeName, "size", a, b + "\\"));
        (int code, string output, _) = Run(f.PipeName, "size", a + "\u202e", "bad\0path", a);
        Check.Equal(1, code);
        string[] lines = output.Split('\n');
        Check.True(lines[0].StartsWith(a + "<U+202E>: no size", StringComparison.Ordinal) && lines[1].StartsWith("bad<U+0000>path: no size", StringComparison.Ordinal), output);
        Check.Equal($"{a}: 1.5 KB (1,536 bytes)", lines[2]);

        // Given relative to the current folder, as people type it.
        string before = Environment.CurrentDirectory;
        try
        {
            Environment.CurrentDirectory = f.Root;
            Check.Equal("b: 7 bytes\n", Run(f.PipeName, "size", "b").Output);
        }
        finally
        {
            Environment.CurrentDirectory = before;
        }
    }

    private static void PrintsStatus()
    {
        using var f = new Fixture();
        Check.Equal((0, "Service: running\nFolder sizes: shown to you\nDrives: none are set up\n", string.Empty), Run(f.PipeName, "status"));
        f.Totals.Volumes = [new('C', VolumeStatus.Ready, 0), new('D', VolumeStatus.Building, 0), new('E', VolumeStatus.Unavailable, VolumeProblem.NoJournal)];
        string output = Run(f.PipeName, "status").Output;
        Check.True(output.Contains("Drive C:\\ up to date\nDrive D:\\ being indexed\nDrive E:\\ unavailable: the drive has no change journal", StringComparison.Ordinal), output);
    }

    private static void AsksForRebuild()
    {
        using var f = new Fixture();
        f.Totals.Volumes = [new('T', VolumeStatus.Ready, 0)];
        foreach (string drive in new[] { "T:", "t:", @"T:\" })
        {
            (int code, string output, string error) = Run(f.PipeName, "rebuild", drive);
            Check.True(code == 0 && output.StartsWith(@"Drive T:\ is being indexed again.", StringComparison.Ordinal) && error.Length == 0, output + error);
        }

        (int other, _, string refusal) = Run(f.PipeName, "rebuild", "U:");
        Check.True(other == 1 && refusal.Contains(@"does not index drive U:\", StringComparison.Ordinal), refusal);
        Check.Equal("TTTU", string.Concat(f.Totals.Rebuilds));
    }

    private static void ReportsMissingAndFalseService()
    {
        (int code, string output, string error) = Run("foldersize-test-" + Guid.NewGuid().ToString("N"), "status");
        Check.True(code == 3 && output.Length == 0 && error.Contains("not running", StringComparison.Ordinal), error);
        PipeTests.WithFalseService(name =>
        {
            (code, output, error) = Run(name, "size", @"C:\");
            Check.True(code == 3 && output.Length == 0 && error.Contains("posing", StringComparison.Ordinal), error);
        });
    }
}
