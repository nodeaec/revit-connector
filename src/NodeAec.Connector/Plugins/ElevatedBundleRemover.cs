using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using NodeAec.Connector.Config;
using NodeAec.Connector.Diagnostics;

namespace NodeAec.Connector.Plugins;

/// <summary>How an elevated removal attempt ended.</summary>
internal enum ElevatedRemovalOutcome
{
    /// <summary>The bundle folder (or its <c>PackageContents.xml</c>) was observed missing afterwards.</summary>
    Removed,

    /// <summary>The manifest was observed missing but the folder still exists; the plugin no longer loads.</summary>
    Disabled,

    /// <summary>The bundle is still installed and the helper reported or implied a blocker.</summary>
    Blocked,

    /// <summary>The user declined the Windows UAC prompt; nothing was changed.</summary>
    Cancelled,

    /// <summary>The request was refused before elevation (outside the machine root, reparse point, no helper).</summary>
    Rejected,

    /// <summary>The helper could not run or its result could not be verified.</summary>
    Failed,
}

/// <summary>Why the elevated helper could not finish a removal.</summary>
internal enum ElevatedRemovalBlockReason
{
    /// <summary>No blocker was identified.</summary>
    None,

    /// <summary>The operation needs administrator permission (ACL denial).</summary>
    PermissionDenied,

    /// <summary>A file is still in use (loaded DLL or open handle).</summary>
    Locked,

    /// <summary>The helper did not report a recognised cause.</summary>
    Unknown,
}

/// <summary>Outcome of one elevated bundle removal.</summary>
internal sealed class ElevatedRemovalResult
{
    /// <summary>Creates a result.</summary>
    /// <param name="outcome">How the attempt ended.</param>
    /// <param name="blockReason">Cause of a failed/partial attempt, when known.</param>
    public ElevatedRemovalResult(ElevatedRemovalOutcome outcome, ElevatedRemovalBlockReason blockReason)
    {
        Outcome = outcome;
        BlockReason = blockReason;
    }

    /// <summary>How the attempt ended.</summary>
    public ElevatedRemovalOutcome Outcome { get; }

    /// <summary>Cause of a failed/partial attempt, when known.</summary>
    public ElevatedRemovalBlockReason BlockReason { get; }
}

