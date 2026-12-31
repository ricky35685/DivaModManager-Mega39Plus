# MikuMikuLibrary 依赖说明

`MikuMikuLibrary.dll` 从 [MikuMikuLibrary 上游源码](https://github.com/blueskythlikesclouds/MikuMikuLibrary)
的提交 `82380f1e40bbcf07d19c4ac8d0bdb95845be3628` 确定性构建而成。[查看 MIT 许可证](LICENSE.md)。

该托管库面向 Windows 上的 .NET 10，使用 Windows 桌面共享框架的 System.Drawing.Common。
DivaModManager 用它读取和写入 MEGA39+ 的 FARC、SpriteSet 和 SpriteDatabase。
纹理编解码由 BCnEncoder.Net 提供。发布包未附带 MikuMikuLibrary 的原生二进制文件。

如需复现构建，请准备 Windows x64 版 .NET SDK 10.0.405 和上述提交的干净副本。
将管理器源码 `DivaModManager/ThirdParty/MikuMikuLibrary` 目录中的
`net10-compat.patch` 复制到上游源码根目录，再执行以下命令。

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

构建产物 SHA-256

`2B2CE669CD9AE64C90E44AB9B6B2C1B3D51DDB4A2FA9663117CE2DAFCDF222F9`
