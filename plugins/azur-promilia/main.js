// 蓝色星原助手：认路扫图（game_map）、自动拾取和开采（game_assist）、换人键。
// 小龙娘主程序在启动时、下载或更新插件后加载这个文件，调用 activate(host)；host 是主程序给的接口：
// config 当前配置（只读），loadSettings / saveSettings 读写插件自己的设置，uiaDir 读界面脚本的工作目录，
// runUia / uiaScript 运行或拼出带 Uia 类（含本插件 game.cs）的 PowerShell，busy 主程序或别的插件正在做的游戏操作，
// confirm 弹确认框，notify 把后台结果告诉用户
const fs = require('fs');
const path = require('path');
const { spawn } = require('child_process');
const { randomBytes } = require('crypto');

let host;
// 插件设置：keyRemap 换人键开关，pickupAllow 默认拾取名单，pickupSeen 见过的物品
let settings;
let keyRemap = null;           // 换人键（2 / 3 / 4 换成 1 / 2 / 3）的 PowerShell 进程
let gameAssist = null;
let roadJob = null;
const ITEM_NAME = /^[\u4e00-\u9fffA-Za-z0-9]{1,12}$/;

// 设置页显示的设置项：checkbox 是开关，list 是空格或逗号分隔的名单
const SETTINGS = [
  { key: 'keyRemap', type: 'checkbox', label: '换人键改成 2 / 3 / 4',
    tip: '键盘 1 键坏了时用：游戏窗口在前台时，按 2 / 3 / 4 当成 1 / 2 / 3（只改主键盘上面那排，小键盘不变）；在游戏里输数字请用小键盘。小龙娘开着才有效',
    adminTip: '小龙娘现在不是以管理员身份运行：游戏是管理员身份运行的话按键改不了，请退出后右键「以管理员身份运行」小龙娘' },
  { key: 'pickupAllow', type: 'list', label: '默认拾取名单',
    tip: '自动拾取时只捡名字里带这些字的东西，空格或逗号分隔，最多 100 种；留空时捡识别到的采集物。也可以直接跟她说「以后也捡金麦」',
    placeholder: '例如 金麦 红果' }
];

function saveSettings() {
  host.saveSettings(settings);
}

// 设置页点保存时调用：校验后保存，换人键开关变了就重启换人键进程；返回空字符串表示成功，否则是错误说明
function applySettings(values) {
  const allow = Array.isArray(values?.pickupAllow) ? [...new Set(values.pickupAllow.map(item => String(item).trim()).filter(Boolean))] : null;
  if (typeof values?.keyRemap !== 'boolean' || !allow) return '设置内容不完整';
  const wrong = allow.find(item => !ITEM_NAME.test(item));
  if (wrong) return `「${wrong}」不是有效物品名：要 1~12 个汉字、字母或数字`;
  if (allow.length > 100) return '默认拾取名单最多 100 种';
  const remapChanged = values.keyRemap !== settings.keyRemap;
  settings = { ...settings, keyRemap: values.keyRemap, pickupAllow: allow };
  saveSettings();
  if (remapChanged) startKeyRemap();
  return '';
}

