// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Buffers;
using System.Globalization;
using System.Text;

namespace FolderSize.Cli;

/// <summary>Turns names and sizes into text that is safe to print.</summary>
internal static class SafeText
{
    /// <summary>
    /// Replaces what could command a terminal, forge a line or reorder text (threat model, V7)
    /// with its code, such as <c>&lt;U+202E&gt;</c>. Windows does not allow <c>&lt;</c> in a
    /// name, so the result cannot be mistaken for another name.
    /// </summary>
    /// <param name="text">Any text.</param>
    /// <returns>Printable text.</returns>
    public static string Escape(string text)
    {
        var result = new StringBuilder(text.Length);
        ReadOnlySpan<char> rest = text;
        while (!rest.IsEmpty)
        {
            bool valid = Rune.DecodeFromUtf16(rest, out Rune rune, out int length) == OperationStatus.Done;
            int code = valid ? rune.Value : rest[0]; // Half of a surrogate pair, which NTFS allows.
            if (!valid || Rune.GetUnicodeCategory(rune)
                is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
            {
                result.Append(CultureInfo.InvariantCulture, $"<U+{code:X4}>");
            }
            else
            {
                result.Append(rest[..length]);
            }

            rest = rest[length..];
        }

        return result.ToString();
    }

    /// <summary>A size in the units Explorer uses (1 KB is 1,024 bytes), with the exact number.</summary>
    /// <param name="bytes">The size.</param>
    /// <returns>For example <c>1.5 KB (1,536 bytes)</c>.</returns>
    public static string Size(long bytes)
    {
        string exact = string.Create(CultureInfo.InvariantCulture, $"{bytes:N0} {(bytes == 1 ? "byte" : "bytes")}");
        if (bytes < 1024)
        {
            return exact;
        }

        string[] units = ["KB", "MB", "GB", "TB", "PB", "EB"];
        decimal value = bytes / 1024m;
        int unit = 0;
        while (value >= 1023.95m && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return string.Create(CultureInfo.InvariantCulture, $"{value:0.0} {units[unit]} ({exact})");
    }
}
