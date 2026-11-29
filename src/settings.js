const FIELDS = ['apiKey', 'baseURL', 'proxy', 'model', 'maxHistory', 'sizeLevel', 'walkEnabled', 'freePlace', 'pinGPT', 'topOnFullscreen', 'displayId', 'typeEnabled', 'gazeEnabled', 'edgePeekEnabled', 'windowPerchEnabled', 'selfFeedEnabled', 'voiceEnabled', 'voiceVolume',
  'petName', 'userName', 'personality', 'replyStyle', 'memoryEnabled', 'memories', 'proactiveEnabled', 'aboutMe', 'windowAware', 'voiceInputEnabled', 'voiceInputKey', 'voiceInputKeyLabel',
  'wakeEnabled', 'wakeWord', 'wakeKeyword', 'followUpEnabled', 'followUpSeconds',
  'screenEnabled', 'visionModel', 'screenBlacklist', 'toolsEnabled',
  'dshEnabled', 'dshPath', 'dshModel', 'dshWorkDir', 'topLevel', 'azurKeyRemap'];

(async () => {
  const config = await petAPI.getConfig();
  // 多块屏幕时才显示活动屏幕选项
  const screens = await petAPI.listScreens();
  document.getElementById('displayRow').hidden = screens.length < 2;
  document.getElementById('displayId').replaceChildren(new Option('不限制（跟随所在屏幕）', ''),
    ...screens.map((d, i) => new Option(`屏幕 ${i + 1}${d.primary ? '（主屏）' : ''} ${d.width}×${d.height}`, d.id)));
  for (const key of FIELDS) {
    const el = document.getElementById(key);
    if (el.type === 'checkbox') {
      el.checked = config[key];
    } else {
      el.value = config[key];
    }
  }
  showTopLevel();
  document.getElementById('azurKeyRemap').dispatchEvent(new Event('change'));
  uiApps = config.uiApps;
  appNotes = config.appNotes;
  appGuides = config.appGuides;
  appFlows = config.appFlows;
  showUiApps();
  if (config.apiKey) loadModels();
  // 读完配置才能保存，否则空表单会把配置覆盖掉
  document.getElementById('save').disabled = false;
})().catch(err => {
  console.error(`[settings] load config failed: ${err.message}`);
  document.getElementById('save').textContent = `读取配置失败，不能保存：${err.message}`;
});

document.getElementById('save').addEventListener('click', async () => {
  const config = {};
  for (const key of FIELDS) {
    const el = document.getElementById(key);
    if (el.type === 'checkbox') {
      config[key] = el.checked;
    } else if (['number', 'range'].includes(el.type)) {
      // 数字框清空时不提交，免得变成 0（记忆条数为 0 会清空对话记录）
      if (el.value === '') continue;
      config[key] = Number(el.value);
    } else {
      config[key] = el.value.trim();
    }
  }
  await petAPI.saveConfig(config);
  window.close();
});

const modelSelect = document.getElementById('modelSelect');
const modelStatus = document.getElementById('modelStatus');

modelSelect.addEventListener('change', () => {
  if (modelSelect.value) document.getElementById('model').value = modelSelect.value;
});
const visionModelSelect = document.getElementById('visionModelSelect');
visionModelSelect.addEventListener('change', () => {
  document.getElementById('visionModel').value = visionModelSelect.value;
});
document.getElementById('loadModels').addEventListener('click', loadModels);
document.getElementById('apiKey').addEventListener('change', loadModels);
document.getElementById('proxy').addEventListener('change', loadModels);

