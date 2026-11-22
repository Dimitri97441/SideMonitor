# Installe SideMonitor pour l'utilisateur courant (aucun droit administrateur requis).
$ErrorActionPreference = 'Stop'
$src = Join-Path $PSScriptRoot 'bin\SideMonitor.exe'
$dir = Join-Path $env:LOCALAPPDATA 'Programs\SideMonitor'
$exe = Join-Path $dir 'SideMonitor.exe'

Get-Process SideMonitor -ErrorAction SilentlyContinue | Stop-Process -Force -Confirm:$false
Start-Sleep -Milliseconds 500
New-Item -ItemType Directory -Force $dir | Out-Null
Copy-Item $src $exe -Force

# Script de desinstallation
$un = Join-Path $dir 'desinstaller.cmd'
@"
@echo off
taskkill /im SideMonitor.exe /f >nul 2>&1
reg delete "HKCU\Software\Microsoft\Windows\CurrentVersion\Run" /v SideMonitor /f >nul 2>&1
reg delete "HKCU\Software\Microsoft\Windows\CurrentVersion\Uninstall\SideMonitor" /f >nul 2>&1
del "%APPDATA%\Microsoft\Windows\Start Menu\Programs\SideMonitor.lnk" >nul 2>&1
rmdir /s /q "%APPDATA%\SideMonitor" >nul 2>&1
cd /d "%TEMP%"
start "" /b cmd /c "timeout /t 2 >nul & rmdir /s /q $dir"
"@ | Set-Content -Path $un -Encoding ASCII

# Raccourci menu Demarrer
$lnk = Join-Path $env:APPDATA 'Microsoft\Windows\Start Menu\Programs\SideMonitor.lnk'
$sh = New-Object -ComObject WScript.Shell
$s = $sh.CreateShortcut($lnk)
$s.TargetPath = $exe; $s.WorkingDirectory = $dir; $s.IconLocation = "$exe,0"
$s.Description = 'Barre laterale de surveillance systeme'
$s.Save()

# Demarrage avec Windows
Set-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' -Name SideMonitor -Value "`"$exe`""

# Entree dans Parametres > Applications installees
$k = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\SideMonitor'
New-Item -Path $k -Force | Out-Null
Set-ItemProperty $k -Name DisplayName -Value 'SideMonitor'
Set-ItemProperty $k -Name DisplayVersion -Value '1.1.0'
Set-ItemProperty $k -Name Publisher -Value 'SideMonitor'
Set-ItemProperty $k -Name DisplayIcon -Value $exe
Set-ItemProperty $k -Name InstallLocation -Value $dir
Set-ItemProperty $k -Name UninstallString -Value "`"$un`""
Set-ItemProperty $k -Name NoModify -Value 1 -Type DWord
Set-ItemProperty $k -Name NoRepair -Value 1 -Type DWord
Set-ItemProperty $k -Name EstimatedSize -Value ([int]((Get-Item $exe).Length / 1KB)) -Type DWord

Start-Process $exe
"Installe dans $dir"