/// <summary>
/// Removes one partner bundle from <c>%ProgramData%\Autodesk\ApplicationPlugins</c> through an
/// elevated, OS-provided Windows PowerShell process. Used only after an explicit user action
/// ("Remover como administrador"); <see cref="PluginUninstaller.ReplayPending"/> never elevates.
/// <para>
/// The helper executable is fixed to the OS system folder and is never resolved from
/// <c>PATH</c>. The script is a fixed template passed with <c>-EncodedCommand</c>; the bundle path
/// and the expected product slug are the only data and are separately base64-encoded into
/// single-quoted literals, so quoting cannot inject PowerShell code. The script derives
/// <c>%ProgramData%</c> from the OS special folder, revalidates that the target is a strict direct
/// <c>*.bundle</c> child of the machine ApplicationPlugins root, validates the product slug from
/// <c>NodeAec.product.json</c> through a guarded <see cref="System.IO.FileStream"/>, deletes
/// <c>PackageContents.xml</c> first (so a loaded DLL cannot keep the plugin loading), and then
/// walks the tree while holding native <c>CreateFileW</c> directory handles with
/// <c>GENERIC_READ</c> + <c>FILE_SHARE_READ</c> + <c>FILE_FLAG_OPEN_REPARSE_POINT</c>. A child
/// directory cannot be replaced by a junction between enumeration and deletion, reparse points
/// are deleted as links and never traversed, and <c>NodeAec.product.json</c> is kept until every
/// other payload entry is gone. Each directory is removed with a non-recursive
/// <see cref="Directory.Delete(string, bool)"/> after its handle is released.
/// </para>
/// <para>
/// Residual Windows limits: the guard handles block same-user rename/delete of the walked
/// directories while held, but the fixed root's own ACL still defines who can attempt the operation
/// and a compromised <c>System32</c> is outside this feature's threat model. The OS special folder
/// lookup and the native guard are validated with Windows PowerShell 5.1 synthetic fixtures; the
/// real ProgramData ACL and UAC behavior are verified only on the Windows host.
/// </para>
/// </summary>
internal static class ElevatedBundleRemover
{
    /// <summary>Fixed helper script; <c>@@DATA@@</c> is replaced by the base64 bundle path.</summary>
    private const string ScriptTemplate = @"$ErrorActionPreference = 'Stop'
$PSModuleAutoLoadingPreference = 'None'
function Decode([string]$data) {
    [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($data))
}
function Open-Guard([string]$path, [bool]$directory) {
    $flags = if ($directory) { 0x02200000 } else { 0x00200000 }
    $handle = $native::CreateFileW($path, 2147483648, 1, [IntPtr]::Zero, 3, $flags, [IntPtr]::Zero)
    if ($handle.IsInvalid) {
        $handle.Dispose()
        throw [IO.IOException]::new()
    }
    $handle
}
function Remove-Tree([string]$directory) {
    $handle = Open-Guard $directory $true
    try {
        if (([IO.File]::GetAttributes($directory) -band [IO.FileAttributes]::ReparsePoint) -eq 0) {
            foreach ($entry in [IO.Directory]::GetFileSystemEntries($directory)) {
                Remove-Entry $entry
            }
        }
    }
    finally { $handle.Dispose() }
    [IO.Directory]::Delete($directory, $false)
}
function Remove-Entry([string]$entry) {
    if (([IO.File]::GetAttributes($entry) -band [IO.FileAttributes]::Directory) -ne 0) {
        Remove-Tree $entry
    } else {
        [IO.File]::Delete($entry)
    }
}
$guards = [Collections.Generic.List[Microsoft.Win32.SafeHandles.SafeFileHandle]]::new()
$metadataStream = $null
try {
    $target = Decode '@@DATA@@'
    $slug = Decode '@@SLUG@@'
    if ($slug -cnotmatch '^[a-z0-9]+(?:-[a-z0-9]+)*$' -or $slug.Length -gt 100 -or $slug -eq 'nodeaec-connector') { exit 20 }
    $programData = [Environment]::GetFolderPath([Environment+SpecialFolder]::CommonApplicationData)
    if ([string]::IsNullOrWhiteSpace($programData)) { exit 20 }
    $root = [IO.Path]::GetFullPath([IO.Path]::Combine($programData, 'Autodesk', 'ApplicationPlugins'))
    $full = [IO.Path]::GetFullPath($target).TrimEnd([char[]]@('\', '/'))
    if (-not [string]::Equals([IO.Path]::GetDirectoryName($full), $root, [StringComparison]::OrdinalIgnoreCase)) { exit 20 }
    $leaf = [IO.Path]::GetFileName($full)
    if (-not $leaf.EndsWith('.bundle', [StringComparison]::OrdinalIgnoreCase) -or $leaf.IndexOfAny([IO.Path]::GetInvalidFileNameChars()) -ge 0) { exit 20 }

    $name = [Reflection.AssemblyName]::new('NodeAecBundleRemoval')
    $module = [AppDomain]::CurrentDomain.DefineDynamicAssembly($name, [Reflection.Emit.AssemblyBuilderAccess]::Run).DefineDynamicModule('Main')
    $type = $module.DefineType('Native', [Reflection.TypeAttributes]::Public)
    $method = $type.DefinePInvokeMethod('CreateFileW', 'kernel32.dll',
        [Reflection.MethodAttributes]'Public, Static, PinvokeImpl',
        [Reflection.CallingConventions]::Standard, [Microsoft.Win32.SafeHandles.SafeFileHandle],
        [type[]]@([string], [uint32], [uint32], [IntPtr], [uint32], [uint32], [IntPtr]),
        [Runtime.InteropServices.CallingConvention]::Winapi, [Runtime.InteropServices.CharSet]::Unicode)
    $method.SetImplementationFlags($method.GetMethodImplementationFlags() -bor [Reflection.MethodImplAttributes]::PreserveSig)
    $native = $type.CreateType()

    $ancestors = [Collections.Generic.Stack[string]]::new()
    for ($directory = [IO.DirectoryInfo]::new($full); $null -ne $directory; $directory = $directory.Parent) {
        $ancestors.Push($directory.FullName)
    }
    foreach ($path in $ancestors) {
        $guards.Add((Open-Guard $path $true))
        $attributes = [IO.File]::GetAttributes($path)
        if (($attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) { exit 20 }
    }

    $metadata = [IO.Path]::Combine($full, 'NodeAec.product.json')
    $items = [IO.Directory]::GetFileSystemEntries($full)
    if ($items.Length -gt 0) {
        $metadataHandle = Open-Guard $metadata $false
        try {
            $attributes = [IO.File]::GetAttributes($metadata)
            if (($attributes -band ([IO.FileAttributes]::ReparsePoint -bor [IO.FileAttributes]::Directory)) -ne 0) { exit 20 }
            $metadataStream = [IO.FileStream]::new($metadataHandle, [IO.FileAccess]::Read)
        }
        catch {
            $metadataHandle.Dispose()
            throw
        }
        if ($metadataStream.Length -gt 262144) { exit 20 }
        $reader = [IO.StreamReader]::new($metadataStream, [Text.Encoding]::UTF8, $true, 1024, $true)
        try { $json = $reader.ReadToEnd() }
        finally { $reader.Dispose() }
        Import-Module ([IO.Path]::Combine($PSHOME, 'Modules', 'Microsoft.PowerShell.Utility', 'Microsoft.PowerShell.Utility.psd1'))
        $product = Microsoft.PowerShell.Utility\ConvertFrom-Json -InputObject $json
        if ($product.productSlug -isnot [string] -or -not [string]::Equals($product.productSlug, $slug, [StringComparison]::OrdinalIgnoreCase)) { exit 20 }

        try { [IO.File]::Delete([IO.Path]::Combine($full, 'PackageContents.xml')) }
        catch [System.UnauthorizedAccessException] { exit 11 }
        catch [System.Security.SecurityException] { exit 11 }
        catch [System.IO.IOException] { exit 12 }
        foreach ($item in [IO.Directory]::GetFileSystemEntries($full)) {
            if (-not [string]::Equals($item, $metadata, [StringComparison]::OrdinalIgnoreCase)) {
                Remove-Entry $item
            }
        }
        $metadataStream.Dispose()
        $metadataStream = $null
        [IO.File]::Delete($metadata)
    }

    # Once the target guard is released, only unlink the directory entry itself.
    $last = $guards.Count - 1
    $guards[$last].Dispose()
    $guards.RemoveAt($last)
    [IO.Directory]::Delete($full, $false)
    exit 0
}
catch [System.UnauthorizedAccessException] { exit 13 }
catch [System.Security.SecurityException] { exit 13 }
catch [IO.IOException] { exit 14 }
catch { exit 30 }
finally {
    if ($null -ne $metadataStream) { $metadataStream.Dispose() }
    for ($index = $guards.Count - 1; $index -ge 0; $index--) { $guards[$index].Dispose() }
}
";

    /// <summary>Maximum time the elevated helper may run before it is stopped.</summary>
    private const int HelperTimeoutMilliseconds = 120000;

    /// <summary>Win32 <c>ERROR_CANCELLED</c>: the user dismissed the UAC prompt.</summary>
    private const int ErrorCancelled = 1223;

    /// <summary>
    /// The fixed machine <c>ApplicationPlugins</c> root (<c>%ProgramData%\Autodesk\ApplicationPlugins</c>).
    /// This is the only folder the elevated helper is allowed to touch.
    /// </summary>
    /// <returns>Absolute root path, which may not exist.</returns>
    internal static string MachineRoot() =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "Autodesk",
            "ApplicationPlugins");

    /// <summary>
    /// Whether a pending entry is a valid partner bundle inside the machine root and can therefore
    /// be offered the explicit administrator action. Per-user and Connector bundles are refused.
    /// </summary>
    /// <param name="entry">Pending entry.</param>
    /// <param name="machineRoot">Fixed machine <c>ApplicationPlugins</c> root.</param>
    /// <returns><c>true</c> when the helper may be offered for this entry.</returns>
    internal static bool CanElevate(PendingUninstallEntry entry, string machineRoot)
    {
        return entry != null &&
               ProductSlugs.IsValid(entry.Slug) &&
               !string.Equals(entry.Slug, ConnectorConfig.ProductSlug, StringComparison.OrdinalIgnoreCase) &&
               IsEligibleForElevation(entry.BundlePath, machineRoot);
    }

    /// <summary>
    /// Removes <paramref name="bundleDir"/> through an elevated PowerShell after verifying that
    /// it is a strict direct child of <paramref name="machineRoot"/> and that its metadata names
    /// <paramref name="slug"/>. Never throws.
    /// </summary>
    /// <param name="bundleDir">Validated bundle folder.</param>
    /// <param name="slug">Expected partner product slug, revalidated in the elevated script.</param>
    /// <param name="machineRoot">Fixed machine <c>ApplicationPlugins</c> root.</param>
    /// <returns>The observed outcome of the attempt.</returns>
    internal static ElevatedRemovalResult Remove(string bundleDir, string slug, string machineRoot)
    {
        string? powerShell = FindWindowsPowerShellPath();
        if (powerShell == null)
        {
            ConnectorLog.Write("WARN", "Auxiliar de remoção como administrador indisponível (Windows PowerShell não encontrado).");
            return new ElevatedRemovalResult(ElevatedRemovalOutcome.Rejected, ElevatedRemovalBlockReason.None);
        }

        return RemoveCore(bundleDir, slug, machineRoot, powerShell, StartElevated, PathProbe.ObserveDirectory, PathProbe.ObserveFile);
    }

    /// <summary>
    /// Test seam for <see cref="Remove"/>: replaces the process launch and the post-run probes so
    /// the result mapping is exercised headlessly. Production never calls this overload.
    /// </summary>
    /// <param name="bundleDir">Bundle folder.</param>
    /// <param name="slug">Expected product slug encoded into the helper.</param>
    /// <param name="machineRoot">Machine ApplicationPlugins root.</param>
    /// <param name="powerShellPath">Helper executable used to build the start info.</param>
    /// <param name="startProcess">Launches the helper and returns its exit code.</param>
    /// <param name="observeDirectory">Directory probe used after the helper.</param>
    /// <param name="observeFile">File probe used after the helper.</param>
    /// <returns>The observed outcome of the attempt.</returns>
    internal static ElevatedRemovalResult RemoveForTests(
        string bundleDir,
        string slug,
        string machineRoot,
        string powerShellPath,
        Func<ProcessStartInfo, int> startProcess,
        Func<string, PathState> observeDirectory,
        Func<string, PathState> observeFile)
    {
        return RemoveCore(bundleDir, slug, machineRoot, powerShellPath, startProcess, observeDirectory, observeFile);
    }

    /// <summary>
    /// Whether <paramref name="bundleDir"/> may be elevated: a strict direct <c>*.bundle</c>
    /// child of <paramref name="machineRoot"/>, present, and not a reparse point on the target or
    /// the root. Per-user (<c>%AppData%</c>) paths and arbitrary folders are always refused.
    /// </summary>
    /// <param name="bundleDir">Candidate bundle folder.</param>
    /// <param name="machineRoot">Machine <c>ApplicationPlugins</c> root.</param>
    /// <returns><c>true</c> only for one validated machine bundle.</returns>
    internal static bool IsEligibleForElevation(string bundleDir, string machineRoot)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(bundleDir) || string.IsNullOrWhiteSpace(machineRoot))
            {
                return false;
            }

            string root = PathProbe.NormalizeDirectory(machineRoot);
            string target = PathProbe.NormalizeDirectory(bundleDir);
            if (!Path.IsPathRooted(root) || !Path.IsPathRooted(target))
            {
                return false;
            }

            string? parent = Path.GetDirectoryName(target);
            if (parent == null || !string.Equals(PathProbe.NormalizeDirectory(parent), root, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            string? leaf = Path.GetFileName(target);
            if (string.IsNullOrEmpty(leaf) || !leaf!.EndsWith(".bundle", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (PathProbe.ObserveDirectory(target) != PathState.Present ||
                PathProbe.IsReparsePoint(target) ||
                HasReparsePointInAncestry(root, depth: 3))
            {
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            ConnectorLog.Write("WARN", $"Bundle não pôde ser validado para remoção elevada: {ex.GetType().Name}.");
            return false;
        }
    }

    /// <summary>
    /// Checks the root and its nearest ancestors for <see cref="FileAttributes.ReparsePoint"/>.
    /// An unreadable ancestor is treated as unsafe (fail-closed). The fixed root is only three
    /// levels deep in <c>%ProgramData%</c>, so a short bounded walk is enough and avoids rejecting
    /// a normal machine because an unrelated drive root uses a link.
    /// </summary>
    private static bool HasReparsePointInAncestry(string root, int depth)
    {
        string? current = root;
        for (int level = 0; level < depth && !string.IsNullOrEmpty(current); level++)
        {
            try
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                {
                    return true;
                }
            }
            catch (Exception)
            {
                return true;
            }

            string? parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) ||
                string.Equals(parent, current, StringComparison.OrdinalIgnoreCase))
            {
                break;
            }

            current = parent;
        }

        return false;
    }

    /// <summary>
    /// Builds the start info for the elevated helper: fixed process, fixed script, no command
    /// line quoting of user data. The UAC prompt is requested with <c>runas</c>. The inline
    /// <c>-EncodedCommand</c> has no script file, so no execution-policy switch is needed.
    /// </summary>
    /// <param name="powerShellPath">OS-protected PowerShell executable.</param>
    /// <param name="bundleDir">Validated bundle folder encoded into the script payload.</param>
    /// <param name="slug">Expected product slug encoded separately from the path.</param>
    /// <returns>Start info ready for <see cref="Process.Start(ProcessStartInfo)"/>.</returns>
    internal static ProcessStartInfo BuildStartInfo(string powerShellPath, string bundleDir, string slug)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = powerShellPath,
            Arguments = "-NoLogo -NoProfile -NonInteractive -WindowStyle Hidden -EncodedCommand " +
                        EncodeCommand(BuildScript(bundleDir, slug)),
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = ProcessWindowStyle.Hidden,
        };

