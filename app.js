const navItems = document.querySelectorAll('.nav-item');
navItems.forEach((item) => {
  item.addEventListener('click', () => {
    navItems.forEach((btn) => btn.classList.remove('active'));
    item.classList.add('active');
  });
});

const chips = document.querySelectorAll('.chip');
chips.forEach((chip) => {
  chip.addEventListener('click', () => {
    const group = chip.closest('.command-toolbar') || chip.closest('.segment-group');
    if (!group) return;
    group.querySelectorAll('.chip').forEach((c) => c.classList.remove('active'));
    chip.classList.add('active');
  });
});

const connectBtn = document.getElementById('connectBtn');
const refreshPortsBtn = document.getElementById('refreshPortsBtn');
const portSelect = document.getElementById('portSelect');
const sendBtn = document.getElementById('sendBtn');
const addCommandBtn = document.getElementById('addCommandBtn');
const saveCommandBtn = document.getElementById('saveCommandBtn');
const deleteCommandBtn = document.getElementById('deleteCommandBtn');
const commandButtonGrid = document.getElementById('commandButtonGrid');
const cmdNameInput = document.getElementById('cmdNameInput');
const cmdTextInput = document.getElementById('cmdTextInput');
const cmdModeSelect = document.getElementById('cmdModeSelect');
const cmdAutoLineInput = document.getElementById('cmdAutoLineInput');
const cmdDelayInput = document.getElementById('cmdDelayInput');
const cmdRepeatInput = document.getElementById('cmdRepeatInput');
const baudRateSelect = document.getElementById('baudRate');
const sendInput = document.getElementById('sendInput');
const sendModeSelect = document.getElementById('sendMode');
const statusPill = document.getElementById('statusBadge');
const statusPort = document.getElementById('statusPort');
const statusBaud = document.getElementById('statusBaud');
const logList = document.getElementById('logList');

const state = {
  port: null,
  reader: null,
  writer: null,
  connected: false,
  commands: [],
  selectedCommandId: null,
};

const defaultCommands = [
  { id: 'cmd-1', name: '读版本', command: 'AT+VER?', mode: 'ascii', autoNewLine: true, delayMs: 100, repeatCount: 1, color: 'primary' },
  { id: 'cmd-2', name: '查询状态', command: 'AT+STATUS?', mode: 'ascii', autoNewLine: true, delayMs: 120, repeatCount: 1, color: 'success' },
  { id: 'cmd-3', name: '重启设备', command: 'AT+RESET', mode: 'ascii', autoNewLine: true, delayMs: 160, repeatCount: 1, color: 'warning' },
  { id: 'cmd-4', name: '回读数据', command: 'AT+READ', mode: 'ascii', autoNewLine: false, delayMs: 80, repeatCount: 1, color: '' },
];

function loadCommands() {
  try {
    const raw = localStorage.getItem('serial-helper-commands-v1');
    if (raw) {
      const parsed = JSON.parse(raw);
      if (Array.isArray(parsed) && parsed.length) {
        state.commands = parsed;
        state.selectedCommandId = state.selectedCommandId || parsed[0].id;
        return;
      }
    }
  } catch (error) {
    console.warn('读取本地命令配置失败', error);
  }
  state.commands = defaultCommands;
  state.selectedCommandId = state.commands[0].id;
}

function saveCommands() {
  localStorage.setItem('serial-helper-commands-v1', JSON.stringify(state.commands));
}

function renderCommands() {
  if (!commandButtonGrid) return;
  commandButtonGrid.innerHTML = '';

  state.commands.forEach((item) => {
    const btn = document.createElement('button');
    btn.type = 'button';
    btn.className = `cmd-btn ${item.color || ''} ${item.id === state.selectedCommandId ? 'active' : ''}`.trim();
    btn.textContent = item.name;
    btn.dataset.command = item.command;
    btn.dataset.mode = item.mode || 'ascii';
    btn.dataset.id = item.id;
    btn.addEventListener('click', () => {
      state.selectedCommandId = item.id;
      updateCommandForm(item);
      renderCommands();
      sendInput.value = item.command;
      sendModeSelect.value = item.mode || 'ascii';
      appendLog('recv', `已选择按键：${item.name}`);
    });
    commandButtonGrid.appendChild(btn);
  });
}

function updateCommandForm(item) {
  if (!item) return;
  if (cmdNameInput) cmdNameInput.value = item.name || '';
  if (cmdTextInput) cmdTextInput.value = item.command || '';
  if (cmdModeSelect) cmdModeSelect.value = item.mode || 'ascii';
  if (cmdAutoLineInput) cmdAutoLineInput.checked = Boolean(item.autoNewLine);
  if (cmdDelayInput) cmdDelayInput.value = item.delayMs || 100;
  if (cmdRepeatInput) cmdRepeatInput.value = item.repeatCount || 1;
}

