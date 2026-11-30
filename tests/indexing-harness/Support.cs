// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Enumeration;
using System.Runtime.InteropServices;

namespace FolderSize.IndexingHarness;

/// <summary>Command-line options: <c>--name value</c> pairs and <c>--flag</c> switches.</summary>
internal sealed class Options
{
    private readonly Dictionary<string, string?> _values = new(StringComparer.OrdinalIgnoreCase);

    public Options(string[] args, int start)
    {
        for (int i = start; i < args.Length; i++)
        {
            string a = args[i];
            if (!a.StartsWith("--", StringComparison.Ordinal))
            {
                throw new ArgumentException($"Unexpected argument '{a}'.");
            }

            string name = a[2..];
            string? value = i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal) ? args[++i] : null;
            _values[name] = value;
        }
    }

    public string Require(string name) =>
        _values.TryGetValue(name, out string? v) && v is not null ? v : throw new ArgumentException($"--{name} is required.");

    public string Get(string name, string fallback) =>
        _values.TryGetValue(name, out string? v) && v is not null ? v : fallback;

    public int GetInt(string name, int fallback) =>
        _values.TryGetValue(name, out string? v) && v is not null ? int.Parse(v, CultureInfo.InvariantCulture) : fallback;

    public bool Flag(string name) => _values.ContainsKey(name);
}

/// <summary>Process-level measurements around one run.</summary>
internal sealed class Measurement
{
    private readonly Stopwatch _wall = Stopwatch.StartNew();
    private readonly TimeSpan _cpuStart;
    private readonly long _allocatedStart;
    private readonly NativeMethods.IoCounters _ioStart;

    public Measurement()
    {
        using Process self = Process.GetCurrentProcess();
        _cpuStart = self.TotalProcessorTime;
        _allocatedStart = GC.GetTotalAllocatedBytes(precise: true);
        _ioStart = NativeMethods.ReadIoCounters();
    }

    public Dictionary<string, object> Stop()
    {
        _wall.Stop();
        using Process self = Process.GetCurrentProcess();
        self.Refresh();
        NativeMethods.IoCounters io = NativeMethods.ReadIoCounters();
        return new Dictionary<string, object>
        {
            ["wallMs"] = Math.Round(_wall.Elapsed.TotalMilliseconds, 3),
            ["cpuMs"] = Math.Round((self.TotalProcessorTime - _cpuStart).TotalMilliseconds, 3),
            ["peakWorkingSetBytes"] = self.PeakWorkingSet64,
            ["allocatedBytes"] = GC.GetTotalAllocatedBytes(precise: true) - _allocatedStart,
            ["readOperations"] = io.ReadOperationCount - _ioStart.ReadOperationCount,
            ["readBytes"] = io.ReadTransferCount - _ioStart.ReadTransferCount,
            ["otherOperations"] = io.OtherOperationCount - _ioStart.OtherOperationCount,
        };
    }
}

/// <summary>The .NET enumeration baseline (SPEC §5: benchmark only). It has no file IDs, so it only counts.</summary>
internal static class DotNetBaseline
{
    public static (long Files, long Directories, long ReparsePoints, long RawFileBytes) Enumerate(string root)
    {
        long files = 0;
        long directories = 0;
        long reparse = 0;
        long bytes = 0;
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            AttributesToSkip = 0,
            IgnoreInaccessible = true,
            ReturnSpecialDirectories = false,
        };
        var enumerable = new FileSystemEnumerable<byte>(
            root,
            (ref FileSystemEntry entry) =>
            {
                bool isReparse = (entry.Attributes & FileAttributes.ReparsePoint) != 0;
                if (isReparse)
                {
                    reparse++;
                }

                if (entry.IsDirectory)
                {
                    directories++;
                }
                else
                {
                    files++;
                    bytes = checked(bytes + entry.Length);
                }

                return 0;
            },
            options)
        {
            ShouldRecursePredicate = (ref FileSystemEntry entry) => (entry.Attributes & FileAttributes.ReparsePoint) == 0,
        };
        foreach (byte _ in enumerable)
        {
        }

        return (files, directories, reparse, bytes);
    }
}

/// <summary>Native calls used only by the harness.</summary>
internal static partial class NativeMethods
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct IoCounters
    {
        public long ReadOperationCount;
        public long WriteOperationCount;
        public long OtherOperationCount;
        public long ReadTransferCount;
        public long WriteTransferCount;
        public long OtherTransferCount;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetProcessIoCounters(IntPtr process, out IoCounters counters);

    [LibraryImport("kernel32.dll")]
    private static partial IntPtr GetCurrentProcess();

    [LibraryImport("kernel32.dll", EntryPoint = "CreateHardLinkW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool CreateHardLink(string fileName, string existingFileName, IntPtr securityAttributes);

    internal static IoCounters ReadIoCounters() =>
        GetProcessIoCounters(GetCurrentProcess(), out IoCounters c) ? c : default;
}

/// <summary>Guards for the commands that write.</summary>
internal static class WriteGuard
{
    /// <summary>The harness writes only on the synthetic fixture volumes created by fixture.ps1.</summary>
    public static void RequireFixtureVolume(string path)
    {
        string root = Path.GetPathRoot(Path.GetFullPath(path)) ?? throw new ArgumentException("No volume root.", nameof(path));
        var drive = new DriveInfo(root);
        if (drive.DriveFormat != "NTFS" || drive.VolumeLabel is not ("FSFIXTURE" or "FSBENCH"))
        {
            throw new InvalidOperationException($"'{root}' is not a fixture volume (label '{drive.VolumeLabel}'). The harness writes only to volumes labelled FSFIXTURE or FSBENCH.");
        }
    }
}
