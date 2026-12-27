// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.Linq;
using FolderSize.Tests.Shared;

namespace FolderSize.Storage.Tests;

/// <summary>
/// Files that claim sizes no disk holds, as sparse files can, whose sums pass 64 bits. They
/// must not stop a build or an update, and must leave exact totals behind when they go.
/// </summary>
internal static class HugeSizeTests
{
    public static IEnumerable<(string, Action)> All()
    {
        yield return (nameof(HugeFilesHideOnlyTheirOwnAncestors), HugeFilesHideOnlyTheirOwnAncestors);
        yield return (nameof(HugeAllocationsAreSummedToo), HugeAllocationsAreSummedToo);
        yield return (nameof(RandomHugeUpdatesMatchModel), RandomHugeUpdatesMatchModel);
    }

    private static void HugeFilesHideOnlyTheirOwnAncestors()
    {
        using var temp = new TempDir();
        var model = new Model(21);
        ulong attack = model.NewRef();
        ulong sibling = model.NewRef();
        model.Directories[attack] = (Model.RootRef, "attack");
        model.Directories[sibling] = (Model.RootRef, "sibling");
        model.Files[model.NewRef()] = (100, [new Link(sibling, "f")]);

        // One file, many hard links: the cheapest way past 64 bits.
        ulong huge = model.NewRef();
        model.Files[huge] = (long.MaxValue, [.. Enumerable.Range(0, 1000).Select(i => new Link(attack, "h" + i))]);

        var dir = new IndexDirectory(temp.Path, "vol");
        using IndexStore store = IndexStore.Open(dir.PathOf(Helpers.BuildAndPublish(dir, model)));
        Helpers.CheckAgainstModel(store, model);
        Check.Equal<long?>(null, store.GetTotals(Model.RootRef)!.Value.LogicalSize);
        Check.Equal<long?>(100, store.GetTotals(sibling)!.Value.LogicalSize);

        // Moving and deleting the directory's contents carries the sum with it exactly.
        model.Directories[attack] = (sibling, "attack");
        store.Apply([model.StateOf(attack)], 1);
        Helpers.CheckAgainstModel(store, model);
        Check.Equal<long?>(null, store.GetTotals(sibling)!.Value.LogicalSize);

        model.Files.Remove(huge);
        store.Apply([model.StateOf(huge)], 2);
        Helpers.CheckAgainstModel(store, model);
        Check.Equal<long?>(100, store.GetTotals(Model.RootRef)!.Value.LogicalSize);

        // The same by update rather than by build.
        model.Files[huge] = (long.MaxValue, [new Link(attack, "a"), new Link(attack, "b"), new Link(attack, "c")]);
        store.Apply([model.StateOf(huge)], 3);
        Helpers.CheckAgainstModel(store, model);
        Check.Equal<long?>(null, store.GetTotals(Model.RootRef)!.Value.LogicalSize);
    }

    private static void HugeAllocationsAreSummedToo()
    {
        using var temp = new TempDir();
        var model = new Model(22);
        ulong a = model.NewRef();
        ulong b = model.NewRef();
        model.Files[a] = (1, [new Link(Model.RootRef, "a")]);
        model.Files[b] = (1, [new Link(Model.RootRef, "b")]);
        var dir = new IndexDirectory(temp.Path, "vol");
        using IndexStore store = IndexStore.Open(dir.PathOf(Helpers.BuildAndPublish(dir, model)));
        store.Apply([model.StateOf(a) with { Allocated = long.MaxValue }, model.StateOf(b) with { Allocated = long.MaxValue }], 1);
        Check.Equal((Int128)long.MaxValue * 2, store.GetTotals(Model.RootRef)!.Value.Allocated);
        Check.Equal<long?>(2, store.GetTotals(Model.RootRef)!.Value.LogicalSize); // The logical total is still known.
        Check.True(store.Verify().IsConsistent);
        store.Apply([model.StateOf(a), model.StateOf(b)], 2);
        Check.Equal((Int128)8192, store.GetTotals(Model.RootRef)!.Value.Allocated);
    }

    private static void RandomHugeUpdatesMatchModel()
    {
        for (int seed = 1; seed <= 3; seed++)
        {
            using var temp = new TempDir();
            var model = new Model(seed) { HugeOneIn = 5 };
            model.Populate(20, 60);
            var dir = new IndexDirectory(temp.Path, "vol");
            using IndexStore store = IndexStore.Open(dir.PathOf(Helpers.BuildAndPublish(dir, model)));
            Helpers.CheckAgainstModel(store, model);
            for (int i = 1; i <= 150; i++)
            {
                store.Apply([.. model.Mutate().Select(model.StateOf)], i);
                Helpers.CheckAgainstModel(store, model);
            }
        }
    }
}
