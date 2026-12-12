# panel.ps1 - central service panel for the Discord voice bot stack.
# Reads services.json next to this script: one row per service with
# status + start/stop buttons, plus a live log tab per service.
#
# Start:       .\panel.ps1   (or right-click -> Run with PowerShell)
# EXE build:   Install-Module ps2exe -Scope CurrentUser
#              Invoke-ps2exe .\panel.ps1 .\VoiceBotPanel.exe -noConsole
#
# Closing the panel STOPS all services (it asks first).

$ErrorActionPreference = 'SilentlyContinue'

Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing

# Dark title bar (DWM immersive dark mode)
Add-Type -Namespace Dwm -Name Native -MemberDefinition @'
[DllImport("dwmapi.dll", PreserveSig = true)]
public static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int val, int size);
'@

function Enable-DarkTitleBar($window) {
    $on = 1
    $null = [Dwm.Native]::DwmSetWindowAttribute($window.Handle, 19, [ref]$on, 4)
    $null = [Dwm.Native]::DwmSetWindowAttribute($window.Handle, 20, [ref]$on, 4)
}

# Script location: $PSScriptRoot is empty inside a ps2exe build
$Script:PanelDir = $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($Script:PanelDir)) {
    $exePath = [System.Diagnostics.Process]::GetCurrentProcess().MainModule.FileName
    $Script:PanelDir = [System.IO.Path]::GetDirectoryName($exePath)
}

$Script:LogDir       = Join-Path $Script:PanelDir "logs"
$Script:ServicesFile = Join-Path $Script:PanelDir "services.json"

if (-not (Test-Path -LiteralPath $Script:LogDir)) {
    New-Item -ItemType Directory -Path $Script:LogDir | Out-Null
}

if (-not (Test-Path -LiteralPath $Script:ServicesFile)) {
    [System.Windows.Forms.MessageBox]::Show(
        "services.json not found here:`n$Script:ServicesFile",
        "VoiceBot Panel",
        [System.Windows.Forms.MessageBoxButtons]::OK,
        [System.Windows.Forms.MessageBoxIcon]::Error) | Out-Null
    exit 1
}

# PS 5.1: ConvertFrom-Json returns a JSON array as ONE object - unwrap.
$Script:Services = Get-Content -LiteralPath $Script:ServicesFile -Raw |
    ConvertFrom-Json
if (-not ($Script:Services -is [System.Array])) {
    $Script:Services = @($Script:Services)
}

if ($Script:Services.Count -lt 1) {
    [System.Windows.Forms.MessageBox]::Show(
        "services.json loaded but contains no services.",
        "VoiceBot Panel",
        [System.Windows.Forms.MessageBoxButtons]::OK,
        [System.Windows.Forms.MessageBoxIcon]::Error) | Out-Null
    exit 1
}

