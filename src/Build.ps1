# 在源码目录定位输入，在其上一级写入程序。使用 -Tests 额外构建两个测试入口。
param([switch]$Tests)
$ErrorActionPreference='Stop'
Set-Location -LiteralPath $PSScriptRoot
$compiler=Join-Path $env:windir 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$flags=@('/nologo','/platform:x64','/optimize+','/unsafe','/codepage:65001')
$core=@('Kernel.cs','Store.cs','Recorder.cs','Metrics.cs')
function Build-FlowScopeBinary {
    & $compiler @flags @args
    if($LASTEXITCODE -ne 0) {throw "C# compilation failed ($LASTEXITCODE)"}
}
# 每次构建独占临时目录。图标生成器只在编译期使用，最后统一释放。
$staging=Join-Path ([System.IO.Path]::GetTempPath()) ([Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $staging | Out-Null
try {
    Build-FlowScopeBinary "/out:$staging\IconBuilder.exe" '/main:FlowScope.IconBuilder' @core Design.cs IconBuilder.cs
    & "$staging\IconBuilder.exe" "$staging\app.ico"
    if($LASTEXITCODE -ne 0) {throw 'Icon generation failed'}
    Build-FlowScopeBinary '/target:winexe' '/out:..\FlowScope2.exe' "/win32icon:$staging\app.ico" @core Design.cs Dashboard.cs Inspector.cs
    if($Tests) {
        Build-FlowScopeBinary '/out:..\Tests.exe' @core Tests.cs
        Build-FlowScopeBinary '/out:..\LiveTest.exe' @core LiveTest.cs GraphicsProbe.cs
    }
} finally {
    foreach($name in @('IconBuilder.exe','app.ico')) {
        $path=Join-Path $staging $name
        if(Test-Path -LiteralPath $path) {Remove-Item -LiteralPath $path -Force}
    }
    [System.IO.Directory]::Delete($staging)
}
