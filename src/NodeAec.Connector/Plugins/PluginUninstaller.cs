using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using NodeAec.Connector.Config;
using NodeAec.Connector.Diagnostics;
using NodeAec.Connector.Storage;

namespace NodeAec.Connector.Plugins;

/// <summary>Result of an uninstall attempt made by <see cref="PluginUninstaller.Uninstall"/>.</summary>
internal enum UninstallOutcome
{
    /// <summary>Every bundle of the product was deleted.</summary>
    Removed,

    /// <summary>
    /// Revit was holding at least one bundle file: the removal was recorded and is retried on
    /// the next start by <see cref="PluginUninstaller.ReplayPending"/>.
    /// </summary>
    PendingRestart,

    /// <summary>No managed bundle of the product was found in the scanned folders.</summary>
    NotFound,

    /// <summary>The request was refused or the bundles could not be removed or scheduled.</summary>
    Failed,
}

/// <summary>
/// Outcome of an uninstall attempt, with the number of bundles handled and a display-ready
/// message (never exception text).
/// </summary>
internal sealed class UninstallResult
{
    /// <summary>Creates a result.</summary>
    /// <param name="outcome">What happened.</param>
    /// <param name="removedCount">Bundles deleted in this attempt.</param>
    /// <param name="pendingCount">Bundles scheduled for removal on the next Revit start.</param>
    /// <param name="message">Display-ready message.</param>
    public UninstallResult(UninstallOutcome outcome, int removedCount, int pendingCount, string message)
    {
        Outcome = outcome;
        RemovedCount = removedCount;
        PendingCount = pendingCount;
        Message = message;
    }

    /// <summary>What happened.</summary>
    public UninstallOutcome Outcome { get; }

    /// <summary>Bundles deleted in this attempt.</summary>
    public int RemovedCount { get; }

    /// <summary>Bundles scheduled for removal on the next Revit start.</summary>
    public int PendingCount { get; }

    /// <summary>Display-ready message for the user.</summary>
    public string Message { get; }
}

/// <summary>
/// One bundle whose deletion was postponed because Revit was using its files, persisted in
/// <c>pending-uninstalls.json</c> and retried on the next start.
/// </summary>
internal sealed class PendingUninstallEntry
{
    /// <summary>Product slug the bundle belongs to.</summary>
    [JsonPropertyName("slug")]
    public string Slug { get; set; } = string.Empty;

    /// <summary>Absolute <c>.bundle</c> folder scheduled for removal.</summary>
    [JsonPropertyName("bundlePath")]
    public string BundlePath { get; set; } = string.Empty;

    /// <summary>When the removal was requested (UTC).</summary>
    [JsonPropertyName("requestedAtUtc")]
    public DateTimeOffset RequestedAtUtc { get; set; }

    /// <summary>How many startup replays have already failed to delete this bundle.</summary>
    [JsonPropertyName("attempts")]
    public int Attempts { get; set; }
}

/// <summary>
/// Persists the bundles whose removal was postponed to the next Revit start in
/// <c>%APPDATA%\NodeAec\pending-uninstalls.json</c>. Reads and writes never throw: a missing or
/// corrupt file simply means "nothing pending", and a failed write is reported by
/// <see cref="Add"/> / <see cref="Save"/>.
/// </summary>
internal static class PendingUninstallStore
{
    /// <summary>File name in the Connector base directory.</summary>
    internal const string FileName = "pending-uninstalls.json";

