// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.Linq;

using FolderSize.Tests.Shared;

namespace FolderSize.Indexing.Tests;

/// <summary>Builds entries for the sink tests.</summary>
internal static class Entries
{
    public static void Dir(IIndexSink sink, FileId128 parent, FileId128 id, string name) =>
        sink.OnRecord(new FsRecord { FileId = id, ParentId = parent, Name = name, Attributes = Win32FileAttributes.Directory });

    public static void File(IIndexSink sink, FileId128 parent, FileId128 id, string name, long size, long allocation = 0) =>
        sink.OnRecord(new FsRecord { FileId = id, ParentId = parent, Name = name, Attributes = 0x20, EndOfFile = size, AllocationSize = allocation });

    public static void Reparse(IIndexSink sink, FileId128 parent, FileId128 id, string name, bool directory, uint tag, long size = 0) =>
        sink.OnRecord(new FsRecord
        {
            FileId = id,
            ParentId = parent,
            Name = name,
            Attributes = Win32FileAttributes.ReparsePoint | (directory ? Win32FileAttributes.Directory : 0x20),
            ReparseTag = tag,
            EndOfFile = size,
        });

    public static FileId128 Id(ulong n) => new(n, 0);

    public static FolderTotal Folder(AggregationResult result, string path) =>
        result.Folders.Single(f => f.Path == path);
}

/// <summary>Tests for <see cref="AccountingRules"/>.</summary>
internal static class AccountingTests
{
    public static IEnumerable<(string, Action)> All()
    {
        yield return (nameof(ClassifiesEveryKind), ClassifiesEveryKind);
        yield return (nameof(OnlyFilesContribute), OnlyFilesContribute);
    }

    private static FsRecord Make(uint attributes, uint tag, long size) =>
        new() { Attributes = attributes, ReparseTag = tag, EndOfFile = size, Name = "n" };

    private static void ClassifiesEveryKind()
    {
        Check.Equal(EntryKind.File, AccountingRules.Classify(Make(0x20, 0, 5)));
        Check.Equal(EntryKind.Directory, AccountingRules.Classify(Make(Win32FileAttributes.Directory, 0, 0)));
        Check.Equal(EntryKind.DirectoryReparsePoint, AccountingRules.Classify(Make(Win32FileAttributes.Directory | Win32FileAttributes.ReparsePoint, ReparseTags.MountPoint, 0)));
        Check.Equal(EntryKind.DirectoryReparsePoint, AccountingRules.Classify(Make(Win32FileAttributes.Directory | Win32FileAttributes.ReparsePoint, 0x9000001A, 0)));
        Check.Equal(EntryKind.FileLinkReparsePoint, AccountingRules.Classify(Make(Win32FileAttributes.ReparsePoint, ReparseTags.Symlink, 0)));
        Check.Equal(EntryKind.FileOtherReparsePoint, AccountingRules.Classify(Make(Win32FileAttributes.ReparsePoint, 0x9000001A, 7)));
    }

    private static void OnlyFilesContribute()
    {
        Check.Equal(5L, AccountingRules.LogicalContribution(Make(0x20, 0, 5)));
        Check.Equal(0L, AccountingRules.LogicalContribution(Make(Win32FileAttributes.Directory, 0, 4096)));
        Check.Equal(0L, AccountingRules.LogicalContribution(Make(Win32FileAttributes.Directory | Win32FileAttributes.ReparsePoint, ReparseTags.MountPoint, 0)));
        Check.Equal(0L, AccountingRules.LogicalContribution(Make(Win32FileAttributes.ReparsePoint, ReparseTags.Symlink, 99)));
        Check.Equal(7L, AccountingRules.LogicalContribution(Make(Win32FileAttributes.ReparsePoint, 0x9000001A, 7)));
    }
}

