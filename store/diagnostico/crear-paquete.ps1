<#
Construye el MSIX de Microsoft Store a partir del código actual.
No modifica artifacts/app ni artifacts/installer y no registra, firma ni publica el paquete: lo firma Microsoft al
aprobarlo. Con -RevisionDiagnostico (solo pruebas locales) no sirve para la Store, que reserva esa cifra.

GitHub compila el contenido en cada publicación (artefacto «MegaCopier-Store-contenido»). Para montar el paquete con
la identidad de la Store sin compilar nada: -Contenido <carpeta descomprimida de ese artefacto>.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Identity,
    [Parameter(Mandatory)][string]$Publisher,
    [Parameter(Mandatory)][string]$PublisherDisplayName,
    [ValidateRange(0,65535)][int]$RevisionDiagnostico = 0,
    [string]$Destino,   # carpeta de salida (nueva); sin ella, una distinta en cada ejecución
    [string]$Contenido  # app ya compilada para la Store: solo se monta el paquete
)
$ErrorActionPreference = 'Stop'
$root = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$version = ([xml](Get-Content (Join-Path $root 'Directory.Build.props') -Raw)).Project.PropertyGroup.Version
if ($version -notmatch '^\d+\.\d+\.\d+$') { throw 'La versión de Directory.Build.props debe ser x.y.z.' }
$shell = "MegaCopierShell-$version.dll"
$sdk = Get-ChildItem (Join-Path ${env:ProgramFiles(x86)} 'Windows Kits/10/bin') -Directory -Filter '10.*' |
    Sort-Object { [version]$_.Name } -Descending | ForEach-Object { Join-Path $_.FullName 'x64/makeappx.exe' } |
    Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
if (-not $sdk) { throw 'Falta MakeAppx del SDK de Windows.' }

# Carpeta nueva por ejecución: ninguna compilación anterior se borra ni se sobrescribe.
$out = if ($Destino) { [IO.Path]::GetFullPath([IO.Path]::Combine($root, $Destino)) } else { Join-Path $root ("artifacts/store/paquete-" + [guid]::NewGuid().ToString('N')) }
if (Test-Path -LiteralPath $out) { throw "Ya existe $out" }
$layout = Join-Path $out 'contenido'
New-Item -ItemType Directory -Path $layout -Force | Out-Null
if ($Contenido) {
    Copy-Item -Path (Join-Path $Contenido '*') -Destination $layout -Recurse
    foreach ($needed in @('MegaCopier.exe', 'mcopy.exe', $shell)) {
        if (-not (Test-Path -LiteralPath (Join-Path $layout $needed))) { throw "El contenido no es el de la versión $($version): falta $needed." }
    }
}
else {
# Publicar en una carpeta exclusiva, sin reemplazar la app ni el instalador habituales.
$installer = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio/Installer'
if (Test-Path -LiteralPath $installer) { $env:PATH = "$installer;$env:PATH" }
& dotnet publish (Join-Path $root 'src/MegaCopier.App') -c Release -o $layout -nologo
if ($LASTEXITCODE -ne 0) { throw 'No se pudo compilar la aplicación para el diagnóstico.' }
& (Join-Path $root 'src/MegaCopier.ShellExt/build.ps1') -Output $layout -Version $version -Store
$cliOut = Join-Path $out 'consola'
& dotnet publish (Join-Path $root 'src/MegaCopier.Cli') -c Release -o $cliOut -nologo
if ($LASTEXITCODE -ne 0) { throw 'No se pudo compilar la consola para el diagnóstico.' }
foreach ($excluded in @('MegaCopierShell.msix', 'portable.txt')) {
    $path = Join-Path $layout $excluded
    if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path -Force }
}
Copy-Item -LiteralPath (Join-Path $cliOut 'mcopy.exe') -Destination $layout
}
$logos = Join-Path $root 'src/MegaCopier.ShellExt/package'
foreach ($logo in @('StoreLogo.png','Square150x150Logo.png','Square44x44Logo.png')) {
    Copy-Item -LiteralPath (Join-Path $logos $logo) -Destination $layout
}
$manifest = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'AppxManifest.xml'))
$manifest = $manifest.Replace('$IDENTITY$', [Security.SecurityElement]::Escape($Identity)).
    Replace('$PUBLISHER$', [Security.SecurityElement]::Escape($Publisher)).
    Replace('$PUBLISHERDISPLAY$', [Security.SecurityElement]::Escape($PublisherDisplayName)).
    Replace('$VERSION$', "$version.$RevisionDiagnostico").Replace('$DLL$', $shell)
[IO.File]::WriteAllText((Join-Path $layout 'AppxManifest.xml'), $manifest, [Text.UTF8Encoding]::new($false))
$package = Join-Path $out "MegaCopier-$version.$RevisionDiagnostico.msix"
& $sdk pack /d $layout /p $package
if ($LASTEXITCODE -ne 0) { throw 'MakeAppx no pudo validar o crear el paquete.' }
Write-Host "Paquete para Microsoft Store, sin firma (la pone Microsoft): $package"
