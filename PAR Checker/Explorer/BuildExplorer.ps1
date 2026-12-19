param(
    [Parameter(Mandatory)]
    [string]$CompilerPath
)

$ErrorActionPreference = 'Stop'
$compiler = (Resolve-Path -LiteralPath $CompilerPath).Path
$source = Join-Path $PSScriptRoot 'ExplorerVerb.cpp'
$exports = Join-Path $PSScriptRoot 'ExplorerVerb.def'
$output = Join-Path $PSScriptRoot 'Embedded'
New-Item -ItemType Directory -Force -Path $output | Out-Null
& $compiler --target=x86_64-w64-windows-gnu -std=c++17 -O2 -Wall -Wextra -Werror -shared -static -s `
    '-Wl,--no-insert-timestamp' -o (Join-Path $output 'x64.dll') $source $exports -lole32 -luuid -ladvapi32
if ($LASTEXITCODE -ne 0) { throw 'PAR Checker Explorer helper build failed.' }
