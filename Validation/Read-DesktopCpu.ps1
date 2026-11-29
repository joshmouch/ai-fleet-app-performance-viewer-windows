param([Parameter(Mandatory)][ValidateSet('task-manager-processes','task-manager-details','resource-monitor-cpu','resource-monitor-average-cpu')][string]$Provider)
$ErrorActionPreference='Stop'
try {
    Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes
    $taskManager=$Provider.StartsWith('task-manager')
    $name=if($taskManager){'Taskmgr'}else{'resmon'}
    $view=switch($Provider){
        'task-manager-processes' {'Task Manager Processes'}
        'task-manager-details' {'Task Manager Details'}
        default {'Resource Monitor CPU'}
    }
    $proc=Get-Process -Name $name -ErrorAction SilentlyContinue |
        Where-Object {$_.SessionId -eq (Get-Process -Id $PID).SessionId -and $_.MainWindowHandle -ne 0} | Select-Object -First 1
    if (!$proc) {
        [Console]::Error.WriteLine("Open $view in the viewer's Windows session.")
        exit 2
    }
    $root=[Windows.Automation.AutomationElement]::FromHandle($proc.MainWindowHandle)
    $condition=[Windows.Automation.OrCondition]::new(
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty,[Windows.Automation.ControlType]::DataGrid),
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty,[Windows.Automation.ControlType]::List))
    $tables=$root.FindAll([Windows.Automation.TreeScope]::Descendants,$condition)
    $column=if($Provider -eq 'resource-monitor-average-cpu'){'Average CPU'}else{'CPU'}
    $table=$null; $cpu=-1; $pidColumn=-1; $label=-1
    foreach($candidate in $tables){
        if($Provider -eq 'task-manager-details' -and $candidate.Current.Name -ne 'Process details'){continue}
        if($Provider -eq 'task-manager-processes' -and $candidate.Current.Name -eq 'Process details'){continue}
        $grid=$null; $pattern=$null
        if(!$candidate.TryGetCurrentPattern([Windows.Automation.GridPattern]::Pattern,[ref]$grid) -or
            !$candidate.TryGetCurrentPattern([Windows.Automation.TablePattern]::Pattern,[ref]$pattern)){continue}
        $headers=@($pattern.Current.GetColumnHeaders() | ForEach-Object {$_.Current.Name})
        $cpu=[Array]::FindIndex([string[]]$headers,[Predicate[string]]{param($h) $h.Trim() -match ('^(?:\d+(?:[.,]\d+)?%\s*)?'+[regex]::Escape($column)+'$')})
        $pidColumn=[Array]::IndexOf([string[]]$headers,'PID')
        $label=[Array]::IndexOf([string[]]$headers, $(if($taskManager){'Name'}else{'Image'}))
        if($label -lt 0 -and $taskManager){$label=[Array]::IndexOf([string[]]$headers,'Image name')}
        if($cpu -ge 0 -and $label -ge 0 -and ($Provider -eq 'task-manager-processes' -or $pidColumn -ge 0)){$table=$grid;break}
    }
    if(!$table){
        [Console]::Error.WriteLine("Select $view. If it is already open, Windows has not exposed a readable $column table to the viewer.")
        exit 3
    }
    function Cell($row,$col) { return $table.GetItem($row,$col).Current.Name.Trim() }
    $seen=Get-Date
    $basis=if($Provider -eq 'task-manager-processes'){'GroupedDisplay'}else{'Display'}
    $rows=@(for($i=0;$i -lt [Math]::Min(40,$table.Current.RowCount);$i++){
        try {
            $raw=Cell $i $cpu
            $labelValue=Cell $i $label
            $number=0.0
            if(!$labelValue -or ![double]::TryParse($raw.TrimEnd('%').Trim(),[ref]$number)){continue}
            $pidValue=0
            if($pidColumn -ge 0){$null=[int]::TryParse((Cell $i $pidColumn),[ref]$pidValue)}
            @{label=$labelValue;cpuPercent=$number;basis=$basis;pid=$(if($pidValue -gt 0){$pidValue}else{$null})}
        } catch [Windows.Automation.ElementNotAvailableException] { }
    })
    if($rows.Count -eq 0){
        [Console]::Error.WriteLine("$view returned no readable CPU rows.")
        exit 4
    }
    @{provider=$Provider;host=[Environment]::MachineName;end=$seen.ToUniversalTime().ToString('o');rows=$rows} | ConvertTo-Json -Depth 5 -Compress
} catch {
    [Console]::Error.WriteLine($_.Exception.Message)
    exit 1
}