Write-Host "Loaded $($Script:Services.Count) service(s): " `
    "$(($Script:Services | ForEach-Object { $_.name }) -join ', ')"

# ============ Theme ============
$Script:Theme = @{
    Bg        = [System.Drawing.Color]::FromArgb(30, 30, 32)
    BgLight   = [System.Drawing.Color]::FromArgb(45, 45, 48)
    BgHover   = [System.Drawing.Color]::FromArgb(60, 60, 65)
    Border    = [System.Drawing.Color]::FromArgb(80, 80, 84)
    Text      = [System.Drawing.Color]::FromArgb(230, 230, 230)
    TextDim   = [System.Drawing.Color]::FromArgb(170, 170, 170)
    LogBg     = [System.Drawing.Color]::FromArgb(20, 20, 22)
    LogText   = [System.Drawing.Color]::FromArgb(210, 210, 210)
    Green     = [System.Drawing.Color]::FromArgb(46, 204, 113)
    Amber     = [System.Drawing.Color]::FromArgb(241, 196, 15)
    Red       = [System.Drawing.Color]::FromArgb(192, 57, 43)
    RedDim    = [System.Drawing.Color]::FromArgb(110, 40, 40)
    StartBg   = [System.Drawing.Color]::FromArgb(32, 78, 52)
    StartHi   = [System.Drawing.Color]::FromArgb(28, 110, 70)
    StopBg    = [System.Drawing.Color]::FromArgb(92, 42, 42)
    StopHi    = [System.Drawing.Color]::FromArgb(150, 45, 45)
}

# ============ Runtime state per service ============
foreach ($svc in $Script:Services) {
    $svcName = [string]$svc.name
    $logName = $svcName -replace '[^\w\-]', '_'
    $svc | Add-Member NoteProperty LogFile    (Join-Path $Script:LogDir "$logName.log") -Force
    $svc | Add-Member NoteProperty ErrFile    (Join-Path $Script:LogDir "$logName.err.log") -Force
    $svc | Add-Member NoteProperty TailFile   (Join-Path $Script:LogDir "$logName.tail.log") -Force
    $svc | Add-Member NoteProperty Process    $null -Force
    $svc | Add-Member NoteProperty Tailer     $null -Force
    $svc | Add-Member NoteProperty LastPos    @{ log = 0; err = 0; tail = 0 } -Force
    $svc | Add-Member NoteProperty LogBox     $null -Force
    $svc | Add-Member NoteProperty Led        $null -Force
    $svc | Add-Member NoteProperty StateLabel $null -Force
    if (-not $svc.spamFilter) { $svc | Add-Member NoteProperty spamFilter @() -Force }
    if (-not $svc.healthUrl)  { $svc | Add-Member NoteProperty healthUrl $null -Force }
}

# Start with EMPTY log boxes: seek each file's read position to its
# current END so the panel only shows lines written AFTER this start.
# Old content stays in the log FILES on disk for real debugging.
foreach ($svc in $Script:Services) {
    foreach ($pair in @(
        @{ k = 'log';  f = $svc.LogFile  },
        @{ k = 'err';  f = $svc.ErrFile  },
        @{ k = 'tail'; f = $svc.TailFile }
    )) {
        if ($pair.f -and (Test-Path -LiteralPath $pair.f)) {
            $svc.LastPos[$pair.k] = (Get-Item -LiteralPath $pair.f).Length
        }
        else {
            $svc.LastPos[$pair.k] = 0
        }
    }
}

# ============ Helpers ============

function Test-Http([string]$url) {
    try {
        $req = [System.Net.HttpWebRequest]::Create($url)
        $req.Timeout = 400
        $req.AllowAutoRedirect = $false
        $null = $req.GetResponse()
        return $true
    } catch { return $false }
}

function Test-DockerRunning([string]$container) {
    try {
        $out = & docker.exe ps --filter "name=^$container$" --format "{{.Names}}" 2>$null
        return (@($out) -contains $container)
    } catch { return $false }
}

function Start-ServiceItem($svc) {
    if ([string]$svc.type -eq "docker") {
        if (-not (Test-DockerRunning $svc.dockerContainer)) {
            & docker.exe start $svc.dockerContainer 2>&1 | Out-Null
        }
        if ((Test-DockerRunning $svc.dockerContainer) -and
            (-not $svc.Tailer -or $svc.Tailer.HasExited)) {
            # the redirect truncates the tail file -> reset the read position
            $svc.LastPos['tail'] = 0
            $svc.Tailer = Start-Process -FilePath docker.exe `
                -ArgumentList @("logs", "-f", $svc.dockerContainer) `
                -RedirectStandardOutput $svc.TailFile `
                -WindowStyle Hidden -PassThru
        }
    }
    else {
        if ($svc.Process -and -not $svc.Process.HasExited) { return }
        if (Test-Path -LiteralPath $svc.LogFile) { Remove-Item -LiteralPath $svc.LogFile -ErrorAction SilentlyContinue }
        if (Test-Path -LiteralPath $svc.ErrFile) { Remove-Item -LiteralPath $svc.ErrFile -ErrorAction SilentlyContinue }
        $svc.LastPos = @{ log = 0; err = 0; tail = 0 }
        $svc.Process = Start-Process -FilePath $svc.command `
            -ArgumentList $svc.arguments `
            -WorkingDirectory $svc.workingDir `
            -RedirectStandardOutput $svc.LogFile `
            -RedirectStandardError  $svc.ErrFile `
            -WindowStyle Hidden -PassThru
    }
}

function Stop-ServiceItem($svc) {
    if ([string]$svc.type -eq "docker") {
        & docker.exe stop $svc.dockerContainer 2>&1 | Out-Null
        if ($svc.Tailer) {
            & taskkill /t /f /PID $svc.Tailer.Id 2>&1 | Out-Null
            $svc.Tailer = $null
        }
    }
    else {
        if ($svc.Process) {
            # /T kills the whole process tree (dotnet -> child bot, python -> flask)
            & taskkill /t /f /PID $svc.Process.Id 2>&1 | Out-Null
            $svc.Process = $null
        }
    }
}

function Get-ServiceState($svc) {
    if ($svc.healthUrl) {
        if (Test-Http $svc.healthUrl) { return "green" }
    }
    if ([string]$svc.type -eq "docker") {
        if (Test-DockerRunning $svc.dockerContainer) { return "amber" }
        return "red"
    }
    if ($svc.Process -and -not $svc.Process.HasExited) { return "amber" }
    return "red"
}

function Read-NewText($file, $stateKey, $svc) {
    try {
        if (-not $file) { return "" }
        if (-not (Test-Path -LiteralPath $file)) { return "" }
        $len = (Get-Item -LiteralPath $file).Length
        $pos = $svc.LastPos[$stateKey]
        if ($len -le $pos) { return "" }
        $fs = [System.IO.File]::Open($file, 'Open', 'Read', 'ReadWrite')
        try {
            $fs.Seek($pos, 'Begin') | Out-Null
            $sr = New-Object System.IO.StreamReader($fs)
            try {
                $text = $sr.ReadToEnd()
                $svc.LastPos[$stateKey] = $len
                return $text
            } finally { $sr.Dispose() }
        } finally { $fs.Dispose() }
    } catch { return "" }
}

# Append log text with per-line colors (red=error, yellow=warn, green=ok)
function Append-Filtered($svc, [string]$text) {
    if (-not $text) { return }
    $tb = $svc.LogBox
    if (-not $tb) { return }

    if ($Script:HideSpam.Checked -and $svc.spamFilter.Count -gt 0) {
        $lines = $text -split "`r?`n"
        $keep = foreach ($line in $lines) {
            $bad = $false
            foreach ($p in $svc.spamFilter) {
                if ($line -match [string]$p) { $bad = $true; break }
            }
            if (-not $bad) { $line }
        }
    } else {
        $keep = $text -split "`r?`n"
    }
    if (-not $keep) { return }

    if ($tb.TextLength -gt 400000) {
        $tb.Text = $tb.Text.Substring($tb.TextLength - 300000)
    }

    foreach ($line in $keep) {
        if ($line -match '(?i)(FAILED|ERROR|Exception|Traceback|\s500\s|Critical)') {
            $color = $Script:Theme.Red
        }
        elseif ($line -match '(?i)(WARNING|WARN\b|Sticky)') {
            $color = $Script:Theme.Amber
        }
        elseif ($line -match '(?i)(\bok\b|ready|\s200\s|online)') {
            $color = $Script:Theme.Green
        }
        else {
            $color = $Script:Theme.LogText
        }
        $tb.SelectionStart  = $tb.TextLength
        $tb.SelectionLength = 0
        $tb.SelectionColor  = $color
        $tb.AppendText($line + "`n")
    }
    $tb.SelectionStart  = $tb.TextLength
    $tb.SelectionLength = 0
    $tb.ScrollToCaret()
}

