const get = id => document.getElementById(id);
const status = get('status');
const pairStatus = get('pair-status');
const scanPrompt = pairStatus.textContent;
let page = 'home', state = null, connected = false, busy = false, timer, reading;
const deviceTitle = get('device-title');
const devicePreview = get('device-preview');
const deviceMessage = get('device-message');
const deviceTargets = get('device-targets');
const deviceSettings = get('device-settings');
const deviceOverview = get('device-overview');
const monitorMessage = text('p', '', 'empty');
let deviceContext = null, selectedDevice = null;
get('metrics').before(monitorMessage);
devicePreview.onerror = () => { devicePreview.hidden = true; };
const action = (path, values = {}) => fetch(path, { method: 'POST', headers: { 'Content-Type': 'application/json', 'X-Hhub-Request': '1' }, body: JSON.stringify(values) });

function text(tag, value, cls) {
  const element = document.createElement(tag);
  element.textContent = value;
  if (cls) element.className = cls;
  return element;
}

function icon(name) {
  const ns = 'http://www.w3.org/2000/svg';
  const svg = document.createElementNS(ns, 'svg');
  const use = document.createElementNS(ns, 'use');
  svg.setAttribute('class', 'icon');
  svg.setAttribute('aria-hidden', 'true');
  use.setAttribute('href', '#icon-' + name);
  svg.append(use);
  return svg;
}

const deviceIcons = new Map([
  ['鼠标', 'mouse'], ['键盘', 'keyboard'], ['键鼠复合设备', 'combo'],
  ['耳机', 'headphones'], ['音频', 'headphones'], ['手柄', 'gamepad']
]);

const format = (value, unit = '', digits = 1) => value == null || value === '' ? '—'
  : typeof value === 'number' ? `${Number(value.toFixed(digits))}${unit}` : value;
const ratio = (used, total, unit = '') => used == null && total == null ? '—' : `${format(used)}/${format(total)}${unit}`;

function tileHeading(name, glyph) {
  const header = text('h3', '', 'tile-heading');
  header.append(icon(glyph), text('span', name));
  return header;
}

function metrics(values) {
  const dl = document.createElement('dl');
  for (const [label, value] of values) {
    const row = text('div', '', 'metric');
    row.append(text('dt', label), text('dd', value));
    dl.append(row);
  }
  return dl;
}

function tile(name, glyph, values, model) {
  const item = text('section', '', 'tile');
  item.append(tileHeading(name, glyph));
  if (model !== undefined) {
    const label = text('p', model ?? '—', 'model tile-model');
    label.title = model ?? '';
    item.append(label);
  }
  item.append(metrics(values));
  return item;
}

function networkTile(m, disks) {
  const item = tile('网络', 'network', [
    ['下载', format(m['network.download'], ' Mbps', 2)],
    ['上传', format(m['network.upload'], ' Mbps', 2)]
  ]);
  const storage = text('div', '', 'disk-group');
  storage.append(tileHeading('磁盘', 'disk'));
  for (const disk of disks) {
    const row = text('div', '', 'disk'), name = text('p', disk.name, 'model');
    name.title = disk.name;
    const values = text('div', '', 'disk-values');
    values.append(text('span', ratio(disk.used, disk.total, ' GB')), text('span', format(disk.temperature, '°C')));
    row.append(name, values);
    storage.append(row);
  }
  if (!disks.length) storage.append(text('p', '—', 'model'));
  item.append(storage);
  return item;
}

function artworkUrl(pluginId, target) {
  return '/api/device/artwork?' + new URLSearchParams({ pluginId, target });
}

function setDoubleActivation(element, open) {
  let lastTap = null;
  element.onpointerup = event => {
    if (event.pointerType !== 'touch') return;
    const now = performance.now();
    if (lastTap !== null && now - lastTap < 450) { lastTap = null; open(); }
    else lastTap = now;
  };
  element.ondblclick = open;
}