function saveCurrentCommand() {
  if (!state.selectedCommandId) return;
  const target = state.commands.find((item) => item.id === state.selectedCommandId);
  if (!target) return;

  target.name = cmdNameInput?.value || '自定义按键';
  target.command = cmdTextInput?.value || '';
  target.mode = cmdModeSelect?.value || 'ascii';
  target.autoNewLine = Boolean(cmdAutoLineInput?.checked);
  target.delayMs = Number(cmdDelayInput?.value || 0);
  target.repeatCount = Number(cmdRepeatInput?.value || 1);

  saveCommands();
  renderCommands();
  appendLog('recv', `已保存按键：${target.name}`);
}

function addCommand() {
  const id = 'cmd-' + Date.now();
  const next = {
    id,
    name: '新按键',
    command: 'AT+TEST',
    mode: 'ascii',
    autoNewLine: true,
    delayMs: 100,
    repeatCount: 1,
    color: 'primary'
  };
  state.commands.unshift(next);
  state.selectedCommandId = id;
  saveCommands();
  renderCommands();
  updateCommandForm(next);
  appendLog('recv', '已新增自定义按键。');
}

function deleteSelectedCommand() {
  if (!state.selectedCommandId) return;
  state.commands = state.commands.filter((item) => item.id !== state.selectedCommandId);
  state.selectedCommandId = state.commands[0]?.id || null;
  saveCommands();
  renderCommands();
  if (state.selectedCommandId) updateCommandForm(state.commands.find((item) => item.id === state.selectedCommandId));
  appendLog('warn', '已删除当前按键。');
}

function setStatus(text, online = true) {
  if (statusPill) {
    statusPill.textContent = text;
    statusPill.classList.toggle('online', online);
    statusPill.classList.toggle('offline', !online);
  }
  if (statusBaud) {
    statusBaud.textContent = baudRateSelect?.value || '115200';
  }
}


function formatTime() {
  return new Date().toLocaleTimeString('zh-CN', { hour12: false });
}

function appendLog(type, text) {
  if (!logList) return;
  const row = document.createElement('div');
  row.className = `log-row ${type}`;
  row.innerHTML = `<strong>${type === 'sent' ? '发送' : type === 'recv' ? '接收' : '警告'}</strong> ${text} <span>${formatTime()}</span>`;
  logList.prepend(row);
  while (logList.children.length > 20) logList.removeChild(logList.lastChild);
}

function textToBytes(value, mode) {
  if (mode === 'hex') {
    const tokens = value.replace(/\s+/g, ' ').trim().split(' ').filter(Boolean);
    return Uint8Array.from(tokens.map((t) => parseInt(t, 16)));
  }
  return new TextEncoder().encode(value);
}

async function sendCommand(text, mode = 'ascii') {
  if (!state.writer || !state.connected) {
    appendLog('warn', '串口未连接，无法发送。');
    return;
  }
  try {
    const bytes = textToBytes(text, mode);
    await state.writer.write(bytes);
    appendLog('sent', text);
  } catch (error) {
    appendLog('warn', '发送失败：' + error.message);
  }
}

async function refreshPorts() {
  if (!('serial' in navigator)) {
    appendLog('warn', '当前浏览器不支持 Web Serial API。');
    return;
  }
  try {
    const ports = await navigator.serial.getPorts();
    const current = portSelect?.value || '';
    if (portSelect) {
      portSelect.innerHTML = '<option value="">请选择串口</option>';
      ports.forEach((port) => {
        const option = document.createElement('option');
        option.value = String(port.path || port?.getInfo?.().usbProductId || 'port');
        option.textContent = '已发现：' + (port.path || '串口');
        if (current === option.value) option.selected = true;
        portSelect.appendChild(option);
      });
    }
  } catch (error) {
    appendLog('warn', '刷新端口失败：' + error.message);
  }
}

async function connectSerial() {
  if (!('serial' in navigator)) {
    appendLog('warn', '当前浏览器不支持 Web Serial API。');
    return;
  }
  try {
    const selectedPort = portSelect?.value || '';
    const port = selectedPort
      ? (await navigator.serial.getPorts()).find((item) => String(item.path || item?.getInfo?.().usbProductId || 'port') === selectedPort)
      : await navigator.serial.requestPort();
    if (!port) throw new Error('未选择串口。');
    await port.open({ baudRate: Number(baudRateSelect?.value || 115200) });
    state.port = port;
    state.writer = port.writable?.getWriter() || null;
    state.reader = port.readable?.getReader() || null;
    state.connected = true;
    if (statusPort) statusPort.textContent = port.path || '已选择';
    setStatus('已连接', true);
    appendLog('recv', '串口已连接。');

    const readLoop = async () => {
      while (state.connected && state.reader) {
        try {
          const { value, done } = await state.reader.read();
          if (done) break;
          if (!value) continue;
          const text = new TextDecoder().decode(value);
          appendLog('recv', text.replace(/\n/g, ' '));
        } catch (error) {
          appendLog('warn', '读取失败：' + error.message);
          break;
        }
      }
      if (state.connected) {
        await disconnectSerial();
      }
    };
    readLoop();
  } catch (error) {
    appendLog('warn', '连接失败：' + error.message);
  }
}

