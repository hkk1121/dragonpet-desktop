# 所有坐标以客户区为准。调用方提供独占的临时目录和前台窗口守卫。
function Get-RoadFrame($target,$force=$false) {
  if (!$force) { $guard.Check() }
  $result = [Uia]::Shot($handle,$target,[int]::MaxValue,0,0,0,$true,$true)
  if (!$force) { $guard.Check() }
  if ($result -notlike "shot*") { throw "截取游戏客户区失败：$result" }
}

function Read-RoadRegion($file) {
  if (!$engine) { throw '请在 Windows 语言设置中安装简体中文光学字符识别。' }
  $frame=[Drawing.Bitmap]::new($file)
  try {
    $words=foreach($isRegion in @($false,$true)) {
        $ocrFile=Join-Path $work 'title.png'
        [Uia]::SaveRoadTitle($frame,$isRegion,$ocrFile)
        $result=& $recognizePickup $ocrFile
        ($result.Text -replace '[^\p{IsCJKUnifiedIdeographs}A-Za-z0-9]','')
    }
    # 家园地图的标题「家园」本机识字会读成「冢园」，字形近的一并算
    if ($words[0] -notmatch '冒险地图|冒險地圖|冒险地圖') { return '' }
    if ($words[1] -match '[家冢][园圆]') { return '家园' }
    if ($knownTitles) {
      $current=[Drawing.Bitmap]::new($ocrFile)
      try {
        $scores=@(foreach ($known in $knownTitles) {
          $saved=[Drawing.Bitmap]::new($known.path)
          try { [pscustomobject]@{area=$known.area;score=[Uia]::RoadTitleSimilarity($current,$saved)} } finally { $saved.Dispose() }
        }) | Sort-Object score -Descending
        if ($scores[0].score -ge .93 -and ($scores.Count -eq 1 -or $scores[0].score-$scores[1].score -gt .035)) { return $scores[0].area }
      } finally { $current.Dispose() }
    }
    if ($words[1] -notmatch '^[\p{IsCJKUnifiedIdeographs}A-Za-z0-9]{2,18}$') { return '' }
    return $words[1]
  } finally { $frame.Dispose() }
}

function Open-RoadMap {
  $guard.Press(77)
  $timer=[Diagnostics.Stopwatch]::StartNew()
  $previous=''
  do {
    Get-RoadFrame $live
    $area=Read-RoadRegion $live
    if ($area -and $previous -ceq $area) {
      $camera.open=$true
      # 地图刚打开时有动画，等到相邻两张画面静止再用；等不到也用最后一张
      $settle=Join-Path $work 'settle.jpg'
      for($i=0;$i -lt 12;$i++) {
        Get-RoadFrame $settle
        $first=[Drawing.Bitmap]::new($live); $second=[Drawing.Bitmap]::new($settle)
        try { $still=[Uia]::RoadFrameDifference($first,$second) -lt 1.0 } finally { $first.Dispose(); $second.Dispose() }
        [IO.File]::Copy($settle,$live,$true)
        if ($still) { break }
        Start-Sleep -Milliseconds 100
      }
      return $area
    }
    $previous=$area
    Start-Sleep -Milliseconds 80
  } while ($timer.Elapsed.TotalSeconds -lt 6)
  throw '读不到冒险地图标题和区域，请核对游戏画面，若地图已打开请手动关闭。'
}

# 返回是否已关上。force 用于中断之后：不看叫停和接管，只要游戏还在前台、大地图还开着就按一次 Esc，关不掉由调用方提示用户手动关
function Close-RoadMap($force=$false) {
  if (!$camera.open) { return $true }
  if ($force) {
    Get-RoadFrame $live $true
    if (!(Read-RoadRegion $live)) { $camera.open=$false; return $true }
  }
  $guard.Press(27,$force)
  $timer=[Diagnostics.Stopwatch]::StartNew()
  do {
    Get-RoadFrame $live $force
    $frame=[Drawing.Bitmap]::new($live)
    try { $heading=0.; if ([Uia]::TryReadMinimapHeading($frame,[ref]$heading)) { $camera.open=$false; return $true } }
    finally { $frame.Dispose() }
    if (!(Read-RoadRegion $live)) { $camera.open=$false; return $true }
  } while ($timer.Elapsed.TotalSeconds -lt 4)
  return $false
}

