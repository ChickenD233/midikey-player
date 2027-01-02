<?php
declare(strict_types=1);

/**
 * MidiKeyPlayer 远程同演中转站（PHP HTTP 长轮询版）
 *
 * 适用环境：任意 PHP 7.4+ / 8.x 虚拟主机（nginx / Apache 均可，无需 WebSocket 或常驻进程）。
 * 入口路由：api.php?a=health | join | send | poll（不依赖 URL Rewrite / .htaccess）。
 *
 * 安全设计：
 * - 不存明文房间名（客户端用 PBKDF2 派生 roomKey）。
 * - 不存明文密码（客户端用 PBKDF2 派生 verifier，服务端 hash_equals 校验）。
 * - 房间文件存为 data/room_<roomKey>.php，首行自带 PHP 403 拦截头，防直接下载。
 * - 不传 MIDI 文件、不传按键，仅转发房间名单与播放控制指令。
 */

const PROTOCOL_VERSION = 1;
const DEFAULT_DELAY_MS = 3000;
const MIN_DELAY_MS = 0;
const MAX_DELAY_MS = 30000;
const MAX_NAME = 24;
const MAX_VOICE = 64;
const MAX_PEERS = 32;
const MAX_MESSAGE = 4096;
const MAX_EVENTS = 64;
const RATE_LIMIT_PER_10S = 60;
const PEER_TIMEOUT_SEC = 25;
const ROOM_EXPIRE_SEC = 86400;
const MAX_POLL_WAIT_SEC = 15;
const GUARD_HEADER = "<?php http_response_code(403); exit; ?>\n";

header('X-Content-Type-Options: nosniff');
header('Cache-Control: no-store, no-cache, must-revalidate');

$action = isset($_GET['a']) ? (string)$_GET['a'] : '';
if ($action === '') {
    $path = parse_url($_SERVER['REQUEST_URI'] ?? '/', PHP_URL_PATH);
    $base = trim((string)$path, '/');
    if ($base === 'health') {
        $action = 'health';
    }
}

if ($action === '' || $action === 'info') {
    header('Content-Type: text/plain; charset=utf-8');
    echo "MidiKeyPlayer PHP sync relay (v2-takeover)";
    exit;
}

if ($action === 'health') {
    header('Content-Type: text/plain; charset=utf-8');
    echo "ok";
    exit;
}

$dataDir = __DIR__ . '/data';
ensureDataDir($dataDir);

$roomKey = isset($_GET['k']) ? (string)$_GET['k'] : '';
if (!preg_match('/^[0-9a-f]{32,64}$/', $roomKey)) {
    jsonError(400, '房间键不合法');
}

switch ($action) {
    case 'join':
        handleJoin($dataDir, $roomKey);
        break;
    case 'send':
        handleSend($dataDir, $roomKey);
        break;
    case 'poll':
        handlePoll($dataDir, $roomKey);
        break;
    default:
        jsonError(404, '未知接口');
}

// ================= 接口实现 =================

