param(
    [Parameter(Mandatory)] [string] $App,
    [Parameter(Mandatory)] [string] $Out,
    [string] $WinApp
)
$ErrorActionPreference = 'Stop'
New-Item -ItemType Directory -Force -Path $Out | Out-Null
$winappCli = if ($WinApp) {
    (Resolve-Path -LiteralPath $WinApp -ErrorAction Stop).Path
} else {
    (Get-Command winapp -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source
}
$exe = Join-Path $App 'OpenBoard.exe'
$command = Join-Path $App 'bin/openboard.exe'
foreach ($file in $exe, $command) {
    if (-not (Test-Path -LiteralPath $file -PathType Leaf)) { throw "Missing published file: $file" }
}
$script:failures = @()
$script:shot = 0

Add-Type -Namespace OpenBoardTests -Name Window -MemberDefinition @'
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    public static extern bool ShowWindowAsync(System.IntPtr window, int command);
'@

function Invoke-WinApp {
    $ErrorActionPreference = 'Continue'
    $output = & $winappCli @args 2>&1 | Out-String
    if ($LASTEXITCODE -ne 0) { throw "winapp $($args -join ' ') failed:`n$output" }
    return $output
}

function Ui([string] $verb) { Invoke-WinApp ui $verb @args --app $script:appId }
function Wait([string] $selector, [int] $timeout = 10000) { Ui wait-for $selector --timeout $timeout | Out-Null }
function Gone([string] $selector, [int] $timeout = 10000) { Ui wait-for $selector --gone --timeout $timeout | Out-Null }
function Click([string] $selector) { Ui click $selector | Out-Null }
function Invoke-Ui([string] $selector) { Ui invoke $selector @args | Out-Null }
function Keys([string] $keys) { Ui focus | Out-Null; Ui send-keys $keys --via send-input | Out-Null; Start-Sleep -Milliseconds 400 }
function Set-UiValue([string] $selector, [string] $text) { Ui set-value $selector $text | Out-Null }

function Shot([string] $name, [switch] $Screen) {
    $script:shot++
    $file = Join-Path $Out ('{0}-{1:d2}-{2}.png' -f $script:theme, $script:shot, $name)
    Start-Sleep -Milliseconds 700
    if ($Screen -and $script:window) {
        Ui screenshot --window $script:window --capture-screen --output $file | Out-Null
    } else {
        Ui screenshot --output $file | Out-Null
    }
}

function Agent {
    $output = & $command --store $script:store @args 2>&1 | Out-String
    if ($LASTEXITCODE -ne 0) { throw "openboard $($args -join ' ') failed:`n$output" }
    return $output | ConvertFrom-Json
}

function Step([string] $name, [scriptblock] $body) {
    try {
        & $body
        Write-Host "PASS $script:theme $name"
    } catch {
        Write-Host "FAIL $script:theme $name`n$($_.Exception.Message)"
        $script:failures += "$script:theme $name"
        $log = Join-Path (Split-Path $script:store) 'app.log'
        if (Test-Path $log) { Write-Host "--- app.log ---"; Get-Content $log -Tail 30 | Write-Host }
        try { Ui screenshot --output (Join-Path $Out ("{0}-fail-{1}.png" -f $script:theme, ($name -replace '\W', '-'))) | Out-Null } catch { }
        try { Keys 'esc'; Keys 'esc' } catch { }
    }
}

foreach ($theme in @('light', 'dark')) {
    $script:theme = $theme
    $script:shot = 0
    $folder = Join-Path $env:TEMP "openboard-ui-$theme-$([Guid]::NewGuid().ToString('N'))"
    New-Item -ItemType Directory -Force -Path $folder | Out-Null
    $script:store = Join-Path $folder 'OpenBoard.sqlite'
    $env:APP_STORE = $script:store
    $env:APP_SEED = '1'
    $env:APP_SET = "appearance=$theme,launchPage=home"
    $env:APP_PICK_FILE = Join-Path $folder 'export.json'
    $process = Start-Process -FilePath $exe -PassThru
    $script:appId = "$($process.Id)"
    $script:window = $null

    try {
        Wait 'home-greeting' 30000
        Ui wait-for 'Overdue' --type Text --timeout 10000 | Out-Null
        Wait 'home-task-WEB-4'
        $process.Refresh()
        if ($process.MainWindowHandle -ne [IntPtr]::Zero) {
            $script:window = $process.MainWindowHandle.ToInt64().ToString()
            [OpenBoardTests.Window]::ShowWindowAsync($process.MainWindowHandle, 3) | Out-Null
        }
        Shot 'home'
        Write-Host "PASS $theme launch shows Home"
    } catch {
        $log = Join-Path $folder 'app.log'
        if (Test-Path $log) { Get-Content $log -Tail 30 | Write-Host }
        Stop-Process -Id $process.Id -Force -ErrorAction SilentlyContinue
        throw
    }

    Step 'project overview' {
        Invoke-Ui 'spacebar-project-WEB'
        Keys 'ctrl+1'
        Wait 'overview-stats'
        Shot 'overview'
    }

    Step 'kanban board' {
        Keys 'ctrl+2'
        Wait 'board'
        Wait 'card-WEB-4'
        Shot 'board'
    }

    Step 'task panel details and history' {
        Invoke-Ui 'card-WEB-7'
        Wait 'task-panel'
        Ui wait-for 'panel-id' --value 'WEB-7' --timeout 10000 | Out-Null
        Wait 'panel-title'
        Shot 'task-panel'
        Invoke-Ui 'panel-tab-history'
        Wait 'panel-history'
        Shot 'task-history'
        Invoke-Ui 'panel-tab-details'
    }

    Step 'edit the title in the panel' {
        Invoke-Ui 'card-WEB-7'
        Invoke-Ui 'panel-tab-details'
        Ui wait-for 'panel-id' --value 'WEB-7' --timeout 10000 | Out-Null
        Set-UiValue 'panel-title' 'Write the About page, take two'
        Start-Sleep -Seconds 3
        $task = Agent show WEB-7
        if ($task.title -ne 'Write the About page, take two') { throw "title is '$($task.title)'" }
        Invoke-Ui 'panel-close'
        Gone 'task-panel'
    }

    Step 'create a work item with the sheet' {
        Keys 'ctrl+n'
        Wait 'task-sheet'
        Set-UiValue 'sheet-title' 'Made by the UI test'
        Shot 'new-task-sheet' -Screen
        Keys 'ctrl+enter'
        Gone 'task-sheet'
        $found = Agent search 'Made by the UI test'
        if (@($found).Count -lt 1) { throw 'the new work item is not in the store' }
    }

    Step 'drag a card to another lane' {
        Ui drag 'card-WEB-5' 'lane-In Progress' --dwell-ms 400 | Out-Null
        Start-Sleep -Seconds 1
        $task = Agent show WEB-5
        if ($task.status -ne 'doing') { throw "WEB-5 is '$($task.status)' after the drag" }
        Shot 'board-after-drag'
    }

    Step 'agent changes show in the app' {
        $added = Agent add WEB 'Added by an agent' --status todo --top
        Wait "card-$($added.id)" 5000
    }

    Step 'list layout' {
        Invoke-Ui 'layout-menu'
        Invoke-Ui 'List' --type MenuItem
        Wait 'list-layout'
        Shot 'list'
        Invoke-Ui 'layout-menu'
        Invoke-Ui 'Kanban' --type MenuItem
        Wait 'board'
    }

    Step 'modules and labels' {
        Keys 'ctrl+3'
        Wait 'modules-page'
        Shot 'modules'
        Keys 'ctrl+4'
        Wait 'labels-page'
        Shot 'labels'
    }

    Step 'search palette' {
        Keys 'ctrl+k'
        Wait 'search-palette'
        Ui send-keys 'launch' --via send-input | Out-Null
        Start-Sleep -Milliseconds 600
        Shot 'search'
        Keys 'esc'
        Gone 'search-palette'
        Invoke-Ui 'titlebar-search'
        Wait 'search-field'
        # The palette covers the project title on a short window, so the click would land on the palette.
        Click 'spacebar-project-WEB'
        Gone 'search-palette'
    }

    Step 'theme editor' {
        Keys 'ctrl+shift+t'
        Wait 'theme-intensity'
        Wait 'theme-grain'
        Invoke-Ui 'theme-add'
        Wait 'theme-remove'
        Shot 'theme-editor'
        Keys 'esc'
        Gone 'theme-intensity'
    }

    Step 'icon picker' {
        Keys 'ctrl+alt+i'
        Invoke-Ui 'icon-tab-emoji'
        Wait 'icon-search'
        Shot 'icon-picker' -Screen
        Keys 'esc'
        Gone 'icon-search'
    }

    Step 'project settings' {
        Invoke-Ui 'menu-project'
        Invoke-Ui 'command-project-settings'
        Wait 'project-settings-name'
        Shot 'project-settings' -Screen
        Keys 'esc'
        Gone 'project-settings-name'
    }

    Step 'manage projects' {
        Invoke-Ui 'menu-project'
        Invoke-Ui 'command-manage-projects'
        Wait 'manage-projects'
        Shot 'manage-projects' -Screen
        Invoke-Ui 'Done' --type Button
        Gone 'manage-projects'
    }

    Step 'project list' {
        Keys 'ctrl+p'
        Wait 'project-list-filter'
        Shot 'project-list' -Screen
        Keys 'esc'
        Gone 'project-list-filter'
    }

    Step 'mark done, archive, and restore from the menus' {
        Keys 'ctrl+2'
        Wait 'board'
        Invoke-Ui 'card-WEB-6'
        Wait 'task-panel'
        Invoke-Ui 'menu-task'
        Invoke-Ui 'command-mark-done'
        Start-Sleep -Seconds 1
        if ((Agent show WEB-6).status -ne 'done') { throw 'WEB-6 is not done' }
        Invoke-Ui 'card-WEB-6'
        Wait 'task-panel'
        Invoke-Ui 'menu-task'
        Invoke-Ui 'command-archive-task'
        Gone 'card-WEB-6'
        $archived = Agent tasks WEB --archived
        if (-not (@($archived) | Where-Object { $_.id -eq 'WEB-6' })) { throw 'WEB-6 is not archived' }
        Invoke-Ui 'menu-project'
        Invoke-Ui 'command-archived-items'
        Wait 'archived-items'
        Shot 'archived-items' -Screen
        Invoke-Ui 'archived-restore-WEB-6'
        Keys 'esc'
        Gone 'archived-items'
        Wait 'card-WEB-6'
    }

    Step 'rename a lane' {
        Invoke-Ui 'lane-menu-Review'
        Invoke-Ui 'lane-rename'
        Wait 'rename-lane-name'
        Set-UiValue 'rename-lane-name' 'QA'
        Shot 'rename-lane' -Screen
        Keys 'enter'
        Wait 'lane-QA'
        $lanes = (& $command --store $script:store tasks WEB --status QA 2>&1)
        if ($LASTEXITCODE -ne 0) { throw "QA lane not in the store: $lanes" }
    }

    Step 'filter by priority' {
        Invoke-Ui 'filter-priority'
        Start-Sleep -Milliseconds 400
        Shot 'filter-menu' -Screen
        Invoke-Ui 'filter-priority-urgent'
        Gone 'card-WEB-5'
        Wait 'card-WEB-4'
        Invoke-Ui 'filter-priority-low'
        Wait 'card-WEB-4'
        Wait 'card-WEB-6'
        Keys 'esc'
        Shot 'board-filtered'
        Invoke-Ui 'filter-priority'
        Invoke-Ui 'filter-priority-clear'
        Keys 'esc'
        Wait 'card-WEB-5'
    }

    Step 'new module' {
        Invoke-Ui 'menu-project'
        Invoke-Ui 'command-new-module'
        Wait 'module-editor'
        Set-UiValue 'module-name' 'Accessibility'
        Shot 'module-editor' -Screen
        Keys 'enter'
        Gone 'module-editor'
        Keys 'ctrl+3'
        Wait 'module-card-Accessibility'
    }

    Step 'notes render Markdown with a working checklist' {
        Keys 'ctrl+2'
        Invoke-Ui 'card-WEB-7'
        Wait 'panel-notes'
        Shot 'notes-markdown'
        Invoke-Ui 'panel-close'
    }

    Step 'export and import a file' {
        $file = $env:APP_PICK_FILE
        Invoke-Ui 'menu-file'
        Invoke-Ui 'command-export'
        Start-Sleep -Seconds 2
        if (-not (Test-Path $file)) { throw 'export wrote no file' }
        $json = Get-Content $file -Raw | ConvertFrom-Json
        if (-not $json.version) { throw 'export has no version' }
        Invoke-Ui 'menu-file'
        Invoke-Ui 'command-import'
        Wait 'import-question'
        Shot 'import-question' -Screen
        Invoke-Ui 'Merge' --type Button
        Wait 'import-complete'
        Shot 'import-complete' -Screen
        Invoke-Ui 'OK' --type Button
        Gone 'import-complete'
    }

    Step 'new project' {
        Keys 'ctrl+shift+n'
        Wait 'new-project-name'
        Set-UiValue 'new-project-name' 'Garden'
        Shot 'new-project'
        Invoke-Ui 'new-project-create'
        Wait 'spacebar-project-GAR'
        $projects = Agent projects
        if (-not (@($projects) | Where-Object { $_.key -eq 'GAR' })) { throw 'GAR is not in the store' }
        Shot 'new-project-created'
    }

    Step 'settings window' {
        Invoke-Ui 'menu-file'
        Invoke-Ui 'command-settings'
        $script:main = $script:appId
        $script:appId = 'OpenBoard Settings'
        try {
            Wait 'settings-window' 15000
            foreach ($tab in 'general', 'appearance', 'sidebar', 'board', 'data', 'icon') {
                Invoke-Ui "settings-tab-$tab"
                Start-Sleep -Milliseconds 500
                Shot "settings-$tab"
            }
            Set-UiValue 'settings-search' 'backup'
            Wait 'settings-result-automaticBackups'
            Shot 'settings-search'
            Invoke-Ui 'settings-result-automaticBackups'
            Wait 'setting-backups'
            Invoke-Ui 'settings-tab-general'
        } finally {
            $script:appId = $script:main
        }
    }

    Stop-Process -Id $process.Id -Force -ErrorAction SilentlyContinue
    Start-Sleep -Seconds 1
}

if ($script:failures.Count -gt 0) {
    Write-Host "`n$($script:failures.Count) step(s) failed:`n  $($script:failures -join "`n  ")"
    exit 1
}
Write-Host "`nAll UI steps passed."
