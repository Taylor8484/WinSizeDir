// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.IO;
using System.Security;
using Microsoft.Win32;

namespace FolderSize.Ipc;

/// <summary>
/// The administrator's setting that shows folder sizes to everyone signed in (ADR-008). It is in
/// a part of the registry that everyone can read and only administrators can change, so Windows
/// itself decides who may change it; the service only reads it. The place is provisional.
/// </summary>
public static class DisclosureSetting
{
    private const string KeyPath = @"SOFTWARE\FolderSize";
    private const string ValueName = "ShowTotalsToEveryone";

    /// <summary>Whether everyone signed in may see folder sizes. Off unless the value is exactly the number 1.</summary>
    /// <returns>The setting as it is now; off when it cannot be read.</returns>
    public static bool Read()
    {
        try
        {
            using RegistryKey machine = Machine();
            using RegistryKey? key = machine.OpenSubKey(KeyPath);
            return key?.GetValue(ValueName) is 1;
        }
        catch (Exception e) when (e is SecurityException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Whether this program may change the setting.</summary>
    /// <returns>True for a program started as administrator.</returns>
    public static bool CanWrite()
    {
        try
        {
            using RegistryKey machine = Machine();
            using RegistryKey? key = machine.OpenSubKey(KeyPath, writable: true) ?? machine.OpenSubKey("SOFTWARE", writable: true);
            return key is not null;
        }
        catch (Exception e) when (e is SecurityException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Changes the setting. The service follows it from the next request on.</summary>
    /// <param name="showToEveryone">The new value.</param>
    /// <exception cref="UnauthorizedAccessException">This program was not started as administrator.</exception>
    /// <exception cref="SecurityException">The same.</exception>
    /// <exception cref="IOException">The value could not be stored.</exception>
    public static void Write(bool showToEveryone)
    {
        using RegistryKey machine = Machine();
        using RegistryKey key = machine.CreateSubKey(KeyPath);
        key.SetValue(ValueName, showToEveryone ? 1 : 0, RegistryValueKind.DWord);
    }

    private static RegistryKey Machine() => RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
}