function Find-RoadPosition($frameFile,$atlas,$radius,$previous=$null,$nearCut=.76) {
  $frame=[Drawing.Bitmap]::new($frameFile)
  try {
    $point=[Drawing.PointF]::Empty; $score=0.; $heading=0.
    $ok=$false
    if ($null -ne $previous) {
      $ok=[Uia]::TryLocateMinimap($frame,$atlas,$radius,$previous,1.5,[ref]$point,[ref]$score) -and $score -ge $nearCut
    }
    if (!$ok) {
      $ok=[Uia]::TryLocateMinimap($frame,$atlas,$radius,$null,0,[ref]$point,[ref]$score) -and $score -ge .84
    }
    if (!$ok) { return @{ok=$false;score=$score} }
    $known=[Uia]::TryReadMinimapHeading($frame,[ref]$heading)
    return @{ok=$true;x=[double]$point.X;y=[double]$point.Y;score=$score;heading=$(if($known){$heading}else{$null})}
  } finally { $frame.Dispose() }
}

function Build-RoadAtlas($tiles,$output,$area,$scanWidth) {
  $places=[Uia]::StitchMapScreenshots($tiles,$output)
  $image=[Drawing.Bitmap]::new($output)
  try {
    $origins=@{}
    foreach($p in $places.Keys){ $origins[$p]=@($places[$p].X,$places[$p].Y) }
    return @{region=$area;scanWidth=$scanWidth;radius=[math]::Round($scanWidth*309/3840,2);width=$image.Width;height=$image.Height;origins=$origins}
  } finally { $image.Dispose() }
}

function Move-RoadMap($vertical,$distance,$axisSize) {
  # 从不同的地形位置起拖，只有三次在有纹理处确认静止才报到边。
  $before=Join-Path $work 'before.jpg'
  [IO.File]::Copy($live,$before,$true)
  foreach($start in @(@(.48,.48),@(.62,.37),@(.38,.65))) {
    $guard.Check()
    $camera.drags++
    if ($vertical) { $guard.Drag($start[0],$start[1],0,$distance) } else { $guard.Drag($start[0],$start[1],$distance,0) }
    $timer=[Diagnostics.Stopwatch]::StartNew()
    $last=$null; $stable=0; $next=$live; $alternate=Join-Path $work 'moving.jpg'
    try {
      do {
        Get-RoadFrame $next
        $frame=[Drawing.Bitmap]::new($next)
        if ($last) {
          if ([Uia]::RoadFrameDifference($last,$frame) -lt 1.0) { $stable++ } else { $stable=0 }
          $last.Dispose()
        }
        $last=$frame
        if ($stable -ge 2) { break }
        $next=if($next -eq $live){$alternate}else{$live}
        Start-Sleep -Milliseconds 65
      } while ($timer.Elapsed.TotalSeconds -lt 4)
      if ($stable -lt 2) { throw '地图拖动后没有稳定，已停止。' }
      if ($next -ne $live) { [IO.File]::Copy($next,$live,$true) }
      $old=[Drawing.Bitmap]::new($before)
      try { $shift=[Uia]::MeasureRoadDrag($old,$last,$vertical) } finally { $old.Dispose() }
      # terrain：拖完这一屏有没有能拼进去的地形（黑雾里的金线和图标不算）；到边时画面没变，不给
      if ([double]::IsNaN($shift)) { return @{state='fog';shift=0;terrain=([Uia]::RoadTerrainShare($last) -gt 0)} }
      if ([math]::Abs($shift) -gt $axisSize*.012) {
        if ([math]::Sign($shift) -eq [math]::Sign($distance) -or [math]::Abs($shift) -gt $axisSize*.65) { throw '实测拖动方向或重叠量异常，请重新扫图。' }
        return @{state='moved';shift=[math]::Abs($shift);terrain=([Uia]::RoadTerrainShare($last) -gt 0)}
      }
    } finally { if ($last) { $last.Dispose() } }
  }
  return @{state='edge';shift=0}
}

