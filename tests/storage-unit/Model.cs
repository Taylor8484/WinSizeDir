// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.Linq;
using FolderSize.Indexing;

namespace FolderSize.Storage.Tests;

/// <summary>
/// An in-memory file system: directories form a tree under a root, files have a size and
/// one or more names (hard links), possibly several in one directory. It produces provider
/// records for a full build and <see cref="CurrentState"/>s for updates, and computes the
/// expected totals independently of the storage code.
/// </summary>
internal sealed class Model
{
    public const ulong RootRef = 0x0005_0000_0000_0005;

    private readonly Random _random;
    private ulong _nextRecord = 100;

    public Model(int seed) => _random = new Random(seed);

    /// <summary>Directory → (parent, name). The root is not in the map.</summary>
    public Dictionary<ulong, (ulong Parent, string Name)> Directories { get; } = [];

    /// <summary>File → size (null = unknown) and its names.</summary>
    public Dictionary<ulong, (long? Size, List<Link> Links)> Files { get; } = [];

    /// <summary>One new or changed file in this many claims a size near the 64-bit limit; 0 for none.</summary>
    public int HugeOneIn { get; init; }

    public ulong NewRef() => (1UL << 48) | _nextRecord++;

    public Model Clone()
    {
        var m = new Model(0) { _nextRecord = _nextRecord, HugeOneIn = HugeOneIn };
        foreach ((ulong k, (ulong, string) v) in Directories)
        {
            m.Directories[k] = v;
        }

        foreach ((ulong k, (long? s, List<Link> l)) in Files)
        {
            m.Files[k] = (s, [.. l]);
        }

        return m;
    }

    /// <summary>Every record a provider would deliver for this tree (directories and file names).</summary>
    public void Emit(IIndexSink sink)
    {
        sink.OnRoot(new FileId128(RootRef, 0), 0x1234);
        foreach ((ulong d, (ulong parent, string name)) in Directories.OrderBy(p => p.Key))
        {
            sink.OnRecord(new FsRecord { FileId = new FileId128(d, 0), ParentId = new FileId128(parent, 0), Name = name, Attributes = Win32FileAttributes.Directory });
        }

        foreach ((ulong f, (long? size, List<Link> links)) in Files.OrderBy(p => p.Key))
        {
            foreach (Link l in links)
            {
                sink.OnRecord(new FsRecord { FileId = new FileId128(f, 0), ParentId = new FileId128(l.Parent, 0), Name = l.Name, Attributes = 0x20, EndOfFile = size ?? 0, AllocationSize = 4096 });
            }
        }
    }

    public CurrentState StateOf(ulong reference)
    {
        if (Directories.TryGetValue(reference, out (ulong Parent, string Name) d))
        {
            return new CurrentState(reference, true, EntryKind.Directory, Win32FileAttributes.Directory, 0, 0, 0, [new Link(d.Parent, d.Name)]);
        }

        return Files.TryGetValue(reference, out (long? Size, List<Link> Links) f)
            ? new CurrentState(reference, true, EntryKind.File, 0x20, 0, f.Size, 4096, [.. f.Links])
            : CurrentState.Deleted(reference);
    }

    /// <summary>Expected logical total and completeness of every directory.</summary>
    public Dictionary<ulong, (Int128 Logical, bool Complete)> ExpectedTotals()
    {
        var result = new Dictionary<ulong, (Int128, bool)> { [RootRef] = (0, true) };
        foreach (ulong d in Directories.Keys)
        {
            result[d] = (0, true);
        }

        foreach ((long? size, List<Link> links) in Files.Values)
        {
            foreach (Link l in links)
            {
                for (ulong? a = l.Parent; a is ulong x; a = x == RootRef ? null : Directories[x].Parent)
                {
                    (Int128 logical, bool complete) = result[x];
                    result[x] = size is long s ? (checked(logical + s), complete) : (logical, false);
                }
            }
        }

        // More than a 64-bit size is never shown as complete.
        return result.ToDictionary(p => p.Key, p => (p.Value.Item1, p.Value.Item2 && p.Value.Item1 <= long.MaxValue));
    }

    public List<ulong> AllDirectories() => [RootRef, .. Directories.Keys];

