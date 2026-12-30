Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, System.Drawing, System.Windows.Forms
$A = [System.Windows.Automation.AutomationElement]; $T = [System.Windows.Automation.TreeScope]; $C = [System.Windows.Automation.Condition]
$exe = Get-ChildItem src/SuperSFTP/bin -Recurse -Filter SuperSFTP.exe | Select-Object -First 1
$dir = New-Item -ItemType Directory "$env:RUNNER_TEMP\ini"
$p = Start-Process $exe.FullName -ArgumentList "/ini=$dir" -PassThru
Start-Sleep 20
$mine = New-Object System.Windows.Automation.PropertyCondition($A::ProcessIdProperty, $p.Id)
function Shot($name) {
  $b = [System.Windows.Forms.SystemInformation]::VirtualScreen
  $i = New-Object System.Drawing.Bitmap $b.Width, $b.Height
  [System.Drawing.Graphics]::FromImage($i).CopyFromScreen(0, 0, 0, 0, $i.Size)
  $i.Save("$env:RUNNER_TEMP\$name.png")
  $json = @{ encoding = 'base64'; content = [Convert]::ToBase64String([IO.File]::ReadAllBytes("$env:RUNNER_TEMP\$name.png")) } | ConvertTo-Json
  [IO.File]::WriteAllText("$env:RUNNER_TEMP\b.json", $json)
  $sha = gh api "repos/$env:GITHUB_REPOSITORY/git/blobs" --input "$env:RUNNER_TEMP\b.json" --jq .sha
  "::notice::shot $name $sha"
}
Shot start
function All { $A::RootElement.FindAll($T::Children, $mine) | ForEach-Object { $_; $_.FindAll($T::Descendants, $C::TrueCondition) } }
function Find($name, $type) { All | Where-Object { $_.Current.Name -eq $name -and $_.Current.ControlType.ProgrammaticName -like "*$type" } | Select-Object -Last 1 }
function Open($name) {
  # The bar's own items come first; items of an open menu may have the same name.
  $item = All | Where-Object { $_.Current.Name -eq $name -and $_.Current.ControlType.ProgrammaticName -like '*MenuItem' } | Select-Object -First 1
  if (!$item) { "::notice::$name not found"; return }
  $r = $item.Current.BoundingRectangle; Click ($r.X + $r.Width / 2) ($r.Y + $r.Height / 2)
}
Add-Type 'using System.Runtime.InteropServices; public static class M { [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y); [DllImport("user32.dll")] public static extern void mouse_event(uint f, uint x, uint y, uint d, System.UIntPtr e); }'
function Click($x, $y) { [M]::SetCursorPos([int]$x, [int]$y) | Out-Null; Start-Sleep -Milliseconds 300; [M]::mouse_event(2, 0, 0, 0, [UIntPtr]::Zero); [M]::mouse_event(4, 0, 0, 0, [UIntPtr]::Zero); Start-Sleep 2 }
function State($name) { $e = Find $name 'MenuItem'; $t = $null; if ($e -and $e.TryGetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern, [ref]$t)) { "$($t.Current.ToggleState)" } else { 'none' } }
function Escape { [System.Windows.Forms.SendKeys]::SendWait('{ESC}'); Start-Sleep 1 }
$close = All | Where-Object { $_.Current.Name -eq 'Close' -and $_.Current.ControlType.ProgrammaticName -like '*Button' -and $_.Current.BoundingRectangle.Y -gt 300 } | Select-Object -First 1
$close.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke(); Start-Sleep 2
Open 'Files'; Escape; Escape
foreach ($way in 'Toggle', 'Invoke', 'Toggle') {
  if ((State 'Command Line') -eq 'none') { Open 'Options' }
  $before = State 'Command Line'; $err = ''
  try {
    $e = Find 'Command Line' 'MenuItem'
    if ($way -eq 'Toggle') { $e.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern).Toggle() } else { $e.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke() }
  } catch { $err = "$_" -replace '\s+', ' ' }
  Start-Sleep 2; $still = State 'Command Line'
  if ($still -eq 'none') { Open 'Options' }
  "::notice::${way}: $before -> $(State 'Command Line'), menu closed by it: $($still -eq 'none') $err"
}
Get-Content "$env:LOCALAPPDATA\SuperSFTP\errors.log" -ErrorAction Ignore | Select-Object -First 6 | ForEach-Object { "::notice::log $_" }
Stop-Process $p