function Invoke-RoadGrid($width,$height,$tiles) {
  $steps=@(); $bounds=@(); $nominal=@()
  [IO.File]::WriteAllText($status,'正在量拖动步长，还没开始拍图')
  foreach($vertical in @($false,$true)) {
    $size=if($vertical){$height}else{$width}
    $probe=[math]::Max(4,[int]($size*.055))
    $sample=Move-RoadMap $vertical (-$probe) $size
    if ($sample.state -ne 'moved') { $sample=Move-RoadMap $vertical $probe $size }
    if ($sample.state -ne 'moved') { throw '角色周围缺少可量步长的地形，请站到已探索区域再扫。' }
    $step=[int][math]::Min($size*.27,$probe*$size*.43/$sample.shift)
    $steps += [math]::Max(2,$step)
    # 每拖一步地图实际挪动的像素；黑雾里量不出位移时按它估
    $nominal += [math]::Max(1,$sample.shift*$steps[-1]/$probe)
    # 连续黑雾无法判边，用客户区跨度限制盲拖。阈值与实测步长共同决定本次采集预算。
    $bounds += [int][math]::Ceiling(5*$size/$nominal[-1])
  }
  $camera.limited=$false
  $terrain=$sample.terrain
  # 黑雾里还画着别的区域的金线、边界和图标，地图能一直往外拖，只靠到边判断会白拖很多次。
  # 所以先拖到起始这一行的西头（到边，或进了没有地形的黑雾），再从起始行往北一行行拍，整行没有地形或到边就退回来往南拍。
  [IO.File]::WriteAllText($status,'正在把地图拖到这一行的西头，还没开始拍图')
  $westEdge=$false
  for($i=0;$i -lt $bounds[0] -and $terrain;$i++) {
    $movement=Move-RoadMap $false $steps[0] $width
    if ($movement.state -eq 'edge') { $westEdge=$true; break }
    $terrain=$movement.terrain
    if ($i+1 -eq $bounds[0]) { $camera.limited=$true }
  }
  $count=0; $maxCol=0; $eastEdge=-1; $row=0; $north=$true; $climbed=0.
  for(;;) {
    # 每行从西头往东拍：有地形之后进了黑雾就停；整行黑的话拍到已知地形的最东一列再多一列；东边到过边就不再拖着确认
    $col=0; $rowTerrain=$false; $east=@()
    for(;;) {
      $count++
      $camera.progress="已拍 $count 张"
      [IO.File]::Copy($live,(Join-Path $tiles "r$($row+$bounds[1])-c$col.jpg"))
      [IO.File]::WriteAllText($status,$camera.progress)
      if ($terrain) { $rowTerrain=$true; $maxCol=[math]::Max($maxCol,$col) }
      elseif ($rowTerrain -or $col -gt $maxCol) { break }
      if ($col -eq $eastEdge) { break }
      if ($col -eq $bounds[0]) { $camera.limited=$true; break }
      $movement=Move-RoadMap $false (-$steps[0]) $width
      if ($movement.state -eq 'edge') { $eastEdge=$col; break }
      $col++; $terrain=$movement.terrain
      $east += $(if ($movement.state -eq 'moved') { $movement.shift } else { $nominal[0] })
    }
    # 拖回西头：西边到过边就按原步数拖，最后一步撞边会被吸收；否则按实际挪的距离折算步数，各行的列才对得齐
    $back=if ($westEdge) { $east.Count } else { [int][math]::Round(($east | Measure-Object -Sum).Sum/$nominal[0]) }
    for($i=0;$i -lt $back;$i++) {
      $movement=Move-RoadMap $false $steps[0] $width
      if ($movement.state -eq 'edge') { break }
      $terrain=$movement.terrain
    }
    $done=$row -ne 0 -and !$rowTerrain
    if (!$done -and [math]::Abs($row) -ge $bounds[1]) { $camera.limited=$true; $done=$true }
    if (!$done) {
      $movement=Move-RoadMap $true $(if ($north) { $steps[1] } else { -$steps[1] }) $height
      if ($movement.state -ne 'edge') {
        $terrain=$movement.terrain
        $row+=$(if ($north) { -1 } else { 1 })
        if ($north) { $climbed+=$(if ($movement.state -eq 'moved') { $movement.shift } else { $nominal[1] }) }
        continue
      }
    }
    if (!$north) { break }
    # 北边拍完，按往北实际挪的距离拖回起始行的下一行
    $north=$false
    $back=[int][math]::Round($climbed/$nominal[1])+1
    for($i=0;$i -lt $back;$i++) {
      $movement=Move-RoadMap $true (-$steps[1]) $height
      if ($movement.state -eq 'edge') { break }
      $terrain=$movement.terrain
    }
    if ($movement.state -eq 'edge') { break }
    $row=1
  }
}