/// <summary>Tests for <see cref="FolderTotalsSink"/>.</summary>
internal static class AggregationTests
{
    public static IEnumerable<(string, Action)> All()
    {
        yield return (nameof(SumsATree), SumsATree);
        yield return (nameof(CountsHardLinksPerEntry), CountsHardLinksPerEntry);
        yield return (nameof(ReparsePointsContributeNothing), ReparsePointsContributeNothing);
        yield return (nameof(EmptyAndZeroAreKnownZero), EmptyAndZeroAreKnownZero);
        yield return (nameof(FailureMarksAncestorsNotSiblings), FailureMarksAncestorsNotSiblings);
        yield return (nameof(DetectsDisagreeingLinks), DetectsDisagreeingLinks);
        yield return (nameof(OverflowIsAnError), OverflowIsAnError);
        yield return (nameof(DirectoryReachedTwiceIsAnError), DirectoryReachedTwiceIsAnError);
        yield return (nameof(CountsOrphans), CountsOrphans);
        yield return (nameof(RequiresARoot), RequiresARoot);
    }

    private static readonly FileId128 _root = Entries.Id(1);

    private static FolderTotalsSink NewSink()
    {
        var sink = new FolderTotalsSink();
        sink.OnRoot(_root, 42);
        return sink;
    }

    private static void SumsATree()
    {
        FolderTotalsSink sink = NewSink();
        Entries.Dir(sink, _root, Entries.Id(2), "plain");
        Entries.File(sink, _root, Entries.Id(10), "top.bin", 50);
        Entries.File(sink, Entries.Id(2), Entries.Id(11), "a.bin", 1000, 4096);
        Entries.Dir(sink, Entries.Id(2), Entries.Id(3), "sub");
        Entries.File(sink, Entries.Id(3), Entries.Id(12), "c.bin", 3000, 4096);

        AggregationResult r = sink.Compute();
        Check.Equal(3, r.Folders.Count);
        Check.Equal(string.Empty, r.Folders[0].Path);
        Check.Equal(4050L, Entries.Folder(r, string.Empty).TotalLogical);
        Check.Equal(50L, Entries.Folder(r, string.Empty).DirectLogical);
        Check.Equal(4000L, Entries.Folder(r, "plain").TotalLogical);
        Check.Equal(3000L, Entries.Folder(r, "plain\\sub").TotalLogical);
        Check.Equal(8192L, Entries.Folder(r, "plain").TotalAllocated);
        Check.Equal(1L, Entries.Folder(r, "plain").FileEntries);
        Check.True(r.Folders.All(f => f.Complete));
        Check.Equal(0, r.Orphans);
    }

    private static void CountsHardLinksPerEntry()
    {
        FolderTotalsSink sink = NewSink();
        Entries.Dir(sink, _root, Entries.Id(2), "same");
        Entries.Dir(sink, _root, Entries.Id(3), "other");
        FileId128 file = Entries.Id(20);
        Entries.File(sink, Entries.Id(2), file, "orig.bin", 4096);
        Entries.File(sink, Entries.Id(2), file, "link1.bin", 4096);
        Entries.File(sink, Entries.Id(3), file, "link2.bin", 4096);

        AggregationResult r = sink.Compute();
        Check.Equal(8192L, Entries.Folder(r, "same").TotalLogical);
        Check.Equal(4096L, Entries.Folder(r, "other").TotalLogical);
        Check.Equal(12288L, Entries.Folder(r, string.Empty).TotalLogical);
        Check.Equal(1, r.MultiEntryFiles);
        Check.Equal(0, r.Disagreements.Count);
    }

    private static void ReparsePointsContributeNothing()
    {
        FolderTotalsSink sink = NewSink();
        Entries.Reparse(sink, _root, Entries.Id(2), "junction", directory: true, ReparseTags.MountPoint);
        Entries.Reparse(sink, _root, Entries.Id(3), "dirlink", directory: true, ReparseTags.Symlink);
        Entries.Reparse(sink, _root, Entries.Id(4), "filelink", directory: false, ReparseTags.Symlink, size: 0);
        Entries.Reparse(sink, _root, Entries.Id(5), "placeholder", directory: false, 0x9000001A, size: 77);

        AggregationResult r = sink.Compute();
        Check.Equal(77L, Entries.Folder(r, string.Empty).TotalLogical);
        // Directory reparse points are entries, not folders: nothing below them is walked.
        Check.Equal(1, r.Folders.Count);
        Check.Equal(4L, Entries.Folder(r, string.Empty).FileEntries);
        Check.Equal(2L, r.KindCounts[EntryKind.DirectoryReparsePoint]);
    }

