// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.Linq;
using FolderSize.Tests.Shared;

namespace FolderSize.Storage.Tests;

/// <summary>Pending-table transitions (brief step 4).</summary>
internal static class PendingTests
{
    public static IEnumerable<(string, Action)> All()
    {
        yield return (nameof(FailureMarksIncompleteAndResolves), FailureMarksIncompleteAndResolves);
        yield return (nameof(RepeatedFailureDoesNotDoubleCount), RepeatedFailureDoesNotDoubleCount);
        yield return (nameof(UnknownParentMarksRoot), UnknownParentMarksRoot);
        yield return (nameof(DeletedDirectoryHandsMarkersToRoot), DeletedDirectoryHandsMarkersToRoot);
        yield return (nameof(DueOrderAndJournalIdentity), DueOrderAndJournalIdentity);
        yield return (nameof(RandomUpdatesWithFailuresMatchModel), RandomUpdatesWithFailuresMatchModel);
        yield return (nameof(ReusedNameEvictsTheStaleHolder), ReusedNameEvictsTheStaleHolder);
    }

    private static void ReusedNameEvictsTheStaleHolder()
    {
        (TempDir temp, IndexStore store, Model model, ulong a, ulong b) = Setup();
        using (temp)
        using (store)
        {
            // x is "n" in a; then x is renamed to "m" and a new y takes "n". y's state arrives first.
            ulong x = model.NewRef();
            model.Files[x] = (300, [new Link(a, "n")]);
            store.Apply([model.StateOf(x)], 1);
            model.Files[x] = (300, [new Link(a, "m")]);
            ulong y = model.NewRef();
            model.Files[y] = (40, [new Link(a, "n")]);

            ApplyResult r = store.Apply([model.StateOf(y)], 2);
            Check.Equal(1L, store.PendingCount);
            Check.True(!store.GetTotals(a)!.Value.LogicalComplete);
            Check.True(store.Verify().IsConsistent);

            // x's own change arrives: everything is complete and right again.
            store.Apply([model.StateOf(x)], 3);
            Check.Equal(0L, store.PendingCount);
            Helpers.CheckAgainstModel(store, model);
            _ = r;
            _ = b;
        }
    }

    private static (TempDir Temp, IndexStore Store, Model Model, ulong A, ulong B) Setup()
    {
        var temp = new TempDir();
        var model = new Model(11);
        ulong a = model.NewRef();
        ulong b = model.NewRef();
        model.Directories[a] = (Model.RootRef, "a");
        model.Directories[b] = (a, "b");
        model.Files[model.NewRef()] = (100, [new Link(b, "f")]);
        var dir = new IndexDirectory(temp.Path, "vol");
        IndexStore store = IndexStore.Open(dir.PathOf(Helpers.BuildAndPublish(dir, model)));
        return (temp, store, model, a, b);
    }

    private static void FailureMarksIncompleteAndResolves()
    {
        (TempDir temp, IndexStore store, Model model, ulong a, ulong b) = Setup();
        using (temp)
        using (store)
        {
            ulong x = model.NewRef();
            store.Apply([], 10, [new PendingFailure(x, b, "sharing violation", DateTime.UtcNow)]);
            Check.Equal(1L, store.PendingCount);
            Check.True(!store.GetTotals(b)!.Value.LogicalComplete);
            Check.True(!store.GetTotals(a)!.Value.LogicalComplete);
            Check.True(!store.GetTotals(Model.RootRef)!.Value.LogicalComplete);
            Check.Equal(100L, store.GetTotals(Model.RootRef)!.Value.Logical);
            Check.Equal(10L, store.Checkpoint);
            Check.True(store.Verify().IsConsistent);

            // The retry succeeds: the file exists, 50 bytes, in b.
            model.Files[x] = (50, [new Link(b, "x")]);
            store.Apply([model.StateOf(x)], 11);
            Check.Equal(0L, store.PendingCount);
            Helpers.CheckAgainstModel(store, model);
        }
    }

    private static void RepeatedFailureDoesNotDoubleCount()
    {
        (TempDir temp, IndexStore store, Model model, ulong _, ulong b) = Setup();
        using (temp)
        using (store)
        {
            ulong x = model.NewRef();
            store.Apply([], 1, [new PendingFailure(x, b, "e1", DateTime.UtcNow)]);
            store.Apply([], 2, [new PendingFailure(x, b, "e2", DateTime.UtcNow)]);
            Check.Equal(1L, store.GetTotals(b)!.Value.UnknownLogical);
            Check.Equal(2L, store.DuePending(DateTime.MaxValue, 10).Single().Attempts);
            store.Apply([CurrentState.Deleted(x)], 3); // It turned out to be gone.
            Helpers.CheckAgainstModel(store, model);
        }
    }