function New-StyledButton([string]$text, $bg, $fg) {
    $b = New-Object System.Windows.Forms.Button
    $b.Text = $text
    $b.FlatStyle = [System.Windows.Forms.FlatStyle]::Flat
    $b.BackColor = $bg
    $b.ForeColor = $fg
    $b.FlatAppearance.BorderColor       = $Script:Theme.Border
    $b.FlatAppearance.MouseOverBackColor = $Script:Theme.BgHover
    $b.FlatAppearance.MouseDownBackColor = $bg
    $b.Cursor = [System.Windows.Forms.Cursors]::Hand
    return $b
}

# ============ Build the UI ============
$form = New-Object System.Windows.Forms.Form
$Script:Form = $form
$form.Text = "VoiceBot Control Panel"
$form.Size = New-Object System.Drawing.Size(980, 680)
$form.MinimumSize = New-Object System.Drawing.Size(760, 480)
$form.StartPosition = "CenterScreen"
$form.BackColor = $Script:Theme.Bg
$form.ForeColor = $Script:Theme.Text
$form.Font = New-Object System.Drawing.Font("Segoe UI", 9.75)

Enable-DarkTitleBar $form

# window icon: panel.ico if present, otherwise a drawn fallback
$iconPath = Join-Path $Script:PanelDir "panel.ico"
if (Test-Path -LiteralPath $iconPath) {
    $form.Icon = New-Object System.Drawing.Icon($iconPath)
} else {
    $bmp = New-Object System.Drawing.Bitmap(32, 32)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.Clear([System.Drawing.Color]::FromArgb(30, 30, 32))
    $g.FillEllipse(
        (New-Object System.Drawing.SolidBrush($Script:Theme.Green)), 6, 6, 20, 20)
    $g.Dispose()
    $form.Icon = [System.Drawing.Icon]::FromHandle($bmp.GetHicon())
}

