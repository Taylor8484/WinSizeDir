// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace FolderSize.IndexingHarness;

/// <summary>
/// Random file-system churn under one scratch directory on a fixture volume (brief step 8):
/// create, append, truncate, hard-link, unlink, rename within and across directories, move
/// directories, and delete files and empty directories. It keeps its own list of what exists,
/// and counts the operations that failed (for example on a sharing violation) rather than
/// stopping.
/// </summary>
internal sealed class Churn(string scratch, int seed)
{
    private readonly Random _random = new(seed);
    private readonly List<string> _directories = [];
    private readonly List<string> _files = [];
    private long _names;

    public Dictionary<string, long> Counts { get; } = [];

    public long Failures { get; private set; }

    /// <summary>Creates the scratch directory and a few subdirectories.</summary>
    public void Start()
    {
        WriteGuard.RequireFixtureVolume(scratch);
        Directory.CreateDirectory(scratch);
        _directories.Add(scratch);
        for (int i = 0; i < 5; i++)
        {
            string d = Path.Combine(scratch, NewName());
            Directory.CreateDirectory(d);
            _directories.Add(d);
        }
    }

    /// <summary>Runs <paramref name="operations"/> operations, or until cancelled.</summary>
    public void Run(int operations, CancellationToken cancellationToken, TimeSpan pause = default)
    {
        for (int i = 0; i < operations && !cancellationToken.IsCancellationRequested; i++)
        {
            Step();
            if (pause > TimeSpan.Zero)
            {
                cancellationToken.WaitHandle.WaitOne(pause);
            }
        }
    }

    private string NewName() => "c" + Interlocked.Increment(ref _names).ToString(System.Globalization.CultureInfo.InvariantCulture);

    private string AnyDirectory() => _directories[_random.Next(_directories.Count)];

    private void Count(string op) => Counts[op] = (Counts.TryGetValue(op, out long n) ? n : 0) + 1;

    private void Step()
    {
        int op = _random.Next(12);
        try
        {
            switch (op)
            {
                case 0 or 1 or 2:
                    {
                        string f = Path.Combine(AnyDirectory(), NewName());
                        File.WriteAllBytes(f, new byte[_random.Next(0, 20_000)]);
                        _files.Add(f);
                        Count("create file");
                        break;
                    }

                case 3 when _files.Count > 0:
                    {
                        using var s = new FileStream(_files[_random.Next(_files.Count)], FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                        s.Write(new byte[_random.Next(1, 5_000)]);
                        Count("append");
                        break;
                    }

                case 4 when _files.Count > 0:
                    {
                        using var s = new FileStream(_files[_random.Next(_files.Count)], FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                        s.SetLength(_random.Next(0, 100));
                        Count("truncate");
                        break;
                    }

                case 5 when _files.Count > 0:
                    {
                        string target = _files[_random.Next(_files.Count)];
                        string link = Path.Combine(_random.Next(3) == 0 ? Path.GetDirectoryName(target)! : AnyDirectory(), NewName());
                        if (NativeMethods.CreateHardLink(link, target, 0))
                        {
                            _files.Add(link);
                            Count("hard link");
                        }
                        else
                        {
                            Failures++;
                        }

                        break;
                    }

                case 6 when _files.Count > 0:
                    {
                        int i = _random.Next(_files.Count);
                        File.Delete(_files[i]);
                        _files.RemoveAt(i);
                        Count("delete name");
                        break;
                    }

                case 7 or 8 when _files.Count > 0:
                    {
                        int i = _random.Next(_files.Count);
                        string to = Path.Combine(op == 7 ? Path.GetDirectoryName(_files[i])! : AnyDirectory(), NewName());
                        File.Move(_files[i], to);
                        _files[i] = to;
                        Count(op == 7 ? "rename in place" : "move file");
                        break;
                    }

                case 9:
                    {
                        string d = Path.Combine(AnyDirectory(), NewName());
                        Directory.CreateDirectory(d);
                        _directories.Add(d);
                        Count("create directory");
                        break;
                    }

                case 10 when _directories.Count > 1:
                    {
                        // Move a directory (not the scratch root) under another one that is not inside it.
                        string d = _directories[1 + _random.Next(_directories.Count - 1)];
                        string parent = AnyDirectory();
                        if (parent.StartsWith(d, StringComparison.OrdinalIgnoreCase))
                        {
                            break;
                        }

                        string to = Path.Combine(parent, NewName());
                        Directory.Move(d, to);
                        Rebase(d, to);
                        Count("move directory");
                        break;
                    }

                case 11 when _directories.Count > 1:
                    {
                        string d = _directories[1 + _random.Next(_directories.Count - 1)];
                        if (Directory.EnumerateFileSystemEntries(d).Any())
                        {
                            break;
                        }

                        Directory.Delete(d);
                        _directories.Remove(d);
                        Count("delete directory");
                        break;
                    }

                default:
                    break;
            }
        }
        catch (IOException)
        {
            Failures++;
        }
        catch (UnauthorizedAccessException)
        {
            Failures++;
        }
    }

    private void Rebase(string from, string to)
    {
        string prefix = from + Path.DirectorySeparatorChar;
        for (int i = 0; i < _directories.Count; i++)
        {
            if (string.Equals(_directories[i], from, StringComparison.OrdinalIgnoreCase))
            {
                _directories[i] = to;
            }
            else if (_directories[i].StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                _directories[i] = to + _directories[i][from.Length..];
            }
        }

        for (int i = 0; i < _files.Count; i++)
        {
            if (_files[i].StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                _files[i] = to + _files[i][from.Length..];
            }
        }
    }
}
