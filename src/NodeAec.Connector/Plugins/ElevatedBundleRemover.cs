using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Text;
using NodeAec.Connector.Config;
using NodeAec.Connector.Diagnostics;

namespace NodeAec.Connector.Plugins;

/// <summary>How an elevated removal attempt ended.</summary>
internal enum ElevatedRemovalOutcome
{
    /// <summary>The bundle folder (or its <c>PackageContents.xml</c>) was observed missing afterwards.</summary>
    Removed,

    /// <summary>The manifest was observed missing and the elevated helper is resident waiting for Revit to exit and finish deleting the folder.</summary>
    Armed,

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

    /// <summary>The OS could not start the elevated helper process (for example, Win32 launch failure).</summary>
    LaunchFailed,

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
    /// <param name="armedHelperPid">Process id of the resident elevated helper when <paramref name="outcome"/> is <see cref="ElevatedRemovalOutcome.Armed"/>.</param>
    /// <param name="armedAtUtc">UTC timestamp when the resident helper armed itself.</param>
    /// <param name="armedExpiresAtUtc">UTC timestamp when the resident helper's lifetime expires.</param>
    /// <param name="launchErrorCode">Optional Win32 native error code when <paramref name="blockReason"/> is <see cref="ElevatedRemovalBlockReason.LaunchFailed"/>.</param>
    public ElevatedRemovalResult(
        ElevatedRemovalOutcome outcome,
        ElevatedRemovalBlockReason blockReason,
        System.Threading.Tasks.Task? completionTask = null,
        int? armedHelperPid = null,
        DateTimeOffset? armedAtUtc = null,
        DateTimeOffset? armedExpiresAtUtc = null,
        int? launchErrorCode = null)
    {
        Outcome = outcome;
        BlockReason = blockReason;
        CompletionTask = completionTask;
        ArmedHelperPid = armedHelperPid;
        ArmedAtUtc = armedAtUtc;
        ArmedExpiresAtUtc = armedExpiresAtUtc;
        LaunchErrorCode = launchErrorCode;
    }

    /// <summary>How the attempt ended.</summary>
    public ElevatedRemovalOutcome Outcome { get; }

    /// <summary>Cause of a failed/partial attempt, when known.</summary>
    public ElevatedRemovalBlockReason BlockReason { get; }

    /// <summary>
    /// When <see cref="Outcome"/> is <see cref="ElevatedRemovalOutcome.InProgress"/>, completes once
    /// the background helper process actually exits so the UI can re-enable actions safely.
    /// Always <c>null</c> when <see cref="Outcome"/> is <see cref="ElevatedRemovalOutcome.Armed"/>.
    /// </summary>
    public System.Threading.Tasks.Task? CompletionTask { get; }

    /// <summary>OS process id of the resident helper when <see cref="Outcome"/> is <see cref="ElevatedRemovalOutcome.Armed"/>.</summary>
    public int? ArmedHelperPid { get; }

    /// <summary>When the resident helper was armed (UTC).</summary>
    public DateTimeOffset? ArmedAtUtc { get; }

    /// <summary>When the resident helper's maximum lifetime expires (UTC).</summary>
    public DateTimeOffset? ArmedExpiresAtUtc { get; }

    /// <summary>Optional Win32 native error code captured when starting the elevated helper failed.</summary>
    public int? LaunchErrorCode { get; }
}