function handleJoin(string $dataDir, string $roomKey): void
{
    if (($_SERVER['REQUEST_METHOD'] ?? 'GET') !== 'POST') {
        jsonError(405, '需要 POST 请求');
    }

    $msg = readJsonBody();
    $peerId = cleanText($msg['id'] ?? '', 40);
    if ($peerId === '') {
        jsonError(400, '成员号是空的');
    }

    $verifier = isset($msg['verifier']) && is_string($msg['verifier']) ? strtolower(trim($msg['verifier'])) : '';
    if (!preg_match('/^[0-9a-f]{64}$/', $verifier)) {
        jsonError(400, '密码校验值不合法');
    }

    $name = cleanText($msg['name'] ?? '', MAX_NAME);
    if ($name === '') {
        $name = '无名';
    }
    $voice = cleanText($msg['voice'] ?? '', MAX_VOICE);
    $keymap = cleanText($msg['keymap'] ?? '', MAX_VOICE);
    $fp = cleanText($msg['fp'] ?? '', 32);
    $xpose = clampSemitones($msg['xpose'] ?? 0);

    // 1% 概率顺手清理超过 24 小时的空房间文件
    if (random_int(1, 100) === 1) {
        gcOldRooms($dataDir);
    }

    $result = withRoomLock($dataDir, $roomKey, true, function (array &$room) use ($peerId, $verifier, $name, $voice, $keymap, $fp, $xpose) {
        $now = nowMs();
        pruneStalePeers($room, $now);

        if (empty($room['verifier']) || count($room['peers']) === 0) {
            $room['verifier'] = $verifier;
            $room['hostId'] = $peerId;
            $room['takeover'] = false;
            $room['unifiedXpose'] = 0;
            $room['events'] = [];
        } elseif (!hash_equals((string)$room['verifier'], $verifier)) {
            return ['error' => '密码不对', 'status' => 403];
        }

        if (!isset($room['peers'][$peerId]) && count($room['peers']) >= MAX_PEERS) {
            return ['error' => '房间满了', 'status' => 403];
        }

        $token = bin2hex(random_bytes(16));
        $room['peers'][$peerId] = [
            'id' => $peerId,
            'name' => $name,
            'voice' => $voice,
            'keymap' => $keymap,
            'fp' => $fp,
            'xpose' => $xpose,
            'ready' => false,
            'token' => $token,
            'lastSeen' => $now,
            'winStart' => $now,
            'sent' => 0,
        ];

        appendRosterEvent($room, $now);
        $room['updatedAt'] = $now;

        return [
            't' => 'welcome',
            'v' => PROTOCOL_VERSION,
            'peerId' => $peerId,
            'token' => $token,
            'seq' => $room['seq'],
            'peers' => publicPeers($room['peers']),
            'takeover' => !empty($room['takeover']),
            'hostId' => (string)($room['hostId'] ?? ''),
            'xpose' => (int)($room['unifiedXpose'] ?? 0),
            'serverMs' => $now,
        ];
    });

    if (isset($result['error'])) {
        jsonError((int)($result['status'] ?? 400), (string)$result['error']);
    }

    jsonOk($result);
}

