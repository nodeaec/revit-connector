using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using NodeAec.Connector.Config;
using NodeAec.Connector.Diagnostics;
using NodeAec.Connector.Plugins;
using NodeAec.Connector.Storage;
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

    /// <summary>
    /// Reads a file that may still be held open by <see cref="ConnectorLog"/> on Windows.
    /// </summary>
    private static string ReadShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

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
        string bootstrap = Encoding.Unicode.GetString(Convert.FromBase64String(encoded));

        Assert.Contains("GZipStream", bootstrap);
        Assert.Contains(".([scriptblock]::Create($s))", bootstrap);
        Assert.DoesNotContain(bundle, bootstrap);
        Assert.DoesNotContain(SampleSlug, bootstrap);

        string script = ElevatedBundleRemover.DecodeBootstrapScript(bootstrap);
        Assert.Equal(ElevatedBundleRemover.BuildScript(bundle, SampleSlug), script);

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
    public void BuildStartInfo_WorstCaseInputs_StaysWellBelowWindowsCommandLineLimit()
    {
        // High-entropy worst-case valid inputs: 259-char Windows path (MAX_PATH), 100-char slug,
        // 32-char lowercase hex signal id, 24h resident timeout.
        string longFolder = "A1b2C3d4E5f6G7h8I9j0-K1l2M3n4O5p6Q7r8S9t0_U1v2W3x4Y5z6." +
                            "a9B8c7D6e5F4g3H2i1J0-k9L8m7N6o5P4q3R2s1T0_u9V8w7X6y5Z4." +
                            "m1N2o3P4q5R6s7T8u9V0-w1X2y3Z4a5B6c7D8e9F0_g1H2i3J4k5L6." +
                            "p9Q8r7S6t5U4v3W2x1Y0-z9A8b7C6d5E4f3G2h1I2j3K.bundle";
        string worstBundle = @"C:\ProgramData\Autodesk\ApplicationPlugins\" + longFolder;
        string worstSlug = "a1b2c3d4e-f5g6h7i8j-k9l0m1n2o-p3q4r5s6t-u7v8w9x0y-z1a2b3c4d-e5f6g7h8i-j9k0l1m2n-o3p4q5r6s-t7u8v9w0x1";
        string signalId = "9f8e7d6c5b4a3210fedcba9876543210";

        Assert.Equal(259, worstBundle.Length);
        Assert.Equal(100, worstSlug.Length);
        Assert.True(ProductSlugs.IsValid(worstSlug));

        ProcessStartInfo startInfo = ElevatedBundleRemover.BuildStartInfo(
            @"C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe",
            worstBundle,
            worstSlug,
            signalId,
            ElevatedBundleRemover.ResidentTimeoutSeconds);

        Assert.True(
            startInfo.Arguments.Length <= ElevatedBundleRemover.MaxArgumentsLength,
            $"Elevated helper Arguments length ({startInfo.Arguments.Length}) must stay <= {ElevatedBundleRemover.MaxArgumentsLength} (>2x headroom under Windows 32,767 limit).");
        Assert.DoesNotContain(worstBundle, startInfo.Arguments, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(worstSlug, startInfo.Arguments, StringComparison.OrdinalIgnoreCase);

        string encoded = startInfo.Arguments.Substring(
            startInfo.Arguments.IndexOf("-EncodedCommand ", StringComparison.Ordinal) + "-EncodedCommand ".Length).Trim();
        string bootstrap = Encoding.Unicode.GetString(Convert.FromBase64String(encoded));
        string decompressed = ElevatedBundleRemover.DecodeBootstrapScript(bootstrap);
        Assert.Equal(
            ElevatedBundleRemover.BuildScript(worstBundle, worstSlug, signalId, ElevatedBundleRemover.ResidentTimeoutSeconds),
            decompressed);
    }

    [Fact]
    public void BuildScript_WriteArmedSignal_GuardsAncestorsBeforeCreateDirectoryAndSetsRestrictedDacl()
    {
        string script = ElevatedBundleRemover.BuildScript(
            Path.Combine(_machineRoot, "Sample.bundle"),
            SampleSlug,
            "0123456789abcdef0123456789abcdef",
            residentTimeoutSeconds: 3600);

        int openDirFnIdx = script.IndexOf("function Open-GuardedDir", StringComparison.Ordinal);
        int newAclFnIdx = script.IndexOf("function New-SignalDirAcl", StringComparison.Ordinal);
        int verifySecFnIdx = script.IndexOf("function Test-SignalDirSecurity", StringComparison.Ordinal);
        int ensureFnIdx = script.IndexOf("function Ensure-GuardedDir", StringComparison.Ordinal);
        int writeFnIdx = script.IndexOf("function Write-ArmedSignal", StringComparison.Ordinal);
        Assert.True(openDirFnIdx >= 0 && newAclFnIdx > openDirFnIdx && verifySecFnIdx > newAclFnIdx && ensureFnIdx > verifySecFnIdx && writeFnIdx > ensureFnIdx);

        // Open-GuardedDir must pass a parenthesized decimal [uint32] cast (PS 5.1 rejects bare 0x80000000 as negative Int32).
        string openDirBody = script.Substring(openDirFnIdx, newAclFnIdx - openDirFnIdx);
        Assert.Contains("Open-Guard $path $true ([uint32]2147483648)", openDirBody);
        Assert.DoesNotContain("0x80000000", openDirBody, StringComparison.OrdinalIgnoreCase);

        // Inside Ensure-GuardedDir: Open-GuardedDir runs before CreateDirectory, and both branches converge
        // onto SetAccessControl + Test-SignalDirSecurity after holding the guarded directory handle.
        string ensureBody = script.Substring(ensureFnIdx, writeFnIdx - ensureFnIdx);
        int openInEnsure = ensureBody.IndexOf("Open-GuardedDir", StringComparison.Ordinal);
        int createInEnsure = ensureBody.IndexOf("CreateDirectory", StringComparison.Ordinal);
        int reopenAfterCreate = ensureBody.IndexOf("Open-GuardedDir", createInEnsure, StringComparison.Ordinal);
        int setAclInEnsure = ensureBody.IndexOf("SetAccessControl($path, $acl)", StringComparison.Ordinal);
        int verifyInEnsure = ensureBody.IndexOf("Test-SignalDirSecurity $path", StringComparison.Ordinal);
        Assert.True(openInEnsure >= 0 && createInEnsure > openInEnsure,
            "Ensure-GuardedDir must open/validate reparse attributes before calling CreateDirectory.");
        Assert.True(reopenAfterCreate > createInEnsure,
            "Ensure-GuardedDir must reopen and validate the directory guard immediately after CreateDirectory.");
        Assert.True(setAclInEnsure > reopenAfterCreate,
            "Ensure-GuardedDir must apply SetAccessControl after both existing and CreateDirectory paths converge.");
        Assert.True(verifyInEnsure > setAclInEnsure,
            "Ensure-GuardedDir must verify final owner and DACL (fail-closed) after SetAccessControl.");

        // Inside Write-ArmedSignal: %ProgramData% -> NodeAec -> uninstall-signals (with ACL) -> CreateFileW.
        int endWriteFnIdx = script.IndexOf("function Exit-ForWin32", writeFnIdx, StringComparison.Ordinal);
        string writeBody = script.Substring(writeFnIdx, endWriteFnIdx - writeFnIdx);
        int guardProgramData = writeBody.IndexOf("Open-GuardedDir $programData", StringComparison.Ordinal);
        int guardNodeAec = writeBody.IndexOf("Ensure-GuardedDir $nodeAecDir", StringComparison.Ordinal);
        int guardSignalDir = writeBody.IndexOf("Ensure-GuardedDir $signalDir $dirGuards (New-SignalDirAcl)", StringComparison.Ordinal);
        int createFile = writeBody.IndexOf("CreateFileW", StringComparison.Ordinal);
        Assert.True(guardProgramData >= 0, "Write-ArmedSignal must guard %ProgramData% first.");
        Assert.True(guardNodeAec > guardProgramData, "NodeAec must be guarded after %ProgramData%.");
        Assert.True(guardSignalDir > guardNodeAec, "uninstall-signals must be guarded/ACL-hardened after NodeAec.");
        Assert.True(createFile > guardSignalDir, "Signal file must be created only after all directory guards succeed.");
        Assert.DoesNotContain("[IO.Directory]::CreateDirectory($signalDir)", writeBody);

        // Explicit DACL + trusted owner: disables inheritance, sets Administrators owner, grants FullControl to SYSTEM & Administrators, ReadAndExecute only to Users.
        string newAclBody = script.Substring(newAclFnIdx, verifySecFnIdx - newAclFnIdx);
        Assert.Contains("SetOwner([Security.Principal.SecurityIdentifier]::new([Security.Principal.WellKnownSidType]::BuiltinAdministratorsSid, $null))", newAclBody);
        Assert.Contains("SetAccessRuleProtection($true, $false)", newAclBody);
        Assert.Contains("WellKnownSidType]::LocalSystemSid, [Security.AccessControl.FileSystemRights]::FullControl", newAclBody);
        Assert.Contains("WellKnownSidType]::BuiltinAdministratorsSid, [Security.AccessControl.FileSystemRights]::FullControl", newAclBody);
        Assert.Contains("WellKnownSidType]::BuiltinUsersSid, [Security.AccessControl.FileSystemRights]::ReadAndExecute", newAclBody);

        // Post-ACL security verification rejects unprotected DACLs, untrusted owners, inherited/deny ACEs, extra Users rights, or foreign SIDs.
        string verifySecBody = script.Substring(verifySecFnIdx, ensureFnIdx - verifySecFnIdx);
        Assert.Contains("GetAccessControl($path)", verifySecBody);
        Assert.Contains("AreAccessRulesProtected", verifySecBody);
        Assert.Contains("GetOwner([Security.Principal.SecurityIdentifier])", verifySecBody);
        Assert.Contains("$owner.Equals($sysSid)", verifySecBody);
        Assert.Contains("$owner.Equals($adminSid)", verifySecBody);
        Assert.Contains("$r.IsInherited", verifySecBody);
        Assert.Contains("FileSystemRights]::ReadAndExecute", verifySecBody);
        Assert.Contains("FileSystemRights]::Synchronize", verifySecBody);
        Assert.Contains("return ($hasSys -and $hasAdmin -and $hasUsers)", verifySecBody);

        // CREATE_NEW (1) + FILE_FLAG_OPEN_REPARSE_POINT (0x00200000) + nNumberOfLinks == 1 preserved.
        Assert.Contains("[uint32]1, [uint32]0x00200000", writeBody);
        Assert.Contains("[BitConverter]::ToUInt32($info, 40)", writeBody);
        Assert.Contains("$nLinks -ne 1", writeBody);
    }

    [Fact]
    public void BuildScript_NeverUsesHighBitHexLiteralsThatBreakPowerShell51UInt32Binding()
    {
        string script = ElevatedBundleRemover.BuildScript(
            Path.Combine(_machineRoot, "Sample.bundle"),
            SampleSlug,
            "0123456789abcdef0123456789abcdef",
            residentTimeoutSeconds: 3600);

        // Windows PowerShell 5.1 parses 8-digit hex literals >= 0x80000000 as negative Int32,
        // which throws ParameterBindingArgumentTransformationException when bound to [uint32].
        MatchCollection highBitHex = Regex.Matches(script, @"0[xX][89a-fA-F][0-9a-fA-F]{7}\b");
        Assert.Empty(highBitHex);

        // Command-mode calls to Open-Guard must never pass an unparenthesized [uint32] cast (PS 5.1 parses it as a string).
        MatchCollection unparenthesizedCast = Regex.Matches(script, @"Open-Guard\s+\S+\s+\S+\s+\[uint32\]");
        Assert.Empty(unparenthesizedCast);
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

    [Fact]
    public void RemoveForTests_Win32LaunchFailure_LogsNativeErrorCodeAndReturnsLaunchFailed()
    {
        string bundle = CreateBundle();
        string logDir = Path.Combine(_root, "launch-log");
        Directory.CreateDirectory(logDir);
        LeaseStorage.SetCustomBasePath(logDir);
        try
        {
            var result = ElevatedBundleRemover.RemoveForTests(
                bundle,
                SampleSlug,
                _machineRoot,
                "/test/powershell.exe",
                _ => throw new Win32Exception(206, $"The filename or extension is too long for {bundle}\r\nextra line"),
                _ => PathState.Present,
                _ => PathState.Present);

            Assert.Equal(ElevatedRemovalOutcome.Failed, result.Outcome);
            Assert.Equal(ElevatedRemovalBlockReason.LaunchFailed, result.BlockReason);
            Assert.Equal(206, result.LaunchErrorCode);

            string logText = ReadShared(ConnectorLog.GetLogFilePath());
            Assert.Contains("NativeErrorCode=206", logText);
            Assert.Contains("Sample.bundle", logText);
            Assert.Contains("The filename or extension is too long", logText);
            Assert.DoesNotContain(bundle, logText);

            string uiMessage = PendingUninstallMessages.ForElevatedFailure(result);
            Assert.Contains("206", uiMessage);
            Assert.Contains("auxiliar de desinstalação", uiMessage, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(":\\", uiMessage);
            Assert.DoesNotContain("http", uiMessage, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            LeaseStorage.SetCustomBasePath(null);
        }
    }

    [Fact]
    public void OneClickUninstall_HelperLaunchFailure_ReturnsFailedWithActionablePtBrMessage()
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
                var entry = Pending(bundle, slug);
                entry.Reason = PendingUninstallReasons.Permission;
                PendingUninstallStore.Add(pendingPath, new[] { entry });
                return new UninstallResult(
                    UninstallOutcome.PermissionDenied,
                    0,
                    1,
                    PendingUninstallMessages.Permission,
                    new[] { entry });
            },
            removeElevated: (_, _, _, _) =>
                new ElevatedRemovalResult(
                    ElevatedRemovalOutcome.Failed,
                    ElevatedRemovalBlockReason.LaunchFailed,
                    launchErrorCode: 206));

        Assert.Equal(OneClickUninstallOutcome.Failed, result.Outcome);
        Assert.Contains("206", result.Message);
        Assert.Contains("auxiliar de desinstalação", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.NotEqual(PendingUninstallMessages.UnconfirmedOutcome, result.Message);
        Assert.Single(PendingUninstallStore.Load(_pendingFile));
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
            PendingUninstallMessages.HelperLaunchFailed,
            PendingUninstallMessages.ForElevatedFailure(new ElevatedRemovalResult(ElevatedRemovalOutcome.Failed, ElevatedRemovalBlockReason.LaunchFailed, launchErrorCode: 206)),
            PendingUninstallMessages.ForElevatedFailure(new ElevatedRemovalResult(ElevatedRemovalOutcome.Failed, ElevatedRemovalBlockReason.LaunchFailed)),
            PendingUninstallMessages.UnconfirmedOutcome,
            PendingUninstallMessages.Rejected,
            PendingUninstallMessages.RejectedDisabled,
        };

        foreach (string msg in messages)
        {
            Assert.DoesNotContain("Remover como administrador", msg, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("como administrador", msg, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("manualmente", msg, StringComparison.OrdinalIgnoreCase);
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
    public void BuildScript_WithResidentParameters_UsesFixedProgramDataSignalAndNoPendingPath()
    {
        string bundle = Path.Combine(_machineRoot, "Sample.bundle");
        string signalId = "0123456789abcdef0123456789abcdef";
        string script = ElevatedBundleRemover.BuildScript(bundle, SampleSlug, signalId, residentTimeoutSeconds: 3600);

        Assert.DoesNotContain("@@DATA@@", script);
        Assert.DoesNotContain("@@SLUG@@", script);
        Assert.DoesNotContain("@@SIGNAL_ID@@", script);
        Assert.DoesNotContain("@@RESIDENT_TIMEOUT@@", script);
        Assert.DoesNotContain("@@PENDING@@", script);
        Assert.DoesNotContain("Clear-PendingEntry", script);
        Assert.Contains(signalId, script);
        Assert.Contains("[int]3600", script);
        Assert.Contains("GetProcessesByName('Revit')", script);
        Assert.Contains("Write-ArmedSignal", script);
        Assert.Contains("Test-PostManifestLockWin32", script);
        Assert.Contains("$code -eq 5", script);
        Assert.Contains("[BitConverter]::ToUInt32($info, 40)", script);
        Assert.Contains("exit 16", script);

        // Arbitrary user path passed as signalId must be rejected and dropped to empty string.
        string injectedPath = @"C:\Windows\System32\evil.txt";
        string sanitizedScript = ElevatedBundleRemover.BuildScript(bundle, SampleSlug, injectedPath, residentTimeoutSeconds: 3600);
        Assert.DoesNotContain(injectedPath, sanitizedScript);
        Assert.Contains("$signalId = ''", sanitizedScript);
    }

    [Fact]
    public void TryValidateSignalTarget_RejectsArbitraryPathsHardlinksPreExistingFilesAndSymlinkAncestors()
    {
        string fakeProgramData = Path.Combine(_root, "FakeProgramData");
        Directory.CreateDirectory(fakeProgramData);
        string validId = "abcdef0123456789abcdef0123456789";

        Assert.True(ElevatedBundleRemover.TryValidateSignalTarget(fakeProgramData, validId, out string? resolved));
        Assert.NotNull(resolved);
        Assert.EndsWith(validId + ".armed", resolved!, StringComparison.Ordinal);

        // Invalid tokens / traversal / arbitrary paths
        Assert.False(ElevatedBundleRemover.TryValidateSignalTarget(fakeProgramData, "../../etc/passwd", out _));
        Assert.False(ElevatedBundleRemover.TryValidateSignalTarget(fakeProgramData, "ABCDEF0123456789ABCDEF0123456789", out _));
        Assert.False(ElevatedBundleRemover.TryValidateSignalTarget(fakeProgramData, "short", out _));
        Assert.False(ElevatedBundleRemover.TryValidateSignalTarget(fakeProgramData, Path.Combine(_root, "signal.tmp"), out _));

        // Hardlink rejected (nNumberOfLinks > 1)
        Assert.False(ElevatedBundleRemover.TryValidateSignalTarget(fakeProgramData, validId, out _, rejectExisting: false, observedLinkCount: 2));

        // Pre-existing file rejected when rejectExisting == true (mirrors CREATE_NEW)
        string signalDir = Path.Combine(fakeProgramData, "NodeAec", "uninstall-signals");
        Directory.CreateDirectory(signalDir);
        File.WriteAllText(resolved!, "preexisting");
        Assert.False(ElevatedBundleRemover.TryValidateSignalTarget(fakeProgramData, validId, out _, rejectExisting: true));

        // Symlinked/junction ancestor rejected
        string linkRoot = Path.Combine(_root, "LinkProgramData");
        Directory.CreateDirectory(linkRoot);
        string decoyTarget = Path.Combine(_root, "DecoyTarget");
        Directory.CreateDirectory(decoyTarget);
        Directory.CreateSymbolicLink(Path.Combine(linkRoot, "NodeAec"), decoyTarget);
        Assert.False(ElevatedBundleRemover.TryValidateSignalTarget(linkRoot, validId, out _));
    }

    [Fact]
    public void ShouldArmResidentForError_TreatsWin32FiveAndLocksAsArmableOnlyAfterManifestWithRevitRunning()
    {
        // Mapped DLL in Revit -> STATUS_CANNOT_DELETE -> Win32 5, plus 32/33/145/1314
        Assert.True(ElevatedBundleRemover.ShouldArmResidentForError(5, manifestRemoved: true, revitRunning: true));
        Assert.True(ElevatedBundleRemover.ShouldArmResidentForError(32, manifestRemoved: true, revitRunning: true));
        Assert.True(ElevatedBundleRemover.ShouldArmResidentForError(33, manifestRemoved: true, revitRunning: true));
        Assert.True(ElevatedBundleRemover.ShouldArmResidentForError(145, manifestRemoved: true, revitRunning: true));
        Assert.True(ElevatedBundleRemover.ShouldArmResidentForError(1314, manifestRemoved: true, revitRunning: true));

        // Before manifest removal or when Revit is not running: never arm (preserve real ACL refusal)
        Assert.False(ElevatedBundleRemover.ShouldArmResidentForError(5, manifestRemoved: false, revitRunning: true));
        Assert.False(ElevatedBundleRemover.ShouldArmResidentForError(5, manifestRemoved: true, revitRunning: false));
        Assert.False(ElevatedBundleRemover.ShouldArmResidentForError(32, manifestRemoved: true, revitRunning: false));
        Assert.False(ElevatedBundleRemover.ShouldArmResidentForError(2, manifestRemoved: true, revitRunning: true));

        // Short retry after Revit exits covers transient DLL unmapping (5, 32, 33, 145)
        Assert.True(ElevatedBundleRemover.ShouldRetryAfterRevitExit(5));
        Assert.True(ElevatedBundleRemover.ShouldRetryAfterRevitExit(32));
        Assert.True(ElevatedBundleRemover.ShouldRetryAfterRevitExit(33));
        Assert.True(ElevatedBundleRemover.ShouldRetryAfterRevitExit(145));
        Assert.False(ElevatedBundleRemover.ShouldRetryAfterRevitExit(2));
    }

    [Fact]
    public void RemoveForTests_HelperTimedOutAfterManifestRemoved_ReturnsArmedWithNullCompletionTask()
    {
        string bundle = CreateBundle();
        var tcs = new System.Threading.Tasks.TaskCompletionSource<bool>();

        var result = ElevatedBundleRemover.RemoveForTests(
            bundle,
            SampleSlug,
            _machineRoot,
            "/test/powershell.exe",
            _ => throw new ElevatedBundleRemover.HelperStillRunningException("timeout", tcs.Task, null, helperPid: 7331),
            _ => PathState.Present,
            _ => PathState.Missing);

        Assert.Equal(ElevatedRemovalOutcome.Armed, result.Outcome);
        Assert.Equal(ElevatedRemovalBlockReason.Locked, result.BlockReason);
        Assert.Null(result.CompletionTask);
        Assert.Equal(7331, result.ArmedHelperPid);
        Assert.NotNull(result.ArmedAtUtc);
        Assert.NotNull(result.ArmedExpiresAtUtc);
    }

    [Fact]
    public void RemoveForTests_HelperTimedOutAfterFolderRemoved_ReturnsRemoved()
    {
        string bundle = CreateBundle();
        var tcs = new System.Threading.Tasks.TaskCompletionSource<bool>();

        var result = ElevatedBundleRemover.RemoveForTests(
            bundle,
            SampleSlug,
            _machineRoot,
            "/test/powershell.exe",
            _ => throw new ElevatedBundleRemover.HelperStillRunningException("timeout", tcs.Task, null, helperPid: 7331),
            _ => PathState.Missing,
            _ => PathState.Missing);

        Assert.Equal(ElevatedRemovalOutcome.Removed, result.Outcome);
        Assert.Null(result.CompletionTask);
    }

    [Fact]
    public void EvaluateProcessLiveness_HandlesRunningExitedRecycledAndAccessDenied()
    {
        DateTimeOffset armedAt = new(2026, 12, 14, 18, 0, 0, TimeSpan.Zero);

        // Matching powershell process started near armedAt -> alive
        Assert.True(PendingElevationSelector.EvaluateProcessLiveness(
            PendingElevationSelector.ProcessInspectionResult.Running("powershell", armedAt.AddSeconds(15)),
            armedAt));

        // Missing or exited -> dead
        Assert.False(PendingElevationSelector.EvaluateProcessLiveness(
            PendingElevationSelector.ProcessInspectionResult.NotFound(),
            armedAt));

        // Recycled PID belonging to a different executable -> dead
        Assert.False(PendingElevationSelector.EvaluateProcessLiveness(
            PendingElevationSelector.ProcessInspectionResult.Running("notepad", armedAt.AddSeconds(10)),
            armedAt));

        // Recycled PID belonging to an unrelated powershell started hours away -> dead
        Assert.False(PendingElevationSelector.EvaluateProcessLiveness(
            PendingElevationSelector.ProcessInspectionResult.Running("powershell", armedAt.AddHours(2)),
            armedAt));

        // Elevated / different-admin process denying query -> degrades safely to alive (bounded by ArmedExpiresAtUtc)
        Assert.True(PendingElevationSelector.EvaluateProcessLiveness(
            PendingElevationSelector.ProcessInspectionResult.FromAccessDenied(),
            armedAt));

        // PowerShell process where only StartTime is access-denied -> degrades safely to alive
        Assert.True(PendingElevationSelector.EvaluateProcessLiveness(
            PendingElevationSelector.ProcessInspectionResult.Running("powershell", startTimeUtc: null, startTimeAccessDenied: true),
            armedAt));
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
    public void OneClickUninstall_TwoMachineCopies_OneRemovedSecondCancelled_ReportsPartialNotCancelled()
    {
        string bundleA = CreateBundle("SampleA.bundle");
        string bundleB = CreateBundle("SampleB.bundle");
        int call = 0;

        var result = OneClickUninstallWorkflow.Execute(
            SampleSlug,
            new[] { _machineRoot },
            _machineRoot,
            _pendingFile,
            helperAvailable: true,
            uninstallLocal: (slug, roots, pendingPath) =>
            {
                var entryA = Pending(bundleA, slug);
                entryA.Reason = PendingUninstallReasons.Permission;
                var entryB = Pending(bundleB, slug);
                entryB.Reason = PendingUninstallReasons.Permission;
                PendingUninstallStore.Add(pendingPath, new[] { entryA, entryB });
                return new UninstallResult(
                    UninstallOutcome.PermissionDenied,
                    0,
                    2,
                    PendingUninstallMessages.Permission,
                    new[] { entryA, entryB });
            },
            removeElevated: (dir, _, _, _) =>
            {
                call++;
                return call == 1
                    ? new ElevatedRemovalResult(ElevatedRemovalOutcome.Removed, ElevatedRemovalBlockReason.None)
                    : new ElevatedRemovalResult(ElevatedRemovalOutcome.Cancelled, ElevatedRemovalBlockReason.None);
            });

        Assert.Equal(OneClickUninstallOutcome.PendingRecovery, result.Outcome);
        Assert.Equal(1, result.RemovedCount);
        Assert.Equal(PendingUninstallMessages.PartialRemovalCancelled, result.Message);
        Assert.DoesNotContain("Nenhuma alteração foi feita", result.Message);
        Assert.Empty(PendingUninstallStore.Load(_pendingFile));
    }

    [Fact]
    public void OneClickUninstall_PerUserRemovedAndMachineCancelled_ReportsPartialNotRemoved()
    {
        string machineBundle = CreateBundle("SampleMachine.bundle");

        var result = OneClickUninstallWorkflow.Execute(
            SampleSlug,
            new[] { _machineRoot },
            _machineRoot,
            _pendingFile,
            helperAvailable: true,
            uninstallLocal: (slug, roots, pendingPath) =>
            {
                var entry = Pending(machineBundle, slug);
                entry.Reason = PendingUninstallReasons.Permission;
                PendingUninstallStore.Add(pendingPath, new[] { entry });
                return new UninstallResult(
                    UninstallOutcome.PermissionDenied,
                    removedCount: 1,
                    pendingCount: 1,
                    PendingUninstallMessages.Permission,
                    new[] { entry });
            },
            removeElevated: (_, _, _, _) =>
                new ElevatedRemovalResult(ElevatedRemovalOutcome.Cancelled, ElevatedRemovalBlockReason.None));

        Assert.Equal(OneClickUninstallOutcome.PendingRecovery, result.Outcome);
        Assert.Equal(1, result.RemovedCount);
        Assert.Equal(PendingUninstallMessages.PartialRemovalCancelled, result.Message);
        Assert.Empty(PendingUninstallStore.Load(_pendingFile));
    }

    [Fact]
    public void OneClickUninstall_PreExistingPendingEntry_UacCancelledDoesNotDeleteIt()
    {
        string bundle = CreateBundle();
        var preExisting = Pending(bundle, SampleSlug);
        preExisting.Reason = PendingUninstallReasons.Permission;
        preExisting.ManifestRemoved = true;
        preExisting.Attempts = 2;
        Assert.True(PendingUninstallStore.Save(_pendingFile, new[] { preExisting }));

        var result = OneClickUninstallWorkflow.Execute(
            SampleSlug,
            new[] { _machineRoot },
            _machineRoot,
            _pendingFile,
            helperAvailable: true,
            uninstallLocal: (slug, roots, pendingPath) =>
            {
                // Local uninstall returns a fresh unmerged entry with ManifestRemoved = false.
                var fresh = Pending(bundle, slug);
                fresh.Reason = PendingUninstallReasons.Permission;
                fresh.ManifestRemoved = false;
                PendingUninstallStore.Add(pendingPath, new[] { fresh });
                return new UninstallResult(
                    UninstallOutcome.PermissionDenied,
                    0,
                    1,
                    PendingUninstallMessages.Permission,
                    new[] { fresh });
            },
            removeElevated: (_, _, _, _) =>
                new ElevatedRemovalResult(ElevatedRemovalOutcome.Cancelled, ElevatedRemovalBlockReason.None));

        Assert.Equal(OneClickUninstallOutcome.PendingRecovery, result.Outcome);
        var kept = Assert.Single(PendingUninstallStore.Load(_pendingFile));
        Assert.True(kept.ManifestRemoved);
        Assert.Equal(2, kept.Attempts);
    }

    [Fact]
    public void OneClickUninstall_PreExistingArmedHelperAlive_DoesNotTriggerSecondUac()
    {
        string bundle = CreateBundle();
        DateTimeOffset now = new(2026, 12, 14, 18, 0, 0, TimeSpan.Zero);
        var preExisting = Pending(bundle, SampleSlug);
        preExisting.Reason = PendingUninstallReasons.Locked;
        preExisting.ManifestRemoved = true;
        preExisting.ArmedHelperPid = 8888;
        preExisting.ArmedAtUtc = now.AddMinutes(-2);
        preExisting.ArmedExpiresAtUtc = now.AddHours(23);
        Assert.True(PendingUninstallStore.Save(_pendingFile, new[] { preExisting }));

        int elevatedCalls = 0;
        var result = OneClickUninstallWorkflow.Execute(
            SampleSlug,
            new[] { _machineRoot },
            _machineRoot,
            _pendingFile,
            helperAvailable: true,
            uninstallLocal: (slug, roots, pendingPath) =>
            {
                // Fresh unmerged entry without armed fields (simulating another session).
                var fresh = Pending(bundle, slug);
                fresh.Reason = PendingUninstallReasons.Permission;
                PendingUninstallStore.Add(pendingPath, new[] { fresh });
                return new UninstallResult(
                    UninstallOutcome.PermissionDenied,
                    0,
                    1,
                    PendingUninstallMessages.Permission,
                    new[] { fresh });
            },
            removeElevated: (_, _, _, _) =>
            {
                elevatedCalls++;
                return new ElevatedRemovalResult(ElevatedRemovalOutcome.Removed, ElevatedRemovalBlockReason.None);
            },
            now: now,
            isProcessAlive: (pid, _) => pid == 8888);

        Assert.Equal(0, elevatedCalls);
        Assert.Equal(OneClickUninstallOutcome.Armed, result.Outcome);
        Assert.Equal(PendingUninstallMessages.ArmedCleanup, result.Message);
    }

    [Fact]
    public void OneClickUninstall_HelperUnavailable_ReturnsHelperUnavailableMessage()
    {
        string bundle = CreateBundle();
        int elevatedCalls = 0;

        var result = OneClickUninstallWorkflow.Execute(
            SampleSlug,
            new[] { _machineRoot },
            _machineRoot,
            _pendingFile,
            helperAvailable: false,
            uninstallLocal: (slug, roots, pendingPath) =>
            {
                var entry = Pending(bundle, slug);
                entry.Reason = PendingUninstallReasons.Permission;
                PendingUninstallStore.Add(pendingPath, new[] { entry });
                return new UninstallResult(
                    UninstallOutcome.PermissionDenied,
                    0,
                    1,
                    PendingUninstallMessages.Permission,
                    new[] { entry });
            },
            removeElevated: (_, _, _, _) =>
            {
                elevatedCalls++;
                return new ElevatedRemovalResult(ElevatedRemovalOutcome.Removed, ElevatedRemovalBlockReason.None);
            });

        Assert.Equal(0, elevatedCalls);
        Assert.Equal(OneClickUninstallOutcome.PendingRecovery, result.Outcome);
        Assert.Equal(PendingUninstallMessages.HelperUnavailable, result.Message);
    }

    [Fact]
    public void PendingUninstallStore_Add_PreservesAndUpdatesArmedMetadata()
    {
        string bundle = CreateBundle();
        DateTimeOffset armedAt = new(2026, 12, 14, 18, 0, 0, TimeSpan.Zero);
        var armed = Pending(bundle, SampleSlug);
        armed.ManifestRemoved = true;
        armed.ArmedHelperPid = 5151;
        armed.ArmedAtUtc = armedAt;
        armed.ArmedExpiresAtUtc = armedAt.AddHours(24);
        Assert.True(PendingUninstallStore.Add(_pendingFile, new[] { armed }));

        // Adding a fresh unmerged entry preserves existing armed metadata.
        var unmerged = Pending(bundle, SampleSlug);
        unmerged.Reason = PendingUninstallReasons.Permission;
        Assert.True(PendingUninstallStore.Add(_pendingFile, new[] { unmerged }));

        var kept = Assert.Single(PendingUninstallStore.Load(_pendingFile));
        Assert.Equal(5151, kept.ArmedHelperPid);
        Assert.Equal(armedAt, kept.ArmedAtUtc);
        Assert.True(kept.ManifestRemoved);

        // Adding an entry with a new ArmedHelperPid updates the armed metadata.
        var reArmed = Pending(bundle, SampleSlug);
        reArmed.ArmedHelperPid = 6262;
        reArmed.ArmedAtUtc = armedAt.AddMinutes(10);
        reArmed.ArmedExpiresAtUtc = armedAt.AddHours(24).AddMinutes(10);
        Assert.True(PendingUninstallStore.Add(_pendingFile, new[] { reArmed }));

        var updated = Assert.Single(PendingUninstallStore.Load(_pendingFile));
        Assert.Equal(6262, updated.ArmedHelperPid);
    }

    [Fact]
    public void ReplayPending_ClearsExpiredArmedMetadataWithoutDroppingEntry()
    {
        string bundle = CreateBundle();
        DateTimeOffset expiredAt = DateTimeOffset.UtcNow.AddHours(-2);
        var entry = Pending(bundle, SampleSlug);
        entry.ManifestRemoved = true;
        entry.Reason = PendingUninstallReasons.Locked;
        entry.ArmedHelperPid = 999999;
        entry.ArmedAtUtc = expiredAt.AddHours(-24);
        entry.ArmedExpiresAtUtc = expiredAt;
        Assert.True(PendingUninstallStore.Save(_pendingFile, new[] { entry }));

        var (_, remaining, _) = PluginUninstaller.ReplayPending(
            new[] { _machineRoot },
            _pendingFile,
            deleteDirectory: _ => throw new IOException("locked"),
            deleteFile: _ => throw new IOException("locked"));

        Assert.Equal(1, remaining);
        var persisted = Assert.Single(PendingUninstallStore.Load(_pendingFile));
        Assert.Null(persisted.ArmedHelperPid);
        Assert.Null(persisted.ArmedAtUtc);
        Assert.Null(persisted.ArmedExpiresAtUtc);
        Assert.True(persisted.ManifestRemoved);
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