/// <summary>
/// Removes one partner bundle from <c>%ProgramData%\Autodesk\ApplicationPlugins</c> through an
/// elevated, OS-provided Windows PowerShell process. Used only after explicit user confirmation
/// (1-click "Desinstalar" or recovery "Concluir desinstalação"); <see cref="PluginUninstaller.ReplayPending"/>
/// never elevates.
/// <para>
/// The helper executable is fixed to the OS system folder and is never resolved from
/// <c>PATH</c>. The script is a fixed template passed with <c>-EncodedCommand</c>; the bundle path,
/// expected product slug, optional pending-queue file path and optional armed-signal path are
/// separately base64-encoded into single-quoted literals, so quoting cannot inject PowerShell code.
/// The script derives <c>%ProgramData%</c> from the OS special folder, revalidates that the target
/// is a strict direct <c>*.bundle</c> child of the machine ApplicationPlugins root, validates the
/// product slug from <c>NodeAec.product.json</c> through a guarded <see cref="System.IO.FileStream"/>,
/// deletes <c>PackageContents.xml</c> first (so a loaded DLL cannot keep the plugin loading), and
/// then walks the tree while holding native <c>CreateFileW</c> directory handles with
/// <c>GENERIC_READ | DELETE</c> + <c>FILE_SHARE_READ</c> + <c>FILE_FLAG_OPEN_REPARSE_POINT</c>,
/// inspects attributes via <c>GetFileInformationByHandle</c>, and deletes each directory, file, and
/// reparse point through its open handle via <c>SetFileInformationByHandle(FileDispositionInfo)</c>.
/// </para>
/// <para>
/// When payload deletion fails while a <c>Revit</c> process is running (including Win32 5
/// <c>ERROR_ACCESS_DENIED</c> / <c>STATUS_CANNOT_DELETE</c> for mapped DLLs, as well as 32/33/145
/// and 1314, after <c>PackageContents.xml</c> was already removed under the elevated token), the
/// same elevated helper signals <c>ARMED:&lt;pid&gt;</c> into a handle-verified, <c>CREATE_NEW</c>
/// file under <c>%ProgramData%\NodeAec\uninstall-signals</c> (keyed only by a validated 32-hex
/// GUID, never an arbitrary caller path) and stays resident (hidden, no window) until all
/// <c>Revit</c> processes exit or <see cref="ResidentTimeoutSeconds"/> elapses. Once Revit exits,
/// the helper deletes the remaining payload and bundle directory by handle and exits — with no
/// second UAC prompt. The helper never touches <c>%APPDATA%</c> or <c>pending-uninstalls.json</c>;
/// the Connector reconciles the queue automatically when the folder is observed missing. If the
/// lifetime expires or the session logs off, <c>pending-uninstalls.json</c> remains intact so the
/// user can recover with one click.
/// </para>
/// </summary>
internal static class ElevatedBundleRemover
{
    /// <summary>
    /// Fixed helper script; <c>@@DATA@@</c> and <c>@@SLUG@@</c> are replaced by base64-encoded
    /// UTF-8 payloads, <c>@@SIGNAL_ID@@</c> by a validated 32-character lowercase hex GUID (or
    /// empty string), and <c>@@RESIDENT_TIMEOUT@@</c> by the integer resident lifetime in seconds.
    /// No arbitrary user-supplied path is ever written or deleted by the elevated script.
    /// </summary>
    private const string ScriptTemplate = @"$ErrorActionPreference = 'Stop'
$PSModuleAutoLoadingPreference = 'None'
function Decode([string]$data) {
    if ([string]::IsNullOrEmpty($data)) { return '' }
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
function Get-HandleFileInfo([Microsoft.Win32.SafeHandles.SafeFileHandle]$handle) {
    $info = [byte[]]::new(52)
    if (-not $native::GetFileInformationByHandle($handle, $info)) {
        $code = [Runtime.InteropServices.Marshal]::GetLastWin32Error()
        throw [ComponentModel.Win32Exception]::new($code)
    }
    $info
}
function Get-HandleAttributes([Microsoft.Win32.SafeHandles.SafeFileHandle]$handle) {
    $info = Get-HandleFileInfo $handle
    [BitConverter]::ToUInt32($info, 0)
}
function Delete-ByHandle([Microsoft.Win32.SafeHandles.SafeFileHandle]$handle) {
    $disposition = [byte[]]@(1)
    if (-not $native::SetFileInformationByHandle($handle, 4, $disposition, 1)) {
        $code = [Runtime.InteropServices.Marshal]::GetLastWin32Error()
        throw [ComponentModel.Win32Exception]::new($code)
    }
}
function Get-Win32Code($exception) {
    if ($null -eq $exception) { return 0 }
    if ($exception -is [ComponentModel.Win32Exception]) { return [int]$exception.NativeErrorCode }
    if ($exception -is [UnauthorizedAccessException]) { return 5 }
    if ($exception -is [IO.IOException]) { return [int]($exception.HResult -band 0xFFFF) }
    if ($null -ne $exception.InnerException) { return (Get-Win32Code $exception.InnerException) }
    return 0
}
function Test-PostManifestLockWin32([int]$code, [bool]$revitRunning) {
    if ($code -eq 32 -or $code -eq 33 -or $code -eq 145) { return $true }
    if ($revitRunning -and ($code -eq 5 -or $code -eq 1314)) { return $true }
    return $false
}
function Test-RevitRunning {
    $procs = [Diagnostics.Process]::GetProcessesByName('Revit')
    try { return ($procs.Length -gt 0) }
    finally { foreach ($p in $procs) { $p.Dispose() } }
}
function Open-GuardedDir([string]$path, [Collections.Generic.List[Microsoft.Win32.SafeHandles.SafeFileHandle]]$list) {
    $g = Open-Guard $path $true ([uint32]2147483648)
    $list.Add($g)
    $a = Get-HandleAttributes $g
    if (($a -band 0x400) -ne 0 -or ($a -band 0x10) -eq 0) { return $false }
    return $true
}
function New-SignalDirAcl {
    $acl = [Security.AccessControl.DirectorySecurity]::new()
    $acl.SetOwner([Security.Principal.SecurityIdentifier]::new([Security.Principal.WellKnownSidType]::BuiltinAdministratorsSid, $null))
    $acl.SetAccessRuleProtection($true, $false)
    $inh = [Security.AccessControl.InheritanceFlags]'ContainerInherit,ObjectInherit'
    $prop = [Security.AccessControl.PropagationFlags]::None
    $allow = [Security.AccessControl.AccessControlType]::Allow
    foreach ($spec in @(
        @([Security.Principal.WellKnownSidType]::LocalSystemSid, [Security.AccessControl.FileSystemRights]::FullControl),
        @([Security.Principal.WellKnownSidType]::BuiltinAdministratorsSid, [Security.AccessControl.FileSystemRights]::FullControl),
        @([Security.Principal.WellKnownSidType]::BuiltinUsersSid, [Security.AccessControl.FileSystemRights]::ReadAndExecute)
    )) {
        $sid = [Security.Principal.SecurityIdentifier]::new($spec[0], $null)
        $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($sid, $spec[1], $inh, $prop, $allow))
    }
    $acl
}
function Test-SignalDirSecurity([string]$path) {
    $cur = [IO.Directory]::GetAccessControl($path)
    if (-not $cur.AreAccessRulesProtected) { return $false }
    $sysSid = [Security.Principal.SecurityIdentifier]::new([Security.Principal.WellKnownSidType]::LocalSystemSid, $null)
    $adminSid = [Security.Principal.SecurityIdentifier]::new([Security.Principal.WellKnownSidType]::BuiltinAdministratorsSid, $null)
    $usersSid = [Security.Principal.SecurityIdentifier]::new([Security.Principal.WellKnownSidType]::BuiltinUsersSid, $null)
    $owner = $cur.GetOwner([Security.Principal.SecurityIdentifier])
    if ($null -eq $owner -or (-not $owner.Equals($sysSid) -and -not $owner.Equals($adminSid))) { return $false }
    $fc = [int][Security.AccessControl.FileSystemRights]::FullControl
    $rx = [int][Security.AccessControl.FileSystemRights]::ReadAndExecute
    $rxAllow = $rx -bor [int][Security.AccessControl.FileSystemRights]::Synchronize
    $hasSys = $false
    $hasAdmin = $false
    $hasUsers = $false
    foreach ($r in $cur.GetAccessRules($true, $true, [Security.Principal.SecurityIdentifier])) {
        if ($r.IsInherited -or $r.AccessControlType -ne [Security.AccessControl.AccessControlType]::Allow) { return $false }
        $rsid = $r.IdentityReference
        $rights = [int]$r.FileSystemRights
        if ($rsid.Equals($sysSid)) {
            if (($rights -band $fc) -ne $fc) { return $false }
            $hasSys = $true
        }
        elseif ($rsid.Equals($adminSid)) {
            if (($rights -band $fc) -ne $fc) { return $false }
            $hasAdmin = $true
        }
        elseif ($rsid.Equals($usersSid)) {
            if (($rights -band (-bnot $rxAllow)) -ne 0 -or ($rights -band $rx) -ne $rx) { return $false }
            $hasUsers = $true
        }
        else {
            return $false
        }
    }
    return ($hasSys -and $hasAdmin -and $hasUsers)
}
function Ensure-GuardedDir([string]$path, [Collections.Generic.List[Microsoft.Win32.SafeHandles.SafeFileHandle]]$list, [Security.AccessControl.DirectorySecurity]$acl) {
    $opened = $false
    try {
        if (-not (Open-GuardedDir $path $list)) { return $false }
        $opened = $true
    }
    catch [ComponentModel.Win32Exception] {
        $e = $_.Exception.NativeErrorCode
        if ($e -ne 2 -and $e -ne 3) { return $false }
    }
    if (-not $opened) {
        if ($null -ne $acl) { [void][IO.Directory]::CreateDirectory($path, $acl) } else { [void][IO.Directory]::CreateDirectory($path) }
        if (-not (Open-GuardedDir $path $list)) { return $false }
    }
    if ($null -ne $acl) {
        [IO.Directory]::SetAccessControl($path, $acl)
        if (-not (Test-SignalDirSecurity $path)) { return $false }
    }
    return $true
}
function Write-ArmedSignal([string]$signalId, [string]$programData) {
    if ([string]::IsNullOrWhiteSpace($signalId) -or $signalId -cnotmatch '^[0-9a-f]{32}$') { return $null }
    if ([string]::IsNullOrWhiteSpace($programData)) { return $null }
    $dirGuards = [Collections.Generic.List[Microsoft.Win32.SafeHandles.SafeFileHandle]]::new()
    $sigHandle = $null
    try {
        if (-not (Open-GuardedDir $programData $dirGuards)) { return $null }
        $nodeAecDir = [IO.Path]::Combine($programData, 'NodeAec')
        if (-not (Ensure-GuardedDir $nodeAecDir $dirGuards $null)) { return $null }
        $signalDir = [IO.Path]::Combine($nodeAecDir, 'uninstall-signals')
        if (-not (Ensure-GuardedDir $signalDir $dirGuards (New-SignalDirAcl))) { return $null }
        $sigFile = [IO.Path]::Combine($signalDir, $signalId + '.armed')
        # CREATE_NEW (1) + FILE_FLAG_OPEN_REPARSE_POINT (0x00200000) + GENERIC_WRITE | DELETE (0x40010000), share Read|Delete (5)
        $sigHandle = $native::CreateFileW($sigFile, [uint32]0x40010000, [uint32]5, [IntPtr]::Zero, [uint32]1, [uint32]0x00200000, [IntPtr]::Zero)
        if ($sigHandle.IsInvalid) {
            $sigHandle.Dispose()
            $sigHandle = $null
            return $null
        }
        $info = Get-HandleFileInfo $sigHandle
        $attrs = [BitConverter]::ToUInt32($info, 0)
        $nLinks = [BitConverter]::ToUInt32($info, 40)
        if (($attrs -band (0x400 -bor 0x10)) -ne 0 -or $nLinks -ne 1) {
            $sigHandle.Dispose()
            $sigHandle = $null
            return $null
        }
        $bytes = [Text.Encoding]::UTF8.GetBytes(""ARMED:$PID"")
        $fs = [IO.FileStream]::new($sigHandle, [IO.FileAccess]::Write, 128, $false)
        try {
            $fs.Write($bytes, 0, $bytes.Length)
            $fs.Flush()
        }
        finally {
            # Dispose FileStream only if we are not returning the handle; keep handle alive for Delete-ByHandle in finally.
        }
        $ret = $sigHandle
        $sigHandle = $null
        return $ret
    }
    catch {
        if ($null -ne $sigHandle) { $sigHandle.Dispose() }
        return $null
    }
    finally {
        for ($idx = $dirGuards.Count - 1; $idx -ge 0; $idx--) { $dirGuards[$idx].Dispose() }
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
$signalHandle = $null
try {
    $target = Decode '@@DATA@@'
    $slug = Decode '@@SLUG@@'
    $signalId = '@@SIGNAL_ID@@'
    $residentTimeoutSeconds = [int]@@RESIDENT_TIMEOUT@@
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

    function Remove-PayloadAndRoot {
        foreach ($item in [IO.Directory]::GetFileSystemEntries($full)) {
            if (-not [string]::Equals($item, $metadata, [StringComparison]::OrdinalIgnoreCase)) {
                Remove-Entry $item
            }
        }

        Delete-ByHandle $metadataStream.SafeFileHandle
        $metadataStream.Dispose()
        $script:metadataStream = $null

        Delete-ByHandle $targetGuard
    }

    $lockedByRevit = $false
    try {
        Remove-PayloadAndRoot
    }
    catch {
        $code = Get-Win32Code $_.Exception
        $revitActive = Test-RevitRunning
        if ($revitActive -and (Test-PostManifestLockWin32 $code $true)) {
            $lockedByRevit = $true
        }
        else {
            throw
        }
    }

    if (-not $lockedByRevit) {
        exit 0
    }

    $signalHandle = Write-ArmedSignal $signalId $programData
    $deadline = [DateTime]::UtcNow.AddSeconds($residentTimeoutSeconds)
    while (Test-RevitRunning) {
        if ([DateTime]::UtcNow -ge $deadline) {
            exit 16
        }
        [Threading.Thread]::Sleep(2000)
    }

    $finalDeleted = $false
    for ($retry = 0; $retry -lt 5; $retry++) {
        try {
            Remove-PayloadAndRoot
            $finalDeleted = $true
            break
        }
        catch {
            $code = Get-Win32Code $_.Exception
            if (-not ($code -eq 5 -or $code -eq 32 -or $code -eq 33 -or $code -eq 145) -or $retry -eq 4) {
                throw
            }
            [Threading.Thread]::Sleep(1000)
        }
    }

    if ($finalDeleted) {
        exit 0
    }
    exit 14
}
catch [ComponentModel.Win32Exception] { Exit-ForWin32 $_.Exception.NativeErrorCode $false }
catch [System.UnauthorizedAccessException] { exit 13 }
catch [System.Security.SecurityException] { exit 13 }
catch [IO.IOException] { Exit-ForWin32 ($_.Exception.HResult -band 0xFFFF) $false }
catch { exit 30 }
finally {
    if ($null -ne $signalHandle) {
        try { Delete-ByHandle $signalHandle } catch { }
        $signalHandle.Dispose()
    }
    if ($null -ne $metadataStream) { $metadataStream.Dispose() }
    for ($index = $guards.Count - 1; $index -ge 0; $index--) { $guards[$index].Dispose() }
}
";

    /// <summary>
    /// Maximum time (in milliseconds) the C# caller waits after UAC approval for the helper to
    /// either exit or signal <see cref="ArmedSignalPrefix"/> before treating it as hung.
    /// </summary>
    internal const int InitialPhaseTimeoutMilliseconds = 30000;

    /// <summary>
    /// Maximum lifetime (in seconds) the resident helper waits for all <c>Revit</c> processes to
    /// exit before giving up and leaving <c>pending-uninstalls.json</c> intact for recovery (24 hours).
    /// </summary>
    internal const int ResidentTimeoutSeconds = 86400;

    /// <summary>Polling cadence (in milliseconds) while waiting for initial exit or armed signal.</summary>
    private const int ArmedSignalPollIntervalMilliseconds = 150;

    /// <summary>Prefix written by the helper into the pre-created handshake file when entering resident mode.</summary>
    internal const string ArmedSignalPrefix = "ARMED:";

    /// <summary>Win32 <c>ERROR_CANCELLED</c>: the user dismissed the UAC prompt.</summary>
    private const int ErrorCancelled = 1223;

    /// <summary>
    /// Target ceiling for <see cref="ProcessStartInfo.Arguments"/> length (&gt;2x headroom under
    /// Windows' 32,767-character process command-line limit).
    /// </summary>
    internal const int MaxArgumentsLength = 16000;

    /// <summary>
    /// Base BMP code point (U+0100, Latin Extended-A) used to pack raw GZip bytes (0..255) into
    /// printable, quote-free UTF-16 characters inside the <c>-EncodedCommand</c> bootstrap.
    /// Avoids double-Base64 inflation (2.67x vs 3.56x) while containing zero ASCII or surrogate chars.
    /// </summary>
    private const char PackedByteBase = '\u0100';

    private const string BootstrapPayloadPrefix = "$ErrorActionPreference='Stop';$p='";
    private const string BootstrapPayloadSuffix =
        "';$b=[byte[]]::new($p.Length);" +
        "for($i=0;$i-lt$p.Length;$i++){$b[$i]=[byte]([int]$p[$i]-256)};" +
        "$r=[IO.StreamReader]::new([IO.Compression.GZipStream]::new([IO.MemoryStream]::new($b),[IO.Compression.CompressionMode]::Decompress),[Text.Encoding]::UTF8);" +
        "try{$s=$r.ReadToEnd()}finally{$r.Dispose()};" +
        ".([scriptblock]::Create($s))";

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
    /// <paramref name="slug"/>. When a <c>Revit</c> process holds a file lock, the helper removes
    /// <c>PackageContents.xml</c>, signals <see cref="ElevatedRemovalOutcome.Armed"/>, and stays
    /// resident to finish deleting the folder and cleaning <paramref name="pendingFilePath"/> when
    /// Revit exits. Never throws.
    /// </summary>
    /// <param name="bundleDir">Validated bundle folder.</param>
    /// <param name="slug">Expected partner product slug, revalidated in the elevated script.</param>
    /// <param name="machineRoot">Fixed machine <c>ApplicationPlugins</c> root.</param>
    /// <param name="pendingFilePath">Optional <c>pending-uninstalls.json</c> path for the helper to clean on completion.</param>
    /// <returns>The observed outcome of the attempt.</returns>
    internal static ElevatedRemovalResult Remove(
        string bundleDir,
        string slug,
        string machineRoot,
        string? pendingFilePath = null)
    {
        string? powerShell = PowerShellPathResolver();
        if (powerShell == null)
        {
            ConnectorLog.Write("WARN", "Auxiliar de remoção como administrador indisponível (Windows PowerShell não encontrado).");
            return new ElevatedRemovalResult(ElevatedRemovalOutcome.Rejected, ElevatedRemovalBlockReason.HelperUnavailable);
        }

        return RemoveCore(
            bundleDir,
            slug,
            machineRoot,
            powerShell,
            ElevatedLauncher,
            PathProbe.ObserveDirectory,
            PathProbe.ObserveFile,
            pendingFilePath);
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
    /// <param name="pendingFilePath">Optional pending queue path encoded into the helper.</param>
    /// <returns>The observed outcome of the attempt.</returns>
    internal static ElevatedRemovalResult RemoveForTests(
        string bundleDir,
        string slug,
        string machineRoot,
        string powerShellPath,
        Func<ProcessStartInfo, int>? startProcess,
        Func<string, PathState> observeDirectory,
        Func<string, PathState> observeFile,
        string? pendingFilePath = null)
    {
        return RemoveCore(
            bundleDir,
            slug,
            machineRoot,
            powerShellPath,
            startProcess ?? ElevatedLauncher,
            observeDirectory,
            observeFile,
            pendingFilePath);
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
    /// Validates that <paramref name="signalId"/> is a 32-character lowercase hexadecimal token
    /// (GUID in <c>"N"</c> format). Never accepts paths, separators, or arbitrary strings.
    /// </summary>
    /// <param name="signalId">Candidate signal token.</param>
    /// <returns><c>true</c> only for a strict 32-char lowercase hex token.</returns>
    internal static bool IsValidSignalId(string? signalId)
    {
        if (string.IsNullOrEmpty(signalId) || signalId!.Length != 32)
        {
            return false;
        }

        for (int i = 0; i < signalId.Length; i++)
        {
            char c = signalId[i];
            bool hex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f');
            if (!hex)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Trusted machine-scoped signal directory (<c>%ProgramData%\NodeAec\uninstall-signals</c>).
    /// The elevated helper derives this path itself from <see cref="Environment.SpecialFolder.CommonApplicationData"/>
    /// and never accepts an arbitrary path from the non-elevated caller.
    /// </summary>
    /// <returns>Absolute signal directory path.</returns>
    internal static string SignalDirectory() =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "NodeAec",
            "uninstall-signals");

    /// <summary>
    /// Resolves and validates the signal file path under <paramref name="programDataRoot"/> for
    /// <paramref name="signalId"/>. Rejects invalid tokens, path traversal, reparse points in
    /// any expected ancestor (<c>programDataRoot</c>, <c>NodeAec</c>, <c>uninstall-signals</c>),
    /// pre-existing files (mirroring <c>CREATE_NEW</c>), and hardlinks (<paramref name="observedLinkCount"/> &gt; 1).
    /// </summary>
    /// <param name="programDataRoot">Trusted OS <c>CommonApplicationData</c> root.</param>
    /// <param name="signalId">32-char lowercase hex signal token.</param>
    /// <param name="fullPath">Resolved signal file path when valid; <c>null</c> otherwise.</param>
    /// <param name="rejectExisting">When <c>true</c> (helper write guard), rejects any pre-existing file/link.</param>
    /// <param name="observedLinkCount">Observed NTFS/POSIX hardlink count (1 for a normal file; &gt; 1 rejects hardlink).</param>
    /// <returns><c>true</c> only when the signal target is strictly inside the trusted tree and passes all guards.</returns>
    internal static bool TryValidateSignalTarget(
        string programDataRoot,
        string? signalId,
        out string? fullPath,
        bool rejectExisting = true,
        int observedLinkCount = 1)
    {
        fullPath = null;
        try
        {
            if (string.IsNullOrWhiteSpace(programDataRoot) || !IsValidSignalId(signalId) || observedLinkCount != 1)
            {
                return false;
            }

            string root = PathProbe.NormalizeDirectory(programDataRoot);
            if (!Path.IsPathRooted(root))
            {
                return false;
            }

            string nodeAecDir = Path.Combine(root, "NodeAec");
            string signalDir = Path.Combine(nodeAecDir, "uninstall-signals");
            string candidate = Path.GetFullPath(Path.Combine(signalDir, signalId! + ".armed"));

            string? candidateParent = Path.GetDirectoryName(candidate);
            if (candidateParent == null ||
                !string.Equals(PathProbe.NormalizeDirectory(candidateParent), PathProbe.NormalizeDirectory(signalDir), StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            // Reject reparse points on any existing ancestor in the trusted signal chain.
            foreach (string ancestor in new[] { root, nodeAecDir, signalDir })
            {
                if (Directory.Exists(ancestor) && PathProbe.IsReparsePoint(ancestor))
                {
                    return false;
                }

                if (File.Exists(ancestor))
                {
                    return false;
                }
            }

            if (File.Exists(candidate) || Directory.Exists(candidate))
            {
                if (rejectExisting || PathProbe.IsReparsePoint(candidate))
                {
                    return false;
                }
            }

            fullPath = candidate;
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Classifies whether a Win32 error encountered after <c>PackageContents.xml</c> was already
    /// removed by the elevated helper should arm the resident waiter. Under Windows, calling
    /// <c>SetFileInformationByHandle(FileDispositionInfo)</c> on a DLL mapped into <c>Revit.exe</c>
    /// returns <c>STATUS_CANNOT_DELETE</c> -&gt; Win32 <c>5</c> (<c>ERROR_ACCESS_DENIED</c>), in
    /// addition to sharing/lock codes <c>32</c>/<c>33</c>/<c>145</c>. Because the helper is already
    /// elevated and successfully deleted the manifest in the same folder, those codes while Revit
    /// is running indicate a loaded-module lock rather than an ACL refusal.
    /// </summary>
    /// <param name="win32ErrorCode">Observed Win32 native error code.</param>
    /// <param name="manifestRemoved">Whether <c>PackageContents.xml</c> was already removed.</param>
    /// <param name="revitRunning">Whether any <c>Revit</c> process is currently running.</param>
    /// <returns><c>true</c> when the helper should enter resident wait mode.</returns>
    internal static bool ShouldArmResidentForError(int win32ErrorCode, bool manifestRemoved, bool revitRunning)
    {
        if (!manifestRemoved || !revitRunning)
        {
            return false;
        }

        return win32ErrorCode == 5 ||
               win32ErrorCode == 32 ||
               win32ErrorCode == 33 ||
               win32ErrorCode == 145 ||
               win32ErrorCode == 1314;
    }

    /// <summary>
    /// Whether a Win32 error during the short post-Revit-exit retry loop should be retried
    /// (covering transient DLL unmapping delays that return 5, 32, 33, or 145).
    /// </summary>
    /// <param name="win32ErrorCode">Observed Win32 native error code.</param>
    /// <returns><c>true</c> when a short retry is appropriate.</returns>
    internal static bool ShouldRetryAfterRevitExit(int win32ErrorCode)
    {
        return win32ErrorCode == 5 ||
               win32ErrorCode == 32 ||
               win32ErrorCode == 33 ||
               win32ErrorCode == 145;
    }

    /// <summary>
    /// Builds the start info for the elevated helper: fixed process, fixed script, no command
    /// line quoting of user data. The UAC prompt is requested with <c>runas</c>. The inline
    /// <c>-EncodedCommand</c> has no script file, so no execution-policy switch is needed.
    /// </summary>
    /// <param name="powerShellPath">OS-protected PowerShell executable.</param>
    /// <param name="bundleDir">Validated bundle folder encoded into the script payload.</param>
    /// <param name="slug">Expected product slug encoded separately from the path.</param>
    /// <param name="armedSignalId">Optional 32-char lowercase hex token for the ProgramData armed signal.</param>
    /// <param name="residentTimeoutSeconds">Maximum resident wait duration in seconds.</param>
    /// <returns>Start info ready for <see cref="Process.Start(ProcessStartInfo)"/>.</returns>
    internal static ProcessStartInfo BuildStartInfo(
        string powerShellPath,
        string bundleDir,
        string slug,
        string? armedSignalId = null,
        int residentTimeoutSeconds = ResidentTimeoutSeconds)
    {
        string script = BuildScript(bundleDir, slug, armedSignalId, residentTimeoutSeconds);
        string bootstrap = BuildCompressedBootstrap(script);
        var startInfo = new ProcessStartInfo
        {
            FileName = powerShellPath,
            Arguments = "-NoLogo -NoProfile -NonInteractive -WindowStyle Hidden -EncodedCommand " +
                        EncodeCommand(bootstrap),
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

    /// <summary>
    /// Compresses <paramref name="script"/> with GZip (<see cref="CompressionLevel.Optimal"/>) and
    /// wraps it in a minimal PowerShell 5.1 bootstrap that decompresses in memory and dot-sources the
    /// exact scriptblock in the top-level scope (preserving all functions, guards, and exit codes).
    /// </summary>
    /// <param name="script">Full PowerShell helper script produced by <see cref="BuildScript"/>.</param>
    /// <returns>Compact bootstrap command ready for <see cref="EncodeCommand"/>.</returns>
    internal static string BuildCompressedBootstrap(string script)
    {
        byte[] utf8 = Encoding.UTF8.GetBytes(script ?? string.Empty);
        byte[] compressed;
        using (var output = new MemoryStream())
        {
            using (var gzip = new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true))
            {
                gzip.Write(utf8, 0, utf8.Length);
            }

            compressed = output.ToArray();
        }

        char[] packed = new char[compressed.Length];
        for (int i = 0; i < compressed.Length; i++)
        {
            packed[i] = (char)(PackedByteBase + compressed[i]);
        }

        return BootstrapPayloadPrefix + new string(packed) + BootstrapPayloadSuffix;
    }

    /// <summary>
    /// Inverse of <see cref="BuildCompressedBootstrap"/>: extracts and decompresses the underlying
    /// PowerShell script from a bootstrap command (used by unit tests to prove lossless transport).
    /// </summary>
    /// <param name="bootstrap">UTF-16 decoded command text from <c>-EncodedCommand</c>.</param>
    /// <returns>The exact decompressed PowerShell script.</returns>
    internal static string DecodeBootstrapScript(string bootstrap)
    {
        if (string.IsNullOrEmpty(bootstrap) ||
            !bootstrap.StartsWith(BootstrapPayloadPrefix, StringComparison.Ordinal) ||
            !bootstrap.EndsWith(BootstrapPayloadSuffix, StringComparison.Ordinal))
        {
            throw new FormatException("Bootstrap do auxiliar elevado em formato inesperado.");
        }

        int payloadLength = bootstrap.Length - BootstrapPayloadPrefix.Length - BootstrapPayloadSuffix.Length;
        byte[] compressed = new byte[payloadLength];
        for (int i = 0; i < payloadLength; i++)
        {
            int value = bootstrap[BootstrapPayloadPrefix.Length + i] - PackedByteBase;
            if (value < 0 || value > 255)
            {
                throw new FormatException("Payload compactado do auxiliar elevado contém caractere inválido.");
            }

            compressed[i] = (byte)value;
        }

        using var input = new MemoryStream(compressed);
        using var gzip = new GZipStream(input, CompressionMode.Decompress);
        using var reader = new StreamReader(gzip, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    /// <summary>
    /// Generates the fixed helper script with the base64 bundle path, slug, and optional
    /// validated 32-hex signal token inserted. Arbitrary paths passed as <paramref name="armedSignalId"/>
    /// are rejected and replaced with an empty string.
    /// </summary>
    /// <param name="bundleDir">Validated bundle folder.</param>
    /// <param name="slug">Expected product slug.</param>
    /// <param name="armedSignalId">Optional 32-char lowercase hex token (non-hex values are dropped).</param>
    /// <param name="residentTimeoutSeconds">Maximum resident lifetime in seconds.</param>
    /// <returns>Full PowerShell script text.</returns>
    internal static string BuildScript(
        string bundleDir,
        string slug,
        string? armedSignalId = null,
        int residentTimeoutSeconds = ResidentTimeoutSeconds)
    {
        string payload = Convert.ToBase64String(Encoding.UTF8.GetBytes(bundleDir ?? string.Empty));
        string slugPayload = Convert.ToBase64String(Encoding.UTF8.GetBytes(slug ?? string.Empty));
        string safeSignalId = IsValidSignalId(armedSignalId) ? armedSignalId! : string.Empty;
        int safeTimeout = Math.Max(1, residentTimeoutSeconds);
        return ScriptTemplate
            .Replace("@@DATA@@", payload)
            .Replace("@@SLUG@@", slugPayload)
            .Replace("@@SIGNAL_ID@@", safeSignalId)
            .Replace("@@RESIDENT_TIMEOUT@@", safeTimeout.ToString(System.Globalization.CultureInfo.InvariantCulture));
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
        Func<string, PathState> observeFile,
        string? pendingFilePath = null)
    {
        if (!IsEligibleForElevation(bundleDir, machineRoot) || !ProductSlugs.IsValid(slug))
        {
            ConnectorLog.Write("WARN", $"Remoção elevada recusada para {SafeName(bundleDir)}: caminho ou produto fora do escopo permitido.");
            return new ElevatedRemovalResult(ElevatedRemovalOutcome.Rejected, ElevatedRemovalBlockReason.Rejected);
        }

        bool useProductionSignal = startProcess == StartElevated;
        string? armedSignalId = useProductionSignal ? Guid.NewGuid().ToString("N") : null;
        string? armedSignalPath = null;
        if (useProductionSignal && armedSignalId != null)
        {
            string programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
            if (TryValidateSignalTarget(programData, armedSignalId, out string? resolvedPath, rejectExisting: false))
            {
                armedSignalPath = resolvedPath;
            }
        }

        string manifestPath = Path.Combine(bundleDir, "PackageContents.xml");
        ProcessStartInfo startInfo = BuildStartInfo(
            powerShellPath,
            bundleDir,
            slug,
            armedSignalId,
            ResidentTimeoutSeconds);
        int exitCode;
        try
        {
            exitCode = useProductionSignal
                ? StartElevatedWithSignal(
                    startInfo,
                    armedSignalPath,
                    () => observeFile(manifestPath) == PathState.Missing,
                    ResidentTimeoutSeconds)
                : startProcess(startInfo);
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorCancelled)
        {
            ConnectorLog.Write("INFO", $"Remoção elevada cancelada pelo usuário: {SafeName(bundleDir)}.");
            return new ElevatedRemovalResult(ElevatedRemovalOutcome.Cancelled, ElevatedRemovalBlockReason.None);
        }
        catch (HelperArmedException ex)
        {
            return VerifyArmedOutcome(bundleDir, observeDirectory, observeFile, ex);
        }
        catch (HelperStillRunningException ex)
        {
            return HandleTimedOutHelper(bundleDir, observeDirectory, observeFile, ex);
        }
        catch (Win32Exception ex)
        {
            string detail = SanitizeLogMessage(ex.Message, bundleDir);
            ConnectorLog.Write(
                "WARN",
                $"Remoção elevada não pôde ser iniciada para {SafeName(bundleDir)}: Win32Exception (NativeErrorCode={ex.NativeErrorCode}): {detail}.");
            return new ElevatedRemovalResult(
                ElevatedRemovalOutcome.Failed,
                ElevatedRemovalBlockReason.LaunchFailed,
                launchErrorCode: ex.NativeErrorCode);
        }
        catch (Exception ex)
        {
            string detail = SanitizeLogMessage(ex.Message, bundleDir);
            ConnectorLog.Write(
                "WARN",
                $"Remoção elevada não pôde ser iniciada para {SafeName(bundleDir)}: {ex.GetType().Name}: {detail}.");
            return new ElevatedRemovalResult(
                ElevatedRemovalOutcome.Failed,
                ElevatedRemovalBlockReason.LaunchFailed);
        }

        // The helper's exit code is never trusted as proof: success exists only when BOTH the
        // folder and the fixed manifest name are observed missing. Inconsistent or inconclusive
        // probes stay failures.
        PathState folder = observeDirectory(bundleDir);
        PathState manifest = observeFile(manifestPath);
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

    /// <summary>
    /// Resolves a helper whose initial phase timed out without exiting or writing a signal file.
    /// If <c>PackageContents.xml</c> is already gone, the plugin is disabled and the running
    /// helper is treated as <see cref="ElevatedRemovalOutcome.Armed"/> (with <c>CompletionTask = null</c>)
    /// rather than blocking <c>IsOperationBusy</c> for hours. Only when the manifest is still
    /// present is the helper classified as genuinely <see cref="ElevatedRemovalOutcome.InProgress"/>.
    /// </summary>
    private static ElevatedRemovalResult HandleTimedOutHelper(
        string bundleDir,
        Func<string, PathState> observeDirectory,
        Func<string, PathState> observeFile,
        HelperStillRunningException ex)
    {
        PathState folder = observeDirectory(bundleDir);
        PathState manifest = observeFile(Path.Combine(bundleDir, "PackageContents.xml"));
        if (folder == PathState.Missing && manifest == PathState.Missing)
        {
            ConnectorLog.Write("INFO", $"Remoção elevada concluída durante a verificação de tempo limite: {SafeName(bundleDir)}.");
            return new ElevatedRemovalResult(ElevatedRemovalOutcome.Removed, ElevatedRemovalBlockReason.None);
        }

        if (folder == PathState.Present && manifest == PathState.Missing)
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            int? helperPid = ex.HelperPid.HasValue && ex.HelperPid.Value > 0 ? ex.HelperPid : null;
            ConnectorLog.Write("INFO", $"Manifesto já removido com auxiliar ativo para {SafeName(bundleDir)}; tratando como limpeza armada sem bloquear a UI.");
            return new ElevatedRemovalResult(
                ElevatedRemovalOutcome.Armed,
                ElevatedRemovalBlockReason.Locked,
                completionTask: null,
                armedHelperPid: helperPid,
                armedAtUtc: now,
                armedExpiresAtUtc: now.AddSeconds(ResidentTimeoutSeconds));
        }

        ConnectorLog.Write("WARN", $"Auxiliar elevado continua em execução para {SafeName(bundleDir)}; aguardando término.");
        return new ElevatedRemovalResult(ElevatedRemovalOutcome.InProgress, ElevatedRemovalBlockReason.InProgress, ex.CompletionTask);
    }

    /// <summary>
    /// Independently verifies disk state after the helper signalled <c>ARMED</c>. Even a resident
    /// helper is never trusted without observing <c>PackageContents.xml</c> missing.
    /// </summary>
    private static ElevatedRemovalResult VerifyArmedOutcome(
        string bundleDir,
        Func<string, PathState> observeDirectory,
        Func<string, PathState> observeFile,
        HelperArmedException armed)
    {
        PathState folder = observeDirectory(bundleDir);
        PathState manifest = observeFile(Path.Combine(bundleDir, "PackageContents.xml"));
        if (folder == PathState.Missing && manifest == PathState.Missing)
        {
            ConnectorLog.Write("INFO", $"Remoção elevada concluída imediatamente após armar: {SafeName(bundleDir)}.");
            return new ElevatedRemovalResult(ElevatedRemovalOutcome.Removed, ElevatedRemovalBlockReason.None);
        }

        if (folder == PathState.Present && manifest == PathState.Missing)
        {
            ConnectorLog.Write("INFO", $"Limpeza automática armada para {SafeName(bundleDir)}; aguardando fechamento do Revit.");
            return new ElevatedRemovalResult(
                ElevatedRemovalOutcome.Armed,
                ElevatedRemovalBlockReason.Locked,
                completionTask: null,
                armedHelperPid: armed.HelperPid,
                armedAtUtc: armed.ArmedAtUtc,
                armedExpiresAtUtc: armed.ArmedExpiresAtUtc);
        }

        ConnectorLog.Write("WARN", $"Auxiliar elevado sinalizou limpeza armada sem desativar o manifesto de {SafeName(bundleDir)}.");
        return new ElevatedRemovalResult(ElevatedRemovalOutcome.Failed, ElevatedRemovalBlockReason.Unknown);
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
            case 16: // resident helper timed out waiting for Revit to exit
                return ElevatedRemovalBlockReason.Locked;
            case 20: // scope or identity rejected by helper
                return ElevatedRemovalBlockReason.Rejected;
            case 15: // unclassified native/IO error
            default:
                return ElevatedRemovalBlockReason.Unknown;
        }
    }

    /// <summary>
    /// Internal signal that the elevated helper deleted <c>PackageContents.xml</c>, hit a Revit
    /// file lock, and entered resident wait mode (detached from UI busy state).
    /// </summary>
    internal sealed class HelperArmedException : Exception
    {
        /// <summary>Creates the armed signal with resident process metadata.</summary>
        /// <param name="helperPid">OS process id of the resident elevated helper, when available.</param>
        /// <param name="armedAtUtc">When the helper armed itself (UTC).</param>
        /// <param name="armedExpiresAtUtc">When the helper's resident lifetime expires (UTC).</param>
        public HelperArmedException(int? helperPid, DateTimeOffset armedAtUtc, DateTimeOffset armedExpiresAtUtc)
            : base("Auxiliar elevado armado aguardando fechamento do Revit.")
        {
            HelperPid = helperPid.HasValue && helperPid.Value > 0 ? helperPid : null;
            ArmedAtUtc = armedAtUtc;
            ArmedExpiresAtUtc = armedExpiresAtUtc;
        }

        /// <summary>OS process id of the resident elevated helper, when known.</summary>
        public int? HelperPid { get; }

        /// <summary>When the helper armed itself (UTC).</summary>
        public DateTimeOffset ArmedAtUtc { get; }

        /// <summary>When the helper's resident lifetime expires (UTC).</summary>
        public DateTimeOffset ArmedExpiresAtUtc { get; }
    }

    /// <summary>
    /// Internal signal that the elevated helper timed out during its initial phase without
    /// signalling armed and could not be confirmed terminated (for example, a non-elevated
    /// process cannot kill an elevated child on Windows).
    /// </summary>
    internal sealed class HelperStillRunningException : TimeoutException
    {
        /// <summary>Creates the exception with an optional task that completes when the helper exits.</summary>
        /// <param name="message">Diagnostic message.</param>
        /// <param name="completionTask">Task completing when the process exits, if available.</param>
        /// <param name="inner">Optional inner exception from <see cref="Process.Kill"/>.</param>
        /// <param name="helperPid">OS process id of the still-running helper, when known.</param>
        public HelperStillRunningException(
            string message,
            System.Threading.Tasks.Task? completionTask = null,
            Exception? inner = null,
            int? helperPid = null)
            : base(message, inner)
        {
            CompletionTask = completionTask;
            HelperPid = helperPid.HasValue && helperPid.Value > 0 ? helperPid : null;
        }

        /// <summary>Completes once the background helper process exits.</summary>
        public System.Threading.Tasks.Task? CompletionTask { get; }

        /// <summary>OS process id of the still-running helper, when known.</summary>
        public int? HelperPid { get; }
    }

    /// <summary>Outcome of waiting for the helper's initial phase (exit, armed, or timed out).</summary>
    internal enum InitialPhaseWaitState
    {
        /// <summary>The helper exited within the initial phase timeout.</summary>
        Exited,

        /// <summary>The helper signalled <c>ARMED:&lt;pid&gt;</c> and entered resident mode.</summary>
        Armed,

        /// <summary>The initial phase timeout elapsed with neither exit nor armed signal (hung helper).</summary>
        TimedOut,
    }

    /// <summary>
    /// Parses the content of the armed-handshake file (<c>ARMED:&lt;pid&gt;</c>).
    /// </summary>
    /// <param name="content">File text.</param>
    /// <param name="helperPid">Parsed positive OS process id when valid.</param>
    /// <returns><c>true</c> when <paramref name="content"/> is a valid armed signal.</returns>
    internal static bool TryParseArmedSignal(string? content, out int helperPid)
    {
        helperPid = 0;
        if (string.IsNullOrWhiteSpace(content))
        {
            return false;
        }

        string trimmed = content!.Trim();
        if (!trimmed.StartsWith(ArmedSignalPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        string pidText = trimmed.Substring(ArmedSignalPrefix.Length).Trim();
        return int.TryParse(
                   pidText,
                   System.Globalization.NumberStyles.None,
                   System.Globalization.CultureInfo.InvariantCulture,
                   out helperPid) &&
               helperPid > 0;
    }

    /// <summary>
    /// Pure polling loop distinguishing fast exit, resident armed handoff, and initial-phase
    /// timeout (hung helper). Exposed internally for deterministic unit tests.
    /// </summary>
    /// <param name="waitForExit">Waits up to N milliseconds for process exit and returns whether it exited.</param>
    /// <param name="readExitCode">Reads the exit code once <paramref name="waitForExit"/> returns <c>true</c>.</param>
    /// <param name="pollArmedPid">Returns a positive helper PID once the armed signal is observed, else <c>null</c>.</param>
    /// <param name="timeoutMilliseconds">Maximum milliseconds to wait before reporting <see cref="InitialPhaseWaitState.TimedOut"/>.</param>
    /// <param name="pollIntervalMilliseconds">Wait slice per iteration.</param>
    /// <returns>The wait state, exit code (when exited), and armed helper PID (when armed).</returns>
    internal static (InitialPhaseWaitState State, int ExitCode, int ArmedPid) WaitForInitialPhaseOrArmed(
        Func<int, bool> waitForExit,
        Func<int> readExitCode,
        Func<int?> pollArmedPid,
        int timeoutMilliseconds,
        int pollIntervalMilliseconds = ArmedSignalPollIntervalMilliseconds)
    {
        int safePoll = Math.Max(1, pollIntervalMilliseconds);
        var stopwatch = Stopwatch.StartNew();
        while (true)
        {
            int? armedPid = pollArmedPid();
            if (armedPid.HasValue && armedPid.Value > 0)
            {
                return (InitialPhaseWaitState.Armed, 0, armedPid.Value);
            }

            long remaining = timeoutMilliseconds - stopwatch.ElapsedMilliseconds;
            if (remaining <= 0)
            {
                if (waitForExit(0))
                {
                    return (InitialPhaseWaitState.Exited, readExitCode(), 0);
                }

                armedPid = pollArmedPid();
                if (armedPid.HasValue && armedPid.Value > 0)
                {
                    return (InitialPhaseWaitState.Armed, 0, armedPid.Value);
                }

                return (InitialPhaseWaitState.TimedOut, -2, 0);
            }

            int slice = (int)Math.Min(safePoll, remaining);
            if (waitForExit(slice))
            {
                return (InitialPhaseWaitState.Exited, readExitCode(), 0);
            }
        }
    }

    private static int StartElevated(ProcessStartInfo startInfo)
    {
        return StartElevatedWithSignal(startInfo, armedSignalPath: null, isManifestMissing: null, ResidentTimeoutSeconds);
    }

    private static int StartElevatedWithSignal(
        ProcessStartInfo startInfo,
        string? armedSignalPath,
        Func<bool>? isManifestMissing,
        int residentTimeoutSeconds)
    {
        Process? process = Process.Start(startInfo);
        if (process == null)
        {
            return -1;
        }

        int? helperPid = TryGetProcessId(process);
        bool transferOwnership = false;
        try
        {
            var waitResult = WaitForInitialPhaseOrArmed(
                ms => process.WaitForExit(ms),
                () => process.ExitCode,
                () => TryReadArmedSignal(armedSignalPath, out int pid) ? pid : (int?)null,
                InitialPhaseTimeoutMilliseconds,
                ArmedSignalPollIntervalMilliseconds);

            if (waitResult.State == InitialPhaseWaitState.Exited)
            {
                return waitResult.ExitCode;
            }

            if (waitResult.State == InitialPhaseWaitState.Armed)
            {
                // Detach without killing: disposing our Process wrapper only closes our handle;
                // the elevated PowerShell helper continues running hidden until Revit exits.
                DateTimeOffset now = DateTimeOffset.UtcNow;
                throw new HelperArmedException(
                    waitResult.ArmedPid,
                    now,
                    now.AddSeconds(Math.Max(1, residentTimeoutSeconds)));
            }

            // If the manifest is already gone when the initial timeout expires (for instance when
            // the signal file could not be written or read), never kill the helper — it is already
            // resident waiting for Revit. Detach cleanly as Armed so the UI stays responsive.
            if (isManifestMissing != null && isManifestMissing())
            {
                DateTimeOffset now = DateTimeOffset.UtcNow;
                throw new HelperArmedException(
                    helperPid,
                    now,
                    now.AddSeconds(Math.Max(1, residentTimeoutSeconds)));
            }

            // Initial phase timed out without exit, armed signal, or manifest removal: treat as hung.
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
                killError,
                helperPid);
        }
        finally
        {
            if (!transferOwnership)
            {
                process.Dispose();
            }
        }
    }

    private static int? TryGetProcessId(Process process)
    {
        try
        {
            int id = process.Id;
            return id > 0 ? id : (int?)null;
        }
        catch
        {
            return null;
        }
    }

    private static bool TryReadArmedSignal(string? signalPath, out int helperPid)
    {
        helperPid = 0;
        if (string.IsNullOrWhiteSpace(signalPath))
        {
            return false;
        }

        try
        {
            if (PathProbe.IsReparsePoint(signalPath!))
            {
                return false;
            }

            using var stream = new FileStream(
                signalPath!,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length == 0 || stream.Length > 128)
            {
                return false;
            }

            using var reader = new StreamReader(stream, Encoding.UTF8);
            return TryParseArmedSignal(reader.ReadToEnd(), out helperPid);
        }
        catch
        {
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

    /// <summary>
    /// Formats an exception message for the local log: single-line, bounded length, and with any
    /// occurrence of <paramref name="bundleDir"/> redacted to <see cref="SafeName"/>.
    /// </summary>
    internal static string SanitizeLogMessage(string? message, string bundleDir)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return "(sem detalhes)";
        }

        string text = message!.Trim();
        if (!string.IsNullOrWhiteSpace(bundleDir))
        {
            int idx = text.IndexOf(bundleDir, StringComparison.OrdinalIgnoreCase);
            while (idx >= 0)
            {
                string safe = SafeName(bundleDir);
                text = text.Substring(0, idx) + safe + text.Substring(idx + bundleDir.Length);
                idx = text.IndexOf(bundleDir, idx + safe.Length, StringComparison.OrdinalIgnoreCase);
            }
        }

        var sb = new StringBuilder(Math.Min(text.Length, 200));
        bool lastSpace = false;
        for (int i = 0; i < text.Length && sb.Length < 200; i++)
        {
            char c = text[i];
            if (char.IsControl(c) || char.IsWhiteSpace(c))
            {
                if (!lastSpace)
                {
                    sb.Append(' ');
                    lastSpace = true;
                }
            }
            else
            {
                sb.Append(c);
                lastSpace = false;
            }
        }

        string sanitized = sb.ToString().Trim();
        return string.IsNullOrEmpty(sanitized) ? "(sem detalhes)" : sanitized;
    }
}
