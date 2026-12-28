// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FolderSize.Indexing;
using FolderSize.Ipc;
using FolderSize.Tests.Shared;
using Microsoft.Win32.SafeHandles;

namespace FolderSize.Service.Tests;

/// <summary>The volume indexer in this process, for conditions that are hard to arrange around a service.</summary>
internal static class IndexerTests
{
    public static IEnumerable<(string, Action)> All(bool throwawayMachine)
    {
        yield return (nameof(FullDiskGivesNoWrongSizes), OnDisks(throwawayMachine, FullDiskGivesNoWrongSizes));
        yield return (nameof(StopsBeforeTheDiskIsFull), OnDisks(throwawayMachine, StopsBeforeTheDiskIsFull));
        yield return (nameof(OnlyChangedSizesAreReported), OnDisks(throwawayMachine, OnlyChangedSizesAreReported));
        yield return (nameof(RebuildReplacesTheIndex), OnDisks(throwawayMachine, RebuildReplacesTheIndex));
        yield return (nameof(IndexTooBigForTheDiskIsNotRetriedConstantly), OnDisks(throwawayMachine, IndexTooBigForTheDiskIsNotRetriedConstantly));
    }

    private static Action OnDisks(bool throwawayMachine, Action body) => PipeTests.Elevated(() =>
    {
        if (!throwawayMachine)
        {
            Console.WriteLine("    note: NOT CHECKED, attaches virtual disks; use --with-test-user on a throwaway machine");
            return;
        }

        body();
    });

    // Changes that alter no folder's size must not wake anyone (ADR-012).
    private static void OnlyChangedSizesAreReported()
    {
        using var data = new VirtualDisk('T', 256);
        data.CreateJournal();
        string folder = Directory.CreateDirectory(data.Root + "some").FullName;
        string file = Path.Combine(folder, "file");
        File.WriteAllBytes(file, new byte[100]);
        FolderIdentity id = IdentityOf(folder);
        string index = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "foldersize-test-" + Guid.NewGuid().ToString("N"));
        var indexer = new VolumeIndexer(data.Root, index, service: null);
        int reports = 0;
        long bytesAtReport = -1;
        indexer.SizesChanged += () =>
        {
            Volatile.Write(ref bytesAtReport, indexer.Find(id).Bytes); // The new size must be there already.
            Interlocked.Increment(ref reports);
        };
        void Expect(int count, long bytes, Action change)
        {
            Volatile.Write(ref reports, 0);
            change();
            if (count > 0)
            {
                PipeTests.Until(() => Volatile.Read(ref reports) > 0 && Volatile.Read(ref bytesAtReport) == bytes);
            }

            Thread.Sleep(1500); // More than a batch takes.
            Check.True((Volatile.Read(ref reports) > 0) == (count > 0), $"{reports} reports, {bytes} bytes");
            Check.Equal(new FolderAnswer(FolderStatus.Ready, bytes), indexer.Find(id));
        }

