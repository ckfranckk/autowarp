// Teste de ponta a ponta do AutoWARP com um serviço OpenCode falso e um warp-cli falso.
// Roda com: node test/selftest.mjs
import http from 'node:http';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { spawn } from 'node:child_process';
import { fileURLToPath } from 'node:url';

const HERE = path.dirname(fileURLToPath(import.meta.url));
const AUTOWARP = path.resolve(HERE, '..', 'autowarp.mjs');
const CONTINUATION = 'CONTINUAR-TESTE: retome exatamente de onde parou.';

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
const save = () => fs.writeFileSync(stateFile, JSON.stringify(st));
if (action === 'status') { console.log(st.connected ? 'Status update: Connected\\nNetwork: healthy' : 'Status update: Disconnected'); process.exit(0); }
if (action === 'mode') { st.mode = args[1]; save(); process.exit(0); }
if (action === 'disconnect') { st.connected = false; save(); process.exit(0); }
if (action === 'registration') { process.exit(0); }
if (action === 'tunnel') {
  const sub = args[1];
  if (sub === 'protocol') st.protocol = args[3] || '';
  else if (sub === 'endpoint') st.endpoint = args[3] || '';
  else if (sub === 'rotate-keys') {
    st.keyRotates = (st.keyRotates || 0) + 1;
    if (st.cleanSequence && st.cleanSequence.length) st.ip = st.cleanSequence[Math.min(st.keyRotates - 1, st.cleanSequence.length - 1)];
  }
  save(); process.exit(0);
}
if (action === 'connect') {
  st.connected = true; st.connects++;
  if (st.endpoint && st.cleanSequence && st.cleanSequence.length) st.ip = st.cleanSequence[Math.min((st.keyRotates || 1) - 1, st.cleanSequence.length - 1)];
  else st.ip = st.ipSequence[Math.min(st.connects, st.ipSequence.length - 1)];
  save(); process.exit(0);
}
console.error('acao desconhecida: ' + action); process.exit(1);
`);
  return file;
}

// Stub de Tor: abre o control port (250 OK; SIGNAL NEWNYM gera circuito novo) e o HTTP port
// (proxy CONNECT que responde o "trace" com um IP de saída próprio, 10.9.9.<circuito>).
const FAKE_TOR_SRC = `
const net = require('node:net');
const args = process.argv.slice(2);
const getPort = name => { const i = args.indexOf(name); return i >= 0 ? Number(String(args[i + 1]).split(':').pop()) : 0; };
const controlPort = getPort('--ControlPort');
const httpPort = getPort('--HTTPPort');
let circuits = 0;
net.createServer(sock => {
  sock.on('data', d => {
    sock.write('250 OK\\r\\n');
    if (String(d).includes('SIGNAL NEWNYM')) circuits++;
  });
}).listen(controlPort, '127.0.0.1');
net.createServer(sock => {
  let buf = '', handshaked = false;
  sock.on('data', d => {
    buf += d.toString('latin1');
    if (!handshaked) {
      if (!buf.includes('\\r\\n\\r\\n')) return;
      handshaked = true;
      sock.write('HTTP/1.1 200 Connection Established\\r\\n\\r\\n');
      buf = '';
      return;
    }
    if (!buf.includes('\\r\\n\\r\\n')) return;
    const body = 'ip=10.9.9.' + Math.min(circuits, 250) + '\\nwarp=off\\ncol=BR\\n';
    sock.end('HTTP/1.1 200 OK\\r\\nContent-Type: text/plain\\r\\nContent-Length: ' + body.length + '\\r\\n\\r\\n' + body);
  });
  sock.on('error', () => {});
}).listen(httpPort, '127.0.0.1');
setInterval(() => {}, 60000);
`;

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
    onPrompt: null,
  };
  const password = 'senha-de-teste';
  const server = http.createServer((req, res) => {
    const url = new URL(req.url, 'http://x');
    const send = (code, obj, raw) => { res.writeHead(code, { 'Content-Type': raw ? 'text/plain' : 'application/json' }); res.end(raw ? obj : JSON.stringify(obj)); };
    const authed = req.headers.authorization === 'Basic ' + Buffer.from('opencode:' + password).toString('base64');
    if (url.pathname === '/trace') {
      try { const st = JSON.parse(fs.readFileSync(warpState, 'utf8')); const tunnel = st.connected && st.mode !== 'proxy'; return send(200, `ip=${st.ip}\nwarp=${tunnel ? 'on' : 'off'}\ncol=BR\n`, true); } catch { return send(500, 'erro', true); }
    }
    if (url.pathname === '/update-rel') return send(200, { tag_name: 'v9.9.9', html_url: 'https://example.com/releases/tag/v9.9.9' });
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
        if (state.onPrompt) { try { state.onPrompt(state); } catch {} }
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

function spawnDaemon(env) {
  const child = spawn(process.execPath, [AUTOWARP, 'run'], { env: { ...process.env, ...env }, stdio: ['ignore', 'pipe', 'pipe'], windowsHide: true });
  let out = '';
  child.stdout.on('data', d => { out += d; });
  child.stderr.on('data', d => { out += d; });
  child.getOutput = () => out;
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

async function stopDaemon(child) {
  if (!child || child.exitCode !== null) return;
  try { child.kill(); } catch {}
  await waitFor(() => child.exitCode !== null, 4000);
}

async function runScenario(name, opts) {
  const { errorPayload, expectTrigger, ipSequence, initialConnected = true, initialMode = 'warp', repeatLimit = false, expectConnects = 'first', expectFinalIp = '', expectMode = '', cfgExtra = {}, custom = null } = opts;
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'autowarp-test-'));
  if (opts.pre) opts.pre(dir);
  const proxy = opts.useProxy ? await makeConnectProxy() : null;
  const extra = typeof cfgExtra === 'function' ? cfgExtra(proxy ? proxy.url : '', { dir }) : cfgExtra;
  const warpState = path.join(dir, 'warp-state.json');
  fs.writeFileSync(warpState, JSON.stringify({ connected: initialConnected, mode: initialMode, ip: ipSequence[0], connects: 0, ipSequence, cleanSequence: opts.cleanSequence || [] }));
  const fakeWarp = makeFakeWarp(dir);
  const mock = await makeMock(dir, { errorPayload, warpState });
  if (repeatLimit) {
    mock.state.onPrompt = st => {
      if (st.prompts.length !== 1) return;
      st.messages.push({ id: 'msg_idle_2', type: 'idle', time: { created: Date.now() + 50 }, outcome: 'failed', error: freeLimit });
    };
  }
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
    sendRetryWaitMs: 300,
    startGraceMinutes: 15,
    continuation: CONTINUATION,
    ...extra,
  }));
  const env = { AUTOWARP_STATE_DIR: path.join(dir, 'state'), AUTOWARP_CONFIG: cfgFile };
  // Nunca tocar a rede real: sem override do teste, aponta para uma URL morta local.
  const extraEnv = opts.daemonEnv ? (typeof opts.daemonEnv === 'function' ? opts.daemonEnv(mock) : opts.daemonEnv)
    : { AUTOWARP_UPDATE_URL: 'http://127.0.0.1:9/inexistente' };
  const child = spawnDaemon({ ...env, ...extraEnv });
  try {
    if (expectTrigger) {
      const expected = repeatLimit ? 2 : 1;
      const sent = await waitFor(() => mock.state.prompts.length >= expected, 30000);
      check(name + ': continuação enviada', sent, sent ? '' : 'log:\n' + child.getOutput());
      check(name + ': texto da continuação', mock.state.prompts[0]?.text === CONTINUATION);
      const warp = JSON.parse(fs.readFileSync(warpState, 'utf8'));
      check(name + ': IP final esperado', warp.ip === expectFinalIp, `ip=${warp.ip} connects=${warp.connects}`);
      if (expectConnects !== null) check(name + ': reconexões do WARP', warp.connects === expectConnects, `connects=${warp.connects}`);
      if (expectMode) check(name + ': modo do WARP virou túnel', warp.mode === expectMode, `mode=${warp.mode}`);
      const limits = JSON.parse(fs.readFileSync(limitsFile, 'utf8'));
      check(name + ': trava de limite do provedor removida', !limits.providers.some(p => p.providerID === 'opencode' && p.until > Date.now()));
      const stateFile = path.join(env.AUTOWARP_STATE_DIR, 'state.json');
      const st = await waitFor(() => { try { const s = JSON.parse(fs.readFileSync(stateFile, 'utf8')); return s.stats?.continuations >= expected; } catch { return false; } }, 3000);
      check(name + ': estado gravado', st);
      if (custom) await custom({ svcFile, env, mock, proxy, child, warpState });
      if (!repeatLimit) {
        await stopDaemon(child);
        const child2 = spawnDaemon(env);
        await sleep(2500);
        check(name + ': reinício não duplica a continuação', mock.state.prompts.length === 1, `prompts=${mock.state.prompts.length}`);
        await stopDaemon(child2);
      }
    } else {
      if (custom) await custom({ svcFile, env, mock, proxy, child, warpState });
      await sleep(2500);
      const warp = JSON.parse(fs.readFileSync(warpState, 'utf8'));
      check(name + ': erro que não é limite não dispara troca', mock.state.prompts.length === 0 && warp.connects === 0, `prompts=${mock.state.prompts.length} connects=${warp.connects}`);
    }
  } finally {
    await stopDaemon(child);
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

await runScenario('free-limit com WARP ligado no mesmo IP', {
  errorPayload: freeLimit, expectTrigger: true,
  ipSequence: ['10.0.0.1', '10.0.0.1', '10.0.0.1', '10.0.0.2'], expectConnects: 3, expectFinalIp: '10.0.0.2',
});
await runScenario('free-limit com WARP desligado', {
  errorPayload: freeLimit, expectTrigger: true, initialConnected: false,
  ipSequence: ['203.0.113.9', '10.0.0.77'], expectConnects: 1, expectFinalIp: '10.0.0.77',
});
await runScenario('limite repetido dispara nova troca', {
  errorPayload: freeLimit, expectTrigger: true, repeatLimit: true,
  ipSequence: ['10.0.0.1', '10.0.0.2', '10.0.0.3'], expectConnects: 2, expectFinalIp: '10.0.0.3',
});
await runScenario('WARP conectado em modo proxy (sem túnel)', {
  errorPayload: freeLimit, expectTrigger: true, initialMode: 'proxy',
  ipSequence: ['203.0.113.5', '10.0.0.88'], expectConnects: 1, expectFinalIp: '10.0.0.88', expectMode: 'warp',
});
await runScenario('erro de sobrecarga não dispara nada', {
  errorPayload: overload, expectTrigger: false,
  ipSequence: ['10.0.0.1', '10.0.0.2'], expectConnects: 0,
});

const hasProxyEnv = j => j && j.env && typeof j.env.HTTPS_PROXY === 'string' && j.env.HTTPS_PROXY.startsWith('http://127.0.0.1:');
const readSvc = f => { try { return JSON.parse(fs.readFileSync(f, 'utf8')); } catch { return null; } };
const readState = dir => { try { return JSON.parse(fs.readFileSync(path.join(dir, 'state.json'), 'utf8')); } catch { return null; } };

// Cenário v3 A: WARP primeiro; após N tentativas sem progresso (limite recorrente ou
// falha de rotação) troca para o proxy; sem limites por proxyReturnMinutes, volta ao WARP.
await runScenario('warp-then-proxy: troca após tentativas sem progresso e volta sozinho', {
  errorPayload: freeLimit, expectTrigger: true, repeatLimit: true, useProxy: true,
  ipSequence: ['10.0.0.1', '10.0.0.2'], expectConnects: 1, expectFinalIp: '10.0.0.2',
  cfgExtra: url => ({ strategy: 'warp-then-proxy', proxies: [url], warpAttemptsBeforeProxy: 1, cleanEnabled: false, torEnabled: false, proxyReturnMinutes: 0.02 }),
  custom: async ({ svcFile, env, mock, proxy, child }) => {
    const envWritten = await waitFor(() => hasProxyEnv(readSvc(svcFile)), 20000);
    check('warp-then-proxy: env do proxy gravado no service file', envWritten, 'log:\n' + child.getOutput());
    const connectHit = await waitFor(() => proxy.connects.some(c => c.includes(':' + mock.port)), 5000);
    check('warp-then-proxy: CONNECT do egresso visto pelo proxy', connectHit, 'connects=' + JSON.stringify(proxy.connects));
    const back = await waitFor(() => { const s = readState(env.AUTOWARP_STATE_DIR); return s && s.proxy && s.proxy.mode === 'warp' && s.proxy.url === ''; }, 20000);
    check('warp-then-proxy: voltou ao WARP após proxyReturnMinutes sem limites', back);
    const envCleared = await waitFor(() => { const j = readSvc(svcFile); return j && !j.env; }, 10000);
    check('warp-then-proxy: env do proxy removido ao voltar ao WARP', envCleared);
  },
});

// Cenário v3 B: strategy "proxy" — o WARP nunca é tocado; saída direto pelo proxy.
await runScenario('strategy proxy: usa o proxy desde o primeiro limite', {
  errorPayload: freeLimit, expectTrigger: true, repeatLimit: true, useProxy: true,
  ipSequence: ['203.0.113.9', '10.0.0.2'], expectConnects: 0, expectFinalIp: '203.0.113.9',
  cfgExtra: url => ({ strategy: 'proxy', proxies: [url], warpAttemptsBeforeProxy: 1, proxyReturnMinutes: 60 }),
  custom: async ({ svcFile, env, mock, proxy, child, warpState }) => {
    const envWritten = await waitFor(() => hasProxyEnv(readSvc(svcFile)), 20000);
    check('proxy: env do proxy gravado no service file', envWritten, 'log:\n' + child.getOutput());
    const connectHit = await waitFor(() => proxy.connects.some(c => c.includes(':' + mock.port)), 5000);
    check('proxy: CONNECT do egresso visto pelo proxy', connectHit, 'connects=' + JSON.stringify(proxy.connects));
    const st = readState(env.AUTOWARP_STATE_DIR);
    check('proxy: estado marca saída via proxy', st && st.proxy && st.proxy.mode === 'proxy' && st.proxy.url === proxy.url, JSON.stringify(st && st.proxy));
    await sleep(1500);
    const warp = JSON.parse(fs.readFileSync(warpState, 'utf8'));
    check('proxy: WARP não foi acionado nenhuma vez', warp.connects === 0, `connects=${warp.connects}`);
  },
});

// Cenário v3 C: recarga quente — o painel do tray grava o config e o motor troca de
// estratégia sem reiniciar (e volta ao limpar o proxy).
await runScenario('recarga quente: painel troca a estratégia com o motor rodando', {
  errorPayload: overload, expectTrigger: false, useProxy: true,
  ipSequence: ['10.0.0.1', '10.0.0.2'], expectConnects: 0,
  cfgExtra: () => ({ strategy: 'warp', proxies: [], warpAttemptsBeforeProxy: 1, proxyReturnMinutes: 60 }),
  custom: async ({ svcFile, env, proxy, child, warpState }) => {
    const cfgFile = env.AUTOWARP_CONFIG;
    const writeCfg = obj => { const c = JSON.parse(fs.readFileSync(cfgFile, 'utf8')); fs.writeFileSync(cfgFile, JSON.stringify({ ...c, ...obj })); };
    await sleep(1200); // deixa o daemon capturar o mtime original antes de reescrever
    writeCfg({ strategy: 'proxy', proxies: [proxy.url] });
    const on = await waitFor(() => { const s = readState(env.AUTOWARP_STATE_DIR); return s && s.proxy && s.proxy.mode === 'proxy' && s.proxy.url === proxy.url; }, 15000);
    check('hot-reload: trocou para proxy sem reiniciar', on, 'log:\n' + child.getOutput());
    const envWritten = await waitFor(() => hasProxyEnv(readSvc(svcFile)), 10000);
    check('hot-reload: env do proxy gravado no service file', envWritten);
    writeCfg({ strategy: 'warp', proxies: [] });
    const off = await waitFor(() => { const s = readState(env.AUTOWARP_STATE_DIR); return s && s.proxy && s.proxy.mode === 'warp' && s.proxy.url === ''; }, 15000);
    check('hot-reload: voltou ao WARP ao mudar a estratégia', off);
    const envCleared = await waitFor(() => { const j = readSvc(svcFile); return j && !j.env; }, 10000);
    check('hot-reload: env do proxy removido ao voltar ao WARP', envCleared);
    const warp = JSON.parse(fs.readFileSync(warpState, 'utf8'));
    check('hot-reload: WARP não foi acionado nenhuma vez', warp.connects === 0, `connects=${warp.connects}`);
  },
});

// ---------- v4: cascata WARP → clean endpoint → Tor → proxy ----------

// v4 A: WARP preso no mesmo IP → perna clean endpoint troca o túnel e resolve.
await runScenario('v4 clean endpoint: troca o endpoint do túnel quando o WARP não muda o IP', {
  errorPayload: freeLimit, expectTrigger: true,
  ipSequence: ['10.0.0.1', '10.0.0.1', '10.0.0.1'], cleanSequence: ['10.7.0.5', '10.7.0.6'],
  expectConnects: null, expectFinalIp: '10.7.0.5',
  cfgExtra: () => ({ cleanEnabled: true, torEnabled: false, warpAttemptsBeforeNext: 1 }),
  custom: async ({ env, child }) => {
    const seen = await waitFor(() => { const s = readState(env.AUTOWARP_STATE_DIR); return s && s.exit && s.exit.leg === 'clean' && s.stats?.continuations >= 1; }, 25000);
    const st = seen ? readState(env.AUTOWARP_STATE_DIR) : null;
    check('v4 clean: estado.exit marca a perna clean', !!st, 'log:\n' + child.getOutput());
    check('v4 clean: último egresso registrado no estado', st && st.exit.lastEgressIp === '10.7.0.5', JSON.stringify(st && st.exit));
    check('v4 clean: log mostra o endpoint aplicado', child.getOutput().includes('clean endpoint 162.159.192.1:2408 aplicado'));
  },
});

// v4 B: WARP preso e clean sem IP novo → perna Tor (stub local, sem rede real).
await runScenario('v4 tor: cai para o Tor (stub) quando WARP e clean não resolvem', {
  errorPayload: freeLimit, expectTrigger: true,
  ipSequence: ['10.0.0.1', '10.0.0.1'], cleanSequence: ['10.0.0.1'],
  expectConnects: null, expectFinalIp: '10.0.0.1', // o egresso do Tor não aparece no warp-state
  pre: dir => fs.writeFileSync(path.join(dir, 'fake-tor.cjs'), FAKE_TOR_SRC),
  cfgExtra: (_url, { dir }) => ({
    cleanEnabled: true, torEnabled: true,
    warpAttemptsBeforeNext: 1, cleanAttemptsBeforeNext: 1,
    torCli: process.execPath, torArgs: [path.join(dir, 'fake-tor.cjs')],
    tor: { httpPort: 18080, socksPort: 19050, controlPort: 19051, dir: '' },
  }),
  custom: async ({ env, child }) => {
    const seen = await waitFor(() => { const s = readState(env.AUTOWARP_STATE_DIR); return s && s.exit && s.exit.leg === 'tor' && s.stats?.continuations >= 1; }, 30000);
    const st = seen ? readState(env.AUTOWARP_STATE_DIR) : null;
    check('v4 tor: estado.exit marca a perna tor', !!st, 'log:\n' + child.getOutput());
    check('v4 tor: último egresso é o do stub', st && st.exit.lastEgressIp === '10.9.9.1', JSON.stringify(st && st.exit));
    check('v4 tor: log mostra o egresso via Tor', child.getOutput().includes('egresso via Tor'));
  },
});

// v4 C: o IP que bateu no limite vai para burned.json e não volta a ser aceito.
await runScenario('v4 burned: IP que bateu no limite é registrado como queimado', {
  errorPayload: freeLimit, expectTrigger: true,
  ipSequence: ['10.0.0.1', '10.0.0.9'], expectConnects: 1, expectFinalIp: '10.0.0.9',
  cfgExtra: () => ({ cleanEnabled: false, torEnabled: false, burnedTtlMinutes: 90 }),
  custom: async ({ env, child }) => {
    const bf = path.join(env.AUTOWARP_STATE_DIR, 'burned.json');
    const b = await waitFor(() => { try { const j = JSON.parse(fs.readFileSync(bf, 'utf8')); return j['10.0.0.1'] > Date.now() ? j : null; } catch { return null; } }, 15000);
    check('v4 burned: 10.0.0.1 registrado com TTL', !!b, 'log:\n' + child.getOutput());
    check('v4 burned: IP novo (10.0.0.9) não foi queimado', b && !b['10.0.0.9']);
  },
});

// v4 D: verificação de atualização — só avisa (estado + log); nunca atualiza sozinho.
await runScenario('v4 update: release nova aparece no estado e no log sem atualizar sozinho', {
  errorPayload: overload, expectTrigger: false,
  ipSequence: ['10.0.0.1', '10.0.0.2'], expectConnects: 0,
  cfgExtra: () => ({ updateCheckEnabled: true, updateCheckIntervalHours: 24 }),
  daemonEnv: mock => ({ AUTOWARP_UPDATE_URL: `http://127.0.0.1:${mock.port}/update-rel` }),
  custom: async ({ env, child }) => {
    const ok = await waitFor(() => { const s = readState(env.AUTOWARP_STATE_DIR); return s && s.exit && s.exit.updateVersion === '9.9.9'; }, 15000);
    check('v4 update: versão nova vista no estado (exit.updateVersion)', ok, 'log:\n' + child.getOutput());
    check('v4 update: aviso registrado no log', child.getOutput().includes('atualização disponível'));
    check('v4 update: URL da release guardada', (readState(env.AUTOWARP_STATE_DIR)?.exit?.updateUrl || '').includes('v9.9.9'));
  },
});

// v4 E: alias de compatibilidade — warpAttemptsBeforeNext sobrepõe warpAttemptsBeforeProxy.
await runScenario('v4 alias: warpAttemptsBeforeNext vale como limite de progresso da perna WARP', {
  errorPayload: freeLimit, expectTrigger: true,
  ipSequence: ['10.0.0.1', '10.0.0.1', '10.0.0.1'], cleanSequence: ['10.7.0.5'],
  expectConnects: null, expectFinalIp: '10.7.0.5',
  cfgExtra: () => ({ cleanEnabled: true, torEnabled: false, warpAttemptsBeforeProxy: 99, warpAttemptsBeforeNext: 1 }),
  custom: async ({ env, child }) => {
    const ok = await waitFor(() => { const s = readState(env.AUTOWARP_STATE_DIR); return s && s.exit && s.exit.leg === 'clean' && s.stats?.continuations >= 1; }, 25000);
    check('v4 alias: warpAttemptsBeforeNext=1 venceu o alias antigo (99)', ok, 'log:\n' + child.getOutput());
  },
});

const failed = results.filter(r => !r.ok);
console.log(`\n${results.length - failed.length}/${results.length} verificações passaram.`);
process.exitCode = failed.length ? 1 : 0;
