# Installs the built VSIX in the experimental instance of Visual Studio and exercises the
# extension the way a user would. Screenshots, logs and report.txt go to -Out.
# Meant for a throwaway machine (CI): it deletes the Chronos history of the current user.
param([Parameter(Mandatory)][string]$Out)

$ErrorActionPreference = 'Stop'
$here = $PSScriptRoot
$repo = Split-Path (Split-Path $here)
New-Item -ItemType Directory -Force $Out, "$Out\fixture" | Out-Null
Add-Type -AssemblyName System.Windows.Forms, System.Drawing
Add-Type -Path "$here\win.cs"

$script:failed = 0
$script:shot = 0

function Log($text) { Write-Host $text; Add-Content "$Out\report.txt" $text -Encoding UTF8 }

function Screenshot($name) {
    $script:shot++
    try {
        $b = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
        $bmp = New-Object System.Drawing.Bitmap $b.Width, $b.Height
        $g = [System.Drawing.Graphics]::FromImage($bmp)
        $g.CopyFromScreen($b.Location, [System.Drawing.Point]::Empty, $b.Size)
        $bmp.Save(("{0}\{1:00}-{2}.png" -f $Out, $script:shot, ($name -replace '[^\w]+', '-')))
        $g.Dispose(); $bmp.Dispose()
    } catch { Log "  (no screenshot: $_)" }
}

function Step($name, [scriptblock]$body) {
    Write-Host "---- $name"
    try {
        $detail = & $body
        Log "PASS  $name  $detail"
    } catch {
        $script:failed++
        Log "FAIL  $name  $_ (line $($_.InvocationInfo.ScriptLineNumber))"
        foreach ($d in [Win]::Dialogs($script:vs.Id)) {
            Log "      open dialog: $d"
        }
    }
    Screenshot $name
    # A dialog left open would block everything that follows.
    foreach ($d in [Win]::Dialogs($script:vs.Id)) {
        [Win]::PostMessage([IntPtr][long]($d.Split('|')[0]), 0x10, 0, 0) | Out-Null
        Start-Sleep 1
    }
}

function Assert($condition, $message) { if (-not $condition) { throw $message } }

# Visual Studio rejects COM calls while it is busy.
function Com([scriptblock]$body) {
    for ($i = 0; ; $i++) {
        try { return & $body }
        catch { if ($i -ge 60) { throw }; Start-Sleep -Milliseconds 500 }
    }
}

function Js($code) {
    Set-Content "$Out\eval.js" $code -Encoding UTF8
    $json = & node "$here\cdp.mjs" eval "$Out\eval.js"
    if ($LASTEXITCODE -ne 0) { throw "JavaScript failed: $code" }
    return $json | ConvertFrom-Json
}

function Panel {
    Js @'
(() => {
  const shown = id => getComputedStyle(document.getElementById(id)).display !== 'none';
  return {
    title: document.getElementById('viewTitle').innerText,
    rows: [...document.querySelectorAll('#historyList tr')].map(r => [...r.cells].map(c => c.textContent).join(' | ')),
    text: document.body.innerText,
    empty: shown('emptyState'), notice: shown('notice'), graph: shown('network'),
    commit: shown('commitModal'), explain: shown('explainModal'), branch: shown('branchModal'),
    injected: !!window.__pwned
  };
})()
'@
}

# Runs a panel check until it holds, since every view loads asynchronously.
function WaitPanel([scriptblock]$test, $what) {
    $p = $null
    for ($i = 0; $i -lt 30; $i++) {
        # The first reads can run before the page has loaded.
        try { $p = Panel } catch { if ($i -ge 29) { throw }; Start-Sleep -Milliseconds 700; continue }
        if (& $test $p) { return $p }
        Start-Sleep -Milliseconds 700
    }
    throw "$what. Panel: title='$($p.title)' rows=$($p.rows.Count) $($p.rows -join ' // ') text=$($p.text)"
}

function Command($id) {
    Com { $a = $null; $b = $null; $script:dte.Commands.Raise('{3a435889-4e0e-4340-985e-9e7f86414c27}', $id, [ref]$a, [ref]$b) } | Out-Null
}

