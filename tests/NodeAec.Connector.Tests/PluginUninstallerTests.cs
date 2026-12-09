using System;
using System.Diagnostics;
using System.IO;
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

        Assert.Equal(UninstallOutcome.PendingRestart, result.Outcome);
        Assert.Equal(0, result.RemovedCount);
        Assert.Equal(1, result.PendingCount);
        Assert.Equal(PluginUninstaller.PendingRestartMessage, result.Message);
        Assert.Contains("Feche o Revit", result.Message);
        Assert.True(Directory.Exists(bundle));
        Assert.False(File.Exists(Path.Combine(bundle, PackageContentsFileName)));
        Assert.True(File.Exists(Path.Combine(bundle, PluginInventory.ProductFileName)));
        Assert.True(File.Exists(_pendingFile));

        var entry = Assert.Single(PendingUninstallStore.Load(_pendingFile));
        Assert.Equal(SampleSlug, entry.Slug);
        Assert.Equal(bundle, entry.BundlePath);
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

    [Fact]
    public void ReplayPending_PersistentFailure_DiscardsEntryAfterMaxAttempts()
    {
        string machine = NewRoot("machine");
        string bundle = CreateBundle(machine, "Sample.bundle", ProductJson(SampleSlug));
        SavePending(Pending(SampleSlug, bundle));
        int deleteCalls = 0;
        Action<string> delete = _ =>
        {
            deleteCalls++;
            throw new UnauthorizedAccessException("permanent denial");
        };

        // Attempts below the cap keep the entry and persist the incremented counter.
        for (int attempt = 1; attempt < PluginUninstaller.MaxReplayAttempts; attempt++)
        {
            var interim = PluginUninstaller.ReplayPending(new[] { machine }, _pendingFile, delete);

            Assert.Equal(0, interim.Removed);
            Assert.Equal(1, interim.StillPending);
            Assert.Equal(0, interim.Discarded);
            var entry = Assert.Single(PendingUninstallStore.Load(_pendingFile));
            Assert.Equal(SampleSlug, entry.Slug);
            Assert.Equal(bundle, entry.BundlePath);
            Assert.Equal(attempt, entry.Attempts);
            Assert.True(Directory.Exists(bundle));
        }

        // The attempt that reaches the cap discards the entry and empties the queue.
        var final = PluginUninstaller.ReplayPending(new[] { machine }, _pendingFile, delete);

        Assert.Equal(0, final.Removed);
        Assert.Equal(0, final.StillPending);
        Assert.Equal(1, final.Discarded);
        Assert.Equal(PluginUninstaller.MaxReplayAttempts, deleteCalls);
        Assert.False(File.Exists(_pendingFile));
        Assert.True(Directory.Exists(bundle));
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
