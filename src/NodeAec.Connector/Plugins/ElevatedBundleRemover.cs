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

    /// <summary>The helper timed out and could not be confirmed terminated; it may still be modifying disk.</summary>
    InProgress,
}

/// <summary>Why the elevated helper could not finish a removal.</summary>
internal enum ElevatedRemovalBlockReason
{
    /// <summary>No blocker was identified.</summary>
    None,

    /// <summary>The operation needs administrator permission (ACL denial).</summary>
    PermissionDenied,

    /// <summary>A file is still in use (loaded DLL or open handle — Win32 sharing/lock violation).</summary>
    Locked,

    /// <summary>The target path or bundle identity was refused by the scope/metadata guard.</summary>
    Rejected,

    /// <summary>The OS Windows PowerShell helper executable was not found.</summary>
    HelperUnavailable,

    /// <summary>The helper timed out and is still running in the background.</summary>
    InProgress,

    /// <summary>The helper did not report a recognised cause.</summary>
    Unknown,
}

/// <summary>Outcome of one elevated bundle removal.</summary>
internal sealed class ElevatedRemovalResult
{
    /// <summary>Creates a result.</summary>
    /// <param name="outcome">How the attempt ended.</param>
    /// <param name="blockReason">Cause of a failed/partial attempt, when known.</param>
    /// <param name="completionTask">Optional background task that completes when a timed-out helper exits.</param>
    public ElevatedRemovalResult(
        ElevatedRemovalOutcome outcome,
        ElevatedRemovalBlockReason blockReason,
        System.Threading.Tasks.Task? completionTask = null)
    {
        Outcome = outcome;
        BlockReason = blockReason;
        CompletionTask = completionTask;
    }

    /// <summary>How the attempt ended.</summary>
    public ElevatedRemovalOutcome Outcome { get; }

    /// <summary>Cause of a failed/partial attempt, when known.</summary>
    public ElevatedRemovalBlockReason BlockReason { get; }

