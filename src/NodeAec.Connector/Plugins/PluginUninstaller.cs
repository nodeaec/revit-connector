using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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
    /// <summary>Every bundle of the product was deleted (folder observed missing).</summary>
    Removed,

    /// <summary>
    /// The bundle remains because Revit (or another process) is holding its files: the removal
    /// was recorded and is retried by <see cref="PluginUninstaller.ReplayPending"/>.
    /// </summary>
    PendingRestart,

    /// <summary>
    /// The bundle remains because Windows denied the deletion (ACL): the removal is recorded and
    /// the panel offers "Remover como administrador".
    /// </summary>
    PermissionDenied,

    /// <summary>No managed bundle of the product was found in the scanned folders.</summary>
    NotFound,

    /// <summary>The request was refused, the metadata could not be read, or nothing could be scheduled.</summary>
    Failed,
}

/// <summary>Stable reasons persisted with a pending uninstall entry.</summary>
internal static class PendingUninstallReasons
{
    /// <summary>Windows denied the deletion (ACL); elevation is the resolution path.</summary>
    internal const string Permission = "permission";

    /// <summary>A file is in use (loaded DLL or open handle); closing Revit is the resolution path.</summary>
    internal const string Locked = "locked";

    /// <summary>The cause could not be classified or the metadata could not be verified.</summary>
    internal const string Unknown = "unknown";

    /// <summary>Normalizes a value read from disk; unknown strings become <see cref="Unknown"/>.</summary>
    /// <param name="reason">Stored value.</param>
    /// <returns>A known reason, or <c>null</c> for a legacy entry without one.</returns>
    internal static string? Normalize(string? reason)
    {
        if (string.IsNullOrWhiteSpace(reason))
        {
            return null;
        }

        string value = reason!.Trim();
        if (string.Equals(value, Permission, StringComparison.OrdinalIgnoreCase))
        {
            return Permission;
        }

        if (string.Equals(value, Locked, StringComparison.OrdinalIgnoreCase))
        {
            return Locked;
        }

        return Unknown;
    }

    /// <summary>Classifies a deletion exception as permission, lock or unknown.</summary>
    /// <param name="ex">Exception raised by the deletion.</param>
    /// <returns>The persisted reason.</returns>
    internal static string FromException(Exception ex)
    {
        if (ex is UnauthorizedAccessException || ex is System.Security.SecurityException)
        {
            return Permission;
        }

        if (ex is IOException)
        {
            return Locked;
        }

        return Unknown;
    }
}

/// <summary>
/// Display-ready pt-BR messages for pending removals. No absolute path, URL or machine id is
/// included: the text names the next action, not the computer's layout.
/// </summary>
internal static class PendingUninstallMessages
{
    /// <summary>Permission denied while the manifest may still make the plugin load.</summary>
    internal const string Permission =
        "A remoção precisa de permissão de administrador. Use \"Remover como administrador\" para concluir.";

    /// <summary>Permission denied after the manifest was already removed (plugin disabled).</summary>
    internal const string PermissionDisabled =
        "O plugin não será mais carregado pelo Revit. A pasta restante continua protegida pela permissão de máquina: use \"Remover como administrador\" novamente para apagá-la.";

    /// <summary>Files locked by Revit, manifest still present.</summary>
    internal const string Locked =
        "Feche o Revit para concluir a desinstalação. O plugin será removido na próxima abertura.";

    /// <summary>Files locked by Revit after the manifest was removed (plugin disabled).</summary>
    internal const string LockedDisabled =
        "O plugin não será mais carregado pelo Revit. Feche e reabra o Revit e use \"Remover como administrador\" novamente para apagar a pasta restante.";

    /// <summary>Locked residual in a per-user folder, where the helper is not offered.</summary>
    internal const string LockedDisabledWithoutElevation =
        "O plugin não será mais carregado pelo Revit. Feche e reabra o Revit para remover a pasta restante.";

    /// <summary>Residual machine folder after the helper disabled the manifest.</summary>
    internal const string MachineResidual =
        "O plugin foi desativado e não será mais carregado. A pasta restante continua protegida pela permissão de máquina: feche e reabra o Revit e use \"Remover como administrador\" novamente para apagá-la.";

    /// <summary>One copy was removed, but another copy/entry of the same product remains.</summary>
    internal const string CopyRemovedStillPending =
        "Uma cópia foi removida, mas ainda há outra cópia deste plugin instalada. Conclua a remoção pendente para finalizar.";

    /// <summary>One copy was removed, but the inventory could not prove no copy remains.</summary>
    internal const string CannotConfirmAllCopies =
        "Uma cópia foi removida, mas não foi possível confirmar que todas as cópias foram apagadas. Verifique o painel e tente novamente.";

    /// <summary>Unclassified failure; the elevation action is the remaining path.</summary>
    internal const string Unknown =
        "A remoção não foi concluída. Use \"Remover como administrador\" para concluir ou tente novamente.";

    /// <summary>Unclassified failure after the manifest was removed.</summary>
    internal const string UnknownDisabled =
        "O plugin não será mais carregado pelo Revit. Feche e reabra o Revit e use \"Remover como administrador\" novamente para apagar a pasta restante.";

    /// <summary>Pending removal recorded in memory but not persisted for the next start.</summary>
    internal const string PersistFailed =
        "Não foi possível registrar a remoção pendente para a próxima abertura.";

    /// <summary>Permission denied in a folder the elevated helper cannot touch (per-user).</summary>
    internal const string PermissionWithoutElevation =
        "A remoção precisa de permissão de administrador nesta pasta. Peça a um administrador para corrigir as permissões e tente novamente.";

    /// <summary>Permission denied and the plugin is already disabled, but elevation is unavailable.</summary>
    internal const string PermissionDisabledWithoutElevation =
        "O plugin não será mais carregado pelo Revit. A pasta restante precisa de permissão de administrador; peça a um administrador para corrigir as permissões.";