// 用当前填写的 API Key 和地址读取可用模型，填入下拉框
async function loadModels() {
  const apiKey = document.getElementById('apiKey').value.trim();
  const baseURL = document.getElementById('baseURL').value.trim();
  if (!apiKey) {
    modelStatus.textContent = '请先填写 API Key';
    return;
  }
  modelStatus.textContent = '读取中…';
  const proxy = document.getElementById('proxy').value.trim();
  const { models, error } = await petAPI.listModels(apiKey, baseURL, proxy);
  if (error) {
    modelStatus.textContent = `读取失败：${error}`;
    return;
  }
  const current = document.getElementById('model').value.trim();
  modelSelect.replaceChildren(...models.map(id => new Option(id, id, false, id === current)));
  if (!models.includes(current)) modelSelect.prepend(new Option('— 选择模型 —', '', true, true));
  const vision = document.getElementById('visionModel').value.trim();
  const dsh = document.getElementById('dshModel').value.trim();
  dshModelSelect.replaceChildren(new Option('— 用聊天模型 —', '', false, !dsh), ...models.map(id => new Option(id, id, false, id === dsh)));
  visionModelSelect.replaceChildren(new Option('— 用聊天模型 —', '', false, !vision), ...models.map(id => new Option(id, id, false, id === vision)));
  modelStatus.textContent = `共 ${models.length} 个可用模型`;
}

petAPI.getVersion().then(version => {
  document.getElementById('version').textContent = `当前版本：v${version}`;
});
document.getElementById('checkUpdate').addEventListener('click', () => petAPI.checkUpdate());
document.getElementById('releases').addEventListener('click', () => petAPI.openReleases());

// 人设与记忆、她能做什么各在单独一页，点入口按钮进入，返回回到主设置；保存按钮各页共用
for (const [id, page] of [['openPersona', 'personaPage'], ['openAbility', 'abilityPage'], ['closePersona', 'mainPage'], ['closeAbility', 'mainPage']]) {
  document.getElementById(id).addEventListener('click', () => {
    for (const p of ['mainPage', 'personaPage', 'abilityPage']) document.getElementById(p).hidden = p !== page;
    scrollTo(0, 0);
  });
}

// 语音识别模型：显示是否已下载，下载中显示进度（关掉设置窗口再打开也能看到）
const asrStatus = document.getElementById('asrStatus');
petAPI.asrStatus().then(text => { asrStatus.textContent = text; });
petAPI.on('asr:progress', text => { asrStatus.textContent = text; });
document.getElementById('asrDownload').addEventListener('click', async () => {
  asrStatus.textContent = await petAPI.asrDownload();
});
document.getElementById('asrDelete').addEventListener('click', async () => {
  if (!confirm('删除语音识别模型？之后要用语音输入需要重新下载')) return;
  asrStatus.textContent = await petAPI.asrDelete();
});

// 录制语音输入快捷键：点输入框后按键，记下虚拟键码（逗号分隔，组合键时都要按住）和显示名称；Esc 取消
// 单独按 Ctrl/Shift/Alt/Win 时只记按下的那一侧，和别的键一起按时修饰键不分左右
const keyLabel = document.getElementById('voiceInputKeyLabel');
keyLabel.addEventListener('keydown', e => {
  e.preventDefault();
  // 中文输入法开着时拿不到真实键码
  if (e.key === 'Escape' || e.keyCode === 229) {
    keyLabel.blur();
    return;
  }
  const sides = { Control: ['Ctrl', 0xA2, 0xA3], Shift: ['Shift', 0xA0, 0xA1], Alt: ['Alt', 0xA4, 0xA5], Meta: ['Win', 0x5B, 0x5C] }[e.key];
  if (sides) {
    document.getElementById('voiceInputKey').value = String(sides[e.location === 2 ? 2 : 1]);
    keyLabel.value = `${e.location === 2 ? '右' : '左'} ${sides[0]}`;
    return;
  }
  const mods = [[e.ctrlKey, 17, 'Ctrl'], [e.shiftKey, 16, 'Shift'], [e.altKey, 18, 'Alt']].filter(m => m[0]);
  document.getElementById('voiceInputKey').value = [...mods.map(m => m[1]), e.keyCode].join(',');
  const symbols = { Period: '.', Comma: ',', Slash: '/', Backslash: '\\', Semicolon: ';', Quote: "'", BracketLeft: '[', BracketRight: ']', Minus: '-', Equal: '=', Backquote: '`',
    ArrowUp: '↑', ArrowDown: '↓', ArrowLeft: '←', ArrowRight: '→', Space: '空格' };
  keyLabel.value = [...mods.map(m => m[2]), symbols[e.code] || e.code.replace(/^Key|^Digit/, '').replace(/^Numpad/, '小键盘 ')].join(' + ');
});

