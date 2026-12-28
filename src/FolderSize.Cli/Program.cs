// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.ComponentModel;
using System.IO;
using System.Security;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FolderSize.Ipc;

namespace FolderSize.Cli;

/// <summary>
/// <c>foldersize size FOLDER...</c>, <c>status</c>, <c>rebuild DRIVE</c> and <c>show-sizes</c>.
/// Exit codes: 0 done, 1 a folder has no size, the drive is not indexed or nothing was changed, 2 wrong usage, 3 no answer or refused.
/// </summary>
internal static class Program
{
    internal const int Done = 0;
    internal const int NoSize = 1;
    internal const int WrongUsage = 2;
    internal const int NotDone = 1;
    internal const int NoAnswer = 3;

    internal const string NeedsAdministrator = "Only an administrator can do this. Open the terminal with \"Run as administrator\" and try again.";

    private const string Usage = """
        Shows folder sizes from the FolderSize service.

          foldersize size FOLDER...   the size of each folder
          foldersize status           whether the service works, and for which drives
          foldersize rebuild DRIVE    throws away the index of a drive, such as D:, and builds a
                                      new one; needs a terminal opened as administrator
          foldersize show-sizes       who sees folder sizes on this computer
          foldersize show-sizes everyone [--yes]
          foldersize show-sizes administrators
                                      changes it; needs a terminal opened as administrator.
                                      --yes turns it on without asking

        Exit codes: 0 done, 1 a folder has no size, the drive is not indexed or nothing was
        changed, 2 wrong usage, 3 the service did not answer, or this was refused.
        """;

    private static readonly TimeSpan ConnectLimit = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan AnswerLimit = TimeSpan.FromSeconds(10);

    public static async Task<int> Main(string[] args)
    {
        // Names can hold any character; the console's own code page usually cannot show them.
        Encoding? before = null;
        if (!Console.IsOutputRedirected)
        {
            before = Console.OutputEncoding;
            Console.OutputEncoding = Encoding.UTF8;
        }

        try
        {
            return await RunAsync(args, Console.Out, Console.Error, Protocol.PipeName, Console.IsInputRedirected ? null : Console.In).ConfigureAwait(false);
        }
        finally
        {
            if (before is not null)
            {
                Console.OutputEncoding = before; // It belongs to the window, not to this program.
            }
        }
    }

    /// <summary>The whole program, apart from the console.</summary>
    internal static async Task<int> RunAsync(string[] args, TextWriter output, TextWriter error, string pipeName, TextReader? input = null)
    {
        switch (args)
        {
            case ["size", _, ..]:
            case ["status"]:
            case ["rebuild", [>= 'A' and <= 'Z' or >= 'a' and <= 'z', ':'] or [>= 'A' and <= 'Z' or >= 'a' and <= 'z', ':', '\\']]:
                break;
            case ["show-sizes"]:
            case ["show-sizes", "everyone" or "administrators"]:
            case ["show-sizes", "everyone", "--yes"]:
                return await new ShowSizes(DisclosureSetting.Read, DisclosureSetting.CanWrite, DisclosureSetting.Write).RunAsync(args[1..], input, output, error).ConfigureAwait(false);
            case ["help" or "--help" or "-h" or "/?"]:
                await output.WriteLineAsync(Usage).ConfigureAwait(false);
                return Done;
            default:
                await error.WriteLineAsync(Usage).ConfigureAwait(false);
                return WrongUsage;
        }

        string problem;
        try
        {
            FolderSizeClient client = FolderSizeClient.Connect(ConnectLimit, pipeName);
            await using (client.ConfigureAwait(false))
            {
                return args[0] switch
                {
                    "size" => await SizesAsync(client, args.AsMemory(1), output, error).ConfigureAwait(false),
                    "status" => await StatusAsync(client, output, error).ConfigureAwait(false),
                    _ => await RebuildAsync(client, char.ToUpperInvariant(args[1][0]), output, error).ConfigureAwait(false),
                };
            }
        }
        catch (Win32Exception e)
        {
            problem = e.NativeErrorCode switch
            {
                2 => "The FolderSize service is not running.",
                5 => "Windows did not allow this sign-in to connect to the FolderSize service.",
                231 => "The FolderSize service is busy. Try again.",
                _ => $"Cannot connect to the FolderSize service (error {e.NativeErrorCode}).",
            };
        }
        catch (SecurityException)
        {
            problem = "Another program is posing as the FolderSize service. Nothing was sent to it.";
        }
        catch (OperationCanceledException)
        {
            problem = "The FolderSize service did not answer in time.";
        }
        catch (Exception e) when (e is IOException or InvalidDataException)
        {
            problem = "The connection to the FolderSize service failed.";
        }

        await error.WriteLineAsync(problem).ConfigureAwait(false);
        return NoAnswer;
    }

