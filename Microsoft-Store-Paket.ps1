[CmdletBinding()]
param(
    [string]$Version
)

$ErrorActionPreference = 'Stop'

$projectPath = Join-Path $PSScriptRoot 'Vortragsmanager\Vortragsmanager.csproj'
$manifestPath = Join-Path $PSScriptRoot 'Vortragsmanager\Platforms\Windows\Package.appxmanifest'

$project = [System.Xml.XmlDocument]::new()
$project.PreserveWhitespace = $true
$project.Load($projectPath)
$versionNode = $project.SelectSingleNode('/Project/PropertyGroup/ApplicationDisplayVersion')
if ($null -eq $versionNode) {
    throw 'ApplicationDisplayVersion fehlt in der Vortragsmanager.csproj.'
}
$titleNode = $project.SelectSingleNode('/Project/PropertyGroup/ApplicationTitle')
if ($null -eq $titleNode -or [string]::IsNullOrWhiteSpace($titleNode.InnerText)) {
    throw 'ApplicationTitle fehlt in der Vortragsmanager.csproj.'
}
$applicationTitle = $titleNode.InnerText.Trim()

$displayVersion = $versionNode.InnerText.Trim()
if ($PSBoundParameters.ContainsKey('Version')) {
    $displayVersion = $Version.Trim()
}

$parsedVersion = $null
if ($displayVersion -notmatch '^[0-9]+\.[0-9]+\.[0-9]+$' -or
    -not [version]::TryParse($displayVersion, [ref]$parsedVersion) -or
    $parsedVersion.Major -gt 65535 -or $parsedVersion.Minor -gt 65535 -or $parsedVersion.Build -gt 65535) {
    throw "Die App-Version '$displayVersion' muss aus drei Zahlen von 0 bis 65535 bestehen, z. B. 2.0.1."
}

$displayVersion = $parsedVersion.ToString(3)
$packageVersion = "$displayVersion.0"

$manifest = [System.Xml.XmlDocument]::new()
$manifest.PreserveWhitespace = $true
$manifest.Load($manifestPath)
$namespaces = [System.Xml.XmlNamespaceManager]::new($manifest.NameTable)
$namespaces.AddNamespace('appx', 'http://schemas.microsoft.com/appx/manifest/foundation/windows10')
$namespaces.AddNamespace('uap', 'http://schemas.microsoft.com/appx/manifest/uap/windows10')
$identity = $manifest.SelectSingleNode('/appx:Package/appx:Identity', $namespaces)
$packageTitle = $manifest.SelectSingleNode('/appx:Package/appx:Properties/appx:DisplayName', $namespaces)
$visualTitle = $manifest.SelectSingleNode('/appx:Package/appx:Applications/appx:Application/uap:VisualElements/@DisplayName', $namespaces)
if ($null -eq $identity -or $null -eq $packageTitle -or $null -eq $visualTitle) {
    throw 'Die Paketidentitaet oder der Anzeigename fehlt in Package.appxmanifest.'
}

$msbuild = Get-Command 'MSBuild.exe' -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1 -ExpandProperty Source
if (-not $msbuild) {
    $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
    if (Test-Path -LiteralPath $vswhere -PathType Leaf) {
        $msbuild = & $vswhere -latest -products '*' -requires Microsoft.Component.MSBuild `
            -find 'MSBuild\Current\Bin\amd64\MSBuild.exe' | Select-Object -First 1
    }
}

if (-not $msbuild) {
    throw 'Visual Studio MSBuild wurde nicht gefunden. Starte das Skript in der Developer PowerShell fuer Visual Studio.'
}

if ($versionNode.InnerText -ne $displayVersion) {
    $versionNode.InnerText = $displayVersion
    $project.Save($projectPath)
}

if ($identity.GetAttribute('Version') -ne $packageVersion -or
    $packageTitle.InnerText -cne $applicationTitle -or $visualTitle.Value -cne $applicationTitle) {
    $identity.SetAttribute('Version', $packageVersion)
    $packageTitle.InnerText = $applicationTitle
    $visualTitle.Value = $applicationTitle
    $manifest.Save($manifestPath)
}

$framework = 'net10.0-windows10.0.19041.0'
$buildArguments = @(
    $projectPath
    '-restore'
    # Clean first so generated AppxManifest.xml files cannot retain an older version.
    '-t:Clean;Publish'
    '-p:Configuration=Release'
    "-p:TargetFramework=$framework"
    "-p:TargetFrameworks=$framework"
    '-p:RuntimeIdentifierOverride=win-x64'
    "-p:AppxPackageVersion=$packageVersion"
    '-p:BuildMicrosoftStorePackage=true'
)

Write-Host "Erstelle das Store-Paket $packageVersion (x64)."
Push-Location -LiteralPath $PSScriptRoot
try {
    & $msbuild @buildArguments
    if ($LASTEXITCODE -ne 0) {
        throw "Der Store-Build ist fehlgeschlagen (MSBuild-Exitcode $LASTEXITCODE)."
    }
}
finally {
    Pop-Location
}

$uploadPath = Join-Path (Split-Path -Parent $projectPath) "AppPackages\Vortragsmanager_${packageVersion}_x64.msixupload"
if (-not (Test-Path -LiteralPath $uploadPath -PathType Leaf)) {
    throw "Die erwartete Upload-Datei fehlt unter '$uploadPath'."
}

Add-Type -AssemblyName System.IO.Compression.FileSystem
$upload = [System.IO.Compression.ZipFile]::OpenRead($uploadPath)
try {
    $packageEntry = $upload.Entries | Where-Object Name -like '*.msix' | Select-Object -First 1
    if ($null -eq $packageEntry) {
        throw "In '$uploadPath' fehlt das MSIX-Paket."
    }

    $package = [System.IO.Compression.ZipArchive]::new($packageEntry.Open())
    try {
        $packagedManifest = [System.Xml.XmlDocument]::new()
        $manifestStream = $package.GetEntry('AppxManifest.xml').Open()
        try {
            $packagedManifest.Load($manifestStream)
        }
        finally {
            $manifestStream.Dispose()
        }
    }
    finally {
        $package.Dispose()
    }
}
finally {
    $upload.Dispose()
}

$packagedTitle = $packagedManifest.SelectSingleNode('/appx:Package/appx:Properties/appx:DisplayName', $namespaces).InnerText
$packagedVersion = $packagedManifest.SelectSingleNode('/appx:Package/appx:Identity/@Version', $namespaces).Value
if ($packagedTitle -cne $applicationTitle -or $packagedVersion -ne $packageVersion) {
    throw "Das Uploadpaket enthaelt '$packagedTitle' ($packagedVersion). Erwartet wird '$applicationTitle' ($packageVersion)."
}

Write-Host 'Store-Uploadpaket erstellt:'
Get-Item -LiteralPath $uploadPath | Select-Object -ExpandProperty FullName