function home() {
  const m = state.metrics;
  monitorMessage.textContent = state.monitorMessage ?? '';
  monitorMessage.hidden = !monitorMessage.textContent;
  get('metrics').replaceChildren(
    tile('CPU', 'cpu', [
      ['利用率', format(m['cpu.load'], '%')], ['核心/线程', ratio(m['cpu.cores'], m['cpu.threads'])],
      ['频率', format(m['cpu.clock'] == null ? null : m['cpu.clock'] / 1000, ' GHz', 2)], ['功耗', format(m['cpu.power'], ' W')], ['温度', format(m['cpu.temperature'], '°C')]
    ], m['cpu.name'] ?? null),
    tile('GPU', 'gpu', [
      ['利用率', format(m['gpu.load'], '%')], ['显存', ratio(m['gpu.memory.used'], m['gpu.memory.total'], ' GB')],
      ['频率', format(m['gpu.clock'], ' MHz')], ['功耗', format(m['gpu.power'], ' W')],
      ['温度', ratio(m['gpu.temperature'], m['gpu.memory.temperature'], '°C')]
    ], m['gpu.name'] ?? null),
    tile('内存', 'memory', [
      ['利用率', format(m['memory.load'], '%')], ['已用', ratio(m['memory.used'], m['memory.total'], ' GB')],
      ['频率', format(m['memory.clock'], ' MHz')], ['温度', format(m['memory.temperature'], '°C')]
    ]),
    networkTile(m, state.disks)
  );

  const devices = get('devices');
  const signature = JSON.stringify([state.devices, state.devicesMessage]);
  if (devices.dataset.signature === signature) return;
  devices.dataset.signature = signature;
  if (!state.devices.some(device => device.id === selectedDevice)) selectedDevice = null;
  get('device-count').textContent = `${state.devices.length} 个外设`;
  devices.replaceChildren(...state.devices.map(device => {
    const row = text('li', '', 'row device'), label = text('span', '', 'row-label');
    const choice = text('label', '', 'device-choice');
    const radio = document.createElement('input');
    radio.type = 'radio';
    radio.name = 'device';
    radio.value = device.id;
    radio.checked = selectedDevice === device.id;
    choice.append(radio, icon(deviceIcons.get(device.category) ?? 'device'), label);
    label.append(text('span', device.name, 'row-title'), text('span', [device.category, device.connection].filter(Boolean).join(' · '), 'row-subtitle'));
    row.append(choice);
    if (device.artwork && device.pluginId) {
      const image = document.createElement('img');
      image.alt = '';
      image.loading = 'lazy';
      image.onerror = () => { image.hidden = true; };
      image.src = artworkUrl(device.pluginId, device.id);
      choice.insertBefore(image, label);
    }
    radio.onchange = () => { selectedDevice = device.id; };
    if (Number.isFinite(device.battery) && device.battery >= 0 && device.battery <= 100) {
      const battery = text('span', '', 'row-value device-battery');
      battery.append(icon('battery'), text('span', format(device.battery, '%', 0) + (device.charging === true ? ' ⚡︎' : '')));
      row.append(battery);
    }
    if (device.pluginId) {
      const settings = text('button', '', 'device-settings-button');
      settings.type = 'button';
      settings.setAttribute('aria-label', '打开 ' + device.name + ' 设置');
      settings.title = '双击打开设置';
      settings.append(icon('settings'));
      const open = () => {
        radio.checked = true;
        selectedDevice = device.id;
        openDevicePage(device.pluginId, device.name, device.id);
      };
      setDoubleActivation(choice, open);
      setDoubleActivation(settings, open);
      choice.onkeydown = event => { if (event.key === 'Enter') open(); };
      settings.onclick = event => { if (event.detail === 0) open(); };
      row.append(settings);
    }
    return row;
  }));
  if (!state.devices.length) devices.append(text('li', state.devicesMessage ?? '暂无外设', 'row empty'));
}

function renderPlugins() {
  const list = get('plugins');
  const signature = JSON.stringify(state.plugins);
  if (list.dataset.signature === signature) return;
  list.dataset.signature = signature;
  list.replaceChildren(...state.plugins.map(plugin => {
    const row = text('li', '');
    const canOpen = plugin.kind === 'device' && plugin.mode !== 'disabled';
    const item = text(canOpen ? 'button' : 'div', '', 'row');
    const summary = plugin.mode === 'disabled' ? '停用' : plugin.running ? '运行中' : '按需启动';
    item.append(icon(plugin.kind === 'device' ? 'device' : 'plugin'), text('span', plugin.name, 'row-label'),
      text('span', canOpen ? '设备设置 ›' : summary, 'row-value'));
    if (canOpen) {
      item.type = 'button';
      item.onclick = () => openDevicePage(plugin.id, plugin.name);
    }
    row.append(item);
    return row;
  }));
  if (!state.plugins.length) list.append(text('li', '暂无已安装插件', 'row empty'));
}