function Write-RoadState($state,$file) {
  $guard.Check()
  $stage=Join-Path $work 'state.new'
  [IO.File]::WriteAllText($stage,($state | ConvertTo-Json -Depth 7 -Compress))
  $guard.Check()
  if ([IO.File]::Exists($file)) { [IO.File]::Replace($stage,$file,[System.Management.Automation.Language.NullString]::Value) }
  else { [IO.File]::Move($stage,$file) }
}

function Get-RoadAnswer($world,$second,$opened,$atlas,$state,$action,$name,$folder,$stateFile) {
  $mini=Find-RoadPosition $world $atlas $state.radius
  # 用打开地图时的正中地形独立定位，避免两帧在没扫到的地形上重复认错同一地点。
  $mapShot=[Drawing.Bitmap]::new($opened)
  $patch=Join-Path $work 'center.png'
  try {
    if (!([Uia]::RoadDefaultZoom($mapShot))) { throw '请把地图缩放条放回正中默认档。' }
    [Uia]::SaveRoadPatch($mapShot,$true,$patch)
  } finally { $mapShot.Dispose() }
  $center=Find-RoadPosition $patch $atlas ($state.scanWidth*.12)
  if (!$center.ok) { return "在「$($state.region)」，地图中心地形对不上。请在已探索区域重试或补扫。" }
  $seed=[Drawing.PointF]::new($center.x,$center.y)
  $position=Find-RoadPosition $second $atlas $state.radius $seed .68
  if (!$position.ok -or [math]::Sqrt([math]::Pow($position.x-$seed.X,2)+[math]::Pow($position.y-$seed.Y,2)) -gt $state.radius*.12 -or
      ($mini.ok -and [math]::Sqrt([math]::Pow($mini.x-$position.x,2)+[math]::Pow($mini.y-$position.y,2)) -gt $state.radius*.30)) {
    return "在「$($state.region)」，小地图与地图中心对不上，无法确认位置。"
  }
  $guard.Check()
  $angle=if ($null -eq $position.heading) {'朝向未认出'} else {"朝向 $($position.heading)°（北为 0°，顺时针）"}
  $trust=if ($mini.ok) {'高'} else {'中（小地图被图标或视野遮住了一部分，靠地图中心核对过）'}
  $reply="在「$($state.region)」($( [int]$position.x ), $( [int]$position.y ))，$angle，可信度$trust，匹配分 $([math]::Round($position.score,3))。"
  if ($action -eq 'remember') {
    $anchor=[guid]::NewGuid().ToString('N')+'.png'
    $image=[Drawing.Bitmap]::new($second)
    try { [Uia]::SaveRoadPatch($image,$false,(Join-Path $folder $anchor)) } finally { $image.Dispose() }
    $existing=@($state.spots | Where-Object {$_ -and $_.name -ceq $name})
    $state.spots=@($state.spots | Where-Object {$_ -and $_.name -cne $name}) + @(@{name=$name;x=$position.x;y=$position.y;version=$state.image;anchor=$anchor})
    Write-RoadState $state $stateFile
    foreach($old in $existing){ [IO.File]::Delete((Join-Path $folder $old.anchor)) }
    return "$reply 已记住「$name」。"
  }
  $spots=@($state.spots | Where-Object {$_ -and (!$name -or $_.name -ceq $name)})
  if($name -and !$spots.Count) { return "$reply 本区域没有记过「$name」。" }
  foreach($spot in $spots) {
    if ($spot.version -ne $state.image) {
      $relocated=Find-RoadPosition (Join-Path $folder $spot.anchor) $atlas $state.radius
      if (!$relocated.ok) { $reply+=" 「$($spot.name)」重扫后对不上，请到原处重新记。"; continue }
      $spot.x=$relocated.x; $spot.y=$relocated.y; $spot.version=$state.image
      Write-RoadState $state $stateFile
    }
    $dx=$spot.x-$position.x; $dy=$spot.y-$position.y
    $distance=[math]::Sqrt($dx*$dx+$dy*$dy)
    if ($distance -lt $state.radius*.05) { $reply+=" 就在「$($spot.name)」附近。"; continue }
    $bearing=([math]::Atan2($dx,-$dy)*180/[math]::PI+360)%360
    $direction=@('北','东北','东','东南','南','西南','西','西北')[[int][math]::Floor(($bearing+22.5)/45)%8]
    $reply+=" 「$($spot.name)」在$direction（方位 $([int]$bearing)°），约 $([math]::Round($distance)) 个地图像素（$([math]::Round($distance/$state.radius,1)) 个小地图半径）。"
  }
  return $reply
}