$tt = New-Object System.Windows.Forms.ToolTip

# --- top strip ---
$topPanel = New-Object System.Windows.Forms.Panel
$topPanel.Dock = "Top"
$topPanel.Height = 44
$topPanel.BackColor = $Script:Theme.Bg

$btnQuit = New-StyledButton "Quit" $Script:Theme.StopBg ([System.Drawing.Color]::FromArgb(255, 220, 220))
$btnQuit.Dock = [System.Windows.Forms.DockStyle]::Right
$btnQuit.Width = 90
$btnQuit.Margin = New-Object System.Windows.Forms.Padding(0, 0, 0, 0)
$null = $topPanel.Controls.Add($btnQuit)
$tt.SetToolTip($btnQuit, "Stop ALL services and close the panel (asks first)")

$btnStartAll = New-StyledButton "Start All" $Script:Theme.StartHi ([System.Drawing.Color]::White)
$btnStartAll.Location = New-Object System.Drawing.Point(10, 9)
$btnStartAll.Size = New-Object System.Drawing.Size(100, 26)
$null = $topPanel.Controls.Add($btnStartAll)
$tt.SetToolTip($btnStartAll, "Start every service in services.json")

$btnStopAll = New-StyledButton "Stop All" $Script:Theme.StopHi ([System.Drawing.Color]::White)
$btnStopAll.Location = New-Object System.Drawing.Point(116, 9)
$btnStopAll.Size = New-Object System.Drawing.Size(100, 26)
$null = $topPanel.Controls.Add($btnStopAll)
$tt.SetToolTip($btnStopAll, "Stop every service (bot goes offline)")

$Script:HideSpam = New-Object System.Windows.Forms.CheckBox
$Script:HideSpam.Text = "Hide spam lines"
$Script:HideSpam.Checked = $true
$Script:HideSpam.AutoSize = $false
$Script:HideSpam.ForeColor = $Script:Theme.TextDim
$Script:HideSpam.Location = New-Object System.Drawing.Point(236, 13)
$Script:HideSpam.Size = New-Object System.Drawing.Size(200, 20)
$null = $topPanel.Controls.Add($Script:HideSpam)
$tt.SetToolTip($Script:HideSpam,
    "Hide the lines matching each service's spamFilter in services.json. " +
    "Uncheck to see everything.")

$btnClearLog = New-StyledButton "Clear Log" $Script:Theme.BgLight $Script:Theme.Text
$btnClearLog.Location = New-Object System.Drawing.Point(450, 9)
$btnClearLog.Size = New-Object System.Drawing.Size(100, 26)
$null = $topPanel.Controls.Add($btnClearLog)
$tt.SetToolTip($btnClearLog,
    "Clear ALL log tabs (visual only - the log files in logs\ keep everything)")

# --- divider ---
$divider = New-Object System.Windows.Forms.Panel
$divider.Dock = "Top"
$divider.Height = 1
$divider.BackColor = $Script:Theme.Border

# --- service rows ---
$rows = New-Object System.Windows.Forms.TableLayoutPanel
$rows.Dock = "Top"
$rows.AutoSize = $true
$rows.BackColor = $Script:Theme.Bg
$rows.Padding = New-Object System.Windows.Forms.Padding(8, 6, 8, 6)

$rows.ColumnCount = 6
$rows.RowCount = $Script:Services.Count
$rows.GrowStyle = "FixedSize"

$null = $rows.ColumnStyles.Add((New-Object System.Windows.Forms.ColumnStyle('Absolute', 22)))
$null = $rows.ColumnStyles.Add((New-Object System.Windows.Forms.ColumnStyle('Absolute', 240)))
$null = $rows.ColumnStyles.Add((New-Object System.Windows.Forms.ColumnStyle('Absolute', 90)))
$null = $rows.ColumnStyles.Add((New-Object System.Windows.Forms.ColumnStyle('Absolute', 90)))
$null = $rows.ColumnStyles.Add((New-Object System.Windows.Forms.ColumnStyle('Absolute', 90)))
$null = $rows.ColumnStyles.Add((New-Object System.Windows.Forms.ColumnStyle('Percent', 100)))

for ($r = 0; $r -lt $Script:Services.Count; $r++) {
    $null = $rows.RowStyles.Add((New-Object System.Windows.Forms.RowStyle('Absolute', 36)))
}

