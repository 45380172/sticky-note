# 編譯便利貼：使用系統內建 csc.exe（不需安裝任何 SDK），輸出 便利貼.exe 到本資料夾
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$fw   = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319'
$csc  = Join-Path $fw 'csc.exe'
$wpf  = Join-Path $fw 'WPF'
$out  = Join-Path $root '便利貼.exe'

if (-not (Test-Path $csc)) { throw "找不到 csc.exe：$csc" }

$refs = 'PresentationCore.dll','PresentationFramework.dll','WindowsBase.dll','System.Xaml.dll',
        'System.dll','System.Core.dll','System.Drawing.dll','System.Windows.Forms.dll','Microsoft.VisualBasic.dll'
$cscArgs = @('/nologo', '/target:winexe', '/codepage:65001', '/optimize', '/warn:4',
          "/out:$out", "/win32icon:$(Join-Path $root 'src\icon.ico')", "/lib:$wpf")
$cscArgs += $refs | ForEach-Object { "/r:$_" }
$cscArgs += (Join-Path $root 'src\StickyNote.cs')
$cscArgs += (Join-Path $root 'src\ImageEditor.cs')
$cscArgs += (Join-Path $root 'src\NoteList.cs')

& $csc @cscArgs
if ($LASTEXITCODE -ne 0) { throw "編譯失敗（代碼 $LASTEXITCODE）。若便利貼正在執行，請先從系統匣結束。" }
Write-Host "編譯完成：$out"