    /// <summary>Unclassified failure in a folder the elevated helper cannot touch (per-user).</summary>
    internal const string UnknownWithoutElevation =
        "A remoção não foi concluída. Verifique as permissões da pasta e tente novamente.";

    /// <summary>
    /// Message for one or more pending entries of the same product. A permission denial wins over
    /// a lock because it is the stronger blocker; the row only says "disabled" when every entry's
    /// manifest was observed missing.
    /// </summary>
    /// <param name="entries">Pending entries of the row.</param>
    /// <param name="elevationAvailable">Whether the panel can offer the administrator action for this row.</param>
    /// <returns>Display-ready message.</returns>
    internal static string Describe(IEnumerable<PendingUninstallEntry>? entries, bool elevationAvailable = true)
    {
        var list = entries?.Where(entry => entry != null).ToList() ?? new List<PendingUninstallEntry>();
        if (list.Count == 0)
        {
            return elevationAvailable ? Unknown : UnknownWithoutElevation;
        }

        bool disabled = list.All(entry => entry.ManifestRemoved);
        string? reason = list.Select(entry => PendingUninstallReasons.Normalize(entry.Reason))
            .FirstOrDefault(value => value == PendingUninstallReasons.Permission);
        reason ??= list.Select(entry => PendingUninstallReasons.Normalize(entry.Reason))
            .FirstOrDefault(value => value == PendingUninstallReasons.Unknown);
        reason ??= PendingUninstallReasons.Locked;
        return Describe(reason, disabled, elevationAvailable);
    }

    /// <summary>Message for a stored reason and the observed manifest state.</summary>
    /// <param name="reason">Permission, lock, unknown or a legacy <c>null</c>.</param>
    /// <param name="manifestRemoved">Whether <c>PackageContents.xml</c> was observed missing.</param>
    /// <param name="elevationAvailable">Whether the panel can offer the administrator action.</param>
    /// <returns>Display-ready message.</returns>
    internal static string Describe(string? reason, bool manifestRemoved, bool elevationAvailable = true)
    {
        switch (PendingUninstallReasons.Normalize(reason))
        {
            case PendingUninstallReasons.Permission:
                if (!elevationAvailable)
                {
                    return manifestRemoved ? PermissionDisabledWithoutElevation : PermissionWithoutElevation;
                }

                return manifestRemoved ? PermissionDisabled : Permission;
            case PendingUninstallReasons.Locked:
                if (manifestRemoved)
                {
                    return elevationAvailable ? LockedDisabled : LockedDisabledWithoutElevation;
                }

                return Locked;
            default:
                if (!elevationAvailable)
                {
                    return UnknownWithoutElevation;
                }

                return manifestRemoved ? UnknownDisabled : Unknown;
        }
    }
}

/// <summary>
/// Outcome of an uninstall attempt, with the number of bundles handled, the pending entries that
/// must stay visible, and a display-ready message (never exception text).
/// </summary>
internal sealed class UninstallResult
{
    /// <summary>Creates a result.</summary>
    /// <param name="outcome">What happened.</param>
    /// <param name="removedCount">Bundles deleted in this attempt.</param>
    /// <param name="pendingCount">Bundles recorded as pending.</param>
    /// <param name="message">Display-ready message.</param>
    /// <param name="pendingEntries">Entries recorded (or kept in memory when the file write failed).</param>
    public UninstallResult(
        UninstallOutcome outcome,
        int removedCount,
        int pendingCount,
        string message,
        IReadOnlyList<PendingUninstallEntry>? pendingEntries = null)
    {
        Outcome = outcome;
        RemovedCount = removedCount;
        PendingCount = pendingCount;
        Message = message;
        PendingEntries = pendingEntries ?? Array.Empty<PendingUninstallEntry>();
    }

    /// <summary>What happened.</summary>
    public UninstallOutcome Outcome { get; }

    /// <summary>Bundles deleted in this attempt.</summary>
    public int RemovedCount { get; }

    /// <summary>Bundles recorded as pending.</summary>
    public int PendingCount { get; }

    /// <summary>Display-ready message for the user.</summary>
    public string Message { get; }

    /// <summary>Pending entries written (or kept in memory when the write failed).</summary>
    public IReadOnlyList<PendingUninstallEntry> PendingEntries { get; }
}

/// <summary>
/// One bundle whose deletion did not finish, persisted in <c>pending-uninstalls.json</c> and
/// retried on the next start. The first four properties are the 0.5.0 contract; the rest are
/// optional additions read with defaults by both old and new builds.
/// </summary>
internal sealed class PendingUninstallEntry
{
    /// <summary>Product slug the bundle belongs to.</summary>
    [JsonPropertyName("slug")]
    public string Slug { get; set; } = string.Empty;

    /// <summary>Absolute <c>.bundle</c> folder still present (or believed present).</summary>
    [JsonPropertyName("bundlePath")]
    public string BundlePath { get; set; } = string.Empty;

    /// <summary>When the removal was requested (UTC).</summary>
    [JsonPropertyName("requestedAtUtc")]
    public DateTimeOffset RequestedAtUtc { get; set; }

    /// <summary>How many removal failures were recorded (diagnostic; never used to discard).</summary>
    [JsonPropertyName("attempts")]
    public int Attempts { get; set; }

    /// <summary>
    /// Why automatic removal did not finish: <c>permission</c>, <c>locked</c>, <c>unknown</c>, or
    /// <c>null</c> for an entry written by 0.5.0.
    /// </summary>
    [JsonPropertyName("reason")]
    public string? Reason { get; set; }

    /// <summary>Whether <c>PackageContents.xml</c> was observed missing (plugin disabled).</summary>
    [JsonPropertyName("manifestRemoved")]
    public bool ManifestRemoved { get; set; }
}

