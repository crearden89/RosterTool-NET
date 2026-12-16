# New: the Windows twin of init-env.sh, for a Windows computer without bash (neither Git Bash
# nor a WSL distribution). devcontainer.json's initializeCommand runs it only when
# "bash .devcontainer/init-env.sh" fails. Same job, same file: a random SA password for the dev
# container's SQL Server in .devcontainer/.env, made the first time and then kept, because the
# database was made with it. Written for Windows PowerShell 5.1, which every Windows has.
$ErrorActionPreference = 'Stop'

$envFile = Join-Path $PSScriptRoot '.env'

if (Test-Path -LiteralPath $envFile) {
    if (Select-String -LiteralPath $envFile -Pattern '^MSSQL_SA_PASSWORD=.' -Quiet) {
        Write-Host "Keeping the SA password in $envFile."
    } else {
        Write-Warning "$envFile has no MSSQL_SA_PASSWORD line. Delete it to have a new one made."
    }
    exit 0
}

$random = [System.Security.Cryptography.RandomNumberGenerator]::Create()

# Characters from one set, from the system's cryptographic random source. Bytes past the last
# whole multiple of the set's size are skipped, so every character is equally likely.
function Get-RandomChars([string]$set, [int]$count) {
    $byte = New-Object byte[] 1
    $limit = 256 - (256 % $set.Length)
    $chars = New-Object System.Text.StringBuilder
    while ($chars.Length -lt $count) {
        $random.GetBytes($byte)
        if ($byte[0] -lt $limit) { [void]$chars.Append($set[$byte[0] % $set.Length]) }
    }
    $chars.ToString()
}

# The same shape as init-env.sh: 32 characters from all four of SQL Server's classes, with
# symbols that need no quoting in a connection string, an env file or a shell.
$upper = 'ABCDEFGHIJKLMNOPQRSTUVWXYZ'
$lower = 'abcdefghijklmnopqrstuvwxyz'
$digits = '0123456789'
$password = (Get-RandomChars $upper 6) + (Get-RandomChars $lower 6) + (Get-RandomChars $digits 6) +
    (Get-RandomChars '._-' 2) + (Get-RandomChars ($upper + $lower + $digits) 12)

$text = "# Made by .devcontainer/init-env.ps1 for this dev container's SQL Server. Not committed.`n" +
    "# See init-env.sh before deleting it.`n" +
    "MSSQL_SA_PASSWORD=$password`n"

# CreateNew never overwrites a file that appeared in the meantime. UTF-8 without a byte-order
# mark and with LF line ends, as Docker Compose reads it.
$stream = [System.IO.File]::Open($envFile, [System.IO.FileMode]::CreateNew, [System.IO.FileAccess]::Write)
try {
    $bytes = (New-Object System.Text.UTF8Encoding $false).GetBytes($text)
    $stream.Write($bytes, 0, $bytes.Length)
} finally {
    $stream.Dispose()
}
Write-Host "Made $envFile with a new random SA password."
