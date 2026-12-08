# Installs NavisworksMcpPlugin.dll into an Autodesk bundle (per user, no admin rights) and rewrites PackageContents.xml
# for every Navisworks series present in the bundle:
#   <Bundle>\PackageContents.xml
#   <Bundle>\Contents\v<series>\NavisworksMcpPlugin.dll      series 21 = Navisworks 2024 ... 24 = Navisworks 2027
# Navisworks may stay open: a loaded DLL is moved aside (renamed), never overwritten; restart Navisworks to load the
# new one. Old copies are removed on a later run once Navisworks no longer holds them.
param(
    [Parameter(Mandatory)][string]$Dll,
    [Parameter(Mandatory)][string]$Bundle,
    [Parameter(Mandatory)][int]$Series,
    [Parameter(Mandatory)][string]$Version
)
$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath($Bundle)
$dir = [IO.Directory]::CreateDirectory((Join-Path $root "Contents\v$Series")).FullName
$target = Join-Path $dir 'NavisworksMcpPlugin.dll'
$tag = [guid]::NewGuid().ToString('N')
$stage = "$target.stage-$tag"
[IO.File]::Copy($Dll, $stage)
try {
    if ([IO.File]::Exists($target)) { [IO.File]::Move($target, "$target.old-$tag") }
    [IO.File]::Move($stage, $target)
} catch {
    if ([IO.File]::Exists("$target.old-$tag") -and -not [IO.File]::Exists($target)) { [IO.File]::Move("$target.old-$tag", $target) }
    throw
} finally {
    if ([IO.File]::Exists($stage)) { [IO.File]::Delete($stage) }
}
foreach ($old in [IO.Directory]::GetFiles($dir, 'NavisworksMcpPlugin.dll.old-*')) {
    try { [IO.File]::Delete($old) } catch { Write-Output "Previous version still loaded by Navisworks: $old (removed on a later build)" }
}

$years = @{ 21 = '2024'; 22 = '2025'; 23 = '2026'; 24 = '2027'; 25 = '2028' }
$components = foreach ($v in (Get-ChildItem -LiteralPath (Join-Path $root 'Contents') -Directory | Where-Object { $_.Name -match '^v(\d+)$' } | Sort-Object Name)) {
    $s = [int]($v.Name.Substring(1))
    if (-not (Test-Path -LiteralPath (Join-Path $v.FullName 'NavisworksMcpPlugin.dll'))) { continue }
    $y = $years[$s]
@"
  <Components Description="Navisworks $y">
    <RuntimeRequirements OS="Win64" Platform="NAVMAN|NAVSIM" SeriesMin="Nw$s" SeriesMax="Nw$s" />
    <ComponentEntry AppName="NavisworksMcpPlugin" Version="$Version" ModuleName="./Contents/v$s/NavisworksMcpPlugin.dll" AppDescription="Local MCP bridge for Claude / ChatGPT / Gemini" AppType="ManagedPlugin" />
  </Components>
"@
}
$xml = @"
<?xml version="1.0" encoding="utf-8"?>
<ApplicationPackage SchemaVersion="1.0" AutodeskProduct="Navisworks" ProductType="Application" Name="Navisworks MCP Bridge"
  AppVersion="$Version" Description="Local MCP bridge that lets Claude, ChatGPT/Codex or Gemini inspect and control Navisworks" Author="Mohamed Ahmed Hamed"
  ProductCode="{6B0C3B8E-5E7A-4E5D-9C1B-2A7F4D1E9027}" UpgradeCode="{0F4E9A27-2C61-4B8D-A3E5-7C9D1B6F2027}">
  <CompanyDetails Name="Mohamed Ahmed Hamed" />
$($components -join "`n")
</ApplicationPackage>
"@
[IO.File]::WriteAllText((Join-Path $root 'PackageContents.xml'), $xml, (New-Object System.Text.UTF8Encoding($false)))
Write-Output "Deployed NavisworksMcpPlugin $Version (series Nw$Series) to $root"
