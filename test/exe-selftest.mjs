// Teste de ponta a ponta do AutoWarp.exe (tray) com um serviço OpenCode falso e um warp-cli falso.
// Roda com: node test/exe-selftest.mjs   (precisa de dist/AutoWarp.exe compilado)
import http from 'node:http';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { spawn } from 'node:child_process';
import { fileURLToPath } from 'node:url';

const HERE = path.dirname(fileURLToPath(import.meta.url));
const EXE = process.env.AUTOWARP_EXE || path.resolve(HERE, '..', 'dist', 'AutoWarp.exe');
const CONTINUATION = 'CONTINUAR-EXE: retome exatamente de onde parou.';

if (!fs.existsSync(EXE)) {
  console.error('AutoWarp.exe não encontrado em ' + EXE + ' — rode exe\\build.ps1 antes.');
  process.exit(2);
}

const results = [];
function check(name, ok, detail = '') {
  results.push({ name, ok });
  console.log((ok ? 'PASS ' : 'FAIL ') + name + (detail ? ' — ' + detail : ''));
}
const sleep = ms => new Promise(r => setTimeout(r, ms));
async function waitFor(fn, ms, step = 100) {
  const deadline = Date.now() + ms;
  while (Date.now() < deadline) { if (await fn()) return true; await sleep(step); }
  return false;
}

function makeFakeWarp(dir) {
  const file = path.join(dir, 'fake-warp.cjs');
  fs.writeFileSync(file, `
const fs = require('node:fs');
const stateFile = ${JSON.stringify(path.join(dir, 'warp-state.json'))};
const args = process.argv.slice(2).filter(a => a !== '--no-ansi');
const action = args[0];
const st = JSON.parse(fs.readFileSync(stateFile, 'utf8'));
if (action === 'status') { console.log(st.connected ? 'Status update: Connected\\nNetwork: healthy' : 'Status update: Disconnected'); process.exit(0); }
if (action === 'mode') { st.mode = args[1]; fs.writeFileSync(stateFile, JSON.stringify(st)); process.exit(0); }
if (action === 'disconnect') { st.connected = false; fs.writeFileSync(stateFile, JSON.stringify(st)); process.exit(0); }
if (action === 'connect') {
  st.connected = true; st.connects++;
  st.ip = st.ipSequence[Math.min(st.connects, st.ipSequence.length - 1)];
  fs.writeFileSync(stateFile, JSON.stringify(st)); process.exit(0);
}
console.error('acao desconhecida: ' + action); process.exit(1);
`);
  return file;
}

