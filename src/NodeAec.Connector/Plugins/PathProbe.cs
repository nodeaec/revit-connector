using System;
using System.IO;

namespace NodeAec.Connector.Plugins;

/// <summary>
/// Result of observing a file-system entry without confusing "does not exist" with
/// "could not be read". A permission denial is <see cref="Unknown"/>, never
/// <see cref="Missing"/>: an unreadable folder is not proof that it was removed.
/// </summary>
internal enum PathState
{
    /// <summary>The entry exists and has the expected kind (file or directory).</summary>
    Present,

    /// <summary>The entry was reported absent by the file system.</summary>
    Missing,

    /// <summary>The entry could not be inspected (permission, sharing or I/O failure).</summary>
    Unknown,
}

/// <summary>
/// Non-throwing file-system probes and path normalization shared by the uninstaller and the
/// elevation helper. No WPF, Revit or network access.
/// </summary>
internal static class PathProbe
{
    /// <summary>Both separators, so folders compare with or without a trailing slash on either OS.</summary>
    private static readonly char[] DirectorySeparators = { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar };

    /// <summary>
    /// Observes a directory. A file at the path, or a path that no longer exists, is
    /// <see cref="PathState.Missing"/>; an access or I/O failure is <see cref="PathState.Unknown"/>.
    /// Never throws.
    /// </summary>
    /// <param name="path">Directory path.</param>
    /// <returns>Presence, absence or an inconclusive check.</returns>
    internal static PathState ObserveDirectory(string path) => Observe(path, expectDirectory: true);

    /// <summary>
    /// Observes a file. A directory at the path, or a path that no longer exists, is
    /// <see cref="PathState.Missing"/>; an access or I/O failure is <see cref="PathState.Unknown"/>.
    /// Never throws.
    /// </summary>
    /// <param name="path">File path.</param>
    /// <returns>Presence, absence or an inconclusive check.</returns>
    internal static PathState ObserveFile(string path) => Observe(path, expectDirectory: false);

    /// <summary>
    /// Full path with no trailing separator, except for filesystem roots (<c>C:\</c>,
    /// <c>\\server\share</c>, <c>/</c>), whose only separator is part of the path. Both sides of
    /// every folder comparison go through this method, so <c>C:\x</c> never equals <c>C:\x\</c>.
    /// </summary>
    /// <param name="path">Folder path.</param>
    /// <returns>Absolute normalized path.</returns>
    internal static string NormalizeDirectory(string path)
    {
        string full = Path.GetFullPath(path);
        string trimmed = full.TrimEnd(DirectorySeparators);
        if (trimmed.Length == 0)
        {
            return full;
        }

        // Drive root ("C:\"): keep the separator that TrimEnd removed.
        return trimmed.Length == 2 && trimmed[1] == ':' ? trimmed + Path.DirectorySeparatorChar : trimmed;
    }

    /// <summary>Whether the entry carries <see cref="FileAttributes.ReparsePoint"/>.</summary>
    /// <param name="path">File or directory path.</param>
    /// <returns><c>true</c> only when the attribute was read and is set.</returns>
    internal static bool IsReparsePoint(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch
        {
            return false;
        }
    }

    private static PathState Observe(string? path, bool expectDirectory)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return PathState.Missing;
        }

        try
        {
            FileAttributes attributes = File.GetAttributes(path!);
            bool isDirectory = (attributes & FileAttributes.Directory) != 0;
            return isDirectory == expectDirectory ? PathState.Present : PathState.Missing;
        }
        catch (FileNotFoundException)
        {
            return PathState.Missing;
        }
        catch (DirectoryNotFoundException)
        {
            return PathState.Missing;
        }
        catch (UnauthorizedAccessException)
        {
            return PathState.Unknown;
        }
        catch (IOException)
        {
            return PathState.Unknown;
        }
        catch (System.Security.SecurityException)
        {
            return PathState.Unknown;
        }
        catch (ArgumentException)
        {
            return PathState.Missing;
        }
        catch (NotSupportedException)
        {
            return PathState.Missing;
        }
    }
}
