// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.IO;
using System.Security;
using System.Threading.Tasks;

namespace FolderSize.Cli;

/// <summary><c>foldersize show-sizes</c>: reads or changes who sees folder sizes. It does not need the service.</summary>
/// <param name="read">Reads the setting.</param>
/// <param name="canWrite">Whether this program may change it.</param>
/// <param name="write">Changes it.</param>
internal sealed class ShowSizes(Func<bool> read, Func<bool> canWrite, Action<bool> write)
{
    // The maintainer's wording for the installer (threat model, section 8, decision 2). Keep them the same.
    internal const string Explanation =
        "A folder's size includes files the person isn't allowed to open. For example, someone could work out how much another user stores on this computer, and see when it changes. They can't see file names or open the files.";

    /// <summary>Runs the command.</summary>
    /// <param name="args">What follows <c>show-sizes</c>, already checked.</param>
    /// <param name="input">Where the answer to a question comes from, or null when nobody can be asked.</param>
    /// <param name="output">For the result.</param>
    /// <param name="error">For problems.</param>
    /// <returns>The exit code.</returns>
    public async Task<int> RunAsync(string[] args, TextReader? input, TextWriter output, TextWriter error)
    {
        if (args.Length == 0)
        {
            await output.WriteLineAsync(Describe(read())).ConfigureAwait(false);
            return Program.Done;
        }

        bool everyone = args[0] == "everyone";
        if (!canWrite())
        {
            await error.WriteLineAsync(Program.NeedsAdministrator).ConfigureAwait(false);
            return Program.NoAnswer;
        }

        // Turning it off never needs a question. Turning it on without one has to be asked for by name.
        if (everyone && args.Length == 1)
        {
            await output.WriteLineAsync(Explanation).ConfigureAwait(false);
            if (input is null)
            {
                await error.WriteLineAsync("Nothing was changed. To turn this on from a script, add --yes.").ConfigureAwait(false);
                return Program.NotDone;
            }

            await output.WriteAsync("Let everyone who signs in to this computer see folder sizes? Type yes to turn it on: ").ConfigureAwait(false);
            await output.FlushAsync().ConfigureAwait(false);
            string? answer = await input.ReadLineAsync().ConfigureAwait(false);
            if (!string.Equals(answer?.Trim(), "yes", StringComparison.OrdinalIgnoreCase))
            {
                await output.WriteLineAsync("Nothing was changed.").ConfigureAwait(false);
                return Program.NotDone;
            }
        }

        try
        {
            write(everyone);
        }
        catch (Exception e) when (e is UnauthorizedAccessException or SecurityException)
        {
            await error.WriteLineAsync(Program.NeedsAdministrator).ConfigureAwait(false);
            return Program.NoAnswer;
        }
        catch (IOException)
        {
            await error.WriteLineAsync("The setting could not be stored.").ConfigureAwait(false);
            return Program.NoAnswer;
        }

        await output.WriteLineAsync(Describe(read())).ConfigureAwait(false); // As stored, not as asked for.
        return Program.Done;
    }

    private static string Describe(bool everyone) => everyone
        ? "Folder sizes are shown to everyone who signs in to this computer."
        : "Folder sizes are shown to administrators only.";
}
