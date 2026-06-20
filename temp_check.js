
// ═══════════════════════════════════════════
// 全局状态
// ═══════════════════════════════════════════
let ws = null;
let connectedAt = null;
let uptimeTimer = null;
let reqCounter = 0;
let currentFilter = 'all';
let stats = { sent: 0, recv: 0, err: 0 };

const $ = id => document.getElementById(id);

// ═══════════════════════════════════════════
// 连接管理
// ═══════════════════════════════════════════
function toggleConnection() {
  if (ws && ws.readyState === WebSocket.OPEN) {
    ws.close();
  } else {
    connect();
  }
}

function connect() {
  const addr = $('addrInput').value.trim();
  if (!addr) return;

  try {
    ws = new WebSocket(addr);
  } catch (e) {
    addLog('error', `连接地址无效: ${e.message}`);
    return;
  }

  setUI('connecting');
  addLog('system', `正在连接 ${addr} ...`);

  ws.onopen = () => {
    connectedAt = Date.now();
    setUI('connected');
    addLog('system', `✅ 已连接到 ${addr}`);
    startUptime();
  };

  ws.onmessage = (evt) => {
    stats.recv++;
    $('statRecv').textContent = stats.recv;
    let data = evt.data;
    try {
      data = JSON.parse(data);
      addLog('received', null, data);

      // 自动识别 get_config 响应，填充配置面板
      if (data.action === 'get_config' && data.type === 'response' && data.data) {
        populateConfigForm(data.data);
      }
      // 识别 update_config 成功响应
      if (data.action === 'update_config' && data.type === 'response') {
        $('cfgHint').textContent = '✅ ' + data.message;
        $('cfgHint').style.color = 'var(--green)';
        setTimeout(() => { $('cfgHint').style.color = ''; }, 3000);
      }
      if (data.action === 'update_config' && data.type === 'error') {
        $('cfgHint').textContent = '❌ ' + data.message;
        $('cfgHint').style.color = 'var(--red)';
        setTimeout(() => { $('cfgHint').style.color = ''; }, 3000);
      }

      // 入库相关响应处理
      handleIngestResponse(data);

      // 召回相关响应处理
      handleRecallResponse(data);

      // 连接成功后自动刷新数据库状态
      if (data.action === 'status' && data.type === 'response') {
        refreshDbStatus();
      }
    } catch {
      addLog('received', data);
    }
  };

  ws.onerror = () => {
    stats.err++;
    $('statErr').textContent = stats.err;
    addLog('error', '连接发生错误');
  };

  ws.onclose = (evt) => {
    setUI('disconnected');
    stopUptime();
    const reason = evt.reason || '无原因';
    addLog('system', `🔌 连接已断开 (code: ${evt.code}, reason: ${reason})`);
  };
}

function setUI(state) {
  const dot = $('statusDot');
  const text = $('statusText');
  const btn = $('connectBtn');
  const send = $('sendBtn');

  if (state === 'connecting') {
    dot.className = 'status-dot';
    dot.style.background = 'var(--yellow)';
    text.textContent = '连接中...';
    btn.textContent = '取消';
    btn.className = 'btn btn-disconnect';
    send.disabled = true;
  } else if (state === 'connected') {
    dot.className = 'status-dot online';
    dot.style.background = '';
    text.textContent = '已连接';
    btn.textContent = '断 开';
    btn.className = 'btn btn-disconnect';
    send.disabled = false;
    $('cfgLoadBtn').disabled = false;
    $('cfgSaveBtn').disabled = false;
    $('cfgHint').textContent = '已连接 — 可读取或保存配置';
    // 连接成功自动加载配置
    loadConfig();
  } else {
    dot.className = 'status-dot';
    dot.style.background = '';
    text.textContent = '未连接';
    btn.textContent = '连 接';
    btn.className = 'btn btn-connect';
    send.disabled = true;
    ws = null;
    $('cfgLoadBtn').disabled = true;
    $('cfgSaveBtn').disabled = true;
    $('cfgHint').textContent = '连接服务器后可读取和保存配置';
  }
}

