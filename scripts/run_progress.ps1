# Only progress output and best-effort timing. Dot-sourced by run.ps1.
$script:stepClock=$null
$script:eventLock=New-Object object
function Write-GuiEvent([string]$Type,[System.Collections.IDictionary]$Data){
 if(!$eventsPath){return}
 try{
  $payload=[ordered]@{type=$Type;time=(Get-Date).ToString('o')}
  if($Data){foreach($key in @($Data.Keys)){$payload[$key]=$Data[$key]}}
  $line=($payload | ConvertTo-Json -Compress -Depth 4)
  [Threading.Monitor]::Enter($script:eventLock)
  try{[IO.File]::AppendAllText($eventsPath,($line+"`n"),[Text.UTF8Encoding]::new($false))}
  finally{[Threading.Monitor]::Exit($script:eventLock)}
 }catch{}
}
function Complete-StepTiming([string]$Status){
 if(!$script:stepClock){return}
 $script:stepClock.Stop()
 try{
  $timing=[ordered]@{stage=('step.'+$script:stepNo);action=$Action;status=$Status;elapsed_ms=[Math]::Round($script:stepClock.Elapsed.TotalMilliseconds,3)}
  $timingDir=Join-Path $local 'performance'
  [void][IO.Directory]::CreateDirectory($timingDir)
  $timingPath=Join-Path $timingDir ($env:CCN_OPERATION_ID+'.'+$PID+'.steps.jsonl')
  [IO.File]::AppendAllText($timingPath,(($timing | ConvertTo-Json -Compress)+"`n"),[Text.UTF8Encoding]::new($false))
  Write-GuiEvent 'timing' $timing
 }catch{}finally{$script:stepClock=$null}
}
# ---- 进度显示 ----------------------------------------------------------
# 每一步开始前打印一次：进度条 + 第几步/共几步 + 这一步在做什么。
# 步骤标题统一放在 $stepTitles 里，Write-Step 只接收「这一步的说明」，
# 序号自动递增并从标题表取标题，避免标题表和调用点写歪、对不上号。
$stepTitles=@()
$stepNo=0
function Set-StepPlan([string[]]$titles){$script:stepTitles=@($titles);$script:stepNo=0}
function Write-Step([string]$note){
 Complete-StepTiming 'passed'
 $script:stepClock=[Diagnostics.Stopwatch]::StartNew()
 $script:stepNo++
 $n=$script:stepNo
 $list=@($script:stepTitles)
 $total=$list.Count
 if($total -lt 1){$total=1}
 $title=if($n -le $list.Count){[string]$list[$n-1]}else{'处理中'}
 $filled=[int]((20*($n-1))/$total)
 $bar=('='*$filled).PadRight(20,'.')
 Write-Host ''
 Write-Host ('  ['+$bar+']  第 '+$n+'/'+$total+' 步  '+$title) -ForegroundColor Cyan
 if($note){Write-Host ('             '+$note)}
 Write-GuiEvent 'step' ([ordered]@{index=$n;total=$total;title=$title;note=$note})
}
function Write-Done([string]$text){
 Complete-StepTiming 'passed'
 Write-Host ''
 Write-Host ('  ['+('='*20)+']  '+$text) -ForegroundColor Green
 Write-GuiEvent 'done' ([ordered]@{message=$text})
}
