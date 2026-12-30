param([string]$Exe = "D:\0.SINAMICS_KEY\SINAMICS_KEYGEN_WPF\bin\Release\net8.0-windows\SINAMICS_KEYGEN.exe")
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
$AE = [System.Windows.Automation.AutomationElement]; $TS = [System.Windows.Automation.TreeScope]
Get-Process SINAMICS_KEYGEN -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 400
$proc = Start-Process -FilePath $Exe -PassThru
$win = $null
for ($i=0; $i -lt 60; $i++) { Start-Sleep -Milliseconds 300; $proc.Refresh(); if ($proc.MainWindowHandle -ne 0) { $win = $AE::FromHandle($proc.MainWindowHandle); if ($win) { break } } }
Start-Sleep -Milliseconds 700
function Find-ById($id) { $c = New-Object System.Windows.Automation.PropertyCondition($AE::AutomationIdProperty, $id); return $win.FindFirst($TS::Descendants, $c) }
function Get-Text($id) { $e = Find-ById $id; if (-not $e) { return "<nf:$id>" }; $p=$null; try { if ($e.TryGetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern,[ref]$p)) { return $p.Current.Value } } catch {}; return $e.Current.Name }
function Set-Text($id,$v) { $e=Find-ById $id; if(-not $e){ Write-Output "missing $id"; return }; $p=$null; if ($e.TryGetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern,[ref]$p)) { $p.SetValue($v) } else { Write-Output "no VP $id" } }
function Set-Toggle($id,$on) { $e=Find-ById $id; if(-not $e){ Write-Output "missing $id"; return }; $p=$null; if ($e.TryGetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern,[ref]$p)) { $want = if($on){[System.Windows.Automation.ToggleState]::On}else{[System.Windows.Automation.ToggleState]::Off}; if($p.Current.ToggleState -ne $want){$p.Toggle()} } else { Write-Output "no TP $id" } }
function Select-Tab($id) { $e=Find-ById $id; $p=$null; if($e.TryGetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern,[ref]$p)){$p.Select()} }
Select-Tab 'tabSimotion'
Set-Text 'txtSimSerial' '000060176609FC00001F'
Start-Sleep -Milliseconds 300
"default M44 = " + (Get-Text 'txtSimPin')
foreach($id in 'chkSim_TControl','chkSim_MIIF','chkSim_ITGroup','chkSim_ITDiag','chkSim_ITOpc','chkSim_CraneBasic','chkSim_CraneSway','chkSim_HighOutput','chkSim_Vibx','chkSim_Oacamgen','chkSim_S44') { Set-Toggle $id $true }
Set-Text 'chkSim_TControl_Count' '20'
Start-Sleep -Milliseconds 600
"FULL PIN = " + (Get-Text 'txtSimPin')
"DETAILS = " + ((Get-Text 'txtSimDetails') -replace "`r?`n",' | ')
Get-Process SINAMICS_KEYGEN -ErrorAction SilentlyContinue | Stop-Process -Force