// 蓝色星原换人键：朋友键盘的 1 键坏了，游戏里又不能改键，游戏窗口在前台时把主键盘的 2 / 3 / 4 换成 1 / 2 / 3（小键盘不动）
// 常驻 PowerShell + C#：低级键盘钩子吞掉原来的键，再发出换好的键；模拟出来的键不再处理，按下时换过的键松开时也照样换
const KEYREMAP_SCRIPT = `
$ProgressPreference = 'SilentlyContinue'
Add-Type -ReferencedAssemblies System.Windows.Forms @"
using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Forms;
public static class KeyRemap {
  delegate IntPtr HookProc(int code, IntPtr w, IntPtr l);
  [StructLayout(LayoutKind.Sequential)] struct KBDLL { public uint vk, scan, flags, time; public IntPtr extra; }
  [StructLayout(LayoutKind.Sequential)] struct MOUSEINPUT { public int dx, dy; public uint data, flags, time; public IntPtr extra; }
  [StructLayout(LayoutKind.Sequential)] struct KEYBDINPUT { public ushort vk, scan; public uint flags, time; public IntPtr extra; }
  [StructLayout(LayoutKind.Explicit)] struct UNION { [FieldOffset(0)] public MOUSEINPUT mi; [FieldOffset(0)] public KEYBDINPUT ki; }
  [StructLayout(LayoutKind.Sequential)] struct INPUT { public uint type; public UNION u; }
  [DllImport("user32.dll", SetLastError = true)] static extern IntPtr SetWindowsHookEx(int id, HookProc proc, IntPtr mod, uint thread);
  [DllImport("user32.dll")] static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr w, IntPtr l);
  [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
  [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
  [DllImport("user32.dll")] static extern uint MapVirtualKey(uint code, uint type);
  [DllImport("user32.dll")] static extern uint SendInput(uint n, INPUT[] inputs, int size);
  [DllImport("kernel32.dll")] static extern IntPtr GetModuleHandle(string name);
  static HookProc proc;
  static IntPtr hook;
  static string game;
  static uint lastPid;
  static bool lastIsGame;
  static bool[] held = new bool[3];
  static IntPtr OnKey(int code, IntPtr w, IntPtr l) {
    if (code >= 0) {
      var k = (KBDLL)Marshal.PtrToStructure(l, typeof(KBDLL));
      bool up = (k.flags & 0x80) != 0;
      if ((k.flags & 0x10) == 0 && k.vk >= 0x32 && k.vk <= 0x34) {
        int i = (int)k.vk - 0x32;
        uint pid; GetWindowThreadProcessId(GetForegroundWindow(), out pid);
        if (pid != lastPid) {
          lastPid = pid;
          try { lastIsGame = string.Equals(Process.GetProcessById((int)pid).ProcessName, game, StringComparison.OrdinalIgnoreCase); } catch { lastIsGame = false; }
        }
        if (up ? held[i] : lastIsGame) {
          held[i] = !up;
          var input = new INPUT { type = 1 };
          input.u.ki.vk = (ushort)(k.vk - 1);
          input.u.ki.scan = (ushort)MapVirtualKey(k.vk - 1, 0);
          input.u.ki.flags = up ? 2u : 0u;
          SendInput(1, new[] { input }, Marshal.SizeOf(typeof(INPUT)));
          return (IntPtr)1;
        }
      }
    }
    return CallNextHookEx(hook, code, w, l);
  }
  public static void Run(string name) {
    game = name;
    proc = OnKey;
    hook = SetWindowsHookEx(13, proc, GetModuleHandle(null), 0);
    Console.WriteLine(hook == IntPtr.Zero ? "fail " + Marshal.GetLastWin32Error() : "ready");
    if (hook != IntPtr.Zero) Application.Run();
  }
}
"@
[KeyRemap]::Run('AzurPromilia')
`;

// 按设置启动或关掉换人键进程
function startKeyRemap() {
  keyRemap?.kill();
  keyRemap = null;
  if (!settings.keyRemap) return;
  const child = keyRemap = spawn('powershell.exe', ['-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass', '-EncodedCommand',
    Buffer.from(KEYREMAP_SCRIPT, 'utf16le').toString('base64')], { windowsHide: true });
  const started = Date.now();
  child.stdout.on('data', chunk => console.log(`[startKeyRemap] ${String(chunk).trim().slice(0, 200)}`));
  child.stderr.on('data', chunk => console.log(`[startKeyRemap] stderr: ${String(chunk).trim().slice(0, 300)}`));
  child.on('exit', code => {
    console.log(`[startKeyRemap] exited, code: ${code}`);
    // 意外退出时过 3 秒重启；刚启动就退出的是脚本本身有问题，不反复重启
    if (keyRemap === child && Date.now() - started > 10000) setTimeout(() => keyRemap === child && startKeyRemap(), 3000);
  });
}


