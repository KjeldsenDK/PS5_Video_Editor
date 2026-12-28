# Compiles Convert.cu to Convert.ptx. Only needed after changing Convert.cu.
# Needs NVIDIA's CUDA toolkit (12.x) and the Visual C++ build tools.
$ErrorActionPreference = 'Stop'
$vs = & "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe" -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (-not $vs) { throw 'The Visual C++ build tools were not found.' }
if (-not $env:CUDA_PATH) { throw 'The CUDA toolkit was not found (CUDA_PATH is not set).' }

# sm_60 = GeForce GTX 10 series, the oldest cards that decode 10-bit VP9. The driver compiles the PTX for the card in use.
$nvcc = "`"$env:CUDA_PATH\bin\nvcc.exe`" -ptx -arch=sm_60 -use_fast_math -allow-unsupported-compiler -D_ALLOW_COMPILER_AND_STL_VERSION_MISMATCH `"$PSScriptRoot\Convert.cu`" -o `"$PSScriptRoot\Convert.ptx`""
$batch = Join-Path ([IO.Path]::GetTempPath()) "build-kernel-$PID.cmd"
Set-Content $batch -Encoding ascii -Value "@call `"$vs\VC\Auxiliary\Build\vcvars64.bat`" >nul 2>nul", "@$nvcc"
try { & cmd /c $batch; if ($LASTEXITCODE -ne 0) { throw 'Convert.cu could not be compiled.' } }
finally { Remove-Item $batch }
"Convert.ptx: $((Get-Item "$PSScriptRoot\Convert.ptx").Length) bytes"
