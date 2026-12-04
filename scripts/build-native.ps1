$ErrorActionPreference = "Stop"

$vcvars = "C:\Program Files\Microsoft Visual Studio\18\Insiders\VC\Auxiliary\Build\vcvars64.bat"
if (-not (Test-Path $vcvars)) {
    throw "Could not locate vcvars64.bat at $vcvars"
}

cmd /c "call `"$vcvars`" >nul && cmake -S engines\RemoteX.Native -B engines\RemoteX.Native\build\win-x64 -G `"NMake Makefiles`" -DCMAKE_BUILD_TYPE=Release -DCMAKE_POLICY_DEFAULT_CMP0141=NEW -DCMAKE_MSVC_DEBUG_INFORMATION_FORMAT=Embedded && cmake --build engines\RemoteX.Native\build\win-x64"