function handleSend(string $dataDir, string $roomKey): void
{
    if (($_SERVER['REQUEST_METHOD'] ?? 'GET') !== 'POST') {
        jsonError(405, '需要 POST 请求');
    }

    $msg = readJsonBody();
    $peerId = cleanText($msg['id'] ?? '', 40);
    $token = getAuthToken($msg);
    if ($peerId === '' || $token === '') {
        jsonError(401, '缺少成员身份凭据');
    }

    $type = isset($msg['t']) && is_string($msg['t']) ? $msg['t'] : '';

    $result = withRoomLock($dataDir, $roomKey, false, function (array &$room) use ($peerId, $token, $type, $msg) {
        $now = nowMs();
        if (!isset($room['peers'][$peerId])) {
            $closed = collectClosedEvents($room, $since, $peerId);
            if (count($closed) > 0) {
                return ['seq' => $room['seq'], 'events' => $closed, 'serverMs' => $now];
            }
            return ['error' => '成员不在房间里', 'status' => 401];
        }

        $peer = &$room['peers'][$peerId];
        if (!hash_equals((string)$peer['token'], $token)) {
            return ['error' => '身份令牌无效', 'status' => 401];
        }

        // 10 秒滑窗限流
        if ($now - ($peer['winStart'] ?? 0) > 10000) {
            $peer['winStart'] = $now;
            $peer['sent'] = 0;
        }
        $peer['sent'] = ($peer['sent'] ?? 0) + 1;
        if ($peer['sent'] > RATE_LIMIT_PER_10S) {
            unset($room['peers'][$peerId]);
            appendRosterEvent($room, $now);
            $room['updatedAt'] = $now;
            return ['error' => '发得太快', 'status' => 429];
        }

        $peer['lastSeen'] = $now;
        pruneStalePeers($room, $now);

        switch ($type) {
            case 'leave':
                $closeRoom = (($msg['closeRoom'] ?? false) === true);
                $hadOthers = count($room['peers']) > 1;
                unset($room['peers'][$peerId]);
                if ($closeRoom) {
                    $room['peers'] = [];
                    $room['verifier'] = '';
                    $room['takeover'] = false;
                    $room['unifiedXpose'] = 0;
                    if ($hadOthers) {
                        appendEvent($room, $now, $peerId, true, [
                            't' => 'closed',
                            'reason' => '房主已关闭房间',
                        ]);
                    } else {
                        $room['events'] = [];
                        $room['__delete'] = true;
                    }
                } elseif (count($room['peers']) === 0) {
                    $room['verifier'] = '';
                    $room['takeover'] = false;
                    $room['unifiedXpose'] = 0;
                    $room['events'] = [];
                    $room['__delete'] = true;
                } else {
                    appendRosterEvent($room, $now);
                }
                break;

            case 'ready':
                $peer['ready'] = (($msg['on'] ?? false) === true);
                appendRosterEvent($room, $now);
                break;

            case 'voice':
                $peer['voice'] = cleanText($msg['voice'] ?? '', MAX_VOICE);
                appendRosterEvent($room, $now);
                break;

            case 'keymap':
                $peer['keymap'] = cleanText($msg['keymap'] ?? '', MAX_VOICE);
                appendRosterEvent($room, $now);
                break;

            case 'fp':
                $peer['fp'] = cleanText($msg['fp'] ?? '', 32);
                appendRosterEvent($room, $now);
                break;

            case 'takeover':
                if (($room['hostId'] ?? '') === $peerId) {
                    $room['takeover'] = (($msg['on'] ?? false) === true);
                    appendRosterEvent($room, $now);
                }
                break;

            case 'assign':
                if (($room['hostId'] ?? '') === $peerId) {
                    $targetId = cleanText($msg['targetId'] ?? '', 40);
                    if ($targetId !== '' && isset($room['peers'][$targetId])) {
                        if (array_key_exists('voice', $msg)) {
                            $room['peers'][$targetId]['voice'] = cleanText($msg['voice'] ?? '', MAX_VOICE);
                        }
                        if (array_key_exists('keymap', $msg)) {
                            $room['peers'][$targetId]['keymap'] = cleanText($msg['keymap'] ?? '', MAX_VOICE);
                        }
                        appendRosterEvent($room, $now);
                    }
                }
                break;

            case 'xpose':
                $unified = ($msg['xpose'] === null) ? 0 : clampSemitones($msg['xpose']);
                $peer['xpose'] = $unified;
                $room['unifiedXpose'] = $unified;
                foreach ($room['peers'] as $pid => &$pItem) {
                    $pItem['xpose'] = $unified;
                }
                unset($pItem);
                appendEvent($room, $now, $peerId, true, [
                    't' => 'xpose',
                    'from' => $peerId,
                    'xpose' => $unified,
                ]);
                appendRosterEvent($room, $now);
                break;

            case 'start':
                $delayMs = clampDelay($msg['delayMs'] ?? DEFAULT_DELAY_MS);
                $pos = (isset($msg['positionSec']) && is_numeric($msg['positionSec']))
                    ? max(0.0, (float)$msg['positionSec'])
                    : 0.0;
                $evPayload = [
                    't' => 'start',
                    'from' => $peerId,
                    'delayMs' => $delayMs,
                    'positionSec' => $pos,
                    'eventServerMs' => $now,
                ];
                if (($msg['preview'] ?? false) === true) {
                    $evPayload['preview'] = true;
                }
                appendEvent($room, $now, $peerId, true, $evPayload);
                break;

            case 'pause':
            case 'stop':
                appendEvent($room, $now, $peerId, true, [
                    't' => $type,
                    'from' => $peerId,
                ]);
                break;

            default:
                // 未知消息类型静默忽略
                break;
        }

        $room['updatedAt'] = $now;
        return ['ok' => true, 'seq' => $room['seq'], 'serverMs' => $now];
    });

    if ($result === null) {
        jsonError(404, '房间不存在');
    }
    if (isset($result['error'])) {
        jsonError((int)($result['status'] ?? 400), (string)$result['error']);
    }

    jsonOk($result);
}