// 设置页开着时后台整理了长期记忆，同步显示新的记忆，免得保存时用旧内容覆盖；正在编辑时不动
petAPI.on('config:changed', newConfig => {
  const memories = document.getElementById('memories');
  if (document.activeElement !== memories) memories.value = newConfig.memories;
  uiApps = newConfig.uiApps;
  appNotes = newConfig.appNotes;
  appGuides = newConfig.appGuides;
  appFlows = newConfig.appFlows;
  showUiApps();
});

// DSH 连接：自动查找 DeepSeek Harness.exe，填进路径框
document.getElementById('dshDetect').addEventListener('click', async () => {
  const status = document.getElementById('dshStatus');
  status.textContent = '查找中…';
  const exe = await petAPI.detectDsh();
  if (exe) document.getElementById('dshPath').value = exe;
  status.textContent = exe ? '找到了' : '没找到，请手动填写 DeepSeek Harness.exe 的完整路径';
});
const dshModelSelect = document.getElementById('dshModelSelect');
dshModelSelect.addEventListener('change', () => {
  document.getElementById('dshModel').value = dshModelSelect.value;
});

// 置顶档位滑块：拉动时显示这一档的说明
const topLevel = document.getElementById('topLevel');
const showTopLevel = () => {
  document.getElementById('topLevelLabel').textContent = ['低：平时会被别的窗口盖住，点她才到最前面', '中：置顶，被别的软件抢走置顶时马上夺回来',
    '高：强制置顶，全屏时也显示，鼠标点不到她（右键菜单也打不开），只能用语音、托盘菜单或这里调回'][topLevel.value];
};
topLevel.addEventListener('input', showTopLevel);

// 允许她操作的软件：小框里显示个数，点「管理」弹出列表，撤销马上生效（不用点保存）
let uiApps = [];
let appNotes = {};             // 她记下的每个软件的操作经验，显示在软件名下面
let appGuides = {};            // 她记下的游戏玩法笔记，显示在经验下面
let appFlows = {};
const uiAppsDialog = document.getElementById('uiAppsDialog');
function showUiApps() {
  document.getElementById('uiAppsCount').textContent = uiApps.length ? `已允许 ${uiApps.length} 个软件` : '还没有允许过软件';
  const list = document.getElementById('uiAppsList');
  list.replaceChildren(...uiApps.map(proc => {
    const row = document.createElement('div');
    row.className = 'row app-row';
    const name = document.createElement('span');
    name.textContent = proc;
    if (appNotes[proc] || appGuides[proc]) {
      const note = document.createElement('div');
      note.className = 'tip';
      note.textContent = [appNotes[proc], appGuides[proc] && `玩法笔记：${appGuides[proc]}`].filter(Boolean).join('\n');
      note.style.whiteSpace = 'pre-wrap';
      name.append(note);
    }
    for (const flowName of Object.keys(Object.hasOwn(appFlows, proc) ? appFlows[proc] : {})) {
      const flow = document.createElement('div');
      flow.className = 'row app-row';
      const label = document.createElement('span');
      label.textContent = flowName;
      const remove = document.createElement('button');
      remove.className = 'small';
      remove.type = 'button';
      remove.textContent = '删除流程';
      remove.addEventListener('click', async () => {
        remove.disabled = true;
        try {
          await petAPI.deleteAppFlow(proc, flowName);
        } finally {
          remove.disabled = false;
        }
      });
      flow.append(label, remove);
      name.append(flow);
    }
    const revoke = document.createElement('button');
    revoke.className = 'small';
    revoke.type = 'button';
    revoke.textContent = '撤销';
    revoke.addEventListener('click', async () => {
      uiApps = await petAPI.revokeUiApp(proc);
      showUiApps();
    });
    row.append(name, revoke);
    return row;
  }));
  if (!uiApps.length) list.innerHTML = '<div class="row app-row"><span class="tip">没有</span></div>';
}
document.getElementById('uiAppsOpen').addEventListener('click', () => uiAppsDialog.showModal());
document.getElementById('uiAppsClose').addEventListener('click', () => uiAppsDialog.close());

