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
foreach ($menu in 'Options', 'Tabs', 'Commands') {
  $item = All | Where-Object { $_.Current.Name -eq $menu -and $_.Current.ControlType.ProgrammaticName -like '*MenuItem' } | Select-Object -First 1
  if (!$item) { "::notice::$menu not found"; continue }
  $pat = $null
  if ($item.TryGetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern, [ref]$pat)) { $pat.Expand() } else { $item.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke() }
  Start-Sleep 2
  Shot $menu
  $out = foreach ($e in All) { if ($e.Current.ControlType.ProgrammaticName -like '*MenuItem' -and $e.Current.Name -in 'Tabs', 'Command Line', 'Status Bar', 'Synchronize Browsing', 'Default to Remote Tab') { $t = $null; $has = $e.TryGetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern, [ref]$t); "$($e.Current.Name)=$(if ($has) { $t.Current.ToggleState } else { 'no toggle' })" } }
  "::notice::$menu states: $($out -join ', ')"
  if ($menu -eq 'Options') {
    # Turning an item on through its toggle must change its state.
    $e = All | Where-Object { $_.Current.Name -eq 'Command Line' -and $_.Current.ControlType.ProgrammaticName -like '*MenuItem' } | Select-Object -First 1
    $e.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern).Toggle(); Start-Sleep 2
    [System.Windows.Forms.SendKeys]::SendWait('{ESC}'); Start-Sleep 1
    $pat.Expand(); Start-Sleep 2
    Shot OptionsAfter
  }
  [System.Windows.Forms.SendKeys]::SendWait('{ESC}'); Start-Sleep 1
}
Stop-Process $p
