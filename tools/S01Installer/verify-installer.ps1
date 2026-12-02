param(
    [Parameter(Mandatory = $true)][string]$Label,
    [Parameter(Mandatory = $true)][string]$Tag,
    [Parameter(Mandatory = $true)][string]$Asset,
    [Parameter(Mandatory = $true)][string]$ExpectedVersion,
    [Parameter(Mandatory = $true)][string]$ReleaseId,
    [Parameter(Mandatory = $true)][string]$AssetId,
    [Parameter(Mandatory = $true)][string]$ExpectedSha256,
    [Parameter(Mandatory = $true)][string]$OutDir
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
New-Item -ItemType Directory -Force -Path $OutDir | Out-Null

$checks = [System.Collections.Generic.List[object]]::new()
function Add-Check([string]$Id, [bool]$Ok, [string]$Detail, [bool]$Informational = $false) {
    $checks.Add([pscustomobject]@{ id = $Id; ok = $Ok; detail = $Detail; informational = $Informational })
    $kind = if ($Informational) { if ($Ok) { 'INFO-PASS' } else { 'INFO-FAIL' } } else { if ($Ok) { 'PASS' } else { 'FAIL' } }
    Write-Host ("[{0}] {1}: {2}" -f $kind, $Id, $Detail)
}

function Sha256File([string]$Path) {
    (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant()
}

function Ensure-ScreenshotSupport {
    Add-Type -AssemblyName UIAutomationClient
    Add-Type -AssemblyName UIAutomationTypes
    Add-Type -AssemblyName System.Drawing
    if (-not ('S01Native' -as [type])) {
        Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;
public static class S01Native
{
    [StructLayout(LayoutKind.Sequential)]
    public struct RECT { public int Left; public int Top; public int Right; public int Bottom; }
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);
    [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr hWnd, IntPtr hdcBlt, uint nFlags);
    [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hWnd);
}
"@
    }
}

function Get-ProcessWindows([int]$ProcessId) {
    $root = [System.Windows.Automation.AutomationElement]::RootElement
    $cond = New-Object System.Windows.Automation.PropertyCondition -ArgumentList @(
        [System.Windows.Automation.AutomationElement]::ProcessIdProperty, $ProcessId)
    $found = $root.FindAll([System.Windows.Automation.TreeScope]::Children, $cond)
    $list = @()
    foreach ($item in $found) { $list += $item }
    return $list
}

function Get-WindowTitle($Element) {
    try { return [string]$Element.Current.Name } catch { return '' }
}

function Find-Descendant($Element, [string]$AutomationId, [string]$Name) {
    if ($AutomationId) {
        $cond = New-Object System.Windows.Automation.PropertyCondition -ArgumentList @(
            [System.Windows.Automation.AutomationElement]::AutomationIdProperty, $AutomationId)
        $hit = $Element.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $cond)
        if ($null -ne $hit) { return $hit }
    }
    if ($Name) {
        $cond = New-Object System.Windows.Automation.PropertyCondition -ArgumentList @(
            [System.Windows.Automation.AutomationElement]::NameProperty, $Name)
        $hit = $Element.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $cond)
        if ($null -ne $hit) { return $hit }
    }
    return $null
}

function Find-UninstallerPrompt {
    $root = [System.Windows.Automation.AutomationElement]::RootElement
    $windows = $root.FindAll(
        [System.Windows.Automation.TreeScope]::Children,
        [System.Windows.Automation.Condition]::TrueCondition)
    foreach ($window in $windows) {
        try {
            $processId = $window.Current.ProcessId
            $process = Get-Process -Id $processId -ErrorAction SilentlyContinue
            if ($null -eq $process) { continue }
            $path = ''
            try { $path = $process.Path } catch { }
            if ($path -notmatch '(_unins|unins000)') { continue }
            $buttonCondition = New-Object System.Windows.Automation.PropertyCondition -ArgumentList @(
                [System.Windows.Automation.AutomationElement]::ControlTypeProperty,
                [System.Windows.Automation.ControlType]::Button)
            $buttons = $window.FindAll([System.Windows.Automation.TreeScope]::Descendants, $buttonCondition)
            if ($buttons.Count -gt 0) {
                return [pscustomobject]@{
                    window = $window
                    buttons = @($buttons)
                    processPath = $path
                }
            }
        }
        catch {
            continue
        }
    }
    return $null
}