const browserStatus = document.getElementById('browserStatus');
petAPI.on('browser:connected', connected => {
  browserStatus.textContent = connected ? '已连接' : '没连上';
});
petAPI.browserStatus().then(({ connected, folder }) => {
  browserStatus.textContent = connected ? '已连接' : '没连上';
  document.getElementById('browserFolder').textContent = folder;
});
document.getElementById('browserOpenFolder').addEventListener('click', async () => {
  const error = await petAPI.openBrowserFolder();
  document.getElementById('browserFolderError').textContent = error ? '没能打开扩展文件夹：' + error : '';
});
document.getElementById('browserInstall').addEventListener('click', async () => {
  const error = await petAPI.installBrowserExtension();
  document.getElementById('browserFolderError').textContent = error
    || '已打开扩展页，文件夹路径已复制：打开「开发人员模式」→「加载解压缩的扩展」→ 在地址栏粘贴路径，回车后点「选择文件夹」';
});

// 自定义唤醒词：改了字就要重新录音适配；录 3 遍、每遍 2.5 秒，交给主进程试灵敏度，没适配上就清空，只用默认唤醒词
const wakeWord = document.getElementById('wakeWord');
const wakeKeyword = document.getElementById('wakeKeyword');
const wakeStatus = document.getElementById('wakeStatus');
wakeWord.addEventListener('input', () => {
  wakeKeyword.value = '';
  wakeStatus.textContent = wakeWord.value.trim() ? '改了唤醒词，点「录音适配」才会生效' : '';
});
document.getElementById('wakeTest').addEventListener('click', async e => {
  const text = wakeWord.value.trim();
  if (!text) {
    wakeStatus.textContent = '先填一个唤醒词';
    return;
  }
  e.target.disabled = true;
  let stream;
  try {
    stream = await navigator.mediaDevices.getUserMedia({ audio: { channelCount: 1, echoCancellation: true, noiseSuppression: true, autoGainControl: false } });
    const recordings = [];
    for (let i = 1; i <= 3; i++) {
      wakeStatus.textContent = `第 ${i} / 3 遍：现在喊「${text}」`;
      const audio = new AudioContext({ sampleRate: 16000 });
      const node = audio.createScriptProcessor(4096, 1, 1);
      const chunks = [];
      node.onaudioprocess = ev => chunks.push(ev.inputBuffer.getChannelData(0).slice());
      audio.createMediaStreamSource(stream).connect(node);
      node.connect(audio.destination);
      await new Promise(resolve => setTimeout(resolve, 2500));
      await audio.close();
      const samples = new Float32Array(chunks.reduce((n, c) => n + c.length, 0));
      chunks.reduce((offset, c) => (samples.set(c, offset), offset + c.length), 0);
      recordings.push(samples);
      wakeStatus.textContent = '好，歇一下……';
      await new Promise(resolve => setTimeout(resolve, 800));
    }
    wakeStatus.textContent = '适配中……';
    const { keyword, error } = await petAPI.wakeTest(text, recordings);
    wakeKeyword.value = keyword || '';
    if (!keyword) wakeWord.value = '';
    wakeStatus.textContent = error || '适配好了，点「保存」后生效';
  } catch (err) {
    wakeStatus.textContent = `打不开麦克风：${err.message}`;
  } finally {
    stream?.getTracks().forEach(t => t.stop());
    e.target.disabled = false;
  }
});

// 蓝色星原换人键：勾上时查一下是不是管理员身份，不是就提示
const azurKeyRemap = document.getElementById('azurKeyRemap');
azurKeyRemap.addEventListener('change', async () => {
  document.getElementById('azurKeyRemapAdmin').hidden = !azurKeyRemap.checked || await petAPI.isAdmin();
});