function makeMock(dir, { errorPayload, warpState }) {
  const t0 = Date.now();
  const state = {
    prompts: [],
    sessions: [{ id: 'ses_teste', title: 'Sessao de teste', model: { id: 'deepseek-free', providerID: 'opencode' }, agent: 'general', time: { created: t0 - 5000, updated: t0 - 1000, idle: t0 - 1000 } }],
    messages: [
      { id: 'msg_idle', type: 'idle', time: { created: t0 - 1000 }, outcome: 'failed', error: errorPayload },
      { id: 'msg_assist', type: 'assistant', time: { created: t0 - 4000, completed: t0 - 1000 }, finish: 'error', model: { id: 'deepseek-free', providerID: 'opencode' }, content: [], error: errorPayload },
    ],
    userAfter: null,
  };
  const password = 'senha-de-teste';
  const server = http.createServer((req, res) => {
    const url = new URL(req.url, 'http://x');
    const send = (code, obj, raw) => { res.writeHead(code, { 'Content-Type': raw ? 'text/plain' : 'application/json' }); res.end(raw ? obj : JSON.stringify(obj)); };
    const authed = req.headers.authorization === 'Basic ' + Buffer.from('opencode:' + password).toString('base64');
    if (url.pathname === '/trace') {
      try { const st = JSON.parse(fs.readFileSync(warpState, 'utf8')); const tunnel = st.connected && st.mode !== 'proxy'; return send(200, `ip=${st.ip}\nwarp=${tunnel ? 'on' : 'off'}\ncol=BR\n`, true); } catch { return send(500, 'erro', true); }
    }
    if (!authed) return send(401, { error: 'unauthorized' });
    if (url.pathname === '/api/info') return send(200, { version: '2.5.2', pid: process.pid, hostname: 'mock', urls: ['http://127.0.0.1:1'], paths: { tmp: dir }, capabilities: { persistentPty: true } });
    if (url.pathname === '/api/session') return send(200, { data: state.sessions.map(s => ({ ...s, time: { ...s.time, updated: Date.now() - 1000 } })), cursor: null });
    let m;
    if (url.pathname.match(/^\/api\/session\/([^/]+)\/message$/)) return send(200, { data: [...(state.userAfter ? [state.userAfter] : []), ...state.messages].sort((a, b) => (b.time?.created || 0) - (a.time?.created || 0)), cursor: null });
    if (url.pathname.match(/^\/api\/session\/([^/]+)\/prompt$/) && req.method === 'POST') {
      let body = '';
      req.on('data', c => body += c);
      req.on('end', () => {
        let parsed = {}; try { parsed = JSON.parse(body); } catch {}
        state.prompts.push({ text: parsed.text, at: Date.now() });
        state.userAfter = { id: 'msg_user_' + state.prompts.length, type: 'user', time: { created: Date.now() }, content: [{ type: 'text', text: parsed.text }] };
        send(200, { data: { id: 'ok' } });
      });
      return;
    }
    if ((m = url.pathname.match(/^\/api\/session\/([^/]+)$/))) {
      const s = state.sessions.find(x => x.id === m[1]);
      return s ? send(200, { data: s }) : send(404, { _tag: 'SessionNotFoundError', message: 'nao existe' });
    }
    send(404, { error: 'not found' });
  });
  return new Promise(resolve => server.listen(0, '127.0.0.1', () => resolve({ server, state, port: server.address().port, password })));
}

function spawnExe(env) {
  const child = spawn(EXE, [], { env: { ...process.env, ...env, AUTOWARP_NO_BALLOON: '1' }, stdio: 'ignore', windowsHide: false });
  return child;
}

// Proxy CONNECT de verdade (biblioteca padrão): registra os alvos em connects[].
async function makeConnectProxy() {
  const net = await import('node:net');
  const state = { connects: [] };
  const server = http.createServer((req, res) => { res.writeHead(200, { 'Content-Type': 'text/plain' }); res.end('trace-fake'); });
  server.on('connect', (req, clientSocket, head) => {
    state.connects.push(req.url);
    const i = req.url.lastIndexOf(':');
    const host = req.url.slice(0, i);
    const port = Number(req.url.slice(i + 1)) || 443;
    const upstream = net.connect(port, host, () => {
      clientSocket.write('HTTP/1.1 200 Connection Established\r\n\r\n');
      if (head && head.length) upstream.write(head);
      clientSocket.pipe(upstream);
      upstream.pipe(clientSocket);
    });
    upstream.on('error', () => { try { clientSocket.destroy(); } catch {} });
    clientSocket.on('error', () => { try { upstream.destroy(); } catch {} });
  });
  await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
  state.server = server;
  state.url = 'http://127.0.0.1:' + server.address().port;
  return state;
}

async function stopExe(child) {
  if (!child || child.exitCode !== null) return;
  try { child.kill(); } catch {}
  await waitFor(() => child.exitCode !== null, 4000);
}

