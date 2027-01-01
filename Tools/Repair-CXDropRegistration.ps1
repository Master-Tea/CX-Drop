<#
.SYNOPSIS
    Repairs the narrow Windows 10 StateRepository inconsistency diagnosed for CX Drop.

.DESCRIPTION
    Windows can leave Package records for CX Drop while losing the corresponding
    PackageFamily cache record. The package then reports Status=Ok but activation
    fails with 0x80270254. This script backs up the PackageFamily cache branch,
    adds only the missing family record and name index, and re-registers the
    package for the current user.

    The registry repair is intentionally limited to the exact package family
    used by the sideload build. It does not rebuild the StateRepository database
    and it does not remove packages or application data.

.PARAMETER Force
    Skip the confirmation prompt before changing the StateRepository cache.

.PARAMETER RepairOnly
    Internal switch used by the elevated child process. The parent process
    continues registration in the original, non-elevated user session.
#>

[CmdletBinding()]
param(
    [switch]$Force,
    [switch]$RepairOnly,
    [switch]$SystemRepair,
    [string]$FamilyKey,
    [string]$SystemPackageFullName,
    [string]$ResultPath
)

$ErrorActionPreference = 'Stop'

$PackageName = 'MasterTea.CXDrop.Sideload'
$PackageFamilyName = 'MasterTea.CXDrop.Sideload_3zmdv9shtdpac'
$CacheSubKey = 'SOFTWARE\Microsoft\Windows\CurrentVersion\AppModel\StateRepository\Cache'
$BackupRoot = Join-Path $env:ProgramData 'CXDrop\StateRepositoryBackups'

