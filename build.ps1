# 编译 TraeCheckinHelper.exe（需要 .NET Framework 4.x 自带的 csc.exe）
$ErrorActionPreference = 'Stop'

$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$csc = @(
    "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe",
    "$env:WINDIR\Microsoft.NET\Framework\v4.0.30319\csc.exe"
) | Where-Object { Test-Path $_ } | Select-Object -First 1

if (-not $csc) { throw '未找到 csc.exe，请安装 .NET Framework 4.x' }

& $csc /nologo /target:winexe /out:"$here\TraeCheckinHelper.exe" `
    /r:System.dll /r:System.Core.dll /r:System.Web.Extensions.dll `
    "$here\TraeCheckinHelper.cs"

if ($LASTEXITCODE -ne 0) { throw "编译失败，退出码 $LASTEXITCODE" }

"编译完成：$here\TraeCheckinHelper.exe"
