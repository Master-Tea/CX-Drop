param([string]$MSBuild = 'C:\Program Files\Microsoft Visual Studio\2022\Community\MSBuild\Current\Bin\MSBuild.exe', [string]$Root = (Get-Location).Path)
# Build a separate, unsigned sideload copy from an explicit source allowlist.
# The generated project has no association with the production signing identity.
$ErrorActionPreference = 'Stop'
$src = (Resolve-Path -LiteralPath (Join-Path $Root 'CX Drop')).Path
$work = Join-Path $src 'obj\QuickPreview6'
$out = Join-Path $work 'Project'
if (!(Test-Path -LiteralPath $out)) { New-Item -ItemType Directory -Path $out | Out-Null }
foreach ($folder in 'Assets','Helpers','Http','Models','Nearby','Pages','Properties','QuickShare') {
    $base = Join-Path $src $folder
    foreach ($item in (Get-ChildItem -LiteralPath $base -Recurse -File)) {
        if ($item.Extension -notin '.xaml','.cs','.png','.jpg','.ico','.xml','.resw','.html','.css','.js','.gif','.ttf','.svg') { continue }
        $target = Join-Path $out $item.FullName.Substring($src.Length + 1)
        $dir = Split-Path -Parent $target
        if (!(Test-Path -LiteralPath $dir)) { New-Item -ItemType Directory -Path $dir | Out-Null }
        Copy-Item -LiteralPath $item.FullName -Destination $target -Force
    }
}
Get-ChildItem -LiteralPath $src -File | Where-Object {$_.Extension -in '.cs','.xaml'} | Copy-Item -Destination $out -Force
$project = Join-Path $out 'CX Drop.csproj'
$xml = Get-Content -LiteralPath (Join-Path $src 'CX Drop.csproj') -Encoding UTF8 -Raw
$xml = $xml -replace '(?m)^\s*<PackageCertificateKeyFile>.*?</PackageCertificateKeyFile>', ''
$xml = $xml -replace '(?m)^\s*<None Include="(.*\.pfx|Package\.StoreAssociation\.xml)" />',''
$xml = $xml.Replace('<GenerateTemporaryStoreCertificate>True</GenerateTemporaryStoreCertificate>','<AppxPackageSigningEnabled>false</AppxPackageSigningEnabled>')
if ($xml -match '\.pfx|PackageCertificateKeyFile|StoreAssociation') { throw 'Unexpected signing settings' }
$xml | Set-Content -LiteralPath $project -Encoding UTF8
$manifest = Get-Content -LiteralPath (Join-Path $src 'Package.appxmanifest') -Encoding UTF8 -Raw
$version = ([xml]$manifest).Package.Identity.Version
$manifest = $manifest -replace '<Identity Name="(MasterTea\.CXDrop|CXDrop\.QuickPreview6)"[^>]+/>', ('<Identity Name="CXDrop.QuickPreview6" Publisher="CN=CX Drop Quick Preview 6" Version="{0}" />' -f $version)
$manifest = $manifest -replace 'PhoneProductId="[^"]+"', 'PhoneProductId="75d7603d-9328-4c81-b815-1c3802b54fa8"'
$label = 'CX Drop ' + [char]0x5feb + [char]0x4f20 + ' 6'
$manifest = $manifest.Replace('<DisplayName>CX Drop</DisplayName>',"<DisplayName>$label</DisplayName>").Replace('DisplayName="CX Drop"',('DisplayName="' + $label + '"'))
$manifest = $manifest.Replace('<PublisherDisplayName>Master Tea</PublisherDisplayName>','<PublisherDisplayName>CX Drop Quick Preview 6</PublisherDisplayName>')
if (([xml]$manifest).Package.Identity.Name -ne 'CXDrop.QuickPreview6') { throw 'Preview identity missing' }
$manifest | Set-Content -LiteralPath (Join-Path $out 'Package.appxmanifest') -Encoding UTF8
$common = @('-nologo','-v:minimal','-p:Configuration=Release','-p:AppxPackageSigningEnabled=false','-p:AppxBundle=Never','-p:GenerateAppxPackageOnBuild=true','-p:UapAppxPackageBuildMode=SideloadOnly','-p:AppxSymbolPackageEnabled=false','-p:NuGetAudit=false')
& $MSBuild $project @common -t:Restore -p:Platform=ARM -p:RestoreIgnoreFailedSources=true
if ($LASTEXITCODE) { throw 'Restore failed' }
foreach ($arch in 'ARM','x86','x64') {
    Write-Output "Building Release $arch"
    & $MSBuild $project @common -t:Build "-p:Platform=$arch" | Tee-Object -FilePath (Join-Path $work "$arch.log") | Select-String 'error |appx ->|\.appx$|\.exe$' | Select-Object -Last 12
    if ($LASTEXITCODE) { throw "Release $arch failed" }
}
