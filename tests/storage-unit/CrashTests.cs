// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using FolderSize.Tests.Shared;

namespace FolderSize.Storage.Tests;

/// <summary>
/// Crash and recovery (brief step 7). A child copy of this program works on an index in a
/// loop and is killed with TerminateProcess (<see cref="Process.Kill()"/>) at a random
/// moment. After every kill the parent checks, with no repair step in between:
/// <list type="bullet">
/// <item>the published index opens and its invariant holds;</item>
/// <item>its contents are exactly the model after the number of updates its checkpoint
/// records (update runs), or exactly one complete published build (publish runs).</item>
/// </list>
/// This proves atomicity against a process crash. It does not prove durability against
/// power loss: the operating system's cache survives a killed process.
/// </summary>
internal static class CrashTests
{
    public const int InitialDirectories = 40;
    public const int InitialFiles = 300;

    public static int Kills { get; set; } = 25;

    public static IEnumerable<(string, Action)> All()
    {
        yield return (nameof(KilledUpdatesLeaveOldOrNewState), KilledUpdatesLeaveOldOrNewState);
        yield return (nameof(KilledBuildsAndPublishesLeaveOneCompleteGeneration), KilledBuildsAndPublishesLeaveOneCompleteGeneration);
    }

    /// <summary>Entry point for the child: "child-apply dir seed" or "child-publish dir seed".</summary>
    public static int Child(string mode, string directory, int seed)
    {
        var dir = new IndexDirectory(directory, "vol");
        if (mode == "child-apply")
        {
            long current = dir.Current() ?? throw new InvalidOperationException("No index.");
            using IndexStore store = IndexStore.Open(dir.PathOf(current));
            Model model = ModelAfter(seed, store.Checkpoint);
            Console.Out.WriteLine("ready");
            Console.Out.Flush();
            for (long step = store.Checkpoint + 1; ; step++)
            {
                List<ulong> touched = model.Mutate();
                store.Apply(touched.Select(model.StateOf).ToList(), step);
            }
        }

        Console.Out.WriteLine("ready");
        Console.Out.Flush();
        for (int i = seed; ; i++)
        {
            var model = new Model(i);
            model.Populate(InitialDirectories, InitialFiles);
            Helpers.BuildAndPublish(dir, model, string.Create(CultureInfo.InvariantCulture, $"model-{i}"));
        }
    }

    /// <summary>The model built from <paramref name="seed"/> after <paramref name="steps"/> updates.</summary>
    public static Model ModelAfter(int seed, long steps)
    {
        var model = new Model(seed);
        model.Populate(InitialDirectories, InitialFiles);
        for (long s = 0; s < steps; s++)
        {
            model.Mutate();
        }

        return model;
    }

    private static void KilledUpdatesLeaveOldOrNewState()
    {
        using var temp = new TempDir();
        const int Seed = 42;
        var dir = new IndexDirectory(temp.Path, "vol");
        Helpers.BuildAndPublish(dir, ModelAfter(Seed, 0));
        var random = new Random(1);
        long lastCheckpoint = 0;
        int progressed = 0;
        for (int k = 0; k < Kills; k++)
        {
            KillAfter("child-apply", temp.Path, Seed, random.Next(1, 250));
            long current = dir.Current() ?? throw new CheckFailedException("no published index after a kill");
            using IndexStore store = IndexStore.Open(dir.PathOf(current));
            long checkpoint = store.Checkpoint;
            Check.True(checkpoint >= lastCheckpoint);
            progressed += checkpoint > lastCheckpoint ? 1 : 0;
            lastCheckpoint = checkpoint;
            Helpers.CheckAgainstModel(store, ModelAfter(Seed, checkpoint));
        }

        Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"    note: {Kills} kills during updates; final checkpoint {lastCheckpoint}; kills that followed progress {progressed}"));
        Check.True(progressed > Kills / 2);
    }

    private static void KilledBuildsAndPublishesLeaveOneCompleteGeneration()
    {
        using var temp = new TempDir();
        var dir = new IndexDirectory(temp.Path, "vol");
        var first = new Model(1000);
        first.Populate(InitialDirectories, InitialFiles);
        Helpers.BuildAndPublish(dir, first, "model-1000");
        var random = new Random(2);
        var publishedSeeds = new HashSet<string>();
        int seed = 1001;
        for (int k = 0; k < Kills; k++)
        {
            KillAfter("child-publish", temp.Path, seed, random.Next(1, 600));
            seed += 1000;
            dir.CleanUp();
            long current = dir.Current() ?? throw new CheckFailedException("no published index after a kill");
            using (IndexStore store = IndexStore.Open(dir.PathOf(current)))
            {
                string provider = store.Provider ?? throw new CheckFailedException("no provider recorded");
                publishedSeeds.Add(provider);
                var model = new Model(int.Parse(provider["model-".Length..], CultureInfo.InvariantCulture));
                model.Populate(InitialDirectories, InitialFiles);
                Helpers.CheckAgainstModel(store, model);
            }

            // Only the published generation and the pointer remain after clean-up.
            string[] left = Directory.GetFiles(temp.Path).Select(Path.GetFileName).ToArray()!;
            Check.True(left.All(f => f == "vol.current" || f!.StartsWith(Path.GetFileName(dir.PathOf(current)), StringComparison.Ordinal)));
        }

        Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"    note: {Kills} kills during builds and publishes; {publishedSeeds.Count} distinct generations were found published after a kill"));
        Check.True(publishedSeeds.Count > 1);
    }

    private static void KillAfter(string mode, string directory, int seed, int milliseconds)
    {
        var start = new ProcessStartInfo(Environment.ProcessPath!)
        {
            UseShellExecute = false,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
        };
        start.ArgumentList.Add(mode);
        start.ArgumentList.Add(directory);
        start.ArgumentList.Add(seed.ToString(CultureInfo.InvariantCulture));
        using Process child = Process.Start(start)!;

        // The delay starts when the child is ready (its model replayed), so the kill lands
        // while it is writing, not while it is still starting up.
        System.Threading.Tasks.Task<string?> ready = child.StandardOutput.ReadLineAsync();
        if (!ready.Wait(TimeSpan.FromSeconds(60)) || ready.Result != "ready")
        {
            child.Kill();
            throw new CheckFailedException($"the child did not report ready: {child.StandardError.ReadToEnd()}");
        }

        if (child.WaitForExit(milliseconds))
        {
            throw new CheckFailedException($"the child exited by itself (code {child.ExitCode}): {child.StandardError.ReadToEnd()}");
        }

        child.Kill();
        child.WaitForExit();
    }
}