// ═══════════════════════════════════════════
// 发送消息
// ═══════════════════════════════════════════
function sendMessage() {
  if (!ws || ws.readyState !== WebSocket.OPEN) return;

  const action = $('actionInput').value.trim();
  if (!action) {
    addLog('error', '请填写 action 操作类型');
    return;
  }

  let requestId = $('requestIdInput').value.trim();
  if (!requestId) {
    requestId = `req_${++reqCounter}_${Date.now().toString(36)}`;
    $('requestIdInput').value = requestId;
  }

  let data = {};
  const raw = $('dataInput').value.trim();
  if (raw && raw !== '{}') {
    try {
      data = JSON.parse(raw);
    } catch (e) {
      addLog('error', `Data JSON 解析失败: ${e.message}`);
      return;
    }
  }

  const msg = { action, request_id: requestId, data };
  const jsonStr = JSON.stringify(msg);

  ws.send(jsonStr);
  stats.sent++;
  $('statSent').textContent = stats.sent;
  addLog('sent', null, msg);

  // 清空 request_id 以便下次自动生成
  $('requestIdInput').value = '';
}

// ═══════════════════════════════════════════
// 快捷 Action
// ═══════════════════════════════════════════
function quickAction(action) {
  $('actionInput').value = action;

  // 预设常用 data
  const presets = {
    recall: JSON.stringify({ query: "你好", top_k: 5 }, null, 2),
    ingest: JSON.stringify({ source: "file", path: "" }, null, 2),
    backup: JSON.stringify({ mode: "incremental" }, null, 2),
    sync:   JSON.stringify({ direction: "cloud_to_local" }, null, 2),
    debug:  JSON.stringify({ cmd: "test" }, null, 2),
    embedding: JSON.stringify({ text: "这是一个测试文本，用于生成词向量" }, null, 2),
    embedding_batch: JSON.stringify({ texts: ["文本一", "文本二", "文本三"] }, null, 2),
    get_config: '{}',
    update_config: JSON.stringify({
      service: {
        chunk_size: 500,
        chunk_overlap: 50
      }
    }, null, 2),
    rerank: JSON.stringify({ 
      query: "什么是人工智能？", 
      documents: [
        "人工智能是计算机科学的一个分支",
        "今天天气很好",
        "机器学习是人工智能的核心技术"
      ],
      top_k: 2
    }, null, 2),
  };
  $('dataInput').value = presets[action] || '{}';
  $('requestIdInput').value = '';
  $('actionInput').focus();
}

// ═══════════════════════════════════════════
// 日志系统
// ═══════════════════════════════════════════
function addLog(type, rawText, jsonObj) {
  const container = $('logContainer');
  const entry = document.createElement('div');
  entry.className = `log-entry ${type}`;
  entry.dataset.type = type;

  const now = new Date();
  const time = `${pad(now.getHours())}:${pad(now.getMinutes())}:${pad(now.getSeconds())}.${String(now.getMilliseconds()).padStart(3,'0')}`;

  const tags = {
    sent:     '<span class="log-tag send-tag">SEND</span>',
    received: '<span class="log-tag recv-tag">RECV</span>',
    error:    '<span class="log-tag err-tag">ERR</span>',
    system:   '<span class="log-tag sys-tag">SYS</span>',
  };

  let body = '';
  if (jsonObj !== undefined) {
    body = `<div class="log-body">${syntaxHighlight(JSON.stringify(jsonObj, null, 2))}</div>`;
  } else if (rawText) {
    body = `<div class="log-body">${escapeHtml(rawText)}</div>`;
  }

  entry.innerHTML = `<span class="log-time">${time}</span>${tags[type] || ''}${body}`;

  // 过滤显示
  if (currentFilter !== 'all' && type !== currentFilter) {
    entry.style.display = 'none';
  }

  container.appendChild(entry);

  // 自动滚动到底部
  requestAnimationFrame(() => {
    container.scrollTop = container.scrollHeight;
  });

  // 限制最大条目数
  while (container.children.length > 500) {
    container.removeChild(container.firstChild);
  }
}

function clearLogs() {
  $('logContainer').innerHTML = '';
  stats = { sent: 0, recv: 0, err: 0 };
  $('statSent').textContent = '0';
  $('statRecv').textContent = '0';
  $('statErr').textContent = '0';
}

function setFilter(type, btn) {
  currentFilter = type;
  document.querySelectorAll('.filter-btn').forEach(b => b.classList.remove('active'));
  btn.classList.add('active');

  document.querySelectorAll('.log-entry').forEach(entry => {
    if (type === 'all' || entry.dataset.type === type) {
      entry.style.display = '';
    } else {
      entry.style.display = 'none';
    }
  });
}