$rowIndex = 0
foreach ($svc in $Script:Services) {
    $led = New-Object System.Windows.Forms.Panel
    $led.Size = New-Object System.Drawing.Size(16, 16)
    $led.Anchor = [System.Windows.Forms.AnchorStyles]::None
    $led.BackColor = $Script:Theme.RedDim
    $gp = New-Object System.Drawing.Drawing2D.GraphicsPath
    $gp.AddEllipse(0, 0, 16, 16)
    $led.Region = New-Object System.Drawing.Region($gp)
    $svc.Led = $led

    $name = New-Object System.Windows.Forms.Label
    $name.Text = [string]$svc.name
    $name.TextAlign = "MiddleLeft"
    $name.Dock = "Fill"
    $name.ForeColor = $Script:Theme.Text
    $name.Font = New-Object System.Drawing.Font("Segoe UI", 10, [System.Drawing.FontStyle]::Bold)

    $btnStart = New-StyledButton "Start" $Script:Theme.StartBg ([System.Drawing.Color]::FromArgb(200, 255, 220))
    $btnStart.Dock = "Fill"
    $btnStart.Margin = New-Object System.Windows.Forms.Padding(6, 5, 6, 5)
    $btnStart.Tag = $svc
    $btnStart.Add_Click({ param($sender, $e) Start-ServiceItem $sender.Tag })
    $tt.SetToolTip($btnStart,
        "Start this service " +
        $(if ([string]$svc.type -eq 'docker') { "(docker container)" } else { "(local process)" }))

    $btnStop = New-StyledButton "Stop" $Script:Theme.StopBg ([System.Drawing.Color]::FromArgb(255, 220, 220))
    $btnStop.Dock = "Fill"
    $btnStop.Margin = New-Object System.Windows.Forms.Padding(6, 5, 6, 5)
    $btnStop.Tag = $svc
    $btnStop.Add_Click({ param($sender, $e) Stop-ServiceItem $sender.Tag })
    $tt.SetToolTip($btnStop,
        "Stop this service " +
        $(if ([string]$svc.type -eq 'docker') { "(docker container)" } else { "(kills its process tree)" }))

    $status = New-Object System.Windows.Forms.Label
    $status.Text = "offline"
    $status.TextAlign = "MiddleLeft"
    $status.Dock = "Fill"
    $status.ForeColor = $Script:Theme.TextDim
    $svc.StateLabel = $status

    $null = $rows.Controls.Add($led,      0, $rowIndex)
    $null = $rows.Controls.Add($name,     1, $rowIndex)
    $null = $rows.Controls.Add($btnStart, 2, $rowIndex)
    $null = $rows.Controls.Add($btnStop,  3, $rowIndex)
    $null = $rows.Controls.Add($status,   4, $rowIndex)
    $null = $rows.Controls.Add((New-Object System.Windows.Forms.Label), 5, $rowIndex)
    $rowIndex++
}

# --- log area: strip buttons + stacked log boxes (no TabControl) ---
$logHost = New-Object System.Windows.Forms.Panel
$logHost.Dock = "Fill"
$logHost.BackColor = $Script:Theme.Bg
$logHost.Padding = New-Object System.Windows.Forms.Padding(8, 8, 8, 8)

$strip = New-Object System.Windows.Forms.FlowLayoutPanel
$strip.Dock = "Top"
$strip.Height = 30
$strip.Padding = New-Object System.Windows.Forms.Padding(8, 3, 0, 0)
$strip.BackColor = $Script:Theme.Bg
$strip.AutoSize = $false

$stripButtons = @()
$svcIndex = 0
foreach ($svc in $Script:Services) {
    $idx = $svcIndex
    $b = New-StyledButton ([string]$svc.name) $Script:Theme.Bg $Script:Theme.TextDim
    $b.Width = 130
    $b.Height = 24
    $b.TextAlign = [System.Drawing.ContentAlignment]::MiddleCenter
    $b.Add_Click({ param($sender, $e)
        $sel = [int]$sender.Tag
        for ($j = 0; $j -lt $Script:Services.Count; $j++) {
            $box = $Script:Services[$j].LogBox
            if ($box) { $box.Visible = ($j -eq $sel) }
        }
        foreach ($sb in $Script:StripButtons) {
            $sb.BackColor = $Script:Theme.Bg
            $sb.ForeColor = $Script:Theme.TextDim
        }
        $sender.BackColor = $Script:Theme.BgLight
        $sender.ForeColor = [System.Drawing.Color]::White
    })
    $b.Tag = $idx
    $null = $strip.Controls.Add($b)
    $stripButtons += , $b
    $svcIndex++
}

