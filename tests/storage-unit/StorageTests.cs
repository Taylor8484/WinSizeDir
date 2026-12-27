// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FolderSize.Indexing;
using FolderSize.Tests.Shared;

namespace FolderSize.Storage.Tests;

/// <summary>A temporary directory, deleted afterwards.</summary>
internal sealed class TempDir : IDisposable
{
    public TempDir() => Path = Directory.CreateTempSubdirectory("foldersize-storage-").FullName;

    public string Path { get; }

    public void Dispose()
    {
        try
        {
            Directory.Delete(Path, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}

/// <summary>Helpers shared by the tests.</summary>
internal static class Helpers
{
    /// <summary>Builds and publishes a generation from <paramref name="model"/>.</summary>
    public static long BuildAndPublish(IndexDirectory dir, Model model, string provider = "model")
    {
        long g = dir.NextGeneration();
        using (var builder = new IndexBuilder(dir.PathOf(g), provider))
        {
            model.Emit(builder);
            builder.Finish(g);
        }

        dir.Publish(g);
        return g;
    }

    /// <summary>Checks the store's invariant and every total against the model.</summary>
    public static void CheckAgainstModel(IndexStore store, Model model)
    {
        VerifyResult v = store.Verify();
        Check.True(v.IsConsistent);
        foreach ((ulong d, (Int128 logical, bool complete)) in model.ExpectedTotals())
        {
            Totals? t = store.GetTotals(d);
            Check.True(t is not null);
            Check.Equal(logical, t!.Value.Logical);
            Check.Equal(complete, t.Value.LogicalComplete);
        }
    }
}

/// <summary>Identity, arithmetic and calculator tests.</summary>
internal static class BasicTests
{
    public static IEnumerable<(string, Action)> All()
    {
        yield return (nameof(ReferencesRoundTripLosslessly), ReferencesRoundTripLosslessly);
        yield return (nameof(WideIdentitiesAreNotTruncated), WideIdentitiesAreNotTruncated);
        yield return (nameof(ContributionsFollowTheRules), ContributionsFollowTheRules);
        yield return (nameof(TotalsArithmeticIsChecked), TotalsArithmeticIsChecked);
        yield return (nameof(CalculatorSumsTreesAndFindsOrphans), CalculatorSumsTreesAndFindsOrphans);
        yield return (nameof(CalculatorRejectsNonTrees), CalculatorRejectsNonTrees);
    }

    private static void ReferencesRoundTripLosslessly()
    {
        foreach (ulong r in new ulong[] { 0, 5, 0x0005_0000_0000_0005, 0x7FFF_FFFF_FFFF_FFFF, 0x8000_0000_0000_0000, 0xFFFF_FFFF_FFFF_FFFF, 0x8001_0000_0012_3456 })
        {
            Check.Equal(r, FileReferences.FromStored(FileReferences.ToStored(r)));
        }

        Check.True(FileReferences.ToStored(0xFFFF_0000_0000_0010) < 0);
        Check.Equal(0x10UL, FileReferences.RecordNumber(0xFFFF_0000_0000_0010));
        Check.Equal((ushort)0xFFFF, FileReferences.SequenceNumber(0xFFFF_0000_0000_0010));
    }

    private static void WideIdentitiesAreNotTruncated()
    {
        Check.True(FileReferences.TryFromFileId128(new FileId128(0x0001_0000_0000_0040, 0), out ulong r));
        Check.Equal(0x0001_0000_0000_0040UL, r);
        Check.True(!FileReferences.TryFromFileId128(new FileId128(1, 1), out _));
        Check.Throws<ArgumentException>(() => FileReferences.FromFileId128(new FileId128(1, 0x100)));
    }

    private static void ContributionsFollowTheRules()
    {
        Check.Equal(new Totals(10, 4096, 0, 0, 0), Totals.OfEntry(EntryKind.File, 10, 4096));
        Check.Equal(new Totals(0, 4096, 1, 0, 0), Totals.OfEntry(EntryKind.File, null, 4096));
        Check.Equal(new Totals(0, 0, 1, 1, 0), Totals.OfEntry(EntryKind.File, null, null));
        Check.Equal(new Totals(7, 0, 0, 0, 0), Totals.OfEntry(EntryKind.FileOtherReparsePoint, 7, 0));
        Check.Equal(new Totals(0, 96, 0, 0, 0), Totals.OfEntry(EntryKind.FileLinkReparsePoint, 0, 96));
        Check.Equal(Totals.Zero, Totals.OfEntry(EntryKind.Directory, 4096, 4096));
        Check.Equal(new Totals(0, 0, 0, 0, 0), Totals.OfEntry(EntryKind.DirectoryReparsePoint, 0, 0));
        Check.True(!new Totals(0, 0, 1, 0, 0).LogicalComplete);
        Check.True(!new Totals(0, 0, 0, 0, 1).LogicalComplete);
        Check.True(new Totals(5, 5, 0, 9, 0).LogicalComplete);
    }

    private static void TotalsArithmeticIsChecked()
    {
        Check.Throws<OverflowException>(() => _ = new Totals(0, 0, long.MaxValue, 0, 0) + new Totals(0, 0, 1, 0, 0));

        // Byte sums stay exact past 64 bits, but are not offered as a size.
        var most = new Totals(long.MaxValue, 0, 0, 0, 0);
        var one = new Totals(1, 0, 0, 0, 0);
        Check.Equal<long?>(long.MaxValue, most.LogicalSize);
        Check.True(!(most + one).LogicalComplete);
        Check.Equal<long?>(null, (most + one).LogicalSize);
        Check.Equal(most, most + one - one);
        Check.True(!(Totals.Zero - new Totals(1, 0, 0, 0, 0)).IsValid);
    }

    private static void CalculatorSumsTreesAndFindsOrphans()
    {
        var c = new TotalsCalculator();
        c.AddDirectory(10, 5);
        c.AddDirectory(11, 10);
        c.AddContribution(11, new Totals(100, 0, 0, 0, 0));
        c.AddContribution(10, new Totals(1, 0, 1, 0, 0));
        c.AddContribution(5, new Totals(2, 0, 0, 0, 0));
        c.AddDirectory(20, 99); // Parent unknown: an orphan subtree.
        c.AddContribution(20, new Totals(7, 0, 0, 0, 0));
        c.AddContribution(98, new Totals(3, 0, 0, 0, 0)); // A file in no known directory.
        (Dictionary<ulong, Totals> t, List<ulong> orphans) = c.Compute(5);
        Check.Equal(103L, t[5].Logical);
        Check.Equal(1L, t[5].UnknownLogical);
        Check.Equal(101L, t[10].Logical);
        Check.Equal(100L, t[11].Logical);
        Check.Equal(1, orphans.Count);
        Check.Equal(7L, t[20].Logical);
        Check.Equal(1L, c.UnattachedEntries);
    }

    private static void CalculatorRejectsNonTrees()
    {
        var c = new TotalsCalculator();
        c.AddDirectory(10, 5);
        Check.Throws<InvalidOperationException>(() => c.AddDirectory(10, 6));
        var loop = new TotalsCalculator();
        loop.AddDirectory(5, 10);
        loop.AddDirectory(10, 5);
        Check.Throws<InvalidOperationException>(() => loop.Compute(5));
    }
}

/// <summary>Build, publish and update tests against the model.</summary>
internal static class StoreTests
{
    public static IEnumerable<(string, Action)> All()
    {
        yield return (nameof(BuildMatchesModel), BuildMatchesModel);
        yield return (nameof(HardLinksCountPerEntry), HardLinksCountPerEntry);
        yield return (nameof(ConflictingSizesBecomeUnknown), ConflictingSizesBecomeUnknown);
        yield return (nameof(FailedDirectoryIsIncompleteUpTheTree), FailedDirectoryIsIncompleteUpTheTree);
        yield return (nameof(PublishSwitchesGenerationsAndCleansUp), PublishSwitchesGenerationsAndCleansUp);
        yield return (nameof(UnfinishedStagingIsNeverPublished), UnfinishedStagingIsNeverPublished);
        yield return (nameof(RandomUpdatesMatchModel), RandomUpdatesMatchModel);
        yield return (nameof(ApplyingTwiceChangesNothing), ApplyingTwiceChangesNothing);
        yield return (nameof(BrokenUpdateRollsBack), BrokenUpdateRollsBack);
        yield return (nameof(DirectoryCannotMoveUnderItself), DirectoryCannotMoveUnderItself);
    }

    private static void BuildMatchesModel()
    {
        using var temp = new TempDir();
        var model = new Model(1);
        model.Populate(200, 2000);
        var dir = new IndexDirectory(temp.Path, "vol");
        long g = Helpers.BuildAndPublish(dir, model);
        using IndexStore store = IndexStore.Open(dir.PathOf(g));
        Helpers.CheckAgainstModel(store, model);
    }

    private static void HardLinksCountPerEntry()
    {
        using var temp = new TempDir();
        var model = new Model(2);
        ulong a = model.NewRef();
        ulong b = model.NewRef();
        model.Directories[a] = (Model.RootRef, "a");
        model.Directories[b] = (Model.RootRef, "b");
        model.Files[model.NewRef()] = (4096, [new Link(a, "orig"), new Link(a, "link1"), new Link(b, "link2")]);
        var dir = new IndexDirectory(temp.Path, "vol");
        using IndexStore store = IndexStore.Open(dir.PathOf(Helpers.BuildAndPublish(dir, model)));
        Check.Equal(8192L, store.GetTotals(a)!.Value.Logical);
        Check.Equal(4096L, store.GetTotals(b)!.Value.Logical);
        Check.Equal(12288L, store.GetTotals(Model.RootRef)!.Value.Logical);
    }

    private static void ConflictingSizesBecomeUnknown()
    {
        using var temp = new TempDir();
        var dir = new IndexDirectory(temp.Path, "vol");
        string path = dir.PathOf(1);
        using (var b = new IndexBuilder(path, "test"))
        {
            b.OnRoot(new FileId128(Model.RootRef, 0), 1);
            b.OnRecord(new FsRecord { FileId = new FileId128(0x40, 0), ParentId = new FileId128(Model.RootRef, 0), Name = "x", Attributes = 0x20, EndOfFile = 100 });
            b.OnRecord(new FsRecord { FileId = new FileId128(0x40, 0), ParentId = new FileId128(Model.RootRef, 0), Name = "y", Attributes = 0x20, EndOfFile = 300 });
            BuildResult r = b.Finish(1);
            Check.Equal(1L, r.SizeConflicts);
        }

        dir.Publish(1);
        using IndexStore store = IndexStore.Open(path);
        Totals t = store.GetTotals(Model.RootRef)!.Value;
        Check.Equal(0L, t.Logical);
        Check.Equal(2L, t.UnknownLogical);
        Check.True(!t.LogicalComplete);
    }

    private static void FailedDirectoryIsIncompleteUpTheTree()
    {
        using var temp = new TempDir();
        var model = new Model(3);
        ulong p = model.NewRef();
        ulong denied = model.NewRef();
        ulong sibling = model.NewRef();
        model.Directories[p] = (Model.RootRef, "p");
        model.Directories[denied] = (p, "denied");
        model.Directories[sibling] = (Model.RootRef, "s");
        var dir = new IndexDirectory(temp.Path, "vol");
        using (var b = new IndexBuilder(dir.PathOf(1), "test"))
        {
            model.Emit(b);
            b.OnDirectoryFailure(new FileId128(denied, 0), "p\\denied", 5, "access denied");
            Check.Equal(1L, b.Finish(1).FailedDirectories);
        }

        dir.Publish(1);
        using IndexStore store = IndexStore.Open(dir.PathOf(1));
        Check.True(!store.GetTotals(denied)!.Value.LogicalComplete);
        Check.True(!store.GetTotals(p)!.Value.LogicalComplete);
        Check.True(!store.GetTotals(Model.RootRef)!.Value.LogicalComplete);
        Check.True(store.GetTotals(sibling)!.Value.LogicalComplete);
        Check.True(store.Verify().IsConsistent);
    }

    private static void PublishSwitchesGenerationsAndCleansUp()
    {
        using var temp = new TempDir();
        var model = new Model(4);
        model.Populate(10, 50);
        var dir = new IndexDirectory(temp.Path, "vol");
        Check.Equal((long?)null, dir.Current());
        long g1 = Helpers.BuildAndPublish(dir, model);
        Check.Equal((long?)g1, dir.Current());
        long g2 = Helpers.BuildAndPublish(dir, model);
        Check.Equal((long?)g2, dir.Current());
        Check.True(g2 > g1);
        Check.True(!File.Exists(dir.PathOf(g1)));

        // A leftover staging generation (as after a crash) is deleted, the current one kept.
        long stale = dir.NextGeneration();
        File.WriteAllText(dir.PathOf(stale), "partial");
        File.WriteAllText(dir.PathOf(stale) + "-wal", "partial");
        Check.True(dir.CleanUp() >= 2);
        Check.True(!File.Exists(dir.PathOf(stale)));
        Check.True(File.Exists(dir.PathOf(g2)));

        // A pointer naming a missing or malformed generation means no index.
        File.WriteAllText(dir.PointerPath, "garbage");
        Check.Equal((long?)null, dir.Current());
    }

    private static void UnfinishedStagingIsNeverPublished()
    {
        using var temp = new TempDir();
        var model = new Model(5);
        model.Populate(5, 20);
        var dir = new IndexDirectory(temp.Path, "vol");
        using (var b = new IndexBuilder(dir.PathOf(1), "test"))
        {
            model.Emit(b); // Not finished.
        }

        Check.Throws<InvalidOperationException>(() => dir.Publish(1));
        Check.Throws<InvalidDataException>(() => IndexStore.Open(dir.PathOf(1)).Dispose());
        Check.Equal((long?)null, dir.Current());
    }

    private static void RandomUpdatesMatchModel()
    {
        using var temp = new TempDir();
        var model = new Model(6);
        model.Populate(50, 400);
        var dir = new IndexDirectory(temp.Path, "vol");
        using IndexStore store = IndexStore.Open(dir.PathOf(Helpers.BuildAndPublish(dir, model)));
        for (int step = 1; step <= 600; step++)
        {
            List<ulong> touched = model.Mutate();
            store.Apply(touched.Select(model.StateOf).ToList(), step);
            if (step % 50 == 0)
            {
                Helpers.CheckAgainstModel(store, model);
                Check.Equal((long)step, store.Checkpoint);
            }
        }

        Helpers.CheckAgainstModel(store, model);
    }

    private static void ApplyingTwiceChangesNothing()
    {
        using var temp = new TempDir();
        var model = new Model(7);
        model.Populate(20, 100);
        var dir = new IndexDirectory(temp.Path, "vol");
        using IndexStore store = IndexStore.Open(dir.PathOf(Helpers.BuildAndPublish(dir, model)));
        for (int step = 1; step <= 100; step++)
        {
            var states = model.Mutate().Select(model.StateOf).ToList();
            store.Apply(states, step);
            store.Apply(states, step);
        }

        Helpers.CheckAgainstModel(store, model);

        // Re-applying the state of every object, unchanged, changes nothing either.
        store.Apply(model.Files.Keys.Concat(model.Directories.Keys).Select(model.StateOf).ToList(), 1000);
        Helpers.CheckAgainstModel(store, model);
    }

    private static void BrokenUpdateRollsBack()
    {
        using var temp = new TempDir();
        var model = new Model(8);
        ulong a = model.NewRef();
        model.Directories[a] = (Model.RootRef, "a");
        ulong f = model.NewRef();
        model.Files[f] = (100, [new Link(a, "f")]);
        var dir = new IndexDirectory(temp.Path, "vol");
        using IndexStore store = IndexStore.Open(dir.PathOf(Helpers.BuildAndPublish(dir, model)));

        // Two new directories, each the other's parent, is impossible; the batch fails and
        // nothing in it applies, the file included.
        ulong g = model.NewRef();
        ulong x = model.NewRef();
        ulong y = model.NewRef();
        var bad = new List<CurrentState>
        {
            new(g, true, EntryKind.File, 0x20, 0, 50, 0, [new Link(a, "g")]),
            new(x, true, EntryKind.Directory, 0x10, 0, 0, 0, [new Link(y, "x")]),
            new(y, true, EntryKind.Directory, 0x10, 0, 0, 0, [new Link(x, "y")]),
        };
        Check.Throws<InvalidDataException>(() => store.Apply(bad, 99));
        Check.Equal(0L, store.Checkpoint);
        Check.Equal(100L, store.GetTotals(a)!.Value.Logical);
        Check.True(store.Verify().IsConsistent);

        // A directory reported with two names was caught mid-change: it waits as pending.
        ulong z = model.NewRef();
        ApplyResult r = store.Apply([new CurrentState(z, true, EntryKind.Directory, 0x10, 0, 0, 0, [new Link(a, "p"), new Link(a, "q")])], 100);
        Check.Equal(1L, r.Deferred);
        Check.Equal(1L, store.PendingCount);
        Check.True(!store.GetTotals(a)!.Value.LogicalComplete);
        Check.True(store.Verify().IsConsistent);
    }

    private static void DirectoryCannotMoveUnderItself()
    {
        using var temp = new TempDir();
        var model = new Model(9);
        ulong a = model.NewRef();
        ulong b = model.NewRef();
        model.Directories[a] = (Model.RootRef, "a");
        model.Directories[b] = (a, "b");
        var dir = new IndexDirectory(temp.Path, "vol");
        using IndexStore store = IndexStore.Open(dir.PathOf(Helpers.BuildAndPublish(dir, model)));
        // The stored tree says b is below a, so this move can only be right if a state for a
        // directory between them is still unresolved: it waits as pending and shows incomplete.
        var move = new CurrentState(a, true, EntryKind.Directory, 0x10, 0, 0, 0, [new Link(b, "a")]);
        store.Apply([move], 1);
        Check.Equal(1L, store.PendingCount);
        Check.True(!store.GetTotals(b)!.Value.LogicalComplete);
        Check.True(store.Verify().IsConsistent);
        Check.Equal(model.Directories[a].Parent, Model.RootRef);
    }
}