/// <summary>
/// Persists the bundles whose removal did not finish in
/// <c>%APPDATA%\NodeAec\pending-uninstalls.json</c>. Reads and writes never throw: a missing or
/// corrupt file simply means "nothing pending", and a failed write is reported by
/// <see cref="Add"/> / <see cref="Save"/> / <see cref="Remove"/>.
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

    /// <summary>
    /// Serializes every read-modify-write of the queue inside this process. Startup replay and a
    /// manual uninstall can otherwise load the same list and the last writer would drop the
    /// other's entries. The lock is process-local; two Revit processes still need the atomic
    /// file swap to avoid a corrupt file, and the last complete queue wins.
    /// </summary>
    internal static readonly object SyncRoot = new();

    /// <summary>The pending file in the Connector base directory.</summary>
    /// <returns>Absolute path; the file may not exist.</returns>
    internal static string DefaultFilePath() => Path.Combine(LeaseStorage.GetBaseDirectory(), FileName);

    /// <summary>
    /// Reads the pending entries. A missing file returns an empty list; malformed JSON, an
    /// unreadable file, or entries without slug/path are discarded with a warning. Legacy
    /// entries without <see cref="PendingUninstallEntry.Reason"/> load with <c>null</c> and
    /// <see cref="PendingUninstallEntry.ManifestRemoved"/> <c>false</c>.
    /// </summary>
    /// <param name="filePath">Pending file path.</param>
    /// <returns>Entries that can be replayed; empty when there are none.</returns>
    internal static IReadOnlyList<PendingUninstallEntry> Load(string filePath)
    {
        lock (SyncRoot)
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

                    entry.Reason = PendingUninstallReasons.Normalize(entry.Reason);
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
    }

    /// <summary>
    /// Drops pending entries whose folder is observed missing (removal already happened) and
    /// returns the remaining entries. The file is rewritten only when something was resolved.
    /// An inconclusive probe keeps the entry: absence must be observed, never assumed.
    /// </summary>
    /// <param name="filePath">Pending file path.</param>
    /// <returns>Entries still worth showing.</returns>
    internal static IReadOnlyList<PendingUninstallEntry> Reconcile(string filePath)
    {
        lock (SyncRoot)
        {
            var entries = Load(filePath);
            if (entries.Count == 0)
            {
                return entries;
            }

            var kept = new List<PendingUninstallEntry>(entries.Count);
            foreach (var entry in entries)
            {
                if (PathProbe.ObserveDirectory(entry.BundlePath) == PathState.Missing)
                {
                    ConnectorLog.Write("INFO", $"Desinstalação pendente resolvida (pasta ausente): {SafeName(entry.BundlePath)}.");
                    continue;
                }

                kept.Add(entry);
            }

            if (kept.Count != entries.Count && !Save(filePath, kept))
            {
                ConnectorLog.Write("ERROR", "Não foi possível atualizar o arquivo de desinstalações pendentes.");
            }

            return kept;
        }
    }

    /// <summary>
    /// Writes the pending entries with <see cref="LeaseStorage.WriteAllBytesAtomic"/>; an empty
    /// list deletes the file (best-effort) so no stale entry survives. The whole entry is
    /// serialized, so reason, manifest state and the diagnostic counter survive the rewrite.
    /// </summary>
    /// <param name="filePath">Pending file path.</param>
    /// <param name="entries">Entries to keep.</param>
    /// <returns><c>true</c> when the file matches <paramref name="entries"/>; <c>false</c> when the write failed.</returns>
    internal static bool Save(string filePath, IReadOnlyList<PendingUninstallEntry> entries)
    {
        lock (SyncRoot)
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
        lock (SyncRoot)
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

                string key = Key(entry);
                if (seen.Add(key))
                {
                    merged.Add(entry);
                    continue;
                }

                // A re-request for an already pending bundle keeps the original time and diagnostic
                // counter but adopts the freshest reason/manifest observation.
                var current = merged.FirstOrDefault(existing =>
                    string.Equals(Key(existing), key, StringComparison.OrdinalIgnoreCase));
                if (current != null)
                {
                    current.Reason = entry.Reason ?? current.Reason;
                    current.ManifestRemoved = current.ManifestRemoved || entry.ManifestRemoved;
                }
            }

            return Save(filePath, merged);
        }
    }

    /// <summary>Removes one exact (slug, bundle path) entry and saves the rest.</summary>
    /// <param name="filePath">Pending file path.</param>
    /// <param name="slug">Product slug.</param>
    /// <param name="bundlePath">Bundle folder.</param>
    /// <returns><c>true</c> when the file matches the filtered list (including when nothing changed).</returns>
    internal static bool Remove(string filePath, string slug, string bundlePath)
    {
        lock (SyncRoot)
        {
            var entries = Load(filePath);
            var kept = entries
                .Where(entry => !string.Equals(entry.Slug, slug, StringComparison.OrdinalIgnoreCase) ||
                                !string.Equals(entry.BundlePath, bundlePath, StringComparison.OrdinalIgnoreCase))
                .ToList();
            return kept.Count == entries.Count || Save(filePath, kept);
        }
    }

    /// <summary>
    /// Replaces one exact entry (same slug and bundle path) with an updated reason/manifest state,
    /// serialized with replay and the other queue writers. Returns <c>false</c> when the file
    /// could not be written; the in-memory entry remains visible to the panel.
    /// </summary>
    /// <param name="filePath">Pending file path.</param>
    /// <param name="updated">Entry to persist.</param>
    /// <returns><c>true</c> when the file matches the updated queue.</returns>
    internal static bool Update(string filePath, PendingUninstallEntry updated)
    {
        lock (SyncRoot)
        {
            if (updated == null)
            {
                return false;
            }

            var entries = Load(filePath).ToList();
            bool found = false;
            for (int i = 0; i < entries.Count; i++)
            {
                if (string.Equals(entries[i].Slug, updated.Slug, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(entries[i].BundlePath, updated.BundlePath, StringComparison.OrdinalIgnoreCase))
                {
                    entries[i] = updated;
                    found = true;
                    break;
                }
            }

            if (!found)
            {
                entries.Add(updated);
            }

            return Save(filePath, entries);
        }
    }

    /// <summary>Identity of a pending entry: slug and bundle path compared case-insensitively.</summary>
    /// <param name="entry">Entry to identify.</param>
    /// <returns>The deduplication key.</returns>
    private static string Key(PendingUninstallEntry entry) => entry.Slug + "\u0000" + entry.BundlePath;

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

/// <summary>
/// Removes a partner plugin's Autodesk bundles from the <c>ApplicationPlugins</c> folders.
/// Only folders that pass <see cref="IsManagedBundleForSlug"/> (a direct <c>*.bundle</c> child of
/// an allowed root whose <c>NodeAec.product.json</c> names the product) are ever touched; the
/// Connector's own bundle is refused. <c>PackageContents.xml</c> is removed before the recursive
/// deletion so a loaded DLL cannot keep the plugin loading. A failure is always recorded with its
/// cause and never silently discarded. No WPF, Revit, network or elevation: the explicit
/// "Remover como administrador" action lives in the UI and calls <see cref="ElevatedBundleRemover"/>.
/// </summary>
internal static class PluginUninstaller
{
    /// <summary>Message shown when a bundle could not be deleted because Revit was using it.</summary>
    internal const string PendingRestartMessage = PendingUninstallMessages.Locked;

    /// <summary>Largest <c>NodeAec.product.json</c> read; anything bigger is not a real product file.</summary>
    private const long MaxProductFileBytes = 256 * 1024;

    /// <summary>Name of the Autodesk bundle manifest that makes Revit load the bundle.</summary>
    private const string ManifestFileName = "PackageContents.xml";

    /// <summary>
    /// Whether <paramref name="bundleDir"/> is a bundle this Connector may delete on behalf of
    /// <paramref name="expectedSlug"/>: the slug is valid and is not the Connector's, the folder
    /// is a direct <c>*.bundle</c> child of one of <paramref name="allowedRoots"/>, its
    /// <c>NodeAec.product.json</c> is small and well formed, and it names exactly that slug.
    /// Symbolic links and NTFS junctions (<see cref="FileAttributes.ReparsePoint"/>) are rejected
    /// for the bundle folder, its product file and the root, so a link inside a trusted root can
    /// never redirect the deletion to a folder outside it. Never throws.
    /// </summary>
    /// <param name="bundleDir">Candidate bundle folder.</param>
    /// <param name="expectedSlug">Slug of the product being uninstalled.</param>
    /// <param name="allowedRoots">Folders whose direct children may be bundles.</param>
    /// <returns><c>true</c> only when the bundle belongs to the product and is inside a trusted root.</returns>
    internal static bool IsManagedBundleForSlug(string bundleDir, string expectedSlug, IEnumerable<string> allowedRoots)
    {
        return ProbeManagedBundleForSlug(bundleDir, expectedSlug, allowedRoots) == ManagedBundleState.Managed;
    }

    /// <summary>
    /// Tri-state validation used by the uninstaller and the replay. <see cref="Unknown"/> means
    /// the folder or its metadata could not be read now; callers must keep a pending entry instead
    /// of discarding it. <see cref="ManagedBundleState.NotManaged"/> is a positive conclusion
    /// (different slug, invalid layout, unsafe reparse point).
    /// </summary>
    /// <param name="bundleDir">Candidate bundle folder.</param>
    /// <param name="expectedSlug">Slug of the product being uninstalled.</param>
    /// <param name="allowedRoots">Folders whose direct children may be bundles.</param>
    /// <returns>Validation state.</returns>
    internal static ManagedBundleState ProbeManagedBundleForSlug(string bundleDir, string expectedSlug, IEnumerable<string> allowedRoots)
    {
        return ProbeBundle(bundleDir, expectedSlug, allowedRoots, keepUnverifiableMetadata: false, out _);
    }

    /// <summary>
    /// Deletes every managed bundle of <paramref name="slug"/> found directly under
    /// <paramref name="roots"/>. The manifest is removed before the recursive deletion. A bundle
    /// that cannot be deleted is recorded in <paramref name="pendingFilePath"/> with its cause
    /// (permission or lock) and reported as <see cref="UninstallOutcome.PermissionDenied"/> or
    /// <see cref="UninstallOutcome.PendingRestart"/>.
    /// </summary>
    /// <param name="slug">Product slug to uninstall.</param>
    /// <param name="roots">Folders to scan (normally <see cref="InstalledBundleScanner.DefaultRoots"/>).</param>
    /// <param name="pendingFilePath">Pending file written when a bundle remains.</param>
    /// <param name="deleteDirectory">Override for tests; defaults to recursive <see cref="Directory.Delete(string, bool)"/>.</param>
    /// <param name="deleteFile">Override for tests; defaults to <see cref="File.Delete(string)"/>.</param>
    /// <returns>The outcome, the counts, the pending entries and a display-ready message.</returns>
    internal static UninstallResult Uninstall(
        string slug,
        IEnumerable<string> roots,
        string pendingFilePath,
        Action<string>? deleteDirectory = null,
        Action<string>? deleteFile = null)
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

        Action<string> delete = deleteDirectory ?? DeleteBundleDirectory;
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
                if (string.IsNullOrWhiteSpace(root))
                {
                    continue;
                }

                PathState rootState = PathProbe.ObserveDirectory(root);
                if (rootState == PathState.Missing)
                {
                    continue;
                }

                if (rootState == PathState.Unknown)
                {
                    ConnectorLog.Write("WARN", $"A pasta de plugins não pôde ser verificada: {SafeName(root)}.");
                    failed = true;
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
                ManagedBundleState state = ProbeManagedBundleForSlug(dir, slug, rootList);
                if (state == ManagedBundleState.NotManaged)
                {
                    continue;
                }

                if (state == ManagedBundleState.Unknown)
                {
                    ConnectorLog.Write("WARN", $"Os dados de um bundle não puderam ser lidos; desinstalação adiada: {SafeName(dir)}.");
                    failed = true;
                    continue;
                }

                foundCount++;
                string fullDir;
                try
                {
                    fullDir = PathProbe.NormalizeDirectory(dir);
                }
                catch (Exception ex)
                {
                    ConnectorLog.Write("WARN", $"Caminho de bundle inválido ignorado: {ex.GetType().Name}.");
                    failed = true;
                    continue;
                }

                if (TryRemoveBundle(fullDir, delete, deleteFile, out string reason, out bool manifestRemoved))
                {
                    removedCount++;
                    ConnectorLog.Write("INFO", $"Bundle removido: {SafeName(fullDir)}.");
                    continue;
                }

                pending.Add(new PendingUninstallEntry
                {
                    Slug = slug,
                    BundlePath = fullDir,
                    RequestedAtUtc = DateTimeOffset.UtcNow,
                    Reason = reason,
                    ManifestRemoved = manifestRemoved,
                });
                ConnectorLog.Write(
                    "WARN",
                    $"Bundle mantido ({reason}): {SafeName(fullDir)}. Remoção pendente registrada.");
            }
        }

        if (pending.Count > 0)
        {
            bool saved = PendingUninstallStore.Add(pendingFilePath, pending);
            if (!saved)
            {
                ConnectorLog.Write("ERROR", "A remoção pendente não pôde ser salva; a ação será necessária nesta sessão.");
            }

            bool anyPermission = pending.Any(entry => entry.Reason == PendingUninstallReasons.Permission);
            bool canElevate = pending.Any(entry =>
                ElevatedBundleRemover.CanElevate(entry, ElevatedBundleRemover.MachineRoot()));
            string message = anyPermission
                ? PendingUninstallMessages.Describe(pending, canElevate)
                : pending.All(entry => PendingUninstallReasons.Normalize(entry.Reason) == PendingUninstallReasons.Locked)
                    ? PendingRestartMessage
                    : PendingUninstallMessages.Describe(pending, canElevate);
            if (!saved)
            {
                message += " " + PendingUninstallMessages.PersistFailed;
            }

            return new UninstallResult(
                anyPermission ? UninstallOutcome.PermissionDenied : UninstallOutcome.PendingRestart,
                removedCount,
                pending.Count,
                message,
                pending);
        }

        if (foundCount == 0 && !failed)
        {
            return new UninstallResult(
                UninstallOutcome.NotFound,
                0,
                0,
                "Plugin não encontrado neste computador.");
        }

        if (failed)
        {
            return new UninstallResult(
                UninstallOutcome.Failed,
                removedCount,
                0,
                "Não foi possível desinstalar o plugin. Tente novamente.");
        }

        return new UninstallResult(UninstallOutcome.Removed, removedCount, 0, "Plugin desinstalado com sucesso.");
    }

    /// <summary>
    /// Retries the removals recorded in <paramref name="pendingFilePath"/> without elevation:
    /// entries whose folder is observed missing are discarded; entries that can be validated are
    /// removed (manifest first); a permission/lock/metadata failure keeps the entry with its
    /// reason and attempts counter forever. An entry is discarded only for a positive
    /// <see cref="ManagedBundleState.NotManaged"/> conclusion (different product, unsafe path).
    /// Never throws and never starts an elevated process.
    /// </summary>
    /// <param name="roots">Trusted <c>ApplicationPlugins</c> folders.</param>
    /// <param name="pendingFilePath">Pending file path.</param>
    /// <param name="deleteDirectory">Override for tests; defaults to recursive <see cref="Directory.Delete(string, bool)"/>.</param>
    /// <param name="deleteFile">Override for tests; defaults to <see cref="File.Delete(string)"/>.</param>
    /// <returns>Folders removed now, folders still pending, and entries positively discarded as stale.</returns>
    internal static (int Removed, int StillPending, int Discarded) ReplayPending(
        IEnumerable<string> roots,
        string pendingFilePath,
        Action<string>? deleteDirectory = null,
        Action<string>? deleteFile = null)
    {
        // Serialize the whole read-modify-write with manual uninstalls and elevated retries:
        // otherwise a queue entry added while this replay walks the folders would be overwritten
        // by the replay's stale "remaining" list.
        lock (PendingUninstallStore.SyncRoot)
        {
            return ReplayPendingCore(roots, pendingFilePath, deleteDirectory, deleteFile);
        }
    }

    private static (int Removed, int StillPending, int Discarded) ReplayPendingCore(
        IEnumerable<string> roots,
        string pendingFilePath,
        Action<string>? deleteDirectory,
        Action<string>? deleteFile)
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

            Action<string> delete = deleteDirectory ?? DeleteBundleDirectory;
            var rootList = roots == null ? new List<string>() : new List<string>(roots);

            foreach (var entry in entries)
            {
                try
                {
                    if (PathProbe.ObserveDirectory(entry.BundlePath) == PathState.Missing)
                    {
                        discarded++;
                        continue;
                    }

                    ManagedBundleState state = ProbeBundle(
                        entry.BundlePath,
                        entry.Slug,
                        rootList,
                        keepUnverifiableMetadata: true,
                        out _);
                    if (state == ManagedBundleState.NotManaged)
                    {
                        ConnectorLog.Write(
                            "WARN",
                            $"Remoção pendente descartada para {SafeName(entry.BundlePath)}: o bundle não pertence mais ao Node.aec.");
                        discarded++;
                        continue;
                    }

                    if (state == ManagedBundleState.Unknown)
                    {
                        // Metadata could not be read now (partial deletion or transient I/O):
                        // keep the record and show the action instead of forgetting the plugin.
                        entry.Attempts = BumpAttempts(entry.Attempts);
                        entry.Reason = PendingUninstallReasons.Normalize(entry.Reason) ?? PendingUninstallReasons.Unknown;
                        entry.ManifestRemoved = entry.ManifestRemoved ||
                            PathProbe.ObserveFile(Path.Combine(entry.BundlePath, ManifestFileName)) == PathState.Missing;
                        remaining.Add(entry);
                        ConnectorLog.Write(
                            "WARN",
                            $"Remoção pendente mantida para {SafeName(entry.BundlePath)} (tentativa {entry.Attempts}): dados do bundle indisponíveis.");
                        continue;
                    }

                    if (TryRemoveBundle(entry.BundlePath, delete, deleteFile, out string reason, out bool manifestRemoved))
                    {
                        removed++;
                        ConnectorLog.Write("INFO", $"Remoção pendente concluída: {SafeName(entry.BundlePath)}.");
                        continue;
                    }

                    // Every failed replay is a diagnostic event only: the entry is never dropped
                    // because of the counter (an ACL denial does not heal by itself).
                    entry.Attempts = BumpAttempts(entry.Attempts);
                    entry.Reason = reason;
                    entry.ManifestRemoved = entry.ManifestRemoved || manifestRemoved;
                    remaining.Add(entry);
                    ConnectorLog.Write(
                        "WARN",
                        $"Remoção pendente mantida para {SafeName(entry.BundlePath)} (tentativa {entry.Attempts}): {reason}.");
                }
                catch (Exception ex)
                {
                    // A failure outside the per-entry guard keeps the entry for the next start
                    // instead of losing it.
                    entry.Attempts = BumpAttempts(entry.Attempts);
                    entry.Reason = PendingUninstallReasons.Unknown;
                    remaining.Add(entry);
                    ConnectorLog.Write(
                        "WARN",
                        $"Remoção pendente mantida para {SafeName(entry.BundlePath)} (tentativa {entry.Attempts}): {ex.GetType().Name}.");
                }
            }

            if (!PendingUninstallStore.Save(pendingFilePath, remaining))
            {
                // The previous file is still on disk (atomic write), so the entries are retried
                // on the next start rather than lost.
                ConnectorLog.Write("ERROR", "Não foi possível atualizar o arquivo de desinstalações pendentes.");
            }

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
    /// Default recursive deletion: walks the tree without following reparse points, deletes
    /// <c>NodeAec.product.json</c> last, and restores it if the final directory removal fails.
    /// This keeps the pending entry verifiable after a partial deletion and never traverses a
    /// junction or symbolic link.
    /// </summary>
    /// <param name="bundleDir">Bundle folder to delete.</param>
    private static void DeleteBundleDirectory(string bundleDir)
    {
        if (PathProbe.ObserveDirectory(bundleDir) != PathState.Present)
        {
            return;
        }

        string productFile = Path.Combine(bundleDir, PluginInventory.ProductFileName);
        string? productJson = TryReadProductFile(productFile);
        if (productJson == null)
        {
            // If the marker disappeared after validation, leave the payload for a verified retry.
            return;
        }

        DeleteTree(bundleDir, productFile, deleteSelf: false);
        DeleteFileIfExists(productFile);

        try
        {
            Directory.Delete(bundleDir, recursive: false);
        }
        catch
        {
            TryRestoreProductFile(productFile, productJson);
            throw;
        }
    }

    /// <summary>Deletes the tree bottom-up, never following a reparse point, and skips one path.</summary>
    private static void DeleteTree(string directory, string preserve, bool deleteSelf)
    {
        foreach (string entry in Directory.GetFileSystemEntries(directory))
        {
            if (preserve.Length > 0 &&
                string.Equals(entry, preserve, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            FileAttributes attributes = File.GetAttributes(entry);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                // Delete the link itself: the target is outside this bundle and never touched.
                if ((attributes & FileAttributes.Directory) != 0)
                {
                    Directory.Delete(entry, recursive: false);
                }
                else
                {
                    File.Delete(entry);
                }

                continue;
            }

            if ((attributes & FileAttributes.Directory) != 0)
            {
                DeleteTree(entry, string.Empty, deleteSelf: true);
            }
            else
            {
                DeleteFileIfExists(entry);
            }
        }

        if (deleteSelf)
        {
            Directory.Delete(directory, recursive: false);
        }
    }

    /// <summary>Deletes a file; a missing file is ignored.</summary>
    private static void DeleteFileIfExists(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (FileNotFoundException)
        {
            // Already gone.
        }
        catch (DirectoryNotFoundException)
        {
            // Already gone.
        }
    }

    /// <summary>Reads the marker, returning null only when it has disappeared.</summary>
    private static string? TryReadProductFile(string path)
    {
        try
        {
            return File.ReadAllText(path);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
    }

    private static void TryRestoreProductFile(string path, string content)
    {
        try
        {
            File.WriteAllText(path, content);
        }
        catch
        {
            // Best-effort: the ACL may also deny the restore. The caller keeps the pending entry.
        }
    }

    /// <summary>
    /// Attempts one bundle removal: the fixed manifest first, then the recursive deletion, and
    /// finally a non-ambiguous observation of the folder. A delete call that returns without
    /// removing the folder is a failure, never a success.
    /// </summary>
    /// <param name="fullDir">Normalized bundle folder.</param>
    /// <param name="delete">Recursive deletion delegate.</param>
    /// <param name="deleteFile">Manifest deletion override (tests) or <c>null</c>.</param>
    /// <param name="reason">Persisted failure reason when the bundle remains.</param>
    /// <param name="manifestRemoved">Whether the manifest was observed missing.</param>
    /// <returns><c>true</c> only when the folder was observed missing.</returns>
    private static bool TryRemoveBundle(
        string fullDir,
        Action<string> delete,
        Action<string>? deleteFile,
        out string reason,
        out bool manifestRemoved)
    {
        ManifestRemovalState manifestState = TryDisableManifest(Path.Combine(fullDir, ManifestFileName), deleteFile);
        manifestRemoved = manifestState == ManifestRemovalState.Absent || manifestState == ManifestRemovalState.Removed;

        try
        {
            delete(fullDir);
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is System.Security.SecurityException)
        {
            reason = PickReason(ReasonFromManifest(manifestState), PendingUninstallReasons.FromException(ex));
            return false;
        }
        catch (Exception ex)
        {
            ConnectorLog.Write("WARN", $"Falha ao remover o bundle {SafeName(fullDir)}: {ex.GetType().Name}.");
            reason = PickReason(ReasonFromManifest(manifestState), PendingUninstallReasons.Unknown);
            return false;
        }

        PathState after = PathProbe.ObserveDirectory(fullDir);
        if (after == PathState.Missing)
        {
            reason = string.Empty;
            return true;
        }

        // The folder was not observed missing: a returned delete is not proof of success.
        if (after == PathState.Unknown)
        {
            ConnectorLog.Write("WARN", $"Não foi possível confirmar a remoção de {SafeName(fullDir)} (acesso).");
            reason = PickReason(ReasonFromManifest(manifestState), PendingUninstallReasons.Permission);
        }
        else
        {
            ConnectorLog.Write("WARN", $"A remoção de {SafeName(fullDir)} retornou sem apagar a pasta.");
            reason = PickReason(ReasonFromManifest(manifestState), PendingUninstallReasons.Unknown);
        }

        return false;
    }

    /// <summary>
    /// Deletes <c>PackageContents.xml</c> if it exists, classifying the failure. Deleting it
    /// before the tree is what stops Revit from loading the bundle even when a DLL is still open.
    /// The product file is deliberately left in place: it keeps the pending entry verifiable.
    /// </summary>
    /// <param name="manifestPath">Absolute manifest path.</param>
    /// <param name="deleteFile">Manifest deletion override (tests) or <c>null</c>.</param>
    /// <returns>Observed manifest state.</returns>
    private static ManifestRemovalState TryDisableManifest(string manifestPath, Action<string>? deleteFile)
    {
        PathState state = PathProbe.ObserveFile(manifestPath);
        if (state == PathState.Missing)
        {
            return ManifestRemovalState.Absent;
        }

        if (state == PathState.Unknown)
        {
            return ManifestRemovalState.Unknown;
        }

        try
        {
            if (deleteFile != null)
            {
                deleteFile(manifestPath);
            }
            else
            {
                File.Delete(manifestPath);
            }
        }
        catch (UnauthorizedAccessException)
        {
            return ManifestRemovalState.PermissionDenied;
        }
        catch (System.Security.SecurityException)
        {
            return ManifestRemovalState.PermissionDenied;
        }
        catch (IOException)
        {
            return ManifestRemovalState.Locked;
        }
        catch (Exception ex)
        {
            ConnectorLog.Write("WARN", $"Falha ao desativar o manifesto do bundle: {ex.GetType().Name}.");
            return ManifestRemovalState.Unknown;
        }

        PathState after = PathProbe.ObserveFile(manifestPath);
        if (after == PathState.Missing)
        {
            return ManifestRemovalState.Removed;
        }

        // Present after a returned delete, or unreadable: neither is proof of removal.
        return ManifestRemovalState.Unknown;
    }

    /// <summary>
    /// Validates the folder layout and product metadata. When
    /// <paramref name="keepUnverifiableMetadata"/> is set (replay), a missing or unreadable
    /// product file becomes <see cref="ManagedBundleState.Unknown"/> instead of
    /// <see cref="ManagedBundleState.NotManaged"/>, so a partial deletion does not erase the
    /// pending record.
    /// </summary>
    private static ManagedBundleState ProbeBundle(
        string bundleDir,
        string expectedSlug,
        IEnumerable<string>? allowedRoots,
        bool keepUnverifiableMetadata,
        out string fullBundle)
    {
        fullBundle = string.Empty;
        if (!ProductSlugs.IsValid(expectedSlug) ||
            string.Equals(expectedSlug, ConnectorConfig.ProductSlug, StringComparison.OrdinalIgnoreCase))
        {
            return ManagedBundleState.NotManaged;
        }

        BundleLocationState location = ValidateBundleLocation(bundleDir, allowedRoots, out fullBundle);
        if (location == BundleLocationState.Invalid)
        {
            return ManagedBundleState.NotManaged;
        }

        if (location == BundleLocationState.Unknown)
        {
            return ManagedBundleState.Unknown;
        }

        ProductMetadataState metadata = ReadProductMetadata(fullBundle, expectedSlug);
        if (metadata == ProductMetadataState.Match)
        {
            return ManagedBundleState.Managed;
        }

        if (metadata == ProductMetadataState.Unreadable)
        {
            return ManagedBundleState.Unknown;
        }

        if (metadata == ProductMetadataState.Missing && keepUnverifiableMetadata)
        {
            return ManagedBundleState.Unknown;
        }

        return ManagedBundleState.NotManaged;
    }

    private static BundleLocationState ValidateBundleLocation(
        string bundleDir,
        IEnumerable<string>? allowedRoots,
        out string fullBundle)
    {
        fullBundle = string.Empty;
        try
        {
            if (string.IsNullOrWhiteSpace(bundleDir))
            {
                return BundleLocationState.Invalid;
            }

            string full = PathProbe.NormalizeDirectory(bundleDir);
            string? folderName = Path.GetFileName(full);
            if (string.IsNullOrEmpty(folderName) ||
                !folderName!.EndsWith(".bundle", StringComparison.OrdinalIgnoreCase))
            {
                return BundleLocationState.Invalid;
            }

            PathState directoryState = PathProbe.ObserveDirectory(full);
            if (directoryState == PathState.Missing)
            {
                return BundleLocationState.Invalid;
            }

            if (directoryState == PathState.Unknown)
            {
                return BundleLocationState.Unknown;
            }

            if (PathProbe.IsReparsePoint(full))
            {
                return BundleLocationState.Invalid;
            }

            string? parent = Path.GetDirectoryName(full);
            if (parent == null || !IsUnderAnyRoot(parent, allowedRoots))
            {
                return BundleLocationState.Invalid;
            }

            fullBundle = full;
            return BundleLocationState.Valid;
        }
        catch (Exception ex)
        {
            ConnectorLog.Write("WARN", $"Bundle não pôde ser validado para desinstalação: {ex.GetType().Name}.");
            return BundleLocationState.Invalid;
        }
    }

    private static ProductMetadataState ReadProductMetadata(string fullBundle, string expectedSlug)
    {
        string productFile = Path.Combine(fullBundle, PluginInventory.ProductFileName);
        PathState fileState = PathProbe.ObserveFile(productFile);
        if (fileState == PathState.Missing)
        {
            return ProductMetadataState.Missing;
        }

        if (fileState == PathState.Unknown)
        {
            return ProductMetadataState.Unreadable;
        }

        try
        {
            var info = new FileInfo(productFile);
            if ((info.Attributes & FileAttributes.ReparsePoint) != 0 || info.Length > MaxProductFileBytes)
            {
                return ProductMetadataState.Mismatch;
            }

            string json = File.ReadAllText(productFile);
            if (!PluginInventory.TryParseProductFile(json, out string actualSlug, out _))
            {
                return ProductMetadataState.Mismatch;
            }

            return string.Equals(actualSlug, expectedSlug, StringComparison.OrdinalIgnoreCase)
                ? ProductMetadataState.Match
                : ProductMetadataState.Mismatch;
        }
        catch (UnauthorizedAccessException)
        {
            return ProductMetadataState.Unreadable;
        }
        catch (System.Security.SecurityException)
        {
            return ProductMetadataState.Unreadable;
        }
        catch (IOException)
        {
            return ProductMetadataState.Unreadable;
        }
        catch (Exception ex)
        {
            ConnectorLog.Write("WARN", $"Metadados do bundle não puderam ser lidos: {ex.GetType().Name}.");
            return ProductMetadataState.Mismatch;
        }
    }

    private static string? ReasonFromManifest(ManifestRemovalState state)
    {
        switch (state)
        {
            case ManifestRemovalState.PermissionDenied:
                return PendingUninstallReasons.Permission;
            case ManifestRemovalState.Locked:
                return PendingUninstallReasons.Locked;
            case ManifestRemovalState.Unknown:
                return PendingUninstallReasons.Unknown;
            default:
                return null;
        }
    }

    private static string PickReason(string? fromManifest, string fromDeletion)
    {
        if (fromManifest == PendingUninstallReasons.Permission || fromDeletion == PendingUninstallReasons.Permission)
        {
            return PendingUninstallReasons.Permission;
        }

        if (fromManifest == PendingUninstallReasons.Locked || fromDeletion == PendingUninstallReasons.Locked)
        {
            return PendingUninstallReasons.Locked;
        }

        return PendingUninstallReasons.Unknown;
    }

    private static int BumpAttempts(int attempts)
    {
        return attempts == int.MaxValue ? int.MaxValue : attempts + 1;
    }

    /// <summary>Whether <paramref name="parent"/> equals one of the normalized allowed roots.</summary>
    /// <param name="parent">Parent folder of a candidate bundle.</param>
    /// <param name="allowedRoots">Trusted folders.</param>
    /// <returns><c>true</c> for an exact case-insensitive match on a non-reparse root.</returns>
    private static bool IsUnderAnyRoot(string parent, IEnumerable<string>? allowedRoots)
    {
        if (allowedRoots == null)
        {
            return false;
        }

        string normalizedParent = PathProbe.NormalizeDirectory(parent);
        foreach (string root in allowedRoots)
        {
            if (string.IsNullOrWhiteSpace(root))
            {
                continue;
            }

            try
            {
                string normalizedRoot = PathProbe.NormalizeDirectory(root);
                if (string.Equals(normalizedParent, normalizedRoot, StringComparison.OrdinalIgnoreCase))
                {
                    return !PathProbe.IsReparsePoint(normalizedRoot);
                }
            }
            catch (Exception ex)
            {
                ConnectorLog.Write("WARN", $"Raiz de plugins inválida ignorada: {ex.GetType().Name}.");
            }
        }

        return false;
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

    /// <summary>Validation state of a bundle folder and its product metadata.</summary>
    internal enum ManagedBundleState
    {
        /// <summary>Validated as the requested product inside a trusted root.</summary>
        Managed,

        /// <summary>Positive conclusion: different product, invalid layout or unsafe reparse point.</summary>
        NotManaged,

        /// <summary>The folder or metadata could not be read now; keep pending instead of discarding.</summary>
        Unknown,
    }

    private enum BundleLocationState
    {
        Valid,
        Invalid,
        Unknown,
    }

    private enum ProductMetadataState
    {
        Match,
        Missing,
        Unreadable,
        Mismatch,
    }

    private enum ManifestRemovalState
    {
        Absent,
        Removed,
        PermissionDenied,
        Locked,
        Unknown,
    }
}