    /// <summary>
    /// When <see cref="Outcome"/> is <see cref="ElevatedRemovalOutcome.InProgress"/>, completes once
    /// the background helper process actually exits so the UI can re-enable actions safely.
    /// </summary>
    public System.Threading.Tasks.Task? CompletionTask { get; }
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
/// <c>GENERIC_READ | DELETE</c> + <c>FILE_SHARE_READ</c> + <c>FILE_FLAG_OPEN_REPARSE_POINT</c>,
/// inspects attributes via <c>GetFileInformationByHandle</c>, and deletes each directory, file, and
/// reparse point through its open handle via <c>SetFileInformationByHandle(FileDispositionInfo)</c>.
/// A child directory cannot be replaced by a junction between enumeration and deletion, reparse
/// points are unlinked by handle without traversal, empty folders without identity are refused, and
/// <c>NodeAec.product.json</c> is kept pinned until every other payload entry is gone.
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
function Open-Guard([string]$path, [bool]$directory, [uint32]$access) {
    $flags = if ($directory) { 0x02200000 } else { 0x00200000 }
    $handle = $native::CreateFileW($path, $access, 1, [IntPtr]::Zero, 3, $flags, [IntPtr]::Zero)
    if ($handle.IsInvalid) {
        $code = [Runtime.InteropServices.Marshal]::GetLastWin32Error()
        $handle.Dispose()
        throw [ComponentModel.Win32Exception]::new($code)
    }
    $handle
}
function Get-HandleAttributes([Microsoft.Win32.SafeHandles.SafeFileHandle]$handle) {
    $info = [byte[]]::new(52)
    if (-not $native::GetFileInformationByHandle($handle, $info)) {
        $code = [Runtime.InteropServices.Marshal]::GetLastWin32Error()
        throw [ComponentModel.Win32Exception]::new($code)
    }
    [BitConverter]::ToUInt32($info, 0)
}
function Delete-ByHandle([Microsoft.Win32.SafeHandles.SafeFileHandle]$handle) {
    $disposition = [byte[]]@(1)
    if (-not $native::SetFileInformationByHandle($handle, 4, $disposition, 1)) {
        $code = [Runtime.InteropServices.Marshal]::GetLastWin32Error()
        throw [ComponentModel.Win32Exception]::new($code)
    }
}
function Exit-ForWin32([int]$code, [bool]$isManifest) {
    if ($code -eq 5 -or $code -eq 1314) { if ($isManifest) { exit 11 } else { exit 13 } }
    if ($code -eq 32 -or $code -eq 33 -or $code -eq 145) { if ($isManifest) { exit 12 } else { exit 14 } }
    exit 15
}
function Remove-Entry([string]$entry) {
    $handle = Open-Guard $entry $true 0x00010080
    try {
        $attrs = Get-HandleAttributes $handle
        if (($attrs -band 0x400) -ne 0) {
            Delete-ByHandle $handle
            return
        }
        if (($attrs -band 0x10) -ne 0) {
            foreach ($child in [IO.Directory]::GetFileSystemEntries($entry)) {
                Remove-Entry $child
            }
        }
        Delete-ByHandle $handle
    }
    finally { $handle.Dispose() }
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
    $dllImportCtor = [Runtime.InteropServices.DllImportAttribute].GetConstructor(@([string]))
    $dllImportFields = [Reflection.FieldInfo[]]@(
        [Runtime.InteropServices.DllImportAttribute].GetField('SetLastError'),
        [Runtime.InteropServices.DllImportAttribute].GetField('CharSet'),
        [Runtime.InteropServices.DllImportAttribute].GetField('CallingConvention'))
    $dllImportAttr = [Reflection.Emit.CustomAttributeBuilder]::new(
        $dllImportCtor,
        @('kernel32.dll'),
        $dllImportFields,
        @($true, [Runtime.InteropServices.CharSet]::Unicode, [Runtime.InteropServices.CallingConvention]::Winapi))
    $mCreate = $type.DefineMethod('CreateFileW',
        [Reflection.MethodAttributes]'Public, Static, PinvokeImpl',
        [Microsoft.Win32.SafeHandles.SafeFileHandle],
        [type[]]@([string], [uint32], [uint32], [IntPtr], [uint32], [uint32], [IntPtr]))
    $mCreate.SetCustomAttribute($dllImportAttr)
    $mCreate.SetImplementationFlags([Reflection.MethodImplAttributes]::PreserveSig)
    $mInfo = $type.DefineMethod('GetFileInformationByHandle',
        [Reflection.MethodAttributes]'Public, Static, PinvokeImpl',
        [bool],
        [type[]]@([Microsoft.Win32.SafeHandles.SafeFileHandle], [byte[]]))
    $mInfo.SetCustomAttribute($dllImportAttr)
    $mInfo.SetImplementationFlags([Reflection.MethodImplAttributes]::PreserveSig)
    $mSet = $type.DefineMethod('SetFileInformationByHandle',
        [Reflection.MethodAttributes]'Public, Static, PinvokeImpl',
        [bool],
        [type[]]@([Microsoft.Win32.SafeHandles.SafeFileHandle], [uint32], [byte[]], [uint32]))
    $mSet.SetCustomAttribute($dllImportAttr)
    $mSet.SetImplementationFlags([Reflection.MethodImplAttributes]::PreserveSig)
    $native = $type.CreateType()

    $ancestors = [Collections.Generic.Stack[string]]::new()
    for ($directory = [IO.DirectoryInfo]::new($full); $null -ne $directory; $directory = $directory.Parent) {
        $ancestors.Push($directory.FullName)
    }
    $ancestorList = $ancestors.ToArray()
    $targetGuard = $null
    for ($i = 0; $i -lt $ancestorList.Length; $i++) {
        $path = $ancestorList[$i]
        $isTarget = ($i -eq ($ancestorList.Length - 1))
        $access = if ($isTarget) { [uint32]2147549184 } else { [uint32]2147483648 }
        $guard = Open-Guard $path $true $access
        $guards.Add($guard)
        $attributes = Get-HandleAttributes $guard
        if (($attributes -band 0x400) -ne 0) { exit 20 }
        if (($attributes -band 0x10) -eq 0) { exit 20 }
        if ($isTarget) { $targetGuard = $guard }
    }

    $metadata = [IO.Path]::Combine($full, 'NodeAec.product.json')
    $items = [IO.Directory]::GetFileSystemEntries($full)
    if ($items.Length -eq 0) { exit 20 }

    try {
        $metadataHandle = Open-Guard $metadata $false 2147549184
    }
    catch [ComponentModel.Win32Exception] {
        $err = $_.Exception.NativeErrorCode
        if ($err -eq 2 -or $err -eq 3) { exit 20 }
        throw
    }
    try {
        $attributes = Get-HandleAttributes $metadataHandle
        if (($attributes -band (0x400 -bor 0x10)) -ne 0) { exit 20 }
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
    if ($product.productSlug -isnot [string] -or $product.version -isnot [string]) { exit 20 }
    $actualSlug = $product.productSlug.Trim()
    $versionText = $product.version.Trim()
    if ($versionText.StartsWith('v', [StringComparison]::OrdinalIgnoreCase)) { $versionText = $versionText.Substring(1).Trim() }
    if (-not [string]::Equals($actualSlug, $slug, [StringComparison]::OrdinalIgnoreCase) -or
        $versionText -notmatch '^\d+\.\d+\.\d+(?:-[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?$') { exit 20 }

    $manifestPath = [IO.Path]::Combine($full, 'PackageContents.xml')
    try {
        $manifestHandle = Open-Guard $manifestPath $false 0x00010080
        try {
            $mAttrs = Get-HandleAttributes $manifestHandle
            if (($mAttrs -band (0x400 -bor 0x10)) -ne 0) { exit 20 }
            Delete-ByHandle $manifestHandle
        }
        finally { $manifestHandle.Dispose() }
    }
    catch [ComponentModel.Win32Exception] {
        $mErr = $_.Exception.NativeErrorCode
        if ($mErr -ne 2 -and $mErr -ne 3) { Exit-ForWin32 $mErr $true }
    }
    catch [System.UnauthorizedAccessException] { exit 11 }
    catch [System.Security.SecurityException] { exit 11 }
    catch [System.IO.IOException] { Exit-ForWin32 ($_.Exception.HResult -band 0xFFFF) $true }

    foreach ($item in [IO.Directory]::GetFileSystemEntries($full)) {
        if (-not [string]::Equals($item, $metadata, [StringComparison]::OrdinalIgnoreCase)) {
            Remove-Entry $item
        }
    }

    Delete-ByHandle $metadataStream.SafeFileHandle
    $metadataStream.Dispose()
    $metadataStream = $null

    Delete-ByHandle $targetGuard
    exit 0
}
catch [ComponentModel.Win32Exception] { Exit-ForWin32 $_.Exception.NativeErrorCode $false }
catch [System.UnauthorizedAccessException] { exit 13 }
catch [System.Security.SecurityException] { exit 13 }
catch [IO.IOException] { Exit-ForWin32 ($_.Exception.HResult -band 0xFFFF) $false }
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
    /// Internal launch hook used by <see cref="Remove"/> (and by <see cref="RemoveForTests"/> when
    /// no per-call override is supplied). Defaults to <see cref="StartElevated"/>; tests may
    /// replace and restore it in a <c>try/finally</c> block so one shared observer intercepts any
    /// elevation attempt regardless of which route triggered it.
    /// </summary>
    internal static Func<ProcessStartInfo, int> ElevatedLauncher { get; set; } = StartElevated;

    /// <summary>
    /// Internal resolver for the OS Windows PowerShell path used by <see cref="Remove"/>.
    /// Defaults to <see cref="FindWindowsPowerShellPath()"/>; tests may replace and restore it in
    /// a <c>try/finally</c> block to exercise <see cref="Remove"/> headlessly off Windows.
    /// </summary>
    internal static Func<string?> PowerShellPathResolver { get; set; } = FindWindowsPowerShellPath;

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
        string? powerShell = PowerShellPathResolver();
        if (powerShell == null)
        {
            ConnectorLog.Write("WARN", "Auxiliar de remoção como administrador indisponível (Windows PowerShell não encontrado).");
            return new ElevatedRemovalResult(ElevatedRemovalOutcome.Rejected, ElevatedRemovalBlockReason.HelperUnavailable);
        }

        return RemoveCore(bundleDir, slug, machineRoot, powerShell, ElevatedLauncher, PathProbe.ObserveDirectory, PathProbe.ObserveFile);
    }