    private static void UnknownParentMarksRoot()
    {
        (TempDir temp, IndexStore store, Model model, ulong a, ulong _) = Setup();
        using (temp)
        using (store)
        {
            store.Apply([], 1, [new PendingFailure(model.NewRef(), 0x7777, "e", DateTime.UtcNow)]);
            Check.True(!store.GetTotals(Model.RootRef)!.Value.LogicalComplete);
            Check.True(store.GetTotals(a)!.Value.LogicalComplete);
            Check.True(store.Verify().IsConsistent);
        }
    }

    private static void DeletedDirectoryHandsMarkersToRoot()
    {
        (TempDir temp, IndexStore store, Model model, ulong a, ulong b) = Setup();
        using (temp)
        using (store)
        {
            ulong c = model.NewRef();
            model.Directories[c] = (a, "c");
            store.Apply([model.StateOf(c)], 1);
            ulong x = model.NewRef();
            store.Apply([], 2, [new PendingFailure(x, c, "e", DateTime.UtcNow)]);
            model.Directories.Remove(c);
            store.Apply([CurrentState.Deleted(c)], 3);
            Check.True(!store.GetTotals(Model.RootRef)!.Value.LogicalComplete);
            Check.True(store.GetTotals(a)!.Value.LogicalComplete);
            Check.True(store.Verify().IsConsistent);
            store.Apply([CurrentState.Deleted(x)], 4);
            Helpers.CheckAgainstModel(store, model);
        }
    }

    private static void DueOrderAndJournalIdentity()
    {
        (TempDir temp, IndexStore store, Model model, ulong _, ulong b) = Setup();
        using (temp)
        using (store)
        {
            Check.Equal((ulong?)null, store.JournalId);
            store.SetJournal(0xABCD, 777);
            Check.Equal((ulong?)0xABCDUL, store.JournalId);
            Check.Equal(777L, store.Checkpoint);
            DateTime now = DateTime.UtcNow;
            ulong late = model.NewRef();
            ulong early = model.NewRef();
            store.Apply([], 800, [new PendingFailure(late, b, "e", now.AddMinutes(10)), new PendingFailure(early, b, "e", now.AddSeconds(-1))]);
            Check.Equal(early, store.DuePending(now, 10).Single().Reference);
            Check.Equal(2, store.DuePending(DateTime.MaxValue, 10).Count);
            Check.Throws<ArgumentException>(() => store.Apply([CurrentState.Deleted(early)], 801, [new PendingFailure(early, b, "e", now)]));
        }
    }

    private static void RandomUpdatesWithFailuresMatchModel()
    {
        for (int seed = 12; seed < 17; seed++)
        {
            RandomUpdatesWithFailures(seed);
        }
    }

    private static void RandomUpdatesWithFailures(int seed)
    {
        using var temp = new TempDir();
        var model = new Model(seed);
        model.Populate(30, 200);
        var dir = new IndexDirectory(temp.Path, "vol");
        using IndexStore store = IndexStore.Open(dir.PathOf(Helpers.BuildAndPublish(dir, model)));
        var random = new Random(seed * 7);
        for (int step = 1; step <= 400; step++)
        {
            List<ulong> touched = model.Mutate();

            // A third of the time the re-query of this batch "fails"; a quarter of the other
            // batches retry everything pending (the store may also defer moves by itself).
            if (touched.Count > 0 && random.Next(3) == 0)
            {
                store.Apply([], step, touched.Select(r => new PendingFailure(r, Model.RootRef, "simulated", DateTime.UtcNow)).ToList());
            }
            else
            {
                IEnumerable<ulong> retries = random.Next(4) == 0 ? store.DuePending(DateTime.MaxValue, 100_000).Select(p => p.Reference) : [];
                var all = touched.Union(retries).Distinct().ToList();
                store.Apply(all.Select(model.StateOf).ToList(), step);
            }

            Check.True(store.Verify().IsConsistent);
        }

        // Once every pending identity is re-read, nothing stays pending and the index equals the model.
        for (int round = 0; round < 5 && store.PendingCount > 0; round++)
        {
            store.Apply(store.DuePending(DateTime.MaxValue, 100_000).Select(p => model.StateOf(p.Reference)).ToList(), 401 + round);
        }

        Check.Equal(0L, store.PendingCount);
        Helpers.CheckAgainstModel(store, model);
    }
}
