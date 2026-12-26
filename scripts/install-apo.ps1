# install-apo.ps1 — Install and attach Halo PixelBar Parametric EQ APO (EFX) to the Halo PixelBar audio endpoint
# Must be run as Administrator (or pass -Elevate to trigger UAC prompt).
param(
    [string]$DllSource = (Join-Path (Split-Path -Parent $PSScriptRoot) 'src\PixelBar.Apo\build\PixelBarApo.dll'),
    [switch]$Elevate,
    [switch]$NoRestartAudio
)

$ErrorActionPreference = 'Stop'

$principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    if ($Elevate) {
        $argList = "-NoProfile -ExecutionPolicy Bypass -File `"$PSCommandPath`" -DllSource `"$DllSource`""
        if ($NoRestartAudio) { $argList += " -NoRestartAudio" }
        Start-Process powershell.exe -Verb RunAs -ArgumentList $argList -Wait
        exit 0
    }
    throw "Administrator privileges are required to register a Windows Audio APO. Re-run in an elevated PowerShell or pass -Elevate."
}

$clsid       = '{E4A7C910-5B2D-4F88-9C3E-7A1F2B8D4E60}'
$modeDefault = '{C18E2F7E-933D-4965-B7D1-1EEF228D2AF3}'
$deployDir   = 'C:\ProgramData\PixelBar'
$deployDll   = Join-Path $deployDir 'PixelBarApo.dll'
$backupPath  = Join-Path $deployDir 'fx-backup.json'
$logPath     = Join-Path $deployDir 'install-apo.log'

New-Item -ItemType Directory -Force -Path $deployDir | Out-Null

function Write-Log([string]$msg) {
    $line = "[$(Get-Date -Format 'HH:mm:ss')] $msg"
    Write-Host $line
    Add-Content -Path $logPath -Value $line -Encoding UTF8
}

Set-Content -Path $logPath -Value "=== PixelBar APO Install $(Get-Date -Format 'yyyy-MM-dd HH:mm:ss') ===" -Encoding UTF8