    /// <summary>
    /// Test seam for <see cref="Remove"/>: replaces the process launch and the post-run probes so
    /// the result mapping is exercised headlessly. Production never calls this overload.
    /// </summary>
    /// <param name="bundleDir">Bundle folder.</param>
    /// <param name="slug">Expected product slug encoded into the helper.</param>
    /// <param name="machineRoot">Machine ApplicationPlugins root.</param>
    /// <param name="powerShellPath">Helper executable used to build the start info.</param>
    /// <param name="startProcess">Launches the helper and returns its exit code, or <c>null</c> to use <see cref="ElevatedLauncher"/>.</param>
    /// <param name="observeDirectory">Directory probe used after the helper.</param>
    /// <param name="observeFile">File probe used after the helper.</param>
    /// <returns>The observed outcome of the attempt.</returns>
    internal static ElevatedRemovalResult RemoveForTests(
        string bundleDir,
        string slug,
        string machineRoot,
        string powerShellPath,
        Func<ProcessStartInfo, int>? startProcess,
        Func<string, PathState> observeDirectory,
        Func<string, PathState> observeFile)
    {
        return RemoveCore(bundleDir, slug, machineRoot, powerShellPath, startProcess ?? ElevatedLauncher, observeDirectory, observeFile);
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
        bool isWindows = Environment.OSVersion.Platform == PlatformID.Win32NT;
        string? windows = isWindows ? Environment.GetFolderPath(Environment.SpecialFolder.Windows) : null;
        return FindWindowsPowerShellPath(windows, isWindows);
    }