async function runScenario(name, opts) {
  const { errorPayload, expectTrigger, ipSequence, initialConnected = true, initialMode = 'warp', expectConnects = 0, expectFinalIp = '', expectMode = '', cfgExtra = {}, useProxy = false, custom = null } = opts;
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'autowarp-exe-'));
  const proxy = useProxy ? await makeConnectProxy() : null;
  const extra = typeof cfgExtra === 'function' ? cfgExtra(proxy ? proxy.url : '') : cfgExtra;
  const warpState = path.join(dir, 'warp-state.json');
  fs.writeFileSync(warpState, JSON.stringify({ connected: initialConnected, mode: initialMode, ip: ipSequence[0], connects: 0, ipSequence }));
  const fakeWarp = makeFakeWarp(dir);
  const mock = await makeMock(dir, { errorPayload, warpState });
  const svcFile = path.join(dir, 'service-teste.json');
  fs.writeFileSync(svcFile, JSON.stringify({ port: mock.port, password: mock.password }));
  const limitsFile = path.join(dir, 'provider-limits.json');
  const until = Date.now() + 3600_000;
  fs.writeFileSync(limitsFile, JSON.stringify({ version: 1, providers: [{ providerID: 'opencode', modelID: 'x', sessionID: 'ses_teste', kind: 'free-limit', known: false, until, observedAt: Date.now() }] }));
  const cfgFile = path.join(dir, 'config.json');
  fs.writeFileSync(cfgFile, JSON.stringify({
    discovery: 'listed',
    serviceFiles: [svcFile],
    limitsFiles: [limitsFile],
    warpCli: process.execPath,
    warpArgs: [fakeWarp],
    ipProbeUrl: `http://127.0.0.1:${mock.port}/trace`,
    pollMs: 150,
    discoveryTtlMs: 60000,
    rotateCooldownMs: 0,
    maxRotateAttempts: 5,
    rotateFailWaitMs: 500,
    startGraceMinutes: 15,
    continuation: CONTINUATION,
    ...extra,
  }));
  const env = { AUTOWARP_STATE_DIR: path.join(dir, 'state'), AUTOWARP_CONFIG: cfgFile };
  const child = spawnExe(env);
  const stateDir = path.join(dir, 'state');
  try {
    if (expectTrigger) {
      const sent = await waitFor(() => mock.state.prompts.length > 0, 30000);
      const log = (() => { try { return fs.readFileSync(path.join(stateDir, 'autowarp.log'), 'utf8'); } catch { return '(sem log)'; } })();
      check(name + ': continuação enviada', sent, sent ? '' : 'log:\n' + log);
      check(name + ': texto da continuação', mock.state.prompts[0]?.text === CONTINUATION);
      const warp = JSON.parse(fs.readFileSync(warpState, 'utf8'));
      check(name + ': IP final esperado', warp.ip === expectFinalIp, `ip=${warp.ip} connects=${warp.connects}`);
      check(name + ': reconexões do WARP', warp.connects === expectConnects, `connects=${warp.connects}`);
      if (expectMode) check(name + ': modo do WARP virou túnel', warp.mode === expectMode, `mode=${warp.mode}`);
      const limits = JSON.parse(fs.readFileSync(limitsFile, 'utf8'));
      check(name + ': trava de limite do provedor removida', !limits.providers.some(p => p.providerID === 'opencode' && p.until > Date.now()));
      const stOk = await waitFor(() => {
        try { const s = JSON.parse(fs.readFileSync(path.join(stateDir, 'state.json'), 'utf8')); return s.stats?.continuations >= 1 && !!s.heartbeat; } catch { return false; }
      }, 3000);
      check(name + ': estado gravado pelo exe', stOk);
      if (custom) await custom({ svcFile, env, mock, proxy, child, stateDir, warpState });
      check(name + ': processo segue vivo (sem janela)', child.exitCode === null);
      await stopExe(child);
      const child2 = spawnExe(env);
      await sleep(3000);
      check(name + ': reinício não duplica a continuação', mock.state.prompts.length === 1, `prompts=${mock.state.prompts.length}`);
      await stopExe(child2);
    } else {
      await sleep(2500);
      const warp = JSON.parse(fs.readFileSync(warpState, 'utf8'));
      check(name + ': erro que não é limite não dispara troca', mock.state.prompts.length === 0 && warp.connects === 0, `prompts=${mock.state.prompts.length} connects=${warp.connects}`);
    }
  } finally {
    await stopExe(child);
    if (proxy) { try { proxy.server.close(); } catch {} }
    mock.server.close();
    await sleep(200);
    try { fs.rmSync(dir, { recursive: true, force: true }); } catch {}
  }
}

const freeLimit = {
  type: 'provider.free-limit', status: 429,
  message: 'Free usage limit reached. Connect a provider or subscribe to OpenCode Go to keep going, or switch models.',
  response: { body: JSON.stringify({ type: 'error', error: { type: 'FreeUsageLimitError', message: 'Free usage limit reached.' } }) },
  retryAfterMs: 4000000,
};
const overload = { type: 'provider.rate-limit', message: 'The inference service is overloaded. Please try again later.' };