    /// <summary>Indented JSON with fixed property names, readable by support without tooling.</summary>
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
    };

    /// <summary>The pending file in the Connector base directory.</summary>
    /// <returns>Absolute path; the file may not exist.</returns>
    internal static string DefaultFilePath() => Path.Combine(LeaseStorage.GetBaseDirectory(), FileName);

    /// <summary>
    /// Reads the pending entries. A missing file returns an empty list; malformed JSON, an
    /// unreadable file, or entries without slug/path are discarded with a warning. The
    /// <see cref="PendingUninstallEntry.Attempts"/> counter is read back, so a replay failure is
    /// never forgotten between sessions; an entry written before the counter existed loads as 0.
    /// </summary>
    /// <param name="filePath">Pending file path.</param>
    /// <returns>Entries that can be replayed; empty when there are none.</returns>
    internal static IReadOnlyList<PendingUninstallEntry> Load(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return Array.Empty<PendingUninstallEntry>();
        }

        try
        {
            if (!File.Exists(filePath))
            {
                return Array.Empty<PendingUninstallEntry>();
            }

            string json = File.ReadAllText(filePath);
            var parsed = JsonSerializer.Deserialize<List<PendingUninstallEntry>>(json, JsonOptions);
            if (parsed == null)
            {
                return Array.Empty<PendingUninstallEntry>();
            }

            var entries = new List<PendingUninstallEntry>(parsed.Count);
            foreach (var entry in parsed)
            {
                if (entry == null)
                {
                    continue;
                }

                if (string.IsNullOrWhiteSpace(entry.Slug) || string.IsNullOrWhiteSpace(entry.BundlePath))
                {
                    ConnectorLog.Write("WARN", "Entrada de desinstalação pendente inválida descartada.");
                    continue;
                }

                entries.Add(entry);
            }

            return entries;
        }
        catch (Exception ex)
        {
            ConnectorLog.Write("WARN", $"Não foi possível ler as desinstalações pendentes: {ex.GetType().Name}.");
            return Array.Empty<PendingUninstallEntry>();
        }
    }

    /// <summary>
    /// Writes the pending entries with <see cref="LeaseStorage.WriteAllBytesAtomic"/>; an empty
    /// list deletes the file (best-effort) so no stale entry survives. The whole entry is
    /// serialized, so <see cref="PendingUninstallEntry.Attempts"/> survives the rewrite.
    /// </summary>
    /// <param name="filePath">Pending file path.</param>
    /// <param name="entries">Entries to keep.</param>
    /// <returns><c>true</c> when the file matches <paramref name="entries"/>; <c>false</c> when the write failed.</returns>
    internal static bool Save(string filePath, IReadOnlyList<PendingUninstallEntry> entries)
    {
        try
        {
            var snapshot = new List<PendingUninstallEntry>(entries == null ? 0 : entries.Count);
            if (entries != null)
            {
                foreach (var entry in entries)
                {
                    if (entry != null)
                    {
                        snapshot.Add(entry);
                    }
                }
            }

            if (snapshot.Count == 0)
            {
                if (!string.IsNullOrWhiteSpace(filePath) && File.Exists(filePath))
                {
                    File.Delete(filePath);
                }

                return true;
            }

            string json = JsonSerializer.Serialize(snapshot, JsonOptions);
            LeaseStorage.WriteAllBytesAtomic(filePath, Encoding.UTF8.GetBytes(json));
            return true;
        }
        catch (Exception ex)
        {
            ConnectorLog.Write("ERROR", $"Não foi possível salvar as desinstalações pendentes: {ex.GetType().Name}.");
            return false;
        }
    }

    /// <summary>
    /// Merges <paramref name="entries"/> with the pending file, deduplicating by
    /// (<see cref="PendingUninstallEntry.Slug"/>, <see cref="PendingUninstallEntry.BundlePath"/>)
    /// case-insensitively and saving atomically. Entries already pending keep their original
    /// <see cref="PendingUninstallEntry.RequestedAtUtc"/>.
    /// </summary>
    /// <param name="filePath">Pending file path.</param>
    /// <param name="entries">New entries to append.</param>
    /// <returns><c>false</c> when the file could not be written.</returns>
    internal static bool Add(string filePath, IEnumerable<PendingUninstallEntry> entries)
    {
        if (entries == null)
        {
            return false;
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var merged = new List<PendingUninstallEntry>();

        foreach (var existing in Load(filePath))
        {
            if (seen.Add(Key(existing)))
            {
                merged.Add(existing);
            }
        }

        foreach (var entry in entries)
        {
            if (entry == null ||
                string.IsNullOrWhiteSpace(entry.Slug) ||
                string.IsNullOrWhiteSpace(entry.BundlePath))
            {
                continue;
            }

            if (seen.Add(Key(entry)))
            {
                merged.Add(entry);
            }
        }

        return Save(filePath, merged);
    }

    /// <summary>Identity of a pending entry: slug and bundle path compared case-insensitively.</summary>
    /// <param name="entry">Entry to identify.</param>
    /// <returns>The deduplication key.</returns>
    private static string Key(PendingUninstallEntry entry) => entry.Slug + "\u0000" + entry.BundlePath;
}