    private static async Task<int> SizesAsync(FolderSizeClient client, ReadOnlyMemory<string> folders, TextWriter output, TextWriter error)
    {
        int result = Done;
        for (int i = 0; i < folders.Length; i++)
        {
            string given = folders.Span[i];
            string text;
            if (FullPath(given) is not string path)
            {
                text = "no size: not a folder path";
                result = NoSize;
            }
            else
            {
                using var time = new CancellationTokenSource(AnswerLimit);
                Reply reply = await client.GetFolderSizesAsync([path], time.Token).ConfigureAwait(false);
                if (reply.Status != ReplyStatus.Ok)
                {
                    return await RefusedAsync(reply.Status, error).ConfigureAwait(false);
                }

                FolderAnswer answer = reply.Folders[0];
                text = answer.Status switch
                {
                    FolderStatus.Ready => SafeText.Size(answer.Bytes),
                    FolderStatus.Unknown => "no size: part of the folder could not be read",
                    FolderStatus.Pending => "no size yet: the drive is being indexed",
                    FolderStatus.Busy => "no size: opening the folder took too long; try again",
                    _ => "no size: it does not exist, you cannot open it, or it is not indexed",
                };
                result = answer.Status == FolderStatus.Ready ? result : NoSize;
            }

            await output.WriteLineAsync($"{SafeText.Escape(given)}: {text}").ConfigureAwait(false);
        }

        return result;
    }

    private static async Task<int> StatusAsync(FolderSizeClient client, TextWriter output, TextWriter error)
    {
        using var time = new CancellationTokenSource(AnswerLimit);
        ServiceReport report = await client.GetStatusAsync(time.Token).ConfigureAwait(false);
        if (report.Status != ReplyStatus.Ok)
        {
            return await RefusedAsync(report.Status, error).ConfigureAwait(false);
        }

        await output.WriteLineAsync("Service: running").ConfigureAwait(false);
        await output.WriteLineAsync(report.ShowsSizes
            ? "Folder sizes: shown to you"
            : "Folder sizes: not shown to you; an administrator can turn them on for everyone").ConfigureAwait(false);
        if (report.Volumes.Count == 0)
        {
            await output.WriteLineAsync("Drives: none are set up").ConfigureAwait(false);
        }

        foreach (VolumeReport volume in report.Volumes)
        {
            string text = volume.Status switch
            {
                VolumeStatus.Ready => "up to date",
                VolumeStatus.Building => "being indexed",
                _ => volume.Problem switch
                {
                    VolumeProblem.NoJournal => "unavailable: the drive has no change journal; an administrator must create one",
                    VolumeProblem.NotATestVolume => "unavailable: only test drives are indexed in this version",
                    VolumeProblem.LowSpace => "unavailable: too little free space on the drive that holds the index; it resumes by itself",
                    VolumeProblem.Other => "unavailable: see the Application event log, source FolderSize",
                    _ => "unavailable",
                },
            };
            await output.WriteLineAsync($@"Drive {volume.Letter}:\ {text}").ConfigureAwait(false);
        }

        return Done;
    }

    private static async Task<int> RebuildAsync(FolderSizeClient client, char letter, TextWriter output, TextWriter error)
    {
        using var time = new CancellationTokenSource(AnswerLimit);
        ReplyStatus status = await client.RebuildAsync(letter, time.Token).ConfigureAwait(false);
        switch (status)
        {
            case ReplyStatus.Ok:
                await output.WriteLineAsync($@"Drive {letter}:\ is being indexed again. It has no sizes until that is done; ""foldersize status"" shows when.").ConfigureAwait(false);
                return Done;
            case ReplyStatus.NotIndexed:
                await error.WriteLineAsync($@"The FolderSize service does not index drive {letter}:\.").ConfigureAwait(false);
                return NoSize;
            case ReplyStatus.NotPermitted:
                await error.WriteLineAsync(NeedsAdministrator).ConfigureAwait(false);
                return NoAnswer;
            default:
                return await RefusedAsync(status, error).ConfigureAwait(false);
        }
    }

    private static async Task<int> RefusedAsync(ReplyStatus status, TextWriter error)
    {
        await error.WriteLineAsync(status switch
        {
            ReplyStatus.NotPermitted => "The FolderSize service does not show this to you. An administrator can turn folder sizes on for everyone.",
            ReplyStatus.WrongVersion => "The FolderSize service is a different version from this program.",
            ReplyStatus.Busy => "You have too many connections to the FolderSize service. Try again.",
            _ => "The FolderSize service did not accept the request.",
        }).ConfigureAwait(false);
        return NoAnswer;
    }

    private static string? FullPath(string given)
    {
        const int longest = 32_000; // Windows allows 32,767 characters; a request has to fit a message.
        try
        {
            string path = Path.GetFullPath(given);
            return path.Length <= longest ? path : null;
        }
        catch (Exception e) when (e is ArgumentException or IOException or NotSupportedException)
        {
            return null;
        }
    }
}