$Script:StripButtons = $stripButtons

# log boxes: first visible by default, the rest hidden until clicked
$boxIndex = 0
foreach ($svc in $Script:Services) {
    $tb = New-Object System.Windows.Forms.RichTextBox
    $tb.ReadOnly = $true
    $tb.DetectUrls = $false
    $tb.WordWrap = $false
    $tb.ScrollBars = [System.Windows.Forms.RichTextBoxScrollBars]::None
    $tb.BorderStyle = [System.Windows.Forms.BorderStyle]::None
    $tb.BackColor = $Script:Theme.LogBg
    $tb.ForeColor = $Script:Theme.LogText
    $tb.Font = New-Object System.Drawing.Font("Consolas", 9.5)
    $tb.Dock = "Fill"
    $tb.Visible = ($boxIndex -eq 0)

    $null = $logHost.Controls.Add($tb)
    $svc.LogBox = $tb
    $boxIndex++
}

if ($stripButtons.Count -gt 0) {
    $stripButtons[0].BackColor = $Script:Theme.BgLight
    $stripButtons[0].ForeColor = [System.Drawing.Color]::White
}

# Docking order: WinForms lays out docked children in REVERSE add order.
$null = $form.Controls.Add($logHost)
$null = $form.Controls.Add($strip)
$null = $form.Controls.Add($divider)
$null = $form.Controls.Add($rows)
$null = $form.Controls.Add($topPanel)

# ============ Button handlers ============

$btnStartAll.Add_Click({
    foreach ($svc in $Script:Services) { Start-ServiceItem $svc }
})
$btnStopAll.Add_Click({
    foreach ($svc in $Script:Services) { Stop-ServiceItem $svc }
})

$btnClearLog.Add_Click({
    foreach ($svc in $Script:Services) {
        if ($svc.LogBox) { $svc.LogBox.Clear() }
    }
})

$btnQuit.Add_Click({ $Script:Form.Close() })

# ============ Timers ============

$healthTimer = New-Object System.Windows.Forms.Timer
$healthTimer.Interval = 10000
$healthTimer.Add_Tick({
    foreach ($svc in $Script:Services) {
        $state = Get-ServiceState $svc

        $led = $svc.Led
        if ($led) {
            switch ($state) {
                "green" { $led.BackColor = $Script:Theme.Green }
                "amber" { $led.BackColor = $Script:Theme.Amber }
                "red"   { $led.BackColor = $Script:Theme.RedDim }
            }
        }

        $st = $svc.StateLabel
        if ($st) {
            switch ($state) {
                "green" { $st.Text = "online";      $st.ForeColor = $Script:Theme.Green }
                "amber" { $st.Text = "starting..."; $st.ForeColor = $Script:Theme.Amber }
                "red"   { $st.Text = "offline";     $st.ForeColor = $Script:Theme.TextDim }
            }
        }
    }
})

$logTimer = New-Object System.Windows.Forms.Timer
$logTimer.Interval = 700
$logTimer.Add_Tick({
    foreach ($svc in $Script:Services) {
        if ([string]$svc.type -eq "docker") {
            Append-Filtered $svc (Read-NewText $svc.TailFile "tail" $svc)
        } else {
            Append-Filtered $svc (Read-NewText $svc.LogFile "log" $svc)
            Append-Filtered $svc (Read-NewText $svc.ErrFile "err" $svc)
        }
    }
})

$form.Add_Shown({
    $healthTimer.Start()
    $logTimer.Start()
})

$form.Add_FormClosing({ param($sender, $e)
    # Closing STOPS all services - ask first (X and Quit both land here).
    if ($e.CloseReason -eq [System.Windows.Forms.CloseReason]::UserClosing) {
        $answer = [System.Windows.Forms.MessageBox]::Show(
            $Script:Form,
            "Quitting stops ALL services (Bot, TTS, STT). Continue?",
            "Quit VoiceBot Panel",
            [System.Windows.Forms.MessageBoxButtons]::YesNo,
            [System.Windows.Forms.MessageBoxIcon]::Question)
        if ($answer -ne [System.Windows.Forms.DialogResult]::Yes) {
            $e.Cancel = $true
            return
        }
    }

    foreach ($svc in $Script:Services) {
        Stop-ServiceItem $svc
        if ($svc.Tailer) {
            & taskkill /t /f /PID $svc.Tailer.Id 2>&1 | Out-Null
        }
    }
})

[void]$form.ShowDialog()