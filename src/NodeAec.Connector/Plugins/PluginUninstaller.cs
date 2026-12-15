using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;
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
    /// the 1-click flow (or the recovery action) elevates to finish it.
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

    /// <summary>The target path or bundle metadata could not be validated (refused by guard).</summary>
    internal const string Rejected = "rejected";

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

        if (string.Equals(value, Rejected, StringComparison.OrdinalIgnoreCase))
        {
            return Rejected;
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
    /// <summary>Recovery button label when an armed cleanup did not survive or came from an earlier version.</summary>
    internal const string CompleteUninstallButtonLabel = "Concluir desinstalação";

    /// <summary>Manifest removed and the resident elevated helper is armed waiting for Revit to close.</summary>
    internal const string ArmedCleanup =
        "Desinstalando — feche o Revit para concluir. O plugin não será mais carregado.";

    /// <summary>Permission denied while the manifest may still make the plugin load.</summary>
    internal const string Permission =
        "A remoção precisa de permissão de administrador. Clique em \"Concluir desinstalação\" para finalizar.";

    /// <summary>Permission denied after the manifest was already removed (plugin disabled).</summary>
    internal const string PermissionDisabled =
        "O plugin não será mais carregado pelo Revit. A pasta restante precisa de permissão de administrador: clique em \"Concluir desinstalação\" para finalizar.";

    /// <summary>Files locked by Revit, manifest still present.</summary>
    internal const string Locked =
        "Feche o Revit para concluir a desinstalação. O plugin será removido na próxima abertura.";

    /// <summary>Files locked by Revit after the manifest was removed, when resident cleanup is not active.</summary>
    internal const string LockedDisabled =
        "O plugin não será mais carregado pelo Revit. A remoção automática não pôde ser concluída; clique em \"Concluir desinstalação\" para finalizar.";

    /// <summary>Locked residual in a per-user folder, where the helper is not offered.</summary>
    internal const string LockedDisabledWithoutElevation =
        "O plugin não será mais carregado pelo Revit. Feche o Revit para remover a pasta restante na próxima abertura.";

    /// <summary>Residual machine folder after the helper disabled the manifest without arming resident cleanup.</summary>
    internal const string MachineResidual =
        "O plugin não será mais carregado pelo Revit. A remoção automática não pôde ser concluída; clique em \"Concluir desinstalação\" para finalizar.";

    /// <summary>One copy was removed, but another copy/entry of the same product remains.</summary>
    internal const string CopyRemovedStillPending =
        "Uma cópia foi removida, mas ainda há outra cópia deste plugin instalada. Conclua a remoção pendente para finalizar.";

    /// <summary>One copy was removed, while UAC for another copy was cancelled and rolled back.</summary>
    internal const string PartialRemovalCancelled =
        "Uma cópia foi removida, mas a desinstalação de outra cópia foi cancelada. Clique em \"Desinstalar\" novamente se quiser remover a cópia restante.";

    /// <summary>One copy was removed, but the inventory could not prove no copy remains.</summary>
    internal const string CannotConfirmAllCopies =
        "Uma cópia foi removida, mas não foi possível confirmar que todas as cópias foram apagadas. Verifique o painel e tente novamente.";

    /// <summary>Unclassified failure; the recovery action is the remaining path.</summary>
    internal const string Unknown =
        "A remoção não foi concluída. Clique em \"Concluir desinstalação\" para tentar novamente.";

    /// <summary>Unclassified failure after the manifest was removed.</summary>
    internal const string UnknownDisabled =
        "O plugin não será mais carregado pelo Revit. A remoção automática não pôde ser concluída; clique em \"Concluir desinstalação\" para finalizar.";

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

    /// <summary>Path or bundle metadata was refused by the validation guard.</summary>
    internal const string Rejected =
        "A remoção automática foi recusada porque a pasta ou os metadados deste plugin não puderam ser validados.";

    /// <summary>Path or bundle metadata was refused after the manifest was already removed.</summary>
    internal const string RejectedDisabled =
        "O plugin não será mais carregado pelo Revit, mas a pasta restante não pôde ser validada para remoção automática.";

    /// <summary>OS Windows PowerShell helper is unavailable on this computer.</summary>
    internal const string HelperUnavailable =
        "O auxiliar de remoção com permissão de administrador (Windows PowerShell) não está disponível neste computador.";

    /// <summary>The elevated helper timed out during its initial phase and is still running in the background.</summary>
    internal const string InProgress =
        "A desinstalação ainda está em andamento em segundo plano. Aguarde a conclusão antes de tentar novamente.";

    /// <summary>The pending queue file could not be read; existing entries were preserved on disk.</summary>
    internal const string QueueReadFailed =
        "Não foi possível ler a fila de desinstalações pendentes. O arquivo existente foi preservado.";

    /// <summary>The OS could not start the elevated helper process.</summary>
    internal const string HelperLaunchFailed =
        "Não foi possível iniciar o auxiliar de desinstalação com permissão de administrador. Tente novamente; se o erro persistir, verifique o log do Connector ou entre em contato com o suporte.";

    /// <summary>The elevated helper finished or failed without a confirmed disk outcome.</summary>
    internal const string UnconfirmedOutcome =
        "Não foi possível confirmar o resultado da desinstalação. Verifique o painel e tente novamente.";

    /// <summary>
    /// Actionable pt-BR error message for an <see cref="ElevatedRemovalOutcome.Failed"/> result,
    /// distinguishing an OS process-launch failure (with optional Win32 error code) from an
    /// unconfirmed post-run disk check.
    /// </summary>
    /// <param name="result">Failed elevated removal result.</param>
    /// <returns>Display-ready pt-BR error message without paths or secrets.</returns>
    internal static string ForElevatedFailure(ElevatedRemovalResult? result)
    {
        if (result != null && result.BlockReason == ElevatedRemovalBlockReason.LaunchFailed)
        {
            if (result.LaunchErrorCode.HasValue)
            {
                return $"Não foi possível iniciar o auxiliar de desinstalação com permissão de administrador (código do Windows {result.LaunchErrorCode.Value}). Tente novamente; se o erro persistir, verifique o log do Connector ou entre em contato com o suporte.";
            }

            return HelperLaunchFailed;
        }

        return UnconfirmedOutcome;
    }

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
            .FirstOrDefault(value => value == PendingUninstallReasons.Rejected);
        reason ??= list.Select(entry => PendingUninstallReasons.Normalize(entry.Reason))
            .FirstOrDefault(value => value == PendingUninstallReasons.Unknown);
        reason ??= PendingUninstallReasons.Locked;
        return Describe(reason, disabled, elevationAvailable);
    }

    /// <summary>Message for a stored reason and the observed manifest state.</summary>
    /// <param name="reason">Permission, lock, rejected, unknown or a legacy <c>null</c>.</param>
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
            case PendingUninstallReasons.Rejected:
                return manifestRemoved ? RejectedDisabled : Rejected;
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

    /// <summary>OS process id of the resident elevated helper armed to finish cleanup when Revit exits, if any.</summary>
    [JsonPropertyName("armedHelperPid")]
    public int? ArmedHelperPid { get; set; }

    /// <summary>When the resident elevated helper was armed (UTC), if any.</summary>
    [JsonPropertyName("armedAtUtc")]
    public DateTimeOffset? ArmedAtUtc { get; set; }

    /// <summary>When the resident elevated helper's maximum lifetime expires (UTC), if any.</summary>
    [JsonPropertyName("armedExpiresAtUtc")]
    public DateTimeOffset? ArmedExpiresAtUtc { get; set; }
}

/// <summary>Result of reading <c>pending-uninstalls.json</c>, distinguishing absence from read/parse errors.</summary>
internal enum PendingUninstallLoadStatus
{
    /// <summary>The queue file does not exist (safe to treat as empty).</summary>
    Missing,

    /// <summary>The queue file was read and parsed cleanly.</summary>
    Loaded,

    /// <summary>The queue file could not be read or contained invalid JSON; callers must not overwrite it.</summary>
    Failed,
}

/// <summary>Per-entry outcome produced by <see cref="PluginUninstaller.ReplayPending"/> and reapplied under lock.</summary>
internal sealed class ReplayEntryOutcome
{
    private ReplayEntryOutcome(bool drop, PendingUninstallEntry? updated)
    {
        Drop = drop;
        Updated = updated;
    }

    /// <summary>Whether the entry should be removed from the queue (removed on disk or positively discarded).</summary>
    public bool Drop { get; }

    /// <summary>Updated entry to persist when <see cref="Drop"/> is <c>false</c>.</summary>
    public PendingUninstallEntry? Updated { get; }

    /// <summary>Drops the entry from the queue.</summary>
    public static ReplayEntryOutcome Dropped() => new(drop: true, updated: null);

    /// <summary>Keeps and updates the entry in the queue.</summary>
    public static ReplayEntryOutcome Keep(PendingUninstallEntry updated) => new(drop: false, updated: updated);
}

/// <summary>
/// Persists the bundles whose removal did not finish in
/// <c>%APPDATA%\NodeAec\pending-uninstalls.json</c>. Reads and writes never throw: absence is
/// distinguished from read/parse failures so a corrupt or unreadable file is never overwritten by
/// a later <see cref="Add"/>, <see cref="Update"/>, or <see cref="Reconcile"/>.
/// </summary>
internal static class PendingUninstallStore
{
    /// <summary>File name in the Connector base directory.</summary>
    internal const string FileName = "pending-uninstalls.json";

