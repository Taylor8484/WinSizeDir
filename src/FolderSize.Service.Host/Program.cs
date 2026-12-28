// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Security;
using System.ServiceProcess;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace FolderSize.Service.Host;

/// <summary>
/// The service program: <c>FolderSize.Service.Host --index FOLDER [--volume X:\]...</c>. The
/// command line is part of the service's registration, which only administrators can change.
/// Provisional until the installer exists (ADR-010).
/// </summary>
internal static class Program
{
    public static int Main(string[] args)
    {
        string? index = null;
        var volumes = new List<string>();
        for (int i = 0; i + 1 < args.Length; i += 2)
        {
            if (args[i] == "--index")
            {
                index = args[i + 1];
            }
            else if (args[i] == "--volume" && args[i + 1] is [>= 'A' and <= 'Z' or >= 'a' and <= 'z', ':', '\\'])
            {
                volumes.Add(args[i + 1].ToUpperInvariant());
            }
            else
            {
                index = null;
                break;
            }
        }

        if (index is null || args.Length % 2 != 0)
        {
            Console.Error.WriteLine(@"Usage, as a Windows service: FolderSize.Service.Host --index FOLDER [--volume X:\]...");
            return 2;
        }

        using var service = new FolderSizeService(index, [.. volumes.Distinct()]);
        ServiceBase.Run(service);
        return service.ExitCode;
    }
}

/// <summary>Starts and stops everything as Windows asks.</summary>
internal sealed class FolderSizeService : ServiceBase
{
    /// <summary>The service's short name. Its SID follows from it.</summary>
    public const string Name = "FolderSize";

    private const int ErrorExceptionInService = 1064;
    private static readonly TimeSpan StopLimit = TimeSpan.FromSeconds(20);

    private readonly string _index;
    private readonly string[] _roots;
    private readonly CancellationTokenSource _stop = new();
    private readonly List<Task> _work = [];
    private PipeServer? _pipe;
    private long _lastPipeError = long.MinValue;

    public FolderSizeService(string index, string[] roots)
    {
        _index = index;
        _roots = roots;
        ServiceName = Name;
        AutoLog = false; // Its entries include the text of errors, which can hold a name (threat model, V7).
    }

    protected override void OnStart(string[] args)
    {
        var own = ServiceIdentity.SidOf(Name);
        var indexers = new List<VolumeIndexer>();
        foreach (string root in _roots)
        {
            var indexer = new VolumeIndexer(root, _index, own);
            indexer.Changed += (state, error) => Log($"Volume {root} is now: {state}.", error);
            indexer.RebuildAsked += () => Log($"An administrator asked for a new index of volume {root}.", null);
            indexers.Add(indexer);
        }

        try
        {
            _pipe = new PipeServer(new IndexedVolumes(indexers), Settings.ShowToEveryone, new PipeServerOptions { Service = own });
        }
        catch (Exception e) when (e is UnauthorizedAccessException or Win32Exception)
        {
            Log("The service cannot start: its pipe cannot be created. Another program may be using the name.", e);
            throw; // Windows then reports that the start failed.
        }

        _pipe.ConnectionFailed += (_, e) => LogPipeError(e);
        Task answering = _pipe.RunAsync(_stop.Token);
        _work.Add(answering);
        _ = answering.ContinueWith(
            t =>
            {
                Log("The service stops: it can no longer answer.", t.Exception?.GetBaseException());
                ExitCode = ErrorExceptionInService;
                Stop();
            },
            CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        _work.AddRange(indexers.Select(i => Task.Factory.StartNew(() => i.Run(_stop.Token), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)));
        Log("The service started.", null);
    }

    protected override void OnStop()
    {
        RequestAdditionalTime(StopLimit + TimeSpan.FromSeconds(5));
        _stop.Cancel();
        try
        {
            // A long build is abandoned: it only becomes the index once it is complete, and an
            // update that is cut off is undone when the database is next opened (ADR-004).
            bool ended = Task.WaitAll([.. _work], StopLimit);
            Log(ended ? "The service stopped." : "The service stopped without waiting for a build to end.", null);
        }
        catch (AggregateException)
        {
            // Already logged.
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _stop.Dispose();
        }

        base.Dispose(disposing);
    }

    // Anyone who can connect might cause these, so at most one a minute is written.
    private void LogPipeError(Exception error)
    {
        long now = Environment.TickCount64;
        long last = Interlocked.Read(ref _lastPipeError);
        if ((last == long.MinValue || now - last >= 60_000) && Interlocked.CompareExchange(ref _lastPipeError, now, last) == last)
        {
            Log("A connection ended with an unexpected error. More within a minute are not logged.", error);
        }
    }

    // The kind and number of an error, never its message.
    private void Log(string text, Exception? error)
    {
        if (error is not null)
        {
            int code = error is Win32Exception w ? w.NativeErrorCode : error.HResult;
            text += string.Create(CultureInfo.InvariantCulture, $" {error.GetType().Name}, code {code} (0x{code:X8}).");
        }

        try
        {
            EventLog.WriteEntry(text, error is null ? EventLogEntryType.Information : EventLogEntryType.Warning);
        }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException or SecurityException or ArgumentException or UnauthorizedAccessException)
        {
            // The log is full or not registered. The service matters more.
        }
    }
}

/// <summary>Settings an administrator controls. Where they are stored is provisional.</summary>
internal static class Settings
{
    /// <summary>Whether everyone signed in may see totals (ADR-008). Off unless the value is exactly 1.</summary>
    /// <returns>The setting as it is now.</returns>
    public static bool ShowToEveryone()
    {
        try
        {
            // HKLM\SOFTWARE can be changed by administrators only.
            using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using RegistryKey? key = machine.OpenSubKey(@"SOFTWARE\FolderSize");
            return key?.GetValue("ShowTotalsToEveryone") is 1;
        }
        catch (Exception e) when (e is SecurityException or System.IO.IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