function handlePoll(string $dataDir, string $roomKey): void
{
    $peerId = cleanText($_GET['pid'] ?? '', 40);
    $token = getAuthToken([]);
    $since = isset($_GET['since']) ? max(0, (int)$_GET['since']) : 0;
    $waitSec = isset($_GET['wait']) ? max(0, min(MAX_POLL_WAIT_SEC, (int)$_GET['wait'])) : 12;

    if ($peerId === '' || $token === '') {
        jsonError(401, '缺少成员身份凭据');
    }

    $roomFile = roomFilePath($dataDir, $roomKey);
    if (!is_file($roomFile)) {
        jsonError(404, '房间不存在');
    }

    // 先校验身份并刷新保活时间（若距离上次写入超过 10 秒才写盘，减轻 IO）
    $initial = withRoomLock($dataDir, $roomKey, false, function (array &$room) use ($peerId, $token, $since) {
        $now = nowMs();
        if (!isset($room['peers'][$peerId])) {
            $closed = collectClosedEvents($room, $since, $peerId);
            if (count($closed) > 0) {
                return ['seq' => $room['seq'], 'events' => $closed, 'serverMs' => $now];
            }
            return ['error' => '成员不在房间里', 'status' => 401];
        }
        if (!hash_equals((string)$room['peers'][$peerId]['token'], $token)) {
            return ['error' => '身份令牌无效', 'status' => 401];
        }

        $mutated = false;
        if (($now - ($room['peers'][$peerId]['lastSeen'] ?? 0)) >= 10000) {
            $room['peers'][$peerId]['lastSeen'] = $now;
            $mutated = true;
        }
        if (pruneStalePeers($room, $now)) {
            $mutated = true;
        }
        if ($mutated) {
            $room['updatedAt'] = $now;
        }

        $events = collectEvents($room, $since, $peerId, $now);
        return [
            'seq' => $room['seq'],
            'events' => $events,
            'serverMs' => $now,
        ];
    });

    if ($initial === null) {
        jsonError(404, '房间不存在');
    }
    if (isset($initial['error'])) {
        jsonError((int)($initial['status'] ?? 401), (string)$initial['error']);
    }

    if (count($initial['events']) > 0 || $waitSec <= 0) {
        jsonOk($initial);
        return;
    }

    // 长轮询等待：不持锁，仅每 120ms 检查文件 mtime 变化
    @set_time_limit($waitSec + 15);
    @ignore_user_abort(false);
    $deadline = microtime(true) + $waitSec;
    clearstatcache(true, $roomFile);
    $lastMtime = @filemtime($roomFile) ?: 0;
    $lastSize = @filesize($roomFile) ?: 0;

    while (microtime(true) < $deadline) {
        if (connection_aborted()) {
            exit;
        }
        usleep(120000); // 120ms
        clearstatcache(true, $roomFile);
        $mtime = @filemtime($roomFile) ?: 0;
        $size = @filesize($roomFile) ?: 0;
        if ($mtime === $lastMtime && $size === $lastSize) {
            continue;
        }
        $lastMtime = $mtime;
        $lastSize = $size;

        $batch = readRoomSnapshot($roomFile, $peerId, $token, $since);
        if ($batch === null) {
            jsonError(404, '房间不存在');
        }
        if (isset($batch['error'])) {
            jsonError((int)$batch['status'], (string)$batch['error']);
        }
        if (count($batch['events']) > 0) {
            jsonOk($batch);
            return;
        }
    }

    jsonOk([
        'seq' => $since,
        'events' => [],
        'serverMs' => nowMs(),
    ]);
}

// ================= 房间存储与事件 =================

function ensureDataDir(string $dir): void
{
    if (!is_dir($dir)) {
        @mkdir($dir, 0750, true);
    }
    $guardIdx = $dir . '/index.php';
    if (!is_file($guardIdx)) {
        @file_put_contents($guardIdx, "<?php http_response_code(403); exit;\n");
    }
    $htaccess = $dir . '/.htaccess';
    if (!is_file($htaccess)) {
        @file_put_contents($htaccess, "Deny from all\n");
    }
}

function roomFilePath(string $dataDir, string $roomKey): string
{
    return $dataDir . '/room_' . $roomKey . '.php';
}

function defaultRoom(): array
{
    return [
        'v' => PROTOCOL_VERSION,
        'verifier' => '',
        'seq' => 0,
        'updatedAt' => nowMs(),
        'peers' => [],
        'events' => [],
    ];
}

