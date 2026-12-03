$ErrorActionPreference = "Stop"
$csc = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
$wpf = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\WPF"
$root = $PSScriptRoot
$brand = Join-Path $root "Assets\Brand"
$appIco = Join-Path $brand "app\EVE\EVE.ico"

Write-Host "[1/4] Building Eve.Core.dll..." -ForegroundColor Cyan
& $csc /nologo /target:library /optimize+ /out:"$root\Eve.Core.dll" `
    /r:System.dll /r:System.Core.dll /r:System.Management.dll /r:System.Windows.Forms.dll /r:System.Web.Extensions.dll `
    "$root\AssemblyInfo.cs" "$root\Core\Models.cs" "$root\Core\Abstractions.cs" "$root\Core\CoverageAndMaturity.cs" "$root\Core\Journal.cs" "$root\Core\Privacy.cs" "$root\Core\Sensors.cs" "$root\Core\PresentMon.cs" "$root\Core\PerformanceDiagnosis.cs" "$root\Core\ProcessOptimizer.cs" "$root\Core\Investigations.cs" "$root\Core\Cortex.cs" "$root\Core\WindowsProbe.cs" "$root\Core\Rules.cs" "$root\Core\FixCompiler.cs" "$root\Core\Experiments.cs" "$root\Core\Updater.cs" "$root\Core\Engine.cs"
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Write-Host "[2/4] Building eve-cli.exe..." -ForegroundColor Cyan
& $csc /nologo /target:exe /optimize+ /win32icon:"$appIco" /out:"$root\eve-cli.exe" `
    /r:"$root\Eve.Core.dll" /r:System.dll /r:System.Core.dll /r:System.Web.Extensions.dll `
    "$root\AssemblyInfo.cs" "$root\Cli\Program.cs"
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Write-Host "[3/4] Building Eve.Tests.exe..." -ForegroundColor Cyan
& $csc /nologo /target:exe /optimize+ /out:"$root\Eve.Tests.exe" `
    /r:"$root\Eve.Core.dll" /r:System.dll /r:System.Core.dll /r:System.Web.Extensions.dll `
    "$root\Tests\TestRunner.cs" "$root\Tests\ChallengeLab.cs" "$root\Tests\VeritasTests.cs" "$root\Tests\PropertyTests.cs" "$root\Tests\ApexChallengeTests.cs" "$root\Tests\ExpertReferencePlans.cs"
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

# Embed official EVE Precision-Light PNG & 14 dark/light tray state ICOs into EVE.exe (100% portable!)
$resArgs = @("/resource:$brand\app\EVE\64.png,eve.app.64.png")
foreach ($t in @("dark", "light")) {
    foreach ($st in @("standby", "investigating", "improvements", "tuning", "verified", "attention", "failed")) {
        $resArgs += "/resource:$brand\tray\$t\$st\$st.ico,eve.tray.$t.$st.ico"
    }
}

Write-Host "[4/4] Building EVE.exe (Win11 Acrylic + EVE Precision Light Brand Kit)..." -ForegroundColor Cyan
& $csc /nologo /target:winexe /optimize+ /win32icon:"$appIco" @resArgs /out:"$root\EVE.exe" `
    /r:"$root\Eve.Core.dll" `
    /r:System.dll /r:System.Core.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll /r:System.Xaml.dll `
    /r:"$wpf\PresentationCore.dll" /r:"$wpf\PresentationFramework.dll" /r:"$wpf\WindowsBase.dll" `
    "$root\AssemblyInfo.cs" "$root\Ui\BrandAssets.cs" "$root\Ui\EveApp.cs"
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Get-ChildItem "$root\Eve.Core.dll","$root\eve-cli.exe","$root\Eve.Tests.exe","$root\EVE.exe" |
    Select-Object Name, @{N="KB";E={[math]::Round($_.Length/1KB,1)}} | Format-Table -AutoSize
