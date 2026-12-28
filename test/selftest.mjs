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

async function stopDaemon(child) {
  if (!child || child.exitCode !== null) return;
  try { child.kill(); } catch {}
  await waitFor(() => child.exitCode !== null, 4000);
}

async function runScenario(name, opts) {
  const { errorPayload, expectTrigger, ipSequence, initialConnected = true, initialMode = 'warp', repeatLimit = false, expectConnects = 'first', expectFinalIp = '', expectMode = '' } = opts;
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'autowarp-test-'));
  const warpState = path.join(dir, 'warp-state.json');
  fs.writeFileSync(warpState, JSON.stringify({ connected: initialConnected, mode: initialMode, ip: ipSequence[0], connects: 0, ipSequence }));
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
  }));
  const env = { AUTOWARP_STATE_DIR: path.join(dir, 'state'), AUTOWARP_CONFIG: cfgFile };
  const child = spawnDaemon(env);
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
      if (!repeatLimit) {
        await stopDaemon(child);
        const child2 = spawnDaemon(env);
        await sleep(2500);
        check(name + ': reinício não duplica a continuação', mock.state.prompts.length === 1, `prompts=${mock.state.prompts.length}`);
        await stopDaemon(child2);
      }
    } else {
      await sleep(2500);
      const warp = JSON.parse(fs.readFileSync(warpState, 'utf8'));
      check(name + ': erro que não é limite não dispara troca', mock.state.prompts.length === 0 && warp.connects === 0, `prompts=${mock.state.prompts.length} connects=${warp.connects}`);
    }
  } finally {
    await stopDaemon(child);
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

const failed = results.filter(r => !r.ok);
console.log(`\n${results.length - failed.length}/${results.length} verificações passaram.`);
process.exitCode = failed.length ? 1 : 0;