await runScenario('exe free-limit', { errorPayload: freeLimit, expectTrigger: true, ipSequence: ['10.0.0.1', '10.0.0.1', '10.0.0.1', '10.0.0.2'], expectConnects: 3, expectFinalIp: '10.0.0.2' });
await runScenario('exe WARP em modo proxy', { errorPayload: freeLimit, expectTrigger: true, initialMode: 'proxy', ipSequence: ['203.0.113.5', '10.0.0.88'], expectConnects: 1, expectFinalIp: '10.0.0.88', expectMode: 'warp' });
await runScenario('exe overload', { errorPayload: overload, expectTrigger: false, ipSequence: ['10.0.0.1', '10.0.0.2'] });
await runScenario('exe strategy proxy: saída pelo proxy sem tocar o WARP', {
  errorPayload: freeLimit, expectTrigger: true, useProxy: true,
  ipSequence: ['203.0.113.9'], expectConnects: 0, expectFinalIp: '203.0.113.9',
  cfgExtra: url => ({ strategy: 'proxy', proxies: [url], warpAttemptsBeforeProxy: 1, proxyReturnMinutes: 60 }),
  custom: async ({ svcFile, env, mock, proxy, child, stateDir }) => {
    const readSvc = () => { try { return JSON.parse(fs.readFileSync(svcFile, 'utf8')); } catch { return null; } };
    const envWritten = await waitFor(() => { const j = readSvc(); return j && j.env && typeof j.env.HTTPS_PROXY === 'string' && j.env.HTTPS_PROXY.startsWith('http://127.0.0.1:'); }, 20000);
    check('exe proxy: env do proxy gravado no service file', envWritten, 'log:\n' + (() => { try { return fs.readFileSync(path.join(stateDir, 'autowarp.log'), 'utf8'); } catch { return '(sem log)'; } })());
    const connectHit = await waitFor(() => proxy.connects.some(c => c.includes(':' + mock.port)), 5000);
    check('exe proxy: CONNECT do egresso visto pelo proxy', connectHit, 'connects=' + JSON.stringify(proxy.connects));
    const stOk = await waitFor(() => { try { const s = JSON.parse(fs.readFileSync(path.join(stateDir, 'state.json'), 'utf8')); return s.proxy && s.proxy.mode === 'proxy' && s.proxy.url === proxy.url; } catch { return false; } }, 5000);
    check('exe proxy: estado marca saída via proxy', stOk);
  },
});