# For commands that open a dialog before returning.
function CommandWithDialog($id) {
    Start-Process powershell -NoNewWindow -ArgumentList '-NoProfile', '-File', "`"$here\raise.ps1`"", $script:vs.Id, $id | Out-Null
}

function WaitDialog($pattern) {
    for ($i = 0; $i -lt 40; $i++) {
        foreach ($d in [Win]::Dialogs($script:vs.Id)) {
            if ($d -match $pattern) { return $d }
        }
        Start-Sleep -Milliseconds 500
    }
    throw "No dialog matching '$pattern' appeared"
}

# Button ids: 6 = Yes, 7 = No. Without one the dialog is just closed.
function Answer($pattern, $button) {
    $d = WaitDialog $pattern
    $h = [IntPtr][long]($d.Split('|')[0])
    Screenshot "dialog"
    if ($button) { [Win]::PostMessage($h, 0x111, $button, 0) | Out-Null } else { [Win]::PostMessage($h, 0x10, 0, 0) | Out-Null }
    Start-Sleep 1
    return $d.Substring($d.IndexOf('|') + 1)
}

function TypeInDialog($pattern, $text) {
    $d = WaitDialog $pattern
    [Win]::SetForegroundWindow([IntPtr][long]($d.Split('|')[0])) | Out-Null
    Start-Sleep 2
    [System.Windows.Forms.SendKeys]::SendWait($text + '{ENTER}')
    Start-Sleep 2
}

function Open($path) {
    Com { $script:dte.ItemOperations.OpenFile($path).Activate() } | Out-Null
    Start-Sleep 1
}

function EditAndSave($path, $line) {
    Open $path
    Com { $s = $script:dte.ActiveDocument.Selection; $s.EndOfDocument(); $s.Insert("$line`r`n") } | Out-Null
    Com { $script:dte.ActiveDocument.Save() } | Out-Null
    Start-Sleep 3
}

function Snapshots {
    $index = Get-ChildItem "$env:LOCALAPPDATA\.chronos-history" -Recurse -Filter index.json -ErrorAction SilentlyContinue
    foreach ($f in $index) { (Get-Content $f.FullName -Raw -Encoding UTF8 | ConvertFrom-Json).snapshots }
}

function SnapshotText($snapshot) {
    $f = Get-ChildItem "$env:LOCALAPPDATA\.chronos-history" -Recurse -Filter $snapshot.storagePath | Select-Object -First 1
    Get-Content $f.FullName -Raw -Encoding UTF8
}

function ClickRow($pattern) {
    $clicked = Js "(() => { const r = [...document.querySelectorAll('#historyList tr')].find(r => $pattern); if (!r) return false; r.click(); return true; })()"
    Assert $clicked "no row matches $pattern"
    Start-Sleep 3
}

function Press($label) {
    # Clicked a moment later, so this call is not left waiting behind a dialog the click opens.
    Js "(() => { const b = [...document.querySelectorAll('button')].find(b => b.textContent.trim() === '$label'); setTimeout(() => b.click(), 500); return true; })()" | Out-Null
    Start-Sleep 1
}

# --- fixture: a small project inside a git repository -----------------------------------
$proj = "$Out\fixture\Smoke"
New-Item -ItemType Directory -Force $proj | Out-Null
$utf8 = New-Object System.Text.UTF8Encoding $false
function Write-Utf8($path, $text) { [System.IO.File]::WriteAllText($path, $text, $utf8) }
Write-Utf8 "$proj\Smoke.csproj" '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup></Project>'
$calc = "$proj\Calc.cs"
$other = "$proj\Other.cs"
Write-Utf8 $calc "public class Calc`r`n{`r`n    public int Add(int a, int b) => a + b;`r`n}`r`n"
Write-Utf8 $other "public class Other`r`n{`r`n}`r`n"
Write-Utf8 "$proj\.gitignore" "bin/`r`nobj/`r`n.vs/`r`n"
$author = "Jos$([char]0xE9) Concei$([char]0xE7)$([char]0xE3)o"
$message = "a$([char]0xE7)$([char]0xE3)o inicial <img src=x onerror=window.__pwned=1>"
Write-Utf8 "$Out\msg.txt" $message
Push-Location $proj
$ErrorActionPreference = 'Continue'
git init -q -b main 2>&1 | Out-Null
git config user.name $author
git config user.email smoke@example.invalid
git add -A 2>&1 | Out-Null
git commit -q -F "$Out\msg.txt" 2>&1 | Out-Null
git branch base
Write-Utf8 $calc "public class Calc`r`n{`r`n    public int Add(int a, int b) => a + b;`r`n    public int Sub(int a, int b) => a - b;`r`n}`r`n"
git commit -q -am "add Sub" 2>&1 | Out-Null
$ErrorActionPreference = 'Stop'
Pop-Location

# --- install and start Visual Studio ----------------------------------------------------
$vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
$instance = & $vswhere -latest -format json | ConvertFrom-Json | Select-Object -First 1
$ide = Join-Path $instance.installationPath 'Common7\IDE'
Log "Visual Studio $($instance.displayName) $($instance.installationVersion)"

$vsix = Get-ChildItem "$repo\bin\Release\*.vsix" | Select-Object -First 1
$install = Start-Process "$ide\VSIXInstaller.exe" -ArgumentList '/quiet', '/rootSuffix:Exp', "/instanceIds:$($instance.instanceId)", "/logFile:vsix-install.log", "`"$($vsix.FullName)`"" -Wait -PassThru
Copy-Item "$env:TEMP\vsix-install.log" $Out -ErrorAction SilentlyContinue
Log "VSIXInstaller exit code $($install.ExitCode)"
if ($install.ExitCode -ne 0) { throw 'The VSIX could not be installed' }
Start-Process "$ide\devenv.exe" -ArgumentList '/rootsuffix', 'Exp', '/updateconfiguration' -Wait

Remove-Item "$env:LOCALAPPDATA\.chronos-history" -Recurse -Force -ErrorAction SilentlyContinue
$script:vs = Start-Process "$ide\devenv.exe" -ArgumentList '/rootsuffix', 'Exp', '/nosplash', '/log', "`"$Out\ActivityLog.xml`"", "`"$proj\Smoke.csproj`"" -PassThru

for ($i = 0; $i -lt 180 -and -not $script:dte; $i++) { Start-Sleep 2; $script:dte = [Win]::Dte($script:vs.Id) }
if (-not $script:dte) { Screenshot 'no-dte'; throw 'Visual Studio did not register its automation object' }
for ($i = 0; $i -lt 90; $i++) { if ((Com { $script:dte.Solution.Projects.Count }) -gt 0) { break }; Start-Sleep 2 }
try { Com { $script:dte.MainWindow.WindowState = 2 } | Out-Null } catch { Log "  (could not maximise: $_)" }
Start-Sleep 30
Screenshot 'started'

try {
    Step 'saving records a snapshot (no command used yet)' {
        EditAndSave $calc '// first save'
        EditAndSave $calc '// second save'
        EditAndSave $other '// other file'
        $all = @(Snapshots)
        Assert ($all.Count -ge 3) "expected 3 snapshots, found $($all.Count): $($all | ConvertTo-Json -Compress)"
        ($all | ForEach-Object { "$($_.eventType):$($_.filePath)" }) -join ', '
    }

    Step 'saving without changes is not recorded' {
        $before = @(Snapshots).Count
        Open $calc
        Com { $script:dte.ActiveDocument.Save() } | Out-Null
        Start-Sleep 3
        Assert (@(Snapshots).Count -eq $before) "count went from $before to $(@(Snapshots).Count)"
    }

    Step 'local history view' {
        Open $calc
        Command 0x100
        $p = WaitPanel { param($p) $p.title -like 'Local History: Calc.cs*' -and $p.rows.Count -ge 2 } 'local history not listed'
        Assert (Js "(() => { const t = document.getElementById('viewTitle'); return t.scrollWidth <= t.clientWidth; })()") 'the view title is cut off'
        "$($p.rows.Count) rows"
    }

    Step 'libgit2 native library loaded' {
        Command 0x102
        $p = WaitPanel { param($p) $p.title -like 'Git History*' -and $p.rows.Count -ge 2 } 'git history not listed'
        $script:vs.Refresh()
        $git = @($script:vs.Modules | Where-Object ModuleName -like 'git2-*' | ForEach-Object FileName)
        Assert ($git.Count -gt 0) 'git2 dll not loaded in devenv'
        $git -join ', '
    }

    Step 'git history: accents kept, HTML shown as text' {
        $p = Panel
        $joined = $p.rows -join "`n"
        Assert ($joined.Contains($message)) "commit message not shown verbatim: $joined"
        Assert (-not $p.injected) 'HTML from the commit message was executed'
        $joined
    }

    Step 'selecting a row opens a diff preview, Refresh keeps the same file' {
        Open $calc
        Command 0x100
        WaitPanel { param($p) $p.title -like 'Local History: Calc.cs*' } 'local history' | Out-Null
        ClickRow "r.cells[1].textContent === 'save'"
        $caption = Com { $script:dte.ActiveWindow.Caption }
        $doc = Com { $script:dte.ActiveDocument.FullName }
        Screenshot 'preview'
        Press 'Refresh'
        Start-Sleep 3
        $p = Panel
        Assert ($p.title -like 'Local History: Calc.cs*') "after Refresh the title is '$($p.title)' (active window '$caption', document '$doc')"
        "active window '$caption', document '$doc'"
    }

    Step 'pin and unpin' {
        Open $calc
        Command 0x100
        WaitPanel { param($p) $p.title -like 'Local History: Calc.cs*' } 'local history' | Out-Null
        ClickRow "r.cells[1].textContent === 'save'"
        Press 'Pin'
        Start-Sleep 4
        Assert (@(Snapshots | Where-Object pinned).Count -eq 1) 'nothing was pinned in index.json'
        Press 'Unpin'
        Start-Sleep 4
        Assert (@(Snapshots | Where-Object pinned).Count -eq 0) 'still pinned'
    }

    Step 'restore a snapshot' {
        Open $calc
        Command 0x100
        $p = WaitPanel { param($p) $p.title -like 'Local History: Calc.cs*' } 'local history'
        # The oldest local save: it has the first added line but not the second.
        $old = @(Snapshots | Where-Object { $_.filePath -like '*Calc.cs' -and $_.eventType -eq 'save' } | Sort-Object timestamp)[0]
        Assert ((SnapshotText $old) -notmatch 'second save') 'unexpected oldest snapshot'
        Js "(() => { const rows = document.querySelectorAll('#historyList tr'); rows[rows.length - 1].click(); return true; })()" | Out-Null
        Start-Sleep 3
        Press 'Restore'
        $q = Answer 'Replace the contents' 6
        Start-Sleep 3
        Open $calc
        $text = Com { $d = $script:dte.ActiveDocument.Object('TextDocument'); $d.StartPoint.CreateEditPoint().GetText($d.EndPoint) }
        Assert ($text -match 'first save' -and $text -notmatch 'second save') "editor text after restore: $text"
        Com { $script:dte.ActiveDocument.Save() } | Out-Null
        Start-Sleep 3
    }

    Step 'history of a selection' {
        Open $calc
        Com { $s = $script:dte.ActiveDocument.Selection; $s.GotoLine(3); $s.SelectLine() } | Out-Null
        Command 0x101
        $p = WaitPanel { param($p) $p.title -eq 'Selection History: Calc.cs (Line 3)' } 'selection history'
        "$($p.title): $($p.rows.Count) rows"
    }

    Step 'git history of a selection' {
        Open $calc
        Com { $s = $script:dte.ActiveDocument.Selection; $s.GotoLine(3); $s.SelectLine() } | Out-Null
        Command 0x103
        $p = WaitPanel { param($p) $p.title -like 'Git Selection History*' -and $p.rows.Count -ge 1 } 'git selection history'
        "$($p.title): $($p.rows.Count) rows"
    }

    Step 'git history of a selection below unsaved lines' {
        Open $calc
        Com { $s = $script:dte.ActiveDocument.Selection; $s.StartOfDocument(); $s.Insert("// unsaved 1`r`n// unsaved 2`r`n") } | Out-Null
        Com { $s = $script:dte.ActiveDocument.Selection; $s.GotoLine(5); $s.SelectLine() } | Out-Null
        Command 0x103
        $p = WaitPanel { param($p) $p.title -like 'Git Selection History*(Line 5)' -and $p.rows.Count -ge 1 } 'git selection history'
        Assert ($p.rows.Count -eq 1 -and "$($p.rows)".Contains($message)) "expected only the commit that wrote Add: $($p.rows -join ' // ')"
        Open $calc
        Com { $s = $script:dte.ActiveDocument.Selection; $s.MoveToLineAndOffset(1, 1); $s.MoveToLineAndOffset(3, 1, $true); $s.Delete() } | Out-Null
    }

    Step 'restoring a selection leaves the other lines alone' {
        Open $calc
        Com { $s = $script:dte.ActiveDocument.Selection; $s.GotoLine(3); $s.SelectLine(); $s.Delete(); $s.Insert("    public int Add(int a, int b) => b + a;`r`n") } | Out-Null
        Com { $script:dte.ActiveDocument.Save() } | Out-Null
        Start-Sleep 3
        EditAndSave $calc '// after the edit'
        Com { $s = $script:dte.ActiveDocument.Selection; $s.GotoLine(3); $s.SelectLine() } | Out-Null
        Command 0x101
        WaitPanel { param($p) $p.title -eq 'Selection History: Calc.cs (Line 3)' -and $p.rows.Count -ge 2 } 'selection history' | Out-Null
        Remove-Item "$env:TEMP\Chronos_LB_*" -ErrorAction SilentlyContinue
        Js "(() => { const rows = document.querySelectorAll('#historyList tr'); rows[rows.length - 1].click(); return true; })()" | Out-Null
        Start-Sleep 3
        $left = Get-ChildItem "$env:TEMP\Chronos_LB_*" | Select-Object -First 1
        Assert ($left -and (Get-Content $left.FullName -Raw).Trim() -eq 'public int Add(int a, int b) => a + b;') 'the diff does not show just the selected line'
        Press 'Refresh'
        WaitPanel { param($p) $p.title -eq 'Selection History: Calc.cs (Line 3)' } 'Refresh lost the selection' | Out-Null
        Press 'Restore'
        Answer 'Replace line 3' 6 | Out-Null
        Start-Sleep 3
        Open $calc
        $text = Com { $d = $script:dte.ActiveDocument.Object('TextDocument'); $d.StartPoint.CreateEditPoint().GetText($d.EndPoint) }
        Assert ($text -match 'a \+ b' -and $text -notmatch 'b \+ a' -and $text -match 'after the edit') "editor text after restore: $text"
        Com { $script:dte.ActiveDocument.Save() } | Out-Null
        Start-Sleep 3
    }

    Step 'project history' {
        Open $calc
        Command 0x104
        $p = WaitPanel { param($p) $p.title -like 'Project History*' -and ($p.rows -match 'Calc.cs') -and ($p.rows -match 'Other.cs') } 'project history'
        "$($p.rows.Count) rows"
    }

    Step 'recent changes' {
        Command 0x106
        $p = WaitPanel { param($p) $p.title -like 'Recent Changes*' -and $p.rows.Count -ge 3 } 'recent changes'
        "$($p.rows.Count) rows"
    }

    Step 'history graph' {
        Command 0x105
        $p = WaitPanel { param($p) $p.graph } 'graph not shown'
        Start-Sleep 4
        Assert (Js "!!document.querySelector('#network canvas')") 'no canvas drawn'
    }

    Step 'put label' {
        Open $calc
        Command 0x100
        WaitPanel { param($p) $p.title -like 'Local History: Calc.cs*' } 'local history' | Out-Null
        $listener = Start-Process node -ArgumentList "`"$here\cdp.mjs`"", 'prompt', 'SmokeLabel' -PassThru -NoNewWindow -RedirectStandardError "$Out\prompt.err" -RedirectStandardOutput "$Out\prompt.out"
        Start-Sleep 3
        Command 0x108
        $p = WaitPanel { param($p) $p.rows -match 'SmokeLabel' } 'label not listed'
        Assert (@(Snapshots | Where-Object label -eq 'SmokeLabel').Count -eq 1) 'label not stored'
    }

    Step 'deleted files and recovery' {
        $gone = "$proj\Gone.cs"
        Write-Utf8 $gone "class Gone { }`r`n"
        EditAndSave $gone '// keep me'
        Com { $script:dte.ActiveDocument.Close(2) } | Out-Null
        Remove-Item $gone
        Open $calc
        Command 0x113
        WaitPanel { param($p) $p.title -like 'Deleted Files*' -and ($p.rows -match 'Gone.cs') } 'deleted file not listed' | Out-Null
        ClickRow "r.textContent.includes('Gone.cs')"
        Press 'Restore'
        Answer 'no longer exists' 6 | Out-Null
        Start-Sleep 3
        Assert ((Test-Path $gone) -and ((Get-Content $gone -Raw) -match 'keep me')) 'file not recreated'
    }

    Step 'restore project' {
        Open $calc
        Command 0x104
        WaitPanel { param($p) $p.title -like 'Project History*' } 'project history' | Out-Null
        ClickRow "r.textContent.includes('Other.cs')"
        $when = Get-Content $calc -Raw
        EditAndSave $calc '// after the restore point'
        Command 0x104
        WaitPanel { param($p) $p.title -like 'Project History*' } 'project history' | Out-Null
        ClickRow "r.textContent.includes('Other.cs')"
        Press 'Restore Project'
        $q = Answer 'Restore the project to' 6
        $done = Answer 'Restored \d+ file' $null
        Assert ((Get-Content $calc -Raw) -notmatch 'after the restore point') "Calc.cs was not rolled back"
        Assert (@(Snapshots | Where-Object label -like 'Before restoring*').Count -ge 1) 'no backup snapshot'
        "$done"
    }

    Step 'compare with branch' {
        Open $calc
        Remove-Item "$env:TEMP\Chronos_base_*" -ErrorAction SilentlyContinue
        Command 0x112
        WaitPanel { param($p) $p.branch } 'branch list not shown' | Out-Null
        Js "(() => { [...document.querySelectorAll('.branch-item')].find(b => b.textContent === 'base').click(); return true; })()" | Out-Null
        Start-Sleep 5
        # Window captions come back empty from Visual Studio 2026, so look at what was compared.
        $left = Get-ChildItem "$env:TEMP\Chronos_base_*" | Select-Object -First 1
        Assert $left 'the branch version was never written for the diff'
        Assert ((Get-Content $left.FullName -Raw) -notmatch 'Sub') 'the left side is not the version of the base branch'
        "compared with $($left.Name)"
    }

    Step 'heatmap on and off' {
        Open $calc
        CommandWithDialog 0x107
        Answer 'Heatmap: Enabled' $null | Out-Null
        Open $calc
        Start-Sleep 5
        Screenshot 'heatmap-editor'
        CommandWithDialog 0x107
        Answer 'Heatmap: Disabled' $null | Out-Null
    }

    Step 'commit message without API key asks to configure it' {
        Open $calc
        CommandWithDialog 0x109
        Answer 'configure your Gemini API Key' $null
    }

    Step 'explain without API key asks to configure it' {
        Open $calc
        Command 0x100
        WaitPanel { param($p) $p.title -like 'Local History: Calc.cs*' } 'local history' | Out-Null
        ClickRow "r.cells[1].textContent === 'save'"
        Press 'Explain'
        Answer 'configure your Gemini API Key' $null
    }

    Step 'export history' {
        CommandWithDialog 0x110
        TypeInDialog 'Save As' "$Out\export.zip"
        Answer 'exported successfully' $null | Out-Null
        Assert (Test-Path "$Out\export.zip") 'no zip written'
        "$((Get-Item "$Out\export.zip").Length) bytes"
    }

    Step 'import history' {
        $before = @(Snapshots).Count
        Remove-Item "$env:LOCALAPPDATA\.chronos-history" -Recurse -Force
        CommandWithDialog 0x111
        TypeInDialog '\|Open\|' "$Out\export.zip"
        $text = Answer 'Imported \d+ snapshot' $null
        Assert (@(Snapshots).Count -eq $before) "had $before snapshots, now $(@(Snapshots).Count) - $text"
        $text
    }
}
finally {
    Screenshot 'end'
    Copy-Item "$env:LOCALAPPDATA\.chronos-history" "$Out\store" -Recurse -ErrorAction SilentlyContinue
    if (Test-Path "$Out\ActivityLog.xml") {
        $errors = Select-String -Path "$Out\ActivityLog.xml" -Pattern 'Chronos' -Context 0, 3 | Select-Object -First 30
        Log "--- activity log lines mentioning Chronos ---"
        $errors | ForEach-Object { Log "$_" }
    }
    Stop-Process -Id $script:vs.Id -Force -ErrorAction SilentlyContinue
}

Log "$script:failed step(s) failed"
if ($script:failed) { exit 1 }