    private bool IsAncestorOrSelf(ulong ancestor, ulong d)
    {
        for (ulong? a = d; a is ulong x; a = x == RootRef ? null : Directories[x].Parent)
        {
            if (x == ancestor)
            {
                return true;
            }
        }

        return false;
    }

    // Names are unique across the model, so two entries never collide in one directory.
    private string Name() => "n" + (_nextName++).ToString(System.Globalization.CultureInfo.InvariantCulture);

    private long _nextName;

    private long RandomSize() =>
        HugeOneIn > 0 && _random.Next(HugeOneIn) == 0 ? long.MaxValue - _random.Next(3) : _random.Next(0, 100_000);

    private ulong RandomDirectory()
    {
        List<ulong> all = AllDirectories();
        return all[_random.Next(all.Count)];
    }

    /// <summary>Builds a random starting tree.</summary>
    public void Populate(int directories, int files)
    {
        for (int i = 0; i < directories; i++)
        {
            Directories[NewRef()] = (RandomDirectory(), Name());
        }

        for (int i = 0; i < files; i++)
        {
            Files[NewRef()] = (RandomSize(), [new Link(RandomDirectory(), Name())]);
        }
    }

    /// <summary>One random change; returns the references whose state changed.</summary>
    public List<ulong> Mutate()
    {
        var fileRefs = Files.Keys.ToList();
        int op = _random.Next(10);
        switch (op)
        {
            case 0:
                {
                    ulong d = NewRef();
                    Directories[d] = (RandomDirectory(), Name());
                    return [d];
                }

            case 1 or 2:
                {
                    ulong f = NewRef();
                    Files[f] = (RandomSize(), [new Link(RandomDirectory(), Name())]);
                    return [f];
                }

            case 3 when fileRefs.Count > 0:
                {
                    ulong f = fileRefs[_random.Next(fileRefs.Count)];
                    Files[f] = (_random.Next(5) == 0 ? null : RandomSize(), Files[f].Links);
                    return [f];
                }

            case 4 when fileRefs.Count > 0:
                {
                    // Add a hard link, sometimes in the same directory.
                    ulong f = fileRefs[_random.Next(fileRefs.Count)];
                    ulong parent = _random.Next(3) == 0 ? Files[f].Links[0].Parent : RandomDirectory();
                    Files[f].Links.Add(new Link(parent, Name()));
                    return [f];
                }

            case 5 when fileRefs.Count > 0:
                {
                    // Remove a name; removing the last one deletes the file.
                    ulong f = fileRefs[_random.Next(fileRefs.Count)];
                    Files[f].Links.RemoveAt(_random.Next(Files[f].Links.Count));
                    if (Files[f].Links.Count == 0)
                    {
                        Files.Remove(f);
                    }

                    return [f];
                }

            case 6 when fileRefs.Count > 0:
                {
                    // Move (rename) one name of a file to another directory.
                    ulong f = fileRefs[_random.Next(fileRefs.Count)];
                    int i = _random.Next(Files[f].Links.Count);
                    Files[f].Links[i] = new Link(RandomDirectory(), Name());
                    return [f];
                }

            case 7 when Directories.Count > 0:
                {
                    // Move a directory, never under itself.
                    var dirs = Directories.Keys.ToList();
                    ulong d = dirs[_random.Next(dirs.Count)];
                    ulong target = RandomDirectory();
                    if (IsAncestorOrSelf(d, target))
                    {
                        return [];
                    }

                    Directories[d] = (target, Name());
                    return [d];
                }

            case 8 when Directories.Count > 0:
                {
                    // Delete an empty directory, as a real file system requires.
                    var empty = Directories.Keys.Where(d => !Directories.Values.Any(v => v.Parent == d) && !Files.Values.Any(f => f.Links.Any(l => l.Parent == d))).ToList();
                    if (empty.Count == 0)
                    {
                        return [];
                    }

                    ulong d = empty[_random.Next(empty.Count)];
                    Directories.Remove(d);
                    return [d];
                }

            case 9:
                {
                    // A new directory with a new file in it, applied in one batch.
                    ulong d = NewRef();
                    Directories[d] = (RandomDirectory(), Name());
                    ulong f = NewRef();
                    Files[f] = (RandomSize(), [new Link(d, Name())]);
                    return [f, d];
                }

            default:
                return [];
        }
    }
}
