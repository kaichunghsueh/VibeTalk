param([switch]$AutoStart)

$ErrorActionPreference = 'Stop'

$destination = Join-Path $env:LOCALAPPDATA 'VoiceInput'
$executable = Join-Path $destination 'VoiceInput.exe'
if (Get-Process -Name VoiceInput -ErrorAction SilentlyContinue | Where-Object Path -eq $executable) {
    throw 'Vibe Talk 正在執行，請先在右下角圖示按右鍵選「結束」，再安裝。'
}

$output = Join-Path $PSScriptRoot 'dist'
if (Test-Path -LiteralPath $output) { Remove-Item -LiteralPath $output -Recurse -Force }
dotnet publish (Join-Path $PSScriptRoot 'VoiceInput') -c Release -o $output --nologo -v quiet
if ($LASTEXITCODE -ne 0) { throw '建置失敗，沒有安裝。' }

New-Item -ItemType Directory -Force -Path $destination | Out-Null
Copy-Item -Path (Join-Path $output '*') -Destination $destination -Recurse -Force

$shell = New-Object -ComObject WScript.Shell
$shortcut = $shell.CreateShortcut((Join-Path ([Environment]::GetFolderPath('Programs')) 'VoiceInput.lnk'))
$shortcut.TargetPath = $executable
$shortcut.WorkingDirectory = $destination
$shortcut.Description = 'Vibe Talk'
$shortcut.Save()
if ($AutoStart) { Start-Process -FilePath $executable -ArgumentList '--enable-autostart' -Wait }
Write-Host '安裝完成。請從開始功能表開啟 VoiceInput。'