function Dump-UiTree($Element, [string]$Path) {
    $lines = [System.Collections.Generic.List[string]]::new()
    function Walk($node, [int]$depth) {
        if ($depth -gt 8 -or $lines.Count -gt 600) { return }
        $name = ''
        $automationId = ''
        $controlType = ''
        try { $name = $node.Current.Name } catch { }
        try { $automationId = $node.Current.AutomationId } catch { }
        try { $controlType = $node.Current.ControlType.ProgrammaticName } catch { }
        $lines.Add(('  ' * $depth) + $controlType + ' | name=' + $name + ' | automationId=' + $automationId)
        $walker = [System.Windows.Automation.TreeWalker]::ControlViewWalker
        $child = $walker.GetFirstChild($node)
        while ($null -ne $child) {
            Walk $child ($depth + 1)
            $child = $walker.GetNextSibling($child)
        }
    }
    Walk $Element 0
    Set-Content -LiteralPath $Path -Value $lines -Encoding utf8
}

function Save-WindowScreenshot($Element, [string]$Path) {
    $hwnd = [IntPtr]$Element.Current.NativeWindowHandle
    if ($hwnd -eq [IntPtr]::Zero) { return $false }
    [S01Native]::ShowWindow($hwnd, 5) | Out-Null
    [S01Native]::SetForegroundWindow($hwnd) | Out-Null
    Start-Sleep -Milliseconds 600
    $rect = New-Object 'S01Native+RECT'
    if (-not [S01Native]::GetWindowRect($hwnd, [ref]$rect)) { return $false }
    $width = $rect.Right - $rect.Left
    $height = $rect.Bottom - $rect.Top
    if ($width -le 0 -or $height -le 0) { return $false }
    $bitmap = New-Object System.Drawing.Bitmap -ArgumentList $width, $height
    $graphics = [System.Drawing.Graphics]::FromImage($bitmap)
    $hdc = $graphics.GetHdc()
    try {
        $ok = [S01Native]::PrintWindow($hwnd, $hdc, 2)
        if (-not $ok) { $ok = [S01Native]::PrintWindow($hwnd, $hdc, 0) }
    }
    finally {
        $graphics.ReleaseHdc($hdc)
        $graphics.Dispose()
    }
    $bitmap.Save($Path, [System.Drawing.Imaging.ImageFormat]::Png)
    $bitmap.Dispose()
    return $ok
}

function Test-BitmapHasContent([string]$Path) {
    if (-not (Test-Path $Path)) { return $false }
    $image = [System.Drawing.Image]::FromFile($Path)
    try {
        $sampleW = [Math]::Min(80, $image.Width)
        $sampleH = [Math]::Min(60, $image.Height)
        $colors = [System.Collections.Generic.HashSet[int]]::new()
        for ($x = 0; $x -lt $sampleW; $x++) {
            for ($y = 0; $y -lt $sampleH; $y++) {
                $px = $image.GetPixel(
                    [int]($x * ($image.Width - 1) / [Math]::Max(1, $sampleW - 1)),
                    [int]($y * ($image.Height - 1) / [Math]::Max(1, $sampleH - 1)))
                $colors.Add($px.ToArgb()) | Out-Null
            }
        }
        return $colors.Count -gt 3
    }
    finally {
        $image.Dispose()
    }
}

$result = [ordered]@{
    label = $Label
    tag = $Tag
    releaseId = $ReleaseId
    assetId = $AssetId
    assetName = $Asset
    expectedSha256 = $ExpectedSha256
    expectedVersion = $ExpectedVersion
    startedUtc = (Get-Date).ToUniversalTime().ToString('o')
    runner = [ordered]@{
        machine = $env:COMPUTERNAME
        user = [Environment]::UserName
        os = [Environment]::OSVersion.VersionString
        image = $env:ImageOS
        isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole(
            [Security.Principal.WindowsBuiltInRole]::Administrator)
    }
}