function Invoke-RoadJob($job) {
  $ErrorActionPreference='Stop'
  $work=$job.work; $flag=Join-Path $work 'active'; $status=Join-Path $work 'progress'
  $live=Join-Path $work 'live.jpg'; $world=Join-Path $work 'world.jpg'; $second=Join-Path $work 'second.jpg'
  $camera=@{open=$false;progress='等待游戏前台';limited=$false;drags=0}
  $guard=$null
  try {
    $knownTitles=@(foreach ($entry in [IO.Directory]::GetDirectories($job.root)) {
      $metadata=Join-Path $entry 'state.json'
      if ([IO.File]::Exists($metadata)) {
        $savedState=[IO.File]::ReadAllText($metadata) | ConvertFrom-Json
        if ($savedState.title) { [pscustomobject]@{area=$savedState.region;path=(Join-Path $entry $savedState.title)} }
      }
    })
    $window=[Uia]::Find('AzurPromilia',$true,[uint32]$job.parent,$true) -split [char]9
    if ($window[0] -ne 'window' -or $window[1] -ine 'AzurPromilia') { throw '没找到蓝色星原：旅谣的窗口。' }
    $handle=[long]$window[3]; $ownerPid=[int]$window[5]
    $timer=[Diagnostics.Stopwatch]::StartNew()
    $waited=$false
    while ([Uia]::FlowWindow($handle,$ownerPid,$flag) -eq 'background' -and $timer.Elapsed.TotalSeconds -lt 60) { $waited=$true; Start-Sleep -Milliseconds 100 }
    if ([Uia]::FlowWindow($handle,$ownerPid,$flag) -eq 'background') { throw '等了 60 秒游戏还没切到前台，还没开始操作' }
    $guard=[Uia+RoadInputGuard]::new($handle,$ownerPid,$flag,$job.parent)
    if ($waited) {
      # 用户刚点完确认、切回游戏，手可能还在动：等到 1.5 秒内没有输入再开始，最多等 9 秒
      for($i=0;$i -lt 6;$i++) {
        Start-Sleep -Milliseconds 1500
        try { $guard.Check(); break } catch {
          if ($i -eq 5 -or $_.Exception.InnerException.Message -notmatch '鼠标|键盘') { throw }
          $guard.Dispose()
          $guard=[Uia+RoadInputGuard]::new($handle,$ownerPid,$flag,$job.parent)
        }
      }
    }
    Get-RoadFrame $world
    $frame=[Drawing.Bitmap]::new($world)
    try {
      $degrees=0.
      if (!([Uia]::TryReadMinimapHeading($frame,[ref]$degrees))) { throw '请先回到游戏大世界，保持小地图可见，再试一次。' }
      $width=$frame.Width; $height=$frame.Height
    } finally { $frame.Dispose() }
    Get-RoadFrame $second
    $area=Open-RoadMap
    if ($area -match '家园') { throw '当前在家园，请先回到野外区域。' }
    $regionKey=[BitConverter]::ToString([Text.Encoding]::UTF8.GetBytes($area)).Replace('-','')
    $folder=Join-Path $job.root $regionKey
    $stateFile=Join-Path $folder 'state.json'
    $state=if ([IO.File]::Exists($stateFile)) { [IO.File]::ReadAllText($stateFile) | ConvertFrom-Json }
    if ($job.action -eq 'scan') {
      $frame=[Drawing.Bitmap]::new($live)
      try { if (!([Uia]::RoadDefaultZoom($frame))) { throw '请把大地图缩放条放回正中默认档再扫。' } } finally { $frame.Dispose() }
      $tiles=Join-Path $work 'tiles'; [void][IO.Directory]::CreateDirectory($tiles)
      $scanTimer=[Diagnostics.Stopwatch]::StartNew()
      Invoke-RoadGrid $width $height $tiles
      $closed=Close-RoadMap
      $shots=@(Get-ChildItem -LiteralPath $tiles -Filter '*.jpg' | Sort-Object Name)
      $votes=@(for($i=0;$i -lt [math]::Min(11,$shots.Count);$i++) {
        $guard.Check()
        $shot=$shots[[int][math]::Floor($i*$shots.Count/[math]::Min(11,$shots.Count))]
        $text=Read-RoadRegion $shot.FullName
        if($text){ [pscustomobject]@{name=$text;file=$shot.FullName} }
      })
      $winner=$votes | Group-Object name | Sort-Object Count -Descending | Select-Object -First 1
      if (!$winner -or $winner.Count -lt 3 -or $winner.Count*2 -le $votes.Count) { throw '多张截图上的区域名不一致，无法保存地图。' }
      $area=$winner.Name
      $folder=Join-Path $job.root ([BitConverter]::ToString([Text.Encoding]::UTF8.GetBytes($area)).Replace('-',''))
      $stateFile=Join-Path $folder 'state.json'
      $state=if ([IO.File]::Exists($stateFile)) { [IO.File]::ReadAllText($stateFile) | ConvertFrom-Json }
      [IO.File]::WriteAllText($status,($camera.progress+'，正在拼图'))
      $candidate=Join-Path $work 'candidate.png'
      $meta=Build-RoadAtlas $tiles $candidate $area $width
      $guard.Check()
      [void][IO.Directory]::CreateDirectory($folder)
      $meta.image=[guid]::NewGuid().ToString('N')+'.png'
      $meta.title='title-'+$meta.image
      $titleSource=[Drawing.Bitmap]::new($winner.Group[0].file)
      try { [Uia]::SaveRoadTitle($titleSource,$true,(Join-Path $folder $meta.title)) } finally { $titleSource.Dispose() }
      $meta.spots=@($state.spots | Where-Object {$_})
      $dest=Join-Path $folder $meta.image
      [IO.File]::Move($candidate,$dest)
      try { Write-RoadState $meta $stateFile } catch { [IO.File]::Delete($dest); throw }
      if($state.image){[IO.File]::Delete((Join-Path $folder $state.image))}
      if($state.title){[IO.File]::Delete((Join-Path $folder $state.title))}
      $note=if($camera.limited){'部分黑雾边界未能确认。'}else{''}
      return "已保存「$area」$($meta.width)×$($meta.height) 的地图，接入 $($meta.origins.Count) 张（拍了 $($shots.Count) 张，拖动 $($camera.drags) 次，用时 $([math]::Floor($scanTimer.Elapsed.TotalMinutes)) 分 $($scanTimer.Elapsed.Seconds) 秒）。$note$(if(!$closed){'大地图没能自动关上，请手动关闭。'})"
    }
    $opened=Join-Path $work 'opened.jpg'
    [IO.File]::Copy($live,$opened)
    $closed=Close-RoadMap
    $manual=if($closed){''}else{' 大地图没能自动关上，请手动关闭。'}
    if (!$state) { return "当前区域没有可确认的底图，请先扫这个区域。$manual" }
    $atlas=[Drawing.Bitmap]::new((Join-Path $folder $state.image))
    try { return (Get-RoadAnswer $world $second $opened $atlas $state $job.action $job.name $folder $stateFile)+$manual }
    finally { $atlas.Dispose() }
  } catch {
    # 取最里面一层的异常文字（守卫的中断原因）；大地图还开着时先试着关一次，关不掉就提示用户手动关
    $reason=$_.Exception
    while($reason.InnerException){$reason=$reason.InnerException}
    if($guard -and $camera.open) { try { [void](Close-RoadMap $true) } catch {} }
    throw ($reason.Message+$(if($camera.open){'；大地图可能还开着，请手动关闭'}))
  } finally {
    if($guard) { $guard.Dispose() }
  }
}
