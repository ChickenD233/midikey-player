/**
 * MidiKeyPlayer PHP HTTP 中转站联调脚本
 *
 * 用法：
 *   $env:RELAY_URL="https://midikeyplayer.h.siyiyun.cn"
 *   node relay-php/test-relay.mjs
 */

import crypto from 'node:crypto';

const BASE = (process.env.RELAY_URL || 'http://127.0.0.1:8787').replace(/\/+$/, '');
const API = `${BASE}/api.php`;

let passed = 0;
let failed = 0;

function assert(cond, label) {
  if (cond) {
    console.log(`  [PASS] ${label}`);
    passed++;
  } else {
    console.error(`  [FAIL] ${label}`);
    failed++;
  }
}

function pbkdf2Hex(input, salt) {
  return crypto.pbkdf2Sync(input, salt, 100000, 32, 'sha256').toString('hex');
}

async function postJson(url, body, token) {
  const headers = { 'Content-Type': 'application/json' };
  if (token) headers['X-Peer-Token'] = token;
  const res = await fetch(url, { method: 'POST', headers, body: JSON.stringify(body) });
  const text = await res.text();
  let json = null;
  try { json = JSON.parse(text); } catch {}
  return { status: res.status, text, json };
}

async function getJson(url, token) {
  const headers = {};
  if (token) headers['X-Peer-Token'] = token;
  const res = await fetch(url, { method: 'GET', headers });
  const text = await res.text();
  let json = null;
  try { json = JSON.parse(text); } catch {}
  return { status: res.status, text, json };
}

async function main() {
  console.log(`Testing PHP relay at: ${API}`);

  // 1. Health check
  const health = await getJson(`${API}?a=health`);
  assert(health.status === 200 && health.text.trim() === 'ok', 'GET ?a=health returns ok');

  const roomName = `selftest-${Date.now()}-${Math.random().toString(16).slice(2, 8)}`;
  const roomKey = pbkdf2Hex(roomName, 'midikeyplayer:room:v1');
  const passOk = pbkdf2Hex('secret123', roomKey);
  const passBad = pbkdf2Hex('wrongpass', roomKey);

  // 2. Host joins
  const hostJoin = await postJson(`${API}?a=join&k=${roomKey}`, {
    id: 'm_host',
    name: '房主测试',
    verifier: passOk,
    voice: '声部 1',
    xpose: 0,
  });
  assert(hostJoin.status === 200 && hostJoin.json?.t === 'welcome' && !!hostJoin.json?.token, 'Host join succeeds');
  const hostToken = hostJoin.json?.token;

  // 3. Member with wrong password rejected
  const badJoin = await postJson(`${API}?a=join&k=${roomKey}`, {
    id: 'm_guest',
    name: '路人',
    verifier: passBad,
    voice: '声部 2',
    xpose: 0,
  });
  assert(badJoin.status === 403 && badJoin.json?.t === 'error', 'Wrong password rejected with 403');

  // 4. Member with right password joins
  const guestJoin = await postJson(`${API}?a=join&k=${roomKey}`, {
    id: 'm_guest',
    name: '成员测试',
    verifier: passOk,
    voice: '声部 2',
    xpose: 0,
  });
  assert(guestJoin.status === 200 && guestJoin.json?.peers?.length === 2, 'Guest join succeeds and sees 2 peers');
  const guestToken = guestJoin.json?.token;
  let guestSeq = guestJoin.json?.seq || 0;

  // 5. Guest marks ready
  const readyRes = await postJson(`${API}?a=send&k=${roomKey}`, {
    id: 'm_guest',
    t: 'ready',
    on: true,
  }, guestToken);
  assert(readyRes.status === 200 && readyRes.json?.ok === true, 'Guest ready accepted');
  guestSeq = readyRes.json?.seq || guestSeq;

  // 6. Host polls and sees guest ready in roster
  const hostPoll1 = await getJson(`${API}?a=poll&k=${roomKey}&pid=m_host&since=${hostJoin.json.seq}&wait=1`, hostToken);
  const lastRoster = [...(hostPoll1.json?.events || [])].reverse().find(e => e.t === 'roster');
  const guestEntry = lastRoster?.peers?.find(p => p.id === 'm_guest');
  assert(guestEntry?.ready === true, 'Host receives roster with guest ready=true');

  // 7. Long-poll test: start guest poll (wait=6), host sends start after 250ms
  const pollPromise = getJson(`${API}?a=poll&k=${roomKey}&pid=m_guest&since=${guestSeq}&wait=6`, guestToken);
  await new Promise(r => setTimeout(r, 250));
  const startRes = await postJson(`${API}?a=send&k=${roomKey}`, {
    id: 'm_host',
    t: 'start',
    delayMs: 3000,
    positionSec: 12.5,
  }, hostToken);
  assert(startRes.status === 200 && startRes.json?.ok === true, 'Host sends start');

  const guestPollStart = await pollPromise;
  const startEv = (guestPollStart.json?.events || []).find(e => e.t === 'start');
  assert(startEv && startEv.positionSec === 12.5 && startEv.delayMs <= 3000 && startEv.delayMs >= 1500, 'Guest receives start via long-poll with compensated delayMs');
  guestSeq = guestPollStart.json?.seq || guestSeq;

  // 8. Host sends pause & xpose
  await postJson(`${API}?a=send&k=${roomKey}`, { id: 'm_host', t: 'xpose', xpose: 2 }, hostToken);
  await postJson(`${API}?a=send&k=${roomKey}`, { id: 'm_host', t: 'pause' }, hostToken);
  const guestPoll2 = await getJson(`${API}?a=poll&k=${roomKey}&pid=m_guest&since=${guestSeq}&wait=1`, guestToken);
  const evs2 = guestPoll2.json?.events || [];
  assert(evs2.some(e => e.t === 'xpose' && e.xpose === 2), 'Guest receives unified xpose=2');
  assert(evs2.some(e => e.t === 'pause'), 'Guest receives pause');
  guestSeq = guestPoll2.json?.seq || guestSeq;

  // 9. Host sends stop
  await postJson(`${API}?a=send&k=${roomKey}`, { id: 'm_host', t: 'stop' }, hostToken);
  const guestPoll3 = await getJson(`${API}?a=poll&k=${roomKey}&pid=m_guest&since=${guestSeq}&wait=1`, guestToken);
  assert((guestPoll3.json?.events || []).some(e => e.t === 'stop'), 'Guest receives stop');

  // 10. Guest leaves and host sees 1 peer
  const leaveRes = await postJson(`${API}?a=send&k=${roomKey}`, { id: 'm_guest', t: 'leave' }, guestToken);
  assert(leaveRes.status === 200, 'Guest leave accepted');

  console.log(`\n结果：${passed} 通过 / ${failed} 失败`);
  process.exit(failed > 0 ? 1 : 0);
}

main().catch(err => {
  console.error(err);
  process.exit(1);
});