try {
    Ensure-ScreenshotSupport
    $downloadDir = Join-Path $env:RUNNER_TEMP ('s01-download-' + $Label)
    New-Item -ItemType Directory -Force -Path $downloadDir | Out-Null
    & gh release download $Tag --repo $env:GITHUB_REPOSITORY --pattern $Asset --dir $downloadDir
    if ($LASTEXITCODE -ne 0) { throw "gh release download 失败（退出码 $LASTEXITCODE）" }

    $installer = Join-Path $downloadDir $Asset
    if (-not (Test-Path $installer)) { throw "安装器不存在：$installer" }
    $actualSha = Sha256File $installer
    $installerItem = Get-Item -LiteralPath $installer
    $signature = Get-AuthenticodeSignature -LiteralPath $installer
    $result.installer = [ordered]@{
        path = $installer
        size = $installerItem.Length
        sha256 = $actualSha
        signatureStatus = $signature.Status.ToString()
        signatureSubject = if ($signature.SignerCertificate) { $signature.SignerCertificate.Subject } else { $null }
    }
    Add-Check "$Label.installer.sha256" ($actualSha -eq $ExpectedSha256) "expected=$ExpectedSha256 actual=$actualSha"
    Add-Check "$Label.installer.signature" ($signature.Status -eq 'Valid') "status=$($signature.Status)" $true
    Add-Check "$Label.runner.isAdmin" ([bool]$result.runner.isAdmin) "user=$($result.runner.user)"
    if (-not $result.runner.isAdmin) {
        throw 'runner 不是管理员上下文，无法静默执行 per-machine 安装'
    }

    $installLog = Join-Path $OutDir 'install.log'
    $installArgs = "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /SP- /LOG=`"$installLog`""
    $install = Start-Process -FilePath $installer -ArgumentList $installArgs -PassThru
    if (-not $install.WaitForExit(600000)) {
        try { $install.Kill() } catch { }
        throw "安装器 600 秒未退出"
    }
    $result.installExitCode = $install.ExitCode
    Add-Check "$Label.install.exitCode" ($install.ExitCode -eq 0) "exit=$($install.ExitCode) log=$installLog"

    $appDir = Join-Path $env:ProgramFiles 'PIM'
    $exe = Join-Path $appDir 'Pim.Client.App.exe'
    Add-Check "$Label.install.appDir" (Test-Path -LiteralPath $exe) $appDir
    if (-not (Test-Path -LiteralPath $exe)) { throw "安装后缺少 $exe" }

    $versionFile = Join-Path $appDir 'VERSION'
    $versionText = if (Test-Path -LiteralPath $versionFile) { (Get-Content -LiteralPath $versionFile -Raw).Trim() } else { $null }
    $versionInfo = (Get-Item -LiteralPath $exe).VersionInfo
    $result.installed = [ordered]@{
        appDir = $appDir
        versionFile = $versionText
        fileVersion = $versionInfo.FileVersion
        productVersion = $versionInfo.ProductVersion
        exeSize = (Get-Item -LiteralPath $exe).Length
        exeSha256 = Sha256File $exe
        coreSha256 = if (Test-Path (Join-Path $appDir 'Pim.Client.Core.dll')) { Sha256File (Join-Path $appDir 'Pim.Client.Core.dll') } else { $null }
    }
    Add-Check "$Label.installed.versionFile" ($versionText -eq $ExpectedVersion) "expected=$ExpectedVersion actual=$versionText"
    Add-Check "$Label.installed.exeProductVersion" ($versionInfo.ProductVersion -like "$ExpectedVersion*") "product=$($versionInfo.ProductVersion) file=$($versionInfo.FileVersion)"

    $uninstallKeys = @(
        'HKLM:\Software\Microsoft\Windows\CurrentVersion\Uninstall\*',
        'HKLM:\Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\*'
    )
    $entry = Get-ItemProperty -Path $uninstallKeys -ErrorAction SilentlyContinue |
        Where-Object { $_.DisplayName -eq 'PIM' } | Select-Object -First 1
    $result.uninstallRegistry = if ($entry) {
        [ordered]@{ displayName = $entry.DisplayName; displayVersion = $entry.DisplayVersion; key = $entry.PSChildName }
    } else { $null }
    Add-Check "$Label.installed.uninstallRegistry" ($null -ne $entry) $(if ($entry) { "version=$($entry.DisplayVersion) key=$($entry.PSChildName)" } else { 'missing' })

    $taskName = '\PIM\PIM Daemon'
    $taskOutput = & cmd.exe /c ('schtasks /Query /TN "' + $taskName + '" /FO LIST 2>&1')
    $taskExit = $LASTEXITCODE
    $taskOutput | Set-Content -LiteralPath (Join-Path $OutDir 'scheduled-task.txt')
    $result.scheduledTaskQueryExit = $taskExit
    Add-Check "$Label.installed.scheduledTask" ($taskExit -eq 0) "schtasks exit=$taskExit"

    $bootstrap = Join-Path $env:LOCALAPPDATA 'PIM\logs\bootstrap.log'
    $bootstrapExistedBefore = Test-Path -LiteralPath $bootstrap
    $result.firstLaunch = [ordered]@{
        bootstrapLog = $bootstrap
        bootstrapExistedBefore = $bootstrapExistedBefore
    }
    $appProcess = Start-Process -FilePath $exe -PassThru
    Write-Host "started installed app pid=$($appProcess.Id)"

    $loginWindow = $null
    $deadline = (Get-Date).AddSeconds(120)
    while ((Get-Date) -lt $deadline) {
        if ($appProcess.HasExited) { break }
        $windows = Get-ProcessWindows $appProcess.Id
        foreach ($window in $windows) {
            if ((Get-WindowTitle $window) -eq 'PIM 登录') { $loginWindow = $window; break }
        }
        if ($null -eq $loginWindow -and $windows.Count -gt 0) { $loginWindow = $windows[0] }
        if ($null -ne $loginWindow) { break }
        Start-Sleep -Milliseconds 500
    }
    Add-Check "$Label.launch.processAlive" (-not $appProcess.HasExited) "pid=$($appProcess.Id) exit=$(if ($appProcess.HasExited) { $appProcess.ExitCode } else { 'running' })"
    Add-Check "$Label.launch.windowFound" ($null -ne $loginWindow) $(if ($loginWindow) { "title=$(Get-WindowTitle $loginWindow)" } else { 'no top-level window' })

    if ($null -ne $loginWindow) {
        $loginTitle = Get-WindowTitle $loginWindow
        $result.firstLaunch.windowTitle = $loginTitle
        Add-Check "$Label.launch.windowTitle" ($loginTitle -eq 'PIM 登录') "title=$loginTitle"
        Dump-UiTree $loginWindow (Join-Path $OutDir 'login-ui-tree.txt')
        $loginPng = Join-Path $OutDir 'login-window.png'
        $captured = Save-WindowScreenshot $loginWindow $loginPng
        $hasContent = Test-BitmapHasContent $loginPng
        $result.firstLaunch.screenshot = [ordered]@{
            path = 'login-window.png'
            printWindowReturned = [bool]$captured
            hasContent = [bool]$hasContent
            sha256 = if (Test-Path $loginPng) { Sha256File $loginPng } else { $null }
            size = if (Test-Path $loginPng) { (Get-Item $loginPng).Length } else { 0 }
        }
        Add-Check "$Label.launch.screenshot" ($captured -and $hasContent) "printWindow=$captured hasContent=$hasContent"

        $skip = Find-Descendant $loginWindow 'SkipButton' '跳过'
        Add-Check "$Label.launch.skipButton" ($null -ne $skip) $(if ($skip) { "name=$($skip.Current.Name)" } else { 'missing' })
        if ($null -ne $skip) {
            $invoke = $skip.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern)
            $invoke.Invoke()
            $skipDeadline = (Get-Date).AddSeconds(30)
            while ((Get-Date) -lt $skipDeadline) {
                $stillThere = Get-ProcessWindows $appProcess.Id | Where-Object { (Get-WindowTitle $_) -eq 'PIM 登录' }
                if (-not $stillThere) { break }
                Start-Sleep -Milliseconds 400
            }
            Add-Check "$Label.launch.loginDismissed" (-not (Get-ProcessWindows $appProcess.Id | Where-Object { (Get-WindowTitle $_) -eq 'PIM 登录' })) 'login window closed'
        }
    }

    $bootDeadline = (Get-Date).AddSeconds(90)
    $bootText = ''
    while ((Get-Date) -lt $bootDeadline) {
        if (Test-Path -LiteralPath $bootstrap) {
            $bootText = Get-Content -LiteralPath $bootstrap -Raw
            if ($bootText -match 'Tray icon shown' -and $bootText -match 'Heartbeat loop started') { break }
        }
        Start-Sleep -Seconds 1
    }
    if (Test-Path -LiteralPath $bootstrap) {
        Copy-Item -LiteralPath $bootstrap -Destination (Join-Path $OutDir 'bootstrap.log') -Force
    }
    $result.firstLaunch.bootstrapTail = if ($bootText) { ($bootText -split "`r?`n" | Select-Object -Last 30) } else { @() }
    Add-Check "$Label.launch.trayShown" ($bootText -match 'Tray icon shown') 'bootstrap.log contains Tray icon shown'
    Add-Check "$Label.launch.heartbeatStarted" ($bootText -match 'Heartbeat loop started') 'bootstrap.log contains Heartbeat loop started'

    $localPim = Join-Path $env:LOCALAPPDATA 'PIM'
    $result.firstLaunch.localAppDataFiles = if (Test-Path $localPim) {
        Get-ChildItem -LiteralPath $localPim -Recurse -File -ErrorAction SilentlyContinue |
            Select-Object -First 40 |
            ForEach-Object { [ordered]@{ path = $_.FullName.Substring($localPim.Length + 1); size = $_.Length } }
    } else { @() }
    Add-Check "$Label.launch.localAppData" (Test-Path $localPim) $localPim

    $notesLauncher = Start-Process -FilePath $exe -ArgumentList '--notes' -PassThru
    $notesLauncher.WaitForExit(20000) | Out-Null
    $notesWindow = $null
    $notesDeadline = (Get-Date).AddSeconds(90)
    while ((Get-Date) -lt $notesDeadline) {
        foreach ($window in Get-ProcessWindows $appProcess.Id) {
            if ((Get-WindowTitle $window) -eq 'PIM 登录') { continue }
            try {
                $newNote = Find-Descendant $window 'NewNoteButton' '＋ 新建笔记'
                $notesList = Find-Descendant $window 'NotesList' $null
            }
            catch {
                continue
            }
            if ($null -ne $newNote -or $null -ne $notesList) { $notesWindow = $window; break }
        }
        if ($null -ne $notesWindow) { break }
        Start-Sleep -Milliseconds 500
    }
    Add-Check "$Label.launch.notesWindow" ($null -ne $notesWindow) $(if ($notesWindow) { "title=$(Get-WindowTitle $notesWindow)" } else { 'not found' }) $true
    if ($null -ne $notesWindow) {
        Dump-UiTree $notesWindow (Join-Path $OutDir 'notes-ui-tree.txt')
        $notesPng = Join-Path $OutDir 'notes-window.png'
        $notesCaptured = Save-WindowScreenshot $notesWindow $notesPng
        $notesHasContent = Test-BitmapHasContent $notesPng
        $result.firstLaunch.notesScreenshot = [ordered]@{
            path = 'notes-window.png'
            printWindowReturned = [bool]$notesCaptured
            hasContent = [bool]$notesHasContent
            sha256 = if (Test-Path $notesPng) { Sha256File $notesPng } else { $null }
            size = if (Test-Path $notesPng) { (Get-Item $notesPng).Length } else { 0 }
        }
        Add-Check "$Label.launch.notesScreenshot" ($notesCaptured -and $notesHasContent) "printWindow=$notesCaptured hasContent=$notesHasContent" $true
    }

    Get-Process -Name 'Pim.Client.App', 'KeyStats' -ErrorAction SilentlyContinue | Stop-Process -Force
    Start-Sleep -Seconds 3
    Add-Check "$Label.launch.processStopped" (-not (Get-Process -Name 'Pim.Client.App' -ErrorAction SilentlyContinue)) 'no Pim.Client.App remaining'

    $uninstaller = Join-Path $appDir 'unins000.exe'
    Add-Check "$Label.uninstall.uninstaller" (Test-Path -LiteralPath $uninstaller) $uninstaller
    if (Test-Path -LiteralPath $uninstaller) {
        $uninstallLog = Join-Path $OutDir 'uninstall.log'
        $uninstallArgs = "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /LOG=`"$uninstallLog`""
        $uninstall = Start-Process -FilePath $uninstaller -ArgumentList $uninstallArgs -PassThru
        $prompt = $null
        $promptDeadline = (Get-Date).AddSeconds(120)
        while ((Get-Date) -lt $promptDeadline) {
            $prompt = Find-UninstallerPrompt
            if ($null -ne $prompt) { break }
            if ($uninstall.HasExited) { break }
            Start-Sleep -Milliseconds 500
        }
        Add-Check "$Label.uninstall.promptFound" ($null -ne $prompt) $(if ($prompt) { "process=$($prompt.processPath)" } else { 'not found' }) $true
        if ($null -ne $prompt) {
            Dump-UiTree $prompt.window (Join-Path $OutDir 'uninstall-prompt-ui-tree.txt')
            $promptPng = Join-Path $OutDir 'uninstall-prompt.png'
            $promptCaptured = Save-WindowScreenshot $prompt.window $promptPng
            $result.uninstallPromptScreenshot = [ordered]@{
                path = 'uninstall-prompt.png'
                printWindowReturned = [bool]$promptCaptured
                sha256 = if (Test-Path $promptPng) { Sha256File $promptPng } else { $null }
            }
            $yes = $prompt.buttons | Where-Object {
                $_.Current.AutomationId -eq '6' -or $_.Current.Name -in @('是', 'Yes', '&Yes', 'Y')
            } | Select-Object -First 1
            if ($null -eq $yes) { $yes = $prompt.buttons[0] }
            $yesName = $yes.Current.Name
            $invoke = $yes.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern)
            $invoke.Invoke()
            Add-Check "$Label.uninstall.promptAnswered" $true "clicked=$yesName"
        }
        if (-not $uninstall.WaitForExit(300000)) {
            try { $uninstall.Kill() } catch { }
            throw "卸载器 300 秒未退出"
        }
        $result.uninstallExitCode = $uninstall.ExitCode
        Add-Check "$Label.uninstall.exitCode" ($uninstall.ExitCode -eq 0) "exit=$($uninstall.ExitCode) log=$uninstallLog"

        $goneDeadline = (Get-Date).AddSeconds(90)
        while ((Get-Date) -lt $goneDeadline -and (Test-Path -LiteralPath $appDir)) { Start-Sleep -Seconds 1 }
        Add-Check "$Label.uninstall.appDirRemoved" (-not (Test-Path -LiteralPath $appDir)) $appDir

        $entryAfter = Get-ItemProperty -Path $uninstallKeys -ErrorAction SilentlyContinue |
            Where-Object { $_.DisplayName -eq 'PIM' } | Select-Object -First 1
        Add-Check "$Label.uninstall.registryRemoved" ($null -eq $entryAfter) $(if ($entryAfter) { "still present key=$($entryAfter.PSChildName)" } else { 'removed' })

        $taskAfterOutput = & cmd.exe /c ('schtasks /Query /TN "' + $taskName + '" /FO LIST 2>&1')
        $taskAfterExit = $LASTEXITCODE
        $taskAfterOutput | Set-Content -LiteralPath (Join-Path $OutDir 'scheduled-task-after-uninstall.txt')
        Add-Check "$Label.uninstall.scheduledTaskRemoved" ($taskAfterExit -ne 0) "schtasks exit=$taskAfterExit"
        Add-Check "$Label.uninstall.userDataRemoved" (-not (Test-Path -LiteralPath (Join-Path $env:LOCALAPPDATA 'PIM'))) 'yes chosen: %LOCALAPPDATA%\PIM removed'
    }
}
catch {
    Add-Check "$Label.harness.exception" $false $_.Exception.Message
    $_ | Out-String | Set-Content -LiteralPath (Join-Path $OutDir 'exception.txt') -Encoding utf8
}
finally {
    $required = $checks | Where-Object { -not $_.informational }
    $passed = @($required | Where-Object { $_.ok }).Count
    $failed = @($required | Where-Object { -not $_.ok }).Count
    $result.finishedUtc = (Get-Date).ToUniversalTime().ToString('o')
    $result.pass = $passed
    $result.fail = $failed
    $result.checks = $checks
    $result | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $OutDir 'summary.json') -Encoding utf8

    $lines = [System.Collections.Generic.List[string]]::new()
    $lines.Add("# S01 installer evidence · $Label")
    $lines.Add('')
    $lines.Add("| 项 | 值 |")
    $lines.Add("| --- | --- |")
    $lines.Add("| tag | ``$Tag`` |")
    $lines.Add("| release id | ``$ReleaseId`` |")
    $lines.Add("| asset id | ``$AssetId`` |")
    $lines.Add("| asset | ``$Asset`` |")
    $lines.Add("| sha256 | ``$ExpectedSha256`` |")
    $lines.Add("| version | ``$ExpectedVersion`` |")
    $lines.Add("| runner | ``$($result.runner.machine)`` / admin=$($result.runner.isAdmin) |")
    $lines.Add("| PASS | $passed |")
    $lines.Add("| FAIL | $failed |")
    $lines.Add('')
    $lines.Add('| check | result | detail |')
    $lines.Add('| --- | --- | --- |')
    foreach ($check in $checks) {
        $state = if ($check.informational) { if ($check.ok) { 'INFO-PASS' } else { 'INFO-FAIL' } } else { if ($check.ok) { 'PASS' } else { 'FAIL' } }
        $detail = ($check.detail -replace '\|', '\|')
        $lines.Add("| $($check.id) | $state | $detail |")
    }
    Set-Content -LiteralPath (Join-Path $OutDir 'summary.md') -Value $lines -Encoding utf8
}

if ($failed -gt 0) { exit 1 }
exit 0