/// <summary>
/// Removes a partner plugin's Autodesk bundles from the <c>ApplicationPlugins</c> folders.
/// Only folders that pass <see cref="IsManagedBundleForSlug"/> (a direct <c>*.bundle</c> child of
/// an allowed root whose <c>NodeAec.product.json</c> names the product) are ever touched; the
/// Connector's own bundle is refused. Bundles locked by a running Revit are recorded in
/// <see cref="PendingUninstallStore"/> and removed on the next start. No WPF, Revit or network.
/// </summary>
internal static class PluginUninstaller
{
    /// <summary>Message shown when a bundle could not be deleted because Revit was using it.</summary>
    internal const string PendingRestartMessage =
        "Feche o Revit para concluir a desinstalação. O plugin será removido na próxima abertura.";

    /// <summary>Largest <c>NodeAec.product.json</c> read; anything bigger is not a real product file.</summary>
    private const long MaxProductFileBytes = 256 * 1024;

    /// <summary>
    /// Maximum startup replay failures tolerated before a pending entry is discarded (e.g. persistent
    /// ACL denial in ProgramData without elevation), preventing an infinite pending state.
    /// </summary>
    internal const int MaxReplayAttempts = 3;

    /// <summary>Both separators, so root folders are compared without a trailing slash on either OS.</summary>
    private static readonly char[] DirectorySeparators = { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar };

    /// <summary>
    /// Whether <paramref name="bundleDir"/> is a bundle this Connector may delete on behalf of
    /// <paramref name="expectedSlug"/>: the slug is valid and is not the Connector's, the folder
    /// is a direct <c>*.bundle</c> child of one of <paramref name="allowedRoots"/>, its
    /// <c>NodeAec.product.json</c> is small and well formed, and it names exactly that slug.
    /// Symbolic links and NTFS junctions (<see cref="FileAttributes.ReparsePoint"/>) are rejected
    /// for both the bundle folder and its product file, so a link inside a trusted root can never
    /// redirect the deletion to a folder outside it. Never throws.
    /// </summary>
    /// <param name="bundleDir">Candidate bundle folder.</param>
    /// <param name="expectedSlug">Slug of the product being uninstalled.</param>
    /// <param name="allowedRoots">Folders whose direct children may be bundles.</param>
    /// <returns><c>true</c> only when the bundle belongs to the product and is inside a trusted root.</returns>
    internal static bool IsManagedBundleForSlug(string bundleDir, string expectedSlug, IEnumerable<string> allowedRoots)
    {
        try
        {
            if (!ProductSlugs.IsValid(expectedSlug) ||
                string.Equals(expectedSlug, ConnectorConfig.ProductSlug, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (string.IsNullOrWhiteSpace(bundleDir))
            {
                return false;
            }

            string fullBundle = NormalizeDirectory(bundleDir!);
            string? folderName = Path.GetFileName(fullBundle);
            if (string.IsNullOrEmpty(folderName) ||
                !folderName!.EndsWith(".bundle", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            // A symlink/junction named "X.bundle" would make the trusted-root check meaningless:
            // deleting it (recursive) could reach a folder outside the allowed roots.
            if (!Directory.Exists(fullBundle) ||
                (File.GetAttributes(fullBundle) & FileAttributes.ReparsePoint) != 0)
            {
                return false;
            }

            string? parent = Directory.GetParent(fullBundle)?.FullName;
            if (parent == null || !IsUnderAnyRoot(parent, allowedRoots))
            {
                return false;
            }

            string productFile = Path.Combine(fullBundle, PluginInventory.ProductFileName);
            var info = new FileInfo(productFile);
            if (!info.Exists ||
                (info.Attributes & FileAttributes.ReparsePoint) != 0 ||
                info.Length > MaxProductFileBytes)
            {
                return false;
            }

            return PluginInventory.TryParseProductFile(File.ReadAllText(productFile), out string actualSlug, out _) &&
                   string.Equals(actualSlug, expectedSlug, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex)
        {
            ConnectorLog.Write("WARN", $"Bundle não pôde ser validado para desinstalação: {ex.GetType().Name}.");
            return false;
        }
    }

    /// <summary>
    /// Deletes every managed bundle of <paramref name="slug"/> found directly under
    /// <paramref name="roots"/>. Bundles locked by Revit are recorded in
    /// <paramref name="pendingFilePath"/> and reported as <see cref="UninstallOutcome.PendingRestart"/>.
    /// </summary>
    /// <param name="slug">Product slug to uninstall.</param>
    /// <param name="roots">Folders to scan (normally <see cref="InstalledBundleScanner.DefaultRoots"/>).</param>
    /// <param name="pendingFilePath">Pending file written when a bundle is locked.</param>
    /// <param name="deleteDirectory">Override for tests; defaults to <see cref="Directory.Delete(string, bool)"/> recursive.</param>
    /// <returns>The outcome, the counts and a display-ready message.</returns>
    internal static UninstallResult Uninstall(
        string slug,
        IEnumerable<string> roots,
        string pendingFilePath,
        Action<string>? deleteDirectory = null)
    {
        if (!ProductSlugs.IsValid(slug) ||
            string.Equals(slug, ConnectorConfig.ProductSlug, StringComparison.OrdinalIgnoreCase))
        {
            return new UninstallResult(
                UninstallOutcome.Failed,
                0,
                0,
                "Este plugin não pode ser desinstalado pelo Connector.");
        }

        Action<string> delete = deleteDirectory ?? (path => Directory.Delete(path, recursive: true));
        var rootList = roots == null ? new List<string>() : new List<string>(roots);
        var pending = new List<PendingUninstallEntry>();
        int removedCount = 0;
        int foundCount = 0;
        bool failed = false;

        foreach (string root in rootList)
        {
            string[] bundleDirs;
            try
            {
                if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
                {
                    continue;
                }

                bundleDirs = Directory.GetDirectories(root, "*.bundle");
            }
            catch (Exception ex)
            {
                ConnectorLog.Write("WARN", $"Não foi possível listar os bundles instalados: {ex.GetType().Name}.");
                failed = true;
                continue;
            }

            foreach (string dir in bundleDirs)
            {
                if (!IsManagedBundleForSlug(dir, slug, rootList))
                {
                    continue;
                }

                foundCount++;
                string fullDir;
                try
                {
                    fullDir = NormalizeDirectory(dir);
                }
                catch (Exception ex)
                {
                    ConnectorLog.Write("WARN", $"Caminho de bundle inválido ignorado: {ex.GetType().Name}.");
                    failed = true;
                    continue;
                }

                try
                {
                    delete(fullDir);
                    removedCount++;
                    ConnectorLog.Write("INFO", $"Bundle removido: {SafeName(fullDir)}.");
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    // Revit keeps the add-in DLLs loaded: stop it from loading the bundle on the
                    // next start by removing only PackageContents.xml (NodeAec.product.json stays,
                    // so the folder keeps being recognized as this product's bundle), and schedule
                    // the whole folder for deletion. Best-effort: a locked file stays for ReplayPending.
                    TryDeleteBestEffort(Path.Combine(fullDir, "PackageContents.xml"));
                    pending.Add(new PendingUninstallEntry
                    {
                        Slug = slug,
                        BundlePath = fullDir,
                        RequestedAtUtc = DateTimeOffset.UtcNow,
                    });
                    ConnectorLog.Write("WARN", $"Bundle em uso; remoção agendada: {SafeName(fullDir)}.");
                }
                catch (Exception ex)
                {
                    ConnectorLog.Write("WARN", $"Falha ao remover o bundle {SafeName(fullDir)}: {ex.GetType().Name}.");
                    failed = true;
                }
            }
        }

        if (foundCount == 0 && !failed)
        {
            return new UninstallResult(
                UninstallOutcome.NotFound,
                0,
                0,
                "Plugin não encontrado neste computador.");
        }

        if (pending.Count > 0)
        {
            if (!PendingUninstallStore.Add(pendingFilePath, pending))
            {
                return new UninstallResult(
                    UninstallOutcome.Failed,
                    removedCount,
                    0,
                    "O plugin não pôde ser removido e a remoção pendente não foi salva. Feche o Revit e tente novamente.");
            }

            return new UninstallResult(UninstallOutcome.PendingRestart, removedCount, pending.Count, PendingRestartMessage);
        }

        if (failed)
        {
            return new UninstallResult(
                UninstallOutcome.Failed,
                removedCount,
                0,
                "Não foi possível desinstalar o plugin. Feche o Revit e tente novamente.");
        }

        return new UninstallResult(UninstallOutcome.Removed, removedCount, 0, "Plugin desinstalado com sucesso.");
    }

    /// <summary>
    /// Retries the removals recorded in <paramref name="pendingFilePath"/>: entries whose folder
    /// is gone, or no longer passes <see cref="IsManagedBundleForSlug"/>, are discarded; folders
    /// that can be deleted now are removed; the rest stay pending (for example, Revit still open),
    /// up to <see cref="MaxReplayAttempts"/> failed replays — after that the entry is discarded so
    /// a permanent denial (ACL without elevation) cannot keep the queue alive forever.
    /// Never throws.
    /// </summary>
    /// <param name="roots">Trusted <c>ApplicationPlugins</c> folders.</param>
    /// <param name="pendingFilePath">Pending file path.</param>
    /// <param name="deleteDirectory">Override for tests; defaults to recursive <see cref="Directory.Delete(string, bool)"/>.</param>
    /// <returns>Folders removed now, folders still pending, and entries discarded as stale.</returns>
    internal static (int Removed, int StillPending, int Discarded) ReplayPending(
        IEnumerable<string> roots,
        string pendingFilePath,
        Action<string>? deleteDirectory = null)
    {
        int removed = 0;
        int discarded = 0;
        var remaining = new List<PendingUninstallEntry>();

        try
        {
            var entries = PendingUninstallStore.Load(pendingFilePath);
            if (entries.Count == 0)
            {
                return (0, 0, 0);
            }

            Action<string> delete = deleteDirectory ?? (path => Directory.Delete(path, recursive: true));
            var rootList = roots == null ? new List<string>() : new List<string>(roots);

            foreach (var entry in entries)
            {
                try
                {
                    if (!Directory.Exists(entry.BundlePath))
                    {
                        discarded++;
                        continue;
                    }

                    if (!IsManagedBundleForSlug(entry.BundlePath, entry.Slug, rootList))
                    {
                        ConnectorLog.Write(
                            "WARN",
                            $"Remoção pendente descartada para {SafeName(entry.BundlePath)}: o bundle não pertence mais ao Node.aec.");
                        discarded++;
                        continue;
                    }

                    delete(entry.BundlePath);
                    removed++;
                    ConnectorLog.Write("INFO", $"Remoção pendente concluída: {SafeName(entry.BundlePath)}.");
                }
                catch (Exception ex)
                {
                    // Every failed replay is counted; a permanent failure (ACL denial in
                    // ProgramData without elevation) must not keep the entry pending forever.
                    entry.Attempts++;
                    if (entry.Attempts >= MaxReplayAttempts)
                    {
                        discarded++;
                        ConnectorLog.Write(
                            "WARN",
                            $"Remoção pendente descartada após {MaxReplayAttempts} tentativas para {SafeName(entry.BundlePath)}: {ex.GetType().Name}.");
                    }
                    else
                    {
                        remaining.Add(entry);
                        ConnectorLog.Write(
                            "WARN",
                            $"Remoção pendente adiada para {SafeName(entry.BundlePath)} (tentativa {entry.Attempts}/{MaxReplayAttempts}): {ex.GetType().Name}.");
                    }
                }
            }

            PendingUninstallStore.Save(pendingFilePath, remaining);
            return (removed, remaining.Count, discarded);
        }
        catch (Exception ex)
        {
            // An unexpected failure outside the per-entry guard leaves the file untouched, so
            // the entries not processed yet are retried on the next start.
            ConnectorLog.Write("WARN", $"Reprocessamento de desinstalações pendentes interrompido: {ex.GetType().Name}.");
            return (removed, remaining.Count, discarded);
        }
    }

    /// <summary>
    /// Full path with no trailing separator, except for filesystem roots (<c>C:\</c>,
    /// <c>\\server\share</c>, <c>/</c>), whose only separator is part of the path. Both sides of
    /// every folder comparison go through this method, so <c>C:\x</c> never equals <c>C:\x\</c>.
    /// </summary>
    /// <param name="path">Folder path.</param>
    /// <returns>Absolute normalized path.</returns>
    private static string NormalizeDirectory(string path)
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

    /// <summary>Whether <paramref name="parent"/> equals one of the normalized allowed roots.</summary>
    /// <param name="parent">Parent folder of a candidate bundle.</param>
    /// <param name="allowedRoots">Trusted folders.</param>
    /// <returns><c>true</c> for an exact case-insensitive match.</returns>
    private static bool IsUnderAnyRoot(string parent, IEnumerable<string> allowedRoots)
    {
        if (allowedRoots == null)
        {
            return false;
        }

        string normalizedParent = NormalizeDirectory(parent);
        foreach (string root in allowedRoots)
        {
            if (string.IsNullOrWhiteSpace(root))
            {
                continue;
            }

            try
            {
                if (string.Equals(normalizedParent, NormalizeDirectory(root), StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            catch (Exception ex)
            {
                ConnectorLog.Write("WARN", $"Raiz de plugins inválida ignorada: {ex.GetType().Name}.");
            }
        }

        return false;
    }

    /// <summary>Deletes one file if it exists, silently swallowing a locked-file failure.</summary>
    /// <param name="filePath">File to delete.</param>
    private static void TryDeleteBestEffort(string filePath)
    {
        try
        {
            if (File.Exists(filePath))
            {
                File.Delete(filePath);
            }
        }
        catch
        {
            // Best-effort: a locked file stays and the whole folder is retried by ReplayPending.
        }
    }

    /// <summary>File or folder name for logs, never throwing on an invalid path.</summary>
    /// <param name="path">Path to shorten.</param>
    /// <returns>The last segment, or <c>(bundle)</c> when it cannot be read.</returns>
    private static string SafeName(string path)
    {
        try
        {
            string? name = Path.GetFileName(path);
            return string.IsNullOrEmpty(name) ? "(bundle)" : name!;
        }
        catch
        {
            return "(bundle)";
        }
    }
}