const LOCAL_OCR_SCRIPT = String.raw`
Add-Type -AssemblyName System.Runtime.WindowsRuntime
Add-Type -AssemblyName System.Drawing
$asTask = [WindowsRuntimeSystemExtensions].GetMethods() | Where-Object {
  $_.Name -eq 'AsTask' -and $_.GetParameters().Count -eq 1 -and $_.GetParameters()[0].ParameterType.Name -eq ('IAsyncOperation' + [char]96 + '1')
} | Select-Object -First 1
$waitOcr = {
  param($op, $type)
  $task = $asTask.MakeGenericMethod($type).Invoke($null, @($op))
  if (-not $task.Wait(10000)) { throw 'OCR operation timed out' }
  $task.Result
}
$engineType = [Windows.Media.Ocr.OcrEngine, Windows.Foundation, ContentType = WindowsRuntime]
$decoderType = [Windows.Graphics.Imaging.BitmapDecoder, Windows.Graphics.Imaging, ContentType = WindowsRuntime]
[void][Windows.Globalization.Language, Windows.Globalization, ContentType = WindowsRuntime]
$engine = $engineType::TryCreateFromLanguage((New-Object Windows.Globalization.Language 'zh-Hans-CN'))
$recognizePickup = {
  param($image)
  $file = [IO.File]::OpenRead($image)
  $stream = $bitmap = $null
  try {
    $stream = [System.IO.WindowsRuntimeStreamExtensions]::AsRandomAccessStream($file)
    $decoder = & $waitOcr ($decoderType::CreateAsync($stream)) $decoderType
    $bitmap = & $waitOcr ($decoder.GetSoftwareBitmapAsync()) ([Windows.Graphics.Imaging.SoftwareBitmap])
    & $waitOcr ($engine.RecognizeAsync($bitmap)) ([Windows.Media.Ocr.OcrResult])
  } finally {
    if ($bitmap) { $bitmap.Dispose() }
    if ($stream) { $stream.Dispose() }
    $file.Dispose()
  }
}
`;
const ASSIST_OCR_SCRIPT = LOCAL_OCR_SCRIPT + String.raw`
$selectPickup = {
  param($image, $width, $height, $region, $allow, $shapes)
  $left, $top, $spanX, $spanY = $region
  # 拾取行的物品名在浅色横条上，左侧是蓝色图标。只按 $shapes 里的图标（捡东西是圆环，开采是镐子和斧子），抚摸的手等别的图标不按。
  # 图标的蓝色像素按外框缩成 12×12 的格子，和实机取的形状比，不同的格子不超过 36 才算（实测同类不超过 30，不同类至少 43）。
  $pixels = [Drawing.Bitmap]::new($image)
  try {
    # 提示第一行的位置在各分辨率下都一样（实测 4K、2560×1440、1920×1080）：沿图标和文字之间的一列从 y=0.528 往上下找横条的边，没有横条就不用识别。
    $barX = [int]((0.625 - $left) / $spanX * $width)
    $barTop = [int]((0.528 - $top) / $spanY * $height)
    $barBottom = $barTop
    $p = $pixels.GetPixel($barX, $barTop)
    if ([Math]::Min($p.R, [Math]::Min($p.G, $p.B)) -lt 150) { return }
    while ($barTop -gt 0) {
      $p = $pixels.GetPixel($barX, $barTop - 1)
      if ([Math]::Min($p.R, [Math]::Min($p.G, $p.B)) -lt 150) { break }
      $barTop--
    }
    while ($barBottom -lt $height - 1) {
      $p = $pixels.GetPixel($barX, $barBottom + 1)
      if ([Math]::Min($p.R, [Math]::Min($p.G, $p.B)) -lt 150) { break }
      $barBottom++
    }
    $barHeight = ($barBottom - $barTop + 1) * $spanY / $height
    if ($barHeight -lt 0.028 -or $barHeight -gt 0.044) { return }
    $rowY = $top + $spanY * ($barTop + $barBottom + 1) / 2 / $height
    $x0 = [int]((0.5995 - $left) / $spanX * $width)
    $x1 = [int]((0.6185 - $left) / $spanX * $width)
    $y0 = [Math]::Max(0, [int](($rowY - 0.0145 - $top) / $spanY * $height))
    $y1 = [Math]::Min($height - 1, [int](($rowY + 0.0145 - $top) / $spanY * $height))
    $step = [Math]::Max(1, [int][Math]::Floor(($x1 - $x0) / 36))
    $dots = [Collections.Generic.List[int]]::new()
    $minX = $x1
    $maxX = $x0
    $minY = $y1
    $maxY = $y0
    for ($y = $y0; $y -le $y1; $y += $step) {
      for ($x = $x0; $x -le $x1; $x += $step) {
        $p = $pixels.GetPixel($x, $y)
        if ($p.B - $p.R -ge 20 -and $p.B - $p.G -ge 5 -and $p.R -lt 175) {
          $dots.Add($x)
          $dots.Add($y)
          $minX = [Math]::Min($minX, $x)
          $maxX = [Math]::Max($maxX, $x)
          $minY = [Math]::Min($minY, $y)
          $maxY = [Math]::Max($maxY, $y)
        }
      }
    }
    if ($dots.Count -lt 40) { return }
    $boxW = $maxX - $minX + $step
    $boxH = $maxY - $minY + $step
    $grid = [int[]]::new(144)
    for ($i = 0; $i -lt $dots.Count; $i += 2) {
      $grid[[Math]::Floor(($dots[$i + 1] - $minY) * 12 / $boxH) * 12 + [Math]::Floor(($dots[$i] - $minX) * 12 / $boxW)]++
    }
    $half = $boxW * $boxH / ($step * $step) / 288
    $differ = 144
    foreach ($shape in $shapes) {
      $count = 0
      for ($i = 0; $i -lt 144; $i++) {
        if (($grid[$i] -ge $half) -ne ($shape[$i] -eq '#')) { $count++ }
      }
      $differ = [Math]::Min($differ, $count)
    }
    if ($differ -gt 36) { return }
    $light = 0
    foreach ($x in 0.623, 0.644, 0.667, 0.690, 0.710) {
      foreach ($dy in -0.011, 0.011) {
        $p = $pixels.GetPixel([int](($x - $left) / $spanX * $width), [int](($rowY + $dy - $top) / $spanY * $height))
        if ([Math]::Min($p.R, [Math]::Min($p.G, $p.B)) -ge 175) { $light++ }
      }
    }
    if ($light -lt 7) { return }
    # 整块截图直接识别在低分辨率渲染时会漏字甚至读不到，只裁这一行（上下左右留一点边）识别才稳。
    $row = [Drawing.Rectangle]::FromLTRB([int]((0.615 - $left) / $spanX * $width), [Math]::Max(0, [int](($rowY - 0.029 - $top) / $spanY * $height)),
      [int]((0.80 - $left) / $spanX * $width), [Math]::Min($height, [int](($rowY + 0.029 - $top) / $spanY * $height)))
    $part = $pixels.Clone($row, $pixels.PixelFormat)
    try {
      $part.Save($image + '.png', [Drawing.Imaging.ImageFormat]::Png)
    } finally {
      $part.Dispose()
    }
  } finally {
    $pixels.Dispose()
  }
  $prompt = ((& $recognizePickup ($image + '.png')).Lines.Text -join '') -replace '\s+', ''
  if ($prompt -match '交谈|交涉|交互|对话|聊天|说话|传送|进入|离开|打开|乘坐|查看|阅读|购买|出售|互动|对谈|返回|抚摸|前往|兑换|商店|交易|制作|烹饪|建造|矿场|搭建') { return }
  $match = [regex]::Matches($prompt, '[\u4e00-\u9fffA-Za-z0-9]+') | Sort-Object Length -Descending | Select-Object -First 1
  if (-not $match -or $match.Length -lt 2 -or $match.Length -gt 12) { return }
  $name = $match.Value
  $press = -not $allow.Count
  foreach ($item in $allow) {
    if ($name.IndexOf($item, [StringComparison]::OrdinalIgnoreCase) -ge 0) {
      $press = $true
      break
    }
  }
  [pscustomobject]@{ Name = $name; Press = $press }
}
`;

