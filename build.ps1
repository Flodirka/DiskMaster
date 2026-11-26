$ErrorActionPreference = 'Stop'
Push-Location $PSScriptRoot
try {
    & npm ci --prefix ui
    if ($LASTEXITCODE -ne 0) { throw 'UI dependency installation failed.' }
    & npm run build --prefix ui
    if ($LASTEXITCODE -ne 0) { throw 'UI build failed.' }
    & dotnet run --project tests/Tests.csproj -c Release
    if ($LASTEXITCODE -ne 0) { throw 'Regression checks failed.' }

    $staging = Join-Path $PSScriptRoot ('obj/package-' + [guid]::NewGuid().ToString('N'))
    & dotnet publish DiskMaster.csproj -c Release -r win-x64 --self-contained false -o $staging
    if ($LASTEXITCODE -ne 0) { throw 'Windows publish failed.' }
    $package = Join-Path $PSScriptRoot 'publish'
    if (Test-Path -LiteralPath $package) {
        $archive = Join-Path $PSScriptRoot ('artifacts/archive/' + (Get-Date -Format 'yyyyMMdd-HHmmss-fff'))
        $null = New-Item -ItemType Directory -Path $archive
        $backup = Join-Path $archive 'publish'
        Move-Item -LiteralPath $package -Destination $backup
        Move-Item -LiteralPath $staging -Destination $package
        $zip = Join-Path $archive 'publish.zip'
        [IO.Compression.ZipFile]::CreateFromDirectory($backup, $zip)
        $stored = [IO.Compression.ZipFile]::OpenRead($zip)
        try {
            $files = @(Get-ChildItem -LiteralPath $backup -File -Recurse -Force)
            if (@($stored.Entries | Where-Object { $_.Name }).Count -ne $files.Count) { throw 'Archive file count differs.' }
            foreach ($file in $files) {
                $name = $file.FullName.Substring($backup.Length + 1).Replace('\', '/')
                $entry = $stored.GetEntry($name)
                if (!$entry -or $entry.Length -ne $file.Length) { throw "Archive entry differs: $name" }
                $stream = $entry.Open()
                try {
                    $hash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($stream))
                    if ($hash -ne (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash) { throw "Archive checksum differs: $name" }
                } finally { $stream.Dispose() }
            }
        } finally { $stored.Dispose() }
        $resolved = [IO.Path]::GetFullPath($backup)
        if (!$resolved.StartsWith([IO.Path]::GetFullPath($archive) + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
            throw 'Archive source is outside its archive directory.'
        }
        Remove-Item -LiteralPath $resolved -Recurse -Force
        Write-Output "Previous package verified and archived: $zip"
    } else {
        Move-Item -LiteralPath $staging -Destination $package
    }
    Write-Output "Ready: $package\DiskMaster.exe"
} finally { Pop-Location }
