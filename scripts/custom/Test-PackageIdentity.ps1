# Compare built Windows Installer databases read-only. Never executes the packages.
param(
    [Parameter(Mandatory)][string]$DefaultMsi,
    [Parameter(Mandatory)][string]$CustomMsi
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Read-Table($Database, [string]$Table, [int]$KeyColumn, [int]$ValueColumn) {
    $view = $Database.OpenView("SELECT * FROM $Table")
    $values = @{}
    try {
        [void]$view.Execute()
        while ($row = $view.Fetch()) {
            $values[$row.StringData($KeyColumn)] = $row.StringData($ValueColumn)
        }
    } finally {
        [void]$view.Close()
    }
    return $values
}

$installer = New-Object -ComObject WindowsInstaller.Installer
$default = $installer.OpenDatabase((Resolve-Path -LiteralPath $DefaultMsi).Path, 0)
$custom = $installer.OpenDatabase((Resolve-Path -LiteralPath $CustomMsi).Path, 0)
$original = Read-Table $default Property 1 2
$lab = Read-Table $custom Property 1 2
if ($original.ProductName -ne 'OpenCfDrive' -or $lab.ProductName -ne 'OpenCfDrive Custom' -or
    $original.UpgradeCode -ne '{EDC64FFF-9ECA-4514-8D88-DD813C5083D8}' -or
    $lab.UpgradeCode -ne '{0F0142A8-FFEF-4AF7-AC01-A7B625322905}' -or
    $lab.ProductCode -eq $original.ProductCode) { throw 'Product identity mismatch' }

$components = Read-Table $default Component 1 2
$other = Read-Table $custom Component 1 2
foreach ($component in $components.Keys) {
    if (!$other[$component] -or $components.Values -contains $other[$component]) {
        throw "Shared or missing component $component"
    }
}
foreach ($product in @($default, $custom)) {
    $name = if ($product -eq $custom) { 'OpenCfDriveCustom' } else { 'OpenCfDrive' }
    $files = Read-Table $product File 1 3
    $folders = Read-Table $product Directory 1 3
    $actions = Read-Table $product CustomAction 1 4
    $keys = Read-Table $product Registry 1 3
    $shortcuts = Read-Table $product Shortcut 1 3
    if (($folders.INSTALLFOLDER -split '\|')[-1] -ne $name -or
        ($files.ServiceExe -split '\|')[-1] -ne "$name.Service.exe" -or
        ($files.AppExe -split '\|')[-1] -ne "$name.exe" -or
        ($shortcuts.OpenCfDriveShortcut -split '\|')[-1] -ne (Read-Table $product Property 1 2).ProductName -or
        $actions.QuitInstalledApp -ne ('"[INSTALLFOLDER]' + $name + '.exe" --quit') -or
        $actions.StopInstalledService -ne ('"[INSTALLFOLDER]' + $name + '.Service.exe" --stop') -or
        !$keys.Count -or ($keys.Values | Where-Object { $_ -ne "Software\$name" })) {
        throw "Unexpected installation target for $name"
    }
}
Write-Host 'MSI identity, components, registry, shortcuts and process targets verified.'