async function callDevice(pluginId, path, input) {
  await reading;
  const response = await action(path, { pluginId, ...input });
  if (response.status === 401) {
    connected = false;
    status.textContent = '未配对';
    render();
  }
  const result = await response.json().catch(() => ({}));
  if (!response.ok) throw new Error(result.error ?? '暂时无法读取设备，请重试。');
  return result;
}

function openDevicePage(pluginId, name, target = null) {
  if (busy) return;
  deviceContext = { pluginId, name, target, from: page };
  navigate('device');
  loadDevice(target);
}

async function loadDevice(target) {
  if (busy || !deviceContext) return;
  const { pluginId, name } = deviceContext;
  busy = true;
  deviceTitle.textContent = name;
  devicePreview.hidden = true;
  deviceTargets.replaceChildren();
  deviceSettings.replaceChildren();
  deviceOverview.hidden = true;
  deviceMessage.textContent = '正在读取设备…';
  const reload = text('button', '重新读取');
  reload.type = 'button';
  reload.onclick = () => loadDevice(deviceContext.target);
  try {
    let result = await callDevice(pluginId, '/api/device', target ? { target } : {});
    const { targets } = result;
    const selected = target ?? (targets.length === 1 ? targets[0].id : null);
    deviceContext.target = selected;
    const pick = document.createElement('select');
    pick.setAttribute('aria-label', '选择设备');
    const placeholder = new Option('请选择设备', '');
    placeholder.disabled = true;
    pick.add(placeholder);
    for (const device of targets) pick.add(new Option([device.name, device.connection].filter(Boolean).join(' · '), device.id));
    pick.value = selected ?? '';
    pick.onchange = () => loadDevice(pick.value);
    const row = text('label', '', 'row');
    row.append(text('span', '设备', 'row-label'), pick);
    deviceTargets.replaceChildren(...(targets.length > 1 ? [row, reload] : [reload]));
    if (selected) {
      deviceTitle.textContent = targets.find(item => item.id === selected)?.name ?? name;
      if (!target) result = await callDevice(pluginId, '/api/device', { target: selected });
      if (result.artwork) {
        devicePreview.src = artworkUrl(pluginId, selected);
        devicePreview.hidden = false;
      }
      showDeviceSettings(result.settings, pluginId, selected);
      const overview = (result.overview ?? []).map(item => [item.label, item.value]);
      deviceOverview.hidden = deviceSettings.childElementCount > 0 || !overview.length;
      if (!deviceOverview.hidden) rows(deviceOverview, overview, 'device', '暂无设备参数');
      deviceMessage.textContent = deviceSettings.childElementCount || overview.length ? ''
        : result.message ?? '暂无设备设置。';
    } else deviceMessage.textContent = targets.length ? '请选择设备。' : '没有检测到此插件支持的设备。';
  } catch (error) {
    deviceMessage.textContent = error.message;
    if (!reload.isConnected) deviceTargets.append(reload);
  }
  finally { busy = false; }
}

function showDeviceSettings(settings, pluginId, target) {
  const groups = new Map();
  const rows = new Map();
  for (const setting of settings) {
    let group = groups.get(setting.section);
    if (!group) {
      group = text('div', '', 'group');
      if (setting.section) deviceSettings.append(text('h2', setting.section, 'section-heading'));
      deviceSettings.append(group);
      groups.set(setting.section, group);
    }
    const row = text('div', '', 'row');
    const name = text('span', setting.name, 'row-label');
    const feedback = text('span', '', 'row-subtitle');
    feedback.setAttribute('role', 'status');
    name.append(feedback);
    const field = text('div', '', 'device-field');
    row.append(name, field);
    group.append(row);
    const update = createSettingControl(field, setting, async value => {
      if (busy) { update(settingsRow); return; }
      busy = true;
      field.inert = true;
      feedback.textContent = '正在写入并回读…';
      try {
        const reply = await callDevice(pluginId, '/api/device/setting', {
          target, capability: setting.id, expected: settingsRow.value, value
        });
        for (const current of reply.settings) rows.get(current.id)?.(current);
        feedback.textContent = '设备已确认';
      } catch (error) {
        update(settingsRow);
        feedback.textContent = error.message;
      } finally {
        field.inert = false;
        busy = false;
      }
    });
    let settingsRow = setting;
    rows.set(setting.id, current => {
      settingsRow = current;
      update(current);
    });
    update(setting);
  }
}