// ═══════════════════════════════════════════
// 连接时长计时器
// ═══════════════════════════════════════════
function startUptime() {
  stopUptime();
  uptimeTimer = setInterval(() => {
    if (!connectedAt) return;
    const diff = Math.floor((Date.now() - connectedAt) / 1000);
    const h = Math.floor(diff / 3600);
    const m = Math.floor((diff % 3600) / 60);
    const s = diff % 60;
    $('statUptime').textContent = h > 0
      ? `${h}h ${pad(m)}m ${pad(s)}s`
      : `${pad(m)}m ${pad(s)}s`;
  }, 1000);
}

function stopUptime() {
  if (uptimeTimer) clearInterval(uptimeTimer);
  uptimeTimer = null;
  $('statUptime').textContent = '-';
}

// ═══════════════════════════════════════════
// 工具函数
// ═══════════════════════════════════════════
function pad(n) { return String(n).padStart(2, '0'); }

function escapeHtml(str) {
  return str.replace(/&/g,'&amp;').replace(/</g,'&lt;').replace(/>/g,'&gt;');
}

function syntaxHighlight(json) {
  json = escapeHtml(json);
  return json.replace(
    /("(\\u[a-fA-F0-9]{4}|\\[^u]|[^\\"])*"(\s*:)?|\b(true|false|null)\b|-?\d+(?:\.\d*)?(?:[eE][+\-]?\d+)?)/g,
    (match) => {
      let cls = 'json-num';
      if (/^"/.test(match)) {
        cls = /:$/.test(match) ? 'json-key' : 'json-str';
      } else if (/true|false/.test(match)) {
        cls = 'json-bool';
      } else if (/null/.test(match)) {
        cls = 'json-null';
      }
      return `<span class="${cls}">${match}</span>`;
    }
  );
}

// ═══════════════════════════════════════════
// 键盘快捷键
// ═══════════════════════════════════════════
document.addEventListener('keydown', (e) => {
  // Ctrl+Enter 发送
  if (e.ctrlKey && e.key === 'Enter') {
    e.preventDefault();
    sendMessage();
  }
  // Escape 断开连接
  if (e.key === 'Escape' && ws && ws.readyState === WebSocket.OPEN) {
    ws.close();
  }
});


// 自动检测：如果是通过 HTTP 服务访问，自动设置 WS 地址为当前 host
if (location.protocol === 'http:' || location.protocol === 'https:') {
  const wsProto = location.protocol === 'https:' ? 'wss:' : 'ws:';
  $('addrInput').value = wsProto + '//' + location.host;
}

// 启动提示
addLog('system', '🚀 RAG WebSocket 调试控制台已就绪，点击「连接」开始');
addLog('system', '💡 快捷键: Ctrl+Enter 发送 | Esc 断开连接');

// ═══════════════════════════════════════════
// 配置管理
// ═══════════════════════════════════════════
function toggleConfigPanel() {
  $('configPanel').classList.toggle('collapsed');
}

function loadConfig() {
  if (!ws || ws.readyState !== WebSocket.OPEN) return;

  $('cfgHint').textContent = '⏳ 正在读取配置...';
  $('cfgHint').style.color = 'var(--yellow)';

  const msg = {
    action: 'get_config',
    request_id: `cfg_load_${Date.now().toString(36)}`,
    data: {}
  };
  ws.send(JSON.stringify(msg));
  stats.sent++;
  $('statSent').textContent = stats.sent;
  addLog('sent', null, msg);
}

function saveConfig() {
  if (!ws || ws.readyState !== WebSocket.OPEN) return;

  // 从表单读取值，构建更新 JSON
  const updateData = {
    model: {
      embedding_provider: $('cfgEmbeddingProvider').value.trim(),
      embedding_api_url: $('cfgEmbeddingApiUrl').value.trim(),
      embedding_model_name: $('cfgEmbeddingModelName').value.trim(),
      rerank_provider: $('cfgRerankProvider').value.trim(),
      rerank_api_url: $('cfgRerankApiUrl').value.trim(),
      rerank_model_name: $('cfgRerankModelName').value.trim()
    },
    service: {
      chunk_size: parseInt($('cfgChunkSize').value) || 500,
      chunk_overlap: parseInt($('cfgChunkOverlap').value) || 50,
      recall_top_k: parseInt($('cfgRecallTopK').value) || 5,
      recall_temperature: parseFloat($('cfgRecallTemp').value) || 0.7,
      recall_similarity_threshold: parseFloat($('cfgRecallThreshold').value) || 0.5
    }
  };

  $('cfgHint').textContent = '⏳ 正在保存配置...';
  $('cfgHint').style.color = 'var(--yellow)';

  const msg = {
    action: 'update_config',
    request_id: `cfg_save_${Date.now().toString(36)}`,
    data: updateData
  };
  ws.send(JSON.stringify(msg));
  stats.sent++;
  $('statSent').textContent = stats.sent;
  addLog('sent', null, msg);
}