        try
        {
            Running(indexer, () =>
            {
                PipeTests.Until(() => indexer.State == VolumeState.Ready && Volatile.Read(ref reports) == 1); // It starts to give sizes.
                Expect(1, 150, () => File.WriteAllBytes(file, new byte[150]));
                Expect(0, 150, () =>
                {
                    using FileStream same = File.OpenWrite(file);
                    same.WriteByte(1); // Other content, the same size.
                });
                Expect(0, 150, () => File.Move(file, file + "2"));
                Expect(0, 150, () => File.SetLastWriteTimeUtc(file + "2", DateTime.UnixEpoch));
                Expect(1, 150, () => Directory.CreateDirectory(folder + "\\new")); // It has a size to show now.
                Expect(1, 0, () => File.Delete(file + "2"));
                Expect(1, 0, indexer.Rebuild);
            });
        }
        finally
        {
            Directory.Delete(index, recursive: true);
        }
    }

    // The index is made wrong behind the service's back; asking for a rebuild has to repair it.
    private static void RebuildReplacesTheIndex()
    {
        using var data = new VirtualDisk('T', 256);
        data.CreateJournal();
        string folder = Directory.CreateDirectory(data.Root + "some").FullName;
        CreateFiles(folder, "first", 100);
        FolderIdentity id = IdentityOf(folder);
        FolderAnswer Size(long bytes) => new(FolderStatus.Ready, bytes);
        string index = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "foldersize-test-" + Guid.NewGuid().ToString("N"));
        bool low = false;
        VolumeIndexer New() => new(data.Root, index, service: null)
        {
            Space = () => new DiskSpace(Volatile.Read(ref low) ? 0 : 1L << 40, 1L << 40),
            SpaceInterval = TimeSpan.FromMilliseconds(100),
        };
        try
        {
            VolumeIndexer indexer = New();
            Running(indexer, () =>
            {
                PipeTests.Until(() => indexer.Find(id) == Size(100));
                Damage(index, id);
                Check.Equal(Size(12345), indexer.Find(id));
                indexer.Rebuild();
                Check.True(indexer.Find(id) != Size(12345)); // From the moment the call returns.
                PipeTests.Until(() => indexer.State == VolumeState.Ready);
                Check.Equal(Size(100), indexer.Find(id));

                // Asked for again and again from several sides while files appear.
                var asking = Enumerable.Range(0, 4).Select(_ => Task.Factory.StartNew(
                    () =>
                    {
                        for (int i = 0; i < 50; i++)
                        {
                            indexer.Rebuild();
                            Thread.Sleep(20);
                        }
                    },
                    CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToArray();
                CreateFiles(folder, "second", 300);
                Task.WaitAll(asking);
                PipeTests.Until(() => indexer.Find(id) == Size(400));

                // With too little space the old index still goes, and that alone may make the room.
                Volatile.Write(ref low, true);
                PipeTests.Until(() => indexer.Report.Problem == VolumeProblem.LowSpace);
                Damage(index, id);
                indexer.Rebuild();
                PipeTests.Until(() => Directory.GetFiles(index).Length == 0);
                PipeTests.Until(() => indexer.Report.Problem == VolumeProblem.LowSpace);
            });

            // Stopped before it could rebuild: the old index must not come back.
            Volatile.Write(ref low, false);
            indexer = New();
            Running(indexer, () =>
            {
                PipeTests.Until(() => indexer.State == VolumeState.Ready);
                Check.Equal(Size(400), indexer.Find(id));
                CreateFiles(folder, "third", 5);
                PipeTests.Until(() => indexer.Find(id) == Size(405)); // And it follows changes.
            });
        }
        finally
        {
            Directory.Delete(index, recursive: true);
        }
    }

    /// <summary>Stores a wrong total for a folder in the only index of a directory.</summary>
    internal static void Damage(string directory, FolderIdentity folder)
    {
        string file = Directory.GetFiles(directory, "*.db").Single();
        using var db = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={file};Mode=ReadWrite;Pooling=False");
        db.Open();
        using Microsoft.Data.Sqlite.SqliteCommand command = db.CreateCommand();
        command.CommandText = "UPDATE totals SET logical_low = 12345 WHERE dir = $dir;";
        command.Parameters.AddWithValue("$dir", unchecked((long)folder.Id.Low));
        Check.Equal(1, command.ExecuteNonQuery());
    }

    // The real limit: 5% of a 64 MB drive is about 3 MB. The drive is never filled further by
    // the index, even when nothing on the indexed drive changes.
    private static void StopsBeforeTheDiskIsFull()
    {
        using var data = new VirtualDisk('T', 256);
        using var small = new VirtualDisk('U', 64);
        data.CreateJournal();
        string folder = Directory.CreateDirectory(data.Root + "some").FullName;
        CreateFiles(folder, "first", 100);
        FolderIdentity id = IdentityOf(folder);
        string index = small.Root + "index";
        string filler = small.Root + "filler";
        var problems = new ConcurrentQueue<VolumeProblem>();
        var indexer = new VolumeIndexer(data.Root, index, service: null) { SpaceInterval = TimeSpan.FromMilliseconds(200) };
        indexer.Changed += (_, e) =>
        {
            if (e is not null)
            {
                problems.Enqueue(VolumeIndexer.ProblemOf(e));
            }
        };
        Fill(filler, leave: 2_000_000);
        Running(indexer, () =>
        {
            void Paused()
            {
                PipeTests.Until(() => indexer.Report is { Status: VolumeStatus.Unavailable, Problem: VolumeProblem.LowSpace });
                PipeTests.Until(() => !problems.IsEmpty); // Reported just after the state changes.
                problems.Clear();
                long used = Directory.GetFiles(index).Sum(f => new FileInfo(f).Length);
                for (int i = 0; i < 20; i++)
                {
                    Check.Equal(new FolderAnswer(FolderStatus.NotAvailable, 0), indexer.Find(id));
                    Thread.Sleep(100);
                }

                Check.True(problems.IsEmpty); // It waits instead of trying, and logs nothing.
                Check.Equal(used, Directory.GetFiles(index).Sum(f => new FileInfo(f).Length));
            }

            Paused(); // Before the first build.
            File.Delete(filler);
            PipeTests.Until(() => indexer.Find(id) == new FolderAnswer(FolderStatus.Ready, 100));

            Fill(filler, leave: 2_000_000);
            Paused(); // While nothing changes.
            string[] before = Directory.GetFiles(index, "*.db");
            CreateFiles(folder, "second", 100);
            File.Delete(filler);
            PipeTests.Until(() => indexer.Find(id) == new FolderAnswer(FolderStatus.Ready, 200));
            Check.True(before.SequenceEqual(Directory.GetFiles(index, "*.db")));
        });
    }

    // Each attempt fits at first and then runs into the limit. The pause has to grow.
    private static void IndexTooBigForTheDiskIsNotRetriedConstantly()
    {
        using var data = new VirtualDisk('T', 256);
        data.CreateJournal();
        CreateFiles(Directory.CreateDirectory(data.Root + "some").FullName, "first", 4000); // Enough for the build to be caught in the middle.
        string index = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "foldersize-test-" + Guid.NewGuid().ToString("N"));
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var attempts = new ConcurrentQueue<TimeSpan>();
        var indexer = new VolumeIndexer(data.Root, index, service: null)
        {
            // Low as soon as an index file exists.
            Space = () => new DiskSpace(Directory.Exists(index) && Directory.GetFiles(index, "*.db").Length > 0 ? 0 : 1L << 40, 1L << 40),
            SpaceInterval = TimeSpan.FromMilliseconds(1),
        };
        indexer.Changed += (_, e) =>
        {
            if (e is LowDiskSpaceException)
            {
                attempts.Enqueue(clock.Elapsed);
            }
        };
        try
        {
            Running(indexer, () => PipeTests.Until(() => attempts.Count >= 4));
            TimeSpan[] at = [.. attempts];
            Check.True(at[1] - at[0] >= TimeSpan.FromSeconds(0.9) && at[2] - at[1] >= TimeSpan.FromSeconds(1.9) && at[3] - at[2] >= TimeSpan.FromSeconds(3.9), string.Join(", ", at));
            Check.Equal(0, Directory.GetFiles(index).Length); // Nothing half-made is left.
        }
        finally
        {
            Directory.Delete(index, recursive: true);
        }
    }

    private static void Running(VolumeIndexer indexer, Action body)
    {
        using var stop = new CancellationTokenSource();
        var run = Task.Factory.StartNew(() => indexer.Run(stop.Token), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        try
        {
            body();
        }
        finally
        {
            stop.Cancel();
            run.Wait(TimeSpan.FromSeconds(20));
        }
    }

    internal static FolderIdentity IdentityOf(string folder)
    {
        using SafeFileHandle handle = Folders.Open(Folders.Accept(folder)!)!;
        return Folders.Identify(handle)!.Value;
    }

    // One drive is indexed; the index is on another, which runs out of space while the index is
    // built and again while it is updated (V4).
    private static void FullDiskGivesNoWrongSizes()
    {
        const int Files = 4000;
        using var data = new VirtualDisk('T', 256);
        using var small = new VirtualDisk('U', 64);
        data.CreateJournal();
        string folder = Directory.CreateDirectory(data.Root + "many").FullName;
        CreateFiles(folder, "first", Files);
        FolderIdentity id = IdentityOf(folder);

        string index = small.Root + "index";
        string filler = small.Root + "filler";
        Fill(filler, leave: 300_000);
        var errors = new ConcurrentQueue<Exception>();
        var indexer = new VolumeIndexer(data.Root, index, service: null)
        {
            Space = () => new DiskSpace(long.MaxValue, long.MaxValue), // The limit off, to reach a really full disk.
        };
        indexer.Changed += (_, e) =>
        {
            if (e is not null)
            {
                errors.Enqueue(e);
            }
        };
        using var stop = new CancellationTokenSource();
        var run = Task.Factory.StartNew(() => indexer.Run(stop.Token), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        try
        {
            PipeTests.Until(() => errors.Count >= 2); // The build fails, and fails again.
            Check.Equal(0L, indexer.Find(id).Bytes);
            Check.True(errors.All(IsFull), string.Join("; ", errors.Select(e => e.Message)));
            PipeTests.Until(() => indexer.State == VolumeState.Unavailable && Directory.GetFiles(index).Length == 0); // Nothing half-made is left.
            File.Delete(filler);
            PipeTests.Until(() => indexer.Find(id) == new FolderAnswer(FolderStatus.Ready, Files));

            // Few enough changes for the small journal of this drive: the index is continued. Then
            // more than it holds while nothing can be saved: only then may the index be rebuilt.
            int total = Files;
            foreach ((string name, int count) in new[] { ("some", 500), ("many", Files) })
            {
                string[] before = Directory.GetFiles(index, "*.db");
                errors.Clear();
                Fill(filler, leave: 0);
                CreateFiles(folder, name, count);
                total += count;
                PipeTests.Until(() => errors.Any(IsFull));
                for (int i = 0; i < 20; i++)
                {
                    Check.Equal(0L, indexer.Find(id).Bytes); // Not the old size.
                    Thread.Sleep(50);
                }

                File.Delete(filler);
                PipeTests.Until(() => indexer.Find(id) == new FolderAnswer(FolderStatus.Ready, total), seconds: 40);
                bool rebuilt = !before.SequenceEqual(Directory.GetFiles(index, "*.db"));
                bool lost = errors.Any(e => e is JournalException { Problem: JournalProblem.EntriesDeleted });
                string seen = string.Join("; ", errors.Select(e => $"{e.GetType().Name} {(e is JournalException j ? j.Problem : e.Message)}").Distinct());
                Console.WriteLine($"    note: {name}: rebuilt {rebuilt}; errors: {seen}");
                Check.True(errors.All(e => IsFull(e) || e is JournalException { Problem: JournalProblem.EntriesDeleted }), seen);
                Check.Equal(lost, rebuilt);
                Check.True(!rebuilt || name == "many");
            }
        }
        finally
        {
            stop.Cancel();
            run.Wait(TimeSpan.FromSeconds(20));
        }
    }

    private static bool IsFull(Exception error) =>
        error.HResult == unchecked((int)0x8007_0070) || error is Microsoft.Data.Sqlite.SqliteException { SqliteErrorCode: 13 or 10 or 14 }; // Full, or it could not write or create a file.

    private static void CreateFiles(string folder, string name, int count)
    {
        for (int i = 0; i < count; i++)
        {
            File.WriteAllBytes(Path.Combine(folder, string.Create(CultureInfo.InvariantCulture, $"{name}-{i}-{new string('x', 60)}")), [1]);
        }
    }

    // Takes the drive's free space down to about this many bytes.
    private static void Fill(string path, long leave)
    {
        var drive = new DriveInfo(path);
        using var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize: 0);
        byte[] block = new byte[1 << 20];
        while (block.Length >= 4096)
        {
            if (drive.AvailableFreeSpace - block.Length < leave)
            {
                block = new byte[block.Length / 2];
                continue;
            }

            try
            {
                file.Write(block);
            }
            catch (IOException)
            {
                block = new byte[block.Length / 2];
            }
        }
    }
}
