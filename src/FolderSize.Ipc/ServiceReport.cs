// SPDX-License-Identifier: GPL-3.0-or-later

using System.Collections.Generic;

namespace FolderSize.Ipc;

/// <summary>What the service can currently say about a volume it was told to index.</summary>
public enum VolumeStatus
{
    /// <summary>Not a status; a reply never carries it.</summary>
    None = 0,

    /// <summary>Indexed and kept up to date.</summary>
    Ready = 1,

    /// <summary>The index is being built, or is catching up.</summary>
    Building = 2,

    /// <summary>Not indexed at the moment. The service keeps trying.</summary>
    Unavailable = 3,
}

/// <summary>Why a volume is unavailable. Only administrators are told (threat model, P13).</summary>
public enum VolumeProblem
{
    /// <summary>No problem, or this caller is not told.</summary>
    None = 0,

    /// <summary>The volume has no change journal. The service never creates one; an administrator can.</summary>
    NoJournal = 1,

    /// <summary>Not a fixed NTFS drive with the test label, the only kind indexed until ADR-008 is accepted.</summary>
    NotATestVolume = 2,

    /// <summary>Something else; the event log says what.</summary>
    Other = 3,

    /// <summary>Indexing stopped because the drive that holds the index has little free space. It resumes by itself.</summary>
    LowSpace = 4,
}

/// <summary>One volume in a report.</summary>
/// <param name="Letter">The drive letter, A to Z.</param>
/// <param name="Status">Its state.</param>
/// <param name="Problem">Why it is unavailable, for administrators.</param>
public readonly record struct VolumeReport(char Letter, VolumeStatus Status, VolumeProblem Problem);

/// <summary>The service's status as one caller may see it.</summary>
/// <param name="Status">The outcome; the rest is empty unless it is Ok.</param>
/// <param name="ShowsSizes">Whether this caller gets folder sizes.</param>
/// <param name="Volumes">The volumes the service was told to index.</param>
public sealed record ServiceReport(ReplyStatus Status, bool ShowsSizes, IReadOnlyList<VolumeReport> Volumes);
