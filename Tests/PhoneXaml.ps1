# Inspect the same application and page resources used by the UWP project.
# Desktop XAML compilation resolves keys/symbols against the target SDK, even
# when they are missing on a phone running the minimum OS version (10586).
$ErrorActionPreference = 'Stop'
$root = Join-Path $PSScriptRoot '..\CX Drop'
[xml]$project = Get-Content -LiteralPath (Join-Path $root 'CX Drop.csproj') -Raw -Encoding UTF8
$documents = @{}
foreach ($entry in $project.SelectNodes("//*[local-name()='ApplicationDefinition' or local-name()='Page']")) {
    $path = $entry.GetAttribute('Include')
    $documents[$path] = [xml](Get-Content -LiteralPath (Join-Path $root $path) -Raw -Encoding UTF8)
}
if (!$documents['App.xaml'] -or !$documents['MainPage.xaml'] -or !$documents['Nearby\NearbyView.xaml']) {
    throw 'Missing application or page XAML.'
}
$share = $documents['Pages\ShareTargetPage.xaml']
if (!$share -or $share.SelectSingleNode("//*[local-name()='NearbyView']")) {
    throw 'The share chooser must load without constructing the device transfer view, even when collapsed.'
}
$appKeys = $documents['App.xaml'].SelectNodes("//@*[local-name()='Key']") | ForEach-Object Value
foreach ($path in $documents.Keys) {
    $doc = $documents[$path]
    $keys = @($appKeys) + @($doc.SelectNodes("//@*[local-name()='Key']") | ForEach-Object Value)
    foreach ($attribute in $doc.SelectNodes('//@*')) {
        $value = $attribute.Value
        if ($value -match '^\{StaticResource\s+([^}]+)\}$' -and $Matches[1] -cnotin $keys -and
            $Matches[1] -cnotin 'BodyTextBlockStyle','TitleTextBlockStyle') {
            throw "${path}: verify missing or newer system resource $value against 10586."
        }
        if ($attribute.LocalName -in 'Symbol','Icon' -and $value -in 'Share','GlobalNavigationButton','Print','XboxOneConsole') {
            throw "${path}: Symbol.$value requires UniversalApiContract v5."
        }
    }
}
Write-Output "PASS phone XAML static resources and icons ($($documents.Count) files)"
