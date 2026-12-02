# Makes sure the public GitHub repository exists before the first push; creates it under the signed-in account if not.
#   powershell -File tools\ensure_repo.ps1 [-Repo medmonie/navisworks-mcp]
# Uses the GitHub sign-in stored by Git Credential Manager (the same one git push and publish_release.ps1 use).
# If nothing is stored yet, it asks Git Credential Manager to sign in (browser window, once).
param(
    [string]$Repo = 'medmonie/navisworks-mcp',
    [string]$Description = 'MCP bridge between Claude / ChatGPT and a live Autodesk Navisworks Manage session (clash, sets, viewpoints, write-back, TimeLiner 4D QA)'
)
$ErrorActionPreference = 'Stop'
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

$cred = "protocol=https`nhost=github.com`n`n" | git credential fill
$token = ($cred | Where-Object { $_ -like 'password=*' }) -replace '^password=', ''
if (-not $token) { throw 'No GitHub sign-in available from Git Credential Manager.' }
$headers = @{ Authorization = "Bearer $token"; Accept = 'application/vnd.github+json'; 'X-GitHub-Api-Version' = '2022-11-28'; 'User-Agent' = 'navisworks-mcp-publish' }

$owner, $name = $Repo -split '/'
try {
    $r = Invoke-RestMethod -Method Get -Uri "https://api.github.com/repos/$Repo" -Headers $headers
    Write-Output "Repository exists: $($r.html_url) (private=$($r.private))"
    exit 0
} catch {
    $code = $_.Exception.Response.StatusCode.value__
    if ($code -ne 404) { throw "Could not check $Repo (HTTP $code): $($_.Exception.Message)" }
}

$me = Invoke-RestMethod -Method Get -Uri 'https://api.github.com/user' -Headers $headers
$payload = @{ name = $name; description = $Description; private = $false; has_issues = $true; has_wiki = $false; auto_init = $false } | ConvertTo-Json
if ($me.login -ieq $owner) {
    $r = Invoke-RestMethod -Method Post -Uri 'https://api.github.com/user/repos' -Headers $headers -Body ([Text.Encoding]::UTF8.GetBytes($payload)) -ContentType 'application/json'
} else {
    $r = Invoke-RestMethod -Method Post -Uri "https://api.github.com/orgs/$owner/repos" -Headers $headers -Body ([Text.Encoding]::UTF8.GetBytes($payload)) -ContentType 'application/json'
}
Write-Output "Created public repository: $($r.html_url)"