function createSettingControl(field, initial, save) {
  const { control, name } = initial;
  const toggle = control === 'toggle';
  const select = control === 'choice' || control === 'axis-table';
  const input = document.createElement(select ? 'select' : 'input');
  const output = text('span', '—', 'empty');
  let setting = initial;
  let current;
  input.setAttribute('aria-label', name);
  if (!select) input.type = toggle ? 'checkbox' : control === 'slider' ? 'number' : 'text';
  if (control === 'slider') {
    input.step = setting.step ?? 1;
    if (setting.minimum != null) input.min = setting.minimum;
    if (setting.maximum != null) input.max = setting.maximum;
  }
  if (control === 'readout') field.append(output);
  else field.append(input, output);
  const alternate = setting.alternate ? text('button', setting.alternate.name) : null;
  if (alternate) {
    alternate.type = 'button';
    alternate.onclick = () => send(alternateValue());
    field.append(alternate);
  }

  function alternateValue() { return setting.alternate.value; }

  function send(value) {
    if (setting.writable && current != null) save(setting.wrapped ? [value] : value);
  }

  input.onchange = () => {
    if (control === 'axis-table') {
      send({ ...current, stage: Number(input.value) });
    } else if (toggle) {
      send(input.checked);
    } else if (control === 'text') {
      send(input.value);
    } else if (input.value !== '' && input.checkValidity()) {
      send(Number(input.value));
    } else {
      update(setting);
    }
  };

  function update(next) {
    setting = next;
    current = setting.wrapped ? setting.value?.[0] : setting.value;
    if (Array.isArray(current) && current.length === 0) current = null;
    const available = current != null;
    const table = control === 'axis-table' && Array.isArray(current?.x) && Array.isArray(current?.y);
    input.hidden = control === 'readout' || !available || control === 'axis-table' && !table;
    input.disabled = !setting.writable || !available;
    output.hidden = !input.hidden;
    output.textContent = available ? format(current, setting.unit ?? '') : '—';
    if (alternate) alternate.disabled = input.disabled;
    if (!available || input.hidden) return;
    if (toggle) {
      input.checked = current;
    } else if (table) {
      const options = current.x.map((x, index) => new Option(
        (index + 1) + ' · ' + (x === current.y[index] ? x : x + ' × ' + current.y[index]) + ' DPI', index + 1));
      input.replaceChildren(...options);
      input.value = current.stage;
    } else if (control === 'choice') {
      const options = setting.options.map(option => new Option(option.name, option.value));
      if (!setting.options.some(option => option.value === current)) options.unshift(new Option(format(current), current, true));
      input.replaceChildren(...options);
      input.value = current;
    } else {
      input.value = current;
    }
  }
  return update;
}


function rows(container, items, glyph, emptyLabel) {
  const signature = JSON.stringify([items, glyph, emptyLabel]);
  if (container.dataset.signature === signature) return;
  container.dataset.signature = signature;
  container.replaceChildren(...items.map(([label, value]) => {
    const row = text('li', '', 'row');
    row.append(icon(glyph), text('span', label, 'row-label'), text('span', value, 'row-value'));
    return row;
  }));
  if (!items.length) container.append(text('li', emptyLabel, 'row empty'));
}

function render() {
  get('pairing').hidden = connected;
  for (const panel of document.querySelectorAll('[data-view]')) panel.hidden = !connected || panel.dataset.view !== page;
  for (const button of document.querySelectorAll('[data-page]')) button.disabled = !connected;
  const currentScene = get('current-scene');
  currentScene.hidden = !connected;
  if (!connected || !state) return;
  const sceneName = state.scenes.find(item => item.id === state.currentScene)?.name ?? '—';
  currentScene.textContent = sceneName;
  currentScene.title = sceneName;
  if (page === 'home') home();
  if (page === 'scenes') {
    const scenes = get('scenes');
    const signature = JSON.stringify([state.scenes, state.currentScene, state.canSelectScene, busy]);
    if (scenes.dataset.signature !== signature) {
      scenes.dataset.signature = signature;
      scenes.replaceChildren(...state.scenes.map(scene => {
        const selected = scene.id === state.currentScene;
        const button = text('button', '', 'row scene');
        button.type = 'button';
        button.disabled = busy || state.canSelectScene === false;
        button.setAttribute('aria-pressed', String(selected));
        button.append(icon('scenes'), text('span', scene.name, 'row-label'));
        if (selected) button.append(icon('check'));
        button.onclick = () => selectScene(scene.id);
        return button;
      }));
      if (!state.scenes.length) scenes.append(text('p', '暂无场景', 'row empty'));
    }
    rows(get('bindings'), (state.sceneConfigurations ?? []).map(binding => [
      binding.device ?? '设备未连接', binding.preset ?? binding.plugin ?? '配置'
    ]), 'device', '当前场景没有设备配置');
  }
  if (page === 'plugins') renderPlugins();
}

