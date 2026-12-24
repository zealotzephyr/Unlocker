# Builds Unlocker.exe with the C# compiler that ships with Windows.
$csc = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
& $csc /nologo /codepage:65001 /optimize /platform:x64 /target:winexe "/win32manifest:$PSScriptRoot\src\app.manifest" "/out:$PSScriptRoot\Unlocker.exe" "$PSScriptRoot\src\Core.cs" "$PSScriptRoot\src\App.cs"
exit $LASTEXITCODE
