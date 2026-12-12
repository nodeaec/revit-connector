using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using NodeAec.Connector.Config;
using NodeAec.Connector.Plugins;
using Xunit;

namespace NodeAec.Connector.Tests;

/// <summary>
/// The explicit administrator path: the fixed PowerShell helper, its strict machine-root
/// confinement, the observation-based success rule, UAC cancellation, the pending messages and
/// the guarantee that a replay never elevates.
/// </summary>
public class UninstallElevationTests : IDisposable
{
    private const string SampleSlug = "revit-sample-plugin";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "naec-elevation-" + Guid.NewGuid().ToString("N"));
    private readonly string _machineRoot;
    private readonly string _pendingFile;

    public UninstallElevationTests()
    {
        _machineRoot = Path.Combine(_root, "ProgramData", "Autodesk", "ApplicationPlugins");
        Directory.CreateDirectory(_machineRoot);
        _pendingFile = Path.Combine(_root, PendingUninstallStore.FileName);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch { }
    }

    private string CreateBundle(string folder = "Sample.bundle")
    {
        string dir = Path.Combine(_machineRoot, folder);
        Directory.CreateDirectory(dir);
        File.WriteAllText(
            Path.Combine(dir, PluginInventory.ProductFileName),
            $"{{\"productSlug\": \"{SampleSlug}\", \"version\": \"1.0.0\"}}");
        File.WriteAllText(Path.Combine(dir, "PackageContents.xml"), "<ApplicationPackage Name=\"Sample\" />");
        return dir;
    }

    private static PendingUninstallEntry Pending(string path, string slug = SampleSlug) => new()
    {
        Slug = slug,
        BundlePath = path,
        RequestedAtUtc = DateTimeOffset.UtcNow,
    };

    // ---------- Strict machine-root confinement ----------

    [Fact]
    public void IsEligibleForElevation_AcceptsStrictDirectChildBundle()
    {
        string bundle = CreateBundle();

        Assert.True(ElevatedBundleRemover.IsEligibleForElevation(bundle, _machineRoot));
        Assert.True(ElevatedBundleRemover.IsEligibleForElevation(bundle + Path.DirectorySeparatorChar, _machineRoot));
    }

    [Fact]
    public void IsEligibleForElevation_RejectsNestedFolder()
    {
        string outer = CreateBundle();
        string nested = Path.Combine(outer, "Nested.bundle");
        Directory.CreateDirectory(nested);

        Assert.False(ElevatedBundleRemover.IsEligibleForElevation(nested, _machineRoot));
    }

    [Fact]
    public void IsEligibleForElevation_RejectsOutsideRoot()
    {
        string outside = Path.Combine(_root, "Outside.bundle");
        Directory.CreateDirectory(outside);

        Assert.False(ElevatedBundleRemover.IsEligibleForElevation(outside, _machineRoot));
    }

    [Fact]
    public void IsEligibleForElevation_RejectsNonBundleName()
    {
        string folder = Path.Combine(_machineRoot, "NotABundle");
        Directory.CreateDirectory(folder);

        Assert.False(ElevatedBundleRemover.IsEligibleForElevation(folder, _machineRoot));
    }

    [Fact]
    public void IsEligibleForElevation_RejectsReparsePoint()
    {
        string target = Path.Combine(_root, "OutsideTarget");
        Directory.CreateDirectory(target);
        string link = Path.Combine(_machineRoot, "Linked.bundle");
        try
        {
            Directory.CreateSymbolicLink(link, target);
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
        {
            return; // Windows without Developer Mode cannot create the link; skip.
        }

        Assert.False(ElevatedBundleRemover.IsEligibleForElevation(link, _machineRoot));
    }

    [Fact]
    public void CanElevate_RejectsConnectorAndInvalidSlugs()
    {
        string bundle = CreateBundle();

        Assert.True(ElevatedBundleRemover.CanElevate(Pending(bundle), _machineRoot));
        Assert.False(ElevatedBundleRemover.CanElevate(Pending(bundle, ConnectorConfig.ProductSlug), _machineRoot));
        Assert.False(ElevatedBundleRemover.CanElevate(Pending(bundle, "../escape"), _machineRoot));
    }

    [Fact]
    public void RemoveForTests_OutsideRoot_DoesNotStartAProcess()
    {
        string outside = Path.Combine(_root, "Outside.bundle");
        Directory.CreateDirectory(outside);
        bool started = false;

        var result = ElevatedBundleRemover.RemoveForTests(
            outside,
            SampleSlug,
            _machineRoot,
            "/test/powershell.exe",
            _ => { started = true; return 0; },
            _ => PathState.Present,
            _ => PathState.Present);

        Assert.Equal(ElevatedRemovalOutcome.Rejected, result.Outcome);
        Assert.False(started);
    }

    // ---------- Fixed, encoded helper command ----------

    [Fact]
    public void BuildStartInfo_UsesRunAsAndOnlyAnEncodedCommand()
    {
        string bundle = CreateBundle();
        ProcessStartInfo startInfo = ElevatedBundleRemover.BuildStartInfo("/test/powershell.exe", bundle, SampleSlug);

        Assert.Equal("/test/powershell.exe", startInfo.FileName);
        Assert.True(startInfo.UseShellExecute);
        Assert.Equal("runas", startInfo.Verb);
        Assert.Contains("-EncodedCommand ", startInfo.Arguments);
        Assert.DoesNotContain(" -Command ", startInfo.Arguments);
        Assert.DoesNotContain(bundle, startInfo.Arguments);

        string encoded = startInfo.Arguments.Substring(
            startInfo.Arguments.IndexOf("-EncodedCommand ", StringComparison.Ordinal) + "-EncodedCommand ".Length).Trim();
        string script = Encoding.Unicode.GetString(Convert.FromBase64String(encoded));

        Assert.Contains("ApplicationPlugins", script);
        Assert.Contains("PackageContents.xml", script);
        Assert.Contains("CreateFileW", script);
        Assert.DoesNotContain("ExecutionPolicy", startInfo.Arguments);
        Assert.Contains(Convert.ToBase64String(Encoding.UTF8.GetBytes(bundle)), script);
        Assert.Contains(Convert.ToBase64String(Encoding.UTF8.GetBytes(SampleSlug)), script);
        Assert.DoesNotContain(bundle, script);
        Assert.DoesNotContain("@@DATA@@", script);
        Assert.DoesNotContain("@@SLUG@@", script);
    }

    [Fact]
    public void BuildScript_ValidatesSlugBeforeManifestAndGuardsDirectories()
    {
        string script = ElevatedBundleRemover.BuildScript(Path.Combine(_machineRoot, "Sample.bundle"), SampleSlug);

        int slugIndex = script.IndexOf("productSlug", StringComparison.Ordinal);
        int manifestIndex = script.IndexOf("PackageContents.xml", StringComparison.Ordinal);
        int payloadIndex = script.IndexOf("foreach ($item in [IO.Directory]::GetFileSystemEntries($full))", StringComparison.Ordinal);

        Assert.True(slugIndex >= 0, "The elevated script must revalidate the expected product slug.");
        Assert.True(manifestIndex > slugIndex, "The slug must be validated before the manifest is deleted.");
        Assert.True(payloadIndex > manifestIndex, "The manifest must be deleted before payload cleanup.");
        Assert.Contains("ReparsePoint", script);
        Assert.Contains("CreateFileW", script);
        Assert.Contains("CommonApplicationData", script);
        Assert.Contains("NodeAec.product.json", script);
        Assert.Contains("$metadataStream", script);
        Assert.Contains("0x02200000", script);
        Assert.Contains("0x00200000", script);
    }

    /// <summary>After releasing the target guard, the helper can only remove the directory entry.</summary>
    [Fact]
    public void BuildScript_DoesNotWriteThroughTheReleasedBundlePath()
    {
        string script = ElevatedBundleRemover.BuildScript(Path.Combine(_machineRoot, "Sample.bundle"), SampleSlug);

        Assert.DoesNotContain("WriteAllText", script);
        Assert.Contains("[IO.Directory]::Delete($full, $false)", script);
    }

    [Fact]
    public void FindWindowsPowerShellPath_IsNotResolvedFromPath()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // covered by the in-Revit smoke test on the target host.
        }

        Assert.Null(ElevatedBundleRemover.FindWindowsPowerShellPath());
    }

    // ---------- Success only when observed ----------

    [Fact]
    public void RemoveForTests_PermissionExitCode_ReportsBlockedPermission()
    {
        string bundle = CreateBundle();

        var result = ElevatedBundleRemover.RemoveForTests(
            bundle,
            SampleSlug,
            _machineRoot,
            "/test/powershell.exe",
            _ => 11,
            _ => PathState.Present,
            _ => PathState.Present);

        Assert.Equal(ElevatedRemovalOutcome.Blocked, result.Outcome);
        Assert.Equal(ElevatedRemovalBlockReason.PermissionDenied, result.BlockReason);
    }

    [Fact]
    public void RemoveForTests_LockedExitCode_ReportsBlockedLocked()
    {
        string bundle = CreateBundle();

        var result = ElevatedBundleRemover.RemoveForTests(
            bundle,
            SampleSlug,
            _machineRoot,
            "/test/powershell.exe",
            _ => 14,
            _ => PathState.Present,
            _ => PathState.Present);

        Assert.Equal(ElevatedRemovalOutcome.Blocked, result.Outcome);
        Assert.Equal(ElevatedRemovalBlockReason.Locked, result.BlockReason);
    }

    [Fact]
    public void RemoveForTests_ExitZeroButFolderAndManifestPresent_IsNotRemoved()
    {
        string bundle = CreateBundle();

        var result = ElevatedBundleRemover.RemoveForTests(
            bundle,
            SampleSlug,
            _machineRoot,
            "/test/powershell.exe",
            _ => 0,
            _ => PathState.Present,
            _ => PathState.Present);

        Assert.NotEqual(ElevatedRemovalOutcome.Removed, result.Outcome);
        Assert.Equal(ElevatedRemovalOutcome.Blocked, result.Outcome);
    }

    [Fact]
    public void RemoveForTests_FolderObservedMissing_IsRemoved()
    {
        string bundle = CreateBundle();

        var result = ElevatedBundleRemover.RemoveForTests(
            bundle,
            SampleSlug,
            _machineRoot,
            "/test/powershell.exe",
            _ => 11,
            _ => PathState.Missing,
            _ => PathState.Present);

        Assert.Equal(ElevatedRemovalOutcome.Removed, result.Outcome);
    }

    [Fact]
    public void RemoveForTests_ManifestObservedMissing_IsDisabledAndKeepsCleanupReason()
    {
        string bundle = CreateBundle();

        var result = ElevatedBundleRemover.RemoveForTests(
            bundle,
            SampleSlug,
            _machineRoot,
            "/test/powershell.exe",
            _ => 14,
            _ => PathState.Present,
            _ => PathState.Missing);

        Assert.Equal(ElevatedRemovalOutcome.Disabled, result.Outcome);
        Assert.Equal(ElevatedRemovalBlockReason.Locked, result.BlockReason);
    }

    [Fact]
    public void RemoveForTests_AmbiguousProbe_IsNotSuccess()
    {
        string bundle = CreateBundle();

        var result = ElevatedBundleRemover.RemoveForTests(
            bundle,
            SampleSlug,
            _machineRoot,
            "/test/powershell.exe",
            _ => 0,
            _ => PathState.Unknown,
            _ => PathState.Missing);

        Assert.Equal(ElevatedRemovalOutcome.Failed, result.Outcome);
    }

    [Fact]
    public void RemoveForTests_UacCancelled_ReturnsCancelledAndLeavesFolder()
    {
        string bundle = CreateBundle();

        var result = ElevatedBundleRemover.RemoveForTests(
            bundle,
            SampleSlug,
            _machineRoot,
            "/test/powershell.exe",
            _ => throw new Win32Exception(1223),
            _ => PathState.Present,
            _ => PathState.Present);

        Assert.Equal(ElevatedRemovalOutcome.Cancelled, result.Outcome);
        Assert.True(Directory.Exists(bundle));
    }

    // ---------- Messages and the no-elevation-on-replay guard ----------

    [Fact]
    public void PermissionMessage_IsActionableAndHasNoPathOrRestartText()
    {
        string text = PendingUninstallMessages.Describe(PendingUninstallReasons.Permission, manifestRemoved: false);

        Assert.Contains("administrador", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Feche o Revit", text);
        Assert.DoesNotContain(":\\", text);
        Assert.DoesNotContain("http", text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void PermissionMessage_AfterManifestRemoved_SaysThePluginIsDisabled()
    {
        string text = PendingUninstallMessages.Describe(PendingUninstallReasons.Permission, manifestRemoved: true);

        Assert.Contains("não será mais carregado", text);
        Assert.Contains("administrador", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Feche o Revit", text);
    }

    [Fact]
    public void LockedMessage_KeepsTheCloseRevitInstruction()
    {
        Assert.Equal(
            PluginUninstaller.PendingRestartMessage,
            PendingUninstallMessages.Describe(PendingUninstallReasons.Locked, manifestRemoved: false));
        Assert.Contains(
            "reabra o Revit",
            PendingUninstallMessages.Describe(PendingUninstallReasons.Locked, manifestRemoved: true));
    }

    [Fact]
    public void PendingMessage_PrefersPermissionOverLockForTheSameRow()
    {
        var entries = new[]
        {
            Pending(Path.Combine(_machineRoot, "A.bundle")),
            Pending(Path.Combine(_machineRoot, "B.bundle")),
        };
        entries[0].Reason = PendingUninstallReasons.Locked;
        entries[1].Reason = PendingUninstallReasons.Permission;

        string text = PendingUninstallMessages.Describe(entries);

        Assert.Contains("administrador", text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ReplayPendingSource_DoesNotContainElevationCalls()
    {
        string source = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "src/NodeAec.Connector/Plugins/PluginUninstaller.cs"));

        Assert.DoesNotContain("runas", source, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("EncodedCommand", source, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Process.Start", source, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ElevatedBundleRemover.Remove", source, StringComparison.OrdinalIgnoreCase);
    }

    // ---------- Pending store reconciliation ----------

    [Fact]
    public void Reconcile_DropsResolvedFolderAndKeepsUnknownOrExisting()
    {
        string existing = CreateBundle();
        string missing = Path.Combine(_machineRoot, "Gone.bundle");
        PendingUninstallStore.Save(_pendingFile, new[]
        {
            Pending(existing),
            Pending(missing),
        });

        var kept = PendingUninstallStore.Reconcile(_pendingFile);

        Assert.Single(kept);
        Assert.Equal(existing, kept[0].BundlePath);
        Assert.Single(PendingUninstallStore.Load(_pendingFile));
    }

    [Fact]
    public void Remove_DeletesOnlyTheExactEntry()
    {
        string first = CreateBundle("First.bundle");
        string second = CreateBundle("Second.bundle");
        PendingUninstallStore.Save(_pendingFile, new[] { Pending(first), Pending(second) });

        Assert.True(PendingUninstallStore.Remove(_pendingFile, SampleSlug, first));

        var kept = Assert.Single(PendingUninstallStore.Load(_pendingFile));
        Assert.Equal(second, kept.BundlePath);
    }


    [Fact]
    public void LegacyEntry_LoadsWithNullReasonAndNoManifestState()
    {
        File.WriteAllText(
            _pendingFile,
            "[{\"slug\":\"revit-sample-plugin\",\"bundlePath\":\"C:\\\\ProgramData\\\\Autodesk\\\\ApplicationPlugins\\\\Sample.bundle\",\"requestedAtUtc\":\"2026-12-12T03:20:18.57Z\",\"attempts\":2}]");

        var entry = Assert.Single(PendingUninstallStore.Load(_pendingFile));

        Assert.Null(entry.Reason);
        Assert.False(entry.ManifestRemoved);
        Assert.Equal(2, entry.Attempts);
    }

    private static string FindRepositoryRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "NodeAec.Connector.sln")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new DirectoryNotFoundException("Raiz do repositório não encontrada.");
    }
}