const ASSIST_SCRIPT = String.raw`
$ErrorActionPreference = 'Stop'
$image = '__IMAGE__'
$flag = '__FLAG__'
$allow = @(__ALLOW__)
$shapes = @(__SHAPES__)
$tab = [char]9
try {
  $window = [Uia]::Find('__PROC__', $true, __SELF__, $true).Split($tab)
  if ($window[0] -ne 'window') {
    [Console]::WriteLine('end' + $tab + '没找到游戏窗口')
    return
  }
  $hwnd = [long]$window[3]
  $owner = [int]$window[5]
  ${ASSIST_OCR_SCRIPT}
  if (-not $engine) {
    [Console]::WriteLine('end' + $tab + '请先安装 Windows 中文光学字符识别语言包')
    return
  }
  [Console]::WriteLine('ready')
  $seen = [Collections.Generic.HashSet[string]]::new()
  $clock = [Diagnostics.Stopwatch]::StartNew()
  $lastPress = -400
  $lastTick = 0
  while ($true) {
    $round = $clock.ElapsedMilliseconds
    if ($round - $lastTick -ge 2000) {
      [Console]::WriteLine('tick')
      $lastTick = $round
    }
    $state = [Uia]::FlowWindow($hwnd, $owner, $flag)
    if ($state -eq 'stopped') { break }
    if ($state -eq 'gone') {
      [Console]::WriteLine('end' + $tab + '游戏窗口已关闭')
      break
    }
    if ($state -eq 'background') { Start-Sleep -Milliseconds 300; continue }
    $shot = [Uia]::Shot($hwnd, $image, 1200, 0.69, 0.53, 0.30, $true, $true).Split($tab)
    if ($shot[0] -ne 'shot') { Start-Sleep -Milliseconds 300; continue }
    $region = [double[]]($shot[5].Split(','))
    $pickup = & $selectPickup $image ([int]$shot[1]) ([int]$shot[2]) $region $allow $shapes
    if ($pickup) {
      if ($seen.Add($pickup.Name)) { [Console]::WriteLine('seen' + $tab + $pickup.Name) }
      if ($pickup.Press -and $clock.ElapsedMilliseconds - $lastPress -ge 400) {
        $lastPress = $clock.ElapsedMilliseconds
        $key = [Uia]::Keys("hwnd:$hwnd", $true, __SELF__, '70', 1, 0, 'press', $owner, $flag)
        if ($key.StartsWith('ok')) { [Console]::WriteLine('press' + $tab + $pickup.Name) }
      }
    }
    $remaining = 150 - ($clock.ElapsedMilliseconds - $round)
    if ($remaining -gt 0) { Start-Sleep -Milliseconds $remaining }
  }
} finally {
  Remove-Item -LiteralPath $image, ($image + '.png') -ErrorAction SilentlyContinue
}
`;

