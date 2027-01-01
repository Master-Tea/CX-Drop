param(
    [string]$MSBuild = 'C:\Program Files\Microsoft Visual Studio\2022\Community\MSBuild\Current\Bin\MSBuild.exe',
    [string]$Root = (Get-Location).Path
)
# Keep the original entry point, but use the application project and its own
# manifest, architecture list and signing key without rewriting any identities.
$ErrorActionPreference = 'Stop'
$src = (Resolve-Path -LiteralPath (Join-Path $Root 'CX Drop')).Path
$project = Join-Path $src 'CX Drop.csproj'
$manifest = [xml](Get-Content -LiteralPath (Join-Path $src 'Package.appxmanifest') -Encoding UTF8 -Raw)
$config = [xml](Get-Content -LiteralPath $project -Encoding UTF8 -Raw)
$key = ($config.Project.PropertyGroup | Where-Object PackageCertificateKeyFile | Select-Object -First 1).PackageCertificateKeyFile
if (!$key) { throw 'Project signing key not configured.' }
if (![IO.Path]::IsPathRooted($key)) { $key = Join-Path $src $key }
if (!(Test-Path -LiteralPath $key -PathType Leaf)) { throw 'Original project signing key is missing.' }
$identity = $manifest.Package.Identity
Write-Output ("Building {0} ({1}, {2}) version {3}" -f $manifest.Package.Properties.DisplayName,$identity.Name,$identity.Publisher,$identity.Version)
$properties = @('-nologo','-v:minimal','-p:Configuration=Release','-p:Platform=x86',
    '-p:AppxPackageSigningEnabled=true','-p:GenerateTemporaryStoreCertificate=false',
    '-p:AppxBundle=Always','-p:GenerateAppxPackageOnBuild=true','-p:UapAppxPackageBuildMode=SideloadOnly',
    '-p:AppxAutoIncrementPackageRevision=false','-p:NuGetAudit=false')
& $MSBuild $project @properties -restore -t:Build -p:RestoreIgnoreFailedSources=true
if ($LASTEXITCODE) { throw 'Signed Release build failed.' }

# Ship the targeted StateRepository repair helper next to the generated
# installer. It is intentionally outside the AppX payload because it needs
# administrator access to repair the machine registration cache.
$repairScript = Join-Path $Root 'Tools\Repair-CXDropRegistration.ps1'
if (!(Test-Path -LiteralPath $repairScript -PathType Leaf)) { throw 'Repair script is missing.' }
$packageDirectory = Join-Path $src ("AppPackages\CX Drop_{0}_Test" -f $identity.Version)
if (!(Test-Path -LiteralPath $packageDirectory -PathType Container)) { throw 'Generated package directory is missing.' }
Copy-Item -LiteralPath $repairScript -Destination (Join-Path $packageDirectory 'Repair-CXDropRegistration.ps1') -Force
Write-Output "Added Repair-CXDropRegistration.ps1 to $packageDirectory"
