# Raises a command from its own process: the call only returns once any dialog the
# command opens has been closed, and the test has to be free to close it.
param([int]$VsPid, [int]$Id)
Add-Type -Path "$PSScriptRoot\win.cs"
$dte = [Win]::Dte($VsPid)
$a = $null; $b = $null
$dte.Commands.Raise('{3a435889-4e0e-4340-985e-9e7f86414c27}', $Id, [ref]$a, [ref]$b)
