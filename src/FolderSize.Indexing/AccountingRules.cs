// SPDX-License-Identifier: GPL-3.0-or-later

namespace FolderSize.Indexing;

/// <summary>How an entry takes part in logical folder totals.</summary>
public enum EntryKind
{
    /// <summary>An ordinary file: contributes its logical size.</summary>
    File,

    /// <summary>An ordinary directory: contributes nothing itself; its contents are walked.</summary>
    Directory,

    /// <summary>A directory reparse point (junction, symbolic link, mount point, other tag): contributes nothing and is not walked.</summary>
    DirectoryReparsePoint,

    /// <summary>A file symbolic link or mount-point tag on a file: contributes nothing; the target is not counted.</summary>
    FileLinkReparsePoint,

    /// <summary>A file with another reparse tag (for example a cloud placeholder or deduplicated file): contributes its logical size and is flagged.</summary>
    FileOtherReparsePoint,
}

/// <summary>
/// The logical size rules of SPEC §6 (ADR-006, proposed) for one directory entry. Counting
/// is per entry, so every hard link counts in every directory that holds it. Alternate data
/// streams are not part of <c>EndOfFile</c> and so are excluded.
/// </summary>
public static class AccountingRules
{
    /// <summary>Classifies an entry.</summary>
    /// <param name="record">The entry.</param>
    /// <returns>Its kind.</returns>
    public static EntryKind Classify(in FsRecord record)
    {
        if (record.IsDirectory)
        {
            return record.IsReparsePoint ? EntryKind.DirectoryReparsePoint : EntryKind.Directory;
        }

        if (!record.IsReparsePoint)
        {
            return EntryKind.File;
        }

        return record.ReparseTag is ReparseTags.Symlink or ReparseTags.MountPoint
            ? EntryKind.FileLinkReparsePoint
            : EntryKind.FileOtherReparsePoint;
    }

    /// <summary>The bytes an entry adds to the logical total of the directory that holds it.</summary>
    /// <param name="record">The entry.</param>
    /// <returns>Its logical contribution, never negative.</returns>
    public static long LogicalContribution(in FsRecord record) => Classify(record) switch
    {
        EntryKind.File or EntryKind.FileOtherReparsePoint => record.EndOfFile,
        _ => 0,
    };
}
