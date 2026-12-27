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
        yield return (nameof(FullDiskGivesNoWrongSizes), PipeTests.Elevated(() =>
        {
            if (!throwawayMachine)
            {
                Console.WriteLine("    note: NOT CHECKED, attaches virtual disks; use --with-test-user on a throwaway machine");
                return;
            }

            FullDiskGivesNoWrongSizes();
        }));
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
        FolderIdentity id;
        using (SafeFileHandle handle = Folders.Open(Folders.Accept(folder)!)!)
        {
            id = Folders.Identify(handle)!.Value;
        }

        string index = small.Root + "index";
        string filler = small.Root + "filler";
        Fill(filler, leave: 300_000);
        var errors = new ConcurrentQueue<Exception>();
        var indexer = new VolumeIndexer(data.Root, index, service: null);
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
