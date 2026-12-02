const get = id => document.getElementById(id);
const status = get('status');
let page = 'home', tab = 'manage', state = null, connected = false, busy = false, timer, reading;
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

function home() {
  const m = state.metrics;
  get('metrics').replaceChildren(
    tile('CPU', 'cpu', [
      ['利用率', format(m['cpu.load'], '%')], ['核心/线程', ratio(m['cpu.cores'], m['cpu.threads'])],
      ['频率', format(m['cpu.clock'], ' GHz', 2)], ['功耗', format(m['cpu.power'], ' W')], ['温度', format(m['cpu.temperature'], '°C')]
    ], m['cpu.name'] ?? null),
    tile('GPU', 'gpu', [
      ['利用率', format(m['gpu.load'], '%')], ['显存', ratio(m['gpu.memoryUsed'], m['gpu.memoryTotal'], ' GB')],
      ['频率', format(m['gpu.clock'], ' MHz')], ['功耗', format(m['gpu.power'], ' W')],
      ['温度', ratio(m['gpu.temperature'], m['gpu.memoryTemperature'], '°C')]
    ], m['gpu.name'] ?? null),
    tile('内存', 'memory', [
      ['利用率', format(m['memory.load'], '%')], ['已用', ratio(m['memory.used'], m['memory.total'], ' GB')],
      ['频率', format(m['memory.clock'], ' MHz')], ['温度', format(m['memory.temperature'], '°C')]
    ]),
    networkTile(m, state.disks)
  );

  const devices = get('devices');
  const signature = JSON.stringify(state.devices);
  if (devices.dataset.signature === signature) return;
  devices.dataset.signature = signature;
  get('device-count').textContent = `${state.devices.length} 个外设`;
  devices.replaceChildren(...state.devices.map(device => {
    const row = text('li', '', 'row device'), label = text('span', '', 'row-label');
    label.append(text('span', device.name, 'row-title'), text('span', [device.category, device.connection].filter(Boolean).join(' · '), 'row-subtitle'));
    row.append(icon(deviceIcons.get(device.category) ?? 'device'), label);
    if (Number.isFinite(device.battery) && device.battery >= 0 && device.battery <= 100) {
      const battery = text('span', '', 'row-value device-battery');
      battery.append(icon('battery'), text('span', format(device.battery, '%', 0)));
      row.append(battery);
    }
    return row;
  }));
  if (!state.devices.length) devices.append(text('li', '暂无外设', 'row empty'));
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
    const signature = JSON.stringify([state.scenes, state.currentScene, busy]);
    if (scenes.dataset.signature !== signature) {
      scenes.dataset.signature = signature;
      scenes.replaceChildren(...state.scenes.map(scene => {
        const selected = scene.id === state.currentScene;
        const button = text('button', '', 'row scene');
        button.type = 'button';
        button.disabled = busy;
        button.setAttribute('aria-pressed', String(selected));
        button.append(icon('scenes'), text('span', scene.name, 'row-label'));
        if (selected) button.append(icon('check'));
        button.onclick = () => selectScene(scene.id);
        return button;
      }));
      if (!state.scenes.length) scenes.append(text('p', '暂无场景', 'row empty'));
    }
    rows(get('bindings'), state.sceneConfigurations.map(binding => [
      binding.device ?? '设备未连接', binding.preset ?? binding.plugin ?? '配置'
    ]), 'device', '当前场景没有设备配置');
  }
  if (page === 'plugins') {
    const market = tab === 'market';
    rows(get('plugins'), market ? state.market.map(item => [item.name, item.version])
      : state.plugins.map(item => [item.name, item.mode === 'disabled' ? '停用' : item.running ? '运行中' : '按需启动']),
      'plugin', market ? '暂无市场条目' : '暂无已安装插件');
  }
}

function read() {
  if (!busy) return reading ??= pollState().finally(() => { reading = null; });
}
async function pollState() {
  try {
    const response = await fetch('/api/state?monitor=' + (page === 'home' && !document.hidden ? '1' : '0'));
    if (response.status === 401) { connected=false; status.textContent='未配对'; render(); return; }
    if (!response.ok) return;
    state = await response.json(); connected=true; status.textContent='已连接'; render();
  } catch { connected=false; status.textContent='连接中断'; get('pair-status').textContent='请检查电脑的远控服务与网络。'; render(); }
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
  const token=new URLSearchParams(location.hash.slice(1)).get('pair');
  if (token) {
    history.replaceState(null,'',location.pathname);
    get('pairing').hidden=false;
    try {
      const response=await action('/api/pair',{token});
      if (!response.ok) { get('pair-status').textContent='二维码已失效，请重新扫描。'; return; }
      get('pair-status').textContent='请在电脑端确认配对。';
      for (let attempt=0;attempt<60;attempt++) {
        await new Promise(resolve=>setTimeout(resolve,2000));
        const session=await action('/api/session');
        if (session.status===204) break;
        if (session.status!==202) { get('pair-status').textContent='配对已过期，请重新扫描。'; return; }
      }
    } catch { get('pair-status').textContent='连接失败，请检查电脑与手机的网络。'; return; }
  }
  await read(); startRefresh();
}
for(const button of document.querySelectorAll('[data-page]')) button.onclick=()=>{
  if (page === button.dataset.page) return;
  page = button.dataset.page;
  for (const item of document.querySelectorAll('[data-page]')) item.removeAttribute('aria-current');
  button.setAttribute('aria-current', 'page');
  render();
  window.scrollTo(0, 0);
};
for(const button of document.querySelectorAll('[data-tab]')) button.onclick=()=>{
  tab=button.dataset.tab; for(const item of document.querySelectorAll('[data-tab]')) item.setAttribute('aria-pressed',String(item===button)); render();
};
const theme=get('theme'); theme.value=localStorage.getItem('hhub.theme') ?? 'auto';
function applyTheme(){document.documentElement.style.colorScheme=theme.value==='auto'?'light dark':theme.value;}
theme.onchange=()=>{localStorage.setItem('hhub.theme',theme.value);applyTheme()}; applyTheme();
get('disconnect').onclick=async()=>{try {const response=await action('/api/disconnect'); if(response.ok){clearInterval(timer);await read()}} catch {status.textContent='未能断开';}};
render(); start();