    /// <summary>Default maximum time to wait for another Connector process holding the queue lock file.</summary>
    private const int DefaultCrossProcessLockTimeoutMs = 5000;

    /// <summary>
    /// Optional per-async-flow override for the cross-process lock wait timeout (test seam).
    /// </summary>
    internal static readonly AsyncLocal<int?> CrossProcessLockTimeoutMsOverride = new();

    /// <summary>Indented JSON with fixed property names, readable by support without tooling.</summary>
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
    };

    /// <summary>
    /// Serializes every read-modify-write of the queue inside this process. Always acquired before
    /// the companion cross-process lock file so lock ordering is strictly consistent.
    /// </summary>
    internal static readonly object SyncRoot = new();

    /// <summary>
    /// Acquires an exclusive companion lock file (<c>.lock</c>) next to <paramref name="filePath"/>
    /// so concurrent Revit processes serialize read-modify-write transactions on the queue.
    /// Always called inside <see cref="SyncRoot"/>.
    /// <para>
    /// Fails closed (returns <c>false</c>) on lock contention timeout or I/O errors so callers never
    /// read or write without cross-process mutual exclusion. Falls back to <see cref="NoOpScope"/>
    /// only when the lock file cannot exist in a read-only directory (permission denied) or when
    /// the parent directory does not exist for a read-only call.
    /// </para>
    /// </summary>
    private static bool TryAcquireCrossProcessLock(
        string? filePath,
        bool createParentDirectory,
        out IDisposable? fileLock)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            fileLock = NoOpScope.Instance;
            return true;
        }

        string lockPath;
        try
        {
            string full = Path.GetFullPath(filePath!);
            string? dir = Path.GetDirectoryName(full);
            if (string.IsNullOrEmpty(dir))
            {
                fileLock = NoOpScope.Instance;
                return true;
            }

            if (!Directory.Exists(dir))
            {
                if (!createParentDirectory)
                {
                    fileLock = NoOpScope.Instance;
                    return true;
                }

                Directory.CreateDirectory(dir);
            }

            lockPath = full + ".lock";
        }
        catch (UnauthorizedAccessException)
        {
            fileLock = NoOpScope.Instance;
            return true;
        }
        catch (System.Security.SecurityException)
        {
            fileLock = NoOpScope.Instance;
            return true;
        }
        catch (Exception ex)
        {
            ConnectorLog.Write("WARN", $"Não foi possível preparar o bloqueio da fila de desinstalações pendentes: {ex.GetType().Name}.");
            fileLock = null;
            return false;
        }

        int timeoutMs = Math.Max(0, CrossProcessLockTimeoutMsOverride.Value ?? DefaultCrossProcessLockTimeoutMs);
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        int delayMs = 10;
        while (true)
        {
            try
            {
                fileLock = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                return true;
            }
            catch (IOException) when (DateTime.UtcNow < deadline)
            {
                Thread.Sleep(delayMs);
                delayMs = Math.Min(delayMs * 2, 50);
            }
            catch (IOException)
            {
                // Lock contention timed out (or another I/O error prevented exclusive access):
                // fail closed instead of proceeding without cross-process mutual exclusion.
                ConnectorLog.Write("WARN", "Tempo limite esgotado ao aguardar o bloqueio da fila de desinstalações pendentes.");
                fileLock = null;
                return false;
            }
            catch (UnauthorizedAccessException)
            {
                // Read-only directory where the lock file cannot be created: proceed under SyncRoot
                // so read-only calls can still inspect the queue and write calls report their own error.
                fileLock = NoOpScope.Instance;
                return true;
            }
            catch (System.Security.SecurityException)
            {
                fileLock = NoOpScope.Instance;
                return true;
            }
            catch (Exception ex)
            {
                ConnectorLog.Write("WARN", $"Erro inesperado ao adquirir o bloqueio da fila de desinstalações pendentes: {ex.GetType().Name}.");
                fileLock = null;
                return false;
            }
        }
    }

    private sealed class NoOpScope : IDisposable
    {
        internal static readonly NoOpScope Instance = new();
        public void Dispose() { }
    }

    /// <summary>The pending file in the Connector base directory.</summary>
    /// <returns>Absolute path; the file may not exist.</returns>
    internal static string DefaultFilePath() => Path.Combine(LeaseStorage.GetBaseDirectory(), FileName);

    /// <summary>
    /// Reads the pending entries while distinguishing a missing file from a read/parse error.
    /// Legacy entries without <see cref="PendingUninstallEntry.Reason"/> load with <c>null</c> and
    /// <see cref="PendingUninstallEntry.ManifestRemoved"/> <c>false</c>.
    /// </summary>
    /// <param name="filePath">Pending file path.</param>
    /// <param name="status">Whether the file was missing, loaded, or failed to read/parse.</param>
    /// <param name="entries">Entries loaded (empty on missing or failure).</param>
    /// <returns><c>true</c> when the queue state is known (missing or loaded); <c>false</c> on read/parse error.</returns>
    internal static bool TryLoad(
        string filePath,
        out PendingUninstallLoadStatus status,
        out IReadOnlyList<PendingUninstallEntry> entries)
    {
        lock (SyncRoot)
        {
            if (!TryAcquireCrossProcessLock(filePath, createParentDirectory: false, out IDisposable? fileLock))
            {
                status = PendingUninstallLoadStatus.Failed;
                entries = Array.Empty<PendingUninstallEntry>();
                return false;
            }

            using (fileLock)
            {
                return TryLoadUnlocked(filePath, out status, out entries);
            }
        }
    }

    /// <summary>
    /// Reads the pending entries. A missing file returns an empty list; a read/parse failure also
    /// returns an empty list here for compatibility, while write operations use <see cref="TryLoad"/>
    /// to avoid overwriting an unreadable or malformed file.
    /// </summary>
    /// <param name="filePath">Pending file path.</param>
    /// <returns>Entries that can be replayed; empty when there are none or when the file failed to load.</returns>
    internal static IReadOnlyList<PendingUninstallEntry> Load(string filePath)
    {
        TryLoad(filePath, out _, out var entries);
        return entries;
    }

    /// <summary>
    /// Drops pending entries whose folder is observed missing (removal already happened) and
    /// returns the remaining entries. The file is rewritten only when something was resolved.
    /// An inconclusive probe keeps the entry; a queue read failure leaves the file untouched.
    /// </summary>
    /// <param name="filePath">Pending file path.</param>
    /// <returns>Entries still worth showing.</returns>
    internal static IReadOnlyList<PendingUninstallEntry> Reconcile(string filePath)
    {
        return ReconcileWithStatus(filePath).Entries;
    }

    /// <summary>
    /// Drops pending entries whose folder is observed missing and reports whether the queue file
    /// could be read cleanly. Accepts an optional directory probe for deterministic unit tests.
    /// </summary>
    /// <param name="filePath">Pending file path.</param>
    /// <param name="observeDirectory">Optional probe override (defaults to <see cref="PathProbe.ObserveDirectory"/>).</param>
    /// <returns>Remaining entries and whether the queue file was read without error.</returns>
    internal static (IReadOnlyList<PendingUninstallEntry> Entries, bool LoadedCleanly) ReconcileWithStatus(
        string filePath,
        Func<string, PathState>? observeDirectory = null)
    {
        Func<string, PathState> probe = observeDirectory ?? PathProbe.ObserveDirectory;
        lock (SyncRoot)
        {
            if (!TryAcquireCrossProcessLock(filePath, createParentDirectory: false, out IDisposable? fileLock))
            {
                return (Array.Empty<PendingUninstallEntry>(), false);
            }

            using (fileLock)
            {
                if (!TryLoadUnlocked(filePath, out PendingUninstallLoadStatus status, out var entries))
                {
                    return (Array.Empty<PendingUninstallEntry>(), false);
                }

                if (status == PendingUninstallLoadStatus.Missing || entries.Count == 0)
                {
                    return (entries, true);
                }

                var kept = new List<PendingUninstallEntry>(entries.Count);
                foreach (var entry in entries)
                {
                    if (probe(entry.BundlePath) == PathState.Missing)
                    {
                        ConnectorLog.Write("INFO", $"Desinstalação pendente resolvida (pasta ausente): {SafeName(entry.BundlePath)}.");
                        continue;
                    }

                    kept.Add(entry);
                }

                if (kept.Count != entries.Count && !SaveUnlocked(filePath, kept))
                {
                    ConnectorLog.Write("ERROR", "Não foi possível atualizar o arquivo de desinstalações pendentes.");
                }

                return (kept, true);
            }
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
            if (!TryAcquireCrossProcessLock(filePath, createParentDirectory: true, out IDisposable? fileLock))
            {
                return false;
            }

            using (fileLock)
            {
                return SaveUnlocked(filePath, entries);
            }
        }
    }

    /// <summary>
    /// Merges <paramref name="entries"/> with the pending file, deduplicating by
    /// (<see cref="PendingUninstallEntry.Slug"/>, <see cref="PendingUninstallEntry.BundlePath"/>)
    /// case-insensitively and saving atomically. If the existing file cannot be read or parsed,
    /// returns <c>false</c> without overwriting it so existing pending entries are preserved.
    /// </summary>
    /// <param name="filePath">Pending file path.</param>
    /// <param name="entries">New entries to append.</param>
    /// <returns><c>false</c> when the existing file could not be read or the write failed.</returns>
    internal static bool Add(string filePath, IEnumerable<PendingUninstallEntry> entries)
    {
        lock (SyncRoot)
        {
            if (!TryAcquireCrossProcessLock(filePath, createParentDirectory: true, out IDisposable? fileLock))
            {
                return false;
            }

            using (fileLock)
            {
                if (entries == null)
                {
                    return false;
                }

                if (!TryLoadUnlocked(filePath, out _, out var existingEntries))
                {
                    ConnectorLog.Write("ERROR", "Fila de desinstalações pendentes ilegível; novas entradas não sobrescreverão o arquivo existente.");
                    return false;
                }

                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var merged = new List<PendingUninstallEntry>();

                foreach (var existing in existingEntries)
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
                    // counter but adopts the freshest reason/manifest/armed observation.
                    var current = merged.FirstOrDefault(existing =>
                        string.Equals(Key(existing), key, StringComparison.OrdinalIgnoreCase));
                    if (current != null)
                    {
                        current.Reason = entry.Reason ?? current.Reason;
                        current.ManifestRemoved = current.ManifestRemoved || entry.ManifestRemoved;
                        if (entry.ArmedHelperPid.HasValue)
                        {
                            current.ArmedHelperPid = entry.ArmedHelperPid;
                            current.ArmedAtUtc = entry.ArmedAtUtc;
                            current.ArmedExpiresAtUtc = entry.ArmedExpiresAtUtc;
                        }
                    }
                }

                return SaveUnlocked(filePath, merged);
            }
        }
    }

    /// <summary>Removes one exact (slug, bundle path) entry and saves the rest.</summary>
    /// <param name="filePath">Pending file path.</param>
    /// <param name="slug">Product slug.</param>
    /// <param name="bundlePath">Bundle folder.</param>
    /// <returns><c>true</c> when the file matches the filtered list; <c>false</c> when reading or writing failed.</returns>
    internal static bool Remove(string filePath, string slug, string bundlePath)
    {
        lock (SyncRoot)
        {
            if (!TryAcquireCrossProcessLock(filePath, createParentDirectory: false, out IDisposable? fileLock))
            {
                return false;
            }

            using (fileLock)
            {
                if (!TryLoadUnlocked(filePath, out _, out var entries))
                {
                    return false;
                }

                var kept = entries
                    .Where(entry => !string.Equals(entry.Slug, slug, StringComparison.OrdinalIgnoreCase) ||
                                    !string.Equals(entry.BundlePath, bundlePath, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                return kept.Count == entries.Count || SaveUnlocked(filePath, kept);
            }
        }
    }

    /// <summary>
    /// Replaces one exact entry (same slug and bundle path) with an updated reason/manifest state,
    /// serialized across processes. Never reintroduces an entry that was already removed by another
    /// instance unless <paramref name="addIfMissing"/> is <c>true</c> and the bundle folder is not
    /// observed missing. Returns <c>false</c> when reading or writing fails.
    /// </summary>
    /// <param name="filePath">Pending file path.</param>
    /// <param name="updated">Entry to persist.</param>
    /// <param name="addIfMissing">Whether to insert the entry if absent and its folder still exists.</param>
    /// <returns><c>true</c> when the file matches the updated queue.</returns>
    internal static bool Update(string filePath, PendingUninstallEntry updated, bool addIfMissing = false)
    {
        lock (SyncRoot)
        {
            if (!TryAcquireCrossProcessLock(filePath, createParentDirectory: addIfMissing, out IDisposable? fileLock))
            {
                return false;
            }

            using (fileLock)
            {
                if (updated == null)
                {
                    return false;
                }

                if (!TryLoadUnlocked(filePath, out _, out var existingEntries))
                {
                    return false;
                }

                var entries = existingEntries.ToList();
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
                    if (!addIfMissing || PathProbe.ObserveDirectory(updated.BundlePath) == PathState.Missing)
                    {
                        return true;
                    }

                    entries.Add(updated);
                }

                return SaveUnlocked(filePath, entries);
            }
        }
    }

    /// <summary>
    /// Reapplies replay outcomes onto a fresh read of the queue file under both in-process and
    /// cross-process locks, so entries added concurrently by another Revit instance are preserved.
    /// </summary>
    /// <param name="filePath">Pending file path.</param>
    /// <param name="outcomes">Outcomes keyed by <see cref="Key(PendingUninstallEntry)"/>.</param>
    /// <param name="remainingCount">Number of entries written back to disk.</param>
    /// <returns><c>true</c> when the merged queue was persisted cleanly.</returns>
    internal static bool ApplyReplayResults(
        string filePath,
        IReadOnlyDictionary<string, ReplayEntryOutcome> outcomes,
        out int remainingCount)
    {
        remainingCount = 0;
        lock (SyncRoot)
        {
            if (!TryAcquireCrossProcessLock(filePath, createParentDirectory: false, out IDisposable? fileLock))
            {
                return false;
            }

            using (fileLock)
            {
                if (!TryLoadUnlocked(filePath, out PendingUninstallLoadStatus status, out var currentEntries))
                {
                    return false;
                }

                if (status == PendingUninstallLoadStatus.Missing && currentEntries.Count == 0)
                {
                    return true;
                }

                var merged = new List<PendingUninstallEntry>(currentEntries.Count);
                foreach (var current in currentEntries)
                {
                    string key = Key(current);
                    if (!outcomes.TryGetValue(key, out var outcome))
                    {
                        // Added by another process while this replay was walking bundles: keep it.
                        merged.Add(current);
                        continue;
                    }

                    if (outcome.Drop)
                    {
                        continue;
                    }

                    if (outcome.Updated != null)
                    {
                        merged.Add(outcome.Updated);
                    }
                    else
                    {
                        merged.Add(current);
                    }
                }

                remainingCount = merged.Count;
                return SaveUnlocked(filePath, merged);
            }
        }
    }

    /// <summary>Identity of a pending entry: slug and bundle path compared case-insensitively.</summary>
    /// <param name="entry">Entry to identify.</param>
    /// <returns>The deduplication key.</returns>
    internal static string Key(PendingUninstallEntry entry) => entry.Slug + "\u0000" + entry.BundlePath;

    private static bool TryLoadUnlocked(
        string filePath,
        out PendingUninstallLoadStatus status,
        out IReadOnlyList<PendingUninstallEntry> entries)
    {
        entries = Array.Empty<PendingUninstallEntry>();
        if (string.IsNullOrWhiteSpace(filePath))
        {
            status = PendingUninstallLoadStatus.Missing;
            return true;
        }

        PathState fileState = PathProbe.ObserveFile(filePath);
        if (fileState == PathState.Missing)
        {
            status = PendingUninstallLoadStatus.Missing;
            return true;
        }

        if (fileState == PathState.Unknown)
        {
            ConnectorLog.Write("WARN", "Não foi possível verificar o arquivo de desinstalações pendentes (acesso negado ou erro de E/S).");
            status = PendingUninstallLoadStatus.Failed;
            return false;
        }

        try
        {
            string json = File.ReadAllText(filePath);
            var parsed = JsonSerializer.Deserialize<List<PendingUninstallEntry>>(json, JsonOptions);
            if (parsed == null)
            {
                ConnectorLog.Write("WARN", "Arquivo de desinstalações pendentes contém JSON nulo ou inválido.");
                status = PendingUninstallLoadStatus.Failed;
                return false;
            }

            var loaded = new List<PendingUninstallEntry>(parsed.Count);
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
                loaded.Add(entry);
            }

            status = PendingUninstallLoadStatus.Loaded;
            entries = loaded;
            return true;
        }
        catch (Exception ex)
        {
            ConnectorLog.Write("WARN", $"Não foi possível ler as desinstalações pendentes: {ex.GetType().Name}.");
            status = PendingUninstallLoadStatus.Failed;
            return false;
        }
    }

    private static bool SaveUnlocked(string filePath, IReadOnlyList<PendingUninstallEntry> entries)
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
/// cause and never silently discarded. No WPF, Revit, network or elevation: the elevated
/// 1-click and recovery flows live in <see cref="OneClickUninstallWorkflow"/> and call <see cref="ElevatedBundleRemover"/>.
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
            bool hasMachineCandidate = pending.Any(entry =>
                ElevatedBundleRemover.CanElevate(entry, ElevatedBundleRemover.MachineRoot()));
            bool helperAvailable = ElevatedBundleRemover.PowerShellPathResolver() != null;
            bool canElevate = hasMachineCandidate && helperAvailable;
            string message = hasMachineCandidate && !helperAvailable
                ? PendingUninstallMessages.HelperUnavailable
                : anyPermission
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
        return ReplayPendingCore(roots, pendingFilePath, deleteDirectory, deleteFile);
    }

    private static (int Removed, int StillPending, int Discarded) ReplayPendingCore(
        IEnumerable<string> roots,
        string pendingFilePath,
        Action<string>? deleteDirectory,
        Action<string>? deleteFile)
    {
        int removed = 0;
        int discarded = 0;
        int keptFromSnapshot = 0;
        var outcomes = new Dictionary<string, ReplayEntryOutcome>(StringComparer.OrdinalIgnoreCase);

        try
        {
            if (!PendingUninstallStore.TryLoad(pendingFilePath, out PendingUninstallLoadStatus loadStatus, out var entries))
            {
                ConnectorLog.Write("WARN", "Reprocessamento de desinstalações pendentes adiado: não foi possível ler a fila.");
                return (0, 0, 0);
            }

            if (loadStatus == PendingUninstallLoadStatus.Missing || entries.Count == 0)
            {
                return (0, 0, 0);
            }

            Action<string> delete = deleteDirectory ?? DeleteBundleDirectory;
            var rootList = roots == null ? new List<string>() : new List<string>(roots);

            // Walk and delete bundles WITHOUT holding the queue lock so another Revit instance or
            // manual uninstall can record new entries; results are reapplied onto a fresh read below.
            foreach (var entry in entries)
            {
                string key = PendingUninstallStore.Key(entry);
                try
                {
                    if (PathProbe.ObserveDirectory(entry.BundlePath) == PathState.Missing)
                    {
                        discarded++;
                        outcomes[key] = ReplayEntryOutcome.Dropped();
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
                        outcomes[key] = ReplayEntryOutcome.Dropped();
                        continue;
                    }

                    if (state == ManagedBundleState.InvalidMetadata)
                    {
                        // Malformed or oversized metadata is kept with an explicit refusal reason
                        // instead of being silently dropped, so the panel shows why automatic removal stopped.
                        entry.Attempts = BumpAttempts(entry.Attempts);
                        entry.Reason = PendingUninstallReasons.Rejected;
                        entry.ManifestRemoved = entry.ManifestRemoved ||
                            PathProbe.ObserveFile(Path.Combine(entry.BundlePath, ManifestFileName)) == PathState.Missing;
                        keptFromSnapshot++;
                        outcomes[key] = ReplayEntryOutcome.Keep(entry);
                        ConnectorLog.Write(
                            "WARN",
                            $"Remoção pendente mantida como recusada para {SafeName(entry.BundlePath)} (tentativa {entry.Attempts}): metadados inválidos.");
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
                        keptFromSnapshot++;
                        outcomes[key] = ReplayEntryOutcome.Keep(entry);
                        ConnectorLog.Write(
                            "WARN",
                            $"Remoção pendente mantida para {SafeName(entry.BundlePath)} (tentativa {entry.Attempts}): dados do bundle indisponíveis.");
                        continue;
                    }

                    if (TryRemoveBundle(entry.BundlePath, delete, deleteFile, out string reason, out bool manifestRemoved))
                    {
                        removed++;
                        outcomes[key] = ReplayEntryOutcome.Dropped();
                        ConnectorLog.Write("INFO", $"Remoção pendente concluída: {SafeName(entry.BundlePath)}.");
                        continue;
                    }

                    // Every failed replay is a diagnostic event only: the entry is never dropped
                    // because of the counter (an ACL denial does not heal by itself). Clear any
                    // stale armed metadata when the resident helper is no longer alive.
                    entry.Attempts = BumpAttempts(entry.Attempts);
                    entry.Reason = reason;
                    entry.ManifestRemoved = entry.ManifestRemoved || manifestRemoved;
                    if (entry.ArmedHelperPid.HasValue &&
                        !PendingElevationSelector.IsArmedCleanupAlive(entry, DateTimeOffset.UtcNow))
                    {
                        entry.ArmedHelperPid = null;
                        entry.ArmedAtUtc = null;
                        entry.ArmedExpiresAtUtc = null;
                    }
                    keptFromSnapshot++;
                    outcomes[key] = ReplayEntryOutcome.Keep(entry);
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
                    keptFromSnapshot++;
                    outcomes[key] = ReplayEntryOutcome.Keep(entry);
                    ConnectorLog.Write(
                        "WARN",
                        $"Remoção pendente mantida para {SafeName(entry.BundlePath)} (tentativa {entry.Attempts}): {ex.GetType().Name}.");
                }
            }

            if (!PendingUninstallStore.ApplyReplayResults(pendingFilePath, outcomes, out int remainingCount))
            {
                // The previous file is still on disk (atomic write), so the entries are retried
                // on the next start rather than lost.
                ConnectorLog.Write("ERROR", "Não foi possível atualizar o arquivo de desinstalações pendentes.");
                return (removed, keptFromSnapshot, discarded);
            }

            return (removed, remainingCount, discarded);
        }
        catch (Exception ex)
        {
            // An unexpected failure outside the per-entry guard leaves the file untouched, so
            // the entries not processed yet are retried on the next start.
            ConnectorLog.Write("WARN", $"Reprocessamento de desinstalações pendentes interrompido: {ex.GetType().Name}.");
            return (removed, keptFromSnapshot, discarded);
        }
    }

    /// <summary>
    /// Default recursive deletion: on Windows, holds native <c>CreateFileW</c> handles with
    /// <c>FILE_FLAG_OPEN_REPARSE_POINT</c> and <c>FILE_SHARE_READ</c> throughout traversal and
    /// deletes each directory/file/link by handle (<c>SetFileInformationByHandle</c>); on non-Windows
    /// hosts, walks bottom-up without following reparse points, deletes <c>NodeAec.product.json</c>
    /// last, and only restores it into a verified non-reparse bundle via <see cref="FileMode.CreateNew"/>.
    /// </summary>
    /// <param name="bundleDir">Bundle folder to delete.</param>
    private static void DeleteBundleDirectory(string bundleDir)
    {
        if (PathProbe.ObserveDirectory(bundleDir) != PathState.Present)
        {
            return;
        }

        if (Environment.OSVersion.Platform == PlatformID.Win32NT)
        {
            DeleteBundleDirectoryNative(bundleDir);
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
            TryRestoreProductFile(bundleDir, productFile, productJson);
            throw;
        }
    }

    /// <summary>
    /// Windows native handle-bound bundle deletion: keeps the bundle directory handle and the
    /// <c>NodeAec.product.json</c> handle open with <c>FILE_SHARE_READ</c> so neither can be
    /// swapped during traversal, and deletes every entry by handle via <c>FileDispositionInfo</c>.
    /// </summary>
    private static void DeleteBundleDirectoryNative(string bundleDir)
    {
        using SafeFileHandle bundleHandle = NativeFileOps.OpenGuard(
            bundleDir,
            isDirectory: true,
            NativeFileOps.GenericRead | NativeFileOps.DeleteAccess);
        uint bundleAttrs = NativeFileOps.GetAttributes(bundleHandle);
        if ((bundleAttrs & NativeFileOps.FileAttributeReparsePoint) != 0 ||
            (bundleAttrs & NativeFileOps.FileAttributeDirectory) == 0)
        {
            return;
        }

        string productFile = Path.Combine(bundleDir, PluginInventory.ProductFileName);
        SafeFileHandle? productHandle = NativeFileOps.TryOpenExistingGuard(
            productFile,
            isDirectory: false,
            NativeFileOps.GenericRead | NativeFileOps.DeleteAccess);
        if (productHandle == null)
        {
            // Marker disappeared after validation: leave payload intact for a verified retry.
            return;
        }

        using (productHandle)
        {
            uint productAttrs = NativeFileOps.GetAttributes(productHandle);
            if ((productAttrs & (NativeFileOps.FileAttributeReparsePoint | NativeFileOps.FileAttributeDirectory)) != 0)
            {
                return;
            }

            foreach (string entry in Directory.GetFileSystemEntries(bundleDir))
            {
                if (string.Equals(entry, productFile, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                DeleteEntryNative(entry);
            }

            NativeFileOps.DeleteByHandle(productHandle);
        }

        NativeFileOps.DeleteByHandle(bundleHandle);
    }

    private static void DeleteEntryNative(string entry)
    {
        SafeFileHandle? handle = NativeFileOps.TryOpenExistingGuard(
            entry,
            isDirectory: true,
            NativeFileOps.FileReadAttributes | NativeFileOps.DeleteAccess);
        if (handle == null)
        {
            return;
        }

        using (handle)
        {
            uint attrs = NativeFileOps.GetAttributes(handle);
            if ((attrs & NativeFileOps.FileAttributeReparsePoint) != 0)
            {
                NativeFileOps.DeleteByHandle(handle);
                return;
            }

            if ((attrs & NativeFileOps.FileAttributeDirectory) != 0)
            {
                foreach (string child in Directory.GetFileSystemEntries(entry))
                {
                    DeleteEntryNative(child);
                }
            }

            NativeFileOps.DeleteByHandle(handle);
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

    /// <summary>
    /// Restores <c>NodeAec.product.json</c> only when the bundle folder is still a real directory
    /// (not a reparse point) and the marker does not already exist (<see cref="FileMode.CreateNew"/>),
    /// so a concurrent substitute file or link is never overwritten.
    /// </summary>
    internal static bool TryRestoreProductFile(string bundleDir, string path, string content)
    {
        try
        {
            if (PathProbe.ObserveDirectory(bundleDir) != PathState.Present ||
                PathProbe.IsReparsePoint(bundleDir))
            {
                return false;
            }

            using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            byte[] bytes = Encoding.UTF8.GetBytes(content);
            stream.Write(bytes, 0, bytes.Length);
            return true;
        }
        catch
        {
            // Best-effort: the ACL may deny the restore or a file already exists.
            return false;
        }
    }

    private static class NativeFileOps
    {
        internal const uint GenericRead = 0x80000000;
        internal const uint DeleteAccess = 0x00010000;
        internal const uint FileReadAttributes = 0x00000080;
        internal const uint FileShareRead = 0x00000001;
        internal const uint OpenExisting = 3;
        internal const uint FileFlagBackupSemantics = 0x02000000;
        internal const uint FileFlagOpenReparsePoint = 0x00200000;
        internal const uint FileAttributeDirectory = 0x00000010;
        internal const uint FileAttributeReparsePoint = 0x00000400;
        private const uint FileDispositionInfoClass = 4;
        private const int ErrorFileNotFound = 2;
        private const int ErrorPathNotFound = 3;
        private const int ErrorAccessDenied = 5;

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern SafeFileHandle CreateFileW(
            string lpFileName,
            uint dwDesiredAccess,
            uint dwShareMode,
            IntPtr lpSecurityAttributes,
            uint dwCreationDisposition,
            uint dwFlagsAndAttributes,
            IntPtr hTemplateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetFileInformationByHandle(
            SafeFileHandle hFile,
            byte[] lpFileInformation);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetFileInformationByHandle(
            SafeFileHandle hFile,
            uint fileInformationClass,
            byte[] lpFileInformation,
            uint dwBufferSize);

        internal static SafeFileHandle OpenGuard(string path, bool isDirectory, uint access)
        {
            uint flags = FileFlagOpenReparsePoint | (isDirectory ? FileFlagBackupSemantics : 0);
            SafeFileHandle handle = CreateFileW(path, access, FileShareRead, IntPtr.Zero, OpenExisting, flags, IntPtr.Zero);
            if (handle.IsInvalid)
            {
                int error = Marshal.GetLastWin32Error();
                handle.Dispose();
                ThrowForWin32(error);
            }

            return handle;
        }

        internal static SafeFileHandle? TryOpenExistingGuard(string path, bool isDirectory, uint access)
        {
            uint flags = FileFlagOpenReparsePoint | (isDirectory ? FileFlagBackupSemantics : 0);
            SafeFileHandle handle = CreateFileW(path, access, FileShareRead, IntPtr.Zero, OpenExisting, flags, IntPtr.Zero);
            if (handle.IsInvalid)
            {
                int error = Marshal.GetLastWin32Error();
                handle.Dispose();
                if (error == ErrorFileNotFound || error == ErrorPathNotFound)
                {
                    return null;
                }

                ThrowForWin32(error);
            }

            return handle;
        }

        internal static uint GetAttributes(SafeFileHandle handle)
        {
            byte[] info = new byte[52];
            if (!GetFileInformationByHandle(handle, info))
            {
                ThrowForWin32(Marshal.GetLastWin32Error());
            }

            return BitConverter.ToUInt32(info, 0);
        }

        internal static void DeleteByHandle(SafeFileHandle handle)
        {
            byte[] disposition = { 1 };
            if (!SetFileInformationByHandle(handle, FileDispositionInfoClass, disposition, 1))
            {
                ThrowForWin32(Marshal.GetLastWin32Error());
            }
        }

        private static void ThrowForWin32(int error)
        {
            if (error == ErrorAccessDenied)
            {
                throw new UnauthorizedAccessException($"Win32 error {error}");
            }

            throw new IOException($"Win32 error {error}", unchecked((int)(0x80070000 | (uint)error)));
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

        if (metadata == ProductMetadataState.Malformed && keepUnverifiableMetadata)
        {
            return ManagedBundleState.InvalidMetadata;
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
                return ProductMetadataState.Malformed;
            }

            string json = File.ReadAllText(productFile);
            if (!PluginInventory.TryParseProductFile(json, out string actualSlug, out _))
            {
                return ProductMetadataState.Malformed;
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

        /// <summary>The product metadata file exists but is malformed, oversized, or a reparse point.</summary>
        InvalidMetadata,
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
        Malformed,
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

/// <summary>Evaluation of one pending bundle copy for the recovery or armed state (F4/F9).</summary>
internal sealed class PendingCopyEvaluation
{
    /// <summary>Creates a per-copy evaluation.</summary>
    /// <param name="entry">Pending queue entry.</param>
    /// <param name="displayName">Safe folder basename shown in UI (never an absolute path).</param>
    /// <param name="canElevate">Whether the recovery elevated action should be offered for this copy.</param>
    /// <param name="isRefused">Whether this copy is refused because of missing/invalid identity or scope.</param>
    /// <param name="statusMessage">Display-ready pt-BR reason or instruction for this copy.</param>
    /// <param name="isArmed">Whether a resident elevated helper is currently alive and waiting for Revit to exit.</param>
    public PendingCopyEvaluation(
        PendingUninstallEntry entry,
        string displayName,
        bool canElevate,
        bool isRefused,
        string statusMessage,
        bool isArmed = false)
    {
        Entry = entry;
        DisplayName = displayName;
        CanElevate = canElevate;
        IsRefused = isRefused;
        StatusMessage = statusMessage;
        IsArmed = isArmed;
    }

    /// <summary>Pending queue entry.</summary>
    public PendingUninstallEntry Entry { get; }

    /// <summary>Safe folder basename (e.g. <c>Sample.bundle</c>).</summary>
    public string DisplayName { get; }

    /// <summary>Whether the recovery elevated action is currently offered for this copy.</summary>
    public bool CanElevate { get; }

    /// <summary>Whether this copy was refused by the path/identity guard.</summary>
    public bool IsRefused { get; }

    /// <summary>Whether a live resident elevated helper is armed to finish deleting this copy when Revit exits.</summary>
    public bool IsArmed { get; }

    /// <summary>Display-ready pt-BR reason or next action for this copy.</summary>
    public string StatusMessage { get; }
}

/// <summary>
/// Evaluates every pending copy of a product independently so one unrecoverable or refused copy
/// never blocks the recovery action on another valid copy of the same product (F4/F9). Also
/// distinguishes a live resident armed cleanup (no recovery button needed) from a dead, expired,
/// or legacy pending entry (single recovery button offered).
/// </summary>
internal static class PendingElevationSelector
{
    /// <summary>
    /// Evaluates each pending entry against <paramref name="machineRoot"/>, helper availability,
    /// and resident-helper liveness.
    /// </summary>
    /// <param name="entries">Pending entries for one product.</param>
    /// <param name="machineRoot">Fixed machine <c>ApplicationPlugins</c> root.</param>
    /// <param name="helperAvailable">Whether the Windows PowerShell helper is available.</param>
    /// <param name="now">Optional current UTC time (deterministic seam for tests).</param>
    /// <param name="isProcessAlive">Optional OS process liveness probe (deterministic seam for tests).</param>
    /// <returns>One evaluation per non-null entry, in input order.</returns>
    internal static IReadOnlyList<PendingCopyEvaluation> Evaluate(
        IEnumerable<PendingUninstallEntry>? entries,
        string machineRoot,
        bool helperAvailable,
        DateTimeOffset? now = null,
        Func<int, DateTimeOffset?, bool>? isProcessAlive = null)
    {
        var result = new List<PendingCopyEvaluation>();
        if (entries == null)
        {
            return result;
        }

        DateTimeOffset currentUtc = now ?? DateTimeOffset.UtcNow;
        foreach (var entry in entries)
        {
            if (entry == null)
            {
                continue;
            }

            string displayName = SafeFolderName(entry.BundlePath);
            string? normalizedReason = PendingUninstallReasons.Normalize(entry.Reason);
            bool pathEligible = ElevatedBundleRemover.CanElevate(entry, machineRoot);

            if (!pathEligible)
            {
                result.Add(new PendingCopyEvaluation(
                    entry,
                    displayName,
                    canElevate: false,
                    isRefused: normalizedReason == PendingUninstallReasons.Rejected,
                    statusMessage: PendingUninstallMessages.Describe(entry.Reason, entry.ManifestRemoved, elevationAvailable: false),
                    isArmed: false));
                continue;
            }

            if (normalizedReason == PendingUninstallReasons.Rejected ||
                HasUnrecoverableIdentity(entry, machineRoot))
            {
                result.Add(new PendingCopyEvaluation(
                    entry,
                    displayName,
                    canElevate: false,
                    isRefused: true,
                    statusMessage: PendingUninstallMessages.Describe(PendingUninstallReasons.Rejected, entry.ManifestRemoved, elevationAvailable: false),
                    isArmed: false));
                continue;
            }

            if (IsArmedCleanupAlive(entry, currentUtc, isProcessAlive))
            {
                result.Add(new PendingCopyEvaluation(
                    entry,
                    displayName,
                    canElevate: false,
                    isRefused: false,
                    statusMessage: PendingUninstallMessages.ArmedCleanup,
                    isArmed: true));
                continue;
            }

            if (!helperAvailable)
            {
                result.Add(new PendingCopyEvaluation(
                    entry,
                    displayName,
                    canElevate: false,
                    isRefused: false,
                    statusMessage: PendingUninstallMessages.HelperUnavailable,
                    isArmed: false));
                continue;
            }

            result.Add(new PendingCopyEvaluation(
                entry,
                displayName,
                canElevate: true,
                isRefused: false,
                statusMessage: PendingUninstallMessages.Describe(entry.Reason, entry.ManifestRemoved, elevationAvailable: true),
                isArmed: false));
        }

        return result;
    }

    /// <summary>
    /// Whether a pending entry currently has a live, non-expired resident elevated helper armed
    /// to delete the bundle folder as soon as Revit exits.
    /// </summary>
    /// <param name="entry">Pending queue entry.</param>
    /// <param name="now">Current UTC time.</param>
    /// <param name="isProcessAlive">Optional process liveness probe (defaults to OS PowerShell check).</param>
    /// <returns><c>true</c> only when the manifest is removed, the armed window has not expired, and the helper process is alive.</returns>
    internal static bool IsArmedCleanupAlive(
        PendingUninstallEntry? entry,
        DateTimeOffset now,
        Func<int, DateTimeOffset?, bool>? isProcessAlive = null)
    {
        if (entry == null ||
            !entry.ManifestRemoved ||
            !entry.ArmedHelperPid.HasValue ||
            entry.ArmedHelperPid.Value <= 0 ||
            !entry.ArmedExpiresAtUtc.HasValue ||
            now >= entry.ArmedExpiresAtUtc.Value)
        {
            return false;
        }

        Func<int, DateTimeOffset?, bool> probe = isProcessAlive ?? IsPowerShellProcessAlive;
        try
        {
            return probe(entry.ArmedHelperPid.Value, entry.ArmedAtUtc);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Snapshot of an OS process inspection used to determine whether a resident elevated PowerShell
    /// helper is still alive without false negatives across elevation/admin-account boundaries.
    /// </summary>
    internal readonly struct ProcessInspectionResult
    {
        private ProcessInspectionResult(
            bool exists,
            bool hasExited,
            bool accessDenied,
            string? processName,
            DateTimeOffset? startTimeUtc,
            bool startTimeAccessDenied)
        {
            Exists = exists;
            HasExited = hasExited;
            AccessDenied = accessDenied;
            ProcessName = processName;
            StartTimeUtc = startTimeUtc;
            StartTimeAccessDenied = startTimeAccessDenied;
        }

        /// <summary>Whether the PID exists in the OS process table.</summary>
        public bool Exists { get; }

        /// <summary>Whether the process was positively observed as exited.</summary>
        public bool HasExited { get; }

        /// <summary>Whether the PID exists but access was denied across an elevation/user boundary.</summary>
        public bool AccessDenied { get; }

        /// <summary>Observed process name when accessible.</summary>
        public string? ProcessName { get; }

        /// <summary>Observed UTC process start time when accessible.</summary>
        public DateTimeOffset? StartTimeUtc { get; }

        /// <summary>Whether reading <see cref="Process.StartTime"/> threw Access Denied.</summary>
        public bool StartTimeAccessDenied { get; }

        /// <summary>Process does not exist or has already exited.</summary>
        public static ProcessInspectionResult NotFound() =>
            new ProcessInspectionResult(exists: false, hasExited: true, accessDenied: false, null, null, false);

        /// <summary>PID exists in the OS process table but querying it was denied (elevated/other admin account).</summary>
        public static ProcessInspectionResult FromAccessDenied() =>
            new ProcessInspectionResult(exists: true, hasExited: false, accessDenied: true, null, null, true);

        /// <summary>Process is running with an observable name and optional start time.</summary>
        public static ProcessInspectionResult Running(
            string processName,
            DateTimeOffset? startTimeUtc,
            bool startTimeAccessDenied = false) =>
            new ProcessInspectionResult(exists: true, hasExited: false, accessDenied: false, processName, startTimeUtc, startTimeAccessDenied);
    }

    /// <summary>
    /// Evaluates a <see cref="ProcessInspectionResult"/> against <paramref name="armedAtUtc"/>.
    /// Rejects missing/exited processes, non-PowerShell recycled PIDs, and PowerShell processes
    /// started more than 5 minutes away from <paramref name="armedAtUtc"/>. Degrades safely to
    /// <c>true</c> (avoiding a duplicate UAC) when the PID exists in the OS table but access is
    /// denied across an elevation/different-admin boundary; the caller's <c>ArmedExpiresAtUtc</c>
    /// bounds how long this safe degradation lasts.
    /// </summary>
    /// <param name="info">Observed process state.</param>
    /// <param name="armedAtUtc">UTC time when the resident helper armed itself.</param>
    /// <returns><c>true</c> when the resident helper should be considered alive.</returns>
    internal static bool EvaluateProcessLiveness(ProcessInspectionResult info, DateTimeOffset? armedAtUtc)
    {
        if (!info.Exists || info.HasExited)
        {
            return false;
        }

        if (info.AccessDenied)
        {
            return true;
        }

        if (!string.Equals(info.ProcessName, "powershell", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (armedAtUtc.HasValue && info.StartTimeUtc.HasValue)
        {
            if (Math.Abs((info.StartTimeUtc.Value - armedAtUtc.Value).TotalMinutes) > 5.0)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Checks whether <paramref name="pid"/> belongs to a live Windows PowerShell process started
    /// near <paramref name="armedAtUtc"/> (defending against PID reuse after reboot/logoff).
    /// </summary>
    private static bool IsPowerShellProcessAlive(int pid, DateTimeOffset? armedAtUtc)
    {
        return EvaluateProcessLiveness(InspectOsProcess(pid), armedAtUtc);
    }

    private static ProcessInspectionResult InspectOsProcess(int pid)
    {
        try
        {
            using Process process = Process.GetProcessById(pid);
            try
            {
                if (process.HasExited)
                {
                    return ProcessInspectionResult.NotFound();
                }
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == 5)
            {
                // PID exists (GetProcessById succeeded) but belongs to an elevated / different admin
                // account whose handle cannot be queried by the standard Revit token.
                return ProcessInspectionResult.FromAccessDenied();
            }
            catch (InvalidOperationException)
            {
                return ProcessInspectionResult.NotFound();
            }

            string processName;
            try
            {
                processName = process.ProcessName;
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == 5)
            {
                return ProcessInspectionResult.FromAccessDenied();
            }
            catch (InvalidOperationException)
            {
                return ProcessInspectionResult.NotFound();
            }

            DateTimeOffset? startedUtc = null;
            bool startTimeAccessDenied = false;
            try
            {
                startedUtc = new DateTimeOffset(process.StartTime.ToUniversalTime(), TimeSpan.Zero);
            }
            catch (Win32Exception)
            {
                startTimeAccessDenied = true;
            }
            catch (InvalidOperationException)
            {
                return ProcessInspectionResult.NotFound();
            }

            return ProcessInspectionResult.Running(processName, startedUtc, startTimeAccessDenied);
        }
        catch (ArgumentException)
        {
            return ProcessInspectionResult.NotFound();
        }
        catch (InvalidOperationException)
        {
            return ProcessInspectionResult.NotFound();
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 5)
        {
            return ProcessInspectionResult.FromAccessDenied();
        }
        catch (Exception)
        {
            return ProcessInspectionResult.NotFound();
        }
    }

    /// <summary>
    /// Picks the first actionable copy that can be elevated, skipping any armed, refused, or non-elevatable copies.
    /// </summary>
    /// <param name="evaluations">Evaluations from <see cref="Evaluate"/>.</param>
    /// <returns>The first actionable evaluation, or <c>null</c> when none can be elevated.</returns>
    internal static PendingCopyEvaluation? SelectNextActionable(IReadOnlyList<PendingCopyEvaluation>? evaluations)
    {
        if (evaluations == null)
        {
            return null;
        }

        for (int i = 0; i < evaluations.Count; i++)
        {
            if (evaluations[i].CanElevate)
            {
                return evaluations[i];
            }
        }

        return null;
    }

    /// <summary>
    /// Returns <c>true</c> only when we can positively observe that the machine bundle has no valid
    /// <c>NodeAec.product.json</c> identity (missing or malformed/mismatched). An unreadable file
    /// (ACL denial) returns <c>false</c> so the administrator helper can still be invoked to read it.
    /// </summary>
    private static bool HasUnrecoverableIdentity(PendingUninstallEntry entry, string machineRoot)
    {
        try
        {
            string productFile = Path.Combine(entry.BundlePath, PluginInventory.ProductFileName);
            PathState fileState = PathProbe.ObserveFile(productFile);
            if (fileState == PathState.Missing)
            {
                return true;
            }

            if (fileState == PathState.Unknown)
            {
                // Unreadable under current token: administrator helper may be able to read it.
                return false;
            }

            PluginUninstaller.ManagedBundleState probe =
                PluginUninstaller.ProbeManagedBundleForSlug(entry.BundlePath, entry.Slug, new[] { machineRoot });
            return probe == PluginUninstaller.ManagedBundleState.NotManaged ||
                   probe == PluginUninstaller.ManagedBundleState.InvalidMetadata;
        }
        catch
        {
            return false;
        }
    }

    private static string SafeFolderName(string? path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return "(bundle)";
            }

            string trimmed = path!.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar, '\\', '/');
            string? name = Path.GetFileName(trimmed);
            return string.IsNullOrEmpty(name) ? "(bundle)" : name!;
        }
        catch
        {
            return "(bundle)";
        }
    }
}

/// <summary>High-level outcome of the 1-click uninstall flow (local + automatic elevation).</summary>
internal enum OneClickUninstallOutcome
{
    /// <summary>Every managed bundle of the product was deleted immediately.</summary>
    Removed,

    /// <summary>The manifest was removed and the resident elevated helper is armed waiting for Revit to close.</summary>
    Armed,

    /// <summary>At least one bundle remains pending without an active resident helper (e.g. per-user lock or recovery needed).</summary>
    PendingRecovery,

    /// <summary>The user declined UAC before any file or queue state was modified.</summary>
    Cancelled,

    /// <summary>The elevated helper timed out during its initial phase and is still running in the background.</summary>
    InProgress,

    /// <summary>No managed bundle of the product was found.</summary>
    NotFound,

    /// <summary>The uninstall could not complete or could not be verified.</summary>
    Failed,
}

/// <summary>Result of a 1-click uninstall attempt across local and elevated paths.</summary>
internal sealed class OneClickUninstallResult
{
    /// <summary>Creates a 1-click uninstall result.</summary>
    /// <param name="outcome">Final outcome for the UI.</param>
    /// <param name="message">Display-ready pt-BR feedback message.</param>
    /// <param name="pendingEntries">Pending entries that must remain visible in the UI.</param>
    /// <param name="completionTask">Optional task when <paramref name="outcome"/> is <see cref="OneClickUninstallOutcome.InProgress"/>.</param>
    /// <param name="persistFailed">Whether any queue persistence step failed.</param>
    /// <param name="removedCount">Number of bundle copies deleted during this execution (local + elevated).</param>
    public OneClickUninstallResult(
        OneClickUninstallOutcome outcome,
        string message,
        IReadOnlyList<PendingUninstallEntry>? pendingEntries = null,
        Task? completionTask = null,
        bool persistFailed = false,
        int removedCount = 0)
    {
        Outcome = outcome;
        Message = message;
        PendingEntries = pendingEntries ?? Array.Empty<PendingUninstallEntry>();
        CompletionTask = completionTask;
        PersistFailed = persistFailed;
        RemovedCount = removedCount;
    }

    /// <summary>Final outcome for the UI.</summary>
    public OneClickUninstallOutcome Outcome { get; }

    /// <summary>Display-ready pt-BR feedback message.</summary>
    public string Message { get; }

    /// <summary>Pending entries that must stay visible in the UI.</summary>
    public IReadOnlyList<PendingUninstallEntry> PendingEntries { get; }

    /// <summary>Non-null only when <see cref="Outcome"/> is <see cref="OneClickUninstallOutcome.InProgress"/> (never for <see cref="OneClickUninstallOutcome.Armed"/>).</summary>
    public Task? CompletionTask { get; }

    /// <summary>Whether any queue write/cleanup step failed.</summary>
    public bool PersistFailed { get; }

    /// <summary>Total number of bundle copies removed during this execution (local + elevated).</summary>
    public int RemovedCount { get; }
}

/// <summary>
/// Pure headless orchestrator for the 1-click uninstall flow: tries local removal first (0 UAC for
/// unlocked per-user bundles), and automatically runs the single elevated helper for any eligible
/// machine bundle without requiring a second click or confirmation dialog.
/// </summary>
internal static class OneClickUninstallWorkflow
{
    /// <summary>Maps an elevated helper block reason to the persisted pending reason.</summary>
    /// <param name="reason">Helper block reason.</param>
    /// <returns>Persisted reason string.</returns>
    internal static string ReasonForBlock(ElevatedRemovalBlockReason reason)
    {
        switch (reason)
        {
            case ElevatedRemovalBlockReason.PermissionDenied:
                return PendingUninstallReasons.Permission;
            case ElevatedRemovalBlockReason.Locked:
                return PendingUninstallReasons.Locked;
            case ElevatedRemovalBlockReason.Rejected:
                return PendingUninstallReasons.Rejected;
            default:
                return PendingUninstallReasons.Unknown;
        }
    }

    /// <summary>
    /// Executes the full 1-click uninstall for <paramref name="slug"/>: local removal first, then
    /// automatic elevation for every actionable machine bundle. Cancelling UAC on untouched
    /// machine bundles rolls back the newly recorded pending entries so nothing changes.
    /// </summary>
    /// <param name="slug">Product slug.</param>
    /// <param name="roots">Trusted ApplicationPlugins roots.</param>
    /// <param name="machineRoot">Fixed machine ApplicationPlugins root.</param>
    /// <param name="pendingFilePath">Path to <c>pending-uninstalls.json</c>.</param>
    /// <param name="helperAvailable">Whether the OS Windows PowerShell helper is available.</param>
    /// <param name="uninstallLocal">Optional local uninstall seam (defaults to <see cref="PluginUninstaller.Uninstall"/>).</param>
    /// <param name="removeElevated">Optional elevated removal seam (defaults to <see cref="ElevatedBundleRemover.Remove"/>).</param>
    /// <param name="observeManifest">Optional manifest file probe (defaults to <see cref="PathProbe.ObserveFile"/>).</param>
    /// <param name="now">Optional current UTC time (deterministic seam for tests).</param>
    /// <param name="isProcessAlive">Optional OS process liveness probe (deterministic seam for tests).</param>
    /// <returns>The aggregated 1-click outcome for the UI.</returns>
    internal static OneClickUninstallResult Execute(
        string slug,
        IEnumerable<string> roots,
        string machineRoot,
        string pendingFilePath,
        bool helperAvailable,
        Func<string, IEnumerable<string>, string, UninstallResult>? uninstallLocal = null,
        Func<string, string, string, string?, ElevatedRemovalResult>? removeElevated = null,
        Func<string, PathState>? observeManifest = null,
        DateTimeOffset? now = null,
        Func<int, DateTimeOffset?, bool>? isProcessAlive = null)
    {
        var runLocal = uninstallLocal ?? ((s, r, p) => PluginUninstaller.Uninstall(s, r, p));
        var runElevated = removeElevated ?? ((dir, s, root, p) => ElevatedBundleRemover.Remove(dir, s, root, p));
        var probeFile = observeManifest ?? PathProbe.ObserveFile;

        // Snapshot pre-existing pending bundle paths before this execution starts so UAC rollback
        // only removes entries newly created by this run — never a pre-existing pending record.
        var preExistingKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var existing in PendingUninstallStore.Load(pendingFilePath))
        {
            if (existing != null &&
                string.Equals(existing.Slug, slug, StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(existing.BundlePath))
            {
                preExistingKeys.Add(NormalizeBundleKey(existing.BundlePath));
            }
        }

        UninstallResult local = runLocal(slug, roots, pendingFilePath);
        if (local.Outcome == UninstallOutcome.Removed)
        {
            return new OneClickUninstallResult(
                OneClickUninstallOutcome.Removed,
                local.Message,
                removedCount: local.RemovedCount);
        }

        if (local.Outcome == UninstallOutcome.NotFound)
        {
            return new OneClickUninstallResult(OneClickUninstallOutcome.NotFound, local.Message);
        }

        if (local.Outcome == UninstallOutcome.Failed)
        {
            return new OneClickUninstallResult(
                OneClickUninstallOutcome.Failed,
                local.Message,
                local.PendingEntries,
                removedCount: local.RemovedCount);
        }

        // Reload merged entries from the store so pre-existing ManifestRemoved and Armed* metadata
        // preserved by PendingUninstallStore.Add are visible to PendingElevationSelector.
        var effectivePending = MergeWithPersistedEntries(pendingFilePath, slug, local.PendingEntries);
        var evaluations = PendingElevationSelector.Evaluate(
            effectivePending,
            machineRoot,
            helperAvailable,
            now,
            isProcessAlive);
        var actionable = evaluations.Where(e => e.CanElevate).ToList();
        if (actionable.Count == 0)
        {
            if (evaluations.Count > 0 && evaluations.All(e => e.IsArmed))
            {
                return new OneClickUninstallResult(
                    OneClickUninstallOutcome.Armed,
                    PendingUninstallMessages.ArmedCleanup,
                    effectivePending,
                    completionTask: null,
                    removedCount: local.RemovedCount);
            }

            string nonActionableMessage = !helperAvailable &&
                evaluations.Any(e => string.Equals(e.StatusMessage, PendingUninstallMessages.HelperUnavailable, StringComparison.Ordinal))
                    ? PendingUninstallMessages.HelperUnavailable
                    : evaluations.Count == 1
                        ? evaluations[0].StatusMessage
                        : local.Message;
            return new OneClickUninstallResult(
                OneClickUninstallOutcome.PendingRecovery,
                nonActionableMessage,
                effectivePending,
                removedCount: local.RemovedCount);
        }

        var remaining = new List<PendingUninstallEntry>();
        int armedCount = 0;
        foreach (var eval in evaluations)
        {
            if (!eval.CanElevate)
            {
                remaining.Add(eval.Entry);
                if (eval.IsArmed)
                {
                    armedCount++;
                }
            }
        }

        int elevatedRemovedCount = 0;
        int cancelledUntouchedCount = 0;
        bool persistFailed = false;
        bool anyLaunchFailed = false;
        Task? inProgressTask = null;
        string? lastRecoveryMessage = null;

        foreach (var eval in actionable)
        {
            var entry = eval.Entry;
            ElevatedRemovalResult elevated = runElevated(entry.BundlePath, entry.Slug, machineRoot, pendingFilePath);
            switch (elevated.Outcome)
            {
                case ElevatedRemovalOutcome.Removed:
                    elevatedRemovedCount++;
                    if (!PendingUninstallStore.Remove(pendingFilePath, entry.Slug, entry.BundlePath))
                    {
                        persistFailed = true;
                    }

                    break;

                case ElevatedRemovalOutcome.Armed:
                    entry.Reason = PendingUninstallReasons.Locked;
                    entry.ManifestRemoved = true;
                    entry.ArmedHelperPid = elevated.ArmedHelperPid;
                    entry.ArmedAtUtc = elevated.ArmedAtUtc;
                    entry.ArmedExpiresAtUtc = elevated.ArmedExpiresAtUtc;
                    if (!PendingUninstallStore.Update(pendingFilePath, entry, addIfMissing: true))
                    {
                        persistFailed = true;
                    }

                    armedCount++;
                    remaining.Add(entry);
                    break;

                case ElevatedRemovalOutcome.Cancelled:
                {
                    bool existedBefore = preExistingKeys.Contains(NormalizeBundleKey(entry.BundlePath));
                    if (!existedBefore && !entry.ManifestRemoved)
                    {
                        // Newly added in this execution and untouched on disk: roll back only what
                        // this run created.
                        PendingUninstallStore.Remove(pendingFilePath, entry.Slug, entry.BundlePath);
                        cancelledUntouchedCount++;
                    }
                    else
                    {
                        // Pre-existing pending entry or already disabled on disk: never discard.
                        remaining.Add(entry);
                        lastRecoveryMessage = PendingUninstallMessages.Describe(entry.Reason, entry.ManifestRemoved, helperAvailable);
                    }

                    break;
                }

                case ElevatedRemovalOutcome.Disabled:
                    entry.Reason = ReasonForBlock(elevated.BlockReason);
                    entry.ManifestRemoved = true;
                    entry.ArmedHelperPid = null;
                    entry.ArmedAtUtc = null;
                    entry.ArmedExpiresAtUtc = null;
                    if (!PendingUninstallStore.Update(pendingFilePath, entry, addIfMissing: true))
                    {
                        persistFailed = true;
                    }

                    remaining.Add(entry);
                    lastRecoveryMessage = PendingUninstallMessages.MachineResidual;
                    break;

                case ElevatedRemovalOutcome.Blocked:
                {
                    bool manifestRemoved = probeFile(Path.Combine(entry.BundlePath, "PackageContents.xml")) == PathState.Missing;
                    entry.Reason = ReasonForBlock(elevated.BlockReason);
                    entry.ManifestRemoved = entry.ManifestRemoved || manifestRemoved;
                    entry.ArmedHelperPid = null;
                    entry.ArmedAtUtc = null;
                    entry.ArmedExpiresAtUtc = null;
                    if (!PendingUninstallStore.Update(pendingFilePath, entry, addIfMissing: true))
                    {
                        persistFailed = true;
                    }

                    remaining.Add(entry);
                    lastRecoveryMessage = PendingUninstallMessages.Describe(entry.Reason, entry.ManifestRemoved, helperAvailable);
                    break;
                }

                case ElevatedRemovalOutcome.Rejected:
                {
                    if (elevated.BlockReason == ElevatedRemovalBlockReason.HelperUnavailable)
                    {
                        remaining.Add(entry);
                        lastRecoveryMessage = PendingUninstallMessages.HelperUnavailable;
                        break;
                    }

                    bool manifestRemoved = probeFile(Path.Combine(entry.BundlePath, "PackageContents.xml")) == PathState.Missing;
                    entry.Reason = PendingUninstallReasons.Rejected;
                    entry.ManifestRemoved = entry.ManifestRemoved || manifestRemoved;
                    entry.ArmedHelperPid = null;
                    entry.ArmedAtUtc = null;
                    entry.ArmedExpiresAtUtc = null;
                    if (!PendingUninstallStore.Update(pendingFilePath, entry, addIfMissing: true))
                    {
                        persistFailed = true;
                    }

                    remaining.Add(entry);
                    lastRecoveryMessage = PendingUninstallMessages.Describe(PendingUninstallReasons.Rejected, entry.ManifestRemoved, elevationAvailable: false);
                    break;
                }

                case ElevatedRemovalOutcome.InProgress:
                    inProgressTask = elevated.CompletionTask;
                    remaining.Add(entry);
                    lastRecoveryMessage = PendingUninstallMessages.InProgress;
                    break;

                case ElevatedRemovalOutcome.Failed:
                default:
                    remaining.Add(entry);
                    if (elevated.BlockReason == ElevatedRemovalBlockReason.LaunchFailed)
                    {
                        anyLaunchFailed = true;
                    }

                    lastRecoveryMessage = PendingUninstallMessages.ForElevatedFailure(elevated);
                    break;
            }
        }

        int totalRemovedCount = local.RemovedCount + elevatedRemovedCount;

        if (inProgressTask != null)
        {
            return new OneClickUninstallResult(
                OneClickUninstallOutcome.InProgress,
                PendingUninstallMessages.InProgress,
                remaining,
                completionTask: inProgressTask,
                persistFailed: persistFailed,
                removedCount: totalRemovedCount);
        }

        if (remaining.Count == 0 && cancelledUntouchedCount > 0)
        {
            if (totalRemovedCount == 0)
            {
                return new OneClickUninstallResult(
                    OneClickUninstallOutcome.Cancelled,
                    "A desinstalação foi cancelada. Nenhuma alteração foi feita.",
                    removedCount: 0);
            }

            // Partial removal: at least one copy was deleted (locally or elevated) while UAC was
            // cancelled on another copy that remains installed on disk. Never claim full removal or
            // "no changes were made".
            string partialMsg = persistFailed
                ? PendingUninstallMessages.PartialRemovalCancelled + " " + PendingUninstallMessages.PersistFailed
                : PendingUninstallMessages.PartialRemovalCancelled;
            return new OneClickUninstallResult(
                OneClickUninstallOutcome.PendingRecovery,
                partialMsg,
                remaining,
                persistFailed: persistFailed,
                removedCount: totalRemovedCount);
        }

        if (remaining.Count == 0)
        {
            string msg = persistFailed
                ? "Plugin desinstalado com sucesso. " + PendingUninstallMessages.PersistFailed
                : "Plugin desinstalado com sucesso.";
            return new OneClickUninstallResult(
                OneClickUninstallOutcome.Removed,
                msg,
                persistFailed: persistFailed,
                removedCount: totalRemovedCount);
        }

        if (armedCount > 0 && armedCount == remaining.Count && cancelledUntouchedCount == 0)
        {
            string msg = persistFailed
                ? PendingUninstallMessages.ArmedCleanup + " " + PendingUninstallMessages.PersistFailed
                : PendingUninstallMessages.ArmedCleanup;
            return new OneClickUninstallResult(
                OneClickUninstallOutcome.Armed,
                msg,
                remaining,
                completionTask: null,
                persistFailed: persistFailed,
                removedCount: totalRemovedCount);
        }

        string recoveryMsg = lastRecoveryMessage ??
            (totalRemovedCount > 0
                ? PendingUninstallMessages.CopyRemovedStillPending
                : PendingUninstallMessages.Describe(remaining, helperAvailable));
        if (persistFailed)
        {
            recoveryMsg += " " + PendingUninstallMessages.PersistFailed;
        }

        return new OneClickUninstallResult(
            anyLaunchFailed ? OneClickUninstallOutcome.Failed : OneClickUninstallOutcome.PendingRecovery,
            recoveryMsg,
            remaining,
            persistFailed: persistFailed,
            removedCount: totalRemovedCount);
    }

    private static IReadOnlyList<PendingUninstallEntry> MergeWithPersistedEntries(
        string pendingFilePath,
        string slug,
        IReadOnlyList<PendingUninstallEntry> localEntries)
    {
        var persistedByPath = new Dictionary<string, PendingUninstallEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var persisted in PendingUninstallStore.Load(pendingFilePath))
        {
            if (persisted != null &&
                string.Equals(persisted.Slug, slug, StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(persisted.BundlePath))
            {
                persistedByPath[NormalizeBundleKey(persisted.BundlePath)] = persisted;
            }
        }

        var merged = new List<PendingUninstallEntry>(localEntries.Count);
        foreach (var entry in localEntries)
        {
            if (entry == null)
            {
                continue;
            }

            string key = NormalizeBundleKey(entry.BundlePath);
            merged.Add(persistedByPath.TryGetValue(key, out var persisted) ? persisted : entry);
        }

        return merged;
    }

    private static string NormalizeBundleKey(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        try
        {
            return PathProbe.NormalizeDirectory(path!);
        }
        catch
        {
            return path!.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar, '\\', '/');
        }
    }
}
