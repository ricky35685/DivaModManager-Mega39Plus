# MikuMikuLibrary dependency

`MikuMikuLibrary.dll` is a deterministic build of commit
`82380f1e40bbcf07d19c4ac8d0bdb95845be3628` from
<https://github.com/blueskythlikesclouds/MikuMikuLibrary>.

The managed library targets .NET 10 for Windows and uses System.Drawing.Common
from the Windows Desktop shared framework. DivaModManager reads and writes
MEGA39+ FARC, SpriteSet and SpriteDatabase structures with this library.
Texture codecs come from BCnEncoder.Net. No MikuMikuLibrary native binary is
shipped.

To reproduce this build, use the Windows x64 .NET SDK 10.0.405 and a clean
checkout of the commit above. Copy `net10-compat.patch` to the checkout root
and run the following commands.

```powershell
git apply --unidiff-zero .\net10-compat.patch
$sourceRoot = (Resolve-Path .).Path
$arguments = @(
    'build', 'MikuMikuLibrary/MikuMikuLibrary.csproj',
    '-c', 'Release',
    '-p:ContinuousIntegrationBuild=true',
    '-p:Deterministic=true',
    '-p:DebugType=None',
    '-p:DebugSymbols=false',
    "-p:PathMap=$sourceRoot=/_/MikuMikuLibrary",
    '-p:SourceRevisionId=82380f1e40bbcf07d19c4ac8d0bdb95845be3628'
)
dotnet @arguments
Get-FileHash .\MikuMikuLibrary\bin\Release\net10.0-windows\MikuMikuLibrary.dll -Algorithm SHA256
```

Build SHA-256

`2B2CE669CD9AE64C90E44AB9B6B2C1B3D51DDB4A2FA9663117CE2DAFCDF222F9`
