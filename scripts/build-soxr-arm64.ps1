<#
.SYNOPSIS
  Builds audio-repair/wheels/soxr-1.1.0-cp312-abi3-win_arm64.whl (python-soxr for Windows ARM64; PyPI has no such build).
  Run on Windows ARM64 with the MSVC ARM64 build tools. The source release is checked against its PyPI SHA-256, the C/C++
  runtime is linked statically (the module needs only python3.dll and KERNEL32.dll) and python-soxr's own tests must pass.
  The wheel is not byte-reproducible: after replacing it, update SoxrArm64Sha256 in src/VideoCreator.Core/Audio/AudioRepair.cs.
.PARAMETER VcVars
  vcvarsarm64.bat (or an equivalent script that sets PATH/INCLUDE/LIB for ARM64). Found with vswhere when omitted.
.PARAMETER Python
  A Windows ARM64 Python 3.12 used to create the build environment. uv's managed Python is used when omitted.
#>
param(
    [string]$VcVars,
    [string]$Python,
    [string]$OutDir = (Join-Path $PSScriptRoot '..\audio-repair\wheels')
)
$ErrorActionPreference = 'Stop'
$version = '1.1.0'
$sdistSha256 = '9f228ae21c78fa9359ca98d8a5e8e91f30639e438e574133dace62c5b5309e44'
if ([Runtime.InteropServices.RuntimeInformation]::OSArchitecture -ne 'Arm64') { throw 'Run this on Windows ARM64 (the build imports the module to generate its stubs).' }

if (-not $VcVars) {
    $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
    if (Test-Path $vswhere) {
        $vs = & $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.ARM64 -property installationPath
        if ($vs) { $VcVars = Join-Path $vs 'VC\Auxiliary\Build\vcvarsarm64.bat' }
    }
}
if (-not $VcVars -or -not (Test-Path -LiteralPath $VcVars)) {
    throw 'MSVC ARM64 build tools were not found. Install Visual Studio Build Tools with "MSVC ARM64 build tools" and the Windows SDK, or pass -VcVars.'
}

$work = Join-Path ([IO.Path]::GetTempPath()) ('vc-soxr-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $work | Out-Null
try {
    $venv = Join-Path $work 'venv'
    if ($Python) { & $Python -m venv $venv }
    else {
        $uv = (Get-Command uv -ErrorAction SilentlyContinue).Source
        if (-not $uv) { $uv = Join-Path $env:LOCALAPPDATA 'VideoCreator\audio-repair\uv\uv.exe' }
        if (-not (Test-Path -LiteralPath $uv)) { throw 'uv was not found. Pass -Python with a Windows ARM64 Python 3.12.' }
        $env:UV_NATIVE_TLS = '1'
        & $uv venv $venv --python cpython-3.12-windows-aarch64-none
    }
    if ($LASTEXITCODE -ne 0) { throw 'Could not create the build environment.' }
    $py = Join-Path $venv 'Scripts\python.exe'
    & $py -m ensurepip --upgrade | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'Could not set up pip in the build environment.' }
    if ((& $py -c 'import sysconfig; print(sysconfig.get_platform())').Trim() -ne 'win-arm64') { throw 'The build Python is not Windows ARM64.' }
    & $py -m pip install --disable-pip-version-check 'scikit-build-core==1.1.2' 'nanobind==2.15.0' 'cmake==4.4.5' 'ninja==1.13.2' `
        'setuptools_scm==10.3.4' 'build==1.6.1' numpy pytest
    if ($LASTEXITCODE -ne 0) { throw 'Could not install the build tools.' }

    # The source release through pip's configured index (proxies included), checked against PyPI's published hash.
    $sdist = Join-Path $work "soxr-$version.tar.gz"
    $fetch = @'
import hashlib, os, re, subprocess, sys, urllib.parse, urllib.request
config = subprocess.run([sys.executable, "-m", "pip", "config", "list"], capture_output=True, text=True).stdout
found = re.search(r"^[\w.-]*index-url='([^']+)'", config, re.M)
index = os.environ.get("PIP_INDEX_URL") or (found.group(1) if found else "https://pypi.org/simple")
page = index.rstrip("/") + "/soxr/"
m = re.search(r'href="([^"]*soxr-' + re.escape(sys.argv[1]) + r'\.tar\.gz[^"]*)"', urllib.request.urlopen(page).read().decode())
data = urllib.request.urlopen(urllib.parse.urljoin(page, m.group(1).replace("&amp;", "&"))).read()
if hashlib.sha256(data).hexdigest() != sys.argv[3]: sys.exit("soxr source release hash mismatch")
open(sys.argv[2], "wb").write(data)
'@
    $fetch | & $py - $version $sdist $sdistSha256
    if ($LASTEXITCODE -ne 0) { throw 'Could not download the python-soxr source release.' }
    # Its test helper is a symbolic link that Windows tar cannot create; the build does not use it.
    & tar -xzf $sdist -C $work 2>$null
    $src = Join-Path $work "soxr-$version"
    if (-not (Test-Path (Join-Path $src 'libsoxr\src\soxr.h'))) { throw 'The python-soxr source release could not be extracted.' }

    $dist = Join-Path $work 'dist'
    $build = "call `"$VcVars`" >nul && set CMAKE_GENERATOR=Ninja&& set CC=cl&& set CXX=cl&& cd /d `"$src`" && `"$py`" -m build --wheel --no-isolation --outdir `"$dist`"" +
        ' -C cmake.define.CMAKE_MSVC_RUNTIME_LIBRARY=MultiThreaded -C cmake.define.CMAKE_POLICY_DEFAULT_CMP0091=NEW'
    & $env:ComSpec /c $build
    if ($LASTEXITCODE -ne 0) { throw 'The python-soxr build failed.' }
    $wheel = Join-Path $dist "soxr-$version-cp312-abi3-win_arm64.whl"
    if (-not (Test-Path -LiteralPath $wheel)) { throw "The build did not produce $(Split-Path $wheel -Leaf)." }

    & $py -m pip install --disable-pip-version-check --force-reinstall --no-deps $wheel
    if ($LASTEXITCODE -ne 0) { throw 'The built wheel could not be installed.' }
    $module = (& $py -c 'import soxr.soxr_ext as m; print(m.__file__)').Trim()
    $deps = & $env:ComSpec /c "call `"$VcVars`" >nul && dumpbin /nologo /dependents `"$module`""
    $dlls = @($deps | ForEach-Object { $_.Trim() } | Where-Object { $_ -match '\.dll$' })
    $extra = @($dlls | Where-Object { $_ -notin 'python3.dll', 'KERNEL32.dll' })
    if ($extra.Count -gt 0) { throw "The module depends on DLLs that Python does not ship: $($extra -join ', ')" }
    & $py -m pytest -q (Join-Path $src 'tests')
    if ($LASTEXITCODE -ne 0) { throw 'python-soxr tests failed with the built wheel.' }

    New-Item -ItemType Directory -Force -Path $OutDir | Out-Null
    Copy-Item -LiteralPath $wheel -Destination $OutDir -Force
    $hash = (Get-FileHash -LiteralPath (Join-Path $OutDir (Split-Path $wheel -Leaf)) -Algorithm SHA256).Hash.ToLowerInvariant()
    Write-Host "Built $(Join-Path (Resolve-Path $OutDir) (Split-Path $wheel -Leaf))"
    Write-Host "SHA-256 $hash (SoxrArm64Sha256 in src/VideoCreator.Core/Audio/AudioRepair.cs)"
}
finally {
    Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue
}