try {
    if (-not (Test-Path $DllSource)) {
        throw "PixelBarApo.dll not found at $DllSource. Run src\PixelBar.Apo\build-apo.ps1 first."
    }

    # 1. Prepare ProgramData\PixelBar ACLs for LOCAL SERVICE (S-1-5-19) + Users (S-1-5-32-545)
    Write-Log "Configuring ACLs on $deployDir..."
    icacls $deployDir /grant "*S-1-5-19:(OI)(CI)M" /grant "*S-1-5-32-545:(OI)(CI)M" /T /Q | Out-Null

    # 2. Stop Audiosrv temporarily so PixelBarApo.dll can be deployed/updated cleanly
    $stoppedAudio = $false
    if (-not $NoRestartAudio) {
        $svc = Get-Service -Name Audiosrv -ErrorAction SilentlyContinue
        if ($svc -and $svc.Status -eq 'Running') {
            Write-Log 'Stopping Audiosrv...'
            Stop-Service -Name Audiosrv -Force
            Start-Sleep -Milliseconds 600
            $stoppedAudio = $true
        }
    }

    try {
        Copy-Item -Path $DllSource -Destination $deployDll -Force
        icacls $deployDll /grant "*S-1-5-19:RX" /grant "*S-1-5-32-545:RX" /Q | Out-Null
        Remove-Item (Join-Path $deployDir 'apo-trace.log') -Force -ErrorAction SilentlyContinue
        Remove-Item (Join-Path $deployDir 'apo-status.json') -Force -ErrorAction SilentlyContinue
        Write-Log "Deployed DLL: $deployDll ($((Get-Item $deployDll).Length) bytes)"

        # 3. Register COM InprocServer32
        $clsidPath = "HKLM:\SOFTWARE\Classes\CLSID\$clsid"
        $inprocPath = "$clsidPath\InprocServer32"
        New-Item -Path $inprocPath -Force | Out-Null
        Set-ItemProperty -Path $clsidPath -Name '(default)' -Value 'Halo PixelBar Parametric EQ APO'
        Set-ItemProperty -Path $inprocPath -Name '(default)' -Value $deployDll
        Set-ItemProperty -Path $inprocPath -Name 'ThreadingModel' -Value 'Both'
        Write-Log "Registered COM CLSID $clsid"

        # 4. Register Windows AudioEngine AudioProcessingObjects metadata
        $apoRegPath = "HKLM:\SOFTWARE\Classes\AudioEngine\AudioProcessingObjects\$clsid"
        New-Item -Path $apoRegPath -Force | Out-Null
        Set-ItemProperty -Path $apoRegPath -Name 'FriendlyName'         -Value 'Halo PixelBar Parametric EQ APO' -Type String
        Set-ItemProperty -Path $apoRegPath -Name 'Copyright'            -Value 'PixelBar Audio EQ Driver'        -Type String
        Set-ItemProperty -Path $apoRegPath -Name 'MajorVersion'         -Value 1                                  -Type DWord
        Set-ItemProperty -Path $apoRegPath -Name 'MinorVersion'         -Value 0                                  -Type DWord
        Set-ItemProperty -Path $apoRegPath -Name 'Flags'                -Value 15                                 -Type DWord
        Set-ItemProperty -Path $apoRegPath -Name 'MinInputConnections'  -Value 1                                  -Type DWord
        Set-ItemProperty -Path $apoRegPath -Name 'MaxInputConnections'  -Value 1                                  -Type DWord
        Set-ItemProperty -Path $apoRegPath -Name 'MinOutputConnections' -Value 1                                  -Type DWord
        Set-ItemProperty -Path $apoRegPath -Name 'MaxOutputConnections' -Value 1                                  -Type DWord
        Set-ItemProperty -Path $apoRegPath -Name 'MaxInstances'         -Value ([uint32]::MaxValue)               -Type DWord
        Set-ItemProperty -Path $apoRegPath -Name 'NumAPOInterfaces'     -Value 5                                  -Type DWord
        Set-ItemProperty -Path $apoRegPath -Name 'APOInterface0'        -Value '{FD7F2B29-24D0-4B5C-B177-592C39F9CA10}' -Type String
        Set-ItemProperty -Path $apoRegPath -Name 'APOInterface1'        -Value '{9E1D6A6D-DDBC-4E95-A4C7-AD64BA37846C}' -Type String
        Set-ItemProperty -Path $apoRegPath -Name 'APOInterface2'        -Value '{0E5ED805-ABA6-49C3-8F9A-2B8C889C4FA8}' -Type String
        Set-ItemProperty -Path $apoRegPath -Name 'APOInterface3'        -Value '{5FA00F27-ADD6-499A-8A9D-6B98521FA75B}' -Type String
        Set-ItemProperty -Path $apoRegPath -Name 'APOInterface4'        -Value '{BAFE99D2-7436-44CE-9E0E-4D89AFBFFF56}' -Type String
        Write-Log "Registered AudioProcessingObjects metadata"

        # 5. Locate Halo PixelBar active render endpoint(s)
        $renderRoot = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\Audio\Render'
        $matchedEndpoints = @()
        Get-ChildItem $renderRoot | ForEach-Object {
            $state = (Get-ItemProperty $_.PSPath -ErrorAction SilentlyContinue).DeviceState
            $props = Get-ItemProperty (Join-Path $_.PSPath 'Properties') -ErrorAction SilentlyContinue
            $friendly = $props.'{b3f8fa53-0004-438e-9003-51a46e139bfc},6'
            $devId = $props.'{b3f8fa53-0004-438e-9003-51a46e139bfc},2'
            if (($state -eq 1) -and ($friendly -match 'Halo|PixelBar' -or $devId -match 'VID_2D99')) {
                $matchedEndpoints += [PSCustomObject]@{
                    Guid = $_.PSChildName
                    Name = $friendly
                    RegPath = "SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\Audio\Render\$($_.PSChildName)\FxProperties"
                }
            }
        }

        if ($matchedEndpoints.Count -eq 0) {
            throw "No active Halo PixelBar render endpoint found in MMDevices."
        }

        # 6. Take ownership of TrustedInstaller-owned FxProperties using native Win32 SetNamedSecurityInfoW
        Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;
using System.Security.Principal;

public static class RegOwnerHelper {
    private const uint TOKEN_ADJUST_PRIVILEGES = 0x20;
    private const uint TOKEN_QUERY = 0x08;
    private const uint SE_PRIVILEGE_ENABLED = 0x02;
    private const uint SE_REGISTRY_KEY = 4;
    private const uint OWNER_SECURITY_INFORMATION = 0x00000001;
    private const uint DACL_SECURITY_INFORMATION  = 0x00000004;
    private const uint KEY_ALL_ACCESS = 0xF003F;
    private const uint GRANT_ACCESS = 1;
    private const uint SUB_CONTAINERS_AND_OBJECTS_INHERIT = 3;
    private const uint TRUSTEE_IS_SID = 0;
    private const uint TRUSTEE_IS_WELL_KNOWN_GROUP = 5;

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct LUID { public uint LowPart; public int HighPart; }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct TOKEN_PRIVILEGES {
        public uint PrivilegeCount;
        public LUID Luid;
        public uint Attributes;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct TRUSTEE {
        public IntPtr pMultipleTrustee;
        public int MultipleTrusteeOperation;
        public uint TrusteeForm;
        public uint TrusteeType;
        public IntPtr ptstrName;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct EXPLICIT_ACCESS {
        public uint grfAccessPermissions;
        public uint grfAccessMode;
        public uint grfInheritance;
        public TRUSTEE Trustee;
    }

    [DllImport("kernel32.dll")] static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll")] static extern IntPtr LocalFree(IntPtr hMem);
    [DllImport("advapi32.dll", SetLastError = true)] static extern bool OpenProcessToken(IntPtr h, uint access, out IntPtr token);
    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)] static extern bool LookupPrivilegeValue(string host, string name, out LUID luid);
    [DllImport("advapi32.dll", SetLastError = true)] static extern bool AdjustTokenPrivileges(IntPtr token, bool disableAll, ref TOKEN_PRIVILEGES newState, uint bufLen, IntPtr prev, IntPtr retLen);
    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern uint SetNamedSecurityInfoW(string objectName, uint objectType, uint securityInfo, IntPtr psidOwner, IntPtr psidGroup, IntPtr pDacl, IntPtr pSacl);
    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern uint GetNamedSecurityInfoW(string objectName, uint objectType, uint securityInfo, out IntPtr psidOwner, out IntPtr psidGroup, out IntPtr pDacl, out IntPtr pSacl, out IntPtr ppSecurityDescriptor);
    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern uint SetEntriesInAclW(uint count, ref EXPLICIT_ACCESS ea, IntPtr oldAcl, out IntPtr newAcl);

    private static void EnablePrivilege(string name) {
        IntPtr tok;
        if (!OpenProcessToken(GetCurrentProcess(), TOKEN_ADJUST_PRIVILEGES | TOKEN_QUERY, out tok))
            throw new InvalidOperationException("OpenProcessToken failed: " + Marshal.GetLastWin32Error());
        LUID luid;
        if (!LookupPrivilegeValue(null, name, out luid))
            throw new InvalidOperationException("LookupPrivilegeValue(" + name + ") failed: " + Marshal.GetLastWin32Error());
        TOKEN_PRIVILEGES tp = new TOKEN_PRIVILEGES { PrivilegeCount = 1, Luid = luid, Attributes = SE_PRIVILEGE_ENABLED };
        if (!AdjustTokenPrivileges(tok, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero))
            throw new InvalidOperationException("AdjustTokenPrivileges(" + name + ") failed: " + Marshal.GetLastWin32Error());
    }

    public static void GrantAdminFullControl(string hklmSubKey) {
        EnablePrivilege("SeTakeOwnershipPrivilege");
        EnablePrivilege("SeRestorePrivilege");
        EnablePrivilege("SeSecurityPrivilege");

        SecurityIdentifier adminSid = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        byte[] sidBytes = new byte[adminSid.BinaryLength];
        adminSid.GetBinaryForm(sidBytes, 0);
        IntPtr pSid = Marshal.AllocHGlobal(sidBytes.Length);
        IntPtr pSd = IntPtr.Zero;
        IntPtr pNewAcl = IntPtr.Zero;
        IntPtr dummyOwner, dummyGroup, pOldDacl, dummySacl;
        try {
            Marshal.Copy(sidBytes, 0, pSid, sidBytes.Length);
            string objName = "MACHINE\\" + hklmSubKey;

            uint err = SetNamedSecurityInfoW(objName, SE_REGISTRY_KEY, OWNER_SECURITY_INFORMATION, pSid, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            if (err != 0) throw new InvalidOperationException("SetNamedSecurityInfoW(OWNER) failed with Win32 " + err);

            err = GetNamedSecurityInfoW(objName, SE_REGISTRY_KEY, DACL_SECURITY_INFORMATION, out dummyOwner, out dummyGroup, out pOldDacl, out dummySacl, out pSd);
            if (err != 0) throw new InvalidOperationException("GetNamedSecurityInfoW(DACL) failed with Win32 " + err);

            EXPLICIT_ACCESS ea = new EXPLICIT_ACCESS {
                grfAccessPermissions = KEY_ALL_ACCESS,
                grfAccessMode = GRANT_ACCESS,
                grfInheritance = SUB_CONTAINERS_AND_OBJECTS_INHERIT,
                Trustee = new TRUSTEE {
                    TrusteeForm = TRUSTEE_IS_SID,
                    TrusteeType = TRUSTEE_IS_WELL_KNOWN_GROUP,
                    ptstrName = pSid
                }
            };
            err = SetEntriesInAclW(1, ref ea, pOldDacl, out pNewAcl);
            if (err != 0) throw new InvalidOperationException("SetEntriesInAclW failed with Win32 " + err);

            err = SetNamedSecurityInfoW(objName, SE_REGISTRY_KEY, DACL_SECURITY_INFORMATION, IntPtr.Zero, IntPtr.Zero, pNewAcl, IntPtr.Zero);
            if (err != 0) throw new InvalidOperationException("SetNamedSecurityInfoW(DACL) failed with Win32 " + err);
        } finally {
            if (pNewAcl != IntPtr.Zero) LocalFree(pNewAcl);
            if (pSd != IntPtr.Zero) LocalFree(pSd);
            Marshal.FreeHGlobal(pSid);
        }
    }
}
"@

        $backups = @()
        foreach ($ep in $matchedEndpoints) {
            Write-Log "Taking ownership & attaching EFX APO to $($ep.Guid) ($($ep.Name))..."
            [RegOwnerHelper]::GrantAdminFullControl($ep.RegPath)

            $fxKey = [Microsoft.Win32.Registry]::LocalMachine.OpenSubKey($ep.RegPath, $true)
            if (-not $fxKey) { throw "Failed to open writable FxProperties key: $($ep.RegPath)" }
            try {
                $efxClsidKey  = '{d04e05a6-594b-4fb6-a80d-01af5eed7d1d},7'
                $efxModesKey  = '{d3993a3f-99c2-4402-b5ec-a92a0367664b},7'
                $disableFxKey = '{1da5d803-d492-4edd-8c23-e0c0ffee7f0e},5'

                $backups += [PSCustomObject]@{
                    Guid = $ep.Guid
                    Name = $ep.Name
                    RegPath = $ep.RegPath
                    OriginalEfxClsid = $fxKey.GetValue($efxClsidKey, $null)
                    OriginalEfxModes = $fxKey.GetValue($efxModesKey, $null)
                }

                $fxKey.SetValue($efxClsidKey, $clsid, [Microsoft.Win32.RegistryValueKind]::String)
                $fxKey.SetValue($efxModesKey, [string[]]@($modeDefault), [Microsoft.Win32.RegistryValueKind]::MultiString)
                $fxKey.SetValue($disableFxKey, 0, [Microsoft.Win32.RegistryValueKind]::DWord)
                Write-Log "Attached EFX APO $clsid to $($ep.Guid)"
            } finally {
                $fxKey.Close()
            }
        }

        if (-not (Test-Path $backupPath)) {
            $backups | ConvertTo-Json -Depth 4 | Set-Content -Path $backupPath -Encoding UTF8
            Write-Log "Saved original FxProperties backup to $backupPath"
        }
    }
    finally {
        if ($stoppedAudio) {
            Write-Log 'Starting Audiosrv...'
            Start-Service -Name Audiosrv
            Start-Sleep -Milliseconds 900
        }
    }

    Write-Log 'SUCCESS: Halo PixelBar Parametric EQ APO installed successfully.'
}
catch {
    Write-Log "ERROR: $($_.Exception.Message)"
    Write-Log $_.ScriptStackTrace
    throw
}
