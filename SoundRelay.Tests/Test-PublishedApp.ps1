param(
    [Parameter(Mandatory)]
    [string]$Executable
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
$exePath = (Resolve-Path -LiteralPath $Executable).Path
$app = [System.Diagnostics.Process]::Start($exePath)
$window = $null

try {
    $limit = [DateTime]::UtcNow.AddSeconds(20)
    while ([DateTime]::UtcNow -lt $limit) {
        $app.Refresh()
        if ($app.HasExited) { throw "Sound Relay exited during startup ($($app.ExitCode))." }
        if ($app.MainWindowHandle -ne [IntPtr]::Zero) {
            $window = [System.Windows.Automation.AutomationElement]::FromHandle($app.MainWindowHandle)
            if ($window) { break }
        }
        Start-Sleep -Milliseconds 100
    }
    if (!$window -or $window.Current.Name -ne 'Sound Relay') { throw 'The Sound Relay window did not open.' }

    function Find-ByName([string]$Name) {
        $condition = [System.Windows.Automation.PropertyCondition]::new(
            [System.Windows.Automation.AutomationElement]::NameProperty, $Name)
        $window.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $condition)
    }

    foreach ($label in @('Bluetooth', 'Windows Sound', 'On this PC', 'Share online', 'Audio source', 'Playback source', 'Additional outputs', 'Refresh', 'Start sharing')) {
        if (!(Find-ByName $label)) { throw "The published window is missing $label." }
    }
    $picker = (Find-ByName 'Playback source').GetCurrentPattern([System.Windows.Automation.SelectionPattern]::Pattern)
    $selection = $picker.Current.GetSelection()
    if ($selection.Length -ne 1 -or $selection[0].Current.Name -notlike 'Windows default*') {
        throw 'The published source picker should start on the Windows default.'
    }
    if ((Find-ByName 'Start sharing').Current.IsEnabled) {
        throw 'Sharing should require an explicit output selection.'
    }

    $refresh = (Find-ByName 'Refresh').GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern)
    $refresh.Invoke()
    $online = (Find-ByName 'Share online').GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern)
    $online.Select()
    if (!(Find-ByName 'Private listening link') -or !(Find-ByName 'Start online sharing')) {
        throw 'The published app did not open the online sharing pane.'
    }
    foreach ($label in @('Playback device', 'Browser tab', 'Audio quality', 'Listening password', 'Copy password')) {
        if (!(Find-ByName $label)) { throw "The packaged online pane is missing $label." }
    }
    $qualityId = [System.Windows.Automation.PropertyCondition]::new(
        [System.Windows.Automation.AutomationElement]::AutomationIdProperty, 'AudioQualityPicker')
    $qualityControl = $window.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $qualityId)
    $quality = $qualityControl.GetCurrentPattern([System.Windows.Automation.SelectionPattern]::Pattern)
    if ($quality.Current.GetSelection()[0].Current.Name -ne 'Automatic') {
        throw 'The packaged app should start with Automatic quality selected.'
    }
    $tab = (Find-ByName 'Browser tab').GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern)
    $tab.Select()
    if ((Find-ByName 'Playback source') -and !(Find-ByName 'Playback source').Current.IsOffscreen) {
        throw 'The packaged tab mode must hide the Windows playback source.'
    }
    $close = $window.GetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern)
    $close.Close()
    if (!$app.WaitForExit(10000) -or $app.ExitCode -ne 0) { throw 'Sound Relay did not close normally.' }
    'PASS The packaged app launches, exposes its controls, refreshes, and closes'
}
finally {
    if (!$app.HasExited) {
        [void]$app.CloseMainWindow()
        if (!$app.WaitForExit(3000)) { $app.Kill() }
    }
    $app.Dispose()
}