function withRoomLock(string $dataDir, string $roomKey, bool $createIfMissing, callable $fn)
{
    $file = roomFilePath($dataDir, $roomKey);
    if (!$createIfMissing && !is_file($file)) {
        return null;
    }

    $fp = @fopen($file, 'c+');
    if ($fp === false) {
        jsonError(500, '无法打开房间数据文件');
    }

    if (!flock($fp, LOCK_EX)) {
        fclose($fp);
        jsonError(500, '房间锁获取失败');
    }

    $shouldDelete = false;
    try {
        $raw = stream_get_contents($fp);
        $room = decodeRoom($raw);
        $before = json_encode($room, JSON_UNESCAPED_UNICODE);

        $ret = $fn($room);

        if (!empty($room['__delete'])) {
            $shouldDelete = true;
        } else {
            $after = json_encode($room, JSON_UNESCAPED_UNICODE);
            if ($after !== $before) {
                rewind($fp);
                ftruncate($fp, 0);
                fwrite($fp, GUARD_HEADER . $after);
                fflush($fp);
            }
        }
        return $ret;
    } finally {
        flock($fp, LOCK_UN);
        fclose($fp);
        if ($shouldDelete) {
            @unlink($file);
        }
    }
}

function readRoomSnapshot(string $file, string $peerId, string $token, int $since): ?array
{
    $fp = @fopen($file, 'r');
    if ($fp === false) {
        return null;
    }
    if (!flock($fp, LOCK_SH)) {
        fclose($fp);
        return ['seq' => $since, 'events' => [], 'serverMs' => nowMs()];
    }
    try {
        $raw = stream_get_contents($fp);
    } finally {
        flock($fp, LOCK_UN);
        fclose($fp);
    }

    $room = decodeRoom($raw);
    $now = nowMs();
    if (!isset($room['peers'][$peerId])) {
        $closed = collectClosedEvents($room, $since, $peerId);
        if (count($closed) > 0) {
            return ['seq' => $room['seq'], 'events' => $closed, 'serverMs' => $now];
        }
        return ['error' => '成员身份已失效', 'status' => 401];
    }
    if (!hash_equals((string)$room['peers'][$peerId]['token'], $token)) {
        return ['error' => '成员身份已失效', 'status' => 401];
    }

    return [
        'seq' => $room['seq'],
        'events' => collectEvents($room, $since, $peerId, $now),
        'serverMs' => $now,
    ];
}

function decodeRoom($raw): array
{
    if (!is_string($raw) || $raw === '') {
        return defaultRoom();
    }
    $pos = strpos($raw, "\n");
    $json = ($pos !== false) ? substr($raw, $pos + 1) : $raw;
    $decoded = json_decode($json, true);
    if (!is_array($decoded)) {
        return defaultRoom();
    }
    $decoded['peers'] = is_array($decoded['peers'] ?? null) ? $decoded['peers'] : [];
    $decoded['events'] = is_array($decoded['events'] ?? null) ? $decoded['events'] : [];
    $decoded['seq'] = (int)($decoded['seq'] ?? 0);
    return $decoded;
}

function pruneStalePeers(array &$room, int $nowMs): bool
{
    $removed = false;
    $cutoff = $nowMs - (PEER_TIMEOUT_SEC * 1000);
    foreach ($room['peers'] as $id => $peer) {
        if (($peer['lastSeen'] ?? 0) < $cutoff) {
            unset($room['peers'][$id]);
            $removed = true;
        }
    }
    if ($removed) {
        if (count($room['peers']) === 0) {
            $room['verifier'] = '';
            $room['events'] = [];
        } else {
            appendRosterEvent($room, $nowMs);
        }
    }
    return $removed;
}

function collectClosedEvents(array $room, int $since, string $peerId): array
{
    $out = [];
    foreach ($room['events'] as $ev) {
        if (($ev['seq'] ?? 0) <= $since) {
            continue;
        }
        if (($ev['from'] ?? '') === $peerId) {
            continue;
        }
        if (($ev['msg']['t'] ?? '') === 'closed') {
            $out[] = $ev['msg'];
        }
    }
    return $out;
}

function appendRosterEvent(array &$room, int $nowMs): void
{
    appendEvent($room, $nowMs, '', false, [
        't' => 'roster',
        'peers' => publicPeers($room['peers']),
        'takeover' => !empty($room['takeover']),
        'hostId' => (string)($room['hostId'] ?? ''),
        'xpose' => (int)($room['unifiedXpose'] ?? 0),
    ]);
}

