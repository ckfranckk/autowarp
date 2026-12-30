#!/usr/bin/env node
// AutoWARP — vigia serviços locais da família OpenCode (OpenCode, SpikerCode, Archive Code, forks),
// detecta o fim do limite gratuito na sessão, troca o IP do Cloudflare WARP até sair um IP novo
// e reenvia a continuação na mesma sessão. Só biblioteca padrão do Node.
import fs from 'node:fs';
import path from 'node:path';
import os from 'node:os';
import net from 'node:net';
import tls from 'node:tls';
import { execFile, spawn } from 'node:child_process';
import { fileURLToPath } from 'node:url';

const SCRIPT = fileURLToPath(import.meta.url);
const VERSION = '3.0.0';
const HOME = os.homedir();
const APPDATA = process.env.APPDATA || path.join(HOME, 'AppData', 'Roaming');
const LOCALAPPDATA = process.env.LOCALAPPDATA || path.join(HOME, 'AppData', 'Local');

const STATE_DIR = process.env.AUTOWARP_STATE_DIR || (process.platform === 'win32'
  ? path.join(LOCALAPPDATA, 'autowarp')
  : path.join(process.env.XDG_STATE_HOME || path.join(HOME, '.local', 'state'), 'autowarp'));
const STATE_FILE = path.join(STATE_DIR, 'state.json');
const LOG_FILE = path.join(STATE_DIR, 'autowarp.log');
const PID_FILE = path.join(STATE_DIR, 'daemon.pid');
const STOP_FILE = path.join(STATE_DIR, 'stop.flag');
const CONFIG_FILE = process.env.AUTOWARP_CONFIG || path.join(STATE_DIR, 'config.json');

const DEFAULTS = {
  // 'auto' varre os locais conhecidos; 'listed' usa só serviceFiles (testes / uso restrito)
  discovery: 'auto',
  pollMs: 3000,
  discoveryTtlMs: 15000,
  recentMinutes: 60,
  startGraceMinutes: 15,
  continuation: 'Continue de onde você parou. Retome exatamente a tarefa anterior do ponto em que foi interrompida e siga até concluir.',
  ipProbeUrl: 'https://www.cloudflare.com/cdn-cgi/trace',
  warpCli: '',
  warpArgs: [],
  maxRotateAttempts: 12,
  rotateFailWaitMs: 15000,
  rotateCooldownMs: 12000,
  // Se o WARP estiver em modo proxy/DoH (conectado mas sem túnel), põe em modo túnel na troca.
  ensureTunnelMode: true,
  serviceFiles: [],
  limitsFiles: [],
  patterns: [],
  // v3: saída de emergência quando o WARP não resolve o limite (cota por IP é dividida
  // com outros usuários do WARP). 'warp' = só WARP; 'proxy' = só proxy; 'warp-then-proxy'
  // = WARP primeiro e proxy depois de N tentativas sem progresso.
  strategy: 'warp-then-proxy',
  proxies: [],               // ex.: ['http://usuario:senha@host:porta'] (http/https; socks5 não é verificado)
  warpAttemptsBeforeProxy: 5, // tentativas sem progresso (troca falha ou limite recorrente) antes do proxy
  proxyReturnMinutes: 60,     // sem limites por tanto tempo → volta ao WARP
};

