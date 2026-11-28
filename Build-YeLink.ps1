#Requires -Version 5.1
<#
.SYNOPSIS
    使用 Windows 自带 .NET Framework csc.exe 编译 YeLink 桌面程序（零外部 SDK 依赖）。
#>
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$srcDir = Join-Path $root 'src'
$libDir = Join-Path $srcDir 'lib'
$uiSrc  = Join-Path $srcDir 'ui'
$outDir = Join-Path $root 'outputs\YeLink'
$outUi  = Join-Path $outDir 'ui'

New-Item -ItemType Directory -Force -Path $outDir, $outUi | Out-Null

$csc = @(
    (Join-Path $env:SystemRoot 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'),
    (Join-Path $env:SystemRoot 'Microsoft.NET\Framework\v4.0.30319\csc.exe')
) | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1

if (-not $csc) { throw '找不到 .NET Framework csc.exe。' }

$csFiles = @(Get-ChildItem -LiteralPath $srcDir -Filter '*.cs' | Select-Object -ExpandProperty FullName)
$outExe = Join-Path $outDir 'YeLink.exe'
$iconFile = Join-Path $root 'assets\yelink.ico'

$argsList = @(
    '/nologo'
    '/target:winexe'
    '/platform:x64'
    '/optimize+'
    '/codepage:65001'
    "/out:$outExe"
    '/reference:System.dll'
    '/reference:System.Core.dll'
    '/reference:System.Drawing.dll'
    '/reference:System.Windows.Forms.dll'
    '/reference:System.Security.dll'
    '/reference:System.Runtime.Serialization.dll'
    '/reference:System.Management.dll'
    "/reference:$(Join-Path $libDir 'Microsoft.Web.WebView2.Core.dll')"
    "/reference:$(Join-Path $libDir 'Microsoft.Web.WebView2.WinForms.dll')"
)
if (Test-Path -LiteralPath $iconFile) {
    $argsList += "/win32icon:$iconFile"
}
$argsList += $csFiles

& $csc $argsList
if ($LASTEXITCODE -ne 0) { throw "csc 编译失败，退出码 $LASTEXITCODE" }

# Copy WebView2 runtime DLLs & UI assets
Copy-Item (Join-Path $libDir 'Microsoft.Web.WebView2.Core.dll') $outDir -Force
Copy-Item (Join-Path $libDir 'Microsoft.Web.WebView2.WinForms.dll') $outDir -Force
Copy-Item (Join-Path $libDir 'WebView2Loader.dll') $outDir -Force
Copy-Item (Join-Path $uiSrc '*') $outUi -Recurse -Force
if (Test-Path -LiteralPath (Join-Path $root 'README.md')) {
    Copy-Item (Join-Path $root 'README.md') $outDir -Force
}
if (Test-Path -LiteralPath (Join-Path $root 'LICENSE')) {
    Copy-Item (Join-Path $root 'LICENSE') $outDir -Force
}

$exeInfo = Get-Item -LiteralPath $outExe
Write-Host "编译成功：$($exeInfo.FullName)（$([math]::Round($exeInfo.Length/1KB,1)) KB）" -ForegroundColor Green