    private static void EmptyAndZeroAreKnownZero()
    {
        FolderTotalsSink sink = NewSink();
        Entries.Dir(sink, _root, Entries.Id(2), "empty");
        Entries.Dir(sink, _root, Entries.Id(3), "zero");
        Entries.File(sink, Entries.Id(3), Entries.Id(30), "z.bin", 0);

        AggregationResult r = sink.Compute();
        FolderTotal empty = Entries.Folder(r, "empty");
        FolderTotal zero = Entries.Folder(r, "zero");
        Check.Equal(0L, empty.TotalLogical);
        Check.True(empty.Complete);
        Check.Equal(0L, empty.FileEntries);
        Check.Equal(0L, zero.TotalLogical);
        Check.Equal(1L, zero.FileEntries);
    }

    private static void FailureMarksAncestorsNotSiblings()
    {
        FolderTotalsSink sink = NewSink();
        Entries.Dir(sink, _root, Entries.Id(2), "parent");
        Entries.Dir(sink, Entries.Id(2), Entries.Id(3), "denied");
        Entries.Dir(sink, _root, Entries.Id(4), "sibling");
        Entries.File(sink, Entries.Id(4), Entries.Id(40), "s.bin", 10);
        sink.OnDirectoryFailure(Entries.Id(3), "parent\\denied", 5, "access denied");

        AggregationResult r = sink.Compute();
        Check.True(!Entries.Folder(r, "parent\\denied").Complete);
        Check.True(!Entries.Folder(r, "parent").Complete);
        Check.True(!Entries.Folder(r, string.Empty).Complete);
        Check.True(Entries.Folder(r, "sibling").Complete);
        Check.Equal(1, r.Failures.Count);
        Check.Equal(5, r.Failures[0].Win32Error);
    }

    private static void DetectsDisagreeingLinks()
    {
        FolderTotalsSink sink = NewSink();
        FileId128 file = Entries.Id(20);
        Entries.File(sink, _root, file, "a", 100);
        Entries.File(sink, _root, file, "b", 300);

        AggregationResult r = sink.Compute();
        Check.Equal(1, r.Disagreements.Count);
        Check.Equal(100L, r.Disagreements[0].MinEndOfFile);
        Check.Equal(300L, r.Disagreements[0].MaxEndOfFile);
        // Each entry still counts what its own directory entry says.
        Check.Equal(400L, Entries.Folder(r, string.Empty).TotalLogical);
    }

    private static void OverflowIsAnError()
    {
        FolderTotalsSink sink = NewSink();
        Entries.File(sink, _root, Entries.Id(2), "a", long.MaxValue);
        Check.Throws<OverflowException>(() => Entries.File(sink, _root, Entries.Id(3), "b", 1));

        FolderTotalsSink deep = NewSink();
        Entries.Dir(deep, _root, Entries.Id(2), "x");
        Entries.Dir(deep, _root, Entries.Id(3), "y");
        Entries.File(deep, Entries.Id(2), Entries.Id(4), "a", long.MaxValue);
        Entries.File(deep, Entries.Id(3), Entries.Id(5), "b", 1);
        Check.Throws<OverflowException>(() => deep.Compute());
    }

    private static void DirectoryReachedTwiceIsAnError()
    {
        FolderTotalsSink sink = NewSink();
        Entries.Dir(sink, _root, Entries.Id(2), "a");
        Entries.Dir(sink, _root, Entries.Id(2), "b");
        Check.Throws<InvalidOperationException>(() => sink.Compute());
    }

    private static void CountsOrphans()
    {
        FolderTotalsSink sink = NewSink();
        Entries.Dir(sink, Entries.Id(90), Entries.Id(91), "lost");
        AggregationResult r = sink.Compute();
        Check.Equal(1, r.Orphans);
        Check.Equal(1, r.Folders.Count);
    }

    private static void RequiresARoot() =>
        Check.Throws<InvalidOperationException>(() => new FolderTotalsSink().Compute());
}