function startGameAssist(proc, allow, mode) {
  const stem = path.join(host.uiaDir, `assist-${randomBytes(8).toString('hex')}`);
  const flag = stem + '.flag';
  const image = stem + '.jpg';
  const quote = value => String(value).replace(/['‘’‚‛]/g, '$&$&');
  const call = ASSIST_SCRIPT.replace(/__(IMAGE|FLAG|ALLOW|SHAPES|PROC|SELF)__/g, (_, key) => ({
    IMAGE: quote(image), FLAG: quote(flag), PROC: quote(proc), SELF: process.pid,
    ALLOW: allow.map(item => `'${quote(item)}'`).join(', '),
    // 提示左侧图标的 12×12 形状：圆环是采集物，镐子是矿，斧子是树
    SHAPES: [
      mode !== 'mine' && "'..#######....##.....###..#.########.#.###.###...#.##...#...##.##...#...##.##..###...#.#########.##....###....##....#......###..#........##......'",
      mode !== 'pickup' && "'......####.....######.....#####.......####.......#####.......######.....###..###....##....###...##.....###..........###..........##...........#.'",
      mode !== 'pickup' && "'......##.........###........#####.......########....########....#######....##.#####...##..#####...##...###...##....##...#...........##..........'"
    ].filter(Boolean).join(', ')
  })[key]);
  let child;
  try {
    const script = "$ProgressPreference = 'SilentlyContinue'; [Console]::OutputEncoding = [Text.Encoding]::UTF8\n" + host.uiaScript(call);
    fs.writeFileSync(flag, '');
    child = spawn('powershell.exe', ['-NoProfile', '-NonInteractive', '-EncodedCommand', Buffer.from(script, 'utf16le').toString('base64')],
      { windowsHide: true, stdio: ['ignore', 'pipe', 'pipe'] });
  } catch (err) {
    fs.rm(flag, { force: true }, err => {
      if (err) console.log(`[startGameAssist] cleanup failed: ${err.message}`);
    });
    console.log(`[startGameAssist] startup failed: ${err.message}`);
    return '没能启动自动拾取识别进程';
  }
  const ready = Promise.withResolvers();
  const done = Promise.withResolvers();
  const job = gameAssist = { child, proc, flag, what: { pickup: '捡东西', mine: '挖矿砍树', both: '捡东西和挖矿砍树' }[mode], count: 0, names: new Map(), stopReason: '', ready: false, done, lastTick: Date.now() };
  job.watchdog = setInterval(() => {
    if (Date.now() - job.lastTick >= 15000) stopGameAssist('拾取识别超时');
  }, 2000);
  let buffer = '';
  let reason = '';
  child.stdout.setEncoding('utf8');
  child.stdout.on('data', chunk => {
    buffer += chunk;
    const lines = buffer.split(/\r?\n/);
    buffer = lines.pop();
    for (const line of lines) {
      const [kind, value] = line.split('\t');
      if (kind === 'ready' || kind === 'tick') {
        job.lastTick = Date.now();
        if (kind === 'ready' && !job.stopReason) {
          job.ready = true;
          ready.resolve(`开始帮你${job.what}了（${allow.length ? `只限：${allow.join('、')}` : '自动识别'}），说「停」可以停下。`);
        }
      } else if (kind === 'seen') {
        if (!job.stopReason && !settings.pickupSeen.includes(value)) {
          settings.pickupSeen = [...settings.pickupSeen, value].slice(-200);
          try {
            saveSettings();
          } catch (err) {
            console.log(`[startGameAssist] save seen items failed: ${err.message}`);
          }
        }
      } else if (kind === 'press') {
        job.count++;
        job.names.set(value, (job.names.get(value) || 0) + 1);
      } else if (kind === 'end') {
        reason = value;
      } else {
        if (kind === 'error') reason = '拾取识别出错';
        console.log(`[startGameAssist] ${line.slice(0, 200)}`);
      }
    }
  });
  child.stderr.setEncoding('utf8').on('data', chunk => console.log(`[startGameAssist] stderr: ${chunk.trim().slice(0, 200)}`));
  child.on('error', err => {
    reason = '拾取识别进程发生错误';
    console.log(`[startGameAssist] ${err.message}`);
  });
  child.on('close', () => {
    clearInterval(job.watchdog);
    clearTimeout(job.killTimer);
    if (gameAssist === job) gameAssist = null;
    for (const file of [flag, image, image + '.png']) {
      try {
        fs.rmSync(file, { force: true });
      } catch (err) {
        console.log(`[startGameAssist] cleanup failed: ${err.message}`);
      }
    }
    const ended = job.stopReason || reason || '拾取识别进程已退出';
    const counts = [...job.names].map(([name, count]) => `${name} ${count} 次`).join('、');
    const result = `帮忙${job.what}停了（${ended}），${job.count ? `一共按了 ${job.count} 次：${counts}` : '一次都没按'}。`;
    ready.resolve(result);
    done.resolve(result);
    host.notify(result, job.ready && ended !== '用户叫停' && ended !== '桌宠退出');
  });
  return ready.promise;
}

function stopGameAssist(reason = '用户叫停') {
  if (!gameAssist) return '';
  const job = gameAssist;
  if (!job.stopReason) {
    job.stopReason = reason;
    clearInterval(job.watchdog);
    try {
      fs.rmSync(job.flag, { force: true });
    } catch (err) {
      console.log(`[stopGameAssist] remove stop flag failed: ${err.message}`);
    }
    // 先让 Uia.Keys 松开 F，识别进程未自行退出时才强制结束。
    job.killTimer = setTimeout(() => job.child.kill(), 2000).unref();
  }
  return job.done.promise;
}

function roadPermission() {
  if (!host.config.toolsEnabled) return '请先打开「让她帮我做事」';
  if (!host.config.screenEnabled) return '请先打开「看屏幕」';
  if (!host.config.uiApps.some(p => p.toLowerCase() === 'azurpromilia')) return '请先授权操作蓝色星原：旅谣（AzurPromilia）';
  if (host.config.screenBlacklist.toLowerCase().split(/[\s,，]+/).includes('azurpromilia')) return 'AzurPromilia 在不看名单里';
  return '';
}

function roadProgress(job) {
  const file = path.join(job.work, 'progress');
  return fs.existsSync(file) ? fs.readFileSync(file, 'utf8') : '正在准备';
}

function stopRoadJob(reason) {
  if (!roadJob) return '当前没有认路任务';
  roadJob.reason = reason;
  fs.rmSync(path.join(roadJob.work, 'active'), { force: true });
  return `已叫停，${roadProgress(roadJob)}。`;
}

async function runGameMap(action, name) {
  if (action === 'stop') return stopRoadJob('用户叫停');
  if (action === 'status') return roadJob ? `认路任务进行中：${roadProgress(roadJob)}` : '当前没有认路任务';
  if (!['scan', 'remember', 'locate'].includes(action)) return '不支持的认路操作';
  const denied = roadPermission();
  if (denied) return denied;
  if (action === 'remember' || name) {
    if (typeof name !== 'string' || !name.trim() || name.trim().length > 32 || /[\x00-\x1f]/.test(name)) return '地点名称请填 1～32 个字';
    name = name.trim();
  }
  if (roadJob || gameAssist || host.busy()) return '已有游戏操作在进行，请先叫停';
  const root = path.join(host.uiaDir, 'maps');
  fs.mkdirSync(root, { recursive: true });
  // 上次桌宠退出时中断的扫图会留下临时目录（里面有几十张截图），这里没有别的认路任务，顺手清掉
  for (const stale of fs.readdirSync(root).filter(entry => entry.startsWith('.work-'))) fs.promises.rm(path.join(root, stale), { recursive: true, force: true }).catch(() => {});
  const job = roadJob = { work: fs.mkdtempSync(path.join(root, '.work-')), reason: '' };
  let watchdog;
  try {
    if (action === 'scan') {
      // 以桌宠窗口为父窗口，对话框会跟着它盖在全屏游戏上面
      const response = await host.confirm({
        type: 'question', title: '扫描游戏大地图', message: '允许小龙娘占用鼠标几分钟，扫描当前区域吗？',
        detail: '请先站在游戏大世界中。确认后切回游戏并松手，移动鼠标、按键、切走或说“停止扫图”都会中断。拼图成功后才替换旧图。',
        buttons: ['取消', '同意并开始扫图'], defaultId: 0, cancelId: 0
      });
      if (response !== 1) return '已取消扫图';
    }
    if (job.reason || roadPermission()) return job.reason || roadPermission();
    fs.writeFileSync(path.join(job.work, 'active'), '');
    const file = path.join(job.work, 'road.ps1');
    fs.copyFileSync(path.join(__dirname, 'road.ps1'), file);
    const payload = Buffer.from(JSON.stringify({ root, work: job.work, action, name, parent: process.pid }), 'utf8').toString('base64');
    const call = LOCAL_OCR_SCRIPT + `\n$ErrorActionPreference='Stop'
$j=[Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('${payload}')) | ConvertFrom-Json
. ([scriptblock]::Create([IO.File]::ReadAllText((Join-Path $j.work 'road.ps1'))))
Invoke-RoadJob $j`;
    watchdog = setTimeout(() => { if (roadJob === job) stopRoadJob('认路操作超时'); }, action === 'scan' ? 18 * 60000 : 120000);
    const finish = async () => {
      try {
        const result = await host.runUia(call, action === 'scan' ? 25 * 60000 : 180000);
        if (!result.startsWith('error\t')) return result;
        // 脚本自己带着中断原因和大地图有没有关上；用户叫停、超时这类桌面这边知道的原因优先说
        const detail = result.slice(6);
        return `${job.reason || detail}（${roadProgress(job)}）。${action === 'scan' ? '本次扫图没有保存，已有的地图不变。' : ''}${job.reason && detail.includes('请手动关闭') ? '大地图没能自动关上，请手动关闭。' : ''}`;
      } catch (err) {
        console.log(`[runGameMap] worker failed: ${err.code || 'error'}`);
        return `认路中断（${job.reason || roadProgress(job)}）。大地图若还开着，请手动关闭。`;
      }
    };
    if (action !== 'scan') return await finish();
    job.background = true;
    void finish().then(result => {
      host.notify(result);
    }).finally(() => {
      clearTimeout(watchdog);
      fs.rmSync(job.work, { recursive: true, force: true });
      if (roadJob === job) roadJob = null;
    });
    return '已同意扫图，请切回游戏并松手。可以随时说“停止扫图”。';
  } finally {
    if (!job.background) {
      clearTimeout(watchdog);
      fs.rmSync(job.work, { recursive: true, force: true });
      if (roadJob === job) roadJob = null;
    }
  }
}

// 她能调用的工具，主程序合进自己的工具列表
const TOOLS = {
  game_assist: {
    description: '在蓝色星原：旅谣里自动按 F 捡东西或开采，两样分开。用户明确说「帮我捡东西」时用 start，mode 填 pickup（只捡采集物，不挖矿不砍树）；'
      + '说「帮我挖矿」「帮我砍树」「帮我开采」时 mode 填 mine（只挖矿和砍树，不捡东西）；两样都要时填 both。start 都要填 confirmed: true。'
      + '说「只捡玉米」时用 start，names 填 ["玉米"]，若已在运行则先 stop 再 start（换 mode 也一样）。说「别捡了」「别挖了」「停」时用 stop。'
      + '问「都能捡什么」时用 list。要增删以后默认的拾取名单时用 allow / remove，改动从下次开始生效。',
    parameters: {
      type: 'object',
      properties: {
        action: { type: 'string', enum: ['start', 'stop', 'allow', 'remove', 'list'] },
        confirmed: { type: 'boolean', description: 'start 时用户是否明确要求自动拾取' },
        names: { type: 'array', items: { type: 'string' }, minItems: 1, maxItems: 100, description: 'start 时仅本次使用的名单，按名称包含匹配。不填就用默认名单，默认名单为空时尝试捡识别到的采集物' },
        name: { type: 'string', description: 'allow / remove 时要增删的默认物品名' },
        mode: { type: 'string', enum: ['pickup', 'mine', 'both'], description: 'start 时做哪样：pickup 只捡采集物（默认），mine 只挖矿和砍树，both 都做' }
      },
      required: ['action']
    },
    run: async ({ action, confirmed, names, name, mode = 'pickup' }) => {
      if (action === 'stop') return await stopGameAssist() || '现在没在帮忙捡东西';
      if (action === 'list') return [
        `默认名单：${settings.pickupAllow.join('、') || '空'}`,
        `见过的物品：${settings.pickupSeen.join('、') || '暂无'}`,
        gameAssist ? `${gameAssist.stopReason ? '正在停止' : '正在拾取'}，已按 ${gameAssist.count} 次` : '当前未开启自动拾取'
      ].join('\n');
      if (action === 'allow' || action === 'remove') {
        name = String(name ?? '').trim();
        if (!ITEM_NAME.test(name)) return '物品名要填 1~12 个汉字、字母或数字';
        const allow = settings.pickupAllow.filter(item => item.toLowerCase() !== name.toLowerCase());
        if (action === 'allow' && allow.length === settings.pickupAllow.length) {
          if (allow.length >= 100) return '默认名单最多保存 100 种';
          settings.pickupAllow = [...allow, name];
          saveSettings();
        } else if (action === 'remove' && allow.length !== settings.pickupAllow.length) {
          settings.pickupAllow = allow;
          saveSettings();
        }
        return `默认拾取名单：${settings.pickupAllow.join('、') || '空'}${gameAssist ? '。当前这轮继续用启动时的名单' : ''}`;
      }
      if (action !== 'start') return `不支持的操作：${action}`;
      if (!['pickup', 'mine', 'both'].includes(mode)) return `不支持的 mode：${mode}`;
      if (confirmed !== true) return '请先确认用户要帮忙捡东西';
      if (gameAssist) return gameAssist.stopReason ? '正在停止自动拾取，稍后再开始' : `已经在帮忙${gameAssist.what}了，要换成别的先 stop`;
      if (roadJob) return '正在认路，请先叫停';
      const busy = host.busy();
      if (busy) return busy;
      if (!host.config.toolsEnabled) return '请先打开「让她帮我做事」';
      if (!host.config.screenEnabled) return '请先打开「看屏幕」';
      const proc = host.config.uiApps.find(p => p.toLowerCase() === 'azurpromilia');
      if (!proc) return '请先授权操作蓝色星原：旅谣（AzurPromilia）';
      if (host.config.screenBlacklist.toLowerCase().split(/[\s,，]+/).includes(proc.toLowerCase())) return `「${proc}」在不看名单里`;
      if (names !== undefined && (!Array.isArray(names) || !names.length || names.length > 100
        || names.some(item => typeof item !== 'string' || !ITEM_NAME.test(item.trim())))) return '请填 1~100 个有效物品名';
      const allow = names === undefined ? [...settings.pickupAllow] : [...new Set(names.map(item => item.trim()))];
      return startGameAssist(proc, allow, mode);
    }
  },
  game_map: {
    description: '蓝色星原认路。用户要扫地图或重扫用 scan，桌面会请用户确认占用鼠标。问我在哪用 locate；记住这里是某地用 remember 和 name；问某地在哪或离多远用 locate 和 name。status 看进度，stop 立即叫停。',
    parameters: { type: 'object', properties: {
      action: { type: 'string', enum: ['scan', 'locate', 'remember', 'status', 'stop'] },
      name: { type: 'string', description: '地点名称，1～32 字' }
    }, required: ['action'] },
    run: async ({ action, name }) => runGameMap(action, name)
  }
};

exports.activate = h => {
  host = h;
  // 第一次加载时从主程序旧配置里接过换人键开关和拾取名单（这些设置原来在主程序里）
  const saved = host.loadSettings();
  const list = value => (Array.isArray(value) ? value.filter(item => typeof item === 'string') : []);
  settings = {
    keyRemap: typeof saved?.keyRemap === 'boolean' ? saved.keyRemap : host.config.azurKeyRemap === true,
    pickupAllow: list(saved ? saved.pickupAllow : host.config.pickupAllow),
    pickupSeen: list(saved ? saved.pickupSeen : host.config.pickupSeen)
  };
  if (!saved) saveSettings();
  startKeyRemap();
  return {
    tools: TOOLS,
    settings: () => SETTINGS.map(field => ({ ...field, value: settings[field.key] })),
    applySettings,
    // 主程序跑流程、连按前问一下：这边在做游戏操作时返回原因
    busy: () => (roadJob ? '正在认路，请先叫停' : gameAssist ? '正在帮忙捡东西，请先叫停' : ''),
    // 用户直接说「停」这类话时不用问模型，马上叫停；不是叫停这边的任务返回 null
    quickStop: text => {
      if (roadJob && /^(?:小龙娘[，,\s]*)?(?:请|先)?(?:停(?:止|下|一下|掉)?(?:扫图|扫地图|认路)?|别扫了|不要再扫了|stop)[吧了！!。.\s]*$/i.test(text)) {
        return Promise.resolve(stopRoadJob('用户叫停'));
      }
      if (gameAssist && /^(?:小龙娘[，,\s]*)?(?:请|先|快)?(?:停(?:止|下|一下|了|掉)?(?:自动)?(?:拾取|捡东西|挖矿|砍树|开采)?|(?:别|不要|不用)(?:再)?(?:捡(?:东西)?|挖(?:矿)?|砍(?:树)?|采|开采)|stop)[吧了！!。.\s]*$/i.test(text)) {
        return stopGameAssist();
      }
      return null;
    },
    // 拼进系统提示的当前状态
    prompt: () => [
      gameAssist && !gameAssist.stopReason && `你正在后台帮用户在「${gameAssist.proc}」里自动${gameAssist.what}（已按 ${gameAssist.count} 次），用户叫停时用 game_assist 的 stop。`,
      roadJob?.background && `你正在后台扫游戏大地图（${roadProgress(roadJob)}），用户问进度用 game_map 的 status，叫停用 stop。`
    ].filter(Boolean),
    // 主程序保存配置后调用：操作或看屏幕权限关掉时停下
    configChanged: () => {
      const config = host.config;
      if (roadJob && roadPermission()) stopRoadJob('游戏的操作或看屏幕权限已关闭');
      if (gameAssist && (!config.toolsEnabled || !config.screenEnabled || !config.uiApps.includes(gameAssist.proc)
        || config.screenBlacklist.toLowerCase().split(/[\s,，]+/).includes(gameAssist.proc.toLowerCase()))) stopGameAssist('软件的操作或看屏幕权限已关闭');
    },
    // 桌宠退出、插件更新或删除时调用：叫停认路，等拾取进程松开 F，关掉换人键
    dispose: async reason => {
      if (roadJob) stopRoadJob(reason);
      keyRemap?.kill();
      keyRemap = null;
      if (gameAssist) await stopGameAssist(reason);
    }
  };
};
