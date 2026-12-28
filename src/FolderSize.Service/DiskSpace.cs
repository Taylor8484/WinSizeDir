// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.IO;

namespace FolderSize.Service;

/// <summary>
/// Keeps the index from using the last free space of the drive it is on (threat model, V4;
/// maintainer decision of 2026-12-28).
/// </summary>
/// <param name="Free">Free bytes.</param>
/// <param name="Total">The drive's size.</param>
internal readonly record struct DiskSpace(long Free, long Total)
{
    private const long MostKept = 1L << 30;

    /// <summary>What stays free: 1 GB or 5% of the drive, whichever is smaller.</summary>
    public long Kept => Math.Min(MostKept, Total / 20);

    /// <summary>Too little is left: indexing stops.</summary>
    public bool IsLow => Free < Kept;

    /// <summary>Enough to go on after a stop: a tenth more, so it does not stop again at once.</summary>
    public bool HasRoom => Free >= Kept + (Kept / 10);

    /// <summary>The space on the drive that holds a folder.</summary>
    /// <param name="folder">A full path.</param>
    /// <returns>The space now.</returns>
    /// <exception cref="IOException">The drive is not there.</exception>
    public static DiskSpace Of(string folder)
    {
        var drive = new DriveInfo(folder);
        return new DiskSpace(drive.AvailableFreeSpace, drive.TotalSize);
    }
}

/// <summary>Indexing stopped to leave space on the drive that holds the index.</summary>
public sealed class LowDiskSpaceException : IOException
{
    /// <summary>Creates the exception.</summary>
    public LowDiskSpaceException()
        : base("Too little space is left on the drive that holds the index.")
    {
    }

    /// <summary>Creates the exception with a message.</summary>
    /// <param name="message">What happened.</param>
    public LowDiskSpaceException(string message)
        : base(message)
    {
    }

    /// <summary>Creates the exception with a message and its cause.</summary>
    /// <param name="message">What happened.</param>
    /// <param name="innerException">The cause.</param>
    public LowDiskSpaceException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
