using System;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using NodeAec.Connector.Config;
using NodeAec.Connector.Plugins;
using Xunit;

namespace NodeAec.Connector.Tests;

/// <summary>
/// Guarded uninstall of partner bundles: the identity checks that run before any deletion,
/// immediate removal, deferred removal when Revit holds the files, replay of the pending
/// queue, and the guarantee that the master lease is never touched.
/// </summary>
public class PluginUninstallerTests : IDisposable
{
    private const string SampleSlug = "revit-sample-plugin";
    private const string OtherSlug = "revit-other-plugin";
    private const string PackageContentsFileName = "PackageContents.xml";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "naec-uninstall-" + Guid.NewGuid().ToString("N"));
    private readonly string _pendingFile;

    public PluginUninstallerTests()
    {
        Directory.CreateDirectory(_root);
        _pendingFile = Path.Combine(_root, PendingUninstallStore.FileName);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch { }
    }

    private string NewRoot(string name)
    {
        string root = Path.Combine(_root, name);
        Directory.CreateDirectory(root);
        return root;
    }

    /// <summary>Creates a bundle folder with <c>PackageContents.xml</c> and optional product file.</summary>
    private static string CreateBundle(string root, string folder, string? productJson)
    {
        string dir = Path.Combine(root, folder);
        Directory.CreateDirectory(dir);
        if (productJson != null)
        {
            File.WriteAllText(Path.Combine(dir, PluginInventory.ProductFileName), productJson);
        }

        File.WriteAllText(
            Path.Combine(dir, PackageContentsFileName),
            "<?xml version=\"1.0\" encoding=\"utf-8\"?><ApplicationPackage SchemaVersion=\"1.0\" Name=\"Sample\" AppVersion=\"1.0.0\" />");
        return dir;
    }

    private static string ProductJson(string slug, string version = "1.0.0") =>
        $"{{\"productSlug\": \"{slug}\", \"version\": \"{version}\"}}";

    /// <summary>
    /// Creates a directory reparse point at <paramref name="linkPath"/> pointing to <paramref name="targetPath"/>.
    /// Windows may deny <see cref="Directory.CreateSymbolicLink"/> without Developer Mode or elevation, so it
    /// falls back to an NTFS junction, which non-elevated users can create. Linux has no such fallback:
    /// failures propagate so symbolic-link coverage is never silently skipped there.
    /// </summary>
    /// <returns><c>true</c> when the link (or junction) exists afterwards; <c>false</c> when it could not be created.</returns>
    private static bool TryCreateDirectoryReparsePoint(string linkPath, string targetPath)
    {
        try
        {
            Directory.CreateSymbolicLink(linkPath, targetPath);
            return true;
        }
        catch (Exception ex) when (OperatingSystem.IsWindows() && (ex is IOException || ex is UnauthorizedAccessException))
        {
            var startInfo = new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{linkPath}\" \"{targetPath}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using Process? process = Process.Start(startInfo);
            process?.WaitForExit(5000);
            return Directory.Exists(linkPath);
        }
    }

    /// <summary>
    /// Creates a file symbolic link at <paramref name="linkPath"/> pointing to <paramref name="targetPath"/>.
    /// Windows has no junction equivalent for files, so when the OS refuses the link the test is skipped by
    /// returning <c>false</c>. Linux keeps the original behavior: failures propagate.
    /// </summary>
    /// <returns><c>true</c> when the symbolic link was created; <c>false</c> when Windows refused it.</returns>
    private static bool TryCreateFileSymbolicLink(string linkPath, string targetPath)
    {
        try
        {
            File.CreateSymbolicLink(linkPath, targetPath);
            return true;
        }
        catch (Exception ex) when (OperatingSystem.IsWindows() && (ex is IOException || ex is UnauthorizedAccessException))
        {
            return false;
        }
    }

    private static PendingUninstallEntry Pending(string slug, string bundlePath) => new()
    {
        Slug = slug,
        BundlePath = bundlePath,
        RequestedAtUtc = DateTimeOffset.UtcNow,
    };

    private void SavePending(params PendingUninstallEntry[] entries)
    {
        Assert.True(PendingUninstallStore.Save(_pendingFile, entries));
    }

    /// <summary>
    /// Reads one property from the first entry serialized in the pending file, without binding to
    /// <see cref="PendingUninstallEntry"/>: a property added by a fix is absent on the old build,
    /// so the test fails for the real defect instead of failing to compile.
    /// </summary>
    private static bool TryReadPendingJsonProperty(string filePath, string name, out string? value)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(filePath));
        value = null;
        if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() == 0)
        {
            return false;
        }

        if (!doc.RootElement[0].TryGetProperty(name, out var property))
        {
            return false;
        }

        value = property.ValueKind == JsonValueKind.String ? property.GetString() : property.ToString();
        return true;
    }

    // ---------- Permission is not "file in use"; pending is never discarded ----------

    [Fact]
    public void Uninstall_PermissionDenied_DoesNotAskToCloseRevitAndMentionsAdministrator()
    {
        string machine = NewRoot("machine");
        string bundle = CreateBundle(machine, "Sample.bundle", ProductJson(SampleSlug));
        Action<string> delete = _ => throw new UnauthorizedAccessException("denied");

        var result = PluginUninstaller.Uninstall(SampleSlug, new[] { machine }, _pendingFile, delete);

        Assert.NotEqual(UninstallOutcome.PendingRestart, result.Outcome);
        Assert.DoesNotContain("Feche o Revit", result.Message);
        Assert.Contains("administrador", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.True(Directory.Exists(bundle));
    }

    [Fact]
    public void Uninstall_DeleteReportsNoErrorButDirectoryRemains_IsNotReportedAsRemoved()
    {
        string machine = NewRoot("machine");
        string bundle = CreateBundle(machine, "Sample.bundle", ProductJson(SampleSlug));

        var result = PluginUninstaller.Uninstall(SampleSlug, new[] { machine }, _pendingFile, _ => { });

        Assert.NotEqual(UninstallOutcome.Removed, result.Outcome);
        Assert.True(Directory.Exists(bundle));
    }

    [Fact]
    public void Uninstall_ManifestPermissionDenied_IsClassifiedAsPermissionNotLock()
    {
        string machine = NewRoot("machine");
        string bundle = CreateBundle(machine, "Sample.bundle", ProductJson(SampleSlug));
        Action<string> deleteDirectory = _ => throw new IOException("folder locked");
        Action<string> deleteFile = _ => throw new UnauthorizedAccessException("manifest denied");

        var result = PluginUninstaller.Uninstall(
            SampleSlug, new[] { machine }, _pendingFile, deleteDirectory, deleteFile);

        Assert.Equal(UninstallOutcome.PermissionDenied, result.Outcome);
        Assert.Contains("administrador", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Feche o Revit", result.Message);

        var entry = Assert.Single(PendingUninstallStore.Load(_pendingFile));
        Assert.Equal(PendingUninstallReasons.Permission, entry.Reason);
        Assert.False(entry.ManifestRemoved);
        Assert.True(File.Exists(Path.Combine(bundle, PackageContentsFileName)));
    }

    [Fact]
    public void Uninstall_ManifestLocked_IsClassifiedAsLocked()
    {
        string machine = NewRoot("machine");
        string bundle = CreateBundle(machine, "Sample.bundle", ProductJson(SampleSlug));
        Action<string> deleteDirectory = _ => throw new IOException("folder locked");
        Action<string> deleteFile = _ => throw new IOException("manifest locked");

        var result = PluginUninstaller.Uninstall(
            SampleSlug, new[] { machine }, _pendingFile, deleteDirectory, deleteFile);

        Assert.Equal(UninstallOutcome.PendingRestart, result.Outcome);
        Assert.Equal(PluginUninstaller.PendingRestartMessage, result.Message);

        var entry = Assert.Single(PendingUninstallStore.Load(_pendingFile));
        Assert.Equal(PendingUninstallReasons.Locked, entry.Reason);
        Assert.False(entry.ManifestRemoved);
        Assert.True(File.Exists(Path.Combine(bundle, PackageContentsFileName)));
    }

    [Fact]
    public void ReplayPending_DeletesManifestBeforeFolderAndKeepsProductMetadata()
    {
        string machine = NewRoot("machine");
        string bundle = CreateBundle(machine, "Sample.bundle", ProductJson(SampleSlug));
        SavePending(Pending(SampleSlug, bundle));
        bool manifestPresentWhenFolderDeleteRan = true;
        Action<string> delete = path =>
        {
            manifestPresentWhenFolderDeleteRan = File.Exists(Path.Combine(path, PackageContentsFileName));
            throw new IOException("DLL in use");
        };

        var result = PluginUninstaller.ReplayPending(new[] { machine }, _pendingFile, delete);

        Assert.False(manifestPresentWhenFolderDeleteRan);
        Assert.Equal(0, result.Removed);
        Assert.Equal(1, result.StillPending);
        Assert.True(File.Exists(Path.Combine(bundle, PluginInventory.ProductFileName)));

        var entry = Assert.Single(PendingUninstallStore.Load(_pendingFile));
        Assert.Equal(PendingUninstallReasons.Locked, entry.Reason);
        Assert.True(entry.ManifestRemoved);
    }

    [Fact]
    public void ReplayPending_DeleteReturnsButFolderRemains_IsNotReportedRemoved()
    {
        string machine = NewRoot("machine");
        string bundle = CreateBundle(machine, "Sample.bundle", ProductJson(SampleSlug));
        SavePending(Pending(SampleSlug, bundle));

        var result = PluginUninstaller.ReplayPending(new[] { machine }, _pendingFile, _ => { });

        Assert.Equal(0, result.Removed);
        Assert.Equal(1, result.StillPending);
        Assert.Equal(0, result.Discarded);
        Assert.True(Directory.Exists(bundle));
    }

    [Fact]
    public void PendingUninstallStore_Add_RefreshesLegacyReasonWithoutChangingTimeOrAttempts()
    {
        string machine = NewRoot("machine");
        string bundle = CreateBundle(machine, "Sample.bundle", ProductJson(SampleSlug));
        var legacy = Pending(SampleSlug, bundle);
        legacy.RequestedAtUtc = new DateTimeOffset(2026, 12, 12, 3, 20, 18, 570, TimeSpan.Zero);
        legacy.Attempts = 2;
        SavePending(legacy);

        var update = Pending(SampleSlug, bundle);
        update.Reason = PendingUninstallReasons.Permission;
        update.ManifestRemoved = true;

        Assert.True(PendingUninstallStore.Add(_pendingFile, new[] { update }));

        var entry = Assert.Single(PendingUninstallStore.Load(_pendingFile));
        Assert.Equal(legacy.RequestedAtUtc, entry.RequestedAtUtc);
        Assert.Equal(2, entry.Attempts);
        Assert.Equal(PendingUninstallReasons.Permission, entry.Reason);
        Assert.True(entry.ManifestRemoved);
    }

    [Fact]
    public void ReplayPending_PermissionFailure_RecordsPermissionReason()
    {
        string machine = NewRoot("machine");
        string bundle = CreateBundle(machine, "Sample.bundle", ProductJson(SampleSlug));
        SavePending(Pending(SampleSlug, bundle));
        Action<string> delete = _ => throw new UnauthorizedAccessException("denied");

        var result = PluginUninstaller.ReplayPending(new[] { machine }, _pendingFile, delete);

        Assert.Equal(1, result.StillPending);
        Assert.True(TryReadPendingJsonProperty(_pendingFile, "reason", out string? reason));
        Assert.Equal("permission", reason);
    }

    [Fact]
    public void ReplayPending_PersistentPermissionFailure_NeverDiscardsEntry()
    {
        string machine = NewRoot("machine");
        string bundle = CreateBundle(machine, "Sample.bundle", ProductJson(SampleSlug));
        SavePending(Pending(SampleSlug, bundle));
        Action<string> delete = _ => throw new UnauthorizedAccessException("permanent denial");

        for (int attempt = 1; attempt <= 5; attempt++)
        {
            var result = PluginUninstaller.ReplayPending(new[] { machine }, _pendingFile, delete);

            Assert.Equal(0, result.Removed);
            Assert.Equal(1, result.StillPending);
            Assert.Equal(0, result.Discarded);
            var entry = Assert.Single(PendingUninstallStore.Load(_pendingFile));
            Assert.Equal(attempt, entry.Attempts);
        }

        Assert.True(Directory.Exists(bundle));
    }

    [Fact]
    public void Uninstall_UnreadableRoot_DoesNotReportProductRemoved()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // Unix mode simulation only; the Windows ACL case is manual.
        }

        string machine = NewRoot("machine");
        CreateBundle(machine, "Sample.bundle", ProductJson(SampleSlug));
        string unreadable = NewRoot("unreadable");
        File.SetUnixFileMode(unreadable, UnixFileMode.None);
        try
        {
            var result = PluginUninstaller.Uninstall(
                SampleSlug,
                new[] { machine, unreadable },
                _pendingFile);

            Assert.NotEqual(UninstallOutcome.Removed, result.Outcome);
        }
        finally
        {
            File.SetUnixFileMode(unreadable, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Fact]
    public void ReplayPending_MissingProductMetadata_KeepsPendingEntry()
    {
        string machine = NewRoot("machine");
        string bundle = CreateBundle(machine, "Sample.bundle", ProductJson(SampleSlug));
        SavePending(Pending(SampleSlug, bundle));
        File.Delete(Path.Combine(bundle, PluginInventory.ProductFileName));

        var result = PluginUninstaller.ReplayPending(new[] { machine }, _pendingFile);

        Assert.Equal(0, result.Removed);
        Assert.Equal(1, result.StillPending);
        Assert.Equal(0, result.Discarded);
        Assert.True(File.Exists(_pendingFile));
        Assert.True(Directory.Exists(bundle));
    }

    [Fact]
    public void ReplayPending_UnreadableProductMetadata_KeepsPendingEntry()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // setting a Unix mode is not available; the Windows ACL case is manual.
        }

        string machine = NewRoot("machine");
        string bundle = CreateBundle(machine, "Sample.bundle", ProductJson(SampleSlug));
        SavePending(Pending(SampleSlug, bundle));
        string productFile = Path.Combine(bundle, PluginInventory.ProductFileName);
        File.SetUnixFileMode(productFile, UnixFileMode.None);
        try
        {
            var result = PluginUninstaller.ReplayPending(new[] { machine }, _pendingFile);

            Assert.Equal(0, result.Removed);
            Assert.Equal(1, result.StillPending);
            Assert.Equal(0, result.Discarded);
            Assert.True(File.Exists(_pendingFile));
        }
        finally
        {
            File.SetUnixFileMode(productFile, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    [Fact]
    public void Uninstall_PartialDeletion_RetainsProductMetadata()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // the Unix mode simulated denial has no direct Windows equivalent here.
        }

        string machine = NewRoot("machine");
        string bundle = CreateBundle(machine, "Sample.bundle", ProductJson(SampleSlug));

        // Keep the bundle root writable so PackageContents.xml IS deleted (proving real partial
        // deletion), while a read-only Contents subdirectory blocks full cleanup.
        string lockedSubdir = Path.Combine(bundle, "Contents");
        Directory.CreateDirectory(lockedSubdir);
        string lockedDll = Path.Combine(lockedSubdir, "locked-file.dll");
        File.WriteAllText(lockedDll, "in use");
        UnixFileMode originalSubdirMode = File.GetUnixFileMode(lockedSubdir);
        File.SetUnixFileMode(lockedSubdir, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            var result = PluginUninstaller.Uninstall(SampleSlug, new[] { machine }, _pendingFile);

            Assert.NotEqual(UninstallOutcome.Removed, result.Outcome);
            // Proof of partial deletion: manifest was actually removed before payload deletion failed.
            Assert.False(File.Exists(Path.Combine(bundle, PackageContentsFileName)));
            // Proof of retention: locked file remains and product metadata is preserved.
            Assert.True(File.Exists(lockedDll));
            Assert.True(File.Exists(Path.Combine(bundle, PluginInventory.ProductFileName)));
            var entry = Assert.Single(PendingUninstallStore.Load(_pendingFile));
            Assert.True(entry.ManifestRemoved);
        }
        finally
        {
            File.SetUnixFileMode(lockedSubdir, originalSubdirMode);
        }
    }

    [Fact]
    public void ReplayPending_InterleavedAddBySecondInstance_PreservesConcurrentEntry()
    {
        string machine = NewRoot("machine");
        string bundleX = CreateBundle(machine, "BundleX.bundle", ProductJson(SampleSlug));
        string bundleY = CreateBundle(machine, "BundleY.bundle", ProductJson(OtherSlug));
        SavePending(Pending(SampleSlug, bundleX));

        // Simulate Instance A replaying [X] while Instance B concurrently adds [Y] to the same queue file.
        var result = PluginUninstaller.ReplayPending(
            new[] { machine },
            _pendingFile,
            deleteDirectory: dir =>
            {
                Directory.Delete(dir, recursive: true);
                bool addedByB = PendingUninstallStore.Add(_pendingFile, new[] { Pending(OtherSlug, bundleY) });
                Assert.True(addedByB);
            });

        Assert.Equal(1, result.Removed);
        Assert.Equal(1, result.StillPending);
        Assert.False(Directory.Exists(bundleX));
        var remaining = Assert.Single(PendingUninstallStore.Load(_pendingFile));
        Assert.Equal(OtherSlug, remaining.Slug);
        Assert.Equal(bundleY, remaining.BundlePath);
    }

    [Fact]
    public void PendingUninstallStore_Update_DoesNotReintroduceRemovedEntryWhenFolderMissing()
    {
        string machine = NewRoot("machine");
        string missing = Path.Combine(machine, "AlreadyGone.bundle");
        var stale = Pending(SampleSlug, missing);

        Assert.True(PendingUninstallStore.Update(_pendingFile, stale, addIfMissing: true));
        Assert.Empty(PendingUninstallStore.Load(_pendingFile));
    }

    [Fact]
    public void PendingUninstallStore_CorruptFile_ReturnsFailedAndAddDoesNotOverwrite()
    {
        const string corrupt = "{not-valid-json";
        File.WriteAllText(_pendingFile, corrupt);

        bool loaded = PendingUninstallStore.TryLoad(_pendingFile, out var status, out var entries);
        Assert.False(loaded);
        Assert.Equal(PendingUninstallLoadStatus.Failed, status);
        Assert.Empty(entries);

        string machine = NewRoot("machine");
        string bundle = CreateBundle(machine, "Sample.bundle", ProductJson(SampleSlug));
        bool added = PendingUninstallStore.Add(_pendingFile, new[] { Pending(SampleSlug, bundle) });

        Assert.False(added);
        Assert.Equal(corrupt, File.ReadAllText(_pendingFile));
    }

    [Fact]
    public void PendingUninstallStore_LockContentionTimeout_FailsClosedAndSurfacesPersistFailure()
    {
        string machine = NewRoot("machine");
        string existingBundle = CreateBundle(machine, "Existing.bundle", ProductJson(SampleSlug));
        string newBundle = CreateBundle(machine, "Second.bundle", ProductJson(OtherSlug));
        PendingUninstallEntry initial = Pending(SampleSlug, existingBundle);
        Assert.True(PendingUninstallStore.Save(_pendingFile, new[] { initial }));
        string snapshotBefore = File.ReadAllText(_pendingFile);

        string lockPath = _pendingFile + ".lock";
        PendingUninstallStore.CrossProcessLockTimeoutMsOverride.Value = 40;
        try
        {
            using (new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            {
                bool loaded = PendingUninstallStore.TryLoad(_pendingFile, out var status, out var entries);
                Assert.False(loaded);
                Assert.Equal(PendingUninstallLoadStatus.Failed, status);
                Assert.Empty(entries);

                var (_, loadedCleanly) = PendingUninstallStore.ReconcileWithStatus(_pendingFile);
                Assert.False(loadedCleanly);

                Assert.False(PendingUninstallStore.Save(_pendingFile, Array.Empty<PendingUninstallEntry>()));
                Assert.False(PendingUninstallStore.Add(_pendingFile, new[] { Pending(OtherSlug, newBundle) }));
                Assert.False(PendingUninstallStore.Update(_pendingFile, Pending(SampleSlug, existingBundle)));
                Assert.False(PendingUninstallStore.Remove(_pendingFile, SampleSlug, existingBundle));
                Assert.False(PendingUninstallStore.ApplyReplayResults(
                    _pendingFile,
                    new Dictionary<string, ReplayEntryOutcome>(StringComparer.OrdinalIgnoreCase),
                    out _));

                var uninstallResult = PluginUninstaller.Uninstall(
                    OtherSlug,
                    new[] { machine },
                    _pendingFile,
                    deleteDirectory: _ => throw new UnauthorizedAccessException("ACL denied"));
                Assert.Contains(PendingUninstallMessages.PersistFailed, uninstallResult.Message);
            }
        }
        finally
        {
            PendingUninstallStore.CrossProcessLockTimeoutMsOverride.Value = null;
        }

        // Queue file was never modified without cross-process mutual exclusion.
        Assert.Equal(snapshotBefore, File.ReadAllText(_pendingFile));
        var preserved = Assert.Single(PendingUninstallStore.Load(_pendingFile));
        Assert.Equal(existingBundle, preserved.BundlePath);
    }

    [Fact]
    public void PendingUninstallStore_ReadOnlyDirectory_FallsBackToNoOpForReadAndFailsWrite()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // Unix directory mode simulation has no direct equivalent on Windows here.
        }

        string roDir = Path.Combine(_root, "readonly-queue");
        Directory.CreateDirectory(roDir);
        string roPendingFile = Path.Combine(roDir, PendingUninstallStore.FileName);
        string roLockFile = roPendingFile + ".lock";
        string machine = NewRoot("machine");
        string bundle = CreateBundle(machine, "Sample.bundle", ProductJson(SampleSlug));
        Assert.True(PendingUninstallStore.Save(roPendingFile, new[] { Pending(SampleSlug, bundle) }));
        if (File.Exists(roLockFile))
        {
            File.Delete(roLockFile);
        }

        UnixFileMode originalMode = File.GetUnixFileMode(roDir);
        File.SetUnixFileMode(roDir, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            // Lock file cannot be created in a read-only directory: NoOpScope still allows reads.
            bool loaded = PendingUninstallStore.TryLoad(roPendingFile, out var status, out var entries);
            Assert.True(loaded);
            Assert.Equal(PendingUninstallLoadStatus.Loaded, status);
            var entry = Assert.Single(entries);
            Assert.Equal(bundle, entry.BundlePath);
            Assert.False(File.Exists(roLockFile));

            // Write calls fail cleanly on the read-only directory without corrupting the queue.
            Assert.False(PendingUninstallStore.Add(roPendingFile, new[] { Pending(OtherSlug, Path.Combine(machine, "Other.bundle")) }));
        }
        finally
        {
            File.SetUnixFileMode(roDir, originalMode);
        }
    }

    [Fact]
    public void ReplayPending_MalformedProductMetadata_KeepsEntryAsRejectedInsteadOfSilentlyDiscarding()
    {
        string machine = NewRoot("machine");
        string bundle = CreateBundle(machine, "Broken.bundle", "{malformed-json");
        SavePending(Pending(SampleSlug, bundle));

        var result = PluginUninstaller.ReplayPending(new[] { machine }, _pendingFile);

        Assert.Equal(0, result.Removed);
        Assert.Equal(1, result.StillPending);
        Assert.Equal(0, result.Discarded);
        var entry = Assert.Single(PendingUninstallStore.Load(_pendingFile));
        Assert.Equal(PendingUninstallReasons.Rejected, entry.Reason);
    }

    [Fact]
    public void TryRestoreProductFile_RefusesToOverwriteExistingFileOrReparsePoint()
    {
        string machine = NewRoot("machine");
        string bundle = CreateBundle(machine, "Sample.bundle", ProductJson(SampleSlug));
        string productFile = Path.Combine(bundle, PluginInventory.ProductFileName);
        string original = File.ReadAllText(productFile);

        // Existing substitute file must never be overwritten (CreateNew).
        Assert.False(PluginUninstaller.TryRestoreProductFile(bundle, productFile, "{\"productSlug\":\"evil\",\"version\":\"9.9.9\"}"));
        Assert.Equal(original, File.ReadAllText(productFile));

        // Missing file inside a real directory is restored cleanly.
        File.Delete(productFile);
        Assert.True(PluginUninstaller.TryRestoreProductFile(bundle, productFile, original));
        Assert.Equal(original, File.ReadAllText(productFile));
    }

    /// <summary>Payload deletion stops if identity is lost after the initial bundle check.</summary>
    [Fact]
    public void Uninstall_ProductMetadataDisappearsBeforePayloadDeletion_KeepsPendingEntry()
    {
        string machine = NewRoot("machine");
        string bundle = CreateBundle(machine, "Sample.bundle", ProductJson(SampleSlug));
        string payload = Path.Combine(bundle, "Plugin.dll");
        File.WriteAllText(payload, "payload");

        var result = PluginUninstaller.Uninstall(SampleSlug, new[] { machine }, _pendingFile, deleteFile: manifest =>
        {
            File.Delete(manifest);
            File.Delete(Path.Combine(bundle, PluginInventory.ProductFileName));
        });

        Assert.NotEqual(UninstallOutcome.Removed, result.Outcome);
        Assert.True(File.Exists(payload));
        Assert.Single(PendingUninstallStore.Load(_pendingFile));
    }

    [Fact]
    public void PendingUninstallStore_LoadsLegacyEntryFromPreviousRelease()
    {
        File.WriteAllText(
            _pendingFile,
            "[{\"slug\":\"revit-sample-plugin\"," +
            "\"bundlePath\":\"C:\\\\ProgramData\\\\Autodesk\\\\ApplicationPlugins\\\\Sample.bundle\"," +
            "\"requestedAtUtc\":\"2026-12-12T03:20:18.57Z\",\"attempts\":2}]");

        var entry = Assert.Single(PendingUninstallStore.Load(_pendingFile));

        Assert.Equal(SampleSlug, entry.Slug);
        Assert.Equal(2, entry.Attempts);
        Assert.Equal(new DateTimeOffset(2026, 12, 12, 3, 20, 18, 570, TimeSpan.Zero), entry.RequestedAtUtc);
        Assert.Null(entry.Reason);
        Assert.False(entry.ManifestRemoved);
    }

    // ---------- Guard: only a managed bundle of the requested product is deleted ----------

    [Fact]
    public void IsManagedBundleForSlug_WithoutProductFile_ReturnsFalseAndUninstallKeepsDirectory()
    {
        string root = NewRoot("machine");
        string bundle = CreateBundle(root, "Sample.bundle", productJson: null);

        Assert.False(PluginUninstaller.IsManagedBundleForSlug(bundle, SampleSlug, new[] { root }));

        var result = PluginUninstaller.Uninstall(SampleSlug, new[] { root }, _pendingFile);

        Assert.Equal(UninstallOutcome.NotFound, result.Outcome);
        Assert.Equal(0, result.RemovedCount);
        Assert.True(Directory.Exists(bundle));
        Assert.False(File.Exists(_pendingFile));
    }

    [Fact]
    public void IsManagedBundleForSlug_DifferentSlug_ReturnsFalseAndUninstallKeepsDirectory()
    {
        string root = NewRoot("machine");
        string bundle = CreateBundle(root, "Sample.bundle", ProductJson(OtherSlug));

        Assert.False(PluginUninstaller.IsManagedBundleForSlug(bundle, SampleSlug, new[] { root }));

        var result = PluginUninstaller.Uninstall(SampleSlug, new[] { root }, _pendingFile);

        Assert.Equal(UninstallOutcome.NotFound, result.Outcome);
        Assert.True(Directory.Exists(bundle));
        Assert.False(File.Exists(_pendingFile));
    }

    [Fact]
    public void IsManagedBundleForSlug_InvalidJson_ReturnsFalseAndUninstallKeepsDirectory()
    {
        string root = NewRoot("machine");
        string bundle = CreateBundle(root, "Sample.bundle", "{oops");

        Assert.False(PluginUninstaller.IsManagedBundleForSlug(bundle, SampleSlug, new[] { root }));

        var result = PluginUninstaller.Uninstall(SampleSlug, new[] { root }, _pendingFile);

        Assert.Equal(UninstallOutcome.NotFound, result.Outcome);
        Assert.True(Directory.Exists(bundle));
        Assert.False(File.Exists(_pendingFile));
    }

    [Fact]
    public void IsManagedBundleForSlug_OutsideAllowedRoots_ReturnsFalseAndUninstallKeepsDirectory()
    {
        string machineRoot = NewRoot("machine");
        string outsideRoot = Path.Combine(_root, "outside");
        string bundle = CreateBundle(outsideRoot, "Sample.bundle", ProductJson(SampleSlug));

        Assert.False(PluginUninstaller.IsManagedBundleForSlug(bundle, SampleSlug, new[] { machineRoot }));

        var result = PluginUninstaller.Uninstall(SampleSlug, new[] { machineRoot }, _pendingFile);

        Assert.Equal(UninstallOutcome.NotFound, result.Outcome);
        Assert.True(Directory.Exists(bundle));
        Assert.False(File.Exists(_pendingFile));
    }

    [Fact]
    public void IsManagedBundleForSlug_BundlePathEscapingRoot_ReturnsFalseAndUninstallKeepsDirectory()
    {
        string machineRoot = NewRoot("machine");
        string escaped = CreateBundle(machineRoot, Path.Combine("..", "Escaped.bundle"), ProductJson(SampleSlug));

        Assert.False(PluginUninstaller.IsManagedBundleForSlug(escaped, SampleSlug, new[] { machineRoot }));

        var result = PluginUninstaller.Uninstall(SampleSlug, new[] { machineRoot }, _pendingFile);

        Assert.Equal(UninstallOutcome.NotFound, result.Outcome);
        Assert.True(Directory.Exists(escaped));
        Assert.False(File.Exists(_pendingFile));
    }

    [Fact]
    public void IsManagedBundleForSlug_SlugWithPathTraversal_ReturnsFalseAndUninstallRefuses()
    {
        string root = NewRoot("machine");
        string bundle = CreateBundle(root, "Sample.bundle", ProductJson(SampleSlug));
        const string traversalSlug = "../revit-sample-plugin";

        Assert.False(PluginUninstaller.IsManagedBundleForSlug(bundle, traversalSlug, new[] { root }));

        var result = PluginUninstaller.Uninstall(traversalSlug, new[] { root }, _pendingFile);

        Assert.Equal(UninstallOutcome.Failed, result.Outcome);
        Assert.Equal(0, result.RemovedCount);
        Assert.True(Directory.Exists(bundle));
        Assert.False(File.Exists(_pendingFile));
    }

    [Fact]
    public void IsManagedBundleForSlug_ConnectorSlug_ReturnsFalseAndUninstallRefuses()
    {
        string root = NewRoot("machine");
        string bundle = CreateBundle(root, "Connector.bundle", ProductJson(ConnectorConfig.ProductSlug));

        Assert.False(PluginUninstaller.IsManagedBundleForSlug(bundle, ConnectorConfig.ProductSlug, new[] { root }));

        var result = PluginUninstaller.Uninstall(ConnectorConfig.ProductSlug, new[] { root }, _pendingFile);

        Assert.Equal(UninstallOutcome.Failed, result.Outcome);
        Assert.Equal(0, result.RemovedCount);
        Assert.True(Directory.Exists(bundle));
        Assert.False(File.Exists(_pendingFile));
    }

    // ---------- Reparse points (symlinks and junctions) are never followed ----------

    [Fact]
    public void Uninstall_SymlinkBundleDirectory_RejectedAndTargetPreserved()
    {
        string machine = NewRoot("machine");
        string target = Path.Combine(_root, "outside-target");
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, PluginInventory.ProductFileName), ProductJson(SampleSlug));
        string sentinel = Path.Combine(target, "sentinel.txt");
        File.WriteAllText(sentinel, "must survive");
        string link = Path.Combine(machine, "Linked.bundle");
        if (!TryCreateDirectoryReparsePoint(link, target)) return;

        Assert.False(PluginUninstaller.IsManagedBundleForSlug(link, SampleSlug, new[] { machine }));

        var result = PluginUninstaller.Uninstall(SampleSlug, new[] { machine }, _pendingFile);

        Assert.Equal(UninstallOutcome.NotFound, result.Outcome);
        Assert.Equal(0, result.RemovedCount);
        Assert.True(Directory.Exists(target));
        Assert.True(File.Exists(sentinel));
        Assert.Equal("must survive", File.ReadAllText(sentinel));
        Assert.False(File.Exists(_pendingFile));
    }

    [Fact]
    public void IsManagedBundleForSlug_SymlinkProductFile_Rejected()
    {
        string machine = NewRoot("machine");
        string bundle = CreateBundle(machine, "Sample.bundle", ProductJson(SampleSlug));
        string outside = Path.Combine(_root, "outside-target");
        Directory.CreateDirectory(outside);
        string externalProductFile = Path.Combine(outside, "product.json");
        File.WriteAllText(externalProductFile, ProductJson(SampleSlug));

        string productFile = Path.Combine(bundle, PluginInventory.ProductFileName);
        File.Delete(productFile);
        if (!TryCreateFileSymbolicLink(productFile, externalProductFile)) return;

        Assert.False(PluginUninstaller.IsManagedBundleForSlug(bundle, SampleSlug, new[] { machine }));
    }

    // ---------- Immediate removal ----------

    [Fact]
    public void Uninstall_OneRoot_RemovesOnlyTheProductBundleAndKeepsSiblings()
    {
        string machine = NewRoot("machine");
        string target = CreateBundle(machine, "Sample.bundle", ProductJson(SampleSlug));
        string otherProduct = CreateBundle(machine, "Other.bundle", ProductJson(OtherSlug));
        string bundleWithoutMetadata = CreateBundle(machine, "Legacy.bundle", productJson: null);
        string notABundle = Path.Combine(machine, "NotABundle");
        Directory.CreateDirectory(notABundle);

        var result = PluginUninstaller.Uninstall(SampleSlug, new[] { machine }, _pendingFile);

        Assert.Equal(UninstallOutcome.Removed, result.Outcome);
        Assert.Equal(1, result.RemovedCount);
        Assert.Equal(0, result.PendingCount);
        Assert.Equal("Plugin desinstalado com sucesso.", result.Message);
        Assert.False(Directory.Exists(target));
        Assert.True(Directory.Exists(otherProduct));
        Assert.True(Directory.Exists(bundleWithoutMetadata));
        Assert.True(Directory.Exists(notABundle));
        Assert.False(File.Exists(_pendingFile));
    }

    [Fact]
    public void Uninstall_MachineAndUserRoots_RemovesBothBundlesAndKeepsSiblings()
    {
        string machine = NewRoot("machine");
        string user = NewRoot("user");
        string machineTarget = CreateBundle(machine, "Sample.bundle", ProductJson(SampleSlug));
        string userTarget = CreateBundle(user, "Sample.bundle", ProductJson(SampleSlug));
        string machineOther = CreateBundle(machine, "Other.bundle", ProductJson(OtherSlug));
        string userOther = CreateBundle(user, "Other.bundle", ProductJson(OtherSlug));

        var result = PluginUninstaller.Uninstall(SampleSlug, new[] { machine, user }, _pendingFile);

        Assert.Equal(UninstallOutcome.Removed, result.Outcome);
        Assert.Equal(2, result.RemovedCount);
        Assert.Equal(0, result.PendingCount);
        Assert.False(Directory.Exists(machineTarget));
        Assert.False(Directory.Exists(userTarget));
        Assert.True(Directory.Exists(machineOther));
        Assert.True(Directory.Exists(userOther));
        Assert.False(File.Exists(_pendingFile));
    }

    // ---------- Locked by Revit: deferred removal ----------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Uninstall_DeleteFails_SchedulesPendingRestartAndRemovesOnlyPackageContents(bool unauthorizedAccess)
    {
        string machine = NewRoot("machine");
        string bundle = CreateBundle(machine, "Sample.bundle", ProductJson(SampleSlug));
        Action<string> delete;
        if (unauthorizedAccess)
        {
            delete = _ => throw new UnauthorizedAccessException("bundle in use");
        }
        else
        {
            delete = _ => throw new IOException("bundle in use");
        }

        var result = PluginUninstaller.Uninstall(SampleSlug, new[] { machine }, _pendingFile, delete);

        Assert.Equal(
            unauthorizedAccess ? UninstallOutcome.PermissionDenied : UninstallOutcome.PendingRestart,
            result.Outcome);
        Assert.Equal(0, result.RemovedCount);
        Assert.Equal(1, result.PendingCount);
        if (unauthorizedAccess)
        {
            Assert.Contains("administrador", result.Message, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Feche o Revit", result.Message);
        }
        else
        {
            Assert.Equal(PluginUninstaller.PendingRestartMessage, result.Message);
            Assert.Contains("Feche o Revit", result.Message);
        }

        Assert.True(Directory.Exists(bundle));
        Assert.False(File.Exists(Path.Combine(bundle, PackageContentsFileName)));
        Assert.True(File.Exists(Path.Combine(bundle, PluginInventory.ProductFileName)));
        Assert.True(File.Exists(_pendingFile));

        var entry = Assert.Single(PendingUninstallStore.Load(_pendingFile));
        Assert.Equal(SampleSlug, entry.Slug);
        Assert.Equal(bundle, entry.BundlePath);
        Assert.Equal(
            unauthorizedAccess ? PendingUninstallReasons.Permission : PendingUninstallReasons.Locked,
            entry.Reason);
        Assert.True(entry.ManifestRemoved);
    }

    // ---------- Replay of pending removals ----------

    [Fact]
    public void ReplayPending_UnlockedBundle_RemovesItAndClearsQueue()
    {
        string machine = NewRoot("machine");
        string bundle = CreateBundle(machine, "Sample.bundle", ProductJson(SampleSlug));
        SavePending(Pending(SampleSlug, bundle));

        var result = PluginUninstaller.ReplayPending(new[] { machine }, _pendingFile);

        Assert.Equal(1, result.Removed);
        Assert.Equal(0, result.StillPending);
        Assert.Equal(0, result.Discarded);
        Assert.False(Directory.Exists(bundle));
        Assert.False(File.Exists(_pendingFile));
    }

    [Fact]
    public void ReplayPending_MissingDirectory_DiscardsEntryAndClearsQueue()
    {
        string machine = NewRoot("machine");
        string missing = Path.Combine(machine, "Gone.bundle");
        SavePending(Pending(SampleSlug, missing));

        var result = PluginUninstaller.ReplayPending(new[] { machine }, _pendingFile);

        Assert.Equal(0, result.Removed);
        Assert.Equal(0, result.StillPending);
        Assert.Equal(1, result.Discarded);
        Assert.False(File.Exists(_pendingFile));
    }

    [Fact]
    public void ReplayPending_TamperedProductFile_DiscardsEntryAndKeepsDirectory()
    {
        string machine = NewRoot("machine");
        string bundle = CreateBundle(machine, "Sample.bundle", ProductJson(SampleSlug));
        SavePending(Pending(SampleSlug, bundle));
        File.WriteAllText(Path.Combine(bundle, PluginInventory.ProductFileName), ProductJson(OtherSlug));

        var result = PluginUninstaller.ReplayPending(new[] { machine }, _pendingFile);

        Assert.Equal(0, result.Removed);
        Assert.Equal(0, result.StillPending);
        Assert.Equal(1, result.Discarded);
        Assert.True(Directory.Exists(bundle));
        Assert.False(File.Exists(_pendingFile));
    }

    [Fact]
    public void ReplayPending_BundleOutsideRoots_DiscardsEntryAndKeepsDirectory()
    {
        string machine = NewRoot("machine");
        string outsideRoot = Path.Combine(_root, "outside");
        string bundle = CreateBundle(outsideRoot, "Sample.bundle", ProductJson(SampleSlug));
        SavePending(Pending(SampleSlug, bundle));

        var result = PluginUninstaller.ReplayPending(new[] { machine }, _pendingFile);

        Assert.Equal(0, result.Removed);
        Assert.Equal(0, result.StillPending);
        Assert.Equal(1, result.Discarded);
        Assert.True(Directory.Exists(bundle));
        Assert.False(File.Exists(_pendingFile));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReplayPending_DeleteStillFails_KeepsEntryWithoutThrowing(bool unauthorizedAccess)
    {
        string machine = NewRoot("machine");
        string bundle = CreateBundle(machine, "Sample.bundle", ProductJson(SampleSlug));
        SavePending(Pending(SampleSlug, bundle));
        Action<string> delete;
        if (unauthorizedAccess)
        {
            delete = _ => throw new UnauthorizedAccessException("still in use");
        }
        else
        {
            delete = _ => throw new IOException("still in use");
        }

        var result = PluginUninstaller.ReplayPending(new[] { machine }, _pendingFile, delete);

        Assert.Equal(0, result.Removed);
        Assert.Equal(1, result.StillPending);
        Assert.Equal(0, result.Discarded);
        Assert.True(Directory.Exists(bundle));
        var entry = Assert.Single(PendingUninstallStore.Load(_pendingFile));
        Assert.Equal(SampleSlug, entry.Slug);
        Assert.Equal(bundle, entry.BundlePath);
    }

    // ---------- The master lease is never part of an uninstall ----------

    [Fact]
    public void Uninstall_DoesNotTouchMasterLeaseFile()
    {
        string leasePath = Path.Combine(_root, "entitlements.lease");
        File.WriteAllText(leasePath, "signed-master-lease");
        DateTime leaseTimestamp = File.GetLastWriteTimeUtc(leasePath);

        string machine = NewRoot("machine");
        string bundle = CreateBundle(machine, "Sample.bundle", ProductJson(SampleSlug));

        var result = PluginUninstaller.Uninstall(SampleSlug, new[] { machine }, _pendingFile);

        Assert.Equal(UninstallOutcome.Removed, result.Outcome);
        Assert.False(Directory.Exists(bundle));
        Assert.True(File.Exists(leasePath));
        Assert.Equal("signed-master-lease", File.ReadAllText(leasePath));
        Assert.Equal(leaseTimestamp, File.GetLastWriteTimeUtc(leasePath));
    }
}
