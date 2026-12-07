# SPDX-License-Identifier: GPL-3.0-only
# Copyright (C) 2026 blackhker and contributors

param([Parameter(Mandatory)][string] $Installer, [string] $App)

$ErrorActionPreference = 'Stop'
$path = (Resolve-Path -LiteralPath $Installer).Path
$assembly = [Reflection.Assembly]::Load([IO.File]::ReadAllBytes($path))
$flags = [Reflection.BindingFlags]'Static, NonPublic'
$package = $assembly.GetType('InstallerPackage', $true)
$ids = $assembly.GetType('PackageIds', $true)
$primary = $ids.GetField('Primary', $flags).GetRawConstantValue()
$alternate = $ids.GetField('Alternate', $flags).GetRawConstantValue()
$legacy = $ids.GetField('Legacy', $flags).GetRawConstantValue()
$installedType = $assembly.GetType('InstalledProduct', $true)
$select = $package.GetMethod('SelectProduct', $flags)
$extract = $package.GetMethod('Extract', $flags)
$normalize = $package.GetMethod('NormalizeDirectory', $flags)
$verifyPayload = $assembly.GetType('Setup', $true).GetMethod('VerifyPayload', $flags)
$wi = New-Object -ComObject WindowsInstaller.Installer
$wi.UILevel = 2

function Check($expected, $actual, $label) {
    if ($expected -cne $actual) { throw "$label expected '$expected', got '$actual'." }
}

function Installed($code, $dir) {
    [Activator]::CreateInstance($installedType, [Reflection.BindingFlags]'Instance, NonPublic',
        $null, [object[]]@($code, $dir), $null)
}