function populateConfigForm(data) {
  if (!data) return;

  // 填充 model 配置
  if (data.model) {
    const m = data.model;
    if (m.embedding_provider !== undefined) $('cfgEmbeddingProvider').value = m.embedding_provider;
    if (m.embedding_api_url !== undefined) $('cfgEmbeddingApiUrl').value = m.embedding_api_url;
    if (m.embedding_model_name !== undefined) $('cfgEmbeddingModelName').value = m.embedding_model_name;
    if (m.rerank_provider !== undefined) $('cfgRerankProvider').value = m.rerank_provider;
    if (m.rerank_api_url !== undefined) $('cfgRerankApiUrl').value = m.rerank_api_url;
    if (m.rerank_model_name !== undefined) $('cfgRerankModelName').value = m.rerank_model_name;
  }

  // 填充 service 配置
  if (data.service) {
    const s = data.service;
    if (s.chunk_size !== undefined) $('cfgChunkSize').value = s.chunk_size;
    if (s.chunk_overlap !== undefined) $('cfgChunkOverlap').value = s.chunk_overlap;
    if (s.recall_top_k !== undefined) $('cfgRecallTopK').value = s.recall_top_k;
    if (s.recall_temperature !== undefined) $('cfgRecallTemp').value = s.recall_temperature;
    if (s.recall_similarity_threshold !== undefined) $('cfgRecallThreshold').value = s.recall_similarity_threshold;
  }

  $('cfgHint').textContent = '✅ 配置已加载';
  $('cfgHint').style.color = 'var(--green)';
  setTimeout(() => { $('cfgHint').style.color = ''; $('cfgHint').textContent = '已连接 — 可读取或保存配置'; }, 3000);
  addLog('system', '⚙ 配置已自动加载到面板');
}

// ═══════════════════════════════════════════
// 入库操作面板
// ═══════════════════════════════════════════

let ingestMode = 'single'; // single | chunk | batch

function toggleIngestPanel() {
  const panel = $('ingest-panel');
  panel.classList.toggle('collapsed');
}

// ═══════════════════════════════════════════
// 拖拽上传 txt 文件入库
// ═══════════════════════════════════════════

let _dropZoneBound = false;
function bindDropZone() {
  if (_dropZoneBound) return;
  _dropZoneBound = true;
  const zone = document.getElementById('drop-zone');
  if (!zone) return;

  // 阻止全局拖拽默认行为（防止浏览器直接打开文件）
  ['dragenter','dragover','dragleave','drop'].forEach(function(evt) {
    document.addEventListener(evt, function(e) { e.preventDefault(); e.stopPropagation(); });
  });

  zone.addEventListener('dragenter', function() { zone.classList.add('dragover'); });
  zone.addEventListener('dragover', function(e) { e.preventDefault(); zone.classList.add('dragover'); });
  zone.addEventListener('dragleave', function(e) {
    if (!zone.contains(e.relatedTarget)) zone.classList.remove('dragover');
  });
  zone.addEventListener('drop', function(e) {
    zone.classList.remove('dragover');
    const files = e.dataTransfer.files;
    if (files.length > 0) processDroppedFiles(files);
  });
}

// DOM 就绪后绑定
if (document.readyState !== 'loading') bindDropZone();
else document.addEventListener('DOMContentLoaded', bindDropZone);

function handleFileSelect(e) {
  const files = e.target.files;
  if (files.length > 0) processDroppedFiles(files);
  e.target.value = '';
}