function appendEvent(array &$room, int $nowMs, string $from, bool $exceptSelf, array $msg): void
{
    $room['seq'] = ((int)$room['seq']) + 1;
    $room['events'][] = [
        'seq' => $room['seq'],
        'ts' => $nowMs,
        'from' => $from,
        'exceptSelf' => $exceptSelf,
        'msg' => $msg,
    ];
    if (count($room['events']) > MAX_EVENTS) {
        $room['events'] = array_slice($room['events'], -MAX_EVENTS);
    }
}

function collectEvents(array $room, int $since, string $peerId, int $nowMs): array
{
    $out = [];
    foreach ($room['events'] as $ev) {
        if (($ev['seq'] ?? 0) <= $since) {
            continue;
        }
        if (($ev['exceptSelf'] ?? false) === true && ($ev['from'] ?? '') === $peerId) {
            continue;
        }
        $msg = $ev['msg'];
        // 对 start 事件扣除在服务端队列里等待的毫秒数（同一台服务器时钟，无跨机钟差）
        if (($msg['t'] ?? '') === 'start' && isset($msg['eventServerMs'])) {
            $queuedMs = max(0, $nowMs - (int)$msg['eventServerMs']);
            $origDelay = (int)($msg['delayMs'] ?? DEFAULT_DELAY_MS);
            if ($origDelay > 0) {
                $msg['delayMs'] = max(0, $origDelay - $queuedMs);
            }
            unset($msg['eventServerMs']);
        }
        $out[] = $msg;
    }
    return $out;
}

function publicPeers(array $peers): array
{
    $list = [];
    foreach ($peers as $p) {
        $list[] = [
            'id' => (string)$p['id'],
            'name' => (string)$p['name'],
            'voice' => (string)$p['voice'],
            'keymap' => (string)($p['keymap'] ?? ''),
            'fp' => (string)($p['fp'] ?? ''),
            'xpose' => (int)$p['xpose'],
            'ready' => (bool)$p['ready'],
        ];
    }
    return $list;
}

function gcOldRooms(string $dataDir): void
{
    $files = @glob($dataDir . '/room_*.php');
    if (!is_array($files)) {
        return;
    }
    $cutoff = time() - ROOM_EXPIRE_SEC;
    foreach ($files as $f) {
        if ((@filemtime($f) ?: 0) < $cutoff) {
            @unlink($f);
        }
    }
}

// ================= 工具函数 =================

function nowMs(): int
{
    return (int)round(microtime(true) * 1000);
}

function readJsonBody(): array
{
    $raw = file_get_contents('php://input');
    if ($raw === false || strlen($raw) > MAX_MESSAGE) {
        jsonError(400, '消息太长或无法读取');
    }
    $data = json_decode($raw, true);
    if (!is_array($data)) {
        jsonError(400, '消息不是合法的 JSON');
    }
    return $data;
}

function getAuthToken(array $body): string
{
    if (!empty($_SERVER['HTTP_X_PEER_TOKEN'])) {
        return trim((string)$_SERVER['HTTP_X_PEER_TOKEN']);
    }
    if (!empty($_GET['token']) && is_string($_GET['token'])) {
        return trim($_GET['token']);
    }
    if (!empty($body['token']) && is_string($body['token'])) {
        return trim($body['token']);
    }
    return '';
}

function cleanText($value, int $max): string
{
    if (!is_string($value)) {
        return '';
    }
    $s = preg_replace('/[\x00-\x1F\x7F]/u', '', $value);
    $s = trim((string)$s);
    if (function_exists('mb_substr')) {
        return mb_substr($s, 0, $max, 'UTF-8');
    }
    return substr($s, 0, $max);
}

function clampDelay($value): int
{
    if (!is_numeric($value)) {
        return DEFAULT_DELAY_MS;
    }
    $n = (int)round((float)$value);
    return max(MIN_DELAY_MS, min(MAX_DELAY_MS, $n));
}

function clampSemitones($value): int
{
    if (!is_numeric($value)) {
        return 0;
    }
    $n = (int)round((float)$value);
    return max(-24, min(24, $n));
}

function jsonOk(array $payload): void
{
    header('Content-Type: application/json; charset=utf-8');
    echo json_encode($payload, JSON_UNESCAPED_UNICODE);
    exit;
}

function jsonError(int $status, string $reason): void
{
    http_response_code($status);
    header('Content-Type: application/json; charset=utf-8');
    echo json_encode(['t' => 'error', 'reason' => $reason], JSON_UNESCAPED_UNICODE);
    exit;
}