// Textos reais de limite (opencode zen free) + travões de espera do SpikerCode.
const LIMIT_PATTERNS = [
  /provider\.free-limit/i,
  /FreeUsageLimitError/i,
  /free usage limit/i,
  /used today['’]?s free (?:messages|usage)/i,
  /free (?:messages|quota|usage)\b[^\n]{0,60}\b(?:limit|reached|exhausted|exceeded)/i,
  /limite (?:de uso )?gratuit/i,
  /mensagens gratuitas[^\n]{0,40}(?:hoje|limite|esgotad)/i,
  /provedor (?:em espera at[eé]|atingiu um limite)/i,
];

function loadConfig() {
  let user = {};
  try {
    user = JSON.parse(fs.readFileSync(CONFIG_FILE, 'utf8'));
    if (!user || typeof user !== 'object' || Array.isArray(user)) throw new Error('o arquivo precisa ser um objeto JSON');
  } catch (e) {
    if (e.code !== 'ENOENT') console.error('[autowarp] config inválida em ' + CONFIG_FILE + ': ' + e.message);
    user = {};
  }
  const userPatterns = Array.isArray(user.patterns) ? user.patterns : [];
  const cfg = { ...DEFAULTS, ...user };
  if (!['warp', 'proxy', 'warp-then-proxy'].includes(cfg.strategy)) {
    console.error('[autowarp] strategy inválida (' + cfg.strategy + '); usando warp-then-proxy');
    cfg.strategy = 'warp-then-proxy';
  }
  if (!Array.isArray(cfg.proxies)) cfg.proxies = cfg.proxies ? [String(cfg.proxies)] : [];
  cfg.proxies = cfg.proxies.map(parseProxyUrl).filter(Boolean);
  if (typeof cfg.warpAttemptsBeforeProxy !== 'number' || !(cfg.warpAttemptsBeforeProxy >= 1)) cfg.warpAttemptsBeforeProxy = DEFAULTS.warpAttemptsBeforeProxy;
  if (typeof cfg.proxyReturnMinutes !== 'number' || !(cfg.proxyReturnMinutes > 0)) cfg.proxyReturnMinutes = DEFAULTS.proxyReturnMinutes;
  cfg.patterns = [...LIMIT_PATTERNS, ...userPatterns.map(p => p instanceof RegExp ? p : new RegExp(String(p), 'i'))];
  return cfg;
}

function isLimitError(cfg, error) {
  if (!error || typeof error !== 'object') return false;
  if (error.type === 'provider.free-limit') return true;
  const text = [error.type, error.message, error.response?.body].filter(Boolean).join('\n');
  return cfg.patterns.some(re => re.test(text));
}

// ---------- utilidades ----------
const ensureStateDir = () => fs.mkdirSync(STATE_DIR, { recursive: true });
let mirrorConsole = false;

function log(msg) {
  const line = `[${new Date().toISOString()}] ${msg}`;
  if (mirrorConsole) console.log(line);
  try {
    ensureStateDir();
    try {
      if (fs.statSync(LOG_FILE).size > 2 * 1024 * 1024) {
        fs.rmSync(LOG_FILE + '.1', { force: true });
        fs.renameSync(LOG_FILE, LOG_FILE + '.1');
      }
    } catch {}
    fs.appendFileSync(LOG_FILE, line + '\r\n');
  } catch {}
}

let stopping = false;
function stopRequested() {
  if (stopping) return true;
  try { if (fs.existsSync(STOP_FILE)) { stopping = true; return true; } } catch {}
  return false;
}

function interruptibleSleep(ms) {
  return new Promise(resolve => {
    const deadline = Date.now() + ms;
    const timer = setInterval(() => {
      if (Date.now() >= deadline || stopRequested()) { clearInterval(timer); resolve(); }
    }, 150);
  });
}

const sleep = ms => new Promise(resolve => setTimeout(resolve, ms));
const fmtDateTime = ms => ms ? new Date(ms).toLocaleString('pt-BR') : '-';
const fmtAgo = ms => { if (!ms) return 'nunca'; const s = Math.max(0, Math.round((Date.now() - ms) / 1000)); return s < 90 ? `há ${s}s` : `há ${Math.round(s / 60)}min`; };
const shortTitle = s => (s.title || s.id || '?').slice(0, 48);

function basic(password) {
  return 'Basic ' + Buffer.from('opencode:' + password).toString('base64');
}

function readPid() {
  try { const n = Number(fs.readFileSync(PID_FILE, 'utf8').trim()); return Number.isInteger(n) && n > 0 ? n : null; } catch { return null; }
}
function isAlive(pid) {
  try { process.kill(pid, 0); return true; } catch (e) { return e.code === 'EPERM'; }
}

function readState() {
  try {
    const s = JSON.parse(fs.readFileSync(STATE_FILE, 'utf8'));
    if (s && s.version === 1) { s.handled ||= {}; s.streaks ||= {}; s.lastEvents ||= []; s.stats ||= {}; s.services ||= []; return s; }
  } catch {}
  return { version: 1, handled: {}, streaks: {}, lastEvents: [], stats: { detected: 0, rotations: 0, continuations: 0, failures: 0 }, heartbeat: 0, services: [] };
}
function writeState(s) {
  ensureStateDir();
  const tmp = STATE_FILE + '.' + process.pid + '.tmp';
  fs.writeFileSync(tmp, JSON.stringify(s, null, 2));
  fs.renameSync(tmp, STATE_FILE);
}

// ---------- HTTP contra o serviço OpenCode ----------
async function api(svc, method, route, body, timeoutMs = 10000) {
  const headers = { Authorization: basic(svc.password) };
  if (body !== undefined) headers['Content-Type'] = 'application/json';
  const res = await fetch(svc.origin + route, {
    method, headers,
    body: body === undefined ? undefined : JSON.stringify(body),
    signal: AbortSignal.timeout(timeoutMs),
  });
  const text = await res.text();
  let json = null;
  try { json = JSON.parse(text); } catch {}
  return { ok: res.ok, status: res.status, json, text };
}

function normalizeOrigin(raw) {
  try {
    const u = new URL(raw);
    if (u.protocol !== 'http:' && u.protocol !== 'https:') return '';
    if (u.hostname === '0.0.0.0') u.hostname = '127.0.0.1';
    return u.origin;
  } catch { return ''; }
}

// ---------- descoberta de serviços ----------
function listServiceCandidates(cfg) {
  const files = new Set();
  const addDir = dir => {
    try { for (const name of fs.readdirSync(dir)) if (/^service.*\.json$/i.test(name)) files.add(path.join(dir, name)); } catch {}
  };
  if (cfg.discovery !== 'listed') {
    addDir(path.join(HOME, '.local', 'state', 'opencode'));
    addDir(path.join(HOME, '.config', 'opencode'));
    if (process.env.XDG_STATE_HOME) addDir(path.join(process.env.XDG_STATE_HOME, 'opencode'));
    if (process.env.XDG_CONFIG_HOME) addDir(path.join(process.env.XDG_CONFIG_HOME, 'opencode'));
    try {
      for (const app of fs.readdirSync(APPDATA)) {
        addDir(path.join(APPDATA, app, 'xdg', 'state', 'opencode'));
        addDir(path.join(APPDATA, app, 'xdg', 'config', 'opencode'));
      }
    } catch {}
  }
  for (const f of cfg.serviceFiles || []) if (f) files.add(path.resolve(f));
  if (process.env.AUTOWARP_SERVICE_FILES) for (const f of process.env.AUTOWARP_SERVICE_FILES.split(';')) if (f.trim()) files.add(path.resolve(f.trim()));
  return [...files];
}

function candidateFromFile(file) {
  let j;
  try { j = JSON.parse(fs.readFileSync(file, 'utf8')); } catch { return null; }
  if (!j || typeof j.password !== 'string' || !j.password) return null;
  let origin = '';
  if (typeof j.url === 'string' && j.url) origin = normalizeOrigin(j.url);
  else if (Number.isInteger(j.port) && j.port > 0 && j.port < 65536) origin = 'http://127.0.0.1:' + j.port;
  if (!origin) return null;
  return { origin, password: j.password, file };
}

function serviceLabel(file, origin) {
  const rel = path.relative(HOME, file).replace(/\\/g, '/');
  const app = rel.match(/^AppData\/Roaming\/([^/]+)\//);
  if (app) return app[1].replace(/^ai\./, '').replace(/\.desktop$/, '');
  if (rel.startsWith('.config/opencode')) return 'opencode (config)';
  if (rel.startsWith('.local/state/opencode')) return 'opencode (state)';
  return rel || origin;
}

async function probeInfo(origin, password) {
  try {
    const res = await fetch(origin + '/api/info', { headers: { Authorization: basic(password) }, signal: AbortSignal.timeout(1800) });
    if (!res.ok) return null;
    const j = await res.json();
    // O /api/info da família OpenCode traz paths + capabilities; outros apps na mesma porta não.
    if (!j || typeof j !== 'object' || typeof j.version !== 'string' || !j.paths || typeof j.paths !== 'object') return null;
    return j;
  } catch { return null; }
}

async function discover(cfg) {
  const byOrigin = new Map();
  const cands = [];
  for (const file of listServiceCandidates(cfg)) {
    const c = candidateFromFile(file);
    if (c && !cands.some(x => x.origin === c.origin)) cands.push(c);
  }
  const probes = await Promise.all(cands.map(async c => ({ c, info: await probeInfo(c.origin, c.password) })));
  for (const { c, info } of probes) {
    if (!info || byOrigin.has(c.origin)) continue;
    byOrigin.set(c.origin, { origin: c.origin, password: c.password, file: c.file, label: serviceLabel(c.file, c.origin), version: info.version, pid: info.pid });
  }
  return byOrigin;
}

// ---------- WARP ----------
function warpPaths(cfg) {
  if (cfg.warpCli) return { cli: cfg.warpCli, prefix: cfg.warpArgs || [] };
  if (process.platform !== 'win32') return { cli: 'warp-cli', prefix: [] };
  const roots = [process.env.ProgramW6432, process.env.ProgramFiles, 'C:\\Program Files', 'C:\\Program Files (x86)'].filter(Boolean);
  for (const root of roots) {
    const file = path.join(root, 'Cloudflare', 'Cloudflare WARP', 'warp-cli.exe');
    if (fs.existsSync(file)) return { cli: file, prefix: [] };
  }
  return { cli: '', prefix: [] };
}

function warpRun(cfg, args, timeout = 15000) {
  const w = warpPaths(cfg);
  if (!w.cli) return Promise.reject(new Error('warp-cli.exe não encontrado (Cloudflare WARP instalado?)'));
  return new Promise((resolve, reject) => {
    execFile(w.cli, [...w.prefix, '--no-ansi', ...args], { windowsHide: true, timeout, maxBuffer: 256 * 1024 }, (error, stdout, stderr) => {
      if (error) return reject(new Error(String(stderr || stdout || error.message).trim().slice(0, 300)));
      resolve(String(stdout || '').trim());
    });
  });
}

async function warpConnected(cfg) {
  try { return /Status update:\s*Connected\b/i.test(await warpRun(cfg, ['status'])); } catch { return false; }
}

async function waitWarp(cfg, want, ms) {
  const deadline = Date.now() + ms;
  for (;;) {
    if ((await warpConnected(cfg)) === want) return;
    if (Date.now() > deadline || stopRequested()) throw new Error(want ? 'o WARP não conectou a tempo' : 'o WARP não desconectou a tempo');
    await interruptibleSleep(500);
  }
}

async function traceEgress(cfg, timeoutMs = 8000) {
  const res = await fetch(cfg.ipProbeUrl, { signal: AbortSignal.timeout(timeoutMs), cache: 'no-store' });
  if (!res.ok) throw new Error('verificação de IP retornou HTTP ' + res.status);
  const fields = {};
  for (const line of (await res.text()).trim().split(/\r?\n/)) {
    const i = line.indexOf('=');
    if (i > 0) fields[line.slice(0, i)] = line.slice(i + 1);
  }
  if (!fields.ip) throw new Error('resposta da verificação de IP sem campo ip');
  return { ip: fields.ip, warp: ['on', 'plus'].includes(String(fields.warp || '').toLowerCase()) };
}

// Reconecta o túnel até o IP de saída mudar de verdade. Nunca desconecta para valer sem reconectar.
async function rotateWarp(cfg) {
  let base = '';
  let before = null;
  try { before = await traceEgress(cfg); base = before.ip; } catch (e) { log('aviso: não li o IP atual antes da troca (' + e.message + ')'); }

  let connected = await warpConnected(cfg);
  // Cliente conectado mas tráfego saindo direto = modo proxy/DoH (sem túnel): o IP do WARP não afeta o CLI.
  if (connected && before && !before.warp && cfg.ensureTunnelMode) {
    try {
      await warpRun(cfg, ['mode', 'warp']);
      log('WARP estava conectado sem túnel (modo proxy/DoH); mudei para o modo túnel');
      try { await warpRun(cfg, ['disconnect']); await waitWarp(cfg, false, 15000); } catch {}
      await warpRun(cfg, ['connect']); await waitWarp(cfg, true, 45000);
      connected = true;
    } catch (e) {
      log('aviso: não consegui pôr o WARP em modo túnel: ' + e.message);
    }
  }
  if (!connected) { await warpRun(cfg, ['connect']); await waitWarp(cfg, true, 45000); }

  let cur = null;
  for (let i = 0; i < 5; i++) {
    if (stopRequested()) throw new Error('parado');
    try { const e = await traceEgress(cfg); if (e.warp) { cur = e; break; } } catch {}
    await interruptibleSleep(800);
  }
  if (!cur) throw new Error('o tráfego não está saindo pelo WARP depois de conectar');
  if (!base || cur.ip !== base) return { ip: cur.ip, attempts: 0 };

  let last = cur.ip;
  for (let attempt = 1; attempt <= cfg.maxRotateAttempts; attempt++) {
    if (stopRequested()) throw new Error('parado');
    await warpRun(cfg, ['disconnect']);
    await waitWarp(cfg, false, 15000);
    await warpRun(cfg, ['connect']);
    await waitWarp(cfg, true, 45000);

    let egress = null, lastErr = null;
    for (let i = 0; i < 5; i++) {
      try { const e = await traceEgress(cfg); if (e.warp) { egress = e; break; } lastErr = new Error('tráfego ainda fora do WARP'); } catch (e) { lastErr = e; }
      await interruptibleSleep(800);
    }
    if (!egress) { log(`WARP: verificação sem resposta na tentativa ${attempt} (${lastErr?.message || 'sem detalhe'})`); await interruptibleSleep(1500); continue; }
    if (egress.ip !== base) return { ip: egress.ip, attempts: attempt };
    last = egress.ip;
    await interruptibleSleep(1000 + attempt * 200);
  }
  throw new Error(`o WARP reconectou ${cfg.maxRotateAttempts} vezes e voltou sempre o mesmo IP (${last})`);
}

// ---------- proxy de saída (v3) ----------
// A cota gratuita de provedores é cobrada por IP de saída; os IPs do WARP são compartilhados
// com outros usuários, então rodar a rotação não garante IP "virgem". Um proxy próprio muda
// o IP de saída do CLI da família OpenCode via as variáveis HTTP(S)_PROXY no service*.json
// (o mesmo mecanismo que o próprio SpikerCode usa) + restart do serviço.
const PROXY_ENV_KEYS = ['HTTP_PROXY', 'HTTPS_PROXY', 'http_proxy', 'https_proxy', 'NO_PROXY', 'no_proxy'];

function parseProxyUrl(raw) {
  const s = String(raw || '').trim();
  if (!s) return null;
  let u;
  try { u = new URL(s); } catch { log('proxy ignorado (URL inválida): ' + s); return null; }
  if (u.protocol === 'socks5:' || u.protocol === 'socks4:' || u.protocol.startsWith('socks')) {
    log('proxy ignorado (socks não é verificado nesta versão; use http/https): ' + s);
    return null;
  }
  if (u.protocol !== 'http:' && u.protocol !== 'https:') { log('proxy ignorado (protocolo não suportado): ' + s); return null; }
  if (!u.hostname) { log('proxy ignorado (sem host): ' + s); return null; }
  return s.replace(/\/$/, '');
}

// Túnel CONNECT com biblioteca padrão; devolve o socket já tunelado.
function connectViaProxy(proxyUrl, targetHost, targetPort, timeoutMs = 10000) {
  return new Promise((resolve, reject) => {
    const pu = new URL(proxyUrl);
    const port = Number(pu.port) || (pu.protocol === 'https:' ? 443 : 80);
    const sock = net.connect({ host: pu.hostname, port }, () => {
      let head = 'CONNECT ' + targetHost + ':' + targetPort + ' HTTP/1.1\r\nHost: ' + targetHost + ':' + targetPort + '\r\n';
      if (pu.username || pu.password) {
        head += 'Proxy-Authorization: Basic ' + Buffer.from(decodeURIComponent(pu.username) + ':' + decodeURIComponent(pu.password)).toString('base64') + '\r\n';
      }
      head += '\r\n';
      sock.write(head);
    });
    let buf = '';
    const fail = e => { try { sock.destroy(); } catch {} reject(e); };
    const timer = setTimeout(() => fail(new Error('tempo esgotado no CONNECT do proxy')), timeoutMs);
    sock.on('error', e => { clearTimeout(timer); fail(e); });
    sock.on('data', function onData(chunk) {
      buf += chunk.toString('latin1');
      const end = buf.indexOf('\r\n\r\n');
      if (end < 0) return;
      clearTimeout(timer);
      sock.removeListener('data', onData);
      const status = Number((buf.match(/^HTTP\/\d\.\d (\d{3})/) || [])[1]);
      if (status !== 200) { fail(new Error('proxy recusou o CONNECT (HTTP ' + status + ')')); return; }
      const rest = buf.slice(end + 4);
      sock.unshift(Buffer.from(rest, 'latin1'));
      resolve(sock);
    });
  });
}

// Confere o IP de saída *através do proxy* (túnel CONNECT até o ipProbeUrl).
export async function probeProxyEgress(proxyUrl, ipProbeUrl, timeoutMs = 10000) {
  const { default: http } = await import('node:http');
  const { default: https } = await import('node:https');
  const target = new URL(ipProbeUrl);
  const port = Number(target.port) || (target.protocol === 'https:' ? 443 : 80);
  const raw = await connectViaProxy(proxyUrl, target.hostname, port, timeoutMs);
  const sock = target.protocol === 'https:'
    ? tls.connect({ socket: raw, servername: target.hostname })
    : raw;
  try {
    const lib = target.protocol === 'https:' ? https : http;
    const res = await new Promise((resolve, reject) => {
      const req = lib.request(target, { createConnection: () => sock, timeout: timeoutMs, headers: { 'cache-control': 'no-cache' } }, resolve);
      req.on('timeout', () => req.destroy(new Error('tempo esgotado na verificação de IP via proxy')));
      req.on('error', reject);
      req.end();
    });
    const text = await new Promise((resolve, reject) => {
      let body = '';
      res.setEncoding('utf8');
      res.on('data', c => body += c);
      res.on('end', () => resolve(body));
      res.on('error', reject);
    });
    if (res.statusCode !== 200) throw new Error('verificação de IP via proxy retornou HTTP ' + res.statusCode);
    const fields = {};
    for (const line of text.trim().split(/\r?\n/)) {
      const i = line.indexOf('=');
      if (i > 0) fields[line.slice(0, i)] = line.slice(i + 1);
    }
    if (!fields.ip) throw new Error('resposta da verificação de IP via proxy sem campo ip');
    return { ip: fields.ip, warp: ['on', 'plus'].includes(String(fields.warp || '').toLowerCase()) };
  } finally {
    try { sock.destroy(); } catch {}
  }
}

function proxyEnvPatch(proxyUrl) {
  const v = proxyUrl;
  const local = '127.0.0.1,localhost,::1';
  return { HTTP_PROXY: v, HTTPS_PROXY: v, http_proxy: v, https_proxy: v, NO_PROXY: local, no_proxy: local };
}

// Aplica/remove as variáveis no campo env do service*.json (escrita atômica; o arquivo
// de config é o que vale — o de state é reescrito pelo próprio servidor a cada boot).
export function applyProxyEnvToFile(file, proxyUrl) {
  return writeServiceEnv(file, proxyUrl ? proxyEnvPatch(proxyUrl) : null);
}

function writeServiceEnv(file, patch) {
  let j;
  try { j = JSON.parse(fs.readFileSync(file, 'utf8')); } catch { return false; }
  if (!j || typeof j !== 'object') return false;
  const env = (j.env && typeof j.env === 'object' && !Array.isArray(j.env)) ? { ...j.env } : {};
  const before = JSON.stringify(env);
  if (patch) Object.assign(env, patch);
  else for (const k of PROXY_ENV_KEYS) delete env[k];
  if (JSON.stringify(env) === before) return false;
  if (Object.keys(env).length === 0) delete j.env; else j.env = env;
  try {
    const tmp = file + '.' + process.pid + '.autowarp.tmp';
    fs.writeFileSync(tmp, JSON.stringify(j, null, 2));
    fs.renameSync(tmp, file);
    return true;
  } catch (e) {
    log('aviso: não consegui gravar env em ' + file + ': ' + e.message);
    return false;
  }
}

// opencode-cli.exe de cada app instalado (%LOCALAPPDATA%\Programs\<app>\electron\resources\).
function findServiceClis() {
  const out = [];
  const roots = [path.join(LOCALAPPDATA, 'Programs')];
  for (const root of roots) {
    let dirs = [];
    try { dirs = fs.readdirSync(root); } catch { continue; }
    for (const dir of dirs) {
      const cli = path.join(root, dir, 'electron', 'resources', 'opencode-cli.exe');
      if (fs.existsSync(cli)) out.push({ name: dir, cli });
    }
  }
  return out;
}

function pickCliForServiceFile(file, clis) {
  if (!clis.length) return null;
  const m = path.basename(file).match(/^service[-_]?(.*)\.json$/i);
  const suffix = (m && m[1] ? m[1] : '').toLowerCase();
  if (suffix) {
    const hit = clis.find(c => c.name.toLowerCase().includes(suffix));
    if (hit) return hit.cli;
  }
  return clis.length === 1 ? clis[0].cli : null;
}

function cliRun(cli, args, timeoutMs = 40000) {
  return new Promise(resolve => {
    execFile(cli, args, { windowsHide: true, timeout: timeoutMs }, error => resolve(!error));
  });
}

// Escreve o env em todos os service*.json conhecidos e reinicia cada app uma vez.
async function applyProxyEnv(cfg, proxyUrl, logPrefix) {
  const clis = findServiceClis();
  const seen = new Set();
  const restarted = new Set();
  let files = 0;
  for (const file of listServiceCandidates(cfg)) {
    const c = candidateFromFile(file);
    if (!c || seen.has(c.origin)) continue;
    seen.add(c.origin);
    if (applyProxyEnvToFile(file, proxyUrl)) {
      files++;
      log(logPrefix + ': env de proxy gravado em ' + file);
    }
    const cli = pickCliForServiceFile(file, clis);
    if (cli && !restarted.has(cli)) {
      restarted.add(cli);
      const ok = await cliRun(cli, ['service', 'restart']);
      log(logPrefix + ': serviço reiniciado via ' + path.basename(path.dirname(path.dirname(path.dirname(cli)))) + (ok ? '' : ' (com erro no comando)'));
    }
  }
  if (!files) log(logPrefix + ': nenhum service*.json encontrado para gravar o env');
  return files;
}


function limitFiles(cfg) {
  const files = new Set();
  const add = f => { if (f) files.add(path.resolve(f)); };
  for (const f of cfg.limitsFiles || []) add(f);
  add(process.env.SPIKERCODE_LIMITS_FILE);
  if (process.env.AUTOWARP_LIMITS_FILES) process.env.AUTOWARP_LIMITS_FILES.split(';').forEach(add);
  if (cfg.discovery !== 'listed') {
    try {
      for (const app of fs.readdirSync(APPDATA)) {
        add(path.join(APPDATA, app, 'state', 'provider-limits.json'));
        add(path.join(APPDATA, app, 'xdg', 'state', 'provider-limits.json'));
      }
    } catch {}
    add(path.join(HOME, '.local', 'state', 'opencode', 'provider-limits.json'));
    add(path.join(HOME, '.config', 'opencode', 'provider-limits.json'));
  }
  return [...files].filter(f => { try { return fs.statSync(f).isFile(); } catch { return false; } });
}

function clearProviderLimits(cfg, providerID) {
  if (!providerID) return 0;
  let cleared = 0;
  const now = Date.now();
  for (const file of limitFiles(cfg)) {
    try {
      const raw = JSON.parse(fs.readFileSync(file, 'utf8'));
      if (!raw || raw.version !== 1 || !Array.isArray(raw.providers)) continue;
      const keep = raw.providers.filter(p => p && (p.providerID !== providerID || !(p.until > now)));
      if (keep.length === raw.providers.length) continue;
      fs.copyFileSync(file, file + '.autowarp-bak');
      const tmp = file + '.' + process.pid + '.tmp';
      fs.writeFileSync(tmp, JSON.stringify({ ...raw, providers: keep }, null, 2));
      fs.renameSync(tmp, file);
      const removed = raw.providers.length - keep.length;
      cleared += removed;
      log(`trava de espera removida em ${file} (provedor ${providerID}, ${removed} registro(s))`);
    } catch (e) { log('aviso: não consegui limpar ' + file + ': ' + e.message); }
  }
  return cleared;
}

// ---------- estratégia de saída (v3) ----------
// state.proxy = { mode: 'warp'|'proxy', url, idx, failStreak, since, lastLimitAt }
function proxyState(state) {
  if (!state.proxy || typeof state.proxy !== 'object') state.proxy = { mode: 'warp', url: '', idx: 0, failStreak: 0, since: 0, lastLimitAt: 0 };
  for (const k of ['mode', 'url', 'idx', 'failStreak', 'since', 'lastLimitAt']) if (!(k in state.proxy)) state.proxy[k] = { mode: 'warp', url: '', idx: 0, failStreak: 0, since: 0, lastLimitAt: 0 }[k];
  return state.proxy;
}

function shouldSwitchToProxy(cfg, state) {
  if (cfg.strategy === 'warp') return false;
  if (!cfg.proxies.length) return false;
  const p = proxyState(state);
  return p.mode !== 'proxy' && p.failStreak >= cfg.warpAttemptsBeforeProxy;
}

async function switchToProxy(cfg, state, tag) {
  const p = proxyState(state);
  p.failStreak = 0;
  if (cfg.proxies.length === 0) { log('sem proxies configurados; continuando no WARP'); return false; }
  const url = cfg.proxies[p.idx % cfg.proxies.length];
  p.idx = (p.idx + 1) % Math.max(1, cfg.proxies.length);
  let egress;
  try { egress = await probeProxyEgress(url, cfg.ipProbeUrl); }
  catch (e) { log(`${tag}: proxy ${url} sem resposta na verificação (${e.message}); continuando no WARP`); return false; }
  await applyProxyEnv(cfg, url, 'proxy');
  p.mode = 'proxy'; p.url = url; p.since = Date.now(); p.lastLimitAt = Date.now();
  log(`${tag}: SAÍDA AGORA VIA PROXY ${url} (IP de saída ${egress.ip})`);
  return true;
}

async function switchToWarp(cfg, state, tag) {
  const p = proxyState(state);
  if (p.mode !== 'proxy' && !p.url) { p.mode = 'warp'; return; }
  await applyProxyEnv(cfg, null, 'warp');
  log(`${tag}: env de proxy removido; de volta ao WARP`);
  p.mode = 'warp'; p.url = ''; p.since = 0; p.failStreak = 0;
}

// Chamada a cada volta do laço: volta ao WARP após proxyReturnMinutes sem nenhum limite.
async function proxyHousekeeping(cfg, state) {
  const p = state.proxy;
  if (!p || p.mode !== 'proxy') return;
  if (cfg.strategy === 'proxy') return; // modo só-proxy: fica lá
  const idleMs = Date.now() - (p.lastLimitAt || p.since || Date.now());
  if (idleMs > cfg.proxyReturnMinutes * 60000) {
    log(`nenhum limite há ${Math.round(idleMs / 60000)}min; voltando ao WARP`);
    await switchToWarp(cfg, state, 'proxy');
  }
}


const queuedKeys = new Set();
let lastRotation = null;

async function latestMessages(svc, sessionId, limit) {
  const res = await api(svc, 'GET', `/api/session/${sessionId}/message?order=desc&limit=${limit}`, undefined, 7000);
  const arr = res.json?.data || res.json || [];
  return Array.isArray(arr) ? arr : [];
}

async function waitIdle(svc, sessionId, ms) {
  const deadline = Date.now() + ms;
  for (;;) {
    try {
      const res = await api(svc, 'GET', `/api/session/${sessionId}`, undefined, 5000);
      const s = res.json?.data || res.json;
      const t = s?.time || {};
      if (!((t.busy || 0) > (t.idle || 0))) return;
    } catch {}
    if (Date.now() > deadline || stopRequested()) return;
    await interruptibleSleep(700);
  }
}

function recordEvent(state, ev, ip, outcome) {
  state.lastEvents.push({ at: Date.now(), service: ev.svc.label, session: ev.sessionId, title: shortTitle(ev), error: ev.error?.type || 'limite', ip: ip || '', outcome });
  if (state.lastEvents.length > 20) state.lastEvents = state.lastEvents.slice(-20);
}

async function scanServices(cfg, services, state, startedAt, queue) {
  const now = Date.now();
  const recentMs = cfg.recentMinutes * 60_000;
  for (const svc of services.values()) {
    let list;
    try { list = await api(svc, 'GET', '/api/session?limit=40', undefined, 7000); }
    catch (e) {
      if (!svc.warnedAt || now - svc.warnedAt > 60000) { log(`serviço ${svc.label} [${svc.origin}] sem resposta: ${e.message}`); svc.warnedAt = now; }
      continue;
    }
    if (!list.ok || !list.json) continue;
    const sessions = Array.isArray(list.json) ? list.json : list.json.data || [];
    for (const s of sessions) {
      if (!s || typeof s.id !== 'string') continue;
      const updated = s.time?.updated || s.time?.created || 0;
      if (now - updated > recentMs) continue;

      let msgs;
      try { msgs = await latestMessages(svc, s.id, 8); } catch { continue; }
      if (!msgs.length) continue;

      const key = svc.origin + '|' + s.id;
      const lastEv = state.handled[key] || 0;

      // sessão voltou a andar depois de uma continuação → zera o backoff
      if (state.streaks[key] && msgs.some(m => m.type === 'idle' && m.outcome === 'succeeded' && (m.time?.created || 0) > lastEv)) {
        delete state.streaks[key];
      }

      const errMsgs = msgs.filter(m => m.error && (m.time?.created || 0) > 0);
      if (!errMsgs.length) continue;
      const latest = errMsgs.reduce((a, b) => (b.time.created || 0) > (a.time.created || 0) ? b : a);
      const evTime = latest.time.created || 0;
      if (evTime <= lastEv) continue;

      if (!isLimitError(cfg, latest.error)) { state.handled[key] = evTime; continue; }

      if (evTime < startedAt - cfg.startGraceMinutes * 60_000) {
        state.handled[key] = evTime;
        log(`limite antigo ignorado (${fmtDateTime(evTime)}) em ${svc.label} · ${shortTitle(s)}`);
        continue;
      }

      const qk = key + '@' + evTime;
      if (queuedKeys.has(qk)) continue;
      queuedKeys.add(qk);
      state.stats.detected = (state.stats.detected || 0) + 1;
      log(`limite detectado: ${svc.label} · ${shortTitle(s)} · ${latest.error.type || 'erro'} · ${String(latest.error.message || '').slice(0, 90)}`);
      queue.push({ key, qk, svc, sessionId: s.id, title: s.title || '', error: latest.error, time: evTime, model: latest.model || s.model || {} });
    }
  }
}

async function handleEvent(cfg, state, ev) {
  const tag = `${ev.svc.label} · ${shortTitle(ev)}`;
  const streakKey = ev.key;
  const providerID = ev.model?.providerID || null;
  let done = false;
  try {
    // 1) o usuário já mandou algo depois do erro? então não há o que continuar
    const pre = await latestMessages(ev.svc, ev.sessionId, 8);
    if (pre.some(m => (m.time?.created || 0) > ev.time && m.type === 'user')) {
      log(`${tag}: já existe mensagem nova depois do erro; nada a fazer`);
      recordEvent(state, ev, '', 'ignorado (usuário continuou)');
      done = true;
      return;
    }

    // 2) solta a trava de espera do provedor (se o fork tiver uma)
    clearProviderLimits(cfg, providerID);

    // 3) backoff quando o mesmo limite volta depois das nossas continuações
    const streak = state.streaks[streakKey] || 0;
    if (streak > 0) {
      const wait = Math.min(60000, 2000 * 2 ** Math.min(streak, 5));
      log(`${tag}: limite voltou (${streak} continuação(ões) anteriores); aguardando ${Math.round(wait / 1000)}s`);
      await interruptibleSleep(wait);
      if (stopRequested()) return;
      // limite recorrente após continuação = tentativa sem progresso
      const p = proxyState(state);
      p.failStreak++;
      p.lastLimitAt = Date.now();
      if (shouldSwitchToProxy(cfg, state)) await switchToProxy(cfg, state, tag);
    }
    proxyState(state).lastLimitAt = Date.now();

    // 4) egresso novo: WARP (padrão) ou proxy ativo (v3)
    let ip = '';
    const pxy = proxyState(state);
    if (pxy.mode === 'proxy' && pxy.url) {
      try {
        const e = await probeProxyEgress(pxy.url, cfg.ipProbeUrl);
        ip = e.ip;
        log(`${tag}: usando egresso do proxy ${pxy.url} (IP ${ip})`);
      } catch (e) {
        log(`${tag}: proxy ativo ficou sem resposta (${e.message}); tentando voltar ao WARP`);
        await switchToWarp(cfg, state, tag);
      }
    }
    if (!ip) {
      if (cfg.strategy === 'proxy' && cfg.proxies.length && pxy.mode !== 'proxy') {
        await switchToProxy(cfg, state, tag);
        if (pxy.mode === 'proxy' && pxy.url) {
          try { ip = (await probeProxyEgress(pxy.url, cfg.ipProbeUrl)).ip; } catch { ip = ''; }
          if (ip) log(`${tag}: usando egresso do proxy ${pxy.url} (IP ${ip})`);
        }
      }
      if (!ip) {
      if (lastRotation && Date.now() - lastRotation.at < cfg.rotateCooldownMs) {
        ip = lastRotation.ip;
        log(`${tag}: usando o IP novo recém-trocado (${ip})`);
      } else {
        for (;;) {
          if (stopRequested()) return;
          try {
            const r = await rotateWarp(cfg);
            ip = r.ip;
            lastRotation = { at: Date.now(), ip };
            state.stats.rotations = (state.stats.rotations || 0) + 1;
            proxyState(state).failStreak = 0;
            log(`${tag}: WARP reconectado com IP novo ${ip} (${r.attempts} reconexão(ões) até mudar)`);
            break;
          } catch (e) {
            state.stats.failures = (state.stats.failures || 0) + 1;
            const p = proxyState(state);
            p.failStreak++;
            log(`${tag}: troca de IP falhou (${p.failStreak} sem progresso): ${e.message}; tento de novo em ${Math.round(cfg.rotateFailWaitMs / 1000)}s`);
            if (shouldSwitchToProxy(cfg, state)) { await switchToProxy(cfg, state, tag); continue; }
            await interruptibleSleep(cfg.rotateFailWaitMs);
          }
        }
      }
      }
    }
    if (stopRequested()) return;

    // 5) a sessão continua no erro? (o usuário pode ter mandado algo durante a troca)
    const after = await latestMessages(ev.svc, ev.sessionId, 8).catch(() => []);
    if (after.some(m => (m.time?.created || 0) > ev.time && m.type === 'user')) {
      log(`${tag}: usuário continuou durante a troca; continuação não enviada`);
      recordEvent(state, ev, ip, 'ignorado (usuário continuou)');
      done = true;
      return;
    }

    // 6) envia a continuação, insistindo em erro passageiro
    let loggedFail = 0;
    for (;;) {
      if (stopRequested()) return;
      await waitIdle(ev.svc, ev.sessionId, 20000);
      clearProviderLimits(cfg, providerID);
      try {
        const res = await api(ev.svc, 'POST', `/api/session/${ev.sessionId}/prompt`, { text: cfg.continuation }, 20000);
        if (res.ok) {
          state.stats.continuations = (state.stats.continuations || 0) + 1;
          state.streaks[streakKey] = streak + 1;
          log(`${tag}: continuação enviada com o IP ${ip}`);
          recordEvent(state, ev, ip, 'continuação enviada');
          done = true;
          break;
        }
        if (Date.now() - loggedFail > 30000) { log(`${tag}: envio recusado (HTTP ${res.status} ${String(res.text || '').slice(0, 140)}); tento de novo`); loggedFail = Date.now(); }
      } catch (e) {
        if (Date.now() - loggedFail > 30000) { log(`${tag}: envio falhou (${e.message}); tento de novo`); loggedFail = Date.now(); }
      }
      await interruptibleSleep(5000);
    }
  } catch (e) {
    log(`${tag}: erro inesperado ao tratar o limite: ${e.message}`);
  } finally {
    if (done) state.handled[ev.key] = ev.time;
    queuedKeys.delete(ev.qk);
  }
}

async function daemonMain(foreground) {
  ensureStateDir();
  mirrorConsole = foreground;
  try { fs.rmSync(STOP_FILE, { force: true }); } catch {}
  const prior = readPid();
  if (prior && prior !== process.pid && isAlive(prior)) { log(`AutoWARP já está rodando (pid ${prior}); saindo`); return; }
  fs.writeFileSync(PID_FILE, String(process.pid));
  process.on('unhandledRejection', e => log('rejeição não tratada: ' + (e?.stack || e?.message || e)));
  process.on('SIGINT', () => { stopping = true; });
  process.on('SIGTERM', () => { stopping = true; });

  let cfg = loadConfig();
  let cfgMtime = 0;
  try { cfgMtime = fs.statSync(CONFIG_FILE).mtimeMs; } catch {}
  const state = readState();
  const startedAt = Date.now();
  let lastDiscover = 0;
  let services = new Map();
  const queue = [];
  log(`AutoWARP ${VERSION} iniciado (pid ${process.pid})`);
  proxyState(state);
  if (state.proxy.mode === 'proxy' && state.proxy.url) log(`proxy ativo do ciclo anterior: ${state.proxy.url}`);

  try {
    while (!stopRequested()) {
      // recarga quente da config (o painel do tray grava o config.json)
      let mt = 0;
      try { mt = fs.statSync(CONFIG_FILE).mtimeMs; } catch {}
      if (mt && cfgMtime && mt !== cfgMtime) {
        cfgMtime = mt;
        const prevStrategy = cfg.strategy;
        Object.assign(cfg, loadConfig());
        log(`config recarregada (strategy=${cfg.strategy}, proxies=${cfg.proxies.length}, tentativas=${cfg.warpAttemptsBeforeProxy}, retorno=${cfg.proxyReturnMinutes}min)`);
        const p = proxyState(state);
        if (p.mode === 'proxy' && (cfg.strategy === 'warp' || (cfg.strategy === 'warp-then-proxy' && !cfg.proxies.length))) {
          log('strategy nova não usa mais proxy; voltando ao WARP');
          await switchToWarp(cfg, state, 'proxy');
        } else if (prevStrategy !== 'proxy' && cfg.strategy === 'proxy' && cfg.proxies.length && p.mode !== 'proxy') {
          await switchToProxy(cfg, state, 'proxy');
        }
      }

      try { await proxyHousekeeping(cfg, state); } catch (e) { log('aviso: housekeeping do proxy falhou: ' + e.message); }

      const now = Date.now();
      if (now - lastDiscover > cfg.discoveryTtlMs) {
        try {
          const next = await discover(cfg);
          for (const s of next.values()) {
            if (!services.has(s.origin)) log(`serviço vigiado: ${s.label} v${s.version} em ${s.origin} (${path.relative(HOME, s.file)})`);
          }
          for (const o of services.keys()) if (!next.has(o)) log(`serviço saiu: ${o}`);
          services = next;
          state.services = [...services.values()].map(s => ({ label: s.label, origin: s.origin, version: s.version }));
          lastDiscover = now;
        } catch (e) { log('erro na descoberta de serviços: ' + e.message); }
      }

      try { await scanServices(cfg, services, state, startedAt, queue); } catch (e) { log('erro na varredura: ' + e.message); }

      while (queue.length && !stopRequested()) await handleEvent(cfg, state, queue.shift());

      state.heartbeat = Date.now();
      // poda: eventos de sessões que sumiram há mais de 30 dias
      const cutoff = Date.now() - 30 * 86400_000;
      for (const [k, v] of Object.entries(state.handled)) if (!(v > cutoff)) delete state.handled[k];
      try { writeState(state); } catch (e) { log('aviso: não gravei state.json: ' + e.message); }
      await interruptibleSleep(cfg.pollMs);
    }
  } finally {
    log('AutoWARP encerrado');
    try { if (readPid() === process.pid) fs.rmSync(PID_FILE, { force: true }); } catch {}
    try { fs.rmSync(STOP_FILE, { force: true }); } catch {}
  }
}

// ---------- comandos ----------
function printLogTail(n) {
  try {
    const lines = fs.readFileSync(LOG_FILE, 'utf8').split(/\r?\n/).filter(Boolean);
    for (const line of lines.slice(-n)) console.log(line);
    if (!lines.length) console.log('(log vazio)');
  } catch { console.log('(sem log)'); }
}

async function statusReport() {
  const cfg = loadConfig();
  const pid = readPid();
  const alive = !!(pid && isAlive(pid));
  const st = readState();
  console.log(`AutoWARP: ${alive ? 'ATIVO' : 'parado'}${alive ? ` — pid ${pid} — heartbeat ${fmtAgo(st.heartbeat)}` : ''}`);
  if (alive && st.services?.length) console.log('Vigiando: ' + st.services.map(s => `${s.label} v${s.version} [${s.origin}]`).join('; '));
  else if (alive) console.log('Vigiando: (nenhum serviço encontrado ainda)');
  const w = warpPaths(cfg);
  if(!w.cli) console.log('WARP: warp-cli.exe não encontrado' + (cfg.warpCli ? ` (${cfg.warpCli})` : ''));
  else { try { const first = (await warpRun(cfg, ['status'])).split(/\r?\n/)[0] || ''; console.log('WARP: ' + first); } catch (e) { console.log('WARP: indisponível — ' + e.message); } }
  const s = st.stats || {};
  console.log(`Eventos: ${s.detected || 0} detectado(s), ${s.rotations || 0} troca(s) de IP, ${s.continuations || 0} continuação(ões), ${s.failures || 0} falha(s)`);
  if (st.proxy && st.proxy.mode === 'proxy' && st.proxy.url) {
    console.log(`Saída: PROXY ativo ${st.proxy.url} (desde ${fmtDateTime(st.proxy.since)})`);
  } else {
    console.log('Saída: WARP (padrão)');
  }
  const evs = (st.lastEvents || []).slice(-6);
  if (evs.length) {
    console.log('Últimos eventos:');
    for (const e of evs) console.log(`  ${new Date(e.at).toLocaleString('pt-BR')} · ${e.outcome} · ${e.service} · ${e.title}${e.ip ? ' · IP ' + e.ip : ''} · ${e.error}`);
  }
  if (!alive) console.log('Ative com: autowarp start');
}

async function cmdStart() {
  ensureStateDir();
  const pid = readPid();
  if (pid && isAlive(pid)) { console.log(`AutoWARP já está ativo (pid ${pid}).`); await statusReport(); return 0; }
  try { fs.rmSync(STOP_FILE, { force: true }); } catch {}
  const child = spawn(process.execPath, [SCRIPT, '__daemon'], { detached: true, stdio: 'ignore', windowsHide: true, env: process.env });
  child.unref();
  const deadline = Date.now() + 12000;
  while (Date.now() < deadline) {
    await sleep(200);
    const p = readPid();
    if (p && p === child.pid && isAlive(p)) { console.log(`AutoWARP ativado (pid ${p}).`); await statusReport(); console.log('Para desligar: autowarp stop'); return 0; }
  }
  console.error('AutoWARP não iniciou. Últimas linhas do log:');
  printLogTail(15);
  return 1;
}

async function cmdStop() {
  const pid = readPid();
  if (!pid || !isAlive(pid)) { console.log('AutoWARP não está rodando.'); try { fs.rmSync(PID_FILE, { force: true }); } catch {} return 0; }
  try { ensureStateDir(); fs.writeFileSync(STOP_FILE, String(Date.now())); } catch {}
  const deadline = Date.now() + 8000;
  while (Date.now() < deadline && isAlive(pid)) await sleep(200);
  if (isAlive(pid)) { try { process.kill(pid); } catch {} await sleep(400); }
  try { fs.rmSync(PID_FILE, { force: true }); fs.rmSync(STOP_FILE, { force: true }); } catch {}
  console.log(isAlive(pid) ? `Não consegui encerrar o processo ${pid}.` : 'AutoWARP desligado.');
  return isAlive(pid) ? 1 : 0;
}

async function cmdScan() {
  const cfg = loadConfig();
  const services = await discover(cfg);
  if (!services.size) { console.log('Nenhum serviço ativo da família OpenCode encontrado.'); return 1; }
  for (const svc of services.values()) {
    console.log(`\n${svc.label} v${svc.version} — ${svc.origin} (pid ${svc.pid}; credencial em ${path.relative(HOME, svc.file)})`);
    let list;
    try { list = await api(svc, 'GET', '/api/session?limit=20', undefined, 7000); } catch (e) { console.log('  sem resposta: ' + e.message); continue; }
    const sessions = Array.isArray(list.json) ? list.json : list.json?.data || [];
    let found = 0;
    for (const s of sessions.slice(0, 10)) {
      let msgs = [];
      try { msgs = await latestMessages(svc, s.id, 6); } catch {}
      for (const m of msgs) {
        if (m.error && isLimitError(cfg, m.error)) {
          found++;
          console.log(`  limite: ${shortTitle(s)} — ${m.error.type}: ${String(m.error.message || '').slice(0, 90)} (${fmtDateTime(m.time?.created)})`);
          break;
        }
      }
    }
    if (!found) console.log('  nenhum limite nas últimas sessões');
  }
  console.log('\nWARP: ' + (warpPaths(cfg).cli || 'warp-cli.exe não encontrado'));
  console.log(`Config: ${CONFIG_FILE}${fs.existsSync(CONFIG_FILE) ? '' : ' (padrões)'} · Estado/log: ${STATE_DIR}`);
  return 0;
}

function usage() {
  return [
    'AutoWARP ' + VERSION + ' — troca de IP do WARP + continuação automática quando o limite gratuito bate',
    '',
    'Uso: autowarp <comando>',
    '  start      liga o vigia em segundo plano (padrão)',
    '  stop       desliga',
    '  restart    desliga e liga',
    '  status     estado do vigia, serviços vigiados, WARP e últimos eventos',
    '  scan       só examina: serviços ativos e limites recentes, sem agir',
    '  log [n]    mostra as últimas n linhas do log (padrão 40)',
    '  run        roda o vigia em primeiro plano (debug; Ctrl+C encerra)',
    '',
    'Config opcional: ' + CONFIG_FILE,
    '  strategy: "warp" | "proxy" | "warp-then-proxy" (padrão)',
    '  proxies: ["http://usuario:senha@host:porta", ...]  — usados quando o WARP não resolve',
    '  warpAttemptsBeforeProxy: 5 · proxyReturnMinutes: 60',
    'Estado e log:    ' + STATE_DIR,
  ].join('\n');
}

async function main() {
  const [cmd = 'start', ...args] = process.argv.slice(2);
  switch (cmd) {
    case 'start': return cmdStart();
    case 'stop': return cmdStop();
    case 'restart': await cmdStop(); return cmdStart();
    case 'status': await statusReport(); return 0;
    case 'scan': return cmdScan();
    case 'log': printLogTail(Number(args[0]) > 0 ? Number(args[0]) : 40); return 0;
    case 'run': await daemonMain(true); return 0;
    case '__daemon': await daemonMain(false); return 0;
    case 'version': case '--version': case '-v': console.log(VERSION); return 0;
    case 'help': case '--help': case '-h': console.log(usage()); return 0;
    default: console.error('Comando desconhecido: ' + cmd + '\n'); console.log(usage()); return 2;
  }
}

main().then(code => { process.exitCode = code ?? 0; }).catch(e => { console.error('autowarp: ' + (e?.stack || e)); process.exitCode = 1; });