        try
        {
            startInfo.WorkingDirectory = Path.GetDirectoryName(powerShellPath) ?? string.Empty;
        }
        catch (Exception)
        {
            // A missing working directory is not used by the script (all paths are absolute).
        }

        return startInfo;
    }

    /// <summary>Generates the fixed helper script with the base64 bundle path and slug inserted.</summary>
    /// <param name="bundleDir">Validated bundle folder.</param>
    /// <param name="slug">Expected product slug.</param>
    /// <returns>Full PowerShell script text.</returns>
    internal static string BuildScript(string bundleDir, string slug)
    {
        string payload = Convert.ToBase64String(Encoding.UTF8.GetBytes(bundleDir ?? string.Empty));
        string slugPayload = Convert.ToBase64String(Encoding.UTF8.GetBytes(slug ?? string.Empty));
        return ScriptTemplate
            .Replace("@@DATA@@", payload)
            .Replace("@@SLUG@@", slugPayload);
    }

    /// <summary>Encodes a script for PowerShell's <c>-EncodedCommand</c> (UTF-16LE, base64).</summary>
    /// <param name="script">Script text.</param>
    /// <returns>Base64 command line argument.</returns>
    internal static string EncodeCommand(string script)
    {
        return Convert.ToBase64String(Encoding.Unicode.GetBytes(script ?? string.Empty));
    }

    /// <summary>
    /// Fixed, OS-protected Windows PowerShell path (<c>%SystemRoot%\System32\WindowsPowerShell\v1.0</c>).
    /// Never resolves from <c>PATH</c>. Returns <c>null</c> off Windows, when missing, or when the
    /// binary is a reparse point.
    /// </summary>
    /// <returns>Absolute executable path, or <c>null</c>.</returns>
    internal static string? FindWindowsPowerShellPath()
    {
        try
        {
            if (Environment.OSVersion.Platform != PlatformID.Win32NT)
            {
                return null;
            }

            string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            if (string.IsNullOrWhiteSpace(windows))
            {
                return null;
            }

            string candidate = Path.Combine(windows, "System32", "WindowsPowerShell", "v1.0", "powershell.exe");
            if (!File.Exists(candidate) || PathProbe.IsReparsePoint(candidate))
            {
                return null;
            }

            return candidate;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static ElevatedRemovalResult RemoveCore(
        string bundleDir,
        string slug,
        string machineRoot,
        string powerShellPath,
        Func<ProcessStartInfo, int> startProcess,
        Func<string, PathState> observeDirectory,
        Func<string, PathState> observeFile)
    {
        if (!IsEligibleForElevation(bundleDir, machineRoot) || !ProductSlugs.IsValid(slug))
        {
            ConnectorLog.Write("WARN", $"Remoção elevada recusada para {SafeName(bundleDir)}: caminho ou produto fora do escopo permitido.");
            return new ElevatedRemovalResult(ElevatedRemovalOutcome.Rejected, ElevatedRemovalBlockReason.None);
        }

        ProcessStartInfo startInfo = BuildStartInfo(powerShellPath, bundleDir, slug);
        int exitCode;
        try
        {
            exitCode = startProcess(startInfo);
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorCancelled)
        {
            ConnectorLog.Write("INFO", $"Remoção elevada cancelada pelo usuário: {SafeName(bundleDir)}.");
            return new ElevatedRemovalResult(ElevatedRemovalOutcome.Cancelled, ElevatedRemovalBlockReason.None);
        }
        catch (Exception ex)
        {
            ConnectorLog.Write("WARN", $"Remoção elevada não pôde ser iniciada para {SafeName(bundleDir)}: {ex.GetType().Name}.");
            return new ElevatedRemovalResult(ElevatedRemovalOutcome.Failed, ElevatedRemovalBlockReason.Unknown);
        }

        // The helper's exit code is never trusted as proof: success exists only when the folder
        // or the fixed manifest name is observed missing. An inconclusive probe stays a failure.
        PathState folder = observeDirectory(bundleDir);
        PathState manifest = observeFile(Path.Combine(bundleDir, "PackageContents.xml"));
        if (folder == PathState.Missing)
        {
            ConnectorLog.Write("INFO", $"Remoção elevada concluída: {SafeName(bundleDir)}.");
            return new ElevatedRemovalResult(ElevatedRemovalOutcome.Removed, ElevatedRemovalBlockReason.None);
        }

        if (folder == PathState.Unknown || manifest == PathState.Unknown)
        {
            ConnectorLog.Write("WARN", $"Verificação da remoção elevada inconclusiva para {SafeName(bundleDir)} (saída {exitCode}).");
            return new ElevatedRemovalResult(ElevatedRemovalOutcome.Failed, MapBlockReason(exitCode));
        }

        if (manifest == PathState.Missing)
        {
            ConnectorLog.Write("INFO", $"Bundle desativado pela remoção elevada; pasta residual mantida: {SafeName(bundleDir)}.");
            return new ElevatedRemovalResult(ElevatedRemovalOutcome.Disabled, MapBlockReason(exitCode));
        }

        return new ElevatedRemovalResult(ElevatedRemovalOutcome.Blocked, MapBlockReason(exitCode));
    }

    private static ElevatedRemovalBlockReason MapBlockReason(int exitCode)
    {
        switch (exitCode)
        {
            case 11: // manifest denied
            case 13: // tree denied
                return ElevatedRemovalBlockReason.PermissionDenied;
            case 12: // manifest in use
            case 14: // tree in use
                return ElevatedRemovalBlockReason.Locked;
            default:
                return ElevatedRemovalBlockReason.Unknown;
        }
    }

    private static int StartElevated(ProcessStartInfo startInfo)
    {
        using Process? process = Process.Start(startInfo);
        if (process == null)
        {
            return -1;
        }

        if (!process.WaitForExit(HelperTimeoutMilliseconds))
        {
            try
            {
                process.Kill();
                process.WaitForExit(5000);
            }
            catch (Exception)
            {
                // The helper may already have exited between the timeout and the kill.
            }

            return -2;
        }

        return process.ExitCode;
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