function processDroppedFiles(files) {
  if (!ws || ws.readyState !== WebSocket.OPEN) {
    $('ingest-hint').textContent = '❌ 请先连接服务器';
    $('ingest-hint').style.color = 'var(--red)';
    return;
  }
  const listEl = $('drop-file-list');
  listEl.innerHTML = '';
  const allowedExts = ['.txt','.md','.csv','.json','.log'];
  const fileArr = Array.from(files);

  fileArr.forEach(function(file) {
    const ext = '.' + file.name.split('.').pop().toLowerCase();
    if (!allowedExts.includes(ext)) {
      appendFileItem(listEl, file.name, formatSize(file.size), '不支持', 'err');
      return;
    }
    appendFileItem(listEl, file.name, formatSize(file.size), '读取中...', 'pending');
    const reader = new FileReader();
    reader.onload = function(evt) {
      const text = evt.target.result;
      if (!text || !text.trim()) {
        updateFileItem(listEl, file.name, '空文件', 'err');
        return;
      }
      // 根据当前入库模式发送
      const mode = ingestMode;
      let action, payload;
      if (mode === 'single') {
        action = 'ingest_single';
        payload = { text: text.trim() };
      } else if (mode === 'chunk') {
        action = 'ingest';
        payload = { text: text.trim() };
      } else {
        // batch 模式：按行拆分
        const lines = text.trim().split('
').filter(function(l) { return l.trim(); });
        action = 'ingest_batch';
        payload = { texts: lines };
      }
      payload.source = 'file:' + file.name;
      const msg = {
        type: 'request',
        action: action,
        request_id: 'file_' + Date.now() + '_' + Math.random().toString(36).slice(2,8),
        timestamp: new Date().toISOString(),
        data: payload
      };
      ws.send(JSON.stringify(msg));
      addLog('sent', action, msg);
      updateFileItem(listEl, file.name, '已发送', 'ok');
      $('ingest-hint').textContent = '⏳ 正在入库: ' + file.name;
      $('ingest-hint').style.color = 'var(--yellow)';
    };
    reader.onerror = function() {
      updateFileItem(listEl, file.name, '读取失败', 'err');
    };
    reader.readAsText(file, 'utf-8');
  });
}

function appendFileItem(container, name, size, status, cls) {
  const div = document.createElement('div');
  div.className = 'drop-file-item';
  div.setAttribute('data-name', name);
  div.innerHTML = '<span class="df-name">📄 ' + name + '</span>'
    + '<span class="df-size">' + size + '</span>'
    + '<span class="df-status ' + cls + '">' + status + '</span>';
  container.appendChild(div);
}

function updateFileItem(container, name, status, cls) {
  const items = container.querySelectorAll('.drop-file-item');
  for (let i = 0; i < items.length; i++) {
    if (items[i].getAttribute('data-name') === name) {
      const s = items[i].querySelector('.df-status');
      s.textContent = status;
      s.className = 'df-status ' + cls;
      break;
    }
  }
}

function formatSize(bytes) {
  if (bytes < 1024) return bytes + ' B';
  if (bytes < 1048576) return (bytes / 1024).toFixed(1) + ' KB';
  return (bytes / 1048576).toFixed(1) + ' MB';
}

function setIngestMode(mode) {
  ingestMode = mode;
  document.querySelectorAll('.ingest-mode .mode-btn').forEach(btn => {
    btn.classList.toggle('active', btn.id === 'mode-' + mode);
  });
  const hints = {
    single: '单条模式 · 文本直接向量化后存入，不做分块',
    chunk: '分块模式 · 自动按 chunk_size 切割，逐块向量化入库',
    batch: '批量模式 · 每行视为一条独立文本，逐条入库'
  };
  $('ingest-hint').textContent = hints[mode] || '';
}

function doIngest() {
  if (!ws || ws.readyState !== WebSocket.OPEN) {
    $('ingest-hint').textContent = '❌ 请先连接服务器';
    $('ingest-hint').style.color = 'var(--red)';
    return;
  }

  const text = $('ingest-text').value.trim();
  const source = $('ingest-source').value.trim() || 'direct';

  if (!text) {
    $('ingest-hint').textContent = '❌ 请输入要入库的文本';
    $('ingest-hint').style.color = 'var(--red)';
    return;
  }

  $('btn-ingest-go').disabled = true;
  $('ingest-hint').textContent = '⏳ 正在入库...';
  $('ingest-hint').style.color = 'var(--yellow)';

  let action, data;

  if (ingestMode === 'single') {
    action = 'ingest_single';
    data = { text: text };
  } else if (ingestMode === 'chunk') {
    action = 'ingest';
    data = { text: text, source: source };
  } else if (ingestMode === 'batch') {
    action = 'ingest_batch';
    const lines = text.split('\n').map(l => l.trim()).filter(l => l.length > 0);
    data = { texts: lines };
  }

  const msg = {
    type: 'request',
    action: action,
    request_id: 'ingest_' + Date.now(),
    timestamp: new Date().toISOString(),
    data: data
  };

  ws.send(JSON.stringify(msg));
  addLog('sent', msg.action, msg);
}

function refreshDbStatus() {
  if (!ws || ws.readyState !== WebSocket.OPEN) {
    $('ingest-hint').textContent = '❌ 请先连接服务器';
    $('ingest-hint').style.color = 'var(--red)';
    return;
  }

  $('ingest-hint').textContent = '⏳ 正在获取数据库状态...';
  $('ingest-hint').style.color = 'var(--yellow)';

  const msg = {
    type: 'request',
    action: 'db_status',
    request_id: 'db_status_' + Date.now(),
    timestamp: new Date().toISOString(),
    data: {}
  };

  ws.send(JSON.stringify(msg));
  addLog('sent', 'db_status', msg);
}

function showDeleteDialog() {
  if (!ws || ws.readyState !== WebSocket.OPEN) {
    $('ingest-hint').textContent = '❌ 请先连接服务器';
    $('ingest-hint').style.color = 'var(--red)';
    return;
  }
  const shardId = prompt('请输入分片 ID (shard_id):', 'shard_20260620_031200_a3f7b2c91e0d');
  if (!shardId) return;
  const entryId = prompt('请输入条目 ID (entry_id):', '');
  if (!entryId) return;
  const msg = { type: 'request', action: 'db_delete', request_id: 'db_delete_' + Date.now(), timestamp: new Date().toISOString(), data: { shard_id: shardId, entry_id: entryId } };
  ws.send(JSON.stringify(msg));
  addLog('sent', 'db_delete', msg);
}

function showRebuildDialog() {
  if (!ws || ws.readyState !== WebSocket.OPEN) {
    $('ingest-hint').textContent = '❌ 请先连接服务器';
    $('ingest-hint').style.color = 'var(--red)';
    return;
  }
  const shardId = prompt('请输入分片 ID（留空=重建全部）:', '');
  const msg = { type: 'request', action: 'db_rebuild', request_id: 'db_rebuild_' + Date.now(), timestamp: new Date().toISOString(), data: { shard_id: shardId || '' } };
  ws.send(JSON.stringify(msg));
  addLog('sent', 'db_rebuild', msg);
}

function showReadDialog() {
  if (!ws || ws.readyState !== WebSocket.OPEN) {
    $('ingest-hint').textContent = '❌ 请先连接服务器';
    $('ingest-hint').style.color = 'var(--red)';
    return;
  }
  const shardId = prompt('请输入分片 ID (shard_id):', 'shard_20260620_031200_a3f7b2c91e0d');
  if (!shardId) return;
  const entryId = prompt('请输入条目 ID (entry_id):', '');
  if (!entryId) return;
  const msg = { type: 'request', action: 'db_read', request_id: 'db_read_' + Date.now(), timestamp: new Date().toISOString(), data: { shard_id: shardId, entry_id: entryId } };
  ws.send(JSON.stringify(msg));
  addLog('sent', 'db_read', msg);
}

function runBenchmark() {
  if (!ws || ws.readyState !== WebSocket.OPEN) {
    $('ingest-hint').textContent = '❌ 请先连接服务器';
    $('ingest-hint').style.color = 'var(--red)';
    return;
  }

  $('ingest-hint').textContent = '⏳ 正在运行性能测试（约5秒）...';
  $('ingest-hint').style.color = 'var(--yellow)';

  const msg = {
    type: 'request',
    action: 'vector_benchmark',
    request_id: 'bench_' + Date.now(),
    timestamp: new Date().toISOString(),
    data: { dimension: 768, count: 1000, iterations: 100 }
  };

  ws.send(JSON.stringify(msg));
  addLog('sent', 'vector_benchmark', msg);
}

// 更新数据库状态面板
function updateDbStats(data) {
  if (data && typeof data.total_shards === 'number') {
    $('stat-shards').textContent = data.total_shards;
    $('stat-entries').textContent = data.total_entries;
    $('stat-disk').textContent = (data.disk_usage_mb || 0) + ' MB';
  }
}

// 入库响应处理（在 onMessage 中追加识别）
function handleIngestResponse(data) {
  // 入库成功
  if ((data.action === 'ingest' || data.action === 'ingest_single' || data.action === 'ingest_batch') && data.type === 'response') {
    const d = data.data || {};
    $('ingest-hint').textContent = '✅ ' + data.message;
    $('ingest-hint').style.color = 'var(--green)';
    $('btn-ingest-go').disabled = false;
    // 自动刷新状态
    setTimeout(() => refreshDbStatus(), 500);
  }
  // 入库失败
  if ((data.action === 'ingest' || data.action === 'ingest_single' || data.action === 'ingest_batch') && data.type === 'error') {
    $('ingest-hint').textContent = '❌ ' + data.message;
    $('ingest-hint').style.color = 'var(--red)';
    $('btn-ingest-go').disabled = false;
  }
  // 数据库状态
  if (data.action === 'db_status' && data.type === 'response') {
    updateDbStats(data.data);
    $('ingest-hint').textContent = '✅ 数据库状态已刷新';
    $('ingest-hint').style.color = 'var(--green)';
    setTimeout(() => { $('ingest-hint').style.color = ''; $('ingest-hint').textContent = '单条模式 · 文本直接向量化后存入，不做分块'; }, 3000);
  }
  // 性能测试
  if (data.action === 'vector_benchmark' && data.type === 'response') {
    const d = data.data || {};
    const qps = d.comparisons_per_second ? (d.comparisons_per_second / 1000).toFixed(1) + 'K' : '?';
    const ms = d.search_top5_ms ? d.search_top5_ms.toFixed(2) : '?';
    $('ingest-hint').textContent = `✅ SIMD=${d.simd_mode}, 比较速度=${qps}/s, Top5搜索=${ms}ms`;
    $('ingest-hint').style.color = 'var(--green)';
  }
}

// ═══════════════════════════════════════════
// 召回检索面板
// ═══════════════════════════════════════════

function toggleRecallPanel() {
  $('recall-panel').classList.toggle('collapsed');
}

function doRecall() {
  if (!ws || ws.readyState !== WebSocket.OPEN) {
    $('recall-hint').textContent = '❌ 请先连接服务器';
    $('recall-hint').style.color = 'var(--red)';
    return;
  }
  const query = $('recall-query').value.trim();
  if (!query) {
    $('recall-hint').textContent = '❌ 请输入查询文本';
    $('recall-hint').style.color = 'var(--red)';
    return;
  }
  $('btn-recall-go').disabled = true;
  $('recall-hint').textContent = '⏳ 正在召回...';
  $('recall-hint').style.color = 'var(--yellow)';
  $('recall-results').innerHTML = '';

  const msg = {
    type: 'request',
    action: 'recall',
    request_id: 'recall_' + Date.now(),
    timestamp: new Date().toISOString(),
    data: {
      query: query,
      top_k: parseInt($('recall-topk').value) || 5,
      threshold: parseFloat($('recall-threshold').value) || 0,
      rerank: $('recall-rerank').checked
    }
  };
  ws.send(JSON.stringify(msg));
  addLog('sent', 'recall', msg);
}

function doRecallStats() {
  if (!ws || ws.readyState !== WebSocket.OPEN) {
    $('recall-hint').textContent = '❌ 请先连接服务器';
    $('recall-hint').style.color = 'var(--red)';
    return;
  }
  $('recall-hint').textContent = '⏳ 正在获取召回统计...';
  $('recall-hint').style.color = 'var(--yellow)';
  const msg = {
    type: 'request', action: 'recall_stats',
    request_id: 'recall_stats_' + Date.now(),
    timestamp: new Date().toISOString(), data: {}
  };
  ws.send(JSON.stringify(msg));
  addLog('sent', 'recall_stats', msg);
}

function doRecallDirect() {
  if (!ws || ws.readyState !== WebSocket.OPEN) {
    $('recall-hint').textContent = '❌ 请先连接服务器';
    $('recall-hint').style.color = 'var(--red)';
    return;
  }
  const shardId = prompt('请输入分片 ID:', 'shard_20260620_031200_a3f7b2c91e0d');
  if (!shardId) return;
  const topK = parseInt($('recall-topk').value) || 5;
  $('recall-hint').textContent = '⏳ 直接检索中...';
  $('recall-hint').style.color = 'var(--yellow)';
  $('recall-results').innerHTML = '';
  const msg = {
    type: 'request', action: 'recall_direct',
    request_id: 'recall_direct_' + Date.now(),
    timestamp: new Date().toISOString(),
    data: { shard_id: shardId, top_k: topK }
  };
  ws.send(JSON.stringify(msg));
  addLog('sent', 'recall_direct', msg);
}

function renderRecallResults(data) {
  const results = data.results || [];
  const container = $('recall-results');
  if (!results.length) {
    container.innerHTML = '<div class="recall-card"><div class="rc-text" style="color:var(--text-dim)">无匹配结果</div></div>';
    return;
  }
  let html = '';
  results.forEach(function(r, i) {
    const score = r.rerank_score || r.score || 0;
    const cls = score >= 0.7 ? 'high' : score >= 0.4 ? 'mid' : 'low';
    const text = r.text ? (r.text.length > 200 ? r.text.substring(0, 200) + '...' : r.text) : '(无文本)';
    html += '<div class="recall-card">'
      + '<div class="rc-head"><span class="rc-score ' + cls + '">' + score.toFixed(4) + '</span>'
      + '<span class="rc-id">#' + (i+1) + ' ' + (r.id || '') + '</span></div>'
      + '<div class="rc-text">' + text.replace(/</g,'&lt;') + '</div>'
      + '<div class="rc-meta">分片: ' + (r.shard_id || '-') + ' | 长度: ' + (r.text_length || 0) + ' 字符'
      + (r.vector_score ? ' | 向量分: ' + r.vector_score.toFixed(4) : '')
      + '</div></div>';
  });
  container.innerHTML = html;
}

function handleRecallResponse(data) {
  // 召回结果
  if (data.action === 'recall' && data.type === 'response') {
    const d = data.data || {};
    $('btn-recall-go').disabled = false;
    $('recall-hint').textContent = '✅ ' + data.message;
    $('recall-hint').style.color = 'var(--green)';
    renderRecallResults(d);
  }
  if (data.action === 'recall' && data.type === 'error') {
    $('btn-recall-go').disabled = false;
    $('recall-hint').textContent = '❌ ' + data.message;
    $('recall-hint').style.color = 'var(--red)';
  }
  // 直接检索
  if (data.action === 'recall_direct' && data.type === 'response') {
    const d = data.data || {};
    $('recall-hint').textContent = '✅ ' + data.message;
    $('recall-hint').style.color = 'var(--green)';
    // 转换为统一格式
    const converted = { results: (d.results || []).map(function(r) {
      return { id: r.id, score: r.score, text: r.text, shard_id: d.shard_id, text_length: r.text_length };
    })};
    renderRecallResults(converted);
  }
  if (data.action === 'recall_direct' && data.type === 'error') {
    $('recall-hint').textContent = '❌ ' + data.message;
    $('recall-hint').style.color = 'var(--red)';
  }
  // 召回统计
  if (data.action === 'recall_stats' && data.type === 'response') {
    const d = data.data || {};
    let hint = '✅ 总向量: ' + d.total_vectors + ' | 分片: ' + d.total_shards + ' | SIMD: ' + d.simd_support;
    if (d.recall_config) hint += ' | TopK=' + d.recall_config.top_k + ' 阈值=' + d.recall_config.threshold;
    $('recall-hint').textContent = hint;
    $('recall-hint').style.color = 'var(--green)';
    // 渲染分片详情
    if (d.shards && d.shards.length) {
      let html = '';
      d.shards.forEach(function(s) {
        html += '<div class="recall-card">'
          + '<div class="rc-head"><span style="color:var(--blue);font-weight:600">' + s.shard_id + '</span>'
          + '<span class="rc-id">' + s.vector_count + ' 向量</span></div>'
          + '<div class="rc-meta">维度: ' + s.vector_dim + ' | 数据量: ' + s.vector_data_mb + ' MB | SIMD: ' + s.simd_mode + '</div>'
          + '</div>';
      });
      $('recall-results').innerHTML = html;
    }
  }
}
