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
        Assert.Contains("0x400", script);
        Assert.Contains("CreateFileW", script);
        Assert.Contains("GetFileInformationByHandle", script);
        Assert.Contains("SetFileInformationByHandle", script);
        Assert.Contains("CommonApplicationData", script);
        Assert.Contains("NodeAec.product.json", script);
        Assert.Contains("$metadataStream", script);
        Assert.Contains("0x02200000", script);
        Assert.Contains("0x00200000", script);
    }

    /// <summary>The helper deletes by handle via SetFileInformationByHandle and never writes through a released path.</summary>
    [Fact]
    public void BuildScript_DoesNotWriteThroughTheReleasedBundlePath()
    {
        string script = ElevatedBundleRemover.BuildScript(Path.Combine(_machineRoot, "Sample.bundle"), SampleSlug);

        Assert.DoesNotContain("WriteAllText", script);
        Assert.DoesNotContain("[IO.Directory]::Delete($full, $false)", script);
        Assert.Contains("Delete-ByHandle $targetGuard", script);
        Assert.Contains("SetFileInformationByHandle", script);
    }

    [Fact]
    public void FindWindowsPowerShellPath_IsNotResolvedFromPath()
    {
        string fakeWindows = Path.Combine(_root, "FakeWindows");
        string expectedExe = Path.Combine(fakeWindows, "System32", "WindowsPowerShell", "v1.0", "powershell.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(expectedExe)!);
        File.WriteAllText(expectedExe, "stub");

        // Positive control: resolves strictly under the provided Windows directory when on Windows.
        Assert.Equal(expectedExe, ElevatedBundleRemover.FindWindowsPowerShellPath(fakeWindows, isWindows: true));
        // Missing executable under another root returns null (never falls back to PATH).
        Assert.Null(ElevatedBundleRemover.FindWindowsPowerShellPath(Path.Combine(_root, "EmptyWindows"), isWindows: true));
        // Non-Windows always returns null.
        Assert.Null(ElevatedBundleRemover.FindWindowsPowerShellPath(fakeWindows, isWindows: false));

        if (!OperatingSystem.IsWindows())
        {
            Assert.Null(ElevatedBundleRemover.FindWindowsPowerShellPath());
        }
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
            _ => PathState.Missing);

        Assert.Equal(ElevatedRemovalOutcome.Removed, result.Outcome);
    }

    [Fact]
    public void RemoveForTests_FolderMissingButManifestPresent_IsInconsistentFailure()
    {
        string bundle = CreateBundle();

        var result = ElevatedBundleRemover.RemoveForTests(
            bundle,
            SampleSlug,
            _machineRoot,
            "/test/powershell.exe",
            _ => 0,
            _ => PathState.Missing,
            _ => PathState.Present);

        Assert.Equal(ElevatedRemovalOutcome.Failed, result.Outcome);
        Assert.Equal(ElevatedRemovalBlockReason.Unknown, result.BlockReason);
    }

    [Fact]
    public void RemoveForTests_Exit20_ReportsRejectedScopeOrIdentity()
    {
        string bundle = CreateBundle();

        var result = ElevatedBundleRemover.RemoveForTests(
            bundle,
            SampleSlug,
            _machineRoot,
            "/test/powershell.exe",
            _ => 20,
            _ => PathState.Present,
            _ => PathState.Present);

        Assert.Equal(ElevatedRemovalOutcome.Rejected, result.Outcome);
        Assert.Equal(ElevatedRemovalBlockReason.Rejected, result.BlockReason);
    }

    [Fact]
    public void RemoveForTests_Exit15_ReportsUnknownNotLocked()
    {
        string bundle = CreateBundle();

        var result = ElevatedBundleRemover.RemoveForTests(
            bundle,
            SampleSlug,
            _machineRoot,
            "/test/powershell.exe",
            _ => 15,
            _ => PathState.Present,
            _ => PathState.Present);

        Assert.Equal(ElevatedRemovalOutcome.Blocked, result.Outcome);
        Assert.Equal(ElevatedRemovalBlockReason.Unknown, result.BlockReason);
    }

    [Fact]
    public void RemoveForTests_HelperStillRunning_ReturnsInProgressWithCompletionTask()
    {
        string bundle = CreateBundle();
        var tcs = new System.Threading.Tasks.TaskCompletionSource<bool>();

        var result = ElevatedBundleRemover.RemoveForTests(
            bundle,
            SampleSlug,
            _machineRoot,
            "/test/powershell.exe",
            _ => throw new ElevatedBundleRemover.HelperStillRunningException("still running", tcs.Task),
            _ => PathState.Present,
            _ => PathState.Present);

        Assert.Equal(ElevatedRemovalOutcome.InProgress, result.Outcome);
        Assert.Equal(ElevatedRemovalBlockReason.InProgress, result.BlockReason);
        Assert.Same(tcs.Task, result.CompletionTask);
    }

    [Fact]
    public void PendingElevationSelector_FirstCopyRefused_SelectsSecondValidCopyAndExecutesHelper()
    {
        string refusedBundle = Path.Combine(_machineRoot, "First-Broken.bundle");
        Directory.CreateDirectory(refusedBundle);
        File.WriteAllText(Path.Combine(refusedBundle, "Plugin.dll"), "payload-without-metadata");

        string validBundle = CreateBundle("Second-Valid.bundle");
        var entries = new[]
        {
            Pending(refusedBundle),
            Pending(validBundle),
        };

        var evaluations = PendingElevationSelector.Evaluate(entries, _machineRoot, helperAvailable: true);

        Assert.Equal(2, evaluations.Count);
        Assert.False(evaluations[0].CanElevate);
        Assert.True(evaluations[0].IsRefused);
        Assert.Contains("recusada", evaluations[0].StatusMessage, StringComparison.OrdinalIgnoreCase);

        Assert.True(evaluations[1].CanElevate);
        Assert.False(evaluations[1].IsRefused);

        var selected = PendingElevationSelector.SelectNextActionable(evaluations);
        Assert.NotNull(selected);
        Assert.Equal(validBundle, selected!.Entry.BundlePath);

        string? launchedFor = null;
        var removal = ElevatedBundleRemover.RemoveForTests(
            selected.Entry.BundlePath,
            selected.Entry.Slug,
            _machineRoot,
            "/test/powershell.exe",
            _ => { launchedFor = selected.Entry.BundlePath; return 0; },
            _ => PathState.Missing,
            _ => PathState.Missing);

        Assert.Equal(ElevatedRemovalOutcome.Removed, removal.Outcome);
        Assert.Equal(validBundle, launchedFor);
    }

    [Fact]
    public void PendingElevationSelector_HelperUnavailable_DisablesElevationWithDistinctMessage()
    {
        string validBundle = CreateBundle();
        var evaluations = PendingElevationSelector.Evaluate(new[] { Pending(validBundle) }, _machineRoot, helperAvailable: false);

        var eval = Assert.Single(evaluations);
        Assert.False(eval.CanElevate);
        Assert.False(eval.IsRefused);
        Assert.Equal(PendingUninstallMessages.HelperUnavailable, eval.StatusMessage);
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
    public void LockedMessage_DoesNotInstructSecondClickOrReopenRevit()
    {
        Assert.Equal(
            PluginUninstaller.PendingRestartMessage,
            PendingUninstallMessages.Describe(PendingUninstallReasons.Locked, manifestRemoved: false));

        string disabledMachine = PendingUninstallMessages.Describe(PendingUninstallReasons.Locked, manifestRemoved: true, elevationAvailable: true);
        Assert.Contains("não será mais carregado", disabledMachine);
        Assert.Contains(PendingUninstallMessages.CompleteUninstallButtonLabel, disabledMachine);
        Assert.DoesNotContain("reabra o Revit", disabledMachine, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Remover como administrador", disabledMachine, StringComparison.OrdinalIgnoreCase);

        string disabledPerUser = PendingUninstallMessages.Describe(PendingUninstallReasons.Locked, manifestRemoved: true, elevationAvailable: false);
        Assert.Contains("não será mais carregado", disabledPerUser);
        Assert.Contains("Feche o Revit", disabledPerUser);
        Assert.DoesNotContain("reabra o Revit", disabledPerUser, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void AllPendingMessages_NeverMentionLegacyButtonOrSecondClickLoopOrPaths()
    {
        string[] messages =
        {
            PendingUninstallMessages.ArmedCleanup,
            PendingUninstallMessages.Permission,
            PendingUninstallMessages.PermissionDisabled,
            PendingUninstallMessages.Locked,
            PendingUninstallMessages.LockedDisabled,
            PendingUninstallMessages.LockedDisabledWithoutElevation,
            PendingUninstallMessages.MachineResidual,
            PendingUninstallMessages.Unknown,
            PendingUninstallMessages.UnknownDisabled,
            PendingUninstallMessages.InProgress,
            PendingUninstallMessages.HelperUnavailable,
            PendingUninstallMessages.Rejected,
            PendingUninstallMessages.RejectedDisabled,
        };

        foreach (string msg in messages)
        {
            Assert.DoesNotContain("Remover como administrador", msg, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("reabra o Revit", msg, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(":\\", msg, StringComparison.Ordinal);
            Assert.DoesNotContain("http", msg, StringComparison.OrdinalIgnoreCase);
        }

        Assert.Contains("Desinstalando — feche o Revit para concluir", PendingUninstallMessages.ArmedCleanup);
        Assert.Contains("não será mais carregado", PendingUninstallMessages.ArmedCleanup);
        Assert.DoesNotContain(PendingUninstallMessages.CompleteUninstallButtonLabel, PendingUninstallMessages.ArmedCleanup);
    }

    // ---------- Resident helper script, handshake, and armed state ----------

    [Fact]
    public void BuildScript_WithResidentParameters_EncodesPathsAndIncludesResidentLoop()
    {
        string bundle = Path.Combine(_machineRoot, "Sample.bundle");
        string signal = Path.Combine(_root, ".uninstall-arm-test.tmp");
        string script = ElevatedBundleRemover.BuildScript(bundle, SampleSlug, _pendingFile, signal, residentTimeoutSeconds: 3600);

        Assert.DoesNotContain("@@DATA@@", script);
        Assert.DoesNotContain("@@SLUG@@", script);
        Assert.DoesNotContain("@@PENDING@@", script);
        Assert.DoesNotContain("@@SIGNAL@@", script);
        Assert.DoesNotContain("@@RESIDENT_TIMEOUT@@", script);
        Assert.DoesNotContain(_pendingFile, script);
        Assert.DoesNotContain(signal, script);
        Assert.Contains(Convert.ToBase64String(Encoding.UTF8.GetBytes(_pendingFile)), script);
        Assert.Contains(Convert.ToBase64String(Encoding.UTF8.GetBytes(signal)), script);
        Assert.Contains("[int]3600", script);
        Assert.Contains("GetProcessesByName('Revit')", script);
        Assert.Contains("Write-ArmedSignal", script);
        Assert.Contains("Clear-PendingEntry", script);
        Assert.Contains("exit 16", script);
    }

    [Fact]
    public void TryParseArmedSignal_ValidatesFormatAndPositivePid()
    {
        Assert.True(ElevatedBundleRemover.TryParseArmedSignal("ARMED:12345", out int pid1));
        Assert.Equal(12345, pid1);

        Assert.True(ElevatedBundleRemover.TryParseArmedSignal("  ARMED:42 \r\n", out int pid2));
        Assert.Equal(42, pid2);

        Assert.False(ElevatedBundleRemover.TryParseArmedSignal(null, out _));
        Assert.False(ElevatedBundleRemover.TryParseArmedSignal("", out _));
        Assert.False(ElevatedBundleRemover.TryParseArmedSignal("ARMED:0", out _));
        Assert.False(ElevatedBundleRemover.TryParseArmedSignal("ARMED:-5", out _));
        Assert.False(ElevatedBundleRemover.TryParseArmedSignal("ARMED:abc", out _));
        Assert.False(ElevatedBundleRemover.TryParseArmedSignal("READY:100", out _));
    }

    [Fact]
    public void WaitForInitialPhaseOrArmed_DistinguishesExitArmedAndTimeout()
    {
        // Fast exit
        var exited = ElevatedBundleRemover.WaitForInitialPhaseOrArmed(
            _ => true,
            () => 0,
            () => null,
            timeoutMilliseconds: 500,
            pollIntervalMilliseconds: 10);
        Assert.Equal(ElevatedBundleRemover.InitialPhaseWaitState.Exited, exited.State);
        Assert.Equal(0, exited.ExitCode);

        // Armed signal on 2nd poll (returns immediately without waiting for timeout)
        int polls = 0;
        var armed = ElevatedBundleRemover.WaitForInitialPhaseOrArmed(
            _ => false,
            () => -1,
            () => ++polls >= 2 ? 4321 : (int?)null,
            timeoutMilliseconds: 5000,
            pollIntervalMilliseconds: 5);
        Assert.Equal(ElevatedBundleRemover.InitialPhaseWaitState.Armed, armed.State);
        Assert.Equal(4321, armed.ArmedPid);

        // Initial phase timeout with neither exit nor armed signal (hung helper)
        var timedOut = ElevatedBundleRemover.WaitForInitialPhaseOrArmed(
            ms => { System.Threading.Thread.Sleep(ms); return false; },
            () => -1,
            () => null,
            timeoutMilliseconds: 25,
            pollIntervalMilliseconds: 5);
        Assert.Equal(ElevatedBundleRemover.InitialPhaseWaitState.TimedOut, timedOut.State);
    }

    [Fact]
    public void RemoveForTests_HelperArmedAndManifestMissing_ReturnsArmedWithNullCompletionTask()
    {
        string bundle = CreateBundle();
        DateTimeOffset armedAt = new(2026, 12, 14, 18, 0, 0, TimeSpan.Zero);
        DateTimeOffset expiresAt = armedAt.AddHours(24);

        var result = ElevatedBundleRemover.RemoveForTests(
            bundle,
            SampleSlug,
            _machineRoot,
            "/test/powershell.exe",
            _ => throw new ElevatedBundleRemover.HelperArmedException(9876, armedAt, expiresAt),
            _ => PathState.Present,
            _ => PathState.Missing);

        Assert.Equal(ElevatedRemovalOutcome.Armed, result.Outcome);
        Assert.Equal(ElevatedRemovalBlockReason.Locked, result.BlockReason);
        Assert.Null(result.CompletionTask);
        Assert.Equal(9876, result.ArmedHelperPid);
        Assert.Equal(armedAt, result.ArmedAtUtc);
        Assert.Equal(expiresAt, result.ArmedExpiresAtUtc);
    }

    [Fact]
    public void RemoveForTests_HelperArmedButManifestStillPresent_FailsClosed()
    {
        string bundle = CreateBundle();
        DateTimeOffset armedAt = DateTimeOffset.UtcNow;

        var result = ElevatedBundleRemover.RemoveForTests(
            bundle,
            SampleSlug,
            _machineRoot,
            "/test/powershell.exe",
            _ => throw new ElevatedBundleRemover.HelperArmedException(9876, armedAt, armedAt.AddHours(24)),
            _ => PathState.Present,
            _ => PathState.Present);

        Assert.Equal(ElevatedRemovalOutcome.Failed, result.Outcome);
        Assert.Null(result.CompletionTask);
    }

    [Fact]
    public void RemoveForTests_HelperArmedAndFolderAlreadyGone_ReturnsRemoved()
    {
        string bundle = CreateBundle();
        DateTimeOffset armedAt = DateTimeOffset.UtcNow;

        var result = ElevatedBundleRemover.RemoveForTests(
            bundle,
            SampleSlug,
            _machineRoot,
            "/test/powershell.exe",
            _ => throw new ElevatedBundleRemover.HelperArmedException(9876, armedAt, armedAt.AddHours(24)),
            _ => PathState.Missing,
            _ => PathState.Missing);

        Assert.Equal(ElevatedRemovalOutcome.Removed, result.Outcome);
    }

    [Fact]
    public void PendingElevationSelector_ArmedAliveHidesButton_DeadOrExpiredOffersRecovery()
    {
        string bundle = CreateBundle();
        DateTimeOffset now = new(2026, 12, 14, 18, 0, 0, TimeSpan.Zero);
        var entry = new PendingUninstallEntry
        {
            Slug = SampleSlug,
            BundlePath = bundle,
            RequestedAtUtc = now.AddMinutes(-5),
            Reason = PendingUninstallReasons.Locked,
            ManifestRemoved = true,
            ArmedHelperPid = 5555,
            ArmedAtUtc = now.AddMinutes(-5),
            ArmedExpiresAtUtc = now.AddHours(23),
        };

        // Alive and within lifetime -> IsArmed = true, no button, honest armed copy
        var alive = Assert.Single(PendingElevationSelector.Evaluate(
            new[] { entry }, _machineRoot, helperAvailable: true, now, (_, _) => true));
        Assert.True(alive.IsArmed);
        Assert.False(alive.CanElevate);
        Assert.Equal(PendingUninstallMessages.ArmedCleanup, alive.StatusMessage);

        // Dead helper (reboot/logoff/killed) -> IsArmed = false, single recovery button offered
        var dead = Assert.Single(PendingElevationSelector.Evaluate(
            new[] { entry }, _machineRoot, helperAvailable: true, now, (_, _) => false));
        Assert.False(dead.IsArmed);
        Assert.True(dead.CanElevate);
        Assert.Contains(PendingUninstallMessages.CompleteUninstallButtonLabel, dead.StatusMessage);

        // Expired lifetime (24h elapsed) -> IsArmed = false, recovery button offered even if PID exists
        var expired = Assert.Single(PendingElevationSelector.Evaluate(
            new[] { entry }, _machineRoot, helperAvailable: true, now.AddHours(25), (_, _) => true));
        Assert.False(expired.IsArmed);
        Assert.True(expired.CanElevate);
    }

    [Fact]
    public void PendingUninstallStore_RoundTripsArmedMetadataAndReadsLegacyWithoutIt()
    {
        string bundle = CreateBundle();
        DateTimeOffset armedAt = new(2026, 12, 14, 18, 0, 0, TimeSpan.Zero);
        DateTimeOffset expiresAt = armedAt.AddHours(24);
        var entry = new PendingUninstallEntry
        {
            Slug = SampleSlug,
            BundlePath = bundle,
            RequestedAtUtc = armedAt,
            Reason = PendingUninstallReasons.Locked,
            ManifestRemoved = true,
            ArmedHelperPid = 7777,
            ArmedAtUtc = armedAt,
            ArmedExpiresAtUtc = expiresAt,
        };

        Assert.True(PendingUninstallStore.Save(_pendingFile, new[] { entry }));
        var loaded = Assert.Single(PendingUninstallStore.Load(_pendingFile));
        Assert.Equal(7777, loaded.ArmedHelperPid);
        Assert.Equal(armedAt, loaded.ArmedAtUtc);
        Assert.Equal(expiresAt, loaded.ArmedExpiresAtUtc);
    }

    // ---------- 1-click uninstall workflow ----------

    [Fact]
    public void OneClickUninstall_MachineBundleLockedByRevit_ArmsResidentHelperInOneStep()
    {
        string bundle = CreateBundle();
        DateTimeOffset armedAt = new(2026, 12, 14, 18, 0, 0, TimeSpan.Zero);
        int elevatedCalls = 0;

        var result = OneClickUninstallWorkflow.Execute(
            SampleSlug,
            new[] { _machineRoot },
            _machineRoot,
            _pendingFile,
            helperAvailable: true,
            uninstallLocal: (slug, roots, pendingPath) =>
            {
                var pendingEntry = Pending(bundle, slug);
                pendingEntry.Reason = PendingUninstallReasons.Permission;
                PendingUninstallStore.Add(pendingPath, new[] { pendingEntry });
                return new UninstallResult(
                    UninstallOutcome.PermissionDenied,
                    0,
                    1,
                    PendingUninstallMessages.Permission,
                    new[] { pendingEntry });
            },
            removeElevated: (dir, slug, root, pendingPath) =>
            {
                elevatedCalls++;
                Assert.Equal(_pendingFile, pendingPath);
                return new ElevatedRemovalResult(
                    ElevatedRemovalOutcome.Armed,
                    ElevatedRemovalBlockReason.Locked,
                    completionTask: null,
                    armedHelperPid: 4242,
                    armedAtUtc: armedAt,
                    armedExpiresAtUtc: armedAt.AddHours(24));
            });

        Assert.Equal(1, elevatedCalls);
        Assert.Equal(OneClickUninstallOutcome.Armed, result.Outcome);
        Assert.Null(result.CompletionTask);
        Assert.Equal(PendingUninstallMessages.ArmedCleanup, result.Message);

        var persisted = Assert.Single(PendingUninstallStore.Load(_pendingFile));
        Assert.True(persisted.ManifestRemoved);
        Assert.Equal(PendingUninstallReasons.Locked, persisted.Reason);
        Assert.Equal(4242, persisted.ArmedHelperPid);
    }

    [Fact]
    public void OneClickUninstall_MachineBundleUnlocked_RemovesImmediatelyAndClearsQueue()
    {
        string bundle = CreateBundle();
        int elevatedCalls = 0;

        var result = OneClickUninstallWorkflow.Execute(
            SampleSlug,
            new[] { _machineRoot },
            _machineRoot,
            _pendingFile,
            helperAvailable: true,
            uninstallLocal: (slug, roots, pendingPath) =>
            {
                var pendingEntry = Pending(bundle, slug);
                pendingEntry.Reason = PendingUninstallReasons.Permission;
                PendingUninstallStore.Add(pendingPath, new[] { pendingEntry });
                return new UninstallResult(
                    UninstallOutcome.PermissionDenied,
                    0,
                    1,
                    PendingUninstallMessages.Permission,
                    new[] { pendingEntry });
            },
            removeElevated: (_, _, _, _) =>
            {
                elevatedCalls++;
                return new ElevatedRemovalResult(ElevatedRemovalOutcome.Removed, ElevatedRemovalBlockReason.None);
            });

        Assert.Equal(1, elevatedCalls);
        Assert.Equal(OneClickUninstallOutcome.Removed, result.Outcome);
        Assert.Empty(PendingUninstallStore.Load(_pendingFile));
    }

    [Fact]
    public void OneClickUninstall_UacCancelledOnUntouchedMachineBundle_RollsBackPendingEntry()
    {
        string bundle = CreateBundle();

        var result = OneClickUninstallWorkflow.Execute(
            SampleSlug,
            new[] { _machineRoot },
            _machineRoot,
            _pendingFile,
            helperAvailable: true,
            uninstallLocal: (slug, roots, pendingPath) =>
            {
                var pendingEntry = Pending(bundle, slug);
                pendingEntry.Reason = PendingUninstallReasons.Permission;
                pendingEntry.ManifestRemoved = false;
                PendingUninstallStore.Add(pendingPath, new[] { pendingEntry });
                return new UninstallResult(
                    UninstallOutcome.PermissionDenied,
                    0,
                    1,
                    PendingUninstallMessages.Permission,
                    new[] { pendingEntry });
            },
            removeElevated: (_, _, _, _) =>
                new ElevatedRemovalResult(ElevatedRemovalOutcome.Cancelled, ElevatedRemovalBlockReason.None));

        Assert.Equal(OneClickUninstallOutcome.Cancelled, result.Outcome);
        Assert.Empty(PendingUninstallStore.Load(_pendingFile));
        Assert.Contains("cancelada", result.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void OneClickUninstall_PerUserBundleUnlocked_RemovesWithoutElevating()
    {
        string userRoot = Path.Combine(_root, "AppData", "Autodesk", "ApplicationPlugins");
        Directory.CreateDirectory(userRoot);
        string bundle = Path.Combine(userRoot, "Sample.bundle");
        Directory.CreateDirectory(bundle);
        File.WriteAllText(
            Path.Combine(bundle, PluginInventory.ProductFileName),
            $"{{\"productSlug\": \"{SampleSlug}\", \"version\": \"1.0.0\"}}");
        File.WriteAllText(Path.Combine(bundle, "PackageContents.xml"), "<ApplicationPackage Name=\"Sample\" />");

        int elevatedCalls = 0;
        var result = OneClickUninstallWorkflow.Execute(
            SampleSlug,
            new[] { userRoot },
            _machineRoot,
            _pendingFile,
            helperAvailable: true,
            removeElevated: (_, _, _, _) =>
            {
                elevatedCalls++;
                return new ElevatedRemovalResult(ElevatedRemovalOutcome.Removed, ElevatedRemovalBlockReason.None);
            });

        Assert.Equal(0, elevatedCalls);
        Assert.Equal(OneClickUninstallOutcome.Removed, result.Outcome);
        Assert.False(Directory.Exists(bundle));
    }

    [Fact]
    public void OneClickUninstall_HungHelperBeforeArming_PropagatesInProgressWithCompletionTask()
    {
        string bundle = CreateBundle();
        var tcs = new System.Threading.Tasks.TaskCompletionSource<bool>();

        var result = OneClickUninstallWorkflow.Execute(
            SampleSlug,
            new[] { _machineRoot },
            _machineRoot,
            _pendingFile,
            helperAvailable: true,
            uninstallLocal: (slug, roots, pendingPath) =>
            {
                var pendingEntry = Pending(bundle, slug);
                pendingEntry.Reason = PendingUninstallReasons.Permission;
                PendingUninstallStore.Add(pendingPath, new[] { pendingEntry });
                return new UninstallResult(
                    UninstallOutcome.PermissionDenied,
                    0,
                    1,
                    PendingUninstallMessages.Permission,
                    new[] { pendingEntry });
            },
            removeElevated: (_, _, _, _) =>
                new ElevatedRemovalResult(ElevatedRemovalOutcome.InProgress, ElevatedRemovalBlockReason.InProgress, tcs.Task));

        Assert.Equal(OneClickUninstallOutcome.InProgress, result.Outcome);
        Assert.Same(tcs.Task, result.CompletionTask);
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
    public void ReplayPending_NeverInvokesElevatedLauncher_WhileManualRouteDoes()
    {
        string bundle = CreateBundle();
        int launchCount = 0;
        var previousLauncher = ElevatedBundleRemover.ElevatedLauncher;
        var previousResolver = ElevatedBundleRemover.PowerShellPathResolver;
        try
        {
            ElevatedBundleRemover.PowerShellPathResolver = () => "/test/powershell.exe";
            ElevatedBundleRemover.ElevatedLauncher = _ =>
            {
                launchCount++;
                return 0;
            };

            // Positive control: the production manual administrator route invokes the shared hook.
            var manual = ElevatedBundleRemover.Remove(bundle, SampleSlug, _machineRoot);
            Assert.Equal(1, launchCount);
            Assert.Equal(ElevatedRemovalOutcome.Blocked, manual.Outcome);

            // Replay route: even on a permission failure, startup replay never invokes the shared hook.
            PendingUninstallStore.Save(_pendingFile, new[] { Pending(bundle) });
            var replay = PluginUninstaller.ReplayPending(
                new[] { _machineRoot },
                _pendingFile,
                deleteDirectory: _ => throw new UnauthorizedAccessException("ACL denied"));

            Assert.Equal(1, launchCount); // zero launches added by ReplayPending
            Assert.Equal(1, replay.StillPending);
        }
        finally
        {
            ElevatedBundleRemover.ElevatedLauncher = previousLauncher;
            ElevatedBundleRemover.PowerShellPathResolver = previousResolver;
        }
    }

    // ---------- Pending store reconciliation ----------

    [Fact]
    public void Reconcile_DropsResolvedFolderAndKeepsUnknownOrExisting()
    {
        string existing = CreateBundle("Existing.bundle");
        string unknown = CreateBundle("Unknown.bundle");
        string missing = Path.Combine(_machineRoot, "Gone.bundle");
        PendingUninstallStore.Save(_pendingFile, new[]
        {
            Pending(existing),
            Pending(unknown),
            Pending(missing),
        });

        var (kept, loadedCleanly) = PendingUninstallStore.ReconcileWithStatus(_pendingFile, path =>
        {
            if (string.Equals(path, existing, StringComparison.OrdinalIgnoreCase)) return PathState.Present;
            if (string.Equals(path, unknown, StringComparison.OrdinalIgnoreCase)) return PathState.Unknown;
            return PathState.Missing;
        });

        Assert.True(loadedCleanly);
        Assert.Equal(2, kept.Count);
        Assert.Contains(kept, e => e.BundlePath == existing);
        Assert.Contains(kept, e => e.BundlePath == unknown);
        Assert.DoesNotContain(kept, e => e.BundlePath == missing);
        Assert.Equal(2, PendingUninstallStore.Load(_pendingFile).Count);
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
        Assert.Null(entry.ArmedHelperPid);
        Assert.Null(entry.ArmedAtUtc);
        Assert.Null(entry.ArmedExpiresAtUtc);
        Assert.Equal(2, entry.Attempts);
    }
}