function Test-IsAdministrator {
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = New-Object Security.Principal.WindowsPrincipal($identity)
    return $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

function Get-RegistryView {
    if ([Environment]::Is64BitOperatingSystem) {
        return [Microsoft.Win32.RegistryView]::Registry64
    }
    return [Microsoft.Win32.RegistryView]::Default
}

function Open-StateRepositoryBaseKey {
    return [Microsoft.Win32.RegistryKey]::OpenBaseKey(
        [Microsoft.Win32.RegistryHive]::LocalMachine,
        (Get-RegistryView))
}

function Get-CXDropPackage {
    $packages = @(Get-AppxPackage -Name $PackageName -ErrorAction SilentlyContinue |
        Where-Object { $_.PackageFamilyName -eq $PackageFamilyName })
    return $packages | Sort-Object Version -Descending | Select-Object -First 1
}

function Get-PackageCacheRecords {
    param([string[]]$PackageFullNames)

    $base = Open-StateRepositoryBaseKey
    $key = $null
    try {
        $key = $base.OpenSubKey("$CacheSubKey\Package\Data", $false)
        if ($null -eq $key) { throw 'StateRepository Package\Data cache is unavailable.' }

        foreach ($name in $key.GetSubKeyNames()) {
            $item = $key.OpenSubKey($name, $false)
            try {
                $fullName = [string]$item.GetValue('PackageFullName', $null)
                if ($PackageFullNames -contains $fullName) {
                    [pscustomobject]@{
                        CacheKey = $name
                        PackageFullName = $fullName
                        PackageFamily = [int]$item.GetValue('PackageFamily', -1)
                    }
                }
            }
            finally {
                if ($null -ne $item) { $item.Dispose() }
            }
        }
    }
    finally {
        if ($null -ne $key) { $key.Dispose() }
        if ($null -ne $base) { $base.Dispose() }
    }
}

function Confirm-Repair {
    param([string]$FamilyKey, [bool]$FamilyDataMissing, [bool]$FamilyIndexMissing)

    if ($Force) { return }

    Write-Warning "This will edit only the CX Drop StateRepository cache entry $FamilyKey."
    Write-Warning "A registry backup will be saved under $BackupRoot."
    Write-Host ("Missing PackageFamily data: {0}; missing name index: {1}" -f $FamilyDataMissing, $FamilyIndexMissing)
    $answer = Read-Host 'Type REPAIR to continue'
    if ($answer -cne 'REPAIR') { throw 'Repair cancelled.' }
}

function Get-PackageFamilyRepairPlan {
    $package = Get-CXDropPackage
    if ($null -eq $package) {
        throw "The current user has no $PackageFamilyName package. Install the sideload bundle first."
    }

    $records = @(Get-PackageCacheRecords -PackageFullNames @($package.PackageFullName))
    if ($records.Count -eq 0) {
        throw 'No StateRepository Package record matches the installed CX Drop package. Refusing to guess a cache key.'
    }

    $familyIds = @($records | Select-Object -ExpandProperty PackageFamily -Unique)
    if ($familyIds.Count -ne 1 -or [int]$familyIds[0] -lt 0) {
        throw 'CX Drop package records do not agree on one valid PackageFamily identifier.'
    }

    $familyKey = ('{0:X}' -f [int]$familyIds[0])
    $base = Open-StateRepositoryBaseKey
    $familyData = $null
    $familyNameIndex = $null
    $packageFamilyIndex = $null
    try {
        $packageFamilyIndex = $base.OpenSubKey(
            "$CacheSubKey\Package\Index\PackageFamily\$familyKey",
            $false)
        if ($null -eq $packageFamilyIndex -or $packageFamilyIndex.GetSubKeyNames().Count -eq 0) {
            throw "Package index $familyKey is unavailable; refusing to create a family record without package links."
        }

        $familyData = $base.OpenSubKey("$CacheSubKey\PackageFamily\Data\$familyKey", $false)
        $familyNameIndex = $base.OpenSubKey(
            "$CacheSubKey\PackageFamily\Index\PackageFamilyName\$PackageFamilyName",
            $false)

        if ($null -ne $familyData) {
            $existingName = [string]$familyData.GetValue('PackageFamilyName', $null)
            if ($existingName -and $existingName -ne $PackageFamilyName) {
                throw "PackageFamily cache key $familyKey belongs to $existingName; refusing to overwrite it."
            }
        }

        [pscustomobject]@{
            Package = $package
            FamilyKey = $familyKey
            FamilyDataMissing = $null -eq $familyData
            FamilyIndexMissing = $null -eq $familyNameIndex -or
                !($familyNameIndex.GetSubKeyNames() -contains $familyKey)
        }
    }
    finally {
        if ($null -ne $familyData) { $familyData.Dispose() }
        if ($null -ne $familyNameIndex) { $familyNameIndex.Dispose() }
        if ($null -ne $packageFamilyIndex) { $packageFamilyIndex.Dispose() }
        if ($null -ne $base) { $base.Dispose() }
    }
}

function Stop-StateRepository {
    $service = Get-Service -Name StateRepository -ErrorAction Stop
    if ($service.Status -ne 'Stopped') {
        Stop-Service -Name StateRepository -Force -ErrorAction Stop
        $service.WaitForStatus(
            [System.ServiceProcess.ServiceControllerStatus]::Stopped,
            (New-TimeSpan -Seconds 30))
    }
    $service.Refresh()
    if ($service.Status -ne 'Stopped') { throw 'StateRepository could not be stopped safely.' }
}

function Start-StateRepository {
    $service = Get-Service -Name StateRepository -ErrorAction Stop
    if ($service.Status -eq 'Stopped') {
        Start-Service -Name StateRepository -ErrorAction Stop
        $service.WaitForStatus(
            [System.ServiceProcess.ServiceControllerStatus]::Running,
            (New-TimeSpan -Seconds 30))
    }
}

function Export-CacheBackup {
    New-Item -ItemType Directory -Path $BackupRoot -Force | Out-Null
    $folder = Join-Path $BackupRoot (Get-Date -Format 'yyyyMMdd-HHmmss')
    New-Item -ItemType Directory -Path $folder -Force | Out-Null
    $file = Join-Path $folder 'PackageFamily.reg'
    $regPath = 'HKLM\' + $CacheSubKey + '\PackageFamily'
    & "$env:windir\System32\reg.exe" export $regPath $file /y | Out-Null
    if ($LASTEXITCODE -ne 0 -or !(Test-Path -LiteralPath $file)) {
        throw "Could not create the registry backup: $file"
    }
    return $file
}

function Repair-PackageFamilyCacheAsSystem {
    param(
        [string]$ExpectedFamilyKey,
        [string]$ExpectedPackageFullName
    )

    $expectedFamilyId = [Convert]::ToInt32($ExpectedFamilyKey, 16)
    $records = @(Get-PackageCacheRecords -PackageFullNames @($ExpectedPackageFullName))
    if ($records.Count -eq 0) {
        throw 'The SYSTEM repair could not find the expected Package record.'
    }
    if (@($records | Where-Object { $_.PackageFamily -ne $expectedFamilyId }).Count -ne 0) {
        throw 'The expected Package record points to a different PackageFamily identifier.'
    }

    $base = Open-StateRepositoryBaseKey
    $familyData = $null
    $familyNameIndex = $null
    $packageFamilyIndex = $null
    try {
        $packageFamilyIndex = $base.OpenSubKey(
            "$CacheSubKey\Package\Index\PackageFamily\$ExpectedFamilyKey",
            $false)
        if ($null -eq $packageFamilyIndex -or $packageFamilyIndex.GetSubKeyNames().Count -eq 0) {
            throw "Package index $ExpectedFamilyKey is unavailable; refusing to create a family record without package links."
        }
        $familyData = $base.OpenSubKey("$CacheSubKey\PackageFamily\Data\$ExpectedFamilyKey", $false)
        $familyNameIndex = $base.OpenSubKey(
            "$CacheSubKey\PackageFamily\Index\PackageFamilyName\$PackageFamilyName",
            $false)

        if ($null -ne $familyData) {
            $existingName = [string]$familyData.GetValue('PackageFamilyName', $null)
            if ($existingName -and $existingName -ne $PackageFamilyName) {
                throw "PackageFamily cache key $ExpectedFamilyKey belongs to $existingName; refusing to overwrite it."
            }
        }
        $familyDataMissing = $null -eq $familyData
        $familyIndexMissing = $null -eq $familyNameIndex -or
            !($familyNameIndex.GetSubKeyNames() -contains $ExpectedFamilyKey)
    }
    finally {
        if ($null -ne $familyData) { $familyData.Dispose() }
        if ($null -ne $familyNameIndex) { $familyNameIndex.Dispose() }
        if ($null -ne $packageFamilyIndex) { $packageFamilyIndex.Dispose() }
        if ($null -ne $base) { $base.Dispose() }
    }

    if (!$familyDataMissing -and !$familyIndexMissing) {
        return $false
    }

    Stop-StateRepository
    try {
        $backup = Export-CacheBackup
        $base = Open-StateRepositoryBaseKey
        try {
            if ($familyDataMissing) {
                $data = $base.CreateSubKey(
                    "$CacheSubKey\PackageFamily\Data\$ExpectedFamilyKey",
                    $true,
                    [Microsoft.Win32.RegistryOptions]::Volatile)
                try {
                    $data.SetValue('PackageFamilyName', $PackageFamilyName, [Microsoft.Win32.RegistryValueKind]::String)
                    $data.SetValue('_IndexKeys', [string[]]@("PackageFamilyName\$PackageFamilyName"), [Microsoft.Win32.RegistryValueKind]::MultiString)
                }
                finally { $data.Dispose() }
            }

            if ($familyIndexMissing) {
                $index = $base.CreateSubKey(
                    "$CacheSubKey\PackageFamily\Index\PackageFamilyName\$PackageFamilyName\$ExpectedFamilyKey",
                    $true,
                    [Microsoft.Win32.RegistryOptions]::Volatile)
                $index.Dispose()
            }
        }
        finally { $base.Dispose() }
        return $true
    }
    finally {
        # StateRepository must be available again before the current-user
        # registration is attempted.
        Start-StateRepository
    }
}

function Invoke-SystemCacheRepair {
    param(
        [string]$ExpectedFamilyKey,
        [string]$ExpectedPackageFullName
    )

    New-Item -ItemType Directory -Path $BackupRoot -Force | Out-Null
    $taskId = [Guid]::NewGuid().ToString('N')
    $taskName = "CXDrop-StateRepair-$taskId"
    $resultPath = Join-Path $BackupRoot "$taskId.result.json"
    $powershell = Join-Path $env:windir 'System32\WindowsPowerShell\v1.0\powershell.exe'
    $taskArguments = '-NoProfile -ExecutionPolicy Bypass -File "{0}" -SystemRepair -FamilyKey "{1}" -SystemPackageFullName "{2}" -ResultPath "{3}"' -f `
        $PSCommandPath, $ExpectedFamilyKey, $ExpectedPackageFullName, $resultPath
    $action = New-ScheduledTaskAction -Execute $powershell -Argument $taskArguments
    $principal = New-ScheduledTaskPrincipal -UserId 'SYSTEM' -LogonType ServiceAccount -RunLevel Highest
    $task = New-ScheduledTask -Action $action -Principal $principal

    try {
        Register-ScheduledTask -TaskName $taskName -InputObject $task -Force | Out-Null
        Start-ScheduledTask -TaskName $taskName

        $deadline = (Get-Date).AddSeconds(60)
        while (!(Test-Path -LiteralPath $resultPath) -and (Get-Date) -lt $deadline) {
            Start-Sleep -Milliseconds 500
        }
        if (!(Test-Path -LiteralPath $resultPath)) {
            throw 'The SYSTEM repair task did not return a result within 60 seconds.'
        }
        $result = Get-Content -LiteralPath $resultPath -Raw -Encoding UTF8 | ConvertFrom-Json
        if (!$result.Success) { throw "SYSTEM repair failed: $($result.Message)" }
        Write-Host $result.Message
    }
    finally {
        Unregister-ScheduledTask -TaskName $taskName -Confirm:$false -ErrorAction SilentlyContinue
        Remove-Item -LiteralPath $resultPath -Force -ErrorAction SilentlyContinue
    }
}

function Repair-PackageFamilyCache {
    $plan = Get-PackageFamilyRepairPlan
    if (!$plan.FamilyDataMissing -and !$plan.FamilyIndexMissing) {
        Write-Host "StateRepository already contains the CX Drop PackageFamily record $($plan.FamilyKey)."
        return $false
    }

    Confirm-Repair -FamilyKey $plan.FamilyKey -FamilyDataMissing $plan.FamilyDataMissing -FamilyIndexMissing $plan.FamilyIndexMissing
    Invoke-SystemCacheRepair -ExpectedFamilyKey $plan.FamilyKey -ExpectedPackageFullName $plan.Package.PackageFullName
    Write-Host "Restored CX Drop PackageFamily cache record $($plan.FamilyKey)."
    return $true
}

if ($SystemRepair) {
    $result = [ordered]@{ Success = $false; Message = '' }
    try {
        if ([Security.Principal.WindowsIdentity]::GetCurrent().User.Value -ne 'S-1-5-18') {
            throw 'The SYSTEM repair entry point must run as LocalSystem.'
        }
        $changed = Repair-PackageFamilyCacheAsSystem -ExpectedFamilyKey $FamilyKey -ExpectedPackageFullName $SystemPackageFullName
        $result.Success = $true
        $result.Message = if ($changed) {
            "Restored CX Drop PackageFamily cache record $FamilyKey."
        } else {
            "CX Drop PackageFamily cache record $FamilyKey was already present."
        }
    }
    catch {
        $result.Message = $_.Exception.Message
    }
    New-Item -ItemType Directory -Path (Split-Path -Parent $ResultPath) -Force | Out-Null
    [IO.File]::WriteAllText($ResultPath, ($result | ConvertTo-Json -Compress), [Text.Encoding]::UTF8)
    exit $(if ($result.Success) { 0 } else { 1 })
}

if ($RepairOnly) {
    if (!(Test-IsAdministrator)) { throw 'The internal repair process must be elevated.' }
    if (!$FamilyKey -or !$SystemPackageFullName) {
        throw 'The elevated repair process did not receive the package identity from the original user session.'
    }
    Invoke-SystemCacheRepair -ExpectedFamilyKey $FamilyKey -ExpectedPackageFullName $SystemPackageFullName
    exit 0
}

$isAdmin = Test-IsAdministrator
if ($isAdmin) {
    # Avoid registering the package in an elevated session. The package must be
    # registered for the interactive user who launched the script.
    [void](Repair-PackageFamilyCache)
    Write-Warning 'The cache repair is complete. Re-run this script from a normal, non-elevated PowerShell window to register CX Drop for the current user.'
    exit 0
}

$package = Get-CXDropPackage
if ($null -eq $package) {
    throw "The current user has no $PackageFamilyName package. Install the complete sideload bundle first."
}

$powershell = Join-Path $env:windir 'System32\WindowsPowerShell\v1.0\powershell.exe'
$plan = Get-PackageFamilyRepairPlan
if (!$plan.FamilyDataMissing -and !$plan.FamilyIndexMissing) {
    Add-AppxPackage -RegisterByFamilyName -MainPackage $package.PackageFullName -ForceApplicationShutdown
    Start-Process explorer.exe -ArgumentList ("shell:AppsFolder\$PackageFamilyName!App")
    Write-Host "CX Drop already had a complete StateRepository record and was re-registered."
    exit 0
}

Confirm-Repair -FamilyKey $plan.FamilyKey -FamilyDataMissing $plan.FamilyDataMissing -FamilyIndexMissing $plan.FamilyIndexMissing
$arguments = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', ('"{0}"' -f $PSCommandPath), '-Force', '-RepairOnly',
    '-FamilyKey', ('"{0}"' -f $plan.FamilyKey), '-SystemPackageFullName', ('"{0}"' -f $plan.Package.PackageFullName))
$child = Start-Process -FilePath $powershell -Verb RunAs -ArgumentList $arguments -Wait -PassThru
if ($child.ExitCode -ne 0) { throw "The elevated StateRepository repair failed with exit code $($child.ExitCode)." }

# This command runs in the original user's non-elevated session.
$package = Get-CXDropPackage
Add-AppxPackage -RegisterByFamilyName -MainPackage $package.PackageFullName -ForceApplicationShutdown
$package = Get-CXDropPackage
if ($null -eq $package -or $package.Status -ne 'Ok' -or $package.IsPartiallyStaged) {
    throw 'CX Drop is still not registered as a healthy package for the current user.'
}

$aumid = "$PackageFamilyName!App"
Start-Process explorer.exe -ArgumentList ("shell:AppsFolder\$aumid")
Write-Host "CX Drop was re-registered for the current user: $aumid"