function Cost($msi, $request, $saved, $expected, $isUpgrade, $checkFiles = $false) {
    $s = $wi.OpenPackage($msi, 1)
    try {
        $s.Property('StartupFolder') = $startup + '\'
        Check 1 ($s.DoAction('AppSearch')) 'AppSearch'
        Check $shortcut ($s.Property('LOGINLINK')) 'Existing login shortcut'
        if ($request) { $s.Property('INSTALLDIR') = $request }
        if ($saved) { $s.Property('SAVEDINSTALLDIR') = $saved }
        if ($isUpgrade) { $s.Property('LEGACYPRODUCTS') = $legacy }
        if ($s.EvaluateCondition('SAVEDINSTALLDIR AND NOT INSTALLDIR') -eq 1) {
            Check 1 ($s.DoAction('UseSavedDirectory')) 'Restore location'
        }
        foreach ($action in 'CostInitialize','FileCost','CostFinalize','PublishDirectory') {
            Check 1 ($s.DoAction($action)) $action
        }
        Check ($expected + '\') ($s.Property('INSTALLDIR')) 'Program directory'
        Check ($expected + '\engine\') ($s.Property('Direngine')) 'Audio engine directory'
        Check ($expected + '\') ($s.Property('ARPINSTALLLOCATION')) 'Registered location'
        $condition = '(KEEPLOGIN OR LOGINLINK) AND (PREVIOUS OR LEGACYPRODUCTS OR Installed)'
        Check ([int][bool]$isUpgrade) ($s.EvaluateCondition($condition)) 'Login state during legacy upgrade'
        if ($checkFiles) {
            $s.FeatureRequestState('Main') = 3
            $db = $wi.OpenDatabase($msi, 0)
            $view = $db.OpenView('SELECT `Component_`, `FileName`, `Version` FROM `File`')
            try {
                $view.Execute()
                while ($record = $view.Fetch()) {
                    try {
                        $component = $record.StringData(1)
                        Check 3 ($s.ComponentRequestState($component)) ('Install action for ' + $record.StringData(2))
                        $name = $record.StringData(2).Split('|')[-1]
                        $folder = if ($name -in @('PodRelay.exe', 'LICENSE', 'NOTICE')) { $expected } else { [IO.Path]::Combine($expected, 'engine') }
                        $actualVersion = [string][Diagnostics.FileVersionInfo]::GetVersionInfo([IO.Path]::Combine($folder, $name)).FileVersion
                        Check $actualVersion ($record.StringData(3)) ('MSI version matches PE metadata for ' + $name)
                    } finally { [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($record) }
                }
            } finally {
                $view.Close()
                [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($view)
                [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($db)
            }
        }
    } finally {
        [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($s)
    }
}

$work = [IO.Directory]::CreateDirectory([IO.Path]::Combine([IO.Path]::GetTempPath(), 'podrelay-location-' + [guid]::NewGuid().ToString('N'))).FullName
$startup = [IO.Directory]::CreateDirectory([IO.Path]::Combine($work, 'Startup')).FullName
$shortcut = [IO.Path]::Combine($startup, 'PodRelay.lnk')
$firstMsi = [IO.Path]::Combine($work, 'a.msi')
$secondMsi = [IO.Path]::Combine($work, 'b.msi')
$firstCopy = [IO.Path]::Combine($work, 'a-repeat.msi')
$secondCopy = [IO.Path]::Combine($work, 'b-repeat.msi')
$existing = [IO.Path]::Combine($work, 'Existing App')
try {
    [IO.File]::WriteAllBytes($shortcut, [byte[]]@())
    $old = [IO.Path]::Combine($work, 'Old Location')
    $target = [IO.Path]::Combine($work, ([string][char]0x97F3 + [char]0x4E50 + ' Apps'), 'PodRelay')
    Check $target ($normalize.Invoke($null, [object[]]@('"' + $target + '\"'))) 'Quoted Unicode path'
    Check $primary ($select.Invoke($null, [object[]]@($null, $target))) 'Fresh install'
    Check $primary ($select.Invoke($null, [object[]]@((Installed $legacy $old), $target))) 'Legacy migration'
    Check $primary ($select.Invoke($null, [object[]]@((Installed '{EAAD938E-32B3-54F8-B876-3DE2F28286B7}' $target), $target))) 'Upgrade from failed 0.0.2 repair'
    Check $primary ($select.Invoke($null, [object[]]@((Installed $primary $target), $target.ToUpperInvariant()))) 'Repair'
    Check $alternate ($select.Invoke($null, [object[]]@((Installed $primary $old), $target))) 'Move'
    Check $primary ($select.Invoke($null, [object[]]@((Installed $alternate $target), $old))) 'Move back'
    $extract.Invoke($null, [object[]]@($firstMsi, $primary))
    $extract.Invoke($null, [object[]]@($secondMsi, $alternate))
    $extract.Invoke($null, [object[]]@($firstCopy, $primary))
    $extract.Invoke($null, [object[]]@($secondCopy, $alternate))
    Check (Get-FileHash -LiteralPath $firstMsi -Algorithm SHA256).Hash (Get-FileHash -LiteralPath $firstCopy -Algorithm SHA256).Hash 'Stable primary MSI'
    Check (Get-FileHash -LiteralPath $secondMsi -Algorithm SHA256).Hash (Get-FileHash -LiteralPath $secondCopy -Algorithm SHA256).Hash 'Stable alternate MSI'
    Cost $firstMsi $target $null $target $false
    Cost $firstMsi $null $old $old $false
    Cost $secondMsi $target $old $target $true
    if ($App) {
        $appPath = (Resolve-Path -LiteralPath $App).Path
        [void][IO.Directory]::CreateDirectory([IO.Path]::Combine($existing, 'engine'))
        foreach ($relative in 'PodRelay.exe', 'engine\PodRelay.Audio.exe', 'engine\PodRelay.Native.dll', 'LICENSE', 'NOTICE') {
            $missingRejected = $false
            try { $verifyPayload.Invoke($null, [object[]]@($existing)) }
            catch { $missingRejected = $_.Exception.GetBaseException() -is [IO.IOException] }
            Check $true $missingRejected ('Missing payload rejected before adding ' + $relative)
            [IO.File]::Copy([IO.Path]::Combine($appPath, $relative), [IO.Path]::Combine($existing, $relative))
        }
        $verifyPayload.Invoke($null, [object[]]@($existing))
        Cost $firstMsi $existing $null $existing $false $true
        Cost $secondMsi $existing $old $existing $true $true
    }
    $process = Start-Process -FilePath $path -ArgumentList '--quiet --install-dir relative' -WindowStyle Hidden -Wait -PassThru
    Check 87 $process.ExitCode 'Invalid silent install argument'
    Write-Output 'Verified MSI repair/relocation planning, payload completeness, and same-version existing-file install actions when -App is supplied.'
} finally {
    [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($wi)
    [IO.File]::Delete($firstMsi)
    [IO.File]::Delete($secondMsi)
    [IO.File]::Delete($firstCopy)
    [IO.File]::Delete($secondCopy)
    [IO.File]::Delete($shortcut)
    if ([IO.Directory]::Exists($existing)) {
        foreach ($relative in 'PodRelay.exe', 'engine\PodRelay.Audio.exe', 'engine\PodRelay.Native.dll', 'LICENSE', 'NOTICE') {
            [IO.File]::Delete([IO.Path]::Combine($existing, $relative))
        }
        [IO.Directory]::Delete([IO.Path]::Combine($existing, 'engine'))
        [IO.Directory]::Delete($existing)
    }
    [IO.Directory]::Delete($startup)
    [IO.Directory]::Delete($work)
}
