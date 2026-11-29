param([Parameter(Mandatory=$true)][string]$Dotnet,[Parameter(Mandatory=$true)][string]$ToolchainFile)
$ErrorActionPreference='Stop'
$root=Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$out=Join-Path $root 'test-results/mode-capture'
New-Item -ItemType Directory -Path $out -Force|Out-Null
& $Dotnet run --project (Join-Path $PSScriptRoot 'ModeCapture.csproj') --ignore-failed-sources | Tee-Object (Join-Path $out 'windows-policy.txt')
if($LASTEXITCODE){throw 'Windows mode capture policy tests failed.'}
& (Join-Path $root 'android/phone-client/tools/Check-Mode-Capture.ps1') -ToolchainFile $ToolchainFile
if($LASTEXITCODE){throw 'Phone mode capture policy tests failed.'}
function Read([string]$path){[IO.File]::ReadAllText((Join-Path $root $path))}
function Check([bool]$ok,[string]$name){if(!$ok){throw $name};Write-Output "PASS $name"}
$ui=Read 'src/BetterRemoteDesktop/Ui.cs'
$clipboard=Read 'src/BetterRemoteDesktop/ClipboardViewer.cs'
$focus=Read 'src/BetterRemoteDesktop/FocusZoom.cs'
$phone=Read 'android/phone-client/assets/app.html'
$engine=Read 'android/phone-client/src/com/bird/watcher/Engine.java'
$sync=Read 'android/phone-client/src/com/bird/watcher/ClipboardSync.java'
Check (!$ui.Contains('clipboardToggle, printScreen') -and !$clipboard.Contains('ToolStripButton print')) 'Windows separate screenshot controls removed'
Check ($ui.Contains('fullScreen.Click +=') -and $ui.Contains('QueueModeScreenshot(ClipboardWire.Screen, !fullScreen.Checked, fullScreen.Checked)')) 'Windows fullscreen user click captures desktop; state projection does not'
Check (!$clipboard.Contains('ClipboardWire.View') -and !$clipboard.Contains('screenshot-focused')) 'Windows desktop capture is never cropped; no fallback recapture'
Check ($focus.Contains('QueueModeScreenshot(ClipboardWire.Window, before, !before)')) 'FWZ explicit action owns the window capture'
Check ($clipboard.Contains('ReferenceEquals(inputs, queue)') -and $clipboard.Contains('clipboardSync.IsCurrent(generation)') -and $clipboard.Contains('stillCurrent() && ClipboardExchange.IsCurrent(copyExchange)')) 'Windows connection, sync generation and late clipboard publication remain guarded'
Check (!$phone.Contains("button('camera','Screenshot'") -and !$phone.Contains("send('screenshot'")) 'Phone separate screenshot controls removed'
Check ($sync.Contains('"clipboard-print-window":"clipboard-print-screen"') -and $sync.Contains('targets.contains(session.id)') -and $sync.Contains('session.input==input')) 'Phone uses authorized full-desktop/window capture and opted-in targets'
Check (($engine.Split('events.captureMode(s,capture)').Count-1) -eq 1 -and $engine.Contains('final long captureRequest=s.modeCapture.begin()')) 'Phone only explicit mode request can dispatch capture'
Check ($engine.Contains('try{events.captureMode(s,capture);}catch(Exception captureError)')) 'Phone screenshot failure cannot undo view mode'
Check (!$sync.Contains('new Video(') -and !$clipboard.Contains('new Video(')) 'One-shot clipboard capture opens no video/PNG stream'
@{passed=$true;hostContacted=$false;deviceContacted=$false;userClipboardTouched=$false;note='Executed production intent policies with fake capture/publication counters, plus source wiring contracts.'}|ConvertTo-Json|Set-Content (Join-Path $out 'proof.json')