function read() {
  if (!busy) return reading ??= pollState().finally(() => { reading = null; });
}
async function pollState() {
  try {
    const monitor = page === 'home' && !document.hidden;
    const response = await fetch('/api/state?monitor=' + (monitor ? '1' : '0'));
    if (response.status === 401) {
      connected = false;
      status.textContent = '未配对';
      pairStatus.textContent = scanPrompt;
      render();
      return;
    }
    if (!response.ok) {
      const result = await response.json().catch(() => ({}));
      status.textContent = result.error ?? '暂时无法读取电脑状态';
      if (!connected) pairStatus.textContent = status.textContent;
      return;
    }
    const next = await response.json();
    if (!monitor && state) {
      for (const key of ['metrics', 'disks', 'devices', 'monitorMessage', 'devicesMessage']) next[key] = state[key];
    }
    state = next; connected = true; status.textContent = '已连接'; render();
  } catch { connected=false; status.textContent='连接中断'; pairStatus.textContent='请检查电脑的远控服务与网络。'; render(); }
}
async function selectScene(id) {
  if (busy) return;
  busy=true; render();
  try {
    await reading;
    const response=await action('/api/scene',{id});
    const result=await response.json().catch(()=>({}));
    if (response.ok) { state.currentScene=result.currentScene; status.textContent=result.applied?'场景已切换':'部分设备配置未应用'; }
    else status.textContent=result.error ?? '场景切换失败';
  } catch { status.textContent='电脑未确认'; }
  finally { busy=false; render(); }
}
function startRefresh() { clearInterval(timer); timer=setInterval(()=>{if(!document.hidden) read()},2000); }
async function start() {
  const token = new URLSearchParams(location.hash.slice(1)).get('pair');
  try {
    if (token) {
      history.replaceState(null, '', location.pathname);
      const response = await action('/api/pair', { token });
      if (!response.ok) { pairStatus.textContent = '二维码已失效，请重新扫描。'; return; }
    }
    let session = await action('/api/session');
    if (token || session.status === 202) {
      pairStatus.textContent = '请在电脑端确认配对。';
      for (let attempt = 0; session.status === 202 && attempt < 60; attempt++) {
        await new Promise(resolve => setTimeout(resolve, 2000));
        session = await action('/api/session');
      }
      if (session.status !== 204) { pairStatus.textContent = '配对未完成，请重新扫描。'; return; }
    }
  } catch {
    pairStatus.textContent = '连接失败，请检查电脑与手机的网络。';
    return;
  }
  await read(); startRefresh();
}
function navigate(next) {
  if (page === next) return;
  page = next;
  for (const item of document.querySelectorAll('[data-page]')) {
    if (item.dataset.page === (page === 'device' ? deviceContext.from : page)) item.setAttribute('aria-current', 'page');
    else item.removeAttribute('aria-current');
  }
  render();
  window.scrollTo(0, 0);
  if (page === 'home') read();
}
for (const button of document.querySelectorAll('[data-page]')) button.onclick = () => navigate(button.dataset.page);
get('device-back').onclick = () => navigate(deviceContext?.from ?? 'home');
const theme=get('theme');
try { theme.value = localStorage.getItem('hhub.theme') ?? 'auto'; }
catch { theme.value = 'auto'; }
function applyTheme(){document.documentElement.style.colorScheme=theme.value==='auto'?'light dark':theme.value;}
theme.onchange = () => {
  applyTheme();
  try { localStorage.setItem('hhub.theme', theme.value); } catch { /* Storage is optional. */ }
};
applyTheme();
get('disconnect').onclick=async()=>{try {const response=await action('/api/disconnect'); if(response.ok){clearInterval(timer);await read()}} catch {status.textContent='未能断开';}};
render(); start();
