// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FolderSize.Ipc;

namespace FolderSize.Service.Tests;

/// <summary>
/// Measures how much keeping an index up to date writes to a drive, as Windows counts it for the
/// disk, file system included. Attaches virtual disks, so it is for throwaway machines.
/// </summary>
internal static class WriteMeasurement
{
    private const int Folders = 2_000;
    private const int Files = 20_000;

    public static int Run(TimeSpan phase)
    {
        using var data = new VirtualDisk('T', 512);
        using var index = new VirtualDisk('U', 512);
        using var both = new VirtualDisk('V', 512); // Its own index is on it, as on a system drive.
        string[] folders = Fill(data.Root);
        data.CreateJournal();
        Directory.CreateDirectory(both.Root + "some");
        both.CreateJournal();
        using var stop = new CancellationTokenSource();
        var indexers = new List<VolumeIndexer> { new(data.Root, index.Root + "index", service: null), new(both.Root, both.Root + "index", service: null) };
        Task[] running = [.. indexers.ConvertAll(i => Task.Factory.StartNew(() => i.Run(stop.Token), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default))];
        try
        {
            PipeTests.Until(() => indexers.TrueForAll(i => i.State == VolumeState.Ready), seconds: 120);
            Thread.Sleep(5000); // What Windows still had to write.
            Note($"{Files} files in {Folders} folders; index {new DirectoryInfo(index.Root + "index").EnumerateFiles().Sum(f => f.Length) / 1024} KB; {phase.TotalSeconds:F0} s each");
            long sharedBefore = both.BytesWritten();
            var all = Stopwatch.StartNew();
            var random = new Random(1);
            foreach ((string name, double perSecond) in new[] { ("nothing changes", 0.0), ("1 file a second", 1), ("20 files a second", 20), ("200 files a second", 200) })
            {
                long before = index.BytesWritten();
                int changes = 0;
                var clock = Stopwatch.StartNew();
                while (clock.Elapsed < phase)
                {
                    if (perSecond > 0 && changes < clock.Elapsed.TotalSeconds * perSecond)
                    {
                        File.AppendAllText(Path.Combine(folders[random.Next(Folders)], string.Create(CultureInfo.InvariantCulture, $"file{random.Next(Files / Folders)}")), "x");
                        changes++;
                    }
                    else
                    {
                        Thread.Sleep(perSecond > 0 ? 2 : 100);
                    }
                }

                Thread.Sleep(2000); // The last batch.
                Print($"{name} ({changes} changes)", index.BytesWritten() - before, clock.Elapsed);
            }

            Print("nothing changes, index on the same drive", both.BytesWritten() - sharedBefore, all.Elapsed);

            // The measurement is only worth something if the index did follow.
            string probe = folders[0];
            File.WriteAllBytes(Path.Combine(probe, "probe"), new byte[1_000_000]);
            PipeTests.Until(() => indexers[0].Find(IndexerTests.IdentityOf(probe)) is { Status: FolderStatus.Ready, Bytes: > 1_000_000 });
        }
        finally
        {
            stop.Cancel();
            Task.WaitAll(running, TimeSpan.FromSeconds(20));
        }

        return 0;
    }

    private static void Print(string name, long bytes, TimeSpan time) =>
        Note($"{name}: {bytes / 1024.0:F0} KB in {time.TotalSeconds:F0} s, {bytes / time.TotalHours / 1e6:F1} MB an hour");

    private static void Note(FormattableString text) => Console.WriteLine("measured: " + text.ToString(CultureInfo.InvariantCulture));

    // Four levels of folders, with the files spread evenly.
    private static string[] Fill(string root)
    {
        string[] folders = new string[Folders];
        for (int i = 0; i < Folders; i++)
        {
            folders[i] = string.Create(CultureInfo.InvariantCulture, $"{root}a{i % 5}\\b{i % 50}\\c{i % 500}\\d{i}");
        }

        Parallel.ForEach(folders, folder =>
        {
            Directory.CreateDirectory(folder);
            for (int i = 0; i < Files / Folders; i++)
            {
                File.WriteAllText(Path.Combine(folder, string.Create(CultureInfo.InvariantCulture, $"file{i}")), "some text");
            }
        });
        return folders;
    }
}