    /// <summary>
    /// Testable seam for <see cref="FindWindowsPowerShellPath()"/> that resolves the fixed
    /// <c>System32\WindowsPowerShell\v1.0\powershell.exe</c> path strictly under
    /// <paramref name="windowsDirectory"/> without consulting <c>PATH</c>.
    /// </summary>
    /// <param name="windowsDirectory">Windows root directory (e.g. <c>C:\Windows</c>).</param>
    /// <param name="isWindows">Whether the current platform is Windows.</param>
    /// <returns>Absolute executable path, or <c>null</c>.</returns>
    internal static string? FindWindowsPowerShellPath(string? windowsDirectory, bool isWindows)
    {
        try
        {
            if (!isWindows || string.IsNullOrWhiteSpace(windowsDirectory))
            {
                return null;
            }

            string candidate = Path.Combine(windowsDirectory!, "System32", "WindowsPowerShell", "v1.0", "powershell.exe");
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

    /// <summary>Whether the OS Windows PowerShell helper executable is available on this machine.</summary>
    /// <returns><c>true</c> when <see cref="FindWindowsPowerShellPath()"/> resolves a valid executable.</returns>
    internal static bool IsHelperAvailable() => FindWindowsPowerShellPath() != null;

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
            return new ElevatedRemovalResult(ElevatedRemovalOutcome.Rejected, ElevatedRemovalBlockReason.Rejected);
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
        catch (HelperStillRunningException ex)
        {
            ConnectorLog.Write("WARN", $"Auxiliar elevado continua em execução para {SafeName(bundleDir)}; aguardando término.");
            return new ElevatedRemovalResult(ElevatedRemovalOutcome.InProgress, ElevatedRemovalBlockReason.InProgress, ex.CompletionTask);
        }
        catch (Exception ex)
        {
            ConnectorLog.Write("WARN", $"Remoção elevada não pôde ser iniciada para {SafeName(bundleDir)}: {ex.GetType().Name}.");
            return new ElevatedRemovalResult(ElevatedRemovalOutcome.Failed, ElevatedRemovalBlockReason.Unknown);
        }

        // The helper's exit code is never trusted as proof: success exists only when BOTH the
        // folder and the fixed manifest name are observed missing. Inconsistent or inconclusive
        // probes stay failures.
        PathState folder = observeDirectory(bundleDir);
        PathState manifest = observeFile(Path.Combine(bundleDir, "PackageContents.xml"));
        if (folder == PathState.Missing)
        {
            if (manifest != PathState.Missing)
            {
                ConnectorLog.Write("WARN", $"Verificação da remoção elevada inconsistente para {SafeName(bundleDir)}.");
                return new ElevatedRemovalResult(ElevatedRemovalOutcome.Failed, ElevatedRemovalBlockReason.Unknown);
            }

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

        if (exitCode == 20)
        {
            ConnectorLog.Write("WARN", $"Auxiliar elevado recusou caminho ou identidade de {SafeName(bundleDir)}.");
            return new ElevatedRemovalResult(ElevatedRemovalOutcome.Rejected, ElevatedRemovalBlockReason.Rejected);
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
            case 12: // manifest sharing/lock violation
            case 14: // tree sharing/lock violation
                return ElevatedRemovalBlockReason.Locked;
            case 20: // scope or identity rejected by helper
                return ElevatedRemovalBlockReason.Rejected;
            case 15: // unclassified native/IO error
            default:
                return ElevatedRemovalBlockReason.Unknown;
        }
    }

    /// <summary>
    /// Internal signal that the elevated helper timed out and could not be confirmed terminated
    /// (for example, a non-elevated process cannot kill an elevated child on Windows).
    /// </summary>
    internal sealed class HelperStillRunningException : TimeoutException
    {
        /// <summary>Creates the exception with an optional task that completes when the helper exits.</summary>
        /// <param name="message">Diagnostic message.</param>
        /// <param name="completionTask">Task completing when the process exits, if available.</param>
        /// <param name="inner">Optional inner exception from <see cref="Process.Kill"/>.</param>
        public HelperStillRunningException(string message, System.Threading.Tasks.Task? completionTask = null, Exception? inner = null)
            : base(message, inner)
        {
            CompletionTask = completionTask;
        }

        /// <summary>Completes once the background helper process exits.</summary>
        public System.Threading.Tasks.Task? CompletionTask { get; }
    }

    private static int StartElevated(ProcessStartInfo startInfo)
    {
        Process? process = Process.Start(startInfo);
        if (process == null)
        {
            return -1;
        }

        bool transferOwnership = false;
        try
        {
            if (!process.WaitForExit(HelperTimeoutMilliseconds))
            {
                Exception? killError = null;
                try
                {
                    process.Kill();
                    if (process.WaitForExit(5000))
                    {
                        return -2;
                    }
                }
                catch (Exception ex)
                {
                    killError = ex;
                }

                bool exited = false;
                try
                {
                    exited = process.HasExited;
                }
                catch
                {
                    exited = false;
                }

                if (exited)
                {
                    return -2;
                }

                transferOwnership = true;
                Process tracked = process;
                System.Threading.Tasks.Task completion = System.Threading.Tasks.Task.Run(() =>
                {
                    try
                    {
                        tracked.WaitForExit();
                    }
                    catch
                    {
                        // Process handle may have become invalid; stop blocking the UI either way.
                    }
                    finally
                    {
                        tracked.Dispose();
                    }
                });

                throw new HelperStillRunningException(
                    "O auxiliar elevado continua em execução após o tempo limite.",
                    completion,
                    killError);
            }

            return process.ExitCode;
        }
        finally
        {
            if (!transferOwnership)
            {
                process.Dispose();
            }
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
