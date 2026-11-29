const BRIDGE_URL = 'ws://127.0.0.1:47321';
const RECONNECT_ALARM = 'pet-browser-reconnect';
// 支付、银行、浏览器内置页和扩展商店不读取、不操作；网址里不带 bank、pay 的国内银行（建行、中行、民生等）和云闪付按域名拦。
const BLOCKED_URL = /^(?!https?:\/\/)|pay|bank|wallet|checkout|cashier|^https?:\/\/(?:(?:microsoftedge\.microsoft\.com\.?(?::\d+)?\/addons|chrome\.google\.com\.?(?::\d+)?\/webstore)(?:[/?#]|$)|chromewebstore\.google\.com\.?(?::\d+)?(?:[/?#]|$))|^https?:\/\/(?:[^/?#]*[.@])?(?:ccb\.com|boc\.cn|icbc\.com|abchina\.com|cmbchina\.com|psbc\.com|95559\.com|cmbc\.com|cib\.com|spdb\.com|cgbchina\.com|hxb\.com|bosc\.cn|95516\.com)(?:\.cn)?\.?(?::\d+)?(?:[/?#]|$)/i;
const BLOCKED_PAGE = '这个页面不让我碰';
const ACTIVE_TAB = { active: true, lastFocusedWindow: true };

let socket;
let closePreview;
let bridgeKey;
try {
  // 桌宠将本机配对密钥写到设置页提供的扩展目录。
  importScripts('bridge-key.js');
  const bytes = Uint8Array.from(self.browserBridgeKey.match(/../g), pair => parseInt(pair, 16));
  bridgeKey = crypto.subtle.importKey('raw', bytes, { name: 'HMAC', hash: 'SHA-256' }, false, ['sign', 'verify']);
} catch (err) {
  console.log('[connect] browser pairing key unavailable');
}

async function connect() {
  if (!bridgeKey || socket) return;
  // 桌宠启动时会把新版扩展文件复制过来，磁盘上的版本号变了就自动重新加载
  try {
    const { version } = await (await fetch(chrome.runtime.getURL('manifest.json'), { cache: 'no-store' })).json();
    if (version !== chrome.runtime.getManifest().version) {
      chrome.runtime.reload();
      return;
    }
  } catch (err) {
    console.log('[connect] cannot check extension version: ' + err.message);
  }
  if (socket) return;
  const ws = new WebSocket(BRIDGE_URL);
  socket = ws;
  let ready = false;
  let heartbeat;
  const clientNonce = crypto.randomUUID();
  const authTimeout = setTimeout(() => ws.close(), 5000);
  ws.onopen = () => ws.send(JSON.stringify({ hello: clientNonce }));
  ws.onclose = ({ code }) => {
    clearTimeout(authTimeout);
    clearInterval(heartbeat);
    if (socket !== ws) return;
    socket = undefined;
    closePreview = undefined;
    if (code === 4000 && ready) {
      // 另一浏览器接管后停止抢占，重新启用扩展或启动浏览器可再连接。
      chrome.alarms.clear(RECONNECT_ALARM);
    } else {
      setTimeout(connect, 3000);
    }
  };
  ws.onmessage = async ({ data }) => {
    let message;
    try {
      message = JSON.parse(data);
    } catch {
      ws.close();
      return;
    }
    if (!ready) {
      const { nonce, proof } = message || {};
      if (typeof nonce !== 'string' || !/^[0-9a-f]{64}$/.test(nonce)
        || typeof proof !== 'string' || !/^[0-9a-f]{64}$/.test(proof)) {
        ws.close();
        return;
      }
      const key = await bridgeKey;
      const encode = new TextEncoder();
      const challenge = clientNonce + ':' + nonce;
      const signature = Uint8Array.from(proof.match(/../g), pair => parseInt(pair, 16));
      if (!await crypto.subtle.verify('HMAC', key, signature, encode.encode('desktop:' + challenge))) {
        ws.close();
        return;
      }
      const signed = await crypto.subtle.sign('HMAC', key, encode.encode('extension:' + challenge));
      if (ws.readyState !== WebSocket.OPEN) return;
      clearTimeout(authTimeout);
      ready = true;
      ws.send(JSON.stringify({ proof: Array.from(new Uint8Array(signed), byte => byte.toString(16).padStart(2, '0')).join('') }));
      heartbeat = setInterval(() => ws.send('{"ping":true}'), 20000);
      return;
    }
    if (message?.pong === true || !Number.isSafeInteger(message?.id)) return;
    const { id, cmd, args } = message;
    let response;
    try {
      response = { id, ok: true, result: await runCommand(cmd, args || {}) };
    } catch (err) {
      response = { id, ok: false, error: err.message };
    }
    if (ws.readyState === WebSocket.OPEN) ws.send(JSON.stringify(response));
  };
  if (!await chrome.alarms.get(RECONNECT_ALARM)) {
    await chrome.alarms.create(RECONNECT_ALARM, { periodInMinutes: 0.5 });
  }
}

chrome.alarms.onAlarm.addListener(alarm => {
  if (alarm.name === RECONNECT_ALARM) connect();
});
chrome.runtime.onStartup.addListener(connect);
chrome.runtime.onInstalled.addListener(connect);
connect();

function allowedUrl(url) {
  return typeof url === 'string' && !BLOCKED_URL.test(url);
}

async function runCommand(cmd, args) {
  const { action, text, confirmed, tab: tabId, url, site } = args;
  if (cmd === 'read' && args.what === 'tabs') {
    const tabs = await chrome.tabs.query({});
    const rows = tabs.filter(tab => allowedUrl(tab.url)).map(tab =>
      tab.id + ' ' + (tab.title || '无标题') + ' ' + tab.url
      + (tab.active ? '（活动）' : '') + (tab.audible ? '（正在出声）' : ''));
    return rows.join('\n') || '没有可读取的标签页';
  }

  if (cmd === 'tab') {
    if (action === 'open') {
      let target;
      try { target = new URL(url); } catch { return '请输入 http 或 https 网址'; }
      if (!['http:', 'https:'].includes(target.protocol)) return '只支持打开 http 或 https 网址';
      if (!allowedUrl(target.href)) return BLOCKED_PAGE;
      const tab = await chrome.tabs.create({ url: target.href });
      return '已打开标签页 ' + tab.id + '：' + target.href;
    }
    if (action === 'switch') {
      if (!Number.isInteger(tabId)) return '请指定 browser_read 的标签页编号';
      const tab = await chrome.tabs.get(tabId);
      if (!allowedUrl(tab.url) || (tab.pendingUrl && !allowedUrl(tab.pendingUrl))) return BLOCKED_PAGE;
      await chrome.tabs.update(tab.id, { active: true });
      await chrome.windows.update(tab.windowId, { focused: true });
      return '已切换到标签页 ' + tab.id + '「' + (tab.title || '无标题') + '」';
    }

    let candidates;
    if (action === 'close') {
      const tab = Number.isInteger(tabId) ? await chrome.tabs.get(tabId) : (await chrome.tabs.query(ACTIVE_TAB))[0];
      if (!tab) return '找不到要关闭的标签页';
      if (!allowedUrl(tab.url) || (tab.pendingUrl && !allowedUrl(tab.pendingUrl))) return BLOCKED_PAGE;
      candidates = [tab];
    } else if (action === 'close_site' || action === 'close_duplicates') {
      const tabs = (await chrome.tabs.query({})).filter(tab => allowedUrl(tab.url) && !tab.pendingUrl);
      if (action === 'close_site') {
        let host;
        try {
          const target = new URL(/^https?:\/\//i.test(site || '') ? site : 'https://' + site);
          if (target.username || target.password || target.pathname !== '/' || target.search || target.hash) return '请填写网站域名，例如 example.com';
          host = target.hostname;
        } catch { return '请填写网站域名，例如 example.com'; }
        if (!site || !host) return '请填写网站域名，例如 example.com';
        candidates = tabs.filter(tab => {
          const hostname = new URL(tab.url).hostname;
          return hostname === host || hostname.endsWith('.' + host);
        });
      } else {
        const seen = new Set();
        candidates = tabs.sort((a, b) => Number(b.active) - Number(a.active) || a.id - b.id).filter(tab => {
          if (seen.has(tab.url)) return true;
          seen.add(tab.url);
          return false;
        });
      }
    } else {
      return '不支持的标签页操作';
    }
    if (!candidates.length) return '没有符合条件的标签页';
    const signature = JSON.stringify([action, candidates.map(tab => [tab.id, tab.url, tab.pendingUrl]).sort((a, b) => a[0] - b[0])]);
    if (confirmed !== true || closePreview !== signature) {
      closePreview = signature;
      return '还没关，先问用户是否关闭这些标签页，用户同意后再调用并把 confirmed 填 true：\n'
        + candidates.map(tab => tab.id + '「' + (tab.title || '无标题') + '」 ' + tab.url).join('\n');
    }
    closePreview = undefined;
    await chrome.tabs.remove(candidates.map(tab => tab.id));
    return '已关闭 ' + candidates.length + ' 个标签页';
  }

  if (cmd === 'bookmark' && action === 'search') {
    if (!args.query?.trim()) return '请填写要搜索的关键词';
    const results = (await chrome.bookmarks.search(args.query.trim())).filter(item => allowedUrl(item.url)).slice(0, 10);
    return results.map(item => (item.title || '无标题') + ' ' + item.url).join('\n') || '没找到匹配的书签';
  }

  const tab = cmd === 'media' && Number.isInteger(tabId)
    ? await chrome.tabs.get(tabId) : (await chrome.tabs.query(ACTIVE_TAB))[0];
  if (!tab) return '找不到活动标签页';
  if (!allowedUrl(tab.url) || (tab.pendingUrl && !allowedUrl(tab.pendingUrl))) return BLOCKED_PAGE;
  const target = { tabId: tab.id };
  const rules = [BLOCKED_URL.source, tab.url];
  const run = (func, parameters, frameTarget = target) => chrome.scripting.executeScript({
    target: frameTarget, func, args: parameters
  });

  if (cmd === 'read' && args.what === 'page') {
    const readId = crypto.randomUUID();
    const [{ documentId, result }] = await run(pageCommand, [rules, 'read', { max: args.max, readId }]);
    if (typeof result === 'string') return result;
    return { tabId: tab.id, documentId, readId, ...result };
  }
  if (cmd === 'read' && args.what === 'selection') {
    const frames = await run(pageCommand, [rules, 'selection', {}], { ...target, allFrames: true });
    const main = frames.find(frame => frame.frameId === 0);
    if (main?.result === BLOCKED_PAGE) return BLOCKED_PAGE;
    const max = Math.min(12000, Math.max(1, Math.floor(args.max) || 4000));
    return frames.map(frame => frame.result).filter(result => result && result !== BLOCKED_PAGE)
      .join('\n').slice(0, max) || '用户没有选中文字';
  }
  if (cmd === 'act') {
    const { cache } = args;
    if (!cache || cache.tabId !== tab.id || cache.url !== tab.url) return '标签页变了，先用 browser_read 重新读一下页面';
    let result;
    try {
      ([{ result }] = await run(pageCommand, [rules, 'act', { ...args, readId: cache.readId }], { ...target, documentIds: [cache.documentId] }));
    } catch (err) {
      if (!allowedUrl((await chrome.tabs.get(tab.id).catch(() => null))?.url)) return '标签页已关闭或变成了受保护页面';
      return '页面变了或无法操作，先用 browser_read 重新读一下页面';
    }
    if (typeof result === 'string') return result;
    await new Promise(resolve => setTimeout(resolve, 1000));
    const after = await chrome.tabs.get(tab.id).catch(() => null);
    if (!after) return result.done + '；原标签页已关闭';
    if (!allowedUrl(after.url) || (after.pendingUrl && !allowedUrl(after.pendingUrl))) return result.done + '；已转到受保护页面';
    return result.done + (after.url !== tab.url || after.title !== tab.title
      ? '；现在是「' + (after.title || '无标题') + '」 ' + after.url : '；标题和网址没变');
  }
  if (cmd === 'nav') {
    if (action === 'back') await chrome.tabs.goBack(tab.id);
    else if (action === 'forward') await chrome.tabs.goForward(tab.id);
    else if (action === 'reload') await chrome.tabs.reload(tab.id);
    else return (await run(pageCommand, [rules, 'nav', { action, text }]))[0].result;
    return { back: '已后退', forward: '已前进', reload: '已刷新' }[action];
  }
  if (cmd === 'media') {
    const frames = await run(mediaCommand, [rules, 'inspect', null, -1], { ...target, allFrames: true });
    if (frames.find(frame => frame.frameId === 0)?.result === BLOCKED_PAGE) return BLOCKED_PAGE;
    const candidates = frames.flatMap(frame => Array.isArray(frame.result)
      ? frame.result.map(item => ({ ...item, documentId: frame.documentId })) : []);
    candidates.sort((a, b) => Number(b.playing) - Number(a.playing) || b.area - a.area);
    const media = candidates[0];
    if (!media) return '这个标签页没找到音频或视频';
    const result = (await run(mediaCommand, [rules, action, args.value ?? null, media.index],
      { ...target, documentIds: [media.documentId] }))[0].result;
    if (action !== 'status' || typeof result === 'string') return result;
    return { ...result, pageTitle: tab.title || result.title };
  }
  if (cmd === 'shot') {
    const edge = navigator.userAgentData?.brands?.some(({ brand }) => brand === 'Microsoft Edge') || /\bEdg\//.test(navigator.userAgent);
    if (args.blacklist.includes(edge ? 'msedge' : 'chrome')) return '这个浏览器在「不看名单」里，不能截图';
    const frames = await run(pageCommand, [rules, 'shot_check', {}], { ...target, allFrames: true });
    const blocked = frames.find(frame => typeof frame.result === 'string');
    if (blocked) return blocked.result;
    const inWindow = { active: true, windowId: tab.windowId };
    const [before] = await chrome.tabs.query(inWindow);
    if (before?.id !== tab.id || before.url !== tab.url || before.pendingUrl) return '活动标签页变了，请重试';
    const image = await chrome.tabs.captureVisibleTab(tab.windowId, { format: 'jpeg', quality: 70 });
    const [after] = await chrome.tabs.query(inWindow);
    if (after?.id !== tab.id || after.url !== tab.url || after.pendingUrl) return '活动标签页变了，请重试';
    const checked = await run(pageCommand, [rules, 'shot_check', {}], { ...target, allFrames: true });
    const changed = checked.find(frame => typeof frame.result === 'string');
    if (changed) return changed.result;
    if (checked.find(frame => frame.frameId === 0)?.documentId !== frames.find(frame => frame.frameId === 0)?.documentId) return '页面变了，请重试';
    return { image };
  }
  if (cmd === 'bookmark' && action === 'add') {
    const bookmark = await chrome.bookmarks.create({ title: tab.title || tab.url, url: tab.url });
    return '已收藏「' + bookmark.title + '」';
  }
  return '不支持的浏览器操作';
}

// 注入函数在扩展的隔离环境中运行，不能访问后台变量。
function pageCommand([blockedUrl, expectedUrl], cmd, args) {
  const blocked = new RegExp(blockedUrl, 'i');
  const allowed = url => !blocked.test(url);
  const top = window === window.top;
  const opaqueFrame = cmd === 'shot_check' && !top && /^about:(?:blank|srcdoc)$/.test(location.href);
  if ((top && location.href !== expectedUrl) || (!opaqueFrame && !allowed(location.href))) return '这个页面不让我碰';
  const visible = el => el.checkVisibility({ checkOpacity: true, checkVisibilityCSS: true })
    && Array.from(el.getClientRects()).some(rect => rect.width > 0 && rect.height > 0);
  const clean = text => String(text || '').replace(/\s+/g, ' ').trim();
  const password = el => el instanceof HTMLInputElement && el.type === 'password';
  const elementName = el => clean(el.getAttribute('aria-label')
    || (el.getAttribute('aria-labelledby') || '').split(/\s+/).map(id => document.getElementById(id)?.innerText || '').join(' ').trim()
    || Array.from(el.labels || [], label => label.innerText).join(' ')
    || el.innerText || el.getAttribute('title') || el.getAttribute('placeholder')
    || (el instanceof HTMLInputElement && ['button', 'submit', 'reset'].includes(el.type) ? el.value : '')).slice(0, 140);

  if (cmd === 'selection') {
    const active = document.activeElement;
    if (password(active)) return '';
    if (active instanceof HTMLInputElement || active instanceof HTMLTextAreaElement) {
      if (active.selectionStart < active.selectionEnd) return active.value.slice(active.selectionStart, active.selectionEnd).slice(0, 12000);
    }
    return (window.getSelection()?.toString() || '').slice(0, 12000);
  }

  if (cmd === 'shot_check') {
    if (Array.from(document.querySelectorAll('input[type="password" i]')).some(visible)) return '页面有可见密码框，不能截图';
    if (Array.from(document.querySelectorAll('iframe[src],frame[src]')).some(frame => {
      const src = frame.src;
      return /^https?:\/\//i.test(src) && !allowed(src) && visible(frame);
    })) return '这个页面不让我碰';
    return null;
  }

  if (cmd === 'read') {
    for (const { el } of globalThis.petPageRead?.elements || []) el.removeAttribute('data-pet-id');
    const elements = [];
    const rows = [];
    const selector = 'button, a[href], input:not([type=hidden]), textarea, select, [contenteditable], [role="button"], [role="link"], [role="textbox"], [role="combobox"]';
    for (const el of document.querySelectorAll(selector)) {
      if (!visible(el) || (el.hasAttribute('contenteditable') && !el.isContentEditable && !el.matches('button,a,input,textarea,select,[role]'))) continue;
      const name = password(el) ? '' : elementName(el);
      const n = elements.push({ el, name });
      el.setAttribute('data-pet-id', String(n));
      if (password(el)) {
        rows.push(n + ' 密码框（不能操作）');
      } else {
        const role = el.getAttribute('role');
        const type = el.matches('button,input:is([type=button],[type=submit],[type=reset])') || role === 'button' ? '按钮'
          : el.matches('a[href]') || role === 'link' ? '链接'
            : el.matches('select') || role === 'combobox' ? '下拉框' : el.isContentEditable ? '可编辑区' : '输入框';
        const state = [
          el.matches(':disabled,[aria-disabled="true"]') ? '禁用' : '',
          el.matches(':read-only') && (el instanceof HTMLInputElement || el instanceof HTMLTextAreaElement) && el.readOnly ? '只读' : '',
          el.matches(':checked,[aria-checked="true"]') ? '已选中' : '',
          el.getAttribute('aria-expanded') === 'true' ? '已展开' : ''
        ].filter(Boolean);
        rows.push(n + ' ' + type + ' ' + (name || '未命名') + (state.length ? '（' + state.join('、') + '）' : ''));
      }
      if (elements.length === 120) break;
    }
    globalThis.petPageRead = { id: args.readId, elements };
    const max = Math.min(12000, Math.max(1, Math.floor(args.max) || 4000));
    return { url: location.href, title: document.title, body: clean(document.body?.innerText).slice(0, max), rows };
  }

  if (cmd === 'act') {
    const { action, text, confirmed, readId, id, sensitive } = args;
    const last = globalThis.petPageRead;
    const item = last?.id === readId && Number.isInteger(id) ? last.elements[id - 1] : null;
    const el = item?.el;
    if (!el?.isConnected || el.getAttribute('data-pet-id') !== String(id) || !visible(el)) return '元素变了，先用 browser_read 重新读一下页面';
    if (password(el)) return '这是密码框，不能操作';
    if (el.matches(':disabled,[aria-disabled="true"]')) return '这个元素已禁用';
    const currentName = elementName(el);
    if (currentName !== item.name) return '元素名称变了，先用 browser_read 重新读一下页面';
    const name = currentName || '元素 ' + id;
    const form = el.form || el.closest('form');
    const submitter = !!form && el.matches('button,input') && ['submit', 'image'].includes(el.type) ? el : null;
    const submit = !!form && (action === 'enter' || action === 'click' && submitter);
    const link = el.closest('a[href]');
    if (action === 'click' && link && !allowed(link.href)) return '这个页面不让我碰';
    if (submit) {
      const destination = submitter?.hasAttribute('formaction') ? submitter.formAction : form.action;
      if (destination && !allowed(destination)) return '这个页面不让我碰';
    }
    if ((submit || new RegExp(sensitive, 'i').test(name)) && confirmed !== true) {
      return '「' + name + '」可能提交表单或涉及付款、删除、发送，还没操作：先在对话里问用户，用户同意后再调用并把 confirmed 填 true';
    }

    if (action === 'click' && el instanceof HTMLElement) el.click();
    else if (action === 'input') {
      if (typeof text !== 'string') return '请提供要填的文字';
      if (el instanceof HTMLInputElement || el instanceof HTMLTextAreaElement) {
        if (el.readOnly || (el instanceof HTMLInputElement && !['text', 'search', 'email', 'url', 'tel', 'number', 'date', 'time', 'datetime-local', 'month', 'week'].includes(el.type))) return '这个输入框不能填文字';
        const proto = el instanceof HTMLInputElement ? HTMLInputElement.prototype : HTMLTextAreaElement.prototype;
        Object.getOwnPropertyDescriptor(proto, 'value').set.call(el, text);
        el.dispatchEvent(new Event('input', { bubbles: true, composed: true }));
        el.dispatchEvent(new Event('change', { bubbles: true }));
      } else if (el.isContentEditable) {
        el.focus();
        document.getSelection()?.selectAllChildren(el);
        if (!document.execCommand('insertText', false, text)) return '没能在可编辑区填字';
      } else return '这个元素不能填字';
    } else if (action === 'enter') {
      el.focus();
      const options = { key: 'Enter', code: 'Enter', keyCode: 13, which: 13, bubbles: true, cancelable: true, composed: true };
      const down = el.dispatchEvent(new KeyboardEvent('keydown', options));
      const press = el.dispatchEvent(new KeyboardEvent('keypress', options));
      el.dispatchEvent(new KeyboardEvent('keyup', options));
      if (down && press && form?.isConnected) {
        HTMLFormElement.prototype.requestSubmit.call(form, submitter || undefined);
      }
    } else if (action === 'select') {
      if (!(el instanceof HTMLSelectElement) || typeof text !== 'string') return '请选择下拉框并提供选项文字';
      const options = Array.from(el.options);
      const option = options.find(item => !item.matches(':disabled') && (item.value === text || clean(item.text) === clean(text)));
      if (!option) return '下拉框里没找到这个选项';
      el.selectedIndex = option.index;
      el.dispatchEvent(new Event('input', { bubbles: true, composed: true }));
      el.dispatchEvent(new Event('change', { bubbles: true }));
    } else if (action === 'hover') {
      const rect = el.getBoundingClientRect();
      const options = { clientX: rect.x + rect.width / 2, clientY: rect.y + rect.height / 2 };
      el.dispatchEvent(new PointerEvent('pointerover', { ...options, bubbles: true, pointerType: 'mouse' }));
      el.dispatchEvent(new PointerEvent('pointerenter', { ...options, pointerType: 'mouse' }));
      el.dispatchEvent(new MouseEvent('mouseover', { ...options, bubbles: true }));
      el.dispatchEvent(new MouseEvent('mouseenter', options));
    } else if (action === 'scroll_to') {
      el.scrollIntoView({ block: 'center', inline: 'nearest' });
    } else return '这个元素不支持该操作';

    return { done: '已' + ({ click: '点击', input: '填好', enter: '按回车于', select: '选好', hover: '把鼠标放到', scroll_to: '滚动到' })[action] + '「' + name + '」' };
  }

  if (cmd === 'nav') {
    if (args.action === 'find') {
      const query = clean(args.text).toLowerCase();
      if (!query) return '请填写要找的文字';
      const found = document.createTreeWalker(document.body || document.documentElement, NodeFilter.SHOW_TEXT);
      let count = 0;
      let first;
      for (let node; (node = found.nextNode());) {
        const parent = node.parentElement;
        if (!parent || parent.closest('script,style,noscript,template') || !visible(parent)) continue;
        const line = clean(node.textContent);
        const lower = line.toLowerCase();
        for (let at = lower.indexOf(query); at >= 0; at = lower.indexOf(query, at + query.length)) {
          count++;
          first ||= { parent, near: line.slice(Math.max(0, at - 35), at + query.length + 35) };
        }
      }
      if (globalThis.petFindOutline) {
        clearTimeout(globalThis.petFindOutline.timer);
        globalThis.petFindOutline.restore();
        globalThis.petFindOutline = null;
      }
      if (!first) return '在这页没找到这段文字';
      const { parent, near } = first;
      const outline = parent.style.getPropertyValue('outline');
      const priority = parent.style.getPropertyPriority('outline');
      const restore = () => parent.style.setProperty('outline', outline, priority);
      parent.scrollIntoView({ block: 'center' });
      parent.style.setProperty('outline', '2px solid #ff9800', 'important');
      globalThis.petFindOutline = { restore, timer: setTimeout(restore, 5000) };
      return '找到 ' + count + ' 处，已定位第一处：' + near;
    }
    const actions = { top: 0, bottom: document.documentElement.scrollHeight };
    if (Object.hasOwn(actions, args.action)) window.scrollTo({ top: actions[args.action], behavior: 'instant' });
    else if (args.action === 'page_down' || args.action === 'page_up') {
      window.scrollBy({ top: (args.action === 'page_down' ? 1 : -1) * window.innerHeight, behavior: 'instant' });
    } else return '不支持的滚动操作';
    return { top: '已滚到顶部', bottom: '已滚到底部', page_down: '已向下滚动一页', page_up: '已向上滚动一页' }[args.action];
  }
}

async function mediaCommand([blockedUrl, expectedUrl], action, value, index) {
  if (new RegExp(blockedUrl, 'i').test(location.href)
    || (window === window.top && location.href !== expectedUrl)) return '这个页面不让我碰';
  if (action === 'inspect') {
    globalThis.petMediaElements = Array.from(document.querySelectorAll('video,audio'));
    return globalThis.petMediaElements.map((el, index) => {
      const rect = el.getBoundingClientRect();
      return { index, playing: !el.paused && !el.ended, area: Math.max(rect.width * rect.height, el.videoWidth * el.videoHeight || 0) };
    });
  }
  const el = globalThis.petMediaElements?.[index];
  if (!el?.isConnected) return '播放器变了，请重试';
  // 模型可能把秒数、倍速写成字符串
  if (typeof value === 'string' && /^\s*\d+(?:\.\d+)?\s*$/.test(value)) value = Number(value);
  if (action === 'status') {
    const get = selector => document.querySelector(selector)?.innerText?.trim();
    return {
      title: get('h1.video-title, h1 yt-formatted-string') || document.title,
      channel: get('.up-name, #owner #channel-name'),
      current: el.currentTime,
      duration: Number.isFinite(el.duration) ? el.duration : null,
      rate: el.playbackRate,
      paused: el.paused,
      muted: el.muted,
      volume: Math.round(el.volume * 100)
    };
  }
  try {
    if (action === 'play' || action === 'toggle' && el.paused) await el.play();
    else if (action === 'pause' || action === 'toggle') el.pause();
    else if (action === 'mute' || action === 'unmute') el.muted = action === 'mute';
    else if (action === 'fullscreen') await el.requestFullscreen();
    else if (action === 'volume') {
      if (!Number.isFinite(value) || value < 0 || value > 100) return '请提供 0~100 的音量';
      // 设了音量就顺便取消静音，不然调了也听不到
      el.volume = value / 100;
      el.muted = false;
    }
    else if (action === 'rate') {
      if (!Number.isFinite(value) || value <= 0) return '请提供大于 0 的有效倍速';
      el.playbackRate = value;
    } else if (['seek', 'forward', 'backward'].includes(action)) {
      let seconds = value == null && action !== 'seek' ? 10 : typeof value === 'number' ? value : NaN;
      if (action === 'seek' && typeof value === 'string' && /^\d+(?::[0-5]\d){1,2}$/.test(value.trim())) {
        seconds = value.trim().split(':').reduce((total, part) => total * 60 + Number(part), 0);
      }
      if (!Number.isFinite(seconds) || seconds < 0) return '请用秒数指定进度，seek 也支持「1:23」';
      const time = action === 'seek' ? seconds : el.currentTime + (action === 'forward' ? seconds : -seconds);
      el.currentTime = Math.min(Math.max(0, time), Number.isFinite(el.duration) ? el.duration : Infinity);
    } else return '不支持的播放操作';
  } catch (err) {
    if (action === 'fullscreen') return '浏览器需要用户手势才能全屏，改用 press_keys 按 f';
    return '播放操作失败：' + err.message;
  }
  return {
    play: '已播放', pause: '已暂停', toggle: el.paused ? '已暂停' : '已播放',
    forward: '已快进到 ' + Math.round(el.currentTime) + ' 秒',
    backward: '已后退到 ' + Math.round(el.currentTime) + ' 秒',
    seek: '已跳到 ' + Math.round(el.currentTime) + ' 秒',
    rate: '倍速已设为 ' + el.playbackRate,
    volume: '音量已设为 ' + Math.round(el.volume * 100),
    mute: '已静音', unmute: '已取消静音', fullscreen: '已全屏'
  }[action];
}