async function disconnectSerial() {
  if (state.reader) {
    try { await state.reader.cancel(); } catch (error) {}
    state.reader = null;
  }
  if (state.writer) {
    try { await state.writer.releaseLock(); } catch (error) {}
    state.writer = null;
  }
  if (state.port) {
    try { await state.port.close(); } catch (error) {}
    state.port = null;
  }
  state.connected = false;
  setStatus('未连接', false);
}

connectBtn?.addEventListener('click', async () => {
  if (state.connected) {
    await disconnectSerial();
    return;
  }
  await connectSerial();
});

refreshPortsBtn?.addEventListener('click', async () => {
  await refreshPorts();
});

portSelect?.addEventListener('change', () => {
  if (portSelect?.value) {
    if (statusPort) statusPort.textContent = portSelect.value;
  }
});

sendBtn?.addEventListener('click', async () => {
  await sendCommand(sendInput?.value || '', sendModeSelect?.value || 'ascii');
});

commandButtonGrid?.addEventListener('click', (event) => {
  const btn = event.target.closest('.cmd-btn');
  if (!btn) return;
  const command = btn.dataset.command || btn.textContent.trim();
  const mode = btn.dataset.mode || 'ascii';
  sendInput.value = command;
  sendModeSelect.value = mode;
  sendCommand(command, mode);
});

addCommandBtn?.addEventListener('click', addCommand);
saveCommandBtn?.addEventListener('click', saveCurrentCommand);
deleteCommandBtn?.addEventListener('click', deleteSelectedCommand);

if (statusPort) statusPort.textContent = '未选择';
setStatus('未连接', false);
loadCommands();
renderCommands();
updateCommandForm(state.commands.find((item) => item.id === state.selectedCommandId) || state.commands[0]);
refreshPorts();

function parseHexByte(token) {
  const clean = token.replace(/^0x/i, '').replace(/[^0-9a-fA-F]/g, '');
  return clean.length ? parseInt(clean, 16) : null;
}

function parseProtocol() {
  const ruleText = document.getElementById('protocolRule')?.value || '{}';
  const inputText = document.getElementById('protocolInput')?.value || '';
  const resultBox = document.getElementById('protocolResult');

  try {
    const rule = JSON.parse(ruleText);
    const tokens = inputText
      .split(new RegExp(`\\s*${(rule.separator || ' ').replace(/[.*+?^${}()|[\]\\]/g, '\\$&')}\\s*`, 'g'))
      .map((item) => item.trim())
      .filter(Boolean);

    if (!tokens.length) {
      resultBox.innerHTML = '<p class="mini-label">请输入示例数据后再运行解析。</p>';
      return;
    }

    const bytes = tokens.map((token) => parseHexByte(token) ?? Number(token));
    const invalid = bytes.some((value) => Number.isNaN(value));

    if (invalid) {
      resultBox.innerHTML = '<p class="mini-label">数据格式解析失败，请使用十进制或十六进制字节。</p>';
      return;
    }

    const html = ['<p class="mini-label">解析结果（原始字节数：' + bytes.length + '）</p>'];

    (rule.fields || []).forEach((field) => {
      const start = Number(field.start || 0);
      const length = Number(field.length || 1);
      const end = start + length;
      const chunk = bytes.slice(start, end);
      let value = chunk.join(', ');

      if (field.type === 'hex') {
        value = chunk.map((item) => item.toString(16).toUpperCase().padStart(2, '0')).join(' ');
      } else if (field.type === 'int') {
        value = chunk.length ? chunk.reduce((sum, item) => sum * 256 + item, 0).toString() : '0';
      } else if (field.type === 'ascii') {
        value = chunk.map((item) => String.fromCharCode(item)).join('');
      }

      html.push('<div class="protocol-row"><strong>' + (field.name || '字段') + '</strong><span>' + value + '</span></div>');
    });

    resultBox.innerHTML = html.join('');
  } catch (error) {
    resultBox.innerHTML = '<p class="mini-label">规则格式错误，请检查 JSON。</p>';
  }
}

const parseBtn = document.getElementById('parseBtn');
if (parseBtn) {
  parseBtn.addEventListener('click', parseProtocol);
}