// Painel de configuração (ConfigForm) via reflexão: carrega o config existente, salva
// pelo form e confere que as novas chaves entraram sem perder as antigas.
async function configFormTest() {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'autowarp-cfg-'));
  const stateDir = path.join(dir, 'state');
  fs.mkdirSync(stateDir, { recursive: true });
  const cfgPath = path.join(dir, 'config.json');
  fs.writeFileSync(cfgPath, JSON.stringify({ strategy: 'warp-then-proxy', proxies: ['http://antigo:1'], warpAttemptsBeforeProxy: 3, proxyReturnMinutes: 45, keepMe: 'valor' }));
  const ps = [
    '$ErrorActionPreference = "Stop"',
    '$out = New-Object System.Collections.ArrayList',
    'function Add-Check($name, $ok, $detail) { [void]$out.Add(@{ name = $name; ok = [bool]$ok; detail = [string]$detail }) }',
    'try {',
    '  Add-Type -AssemblyName System.Web.Extensions',
    '  Add-Type -AssemblyName System.Windows.Forms',
    '  $cfgPath = ' + JSON.stringify(cfgPath),
    '  $env:AUTOWARP_CONFIG = $cfgPath',
    '  $env:AUTOWARP_STATE_DIR = ' + JSON.stringify(stateDir),
    '  $env:AUTOWARP_NO_BALLOON = "1"', // silencia o MessageBox de confirmação do Save
    '  $asm = [System.Reflection.Assembly]::LoadFrom(' + JSON.stringify(EXE) + ')',
    '  $tCfg = $asm.GetType("AutoWarp.AppConfig")',
    '  $js = New-Object System.Web.Script.Serialization.JavaScriptSerializer',
    '  $cfg = $tCfg.GetMethod("Load", [Reflection.BindingFlags]"Static,Public").Invoke($null, [object[]]@($cfgPath, [System.Web.Script.Serialization.JavaScriptSerializer]$js))',
    '  Add-Check "load: strategy das chaves novas" ($cfg.strategy -eq "warp-then-proxy") $cfg.strategy',
    '  Add-Check "load: proxies" ($cfg.proxies.Count -eq 1 -and $cfg.proxies[0] -eq "http://antigo:1") ($cfg.proxies -join ",")',
    '  Add-Check "load: tentativas" ($cfg.warpAttemptsBeforeProxy -eq 3) $cfg.warpAttemptsBeforeProxy',
    '  Add-Check "load: retorno" ($cfg.proxyReturnMinutes -eq 45) $cfg.proxyReturnMinutes',
    '  $tForm = $asm.GetType("AutoWarp.ConfigForm")',
    '  $ctor = $tForm.GetConstructor([Reflection.BindingFlags]"NonPublic,Instance,Public", $null, [Type[]]@($tCfg), $null)',
    '  $form = $ctor.Invoke([object[]]@($cfg))',
    '  $ff = [Reflection.BindingFlags]"NonPublic,Instance"',
    '  $cb = $tForm.GetField("_cbStrategy", $ff).GetValue($form)',
    '  $cb.SelectedIndex = 2',
    '  $txt = $tForm.GetField("_txtProxies", $ff).GetValue($form)',
    '  $txt.Text = "http://127.0.0.1:1234"',
    '  $na = $tForm.GetField("_numAttempts", $ff).GetValue($form)',
    '  $na.Value = 7',
    '  $nr = $tForm.GetField("_numReturn", $ff).GetValue($form)',
    '  $nr.Value = 30',
    '  $tForm.GetMethod("Save", $ff).Invoke($form, [object[]]@())',
    '  $form.Dispose()',
    '  $saved = Get-Content $cfgPath -Raw | ConvertFrom-Json',
    '  Add-Check "form: strategy salva" ($saved.strategy -eq "proxy") $saved.strategy',
    '  Add-Check "form: proxy salvo" ($saved.proxies.Count -eq 1 -and $saved.proxies[0] -eq "http://127.0.0.1:1234") ($saved.proxies -join ",")',
    '  Add-Check "form: tentativas salvas" ($saved.warpAttemptsBeforeProxy -eq 7) $saved.warpAttemptsBeforeProxy',
    '  Add-Check "form: retorno salvo" ($saved.proxyReturnMinutes -eq 30) $saved.proxyReturnMinutes',
    '  Add-Check "form: outras chaves preservadas" ($saved.keepMe -eq "valor") $saved.keepMe',
    '} catch {',
    '  Add-Check "configform: excecao" $false $_.Exception.Message',
    '}',
    '$out | ConvertTo-Json -Depth 4',
  ].join('\r\n');
  const psFile = path.join(dir, 'cfgform-test.ps1');
  fs.writeFileSync(psFile, '\ufeff' + ps); // BOM: pwsh 5.1 lê UTF-8 sem BOM como ANSI
  try {
    const { execFileSync } = await import('node:child_process');
    const raw = execFileSync('powershell.exe', ['-NoProfile', '-STA', '-ExecutionPolicy', 'Bypass', '-File', psFile], { encoding: 'utf8', timeout: 60000, windowsHide: true });
    let parsed;
    try { parsed = JSON.parse(raw.trim()); } catch { check('configform: saída do powershell', false, raw.slice(0, 400)); return; }
    for (const c of Array.isArray(parsed) ? parsed : [parsed]) check('configform ' + c.name, c.ok, c.detail);
  } finally {
    try { fs.rmSync(dir, { recursive: true, force: true }); } catch {}
  }
}
await configFormTest();

const failed = results.filter(r => !r.ok);
console.log(`\n${results.length - failed.length}/${results.length} verificações passaram.`);
process.exitCode = failed.length ? 1 : 0;
